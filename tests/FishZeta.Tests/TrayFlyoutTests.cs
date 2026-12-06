using FishZeta.Services;
using Xunit;

namespace FishZeta.Tests;

public sealed class TrayFlyoutTests
{
    [Fact]
    public void Calculate_BottomRightTaskbar_ClampsRightAndBottomEdges()
    {
        var workArea = new RectBox(0, 0, 1920, 1040);
        const double windowW = 348; // 328 card + 2 * 10 shadow
        const double windowH = 520; // 500 card + 2 * 10 shadow

        var pos = TrayFlyoutPlacement.Calculate(workArea, anchorXDip: 1890, anchorYDip: 1060, windowW, windowH);

        var cardLeft = pos.Left + 10;
        var cardTop = pos.Top + 10;
        var cardRight = cardLeft + 328;
        var cardBottom = cardTop + 500;

        Assert.Equal(1912, cardRight, 1);
        Assert.Equal(1032, cardBottom, 1);
    }

    [Fact]
    public void Calculate_ExpandingHeight_GrowsUpwardFromBottomEdge()
    {
        var workArea = new RectBox(0, 0, 1920, 1040);
        const double windowW = 348;

        var collapsed = TrayFlyoutPlacement.Calculate(workArea, 1750, 1060, windowW, 480);
        var expanded = TrayFlyoutPlacement.Calculate(workArea, 1750, 1060, windowW, 740);

        Assert.Equal(collapsed.Left, expanded.Left, 1);
        Assert.True(expanded.Top < collapsed.Top);
        Assert.Equal(collapsed.Top + 480, expanded.Top + 740, 1);
    }

    [Fact]
    public void Calculate_TopTaskbar_ClampsBelowTopEdge()
    {
        var workArea = new RectBox(0, 48, 1920, 1032);
        const double windowW = 348;
        const double windowH = 520;

        var pos = TrayFlyoutPlacement.Calculate(workArea, anchorXDip: 1700, anchorYDip: 24, windowW, windowH);

        var cardTop = pos.Top + 10;
        Assert.Equal(48 + 8, cardTop, 1);
    }

    [Fact]
    public void Calculate_ShortScreen_CapsMaxHeightAndClampsTop()
    {
        var workArea = new RectBox(0, 0, 1280, 500);
        const double windowW = 348;
        const double windowH = 700;

        var pos = TrayFlyoutPlacement.Calculate(workArea, anchorXDip: 1180, anchorYDip: 510, windowW, windowH);

        // maxCardH = 500 - 16 = 484, maxWindowH = 484 + 20 = 504
        Assert.Equal(504, pos.MaxHeight, 1);
        Assert.Equal(8, pos.Top + 10, 1);
    }

    [Fact]
    public void Calculate_SecondaryMonitorNegativeOrigin_KeepsCardInsideMonitor()
    {
        var workArea = new RectBox(-1920, 0, 1920, 1040);
        const double windowW = 348;
        const double windowH = 500;

        var pos = TrayFlyoutPlacement.Calculate(workArea, anchorXDip: -50, anchorYDip: 1050, windowW, windowH);

        var cardLeft = pos.Left + 10;
        var cardRight = cardLeft + 328;
        var cardBottom = pos.Top + 10 + 480;

        Assert.True(cardLeft >= -1920 + 8);
        Assert.Equal(-8, cardRight, 1);
        Assert.Equal(1032, cardBottom, 1);
    }

    [Fact]
    public void Calculate_NativeDwmZeroShadowMargin_AlignsWindowDirectlyToEdgeGap()
    {
        var workArea = new RectBox(0, 0, 1920, 1040);
        const double windowW = 328;
        const double windowH = 500;

        var pos = TrayFlyoutPlacement.Calculate(
            workArea,
            anchorXDip: 1890,
            anchorYDip: 1060,
            windowW,
            windowH,
            shadowMarginDip: 0,
            edgeGapDip: 8);

        Assert.Equal(1920 - 8 - windowW, pos.Left, 1);
        Assert.Equal(1040 - 8 - windowH, pos.Top, 1);
        Assert.Equal(1040 - 16, pos.MaxHeight, 1);
    }
}
