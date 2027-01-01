using System.Text.Json;
using Fish.Precursor.Promoter.Models;

namespace Fish.Precursor.Promoter.Contracts;

public sealed record PromoterManifestFetchResult(
    bool Success,
    bool NotModified = false,
    PromoterManifest? Manifest = null,
    string? ETag = null,
    string? LastModified = null,
    string? ErrorMessage = null);

public interface IPromoterContentSource : IDisposable
{
    Task<PromoterManifestFetchResult> FetchManifestAsync(
        Uri feedUri,
        string? eTag = null,
        string? lastModified = null,
        CancellationToken cancellationToken = default);

    Task<PromoterAssetResult> DownloadAssetAsync(
        PromoterAsset asset,
        string destinationPath,
        IProgress<PromoterDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IPromoterAssetStore
{
    string AssetsDirectory { get; }

    string GetExpectedAssetPath(PromoterAsset asset);

    string? TryGetVerifiedAssetPath(PromoterAsset asset);

    Task<PromoterAssetResult> EnsureAssetAsync(
        PromoterAsset asset,
        IPromoterContentSource contentSource,
        IProgress<PromoterDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    int CleanupUnusedAssets(IEnumerable<PromoterAsset> activeAssets);
}

public interface IPromoterService : IDisposable
{
    PromoterManifest? CurrentManifest { get; }
    PromoterSnapshot CurrentSnapshot { get; }
    PromoterSyncStatus LastSyncStatus { get; }
    DateTimeOffset? LastSyncedAtUtc { get; }

    event Action<PromoterSnapshot>? ContentUpdated;

    bool ShouldAutoRefresh(DateTimeOffset nowUtc);

    Task<PromoterSnapshot> LoadCachedAsync(
        PromoterClientContext? context = null,
        CancellationToken cancellationToken = default);

    Task<PromoterSyncResult> RefreshAsync(
        PromoterClientContext? context = null,
        string? customFeedUrl = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    IReadOnlyList<PromoterFestival> GetActiveFestivals(
        PromoterClientContext? context = null,
        bool includeDismissed = false);

    PromoterFestival? GetPrimaryFestival(
        PromoterClientContext? context = null,
        bool includeDismissed = false);

    IReadOnlyList<PromoterMenuItem> GetMenuItems(
        PromoterMenuPlacement? placement = null,
        PromoterClientContext? context = null);

    IReadOnlyList<PromoterTip> GetActiveTips(
        PromoterPresentation? presentation = null,
        PromoterClientContext? context = null,
        bool includeDismissed = false);

    IReadOnlyList<PromoterWarning> GetActiveWarnings(
        PromoterWarningSeverity? minSeverity = null,
        PromoterPresentation? presentation = null,
        PromoterClientContext? context = null,
        bool includeDismissed = false);

    bool TryGetCustomPayload(string key, out JsonElement payload);

    IReadOnlyList<PromoterAsset> GetAvailableAssets(
        PromoterAssetKind? kind = null,
        PromoterClientContext? context = null);

    PromoterAsset? FindAsset(string assetId);

    string? TryGetCachedAssetPath(string assetId);

    Task<PromoterAssetResult> EnsureAssetAsync(
        string assetId,
        IProgress<PromoterDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PromoterAssetResult>> PreloadAssetsAsync(
        PromoterClientContext? context = null,
        CancellationToken cancellationToken = default);

    int CleanupUnusedAssets();

    void MarkShown(string itemId, DateTimeOffset? shownAtUtc = null);

    void Dismiss(string itemId);

    void AcknowledgeWarning(string warningId);

    bool IsDismissed(string itemId);

    bool IsWarningAcknowledged(string warningId);

    void ResetInteractionState();
}
