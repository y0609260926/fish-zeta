using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.Kernel.Location;
using Fish.Precursor.Kernel.Models;
using Fish.Precursor.Kernel.Weather;

namespace Fish.Precursor.EngineRender.ViewModels;

public sealed record ForecastDisplayItem(
    string DayLabel,
    WeatherIconKind IconKind,
    string MinTempText,
    string MaxTempText,
    double BarOffsetRatio,
    double BarWidthRatio);

public sealed partial class WeatherWidgetViewModel : WidgetViewModelBase
{
    private readonly IWeatherService _weatherService;
    private readonly ILocationService _locationService;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _statusDismissTimer;
    private CancellationTokenSource _cts = new();
    private GeoLocation? _activeLocation;
    private bool _isActive = true;
    private bool _disposed;

    public override double MinWidth => 286;
    public override double MinHeight => 216;
    protected override bool UsesTransparentHostSurface => true;
    protected override bool UsesDarkOverlayChrome => true;

    [ObservableProperty]
    public partial string LocationText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TemperatureText { get; set; } = "--°";

    [ObservableProperty]
    public partial string TemperatureNumberText { get; set; } = "--";

    [ObservableProperty]
    public partial string ConditionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial WeatherIconKind IconKind { get; set; } = WeatherIconKind.PartlyCloudy;

    [ObservableProperty]
    public partial string ApparentTempText { get; set; } = "--°";

    [ObservableProperty]
    public partial string HumidityText { get; set; } = "--%";

    [ObservableProperty]
    public partial string WindText { get; set; } = "-- km/h";

    [ObservableProperty]
    public partial string UpdatedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TodayRangeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConditionSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasWeatherData { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    public ObservableCollection<ForecastDisplayItem> Forecasts { get; } = [];
    public ObservableCollection<GeoLocation> SearchResults { get; } = [];

    public string FeelsLikeLabel => IsChineseUi ? "体感" : "Feels";
    public string HumidityLabel => IsChineseUi ? "湿度" : "Humidity";
    public string WindLabel => IsChineseUi ? "风速" : "Wind";
    public string SearchPlaceholder => IsChineseUi ? "输入城市名，如 北京 / 上海..." : "Search city, e.g. Tokyo...";
    public string SearchButtonLabel => IsChineseUi ? "搜索" : "Search";
    public string BackButtonLabel => IsChineseUi ? "返回" : "Back";
    public string AutoLocateButtonLabel => IsChineseUi ? "自动定位当前位置" : "Detect current location";
    public string AutoLocateTooltip => IsChineseUi ? "自动定位" : "Auto-locate";
    public string SearchCityTooltip => IsChineseUi ? "点击切换城市" : "Click to change city";
    public string RefreshTooltip => IsChineseUi ? "刷新天气" : "Refresh";

    public WeatherWidgetViewModel(
        WidgetInstanceConfig config,
        IWidgetHostContext host,
        IWeatherService weatherService,
        ILocationService locationService,
        Dispatcher? dispatcher = null)
        : base(config, host)
    {
        _weatherService = weatherService;
        _locationService = locationService;

        var uiDispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;

        _activeLocation = config.TryGetSavedLocation();
        LocationText = _activeLocation?.DisplayName ?? (IsChineseUi ? "选择城市" : "Select City");
        ConditionText = IsChineseUi ? "加载中..." : "Loading...";
        ConditionSummaryText = ConditionText;

        _statusDismissTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(4),
            DispatcherPriority.Background,
            (s, _) =>
            {
                (s as DispatcherTimer)?.Stop();
                StatusMessage = string.Empty;
            },
            uiDispatcher);

        var refreshMinutes = Math.Clamp(config.WeatherRefreshMinutes, 5, 180);
        _refreshTimer = new DispatcherTimer(
            TimeSpan.FromMinutes(refreshMinutes),
            DispatcherPriority.Background,
            (_, _) => _ = RefreshInternalAsync(forceRefresh: false),
            uiDispatcher);

        _refreshTimer.Start();
        _ = InitializeWeatherAsync();
    }

