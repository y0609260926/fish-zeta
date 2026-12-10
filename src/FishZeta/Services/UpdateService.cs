using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using FishZeta.Models;
using FishZeta.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed record UpdateStageResult(
    bool Success,
    PreparedUpdate? Prepared = null,
    string? ErrorMessage = null,
    bool IsCanceled = false);

public interface IUpdateService
{
    Version CurrentVersion { get; }
    AppVersionInfo CurrentVersionInfo { get; }
    UpdateStateSnapshot CurrentState { get; }
    bool HasAvailableUpdate { get; }
    event Action<UpdateStateSnapshot>? StateChanged;

    Task<UpdateCheckResult> CheckForUpdatesAsync(
        string? customFeedUrl = null,
        bool isManual = true,
        CancellationToken cancellationToken = default);

    Task<UpdateStageResult> DownloadAndStageUpdateAsync(
        UpdateManifest manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    bool TryLaunchUpdateApplier(
        PreparedUpdate prepared,
        Action requestShutdown,
        out string? errorMessage);

    void CleanupOldUpdateArtifacts();
}

public sealed class UpdateService : IUpdateService, IDisposable
{
    public const string DefaultRepositoryOwner = "y0609260926";
    public const string DefaultRepositoryName = "fish-zeta";
    public const string DefaultRepositoryUrl = $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}";
    public const string DefaultIssuesUrl = $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/issues";
    public const string DefaultManifestUrl = $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/releases/latest/download/update-manifest.json";
    public const string DefaultReleasesPageUrl = $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/releases/latest";
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);

    private static readonly TimeSpan ManifestRequestTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<UpdateService> _logger;
    private readonly string _updatesRootDir;
    private readonly string _appBaseDir;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private UpdateStateSnapshot _currentState;
    private volatile bool _disposed;

    public Version CurrentVersion { get; }
    public AppVersionInfo CurrentVersionInfo { get; }

    public UpdateStateSnapshot CurrentState
    {
        get
        {
            lock (_stateLock)
                return _currentState;
        }
    }

    public bool HasAvailableUpdate
    {
        get
        {
            var stage = CurrentState.Stage;
            return stage is UpdateStage.UpdateAvailable
                or UpdateStage.Downloading
                or UpdateStage.Verifying
                or UpdateStage.ReadyToInstall
                or UpdateStage.Applying;
        }
    }

    public event Action<UpdateStateSnapshot>? StateChanged;

    [ActivatorUtilitiesConstructor]
    public UpdateService(ILogger<UpdateService> logger)
        : this(httpClient: null, currentVersion: null, currentBuildVersion: null, updatesRootDir: null, appBaseDir: null, logger: logger)
    {
    }

    public UpdateService(
        HttpClient? httpClient = null,
        Version? currentVersion = null,
        string? updatesRootDir = null,
        string? appBaseDir = null,
        ILogger<UpdateService>? logger = null,
        string? currentBuildVersion = null)
    {
        _logger = logger ?? NullLogger<UpdateService>.Instance;
        var assemblyInfo = AppVersionInfo.FromAssembly();
        CurrentVersion = NormalizeVersion(currentVersion ?? assemblyInfo.DisplayVersion);
        var resolvedBuild = currentBuildVersion ?? (currentVersion is null ? assemblyInfo.BuildVersion : null);
        CurrentVersionInfo = new AppVersionInfo(CurrentVersion, resolvedBuild);

        if (httpClient is null)
        {
            _httpClient = CreateDefaultHttpClient(CurrentVersion);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        _updatesRootDir = !string.IsNullOrWhiteSpace(updatesRootDir)
            ? updatesRootDir
            : AppPaths.UpdatesDirectory;

        _appBaseDir = !string.IsNullOrWhiteSpace(appBaseDir)
            ? appBaseDir
            : AppContext.BaseDirectory;

        _currentState = new UpdateStateSnapshot(UpdateStage.Idle, CurrentVersion);
    }

    public static Version NormalizeVersion(Version version)
        => new(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        var suffixIndex = trimmed.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
            trimmed = trimmed[..suffixIndex];

        if (!Version.TryParse(trimmed, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static bool IsNewerVersion(string? remoteVersionText, Version currentVersion)
    {
        if (!TryParseVersion(remoteVersionText, out var remote))
            return false;

        return remote > NormalizeVersion(currentVersion);
    }

    /// <summary>
    /// Determines whether a remote manifest represents a newer build.
    /// When both remote and local carry valid Apple-style firmware build identifiers (e.g. 26A102),
    /// the decision is driven strictly by the internal build identifier.
    /// Falls back to display SemVer comparison for backwards compatibility with legacy manifests.
    /// </summary>
    public static bool IsUpdateAvailable(UpdateManifest manifest, AppVersionInfo current)
    {
        if (AppleBuildVersion.TryParse(manifest.BuildVersion, out var remoteBuild))
        {
            if (current.TryGetParsedBuild(out var localBuild))
                return remoteBuild > localBuild;

            return TryParseVersion(manifest.Version, out var remoteVer)
                && remoteVer >= NormalizeVersion(current.DisplayVersion);
        }

        return IsNewerVersion(manifest.Version, current.DisplayVersion);
    }

    public static UpdatePatchManifest? FindMatchingPatch(UpdateManifest manifest, AppVersionInfo current)
    {
        if (manifest.Patches is null || manifest.Patches.Count == 0)
            return null;

        if (!current.TryGetParsedBuild(out var localBuild))
            return null;

        foreach (var patch in manifest.Patches)
        {
            if (patch is null)
                continue;

            if (!AppleBuildVersion.TryParse(patch.FromBuildVersion, out var patchFromBuild))
                continue;

            if (patchFromBuild != localBuild)
                continue;

            if (!IsAllowedUpdateUri(patch.DownloadUrl, out _) || !IsValidSha256Hex(patch.Sha256))
                continue;

            return patch;
        }

        return null;
    }

    public static bool ShouldRunAutoCheck(bool autoCheckEnabled, DateTimeOffset? lastCheckUtc, DateTimeOffset nowUtc)
    {
        if (!autoCheckEnabled)
            return false;

        if (lastCheckUtc is null)
            return true;

        return (nowUtc - lastCheckUtc.Value) >= AutoCheckInterval;
    }

    public static bool IsAllowedUpdateUri(string? rawUrl, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed))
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

    public static bool IsValidSha256Hex(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
            return false;

        var trimmed = hash.Trim();
        if (trimmed.Length != 64)
            return false;

        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiHexDigit(ch))
                return false;
        }

        return true;
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string? customFeedUrl = null,
        bool isManual = true,
        CancellationToken cancellationToken = default)
    {
        var feedUrl = string.IsNullOrWhiteSpace(customFeedUrl) ? DefaultManifestUrl : customFeedUrl.Trim();
        if (!IsAllowedUpdateUri(feedUrl, out var feedUri) || feedUri is null)
        {
            var invalidMsg = Strings.Update_ErrorInvalidFeedUrl;
            if (isManual)
                SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, ErrorMessage: invalidMsg));
            return new UpdateCheckResult(UpdateCheckStatus.Error, CurrentVersion, ErrorMessage: invalidMsg);
        }

        if (!await _operationGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            var existing = CurrentState;
            var status = existing.Stage is UpdateStage.UpdateAvailable or UpdateStage.ReadyToInstall
                ? UpdateCheckStatus.UpdateAvailable
                : (existing.Stage == UpdateStage.UpToDate ? UpdateCheckStatus.UpToDate : UpdateCheckStatus.Skipped);
            return new UpdateCheckResult(
                status,
                CurrentVersion,
                existing.LatestManifest);
        }

        try
        {
            var previousState = CurrentState;
            SetState(previousState with { Stage = UpdateStage.Checking, ErrorMessage = null });
            LogMessages.LogUpdateCheckStarted(_logger, feedUrl, CurrentVersionInfo.FullDisplayText, isManual);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ManifestRequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, feedUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!request.Headers.UserAgent.Any())
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("FishZeta", CurrentVersion.ToString(3)));

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var finalRequestUri = response.RequestMessage?.RequestUri?.ToString();
            if (!string.IsNullOrEmpty(finalRequestUri) && !IsAllowedUpdateUri(finalRequestUri, out _))
                throw new InvalidDataException($"Redirected to disallowed update URI: {finalRequestUri}");

            const int maxManifestBytes = 1024 * 1024;
            if (response.Content.Headers.ContentLength is long contentLen && contentLen > maxManifestBytes)
                throw new InvalidDataException($"Manifest exceeds maximum allowed size ({maxManifestBytes} bytes).");

            await using var rawStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var readBuf = new byte[8192];
            while (true)
            {
                var n = await rawStream.ReadAsync(readBuf, timeoutCts.Token).ConfigureAwait(false);
                if (n <= 0)
                    break;
                if (ms.Length + n > maxManifestBytes)
                    throw new InvalidDataException($"Manifest exceeds maximum allowed size ({maxManifestBytes} bytes).");
                await ms.WriteAsync(readBuf.AsMemory(0, n), timeoutCts.Token).ConfigureAwait(false);
            }
            ms.Position = 0;
            var manifest = await JsonSerializer
                .DeserializeAsync(ms, FishZetaJsonContext.Default.UpdateManifest, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!ValidateManifest(manifest, out var validationError) || manifest is null)
            {
                if (isManual)
                    SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, ErrorMessage: validationError));
                else
                    SetState(previousState);

                return new UpdateCheckResult(UpdateCheckStatus.Error, CurrentVersion, ErrorMessage: validationError);
            }

            if (IsUpdateAvailable(manifest, CurrentVersionInfo))
            {
                LogMessages.LogUpdateAvailable(_logger, manifest.DisplayVersionWithBuild, CurrentVersionInfo.FullDisplayText);

                // Preserve already-staged package if it matches the same remote version and build.
                if (previousState.PreparedUpdate is { } existingPrepared
                    && string.Equals(existingPrepared.Manifest.Version, manifest.Version, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existingPrepared.Manifest.BuildVersion, manifest.BuildVersion, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(existingPrepared.UpdaterExecutablePath))
                {
                    SetState(new UpdateStateSnapshot(
                        UpdateStage.ReadyToInstall,
                        CurrentVersion,
                        LatestManifest: manifest,
                        PreparedUpdate: existingPrepared));
                }
                else
                {
                    SetState(new UpdateStateSnapshot(
                        UpdateStage.UpdateAvailable,
                        CurrentVersion,
                        LatestManifest: manifest));
                }

                return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, CurrentVersion, manifest);
            }

            LogMessages.LogUpdateUpToDate(_logger, CurrentVersionInfo.FullDisplayText, manifest.DisplayVersionWithBuild);
            SetState(new UpdateStateSnapshot(UpdateStage.UpToDate, CurrentVersion, LatestManifest: manifest));
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, manifest);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetState(new UpdateStateSnapshot(UpdateStage.Idle, CurrentVersion));
            return new UpdateCheckResult(UpdateCheckStatus.Skipped, CurrentVersion);
        }
        catch (Exception ex)
        {
            LogMessages.LogUpdateCheckFailed(_logger, ex, feedUrl);
            var errMsg = FormatUpdateErrorMessage(ex, isCheckOperation: true);
            if (isManual)
                SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, ErrorMessage: errMsg));
            else if (CurrentState.Stage == UpdateStage.Checking)
                SetState(CurrentState with { Stage = CurrentState.PreparedUpdate is not null ? UpdateStage.ReadyToInstall : (CurrentState.LatestManifest is not null ? UpdateStage.UpdateAvailable : UpdateStage.Idle) });

            return new UpdateCheckResult(UpdateCheckStatus.Error, CurrentVersion, ErrorMessage: errMsg);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<UpdateStageResult> DownloadAndStageUpdateAsync(
        UpdateManifest manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!ValidateManifest(manifest, out var validationError))
        {
            SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, LatestManifest: manifest, ErrorMessage: validationError));
            return new UpdateStageResult(false, ErrorMessage: validationError);
        }

        if (!IsAllowedUpdateUri(manifest.DownloadUrl, out var downloadUri) || downloadUri is null)
        {
            var err = Strings.Update_ErrorInvalidDownloadUrl;
            SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, LatestManifest: manifest, ErrorMessage: err));
            return new UpdateStageResult(false, ErrorMessage: err);
        }

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? zipPath = null;
        string? stagingDir = null;
        string? runnerDir = null;
        string? deleteListPath = null;

        try
        {
            Directory.CreateDirectory(_updatesRootDir);

            // 1. Try lightweight file-level delta patch if available for the current build.
            var matchedPatch = FindMatchingPatch(manifest, CurrentVersionInfo);
            if (matchedPatch is not null && IsAllowedUpdateUri(matchedPatch.DownloadUrl, out var patchUri) && patchUri is not null)
            {
                try
                {
                    var patchAssetName = SanitizeFileName(string.IsNullOrWhiteSpace(matchedPatch.AssetName)
                        ? $"FishZeta-patch-{matchedPatch.FromBuildVersion}-to-{manifest.BuildVersion ?? manifest.Version}.zip"
                        : matchedPatch.AssetName);

                    var (verifiedPatchZip, patchProgress) = await DownloadAndVerifyArchiveAsync(
                        manifest,
                        patchUri,
                        patchAssetName,
                        matchedPatch.Sha256,
                        matchedPatch.SizeBytes,
                        progress,
                        cancellationToken).ConfigureAwait(false);

                    zipPath = verifiedPatchZip;
                    var sanitizedVersion = SanitizeFileName(manifest.BuildVersion ?? manifest.Version);
                    stagingDir = Path.Combine(_updatesRootDir, $"staging-patch-{sanitizedVersion}-{Guid.NewGuid():N}");
                    ExtractZipSafely(zipPath, stagingDir);

                    // Assemble a self-contained runner outside the target directory so the updater has the full .NET runtime.
                    runnerDir = Path.Combine(_updatesRootDir, $"staging-runner-{sanitizedVersion}-{Guid.NewGuid():N}");
                    var deletedFiles = matchedPatch.DeletedFiles ?? [];
                    AssembleDeltaRunnerDirectory(_appBaseDir, stagingDir, deletedFiles, runnerDir);

                    var updaterExe = Path.Combine(runnerDir, "FishZeta.exe");
                    if (!File.Exists(updaterExe))
                        throw new FileNotFoundException("Assembled delta runner is missing FishZeta.exe.", updaterExe);

                    ValidateStagedRuntimeConsistency(runnerDir);

                    if (deletedFiles.Count > 0)
                    {
                        deleteListPath = Path.Combine(_updatesRootDir, $"delete-{Guid.NewGuid():N}.txt");
                        await File.WriteAllLinesAsync(deleteListPath, deletedFiles, cancellationToken).ConfigureAwait(false);
                    }

                    var preparedPatch = new PreparedUpdate(
                        manifest,
                        zipPath,
                        stagingDir,
                        updaterExe,
                        IsDeltaPatch: true,
                        DeleteListPath: deleteListPath);

                    LogMessages.LogUpdateStaged(_logger, manifest.DisplayVersionWithBuild, stagingDir);
                    SetState(new UpdateStateSnapshot(
                        UpdateStage.ReadyToInstall,
                        CurrentVersion,
                        LatestManifest: manifest,
                        PreparedUpdate: preparedPatch,
                        Progress: patchProgress));

                    return new UpdateStageResult(true, preparedPatch);
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFile(deleteListPath);
                    TryDeleteDirectory(stagingDir);
                    TryDeleteDirectory(runnerDir);
                    throw;
                }
                catch (Exception ex) when (!IsRuntimeAssemblyLoadFailure(ex))
                {
                    LogMessages.LogUpdateDeltaFallback(_logger, matchedPatch.FromBuildVersion, ex.Message);
                    TryDeleteFile(zipPath);
                    TryDeleteFile(deleteListPath);
                    TryDeleteDirectory(stagingDir);
                    TryDeleteDirectory(runnerDir);
                    deleteListPath = null;
                    stagingDir = null;
                    runnerDir = null;
                    zipPath = null;
                }
            }

            // 2. Full portable package download (default or automatic fallback from delta failure).
            var safeAssetName = SanitizeFileName(string.IsNullOrWhiteSpace(manifest.AssetName)
                ? $"FishZeta-v{manifest.Version}-win-x64.zip"
                : manifest.AssetName);

            var (verifiedFullZip, finalProgress) = await DownloadAndVerifyArchiveAsync(
                manifest,
                downloadUri,
                safeAssetName,
                manifest.Sha256,
                manifest.SizeBytes,
                progress,
                cancellationToken).ConfigureAwait(false);

            zipPath = verifiedFullZip;

            var sanitizedFullVersion = SanitizeFileName(manifest.Version);
            stagingDir = Path.Combine(_updatesRootDir, $"staging-{sanitizedFullVersion}-{Guid.NewGuid():N}");
            ExtractZipSafely(zipPath, stagingDir);

            var fullUpdaterExe = Path.Combine(stagingDir, "FishZeta.exe");
            if (!File.Exists(fullUpdaterExe))
            {
                TryDeleteDirectory(stagingDir);
                var missingExeErr = Strings.Update_ErrorPackageMissingExe;
                SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, LatestManifest: manifest, ErrorMessage: missingExeErr));
                return new UpdateStageResult(false, ErrorMessage: missingExeErr);
            }

            var prepared = new PreparedUpdate(manifest, zipPath, stagingDir, fullUpdaterExe);
            LogMessages.LogUpdateStaged(_logger, manifest.DisplayVersionWithBuild, stagingDir);
            SetState(new UpdateStateSnapshot(
                UpdateStage.ReadyToInstall,
                CurrentVersion,
                LatestManifest: manifest,
                PreparedUpdate: prepared,
                Progress: finalProgress));

            return new UpdateStageResult(true, prepared);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(deleteListPath);
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(runnerDir);
            SetState(new UpdateStateSnapshot(UpdateStage.UpdateAvailable, CurrentVersion, LatestManifest: manifest));
            return new UpdateStageResult(false, IsCanceled: true);
        }
        catch (HashMismatchException)
        {
            TryDeleteFile(deleteListPath);
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(runnerDir);
            var hashErr = Strings.Update_ErrorHashMismatch;
            SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, LatestManifest: manifest, ErrorMessage: hashErr));
            return new UpdateStageResult(false, ErrorMessage: hashErr);
        }
        catch (Exception ex)
        {
            LogMessages.LogUpdateDownloadFailed(_logger, ex, manifest.DisplayVersionWithBuild);
            TryDeleteFile(deleteListPath);
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(runnerDir);
            var errMsg = FormatUpdateErrorMessage(ex, isCheckOperation: false);
            SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, LatestManifest: manifest, ErrorMessage: errMsg));
            return new UpdateStageResult(false, ErrorMessage: errMsg);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private sealed class HashMismatchException(string message) : Exception(message);

    internal static string FormatUpdateErrorMessage(Exception ex, bool isCheckOperation)
    {
        if (IsRuntimeAssemblyLoadFailure(ex))
            return Strings.Update_ErrorRestartRequired;

        if (IsTimeoutException(ex))
            return Strings.Update_ErrorTimeout;

        if (FindException<HttpRequestException>(ex) is { } httpEx)
        {
            if (httpEx.StatusCode is { } statusCode)
            {
                return statusCode switch
                {
                    HttpStatusCode.NotFound => Strings.Update_ErrorHttpNotFound,
                    HttpStatusCode.Forbidden => Strings.Update_ErrorHttpForbidden,
                    HttpStatusCode.TooManyRequests => Strings.Update_ErrorHttpRateLimited,
                    _ when (int)statusCode is >= 500 and <= 599 =>
                        string.Format(Strings.Update_ErrorHttpServerFormat, (int)statusCode),
                    _ => string.Format(Strings.Update_ErrorHttpStatusFormat, (int)statusCode)
                };
            }

            if (httpEx.HttpRequestError == HttpRequestError.SecureConnectionError)
                return Strings.Update_ErrorTlsFailed;

            return Strings.Update_ErrorNetworkUnavailable;
        }

        if (FindException<SocketException>(ex) is { } socketEx)
        {
            return socketEx.SocketErrorCode == SocketError.TimedOut
                ? Strings.Update_ErrorTimeout
                : Strings.Update_ErrorNetworkUnavailable;
        }

        if (FindException<JsonException>(ex) is not null || FindException<InvalidDataException>(ex) is not null)
            return isCheckOperation ? Strings.Update_ErrorInvalidManifest : Strings.Update_ErrorInvalidPackage;

        if (FindException<UnauthorizedAccessException>(ex) is not null)
            return Strings.Update_ErrorPermissionDenied;

        if (FindException<IOException>(ex) is not null)
            return Strings.Update_ErrorDiskIO;

        var fallbackFormat = isCheckOperation
            ? Strings.Update_ErrorCheckFailedFormat
            : Strings.Update_ErrorDownloadFailedFormat;
        return string.Format(fallbackFormat, ex.Message);
    }

    private static bool IsTimeoutException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException or OperationCanceledException)
                return true;
            if (current is SocketException { SocketErrorCode: SocketError.TimedOut })
                return true;
        }

        return false;
    }

    private static TException? FindException<TException>(Exception ex) where TException : Exception
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is TException match)
                return match;
        }

        return null;
    }

    internal static bool IsRuntimeAssemblyLoadFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is FileLoadException)
                return true;

            if (current is FileNotFoundException fnf
                && !string.IsNullOrWhiteSpace(fnf.FileName)
                && fnf.FileName.Contains("Version=", StringComparison.OrdinalIgnoreCase)
                && fnf.FileName.Contains("PublicKeyToken=", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<(string VerifiedZipPath, UpdateDownloadProgress FinalProgress)> DownloadAndVerifyArchiveAsync(
        UpdateManifest manifest,
        Uri downloadUri,
        string safeAssetName,
        string expectedSha256,
        long expectedSizeBytes,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var tempDownloadPath = Path.Combine(_updatesRootDir, $"{safeAssetName}.{Guid.NewGuid():N}.download");
        var finalZipPath = Path.Combine(_updatesRootDir, safeAssetName);

        try
        {
            LogMessages.LogUpdateDownloadStarted(_logger, safeAssetName, downloadUri.ToString());
            var initialProgress = new UpdateDownloadProgress(0, Math.Max(0, expectedSizeBytes));
            SetState(new UpdateStateSnapshot(
                UpdateStage.Downloading,
                CurrentVersion,
                LatestManifest: manifest,
                Progress: initialProgress));
            progress?.Report(initialProgress);

            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            if (!request.Headers.UserAgent.Any())
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("FishZeta", CurrentVersion.ToString(3)));

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var finalDownloadUri = response.RequestMessage?.RequestUri?.ToString();
            if (!string.IsNullOrEmpty(finalDownloadUri) && !IsAllowedUpdateUri(finalDownloadUri, out _))
                throw new InvalidDataException($"Redirected to disallowed download URI: {finalDownloadUri}");

            var totalBytes = response.Content.Headers.ContentLength ?? expectedSizeBytes;
            long received = 0;
            using var incrementalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempDownloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var lastReportTick = Environment.TickCount64;

                while (true)
                {
                    var bytesRead = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                    if (bytesRead <= 0)
                        break;

                    incrementalHash.AppendData(buffer, 0, bytesRead);
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                    received += bytesRead;

                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastReportTick >= 150 || (totalBytes > 0 && received >= totalBytes))
                    {
                        lastReportTick = nowTick;
                        var dlProgress = new UpdateDownloadProgress(received, totalBytes);
                        SetState(new UpdateStateSnapshot(
                            UpdateStage.Downloading,
                            CurrentVersion,
                            LatestManifest: manifest,
                            Progress: dlProgress));
                        progress?.Report(dlProgress);
                    }
                }
            }

            var finalProgress = new UpdateDownloadProgress(received, totalBytes > 0 ? totalBytes : received);
            progress?.Report(finalProgress);

            SetState(new UpdateStateSnapshot(
                UpdateStage.Verifying,
                CurrentVersion,
                LatestManifest: manifest,
                Progress: finalProgress));

            var actualSha256 = Convert.ToHexStringLower(incrementalHash.GetHashAndReset());
            if (!string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                LogMessages.LogUpdateHashMismatch(_logger, safeAssetName, expectedSha256.Trim(), actualSha256);
                TryDeleteFile(tempDownloadPath);
                throw new HashMismatchException(Strings.Update_ErrorHashMismatch);
            }

            File.Move(tempDownloadPath, finalZipPath, overwrite: true);
            return (finalZipPath, finalProgress);
        }
        catch
        {
            TryDeleteFile(tempDownloadPath);
            throw;
        }
    }

    internal static void AssembleDeltaRunnerDirectory(
        string appBaseDir,
        string patchStagingDir,
        IReadOnlyList<string> deletedFiles,
        string runnerDir)
    {
        if (!Directory.Exists(appBaseDir))
            throw new DirectoryNotFoundException($"Application base directory not found: {appBaseDir}");

        Directory.CreateDirectory(runnerDir);
        var fullRunnerRootWithSep = Path.GetFullPath(runnerDir);
        if (!fullRunnerRootWithSep.EndsWith(Path.DirectorySeparatorChar))
            fullRunnerRootWithSep += Path.DirectorySeparatorChar;

        foreach (var file in Directory.GetFiles(appBaseDir, "*", SearchOption.AllDirectories))
        {
            var relPath = Path.GetRelativePath(appBaseDir, file);
            var destFile = Path.Combine(runnerDir, relPath);
            var destDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var deleted in deletedFiles)
        {
            if (string.IsNullOrWhiteSpace(deleted))
                continue;

            if (!UpdateApplierService.TryResolveSafeChildPath(fullRunnerRootWithSep, deleted.Trim(), out var runnerTarget))
                throw new InvalidDataException($"Unsafe delete path in delta patch: {deleted}");

            if (File.Exists(runnerTarget))
                File.Delete(runnerTarget);
        }

        foreach (var patchFile in Directory.GetFiles(patchStagingDir, "*", SearchOption.AllDirectories))
        {
            var relPath = Path.GetRelativePath(patchStagingDir, patchFile);
            var destFile = Path.Combine(runnerDir, relPath);
            var destDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            File.Copy(patchFile, destFile, overwrite: true);
        }
    }

    internal static void ValidateStagedRuntimeConsistency(string directoryPath)
    {
        var runtimeConfigPath = Path.Combine(directoryPath, "FishZeta.runtimeconfig.json");
        if (!File.Exists(runtimeConfigPath))
            return;

        var hasIncludedFrameworks = false;
        var hasSharedFramework = false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));
            if (doc.RootElement.TryGetProperty("runtimeOptions", out var runtimeOptions))
            {
                if (runtimeOptions.TryGetProperty("includedFrameworks", out var included)
                    && included.ValueKind == JsonValueKind.Array
                    && included.GetArrayLength() > 0)
                {
                    hasIncludedFrameworks = true;
                }

                if ((runtimeOptions.TryGetProperty("framework", out var fw) && fw.ValueKind == JsonValueKind.Object)
                    || (runtimeOptions.TryGetProperty("frameworks", out var fws) && fws.ValueKind == JsonValueKind.Array && fws.GetArrayLength() > 0))
                {
                    hasSharedFramework = true;
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid FishZeta.runtimeconfig.json: {ex.Message}", ex);
        }

        var hasHostFxr = File.Exists(Path.Combine(directoryPath, "hostfxr.dll"));
        var hasCoreClr = File.Exists(Path.Combine(directoryPath, "coreclr.dll"));

        if (hasIncludedFrameworks)
        {
            if (!hasCoreClr)
                throw new InvalidDataException("Staged self-contained runtimeconfig.json is missing coreclr.dll.");

            var depsPath = Path.Combine(directoryPath, "FishZeta.deps.json");
            if (File.Exists(depsPath))
            {
                var depsText = File.ReadAllText(depsPath);
                if (!depsText.Contains("coreclr.dll", StringComparison.OrdinalIgnoreCase)
                    && !depsText.Contains("Microsoft.NETCore.App.Runtime", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Staged self-contained runtimeconfig.json is incompatible with framework-dependent FishZeta.deps.json.");
                }
            }
        }
        else if (hasSharedFramework && (hasHostFxr || hasCoreClr))
        {
            throw new InvalidDataException("Staged framework-dependent runtimeconfig.json cannot run alongside leftover self-contained hostfxr.dll or coreclr.dll.");
        }
    }

    public bool TryLaunchUpdateApplier(
        PreparedUpdate prepared,
        Action requestShutdown,
        out string? errorMessage)
    {
        errorMessage = null;

        if (!File.Exists(prepared.UpdaterExecutablePath) || !Directory.Exists(prepared.StagingDirectory))
        {
            errorMessage = Strings.Update_ErrorStagedFilesMissing;
            SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, LatestManifest: prepared.Manifest, ErrorMessage: errorMessage));
            return false;
        }

        var targetDir = TrimNonRootTrailingSlash(_appBaseDir);
        var sourceDir = TrimNonRootTrailingSlash(prepared.StagingDirectory);
        var workingDir = Path.GetDirectoryName(prepared.UpdaterExecutablePath) ?? sourceDir;
        var needsElevation = !CanWriteToDirectory(targetDir);

        var args = $"{UpdateApplierService.ApplyUpdateArg} --pid {Environment.ProcessId} --source \"{sourceDir}\" --target \"{targetDir}\"";
        if (prepared.IsDeltaPatch)
            args += $" {UpdateApplierService.DeltaArg}";
        if (!string.IsNullOrWhiteSpace(prepared.DeleteListPath))
            args += $" {UpdateApplierService.DeleteListArg} \"{prepared.DeleteListPath}\"";

        var startInfo = new ProcessStartInfo
        {
            FileName = prepared.UpdaterExecutablePath,
            Arguments = args,
            WorkingDirectory = workingDir,
            UseShellExecute = needsElevation,
            CreateNoWindow = !needsElevation
        };

        if (needsElevation)
            startInfo.Verb = "runas";

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                errorMessage = Strings.Update_ErrorLaunchUpdaterFailed;
                return false;
            }

            LogMessages.LogUpdateApplierLaunched(_logger, prepared.UpdaterExecutablePath, needsElevation);

            // A healthy applier blocks on WaitForProcessExit(parentPid) until we exit.
            // Exiting immediately while we are still alive means hostfxr/runtime/startup failed.
            if (process.WaitForExit(300))
            {
                var exitCode = process.ExitCode;
                LogMessages.LogUpdateApplierPrematureExit(_logger, prepared.UpdaterExecutablePath, exitCode);
                errorMessage = $"{Strings.Update_ErrorLaunchUpdaterFailed} (0x{exitCode:X8})";
                SetState(new UpdateStateSnapshot(UpdateStage.Error, CurrentVersion, LatestManifest: prepared.Manifest, ErrorMessage: errorMessage));
                return false;
            }

            SetState(CurrentState with { Stage = UpdateStage.Applying, ErrorMessage = null });
            requestShutdown();
            return true;
        }
        catch (Win32Exception) when (needsElevation)
        {
            // User canceled UAC prompt; keep application running cleanly.
            errorMessage = Strings.Update_ErrorElevationCanceled;
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = FormatUpdateErrorMessage(ex, isCheckOperation: false);
            return false;
        }
    }

    public void CleanupOldUpdateArtifacts()
    {
        if (_disposed || !Directory.Exists(_updatesRootDir))
            return;

        if (!_operationGate.Wait(0))
            return;

        try
        {
            foreach (var dir in Directory.GetDirectories(_updatesRootDir))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith("staging-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("backup-", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(dir);
                }
            }

            foreach (var file in Directory.GetFiles(_updatesRootDir))
            {
                var fileName = Path.GetFileName(file);
                if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".download", StringComparison.OrdinalIgnoreCase)
                    || (fileName.StartsWith("delete-", StringComparison.OrdinalIgnoreCase)
                        && fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch
        {
            // Best-effort cleanup
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private const int MaxZipEntries = 4096;
    private const long MaxZipUncompressedBytes = 512L * 1024 * 1024;

    internal static void ExtractZipSafely(string zipPath, string destinationDirectory, long maxTotalBytes = MaxZipUncompressedBytes)
    {
        Directory.CreateDirectory(destinationDirectory);
        var fullDestRoot = Path.GetFullPath(destinationDirectory);
        if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar))
            fullDestRoot += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxZipEntries)
            throw new InvalidDataException($"Archive exceeds maximum entry count ({MaxZipEntries}).");

        long totalUncompressed = 0;
        var buffer = new byte[81920];
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            var destinationPath = Path.GetFullPath(Path.Combine(fullDestRoot, entry.FullName));
            if (!destinationPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsafe archive entry path detected: {entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            // Reject obviously oversized declared length early, and enforce actual streamed bytes below (Zip-Bomb protection)
            if (entry.Length > maxTotalBytes || totalUncompressed + entry.Length > maxTotalBytes)
                throw new InvalidDataException($"Archive uncompressed size exceeds limit ({maxTotalBytes} bytes).");

            var entryDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(entryDir))
                Directory.CreateDirectory(entryDir);

            using var entryStream = entry.Open();
            using var destStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            int bytesRead;
            while ((bytesRead = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalUncompressed += bytesRead;
                if (totalUncompressed > maxTotalBytes)
                    throw new InvalidDataException($"Archive uncompressed size exceeds limit ({maxTotalBytes} bytes).");
                destStream.Write(buffer, 0, bytesRead);
            }
        }
    }

    internal static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    internal static bool CanWriteToDirectory(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var probeFile = Path.Combine(directoryPath, $".fishzeta-write-probe-{Guid.NewGuid():N}.tmp");
            using (File.Create(probeFile))
            {
            }
            File.Delete(probeFile);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ValidateManifest(UpdateManifest? manifest, out string? error)
    {
        if (manifest is null)
        {
            error = Strings.Update_ErrorInvalidManifest;
            return false;
        }

        if (!TryParseVersion(manifest.Version, out _))
        {
            error = Strings.Update_ErrorInvalidManifest;
            return false;
        }

        if (!IsAllowedUpdateUri(manifest.DownloadUrl, out _))
        {
            error = Strings.Update_ErrorInvalidDownloadUrl;
            return false;
        }

        if (!IsValidSha256Hex(manifest.Sha256))
        {
            error = Strings.Update_ErrorInvalidManifest;
            return false;
        }

        error = null;
        return true;
    }

    private static HttpClient CreateDefaultHttpClient(Version currentVersion)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler, disposeHandler: true);
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FishZeta", currentVersion.ToString(3)));
        return client;
    }

    private static string TrimNonRootTrailingSlash(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
            return "update.zip";
        return cleaned;
    }

    private void SetState(UpdateStateSnapshot snapshot)
    {
        lock (_stateLock)
            _currentState = snapshot;

        StateChanged?.Invoke(snapshot);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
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
        try { _operationGate.Dispose(); } catch { }
    }
}
