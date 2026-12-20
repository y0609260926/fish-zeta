using System.IO;
using System.IO.Hashing;
using System.Text.Json;
using FishZeta.Interop;
using FishZeta.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class DesktopLayoutSnapshotService
{
    public const int CurrentSnapshotVersion = 2;
    private const int DefaultLockTimeoutMs = 1500;
    private const int ShutdownLockTimeoutMs = 300;

    private readonly IDesktopIconPositionProvider _positionProvider;
    private readonly string _snapshotPath;
    private readonly string _sessionSnapshotPath;
    private readonly ILogger<DesktopLayoutSnapshotService> _logger;
    private string? _lastSavedHash;
    private string? _lastSessionHash;

    public string SnapshotPath => _snapshotPath;
    public string SessionSnapshotPath => _sessionSnapshotPath;

    [ActivatorUtilitiesConstructor]
    public DesktopLayoutSnapshotService(
        IDesktopIconPositionProvider positionProvider,
        ILogger<DesktopLayoutSnapshotService> logger)
        : this(positionProvider, null, logger, null)
    {
    }

    public DesktopLayoutSnapshotService(
        IDesktopIconPositionProvider positionProvider,
        string? customSnapshotPath = null,
        ILogger<DesktopLayoutSnapshotService>? logger = null,
        string? customSessionSnapshotPath = null)
    {
        _positionProvider = positionProvider;
        _logger = logger ?? NullLogger<DesktopLayoutSnapshotService>.Instance;

        _snapshotPath = !string.IsNullOrWhiteSpace(customSnapshotPath)
            ? customSnapshotPath
            : Path.Combine(AppPaths.DataRoot, "desktop-positions.json");

        _sessionSnapshotPath = !string.IsNullOrWhiteSpace(customSessionSnapshotPath)
            ? customSessionSnapshotPath
            : AppPaths.SessionLayoutSnapshotFile;
    }

    public bool HasSavedLayout() => File.Exists(_snapshotPath);
    public bool HasSessionSnapshot() => File.Exists(_sessionSnapshotPath);

    public static string ComputePositionsHash(IReadOnlyDictionary<string, DesktopIconPos> positions)
    {
        var sorted = new Dictionary<string, DesktopIconPos>(positions.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in positions.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sorted[kv.Key] = kv.Value;

        var bytes = JsonSerializer.SerializeToUtf8Bytes(sorted, FishZetaJsonContext.Default.DictionaryStringDesktopIconPos);
        return XxHash64.HashToUInt64(bytes).ToString("X16");
    }

    private DesktopShellSnapshot CaptureShellSnapshotCompat()
    {
        if (_positionProvider is IDesktopShellViewProvider shellProvider)
            return shellProvider.CaptureDesktopSnapshot();

        var positions = _positionProvider.CapturePositions();
        return new DesktopShellSnapshot(
            IsAvailable: positions.Count > 0,
            Positions: positions,
            AutoArrange: false,
            SnapToGrid: false);
    }

    public int SaveCurrentLayout(bool isSessionEnding = false)
    {
        if (isSessionEnding)
            return 0;

        var shellSnapshot = CaptureShellSnapshotCompat();
        if (shellSnapshot.Positions.Count == 0)
            return 0;

        var topology = MonitorHelper.GetDisplayTopologySnapshot();
        var contentHash = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
            CurrentSnapshotVersion,
            shellSnapshot.Positions,
            topology.Signature,
            shellSnapshot.AutoArrange,
            shellSnapshot.SnapToGrid);

        if (string.Equals(_lastSavedHash, contentHash, StringComparison.OrdinalIgnoreCase) && File.Exists(_snapshotPath))
            return shellSnapshot.Positions.Count;

        var package = new DesktopLayoutSnapshotPackage
        {
            SnapshotVersion = CurrentSnapshotVersion,
            ContentHash = contentHash,
            SavedAt = DateTime.Now,
            CapturedAtUtc = DesktopLifecycleTelemetry.FormatUtcTimestamp(),
            Phase = DesktopLifecyclePhase.NormalSave,
            ShutdownReason = DesktopShutdownReason.None,
            DisplayTopology = topology,
            AutoArrange = shellSnapshot.AutoArrange,
            SnapToGrid = shellSnapshot.SnapToGrid,
            PendingRestoreAfterShutdown = false,
            Positions = shellSnapshot.Positions
        };

        WritePackageAtomically(_snapshotPath, package, DefaultLockTimeoutMs);
        _lastSavedHash = contentHash;

        LogMessages.LogDesktopLayoutSnapshotSaved(_logger, shellSnapshot.Positions.Count);
        return shellSnapshot.Positions.Count;
    }

    public (int Applied, int Saved) RestoreSavedLayout()
    {
        if (!File.Exists(_snapshotPath))
            return (0, 0);

        try
        {
            var pkg = LoadPackageCore(_snapshotPath, out _, out var rawPositions);
            if (rawPositions is null || rawPositions.Count == 0)
                return (0, 0);

            var currentTopology = MonitorHelper.GetDisplayTopologySnapshot();
            var positions = pkg?.DisplayTopology is not null
                ? MonitorHelper.TransformPositionsForTopology(rawPositions, pkg.DisplayTopology, currentTopology)
                : new Dictionary<string, DesktopIconPos>(rawPositions, StringComparer.OrdinalIgnoreCase);

            var applied = _positionProvider.ApplyPositions(positions);
            LogMessages.LogDesktopLayoutSnapshotRestored(_logger, applied, positions.Count);
            return (applied, positions.Count);
        }
        catch (Exception ex)
        {
            LogMessages.LogBackupLoadFailed(_logger, ex, _snapshotPath);
            return (0, 0);
        }
    }

    public DesktopLayoutSnapshotPackage? LoadSessionSnapshot(out bool hashValid)
    {
        hashValid = false;
        if (!File.Exists(_sessionSnapshotPath))
            return null;

        try
        {
            return LoadPackageCore(_sessionSnapshotPath, out hashValid, out _);
        }
        catch (Exception ex)
        {
            LogMessages.LogBackupLoadFailed(_logger, ex, _sessionSnapshotPath);
            return null;
        }
    }

    public DesktopLayoutSnapshotPackage? SaveSessionSnapshotNormal(
        IReadOnlyDictionary<string, DesktopIconPos> livePositions,
        IReadOnlyDictionary<string, DesktopIconPos> preservedParkedPositions,
        IReadOnlyCollection<string> hiddenKeys,
        MonitorTopologySnapshot topology,
        bool autoArrange,
        bool snapToGrid,
        bool isSessionEnding)
    {
        // Shutdown isolation: never overwrite valid snapshot with runtime positions during shutdown/restart/logoff.
        if (isSessionEnding)
            return null;

        var merged = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, pos) in livePositions)
            merged[key] = new DesktopIconPos { X = pos.X, Y = pos.Y };
        foreach (var (key, pos) in preservedParkedPositions)
            merged[key] = new DesktopIconPos { X = pos.X, Y = pos.Y };

        if (merged.Count == 0 && hiddenKeys.Count == 0)
            return null;

        var contentHash = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
            CurrentSnapshotVersion,
            merged,
            topology.Signature,
            autoArrange,
            snapToGrid);

        var package = new DesktopLayoutSnapshotPackage
        {
            SnapshotVersion = CurrentSnapshotVersion,
            ContentHash = contentHash,
            SavedAt = DateTime.Now,
            CapturedAtUtc = DesktopLifecycleTelemetry.FormatUtcTimestamp(),
            Phase = DesktopLifecyclePhase.NormalSave,
            ShutdownReason = DesktopShutdownReason.None,
            DisplayTopology = topology,
            AutoArrange = autoArrange,
            SnapToGrid = snapToGrid,
            PendingRestoreAfterShutdown = false,
            PendingShutdownHiddenKeys = hiddenKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Positions = merged
        };

        if (!string.Equals(_lastSessionHash, contentHash, StringComparison.OrdinalIgnoreCase) || !File.Exists(_sessionSnapshotPath))
        {
            WritePackageAtomically(_sessionSnapshotPath, package, DefaultLockTimeoutMs);
            _lastSessionHash = contentHash;
        }

        return package;
    }

    public DesktopLayoutSnapshotPackage FreezeSessionSnapshotForShutdown(
        IReadOnlyDictionary<string, DesktopIconPos> preservedParkedPositions,
        IReadOnlyCollection<string> hiddenKeys,
        MonitorTopologySnapshot fallbackTopology,
        bool fallbackAutoArrange,
        bool fallbackSnapToGrid,
        string shutdownReason,
        bool pendingRestoreAfterShutdown)
    {
        // Zero COM calls: safe to execute synchronously inside WM_QUERYENDSESSION.
        var existing = LoadSessionSnapshot(out var existingHashValid);
        var merged = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);

        if (existing?.Positions is { Count: > 0 } && existingHashValid)
        {
            foreach (var (key, pos) in existing.Positions)
                merged[key] = new DesktopIconPos { X = pos.X, Y = pos.Y };
        }

        foreach (var (key, pos) in preservedParkedPositions)
            merged[key] = new DesktopIconPos { X = pos.X, Y = pos.Y };

        var topology = existing?.DisplayTopology is { MonitorCount: > 0 }
            ? existing.DisplayTopology
            : fallbackTopology;
        var autoArrange = existing is not null ? existing.AutoArrange : fallbackAutoArrange;
        var snapToGrid = existing is not null ? existing.SnapToGrid : fallbackSnapToGrid;

        var contentHash = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
            CurrentSnapshotVersion,
            merged,
            topology.Signature,
            autoArrange,
            snapToGrid);

        var frozen = new DesktopLayoutSnapshotPackage
        {
            SnapshotVersion = CurrentSnapshotVersion,
            ContentHash = contentHash,
            SavedAt = DateTime.Now,
            CapturedAtUtc = DesktopLifecycleTelemetry.FormatUtcTimestamp(),
            Phase = DesktopLifecyclePhase.QueryEndSession,
            ShutdownReason = string.IsNullOrWhiteSpace(shutdownReason) ? DesktopShutdownReason.Shutdown : shutdownReason,
            DisplayTopology = topology,
            AutoArrange = autoArrange,
            SnapToGrid = snapToGrid,
            PendingRestoreAfterShutdown = pendingRestoreAfterShutdown,
            PendingShutdownHiddenKeys = hiddenKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Positions = merged
        };

        WritePackageAtomically(_sessionSnapshotPath, frozen, ShutdownLockTimeoutMs);
        _lastSessionHash = contentHash;
        return frozen;
    }

    public void ClearPendingShutdownRestore(string phase, string shutdownReason)
    {
        if (!File.Exists(_sessionSnapshotPath))
            return;

        try
        {
            using var stateLock = CrossProcessStateLock.TryAcquire(DefaultLockTimeoutMs, _logger);
            var pkg = LoadPackageCoreNoLock(_sessionSnapshotPath, out _, out _);
            if (pkg is null)
                return;

            if (!pkg.PendingRestoreAfterShutdown && pkg.PendingShutdownHiddenKeys.Count == 0)
                return;

            pkg.SnapshotVersion = CurrentSnapshotVersion;
            pkg.Phase = phase;
            pkg.ShutdownReason = shutdownReason;
            pkg.PendingRestoreAfterShutdown = false;
            pkg.PendingShutdownHiddenKeys = [];
            pkg.CapturedAtUtc = DesktopLifecycleTelemetry.FormatUtcTimestamp();
            pkg.SavedAt = DateTime.Now;
            pkg.ContentHash = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
                pkg.SnapshotVersion,
                pkg.Positions,
                pkg.DisplayTopology?.Signature,
                pkg.AutoArrange,
                pkg.SnapToGrid);

            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                pkg,
                FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);
            AtomicFileWriter.WriteBytes(_sessionSnapshotPath, bytes);
            _lastSessionHash = pkg.ContentHash;
        }
        catch (Exception ex)
        {
            LogMessages.LogBackupLoadFailed(_logger, ex, _sessionSnapshotPath);
        }
    }

    private void WritePackageAtomically(string path, DesktopLayoutSnapshotPackage package, int lockTimeoutMs)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            package,
            FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);

        using var stateLock = CrossProcessStateLock.TryAcquire(lockTimeoutMs, _logger);
        AtomicFileWriter.WriteBytes(path, bytes);
    }

    private DesktopLayoutSnapshotPackage? LoadPackageCore(
        string path,
        out bool hashValid,
        out Dictionary<string, DesktopIconPos>? rawPositions)
    {
        using var stateLock = CrossProcessStateLock.TryAcquire(DefaultLockTimeoutMs, _logger);
        return LoadPackageCoreNoLock(path, out hashValid, out rawPositions);
    }

    private DesktopLayoutSnapshotPackage? LoadPackageCoreNoLock(
        string path,
        out bool hashValid,
        out Dictionary<string, DesktopIconPos>? rawPositions)
    {
        hashValid = false;
        rawPositions = null;

        if (!File.Exists(path))
            return null;

        var bytes = File.ReadAllBytes(path);
        var pkg = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);
        if (pkg?.Positions is { Count: > 0 } || pkg?.PendingRestoreAfterShutdown == true)
        {
            if (!string.IsNullOrWhiteSpace(pkg.ContentHash))
            {
                string actual;
                if (pkg.ContentHash.Length == 12)
                {
                    actual = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
                        pkg.SnapshotVersion,
                        pkg.Positions,
                        pkg.DisplayTopology?.Signature,
                        pkg.AutoArrange,
                        pkg.SnapToGrid);
                }
                else
                {
                    // Legacy v1 XxHash64 validation
                    actual = ComputePositionsHash(pkg.Positions);
                }

                hashValid = string.Equals(pkg.ContentHash, actual, StringComparison.OrdinalIgnoreCase);
                if (!hashValid)
                    LogMessages.LogBackupHashMismatch(_logger, path, pkg.ContentHash, actual);
            }
            else
            {
                hashValid = true;
            }

            rawPositions = pkg.Positions;
            return pkg;
        }

        // Legacy dictionary-only snapshot fallback
        rawPositions = JsonSerializer.Deserialize(
            bytes,
            FishZetaJsonContext.Default.DictionaryStringDesktopIconPos);
        hashValid = rawPositions is { Count: > 0 };
        return rawPositions is { Count: > 0 }
            ? new DesktopLayoutSnapshotPackage
            {
                SnapshotVersion = 1,
                Positions = new Dictionary<string, DesktopIconPos>(rawPositions, StringComparer.OrdinalIgnoreCase)
            }
            : null;
    }
}
