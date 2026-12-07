using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.ViewModels;

namespace FishZeta.Views;

public partial class BackupManagerWindow : Window
{
    private readonly BackupManagerViewModel _vm;

    public BackupManagerWindow(
        LayoutBackupService backupService,
        Func<AppConfig> getCurrentConfig,
        Action<AppConfig> applyRestoredConfig,
        IMessenger? messenger = null)
    {
        InitializeComponent();
        _vm = new BackupManagerViewModel(backupService, getCurrentConfig, applyRestoredConfig, messenger);
        DataContext = _vm;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFluentDialogBackdrop(this);

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void RestoreSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedBackup is not { } selected)
        {
            System.Windows.MessageBox.Show(this, Strings.Backup_SelectToRestorePrompt, Strings.App_Name, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            this,
            string.Format(Strings.Backup_ConfirmRestoreFormat, selected.Name),
            Strings.App_Name,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        if (!_vm.RestoreBackup(selected))
        {
            System.Windows.MessageBox.Show(this, Strings.Backup_ReadFailedError, Strings.App_Name, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedBackup is not { } selected)
            return;

        var confirm = System.Windows.MessageBox.Show(
            this,
            string.Format(Strings.Backup_ConfirmDeleteFormat, selected.Name),
            Strings.App_Name,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm == MessageBoxResult.Yes)
            _vm.DeleteSelectedCommand.Execute(null);
    }

    private void ExportJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Strings.Backup_ExportDialogTitle,
            Filter = Strings.Backup_ExportDialogFilter,
            FileName = $"FishZeta_Layout_{DateTime.Now:yyyyMMdd_HHmm}.json"
        };

        if (dialog.ShowDialog() == true)
            _vm.ExportToFile(dialog.FileName);
    }

    private void ImportJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.Backup_ImportDialogTitle,
            Filter = Strings.Backup_ImportDialogFilter
        };

        if (dialog.ShowDialog() != true)
            return;

        if (!_vm.ImportFromFile(dialog.FileName))
        {
            System.Windows.MessageBox.Show(this, Strings.Backup_InvalidFileError, Strings.App_Name, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
