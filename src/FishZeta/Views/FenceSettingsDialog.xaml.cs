using System.Windows;
using System.Windows.Controls;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.ViewModels;

namespace FishZeta.Views;

public partial class FenceSettingsDialog : Window
{
    private readonly FenceSettingsDialogViewModel _vm;
    private readonly List<(System.Windows.Controls.Button Button, FenceSettingsDialogViewModel.ColorPreset Preset)> _presetButtons = [];

    public string ResultTitle => _vm.Title;
    public string ResultBgHex => _vm.BackgroundHex.Trim();
    public string ResultHeaderHex => _vm.HeaderHex.Trim();
    public string ResultTextHex => _vm.TextHex.Trim();
    public string ResultBorderHex => _vm.BorderHex.Trim();
    public double ResultOpacity => _vm.Opacity;
    public bool ResultEnableBlur => _vm.EnableBlur;
    public int ResultIconSize => _vm.IconSize;
    public FenceViewMode ResultViewMode => _vm.ViewMode;
    public FenceCornerStyle ResultCornerStyle => _vm.CornerStyle;
    public bool ResultCenterIconsHorizontally => _vm.CenterIconsHorizontally;
    public bool ResultHoverPeekEnabled => _vm.HoverPeekEnabled;
    public bool ResultFollowSystemTheme => _vm.FollowSystemTheme;
    public string ResultPortalPath => _vm.PortalPath;
    public string ResultPortalExtensionFilter => _vm.PortalExtensionFilter;
    public bool ResultPortalShowHidden => _vm.PortalShowHidden;
    public SmartQueryKind ResultSmartQueryKind => Enum.IsDefined((SmartQueryKind)_vm.SmartQueryKindIndex) ? (SmartQueryKind)_vm.SmartQueryKindIndex : SmartQueryKind.RecentModified;
    public string ResultSmartQueryFilter => _vm.SmartQueryFilter;
    public int ResultSmartQueryDays => Math.Clamp(_vm.SmartQueryDays, 1, 365);
    public string ResultSmartQueryRoots => _vm.SmartQueryRoots;
    public bool ResultSmartQueryRecursive => _vm.SmartQueryRecursive;
    public EdgeDockSide ResultEdgeDockSide => Enum.IsDefined((EdgeDockSide)_vm.EdgeDockSideIndex) ? (EdgeDockSide)_vm.EdgeDockSideIndex : EdgeDockSide.None;
    public bool ResultFadeWhenInactive => _vm.FadeWhenInactive;
    public double ResultInactiveOpacity => _vm.InactiveOpacity;
    public bool ApplyAppearanceToAll => _vm.ApplyAppearanceToAll;

    public FenceSettingsDialog(FenceViewModel vm)
    {
        InitializeComponent();
        _vm = new FenceSettingsDialogViewModel(vm);
        DataContext = _vm;

        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(FenceSettingsDialogViewModel.BackgroundHex)
                or nameof(FenceSettingsDialogViewModel.HeaderHex)
                or nameof(FenceSettingsDialogViewModel.TextHex)
                or nameof(FenceSettingsDialogViewModel.BorderHex))
            {
                UpdatePresetSelection();
            }
        };

        InitPresetButtons();
        UpdatePresetSelection();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFluentDialogBackdrop(this);

    private void Window_Loaded(object sender, RoutedEventArgs e)
        => FluentMotion.RunEntranceDeferred(ScrollContentHost, fromOpacity: 0.0, offsetX: 0.0, offsetY: 6.0, durationMs: 180);

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void InitPresetButtons()
    {
        ColorPresetPanel.Children.Clear();
        _presetButtons.Clear();

        var swatchStyle = (Style)FindResource("PresetSwatchButtonStyle");
        foreach (var preset in FenceSettingsDialogViewModel.Presets)
        {
            var headerBrush = BrushHelper.CreateSolidBrush(preset.HeaderHex, System.Windows.Media.Color.FromRgb(39, 39, 39));
            var bgBrush = BrushHelper.CreateSolidBrush(preset.BgHex, System.Windows.Media.Color.FromRgb(32, 32, 32));
            var textBrush = BrushHelper.CreateSolidBrush(preset.TextHex, System.Windows.Media.Colors.White);

            var miniFence = new Grid();
            miniFence.RowDefinitions.Add(new RowDefinition { Height = new GridLength(11) });
            miniFence.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var miniHeader = new Border
            {
                Background = headerBrush,
                CornerRadius = new CornerRadius(3, 3, 0, 0),
                Padding = new Thickness(5, 0, 5, 0)
            };
            miniHeader.Child = new Border
            {
                Height = 2.5,
                Width = 22,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(1),
                Background = textBrush,
                Opacity = 0.78
            };
            Grid.SetRow(miniHeader, 0);

            var miniBody = new Border
            {
                Background = bgBrush,
                CornerRadius = new CornerRadius(0, 0, 3, 3),
                Padding = new Thickness(5, 4, 5, 4)
            };
            var dots = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            for (var i = 0; i < 3; i++)
            {
                dots.Children.Add(new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(0, 0, 4, 0),
                    Background = textBrush,
                    Opacity = i == 0 ? 0.42 : 0.22
                });
            }
            miniBody.Child = dots;
            Grid.SetRow(miniBody, 1);

            miniFence.Children.Add(miniHeader);
            miniFence.Children.Add(miniBody);

            var btn = new System.Windows.Controls.Button
            {
                Style = swatchStyle,
                Content = miniFence,
                ToolTip = preset.Name,
                Command = _vm.ApplyPresetCommand,
                CommandParameter = preset
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, preset.Name);
            btn.SetResourceReference(BorderBrushProperty, "CardBorderBrush");

            _presetButtons.Add((btn, preset));
            ColorPresetPanel.Children.Add(btn);
        }
    }

    private void UpdatePresetSelection()
    {
        foreach (var (btn, preset) in _presetButtons)
        {
            var isSelected = _vm.IsPresetSelected(preset);
            btn.BorderThickness = isSelected ? new Thickness(2) : new Thickness(1);
            btn.SetResourceReference(BorderBrushProperty, isSelected ? "AccentBrush" : "CardBorderBrush");
        }
    }

    private void PickColorInto(string currentHex, Action<string> setter, bool preserveAlpha = false)
    {
        var current = BrushHelper.ParseColor(currentHex, System.Windows.Media.Color.FromRgb(30, 36, 48));
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.Color.FromArgb(current.R, current.G, current.B)
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            var c = dialog.Color;
            setter(preserveAlpha
                ? $"#{current.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}"
                : $"#{c.R:X2}{c.G:X2}{c.B:X2}");
        }
    }

    private void PickBgColor_Click(object sender, RoutedEventArgs e) => PickColorInto(_vm.BackgroundHex, hex => _vm.BackgroundHex = hex);
    private void PickHeaderColor_Click(object sender, RoutedEventArgs e) => PickColorInto(_vm.HeaderHex, hex => _vm.HeaderHex = hex);
    private void PickTextColor_Click(object sender, RoutedEventArgs e) => PickColorInto(_vm.TextHex, hex => _vm.TextHex = hex);
    private void PickBorderColor_Click(object sender, RoutedEventArgs e) => PickColorInto(_vm.BorderHex, hex => _vm.BorderHex = hex, preserveAlpha: true);

    private void BrowsePortal_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Strings.FenceSettings_BrowsePortalDescription,
            InitialDirectory = _vm.PortalPath
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            _vm.PortalPath = dialog.FolderName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.ValidateBeforeSave())
            return;

        DialogResult = true;
        Close();
    }
}
