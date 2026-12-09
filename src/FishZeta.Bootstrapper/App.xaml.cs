using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using FishZeta.Bootstrapper.Models;
using FishZeta.Bootstrapper.Services;

namespace FishZeta.Bootstrapper
{
    public partial class App : Application
    {
        private bool _cleanupTempWorkerDirOnExit;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            var options = CommandLineOptions.Parse(e.Args);
            _cleanupTempWorkerDirOnExit = options.IsUninstallWorker;

            if (options.WaitPid > 0)
            {
                await WaitForParentExitAsync(options.WaitPid);
            }

            // If uninstalling while running from inside the install folder, hand off to a temp copy
            // so the target install directory (including FishZetaLauncher.exe) can be completely removed.
            if (options.IsUninstall && !options.IsUninstallWorker && !options.Simulate)
            {
                if (string.IsNullOrWhiteSpace(options.InstallDirectory))
                {
                    var existing = EnvironmentCheckService.DetectExistingInstall();
                    options.InstallDirectory = existing?.InstallDirectory;
                }

                if (InstallationService.TryLaunchSelfDeletingUninstallWorker(options))
                {
                    Shutdown(0);
                    return;
                }
            }

            if (options.Quiet)
            {
                var exitCode = await RunQuietModeAsync(options);
                Shutdown(exitCode);
                return;
            }

            BootstrapThemeService.ApplySystemTheme(Resources);

            var window = new MainWindow(options);
            MainWindow = window;
            window.Closed += (_, __) => Shutdown(0);
            window.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_cleanupTempWorkerDirOnExit)
            {
                TryScheduleSelfTempCleanup();
            }
            base.OnExit(e);
        }

        private static void TryScheduleSelfTempCleanup()
        {
            try
            {
                var exePath = InstallationService.GetCurrentExecutablePath();
                var dir = System.IO.Path.GetDirectoryName(exePath);
                if (string.IsNullOrWhiteSpace(dir))
                    return;

                var tempRoot = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
                var dirName = System.IO.Path.GetFileName(dir!.TrimEnd('\\'));
                if (!InstallationService.IsPathInsideDirectory(dir!, tempRoot) ||
                    !dirName.StartsWith("FishZetaUninstall_", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c ping -n 2 127.0.0.1 >nul & rd /s /q \"{dir}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }

        private static async Task WaitForParentExitAsync(int pid)
        {
            await Task.Run(() =>
            {
                try
                {
                    using (var proc = Process.GetProcessById(pid))
                    {
                        proc.WaitForExit(8000);
                    }
                }
                catch
                {
                    // Parent already exited
                }
            });
        }

        private static async Task<int> RunQuietModeAsync(CommandLineOptions cli)
        {
            using (var httpClient = ReleaseDownloadService.CreateDefaultHttpClient())
            using (var downloadService = new ReleaseDownloadService(httpClient))
            {
                var runtimeInstaller = new DotNetRuntimeInstallerService(httpClient, downloadService);
                var installService = new InstallationService(downloadService, runtimeInstaller);

                if (cli.IsUninstall)
                {
                    var uninstallResult = await installService.UninstallAsync(new UninstallOptions
                    {
                        InstallDirectory = cli.InstallDirectory ?? (cli.Sandbox ? SimulationService.GetDefaultSandboxDirectory() : string.Empty),
                        KeepUserData = cli.KeepUserData,
                        SandboxMode = cli.Sandbox
                    });
                    return uninstallResult.Succeeded ? 0 : 1;
                }

                var envService = new EnvironmentCheckService();
                var installDir = string.IsNullOrWhiteSpace(cli.InstallDirectory)
                    ? (cli.Sandbox ? SimulationService.GetDefaultSandboxDirectory() : EnvironmentCheckService.GetDefaultInstallDirectory())
                    : cli.InstallDirectory!;

                if (cli.Simulate)
                {
                    var simService = new SimulationService();
                    var scenario = SimulationScenarios.TryParse(cli.SimulationScenarioKey, out var parsed)
                        ? parsed
                        : SimulationScenario.MissingDotNet;
                    var simReport = simService.BuildSimulatedReport(scenario);
                    if (!simReport.CanProceed)
                        return 2;
                    var simManifest = await simService.FetchSimulatedManifestAsync(scenario, speedMultiplier: 5.0);
                    var simOutcome = await simService.SimulateInstallAsync(
                        scenario,
                        new InstallOptions { InstallDirectory = installDir, LaunchAfterInstall = false },
                        simManifest,
                        speedMultiplier: 5.0);
                    return simOutcome.Succeeded ? 0 : 1;
                }

                var report = envService.RunChecks(installDir);
                if (!report.CanProceed)
                    return 2;

                var manifest = await downloadService.FetchManifestAsync(cli.ManifestUrl);
                var outcome = await installService.InstallAsync(
                    new InstallOptions
                    {
                        InstallDirectory = installDir,
                        ManifestUrl = cli.ManifestUrl ?? ReleaseDownloadService.DefaultManifestUrl,
                        CreateDesktopShortcut = cli.CreateDesktopShortcut,
                        CreateStartMenuShortcut = cli.CreateStartMenuShortcut,
                        EnableAutoStart = cli.EnableAutoStart,
                        LaunchAfterInstall = false,
                        SandboxMode = cli.Sandbox
                    },
                    manifest);

                return outcome.Succeeded ? 0 : 1;
            }
        }
    }
}
