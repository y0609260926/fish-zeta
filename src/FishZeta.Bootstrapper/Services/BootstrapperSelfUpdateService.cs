using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FishZeta.Bootstrapper.Models;

namespace FishZeta.Bootstrapper.Services
{
    public sealed class BootstrapperSelfUpdateService
    {
        public const string TempDirectoryPrefix = "FishZetaSelfUpdate_";
        private const string LauncherFileName = "FishZetaLauncher.exe";
        private const long MaxBootstrapperBytes = 50L * 1024L * 1024L;
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(45);

        private readonly ReleaseDownloadService _downloadService;
        private readonly BootstrapperVersionInfo _currentVersion;
        private readonly string? _currentExecutablePathOverride;

        public BootstrapperSelfUpdateService(
            ReleaseDownloadService downloadService,
            BootstrapperVersionInfo? currentVersion = null,
            string? currentExecutablePath = null)
        {
            _downloadService = downloadService ?? throw new ArgumentNullException(nameof(downloadService));
            _currentVersion = currentVersion ?? BootstrapperVersionInfo.FromAssembly();
            _currentExecutablePathOverride = currentExecutablePath;
        }

        public BootstrapperVersionInfo CurrentVersion => _currentVersion;

        public static bool IsValidManifest(BootstrapperManifest? manifest)
        {
            if (manifest == null)
                return false;

            if (!ReleaseDownloadService.IsAllowedUri(manifest.DownloadUrl, out _))
                return false;

            if (!ReleaseDownloadService.IsValidHexHash(manifest.Sha256, 64))
                return false;

            if (manifest.SizeBytes < 0 || manifest.SizeBytes > MaxBootstrapperBytes)
                return false;

            var hasValidBuild = BootstrapperBuildVersion.TryParse(manifest.BuildVersion, out _);
            var hasValidVersion = BootstrapperVersionInfo.TryParseVersion(manifest.Version, out _);
            return hasValidBuild || hasValidVersion;
        }

        public bool IsUpdateAvailable(BootstrapperManifest? remote)
        {
            var exePath = _currentExecutablePathOverride ?? InstallationService.GetCurrentExecutablePath();
            return IsUpdateAvailable(remote, _currentVersion, exePath);
        }

