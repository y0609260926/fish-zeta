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
    private const double OuterCornerRadiusDip = 8.0;

    private readonly WidgetViewModelBase _vm;
    private readonly IWidgetHostContext _host;

    private bool _isDragging;
    private bool _isResizing;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private Point _lastDragDpiScale = new(1, 1);

    public WidgetViewModelBase ViewModel => _vm;

    public WidgetWindow(WidgetViewModelBase viewModel, IWidgetHostContext host)
    {
        InitializeComponent();

        _vm = viewModel;
        _host = host;
        DataContext = _vm;

        _vm.BackdropChanged += OnBackdropChanged;
        ContentHostGrid.SizeChanged += ContentHostGrid_SizeChanged;
        MouseEnter += (_, _) => SetChromeHovered(true);
        MouseLeave += (_, _) => SetChromeHovered(false);
        ContextMenuOpening += OnContextMenuOpening;
        Closed += OnWindowClosed;

        BuildContextMenu();
    }

    private void ContentHostGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateContentClip();

    private void UpdateContentClip()
    {
        var width = ContentHostGrid.ActualWidth;
        var height = ContentHostGrid.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        var geometry = new RectangleGeometry(new Rect(0, 0, width, height), OuterCornerRadiusDip, OuterCornerRadiusDip);
        geometry.Freeze();
        ContentHostGrid.Clip = geometry;
    }

    private void SetChromeHovered(bool hovered)
    {
        HeaderActions.IsHitTestVisible = hovered;
        var anim = new DoubleAnimation(hovered ? 1.0 : 0.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        HeaderActions.BeginAnimation(OpacityProperty, anim);
        ResizeThumb.BeginAnimation(OpacityProperty, anim);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _host.AttachToDesktopLayer(this);
        _host.ApplyBackdrop(this, _vm.EnableBlur);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateContentClip();
        // Re-apply DWM backdrop & border suppression after WPF WindowChrome finishes layout
        // so Windows 11 does not leave a 1px light top non-client line.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsLoaded)
                return;
            UpdateContentClip();
            _host.ApplyBackdrop(this, _vm.EnableBlur);
        });
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
    }

    private void OnBackdropChanged()
    {
        _host.ApplyBackdrop(this, _vm.EnableBlur);
    }

    private void BuildContextMenu()
    {
        var isZh = _host.IsChineseUi;
        var menu = new ContextMenu();

        var refreshItem = new MenuItem { Header = isZh ? "立即刷新" : "Refresh Now" };
        refreshItem.Click += (_, _) => _vm.RefreshNow();
        menu.Items.Add(refreshItem);

        var blurItem = new MenuItem
        {
            Header = isZh ? "亚克力模糊背景" : "Acrylic Blur Backdrop",
            IsCheckable = true,
            IsChecked = _vm.EnableBlur
        };
        blurItem.Click += (_, _) => _vm.ToggleBlur();
        menu.Items.Add(blurItem);

        var lockItem = new MenuItem
        {
            Header = isZh ? "锁定此小组件位置" : "Lock Widget Position",
            IsCheckable = true,
            IsChecked = _vm.IsLocked
        };
        lockItem.Click += (_, _) => _vm.ToggleLocalLock();
        menu.Items.Add(lockItem);

        menu.Items.Add(new Separator());

        var removeItem = new MenuItem { Header = isZh ? "移除小组件" : "Remove Widget" };
        removeItem.Click += (_, _) => _host.RequestRemoveWidget(_vm.Id);
        menu.Items.Add(removeItem);

        ContextMenu = menu;
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (ContextMenu is null)
            return;

        if (ContextMenu.Items.Count >= 3)
        {
            if (ContextMenu.Items[1] is MenuItem blurItem)
                blurItem.IsChecked = _vm.EnableBlur;
            if (ContextMenu.Items[2] is MenuItem lockItem)
                lockItem.IsChecked = _vm.IsLocked;
        }
    }

    private static bool IsInsideInteractiveControl(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is ButtonBase or TextBoxBase or Thumb or ScrollBar)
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
            _vm.UpdateBounds(new WidgetRect(Left, Top, Width, Height), persist: true);

        _host.SendToDesktopLayer(this);
    }

    private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (_vm.IsLocked)
            return;

        _isResizing = true;
        _host.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: true);
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm.IsLocked || !_isResizing)
            return;

        var proposedW = Math.Max(_vm.MinWidth, Width + e.HorizontalChange);
        var proposedH = Math.Max(_vm.MinHeight, Height + e.VerticalChange);
        var snapped = _host.SnapResize(_vm.Id, new WidgetRect(Left, Top, proposedW, proposedH), _vm.MinWidth, _vm.MinHeight);
        Width = snapped.Width;
        Height = snapped.Height;
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_isResizing)
            return;

        _isResizing = false;
        _host.ApplyDragBackdrop(this, _vm.EnableBlur, isDragging: false);

        if (!_vm.IsLocked)
            _vm.UpdateBounds(new WidgetRect(Left, Top, Width, Height), persist: true);
    }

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
        _vm.Dispose();
    }
}
