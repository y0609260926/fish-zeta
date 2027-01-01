using System.Globalization;
using System.Text.Json;
using Fish.Precursor.Promoter.Contracts;
using Fish.Precursor.Promoter.Models;
using Fish.Precursor.Promoter.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fish.Precursor.Promoter.Services;

public sealed class PrecursorPromoterService : IPromoterService
{
    private readonly PromoterOptions _options;
    private readonly IPromoterContentSource _contentSource;
    private readonly bool _ownsContentSource;
    private readonly IPromoterAssetStore _assetStore;
    private readonly Func<PromoterClientContext> _defaultContextFactory;
    private readonly ILogger<PrecursorPromoterService> _logger;
    private readonly string _manifestCachePath;
    private readonly string _interactionStatePath;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private PromoterManifest? _currentManifest;
    private PromoterSnapshot _currentSnapshot = PromoterSnapshot.Empty;
    private PromoterSyncStatus _lastSyncStatus = PromoterSyncStatus.Idle;
    private DateTimeOffset? _lastSyncedAtUtc;
    private string? _cachedETag;
    private string? _cachedLastModified;
    private string? _cachedFeedUrl;
    private PromoterInteractionState _interactionState = new();
    private bool _interactionStateLoaded;
    private volatile bool _disposed;

    public PromoterManifest? CurrentManifest
    {
        get { lock (_stateLock) return _currentManifest; }
    }

    public PromoterSnapshot CurrentSnapshot
    {
        get { lock (_stateLock) return _currentSnapshot; }
    }

    public PromoterSyncStatus LastSyncStatus
    {
        get { lock (_stateLock) return _lastSyncStatus; }
    }

    public DateTimeOffset? LastSyncedAtUtc
    {
        get { lock (_stateLock) return _lastSyncedAtUtc; }
    }

    public event Action<PromoterSnapshot>? ContentUpdated;

    public PrecursorPromoterService(
        PromoterOptions? options = null,
        IPromoterContentSource? contentSource = null,
        IPromoterAssetStore? assetStore = null,
        Func<PromoterClientContext>? defaultContextFactory = null,
        HttpClient? httpClient = null,
        ILogger<PrecursorPromoterService>? logger = null)
    {
        _options = options ?? new PromoterOptions();
        _logger = logger ?? NullLogger<PrecursorPromoterService>.Instance;
        _defaultContextFactory = defaultContextFactory ?? CreateFallbackClientContext;

        if (contentSource is not null)
        {
            _contentSource = contentSource;
            _ownsContentSource = false;
        }
        else
        {
            _contentSource = new HttpPromoterContentSource(_options, httpClient);
            _ownsContentSource = true;
        }

        _assetStore = assetStore ?? new PromoterAssetStore(_options.CacheDirectory);
        _manifestCachePath = Path.Combine(_options.CacheDirectory, "promoter-manifest-cache.json");
        _interactionStatePath = Path.Combine(_options.CacheDirectory, "promoter-state.json");
    }

    public bool ShouldAutoRefresh(DateTimeOffset nowUtc)
    {
        lock (_stateLock)
        {
            if (_lastSyncedAtUtc is null)
                return true;

            var interval = ResolveRefreshInterval(_currentManifest);
            return (nowUtc - _lastSyncedAtUtc.Value) >= interval;
        }
    }

    public Task<PromoterSnapshot> LoadCachedAsync(
        PromoterClientContext? context = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveContext = context ?? _defaultContextFactory();
        PromoterSnapshot snapshot;

        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            LoadManifestCacheLocked();
            snapshot = EvaluateSnapshotLocked(effectiveContext, _lastSyncStatus);
            _currentSnapshot = snapshot;
        }

