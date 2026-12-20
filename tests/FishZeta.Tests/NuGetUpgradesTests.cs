using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.ViewModels;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FishZeta.Tests;

public sealed class NuGetUpgradesTests
{
    [Fact]
    public void ConfigService_SaveBytesIfChanged_SkipsRedundantDiskWriteWhenHashUnchanged()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"fishzeta_hash_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new ConfigService(tempFile);
            var cfg = ConfigService.CreateDefaultConfig();
            var bytes = ConfigService.SerializeToBytes(cfg);

            Assert.True(svc.SaveBytesIfChanged(bytes));
            var firstWriteUtc = File.GetLastWriteTimeUtc(tempFile);

            Thread.Sleep(30);
            Assert.False(svc.SaveBytesIfChanged(bytes));
            Assert.Equal(firstWriteUtc, File.GetLastWriteTimeUtc(tempFile));

            cfg.GridSnapSize = 24;
            var changedBytes = ConfigService.SerializeToBytes(cfg);
            Assert.True(svc.SaveBytesIfChanged(changedBytes));
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void LayoutBackupService_ComputeConfigHash_IgnoresRuntimeHiddenStateAndVerifiesIntegrity()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_bak_hash_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new LayoutBackupService(tempDir);
            var cfg = ConfigService.CreateDefaultConfig();
            cfg.Fences[0].Title = "OriginalTitle";

            var stableHash1 = LayoutBackupService.ComputeConfigHash(cfg);
            cfg.NativeHiddenAttributes[@"C:\Desktop\App.lnk"] = (int)FileAttributes.Hidden;
            cfg.NativeIconPositions[@"C:\Desktop\App.lnk"] = new DesktopIconPos { X = 100, Y = 200 };
            var stableHash2 = LayoutBackupService.ComputeConfigHash(cfg);

            Assert.Equal(stableHash1, stableHash2);

            var meta = svc.CreateBackup(cfg, "IntegrityCheck");
            Assert.True(svc.VerifyBackupIntegrity(meta.FullPath));

            // Tamper file content without updating ContentHash
            var text = File.ReadAllText(meta.FullPath).Replace("\"Title\": \"OriginalTitle\"", "\"Title\": \"Tampered\"");
            File.WriteAllText(meta.FullPath, text);
            Assert.False(svc.VerifyBackupIntegrity(meta.FullPath));

            // Backward-compatible load still succeeds
            var loaded = svc.LoadBackupConfig(meta.FullPath);
            Assert.NotNull(loaded);
            Assert.Contains(loaded!.Fences, f => f.Title == "Tampered");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DesktopLayoutSnapshotService_DeduplicatesAndVerifiesHash_AndReadsLegacyFormat()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_snap_hash_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var snapshotPath = Path.Combine(tempDir, "desktop-positions.json");
            var provider = new FakePosProvider();
            provider.Live[@"C:\Desktop\One.lnk"] = new DesktopIconPos { X = 120, Y = 240 };

            var svc = new DesktopLayoutSnapshotService(provider, snapshotPath);
            Assert.Equal(1, svc.SaveCurrentLayout());
            var firstWrite = File.GetLastWriteTimeUtc(snapshotPath);

