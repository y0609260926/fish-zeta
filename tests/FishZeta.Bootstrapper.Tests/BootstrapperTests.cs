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
