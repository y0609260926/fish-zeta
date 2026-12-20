using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FishZeta.Tests;

public sealed class ShutdownRestoreArchitectureTests
{
    private static MonitorTopologySnapshot MakeTopology(
        int width = 1920,
        int height = 1080,
        int workHeight = 1040,
        int dpiPercent = 100)
        => new()
        {
            MonitorCount = 1,
            PrimaryWidth = width,
            PrimaryHeight = height,
            PrimaryDpiPercent = dpiPercent,
            Signature = $"0,0,{width}x{height}@{dpiPercent}x{dpiPercent}",
            Monitors =
            [
                new MonitorDescriptor
                {
                    Left = 0,
                    Top = 0,
                    Width = width,
                    Height = height,
                    WorkLeft = 0,
                    WorkTop = 0,
                    WorkWidth = width,
                    WorkHeight = workHeight,
                    DpiPercentX = dpiPercent,
                    DpiPercentY = dpiPercent,
                    IsPrimary = true
                }
            ]
        };

    [Fact]
    public void SessionSnapshot_AtomicWrite_RoundTripsVersionHashTopologyAndFlags()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_sess_snap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var sessionPath = Path.Combine(tempRoot, "session-layout-snapshot.json");
        var manualPath = Path.Combine(tempRoot, "desktop-positions.json");

