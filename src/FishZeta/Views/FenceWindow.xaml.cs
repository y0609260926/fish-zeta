using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace FishZeta.Views;

public partial class FenceWindow : Window
{
    public const string DragSourceFenceFormat = "FishZeta.SourceFenceId";
    public const string DragSourceItemPathFormat = "FishZeta.SourceItemPath";
    public const string DragSourceItemPathsFormat = "FishZeta.ItemPaths";

    private readonly FenceViewModel _vm;
    private readonly Func<string, IReadOnlyList<RectBox>>? _getSiblingBounds;
    private readonly Func<(int GridSnap, int EdgeSnap)>? _getSnapSettings;
    private readonly IMessenger _messenger;
    private readonly ILogger<FenceWindow> _logger;
    private readonly DispatcherTimer _filterDebounceTimer;
    private readonly DispatcherTimer _hoverPeekExpandTimer;
    private readonly DispatcherTimer _hoverPeekCollapseTimer;
    private DispatcherTimer? _focusFlashTimer;

    private bool _isFenceMarqueeSelecting;
    private System.Windows.Point _fenceMarqueeStart;
    private System.Windows.Controls.Panel? _fenceMarqueeItemsPanel;
    private readonly HashSet<FenceItemViewModel> _fenceMarqueeRealized = [];

    private bool _isDraggingWindow;
    private IDisposable? _dragMotionHold;
    private System.Windows.Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private System.Windows.Point _lastDragDpiScale = new(1, 1);
    private IReadOnlyList<RectBox>? _dragSiblingBounds;
    private (int GridSnap, int EdgeSnap) _dragSnapSettings;
    private RectBox? _cachedDragWorkArea;
    private MonitorHelper.Rect _cachedScreenPixelBounds;
    private System.Windows.Point _cachedDragWorkAreaDpi;

    private bool _isResizingWindow;
    private IDisposable? _resizeMotionHold;
    private (int GridSnap, int EdgeSnap) _resizeSnapSettings;
    private RectBox? _cachedResizeWorkArea;
    private MonitorHelper.Rect _cachedResizeScreenPixelBounds;
    private System.Windows.Point _cachedResizeWorkAreaDpi;

    private bool _isAnimatingRollUp;
    private bool _pendingRollUpSpring;
    private double _rollUpCurrentHeight;
    private double _rollUpTargetHeight;
    private double _rollUpVelocity;
    private bool _rollUpTargetBodyVisible;
    private long _rollUpLastTimestamp;
    private IDisposable? _rollUpMotionHold;

    private System.Windows.Point _itemDragStart;
    private FenceItemViewModel? _itemDragCandidate;
    private bool _pendingSingleSelectOnMouseUp;
    private HashSet<FenceItemViewModel>? _fenceMarqueePreSelected;

    public FenceViewModel ViewModel => _vm;

    public FenceWindow(
        FenceViewModel viewModel,
        Func<string, IReadOnlyList<RectBox>>? getSiblingBounds = null,
        Func<(int GridSnap, int EdgeSnap)>? getSnapSettings = null,
        IMessenger? messenger = null,
        ILogger<FenceWindow>? logger = null)
    {
        InitializeComponent();

        _vm = viewModel;
        _getSiblingBounds = getSiblingBounds;
        _getSnapSettings = getSnapSettings;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? NullLogger<FenceWindow>.Instance;

        _filterDebounceTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(150),
            DispatcherPriority.Input,
            (_, _) =>
            {
                _filterDebounceTimer!.Stop();
                _vm.FilterText = FilterBox.Text;
            },
            Dispatcher);
        _filterDebounceTimer.Stop();

