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
        var (primaryScaleX, primaryScaleY) = GetPrimaryMonitorDpiScale();
        var list = new List<RectBox>();
        PInvoke.EnumDisplayMonitors(HDC.Null, (RECT*)null, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            if (PInvoke.GetMonitorInfo(hMonitor, ref info))
            {
                // Convert virtual-screen physical rects using the unified primary DPI scale
                // so mixed-DPI monitors stay contiguous and non-overlapping in WPF virtual DIPs.
                list.Add(ToWorkAreaDips(info.rcWork, primaryScaleX, primaryScaleY));
            }
            return true;
        }, default);

        return list;
    }

    public static List<Rect> GetAllMonitorWorkAreasInPixels()
    {
        var list = new List<Rect>();
        PInvoke.EnumDisplayMonitors(HDC.Null, (RECT*)null, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            if (PInvoke.GetMonitorInfo(hMonitor, ref info))
            {
                var wa = info.rcWork;
                list.Add(new Rect(wa.left, wa.top, wa.right - wa.left, wa.bottom - wa.top));
            }
            return true;
        }, default);

        return list;
    }

    public static (double X, double Y) GetPrimaryMonitorDpiScale()
    {
        var hPrimary = PInvoke.MonitorFromPoint(new Point(0, 0), MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY);
        return GetDpiScaleForMonitor(hPrimary);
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

    public static (Rect PixelBounds, RectBox WorkAreaDips) GetMonitorBoundsAndWorkAreaInWindowDips(
        int screenX,
        int screenY,
        double windowScaleX,
        double windowScaleY)
    {
        var safeX = windowScaleX > 0.1 ? windowScaleX : 1.0;
        var safeY = windowScaleY > 0.1 ? windowScaleY : 1.0;
        if (TryGetMonitorInfoForPoint(screenX, screenY, out _, out var info))
        {
            var mb = info.rcMonitor;
            var pixelBounds = new Rect(mb.left, mb.top, mb.right - mb.left, mb.bottom - mb.top);
            return (pixelBounds, ToWorkAreaDips(info.rcWork, safeX, safeY));
        }

        var fallback = System.Windows.SystemParameters.WorkArea;
        return (
            new Rect(
                (int)Math.Round(fallback.Left * safeX),
                (int)Math.Round(fallback.Top * safeY),
                (int)Math.Round(fallback.Width * safeX),
                (int)Math.Round(fallback.Height * safeY)),
            new RectBox(fallback.Left, fallback.Top, fallback.Width, fallback.Height));
    }

    public static RectBox GetWorkAreaForScreenPointInDips(int screenX, int screenY)
    {
        if (TryGetMonitorInfoForPoint(screenX, screenY, out var hMonitor, out var info))
        {
            var (scaleX, scaleY) = GetDpiScaleForMonitor(hMonitor);
            return ToWorkAreaDips(info.rcWork, scaleX, scaleY);
        }

        var waFallback = System.Windows.SystemParameters.WorkArea;
        return new RectBox(waFallback.Left, waFallback.Top, waFallback.Width, waFallback.Height);
    }

    public static (double X, double Y) GetDpiScaleForPoint(Point pt)
    {
        var hMonitor = PInvoke.MonitorFromPoint(pt, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        return GetDpiScaleForMonitor(hMonitor);
    }

    private static bool TryGetMonitorInfoForPoint(int screenX, int screenY, out HMONITOR hMonitor, out MONITORINFO info)
    {
        hMonitor = PInvoke.MonitorFromPoint(new Point(screenX, screenY), MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        return hMonitor != HMONITOR.Null && PInvoke.GetMonitorInfo(hMonitor, ref info);
    }

    private static RectBox ToWorkAreaDips(RECT wa, double scaleX, double scaleY)
        => new(
            wa.left / scaleX,
            wa.top / scaleY,
            (wa.right - wa.left) / scaleX,
            (wa.bottom - wa.top) / scaleY);

    private static (double X, double Y) GetDpiScaleForMonitor(HMONITOR hMonitor)
    {
        if (hMonitor != HMONITOR.Null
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
