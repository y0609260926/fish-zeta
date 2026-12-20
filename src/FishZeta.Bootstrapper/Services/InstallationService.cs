using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FishZeta.Bootstrapper.Interop;
using FishZeta.Bootstrapper.Models;
using Microsoft.Win32;

namespace FishZeta.Bootstrapper.Services
{
    public sealed class InstallationService
    {
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupApprovedKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string StartupValueName = "FishZeta";
        private const string LauncherFileName = "FishZetaLauncher.exe";
        private const string MainAppFileName = "FishZeta.exe";

        private readonly ReleaseDownloadService _downloadService;
        private readonly DotNetRuntimeInstallerService _dotNetInstaller;
        private static readonly object PacingRngLock = new object();
        private static readonly Random PacingRng = new Random();

        public InstallationService(
            ReleaseDownloadService downloadService,
            DotNetRuntimeInstallerService dotNetInstaller)
        {
            _downloadService = downloadService;
            _dotNetInstaller = dotNetInstaller;
        }

        public static bool IsElevated()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool CanWriteToDirectory(string directoryPath)
        {
            try
            {
                var full = Path.GetFullPath(directoryPath);
                if (Directory.Exists(full))
                {
                    var probe = Path.Combine(full, $".fz-write-probe-{Guid.NewGuid():N}");
                    using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
                    return true;
                }

                // Walk up until we find an existing ancestor directory.
                var cursor = full;
                while (!string.IsNullOrEmpty(cursor) && !Directory.Exists(cursor))
                    cursor = Path.GetDirectoryName(cursor);

                if (string.IsNullOrEmpty(cursor))
                    return false;

                var ancestorProbe = Path.Combine(cursor!, $".fz-write-probe-{Guid.NewGuid():N}");
                using (File.Create(ancestorProbe, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryRelaunchElevated(CommandLineOptions options)
        {
            var exePath = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return false;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = options.ToArgumentString(),
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
                };
                using (var proc = Process.Start(psi))
                {
                    return proc != null;
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return false;
            }
        }

        public static bool TryLaunchSelfDeletingUninstallWorker(CommandLineOptions options)
        {
            var currentExe = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
                return false;

            var installDir = options.InstallDirectory;
            if (string.IsNullOrWhiteSpace(installDir))
                return false;

            // Only detach if we are currently running from inside the install directory.
            if (!IsPathInsideDirectory(currentExe, installDir!))
                return false;

            var workerDir = Path.Combine(Path.GetTempPath(), "FishZetaUninstall_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workerDir);
            var workerExe = Path.Combine(workerDir, LauncherFileName);
            File.Copy(currentExe, workerExe, overwrite: true);

            var workerOptions = new CommandLineOptions
            {
                IsUninstall = true,
                IsUninstallWorker = true,
                Quiet = options.Quiet,
                KeepUserData = options.KeepUserData,
                InstallDirectory = installDir,
                WaitPid = Process.GetCurrentProcess().Id
            };

            var needsElevation = !CanWriteToDirectory(installDir!) && !IsElevated();
            var psi = new ProcessStartInfo
            {
                FileName = workerExe,
                Arguments = workerOptions.ToArgumentString(),
                WorkingDirectory = workerDir,
                UseShellExecute = needsElevation
            };
            if (needsElevation)
                psi.Verb = "runas";

            try
            {
                using (var proc = Process.Start(psi))
                {
                    return proc != null;
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return false;
            }
        }

        public async Task<OperationOutcome> InstallAsync(
            InstallOptions options,
            ReleaseManifest manifest,
            IProgress<InstallProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(options.InstallDirectory))
                return new OperationOutcome(false, errorMessage: BootstrapStrings.ErrorInvalidInstallPath);

            string targetDir;
            try
            {
                targetDir = Path.GetFullPath(options.InstallDirectory.Trim()).TrimEnd('\\');
                if (targetDir.Length <= 2) // Prevent installing directly into drive root like C:
                    return new OperationOutcome(false, errorMessage: BootstrapStrings.ErrorInvalidInstallPath);
            }
            catch
            {
                return new OperationOutcome(false, errorMessage: BootstrapStrings.ErrorInvalidInstallPath);
            }

            // If target folder requires admin rights and we are not elevated, request elevation restart.
            if (!CanWriteToDirectory(targetDir) && !IsElevated())
                return new OperationOutcome(false, requiresElevationRestart: true);

            var workDir = Path.Combine(Path.GetTempPath(), "FishZetaSetup_" + Guid.NewGuid().ToString("N"));
            var rebootRecommended = false;
            var paceSteps = progress != null;

            try
            {
                Directory.CreateDirectory(workDir);

                // Step 1: Close running instances
                if (options.SandboxMode)
                {
                    await PaceRandomAsync(paceSteps, 220, 460, cancellationToken).ConfigureAwait(false);
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.StopRunningInstances,
                        StepVisualState.Skipped,
                        10,
                        false,
                        BootstrapStrings.SandboxSkippedProcessStatus));
                }
                else
                {
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.StopRunningInstances,
                        StepVisualState.Active,
                        5,
                        true,
                        BootstrapStrings.StatusStoppingInstances));

                    var stopTask = StopRunningFishZetaInstancesAsync(cancellationToken);
                    var paceTask = PaceRandomAsync(paceSteps, 260, 560, cancellationToken);
                    await Task.WhenAll(stopTask, paceTask).ConfigureAwait(false);

                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.StopRunningInstances,
                        StepVisualState.Completed,
                        10,
                        false,
                        BootstrapStrings.StatusStoppingInstances));
                }

