using System.IO;
using System.IO.Hashing;
using System.Text.Json;
using FishZeta.Interop;
using FishZeta.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class DesktopLayoutSnapshotService
{
    private readonly IDesktopIconPositionProvider _positionProvider;
    private readonly string _snapshotPath;
    private readonly ILogger<DesktopLayoutSnapshotService> _logger;
    private string? _lastSavedHash;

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

        if (!string.IsNullOrWhiteSpace(customSnapshotPath))
        {
            _snapshotPath = customSnapshotPath;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _snapshotPath = Path.Combine(appData, "FishZeta", "desktop-positions.json");
        }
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

    public int SaveCurrentLayout()
    {
        var positions = _positionProvider.CapturePositions();
        if (positions.Count == 0)
            return 0;

        var contentHash = ComputePositionsHash(positions);
        if (string.Equals(_lastSavedHash, contentHash, StringComparison.OrdinalIgnoreCase) && File.Exists(_snapshotPath))
            return positions.Count;

        var dir = Path.GetDirectoryName(_snapshotPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var package = new DesktopLayoutSnapshotPackage
        {
            ContentHash = contentHash,
            SavedAt = DateTime.Now,
            Positions = positions
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            package,
            FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);

        var tempPath = $"{_snapshotPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, _snapshotPath, overwrite: true);
            _lastSavedHash = contentHash;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
            throw;
        }

        LogMessages.LogDesktopLayoutSnapshotSaved(_logger, positions.Count);
        return positions.Count;
    }

    public (int Applied, int Saved) RestoreSavedLayout()
    {
        if (!File.Exists(_snapshotPath))
            return (0, 0);

        try
        {
            var bytes = File.ReadAllBytes(_snapshotPath);
            Dictionary<string, DesktopIconPos>? raw = null;

            var pkg = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.DesktopLayoutSnapshotPackage);
            if (pkg?.Positions is { Count: > 0 })
            {
                if (!string.IsNullOrWhiteSpace(pkg.ContentHash))
                {
                    var actual = ComputePositionsHash(pkg.Positions);
                    if (!string.Equals(pkg.ContentHash, actual, StringComparison.OrdinalIgnoreCase))
                        LogMessages.LogBackupHashMismatch(_logger, _snapshotPath, pkg.ContentHash, actual);
                }
                raw = pkg.Positions;
            }
            else
            {
                raw = JsonSerializer.Deserialize(
                    bytes,
                    FishZetaJsonContext.Default.DictionaryStringDesktopIconPos);
            }

            if (raw is null || raw.Count == 0)
                return (0, 0);

            var positions = new Dictionary<string, DesktopIconPos>(raw, StringComparer.OrdinalIgnoreCase);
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
}
