using System.ComponentModel.DataAnnotations;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed partial class FenceSettingsDialogViewModel : ValidatableViewModelBase
{
    public sealed record ColorPreset(string Name, string BgHex, string HeaderHex, string TextHex, string BorderHex);

    public static IReadOnlyList<ColorPreset> Presets { get; } =
    [
        new(Strings.Preset_SpaceGray, "#202020", "#272727", "#FFFFFF", "#1FFFFFFF"),
        new(Strings.Preset_GlacierWhite, "#F3F3F3", "#EAEAEA", "#1B1B1B", "#1F000000"),
        new(Strings.Preset_UltraDark, "#141414", "#1C1C1C", "#F3F3F3", "#18FFFFFF"),
        new(Strings.Preset_WarmCharcoal, "#262422", "#2E2B29", "#F5F3F0", "#20FFFFFF"),
        new(Strings.Preset_MistGray, "#E5E5E5", "#DCDCDC", "#1B1B1B", "#22000000"),
        new(Strings.Preset_MidnightBlue, "#1E2229", "#262B33", "#F3F4F6", "#20FFFFFF"),
        new(Strings.Preset_AuroraCyan, "#1C2526", "#232F30", "#F0F5F5", "#20FFFFFF"),
        new(Strings.Preset_EmeraldInk, "#1C2420", "#242E29", "#F0F5F2", "#20FFFFFF"),
        new(Strings.Preset_Violet, "#232028", "#2B2832", "#F4F2F7", "#20FFFFFF"),
        new(Strings.Preset_WineNight, "#282022", "#32272A", "#F7F2F3", "#20FFFFFF")
    ];

    public bool IsPortal { get; }
    public bool IsSmartQuery { get; }

    [ObservableProperty]
    private string _portalExtensionFilter = string.Empty;

    [ObservableProperty]
    private bool _portalShowHidden;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSmartRecent))]
    [NotifyPropertyChangedFor(nameof(IsSmartBroken))]
    [NotifyPropertyChangedFor(nameof(IsSmartByExt))]
    private int _smartQueryKindIndex;

    [ObservableProperty]
    private string _smartQueryFilter = string.Empty;

    [ObservableProperty]
    private int _smartQueryDays = 7;

    [ObservableProperty]
    private string _smartQueryRoots = string.Empty;

    [ObservableProperty]
    private bool _smartQueryRecursive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDockNone))]
    [NotifyPropertyChangedFor(nameof(IsDockLeft))]
    [NotifyPropertyChangedFor(nameof(IsDockRight))]
    [NotifyPropertyChangedFor(nameof(IsDockTop))]
    private int _edgeDockSideIndex;

    [ObservableProperty]
    private bool _fadeWhenInactive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InactiveOpacityText))]
    private double _inactiveOpacity = 0.45;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessageResourceType = typeof(Strings), ErrorMessageResourceName = nameof(Strings.FenceSettings_ValidationTitleRequired))]
    [NotifyPropertyChangedFor(nameof(PreviewTitle))]
    private string _title = string.Empty;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidatePortalPath))]
    private string _portalPath = string.Empty;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidateHexColor))]
    [NotifyPropertyChangedFor(nameof(PreviewBgBrush))]
    [NotifyPropertyChangedFor(nameof(BgSwatchBrush))]
    private string _backgroundHex = ThemeService.DefaultDarkBgHex;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidateHexColor))]
    [NotifyPropertyChangedFor(nameof(PreviewHeaderBrush))]
    [NotifyPropertyChangedFor(nameof(HeaderSwatchBrush))]
    private string _headerHex = ThemeService.DefaultDarkHeaderHex;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidateHexColor))]
    [NotifyPropertyChangedFor(nameof(PreviewTextBrush))]
    [NotifyPropertyChangedFor(nameof(TextSwatchBrush))]
    private string _textHex = ThemeService.DefaultDarkTextHex;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidateHexColor))]
    [NotifyPropertyChangedFor(nameof(PreviewBorderBrush))]
    [NotifyPropertyChangedFor(nameof(BorderSwatchBrush))]
    private string _borderHex = ThemeService.DefaultDarkBorderHex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpacityText))]
    [NotifyPropertyChangedFor(nameof(PreviewBgBrush))]
    [NotifyPropertyChangedFor(nameof(PreviewHeaderBrush))]
    private double _opacity = 0.78;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconSizeText))]
    private int _iconSize = 48;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView))]
    [NotifyPropertyChangedFor(nameof(IsIconView))]
    [NotifyPropertyChangedFor(nameof(IconSizeText))]
    private FenceViewMode _viewMode = FenceViewMode.Icon;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CornerStyleIndex))]
    [NotifyPropertyChangedFor(nameof(IsCornerRound))]
    [NotifyPropertyChangedFor(nameof(IsCornerSmall))]
    [NotifyPropertyChangedFor(nameof(IsCornerSquare))]
    [NotifyPropertyChangedFor(nameof(PreviewOuterCornerRadius))]
    [NotifyPropertyChangedFor(nameof(PreviewHeaderCornerRadius))]
    [NotifyPropertyChangedFor(nameof(PreviewBodyCornerRadius))]
    private FenceCornerStyle _cornerStyle = FenceCornerStyle.Round;

    [ObservableProperty]
    private bool _centerIconsHorizontally;

    [ObservableProperty]
    private bool _hoverPeekEnabled = true;

    [ObservableProperty]
    private bool _enableBlur = true;

    [ObservableProperty]
    private bool _followSystemTheme = true;

    [ObservableProperty]
    private bool _applyAppearanceToAll;

    private bool _applyingSystemTheme;

    partial void OnFollowSystemThemeChanged(bool value)
    {
        if (!value)
            return;

        _applyingSystemTheme = true;
        try
        {
            var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
            BackgroundHex = bg;
            HeaderHex = header;
            TextHex = text;
            BorderHex = border;
        }
        finally
        {
            _applyingSystemTheme = false;
        }
    }

    partial void OnBackgroundHexChanged(string value)
    {
        if (!_applyingSystemTheme)
            FollowSystemTheme = false;
    }

    partial void OnHeaderHexChanged(string value)
    {
        if (!_applyingSystemTheme)
            FollowSystemTheme = false;
    }

    partial void OnTextHexChanged(string value)
    {
        if (!_applyingSystemTheme)
            FollowSystemTheme = false;
    }

    partial void OnBorderHexChanged(string value)
    {
        if (!_applyingSystemTheme)
            FollowSystemTheme = false;
    }

    public bool IsListView
    {
        get => ViewMode == FenceViewMode.List;
        set
        {
            var next = value ? FenceViewMode.List : FenceViewMode.Icon;
            if (ViewMode != next)
                ViewMode = next;
        }
    }

    public bool IsIconView
    {
        get => ViewMode == FenceViewMode.Icon;
        set
        {
            var next = value ? FenceViewMode.Icon : FenceViewMode.List;
            if (ViewMode != next)
                ViewMode = next;
        }
    }

    public int CornerStyleIndex
    {
        get => (int)CornerStyle;
        set
        {
            if (Enum.IsDefined((FenceCornerStyle)value))
                CornerStyle = (FenceCornerStyle)value;
        }
    }

    public bool IsCornerRound
    {
        get => CornerStyle == FenceCornerStyle.Round;
        set { if (value) CornerStyle = FenceCornerStyle.Round; }
    }

    public bool IsCornerSmall
    {
        get => CornerStyle == FenceCornerStyle.RoundSmall;
        set { if (value) CornerStyle = FenceCornerStyle.RoundSmall; }
    }

    public bool IsCornerSquare
    {
        get => CornerStyle == FenceCornerStyle.DoNotRound;
        set { if (value) CornerStyle = FenceCornerStyle.DoNotRound; }
    }

    public bool IsDockNone
    {
        get => EdgeDockSideIndex == 0;
        set { if (value) EdgeDockSideIndex = 0; }
    }

    public bool IsDockLeft
    {
        get => EdgeDockSideIndex == 1;
        set { if (value) EdgeDockSideIndex = 1; }
    }

    public bool IsDockRight
    {
        get => EdgeDockSideIndex == 2;
        set { if (value) EdgeDockSideIndex = 2; }
    }

    public bool IsDockTop
    {
        get => EdgeDockSideIndex == 3;
        set { if (value) EdgeDockSideIndex = 3; }
    }

    public bool IsSmartRecent
    {
        get => SmartQueryKindIndex == 0;
        set { if (value) SmartQueryKindIndex = 0; }
    }

    public bool IsSmartBroken
    {
        get => SmartQueryKindIndex == 1;
        set { if (value) SmartQueryKindIndex = 1; }
    }

    public bool IsSmartByExt
    {
        get => SmartQueryKindIndex == 2;
        set { if (value) SmartQueryKindIndex = 2; }
    }

    public string PreviewTitle => string.IsNullOrWhiteSpace(Title) ? Strings.FenceSettings_PreviewDefaultTitle : Title.Trim();
    public string OpacityText => $"{(int)Math.Round(Opacity * 100)}%";
    public string InactiveOpacityText => $"{(int)Math.Round(InactiveOpacity * 100)}%";
    public string IconSizeText => IsListView
        ? string.Format(Strings.FenceSettings_IconSizeListFormat, IconSize, Math.Clamp((int)Math.Round(IconSize * 0.42), 16, 28))
        : string.Format(Strings.FenceSettings_IconSizeFormat, IconSize);

    public System.Windows.CornerRadius PreviewOuterCornerRadius
        => new(FenceViewModel.GetCornerRadiusValue(CornerStyle));

    public System.Windows.CornerRadius PreviewHeaderCornerRadius
    {
        get
        {
            var r = Math.Max(0, FenceViewModel.GetCornerRadiusValue(CornerStyle) - 1.0);
            return new System.Windows.CornerRadius(r, r, 0, 0);
        }
    }

    public System.Windows.CornerRadius PreviewBodyCornerRadius
    {
        get
        {
            var r = Math.Max(0, FenceViewModel.GetCornerRadiusValue(CornerStyle) - 1.0);
            return new System.Windows.CornerRadius(0, 0, r, r);
        }
    }

    public SolidColorBrush PreviewBgBrush => BrushHelper.CreateTintedBrush(BackgroundHex, Opacity);
    public SolidColorBrush PreviewHeaderBrush => BrushHelper.CreateTintedBrush(HeaderHex, Math.Min(1.0, Opacity + 0.10));
    public SolidColorBrush PreviewTextBrush => BrushHelper.CreateSolidBrush(TextHex, System.Windows.Media.Color.FromRgb(241, 245, 249));
    public SolidColorBrush PreviewBorderBrush => BrushHelper.CreateSolidBrush(BorderHex, System.Windows.Media.Color.FromArgb(64, 255, 255, 255));
    public SolidColorBrush BgSwatchBrush => BrushHelper.CreateSolidBrush(BackgroundHex, System.Windows.Media.Color.FromRgb(27, 32, 40));
    public SolidColorBrush HeaderSwatchBrush => BrushHelper.CreateSolidBrush(HeaderHex, System.Windows.Media.Color.FromRgb(37, 44, 56));
    public SolidColorBrush TextSwatchBrush => BrushHelper.CreateSolidBrush(TextHex, System.Windows.Media.Color.FromRgb(241, 245, 249));
    public SolidColorBrush BorderSwatchBrush => BrushHelper.CreateSolidBrush(BorderHex, System.Windows.Media.Color.FromArgb(64, 255, 255, 255));

    public FenceSettingsDialogViewModel(FenceViewModel vm)
    {
        IsPortal = vm.IsPortal;
        IsSmartQuery = vm.IsSmartQuery;
        _title = vm.Title;
        _portalPath = vm.PortalPath;
        _portalExtensionFilter = vm.PortalExtensionFilter;
        _portalShowHidden = vm.PortalShowHidden;
        _smartQueryKindIndex = (int)vm.SmartQueryKind;
        _smartQueryFilter = vm.SmartQueryFilter;
        _smartQueryDays = vm.SmartQueryDays;
        _smartQueryRoots = vm.SmartQueryRoots;
        _smartQueryRecursive = vm.SmartQueryRecursive;
        _edgeDockSideIndex = vm.EdgeAutoHideEnabled ? (int)vm.EdgeDockSide : 0;
        _fadeWhenInactive = vm.FadeWhenInactive;
        _inactiveOpacity = vm.InactiveOpacity;
        _followSystemTheme = vm.FollowSystemTheme;
        if (_followSystemTheme)
        {
            var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
            _backgroundHex = bg;
            _headerHex = header;
            _textHex = text;
            _borderHex = border;
        }
        else
        {
            _backgroundHex = vm.Model.BackgroundHex;
            _headerHex = vm.Model.HeaderHex;
            _textHex = vm.Model.TextHex;
            _borderHex = vm.Model.BorderHex;
        }
        _opacity = vm.FenceOpacity;
        _iconSize = vm.IconSize;
        _viewMode = vm.ViewMode;
        _cornerStyle = vm.CornerStyle;
        _centerIconsHorizontally = vm.CenterIconsHorizontally;
        _hoverPeekEnabled = vm.HoverPeekEnabled;
        _enableBlur = vm.EnableBlur;

        ValidateAllProperties();
    }

    public static ValidationResult? ValidateHexColor(string? value, ValidationContext context)
    {
        if (string.IsNullOrWhiteSpace(value))
            return new ValidationResult(Strings.FenceSettings_ValidationHexRequired);

        return BrushHelper.TryParseColor(value, out _)
            ? ValidationResult.Success
            : new ValidationResult(string.Format(Strings.FenceSettings_ValidationHexInvalidFormat, value));
    }

    public bool IsPortalPathMissing => IsPortal && !string.IsNullOrWhiteSpace(PortalPath) && !System.IO.Directory.Exists(PortalPath.Trim());

    public static ValidationResult? ValidatePortalPath(string? value, ValidationContext context)
    {
        if (context.ObjectInstance is FenceSettingsDialogViewModel vm && vm.IsPortal)
        {
            if (string.IsNullOrWhiteSpace(value))
                return new ValidationResult(Strings.FenceSettings_ValidationPortalPathRequired);
            if (value.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
                return new ValidationResult(Strings.FenceSettings_ValidationPortalPathRequired);
        }

        return ValidationResult.Success;
    }

    [RelayCommand]
    public void ApplyPreset(ColorPreset? preset)
    {
        if (preset is null)
            return;

        FollowSystemTheme = false;
        BackgroundHex = preset.BgHex;
        HeaderHex = preset.HeaderHex;
        TextHex = preset.TextHex;
        BorderHex = preset.BorderHex;
    }

    public bool IsPresetSelected(ColorPreset preset)
        => preset.BgHex.Equals(BackgroundHex.Trim(), StringComparison.OrdinalIgnoreCase)
           && preset.HeaderHex.Equals(HeaderHex.Trim(), StringComparison.OrdinalIgnoreCase)
           && preset.TextHex.Equals(TextHex.Trim(), StringComparison.OrdinalIgnoreCase)
           && preset.BorderHex.Equals(BorderHex.Trim(), StringComparison.OrdinalIgnoreCase);

    public bool ValidateBeforeSave()
    {
        ValidateAllProperties();
        return !HasErrors;
    }
}
