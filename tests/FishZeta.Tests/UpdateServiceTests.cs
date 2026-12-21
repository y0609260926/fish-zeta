using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FishZeta.Models;
using FishZeta.Services;
using Xunit;

namespace FishZeta.Tests;

public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData("1.0.1", "1.0.0", true)]
    [InlineData("v1.10.0", "1.2.0", true)]
    [InlineData("1.2.0-beta.1", "1.1.9", true)]
    [InlineData("1.0.0", "1.0.0.0", false)]
    [InlineData("v1.0.0", "1.0.0", false)]
    [InlineData("0.9.9", "1.0.0", false)]
    [InlineData("not-a-version", "1.0.0", false)]
    public void IsNewerVersion_ComparesNormalizedSemVer(string remote, string current, bool expected)
    {
        var currentVer = Version.Parse(current);
        Assert.Equal(expected, UpdateService.IsNewerVersion(remote, currentVer));
    }

    [Theory]
    [InlineData("26A103", "26A102", true)]
    [InlineData("26A102a", "26A102", true)]
    [InlineData("26A102b", "26A102a", true)]
    [InlineData("26A103", "26A102z", true)]
    [InlineData("26A100", "26A99", true)]
    [InlineData("26B1", "26A999", true)]
    [InlineData("26AA1", "26Z999", true)]
    [InlineData("27A1", "26Z999", true)]
    [InlineData("26A102", "26A102", false)]
    [InlineData("26A101", "26A102", false)]
    public void AppleBuildVersion_ComparesOrderedFirmwareTrains(string higher, string lower, bool expectedHigher)
    {
        Assert.True(AppleBuildVersion.TryParse(higher, out var a));
        Assert.True(AppleBuildVersion.TryParse(lower, out var b));
        Assert.Equal(expectedHigher, a > b);
    }

    [Fact]
    public void AppleBuildVersion_NormalizesCaseAndRejectsInvalidFormats()
    {
        Assert.True(AppleBuildVersion.TryParse("26a102A", out var parsed));
        Assert.Equal("26A102a", parsed.ToString());
        Assert.False(AppleBuildVersion.TryParse("1.0.2", out _));
        Assert.False(AppleBuildVersion.TryParse("26A", out _));
        Assert.False(AppleBuildVersion.TryParse("", out _));
    }

    [Theory]
    [InlineData("1.0.2", "26A103", "1.0.2", "26A102", true)]  // Same display version hotfix build
    [InlineData("1.0.1", "26A105", "1.0.2", "26A102", true)]  // Strictly build-driven even if display lower
    [InlineData("1.0.3", "26A101", "1.0.2", "26A102", false)] // Strictly build-driven even if display higher
    [InlineData("1.0.2", "26A102", "1.0.2", "26A102", false)] // Identical build
    [InlineData("1.0.3", null, "1.0.2", "26A102", true)]      // Legacy manifest fallback to SemVer
    [InlineData("1.0.2", null, "1.0.2", "26A102", false)]     // Legacy manifest same version
    public void IsUpdateAvailable_UsesInternalBuildFirstAndFallsBackToSemVer(
        string remoteVer,
        string? remoteBuild,
        string localVer,
        string? localBuild,
        bool expected)
    {
        var manifest = new UpdateManifest { Version = remoteVer, BuildVersion = remoteBuild };
        var current = new AppVersionInfo(Version.Parse(localVer), localBuild);
        Assert.Equal(expected, UpdateService.IsUpdateAvailable(manifest, current));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_DetectsSameDisplayVersionHotfixByBuildNumber()
    {
        var manifest = new UpdateManifest
        {
            Version = "1.0.2",
            BuildVersion = "26A103",
            ReleaseNotes = "- Hotfix build",
            ReleasePageUrl = "https://github.com/y0609260926/fish-zeta/releases/tag/v1.0.2",
            AssetName = "FishZeta-v1.0.2-win-x64.zip",
            DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.0.2/FishZeta-v1.0.2-win-x64.zip",
            Sha256 = new string('c', 64),
            SizeBytes = 2048
        };

        using var http = CreateMockHttpClient(_ => JsonResponse(manifest));
        using var service = new UpdateService(http, new Version(1, 0, 2), currentBuildVersion: "26A102");

        var result = await service.CheckForUpdatesAsync(isManual: true);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.0.2 (26A103)", result.Manifest!.DisplayVersionWithBuild);
        Assert.Equal("1.0.2 (26A102)", service.CurrentVersionInfo.FullDisplayText);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_IgnoresBootstrapperSectionInManifest()
    {
        var json = $$"""
        {
          "version": "1.3.7",
          "buildVersion": "26A160",
          "releaseNotes": "- Includes bootstrapper metadata",
          "assetName": "FishZeta-v1.3.7-win-x64.zip",
          "downloadUrl": "https://github.com/y0609260926/fish-zeta/releases/download/v1.3.7/FishZeta-v1.3.7-win-x64.zip",
          "sha256": "{{new string('c', 64)}}",
          "sizeBytes": 4096,
          "bootstrapper": {
            "version": "1.3.7",
            "buildVersion": "26A160",
            "assetName": "FishZetaLauncher.exe",
            "downloadUrl": "https://github.com/y0609260926/fish-zeta/releases/download/v1.3.7/FishZetaLauncher.exe",
            "sha256": "{{new string('d', 64)}}",
            "sizeBytes": 245760
          }
        }
        """;

        using var http = CreateMockHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var service = new UpdateService(http, new Version(1, 3, 6), currentBuildVersion: "26A159");

        var result = await service.CheckForUpdatesAsync(isManual: true);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.3.7 (26A160)", result.Manifest!.DisplayVersionWithBuild);
    }

    [Fact]
    public void AppVersionInfo_FromAssembly_ReadsEmbeddedAppleBuildVersion()
    {
        var info = AppVersionInfo.FromAssembly(typeof(UpdateService).Assembly);
        Assert.False(string.IsNullOrWhiteSpace(info.BuildVersion));
        Assert.True(info.TryGetParsedBuild(out _));
        Assert.Contains($"({info.BuildVersion})", info.FullDisplayText);
    }

    [Theory]
    [InlineData("https://github.com/y0609260926/fish-zeta/releases/latest/download/update-manifest.json", true)]
    [InlineData("http://127.0.0.1:8000/update-manifest.json", true)]
    [InlineData("http://localhost:8080/update-manifest.json", true)]
    [InlineData("http://example.com/update-manifest.json", false)]
    [InlineData("file:///C:/update-manifest.json", false)]
    [InlineData("", false)]
    public void IsAllowedUpdateUri_EnforcesHttpsOrLoopback(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedUpdateUri(url, out _));
    }

    [Fact]
    public void ShouldRunAutoCheck_RespectsToggleAnd24HourCooldown()
    {
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        Assert.False(UpdateService.ShouldRunAutoCheck(false, null, now));
        Assert.True(UpdateService.ShouldRunAutoCheck(true, null, now));
        Assert.False(UpdateService.ShouldRunAutoCheck(true, now.AddHours(-23), now));
        Assert.True(UpdateService.ShouldRunAutoCheck(true, now.AddHours(-24), now));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_DetectsNewerVersion()
    {
        var manifest = new UpdateManifest
        {
            Version = "1.2.0",
            ReleaseNotes = "- New feature",
            ReleasePageUrl = "https://github.com/y0609260926/fish-zeta/releases/tag/v1.2.0",
            AssetName = "FishZeta-v1.2.0-win-x64.zip",
            DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.2.0/FishZeta-v1.2.0-win-x64.zip",
            Sha256 = new string('a', 64),
            SizeBytes = 1024
        };

        using var http = CreateMockHttpClient(_ => JsonResponse(manifest));
        using var service = new UpdateService(http, new Version(1, 0, 0));

        var result = await service.CheckForUpdatesAsync(isManual: true);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal("1.2.0", result.Manifest!.Version);
        Assert.Equal(UpdateStage.UpdateAvailable, service.CurrentState.Stage);
        Assert.True(service.HasAvailableUpdate);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReturnsUpToDate_WhenSameVersion()
    {
        var manifest = new UpdateManifest
        {
            Version = "1.0.0",
            AssetName = "FishZeta-v1.0.0-win-x64.zip",
            DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.0.0/FishZeta-v1.0.0-win-x64.zip",
            Sha256 = new string('b', 64),
            SizeBytes = 1024
        };

        using var http = CreateMockHttpClient(_ => JsonResponse(manifest));
        using var service = new UpdateService(http, new Version(1, 0, 0, 0));

        var result = await service.CheckForUpdatesAsync(isManual: true);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(UpdateStage.UpToDate, service.CurrentState.Stage);
        Assert.False(service.HasAvailableUpdate);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_SilentNetworkFailure_KeepsStateIdle()
    {
        using var http = CreateMockHttpClient(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var service = new UpdateService(http, new Version(1, 0, 0));

        var result = await service.CheckForUpdatesAsync(isManual: false);

        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(UpdateStage.Idle, service.CurrentState.Stage);
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_ValidZipAndMatchingHash_StagesSuccessfully()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var zipBytes = CreateZipBytes(
                ("FishZeta.exe", "new-exe-payload"),
                ("subdir/data.txt", "nested-content"));
            var expectedSha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

            var manifest = new UpdateManifest
            {
                Version = "1.1.0",
                AssetName = "FishZeta-v1.1.0-win-x64.zip",
                DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.1.0/FishZeta-v1.1.0-win-x64.zip",
                Sha256 = expectedSha256,
                SizeBytes = zipBytes.Length
            };

            using var http = CreateMockHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            });

            var updatesDir = Path.Combine(tempRoot, "Updates");
            var appDir = Path.Combine(tempRoot, "App");
            using var service = new UpdateService(http, new Version(1, 0, 0), updatesDir, appDir);

            var stageResult = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.True(stageResult.Success);
            Assert.NotNull(stageResult.Prepared);
            Assert.True(File.Exists(stageResult.Prepared!.UpdaterExecutablePath));
            Assert.Equal("nested-content", File.ReadAllText(Path.Combine(stageResult.Prepared.StagingDirectory, "subdir", "data.txt")));
            Assert.Equal(UpdateStage.ReadyToInstall, service.CurrentState.Stage);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_HashMismatch_RejectsAndDeletesDownload()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var zipBytes = CreateZipBytes(("FishZeta.exe", "tampered-payload"));
            var manifest = new UpdateManifest
            {
                Version = "1.1.0",
                AssetName = "FishZeta-v1.1.0-win-x64.zip",
                DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.1.0/FishZeta-v1.1.0-win-x64.zip",
                Sha256 = new string('0', 64),
                SizeBytes = zipBytes.Length
            };

            using var http = CreateMockHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            });

            var updatesDir = Path.Combine(tempRoot, "Updates");
            using var service = new UpdateService(http, new Version(1, 0, 0), updatesDir, tempRoot);

            var stageResult = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.False(stageResult.Success);
            Assert.Equal(UpdateStage.Error, service.CurrentState.Stage);
            Assert.Empty(Directory.GetFiles(updatesDir));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_ZipSlipEntry_IsBlocked()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var zipBytes = CreateZipBytes(
                ("FishZeta.exe", "ok"),
                ("../../escaped.txt", "malicious"));
            var expectedSha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

            var manifest = new UpdateManifest
            {
                Version = "1.1.0",
                AssetName = "FishZeta-v1.1.0-win-x64.zip",
                DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.1.0/FishZeta-v1.1.0-win-x64.zip",
                Sha256 = expectedSha256,
                SizeBytes = zipBytes.Length
            };

            using var http = CreateMockHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            });

            var updatesDir = Path.Combine(tempRoot, "Updates");
            using var service = new UpdateService(http, new Version(1, 0, 0), updatesDir, tempRoot);

            var stageResult = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.False(stageResult.Success);
            Assert.False(File.Exists(Path.Combine(tempRoot, "escaped.txt")));
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UpdateApplierService_ReplacesFilesAndCleansBackup()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var sourceDir = Path.Combine(tempRoot, "staging");
            var targetDir = Path.Combine(tempRoot, "app");
            var backupRoot = Path.Combine(tempRoot, "backups");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(targetDir);

            File.WriteAllText(Path.Combine(targetDir, "FishZeta.exe"), "old-exe");
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.dll"), "old-dll");

            File.WriteAllText(Path.Combine(sourceDir, "FishZeta.exe"), "new-exe");
            File.WriteAllText(Path.Combine(sourceDir, "FishZeta.dll"), "new-dll");
            File.WriteAllText(Path.Combine(sourceDir, "new-module.dll"), "added-dll");

            var result = UpdateApplierService.Run(
                parentPid: 0,
                sourceDir: sourceDir,
                targetDir: targetDir,
                relaunchApp: false,
                backupRootDir: backupRoot);

            Assert.True(result.Success);
            Assert.False(result.RolledBack);
            Assert.Equal(3, result.FilesCopied);
            Assert.Equal("new-exe", File.ReadAllText(Path.Combine(targetDir, "FishZeta.exe")));
            Assert.Equal("new-dll", File.ReadAllText(Path.Combine(targetDir, "FishZeta.dll")));
            Assert.Equal("added-dll", File.ReadAllText(Path.Combine(targetDir, "new-module.dll")));
            Assert.Empty(Directory.GetDirectories(backupRoot));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UpdateApplierService_LockedTargetFile_RollsBackPreviouslyCopiedFiles()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var sourceDir = Path.Combine(tempRoot, "staging");
            var targetDir = Path.Combine(tempRoot, "app");
            var backupRoot = Path.Combine(tempRoot, "backups");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(targetDir);

            File.WriteAllText(Path.Combine(targetDir, "a.dll"), "original-a");
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.exe"), "original-exe");
            File.WriteAllText(Path.Combine(targetDir, "z_locked.dll"), "original-locked");

            File.WriteAllText(Path.Combine(sourceDir, "a.dll"), "updated-a");
            File.WriteAllText(Path.Combine(sourceDir, "added.dll"), "brand-new");
            File.WriteAllText(Path.Combine(sourceDir, "FishZeta.exe"), "updated-exe");
            File.WriteAllText(Path.Combine(sourceDir, "z_locked.dll"), "updated-locked");

            UpdateApplyResult result;
            using (var lockStream = new FileStream(
                Path.Combine(targetDir, "z_locked.dll"),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None))
            {
                result = UpdateApplierService.Run(
                    parentPid: 0,
                    sourceDir: sourceDir,
                    targetDir: targetDir,
                    relaunchApp: false,
                    backupRootDir: backupRoot,
                    maxCopyAttempts: 2,
                    retryDelayMs: 25);
            }

            Assert.False(result.Success);
            Assert.True(result.RolledBack);
            Assert.Equal("original-a", File.ReadAllText(Path.Combine(targetDir, "a.dll")));
            Assert.Equal("original-exe", File.ReadAllText(Path.Combine(targetDir, "FishZeta.exe")));
            Assert.Equal("original-locked", File.ReadAllText(Path.Combine(targetDir, "z_locked.dll")));
            Assert.False(File.Exists(Path.Combine(targetDir, "added.dll")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void CliCommandService_ParsesApplyUpdateArguments()
    {
        var outcome = CliCommandService.Parse([
            "--apply-update",
            "--pid", "4321",
            "--source", @"C:\Temp\staging",
            "--target", @"D:\Apps\FishZeta",
            "--delta",
            "--delete-list", @"C:\Temp\delete-123.txt"
        ]);

        Assert.Equal(CliMode.ApplyUpdate, outcome.Mode);
        Assert.Equal(4321, outcome.ParentPid);
        Assert.Equal(@"C:\Temp\staging", outcome.UpdateSourceDir);
        Assert.Equal(@"D:\Apps\FishZeta", outcome.UpdateTargetDir);
        Assert.True(outcome.UpdateIsDelta);
        Assert.Equal(@"C:\Temp\delete-123.txt", outcome.UpdateDeleteListPath);
    }

    [Fact]
    public void FindMatchingPatch_MatchesCurrentBuildOutOfRecentThreePatches()
    {
        var manifest = new UpdateManifest
        {
            Version = "1.0.5",
            BuildVersion = "26A107",
            Patches =
            [
                new UpdatePatchManifest { FromBuildVersion = "26A104", DownloadUrl = "https://example.com/p4.zip", Sha256 = new string('a', 64) },
                new UpdatePatchManifest { FromBuildVersion = "26A105", DownloadUrl = "https://example.com/p5.zip", Sha256 = new string('b', 64) },
                new UpdatePatchManifest { FromBuildVersion = "26A106", DownloadUrl = "https://example.com/p6.zip", Sha256 = new string('c', 64) }
            ]
        };

        var matched = UpdateService.FindMatchingPatch(manifest, new AppVersionInfo(new Version(1, 0, 3), "26A105"));
        Assert.NotNull(matched);
        Assert.Equal("https://example.com/p5.zip", matched!.DownloadUrl);

        var unmatched = UpdateService.FindMatchingPatch(manifest, new AppVersionInfo(new Version(1, 0, 1), "26A101"));
        Assert.Null(unmatched);
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_MatchingDeltaPatch_DownloadsOnlyPatchAndAssemblesRunner()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var appDir = Path.Combine(tempRoot, "App");
            var updatesDir = Path.Combine(tempRoot, "Updates");
            Directory.CreateDirectory(appDir);
            File.WriteAllText(Path.Combine(appDir, "FishZeta.exe"), "old-exe");
            File.WriteAllText(Path.Combine(appDir, "coreclr.dll"), "untouched-runtime");
            File.WriteAllText(Path.Combine(appDir, "obsolete.dll"), "to-be-deleted");

            var patchBytes = CreateZipBytes(("FishZeta.dll", "patched-app-dll"));
            var patchSha = Convert.ToHexString(SHA256.HashData(patchBytes)).ToLowerInvariant();
            var fullRequested = false;

            var manifest = new UpdateManifest
            {
                Version = "1.0.5",
                BuildVersion = "26A106",
                AssetName = "FishZeta-v1.0.5-win-x64.zip",
                DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.0.5/FishZeta-v1.0.5-win-x64.zip",
                Sha256 = new string('f', 64),
                SizeBytes = 80_000_000,
                Patches =
                [
                    new UpdatePatchManifest
                    {
                        FromVersion = "1.0.4",
                        FromBuildVersion = "26A105",
                        AssetName = "FishZeta-patch-26A105-to-26A106.zip",
                        DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.0.5/FishZeta-patch-26A105-to-26A106.zip",
                        Sha256 = patchSha,
                        SizeBytes = patchBytes.Length,
                        DeletedFiles = ["obsolete.dll"]
                    }
                ]
            };

            using var http = CreateMockHttpClient(req =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("-patch-"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(patchBytes) };

                fullRequested = true;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            });

            using var service = new UpdateService(http, new Version(1, 0, 4), updatesDir, appDir, currentBuildVersion: "26A105");
            var result = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.True(result.Success);
            Assert.False(fullRequested);
            Assert.NotNull(result.Prepared);
            Assert.True(result.Prepared!.IsDeltaPatch);
            Assert.True(File.Exists(result.Prepared.UpdaterExecutablePath));
            Assert.NotNull(result.Prepared.DeleteListPath);
            Assert.True(File.Exists(result.Prepared.DeleteListPath!));

            var runnerDir = Path.GetDirectoryName(result.Prepared.UpdaterExecutablePath)!;
            Assert.Equal("untouched-runtime", File.ReadAllText(Path.Combine(runnerDir, "coreclr.dll")));
            Assert.Equal("patched-app-dll", File.ReadAllText(Path.Combine(runnerDir, "FishZeta.dll")));
            Assert.False(File.Exists(Path.Combine(runnerDir, "obsolete.dll")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_DeltaPatchFails_FallsBackToFullPackage()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var appDir = Path.Combine(tempRoot, "App");
            var updatesDir = Path.Combine(tempRoot, "Updates");
            Directory.CreateDirectory(appDir);

            var fullBytes = CreateZipBytes(("FishZeta.exe", "full-new-exe"), ("FishZeta.dll", "full-new-dll"));
            var fullSha = Convert.ToHexString(SHA256.HashData(fullBytes)).ToLowerInvariant();

            var manifest = new UpdateManifest
            {
                Version = "1.0.5",
                BuildVersion = "26A106",
                AssetName = "FishZeta-v1.0.5-win-x64.zip",
                DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.0.5/FishZeta-v1.0.5-win-x64.zip",
                Sha256 = fullSha,
                SizeBytes = fullBytes.Length,
                Patches =
                [
                    new UpdatePatchManifest
                    {
                        FromVersion = "1.0.4",
                        FromBuildVersion = "26A105",
                        AssetName = "FishZeta-patch-26A105-to-26A106.zip",
                        DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.0.5/FishZeta-patch-26A105-to-26A106.zip",
                        Sha256 = new string('1', 64),
                        SizeBytes = 512
                    }
                ]
            };

            using var http = CreateMockHttpClient(req =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("-patch-"))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fullBytes) };
            });

            using var service = new UpdateService(http, new Version(1, 0, 4), updatesDir, appDir, currentBuildVersion: "26A105");
            var result = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.True(result.Success);
            Assert.NotNull(result.Prepared);
            Assert.False(result.Prepared!.IsDeltaPatch);
            Assert.Equal("full-new-exe", File.ReadAllText(result.Prepared.UpdaterExecutablePath));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UpdateApplierService_DeltaMode_AppliesChangesDeletesObsoleteAndRollsBackOnFailure()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var patchDir = Path.Combine(tempRoot, "patch");
            var targetDir = Path.Combine(tempRoot, "app");
            var backupRoot = Path.Combine(tempRoot, "backups");
            var deleteListPath = Path.Combine(tempRoot, "delete.txt");
            Directory.CreateDirectory(patchDir);
            Directory.CreateDirectory(targetDir);

            File.WriteAllText(Path.Combine(targetDir, "coreclr.dll"), "runtime-untouched");
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.dll"), "old-dll");
            File.WriteAllText(Path.Combine(targetDir, "obsolete.dll"), "old-obsolete");
            File.WriteAllText(Path.Combine(patchDir, "FishZeta.dll"), "new-dll");
            File.WriteAllText(deleteListPath, "obsolete.dll\n");

            // 1. Success path
            var ok = UpdateApplierService.Run(
                parentPid: 0,
                sourceDir: patchDir,
                targetDir: targetDir,
                relaunchApp: false,
                backupRootDir: backupRoot,
                isDeltaPatch: true,
                deleteListPath: deleteListPath);

            Assert.True(ok.Success);
            Assert.Equal(1, ok.FilesCopied);
            Assert.Equal(1, ok.FilesDeleted);
            Assert.Equal("runtime-untouched", File.ReadAllText(Path.Combine(targetDir, "coreclr.dll")));
            Assert.Equal("new-dll", File.ReadAllText(Path.Combine(targetDir, "FishZeta.dll")));
            Assert.False(File.Exists(Path.Combine(targetDir, "obsolete.dll")));

            // 2. Rollback path: restore obsolete file when a subsequent file copy fails
            File.WriteAllText(Path.Combine(targetDir, "obsolete.dll"), "must-restore");
            File.WriteAllText(Path.Combine(targetDir, "z_locked.dll"), "original-locked");
            File.WriteAllText(Path.Combine(patchDir, "z_locked.dll"), "updated-locked");

            UpdateApplyResult failed;
            using (var lockStream = new FileStream(Path.Combine(targetDir, "z_locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                failed = UpdateApplierService.Run(
                    parentPid: 0,
                    sourceDir: patchDir,
                    targetDir: targetDir,
                    relaunchApp: false,
                    backupRootDir: backupRoot,
                    maxCopyAttempts: 2,
                    retryDelayMs: 20,
                    isDeltaPatch: true,
                    deleteListPath: deleteListPath);
            }

            Assert.False(failed.Success);
            Assert.True(failed.RolledBack);
            Assert.Equal("must-restore", File.ReadAllText(Path.Combine(targetDir, "obsolete.dll")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_DeltaPatchRuntimeMismatch_FallsBackToFullPackage()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var appDir = Path.Combine(tempRoot, "App");
            var updatesDir = Path.Combine(tempRoot, "Updates");
            Directory.CreateDirectory(appDir);

            // Simulate a self-contained local installation (26A143)
            File.WriteAllText(Path.Combine(appDir, "FishZeta.exe"), "old-exe");
            File.WriteAllText(Path.Combine(appDir, "coreclr.dll"), "self-contained-coreclr");
            File.WriteAllText(Path.Combine(appDir, "hostfxr.dll"), "self-contained-hostfxr");
            File.WriteAllText(
                Path.Combine(appDir, "FishZeta.runtimeconfig.json"),
                """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.15"}]}}""");
            File.WriteAllText(
                Path.Combine(appDir, "FishZeta.deps.json"),
                """{"targets":{".NETCoreApp,Version=v10.0/win-x64":{"runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.15":{"native":{"coreclr.dll":{}}}}}}""");

            // Delta patch from a framework-dependent 26A143 only replaces deps.json + app binaries, leaving self-contained runtimeconfig.json
            var patchBytes = CreateZipBytes(
                ("FishZeta.exe", "patch-exe"),
                ("FishZeta.dll", "patch-dll"),
                ("FishZeta.deps.json", """{"targets":{".NETCoreApp,Version=v10.0/win-x64":{"FishZeta/1.2.6":{}}}}"""));
            var patchSha = Convert.ToHexString(SHA256.HashData(patchBytes)).ToLowerInvariant();

            var fullBytes = CreateZipBytes(
                ("FishZeta.exe", "full-new-exe"),
                ("FishZeta.dll", "full-new-dll"),
                ("FishZeta.runtimeconfig.json", """{"runtimeOptions":{"frameworks":[{"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}]}}"""),
                ("FishZeta.deps.json", """{"targets":{".NETCoreApp,Version=v10.0/win-x64":{"FishZeta/1.2.6":{}}}}"""));
            var fullSha = Convert.ToHexString(SHA256.HashData(fullBytes)).ToLowerInvariant();

            var fullRequested = false;
            var manifest = new UpdateManifest
            {
                Version = "1.2.6",
                BuildVersion = "26A145",
                DeploymentMode = "framework-dependent",
                AssetName = "FishZeta-v1.2.6-win-x64.zip",
                DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.2.6/FishZeta-v1.2.6-win-x64.zip",
                Sha256 = fullSha,
                SizeBytes = fullBytes.Length,
                Patches =
                [
                    new UpdatePatchManifest
                    {
                        FromVersion = "1.2.5",
                        FromBuildVersion = "26A143",
                        AssetName = "FishZeta-patch-26A143-to-26A145.zip",
                        DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.2.6/FishZeta-patch-26A143-to-26A145.zip",
                        Sha256 = patchSha,
                        SizeBytes = patchBytes.Length
                    }
                ]
            };

            using var http = CreateMockHttpClient(req =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("-patch-"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(patchBytes) };

                fullRequested = true;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fullBytes) };
            });

            using var service = new UpdateService(http, new Version(1, 2, 5), updatesDir, appDir, currentBuildVersion: "26A143");
            var result = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.True(result.Success);
            Assert.True(fullRequested);
            Assert.NotNull(result.Prepared);
            Assert.False(result.Prepared!.IsDeltaPatch);
            Assert.Equal("full-new-exe", File.ReadAllText(result.Prepared.UpdaterExecutablePath));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void ValidateStagedRuntimeConsistency_RejectsFrameworkDependentWithLeftoverHostFxr()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(tempRoot, "FishZeta.runtimeconfig.json"),
                """{"runtimeOptions":{"frameworks":[{"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}]}}""");
            File.WriteAllText(Path.Combine(tempRoot, "hostfxr.dll"), "stale-hostfxr");

            Assert.Throws<InvalidDataException>(() => UpdateService.ValidateStagedRuntimeConsistency(tempRoot));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UpdateApplierService_FullUpdateFromSelfContainedToFrameworkDependent_PrunesStaleRuntimeAndPreservesLauncher()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var sourceDir = Path.Combine(tempRoot, "staged-full");
            var targetDir = Path.Combine(tempRoot, "app");
            var backupRoot = Path.Combine(tempRoot, "backups");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(targetDir);
            Directory.CreateDirectory(Path.Combine(targetDir, "stale-lang"));

            // Existing self-contained target directory + bootstrapper launcher
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.exe"), "old-exe");
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.dll"), "old-dll");
            File.WriteAllText(Path.Combine(targetDir, "hostfxr.dll"), "old-hostfxr");
            File.WriteAllText(Path.Combine(targetDir, "coreclr.dll"), "old-coreclr");
            File.WriteAllText(Path.Combine(targetDir, "stale-lang", "System.Runtime.resources.dll"), "old-res");
            File.WriteAllText(Path.Combine(targetDir, "FishZetaLauncher.exe"), "keep-launcher");
            File.WriteAllText(
                Path.Combine(targetDir, "FishZeta.runtimeconfig.json"),
                """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.15"}]}}""");

            // New framework-dependent full package
            File.WriteAllText(Path.Combine(sourceDir, "FishZeta.exe"), "new-fd-exe");
            File.WriteAllText(Path.Combine(sourceDir, "FishZeta.dll"), "new-fd-dll");
            File.WriteAllText(
                Path.Combine(sourceDir, "FishZeta.runtimeconfig.json"),
                """{"runtimeOptions":{"frameworks":[{"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}]}}""");

            var result = UpdateApplierService.Run(
                parentPid: 0,
                sourceDir: sourceDir,
                targetDir: targetDir,
                relaunchApp: false,
                backupRootDir: backupRoot,
                isDeltaPatch: false);

            Assert.True(result.Success);
            Assert.Equal(3, result.FilesCopied);
            Assert.Equal(3, result.FilesDeleted);
            Assert.Equal("new-fd-exe", File.ReadAllText(Path.Combine(targetDir, "FishZeta.exe")));
            Assert.Equal("keep-launcher", File.ReadAllText(Path.Combine(targetDir, "FishZetaLauncher.exe")));
            Assert.False(File.Exists(Path.Combine(targetDir, "hostfxr.dll")));
            Assert.False(File.Exists(Path.Combine(targetDir, "coreclr.dll")));
            Assert.False(Directory.Exists(Path.Combine(targetDir, "stale-lang")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void CleanupOldUpdateArtifacts_RemovesStagingBackupsAndArchives()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var updatesDir = Path.Combine(tempRoot, "Updates");
            Directory.CreateDirectory(Path.Combine(updatesDir, "staging-1.0.1-abc"));
            Directory.CreateDirectory(Path.Combine(updatesDir, "backup-20261205-xyz"));
            File.WriteAllText(Path.Combine(updatesDir, "FishZeta-v1.0.1-win-x64.zip"), "zip");
            File.WriteAllText(Path.Combine(updatesDir, "temp.download"), "part");

            using var service = new UpdateService(updatesRootDir: updatesDir, appBaseDir: tempRoot);
            service.CleanupOldUpdateArtifacts();

            Assert.Empty(Directory.GetDirectories(updatesDir));
            Assert.Empty(Directory.GetFiles(updatesDir));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void IsRuntimeAssemblyLoadFailure_DetectsMissingRuntimeAssemblyButNotRegularFiles()
    {
        var assemblyMissing = new FileNotFoundException(
            "Could not load file or assembly 'System.IO.Compression, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089'.",
            "System.IO.Compression, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
        var wrappedAssemblyMissing = new InvalidOperationException("wrapper", assemblyMissing);
        var fileLoad = new FileLoadException("Failed to load assembly");
        var regularMissing = new FileNotFoundException("Missing exe", @"C:\App\FishZeta.exe");

        Assert.True(UpdateService.IsRuntimeAssemblyLoadFailure(assemblyMissing));
        Assert.True(UpdateService.IsRuntimeAssemblyLoadFailure(wrappedAssemblyMissing));
        Assert.True(UpdateService.IsRuntimeAssemblyLoadFailure(fileLoad));
        Assert.False(UpdateService.IsRuntimeAssemblyLoadFailure(regularMissing));
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_ReturnsRestartPromptWithoutFullFallbackOnRuntimeAssemblyLoadFailure()
    {
        var manifest = new UpdateManifest
        {
            Version = "1.2.8",
            BuildVersion = "26A148",
            AssetName = "FishZeta-v1.2.8-win-x64.zip",
            DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.2.8/FishZeta-v1.2.8-win-x64.zip",
            Sha256 = new string('a', 64),
            SizeBytes = 1024,
            Patches =
            [
                new UpdatePatchManifest
                {
                    FromBuildVersion = "26A146",
                    AssetName = "FishZeta-patch-26A146-to-26A148.zip",
                    DownloadUrl = "https://github.com/y0609260926/fish-zeta/releases/download/v1.2.8/FishZeta-patch-26A146-to-26A148.zip",
                    Sha256 = new string('b', 64),
                    SizeBytes = 512
                }
            ]
        };

        var requestCount = 0;
        using var http = CreateMockHttpClient(_ =>
        {
            requestCount++;
            throw new FileNotFoundException(
                "Could not load file or assembly 'System.IO.Compression, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089'.",
                "System.IO.Compression, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
        });

        var tempRoot = CreateTempDirectory();
        try
        {
            using var service = new UpdateService(
                http,
                new Version(1, 2, 7),
                updatesRootDir: tempRoot,
                currentBuildVersion: "26A146");

            var result = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.False(result.Success);
            Assert.Equal(1, requestCount);
            Assert.Equal(FishZeta.Resources.Strings.Update_ErrorRestartRequired, result.ErrorMessage);
            Assert.Equal(UpdateStage.Error, service.CurrentState.Stage);
            Assert.Equal(FishZeta.Resources.Strings.Update_ErrorRestartRequired, service.CurrentState.ErrorMessage);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void FormatUpdateErrorMessage_MapsSpecificExceptionsToLocalizedMessages()
    {
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorTimeout,
            UpdateService.FormatUpdateErrorMessage(new TaskCanceledException("timed out", new TimeoutException()), isCheckOperation: true));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorTimeout,
            UpdateService.FormatUpdateErrorMessage(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut), isCheckOperation: false));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorNetworkUnavailable,
            UpdateService.FormatUpdateErrorMessage(new HttpRequestException(HttpRequestError.ConnectionError, "unreachable"), isCheckOperation: true));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorTlsFailed,
            UpdateService.FormatUpdateErrorMessage(new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"), isCheckOperation: true));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorHttpNotFound,
            UpdateService.FormatUpdateErrorMessage(new HttpRequestException("404", null, HttpStatusCode.NotFound), isCheckOperation: true));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorHttpForbidden,
            UpdateService.FormatUpdateErrorMessage(new HttpRequestException("403", null, HttpStatusCode.Forbidden), isCheckOperation: false));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorHttpRateLimited,
            UpdateService.FormatUpdateErrorMessage(new HttpRequestException("429", null, HttpStatusCode.TooManyRequests), isCheckOperation: true));
        Assert.Equal(
            string.Format(FishZeta.Resources.Strings.Update_ErrorHttpServerFormat, 503),
            UpdateService.FormatUpdateErrorMessage(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable), isCheckOperation: true));
        Assert.Equal(
            string.Format(FishZeta.Resources.Strings.Update_ErrorHttpStatusFormat, 400),
            UpdateService.FormatUpdateErrorMessage(new HttpRequestException("400", null, HttpStatusCode.BadRequest), isCheckOperation: true));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorInvalidManifest,
            UpdateService.FormatUpdateErrorMessage(new JsonException("bad json"), isCheckOperation: true));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorInvalidPackage,
            UpdateService.FormatUpdateErrorMessage(new InvalidDataException("bad zip"), isCheckOperation: false));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorPermissionDenied,
            UpdateService.FormatUpdateErrorMessage(new UnauthorizedAccessException("denied"), isCheckOperation: false));
        Assert.Equal(
            FishZeta.Resources.Strings.Update_ErrorDiskIO,
            UpdateService.FormatUpdateErrorMessage(new IOException("disk full"), isCheckOperation: false));
        Assert.Equal(
            string.Format(FishZeta.Resources.Strings.Update_ErrorCheckFailedFormat, "unexpected"),
            UpdateService.FormatUpdateErrorMessage(new InvalidOperationException("unexpected"), isCheckOperation: true));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_HttpNotFound_ReturnsCategorizedNotFoundError()
    {
        using var http = CreateMockHttpClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var service = new UpdateService(http, new Version(1, 0, 0, 0));

        var result = await service.CheckForUpdatesAsync("https://example.com/manifest.json", isManual: true);

        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(FishZeta.Resources.Strings.Update_ErrorHttpNotFound, result.ErrorMessage);
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_TimeoutWithoutUserCancellation_ReturnsTimeoutError()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            using var http = CreateMockHttpClient(_ => throw new TaskCanceledException("HttpClient.Timeout", new TimeoutException()));
            using var service = new UpdateService(http, new Version(1, 0, 0, 0), updatesRootDir: tempRoot);

            var manifest = new UpdateManifest
            {
                Version = "1.1.0.0",
                AssetName = "FishZeta-1.1.0.zip",
                DownloadUrl = "https://example.com/FishZeta-1.1.0.zip",
                Sha256 = new string('a', 64)
            };

            var result = await service.DownloadAndStageUpdateAsync(manifest);

            Assert.False(result.Success);
            Assert.False(result.IsCanceled);
            Assert.Equal(FishZeta.Resources.Strings.Update_ErrorTimeout, result.ErrorMessage);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static HttpClient CreateMockHttpClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
        => new(new DelegateHttpMessageHandler(handler));

    private static HttpResponseMessage JsonResponse(UpdateManifest manifest)
    {
        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static byte[] CreateZipBytes(params (string EntryName, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void UpdateApplierService_FullUpdateToSelectiveSingleFile_PrunesObsoleteBundledAndSatelliteFilesOnly()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var sourceDir = Path.Combine(tempRoot, "staged-full");
            var targetDir = Path.Combine(tempRoot, "app");
            var backupRoot = Path.Combine(tempRoot, "backups");
            Directory.CreateDirectory(Path.Combine(sourceDir, "zh-Hans"));
            Directory.CreateDirectory(Path.Combine(sourceDir, "en"));
            Directory.CreateDirectory(Path.Combine(targetDir, "ja"));
            Directory.CreateDirectory(Path.Combine(targetDir, "zh-Hans"));
            Directory.CreateDirectory(Path.Combine(targetDir, "en"));

            // Existing multi-file framework-dependent install + user file + launcher
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.exe"), "old-exe");
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.dll"), "old-dll");
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(targetDir, "FishZeta.deps.json"), "{}");
            File.WriteAllText(Path.Combine(targetDir, "ja", "System.CommandLine.resources.dll"), "old-ja");
            File.WriteAllText(Path.Combine(targetDir, "zh-Hans", "FishZeta.resources.dll"), "old-zh");
            File.WriteAllText(Path.Combine(targetDir, "en", "FishZeta.resources.dll"), "old-en");
            File.WriteAllText(Path.Combine(targetDir, "FishZetaLauncher.exe"), "keep-launcher");
            File.WriteAllText(Path.Combine(targetDir, "user-note.txt"), "keep-user-file");

            // New selective single-file framework-dependent package
            File.WriteAllText(Path.Combine(sourceDir, "FishZeta.exe"), "new-bundled-exe");
            File.WriteAllText(Path.Combine(sourceDir, "zh-Hans", "FishZeta.resources.dll"), "new-zh");
            File.WriteAllText(Path.Combine(sourceDir, "en", "FishZeta.resources.dll"), "new-en");

            var result = UpdateApplierService.Run(
                parentPid: 0,
                sourceDir: sourceDir,
                targetDir: targetDir,
                relaunchApp: false,
                backupRootDir: backupRoot,
                isDeltaPatch: false);

            Assert.True(result.Success);
            Assert.Equal(3, result.FilesCopied);
            Assert.Equal(4, result.FilesDeleted);
            Assert.Equal("new-bundled-exe", File.ReadAllText(Path.Combine(targetDir, "FishZeta.exe")));
            Assert.False(File.Exists(Path.Combine(targetDir, "FishZeta.dll")));
            Assert.False(File.Exists(Path.Combine(targetDir, "FishZeta.runtimeconfig.json")));
            Assert.False(File.Exists(Path.Combine(targetDir, "FishZeta.deps.json")));
            Assert.False(Directory.Exists(Path.Combine(targetDir, "ja")));
            Assert.Equal("new-zh", File.ReadAllText(Path.Combine(targetDir, "zh-Hans", "FishZeta.resources.dll")));
            Assert.Equal("new-en", File.ReadAllText(Path.Combine(targetDir, "en", "FishZeta.resources.dll")));
            Assert.Equal("keep-launcher", File.ReadAllText(Path.Combine(targetDir, "FishZetaLauncher.exe")));
            Assert.Equal("keep-user-file", File.ReadAllText(Path.Combine(targetDir, "user-note.txt")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UpdateApplierService_DeltaDelete_RemovesEmptySubdirectories()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var patchDir = Path.Combine(tempRoot, "patch");
            var targetDir = Path.Combine(tempRoot, "app");
            var backupRoot = Path.Combine(tempRoot, "backups");
            var deleteListPath = Path.Combine(tempRoot, "delete.txt");
            Directory.CreateDirectory(patchDir);
            Directory.CreateDirectory(Path.Combine(targetDir, "cs"));

            File.WriteAllText(Path.Combine(targetDir, "FishZeta.exe"), "old-exe");
            File.WriteAllText(Path.Combine(targetDir, "cs", "System.CommandLine.resources.dll"), "old-cs");
            File.WriteAllText(Path.Combine(patchDir, "FishZeta.exe"), "new-exe");
            File.WriteAllText(deleteListPath, "cs/System.CommandLine.resources.dll");

            var result = UpdateApplierService.Run(
                parentPid: 0,
                sourceDir: patchDir,
                targetDir: targetDir,
                relaunchApp: false,
                backupRootDir: backupRoot,
                isDeltaPatch: true,
                deleteListPath: deleteListPath);

            Assert.True(result.Success);
            Assert.Equal(1, result.FilesDeleted);
            Assert.False(Directory.Exists(Path.Combine(targetDir, "cs")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"FishZeta_UpdateTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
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
        }
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
