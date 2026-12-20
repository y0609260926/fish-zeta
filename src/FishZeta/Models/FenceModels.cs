using System.Text.Json.Serialization;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.Models;

[JsonConverter(typeof(JsonStringEnumConverter<FenceKind>))]
public enum FenceKind
{
    Virtual = 0,
    FolderPortal = 1,
    SmartQuery = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<SmartQueryKind>))]
public enum SmartQueryKind
{
    RecentModified = 0,
    BrokenShortcuts = 1,
    ByExtension = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<FenceSortMode>))]
public enum FenceSortMode
{
    Manual = 0,
    NameAsc = 1,
    NameDesc = 2,
    TypeAsc = 3,
    ModifiedDesc = 4,
    SizeDesc = 5,
    SizeAsc = 6,
    CreatedDesc = 7,
    ModifiedAsc = 8,
    TypeDesc = 9
}

[JsonConverter(typeof(JsonStringEnumConverter<ThemePreference>))]
public enum ThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<EdgeDockSide>))]
public enum EdgeDockSide
{
    None = 0,
    Left = 1,
    Right = 2,
    Top = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<FenceViewMode>))]
public enum FenceViewMode
{
    Icon = 0,
    List = 1
}

[JsonConverter(typeof(JsonStringEnumConverter<DesktopRightClickMode>))]
public enum DesktopRightClickMode
{
    FishZetaMenuWithNativeEntry = 0,
    DirectNativeMenu = 1
}

[JsonConverter(typeof(JsonStringEnumConverter<FenceCornerStyle>))]
public enum FenceCornerStyle
{
    Round = 0,
    RoundSmall = 1,
    DoNotRound = 2
}

public sealed class DesktopIconPos
{
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class FenceItemModel
{
    public string Path { get; set; } = string.Empty;
    public string? CustomName { get; set; }
}

public sealed class FenceTabModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = Strings.Fence_DefaultTabTitle;
    public FenceKind Kind { get; set; } = FenceKind.Virtual;
    public string? PortalPath { get; set; }
    public string PortalExtensionFilter { get; set; } = string.Empty;
    public bool PortalShowHidden { get; set; }
    public SmartQueryKind SmartQueryKind { get; set; } = SmartQueryKind.RecentModified;
    public string SmartQueryFilter { get; set; } = string.Empty;
    public int SmartQueryDays { get; set; } = 7;
    public string SmartQueryRoots { get; set; } = string.Empty;
    public bool SmartQueryRecursive { get; set; }
    public List<FenceItemModel> Items { get; set; } = [];
}

public sealed class MonitorFenceBounds
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double ExpandedHeight { get; set; }
    public bool IsRolledUp { get; set; }
    public int PageIndex { get; set; }
}

public sealed class AppFocusRuleModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProcessName { get; set; } = string.Empty;
    public bool HideAllFences { get; set; } = true;
    public string? HighlightFenceTitle { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class FenceModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = Strings.Fence_DefaultTitle;
    public FenceKind Kind { get; set; } = FenceKind.Virtual;
    public string? PortalPath { get; set; }
    public string PortalExtensionFilter { get; set; } = string.Empty;
    public bool PortalShowHidden { get; set; }
    public SmartQueryKind SmartQueryKind { get; set; } = SmartQueryKind.RecentModified;
    public string SmartQueryFilter { get; set; } = string.Empty;
    public int SmartQueryDays { get; set; } = 7;
    public string SmartQueryRoots { get; set; } = string.Empty;
    public bool SmartQueryRecursive { get; set; }
    public int PageIndex { get; set; }

    public double X { get; set; } = 80;
    public double Y { get; set; } = 80;
    public double Width { get; set; } = 320;
    public double Height { get; set; } = 240;
    public double ExpandedHeight { get; set; } = 240;
    public bool IsRolledUp { get; set; }
    public bool HoverPeekEnabled { get; set; } = true;
    public EdgeDockSide EdgeDockSide { get; set; } = EdgeDockSide.None;
    public bool EdgeAutoHideEnabled { get; set; }
    public bool FadeWhenInactive { get; set; }
    public double InactiveOpacity { get; set; } = 0.45;

    public bool FollowSystemTheme { get; set; } = true;
    public string BackgroundHex { get; set; } = ThemeService.DefaultDarkBgHex;
    public string HeaderHex { get; set; } = ThemeService.DefaultDarkHeaderHex;
    public string TextHex { get; set; } = ThemeService.DefaultDarkTextHex;
    public string BorderHex { get; set; } = ThemeService.DefaultDarkBorderHex;
    public double Opacity { get; set; } = 0.78;
    public bool EnableBlur { get; set; } = true;
    public int IconSize { get; set; } = 48;
    public FenceSortMode SortMode { get; set; } = FenceSortMode.Manual;
    public FenceViewMode ViewMode { get; set; } = FenceViewMode.Icon;
    public FenceCornerStyle CornerStyle { get; set; } = FenceCornerStyle.Round;
    public bool CenterIconsHorizontally { get; set; }

    public List<FenceItemModel> Items { get; set; } = [];
    public List<FenceTabModel> Tabs { get; set; } = [];
    public int ActiveTabIndex { get; set; }
}

