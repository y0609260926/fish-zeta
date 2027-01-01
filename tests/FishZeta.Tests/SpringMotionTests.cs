using FishZeta.Models;
using FishZeta.ViewModels;
using FishZeta.Views;
using Xunit;

namespace FishZeta.Tests;

public sealed class SpringMotionTests
{
    [Fact]
    public void SpringSolver_CriticallyDamped_ConvergesMonotonicallyWithoutOvershoot()
    {
        double value = 32.0;
        double velocity = 0.0;
        const double target = 280.0;
        var settled = false;

        for (var i = 0; i < 120; i++)
        {
            var prev = value;
            settled = SpringSolver.Step(ref value, ref velocity, target, dtSeconds: 1.0 / 60.0, stiffness: 300.0, dampingRatio: 1.0);
            Assert.True(value >= prev - 1e-6, $"Expected monotonic advance: {value} < {prev}");
            Assert.True(value <= target + 1e-6, $"Expected no overshoot: {value} > {target}");
            if (settled)
                break;
        }

        Assert.True(settled);
        Assert.Equal(target, value);
        Assert.Equal(0.0, velocity);
    }

    [Fact]
    public void SpringSolver_Underdamped_OvershootsSlightlyAndSettles()
    {
        double value = 0.0;
        double velocity = 0.0;
        const double target = 200.0;
        var maxSeen = 0.0;
        var settled = false;

        for (var i = 0; i < 180; i++)
        {
            settled = SpringSolver.Step(ref value, ref velocity, target, dtSeconds: 1.0 / 60.0, stiffness: 260.0, dampingRatio: 0.7);
            if (value > maxSeen)
                maxSeen = value;
            if (settled)
                break;
        }

        Assert.True(maxSeen > target, $"Expected underdamped overshoot above {target}, max was {maxSeen}");
        Assert.True(settled);
        Assert.Equal(target, value);
    }

    [Fact]
    public void SpringSolver_Overdamped_ConvergesWithoutOvershoot()
    {
        double value = 0.0;
        double velocity = 0.0;
        const double target = 150.0;
        var settled = false;

        for (var i = 0; i < 240; i++)
        {
            settled = SpringSolver.Step(ref value, ref velocity, target, dtSeconds: 1.0 / 60.0, stiffness: 260.0, dampingRatio: 1.4);
            Assert.True(value <= target + 1e-6);
            if (settled)
                break;
        }

        Assert.True(settled);
        Assert.Equal(target, value);
    }

    [Fact]
    public void SpringSolver_MidFlightReversal_PreservesMomentumAndReachesNewTarget()
    {
        double value = 32.0;
        double velocity = 0.0;

        // Drive partway toward 300 to build positive velocity
        for (var i = 0; i < 6; i++)
            SpringSolver.Step(ref value, ref velocity, target: 300.0, dtSeconds: 1.0 / 60.0, stiffness: 340.0, dampingRatio: 0.92);

        Assert.True(velocity > 50.0, $"Expected positive launch velocity, got {velocity}");

        // Reverse target back to 32 mid-flight
        var settled = false;
        for (var i = 0; i < 180; i++)
        {
            settled = SpringSolver.Step(ref value, ref velocity, target: 32.0, dtSeconds: 1.0 / 60.0, stiffness: 340.0, dampingRatio: 0.92);
            if (settled)
                break;
        }

        Assert.True(settled);
        Assert.Equal(32.0, value);
        Assert.Equal(0.0, velocity);
    }

    [Fact]
    public void MotionHoldCoordinator_NestedTokens_FiresSettledOnceAndIgnoresDoubleDispose()
    {
        MotionHoldCoordinator.ResetForTests();
        var settledCount = 0;
        void OnSettled() => settledCount++;

        MotionHoldCoordinator.MotionSettled += OnSettled;
        try
        {
            var hold1 = MotionHoldCoordinator.BeginHold();
            var hold2 = MotionHoldCoordinator.BeginHold();

            Assert.True(MotionHoldCoordinator.IsAnyMotionActive);
            Assert.Equal(2, MotionHoldCoordinator.ActiveHoldCount);

            hold1.Dispose();
            hold1.Dispose(); // Idempotent
            Assert.True(MotionHoldCoordinator.IsAnyMotionActive);
            Assert.Equal(1, MotionHoldCoordinator.ActiveHoldCount);
            Assert.Equal(0, settledCount);

            hold2.Dispose();
            hold2.Dispose();
            Assert.False(MotionHoldCoordinator.IsAnyMotionActive);
            Assert.Equal(0, MotionHoldCoordinator.ActiveHoldCount);
            Assert.Equal(1, settledCount);
        }
        finally
        {
            MotionHoldCoordinator.MotionSettled -= OnSettled;
            MotionHoldCoordinator.ResetForTests();
        }
    }

