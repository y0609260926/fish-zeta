using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using FishZeta.Interop;
using FishZeta.Models;
using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

public sealed class WatchdogHost : IDisposable
{
    private const int MaxAutoRestarts = 5;

    private readonly object _sync = new();
    private readonly EventWaitHandle _gracefulEvent;
    private readonly string _exePath;
    private readonly string _eventName;
    private readonly ILogger _logger;
    private Process? _watchdogProcess;
    private int _restartCount;
    private int _restartSuppressed;
    private int _signaled;
    private int _disposed;

    private WatchdogHost(EventWaitHandle gracefulEvent, Process watchdogProcess, string exePath, string eventName, ILogger logger)
    {
        _gracefulEvent = gracefulEvent;
        _watchdogProcess = watchdogProcess;
        _exePath = exePath;
        _eventName = eventName;
        _logger = logger;
        AttachExitMonitor(watchdogProcess);
    }

    public bool IsAlive
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _signaled) != 0)
                return false;

            lock (_sync)
            {
                if (_watchdogProcess is null)
                    return false;

                try
                {
                    return !_watchdogProcess.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }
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
            process = StartWatchdogProcess(exePath, eventName);

            if (process is null)
            {
                gracefulEvent.Dispose();
                return null;
            }

            LogMessages.LogWatchdogStarted(logger, process.Id);
            return new WatchdogHost(gracefulEvent, process, exePath, eventName, logger);
        }
        catch (Exception ex)
        {
            LogMessages.LogWatchdogStartFailed(logger, ex);
            gracefulEvent?.Dispose();
            process?.Dispose();
            return null;
        }
    }

    private static Process? StartWatchdogProcess(string exePath, string eventName)
    {
        return Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"{CrashRecoveryService.WatchdogArg} {Environment.ProcessId} {eventName}",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private void AttachExitMonitor(Process process)
    {
        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += OnWatchdogProcessExited;
        }
        catch
        {
            // Process may have already exited
        }
    }

    public void SetRestartSuppressed(bool suppressed)
    {
        Interlocked.Exchange(ref _restartSuppressed, suppressed ? 1 : 0);
        if (!suppressed
            && Volatile.Read(ref _signaled) == 0
            && Volatile.Read(ref _disposed) == 0
            && !IsAlive)
        {
            ScheduleWatchdogRestart(delayMs: 0);
        }
    }

    private void OnWatchdogProcessExited(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _signaled) != 0
            || Volatile.Read(ref _disposed) != 0
            || Volatile.Read(ref _restartSuppressed) != 0
            || SessionEndMonitor.IsSystemShuttingDown())
            return;

        var exitedProcess = sender as Process;
        var exitedPid = 0;
        try { exitedPid = exitedProcess?.Id ?? 0; } catch { }

        int attempt;
        lock (_sync)
        {
            if (Volatile.Read(ref _signaled) != 0
                || Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _restartSuppressed) != 0
                || SessionEndMonitor.IsSystemShuttingDown())
                return;

            if (!ReferenceEquals(_watchdogProcess, exitedProcess))
                return;

            if (_restartCount >= MaxAutoRestarts)
                return;

            _restartCount++;
            attempt = _restartCount;
        }

        LogMessages.LogWatchdogExitedPrematurely(_logger, exitedPid, attempt, MaxAutoRestarts);
        ScheduleWatchdogRestart(Math.Min(500 * attempt, 3000));
    }

    private void ScheduleWatchdogRestart(int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs).ConfigureAwait(false);
                if (Volatile.Read(ref _signaled) != 0
                    || Volatile.Read(ref _disposed) != 0
                    || Volatile.Read(ref _restartSuppressed) != 0
                    || SessionEndMonitor.IsSystemShuttingDown())
                    return;

                var restarted = StartWatchdogProcess(_exePath, _eventName);
                if (restarted is null)
                    return;

                Process? previous;
                lock (_sync)
                {
                    if (Volatile.Read(ref _signaled) != 0
                        || Volatile.Read(ref _disposed) != 0
                        || Volatile.Read(ref _restartSuppressed) != 0
                        || SessionEndMonitor.IsSystemShuttingDown())
                    {
                        try { restarted.Kill(); } catch { }
                        try { restarted.Dispose(); } catch { }
                        return;
                    }

                    previous = _watchdogProcess;
                    _watchdogProcess = restarted;
                }

                AttachExitMonitor(restarted);
                LogMessages.LogWatchdogStarted(_logger, restarted.Id);

                if (previous is not null)
                {
                    try { previous.Exited -= OnWatchdogProcessExited; } catch { }
                    try { previous.Dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                LogMessages.LogWatchdogStartFailed(_logger, ex);
            }
        });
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

        Process? proc;
        lock (_sync)
        {
            proc = _watchdogProcess;
            _watchdogProcess = null;
        }

        try { _gracefulEvent.Dispose(); } catch { }
        if (proc is not null)
        {
            try { proc.Exited -= OnWatchdogProcessExited; } catch { }
            try { proc.Dispose(); } catch { }
        }
    }
}

