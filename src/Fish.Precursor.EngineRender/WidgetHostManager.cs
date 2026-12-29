using System.Windows;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.EngineRender.ViewModels;
using Fish.Precursor.EngineRender.Views;
using Fish.Precursor.Kernel.Engine;
using Fish.Precursor.Kernel.Location;
using Fish.Precursor.Kernel.Models;
using Fish.Precursor.Kernel.Weather;

namespace Fish.Precursor.EngineRender;

public sealed class WidgetHostManager : IDisposable
{
    private readonly ISystemPerfEngine _perfEngine;
    private readonly IWeatherService _weatherService;
    private readonly ILocationService _locationService;
    private readonly List<WidgetWindow> _windows = [];
    private IWidgetHostContext? _host;
    private bool _disposed;

    public int WidgetCount => _windows.Count;
    public bool IsPerfEngineAvailable => _perfEngine.IsAvailable;

    public WidgetHostManager(
        ISystemPerfEngine perfEngine,
        IWeatherService weatherService,
        ILocationService locationService)
    {
        _perfEngine = perfEngine;
        _weatherService = weatherService;
        _locationService = locationService;
    }

    public void Initialize(IWidgetHostContext host, IEnumerable<WidgetInstanceConfig> configs)
    {
        _host = host;
        CloseAllWindows();

        foreach (var cfg in configs)
        {
            CreateWindowForConfig(cfg);
        }

        ApplyVisibilityAndPage();
    }

    public WidgetInstanceConfig AddWidget(WidgetInstanceConfig config)
    {
        if (_host is null)
            throw new InvalidOperationException("WidgetHostManager has not been initialized.");

        var clamped = _host.ClampToVisibleMonitors(new WidgetRect(config.X, config.Y, config.Width, config.Height));
        config.X = clamped.X;
        config.Y = clamped.Y;
        config.Width = clamped.Width;
        config.Height = clamped.Height;

        CreateWindowForConfig(config);
        ApplyVisibilityAndPage();
        return config;
    }

    public bool RemoveWidget(string widgetId)
    {
        var win = _windows.FirstOrDefault(w => string.Equals(w.ViewModel.Id, widgetId, StringComparison.OrdinalIgnoreCase));
        if (win is null)
            return false;

        _windows.Remove(win);
        win.Close();
        UpdateEnginePauseState();
        return true;
    }

    public IReadOnlyList<WidgetRect> GetVisibleWidgetBounds(string? excludeId = null)
    {
        var list = new List<WidgetRect>(_windows.Count);
        foreach (var w in _windows)
        {
            if (w.Visibility != Visibility.Visible)
                continue;
            if (!string.IsNullOrEmpty(excludeId) && string.Equals(w.ViewModel.Id, excludeId, StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(new WidgetRect(w.Left, w.Top, w.Width, w.Height));
        }
        return list;
    }

    public void ApplyVisibilityAndPage()
    {
        if (_host is null)
            return;

        var activePage = _host.ActivePageIndex;
        var visible = _host.AreWidgetsVisible;

        foreach (var win in _windows)
        {
            var shouldShow = visible && win.ViewModel.PageIndex == activePage;
            if (shouldShow)
            {
                if (!win.IsVisible)
                    win.Show();
                else
                    win.Visibility = Visibility.Visible;
                _host.SendToDesktopLayer(win);
            }
            else if (win.IsVisible)
            {
                win.Visibility = Visibility.Collapsed;
            }
            win.ViewModel.SetActive(shouldShow);
        }

        UpdateEnginePauseState();
    }

    public void OnThemeChanged(bool isLightTheme)
    {
        if (_host is null)
            return;

        foreach (var win in _windows)
        {
            win.ViewModel.ApplyTheme(isLightTheme);
            _host.ApplyBackdrop(win, win.ViewModel.EnableBlur, win.ViewModel.CornerStyle);
        }
    }

    public void OnExplorerRestarted()
    {
        if (_host is null)
            return;

        foreach (var win in _windows)
        {
            _host.AttachToDesktopLayer(win);
            _host.ApplyBackdrop(win, win.ViewModel.EnableBlur, win.ViewModel.CornerStyle);
        }
    }

    public void SyncAllFromConfigLayout()
    {
        if (_host is null)
            return;

        foreach (var win in _windows)
        {
            var clamped = _host.ClampToVisibleMonitors(new WidgetRect(
                win.ViewModel.Config.X,
                win.ViewModel.Config.Y,
                win.ViewModel.Config.Width,
                win.ViewModel.Config.Height));
            win.ViewModel.Config.X = clamped.X;
            win.ViewModel.Config.Y = clamped.Y;
            win.ViewModel.Config.Width = clamped.Width;
            win.ViewModel.Config.Height = clamped.Height;
            win.ViewModel.SyncFromConfigLayout();
            win.RefreshDisplayMetrics();
        }

        ApplyVisibilityAndPage();
    }

    private void CreateWindowForConfig(WidgetInstanceConfig cfg)
    {
        if (_host is null)
            return;

        WidgetViewModelBase vm = cfg.Kind switch
        {
            PrecursorWidgetKind.Weather => new WeatherWidgetViewModel(cfg, _host, _weatherService, _locationService),
            _ => new SystemPerfWidgetViewModel(cfg, _host, _perfEngine)
        };

        var win = new WidgetWindow(vm, _host);
        _windows.Add(win);
        var shouldShow = _host.AreWidgetsVisible && cfg.PageIndex == _host.ActivePageIndex;
        if (shouldShow)
        {
            win.Show();
        }
        else
        {
            win.Visibility = Visibility.Collapsed;
            vm.SetActive(false);
        }
    }

    private void UpdateEnginePauseState()
    {
        var hasVisiblePerfWidget = _windows.Any(w =>
            w.Visibility == Visibility.Visible && w.ViewModel.Kind == PrecursorWidgetKind.SystemPerf);
        _perfEngine.SetPaused(!hasVisiblePerfWidget);
    }

    private void CloseAllWindows()
    {
        foreach (var win in _windows.ToList())
            win.Close();
        _windows.Clear();
        _perfEngine.SetPaused(true);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CloseAllWindows();
    }
}
