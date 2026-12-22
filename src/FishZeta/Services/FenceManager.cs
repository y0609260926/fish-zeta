using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Fish.Precursor.EngineRender;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.Kernel.Models;
using FishZeta.Interop;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.ViewModels;
using FishZeta.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace FishZeta.Services;

public sealed class FenceManager :
    IDisposable,
    IRecipient<ConfigSaveRequestedMessage>,
    IRecipient<MoveItemsToFenceMessage>,
    IRecipient<RemoveItemsFromFenceMessage>,
    IRecipient<FenceMembershipChangedMessage>,
    IRecipient<ExplorerRestartedMessage>,
    IRecipient<ShellIconsChangedMessage>,
    IRecipient<ClearIconCacheRequestedMessage>,
    IRecipient<FenceDeleteRequestedMessage>,
    IRecipient<FenceSettingsRequestedMessage>,
    IRecipient<GetConfigRequestMessage>,
    IRecipient<GetVirtualFencesRequestMessage>,
    IRecipient<GetSiblingBoundsRequestMessage>,
    IRecipient<GetSnapSettingsRequestMessage>,
    IRecipient<PortalPathNavigatedMessage>,
    IRecipient<LocateItemInFenceMessage>,
    IRecipient<MergeFenceAsTabMessage>,
    IRecipient<DetachFenceTabMessage>,
    IRecipient<UndoRequestedMessage>,
    IRecipient<RedoRequestedMessage>,
    IRecipient<FencePageChangedMessage>,
    IRecipient<CreateSmartQueryFenceMessage>,
    IRecipient<TogglePeekFencesMessage>,
    IRecipient<QuickPreviewRequestedMessage>,
    IRecipient<ToastActionActivatedMessage>
{
    private const string UserDesktopWatchKey = "__desktop_user__";
    private const string PublicDesktopWatchKey = "__desktop_public__";

    private readonly ConfigService _configService;
    private readonly LayoutBackupService _backupService;
    private readonly PortalWatcherService _watcherService;
    private readonly DesktopDoubleClickHook _doubleClickHook;
    private readonly NativeDesktopIconController _nativeIconController;
    private readonly NativeDesktopShellHookClient _shellHookClient;
    private readonly DesktopLayoutSnapshotService _snapshotService;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly IShellIconService _iconService;
    private readonly ShellChangeNotifyService _shellChangeNotifyService;
    private readonly DiagnosticsExportService _diagnosticsService;
    private readonly IWindowFactory _windowFactory;
    private readonly IToastNotificationService _toastService;
    private readonly IReadOnlyList<IRuleMatcher> _ruleMatchers;
    private readonly IMessenger _messenger;
    private readonly LayoutUndoService _undoService;
    private readonly IUpdateService? _updateService;
    private readonly WidgetHostManager? _widgetHostManager;
    private FishZetaWidgetHostContext? _widgetHostContext;
    private readonly CancellationTokenSource _updateCheckCts = new();
    private readonly CancellationTokenSource _startupGateCts = new();
    private readonly FileLoggerProvider? _fileLoggerProvider;
    private readonly string _logDirectory;
    private readonly ILogger<FenceManager> _logger;
    private readonly List<FenceWindow> _windows = [];

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _saveTimer;
    private AboutWindow? _aboutWindow;
    private QuickSearchWindow? _quickSearchWindow;
    private QuickPreviewWindow? _quickPreviewWindow;
    private DesktopSelectionOverlayWindow? _rightDragOverlay;
    private DesktopDropRepositionRequest? _pendingDropReposition;
    private bool _fencesVisible = true;
    private bool _isPeekModeActive;
    private bool _isStartupRevealPending;
    private List<FenceWindow>? _startupCloakedWindows;
    private List<Task>? _startupLoadTasks;
    private static readonly TimeSpan StartupRevealTimeout = TimeSpan.FromSeconds(4);
    private UpdateStage _lastNotifiedUpdateStage = UpdateStage.Idle;
    private string _currentTopologySignature = "default";
    private string? _lastFrozenSnapshotHash;
    private DesktopLayoutSnapshotPackage? _lastFrozenSnapshot;
    private volatile bool _startupGatePassed;
    private volatile bool _isSessionEnding;
    private volatile bool _disposed;

    public AppConfig Config { get; private set; }
    public bool AreFencesVisible => _fencesVisible;
    public bool IsPeekModeActive => _isPeekModeActive;
    public bool IsLocked => Config.IsLocked;
    public int FenceCount => Config.Fences.Count;
    public bool AreAllFencesRolledUp
    {
        get
        {
            var pageWindows = _windows.Where(w => w.ViewModel.PageIndex == Config.ActivePageIndex).ToList();
            if (pageWindows.Count == 0)
                pageWindows = _windows;
            return pageWindows.Count > 0 && pageWindows.All(w => w.ViewModel.IsRolledUp);
        }
    }
    public int ActivePageIndex => Config.ActivePageIndex;
    public int PageCount => Config.PageCount;
    public bool CanUndo => _undoService.CanUndo;
    public bool CanRedo => _undoService.CanRedo;
    public int UndoCount => _undoService.UndoCount;
    public int RedoCount => _undoService.RedoCount;
    public string? PeekUndoLabel => _undoService.PeekUndoLabel;
    public string? PeekRedoLabel => _undoService.PeekRedoLabel;
    public bool HasAvailableUpdate => _updateService?.HasAvailableUpdate == true;
    public string? AvailableUpdateVersion => _updateService?.CurrentState.LatestManifest?.DisplayVersionWithBuild;

    public bool IsStartupRevealPending => _isStartupRevealPending;

    public event Action? StateUpdated;
    public event Action? StartupFencesRevealed;

    public FenceManager(
        ConfigService configService,
        LayoutBackupService backupService,
        PortalWatcherService watcherService,
        DesktopDoubleClickHook doubleClickHook,
        NativeDesktopIconController nativeIconController,
        DesktopLayoutSnapshotService snapshotService,
        GlobalHotkeyService hotkeyService,
        IShellIconService iconService,
        ShellChangeNotifyService shellChangeNotifyService,
        DiagnosticsExportService diagnosticsService,
        IWindowFactory windowFactory,
        IToastNotificationService toastService,
        IEnumerable<IRuleMatcher> ruleMatchers,
        IMessenger messenger,
        LayoutUndoService? undoService = null,
        IUpdateService? updateService = null,
        FileLoggerProvider? fileLoggerProvider = null,
        ILogger<FenceManager>? logger = null,
        NativeDesktopShellHookClient? shellHookClient = null,
        WidgetHostManager? widgetHostManager = null)
    {
        _configService = configService;
        _backupService = backupService;
        _watcherService = watcherService;
        _doubleClickHook = doubleClickHook;
        _nativeIconController = nativeIconController;
        _shellHookClient = shellHookClient ?? new NativeDesktopShellHookClient();
        _snapshotService = snapshotService;
        _hotkeyService = hotkeyService;
        _iconService = iconService;
        _shellChangeNotifyService = shellChangeNotifyService;
        _diagnosticsService = diagnosticsService;
        _windowFactory = windowFactory;
        _toastService = toastService;
        _ruleMatchers = ruleMatchers.ToList();
        _messenger = messenger;
        _undoService = undoService ?? new LayoutUndoService();
        _updateService = updateService;
        _widgetHostManager = widgetHostManager;
        _fileLoggerProvider = fileLoggerProvider;
        if (_updateService is not null)
            _updateService.StateChanged += OnUpdateStateChanged;
        _logDirectory = fileLoggerProvider?.LogDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FishZeta", "logs");
        _logger = logger ?? NullLogger<FenceManager>.Instance;
        _dispatcher = System.Windows.Application.Current.Dispatcher;
        Config = _configService.Load();

        _saveTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(350),
            DispatcherPriority.Background,
            (_, _) => SaveFromTimer(),
            _dispatcher);

        _messenger.RegisterAll(this);
    }

    public void Receive(ConfigSaveRequestedMessage message) => ScheduleSave();
    public void Receive(MoveItemsToFenceMessage message) => MoveItemsToFence(message.TargetFenceId, message.Paths);
    public void Receive(RemoveItemsFromFenceMessage message)
        => RemoveItemsFromFence(message.SourceFenceId, message.Paths, message.DropScreenX, message.DropScreenY);

    public void Receive(FenceMembershipChangedMessage message)
    {
        SyncNativeIconsAndSave();
    }

    public void Receive(ExplorerRestartedMessage message)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _isSessionEnding)
                return;

            LogMessages.LogExplorerRestarted(_logger);
            _iconService.InvalidateIcons();
            EnsureNativeDesktopVisible();
            foreach (var w in _windows)
            {
                DesktopHostHelper.AttachToDesktopLayer(w);
                w.ViewModel.InvalidateItemIcons();
            }
            _widgetHostManager?.OnExplorerRestarted();

            // Re-attach Concertante immediately if Explorer's desktop SysListView32 is already recreated;
            // fall back to gated retry only if still unavailable or legacy hidden attributes remain.
            SyncNativeIconsAndSave(DesktopShutdownReason.ExplorerRestart);
            if (!_shellHookClient.IsAttached || Config.NativeHiddenAttributes.Count > 0)
            {
                RunExplorerRestartGateAndSyncAsync(_startupGateCts.Token)
                    .SafeFireAndForget(_logger, "ExplorerRestartGate");
            }
        });
    }

    public void Receive(ShellIconsChangedMessage message)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;

            if (message.ChangedPaths is { Count: > 0 } changedPaths)
            {
                var keys = new HashSet<string>(changedPaths.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var p in changedPaths)
                {
                    _iconService.InvalidatePath(p);
                    keys.Add(DesktopCanvasService.NormalizeKey(p));
                }

                foreach (var w in _windows)
                    w.ViewModel.InvalidateItemIcons(keys);
                return;
            }

            if (message.OnlyRecycleBin)
                _iconService.InvalidateVirtualIcons();
            else
                _iconService.InvalidateIcons();

            foreach (var w in _windows)
                w.ViewModel.InvalidateItemIcons(onlyRecycleBin: message.OnlyRecycleBin);
        });
    }

    public void Receive(ClearIconCacheRequestedMessage message)
        => ClearIconCache(message.ClearDisk);

    public void Receive(FenceDeleteRequestedMessage message)
    {
        var win = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(message.FenceId, StringComparison.OrdinalIgnoreCase));
        if (win is not null) DeleteFenceWindow(win);
    }

    public void Receive(FenceSettingsRequestedMessage message)
    {
        var win = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(message.FenceId, StringComparison.OrdinalIgnoreCase));
        if (win is not null) OpenFenceSettings(win);
    }

    public void Receive(GetConfigRequestMessage message) => message.Reply(Config);
    public void Receive(GetVirtualFencesRequestMessage message) => message.Reply(GetVirtualFenceSummaries());
    public void Receive(GetSiblingBoundsRequestMessage message) => message.Reply(GetSiblingBounds(message.ExcludeId));
    public void Receive(GetSnapSettingsRequestMessage message) => message.Reply((Config.GridSnapSize, Config.EdgeSnapDistance));

    public void Receive(PortalPathNavigatedMessage message)
    {
        var win = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(message.FenceId, StringComparison.OrdinalIgnoreCase));
        if (win is not null && win.ViewModel.IsPortal && !string.IsNullOrWhiteSpace(message.ActivePath))
            WatchPortal(win.ViewModel, message.ActivePath);
    }

    public void Receive(LocateItemInFenceMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.FenceId))
            return;

        var win = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(message.FenceId, StringComparison.OrdinalIgnoreCase));
        if (win is null)
            return;

        if (win.ViewModel.PageIndex != Config.ActivePageIndex)
            SwitchToPage(win.ViewModel.PageIndex);

        if (!_fencesVisible)
            SetFencesVisibility(true);

        if (win.ViewModel.IsRolledUp)
            win.ViewModel.IsRolledUp = false;

        if (message.TabIndex is int tabIdx && win.ViewModel.HasTabs && tabIdx != win.ViewModel.ActiveTabIndex)
            win.ViewModel.SelectTab(tabIdx);

        var key = DesktopCanvasService.NormalizeKey(message.ItemPath);
        var match = win.ViewModel.Items.FirstOrDefault(i => i.NormalizedKey.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            win.ViewModel.SelectSingle(match);

        win.FlashFocusHighlight();
    }

    public void Receive(MergeFenceAsTabMessage message)
    {
        var src = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(message.SourceFenceId, StringComparison.OrdinalIgnoreCase));
        var dst = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(message.TargetFenceId, StringComparison.OrdinalIgnoreCase));
        if (src is null || dst is null || ReferenceEquals(src, dst))
            return;

        _undoService.PushUndoPoint(Config, "MergeFenceTab");
        dst.ViewModel.MergeFromFenceModel(src.ViewModel.Model);

        _watcherService.Unwatch(src.ViewModel.Id);
        Config.Fences.Remove(src.ViewModel.Model);
        _windows.Remove(src);
        src.Close();

        if (dst.ViewModel.IsPortal && !string.IsNullOrWhiteSpace(dst.ViewModel.ActivePortalPath))
            WatchPortal(dst.ViewModel, dst.ViewModel.ActivePortalPath);
        else
            _watcherService.Unwatch(dst.ViewModel.Id);

        SyncNativeIconsAndSave();
        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public void Receive(DetachFenceTabMessage message)
    {
        var win = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(message.FenceId, StringComparison.OrdinalIgnoreCase));
        if (win is null || !win.ViewModel.HasTabs)
            return;

        _undoService.PushUndoPoint(Config, "DetachFenceTab");
        var detached = win.ViewModel.DetachTab(message.TabIndex);
        if (detached is null)
            return;

        if (win.ViewModel.IsPortal && !string.IsNullOrWhiteSpace(win.ViewModel.ActivePortalPath))
            WatchPortal(win.ViewModel, win.ViewModel.ActivePortalPath);
        else
            _watcherService.Unwatch(win.ViewModel.Id);

        Config.Fences.Add(detached);
        CreateAndShowWindow(detached);
        SyncNativeIconsAndSave();
        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public void Receive(UndoRequestedMessage message) => UndoLayoutAction();
    public void Receive(RedoRequestedMessage message) => RedoLayoutAction();

    public void Receive(FencePageChangedMessage message)
    {
        ApplyPageAndVisibilityToWindows();
        StateUpdated?.Invoke();
    }

    public void Receive(CreateSmartQueryFenceMessage message)
        => CreateSmartQueryFence(message.Kind, message.Title, message.Filter, message.Days, message.Roots, message.Recursive);

    public void Receive(TogglePeekFencesMessage message) => TogglePeekFences();

    public void Receive(ToastActionActivatedMessage message)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;
            switch (message.ActionId)
            {
                case "restart_admin":
                    RestartAsAdministrator(() => System.Windows.Application.Current?.Shutdown());
                    break;
                case "open_folder":
                    if (!string.IsNullOrWhiteSpace(message.ActionArg))
                        OpenExplorerTarget(message.ActionArg);
                    break;
                case "open_update":
                    OpenAbout();
                    break;
                case "open_backups":
                    OpenBackupManager();
                    break;
                case "open_logs":
                    OpenLogDirectory();
                    break;
            }
        });
    }

    private static void OpenExplorerTarget(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true
                });
            }
            else if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore shell launch error
        }
    }

    public void Initialize()
    {
        var sw = Stopwatch.StartNew();

        _fileLoggerProvider?.SetMinimumLevel(Config.VerboseLoggingEnabled ? LogLevel.Debug : LogLevel.Information);
        _iconService.PauseInFullScreen = Config.PauseInFullScreen;
        _iconService.EnableDiskThumbnailCache = Config.EnableDiskThumbnailCache;

        var migrated = LegacyVaultMigration.MigrateBackToDesktopIfNeeded(Config);
        if (migrated > 0)
        {
            LogMessages.LogLegacyVaultMigrated(_logger, migrated);
            _configService.Save(Config);
        }

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        if (ThemeService.Current is not null)
            ThemeService.Current.ThemeChanged += OnThemeChanged;

        _currentTopologySignature = MonitorHelper.GetMonitorTopologySignature();
        if (Config.EnableMonitorProfiles)
            MonitorProfileService.TryApplyTopologyLayout(Config, _currentTopologySignature, out _);

        ClampAllFencesToVisibleMonitors();
        EnsureNativeDesktopVisible();

        // Initialize Concertante callback sink and attach immediately so fenced icons never flash on startup.
        _shellHookClient.EnsureCallbackSink();
        _shellHookClient.DesktopDoubleClicked += OnNativeDesktopDoubleClicked;
        _shellHookClient.RightDragUpdated += OnNativeRightDragUpdated;
        _shellHookClient.RightDragCompleted += OnNativeRightDragCompleted;
        _shellHookClient.RightDragCancelled += OnNativeRightDragCancelled;
        SyncNativeIconsAndSave();

        _isStartupRevealPending = true;
        _startupCloakedWindows = [];
        _startupLoadTasks = [];
        RebuildAllFenceWindows();
        if (_widgetHostManager is not null)
        {
            _widgetHostContext ??= new FishZetaWidgetHostContext(this, GetSiblingBounds);
            _widgetHostManager.Initialize(_widgetHostContext, Config.Widgets);
        }

        _doubleClickHook.ShouldSuppress = () => Config.PauseInFullScreen && FullScreenMonitorHelper.IsFullScreenAppRunning();
        _doubleClickHook.DesktopDoubleClicked += OnDesktopDoubleClicked;
        SyncDoubleClickFallbackHook();
        _doubleClickHook.Start();

        _ = _dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (!_disposed)
                _toastService.Start();
        });
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;
        _hotkeyService.RegistrationConflictsDetected += OnHotkeyConflictsDetected;
        _hotkeyService.Start(Config);
        _shellChangeNotifyService.Start();

        ConfigureDesktopWatchers();

        // Defer destructive desktop organization and icon hiding until DesktopStartupGate
        // confirms Explorer desktop enumeration has stabilized and topology is matched/transformed.
        StartupService.RepairStalePathIfNeeded(_logger);
        StartupService.ClearOneTimeRestore(_logger);

        RunStartupGateAndSyncAsync(_startupGateCts.Token)
            .SafeFireAndForget(_logger, "DesktopStartupGate");

        LogMessages.LogManagerInitialized(_logger, Config.Fences.Count, Config.HideFencedNativeIcons);
        LogMessages.LogOperationTiming(_logger, "FenceManager.Initialize", sw.Elapsed.TotalMilliseconds);
        BeginStartupFencesReveal();
        StateUpdated?.Invoke();

        if (_updateService is not null)
        {
            Task.Run(() => _updateService.CleanupOldUpdateArtifacts())
                .SafeFireAndForget(_logger, "CleanupOldUpdateArtifacts");
            RunDelayedStartupUpdateCheckAsync(_updateCheckCts.Token)
                .SafeFireAndForget(_logger, "StartupUpdateCheck");
        }
    }

    private void BeginStartupFencesReveal()
    {
        var cloakedWindows = _startupCloakedWindows;
        var loadTasks = _startupLoadTasks;
        _startupCloakedWindows = null;
        _startupLoadTasks = null;

        if (cloakedWindows is null || cloakedWindows.Count == 0)
        {
            _isStartupRevealPending = false;
            StartupFencesRevealed?.Invoke();
            return;
        }

        var waitTasks = new List<Task>(cloakedWindows.Count + (loadTasks?.Count ?? 0));
        foreach (var win in cloakedWindows)
        {
            if (!win.IsLoaded)
                waitTasks.Add(WaitForWindowLoadedAsync(win));
        }

        if (loadTasks is not null)
            waitTasks.AddRange(loadTasks);

        RevealStartupFencesAsync(cloakedWindows, waitTasks, _updateCheckCts.Token)
            .SafeFireAndForget(_logger, "RevealStartupFences");
    }

    private static Task WaitForWindowLoadedAsync(Window window)
    {
        if (window.IsLoaded)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler? onLoaded = null;
        EventHandler? onClosed = null;

        void Complete()
        {
            if (onLoaded is not null)
                window.Loaded -= onLoaded;
            if (onClosed is not null)
                window.Closed -= onClosed;
            tcs.TrySetResult();
        }

        onLoaded = (_, _) => Complete();
        onClosed = (_, _) => Complete();
        window.Loaded += onLoaded;
        window.Closed += onClosed;

        if (window.IsLoaded)
            Complete();

        return tcs.Task;
    }

    internal static async Task WaitAllWithTimeoutAsync(
        IReadOnlyCollection<Task> tasks,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (tasks.Count == 0)
            return;

        var allTask = Task.WhenAll(tasks);
        try
        {
            await allTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Reveal windows even if a slow portal/network share has not finished loading
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Individual load task failures must not prevent revealing fences
        }
    }

    private async Task RevealStartupFencesAsync(
        List<FenceWindow> cloakedWindows,
        List<Task> waitTasks,
        CancellationToken cancellationToken)
    {
        if (waitTasks.Count > 0)
            await WaitAllWithTimeoutAsync(waitTasks, StartupRevealTimeout, cancellationToken).ConfigureAwait(false);

        if (_disposed || cancellationToken.IsCancellationRequested)
            return;

        // Wait for WPF Loaded callbacks (backdrop, clip, tab indicator, edge dock) and initial render pass to finish
        await _dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, cancellationToken);
        await _dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render, cancellationToken);

        await _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
                return;

            _isStartupRevealPending = false;
            var showAny = _fencesVisible;
            foreach (var win in cloakedWindows)
            {
                if (!_windows.Contains(win))
                {
                    win.CompleteDeferredStartupReveal();
                    continue;
                }

                var shouldShow = showAny && win.ViewModel.PageIndex == Config.ActivePageIndex;
                if (shouldShow)
                {
                    win.Visibility = Visibility.Visible;
                    DesktopHostHelper.SendToFenceLayer(new WindowInteropHelper(win).Handle);
                    win.CompleteDeferredStartupReveal();
                }
                else
                {
                    win.Visibility = Visibility.Collapsed;
                    win.CompleteDeferredStartupReveal();
                }
            }

            ApplyPageAndVisibilityToWindows();
            StartupFencesRevealed?.Invoke();
        }, DispatcherPriority.Normal, cancellationToken);
    }

    private void OnUpdateStateChanged(UpdateStateSnapshot snapshot)
    {
        if (_disposed)
            return;

        // Skip high-frequency Downloading progress ticks for tray state refresh unless the stage changed
        if (snapshot.Stage == UpdateStage.Downloading && _lastNotifiedUpdateStage == UpdateStage.Downloading)
            return;

        _lastNotifiedUpdateStage = snapshot.Stage;
        StateUpdated?.Invoke();
    }

    private async Task RunStartupGateAndSyncAsync(CancellationToken cancellationToken)
    {
        var savedSnapshot = _snapshotService.LoadSessionSnapshot(out var hashValid);
        var needsStartupGate = savedSnapshot?.PendingRestoreAfterShutdown == true
                               || Config.NativeHiddenAttributes.Count > 0
                               || Config.AutoOrganizeEnabled
                               || !_shellHookClient.IsAttached;

        if (!needsStartupGate)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || _isSessionEnding)
                    return;

                _startupGatePassed = true;
                SyncNativeIconsAndSave();
            }, DispatcherPriority.Normal, cancellationToken);
            return;
        }

        var gate = new DesktopStartupGate(
            captureShellSnapshot: () => _nativeIconController.CaptureDesktopSnapshot(),
            getCurrentTopology: MonitorHelper.GetDisplayTopologySnapshot,
            shouldAbort: () => _disposed || _isSessionEnding);

        StartupGateResult gateResult;
        try
        {
            gateResult = await gate.WaitForReadyAsync(savedSnapshot, hashValid, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || _isSessionEnding || cancellationToken.IsCancellationRequested)
            return;

        Dictionary<string, DesktopIconPos>? effectiveExpected = null;
        var topology = gateResult.CurrentTopology;
        if (savedSnapshot?.Positions is { Count: > 0 } && hashValid)
        {
            effectiveExpected = gateResult.CoordinatesTransformed
                ? MonitorHelper.TransformPositionsForTopology(
                    savedSnapshot.Positions,
                    savedSnapshot.DisplayTopology,
                    topology)
                : new Dictionary<string, DesktopIconPos>(savedSnapshot.Positions, StringComparer.OrdinalIgnoreCase);
        }

        var visibleKeysToCheck = effectiveExpected is not null
            ? effectiveExpected.Keys.Except(Config.NativeHiddenAttributes.Keys, StringComparer.OrdinalIgnoreCase).ToList()
            : [];

        var (mismatchCount, samples) = effectiveExpected is not null
            ? DesktopLifecycleTelemetry.ComputeMismatchSummary(
                visibleKeysToCheck,
                beforePositions: null,
                afterPositions: gateResult.LiveSnapshot.Positions,
                expectedPositions: effectiveExpected,
                thresholdPx: DesktopLifecycleTelemetry.DefaultMismatchThresholdPx,
                maxSamples: DesktopLifecycleTelemetry.DefaultMaxDiffSamples)
            : (0, []);

        DesktopLifecycleTelemetry.LogEvent(
            _logger,
            DesktopLifecycleTelemetry.CreateRecord(
                phase: DesktopLifecyclePhase.StartupGate,
                shutdownReason: savedSnapshot?.ShutdownReason ?? DesktopShutdownReason.None,
                snapshotVer: savedSnapshot?.SnapshotVersion ?? DesktopLayoutSnapshotService.CurrentSnapshotVersion,
                snapshotHash: savedSnapshot?.ContentHash ?? "none",
                displayTopology: topology.ToLogString(),
                autoArrange: gateResult.LiveSnapshot.AutoArrange,
                iconCount: gateResult.LiveSnapshot.Positions.Count,
                mismatchCount: mismatchCount,
                sampleDiff: samples));

        await _dispatcher.InvokeAsync(() =>
        {
            if (_disposed || _isSessionEnding)
                return;

            _startupGatePassed = true;
            EnsureNativeDesktopVisible();
            foreach (var w in _windows)
                DesktopHostHelper.AttachToDesktopLayer(w);

            if (effectiveExpected is not null)
            {
                if (gateResult.CoordinatesTransformed)
                {
                    var transformedParked = MonitorHelper.TransformPositionsForTopology(
                        Config.NativeIconPositions,
                        savedSnapshot?.DisplayTopology,
                        topology);
                    Config.NativeIconPositions = transformedParked;
                }

                // Backfill missing coordinates for currently parked keys from the verified session snapshot
                foreach (var hiddenKey in Config.NativeHiddenAttributes.Keys)
                {
                    if (!Config.NativeIconPositions.ContainsKey(hiddenKey)
                        && effectiveExpected.TryGetValue(hiddenKey, out var savedPos))
                    {
                        Config.NativeIconPositions[hiddenKey] = new DesktopIconPos { X = savedPos.X, Y = savedPos.Y };
                    }
                }
            }

            if (savedSnapshot?.PendingRestoreAfterShutdown == true)
            {
                var reason = savedSnapshot.ShutdownReason ?? DesktopShutdownReason.Shutdown;
                if (!Config.HideFencedNativeIcons)
                {
                    _nativeIconController.RestoreAllHiddenIcons(
                        Config,
                        notifyShell: true,
                        waitForPositionRestore: false,
                        persistAfterPositionRestore: ScheduleSave,
                        shutdownReason: reason,
                        snapshotHash: savedSnapshot.ContentHash,
                        snapshotVersion: savedSnapshot.SnapshotVersion,
                        targetTopology: topology);
                    _snapshotService.ClearPendingShutdownRestore(DesktopLifecyclePhase.RestoreApply, reason);
                }
                else
                {
                    if (!gateResult.LiveSnapshot.AutoArrange
                        && effectiveExpected is not null
                        && mismatchCount > 0)
                    {
                        var visibleTargets = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
                        foreach (var k in visibleKeysToCheck)
                        {
                            if (effectiveExpected.TryGetValue(k, out var pos))
                                visibleTargets[k] = pos;
                        }

                        if (visibleTargets.Count > 0)
                        {
                            _nativeIconController.ApplyPositions(visibleTargets);
                            var afterApply = _nativeIconController.CaptureDesktopSnapshot();
                            var (postMismatch, postSamples) = DesktopLifecycleTelemetry.ComputeMismatchSummary(
                                visibleTargets.Keys,
                                gateResult.LiveSnapshot.Positions,
                                afterApply.Positions,
                                visibleTargets,
                                thresholdPx: DesktopLifecycleTelemetry.DefaultMismatchThresholdPx,
                                maxSamples: DesktopLifecycleTelemetry.DefaultMaxDiffSamples);
                            DesktopLifecycleTelemetry.LogEvent(
                                _logger,
                                DesktopLifecycleTelemetry.CreateRecord(
                                    phase: DesktopLifecyclePhase.RestoreApply,
                                    shutdownReason: reason,
                                    snapshotVer: savedSnapshot.SnapshotVersion,
                                    snapshotHash: savedSnapshot.ContentHash,
                                    displayTopology: topology.ToLogString(),
                                    autoArrange: afterApply.AutoArrange,
                                    iconCount: visibleTargets.Count,
                                    mismatchCount: postMismatch,
                                    sampleDiff: postSamples));
                        }
                    }

                    _snapshotService.ClearPendingShutdownRestore(DesktopLifecyclePhase.StartupGate, reason);
                }
            }

            var organizedCount = 0;
            if (Config.AutoOrganizeEnabled)
                organizedCount = OrganizeDesktopNow();

            if (organizedCount == 0)
            {
                SyncNativeIconsAndSave();
            }

            SaveNormalSessionSnapshot(gateResult.LiveSnapshot, topology);
        }, DispatcherPriority.Normal, cancellationToken);
    }

    private async Task RunExplorerRestartGateAndSyncAsync(CancellationToken cancellationToken)
    {
        var savedSnapshot = _snapshotService.LoadSessionSnapshot(out var hashValid);
        var gate = new DesktopStartupGate(
            captureShellSnapshot: () => _nativeIconController.CaptureDesktopSnapshot(),
            getCurrentTopology: MonitorHelper.GetDisplayTopologySnapshot,
            shouldAbort: () => _disposed || _isSessionEnding);

        StartupGateResult gateResult;
        try
        {
            gateResult = await gate.WaitForReadyAsync(savedSnapshot, hashValid, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || _isSessionEnding || cancellationToken.IsCancellationRequested)
            return;

        DesktopLifecycleTelemetry.LogEvent(
            _logger,
            DesktopLifecycleTelemetry.CreateRecord(
                phase: DesktopLifecyclePhase.StartupGate,
                shutdownReason: DesktopShutdownReason.ExplorerRestart,
                snapshotVer: savedSnapshot?.SnapshotVersion ?? DesktopLayoutSnapshotService.CurrentSnapshotVersion,
                snapshotHash: savedSnapshot?.ContentHash ?? "none",
                displayTopology: gateResult.CurrentTopology.ToLogString(),
                autoArrange: gateResult.LiveSnapshot.AutoArrange,
                iconCount: gateResult.LiveSnapshot.Positions.Count,
                mismatchCount: 0,
                sampleDiff: []));

        await _dispatcher.InvokeAsync(() =>
        {
            if (_disposed || _isSessionEnding)
                return;

            _startupGatePassed = true;
            EnsureNativeDesktopVisible();
            SyncNativeIconsAndSave(DesktopShutdownReason.ExplorerRestart);
        }, DispatcherPriority.Normal, cancellationToken);
    }

    private void SaveNormalSessionSnapshot(DesktopShellSnapshot shellSnapshot, MonitorTopologySnapshot topology)
    {
        if (_disposed || _isSessionEnding || !shellSnapshot.IsAvailable)
            return;

        var saved = _snapshotService.SaveSessionSnapshotNormal(
            shellSnapshot.Positions,
            Config.NativeIconPositions,
            Config.NativeHiddenAttributes.Keys,
            topology,
            shellSnapshot.AutoArrange,
            shellSnapshot.SnapToGrid,
            isSessionEnding: _isSessionEnding);

        if (saved is not null)
        {
            DesktopLifecycleTelemetry.LogEvent(
                _logger,
                DesktopLifecycleTelemetry.CreateRecord(
                    phase: DesktopLifecyclePhase.NormalSave,
                    shutdownReason: DesktopShutdownReason.None,
                    snapshotVer: saved.SnapshotVersion,
                    snapshotHash: saved.ContentHash,
                    displayTopology: topology.ToLogString(),
                    autoArrange: shellSnapshot.AutoArrange,
                    iconCount: saved.Positions.Count,
                    mismatchCount: 0,
                    sampleDiff: []));
        }
    }

    private async Task RunDelayedStartupUpdateCheckAsync(CancellationToken cancellationToken)
    {
        if (_updateService is null)
            return;

        var autoCheckEnabled = Config.AutoCheckUpdatesEnabled;
        var lastCheckUtc = Config.LastUpdateCheckUtc;
        var customFeedUrl = Config.CustomUpdateFeedUrl;

        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (_disposed || cancellationToken.IsCancellationRequested)
            return;

        if (!UpdateService.ShouldRunAutoCheck(autoCheckEnabled, lastCheckUtc, DateTimeOffset.UtcNow))
            return;

        var result = await _updateService
            .CheckForUpdatesAsync(customFeedUrl, isManual: false, cancellationToken)
            .ConfigureAwait(false);

        if (_disposed || cancellationToken.IsCancellationRequested)
            return;

        if (result.Status is UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.UpToDate)
        {
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;

                Config.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
                ScheduleSave();

                if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Manifest is not null)
                {
                    _messenger.Send(new TrayNotificationMessage(
                        Strings.Update_ToastTitle,
                        string.Format(Strings.Update_ToastBodyFormat, result.Manifest.DisplayVersionWithBuild),
                        ActionId: "open_update",
                        ActionLabel: Strings.Update_ToastActionView));
                }
            });
        }
    }

    private void OnDesktopDoubleClicked()
        => _ = _dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
                ToggleFencesVisibility();
        });

    private void OnNativeDesktopDoubleClicked(int screenX, int screenY)
    {
        if (_disposed || !Config.DoubleClickDesktopToHide)
            return;
        if (Config.PauseInFullScreen && FullScreenMonitorHelper.IsFullScreenAppRunning())
            return;
        ToggleFencesVisibility();
    }

    private void OnNativeRightDragUpdated(DesktopScreenRect screenRect)
    {
        if (_disposed || Config.IsLocked)
            return;

        _rightDragOverlay ??= new DesktopSelectionOverlayWindow();
        _rightDragOverlay.UpdateSelectionRect(screenRect);
    }

    private void OnNativeRightDragCancelled()
    {
        _rightDragOverlay?.HideOverlay();
    }

    private void OnNativeRightDragCompleted(DesktopScreenRect screenRect, IReadOnlyList<string> capturedPaths)
    {
        _rightDragOverlay?.HideOverlay();
        if (_disposed || Config.IsLocked)
            return;

        if (screenRect.Width < 48 && screenRect.Height < 48 && capturedPaths.Count == 0)
            return;

        var (scaleX, scaleY) = MonitorHelper.GetPrimaryMonitorDpiScale();
        var dipX = screenRect.Left / scaleX;
        var dipY = screenRect.Top / scaleY;
        var dipW = Math.Max(FenceViewModel.MinWidth, Math.Max(240.0, screenRect.Width / scaleX));
        var dipH = Math.Max(FenceViewModel.MinExpandedHeight, Math.Max(180.0, screenRect.Height / scaleY));

        var workAreas = MonitorHelper.GetAllMonitorWorkAreasInDips();
        var clamped = workAreas.Count > 0
            ? SnapLayoutEngine.ClampToVisibleBounds(new RectBox(dipX, dipY, dipW, dipH), workAreas)
            : new RectBox(dipX, dipY, dipW, dipH);

        CreateVirtualFenceFromRect(clamped, capturedPaths);
    }

    private FenceWindow CreateVirtualFenceFromRect(RectBox rect, IReadOnlyList<string> capturedPaths)
    {
        _undoService.PushUndoPoint(Config, "RightDragCreateFence");

        var existingFenced = DesktopCanvasService.CollectFencedPaths(Config);
        var items = new List<FenceItemModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in capturedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            if (!SystemShellIcons.IsShellVirtualPath(raw) && AutoRuleEngine.ShouldIgnore(raw))
                continue;
            var key = DesktopCanvasService.NormalizeKey(raw);
            if (string.IsNullOrEmpty(key) || existingFenced.Contains(key) || !seen.Add(key))
                continue;

            items.Add(new FenceItemModel { Path = raw });
        }

        var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
        var model = new FenceModel
        {
            Title = string.Format(Strings.Fence_DefaultNewTitleFormat, _windows.Count + 1),
            Kind = FenceKind.Virtual,
            PageIndex = Config.ActivePageIndex,
            X = rect.X,
            Y = rect.Y,
            Width = rect.Width,
            Height = rect.Height,
            ExpandedHeight = rect.Height,
            BackgroundHex = bg,
            HeaderHex = header,
            TextHex = text,
            BorderHex = border,
            Items = items
        };

        Config.Fences.Add(model);
        var window = CreateAndShowWindow(model);
        if (!_fencesVisible)
            SetFencesVisibility(true);

        SyncNativeIconsAndSave();
        ScheduleSave();
        StateUpdated?.Invoke();
        window.BeginRename();
        return window;
    }

    private void SyncDoubleClickFallbackHook()
    {
        // When Concertante is attached, Explorer's SysListView32 delivers WM_LBUTTONDBLCLK directly
        // without a system-wide WH_MOUSE_LL hook or cross-process VirtualAllocEx hit-testing.
        _doubleClickHook.Enabled = Config.DoubleClickDesktopToHide && !_shellHookClient.IsAttached;
    }

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleFences:
                ToggleFencesVisibility();
                break;
            case HotkeyAction.QuickSearch:
                OpenQuickSearch();
                break;
            case HotkeyAction.ToggleRollUpAll:
                ToggleRollUpAllFences();
                break;
            case HotkeyAction.ToggleLock:
                ToggleLock();
                break;
            case HotkeyAction.NextPage:
                NextPage();
                break;
            case HotkeyAction.PrevPage:
                PrevPage();
                break;
            case HotkeyAction.PeekFences:
                TogglePeekFences();
                break;
        }
    }

    private void OnHotkeyConflictsDetected(IReadOnlyDictionary<HotkeyAction, string> conflicts)
    {
        static string LocalizeAction(HotkeyAction action) => action switch
        {
            HotkeyAction.ToggleFences => Strings.Rules_LabelHotkeyToggleFences,
            HotkeyAction.QuickSearch => Strings.Rules_LabelHotkeyQuickSearch,
            HotkeyAction.ToggleRollUpAll => Strings.Rules_LabelHotkeyRollUpAll,
            HotkeyAction.ToggleLock => Strings.Rules_LabelHotkeyToggleLock,
            HotkeyAction.NextPage => Strings.Tray_NextPage,
            HotkeyAction.PrevPage => Strings.Tray_PrevPage,
            HotkeyAction.PeekFences => Strings.Rules_HotkeyPeekFences,
            _ => action.ToString()
        };

        var summary = string.Join(", ", conflicts.Select(kv => $"{LocalizeAction(kv.Key)} ({kv.Value})"));
        _messenger.Send(new TrayNotificationMessage(
            Strings.Notify_HotkeyConflictTitle,
            string.Format(Strings.Notify_HotkeyConflictBodyFormat, summary),
            IsWarning: true));
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _isSessionEnding)
                return;

            var newTopology = MonitorHelper.GetMonitorTopologySignature();
            if (Config.EnableMonitorProfiles && !string.Equals(_currentTopologySignature, newTopology, StringComparison.OrdinalIgnoreCase))
            {
                MonitorProfileService.SaveCurrentTopologyLayout(Config, _currentTopologySignature);
                _currentTopologySignature = newTopology;

                if (MonitorProfileService.TryApplyTopologyLayout(Config, newTopology, out var applied))
                {
                    foreach (var win in _windows)
                        win.ViewModel.SyncFromModelLayout();
                    _widgetHostManager?.SyncAllFromConfigLayout();

                    _messenger.Send(new TrayNotificationMessage(
                        Strings.Notify_DesktopLayoutTitle,
                        string.Format(Strings.Notify_MonitorProfileAppliedFormat, applied)));
                }
            }

            ClampAllFencesToVisibleMonitors();
            foreach (var win in _windows)
                win.ViewModel.RefreshIconResolution();
            ApplyPageAndVisibilityToWindows();
            if (_startupGatePassed)
                SyncNativeIconsAndSave();
        });
    }

    private void ClampAllFencesToVisibleMonitors()
    {
        var workAreas = MonitorHelper.GetAllMonitorWorkAreasInDips();
        if (workAreas.Count == 0)
            return;

        var changed = false;
        foreach (var fence in Config.Fences)
        {
            var effectiveH = fence.IsRolledUp ? FenceViewModel.HeaderHeight : fence.Height;
            var clamped = SnapLayoutEngine.ClampToVisibleBounds(
                new RectBox(fence.X, fence.Y, fence.Width, effectiveH),
                workAreas);

            if (Math.Abs(fence.X - clamped.X) > 0.5 || Math.Abs(fence.Y - clamped.Y) > 0.5
                || Math.Abs(fence.Width - clamped.Width) > 0.5 || Math.Abs(effectiveH - clamped.Height) > 0.5)
            {
                fence.X = clamped.X;
                fence.Y = clamped.Y;
                fence.Width = clamped.Width;
                if (!fence.IsRolledUp)
                {
                    fence.Height = clamped.Height;
                    fence.ExpandedHeight = clamped.Height;
                }
                changed = true;

                var openWin = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(fence.Id, StringComparison.OrdinalIgnoreCase));
                openWin?.ViewModel.SyncFromModelLayout();
            }
        }

        foreach (var widget in Config.Widgets)
        {
            var clamped = SnapLayoutEngine.ClampToVisibleBounds(
                new RectBox(widget.X, widget.Y, widget.Width, widget.Height),
                workAreas);
            if (Math.Abs(widget.X - clamped.X) > 0.5 || Math.Abs(widget.Y - clamped.Y) > 0.5
                || Math.Abs(widget.Width - clamped.Width) > 0.5 || Math.Abs(widget.Height - clamped.Height) > 0.5)
            {
                widget.X = clamped.X;
                widget.Y = clamped.Y;
                widget.Width = clamped.Width;
                widget.Height = clamped.Height;
                changed = true;
            }
        }
        _widgetHostManager?.SyncAllFromConfigLayout();

        if (changed)
            ScheduleSave();
    }

    private void EnsureNativeDesktopVisible()
    {
        if (Config.NativeHiddenAttributes.Count > 0
            && _nativeIconController.RestoreAllHiddenIcons(Config, persistAfterPositionRestore: ScheduleSave))
        {
            SaveImmediate();
        }

        if (!DesktopHostHelper.AreDesktopIconsVisible())
            DesktopHostHelper.SetDesktopIconsVisible(true);
    }

    public void PrepareForSessionEnding(ReasonSessionEnding reason = ReasonSessionEnding.Shutdown)
    {
        _isSessionEnding = true;
        _saveTimer.Stop();
        try { _startupGateCts.Cancel(); } catch (ObjectDisposedException) { }
        _nativeIconController.CancelPendingPositionRestore();
        _shellHookClient.DisableOrDetach();

        var shutdownReason = DesktopShutdownReason.FromSessionEnding(reason);
        var fallbackTopology = _nativeIconController.LastValidTopology ?? MonitorHelper.GetDisplayTopologySnapshot();
        var fallbackAutoArrange = _nativeIconController.LastValidShellSnapshot?.AutoArrange ?? false;
        var fallbackSnapToGrid = _nativeIconController.LastValidShellSnapshot?.SnapToGrid ?? false;
        var pendingRestore = Config.NativeHiddenAttributes.Count > 0;

        // Zero COM calls: freeze last valid layout snapshot and keep hidden tracking intact across shutdown
        // so Explorer does not scramble fenced icons before FishZeta (or RunOnce --restore) takes over.
        var frozen = _snapshotService.FreezeSessionSnapshotForShutdown(
            Config.NativeIconPositions,
            Config.NativeHiddenAttributes.Keys,
            fallbackTopology,
            fallbackAutoArrange,
            fallbackSnapToGrid,
            shutdownReason,
            pendingRestoreAfterShutdown: pendingRestore);

        _lastFrozenSnapshot = frozen;
        _lastFrozenSnapshotHash = frozen.ContentHash;

        if (pendingRestore && !StartupService.IsEnabled(_logger))
            StartupService.ScheduleOneTimeRestore(_logger);
        else
            StartupService.ClearOneTimeRestore(_logger);

        DesktopLifecycleTelemetry.LogEvent(
            _logger,
            DesktopLifecycleTelemetry.CreateRecord(
                phase: DesktopLifecyclePhase.QueryEndSession,
                shutdownReason: shutdownReason,
                snapshotVer: frozen.SnapshotVersion,
                snapshotHash: frozen.ContentHash,
                displayTopology: (frozen.DisplayTopology ?? fallbackTopology).ToLogString(),
                autoArrange: frozen.AutoArrange,
                iconCount: frozen.Positions.Count,
                mismatchCount: 0,
                sampleDiff: []));
    }

    public void ConfirmSessionEnding(ReasonSessionEnding reason = ReasonSessionEnding.Shutdown)
    {
        var shutdownReason = DesktopShutdownReason.FromSessionEnding(reason);
        var frozen = _lastFrozenSnapshot;
        var topologyStr = frozen?.DisplayTopology?.ToLogString()
                          ?? (_nativeIconController.LastValidTopology ?? MonitorHelper.GetDisplayTopologySnapshot()).ToLogString();

        DesktopLifecycleTelemetry.LogEvent(
            _logger,
            DesktopLifecycleTelemetry.CreateRecord(
                phase: DesktopLifecyclePhase.EndSession,
                shutdownReason: shutdownReason,
                snapshotVer: frozen?.SnapshotVersion ?? DesktopLayoutSnapshotService.CurrentSnapshotVersion,
                snapshotHash: _lastFrozenSnapshotHash ?? frozen?.ContentHash ?? "none",
                displayTopology: topologyStr,
                autoArrange: frozen?.AutoArrange ?? _nativeIconController.LastValidShellSnapshot?.AutoArrange ?? false,
                iconCount: frozen?.Positions.Count ?? Config.NativeIconPositions.Count,
                mismatchCount: 0,
                sampleDiff: []));
    }

    public void CancelSessionEnding()
    {
        if (!_isSessionEnding || _disposed)
            return;

        _isSessionEnding = false;
        _lastFrozenSnapshot = null;
        _lastFrozenSnapshotHash = null;
        StartupService.ClearOneTimeRestore(_logger);
        _snapshotService.ClearPendingShutdownRestore(
            DesktopLifecyclePhase.EndSession,
            DesktopShutdownReason.SessionEndCancelled);
        EnsureNativeDesktopVisible();
        SyncNativeIconsAndSave();
    }

    public void RestoreNativeDesktopIfHiddenByUs(
        bool waitForPositionRestore = false,
        bool notifyShell = true,
        string shutdownReason = DesktopShutdownReason.NormalExit)
    {
        _shellHookClient.DisableOrDetach();

        if (waitForPositionRestore)
            _nativeIconController.FlushPendingPositionRestore();

        if (_nativeIconController.RestoreAllHiddenIcons(
            Config,
            notifyShell: notifyShell,
            waitForPositionRestore: waitForPositionRestore,
            shutdownReason: shutdownReason))
        {
            LogMessages.LogRestoredHiddenIcons(_logger);
        }
    }

    private void SyncNativeIconsAndSave() => SyncNativeIconsAndSave(DesktopShutdownReason.None);

    private void SyncNativeIconsAndSave(string shutdownReason)
    {
        if (_disposed || _isSessionEnding)
            return;

        if (Config.NativeHiddenAttributes.Count > 0
            && _nativeIconController.RestoreAllHiddenIcons(
                Config,
                persistAfterPositionRestore: ScheduleSave,
                shutdownReason: shutdownReason))
        {
            ScheduleSave();
        }

        var reposition = _pendingDropReposition;
        _pendingDropReposition = null;

        _shellHookClient.SyncDesktopState(
            fencedPaths: Config.HideFencedNativeIcons ? DesktopCanvasService.CollectFencedPaths(Config) : [],
            hideFencedIcons: Config.HideFencedNativeIcons,
            notifyDoubleClick: Config.DoubleClickDesktopToHide,
            enableRightDragCreateFence: !Config.IsLocked,
            reposition: reposition,
            enableLabFencesLayout: Config.EnableLabFencesLayoutEngine);

        SyncDoubleClickFallbackHook();
    }

    public void SyncNativeIconsNow()
        => SyncNativeIconsAndSave();

    public void RestoreAllParkedNativeIconsNow()
    {
        var restoredLegacy = _nativeIconController.RestoreAllHiddenIcons(Config, persistAfterPositionRestore: ScheduleSave);
        if (restoredLegacy)
            SaveImmediate();

        _shellHookClient.DisableOrDetach();
        if (!DesktopHostHelper.AreDesktopIconsVisible())
            DesktopHostHelper.SetDesktopIconsVisible(true);

        StateUpdated?.Invoke();
    }

    public void ToggleHideFencedNativeIcons()
    {
        Config.HideFencedNativeIcons = !Config.HideFencedNativeIcons;
        SyncNativeIconsAndSave();
        SaveImmediate();
        StateUpdated?.Invoke();
    }

    private void RebuildAllFenceWindows()
    {
        foreach (var win in _windows.ToList())
        {
            _watcherService.Unwatch(win.ViewModel.Id);
            win.Close();
        }
        _windows.Clear();

        foreach (var fenceModel in Config.Fences)
            CreateAndShowWindow(fenceModel);
    }

    public FenceWindow CreateVirtualFence(string? title = null, double? atX = null, double? atY = null)
    {
        var wa = SystemParameters.WorkArea;
        var offset = (_windows.Count % 6) * 28;
        var x = atX ?? Math.Min(wa.Left + 440 + offset, Math.Max(wa.Left, wa.Right - 360));
        var y = atY ?? Math.Min(wa.Top + 80 + offset, Math.Max(wa.Top, wa.Bottom - 260));

        var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
        var model = new FenceModel
        {
            Title = string.IsNullOrWhiteSpace(title) ? string.Format(Strings.Fence_DefaultNewTitleFormat, _windows.Count + 1) : title.Trim(),
            Kind = FenceKind.Virtual,
            PageIndex = Config.ActivePageIndex,
            X = x,
            Y = y,
            Width = 336,
            Height = 252,
            ExpandedHeight = 252,
            BackgroundHex = bg,
            HeaderHex = header,
            TextHex = text,
            BorderHex = border
        };

        Config.Fences.Add(model);
        var window = CreateAndShowWindow(model);
        if (!_fencesVisible)
            SetFencesVisibility(true);

        ScheduleSave();
        StateUpdated?.Invoke();
        return window;
    }

    public FenceWindow? CreateFolderPortalFence()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Strings.Dialog_CreatePortalDescription
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return null;

        var path = dialog.FolderName;
        var name = Path.GetFileName(FileOperationHelper.TrimTrailingSeparators(path));
        if (string.IsNullOrEmpty(name))
            name = path;

        var wa = SystemParameters.WorkArea;
        var offset = (_windows.Count % 6) * 28;
        var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
        var model = new FenceModel
        {
            Title = name,
            Kind = FenceKind.FolderPortal,
            PortalPath = path,
            PageIndex = Config.ActivePageIndex,
            X = Math.Min(wa.Left + 480 + offset, Math.Max(wa.Left, wa.Right - 360)),
            Y = Math.Min(wa.Top + 80 + offset, Math.Max(wa.Top, wa.Bottom - 260)),
            Width = 348,
            Height = 264,
            ExpandedHeight = 264,
            BackgroundHex = bg,
            HeaderHex = header,
            TextHex = text,
            BorderHex = border
        };

        Config.Fences.Add(model);
        var window = CreateAndShowWindow(model);
        if (!_fencesVisible)
            SetFencesVisibility(true);

        ScheduleSave();
        StateUpdated?.Invoke();
        return window;
    }

    public FenceWindow CreateSmartQueryFence(
        SmartQueryKind kind = SmartQueryKind.RecentModified,
        string? title = null,
        string? filter = null,
        int days = 7,
        string? roots = null,
        bool recursive = false)
    {
        var wa = SystemParameters.WorkArea;
        var offset = (_windows.Count % 6) * 28;
        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : kind switch
            {
                SmartQueryKind.BrokenShortcuts => Strings.Fence_SmartBrokenShortcutsTitle,
                SmartQueryKind.ByExtension => string.Format(Strings.Fence_SmartByExtensionTitleFormat, filter),
                _ => string.Format(Strings.Fence_SmartRecentModifiedTitleFormat, days)
            };

        var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
        var model = new FenceModel
        {
            Title = resolvedTitle,
            Kind = FenceKind.SmartQuery,
            SmartQueryKind = kind,
            SmartQueryFilter = filter ?? string.Empty,
            SmartQueryDays = Math.Clamp(days, 1, 365),
            SmartQueryRoots = roots?.Trim() ?? string.Empty,
            SmartQueryRecursive = recursive,
            PageIndex = Config.ActivePageIndex,
            X = Math.Min(wa.Left + 520 + offset, Math.Max(wa.Left, wa.Right - 360)),
            Y = Math.Min(wa.Top + 100 + offset, Math.Max(wa.Top, wa.Bottom - 260)),
            Width = 348,
            Height = 264,
            ExpandedHeight = 264,
            BackgroundHex = bg,
            HeaderHex = header,
            TextHex = text,
            BorderHex = border
        };

        Config.Fences.Add(model);
        var window = CreateAndShowWindow(model);
        if (!_fencesVisible)
            SetFencesVisibility(true);

        ScheduleSave();
        StateUpdated?.Invoke();
        return window;
    }

    public string GetPageDisplayName(int pageIndex)
    {
        if (Config.PageNames.TryGetValue(pageIndex, out var name) && !string.IsNullOrWhiteSpace(name))
            return name.Trim();
        return string.Format(Strings.Fence_PageLabelFormat, pageIndex + 1);
    }

    public void RenamePage(int pageIndex, string? name)
    {
        if (pageIndex < 0 || pageIndex >= Config.PageCount)
            return;

        if (string.IsNullOrWhiteSpace(name))
            Config.PageNames.Remove(pageIndex);
        else
            Config.PageNames[pageIndex] = name.Trim();

        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public bool RemoveCurrentPage()
    {
        if (Config.PageCount <= 1)
            return false;

        var removedIdx = Config.ActivePageIndex;
        _undoService.PushUndoPoint(Config, $"RemovePage({removedIdx + 1})");

        // Reassign fences on removed page to page 0 (or previous page) and shift higher pages down
        var fallbackPage = Math.Max(0, removedIdx - 1);
        foreach (var fence in Config.Fences)
        {
            if (fence.PageIndex == removedIdx)
                fence.PageIndex = fallbackPage;
            else if (fence.PageIndex > removedIdx)
                fence.PageIndex--;
        }

        foreach (var widget in Config.Widgets)
        {
            if (widget.PageIndex == removedIdx)
                widget.PageIndex = fallbackPage;
            else if (widget.PageIndex > removedIdx)
                widget.PageIndex--;
        }

        // Shift PageNames
        var updatedNames = new Dictionary<int, string>();
        foreach (var (idx, title) in Config.PageNames)
        {
            if (idx == removedIdx)
                continue;
            updatedNames[idx > removedIdx ? idx - 1 : idx] = title;
        }
        Config.PageNames = updatedNames;

        Config.PageCount = Math.Max(1, Config.PageCount - 1);
        Config.ActivePageIndex = Math.Clamp(fallbackPage, 0, Config.PageCount - 1);

        foreach (var win in _windows)
            win.ViewModel.SyncFromModelLayout();
        _widgetHostManager?.SyncAllFromConfigLayout();

        ApplyPageAndVisibilityToWindows();
        ScheduleSave();
        StateUpdated?.Invoke();
        return true;
    }

    public void TogglePeekFences()
    {
        _isPeekModeActive = !_isPeekModeActive;
        var currentPageWindows = _windows.Where(w => w.ViewModel.PageIndex == Config.ActivePageIndex).ToList();
        var targets = currentPageWindows.Where(w => w.ViewModel.EdgeAutoHideEnabled && w.ViewModel.EdgeDockSide != EdgeDockSide.None).ToList();
        if (targets.Count == 0)
            targets = currentPageWindows;

        foreach (var win in targets)
        {
            if (_isPeekModeActive)
            {
                win.Visibility = Visibility.Visible;
                win.SetPeekOverlayMode(true);
            }
            else
            {
                win.SetPeekOverlayMode(false);
            }
        }

        if (!_isPeekModeActive)
            ApplyPageAndVisibilityToWindows();

        StateUpdated?.Invoke();
    }

    public void SwitchToPage(int pageIndex)
    {
        var clamped = Math.Clamp(pageIndex, 0, Math.Max(0, Config.PageCount - 1));
        if (Config.ActivePageIndex == clamped)
            return;

        Config.ActivePageIndex = clamped;
        ApplyPageAndVisibilityToWindows();
        ScheduleSave();
        StateUpdated?.Invoke();
        _messenger.Send(new TrayNotificationMessage(
            Strings.App_Name,
            string.Format(Strings.Notify_PageSwitchedFormat, Config.ActivePageIndex + 1, Config.PageCount)));
    }

    public void NextPage()
    {
        if (Config.PageCount <= 1)
            return;
        SwitchToPage((Config.ActivePageIndex + 1) % Config.PageCount);
    }

    public void PrevPage()
    {
        if (Config.PageCount <= 1)
            return;
        SwitchToPage((Config.ActivePageIndex - 1 + Config.PageCount) % Config.PageCount);
    }

    public void AddDesktopPage()
    {
        if (Config.PageCount >= 9)
            return;
        Config.PageCount++;
        SwitchToPage(Config.PageCount - 1);
    }

    public bool UndoLayoutAction()
    {
        if (!_undoService.TryUndo(Config, out var restored, out _) || restored is null)
            return false;

        ApplyRestoredConfig(restored, recordUndo: false);
        _messenger.Send(new TrayNotificationMessage(Strings.App_Name, Strings.Notify_UndoApplied));
        return true;
    }

    public bool RedoLayoutAction()
    {
        if (!_undoService.TryRedo(Config, out var restored, out _) || restored is null)
            return false;

        ApplyRestoredConfig(restored, recordUndo: false);
        _messenger.Send(new TrayNotificationMessage(Strings.App_Name, Strings.Notify_RedoApplied));
        return true;
    }

    private void ApplyPageAndVisibilityToWindows()
    {
        if (_isStartupRevealPending)
            return;

        var showAny = _fencesVisible;
        foreach (var win in _windows)
        {
            var shouldShow = showAny && win.ViewModel.PageIndex == Config.ActivePageIndex;
            win.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
            if (shouldShow)
                DesktopHostHelper.SendToFenceLayer(new WindowInteropHelper(win).Handle);
        }

        _widgetHostManager?.ApplyVisibilityAndPage();
    }

    public void ToggleFencesVisibility() => SetFencesVisibility(!_fencesVisible);

    public void SetFencesVisibility(bool visible)
    {
        _fencesVisible = visible;
        ApplyPageAndVisibilityToWindows();

        if (!visible && _iconService.MemoryCacheEntryCount > 256)
            _iconService.CompactCache(0.5);

        StateUpdated?.Invoke();
    }

    public void ToggleRollUpAllFences()
    {
        if (_windows.Count == 0)
            return;

        var targets = _windows.Where(w => w.ViewModel.PageIndex == Config.ActivePageIndex).ToList();
        if (targets.Count == 0)
            targets = _windows;

        var shouldRollUp = targets.Any(w => !w.ViewModel.IsRolledUp);
        foreach (var win in targets)
            win.ViewModel.IsRolledUp = shouldRollUp;

        if (!_fencesVisible)
            SetFencesVisibility(true);
        else
            StateUpdated?.Invoke();
    }

    public void ToggleLock()
    {
        Config.IsLocked = !Config.IsLocked;
        foreach (var win in _windows)
            win.ViewModel.IsLocked = Config.IsLocked;

        SyncNativeIconsAndSave();
        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public WidgetInstanceConfig? CreateWidget(PrecursorWidgetKind kind)
    {
        if (_widgetHostManager is null)
            return null;

        _widgetHostContext ??= new FishZetaWidgetHostContext(this, GetSiblingBounds);

        var isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        var defaultW = kind == PrecursorWidgetKind.Weather ? 320 : 360;
        var defaultH = kind == PrecursorWidgetKind.Weather ? 268 : 254;
        var (x, y) = FindFreeDesktopSpot(defaultW, defaultH);

        var widgetConfig = WidgetInstanceConfig.CreateDefault(kind, Config.ActivePageIndex, x, y, isZh);
        widgetConfig.Width = defaultW;
        widgetConfig.Height = defaultH;
        Config.Widgets.Add(widgetConfig);
        _widgetHostManager.AddWidget(widgetConfig);
        if (!_fencesVisible)
            SetFencesVisibility(true);

        ScheduleSave();
        StateUpdated?.Invoke();
        return widgetConfig;
    }

    internal (double X, double Y) FindFreeDesktopSpot(double width, double height)
    {
        var workAreas = MonitorHelper.GetAllMonitorWorkAreasInDips();
        var wa = workAreas.Count > 0
            ? workAreas[0]
            : new RectBox(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);

        var occupied = GetSiblingBounds(string.Empty);
        return FindFreeSpotInWorkArea(wa, width, height, occupied, Config.Widgets.Count);
    }

    internal static (double X, double Y) FindFreeSpotInWorkArea(
        RectBox workArea,
        double width,
        double height,
        IReadOnlyList<RectBox> occupied,
        int existingWidgetCount)
    {
        const double margin = 20;
        const double step = 24;

        var minX = workArea.X + margin;
        var maxX = Math.Max(minX, workArea.Right - width - margin);
        var minY = workArea.Y + margin;
        var maxY = Math.Max(minY, workArea.Bottom - height - margin);

        var bestX = maxX;
        var bestY = minY;
        var bestOverlapArea = double.MaxValue;

        // Prefer right-to-left columns, top-to-bottom rows so widgets sit neatly on open desktop space.
        for (var x = maxX; x >= minX - 0.5; x -= step)
        {
            var cx = Math.Clamp(x, minX, maxX);
            for (var y = minY; y <= maxY + 0.5; y += step)
            {
                var cy = Math.Clamp(y, minY, maxY);
                var candidate = new RectBox(cx, cy, width, height);
                var overlap = ComputeTotalOverlapArea(candidate, occupied, padding: 10);
                if (overlap <= 0.01)
                    return (cx, cy);

                if (overlap < bestOverlapArea)
                {
                    bestOverlapArea = overlap;
                    bestX = cx;
                    bestY = cy;
                }
            }
        }

        // If desktop is completely packed, cascade slightly from the least-overlapping spot.
        var cascade = (existingWidgetCount % 5) * 24;
        return (
            Math.Clamp(bestX - cascade, minX, maxX),
            Math.Clamp(bestY + cascade, minY, maxY));
    }

    private static double ComputeTotalOverlapArea(RectBox candidate, IReadOnlyList<RectBox> occupied, double padding)
    {
        double total = 0;
        var cLeft = candidate.X - padding;
        var cTop = candidate.Y - padding;
        var cRight = candidate.Right + padding;
        var cBottom = candidate.Bottom + padding;

        for (var i = 0; i < occupied.Count; i++)
        {
            var o = occupied[i];
            var dx = Math.Min(cRight, o.Right) - Math.Max(cLeft, o.X);
            if (dx <= 0)
                continue;
            var dy = Math.Min(cBottom, o.Bottom) - Math.Max(cTop, o.Y);
            if (dy <= 0)
                continue;
            total += dx * dy;
        }
        return total;
    }

    public bool RemoveWidget(string widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
            return false;

        var removedFromConfig = Config.Widgets.RemoveAll(w => string.Equals(w.Id, widgetId, StringComparison.OrdinalIgnoreCase)) > 0;
        var removedWindow = _widgetHostManager?.RemoveWidget(widgetId) == true;
        if (removedFromConfig || removedWindow)
        {
            ScheduleSave();
            StateUpdated?.Invoke();
            return true;
        }
        return false;
    }

    public bool ToggleStartup()
    {
        var target = !StartupService.IsEnabled(_logger);
        var ok = StartupService.SetEnabled(target, _logger);
        StateUpdated?.Invoke();
        if (!ok)
        {
            _messenger.Send(new TrayNotificationMessage(
                Strings.Tray_RunAtStartup,
                Strings.Notify_StartupToggleFailed,
                IsWarning: true));
        }

        return ok;
    }

    public int OrganizeDesktopNow(IReadOnlyList<AutoRuleModel>? overrideRules = null)
    {
        using var scope = _logger.BeginScope("OrganizeDesktop");
        var sw = Stopwatch.StartNew();

        var entries = AutoRuleEngine.ScanDesktopEntries(Config.IncludePublicDesktop, Config.NativeHiddenAttributes);
        if (entries.Count == 0)
            return 0;

        // Dry-run check before taking backup/undo snapshots so no-op runs do not serialize config or wipe Redo stack
        var preview = AutoRuleEngine.PreviewOrganize(entries, Config, overrideRules, _ruleMatchers);
        if (!preview.Any(p => !p.IsExcluded))
            return 0;

        _backupService.CreateBackupIfChanged(Config, string.Format(Strings.Backup_AutoBackupBeforeOrganizeFormat, DateTime.Now), Config.BackupMaxRetention);
        _undoService.PushUndoPoint(Config, "OrganizeDesktop");

        var wa = SystemParameters.WorkArea;
        var result = AutoRuleEngine.OrganizeEntries(entries, Config, wa.Width, wa.Height, overrideRules, _ruleMatchers, wa.Left, wa.Top);

        foreach (var created in result.CreatedFences)
            CreateAndShowWindow(created);

        if (result.AddedItems.Count > 0)
        {
            var touchedIds = result.AddedItems.Select(a => a.Fence.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var win in _windows.Where(w => touchedIds.Contains(w.ViewModel.Id)))
            {
                var reloadTask = win.ViewModel.ReloadItemsAsync();
                reloadTask.SafeFireAndForget(_logger, $"OrganizeReload({win.ViewModel.Title})");
                if (_isStartupRevealPending && win.ViewModel.PageIndex == Config.ActivePageIndex)
                    _startupLoadTasks?.Add(reloadTask);
            }

            SyncNativeIconsAndSave();
            ScheduleSave();
            StateUpdated?.Invoke();
            LogMessages.LogDesktopOrganized(_logger, result.AddedItems.Count, result.CreatedFences.Count);
            _messenger.Send(new TrayNotificationMessage(
                Strings.Notify_OrganizeCompleteTitle,
                string.Format(Strings.Notify_OrganizeCompleteBodyFormat, result.AddedItems.Count, result.CreatedFences.Count),
                ActionId: "open_backups",
                ActionLabel: Strings.Notify_OrganizeViewBackupAction));
        }

        LogMessages.LogOperationTiming(_logger, "OrganizeDesktopNow", sw.Elapsed.TotalMilliseconds);
        return result.AddedItems.Count;
    }

    public void PruneAllBrokenItems()
    {
        var total = 0;
        foreach (var win in _windows)
            total += win.ViewModel.PruneBrokenItems();

        _messenger.Send(new TrayNotificationMessage(
            Strings.App_Name,
            total > 0 ? string.Format(Strings.Notify_PruneAllResultFormat, total) : Strings.Notify_PruneAllNone));
    }

    public void ClearIconCache(bool clearDisk = true)
    {
        _iconService.ClearAllCaches(clearDisk);
        foreach (var win in _windows)
            win.ViewModel.InvalidateItemIcons();
        _messenger.Send(new TrayNotificationMessage(Strings.Notify_CacheTitle, Strings.Notify_CacheCleared));
    }

    public void ToggleVerboseLogging()
    {
        Config.VerboseLoggingEnabled = !Config.VerboseLoggingEnabled;
        _fileLoggerProvider?.SetMinimumLevel(Config.VerboseLoggingEnabled ? LogLevel.Debug : LogLevel.Information);
        ScheduleSave();
        StateUpdated?.Invoke();
        _messenger.Send(new TrayNotificationMessage(
            Strings.Notify_LogTitle,
            Config.VerboseLoggingEnabled ? Strings.Notify_LogVerboseEnabled : Strings.Notify_LogStandardRestored));
    }

    public void ExportDiagnosticsZip()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Strings.Dialog_ExportDiagnosticsTitle,
            Filter = Strings.Dialog_ExportDiagnosticsFilter,
            FileName = $"FishZeta_Diagnostics_{DateTime.Now:yyyyMMdd_HHmm}.zip"
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            _diagnosticsService.ExportArchive(Config, dialog.FileName);
            _messenger.Send(new TrayNotificationMessage(
                Strings.Notify_DiagnosticsTitle,
                string.Format(Strings.Notify_DiagnosticsExportedFormat, Path.GetFileName(dialog.FileName)),
                ActionId: "open_folder",
                ActionLabel: Strings.Notify_DiagnosticsOpenFolderAction,
                ActionArg: dialog.FileName));
        }
        catch (Exception ex)
        {
            LogMessages.LogBackgroundTaskFailed(_logger, ex, "ExportDiagnosticsZip");
            _messenger.Send(new TrayNotificationMessage(Strings.Notify_DiagnosticsTitle, Strings.Notify_DiagnosticsExportFailed, IsWarning: true));
        }
    }

    public void OpenQuickSearch()
    {
        if (_quickSearchWindow is not null)
        {
            _quickSearchWindow.Close();
            _quickSearchWindow = null;
        }

        var entries = new List<QuickSearchEntry>();
        foreach (var w in _windows)
        {
            var activeTabIdx = w.ViewModel.HasTabs ? (int?)w.ViewModel.ActiveTabIndex : null;
            foreach (var item in w.ViewModel.Items)
                entries.Add(new QuickSearchEntry(w.ViewModel.Title, item, w.ViewModel.Id, activeTabIdx));

            // Also include items stored in inactive tabs of merged multi-tab fences
            if (w.ViewModel.HasTabs)
            {
                var tabs = w.ViewModel.Model.Tabs;
                for (var t = 0; t < tabs.Count; t++)
                {
                    if (t == w.ViewModel.ActiveTabIndex)
                        continue;

                    var tab = tabs[t];
                    if (tab.Kind != FenceKind.Virtual || tab.Items.Count == 0)
                        continue;

                    var tabTitle = string.IsNullOrWhiteSpace(tab.Title) ? w.ViewModel.Title : $"{w.ViewModel.Title} · {tab.Title}";
                    foreach (var tabItem in tab.Items)
                    {
                        if (string.IsNullOrWhiteSpace(tabItem.Path))
                            continue;
                        entries.Add(new QuickSearchEntry(
                            tabTitle,
                            new FenceItemViewModel(tabItem, preferJumbo: false),
                            w.ViewModel.Id,
                            TabIndex: t));
                    }
                }
            }
        }

        var seenKeys = entries.Select(e => e.Item.NormalizedKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var desktopPaths = DesktopCanvasService.FilterUncategorized(
            DesktopCanvasService.CollectAllDesktopItemPaths(Config),
            Config);
        foreach (var desktopPath in desktopPaths)
        {
            var key = DesktopCanvasService.NormalizeKey(desktopPath);
            if (seenKeys.Add(key))
            {
                entries.Add(new QuickSearchEntry(
                    Strings.QuickSearch_DesktopGroupLabel,
                    new FenceItemViewModel(new FenceItemModel { Path = desktopPath }, preferJumbo: false),
                    FenceId: null));
            }
        }

        _quickSearchWindow = _windowFactory.CreateQuickSearchWindow(entries);
        _quickSearchWindow.Closed += (_, _) => _quickSearchWindow = null;
        _quickSearchWindow.Show();
        _quickSearchWindow.Activate();
    }

    public void OpenRulesAndSettings()
    {
        var dialog = _windowFactory.CreateRulesWindow(Config, rules => OrganizeDesktopNow(rules));
        if (dialog.ShowDialog() == true)
        {
            _iconService.PauseInFullScreen = Config.PauseInFullScreen;
            _iconService.EnableDiskThumbnailCache = Config.EnableDiskThumbnailCache;
            _hotkeyService.ReloadBindings(Config);
            ThemeService.Current?.SetPreference(Config.ThemePreference);
            App.ApplyLanguagePreference(Config.Language);

            SyncNativeIconsAndSave();

            ConfigureDesktopWatchers();
            ScheduleSave();
            StateUpdated?.Invoke();
        }
    }

    public void OpenBackupManager()
    {
        var dialog = _windowFactory.CreateBackupManagerWindow(() => Config, ApplyRestoredConfig);
        dialog.ShowDialog();
    }

    public void OpenAbout(bool triggerUpdateCheck = false)
    {
        if (_aboutWindow is not null)
        {
            if (_aboutWindow.WindowState == WindowState.Minimized)
                _aboutWindow.WindowState = WindowState.Normal;
            _aboutWindow.Activate();
            if (triggerUpdateCheck && _aboutWindow.DataContext is AboutWindowViewModel existingVm)
                existingVm.CheckForUpdatesCommand.Execute(null);
            return;
        }

        _aboutWindow = _windowFactory.CreateAboutWindow(
            getAutoCheckUpdates: () => Config.AutoCheckUpdatesEnabled,
            setAutoCheckUpdates: SetAutoCheckUpdates,
            getCustomFeedUrl: () => Config.CustomUpdateFeedUrl,
            requestShutdown: () => System.Windows.Application.Current?.Shutdown());
        _aboutWindow.Closed += (_, _) => _aboutWindow = null;
        _aboutWindow.Show();

        if (triggerUpdateCheck && _aboutWindow.DataContext is AboutWindowViewModel vm)
            vm.CheckForUpdatesCommand.Execute(null);
    }

    public void SetAutoCheckUpdates(bool enabled)
    {
        if (Config.AutoCheckUpdatesEnabled == enabled)
            return;

        Config.AutoCheckUpdatesEnabled = enabled;
        ScheduleSave();
        StateUpdated?.Invoke();
    }

    private void ApplyRestoredConfig(AppConfig restored)
        => ApplyRestoredConfig(restored, recordUndo: true);

    private void ApplyRestoredConfig(AppConfig restored, bool recordUndo)
    {
        using var scope = _logger.BeginScope("RestoreBackup");
        if (recordUndo)
            _undoService.PushUndoPoint(Config, "RestoreConfig");

        _nativeIconController.FlushPendingPositionRestore();
        _nativeIconController.RestoreAllHiddenIcons(Config, waitForPositionRestore: true);

        Config = ConfigService.Normalize(restored, clearRuntimeHiddenState: true);
        ClampAllFencesToVisibleMonitors();
        _iconService.PauseInFullScreen = Config.PauseInFullScreen;
        _iconService.EnableDiskThumbnailCache = Config.EnableDiskThumbnailCache;
        _fileLoggerProvider?.SetMinimumLevel(Config.VerboseLoggingEnabled ? LogLevel.Debug : LogLevel.Information);
        _hotkeyService.ReloadBindings(Config);
        ThemeService.Current?.SetPreference(Config.ThemePreference);

        EnsureNativeDesktopVisible();
        RebuildAllFenceWindows();
        if (_widgetHostManager is not null)
        {
            _widgetHostContext ??= new FishZetaWidgetHostContext(this, GetSiblingBounds);
            _widgetHostManager.Initialize(_widgetHostContext, Config.Widgets);
        }
        SyncNativeIconsAndSave();
        ConfigureDesktopWatchers();
        SaveImmediate();
        StateUpdated?.Invoke();
    }

    private IReadOnlyList<(string Id, string Title)> GetVirtualFenceSummaries()
        => _windows
            .Where(w => w.ViewModel.Kind == FenceKind.Virtual)
            .Select(w => (w.ViewModel.Id, w.ViewModel.Title))
            .ToList();

    private void MoveItemsToFence(string targetFenceId, IReadOnlyList<string> paths)
    {
        var target = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(targetFenceId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return;

        target.ViewModel.AddPathsAsync(paths).SafeFireAndForget(_logger, "MoveItemsToFence");
    }

    private void RemoveItemsFromFence(string sourceFenceId, IReadOnlyList<string> paths, int? dropScreenX = null, int? dropScreenY = null)
    {
        var src = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(sourceFenceId, StringComparison.OrdinalIgnoreCase));
        if (src is null || src.ViewModel.Kind != FenceKind.Virtual)
            return;

        var keySet = paths.Select(DesktopCanvasService.NormalizeKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = src.ViewModel.Items
            .Where(i => keySet.Contains(DesktopCanvasService.NormalizeKey(i.FullPath)))
            .ToList();

        if (dropScreenX is int dx && dropScreenY is int dy && matches.Count > 0)
        {
            _pendingDropReposition = new DesktopDropRepositionRequest(
                dx,
                dy,
                matches.Select(m => m.FullPath).ToList());
        }

        try
        {
            src.ViewModel.RemoveItems(matches, sendToRecycleBin: false);
        }
        finally
        {
            _pendingDropReposition = null;
        }
    }

    private FenceWindow CreateAndShowWindow(FenceModel model)
    {
        var asyncLoad = model.Kind is FenceKind.FolderPortal or FenceKind.SmartQuery;
        var vm = new FenceViewModel(model, Config.IsLocked, loadItemsImmediately: !asyncLoad, _messenger, _logger);
        var window = _windowFactory.CreateFenceWindow(vm);

        _windows.Add(window);

        if (model.Kind == FenceKind.FolderPortal && !string.IsNullOrWhiteSpace(model.PortalPath))
            WatchPortal(vm);

        var shouldShow = _fencesVisible && model.PageIndex == Config.ActivePageIndex;
        if (shouldShow)
        {
            if (_isStartupRevealPending)
            {
                window.PrepareDeferredStartupReveal();
                _startupCloakedWindows?.Add(window);
            }
            window.Show();
        }

        if (asyncLoad)
        {
            var loadTask = vm.ReloadItemsAsync();
            loadTask.SafeFireAndForget(_logger, $"InitialAsyncLoad({model.Title})");
            if (shouldShow && _isStartupRevealPending)
                _startupLoadTasks?.Add(loadTask);
        }

        return window;
    }

    private void WatchPortal(FenceViewModel vm, string? overridePath = null)
    {
        var path = string.IsNullOrWhiteSpace(overridePath) ? vm.ActivePortalPath : overridePath;
        _watcherService.Watch(
            vm.Id,
            path,
            () => _ = _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    vm.RequestBackgroundReload();
            }),
            debounceMs: 400,
            watchLastWrite: false);
    }

    private void ConfigureDesktopWatchers()
    {
        _watcherService.Unwatch(UserDesktopWatchKey);
        _watcherService.Unwatch(PublicDesktopWatchKey);

        void OnDesktopFsChanged()
        {
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || _isSessionEnding || !_startupGatePassed)
                    return;

                var organizedCount = 0;
                if (Config.AutoOrganizeEnabled)
                    organizedCount = OrganizeDesktopNow();

                foreach (var win in _windows)
                {
                    if (win.ViewModel.IsSmartQuery)
                        win.ViewModel.RequestBackgroundReload();
                    else if (!win.ViewModel.IsPortal)
                        win.ViewModel.RequestBackgroundExistenceRefresh();
                }

                if (organizedCount == 0)
                {
                    SyncNativeIconsAndSave();
                }
            });
        }

        var userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        _watcherService.Watch(UserDesktopWatchKey, userDesktop, OnDesktopFsChanged, debounceMs: 400);

        if (Config.IncludePublicDesktop)
        {
            var pubDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            _watcherService.Watch(PublicDesktopWatchKey, pubDesktop, OnDesktopFsChanged, debounceMs: 400);
        }
    }

    private IReadOnlyList<RectBox> GetSiblingBounds(string excludeId)
    {
        var list = new List<RectBox>(_windows.Count + (_widgetHostManager?.WidgetCount ?? 0));
        foreach (var w in _windows)
        {
            if (w.ViewModel.Id == excludeId || w.Visibility != Visibility.Visible)
                continue;
            list.Add(new RectBox(w.Left, w.Top, w.Width, w.Height));
        }
        if (_widgetHostManager is not null)
        {
            foreach (var wb in _widgetHostManager.GetVisibleWidgetBounds(excludeId))
                list.Add(new RectBox(wb.X, wb.Y, wb.Width, wb.Height));
        }
        return list;
    }

    private void OpenFenceSettings(FenceWindow window)
    {
        var prevPortalPath = window.ViewModel.PortalPath;
        var dialog = _windowFactory.CreateFenceSettingsDialog(window.ViewModel);
        if (dialog.ShowDialog() == true)
        {
            window.ViewModel.ApplySettings(
                dialog.ResultTitle,
                dialog.ResultBgHex,
                dialog.ResultHeaderHex,
                dialog.ResultTextHex,
                dialog.ResultBorderHex,
                dialog.ResultOpacity,
                dialog.ResultEnableBlur,
                dialog.ResultIconSize,
                dialog.ResultPortalPath,
                dialog.ResultViewMode,
                dialog.ResultCornerStyle,
                dialog.ResultCenterIconsHorizontally,
                dialog.ResultFollowSystemTheme);
            window.ViewModel.HoverPeekEnabled = dialog.ResultHoverPeekEnabled;
            window.ViewModel.PortalExtensionFilter = dialog.ResultPortalExtensionFilter;
            window.ViewModel.PortalShowHidden = dialog.ResultPortalShowHidden;
            window.ViewModel.EdgeDockSide = dialog.ResultEdgeDockSide;
            window.ViewModel.EdgeAutoHideEnabled = dialog.ResultEdgeDockSide != EdgeDockSide.None;
            window.ViewModel.FadeWhenInactive = dialog.ResultFadeWhenInactive;
            window.ViewModel.InactiveOpacity = dialog.ResultInactiveOpacity;
            if (window.ViewModel.IsSmartQuery)
            {
                window.ViewModel.SmartQueryKind = dialog.ResultSmartQueryKind;
                window.ViewModel.SmartQueryFilter = dialog.ResultSmartQueryFilter;
                window.ViewModel.SmartQueryDays = dialog.ResultSmartQueryDays;
                window.ViewModel.SmartQueryRoots = dialog.ResultSmartQueryRoots;
                window.ViewModel.SmartQueryRecursive = dialog.ResultSmartQueryRecursive;
            }
            window.ApplyEdgeDockState();

            if (dialog.ApplyAppearanceToAll)
            {
                foreach (var other in _windows.Where(w => !ReferenceEquals(w, window)))
                {
                    other.ViewModel.ApplyAppearance(
                        dialog.ResultBgHex,
                        dialog.ResultHeaderHex,
                        dialog.ResultTextHex,
                        dialog.ResultBorderHex,
                        dialog.ResultOpacity,
                        dialog.ResultEnableBlur,
                        dialog.ResultCornerStyle,
                        dialog.ResultCenterIconsHorizontally,
                        dialog.ResultFollowSystemTheme);
                    other.ViewModel.IconSize = dialog.ResultIconSize;
                    other.ViewModel.ViewMode = dialog.ResultViewMode;
                    other.ViewModel.HoverPeekEnabled = dialog.ResultHoverPeekEnabled;
                    other.ViewModel.FadeWhenInactive = dialog.ResultFadeWhenInactive;
                    other.ViewModel.InactiveOpacity = dialog.ResultInactiveOpacity;
                }
            }

            if (window.ViewModel.IsPortal &&
                !string.Equals(
                    DesktopCanvasService.NormalizeKey(prevPortalPath),
                    DesktopCanvasService.NormalizeKey(window.ViewModel.PortalPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                WatchPortal(window.ViewModel);
            }

            ScheduleSave();
        }
    }

    private void DeleteFenceWindow(FenceWindow window)
    {
        var msg = window.ViewModel.IsPortal
            ? string.Format(Strings.Dialog_ConfirmDeletePortalFormat, window.ViewModel.Title)
            : string.Format(Strings.Dialog_ConfirmDeleteFenceFormat, window.ViewModel.Title);

        var confirm = FluentMessageBox.Show(msg, Strings.App_Name, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        _undoService.PushUndoPoint(Config, $"DeleteFence({window.ViewModel.Title})");
        _watcherService.Unwatch(window.ViewModel.Id);
        Config.Fences.Remove(window.ViewModel.Model);
        _windows.Remove(window);
        window.Close();

        SyncNativeIconsAndSave();
        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public void SaveNativeDesktopSnapshot()
    {
        try
        {
            var count = _snapshotService.SaveCurrentLayout(isSessionEnding: _isSessionEnding);
            _messenger.Send(new TrayNotificationMessage(
                Strings.Notify_DesktopLayoutTitle,
                count > 0 ? string.Format(Strings.Notify_DesktopLayoutSavedFormat, count) : Strings.Notify_DesktopLayoutReadFailed,
                IsWarning: count == 0));
        }
        catch (Exception ex)
        {
            LogMessages.LogImmediateSaveFailed(_logger, ex);
            _messenger.Send(new TrayNotificationMessage(
                Strings.Notify_DesktopLayoutTitle,
                Strings.Notify_DesktopLayoutSaveFailed,
                IsWarning: true));
        }
    }

    public void RestoreNativeDesktopSnapshot()
    {
        if (!_snapshotService.HasSavedLayout())
        {
            _messenger.Send(new TrayNotificationMessage(
                Strings.Notify_DesktopLayoutTitle,
                Strings.Notify_DesktopLayoutNoneSaved,
                IsWarning: true));
            return;
        }

        var (applied, saved) = _snapshotService.RestoreSavedLayout();
        _messenger.Send(new TrayNotificationMessage(
            Strings.Notify_DesktopLayoutTitle,
            applied > 0 ? string.Format(Strings.Notify_DesktopLayoutRestoredFormat, applied, saved) : Strings.Notify_DesktopLayoutRestoreFailed,
            IsWarning: applied == 0));
    }

    public void OpenLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _logDirectory,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch error
        }
    }

    public void RestartAsAdministrator(Action requestShutdown)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        var confirm = FluentMessageBox.Show(
            Strings.Dialog_ConfirmRestartAdminMessage,
            Strings.Dialog_ConfirmRestartAdminTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--wait-pid {Environment.ProcessId}",
                UseShellExecute = true,
                Verb = "runas"
            });

            if (started is not null)
                requestShutdown();
        }
        catch (Win32Exception)
        {
            // User canceled UAC prompt
        }
    }

    public void SaveImmediate() => SaveImmediate(lockTimeoutMs: 1500);

    public void SaveImmediate(int lockTimeoutMs)
    {
        _saveTimer.Stop();
        if (Config.EnableMonitorProfiles && !string.IsNullOrWhiteSpace(_currentTopologySignature))
            MonitorProfileService.SaveCurrentTopologyLayout(Config, _currentTopologySignature);

        var seq = _configService.AllocateSaveSequence();
        try
        {
            _configService.Save(Config, seq, lockTimeoutMs);
        }
        catch (Exception ex)
        {
            LogMessages.LogImmediateSaveFailed(_logger, ex);
        }
    }

    internal void ScheduleSave()
    {
        if (_disposed || _isSessionEnding)
            return;

        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(ScheduleSave);
            return;
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveFromTimer()
    {
        _saveTimer.Stop();
        if (_disposed || _isSessionEnding)
            return;

        try
        {
            if (Config.EnableMonitorProfiles && !string.IsNullOrWhiteSpace(_currentTopologySignature))
                MonitorProfileService.SaveCurrentTopologyLayout(Config, _currentTopologySignature);

            var seq = _configService.AllocateSaveSequence();
            var bytes = ConfigService.SerializeToBytes(Config);
            Task.Run(() =>
            {
                try
                {
                    _configService.SaveBytes(bytes, seq);
                }
                catch (Exception ex)
                {
                    LogMessages.LogDebouncedSaveFailed(_logger, ex);
                }
            }).SafeFireAndForget(_logger, "DebouncedSave");
        }
        catch (Exception ex)
        {
            LogMessages.LogDebouncedSaveFailed(_logger, ex);
        }
    }

    public IpcCommandResponse ExecuteIpcCommand(IpcCommandRequest request)
    {
        var cmd = request.Command.Trim().ToLowerInvariant();
        IpcCommandResponse response;

        switch (cmd)
        {
            case "toggle":
                ToggleFencesVisibility();
                response = new IpcCommandResponse(true, AreFencesVisible ? "Fences shown." : "Fences hidden.");
                break;
            case "show":
                SetFencesVisibility(true);
                response = new IpcCommandResponse(true, "Fences shown.");
                break;
            case "hide":
                SetFencesVisibility(false);
                response = new IpcCommandResponse(true, "Fences hidden.");
                break;
            case "organize":
                OrganizeDesktopNow();
                response = new IpcCommandResponse(true, "Desktop organized.");
                break;
            case "search":
                OpenQuickSearch();
                response = new IpcCommandResponse(true, "Quick search opened.");
                break;
            case "rollup":
                ToggleRollUpAllFences();
                response = new IpcCommandResponse(true, "Toggled roll-up state.");
                break;
            case "lock":
                ToggleLock();
                response = new IpcCommandResponse(true, IsLocked ? "Fences locked." : "Fences unlocked.");
                break;
            case "next-page":
                NextPage();
                response = new IpcCommandResponse(true, $"Page {Config.ActivePageIndex + 1}/{Config.PageCount}.");
                break;
            case "prev-page":
                PrevPage();
                response = new IpcCommandResponse(true, $"Page {Config.ActivePageIndex + 1}/{Config.PageCount}.");
                break;
            case "go-page":
            {
                if (!int.TryParse(request.Arg, out var oneBasedPage) || oneBasedPage < 1 || oneBasedPage > Config.PageCount)
                {
                    response = new IpcCommandResponse(false, $"Invalid page number. Valid range: 1-{Config.PageCount}.");
                    break;
                }
                SwitchToPage(oneBasedPage - 1);
                response = new IpcCommandResponse(true, $"Page {Config.ActivePageIndex + 1}/{Config.PageCount}.");
                break;
            }
            case "peek":
                TogglePeekFences();
                response = new IpcCommandResponse(true, _isPeekModeActive ? "Peek mode enabled." : "Peek mode disabled.");
                break;
            case "focus":
            {
                if (string.IsNullOrWhiteSpace(request.Arg))
                {
                    response = new IpcCommandResponse(false, "Fence title is required.");
                    break;
                }
                var target = _windows.FirstOrDefault(w => w.ViewModel.Title.Equals(request.Arg.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? _windows.FirstOrDefault(w => w.ViewModel.Title.Contains(request.Arg.Trim(), StringComparison.OrdinalIgnoreCase));
                if (target is null)
                {
                    response = new IpcCommandResponse(false, $"Fence not found: {request.Arg}");
                    break;
                }
                if (target.ViewModel.PageIndex != Config.ActivePageIndex)
                    SwitchToPage(target.ViewModel.PageIndex);
                if (!_fencesVisible)
                    SetFencesVisibility(true);
                if (target.ViewModel.IsRolledUp)
                    target.ViewModel.IsRolledUp = false;
                target.FlashFocusHighlight();
                response = new IpcCommandResponse(true, $"Focused fence: {target.ViewModel.Title}");
                break;
            }
            case "status":
            {
                var statusJson = $"{{\"visible\":{(_fencesVisible ? "true" : "false")},\"locked\":{(IsLocked ? "true" : "false")},\"peek\":{(_isPeekModeActive ? "true" : "false")},\"page\":{Config.ActivePageIndex + 1},\"pageCount\":{Config.PageCount},\"fenceCount\":{Config.Fences.Count}}}";
                response = new IpcCommandResponse(true, statusJson);
                break;
            }
            case "list-fences":
            {
                var lines = Config.Fences.Select(f => $"[P{f.PageIndex + 1}] {f.Title} ({f.Kind}, {f.Items.Count} items)");
                response = new IpcCommandResponse(true, string.Join(Environment.NewLine, lines));
                break;
            }
            case "restore-backup":
            {
                if (string.IsNullOrWhiteSpace(request.Arg))
                {
                    response = new IpcCommandResponse(false, "Backup name or filename is required.");
                    break;
                }
                var query = request.Arg.Trim();
                var backups = _backupService.ListBackups();
                var match = backups.FirstOrDefault(b =>
                    b.FileName.Equals(query, StringComparison.OrdinalIgnoreCase)
                    || b.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    response = new IpcCommandResponse(false, $"Backup not found: {query}");
                    break;
                }
                var cfg = _backupService.LoadBackupConfig(match.FullPath);
                if (cfg is null)
                {
                    response = new IpcCommandResponse(false, $"Failed to load backup: {match.FileName}");
                    break;
                }
                ApplyRestoredConfig(cfg);
                response = new IpcCommandResponse(true, $"Backup restored: {match.Name}");
                break;
            }
            case "undo":
                response = UndoLayoutAction()
                    ? new IpcCommandResponse(true, "Undo applied.")
                    : new IpcCommandResponse(false, "Nothing to undo.");
                break;
            case "redo":
                response = RedoLayoutAction()
                    ? new IpcCommandResponse(true, "Redo applied.")
                    : new IpcCommandResponse(false, "Nothing to redo.");
                break;
            case "backup":
            {
                var name = string.IsNullOrWhiteSpace(request.Arg)
                    ? string.Format(Strings.Backup_CliSnapshotNameFormat, DateTime.Now)
                    : request.Arg.Trim();
                var meta = _backupService.CreateBackup(Config, name, Config.BackupMaxRetention);
                response = new IpcCommandResponse(true, $"Backup created: {meta.FileName}");
                break;
            }
            case "export-diagnostics":
            {
                var path = string.IsNullOrWhiteSpace(request.Arg)
                    ? Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                        $"FishZeta_Diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.zip")
                    : request.Arg.Trim();

                if (!IsSafeDiagnosticsExportPath(path))
                {
                    response = new IpcCommandResponse(false, "Rejected unsafe diagnostics export path.");
                    break;
                }

                _diagnosticsService.ExportArchive(Config, path);
                response = new IpcCommandResponse(true, $"Diagnostics exported: {path}");
                break;
            }
            case "clear-cache":
            {
                var clearDisk = string.Equals(request.Arg, "disk", StringComparison.OrdinalIgnoreCase);
                ClearIconCache(clearDisk);
                response = new IpcCommandResponse(true, $"Icon cache cleared (Disk={clearDisk}).");
                break;
            }
            default:
                response = new IpcCommandResponse(false, $"Unknown command: {request.Command}");
                break;
        }

        LogMessages.LogIpcCommandExecuted(_logger, cmd, request.Arg, response.Ok);
        return response;
    }

    internal static bool IsSafeDiagnosticsExportPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        try
        {
            var trimmed = rawPath.Trim();
            // Reject UNC / network paths (prevents NTLM hash leak and UI stalls)
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
                return false;

            var full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            if (!full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return false;

            var forbiddenRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            };

            foreach (var root in forbiddenRoots)
            {
                if (!string.IsNullOrWhiteSpace(root) && FileOperationHelper.IsSameOrSubPath(root, full))
                    return false;
            }

            // Reject reparse points / symlinks in parent directory
            var parentDir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
            {
                if ((File.GetAttributes(parentDir) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        foreach (var win in _windows)
            win.ViewModel.RefreshSystemTheme();
        _widgetHostManager?.OnThemeChanged(ThemeService.IsCurrentLightTheme);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _messenger.UnregisterAll(this);
        if (ThemeService.Current is not null)
            ThemeService.Current.ThemeChanged -= OnThemeChanged;
        if (_updateService is not null)
            _updateService.StateChanged -= OnUpdateStateChanged;
        _updateCheckCts.Cancel();
        _updateCheckCts.Dispose();
        _startupGateCts.Cancel();
        _startupGateCts.Dispose();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        if (!_isSessionEnding)
        {
            RestoreNativeDesktopIfHiddenByUs(
                waitForPositionRestore: true,
                notifyShell: true,
                shutdownReason: DesktopShutdownReason.NormalExit);
            _snapshotService.ClearPendingShutdownRestore(
                DesktopLifecyclePhase.RestoreApply,
                DesktopShutdownReason.NormalExit);
        }
        else
        {
            _nativeIconController.CancelPendingPositionRestore();
            _shellHookClient.DisableOrDetach();
        }
        SaveImmediate();

        _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
        _hotkeyService.RegistrationConflictsDetected -= OnHotkeyConflictsDetected;
        _doubleClickHook.DesktopDoubleClicked -= OnDesktopDoubleClicked;
        _shellHookClient.DesktopDoubleClicked -= OnNativeDesktopDoubleClicked;
        _shellHookClient.RightDragUpdated -= OnNativeRightDragUpdated;
        _shellHookClient.RightDragCompleted -= OnNativeRightDragCompleted;
        _shellHookClient.RightDragCancelled -= OnNativeRightDragCancelled;

        _rightDragOverlay?.Close();
        _rightDragOverlay = null;

        foreach (var win in _windows.ToList())
            win.Close();
        _windows.Clear();

        _widgetHostManager?.Dispose();

        _quickSearchWindow?.Close();
        _quickSearchWindow = null;

        _quickPreviewWindow?.Close();
        _quickPreviewWindow = null;

        _aboutWindow?.Close();
        _aboutWindow = null;

        _shellHookClient.Dispose();
    }

    public void Receive(QuickPreviewRequestedMessage message)
    {
        if (_disposed || string.IsNullOrWhiteSpace(message.Path))
            return;

        if (Config.EnableQuickLookIntegration && QuickPreviewService.TryToggleQuickLook(message.Path))
            return;

        if (_quickPreviewWindow is { IsLoaded: true, IsVisible: true } existing)
        {
            if (string.Equals(existing.CurrentPath, message.Path, StringComparison.OrdinalIgnoreCase))
            {
                existing.Close();
                return;
            }

            existing.ShowFile(message.Path);
            existing.Activate();
            return;
        }

        var preview = new QuickPreviewWindow(_iconService);
        preview.Closed += (_, _) =>
        {
            if (ReferenceEquals(_quickPreviewWindow, preview))
                _quickPreviewWindow = null;
        };
        _quickPreviewWindow = preview;
        preview.ShowFile(message.Path);
        preview.Show();
        preview.Activate();
    }
}
