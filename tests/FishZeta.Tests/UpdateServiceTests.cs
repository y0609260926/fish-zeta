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
            "--target", @"D:\Apps\FishZeta"
        ]);

        Assert.Equal(CliMode.ApplyUpdate, outcome.Mode);
        Assert.Equal(4321, outcome.ParentPid);
        Assert.Equal(@"C:\Temp\staging", outcome.UpdateSourceDir);
        Assert.Equal(@"D:\Apps\FishZeta", outcome.UpdateTargetDir);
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