public sealed class AutoRuleModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = Strings.Rules_DefaultRuleName;
    public string TargetFenceTitle { get; set; } = Strings.Rules_DefaultTargetFenceTitle;
    public string Extensions { get; set; } = string.Empty;
    public string NamePattern { get; set; } = string.Empty;
    public string ShortcutTargetPattern { get; set; } = string.Empty;
    public long? MinSizeBytes { get; set; }
    public long? MaxSizeBytes { get; set; }
    public int? MinAgeDays { get; set; }
    public int? MaxAgeDays { get; set; }
    public bool MatchAllConditions { get; set; }
    public bool MatchFolders { get; set; }
    public bool MatchAllFallback { get; set; }
    public bool IsExclude { get; set; }
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 100;
}

public sealed class AppConfig
{
    public int Version { get; set; } = 7;
    public bool IsLocked { get; set; }
    public bool AutoOrganizeEnabled { get; set; }
    public bool HideFencedNativeIcons { get; set; } = true;
    public bool TakeOverDesktopIcons { get; set; } = true;
    public bool ShowDesktopCanvasIcons { get; set; } = true;
    public bool ShowSystemDesktopIcons { get; set; } = true;
    public DesktopRightClickMode DesktopRightClickMode { get; set; } = DesktopRightClickMode.FishZetaMenuWithNativeEntry;
    public bool DoubleClickDesktopToHide { get; set; } = true;
    public bool IncludePublicDesktop { get; set; } = true;
    public int GridSnapSize { get; set; } = 12;
    public int EdgeSnapDistance { get; set; } = 14;
    public int DesktopIconSize { get; set; } = 48;
    public bool PauseInFullScreen { get; set; } = true;
    public bool EnableDiskThumbnailCache { get; set; } = true;
    public bool VerboseLoggingEnabled { get; set; }
    public bool CustomRulesConfigured { get; set; }
    public string ToggleFencesHotkey { get; set; } = "Alt+Shift+F";
    public string QuickSearchHotkey { get; set; } = "Alt+Shift+Space";
    public string ToggleRollUpAllHotkey { get; set; } = "Alt+Shift+R";
    public string ToggleLockHotkey { get; set; } = "Alt+Shift+L";
    public string NextPageHotkey { get; set; } = "Alt+Shift+Right";
    public string PrevPageHotkey { get; set; } = "Alt+Shift+Left";
    public string PeekFencesHotkey { get; set; } = "Alt+Shift+P";
    public int ActivePageIndex { get; set; }
    public int PageCount { get; set; } = 1;
    public ThemePreference ThemePreference { get; set; } = ThemePreference.System;
    public string Language { get; set; } = string.Empty;
    public bool ShowStartupSplash { get; set; } = true;
    public int BackupMaxRetention { get; set; } = 30;
    public int AutoBackupIntervalHours { get; set; }
    public bool EnableQuickLookIntegration { get; set; } = true;
    public bool EnableMonitorProfiles { get; set; } = true;
    public bool AutoHideOnFocusApp { get; set; }
    public bool AutoCheckUpdatesEnabled { get; set; } = true;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string? CustomUpdateFeedUrl { get; set; }

