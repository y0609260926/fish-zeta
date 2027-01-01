using System.Collections.Concurrent;
using System.Security.Cryptography;
using Fish.Precursor.Promoter.Contracts;
using Fish.Precursor.Promoter.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fish.Precursor.Promoter.Services;

public sealed class PromoterAssetStore : IPromoterAssetStore
{
    private readonly ILogger<PromoterAssetStore> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _assetLocks = new(StringComparer.OrdinalIgnoreCase);

    public string AssetsDirectory { get; }

    public PromoterAssetStore(string cacheRootDirectory, ILogger<PromoterAssetStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(cacheRootDirectory))
            throw new ArgumentException("Cache root directory is required.", nameof(cacheRootDirectory));

        AssetsDirectory = Path.Combine(cacheRootDirectory, "Assets");
        _logger = logger ?? NullLogger<PromoterAssetStore>.Instance;
    }

    public string GetExpectedAssetPath(PromoterAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var safeId = PromoterUriValidator.SanitizeFileName(asset.Id, "asset");
        var safeName = PromoterUriValidator.SanitizeFileName(
            string.IsNullOrWhiteSpace(asset.FileName) ? $"{safeId}.bin" : asset.FileName,
            $"{safeId}.bin");
        var hashPrefix = PromoterUriValidator.IsValidSha256Hex(asset.Sha256)
            ? asset.Sha256.Trim()[..12].ToLowerInvariant()
            : "unverified";

        var finalFileName = $"{safeId}_{hashPrefix}_{safeName}";
        var fullRoot = Path.GetFullPath(AssetsDirectory);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, finalFileName));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Resolved asset path escapes the cache directory.");

        return fullPath;
    }

    public string? TryGetVerifiedAssetPath(PromoterAsset asset)
    {
        if (asset is null || string.IsNullOrWhiteSpace(asset.Id) || !PromoterUriValidator.IsValidSha256Hex(asset.Sha256))
            return null;

        var path = GetExpectedAssetPath(asset);
        if (!File.Exists(path))
            return null;

        if (!VerifyFileSha256(path, asset.Sha256))
        {
            TryDeleteFile(path);
            return null;
        }

        return path;
    }

    public async Task<PromoterAssetResult> EnsureAssetAsync(
        PromoterAsset asset,
        IPromoterContentSource contentSource,
        IProgress<PromoterDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(contentSource);

        if (string.IsNullOrWhiteSpace(asset.Id))
            return new PromoterAssetResult(false, string.Empty, ErrorMessage: "Asset ID is required.");

        if (!PromoterUriValidator.IsValidSha256Hex(asset.Sha256))
            return new PromoterAssetResult(false, asset.Id, ErrorMessage: "Asset SHA-256 is invalid.");

        var gate = _assetLocks.GetOrAdd(asset.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cachedPath = TryGetVerifiedAssetPath(asset);
            if (!string.IsNullOrEmpty(cachedPath))
            {
                var fi = new FileInfo(cachedPath);
                return new PromoterAssetResult(
                    Success: true,
                    AssetId: asset.Id,
                    LocalPath: cachedPath,
                    FromCache: true,
                    SizeBytes: fi.Length,
                    Sha256: asset.Sha256.Trim().ToLowerInvariant());
            }

            Directory.CreateDirectory(AssetsDirectory);
            var targetPath = GetExpectedAssetPath(asset);
            return await contentSource
                .DownloadAssetAsync(asset, targetPath, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public int CleanupUnusedAssets(IEnumerable<PromoterAsset> activeAssets)
    {
        if (!Directory.Exists(AssetsDirectory))
            return 0;

        var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (activeAssets is not null)
        {
            foreach (var asset in activeAssets)
            {
                if (asset is null || string.IsNullOrWhiteSpace(asset.Id))
                    continue;
                try
                {
                    keepPaths.Add(Path.GetFullPath(GetExpectedAssetPath(asset)));
                }
                catch
                {
                }
            }
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(AssetsDirectory))
        {
            var full = Path.GetFullPath(file);
            if (keepPaths.Contains(full))
                continue;

            if (TryDeleteFile(full))
                removed++;
        }

        if (removed > 0)
            _logger.LogInformation("Removed {Count} unused promoter cached assets.", removed);

        return removed;
    }

    internal static bool VerifyFileSha256(string filePath, string expectedSha256)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = SHA256.HashData(fs);
            var actual = Convert.ToHexStringLower(hash);
            return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }
}
