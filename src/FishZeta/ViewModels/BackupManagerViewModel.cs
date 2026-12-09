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

    private List<LayoutBackupMetadata> _allBackups = [];

    public BatchObservableCollection<LayoutBackupMetadata> Items { get; } = [];

    [ObservableProperty]
    public partial string BackupName { get; set; } = string.Format(Strings.Backup_DefaultNameFormat, DateTime.Now);

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedBackup))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCommand))]
    public partial LayoutBackupMetadata? SelectedBackup { get; set; }

    public bool HasSelectedBackup => SelectedBackup is not null;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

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

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    private bool HasSelection() => SelectedBackup is not null;

    public void Refresh()
    {
        _allBackups = _backupService.ListBackups();
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var trimmed = FilterText.Trim();
        var filtered = string.IsNullOrEmpty(trimmed)
            ? _allBackups
            : _allBackups.Where(b =>
                b.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || b.FileName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();

        Items.ReplaceAll(filtered);
        StatusText = string.Format(Strings.Backup_StatusCountFormat, Items.Count);
    }

    public bool RenameSelected(string newName)
    {
        if (SelectedBackup is null || string.IsNullOrWhiteSpace(newName))
            return false;

        if (_backupService.RenameBackup(SelectedBackup.FullPath, newName))
        {
            Refresh();
            return true;
        }
        return false;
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

        try
        {
            _backupService.CreateBackupIfChanged(_getCurrentConfig(), string.Format(Strings.Backup_AutoBackupBeforeImportFormat, DateTime.Now));
        }
        catch
        {
            // Best-effort pre-import safety snapshot
        }

        _applyRestoredConfig(imported);
        Refresh();
        _messenger.Send(new TrayNotificationMessage(Strings.Backup_NotifyTitle, Strings.Backup_NotifyImported));
        return true;
    }
}
