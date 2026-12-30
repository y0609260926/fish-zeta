using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.EngineRender.ViewModels;

namespace Fish.Precursor.EngineRender.Views;

public partial class WidgetWindow : Window
{
    private readonly WidgetViewModelBase _vm;
    private readonly IWidgetHostContext _host;

    private bool _isDragging;
    private bool _isResizing;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private Point _lastDragDpiScale = new(1, 1);

    private MenuItem? _compactSizeMenuItem;
    private MenuItem? _standardSizeMenuItem;
    private MenuItem? _expandedSizeMenuItem;
    private MenuItem? _autoScaleMenuItem;
    private readonly List<(int Percent, MenuItem Item)> _scalePresetMenuItems = [];
    private MenuItem? _blurMenuItem;
    private MenuItem? _lockMenuItem;

    public WidgetViewModelBase ViewModel => _vm;

    public WidgetWindow(WidgetViewModelBase viewModel, IWidgetHostContext host)
    {
        InitializeComponent();

        _vm = viewModel;
        _host = host;
        DataContext = _vm;

        _vm.BackdropChanged += OnBackdropChanged;
        _vm.RefreshTriggered += OnRefreshTriggered;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        ContentHostGrid.SizeChanged += ContentHostGrid_SizeChanged;
        MouseEnter += (_, _) => SetChromeHovered(true);
        MouseLeave += (_, _) => SetChromeHovered(false);
        ContextMenuOpening += OnContextMenuOpening;
        ContextMenuClosing += (_, _) =>
        {
            if (!IsMouseOver && !_isResizing)
                SetChromeHovered(false);
        };
        Closed += OnWindowClosed;

        BuildContextMenu();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WidgetViewModelBase.CornerStyle))
        {
            UpdateContentClip();
        }
        else if (e.PropertyName == nameof(WidgetViewModelBase.IsSettingsOpen))
        {
            HeaderActions.IsHitTestVisible = IsMouseOver && !_vm.IsSettingsOpen;
            if (_vm.IsSettingsOpen)
                AnimateSettingsEntrance();
        }
        else if (e.PropertyName == nameof(WidgetViewModelBase.UseIdealTextFormatting))
        {
            ApplyTextFormattingMode();
        }
    }

    private void ApplyTextFormattingMode()
    {
        var mode = _vm.UseIdealTextFormatting ? TextFormattingMode.Ideal : TextFormattingMode.Display;
        TextOptions.SetTextFormattingMode(ContentHostGrid, mode);
    }

    public void RefreshDisplayMetrics()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var hostMetrics = _host.GetDisplayMetricsForRect(new WidgetRect(Left, Top, Width, Height));
        var merged = new WidgetDisplayMetrics(
            DpiScaleX: dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : hostMetrics.DpiScaleX,
            DpiScaleY: dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : hostMetrics.DpiScaleY,
            WorkAreaWidthDips: hostMetrics.WorkAreaWidthDips,
            WorkAreaHeightDips: hostMetrics.WorkAreaHeightDips);
        _vm.UpdateDisplayMetrics(merged);
        ApplyTextFormattingMode();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);

        var hostMetrics = _host.GetDisplayMetricsForRect(new WidgetRect(Left, Top, Width, Height));
        _vm.UpdateDisplayMetrics(new WidgetDisplayMetrics(
            DpiScaleX: newDpi.DpiScaleX > 0.1 ? newDpi.DpiScaleX : hostMetrics.DpiScaleX,
            DpiScaleY: newDpi.DpiScaleY > 0.1 ? newDpi.DpiScaleY : hostMetrics.DpiScaleY,
            WorkAreaWidthDips: hostMetrics.WorkAreaWidthDips,
            WorkAreaHeightDips: hostMetrics.WorkAreaHeightDips));

        ApplyTextFormattingMode();
        UpdateContentClip();
        _host.ApplyBackdrop(this, _vm.EnableBlur, _vm.CornerStyle);
    }

    private void AnimateSettingsEntrance()
    {
        WidgetMotion.FadeIn(SettingsOverlay, fromOpacity: 0.35, durationMs: WidgetMotion.FastDurationMs);
    }

    private void OnRefreshTriggered()
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        RefreshIconRotate.Angle = 0.0;
        var spin = new DoubleAnimation(0.0, 360.0, TimeSpan.FromMilliseconds(420))
        {
            EasingFunction = WidgetMotion.StandardEaseOut,
            FillBehavior = FillBehavior.Stop
        };
        RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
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

        var geometry = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        geometry.Freeze();
        ContentHostGrid.Clip = geometry;
    }

    private void SetChromeHovered(bool hovered)
    {
        var effectiveHover = hovered || _isResizing || ContextMenu is { IsOpen: true };
        HeaderActions.IsHitTestVisible = effectiveHover && !_vm.IsSettingsOpen;
        var target = effectiveHover ? 1.0 : 0.0;
        WidgetMotion.AnimateOpacity(HeaderActions, target, WidgetMotion.FastDurationMs);
        WidgetMotion.AnimateOpacity(ResizeThumb, target, WidgetMotion.FastDurationMs);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _host.AttachToDesktopLayer(this);
        _host.ApplyBackdrop(this, _vm.EnableBlur, _vm.CornerStyle);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshDisplayMetrics();
        UpdateContentClip();
        // Re-apply DWM backdrop & border suppression after WPF WindowChrome finishes layout
        // so Windows 11 does not leave a 1px light top non-client line.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsLoaded)
                return;
            RefreshDisplayMetrics();
            UpdateContentClip();
            _host.ApplyBackdrop(this, _vm.EnableBlur, _vm.CornerStyle);
        });
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _vm.HandleEscapeKey())
            e.Handled = true;
    }

    private void OnBackdropChanged()
    {
        UpdateContentClip();
        _host.ApplyBackdrop(this, _vm.EnableBlur, _vm.CornerStyle);
    }

    private void BuildContextMenu()
    {
        var isZh = _host.IsChineseUi;
        var menu = new ContextMenu();

        var refreshItem = new MenuItem { Header = isZh ? "立即刷新" : "Refresh Now" };
        refreshItem.Click += (_, _) => _vm.RefreshNow();
        menu.Items.Add(refreshItem);

        var sizeRoot = new MenuItem { Header = isZh ? "尺寸布局" : "Layout Size" };
        _compactSizeMenuItem = new MenuItem { Header = isZh ? "紧凑" : "Compact", IsCheckable = true };
        _compactSizeMenuItem.Click += (_, _) => _vm.ApplySizePreset(WidgetSizePreset.Compact);
        _standardSizeMenuItem = new MenuItem { Header = isZh ? "标准" : "Standard", IsCheckable = true };
        _standardSizeMenuItem.Click += (_, _) => _vm.ApplySizePreset(WidgetSizePreset.Standard);
        _expandedSizeMenuItem = new MenuItem { Header = isZh ? "展开" : "Expanded", IsCheckable = true };
        _expandedSizeMenuItem.Click += (_, _) => _vm.ApplySizePreset(WidgetSizePreset.Expanded);
        sizeRoot.Items.Add(_compactSizeMenuItem);
        sizeRoot.Items.Add(_standardSizeMenuItem);
        sizeRoot.Items.Add(_expandedSizeMenuItem);
        menu.Items.Add(sizeRoot);

        var scaleRoot = new MenuItem { Header = isZh ? "元素大小" : "Element Scale" };
        _autoScaleMenuItem = new MenuItem { Header = isZh ? "自动（高分屏适配）" : "Auto (HiDPI)", IsCheckable = true };
        _autoScaleMenuItem.Click += (_, _) => _vm.EnableAutoElementScale();
        scaleRoot.Items.Add(_autoScaleMenuItem);
        scaleRoot.Items.Add(new Separator());
        _scalePresetMenuItems.Clear();
        foreach (var pct in new[] { 85, 100, 115, 130, 145 })
        {
            var captured = pct;
            var item = new MenuItem { Header = $"{captured}%", IsCheckable = true };
            item.Click += (_, _) => _vm.SetElementScalePercent(captured);
            scaleRoot.Items.Add(item);
            _scalePresetMenuItems.Add((captured, item));
        }
        menu.Items.Add(scaleRoot);

        var settingsItem = new MenuItem { Header = isZh ? "小组件设置..." : "Widget Settings..." };
        settingsItem.Click += (_, _) => _vm.ToggleSettings();
        menu.Items.Add(settingsItem);

        menu.Items.Add(new Separator());

        _blurMenuItem = new MenuItem
        {
            Header = isZh ? "亚克力模糊背景" : "Acrylic Blur Backdrop",
            IsCheckable = true,
            IsChecked = _vm.EnableBlur
        };
        _blurMenuItem.Click += (_, _) => _vm.ToggleBlur();
        menu.Items.Add(_blurMenuItem);

        _lockMenuItem = new MenuItem
        {
            Header = isZh ? "锁定此小组件位置" : "Lock Widget Position",
            IsCheckable = true,
            IsChecked = _vm.IsLocked
        };
        _lockMenuItem.Click += (_, _) => _vm.ToggleLocalLock();
        menu.Items.Add(_lockMenuItem);

        menu.Items.Add(new Separator());

        var removeItem = new MenuItem { Header = isZh ? "移除小组件" : "Remove Widget" };
        removeItem.Click += (_, _) => _host.RequestRemoveWidget(_vm.Id);
        menu.Items.Add(removeItem);

        ContextMenu = menu;
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_compactSizeMenuItem is not null)
            _compactSizeMenuItem.IsChecked = _vm.ActiveSizePreset == WidgetSizePreset.Compact;
        if (_standardSizeMenuItem is not null)
            _standardSizeMenuItem.IsChecked = _vm.ActiveSizePreset == WidgetSizePreset.Standard;
        if (_expandedSizeMenuItem is not null)
            _expandedSizeMenuItem.IsChecked = _vm.ActiveSizePreset == WidgetSizePreset.Expanded;
        if (_autoScaleMenuItem is not null)
            _autoScaleMenuItem.IsChecked = _vm.IsAutoElementScale;
        foreach (var (pct, item) in _scalePresetMenuItems)
            item.IsChecked = !_vm.IsAutoElementScale && Math.Abs(_vm.ElementScalePercent - pct) <= 2;
        if (_blurMenuItem is not null)
            _blurMenuItem.IsChecked = _vm.EnableBlur;
        if (_lockMenuItem is not null)
            _lockMenuItem.IsChecked = _vm.IsLocked;
    }

    private static bool IsInsideInteractiveControl(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is ButtonBase or TextBoxBase or Thumb or ScrollBar or Slider)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private Point GetPhysicalCursorPoint(MouseEventArgs e)
    {
        if (_host.TryGetPhysicalCursorPos(out var x, out var y))
            return new Point(x, y);
        return PointToScreen(e.GetPosition(this));
    }

    private Point GetDpiScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(
            dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0,
            dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
    }

    private void Surface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm.IsLocked || e.ClickCount > 1 || IsInsideInteractiveControl(e.OriginalSource as DependencyObject))
            return;

        _isDragging = true;
        _dragStartScreen = GetPhysicalCursorPoint(e);
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _lastDragDpiScale = GetDpiScale();
        _host.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: true);
        ContentHostGrid.CaptureMouse();
        e.Handled = true;
    }

    private void Surface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
            return;

        if (_vm.IsLocked || e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag(commitBounds: !_vm.IsLocked);
            return;
        }

        var currentScreen = GetPhysicalCursorPoint(e);
        var dpiScale = GetDpiScale();
        if (Math.Abs(dpiScale.X - _lastDragDpiScale.X) > 0.001 || Math.Abs(dpiScale.Y - _lastDragDpiScale.Y) > 0.001)
        {
            _dragStartLeft = Left;
            _dragStartTop = Top;
            _dragStartScreen = currentScreen;
            _lastDragDpiScale = dpiScale;
        }

        var proposedX = _dragStartLeft + (currentScreen.X - _dragStartScreen.X) / dpiScale.X;
        var proposedY = _dragStartTop + (currentScreen.Y - _dragStartScreen.Y) / dpiScale.Y;

        var snapped = _host.SnapMove(_vm.Id, new WidgetRect(proposedX, proposedY, Width, Height));
        Left = snapped.X;
        Top = snapped.Y;
    }

    private void Surface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
            return;

        EndDrag(commitBounds: true);
        e.Handled = true;
    }

    private void Surface_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging)
            EndDrag(commitBounds: true);
    }

    private void EndDrag(bool commitBounds)
    {
        if (!_isDragging)
            return;

        _isDragging = false;
        if (ContentHostGrid.IsMouseCaptured)
            ContentHostGrid.ReleaseMouseCapture();

        _host.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: false);

        if (commitBounds)
        {
            _vm.UpdateBounds(new WidgetRect(Left, Top, Width, Height), persist: true);
            RefreshDisplayMetrics();
        }

        _host.SendToDesktopLayer(this);
    }

    private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (_vm.IsLocked)
            return;

        _isResizing = true;
        _host.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: true);
    }

    private void ApplyEdgeResize(double leftDelta, double topDelta, double widthDelta, double heightDelta)
    {
        if (_vm.IsLocked || !_isResizing)
            return;

        var rightAnchor = Left + Width;
        var bottomAnchor = Top + Height;

        var minW = _vm.EffectiveMinWidth;
        var minH = _vm.EffectiveMinHeight;

        var desiredW = Math.Max(minW, Width + widthDelta);
        var desiredH = Math.Max(minH, Height + heightDelta);

        var desiredX = leftDelta != 0 ? rightAnchor - desiredW : Left;
        var desiredY = topDelta != 0 ? bottomAnchor - desiredH : Top;

        var snapped = _host.SnapResize(
            _vm.Id,
            new WidgetRect(desiredX, desiredY, desiredW, desiredH),
            minW,
            minH);

        if (leftDelta != 0)
        {
            var clampedW = Math.Max(minW, snapped.Width);
            Left = rightAnchor - clampedW;
            Width = clampedW;
        }
        else if (widthDelta != 0)
        {
            Width = Math.Max(minW, snapped.Width);
        }

        if (topDelta != 0)
        {
            var clampedH = Math.Max(minH, snapped.Height);
            Top = bottomAnchor - clampedH;
            Height = clampedH;
        }
        else if (heightDelta != 0)
        {
            Height = Math.Max(minH, snapped.Height);
        }
    }

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: e.HorizontalChange, topDelta: 0, widthDelta: -e.HorizontalChange, heightDelta: 0);

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: 0, topDelta: 0, widthDelta: e.HorizontalChange, heightDelta: 0);

    private void ResizeTop_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: 0, topDelta: e.VerticalChange, widthDelta: 0, heightDelta: -e.VerticalChange);

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: 0, topDelta: 0, widthDelta: 0, heightDelta: e.VerticalChange);

    private void ResizeTopLeft_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: e.HorizontalChange, topDelta: e.VerticalChange, widthDelta: -e.HorizontalChange, heightDelta: -e.VerticalChange);

    private void ResizeTopRight_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: 0, topDelta: e.VerticalChange, widthDelta: e.HorizontalChange, heightDelta: -e.VerticalChange);

    private void ResizeBottomLeft_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: e.HorizontalChange, topDelta: 0, widthDelta: -e.HorizontalChange, heightDelta: e.VerticalChange);

    private void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
        => ApplyEdgeResize(leftDelta: 0, topDelta: 0, widthDelta: e.HorizontalChange, heightDelta: e.VerticalChange);

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_isResizing)
            return;

        _isResizing = false;
        _host.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: false);

        if (!_vm.IsLocked)
        {
            _vm.UpdateBounds(new WidgetRect(Left, Top, Width, Height), persist: true);
            RefreshDisplayMetrics();
        }

        if (!IsMouseOver)
            SetChromeHovered(false);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => _vm.ToggleSettings();

    private void LockButton_Click(object sender, RoutedEventArgs e) => _vm.ToggleLocalLock();

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _vm.RefreshNow();

    private void RemoveButton_Click(object sender, RoutedEventArgs e) => _host.RequestRemoveWidget(_vm.Id);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_isDragging)
            EndDrag(commitBounds: false);
        if (_isResizing)
        {
            _isResizing = false;
            _host.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: false);
        }

        ContentHostGrid.SizeChanged -= ContentHostGrid_SizeChanged;
        _vm.BackdropChanged -= OnBackdropChanged;
        _vm.RefreshTriggered -= OnRefreshTriggered;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.Dispose();
    }
}