        _hoverPeekExpandTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(180),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                _hoverPeekExpandTimer!.Stop();
                if (_vm.IsRolledUp && _vm.HoverPeekEnabled && IsMouseOver && !_isDraggingWindow && !_isResizingWindow)
                    _vm.IsPeekExpanded = true;
            },
            Dispatcher);
        _hoverPeekExpandTimer.Stop();

        _hoverPeekCollapseTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(320),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                _hoverPeekCollapseTimer!.Stop();
                if (_vm.IsPeekExpanded && !IsMouseOver && !_isDraggingWindow && !_isResizingWindow)
                    _vm.IsPeekExpanded = false;
            },
            Dispatcher);
        _hoverPeekCollapseTimer.Stop();

        DataContext = _vm;
        Height = _vm.Height;
        BodyContainer.Visibility = _vm.IsBodyVisible ? Visibility.Visible : Visibility.Collapsed;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.BackdropChanged += OnViewModelBackdropChanged;
        ContentHostGrid.SizeChanged += ContentHostGrid_SizeChanged;
        Closed += OnWindowClosed;

        UpdateResizeHandles();
    }

    private void ContentHostGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateContentClip();

    private void UpdateContentClip()
    {
        var width = ContentHostGrid.ActualWidth;
        var height = ContentHostGrid.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        var radius = _vm.OuterCornerRadiusValue;
        if (radius <= 0)
        {
            ContentHostGrid.Clip = null;
            return;
        }

        var geometry = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        geometry.Freeze();
        ContentHostGrid.Clip = geometry;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FenceViewModel.IsLocked) or nameof(FenceViewModel.IsRolledUp))
            UpdateResizeHandles();

        if (e.PropertyName is nameof(FenceViewModel.IsRolledUp) or nameof(FenceViewModel.IsPeekExpanded))
            _pendingRollUpSpring = true;

        if (e.PropertyName == nameof(FenceViewModel.Height))
        {
            var useSpring = _pendingRollUpSpring;
            _pendingRollUpSpring = false;

            if (_isResizingWindow)
                return;

            if (useSpring && IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation)
            {
                StartRollUpSpring(_vm.Height, _vm.IsBodyVisible);
            }
            else
            {
                StopRollUpSpring(applyTarget: false);
                Height = _vm.Height;
                BodyContainer.Opacity = 1.0;
                BodyContainer.Visibility = _vm.IsBodyVisible ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        else if (e.PropertyName is nameof(FenceViewModel.CornerStyle) or nameof(FenceViewModel.OuterCornerRadiusValue))
        {
            UpdateContentClip();
        }
        else if (e.PropertyName is nameof(FenceViewModel.ActiveTabIndex) or nameof(FenceViewModel.Tabs) or nameof(FenceViewModel.HasTabs))
        {
            ScheduleActiveTabIndicatorUpdate(animate: e.PropertyName == nameof(FenceViewModel.ActiveTabIndex));
        }
    }

    private void StartRollUpSpring(double targetHeight, bool targetBodyVisible)
    {
        var clampedTarget = Math.Max(FenceViewModel.HeaderHeight, targetHeight);
        var current = _isAnimatingRollUp
            ? _rollUpCurrentHeight
            : (ActualHeight > 0 ? ActualHeight : Height);

        if (Math.Abs(current - clampedTarget) <= 0.5 && !_isAnimatingRollUp)
        {
            Height = clampedTarget;
            BodyContainer.Opacity = 1.0;
            BodyContainer.Visibility = targetBodyVisible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        _rollUpTargetHeight = clampedTarget;
        _rollUpTargetBodyVisible = targetBodyVisible;

        if (targetBodyVisible && BodyContainer.Visibility != Visibility.Visible)
        {
            FindVisualDescendant<VirtualizingWrapPanel>(ItemsList)?.BeginArrivalOverscan();
            BodyContainer.Visibility = Visibility.Visible;
        }

        if (!_isAnimatingRollUp)
        {
            _isAnimatingRollUp = true;
            _rollUpCurrentHeight = current;
            _rollUpVelocity = 0.0;
            _rollUpLastTimestamp = Stopwatch.GetTimestamp();
            _rollUpMotionHold ??= _vm.BeginMotionHold();
            // Lock BodyContainer height during spring animation so BitmapCache stays valid and VirtualizingWrapPanel avoids per-frame re-measure
            BodyContainer.Height = Math.Max(0.0, _vm.Model.ExpandedHeight - FenceViewModel.HeaderHeight);
            BodyContainer.CacheMode = new BitmapCache { EnableClearType = true };
            DesktopHostHelper.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: true);
            CompositionTarget.Rendering += OnRollUpRendering;
        }
    }

    private void OnRollUpRendering(object? sender, EventArgs e)
    {
        if (!_isAnimatingRollUp || !IsLoaded)
        {
            StopRollUpSpring(applyTarget: false);
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = (now - _rollUpLastTimestamp) / (double)Stopwatch.Frequency;
        _rollUpLastTimestamp = now;

        var settled = SpringSolver.Step(
            ref _rollUpCurrentHeight,
            ref _rollUpVelocity,
            _rollUpTargetHeight,
            dt,
            stiffness: 420.0,
            dampingRatio: 1.0,
            positionTolerance: 0.4,
            velocityTolerance: 5.0);

        var clamped = Math.Max(FenceViewModel.HeaderHeight, _rollUpCurrentHeight);
        Height = clamped;

        var revealSpan = Math.Max(24.0, Math.Min(64.0, _vm.Model.ExpandedHeight - FenceViewModel.HeaderHeight));
        var progress = Math.Clamp((clamped - FenceViewModel.HeaderHeight) / revealSpan, 0.0, 1.0);
        BodyContainer.Opacity = progress;

        if (settled)
            StopRollUpSpring(applyTarget: true);
    }

    private void StopRollUpSpring(bool applyTarget)
    {
        if (_isAnimatingRollUp)
        {
            CompositionTarget.Rendering -= OnRollUpRendering;
            _isAnimatingRollUp = false;
            _rollUpVelocity = 0.0;
            BodyContainer.CacheMode = null;
            BodyContainer.Height = double.NaN;
            DesktopHostHelper.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: false);
        }

        _rollUpMotionHold?.Dispose();
        _rollUpMotionHold = null;

        if (applyTarget)
        {
            Height = _rollUpTargetHeight;
            BodyContainer.Opacity = 1.0;
            BodyContainer.Visibility = _rollUpTargetBodyVisible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static T? FindVisualDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null)
            return null;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;

            var nested = FindVisualDescendant<T>(child);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private void OnViewModelBackdropChanged(bool enabled, FenceCornerStyle corner)
        => DesktopHostHelper.ApplyBackdrop(this, enabled, corner);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Closed -= OnWindowClosed;
        _filterDebounceTimer.Stop();
        _hoverPeekExpandTimer.Stop();
        _hoverPeekCollapseTimer.Stop();
        _edgeRevealTimer?.Stop();
        _edgeCollapseTimer?.Stop();
        _focusFlashTimer?.Stop();
        StopRollUpSpring(applyTarget: false);
        _dragMotionHold?.Dispose();
        _dragMotionHold = null;
        _resizeMotionHold?.Dispose();
        _resizeMotionHold = null;
        if (_isDraggingWindow)
        {
            HeaderBar.MouseMove -= HeaderBar_MouseMove;
            HeaderBar.MouseLeftButtonUp -= HeaderBar_MouseLeftButtonUp;
            HeaderBar.LostMouseCapture -= HeaderBar_LostMouseCapture;
            _isDraggingWindow = false;
        }
        _isResizingWindow = false;
        _vm.CancelPendingReload();
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.BackdropChanged -= OnViewModelBackdropChanged;
        ContentHostGrid.SizeChanged -= ContentHostGrid_SizeChanged;
    }

    public void FlashFocusHighlight()
    {
        _vm.IsFocusHighlighted = true;
        if (_focusFlashTimer is null)
        {
            _focusFlashTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(1600),
                DispatcherPriority.Background,
                (_, _) =>
                {
                    _focusFlashTimer?.Stop();
                    _vm.IsFocusHighlighted = false;
                },
                Dispatcher);
        }
        else
        {
            _focusFlashTimer.Stop();
            _focusFlashTimer.Start();
        }
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _hoverPeekCollapseTimer.Stop();
        _edgeCollapseTimer?.Stop();
        UpdateInactiveFade(isActive: true);

        if (_vm.IsEdgeDocked && _isEdgeCollapsed && !_isDraggingWindow && !_isResizingWindow)
        {
            EnsureEdgeTimers();
            _edgeRevealTimer!.Stop();
            _edgeRevealTimer.Start();
            return;
        }

        if (_vm.IsRolledUp && _vm.HoverPeekEnabled && !_vm.IsPeekExpanded && !_isDraggingWindow && !_isResizingWindow)
            _hoverPeekExpandTimer.Start();
    }

    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _hoverPeekExpandTimer.Stop();
        _edgeRevealTimer?.Stop();

        if (_vm.IsEdgeDocked && !_isEdgeCollapsed && !_isPeekOverlayActive && !_isDraggingWindow && !_isResizingWindow && !_vm.IsRenaming)
        {
            EnsureEdgeTimers();
            _edgeCollapseTimer!.Stop();
            _edgeCollapseTimer.Start();
        }

        if (_vm.IsPeekExpanded && !_isPeekOverlayActive)
            _hoverPeekCollapseTimer.Start();

        UpdateInactiveFade(isActive: false);
    }

    private void TabChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FenceTabModel tab })
        {
            var idx = _vm.Model.Tabs.IndexOf(tab);
            if (idx >= 0)
                _vm.SelectTab(idx);
        }
    }

    private IReadOnlyList<RectBox> QuerySiblingBounds()
        => _getSiblingBounds?.Invoke(_vm.Id) ?? _messenger.Send(new GetSiblingBoundsRequestMessage(_vm.Id)).Response;

    private (int GridSnap, int EdgeSnap) QuerySnapSettings()
        => _getSnapSettings?.Invoke() ?? _messenger.Send(new GetSnapSettingsRequestMessage()).Response;

    private bool _startCloaked;

    internal void PrepareDeferredStartupReveal()
    {
        _startCloaked = true;
    }

    internal void CompleteDeferredStartupReveal()
    {
        if (!_startCloaked)
            return;

        _startCloaked = false;
        DesktopHostHelper.SetWindowCloaked(this, false);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (_startCloaked)
            DesktopHostHelper.SetWindowCloaked(this, true);
        DesktopHostHelper.AttachToDesktopLayer(this);
        DesktopHostHelper.ApplyBackdrop(this, _vm.EnableBlur, _vm.CornerStyle);
    }

    private void TabStripHost_SizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleActiveTabIndicatorUpdate(animate: false);

    private bool _tabIndicatorUpdateQueued;
    private bool _tabIndicatorUpdateAnimate;

    private void ScheduleActiveTabIndicatorUpdate(bool animate)
    {
        if (animate)
            _tabIndicatorUpdateAnimate = true;
        if (_tabIndicatorUpdateQueued)
            return;
        _tabIndicatorUpdateQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _tabIndicatorUpdateQueued = false;
            var shouldAnimate = _tabIndicatorUpdateAnimate;
            _tabIndicatorUpdateAnimate = false;
            if (IsLoaded)
                UpdateActiveTabIndicator(shouldAnimate);
        });
    }

    private void UpdateActiveTabIndicator(bool animate)
    {
        if (!_vm.HasTabs || _vm.ActiveTabIndex < 0 || _vm.ActiveTabIndex >= _vm.Tabs.Count)
        {
            ActiveTabIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        if (TabStripItems.ItemContainerGenerator.ContainerFromIndex(_vm.ActiveTabIndex) is not FrameworkElement container)
        {
            ActiveTabIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        var targetButton = FindVisualDescendant<System.Windows.Controls.Button>(container) ?? container;
        if (targetButton.ActualWidth <= 0 || targetButton.ActualHeight <= 0)
            return;

        var origin = targetButton.TranslatePoint(new System.Windows.Point(0, 0), TabStripHost);
        var targetWidth = targetButton.ActualWidth;
        var targetHeight = targetButton.ActualHeight;
        var wasVisible = ActiveTabIndicator.Visibility == Visibility.Visible;
        ActiveTabIndicator.Visibility = Visibility.Visible;

        var crossedRow = Math.Abs(ActiveTabIndicatorTransform.Y - origin.Y) > 2.0;
        if (!animate || !wasVisible || crossedRow || !SystemParameters.ClientAreaAnimation)
        {
            ActiveTabIndicatorTransform.BeginAnimation(TranslateTransform.XProperty, null);
            ActiveTabIndicatorTransform.BeginAnimation(TranslateTransform.YProperty, null);
            ActiveTabIndicator.BeginAnimation(WidthProperty, null);
            ActiveTabIndicator.BeginAnimation(HeightProperty, null);
            ActiveTabIndicatorTransform.X = origin.X;
            ActiveTabIndicatorTransform.Y = origin.Y;
            ActiveTabIndicator.Width = targetWidth;
            ActiveTabIndicator.Height = targetHeight;

            if (animate && wasVisible && crossedRow)
                FluentMotion.FadeIn(ActiveTabIndicator, fromOpacity: 0.35, durationMs: FluentMotion.FastDurationMs);
            return;
        }

        var fromX = ActiveTabIndicatorTransform.X;
        var fromWidth = double.IsNaN(ActiveTabIndicator.Width) ? targetWidth : ActiveTabIndicator.Width;
        var fromHeight = double.IsNaN(ActiveTabIndicator.Height) ? targetHeight : ActiveTabIndicator.Height;

        ActiveTabIndicatorTransform.BeginAnimation(TranslateTransform.XProperty, null);
        ActiveTabIndicatorTransform.BeginAnimation(TranslateTransform.YProperty, null);
        ActiveTabIndicator.BeginAnimation(WidthProperty, null);
        ActiveTabIndicator.BeginAnimation(HeightProperty, null);
        ActiveTabIndicatorTransform.X = origin.X;
        ActiveTabIndicatorTransform.Y = origin.Y;
        ActiveTabIndicator.Width = targetWidth;
        ActiveTabIndicator.Height = targetHeight;

        var duration = TimeSpan.FromMilliseconds(FluentMotion.StandardDurationMs);
        if (Math.Abs(fromX - origin.X) > 0.5)
        {
            ActiveTabIndicatorTransform.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(fromX, origin.X, duration)
                {
                    EasingFunction = FluentMotion.StandardEaseOut,
                    FillBehavior = FillBehavior.Stop
                });
        }
        if (Math.Abs(fromWidth - targetWidth) > 0.5)
        {
            ActiveTabIndicator.BeginAnimation(
                WidthProperty,
                new DoubleAnimation(fromWidth, targetWidth, duration)
                {
                    EasingFunction = FluentMotion.StandardEaseOut,
                    FillBehavior = FillBehavior.Stop
                });
        }
        if (Math.Abs(fromHeight - targetHeight) > 0.5)
        {
            ActiveTabIndicator.BeginAnimation(
                HeightProperty,
                new DoubleAnimation(fromHeight, targetHeight, duration)
                {
                    EasingFunction = FluentMotion.StandardEaseOut,
                    FillBehavior = FillBehavior.Stop
                });
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateContentClip();
        ScheduleActiveTabIndicatorUpdate(animate: false);
        _ = Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            () =>
            {
                if (!IsLoaded)
                    return;
                UpdateContentClip();
                UpdateActiveTabIndicator(animate: false);
                DesktopHostHelper.ApplyBackdrop(this, _vm.EnableBlur, _vm.CornerStyle);
                ApplyEdgeDockState();
                UpdateInactiveFade(isActive: IsMouseOver);
            });
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
    }

    private void UpdateResizeHandles()
    {
        var canResizeW = !_vm.IsLocked && !_isEdgeCollapsed;
        var canResizeH = !_vm.IsLocked && !_vm.IsRolledUp && !_isEdgeCollapsed;

        LeftThumb.Visibility = canResizeW ? Visibility.Visible : Visibility.Collapsed;
        RightThumb.Visibility = canResizeW ? Visibility.Visible : Visibility.Collapsed;
        BottomThumb.Visibility = canResizeH ? Visibility.Visible : Visibility.Collapsed;
        BottomLeftThumb.Visibility = canResizeH ? Visibility.Visible : Visibility.Collapsed;
        BottomRightThumb.Visibility = canResizeH ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm.IsRenaming)
            return;

        if (e.ClickCount == 2)
        {
            _vm.ToggleRollUp();
            e.Handled = true;
            return;
        }

        if (_vm.IsLocked)
            return;

        _isDraggingWindow = true;
        _dragMotionHold ??= _vm.BeginMotionHold();
        _dragStartScreen = GetPhysicalCursorPoint(e);
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _lastDragDpiScale = GetDpiScale();
        _dragSiblingBounds = QuerySiblingBounds();
        _dragSnapSettings = QuerySnapSettings();
        _cachedDragWorkArea = null;
        DesktopHostHelper.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: true);
        HeaderBar.CaptureMouse();
        HeaderBar.MouseMove += HeaderBar_MouseMove;
        HeaderBar.MouseLeftButtonUp += HeaderBar_MouseLeftButtonUp;
        HeaderBar.LostMouseCapture += HeaderBar_LostMouseCapture;
        e.Handled = true;
    }

    private System.Windows.Point GetPhysicalCursorPoint(System.Windows.Input.MouseEventArgs e)
    {
        if (PInvoke.GetCursorPos(out var pt))
            return new System.Windows.Point(pt.X, pt.Y);
        return PointToScreen(e.GetPosition(this));
    }

    private void HeaderBar_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingWindow)
            return;

        var currentScreen = GetPhysicalCursorPoint(e);
        var dpiScale = GetDpiScale();
        if (Math.Abs(dpiScale.X - _lastDragDpiScale.X) > 0.001 || Math.Abs(dpiScale.Y - _lastDragDpiScale.Y) > 0.001)
        {
            _dragStartLeft = Left;
            _dragStartTop = Top;
            _dragStartScreen = currentScreen;
            _lastDragDpiScale = dpiScale;
            _cachedDragWorkArea = null;
        }

        var dx = (currentScreen.X - _dragStartScreen.X) / dpiScale.X;
        var dy = (currentScreen.Y - _dragStartScreen.Y) / dpiScale.Y;

        var proposed = new RectBox(_dragStartLeft + dx, _dragStartTop + dy, Width, Height);
        var (gridSnap, edgeSnap) = _dragSnapSettings;
        var sx = (int)currentScreen.X;
        var sy = (int)currentScreen.Y;
        var workArea = GetCachedDragWorkArea(sx, sy, dpiScale);
        var snapped = SnapLayoutEngine.SnapMove(
            proposed,
            _dragSiblingBounds ?? QuerySiblingBounds(),
            workArea,
            gridSnap,
            edgeSnap);

        Left = snapped.X;
        Top = snapped.Y;
    }

    private RectBox GetCachedDragWorkArea(int screenX, int screenY, System.Windows.Point dpiScale)
    {
        if (_cachedDragWorkArea is { } cached
            && Math.Abs(_cachedDragWorkAreaDpi.X - dpiScale.X) < 0.001
            && Math.Abs(_cachedDragWorkAreaDpi.Y - dpiScale.Y) < 0.001
            && screenX >= _cachedScreenPixelBounds.Left && screenX < _cachedScreenPixelBounds.Right
            && screenY >= _cachedScreenPixelBounds.Top && screenY < _cachedScreenPixelBounds.Bottom)
        {
            return cached;
        }

        var (pixelBounds, workAreaDips) = MonitorHelper.GetMonitorBoundsAndWorkAreaInWindowDips(screenX, screenY, dpiScale.X, dpiScale.Y);
        _cachedScreenPixelBounds = pixelBounds;
        _cachedDragWorkArea = workAreaDips;
        _cachedDragWorkAreaDpi = dpiScale;
        return workAreaDips;
    }

    private void HeaderBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => EndWindowDrag(commitBounds: true);

    private void HeaderBar_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
        => EndWindowDrag(commitBounds: true);

    private void EndWindowDrag(bool commitBounds)
    {
        if (!_isDraggingWindow)
            return;

        _isDraggingWindow = false;
        HeaderBar.MouseMove -= HeaderBar_MouseMove;
        HeaderBar.MouseLeftButtonUp -= HeaderBar_MouseLeftButtonUp;
        HeaderBar.LostMouseCapture -= HeaderBar_LostMouseCapture;
        _dragSiblingBounds = null;
        _cachedDragWorkArea = null;
        if (HeaderBar.IsMouseCaptured)
            HeaderBar.ReleaseMouseCapture();
        DesktopHostHelper.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: false);
        _dragMotionHold?.Dispose();
        _dragMotionHold = null;
        if (commitBounds)
        {
            if (_vm.IsEdgeDocked)
            {
                var dpi = GetDpiScale();
                var centerX = (int)Math.Round((Left + Width / 2.0) * dpi.X);
                var centerY = (int)Math.Round((Top + Height / 2.0) * dpi.Y);
                var (_, wa) = MonitorHelper.GetMonitorBoundsAndWorkAreaInWindowDips(centerX, centerY, dpi.X, dpi.Y);
                var detected = SnapLayoutEngine.DetectDockEdge(new RectBox(Left, Top, Width, Height), wa, threshold: 24.0);
                if (detected == EdgeDockSide.None)
                {
                    _vm.EdgeDockSide = EdgeDockSide.None;
                    _vm.EdgeAutoHideEnabled = false;
                }
                else if (detected != _vm.EdgeDockSide)
                {
                    _vm.EdgeDockSide = detected;
                }
            }
            _vm.NotifyBoundsCommitted();
        }
    }

    private RectBox GetCachedResizeWorkArea(int screenX, int screenY)
    {
        var dpiScale = GetDpiScale();
        if (_cachedResizeWorkArea is { } cached
            && Math.Abs(_cachedResizeWorkAreaDpi.X - dpiScale.X) < 0.001
            && Math.Abs(_cachedResizeWorkAreaDpi.Y - dpiScale.Y) < 0.001
            && screenX >= _cachedResizeScreenPixelBounds.Left && screenX < _cachedResizeScreenPixelBounds.Right
            && screenY >= _cachedResizeScreenPixelBounds.Top && screenY < _cachedResizeScreenPixelBounds.Bottom)
        {
            return cached;
        }

        var (pixelBounds, workAreaDips) = MonitorHelper.GetMonitorBoundsAndWorkAreaInWindowDips(screenX, screenY, dpiScale.X, dpiScale.Y);
        _cachedResizeScreenPixelBounds = pixelBounds;
        _cachedResizeWorkArea = workAreaDips;
        _cachedResizeWorkAreaDpi = dpiScale;
        return workAreaDips;
    }

    private (int GridSnap, int EdgeSnap) EnsureResizeSnapSettings()
    {
        if (!_isResizingWindow)
        {
            _isResizingWindow = true;
            _resizeMotionHold ??= _vm.BeginMotionHold();
            StopRollUpSpring(applyTarget: false);
            _resizeSnapSettings = QuerySnapSettings();
            DesktopHostHelper.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: true);
        }
        return _resizeSnapSettings;
    }

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm.IsLocked) return;
        var (gridSnap, _) = EnsureResizeSnapSettings();
        var screenPt = PointToScreen(new System.Windows.Point(Width / 2, 18));
        var workArea = GetCachedResizeWorkArea((int)screenPt.X, (int)screenPt.Y);
        var snapped = SnapLayoutEngine.SnapResizeLeft(
            new RectBox(Left, Top, Width, Height),
            e.HorizontalChange,
            FenceViewModel.MinWidth,
            workArea,
            gridSnap);
        Left = snapped.X;
        Width = snapped.Width;
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm.IsLocked) return;
        ApplyResize(Width + e.HorizontalChange, Height);
    }

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm.IsLocked || _vm.IsRolledUp) return;
        ApplyResize(Width, Height + e.VerticalChange);
    }

    private void ResizeBottomLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm.IsLocked || _vm.IsRolledUp) return;
        ResizeLeft_DragDelta(sender, e);
        ApplyResize(Width, Height + e.VerticalChange, lockWidth: true);
    }

    private void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm.IsLocked || _vm.IsRolledUp) return;
        ApplyResize(Width + e.HorizontalChange, Height + e.VerticalChange);
    }

    private void ApplyResize(double newWidth, double newHeight, bool lockWidth = false)
    {
        var (gridSnap, _) = EnsureResizeSnapSettings();
        var minH = _vm.IsRolledUp ? FenceViewModel.HeaderHeight : FenceViewModel.MinExpandedHeight;
        var screenPt = PointToScreen(new System.Windows.Point(Width / 2, 18));
        var workArea = GetCachedResizeWorkArea((int)screenPt.X, (int)screenPt.Y);
        var snapped = SnapLayoutEngine.SnapResize(
            new RectBox(Left, Top, newWidth, newHeight),
            FenceViewModel.MinWidth,
            minH,
            workArea,
            gridSnap);

        if (!lockWidth)
            Width = snapped.Width;
        if (!_vm.IsRolledUp)
        {
            Height = snapped.Height;
            _vm.Height = snapped.Height;
        }
    }

    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_isResizingWindow)
            return;

        _isResizingWindow = false;
        _cachedResizeWorkArea = null;
        DesktopHostHelper.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: false);
        _resizeMotionHold?.Dispose();
        _resizeMotionHold = null;
        _vm.NotifyBoundsCommitted();
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e) => ShowFenceContextMenu();

    private void HeaderBar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowFenceContextMenu();
        e.Handled = true;
    }

    private void Body_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            _vm.ClearSelection();
            _fenceMarqueePreSelected = null;
        }
        else
        {
            _fenceMarqueePreSelected = _vm.Items.Where(i => i.IsSelected).ToHashSet();
        }
        Focus();

        _isFenceMarqueeSelecting = true;
        _fenceMarqueeStart = e.GetPosition(BodyGrid);
        _fenceMarqueeItemsPanel = FindVisualDescendant<System.Windows.Controls.Panel>(ItemsList);
        Canvas.SetLeft(FenceMarqueeRect, _fenceMarqueeStart.X);
        Canvas.SetTop(FenceMarqueeRect, _fenceMarqueeStart.Y);
        FenceMarqueeRect.Width = 0;
        FenceMarqueeRect.Height = 0;
        FenceMarqueeRect.Visibility = Visibility.Visible;
        BodyGrid.CaptureMouse();
    }

    private void Body_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isFenceMarqueeSelecting)
            return;

        var current = e.GetPosition(BodyGrid);
        var x = Math.Min(_fenceMarqueeStart.X, current.X);
        var y = Math.Min(_fenceMarqueeStart.Y, current.Y);
        var w = Math.Abs(current.X - _fenceMarqueeStart.X);
        var h = Math.Abs(current.Y - _fenceMarqueeStart.Y);

        Canvas.SetLeft(FenceMarqueeRect, x);
        Canvas.SetTop(FenceMarqueeRect, y);
        FenceMarqueeRect.Width = w;
        FenceMarqueeRect.Height = h;

        var marquee = new Rect(x, y, w, h);
        var itemsPanel = _fenceMarqueeItemsPanel ??= FindVisualDescendant<System.Windows.Controls.Panel>(ItemsList);
        if (itemsPanel is not null)
        {
            _fenceMarqueeRealized.Clear();
            foreach (UIElement child in itemsPanel.Children)
            {
                if (child is not FrameworkElement container || container.DataContext is not FenceItemViewModel item)
                    continue;
                _fenceMarqueeRealized.Add(item);
                if (container.ActualWidth <= 0 || container.ActualHeight <= 0)
                    continue;
                try
                {
                    var topLeft = container.TransformToAncestor(BodyGrid).Transform(new System.Windows.Point(0, 0));
                    var bounds = new Rect(topLeft, new System.Windows.Size(container.ActualWidth, container.ActualHeight));
                    var hit = bounds.IntersectsWith(marquee) || (_fenceMarqueePreSelected?.Contains(item) == true);
                    if (item.IsSelected != hit)
                        item.IsSelected = hit;
                }
                catch
                {
                    // Container not in visual tree
                }
            }

            // Ensure off-screen previously-selected items revert if not in pre-selected Ctrl set
            foreach (var item in _vm.Items)
            {
                if (item.IsSelected && !_fenceMarqueeRealized.Contains(item) && _fenceMarqueePreSelected?.Contains(item) != true)
                    item.IsSelected = false;
            }
        }
    }

    private void Body_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndFenceMarquee();
    private void Body_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e) => EndFenceMarquee();

    private void EndFenceMarquee()
    {
        if (!_isFenceMarqueeSelecting)
            return;

        _isFenceMarqueeSelecting = false;
        _fenceMarqueePreSelected = null;
        _fenceMarqueeItemsPanel = null;
        _fenceMarqueeRealized.Clear();
        FenceMarqueeRect.Visibility = Visibility.Collapsed;
        if (BodyGrid.IsMouseCaptured)
            BodyGrid.ReleaseMouseCapture();
    }

    private void Body_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowFenceContextMenu();
        e.Handled = true;
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_vm.IsRenaming)
            return;

        if (e.Key == Key.F2)
        {
            BeginRename();
            e.Handled = true;
        }
        else if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            OpenFilterBar();
            e.Handled = true;
        }
        else if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _vm.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _messenger.Send(new UndoRequestedMessage());
            e.Handled = true;
        }
        else if (e.Key == Key.Y && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _messenger.Send(new RedoRequestedMessage());
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
        {
            NavigateSelectionByArrow(e.Key, extendRange: (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && FilterBar.Visibility != Visibility.Visible)
        {
            var selected = _vm.GetSelectedItems();
            if (selected.Count == 1 && !selected[0].IsShellVirtual)
            {
                _messenger.Send(new QuickPreviewRequestedMessage(selected[0].FullPath));
                e.Handled = true;
            }
        }
        else if (_vm.IsPortal && e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            CopyPortalSelectionToClipboard(isCut: false);
            e.Handled = true;
        }
        else if (_vm.IsPortal && e.Key == Key.X && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            CopyPortalSelectionToClipboard(isCut: true);
            e.Handled = true;
        }
        else if (_vm.IsPortal && e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            PasteClipboardIntoPortalAsync().SafeFireAndForget(_logger, "PortalPaste");
            e.Handled = true;
        }
        else if (e.Key == Key.Back && _vm.CanNavigatePortalUp)
        {
            _vm.NavigatePortalUp();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (FilterBar.Visibility == Visibility.Visible)
                CloseFilterBar();
            else
                _vm.ClearSelection();
            e.Handled = true;
        }
        else if (e.Key == Key.System && e.SystemKey == Key.Enter)
        {
            var selected = _vm.GetSelectedItems();
            if (selected.Count > 0)
            {
                selected[0].ShowProperties(new WindowInteropHelper(this).Handle);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Enter)
        {
            foreach (var item in _vm.GetSelectedItems())
                item.Open();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            var selected = _vm.GetSelectedItems();
            if (selected.Count > 0)
            {
                ConfirmAndRemoveItems(selected, sendToRecycleBin: _vm.IsPortal);
                e.Handled = true;
            }
        }
    }

    private void NavigateSelectionByArrow(Key key, bool extendRange)
    {
        var visible = _vm.ItemsView.Cast<FenceItemViewModel>().ToList();
        if (visible.Count == 0)
            return;

        var cols = _vm.IsListView
            ? 1
            : Math.Max(1, (int)Math.Floor(Math.Max(_vm.ItemCellWidth, ItemsList.ActualWidth - 14) / _vm.ItemCellWidth));

        var currentIdx = visible.FindLastIndex(i => i.IsSelected);
        if (currentIdx < 0)
        {
            _vm.SelectSingle(visible[0]);
            return;
        }

        var nextIdx = key switch
        {
            Key.Home => 0,
            Key.End => visible.Count - 1,
            _ => Math.Clamp(currentIdx + (key switch
            {
                Key.Left => -1,
                Key.Right => 1,
                Key.Up => -cols,
                Key.Down => cols,
                _ => 0
            }), 0, visible.Count - 1)
        };

        var target = visible[nextIdx];
        if (extendRange)
            _vm.SelectRangeTo(target);
        else
            _vm.SelectSingle(target);

        BringItemIndexIntoView(nextIdx);
    }

    private void BringItemIndexIntoView(int itemIndex)
    {
        if (FindVisualDescendant<VirtualizingWrapPanel>(ItemsList) is { } wrapPanel)
        {
            wrapPanel.ScrollToIndex(itemIndex);
            return;
        }

        if (ItemsList.ItemContainerGenerator.ContainerFromIndex(itemIndex) is FrameworkElement fe)
            fe.BringIntoView();
    }

    private void ShowFenceContextMenu()
    {
        var menu = new ContextMenu();

        var renameItem = new MenuItem { Header = Strings.FenceMenu_Rename };
        renameItem.Click += (_, _) => BeginRename();
        menu.Items.Add(renameItem);

        var rollItem = new MenuItem { Header = _vm.IsRolledUp ? Strings.FenceMenu_Expand : Strings.FenceMenu_RollUp };
        rollItem.Click += (_, _) => _vm.ToggleRollUp();
        menu.Items.Add(rollItem);

        var peekItem = new MenuItem
        {
            Header = Strings.FenceMenu_HoverPeek,
            IsCheckable = true,
            IsChecked = _vm.HoverPeekEnabled
        };
        peekItem.Click += (_, _) => _vm.HoverPeekEnabled = !_vm.HoverPeekEnabled;
        menu.Items.Add(peekItem);

        var searchItem = new MenuItem { Header = Strings.FenceMenu_QuickSearch };
        searchItem.Click += (_, _) => OpenFilterBar();
        menu.Items.Add(searchItem);

        var viewMenu = new MenuItem { Header = Strings.FenceMenu_ViewMode };
        AddViewModeOption(viewMenu, Strings.FenceMenu_ViewIcon, FenceViewMode.Icon);
        AddViewModeOption(viewMenu, Strings.FenceMenu_ViewList, FenceViewMode.List);
        menu.Items.Add(viewMenu);

        var sortMenu = new MenuItem { Header = Strings.FenceMenu_Sort };
        AddSortOption(sortMenu, Strings.FenceMenu_SortManual, FenceSortMode.Manual);
        AddSortOption(sortMenu, Strings.FenceMenu_SortNameAsc, FenceSortMode.NameAsc);
        AddSortOption(sortMenu, Strings.FenceMenu_SortNameDesc, FenceSortMode.NameDesc);
        AddSortOption(sortMenu, Strings.FenceMenu_SortTypeAsc, FenceSortMode.TypeAsc);
        AddSortOption(sortMenu, Strings.Fence_ContextSortTypeDesc, FenceSortMode.TypeDesc);
        AddSortOption(sortMenu, Strings.FenceMenu_SortModifiedDesc, FenceSortMode.ModifiedDesc);
        AddSortOption(sortMenu, Strings.Fence_ContextSortModifiedAsc, FenceSortMode.ModifiedAsc);
        AddSortOption(sortMenu, Strings.Fence_ContextSortCreatedDesc, FenceSortMode.CreatedDesc);
        AddSortOption(sortMenu, Strings.Fence_ContextSortSizeDesc, FenceSortMode.SizeDesc);
        AddSortOption(sortMenu, Strings.Fence_ContextSortSizeAsc, FenceSortMode.SizeAsc);
        menu.Items.Add(sortMenu);

        var edgeDockMenu = new MenuItem { Header = Strings.Fence_ContextEdgeDock };
        AddEdgeDockOption(edgeDockMenu, Strings.Fence_ContextEdgeDockNone, EdgeDockSide.None);
        AddEdgeDockOption(edgeDockMenu, Strings.Fence_ContextEdgeDockLeft, EdgeDockSide.Left);
        AddEdgeDockOption(edgeDockMenu, Strings.Fence_ContextEdgeDockRight, EdgeDockSide.Right);
        AddEdgeDockOption(edgeDockMenu, Strings.Fence_ContextEdgeDockTop, EdgeDockSide.Top);
        menu.Items.Add(edgeDockMenu);

        var settingsItem = new MenuItem { Header = Strings.FenceMenu_Settings };
        settingsItem.Click += (_, _) => _messenger.Send(new FenceSettingsRequestedMessage(_vm.Id));
        menu.Items.Add(settingsItem);

        if (_vm.IsPortal)
        {
            menu.Items.Add(new Separator());

            var refreshItem = new MenuItem { Header = Strings.FenceMenu_RefreshPortal };
            refreshItem.Click += (_, _) => _vm.ReloadItemsAsync().SafeFireAndForget(_logger, "PortalManualRefresh");
            menu.Items.Add(refreshItem);

            var newFolderItem = new MenuItem { Header = Strings.Fence_ContextNewFolder };
            newFolderItem.Click += (_, _) => CreatePortalItem(isDirectory: true);
            menu.Items.Add(newFolderItem);

            var newTextItem = new MenuItem { Header = Strings.Fence_ContextNewTextFile };
            newTextItem.Click += (_, _) => CreatePortalItem(isDirectory: false);
            menu.Items.Add(newTextItem);

            if (System.Windows.Clipboard.ContainsFileDropList())
            {
                var pasteItem = new MenuItem { Header = Strings.Fence_ContextPaste };
                pasteItem.Click += (_, _) => PasteClipboardIntoPortalAsync().SafeFireAndForget(_logger, "PortalPaste");
                menu.Items.Add(pasteItem);
            }

            var showHiddenItem = new MenuItem
            {
                Header = Strings.Fence_ContextShowHiddenFiles,
                IsCheckable = true,
                IsChecked = _vm.PortalShowHidden
            };
            showHiddenItem.Click += (_, _) => _vm.PortalShowHidden = !_vm.PortalShowHidden;
            menu.Items.Add(showHiddenItem);

            var extFilterItem = new MenuItem { Header = Strings.Fence_ContextPortalFilter };
            extFilterItem.Click += (_, _) => PromptPortalExtensionFilter();
            menu.Items.Add(extFilterItem);

            var openPortalDir = new MenuItem { Header = Strings.FenceMenu_OpenPortalInExplorer };
            openPortalDir.Click += (_, _) =>
            {
                var targetDir = _vm.ActivePortalPath;
                if (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(targetDir))
                {
                    using var proc = Process.Start(new ProcessStartInfo { FileName = targetDir, UseShellExecute = true });
                }
            };
            menu.Items.Add(openPortalDir);
        }
        else if (_vm.IsSmartQuery)
        {
            menu.Items.Add(new Separator());
            var refreshSmartItem = new MenuItem { Header = Strings.Fence_ContextRefresh };
            refreshSmartItem.Click += (_, _) => _vm.ReloadItemsAsync().SafeFireAndForget(_logger, "SmartQueryManualRefresh");
            menu.Items.Add(refreshSmartItem);
        }
        else
        {
            var pruneItem = new MenuItem { Header = Strings.FenceMenu_PruneBroken };
            pruneItem.Click += (_, _) =>
            {
                var removed = _vm.PruneBrokenItems();
                _messenger.Send(new TrayNotificationMessage(
                    Strings.App_Name,
                    removed > 0
                        ? string.Format(Strings.FenceMenu_PruneResultFormat, _vm.Title, removed)
                        : string.Format(Strings.FenceMenu_PruneNoneFormat, _vm.Title)));
            };
            menu.Items.Add(pruneItem);
        }

        menu.Items.Add(new Separator());

        // Tab merge / detach & Page assignment
        try
        {
            var cfgReq = _messenger.Send(new GetConfigRequestMessage());
            if (cfgReq.HasReceivedResponse)
            {
                var cfg = cfgReq.Response;
                var otherFences = cfg.Fences.Where(f => !f.Id.Equals(_vm.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                if (otherFences.Count > 0)
                {
                    var mergeMenu = new MenuItem { Header = Strings.FenceMenu_MergeIntoTab };
                    foreach (var other in otherFences)
                    {
                        var targetId = other.Id;
                        var mItem = new MenuItem { Header = other.Title };
                        mItem.Click += (_, _) => _messenger.Send(new MergeFenceAsTabMessage(_vm.Id, targetId));
                        mergeMenu.Items.Add(mItem);
                    }
                    menu.Items.Add(mergeMenu);
                }

                if (_vm.HasTabs)
                {
                    var detachItem = new MenuItem { Header = Strings.FenceMenu_DetachTab };
                    detachItem.Click += (_, _) => _messenger.Send(new DetachFenceTabMessage(_vm.Id, _vm.ActiveTabIndex));
                    menu.Items.Add(detachItem);
                }

                if (cfg.PageCount > 1)
                {
                    var pageMenu = new MenuItem { Header = Strings.FenceMenu_MoveToPage };
                    for (var p = 0; p < cfg.PageCount; p++)
                    {
                        var pageIdx = p;
                        var pItem = new MenuItem
                        {
                            Header = string.Format(Strings.Fence_PageLabelFormat, p + 1),
                            IsCheckable = true,
                            IsChecked = _vm.PageIndex == pageIdx
                        };
                        pItem.Click += (_, _) => _vm.PageIndex = pageIdx;
                        pageMenu.Items.Add(pItem);
                    }
                    menu.Items.Add(pageMenu);
                }
            }
        }
        catch
        {
            // Ignore when messenger has no config handler
        }

        menu.Items.Add(new Separator());

        var deleteItem = new MenuItem { Header = Strings.FenceMenu_DeleteFence };
        deleteItem.Click += (_, _) => _messenger.Send(new FenceDeleteRequestedMessage(_vm.Id));
        menu.Items.Add(deleteItem);

        menu.PlacementTarget = HeaderBar;
        menu.IsOpen = true;
    }

    private void AddSortOption(MenuItem parent, string label, FenceSortMode mode)
    {
        var item = new MenuItem
        {
            Header = label,
            IsCheckable = true,
            IsChecked = _vm.SortMode == mode
        };
        item.Click += (_, _) => _vm.SortMode = mode;
        parent.Items.Add(item);
    }

    private void AddEdgeDockOption(MenuItem parent, string label, EdgeDockSide side)
    {
        var item = new MenuItem
        {
            Header = label,
            IsCheckable = true,
            IsChecked = (side == EdgeDockSide.None && !_vm.EdgeAutoHideEnabled)
                        || (_vm.EdgeAutoHideEnabled && _vm.EdgeDockSide == side)
        };
        item.Click += (_, _) =>
        {
            _vm.EdgeDockSide = side;
            _vm.EdgeAutoHideEnabled = side != EdgeDockSide.None;
            ApplyEdgeDockState();
        };
        parent.Items.Add(item);
    }

    private void AddViewModeOption(MenuItem parent, string label, FenceViewMode mode)
    {
        var item = new MenuItem
        {
            Header = label,
            IsCheckable = true,
            IsChecked = _vm.ViewMode == mode
        };
        item.Click += (_, _) => _vm.ViewMode = mode;
        parent.Items.Add(item);
    }

    public void BeginRename()
    {
        _vm.IsRenaming = true;
        RenameBox.Text = _vm.Title;
        _ = Dispatcher.BeginInvoke(() =>
        {
            RenameBox.Focus();
            RenameBox.SelectAll();
        });
    }

    private void CommitRename()
    {
        if (!_vm.IsRenaming)
            return;

        _vm.Title = RenameBox.Text;
        _vm.IsRenaming = false;
    }

    private void RenameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitRename();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _vm.IsRenaming = false;
            e.Handled = true;
        }
    }

    private void RenameBox_LostFocus(object sender, RoutedEventArgs e) => CommitRename();

    private void ItemTile_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FenceItemViewModel item })
            return;

        Focus();

        if (e.ClickCount == 2)
        {
            if (_vm.IsPortal && item.IsDirectory && _vm.NavigateIntoPortalFolder(item.FullPath))
            {
                _itemDragCandidate = null;
                _pendingSingleSelectOnMouseUp = false;
                e.Handled = true;
                return;
            }

            item.Open();
            _itemDragCandidate = null;
            _pendingSingleSelectOnMouseUp = false;
            e.Handled = true;
            return;
        }

        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _vm.ToggleSelection(item);
            _pendingSingleSelectOnMouseUp = false;
        }
        else if ((mods & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            _vm.SelectRangeTo(item);
            _pendingSingleSelectOnMouseUp = false;
        }
        else
        {
            if (item.IsSelected && _vm.GetSelectedItems().Count > 1)
            {
                _pendingSingleSelectOnMouseUp = true;
            }
            else
            {
                _vm.SelectSingle(item);
                _pendingSingleSelectOnMouseUp = false;
            }
        }

        _itemDragStart = e.GetPosition(this);
        _itemDragCandidate = item;
        e.Handled = true;
    }

    private void ItemTile_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingSingleSelectOnMouseUp && sender is FrameworkElement { DataContext: FenceItemViewModel item })
        {
            _vm.SelectSingle(item);
        }
        _pendingSingleSelectOnMouseUp = false;
        _itemDragCandidate = null;
    }

    private void ItemTile_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_itemDragCandidate is null || e.LeftButton != MouseButtonState.Pressed)
            return;

        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _itemDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _itemDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var draggedPrimary = _itemDragCandidate;
        _itemDragCandidate = null;
        _pendingSingleSelectOnMouseUp = false;

        var selected = _vm.GetSelectedItems();
        if (!selected.Contains(draggedPrimary))
            selected = [draggedPrimary];

        var allPaths = selected.Select(i => i.FullPath).ToArray();
        var filePaths = allPaths.Where(p => !SystemShellIcons.IsShellVirtualPath(p)).ToArray();
        var sourceKind = _vm.Kind;
        var isVirtualFence = sourceKind == FenceKind.Virtual;

        var data = new System.Windows.DataObject();
        data.SetData(DragSourceItemPathsFormat, allPaths);
        if (filePaths.Length > 0)
            data.SetData(System.Windows.DataFormats.FileDrop, filePaths);

        if (isVirtualFence)
        {
            data.SetData(DragSourceFenceFormat, _vm.Id);
            data.SetData(DragSourceItemPathFormat, draggedPrimary.FullPath);
        }

        // Intercept drops onto the native Windows desktop before OLE invokes Explorer's IDropTarget::Drop.
        // Concertante's native IDropTarget proxy in explorer.exe also intercepts FishZeta.SourceFenceId
        // drops directly; this QueryContinueDrag guard additionally protects non-hooked fallback sessions
        // and distinguishes Escape cancellation from an actual desktop drop.
        var droppedOnDesktop = false;
        var cancelledByEscape = false;
        System.Drawing.Point desktopDropPoint = default;
        void OnQueryContinueDrag(object _, System.Windows.QueryContinueDragEventArgs args)
        {
            if (args.EscapePressed)
            {
                cancelledByEscape = true;
                return;
            }

            // WPF initializes QueryContinueDragEventArgs.Action to Continue and only promotes it to Drop
            // in its default handler AFTER custom handlers run; inspect KeyStates to detect button release.
            if (!IsDragDropRelease(args.EscapePressed, args.KeyStates))
                return;

            if (PInvoke.GetCursorPos(out var pt)
                && ShouldInterceptDesktopDrop(
                    sourceKind,
                    args.EscapePressed,
                    args.KeyStates,
                    DesktopHostHelper.IsPointOnDesktopWindow(pt.X, pt.Y),
                    filePaths))
            {
                droppedOnDesktop = true;
                desktopDropPoint = pt;
                args.Action = System.Windows.DragAction.Cancel;
                args.Handled = true;
            }
        }

        DragDrop.AddQueryContinueDragHandler(this, OnQueryContinueDrag);
        System.Windows.DragDropEffects result;
        try
        {
            result = DragDrop.DoDragDrop(this, data, System.Windows.DragDropEffects.Move | System.Windows.DragDropEffects.Copy);
        }
        finally
        {
            DragDrop.RemoveQueryContinueDragHandler(this, OnQueryContinueDrag);
        }

        // If dragged out onto native Windows desktop surface, remove from this fence
        // and let Concertante restore the icon onto the native desktop at cursor drop position.
        if (isVirtualFence && !cancelledByEscape)
        {
            var shouldRemove = droppedOnDesktop;
            var dropPt = desktopDropPoint;
            if (!shouldRemove
                && result == System.Windows.DragDropEffects.None
                && PInvoke.GetCursorPos(out var currentPt)
                && DesktopHostHelper.IsPointOnDesktopWindow(currentPt.X, currentPt.Y))
            {
                shouldRemove = true;
                dropPt = currentPt;
            }

            if (shouldRemove)
            {
                var pathSet = new HashSet<string>(allPaths, StringComparer.OrdinalIgnoreCase);
                if (_vm.Items.Any(i => pathSet.Contains(i.FullPath)))
                {
                    _messenger.Send(new RemoveItemsFromFenceMessage(_vm.Id, allPaths, dropPt.X, dropPt.Y));
                }
                return;
            }
        }

        // If Explorer moved a physical file away from Desktop during external drag, prune vanished items from this fence.
        if (result == System.Windows.DragDropEffects.Move && isVirtualFence && filePaths.Length > 0)
        {
            var vanished = filePaths.Where(p => !File.Exists(p) && !Directory.Exists(p)).ToArray();
            if (vanished.Length > 0)
                _messenger.Send(new RemoveItemsFromFenceMessage(_vm.Id, vanished));
        }
    }

    internal static bool IsDragDropRelease(bool escapePressed, System.Windows.DragDropKeyStates keyStates)
    {
        if (escapePressed)
            return false;

        const System.Windows.DragDropKeyStates mouseButtons =
            System.Windows.DragDropKeyStates.LeftMouseButton
            | System.Windows.DragDropKeyStates.RightMouseButton
            | System.Windows.DragDropKeyStates.MiddleMouseButton;
        return (keyStates & mouseButtons) == 0;
    }

    internal static bool ShouldInterceptDesktopDrop(
        FenceKind sourceKind,
        bool escapePressed,
        System.Windows.DragDropKeyStates keyStates,
        bool isPointOnDesktop,
        IReadOnlyList<string> filePaths,
        IReadOnlyList<string>? desktopDirs = null)
    {
        if (!IsDragDropRelease(escapePressed, keyStates) || !isPointOnDesktop)
            return false;

        if (sourceKind == FenceKind.Virtual)
            return true;

        if ((keyStates & System.Windows.DragDropKeyStates.ControlKey) == 0 && filePaths.Count > 0)
        {
            var dirs = DesktopPathHelper.GetDesktopDirectories(desktopDirs);
            if (dirs.Count > 0 && filePaths.All(p => DesktopPathHelper.IsDirectChildOfAny(p, dirs)))
                return true;
        }

        return false;
    }

    private void ItemTile_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!_vm.IsPortal &&
            sender is FrameworkElement { DataContext: FenceItemViewModel targetItem } &&
            e.Data.GetDataPresent(DragSourceFenceFormat) &&
            e.Data.GetData(DragSourceFenceFormat) is string sourceFenceId &&
            string.Equals(sourceFenceId, _vm.Id, StringComparison.OrdinalIgnoreCase) &&
            e.Data.GetDataPresent(DragSourceItemPathFormat) &&
            e.Data.GetData(DragSourceItemPathFormat) is string sourcePath)
        {
            var sourceItem = _vm.Items.FirstOrDefault(i => i.FullPath.Equals(sourcePath, StringComparison.OrdinalIgnoreCase));
            if (sourceItem is not null && !ReferenceEquals(sourceItem, targetItem))
            {
                var beforePositions = SystemParameters.ClientAreaAnimation ? CaptureRealizedItemPositions() : null;
                _vm.ReorderItem(sourceItem, targetItem);
                if (beforePositions is { Count: > 0 })
                    AnimateReorderFlip(beforePositions);
                _vm.IsDragOver = false;
                e.Handled = true;
            }
        }
    }

    private Dictionary<FenceItemViewModel, System.Windows.Point> CaptureRealizedItemPositions()
    {
        var positions = new Dictionary<FenceItemViewModel, System.Windows.Point>();
        var gen = ItemsList.ItemContainerGenerator;
        var count = ItemsList.Items.Count;
        for (var i = 0; i < count; i++)
        {
            if (gen.ContainerFromIndex(i) is FrameworkElement container
                && container.DataContext is FenceItemViewModel item
                && container.IsVisible)
            {
                if (container.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
                {
                    tt.BeginAnimation(TranslateTransform.XProperty, null);
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                    tt.X = 0.0;
                    tt.Y = 0.0;
                }
                positions[item] = container.TranslatePoint(new System.Windows.Point(0, 0), ItemsList);
            }
        }
        return positions;
    }

    private void AnimateReorderFlip(Dictionary<FenceItemViewModel, System.Windows.Point> beforePositions)
    {
        ItemsList.UpdateLayout();

        var duration = TimeSpan.FromMilliseconds(FluentMotion.SpatialDurationMs);
        var gen = ItemsList.ItemContainerGenerator;
        var count = ItemsList.Items.Count;
        for (var i = 0; i < count; i++)
        {
            if (gen.ContainerFromIndex(i) is not FrameworkElement container
                || container.DataContext is not FenceItemViewModel item
                || !beforePositions.TryGetValue(item, out var oldPos))
            {
                continue;
            }

            var newPos = container.TranslatePoint(new System.Windows.Point(0, 0), ItemsList);
            var dx = oldPos.X - newPos.X;
            var dy = oldPos.Y - newPos.Y;
            if (Math.Abs(dx) <= 0.5 && Math.Abs(dy) <= 0.5)
                continue;

            var tt = FluentMotion.EnsureMutableTranslateTransform(container);
            if (Math.Abs(dx) > 0.5)
            {
                tt.BeginAnimation(
                    TranslateTransform.XProperty,
                    new DoubleAnimation(dx, 0.0, duration)
                    {
                        EasingFunction = FluentMotion.StandardEaseOut,
                        FillBehavior = FillBehavior.Stop
                    });
            }

            if (Math.Abs(dy) > 0.5)
            {
                tt.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(dy, 0.0, duration)
                    {
                        EasingFunction = FluentMotion.StandardEaseOut,
                        FillBehavior = FillBehavior.Stop
                    });
            }
        }
    }

    private void ItemTile_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FenceItemViewModel item })
            return;

        if (!item.IsSelected)
            _vm.SelectSingle(item);

        var selected = _vm.GetSelectedItems();
        if (selected.Count == 0)
            selected = [item];

        var paths = selected.Select(i => i.FullPath).ToList();

        var menu = new ContextMenu();

        var openItem = new MenuItem { Header = selected.Count > 1 ? string.Format(Strings.ItemMenu_OpenMultiFormat, selected.Count) : Strings.ItemMenu_OpenSingle };
        openItem.Click += (_, _) =>
        {
            foreach (var target in selected)
                target.Open();
        };
        menu.Items.Add(openItem);

        if (selected.Count == 1 && SystemShellIcons.IsRecycleBin(item.FullPath))
        {
            var emptyBin = new MenuItem { Header = Strings.ItemMenu_EmptyRecycleBin };
            emptyBin.Click += (_, _) =>
            {
                SystemShellIcons.EmptyRecycleBin(new WindowInteropHelper(this).Handle);
                _vm.ReloadItemsAsync().SafeFireAndForget(_logger, "ReloadAfterEmptyRecycleBin");
            };
            menu.Items.Add(emptyBin);
        }

        if (selected.Count == 1 && !item.IsShellVirtual)
        {
            var previewItem = new MenuItem { Header = Strings.Fence_ContextQuickPreview };
            previewItem.Click += (_, _) => _messenger.Send(new QuickPreviewRequestedMessage(item.FullPath));
            menu.Items.Add(previewItem);

            var openLoc = new MenuItem { Header = Strings.ItemMenu_OpenLocation };
            openLoc.Click += (_, _) => item.OpenLocation();
            menu.Items.Add(openLoc);

            var copyPath = new MenuItem { Header = Strings.ItemMenu_CopyPath };
            copyPath.Click += (_, _) => item.CopyPath();
            menu.Items.Add(copyPath);

            var propsItem = new MenuItem { Header = Strings.ItemMenu_Properties };
            propsItem.Click += (_, _) => item.ShowProperties(new WindowInteropHelper(this).Handle);
            menu.Items.Add(propsItem);
        }

        menu.Items.Add(new Separator());

        var nativeMenu = new MenuItem { Header = Strings.ItemMenu_NativeMenu };
        nativeMenu.Click += (_, _) =>
        {
            ShellContextMenuHelper.ShowForItems(this, paths, _logger);
            _ = Dispatcher.BeginInvoke(() => _vm.ReloadItemsAsync().SafeFireAndForget(_logger, "ReloadAfterNativeMenu"));
        };
        menu.Items.Add(nativeMenu);

        menu.Items.Add(new Separator());

        if (_vm.IsPortal)
        {
            var copyItem = new MenuItem { Header = Strings.Fence_ContextCopy };
            copyItem.Click += (_, _) => CopyPortalSelectionToClipboard(isCut: false);
            menu.Items.Add(copyItem);

            var cutItem = new MenuItem { Header = Strings.Fence_ContextCut };
            cutItem.Click += (_, _) => CopyPortalSelectionToClipboard(isCut: true);
            menu.Items.Add(cutItem);

            if (selected.Count == 1 && !item.IsShellVirtual)
            {
                var renameFileItem = new MenuItem { Header = Strings.Fence_ContextRenameFile };
                renameFileItem.Click += (_, _) => PromptRenamePortalFile(item);
                menu.Items.Add(renameFileItem);
            }

            var deleteFile = new MenuItem { Header = selected.Count > 1 ? string.Format(Strings.ItemMenu_PortalDeleteMultiFormat, selected.Count) : Strings.ItemMenu_PortalDeleteSingle };
            deleteFile.Click += (_, _) => ConfirmAndRemoveItems(selected, sendToRecycleBin: true);
            menu.Items.Add(deleteFile);
        }
        else if (_vm.IsSmartQuery)
        {
            var deletable = selected.Where(s => !s.IsShellVirtual).ToList();
            if (deletable.Count > 0)
            {
                var recycleItem = new MenuItem { Header = deletable.Count > 1 ? string.Format(Strings.ItemMenu_RecycleOriginalMultiFormat, deletable.Count) : Strings.ItemMenu_RecycleOriginalSingle };
                recycleItem.Click += (_, _) => ConfirmAndRemoveItems(deletable, sendToRecycleBin: true);
                menu.Items.Add(recycleItem);
            }
        }
        else
        {
            if (selected.Count == 1)
            {
                var renameAliasItem = new MenuItem { Header = Strings.ItemMenu_RenameAlias };
                renameAliasItem.Click += (_, _) => PromptRenameDisplayName(item);
                menu.Items.Add(renameAliasItem);
            }

            // Move selected items directly to another virtual fence
            try
            {
                var vfReq = _messenger.Send(new GetVirtualFencesRequestMessage());
                if (vfReq.HasReceivedResponse)
                {
                    var others = vfReq.Response
                        .Where(f => !f.Id.Equals(_vm.Id, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (others.Count > 0)
                    {
                        var moveMenu = new MenuItem { Header = Strings.Fence_ContextMoveToFence };
                        foreach (var other in others)
                        {
                            var targetId = other.Id;
                            var moveTarget = new MenuItem { Header = other.Title };
                            moveTarget.Click += (_, _) =>
                            {
                                _messenger.Send(new MoveItemsToFenceMessage(targetId, paths));
                                _vm.RemoveItemsAsync(selected, sendToRecycleBin: false).SafeFireAndForget(_logger, "MoveItemsToOtherFence");
                            };
                            moveMenu.Items.Add(moveTarget);
                        }
                        menu.Items.Add(moveMenu);
                    }
                }
            }
            catch { }

            var removeItem = new MenuItem { Header = selected.Count > 1 ? string.Format(Strings.ItemMenu_RemoveFromFenceMultiFormat, selected.Count) : Strings.ItemMenu_RemoveFromFenceSingle };
            removeItem.Click += (_, _) => _vm.RemoveItemsAsync(selected, sendToRecycleBin: false).SafeFireAndForget(_logger, "RemoveItems");
            menu.Items.Add(removeItem);

            var deletable = selected.Where(s => !s.IsShellVirtual).ToList();
            if (deletable.Count > 0)
            {
                var recycleItem = new MenuItem { Header = deletable.Count > 1 ? string.Format(Strings.ItemMenu_RecycleOriginalMultiFormat, deletable.Count) : Strings.ItemMenu_RecycleOriginalSingle };
                recycleItem.Click += (_, _) => ConfirmAndRemoveItems(deletable, sendToRecycleBin: true);
                menu.Items.Add(recycleItem);
            }
        }

        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ConfirmAndRemoveItems(List<FenceItemViewModel> selected, bool sendToRecycleBin)
    {
        if (sendToRecycleBin)
        {
            var prompt = selected.Count == 1
                ? string.Format(Strings.ItemMenu_ConfirmRecycleSingleFormat, selected[0].DisplayName)
                : string.Format(Strings.ItemMenu_ConfirmRecycleMultiFormat, selected.Count);

            var confirm = FluentMessageBox.Show(prompt, Strings.App_Name, MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        _vm.RemoveItemsAsync(selected, sendToRecycleBin: sendToRecycleBin).SafeFireAndForget(_logger, "RemoveItemsConfirm");
    }

    private static bool CanAcceptDrop(System.Windows.IDataObject data)
        => data.GetDataPresent(DragSourceItemPathsFormat) ||
           data.GetDataPresent(System.Windows.DataFormats.FileDrop);

    private void ItemTile_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FenceItemViewModel item })
            item.RequestShortcutTargetResolution();
    }

    private void Window_DragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (!_vm.IsSmartQuery && CanAcceptDrop(e.Data))
        {
            _vm.IsDragOver = true;
            e.Effects = e.Data.GetDataPresent(DragSourceFenceFormat)
                ? System.Windows.DragDropEffects.Move
                : System.Windows.DragDropEffects.Copy;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = !_vm.IsSmartQuery && CanAcceptDrop(e.Data)
            ? (e.Data.GetDataPresent(DragSourceFenceFormat)
                ? System.Windows.DragDropEffects.Move
                : System.Windows.DragDropEffects.Copy)
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        _vm.IsDragOver = false;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        _vm.IsDragOver = false;

        string[]? paths = null;
        if (e.Data.GetDataPresent(DragSourceItemPathsFormat))
            paths = e.Data.GetData(DragSourceItemPathsFormat) as string[];
        else if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            paths = e.Data.GetData(System.Windows.DataFormats.FileDrop) as string[];

        if (paths is null || paths.Length == 0)
            return;

        var sourceFenceId = e.Data.GetDataPresent(DragSourceFenceFormat)
            ? e.Data.GetData(DragSourceFenceFormat) as string
            : null;

        if (string.Equals(sourceFenceId, _vm.Id, StringComparison.OrdinalIgnoreCase))
            return;

        e.Handled = true;
        CompleteDropAsync(paths, sourceFenceId).SafeFireAndForget(_logger, "FenceDrop");
    }

    private async Task CompleteDropAsync(string[] paths, string? sourceFenceId)
    {
        try
        {
            var succeededSources = await _vm.AddPathsWithSucceededSourcesAsync(paths);
            if (succeededSources.Count > 0 && !string.IsNullOrEmpty(sourceFenceId))
            {
                _messenger.Send(new RemoveItemsFromFenceMessage(sourceFenceId, succeededSources));
            }
        }
        catch (Exception ex)
        {
            LogMessages.LogFileOperationFailed(_logger, ex, "CompleteDrop", paths[0]);
        }
    }

    private void OpenFilterBar()
    {
        if (_vm.IsRolledUp)
            _vm.IsRolledUp = false;

        FilterBar.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(() =>
        {
            FilterBox.Focus();
            FilterBox.SelectAll();
        });
    }

    private void CloseFilterBar()
    {
        _filterDebounceTimer.Stop();
        FilterBox.Text = string.Empty;
        _vm.FilterText = string.Empty;
        FilterBar.Visibility = Visibility.Collapsed;
        Focus();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(FilterBox.Text))
        {
            _filterDebounceTimer.Stop();
            _vm.FilterText = string.Empty;
            return;
        }

        _filterDebounceTimer.Stop();
        _filterDebounceTimer.Start();
    }

    private void FilterBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseFilterBar();
            e.Handled = true;
        }
    }

    private void ClearFilterButton_Click(object sender, RoutedEventArgs e) => CloseFilterBar();

    private void CreatePortalItem(bool isDirectory)
    {
        var dir = _vm.ActivePortalPath;
        if (!_vm.IsPortal || string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;

        var defaultName = isDirectory ? "New Folder" : "New Text Document.txt";
        var name = PromptSimpleInput(
            isDirectory ? Strings.Fence_ContextNewFolder : Strings.Fence_ContextNewTextFile,
            defaultName,
            allowReset: false,
            out _);
        if (string.IsNullOrWhiteSpace(name))
            return;

        var invalid = Path.GetInvalidFileNameChars();
        if (name.IndexOfAny(invalid) >= 0)
            return;

        try
        {
            var dest = FileOperationHelper.GetUniquePath(dir, name.Trim(), isDirectory);
            if (isDirectory)
                Directory.CreateDirectory(dest);
            else
                File.WriteAllText(dest, string.Empty);

            _vm.ReloadItemsAsync().SafeFireAndForget(_logger, "PortalCreateItem");
        }
        catch (Exception ex)
        {
            LogMessages.LogFileOperationFailed(_logger, ex, "CreatePortalItem", dir);
        }
    }

    private void PromptRenamePortalFile(FenceItemViewModel item)
    {
        var dir = Path.GetDirectoryName(FileOperationHelper.TrimTrailingSeparators(item.FullPath));
        if (string.IsNullOrWhiteSpace(dir))
            return;

        var currentName = Path.GetFileName(FileOperationHelper.TrimTrailingSeparators(item.FullPath));
        var nextName = PromptSimpleInput(Strings.Fence_ContextRenameFile, currentName, allowReset: false, out _);
        if (string.IsNullOrWhiteSpace(nextName) || string.Equals(nextName.Trim(), currentName, StringComparison.Ordinal))
            return;

        var trimmed = nextName.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return;

        var dest = Path.Combine(dir, trimmed);
        try
        {
            if (item.IsDirectory)
                Directory.Move(item.FullPath, dest);
            else
                File.Move(item.FullPath, dest);

            _vm.ReloadItemsAsync().SafeFireAndForget(_logger, "PortalRenameFile");
        }
        catch (Exception ex)
        {
            LogMessages.LogFileOperationFailed(_logger, ex, "RenamePortalFile", item.FullPath);
        }
    }

    private void PromptPortalExtensionFilter()
    {
        var input = PromptSimpleInput(
            Strings.Fence_ContextPortalFilter,
            _vm.PortalExtensionFilter,
            allowReset: true,
            out var resetRequested,
            promptHint: ".png;.jpg;.pdf");
        if (resetRequested)
            _vm.PortalExtensionFilter = string.Empty;
        else if (input is not null)
            _vm.PortalExtensionFilter = input;
    }

    private void CopyPortalSelectionToClipboard(bool isCut)
    {
        var selected = _vm.GetSelectedItems().Where(i => !i.IsShellVirtual).Select(i => i.FullPath).ToList();
        if (selected.Count == 0)
            return;

        try
        {
            var data = new System.Windows.DataObject();
            var dropList = new System.Collections.Specialized.StringCollection();
            foreach (var p in selected)
                dropList.Add(p);
            data.SetFileDropList(dropList);
            var effectBytes = BitConverter.GetBytes(isCut ? 2 : 5); // DROPEFFECT_MOVE : DROPEFFECT_COPY | DROPEFFECT_LINK
            data.SetData("Preferred DropEffect", new MemoryStream(effectBytes));
            System.Windows.Clipboard.SetDataObject(data, copy: true);
        }
        catch
        {
            // Ignore clipboard contention
        }
    }

    private async Task PasteClipboardIntoPortalAsync()
    {
        var dir = _vm.ActivePortalPath;
        if (!_vm.IsPortal || string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;

        List<string> sources = [];
        var isCut = false;
        try
        {
            if (!System.Windows.Clipboard.ContainsFileDropList())
                return;

            var list = System.Windows.Clipboard.GetFileDropList();
            foreach (var p in list)
            {
                if (!string.IsNullOrWhiteSpace(p))
                    sources.Add(p);
            }

            if (System.Windows.Clipboard.GetDataObject()?.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
            {
                var buf = ms.ToArray();
                isCut = (BitConverter.ToInt32(buf, 0) & 2) != 0;
            }
        }
        catch
        {
            return;
        }

        if (sources.Count == 0)
            return;

        var copied = await FileOperationHelper.CopyEntriesWithMappingAsync(
            sources,
            dir,
            p => SystemShellIcons.IsShellVirtualPath(p) || AutoRuleEngine.ShouldIgnore(p),
            _logger);

        if (isCut && copied.Count > 0)
        {
            var toDelete = copied.Select(c => c.Source).ToList();
            await FileOperationHelper.DeleteToRecycleBinAsync(toDelete, _logger);
        }

        if (copied.Count > 0)
            await _vm.ReloadItemsAsync();
    }

    private void PromptRenameDisplayName(FenceItemViewModel item)
    {
        var result = PromptSimpleInput(
            Strings.RenameAlias_DialogTitle,
            item.DisplayName,
            allowReset: true,
            out var resetRequested,
            promptHint: Strings.RenameAlias_Prompt);

        if (resetRequested)
            _vm.RenameItemDisplayName(item, null);
        else if (result is not null)
            _vm.RenameItemDisplayName(item, result);
    }

    private string? PromptSimpleInput(
        string title,
        string initialValue,
        bool allowReset,
        out bool resetRequested,
        string? promptHint = null)
    {
        resetRequested = false;
        var inputBox = new System.Windows.Controls.TextBox
        {
            Text = initialValue ?? string.Empty,
            Style = (Style)FindResource("FluentTextBoxStyle"),
            Margin = new Thickness(0, 8, 0, 16)
        };

        var dialog = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            FontSize = 12.5,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 36,
            CornerRadius = new CornerRadius(8),
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });
        System.Windows.Media.TextOptions.SetTextFormattingMode(dialog, System.Windows.Media.TextFormattingMode.Display);
        System.Windows.Media.TextOptions.SetTextRenderingMode(dialog, System.Windows.Media.TextRenderingMode.ClearType);
        dialog.SetResourceReference(BackgroundProperty, "SurfaceWindowBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        dialog.SourceInitialized += (_, _) => DesktopHostHelper.ApplyFluentDialogBackdrop(dialog);

        var resetBtn = new System.Windows.Controls.Button
        {
            Content = Strings.RenameAlias_ResetDefault,
            Style = (Style)FindResource("FluentSecondaryButtonStyle"),
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = allowReset ? Visibility.Visible : Visibility.Collapsed
        };
        var cancelBtn = new System.Windows.Controls.Button
        {
            Content = Strings.Common_Cancel,
            Width = 76,
            Style = (Style)FindResource("FluentSecondaryButtonStyle"),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var okBtn = new System.Windows.Controls.Button
        {
            Content = Strings.Common_Ok,
            Width = 82,
            Style = (Style)FindResource("FluentPrimaryButtonStyle"),
            IsDefault = true
        };

        var localReset = false;
        resetBtn.Click += (_, _) => { localReset = true; dialog.DialogResult = true; };
        okBtn.Click += (_, _) => dialog.DialogResult = true;

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        buttons.Children.Add(resetBtn);
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);

        var outer = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
        outer.SetResourceReference(Border.BorderBrushProperty, "OuterRimBorderBrush");

        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 18) };
        var titleBlock = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        root.Children.Add(titleBlock);
        if (!string.IsNullOrWhiteSpace(promptHint))
        {
            var promptBlock = new TextBlock { Text = promptHint, FontSize = 12 };
            promptBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            root.Children.Add(promptBlock);
        }
        root.Children.Add(inputBox);
        root.Children.Add(buttons);
        outer.Child = root;
        dialog.Content = outer;
        dialog.Loaded += (_, _) => { inputBox.Focus(); inputBox.SelectAll(); };

        if (dialog.ShowDialog() == true)
        {
            resetRequested = localReset;
            return inputBox.Text;
        }
        return null;
    }

    private DispatcherTimer? _edgeRevealTimer;
    private DispatcherTimer? _edgeCollapseTimer;
    private bool _isEdgeCollapsed;
    private bool _isPeekOverlayActive;

    private void EnsureEdgeTimers()
    {
        _edgeRevealTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(140),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                _edgeRevealTimer?.Stop();
                if (_vm.IsEdgeDocked && _isEdgeCollapsed && IsMouseOver)
                    ExpandFromEdgeDock(animate: true);
            },
            Dispatcher);

        _edgeCollapseTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(360),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                _edgeCollapseTimer?.Stop();
                if (_vm.IsEdgeDocked && !_isEdgeCollapsed && !IsMouseOver && !_isPeekOverlayActive && !_isDraggingWindow && !_isResizingWindow && !_vm.IsRenaming)
                    CollapseToEdgeDock();
            },
            Dispatcher);
    }

    private RectBox GetCurrentMonitorWorkAreaForEdgeDock()
    {
        var dpi = GetDpiScale();
        var centerScreenX = (int)Math.Round((_vm.Model.X + _vm.Model.Width / 2.0) * dpi.X);
        var centerScreenY = (int)Math.Round((_vm.Model.Y + _vm.Model.Height / 2.0) * dpi.Y);
        var (_, workArea) = MonitorHelper.GetMonitorBoundsAndWorkAreaInWindowDips(centerScreenX, centerScreenY, dpi.X, dpi.Y);
        return workArea;
    }

    private void ApplyWindowGeometryWithoutMutatingModel(RectBox rect)
    {
        _vm.SuppressModelBoundsSync = true;
        try
        {
            SetCurrentValue(LeftProperty, rect.X);
            SetCurrentValue(TopProperty, rect.Y);
            SetCurrentValue(WidthProperty, rect.Width);
            SetCurrentValue(HeightProperty, rect.Height);
        }
        finally
        {
            _vm.SuppressModelBoundsSync = false;
        }
    }

    internal void ApplyEdgeDockState()
    {
        if (!_vm.IsEdgeDocked)
        {
            _edgeRevealTimer?.Stop();
            _edgeCollapseTimer?.Stop();
            _isEdgeCollapsed = false;
            EdgeDockStripOverlay.Visibility = Visibility.Collapsed;
            ContentHostGrid.Visibility = Visibility.Visible;
            if (!_isPeekOverlayActive)
            {
                Topmost = false;
                var restored = new RectBox(
                    _vm.Model.X,
                    _vm.Model.Y,
                    _vm.Model.Width,
                    _vm.IsRolledUp ? FenceViewModel.HeaderHeight : _vm.Model.ExpandedHeight);
                ApplyWindowGeometryWithoutMutatingModel(restored);
                DesktopHostHelper.SendToFenceLayer(new WindowInteropHelper(this).Handle);
            }
            UpdateResizeHandles();
            UpdateInactiveFade(isActive: IsMouseOver);
            return;
        }

        if (_isPeekOverlayActive || IsMouseOver)
            ExpandFromEdgeDock(animate: false);
        else
            CollapseToEdgeDock();
    }

    private void CollapseToEdgeDock()
    {
        if (!_vm.IsEdgeDocked)
            return;

        _isEdgeCollapsed = true;
        var wa = GetCurrentMonitorWorkAreaForEdgeDock();
        var expanded = new RectBox(_vm.Model.X, _vm.Model.Y, _vm.Model.Width, Math.Max(FenceViewModel.MinExpandedHeight, _vm.Model.ExpandedHeight));
        var strip = EdgeAutoHideLayout.ComputeCollapsedStripRect(expanded, wa, _vm.EdgeDockSide);

        Topmost = true;
        ContentHostGrid.Visibility = Visibility.Collapsed;
        EdgeDockStripOverlay.Visibility = Visibility.Visible;
        ApplyWindowGeometryWithoutMutatingModel(strip);
        UpdateResizeHandles();
        BeginAnimation(OpacityProperty, null);
        Opacity = 1.0;
    }

    private void ExpandFromEdgeDock(bool animate)
    {
        if (!_vm.IsEdgeDocked)
            return;

        _isEdgeCollapsed = false;
        var wa = GetCurrentMonitorWorkAreaForEdgeDock();
        var expanded = new RectBox(_vm.Model.X, _vm.Model.Y, _vm.Model.Width, Math.Max(FenceViewModel.MinExpandedHeight, _vm.Model.ExpandedHeight));
        var drawer = EdgeAutoHideLayout.ComputeExpandedDrawerRect(expanded, wa, _vm.EdgeDockSide);

        Topmost = true;
        EdgeDockStripOverlay.Visibility = Visibility.Collapsed;
        ContentHostGrid.Visibility = Visibility.Visible;
        ApplyWindowGeometryWithoutMutatingModel(drawer);
        UpdateContentClip();
        UpdateResizeHandles();

        if (animate)
            FluentMotion.FadeIn(ContentHostGrid, fromOpacity: 0.35, durationMs: FluentMotion.FastDurationMs);
    }

    private void UpdateInactiveFade(bool isActive)
    {
        if (_isEdgeCollapsed || _isPeekOverlayActive || !_vm.FadeWhenInactive)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            return;
        }

        var target = (isActive || _isDraggingWindow || _isResizingWindow)
            ? 1.0
            : Math.Clamp(_vm.InactiveOpacity, 0.1, 0.95);

        FluentMotion.AnimateOpacity(this, target, FluentMotion.SpatialDurationMs);
    }

    public void SetPeekOverlayMode(bool enabled)
    {
        _isPeekOverlayActive = enabled;
        if (_vm.IsEdgeDocked)
        {
            if (enabled)
            {
                ExpandFromEdgeDock(animate: true);
                Activate();
            }
            else
            {
                CollapseToEdgeDock();
            }
            return;
        }

        Topmost = enabled;
        if (enabled)
        {
            UpdateInactiveFade(isActive: true);
            if (_vm.IsRolledUp)
                _vm.IsPeekExpanded = true;
            Activate();
        }
        else
        {
            if (_vm.IsPeekExpanded)
                _vm.IsPeekExpanded = false;
            DesktopHostHelper.SendToFenceLayer(new WindowInteropHelper(this).Handle);
            UpdateInactiveFade(isActive: IsMouseOver);
        }
    }

    private System.Windows.Point GetDpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            var m = source.CompositionTarget.TransformToDevice;
            return new System.Windows.Point(m.M11, m.M22);
        }
        return new System.Windows.Point(1, 1);
    }
}
