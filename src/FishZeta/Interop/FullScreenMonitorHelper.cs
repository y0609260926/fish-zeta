using Windows.Win32;
using Windows.Win32.UI.Shell;

namespace FishZeta.Interop;

public static class FullScreenMonitorHelper
{
    public static bool IsFullScreenAppRunning()
    {
        try
        {
            if (PInvoke.SHQueryUserNotificationState(out var state).Failed)
                return false;

            return state is QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                or QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY
                or QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE;
        }
        catch
        {
            return false;
        }
    }
}