    [Fact]
    public void FenceViewModel_MotionHold_TracksNestedHoldsAndReleasesCleanly()
    {
        MotionHoldCoordinator.ResetForTests();
        var model = new FenceModel
        {
            Title = "HoldTest",
            Kind = FenceKind.Virtual,
            Items = [new FenceItemModel { Path = @"C:\nonexistent\sample.txt" }]
        };
        var vm = new FenceViewModel(model, isLocked: false);
        vm.ReloadItems();

        Assert.False(vm.IsMotionHeld);

        using (var h1 = vm.BeginMotionHold())
        {
            Assert.True(vm.IsMotionHeld);
            Assert.True(MotionHoldCoordinator.IsAnyMotionActive);

            using (var h2 = vm.BeginMotionHold())
            {
                Assert.True(vm.IsMotionHeld);
                vm.RequestBackgroundReload();
                // Still held until outer token disposes
                Assert.True(vm.IsMotionHeld);
            }

            Assert.True(vm.IsMotionHeld);
        }

        Assert.False(vm.IsMotionHeld);
        Assert.False(MotionHoldCoordinator.IsAnyMotionActive);
        vm.CancelPendingReload();
    }

    [Fact]
    public void FluentMotion_SharedEasingsAndTimings_FollowRestrainedNativeStandard()
    {
        Assert.True(FluentMotion.StandardEaseOut.IsFrozen);
        Assert.True(FluentMotion.StandardEaseIn.IsFrozen);
        Assert.True(FluentMotion.StandardEaseInOut.IsFrozen);
        Assert.InRange(FluentMotion.FastDurationMs, 80, 140);
        Assert.InRange(FluentMotion.StandardDurationMs, 110, 180);
        Assert.InRange(FluentMotion.SpatialDurationMs, 140, 220);

        Assert.True(Fish.Precursor.EngineRender.Views.WidgetMotion.StandardEaseOut.IsFrozen);
        Assert.Equal(FluentMotion.FastDurationMs, Fish.Precursor.EngineRender.Views.WidgetMotion.FastDurationMs);
        Assert.Equal(FluentMotion.StandardDurationMs, Fish.Precursor.EngineRender.Views.WidgetMotion.StandardDurationMs);
    }

    [Fact]
    public void FluentMotion_RotateWhen_BeforeLoad_SnapsImmediatelyWithoutAnimation()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var border = new System.Windows.Controls.Border();
                FluentMotion.SetRotateToAngle(border, 90.0);
                FluentMotion.SetRotateWhen(border, true);

                var rt = Assert.IsType<System.Windows.Media.RotateTransform>(border.RenderTransform);
                Assert.Equal(90.0, rt.Angle, precision: 3);

