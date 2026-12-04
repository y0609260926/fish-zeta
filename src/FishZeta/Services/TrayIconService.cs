using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using FishZeta.Resources;
using FishZeta.ViewModels;
using FishZeta.Views;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Services;

public sealed class TrayIconService : IDisposable, IRecipient<TrayNotificationMessage>
{
    private readonly FenceManager _manager;
    private readonly Action _onExit;
    private readonly IMessenger _messenger;
    private readonly IToastNotificationService? _toastService;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _appIcon;

    private TrayFlyoutViewModel? _flyoutViewModel;
    private TrayFlyoutWindow? _flyoutWindow;
    private bool _disposed;

    public TrayIconService(
        FenceManager manager,
        Action onExit,
        IMessenger? messenger = null,
        IToastNotificationService? toastService = null)
    {
        _manager = manager;
        _onExit = onExit;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _toastService = toastService;
        _appIcon = CreateAppIcon();

        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = Strings.App_TrayTooltip,
            Visible = true
        };

        _notifyIcon.MouseUp += OnNotifyIconMouseUp;
        _manager.StateUpdated += OnManagerStateUpdated;
        _messenger.RegisterAll(this);
    }

    public void Receive(TrayNotificationMessage message)
    {
        if (_toastService?.TryShow(message) == true)
            return;

        ShowBalloon(message);
    }

    private void OnNotifyIconMouseUp(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right)
            return;

        if (!PInvoke.GetCursorPos(out var pt))
            pt = System.Windows.Forms.Cursor.Position;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(() => ToggleFlyout(pt.X, pt.Y));
        else
            ToggleFlyout(pt.X, pt.Y);
    }

    private void ToggleFlyout(int screenX, int screenY)
    {
        if (_disposed)
            return;

        if (_flyoutWindow is null || _flyoutViewModel is null)
        {
            _flyoutViewModel = new TrayFlyoutViewModel(_manager, _onExit);
            _flyoutWindow = new TrayFlyoutWindow(_flyoutViewModel);
        }

        if (_flyoutWindow.IsVisible)
        {
            _flyoutWindow.Hide();
            return;
        }

        if (Environment.TickCount64 - _flyoutWindow.LastDeactivatedTick < 250)
            return;

        _flyoutWindow.ShowAtScreenPoint(screenX, screenY);
    }

    private void OnManagerStateUpdated()
    {
        if (_disposed || _flyoutWindow is null || _flyoutViewModel is null)
            return;

        var dispatcher = _flyoutWindow.Dispatcher;
        if (!dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() =>
            {
                if (!_disposed && _flyoutWindow?.IsVisible == true)
                    _flyoutViewModel?.RefreshState();
            });
            return;
        }

        if (_flyoutWindow.IsVisible)
            _flyoutViewModel.RefreshState();
    }

    private void ShowBalloon(TrayNotificationMessage msg)
    {
        void Show() => _notifyIcon.ShowBalloonTip(
            2500,
            msg.Title,
            msg.Message,
            msg.IsWarning ? ToolTipIcon.Warning : ToolTipIcon.Info);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(Show);
        else
            Show();
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new LinearGradientBrush(
            new Rectangle(0, 0, 32, 32),
            Color.FromArgb(37, 99, 235),
            Color.FromArgb(14, 165, 233),
            45f);
        g.FillRectangle(bgBrush, 2, 2, 28, 28);

        using var cellBrush = new SolidBrush(Color.FromArgb(230, 255, 255, 255));
        g.FillRectangle(cellBrush, 6, 6, 9, 9);
        g.FillRectangle(cellBrush, 17, 6, 9, 9);
        g.FillRectangle(cellBrush, 6, 17, 9, 9);
        g.FillRectangle(cellBrush, 17, 17, 9, 9);

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            PInvoke.DestroyIcon(new HICON(hIcon));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _messenger.UnregisterAll(this);
        _manager.StateUpdated -= OnManagerStateUpdated;
        _notifyIcon.MouseUp -= OnNotifyIconMouseUp;

        var flyout = _flyoutWindow;
        _flyoutWindow = null;
        _flyoutViewModel = null;

        if (flyout is not null)
        {
            if (flyout.Dispatcher.CheckAccess())
                flyout.ForceClose();
            else
                _ = flyout.Dispatcher.BeginInvoke(flyout.ForceClose);
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _appIcon.Dispose();
    }
}
