using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fish.Precursor.Kernel.Models;
using Fish.Precursor.Promoter.Models;
using Fish.Precursor.Promoter.Services;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed record DesktopPageSlot(int Index, string DisplayName, bool IsActive);

public sealed record PromoterWarningCardModel(
    string Id,
    PromoterWarningSeverity Severity,
    string Title,
    string Message,
    string? ActionLabel,
    PromoterAction? Action,
    bool IsDismissible,
    bool RequireAcknowledge)
{
    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);
    public bool HasAction => Action is { Kind: not PromoterActionKind.None };
    public bool ShowDismissButton => IsDismissible && !RequireAcknowledge;
    public bool IsCritical => Severity == PromoterWarningSeverity.Critical;
    public bool IsWarningLevel => Severity == PromoterWarningSeverity.Warning;
    public bool IsNoticeLevel => Severity == PromoterWarningSeverity.Notice;
}

public sealed record PromoterFestivalCardModel(
    string Id,
    string Name,
    string Greeting,
    string? BadgeText,
    System.Windows.Media.Brush? AccentBrush,
    System.Windows.Media.Brush? AccentTintBrush,
    ImageSource? IconImage,
    string? ActionLabel,
    PromoterAction? Action,
    bool IsDismissible)
{
    public bool HasGreeting => !string.IsNullOrWhiteSpace(Greeting);
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);
    public bool HasCustomAccent => AccentBrush is not null;
    public bool HasIconImage => IconImage is not null;
    public bool HasAction => Action is { Kind: not PromoterActionKind.None };
}

public sealed record PromoterTipCardModel(
    string Id,
    string Title,
    string Message,
    string? ActionLabel,
    PromoterAction? Action,
    bool IsDismissible)
{
    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);
    public bool HasAction => Action is { Kind: not PromoterActionKind.None };
}

public sealed record PromoterMenuItemViewModel(
    string Id,
    string Title,
    string? Subtitle,
    string? BadgeText,
    string IconGlyph,
    ImageSource? IconImage,
    PromoterAction? Action)
{
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);
    public bool HasIconImage => IconImage is not null;
}

public sealed partial class TrayFlyoutViewModel : ObservableObject
{
    private readonly FenceManager _manager;
    private readonly Action _onExit;

    public event Action? RequestClose;

