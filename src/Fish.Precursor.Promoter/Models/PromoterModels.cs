using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fish.Precursor.Promoter.Models;

[JsonConverter(typeof(JsonStringEnumConverter<PromoterMenuPlacement>))]
public enum PromoterMenuPlacement
{
    TrayFlyout = 0,
    TrayTools = 1,
    About = 2,
    Custom = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<PromoterPresentation>))]
public enum PromoterPresentation
{
    Inline = 0,
    Banner = 1,
    Toast = 2,
    Dialog = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<PromoterWarningSeverity>))]
public enum PromoterWarningSeverity
{
    Notice = 0,
    Warning = 1,
    Critical = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<PromoterActionKind>))]
public enum PromoterActionKind
{
    None = 0,
    OpenUrl = 1,
    Command = 2,
    OpenAsset = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<PromoterAssetKind>))]
public enum PromoterAssetKind
{
    Other = 0,
    Image = 1,
    Icon = 2,
    Banner = 3,
    Audio = 4,
    Theme = 5,
    Data = 6,
    Archive = 7
}

[JsonConverter(typeof(JsonStringEnumConverter<PromoterSyncStatus>))]
public enum PromoterSyncStatus
{
    Idle = 0,
    Syncing = 1,
    Updated = 2,
    NotModified = 3,
    CachedFallback = 4,
    Disabled = 5,
    Error = 6
}

public sealed class PromoterAction
{
    public PromoterActionKind Kind { get; set; } = PromoterActionKind.None;
    public string? Label { get; set; }
    public Dictionary<string, string>? LabelI18n { get; set; }
    public string? Target { get; set; }
    public string? Argument { get; set; }
}

public abstract class PromoterContentItem
{
    public string Id { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; }
    public DateTimeOffset? StartsAtUtc { get; set; }
    public DateTimeOffset? EndsAtUtc { get; set; }
    public string? MinAppVersion { get; set; }
    public string? MaxAppVersion { get; set; }
    public string? MinBuildVersion { get; set; }
    public string? MaxBuildVersion { get; set; }
    public List<string>? Locales { get; set; }
    public List<string>? Channels { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
}

public sealed class PromoterFestival : PromoterContentItem
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, string>? NameI18n { get; set; }
    public string Greeting { get; set; } = string.Empty;
    public Dictionary<string, string>? GreetingI18n { get; set; }
    public string? BadgeText { get; set; }
    public Dictionary<string, string>? BadgeTextI18n { get; set; }
    public string? AccentHex { get; set; }
    public string? IconAssetId { get; set; }
    public string? BannerAssetId { get; set; }
    public PromoterAction? Action { get; set; }
    public bool Dismissible { get; set; } = true;
}

public sealed class PromoterMenuItem : PromoterContentItem
{
    public PromoterMenuPlacement Placement { get; set; } = PromoterMenuPlacement.TrayFlyout;
    public string? Group { get; set; }
    public int Order { get; set; }
    public string Title { get; set; } = string.Empty;
    public Dictionary<string, string>? TitleI18n { get; set; }
    public string? Subtitle { get; set; }
    public Dictionary<string, string>? SubtitleI18n { get; set; }
    public string? BadgeText { get; set; }
    public Dictionary<string, string>? BadgeTextI18n { get; set; }
    public string? IconGlyph { get; set; }
    public string? IconAssetId { get; set; }
    public PromoterAction? Action { get; set; }
}

public sealed class PromoterTip : PromoterContentItem
{
    public string Title { get; set; } = string.Empty;
    public Dictionary<string, string>? TitleI18n { get; set; }
    public string Message { get; set; } = string.Empty;
    public Dictionary<string, string>? MessageI18n { get; set; }
    public PromoterPresentation Presentation { get; set; } = PromoterPresentation.Inline;
    public string? Category { get; set; }
    public string? IconAssetId { get; set; }
    public PromoterAction? Action { get; set; }
    public bool Dismissible { get; set; } = true;
    public bool ShowOnce { get; set; } = true;
    public int CooldownHours { get; set; }
}

public sealed class PromoterWarning : PromoterContentItem
{
    public PromoterWarningSeverity Severity { get; set; } = PromoterWarningSeverity.Warning;
    public string Title { get; set; } = string.Empty;
    public Dictionary<string, string>? TitleI18n { get; set; }
    public string Message { get; set; } = string.Empty;
    public Dictionary<string, string>? MessageI18n { get; set; }
    public PromoterPresentation Presentation { get; set; } = PromoterPresentation.Banner;
    public string? IconAssetId { get; set; }
    public PromoterAction? Action { get; set; }
    public bool Dismissible { get; set; } = true;
    public bool RequireAcknowledge { get; set; }
    public bool ShowOnce { get; set; }
    public int CooldownHours { get; set; }
}

