using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FishZeta.Bootstrapper.Models;

namespace FishZeta.Bootstrapper.Services
{
    public sealed class ReleaseDownloadService : IDisposable
    {
        public const string DefaultManifestUrl =
            "https://github.com/y0609260926/fish-zeta/releases/latest/download/update-manifest.json";

        private const int MaxManifestBytes = 1024 * 1024;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsClient;

        static ReleaseDownloadService()
        {
            // Enable TLS 1.2 and TLS 1.3 (0x3000 = 12288) on .NET Framework 4.8.
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            }
            catch
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
        }

        public ReleaseDownloadService(HttpClient? httpClient = null)
        {
            if (httpClient == null)
            {
                _httpClient = CreateDefaultHttpClient();
                _ownsClient = true;
            }
            else
            {
                _httpClient = httpClient;
                _ownsClient = false;
            }
        }

        public static HttpClient CreateDefaultHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10
            };

            var client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FishZetaLauncher", "1.0"));
            return client;
        }

        public static bool IsAllowedUri(string? rawUrl, out Uri? uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(rawUrl))
                return false;

            if (!Uri.TryCreate(rawUrl!.Trim(), UriKind.Absolute, out var parsed))
                return false;

            if (parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                uri = parsed;
                return true;
            }

            if (parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && parsed.IsLoopback)
            {
                uri = parsed;
                return true;
            }

            return false;
        }

        public static bool IsValidHexHash(string? hash, int expectedHexLength)
        {
            if (string.IsNullOrWhiteSpace(hash))
                return false;

            var trimmed = hash!.Trim();
            if (trimmed.Length != expectedHexLength)
                return false;

            for (var i = 0; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                    return false;
            }

            return true;
        }

        public async Task<ReleaseManifest> FetchManifestAsync(
            string? manifestUrl = null,
            CancellationToken cancellationToken = default)
        {
            var targetUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl!.Trim();
            if (!IsAllowedUri(targetUrl, out var uri) || uri == null)
                throw new InvalidOperationException(BootstrapStrings.ErrorDisallowedUrl);

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                    using (var response = await _httpClient
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                        .ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();

                        var finalUrl = response.RequestMessage?.RequestUri?.ToString();
                        if (!string.IsNullOrEmpty(finalUrl) && !IsAllowedUri(finalUrl, out _))
                            throw new InvalidDataException(BootstrapStrings.ErrorDisallowedUrl);

                        if (response.Content.Headers.ContentLength is long len && len > MaxManifestBytes)
                            throw new InvalidDataException("Release manifest exceeds maximum allowed size.");

                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var ms = new MemoryStream())
                        {
                            var buf = new byte[8192];
                            while (true)
                            {
                                var read = await stream.ReadAsync(buf, 0, buf.Length, timeoutCts.Token).ConfigureAwait(false);
                                if (read <= 0)
                                    break;
                                if (ms.Length + read > MaxManifestBytes)
                                    throw new InvalidDataException("Release manifest exceeds maximum allowed size.");
                                ms.Write(buf, 0, read);
                            }

                            ms.Position = 0;
                            var manifest = DeserializeManifest(ms);
                            ValidateManifest(manifest);
                            return manifest;
                        }
                    }
                }
            }
        }

        internal static ReleaseManifest DeserializeManifest(Stream jsonStream)
        {
            var serializer = new DataContractJsonSerializer(typeof(ReleaseManifest));
            var manifest = serializer.ReadObject(jsonStream) as ReleaseManifest;
            if (manifest == null)
                throw new InvalidDataException("Unable to parse release manifest JSON.");
            return manifest;
        }

        internal static void ValidateManifest(ReleaseManifest manifest)
        {
            if (string.IsNullOrWhiteSpace(manifest.Version))
                throw new InvalidDataException("Release manifest is missing version.");
            if (!IsAllowedUri(manifest.DownloadUrl, out _))
                throw new InvalidDataException(BootstrapStrings.ErrorDisallowedUrl);
            if (!IsValidHexHash(manifest.Sha256, 64))
                throw new InvalidDataException("Release manifest is missing a valid SHA-256 hash.");
        }

        public async Task<string> DownloadAndVerifyFileAsync(
            string url,
            string destinationPath,
            HashAlgorithmName? hashAlgorithm,
            string? expectedHexHash,
            long expectedSizeBytes,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!IsAllowedUri(url, out var uri) || uri == null)
                throw new InvalidOperationException(BootstrapStrings.ErrorDisallowedUrl);

            var destDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            var tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".part";

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                using (var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();

                    var finalUrl = response.RequestMessage?.RequestUri?.ToString();
                    if (!string.IsNullOrEmpty(finalUrl) && !IsAllowedUri(finalUrl, out _))
                        throw new InvalidDataException(BootstrapStrings.ErrorDisallowedUrl);

                    var totalBytes = response.Content.Headers.ContentLength ?? expectedSizeBytes;
                    long received = 0;
                    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                    long lastReportMs = 0;

                    using (var hasher = hashAlgorithm.HasValue ? IncrementalHash.CreateHash(hashAlgorithm.Value) : null)
                    {
                        using (var remoteStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                        {
                            var buffer = new byte[81920];
                            while (true)
                            {
                                var read = await remoteStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                                if (read <= 0)
                                    break;

                                hasher?.AppendData(buffer, 0, read);
                                await fileStream.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                                received += read;

                                var elapsedMs = stopwatch.ElapsedMilliseconds;
                                if (elapsedMs - lastReportMs >= 120 || (totalBytes > 0 && received >= totalBytes))
                                {
                                    lastReportMs = elapsedMs;
                                    var speed = elapsedMs > 0 ? received * 1000.0 / elapsedMs : 0.0;
                                    progress?.Report(new TransferProgress(received, totalBytes, speed));
                                }
                            }
                        }

                        var finalSpeed = stopwatch.ElapsedMilliseconds > 0
                            ? received * 1000.0 / stopwatch.ElapsedMilliseconds
                            : 0.0;
                        progress?.Report(new TransferProgress(received, totalBytes > 0 ? totalBytes : received, finalSpeed));

                        if (hasher != null && !string.IsNullOrWhiteSpace(expectedHexHash))
                        {
                            var actualHash = BytesToHexLower(hasher.GetHashAndReset());
                            if (!string.Equals(actualHash, expectedHexHash!.Trim(), StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException(BootstrapStrings.ErrorHashMismatch);
                        }
                    }
                }

                if (File.Exists(destinationPath))
                    File.Delete(destinationPath);
                File.Move(tempPath, destinationPath);
                return destinationPath;
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }

        public static void ExtractZipSafely(string zipPath, string destinationDirectory)
        {
            Directory.CreateDirectory(destinationDirectory);
            var fullRoot = Path.GetFullPath(destinationDirectory);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                fullRoot += Path.DirectorySeparatorChar;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.FullName))
                        continue;

                    var targetPath = Path.GetFullPath(Path.Combine(fullRoot, entry.FullName));
                    if (!targetPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(BootstrapStrings.ErrorUnsafeArchivePath);

                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                        entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(targetPath);
                        continue;
                    }

                    var parentDir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    entry.ExtractToFile(targetPath, overwrite: true);
                }
            }
        }

        internal static string BytesToHexLower(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            const string hex = "0123456789abcdef";
            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                chars[i * 2] = hex[b >> 4];
                chars[i * 2 + 1] = hex[b & 0x0F];
            }
            return new string(chars);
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
                // Ignore cleanup failure
            }
        }

        public void Dispose()
        {
            if (_ownsClient)
                _httpClient.Dispose();
        }
    }
}
