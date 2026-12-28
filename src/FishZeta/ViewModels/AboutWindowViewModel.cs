using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private static readonly TimeSpan MinimumManualCheckDuration = TimeSpan.FromMilliseconds(1000);

    private readonly IShellIconService _iconService;
    private readonly IMessenger _messenger;
    private readonly IUpdateService? _updateService;
    private readonly Action<bool>? _setAutoCheckUpdates;
    private readonly Func<string?>? _getCustomFeedUrl;
    private readonly Action _requestShutdown;
    private readonly Action<string> _copyToClipboard;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _copiedBadgeCts;
    private CancellationTokenSource? _manualCheckCts;
    private bool _holdManualCheckResult;
    private UpdateStateSnapshot? _pendingCheckSnapshot;
    private volatile bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnvironmentSummary))]
    private string _appVersion = AppVersionInfo.FromAssembly().FullDisplayText;

    [ObservableProperty]
    private string _memoryCacheEntriesText = string.Empty;

    [ObservableProperty]
    private string _memoryCacheWeightText = string.Empty;

    [ObservableProperty]
    private string _cacheHitRateText = string.Empty;

    [ObservableProperty]
    private string _cacheHitRatioText = string.Empty;

    [ObservableProperty]
    private string _diskCacheSizeText = string.Empty;

    [ObservableProperty]
    private string _diskCacheFilesText = string.Empty;

    [ObservableProperty]
    private string _cacheCompactSummary = string.Empty;

    [ObservableProperty]
    private double _cacheHitRatePercent;

    [ObservableProperty]
    private bool _isCacheExpanded;

    [ObservableProperty]
    private bool _autoCheckUpdatesEnabled = true;

    [ObservableProperty]
    private string _updateStatusText = Strings.Update_StatusIdle;

    [ObservableProperty]
    private string _updateBadgeText = Strings.About_UpdateBadgeIdle;

    [ObservableProperty]
    private bool _isUpdateUpToDate;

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

    [ObservableProperty]
    private bool _isInfoCopied;

    public string RuntimeBadgeText { get; }

    public string NativeRuntimeBadgeText { get; }

    public string ArchitectureBadgeText { get; }

    public string EnvironmentInlineText => $"{RuntimeBadgeText} · {NativeRuntimeBadgeText} · {ArchitectureBadgeText}";

    public string EnvironmentSummary =>
        $"FishZeta v{AppVersion} | {RuntimeInformation.FrameworkDescription.Trim()} | {RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.ProcessArchitecture})";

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
        Action? requestShutdown = null,
        Action<string>? copyToClipboard = null)
    {
        _iconService = iconService ?? ShellIconService.Current;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _updateService = updateService;
        _setAutoCheckUpdates = setAutoCheckUpdates;
        _getCustomFeedUrl = getCustomFeedUrl;
        _requestShutdown = requestShutdown ?? (() => System.Windows.Application.Current?.Shutdown());
        _copyToClipboard = copyToClipboard ?? (text => System.Windows.Clipboard.SetText(text));

        var runtimeVer = Environment.Version;
        RuntimeBadgeText = $".NET {runtimeVer.Major}.{runtimeVer.Minor}";
        NativeRuntimeBadgeText = "MSVC++";
        ArchitectureBadgeText = $"Win {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

        if (getAutoCheckUpdates is not null)
            _autoCheckUpdatesEnabled = getAutoCheckUpdates();

        if (_updateService is not null)
        {
            _appVersion = _updateService.CurrentVersionInfo.FullDisplayText;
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
        var totalLookups = stats.Hits + stats.Misses;

        var mb = stats.DiskThumbBytes / (1024.0 * 1024.0);
        MemoryCacheEntriesText = string.Format(Strings.About_CacheMetricEntriesFormat, stats.EntryCount);
        MemoryCacheWeightText = sizeStr;
        CacheHitRateText = $"{stats.HitRate:P1}";
        CacheHitRatioText = string.Format(Strings.About_CacheMetricRatioFormat, stats.Hits, totalLookups);
        DiskCacheSizeText = string.Format(Strings.About_CacheMetricDiskSizeFormat, mb);
        DiskCacheFilesText = string.Format(Strings.About_CacheMetricDiskFilesFormat, stats.DiskThumbCount);
        CacheHitRatePercent = Math.Clamp(stats.HitRate * 100.0, 0.0, 100.0);
        CacheCompactSummary = $"{MemoryCacheEntriesText} · {CacheHitRateText} · {DiskCacheSizeText}";
    }

    [RelayCommand]
    private void ToggleCacheExpanded()
    {
        IsCacheExpanded = !IsCacheExpanded;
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

        _manualCheckCts?.Cancel();
        _manualCheckCts?.Dispose();
        var cts = new CancellationTokenSource();
        _manualCheckCts = cts;

        _holdManualCheckResult = true;
        _pendingCheckSnapshot = null;

        ApplyUpdateState(_updateService.CurrentState with { Stage = UpdateStage.Checking, ErrorMessage = null });

        try
        {
            var checkTask = _updateService.CheckForUpdatesAsync(_getCustomFeedUrl?.Invoke(), isManual: true);
            var minDelayTask = Task.Delay(MinimumManualCheckDuration, cts.Token);
            try
            {
                await Task.WhenAll(checkTask, minDelayTask);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
        }
        finally
        {
            _holdManualCheckResult = false;
            var snapshotToApply = _pendingCheckSnapshot;
            _pendingCheckSnapshot = null;

            if (!_disposed)
                ApplyUpdateState(snapshotToApply ?? _updateService.CurrentState);
        }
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

    public string? PendingInstallVersionLabel
        => _updateService?.CurrentState.PreparedUpdate?.Manifest.DisplayVersionWithBuild;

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
            IsReadyToInstall = false;
            UpdateBadgeText = Strings.About_UpdateBadgeError;
            UpdateStatusText = err;
            OnPropertyChanged(nameof(CanCheckForUpdates));
            OnPropertyChanged(nameof(CanDownloadUpdate));
        }
    }

    [RelayCommand]
    public void OpenReleasePage()
    {
        var url = _updateService?.CurrentState.LatestManifest?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url))
            url = UpdateService.DefaultReleasesPageUrl;

        OpenValidatedUrl(url);
    }

    [RelayCommand]
    public void OpenRepository() => OpenValidatedUrl(UpdateService.DefaultRepositoryUrl);

    [RelayCommand]
    public void OpenIssues() => OpenValidatedUrl(UpdateService.DefaultIssuesUrl);

    [RelayCommand]
    public async Task CopyEnvironmentInfoAsync()
    {
        try
        {
            _copyToClipboard(EnvironmentSummary);
        }
        catch
        {
            return;
        }

        _copiedBadgeCts?.Cancel();
        _copiedBadgeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _copiedBadgeCts = cts;

        IsInfoCopied = true;
        try
        {
            await Task.Delay(1800, cts.Token);
            if (!_disposed && !cts.IsCancellationRequested)
                IsInfoCopied = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void OpenValidatedUrl(string url)
    {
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

        if (_holdManualCheckResult && snapshot.Stage != UpdateStage.Checking)
        {
            _pendingCheckSnapshot = snapshot;
            return;
        }

        var manifest = snapshot.LatestManifest;
        var versionLabel = manifest?.DisplayVersionWithBuild ?? string.Empty;

        IsCheckingUpdate = snapshot.Stage == UpdateStage.Checking;
        IsUpdateUpToDate = snapshot.Stage == UpdateStage.UpToDate;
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

        UpdateBadgeText = snapshot.Stage switch
        {
            UpdateStage.Idle => Strings.About_UpdateBadgeIdle,
            UpdateStage.Checking => Strings.About_UpdateBadgeChecking,
            UpdateStage.UpToDate => Strings.About_UpdateBadgeUpToDate,
            UpdateStage.UpdateAvailable => Strings.About_UpdateBadgeAvailable,
            UpdateStage.Downloading => Strings.About_UpdateBadgeDownloading,
            UpdateStage.Verifying => Strings.About_UpdateBadgeVerifying,
            UpdateStage.ReadyToInstall => Strings.About_UpdateBadgeReady,
            UpdateStage.Applying => Strings.About_UpdateBadgeReady,
            UpdateStage.Error => Strings.About_UpdateBadgeError,
            _ => Strings.About_UpdateBadgeIdle
        };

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

        _copiedBadgeCts?.Cancel();
        _copiedBadgeCts?.Dispose();
        _copiedBadgeCts = null;

        _manualCheckCts?.Cancel();
        _manualCheckCts?.Dispose();
        _manualCheckCts = null;
    }
}