        ContentUpdated?.Invoke(snapshot);
        return Task.FromResult(snapshot);
    }

    public async Task<PromoterSyncResult> RefreshAsync(
        PromoterClientContext? context = null,
        string? customFeedUrl = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var effectiveContext = context ?? _defaultContextFactory();
        var rawFeedUrl = string.IsNullOrWhiteSpace(customFeedUrl) ? _options.FeedUrl : customFeedUrl.Trim();
        if (!PromoterUriValidator.IsAllowedUri(rawFeedUrl, _options.AllowLoopbackHttp, out var feedUri)
            || feedUri is null)
        {
            var err = $"Invalid promoter feed URL: {rawFeedUrl}";
            SetSyncStatus(PromoterSyncStatus.Error);
            return new PromoterSyncResult(PromoterSyncStatus.Error, CurrentManifest, ErrorMessage: err);
        }

        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? existingETag;
            string? existingLastModified;
            PromoterManifest? cachedManifest;
            DateTimeOffset? lastSynced;

            lock (_stateLock)
            {
                EnsureInteractionStateLoadedLocked();
                if (_currentManifest is null)
                    LoadManifestCacheLocked();

                var feedChanged = !string.IsNullOrWhiteSpace(_cachedFeedUrl)
                    && !string.Equals(_cachedFeedUrl, rawFeedUrl, StringComparison.OrdinalIgnoreCase);

                if (!forceRefresh && !feedChanged && _currentManifest is not null && !ShouldAutoRefresh(effectiveContext.EffectiveNowUtc))
                {
                    var cachedSnapshot = EvaluateSnapshotLocked(effectiveContext, PromoterSyncStatus.NotModified);
                    _currentSnapshot = cachedSnapshot;
                    return new PromoterSyncResult(
                        PromoterSyncStatus.NotModified,
                        _currentManifest,
                        _cachedETag,
                        _lastSyncedAtUtc,
                        FromCache: true);
                }

                existingETag = feedChanged ? null : _cachedETag;
                existingLastModified = feedChanged ? null : _cachedLastModified;
                cachedManifest = _currentManifest;
                lastSynced = _lastSyncedAtUtc;
                _lastSyncStatus = PromoterSyncStatus.Syncing;
            }

            var fetchResult = await _contentSource
                .FetchManifestAsync(feedUri, existingETag, existingLastModified, cancellationToken)
                .ConfigureAwait(false);

            var nowUtc = effectiveContext.EffectiveNowUtc;
            PromoterSnapshot updatedSnapshot;
            PromoterSyncResult syncResult;

            lock (_stateLock)
            {
                if (fetchResult.Success && fetchResult.NotModified && cachedManifest is not null)
                {
                    _cachedFeedUrl = rawFeedUrl;
                    _cachedETag = fetchResult.ETag ?? existingETag;
                    _cachedLastModified = fetchResult.LastModified ?? existingLastModified;
                    _lastSyncedAtUtc = nowUtc;
                    _lastSyncStatus = PromoterSyncStatus.NotModified;
                    PersistManifestCacheLocked();
                    updatedSnapshot = EvaluateSnapshotLocked(effectiveContext, PromoterSyncStatus.NotModified);
                    _currentSnapshot = updatedSnapshot;
                    syncResult = new PromoterSyncResult(
                        PromoterSyncStatus.NotModified,
                        _currentManifest,
                        _cachedETag,
                        nowUtc,
                        FromCache: true);
                }
                else if (fetchResult.Success && fetchResult.Manifest is not null)
                {
                    _currentManifest = fetchResult.Manifest;
                    _cachedFeedUrl = rawFeedUrl;
                    _cachedETag = fetchResult.ETag;
                    _cachedLastModified = fetchResult.LastModified;
                    _lastSyncedAtUtc = nowUtc;
                    _lastSyncStatus = PromoterSyncStatus.Updated;
                    PersistManifestCacheLocked();
                    updatedSnapshot = EvaluateSnapshotLocked(effectiveContext, PromoterSyncStatus.Updated);
                    _currentSnapshot = updatedSnapshot;
                    syncResult = new PromoterSyncResult(
                        PromoterSyncStatus.Updated,
                        _currentManifest,
                        _cachedETag,
                        nowUtc,
                        FromCache: false);
                }
                else if (cachedManifest is not null)
                {
                    _lastSyncStatus = PromoterSyncStatus.CachedFallback;
                    updatedSnapshot = EvaluateSnapshotLocked(effectiveContext, PromoterSyncStatus.CachedFallback);
                    _currentSnapshot = updatedSnapshot;
                    syncResult = new PromoterSyncResult(
                        PromoterSyncStatus.CachedFallback,
                        cachedManifest,
                        existingETag,
                        lastSynced,
                        ErrorMessage: fetchResult.ErrorMessage,
                        FromCache: true);
                }
                else
                {
                    _lastSyncStatus = PromoterSyncStatus.Error;
                    updatedSnapshot = EvaluateSnapshotLocked(effectiveContext, PromoterSyncStatus.Error);
                    _currentSnapshot = updatedSnapshot;
                    syncResult = new PromoterSyncResult(
                        PromoterSyncStatus.Error,
                        Manifest: null,
                        ErrorMessage: fetchResult.ErrorMessage);
                }
            }

            ContentUpdated?.Invoke(updatedSnapshot);

            if (_options.AutoPreloadAssets
                && syncResult.Status is PromoterSyncStatus.Updated or PromoterSyncStatus.NotModified)
            {
                _ = await PreloadAssetsAsync(effectiveContext, cancellationToken).ConfigureAwait(false);
            }

            return syncResult;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public IReadOnlyList<PromoterFestival> GetActiveFestivals(
        PromoterClientContext? context = null,
        bool includeDismissed = false)
    {
        var effectiveContext = context ?? _defaultContextFactory();
        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            return EvaluateFestivalsLocked(effectiveContext, includeDismissed);
        }
    }

    public PromoterFestival? GetPrimaryFestival(
        PromoterClientContext? context = null,
        bool includeDismissed = false)
    {
        var active = GetActiveFestivals(context, includeDismissed);
        return active.Count > 0 ? active[0] : null;
    }

    public IReadOnlyList<PromoterMenuItem> GetMenuItems(
        PromoterMenuPlacement? placement = null,
        PromoterClientContext? context = null)
    {
        var effectiveContext = context ?? _defaultContextFactory();
        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            var items = EvaluateMenusLocked(effectiveContext);
            if (placement is { } targetPlacement)
                return items.Where(m => m.Placement == targetPlacement).ToList();
            return items;
        }
    }

    public IReadOnlyList<PromoterTip> GetActiveTips(
        PromoterPresentation? presentation = null,
        PromoterClientContext? context = null,
        bool includeDismissed = false)
    {
        var effectiveContext = context ?? _defaultContextFactory();
        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            var items = EvaluateTipsLocked(effectiveContext, includeDismissed);
            if (presentation is { } targetPresentation)
                return items.Where(t => t.Presentation == targetPresentation).ToList();
            return items;
        }
    }

    public IReadOnlyList<PromoterWarning> GetActiveWarnings(
        PromoterWarningSeverity? minSeverity = null,
        PromoterPresentation? presentation = null,
        PromoterClientContext? context = null,
        bool includeDismissed = false)
    {
        var effectiveContext = context ?? _defaultContextFactory();
        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            var items = EvaluateWarningsLocked(effectiveContext, includeDismissed);
            IEnumerable<PromoterWarning> query = items;
            if (minSeverity is { } minSev)
                query = query.Where(w => w.Severity >= minSev);
            if (presentation is { } targetPres)
                query = query.Where(w => w.Presentation == targetPres);
            return query.ToList();
        }
    }

    public bool TryGetCustomPayload(string key, out JsonElement payload)
    {
        payload = default;
        if (string.IsNullOrWhiteSpace(key))
            return false;

        lock (_stateLock)
        {
            var custom = _currentManifest?.CustomPayloads;
            if (custom is null)
                return false;

            if (custom.TryGetValue(key, out payload))
                return true;

            foreach (var kv in custom)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    payload = kv.Value;
                    return true;
                }
            }

            return false;
        }
    }

    public IReadOnlyList<PromoterAsset> GetAvailableAssets(
        PromoterAssetKind? kind = null,
        PromoterClientContext? context = null)
    {
        var effectiveContext = context ?? _defaultContextFactory();
        lock (_stateLock)
        {
            var items = EvaluateAssetsLocked(effectiveContext);
            if (kind is { } targetKind)
                return items.Where(a => a.Kind == targetKind).ToList();
            return items;
        }
    }

    public PromoterAsset? FindAsset(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            return null;

        lock (_stateLock)
        {
            return _currentManifest?.Assets?.FirstOrDefault(
                a => a is not null && string.Equals(a.Id, assetId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public string? TryGetCachedAssetPath(string assetId)
    {
        var asset = FindAsset(assetId);
        return asset is null ? null : _assetStore.TryGetVerifiedAssetPath(asset);
    }

    public Task<PromoterAssetResult> EnsureAssetAsync(
        string assetId,
        IProgress<PromoterDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var asset = FindAsset(assetId);
        if (asset is null)
        {
            return Task.FromResult(new PromoterAssetResult(
                Success: false,
                AssetId: assetId ?? string.Empty,
                ErrorMessage: $"Promoter asset '{assetId}' was not found in the active manifest."));
        }

        return _assetStore.EnsureAssetAsync(asset, _contentSource, progress, cancellationToken);
    }

    public async Task<IReadOnlyList<PromoterAssetResult>> PreloadAssetsAsync(
        PromoterClientContext? context = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var assets = GetAvailableAssets(context: context)
            .Where(a => a.Preload)
            .ToList();

        if (assets.Count == 0)
            return [];

        var results = new List<PromoterAssetResult>(assets.Count);
        foreach (var asset in assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _assetStore
                .EnsureAssetAsync(asset, _contentSource, progress: null, cancellationToken)
                .ConfigureAwait(false);
            results.Add(result);
        }

        return results;
    }

    public int CleanupUnusedAssets()
    {
        List<PromoterAsset> activeAssets;
        lock (_stateLock)
        {
            activeAssets = _currentManifest?.Assets?.Where(a => a is not null).ToList() ?? [];
        }

        return _assetStore.CleanupUnusedAssets(activeAssets);
    }

    public void MarkShown(string itemId, DateTimeOffset? shownAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return;

        PromoterSnapshot snapshot;
        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            _interactionState.LastShownUtc[itemId.Trim()] = shownAtUtc ?? DateTimeOffset.UtcNow;
            PersistInteractionStateLocked();
            snapshot = EvaluateSnapshotLocked(_defaultContextFactory(), _lastSyncStatus);
            _currentSnapshot = snapshot;
        }

        ContentUpdated?.Invoke(snapshot);
    }

    public void Dismiss(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return;

        PromoterSnapshot snapshot;
        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            if (!_interactionState.DismissedIds.Add(itemId.Trim()))
                return;
            PersistInteractionStateLocked();
            snapshot = EvaluateSnapshotLocked(_defaultContextFactory(), _lastSyncStatus);
            _currentSnapshot = snapshot;
        }

        ContentUpdated?.Invoke(snapshot);
    }

    public void AcknowledgeWarning(string warningId)
    {
        if (string.IsNullOrWhiteSpace(warningId))
            return;

        PromoterSnapshot snapshot;
        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            var trimmed = warningId.Trim();
            var changed = _interactionState.AcknowledgedWarningIds.Add(trimmed);
            changed |= _interactionState.DismissedIds.Add(trimmed);
            if (!changed)
                return;
            PersistInteractionStateLocked();
            snapshot = EvaluateSnapshotLocked(_defaultContextFactory(), _lastSyncStatus);
            _currentSnapshot = snapshot;
        }

        ContentUpdated?.Invoke(snapshot);
    }

    public bool IsDismissed(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return false;

        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            return _interactionState.DismissedIds.Contains(itemId.Trim());
        }
    }

    public bool IsWarningAcknowledged(string warningId)
    {
        if (string.IsNullOrWhiteSpace(warningId))
            return false;

        lock (_stateLock)
        {
            EnsureInteractionStateLoadedLocked();
            return _interactionState.AcknowledgedWarningIds.Contains(warningId.Trim());
        }
    }

    public void ResetInteractionState()
    {
        PromoterSnapshot snapshot;
        lock (_stateLock)
        {
            _interactionState = new PromoterInteractionState();
            _interactionStateLoaded = true;
            PersistInteractionStateLocked();
            snapshot = EvaluateSnapshotLocked(_defaultContextFactory(), _lastSyncStatus);
            _currentSnapshot = snapshot;
        }

        ContentUpdated?.Invoke(snapshot);
    }

    private TimeSpan ResolveRefreshInterval(PromoterManifest? manifest)
    {
        if (manifest is not null && manifest.TtlMinutes > 0)
        {
            var clamped = Math.Clamp(manifest.TtlMinutes, 5, 7 * 24 * 60);
            return TimeSpan.FromMinutes(clamped);
        }

        return _options.DefaultRefreshInterval > TimeSpan.Zero
            ? _options.DefaultRefreshInterval
            : TimeSpan.FromHours(6);
    }

    private void SetSyncStatus(PromoterSyncStatus status)
    {
        lock (_stateLock)
            _lastSyncStatus = status;
    }

    private PromoterSnapshot EvaluateSnapshotLocked(PromoterClientContext context, PromoterSyncStatus status)
    {
        if (_currentManifest is null)
        {
            return PromoterSnapshot.Empty with
            {
                EvaluatedAtUtc = context.EffectiveNowUtc,
                SyncStatus = status
            };
        }

        var festivals = EvaluateFestivalsLocked(context, includeDismissed: false);
        var menus = EvaluateMenusLocked(context);
        var tips = EvaluateTipsLocked(context, includeDismissed: false);
        var warnings = EvaluateWarningsLocked(context, includeDismissed: false);
        var assets = EvaluateAssetsLocked(context);
        var customPayloads = _currentManifest.CustomPayloads is not null
            ? new Dictionary<string, JsonElement>(_currentManifest.CustomPayloads, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        return new PromoterSnapshot(
            Revision: _currentManifest.Revision ?? string.Empty,
            PublishedAtUtc: _currentManifest.PublishedAtUtc,
            EvaluatedAtUtc: context.EffectiveNowUtc,
            SyncStatus: status,
            Festivals: festivals,
            Menus: menus,
            Tips: tips,
            Warnings: warnings,
            Assets: assets,
            CustomPayloads: customPayloads);
    }

    private List<PromoterFestival> EvaluateFestivalsLocked(PromoterClientContext context, bool includeDismissed)
    {
        var list = _currentManifest?.Festivals;
        if (list is null || list.Count == 0)
            return [];

        return list
            .Where(f => PromoterRuleEvaluator.Matches(f, context))
            .Where(f => includeDismissed || !f.Dismissible || !_interactionState.DismissedIds.Contains(f.Id))
            .OrderByDescending(f => f.Priority)
            .ThenBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<PromoterMenuItem> EvaluateMenusLocked(PromoterClientContext context)
    {
        var list = _currentManifest?.Menus;
        if (list is null || list.Count == 0)
            return [];

        return list
            .Where(m => PromoterRuleEvaluator.Matches(m, context))
            .OrderBy(m => m.Placement)
            .ThenBy(m => m.Order)
            .ThenByDescending(m => m.Priority)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<PromoterTip> EvaluateTipsLocked(PromoterClientContext context, bool includeDismissed)
    {
        var list = _currentManifest?.Tips;
        if (list is null || list.Count == 0)
            return [];

        var now = context.EffectiveNowUtc;
        return list
            .Where(t => PromoterRuleEvaluator.Matches(t, context))
            .Where(t => includeDismissed || IsEligibleForDisplayLocked(t.Id, t.Dismissible, t.ShowOnce, t.CooldownHours, requireAck: false, now))
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<PromoterWarning> EvaluateWarningsLocked(PromoterClientContext context, bool includeDismissed)
    {
        var list = _currentManifest?.Warnings;
        if (list is null || list.Count == 0)
            return [];

        var now = context.EffectiveNowUtc;
        return list
            .Where(w => PromoterRuleEvaluator.Matches(w, context))
            .Where(w => includeDismissed || IsEligibleForDisplayLocked(w.Id, w.Dismissible, w.ShowOnce, w.CooldownHours, w.RequireAcknowledge, now))
            .OrderByDescending(w => w.Severity)
            .ThenByDescending(w => w.Priority)
            .ThenBy(w => w.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<PromoterAsset> EvaluateAssetsLocked(PromoterClientContext context)
    {
        var list = _currentManifest?.Assets;
        if (list is null || list.Count == 0)
            return [];

        return list
            .Where(a => PromoterRuleEvaluator.Matches(a, context))
            .OrderByDescending(a => a.Priority)
            .ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private bool IsEligibleForDisplayLocked(
        string id,
        bool dismissible,
        bool showOnce,
        int cooldownHours,
        bool requireAck,
        DateTimeOffset nowUtc)
    {
        if (requireAck && _interactionState.AcknowledgedWarningIds.Contains(id))
            return false;

        if (dismissible && _interactionState.DismissedIds.Contains(id))
            return false;

        if (_interactionState.LastShownUtc.TryGetValue(id, out var lastShown))
        {
            if (showOnce)
                return false;

            if (cooldownHours > 0 && (nowUtc - lastShown) < TimeSpan.FromHours(cooldownHours))
                return false;
        }

        return true;
    }

    private void LoadManifestCacheLocked()
    {
        if (!File.Exists(_manifestCachePath))
            return;

        try
        {
            using var fs = File.OpenRead(_manifestCachePath);
            var envelope = JsonSerializer.Deserialize(fs, PromoterJsonContext.Default.PromoterCacheEnvelope);
            if (envelope?.Manifest is not null && PromoterRuleEvaluator.ValidateManifest(envelope.Manifest, out _))
            {
                _currentManifest = envelope.Manifest;
                _cachedFeedUrl = envelope.FeedUrl;
                _cachedETag = envelope.ETag;
                _cachedLastModified = envelope.LastModified;
                _lastSyncedAtUtc = envelope.LastSyncedAtUtc;
                if (_lastSyncStatus == PromoterSyncStatus.Idle)
                    _lastSyncStatus = PromoterSyncStatus.CachedFallback;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load cached promoter manifest from {Path}", _manifestCachePath);
        }
    }

    private void PersistManifestCacheLocked()
    {
        try
        {
            Directory.CreateDirectory(_options.CacheDirectory);
            var envelope = new PromoterCacheEnvelope
            {
                Version = 1,
                FeedUrl = _cachedFeedUrl,
                ETag = _cachedETag,
                LastModified = _cachedLastModified,
                LastSyncedAtUtc = _lastSyncedAtUtc,
                Manifest = _currentManifest
            };
            var json = JsonSerializer.Serialize(envelope, PromoterJsonContext.Default.PromoterCacheEnvelope);
            WriteAtomicText(_manifestCachePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist promoter manifest cache to {Path}", _manifestCachePath);
        }
    }

    private void EnsureInteractionStateLoadedLocked()
    {
        if (_interactionStateLoaded)
            return;

        _interactionStateLoaded = true;
        if (!File.Exists(_interactionStatePath))
            return;

        try
        {
            using var fs = File.OpenRead(_interactionStatePath);
            var loaded = JsonSerializer.Deserialize(fs, PromoterJsonContext.Default.PromoterInteractionState);
            if (loaded is not null)
            {
                _interactionState = new PromoterInteractionState
                {
                    Version = loaded.Version,
                    DismissedIds = new HashSet<string>(loaded.DismissedIds ?? [], StringComparer.OrdinalIgnoreCase),
                    AcknowledgedWarningIds = new HashSet<string>(loaded.AcknowledgedWarningIds ?? [], StringComparer.OrdinalIgnoreCase),
                    LastShownUtc = new Dictionary<string, DateTimeOffset>(loaded.LastShownUtc ?? [], StringComparer.OrdinalIgnoreCase)
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load promoter interaction state from {Path}", _interactionStatePath);
        }
    }

    private void PersistInteractionStateLocked()
    {
        try
        {
            Directory.CreateDirectory(_options.CacheDirectory);
            var json = JsonSerializer.Serialize(_interactionState, PromoterJsonContext.Default.PromoterInteractionState);
            WriteAtomicText(_interactionStatePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist promoter interaction state to {Path}", _interactionStatePath);
        }
    }

    private static void WriteAtomicText(string targetPath, string content)
    {
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
            }
        }
    }

    private static PromoterClientContext CreateFallbackClientContext()
    {
        var version = typeof(PrecursorPromoterService).Assembly.GetName().Version ?? new Version(1, 0, 0, 0);
        return new PromoterClientContext(
            AppVersion: PromoterRuleEvaluator.NormalizeVersion(version),
            Locale: CultureInfo.CurrentUICulture.Name);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsContentSource)
            _contentSource.Dispose();
        _syncGate.Dispose();
    }
}
