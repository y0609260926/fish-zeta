using System.IO;
using System.IO.Hashing;
using System.Text.Json;
using FishZeta.Interop;
using FishZeta.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

/// <summary>
/// Manages user-triggered manual desktop icon layout snapshots (<c>desktop-positions.json</c>).
/// Delegates all live desktop position capture and restoration through the single-ownership
/// <see cref="IDesktopIconPositionProvider"/> backed by the native C++ Concertante hook inside explorer.exe.
/// </summary>
public sealed class DesktopLayoutSnapshotService
{
    public const int CurrentSnapshotVersion = 2;
    private const int DefaultLockTimeoutMs = 1500;

    private readonly IDesktopIconPositionProvider _positionProvider;
    private readonly string _snapshotPath;
    private readonly ILogger<DesktopLayoutSnapshotService> _logger;
    private string? _lastSavedHash;

    public string SnapshotPath => _snapshotPath;

    [ActivatorUtilitiesConstructor]
    public DesktopLayoutSnapshotService(
        IDesktopIconPositionProvider positionProvider,
        ILogger<DesktopLayoutSnapshotService> logger)
        : this(positionProvider, null, logger)
    {
    }

    public DesktopLayoutSnapshotService(
        IDesktopIconPositionProvider positionProvider,
        string? customSnapshotPath = null,
        ILogger<DesktopLayoutSnapshotService>? logger = null)
    {
        _positionProvider = positionProvider;
        _logger = logger ?? NullLogger<DesktopLayoutSnapshotService>.Instance;

        _snapshotPath = !string.IsNullOrWhiteSpace(customSnapshotPath)
            ? customSnapshotPath
            : Path.Combine(AppPaths.DataRoot, "desktop-positions.json");
    }

    public bool HasSavedLayout() => File.Exists(_snapshotPath);

    public static string ComputePositionsHash(IReadOnlyDictionary<string, DesktopIconPos> positions)
    {
        var sorted = new Dictionary<string, DesktopIconPos>(positions.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in positions.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sorted[kv.Key] = kv.Value;

        var bytes = JsonSerializer.SerializeToUtf8Bytes(sorted, FishZetaJsonContext.Default.DictionaryStringDesktopIconPos);
        return XxHash64.HashToUInt64(bytes).ToString("X16");
    }

    private DesktopShellSnapshot CaptureShellSnapshotCompat()
    {
        if (_positionProvider is IDesktopShellViewProvider shellProvider)
            return shellProvider.CaptureDesktopSnapshot();

        var positions = _positionProvider.CapturePositions();
        return new DesktopShellSnapshot(
            IsAvailable: positions.Count > 0,
            Positions: positions,
            AutoArrange: false,
            SnapToGrid: false);
    }

    public int SaveCurrentLayout(bool isSessionEnding = false)
    {
        if (isSessionEnding)
            return 0;

        var shellSnapshot = CaptureShellSnapshotCompat();
        if (!shellSnapshot.IsAvailable || shellSnapshot.Positions.Count == 0)
            return 0;

        var topology = MonitorHelper.GetDisplayTopologySnapshot();
        var contentHash = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
            CurrentSnapshotVersion,
            shellSnapshot.Positions,
            topology.Signature,
            shellSnapshot.AutoArrange,
            shellSnapshot.SnapToGrid);

        if (string.Equals(_lastSavedHash, contentHash, StringComparison.OrdinalIgnoreCase) && File.Exists(_snapshotPath))
            return shellSnapshot.Positions.Count;

        var package = new DesktopLayoutSnapshotPackage
        {
            SnapshotVersion = CurrentSnapshotVersion,
            ContentHash = contentHash,
            SavedAt = DateTime.Now,
            CapturedAtUtc = DesktopLifecycleTelemetry.FormatUtcTimestamp(),
            Phase = DesktopLifecyclePhase.NormalSave,
            ShutdownReason = DesktopShutdownReason.None,
            DisplayTopology = topology,
            AutoArrange = shellSnapshot.AutoArrange,
            SnapToGrid = shellSnapshot.SnapToGrid,
            PendingRestoreAfterShutdown = false,
            Positions = shellSnapshot.Positions
        };

        WritePackageAtomically(_snapshotPath, package, DefaultLockTimeoutMs);
        _lastSavedHash = contentHash;

        LogMessages.LogDesktopLayoutSnapshotSaved(_logger, shellSnapshot.Positions.Count);
        return shellSnapshot.Positions.Count;
    }

