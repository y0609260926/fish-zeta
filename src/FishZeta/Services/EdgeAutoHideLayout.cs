using FishZeta.Models;

namespace FishZeta.Services;

/// <summary>
/// Pure geometry calculations for Edge Auto-Hide / Peek docked fences.
/// Computes strictly in-work-area collapsed edge strips and expanded drawer bounds
/// so multi-monitor setups never bleed onto adjacent monitors.
/// </summary>
public static class EdgeAutoHideLayout
{
    public const double StripThickness = 8.0;

    public static RectBox ComputeCollapsedStripRect(RectBox expandedRect, RectBox workArea, EdgeDockSide side)
    {
        var clampedHeight = Math.Clamp(expandedRect.Height, 64.0, Math.Max(64.0, workArea.Height));
        var clampedWidth = Math.Clamp(expandedRect.Width, 120.0, Math.Max(120.0, workArea.Width));

        return side switch
        {
            EdgeDockSide.Left => new RectBox(
                workArea.X,
                Math.Clamp(expandedRect.Y, workArea.Y, Math.Max(workArea.Y, workArea.Bottom - clampedHeight)),
                StripThickness,
                clampedHeight),
            EdgeDockSide.Right => new RectBox(
                Math.Max(workArea.X, workArea.Right - StripThickness),
                Math.Clamp(expandedRect.Y, workArea.Y, Math.Max(workArea.Y, workArea.Bottom - clampedHeight)),
                StripThickness,
                clampedHeight),
            EdgeDockSide.Top => new RectBox(
                Math.Clamp(expandedRect.X, workArea.X, Math.Max(workArea.X, workArea.Right - clampedWidth)),
                workArea.Y,
                clampedWidth,
                StripThickness),
            _ => expandedRect
        };
    }

    public static RectBox ComputeExpandedDrawerRect(RectBox expandedRect, RectBox workArea, EdgeDockSide side)
    {
        var width = Math.Clamp(expandedRect.Width, 180.0, Math.Max(180.0, workArea.Width));
        var height = Math.Clamp(expandedRect.Height, 120.0, Math.Max(120.0, workArea.Height));

        return side switch
        {
            EdgeDockSide.Left => new RectBox(
                workArea.X,
                Math.Clamp(expandedRect.Y, workArea.Y, Math.Max(workArea.Y, workArea.Bottom - height)),
                width,
                height),
            EdgeDockSide.Right => new RectBox(
                Math.Max(workArea.X, workArea.Right - width),
                Math.Clamp(expandedRect.Y, workArea.Y, Math.Max(workArea.Y, workArea.Bottom - height)),
                width,
                height),
            EdgeDockSide.Top => new RectBox(
                Math.Clamp(expandedRect.X, workArea.X, Math.Max(workArea.X, workArea.Right - width)),
                workArea.Y,
                width,
                height),
            _ => expandedRect
        };
    }
}
