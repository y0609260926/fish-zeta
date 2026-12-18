using System.IO;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using Xunit;
using static FishZeta.Interop.NativeDesktopIconController;

namespace FishZeta.Tests;

public sealed class NativeDesktopIconControllerTests
{
    [Fact]
    public void ComputeAttributeDiff_IgnoresNonDesktopPathsAndComputesHideAndRestoreDiffs()
    {
        const string userDesk = @"C:\Users\Ricky\Desktop";
        const string pubDesk = @"C:\Users\Public\Desktop";

        var currentlyHidden = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Users\Ricky\Desktop\Old.txt"] = (int)FileAttributes.Archive,
            [@"C:\Users\Ricky\Desktop\KeepHidden.lnk"] = (int)FileAttributes.Archive
        };

        var fenced = new[]
        {
            @"C:\Users\Ricky\Desktop\KeepHidden.lnk",
            @"C:\Users\Public\Desktop\QQ.lnk",
            @"D:\Outside\IgnoreMe.txt",
            $"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}"
        };

        var (toHide, toRestore) = ComputeAttributeDiff(fenced, currentlyHidden, userDesk, pubDesk);

        Assert.Equal(2, toHide.Count);
        Assert.Contains(@"C:\Users\Public\Desktop\QQ.lnk", toHide);
        Assert.Contains($"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}", toHide);
        Assert.DoesNotContain(@"D:\Outside\IgnoreMe.txt", toHide);