                FluentMotion.SetRotateWhen(border, false);
                Assert.Equal(0.0, rt.Angle, precision: 3);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(threadEx);
    }

    [Fact]
    public void SwitchStyles_DarkAndLightThemes_DefineAllFrozenSwitchTokens()
    {
        string[] requiredKeys =
        [
            "SwitchTrackOffBgBrush",
            "SwitchTrackOffHoverBgBrush",
            "SwitchTrackOffBorderBrush",
            "SwitchTrackOffHoverBorderBrush",
            "SwitchTrackInnerShadowBrush",
            "SwitchThumbOffBgBrush",
            "SwitchThumbOffHoverBgBrush",
            "SwitchThumbOnBgBrush",
            "SwitchThumbBorderBrush",
            "SwitchThumbHighlightBrush",
            "SwitchThumbGripOffBrush",
            "SwitchThumbGripOnBrush"
        ];

        RunOnStaThread(() =>
        {
            foreach (var themeUri in new[] { "/FishZeta;component/Themes/Dark.xaml", "/FishZeta;component/Themes/Light.xaml" })
            {
                var dict = Assert.IsType<System.Windows.ResourceDictionary>(
                    System.Windows.Application.LoadComponent(new Uri(themeUri, UriKind.Relative)));

                foreach (var key in requiredKeys)
                {
                    Assert.True(dict.Contains(key), $"Missing '{key}' in {themeUri}");
                    var brush = Assert.IsType<System.Windows.Media.SolidColorBrush>(dict[key]);
                    Assert.True(brush.IsFrozen, $"Expected frozen brush for '{key}' in {themeUri}");
                }
            }
        });
    }

    [Fact]
    public void SwitchStyles_MainAndWidgetTemplates_ApplyAndSyncKnobTravel()
    {
        RunOnStaThread(() =>
        {
            var mainControls = Assert.IsType<System.Windows.ResourceDictionary>(
                System.Windows.Application.LoadComponent(new Uri("/FishZeta;component/Themes/Controls.xaml", UriKind.Relative)));

            var pillStyle = Assert.IsType<System.Windows.Style>(mainControls["FluentPillSwitchStyle"]);
            var boundToggle = new BoundToggleButton { Style = pillStyle };
            Assert.True(boundToggle.ApplyTemplate());
            Assert.Equal(16.0, FluentMotion.GetToggleKnobTravel(boundToggle));
            AssertSwitchTemplatePartsAndSync(boundToggle, expectedTravel: 16.0, syncAction: tb => FluentMotion.SyncToggleKnob(tb, animate: false));

            var checkBoxStyle = Assert.IsType<System.Windows.Style>(mainControls["FluentCheckBoxSwitchStyle"]);
            var checkBox = new System.Windows.Controls.CheckBox { Style = checkBoxStyle };
            Assert.True(checkBox.ApplyTemplate());
            Assert.Equal(16.0, FluentMotion.GetToggleKnobTravel(checkBox));
            AssertSwitchTemplatePartsAndSync(checkBox, expectedTravel: 16.0, syncAction: tb => FluentMotion.SyncToggleKnob(tb, animate: false));

            var widgetResources = Assert.IsType<System.Windows.ResourceDictionary>(
                System.Windows.Application.LoadComponent(new Uri("/Fish.Precursor.EngineRender;component/Views/WidgetSharedResources.xaml", UriKind.Relative)));

            var widgetStyle = Assert.IsType<System.Windows.Style>(widgetResources["WidgetPillSwitchStyle"]);
            var widgetToggle = new System.Windows.Controls.Primitives.ToggleButton { Style = widgetStyle };
            Assert.True(widgetToggle.ApplyTemplate());
            Assert.Equal(14.0, Fish.Precursor.EngineRender.Views.WidgetMotion.GetToggleKnobTravel(widgetToggle));
            AssertSwitchTemplatePartsAndSync(widgetToggle, expectedTravel: 14.0, syncAction: tb => Fish.Precursor.EngineRender.Views.WidgetMotion.SyncToggleKnob(tb, animate: false));
        });
    }

    private static void AssertSwitchTemplatePartsAndSync(
        System.Windows.Controls.Primitives.ToggleButton tb,
        double expectedTravel,
        Action<System.Windows.Controls.Primitives.ToggleButton> syncAction)
    {
        var knobTranslate = Assert.IsType<System.Windows.Media.TranslateTransform>(tb.Template.FindName("PART_KnobTranslate", tb));
        Assert.NotNull(tb.Template.FindName("KnobStretchBox", tb));
        Assert.NotNull(tb.Template.FindName("Knob", tb));
        Assert.NotNull(tb.Template.FindName("KnobGrip", tb));

        tb.IsChecked = false;
        syncAction(tb);
        Assert.Equal(0.0, knobTranslate.X, precision: 3);

        tb.IsChecked = true;
        syncAction(tb);
        Assert.Equal(expectedTravel, knobTranslate.X, precision: 3);
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(threadEx);
    }
}