public sealed class PromoterAsset : PromoterContentItem
{
    public PromoterAssetKind Kind { get; set; } = PromoterAssetKind.Other;
    public string FileName { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string? ContentType { get; set; }
    public bool Preload { get; set; }
}

public sealed class PromoterManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Revision { get; set; } = string.Empty;
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public int TtlMinutes { get; set; } = 360;
    public List<PromoterFestival> Festivals { get; set; } = [];
    public List<PromoterMenuItem> Menus { get; set; } = [];
    public List<PromoterTip> Tips { get; set; } = [];
    public List<PromoterWarning> Warnings { get; set; } = [];
    public List<PromoterAsset> Assets { get; set; } = [];
    public Dictionary<string, JsonElement>? CustomPayloads { get; set; }
}

public sealed record PromoterClientContext(
    Version AppVersion,
    string? BuildVersion = null,
    string? Locale = null,
    string Channel = "stable",
    DateTimeOffset? NowUtc = null)
{
    public DateTimeOffset EffectiveNowUtc => NowUtc ?? DateTimeOffset.UtcNow;
}

public sealed record PromoterDownloadProgress(long BytesReceived, long TotalBytes)
{
    public double Percentage => TotalBytes > 0
        ? Math.Clamp(BytesReceived * 100.0 / TotalBytes, 0.0, 100.0)
        : 0.0;
}

public sealed record PromoterSyncResult(
    PromoterSyncStatus Status,
    PromoterManifest? Manifest = null,
    string? ETag = null,
    DateTimeOffset? SyncedAtUtc = null,
    string? ErrorMessage = null,
    bool FromCache = false);

public sealed record PromoterAssetResult(
    bool Success,
    string AssetId,
    string? LocalPath = null,
    bool FromCache = false,
    long SizeBytes = 0,
    string? Sha256 = null,
    string? ErrorMessage = null);

public sealed record PromoterSnapshot(
    string Revision,
    DateTimeOffset? PublishedAtUtc,
    DateTimeOffset EvaluatedAtUtc,
    PromoterSyncStatus SyncStatus,
    IReadOnlyList<PromoterFestival> Festivals,
    IReadOnlyList<PromoterMenuItem> Menus,
    IReadOnlyList<PromoterTip> Tips,
    IReadOnlyList<PromoterWarning> Warnings,
    IReadOnlyList<PromoterAsset> Assets,
    IReadOnlyDictionary<string, JsonElement> CustomPayloads)
{
    public static PromoterSnapshot Empty { get; } = new(
        Revision: string.Empty,
        PublishedAtUtc: null,
        EvaluatedAtUtc: DateTimeOffset.MinValue,
        SyncStatus: PromoterSyncStatus.Idle,
        Festivals: [],
        Menus: [],
        Tips: [],
        Warnings: [],
        Assets: [],
        CustomPayloads: new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase));

    public PromoterFestival? PrimaryFestival => Festivals.Count > 0 ? Festivals[0] : null;
}

public sealed class PromoterOptions
{
    public const string DefaultRepositoryOwner = "y0609260926";
    public const string DefaultRepositoryName = "fish-zeta";
    public const string DefaultFeedUrl =
        $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/releases/latest/download/promoter-manifest.json";

    public string FeedUrl { get; set; } = DefaultFeedUrl;
    public string CacheDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FishZeta",
        "Promoter");
    public TimeSpan DefaultRefreshInterval { get; set; } = TimeSpan.FromHours(6);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public int MaxManifestBytes { get; set; } = 2 * 1024 * 1024;
    public long MaxAssetBytes { get; set; } = 32L * 1024 * 1024;
    public string UserAgent { get; set; } = "FishPrecursorPromoter/1.0";
    public bool AllowLoopbackHttp { get; set; } = true;
    public bool AutoPreloadAssets { get; set; } = true;
}

internal sealed class PromoterCacheEnvelope
{
    public int Version { get; set; } = 1;
    public string? FeedUrl { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public DateTimeOffset? LastSyncedAtUtc { get; set; }
    public PromoterManifest? Manifest { get; set; }
}

internal sealed class PromoterInteractionState
{
    public int Version { get; set; } = 1;
    public HashSet<string> DismissedIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AcknowledgedWarningIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DateTimeOffset> LastShownUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
