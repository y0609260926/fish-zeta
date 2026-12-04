using System.ComponentModel.DataAnnotations;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed partial class FenceSettingsDialogViewModel : ObservableValidator
{
    public sealed record ColorPreset(string Name, string BgHex, string HeaderHex, string TextHex, string BorderHex);

    public static IReadOnlyList<ColorPreset> Presets { get; } =
    [
        new(Strings.Preset_SpaceGray, "#1B2028", "#252C38", "#F1F5F9", "#40FFFFFF"),
        new(Strings.Preset_MidnightBlue, "#162033", "#1E2D47", "#F1F5F9", "#4560A5FA"),
        new(Strings.Preset_AuroraCyan, "#13262A", "#1B373D", "#ECFEFF", "#4522D3EE"),
        new(Strings.Preset_EmeraldInk, "#13261E", "#1B382C", "#ECFDF5", "#4534D399"),
        new(Strings.Preset_Violet, "#211A30", "#2E2442", "#F5F3FF", "#45A78BFA"),
        new(Strings.Preset_WineNight, "#2B1720", "#3D1F2D", "#FFF1F2", "#45FB7185"),
        new(Strings.Preset_WarmCharcoal, "#261F1B", "#362C26", "#FEF3C7", "#45F59E0B"),
        new(Strings.Preset_UltraDark, "#0E1014", "#181B22", "#E2E8F0", "#38FFFFFF"),
        new(Strings.Preset_MistGray, "#E2E8F0", "#CBD5E1", "#0F172A", "#550F172A"),
        new(Strings.Preset_GlacierWhite, "#F8FAFC", "#E2E8F0", "#0F172A", "#45334155")
    ];

    public bool IsPortal { get; }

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
    private string _backgroundHex = "#1B2028";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidateHexColor))]
    [NotifyPropertyChangedFor(nameof(PreviewHeaderBrush))]
    [NotifyPropertyChangedFor(nameof(HeaderSwatchBrush))]
    private string _headerHex = "#252C38";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidateHexColor))]
    [NotifyPropertyChangedFor(nameof(PreviewTextBrush))]
    [NotifyPropertyChangedFor(nameof(TextSwatchBrush))]
    private string _textHex = "#F1F5F9";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(FenceSettingsDialogViewModel), nameof(ValidateHexColor))]
    [NotifyPropertyChangedFor(nameof(PreviewBorderBrush))]
    [NotifyPropertyChangedFor(nameof(BorderSwatchBrush))]
    private string _borderHex = "#40FFFFFF";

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
    [NotifyPropertyChangedFor(nameof(IconSizeText))]
    private FenceViewMode _viewMode = FenceViewMode.Icon;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CornerStyleIndex))]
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
    private bool _applyAppearanceToAll;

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

    public int CornerStyleIndex
    {
        get => (int)CornerStyle;
        set
        {
            if (Enum.IsDefined(typeof(FenceCornerStyle), value))
                CornerStyle = (FenceCornerStyle)value;
        }
    }

    public string PreviewTitle => string.IsNullOrWhiteSpace(Title) ? Strings.FenceSettings_PreviewDefaultTitle : Title.Trim();
    public string OpacityText => $"{(int)Math.Round(Opacity * 100)}%";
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

    public bool CanSave => !HasErrors;
    public string ValidationSummary => string.Join(Strings.Common_ValidationSeparator, GetErrors().Select(e => e.ErrorMessage).Where(m => !string.IsNullOrWhiteSpace(m)));

    public FenceSettingsDialogViewModel(FenceViewModel vm)
    {
        IsPortal = vm.IsPortal;
        _title = vm.Title;
        _portalPath = vm.PortalPath;
        _backgroundHex = vm.Model.BackgroundHex;
        _headerHex = vm.Model.HeaderHex;
        _textHex = vm.Model.TextHex;
        _borderHex = vm.Model.BorderHex;
        _opacity = vm.FenceOpacity;
        _iconSize = vm.IconSize;
        _viewMode = vm.ViewMode;
        _cornerStyle = vm.CornerStyle;
        _centerIconsHorizontally = vm.CenterIconsHorizontally;
        _hoverPeekEnabled = vm.HoverPeekEnabled;
        _enableBlur = vm.EnableBlur;

        ErrorsChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(ValidationSummary));
        };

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

    public static ValidationResult? ValidatePortalPath(string? value, ValidationContext context)
    {
        if (context.ObjectInstance is FenceSettingsDialogViewModel vm && vm.IsPortal && string.IsNullOrWhiteSpace(value))
            return new ValidationResult(Strings.FenceSettings_ValidationPortalPathRequired);

        return ValidationResult.Success;
    }

    [RelayCommand]
    public void ApplyPreset(ColorPreset? preset)
    {
        if (preset is null)
            return;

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