        public static bool IsUpdateAvailable(
            BootstrapperManifest? remote,
            BootstrapperVersionInfo current,
            string? currentExecutablePath = null)
        {
            if (!IsValidManifest(remote) || remote == null)
                return false;

            if (!IsNewerVersion(remote, current))
                return false;

            // Avoid redundant updates when the currently running binary already matches the remote SHA-256.
            if (!string.IsNullOrWhiteSpace(currentExecutablePath) && File.Exists(currentExecutablePath))
            {
                var currentHash = TryComputeFileSha256Hex(currentExecutablePath!);
                if (!string.IsNullOrWhiteSpace(currentHash) &&
                    string.Equals(currentHash, remote.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsNewerVersion(BootstrapperManifest remote, BootstrapperVersionInfo current)
        {
            if (BootstrapperBuildVersion.TryParse(remote.BuildVersion, out var remoteBuild))
            {
                if (current.TryGetParsedBuild(out var localBuild))
                    return remoteBuild > localBuild;

                return BootstrapperVersionInfo.TryParseVersion(remote.Version, out var remoteVerForBuild)
                    && remoteVerForBuild >= current.DisplayVersion;
            }

            return BootstrapperVersionInfo.TryParseVersion(remote.Version, out var remoteVer)
                && remoteVer > current.DisplayVersion;
        }

        public async Task<string> DownloadAndVerifyAsync(
            BootstrapperManifest manifest,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!IsValidManifest(manifest))
                throw new InvalidDataException("Invalid bootstrapper update manifest.");

            var stagingDir = Path.Combine(Path.GetTempPath(), TempDirectoryPrefix + Guid.NewGuid().ToString("N"));
            var destExePath = Path.Combine(stagingDir, LauncherFileName);

            try
            {
                Directory.CreateDirectory(stagingDir);

                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeoutCts.CancelAfter(DownloadTimeout);

                    await _downloadService.DownloadAndVerifyFileAsync(
                        manifest.DownloadUrl,
                        destExePath,
                        HashAlgorithmName.SHA256,
                        manifest.Sha256,
                        manifest.SizeBytes,
                        progress,
                        timeoutCts.Token).ConfigureAwait(false);
                }

                if (!IsValidPeExecutable(destExePath))
                    throw new InvalidDataException("Downloaded launcher is not a valid Windows PE executable.");

                return destExePath;
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        public static SelfUpdateHandoffMode DetermineHandoffMode(string? currentExePath)
        {
            if (string.IsNullOrWhiteSpace(currentExePath))
                return SelfUpdateHandoffMode.RunFromTemp;

            var dir = Path.GetDirectoryName(currentExePath);
            if (!string.IsNullOrWhiteSpace(dir) &&
                (InstallationService.IsElevated() || InstallationService.CanWriteToDirectory(dir!)))
            {
                return SelfUpdateHandoffMode.InPlaceReplace;
            }

            return SelfUpdateHandoffMode.RunFromTemp;
        }

        internal static CommandLineOptions BuildHandoffOptions(
            CommandLineOptions originalOptions,
            SelfUpdateHandoffMode mode,
            string? currentExePath,
            int currentPid)
        {
            var next = originalOptions.Clone();
            next.IsSelfUpdateApply = false;
            next.IsSelfUpdateWorker = false;
            next.SelfUpdateTargetPath = null;
            next.SkipSelfUpdate = false;
            next.WaitPid = currentPid;

            if (mode == SelfUpdateHandoffMode.InPlaceReplace && !string.IsNullOrWhiteSpace(currentExePath))
            {
                next.IsSelfUpdateApply = true;
                next.SelfUpdateTargetPath = currentExePath;
            }
            else
            {
                next.IsSelfUpdateWorker = true;
                next.SkipSelfUpdate = true;
            }

            return next;
        }

        internal static CommandLineOptions BuildPostApplyRelaunchOptions(CommandLineOptions applyOptions, int workerPid)
        {
            var next = applyOptions.Clone();
            next.IsSelfUpdateApply = false;
            next.IsSelfUpdateWorker = false;
            next.SelfUpdateTargetPath = null;
            next.SkipSelfUpdate = true;
            next.WaitPid = workerPid;
            return next;
        }

        public static bool TryLaunchHandoff(
            string downloadedExePath,
            CommandLineOptions originalOptions,
            out SelfUpdateHandoffMode mode)
        {
            var currentExe = InstallationService.GetCurrentExecutablePath();
            mode = DetermineHandoffMode(currentExe);

            if (string.IsNullOrWhiteSpace(downloadedExePath) || !File.Exists(downloadedExePath))
                return false;

            var handoffOptions = BuildHandoffOptions(
                originalOptions,
                mode,
                currentExe,
                Process.GetCurrentProcess().Id);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = downloadedExePath,
                    Arguments = handoffOptions.ToArgumentString(),
                    WorkingDirectory = Path.GetDirectoryName(downloadedExePath) ?? Environment.CurrentDirectory,
                    UseShellExecute = false
                };

                using (var proc = Process.Start(psi))
                {
                    return proc != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool TryApplyInPlaceUpdateAndRelaunch(CommandLineOptions applyOptions)
        {
            var currentExe = InstallationService.GetCurrentExecutablePath();
            if (!IsRunningFromSelfUpdateTempDir(currentExe))
                return false;

            var targetExe = applyOptions.SelfUpdateTargetPath;
            if (string.IsNullOrWhiteSpace(targetExe))
                return false;

            if (!TryReplaceExecutableWithRetry(currentExe, targetExe!))
                return false;

            var relaunchOptions = BuildPostApplyRelaunchOptions(applyOptions, Process.GetCurrentProcess().Id);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = targetExe!,
                    Arguments = relaunchOptions.ToArgumentString(),
                    WorkingDirectory = Path.GetDirectoryName(targetExe!) ?? Environment.CurrentDirectory,
                    UseShellExecute = false
                };

                using (var proc = Process.Start(psi))
                {
                    return proc != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool IsRunningFromSelfUpdateTempDir(string? executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
                return false;

            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(executablePath!));
                if (string.IsNullOrWhiteSpace(dir))
                    return false;

                var tempRoot = Path.GetFullPath(Path.GetTempPath());
                var dirName = Path.GetFileName(dir!.TrimEnd('\\'));
                return InstallationService.IsPathInsideDirectory(dir!, tempRoot)
                    && dirName.StartsWith(TempDirectoryPrefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsSafeReplacementTarget(string? sourceExePath, string? targetExePath)
        {
            if (string.IsNullOrWhiteSpace(sourceExePath) || string.IsNullOrWhiteSpace(targetExePath))
                return false;

            try
            {
                if (!Path.IsPathRooted(targetExePath!))
                    return false;

                if (!targetExePath!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return false;

                var fullSource = Path.GetFullPath(sourceExePath!);
                var fullTarget = Path.GetFullPath(targetExePath!);
                if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase))
                    return false;

                return File.Exists(fullSource) && File.Exists(fullTarget);
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryReplaceExecutableWithRetry(
            string sourceExePath,
            string targetExePath,
            int maxAttempts = 20,
            int retryDelayMs = 250)
        {
            if (!IsSafeReplacementTarget(sourceExePath, targetExePath))
                return false;

            var targetDir = Path.GetDirectoryName(targetExePath);
            if (string.IsNullOrWhiteSpace(targetDir))
                return false;

            var stagedTargetPath = Path.Combine(
                targetDir!,
                Path.GetFileName(targetExePath) + ".updating." + Guid.NewGuid().ToString("N"));

            try
            {
                File.Copy(sourceExePath, stagedTargetPath, overwrite: true);

                var attempts = Math.Max(1, maxAttempts);
                for (var attempt = 1; attempt <= attempts; attempt++)
                {
                    try
                    {
                        if (File.Exists(stagedTargetPath))
                        {
                            File.Replace(stagedTargetPath, targetExePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                        }
                        else
                        {
                            File.Copy(sourceExePath, targetExePath, overwrite: true);
                        }
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        if (ex is UnauthorizedAccessException)
                            TryClearReadOnly(targetExePath);
                        if (attempt < attempts)
                            Thread.Sleep(Math.Max(20, retryDelayMs));
                    }
                    catch (PlatformNotSupportedException)
                    {
                        // Fallback if ReplaceFile is unsupported on the target filesystem.
                        File.Copy(sourceExePath, targetExePath, overwrite: true);
                        return true;
                    }
                }

                // Final direct copy fallback if File.Replace could not complete on non-NTFS shares.
                try
                {
                    TryClearReadOnly(targetExePath);
                    File.Copy(sourceExePath, targetExePath, overwrite: true);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                TryDeleteFile(stagedTargetPath);
            }
        }

        internal static bool IsValidPeExecutable(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                    return false;

                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < 64)
                        return false;

                    var b0 = fs.ReadByte();
                    var b1 = fs.ReadByte();
                    return b0 == 0x4D && b1 == 0x5A; // "MZ"
                }
            }
            catch
            {
                return false;
            }
        }

        internal static string? TryComputeFileSha256Hex(string filePath)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sha = SHA256.Create())
                {
                    return ReleaseDownloadService.BytesToHexLower(sha.ComputeHash(fs));
                }
            }
            catch
            {
                return null;
            }
        }

        public static void TryCleanupTempDirForExe(string? exePath)
        {
            if (!IsRunningFromSelfUpdateTempDir(exePath))
                return;

            var dir = Path.GetDirectoryName(exePath!);
            if (!string.IsNullOrWhiteSpace(dir))
                TryDeleteDirectory(dir!);
        }

        private static void TryClearReadOnly(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return;
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
                // Ignore attribute clear failures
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
                // Best-effort cleanup
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }
}
