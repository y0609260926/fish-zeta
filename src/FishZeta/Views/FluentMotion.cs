using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FishZeta.Views;

/// <summary>
/// Lightweight WinUI 3-style entrance and state-change transitions (150-200ms CubicEase).
/// Respects <see cref="SystemParameters.ClientAreaAnimation"/>.
/// </summary>
public static class FluentMotion
{
    public static readonly DependencyProperty AnimateOnVisibleProperty =
        DependencyProperty.RegisterAttached(
            "AnimateOnVisible",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnAnimateOnVisibleChanged));

    public static readonly DependencyProperty SlideOffsetYProperty =
        DependencyProperty.RegisterAttached(
            "SlideOffsetY",
            typeof(double),
            typeof(FluentMotion),
            new PropertyMetadata(8.0));

    public static readonly DependencyProperty SlideOffsetXProperty =
        DependencyProperty.RegisterAttached(
            "SlideOffsetX",
            typeof(double),
            typeof(FluentMotion),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty AnimateOnTargetUpdatedProperty =
        DependencyProperty.RegisterAttached(
            "AnimateOnTargetUpdated",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnAnimateOnTargetUpdatedChanged));

    public static bool GetAnimateOnVisible(DependencyObject obj) => (bool)obj.GetValue(AnimateOnVisibleProperty);
    public static void SetAnimateOnVisible(DependencyObject obj, bool value) => obj.SetValue(AnimateOnVisibleProperty, value);

    public static double GetSlideOffsetY(DependencyObject obj) => (double)obj.GetValue(SlideOffsetYProperty);
    public static void SetSlideOffsetY(DependencyObject obj, double value) => obj.SetValue(SlideOffsetYProperty, value);

    public static double GetSlideOffsetX(DependencyObject obj) => (double)obj.GetValue(SlideOffsetXProperty);
    public static void SetSlideOffsetX(DependencyObject obj, double value) => obj.SetValue(SlideOffsetXProperty, value);

    public static bool GetAnimateOnTargetUpdated(DependencyObject obj) => (bool)obj.GetValue(AnimateOnTargetUpdatedProperty);
    public static void SetAnimateOnTargetUpdated(DependencyObject obj, bool value) => obj.SetValue(AnimateOnTargetUpdatedProperty, value);

    private static void OnAnimateOnVisibleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
            return;

        if ((bool)e.NewValue)
            fe.IsVisibleChanged += Element_IsVisibleChanged;
        else
            fe.IsVisibleChanged -= Element_IsVisibleChanged;
    }

    private static void OnAnimateOnTargetUpdatedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
            return;

        if ((bool)e.NewValue)
            fe.TargetUpdated += Element_TargetUpdated;
        else
            fe.TargetUpdated -= Element_TargetUpdated;
    }

    private static void Element_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement fe || e.NewValue is not true)
            return;

        RunEntrance(fe, fromOpacity: 0.0, offsetX: GetSlideOffsetX(fe), offsetY: GetSlideOffsetY(fe), durationMs: 200);
    }

    private static void Element_TargetUpdated(object? sender, DataTransferEventArgs e)
    {
        if (sender is not FrameworkElement fe || !fe.IsLoaded || !fe.IsVisible)
            return;

        RunEntrance(fe, fromOpacity: 0.25, offsetX: 0.0, offsetY: 3.0, durationMs: 160);
    }

    private static readonly CubicEase SharedEaseOut = CreateFrozenEase();
    private static readonly ConditionalWeakTable<FrameworkElement, PendingDeferredEntrance> PendingEntrances = new();

    private sealed class PendingDeferredEntrance
    {
        public EventHandler? Handler;
        public RoutedEventHandler? UnloadedHandler;
        public int Generation;

        public void Cancel(FrameworkElement fe)
        {
            if (Handler is not null)
            {
                CompositionTarget.Rendering -= Handler;
                Handler = null;
            }
            if (UnloadedHandler is not null)
            {
                fe.Unloaded -= UnloadedHandler;
                UnloadedHandler = null;
            }
        }
    }

    private static CubicEase CreateFrozenEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    /// <summary>
    /// Prepares the element in its initial entrance pose and defers starting the animation
    /// until after the first layout/backdrop frame has rendered, preventing first-frame work
    /// from swallowing the opening frames of the transition.
    /// </summary>
    public static void RunEntranceDeferred(FrameworkElement fe, double fromOpacity, double offsetX, double offsetY, int durationMs)
    {
        var pending = PendingEntrances.GetOrCreateValue(fe);
        pending.Cancel(fe);
        var generation = ++pending.Generation;

        if (!SystemParameters.ClientAreaAnimation)
        {
            fe.BeginAnimation(UIElement.OpacityProperty, null);
            fe.Opacity = 1.0;
            return;
        }

        // Hold the element in its starting pose until the first frame has laid out.
        fe.BeginAnimation(UIElement.OpacityProperty, null);
        fe.Opacity = fromOpacity;

        if (Math.Abs(offsetX) > 0.01 || Math.Abs(offsetY) > 0.01)
        {
            var tt = EnsureMutableTranslateTransform(fe);
            tt.BeginAnimation(TranslateTransform.XProperty, null);
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            if (Math.Abs(offsetX) > 0.01)
                tt.X = offsetX;
            if (Math.Abs(offsetY) > 0.01)
                tt.Y = offsetY;
        }

        RoutedEventHandler? onUnloaded = null;
        EventHandler? onRender = null;

        onUnloaded = (_, _) =>
        {
            if (pending.Generation == generation)
                pending.Cancel(fe);
        };

        onRender = (_, _) =>
        {
            if (pending.Generation != generation)
                return;

            pending.Cancel(fe);
            if (!fe.IsLoaded)
            {
                fe.Opacity = 1.0;
                return;
            }

            // Reset local static values before FillBehavior.Stop animation takes over cleanly.
            fe.Opacity = 1.0;
            if (Math.Abs(offsetX) > 0.01 || Math.Abs(offsetY) > 0.01)
            {
                var tt = EnsureMutableTranslateTransform(fe);
                if (Math.Abs(offsetX) > 0.01)
                    tt.X = 0.0;
                if (Math.Abs(offsetY) > 0.01)
                    tt.Y = 0.0;
            }

            RunEntrance(fe, fromOpacity, offsetX, offsetY, durationMs);
        };

        pending.Handler = onRender;
        pending.UnloadedHandler = onUnloaded;
        fe.Unloaded += onUnloaded;
        CompositionTarget.Rendering += onRender;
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

    public static void RunEntrance(FrameworkElement fe, double fromOpacity, double offsetX, double offsetY, int durationMs)
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        var duration = TimeSpan.FromMilliseconds(durationMs);

        var fade = new DoubleAnimation(fromOpacity, 1.0, duration)
        {
            EasingFunction = SharedEaseOut,
            FillBehavior = FillBehavior.Stop
        };
        fe.BeginAnimation(UIElement.OpacityProperty, fade);

        if (Math.Abs(offsetX) > 0.01 || Math.Abs(offsetY) > 0.01)
        {
            var tt = EnsureMutableTranslateTransform(fe);

            if (Math.Abs(offsetX) > 0.01)
            {
                var slideX = new DoubleAnimation(offsetX, 0.0, duration)
                {
                    EasingFunction = SharedEaseOut,
                    FillBehavior = FillBehavior.Stop
                };
                tt.BeginAnimation(TranslateTransform.XProperty, slideX);
            }

            if (Math.Abs(offsetY) > 0.01)
            {
                var slideY = new DoubleAnimation(offsetY, 0.0, duration)
                {
                    EasingFunction = SharedEaseOut,
                    FillBehavior = FillBehavior.Stop
                };
                tt.BeginAnimation(TranslateTransform.YProperty, slideY);
            }
        }
    }
}
