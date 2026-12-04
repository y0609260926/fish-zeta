namespace FishZeta.Services;

public readonly record struct FlyoutPosition(double Left, double Top, double MaxHeight);

public static class TrayFlyoutPlacement
{
    /// <summary>
    /// Computes screen DIP coordinates and maximum window height for the tray flyout window,
    /// keeping its visible card inside the monitor work area with consistent edge margins.
    /// </summary>
    public static FlyoutPosition Calculate(
        RectBox workAreaDips,
        double anchorXDip,
        double anchorYDip,
        double windowWidthDip,
        double windowHeightDip,
        double shadowMarginDip = 10,
        double edgeGapDip = 8)
    {
        var cardW = Math.Max(0, windowWidthDip - 2 * shadowMarginDip);
        var cardH = Math.Max(0, windowHeightDip - 2 * shadowMarginDip);

        var maxCardH = Math.Max(260, workAreaDips.Height - 2 * edgeGapDip);
        var maxWindowH = maxCardH + 2 * shadowMarginDip;
        var effectiveCardH = Math.Min(cardH, maxCardH);

        var minCardLeft = workAreaDips.X + edgeGapDip;
        var maxCardLeft = Math.Max(minCardLeft, workAreaDips.Right - edgeGapDip - cardW);
        var cardLeft = Math.Clamp(anchorXDip - cardW / 2.0, minCardLeft, maxCardLeft);

        double cardTop;
        if (anchorYDip >= workAreaDips.Bottom - 8)
        {
            cardTop = workAreaDips.Bottom - edgeGapDip - effectiveCardH;
        }
        else if (anchorYDip <= workAreaDips.Y + 8)
        {
            cardTop = workAreaDips.Y + edgeGapDip;
        }
        else if (anchorYDip >= workAreaDips.Y + workAreaDips.Height * 0.5)
        {
            cardTop = Math.Min(
                anchorYDip - edgeGapDip - effectiveCardH,
                workAreaDips.Bottom - edgeGapDip - effectiveCardH);
        }
        else
        {
            cardTop = anchorYDip;
        }

        var minCardTop = workAreaDips.Y + edgeGapDip;
        var maxCardTop = Math.Max(minCardTop, workAreaDips.Bottom - edgeGapDip - effectiveCardH);
        cardTop = Math.Clamp(cardTop, minCardTop, maxCardTop);

        return new FlyoutPosition(cardLeft - shadowMarginDip, cardTop - shadowMarginDip, maxWindowH);
    }
}
