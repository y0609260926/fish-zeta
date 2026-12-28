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
    public void ManualSnapshot_AtomicSaveAndRestore_RoundTripsAndRespectsShutdownIsolation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_manual_snap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var manualPath = Path.Combine(tempRoot, "desktop-positions.json");

        try
        {
            var provider = new MockShellViewProvider
            {
                AutoArrange = false,
                SnapToGrid = true
            };
            provider.LivePositions[@"C:\Desktop\Keep.txt"] = new() { X = 120, Y = 240 };
            provider.LivePositions[@"C:\Desktop\Fenced.pdf"] = new() { X = 900, Y = 500 };

            var svc = new DesktopLayoutSnapshotService(provider, manualPath);

            // Normal save succeeds and records v2 package
            var savedCount = svc.SaveCurrentLayout(isSessionEnding: false);
            Assert.Equal(2, savedCount);
            Assert.True(svc.HasSavedLayout());

            var pkg = JsonSerializer.Deserialize(
                File.ReadAllBytes(manualPath),
                FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);
            Assert.NotNull(pkg);
            Assert.Equal(2, pkg.SnapshotVersion);
            Assert.NotNull(pkg.ContentHash);
            Assert.Equal(12, pkg.ContentHash.Length);
            Assert.Matches("^[0-9a-f]{12}$", pkg.ContentHash);
            Assert.False(pkg.AutoArrange);
            Assert.True(pkg.SnapToGrid);

            // Simulate Explorer scrambling coordinates during shutdown: save must refuse while session is ending
            provider.LivePositions[@"C:\Desktop\Keep.txt"] = new() { X = 0, Y = 0 };
            provider.LivePositions[@"C:\Desktop\Fenced.pdf"] = new() { X = 0, Y = 80 };
            Assert.Equal(0, svc.SaveCurrentLayout(isSessionEnding: true));
            Assert.Equal(1, provider.CaptureCallCount);

            // Restore replays the saved coordinates through the single IDesktopIconPositionProvider
            var (applied, saved) = svc.RestoreSavedLayout();
            Assert.Equal(2, saved);
            Assert.Equal(2, applied);
            Assert.Equal(120, provider.LivePositions[@"C:\Desktop\Keep.txt"].X);
            Assert.Equal(240, provider.LivePositions[@"C:\Desktop\Keep.txt"].Y);
            Assert.Equal(900, provider.LivePositions[@"C:\Desktop\Fenced.pdf"].X);
            Assert.Equal(500, provider.LivePositions[@"C:\Desktop\Fenced.pdf"].Y);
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
    public void LegacyMigration_OneShotCleanup_ClearsHiddenAttributesAndLegacyPositionsWithoutShellPolling()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_legacy_mig_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        Directory.CreateDirectory(fakeDesktop);

        try
        {
            var normalFile = Path.Combine(fakeDesktop, "Deck.pptx");
            var alreadyHiddenFile = Path.Combine(fakeDesktop, "Secret.txt");
            var deletedFile = Path.Combine(fakeDesktop, "Removed.lnk");

            File.WriteAllText(normalFile, "slides");
            File.WriteAllText(alreadyHiddenFile, "secret");

            var normalOrig = File.GetAttributes(normalFile);
            File.SetAttributes(normalFile, normalOrig | FileAttributes.Hidden);

            var hiddenOrig = File.GetAttributes(alreadyHiddenFile) | FileAttributes.Hidden;
            File.SetAttributes(alreadyHiddenFile, hiddenOrig);

            var config = ConfigService.CreateDefaultConfig();
            config.NativeHiddenAttributes[normalFile] = (int)normalOrig;
            config.NativeHiddenAttributes[alreadyHiddenFile] = (int)hiddenOrig;
            config.NativeHiddenAttributes[deletedFile] = (int)FileAttributes.Normal;
            config.NativeIconPositions[normalFile] = new DesktopIconPos { X = 1120, Y = 460 };
            config.NativeIconPositions[deletedFile] = new DesktopIconPos { X = 320, Y = 240 };

            var restored = LegacyHiddenAttributeMigration.CleanUpIfNeeded(config, logger: null, notifyShell: false);

            Assert.Equal(2, restored);
            Assert.True((File.GetAttributes(normalFile) & FileAttributes.Hidden) == 0);
            Assert.True((File.GetAttributes(alreadyHiddenFile) & FileAttributes.Hidden) != 0);
            Assert.Empty(config.NativeHiddenAttributes);
            Assert.Empty(config.NativeIconPositions);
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
    }
}
