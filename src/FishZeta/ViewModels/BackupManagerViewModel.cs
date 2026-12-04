using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed partial class BackupManagerViewModel : ObservableObject
{
    private readonly LayoutBackupService _backupService;
    private readonly Func<AppConfig> _getCurrentConfig;
    private readonly Action<AppConfig> _applyRestoredConfig;
    private readonly IMessenger _messenger;

    public ObservableCollection<LayoutBackupMetadata> Items { get; } = [];

    [ObservableProperty]
    private string _backupName = string.Format(Strings.Backup_DefaultNameFormat, DateTime.Now);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreSelectedCommand))]
    private LayoutBackupMetadata? _selectedBackup;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public BackupManagerViewModel(
        LayoutBackupService backupService,
        Func<AppConfig> getCurrentConfig,
        Action<AppConfig> applyRestoredConfig,
        IMessenger? messenger = null)
    {
        _backupService = backupService;
        _getCurrentConfig = getCurrentConfig;
        _applyRestoredConfig = applyRestoredConfig;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        Refresh();
    }

    private bool HasSelection() => SelectedBackup is not null;

    [RelayCommand]
    public void Refresh()
    {
        Items.Clear();
        foreach (var entry in _backupService.ListBackups())
            Items.Add(entry);
        StatusText = string.Format(Strings.Backup_StatusCountFormat, Items.Count);
    }

    [RelayCommand]
    public void CreateSnapshot()
    {
        var name = string.IsNullOrWhiteSpace(BackupName)
            ? string.Format(Strings.Backup_DefaultNameFormat, DateTime.Now)
            : BackupName.Trim();

        try
        {
            _backupService.CreateBackup(_getCurrentConfig(), name);
            BackupName = string.Format(Strings.Backup_DefaultNameFormat, DateTime.Now);
            Refresh();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            _messenger.Send(new TrayNotificationMessage(Strings.Backup_NotifyTitle, ex.Message, IsWarning: true));
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void RestoreSelected()
    {
        if (SelectedBackup is null)
            return;

        RestoreBackup(SelectedBackup);
    }

    public bool RestoreBackup(LayoutBackupMetadata selected)
    {
        var loaded = _backupService.LoadBackupConfig(selected.FullPath);
        if (loaded is null)
            return false;

        try
        {
            _backupService.CreateBackupIfChanged(_getCurrentConfig(), string.Format(Strings.Backup_AutoBackupBeforeRestoreFormat, DateTime.Now));
        }
        catch
        {
            // Best-effort pre-restore safety snapshot
        }

        _applyRestoredConfig(loaded);
        Refresh();
        _messenger.Send(new TrayNotificationMessage(Strings.Backup_NotifyTitle, string.Format(Strings.Backup_NotifyRestoredFormat, selected.Name)));
        return true;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void DeleteSelected()
    {
        if (SelectedBackup is null)
            return;

        try
        {
            _backupService.DeleteBackup(SelectedBackup.FullPath);
            SelectedBackup = null;
            Refresh();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            _messenger.Send(new TrayNotificationMessage(Strings.Backup_NotifyTitle, ex.Message, IsWarning: true));
        }
    }

    public bool ExportToFile(string fileName)
    {
        try
        {
            _backupService.ExportToFile(_getCurrentConfig(), fileName, BackupName);
            _messenger.Send(new TrayNotificationMessage(Strings.Backup_NotifyTitle, Strings.Backup_NotifyExported));
            return true;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            _messenger.Send(new TrayNotificationMessage(Strings.Backup_NotifyTitle, ex.Message, IsWarning: true));
            return false;
        }
    }

    public bool ImportFromFile(string fileName)
    {
        var imported = _backupService.ImportFromFile(fileName);
        if (imported is null)
            return false;

        _backupService.CreateBackupIfChanged(_getCurrentConfig(), string.Format(Strings.Backup_AutoBackupBeforeImportFormat, DateTime.Now));
        _applyRestoredConfig(imported);
        Refresh();
        _messenger.Send(new TrayNotificationMessage(Strings.Backup_NotifyTitle, Strings.Backup_NotifyImported));
        return true;
    }
}
