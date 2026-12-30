using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Fish.Precursor.EngineRender.Views;

/// <summary>
/// Shared, restrained Windows 11 motion helpers for Precursor desktop widgets.
/// Respects <see cref="SystemParameters.ClientAreaAnimation"/> and avoids initial-load replays.
/// </summary>
public static class WidgetMotion
{
    public const int FastDurationMs = 110;
    public const int StandardDurationMs = 140;

    public static CubicEase StandardEaseOut { get; } = CreateFrozenEase(EasingMode.EaseOut);

    private static CubicEase CreateFrozenEase(EasingMode mode)
    {
        var ease = new CubicEase { EasingMode = mode };
        ease.Freeze();
        return ease;
    }

    public static readonly DependencyProperty ToggleKnobTravelProperty =
        DependencyProperty.RegisterAttached(
            "ToggleKnobTravel",
            typeof(double),
            typeof(WidgetMotion),
            new PropertyMetadata(0.0, OnToggleKnobTravelChanged));

    public static double GetToggleKnobTravel(DependencyObject obj) => (double)obj.GetValue(ToggleKnobTravelProperty);
    public static void SetToggleKnobTravel(DependencyObject obj, double value) => obj.SetValue(ToggleKnobTravelProperty, value);

    private static void OnToggleKnobTravelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleButton tb)
            return;

        tb.Loaded -= Toggle_Loaded;
        tb.Checked -= Toggle_CheckedStateChanged;
        tb.Unchecked -= Toggle_CheckedStateChanged;

        if ((double)e.NewValue > 0.0)
        {
            tb.Loaded += Toggle_Loaded;
            tb.Checked += Toggle_CheckedStateChanged;
            tb.Unchecked += Toggle_CheckedStateChanged;
            if (tb.IsLoaded)
                SyncToggleKnob(tb, animate: false);
        }
    }

    private static void Toggle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
            SyncToggleKnob(tb, animate: false);
    }

    private static void Toggle_CheckedStateChanged(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
            SyncToggleKnob(tb, animate: tb.IsLoaded && tb.IsVisible);
    }

    internal static void SyncToggleKnob(ToggleButton tb, bool animate)
    {
        if (tb.Template?.FindName("PART_KnobTranslate", tb) is not TranslateTransform knob || knob.IsFrozen)
            return;

        var targetX = tb.IsChecked == true ? GetToggleKnobTravel(tb) : 0.0;
        if (!animate || !SystemParameters.ClientAreaAnimation)
        {
            knob.BeginAnimation(TranslateTransform.XProperty, null);
            knob.X = targetX;
            return;
        }

        var fromX = knob.X;
        knob.BeginAnimation(TranslateTransform.XProperty, null);
        knob.X = targetX;
        if (Math.Abs(fromX - targetX) <= 0.1)
            return;

        var slide = new DoubleAnimation(fromX, targetX, TimeSpan.FromMilliseconds(FastDurationMs))
        {
            EasingFunction = StandardEaseOut,
            FillBehavior = FillBehavior.Stop
        };
        knob.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    public static void FadeIn(FrameworkElement element, double fromOpacity = 0.0, int durationMs = FastDurationMs)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1.0;

        if (!SystemParameters.ClientAreaAnimation || fromOpacity >= 0.99)
            return;

        var anim = new DoubleAnimation(fromOpacity, 1.0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = StandardEaseOut,
            FillBehavior = FillBehavior.Stop
        };
        element.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    public static void AnimateOpacity(UIElement element, double toOpacity, int durationMs = FastDurationMs)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = toOpacity;
            return;
        }

        var fromOpacity = element.Opacity;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = toOpacity;
        if (Math.Abs(fromOpacity - toOpacity) <= 0.005)
            return;

        var anim = new DoubleAnimation(fromOpacity, toOpacity, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = StandardEaseOut,
            FillBehavior = FillBehavior.Stop
        };
        element.BeginAnimation(UIElement.OpacityProperty, anim);
    }
}
