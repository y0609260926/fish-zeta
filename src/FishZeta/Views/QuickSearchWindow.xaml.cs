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
        SizeChanged += (_, _) => UpdateCornerClip();
        Loaded += (_, _) =>
        {
            PositionOnCursorMonitor();
            UpdateCornerClip();
            Activate();
            QueryBox.Focus();
            QueryBox.SelectAll();
            FluentMotion.RunEntranceDeferred(SearchRootGrid, fromOpacity: 0.0, offsetX: 0.0, offsetY: -8.0, durationMs: 160);
        };
    }

    private void PositionOnCursorMonitor()
    {
        try
        {
            var cursor = System.Windows.Forms.Cursor.Position;
            var wa = MonitorHelper.GetWorkAreaForScreenPointInDips(cursor.X, cursor.Y);
            Left = Math.Round(wa.X + Math.Max(0, (wa.Width - Width) / 2.0));
            Top = Math.Round(wa.Y + Math.Max(48, wa.Height * 0.22));
        }
        catch
        {
            // Keep default CenterScreen
        }
    }

    private void UpdateCornerClip()
    {
        if (SearchContentGrid.ActualWidth <= 0 || SearchContentGrid.ActualHeight <= 0)
            return;
        var clip = new System.Windows.Media.RectangleGeometry(
            new Rect(0, 0, SearchContentGrid.ActualWidth, SearchContentGrid.ActualHeight), 8, 8);
        clip.Freeze();
        SearchContentGrid.Clip = clip;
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
    {
        DesktopHostHelper.SetToolWindowStyle(this);
        DesktopHostHelper.ApplyFlyoutBackdrop(this);
    }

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
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && string.IsNullOrEmpty(QueryBox.SelectedText))
        {
            if (_vm.CopySelectedPathCommand.CanExecute(null))
            {
                _vm.CopySelectedPathCommand.Execute(null);
                e.Handled = true;
            }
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
