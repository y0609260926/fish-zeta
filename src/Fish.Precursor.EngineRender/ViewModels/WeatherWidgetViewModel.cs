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
    string TempRangeText);

public sealed partial class WeatherWidgetViewModel : WidgetViewModelBase
{
    private readonly IWeatherService _weatherService;
    private readonly ILocationService _locationService;
    private readonly DispatcherTimer _refreshTimer;
    private CancellationTokenSource _cts = new();
    private GeoLocation? _activeLocation;
    private bool _isActive = true;
    private bool _disposed;

    public override double MinWidth => 296;
    public override double MinHeight => 224;

    [ObservableProperty]
    public partial string LocationText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TemperatureText { get; set; } = "--°";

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
    public string AutoLocateButtonLabel => IsChineseUi ? "自动定位当前位置" : "Detect current location";
    public string AutoLocateTooltip => IsChineseUi ? "自动定位" : "Auto-locate";
    public string SearchCityTooltip => IsChineseUi ? "切换城市" : "Change city";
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

        _activeLocation = config.TryGetSavedLocation();
        LocationText = _activeLocation?.DisplayName ?? (IsChineseUi ? "未选择城市" : "No city selected");
        ConditionText = IsChineseUi ? "正在加载..." : "Loading...";

        var refreshMinutes = Math.Clamp(config.WeatherRefreshMinutes, 5, 180);
        _refreshTimer = new DispatcherTimer(
            TimeSpan.FromMinutes(refreshMinutes),
            DispatcherPriority.Background,
            (_, _) => _ = RefreshInternalAsync(forceRefresh: false),
            dispatcher ?? Dispatcher.CurrentDispatcher);

        _refreshTimer.Start();
        _ = InitializeWeatherAsync();
    }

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
            StatusMessage = IsChineseUi ? "点击搜索图标选择城市" : "Click search to choose a city";
            ConditionText = string.Empty;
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
        StatusMessage = string.Empty;
        try
        {
            var lang = IsChineseUi ? "zh" : "en";
            var results = await _locationService.SearchCitiesAsync(query, lang, maxResults: 5, _cts.Token);
            SearchResults.Clear();
            foreach (var loc in results)
                SearchResults.Add(loc);

            if (results.Count == 0)
                StatusMessage = IsChineseUi ? "未找到匹配城市" : "No matching cities found";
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

        await RefreshInternalAsync(forceRefresh: true);
    }

    [RelayCommand]
    private async Task DetectLocationAsync()
    {
        if (_disposed)
            return;

        IsLoading = true;
        StatusMessage = IsChineseUi ? "正在定位..." : "Locating...";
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
                await RefreshInternalAsync(forceRefresh: true);
            }
            else if (result.Status == LocationDetectionStatus.PermissionDenied)
            {
                StatusMessage = IsChineseUi
                    ? "位置权限被关闭，请手动搜索城市"
                    : "Location denied. Search a city manually.";
                IsSearchOpen = true;
            }
            else
            {
                StatusMessage = IsChineseUi
                    ? "定位失败，请手动搜索城市"
                    : "Location unavailable. Search a city.";
                IsSearchOpen = true;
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
        StatusMessage = string.Empty;
        try
        {
            var snapshot = await _weatherService.GetWeatherAsync(_activeLocation, forceRefresh, _cts.Token);
            if (snapshot is not null)
            {
                ApplyWeather(snapshot);
            }
            else
            {
                StatusMessage = IsChineseUi ? "无法获取天气数据，请稍后重试" : "Weather unavailable. Retry later.";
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
        StatusMessage = string.Empty;
        LocationText = snapshot.Location.DisplayName;
        TemperatureText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snapshot.TemperatureC):0}°");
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
        var count = 0;
        TodayRangeText = string.Empty;
        foreach (var day in snapshot.DailyForecast)
        {
            if (count == 0)
            {
                TodayRangeText = IsChineseUi
                    ? string.Create(CultureInfo.InvariantCulture, $"最高 {Math.Round(day.TempMaxC):0}°  最低 {Math.Round(day.TempMinC):0}°")
                    : string.Create(CultureInfo.InvariantCulture, $"H:{Math.Round(day.TempMaxC):0}°  L:{Math.Round(day.TempMinC):0}°");
            }

            if (count >= 3)
                break;

            var label = FormatDayLabel(day.Date, today, culture);
            var range = string.Create(
                CultureInfo.InvariantCulture,
                $"{Math.Round(day.TempMinC):0}° / {Math.Round(day.TempMaxC):0}°");
            Forecasts.Add(new ForecastDisplayItem(
                label,
                WeatherCodeCatalog.GetIconKind(day.WeatherCode, isDay: true),
                range));
            count++;
        }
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
        _cts.Cancel();
        _cts.Dispose();
        base.Dispose();
    }
}