            Thread.Sleep(30);
            Assert.Equal(1, svc.SaveCurrentLayout());
            Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(snapshotPath));

            // Legacy bare dictionary format still restores cleanly
            File.WriteAllText(snapshotPath, """{"C:\\Desktop\\One.lnk":{"X":500,"Y":600}}""");
            var (applied, saved) = svc.RestoreSavedLayout();
            Assert.Equal(1, saved);
            Assert.Equal(1, applied);
            Assert.Equal(500, provider.Live[@"C:\Desktop\One.lnk"].X);
            Assert.Equal(600, provider.Live[@"C:\Desktop\One.lnk"].Y);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ThumbnailDiskCache_SavesLoadsAndClearsPngByXxHash128Key()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_diskthumb_{Guid.NewGuid():N}");
        try
        {
            var diskCache = new ThumbnailDiskCache(tempDir);
            var key = ThumbnailDiskCache.ComputeCacheKey(@"C:\Test\Image.png", 123456789L, 4096L, preferJumbo: false);
            Assert.Equal(32, key.Length); // 128-bit hex string

            var pixels = new byte[16 * 16 * 4];
            Array.Fill<byte>(pixels, 200);
            var bmp = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
            bmp.Freeze();

            diskCache.Save(key, bmp);
            var (count, bytes) = diskCache.GetDiskUsageStats();
            Assert.Equal(1, count);
            Assert.True(bytes > 0);

            var loaded = diskCache.TryLoad(key);
            Assert.NotNull(loaded);
            Assert.True(loaded!.IsFrozen);
            Assert.Equal(16, loaded.PixelWidth);

            diskCache.Clear();
            Assert.Equal((0, 0L), diskCache.GetDiskUsageStats());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ShellIconServiceInstance_GroupedCancellationTokenInvalidatesAndReportsStatistics()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_iconcache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var txtPath = Path.Combine(tempDir, "sample.txt");
            File.WriteAllText(txtPath, "hello");

            using var memCache = new MemoryCache(new MemoryCacheOptions
            {
                SizeLimit = 256,
                CompactionPercentage = 0.25,
                TrackStatistics = true
            });
            var diskCache = new ThumbnailDiskCache(Path.Combine(tempDir, "thumbs"));
            using var iconSvc = new ShellIconServiceInstance(memCache, diskCache, enableDiskCache: false);

            ImageSource? first = null;
            ImageSource? second = null;
            var staThread = new Thread(() =>
            {
                first = iconSvc.GetIcon(txtPath, preferJumbo: false, knownIsDirectory: false, knownExists: true);
                second = iconSvc.GetIcon(txtPath, preferJumbo: false, knownIsDirectory: false, knownExists: true);
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();

            Assert.NotNull(first);
            Assert.Same(first, second);

            var stats = iconSvc.GetStatistics();
            Assert.True(stats.EntryCount >= 1);
            Assert.True(stats.Hits >= 1);

            iconSvc.InvalidateIcons();
            Assert.False(iconSvc.TryGetCachedIcon(txtPath, preferJumbo: false, knownIsDirectory: false, knownExists: true, out _));

            // Re-populate and test ClearAllCaches
            var staThread2 = new Thread(() =>
            {
                _ = iconSvc.GetIcon(txtPath, preferJumbo: false, knownIsDirectory: false, knownExists: true);
            });
            staThread2.SetApartmentState(ApartmentState.STA);
            staThread2.Start();
            staThread2.Join();

            iconSvc.ClearAllCaches(clearDisk: true);
            Assert.Equal(0, iconSvc.GetStatistics().EntryCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FileLoggerProvider_SupportsAsyncFlushScopesDynamicLevelAndSizeRotation()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"fishzeta_logs_{Guid.NewGuid():N}");
        try
        {
            using (var provider = new FileLoggerProvider(logDir, LogLevel.Information, maxFileSizeBytes: 1024, maxRetainedFiles: 10))
            {
                var logger = provider.CreateLogger("FishZeta.Tests");
                logger.LogDebug("ShouldBeFilteredOut");
                using (logger.BeginScope("TestScope"))
                {
                    logger.LogInformation("FirstInfoMessage");
                }

                provider.SetMinimumLevel(LogLevel.Debug);
                logger.LogDebug("NowVisibleDebugMessage");

                for (var i = 0; i < 40; i++)
                    logger.LogInformation("Padding line {Index} with enough characters to trigger size rotation.", i);

                provider.Flush();
            }

            var files = Directory.GetFiles(logDir, "fishzeta-*.log");
            Assert.True(files.Length >= 2, $"Expected rotated log files, got {files.Length}");

            var combined = string.Join(Environment.NewLine, files.Select(File.ReadAllText));
            Assert.DoesNotContain("ShouldBeFilteredOut", combined);
            Assert.Contains("FirstInfoMessage => [TestScope]", combined);
            Assert.Contains("NowVisibleDebugMessage", combined);
        }
        finally
        {
            if (Directory.Exists(logDir))
                Directory.Delete(logDir, recursive: true);
        }
    }

    [Fact]
    public void GlobalHotkeyService_IsValidHotkey_ParsesValidAndRejectsInvalidBindings()
    {
        Assert.True(GlobalHotkeyService.IsValidHotkey("Alt+Shift+F"));
        Assert.True(GlobalHotkeyService.IsValidHotkey("Ctrl+Alt+Space"));
        Assert.True(GlobalHotkeyService.IsValidHotkey("Win+F12"));
        Assert.True(GlobalHotkeyService.IsValidHotkey("Ctrl+Shift+9"));

        Assert.False(GlobalHotkeyService.IsValidHotkey(""));
        Assert.False(GlobalHotkeyService.IsValidHotkey("F")); // No modifier
        Assert.False(GlobalHotkeyService.IsValidHotkey("Alt+InvalidKey"));
        Assert.False(GlobalHotkeyService.IsValidHotkey("Meta+F"));
    }

    [Fact]
    public void DialogViewModels_ObservableValidator_ValidatesHexColorsRangesAndHotkeys()
    {
        var fenceModel = new FenceModel
        {
            Title = "MyFence",
            Kind = FenceKind.FolderPortal,
            PortalPath = @"C:\Projects"
        };
        var fenceVm = new FenceViewModel(fenceModel, isLocked: false, loadItemsImmediately: false);

        var settingsVm = new FenceSettingsDialogViewModel(fenceVm);
        Assert.True(settingsVm.CanSave);

        settingsVm.BackgroundHex = "not-a-color";
        Assert.False(settingsVm.CanSave);
        Assert.Contains(string.Format(Strings.FenceSettings_ValidationHexInvalidFormat, "not-a-color"), settingsVm.ValidationSummary);

        settingsVm.ApplyPresetCommand.Execute(FenceSettingsDialogViewModel.Presets[1]);
        Assert.True(settingsVm.CanSave);

        settingsVm.PortalPath = "   ";
        Assert.False(settingsVm.CanSave);

        var cfg = ConfigService.CreateDefaultConfig();
        var rulesVm = new RulesWindowViewModel(cfg, _ => { });
        Assert.True(rulesVm.CanSave);

        rulesVm.GridSnapText = "999";
        Assert.False(rulesVm.CanSave);

        rulesVm.GridSnapText = "16";
        rulesVm.QuickSearchHotkey = "InvalidKeyOnly";
        Assert.False(rulesVm.CanSave);

        rulesVm.QuickSearchHotkey = "Alt+Shift+Space";
        Assert.True(rulesVm.CanSave);
        Assert.True(rulesVm.ApplyToConfig());
        Assert.Equal(16, cfg.GridSnapSize);

        var entries = new[]
        {
            new QuickSearchEntry("Docs", new FenceItemViewModel(new FenceItemModel { Path = @"C:\Test\QuarterlyReport.pdf" })),
            new QuickSearchEntry("Apps", new FenceItemViewModel(new FenceItemModel { Path = @"C:\Test\Code.lnk" }))
        };
        var searchVm = new QuickSearchViewModel(entries);
        Assert.Equal(2, searchVm.Results.Count);
        searchVm.Query = "Quarter";
        Assert.Single(searchVm.Results);
        Assert.Equal("QuarterlyReport.pdf", searchVm.SelectedResult?.DisplayName);
    }

    [Fact]
    public void RuleMatchers_MatchFoldersExtensionsAndFallback_WithCachedExtensionParsing()
    {
        IRuleMatcher[] matchers = [new FolderRuleMatcher(), new ExtensionRuleMatcher(), new FallbackRuleMatcher()];
        var rules = ConfigService.CreateDefaultRules();

        var docRule = AutoRuleEngine.MatchRule(@"C:\Desktop\Spec.pdf", isDirectory: false, rules, matchers);
        var dirRule = AutoRuleEngine.MatchRule(@"C:\Desktop\Repo", isDirectory: true, rules, matchers);
        var fallbackRule = AutoRuleEngine.MatchRule(@"C:\Desktop\unknown.custom", isDirectory: false, rules, matchers);

        Assert.Equal(Strings.DefaultFence_Docs, docRule?.TargetFenceTitle);
        Assert.Equal(Strings.DefaultFence_Folders, dirRule?.TargetFenceTitle);
        Assert.Equal(Strings.DefaultFence_Others, fallbackRule?.TargetFenceTitle);
    }

    [Fact]
    public void DiagnosticsExportService_CreatesZipWithLogsConfigAndReport()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fishzeta_diag_{Guid.NewGuid():N}");
        var logDir = Path.Combine(root, "logs");
        var cfgPath = Path.Combine(root, "config.json");
        var zipPath = Path.Combine(root, "diag.zip");
        Directory.CreateDirectory(root);

        try
        {
            using var logProvider = new FileLoggerProvider(logDir);
            logProvider.CreateLogger("DiagTest").LogInformation("Sample log entry for export.");

            var cfgService = new ConfigService(cfgPath);
            var cfg = ConfigService.CreateDefaultConfig();
            cfgService.Save(cfg);

            using var memCache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64, TrackStatistics = true });
            var diskCache = new ThumbnailDiskCache(Path.Combine(root, "thumbs"));
            using var iconSvc = new ShellIconServiceInstance(memCache, diskCache);
            using var hotkeySvc = new GlobalHotkeyService();

            var exportSvc = new DiagnosticsExportService(cfgService, logProvider, iconSvc, hotkeySvc);
            exportSvc.ExportArchive(cfg, zipPath);

            Assert.True(File.Exists(zipPath));
            using var archive = ZipFile.OpenRead(zipPath);
            Assert.Contains(archive.Entries, e => e.FullName == "diagnostics.json");
            Assert.Contains(archive.Entries, e => e.FullName == "config.json");
            Assert.Contains(archive.Entries, e => e.FullName.StartsWith("logs/fishzeta-", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakePosProvider : IDesktopIconPositionProvider
    {
        public Dictionary<string, DesktopIconPos> Live { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, DesktopIconPos> CapturePositions()
            => Live.ToDictionary(k => k.Key, k => new DesktopIconPos { X = k.Value.X, Y = k.Value.Y }, StringComparer.OrdinalIgnoreCase);

        public int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions)
        {
            var applied = 0;
            foreach (var (k, pos) in positions)
            {
                if (Live.ContainsKey(k))
                {
                    Live[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                    applied++;
                }
            }
            return applied;
        }
    }
}
