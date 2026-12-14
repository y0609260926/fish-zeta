using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FishZeta.Bootstrapper.Models;
using FishZeta.Bootstrapper.Services;
using Xunit;

namespace FishZeta.Bootstrapper.Tests
{
    public sealed class BootstrapperTests
    {
        [Fact]
        public void FindHighestVersionForMajor_SelectsHighestMatchingMajorAndPrefersStable()
        {
            var versions = new[]
            {
                "8.0.22",
                "9.0.9",
                "10.0.1",
                "10.0.15-rc.1",
                "10.0.15",
                "10.0.9",
                "11.0.0",
                "invalid"
            };

            var best = EnvironmentCheckService.FindHighestVersionForMajor(versions, 10);
            Assert.Equal("10.0.15", best);

            var none = EnvironmentCheckService.FindHighestVersionForMajor(new[] { "8.0.22", "9.0.9", "11.0.0" }, 10);
            Assert.Null(none);
        }

        [Fact]
        public void EnvironmentCheckService_RunChecks_ReportsValidHostEnvironment()
        {
            var service = new EnvironmentCheckService();
            var report = service.RunChecks(Path.GetTempPath());

            Assert.True(report.IsWindowsSupported);
            Assert.True(report.OsBuildNumber >= EnvironmentCheckService.MinimumWindowsBuild);
            Assert.True(report.Is64BitOs);
            Assert.True(report.HasSufficientDiskSpace);
            Assert.True(report.Items.Count >= 5);
            Assert.True(report.CanProceed);
        }

        [Fact]
        public void CommandLineOptions_ParsesAndRoundTripsArguments()
        {
            var args = new[]
            {
                "--auto-install",
                "--auto-start",
                "--no-desktop-shortcut",
                "--install-dir", @"C:\Program Files\Fish Zeta\",
                "--manifest", "https://example.com/update-manifest.json",
                "--wait-pid", "4321"
            };

            var parsed = CommandLineOptions.Parse(args);
            Assert.True(parsed.AutoInstall);
            Assert.True(parsed.EnableAutoStart);
            Assert.False(parsed.CreateDesktopShortcut);
            Assert.True(parsed.CreateStartMenuShortcut);
            Assert.Equal(@"C:\Program Files\Fish Zeta\", parsed.InstallDirectory);
            Assert.Equal("https://example.com/update-manifest.json", parsed.ManifestUrl);
            Assert.Equal(4321, parsed.WaitPid);

            var argLine = parsed.ToArgumentString();
            Assert.Contains("--auto-install", argLine);
            Assert.Contains("--auto-start", argLine);
            Assert.Contains("--no-desktop-shortcut", argLine);
            Assert.Contains("--wait-pid 4321", argLine);
        }

        [Theory]
        [InlineData("https://github.com/y0609260926/fish-zeta/releases/latest/download/update-manifest.json", true)]
        [InlineData("http://127.0.0.1:8080/update-manifest.json", true)]
        [InlineData("http://localhost:5000/pkg.zip", true)]
        [InlineData("http://example.com/pkg.zip", false)]
        [InlineData("file:///C:/pkg.zip", false)]
        [InlineData("", false)]
        public void ReleaseDownloadService_IsAllowedUri_EnforcesHttpsOrLoopback(string url, bool expected)
        {
            Assert.Equal(expected, ReleaseDownloadService.IsAllowedUri(url, out _));
        }

        [Fact]
        public async Task ReleaseDownloadService_FetchManifestAndDownloadVerify_WorksEndToEnd()
        {
            var payloadBytes = Encoding.UTF8.GetBytes("fake-fishzeta-zip-payload");
            string payloadSha256;
            using (var sha = SHA256.Create())
                payloadSha256 = ReleaseDownloadService.BytesToHexLower(sha.ComputeHash(payloadBytes));

            var manifestJson = $@"{{
                ""version"": ""1.2.6"",
                ""buildVersion"": ""26A144"",
                ""assetName"": ""FishZeta-v1.2.6-win-x64.zip"",
                ""downloadUrl"": ""https://example.test/FishZeta-v1.2.6-win-x64.zip"",
                ""sha256"": ""{payloadSha256}"",
                ""sizeBytes"": {payloadBytes.Length},
                ""deploymentMode"": ""framework-dependent"",
                ""dotnetDesktopRuntimeVersion"": ""10.0""
            }}";

