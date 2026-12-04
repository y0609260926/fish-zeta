using System.Diagnostics;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed partial class AboutWindowViewModel : ObservableObject, IDisposable
{
    private readonly IShellIconService _iconService;
    private readonly IMessenger _messenger;
    private readonly IUpdateService? _updateService;
    private readonly Action<bool>? _setAutoCheckUpdates;
    private readonly Func<string?>? _getCustomFeedUrl;
    private readonly Action _requestShutdown;
    private CancellationTokenSource? _downloadCts;
    private bool _disposed;

    [ObservableProperty]
    private string _appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? Strings.About_VersionFallback;

    [ObservableProperty]
    private string _cacheSummary = string.Empty;

    [ObservableProperty]
    private string _diskCacheSummary = string.Empty;

    [ObservableProperty]
    private bool _autoCheckUpdatesEnabled = true;

    [ObservableProperty]
    private string _updateStatusText = Strings.Update_StatusIdle;

    [ObservableProperty]
    private bool _isUpdateError;

    [ObservableProperty]
    private bool _isCheckingUpdate;

    [ObservableProperty]
    private bool _hasAvailableUpdate;

    [ObservableProperty]
    private bool _isDownloadingUpdate;

    [ObservableProperty]
    private bool _isVerifyingUpdate;

    [ObservableProperty]
    private bool _isReadyToInstall;

    [ObservableProperty]
    private bool _isApplyingUpdate;

    [ObservableProperty]
    private double _downloadProgressPercentage;

    [ObservableProperty]
    private string _downloadProgressText = string.Empty;

    [ObservableProperty]
    private string _releaseNotes = string.Empty;

    public bool ShowReleaseNotes => !string.IsNullOrWhiteSpace(ReleaseNotes)
        && (HasAvailableUpdate || IsDownloadingUpdate || IsVerifyingUpdate || IsReadyToInstall);

    public bool CanCheckForUpdates => _updateService is not null
        && !IsCheckingUpdate && !IsDownloadingUpdate && !IsVerifyingUpdate && !IsApplyingUpdate;

    public bool CanDownloadUpdate => _updateService is not null
        && HasAvailableUpdate && !IsDownloadingUpdate && !IsVerifyingUpdate && !IsReadyToInstall && !IsApplyingUpdate;

    public bool ShowProgressBar => IsDownloadingUpdate || IsVerifyingUpdate;

    public AboutWindowViewModel(
        IShellIconService? iconService = null,
        IMessenger? messenger = null,
        IUpdateService? updateService = null,
        Func<bool>? getAutoCheckUpdates = null,
        Action<bool>? setAutoCheckUpdates = null,
        Func<string?>? getCustomFeedUrl = null,
        Action? requestShutdown = null)
    {
        _iconService = iconService ?? ShellIconService.Current;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _updateService = updateService;
        _setAutoCheckUpdates = setAutoCheckUpdates;
        _getCustomFeedUrl = getCustomFeedUrl;
        _requestShutdown = requestShutdown ?? (() => System.Windows.Application.Current?.Shutdown());

        if (getAutoCheckUpdates is not null)
            _autoCheckUpdatesEnabled = getAutoCheckUpdates();

        if (_updateService is not null)
        {
            _appVersion = _updateService.CurrentVersion.ToString(3);
            _updateService.StateChanged += OnUpdateStateChanged;
            ApplyUpdateState(_updateService.CurrentState);
        }

        RefreshStats();
    }

    partial void OnAutoCheckUpdatesEnabledChanged(bool value)
        => _setAutoCheckUpdates?.Invoke(value);

    [RelayCommand]
    public void RefreshStats()
    {
        var stats = _iconService.GetStatistics();
        var sizeStr = stats.EstimatedSize.HasValue
            ? string.Format(Strings.About_CacheWeightFormat, stats.EstimatedSize.Value)
            : Strings.About_CacheWeightUnavailable;
        CacheSummary = string.Format(
            Strings.About_CacheSummaryFormat,
            stats.EntryCount,
            sizeStr,
            stats.HitRate,
            stats.Hits,
            stats.Hits + stats.Misses);
        var mb = stats.DiskThumbBytes / (1024.0 * 1024.0);
        DiskCacheSummary = string.Format(Strings.About_DiskCacheSummaryFormat, stats.DiskThumbCount, mb);
    }

    [RelayCommand]
    public void ClearCache()
    {
        _messenger.Send(new ClearIconCacheRequestedMessage(ClearDisk: true));
        RefreshStats();
    }

    [RelayCommand]
    public async Task CheckForUpdatesAsync()
    {
        if (_updateService is null || !CanCheckForUpdates)
            return;

        await _updateService.CheckForUpdatesAsync(_getCustomFeedUrl?.Invoke(), isManual: true);
    }

    [RelayCommand]
    public async Task DownloadUpdateAsync()
    {
        if (_updateService is null)
            return;

        var manifest = _updateService.CurrentState.LatestManifest;
        if (manifest is null || !CanDownloadUpdate)
            return;

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();

        await _updateService.DownloadAndStageUpdateAsync(manifest, progress: null, _downloadCts.Token);
    }

    [RelayCommand]
    public void CancelDownload()
    {
        _downloadCts?.Cancel();
    }

    [RelayCommand]
    public void InstallUpdateNow()
    {
        if (_updateService is null)
            return;

        var prepared = _updateService.CurrentState.PreparedUpdate;
        if (prepared is null)
            return;

        if (!_updateService.TryLaunchUpdateApplier(prepared, _requestShutdown, out var err)
            && !string.IsNullOrWhiteSpace(err))
        {
            IsUpdateError = true;
            UpdateStatusText = err;
        }
    }

    [RelayCommand]
    public void OpenReleasePage()
    {
        var url = _updateService?.CurrentState.LatestManifest?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url))
            url = UpdateService.DefaultReleasesPageUrl;

        if (!UpdateService.IsAllowedUpdateUri(url, out _))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OnUpdateStateChanged(UpdateStateSnapshot snapshot)
    {
        if (_disposed)
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(() => ApplyUpdateState(snapshot));
        else
            ApplyUpdateState(snapshot);
    }

    private void ApplyUpdateState(UpdateStateSnapshot snapshot)
    {
        if (_disposed)
            return;

        var manifest = snapshot.LatestManifest;
        var versionLabel = manifest?.Version ?? string.Empty;

        IsCheckingUpdate = snapshot.Stage == UpdateStage.Checking;
        IsDownloadingUpdate = snapshot.Stage == UpdateStage.Downloading;
        IsVerifyingUpdate = snapshot.Stage == UpdateStage.Verifying;
        IsReadyToInstall = snapshot.Stage == UpdateStage.ReadyToInstall;
        IsApplyingUpdate = snapshot.Stage == UpdateStage.Applying;
        IsUpdateError = snapshot.Stage == UpdateStage.Error;
        HasAvailableUpdate = snapshot.Stage is UpdateStage.UpdateAvailable
            or UpdateStage.Downloading
            or UpdateStage.Verifying
            or UpdateStage.ReadyToInstall
            or UpdateStage.Applying;

        ReleaseNotes = manifest is not null
            ? (string.IsNullOrWhiteSpace(manifest.ReleaseNotes) ? Strings.Update_ReleaseNotesEmpty : manifest.ReleaseNotes.Trim())
            : string.Empty;

        if (snapshot.Progress is { } p)
        {
            DownloadProgressPercentage = p.Percentage;
            var receivedMb = p.BytesReceived / (1024.0 * 1024.0);
            if (p.TotalBytes > 0)
            {
                var totalMb = p.TotalBytes / (1024.0 * 1024.0);
                DownloadProgressText = string.Format(Strings.Update_ProgressBytesFormat, receivedMb, totalMb);
            }
            else
            {
                DownloadProgressText = string.Format(Strings.Update_ProgressUnknownFormat, receivedMb);
            }
        }
        else
        {
            DownloadProgressPercentage = 0;
            DownloadProgressText = string.Empty;
        }

        UpdateStatusText = snapshot.Stage switch
        {
            UpdateStage.Idle => Strings.Update_StatusIdle,
            UpdateStage.Checking => Strings.Update_StatusChecking,
            UpdateStage.UpToDate => Strings.Update_StatusUpToDate,
            UpdateStage.UpdateAvailable => string.Format(Strings.Update_StatusAvailableFormat, versionLabel),
            UpdateStage.Downloading => string.Format(Strings.Update_StatusDownloadingFormat, versionLabel, DownloadProgressPercentage),
            UpdateStage.Verifying => Strings.Update_StatusVerifying,
            UpdateStage.ReadyToInstall => string.Format(Strings.Update_StatusReadyFormat, versionLabel),
            UpdateStage.Applying => Strings.Update_StatusApplying,
            UpdateStage.Error => snapshot.ErrorMessage ?? Strings.Update_StatusIdle,
            _ => Strings.Update_StatusIdle
        };

        OnPropertyChanged(nameof(ShowReleaseNotes));
        OnPropertyChanged(nameof(CanCheckForUpdates));
        OnPropertyChanged(nameof(CanDownloadUpdate));
        OnPropertyChanged(nameof(ShowProgressBar));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_updateService is not null)
            _updateService.StateChanged -= OnUpdateStateChanged;

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = null;
    }
}
