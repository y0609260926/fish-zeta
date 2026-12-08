using System.Windows;
using System.Windows.Input;
using FishZeta.Interop;
using FishZeta.ViewModels;

namespace FishZeta.Views;

public partial class QuickSearchWindow : Window
{
    private readonly QuickSearchViewModel _vm;
    private bool _isClosing;

    public QuickSearchWindow(QuickSearchViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        DataContext = _vm;
        _vm.RequestClose += SafeClose;
        Loaded += (_, _) =>
        {
            Activate();
            QueryBox.Focus();
            QueryBox.SelectAll();
            FluentMotion.RunEntranceDeferred(SearchRootGrid, fromOpacity: 0.0, offsetX: 0.0, offsetY: -8.0, durationMs: 160);
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.RequestClose -= SafeClose;
        base.OnClosed(e);
    }

    private void SafeClose()
    {
        if (_isClosing)
            return;
        _isClosing = true;
        Close();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFlyoutBackdrop(this);

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (IsVisible)
            SafeClose();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SafeClose();
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            _vm.MoveSelection(1);
            if (_vm.SelectedResult is not null)
                ResultsList.ScrollIntoView(_vm.SelectedResult);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            _vm.MoveSelection(-1);
            if (_vm.SelectedResult is not null)
                ResultsList.ScrollIntoView(_vm.SelectedResult);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            var mods = Keyboard.Modifiers;
            if ((mods & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift))
                _vm.RunSelectedAsAdminCommand.Execute(null);
            else if ((mods & ModifierKeys.Control) == ModifierKeys.Control)
                _vm.LocateSelectedCommand.Execute(null);
            else if ((mods & ModifierKeys.Shift) == ModifierKeys.Shift)
                _vm.OpenSelectedLocationCommand.Execute(null);
            else
                _vm.OpenSelectedCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        => _vm.OpenSelectedCommand.Execute(null);
}
