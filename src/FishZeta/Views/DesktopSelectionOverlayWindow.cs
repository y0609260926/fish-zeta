using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using FishZeta.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Views;

/// <summary>
/// Lightweight click-through translucent Fluent overlay rendered while the user
/// right-drags across the native Windows desktop to create a new Fence.
/// Positioned directly in physical screen pixels via SetWindowPos for exact alignment
/// across mixed-DPI multi-monitor setups.
/// </summary>
internal sealed class DesktopSelectionOverlayWindow : Window
{
    private static readonly HWND HwndTopmost = new(-1);
    private readonly Border _frameBorder;
    private IntPtr _hwnd;

    public DesktopSelectionOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Topmost = true;
        Left = -10000;
        Top = -10000;
        Width = 1;
        Height = 1;

        var accentFill = System.Windows.Media.Color.FromArgb(46, 0, 120, 212);
        var accentBorder = System.Windows.Media.Color.FromArgb(210, 76, 194, 255);
        var fillBrush = new SolidColorBrush(accentFill);
        fillBrush.Freeze();
        var borderBrush = new SolidColorBrush(accentBorder);
        borderBrush.Freeze();

        _frameBorder = new Border
        {
            Background = fillBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10),
            SnapsToDevicePixels = true
        };

        Content = _frameBorder;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        DesktopHostHelper.SetToolWindowStyle(
            this,
            WINDOW_EX_STYLE.WS_EX_TRANSPARENT | WINDOW_EX_STYLE.WS_EX_NOACTIVATE);
    }

    public void UpdateSelectionRect(DesktopScreenRect rect)
    {
        if (rect.Width < 2 || rect.Height < 2)
        {
            HideOverlay();
            return;
        }

        if (!IsVisible)
            Show();

        if (_hwnd == IntPtr.Zero)
            _hwnd = new WindowInteropHelper(this).Handle;

        if (_hwnd != IntPtr.Zero)
        {
            PInvoke.SetWindowPos(
                new HWND(_hwnd),
                HwndTopmost,
                rect.Left,
                rect.Top,
                rect.Width,
                rect.Height,
                SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
        }
    }

    public void HideOverlay()
    {
        if (IsVisible)
            Hide();
    }
}