    private void ShowTransientStatus(string message, bool autoDismiss = true)
    {
        _statusDismissTimer.Stop();
        StatusMessage = message;
        if (autoDismiss && !string.IsNullOrWhiteSpace(message))
            _statusDismissTimer.Start();
    }

    private void ClearStatus()
    {
        _statusDismissTimer.Stop();
        StatusMessage = string.Empty;
    }

    [RelayCommand]
    private void DismissStatus() => ClearStatus();

    private async Task InitializeWeatherAsync()
    {
        if (_disposed)
            return;

        if (_activeLocation is not null)
        {
            await RefreshInternalAsync(forceRefresh: false);
            return;
        }

        if (Config.WeatherAutoDetect)
        {
            await DetectLocationAsync();
        }
        else
        {
            ConditionText = IsChineseUi ? "点击上方城市名搜索" : "Click city name to search";
            ConditionSummaryText = ConditionText;
        }
    }

    public override void SetActive(bool active)
    {
        _isActive = active;
        if (_disposed)
            return;

        if (active)
        {
            if (!_refreshTimer.IsEnabled)
                _refreshTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    public override void RefreshNow()
    {
        _ = RefreshInternalAsync(forceRefresh: true);
    }

    [RelayCommand]
    private void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        ClearStatus();
        if (!IsSearchOpen)
        {
            SearchResults.Clear();
            SearchQuery = string.Empty;
        }
    }

    [RelayCommand]
    private async Task SearchCitiesAsync()
    {
        var query = SearchQuery?.Trim();
        if (string.IsNullOrEmpty(query) || _disposed)
            return;

        IsSearching = true;
        ClearStatus();
        try
        {
            var lang = IsChineseUi ? "zh" : "en";
            var results = await _locationService.SearchCitiesAsync(query, lang, maxResults: 5, _cts.Token);
            SearchResults.Clear();
            foreach (var loc in results)
                SearchResults.Add(loc);

            if (results.Count == 0)
                ShowTransientStatus(IsChineseUi ? "未找到匹配城市" : "No matching cities found");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsSearching = false;
        }
    }

    [RelayCommand]
    private async Task SelectCityAsync(GeoLocation? location)
    {
        if (location is null || _disposed)
            return;

        _activeLocation = location;
        Config.SetSavedLocation(location);
        Config.WeatherAutoDetect = false;
        Host.NotifyConfigChanged();

        LocationText = location.DisplayName;
        IsSearchOpen = false;
        SearchResults.Clear();
        SearchQuery = string.Empty;
        ClearStatus();

        await RefreshInternalAsync(forceRefresh: true);
    }

    [RelayCommand]
    private async Task DetectLocationAsync()
    {
        if (_disposed)
            return;

        IsLoading = true;
        ShowTransientStatus(IsChineseUi ? "正在定位..." : "Locating...", autoDismiss: false);
        try
        {
            var lang = IsChineseUi ? "zh" : "en";
            var result = await _locationService.DetectCurrentLocationAsync(lang, allowIpFallback: true, _cts.Token);
            if (result.Location is not null)
            {
                _activeLocation = result.Location;
                Config.SetSavedLocation(result.Location);
                Config.WeatherAutoDetect = true;
                Host.NotifyConfigChanged();

                LocationText = result.Location.DisplayName;
                IsSearchOpen = false;
                ClearStatus();
                await RefreshInternalAsync(forceRefresh: true);
            }
            else if (result.Status == LocationDetectionStatus.PermissionDenied)
            {
                ShowTransientStatus(IsChineseUi
                    ? "系统定位未开启，请搜索城市"
                    : "Location denied. Search a city.");
                IsSearchOpen = true;
            }
            else
            {
                ShowTransientStatus(IsChineseUi
                    ? "自动定位失败，请搜索城市"
                    : "Location unavailable. Search a city.");
                IsSearchOpen = true;
            }
        }
        catch (OperationCanceledException)
        {
            ClearStatus();
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private Task RefreshWeatherAsync() => RefreshInternalAsync(forceRefresh: true);

    private async Task RefreshInternalAsync(bool forceRefresh)
    {
        if (_disposed || (!_isActive && !forceRefresh))
            return;

        if (_activeLocation is null)
        {
            if (forceRefresh && Config.WeatherAutoDetect)
                await DetectLocationAsync();
            return;
        }

        IsLoading = true;
        ClearStatus();
        try
        {
            var snapshot = await _weatherService.GetWeatherAsync(_activeLocation, forceRefresh, _cts.Token);
            if (snapshot is not null)
            {
                ApplyWeather(snapshot);
            }
            else
            {
                ShowTransientStatus(IsChineseUi ? "天气刷新失败，稍后重试" : "Weather unavailable. Retry later.");
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal void ApplyWeather(WeatherSnapshot snapshot)
    {
        HasWeatherData = true;
        ClearStatus();
        LocationText = snapshot.Location.DisplayName;
        var roundedTemp = Math.Round(snapshot.TemperatureC);
        TemperatureNumberText = string.Create(CultureInfo.InvariantCulture, $"{roundedTemp:0}");
        TemperatureText = $"{TemperatureNumberText}°";
        IconKind = WeatherCodeCatalog.GetIconKind(snapshot.WeatherCode, snapshot.IsDay);

        var culture = IsChineseUi ? CultureInfo.GetCultureInfo("zh-Hans") : CultureInfo.GetCultureInfo("en");
        ConditionText = WeatherCodeCatalog.GetDescription(snapshot.WeatherCode, culture);
        ApparentTempText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snapshot.ApparentTemperatureC):0}°");
        HumidityText = $"{snapshot.RelativeHumidityPercent}%";
        WindText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snapshot.WindSpeedKmh):0} km/h");

        var localTime = snapshot.FetchedUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        UpdatedText = snapshot.FromCache
            ? (IsChineseUi ? $"缓存 {localTime}" : $"Cached {localTime}")
            : (IsChineseUi ? $"更新 {localTime}" : $"Updated {localTime}");

        Forecasts.Clear();
        var today = DateOnly.FromDateTime(DateTime.Now);
        TodayRangeText = string.Empty;

        var slice = snapshot.DailyForecast.Take(3).ToList();
        if (slice.Count > 0)
        {
            var first = slice[0];
            TodayRangeText = string.Create(
                CultureInfo.InvariantCulture,
                $"{Math.Round(first.TempMinC):0}° / {Math.Round(first.TempMaxC):0}°");

            var globalMin = slice.Min(d => d.TempMinC);
            var globalMax = slice.Max(d => d.TempMaxC);
            var span = Math.Max(1.0, globalMax - globalMin);

            foreach (var day in slice)
            {
                var label = FormatDayLabel(day.Date, today, culture);
                var minStr = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(day.TempMinC):0}°");
                var maxStr = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(day.TempMaxC):0}°");
                var startRatio = Math.Clamp((day.TempMinC - globalMin) / span, 0.0, 0.85);
                var widthRatio = Math.Clamp((day.TempMaxC - day.TempMinC) / span, 0.15, 1.0 - startRatio);

                Forecasts.Add(new ForecastDisplayItem(
                    label,
                    WeatherCodeCatalog.GetIconKind(day.WeatherCode, isDay: true),
                    minStr,
                    maxStr,
                    startRatio,
                    widthRatio));
            }
        }

        ConditionSummaryText = string.IsNullOrEmpty(TodayRangeText)
            ? ConditionText
            : $"{ConditionText} · {TodayRangeText}";
    }

    private string FormatDayLabel(DateOnly date, DateOnly today, CultureInfo culture)
    {
        if (date == today)
            return IsChineseUi ? "今天" : "Today";
        if (date == today.AddDays(1))
            return IsChineseUi ? "明天" : "Tmrw";
        return date.ToDateTime(TimeOnly.MinValue).ToString("ddd", culture);
    }

    public override void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _refreshTimer.Stop();
        _statusDismissTimer.Stop();
        _cts.Cancel();
        _cts.Dispose();
        base.Dispose();
    }
}
