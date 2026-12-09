using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FishZeta.Bootstrapper.Models;

namespace FishZeta.Bootstrapper.Services
{
    public sealed class DotNetRuntimeInstallerService
    {
        public const string OfficialMetadataUrl =
            "https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json";

        public const string OfficialFallbackDownloadUrl =
            "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe";

        private readonly HttpClient _httpClient;
        private readonly ReleaseDownloadService _downloadService;

        public DotNetRuntimeInstallerService(HttpClient httpClient, ReleaseDownloadService downloadService)
        {
            _httpClient = httpClient;
            _downloadService = downloadService;
        }

        [DataContract]
        private sealed class ReleasesIndexDocument
        {
            [DataMember(Name = "releases")]
            public List<ReleaseEntry>? Releases { get; set; }
        }

        [DataContract]
        private sealed class ReleaseEntry
        {
            [DataMember(Name = "windowsdesktop")]
            public WindowsDesktopSection? WindowsDesktop { get; set; }
        }

        [DataContract]
        private sealed class WindowsDesktopSection
        {
            [DataMember(Name = "version")]
            public string? Version { get; set; }

            [DataMember(Name = "files")]
            public List<ReleaseFileItem>? Files { get; set; }
        }

        [DataContract]
        private sealed class ReleaseFileItem
        {
            [DataMember(Name = "name")]
            public string? Name { get; set; }

            [DataMember(Name = "rid")]
            public string? Rid { get; set; }

            [DataMember(Name = "url")]
            public string? Url { get; set; }

            [DataMember(Name = "hash")]
            public string? Hash { get; set; }
        }

        public async Task<DotNetRuntimeReleaseInfo> ResolveLatestInstallerAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                    using (var response = await _httpClient
                        .GetAsync(OfficialMetadataUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                        .ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            var parsed = ParseReleaseMetadata(stream);
                            if (parsed != null)
                                return parsed;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to permanent official Microsoft aka.ms redirect.
            }

            return new DotNetRuntimeReleaseInfo("10.0", OfficialFallbackDownloadUrl, expectedSha512: null);
        }

        internal static DotNetRuntimeReleaseInfo? ParseReleaseMetadata(Stream jsonStream)
        {
            var serializer = new DataContractJsonSerializer(typeof(ReleasesIndexDocument));
            var doc = serializer.ReadObject(jsonStream) as ReleasesIndexDocument;
            if (doc?.Releases == null || doc.Releases.Count == 0)
                return null;

            foreach (var release in doc.Releases)
            {
                var desktop = release?.WindowsDesktop;
                if (desktop?.Files == null)
                    continue;

                foreach (var file in desktop.Files)
                {
                    if (file == null)
                        continue;

                    if (!string.Equals(file.Rid, "win-x64", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (string.IsNullOrWhiteSpace(file.Name) ||
                        !file.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!ReleaseDownloadService.IsAllowedUri(file.Url, out _))
                        continue;

                    var sha512 = ReleaseDownloadService.IsValidHexHash(file.Hash, 128)
                        ? file.Hash!.Trim()
                        : null;

                    return new DotNetRuntimeReleaseInfo(
                        string.IsNullOrWhiteSpace(desktop.Version) ? "10.0" : desktop.Version!.Trim(),
                        file.Url!.Trim(),
                        sha512);
                }
            }

            return null;
        }

        public async Task<(bool RebootRecommended, string InstalledVersion)> DownloadAndInstallAsync(
            string workDirectory,
            Action<string, string, double?, bool> reportStatus,
            CancellationToken cancellationToken = default)
        {
            reportStatus(BootstrapStrings.StatusDotNetFetchingMeta, string.Empty, 12, true);
            var releaseInfo = await ResolveLatestInstallerAsync(cancellationToken).ConfigureAwait(false);

            var installerPath = Path.Combine(workDirectory, $"windowsdesktop-runtime-{releaseInfo.Version}-win-x64.exe");

            try
            {
                var progress = new Progress<TransferProgress>(p =>
                {
                    var speed = BootstrapStrings.FormatSpeed(p.BytesPerSecond);
                    var detail = p.TotalBytes > 0
                        ? $"{BootstrapStrings.FormatBytes(p.BytesReceived)} / {BootstrapStrings.FormatBytes(p.TotalBytes)}" +
                          (string.IsNullOrEmpty(speed) ? string.Empty : $" · {speed}")
                        : BootstrapStrings.FormatBytes(p.BytesReceived);
                    var overall = 12.0 + (p.Percentage * 0.28); // 12% -> 40%
                    reportStatus(
                        string.Format(BootstrapStrings.StatusDotNetDownloadingFmt, releaseInfo.Version),
                        detail,
                        overall,
                        p.TotalBytes <= 0);
                });

                var useHash = !string.IsNullOrWhiteSpace(releaseInfo.ExpectedSha512);
                await _downloadService.DownloadAndVerifyFileAsync(
                    releaseInfo.DownloadUrl,
                    installerPath,
                    useHash ? (HashAlgorithmName?)HashAlgorithmName.SHA512 : null,
                    releaseInfo.ExpectedSha512,
                    expectedSizeBytes: 0,
                    progress: progress,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                reportStatus(BootstrapStrings.StatusDotNetInstalling, releaseInfo.Version, 42, true);
                var exitCode = await RunSilentInstallerAsync(installerPath, cancellationToken).ConfigureAwait(false);

                // Standard Windows Installer / Burn exit codes:
                // 0 = success, 3010 = success (reboot required), 1641 = success (reboot initiated), 1602 = user canceled
                if (exitCode == 1602)
                    throw new OperationCanceledException(BootstrapStrings.ErrorElevationCanceled);

                if (exitCode != 0 && exitCode != 3010 && exitCode != 1641)
                    throw new InvalidOperationException(string.Format(BootstrapStrings.ErrorDotNetInstallFailedFmt, exitCode));

                var detected = EnvironmentCheckService.DetectDotNet10DesktopRuntime();
                if (string.IsNullOrWhiteSpace(detected))
                    throw new InvalidOperationException(BootstrapStrings.ErrorDotNetVerifyFailed);

                return (exitCode == 3010 || exitCode == 1641, detected!);
            }
            finally
            {
                try
                {
                    if (File.Exists(installerPath))
                        File.Delete(installerPath);
                }
                catch
                {
                    // Best-effort cleanup
                }
            }
        }

        private static async Task<int> RunSilentInstallerAsync(string installerPath, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/install /quiet /norestart",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            Process? process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED (UAC declined)
            {
                throw new OperationCanceledException(BootstrapStrings.ErrorElevationCanceled, ex);
            }

            if (process == null)
                throw new InvalidOperationException("Failed to start .NET 10 Desktop Runtime installer.");

            using (process)
            {
                var tcs = new TaskCompletionSource<int>();
                process.EnableRaisingEvents = true;
                process.Exited += (_, __) => tcs.TrySetResult(process.ExitCode);
                if (process.HasExited)
                    return process.ExitCode;

                using (cancellationToken.Register(() => tcs.TrySetCanceled()))
                {
                    return await tcs.Task.ConfigureAwait(false);
                }
            }
        }
    }
}
