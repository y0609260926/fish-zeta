using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using FishZeta.Models;
using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

internal static class DesktopLifecyclePhase
{
    public const string NormalSave = "normal_save";
    public const string QueryEndSession = "query_end_session";
    public const string EndSession = "end_session";
    public const string UnfenceRelease = "unfence_release";
    public const string StartupGate = "startup_gate";
    public const string RestoreApply = "restore_apply";
}

internal static class DesktopShutdownReason
{
    public const string None = "none";
    public const string NormalExit = "normal_exit";
    public const string Shutdown = "shutdown";
    public const string Restart = "restart";
    public const string Logoff = "logoff";
    public const string ExplorerRestart = "explorer_restart";
    public const string SessionEndCancelled = "session_end_cancelled";
    public const string StandaloneRestore = "standalone_restore";

    public static string FromSessionEnding(ReasonSessionEnding reason)
        => reason == ReasonSessionEnding.Logoff ? Logoff : Shutdown;
}

internal sealed class DesktopIconDiffSample
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("before_xy")]
    public string? BeforeXy { get; set; }

    [JsonPropertyName("after_xy")]
    public string? AfterXy { get; set; }

    [JsonPropertyName("expected_xy")]
    public string ExpectedXy { get; set; } = string.Empty;
}

internal sealed class DesktopLifecycleEventRecord
{
    [JsonPropertyName("ts_utc")]
    public string TsUtc { get; set; } = string.Empty;

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = string.Empty;

    [JsonPropertyName("shutdown_reason")]
    public string ShutdownReason { get; set; } = DesktopShutdownReason.None;

    [JsonPropertyName("snapshot_ver")]
    public int SnapshotVer { get; set; } = 2;

    [JsonPropertyName("snapshot_hash")]
    public string SnapshotHash { get; set; } = "none";

    [JsonPropertyName("display_topology")]
    public string DisplayTopology { get; set; } = "default";

    [JsonPropertyName("auto_arrange")]
    public bool AutoArrange { get; set; }

    [JsonPropertyName("icon_count")]
    public int IconCount { get; set; }

    [JsonPropertyName("mismatch_count")]
    public int MismatchCount { get; set; }

    [JsonPropertyName("sample_diff")]
    public List<DesktopIconDiffSample> SampleDiff { get; set; } = [];
}

internal static class DesktopLifecycleTelemetry
{
    public const double DefaultMismatchThresholdPx = 2.0;
    public const int DefaultMaxDiffSamples = 5;

    public static string FormatUtcTimestamp(DateTimeOffset? timestamp = null)
        => (timestamp ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public static string ComputeSnapshotHashSha256Short(
        int snapshotVersion,
        IReadOnlyDictionary<string, DesktopIconPos> positions,
        string? topologySignature,
        bool autoArrange,
        bool snapToGrid)
    {
        var sorted = new Dictionary<string, DesktopIconPos>(positions.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in positions.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sorted[kv.Key] = new DesktopIconPos { X = Math.Round(kv.Value.X, 2), Y = Math.Round(kv.Value.Y, 2) };

        var envelope = new CanonicalSnapshotHashPayload
        {
            Version = snapshotVersion,
            TopologySignature = topologySignature ?? "default",
            AutoArrange = autoArrange,
            SnapToGrid = snapToGrid,
            Positions = sorted
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            envelope,
            FishZetaCompactJsonContext.Default.CanonicalSnapshotHashPayload);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        return Convert.ToHexStringLower(digest)[..12];
    }

    public static (int MismatchCount, List<DesktopIconDiffSample> Samples) ComputeMismatchSummary(
        IEnumerable<string> keysToCheck,
        IReadOnlyDictionary<string, DesktopIconPos>? beforePositions,
        IReadOnlyDictionary<string, DesktopIconPos>? afterPositions,
        IReadOnlyDictionary<string, DesktopIconPos> expectedPositions,
        double thresholdPx = DefaultMismatchThresholdPx,
        int maxSamples = DefaultMaxDiffSamples)
    {
        var mismatchCount = 0;
        var samples = new List<DesktopIconDiffSample>(Math.Min(maxSamples, 5));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in keysToCheck)
        {
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                continue;

            if (!expectedPositions.TryGetValue(key, out var expectedPos))
                continue;

            DesktopIconPos? afterPos = null;
            var hasAfter = afterPositions is not null && afterPositions.TryGetValue(key, out afterPos);
            var isMismatch = !hasAfter
                              || afterPos is null
                              || Math.Abs(afterPos.X - expectedPos.X) > thresholdPx
                              || Math.Abs(afterPos.Y - expectedPos.Y) > thresholdPx;
            if (!isMismatch)
                continue;

            mismatchCount++;
            if (samples.Count < maxSamples)
            {
                string? beforeXy = null;
                if (beforePositions is not null && beforePositions.TryGetValue(key, out var bp))
                    beforeXy = FormatXy(bp);

                samples.Add(new DesktopIconDiffSample
                {
                    Id = key,
                    BeforeXy = beforeXy,
                    AfterXy = hasAfter && afterPos is not null ? FormatXy(afterPos) : null,
                    ExpectedXy = FormatXy(expectedPos)
                });
            }
        }

        return (mismatchCount, samples);
    }

    public static DesktopLifecycleEventRecord CreateRecord(
        string phase,
        string shutdownReason,
        int snapshotVer,
        string? snapshotHash,
        string? displayTopology,
        bool autoArrange,
        int iconCount,
        int mismatchCount,
        List<DesktopIconDiffSample>? sampleDiff = null,
        DateTimeOffset? timestampUtc = null)
    {
        return new DesktopLifecycleEventRecord
        {
            TsUtc = FormatUtcTimestamp(timestampUtc),
            Phase = phase,
            ShutdownReason = string.IsNullOrWhiteSpace(shutdownReason) ? DesktopShutdownReason.None : shutdownReason,
            SnapshotVer = snapshotVer,
            SnapshotHash = string.IsNullOrWhiteSpace(snapshotHash) ? "none" : snapshotHash,
            DisplayTopology = string.IsNullOrWhiteSpace(displayTopology) ? "default" : displayTopology,
            AutoArrange = autoArrange,
            IconCount = iconCount,
            MismatchCount = mismatchCount,
            SampleDiff = sampleDiff is { Count: > DefaultMaxDiffSamples }
                ? sampleDiff.Take(DefaultMaxDiffSamples).ToList()
                : (sampleDiff ?? [])
        };
    }

    public static void LogEvent(ILogger logger, DesktopLifecycleEventRecord record)
    {
        var payload = JsonSerializer.Serialize(
            record,
            FishZetaCompactJsonContext.Default.DesktopLifecycleEventRecord);
        LogMessages.LogDesktopLifecycleEvent(logger, payload);
    }

    private static string FormatXy(DesktopIconPos pos)
        => $"{Math.Round(pos.X)},{Math.Round(pos.Y)}";
}

internal sealed class CanonicalSnapshotHashPayload
{
    public int Version { get; set; }
    public string TopologySignature { get; set; } = "default";
    public bool AutoArrange { get; set; }
    public bool SnapToGrid { get; set; }
    public Dictionary<string, DesktopIconPos> Positions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
