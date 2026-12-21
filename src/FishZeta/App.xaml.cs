using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using Fish.Precursor.EngineRender;
using Fish.Precursor.Kernel.Engine;
using Fish.Precursor.Kernel.Location;
using Fish.Precursor.Kernel.Network;
using Fish.Precursor.Kernel.Weather;
using FishZeta.Interop;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.Views;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;
using Windows.Win32;

namespace FishZeta;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _serviceProvider;
    private FileLoggerProvider? _fileLoggerProvider;
    private FenceManager? _fenceManager;
    private TrayIconService? _trayService;
    private ThemeService? _themeService;
    private SingleInstanceIpcService? _ipcService;
    private WatchdogHost? _watchdogHost;
    private StartupSplashHost? _startupSplash;
    private SessionEndMonitor? _sessionEndMonitor;
    private FileLoggerProvider? _auxiliaryLoggerProvider;
    private ILogger<App>? _logger;
    private int _crashCleanupRan;
    private int _sessionCleanupRan;
    private int _sessionEndingFlag;
    private bool _isWatchdogMode;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var isToastActivated = false;
        try { isToastActivated = ToastNotificationManagerCompat.WasCurrentProcessToastActivated(); } catch { }

        var filteredArgs = StripAndWaitForParentPid(e.Args);
        var consoleAttached = filteredArgs.Length > 0 && TryAttachParentConsole();
        var outcome = CliCommandService.Parse(filteredArgs);
        switch (outcome.Mode)
        {
            case CliMode.Restore:
                _auxiliaryLoggerProvider = new FileLoggerProvider();
                var restored = CrashRecoveryService.RunStandaloneRestore(
                    logger: _auxiliaryLoggerProvider.CreateLogger("CrashRecovery"),
                    skipIfLiveInstanceRunning: true);
                _auxiliaryLoggerProvider.Flush();
                if (consoleAttached)
                {
                    Console.WriteLine(restored ? "Desktop icons restored." : "No parked desktop icons to restore.");
                    DetachConsoleIfNeeded(consoleAttached);
                }
                Shutdown(0);
                return;

            case CliMode.Watchdog:
                _isWatchdogMode = true;
                DetachConsoleIfNeeded(consoleAttached);
                _auxiliaryLoggerProvider = new FileLoggerProvider();
                _sessionEndMonitor = new SessionEndMonitor(OnSessionEndedMessage, HandleSessionEndingQuery, HandleSessionEndCancelled);
                var watchdogLogger = _auxiliaryLoggerProvider.CreateLogger("Watchdog");
                CrashRecoveryService.RunWatchdogLoop(
                    outcome.ParentPid,
                    outcome.GracefulEventName,
                    Dispatcher,
                    () =>
                    {
                        _auxiliaryLoggerProvider?.Flush();
                        Shutdown(0);
                    },
                    watchdogLogger,
                    isSessionEnding: () => Volatile.Read(ref _sessionEndingFlag) != 0,
                    onAbnormalExit: (parentPid, restoredIcons) => ShowWatchdogCrashWarning(parentPid, restoredIcons, watchdogLogger));
                return;

            case CliMode.CrashWarning:
                _isWatchdogMode = true;
                DetachConsoleIfNeeded(consoleAttached);
                _auxiliaryLoggerProvider = new FileLoggerProvider();
                _sessionEndMonitor = new SessionEndMonitor(OnSessionEndedMessage, HandleSessionEndingQuery, HandleSessionEndCancelled);
                var crashWarnLogger = _auxiliaryLoggerProvider.CreateLogger("CrashWarning");
                CrashRecoveryService.RunCrashWarningWait(
                    outcome.ParentPid,
                    Dispatcher,
                    () =>
                    {
                        _auxiliaryLoggerProvider?.Flush();
                        Shutdown(0);
                    },
                    crashWarnLogger,
                    (parentPid, restoredIcons) => ShowWatchdogCrashWarning(parentPid, restoredIcons, crashWarnLogger),
                    isSessionEnding: () => Volatile.Read(ref _sessionEndingFlag) != 0);
                return;

            case CliMode.RemoteCommand:
                var remoteResponse = SingleInstanceIpcService.TrySendCommand(outcome.RemoteCommand!, outcome.RemoteArg);
                if (consoleAttached)
                {
                    if (remoteResponse is null)
                        Console.Error.WriteLine("FishZeta is not running or did not respond.");
                    else if (remoteResponse.Ok)
                        Console.WriteLine(remoteResponse.Message);
                    else
                        Console.Error.WriteLine(remoteResponse.Message);
                    DetachConsoleIfNeeded(consoleAttached);
                }
                Shutdown(remoteResponse?.Ok == true ? 0 : 1);
                return;

            case CliMode.HelpOrError:
                DetachConsoleIfNeeded(consoleAttached);
                Shutdown(outcome.ExitCode);
                return;

            case CliMode.ApplyUpdate:
                DetachConsoleIfNeeded(consoleAttached);
                _auxiliaryLoggerProvider = new FileLoggerProvider();
                var applyResult = UpdateApplierService.Run(
                    outcome.ParentPid,
                    outcome.UpdateSourceDir!,
                    outcome.UpdateTargetDir!,
                    relaunchApp: true,
                    logger: _auxiliaryLoggerProvider.CreateLogger("UpdateApplier"),
                    isDeltaPatch: outcome.UpdateIsDelta,
                    deleteListPath: outcome.UpdateDeleteListPath);
                _auxiliaryLoggerProvider.Flush();
                Shutdown(applyResult.Success ? 0 : 1);
                return;
        }

        DetachConsoleIfNeeded(consoleAttached);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, "FishZeta_SingleInstance_Mutex_v1", out var createdNew);
        if (!createdNew)
        {
            if (isToastActivated)
            {
                // Toast activation callback is delivered to the running instance; exit quietly.
                Shutdown(0);
                return;
            }

            var forwarded = SingleInstanceIpcService.TrySendCommand("show");
            if (forwarded?.Ok != true)
                System.Windows.MessageBox.Show(Strings.App_AlreadyRunningMessage, Strings.App_Name, MessageBoxButton.OK, MessageBoxImage.Information);

            Shutdown(0);
            return;
        }

        _serviceProvider = ConfigureServices();
        _fileLoggerProvider = _serviceProvider.GetRequiredService<FileLoggerProvider>();
        _logger = _serviceProvider.GetRequiredService<ILogger<App>>();
        _fenceManager = _serviceProvider.GetRequiredService<FenceManager>();
        ApplyLanguagePreference(_fenceManager.Config.Language);
        _themeService = _serviceProvider.GetRequiredService<ThemeService>();
        _themeService.SetPreference(_fenceManager.Config.ThemePreference);
        _themeService.Initialize();
        if (_fenceManager.Config.ShowStartupSplash)
            _startupSplash = StartupSplashHost.Start(Resources);

        ShellIconService.BindInstance(_serviceProvider.GetRequiredService<IShellIconService>());

        DispatcherUnhandledException += (_, args) =>
        {
            LogMessages.LogUnhandledUiException(_logger, args.Exception);
            EmergencyCleanupOnCrash(CrashReportKind.UnhandledUiException, args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            LogMessages.LogUnhandledDomainException(_logger, ex);
            EmergencyCleanupOnCrash(CrashReportKind.UnhandledDomainException, ex);
        };

        LogMessages.LogStartingUp(_logger);
        _sessionEndMonitor = new SessionEndMonitor(OnSessionEndedMessage, HandleSessionEndingQuery, HandleSessionEndCancelled);
        var pendingCrashReport = CrashWarningService.TryConsumePendingCrashReport();
        CrashWarningService.TryWriteActiveSession(Environment.ProcessId);
        // Concertante's OwnerWatchThreadProc automatically detaches and restores desktop icons if FishZeta
        // terminates abnormally, so only spawn the resident watchdog process when legacy disk-hidden
        // attributes still need crash protection or Concertante DLL is absent.
        var shellHookClient = _serviceProvider.GetRequiredService<NativeDesktopShellHookClient>();
        if (_fenceManager.Config.NativeHiddenAttributes.Count > 0 || !shellHookClient.IsHookDllAvailable)
            _watchdogHost = WatchdogHost.TryStart(_logger);
        _trayService = _serviceProvider.GetRequiredService<TrayIconService>();
        var splashReadySignaled = 0;
        void SignalSplashReadyOnce()
        {
            if (Interlocked.Exchange(ref splashReadySignaled, 1) == 0)
                _startupSplash?.SignalStartupReady();
        }

        _fenceManager.StartupFencesRevealed += SignalSplashReadyOnce;
        _fenceManager.Initialize();

        _ipcService = _serviceProvider.GetRequiredService<SingleInstanceIpcService>();
        _ipcService.StartServer(req =>
        {
            try
            {
                return Dispatcher.Invoke(
                    () => _fenceManager.ExecuteIpcCommand(req),
                    System.Windows.Threading.DispatcherPriority.Normal,
                    CancellationToken.None,
                    TimeSpan.FromSeconds(4));
            }
            catch (TimeoutException)
            {
                return new Models.IpcCommandResponse(false, "UI thread timed out handling IPC command.");
            }
        });

        if (!_fenceManager.IsStartupRevealPending)
            SignalSplashReadyOnce();
        NotifyPendingCrashReportOnStartup(pendingCrashReport);
    }

    private ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        var fileLoggerProvider = new FileLoggerProvider();

        services.AddSingleton(fileLoggerProvider);
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(fileLoggerProvider);
        });

        services.AddSingleton<IMessenger>(WeakReferenceMessenger.Default);
        services.AddSingleton(_ => new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = 4096,
            CompactionPercentage = 0.25,
            TrackStatistics = true
        }));

        services.AddSingleton<ConfigService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<LayoutBackupService>();
        services.AddSingleton<LayoutUndoService>();
        services.AddSingleton<ThumbnailDiskCache>();
        services.AddSingleton<PortalWatcherService>();
        services.AddSingleton<DesktopDoubleClickHook>();
        services.AddSingleton<IDesktopIconPositionProvider, ShellDesktopPositionService>();
        services.AddSingleton<NativeDesktopIconController>();
        services.AddSingleton<NativeDesktopShellHookClient>();
        services.AddSingleton<DesktopLayoutSnapshotService>();
        services.AddSingleton<GlobalHotkeyService>();
        services.AddSingleton<IShellIconService, ShellIconServiceInstance>();
        services.AddSingleton<ShellChangeNotifyService>();
        services.AddSingleton<DiagnosticsExportService>();
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<IWindowFactory, WindowFactory>();
        services.AddSingleton<IToastNotificationService, ToastNotificationService>();
        services.AddSingleton<SingleInstanceIpcService>();

        services.AddSingleton<IRuleMatcher, FolderRuleMatcher>();
        services.AddSingleton<IRuleMatcher, PatternRuleMatcher>();
        services.AddSingleton<IRuleMatcher, ExtensionRuleMatcher>();
        services.AddSingleton<IRuleMatcher, ShortcutTargetRuleMatcher>();
        services.AddSingleton<IRuleMatcher, FileMetadataRuleMatcher>();
        services.AddSingleton<IRuleMatcher, FallbackRuleMatcher>();

        services.AddSingleton<IPrecursorHttpClientProvider>(_ =>
            new PrecursorHttpClientProvider(userAgent: $"FishZeta/{AppVersionInfo.FromAssembly().DisplayText}"));
        services.AddSingleton<ISystemPerfEngine>(sp =>
            new NativeSystemPerfEngine(logger: sp.GetRequiredService<ILogger<NativeSystemPerfEngine>>()));
        services.AddSingleton<ILocationService>(sp =>
            new PrecursorLocationService(
                sp.GetRequiredService<IPrecursorHttpClientProvider>(),
                sp.GetRequiredService<ILogger<PrecursorLocationService>>()));
        services.AddSingleton<IWeatherProvider, OpenMeteoWeatherProvider>();
        services.AddSingleton<IWeatherService>(sp =>
            new PrecursorWeatherService(
                sp.GetRequiredService<IWeatherProvider>(),
                AppPaths.WidgetCacheDirectory,
                logger: sp.GetRequiredService<ILogger<PrecursorWeatherService>>()));
        services.AddSingleton<WidgetHostManager>();

        services.AddSingleton<FenceManager>();
        services.AddSingleton(sp => new TrayIconService(
            sp.GetRequiredService<FenceManager>(),
            () => Shutdown(),
            sp.GetRequiredService<IMessenger>(),
            sp.GetRequiredService<IToastNotificationService>()));

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
    }

    internal static void ApplyLanguagePreference(string? languageCode)
    {
        try
        {
            var culture = string.IsNullOrWhiteSpace(languageCode)
                ? CultureInfo.InstalledUICulture
                : CultureInfo.GetCultureInfo(languageCode.Trim());
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
            Thread.CurrentThread.CurrentUICulture = culture;
            Thread.CurrentThread.CurrentCulture = culture;
            Strings.Culture = culture;
        }
        catch
        {
            // Keep system default culture on invalid code
        }
    }

    private static bool TryAttachParentConsole()
    {
        try
        {
            return PInvoke.AttachConsole(unchecked((uint)-1));
        }
        catch
        {
            return false;
        }
    }

    private static void DetachConsoleIfNeeded(bool attached)
    {
        if (!attached)
            return;

        try { Console.Out.Flush(); Console.Error.Flush(); } catch { }
        try { PInvoke.FreeConsole(); } catch { }
    }

    private static string[] StripAndWaitForParentPid(string[] args)
    {
        if (args.Length >= 2 && args[0].Equals("--wait-pid", StringComparison.OrdinalIgnoreCase) && int.TryParse(args[1], out var waitPid) && waitPid > 0)
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(waitPid);
                proc.WaitForExit(8000);
            }
            catch
            {
                // Parent already exited
            }

            return args.Skip(2).ToArray();
        }

        return args;
    }

    private void EmergencyCleanupOnCrash(string kind, Exception? exception)
    {
        if (Interlocked.Exchange(ref _crashCleanupRan, 1) != 0)
            return;

        var cleanupSucceeded = false;
        try
        {
            _fenceManager?.RestoreNativeDesktopIfHiddenByUs(waitForPositionRestore: true);
            _fenceManager?.SaveImmediate();
            cleanupSucceeded = true;
        }
        catch
        {
            // Leave cleanupSucceeded = false so the watchdog also runs standalone recovery
        }

        CrashReport? report = null;
        try
        {
            report = CrashWarningService.BuildFromException(kind, exception, Environment.ProcessId, cleanupSucceeded);
            if (CrashWarningService.TryWriteReport(report) && _logger is not null)
                LogMessages.LogCrashReportRecorded(_logger, report.Kind, report.ProcessId, report.DesktopIconsRestored);
        }
        catch
        {
            // Never throw while handling a fatal crash
        }

        try
        {
            _fileLoggerProvider?.Flush();
        }
        catch
        {
            // Ignore flush errors on crash path
        }

        // If the watchdog is still alive, let it display the warning cleanly after this process exits.
        // If the watchdog exited prematurely or failed to start, spawn a one-shot crash-warning helper
        // (or fall back to an in-process UI dialog if spawning fails on the UI thread).
        if (_watchdogHost?.IsAlive != true)
        {
            var helperLaunched = CrashWarningService.TryLaunchCrashWarningHelper(Environment.ProcessId);
            if (!helperLaunched && report is not null && Dispatcher.CheckAccess())
            {
                try
                {
                    report.ImmediateWarningShown = true;
                    CrashWarningService.TryWriteReport(report);

                    var message = CrashWarningService.FormatWarningMessage(report, isStartupReminder: false);
                    var selected = FluentMessageBox.ShowActions(
                        message,
                        Strings.Crash_WarningTitle,
                        MessageBoxImage.Error,
                        [
                            new FluentDialogAction("close", Strings.Crash_ActionClose, IsCancel: true),
                            new FluentDialogAction("open_logs", Strings.Crash_ActionOpenLogs, CloseOnClick: false, OnClick: () => CrashWarningService.OpenLogDirectory()),
                            new FluentDialogAction("restart", Strings.Crash_ActionRestart, IsPrimary: true, IsDefault: true)
                        ],
                        showInTaskbar: true);

                    if (selected == "restart")
                        CrashWarningService.TryRelaunchApp(waitForParentPid: Environment.ProcessId);
                }
                catch
                {
                    // Never throw while handling a fatal crash
                }
            }
        }
    }

    private void ShowWatchdogCrashWarning(int parentPid, bool restoredIcons, ILogger logger)
    {
        ThemeService? watchdogTheme = null;
        try
        {
            var config = new ConfigService().Load();
            ApplyLanguagePreference(config.Language);
            watchdogTheme = new ThemeService();
            watchdogTheme.SetPreference(config.ThemePreference);
            watchdogTheme.Initialize();
        }
        catch
        {
            // Keep default dark theme and system locale if config is unreadable
        }

        try
        {
            var report = CrashWarningService.PrepareWatchdogReport(parentPid, restoredIcons);
            report.ImmediateWarningShown = true;
            CrashWarningService.TryWriteReport(report);

            var message = CrashWarningService.FormatWarningMessage(report, isStartupReminder: false);
            var selected = FluentMessageBox.ShowActions(
                message,
                Strings.Crash_WarningTitle,
                MessageBoxImage.Error,
                [
                    new FluentDialogAction("close", Strings.Crash_ActionClose, IsCancel: true),
                    new FluentDialogAction("open_logs", Strings.Crash_ActionOpenLogs, CloseOnClick: false, OnClick: () => CrashWarningService.OpenLogDirectory()),
                    new FluentDialogAction("restart", Strings.Crash_ActionRestart, IsPrimary: true, IsDefault: true)
                ],
                showInTaskbar: true);

            LogMessages.LogWatchdogCrashWarningShown(logger, parentPid, selected ?? "dismissed");
            _auxiliaryLoggerProvider?.Flush();

            if (selected == "restart")
                CrashWarningService.TryRelaunchApp();
        }
        catch
        {
            // Ignore UI errors in watchdog warning path
        }
        finally
        {
            watchdogTheme?.Dispose();
        }
    }

    private void NotifyPendingCrashReportOnStartup(CrashReport? report)
    {
        if (report is null)
            return;

        if (_logger is not null)
            LogMessages.LogPreviousCrashDetected(_logger, report.Kind, report.ProcessId, report.ImmediateWarningShown);

        if (report.ImmediateWarningShown)
        {
            var messenger = _serviceProvider?.GetService<IMessenger>();
            messenger?.Send(new TrayNotificationMessage(
                Strings.Crash_WarningTitle,
                Strings.Crash_ToastBody,
                IsWarning: false,
                ActionId: "open_logs",
                ActionLabel: Strings.Crash_ActionOpenLogs,
                IsError: true));
            return;
        }

        var message = CrashWarningService.FormatWarningMessage(report, isStartupReminder: true);
        _ = Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            () => FluentMessageBox.ShowActions(
                message,
                Strings.Crash_WarningTitle,
                MessageBoxImage.Error,
                [
                    new FluentDialogAction("open_logs", Strings.Crash_ActionOpenLogs, CloseOnClick: false, OnClick: () => CrashWarningService.OpenLogDirectory()),
                    new FluentDialogAction("ok", Strings.Common_Ok, IsPrimary: true, IsDefault: true, IsCancel: true)
                ]));
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Never block Windows shutdown/logoff. Run fast, reversible icon release during WM_QUERYENDSESSION
        // because Windows can terminate the process before WM_ENDSESSION or OnExit finishes (and SM_SHUTTINGDOWN
        // is not always set yet). If shutdown is cancelled (WM_ENDSESSION wParam == 0), HandleSessionEndCancelled rolls back.
        e.Cancel = false;
        HandleSessionEndingQuery(e.ReasonSessionEnding);
        base.OnSessionEnding(e);
    }

    private void HandleSessionEndingQuery(ReasonSessionEnding reason)
    {
        Volatile.Write(ref _sessionEndingFlag, 1);

        if (_isWatchdogMode)
            return;

        if (Interlocked.Exchange(ref _sessionCleanupRan, 1) != 0)
            return;

        _watchdogHost?.SetRestartSuppressed(true);
        if (_logger is not null)
            LogMessages.LogSessionEnding(_logger, reason);

        CrashWarningService.TryClearActiveSession();

        // Isolate each step so a UI window close error (e.g. TrayFlyoutWindow during shutdown)
        // can never skip restoring desktop icon attributes or persisting config.json.
        try
        {
            _fenceManager?.PrepareForSessionEnding(reason);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogMessages.LogSessionEndingStepFailed(_logger, ex, nameof(FenceManager.PrepareForSessionEnding));
        }

        try
        {
            _fenceManager?.SaveImmediate(lockTimeoutMs: 300);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogMessages.LogSessionEndingStepFailed(_logger, ex, nameof(FenceManager.SaveImmediate));
        }

        try
        {
            _trayService?.PrepareForShutdown();
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogMessages.LogSessionEndingStepFailed(_logger, ex, nameof(TrayIconService.PrepareForShutdown));
        }

        _fileLoggerProvider?.Flush(timeoutMs: 500);
    }

    private void OnSessionEndedMessage(ReasonSessionEnding reason)
    {
        HandleConfirmedSessionEnding(reason);
        if (_isWatchdogMode || Windows.Count == 0)
            _ = Dispatcher.BeginInvoke(() => Shutdown(0));
    }

    private void HandleConfirmedSessionEnding(ReasonSessionEnding reason)
    {
        HandleSessionEndingQuery(reason);

        if (_isWatchdogMode)
        {
            _auxiliaryLoggerProvider?.Flush(timeoutMs: 500);
            return;
        }

        try
        {
            _fenceManager?.ConfirmSessionEnding(reason);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogMessages.LogSessionEndingStepFailed(_logger, ex, nameof(FenceManager.ConfirmSessionEnding));
        }

        _watchdogHost?.SignalGracefulExit();
        _fileLoggerProvider?.Flush(timeoutMs: 500);
    }

    private void HandleSessionEndCancelled()
    {
        if (_isWatchdogMode)
        {
            Volatile.Write(ref _sessionEndingFlag, 0);
            return;
        }

        if (Dispatcher.HasShutdownStarted)
            return;

        if (Interlocked.Exchange(ref _sessionCleanupRan, 0) == 0)
        {
            Volatile.Write(ref _sessionEndingFlag, 0);
            return;
        }

        Volatile.Write(ref _sessionEndingFlag, 0);
        CrashWarningService.TryWriteActiveSession(Environment.ProcessId);
        _watchdogHost?.SetRestartSuppressed(false);

        try
        {
            _fenceManager?.CancelSessionEnding();
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogMessages.LogSessionEndingStepFailed(_logger, ex, nameof(FenceManager.CancelSessionEnding));
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_isWatchdogMode
            && Volatile.Read(ref _crashCleanupRan) == 0
            && (Volatile.Read(ref _sessionEndingFlag) != 0 || SessionEndMonitor.IsSystemShuttingDown()))
        {
            HandleConfirmedSessionEnding(ReasonSessionEnding.Shutdown);
        }

        if (_logger is not null)
            LogMessages.LogShuttingDown(_logger);

        if (Volatile.Read(ref _crashCleanupRan) == 0)
        {
            CrashWarningService.TryClearActiveSession();
            _watchdogHost?.SignalGracefulExit();
        }
        _sessionEndMonitor?.Dispose();
        _sessionEndMonitor = null;
        ShellIconService.BindInstance(null);
        _startupSplash?.CloseImmediately();
        _startupSplash = null;
        _ipcService?.Dispose();
        _ipcService = null;
        _trayService = null;
        _themeService = null;
        _serviceProvider?.Dispose();
        _serviceProvider = null;
        _fileLoggerProvider?.Flush();
        _fileLoggerProvider?.Dispose();
        _fileLoggerProvider = null;
        _watchdogHost?.Dispose();
        _auxiliaryLoggerProvider?.Flush();
        _auxiliaryLoggerProvider?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
