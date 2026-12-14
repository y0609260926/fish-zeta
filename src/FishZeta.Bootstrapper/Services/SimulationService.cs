using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FishZeta.Bootstrapper.Models;

namespace FishZeta.Bootstrapper.Services
{
    /// <summary>
    /// Completely side-effect-free simulation engine for developing and verifying every
    /// bootstrapper state (missing .NET 10, incompatible OS, errors, progress, uninstall)
    /// without touching the host file system, registry, shortcuts, or running processes.
    /// </summary>
    public sealed class SimulationService
    {
        private static readonly object RngLock = new object();
        private static readonly Random Rng = new Random();

        public static string GetDefaultSandboxDirectory()
            => Path.Combine(Path.GetTempPath(), "FishZetaSandbox");

        public EnvironmentCheckReport BuildSimulatedReport(SimulationScenario scenario)
        {
            var report = new EnvironmentCheckReport();

            // 1. OS
            if (scenario == SimulationScenario.UnsupportedOs)
            {
                report.OsBuildNumber = 18363;
                report.IsWindowsSupported = false;
                report.OsDisplayText = "Windows 10 1909 (Build 18363)";
                report.Items.Add(new EnvironmentCheckItem(
                    "os",
                    BootstrapStrings.CheckOsTitle,
                    $"{report.OsDisplayText} — {BootstrapStrings.CheckOsUnsupported}",
                    CheckSeverity.Failed));
            }
            else
            {
                report.OsBuildNumber = 26100;
                report.IsWindowsSupported = true;
                report.OsDisplayText = "Windows 11 24H2 (Build 26100) [SIM]";
                report.Items.Add(new EnvironmentCheckItem(
                    "os",
                    BootstrapStrings.CheckOsTitle,
                    report.OsDisplayText,
                    CheckSeverity.Passed));
            }

            // 2. Architecture
            report.Is64BitOs = true;
            report.Items.Add(new EnvironmentCheckItem(
                "arch",
                BootstrapStrings.CheckArchTitle,
                BootstrapStrings.CheckArchX64,
                CheckSeverity.Passed));

            // 3. .NET 10 Desktop Runtime
            var needsDotNet = scenario == SimulationScenario.MissingDotNet
                              || scenario == SimulationScenario.RuntimeNeedsReboot
                              || scenario == SimulationScenario.DotNetInstallError;
            report.HasDotNet10DesktopRuntime = !needsDotNet;
            report.InstalledDotNet10Version = needsDotNet ? null : "10.0.16";
            report.Items.Add(new EnvironmentCheckItem(
                "dotnet10",
                BootstrapStrings.CheckDotNetTitle,
                needsDotNet
                    ? BootstrapStrings.CheckDotNetMissing
                    : string.Format(BootstrapStrings.CheckDotNetInstalledFmt, "10.0.16"),
                needsDotNet ? CheckSeverity.ActionRequired : CheckSeverity.Passed));

            // 4. Disk Space
            report.RequiredDiskBytes = needsDotNet
                ? EnvironmentCheckService.RequiredDiskBytesNeedsRuntime
                : EnvironmentCheckService.RequiredDiskBytesWithRuntime;

            if (scenario == SimulationScenario.LowDiskSpace)
            {
                report.AvailableDiskBytes = 42L * 1024L * 1024L;
                report.HasSufficientDiskSpace = false;
            }
            else
            {
                report.AvailableDiskBytes = 86L * 1024L * 1024L * 1024L;
                report.HasSufficientDiskSpace = true;
            }

            report.Items.Add(new EnvironmentCheckItem(
                "disk",
                BootstrapStrings.CheckDiskTitle,
                string.Format(
                    report.HasSufficientDiskSpace ? BootstrapStrings.CheckDiskOkFmt : BootstrapStrings.CheckDiskLowFmt,
                    BootstrapStrings.FormatBytes(report.AvailableDiskBytes),
                    BootstrapStrings.FormatBytes(report.RequiredDiskBytes)),
                report.HasSufficientDiskSpace ? CheckSeverity.Passed : CheckSeverity.Failed));

            // 5. Existing installation & running processes
            if (scenario == SimulationScenario.UpgradeRunning)
            {
                report.ExistingInstall = new ExistingInstallInfo(GetDefaultSandboxDirectory(), "1.2.4", isPerMachine: false);
                report.RunningInstanceCount = 2;
                report.Items.Add(new EnvironmentCheckItem(
                    "state",
                    BootstrapStrings.CheckInstallStateTitle,
                    string.Format(BootstrapStrings.CheckInstallUpgradeFmt, "v1.2.4") + BootstrapStrings.CheckInstallRunningSuffix,
                    CheckSeverity.Warning));
            }
            else
            {
                report.ExistingInstall = null;
                report.RunningInstanceCount = 0;
                report.Items.Add(new EnvironmentCheckItem(
                    "state",
                    BootstrapStrings.CheckInstallStateTitle,
                    BootstrapStrings.CheckInstallFresh,
                    CheckSeverity.Passed));
            }

            return report;
        }