    public List<FenceModel> Fences { get; set; } = [];
    public List<AutoRuleModel> Rules { get; set; } = [];
    public List<AppFocusRuleModel> AppFocusRules { get; set; } = [];
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<int, string> PageNames { get; set; } = [];
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, Dictionary<string, MonitorFenceBounds>> MonitorProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, DesktopIconPos> DesktopIconPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, int> NativeHiddenAttributes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, DesktopIconPos> NativeIconPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a shallow copy with runtime-transient fields cleared for stable config hashing.
    /// </summary>
    internal AppConfig ShallowCloneWithoutTransients()
    {
        var clone = (AppConfig)MemberwiseClone();
        clone.NativeHiddenAttributes = new(StringComparer.OrdinalIgnoreCase);
        clone.NativeIconPositions = new(StringComparer.OrdinalIgnoreCase);
        clone.LastUpdateCheckUtc = null;
        return clone;
    }
}

public sealed class LayoutBackupMetadata
{
    public string FileName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public int FenceCount { get; set; }
    public int TotalItemCount { get; set; }
}

public sealed class LayoutBackupPackage
{
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string? ContentHash { get; set; }
    public int? FenceCount { get; set; }
    public int? TotalItemCount { get; set; }
    public AppConfig Config { get; set; } = new();
}

public sealed class MonitorDescriptor
{
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int WorkLeft { get; set; }
    public int WorkTop { get; set; }
    public int WorkWidth { get; set; }
    public int WorkHeight { get; set; }
    public int DpiPercentX { get; set; } = 100;
    public int DpiPercentY { get; set; } = 100;
    public bool IsPrimary { get; set; }
}

public sealed class MonitorTopologySnapshot
{
    public int MonitorCount { get; set; }
    public int PrimaryWidth { get; set; }
    public int PrimaryHeight { get; set; }
    public int PrimaryDpiPercent { get; set; } = 100;
    public string Signature { get; set; } = "default";
    public List<MonitorDescriptor> Monitors { get; set; } = [];

    public string ToLogString()
        => $"count={MonitorCount};primary={PrimaryWidth}x{PrimaryHeight}@{PrimaryDpiPercent}%;sig={Signature}";
}

public sealed class DesktopLayoutSnapshotPackage
{
    public int SnapshotVersion { get; set; } = 2;
    public string? ContentHash { get; set; }
    public DateTime SavedAt { get; set; } = DateTime.Now;
    public string? CapturedAtUtc { get; set; }
    public string? Phase { get; set; }
    public string? ShutdownReason { get; set; }
    public MonitorTopologySnapshot? DisplayTopology { get; set; }
    public bool AutoArrange { get; set; }
    public bool SnapToGrid { get; set; }
    public bool PendingRestoreAfterShutdown { get; set; }
    public List<string> PendingShutdownHiddenKeys { get; set; } = [];
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, DesktopIconPos> Positions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DiagnosticsReport
{
    public string AppVersion { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public DateTime GeneratedAt { get; set; } = DateTime.Now;
    public int FenceCount { get; set; }
    public int TotalItemCount { get; set; }
    public long CacheEntryCount { get; set; }
    public long? CacheEstimatedSize { get; set; }
    public long CacheHits { get; set; }
    public long CacheMisses { get; set; }
    public double CacheHitRate { get; set; }
    public int DiskThumbCount { get; set; }
    public long DiskThumbBytes { get; set; }
    public List<string> MonitorWorkAreas { get; set; } = [];
    public Dictionary<string, string> ActiveHotkeys { get; set; } = [];
}

public sealed record IpcCommandRequest(string Command, string? Arg = null);
public sealed record IpcCommandResponse(bool Ok, string Message);
