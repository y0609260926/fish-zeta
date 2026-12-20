using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.UI.Shell;

namespace FishZeta.Interop;

/// <summary>
/// Event-driven controller that hides desktop duplicates of fenced items
/// by setting FileAttributes.Hidden (or Registry HideDesktopIcons for system virtual icons)
/// and notifying Explorer via SHChangeNotify, without moving any files on disk.
/// Captures original desktop coordinates via IFolderView and restores them when unhidden.
/// </summary>
public sealed class NativeDesktopIconController : IDisposable
{
    private const double GridPositionTolerancePx = 32.0;
    private const double FreePositionTolerancePx = 2.0;
    private const int MaxVerifyRetries = 3;

    private readonly ILogger<NativeDesktopIconController> _logger;
    private readonly IDesktopIconPositionProvider _positionProvider;
    private readonly bool _useDeferredShellWait;
    private readonly int _pollIntervalMs;
    private readonly int _verifyDelayMs;
    private readonly int _maxWaitAttempts;
    private readonly Dispatcher? _dispatcherOverride;
    private readonly HashSet<string> _accessDeniedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _pendingRestoreExecLock = new();
    private readonly Lock _lastSnapshotLock = new();
    private DesktopShellSnapshot? _lastValidShellSnapshot;
    private MonitorTopologySnapshot? _lastValidTopology;
    private CancellationTokenSource? _pendingRestoreCts;
    private PendingPositionRestore? _pendingRestore;
    private bool _publicDesktopWarningSent;
    private volatile bool _disposed;

    public DesktopShellSnapshot? LastValidShellSnapshot
    {
        get { lock (_lastSnapshotLock) return _lastValidShellSnapshot; }
    }

    public MonitorTopologySnapshot? LastValidTopology
    {
        get { lock (_lastSnapshotLock) return _lastValidTopology; }
    }

    private sealed class PendingPositionRestore(
        Dictionary<string, DesktopIconPos> targetPositions,
        HashSet<string> restoredKeys,
        Dictionary<string, DesktopIconPos>? beforePositions,
        AppConfig config,
        Action? onFinalized,
        string shutdownReason,
        string? snapshotHash,
        int snapshotVersion,
        MonitorTopologySnapshot topology,
        bool autoArrange,
        bool snapToGrid)
    {
        public Dictionary<string, DesktopIconPos> TargetPositions { get; } = targetPositions;
        public HashSet<string> RestoredKeys { get; } = restoredKeys;
        public Dictionary<string, DesktopIconPos>? BeforePositions { get; } = beforePositions;
        public AppConfig Config { get; } = config;
        public Action? OnFinalized { get; set; } = onFinalized;
        public string ShutdownReason { get; } = shutdownReason;
        public string? SnapshotHash { get; } = snapshotHash;
        public int SnapshotVersion { get; } = snapshotVersion;
        public MonitorTopologySnapshot Topology { get; } = topology;
        public bool AutoArrange { get; } = autoArrange;
        public bool SnapToGrid { get; } = snapToGrid;
        public bool Completed { get; set; }
    }

    public NativeDesktopIconController(
        ILogger<NativeDesktopIconController>? logger = null,
        IDesktopIconPositionProvider? positionProvider = null)
        : this(
            logger,
            positionProvider ?? new ShellDesktopPositionService(),
            useDeferredShellWait: positionProvider is null or ShellDesktopPositionService,
            pollIntervalMs: 80,
            verifyDelayMs: 180,
            maxWaitAttempts: 35)
    {
    }

    internal NativeDesktopIconController(
        ILogger<NativeDesktopIconController>? logger,
        IDesktopIconPositionProvider positionProvider,
        bool useDeferredShellWait,
        int pollIntervalMs = 10,
        int verifyDelayMs = 10,
        int maxWaitAttempts = 10,
        Dispatcher? dispatcherOverride = null)
    {
        _logger = logger ?? NullLogger<NativeDesktopIconController>.Instance;
        _positionProvider = positionProvider;
        _useDeferredShellWait = useDeferredShellWait;
        _pollIntervalMs = Math.Max(1, pollIntervalMs);
        _verifyDelayMs = Math.Max(0, verifyDelayMs);
        _maxWaitAttempts = Math.Max(1, maxWaitAttempts);
        _dispatcherOverride = dispatcherOverride;
    }

    internal bool UseDeferredShellWait => _useDeferredShellWait;

    public void CancelPendingPositionRestore()
    {
        CancelPendingTask();
        var pending = Interlocked.Exchange(ref _pendingRestore, null);
        if (pending is not null)
        {
            lock (_pendingRestoreExecLock)
            {
                pending.Completed = true;
            }
        }
    }

    public bool FlushPendingPositionRestore()
    {
        CancelPendingTask();
        var pending = Interlocked.Exchange(ref _pendingRestore, null);
        if (pending is null)
            return false;

        lock (_pendingRestoreExecLock)
        {
            if (pending.Completed)
                return false;
            pending.Completed = true;
        }

        ApplyAndVerifySynchronously(pending);
        return true;
    }