                // Step 2: Ensure .NET 10 Desktop Runtime (x64)
                var hasRuntime = !string.IsNullOrWhiteSpace(EnvironmentCheckService.DetectDotNet10DesktopRuntime());
                if (!manifest.RequiresDotNetDesktopRuntime || hasRuntime)
                {
                    await PaceRandomAsync(paceSteps, 220, 440, cancellationToken).ConfigureAwait(false);
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Skipped,
                        45,
                        false,
                        BootstrapStrings.StatusDotNetAlreadyReady));
                }
                else if (options.SandboxMode)
                {
                    await PaceRandomAsync(paceSteps, 220, 440, cancellationToken).ConfigureAwait(false);
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Skipped,
                        45,
                        false,
                        BootstrapStrings.SandboxSkippedRuntimeStatus));
                }
                else
                {
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Active,
                        12,
                        true,
                        BootstrapStrings.StatusDotNetFetchingMeta));

                    var (needsReboot, _) = await _dotNetInstaller.DownloadAndInstallAsync(
                        workDir,
                        (status, detail, pct, indet) => progress?.Report(new InstallProgressUpdate(
                            BootstrapStepId.InstallDotNetRuntime,
                            StepVisualState.Active,
                            pct ?? 25,
                            indet,
                            status,
                            detail)),
                        cancellationToken).ConfigureAwait(false);

                    rebootRecommended = needsReboot;

                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Completed,
                        45,
                        false,
                        BootstrapStrings.StepInstallDotNet));
                }

                // Step 3: Download & verify FishZeta package
                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.DownloadPackage,
                    StepVisualState.Active,
                    46,
                    false,
                    string.Format(BootstrapStrings.StatusPackageDownloadingFmt, manifest.DisplayVersion)));

                var zipPath = Path.Combine(workDir, "FishZeta-package.zip");
                var dlProgress = new Progress<TransferProgress>(p =>
                {
                    var speed = BootstrapStrings.FormatSpeed(p.BytesPerSecond);
                    var detail = p.TotalBytes > 0
                        ? $"{BootstrapStrings.FormatBytes(p.BytesReceived)} / {BootstrapStrings.FormatBytes(p.TotalBytes)}" +
                          (string.IsNullOrEmpty(speed) ? string.Empty : $" · {speed}")
                        : BootstrapStrings.FormatBytes(p.BytesReceived);

                    var pct = 46.0 + (p.Percentage * 0.34); // 46% -> 80%
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.DownloadPackage,
                        StepVisualState.Active,
                        pct,
                        p.TotalBytes <= 0,
                        string.Format(BootstrapStrings.StatusPackageDownloadingFmt, manifest.DisplayVersion),
                        detail));
                });

                await _downloadService.DownloadAndVerifyFileAsync(
                    manifest.DownloadUrl,
                    zipPath,
                    HashAlgorithmName.SHA256,
                    manifest.Sha256,
                    manifest.SizeBytes,
                    dlProgress,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.DownloadPackage,
                    StepVisualState.Completed,
                    82,
                    false,
                    BootstrapStrings.StatusPackageVerifying));

                await PaceRandomAsync(paceSteps, 200, 420, cancellationToken).ConfigureAwait(false);

                // Step 4: Extract & deploy
                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.ExtractAndDeploy,
                    StepVisualState.Active,
                    84,
                    true,
                    BootstrapStrings.StatusExtracting));

                var stagingDir = Path.Combine(workDir, "staging");
                await Task.WhenAll(
                    Task.Run(() => ReleaseDownloadService.ExtractZipSafely(zipPath, stagingDir), cancellationToken),
                    PaceRandomAsync(paceSteps, 260, 560, cancellationToken)).ConfigureAwait(false);

                var stagedMainExe = Path.Combine(stagingDir, MainAppFileName);
                if (!File.Exists(stagedMainExe))
                    return new OperationOutcome(false, errorMessage: BootstrapStrings.ErrorMissingExecutable);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.ExtractAndDeploy,
                    StepVisualState.Active,
                    90,
                    false,
                    BootstrapStrings.StatusDeploying,
                    targetDir));

                await Task.WhenAll(
                    Task.Run(() => DeployDirectory(stagingDir, targetDir, cancellationToken), cancellationToken),
                    PaceRandomAsync(paceSteps, 240, 500, cancellationToken)).ConfigureAwait(false);

                // Copy launcher itself into target dir so Windows Apps & Features Uninstall works offline.
                CopyLauncherToInstallDir(targetDir);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.ExtractAndDeploy,
                    StepVisualState.Completed,
                    94,
                    false,
                    BootstrapStrings.StatusDeploying));

                // Step 5: Shortcuts, Startup & Uninstall Registration
                if (options.SandboxMode)
                {
                    await PaceRandomAsync(paceSteps, 220, 440, cancellationToken).ConfigureAwait(false);
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.RegisterSystemIntegration,
                        StepVisualState.Skipped,
                        100,
                        false,
                        BootstrapStrings.SandboxSkippedStatus));
                }
                else
                {
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.RegisterSystemIntegration,
                        StepVisualState.Active,
                        96,
                        false,
                        BootstrapStrings.StatusIntegrating));

                    await Task.WhenAll(
                        Task.Run(() => ApplySystemIntegration(targetDir, manifest, options), cancellationToken),
                        PaceRandomAsync(paceSteps, 260, 560, cancellationToken)).ConfigureAwait(false);

                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.RegisterSystemIntegration,
                        StepVisualState.Completed,
                        100,
                        false,
                        BootstrapStrings.InstallCompleteTitle));
                }

                return new OperationOutcome(
                    succeeded: true,
                    rebootRecommended: rebootRecommended,
                    installedDirectory: targetDir,
                    installedVersion: manifest.DisplayVersion);
            }
            catch (OperationCanceledException)
            {
                return new OperationOutcome(false, canceled: true);
            }
            catch (Exception ex)
            {
                return new OperationOutcome(false, errorMessage: ex.Message);
            }
            finally
            {
                TryDeleteDirectory(workDir);
            }
        }

        public async Task<OperationOutcome> UninstallAsync(
            UninstallOptions options,
            Action<string>? reportStatus = null,
            CancellationToken cancellationToken = default)
        {
            var installDir = options.InstallDirectory?.Trim().TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(installDir))
            {
                var detected = EnvironmentCheckService.DetectExistingInstall();
                installDir = detected?.InstallDirectory;
            }

            if (string.IsNullOrWhiteSpace(installDir))
                return new OperationOutcome(false, errorMessage: BootstrapStrings.ErrorInvalidInstallPath);

            if (!CanWriteToDirectory(installDir!) && !IsElevated())
                return new OperationOutcome(false, requiresElevationRestart: true);

            try
            {
                var paceUninstall = reportStatus != null;
                if (options.SandboxMode)
                {
                    reportStatus?.Invoke(BootstrapStrings.UninstallProgressStatus);
                    await Task.WhenAll(
                        Task.Run(() =>
                        {
                            if (Directory.Exists(installDir))
                                DeleteDirectoryWithRetry(installDir!);
                        }, cancellationToken),
                        PaceRandomAsync(paceUninstall, 320, 680, cancellationToken)).ConfigureAwait(false);

                    return new OperationOutcome(true, installedDirectory: installDir);
                }

                reportStatus?.Invoke(BootstrapStrings.StatusStoppingInstances);
                await Task.WhenAll(
                    StopRunningFishZetaInstancesAsync(cancellationToken),
                    PaceRandomAsync(paceUninstall, 260, 520, cancellationToken)).ConfigureAwait(false);

                // Ensure native desktop icons are restored before removing FishZeta binaries.
                var mainExe = Path.Combine(installDir!, MainAppFileName);
                if (File.Exists(mainExe))
                {
                    await TryRunRestoreDesktopIconsAsync(mainExe).ConfigureAwait(false);
                }

                reportStatus?.Invoke(BootstrapStrings.UninstallProgressStatus);

                await Task.WhenAll(
                    Task.Run(() =>
                    {
                        RemoveStartupEntry();
                        RemoveShortcuts();
                        RemoveUninstallRegistration();

                        if (Directory.Exists(installDir))
                            DeleteDirectoryWithRetry(installDir!);

                        if (!options.KeepUserData)
                        {
                            var dataDir = Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                "FishZeta");
                            if (Directory.Exists(dataDir))
                                DeleteDirectoryWithRetry(dataDir);
                        }
                    }, cancellationToken),
                    PaceRandomAsync(paceUninstall, 350, 720, cancellationToken)).ConfigureAwait(false);

                return new OperationOutcome(true, installedDirectory: installDir);
            }
            catch (OperationCanceledException)
            {
                return new OperationOutcome(false, canceled: true);
            }
            catch (Exception ex)
            {
                return new OperationOutcome(false, errorMessage: ex.Message);
            }
        }

        public static void LaunchInstalledApp(string installDirectory)
        {
            var exePath = Path.Combine(installDirectory, MainAppFileName);
            if (!File.Exists(exePath))
                return;

            try
            {
                if (IsElevated())
                {
                    // Launch via explorer.exe so FishZeta runs at medium integrity (preserving desktop drag-and-drop).
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = CommandLineOptions.QuoteArg(exePath),
                        WorkingDirectory = installDirectory,
                        UseShellExecute = false
                    });
                }
                else
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = exePath,
                        WorkingDirectory = installDirectory,
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
                // Non-fatal
            }
        }

        internal static void DeployDirectory(string stagingDir, string targetDir, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(targetDir);
            var files = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories);
            foreach (var srcFile in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relPath = GetRelativePath(stagingDir, srcFile);
                var destFile = Path.Combine(targetDir, relPath);
                var destParent = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destParent))
                    Directory.CreateDirectory(destParent);

                CopyFileWithRetry(srcFile, destFile);
            }
        }

        private static void CopyLauncherToInstallDir(string targetDir)
        {
            try
            {
                var currentExe = GetCurrentExecutablePath();
                if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
                    return;

                var destLauncher = Path.Combine(targetDir, LauncherFileName);
                if (string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(destLauncher), StringComparison.OrdinalIgnoreCase))
                    return;

                CopyFileWithRetry(currentExe, destLauncher);
            }
            catch
            {
                // Non-fatal if locked
            }
        }

        private static void ApplySystemIntegration(string targetDir, ReleaseManifest manifest, InstallOptions options)
        {
            var mainExe = Path.Combine(targetDir, MainAppFileName);
            var launcherExe = Path.Combine(targetDir, LauncherFileName);

            if (options.CreateDesktopShortcut)
            {
                var desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "FishZeta.lnk");
                ShellInterop.CreateShortcut(desktopLnk, mainExe, targetDir, "FishZeta Desktop Organizer");
            }

            if (options.CreateStartMenuShortcut)
            {
                var startMenuFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "FishZeta");
                var startMenuLnk = Path.Combine(startMenuFolder, "FishZeta.lnk");
                ShellInterop.CreateShortcut(startMenuLnk, mainExe, targetDir, "FishZeta Desktop Organizer");
            }

            if (options.EnableAutoStart)
            {
                SetStartupEntry(mainExe);
            }

            RegisterUninstallEntry(targetDir, mainExe, launcherExe, manifest.Version);
            ShellInterop.NotifyShellIconChange();
        }

        internal static void RegisterUninstallEntry(
            string targetDir,
            string mainExePath,
            string launcherExePath,
            string displayVersion)
        {
            var isPerMachine = IsPerMachineInstallDirectory(targetDir) && IsElevated();
            var hive = isPerMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            var estimatedKb = CalculateDirectorySizeKb(targetDir);

            using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (var key = baseKey.CreateSubKey(EnvironmentCheckService.UninstallRegistrySubKey))
            {
                if (key == null)
                    return;

                var uninstallerExe = File.Exists(launcherExePath) ? launcherExePath : GetCurrentExecutablePath();
                var uninstallCmd = $"{CommandLineOptions.QuoteArg(uninstallerExe)} --uninstall --install-dir {CommandLineOptions.QuoteArg(targetDir)}";
                var quietUninstallCmd = $"{CommandLineOptions.QuoteArg(uninstallerExe)} --uninstall --quiet --install-dir {CommandLineOptions.QuoteArg(targetDir)}";

                key.SetValue("DisplayName", "FishZeta", RegistryValueKind.String);
                key.SetValue("DisplayVersion", displayVersion, RegistryValueKind.String);
                key.SetValue("Publisher", "FishZeta", RegistryValueKind.String);
                key.SetValue("InstallLocation", targetDir, RegistryValueKind.String);
                key.SetValue("DisplayIcon", mainExePath + ",0", RegistryValueKind.String);
                key.SetValue("UninstallString", uninstallCmd, RegistryValueKind.String);
                key.SetValue("QuietUninstallString", quietUninstallCmd, RegistryValueKind.String);
                key.SetValue("URLInfoAbout", "https://github.com/y0609260926/fish-zeta", RegistryValueKind.String);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
                key.SetValue("EstimatedSize", estimatedKb, RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 0, RegistryValueKind.DWord);
            }
        }

        private static void RemoveUninstallRegistration()
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                    {
                        baseKey.DeleteSubKeyTree(EnvironmentCheckService.UninstallRegistrySubKey, throwOnMissingSubKey: false);
                    }
                }
                catch
                {
                    // Ignore HKLM access denied on non-elevated per-user uninstall
                }
            }
        }

        private static void SetStartupEntry(string mainExePath)
        {
            try
            {
                using (var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    runKey?.SetValue(StartupValueName, $"\"{Path.GetFullPath(mainExePath)}\"", RegistryValueKind.String);
                }

                using (var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedKeyPath, writable: true))
                {
                    approvedKey?.DeleteValue(StartupValueName, throwOnMissingValue: false);
                }
            }
            catch
            {
                // Non-fatal
            }
        }

        private static void RemoveStartupEntry()
        {
            try
            {
                using (var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
                {
                    runKey?.DeleteValue(StartupValueName, throwOnMissingValue: false);
                }

                using (var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedKeyPath, writable: true))
                {
                    approvedKey?.DeleteValue(StartupValueName, throwOnMissingValue: false);
                }
            }
            catch
            {
                // Non-fatal
            }
        }

        private static void RemoveShortcuts()
        {
            TryDeleteFile(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "FishZeta.lnk"));

            var startMenuFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                "FishZeta");
            TryDeleteDirectory(startMenuFolder);
        }

        private static async Task StopRunningFishZetaInstancesAsync(CancellationToken cancellationToken)
        {
            await Task.Run(() =>
            {
                var procs = Process.GetProcessesByName("FishZeta");
                if (procs.Length == 0)
                    return;

                try
                {
                    foreach (var p in procs)
                    {
                        try
                        {
                            if (!p.HasExited)
                                p.CloseMainWindow();
                        }
                        catch { }
                    }

                    var deadline = Environment.TickCount + 3000;
                    while (Environment.TickCount < deadline)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var anyAlive = false;
                        foreach (var p in procs)
                        {
                            try
                            {
                                if (!p.HasExited)
                                    anyAlive = true;
                            }
                            catch { }
                        }
                        if (!anyAlive)
                            break;
                        Thread.Sleep(150);
                    }

                    foreach (var p in procs)
                    {
                        try
                        {
                            if (!p.HasExited)
                                p.Kill();
                        }
                        catch { }
                    }

                    foreach (var p in procs)
                    {
                        try
                        {
                            p.WaitForExit(4000);
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (var p in procs)
                        p.Dispose();
                }

                // Wait briefly for any FishZeta watchdog child to finish restoring desktop icons and release file locks.
                var settleDeadline = Environment.TickCount + 4000;
                while (Environment.TickCount < settleDeadline && EnvironmentCheckService.CountRunningFishZetaProcesses() > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Thread.Sleep(200);
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        private static async Task TryRunRestoreDesktopIconsAsync(string mainExePath)
        {
            await Task.Run(() =>
            {
                try
                {
                    using (var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = mainExePath,
                        Arguments = "--restore",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }))
                    {
                        proc?.WaitForExit(5000);
                    }
                }
                catch
                {
                    // Best-effort restore
                }
            }).ConfigureAwait(false);
        }

        private static int CalculateDirectorySizeKb(string directory)
        {
            try
            {
                long totalBytes = 0;
                foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                {
                    try { totalBytes += new FileInfo(file).Length; } catch { }
                }
                return (int)Math.Min(int.MaxValue, Math.Max(1, totalBytes / 1024));
            }
            catch
            {
                return 0;
            }
        }

        private static bool IsPerMachineInstallDirectory(string directory)
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return IsPathInsideDirectory(directory, pf) || IsPathInsideDirectory(directory, pf86);
        }

        internal static bool IsPathInsideDirectory(string candidatePath, string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(directoryPath))
                return false;
            try
            {
                var fullCandidate = Path.GetFullPath(candidatePath).TrimEnd('\\');
                var fullDir = Path.GetFullPath(directoryPath).TrimEnd('\\');
                if (string.Equals(fullCandidate, fullDir, StringComparison.OrdinalIgnoreCase))
                    return true;
                return fullCandidate.StartsWith(fullDir + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        internal static string GetRelativePath(string rootDir, string fullPath)
        {
            var root = Path.GetFullPath(rootDir).TrimEnd('\\') + "\\";
            var full = Path.GetFullPath(fullPath);
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return full.Substring(root.Length);
            return Path.GetFileName(full);
        }

        public static string GetCurrentExecutablePath()
        {
            try
            {
                var location = Assembly.GetEntryAssembly()?.Location;
                if (!string.IsNullOrWhiteSpace(location))
                    return location!;
            }
            catch { }

            try
            {
                return Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void CopyFileWithRetry(string source, string dest, int maxAttempts = 8)
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    File.Copy(source, dest, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < maxAttempts && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    if (ex is UnauthorizedAccessException)
                    {
                        try
                        {
                            if (File.Exists(dest))
                                File.SetAttributes(dest, FileAttributes.Normal);
                        }
                        catch { }
                    }
                    Thread.Sleep(250);
                }
            }
        }

        private static void DeleteDirectoryWithRetry(string path, int maxAttempts = 8)
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    if (!Directory.Exists(path))
                        return;

                    foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                    }

                    Directory.Delete(path, recursive: true);
                    return;
                }
                catch (Exception ex) when (attempt < maxAttempts && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(300);
                }
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private static Task PaceRandomAsync(bool enabled, int minMs, int maxMs, CancellationToken cancellationToken)
        {
            if (!enabled)
                return Task.CompletedTask;

            int delayMs;
            lock (PacingRngLock)
                delayMs = PacingRng.Next(minMs, maxMs);

            return Task.Delay(delayMs, cancellationToken);
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