        public async Task<ReleaseManifest> FetchSimulatedManifestAsync(
            SimulationScenario scenario,
            double speedMultiplier = 1.0,
            CancellationToken cancellationToken = default)
        {
            var baseLatencyMs = NextRandomInt(650, 1850);
            await DelayScaledAsync(baseLatencyMs, speedMultiplier, cancellationToken).ConfigureAwait(false);

            if (scenario == SimulationScenario.ManifestError)
                throw new InvalidOperationException(BootstrapStrings.SimManifestNetworkError);

            return new ReleaseManifest
            {
                Version = "1.2.5",
                BuildVersion = "26A143-SIM",
                PublishedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ReleaseNotes = "Simulated development release",
                AssetName = "FishZeta-v1.2.5-win-x64.zip",
                DownloadUrl = "https://127.0.0.1/simulated/FishZeta-v1.2.5-win-x64.zip",
                Sha256 = new string('a', 64),
                SizeBytes = 10_540_000,
                DeploymentMode = "framework-dependent",
                DotNetDesktopRuntimeVersion = "10.0",
                Bootstrapper = scenario == SimulationScenario.BootstrapperSelfUpdate
                    ? new BootstrapperManifest
                    {
                        Version = "1.3.7",
                        BuildVersion = "26A160",
                        AssetName = "FishZetaLauncher.exe",
                        DownloadUrl = "https://127.0.0.1/simulated/FishZetaLauncher.exe",
                        Sha256 = new string('b', 64),
                        SizeBytes = 248_000
                    }
                    : null
            };
        }

        public async Task SimulateSelfUpdateAsync(
            BootstrapperManifest manifest,
            double speedMultiplier = 1.0,
            Action<string, string, double?, bool>? reportStatus = null,
            CancellationToken cancellationToken = default)
        {
            var title = string.Format(BootstrapStrings.StartupSelfUpdatingTitleFmt, manifest.DisplayVersion);
            var totalBytes = manifest.SizeBytes > 0 ? manifest.SizeBytes : 248_000;
            const int steps = 8;

            for (var i = 1; i <= steps; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ratio = (double)i / steps;
                var received = (long)(totalBytes * ratio);
                var fakeSpeed = (1.6 + NextRandomDouble() * 4.2) * 1024 * 1024;
                var detail = $"[SIM] {BootstrapStrings.FormatBytes(received)} / {BootstrapStrings.FormatBytes(totalBytes)} · {BootstrapStrings.FormatSpeed(fakeSpeed)}";
                reportStatus?.Invoke(title, detail, ratio * 100.0, false);
                await DelayScaledAsync(110, speedMultiplier, cancellationToken).ConfigureAwait(false);
            }

            reportStatus?.Invoke(title, BootstrapStrings.StartupSelfUpdateVerifying, 100.0, true);
            await DelayScaledAsync(320, speedMultiplier, cancellationToken).ConfigureAwait(false);

            reportStatus?.Invoke(title, BootstrapStrings.StartupSelfUpdateRestarting, 100.0, true);
            await DelayScaledAsync(420, speedMultiplier, cancellationToken).ConfigureAwait(false);
        }

        public async Task<OperationOutcome> SimulateInstallAsync(
            SimulationScenario scenario,
            InstallOptions options,
            ReleaseManifest manifest,
            double speedMultiplier = 1.0,
            IProgress<InstallProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var targetDir = string.IsNullOrWhiteSpace(options.InstallDirectory)
                    ? GetDefaultSandboxDirectory()
                    : options.InstallDirectory.Trim();

                // Step 1: Close running instances
                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.StopRunningInstances,
                    StepVisualState.Active,
                    5,
                    true,
                    BootstrapStrings.StatusStoppingInstances,
                    scenario == SimulationScenario.UpgradeRunning ? "[SIM] 2 processes" : "[SIM]"));

