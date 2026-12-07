using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.Views;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;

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
    private FileLoggerProvider? _auxiliaryLoggerProvider;
    private ILogger<App>? _logger;
    private int _crashCleanupRan;
    private int _sessionCleanupRan;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var isToastActivated = false;
        try { isToastActivated = ToastNotificationManagerCompat.WasCurrentProcessToastActivated(); } catch { }

        var filteredArgs = StripAndWaitForParentPid(e.Args);
        var outcome = CliCommandService.Parse(filteredArgs);
        switch (outcome.Mode)
        {
            case CliMode.Restore:
                _auxiliaryLoggerProvider = new FileLoggerProvider();
                CrashRecoveryService.RunStandaloneRestore(logger: _auxiliaryLoggerProvider.CreateLogger("CrashRecovery"));
                _auxiliaryLoggerProvider.Flush();
                Shutdown(0);
                return;

            case CliMode.Watchdog:
                _auxiliaryLoggerProvider = new FileLoggerProvider();
                CrashRecoveryService.RunWatchdogLoop(
                    outcome.ParentPid,
                    outcome.GracefulEventName,
                    Dispatcher,
                    () =>
                    {
                        _auxiliaryLoggerProvider?.Flush();
                        Shutdown(0);
                    },
                    _auxiliaryLoggerProvider.CreateLogger("Watchdog"));
                return;

            case CliMode.RemoteCommand:
                var remoteResponse = SingleInstanceIpcService.TrySendCommand(outcome.RemoteCommand!, outcome.RemoteArg);
                Shutdown(remoteResponse?.Ok == true ? 0 : 1);
                return;

            case CliMode.HelpOrError:
                Shutdown(outcome.ExitCode);
                return;

            case CliMode.ApplyUpdate:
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
        _themeService = _serviceProvider.GetRequiredService<ThemeService>();
        _themeService.Initialize();
        _startupSplash = StartupSplashHost.Start(Resources);
        _fenceManager = _serviceProvider.GetRequiredService<FenceManager>();

        ShellIconService.BindInstance(_serviceProvider.GetRequiredService<IShellIconService>());

        DispatcherUnhandledException += (_, args) =>
        {
            LogMessages.LogUnhandledUiException(_logger, args.Exception);
            EmergencyCleanupOnCrash();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogMessages.LogUnhandledDomainException(_logger, args.ExceptionObject as Exception);
            EmergencyCleanupOnCrash();
        };
        SystemEvents.SessionEnding += OnSessionEnding;

        LogMessages.LogStartingUp(_logger);
        _watchdogHost = WatchdogHost.TryStart(_logger);
        _fenceManager.Initialize();
        _trayService = _serviceProvider.GetRequiredService<TrayIconService>();

        _ipcService = _serviceProvider.GetRequiredService<SingleInstanceIpcService>();
        _ipcService.StartServer(req => Dispatcher.Invoke(() => _fenceManager.ExecuteIpcCommand(req)));

        _startupSplash?.SignalStartupReady();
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
        services.AddSingleton<AppFocusMonitorService>();
        services.AddSingleton<ThumbnailDiskCache>();
        services.AddSingleton<PortalWatcherService>();
        services.AddSingleton<DesktopDoubleClickHook>();
        services.AddSingleton<IDesktopIconPositionProvider, ShellDesktopPositionService>();
        services.AddSingleton<NativeDesktopIconController>();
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
        services.AddSingleton<IRuleMatcher, FallbackRuleMatcher>();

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

    private void EmergencyCleanupOnCrash()
    {
        if (Interlocked.Exchange(ref _crashCleanupRan, 1) != 0)
            return;

        var cleanupSucceeded = false;
        try
        {
            _fenceManager?.RestoreNativeDesktopIfHiddenByUs(waitForPositionRestore: true);
            _fenceManager?.SaveImmediate();
            _fileLoggerProvider?.Flush();
            cleanupSucceeded = true;
        }
        catch
        {
            // Leave cleanupSucceeded = false so the watchdog runs standalone recovery
        }
        finally
        {
            if (cleanupSucceeded)
                _watchdogHost?.SignalGracefulExit();
        }
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        if (_logger is not null)
            LogMessages.LogSessionEnding(_logger, e.Reason);

        void RunCleanup()
        {
            if (Interlocked.Exchange(ref _sessionCleanupRan, 1) != 0)
                return;

            _fenceManager?.RestoreNativeDesktopIfHiddenByUs(waitForPositionRestore: true);
            _fenceManager?.SaveImmediate();
            _fileLoggerProvider?.Flush();
            _watchdogHost?.SignalGracefulExit();
        }

        try
        {
            if (Dispatcher.CheckAccess())
                RunCleanup();
            else
                Dispatcher.Invoke(RunCleanup, System.Windows.Threading.DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(4));
        }
        catch
        {
            RunCleanup();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        if (_logger is not null)
            LogMessages.LogShuttingDown(_logger);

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
        _watchdogHost?.SignalGracefulExit();
        _watchdogHost?.Dispose();
        _auxiliaryLoggerProvider?.Flush();
        _auxiliaryLoggerProvider?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
