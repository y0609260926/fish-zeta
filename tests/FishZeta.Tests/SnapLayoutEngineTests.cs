using FishZeta.Services;
using Xunit;

namespace FishZeta.Tests;

public sealed class SnapLayoutEngineTests
{
    private static readonly RectBox WorkArea = new(0, 0, 1920, 1040);

    [Fact]
    public void SnapMove_SnapsToGrid_WhenFarFromEdges()
    {
        var moving = new RectBox(103, 211, 300, 200);
        var result = SnapLayoutEngine.SnapMove(moving, [], WorkArea, gridSize: 12, edgeThreshold: 14);

        Assert.Equal(108, result.X);
        Assert.Equal(216, result.Y);
    }

    [Fact]
    public void SnapMove_MagneticallySnapsToSiblingRightEdgeWithGap()
    {
        var sibling = new RectBox(48, 48, 300, 240);
        // sibling.Right + DefaultGap (12) = 360; moving at 366 is within threshold 14
        var moving = new RectBox(366, 52, 300, 240);

        var result = SnapLayoutEngine.SnapMove(moving, [sibling], WorkArea, gridSize: 12, edgeThreshold: 14);

        Assert.Equal(360, result.X);
        Assert.Equal(48, result.Y);
    }

    [Fact]
    public void SnapMove_ClampsWithinWorkArea()
    {
        var moving = new RectBox(-50, -30, 300, 200);
        var result = SnapLayoutEngine.SnapMove(moving, [], WorkArea, gridSize: 12, edgeThreshold: 14);

        Assert.Equal(0, result.X);
        Assert.Equal(0, result.Y);
    }

    [Fact]
    public void SnapResize_EnforcesMinBoundsAndGrid()
    {
        var resized = new RectBox(100, 100, 120, 80);
        var result = SnapLayoutEngine.SnapResize(resized, minWidth: 180, minHeight: 110, WorkArea, gridSize: 12);

        Assert.Equal(180, result.Width);
        Assert.Equal(110, result.Height);

        var larger = new RectBox(100, 100, 305, 250);
        var snapped = SnapLayoutEngine.SnapResize(larger, minWidth: 180, minHeight: 110, WorkArea, gridSize: 12);

        Assert.Equal(300, snapped.Width);
        Assert.Equal(252, snapped.Height);
    }

    [Fact]
    public void SnapResizeLeft_SnapsToGridAndClampsToWorkAreaWithoutMovingRightEdge()
    {
        var original = new RectBox(240, 100, 300, 240); // Right = 540
        var dragged = SnapLayoutEngine.SnapResizeLeft(original, horizontalChange: -500, minWidth: 180, WorkArea, gridSize: 12);

        Assert.Equal(0, dragged.X);
        Assert.Equal(540, dragged.Right);

        var shrunkTooFar = SnapLayoutEngine.SnapResizeLeft(original, horizontalChange: 200, minWidth: 180, WorkArea, gridSize: 12);
        Assert.Equal(180, shrunkTooFar.Width);
        Assert.Equal(540, shrunkTooFar.Right);
    }

    [Fact]
    public void ClampToVisibleBounds_PullsOffscreenFenceBackIntoNearestMonitor()
    {
        var monitors = new[]
        {
            new RectBox(0, 0, 1920, 1040)
        };

        var visible = new RectBox(200, 100, 320, 240);
        Assert.Equal(visible, SnapLayoutEngine.ClampToVisibleBounds(visible, monitors));

        // Disconnected secondary monitor at X=2500
        var offscreen = new RectBox(2500, 300, 320, 240);
        var pulled = SnapLayoutEngine.ClampToVisibleBounds(offscreen, monitors);
        Assert.Equal(1920 - 320, pulled.X);
        Assert.Equal(300, pulled.Y);
    }
}
