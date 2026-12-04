using System.Drawing;
using FishZeta.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;

namespace FishZeta.Interop;

public static unsafe class MonitorHelper
{
    public static List<RectBox> GetAllMonitorWorkAreasInDips()
    {
        var (primaryScaleX, primaryScaleY) = GetPrimaryDpiScale();
        var list = new List<RectBox>();
        PInvoke.EnumDisplayMonitors(HDC.Null, (RECT*)null, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            if (PInvoke.GetMonitorInfo(hMonitor, ref info))
            {
                var wa = info.rcWork;
                list.Add(new RectBox(
                    wa.left / primaryScaleX,
                    wa.top / primaryScaleY,
                    (wa.right - wa.left) / primaryScaleX,
                    (wa.bottom - wa.top) / primaryScaleY));
            }
            return true;
        }, default);

        return list;
    }

    public static string GetMonitorTopologySignature()
    {
        var entries = new List<string>();
        PInvoke.EnumDisplayMonitors(HDC.Null, (RECT*)null, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            if (PInvoke.GetMonitorInfo(hMonitor, ref info))
            {
                var mb = info.rcMonitor;
                var (sx, sy) = GetDpiScaleForMonitor(hMonitor);
                entries.Add($"{mb.left},{mb.top},{mb.right - mb.left}x{mb.bottom - mb.top}@{Math.Round(sx * 100)}x{Math.Round(sy * 100)}");
            }
            return true;
        }, default);

        entries.Sort(StringComparer.Ordinal);
        return entries.Count == 0 ? "default" : string.Join("|", entries);
    }

    public static (double X, double Y) GetPrimaryDpiScale()
    {
        var primary = PInvoke.MonitorFromPoint(new Point(0, 0), MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY);
        return GetDpiScaleForMonitor(primary);
    }

    public static (Rect PixelBounds, RectBox WorkAreaDips) GetMonitorBoundsAndWorkAreaInWindowDips(
        int screenX,
        int screenY,
        double windowScaleX,
        double windowScaleY)
    {
        var safeX = windowScaleX > 0.1 ? windowScaleX : 1.0;
        var safeY = windowScaleY > 0.1 ? windowScaleY : 1.0;
        var pt = new Point(screenX, screenY);
        var hMonitor = PInvoke.MonitorFromPoint(pt, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (hMonitor != HMONITOR.Null && PInvoke.GetMonitorInfo(hMonitor, ref info))
        {
            var mb = info.rcMonitor;
            var wa = info.rcWork;
            var pixelBounds = new Rect(mb.left, mb.top, mb.right - mb.left, mb.bottom - mb.top);
            var workAreaDips = new RectBox(
                wa.left / safeX,
                wa.top / safeY,
                (wa.right - wa.left) / safeX,
                (wa.bottom - wa.top) / safeY);
            return (pixelBounds, workAreaDips);
        }

        var fallback = System.Windows.SystemParameters.WorkArea;
        return (
            new Rect((int)fallback.Left, (int)fallback.Top, (int)fallback.Width, (int)fallback.Height),
            new RectBox(fallback.Left, fallback.Top, fallback.Width, fallback.Height));
    }

    public static RectBox GetWorkAreaForScreenPointInDips(int screenX, int screenY)
    {
        var pt = new Point(screenX, screenY);
        var hMonitor = PInvoke.MonitorFromPoint(pt, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (hMonitor != HMONITOR.Null && PInvoke.GetMonitorInfo(hMonitor, ref info))
        {
            var wa = info.rcWork;
            var (scaleX, scaleY) = GetDpiScaleForMonitor(hMonitor);
            return new RectBox(
                wa.left / scaleX,
                wa.top / scaleY,
                (wa.right - wa.left) / scaleX,
                (wa.bottom - wa.top) / scaleY);
        }

        var waFallback = System.Windows.SystemParameters.WorkArea;
        return new RectBox(waFallback.Left, waFallback.Top, waFallback.Width, waFallback.Height);
    }

    public static (Rect PixelBounds, RectBox WorkAreaDips) GetMonitorBoundsAndWorkAreaForPoint(int screenX, int screenY)
    {
        var pt = new Point(screenX, screenY);
        var hMonitor = PInvoke.MonitorFromPoint(pt, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (hMonitor != HMONITOR.Null && PInvoke.GetMonitorInfo(hMonitor, ref info))
        {
            var mb = info.rcMonitor;
            var wa = info.rcWork;
            var (scaleX, scaleY) = GetDpiScaleForMonitor(hMonitor);
            var pixelBounds = new Rect(mb.left, mb.top, mb.right - mb.left, mb.bottom - mb.top);
            var workAreaDips = new RectBox(
                wa.left / scaleX,
                wa.top / scaleY,
                (wa.right - wa.left) / scaleX,
                (wa.bottom - wa.top) / scaleY);
            return (pixelBounds, workAreaDips);
        }

        var fallback = System.Windows.SystemParameters.WorkArea;
        return (
            new Rect((int)fallback.Left, (int)fallback.Top, (int)fallback.Width, (int)fallback.Height),
            new RectBox(fallback.Left, fallback.Top, fallback.Width, fallback.Height));
    }

    public static (double X, double Y) GetDpiScaleForPoint(Point pt)
    {
        var hMonitor = PInvoke.MonitorFromPoint(pt, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        return GetDpiScaleForMonitor(hMonitor);
    }

    private static (double X, double Y) GetDpiScaleForMonitor(HMONITOR hMonitor)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(8, 1)
            && hMonitor != HMONITOR.Null
            && PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out var dpiX, out var dpiY).Succeeded
            && dpiX > 0
            && dpiY > 0)
        {
            return (dpiX / 96.0, dpiY / 96.0);
        }

        return (1.0, 1.0);
    }

    public readonly record struct Rect(int Left, int Top, int Width, int Height)
    {
        public int Right => Left + Width;
        public int Bottom => Top + Height;
    }
}
