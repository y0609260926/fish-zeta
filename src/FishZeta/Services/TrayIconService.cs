using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Messages;
using FishZeta.Resources;
using FishZeta.ViewModels;
using FishZeta.Views;
using Microsoft.Win32;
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
    private Icon _appIcon;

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
        _appIcon = CreateAppIcon(ThemeService.IsCurrentTaskbarLight);

        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = Strings.App_TrayTooltip,
            Visible = true
        };

        _notifyIcon.MouseUp += OnNotifyIconMouseUp;
        _manager.StateUpdated += OnManagerStateUpdated;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        if (ThemeService.Current is not null)
            ThemeService.Current.ThemeChanged += OnThemeChanged;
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
        void Show()
        {
            if (_disposed)
                return;

            _notifyIcon.ShowBalloonTip(
                2500,
                msg.Title,
                msg.Message,
                msg.IsError ? ToolTipIcon.Error : (msg.IsWarning ? ToolTipIcon.Warning : ToolTipIcon.Info));
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(Show);
        else
            Show();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
        => RefreshAppIcon();

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        => RefreshAppIcon();

    private void RefreshAppIcon()
    {
        void Apply()
        {
            if (_disposed)
                return;

            var next = CreateAppIcon(ThemeService.IsCurrentTaskbarLight);
            var prev = _appIcon;
            _appIcon = next;
            _notifyIcon.Icon = next;
            prev.Dispose();
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(Apply);
        else
            Apply();
    }

    private static Icon CreateAppIcon(bool isTaskbarLight)
    {
        var (dpiX, _) = MonitorHelper.GetPrimaryMonitorDpiScale();
        var size = (int)Math.Round(16.0 * Math.Max(1.0, dpiX));
        if (size <= 0)
            size = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSMICON);
        size = Math.Clamp(size, 16, 64);
        var scale = size / 32f;

        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        var fg = isTaskbarLight
            ? Color.FromArgb(230, 24, 24, 24)
            : Color.FromArgb(242, 255, 255, 255);
        var muted = isTaskbarLight
            ? Color.FromArgb(145, 24, 24, 24)
            : Color.FromArgb(155, 255, 255, 255);

        using var cellBrush = new SolidBrush(fg);
        using var mutedBrush = new SolidBrush(muted);

        FillRoundedRect(g, cellBrush, new RectangleF(4 * scale, 4 * scale, 10.5f * scale, 10.5f * scale), 2.5f * scale);
        FillRoundedRect(g, cellBrush, new RectangleF(17.5f * scale, 4 * scale, 10.5f * scale, 10.5f * scale), 2.5f * scale);
        FillRoundedRect(g, cellBrush, new RectangleF(4 * scale, 17.5f * scale, 10.5f * scale, 10.5f * scale), 2.5f * scale);
        FillRoundedRect(g, mutedBrush, new RectangleF(17.5f * scale, 17.5f * scale, 10.5f * scale, 10.5f * scale), 2.5f * scale);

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

    private static void FillRoundedRect(Graphics g, Brush brush, RectangleF rect, float radius)
    {
        using var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(brush, path);
    }

    public void PrepareForShutdown()
    {
        var flyout = _flyoutWindow;
        _flyoutWindow = null;
        _flyoutViewModel = null;

        if (flyout is null)
            return;

        if (flyout.Dispatcher.CheckAccess())
            flyout.ForceClose();
        else
            _ = flyout.Dispatcher.BeginInvoke(flyout.ForceClose);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _messenger.UnregisterAll(this);
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        if (ThemeService.Current is not null)
            ThemeService.Current.ThemeChanged -= OnThemeChanged;
        _manager.StateUpdated -= OnManagerStateUpdated;
        _notifyIcon.MouseUp -= OnNotifyIconMouseUp;

        PrepareForShutdown();

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _appIcon.Dispose();
    }
}
