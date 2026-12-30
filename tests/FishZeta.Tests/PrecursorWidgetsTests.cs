using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.EngineRender.Controls;
using Fish.Precursor.EngineRender.ViewModels;
using Fish.Precursor.Kernel.Engine;
using Fish.Precursor.Kernel.Location;
using Fish.Precursor.Kernel.Models;
using Fish.Precursor.Kernel.Weather;
using FishZeta.Models;
using FishZeta.Services;
using Windows.Devices.Geolocation;
using Xunit;

namespace FishZeta.Tests;

public sealed class PrecursorWidgetsTests
{
    [Fact]
    public void NativeSystemPerfEngine_SamplesRealCpuAndMemoryFromCppDll()
    {
        using var engine = new NativeSystemPerfEngine(TimeSpan.FromMilliseconds(500));

        Assert.True(engine.IsAvailable, $"Fish.Precursor.Engine.dll failed to load: {engine.UnavailableReason}");
        Assert.True(engine.TrySampleNow(out var snap));
        Assert.True(snap.Sequence >= 1);
        Assert.True(snap.HasCpuData);
        Assert.InRange(snap.CpuTotalPercent, 0.0, 100.0);
        Assert.True(snap.CpuLogicalCores >= 1);

        Assert.True(snap.HasMemoryData);
        Assert.True(snap.MemoryTotalBytes > 0);
        Assert.True(snap.MemoryUsedBytes <= snap.MemoryTotalBytes);
        Assert.InRange(snap.MemoryUsedPercent, 0.0, 100.0);
        Assert.True(snap.HasNetworkData);

        engine.SetPaused(true);
        engine.SetSamplingInterval(TimeSpan.FromMilliseconds(1000));
        engine.SetPaused(false);
        Assert.True(engine.TryGetSnapshot(out var cached));
        Assert.True(cached.Sequence >= snap.Sequence);
    }