    public string AppVersion { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibilityTileLabel))]
    public partial bool AreFencesVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RollUpTileLabel))]
    public partial bool AreAllFencesRolledUp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockTileLabel))]
    public partial bool IsLocked { get; set; }

    [ObservableProperty]
    public partial bool HideFencedNativeIcons { get; set; }

    [ObservableProperty]
    public partial bool IsStartupEnabled { get; set; }

    [ObservableProperty]
    public partial bool VerboseLoggingEnabled { get; set; }

    [ObservableProperty]
    public partial int FenceCount { get; set; }

    [ObservableProperty]
    public partial string StatusSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FenceCountSummary { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuickSearchTooltip))]
    public partial string QuickSearchHotkey { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibilityTileTooltip))]
    public partial string ToggleFencesHotkey { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RollUpTileTooltip))]
    public partial string ToggleRollUpAllHotkey { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockTileTooltip))]
    public partial string ToggleLockHotkey { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeekTileTooltip))]
    public partial string PeekFencesHotkey { get; set; } = string.Empty;

    public BatchObservableCollection<DesktopPageSlot> PageSlots { get; } = [];

    [ObservableProperty]
    public partial bool IsToolsExpanded { get; set; }

    [ObservableProperty]
    public partial bool CanRemovePage { get; set; }

    [ObservableProperty]
    public partial bool IsPeekModeActive { get; set; }

    [ObservableProperty]
    public partial string UndoTooltip { get; set; } = Strings.Tray_UndoAction;

    [ObservableProperty]
    public partial string RedoTooltip { get; set; } = Strings.Tray_RedoAction;

    [ObservableProperty]
    public partial string PageSummary { get; set; } = "1/1";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoLayoutCommand))]
    public partial bool CanUndo { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RedoLayoutCommand))]
    public partial bool CanRedo { get; set; }

    [ObservableProperty]
    public partial bool HasAvailableUpdate { get; set; }

    [ObservableProperty]
    public partial string UpdateTooltip { get; set; } = Strings.Tray_CheckUpdates;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveWarning))]
    public partial PromoterWarningCardModel? ActiveWarning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveFestival))]
    public partial PromoterFestivalCardModel? ActiveFestival { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTip))]
    public partial PromoterTipCardModel? ActiveTip { get; set; }

    public BatchObservableCollection<PromoterMenuItemViewModel> PromoterMenus { get; } = [];
    public BatchObservableCollection<PromoterMenuItemViewModel> PromoterToolMenus { get; } = [];

    [ObservableProperty]
    public partial bool HasPromoterMenus { get; set; }

    [ObservableProperty]
    public partial bool HasPromoterToolMenus { get; set; }

    public bool HasActiveWarning => ActiveWarning is not null;
    public bool HasActiveFestival => ActiveFestival is not null;
    public bool HasActiveTip => ActiveTip is not null;

    public string VisibilityTileLabel => AreFencesVisible ? Strings.Tray_TileShowFences : Strings.Tray_TileFencesHidden;
    public string RollUpTileLabel => AreAllFencesRolledUp ? Strings.Tray_TileAllRolledUp : Strings.Tray_TileRollUpAll;
    public string LockTileLabel => IsLocked ? Strings.Tray_TilePositionLocked : Strings.Tray_TileLockPosition;

    public string QuickSearchTooltip => FormatActionTooltip(Strings.QuickSearch_WindowTitle, QuickSearchHotkey);
    public string VisibilityTileTooltip => FormatActionTooltip(VisibilityTileLabel, ToggleFencesHotkey);
    public string RollUpTileTooltip => FormatActionTooltip(RollUpTileLabel, ToggleRollUpAllHotkey);
    public string LockTileTooltip => FormatActionTooltip(LockTileLabel, ToggleLockHotkey);
    public string PeekTileTooltip => FormatActionTooltip(Strings.Tray_PeekFences, PeekFencesHotkey);

    private static string FormatActionTooltip(string label, string hotkey)
        => string.IsNullOrWhiteSpace(hotkey) ? label : $"{label} ({hotkey})";

    public TrayFlyoutViewModel(FenceManager manager, Action onExit)
    {
        _manager = manager;
        _onExit = onExit;

        AppVersion = string.Format(Strings.Tray_VersionFormat, AppVersionInfo.FromAssembly().DisplayText);

        IsStartupEnabled = StartupService.IsEnabled();
        RefreshState(refreshStartup: false);
    }

    public void RefreshState(bool collapseTools = false, bool refreshStartup = false)
    {
        var cfg = _manager.Config;
        FenceCount = _manager.FenceCount;
        AreFencesVisible = _manager.AreFencesVisible;
        AreAllFencesRolledUp = _manager.AreAllFencesRolledUp;
        IsLocked = _manager.IsLocked;
        IsPeekModeActive = _manager.IsPeekModeActive;
        HideFencedNativeIcons = cfg.HideFencedNativeIcons;
        if (refreshStartup)
            IsStartupEnabled = StartupService.IsEnabled();
        VerboseLoggingEnabled = cfg.VerboseLoggingEnabled;
        QuickSearchHotkey = cfg.QuickSearchHotkey;
        ToggleFencesHotkey = cfg.ToggleFencesHotkey;
        ToggleRollUpAllHotkey = cfg.ToggleRollUpAllHotkey;
        ToggleLockHotkey = cfg.ToggleLockHotkey;
        PeekFencesHotkey = cfg.PeekFencesHotkey;
        PageSummary = $"{_manager.ActivePageIndex + 1}/{_manager.PageCount}";
        CanRemovePage = _manager.PageCount > 1;
        RebuildPageSlots(_manager.PageCount, _manager.ActivePageIndex);
        CanUndo = _manager.CanUndo;
        CanRedo = _manager.CanRedo;
        UndoTooltip = _manager.CanUndo && !string.IsNullOrWhiteSpace(_manager.PeekUndoLabel)
            ? $"{Strings.Tray_UndoAction}: {_manager.PeekUndoLabel} ({_manager.UndoCount})"
            : Strings.Tray_UndoAction;
        RedoTooltip = _manager.CanRedo && !string.IsNullOrWhiteSpace(_manager.PeekRedoLabel)
            ? $"{Strings.Tray_RedoAction}: {_manager.PeekRedoLabel} ({_manager.RedoCount})"
            : Strings.Tray_RedoAction;
        HasAvailableUpdate = _manager.HasAvailableUpdate;
        UpdateTooltip = _manager.HasAvailableUpdate && !string.IsNullOrWhiteSpace(_manager.AvailableUpdateVersion)
            ? string.Format(Strings.Tray_UpdateAvailableTooltipFormat, _manager.AvailableUpdateVersion)
            : Strings.Tray_CheckUpdates;
        FenceCountSummary = string.Format(Strings.Tray_FenceCountFormat, FenceCount);
        StatusSummary = string.Format(
            Strings.Tray_StatusSummaryFormat,
            FenceCount,
            AreFencesVisible ? Strings.Tray_StatusVisible : Strings.Tray_StatusHidden,
            IsLocked ? Strings.Tray_StatusLockedSuffix : string.Empty);

        RefreshPromoterState();

        if (collapseTools)
            IsToolsExpanded = false;
    }

    private void RefreshPromoterState()
    {
        var promoter = _manager.PromoterService;
        if (promoter is null || !_manager.Config.EnableRemotePromotions)
        {
            ActiveWarning = null;
            ActiveFestival = null;
            ActiveTip = null;
            PromoterMenus.ReplaceAll([]);
            PromoterToolMenus.ReplaceAll([]);
            HasPromoterMenus = false;
            HasPromoterToolMenus = false;
            return;
        }

        var context = _manager.CreatePromoterContext();
        var locale = context.Locale;

        var inlineWarning = promoter.GetActiveWarnings(context: context)
            .FirstOrDefault(w => w.Presentation is PromoterPresentation.Banner or PromoterPresentation.Inline);
        ActiveWarning = inlineWarning is null
            ? null
            : new PromoterWarningCardModel(
                Id: inlineWarning.Id,
                Severity: inlineWarning.Severity,
                Title: PromoterLocalizer.Resolve(inlineWarning.Title, inlineWarning.TitleI18n, locale),
                Message: PromoterLocalizer.Resolve(inlineWarning.Message, inlineWarning.MessageI18n, locale),
                ActionLabel: ResolveActionLabel(inlineWarning.Action, locale),
                Action: inlineWarning.Action,
                IsDismissible: inlineWarning.Dismissible,
                RequireAcknowledge: inlineWarning.RequireAcknowledge);

        var festival = promoter.GetPrimaryFestival(context: context);
        if (festival is null)
        {
            ActiveFestival = null;
        }
        else
        {
            System.Windows.Media.Brush? accentBrush = null;
            System.Windows.Media.Brush? tintBrush = null;
            if (BrushHelper.TryParseColor(festival.AccentHex, out var accentColor))
            {
                accentBrush = BrushHelper.CreateFrozenBrush(accentColor);
                tintBrush = BrushHelper.CreateFrozenBrush(
                    System.Windows.Media.Color.FromArgb(0x22, accentColor.R, accentColor.G, accentColor.B));
            }

            var iconPath = !string.IsNullOrWhiteSpace(festival.IconAssetId)
                ? promoter.TryGetCachedAssetPath(festival.IconAssetId)
                : null;

            ActiveFestival = new PromoterFestivalCardModel(
                Id: festival.Id,
                Name: PromoterLocalizer.Resolve(festival.Name, festival.NameI18n, locale),
                Greeting: PromoterLocalizer.Resolve(festival.Greeting, festival.GreetingI18n, locale),
                BadgeText: PromoterLocalizer.Resolve(festival.BadgeText, festival.BadgeTextI18n, locale),
                AccentBrush: accentBrush,
                AccentTintBrush: tintBrush,
                IconImage: TryLoadFrozenImage(iconPath),
                ActionLabel: ResolveActionLabel(festival.Action, locale),
                Action: festival.Action,
                IsDismissible: festival.Dismissible);
        }

        var inlineTip = promoter.GetActiveTips(context: context)
            .FirstOrDefault(t => t.Presentation is PromoterPresentation.Inline or PromoterPresentation.Banner);
        ActiveTip = inlineTip is null
            ? null
            : new PromoterTipCardModel(
                Id: inlineTip.Id,
                Title: PromoterLocalizer.Resolve(inlineTip.Title, inlineTip.TitleI18n, locale),
                Message: PromoterLocalizer.Resolve(inlineTip.Message, inlineTip.MessageI18n, locale),
                ActionLabel: ResolveActionLabel(inlineTip.Action, locale),
                Action: inlineTip.Action,
                IsDismissible: inlineTip.Dismissible);

        var mainMenus = promoter.GetMenuItems(PromoterMenuPlacement.TrayFlyout, context)
            .Select(m => CreateMenuItemViewModel(m, promoter, locale))
            .ToList();
        PromoterMenus.ReplaceAll(mainMenus);
        HasPromoterMenus = mainMenus.Count > 0;

        var toolMenus = promoter.GetMenuItems(PromoterMenuPlacement.TrayTools, context)
            .Select(m => CreateMenuItemViewModel(m, promoter, locale))
            .ToList();
        PromoterToolMenus.ReplaceAll(toolMenus);
        HasPromoterToolMenus = toolMenus.Count > 0;
    }

    private static PromoterMenuItemViewModel CreateMenuItemViewModel(
        PromoterMenuItem item,
        Fish.Precursor.Promoter.Contracts.IPromoterService promoter,
        string? locale)
    {
        var iconPath = !string.IsNullOrWhiteSpace(item.IconAssetId)
            ? promoter.TryGetCachedAssetPath(item.IconAssetId)
            : null;
        var subtitle = PromoterLocalizer.Resolve(item.Subtitle, item.SubtitleI18n, locale);
        var badge = PromoterLocalizer.Resolve(item.BadgeText, item.BadgeTextI18n, locale);
        var glyph = string.IsNullOrWhiteSpace(item.IconGlyph) ? "\uE8A7" : item.IconGlyph.Trim();

        return new PromoterMenuItemViewModel(
            Id: item.Id,
            Title: PromoterLocalizer.Resolve(item.Title, item.TitleI18n, locale),
            Subtitle: string.IsNullOrWhiteSpace(subtitle) ? null : subtitle,
            BadgeText: string.IsNullOrWhiteSpace(badge) ? null : badge,
            IconGlyph: glyph,
            IconImage: TryLoadFrozenImage(iconPath),
            Action: item.Action);
    }

    private static string? ResolveActionLabel(PromoterAction? action, string? locale)
    {
        if (action is null || action.Kind == PromoterActionKind.None)
            return null;

        var label = PromoterLocalizer.Resolve(action.Label, action.LabelI18n, locale);
        return string.IsNullOrWhiteSpace(label) ? Strings.Promoter_LearnMoreAction : label;
    }

    private static ImageSource? TryLoadFrozenImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 32;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void RebuildPageSlots(int pageCount, int activePageIndex)
    {
        var count = Math.Max(1, pageCount);
        var slots = new List<DesktopPageSlot>(count);
        for (var i = 0; i < count; i++)
            slots.Add(new DesktopPageSlot(i, _manager.GetPageDisplayName(i), i == activePageIndex));
        PageSlots.ReplaceAll(slots);
    }

    private void CloseAndRun(Action action)
    {
        RequestClose?.Invoke();
        action();
    }

    [RelayCommand]
    private void OpenQuickSearch() => CloseAndRun(() => _manager.OpenQuickSearch());

    [RelayCommand]
    private void CreateVirtualFence() => CloseAndRun(() => _manager.CreateVirtualFence());

    [RelayCommand]
    private void CreateFolderPortalFence() => CloseAndRun(() => _manager.CreateFolderPortalFence());

    [RelayCommand]
    private void CreateSmartFence() => CloseAndRun(() => _manager.CreateSmartQueryFence());

    [RelayCommand]
    private void CreatePerfWidget() => CloseAndRun(() => _manager.CreateWidget(PrecursorWidgetKind.SystemPerf));

    [RelayCommand]
    private void CreateWeatherWidget() => CloseAndRun(() => _manager.CreateWidget(PrecursorWidgetKind.Weather));

    [RelayCommand]
    private void PrevDesktopPage()
    {
        _manager.PrevPage();
        RefreshState();
    }

    [RelayCommand]
    private void NextDesktopPage()
    {
        _manager.NextPage();
        RefreshState();
    }

    [RelayCommand]
    private void SwitchToPage(int pageIndex)
    {
        _manager.SwitchToPage(pageIndex);
        RefreshState();
    }

    [RelayCommand]
    private void AddDesktopPage()
    {
        _manager.AddDesktopPage();
        RefreshState();
    }

    [RelayCommand]
    private void RemoveCurrentPage()
    {
        _manager.RemoveCurrentPage();
        RefreshState();
    }

    [RelayCommand]
    private void TogglePeekFences() => CloseAndRun(() => _manager.TogglePeekFences());

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void UndoLayout()
    {
        _manager.UndoLayoutAction();
        RefreshState();
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void RedoLayout()
    {
        _manager.RedoLayoutAction();
        RefreshState();
    }

    [RelayCommand]
    private void OrganizeDesktopNow() => CloseAndRun(() => _manager.OrganizeDesktopNow());

    [RelayCommand]
    private void OpenRulesAndSettings() => CloseAndRun(() => _manager.OpenRulesAndSettings());

    [RelayCommand]
    private void OpenBackupManager() => CloseAndRun(() => _manager.OpenBackupManager());

    [RelayCommand]
    private void OpenAbout() => CloseAndRun(() => _manager.OpenAbout());

    [RelayCommand]
    private void CheckForUpdates() => CloseAndRun(() => _manager.OpenAbout(triggerUpdateCheck: !_manager.HasAvailableUpdate));

    [RelayCommand]
    private void ExitApp() => CloseAndRun(_onExit);

    [RelayCommand]
    private void SyncNativeIconsNow() => CloseAndRun(() => _manager.SyncNativeIconsNow());

    [RelayCommand]
    private void RestoreAllParkedNativeIconsNow() => CloseAndRun(() => _manager.RestoreAllParkedNativeIconsNow());

    [RelayCommand]
    private void PruneAllBrokenItems() => CloseAndRun(() => _manager.PruneAllBrokenItems());

    [RelayCommand]
    private void ClearIconCache() => CloseAndRun(() => _manager.ClearIconCache());

    [RelayCommand]
    private void SaveNativeDesktopSnapshot() => CloseAndRun(() => _manager.SaveNativeDesktopSnapshot());

    [RelayCommand]
    private void RestoreNativeDesktopSnapshot() => CloseAndRun(() => _manager.RestoreNativeDesktopSnapshot());

    [RelayCommand]
    private void OpenLogDirectory() => CloseAndRun(() => _manager.OpenLogDirectory());

    [RelayCommand]
    private void ExportDiagnosticsZip() => CloseAndRun(() => _manager.ExportDiagnosticsZip());

    [RelayCommand]
    private void RestartAsAdministrator() => CloseAndRun(() => _manager.RestartAsAdministrator(_onExit));

    [RelayCommand]
    private void ToggleFencesVisibility()
    {
        _manager.ToggleFencesVisibility();
        RefreshState();
    }

    [RelayCommand]
    private void ToggleRollUpAll()
    {
        _manager.ToggleRollUpAllFences();
        RefreshState();
    }

    [RelayCommand]
    private void ToggleLock()
    {
        _manager.ToggleLock();
        RefreshState();
    }

    [RelayCommand]
    private void ToggleHideFencedNativeIcons()
    {
        _manager.ToggleHideFencedNativeIcons();
        RefreshState();
    }

    [RelayCommand]
    private void ToggleStartup()
    {
        _manager.ToggleStartup();
        RefreshState(refreshStartup: true);
    }

    [RelayCommand]
    private void ToggleToolsExpanded()
    {
        IsToolsExpanded = !IsToolsExpanded;
    }

    [RelayCommand]
    private void ToggleVerboseLogging()
    {
        _manager.ToggleVerboseLogging();
        RefreshState();
    }

    [RelayCommand]
    private void ExecutePromoterAction(PromoterAction? action)
    {
        if (action is null || action.Kind == PromoterActionKind.None)
            return;

        CloseAndRun(() => _manager.ExecutePromoterAction(action));
    }

    [RelayCommand]
    private void DismissPromoterItem(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return;

        _manager.DismissPromoterItem(itemId);
        RefreshState();
    }

    [RelayCommand]
    private void AcknowledgePromoterWarning(string? warningId)
    {
        if (string.IsNullOrWhiteSpace(warningId))
            return;

        _manager.AcknowledgePromoterWarning(warningId);
        RefreshState();
    }
}
