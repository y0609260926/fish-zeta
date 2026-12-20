using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.HighPerformance.Buffers;
using CommunityToolkit.Mvvm.ComponentModel;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.Views;

namespace FishZeta.ViewModels;

internal static class UiIconBatchDispatcher
{
    private const int MaxItemsPerFrame = 8;

    private readonly record struct PendingUpdate(
        WeakReference<FenceItemViewModel> Target,
        bool PreferJumbo,
        ImageSource Image,
        bool IsThumbnail);

    private static readonly ConcurrentQueue<PendingUpdate> Pending = new();
    private static readonly object Gate = new();
    private static Dispatcher? _activeDispatcher;
    private static bool _renderingHooked;
    private static bool _waitingForMotionSettle;
    private static bool _motionListenerRegistered;

    public static void Enqueue(
        Dispatcher dispatcher,
        WeakReference<FenceItemViewModel> target,
        bool preferJumbo,
        ImageSource image,
        bool isThumbnail)
    {
        Pending.Enqueue(new PendingUpdate(target, preferJumbo, image, isThumbnail));
        EnsureScheduled(dispatcher);
    }

    private static void EnsureScheduled(Dispatcher dispatcher)
    {
        lock (Gate)
        {
            _activeDispatcher = dispatcher;
            if (!_motionListenerRegistered)
            {
                _motionListenerRegistered = true;
                MotionHoldCoordinator.MotionSettled += OnMotionSettled;
            }

            if (MotionHoldCoordinator.IsAnyMotionActive)
            {
                _waitingForMotionSettle = true;
                return;
            }

            if (_renderingHooked)
                return;

            _renderingHooked = true;
        }

        _ = dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (Pending.IsEmpty)
            {
                lock (Gate)
                    _renderingHooked = false;
                return;
            }

            CompositionTarget.Rendering += OnFrameRendering;
        });
    }

    private static void OnMotionSettled()
    {
        Dispatcher? dispatcher;
        lock (Gate)
        {
            if (!_waitingForMotionSettle || Pending.IsEmpty)
            {
                _waitingForMotionSettle = false;
                return;
            }

            _waitingForMotionSettle = false;
            dispatcher = _activeDispatcher;
        }

        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            EnsureScheduled(dispatcher);
    }

    private static void OnFrameRendering(object? sender, EventArgs e)
    {
        if (MotionHoldCoordinator.IsAnyMotionActive)
        {
            CompositionTarget.Rendering -= OnFrameRendering;
            lock (Gate)
            {
                _renderingHooked = false;
                _waitingForMotionSettle = !Pending.IsEmpty;
            }
            return;
        }

        var processed = 0;
        while (processed < MaxItemsPerFrame && Pending.TryDequeue(out var update))
        {
            processed++;
            if (update.Target.TryGetTarget(out var vm))
                vm.ApplyAsyncImage(update.PreferJumbo, update.Image, update.IsThumbnail);
        }

        if (Pending.IsEmpty)
        {
            Dispatcher? retryDispatcher = null;
            CompositionTarget.Rendering -= OnFrameRendering;
            lock (Gate)
            {
                _renderingHooked = false;
                if (!Pending.IsEmpty)
                    retryDispatcher = _activeDispatcher;
            }

            if (retryDispatcher is not null && !retryDispatcher.HasShutdownStarted)
                EnsureScheduled(retryDispatcher);
        }
    }
}

public sealed partial class FenceItemViewModel : ObservableObject
{
    private readonly bool _isShellVirtual;
    private readonly bool _isDirectory;
    private readonly string _extension;
    private string _displayName;
    private bool _exists;
    private DateTime? _lastWriteTimeUtc;
    private WeakReference<ImageSource>? _iconRef;
    private bool _hasAssignedIcon;
    private bool _iconLoaded;
    private bool _hasThumbnail;
    private bool _preferJumbo;
    private int _iconLoadGeneration;
    private int _iconRetryCount;
    private ShortcutTargetInfo? _shortcutTarget;
    private bool _shortcutResolved;
    private bool _shortcutResolving;

    [ObservableProperty]
    private bool _isSelected;