    [Fact]
    public async Task OpenMeteoWeatherProvider_ParsesCurrentHourlyAndFiveDayForecast()
    {
        const string json = """
            {
              "timezone": "Asia/Shanghai",
              "current": {
                "time": "2026-12-21T14:15",
                "temperature_2m": 23.6,
                "apparent_temperature": 25.1,
                "relative_humidity_2m": 62,
                "wind_speed_10m": 11.4,
                "wind_direction_10m": 45,
                "uv_index": 4.2,
                "weather_code": 2,
                "is_day": 1
              },
              "hourly": {
                "time": [
                  "2026-12-21T13:00",
                  "2026-12-21T14:00",
                  "2026-12-21T15:00",
                  "2026-12-21T16:00",
                  "2026-12-21T17:00"
                ],
                "temperature_2m": [22.0, 23.6, 24.1, 23.0, 21.2],
                "weather_code": [2, 2, 61, 61, 3],
                "precipitation_probability": [10, 15, 65, 45, 20],
                "is_day": [1, 1, 1, 1, 0]
              },
              "daily": {
                "time": ["2026-12-21", "2026-12-22", "2026-12-23", "2026-12-24", "2026-12-25"],
                "weather_code": [2, 61, 0, 3, 71],
                "temperature_2m_min": [14.2, 12.8, 10.5, 9.0, 6.5],
                "temperature_2m_max": [24.5, 20.1, 19.3, 17.5, 13.0],
                "precipitation_probability_max": [15, 70, 5, 25, 80]
              }
            }
            """;

        using var client = new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            }));

        var provider = new OpenMeteoWeatherProvider(client);
        var loc = new GeoLocation("Shanghai", "Shanghai", "China", 31.2304, 121.4737);
        var snapshot = await provider.FetchAsync(loc);

        Assert.Equal(23.6, snapshot.TemperatureC, 1);
        Assert.Equal(25.1, snapshot.ApparentTemperatureC, 1);
        Assert.Equal(62, snapshot.RelativeHumidityPercent);
        Assert.Equal(11.4, snapshot.WindSpeedKmh, 1);
        Assert.Equal(45, snapshot.WindDirectionDegrees);
        Assert.NotNull(snapshot.UvIndex);
        Assert.Equal(4.2, snapshot.UvIndex!.Value, 1);
        Assert.Equal(2, snapshot.WeatherCode);
        Assert.True(snapshot.IsDay);
        Assert.False(snapshot.FromCache);
        Assert.Equal("Asia/Shanghai", snapshot.Location.Timezone);
        Assert.Equal(5, snapshot.DailyForecast.Count);
        Assert.Equal(61, snapshot.DailyForecast[1].WeatherCode);
        Assert.Equal(70, snapshot.DailyForecast[1].PrecipitationProbabilityMax);

        // Hourly forecast anchors to current hour (14:00), skipping 13:00
        Assert.NotNull(snapshot.HourlyForecast);
        Assert.Equal(4, snapshot.HourlyForecast!.Count);
        Assert.Equal(14, snapshot.HourlyForecast[0].Time.Hour);
        Assert.Equal(65, snapshot.HourlyForecast[1].PrecipitationProbability);
    }

    [Fact]
    public async Task PrecursorWeatherService_CachesToDiskAndFallsBackOffline()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "FishZeta_WeatherCacheTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var loc = new GeoLocation("Beijing", "Beijing", "China", 39.9042, 116.4074);
            var expected = new WeatherSnapshot(
                loc, 18.0, 17.5, 45, 9.0, 0, true, DateTimeOffset.UtcNow, false,
                [new DailyForecastItem(new DateOnly(2026, 12, 21), 0, 8.0, 19.0)]);

            var calls = 0;
            var fail = false;
            var stubProvider = new DelegateWeatherProvider((_, _) =>
            {
                calls++;
                if (fail)
                    throw new HttpRequestException("Simulated offline");
                return Task.FromResult(expected);
            });

            var service = new PrecursorWeatherService(stubProvider, tempDir, TimeSpan.FromMinutes(30));

            // 1. Live fetch
            var first = await service.GetWeatherAsync(loc, forceRefresh: false);
            Assert.NotNull(first);
            Assert.False(first!.FromCache);
            Assert.Equal(1, calls);

            // 2. Within TTL -> served from cache without calling provider
            var second = await service.GetWeatherAsync(loc, forceRefresh: false);
            Assert.NotNull(second);
            Assert.True(second!.FromCache);
            Assert.Equal(1, calls);

            // 3. New service instance (cold start from disk cache) + offline provider -> falls back to disk cache
            fail = true;
            var coldService = new PrecursorWeatherService(stubProvider, tempDir, TimeSpan.FromMinutes(30));
            var fallback = await coldService.GetWeatherAsync(loc, forceRefresh: true);
            Assert.NotNull(fallback);
            Assert.True(fallback!.FromCache);
            Assert.Equal(18.0, fallback.TemperatureC, 1);
            Assert.Equal(2, calls);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PrecursorLocationService_HandlesSearchAndPermissionFallback()
    {
        const string geoJson = """
            {
              "results": [
                {
                  "name": "Hangzhou",
                  "admin1": "Zhejiang",
                  "country": "China",
                  "latitude": 30.2741,
                  "longitude": 120.1551,
                  "timezone": "Asia/Shanghai"
                }
              ]
            }
            """;

        const string ipJson = """
            {
              "success": true,
              "city": "Shenzhen",
              "region": "Guangdong",
              "country": "China",
              "latitude": 22.5431,
              "longitude": 114.0579,
              "timezone": { "id": "Asia/Shanghai" }
            }
            """;

        using var client = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var body = req.RequestUri!.Host.Contains("open-meteo", StringComparison.OrdinalIgnoreCase) ? geoJson : ipJson;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));

        // Denied Windows Geolocation without IP fallback -> PermissionDenied
        var deniedNoFallback = new PrecursorLocationService(
            client,
            windowsGeoOverride: _ => Task.FromResult((GeolocationAccessStatus.Denied, 0.0, 0.0)));

        var cities = await deniedNoFallback.SearchCitiesAsync("Hangzhou", "en");
        Assert.Single(cities);
        Assert.Equal("Hangzhou", cities[0].Name);

        var deniedRes = await deniedNoFallback.DetectCurrentLocationAsync("en", allowIpFallback: false);
        Assert.Equal(LocationDetectionStatus.PermissionDenied, deniedRes.Status);
        Assert.Null(deniedRes.Location);

        // Denied Windows Geolocation with IP fallback -> IpFallback succeeds
        var fallbackRes = await deniedNoFallback.DetectCurrentLocationAsync("en", allowIpFallback: true);
        Assert.Equal(LocationDetectionStatus.Success, fallbackRes.Status);
        Assert.NotNull(fallbackRes.Location);
        Assert.Equal(LocationSource.IpFallback, fallbackRes.Location!.Source);
        Assert.Equal("Shenzhen", fallbackRes.Location.Name);
    }

    [Fact]
    public void AppConfigAndMonitorProfileService_PersistAndRestoreWidgets()
    {
        var cfg = new AppConfig { PageCount = 2 };
        var perfWidget = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.SystemPerf, 0, 1200, 100, isZh: true);
        var weatherWidget = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.Weather, 1, 1200, 360, isZh: true);
        weatherWidget.SetSavedLocation(new GeoLocation("Tokyo", "Tokyo", "Japan", 35.6762, 139.6503, "Asia/Tokyo"));

        cfg.Widgets.Add(perfWidget);
        cfg.Widgets.Add(weatherWidget);

        var savedCount = MonitorProfileService.SaveCurrentTopologyLayout(cfg, "dual-monitor-sig");
        Assert.Equal(2, savedCount);

        // Move widgets on a different display topology
        perfWidget.X = 100;
        perfWidget.Y = 100;
        weatherWidget.X = 200;
        weatherWidget.Y = 200;

        // Round-trip through source-generated JSON context + ConfigService.Normalize
        var bytes = ConfigService.SerializeToBytes(cfg);
        var loaded = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.AppConfig);
        Assert.NotNull(loaded);
        ConfigService.Normalize(loaded!);
        Assert.Equal(2, loaded!.Widgets.Count);
        Assert.Equal("Tokyo", loaded.Widgets[1].WeatherCityName);

        // Restore original topology layout
        Assert.True(MonitorProfileService.TryApplyTopologyLayout(loaded, "dual-monitor-sig", out var applied));
        Assert.Equal(2, applied);
        Assert.Equal(1200, loaded.Widgets[0].X);
        Assert.Equal(360, loaded.Widgets[1].Y);
    }

    [Fact]
    public void WidgetViewModels_FormatTelemetryAndWeatherCorrectly()
    {
        Assert.Equal(WeatherIconKind.ClearDay, WeatherCodeCatalog.GetIconKind(0, isDay: true));
        Assert.Equal(WeatherIconKind.ClearNight, WeatherCodeCatalog.GetIconKind(0, isDay: false));
        Assert.Equal("晴", WeatherCodeCatalog.GetDescription(0, CultureInfo.GetCultureInfo("zh-Hans")));
        Assert.Equal("Clear", WeatherCodeCatalog.GetDescription(0, CultureInfo.GetCultureInfo("en")));

        var host = new StubWidgetHostContext();
        var perfCfg = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.SystemPerf, 0, 100, 100, isZh: false);
        using var perfEngine = new StubPerfEngine();
        using var perfVm = new SystemPerfWidgetViewModel(perfCfg, host, perfEngine);

        perfVm.ApplySnapshot(new SystemPerfSnapshot(
            Sequence: 2,
            TimestampUtc: DateTimeOffset.UtcNow,
            CpuTotalPercent: 34.6,
            CpuFrequencyMhz: 4250,
            CpuLogicalCores: 16,
            MemoryUsedPercent: 50.0,
            MemoryUsedBytes: 16UL * 1073741824UL,
            MemoryTotalBytes: 32UL * 1073741824UL,
            GpuAvailable: true,
            GpuName: "NVIDIA GeForce RTX 4070",
            GpuUtilizationPercent: 22.4,
            GpuVramUsedBytes: 3UL * 1073741824UL,
            GpuVramTotalBytes: 12UL * 1073741824UL,
            HasCpuData: true,
            HasMemoryData: true,
            HasGpuUtilData: true,
            HasGpuVramData: true,
            NetworkRxBytesPerSec: 1_572_864,
            NetworkTxBytesPerSec: 256_000,
            DiskReadBytesPerSec: 52_428_800,
            DiskWriteBytesPerSec: 12_582_912,
            HasNetworkData: true,
            HasDiskData: true));

        Assert.Equal("35%", perfVm.CpuPercentText);
        Assert.Contains("4.25 GHz", perfVm.CpuDetailText);
        Assert.Equal("50%", perfVm.MemoryPercentText);
        Assert.Equal("16.0 / 32.0 GB", perfVm.MemoryDetailText);
        Assert.Equal("22%", perfVm.GpuPercentText);
        Assert.Equal("3.0 / 12.0 GB", perfVm.GpuVramDetailText);
        Assert.Equal(25.0, perfVm.GpuVramPercent, 1);
        Assert.Single(perfVm.MemoryHistory);
        Assert.Equal("1.5 MB/s", perfVm.NetworkRxText);
        Assert.Equal("250 KB/s", perfVm.NetworkTxText);
        Assert.Equal("50.0 MB/s", perfVm.DiskReadText);
        Assert.Equal("12.0 MB/s", perfVm.DiskWriteText);
        Assert.True(perfVm.ShowIoSection);

        // Responsive layout tier transitions & presets
        Assert.Equal(WidgetLayoutTier.Standard, perfVm.LayoutTier);
        perfVm.ApplySizePreset(WidgetSizePreset.Compact);
        Assert.Equal(WidgetLayoutTier.Compact, perfVm.LayoutTier);
        Assert.False(perfVm.IsWideCompactLayout);
        perfVm.UpdateBounds(new WidgetRect(100, 100, 360, 120), persist: false);
        Assert.Equal(WidgetLayoutTier.Compact, perfVm.LayoutTier);
        Assert.True(perfVm.IsWideCompactLayout);
        perfVm.ApplySizePreset(WidgetSizePreset.Expanded);
        Assert.Equal(WidgetLayoutTier.Expanded, perfVm.LayoutTier);

        // Corner style, opacity, and sampling rate settings persist cleanly
        perfVm.SetCornerStyle(WidgetCornerStyle.RoundSmall);
        Assert.Equal(WidgetCornerStyle.RoundSmall, perfCfg.CornerStyle);
        Assert.Equal(4.0, perfVm.OuterCornerRadiusValue);
        perfVm.OpacityPercent = 65;
        Assert.Equal(0.65, perfCfg.Opacity, 2);
        perfVm.SetSamplingInterval(500);
        Assert.Equal(500, perfCfg.SamplingIntervalMs);

        // Widget lock is independent of fence global lock and toggles cleanly
        Assert.False(perfVm.IsLocked);
        perfVm.ToggleLocalLock();
        Assert.True(perfVm.IsLocked);
        Assert.True(perfCfg.IsLocked);
        perfVm.ToggleLocalLock();
        Assert.False(perfVm.IsLocked);
        Assert.False(perfCfg.IsLocked);
    }

    [Fact]
    public void SystemPerfWidgetViewModel_SupportsChannelFocusWindowStatsIoActivityAndResponsiveSizing()
    {
        var host = new StubWidgetHostContext();
        var cfg = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.SystemPerf, 0, 100, 100, isZh: false);
        using var engine = new StubPerfEngine();
        using var vm = new SystemPerfWidgetViewModel(cfg, host, engine);

        Assert.Equal(PerfChartChannel.Overview, vm.SelectedChannel);
        Assert.True(vm.IsOverviewChannel);
        Assert.False(vm.IsFocusedChannel);
        Assert.Equal(string.Empty, vm.FocusedChannelStatText);

        // Apply two real samples so Avg / Peak and dynamic I/O activity compute from real telemetry
        vm.ApplySnapshot(new SystemPerfSnapshot(
            Sequence: 1,
            TimestampUtc: DateTimeOffset.UtcNow,
            CpuTotalPercent: 20.0,
            CpuFrequencyMhz: 3800,
            CpuLogicalCores: 16,
            MemoryUsedPercent: 40.0,
            MemoryUsedBytes: 12UL * 1073741824UL,
            MemoryTotalBytes: 32UL * 1073741824UL,
            GpuAvailable: true,
            GpuName: "NVIDIA GeForce RTX 4080",
            GpuUtilizationPercent: 10.0,
            GpuVramUsedBytes: 2UL * 1073741824UL,
            GpuVramTotalBytes: 16UL * 1073741824UL,
            HasCpuData: true,
            HasMemoryData: true,
            HasGpuUtilData: true,
            HasGpuVramData: true,
            NetworkRxBytesPerSec: 0,
            NetworkTxBytesPerSec: 0,
            DiskReadBytesPerSec: 0,
            DiskWriteBytesPerSec: 0,
            HasNetworkData: true,
            HasDiskData: false));

        Assert.True(vm.ShowIoSection);
        Assert.False(vm.HasBothIoChannels);
        Assert.Equal(0.0, vm.NetworkActivityPercent);
        Assert.Equal(0.0, vm.DiskActivityPercent);

        vm.ApplySnapshot(new SystemPerfSnapshot(
            Sequence: 2,
            TimestampUtc: DateTimeOffset.UtcNow,
            CpuTotalPercent: 60.0,
            CpuFrequencyMhz: 4500,
            CpuLogicalCores: 16,
            MemoryUsedPercent: 60.0,
            MemoryUsedBytes: 19UL * 1073741824UL,
            MemoryTotalBytes: 32UL * 1073741824UL,
            GpuAvailable: true,
            GpuName: "NVIDIA GeForce RTX 4080",
            GpuUtilizationPercent: 50.0,
            GpuVramUsedBytes: 4UL * 1073741824UL,
            GpuVramTotalBytes: 16UL * 1073741824UL,
            HasCpuData: true,
            HasMemoryData: true,
            HasGpuUtilData: true,
            HasGpuVramData: true,
            NetworkRxBytesPerSec: 2_097_152,
            NetworkTxBytesPerSec: 524_288,
            DiskReadBytesPerSec: 20_971_520,
            DiskWriteBytesPerSec: 5_242_880,
            HasNetworkData: true,
            HasDiskData: true));

        Assert.True(vm.HasBothIoChannels);
        Assert.True(vm.NetworkActivityPercent > 0.0);
        Assert.True(vm.DiskActivityPercent > 0.0);

        // Toggle CPU focus -> Avg 40% · Peak 60%
        vm.ToggleChannelFocus(PerfChartChannel.Cpu);
        Assert.True(vm.IsCpuFocused);
        Assert.True(vm.IsFocusedChannel);
        Assert.Equal(2, vm.FocusedSeriesHistory.Count);
        Assert.Equal("Avg 40% · Peak 60%", vm.FocusedChannelStatText);

        // Clicking CPU again returns to Overview
        vm.ToggleChannelFocus(PerfChartChannel.Cpu);
        Assert.True(vm.IsOverviewChannel);
        Assert.Equal(string.Empty, vm.FocusedChannelStatText);

        // Selecting GPU then pressing Escape returns cleanly to Overview
        vm.SelectChannel(PerfChartChannel.Gpu);
        Assert.True(vm.IsGpuFocused);
        Assert.Equal("Avg 30% · Peak 50%", vm.FocusedChannelStatText);
        Assert.True(vm.HandleEscapeKey());
        Assert.True(vm.IsOverviewChannel);
        Assert.False(vm.HandleEscapeKey());

        // Responsive typography & gauge scale grow smoothly when resized larger
        vm.UpdateBounds(new WidgetRect(100, 100, 300, 190), persist: false);
        var minStdFont = vm.StandardHeroFontSize;
        var minStdGauge = vm.StandardGaugeSize;
        vm.UpdateBounds(new WidgetRect(100, 100, 380, 276), persist: false);
        Assert.True(vm.StandardHeroFontSize > minStdFont);
        Assert.True(vm.StandardGaugeSize > minStdGauge);
    }

    [Fact]
    public void WeatherWidgetViewModel_SupportsResponsivePresetsUnitsAndBackdropModes()
    {
        var host = new StubWidgetHostContext();
        var cfg = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.Weather, 0, 100, 100, isZh: false);
        cfg.WeatherAutoDetect = false;

        var loc = new GeoLocation("Tokyo", "Tokyo", "Japan", 35.6762, 139.6503, "Asia/Tokyo");
        var snap = new WeatherSnapshot(
            Location: loc,
            TemperatureC: 20.0,
            ApparentTemperatureC: 19.0,
            RelativeHumidityPercent: 55,
            WindSpeedKmh: 16.0,
            WeatherCode: 2,
            IsDay: true,
            FetchedUtc: DateTimeOffset.UtcNow,
            FromCache: false,
            DailyForecast:
            [
                new DailyForecastItem(DateOnly.FromDateTime(DateTime.Now), 2, 14.0, 22.0, 10),
                new DailyForecastItem(DateOnly.FromDateTime(DateTime.Now.AddDays(1)), 61, 12.0, 19.0, 75),
                new DailyForecastItem(DateOnly.FromDateTime(DateTime.Now.AddDays(2)), 0, 10.0, 21.0, 0),
                new DailyForecastItem(DateOnly.FromDateTime(DateTime.Now.AddDays(3)), 3, 11.0, 18.0, 30),
                new DailyForecastItem(DateOnly.FromDateTime(DateTime.Now.AddDays(4)), 0, 13.0, 23.0, 5)
            ],
            HourlyForecast:
            [
                new HourlyForecastItem(new DateTime(2026, 12, 29, 14, 0, 0), 20.0, 2, 10, true),
                new HourlyForecastItem(new DateTime(2026, 12, 29, 15, 0, 0), 21.0, 61, 50, true),
                new HourlyForecastItem(new DateTime(2026, 12, 29, 16, 0, 0), 19.0, 3, 25, true)
            ],
            UvIndex: 4.0,
            WindDirectionDegrees: 90);

        var weatherSvc = new StubWeatherService(snap);
        var locSvc = new StubLocationService();
        using var vm = new WeatherWidgetViewModel(cfg, host, weatherSvc, locSvc);

        vm.ApplyWeather(snap);

        Assert.Equal("20", vm.TemperatureNumberText);
        Assert.Equal("19°", vm.ApparentTempText);
        Assert.Equal("16 km/h E", vm.WindText);
        Assert.True(vm.HasUvData);
        Assert.Equal("4 Mod", vm.UvIndexText);
        Assert.True(vm.HasHourlyData);
        Assert.Equal(3, vm.HourlyPoints.Count);
        Assert.Equal(3, vm.Forecasts.Count);
        Assert.Equal(5, vm.ExpandedForecasts.Count);
        // Only notable precipitation (>= 20%) displays a rain indicator
        Assert.Null(vm.Forecasts[0].PrecipText);
        Assert.Equal("75%", vm.Forecasts[1].PrecipText);
        Assert.NotNull(vm.Forecasts[0].CurrentPositionRatio);

        // Live °C -> °F conversion without re-fetching
        vm.SetTemperatureUnit(WeatherTemperatureUnit.Fahrenheit);
        Assert.Equal(WeatherTemperatureUnit.Fahrenheit, cfg.WeatherTempUnit);
        Assert.Equal("68", vm.TemperatureNumberText);
        Assert.Contains("mph", vm.WindText);

        // Backdrop mode switch & responsive size presets
        Assert.True(vm.IsAtmosphericMode);
        vm.SetBackdropMode(WeatherBackdropMode.FluentNeutral);
        Assert.False(vm.IsAtmosphericMode);
        Assert.Equal(WeatherBackdropMode.FluentNeutral, cfg.WeatherBackdropMode);

        Assert.Equal(WidgetLayoutTier.Standard, vm.LayoutTier);
        vm.ApplySizePreset(WidgetSizePreset.Compact);
        Assert.Equal(WidgetLayoutTier.Compact, vm.LayoutTier);
        vm.ApplySizePreset(WidgetSizePreset.Expanded);
        Assert.Equal(WidgetLayoutTier.Expanded, vm.LayoutTier);
    }

    [Fact]
    public void ConfigService_PreservesRedesignedWidgetFieldsAndCompactDimensions()
    {
        var cfg = new AppConfig { PageCount = 1 };
        var compactPerf = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.SystemPerf, 0, 40, 40, isZh: true);
        compactPerf.Width = 240;
        compactPerf.Height = 116;
        compactPerf.CornerStyle = WidgetCornerStyle.Sharp;
        compactPerf.SizePreset = WidgetSizePreset.Compact;
        compactPerf.ShowMemoryTrend = false;
        compactPerf.ShowIoMetrics = false;

        var fluentWeather = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.Weather, 0, 320, 40, isZh: false);
        fluentWeather.WeatherTempUnit = WeatherTemperatureUnit.Fahrenheit;
        fluentWeather.WeatherBackdropMode = WeatherBackdropMode.FluentNeutral;
        fluentWeather.ElementScale = 1.25;

        cfg.Widgets.Add(compactPerf);
        cfg.Widgets.Add(fluentWeather);

        var bytes = ConfigService.SerializeToBytes(cfg);
        var loaded = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.AppConfig);
        Assert.NotNull(loaded);
        ConfigService.Normalize(loaded!);

        Assert.Equal(240, loaded!.Widgets[0].Width);
        Assert.Equal(116, loaded.Widgets[0].Height);
        Assert.Equal(WidgetCornerStyle.Sharp, loaded.Widgets[0].CornerStyle);
        Assert.Equal(WidgetSizePreset.Compact, loaded.Widgets[0].SizePreset);
        Assert.Equal(0.0, loaded.Widgets[0].ElementScale, 2);
        Assert.False(loaded.Widgets[0].ShowMemoryTrend);
        Assert.False(loaded.Widgets[0].ShowIoMetrics);

        Assert.Equal(WeatherTemperatureUnit.Fahrenheit, loaded.Widgets[1].WeatherTempUnit);
        Assert.Equal(WeatherBackdropMode.FluentNeutral, loaded.Widgets[1].WeatherBackdropMode);
        Assert.Equal(1.25, loaded.Widgets[1].ElementScale, 2);

        // Out-of-bounds scale values are safely clamped during normalization
        loaded.Widgets[1].ElementScale = 3.2;
        loaded.Widgets[0].ElementScale = -0.5;
        ConfigService.Normalize(loaded);
        Assert.Equal(1.50, loaded.Widgets[1].ElementScale, 2);
        Assert.Equal(0.0, loaded.Widgets[0].ElementScale, 2);
    }

    [Fact]
    public void FlexibleTemperatureScale_AdaptsSmoothlyAcrossNarrowWideAndExtremeRanges()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);

        // 1. Narrow uniform range (24..27C): expands smoothly to flexible minimum domain so bars do not slam 0..1
        var narrowSlice = new[]
        {
            new DailyForecastItem(today, 2, 24.0, 27.0),
            new DailyForecastItem(today.AddDays(1), 2, 25.0, 27.0),
            new DailyForecastItem(today.AddDays(2), 2, 24.0, 26.0)
        };
        var (narrowMin, narrowMax) = WeatherWidgetViewModel.ComputeFlexibleTemperatureScale(narrowSlice, currentTempC: 25.5);
        Assert.True(narrowMax - narrowMin >= 8.0);
        Assert.True(narrowMin < 24.0 && narrowMax > 27.0);

        // 2. Wide range (0..28C) with a tight warm day at the top (26..28C): un-clamped accurate placement past 0.85
        var host = new StubWidgetHostContext();
        var cfg = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.Weather, 0, 100, 100, isZh: false);
        cfg.WeatherAutoDetect = false;
        var loc = new GeoLocation("Denver", "CO", "US", 39.7392, -104.9903);
        var wideSnap = new WeatherSnapshot(
            loc, 27.0, 26.5, 35, 12.0, 0, true, DateTimeOffset.UtcNow, false,
            [
                new DailyForecastItem(today, 0, 26.0, 28.0),
                new DailyForecastItem(today.AddDays(1), 3, 10.0, 18.0),
                new DailyForecastItem(today.AddDays(2), 71, 0.0, 7.0)
            ]);
        using var vm = new WeatherWidgetViewModel(cfg, host, new StubWeatherService(wideSnap), new StubLocationService());
        vm.ApplyWeather(wideSnap);

        var hotNarrowDay = vm.Forecasts[0];
        Assert.True(hotNarrowDay.BarOffsetRatio > 0.85, $"Expected offset > 0.85 without rigid clamp, got {hotNarrowDay.BarOffsetRatio}");
        Assert.True(hotNarrowDay.BarWidthRatio < 0.10, $"Expected narrow width < 0.10 without rigid 0.15 floor, got {hotNarrowDay.BarWidthRatio}");
        Assert.True(hotNarrowDay.BarOffsetRatio + hotNarrowDay.BarWidthRatio < 0.99);
        Assert.True(hotNarrowDay.ScaleMinC < 0.0 && hotNarrowDay.ScaleMaxC > 28.0);

        // 3. Live temperature outside forecasted range expands flexible domain gracefully
        var (liveMin, liveMax) = WeatherWidgetViewModel.ComputeFlexibleTemperatureScale(
            [new DailyForecastItem(today, 0, 10.0, 18.0)],
            currentTempC: 22.0);
        Assert.True(liveMax > 22.0);
        Assert.True(liveMin < 10.0);

        // 4. Thermal spectrum reflects actual Celsius temperatures (winter stays cool blue, summer stays warm red)
        var freezingColor = TempRangeBar.SampleThermalColor(-15.0);
        var scorchingColor = TempRangeBar.SampleThermalColor(35.0);
        Assert.True(freezingColor.B > freezingColor.R, $"Expected cool blue at -15C, got {freezingColor}");
        Assert.True(scorchingColor.R > scorchingColor.B, $"Expected warm red at 35C, got {scorchingColor}");
    }

    [Fact]
    public void HighDpiAdaptationAndElementScaling_WorkAcrossDisplayResolutionsAndManualAdjustment()
    {
        // Auto high-resolution scale across standard and high-res display topologies
        Assert.Equal(1.00, WidgetViewModelBase.ComputeAutoDisplayScale(new WidgetDisplayMetrics(1.0, 1.0, 1920, 1040)), 2);
        Assert.Equal(1.00, WidgetViewModelBase.ComputeAutoDisplayScale(new WidgetDisplayMetrics(1.25, 1.25, 1536, 824)), 2);
        Assert.Equal(1.00, WidgetViewModelBase.ComputeAutoDisplayScale(new WidgetDisplayMetrics(2.0, 2.0, 1920, 1040)), 2);
        Assert.Equal(1.15, WidgetViewModelBase.ComputeAutoDisplayScale(new WidgetDisplayMetrics(1.5, 1.5, 2560, 1400)), 2);
        Assert.Equal(1.15, WidgetViewModelBase.ComputeAutoDisplayScale(new WidgetDisplayMetrics(1.0, 1.0, 2560, 1400)), 2);
        Assert.Equal(1.25, WidgetViewModelBase.ComputeAutoDisplayScale(new WidgetDisplayMetrics(1.25, 1.25, 3072, 1680)), 2);
        Assert.Equal(1.45, WidgetViewModelBase.ComputeAutoDisplayScale(new WidgetDisplayMetrics(1.0, 1.0, 3840, 2120)), 2);

        // 4K @ 150% (2560x1400 DIPs, DPI 1.5x): Auto scale resolves to 1.15x and enables Ideal text formatting
        var hiResHost = new StubWidgetHostContext(new WidgetDisplayMetrics(1.5, 1.5, 2560, 1400));
        var cfg = WidgetInstanceConfig.CreateDefault(PrecursorWidgetKind.Weather, 0, 100, 100, isZh: true);
        cfg.WeatherAutoDetect = false;
        cfg.Width = Math.Round(cfg.Width * 1.15);
        cfg.Height = Math.Round(cfg.Height * 1.15);

        using var vm = new WeatherWidgetViewModel(cfg, hiResHost, new StubWeatherService(null), new StubLocationService());
        Assert.True(vm.IsAutoElementScale);
        Assert.Equal(1.15, vm.EffectiveElementScale, 2);
        Assert.Equal(115, vm.ElementScalePercent);
        Assert.True(vm.UseIdealTextFormatting);
        Assert.Equal(WidgetLayoutTier.Standard, vm.LayoutTier);
        Assert.True(vm.StandardHeroFontSize >= 60.0, $"Hero font should dominate Standard layout, got {vm.StandardHeroFontSize}");

        // Tall Standard resize grows Hero typography smoothly while remaining in Standard tier
        var baselineHero = vm.StandardHeroFontSize;
        vm.UpdateBounds(new WidgetRect(100, 100, vm.Width, Math.Round(340 * 1.15)), persist: false);
        Assert.Equal(WidgetLayoutTier.Standard, vm.LayoutTier);
        Assert.True(vm.StandardHeroFontSize > baselineHero);

        // Manual element scale increase switches out of Auto, updates effective mins, and preserves Standard tier
        vm.ElementScalePercent = 135;
        Assert.False(vm.IsAutoElementScale);
        Assert.Equal(1.35, vm.EffectiveElementScale, 2);
        Assert.Equal(1.35, cfg.ElementScale, 2);
        Assert.Equal(WidgetLayoutTier.Standard, vm.LayoutTier);
        Assert.Equal(Math.Round(vm.MinWidth * 1.35), vm.EffectiveMinWidth);

        // Expanded preset scales window by current manual scale and sets commanding Expanded hero size
        vm.ApplySizePreset(WidgetSizePreset.Expanded);
        Assert.Equal(WidgetLayoutTier.Expanded, vm.LayoutTier);
        Assert.True(vm.ExpandedHeroFontSize >= 66.0);
        Assert.True(vm.Width >= Math.Round(396 * 1.35) - 1);

        // Switching back to Auto clears manual scale and restores AutoDisplayScale
        vm.EnableAutoElementScale();
        Assert.True(vm.IsAutoElementScale);
        Assert.Equal(0.0, cfg.ElementScale, 2);
        Assert.Equal(1.15, vm.EffectiveElementScale, 2);
    }

    [Fact]
    public void FindFreeSpotInWorkArea_AvoidsExistingTopRightFence()
    {
        var workArea = new RectBox(0, 0, 1920, 1040);
        // Existing fence occupying the top-right corner
        var existingTopRightFence = new RectBox(1500, 20, 400, 320);

        var (x, y) = FenceManager.FindFreeSpotInWorkArea(
            workArea,
            width: 320,
            height: 268,
            occupied: [existingTopRightFence],
            existingWidgetCount: 0);

        var placed = new RectBox(x, y, 320, 268);
        var overlapX = Math.Min(placed.Right, existingTopRightFence.Right) - Math.Max(placed.X, existingTopRightFence.X);
        var overlapY = Math.Min(placed.Bottom, existingTopRightFence.Bottom) - Math.Max(placed.Y, existingTopRightFence.Y);
        Assert.True(overlapX <= 0 || overlapY <= 0, $"Placed widget ({x},{y}) overlapped existing top-right fence.");
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class DelegateWeatherProvider(Func<GeoLocation, CancellationToken, Task<WeatherSnapshot>> fetch) : IWeatherProvider
    {
        public string ProviderId => "stub";
        public Task<WeatherSnapshot> FetchAsync(GeoLocation location, CancellationToken cancellationToken = default)
            => fetch(location, cancellationToken);
    }

    private sealed class StubPerfEngine : ISystemPerfEngine
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public void SetSamplingInterval(TimeSpan interval) { }
        public void SetPaused(bool paused) { }
        public bool TryGetSnapshot(out SystemPerfSnapshot snapshot) { snapshot = default; return false; }
        public bool TrySampleNow(out SystemPerfSnapshot snapshot) { snapshot = default; return false; }
        public void Dispose() { }
    }

    private sealed class StubWeatherService(WeatherSnapshot? snapshot) : IWeatherService
    {
        public Task<WeatherSnapshot?> GetWeatherAsync(GeoLocation location, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(snapshot);
    }

    private sealed class StubLocationService : ILocationService
    {
        public Task<LocationDetectionResult> DetectCurrentLocationAsync(string? language = null, bool allowIpFallback = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new LocationDetectionResult(null, LocationDetectionStatus.OfflineOrFailed));

        public Task<IReadOnlyList<GeoLocation>> SearchCitiesAsync(string query, string? language = null, int maxResults = 6, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GeoLocation>>([]);
    }

    private sealed class StubWidgetHostContext(WidgetDisplayMetrics? displayMetrics = null) : IWidgetHostContext
    {
        private readonly WidgetDisplayMetrics _displayMetrics = displayMetrics ?? WidgetDisplayMetrics.Default;
        public bool IsLightTheme => false;
        public bool IsChineseUi => false;
        public int ActivePageIndex => 0;
        public bool AreWidgetsVisible => true;
        public void AttachToDesktopLayer(Window window) { }
        public void SendToDesktopLayer(Window window) { }
        public void ApplyBackdrop(Window window, bool enableBlur) { }
        public void ApplyDragBackdrop(Window window, bool enableBlur, bool isDragging) { }
        public bool TryGetPhysicalCursorPos(out double x, out double y) { x = 0; y = 0; return false; }
        public WidgetRect SnapMove(string widgetId, WidgetRect moving) => moving;
        public WidgetRect SnapResize(string widgetId, WidgetRect resized, double minWidth, double minHeight) => resized;
        public WidgetRect ClampToVisibleMonitors(WidgetRect box) => box;
        public WidgetDisplayMetrics GetDisplayMetricsForRect(WidgetRect rect) => _displayMetrics;
        public bool IsFullScreenPaused() => false;
        public void NotifyConfigChanged() { }
        public void RequestRemoveWidget(string widgetId) { }
    }
}
