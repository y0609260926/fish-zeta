using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using FishZeta.Interop;
using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

public sealed class WatchdogHost : IDisposable
{
    private readonly EventWaitHandle _gracefulEvent;
    private readonly Process _watchdogProcess;
    private int _signaled;
    private int _disposed;

    private WatchdogHost(EventWaitHandle gracefulEvent, Process watchdogProcess)
    {
        _gracefulEvent = gracefulEvent;
        _watchdogProcess = watchdogProcess;
    }

    public static WatchdogHost? TryStart(ILogger logger)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return null;

        var eventName = $"Local\\FishZeta_GracefulExit_{Environment.ProcessId}_{Guid.NewGuid():N}";
        EventWaitHandle? gracefulEvent = null;
        Process? process = null;

        try
        {
            gracefulEvent = new EventWaitHandle(initialState: false, EventResetMode.ManualReset, eventName);
            process = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{CrashRecoveryService.WatchdogArg} {Environment.ProcessId} {eventName}",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (process is null)
            {
                gracefulEvent.Dispose();
                return null;
            }

            LogMessages.LogWatchdogStarted(logger, process.Id);
            return new WatchdogHost(gracefulEvent, process);
        }
        catch (Exception ex)
        {
            LogMessages.LogWatchdogStartFailed(logger, ex);
            gracefulEvent?.Dispose();
            process?.Dispose();
            return null;
        }
    }

    public void SignalGracefulExit()
    {
        if (Interlocked.Exchange(ref _signaled, 1) == 0 && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _gracefulEvent.Set();
            }
            catch
            {
                // Ignore if already disposed
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _gracefulEvent.Dispose(); } catch { }
        try { _watchdogProcess.Dispose(); } catch { }
    }
}

public static class CrashRecoveryService
{
    public const string WatchdogArg = "--watchdog";
    public const string RestoreArg = "--restore";

    public static bool TryParseWatchdogArgs(string[] args, out int parentPid, out string gracefulEventName)
    {
        parentPid = 0;
        gracefulEventName = string.Empty;

        if (args.Length < 3 || !args[0].Equals(WatchdogArg, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!int.TryParse(args[1], out parentPid) || parentPid <= 0)
            return false;

        if (string.IsNullOrWhiteSpace(args[2]))
            return false;

        gracefulEventName = args[2];
        return true;
    }

    public static bool RunStandaloneRestore(
        string? customConfigPath = null,
        ILogger? logger = null,
        IDesktopIconPositionProvider? positionProvider = null,
        string? customUserDesktopDir = null,
        string? customPublicDesktopDir = null,
        bool notifyShell = true,
        bool skipIfLiveInstanceRunning = false)
    {
        if (skipIfLiveInstanceRunning && IsLiveInstanceRunning())
        {
            if (logger is not null)
                LogMessages.LogStandaloneRestoreCompleted(logger, false);
            return false;
        }

        var configLogger = logger is not null ? new TypedLoggerAdapter<ConfigService>(logger) : null;
        var controllerLogger = logger is not null ? new TypedLoggerAdapter<NativeDesktopIconController>(logger) : null;
        var configService = new ConfigService(customConfigPath, configLogger);
        var config = configService.Load();

        var hasHiddenIcons = config.NativeHiddenAttributes.Count > 0;
        var shouldRestoreDesktopVisibility = notifyShell && config.TakeOverDesktopIcons;
        if (!hasHiddenIcons && !shouldRestoreDesktopVisibility)
        {
            if (logger is not null)
                LogMessages.LogStandaloneRestoreCompleted(logger, false);
            return false;
        }

        if (notifyShell && positionProvider is null)
        {
            for (var attempt = 0; attempt < 60; attempt++)
            {
                if (skipIfLiveInstanceRunning && IsLiveInstanceRunning())
                {
                    if (logger is not null)
                        LogMessages.LogStandaloneRestoreCompleted(logger, false);
                    return false;
                }

                if (DesktopHostHelper.FindDesktopDefView() != IntPtr.Zero
                    && DesktopHostHelper.FindDesktopListView() != IntPtr.Zero)
                {
                    break;
                }

                Thread.Sleep(250);
            }
        }

        if (skipIfLiveInstanceRunning && IsLiveInstanceRunning())
        {
            if (logger is not null)
                LogMessages.LogStandaloneRestoreCompleted(logger, false);
            return false;
        }

        using var controller = new NativeDesktopIconController(logger: controllerLogger, positionProvider: positionProvider);

        var restored = controller.RestoreAllHiddenIcons(
            config,
            customUserDesktopDir,
            customPublicDesktopDir,
            notifyShell,
            waitForPositionRestore: notifyShell);

        if (shouldRestoreDesktopVisibility)
        {
            DesktopHostHelper.SetDesktopIconsVisible(true);
        }

        if (restored)
        {
            configService.Save(config);
        }

        if (logger is not null)
            LogMessages.LogStandaloneRestoreCompleted(logger, restored);

        return restored;
    }

    private sealed class TypedLoggerAdapter<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => inner.Log(logLevel, eventId, state, exception, formatter);
    }

