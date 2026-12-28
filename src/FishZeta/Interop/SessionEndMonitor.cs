using System.Windows;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Interop;

/// <summary>
/// Hidden top-level <see cref="HwndSource"/> window that reliably receives
/// <c>WM_QUERYENDSESSION</c> and <c>WM_ENDSESSION</c> on the UI STA thread,
/// even when the WPF application has no visible or instantiated <see cref="Window"/>
/// (e.g. watchdog mode or zero-fence main app).
/// </summary>
internal sealed class SessionEndMonitor : IDisposable
{
    private const int WsPopup = unchecked((int)0x80000000);
    private const ulong EndSessionLogoffMask = 0x80000000UL;

    private readonly Action<ReasonSessionEnding>? _onQueryEndSession;
    private readonly Action<ReasonSessionEnding> _onSessionEnded;
    private readonly Action? _onSessionEndCancelled;
    private HwndSource? _hwndSource;
    private bool _disposed;

    public SessionEndMonitor(
        Action<ReasonSessionEnding> onSessionEnded,
        Action<ReasonSessionEnding>? onQueryEndSession = null,
        Action? onSessionEndCancelled = null)
    {
        _onSessionEnded = onSessionEnded ?? throw new ArgumentNullException(nameof(onSessionEnded));
        _onQueryEndSession = onQueryEndSession;
        _onSessionEndCancelled = onSessionEndCancelled;

        var parameters = new HwndSourceParameters("FishZeta.SessionEndMonitor")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            ParentWindow = IntPtr.Zero,
            WindowStyle = WsPopup,
            ExtendedWindowStyle = (int)(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE)
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public static bool IsSystemShuttingDown()
        => PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_SHUTTINGDOWN) != 0;

    internal static bool TryHandleWindowMessage(
        int msg,
        IntPtr wParam,
        IntPtr lParam,
        Action<ReasonSessionEnding> onSessionEnded,
        out IntPtr result,
        Action<ReasonSessionEnding>? onQueryEndSession = null,
        Action? onSessionEndCancelled = null)
    {
        if ((uint)msg == PInvoke.WM_QUERYENDSESSION)
        {
            // Perform fast, reversible release before returning TRUE so Windows cannot terminate us
            // between WM_QUERYENDSESSION and WM_ENDSESSION with icons still hidden.
            var reason = ParseReason(lParam);
            onQueryEndSession?.Invoke(reason);
            result = new IntPtr(1);
            return true;
        }

        if ((uint)msg == PInvoke.WM_ENDSESSION)
        {
            if (wParam != IntPtr.Zero)
                onSessionEnded(ParseReason(lParam));
            else
                onSessionEndCancelled?.Invoke();

            result = IntPtr.Zero;
            return true;
        }

        result = IntPtr.Zero;
        return false;
    }

    private static ReasonSessionEnding ParseReason(IntPtr lParam)
        => (unchecked((ulong)lParam.ToInt64()) & EndSessionLogoffMask) != 0
            ? ReasonSessionEnding.Logoff
            : ReasonSessionEnding.Shutdown;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        var taskbarMsg = DesktopHostHelper.TaskbarCreatedMessage;
        if (taskbarMsg != 0 && unchecked((uint)msg) == taskbarMsg)
        {
            DesktopHostHelper.NotifyExplorerRestartedDebounced();
            return IntPtr.Zero;
        }

        if (TryHandleWindowMessage(
            msg,
            wParam,
            lParam,
            _onSessionEnded,
            out var result,
            _onQueryEndSession,
            _onSessionEndCancelled))
        {
            handled = true;
            return result;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