public static class CrashRecoveryService
{
    public const string WatchdogArg = "--watchdog";
    public const string RestoreArg = "--restore";
    public const string CrashWarningArg = "--crash-warning";

    public static bool TryParseCrashWarningArgs(string[] args, out int parentPid)
    {
        parentPid = 0;

        if (args.Length < 2 || !args[0].Equals(CrashWarningArg, StringComparison.OrdinalIgnoreCase))
            return false;

        return int.TryParse(args[1], out parentPid) && parentPid > 0;
    }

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
        bool skipIfLiveInstanceRunning = false,
        string? customSessionSnapshotPath = null,
        Func<MonitorTopologySnapshot>? getCurrentTopologyOverride = null)
    {
        if (skipIfLiveInstanceRunning && IsLiveInstanceRunning())
        {
            if (logger is not null)
                LogMessages.LogStandaloneRestoreCompleted(logger, false);
            return false;
        }

        var configLogger = logger is not null ? new TypedLoggerAdapter<ConfigService>(logger) : null;
        var controllerLogger = logger is not null ? new TypedLoggerAdapter<NativeDesktopIconController>(logger) : null;
        var snapshotLogger = logger is not null ? new TypedLoggerAdapter<DesktopLayoutSnapshotService>(logger) : null;
        var configService = new ConfigService(customConfigPath, configLogger);
        var config = configService.Load();

        var effectivePositionProvider = positionProvider ?? new ShellDesktopPositionService();
        var snapshotService = new DesktopLayoutSnapshotService(
            effectivePositionProvider,
            logger: snapshotLogger,
            customSessionSnapshotPath: customSessionSnapshotPath);
        var savedSnapshot = snapshotService.LoadSessionSnapshot(out var savedSnapshotHashValid);

        var hasHiddenIcons = config.NativeHiddenAttributes.Count > 0;
        var hasPendingSnapshotRestore = savedSnapshot?.PendingRestoreAfterShutdown == true;
        var shouldRestoreDesktopVisibility = notifyShell
            && (config.TakeOverDesktopIcons || !DesktopHostHelper.AreDesktopIconsVisible());
        if (!hasHiddenIcons && !hasPendingSnapshotRestore && !shouldRestoreDesktopVisibility)
        {
            if (logger is not null)
                LogMessages.LogStandaloneRestoreCompleted(logger, false);
            return false;
        }

        var currentTopology = getCurrentTopologyOverride?.Invoke() ?? MonitorHelper.GetDisplayTopologySnapshot();
        var coordinatesTransformed = false;
        DesktopShellSnapshot? startupShellSnapshot = null;

        if (notifyShell && positionProvider is null)
        {
            var gate = new DesktopStartupGate(
                captureShellSnapshot: () => effectivePositionProvider is IDesktopShellViewProvider shellProvider
                    ? shellProvider.CaptureDesktopSnapshot()
                    : new DesktopShellSnapshot(true, effectivePositionProvider.CapturePositions(), false, false),
                getCurrentTopology: getCurrentTopologyOverride ?? MonitorHelper.GetDisplayTopologySnapshot,
                shouldAbort: () => skipIfLiveInstanceRunning && IsLiveInstanceRunning());

            var gateResult = gate.WaitForReady(
                savedSnapshot,
                savedSnapshotHashValid,
                CancellationToken.None);

            if (!gateResult.IsReady && skipIfLiveInstanceRunning && IsLiveInstanceRunning())
            {
                if (logger is not null)
                    LogMessages.LogStandaloneRestoreCompleted(logger, false);
                return false;
            }

            currentTopology = gateResult.CurrentTopology;
            coordinatesTransformed = gateResult.CoordinatesTransformed;
            startupShellSnapshot = gateResult.LiveSnapshot;

            if (logger is not null)
            {
                var (mismatch, samples) = savedSnapshot?.Positions is { Count: > 0 } && savedSnapshotHashValid
                    ? DesktopLifecycleTelemetry.ComputeMismatchSummary(
                        savedSnapshot.Positions.Keys,
                        beforePositions: null,
                        afterPositions: gateResult.LiveSnapshot.Positions,
                        expectedPositions: coordinatesTransformed
                            ? MonitorHelper.TransformPositionsForTopology(savedSnapshot.Positions, savedSnapshot.DisplayTopology, currentTopology)
                            : savedSnapshot.Positions,
                        thresholdPx: DesktopLifecycleTelemetry.DefaultMismatchThresholdPx,
                        maxSamples: DesktopLifecycleTelemetry.DefaultMaxDiffSamples)
                    : (0, []);

                DesktopLifecycleTelemetry.LogEvent(
                    logger,
                    DesktopLifecycleTelemetry.CreateRecord(
                        phase: DesktopLifecyclePhase.StartupGate,
                        shutdownReason: savedSnapshot?.ShutdownReason ?? DesktopShutdownReason.StandaloneRestore,
                        snapshotVer: savedSnapshot?.SnapshotVersion ?? DesktopLayoutSnapshotService.CurrentSnapshotVersion,
                        snapshotHash: savedSnapshot?.ContentHash ?? "none",
                        displayTopology: currentTopology.ToLogString(),
                        autoArrange: gateResult.LiveSnapshot.AutoArrange,
                        iconCount: gateResult.LiveSnapshot.Positions.Count,
                        mismatchCount: mismatch,
                        sampleDiff: samples));
            }
        }
        else if (savedSnapshot?.DisplayTopology is { MonitorCount: > 0 }
                 && !string.Equals(savedSnapshot.DisplayTopology.Signature, currentTopology.Signature, StringComparison.OrdinalIgnoreCase))
        {
            coordinatesTransformed = true;
        }

        if (skipIfLiveInstanceRunning && IsLiveInstanceRunning())
        {
            if (logger is not null)
                LogMessages.LogStandaloneRestoreCompleted(logger, false);
            return false;
        }

        if (savedSnapshot?.Positions is { Count: > 0 } && savedSnapshotHashValid)
        {
            var effectivePositions = coordinatesTransformed
                ? MonitorHelper.TransformPositionsForTopology(savedSnapshot.Positions, savedSnapshot.DisplayTopology, currentTopology)
                : new Dictionary<string, DesktopIconPos>(savedSnapshot.Positions, StringComparer.OrdinalIgnoreCase);

            if (coordinatesTransformed)
            {
                config.NativeIconPositions = MonitorHelper.TransformPositionsForTopology(
                    config.NativeIconPositions,
                    savedSnapshot.DisplayTopology,
                    currentTopology);
            }

            foreach (var hiddenKey in config.NativeHiddenAttributes.Keys)
            {
                if (!config.NativeIconPositions.ContainsKey(hiddenKey)
                    && effectivePositions.TryGetValue(hiddenKey, out var savedPos))
                {
                    config.NativeIconPositions[hiddenKey] = new DesktopIconPos { X = savedPos.X, Y = savedPos.Y };
                }
            }
        }

        var shutdownReason = savedSnapshot?.ShutdownReason ?? DesktopShutdownReason.StandaloneRestore;
        using var controller = new NativeDesktopIconController(logger: controllerLogger, positionProvider: effectivePositionProvider);

        var restored = controller.RestoreAllHiddenIcons(
            config,
            customUserDesktopDir,
            customPublicDesktopDir,
            notifyShell,
            waitForPositionRestore: notifyShell,
            shutdownReason: shutdownReason,
            snapshotHash: savedSnapshot?.ContentHash,
            snapshotVersion: savedSnapshot?.SnapshotVersion ?? DesktopLayoutSnapshotService.CurrentSnapshotVersion,
            targetTopology: currentTopology);

        if (shouldRestoreDesktopVisibility)
        {
            DesktopHostHelper.SetDesktopIconsVisible(true);
        }

        if (restored)
        {
            configService.Save(config);
        }

        if (hasPendingSnapshotRestore && (restored || !hasHiddenIcons))
        {
            snapshotService.ClearPendingShutdownRestore(DesktopLifecyclePhase.RestoreApply, shutdownReason);
        }

        if (logger is not null)
            LogMessages.LogStandaloneRestoreCompleted(logger, restored);

        _ = startupShellSnapshot;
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
        // If it no longer exists, the parent already exited before the watchdog finished starting.
        // Check unclean-exit evidence before assuming a graceful exit (guards against startup crashes).
        if (!EventWaitHandle.TryOpenExisting(gracefulEventName, out var gracefulEvent))
        {
            if (isSessionEnding?.Invoke() != true
                && !IsLiveInstanceRunning()
                && CrashWarningService.HasUncleanExitEvidenceForParent(parentPid))
            {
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
                return;
            }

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

            if (isGraceful
                || isSessionEnding?.Invoke() == true
                || SessionEndMonitor.IsSystemShuttingDown()
                || !CrashWarningService.HasUncleanExitEvidenceForParent(parentPid))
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

    public static void RunCrashWarningWait(
        int parentPid,
        Dispatcher staDispatcher,
        Action onExit,
        ILogger logger,
        Action<int, bool> onShowWarning,
        Func<bool>? isSessionEnding = null)
    {
        var waiter = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit(10000);
            }
            catch
            {
                // Parent process has already exited
            }

            if (isSessionEnding?.Invoke() == true || IsLiveInstanceRunning())
            {
                _ = staDispatcher.BeginInvoke(onExit);
                return;
            }

            _ = staDispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (isSessionEnding?.Invoke() != true && !IsLiveInstanceRunning())
                    {
                        var restored = RunStandaloneRestore(logger: logger);
                        onShowWarning(parentPid, restored);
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
            Name = "FishZeta.CrashWarningWait"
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