    public (int Applied, int Saved) RestoreSavedLayout()
    {
        if (!File.Exists(_snapshotPath))
            return (0, 0);

        try
        {
            var pkg = LoadPackageCore(_snapshotPath, out _, out var rawPositions);
            if (rawPositions is null || rawPositions.Count == 0)
                return (0, 0);

            var currentTopology = MonitorHelper.GetDisplayTopologySnapshot();
            var positions = pkg?.DisplayTopology is not null
                ? MonitorHelper.TransformPositionsForTopology(rawPositions, pkg.DisplayTopology, currentTopology)
                : new Dictionary<string, DesktopIconPos>(rawPositions, StringComparer.OrdinalIgnoreCase);

            var applied = _positionProvider.ApplyPositions(positions);
            LogMessages.LogDesktopLayoutSnapshotRestored(_logger, applied, positions.Count);
            return (applied, positions.Count);
        }
        catch (Exception ex)
        {
            LogMessages.LogBackupLoadFailed(_logger, ex, _snapshotPath);
            return (0, 0);
        }
    }

    private void WritePackageAtomically(string path, DesktopLayoutSnapshotPackage package, int lockTimeoutMs)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            package,
            FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);

        using var stateLock = CrossProcessStateLock.TryAcquire(lockTimeoutMs, _logger);
        AtomicFileWriter.WriteBytes(path, bytes);
    }

    private DesktopLayoutSnapshotPackage? LoadPackageCore(
        string path,
        out bool hashValid,
        out Dictionary<string, DesktopIconPos>? rawPositions)
    {
        using var stateLock = CrossProcessStateLock.TryAcquire(DefaultLockTimeoutMs, _logger);
        hashValid = false;
        rawPositions = null;

        if (!File.Exists(path))
            return null;

        var bytes = File.ReadAllBytes(path);
        var pkg = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);
        if (pkg?.Positions is { Count: > 0 })
        {
            if (!string.IsNullOrWhiteSpace(pkg.ContentHash))
            {
                string actual;
                if (pkg.ContentHash.Length == 12)
                {
                    actual = DesktopLifecycleTelemetry.ComputeSnapshotHashSha256Short(
                        pkg.SnapshotVersion,
                        pkg.Positions,
                        pkg.DisplayTopology?.Signature,
                        pkg.AutoArrange,
                        pkg.SnapToGrid);
                }
                else
                {
                    actual = ComputePositionsHash(pkg.Positions);
                }

                hashValid = string.Equals(pkg.ContentHash, actual, StringComparison.OrdinalIgnoreCase);
                if (!hashValid)
                    LogMessages.LogBackupHashMismatch(_logger, path, pkg.ContentHash, actual);
            }
            else
            {
                hashValid = true;
            }

            rawPositions = pkg.Positions;
            return pkg;
        }

        // Legacy dictionary-only snapshot fallback
        rawPositions = JsonSerializer.Deserialize(
            bytes,
            FishZetaJsonContext.Default.DictionaryStringDesktopIconPos);
        hashValid = rawPositions is { Count: > 0 };
        return rawPositions is { Count: > 0 }
            ? new DesktopLayoutSnapshotPackage
            {
                SnapshotVersion = 1,
                Positions = new Dictionary<string, DesktopIconPos>(rawPositions, StringComparer.OrdinalIgnoreCase)
            }
            : null;
    }
}
