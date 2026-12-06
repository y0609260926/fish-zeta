using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed partial class RulesWindowViewModel : ObservableValidator
{
    private readonly AppConfig _config;
    private readonly Action<IReadOnlyList<AutoRuleModel>> _onOrganizeNow;
    private readonly bool _initialRunAtStartup;

    public ObservableCollection<AutoRuleModel> Rules { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteRuleCommand))]
    private AutoRuleModel? _selectedRule;

    [ObservableProperty]
    private bool _hideFencedNativeIcons;

    [ObservableProperty]
    private bool _takeOverDesktopIcons;

    [ObservableProperty]
    private bool _showSystemDesktopIcons;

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
    private int _desktopRightClickModeIndex;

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

    public bool CanSave => !HasErrors;
    public string ValidationSummary => string.Join(Strings.Common_ValidationSeparator, GetErrors().Select(e => e.ErrorMessage).Where(m => !string.IsNullOrWhiteSpace(m)));

    public RulesWindowViewModel(AppConfig config, Action<IReadOnlyList<AutoRuleModel>> onOrganizeNow)
    {
        _config = config;
        _onOrganizeNow = onOrganizeNow;

        Rules = new ObservableCollection<AutoRuleModel>(
            config.Rules.Select(r => new AutoRuleModel
            {
                Id = r.Id,
                Name = r.Name,
                TargetFenceTitle = r.TargetFenceTitle,
                Extensions = r.Extensions,
                NamePattern = r.NamePattern,
                MatchFolders = r.MatchFolders,
                MatchAllFallback = r.MatchAllFallback,
                IsExclude = r.IsExclude,
                Enabled = r.Enabled,
                Priority = r.Priority
            }));

        _hideFencedNativeIcons = config.HideFencedNativeIcons;
        _takeOverDesktopIcons = config.TakeOverDesktopIcons;
        _showSystemDesktopIcons = config.ShowSystemDesktopIcons;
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
        _desktopRightClickModeIndex = config.DesktopRightClickMode == DesktopRightClickMode.DirectNativeMenu ? 1 : 0;
        _gridSnapText = config.GridSnapSize.ToString();
        _edgeSnapText = config.EdgeSnapDistance.ToString();
        _toggleFencesHotkey = config.ToggleFencesHotkey;
        _quickSearchHotkey = config.QuickSearchHotkey;
        _toggleRollUpAllHotkey = config.ToggleRollUpAllHotkey;
        _toggleLockHotkey = config.ToggleLockHotkey;

        ErrorsChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(ValidationSummary));
        };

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

    public static ValidationResult? ValidateHotkey(string? text, ValidationContext _)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ValidationResult.Success; // Empty disables hotkey

        return GlobalHotkeyService.IsValidHotkey(text)
            ? ValidationResult.Success
            : new ValidationResult(string.Format(Strings.Rules_ValidationHotkeyInvalidFormat, text));
    }

    [RelayCommand]
    public void AddRule()
    {
        var rule = new AutoRuleModel
        {
            Name = Strings.Rules_DefaultCustomRuleName,
            TargetFenceTitle = Strings.Rules_DefaultNewGroupTitle,
            Extensions = ".txt;.log",
            Priority = 60,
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

    [RelayCommand]
    public void ResetDefaults()
    {
        Rules.Clear();
        foreach (var rule in ConfigService.CreateDefaultRules())
            Rules.Add(rule);
    }

    [RelayCommand]
    public void OrganizeNow()
        => _onOrganizeNow(Rules.OrderBy(r => r.Priority).ToList());

    public string BuildOrganizePreviewText()
    {
        var entries = AutoRuleEngine.ScanDesktopEntries(IncludePublicDesktop, _config.NativeHiddenAttributes);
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
        _config.CustomRulesConfigured = true;
        _config.HideFencedNativeIcons = HideFencedNativeIcons;
        _config.TakeOverDesktopIcons = TakeOverDesktopIcons;
        _config.ShowSystemDesktopIcons = ShowSystemDesktopIcons;
        _config.AutoOrganizeEnabled = AutoOrganizeEnabled;
        _config.DoubleClickDesktopToHide = DoubleClickDesktopToHide;
        _config.IncludePublicDesktop = IncludePublicDesktop;
        _config.PauseInFullScreen = PauseInFullScreen;
        _config.EnableDiskThumbnailCache = EnableDiskThumbnailCache;
        _config.EnableMonitorProfiles = EnableMonitorProfiles;
        _config.AutoHideOnFocusApp = AutoHideOnFocusApp;
        _config.AutoCheckUpdatesEnabled = AutoCheckUpdatesEnabled;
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
        return true;
    }
}
