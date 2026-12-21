using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using Fish.Precursor.EngineRender.Contracts;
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

        engine.SetPaused(true);
        engine.SetSamplingInterval(TimeSpan.FromMilliseconds(1000));
        engine.SetPaused(false);
        Assert.True(engine.TryGetSnapshot(out var cached));
        Assert.True(cached.Sequence >= snap.Sequence);
    }

    [Fact]
    public async Task OpenMeteoWeatherProvider_ParsesCurrentAndDailyForecast()
    {
        const string json = """
            {
              "timezone": "Asia/Shanghai",
              "current": {
                "temperature_2m": 23.6,
                "apparent_temperature": 25.1,
                "relative_humidity_2m": 62,
                "wind_speed_10m": 11.4,
                "weather_code": 2,
                "is_day": 1
              },
              "daily": {
                "time": ["2026-12-21", "2026-12-22", "2026-12-23"],
                "weather_code": [2, 61, 0],
                "temperature_2m_min": [14.2, 12.8, 10.5],
                "temperature_2m_max": [24.5, 20.1, 19.3]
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
        Assert.Equal(2, snapshot.WeatherCode);
        Assert.True(snapshot.IsDay);
        Assert.False(snapshot.FromCache);
        Assert.Equal("Asia/Shanghai", snapshot.Location.Timezone);
        Assert.Equal(3, snapshot.DailyForecast.Count);
        Assert.Equal(61, snapshot.DailyForecast[1].WeatherCode);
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
            HasGpuVramData: true));

        Assert.Equal("35%", perfVm.CpuPercentText);
        Assert.Contains("4.25 GHz", perfVm.CpuDetailText);
        Assert.Equal("50%", perfVm.MemoryPercentText);
        Assert.Equal("16.0 / 32.0 GB", perfVm.MemoryDetailText);
        Assert.Equal("22%", perfVm.GpuPercentText);
        Assert.Equal("3.0 / 12.0 GB", perfVm.GpuVramDetailText);
        Assert.Equal(25.0, perfVm.GpuVramPercent, 1);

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

    private sealed class StubWidgetHostContext : IWidgetHostContext
    {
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
        public bool IsFullScreenPaused() => false;
        public void NotifyConfigChanged() { }
        public void RequestRemoveWidget(string widgetId) { }
    }
}
