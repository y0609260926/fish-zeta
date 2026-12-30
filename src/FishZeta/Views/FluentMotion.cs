using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FishZeta.Views;

/// <summary>
/// Unified, restrained Windows 11 motion primitives.
/// Zero overshoot (no BackEase), strictly respects <see cref="SystemParameters.ClientAreaAnimation"/>,
/// and never replays state transitions during initial window load.
/// </summary>
public static class FluentMotion
{
    public const int FastDurationMs = 110;
    public const int StandardDurationMs = 140;
    public const int SpatialDurationMs = 180;

    public static CubicEase StandardEaseOut { get; } = CreateFrozenEase(EasingMode.EaseOut);
    public static CubicEase StandardEaseIn { get; } = CreateFrozenEase(EasingMode.EaseIn);
    public static CubicEase StandardEaseInOut { get; } = CreateFrozenEase(EasingMode.EaseInOut);

    private static CubicEase CreateFrozenEase(EasingMode mode)
    {
        var ease = new CubicEase { EasingMode = mode };
        ease.Freeze();
        return ease;
    }

    public static readonly DependencyProperty AnimateOnVisibleProperty =
        DependencyProperty.RegisterAttached(
            "AnimateOnVisible",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnAnimateOnVisibleChanged));

    public static readonly DependencyProperty ToggleKnobTravelProperty =
        DependencyProperty.RegisterAttached(
            "ToggleKnobTravel",
            typeof(double),
            typeof(FluentMotion),
            new PropertyMetadata(0.0, OnToggleKnobTravelChanged));

    public static readonly DependencyProperty RotateWhenProperty =
        DependencyProperty.RegisterAttached(
            "RotateWhen",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnRotateWhenChanged));

    public static readonly DependencyProperty RotateToAngleProperty =
        DependencyProperty.RegisterAttached(
            "RotateToAngle",
            typeof(double),
            typeof(FluentMotion),
            new PropertyMetadata(180.0, OnRotateToAngleChanged));

    public static readonly DependencyProperty SpinWhenProperty =
        DependencyProperty.RegisterAttached(
            "SpinWhen",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnSpinWhenChanged));

    public static bool GetAnimateOnVisible(DependencyObject obj) => (bool)obj.GetValue(AnimateOnVisibleProperty);
    public static void SetAnimateOnVisible(DependencyObject obj, bool value) => obj.SetValue(AnimateOnVisibleProperty, value);

    public static double GetToggleKnobTravel(DependencyObject obj) => (double)obj.GetValue(ToggleKnobTravelProperty);
    public static void SetToggleKnobTravel(DependencyObject obj, double value) => obj.SetValue(ToggleKnobTravelProperty, value);

    public static bool GetRotateWhen(DependencyObject obj) => (bool)obj.GetValue(RotateWhenProperty);
    public static void SetRotateWhen(DependencyObject obj, bool value) => obj.SetValue(RotateWhenProperty, value);

    public static double GetRotateToAngle(DependencyObject obj) => (double)obj.GetValue(RotateToAngleProperty);
    public static void SetRotateToAngle(DependencyObject obj, double value) => obj.SetValue(RotateToAngleProperty, value);

    public static bool GetSpinWhen(DependencyObject obj) => (bool)obj.GetValue(SpinWhenProperty);
    public static void SetSpinWhen(DependencyObject obj, bool value) => obj.SetValue(SpinWhenProperty, value);

    private static void OnAnimateOnVisibleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
            return;

        if ((bool)e.NewValue)
            fe.IsVisibleChanged += Element_IsVisibleChanged;
        else
            fe.IsVisibleChanged -= Element_IsVisibleChanged;
    }

    private static void Element_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement fe)
            return;

        if (e.NewValue is not true)
        {
            fe.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }

        // Only fade in when toggled visible after initial layout load, never on window open.
        if (!fe.IsLoaded)
            return;

        FadeIn(fe, fromOpacity: 0.0, durationMs: FastDurationMs);
    }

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

    private static void OnRotateWhenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
            return;

        fe.Loaded -= Rotate_Loaded;
        fe.Loaded += Rotate_Loaded;
        SyncRotation(fe, animate: fe.IsLoaded && fe.IsVisible);
    }

    private static void OnRotateToAngleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement fe && fe.IsLoaded)
            SyncRotation(fe, animate: false);
    }

    private static void Rotate_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
            SyncRotation(fe, animate: false);
    }

    private static void SyncRotation(FrameworkElement fe, bool animate)
    {
        var rt = EnsureMutableRotateTransform(fe);
        var targetAngle = GetRotateWhen(fe) ? GetRotateToAngle(fe) : 0.0;

        if (!animate || !SystemParameters.ClientAreaAnimation)
        {
            rt.BeginAnimation(RotateTransform.AngleProperty, null);
            rt.Angle = targetAngle;
            return;
        }

        var fromAngle = rt.Angle;
        rt.BeginAnimation(RotateTransform.AngleProperty, null);
        rt.Angle = targetAngle;
        if (Math.Abs(fromAngle - targetAngle) <= 0.1)
            return;

        var anim = new DoubleAnimation(fromAngle, targetAngle, TimeSpan.FromMilliseconds(StandardDurationMs))
        {
            EasingFunction = StandardEaseOut,
            FillBehavior = FillBehavior.Stop
        };
        rt.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    private static void OnSpinWhenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
            return;

        fe.Loaded -= Spin_StateEvent;
        fe.Unloaded -= Spin_StopEvent;
        fe.IsVisibleChanged -= Spin_IsVisibleChanged;

        if ((bool)e.NewValue)
        {
            fe.Loaded += Spin_StateEvent;
            fe.Unloaded += Spin_StopEvent;
            fe.IsVisibleChanged += Spin_IsVisibleChanged;
        }

        SyncSpin(fe);
    }

    private static void Spin_StateEvent(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
            SyncSpin(fe);
    }

    private static void Spin_StopEvent(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
            StopSpin(fe);
    }

    private static void Spin_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement fe)
            SyncSpin(fe);
    }

    private static void SyncSpin(FrameworkElement fe)
    {
        if (!GetSpinWhen(fe) || !fe.IsLoaded || !fe.IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            StopSpin(fe);
            return;
        }

        var rt = EnsureMutableRotateTransform(fe);
        var spin = new DoubleAnimation(0.0, 360.0, TimeSpan.FromMilliseconds(1000))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        rt.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private static void StopSpin(FrameworkElement fe)
    {
        if (TryFindMutableRotateTransform(fe) is { } rt)
        {
            rt.BeginAnimation(RotateTransform.AngleProperty, null);
            rt.Angle = 0.0;
        }
    }

    public static void FadeIn(FrameworkElement fe, double fromOpacity = 0.0, int durationMs = FastDurationMs)
    {
        fe.BeginAnimation(UIElement.OpacityProperty, null);
        fe.Opacity = 1.0;

        if (!SystemParameters.ClientAreaAnimation || fromOpacity >= 0.99)
            return;

        var fade = new DoubleAnimation(fromOpacity, 1.0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = StandardEaseOut,
            FillBehavior = FillBehavior.Stop
        };
        fe.BeginAnimation(UIElement.OpacityProperty, fade);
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

    internal static TranslateTransform EnsureMutableTranslateTransform(FrameworkElement fe)
    {
        if (fe.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
            return existing;

        if (fe.RenderTransform is TransformGroup group && !group.IsFrozen)
        {
            var found = group.Children.OfType<TranslateTransform>().FirstOrDefault(t => !t.IsFrozen);
            if (found is null)
            {
                found = new TranslateTransform();
                group.Children.Add(found);
            }
            return found;
        }

        if (fe.RenderTransform is not null && !ReferenceEquals(fe.RenderTransform, Transform.Identity))
        {
            var tt = new TranslateTransform();
            var newGroup = new TransformGroup();
            newGroup.Children.Add(fe.RenderTransform);
            newGroup.Children.Add(tt);
            fe.RenderTransform = newGroup;
            return tt;
        }

        var created = new TranslateTransform();
        fe.RenderTransform = created;
        return created;
    }

    internal static RotateTransform EnsureMutableRotateTransform(FrameworkElement fe)
    {
        if (TryFindMutableRotateTransform(fe) is { } existing)
            return existing;

        if (fe.RenderTransformOrigin == default)
            fe.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);

        if (fe.RenderTransform is TransformGroup group && !group.IsFrozen)
        {
            var added = new RotateTransform();
            group.Children.Add(added);
            return added;
        }

        if (fe.RenderTransform is not null && !ReferenceEquals(fe.RenderTransform, Transform.Identity))
        {
            var rt = new RotateTransform();
            var newGroup = new TransformGroup();
            newGroup.Children.Add(fe.RenderTransform);
            newGroup.Children.Add(rt);
            fe.RenderTransform = newGroup;
            return rt;
        }

        var created = new RotateTransform();
        fe.RenderTransform = created;
        return created;
    }

    private static RotateTransform? TryFindMutableRotateTransform(FrameworkElement fe)
    {
        if (fe.RenderTransform is RotateTransform existing && !existing.IsFrozen)
            return existing;

        if (fe.RenderTransform is TransformGroup group && !group.IsFrozen)
            return group.Children.OfType<RotateTransform>().FirstOrDefault(t => !t.IsFrozen);

        return null;
    }
}