    public FenceItemModel Model { get; }
    public string FullPath => Model.Path;
    public string NormalizedKey { get; }
    public bool IsShellVirtual => _isShellVirtual;
    public bool IsDirectory => _isDirectory;
    public bool Exists => _exists;
    public string Extension => _extension;
    public string DisplayName => _displayName;

    public DateTime LastWriteTimeUtc
    {
        get
        {
            if (_lastWriteTimeUtc is DateTime cached)
                return cached;

            if (_isShellVirtual)
            {
                _lastWriteTimeUtc = DateTime.MinValue;
                return DateTime.MinValue;
            }

            var resolved = DateTime.MinValue;
            try
            {
                if (_isDirectory)
                    resolved = Directory.GetLastWriteTimeUtc(FullPath);
                else if (File.Exists(FullPath))
                    resolved = File.GetLastWriteTimeUtc(FullPath);
            }
            catch
            {
                // Ignore IO errors
            }

            _lastWriteTimeUtc = resolved;
            return resolved;
        }
    }

    public string? ShortcutTarget => EnsureShortcutTargetResolved()?.TargetPath;

    public bool IsKnownBroken => !_exists || (_shortcutResolved && _shortcutTarget is { Exists: false });

    public bool IsBrokenTarget
    {
        get
        {
            if (!_exists)
                return true;

            var target = EnsureShortcutTargetResolved();
            return target is not null && !target.Exists;
        }
    }

    public long FileSizeBytes
    {
        get
        {
            if (_isShellVirtual || _isDirectory || !_exists)
                return 0;
            try
            {
                return new FileInfo(FullPath).Length;
            }
            catch
            {
                return 0;
            }
        }
    }

    public DateTime CreationTimeUtc
    {
        get
        {
            if (_isShellVirtual || !_exists)
                return DateTime.MinValue;
            try
            {
                return _isDirectory ? Directory.GetCreationTimeUtc(FullPath) : File.GetCreationTimeUtc(FullPath);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }
    }

    public string ToolTipText
    {
        get
        {
            if (_isShellVirtual)
                return _displayName;
            if (!_exists)
                return string.Format(Strings.FenceItem_TooltipMissingFormat, FullPath);

            // Use already-resolved or cached shortcut target without triggering eager COM resolution on container realization.
            // Full resolution is triggered lazily on ToolTipOpening via RequestShortcutTargetResolution().
            var target = _shortcutResolved ? _shortcutTarget : TryGetCachedShortcutTargetNoQueue();
            if (target is not null)
                return target.Exists
                    ? string.Format(Strings.FenceItem_TooltipTargetFormat, FullPath, target.TargetPath)
                    : string.Format(Strings.FenceItem_TooltipBrokenTargetFormat, FullPath, target.TargetPath);

            return FullPath;
        }
    }

    public void RequestShortcutTargetResolution()
    {
        if (!_shortcutResolved)
            _ = EnsureShortcutTargetResolved();
    }

    private ShortcutTargetInfo? TryGetCachedShortcutTargetNoQueue()
    {
        if (_isShellVirtual || _isDirectory || !_exists || !_extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            return null;

        if (ShellLinkHelper.TryGetCachedShortcutTarget(FullPath, _lastWriteTimeUtc?.Ticks, out var cached))
        {
            _shortcutResolved = true;
            _shortcutTarget = cached;
            return cached;
        }

        return null;
    }

    private ShortcutTargetInfo? EnsureShortcutTargetResolved()
    {
        if (_shortcutResolved)
            return _shortcutTarget;

        if (_isShellVirtual || _isDirectory || !_exists || !_extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            _shortcutResolved = true;
            return null;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || !dispatcher.CheckAccess())
        {
            _shortcutResolved = true;
            _shortcutTarget = ShellLinkHelper.ResolveShortcutTarget(FullPath);
            return _shortcutTarget;
        }

        if (ShellLinkHelper.TryGetCachedShortcutTarget(FullPath, _lastWriteTimeUtc?.Ticks, out var cached))
        {
            _shortcutResolved = true;
            _shortcutTarget = cached;
            return _shortcutTarget;
        }

        if (!_shortcutResolving)
        {
            _shortcutResolving = true;
            var weakSelf = new WeakReference<FenceItemViewModel>(this);
            ShellLinkHelper.QueueResolveShortcutTarget(
                FullPath,
                resolved =>
                {
                    if (!weakSelf.TryGetTarget(out _))
                        return;

                    _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (!weakSelf.TryGetTarget(out var self))
                            return;

                        self._shortcutTarget = resolved;
                        self._shortcutResolved = true;
                        self._shortcutResolving = false;
                        self.OnPropertyChanged(nameof(ShortcutTarget));
                        self.OnPropertyChanged(nameof(IsBrokenTarget));
                        self.OnPropertyChanged(nameof(IsKnownBroken));
                        self.OnPropertyChanged(nameof(ToolTipText));
                    });
                },
                shouldProcess: () => weakSelf.TryGetTarget(out _));
        }

        return _shortcutTarget;
    }

