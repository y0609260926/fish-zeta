using System.Windows;
using System.Windows.Input;
using FishZeta.Interop;
using FishZeta.Resources;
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

    private void InstallUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AboutWindowViewModel vm || !vm.IsReadyToInstall)
            return;

        var version = vm.PendingInstallVersionLabel ?? vm.AppVersion;
        var confirm = FluentMessageBox.Show(
            this,
            string.Format(Strings.Update_ConfirmInstallFormat, version),
            Strings.Update_ConfirmInstallTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
            vm.InstallUpdateNow();
    }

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
