using System.Windows;
using System.Windows.Input;
using FishZeta.Interop;
using FishZeta.ViewModels;

namespace FishZeta.Views;

public partial class AboutWindow : Window
{
    public AboutWindow(AboutWindowViewModel? viewModel = null)
    {
        InitializeComponent();
        DataContext = viewModel ?? new AboutWindowViewModel();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFluentDialogBackdrop(this);

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable)
            disposable.Dispose();
        base.OnClosed(e);
    }
}