    public DesktopShellSnapshot CaptureDesktopSnapshot()
    {
        DesktopShellSnapshot snapshot;
        if (_positionProvider is IDesktopShellViewProvider shellProvider)
        {
            snapshot = shellProvider.CaptureDesktopSnapshot();
        }
        else
        {
            var positions = _positionProvider.CapturePositions();
            snapshot = new DesktopShellSnapshot(
                IsAvailable: true,
                Positions: positions,
                AutoArrange: false,
                SnapToGrid: false);
        }

        if (snapshot.IsAvailable)
        {
            var topology = MonitorHelper.GetDisplayTopologySnapshot();
            lock (_lastSnapshotLock)
            {
                _lastValidShellSnapshot = snapshot;
                _lastValidTopology = topology;
            }
        }

        return snapshot;
    }

    private void CancelPendingTask()
    {
        var cts = Interlocked.Exchange(ref _pendingRestoreCts, null);
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by finishing worker
        }
        catch (Exception ex)
        {
            LogMessages.LogDesktopShellWarning(_logger, ex, nameof(CancelPendingTask));
        }
    }

    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    internal static bool ShouldIncludePublicDesktopForOrganize(
        bool includePublicDesktop,
        bool takeOverDesktopIcons,
        bool hideFencedNativeIcons,
        bool? isElevatedOverride = null)
    {
        if (!includePublicDesktop)
            return false;
        if (takeOverDesktopIcons || !hideFencedNativeIcons)
            return true;
        return isElevatedOverride ?? IsProcessElevated();
    }

    public static bool IsExplorerShowingHiddenFiles()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                writable: false);
            var val = key?.GetValue("Hidden");
            return val is int intVal && intVal == 1;
        }
        catch
        {
            return false;
        }
    }

    public static (List<string> ToHide, List<string> ToRestore) ComputeAttributeDiff(
        IEnumerable<string> fencedPaths,
        IReadOnlyDictionary<string, int> currentlyHidden,
        string? customUserDesktopDir = null,
        string? customPublicDesktopDir = null)
    {
        var (userDesktop, publicDesktop) = ResolveDesktopDirs(customUserDesktopDir, customPublicDesktopDir);
        var desiredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in fencedPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            var key = DesktopCanvasService.NormalizeKey(rawPath);
            if (SystemShellIcons.IsShellVirtualPath(key) || IsDirectChildOf(key, userDesktop, publicDesktop))
                desiredKeys.Add(key);
        }

        var toHide = new List<string>();
        foreach (var key in desiredKeys)
        {
            if (!currentlyHidden.ContainsKey(key))
                toHide.Add(key);
        }

        var toRestore = new List<string>();
        foreach (var key in currentlyHidden.Keys)
        {
            if (!desiredKeys.Contains(key))
                toRestore.Add(key);
        }

        return (toHide, toRestore);
    }

    private static (string UserDesktop, string PublicDesktop) ResolveDesktopDirs(
        string? customUserDesktopDir,
        string? customPublicDesktopDir)
    {
        var userDesktop = NormalizeDir(customUserDesktopDir
            ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var publicDesktop = NormalizeDir(customPublicDesktopDir
            ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        return (userDesktop, publicDesktop);
    }

    private static bool IsDirectChildOf(string normalizedKey, string userDesktop, string publicDesktop)
    {
        var parent = NormalizeDir(Path.GetDirectoryName(normalizedKey));
        if (string.IsNullOrEmpty(parent))
            return false;

        return (!string.IsNullOrEmpty(userDesktop) && parent.Equals(userDesktop, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(publicDesktop) && parent.Equals(publicDesktop, StringComparison.OrdinalIgnoreCase));
    }

    public bool SyncFencedIcons(
        AppConfig config,
        string? customUserDesktopDir = null,
        string? customPublicDesktopDir = null,
        bool notifyShell = true,
        Action? persistBeforeHide = null,
        Action? persistAfterPositionRestore = null,
        Action<DesktopShellSnapshot, MonitorTopologySnapshot>? onPositionsCaptured = null,
        string shutdownReason = DesktopShutdownReason.None)
    {
        if (config.TakeOverDesktopIcons || !config.HideFencedNativeIcons)
            return false;

        return ExecuteSync(
            config,
            hideDesired: true,
            customUserDesktopDir,
            customPublicDesktopDir,
            notifyShell,
            waitForPositionRestore: false,
            persistBeforeHide,
            persistAfterPositionRestore,
            onPositionsCaptured,
            shutdownReason,
            snapshotHash: null,
            snapshotVersion: DesktopLayoutSnapshotService.CurrentSnapshotVersion,
            targetTopology: null);
    }

    public bool RestoreAllHiddenIcons(
        AppConfig config,
        string? customUserDesktopDir = null,
        string? customPublicDesktopDir = null,
        bool notifyShell = true,
        bool waitForPositionRestore = false,
        Action? persistAfterPositionRestore = null,
        string shutdownReason = DesktopShutdownReason.None,
        string? snapshotHash = null,
        int snapshotVersion = DesktopLayoutSnapshotService.CurrentSnapshotVersion,
        MonitorTopologySnapshot? targetTopology = null)
    {
        if (!notifyShell && !waitForPositionRestore)
            CancelPendingPositionRestore();

        return ExecuteSync(
            config,
            hideDesired: false,
            customUserDesktopDir,
            customPublicDesktopDir,
            notifyShell,
            waitForPositionRestore,
            persistBeforeHide: null,
            persistAfterPositionRestore,
            onPositionsCaptured: null,
            shutdownReason,
            snapshotHash,
            snapshotVersion,
            targetTopology);
    }

    public List<ExternalDragRestoreEntry> TemporarilyUnhideForExternalDrag(AppConfig config, IReadOnlyList<string> paths)
    {
        var restored = new List<ExternalDragRestoreEntry>();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || SystemShellIcons.IsShellVirtualPath(raw))
                continue;

            var key = DesktopCanvasService.NormalizeKey(raw);
            if (!config.NativeHiddenAttributes.TryGetValue(key, out var origVal))
                continue;

            if (!File.Exists(key) && !Directory.Exists(key))
                continue;

            try
            {
                var current = File.GetAttributes(key);
                var orig = (FileAttributes)origVal;
                var visible = current;
                if ((orig & FileAttributes.Hidden) == 0)
                    visible &= ~FileAttributes.Hidden;
                if ((orig & FileAttributes.System) == 0)
                    visible &= ~FileAttributes.System;
                if (visible == 0)
                    visible = FileAttributes.Normal;

                if (visible != current)
                {
                    File.SetAttributes(key, visible);
                    restored.Add(new ExternalDragRestoreEntry(key, (int)current));
                }
            }
            catch (Exception ex)
            {
                LogMessages.LogDesktopShellWarning(_logger, ex, nameof(TemporarilyUnhideForExternalDrag));
            }
        }

        return restored;
    }

    public void ReapplyHiddenAfterExternalDrag(AppConfig config, IReadOnlyList<ExternalDragRestoreEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (!config.NativeHiddenAttributes.ContainsKey(entry.Path))
                continue;

            if (!File.Exists(entry.Path) && !Directory.Exists(entry.Path))
            {
                config.NativeHiddenAttributes.Remove(entry.Path);
                config.NativeIconPositions.Remove(entry.Path);
                continue;
            }

            try
            {
                File.SetAttributes(entry.Path, (FileAttributes)entry.TargetHiddenAttributes);
            }
            catch (Exception ex)
            {
                LogMessages.LogDesktopShellWarning(_logger, ex, nameof(ReapplyHiddenAfterExternalDrag));
            }
        }
    }

    private bool ExecuteSync(
        AppConfig config,
        bool hideDesired,
        string? customUserDesktopDir,
        string? customPublicDesktopDir,
        bool notifyShell,
        bool waitForPositionRestore = false,
        Action? persistBeforeHide = null,
        Action? persistAfterPositionRestore = null,
        Action<DesktopShellSnapshot, MonitorTopologySnapshot>? onPositionsCaptured = null,
        string shutdownReason = DesktopShutdownReason.None,
        string? snapshotHash = null,
        int snapshotVersion = DesktopLayoutSnapshotService.CurrentSnapshotVersion,
        MonitorTopologySnapshot? targetTopology = null)
    {
        IEnumerable<string> fenced = hideDesired ? DesktopCanvasService.CollectFencedPaths(config) : [];
        var (rawToHide, toRestore) = ComputeAttributeDiff(
            fenced,
            config.NativeHiddenAttributes,
            customUserDesktopDir,
            customPublicDesktopDir);

        var toHide = rawToHide.Where(p => !_accessDeniedPaths.Contains(p)).ToList();
        if (customPublicDesktopDir is null && toHide.Count > 0 && !IsProcessElevated())
        {
            var realPublicDesktop = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            if (!string.IsNullOrEmpty(realPublicDesktop))
            {
                toHide.RemoveAll(p =>
                {
                    if (SystemShellIcons.IsShellVirtualPath(p))
                        return false;
                    var parent = NormalizeDir(Path.GetDirectoryName(p));
                    if (!parent.Equals(realPublicDesktop, StringComparison.OrdinalIgnoreCase))
                        return false;
                    _accessDeniedPaths.Add(p);
                    return true;
                });
            }
        }

        if (toHide.Count == 0 && toRestore.Count == 0)
        {
            if (waitForPositionRestore && _pendingRestore is not null)
                return FlushPendingPositionRestore();
            return false;
        }

        var shouldManagePositions = notifyShell || _positionProvider is not ShellDesktopPositionService;
        DesktopShellSnapshot? capturedShellSnapshot = shouldManagePositions
            ? CaptureDesktopSnapshot()
            : null;
        var currentDesktopPositions = capturedShellSnapshot is { IsAvailable: true }
            ? capturedShellSnapshot.Positions
            : null;
        var currentTopology = targetTopology ?? (capturedShellSnapshot is not null
            ? (LastValidTopology ?? MonitorHelper.GetDisplayTopologySnapshot())
            : MonitorHelper.GetDisplayTopologySnapshot());
        var autoArrange = capturedShellSnapshot?.AutoArrange ?? LastValidShellSnapshot?.AutoArrange ?? false;
        var snapToGrid = capturedShellSnapshot?.SnapToGrid ?? LastValidShellSnapshot?.SnapToGrid ?? false;

        if (capturedShellSnapshot is { IsAvailable: true })
            onPositionsCaptured?.Invoke(capturedShellSnapshot, currentTopology);

        var useSystemFlag = IsExplorerShowingHiddenFiles();
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touchedVirtual = false;
        var hiddenCount = 0;
        var restoredCount = 0;

        if (toHide.Count > 0)
        {
            var pendingVirtual = new List<(string Path, int OriginalVal)>();
            var pendingFiles = new List<(string Path, FileAttributes OriginalAttrs)>();

            // Phase 1: record original attributes & coordinates BEFORE mutating disk/registry (WAL)
            foreach (var path in toHide)
            {
                if (SystemShellIcons.IsShellVirtualPath(path))
                {
                    if (TryReadVirtualIconOriginalValue(path, out var origVal))
                    {
                        pendingVirtual.Add((path, origVal));
                        config.NativeHiddenAttributes[path] = origVal;
                        if (!config.NativeIconPositions.ContainsKey(path)
                            && currentDesktopPositions is not null
                            && currentDesktopPositions.TryGetValue(path, out var vPos))
                        {
                            config.NativeIconPositions[path] = new DesktopIconPos { X = vPos.X, Y = vPos.Y };
                        }
                    }
                    continue;
                }

                if (!File.Exists(path) && !Directory.Exists(path))
                    continue;

                try
                {
                    var orig = File.GetAttributes(path);
                    pendingFiles.Add((path, orig));
                    config.NativeHiddenAttributes[path] = (int)orig;
                    if (!config.NativeIconPositions.ContainsKey(path)
                        && currentDesktopPositions is not null
                        && currentDesktopPositions.TryGetValue(path, out var pos))
                    {
                        config.NativeIconPositions[path] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    _accessDeniedPaths.Add(path);
                    LogMessages.LogPublicDesktopAccessDenied(_logger, path);
                }
                catch (Exception ex)
                {
                    LogMessages.LogHideIconFailed(_logger, ex, path);
                }
            }

            if (pendingVirtual.Count > 0 || pendingFiles.Count > 0)
                persistBeforeHide?.Invoke();

            var rolledBackAny = false;

            // Phase 2: apply registry & file attribute changes
            foreach (var (path, _) in pendingVirtual)
            {
                if (TrySetVirtualIconHidden(path, hide: true))
                {
                    touchedVirtual = true;
                    hiddenCount++;
                }
                else
                {
                    config.NativeHiddenAttributes.Remove(path);
                    config.NativeIconPositions.Remove(path);
                    rolledBackAny = true;
                }
            }

            foreach (var (path, orig) in pendingFiles)
            {
                try
                {
                    var target = orig | FileAttributes.Hidden;
                    if (useSystemFlag)
                        target |= FileAttributes.System;

                    File.SetAttributes(path, target);

                    var parent = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(parent))
                        touchedDirs.Add(parent);

                    hiddenCount++;
                }
                catch (UnauthorizedAccessException)
                {
                    config.NativeHiddenAttributes.Remove(path);
                    config.NativeIconPositions.Remove(path);
                    rolledBackAny = true;
                    _accessDeniedPaths.Add(path);
                    LogMessages.LogPublicDesktopAccessDenied(_logger, path);
                    if (!_publicDesktopWarningSent)
                    {
                        _publicDesktopWarningSent = true;
                        WeakReferenceMessenger.Default.Send(new TrayNotificationMessage(
                            Strings.Notify_PermissionTitle,
                            Strings.Notify_PermissionPublicDesktop,
                            IsWarning: true,
                            ActionId: "restart_admin",
                            ActionLabel: Strings.Notify_PermissionRestartAdminAction));
                    }
                }
                catch (Exception ex)
                {
                    config.NativeHiddenAttributes.Remove(path);
                    config.NativeIconPositions.Remove(path);
                    rolledBackAny = true;
                    LogMessages.LogHideIconFailed(_logger, ex, path);
                }
            }

            // Prune re-hidden items from any in-flight pending position restore so stale async tasks cannot overwrite/delete their saved positions
            if (hiddenCount > 0 && Volatile.Read(ref _pendingRestore) is { } activePending)
            {
                lock (_pendingRestoreExecLock)
                {
                    if (!activePending.Completed)
                    {
                        foreach (var (path, _) in pendingFiles)
                        {
                            if (config.NativeHiddenAttributes.ContainsKey(path))
                            {
                                activePending.RestoredKeys.Remove(path);
                                activePending.TargetPositions.Remove(path);
                            }
                        }
                        foreach (var (path, _) in pendingVirtual)
                        {
                            if (config.NativeHiddenAttributes.ContainsKey(path))
                            {
                                activePending.RestoredKeys.Remove(path);
                                activePending.TargetPositions.Remove(path);
                            }
                        }
                        if (activePending.RestoredKeys.Count == 0)
                        {
                            activePending.Completed = true;
                            CancelPendingTask();
                            Interlocked.CompareExchange(ref _pendingRestore, null, activePending);
                        }
                    }
                }
            }

            if (rolledBackAny)
                persistBeforeHide?.Invoke();
        }

        Dictionary<string, DesktopIconPos>? restoreTargets = null;
        HashSet<string>? restoredKeys = null;
        if (shouldManagePositions && toRestore.Count > 0)
        {
            restoreTargets = currentDesktopPositions is not null
                ? new Dictionary<string, DesktopIconPos>(currentDesktopPositions, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
            restoredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var path in toRestore)
        {
            var origVal = config.NativeHiddenAttributes[path];

            if (SystemShellIcons.IsShellVirtualPath(path))
            {
                if (!TrySetVirtualIconHidden(path, hide: false, restoreValue: origVal))
                {
                    LogMessages.LogRestoreIconFailed(_logger, new IOException("Failed to write HideDesktopIcons registry value."), path);
                    continue;
                }

                touchedVirtual = true;
                config.NativeHiddenAttributes.Remove(path);
                if (restoreTargets is not null && config.NativeIconPositions.TryGetValue(path, out var savedVPos))
                {
                    restoreTargets[path] = new DesktopIconPos { X = savedVPos.X, Y = savedVPos.Y };
                    restoredKeys!.Add(path);
                }
                else if (shouldManagePositions)
                {
                    config.NativeIconPositions.Remove(path);
                }
                restoredCount++;
                continue;
            }

            var deferredPositionRemoval = false;
            var fileRestoredOrGone = false;
            var fileExists = File.Exists(path) || Directory.Exists(path);
            if (fileExists)
            {
                try
                {
                    var current = File.GetAttributes(path);
                    var orig = (FileAttributes)origVal;
                    var restored = current;

                    if ((orig & FileAttributes.Hidden) == 0)
                        restored &= ~FileAttributes.Hidden;
                    if ((orig & FileAttributes.System) == 0)
                        restored &= ~FileAttributes.System;

                    if (restored == 0)
                        restored = FileAttributes.Normal;

                    File.SetAttributes(path, restored);
                    fileRestoredOrGone = true;

                    var parent = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(parent))
                        touchedDirs.Add(parent);

                    if (restoreTargets is not null && config.NativeIconPositions.TryGetValue(path, out var savedPos))
                    {
                        restoreTargets[path] = new DesktopIconPos { X = savedPos.X, Y = savedPos.Y };
                        restoredKeys!.Add(path);
                        deferredPositionRemoval = true;
                    }

                    restoredCount++;
                }
                catch (UnauthorizedAccessException)
                {
                    LogMessages.LogRestorePermissionDenied(_logger, path);
                }
                catch (Exception ex)
                {
                    LogMessages.LogRestoreIconFailed(_logger, ex, path);
                }
            }
            else
            {
                fileRestoredOrGone = true;
            }

            if (fileRestoredOrGone)
            {
                config.NativeHiddenAttributes.Remove(path);
                if (!deferredPositionRemoval && (!fileExists || shouldManagePositions))
                    config.NativeIconPositions.Remove(path);
            }
        }

        if (notifyShell)
        {
            var flushRestore = waitForPositionRestore && toRestore.Count > 0;
            foreach (var dir in touchedDirs)
                NotifyShellDirUpdated(dir, flushRestore);

            if (touchedVirtual)
                NotifyShellAssocChanged(flushRestore);
        }

        if (toRestore.Count > 0 && restoredCount > 0)
        {
            var effectiveHash = snapshotHash ?? DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
                snapshotVersion,
                restoreTargets ?? config.NativeIconPositions,
                currentTopology.Signature,
                autoArrange,
                snapToGrid);
            DesktopLifecycleTelemetry.LogEvent(
                _logger,
                DesktopLifecycleTelemetry.CreateRecord(
                    phase: DesktopLifecyclePhase.UnfenceRelease,
                    shutdownReason: shutdownReason,
                    snapshotVer: snapshotVersion,
                    snapshotHash: effectiveHash,
                    displayTopology: currentTopology.ToLogString(),
                    autoArrange: autoArrange,
                    iconCount: restoredCount,
                    mismatchCount: 0,
                    sampleDiff: []));
        }

        if (shouldManagePositions && restoredCount > 0 && restoreTargets is { Count: > 0 })
        {
            var beforeCopy = currentDesktopPositions is not null
                ? new Dictionary<string, DesktopIconPos>(currentDesktopPositions, StringComparer.OrdinalIgnoreCase)
                : null;
            var effectiveHash = snapshotHash ?? DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
                snapshotVersion,
                restoreTargets,
                currentTopology.Signature,
                autoArrange,
                snapToGrid);
            var pending = new PendingPositionRestore(
                restoreTargets,
                restoredKeys ?? [],
                beforeCopy,
                config,
                persistAfterPositionRestore,
                shutdownReason,
                effectiveHash,
                snapshotVersion,
                currentTopology,
                autoArrange,
                snapToGrid);
            ScheduleOrApplyPositionRestore(pending, waitForPositionRestore);
        }
        else if (waitForPositionRestore && _pendingRestore is not null)
        {
            FlushPendingPositionRestore();
        }

        if (hiddenCount > 0 || restoredCount > 0)
        {
            LogMessages.LogNativeAttributesSynced(_logger, hiddenCount, restoredCount);
        }

        return hiddenCount > 0 || restoredCount > 0 || toRestore.Count > 0;
    }

    private void ScheduleOrApplyPositionRestore(PendingPositionRestore pending, bool waitSynchronously)
    {
        CancelPendingTask();
        var previous = Interlocked.Exchange(ref _pendingRestore, null);
        if (previous is not null)
        {
            lock (_pendingRestoreExecLock)
            {
                if (!previous.Completed)
                    MergePendingRestore(previous, pending);
            }
        }

        if (!_useDeferredShellWait)
        {
            Dictionary<string, DesktopIconPos> targetsCopy;
            HashSet<string> keysCopy;
            lock (_pendingRestoreExecLock)
            {
                targetsCopy = new Dictionary<string, DesktopIconPos>(pending.TargetPositions, StringComparer.OrdinalIgnoreCase);
                keysCopy = new HashSet<string>(pending.RestoredKeys, StringComparer.OrdinalIgnoreCase);
            }

            var applied = _positionProvider.ApplyPositions(targetsCopy);
            var postLive = keysCopy.Count > 0 ? CaptureDesktopSnapshot().Positions : null;
            LogMessages.LogNativePositionsRestored(_logger, applied, targetsCopy.Count);
            FinalizeRestoredPositions(pending, postLive, applied);
            return;
        }

        if (waitSynchronously)
        {
            ApplyAndVerifySynchronously(pending);
            return;
        }

        if ((_dispatcherOverride ?? System.Windows.Application.Current?.Dispatcher) is { } dispatcher)
        {
            if (_disposed)
                return;

            var cts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _pendingRestoreCts, cts);
            if (oldCts is not null)
            {
                try { oldCts.Cancel(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { LogMessages.LogDesktopShellWarning(_logger, ex, "CancelPreviousRestoreCts"); }

                try { oldCts.Dispose(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { LogMessages.LogDesktopShellWarning(_logger, ex, "DisposePreviousRestoreCts"); }
            }
            Volatile.Write(ref _pendingRestore, pending);
            var ct = cts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    Dictionary<string, DesktopIconPos>? lastLive = null;
                    for (var attempt = 0; attempt < _maxWaitAttempts; attempt++)
                    {
                        await Task.Delay(_pollIntervalMs, ct).ConfigureAwait(false);
                        HashSet<string> waitKeys;
                        lock (_pendingRestoreExecLock)
                        {
                            if (ct.IsCancellationRequested || pending.Completed)
                                return;
                            waitKeys = new HashSet<string>(pending.RestoredKeys, StringComparer.OrdinalIgnoreCase);
                        }

                        if (waitKeys.Count == 0)
                            break;

                        lastLive = CaptureDesktopSnapshot().Positions;
                        if (waitKeys.All(k => lastLive.ContainsKey(k)))
                            break;
                    }

                    if (ct.IsCancellationRequested)
                        return;

                    int applied;
                    int targetCount;
                    HashSet<string> verifyKeys;
                    Dictionary<string, DesktopIconPos> verifyTargets;
                    lock (_pendingRestoreExecLock)
                    {
                        if (ct.IsCancellationRequested || pending.Completed)
                            return;
                        verifyTargets = new Dictionary<string, DesktopIconPos>(pending.TargetPositions, StringComparer.OrdinalIgnoreCase);
                        verifyKeys = new HashSet<string>(pending.RestoredKeys, StringComparer.OrdinalIgnoreCase);
                        targetCount = verifyTargets.Count;
                        applied = _positionProvider.ApplyPositions(verifyTargets);
                    }

                    var driftTolerance = GetRetryDriftTolerancePx(pending.SnapToGrid, pending.AutoArrange);
                    if (_verifyDelayMs > 0 && verifyKeys.Count > 0)
                    {
                        for (var retry = 0; retry < MaxVerifyRetries; retry++)
                        {
                            await Task.Delay(_verifyDelayMs, ct).ConfigureAwait(false);
                            if (ct.IsCancellationRequested)
                                return;

                            lock (_pendingRestoreExecLock)
                            {
                                if (ct.IsCancellationRequested || pending.Completed)
                                    return;
                                verifyTargets = new Dictionary<string, DesktopIconPos>(pending.TargetPositions, StringComparer.OrdinalIgnoreCase);
                                verifyKeys = new HashSet<string>(pending.RestoredKeys, StringComparer.OrdinalIgnoreCase);
                                targetCount = verifyTargets.Count;
                            }

                            lastLive = CaptureDesktopSnapshot().Positions;
                            var drifted = CountDriftedRestoredKeys(verifyKeys, verifyTargets, lastLive, driftTolerance);
                            if (drifted == 0)
                                break;

                            lock (_pendingRestoreExecLock)
                            {
                                if (ct.IsCancellationRequested || pending.Completed)
                                    return;
                                var reappliedTargets = new Dictionary<string, DesktopIconPos>(pending.TargetPositions, StringComparer.OrdinalIgnoreCase);
                                var reapplied = _positionProvider.ApplyPositions(reappliedTargets);
                                LogMessages.LogNativePositionsVerifiedRetry(_logger, drifted, reapplied, reappliedTargets.Count);
                                applied = Math.Max(applied, reapplied);
                                targetCount = reappliedTargets.Count;
                            }

                            if (retry == MaxVerifyRetries - 1)
                                lastLive = CaptureDesktopSnapshot().Positions;
                        }
                    }
                    else if (lastLive is null && verifyKeys.Count > 0)
                    {
                        lastLive = CaptureDesktopSnapshot().Positions;
                    }

                    lock (_pendingRestoreExecLock)
                    {
                        if (ct.IsCancellationRequested || pending.Completed)
                            return;
                        pending.Completed = true;
                    }

                    Interlocked.CompareExchange(ref _pendingRestore, null, pending);
                    LogMessages.LogNativePositionsRestored(_logger, applied, targetCount);

                    _ = dispatcher.BeginInvoke(() => FinalizeRestoredPositions(pending, lastLive, applied));
                }
                catch (OperationCanceledException)
                {
                    // Cancelled by newer restore or FlushPendingPositionRestore
                }
                catch (Exception ex)
                {
                    LogMessages.LogShellPositionApplyFailed(_logger, ex);
                }
                finally
                {
                    Interlocked.CompareExchange(ref _pendingRestoreCts, null, cts);
                    cts.Dispose();
                }
            }, CancellationToken.None);

            return;
        }

        ApplyAndVerifySynchronously(pending);
    }

    private static void MergePendingRestore(PendingPositionRestore previous, PendingPositionRestore next)
    {
        foreach (var (key, pos) in previous.TargetPositions)
        {
            if (previous.RestoredKeys.Contains(key) || !next.TargetPositions.ContainsKey(key))
                next.TargetPositions[key] = pos;
        }

        foreach (var key in previous.RestoredKeys)
            next.RestoredKeys.Add(key);

        if (previous.OnFinalized is not null)
        {
            var nextCallback = next.OnFinalized;
            next.OnFinalized = nextCallback is null
                ? previous.OnFinalized
                : () =>
                {
                    previous.OnFinalized();
                    nextCallback();
                };
        }
    }

    private static double GetRetryDriftTolerancePx(bool snapToGrid, bool autoArrange)
        => (!snapToGrid && !autoArrange) ? FreePositionTolerancePx : GridPositionTolerancePx;

    private void ApplyAndVerifySynchronously(PendingPositionRestore pending)
    {
        Dictionary<string, DesktopIconPos> targetsCopy;
        HashSet<string> keysCopy;
        lock (_pendingRestoreExecLock)
        {
            targetsCopy = new Dictionary<string, DesktopIconPos>(pending.TargetPositions, StringComparer.OrdinalIgnoreCase);
            keysCopy = new HashSet<string>(pending.RestoredKeys, StringComparer.OrdinalIgnoreCase);
        }

        if (!_useDeferredShellWait)
        {
            var directApplied = _positionProvider.ApplyPositions(targetsCopy);
            var postLive = keysCopy.Count > 0 ? CaptureDesktopSnapshot().Positions : null;
            LogMessages.LogNativePositionsRestored(_logger, directApplied, targetsCopy.Count);
            FinalizeRestoredPositions(pending, postLive, directApplied);
            return;
        }

        Dictionary<string, DesktopIconPos>? lastLive = null;
        for (var attempt = 0; attempt < _maxWaitAttempts; attempt++)
        {
            Thread.Sleep(_pollIntervalMs);
            if (keysCopy.Count == 0)
                break;

            lastLive = CaptureDesktopSnapshot().Positions;
            if (keysCopy.All(k => lastLive.ContainsKey(k)))
                break;
        }

        var applied = _positionProvider.ApplyPositions(targetsCopy);
        var driftTolerance = GetRetryDriftTolerancePx(pending.SnapToGrid, pending.AutoArrange);
        if (_verifyDelayMs > 0 && keysCopy.Count > 0)
        {
            for (var retry = 0; retry < MaxVerifyRetries; retry++)
            {
                Thread.Sleep(_verifyDelayMs);
                lastLive = CaptureDesktopSnapshot().Positions;
                var drifted = CountDriftedRestoredKeys(keysCopy, targetsCopy, lastLive, driftTolerance);
                if (drifted == 0)
                    break;

                var reapplied = _positionProvider.ApplyPositions(targetsCopy);
                LogMessages.LogNativePositionsVerifiedRetry(_logger, drifted, reapplied, targetsCopy.Count);
                applied = Math.Max(applied, reapplied);
                if (retry == MaxVerifyRetries - 1)
                    lastLive = CaptureDesktopSnapshot().Positions;
            }
        }
        else if (lastLive is null && keysCopy.Count > 0)
        {
            lastLive = CaptureDesktopSnapshot().Positions;
        }

        LogMessages.LogNativePositionsRestored(_logger, applied, targetsCopy.Count);
        FinalizeRestoredPositions(pending, lastLive, applied);
    }

    private static int CountDriftedRestoredKeys(
        HashSet<string> restoredKeys,
        Dictionary<string, DesktopIconPos> targets,
        Dictionary<string, DesktopIconPos> live,
        double tolerancePx)
    {
        var drifted = 0;
        foreach (var key in restoredKeys)
        {
            if (!targets.TryGetValue(key, out var targetPos))
                continue;

            if (!live.TryGetValue(key, out var livePos)
                || Math.Abs(livePos.X - targetPos.X) > tolerancePx
                || Math.Abs(livePos.Y - targetPos.Y) > tolerancePx)
            {
                drifted++;
            }
        }
        return drifted;
    }

    private void FinalizeRestoredPositions(
        PendingPositionRestore pending,
        Dictionary<string, DesktopIconPos>? finalLivePositions,
        int appliedCount)
    {
        Dictionary<string, DesktopIconPos> targetsSnapshot;
        HashSet<string> keysSnapshot;
        lock (_pendingRestoreExecLock)
        {
            targetsSnapshot = new Dictionary<string, DesktopIconPos>(pending.TargetPositions, StringComparer.OrdinalIgnoreCase);
            keysSnapshot = new HashSet<string>(pending.RestoredKeys, StringComparer.OrdinalIgnoreCase);
        }

        var tolerancePx = GetRetryDriftTolerancePx(pending.SnapToGrid, pending.AutoArrange);
        if (!_useDeferredShellWait)
        {
            if (appliedCount > 0)
            {
                foreach (var key in keysSnapshot)
                    pending.Config.NativeIconPositions.Remove(key);
            }
        }
        else
        {
            foreach (var key in keysSnapshot)
            {
                var fileMissing = !SystemShellIcons.IsShellVirtualPath(key)
                                  && !File.Exists(key)
                                  && !Directory.Exists(key);
                var landedNearTarget = finalLivePositions is not null
                                       && finalLivePositions.TryGetValue(key, out var livePos)
                                       && (!targetsSnapshot.TryGetValue(key, out var targetPos)
                                           || (Math.Abs(livePos.X - targetPos.X) <= tolerancePx
                                               && Math.Abs(livePos.Y - targetPos.Y) <= tolerancePx));
                if (fileMissing || (appliedCount > 0 && landedNearTarget))
                    pending.Config.NativeIconPositions.Remove(key);
            }
        }

        var (mismatchCount, samples) = DesktopLifecycleTelemetry.ComputeMismatchSummary(
            keysSnapshot.Count > 0 ? keysSnapshot : targetsSnapshot.Keys,
            pending.BeforePositions,
            finalLivePositions,
            targetsSnapshot,
            thresholdPx: DesktopLifecycleTelemetry.DefaultMismatchThresholdPx,
            maxSamples: DesktopLifecycleTelemetry.DefaultMaxDiffSamples);

        DesktopLifecycleTelemetry.LogEvent(
            _logger,
            DesktopLifecycleTelemetry.CreateRecord(
                phase: DesktopLifecyclePhase.RestoreApply,
                shutdownReason: pending.ShutdownReason,
                snapshotVer: pending.SnapshotVersion,
                snapshotHash: pending.SnapshotHash,
                displayTopology: pending.Topology.ToLogString(),
                autoArrange: pending.AutoArrange,
                iconCount: keysSnapshot.Count > 0 ? keysSnapshot.Count : targetsSnapshot.Count,
                mismatchCount: mismatchCount,
                sampleDiff: samples));

        pending.OnFinalized?.Invoke();
    }

    private static bool TryReadVirtualIconOriginalValue(string shellUri, out int originalVal)
    {
        originalVal = 0;
        try
        {
            var clsid = shellUri[SystemShellIcons.ShellPrefix.Length..];
            using var key = Registry.CurrentUser.OpenSubKey(SystemShellIcons.HideDesktopIconsSubKey, writable: false);
            var cur = key?.GetValue(clsid);
            originalVal = cur is int i ? i : 0;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TrySetVirtualIconHidden(string shellUri, bool hide, int restoreValue = 0)
    {
        try
        {
            var clsid = shellUri[SystemShellIcons.ShellPrefix.Length..];
            using var key = Registry.CurrentUser.CreateSubKey(SystemShellIcons.HideDesktopIconsSubKey, writable: true);
            if (key is null)
                return false;

            if (hide)
                key.SetValue(clsid, 1, RegistryValueKind.DWord);
            else
                key.SetValue(clsid, restoreValue, RegistryValueKind.DWord);

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe void NotifyShellAssocChanged(bool flush)
    {
        var flags = SHCNF_FLAGS.SHCNF_IDLIST
                    | (flush ? SHCNF_FLAGS.SHCNF_FLUSH : SHCNF_FLAGS.SHCNF_FLUSHNOWAIT);
        PInvoke.SHChangeNotify(SHCNE_ID.SHCNE_ASSOCCHANGED, flags, null, null);
    }

    private static unsafe void NotifyShellDirUpdated(string dir, bool flush)
    {
        var flags = SHCNF_FLAGS.SHCNF_PATHW
                    | (flush ? SHCNF_FLAGS.SHCNF_FLUSH : SHCNF_FLAGS.SHCNF_FLUSHNOWAIT);
        fixed (char* pDir = dir)
        {
            PInvoke.SHChangeNotify(
                SHCNE_ID.SHCNE_UPDATEDIR,
                flags,
                pDir,
                null);
        }
    }

    private static string NormalizeDir(string? dir)
        => DesktopPathHelper.NormalizeDir(dir);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelPendingTask();
        Interlocked.Exchange(ref _pendingRestore, null);
    }
}
