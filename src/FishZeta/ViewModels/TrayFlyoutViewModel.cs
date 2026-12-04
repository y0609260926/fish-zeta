using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed partial class TrayFlyoutViewModel : ObservableObject
{
    private readonly FenceManager _manager;
    private readonly Action _onExit;

    public event Action? RequestClose;

    public string AppVersion { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibilityTileLabel))]
    private bool _areFencesVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RollUpTileLabel))]
    private bool _areAllFencesRolledUp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockTileLabel))]
    private bool _isLocked;

    [ObservableProperty]
    private bool _hideFencedNativeIcons;

    [ObservableProperty]
    private bool _isStartupEnabled;

    [ObservableProperty]
    private bool _verboseLoggingEnabled;

    [ObservableProperty]
    private bool _isFishZetaRightClickMode;

    [ObservableProperty]
    private bool _isDirectNativeRightClickMode;

    [ObservableProperty]
    private int _fenceCount;

    [ObservableProperty]
    private string _statusSummary = string.Empty;

    [ObservableProperty]
    private string _quickSearchHotkey = string.Empty;

    [ObservableProperty]
    private string _toggleFencesHotkey = string.Empty;

    [ObservableProperty]
    private string _toggleRollUpAllHotkey = string.Empty;

    [ObservableProperty]
    private string _toggleLockHotkey = string.Empty;

    [ObservableProperty]
    private bool _isToolsExpanded;

    [ObservableProperty]
    private string _pageSummary = "1/1";

    [ObservableProperty]
    private bool _canUndo;

    [ObservableProperty]
    private bool _canRedo;

    [ObservableProperty]
    private bool _hasAvailableUpdate;

    [ObservableProperty]
    private string _updateTooltip = Strings.Tray_CheckUpdates;

    public string VisibilityTileLabel => AreFencesVisible ? Strings.Tray_TileShowFences : Strings.Tray_TileFencesHidden;
    public string RollUpTileLabel => AreAllFencesRolledUp ? Strings.Tray_TileAllRolledUp : Strings.Tray_TileRollUpAll;
    public string LockTileLabel => IsLocked ? Strings.Tray_TilePositionLocked : Strings.Tray_TileLockPosition;

    public TrayFlyoutViewModel(FenceManager manager, Action onExit)
    {
        _manager = manager;
        _onExit = onExit;

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        AppVersion = version is not null ? string.Format(Strings.Tray_VersionFormat, version.ToString(3)) : Strings.Tray_VersionFallback;

        IsStartupEnabled = StartupService.IsEnabled();
        RefreshState();
    }

    public void RefreshState(bool collapseTools = false)
    {
        var cfg = _manager.Config;
        FenceCount = _manager.FenceCount;
        AreFencesVisible = _manager.AreFencesVisible;
        AreAllFencesRolledUp = _manager.AreAllFencesRolledUp;
        IsLocked = _manager.IsLocked;
        HideFencedNativeIcons = cfg.HideFencedNativeIcons;
        if (collapseTools)
            IsStartupEnabled = StartupService.IsEnabled();
        VerboseLoggingEnabled = cfg.VerboseLoggingEnabled;
        IsFishZetaRightClickMode = cfg.DesktopRightClickMode == DesktopRightClickMode.FishZetaMenuWithNativeEntry;
        IsDirectNativeRightClickMode = cfg.DesktopRightClickMode == DesktopRightClickMode.DirectNativeMenu;
        QuickSearchHotkey = cfg.QuickSearchHotkey;
        ToggleFencesHotkey = cfg.ToggleFencesHotkey;
        ToggleRollUpAllHotkey = cfg.ToggleRollUpAllHotkey;
        ToggleLockHotkey = cfg.ToggleLockHotkey;
        PageSummary = $"{_manager.ActivePageIndex + 1}/{_manager.PageCount}";
        CanUndo = _manager.CanUndo;
        CanRedo = _manager.CanRedo;
        HasAvailableUpdate = _manager.HasAvailableUpdate;
        UpdateTooltip = _manager.HasAvailableUpdate && !string.IsNullOrWhiteSpace(_manager.AvailableUpdateVersion)
            ? string.Format(Strings.Tray_UpdateAvailableTooltipFormat, _manager.AvailableUpdateVersion)
            : Strings.Tray_CheckUpdates;
        StatusSummary = string.Format(
            Strings.Tray_StatusSummaryFormat,
            FenceCount,
            AreFencesVisible ? Strings.Tray_StatusVisible : Strings.Tray_StatusHidden,
            IsLocked ? Strings.Tray_StatusLockedSuffix : string.Empty);

        if (collapseTools)
            IsToolsExpanded = false;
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
    private void NextDesktopPage()
    {
        _manager.NextPage();
        RefreshState();
    }

    [RelayCommand]
    private void AddDesktopPage()
    {
        _manager.AddDesktopPage();
        RefreshState();
    }

    [RelayCommand]
    private void UndoLayout()
    {
        _manager.UndoLayoutAction();
        RefreshState();
    }

    [RelayCommand]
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
        IsStartupEnabled = StartupService.IsEnabled();
        RefreshState();
    }

    [RelayCommand]
    private void SelectFishZetaRightClickMode()
    {
        _manager.SetDesktopRightClickMode(DesktopRightClickMode.FishZetaMenuWithNativeEntry);
        RefreshState();
    }

    [RelayCommand]
    private void SelectDirectNativeRightClickMode()
    {
        _manager.SetDesktopRightClickMode(DesktopRightClickMode.DirectNativeMenu);
        RefreshState();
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
}
