using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.EngineRender.Controls;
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
    double BarWidthRatio,
    double? CurrentPositionRatio = null,
    string? PrecipText = null,
    double ScaleMinC = 0.0,
    double ScaleMaxC = 35.0);

public sealed partial class WeatherWidgetViewModel : WidgetViewModelBase
{
    private readonly IWeatherService _weatherService;
    private readonly ILocationService _locationService;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _statusDismissTimer;
    private CancellationTokenSource _cts = new();
    private GeoLocation? _activeLocation;
    private WeatherSnapshot? _lastSnapshot;
    private bool _isActive = true;
    private bool _disposed;

    public override double MinWidth => 220;
    public override double MinHeight => 112;

    protected override bool UsesTransparentHostSurface
        => Config.WeatherBackdropMode == WeatherBackdropMode.Atmospheric;

    protected override bool UsesDarkOverlayChrome
        => Config.WeatherBackdropMode == WeatherBackdropMode.Atmospheric;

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
    public partial string UvIndexText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasUvData { get; set; }

    [ObservableProperty]
    public partial string CompactSecondaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UpdatedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UpdatedShortText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TodayRangeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConditionSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasWeatherData { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowForecastTabs))]
    public partial bool HasHourlyData { get; set; }

    [ObservableProperty]
    public partial bool IsHourlyTabSelected { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<HourlyChartPoint> HourlyPoints { get; set; } = [];

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial WeatherTemperatureUnit TemperatureUnit { get; set; } = WeatherTemperatureUnit.Celsius;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAtmosphericMode))]
    public partial WeatherBackdropMode BackdropMode { get; set; } = WeatherBackdropMode.Atmospheric;

    [ObservableProperty]
    public partial int RefreshMinutes { get; set; } = 30;

    // Adaptive ink & glass brushes (seamlessly support Atmospheric Sky, Dark Fluent, and Light Fluent)
    [ObservableProperty]
    public partial Brush WeatherPrimaryTextBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush WeatherSecondaryTextBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush WeatherMutedTextBrush { get; set; } = Brushes.LightGray;

    [ObservableProperty]
    public partial Brush WeatherWellBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush WeatherHairlineBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush WeatherRangeTrackBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush WeatherChartLineBrush { get; set; } = Brushes.SkyBlue;

    [ObservableProperty]
    public partial Brush WeatherRainBrush { get; set; } = Brushes.SkyBlue;

    [ObservableProperty]
    public partial Brush WeatherHoverFillBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush WeatherPressedFillBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush WeatherToastBackgroundBrush { get; set; } = Brushes.Black;

    [ObservableProperty]
    public partial Brush WeatherToastBorderBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial bool UseLightGlyphContrast { get; set; }

    // Responsive hero typography scales smoothly with widget logical dimensions so the
    // current temperature remains the unmistakable centerpiece across every tier & aspect ratio.
    [ObservableProperty]
    public partial double CompactHeroFontSize { get; set; } = 44.0;

    [ObservableProperty]
    public partial double CompactHeroLineHeight { get; set; } = 44.0;

    [ObservableProperty]
    public partial double CompactHeroDegreeSize { get; set; } = 21.0;

    [ObservableProperty]
    public partial double StandardHeroFontSize { get; set; } = 62.0;

    [ObservableProperty]
    public partial double StandardHeroLineHeight { get; set; } = 62.0;

    [ObservableProperty]
    public partial double StandardHeroDegreeSize { get; set; } = 26.0;

    [ObservableProperty]
    public partial double ExpandedHeroFontSize { get; set; } = 68.0;

    [ObservableProperty]
    public partial double ExpandedHeroLineHeight { get; set; } = 68.0;

    [ObservableProperty]
    public partial double ExpandedHeroDegreeSize { get; set; } = 28.0;

    public bool IsAtmosphericMode => BackdropMode == WeatherBackdropMode.Atmospheric;
    public bool ShowForecastTabs => HasWeatherData && HasHourlyData;

    public ObservableCollection<ForecastDisplayItem> Forecasts { get; } = [];
    public ObservableCollection<ForecastDisplayItem> ExpandedForecasts { get; } = [];
    public ObservableCollection<GeoLocation> SearchResults { get; } = [];

    public string FeelsLikeLabel => IsChineseUi ? "体感" : "Feels";
    public string HumidityLabel => IsChineseUi ? "湿度" : "Humidity";
    public string WindLabel => IsChineseUi ? "风速" : "Wind";
    public string UvLabel => "UV";
    public string DailyTabLabel => IsChineseUi ? "3日" : "3-Day";
    public string HourlyTabLabel => IsChineseUi ? "逐时" : "Hourly";
    public string HourlySectionLabel => IsChineseUi ? "未来逐时" : "Next Hours";
    public string SearchPlaceholder => IsChineseUi ? "输入城市名，如 北京 / 上海..." : "Search city, e.g. Tokyo...";
    public string SearchButtonLabel => IsChineseUi ? "搜索" : "Search";
    public string BackButtonLabel => IsChineseUi ? "返回" : "Back";
    public string AutoLocateButtonLabel => IsChineseUi ? "自动定位当前位置" : "Detect current location";
    public string AutoLocateTooltip => IsChineseUi ? "自动定位" : "Auto-locate";
    public string SearchCityTooltip => IsChineseUi ? "点击切换城市" : "Click to change city";
    public string RefreshTooltip => IsChineseUi ? "刷新天气" : "Refresh";

    // Widget-specific settings labels
    public string SurfaceStyleLabel => IsChineseUi ? "表面材质" : "Surface";
    public string SurfaceAtmosphericLabel => IsChineseUi ? "天色玻璃" : "Sky Glass";
    public string SurfaceFluentLabel => IsChineseUi ? "原生亚克力" : "Fluent";
    public string TemperatureUnitLabel => IsChineseUi ? "温度单位" : "Unit";
    public string RefreshIntervalLabel => IsChineseUi ? "刷新间隔" : "Refresh";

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

        TemperatureUnit = Enum.IsDefined(config.WeatherTempUnit) ? config.WeatherTempUnit : WeatherTemperatureUnit.Celsius;
        BackdropMode = Enum.IsDefined(config.WeatherBackdropMode) ? config.WeatherBackdropMode : WeatherBackdropMode.Atmospheric;
        RefreshMinutes = Math.Clamp(config.WeatherRefreshMinutes <= 0 ? 30 : config.WeatherRefreshMinutes, 5, 180);
        RebuildThemeBrushes();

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

        _refreshTimer = new DispatcherTimer(
            TimeSpan.FromMinutes(RefreshMinutes),
            DispatcherPriority.Background,
            (_, _) => _ = RefreshInternalAsync(forceRefresh: false),
            uiDispatcher);

        _refreshTimer.Start();
        _ = InitializeWeatherAsync();
    }

    protected override (double Width, double Height) GetPresetSize(WidgetSizePreset preset) => preset switch
    {
        WidgetSizePreset.Compact => (264, 128),
        WidgetSizePreset.Expanded => (396, 396),
        _ => (344, 276)
    };

    protected override (double Width, double Height) GetMinLogicalSizeForTier(WidgetLayoutTier tier) => tier switch
    {
        WidgetLayoutTier.Compact => (MinWidth, MinHeight),
        WidgetLayoutTier.Expanded => (336, 356),
        _ => (268, 218)
    };

    protected override WidgetLayoutTier ComputeLayoutTier(double width, double height)
    {
        if (height < 218 || width < 268)
            return WidgetLayoutTier.Compact;
        if (height >= 356 && width >= 336)
            return WidgetLayoutTier.Expanded;
        return WidgetLayoutTier.Standard;
    }

    protected override void OnLogicalSizeChanged(double logicalWidth, double logicalHeight, WidgetLayoutTier tier)
    {
        var compactTemp = Math.Round(Math.Clamp(44.0 + (logicalHeight - 128.0) * 0.16, 38.0, 56.0));
        CompactHeroFontSize = compactTemp;
        CompactHeroLineHeight = compactTemp;
        CompactHeroDegreeSize = Math.Round(compactTemp * 0.48);

        var standardBase = 62.0 + (logicalHeight - 276.0) * 0.28;
        var standardWidthCap = Math.Max(48.0, logicalWidth * 0.23);
        var standardTemp = Math.Round(Math.Clamp(Math.Min(standardBase, standardWidthCap), 48.0, 76.0));
        StandardHeroFontSize = standardTemp;
        StandardHeroLineHeight = standardTemp;
        StandardHeroDegreeSize = Math.Round(standardTemp * 0.42);

        var expandedBase = 68.0 + (logicalHeight - 396.0) * 0.20;
        var expandedWidthCap = Math.Max(58.0, logicalWidth * 0.22);
        var expandedTemp = Math.Round(Math.Clamp(Math.Min(expandedBase, expandedWidthCap), 58.0, 88.0));
        ExpandedHeroFontSize = expandedTemp;
        ExpandedHeroLineHeight = expandedTemp;
        ExpandedHeroDegreeSize = Math.Round(expandedTemp * 0.41);
    }

    protected override void OnBeforeSettingsOpen()
    {
        if (IsSearchOpen)
        {
            IsSearchOpen = false;
            SearchResults.Clear();
            SearchQuery = string.Empty;
        }
    }

    public override bool HandleEscapeKey()
    {
        if (base.HandleEscapeKey())
            return true;

        if (IsSearchOpen)
        {
            IsSearchOpen = false;
            SearchResults.Clear();
            SearchQuery = string.Empty;
            return true;
        }

        return false;
    }

    protected override void RebuildThemeBrushes()
    {
        base.RebuildThemeBrushes();

        var atmospheric = Config.WeatherBackdropMode == WeatherBackdropMode.Atmospheric;
        if (atmospheric)
        {
            UseLightGlyphContrast = false;
            WeatherPrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(248, 255, 255, 255));
            WeatherSecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(220, 255, 255, 255));
            WeatherMutedTextBrush = CreateFrozenBrush(Color.FromArgb(156, 255, 255, 255));
            WeatherWellBrush = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
            WeatherHairlineBrush = CreateFrozenBrush(Color.FromArgb(30, 255, 255, 255));
            WeatherRangeTrackBrush = CreateFrozenBrush(Color.FromArgb(56, 0, 0, 0));
            WeatherChartLineBrush = CreateFrozenBrush(Color.FromRgb(147, 218, 253));
            WeatherRainBrush = CreateFrozenBrush(Color.FromRgb(125, 211, 252));
            WeatherHoverFillBrush = CreateFrozenBrush(Color.FromArgb(32, 255, 255, 255));
            WeatherPressedFillBrush = CreateFrozenBrush(Color.FromArgb(50, 255, 255, 255));
            WeatherToastBackgroundBrush = CreateFrozenBrush(Color.FromArgb(228, 17, 22, 34));
            WeatherToastBorderBrush = CreateFrozenBrush(Color.FromArgb(48, 255, 255, 255));
        }
        else if (IsLightTheme)
        {
            UseLightGlyphContrast = true;
            WeatherPrimaryTextBrush = PrimaryTextBrush;
            WeatherSecondaryTextBrush = SecondaryTextBrush;
            WeatherMutedTextBrush = MutedTextBrush;
            WeatherWellBrush = CardTileBrush;
            WeatherHairlineBrush = DividerBrush;
            WeatherRangeTrackBrush = TrackBrush;
            WeatherChartLineBrush = CreateFrozenBrush(Color.FromRgb(0, 103, 192));
            WeatherRainBrush = CreateFrozenBrush(Color.FromRgb(2, 132, 199));
            WeatherHoverFillBrush = ControlHoverBrush;
            WeatherPressedFillBrush = ControlPressedBrush;
            WeatherToastBackgroundBrush = CreateFrozenBrush(Color.FromArgb(242, 255, 255, 255));
            WeatherToastBorderBrush = CreateFrozenBrush(Color.FromArgb(34, 0, 0, 0));
        }
        else
        {
            UseLightGlyphContrast = false;
            WeatherPrimaryTextBrush = PrimaryTextBrush;
            WeatherSecondaryTextBrush = SecondaryTextBrush;
            WeatherMutedTextBrush = MutedTextBrush;
            WeatherWellBrush = CardTileBrush;
            WeatherHairlineBrush = DividerBrush;
            WeatherRangeTrackBrush = TrackBrush;
            WeatherChartLineBrush = CreateFrozenBrush(Color.FromRgb(96, 205, 255));
            WeatherRainBrush = CreateFrozenBrush(Color.FromRgb(96, 189, 255));
            WeatherHoverFillBrush = ControlHoverBrush;
            WeatherPressedFillBrush = ControlPressedBrush;
            WeatherToastBackgroundBrush = CreateFrozenBrush(Color.FromArgb(232, 24, 27, 34));
            WeatherToastBorderBrush = CreateFrozenBrush(Color.FromArgb(42, 255, 255, 255));
        }
    }

    [RelayCommand]
    public void SetBackdropMode(WeatherBackdropMode mode)
    {
        if (!Enum.IsDefined(mode) || BackdropMode == mode)
            return;

        Config.WeatherBackdropMode = mode;
        BackdropMode = mode;
        RebuildThemeBrushes();
        RaiseBackdropChanged();
        Host.NotifyConfigChanged();
    }

    [RelayCommand]
    public void SetTemperatureUnit(WeatherTemperatureUnit unit)
    {
        if (!Enum.IsDefined(unit) || TemperatureUnit == unit)
            return;

        TemperatureUnit = unit;
        Config.WeatherTempUnit = unit;
        if (_lastSnapshot is not null)
            ApplyWeather(_lastSnapshot);
        Host.NotifyConfigChanged();
    }

    [RelayCommand]
    public void SetRefreshInterval(int minutes)
    {
        var clamped = Math.Clamp(minutes, 5, 180);
        if (RefreshMinutes == clamped && Config.WeatherRefreshMinutes == clamped)
            return;

        RefreshMinutes = clamped;
        Config.WeatherRefreshMinutes = clamped;
        _refreshTimer.Interval = TimeSpan.FromMinutes(clamped);
        Host.NotifyConfigChanged();
    }

    [RelayCommand]
    private void SelectDailyTab() => IsHourlyTabSelected = false;

    [RelayCommand]
    private void SelectHourlyTab()
    {
        if (HasHourlyData)
            IsHourlyTabSelected = true;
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
        base.RefreshNow();
        _ = RefreshInternalAsync(forceRefresh: true);
    }

    [RelayCommand]
    private void ToggleSearch()
    {
        if (IsSettingsOpen)
            IsSettingsOpen = false;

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
        _lastSnapshot = snapshot;
        HasWeatherData = true;
        ClearStatus();
        LocationText = snapshot.Location.DisplayName;

        var tempDisplay = ConvertTemperature(snapshot.TemperatureC);
        var roundedTemp = Math.Round(tempDisplay);
        TemperatureNumberText = string.Create(CultureInfo.InvariantCulture, $"{roundedTemp:0}");
        TemperatureText = $"{TemperatureNumberText}°";
        IconKind = WeatherCodeCatalog.GetIconKind(snapshot.WeatherCode, snapshot.IsDay);

        var culture = IsChineseUi ? CultureInfo.GetCultureInfo("zh-Hans") : CultureInfo.GetCultureInfo("en");
        ConditionText = WeatherCodeCatalog.GetDescription(snapshot.WeatherCode, culture);

        var apparentDisplay = Math.Round(ConvertTemperature(snapshot.ApparentTemperatureC));
        ApparentTempText = string.Create(CultureInfo.InvariantCulture, $"{apparentDisplay:0}°");
        HumidityText = $"{snapshot.RelativeHumidityPercent}%";
        CompactSecondaryText = $"{FeelsLikeLabel} {ApparentTempText} · {HumidityText}";

        var compass = FormatWindDirection(snapshot.WindDirectionDegrees, IsChineseUi);
        var windVal = TemperatureUnit == WeatherTemperatureUnit.Fahrenheit
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snapshot.WindSpeedKmh * 0.621371):0} mph")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snapshot.WindSpeedKmh):0} km/h");
        WindText = string.IsNullOrEmpty(compass) ? windVal : $"{windVal} {compass}";

        if (snapshot.UvIndex is double uv)
        {
            HasUvData = true;
            UvIndexText = FormatUvIndex(uv, IsChineseUi);
        }
        else
        {
            HasUvData = false;
            UvIndexText = string.Empty;
        }

        var localTime = snapshot.FetchedUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        UpdatedShortText = localTime;
        UpdatedText = snapshot.FromCache
            ? (IsChineseUi ? $"缓存 {localTime}" : $"Cached {localTime}")
            : (IsChineseUi ? $"更新 {localTime}" : $"Updated {localTime}");

        // Hourly chart points
        if (snapshot.HourlyForecast is { Count: >= 2 } hourly)
        {
            var pts = new List<HourlyChartPoint>(hourly.Count);
            foreach (var h in hourly)
            {
                var hTemp = ConvertTemperature(h.TemperatureC);
                pts.Add(new HourlyChartPoint(
                    TimeLabel: h.Time.ToString("HH:mm", CultureInfo.InvariantCulture),
                    TemperatureValue: hTemp,
                    TemperatureLabel: string.Create(CultureInfo.InvariantCulture, $"{Math.Round(hTemp):0}°"),
                    PrecipitationProbability: h.PrecipitationProbability));
            }
            HourlyPoints = pts;
            HasHourlyData = true;
        }
        else
        {
            HourlyPoints = [];
            HasHourlyData = false;
            IsHourlyTabSelected = false;
        }

        // Daily forecasts (3-day for Standard, 5-day for Expanded)
        Forecasts.Clear();
        ExpandedForecasts.Clear();
        var today = DateOnly.FromDateTime(DateTime.Now);
        TodayRangeText = string.Empty;

        var allDays = snapshot.DailyForecast.Take(5).ToList();
        if (allDays.Count > 0)
        {
            var first = allDays[0];
            TodayRangeText = string.Create(
                CultureInfo.InvariantCulture,
                $"{Math.Round(ConvertTemperature(first.TempMinC)):0}° / {Math.Round(ConvertTemperature(first.TempMaxC)):0}°");

            PopulateForecastCollection(Forecasts, allDays.Take(3).ToList(), snapshot.TemperatureC, today, culture);
            PopulateForecastCollection(ExpandedForecasts, allDays, snapshot.TemperatureC, today, culture);
        }

        ConditionSummaryText = string.IsNullOrEmpty(TodayRangeText)
            ? ConditionText
            : $"{ConditionText} · {TodayRangeText}";
    }

    internal static (double ScaleMinC, double ScaleMaxC) ComputeFlexibleTemperatureScale(
        IReadOnlyList<DailyForecastItem> slice,
        double? currentTempC = null)
    {
        if (slice.Count == 0)
            return (0.0, 20.0);

        var rawMin = double.PositiveInfinity;
        var rawMax = double.NegativeInfinity;
        foreach (var day in slice)
        {
            if (day.TempMinC < rawMin) rawMin = day.TempMinC;
            if (day.TempMaxC > rawMax) rawMax = day.TempMaxC;
        }

        if (currentTempC is double cur && double.IsFinite(cur))
        {
            if (cur < rawMin) rawMin = cur;
            if (cur > rawMax) rawMax = cur;
        }

        var rawSpan = Math.Max(0.0, rawMax - rawMin);
        var margin = Math.Clamp(rawSpan * 0.10, 0.8, 2.2);
        var effectiveSpan = Math.Max(8.0, rawSpan + margin * 2.0);
        var center = (rawMin + rawMax) * 0.5;
        return (center - effectiveSpan * 0.5, center + effectiveSpan * 0.5);
    }

    private void PopulateForecastCollection(
        ObservableCollection<ForecastDisplayItem> target,
        List<DailyForecastItem> slice,
        double currentTempC,
        DateOnly today,
        CultureInfo culture)
    {
        if (slice.Count == 0)
            return;

        var hasToday = slice.Any(d => d.Date == today) || slice.Count > 0;
        var (scaleMin, scaleMax) = ComputeFlexibleTemperatureScale(slice, hasToday ? currentTempC : null);
        var span = Math.Max(1.0, scaleMax - scaleMin);

        for (var i = 0; i < slice.Count; i++)
        {
            var day = slice[i];
            var label = FormatDayLabel(day.Date, today, culture);
            var minStr = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(ConvertTemperature(day.TempMinC)):0}°");
            var maxStr = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(ConvertTemperature(day.TempMaxC)):0}°");

            var dayMin = Math.Min(day.TempMinC, day.TempMaxC);
            var dayMax = Math.Max(day.TempMinC, day.TempMaxC);
            var startRatio = Math.Clamp((dayMin - scaleMin) / span, 0.0, 1.0);
            var endRatio = Math.Clamp((dayMax - scaleMin) / span, startRatio, 1.0);
            var widthRatio = Math.Max(0.0, endRatio - startRatio);

            double? currentPos = (i == 0 || day.Date == today)
                ? Math.Clamp((currentTempC - scaleMin) / span, startRatio, endRatio)
                : null;

            string? precipText = day.PrecipitationProbabilityMax is int p && p >= 20
                ? $"{p}%"
                : null;

            target.Add(new ForecastDisplayItem(
                label,
                WeatherCodeCatalog.GetIconKind(day.WeatherCode, isDay: true),
                minStr,
                maxStr,
                startRatio,
                widthRatio,
                currentPos,
                precipText,
                scaleMin,
                scaleMax));
        }
    }

    internal double ConvertTemperature(double celsius)
        => TemperatureUnit == WeatherTemperatureUnit.Fahrenheit
            ? celsius * 9.0 / 5.0 + 32.0
            : celsius;

    internal static string FormatWindDirection(int? degrees, bool isZh)
    {
        if (!degrees.HasValue)
            return string.Empty;

        var idx = (int)Math.Round((((degrees.Value % 360) + 360) % 360) / 45.0) % 8;
        if (isZh)
            return idx switch { 0 => "北", 1 => "东北", 2 => "东", 3 => "东南", 4 => "南", 5 => "西南", 6 => "西", _ => "西北" };
        return idx switch { 0 => "N", 1 => "NE", 2 => "E", 3 => "SE", 4 => "S", 5 => "SW", 6 => "W", _ => "NW" };
    }

    internal static string FormatUvIndex(double uv, bool isZh)
    {
        var rounded = Math.Round(uv);
        var level = uv switch
        {
            < 3 => isZh ? "弱" : "Low",
            < 6 => isZh ? "中等" : "Mod",
            < 8 => isZh ? "强" : "High",
            < 11 => isZh ? "很强" : "V.High",
            _ => isZh ? "极强" : "Extr"
        };
        return string.Create(CultureInfo.InvariantCulture, $"{rounded:0} {level}");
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
