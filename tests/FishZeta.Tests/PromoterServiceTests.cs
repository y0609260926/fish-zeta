using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fish.Precursor.Promoter.Models;
using Fish.Precursor.Promoter.Services;
using Xunit;

namespace FishZeta.Tests;

public sealed class PromoterServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public PromoterServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"FishZeta_PromoterTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task RefreshAsync_LoadsAllContentTypesAndFiltersByTimeVersionBuildLocaleChannel()
    {
        var now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var manifest = new PromoterManifest
        {
            SchemaVersion = 1,
            Revision = "2027.01.01-1",
            PublishedAtUtc = now.AddHours(-1),
            TtlMinutes = 120,
            Festivals =
            [
                new PromoterFestival
                {
                    Id = "new-year-2027",
                    Code = "new-year",
                    Name = "元旦快乐",
                    NameI18n = new Dictionary<string, string> { ["en"] = "Happy New Year" },
                    Greeting = "新年新桌面",
                    GreetingI18n = new Dictionary<string, string> { ["en"] = "Fresh desktop for 2027" },
                    Priority = 10,
                    StartsAtUtc = now.AddHours(-2),
                    EndsAtUtc = now.AddDays(2),
                    MinAppVersion = "2.0.0",
                    MaxAppVersion = "2.9.9",
                    MinBuildVersion = "26A200",
                    MaxBuildVersion = "26B999",
                    Locales = ["zh-Hans", "en"]
                },
                new PromoterFestival
                {
                    Id = "expired-festival",
                    Name = "Old",
                    Priority = 99,
                    StartsAtUtc = now.AddDays(-10),
                    EndsAtUtc = now.AddDays(-1)
                },
                new PromoterFestival
                {
                    Id = "beta-only-festival",
                    Name = "Beta",
                    Priority = 50,
                    Channels = ["beta"]
                }
            ],
            Menus =
            [
                new PromoterMenuItem
                {
                    Id = "menu-docs",
                    Placement = PromoterMenuPlacement.TrayFlyout,
                    Order = 2,
                    Title = "使用指南",
                    Action = new PromoterAction { Kind = PromoterActionKind.OpenUrl, Target = "https://github.com/y0609260926/fish-zeta" }
                },
                new PromoterMenuItem
                {
                    Id = "menu-first",
                    Placement = PromoterMenuPlacement.TrayFlyout,
                    Order = 1,
                    Title = "置顶菜单",
                    Action = new PromoterAction { Kind = PromoterActionKind.Command, Target = "open_about" }
                },
                new PromoterMenuItem
                {
                    Id = "tool-extra",
                    Placement = PromoterMenuPlacement.TrayTools,
                    Order = 1,
                    Title = "诊断工具",
                    Action = new PromoterAction { Kind = PromoterActionKind.Command, Target = "open_logs" }
                }
            ],
            Tips =
            [
                new PromoterTip
                {
                    Id = "tip-search",
                    Title = "快速搜索",
                    Message = "按 Alt+Shift+Space 随时检索桌面文件",
                    Presentation = PromoterPresentation.Inline,
                    Priority = 5
                },
                new PromoterTip
                {
                    Id = "tip-future-version",
                    Title = "v3 Feature",
                    Message = "Only for 3.0+",
                    MinAppVersion = "3.0.0"
                }
            ],
            Warnings =
            [
                new PromoterWarning
                {
                    Id = "warn-critical",
                    Severity = PromoterWarningSeverity.Critical,
                    Title = "重要安全提示",
                    Message = "请升级至最新构建。",
                    Presentation = PromoterPresentation.Banner,
                    Dismissible = false,
                    RequireAcknowledge = true
                },
                new PromoterWarning
                {
                    Id = "warn-notice",
                    Severity = PromoterWarningSeverity.Notice,
                    Title = "维护公告",
                    Message = "文档站今晚维护。",
                    Presentation = PromoterPresentation.Toast
                }
            ],
            CustomPayloads = new Dictionary<string, JsonElement>
            {
                ["featureFlags"] = JsonDocument.Parse("""{"holidayParticles": true}""").RootElement.Clone()
            }
        };

        var context = new PromoterClientContext(
            AppVersion: new Version(2, 0, 1),
            BuildVersion: "26A207",
            Locale: "zh-CN",
            Channel: "stable",
            NowUtc: now);

        using var http = CreateMockHttpClient(_ => JsonResponse(manifest, eTag: "\"rev-1\""));
        using var service = new PrecursorPromoterService(
            options: new PromoterOptions
            {
                FeedUrl = "https://127.0.0.1/promoter-manifest.json",
                CacheDirectory = _tempRoot,
                AutoPreloadAssets = false
            },
            defaultContextFactory: () => context,
            httpClient: http);

        PromoterSnapshot? eventSnapshot = null;
        service.ContentUpdated += s => eventSnapshot = s;

        var result = await service.RefreshAsync(context, forceRefresh: true);

        Assert.Equal(PromoterSyncStatus.Updated, result.Status);
        Assert.Equal("\"rev-1\"", result.ETag);
        Assert.NotNull(eventSnapshot);
        Assert.Equal("2027.01.01-1", service.CurrentSnapshot.Revision);

        var primaryFestival = service.GetPrimaryFestival(context);
        Assert.NotNull(primaryFestival);
        Assert.Equal("new-year-2027", primaryFestival!.Id);
        Assert.Single(service.GetActiveFestivals(context));

        var flyoutMenus = service.GetMenuItems(PromoterMenuPlacement.TrayFlyout, context);
        Assert.Equal(2, flyoutMenus.Count);
        Assert.Equal("menu-first", flyoutMenus[0].Id);
        Assert.Equal("menu-docs", flyoutMenus[1].Id);
        Assert.Single(service.GetMenuItems(PromoterMenuPlacement.TrayTools, context));

        var tips = service.GetActiveTips(PromoterPresentation.Inline, context);
        Assert.Single(tips);
        Assert.Equal("tip-search", tips[0].Id);

        var warnings = service.GetActiveWarnings(context: context);
        Assert.Equal(2, warnings.Count);
        Assert.Equal("warn-critical", warnings[0].Id); // Critical sorted before Notice
        Assert.Single(service.GetActiveWarnings(minSeverity: PromoterWarningSeverity.Warning, context: context));

        Assert.True(service.TryGetCustomPayload("FeatureFlags", out var payload));
        Assert.True(payload.GetProperty("holidayParticles").GetBoolean());
    }

    [Fact]
    public async Task RefreshAsync_ConditionalETag304_AndOfflineCachedFallback_WorkCorrectly()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var manifest = new PromoterManifest
        {
            SchemaVersion = 1,
            Revision = "r1",
            TtlMinutes = 30,
            Tips = [new PromoterTip { Id = "t1", Title = "Tip", Message = "Body" }]
        };

        var requestCount = 0;
        string? seenIfNoneMatch = null;
        var mode = "ok";

        using var http = CreateMockHttpClient(req =>
        {
            requestCount++;
            seenIfNoneMatch = req.Headers.IfNoneMatch.FirstOrDefault()?.ToString();
            return mode switch
            {
                "ok" => JsonResponse(manifest, eTag: "\"etag-v1\""),
                "304" => new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Headers = { ETag = new EntityTagHeaderValue("\"etag-v1\"") }
                },
                _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            };
        });

        var options = new PromoterOptions
        {
            FeedUrl = "https://127.0.0.1/promoter.json",
            CacheDirectory = _tempRoot,
            AutoPreloadAssets = false
        };
        var ctx = new PromoterClientContext(new Version(2, 0, 1), NowUtc: now);

        using var service = new PrecursorPromoterService(options, defaultContextFactory: () => ctx, httpClient: http);

        // 1. Initial fetch
        var first = await service.RefreshAsync(ctx, forceRefresh: true);
        Assert.Equal(PromoterSyncStatus.Updated, first.Status);
        Assert.Equal(1, requestCount);

        // 2. Non-forced refresh within TTL hits cache without network call
        var withinTtl = await service.RefreshAsync(ctx with { NowUtc = now.AddMinutes(5) }, forceRefresh: false);
        Assert.Equal(PromoterSyncStatus.NotModified, withinTtl.Status);
        Assert.True(withinTtl.FromCache);
        Assert.Equal(1, requestCount);

        // 3. Forced refresh sends If-None-Match and receives 304
        mode = "304";
        var notModified = await service.RefreshAsync(ctx with { NowUtc = now.AddHours(1) }, forceRefresh: true);
        Assert.Equal(PromoterSyncStatus.NotModified, notModified.Status);
        Assert.Equal("\"etag-v1\"", seenIfNoneMatch);
        Assert.Equal("r1", notModified.Manifest?.Revision);

        // 4. Fresh service instance loads disk cache and falls back cleanly on server outage
        mode = "fail";
        using var service2 = new PrecursorPromoterService(options, defaultContextFactory: () => ctx, httpClient: http);
        var loaded = await service2.LoadCachedAsync(ctx);
        Assert.Equal("r1", loaded.Revision);

        var fallback = await service2.RefreshAsync(ctx with { NowUtc = now.AddHours(2) }, forceRefresh: true);
        Assert.Equal(PromoterSyncStatus.CachedFallback, fallback.Status);
        Assert.True(fallback.FromCache);
        Assert.Equal("r1", fallback.Manifest?.Revision);
    }

    [Fact]
    public async Task AssetDelivery_DownloadsVerifiesSha256CachesPreloadsAndCleansUnused()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("fake-png-content-for-promoter-asset");
        var validSha256 = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        var badSha256 = new string('0', 64);

        var manifest = new PromoterManifest
        {
            SchemaVersion = 1,
            Revision = "assets-1",
            Assets =
            [
                new PromoterAsset
                {
                    Id = "festival-icon",
                    Kind = PromoterAssetKind.Icon,
                    FileName = "../evil\\lantern.png", // traversal attempt must be sanitized
                    DownloadUrl = "https://127.0.0.1/assets/lantern.png",
                    Sha256 = validSha256,
                    SizeBytes = payloadBytes.Length,
                    Preload = true
                },
                new PromoterAsset
                {
                    Id = "corrupt-asset",
                    Kind = PromoterAssetKind.Image,
                    FileName = "bad.png",
                    DownloadUrl = "https://127.0.0.1/assets/bad.png",
                    Sha256 = badSha256,
                    SizeBytes = payloadBytes.Length,
                    Preload = false
                }
            ]
        };

        var assetDownloadCount = 0;
        using var http = CreateMockHttpClient(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase))
                return JsonResponse(manifest);

            assetDownloadCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payloadBytes)
            };
        });

        var options = new PromoterOptions
        {
            FeedUrl = "https://127.0.0.1/manifest.json",
            CacheDirectory = _tempRoot,
            AutoPreloadAssets = true
        };
        var ctx = new PromoterClientContext(new Version(2, 0, 1));
        using var service = new PrecursorPromoterService(options, defaultContextFactory: () => ctx, httpClient: http);

        var sync = await service.RefreshAsync(ctx, forceRefresh: true);
        Assert.Equal(PromoterSyncStatus.Updated, sync.Status);
        Assert.Equal(1, assetDownloadCount); // AutoPreload downloaded only Preload=true asset

        // Cached path is valid, sanitized inside Assets dir, and serves from cache without re-download
        var cachedPath = service.TryGetCachedAssetPath("festival-icon");
        Assert.NotNull(cachedPath);
        Assert.True(File.Exists(cachedPath));
        Assert.StartsWith(Path.Combine(_tempRoot, "Assets"), cachedPath!, StringComparison.OrdinalIgnoreCase);

        var ensured = await service.EnsureAssetAsync("festival-icon");
        Assert.True(ensured.Success);
        Assert.True(ensured.FromCache);
        Assert.Equal(1, assetDownloadCount);

        // Hash mismatch rejects asset and leaves no corrupt file
        var badResult = await service.EnsureAssetAsync("corrupt-asset");
        Assert.False(badResult.Success);
        Assert.Contains("SHA-256", badResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(service.TryGetCachedAssetPath("corrupt-asset"));

        // Orphan file gets cleaned up while active asset stays intact
        var orphanPath = Path.Combine(_tempRoot, "Assets", "stale-orphan.bin");
        File.WriteAllText(orphanPath, "stale");
        var removedCount = service.CleanupUnusedAssets();
        Assert.Equal(1, removedCount);
        Assert.False(File.Exists(orphanPath));
        Assert.True(File.Exists(cachedPath));
    }

    [Fact]
    public async Task InteractionState_DismissAcknowledgeShowOnceAndCooldownPersistAcrossInstances()
    {
        var now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var manifest = new PromoterManifest
        {
            SchemaVersion = 1,
            Revision = "state-1",
            Festivals =
            [
                new PromoterFestival { Id = "fest-1", Name = "Fest", Dismissible = true }
            ],
            Tips =
            [
                new PromoterTip { Id = "tip-once", Title = "Once", Message = "M", ShowOnce = true },
                new PromoterTip { Id = "tip-cool", Title = "Cool", Message = "M", ShowOnce = false, CooldownHours = 24 }
            ],
            Warnings =
            [
                new PromoterWarning
                {
                    Id = "warn-ack",
                    Severity = PromoterWarningSeverity.Critical,
                    Title = "Ack",
                    Message = "Must ack",
                    Dismissible = false,
                    RequireAcknowledge = true
                }
            ]
        };

        using var http = CreateMockHttpClient(_ => JsonResponse(manifest));
        var options = new PromoterOptions
        {
            FeedUrl = "https://127.0.0.1/manifest.json",
            CacheDirectory = _tempRoot,
            AutoPreloadAssets = false
        };
        var ctx = new PromoterClientContext(new Version(2, 0, 1), NowUtc: now);

        using (var service = new PrecursorPromoterService(options, defaultContextFactory: () => ctx, httpClient: http))
        {
            await service.RefreshAsync(ctx, forceRefresh: true);

            service.Dismiss("fest-1");
            Assert.Empty(service.GetActiveFestivals(ctx));
            Assert.Single(service.GetActiveFestivals(ctx, includeDismissed: true));

            service.MarkShown("tip-once", now);
            service.MarkShown("tip-cool", now);

            // Both tips hidden right after showing
            Assert.Empty(service.GetActiveTips(context: ctx));
            // After 25h, cooldown tip reappears while show-once tip stays hidden
            var afterCooldown = service.GetActiveTips(context: ctx with { NowUtc = now.AddHours(25) });
            Assert.Single(afterCooldown);
            Assert.Equal("tip-cool", afterCooldown[0].Id);

            // Non-dismissible warning ignores Dismiss, requires AcknowledgeWarning
            service.Dismiss("warn-ack");
            Assert.Single(service.GetActiveWarnings(context: ctx));
            service.AcknowledgeWarning("warn-ack");
            Assert.Empty(service.GetActiveWarnings(context: ctx));
            Assert.True(service.IsWarningAcknowledged("warn-ack"));
        }

        // Reload in a brand new service instance and verify persistence
        using var reloaded = new PrecursorPromoterService(options, defaultContextFactory: () => ctx, httpClient: http);
        await reloaded.LoadCachedAsync(ctx);
        Assert.True(reloaded.IsDismissed("fest-1"));
        Assert.True(reloaded.IsWarningAcknowledged("warn-ack"));
        Assert.Empty(reloaded.GetActiveFestivals(ctx));
        Assert.Empty(reloaded.GetActiveWarnings(context: ctx));

        reloaded.ResetInteractionState();
        Assert.Single(reloaded.GetActiveFestivals(ctx));
        Assert.Single(reloaded.GetActiveWarnings(context: ctx));
    }

    [Theory]
    [InlineData("https://example.com/manifest.json", false, true)]
    [InlineData("http://127.0.0.1:8080/manifest.json", true, true)]
    [InlineData("http://127.0.0.1:8080/manifest.json", false, false)]
    [InlineData("http://example.com/manifest.json", true, false)]
    [InlineData("file:///C:/manifest.json", true, false)]
    [InlineData("javascript:alert(1)", true, false)]
    public void PromoterUriValidator_EnforcesHttpsAndOptionalLoopback(string url, bool allowLoopback, bool expected)
    {
        Assert.Equal(expected, PromoterUriValidator.IsAllowedUri(url, allowLoopback, out _));
    }

    [Theory]
    [InlineData("zh-CN", "春节快乐")]
    [InlineData("zh-Hans", "春节快乐")]
    [InlineData("en-US", "Happy Spring Festival")]
    [InlineData("ja-JP", "默认标题")]
    public void PromoterLocalizer_ResolvesCultureHierarchyAndFallback(string locale, string expected)
    {
        var i18n = new Dictionary<string, string>
        {
            ["zh-Hans"] = "春节快乐",
            ["en"] = "Happy Spring Festival"
        };

        var resolved = PromoterLocalizer.Resolve("默认标题", i18n, locale);
        Assert.Equal(expected, resolved);
    }

    private static HttpClient CreateMockHttpClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
        => new(new DelegateHttpMessageHandler(handler));

    private static HttpResponseMessage JsonResponse<T>(T value, string? eTag = null)
    {
        var json = JsonSerializer.Serialize(value);
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(eTag))
            response.Headers.ETag = new EntityTagHeaderValue(eTag);
        return response;
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
