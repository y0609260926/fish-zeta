using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.EngineRender.ViewModels;

namespace Fish.Precursor.EngineRender.Views;

public partial class WidgetWindow : Window
{
    private readonly WidgetViewModelBase _vm;
    private readonly IWidgetHostContext _host;

    private bool _isDragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    public WidgetViewModelBase ViewModel => _vm;

    public WidgetWindow(WidgetViewModelBase viewModel, IWidgetHostContext host)
    {
        InitializeComponent();

        _vm = viewModel;
        _host = host;
        DataContext = _vm;

        _vm.BackdropChanged += OnBackdropChanged;
        MouseEnter += (_, _) => HeaderActions.Opacity = 1.0;
        MouseLeave += (_, _) => HeaderActions.Opacity = 0.35;
        ContextMenuOpening += OnContextMenuOpening;
        Closed += OnWindowClosed;

        BuildContextMenu();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _host.AttachToDesktopLayer(this);
        _host.ApplyBackdrop(this, _vm.EnableBlur);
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

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm.IsEffectiveLocked || e.ClickCount > 1)
            return;

        _isDragging = true;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void Header_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag((UIElement)sender);
            return;
        }

        var currentScreen = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var proposedX = _dragStartLeft + (currentScreen.X - _dragStartScreen.X) / scaleX;
        var proposedY = _dragStartTop + (currentScreen.Y - _dragStartScreen.Y) / scaleY;

        var snapped = _host.SnapMove(_vm.Id, new WidgetRect(proposedX, proposedY, Width, Height));
        Left = snapped.X;
        Top = snapped.Y;
    }

    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
            return;

        EndDrag((UIElement)sender);
        e.Handled = true;
    }

    private void EndDrag(UIElement element)
    {
        _isDragging = false;
        if (element.IsMouseCaptured)
            element.ReleaseMouseCapture();

        _vm.UpdateBounds(new WidgetRect(Left, Top, Width, Height), persist: true);
        _host.SendToDesktopLayer(this);
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm.IsEffectiveLocked)
            return;

        var proposedW = Math.Max(_vm.MinWidth, Width + e.HorizontalChange);
        var proposedH = Math.Max(_vm.MinHeight, Height + e.VerticalChange);
        var snapped = _host.SnapResize(_vm.Id, new WidgetRect(Left, Top, proposedW, proposedH), _vm.MinWidth, _vm.MinHeight);
        Width = snapped.Width;
        Height = snapped.Height;
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_vm.IsEffectiveLocked)
            return;

        _vm.UpdateBounds(new WidgetRect(Left, Top, Width, Height), persist: true);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _vm.RefreshNow();

    private void RemoveButton_Click(object sender, RoutedEventArgs e) => _host.RequestRemoveWidget(_vm.Id);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _vm.BackdropChanged -= OnBackdropChanged;
        _vm.Dispose();
    }
}