    public ImageSource? Icon
    {
        get
        {
            ImageSource? currentIcon = null;
            if (_iconLoaded && _hasAssignedIcon && (_iconRef is null || !_iconRef.TryGetTarget(out currentIcon)))
            {
                // Underlying MemoryCache entry was evicted and GC'd; re-load on demand
                _iconLoaded = false;
                _hasThumbnail = false;
                _hasAssignedIcon = false;
            }

            if (!_iconLoaded)
            {
                _iconLoaded = true;
                ImageSource? preservedIcon = null;
                if (_iconRef is not null && _iconRef.TryGetTarget(out var existingIcon))
                    preservedIcon = existingIcon;

                var preferJumbo = _preferJumbo;
                var dispatcher = System.Windows.Application.Current?.Dispatcher;

                if (dispatcher is null)
                {
                    // Headless / unit-test execution without WPF Dispatcher
                    currentIcon = ShellIconService.GetIcon(FullPath, preferJumbo, _isDirectory, _exists);
                    SetIconRef(currentIcon);
                    return currentIcon;
                }

                var mayHaveThumbnail = !_isShellVirtual && !_isDirectory && _exists && ShellIconService.MayHaveThumbnail(FullPath);
                var knownNoThumb = false;
                if (mayHaveThumbnail && _lastWriteTimeUtc is DateTime knownTime)
                {
                    if (ShellIconService.TryGetCachedThumbnail(FullPath, preferJumbo, knownTime.Ticks, out var cachedThumb, out knownNoThumb)
                        && cachedThumb is not null)
                    {
                        _hasThumbnail = true;
                        SetIconRef(cachedThumb);
                        return cachedThumb;
                    }
                }

                var weakSelf = new WeakReference<FenceItemViewModel>(this);
                var loadGen = _iconLoadGeneration;

                if (ShellIconService.TryGetCachedIcon(FullPath, preferJumbo, _isDirectory, _exists, out var cachedIcon))
                {
                    currentIcon = cachedIcon;
                    SetIconRef(cachedIcon);
                }
                else
                {
                    if (preservedIcon is not null)
                    {
                        // Keep the previously rendered icon visible until the refreshed icon arrives (prevents blank flicker)
                        currentIcon = preservedIcon;
                        SetIconRef(preservedIcon);
                    }
                    else if (!_isShellVirtual
                        && ShellIconService.TryGetCachedFallbackIcon(FullPath, _isDirectory, preferJumbo, out var fallbackIcon)
                        && fallbackIcon is not null)
                    {
                        currentIcon = fallbackIcon;
                        SetIconRef(fallbackIcon);
                    }
                    else
                    {
                        currentIcon = null;
                        SetIconRef(null);
                    }

                    ShellIconService.QueueIcon(
                        FullPath,
                        preferJumbo,
                        _isDirectory,
                        _exists,
                        img =>
                        {
                            if (img is null)
                            {
                                if (!dispatcher.HasShutdownStarted)
                                {
                                    _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                                    {
                                        if (!weakSelf.TryGetTarget(out var self)
                                            || self._preferJumbo != preferJumbo
                                            || self._iconLoadGeneration != loadGen)
                                        {
                                            return;
                                        }

                                        if (self._iconRetryCount < 1)
                                        {
                                            self._iconRetryCount++;
                                            self._iconLoaded = false;
                                            self.OnPropertyChanged(nameof(Icon));
                                        }
                                        else if (!self._hasAssignedIcon)
                                        {
                                            self.SetIconRef(ShellIconService.BrokenIconPlaceholder);
                                            self.OnPropertyChanged(nameof(Icon));
                                        }
                                    });
                                }
                                return;
                            }
                            UiIconBatchDispatcher.Enqueue(dispatcher, weakSelf, preferJumbo, img, isThumbnail: false);
                        },
                        shouldProcess: () => weakSelf.TryGetTarget(out var self) && self._preferJumbo == preferJumbo && self._iconLoadGeneration == loadGen);
                }

                if (mayHaveThumbnail && !knownNoThumb)
                {
                    long? knownTicks = _lastWriteTimeUtc?.Ticks;
                    ShellIconService.QueueThumbnail(
                        FullPath,
                        preferJumbo,
                        knownTicks,
                        thumb =>
                        {
                            if (thumb is null)
                                return;
                            UiIconBatchDispatcher.Enqueue(dispatcher, weakSelf, preferJumbo, thumb, isThumbnail: true);
                        },
                        shouldProcess: () => weakSelf.TryGetTarget(out var self) && self._preferJumbo == preferJumbo);
                }

                return currentIcon;
            }

            if (_iconRef is not null && _iconRef.TryGetTarget(out var live))
                return live;

            return null;
        }
    }

    private void SetIconRef(ImageSource? image)
    {
        if (image is not null)
        {
            _iconRef = new WeakReference<ImageSource>(image);
            _hasAssignedIcon = true;
        }
        else
        {
            _iconRef = null;
            _hasAssignedIcon = false;
        }
    }

    internal void ApplyAsyncImage(bool preferJumbo, ImageSource image, bool isThumbnail)
    {
        if (_preferJumbo != preferJumbo)
            return;

        if (!isThumbnail && _hasThumbnail)
            return;

        if (isThumbnail)
            _hasThumbnail = true;

        _iconRetryCount = 0;
        SetIconRef(image);
        OnPropertyChanged(nameof(Icon));

        if (!_isShellVirtual
            && !_isDirectory
            && _exists
            && _extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            && !_shortcutResolved
            && ShellLinkHelper.TryGetCachedShortcutTarget(FullPath, _lastWriteTimeUtc?.Ticks, out var cachedTarget))
        {
            _shortcutTarget = cachedTarget;
            _shortcutResolved = true;
            OnPropertyChanged(nameof(ShortcutTarget));
            OnPropertyChanged(nameof(IsBrokenTarget));
            OnPropertyChanged(nameof(IsKnownBroken));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public FenceItemViewModel(FenceItemModel model, bool preferJumbo = false)
    {
        Model = model;
        _preferJumbo = preferJumbo;
        NormalizedKey = DesktopCanvasService.NormalizeKey(model.Path);
        InitializeMetadata(out _isShellVirtual, out _isDirectory, out _exists, out _extension, out _displayName);
    }

    public FenceItemViewModel(
        FenceItemModel model,
        bool preferJumbo,
        bool knownIsDirectory,
        bool knownExists,
        DateTime? knownLastWriteTimeUtc = null)
    {
        Model = model;
        _preferJumbo = preferJumbo;
        NormalizedKey = DesktopCanvasService.NormalizeKey(model.Path);
        _isShellVirtual = SystemShellIcons.IsShellVirtualPath(FullPath);
        _isDirectory = !_isShellVirtual && knownIsDirectory;
        _exists = _isShellVirtual || knownExists;
        _extension = (_isShellVirtual || _isDirectory)
            ? string.Empty
            : StringPool.Shared.GetOrAdd(Path.GetExtension(FullPath.AsSpan()));
        _lastWriteTimeUtc = knownLastWriteTimeUtc;
        _displayName = ResolveDisplayName(_isShellVirtual);
    }

    private void InitializeMetadata(
        out bool isShellVirtual,
        out bool isDirectory,
        out bool exists,
        out string extension,
        out string displayName)
    {
        isShellVirtual = SystemShellIcons.IsShellVirtualPath(FullPath);
        isDirectory = !isShellVirtual && Directory.Exists(FullPath);
        exists = isShellVirtual || isDirectory || File.Exists(FullPath);
        extension = (isShellVirtual || isDirectory)
            ? string.Empty
            : StringPool.Shared.GetOrAdd(Path.GetExtension(FullPath.AsSpan()));
        displayName = ResolveDisplayName(isShellVirtual);
    }

    private string ResolveDisplayName(bool isShellVirtual)
    {
        if (!string.IsNullOrWhiteSpace(Model.CustomName))
            return Model.CustomName.Trim();

        if (isShellVirtual)
            return SystemShellIcons.TryGetDisplayName(FullPath) ?? FullPath;

        var fileName = Path.GetFileName(FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(fileName))
            return FullPath;

        var ext = Path.GetExtension(fileName);
        if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFileNameWithoutExtension(fileName);
        }

        return fileName;
    }

    public void UpdateMetadata(bool exists, DateTime? lastWriteTimeUtc)
    {
        if (lastWriteTimeUtc.HasValue)
            _lastWriteTimeUtc = lastWriteTimeUtc;

        var liveExists = _isShellVirtual || exists;
        if (liveExists != _exists)
        {
            _exists = liveExists;
            OnPropertyChanged(nameof(Exists));
            OnPropertyChanged(nameof(IsKnownBroken));
            ShellIconService.Current.InvalidatePath(FullPath);
            ShellLinkHelper.InvalidateCachePath(FullPath);
            InvalidateIcon();
        }
    }

    public bool CheckExistsOnDisk()
    {
        var liveExists = _isShellVirtual || Directory.Exists(FullPath) || File.Exists(FullPath);
        if (liveExists != _exists)
        {
            _exists = liveExists;
            OnPropertyChanged(nameof(Exists));
            OnPropertyChanged(nameof(IsKnownBroken));
            ShellIconService.Current.InvalidatePath(FullPath);
            ShellLinkHelper.InvalidateCachePath(FullPath);
            InvalidateIcon();
        }
        return liveExists;
    }

    public void UpdateIconResolution(bool preferJumbo)
    {
        if (_preferJumbo == preferJumbo)
            return;

        _preferJumbo = preferJumbo;
        InvalidateIcon();
    }

    public void InvalidateIcon()
    {
        _iconLoadGeneration++;
        _iconRetryCount = 0;
        _iconLoaded = false;
        _hasThumbnail = false;
        if (!_exists)
        {
            _iconRef = null;
            _hasAssignedIcon = false;
        }
        _lastWriteTimeUtc = null;
        _shortcutResolved = false;
        _shortcutResolving = false;
        _shortcutTarget = null;
        if (_extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            ShellLinkHelper.InvalidateCachePath(FullPath);
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(ShortcutTarget));
        OnPropertyChanged(nameof(IsBrokenTarget));
        OnPropertyChanged(nameof(IsKnownBroken));
        OnPropertyChanged(nameof(ToolTipText));
    }

    public void ShowProperties(IntPtr ownerHwnd)
        => ShellLinkHelper.ShowFileProperties(ownerHwnd, FullPath);

    public void SetCustomName(string? customName)
    {
        Model.CustomName = string.IsNullOrWhiteSpace(customName) ? null : customName.Trim();
        var nextDisplayName = ResolveDisplayName(_isShellVirtual);
        if (!string.Equals(_displayName, nextDisplayName, StringComparison.Ordinal))
        {
            _displayName = nextDisplayName;
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public void Open()
    {
        if (_isShellVirtual)
        {
            SystemShellIcons.Open(FullPath);
            return;
        }

        if (!CheckExistsOnDisk())
            return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = FullPath,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors (e.g. UAC cancel)
        }
    }

    public void OpenLocation()
    {
        if (_isShellVirtual)
            return;

        try
        {
            if (CheckExistsOnDisk())
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{FullPath}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                var dir = Path.GetDirectoryName(FullPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = dir,
                        UseShellExecute = true
                    });
                }
            }
        }
        catch
        {
            // Ignore shell errors
        }
    }

    public void CopyPath()
    {
        try
        {
            System.Windows.Clipboard.SetText(FullPath);
        }
        catch
        {
            // Ignore clipboard contention
        }
    }
}