        Assert.Single(toRestore);
        Assert.Equal(@"C:\Users\Ricky\Desktop\Old.txt", toRestore[0]);
    }

    [Fact]
    public void SyncFencedIcons_HidesAndRestoresRealTempFileAttributesWithoutMovingFile()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_attr_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Report.pdf");
            var dirPath = Path.Combine(fakeDesktop, "ProjectDir");
            File.WriteAllText(filePath, "hello");
            Directory.CreateDirectory(dirPath);

            var origFileAttr = File.GetAttributes(filePath);
            var origDirAttr = File.GetAttributes(dirPath);

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Docs",
                        Kind = FenceKind.Virtual,
                        Items =
                        [
                            new FenceItemModel { Path = filePath },
                            new FenceItemModel { Path = dirPath }
                        ]
                    }
                ]
            };

            var controller = new NativeDesktopIconController();

            // 1. Sync hides attributes without moving files off desktop
            var changed1 = controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false);
            Assert.True(changed1);
            Assert.True(File.Exists(filePath));
            Assert.True(Directory.Exists(dirPath));
            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) != 0);
            Assert.True((File.GetAttributes(dirPath) & FileAttributes.Hidden) != 0);
            Assert.Equal(2, config.NativeHiddenAttributes.Count);

            // 2. Re-syncing does ZERO work and returns false
            var changed2 = controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false);
            Assert.False(changed2);

            // 3. Removing 1 item from fence restores only that item's original attributes
            config.Fences[0].Items.RemoveAt(0);
            var changed3 = controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false);
            Assert.True(changed3);
            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) == 0);
            Assert.Equal(origFileAttr, File.GetAttributes(filePath));
            Assert.True((File.GetAttributes(dirPath) & FileAttributes.Hidden) != 0);
            Assert.Single(config.NativeHiddenAttributes);

            // 4. RestoreAllHiddenIcons restores everything and clears tracking dictionary
            var changed4 = controller.RestoreAllHiddenIcons(config, fakeDesktop, fakePublic, notifyShell: false);
            Assert.True(changed4);
            Assert.True((File.GetAttributes(dirPath) & FileAttributes.Hidden) == 0);
            Assert.Equal(origDirAttr, File.GetAttributes(dirPath));
            Assert.Empty(config.NativeHiddenAttributes);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SyncAndRestore_SavesOriginalPositionsAndRestoresBothUnhiddenAndUntouchedIcons()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_pos_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var reportPath = Path.Combine(fakeDesktop, "Report.pdf");
            var keepPath = Path.Combine(fakeDesktop, "Keep.txt");
            File.WriteAllText(reportPath, "report");
            File.WriteAllText(keepPath, "keep");

            var fakeProvider = new FakeDesktopPositionProvider();
            fakeProvider.LivePositions[reportPath] = new DesktopIconPos { X = 400, Y = 200 };
            fakeProvider.LivePositions[keepPath] = new DesktopIconPos { X = 800, Y = 300 };

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Docs",
                        Kind = FenceKind.Virtual,
                        Items = [new FenceItemModel { Path = reportPath }]
                    }
                ]
            };

            var controller = new NativeDesktopIconController(positionProvider: fakeProvider);
            Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            Assert.True(config.NativeIconPositions.TryGetValue(reportPath, out var savedPos));
            Assert.Equal(400, savedPos!.X);
            Assert.Equal(200, savedPos.Y);

            // Simulate user moving untouched Keep.txt while Report.pdf was hidden,
            // and Explorer forgetting Report.pdf (placing it at 0,0 upon unhide).
            fakeProvider.LivePositions[keepPath] = new DesktopIconPos { X = 920, Y = 360 };
            fakeProvider.LivePositions[reportPath] = new DesktopIconPos { X = 0, Y = 0 };

            Assert.True(controller.RestoreAllHiddenIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            Assert.NotNull(fakeProvider.LastApplied);
            Assert.Equal(400, fakeProvider.LastApplied![reportPath].X);
            Assert.Equal(200, fakeProvider.LastApplied[reportPath].Y);
            Assert.Equal(920, fakeProvider.LastApplied[keepPath].X);
            Assert.Equal(360, fakeProvider.LastApplied[keepPath].Y);
            Assert.Empty(config.NativeIconPositions);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class FakeDesktopPositionProvider : IDesktopIconPositionProvider
    {
        public Dictionary<string, DesktopIconPos> LivePositions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, DesktopIconPos>? LastApplied { get; private set; }

        public Dictionary<string, DesktopIconPos> CapturePositions()
            => LivePositions.ToDictionary(
                kvp => kvp.Key,
                kvp => new DesktopIconPos { X = kvp.Value.X, Y = kvp.Value.Y },
                StringComparer.OrdinalIgnoreCase);

        public int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions)
        {
            LastApplied = positions.ToDictionary(
                kvp => kvp.Key,
                kvp => new DesktopIconPos { X = kvp.Value.X, Y = kvp.Value.Y },
                StringComparer.OrdinalIgnoreCase);
            return LastApplied.Count;
        }
    }

    [Fact]
    public void SyncFencedIcons_PersistsTrackingBeforeMutatingDiskAttributes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_wal_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Important.pdf");
            File.WriteAllText(filePath, "data");

            var fakeProvider = new FakeDesktopPositionProvider();
            fakeProvider.LivePositions[filePath] = new DesktopIconPos { X = 120, Y = 240 };

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Docs",
                        Kind = FenceKind.Virtual,
                        Items = [new FenceItemModel { Path = filePath }]
                    }
                ]
            };

            var walCallbackInvoked = false;
            var wasHiddenDuringWalCallback = true;
            var hadTrackingDuringWalCallback = false;
            var hadPositionDuringWalCallback = false;

            var controller = new NativeDesktopIconController(positionProvider: fakeProvider);
            var changed = controller.SyncFencedIcons(
                config,
                fakeDesktop,
                fakePublic,
                notifyShell: false,
                persistBeforeHide: () =>
                {
                    walCallbackInvoked = true;
                    wasHiddenDuringWalCallback = (File.GetAttributes(filePath) & FileAttributes.Hidden) != 0;
                    hadTrackingDuringWalCallback = config.NativeHiddenAttributes.ContainsKey(filePath);
                    hadPositionDuringWalCallback = config.NativeIconPositions.ContainsKey(filePath);
                });

            Assert.True(changed);
            Assert.True(walCallbackInvoked);
            Assert.False(wasHiddenDuringWalCallback);
            Assert.True(hadTrackingDuringWalCallback);
            Assert.True(hadPositionDuringWalCallback);
            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) != 0);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CrashRecoveryService_StandaloneRestore_ReleasesOrphanHiddenFilesAndRestoresPositions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_crash_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        var configPath = Path.Combine(tempRoot, "config.json");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Orphan.txt");
            File.WriteAllText(filePath, "orphan");
            var origAttrs = File.GetAttributes(filePath);
            File.SetAttributes(filePath, origAttrs | FileAttributes.Hidden);

            var cfgService = new ConfigService(configPath);
            var crashedConfig = ConfigService.CreateDefaultConfig();
            crashedConfig.NativeHiddenAttributes[filePath] = (int)origAttrs;
            crashedConfig.NativeIconPositions[filePath] = new DesktopIconPos { X = 640, Y = 420 };
            cfgService.Save(crashedConfig);

            var fakeProvider = new FakeDesktopPositionProvider();
            fakeProvider.LivePositions[filePath] = new DesktopIconPos { X = 0, Y = 0 };

            var restored = CrashRecoveryService.RunStandaloneRestore(
                customConfigPath: configPath,
                positionProvider: fakeProvider,
                customUserDesktopDir: fakeDesktop,
                customPublicDesktopDir: fakePublic,
                notifyShell: false);

            Assert.True(restored);
            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) == 0);
            Assert.NotNull(fakeProvider.LastApplied);
            Assert.Equal(640, fakeProvider.LastApplied![filePath].X);
            Assert.Equal(420, fakeProvider.LastApplied[filePath].Y);

            var reloaded = cfgService.Load();
            Assert.Empty(reloaded.NativeHiddenAttributes);
            Assert.Empty(reloaded.NativeIconPositions);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CrashRecoveryService_TryParseWatchdogArgs_ParsesValidAndRejectsInvalidArgs()
    {
        Assert.True(CrashRecoveryService.TryParseWatchdogArgs(
            ["--watchdog", "1234", @"Local\Ev1"],
            out var pid,
            out var ev));
        Assert.Equal(1234, pid);
        Assert.Equal(@"Local\Ev1", ev);

        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--restore"], out _, out _));
        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--watchdog", "0", @"Local\Ev1"], out _, out _));
        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--watchdog", "abc", @"Local\Ev1"], out _, out _));
        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--watchdog", "12", ""], out _, out _));
    }

    [Fact]
    public void Constructor_WithInjectedShellDesktopPositionService_EnablesDeferredShellWait()
    {
        var withShellService = new NativeDesktopIconController(positionProvider: new ShellDesktopPositionService());
        var withFakeProvider = new NativeDesktopIconController(positionProvider: new FakeDesktopPositionProvider());

        Assert.True(withShellService.UseDeferredShellWait);
        Assert.False(withFakeProvider.UseDeferredShellWait);
    }

    [Fact]
    public void RestoreAllHiddenIcons_WaitsUntilExplorerPopulatesRestoredIcons()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_wait_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var restoredPath = Path.Combine(fakeDesktop, "App.lnk");
            var untouchedPath = Path.Combine(fakeDesktop, "Notes.txt");
            File.WriteAllText(restoredPath, "app");
            File.WriteAllText(untouchedPath, "notes");

            var captureCalls = 0;
            var withholdRestored = false;
            var provider = new ScriptedDesktopPositionProvider(
                onCapture: live =>
                {
                    var snapshot = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
                    {
                        [untouchedPath] = live[untouchedPath]
                    };
                    if (withholdRestored)
                    {
                        captureCalls++;
                        // Simulate Explorer taking 3 poll cycles after SHChangeNotify before App.lnk appears at (0,0)
                        if (captureCalls >= 4 && live.TryGetValue(restoredPath, out var rPos))
                            snapshot[restoredPath] = rPos;
                    }
                    else if (live.TryGetValue(restoredPath, out var rPos))
                    {
                        snapshot[restoredPath] = rPos;
                    }
                    return snapshot;
                },
                onApply: (positions, live, applyIndex) =>
                {
                    var applied = 0;
                    foreach (var (k, pos) in positions)
                    {
                        if (withholdRestored && captureCalls < 4 && k.Equals(restoredPath, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (live.ContainsKey(k))
                        {
                            live[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                            applied++;
                        }
                    }
                    return applied;
                });

            provider.LivePositions[restoredPath] = new DesktopIconPos { X = 2100, Y = 450 };
            provider.LivePositions[untouchedPath] = new DesktopIconPos { X = 900, Y = 300 };

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Apps",
                        Kind = FenceKind.Virtual,
                        Items = [new FenceItemModel { Path = restoredPath }]
                    }
                ]
            };

            var controller = new NativeDesktopIconController(
                logger: null,
                provider,
                useDeferredShellWait: true,
                pollIntervalMs: 5,
                verifyDelayMs: 5,
                maxWaitAttempts: 10);

            Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            Assert.Equal(2100, config.NativeIconPositions[restoredPath].X);

            // Enable Explorer delay simulation; initial RestoreAllHiddenIcons capture sees only untouchedPath, then poll 4 exposes App.lnk
            withholdRestored = true;
            captureCalls = 0;
            provider.LivePositions[restoredPath] = new DesktopIconPos { X = 0, Y = 0 };

            Assert.True(controller.RestoreAllHiddenIcons(
                config,
                fakeDesktop,
                fakePublic,
                notifyShell: false,
                waitForPositionRestore: true));

            Assert.Equal(2100, provider.LivePositions[restoredPath].X);
            Assert.Equal(450, provider.LivePositions[restoredPath].Y);
            Assert.Equal(900, provider.LivePositions[untouchedPath].X);
            Assert.Equal(300, provider.LivePositions[untouchedPath].Y);
            Assert.Empty(config.NativeIconPositions);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RestoreAllHiddenIcons_ReappliesPositionsWhenExplorerDriftsIconAfterFirstApply()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_drift_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Photo.jpg");
            File.WriteAllText(filePath, "img");

            var provider = new ScriptedDesktopPositionProvider(
                onCapture: live => live.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new DesktopIconPos { X = kvp.Value.X, Y = kvp.Value.Y },
                    StringComparer.OrdinalIgnoreCase),
                onApply: (positions, live, applyIndex) =>
                {
                    if (applyIndex == 1)
                    {
                        // Simulate Explorer delayed snap/arrange overriding first apply back to top-left (0, 0)
                        live[filePath] = new DesktopIconPos { X = 0, Y = 0 };
                        return positions.Count;
                    }

                    foreach (var (k, pos) in positions)
                        live[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                    return positions.Count;
                });

            provider.LivePositions[filePath] = new DesktopIconPos { X = 1800, Y = 620 };

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Media",
                        Kind = FenceKind.Virtual,
                        Items = [new FenceItemModel { Path = filePath }]
                    }
                ]
            };

            var controller = new NativeDesktopIconController(
                logger: null,
                provider,
                useDeferredShellWait: true,
                pollIntervalMs: 5,
                verifyDelayMs: 5,
                maxWaitAttempts: 5);

            Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            provider.LivePositions[filePath] = new DesktopIconPos { X = 0, Y = 0 };

            Assert.True(controller.RestoreAllHiddenIcons(
                config,
                fakeDesktop,
                fakePublic,
                notifyShell: false,
                waitForPositionRestore: true));

            Assert.Equal(2, provider.ApplyCallCount);
            Assert.Equal(1800, provider.LivePositions[filePath].X);
            Assert.Equal(620, provider.LivePositions[filePath].Y);
            Assert.Empty(config.NativeIconPositions);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RestoreAllHiddenIcons_PreservesSavedPositionWhenIconNeverAppearsInExplorer()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_preserve_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "MissingFromView.pdf");
            File.WriteAllText(filePath, "pdf");

            var includeFileInView = true;
            var provider = new ScriptedDesktopPositionProvider(
                onCapture: live =>
                {
                    if (!includeFileInView)
                        return new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);

                    return live.ToDictionary(
                        kvp => kvp.Key,
                        kvp => new DesktopIconPos { X = kvp.Value.X, Y = kvp.Value.Y },
                        StringComparer.OrdinalIgnoreCase);
                },
                onApply: (positions, live, _) =>
                {
                    if (!includeFileInView)
                        return 0;

                    foreach (var (k, pos) in positions)
                        live[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                    return positions.Count;
                });

            provider.LivePositions[filePath] = new DesktopIconPos { X = 1540, Y = 710 };

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Docs",
                        Kind = FenceKind.Virtual,
                        Items = [new FenceItemModel { Path = filePath }]
                    }
                ]
            };

            var controller = new NativeDesktopIconController(
                logger: null,
                provider,
                useDeferredShellWait: true,
                pollIntervalMs: 5,
                verifyDelayMs: 5,
                maxWaitAttempts: 3);

            Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));

            // Explorer never surfaces the item during restore window
            includeFileInView = false;
            Assert.True(controller.RestoreAllHiddenIcons(
                config,
                fakeDesktop,
                fakePublic,
                notifyShell: false,
                waitForPositionRestore: true));

            Assert.True(config.NativeIconPositions.TryGetValue(filePath, out var preserved));
            Assert.Equal(1540, preserved!.X);
            Assert.Equal(710, preserved.Y);

            // Next startup sees scrambled (0, 0) in Explorer, but must NOT overwrite preserved (1540, 710)
            includeFileInView = true;
            provider.LivePositions[filePath] = new DesktopIconPos { X = 0, Y = 0 };
            Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            Assert.Equal(1540, config.NativeIconPositions[filePath].X);
            Assert.Equal(710, config.NativeIconPositions[filePath].Y);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RestoreAllHiddenIcons_FlushPendingRestoreAppliesQueuedPositions()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_flush_{Guid.NewGuid():N}");
            var fakeDesktop = Path.Combine(tempRoot, "Desktop");
            var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
            Directory.CreateDirectory(fakeDesktop);
            Directory.CreateDirectory(fakePublic);

            try
            {
                var firstPath = Path.Combine(fakeDesktop, "First.lnk");
                var secondPath = Path.Combine(fakeDesktop, "Second.lnk");
                File.WriteAllText(firstPath, "1");
                File.WriteAllText(secondPath, "2");

                var provider = new ScriptedDesktopPositionProvider(
                    onCapture: live => live.ToDictionary(
                        kvp => kvp.Key,
                        kvp => new DesktopIconPos { X = kvp.Value.X, Y = kvp.Value.Y },
                        StringComparer.OrdinalIgnoreCase),
                    onApply: (positions, live, _) =>
                    {
                        foreach (var (k, pos) in positions)
                            live[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                        return positions.Count;
                    });

                provider.LivePositions[firstPath] = new DesktopIconPos { X = 1200, Y = 100 };
                provider.LivePositions[secondPath] = new DesktopIconPos { X = 1300, Y = 200 };

                var config = new AppConfig
                {
                    TakeOverDesktopIcons = false,
                    HideFencedNativeIcons = true,
                    Fences =
                    [
                        new FenceModel
                        {
                            Title = "Apps",
                            Kind = FenceKind.Virtual,
                            Items =
                            [
                                new FenceItemModel { Path = firstPath },
                                new FenceItemModel { Path = secondPath }
                            ]
                        }
                    ]
                };

                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                var finalizedCount = 0;
                var controller = new NativeDesktopIconController(
                    logger: null,
                    provider,
                    useDeferredShellWait: true,
                    pollIntervalMs: 5000,
                    verifyDelayMs: 5,
                    maxWaitAttempts: 5,
                    dispatcherOverride: dispatcher);

                Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
                provider.LivePositions[firstPath] = new DesktopIconPos { X = 0, Y = 0 };
                provider.LivePositions[secondPath] = new DesktopIconPos { X = 0, Y = 0 };

                // Remove first item asynchronously (queued on DispatcherTimer)
                config.Fences[0].Items.RemoveAt(0);
                Assert.True(controller.SyncFencedIcons(
                    config,
                    fakeDesktop,
                    fakePublic,
                    notifyShell: false,
                    persistAfterPositionRestore: () => finalizedCount++));

                // Remove second item asynchronously before timer fires (merges with pending batch)
                config.Fences[0].Items.RemoveAt(0);
                Assert.True(controller.SyncFencedIcons(
                    config,
                    fakeDesktop,
                    fakePublic,
                    notifyShell: false,
                    persistAfterPositionRestore: () => finalizedCount++));

                Assert.Equal(0, provider.ApplyCallCount);

                // Flush pending restore synchronously (simulates shutdown before timer fires)
                Assert.True(controller.FlushPendingPositionRestore());
                Assert.False(controller.FlushPendingPositionRestore());

                Assert.Equal(1200, provider.LivePositions[firstPath].X);
                Assert.Equal(100, provider.LivePositions[firstPath].Y);
                Assert.Equal(1300, provider.LivePositions[secondPath].X);
                Assert.Equal(200, provider.LivePositions[secondPath].Y);
                Assert.Equal(2, finalizedCount);
                Assert.Empty(config.NativeIconPositions);

                System.Windows.Threading.Dispatcher.ExitAllFrames();
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadEx is not null)
            throw threadEx;
    }

    [Theory]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, true, false)]
    public void ShouldIncludePublicDesktopForOrganize_RespectsModeAndElevation(
        bool includePublicDesktop,
        bool takeOverDesktopIcons,
        bool hideFencedNativeIcons,
        bool isElevated,
        bool expected)
    {
        var actual = ShouldIncludePublicDesktopForOrganize(
            includePublicDesktop,
            takeOverDesktopIcons,
            hideFencedNativeIcons,
            isElevatedOverride: isElevated);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void RestoreAllHiddenIcons_RetriesMultipleRoundsUntilConverged()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_multiretry_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Deck.pptx");
            File.WriteAllText(filePath, "ppt");

            var provider = new ScriptedDesktopPositionProvider(
                onCapture: live => live.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new DesktopIconPos { X = kvp.Value.X, Y = kvp.Value.Y },
                    StringComparer.OrdinalIgnoreCase),
                onApply: (positions, live, applyIndex) =>
                {
                    if (applyIndex < 3)
                    {
                        // Simulate Explorer overriding the first 2 applies back to (0, 0)
                        live[filePath] = new DesktopIconPos { X = 0, Y = 0 };
                        return positions.Count;
                    }

                    foreach (var (k, pos) in positions)
                        live[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                    return positions.Count;
                });

            provider.LivePositions[filePath] = new DesktopIconPos { X = 1400, Y = 500 };

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Docs",
                        Kind = FenceKind.Virtual,
                        Items = [new FenceItemModel { Path = filePath }]
                    }
                ]
            };

            var controller = new NativeDesktopIconController(
                logger: null,
                provider,
                useDeferredShellWait: true,
                pollIntervalMs: 5,
                verifyDelayMs: 5,
                maxWaitAttempts: 5);

            Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            provider.LivePositions[filePath] = new DesktopIconPos { X = 0, Y = 0 };

            Assert.True(controller.RestoreAllHiddenIcons(
                config,
                fakeDesktop,
                fakePublic,
                notifyShell: false,
                waitForPositionRestore: true));

            Assert.Equal(3, provider.ApplyCallCount);
            Assert.Equal(1400, provider.LivePositions[filePath].X);
            Assert.Equal(500, provider.LivePositions[filePath].Y);
            Assert.Empty(config.NativeIconPositions);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RestoreAllHiddenIcons_PreservesSavedPositionWhenIconRemainsDriftedAfterRetries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_stilldrifted_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Stubborn.pdf");
            File.WriteAllText(filePath, "pdf");

            var provider = new ScriptedDesktopPositionProvider(
                onCapture: live => live.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new DesktopIconPos { X = kvp.Value.X, Y = kvp.Value.Y },
                    StringComparer.OrdinalIgnoreCase),
                onApply: (positions, live, _) =>
                {
                    // Simulate Explorer persistently snapping icon back to (0, 0)
                    live[filePath] = new DesktopIconPos { X = 0, Y = 0 };
                    return positions.Count;
                });

            provider.LivePositions[filePath] = new DesktopIconPos { X = 1400, Y = 500 };

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Docs",
                        Kind = FenceKind.Virtual,
                        Items = [new FenceItemModel { Path = filePath }]
                    }
                ]
            };

            var controller = new NativeDesktopIconController(
                logger: null,
                provider,
                useDeferredShellWait: true,
                pollIntervalMs: 5,
                verifyDelayMs: 5,
                maxWaitAttempts: 5);

            Assert.True(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            provider.LivePositions[filePath] = new DesktopIconPos { X = 0, Y = 0 };

            Assert.True(controller.RestoreAllHiddenIcons(
                config,
                fakeDesktop,
                fakePublic,
                notifyShell: false,
                waitForPositionRestore: true));

            Assert.True(config.NativeIconPositions.TryGetValue(filePath, out var preserved));
            Assert.Equal(1400, preserved!.X);
            Assert.Equal(500, preserved.Y);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RestoreAllHiddenIcons_WithoutShellPositionManagement_PreservesSavedPositionsForExistingFiles()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_preserve_pos_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var existingPath = Path.Combine(fakeDesktop, "Existing.txt");
            var deletedPath = Path.Combine(fakeDesktop, "Deleted.txt");
            File.WriteAllText(existingPath, "data");
            File.SetAttributes(existingPath, FileAttributes.Archive | FileAttributes.Hidden);

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                NativeHiddenAttributes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    [existingPath] = (int)FileAttributes.Archive,
                    [deletedPath] = (int)FileAttributes.Archive
                },
                NativeIconPositions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
                {
                    [existingPath] = new DesktopIconPos { X = 640, Y = 320 },
                    [deletedPath] = new DesktopIconPos { X = 900, Y = 400 }
                }
            };

            // Default controller uses ShellDesktopPositionService, so notifyShell: false skips shell position management
            using var controller = new NativeDesktopIconController();
            Assert.True(controller.RestoreAllHiddenIcons(config, fakeDesktop, fakePublic, notifyShell: false));

            Assert.Empty(config.NativeHiddenAttributes);
            Assert.True((File.GetAttributes(existingPath) & FileAttributes.Hidden) == 0);
            Assert.True(config.NativeIconPositions.TryGetValue(existingPath, out var preserved));
            Assert.Equal(640, preserved!.X);
            Assert.Equal(320, preserved.Y);
            Assert.False(config.NativeIconPositions.ContainsKey(deletedPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SessionEndingRelease_ThenRehideOnNextStart_PreservesOriginalIconPosition()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_shutdown_rehide_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Report.pdf");
            File.WriteAllText(filePath, "data");
            File.SetAttributes(filePath, FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.System);

            var config = new AppConfig
            {
                TakeOverDesktopIcons = false,
                HideFencedNativeIcons = true,
                NativeHiddenAttributes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    [filePath] = (int)FileAttributes.Archive
                },
                NativeIconPositions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
                {
                    [filePath] = new DesktopIconPos { X = 640, Y = 320 }
                },
                Fences =
                [
                    new FenceModel
                    {
                        Title = "Docs",
                        Items = [new FenceItemModel { Path = filePath }]
                    }
                ]
            };

            // Shutdown path: release attributes immediately without waiting on Explorer shell
            using (var shutdownController = new NativeDesktopIconController())
            {
                Assert.True(shutdownController.RestoreAllHiddenIcons(
                    config,
                    fakeDesktop,
                    fakePublic,
                    notifyShell: false,
                    waitForPositionRestore: false));
            }

            Assert.Empty(config.NativeHiddenAttributes);
            var releasedAttrs = File.GetAttributes(filePath);
            Assert.True((releasedAttrs & FileAttributes.Hidden) == 0);
            Assert.True((releasedAttrs & FileAttributes.System) == 0);

            // Next startup: Explorer placed the icon at a default reboot slot (0, 0); re-hiding must keep (640, 320)
            var provider = new ScriptedDesktopPositionProvider(
                onCapture: live => new Dictionary<string, DesktopIconPos>(live, StringComparer.OrdinalIgnoreCase),
                onApply: (_, _, _) => 0);
            provider.LivePositions[filePath] = new DesktopIconPos { X = 0, Y = 0 };

            using (var startupController = new NativeDesktopIconController(
                logger: null,
                provider,
                useDeferredShellWait: false))
            {
                Assert.True(startupController.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            }

            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) != 0);
            Assert.True(config.NativeIconPositions.TryGetValue(filePath, out var kept));
            Assert.Equal(640, kept!.X);
            Assert.Equal(320, kept.Y);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SessionEndMonitor_QueryEndSessionAndCancelledEndSession_InvokeExpectedCallbacks()
    {
        const int WmQueryEndSession = 0x0011;
        const int WmEndSession = 0x0016;
        const int WmNull = 0x0000;

        System.Windows.ReasonSessionEnding? queriedReason = null;
        var cancelled = 0;
        var ended = 0;

        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmQueryEndSession,
            IntPtr.Zero,
            IntPtr.Zero,
            _ => ended++,
            out var queryResult,
            onQueryEndSession: r => queriedReason = r,
            onSessionEndCancelled: () => cancelled++));
        Assert.Equal(new IntPtr(1), queryResult);
        Assert.Equal(System.Windows.ReasonSessionEnding.Shutdown, queriedReason);
        Assert.Equal(0, cancelled);
        Assert.Equal(0, ended);

        // wParam == 0 indicates shutdown was cancelled by user or another app
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            IntPtr.Zero,
            IntPtr.Zero,
            _ => ended++,
            out var cancelResult,
            onQueryEndSession: _ => Assert.Fail("Unexpected query callback"),
            onSessionEndCancelled: () => cancelled++));
        Assert.Equal(IntPtr.Zero, cancelResult);
        Assert.Equal(1, cancelled);
        Assert.Equal(0, ended);

        Assert.False(SessionEndMonitor.TryHandleWindowMessage(
            WmNull,
            IntPtr.Zero,
            IntPtr.Zero,
            _ => ended++,
            out _,
            onQueryEndSession: _ => Assert.Fail("Unexpected query callback"),
            onSessionEndCancelled: () => cancelled++));
        Assert.Equal(1, cancelled);
        Assert.Equal(0, ended);
    }

    [Fact]
    public void SessionEndMonitor_ConfirmedEndSession_ReportsShutdownOrLogoffReason()
    {
        const int WmEndSession = 0x0016;

        System.Windows.ReasonSessionEnding? shutdownReason = null;
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            new IntPtr(1),
            IntPtr.Zero,
            r => shutdownReason = r,
            out var res1));
        Assert.Equal(IntPtr.Zero, res1);
        Assert.Equal(System.Windows.ReasonSessionEnding.Shutdown, shutdownReason);

        System.Windows.ReasonSessionEnding? logoffReason = null;
        var logoffLParam = unchecked((IntPtr)(long)0x80000000UL);
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            new IntPtr(1),
            logoffLParam,
            r => logoffReason = r,
            out var res2));
        Assert.Equal(IntPtr.Zero, res2);
        Assert.Equal(System.Windows.ReasonSessionEnding.Logoff, logoffReason);

        System.Windows.ReasonSessionEnding? signExtendedLogoffReason = null;
        var signExtendedLParam = unchecked((IntPtr)(long)0xFFFFFFFF80000000UL);
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            new IntPtr(1),
            signExtendedLParam,
            r => signExtendedLogoffReason = r,
            out _));
        Assert.Equal(System.Windows.ReasonSessionEnding.Logoff, signExtendedLogoffReason);
    }

    private sealed class ScriptedDesktopPositionProvider(
        Func<Dictionary<string, DesktopIconPos>, Dictionary<string, DesktopIconPos>> onCapture,
        Func<IReadOnlyDictionary<string, DesktopIconPos>, Dictionary<string, DesktopIconPos>, int, int> onApply)
        : IDesktopIconPositionProvider
    {
        public Dictionary<string, DesktopIconPos> LivePositions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ApplyCallCount { get; private set; }

        public Dictionary<string, DesktopIconPos> CapturePositions() => onCapture(LivePositions);

        public int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions)
        {
            ApplyCallCount++;
            return onApply(positions, LivePositions, ApplyCallCount);
        }
    }
}
