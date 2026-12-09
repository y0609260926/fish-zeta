using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using FishZeta.Interop;
using FishZeta.Services;
using FishZeta.ViewModels;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace FishZeta.Views;

/// <summary>
/// ToggleButton whose IsChecked state is driven solely by OneWay binding + Command,
/// preventing local WinUI/WPF toggle clicks from drifting out of sync with the model.
/// </summary>
internal sealed class BoundToggleButton : ToggleButton
{
    protected override void OnToggle()
    {
        // Intentionally left empty; Command updates the ViewModel source of truth.
    }
}

public partial class TrayFlyoutWindow : Window
{
    private const double ShadowMarginDip = 0.0;
    private const double EdgeGapDip = 8.0;
    private const double OuterCornerRadiusDip = 8.0;

    private readonly TrayFlyoutViewModel _viewModel;
    private RectBox _currentWorkArea;
    private double _anchorXDip;
    private double _anchorYDip;
    private bool _allowClose;
    private bool _isRepositioning;

    public long LastDeactivatedTick { get; private set; }

    public TrayFlyoutWindow(TrayFlyoutViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
        _viewModel.RequestClose += HideFlyout;
        ContentHostGrid.SizeChanged += ContentHostGrid_SizeChanged;
    }

    public void ShowAtScreenPoint(int cursorScreenX, int cursorScreenY)
    {
        _viewModel.RefreshState(collapseTools: true, refreshStartup: true);

        _currentWorkArea = MonitorHelper.GetWorkAreaForScreenPointInDips(cursorScreenX, cursorScreenY);
        var (scaleX, scaleY) = MonitorHelper.GetDpiScaleForPoint(new System.Drawing.Point(cursorScreenX, cursorScreenY));
        _anchorXDip = cursorScreenX / scaleX;
        _anchorYDip = cursorScreenY / scaleY;

        RepositionToAnchor();

        if (!IsVisible)
            Show();

        UpdateContentClip();
        FluentMotion.RunEntranceDeferred(ContentHostGrid, fromOpacity: 0.0, offsetX: 0.0, offsetY: 6.0, durationMs: 140);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            PInvoke.SetForegroundWindow(new HWND(hwnd));

        Activate();
        Focus();

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            RepositionToAnchor();
            UpdateContentClip();
            DesktopHostHelper.ApplyFlyoutBackdrop(this);
        });
    }

    public void ForceClose()
    {
        _allowClose = true;
        _viewModel.RequestClose -= HideFlyout;
        ContentHostGrid.SizeChanged -= ContentHostGrid_SizeChanged;
        Close();
    }

    private void HideFlyout()
    {
        if (IsVisible)
            Hide();
    }

    private void RepositionToAnchor()
    {
        if (_isRepositioning)
            return;

        _isRepositioning = true;
        try
        {
            var widthDip = ActualWidth > 0 ? ActualWidth : Width;
            var heightDip = ActualHeight > 0 ? ActualHeight : 480.0;
            var pos = TrayFlyoutPlacement.Calculate(
                _currentWorkArea,
                _anchorXDip,
                _anchorYDip,
                widthDip,
                heightDip,
                ShadowMarginDip,
                EdgeGapDip);

            MaxHeight = pos.MaxHeight;
            Left = pos.Left;
            Top = pos.Top;
        }
        finally
        {
            _isRepositioning = false;
        }
    }

    private void ContentHostGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateContentClip();

    private void UpdateContentClip()
    {
        var width = ContentHostGrid.ActualWidth;
        var height = ContentHostGrid.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        var geometry = new System.Windows.Media.RectangleGeometry(
            new Rect(0, 0, width, height),
            OuterCornerRadiusDip,
            OuterCornerRadiusDip);
        geometry.Freeze();
        ContentHostGrid.Clip = geometry;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        DesktopHostHelper.SetToolWindowStyle(this);
        DesktopHostHelper.ApplyFlyoutBackdrop(this);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateContentClip();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsVisible)
            RepositionToAnchor();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_allowClose)
            return;

        LastDeactivatedTick = Environment.TickCount64;
        HideFlyout();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideFlyout();
            e.Handled = true;
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose && System.Windows.Application.Current?.Dispatcher.HasShutdownStarted != true)
        {
            e.Cancel = true;
            HideFlyout();
        }
    }
}