                await DelayScaledAsync(scenario == SimulationScenario.UpgradeRunning ? 650 : 280, speedMultiplier, cancellationToken).ConfigureAwait(false);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.StopRunningInstances,
                    StepVisualState.Completed,
                    10,
                    false,
                    BootstrapStrings.StatusStoppingInstances));

                // Step 2: .NET 10 Desktop Runtime
                var needsDotNet = scenario == SimulationScenario.MissingDotNet
                                  || scenario == SimulationScenario.RuntimeNeedsReboot
                                  || scenario == SimulationScenario.DotNetInstallError;

                if (!needsDotNet)
                {
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Skipped,
                        45,
                        false,
                        BootstrapStrings.StatusDotNetAlreadyReady));
                    await DelayScaledAsync(220, speedMultiplier, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Active,
                        12,
                        true,
                        BootstrapStrings.StatusDotNetFetchingMeta,
                        "[SIM] builds.dotnet.microsoft.com"));
                    await DelayScaledAsync(380, speedMultiplier, cancellationToken).ConfigureAwait(false);

                    const long runtimeTotalBytes = 58_400_000;
                    await SimulateTransferAsync(
                        BootstrapStepId.InstallDotNetRuntime,
                        string.Format(BootstrapStrings.StatusDotNetDownloadingFmt, "10.0.16"),
                        runtimeTotalBytes,
                        startPercent: 14,
                        endPercent: 38,
                        steps: 12,
                        stepDelayMs: 95,
                        speedMultiplier,
                        progress,
                        cancellationToken).ConfigureAwait(false);

                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Active,
                        40,
                        true,
                        BootstrapStrings.StatusDotNetVerifying,
                        "[SIM] SHA-512 OK"));
                    await DelayScaledAsync(260, speedMultiplier, cancellationToken).ConfigureAwait(false);

                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Active,
                        42,
                        true,
                        BootstrapStrings.StatusDotNetInstalling,
                        "[SIM] /install /quiet /norestart"));
                    await DelayScaledAsync(700, speedMultiplier, cancellationToken).ConfigureAwait(false);

                    if (scenario == SimulationScenario.DotNetInstallError)
                    {
                        progress?.Report(new InstallProgressUpdate(
                            BootstrapStepId.InstallDotNetRuntime,
                            StepVisualState.Failed,
                            42,
                            false,
                            string.Format(BootstrapStrings.ErrorDotNetInstallFailedFmt, 1603)));

                        return new OperationOutcome(
                            false,
                            errorMessage: string.Format(BootstrapStrings.ErrorDotNetInstallFailedFmt, 1603));
                    }

                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.InstallDotNetRuntime,
                        StepVisualState.Completed,
                        45,
                        false,
                        BootstrapStrings.StepInstallDotNet));
                }

                // Step 3: Download & Verify FishZeta package
                await SimulateTransferAsync(
                    BootstrapStepId.DownloadPackage,
                    string.Format(BootstrapStrings.StatusPackageDownloadingFmt, manifest.DisplayVersion),
                    manifest.SizeBytes > 0 ? manifest.SizeBytes : 10_540_000,
                    startPercent: 46,
                    endPercent: 80,
                    steps: 14,
                    stepDelayMs: 85,
                    speedMultiplier,
                    progress,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.DownloadPackage,
                    StepVisualState.Active,
                    81,
                    true,
                    BootstrapStrings.StatusPackageVerifying,
                    "[SIM] SHA-256"));
                await DelayScaledAsync(320, speedMultiplier, cancellationToken).ConfigureAwait(false);

                if (scenario == SimulationScenario.HashMismatchError)
                {
                    progress?.Report(new InstallProgressUpdate(
                        BootstrapStepId.DownloadPackage,
                        StepVisualState.Failed,
                        81,
                        false,
                        BootstrapStrings.ErrorHashMismatch));

                    return new OperationOutcome(false, errorMessage: BootstrapStrings.ErrorHashMismatch);
                }

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.DownloadPackage,
                    StepVisualState.Completed,
                    82,
                    false,
                    BootstrapStrings.StatusPackageVerifying));

                // Step 4: Extract & Deploy
                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.ExtractAndDeploy,
                    StepVisualState.Active,
                    86,
                    true,
                    BootstrapStrings.StatusExtracting,
                    "[SIM] Zip-Slip verified"));
                await DelayScaledAsync(420, speedMultiplier, cancellationToken).ConfigureAwait(false);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.ExtractAndDeploy,
                    StepVisualState.Active,
                    91,
                    false,
                    BootstrapStrings.StatusDeploying,
                    $"[SIM] {targetDir}"));
                await DelayScaledAsync(350, speedMultiplier, cancellationToken).ConfigureAwait(false);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.ExtractAndDeploy,
                    StepVisualState.Completed,
                    94,
                    false,
                    BootstrapStrings.StatusDeploying));

                // Step 5: Shortcuts, Startup & Uninstall Entry
                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.RegisterSystemIntegration,
                    StepVisualState.Active,
                    97,
                    false,
                    BootstrapStrings.StatusIntegrating,
                    "[SIM] No real registry/shortcut changes"));
                await DelayScaledAsync(340, speedMultiplier, cancellationToken).ConfigureAwait(false);

                progress?.Report(new InstallProgressUpdate(
                    BootstrapStepId.RegisterSystemIntegration,
                    StepVisualState.Completed,
                    100,
                    false,
                    BootstrapStrings.InstallCompleteTitle));

                return new OperationOutcome(
                    succeeded: true,
                    rebootRecommended: scenario == SimulationScenario.RuntimeNeedsReboot,
                    installedDirectory: targetDir,
                    installedVersion: manifest.DisplayVersion);
            }
            catch (OperationCanceledException)
            {
                return new OperationOutcome(false, canceled: true);
            }
        }

        public async Task<OperationOutcome> SimulateUninstallAsync(
            UninstallOptions options,
            double speedMultiplier = 1.0,
            Action<string>? reportStatus = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                reportStatus?.Invoke(BootstrapStrings.StatusStoppingInstances + " [SIM]");
                await DelayScaledAsync(450, speedMultiplier, cancellationToken).ConfigureAwait(false);

                reportStatus?.Invoke(BootstrapStrings.UninstallProgressStatus + " [SIM]");
                await DelayScaledAsync(650, speedMultiplier, cancellationToken).ConfigureAwait(false);

                return new OperationOutcome(true, installedDirectory: options.InstallDirectory);
            }
            catch (OperationCanceledException)
            {
                return new OperationOutcome(false, canceled: true);
            }
        }

        private static async Task SimulateTransferAsync(
            BootstrapStepId step,
            string statusText,
            long totalBytes,
            double startPercent,
            double endPercent,
            int steps,
            int stepDelayMs,
            double speedMultiplier,
            IProgress<InstallProgressUpdate>? progress,
            CancellationToken cancellationToken)
        {
            for (var i = 1; i <= steps; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ratio = (double)i / steps;
                var received = (long)(totalBytes * ratio);
                var fakeSpeed = (4.2 + NextRandomDouble() * 12.6) * 1024 * 1024;
                var pct = startPercent + (endPercent - startPercent) * ratio;
                var detail = $"[SIM] {BootstrapStrings.FormatBytes(received)} / {BootstrapStrings.FormatBytes(totalBytes)} · {BootstrapStrings.FormatSpeed(fakeSpeed)}";

                progress?.Report(new InstallProgressUpdate(step, StepVisualState.Active, pct, false, statusText, detail));
                var jitteredStepDelay = (int)Math.Round(stepDelayMs * (0.55 + NextRandomDouble() * 1.15));
                await DelayScaledAsync(jitteredStepDelay, speedMultiplier, cancellationToken).ConfigureAwait(false);
            }
        }

        private static Task DelayScaledAsync(int baseMilliseconds, double speedMultiplier, CancellationToken cancellationToken)
        {
            var clampedSpeed = Math.Max(0.25, Math.Min(100.0, speedMultiplier));
            var jitterFactor = 0.70 + NextRandomDouble() * 0.65;
            var delayMs = Math.Max(1, (int)Math.Round((baseMilliseconds * jitterFactor) / clampedSpeed));
            return Task.Delay(delayMs, cancellationToken);
        }

        private static int NextRandomInt(int minInclusive, int maxExclusive)
        {
            lock (RngLock)
                return Rng.Next(minInclusive, maxExclusive);
        }

        private static double NextRandomDouble()
        {
            lock (RngLock)
                return Rng.NextDouble();
        }
    }
}
