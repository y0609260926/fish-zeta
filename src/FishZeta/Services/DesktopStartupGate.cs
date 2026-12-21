using FishZeta.Interop;
using FishZeta.Models;
using Microsoft.Win32;

namespace FishZeta.Services;

internal sealed record StartupGateResult(
    bool IsReady,
    bool TopologyMatched,
    bool CoordinatesTransformed,
    DesktopShellSnapshot LiveSnapshot,
    MonitorTopologySnapshot CurrentTopology,
    DesktopLayoutSnapshotPackage? SavedSnapshot,
    bool SavedSnapshotHashValid,
    int StabilizationRounds);

/// <summary>
/// Condition-driven startup gate that waits for Explorer desktop windows,
/// first stable icon enumeration (2 consecutive identical key sets), and
/// display/DPI topology match (or bounded settlement before explicit coordinate transform)
/// before any destructive desktop hide, overwrite, or restore occurs.
/// </summary>
internal sealed class DesktopStartupGate
{
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan DefaultTopologySettleWindow = TimeSpan.FromMilliseconds(2500);
    private const int RequiredConsecutiveStableCaptures = 2;
    private const int EmptyDesktopConfirmationCaptures = 3;

    private readonly Func<bool> _areDesktopWindowsReady;
    private readonly Func<DesktopShellSnapshot> _captureShellSnapshot;
    private readonly Func<MonitorTopologySnapshot> _getCurrentTopology;
    private readonly Func<bool>? _shouldAbort;
    private readonly TimeSpan _topologySettleWindow;
    private readonly bool _subscribeDisplayEvents;

