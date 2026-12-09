using FishZeta.Views;
using Xunit;

namespace FishZeta.Tests;

public sealed class SmoothScrollTests
{
    [Theory]
    [InlineData(-120, 3, 72.0)]
    [InlineData(120, 3, -72.0)]
    [InlineData(-60, 3, 36.0)]
    [InlineData(-120, 1, 48.0)]
    [InlineData(-120, 0, 72.0)]
    public void ComputeWheelDeltaOffset_ScalesProportionalToDeltaAndLines(
        int wheelDelta,
        int wheelScrollLines,
        double expectedOffset)
    {
        var result = SmoothScroll.ComputeWheelDeltaOffset(wheelDelta, wheelScrollLines);
        Assert.Equal(expectedOffset, result, precision: 4);
    }

    [Fact]
    public void ShouldConsumeWheel_BubblesAtBoundariesAndZeroScrollableHeight()
    {
        Assert.False(SmoothScroll.ShouldConsumeWheel(0, 0, false, 0, 72));
        Assert.False(SmoothScroll.ShouldConsumeWheel(0, 300, false, 0, -72));
        Assert.False(SmoothScroll.ShouldConsumeWheel(300, 300, false, 300, 72));

        Assert.True(SmoothScroll.ShouldConsumeWheel(0, 300, false, 0, 72));
        Assert.True(SmoothScroll.ShouldConsumeWheel(300, 300, false, 300, -72));
        Assert.True(SmoothScroll.ShouldConsumeWheel(120, 300, false, 120, 72));
    }

    [Fact]
    public void ShouldConsumeWheel_RespectsActiveAnimationTarget()
    {
        // Currently at top, but animating downward -> scrolling back up should be consumed to pull target back
        Assert.True(SmoothScroll.ShouldConsumeWheel(0, 300, isAnimating: true, targetOffset: 72, deltaOffset: -72));
        // Currently animating to top -> scrolling further up should bubble
        Assert.False(SmoothScroll.ShouldConsumeWheel(40, 300, isAnimating: true, targetOffset: 0, deltaOffset: -72));
    }

    [Fact]
    public void StepExponentialDecay_ConvergesMonotonicallyWithoutOvershoot()
    {
        double current = 0.0;
        const double target = 144.0;

        for (var i = 0; i < 60; i++)
        {
            var next = SmoothScroll.StepExponentialDecay(current, target, dtSeconds: 1.0 / 60.0);
            Assert.True(next >= current, $"Expected monotonic progress: {next} < {current}");
            Assert.True(next <= target, $"Expected no overshoot: {next} > {target}");
            current = next;
        }

        Assert.Equal(target, current);
    }

    [Fact]
    public void StepExponentialDecay_SnapsWithinThreshold()
    {
        var snapped = SmoothScroll.StepExponentialDecay(99.8, 100.0, dtSeconds: 1.0 / 60.0);
        Assert.Equal(100.0, snapped);
    }

    [Fact]
    public void StepSpring_ConvergesMonotonicallyWithoutOvershootAndSnaps()
    {
        double current = 0.0;
        double velocity = 0.0;
        const double target = 144.0;
        var settled = false;

        for (var i = 0; i < 90; i++)
        {
            var prev = current;
            settled = SmoothScroll.StepSpring(ref current, ref velocity, target, dtSeconds: 1.0 / 60.0);
            Assert.True(current >= prev - 1e-6, $"Expected monotonic progress: {current} < {prev}");
            Assert.True(current <= target + 1e-6, $"Expected no overshoot: {current} > {target}");
            if (settled)
                break;
        }

        Assert.True(settled);
        Assert.Equal(target, current);
        Assert.Equal(0.0, velocity);
    }

    [Fact]
    public void IsExternalScrollOffset_AllowsDelayedLayoutWithinOwnedEnvelopeAndDetectsExternalJump()
    {
        // Layout catching up to an intermediate offset we applied (e.g. 35 while envelope is [0, 55]) is NOT external
        Assert.False(SmoothScroll.IsExternalScrollOffset(observedOffset: 35.0, minOwnedOffset: 0.0, maxOwnedOffset: 55.0));
        Assert.False(SmoothScroll.IsExternalScrollOffset(observedOffset: 56.0, minOwnedOffset: 0.0, maxOwnedOffset: 55.0));
        // Scrollbar thumb drag outside owned envelope + tolerance IS external
        Assert.True(SmoothScroll.IsExternalScrollOffset(observedOffset: 120.0, minOwnedOffset: 35.0, maxOwnedOffset: 55.0));
        Assert.True(SmoothScroll.IsExternalScrollOffset(observedOffset: 10.0, minOwnedOffset: 35.0, maxOwnedOffset: 55.0));
    }
}
