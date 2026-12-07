using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using MediaColor = System.Windows.Media.Color;

namespace FishZeta.Views;

internal sealed record StartupSplashPalette(
    MediaColor TextPrimary,
    MediaColor TextSecondary,
    MediaColor SurfaceElevated,
    MediaColor OuterRimBorder,
    MediaColor SurfaceCard,
    MediaColor CardBorder,
    MediaColor Accent,
    MediaColor DividerStroke)
{
    public static StartupSplashPalette Capture(ResourceDictionary? resources)
    {
        static MediaColor ReadColor(ResourceDictionary? dict, string key, MediaColor fallback)
            => dict?[key] is SolidColorBrush brush ? brush.Color : fallback;

        return new StartupSplashPalette(
            TextPrimary: ReadColor(resources, "TextPrimaryBrush", MediaColor.FromRgb(0xFF, 0xFF, 0xFF)),
            TextSecondary: ReadColor(resources, "TextSecondaryBrush", MediaColor.FromArgb(0xD4, 0xFF, 0xFF, 0xFF)),
            SurfaceElevated: ReadColor(resources, "SurfaceElevatedBrush", MediaColor.FromArgb(0xFA, 0x2B, 0x2B, 0x2B)),
            OuterRimBorder: ReadColor(resources, "OuterRimBorderBrush", MediaColor.FromArgb(0x34, 0xFF, 0xFF, 0xFF)),
            SurfaceCard: ReadColor(resources, "SurfaceCardBrush", MediaColor.FromArgb(0x12, 0xFF, 0xFF, 0xFF)),
            CardBorder: ReadColor(resources, "CardBorderBrush", MediaColor.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            Accent: ReadColor(resources, "AccentBrush", MediaColor.FromRgb(0x60, 0xCD, 0xFF)),
            DividerStroke: ReadColor(resources, "DividerStrokeBrush", MediaColor.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)));
    }

    public void ApplyTo(ResourceDictionary target)
    {
        target["TextPrimaryBrush"] = BrushHelper.CreateFrozenBrush(TextPrimary);
        target["TextSecondaryBrush"] = BrushHelper.CreateFrozenBrush(TextSecondary);
        target["SurfaceElevatedBrush"] = BrushHelper.CreateFrozenBrush(SurfaceElevated);
        target["OuterRimBorderBrush"] = BrushHelper.CreateFrozenBrush(OuterRimBorder);
        target["SurfaceCardBrush"] = BrushHelper.CreateFrozenBrush(SurfaceCard);
        target["CardBorderBrush"] = BrushHelper.CreateFrozenBrush(CardBorder);
        target["AccentBrush"] = BrushHelper.CreateFrozenBrush(Accent);
        target["DividerStrokeBrush"] = BrushHelper.CreateFrozenBrush(DividerStroke);
    }
}

/// <summary>
/// Hosts <see cref="StartupSplashWindow"/> on a dedicated STA UI thread so its
/// animations stay decoupled from main-thread startup work.
/// </summary>
internal sealed class StartupSplashHost
{
    private readonly object _sync = new();
    private StartupSplashWindow? _window;
    private Dispatcher? _splashDispatcher;
    private bool _readySignaled;
    private bool _closeRequested;

    private StartupSplashHost()
    {
    }

    public static StartupSplashHost Start(ResourceDictionary? appResources)
    {
        var palette = StartupSplashPalette.Capture(appResources);
        var host = new StartupSplashHost();

        var thread = new Thread(() => host.RunSplashThread(palette))
        {
            Name = "FishZeta.StartupSplash",
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return host;
    }

    public void SignalStartupReady()
    {
        StartupSplashWindow? window;
        Dispatcher? dispatcher;
        lock (_sync)
        {
            _readySignaled = true;
            if (_closeRequested)
                return;
            window = _window;
            dispatcher = _splashDispatcher;
        }

        if (window is not null && dispatcher is not null && !dispatcher.HasShutdownStarted)
            _ = dispatcher.BeginInvoke(window.SignalStartupReady);
    }

    public void CloseImmediately()
    {
        StartupSplashWindow? window;
        Dispatcher? dispatcher;
        lock (_sync)
        {
            _closeRequested = true;
            window = _window;
            dispatcher = _splashDispatcher;
        }

        if (window is not null && dispatcher is not null && !dispatcher.HasShutdownStarted)
            _ = dispatcher.BeginInvoke(window.CloseImmediately);
    }

    private void RunSplashThread(StartupSplashPalette palette)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

        StartupSplashWindow window;
        bool shouldSignalReady;
        lock (_sync)
        {
            if (_closeRequested)
                return;

            window = new StartupSplashWindow(palette);
            _window = window;
            _splashDispatcher = dispatcher;
            shouldSignalReady = _readySignaled;
        }

        window.Closed += (_, _) =>
        {
            lock (_sync)
            {
                _window = null;
                _splashDispatcher = null;
            }
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        };

        window.Show();

        if (shouldSignalReady)
            window.SignalStartupReady();

        Dispatcher.Run();
    }
}

