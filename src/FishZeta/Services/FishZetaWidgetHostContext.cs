using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Fish.Precursor.EngineRender.Contracts;
using FishZeta.Interop;
using FishZeta.Models;
using Windows.Win32;

namespace FishZeta.Services;

internal sealed class FishZetaWidgetHostContext : IWidgetHostContext
{
    private readonly FenceManager _fenceManager;
    private readonly Func<string, IReadOnlyList<RectBox>> _getSiblingBounds;

    public FishZetaWidgetHostContext(
        FenceManager fenceManager,
        Func<string, IReadOnlyList<RectBox>> getSiblingBounds)
    {
        _fenceManager = fenceManager;
        _getSiblingBounds = getSiblingBounds;
    }

    public bool IsLightTheme => ThemeService.IsCurrentLightTheme;
    public bool IsChineseUi => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
    public int ActivePageIndex => _fenceManager.ActivePageIndex;
    public bool AreWidgetsVisible => _fenceManager.AreFencesVisible;
    public System.Windows.Media.Color? SystemAccentColor => ThemeService.CurrentAccentColor;

    public void AttachToDesktopLayer(Window window) => DesktopHostHelper.AttachToDesktopLayer(window);

    public void SendToDesktopLayer(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
            DesktopHostHelper.SendToFenceLayer(hwnd);
    }

    public void ApplyBackdrop(Window window, bool enableBlur)
        => ApplyBackdrop(window, enableBlur, WidgetCornerStyle.Round);

    public void ApplyBackdrop(Window window, bool enableBlur, WidgetCornerStyle cornerStyle)
    {
        DesktopHostHelper.RefreshWindowTheme(window, IsLightTheme);
        var fenceCorner = cornerStyle switch
        {
            WidgetCornerStyle.RoundSmall => FenceCornerStyle.RoundSmall,
            WidgetCornerStyle.Sharp => FenceCornerStyle.DoNotRound,
            _ => FenceCornerStyle.Round
        };
        DesktopHostHelper.ApplyBackdrop(window, enableBlur, fenceCorner);
    }

    public void ApplyDragBackdrop(Window window, bool enableBlur, bool isDragging)
        => DesktopHostHelper.ApplyDragBackdrop(window, enableBlur, isDragging);

    public bool TryGetPhysicalCursorPos(out double x, out double y)
    {
        if (PInvoke.GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }

    public WidgetRect SnapMove(string widgetId, WidgetRect moving)
    {
        var workArea = ResolveWorkAreaForRect(moving);
        var siblings = _getSiblingBounds(widgetId);
        var snapped = SnapLayoutEngine.SnapMove(
            new RectBox(moving.X, moving.Y, moving.Width, moving.Height),
            siblings,
            workArea,
            _fenceManager.Config.GridSnapSize,
            _fenceManager.Config.EdgeSnapDistance);
        return new WidgetRect(snapped.X, snapped.Y, snapped.Width, snapped.Height);
    }

    public WidgetRect SnapResize(string widgetId, WidgetRect resized, double minWidth, double minHeight)
    {
        var workArea = ResolveWorkAreaForRect(resized);
        var snapped = SnapLayoutEngine.SnapResize(
            new RectBox(resized.X, resized.Y, resized.Width, resized.Height),
            minWidth,
            minHeight,
            workArea,
            _fenceManager.Config.GridSnapSize);
        return new WidgetRect(snapped.X, snapped.Y, snapped.Width, snapped.Height);
    }

    public WidgetRect ClampToVisibleMonitors(WidgetRect box)
    {
        var workAreas = MonitorHelper.GetAllMonitorWorkAreasInDips();
        var clamped = SnapLayoutEngine.ClampToVisibleBounds(
            new RectBox(box.X, box.Y, box.Width, box.Height),
            workAreas);
        return new WidgetRect(clamped.X, clamped.Y, clamped.Width, clamped.Height);
    }

    public WidgetDisplayMetrics GetDisplayMetricsForRect(WidgetRect rect)
    {
        var workArea = ResolveWorkAreaForRect(rect);
        var (primaryScaleX, primaryScaleY) = MonitorHelper.GetPrimaryMonitorDpiScale();
        var safePrimX = primaryScaleX > 0.1 ? primaryScaleX : 1.0;
        var safePrimY = primaryScaleY > 0.1 ? primaryScaleY : 1.0;

        var centerPhysX = (int)Math.Round((rect.X + rect.Width * 0.5) * safePrimX);
        var centerPhysY = (int)Math.Round((rect.Y + rect.Height * 0.5) * safePrimY);
        var (dpiX, dpiY) = MonitorHelper.GetDpiScaleForPoint(new System.Drawing.Point(centerPhysX, centerPhysY));
        var targetWa = MonitorHelper.GetWorkAreaForScreenPointInDips(centerPhysX, centerPhysY);

        var waW = targetWa.Width > 0 ? targetWa.Width : workArea.Width;
        var waH = targetWa.Height > 0 ? targetWa.Height : workArea.Height;
        return new WidgetDisplayMetrics(
            DpiScaleX: dpiX > 0.1 ? dpiX : safePrimX,
            DpiScaleY: dpiY > 0.1 ? dpiY : safePrimY,
            WorkAreaWidthDips: waW > 0 ? waW : 1920.0,
            WorkAreaHeightDips: waH > 0 ? waH : 1040.0);
    }

    public bool IsFullScreenPaused()
        => _fenceManager.Config.PauseInFullScreen && FullScreenMonitorHelper.IsFullScreenAppRunning();

    public void NotifyConfigChanged() => _fenceManager.ScheduleSave();

    public void RequestRemoveWidget(string widgetId) => _fenceManager.RemoveWidget(widgetId);

    private static RectBox ResolveWorkAreaForRect(WidgetRect rect)
    {
        var workAreas = MonitorHelper.GetAllMonitorWorkAreasInDips();
        if (workAreas.Count == 0)
        {
            var wa = SystemParameters.WorkArea;
            return new RectBox(wa.Left, wa.Top, wa.Width, wa.Height);
        }

        var cx = rect.X + rect.Width / 2.0;
        var cy = rect.Y + rect.Height / 2.0;

        foreach (var wa in workAreas)
        {
            if (cx >= wa.X && cx <= wa.Right && cy >= wa.Y && cy <= wa.Bottom)
                return wa;
        }

        // Nearest work area fallback
        var best = workAreas[0];
        var bestDistSq = double.MaxValue;
        foreach (var wa in workAreas)
        {
            var clampedX = Math.Clamp(cx, wa.X, wa.Right);
            var clampedY = Math.Clamp(cy, wa.Y, wa.Bottom);
            var dx = cx - clampedX;
            var dy = cy - clampedY;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = wa;
            }
        }
        return best;
    }
}
