using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Fish.Precursor.Promoter.Contracts;
using Fish.Precursor.Promoter.Models;
using Fish.Precursor.Promoter.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fish.Precursor.Promoter.Services;

public sealed class HttpPromoterContentSource : IPromoterContentSource
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly PromoterOptions _options;
    private readonly ILogger<HttpPromoterContentSource> _logger;
    private volatile bool _disposed;

    public HttpPromoterContentSource(
        PromoterOptions options,
        HttpClient? httpClient = null,
        ILogger<HttpPromoterContentSource>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? NullLogger<HttpPromoterContentSource>.Instance;

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(8)
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public async Task<PromoterManifestFetchResult> FetchManifestAsync(
        Uri feedUri,
        string? eTag = null,
        string? lastModified = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!PromoterUriValidator.IsAllowedUri(feedUri.ToString(), _options.AllowLoopbackHttp, out _))
            return new PromoterManifestFetchResult(false, ErrorMessage: $"Disallowed promoter feed URI: {feedUri}");

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, feedUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(_options.UserAgent) && !request.Headers.UserAgent.Any())
                request.Headers.UserAgent.ParseAdd(_options.UserAgent);

            if (!string.IsNullOrWhiteSpace(eTag) && EntityTagHeaderValue.TryParse(eTag, out var parsedETag))
                request.Headers.IfNoneMatch.Add(parsedETag);

            if (!string.IsNullOrWhiteSpace(lastModified) && DateTimeOffset.TryParse(lastModified, out var parsedMod))
                request.Headers.IfModifiedSince = parsedMod;

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            var finalUri = response.RequestMessage?.RequestUri?.ToString();
            if (!string.IsNullOrWhiteSpace(finalUri)
                && !PromoterUriValidator.IsAllowedUri(finalUri, _options.AllowLoopbackHttp, out _))
            {
                return new PromoterManifestFetchResult(false, ErrorMessage: $"Redirected to disallowed URI: {finalUri}");
            }

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return new PromoterManifestFetchResult(
                    Success: true,
                    NotModified: true,
                    ETag: response.Headers.ETag?.ToString() ?? eTag,
                    LastModified: response.Content.Headers.LastModified?.ToString("R") ?? lastModified);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new PromoterManifestFetchResult(
                    Success: false,
                    ErrorMessage: $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
            }

            var maxBytes = Math.Max(4096, _options.MaxManifestBytes);
            if (response.Content.Headers.ContentLength is long contentLen && contentLen > maxBytes)
            {
                return new PromoterManifestFetchResult(
                    Success: false,
                    ErrorMessage: $"Promoter manifest exceeds maximum size ({maxBytes} bytes).");
            }

            await using var rawStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await rawStream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                if (read <= 0)
                    break;

                if (ms.Length + read > maxBytes)
                {
                    return new PromoterManifestFetchResult(
                        Success: false,
                        ErrorMessage: $"Promoter manifest exceeds maximum size ({maxBytes} bytes).");
                }

                await ms.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
            }

            ms.Position = 0;
            var manifest = await JsonSerializer
                .DeserializeAsync(ms, PromoterJsonContext.Default.PromoterManifest, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!PromoterRuleEvaluator.ValidateManifest(manifest, out var validationError) || manifest is null)
            {
                return new PromoterManifestFetchResult(false, ErrorMessage: validationError);
            }

            return new PromoterManifestFetchResult(
                Success: true,
                NotModified: false,
                Manifest: manifest,
                ETag: response.Headers.ETag?.ToString(),
                LastModified: response.Content.Headers.LastModified?.ToString("R"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch promoter manifest from {FeedUri}", feedUri);
            return new PromoterManifestFetchResult(false, ErrorMessage: ex.Message);
        }
    }

    public async Task<PromoterAssetResult> DownloadAssetAsync(
        PromoterAsset asset,
        string destinationPath,
        IProgress<PromoterDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!PromoterUriValidator.IsAllowedUri(asset.DownloadUrl, _options.AllowLoopbackHttp, out var downloadUri)
            || downloadUri is null)
        {
            return new PromoterAssetResult(false, asset.Id, ErrorMessage: $"Disallowed asset URL: {asset.DownloadUrl}");
        }

        if (!PromoterUriValidator.IsValidSha256Hex(asset.Sha256))
        {
            return new PromoterAssetResult(false, asset.Id, ErrorMessage: "Asset manifest entry is missing a valid SHA-256 digest.");
        }

        var maxBytes = Math.Max(4096L, _options.MaxAssetBytes);
        if (asset.SizeBytes > maxBytes)
        {
            return new PromoterAssetResult(false, asset.Id, ErrorMessage: $"Asset exceeds maximum allowed size ({maxBytes} bytes).");
        }

        var parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.download";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            if (!string.IsNullOrWhiteSpace(_options.UserAgent) && !request.Headers.UserAgent.Any())
                request.Headers.UserAgent.ParseAdd(_options.UserAgent);

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var finalUri = response.RequestMessage?.RequestUri?.ToString();
            if (!string.IsNullOrWhiteSpace(finalUri)
                && !PromoterUriValidator.IsAllowedUri(finalUri, _options.AllowLoopbackHttp, out _))
            {
                return new PromoterAssetResult(false, asset.Id, ErrorMessage: $"Redirected to disallowed asset URI: {finalUri}");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new PromoterAssetResult(
                    false,
                    asset.Id,
                    ErrorMessage: $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
            }

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is long declaredLen && declaredLen > maxBytes)
            {
                return new PromoterAssetResult(false, asset.Id, ErrorMessage: $"Asset exceeds maximum allowed size ({maxBytes} bytes).");
            }

            var totalBytes = contentLength ?? Math.Max(0, asset.SizeBytes);
            long received = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var lastReportTick = Environment.TickCount64;
                progress?.Report(new PromoterDownloadProgress(0, totalBytes));

                while (true)
                {
                    var n = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (n <= 0)
                        break;

                    received += n;
                    if (received > maxBytes)
                    {
                        return new PromoterAssetResult(false, asset.Id, ErrorMessage: $"Asset exceeds maximum allowed size ({maxBytes} bytes).");
                    }

                    hasher.AppendData(buffer, 0, n);
                    await fileStream.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);

                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastReportTick >= 150 || (totalBytes > 0 && received >= totalBytes))
                    {
                        lastReportTick = nowTick;
                        progress?.Report(new PromoterDownloadProgress(received, totalBytes));
                    }
                }
            }

            var actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            var expectedSha256 = asset.Sha256.Trim().ToLowerInvariant();
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
            {
                TryDeleteFile(tempPath);
                return new PromoterAssetResult(
                    false,
                    asset.Id,
                    Sha256: actualSha256,
                    ErrorMessage: $"SHA-256 mismatch (expected {expectedSha256}, actual {actualSha256}).");
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            progress?.Report(new PromoterDownloadProgress(received, totalBytes > 0 ? totalBytes : received));

            return new PromoterAssetResult(
                Success: true,
                AssetId: asset.Id,
                LocalPath: destinationPath,
                FromCache: false,
                SizeBytes: received,
                Sha256: actualSha256);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            _logger.LogWarning(ex, "Failed to download promoter asset '{AssetId}' from {Url}", asset.Id, asset.DownloadUrl);
            return new PromoterAssetResult(false, asset.Id, ErrorMessage: ex.Message);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
