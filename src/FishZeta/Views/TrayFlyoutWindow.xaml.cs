using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FishZeta.Interop;
using FishZeta.Services;
using FishZeta.ViewModels;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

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
    private const double ShadowMarginDip = 10.0;
    private const double EdgeGapDip = 8.0;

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
    }

    public void ShowAtScreenPoint(int cursorScreenX, int cursorScreenY)
    {
        _viewModel.RefreshState(collapseTools: true);

        _currentWorkArea = MonitorHelper.GetWorkAreaForScreenPointInDips(cursorScreenX, cursorScreenY);
        var (scaleX, scaleY) = MonitorHelper.GetDpiScaleForPoint(new System.Drawing.Point(cursorScreenX, cursorScreenY));
        _anchorXDip = cursorScreenX / scaleX;
        _anchorYDip = cursorScreenY / scaleY;

        RepositionToAnchor();

        if (!IsVisible)
            Show();

        PlayEntranceAnimation();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            PInvoke.SetForegroundWindow(new HWND(hwnd));

        Activate();
        Focus();

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RepositionToAnchor);
    }

    public void ForceClose()
    {
        _allowClose = true;
        _viewModel.RequestClose -= HideFlyout;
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

    private void PlayEntranceAnimation()
    {
        var duration = TimeSpan.FromMilliseconds(130);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slideAnim = new DoubleAnimation(8.0, 0.0, duration) { EasingFunction = easing };
        var fadeAnim = new DoubleAnimation(0.0, 1.0, duration) { EasingFunction = easing };

        CardSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slideAnim);
        RootCard.BeginAnimation(OpacityProperty, fadeAnim);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var rawHwnd = new WindowInteropHelper(this).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        var hwnd = new HWND(rawHwnd);
        var exStyle = PInvoke.GetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        exStyle |= (nint)WINDOW_EX_STYLE.WS_EX_TOOLWINDOW;
        PInvoke.SetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, exStyle);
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
        if (!_allowClose)
        {
            e.Cancel = true;
            HideFlyout();
        }
    }
}
