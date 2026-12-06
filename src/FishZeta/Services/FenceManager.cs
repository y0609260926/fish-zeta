using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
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
    IRecipient<ToggleFencesVisibilityMessage>,
    IRecipient<CreateVirtualFenceMessage>,
    IRecipient<CreateFolderPortalMessage>,
    IRecipient<OrganizeDesktopRequestedMessage>,
    IRecipient<OpenRulesWindowMessage>,
    IRecipient<OpenBackupManagerMessage>,
    IRecipient<OpenAboutWindowMessage>,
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
    IRecipient<PrepareExternalDragRequestMessage>,
    IRecipient<FinishExternalDragMessage>,
    IRecipient<PortalPathNavigatedMessage>,
    IRecipient<LocateItemInFenceMessage>,
    IRecipient<MergeFenceAsTabMessage>,
    IRecipient<DetachFenceTabMessage>,
    IRecipient<UndoRequestedMessage>,
    IRecipient<RedoRequestedMessage>,
    IRecipient<ToastActionActivatedMessage>
{
    private const string UserDesktopWatchKey = "__desktop_user__";
    private const string PublicDesktopWatchKey = "__desktop_public__";

    private readonly ConfigService _configService;
    private readonly LayoutBackupService _backupService;
    private readonly PortalWatcherService _watcherService;
    private readonly DesktopDoubleClickHook _doubleClickHook;
    private readonly NativeDesktopIconController _nativeIconController;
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
    private readonly AppFocusMonitorService _appFocusMonitor;
    private readonly IUpdateService? _updateService;
    private readonly CancellationTokenSource _updateCheckCts = new();
    private readonly FileLoggerProvider? _fileLoggerProvider;
    private readonly string _logDirectory;
    private readonly ILogger<FenceManager> _logger;
    private readonly List<FenceWindow> _windows = [];

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _saveTimer;
    private DesktopCanvasWindow? _desktopCanvas;
    private AboutWindow? _aboutWindow;
    private QuickSearchWindow? _quickSearchWindow;
    private bool _fencesVisible = true;
    private bool _hiddenByAppFocus;
    private string _currentTopologySignature = "default";
    private bool _nativeDesktopHiddenByUs;
    private bool _disposed;

    public AppConfig Config { get; private set; }
    public bool AreFencesVisible => _fencesVisible;
    public bool IsLocked => Config.IsLocked;
    public int FenceCount => Config.Fences.Count;
    public bool AreAllFencesRolledUp => _windows.Count > 0 && _windows.All(w => w.ViewModel.IsRolledUp);
    public int ActivePageIndex => Config.ActivePageIndex;
    public int PageCount => Config.PageCount;
    public bool CanUndo => _undoService.CanUndo;
    public bool CanRedo => _undoService.CanRedo;
    public bool HasAvailableUpdate => _updateService?.HasAvailableUpdate == true;
    public string? AvailableUpdateVersion => _updateService?.CurrentState.LatestManifest?.DisplayVersionWithBuild;

    public event Action? StateUpdated;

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
        AppFocusMonitorService? appFocusMonitor = null,
        IUpdateService? updateService = null,
        FileLoggerProvider? fileLoggerProvider = null,
        ILogger<FenceManager>? logger = null)
    {
        _configService = configService;
        _backupService = backupService;
        _watcherService = watcherService;
        _doubleClickHook = doubleClickHook;
        _nativeIconController = nativeIconController;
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
        _appFocusMonitor = appFocusMonitor ?? new AppFocusMonitorService();
        _updateService = updateService;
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
    public void Receive(ToggleFencesVisibilityMessage message) => ToggleFencesVisibility();
    public void Receive(CreateVirtualFenceMessage message) => CreateVirtualFence(message.Title, message.AtX, message.AtY);
    public void Receive(CreateFolderPortalMessage message) => CreateFolderPortalFence();
    public void Receive(OrganizeDesktopRequestedMessage message) => OrganizeDesktopNow();
    public void Receive(OpenRulesWindowMessage message) => OpenRulesAndSettings();
    public void Receive(OpenBackupManagerMessage message) => OpenBackupManager();
    public void Receive(OpenAboutWindowMessage message) => OpenAbout(message.TriggerUpdateCheck);
    public void Receive(MoveItemsToFenceMessage message) => MoveItemsToFence(message.TargetFenceId, message.Paths);
    public void Receive(RemoveItemsFromFenceMessage message) => RemoveItemsFromFence(message.SourceFenceId, message.Paths);

    public void Receive(FenceMembershipChangedMessage message)
    {
        _desktopCanvas?.RefreshIcons();
        SyncNativeIconsAndSave();
    }

    public void Receive(ExplorerRestartedMessage message)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            LogMessages.LogExplorerRestarted(_logger);
            _iconService.InvalidateIcons();
            ApplyDesktopTakeoverMode();
            foreach (var w in _windows)
            {
                DesktopHostHelper.AttachToDesktopLayer(w);
                w.ViewModel.InvalidateItemIcons();
            }
            SyncNativeIconsAndSave();
        });
    }

    public void Receive(ShellIconsChangedMessage message)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (message.IncludeRecycleBin)
                _iconService.InvalidateVirtualIcons();
            else
                _iconService.InvalidateIcons();

            foreach (var w in _windows)
                w.ViewModel.InvalidateItemIcons(onlyRecycleBin: message.IncludeRecycleBin);

            _desktopCanvas?.InvalidateItemIcons(onlyRecycleBin: message.IncludeRecycleBin);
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
    public void Receive(PrepareExternalDragRequestMessage message)
        => message.Reply(_nativeIconController.TemporarilyUnhideForExternalDrag(Config, message.Paths));
    public void Receive(FinishExternalDragMessage message)
        => _nativeIconController.ReapplyHiddenAfterExternalDrag(Config, message.Entries);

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

        _desktopCanvas?.RefreshIcons();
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

        Config.Fences.Add(detached);
        CreateAndShowWindow(detached);
        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public void Receive(UndoRequestedMessage message) => UndoLayoutAction();
    public void Receive(RedoRequestedMessage message) => RedoLayoutAction();

    public void Receive(ToastActionActivatedMessage message)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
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
        ApplyDesktopTakeoverMode(syncIcons: false);
        RebuildAllFenceWindows(refreshCanvas: false);

        _doubleClickHook.Enabled = Config.DoubleClickDesktopToHide;
        _doubleClickHook.ShouldSuppress = () => Config.PauseInFullScreen && FullScreenMonitorHelper.IsFullScreenAppRunning();
        _doubleClickHook.DesktopDoubleClicked += OnDesktopDoubleClicked;
        _doubleClickHook.Start();

        _hotkeyService.HotkeyPressed += OnHotkeyPressed;
        _hotkeyService.RegistrationConflictsDetected += OnHotkeyConflictsDetected;
        _hotkeyService.Start(Config);
        _shellChangeNotifyService.Start();
        _toastService.Start();
        _appFocusMonitor.Start(
            () => Config.AutoHideOnFocusApp,
            () => Config.AppFocusRules,
            OnAppFocusRuleMatchChanged);

        ConfigureDesktopWatchers();

        if (Config.AutoOrganizeEnabled)
            OrganizeDesktopNow();

        _desktopCanvas?.RefreshIcons();
        SyncNativeIconsAndSave();
        StartupService.RepairStalePathIfNeeded(_logger);

        if (DesktopHostHelper.FindDesktopDefView() == IntPtr.Zero
            || DesktopHostHelper.FindDesktopListView() == IntPtr.Zero)
        {
            WaitForDesktopShellReadyAsync(_updateCheckCts.Token)
                .SafeFireAndForget(_logger, "WaitForDesktopShellReady");
        }

        LogMessages.LogManagerInitialized(_logger, Config.Fences.Count, Config.TakeOverDesktopIcons, Config.HideFencedNativeIcons);
        LogMessages.LogOperationTiming(_logger, "FenceManager.Initialize", sw.Elapsed.TotalMilliseconds);
        StateUpdated?.Invoke();

        if (_updateService is not null)
        {
            Task.Run(() => _updateService.CleanupOldUpdateArtifacts())
                .SafeFireAndForget(_logger, "CleanupOldUpdateArtifacts");
            RunDelayedStartupUpdateCheckAsync(_updateCheckCts.Token)
                .SafeFireAndForget(_logger, "StartupUpdateCheck");
        }
    }

    private void OnUpdateStateChanged(UpdateStateSnapshot _)
    {
        if (_disposed)
            return;
        StateUpdated?.Invoke();
    }

    private async Task WaitForDesktopShellReadyAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            if (_disposed || cancellationToken.IsCancellationRequested)
                return;

            if (DesktopHostHelper.FindDesktopDefView() == IntPtr.Zero
                || DesktopHostHelper.FindDesktopListView() == IntPtr.Zero)
            {
                continue;
            }

            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;

                ApplyDesktopTakeoverMode(syncIcons: false);
                foreach (var w in _windows)
                    DesktopHostHelper.AttachToDesktopLayer(w);

                SyncNativeIconsAndSave();
            });
            return;
        }
    }

    private async Task RunDelayedStartupUpdateCheckAsync(CancellationToken cancellationToken)
    {
        if (_updateService is null)
            return;

        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (_disposed || cancellationToken.IsCancellationRequested)
            return;

        if (!UpdateService.ShouldRunAutoCheck(Config.AutoCheckUpdatesEnabled, Config.LastUpdateCheckUtc, DateTimeOffset.UtcNow))
            return;

        var result = await _updateService
            .CheckForUpdatesAsync(Config.CustomUpdateFeedUrl, isManual: false, cancellationToken)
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
        => _ = _dispatcher.BeginInvoke(ToggleFencesVisibility);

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
        }
    }

    private void OnHotkeyConflictsDetected(IReadOnlyDictionary<HotkeyAction, string> conflicts)
    {
        var summary = string.Join(", ", conflicts.Select(kv => $"{kv.Key}={kv.Value}"));
        _messenger.Send(new TrayNotificationMessage(
            Strings.Notify_HotkeyConflictTitle,
            string.Format(Strings.Notify_HotkeyConflictBodyFormat, summary),
            IsWarning: true));
    }

    private void OnAppFocusRuleMatchChanged(FocusRuleMatch match)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;

            if (_hiddenByAppFocus != match.HideAllFences)
            {
                _hiddenByAppFocus = match.HideAllFences;
                ApplyPageAndVisibilityToWindows();
            }

            foreach (var win in _windows)
            {
                var highlight = !string.IsNullOrWhiteSpace(match.HighlightFenceTitle)
                    && win.ViewModel.Title.Equals(match.HighlightFenceTitle, StringComparison.OrdinalIgnoreCase);
                win.ViewModel.IsFocusHighlighted = highlight;
            }
        });
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            var newTopology = MonitorHelper.GetMonitorTopologySignature();
            if (Config.EnableMonitorProfiles && !string.Equals(_currentTopologySignature, newTopology, StringComparison.OrdinalIgnoreCase))
            {
                MonitorProfileService.SaveCurrentTopologyLayout(Config, _currentTopologySignature);
                _currentTopologySignature = newTopology;

                if (MonitorProfileService.TryApplyTopologyLayout(Config, newTopology, out var applied))
                {
                    foreach (var win in _windows)
                    {
                        var m = win.ViewModel.Model;
                        win.ViewModel.X = m.X;
                        win.ViewModel.Y = m.Y;
                        win.ViewModel.Width = m.Width;
                        win.ViewModel.Height = m.IsRolledUp ? FenceViewModel.HeaderHeight : m.Height;
                        win.ViewModel.PageIndex = m.PageIndex;
                    }

                    _messenger.Send(new TrayNotificationMessage(
                        Strings.Notify_DesktopLayoutTitle,
                        string.Format(Strings.Notify_MonitorProfileAppliedFormat, applied)));
                }
            }

            ClampAllFencesToVisibleMonitors();
            ApplyPageAndVisibilityToWindows();
            _desktopCanvas?.SyncBoundsToVirtualScreen();
            _desktopCanvas?.RefreshIcons();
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
                if (openWin is not null)
                {
                    openWin.ViewModel.X = fence.X;
                    openWin.ViewModel.Y = fence.Y;
                    openWin.ViewModel.Width = fence.Width;
                    if (!fence.IsRolledUp)
                        openWin.ViewModel.Height = fence.Height;
                }
            }
        }

        if (changed)
            ScheduleSave();
    }

    private void ApplyDesktopTakeoverMode(bool syncIcons = true)
    {
        if (Config.TakeOverDesktopIcons)
        {
            if (_nativeIconController.RestoreAllHiddenIcons(Config, persistAfterPositionRestore: ScheduleSave))
                SaveImmediate();

            if (DesktopHostHelper.AreDesktopIconsVisible())
            {
                var ok = DesktopHostHelper.SetDesktopIconsVisible(false);
                if (ok)
                    _nativeDesktopHiddenByUs = true;
                LogMessages.LogDesktopIconsHiddenForTakeover(_logger, ok);
            }

            if (_desktopCanvas is null)
            {
                _desktopCanvas = _windowFactory.CreateDesktopCanvasWindow();
                _desktopCanvas.Show();
            }
            else
            {
                DesktopHostHelper.AttachDesktopCanvas(_desktopCanvas);
            }

            _desktopCanvas.Visibility = Visibility.Visible;
            if (syncIcons)
                _desktopCanvas.RefreshIcons();
            DesktopHostHelper.SendToAbsoluteBottom(new WindowInteropHelper(_desktopCanvas).Handle);
        }
        else
        {
            if (_desktopCanvas is not null)
            {
                _desktopCanvas.Close();
                _desktopCanvas = null;
            }

            if (_nativeDesktopHiddenByUs)
            {
                DesktopHostHelper.SetDesktopIconsVisible(true);
                _nativeDesktopHiddenByUs = false;
            }

            if (syncIcons && Config.HideFencedNativeIcons)
                SyncNativeIconsAndSave();
        }
    }

    public void RestoreNativeDesktopIfHiddenByUs(bool waitForPositionRestore = false)
    {
        if (waitForPositionRestore)
            _nativeIconController.FlushPendingPositionRestore();

        if (_nativeIconController.RestoreAllHiddenIcons(Config, waitForPositionRestore: waitForPositionRestore))
            LogMessages.LogRestoredHiddenIcons(_logger);

        if (_nativeDesktopHiddenByUs)
        {
            DesktopHostHelper.SetDesktopIconsVisible(true);
            _nativeDesktopHiddenByUs = false;
            LogMessages.LogRestoredDesktopVisibility(_logger);
        }
    }

    private void SyncNativeIconsAndSave()
    {
        if (!Config.TakeOverDesktopIcons && Config.HideFencedNativeIcons)
        {
            if (_nativeIconController.SyncFencedIcons(Config, persistBeforeHide: SaveImmediate, persistAfterPositionRestore: ScheduleSave))
                ScheduleSave();
        }
    }

    public void SyncNativeIconsNow() => SyncNativeIconsAndSave();

    public void RestoreAllParkedNativeIconsNow()
    {
        if (_nativeIconController.RestoreAllHiddenIcons(Config, persistAfterPositionRestore: ScheduleSave))
            SaveImmediate();
        StateUpdated?.Invoke();
    }

    public void ToggleHideFencedNativeIcons()
    {
        Config.HideFencedNativeIcons = !Config.HideFencedNativeIcons;
        if (!Config.HideFencedNativeIcons)
        {
            _nativeIconController.RestoreAllHiddenIcons(Config, persistAfterPositionRestore: ScheduleSave);
            SaveImmediate();
        }
        else
        {
            if (!Config.TakeOverDesktopIcons)
                SyncNativeIconsAndSave();
            ScheduleSave();
        }

        StateUpdated?.Invoke();
    }

    private void RebuildAllFenceWindows(bool refreshCanvas = true)
    {
        foreach (var win in _windows.ToList())
        {
            _watcherService.Unwatch(win.ViewModel.Id);
            win.Close();
        }
        _windows.Clear();

        foreach (var fenceModel in Config.Fences)
            CreateAndShowWindow(fenceModel);

        if (refreshCanvas)
            _desktopCanvas?.RefreshIcons();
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
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Strings.Dialog_CreatePortalDescription,
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return null;

        var path = dialog.SelectedPath;
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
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
        int days = 7)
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
        var showAny = _fencesVisible && !_hiddenByAppFocus;
        foreach (var win in _windows)
        {
            var shouldShow = showAny && win.ViewModel.PageIndex == Config.ActivePageIndex;
            win.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
            if (shouldShow)
                DesktopHostHelper.SendToFenceLayer(new WindowInteropHelper(win).Handle);
        }
    }

    public void ToggleFencesVisibility() => SetFencesVisibility(!_fencesVisible);

    public void SetFencesVisibility(bool visible)
    {
        _fencesVisible = visible;
        ApplyPageAndVisibilityToWindows();

        if (!visible)
            _iconService.CompactCache(0.5);

        StateUpdated?.Invoke();
    }

    public void ToggleRollUpAllFences()
    {
        if (_windows.Count == 0)
            return;

        var shouldRollUp = _windows.Any(w => !w.ViewModel.IsRolledUp);
        foreach (var win in _windows)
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

        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public void SetDesktopRightClickMode(DesktopRightClickMode mode)
    {
        if (Config.DesktopRightClickMode == mode)
            return;

        Config.DesktopRightClickMode = mode;
        ScheduleSave();
        StateUpdated?.Invoke();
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

    public void OrganizeDesktopNow(IReadOnlyList<AutoRuleModel>? overrideRules = null)
    {
        using var scope = _logger.BeginScope("OrganizeDesktop");
        var sw = Stopwatch.StartNew();

        var entries = AutoRuleEngine.ScanDesktopEntries(Config.IncludePublicDesktop, Config.NativeHiddenAttributes);
        if (entries.Count == 0)
            return;

        _backupService.CreateBackupIfChanged(Config, string.Format(Strings.Backup_AutoBackupBeforeOrganizeFormat, DateTime.Now));
        _undoService.PushUndoPoint(Config, "OrganizeDesktop");

        var wa = SystemParameters.WorkArea;
        var result = AutoRuleEngine.OrganizeEntries(entries, Config, wa.Width, wa.Height, overrideRules, _ruleMatchers);

        foreach (var created in result.CreatedFences)
            CreateAndShowWindow(created);

        if (result.AddedItems.Count > 0)
        {
            var touchedIds = result.AddedItems.Select(a => a.Fence.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var win in _windows.Where(w => touchedIds.Contains(w.ViewModel.Id)))
                win.ViewModel.ReloadItemsAsync().SafeFireAndForget(_logger, $"OrganizeReload({win.ViewModel.Title})");

            _desktopCanvas?.RefreshIcons();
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
        _desktopCanvas?.RefreshIcons();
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
            LogMessages.LogImmediateSaveFailed(_logger, ex);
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

        var entries = _windows
            .SelectMany(w => w.ViewModel.Items.Select(item => new QuickSearchEntry(w.ViewModel.Title, item, w.ViewModel.Id)))
            .ToList();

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
        var prevTakeOver = Config.TakeOverDesktopIcons;
        var prevHideNative = Config.HideFencedNativeIcons;
        var dialog = _windowFactory.CreateRulesWindow(Config, rules => OrganizeDesktopNow(rules));
        if (dialog.ShowDialog() == true)
        {
            _doubleClickHook.Enabled = Config.DoubleClickDesktopToHide;
            _iconService.PauseInFullScreen = Config.PauseInFullScreen;
            _iconService.EnableDiskThumbnailCache = Config.EnableDiskThumbnailCache;
            _hotkeyService.ReloadBindings(Config);

            if (prevTakeOver != Config.TakeOverDesktopIcons)
            {
                ApplyDesktopTakeoverMode();
            }
            else if (prevHideNative != Config.HideFencedNativeIcons)
            {
                if (!Config.HideFencedNativeIcons)
                {
                    if (_nativeIconController.RestoreAllHiddenIcons(Config, persistAfterPositionRestore: ScheduleSave))
                        SaveImmediate();
                }
                else if (!Config.TakeOverDesktopIcons)
                {
                    SyncNativeIconsAndSave();
                }
            }
            else
            {
                _desktopCanvas?.RefreshIcons();
                SyncNativeIconsAndSave();
            }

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
        _doubleClickHook.Enabled = Config.DoubleClickDesktopToHide;
        _iconService.PauseInFullScreen = Config.PauseInFullScreen;
        _iconService.EnableDiskThumbnailCache = Config.EnableDiskThumbnailCache;
        _fileLoggerProvider?.SetMinimumLevel(Config.VerboseLoggingEnabled ? LogLevel.Debug : LogLevel.Information);
        _hotkeyService.ReloadBindings(Config);

        ApplyDesktopTakeoverMode(syncIcons: false);
        RebuildAllFenceWindows(refreshCanvas: false);
        _desktopCanvas?.RefreshIcons();
        SyncNativeIconsAndSave();
        ConfigureDesktopWatchers();
        SaveImmediate();
        StateUpdated?.Invoke();
    }

    private IReadOnlyList<(string Id, string Title)> GetVirtualFenceSummaries()
        => _windows
            .Where(w => !w.ViewModel.IsPortal)
            .Select(w => (w.ViewModel.Id, w.ViewModel.Title))
            .ToList();

    private void MoveItemsToFence(string targetFenceId, IReadOnlyList<string> paths)
    {
        var target = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(targetFenceId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return;

        target.ViewModel.AddPathsAsync(paths).SafeFireAndForget(_logger, "MoveItemsToFence");
    }

    private void RemoveItemsFromFence(string sourceFenceId, IReadOnlyList<string> paths)
    {
        var src = _windows.FirstOrDefault(w => w.ViewModel.Id.Equals(sourceFenceId, StringComparison.OrdinalIgnoreCase));
        if (src is null || src.ViewModel.IsPortal)
            return;

        var keySet = paths.Select(DesktopCanvasService.NormalizeKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = src.ViewModel.Items
            .Where(i => keySet.Contains(DesktopCanvasService.NormalizeKey(i.FullPath)))
            .ToList();

        src.ViewModel.RemoveItems(matches, sendToRecycleBin: false);
    }

    private FenceWindow CreateAndShowWindow(FenceModel model)
    {
        var asyncLoad = model.Kind is FenceKind.FolderPortal or FenceKind.SmartQuery;
        var vm = new FenceViewModel(model, Config.IsLocked, loadItemsImmediately: !asyncLoad, _messenger, _logger);
        var window = _windowFactory.CreateFenceWindow(vm);

        _windows.Add(window);

        if (model.Kind == FenceKind.FolderPortal && !string.IsNullOrWhiteSpace(model.PortalPath))
            WatchPortal(vm);

        if (_fencesVisible && !_hiddenByAppFocus && model.PageIndex == Config.ActivePageIndex)
            window.Show();

        if (asyncLoad)
            vm.ReloadItemsAsync().SafeFireAndForget(_logger, $"InitialAsyncLoad({model.Title})");

        return window;
    }

    private void WatchPortal(FenceViewModel vm, string? overridePath = null)
    {
        var path = string.IsNullOrWhiteSpace(overridePath) ? vm.ActivePortalPath : overridePath;
        _watcherService.Watch(
            vm.Id,
            path,
            () => _ = _dispatcher.BeginInvoke(() => vm.ReloadItemsAsync().SafeFireAndForget(_logger, $"PortalWatchReload({vm.Title})")),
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
                if (Config.AutoOrganizeEnabled)
                    OrganizeDesktopNow();
                foreach (var win in _windows.Where(w => !w.ViewModel.IsPortal))
                    win.ViewModel.RefreshItemsExistenceAsync().SafeFireAndForget(_logger, $"RefreshExistence({win.ViewModel.Title})");
                _desktopCanvas?.RefreshIcons();
                SyncNativeIconsAndSave();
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
        var list = new List<RectBox>(_windows.Count);
        foreach (var w in _windows)
        {
            if (w.ViewModel.Id == excludeId || w.Visibility != Visibility.Visible)
                continue;
            list.Add(new RectBox(w.Left, w.Top, w.Width, w.Height));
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

        var confirm = System.Windows.MessageBox.Show(msg, Strings.App_Name, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        _undoService.PushUndoPoint(Config, $"DeleteFence({window.ViewModel.Title})");
        _watcherService.Unwatch(window.ViewModel.Id);
        Config.Fences.Remove(window.ViewModel.Model);
        _windows.Remove(window);
        window.Close();

        _desktopCanvas?.RefreshIcons();
        SyncNativeIconsAndSave();
        ScheduleSave();
        StateUpdated?.Invoke();
    }

    public void SaveNativeDesktopSnapshot()
    {
        try
        {
            var count = _snapshotService.SaveCurrentLayout();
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

        try
        {
            var started = Process.Start(new ProcessStartInfo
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

    public void SaveImmediate()
    {
        _saveTimer.Stop();
        var seq = _configService.AllocateSaveSequence();
        try
        {
            _configService.Save(Config, seq);
        }
        catch (Exception ex)
        {
            LogMessages.LogImmediateSaveFailed(_logger, ex);
        }
    }

    private void ScheduleSave()
    {
        if (_disposed)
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
        if (_disposed)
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
                var meta = _backupService.CreateBackup(Config, name);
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
            var full = Path.GetFullPath(rawPath);
            if (!full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return false;

            var forbiddenRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            };

            foreach (var root in forbiddenRoots)
            {
                if (!string.IsNullOrWhiteSpace(root) && FileOperationHelper.IsSameOrSubPath(root, full))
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
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        _nativeIconController.FlushPendingPositionRestore();
        RestoreNativeDesktopIfHiddenByUs(waitForPositionRestore: true);
        SaveImmediate();

        _shellChangeNotifyService.Dispose();
        _toastService.Dispose();
        _appFocusMonitor.Dispose();
        _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
        _hotkeyService.RegistrationConflictsDetected -= OnHotkeyConflictsDetected;
        _hotkeyService.Dispose();
        _doubleClickHook.DesktopDoubleClicked -= OnDesktopDoubleClicked;
        _doubleClickHook.Dispose();
        _watcherService.Dispose();

        foreach (var win in _windows.ToList())
            win.Close();
        _windows.Clear();

        _desktopCanvas?.Close();
        _desktopCanvas = null;

        _quickSearchWindow?.Close();
        _quickSearchWindow = null;

        _aboutWindow?.Close();
        _aboutWindow = null;
    }
}