    public static void RunWatchdogLoop(
        int parentPid,
        string gracefulEventName,
        Dispatcher staDispatcher,
        Action onExit,
        ILogger logger,
        Func<bool>? isSessionEnding = null,
        Action<int, bool>? onAbnormalExit = null)
    {
        // Try to open the parent's existing graceful-exit event.
        // If it no longer exists, the parent already exited cleanly before the watchdog finished starting.
        if (!EventWaitHandle.TryOpenExisting(gracefulEventName, out var gracefulEvent))
        {
            LogMessages.LogWatchdogGracefulExitObserved(logger, parentPid);
            _ = staDispatcher.BeginInvoke(onExit);
            return;
        }

        var waiter = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch (ArgumentException)
            {
                // Parent process has already exited
            }
            catch (InvalidOperationException)
            {
                // Parent process has already exited
            }
            catch (Win32Exception)
            {
                // Access denied or parent already exited
            }

            bool isGraceful;
            try
            {
                isGraceful = gracefulEvent.WaitOne(0);
            }
            catch
            {
                isGraceful = false;
            }
            finally
            {
                gracefulEvent.Dispose();
            }

            if (isGraceful || isSessionEnding?.Invoke() == true)
            {
                LogMessages.LogWatchdogGracefulExitObserved(logger, parentPid);
                _ = staDispatcher.BeginInvoke(onExit);
                return;
            }

            // Guard against racing with a newly launched live FishZeta instance (e.g. UAC restart / update relaunch)
            if (IsLiveInstanceRunning())
            {
                LogMessages.LogWatchdogGracefulExitObserved(logger, parentPid);
                _ = staDispatcher.BeginInvoke(onExit);
                return;
            }

            LogMessages.LogWatchdogAbnormalExitDetected(logger, parentPid);
            _ = staDispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (isSessionEnding?.Invoke() != true && !IsLiveInstanceRunning())
                    {
                        var restored = RunStandaloneRestore(logger: logger);
                        onAbnormalExit?.Invoke(parentPid, restored);
                    }
                }
                finally
                {
                    onExit();
                }
            });
        })
        {
            IsBackground = true,
            Name = "FishZeta.WatchdogWait"
        };

        waiter.Start();
    }

    private static bool IsLiveInstanceRunning()
    {
        try
        {
            using var mutex = new Mutex(initiallyOwned: false, "FishZeta_SingleInstance_Mutex_v1", out var createdNew);
            if (!createdNew)
            {
                // Verify whether it is actually held by trying a zero-wait acquire
                try
                {
                    if (!mutex.WaitOne(0))
                        return true;
                    mutex.ReleaseMutex();
                }
                catch (AbandonedMutexException)
                {
                    // Previous holder crashed and abandoned the mutex -> recovery IS needed
                    try { mutex.ReleaseMutex(); } catch { }
                    return false;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