        try
        {
            var provider = new MockShellViewProvider();
            var topology = MakeTopology(2560, 1440, 1392, 125);
            var svc = new DesktopLayoutSnapshotService(provider, manualPath, customSessionSnapshotPath: sessionPath);

            var live = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\Desktop\Keep.txt"] = new() { X = 120, Y = 240 }
            };
            var parked = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\Desktop\Fenced.pdf"] = new() { X = 900, Y = 500 }
            };

            var saved = svc.SaveSessionSnapshotNormal(
                live,
                parked,
                hiddenKeys: [@"C:\Desktop\Fenced.pdf"],
                topology: topology,
                autoArrange: false,
                snapToGrid: true,
                isSessionEnding: false);

            Assert.NotNull(saved);
            Assert.Equal(2, saved.SnapshotVersion);
            Assert.NotNull(saved.ContentHash);
            Assert.Equal(12, saved.ContentHash.Length);
            Assert.Matches("^[0-9a-f]{12}$", saved.ContentHash);
            Assert.Equal(DesktopLifecyclePhase.NormalSave, saved.Phase);
            Assert.False(saved.AutoArrange);
            Assert.True(saved.SnapToGrid);
            Assert.Equal(topology.Signature, saved.DisplayTopology?.Signature);

            var loaded = svc.LoadSessionSnapshot(out var hashValid);
            Assert.True(hashValid);
            Assert.NotNull(loaded);
            Assert.Equal(saved.ContentHash, loaded.ContentHash);
            Assert.Equal(2, loaded.Positions.Count);
            Assert.Equal(900, loaded.Positions[@"C:\Desktop\Fenced.pdf"].X);
            Assert.Equal(500, loaded.Positions[@"C:\Desktop\Fenced.pdf"].Y);
            Assert.Single(loaded.PendingShutdownHiddenKeys);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SessionSnapshot_ShutdownIsolation_BlocksRuntimeOverwriteDuringSessionEnding()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_shut_iso_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var sessionPath = Path.Combine(tempRoot, "session-layout-snapshot.json");
        var manualPath = Path.Combine(tempRoot, "desktop-positions.json");

        try
        {
            var provider = new MockShellViewProvider();
            provider.LivePositions[@"C:\Desktop\A.lnk"] = new() { X = 600, Y = 300 };
            var topology = MakeTopology(1920, 1080, 1040, 100);
            var svc = new DesktopLayoutSnapshotService(provider, manualPath, customSessionSnapshotPath: sessionPath);

            // Initial valid save
            var initial = svc.SaveSessionSnapshotNormal(
                provider.LivePositions,
                new Dictionary<string, DesktopIconPos>(),
                hiddenKeys: [@"C:\Desktop\A.lnk"],
                topology,
                autoArrange: false,
                snapToGrid: false,
                isSessionEnding: false);
            Assert.NotNull(initial);
            Assert.Equal(1, svc.SaveCurrentLayout(isSessionEnding: false));

            // Simulate Explorer scrambling coordinates during shutdown
            provider.LivePositions[@"C:\Desktop\A.lnk"] = new() { X = 0, Y = 0 };

            // Shutdown isolation: both normal save and manual save refuse writes
            Assert.Null(svc.SaveSessionSnapshotNormal(
                provider.LivePositions,
                new Dictionary<string, DesktopIconPos>(),
                hiddenKeys: [],
                topology,
                autoArrange: false,
                snapToGrid: false,
                isSessionEnding: true));
            Assert.Equal(0, svc.SaveCurrentLayout(isSessionEnding: true));

            // Freeze preserves last valid coordinates without reading live scrambled Explorer
            var frozen = svc.FreezeSessionSnapshotForShutdown(
                preservedParkedPositions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"C:\Desktop\A.lnk"] = new() { X = 600, Y = 300 }
                },
                hiddenKeys: [@"C:\Desktop\A.lnk"],
                fallbackTopology: topology,
                fallbackAutoArrange: false,
                fallbackSnapToGrid: false,
                shutdownReason: DesktopShutdownReason.Shutdown,
                pendingRestoreAfterShutdown: true);

            Assert.Equal(DesktopLifecyclePhase.QueryEndSession, frozen.Phase);
            Assert.True(frozen.PendingRestoreAfterShutdown);
            Assert.Equal(600, frozen.Positions[@"C:\Desktop\A.lnk"].X);
            Assert.Equal(300, frozen.Positions[@"C:\Desktop\A.lnk"].Y);
            Assert.Equal(0, provider.CaptureCallCount - 1); // Only initial manual save captured live
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void MonitorHelper_TransformPositionsForTopology_ExactCopyWhenUnchanged_AndDeterministicScaleWhenChanged()
    {
        var topo1080 = MakeTopology(1920, 1080, 1040, 100);
        var topo1440 = MakeTopology(2560, 1440, 1392, 125);
        var source = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Desktop\Center.txt"] = new() { X = 960, Y = 520 },
            [@"C:\Desktop\Edge.txt"] = new() { X = 1900, Y = 1000 }
        };

        // Identical topology -> exact zero-distortion copy
        var same = MonitorHelper.TransformPositionsForTopology(source, topo1080, topo1080);
        Assert.Equal(960, same[@"C:\Desktop\Center.txt"].X);
        Assert.Equal(520, same[@"C:\Desktop\Center.txt"].Y);
        Assert.Equal(1900, same[@"C:\Desktop\Edge.txt"].X);
        Assert.Equal(1000, same[@"C:\Desktop\Edge.txt"].Y);

        // Changed resolution/DPI -> deterministic proportional work-area transform clamped inside bounds
        var scaled = MonitorHelper.TransformPositionsForTopology(source, topo1080, topo1440);
        Assert.Equal(1280, scaled[@"C:\Desktop\Center.txt"].X);
        Assert.Equal(696, scaled[@"C:\Desktop\Center.txt"].Y);
        Assert.InRange(scaled[@"C:\Desktop\Edge.txt"].X, 0, topo1440.Monitors[0].WorkWidth - 1);
        Assert.InRange(scaled[@"C:\Desktop\Edge.txt"].Y, 0, topo1440.Monitors[0].WorkHeight - 1);
    }

    [Fact]
    public async Task DesktopStartupGate_WaitsForAvailabilityAndTwoConsecutiveStableEnumerations()
    {
        var topology = MakeTopology();
        var round = 0;
        (bool WindowReady, bool ShellAvailable, string[] Keys)[] steps =
        [
            (false, false, []),
            (true, false, []),
            (true, true, ["a.lnk"]),
            (true, true, ["a.lnk", "b.lnk"]),
            (true, true, ["a.lnk", "b.lnk"])
        ];
        var deterministicGate = new DesktopStartupGate(
            areDesktopWindowsReady: () =>
            {
                var idx = Math.Min(round, steps.Length - 1);
                var ready = steps[idx].WindowReady;
                if (!ready) round++;
                return ready;
            },
            captureShellSnapshot: () =>
            {
                var idx = Math.Min(round++, steps.Length - 1);
                var step = steps[idx];
                var pos = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
                foreach (var k in step.Keys)
                    pos[k] = new DesktopIconPos { X = 100, Y = 200 };
                return new DesktopShellSnapshot(step.ShellAvailable, pos, false, false);
            },
            getCurrentTopology: () => topology,
            subscribeDisplayEvents: false);

        var saved = new DesktopLayoutSnapshotPackage
        {
            SnapshotVersion = 2,
            DisplayTopology = topology,
            Positions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
            {
                ["a.lnk"] = new() { X = 100, Y = 200 },
                ["b.lnk"] = new() { X = 200, Y = 200 }
            }
        };

        var result = await deterministicGate.WaitForReadyAsync(
            saved,
            savedSnapshotHashValid: true,
            CancellationToken.None,
            maxWait: TimeSpan.FromSeconds(2),
            checkInterval: TimeSpan.FromMilliseconds(5));

        Assert.True(result.IsReady);
        Assert.True(result.TopologyMatched);
        Assert.False(result.CoordinatesTransformed);
        Assert.Equal(5, result.StabilizationRounds);
        Assert.Equal(2, result.LiveSnapshot.Positions.Count);
    }

    [Fact]
    public async Task DesktopStartupGate_DetectsTopologyMismatchAndMarksTransformRequired()
    {
        var savedTopology = MakeTopology(1920, 1080, 1040, 100);
        var bootTopology = MakeTopology(2560, 1440, 1392, 125);

        var gate = new DesktopStartupGate(
            areDesktopWindowsReady: () => true,
            captureShellSnapshot: () => new DesktopShellSnapshot(
                IsAvailable: true,
                Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
                {
                    ["a.lnk"] = new() { X = 0, Y = 0 }
                },
                AutoArrange: false,
                SnapToGrid: false),
            getCurrentTopology: () => bootTopology,
            topologySettleWindow: TimeSpan.FromMilliseconds(20),
            subscribeDisplayEvents: false);

        var saved = new DesktopLayoutSnapshotPackage
        {
            SnapshotVersion = 2,
            DisplayTopology = savedTopology,
            Positions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
            {
                ["a.lnk"] = new() { X = 800, Y = 400 }
            }
        };

        var result = await gate.WaitForReadyAsync(
            saved,
            savedSnapshotHashValid: true,
            CancellationToken.None,
            maxWait: TimeSpan.FromSeconds(2),
            checkInterval: TimeSpan.FromMilliseconds(5));

        Assert.True(result.IsReady);
        Assert.False(result.TopologyMatched);
        Assert.True(result.CoordinatesTransformed);
    }

    [Fact]
    public void DirectRestartSimulation_AutoStartOff_RunOnceRestoreConvergesWithZeroMismatch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_sim_off_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        var configPath = Path.Combine(tempRoot, "config.json");
        var sessionPath = Path.Combine(tempRoot, "session-layout-snapshot.json");
        var manualPath = Path.Combine(tempRoot, "desktop-positions.json");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Deck.pptx");
            File.WriteAllText(filePath, "slides");
            var origAttrs = File.GetAttributes(filePath);
            var topology = MakeTopology();

            var provider = new MockShellViewProvider();
            provider.LivePositions[filePath] = new() { X = 1120, Y = 460 };

            var configService = new ConfigService(configPath);
            var config = ConfigService.CreateDefaultConfig();
            config.NativeHiddenAttributes[filePath] = (int)origAttrs;
            config.NativeIconPositions[filePath] = new DesktopIconPos { X = 1120, Y = 460 };
            File.SetAttributes(filePath, origAttrs | FileAttributes.Hidden);
            configService.Save(config);

            var snapshotSvc = new DesktopLayoutSnapshotService(provider, manualPath, customSessionSnapshotPath: sessionPath);
            var frozen = snapshotSvc.FreezeSessionSnapshotForShutdown(
                config.NativeIconPositions,
                config.NativeHiddenAttributes.Keys,
                topology,
                fallbackAutoArrange: false,
                fallbackSnapToGrid: false,
                shutdownReason: DesktopShutdownReason.Shutdown,
                pendingRestoreAfterShutdown: true);

            // Simulate reboot where Explorer placed the icon at (0, 0)
            provider.LivePositions[filePath] = new() { X = 0, Y = 0 };
            var captureLogger = new CapturingLogger();

            var restored = CrashRecoveryService.RunStandaloneRestore(
                customConfigPath: configPath,
                logger: captureLogger,
                positionProvider: provider,
                customUserDesktopDir: fakeDesktop,
                customPublicDesktopDir: fakePublic,
                notifyShell: true,
                customSessionSnapshotPath: sessionPath,
                getCurrentTopologyOverride: () => topology);

            Assert.True(restored);
            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) == 0);
            Assert.Equal(1120, provider.LivePositions[filePath].X);
            Assert.Equal(460, provider.LivePositions[filePath].Y);

            var afterSnapshot = snapshotSvc.LoadSessionSnapshot(out var hashValid);
            Assert.True(hashValid);
            Assert.NotNull(afterSnapshot);
            Assert.False(afterSnapshot.PendingRestoreAfterShutdown);

            var records = captureLogger.ParseLifecycleRecords();
            var unfence = Assert.Single(records, r => r.Phase == DesktopLifecyclePhase.UnfenceRelease);
            var restore = Assert.Single(records, r => r.Phase == DesktopLifecyclePhase.RestoreApply);
            Assert.Equal(frozen.ContentHash, unfence.SnapshotHash);
            Assert.Equal(frozen.ContentHash, restore.SnapshotHash);
            Assert.Equal(0, restore.MismatchCount);
            Assert.Empty(restore.SampleDiff);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void DirectRestartSimulation_AutoStartOn_KeepsParkedAcrossShutdownAndNormalExitRestoresExactPositions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_sim_on_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        var sessionPath = Path.Combine(tempRoot, "session-layout-snapshot.json");
        var manualPath = Path.Combine(tempRoot, "desktop-positions.json");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "Project.docx");
            File.WriteAllText(filePath, "doc");
            var origAttrs = File.GetAttributes(filePath);
            var topology = MakeTopology();

            var provider = new MockShellViewProvider();
            provider.LivePositions[filePath] = new() { X = 740, Y = 380 };

            var config = ConfigService.CreateDefaultConfig();
            config.NativeHiddenAttributes[filePath] = (int)origAttrs;
            config.NativeIconPositions[filePath] = new DesktopIconPos { X = 740, Y = 380 };
            File.SetAttributes(filePath, origAttrs | FileAttributes.Hidden);

            // Freeze snapshot across shutdown while keeping file hidden so Explorer never scrambles it
            var snapshotSvc = new DesktopLayoutSnapshotService(provider, manualPath, customSessionSnapshotPath: sessionPath);
            var frozen = snapshotSvc.FreezeSessionSnapshotForShutdown(
                config.NativeIconPositions,
                config.NativeHiddenAttributes.Keys,
                topology,
                fallbackAutoArrange: false,
                fallbackSnapToGrid: false,
                shutdownReason: DesktopShutdownReason.Shutdown,
                pendingRestoreAfterShutdown: true);

            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) != 0);
            Assert.True(frozen.PendingRestoreAfterShutdown);

            // Simulate next boot where icon stays parked, then user exits FishZeta normally
            provider.LivePositions[filePath] = new() { X = 0, Y = 0 };
            var logger = new CapturingLogger();
            using var controller = new NativeDesktopIconController(
                logger: new TypedCapturingLogger<NativeDesktopIconController>(logger),
                provider,
                useDeferredShellWait: true,
                pollIntervalMs: 5,
                verifyDelayMs: 5,
                maxWaitAttempts: 5);

            var restored = controller.RestoreAllHiddenIcons(
                config,
                fakeDesktop,
                fakePublic,
                notifyShell: true,
                waitForPositionRestore: true,
                shutdownReason: DesktopShutdownReason.NormalExit,
                snapshotHash: frozen.ContentHash,
                snapshotVersion: frozen.SnapshotVersion,
                targetTopology: topology);

            Assert.True(restored);
            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) == 0);
            Assert.Equal(740, provider.LivePositions[filePath].X);
            Assert.Equal(380, provider.LivePositions[filePath].Y);
            Assert.Empty(config.NativeHiddenAttributes);
            Assert.Empty(config.NativeIconPositions);

            var restoreRecord = Assert.Single(logger.ParseLifecycleRecords(), r => r.Phase == DesktopLifecyclePhase.RestoreApply);
            Assert.Equal(DesktopShutdownReason.NormalExit, restoreRecord.ShutdownReason);
            Assert.Equal(0, restoreRecord.MismatchCount);
            Assert.Equal(frozen.ContentHash, restoreRecord.SnapshotHash);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void StructuredTelemetry_EmitsAndValidatesAllTenRequiredFieldsAcrossAllSixPhases()
    {
        var logger = new CapturingLogger();
        var topology = MakeTopology(1920, 1080, 1040, 100);
        var positions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        var after = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        var before = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 7; i++)
        {
            var id = $@"C:\Desktop\Item{i}.lnk";
            positions[id] = new DesktopIconPos { X = 100 + i * 100, Y = 200 };
            before[id] = new DesktopIconPos { X = 0, Y = i * 80 };
            after[id] = new DesktopIconPos { X = 105 + i * 100, Y = 200 }; // > 2px mismatch
        }

        var hash = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(2, positions, topology.Signature, false, false);
        var (mismatchCount, samples) = DesktopLifecycleTelemetry.ComputeMismatchSummary(
            positions.Keys, before, after, positions, thresholdPx: 2.0, maxSamples: 5);

        Assert.Equal(7, mismatchCount);
        Assert.Equal(5, samples.Count);

        string[] phases =
        [
            DesktopLifecyclePhase.NormalSave,
            DesktopLifecyclePhase.QueryEndSession,
            DesktopLifecyclePhase.EndSession,
            DesktopLifecyclePhase.UnfenceRelease,
            DesktopLifecyclePhase.StartupGate,
            DesktopLifecyclePhase.RestoreApply
        ];

        foreach (var phase in phases)
        {
            DesktopLifecycleTelemetry.LogEvent(
                logger,
                DesktopLifecycleTelemetry.CreateRecord(
                    phase: phase,
                    shutdownReason: DesktopShutdownReason.Shutdown,
                    snapshotVer: 2,
                    snapshotHash: hash,
                    displayTopology: topology.ToLogString(),
                    autoArrange: false,
                    iconCount: positions.Count,
                    mismatchCount: phase == DesktopLifecyclePhase.RestoreApply ? mismatchCount : 0,
                    sampleDiff: phase == DesktopLifecyclePhase.RestoreApply ? samples : []));
        }

        var rawLines = logger.Lines.Where(l => l.StartsWith("DESKTOP_LIFECYCLE ", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, rawLines.Count);

        var isoRegex = new Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$");
        foreach (var line in rawLines)
        {
            var json = line["DESKTOP_LIFECYCLE ".Length..];
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            Assert.Matches(isoRegex, root.GetProperty("ts_utc").GetString()!);
            Assert.Contains(root.GetProperty("phase").GetString(), phases);
            Assert.Equal("shutdown", root.GetProperty("shutdown_reason").GetString());
            Assert.Equal(2, root.GetProperty("snapshot_ver").GetInt32());
            Assert.Matches("^[0-9a-f]{12}$", root.GetProperty("snapshot_hash").GetString()!);
            Assert.Contains("count=1;primary=1920x1080@100%", root.GetProperty("display_topology").GetString());
            Assert.Equal(JsonValueKind.False, root.GetProperty("auto_arrange").ValueKind);
            Assert.Equal(7, root.GetProperty("icon_count").GetInt32());

            var diffArray = root.GetProperty("sample_diff");
            Assert.True(diffArray.GetArrayLength() <= 5);
            if (root.GetProperty("phase").GetString() == DesktopLifecyclePhase.RestoreApply)
            {
                Assert.Equal(7, root.GetProperty("mismatch_count").GetInt32());
                Assert.Equal(5, diffArray.GetArrayLength());
                var first = diffArray[0];
                Assert.True(first.TryGetProperty("id", out _));
                Assert.True(first.TryGetProperty("before_xy", out _));
                Assert.True(first.TryGetProperty("after_xy", out _));
                Assert.True(first.TryGetProperty("expected_xy", out _));
            }
        }
    }

    [Fact]
    public async Task NativeDesktopIconController_ConcurrentRehideDuringAsyncRestore_DoesNotThrowCollectionModified()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_rehide_race_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var fakePublic = Path.Combine(tempRoot, "PublicDesktop");
        Directory.CreateDirectory(fakeDesktop);
        Directory.CreateDirectory(fakePublic);

        try
        {
            var files = Enumerable.Range(0, 6)
                .Select(i =>
                {
                    var p = Path.Combine(fakeDesktop, $"Item{i}.txt");
                    File.WriteAllText(p, "x");
                    return p;
                })
                .ToList();

            var provider = new MockShellViewProvider();
            foreach (var f in files)
                provider.LivePositions[f] = new DesktopIconPos { X = 300, Y = 300 };

            var config = ConfigService.CreateDefaultConfig();
            config.Fences =
            [
                new FenceModel
                {
                    Title = "Docs",
                    Items = files.Select(f => new FenceItemModel { Path = f }).ToList()
                }
            ];

            var logger = new CapturingLogger();
            using var controller = new NativeDesktopIconController(
                logger: new TypedCapturingLogger<NativeDesktopIconController>(logger),
                provider,
                useDeferredShellWait: true,
                pollIntervalMs: 5,
                verifyDelayMs: 15,
                maxWaitAttempts: 10);

            // Seed legacy hidden state directly (SyncFencedIcons no longer hides files on disk)
            foreach (var f in files)
            {
                var origAttrs = File.GetAttributes(f);
                File.SetAttributes(f, origAttrs | FileAttributes.Hidden);
                config.NativeHiddenAttributes[f] = (int)origAttrs;
                config.NativeIconPositions[f] = new DesktopIconPos { X = 300, Y = 300 };
            }

            // Release all legacy hidden icons via async path, then call SyncFencedIcons concurrently
            Assert.True(controller.RestoreAllHiddenIcons(config, fakeDesktop, fakePublic, notifyShell: false));
            Assert.False(controller.SyncFencedIcons(config, fakeDesktop, fakePublic, notifyShell: false));

            await Task.Delay(120);
            Assert.DoesNotContain(logger.Lines, l => l.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
            Assert.All(files, f => Assert.True((File.GetAttributes(f) & FileAttributes.Hidden) == 0));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class MockShellViewProvider : IDesktopShellViewProvider
    {
        public Dictionary<string, DesktopIconPos> LivePositions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsAvailable { get; set; } = true;
        public bool AutoArrange { get; set; }
        public bool SnapToGrid { get; set; }
        public int CaptureCallCount { get; private set; }

        public Dictionary<string, DesktopIconPos> CapturePositions() => CaptureDesktopSnapshot().Positions;

        public DesktopShellSnapshot CaptureDesktopSnapshot()
        {
            CaptureCallCount++;
            return new DesktopShellSnapshot(
                IsAvailable,
                LivePositions.ToDictionary(
                    kv => kv.Key,
                    kv => new DesktopIconPos { X = kv.Value.X, Y = kv.Value.Y },
                    StringComparer.OrdinalIgnoreCase),
                AutoArrange,
                SnapToGrid);
        }

        public int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions)
        {
            var applied = 0;
            foreach (var (k, pos) in positions)
            {
                LivePositions[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                applied++;
            }
            return applied;
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();
        public IReadOnlyCollection<string> Lines => _lines.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (exception is not null)
                text += " | " + exception.GetType().Name + ": " + exception.Message;
            _lines.Enqueue(text);
        }

        public List<DesktopLifecycleEventRecord> ParseLifecycleRecords()
        {
            var list = new List<DesktopLifecycleEventRecord>();
            foreach (var line in _lines)
            {
                const string prefix = "DESKTOP_LIFECYCLE ";
                if (!line.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                var rec = JsonSerializer.Deserialize(line[prefix.Length..], FishZetaCompactJsonContext.Default.DesktopLifecycleEventRecord);
                if (rec is not null)
                    list.Add(rec);
            }
            return list;
        }
    }

    private sealed class TypedCapturingLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
