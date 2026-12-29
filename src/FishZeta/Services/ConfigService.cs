using System.IO;
using System.IO.Hashing;
using System.Text.Json;
using CommunityToolkit.HighPerformance.Buffers;
using FishZeta.Models;
using FishZeta.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class ConfigService
{
    private readonly string _configPath;
    private readonly ILogger<ConfigService> _logger;
    private readonly Lock _fileLock = new();
    private long _nextSequence;
    private long _committedSequence;
    private ulong? _lastSavedHash;

    public string ConfigPath => _configPath;

    public long AllocateSaveSequence() => Interlocked.Increment(ref _nextSequence);

    [ActivatorUtilitiesConstructor]
    public ConfigService(ILogger<ConfigService> logger) : this(null, logger)
    {
    }

    public ConfigService(string? customPath = null, ILogger<ConfigService>? logger = null)
    {
        _logger = logger ?? NullLogger<ConfigService>.Instance;

        if (!string.IsNullOrWhiteSpace(customPath))
        {
            _configPath = customPath;
        }
        else
        {
            _configPath = AppPaths.ConfigFile;
        }
    }

    public AppConfig Load()
    {
        if (!File.Exists(_configPath))
            return CreateDefaultConfig();

        byte[]? bytes = null;
        using (CrossProcessStateLock.TryAcquire(timeoutMs: 1500, _logger))
        {
            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    using var fs = new FileStream(_configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    bytes = new byte[fs.Length];
                    fs.ReadExactly(bytes);
                    break;
                }
                catch (IOException ex) when (attempt < 5)
                {
                    if (attempt == 4)
                        LogMessages.LogConfigLoadFailed(_logger, ex, _configPath);
                    Thread.Sleep(40 * (attempt + 1));
                }
                catch (IOException ex)
                {
                    // Transient lock still held — do NOT quarantine or treat as corrupt JSON
                    LogMessages.LogConfigLoadFailed(_logger, ex, _configPath);
                    return CreateDefaultConfig();
                }
                catch (Exception ex)
                {
                    LogMessages.LogConfigLoadFailed(_logger, ex, _configPath);
                    QuarantineCorruptConfigFile();
                    return CreateDefaultConfig();
                }
            }
        }

        if (bytes is null)
            return CreateDefaultConfig();

        try
        {
            var config = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.AppConfig);
            if (config is not null)
            {
                lock (_fileLock)
                {
                    _lastSavedHash = XxHash64.HashToUInt64(bytes);
                }
                return Normalize(config);
            }
        }
        catch (Exception ex)
        {
            LogMessages.LogConfigLoadFailed(_logger, ex, _configPath);
            QuarantineCorruptConfigFile();
        }

        return CreateDefaultConfig();
    }

    private void QuarantineCorruptConfigFile()
    {
        try
        {
            if (!File.Exists(_configPath))
                return;

            var fi = new FileInfo(_configPath);
            if (fi.Length == 0)
                return;

            var backupPath = $"{_configPath}.corrupt.{DateTime.Now:yyyyMMdd_HHmmss}.bak";
            File.Copy(_configPath, backupPath, overwrite: true);
        }
        catch
        {
            // Best-effort quarantine
        }
    }

    public static AppConfig Normalize(AppConfig config, bool clearRuntimeHiddenState = false)
    {
        if (config.Version < 5)
        {
            config.HideFencedNativeIcons = true;
            config.Version = 5;
        }

        if (config.Version < 6)
        {
            var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
            foreach (var fence in config.Fences)
            {
                fence.BackgroundHex = bg;
                fence.HeaderHex = header;
                fence.TextHex = text;
                fence.BorderHex = border;
            }

            config.Version = 6;
        }

        if (config.Version < 7)
        {
            config.Version = 7;
        }

        if (config.Version < 8)
        {
            config.Version = 8;
        }

        if (config.Rules.Count == 0 && !config.CustomRulesConfigured)
            config.Rules = CreateDefaultRules();

        config.ToggleFencesHotkey ??= "Alt+Shift+F";
        config.QuickSearchHotkey ??= "Alt+Shift+Space";
        config.ToggleRollUpAllHotkey ??= "Alt+Shift+R";
        config.ToggleLockHotkey ??= "Alt+Shift+L";
        config.NextPageHotkey ??= "Alt+Shift+Right";
        config.PrevPageHotkey ??= "Alt+Shift+Left";
        config.PeekFencesHotkey ??= "Alt+Shift+P";
        config.PageCount = Math.Clamp(config.PageCount, 1, 9);
        config.ActivePageIndex = Math.Clamp(config.ActivePageIndex, 0, config.PageCount - 1);
        config.BackupMaxRetention = Math.Clamp(config.BackupMaxRetention <= 0 ? 30 : config.BackupMaxRetention, 5, 200);
        config.AutoBackupIntervalHours = Math.Clamp(config.AutoBackupIntervalHours, 0, 168);
        if (!Enum.IsDefined(config.ThemePreference))
            config.ThemePreference = ThemePreference.System;
        config.Language ??= string.Empty;
        config.PageNames ??= [];

        var normalizedProfiles = new Dictionary<string, Dictionary<string, MonitorFenceBounds>>(StringComparer.OrdinalIgnoreCase);
        if (config.MonitorProfiles is not null)
        {
            foreach (var (sig, map) in config.MonitorProfiles)
            {
                if (string.IsNullOrWhiteSpace(sig) || map is null)
                    continue;
                normalizedProfiles[sig] = new Dictionary<string, MonitorFenceBounds>(map, StringComparer.OrdinalIgnoreCase);
            }
        }
        config.MonitorProfiles = normalizedProfiles;

        if (clearRuntimeHiddenState)
        {
            config.NativeHiddenAttributes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            config.NativeIconPositions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            config.NativeHiddenAttributes = new Dictionary<string, int>(
                config.NativeHiddenAttributes ?? [],
                StringComparer.OrdinalIgnoreCase);

            config.NativeIconPositions = new Dictionary<string, DesktopIconPos>(
                config.NativeIconPositions ?? [],
                StringComparer.OrdinalIgnoreCase);
        }

        foreach (var fence in config.Fences)
        {
            if (string.IsNullOrWhiteSpace(fence.TextHex))
                fence.TextHex = ThemeService.DefaultDarkTextHex;
            if (string.IsNullOrWhiteSpace(fence.BorderHex))
                fence.BorderHex = ThemeService.DefaultDarkBorderHex;
            if (!Enum.IsDefined(fence.Kind))
                fence.Kind = FenceKind.Virtual;
            if (!Enum.IsDefined(fence.SortMode))
                fence.SortMode = FenceSortMode.Manual;
            if (!Enum.IsDefined(fence.ViewMode))
                fence.ViewMode = FenceViewMode.Icon;
            if (!Enum.IsDefined(fence.CornerStyle))
                fence.CornerStyle = FenceCornerStyle.Round;
            if (!Enum.IsDefined(fence.EdgeDockSide))
                fence.EdgeDockSide = EdgeDockSide.None;
            if (!Enum.IsDefined(fence.SmartQueryKind))
                fence.SmartQueryKind = SmartQueryKind.RecentModified;

            fence.PageIndex = Math.Clamp(fence.PageIndex, 0, config.PageCount - 1);
            fence.Opacity = Math.Clamp(fence.Opacity <= 0 ? 0.78 : fence.Opacity, 0.2, 0.98);
            fence.InactiveOpacity = Math.Clamp(fence.InactiveOpacity <= 0 ? 0.45 : fence.InactiveOpacity, 0.1, 0.95);
            fence.Width = Math.Max(180, fence.Width);
            fence.Height = Math.Max(32, fence.Height);
            fence.ExpandedHeight = Math.Max(120, fence.ExpandedHeight);
            fence.SmartQueryDays = Math.Clamp(fence.SmartQueryDays <= 0 ? 7 : fence.SmartQueryDays, 1, 365);
            fence.SmartQueryFilter ??= string.Empty;
            fence.SmartQueryRoots ??= string.Empty;
            fence.PortalExtensionFilter ??= string.Empty;
            fence.Items ??= [];
            fence.Items.RemoveAll(i => string.IsNullOrWhiteSpace(i.Path));

            fence.Tabs ??= [];
            foreach (var tab in fence.Tabs)
            {
                if (!Enum.IsDefined(tab.Kind))
                    tab.Kind = FenceKind.Virtual;
                if (!Enum.IsDefined(tab.SmartQueryKind))
                    tab.SmartQueryKind = SmartQueryKind.RecentModified;
                tab.SmartQueryDays = Math.Clamp(tab.SmartQueryDays <= 0 ? 7 : tab.SmartQueryDays, 1, 365);
                tab.SmartQueryFilter ??= string.Empty;
                tab.SmartQueryRoots ??= string.Empty;
                tab.PortalExtensionFilter ??= string.Empty;
                tab.Items ??= [];
                tab.Items.RemoveAll(i => string.IsNullOrWhiteSpace(i.Path));
            }
            if (fence.Tabs.Count > 0)
                fence.ActiveTabIndex = Math.Clamp(fence.ActiveTabIndex, 0, fence.Tabs.Count - 1);
            else
                fence.ActiveTabIndex = 0;
        }

        config.Widgets ??= [];
        foreach (var widget in config.Widgets)
        {
            if (string.IsNullOrWhiteSpace(widget.Id))
                widget.Id = Guid.NewGuid().ToString("N");
            if (!Enum.IsDefined(widget.Kind))
                widget.Kind = Fish.Precursor.Kernel.Models.PrecursorWidgetKind.SystemPerf;
            if (!Enum.IsDefined(widget.CornerStyle))
                widget.CornerStyle = Fish.Precursor.EngineRender.Contracts.WidgetCornerStyle.Round;
            if (!Enum.IsDefined(widget.SizePreset))
                widget.SizePreset = Fish.Precursor.EngineRender.Contracts.WidgetSizePreset.Standard;
            if (!Enum.IsDefined(widget.WeatherTempUnit))
                widget.WeatherTempUnit = Fish.Precursor.EngineRender.Contracts.WeatherTemperatureUnit.Celsius;
            if (!Enum.IsDefined(widget.WeatherBackdropMode))
                widget.WeatherBackdropMode = Fish.Precursor.EngineRender.Contracts.WeatherBackdropMode.Atmospheric;
            widget.PageIndex = Math.Clamp(widget.PageIndex, 0, config.PageCount - 1);
            widget.Width = Math.Max(220, widget.Width);
            widget.Height = Math.Max(104, widget.Height);
            widget.Opacity = Math.Clamp(widget.Opacity <= 0 ? 0.82 : widget.Opacity, 0.35, 1.0);
            widget.ElementScale = (!double.IsFinite(widget.ElementScale) || widget.ElementScale <= 0.0)
                ? 0.0
                : Math.Clamp(Math.Round(widget.ElementScale, 2), 0.75, 1.50);
            widget.SamplingIntervalMs = Math.Clamp(widget.SamplingIntervalMs <= 0 ? 1000 : widget.SamplingIntervalMs, 500, 10_000);
            widget.WeatherRefreshMinutes = Math.Clamp(widget.WeatherRefreshMinutes <= 0 ? 30 : widget.WeatherRefreshMinutes, 5, 180);
        }

        return config;
    }

    public static byte[] SerializeToBytes(AppConfig config)
        => JsonSerializer.SerializeToUtf8Bytes(config, FishZetaJsonContext.Default.AppConfig);

    public bool SaveBytesIfChanged(byte[] utf8JsonBytes, long? sequence = null, int lockTimeoutMs = 1500)
        => SaveSpanIfChanged(utf8JsonBytes, sequence, lockTimeoutMs);

    public bool SaveSpanIfChanged(ReadOnlySpan<byte> utf8JsonBytes, long? sequence = null, int lockTimeoutMs = 1500)
    {
        var hash = XxHash64.HashToUInt64(utf8JsonBytes);

        // Always acquire CrossProcessStateLock outermost before _fileLock to guarantee lock ordering.
        using var stateLock = CrossProcessStateLock.TryAcquire(lockTimeoutMs, _logger);
        lock (_fileLock)
        {
            if (sequence is long seq && seq < _committedSequence)
                return false;

            if (_lastSavedHash == hash && File.Exists(_configPath))
            {
                if (sequence is long s)
                    _committedSequence = s;
                LogMessages.LogConfigSaveSkippedUnchanged(_logger, sequence);
                return false;
            }

            AtomicFileWriter.WriteBytes(_configPath, utf8JsonBytes);
            _lastSavedHash = hash;
            if (sequence is long committedSeq)
                _committedSequence = committedSeq;
            return true;
        }
    }

    public bool SaveIfChanged(AppConfig config, long? sequence = null, int lockTimeoutMs = 1500)
    {
        using var writer = new ArrayPoolBufferWriter<byte>(4096);
        using (var jsonWriter = new Utf8JsonWriter(writer, new JsonWriterOptions { Indented = true }))
        {
            JsonSerializer.Serialize(jsonWriter, config, FishZetaJsonContext.Default.AppConfig);
        }
        return SaveSpanIfChanged(writer.WrittenSpan, sequence ?? AllocateSaveSequence(), lockTimeoutMs);
    }

    public void SaveBytes(byte[] utf8JsonBytes, long? sequence = null, int lockTimeoutMs = 1500)
        => SaveSpanIfChanged(utf8JsonBytes, sequence, lockTimeoutMs);

    public void Save(AppConfig config, long? sequence = null, int lockTimeoutMs = 1500)
        => SaveIfChanged(config, sequence, lockTimeoutMs);

    public static AppConfig CreateDefaultConfig()
    {
        var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
        return new AppConfig
        {
            Version = 8,
            IsLocked = false,
            AutoOrganizeEnabled = false,
            HideFencedNativeIcons = true,
            DoubleClickDesktopToHide = true,
            IncludePublicDesktop = true,
            GridSnapSize = 12,
            EdgeSnapDistance = 14,
            PauseInFullScreen = true,
            EnableDiskThumbnailCache = true,
            Rules = CreateDefaultRules(),
            Fences =
            [
                new FenceModel
                {
                    Title = Strings.DefaultFence_Apps,
                    Kind = FenceKind.Virtual,
                    X = 480,
                    Y = 48,
                    Width = 336,
                    Height = 252,
                    ExpandedHeight = 252,
                    BackgroundHex = bg,
                    HeaderHex = header,
                    TextHex = text,
                    BorderHex = border,
                    Opacity = 0.78,
                    EnableBlur = true
                },
                new FenceModel
                {
                    Title = Strings.DefaultFence_Docs,
                    Kind = FenceKind.Virtual,
                    X = 480,
                    Y = 324,
                    Width = 336,
                    Height = 252,
                    ExpandedHeight = 252,
                    BackgroundHex = bg,
                    HeaderHex = header,
                    TextHex = text,
                    BorderHex = border,
                    Opacity = 0.78,
                    EnableBlur = true
                }
            ]
        };
    }

    public static List<AutoRuleModel> CreateDefaultRules() =>
    [
        new AutoRuleModel
        {
            Name = Strings.DefaultRule_Apps,
            TargetFenceTitle = Strings.DefaultFence_Apps,
            Extensions = ".lnk;.exe;.url;.bat;.cmd;.msi",
            Priority = 10,
            Enabled = true
        },
        new AutoRuleModel
        {
            Name = Strings.DefaultRule_Folders,
            TargetFenceTitle = Strings.DefaultFence_Folders,
            MatchFolders = true,
            Priority = 20,
            Enabled = true
        },
        new AutoRuleModel
        {
            Name = Strings.DefaultRule_Docs,
            TargetFenceTitle = Strings.DefaultFence_Docs,
            Extensions = ".pdf;.doc;.docx;.xls;.xlsx;.ppt;.pptx;.txt;.md;.csv;.json;.xml",
            Priority = 30,
            Enabled = true
        },
        new AutoRuleModel
        {
            Name = Strings.DefaultRule_Media,
            TargetFenceTitle = Strings.DefaultFence_Media,
            Extensions = ".png;.jpg;.jpeg;.gif;.webp;.bmp;.svg;.ico;.mp4;.mkv;.mov;.mp3;.wav;.flac",
            Priority = 40,
            Enabled = true
        },
        new AutoRuleModel
        {
            Name = Strings.DefaultRule_Archives,
            TargetFenceTitle = Strings.DefaultFence_Archives,
            Extensions = ".zip;.7z;.rar;.tar;.gz;.iso",
            Priority = 50,
            Enabled = true
        },
        new AutoRuleModel
        {
            Name = Strings.DefaultRule_Others,
            TargetFenceTitle = Strings.DefaultFence_Others,
            MatchAllFallback = true,
            Priority = 999,
            Enabled = true
        }
    ];
}