    public DesktopStartupGate(
        Func<bool>? areDesktopWindowsReady = null,
        Func<DesktopShellSnapshot>? captureShellSnapshot = null,
        Func<MonitorTopologySnapshot>? getCurrentTopology = null,
        Func<bool>? shouldAbort = null,
        TimeSpan? topologySettleWindow = null,
        bool subscribeDisplayEvents = true)
    {
        _areDesktopWindowsReady = areDesktopWindowsReady
            ?? (() =>
            {
                var defView = DesktopHostHelper.FindDesktopDefView();
                return defView != IntPtr.Zero
                       && DesktopHostHelper.FindDesktopListViewFromDefView(defView) != IntPtr.Zero;
            });
        _captureShellSnapshot = captureShellSnapshot
            ?? (() => new DesktopShellSnapshot(
                IsAvailable: false,
                Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase),
                AutoArrange: false,
                SnapToGrid: false));
        _getCurrentTopology = getCurrentTopology ?? MonitorHelper.GetDisplayTopologySnapshot;
        _shouldAbort = shouldAbort;
        _topologySettleWindow = topologySettleWindow ?? DefaultTopologySettleWindow;
        _subscribeDisplayEvents = subscribeDisplayEvents;
    }

    public StartupGateResult WaitForReady(
        DesktopLayoutSnapshotPackage? savedSnapshot,
        bool savedSnapshotHashValid,
        CancellationToken cancellationToken,
        TimeSpan? maxWait = null,
        TimeSpan? checkInterval = null)
    {
        var effectiveMaxWait = maxWait ?? DefaultMaxWait;
        var effectiveInterval = checkInterval ?? DefaultCheckInterval;
        if (effectiveInterval <= TimeSpan.Zero)
            effectiveInterval = TimeSpan.FromMilliseconds(5);

        var startTick = Environment.TickCount64;
        var deadlineTick = startTick + (long)Math.Max(1, effectiveMaxWait.TotalMilliseconds);

        var expectedVisibleCount = ComputeExpectedVisibleIconCount(savedSnapshot);
        var savedTopologySig = savedSnapshot?.DisplayTopology?.Signature;
        var hasSavedTopology = !string.IsNullOrWhiteSpace(savedTopologySig)
                               && savedSnapshot?.DisplayTopology is { MonitorCount: > 0 };

        HashSet<string>? previousKeys = null;
        var consecutiveStable = 0;
        var rounds = 0;
        long? topologyMismatchStartTick = null;

        DesktopShellSnapshot lastSnapshot = new(
            IsAvailable: false,
            Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase),
            AutoArrange: false,
            SnapToGrid: false);
        var currentTopology = SafeGetTopology();

        using var wakeSignal = new ManualResetEventSlim(false);
        EventHandler? onDisplayChanged = null;
        if (_subscribeDisplayEvents)
        {
            onDisplayChanged = (_, _) => wakeSignal.Set();
            SystemEvents.DisplaySettingsChanged += onDisplayChanged;
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryEvaluateRound(
                    expectedVisibleCount,
                    hasSavedTopology,
                    savedTopologySig,
                    savedSnapshot,
                    savedSnapshotHashValid,
                    deadlineTick,
                    ref previousKeys,
                    ref consecutiveStable,
                    ref rounds,
                    ref topologyMismatchStartTick,
                    ref lastSnapshot,
                    ref currentTopology,
                    out var result))
                {
                    return result!;
                }

                wakeSignal.Wait(effectiveInterval, cancellationToken);
                wakeSignal.Reset();
            }
        }
        finally
        {
            if (onDisplayChanged is not null)
                SystemEvents.DisplaySettingsChanged -= onDisplayChanged;
        }
    }

    public async Task<StartupGateResult> WaitForReadyAsync(
        DesktopLayoutSnapshotPackage? savedSnapshot,
        bool savedSnapshotHashValid,
        CancellationToken cancellationToken,
        TimeSpan? maxWait = null,
        TimeSpan? checkInterval = null)
    {
        var effectiveMaxWait = maxWait ?? DefaultMaxWait;
        var effectiveInterval = checkInterval ?? DefaultCheckInterval;
        if (effectiveInterval <= TimeSpan.Zero)
            effectiveInterval = TimeSpan.FromMilliseconds(5);

        var startTick = Environment.TickCount64;
        var deadlineTick = startTick + (long)Math.Max(1, effectiveMaxWait.TotalMilliseconds);

        var expectedVisibleCount = ComputeExpectedVisibleIconCount(savedSnapshot);
        var savedTopologySig = savedSnapshot?.DisplayTopology?.Signature;
        var hasSavedTopology = !string.IsNullOrWhiteSpace(savedTopologySig)
                               && savedSnapshot?.DisplayTopology is { MonitorCount: > 0 };

        HashSet<string>? previousKeys = null;
        var consecutiveStable = 0;
        var rounds = 0;
        long? topologyMismatchStartTick = null;

        DesktopShellSnapshot lastSnapshot = new(
            IsAvailable: false,
            Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase),
            AutoArrange: false,
            SnapToGrid: false);
        var currentTopology = SafeGetTopology();

        var displaySignal = new AsyncSignal();
        EventHandler? onDisplayChanged = null;
        if (_subscribeDisplayEvents)
        {
            onDisplayChanged = (_, _) => displaySignal.Set();
            SystemEvents.DisplaySettingsChanged += onDisplayChanged;
        }

        try
        {
            using var timer = new PeriodicTimer(effectiveInterval);
            Task<bool>? pendingTickTask = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryEvaluateRound(
                    expectedVisibleCount,
                    hasSavedTopology,
                    savedTopologySig,
                    savedSnapshot,
                    savedSnapshotHashValid,
                    deadlineTick,
                    ref previousKeys,
                    ref consecutiveStable,
                    ref rounds,
                    ref topologyMismatchStartTick,
                    ref lastSnapshot,
                    ref currentTopology,
                    out var result))
                {
                    return result!;
                }

                pendingTickTask = await WaitNextTriggerOrDisplayChangeAsync(timer, pendingTickTask, displaySignal, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (onDisplayChanged is not null)
                SystemEvents.DisplaySettingsChanged -= onDisplayChanged;
        }
    }

    private bool TryEvaluateRound(
        int expectedVisibleCount,
        bool hasSavedTopology,
        string? savedTopologySig,
        DesktopLayoutSnapshotPackage? savedSnapshot,
        bool savedSnapshotHashValid,
        long deadlineTick,
        ref HashSet<string>? previousKeys,
        ref int consecutiveStable,
        ref int rounds,
        ref long? topologyMismatchStartTick,
        ref DesktopShellSnapshot lastSnapshot,
        ref MonitorTopologySnapshot currentTopology,
        out StartupGateResult? result)
    {
        result = null;
        if (_shouldAbort?.Invoke() == true)
        {
            result = BuildResult(
                isReady: false,
                hasSavedTopology,
                savedTopologySig,
                lastSnapshot,
                currentTopology,
                savedSnapshot,
                savedSnapshotHashValid,
                rounds,
                topologySettledAsMismatch: false);
            return true;
        }

        rounds++;
        currentTopology = SafeGetTopology();
        if (_areDesktopWindowsReady())
        {
            var captured = _captureShellSnapshot();
            if (captured.IsAvailable)
            {
                lastSnapshot = captured;
                var currentKeys = new HashSet<string>(captured.Positions.Keys, StringComparer.OrdinalIgnoreCase);

                if (previousKeys is not null && previousKeys.SetEquals(currentKeys))
                {
                    consecutiveStable++;
                }
                else
                {
                    previousKeys = currentKeys;
                    consecutiveStable = 1;
                }

                var requiredStable = expectedVisibleCount > 0 && currentKeys.Count == 0
                    ? EmptyDesktopConfirmationCaptures
                    : RequiredConsecutiveStableCaptures;

                if (consecutiveStable >= requiredStable)
                {
                    var topologyMatches = !hasSavedTopology
                                          || string.Equals(savedTopologySig, currentTopology.Signature, StringComparison.OrdinalIgnoreCase);

                    if (topologyMatches)
                    {
                        result = BuildResult(
                            isReady: true,
                            hasSavedTopology,
                            savedTopologySig,
                            lastSnapshot,
                            currentTopology,
                            savedSnapshot,
                            savedSnapshotHashValid,
                            rounds,
                            topologySettledAsMismatch: false);
                        return true;
                    }

                    var now = Environment.TickCount64;
                    topologyMismatchStartTick ??= now;
                    if (now - topologyMismatchStartTick.Value >= (long)_topologySettleWindow.TotalMilliseconds)
                    {
                        result = BuildResult(
                            isReady: true,
                            hasSavedTopology,
                            savedTopologySig,
                            lastSnapshot,
                            currentTopology,
                            savedSnapshot,
                            savedSnapshotHashValid,
                            rounds,
                            topologySettledAsMismatch: true);
                        return true;
                    }
                }
            }
            else
            {
                previousKeys = null;
                consecutiveStable = 0;
            }
        }
        else
        {
            previousKeys = null;
            consecutiveStable = 0;
        }

        if (Environment.TickCount64 >= deadlineTick)
        {
            result = BuildResult(
                isReady: lastSnapshot.IsAvailable,
                hasSavedTopology,
                savedTopologySig,
                lastSnapshot,
                currentTopology,
                savedSnapshot,
                savedSnapshotHashValid,
                rounds,
                topologySettledAsMismatch: hasSavedTopology
                                           && !string.Equals(savedTopologySig, currentTopology.Signature, StringComparison.OrdinalIgnoreCase));
            return true;
        }

        return false;
    }

    private MonitorTopologySnapshot SafeGetTopology()
    {
        var topology = _getCurrentTopology();
        return topology ?? new MonitorTopologySnapshot();
    }

    private static int ComputeExpectedVisibleIconCount(DesktopLayoutSnapshotPackage? savedSnapshot)
    {
        if (savedSnapshot?.Positions is not { Count: > 0 })
            return 0;

        if (savedSnapshot.PendingShutdownHiddenKeys is not { Count: > 0 })
            return savedSnapshot.Positions.Count;

        var hiddenSet = new HashSet<string>(savedSnapshot.PendingShutdownHiddenKeys, StringComparer.OrdinalIgnoreCase);
        var visible = 0;
        foreach (var key in savedSnapshot.Positions.Keys)
        {
            if (!hiddenSet.Contains(key))
                visible++;
        }
        return visible;
    }

    private static StartupGateResult BuildResult(
        bool isReady,
        bool hasSavedTopology,
        string? savedTopologySig,
        DesktopShellSnapshot lastSnapshot,
        MonitorTopologySnapshot currentTopology,
        DesktopLayoutSnapshotPackage? savedSnapshot,
        bool savedSnapshotHashValid,
        int rounds,
        bool topologySettledAsMismatch)
    {
        var topologyMatched = !hasSavedTopology
                              || string.Equals(savedTopologySig, currentTopology.Signature, StringComparison.OrdinalIgnoreCase);
        var transformRequired = isReady && !topologyMatched && topologySettledAsMismatch;
        return new StartupGateResult(
            IsReady: isReady,
            TopologyMatched: topologyMatched,
            CoordinatesTransformed: transformRequired,
            LiveSnapshot: lastSnapshot,
            CurrentTopology: currentTopology,
            SavedSnapshot: savedSnapshot,
            SavedSnapshotHashValid: savedSnapshotHashValid,
            StabilizationRounds: rounds);
    }

    private static async Task<Task<bool>?> WaitNextTriggerOrDisplayChangeAsync(
        PeriodicTimer timer,
        Task<bool>? pendingTickTask,
        AsyncSignal displaySignal,
        CancellationToken cancellationToken)
    {
        var tickTask = pendingTickTask ?? timer.WaitForNextTickAsync(cancellationToken).AsTask();
        var signalTask = displaySignal.WaitAsync(cancellationToken);
        var completed = await Task.WhenAny(signalTask, tickTask).ConfigureAwait(false);
        displaySignal.Reset();
        return ReferenceEquals(completed, tickTask) ? null : tickTask;
    }

    private sealed class AsyncSignal
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource _tcs = NewTcs();

        private static TaskCompletionSource NewTcs()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource tcs;
            lock (_lock)
            {
                tcs = _tcs;
            }
            return tcs.Task.WaitAsync(cancellationToken);
        }

        public void Set()
        {
            TaskCompletionSource tcs;
            lock (_lock)
            {
                tcs = _tcs;
            }
            tcs.TrySetResult();
        }

        public void Reset()
        {
            lock (_lock)
            {
                if (_tcs.Task.IsCompleted)
                    _tcs = NewTcs();
            }
        }
    }
}
