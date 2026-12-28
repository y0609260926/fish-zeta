using System.IO;
using System.IO.Compression;
using System.Text.Json;
using FishZeta.Interop;
using FishZeta.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class DiagnosticsExportService
{
    private readonly ConfigService _configService;
    private readonly FileLoggerProvider _loggerProvider;
    private readonly IShellIconService _iconService;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly NativeDesktopShellHookClient? _shellHookClient;
    private readonly ILogger<DiagnosticsExportService> _logger;

    public DiagnosticsExportService(
        ConfigService configService,
        FileLoggerProvider loggerProvider,
        IShellIconService iconService,
        GlobalHotkeyService hotkeyService,
        ILogger<DiagnosticsExportService>? logger = null,
        NativeDesktopShellHookClient? shellHookClient = null)
    {
        _configService = configService;
        _loggerProvider = loggerProvider;
        _iconService = iconService;
        _hotkeyService = hotkeyService;
        _shellHookClient = shellHookClient;
        _logger = logger ?? NullLogger<DiagnosticsExportService>.Instance;
    }

    public DiagnosticsReport BuildReport(AppConfig config)
    {
        var stats = _iconService.GetStatistics();
        var version = AppVersionInfo.FromAssembly().FullDisplayText;
        var workAreas = MonitorHelper.GetAllMonitorWorkAreasInDips()
            .Select((wa, idx) => $"Monitor[{idx}]: X={wa.X:F0}, Y={wa.Y:F0}, W={wa.Width:F0}, H={wa.Height:F0}")
            .ToList();

        var hotkeys = _hotkeyService.ActiveBindings
            .ToDictionary(kv => kv.Key.ToString(), kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        var hookDiag = _shellHookClient?.GetDiagnosticsSnapshot();

        return new DiagnosticsReport
        {
            AppVersion = version,
            OsVersion = Environment.OSVersion.VersionString,
            GeneratedAt = DateTime.Now,
            FenceCount = config.Fences.Count,
            TotalItemCount = config.Fences.Sum(f => f.Items.Count),
            CacheEntryCount = stats.EntryCount,
            CacheEstimatedSize = stats.EstimatedSize,
            CacheHits = stats.Hits,
            CacheMisses = stats.Misses,
            CacheHitRate = Math.Round(stats.HitRate * 100.0, 2),
            DiskThumbCount = stats.DiskThumbCount,
            DiskThumbBytes = stats.DiskThumbBytes,
            MonitorWorkAreas = workAreas,
            ActiveHotkeys = hotkeys,
            ConcertanteDllAvailable = hookDiag?.DllAvailable ?? false,
            ConcertanteAttached = _shellHookClient?.IsAttached ?? false,
            ConcertanteProtocolVersion = NativeDesktopShellHookClient.ProtocolVersion,
            ConcertanteState = hookDiag?.State.ToString() ?? nameof(HookLifecycleState.Detached),
            ConcertanteFailureStage = hookDiag?.LastFailureStage.ToString() ?? nameof(HookFailureStage.None),
            ConcertanteLastWin32Error = hookDiag?.LastWin32Error ?? 0u,
            ConcertanteLastHResult = hookDiag?.LastComHResult ?? 0,
            ConcertanteManagedAutoArrange = hookDiag?.ManagedAutoArrange ?? false,
            ConcertanteDropTargetProxyInstalled = hookDiag?.DropTargetProxyInstalled ?? false,
            ConcertanteParkedIconCount = hookDiag?.ParkedIconCount ?? 0u,
            IsElevated = hookDiag?.IsElevated ?? NativeDesktopShellHookClient.IsCurrentProcessElevated(),
            ProcessArchitecture = hookDiag?.ProcessArchitecture ?? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            ExplorerArchitecture = hookDiag?.ExplorerArchitecture ?? "Unknown"
        };
    }

    public string ExportArchive(AppConfig config, string destinationZipPath)
    {
        _loggerProvider.Flush();

        var dir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempZip = $"{destinationZipPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var report = BuildReport(config);
                var reportEntry = archive.CreateEntry("diagnostics.json", CompressionLevel.Optimal);
                using (var entryStream = reportEntry.Open())
                {
                    JsonSerializer.Serialize(entryStream, report, FishZetaJsonContext.Default.DiagnosticsReport);
                }

                if (File.Exists(_configService.ConfigPath))
                {
                    var cfgEntry = archive.CreateEntry("config.json", CompressionLevel.Optimal);
                    using var src = new FileStream(_configService.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var dst = cfgEntry.Open();
                    src.CopyTo(dst);
                }

                if (Directory.Exists(_loggerProvider.LogDirectory))
                {
                    var logFiles = Directory.EnumerateFiles(_loggerProvider.LogDirectory, "fishzeta-*.log")
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .Take(7);

                    foreach (var logFile in logFiles)
                    {
                        var logEntry = archive.CreateEntry($"logs/{Path.GetFileName(logFile)}", CompressionLevel.Optimal);
                        using var src = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var dst = logEntry.Open();
                        src.CopyTo(dst);
                    }
                }
            }

            File.Move(tempZip, destinationZipPath, overwrite: true);
            LogMessages.LogDiagnosticsExported(_logger, destinationZipPath);
            return destinationZipPath;
        }
        catch
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            throw;
        }
    }
}
