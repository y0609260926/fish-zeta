using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FishZeta.Views;

/// <summary>
/// Frame-rate independent smooth mouse-wheel scrolling for WPF <see cref="ScrollViewer"/>.
/// Uses a critically damped second-order spring on <see cref="CompositionTarget.Rendering"/>
/// for velocity-preserving acceleration and smooth reversals, automatically yielding
/// to scrollbar thumb drags, keyboard scrolling, nested scroll viewers, and disabled OS animations.
/// </summary>
public static class SmoothScroll
{
    internal const double DefaultDecayRate = 16.0;
    internal const double DefaultSpringStiffness = 280.0;
    internal const double SpringVelocityTolerance = 6.0;
    internal const double SnapThreshold = 0.35;
    internal const double ExternalChangeTolerance = 1.5;

    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScroll),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly ConditionalWeakTable<ScrollViewer, SmoothScrollState> States = new();

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv)
            return;

        if (e.NewValue is true)
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.PreviewMouseWheel += OnPreviewMouseWheel;
            sv.Unloaded -= OnUnloaded;
            sv.Unloaded += OnUnloaded;
        }
        else
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.Unloaded -= OnUnloaded;
            if (States.TryGetValue(sv, out var state))
                state.Stop();
        }
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv && States.TryGetValue(sv, out var state))
            state.Stop();
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not ScrollViewer sv)
            return;

        if (!SystemParameters.ClientAreaAnimation)
            return;

        // Preserve Ctrl+Wheel (zoom) and Shift+Wheel (horizontal) gestures
        if (Keyboard.Modifiers != ModifierKeys.None)
            return;

        if (!CanSmoothScrollVertically(sv))
            return;

        var maxOffset = sv.ScrollableHeight;
        if (maxOffset <= 0.01)
            return;

        var step = ComputeWheelDeltaOffset(e.Delta, SystemParameters.WheelScrollLines);
        if (Math.Abs(step) < 0.01)
            return;

        var state = States.GetOrCreateValue(sv);

        // If at boundary and scrolling further outward, let parent ScrollViewer handle it
        if (!ShouldConsumeWheel(sv.VerticalOffset, maxOffset, state.IsAnimating, state.TargetOffset, step))
            return;

        state.EnqueueDelta(sv, step, maxOffset);
        e.Handled = true;
    }

    internal static double ComputeWheelDeltaOffset(int wheelDelta, int wheelScrollLines)
    {
        var lines = wheelScrollLines > 0 ? wheelScrollLines : 3;
        var pixelsPerNotch = Math.Max(48.0, lines * 24.0);
        return -(wheelDelta / 120.0) * pixelsPerNotch;
    }

    internal static bool ShouldConsumeWheel(
        double currentOffset,
        double maxOffset,
        bool isAnimating,
        double targetOffset,
        double deltaOffset)
    {
        if (maxOffset <= 0.01)
            return false;

        var reference = isAnimating ? targetOffset : currentOffset;
        if (deltaOffset < 0 && reference <= 0.01)
            return false;

        if (deltaOffset > 0 && reference >= maxOffset - 0.01)
            return false;

        return true;
    }

    internal static bool StepSpring(
        ref double current,
        ref double velocity,
        double target,
        double dtSeconds,
        double stiffness = DefaultSpringStiffness)
    {
        return SpringSolver.Step(
            ref current,
            ref velocity,
            target,
            dtSeconds,
            stiffness: stiffness,
            dampingRatio: 1.0,
            positionTolerance: SnapThreshold,
            velocityTolerance: SpringVelocityTolerance);
    }

    internal static double StepExponentialDecay(
        double current,
        double target,
        double dtSeconds,
        double decayRate = DefaultDecayRate)
    {
        var clampedDt = Math.Clamp(dtSeconds, 0.001, 0.05);
        var factor = 1.0 - Math.Exp(-decayRate * clampedDt);
        var next = current + (target - current) * factor;
        return Math.Abs(target - next) <= SnapThreshold ? target : next;
    }

    private static bool CanSmoothScrollVertically(ScrollViewer sv)
    {
        if (sv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled)
            return false;

        if (!sv.CanContentScroll)
            return true;

        // Pixel-based IScrollInfo implementations (VirtualizingWrapPanel or ScrollUnit.Pixel)
        if (VirtualizingPanel.GetScrollUnit(sv) == ScrollUnit.Pixel)
            return true;

        if (sv.TemplatedParent is DependencyObject parent &&
            VirtualizingPanel.GetScrollUnit(parent) == ScrollUnit.Pixel)
            return true;

        if (sv.Content is ItemsPresenter presenter &&
            VisualTreeHelper.GetChildrenCount(presenter) > 0 &&
            VisualTreeHelper.GetChild(presenter, 0) is VirtualizingWrapPanel)
            return true;

        return false;
    }

    internal static bool IsExternalScrollOffset(double observedOffset, double minOwnedOffset, double maxOwnedOffset)
        => observedOffset < minOwnedOffset - ExternalChangeTolerance
           || observedOffset > maxOwnedOffset + ExternalChangeTolerance;

    private sealed class SmoothScrollState
    {
        private ScrollViewer? _scrollViewer;
        private double _currentOffset;
        private double _targetOffset;
        private double _velocity;
        private double _lastAppliedOffset;
        private double _minOwnedOffset;
        private double _maxOwnedOffset;
        private double _lastObservedOffset;
        private long _lastTimestamp;
        private IDisposable? _motionHold;

        public bool IsAnimating { get; private set; }
        public double TargetOffset => _targetOffset;

        private bool IsExternalChange(double observedOffset)
        {
            // ScrollToVerticalOffset updates ScrollViewer.VerticalOffset asynchronously on the next layout pass.
            // Any observed offset within the envelope of offsets we applied since the last layout catch-up is ours.
            return IsExternalScrollOffset(observedOffset, _minOwnedOffset, _maxOwnedOffset);
        }

        public void EnqueueDelta(ScrollViewer sv, double deltaOffset, double maxOffset)
        {
            _scrollViewer = sv;

            if (!IsAnimating || IsExternalChange(sv.VerticalOffset))
            {
                _currentOffset = sv.VerticalOffset;
                _targetOffset = sv.VerticalOffset;
                _velocity = 0.0;
                _lastAppliedOffset = sv.VerticalOffset;
                _minOwnedOffset = sv.VerticalOffset;
                _maxOwnedOffset = sv.VerticalOffset;
                _lastObservedOffset = sv.VerticalOffset;
            }

            _targetOffset = Math.Clamp(_targetOffset + deltaOffset, 0.0, maxOffset);

            if (Math.Abs(_targetOffset - _currentOffset) <= SnapThreshold && Math.Abs(_velocity) <= SpringVelocityTolerance)
            {
                sv.ScrollToVerticalOffset(_targetOffset);
                Stop();
                return;
            }

            if (!IsAnimating)
            {
                IsAnimating = true;
                _lastTimestamp = Stopwatch.GetTimestamp();
                _motionHold ??= MotionHoldCoordinator.BeginHold();
                CompositionTarget.Rendering += OnRendering;
            }
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            var sv = _scrollViewer;
            if (sv is null || !sv.IsLoaded)
            {
                Stop();
                return;
            }

            var observed = sv.VerticalOffset;

            // Cancel immediately if user dragged the scrollbar thumb or scrolled via keyboard/code
            if (IsExternalChange(observed))
            {
                Stop();
                return;
            }

            // Shrink owned envelope as layout catches up to our previously applied offsets
            if (Math.Abs(observed - _lastObservedOffset) > 0.01)
            {
                _lastObservedOffset = observed;
                _minOwnedOffset = Math.Min(observed, _lastAppliedOffset);
                _maxOwnedOffset = Math.Max(observed, _lastAppliedOffset);
            }

            var maxOffset = sv.ScrollableHeight;
            _targetOffset = Math.Clamp(_targetOffset, 0.0, maxOffset);

            var now = Stopwatch.GetTimestamp();
            var dt = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
            _lastTimestamp = now;

            var settled = StepSpring(ref _currentOffset, ref _velocity, _targetOffset, dt);
            _currentOffset = Math.Clamp(_currentOffset, 0.0, maxOffset);
            if (_currentOffset <= 0.0 && _velocity < 0.0 || _currentOffset >= maxOffset && _velocity > 0.0)
                _velocity = 0.0;

            if (Math.Abs(_currentOffset - _lastAppliedOffset) >= 0.01)
            {
                _lastAppliedOffset = _currentOffset;
                _minOwnedOffset = Math.Min(_minOwnedOffset, _currentOffset);
                _maxOwnedOffset = Math.Max(_maxOwnedOffset, _currentOffset);
                sv.ScrollToVerticalOffset(_currentOffset);
            }

            if (settled)
            {
                if (Math.Abs(sv.VerticalOffset - _targetOffset) > 0.01)
                    sv.ScrollToVerticalOffset(_targetOffset);
                Stop();
            }
        }

        public void Stop()
        {
            if (IsAnimating)
            {
                CompositionTarget.Rendering -= OnRendering;
                IsAnimating = false;
            }

            _motionHold?.Dispose();
            _motionHold = null;
            _velocity = 0.0;
            _scrollViewer = null;
        }
    }
}
