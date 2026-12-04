using System.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Interop;

public sealed unsafe class DesktopDoubleClickHook : IDisposable
{
    private readonly HOOKPROC _hookProc;
    private readonly object _lifecycleLock = new();
    private UnhookWindowsHookExSafeHandle? _hookHandle;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private bool _enabled = true;
    private bool _started;
    private uint _doubleClickTime = 500;
    private int _maxDx = 4;
    private int _maxDy = 4;
    private int _dragDx = 4;
    private int _dragDy = 4;
    private bool _hasLastClick;
    private uint _lastClickTime;
    private int _lastClickX;
    private int _lastClickY;
    private bool _hasPendingPress;
    private int _pressX;
    private int _pressY;
    private bool _disposed;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            lock (_lifecycleLock)
            {
                if (_enabled == value)
                    return;

                _enabled = value;
                if (!_started || _disposed)
                    return;

                if (value)
                {
                    InstallHookLocked();
                }
                else
                {
                    _hasLastClick = false;
                    _hasPendingPress = false;
                    UninstallHookLocked();
                }
            }
        }
    }

    public event Action? DesktopDoubleClicked;
    public Func<bool>? ShouldSuppress { get; set; }

    public DesktopDoubleClickHook()
    {
        _hookProc = HookCallback;
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _started = true;
            if (_enabled)
                InstallHookLocked();
        }
    }

    private void InstallHookLocked()
    {
        if (_hookThread is not null || _disposed)
            return;

        _doubleClickTime = PInvoke.GetDoubleClickTime();
        _maxDx = Math.Max(4, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXDOUBLECLK));
        _maxDy = Math.Max(4, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYDOUBLECLK));
        _dragDx = Math.Max(4, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXDRAG));
        _dragDy = Math.Max(4, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYDRAG));

        using var ready = new ManualResetEventSlim(false);
        var thread = new Thread(() => RunHookMessageLoop(ready))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "FishZeta.MouseHookThread"
        };
        _hookThread = thread;
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void RunHookMessageLoop(ManualResetEventSlim ready)
    {
        try
        {
            _hookThreadId = PInvoke.GetCurrentThreadId();
            using var process = Process.GetCurrentProcess();
            using var module = process.MainModule;
            using var modHandle = PInvoke.GetModuleHandle(module?.ModuleName);
            _hookHandle = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_MOUSE_LL, _hookProc, modHandle, 0);
        }
        finally
        {
            ready.Set();
        }

        if (_hookHandle is null || _hookHandle.IsInvalid)
        {
            _hookHandle?.Dispose();
            _hookHandle = null;
            _hookThreadId = 0;
            return;
        }

        try
        {
            while (PInvoke.GetMessage(out var msg, HWND.Null, 0, 0).Value > 0)
            {
                PInvoke.TranslateMessage(&msg);
                PInvoke.DispatchMessage(&msg);
            }
        }
        finally
        {
            _hookHandle?.Dispose();
            _hookHandle = null;
            _hookThreadId = 0;
        }
    }

    private void UninstallHookLocked()
    {
        var thread = _hookThread;
        var threadId = _hookThreadId;
        _hookThread = null;

        if (thread is null)
            return;

        if (threadId != 0)
            PInvoke.PostThreadMessage(threadId, PInvoke.WM_QUIT, default, default);

        if (!ReferenceEquals(Thread.CurrentThread, thread))
            thread.Join(500);
    }

    private LRESULT HookCallback(int nCode, WPARAM wParam, LPARAM lParam)
    {
        if (nCode >= 0 && _enabled && lParam.Value != 0)
        {
            var msg = (uint)wParam.Value;
            var info = (MSLLHOOKSTRUCT*)lParam.Value;
            var x = info->pt.X;
            var y = info->pt.Y;

            if (msg == PInvoke.WM_RBUTTONDOWN)
            {
                _hasLastClick = false;
                _hasPendingPress = false;
            }
            else if (msg == PInvoke.WM_LBUTTONDOWN)
            {
                _hasPendingPress = true;
                _pressX = x;
                _pressY = y;

                var now = info->time;
                var deltaT = unchecked(now - _lastClickTime);
                var isDoubleClick = _hasLastClick
                                    && deltaT <= _doubleClickTime
                                    && Math.Abs(x - _lastClickX) <= _maxDx
                                    && Math.Abs(y - _lastClickY) <= _maxDy;

                if (isDoubleClick)
                {
                    _hasLastClick = false;
                    _hasPendingPress = false;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            if (ShouldSuppress?.Invoke() == true)
                                return;
                            if (DesktopHostHelper.IsPointOnDesktopSurface(x, y))
                                DesktopDoubleClicked?.Invoke();
                        }
                        catch
                        {
                            // Never allow background mouse hook work item to crash process
                        }
                    });
                }
                else
                {
                    _hasLastClick = true;
                    _lastClickTime = now;
                    _lastClickX = x;
                    _lastClickY = y;
                }
            }
            else if (msg == PInvoke.WM_LBUTTONUP)
            {
                if (_hasPendingPress && (Math.Abs(x - _pressX) > _dragDx || Math.Abs(y - _pressY) > _dragDy))
                    _hasLastClick = false;

                _hasPendingPress = false;
            }
        }

        return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _started = false;
            UninstallHookLocked();
        }
    }
}
