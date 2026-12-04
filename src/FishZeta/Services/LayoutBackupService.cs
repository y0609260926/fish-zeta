using System.IO;
using System.IO.Hashing;
using System.Text.Json;
using FishZeta.Models;
using FishZeta.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class LayoutBackupService
{
    private readonly string _backupDir;
    private readonly ILogger<LayoutBackupService> _logger;

    public string BackupDirectory => _backupDir;

    [ActivatorUtilitiesConstructor]
    public LayoutBackupService(ILogger<LayoutBackupService> logger) : this(null, logger)
    {
    }

    public LayoutBackupService(string? customBackupDirectory = null, ILogger<LayoutBackupService>? logger = null)
    {
        _logger = logger ?? NullLogger<LayoutBackupService>.Instance;

        if (!string.IsNullOrWhiteSpace(customBackupDirectory))
        {
            _backupDir = customBackupDirectory;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _backupDir = Path.Combine(appData, "FishZeta", "Backups");
        }
    }

    public static string ComputeConfigHash(AppConfig config)
    {
        var stable = new AppConfig
        {
            Version = config.Version,
            IsLocked = config.IsLocked,
            AutoOrganizeEnabled = config.AutoOrganizeEnabled,
            HideFencedNativeIcons = config.HideFencedNativeIcons,
            TakeOverDesktopIcons = config.TakeOverDesktopIcons,
            ShowDesktopCanvasIcons = config.ShowDesktopCanvasIcons,
            ShowSystemDesktopIcons = config.ShowSystemDesktopIcons,
            DesktopRightClickMode = config.DesktopRightClickMode,
            DoubleClickDesktopToHide = config.DoubleClickDesktopToHide,
            IncludePublicDesktop = config.IncludePublicDesktop,
            GridSnapSize = config.GridSnapSize,
            EdgeSnapDistance = config.EdgeSnapDistance,
            DesktopIconSize = config.DesktopIconSize,
            PauseInFullScreen = config.PauseInFullScreen,
            EnableDiskThumbnailCache = config.EnableDiskThumbnailCache,
            VerboseLoggingEnabled = config.VerboseLoggingEnabled,
            ToggleFencesHotkey = config.ToggleFencesHotkey,
            QuickSearchHotkey = config.QuickSearchHotkey,
            ToggleRollUpAllHotkey = config.ToggleRollUpAllHotkey,
            ToggleLockHotkey = config.ToggleLockHotkey,
            Fences = config.Fences,
            Rules = config.Rules,
            DesktopIconPositions = config.DesktopIconPositions
        };

        using var hashStream = new XxHash64Stream();
        JsonSerializer.Serialize(hashStream, stable, FishZetaJsonContext.Default.AppConfig);
        return hashStream.GetCurrentHashUInt64().ToString("X16");
    }

    public bool VerifyBackupIntegrity(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            return false;

        try
        {
            using var fs = File.OpenRead(fullPath);
            var pkg = JsonSerializer.Deserialize(fs, FishZetaJsonContext.Default.LayoutBackupPackage);
            if (pkg?.Config is null || string.IsNullOrWhiteSpace(pkg.ContentHash))
                return false;

            var actual = ComputeConfigHash(pkg.Config);
            return string.Equals(pkg.ContentHash, actual, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public LayoutBackupMetadata? CreateBackupIfChanged(AppConfig config, string name, int maxRetention = 30)
    {
        var currentHash = ComputeConfigHash(config);
        var latestPath = FindLatestBackupFile();
        if (latestPath is not null)
        {
            try
            {
                using var fs = File.OpenRead(latestPath);
                var pkg = JsonSerializer.Deserialize(fs, FishZetaJsonContext.Default.LayoutBackupPackage);
                var latestHash = pkg?.Config is not null
                    ? ComputeConfigHash(pkg.Config)
                    : pkg?.ContentHash;

                if (string.Equals(latestHash, currentHash, StringComparison.OrdinalIgnoreCase))
                {
                    LogMessages.LogBackupDeduplicated(_logger, currentHash);
                    return null;
                }
            }
            catch
            {
                // If latest backup cannot be inspected, fall through to create a fresh snapshot
            }
        }

        return CreateBackupCore(config, name, maxRetention, currentHash);
    }

    public LayoutBackupMetadata CreateBackup(AppConfig config, string name, int maxRetention = 30)
        => CreateBackupCore(config, name, maxRetention, ComputeConfigHash(config));

    private LayoutBackupMetadata CreateBackupCore(AppConfig config, string name, int maxRetention, string contentHash)
    {
        Directory.CreateDirectory(_backupDir);

        var now = DateTime.Now;
        var safeName = string.IsNullOrWhiteSpace(name) ? Strings.Backup_ManualSnapshotDefaultName : name.Trim();
        var fileName = $"backup_{now:yyyyMMdd_HHmmss_fff}.json";
        var fullPath = Path.Combine(_backupDir, fileName);

        var package = new LayoutBackupPackage
        {
            Name = safeName,
            CreatedAt = now,
            ContentHash = contentHash,
            Config = config
        };

        using (var fs = File.Create(fullPath))
        {
            JsonSerializer.Serialize(fs, package, FishZetaJsonContext.Default.LayoutBackupPackage);
        }

        PruneOldBackups(maxRetention);

        return new LayoutBackupMetadata
        {
            FileName = fileName,
            FullPath = fullPath,
            Name = safeName,
            CreatedAt = now,
            FenceCount = config.Fences.Count,
            TotalItemCount = config.Fences.Sum(f => f.Items.Count)
        };
    }

    private string? FindLatestBackupFile()
    {
        if (!Directory.Exists(_backupDir))
            return null;

        string? latestFile = null;
        DateTime latestTime = DateTime.MinValue;

        foreach (var fi in new DirectoryInfo(_backupDir).EnumerateFiles("*.json"))
        {
            var writeTime = fi.LastWriteTimeUtc;
            if (latestFile is null
                || writeTime > latestTime
                || (writeTime == latestTime && string.CompareOrdinal(fi.Name, Path.GetFileName(latestFile)) > 0))
            {
                latestFile = fi.FullName;
                latestTime = writeTime;
            }
        }

        return latestFile;
    }

    public List<LayoutBackupMetadata> ListBackups()
    {
        var results = new List<LayoutBackupMetadata>();
        if (!Directory.Exists(_backupDir))
            return results;

        foreach (var file in Directory.EnumerateFiles(_backupDir, "*.json"))
        {
            try
            {
                using var fs = File.OpenRead(file);
                var pkg = JsonSerializer.Deserialize(fs, FishZetaJsonContext.Default.LayoutBackupPackage);
                if (pkg?.Config is null)
                    continue;

                results.Add(new LayoutBackupMetadata
                {
                    FileName = Path.GetFileName(file),
                    FullPath = file,
                    Name = string.IsNullOrWhiteSpace(pkg.Name) ? Path.GetFileNameWithoutExtension(file) : pkg.Name,
                    CreatedAt = pkg.CreatedAt == default ? File.GetLastWriteTime(file) : pkg.CreatedAt,
                    FenceCount = pkg.Config.Fences.Count,
                    TotalItemCount = pkg.Config.Fences.Sum(f => f.Items.Count)
                });
            }
            catch (Exception ex)
            {
                LogMessages.LogUnreadableBackup(_logger, ex, file);
            }
        }

        return results.OrderByDescending(b => b.CreatedAt).ToList();
    }

    public AppConfig? LoadBackupConfig(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            return null;

        try
        {
            var bytes = File.ReadAllBytes(fullPath);

            var pkg = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.LayoutBackupPackage);
            if (pkg?.Config is not null && (pkg.Config.Fences.Count > 0 || pkg.Config.Rules.Count > 0 || !string.IsNullOrEmpty(pkg.Name)))
            {
                if (!string.IsNullOrWhiteSpace(pkg.ContentHash))
                {
                    var actualHash = ComputeConfigHash(pkg.Config);
                    if (!string.Equals(pkg.ContentHash, actualHash, StringComparison.OrdinalIgnoreCase))
                        LogMessages.LogBackupHashMismatch(_logger, fullPath, pkg.ContentHash, actualHash);
                }
                return ConfigService.Normalize(pkg.Config, clearRuntimeHiddenState: true);
            }

            var rawConfig = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.AppConfig);
            return rawConfig is not null
                ? ConfigService.Normalize(rawConfig, clearRuntimeHiddenState: true)
                : null;
        }
        catch (Exception ex)
        {
            LogMessages.LogBackupLoadFailed(_logger, ex, fullPath);
            return null;
        }
    }

    public void DeleteBackup(string fullPath)
    {
        if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath))
            File.Delete(fullPath);
    }

    public void ExportToFile(AppConfig config, string destinationFilePath, string? name = null)
    {
        var dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var package = new LayoutBackupPackage
        {
            Name = string.IsNullOrWhiteSpace(name) ? string.Format(Strings.Backup_ExportDefaultNameFormat, DateTime.Now) : name.Trim(),
            CreatedAt = DateTime.Now,
            ContentHash = ComputeConfigHash(config),
            Config = config
        };

        using var fs = File.Create(destinationFilePath);
        JsonSerializer.Serialize(fs, package, FishZetaJsonContext.Default.LayoutBackupPackage);
    }

    public AppConfig? ImportFromFile(string sourceFilePath) => LoadBackupConfig(sourceFilePath);

    private void PruneOldBackups(int maxRetention)
    {
        if (maxRetention <= 0 || !Directory.Exists(_backupDir))
            return;

        var files = new DirectoryInfo(_backupDir).EnumerateFiles("backup_*.json")
            .OrderByDescending(fi => fi.CreationTimeUtc)
            .Skip(maxRetention);

        foreach (var old in files)
        {
            try { old.Delete(); } catch { }
        }
    }

    private sealed class XxHash64Stream : Stream
    {
        private readonly XxHash64 _hasher = new();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => _hasher.Append(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
            => _hasher.Append(buffer);

        public ulong GetCurrentHashUInt64() => _hasher.GetCurrentHashAsUInt64();
    }
}
