using System.Drawing;
using FishZeta.Models;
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

    public static MonitorTopologySnapshot GetDisplayTopologySnapshot()
    {
        var monitors = new List<MonitorDescriptor>();
        PInvoke.EnumDisplayMonitors(HDC.Null, (RECT*)null, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            if (PInvoke.GetMonitorInfo(hMonitor, ref info))
            {
                var mb = info.rcMonitor;
                var wb = info.rcWork;
                var (sx, sy) = GetDpiScaleForMonitor(hMonitor);
                monitors.Add(new MonitorDescriptor
                {
                    Left = mb.left,
                    Top = mb.top,
                    Width = mb.right - mb.left,
                    Height = mb.bottom - mb.top,
                    WorkLeft = wb.left,
                    WorkTop = wb.top,
                    WorkWidth = wb.right - wb.left,
                    WorkHeight = wb.bottom - wb.top,
                    DpiPercentX = (int)Math.Round(sx * 100),
                    DpiPercentY = (int)Math.Round(sy * 100),
                    IsPrimary = (info.dwFlags & 1u) != 0
                });
            }
            return true;
        }, default);

        monitors.Sort((a, b) =>
        {
            var cmp = a.Left.CompareTo(b.Left);
            if (cmp != 0) return cmp;
            cmp = a.Top.CompareTo(b.Top);
            if (cmp != 0) return cmp;
            cmp = a.Width.CompareTo(b.Width);
            if (cmp != 0) return cmp;
            return a.Height.CompareTo(b.Height);
        });

        var signatureEntries = monitors
            .Select(m => $"{m.Left},{m.Top},{m.Width}x{m.Height}@{m.DpiPercentX}x{m.DpiPercentY}")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
        return new MonitorTopologySnapshot
        {
            MonitorCount = monitors.Count,
            PrimaryWidth = primary?.Width ?? 0,
            PrimaryHeight = primary?.Height ?? 0,
            PrimaryDpiPercent = primary?.DpiPercentX ?? 100,
            Signature = signatureEntries.Count == 0 ? "default" : string.Join("|", signatureEntries),
            Monitors = monitors
        };
    }

    public static Dictionary<string, DesktopIconPos> TransformPositionsForTopology(
        IReadOnlyDictionary<string, DesktopIconPos> sourcePositions,
        MonitorTopologySnapshot? sourceTopology,
        MonitorTopologySnapshot? currentTopology)
    {
        var result = new Dictionary<string, DesktopIconPos>(sourcePositions.Count, StringComparer.OrdinalIgnoreCase);

        if (sourcePositions.Count == 0)
            return result;

        if (sourceTopology is null
            || currentTopology is null
            || sourceTopology.Monitors.Count == 0
            || currentTopology.Monitors.Count == 0
            || string.Equals(sourceTopology.Signature, currentTopology.Signature, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (key, pos) in sourcePositions)
                result[key] = new DesktopIconPos { X = pos.X, Y = pos.Y };
            return result;
        }

        var destPrimary = currentTopology.Monitors.FirstOrDefault(m => m.IsPrimary) ?? currentTopology.Monitors[0];

        foreach (var (key, pos) in sourcePositions)
        {
            var srcIdx = FindContainingOrNearestMonitorIndex(sourceTopology.Monitors, pos.X, pos.Y);
            var srcMon = sourceTopology.Monitors[srcIdx];
            var dstMon = srcMon.IsPrimary
                ? destPrimary
                : (srcIdx < currentTopology.Monitors.Count ? currentTopology.Monitors[srcIdx] : destPrimary);

            var srcWorkLeft = srcMon.WorkWidth > 0 ? srcMon.WorkLeft : srcMon.Left;
            var srcWorkTop = srcMon.WorkHeight > 0 ? srcMon.WorkTop : srcMon.Top;
            var srcWorkW = Math.Max(1, srcMon.WorkWidth > 0 ? srcMon.WorkWidth : srcMon.Width);
            var srcWorkH = Math.Max(1, srcMon.WorkHeight > 0 ? srcMon.WorkHeight : srcMon.Height);

            var dstWorkLeft = dstMon.WorkWidth > 0 ? dstMon.WorkLeft : dstMon.Left;
            var dstWorkTop = dstMon.WorkHeight > 0 ? dstMon.WorkTop : dstMon.Top;
            var dstWorkW = Math.Max(1, dstMon.WorkWidth > 0 ? dstMon.WorkWidth : dstMon.Width);
            var dstWorkH = Math.Max(1, dstMon.WorkHeight > 0 ? dstMon.WorkHeight : dstMon.Height);

            var u = Math.Clamp((pos.X - srcWorkLeft) / srcWorkW, 0.0, 1.0);
            var v = Math.Clamp((pos.Y - srcWorkTop) / srcWorkH, 0.0, 1.0);

            var maxX = dstWorkLeft + Math.Max(0, dstWorkW - 1);
            var maxY = dstWorkTop + Math.Max(0, dstWorkH - 1);

            var newX = Math.Clamp(Math.Round(dstWorkLeft + u * dstWorkW), dstWorkLeft, maxX);
            var newY = Math.Clamp(Math.Round(dstWorkTop + v * dstWorkH), dstWorkTop, maxY);

            result[key] = new DesktopIconPos { X = newX, Y = newY };
        }

        return result;
    }

    private static int FindContainingOrNearestMonitorIndex(IReadOnlyList<MonitorDescriptor> monitors, double x, double y)
    {
        for (var i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            if (x >= m.Left && x < m.Left + m.Width && y >= m.Top && y < m.Top + m.Height)
                return i;
        }

        var bestIdx = 0;
        var bestDistSq = double.MaxValue;
        for (var i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var cx = Math.Clamp(x, m.Left, m.Left + Math.Max(0, m.Width - 1));
            var cy = Math.Clamp(y, m.Top, m.Top + Math.Max(0, m.Height - 1));
            var dx = x - cx;
            var dy = y - cy;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestIdx = i;
            }
        }

        return bestIdx;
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

    /// <summary>
    /// Converts a physical screen-pixel rectangle (including negative secondary-monitor coordinates)
    /// into WPF virtual DIPs using primary-DPI origin mapping (matching WPF's virtual-screen Window.Left/Top
    /// space and <see cref="GetAllMonitorWorkAreasInDips"/>) and target-monitor DPI sizing.
    /// </summary>
    public static RectBox ConvertPhysicalRectToDips(int left, int top, int width, int height)
    {
        var (primaryScaleX, primaryScaleY) = GetPrimaryMonitorDpiScale();
        var centerPt = new Point(left + Math.Max(0, width) / 2, top + Math.Max(0, height) / 2);
        var (targetScaleX, targetScaleY) = GetDpiScaleForPoint(centerPt);

        var safePrimX = primaryScaleX > 0.1 ? primaryScaleX : 1.0;
        var safePrimY = primaryScaleY > 0.1 ? primaryScaleY : 1.0;
        var safeTgtX = targetScaleX > 0.1 ? targetScaleX : safePrimX;
        var safeTgtY = targetScaleY > 0.1 ? targetScaleY : safePrimY;

        return new RectBox(
            left / safePrimX,
            top / safePrimY,
            Math.Max(0, width) / safeTgtX,
            Math.Max(0, height) / safeTgtY);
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
