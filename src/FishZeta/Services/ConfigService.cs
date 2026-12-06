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
    private readonly object _fileLock = new();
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
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _configPath = Path.Combine(appData, "FishZeta", "config.json");
        }
    }

    public AppConfig Load()
    {
        if (!File.Exists(_configPath))
            return CreateDefaultConfig();

        byte[]? bytes = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                bytes = File.ReadAllBytes(_configPath);
                break;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                LogMessages.LogConfigLoadFailed(_logger, ex, _configPath);
                QuarantineCorruptConfigFile();
                return CreateDefaultConfig();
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
            config.TakeOverDesktopIcons = false;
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

        if (config.Rules.Count == 0 && !config.CustomRulesConfigured)
            config.Rules = CreateDefaultRules();

        config.ToggleFencesHotkey ??= "Alt+Shift+F";
        config.QuickSearchHotkey ??= "Alt+Shift+Space";
        config.ToggleRollUpAllHotkey ??= "Alt+Shift+R";
        config.ToggleLockHotkey ??= "Alt+Shift+L";
        config.NextPageHotkey ??= "Alt+Shift+Right";
        config.PrevPageHotkey ??= "Alt+Shift+Left";
        config.PageCount = Math.Clamp(config.PageCount, 1, 9);
        config.ActivePageIndex = Math.Clamp(config.ActivePageIndex, 0, config.PageCount - 1);
        config.AppFocusRules ??= [];
        config.MonitorProfiles = new Dictionary<string, Dictionary<string, MonitorFenceBounds>>(
            config.MonitorProfiles ?? [],
            StringComparer.OrdinalIgnoreCase);

        config.DesktopIconPositions = new Dictionary<string, DesktopIconPos>(
            config.DesktopIconPositions ?? [],
            StringComparer.OrdinalIgnoreCase);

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
            if (!Enum.IsDefined(fence.ViewMode))
                fence.ViewMode = FenceViewMode.Icon;
            if (!Enum.IsDefined(fence.CornerStyle))
                fence.CornerStyle = FenceCornerStyle.Round;

            fence.Items.RemoveAll(i => string.IsNullOrWhiteSpace(i.Path));
        }

        return config;
    }

    public static byte[] SerializeToBytes(AppConfig config)
        => JsonSerializer.SerializeToUtf8Bytes(config, FishZetaJsonContext.Default.AppConfig);

    public bool SaveBytesIfChanged(byte[] utf8JsonBytes, long? sequence = null)
        => SaveSpanIfChanged(utf8JsonBytes, sequence);

    public bool SaveSpanIfChanged(ReadOnlySpan<byte> utf8JsonBytes, long? sequence = null)
    {
        var hash = XxHash64.HashToUInt64(utf8JsonBytes);

        lock (_fileLock)
        {
            if (sequence is long seq)
            {
                if (seq < _committedSequence)
                    return false;
                _committedSequence = seq;
            }

            if (_lastSavedHash == hash && File.Exists(_configPath))
            {
                LogMessages.LogConfigSaveSkippedUnchanged(_logger, sequence);
                return false;
            }

            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tempPath = $"{_configPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(utf8JsonBytes);
                }
                File.Move(tempPath, _configPath, overwrite: true);
                _lastSavedHash = hash;
                return true;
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
        }
    }

    public bool SaveIfChanged(AppConfig config, long? sequence = null)
    {
        using var writer = new ArrayPoolBufferWriter<byte>(4096);
        using (var jsonWriter = new Utf8JsonWriter(writer, new JsonWriterOptions { Indented = true }))
        {
            JsonSerializer.Serialize(jsonWriter, config, FishZetaJsonContext.Default.AppConfig);
        }
        return SaveSpanIfChanged(writer.WrittenSpan, sequence ?? AllocateSaveSequence());
    }

    public void SaveBytes(byte[] utf8JsonBytes, long? sequence = null)
        => SaveSpanIfChanged(utf8JsonBytes, sequence);

    public void Save(AppConfig config, long? sequence = null)
        => SaveIfChanged(config, sequence);

    public static AppConfig CreateDefaultConfig()
    {
        var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
        return new AppConfig
        {
            Version = 6,
            IsLocked = false,
            AutoOrganizeEnabled = false,
            HideFencedNativeIcons = true,
            TakeOverDesktopIcons = false,
            ShowDesktopCanvasIcons = true,
            ShowSystemDesktopIcons = true,
            DesktopRightClickMode = DesktopRightClickMode.FishZetaMenuWithNativeEntry,
            DoubleClickDesktopToHide = true,
            IncludePublicDesktop = true,
            GridSnapSize = 12,
            EdgeSnapDistance = 14,
            DesktopIconSize = 48,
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
