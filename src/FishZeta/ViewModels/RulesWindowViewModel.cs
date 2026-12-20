using System.ComponentModel.DataAnnotations;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed partial class RulesWindowViewModel : ValidatableViewModelBase
{
    private readonly AppConfig _config;
    private readonly Action<IReadOnlyList<AutoRuleModel>> _onOrganizeNow;
    private readonly bool _initialRunAtStartup;

    public BatchObservableCollection<AutoRuleModel> Rules { get; }
    public BatchObservableCollection<AppFocusRuleModel> AppFocusRules { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveRuleUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveRuleDownCommand))]
    private AutoRuleModel? _selectedRule;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteFocusRuleCommand))]
    private AppFocusRuleModel? _selectedFocusRule;

    [ObservableProperty]
    private bool _hideFencedNativeIcons;

    partial void OnHideFencedNativeIconsChanged(bool value)
    {
        TakeOverDesktopIcons = value;
    }

    [ObservableProperty]
    private bool _takeOverDesktopIcons;

    [ObservableProperty]
    private bool _showSystemDesktopIcons;

    [ObservableProperty]
    private bool _showDesktopCanvasIcons;

    [ObservableProperty]
    private bool _autoOrganizeEnabled;

    [ObservableProperty]
    private bool _doubleClickDesktopToHide;

    [ObservableProperty]
    private bool _runAtStartup;

    [ObservableProperty]
    private bool _autoCheckUpdatesEnabled;

    [ObservableProperty]
    private bool _includePublicDesktop;

    [ObservableProperty]
    private bool _pauseInFullScreen;

    [ObservableProperty]
    private bool _enableDiskThumbnailCache;

    [ObservableProperty]
    private bool _enableMonitorProfiles;

    [ObservableProperty]
    private bool _autoHideOnFocusApp;

    [ObservableProperty]
    private bool _showStartupSplash;

    [ObservableProperty]
    private bool _enableQuickLookIntegration;

    [ObservableProperty]
    private int _desktopRightClickModeIndex;

    [ObservableProperty]
    private int _themePreferenceIndex;

    [ObservableProperty]
    private int _languageIndex;

    [ObservableProperty]
    private string _backupMaxRetentionText = "30";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateGridSnapText))]
    private string _gridSnapText = "12";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateEdgeSnapText))]
    private string _edgeSnapText = "14";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateHotkey))]
    private string _toggleFencesHotkey = "Alt+Shift+F";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateHotkey))]
    private string _quickSearchHotkey = "Alt+Shift+Space";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateHotkey))]
    private string _toggleRollUpAllHotkey = "Alt+Shift+R";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateHotkey))]
    private string _toggleLockHotkey = "Alt+Shift+L";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateHotkey))]
    private string _nextPageHotkey = "Alt+Shift+Right";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateHotkey))]
    private string _prevPageHotkey = "Alt+Shift+Left";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(RulesWindowViewModel), nameof(ValidateHotkey))]
    private string _peekFencesHotkey = "Alt+Shift+P";

    public RulesWindowViewModel(AppConfig config, Action<IReadOnlyList<AutoRuleModel>> onOrganizeNow)
    {
        _config = config;
        _onOrganizeNow = onOrganizeNow;

        Rules = [];
        Rules.AddRange(
            config.Rules.OrderBy(r => r.Priority).Select(r => new AutoRuleModel
            {
                Id = r.Id,
                Name = r.Name,
                TargetFenceTitle = r.TargetFenceTitle,
                Extensions = r.Extensions,
                NamePattern = r.NamePattern,
                ShortcutTargetPattern = r.ShortcutTargetPattern,
                MinSizeBytes = r.MinSizeBytes,
                MaxSizeBytes = r.MaxSizeBytes,
                MinAgeDays = r.MinAgeDays,
                MaxAgeDays = r.MaxAgeDays,
                MatchAllConditions = r.MatchAllConditions,
                MatchFolders = r.MatchFolders,
                MatchAllFallback = r.MatchAllFallback,
                IsExclude = r.IsExclude,
                Enabled = r.Enabled,
                Priority = r.Priority
            }));

        AppFocusRules = [];
        AppFocusRules.AddRange(
            (config.AppFocusRules ?? []).Select(r => new AppFocusRuleModel
            {
                Id = r.Id,
                ProcessName = r.ProcessName,
                HideAllFences = r.HideAllFences,
                HighlightFenceTitle = r.HighlightFenceTitle,
                Enabled = r.Enabled
            }));

        _hideFencedNativeIcons = config.HideFencedNativeIcons;
        _takeOverDesktopIcons = config.TakeOverDesktopIcons;
        _showSystemDesktopIcons = config.ShowSystemDesktopIcons;
        _showDesktopCanvasIcons = config.ShowDesktopCanvasIcons;
        _autoOrganizeEnabled = config.AutoOrganizeEnabled;
        _doubleClickDesktopToHide = config.DoubleClickDesktopToHide;
        _initialRunAtStartup = StartupService.IsEnabled();
        _runAtStartup = _initialRunAtStartup;
        _autoCheckUpdatesEnabled = config.AutoCheckUpdatesEnabled;
        _includePublicDesktop = config.IncludePublicDesktop;
        _pauseInFullScreen = config.PauseInFullScreen;
        _enableDiskThumbnailCache = config.EnableDiskThumbnailCache;
        _enableMonitorProfiles = config.EnableMonitorProfiles;
        _autoHideOnFocusApp = config.AutoHideOnFocusApp;
        _showStartupSplash = config.ShowStartupSplash;
        _enableQuickLookIntegration = config.EnableQuickLookIntegration;
        _backupMaxRetentionText = config.BackupMaxRetention.ToString();
        _themePreferenceIndex = (int)config.ThemePreference;
        _languageIndex = config.Language?.Trim().ToLowerInvariant() switch
        {
            "zh-cn" => 1,
            "en-us" or "en" => 2,
            _ => 0
        };
        _desktopRightClickModeIndex = config.DesktopRightClickMode == DesktopRightClickMode.DirectNativeMenu ? 1 : 0;
        _gridSnapText = config.GridSnapSize.ToString();
        _edgeSnapText = config.EdgeSnapDistance.ToString();
        _toggleFencesHotkey = config.ToggleFencesHotkey;
        _quickSearchHotkey = config.QuickSearchHotkey;
        _toggleRollUpAllHotkey = config.ToggleRollUpAllHotkey;
        _toggleLockHotkey = config.ToggleLockHotkey;
        _nextPageHotkey = config.NextPageHotkey;
        _prevPageHotkey = config.PrevPageHotkey;
        _peekFencesHotkey = config.PeekFencesHotkey;

        ValidateAllProperties();
    }

    public static ValidationResult? ValidateGridSnapText(string? text, ValidationContext _)
    {
        if (!int.TryParse(text, out var val) || val < 1 || val > 64)
            return new ValidationResult(Strings.Rules_ValidationGridSnap);
        return ValidationResult.Success;
    }

    public static ValidationResult? ValidateEdgeSnapText(string? text, ValidationContext _)
    {
        if (!int.TryParse(text, out var val) || val < 0 || val > 48)
            return new ValidationResult(Strings.Rules_ValidationEdgeSnap);
        return ValidationResult.Success;
    }

    public static ValidationResult? ValidateHotkey(string? text, ValidationContext context)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ValidationResult.Success; // Empty disables hotkey

        if (!GlobalHotkeyService.IsValidHotkey(text))
            return new ValidationResult(string.Format(Strings.Rules_ValidationHotkeyInvalidFormat, text));

        if (context.ObjectInstance is RulesWindowViewModel vm)
        {
            var normalized = text.Trim();
            var all = new[]
            {
                vm.ToggleFencesHotkey,
                vm.QuickSearchHotkey,
                vm.ToggleRollUpAllHotkey,
                vm.ToggleLockHotkey,
                vm.NextPageHotkey,
                vm.PrevPageHotkey,
                vm.PeekFencesHotkey
            };
            var matchCount = all.Count(h => !string.IsNullOrWhiteSpace(h) && h.Trim().Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (matchCount > 1)
                return new ValidationResult(string.Format(Strings.Notify_HotkeyConflictBodyFormat, normalized));
        }

        return ValidationResult.Success;
    }

    [RelayCommand]
    public void AddRule()
    {
        var maxPriority = Rules.Count > 0 ? Rules.Max(r => r.Priority) : 0;
        var rule = new AutoRuleModel
        {
            Name = Strings.Rules_DefaultCustomRuleName,
            TargetFenceTitle = Strings.Rules_DefaultNewGroupTitle,
            Extensions = ".txt;.log",
            Priority = Math.Min(900, maxPriority + 10),
            Enabled = true
        };
        Rules.Add(rule);
        SelectedRule = rule;
    }

    private bool CanDeleteRule() => SelectedRule is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteRule))]
    public void DeleteRule()
    {
        if (SelectedRule is not null)
        {
            Rules.Remove(SelectedRule);
            SelectedRule = null;
        }
    }

    private bool CanMoveRuleUp() => SelectedRule is not null && Rules.IndexOf(SelectedRule) > 0;
    private bool CanMoveRuleDown() => SelectedRule is not null && Rules.IndexOf(SelectedRule) >= 0 && Rules.IndexOf(SelectedRule) < Rules.Count - 1;

    [RelayCommand(CanExecute = nameof(CanMoveRuleUp))]
    public void MoveRuleUp()
    {
        if (SelectedRule is null)
            return;
        var idx = Rules.IndexOf(SelectedRule);
        if (idx <= 0)
            return;
        var item = SelectedRule;
        Rules.Move(idx, idx - 1);
        ReindexRulePriorities();
        SelectedRule = item;
        MoveRuleUpCommand.NotifyCanExecuteChanged();
        MoveRuleDownCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanMoveRuleDown))]
    public void MoveRuleDown()
    {
        if (SelectedRule is null)
            return;
        var idx = Rules.IndexOf(SelectedRule);
        if (idx < 0 || idx >= Rules.Count - 1)
            return;
        var item = SelectedRule;
        Rules.Move(idx, idx + 1);
        ReindexRulePriorities();
        SelectedRule = item;
        MoveRuleUpCommand.NotifyCanExecuteChanged();
        MoveRuleDownCommand.NotifyCanExecuteChanged();
    }

    private void ReindexRulePriorities()
    {
        for (var i = 0; i < Rules.Count; i++)
            Rules[i].Priority = (i + 1) * 10;
    }

    [RelayCommand]
    public void AddFocusRule()
    {
        var rule = new AppFocusRuleModel
        {
            ProcessName = "obs64",
            HideAllFences = true,
            HighlightFenceTitle = null,
            Enabled = true
        };
        AppFocusRules.Add(rule);
        SelectedFocusRule = rule;
    }

    private bool CanDeleteFocusRule() => SelectedFocusRule is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteFocusRule))]
    public void DeleteFocusRule()
    {
        if (SelectedFocusRule is not null)
        {
            AppFocusRules.Remove(SelectedFocusRule);
            SelectedFocusRule = null;
        }
    }

    [RelayCommand]
    public void ResetDefaults()
    {
        Rules.ReplaceAll(ConfigService.CreateDefaultRules());
    }

    [RelayCommand]
    public void OrganizeNow()
        => _onOrganizeNow(Rules.OrderBy(r => r.Priority).ToList());

    public string? ValidateRulesBeforeSave()
    {
        foreach (var rule in Rules)
        {
            if (!rule.Enabled)
                continue;
            if (!PatternRuleMatcher.TryValidatePattern(rule.NamePattern, out var err))
                return $"[{rule.Name}] {err}";
        }
        return null;
    }

    public string BuildOrganizePreviewText()
    {
        var includePublic = NativeDesktopIconController.ShouldIncludePublicDesktopForOrganize(
            IncludePublicDesktop,
            TakeOverDesktopIcons,
            HideFencedNativeIcons);
        var entries = AutoRuleEngine.ScanDesktopEntries(includePublic, _config.NativeHiddenAttributes);
        var preview = AutoRuleEngine.PreviewOrganize(entries, _config, Rules.OrderBy(r => r.Priority).ToList());
        if (preview.Count == 0)
            return Strings.Rules_PreviewEmpty;

        var sb = new System.Text.StringBuilder();
        var grouped = preview.Where(p => !p.IsExcluded).GroupBy(p => p.TargetFenceTitle, StringComparer.OrdinalIgnoreCase);
        foreach (var g in grouped)
        {
            sb.AppendLine($"[{g.Key}] ({g.Count()})");
            foreach (var item in g.Take(15))
                sb.AppendLine($"  • {System.IO.Path.GetFileName(item.Path)}  ({item.RuleName})");
            if (g.Count() > 15)
                sb.AppendLine($"  ... +{g.Count() - 15}");
        }

        var excluded = preview.Where(p => p.IsExcluded).ToList();
        if (excluded.Count > 0)
        {
            sb.AppendLine($"[{Strings.Rules_PreviewExcludedLabel}] ({excluded.Count})");
            foreach (var item in excluded.Take(10))
                sb.AppendLine($"  × {System.IO.Path.GetFileName(item.Path)}  ({item.RuleName})");
        }

        return sb.ToString().TrimEnd();
    }

    public bool ApplyToConfig()
    {
        ValidateAllProperties();
        if (HasErrors)
            return false;

        _config.Rules = Rules.OrderBy(r => r.Priority).ToList();
        _config.AppFocusRules = AppFocusRules
            .Where(r => !string.IsNullOrWhiteSpace(r.ProcessName))
            .ToList();
        _config.CustomRulesConfigured = true;
        _config.HideFencedNativeIcons = HideFencedNativeIcons;
        _config.TakeOverDesktopIcons = HideFencedNativeIcons;
        _config.ShowSystemDesktopIcons = ShowSystemDesktopIcons;
        _config.ShowDesktopCanvasIcons = ShowDesktopCanvasIcons;
        _config.AutoOrganizeEnabled = AutoOrganizeEnabled;
        _config.DoubleClickDesktopToHide = DoubleClickDesktopToHide;
        _config.IncludePublicDesktop = IncludePublicDesktop;
        _config.PauseInFullScreen = PauseInFullScreen;
        _config.EnableDiskThumbnailCache = EnableDiskThumbnailCache;
        _config.EnableMonitorProfiles = EnableMonitorProfiles;
        _config.AutoHideOnFocusApp = AutoHideOnFocusApp;
        _config.AutoCheckUpdatesEnabled = AutoCheckUpdatesEnabled;
        _config.ShowStartupSplash = ShowStartupSplash;
        _config.EnableQuickLookIntegration = EnableQuickLookIntegration;
        _config.ThemePreference = Enum.IsDefined((ThemePreference)ThemePreferenceIndex)
            ? (ThemePreference)ThemePreferenceIndex
            : ThemePreference.System;
        _config.Language = LanguageIndex switch
        {
            1 => "zh-CN",
            2 => "en-US",
            _ => string.Empty
        };
        if (int.TryParse(BackupMaxRetentionText, out var retention))
            _config.BackupMaxRetention = Math.Clamp(retention, 5, 200);
        _config.DesktopRightClickMode = DesktopRightClickModeIndex == 1
            ? DesktopRightClickMode.DirectNativeMenu
            : DesktopRightClickMode.FishZetaMenuWithNativeEntry;

        if (RunAtStartup != _initialRunAtStartup)
            StartupService.SetEnabled(RunAtStartup);

        if (int.TryParse(GridSnapText, out var grid))
            _config.GridSnapSize = Math.Clamp(grid, 1, 64);

        if (int.TryParse(EdgeSnapText, out var edge))
            _config.EdgeSnapDistance = Math.Clamp(edge, 0, 48);

        _config.ToggleFencesHotkey = ToggleFencesHotkey.Trim();
        _config.QuickSearchHotkey = QuickSearchHotkey.Trim();
        _config.ToggleRollUpAllHotkey = ToggleRollUpAllHotkey.Trim();
        _config.ToggleLockHotkey = ToggleLockHotkey.Trim();
        _config.NextPageHotkey = NextPageHotkey.Trim();
        _config.PrevPageHotkey = PrevPageHotkey.Trim();
        _config.PeekFencesHotkey = PeekFencesHotkey.Trim();
        return true;
    }
}
