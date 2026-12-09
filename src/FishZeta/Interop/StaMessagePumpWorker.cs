using System.Collections.Concurrent;

namespace FishZeta.Interop;

/// <summary>
/// Dedicated STA background worker that waits using <see cref="WaitHandle.WaitOne()"/>
/// so Windows/COM messages are pumped while idle, preventing cross-apartment COM deadlocks.
/// </summary>
internal sealed class StaMessagePumpWorker
{
    private readonly string _threadName;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private Thread? _workerThread;
    private int _started;

    public StaMessagePumpWorker(string threadName)
    {
        _threadName = threadName;
    }

    private void EnsureStarted()
    {
        if (Volatile.Read(ref _started) != 0)
            return;

        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            return;

        var thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = _threadName
        };
        thread.SetApartmentState(ApartmentState.STA);
        Volatile.Write(ref _workerThread, thread);
        thread.Start();
    }

    private void WorkerLoop()
    {
        while (true)
        {
            while (_queue.TryDequeue(out var work))
            {
                try
                {
                    work();
                }
                catch
                {
                    // Keep dedicated STA worker alive across transient COM failures
                }
            }

            // WaitOne() on an STA thread invokes CoWaitForMultipleHandles internally,
            // pumping incoming COM/Windows messages while waiting.
            _signal.WaitOne();
        }
    }

    private sealed class ResultBox<T>
    {
        public bool Completed;
        public T? Value;
    }

    public T? Run<T>(Func<T?> action, int timeoutMs = 2000)
    {
        // Only run inline when already on this worker thread (reentrancy).
        // UI-thread (STA) callers still route through the background STA worker so timeoutMs protects the UI thread.
        if (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref _workerThread)))
            return action();

        EnsureStarted();
        var box = new ResultBox<T>();
        _queue.Enqueue(() =>
        {
            T? value = default;
            try
            {
                value = action();
            }
            catch
            {
                value = default;
            }

            lock (box)
            {
                box.Value = value;
                box.Completed = true;
                Monitor.PulseAll(box);
            }
        });
        _signal.Set();

        lock (box)
        {
            if (!box.Completed)
                Monitor.Wait(box, timeoutMs);
            return box.Completed ? box.Value : default;
        }
    }

    public void Post(Action action)
    {
        EnsureStarted();
        _queue.Enqueue(action);
        _signal.Set();
    }
}
