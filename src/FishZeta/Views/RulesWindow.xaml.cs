using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.ViewModels;

namespace FishZeta.Views;

public partial class RulesWindow : Window
{
    private readonly RulesWindowViewModel _vm;

    public RulesWindow(AppConfig config, Action<IReadOnlyList<AutoRuleModel>> onOrganizeNow)
    {
        InitializeComponent();
        _vm = new RulesWindowViewModel(config, onOrganizeNow);
        DataContext = _vm;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFluentDialogBackdrop(this);

    private void Window_Loaded(object sender, RoutedEventArgs e)
        => FluentMotion.RunEntranceDeferred(WorkspaceGrid, fromOpacity: 0.0, offsetX: 0.0, offsetY: 6.0, durationMs: 180);

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void CommitAllEdits()
    {
        RulesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RulesGrid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void PreviewOrganize_Click(object sender, RoutedEventArgs e)
    {
        CommitAllEdits();
        var summary = _vm.BuildOrganizePreviewText();
        FluentMessageBox.Show(this, summary, Strings.Rules_PreviewDialogTitle, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OrganizeNow_Click(object sender, RoutedEventArgs e)
    {
        CommitAllEdits();
        _vm.OrganizeNowCommand.Execute(null);
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        var confirm = FluentMessageBox.Show(
            this,
            Strings.Rules_ResetDefaults,
            Strings.App_Name,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes)
            _vm.ResetDefaultsCommand.Execute(null);
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox box)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab or Key.Return)
            return;

        if (key is Key.Back or Key.Delete)
        {
            box.Text = string.Empty;
            e.Handled = true;
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }

        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None)
            return;

        var parts = new List<string>(4);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Windows) != 0) parts.Add("Win");

        string? keyName = key switch
        {
            >= Key.A and <= Key.Z => key.ToString(),
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => $"NumPad{key - Key.NumPad0}",
            >= Key.F1 and <= Key.F24 => key.ToString(),
            Key.Space => "Space",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Insert => "Insert",
            Key.Oem3 => "Oem3",
            _ => null
        };

        if (keyName is not null)
        {
            parts.Add(keyName);
            box.Text = string.Join("+", parts);
            box.CaretIndex = box.Text.Length;
            e.Handled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        CommitAllEdits();
        var ruleError = _vm.ValidateRulesBeforeSave();
        if (!string.IsNullOrEmpty(ruleError))
        {
            FluentMessageBox.Show(this, ruleError, Strings.App_Name, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!_vm.ApplyToConfig())
            return;

        DialogResult = true;
        Close();
    }
}