public partial class StartupSplashWindow : Window
{
    private static readonly TimeSpan AnimatedMinDisplayDuration = TimeSpan.FromMilliseconds(1150);
    private static readonly TimeSpan ReducedMotionMinDisplayDuration = TimeSpan.FromMilliseconds(450);
    private const int AnimatedPostReadyLingerMinMs = 250;
    private const int AnimatedPostReadyLingerMaxMs = 650;
    private const int ReducedMotionPostReadyLingerMinMs = 120;
    private const int ReducedMotionPostReadyLingerMaxMs = 280;

    private readonly DispatcherTimer _minDisplayTimer;
    private DispatcherTimer? _postReadyLingerTimer;
    private Storyboard? _emblemCycleStoryboard;
    private bool _minDisplayElapsed;
    private bool _startupReady;
    private bool _lingerScheduled;
    private bool _isClosing;

    public StartupSplashWindow()
        : this(palette: null)
    {
    }

    internal StartupSplashWindow(StartupSplashPalette? palette)
    {
        palette?.ApplyTo(Resources);
        InitializeComponent();

        var version = AppVersionInfo.FromAssembly();
        VersionTextBlock.Text = string.Format(Strings.About_VersionPillFormat, version.DisplayText);

        var minDuration = SystemParameters.ClientAreaAnimation
            ? AnimatedMinDisplayDuration
            : ReducedMotionMinDisplayDuration;

        _minDisplayTimer = new DispatcherTimer(minDuration, DispatcherPriority.Normal, OnMinDisplayTimerTick, Dispatcher);
        _minDisplayTimer.Stop();
    }

    public void SignalStartupReady()
    {
        if (_isClosing)
            return;

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(SignalStartupReady);
            return;
        }

        _startupReady = true;
        TryBeginExit();
    }

    public void CloseImmediately()
    {
        if (_isClosing)
            return;

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(CloseImmediately);
            return;
        }

        _isClosing = true;
        _minDisplayTimer.Stop();
        _postReadyLingerTimer?.Stop();
        _emblemCycleStoryboard?.Stop(this);
        Close();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var rawHwnd = new WindowInteropHelper(this).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        var hwnd = new HWND(rawHwnd);
        var exStyle = PInvoke.GetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        exStyle |= (nint)(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_TRANSPARENT);
        PInvoke.SetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, exStyle);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (SystemParameters.ClientAreaAnimation)
        {
            if (Resources["EmblemCycleStoryboard"] is Storyboard cycle)
            {
                _emblemCycleStoryboard = cycle;
                cycle.Begin(this, isControllable: true);
            }

            if (Resources["EntranceStoryboard"] is Storyboard entrance)
                entrance.Begin(this);
        }
        else
        {
            SplashCard.Opacity = 1;
            CardScale.ScaleX = 1;
            CardScale.ScaleY = 1;
            CardTranslate.Y = 0;
            EmblemScale.ScaleX = 1;
            EmblemScale.ScaleY = 1;
            WordmarkContainer.Opacity = 1;
            WordmarkTranslate.X = 0;
            VersionContainer.Opacity = 1;
            VersionTranslate.Y = 0;
            AccentRevealScale.ScaleX = 1;
        }

        _minDisplayTimer.Start();
    }

    private void OnMinDisplayTimerTick(object? sender, EventArgs e)
    {
        _minDisplayTimer.Stop();
        _minDisplayElapsed = true;
        TryBeginExit();
    }

    private void TryBeginExit()
    {
        if (_isClosing || !_startupReady || !_minDisplayElapsed || _lingerScheduled)
            return;

        _lingerScheduled = true;
        var lingerMs = SystemParameters.ClientAreaAnimation
            ? Random.Shared.Next(AnimatedPostReadyLingerMinMs, AnimatedPostReadyLingerMaxMs + 1)
            : Random.Shared.Next(ReducedMotionPostReadyLingerMinMs, ReducedMotionPostReadyLingerMaxMs + 1);

        _postReadyLingerTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(lingerMs),
            DispatcherPriority.Normal,
            OnPostReadyLingerTick,
            Dispatcher);
        _postReadyLingerTimer.Start();
    }

    private void OnPostReadyLingerTick(object? sender, EventArgs e)
    {
        _postReadyLingerTimer?.Stop();
        if (_isClosing)
            return;

        BeginExit();
    }

    private void BeginExit()
    {
        if (_isClosing)
            return;

        _isClosing = true;
        _minDisplayTimer.Stop();
        _postReadyLingerTimer?.Stop();

        if (SystemParameters.ClientAreaAnimation && Resources["ExitStoryboard"] is Storyboard exit)
        {
            var clonedExit = exit.Clone();
            clonedExit.Completed += (_, _) =>
            {
                _emblemCycleStoryboard?.Stop(this);
                Close();
            };
            clonedExit.Begin(this);
        }
        else
        {
            _emblemCycleStoryboard?.Stop(this);
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        _minDisplayTimer.Stop();
        _postReadyLingerTimer?.Stop();
        _emblemCycleStoryboard?.Stop(this);
        base.OnClosed(e);
    }
}