            using (var httpClient = new HttpClient(new StubHttpHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("update-manifest.json", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payloadBytes)
                };
            })))
            using (var service = new ReleaseDownloadService(httpClient))
            {
                var manifest = await service.FetchManifestAsync("https://example.test/update-manifest.json");
                Assert.Equal("1.2.6", manifest.Version);
                Assert.Equal("1.2.6 (26A144)", manifest.DisplayVersion);
                Assert.True(manifest.RequiresDotNetDesktopRuntime);

                var tempDir = Path.Combine(Path.GetTempPath(), "FishZetaBootstrapperTests_" + Guid.NewGuid().ToString("N"));
                try
                {
                    var dest = Path.Combine(tempDir, "pkg.zip");
                    var resultPath = await service.DownloadAndVerifyFileAsync(
                        manifest.DownloadUrl,
                        dest,
                        HashAlgorithmName.SHA256,
                        manifest.Sha256,
                        manifest.SizeBytes);

                    Assert.True(File.Exists(resultPath));
                    Assert.Equal(payloadBytes, File.ReadAllBytes(resultPath));

                    // Hash mismatch must throw and leave no corrupted final file
                    var badDest = Path.Combine(tempDir, "bad.zip");
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        service.DownloadAndVerifyFileAsync(
                            manifest.DownloadUrl,
                            badDest,
                            HashAlgorithmName.SHA256,
                            new string('f', 64),
                            manifest.SizeBytes));
                    Assert.False(File.Exists(badDest));
                }
                finally
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void ReleaseDownloadService_ExtractZipSafely_BlocksPathTraversal()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "FishZetaZipTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var badZip = Path.Combine(tempDir, "malicious.zip");
                using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
                {
                    var entry = archive.CreateEntry("../escaped.txt");
                    using (var writer = new StreamWriter(entry.Open()))
                        writer.Write("evil");
                }

                var extractDir = Path.Combine(tempDir, "out");
                Assert.Throws<InvalidDataException>(() => ReleaseDownloadService.ExtractZipSafely(badZip, extractDir));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void DotNetRuntimeInstallerService_ParseReleaseMetadata_ExtractsWinX64ExeAndSha512()
        {
            var sha512 = new string('a', 128);
            var sampleJson = $@"{{
                ""releases"": [
                    {{
                        ""windowsdesktop"": {{
                            ""version"": ""10.0.16"",
                            ""files"": [
                                {{
                                    ""name"": ""windowsdesktop-runtime-win-arm64.exe"",
                                    ""rid"": ""win-arm64"",
                                    ""url"": ""https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/arm64.exe"",
                                    ""hash"": ""{new string('b', 128)}""
                                }},
                                {{
                                    ""name"": ""windowsdesktop-runtime-win-x64.exe"",
                                    ""rid"": ""win-x64"",
                                    ""url"": ""https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe"",
                                    ""hash"": ""{sha512}""
                                }}
                            ]
                        }}
                    }}
                ]
            }}";

            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(sampleJson)))
            {
                var info = DotNetRuntimeInstallerService.ParseReleaseMetadata(ms);
                Assert.NotNull(info);
                Assert.Equal("10.0.16", info!.Version);
                Assert.Equal(
                    "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe",
                    info.DownloadUrl);
                Assert.Equal(sha512, info.ExpectedSha512);
            }
        }

        [Fact]
        public void InstallationService_IsPathInsideDirectory_AndDeployDirectory_Work()
        {
            Assert.True(InstallationService.IsPathInsideDirectory(@"C:\Apps\FishZeta\FishZetaLauncher.exe", @"C:\Apps\FishZeta"));
            Assert.False(InstallationService.IsPathInsideDirectory(@"C:\Apps\FishZeta2\FishZetaLauncher.exe", @"C:\Apps\FishZeta"));

            var root = Path.Combine(Path.GetTempPath(), "FishZetaDeployTest_" + Guid.NewGuid().ToString("N"));
            var staging = Path.Combine(root, "staging");
            var target = Path.Combine(root, "target");

            try
            {
                Directory.CreateDirectory(Path.Combine(staging, "zh-CN"));
                File.WriteAllText(Path.Combine(staging, "FishZeta.exe"), "exe");
                File.WriteAllText(Path.Combine(staging, "zh-CN", "FishZeta.resources.dll"), "res");

                InstallationService.DeployDirectory(staging, target, CancellationToken.None);

                Assert.True(File.Exists(Path.Combine(target, "FishZeta.exe")));
                Assert.True(File.Exists(Path.Combine(target, "zh-CN", "FishZeta.resources.dll")));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void CommandLineOptions_ParsesSimulateAndSandboxFlags()
        {
            var sim = CommandLineOptions.Parse(new[] { "--sim-scenario", "hash-error", "--sandbox" });
            Assert.True(sim.Simulate);
            Assert.True(sim.Sandbox);
            Assert.Equal("hash-error", sim.SimulationScenarioKey);
            Assert.Contains("--simulate", sim.ToArgumentString());
            Assert.Contains("--sandbox", sim.ToArgumentString());
            Assert.Contains("--sim-scenario", sim.ToArgumentString());

            Assert.True(SimulationScenarios.TryParse("missing-dotnet", out var s1));
            Assert.Equal(SimulationScenario.MissingDotNet, s1);
            Assert.True(SimulationScenarios.TryParse("unsupported-os", out var s2));
            Assert.Equal(SimulationScenario.UnsupportedOs, s2);
            Assert.True(SimulationScenarios.TryParse("dotnet-error", out var s3));
            Assert.Equal(SimulationScenario.DotNetInstallError, s3);
            Assert.False(SimulationScenarios.TryParse("unknown-case", out _));
        }

        [Fact]
        public async Task SimulationService_CoversAllKeyScenariosWithoutSideEffects()
        {
            var sim = new SimulationService();

            // Environment reports
            var missingNet = sim.BuildSimulatedReport(SimulationScenario.MissingDotNet);
            Assert.True(missingNet.CanProceed);
            Assert.False(missingNet.HasDotNet10DesktopRuntime);

            var badOs = sim.BuildSimulatedReport(SimulationScenario.UnsupportedOs);
            Assert.False(badOs.CanProceed);
            Assert.False(badOs.IsWindowsSupported);

            var lowDisk = sim.BuildSimulatedReport(SimulationScenario.LowDiskSpace);
            Assert.False(lowDisk.CanProceed);
            Assert.False(lowDisk.HasSufficientDiskSpace);

            var upgrade = sim.BuildSimulatedReport(SimulationScenario.UpgradeRunning);
            Assert.True(upgrade.CanProceed);
            Assert.NotNull(upgrade.ExistingInstall);
            Assert.Equal(2, upgrade.RunningInstanceCount);

            // Manifest error scenario
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sim.FetchSimulatedManifestAsync(SimulationScenario.ManifestError, speedMultiplier: 100.0));

            var manifest = await sim.FetchSimulatedManifestAsync(SimulationScenario.MissingDotNet, speedMultiplier: 100.0);
            var nonExistentDir = Path.Combine(Path.GetTempPath(), "FishZetaSimNeverCreated_" + Guid.NewGuid().ToString("N"));
            var opts = new InstallOptions { InstallDirectory = nonExistentDir };

            // Full 5-step install (missing .NET) -> completes without creating real files
            var updates = new List<InstallProgressUpdate>();
            var progress = new SyncProgress<InstallProgressUpdate>(u => updates.Add(u));
            var fullOutcome = await sim.SimulateInstallAsync(SimulationScenario.MissingDotNet, opts, manifest, 100.0, progress);
            Assert.True(fullOutcome.Succeeded);
            Assert.False(fullOutcome.RebootRecommended);
            Assert.False(Directory.Exists(nonExistentDir));
            Assert.Contains(updates, u => u.Step == BootstrapStepId.InstallDotNetRuntime && u.StepState == StepVisualState.Completed);

            // FreshReady skips .NET runtime step
            updates.Clear();
            var freshOutcome = await sim.SimulateInstallAsync(SimulationScenario.FreshReady, opts, manifest, 100.0, progress);
            Assert.True(freshOutcome.Succeeded);
            Assert.Contains(updates, u => u.Step == BootstrapStepId.InstallDotNetRuntime && u.StepState == StepVisualState.Skipped);

            // Reboot recommended
            var rebootOutcome = await sim.SimulateInstallAsync(SimulationScenario.RuntimeNeedsReboot, opts, manifest, 100.0);
            Assert.True(rebootOutcome.Succeeded);
            Assert.True(rebootOutcome.RebootRecommended);

            // Error scenarios
            var hashErr = await sim.SimulateInstallAsync(SimulationScenario.HashMismatchError, opts, manifest, 100.0);
            Assert.False(hashErr.Succeeded);
            Assert.False(hashErr.Canceled);
            Assert.False(string.IsNullOrWhiteSpace(hashErr.ErrorMessage));

            var dotnetErr = await sim.SimulateInstallAsync(SimulationScenario.DotNetInstallError, opts, manifest, 100.0);
            Assert.False(dotnetErr.Succeeded);
            Assert.Contains("1603", dotnetErr.ErrorMessage);

            // Cancellation
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                var canceled = await sim.SimulateInstallAsync(SimulationScenario.MissingDotNet, opts, manifest, 100.0, cancellationToken: cts.Token);
                Assert.False(canceled.Succeeded);
                Assert.True(canceled.Canceled);
            }

            // Simulated uninstall
            var simUninstall = await sim.SimulateUninstallAsync(new UninstallOptions { InstallDirectory = nonExistentDir }, speedMultiplier: 100.0);
            Assert.True(simUninstall.Succeeded);
        }

        [Fact]
        public async Task InstallationService_SandboxMode_ExtractsRealZipAndSkipsSystemIntegration()
        {
            var root = Path.Combine(Path.GetTempPath(), "FishZetaSandboxTest_" + Guid.NewGuid().ToString("N"));
            var sandboxInstallDir = Path.Combine(root, "App");
            Directory.CreateDirectory(root);

            try
            {
                // Build a real in-memory ZIP containing FishZeta.exe
                byte[] zipBytes;
                using (var ms = new MemoryStream())
                {
                    using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        var exeEntry = archive.CreateEntry("FishZeta.exe");
                        using (var writer = new StreamWriter(exeEntry.Open()))
                            writer.Write("stub-exe-content");
                        var dllEntry = archive.CreateEntry("FishZeta.dll");
                        using (var writer = new StreamWriter(dllEntry.Open()))
                            writer.Write("stub-dll-content");
                    }
                    zipBytes = ms.ToArray();
                }

                string zipSha256;
                using (var sha = SHA256.Create())
                    zipSha256 = ReleaseDownloadService.BytesToHexLower(sha.ComputeHash(zipBytes));

                var manifest = new ReleaseManifest
                {
                    Version = "1.2.5",
                    BuildVersion = "26A143",
                    AssetName = "FishZeta-v1.2.5-win-x64.zip",
                    DownloadUrl = "https://127.0.0.1/FishZeta-v1.2.5-win-x64.zip",
                    Sha256 = zipSha256,
                    SizeBytes = zipBytes.Length,
                    DeploymentMode = "framework-dependent",
                    DotNetDesktopRuntimeVersion = "10.0"
                };

                using (var httpClient = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zipBytes)
                })))
                using (var downloadService = new ReleaseDownloadService(httpClient))
                {
                    var runtimeInstaller = new DotNetRuntimeInstallerService(httpClient, downloadService);
                    var installer = new InstallationService(downloadService, runtimeInstaller);

                    var steps = new List<InstallProgressUpdate>();
                    var progress = new SyncProgress<InstallProgressUpdate>(u => steps.Add(u));

                    var outcome = await installer.InstallAsync(
                        new InstallOptions
                        {
                            InstallDirectory = sandboxInstallDir,
                            CreateDesktopShortcut = true,
                            CreateStartMenuShortcut = true,
                            EnableAutoStart = true,
                            SandboxMode = true
                        },
                        manifest,
                        progress);

                    Assert.True(outcome.Succeeded);
                    Assert.True(File.Exists(Path.Combine(sandboxInstallDir, "FishZeta.exe")));
                    Assert.True(File.Exists(Path.Combine(sandboxInstallDir, "FishZeta.dll")));
                    Assert.Contains(steps, s => s.Step == BootstrapStepId.StopRunningInstances && s.StepState == StepVisualState.Skipped);
                    Assert.Contains(steps, s => s.Step == BootstrapStepId.RegisterSystemIntegration && s.StepState == StepVisualState.Skipped);

                    // Sandbox uninstall removes only the sandbox directory
                    var uninstallOutcome = await installer.UninstallAsync(new UninstallOptions
                    {
                        InstallDirectory = sandboxInstallDir,
                        KeepUserData = false,
                        SandboxMode = true
                    });

                    Assert.True(uninstallOutcome.Succeeded);
                    Assert.False(Directory.Exists(sandboxInstallDir));
                }
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void BootstrapperVersionInfo_FromAssembly_ReadsEmbeddedBuildMetadata()
        {
            var info = BootstrapperVersionInfo.FromAssembly(typeof(BootstrapperSelfUpdateService).Assembly);
            Assert.False(string.IsNullOrWhiteSpace(info.BuildVersion));
            Assert.True(info.TryGetParsedBuild(out _));
            Assert.Contains($"({info.BuildVersion})", info.FullDisplayText);
        }

        [Theory]
        [InlineData("26A160", "26A159", true)]
        [InlineData("26A159a", "26A159", true)]
        [InlineData("26A160", "26A159z", true)]
        [InlineData("26B1", "26A999", true)]
        [InlineData("26AA1", "26Z999", true)]
        [InlineData("27A1", "26Z999", true)]
        [InlineData("26A159", "26A159", false)]
        [InlineData("26A158", "26A159", false)]
        public void BootstrapperBuildVersion_ComparesOrderedTrains(string higher, string lower, bool expectedHigher)
        {
            Assert.True(BootstrapperBuildVersion.TryParse(higher, out var a));
            Assert.True(BootstrapperBuildVersion.TryParse(lower, out var b));
            Assert.Equal(expectedHigher, a > b);
        }

        [Fact]
        public void BootstrapperSelfUpdateService_IsUpdateAvailable_HandlesBuildVersionSemVerAndHashDedup()
        {
            var validHash = new string('a', 64);
            var current = new BootstrapperVersionInfo(new Version(1, 3, 5), "26A158");

            var newerBuild = new BootstrapperManifest
            {
                Version = "1.3.5",
                BuildVersion = "26A159",
                DownloadUrl = "https://example.test/FishZetaLauncher.exe",
                Sha256 = validHash,
                SizeBytes = 200_000
            };
            Assert.True(BootstrapperSelfUpdateService.IsUpdateAvailable(newerBuild, current));

            var sameBuild = new BootstrapperManifest
            {
                Version = "1.3.6",
                BuildVersion = "26A158",
                DownloadUrl = "https://example.test/FishZetaLauncher.exe",
                Sha256 = validHash,
                SizeBytes = 200_000
            };
            Assert.False(BootstrapperSelfUpdateService.IsUpdateAvailable(sameBuild, current));

            var newerSemVerLegacy = new BootstrapperManifest
            {
                Version = "1.3.6",
                BuildVersion = null,
                DownloadUrl = "https://example.test/FishZetaLauncher.exe",
                Sha256 = validHash,
                SizeBytes = 200_000
            };
            Assert.True(BootstrapperSelfUpdateService.IsUpdateAvailable(newerSemVerLegacy, current));

            var invalidUrl = new BootstrapperManifest
            {
                Version = "2.0.0",
                BuildVersion = "27A1",
                DownloadUrl = "http://example.com/FishZetaLauncher.exe",
                Sha256 = validHash,
                SizeBytes = 200_000
            };
            Assert.False(BootstrapperSelfUpdateService.IsUpdateAvailable(invalidUrl, current));

            // Self-hash deduplication: even when remote version looks newer, skip if current binary hash matches.
            var tempExe = Path.Combine(Path.GetTempPath(), "FishZetaDedupTest_" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                var content = Encoding.UTF8.GetBytes("MZ-identical-launcher-binary-payload-padding-012345678901234567890123456789");
                File.WriteAllBytes(tempExe, content);
                string fileSha;
                using (var sha = SHA256.Create())
                    fileSha = ReleaseDownloadService.BytesToHexLower(sha.ComputeHash(content));

                var sameBinaryManifest = new BootstrapperManifest
                {
                    Version = "9.9.9",
                    BuildVersion = "99Z999",
                    DownloadUrl = "https://example.test/FishZetaLauncher.exe",
                    Sha256 = fileSha,
                    SizeBytes = content.Length
                };
                Assert.False(BootstrapperSelfUpdateService.IsUpdateAvailable(sameBinaryManifest, current, tempExe));
            }
            finally
            {
                if (File.Exists(tempExe))
                    File.Delete(tempExe);
            }
        }

        [Fact]
        public void CommandLineOptions_ParsesAndRoundTripsSelfUpdateArguments()
        {
            var args = new[]
            {
                "--apply-self-update",
                "--self-update-target", @"C:\Apps\Fish Zeta\FishZetaLauncher.exe",
                "--auto-install",
                "--install-dir", @"C:\Apps\Fish Zeta",
                "--wait-pid", "9876"
            };

            var parsed = CommandLineOptions.Parse(args);
            Assert.True(parsed.IsSelfUpdateApply);
            Assert.False(parsed.IsSelfUpdateWorker);
            Assert.False(parsed.SkipSelfUpdate);
            Assert.Equal(@"C:\Apps\Fish Zeta\FishZetaLauncher.exe", parsed.SelfUpdateTargetPath);
            Assert.True(parsed.AutoInstall);
            Assert.Equal(9876, parsed.WaitPid);

            var argLine = parsed.ToArgumentString();
            Assert.Contains("--apply-self-update", argLine);
            Assert.Contains("--self-update-target", argLine);
            Assert.Contains("--auto-install", argLine);
            Assert.Contains("--wait-pid 9876", argLine);

            var worker = CommandLineOptions.Parse(new[] { "--self-update-worker" });
            Assert.True(worker.IsSelfUpdateWorker);
            Assert.True(worker.SkipSelfUpdate);
            Assert.Contains("--self-update-worker", worker.ToArgumentString());
            Assert.Contains("--skip-self-update", worker.ToArgumentString());
        }

        [Fact]
        public void BootstrapperSelfUpdateService_BuildHandoffAndPostApplyOptions_PreserveFlagsAndPreventLoops()
        {
            var original = new CommandLineOptions
            {
                AutoInstall = true,
                EnableAutoStart = true,
                CreateDesktopShortcut = false,
                InstallDirectory = @"D:\Apps\FishZeta",
                ManifestUrl = "https://example.test/update-manifest.json"
            };

            var inPlace = BootstrapperSelfUpdateService.BuildHandoffOptions(
                original,
                SelfUpdateHandoffMode.InPlaceReplace,
                @"D:\Downloads\FishZetaLauncher.exe",
                currentPid: 1111);
            Assert.True(inPlace.IsSelfUpdateApply);
            Assert.False(inPlace.IsSelfUpdateWorker);
            Assert.False(inPlace.SkipSelfUpdate);
            Assert.Equal(@"D:\Downloads\FishZetaLauncher.exe", inPlace.SelfUpdateTargetPath);
            Assert.Equal(1111, inPlace.WaitPid);
            Assert.True(inPlace.AutoInstall);
            Assert.True(inPlace.EnableAutoStart);
            Assert.False(inPlace.CreateDesktopShortcut);
            Assert.Equal(@"D:\Apps\FishZeta", inPlace.InstallDirectory);
            Assert.Equal("https://example.test/update-manifest.json", inPlace.ManifestUrl);

            var postApply = BootstrapperSelfUpdateService.BuildPostApplyRelaunchOptions(inPlace, workerPid: 2222);
            Assert.False(postApply.IsSelfUpdateApply);
            Assert.False(postApply.IsSelfUpdateWorker);
            Assert.Null(postApply.SelfUpdateTargetPath);
            Assert.True(postApply.SkipSelfUpdate);
            Assert.Equal(2222, postApply.WaitPid);
            Assert.True(postApply.AutoInstall);
            Assert.Equal(@"D:\Apps\FishZeta", postApply.InstallDirectory);

            var tempMode = BootstrapperSelfUpdateService.BuildHandoffOptions(
                original,
                SelfUpdateHandoffMode.RunFromTemp,
                @"C:\Program Files\FishZeta\FishZetaLauncher.exe",
                currentPid: 3333);
            Assert.False(tempMode.IsSelfUpdateApply);
            Assert.True(tempMode.IsSelfUpdateWorker);
            Assert.True(tempMode.SkipSelfUpdate);
            Assert.Null(tempMode.SelfUpdateTargetPath);
            Assert.Equal(3333, tempMode.WaitPid);
            Assert.True(tempMode.AutoInstall);
        }

        [Fact]
        public async Task ReleaseDownloadService_FetchManifest_DeserializesOptionalBootstrapperSection()
        {
            var pkgHash = new string('1', 64);
            var launcherHash = new string('2', 64);
            var manifestWithBootstrapper = $@"{{
                ""version"": ""1.3.7"",
                ""buildVersion"": ""26A160"",
                ""assetName"": ""FishZeta-v1.3.7-win-x64.zip"",
                ""downloadUrl"": ""https://example.test/FishZeta-v1.3.7-win-x64.zip"",
                ""sha256"": ""{pkgHash}"",
                ""sizeBytes"": 1024,
                ""bootstrapper"": {{
                    ""version"": ""1.3.7"",
                    ""buildVersion"": ""26A160"",
                    ""assetName"": ""FishZetaLauncher.exe"",
                    ""downloadUrl"": ""https://example.test/FishZetaLauncher.exe"",
                    ""sha256"": ""{launcherHash}"",
                    ""sizeBytes"": 245760
                }}
            }}";

            using (var httpClient = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(manifestWithBootstrapper, Encoding.UTF8, "application/json")
            })))
            using (var service = new ReleaseDownloadService(httpClient))
            {
                var manifest = await service.FetchManifestAsync("https://example.test/update-manifest.json");
                Assert.NotNull(manifest.Bootstrapper);
                Assert.Equal("1.3.7", manifest.Bootstrapper!.Version);
                Assert.Equal("26A160", manifest.Bootstrapper.BuildVersion);
                Assert.Equal("1.3.7 (26A160)", manifest.Bootstrapper.DisplayVersion);
                Assert.Equal("FishZetaLauncher.exe", manifest.Bootstrapper.AssetName);
                Assert.Equal("https://example.test/FishZetaLauncher.exe", manifest.Bootstrapper.DownloadUrl);
                Assert.Equal(launcherHash, manifest.Bootstrapper.Sha256);
                Assert.Equal(245760, manifest.Bootstrapper.SizeBytes);
            }
        }

        [Fact]
        public async Task BootstrapperSelfUpdateService_DownloadAndVerify_ValidatesHashAndPeHeader()
        {
            var pePayload = new byte[128];
            pePayload[0] = (byte)'M';
            pePayload[1] = (byte)'Z';
            for (var i = 2; i < pePayload.Length; i++)
                pePayload[i] = (byte)(i & 0xFF);

            var nonPePayload = Encoding.UTF8.GetBytes("<html><body>Not an executable payload padding 012345678901234567890123456789</body></html>");

            string peSha;
            string nonPeSha;
            using (var sha = SHA256.Create())
            {
                peSha = ReleaseDownloadService.BytesToHexLower(sha.ComputeHash(pePayload));
                nonPeSha = ReleaseDownloadService.BytesToHexLower(sha.ComputeHash(nonPePayload));
            }

            using (var httpClient = new HttpClient(new StubHttpHandler(req =>
            {
                var bytes = req.RequestUri!.AbsolutePath.EndsWith("bad.exe", StringComparison.Ordinal)
                    ? nonPePayload
                    : pePayload;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                };
            })))
            using (var downloadService = new ReleaseDownloadService(httpClient))
            {
                var selfUpdate = new BootstrapperSelfUpdateService(
                    downloadService,
                    new BootstrapperVersionInfo(new Version(1, 0, 0), "26A100"));

                var validManifest = new BootstrapperManifest
                {
                    Version = "1.3.7",
                    BuildVersion = "26A160",
                    DownloadUrl = "https://example.test/FishZetaLauncher.exe",
                    Sha256 = peSha,
                    SizeBytes = pePayload.Length
                };

                var downloadedPath = await selfUpdate.DownloadAndVerifyAsync(validManifest);
                try
                {
                    Assert.True(File.Exists(downloadedPath));
                    Assert.True(BootstrapperSelfUpdateService.IsRunningFromSelfUpdateTempDir(downloadedPath));
                    Assert.Equal(pePayload, File.ReadAllBytes(downloadedPath));
                }
                finally
                {
                    var tempDir = Path.GetDirectoryName(downloadedPath);
                    BootstrapperSelfUpdateService.TryCleanupTempDirForExe(downloadedPath);
                    Assert.False(Directory.Exists(tempDir));
                }

                // Non-PE payload must be rejected even with matching SHA-256
                var nonPeManifest = new BootstrapperManifest
                {
                    Version = "1.3.7",
                    BuildVersion = "26A160",
                    DownloadUrl = "https://example.test/bad.exe",
                    Sha256 = nonPeSha,
                    SizeBytes = nonPePayload.Length
                };
                await Assert.ThrowsAsync<InvalidDataException>(() => selfUpdate.DownloadAndVerifyAsync(nonPeManifest));

                // Hash mismatch must be rejected
                var wrongHashManifest = new BootstrapperManifest
                {
                    Version = "1.3.7",
                    BuildVersion = "26A160",
                    DownloadUrl = "https://example.test/FishZetaLauncher.exe",
                    Sha256 = new string('f', 64),
                    SizeBytes = pePayload.Length
                };
                await Assert.ThrowsAsync<InvalidDataException>(() => selfUpdate.DownloadAndVerifyAsync(wrongHashManifest));
            }
        }

        [Fact]
        public void BootstrapperSelfUpdateService_TryReplaceExecutableWithRetry_ReplacesReadOnlyTargetAndRejectsUnsafeTargets()
        {
            var root = Path.Combine(Path.GetTempPath(), "FishZetaSelfReplaceTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            try
            {
                var sourceExe = Path.Combine(root, "new.exe");
                var targetExe = Path.Combine(root, "FishZetaLauncher.exe");
                var nonExeTarget = Path.Combine(root, "readme.txt");

                File.WriteAllText(sourceExe, "MZ-new-version-payload");
                File.WriteAllText(targetExe, "MZ-old-version-payload");
                File.WriteAllText(nonExeTarget, "not-an-exe");
                File.SetAttributes(targetExe, FileAttributes.ReadOnly);

                // Unsafe targets rejected
                Assert.False(BootstrapperSelfUpdateService.TryReplaceExecutableWithRetry(sourceExe, nonExeTarget, maxAttempts: 1, retryDelayMs: 20));
                Assert.False(BootstrapperSelfUpdateService.TryReplaceExecutableWithRetry(sourceExe, sourceExe, maxAttempts: 1, retryDelayMs: 20));
                Assert.False(BootstrapperSelfUpdateService.TryReplaceExecutableWithRetry(sourceExe, "relative.exe", maxAttempts: 1, retryDelayMs: 20));
                Assert.False(BootstrapperSelfUpdateService.TryReplaceExecutableWithRetry(sourceExe, Path.Combine(root, "missing.exe"), maxAttempts: 1, retryDelayMs: 20));

                // Valid replacement succeeds even when target was read-only and leaves no staging residue
                var replaced = BootstrapperSelfUpdateService.TryReplaceExecutableWithRetry(sourceExe, targetExe, maxAttempts: 3, retryDelayMs: 20);
                Assert.True(replaced);
                Assert.Equal("MZ-new-version-payload", File.ReadAllText(targetExe));
                Assert.Empty(Directory.GetFiles(root, "*.updating.*"));
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    foreach (var f in Directory.GetFiles(root))
                    {
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    }
                    Directory.Delete(root, recursive: true);
                }
            }
        }

        [Fact]
        public async Task SimulationService_SelfUpdateScenario_ReportsProgressWithoutSideEffects()
        {
            Assert.True(SimulationScenarios.TryParse("self-update", out var parsed));
            Assert.Equal(SimulationScenario.BootstrapperSelfUpdate, parsed);

            var sim = new SimulationService();
            var manifest = await sim.FetchSimulatedManifestAsync(SimulationScenario.BootstrapperSelfUpdate, speedMultiplier: 100.0);
            Assert.NotNull(manifest.Bootstrapper);
            Assert.True(BootstrapperSelfUpdateService.IsValidManifest(manifest.Bootstrapper));

            var reports = new List<(string Title, string Subtitle, double? Pct, bool Indet)>();
            await sim.SimulateSelfUpdateAsync(
                manifest.Bootstrapper!,
                speedMultiplier: 100.0,
                reportStatus: (t, s, p, i) => reports.Add((t, s, p, i)));

            Assert.True(reports.Count >= 10);
            Assert.Contains(reports, r => r.Pct.HasValue && r.Pct.Value >= 100.0 && !r.Indet);
            Assert.Equal(BootstrapStrings.StartupSelfUpdateRestarting, reports.Last().Subtitle);
        }

        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> _callback;
            public SyncProgress(Action<T> callback) => _callback = callback;
            public void Report(T value) => _callback(value);
        }

        private sealed class StubHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = _responder(request);
                response.RequestMessage = request;
                return Task.FromResult(response);
            }
        }
    }
}
