using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.ViewModels;

public sealed partial class FenceViewModel : ObservableObject
{
    public const double HeaderHeight = 32;
    public const double MinWidth = 180;
    public const double MinExpandedHeight = 110;

    internal sealed record PortalEntrySnapshot(
        string Path,
        bool IsDirectory,
        DateTime LastWriteTimeUtc);

    private readonly IMessenger _messenger;
    private readonly ILogger _logger;
    private readonly object _reloadGate = new();
    private CancellationTokenSource? _reloadCts;
    private int _motionHoldCount;
    private bool _deferredReloadPending;
    private bool _deferredExistenceRefreshPending;
    private int _selectionAnchorIndex = -1;
    private string _trimmedFilter = string.Empty;
    private bool _portalDirectoryExists;
    private string _activePortalPath = string.Empty;
    private System.Windows.Media.Brush _backgroundBrush = null!;
    private System.Windows.Media.Brush _headerBrush = null!;
    private System.Windows.Media.Brush _textBrush = null!;
    private System.Windows.Media.Brush _borderBrush = null!;
    private System.Windows.Media.Brush _headerDividerBrush = null!;
    private System.Windows.Media.Brush _headerButtonHoverBrush = null!;
    private System.Windows.Media.Brush _headerButtonPressedBrush = null!;
    private System.Windows.Media.Brush _subBarBackgroundBrush = null!;
    private System.Windows.Media.Brush _tileHoverFillBrush = null!;
    private System.Windows.Media.Brush _tileHoverBorderBrush = null!;
    private System.Windows.Media.Brush _inlineInputBackgroundBrush = null!;
    private System.Windows.Media.Brush _inlineInputBorderBrush = null!;
    private System.Windows.Media.Brush _topHighlightBrush = null!;

    [ObservableProperty]
    private bool _isLocked;

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private bool _isDragOver;

    [ObservableProperty]
    private bool _isFocusHighlighted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBodyVisible))]
    [NotifyPropertyChangedFor(nameof(Height))]
    private bool _isPeekExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilter))]
    private string _filterText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    [NotifyPropertyChangedFor(nameof(EmptyStateGlyph))]
    private bool _isLoading;

    public FenceModel Model { get; }
    public BatchObservableCollection<FenceItemViewModel> Items { get; } = [];
    public ICollectionView ItemsView { get; }
    public bool HasFilter => !string.IsNullOrWhiteSpace(FilterText);
    public bool IsBodyVisible => !IsRolledUp || IsPeekExpanded;
    public bool IsMotionHeld => _motionHoldCount > 0;
    public bool HasTabs => Model.Tabs.Count > 1;
    public IReadOnlyList<FenceTabModel> Tabs => Model.Tabs;
    public int ActiveTabIndex => Model.ActiveTabIndex;
    public int PageIndex
    {
        get => Model.PageIndex;
        set
        {
            var clamped = Math.Max(0, value);
            if (Model.PageIndex != clamped)
            {
                Model.PageIndex = clamped;
                OnPropertyChanged();
                _messenger.Send(new FencePageChangedMessage(Id, clamped));
                NotifyConfigChanged();
            }
        }
    }

    /// <summary>
    /// Refreshes layout bindings after external model mutations (e.g. monitor profile restore or screen clamping).
    /// </summary>
    public void SyncFromModelLayout()
    {
        if (IsPeekExpanded)
            IsPeekExpanded = false;
        OnPropertyChanged(nameof(X));
        OnPropertyChanged(nameof(Y));
        OnPropertyChanged(nameof(Width));
        OnPropertyChanged(nameof(Height));
        OnPropertyChanged(nameof(IsRolledUp));
        OnPropertyChanged(nameof(IsBodyVisible));
        OnPropertyChanged(nameof(PageIndex));
    }

    public bool HoverPeekEnabled
    {
        get => Model.HoverPeekEnabled;
        set
        {
            if (SetProperty(Model.HoverPeekEnabled, value, Model, static (m, v) => m.HoverPeekEnabled = v))
                NotifyConfigChanged();
        }
    }

    public EdgeDockSide EdgeDockSide
    {
        get => Model.EdgeDockSide;
        set
        {
            if (SetProperty(Model.EdgeDockSide, value, Model, static (m, v) => m.EdgeDockSide = v))
            {
                OnPropertyChanged(nameof(IsEdgeDocked));
                NotifyConfigChanged();
            }
        }
    }

    public bool EdgeAutoHideEnabled
    {
        get => Model.EdgeAutoHideEnabled;
        set
        {
            if (SetProperty(Model.EdgeAutoHideEnabled, value, Model, static (m, v) => m.EdgeAutoHideEnabled = v))
            {
                OnPropertyChanged(nameof(IsEdgeDocked));
                NotifyConfigChanged();
            }
        }
    }

    public bool IsEdgeDocked => EdgeAutoHideEnabled && EdgeDockSide != EdgeDockSide.None;

    public bool FadeWhenInactive
    {
        get => Model.FadeWhenInactive;
        set
        {
            if (SetProperty(Model.FadeWhenInactive, value, Model, static (m, v) => m.FadeWhenInactive = v))
                NotifyConfigChanged();
        }
    }

    public double InactiveOpacity
    {
        get => Model.InactiveOpacity;
        set
        {
            var clamped = Math.Clamp(value, 0.1, 0.95);
            if (Math.Abs(Model.InactiveOpacity - clamped) > 0.005)
            {
                Model.InactiveOpacity = clamped;
                OnPropertyChanged();
                NotifyConfigChanged();
            }
        }
    }

    public string PortalExtensionFilter
    {
        get => Model.PortalExtensionFilter;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (SetProperty(Model.PortalExtensionFilter, normalized, Model, static (m, v) => m.PortalExtensionFilter = v))
            {
                OnPropertyChanged(nameof(HasPortalExtensionFilter));
                OnPropertyChanged(nameof(ShowPortalBar));
                NotifyConfigChanged();
                if (IsPortal)
                    RequestBackgroundReload();
            }
        }
    }

    public bool HasPortalExtensionFilter => IsPortal && !string.IsNullOrWhiteSpace(PortalExtensionFilter);
    public bool ShowPortalBar => CanNavigatePortalUp || HasPortalExtensionFilter;

    [RelayCommand]
    public void ClearPortalExtensionFilter() => PortalExtensionFilter = string.Empty;

    public bool PortalShowHidden
    {
        get => Model.PortalShowHidden;
        set
        {
            if (SetProperty(Model.PortalShowHidden, value, Model, static (m, v) => m.PortalShowHidden = v))
            {
                NotifyConfigChanged();
                if (IsPortal)
                    RequestBackgroundReload();
            }
        }
    }

    public SmartQueryKind SmartQueryKind
    {
        get => Model.SmartQueryKind;
        set
        {
            if (SetProperty(Model.SmartQueryKind, value, Model, static (m, v) => m.SmartQueryKind = v))
            {
                NotifyConfigChanged();
                if (IsSmartQuery)
                    RequestBackgroundReload();
            }
        }
    }

    public string SmartQueryFilter
    {
        get => Model.SmartQueryFilter;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (SetProperty(Model.SmartQueryFilter, normalized, Model, static (m, v) => m.SmartQueryFilter = v))
            {
                NotifyConfigChanged();
                if (IsSmartQuery)
                    RequestBackgroundReload();
            }
        }
    }

    public int SmartQueryDays
    {
        get => Model.SmartQueryDays;
        set
        {
            var clamped = Math.Clamp(value, 1, 365);
            if (SetProperty(Model.SmartQueryDays, clamped, Model, static (m, v) => m.SmartQueryDays = v))
            {
                NotifyConfigChanged();
                if (IsSmartQuery)
                    RequestBackgroundReload();
            }
        }
    }

    public string SmartQueryRoots
    {
        get => Model.SmartQueryRoots;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (SetProperty(Model.SmartQueryRoots, normalized, Model, static (m, v) => m.SmartQueryRoots = v))
            {
                NotifyConfigChanged();
                if (IsSmartQuery)
                    RequestBackgroundReload();
            }
        }
    }

    public bool SmartQueryRecursive
    {
        get => Model.SmartQueryRecursive;
        set
        {
            if (SetProperty(Model.SmartQueryRecursive, value, Model, static (m, v) => m.SmartQueryRecursive = v))
            {
                NotifyConfigChanged();
                if (IsSmartQuery)
                    RequestBackgroundReload();
            }
        }
    }

    public event Action<bool, FenceCornerStyle>? BackdropChanged;

    partial void OnFilterTextChanged(string value)
    {
        _trimmedFilter = value.Trim();
        if (string.IsNullOrEmpty(_trimmedFilter))
        {
            if (ItemsView.Filter is not null)
                ItemsView.Filter = null;
        }
        else if (ItemsView.Filter is null)
        {
            ItemsView.Filter = FilterPredicate;
        }
        else
        {
            ItemsView.Refresh();
        }
        OnPropertyChanged(nameof(IsEmptyView));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(EmptyStateGlyph));
    }

    private bool FilterPredicate(object obj)
    {
        if (string.IsNullOrEmpty(_trimmedFilter))
            return true;

        if (obj is not FenceItemViewModel vm)
            return false;

        return PinyinSearchHelper.ScoreMatch(vm.DisplayName, _trimmedFilter) > 0
               || vm.FullPath.Contains(_trimmedFilter, StringComparison.OrdinalIgnoreCase);
    }

    public string Id => Model.Id;
    public FenceKind Kind => Model.Kind;
    public bool IsPortal => Model.Kind == FenceKind.FolderPortal;
    public bool IsSmartQuery => Model.Kind == FenceKind.SmartQuery;
    public string PortalPath => Model.PortalPath ?? string.Empty;
    public string ActivePortalPath => string.IsNullOrWhiteSpace(_activePortalPath) ? PortalPath : _activePortalPath;
    public bool CanNavigatePortalUp =>
        IsPortal
        && !string.IsNullOrWhiteSpace(PortalPath)
        && !string.IsNullOrWhiteSpace(_activePortalPath)
        && !string.Equals(
            DesktopCanvasService.NormalizeKey(_activePortalPath),
            DesktopCanvasService.NormalizeKey(PortalPath),
            StringComparison.OrdinalIgnoreCase);

    public string PortalBreadcrumbText
    {
        get
        {
            if (!CanNavigatePortalUp)
                return string.Empty;

            try
            {
                var rel = Path.GetRelativePath(PortalPath, ActivePortalPath);
                return rel.Replace('\\', '/');
            }
            catch
            {
                return Path.GetFileName(FileOperationHelper.TrimTrailingSeparators(ActivePortalPath));
            }
        }
    }

    public bool IsEmptyView => ItemsView.IsEmpty;

    public string EmptyHint => IsLoading
        ? Strings.Fence_EmptyLoading
        : (HasFilter && Items.Count > 0)
            ? Strings.Fence_EmptyFilterHint
            : IsPortal
                ? (_portalDirectoryExists ? Strings.Fence_EmptyPortalFolder : Strings.Fence_EmptyPortalMissing)
                : Strings.Fence_EmptyDropHint;

    public string EmptyStateGlyph => IsLoading
        ? "\uE895"
        : (HasFilter && Items.Count > 0)
            ? "\uE721"
            : IsPortal
                ? (_portalDirectoryExists ? "\uE8B7" : "\uE7BA")
                : "\uE896";

    public string Title
    {
        get => Model.Title;
        set
        {
            var trimmed = string.IsNullOrWhiteSpace(value) ? Strings.Fence_Untitled : value.Trim();
            if (SetProperty(Model.Title, trimmed, Model, static (m, v) => m.Title = v))
                NotifyConfigChanged();
        }
    }

    internal bool SuppressModelBoundsSync { get; set; }

    public double X
    {
        get => Model.X;
        set
        {
            if (SuppressModelBoundsSync)
                return;
            if (Math.Abs(Model.X - value) > 0.1)
                SetProperty(Model.X, value, Model, static (m, v) => m.X = v);
        }
    }

    public double Y
    {
        get => Model.Y;
        set
        {
            if (SuppressModelBoundsSync)
                return;
            if (Math.Abs(Model.Y - value) > 0.1)
                SetProperty(Model.Y, value, Model, static (m, v) => m.Y = v);
        }
    }

    public double Width
    {
        get => Model.Width;
        set
        {
            if (SuppressModelBoundsSync)
                return;
            var clamped = Math.Max(MinWidth, value);
            if (Math.Abs(Model.Width - clamped) > 0.1)
                SetProperty(Model.Width, clamped, Model, static (m, v) => m.Width = v);
        }
    }

    public double Height
    {
        get => (IsRolledUp && IsPeekExpanded) ? Math.Max(MinExpandedHeight, Model.ExpandedHeight) : Model.Height;
        set
        {
            if (SuppressModelBoundsSync || (IsRolledUp && IsPeekExpanded))
                return;

            var minH = IsRolledUp ? HeaderHeight : MinExpandedHeight;
            var clamped = Math.Max(minH, value);
            if (Math.Abs(Model.Height - clamped) > 0.1)
            {
                Model.Height = clamped;
                if (!IsRolledUp)
                    Model.ExpandedHeight = clamped;
                OnPropertyChanged();
            }
        }
    }

    public bool IsRolledUp
    {
        get => Model.IsRolledUp;
        set
        {
            if (Model.IsRolledUp != value)
            {
                if (IsPeekExpanded)
                    IsPeekExpanded = false;
                if (value)
                {
                    Model.ExpandedHeight = Math.Max(MinExpandedHeight, Model.Height);
                    Model.IsRolledUp = true;
                    Model.Height = HeaderHeight;
                }
                else
                {
                    Model.IsRolledUp = false;
                    Model.Height = Math.Max(MinExpandedHeight, Model.ExpandedHeight);
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(IsBodyVisible));
                OnPropertyChanged(nameof(Height));
                OnPropertyChanged(nameof(RollUpGlyph));
                NotifyConfigChanged();
            }
        }
    }

    public string RollUpGlyph => IsRolledUp ? "▾" : "▴";

    public bool EnableBlur
    {
        get => Model.EnableBlur;
        set
        {
            if (SetProperty(Model.EnableBlur, value, Model, static (m, v) => m.EnableBlur = v))
            {
                BackdropChanged?.Invoke(value, CornerStyle);
                NotifyConfigChanged();
            }
        }
    }

    public static double GetCornerRadiusValue(FenceCornerStyle cornerStyle) => cornerStyle switch
    {
        FenceCornerStyle.RoundSmall => 4.0,
        FenceCornerStyle.DoNotRound => 0.0,
        _ => 8.0
    };

    public double OuterCornerRadiusValue => GetCornerRadiusValue(CornerStyle);
    public System.Windows.CornerRadius OuterCornerRadius => new(OuterCornerRadiusValue);

    public FenceCornerStyle CornerStyle
    {
        get => Model.CornerStyle;
        set
        {
            if (SetProperty(Model.CornerStyle, value, Model, static (m, v) => m.CornerStyle = v))
            {
                OnPropertyChanged(nameof(OuterCornerRadiusValue));
                OnPropertyChanged(nameof(OuterCornerRadius));
                BackdropChanged?.Invoke(EnableBlur, value);
                NotifyConfigChanged();
            }
        }
    }

    public bool CenterIconsHorizontally
    {
        get => Model.CenterIconsHorizontally;
        set
        {
            if (SetProperty(Model.CenterIconsHorizontally, value, Model, static (m, v) => m.CenterIconsHorizontally = v))
                NotifyConfigChanged();
        }
    }

    public FenceSortMode SortMode
    {
        get => Model.SortMode;
        set
        {
            if (SetProperty(Model.SortMode, value, Model, static (m, v) => m.SortMode = v))
            {
                ApplySort();
                NotifyConfigChanged();
            }
        }
    }

    public FenceViewMode ViewMode
    {
        get => Model.ViewMode;
        set
        {
            if (SetProperty(Model.ViewMode, value, Model, static (m, v) => m.ViewMode = v))
            {
                OnPropertyChanged(nameof(IsListView));
                NotifyConfigChanged();
            }
        }
    }

    public bool IsListView => Model.ViewMode == FenceViewMode.List;

    public double FenceOpacity
    {
        get => Math.Clamp(Model.Opacity, 0.18, 1.0);
        set
        {
            var clamped = Math.Clamp(value, 0.18, 1.0);
            if (Math.Abs(Model.Opacity - clamped) > 0.005)
            {
                Model.Opacity = clamped;
                RebuildTintBrushes();
                OnPropertyChanged();
                OnPropertyChanged(nameof(BackgroundBrush));
                OnPropertyChanged(nameof(HeaderBrush));
                OnPropertyChanged(nameof(UseIconTextShadow));
                NotifyConfigChanged();
            }
        }
    }

    public int IconSize
    {
        get => Math.Clamp(Model.IconSize, 24, 64);
        set
        {
            var clamped = Math.Clamp(value, 24, 64);
            if (Model.IconSize != clamped)
            {
                Model.IconSize = clamped;
                var preferJumbo = ShellIconService.ShouldPreferJumbo(clamped);
                foreach (var item in Items)
                    item.UpdateIconResolution(preferJumbo);

                OnPropertyChanged();
                OnPropertyChanged(nameof(ItemTileWidth));
                OnPropertyChanged(nameof(ItemCellWidth));
                OnPropertyChanged(nameof(ItemCellHeight));
                OnPropertyChanged(nameof(ListIconSize));
                NotifyConfigChanged();
            }
        }
    }

    public double ItemTileWidth => Math.Max(76, IconSize + 30);
    public double ItemCellWidth => ItemTileWidth + 4;
    public double ItemCellHeight => IconSize + 54;
    public int ListIconSize => Math.Clamp((int)Math.Round(IconSize * 0.42), 16, 28);

    public System.Windows.Media.Brush BackgroundBrush => _backgroundBrush;
    public System.Windows.Media.Brush HeaderBrush => _headerBrush;
    public System.Windows.Media.Brush TextBrush => _textBrush;
    public System.Windows.Media.Brush FenceBorderBrush => _borderBrush;
    public System.Windows.Media.Brush HeaderDividerBrush => _headerDividerBrush;
    public System.Windows.Media.Brush HeaderButtonHoverBrush => _headerButtonHoverBrush;
    public System.Windows.Media.Brush HeaderButtonPressedBrush => _headerButtonPressedBrush;
    public System.Windows.Media.Brush SubBarBackgroundBrush => _subBarBackgroundBrush;
    public System.Windows.Media.Brush TileHoverFillBrush => _tileHoverFillBrush;
    public System.Windows.Media.Brush TileHoverBorderBrush => _tileHoverBorderBrush;
    public System.Windows.Media.Brush InlineInputBackgroundBrush => _inlineInputBackgroundBrush;
    public System.Windows.Media.Brush InlineInputBorderBrush => _inlineInputBorderBrush;
    public System.Windows.Media.Brush TopHighlightBrush => _topHighlightBrush;
    public bool FollowSystemTheme => Model.FollowSystemTheme;
    public bool UseIconTextShadow => _useIconTextShadow;

    private bool _useIconTextShadow;

    public FenceViewModel(
        FenceModel model,
        bool isLocked,
        bool loadItemsImmediately = true,
        IMessenger? messenger = null,
        ILogger? logger = null)
    {
        Model = model;
        _isLocked = isLocked;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? NullLogger.Instance;
        ItemsView = CollectionViewSource.GetDefaultView(Items);

        if (Model.ExpandedHeight < MinExpandedHeight)
            Model.ExpandedHeight = Math.Max(MinExpandedHeight, Model.Height);
        if (Model.IsRolledUp)
            Model.Height = HeaderHeight;
        _activePortalPath = Model.PortalPath ?? string.Empty;

        RebuildBrushes();
        if (loadItemsImmediately)
            ReloadItems();
        else
            IsLoading = true;
    }

    public bool NavigateIntoPortalFolder(string directoryPath)
    {
        if (!IsPortal || string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return false;

        if (!string.IsNullOrWhiteSpace(PortalPath) && !FileOperationHelper.IsSameOrSubPath(PortalPath, directoryPath))
            return false;

        SetActivePortalPath(directoryPath, $"PortalNav({Title})");
        return true;
    }

    [RelayCommand]
    public void NavigatePortalUp()
    {
        if (!CanNavigatePortalUp)
            return;

        var parent = Path.GetDirectoryName(FileOperationHelper.TrimTrailingSeparators(ActivePortalPath));
        if (string.IsNullOrWhiteSpace(parent) || !FileOperationHelper.IsSameOrSubPath(PortalPath, parent))
            parent = PortalPath;

        SetActivePortalPath(parent, $"PortalNavUp({Title})");
    }

    [RelayCommand]
    public void NavigatePortalRoot()
    {
        if (!CanNavigatePortalUp)
            return;

        SetActivePortalPath(PortalPath, $"PortalNavRoot({Title})");
    }

    private void SetActivePortalPath(string nextPath, string reloadReason)
    {
        _activePortalPath = nextPath;
        OnPropertyChanged(nameof(ActivePortalPath));
        OnPropertyChanged(nameof(CanNavigatePortalUp));
        OnPropertyChanged(nameof(ShowPortalBar));
        OnPropertyChanged(nameof(PortalBreadcrumbText));
        _messenger.Send(new PortalPathNavigatedMessage(Id, _activePortalPath));
        ReloadItemsAsync().SafeFireAndForget(_logger, reloadReason);
    }

    public void SelectTab(int index)
    {
        if (Model.Tabs.Count <= 1 || index < 0 || index >= Model.Tabs.Count || index == Model.ActiveTabIndex)
            return;

        SyncCurrentToActiveTab();
        Model.ActiveTabIndex = index;
        LoadFromTab(Model.Tabs[index]);
        NotifyTabPropertiesChanged();
        NotifyConfigChanged();
        ReloadItemsAsync().SafeFireAndForget(_logger, $"TabSwitch({Title})");
    }

    public void MergeFromFenceModel(FenceModel other)
    {
        if (ReferenceEquals(other, Model))
            return;

        if (Model.Tabs.Count == 0)
            Model.Tabs.Add(CreateTabFromFence(Model));
        else
            SyncCurrentToActiveTab();

        if (other.Tabs.Count > 0)
        {
            foreach (var t in other.Tabs)
                Model.Tabs.Add(t);
        }
        else
        {
            Model.Tabs.Add(CreateTabFromFence(other));
        }

        Model.ActiveTabIndex = Model.Tabs.Count - 1;
        LoadFromTab(Model.Tabs[Model.ActiveTabIndex]);
        NotifyTabPropertiesChanged();
        NotifyConfigChanged();
        ReloadItemsAsync().SafeFireAndForget(_logger, $"TabMerge({Title})");
    }

    public FenceModel? DetachTab(int index)
    {
        if (Model.Tabs.Count <= 1 || index < 0 || index >= Model.Tabs.Count)
            return null;

        SyncCurrentToActiveTab();
        var detachedTab = Model.Tabs[index];
        Model.Tabs.RemoveAt(index);

        var newIndex = Math.Clamp(Model.ActiveTabIndex, 0, Model.Tabs.Count - 1);
        Model.ActiveTabIndex = newIndex;
        LoadFromTab(Model.Tabs[newIndex]);
        if (Model.Tabs.Count <= 1)
            Model.Tabs.Clear();

        NotifyTabPropertiesChanged();
        NotifyConfigChanged();
        ReloadItemsAsync().SafeFireAndForget(_logger, $"TabDetach({Title})");

        return new FenceModel
        {
            Title = detachedTab.Title,
            Kind = detachedTab.Kind,
            PortalPath = detachedTab.PortalPath,
            SmartQueryKind = detachedTab.SmartQueryKind,
            SmartQueryFilter = detachedTab.SmartQueryFilter,
            SmartQueryDays = detachedTab.SmartQueryDays,
            PageIndex = Model.PageIndex,
            X = Model.X + 32,
            Y = Model.Y + 32,
            Width = Model.Width,
            Height = Model.ExpandedHeight,
            ExpandedHeight = Model.ExpandedHeight,
            FollowSystemTheme = Model.FollowSystemTheme,
            BackgroundHex = Model.BackgroundHex,
            HeaderHex = Model.HeaderHex,
            TextHex = Model.TextHex,
            BorderHex = Model.BorderHex,
            Opacity = Model.Opacity,
            EnableBlur = Model.EnableBlur,
            IconSize = Model.IconSize,
            SortMode = Model.SortMode,
            ViewMode = Model.ViewMode,
            CornerStyle = Model.CornerStyle,
            CenterIconsHorizontally = Model.CenterIconsHorizontally,
            HoverPeekEnabled = Model.HoverPeekEnabled,
            Items = detachedTab.Items
        };
    }

    private static FenceTabModel CreateTabFromFence(FenceModel m) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Title = m.Title,
        Kind = m.Kind,
        PortalPath = m.PortalPath,
        SmartQueryKind = m.SmartQueryKind,
        SmartQueryFilter = m.SmartQueryFilter,
        SmartQueryDays = m.SmartQueryDays,
        SmartQueryRoots = m.SmartQueryRoots,
        SmartQueryRecursive = m.SmartQueryRecursive,
        PortalExtensionFilter = m.PortalExtensionFilter,
        PortalShowHidden = m.PortalShowHidden,
        Items = [.. m.Items]
    };

    private void SyncCurrentToActiveTab()
    {
        if (Model.Tabs.Count == 0 || Model.ActiveTabIndex < 0 || Model.ActiveTabIndex >= Model.Tabs.Count)
            return;

        var tab = Model.Tabs[Model.ActiveTabIndex];
        tab.Title = Model.Title;
        tab.Kind = Model.Kind;
        tab.PortalPath = Model.PortalPath;
        tab.PortalExtensionFilter = Model.PortalExtensionFilter;
        tab.PortalShowHidden = Model.PortalShowHidden;
        tab.SmartQueryKind = Model.SmartQueryKind;
        tab.SmartQueryFilter = Model.SmartQueryFilter;
        tab.SmartQueryDays = Model.SmartQueryDays;
        tab.SmartQueryRoots = Model.SmartQueryRoots;
        tab.SmartQueryRecursive = Model.SmartQueryRecursive;
        tab.Items = [.. Model.Items];
    }

    private void LoadFromTab(FenceTabModel tab)
    {
        Model.Title = tab.Title;
        Model.Kind = tab.Kind;
        Model.PortalPath = tab.PortalPath;
        Model.PortalExtensionFilter = tab.PortalExtensionFilter;
        Model.PortalShowHidden = tab.PortalShowHidden;
        Model.SmartQueryKind = tab.SmartQueryKind;
        Model.SmartQueryFilter = tab.SmartQueryFilter;
        Model.SmartQueryDays = tab.SmartQueryDays;
        Model.SmartQueryRoots = tab.SmartQueryRoots;
        Model.SmartQueryRecursive = tab.SmartQueryRecursive;
        Model.Items = [.. tab.Items];
        _activePortalPath = tab.PortalPath ?? string.Empty;
    }

    private void NotifyTabPropertiesChanged()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(IsPortal));
        OnPropertyChanged(nameof(IsSmartQuery));
        OnPropertyChanged(nameof(PortalPath));
        OnPropertyChanged(nameof(ActivePortalPath));
        OnPropertyChanged(nameof(CanNavigatePortalUp));
        OnPropertyChanged(nameof(PortalExtensionFilter));
        OnPropertyChanged(nameof(HasPortalExtensionFilter));
        OnPropertyChanged(nameof(ShowPortalBar));
        OnPropertyChanged(nameof(PortalBreadcrumbText));
        OnPropertyChanged(nameof(HasTabs));
        OnPropertyChanged(nameof(Tabs));
        OnPropertyChanged(nameof(ActiveTabIndex));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(EmptyStateGlyph));
    }

    public void ReloadItems()
    {
        CancelPendingReload();

        var preferJumbo = ShellIconService.ShouldPreferJumbo(IconSize);
        var existingByKey = new Dictionary<string, FenceItemViewModel>(Items.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in Items)
            existingByKey.TryAdd(existing.NormalizedKey, existing);

        var desired = new List<FenceItemViewModel>();

        if (IsPortal)
        {
            var (dirExists, entries) = EnumeratePortalEntries(ActivePortalPath, Model.PortalExtensionFilter, Model.PortalShowHidden);
            _portalDirectoryExists = dirExists;

            foreach (var entry in entries)
            {
                var key = DesktopCanvasService.NormalizeKey(entry.Path);
                if (existingByKey.TryGetValue(key, out var reusable))
                {
                    reusable.UpdateMetadata(exists: true, entry.LastWriteTimeUtc);
                    reusable.UpdateIconResolution(preferJumbo);
                    desired.Add(reusable);
                }
                else
                {
                    desired.Add(new FenceItemViewModel(
                        new FenceItemModel { Path = entry.Path },
                        preferJumbo,
                        knownIsDirectory: entry.IsDirectory,
                        knownExists: true,
                        knownLastWriteTimeUtc: entry.LastWriteTimeUtc));
                }
            }
        }
        else if (IsSmartQuery)
        {
            var entries = EnumerateSmartQueryEntries(
                Model.SmartQueryKind,
                Model.SmartQueryFilter,
                Model.SmartQueryDays,
                customScanRoots: ParseSmartQueryRoots(Model.SmartQueryRoots),
                recursive: Model.SmartQueryRecursive);
            foreach (var entry in entries)
            {
                var key = DesktopCanvasService.NormalizeKey(entry.Path);
                if (existingByKey.TryGetValue(key, out var reusable))
                {
                    reusable.UpdateMetadata(exists: true, entry.LastWriteTimeUtc);
                    reusable.UpdateIconResolution(preferJumbo);
                    desired.Add(reusable);
                }
                else
                {
                    desired.Add(new FenceItemViewModel(
                        new FenceItemModel { Path = entry.Path },
                        preferJumbo,
                        knownIsDirectory: entry.IsDirectory,
                        knownExists: true,
                        knownLastWriteTimeUtc: entry.LastWriteTimeUtc));
                }
            }
        }
        else
        {
            Model.Items.RemoveAll(i => string.IsNullOrWhiteSpace(i.Path));
            foreach (var item in Model.Items)
            {
                var key = DesktopCanvasService.NormalizeKey(item.Path);
                if (existingByKey.TryGetValue(key, out var reusable) && ReferenceEquals(reusable.Model, item))
                {
                    reusable.CheckExistsOnDisk();
                    reusable.UpdateIconResolution(preferJumbo);
                    desired.Add(reusable);
                }
                else
                {
                    desired.Add(new FenceItemViewModel(item, preferJumbo));
                }
            }
        }

        if (Model.SortMode != FenceSortMode.Manual)
        {
            desired = SortList(desired, Model.SortMode);
            if (!IsPortal && !IsSmartQuery)
                Model.Items = desired.Select(vm => vm.Model).ToList();
        }

        Items.ReplaceAll(desired);
        IsLoading = false;
        OnPropertyChanged(nameof(IsEmptyView));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(EmptyStateGlyph));
    }

    [RelayCommand(IncludeCancelCommand = true, AllowConcurrentExecutions = true)]
    public async Task ReloadItemsAsync(CancellationToken externalCt = default)
    {
        var sw = Stopwatch.StartNew();
        var cts = BeginReloadCts(externalCt);
        var ct = cts.Token;

        var isPortal = IsPortal;
        var isSmartQuery = IsSmartQuery;
        var portalPath = ActivePortalPath;
        var portalExtFilter = Model.PortalExtensionFilter;
        var portalShowHidden = Model.PortalShowHidden;
        var smartKind = Model.SmartQueryKind;
        var smartFilter = Model.SmartQueryFilter;
        var smartDays = Model.SmartQueryDays;
        var smartRoots = ParseSmartQueryRoots(Model.SmartQueryRoots);
        var smartRecursive = Model.SmartQueryRecursive;
        var preferJumbo = ShellIconService.ShouldPreferJumbo(IconSize);
        var sortMode = Model.SortMode;

        var existingByKey = new Dictionary<string, FenceItemViewModel>(Items.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in Items)
            existingByKey.TryAdd(existing.NormalizedKey, existing);

        List<FenceItemModel>? modelItemsSnapshot = null;
        if (!isPortal && !isSmartQuery)
        {
            Model.Items.RemoveAll(i => string.IsNullOrWhiteSpace(i.Path));
            modelItemsSnapshot = [.. Model.Items];
        }

        if (Items.Count == 0)
            IsLoading = true;

        try
        {
            var result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();

                var dirExists = false;
                var desired = new List<FenceItemViewModel>();
                var metadataUpdates = new List<(FenceItemViewModel Vm, bool Exists, DateTime? LastWriteUtc)>();

                if (isPortal)
                {
                    var enumerated = EnumeratePortalEntries(portalPath, portalExtFilter, portalShowHidden, ct);
                    dirExists = enumerated.DirectoryExists;
                    desired.Capacity = enumerated.Entries.Count;

                    foreach (var entry in enumerated.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        var key = DesktopCanvasService.NormalizeKey(entry.Path);
                        if (existingByKey.TryGetValue(key, out var reusable))
                        {
                            metadataUpdates.Add((reusable, true, entry.LastWriteTimeUtc));
                            desired.Add(reusable);
                        }
                        else
                        {
                            desired.Add(new FenceItemViewModel(
                                new FenceItemModel { Path = entry.Path },
                                preferJumbo,
                                knownIsDirectory: entry.IsDirectory,
                                knownExists: true,
                                knownLastWriteTimeUtc: entry.LastWriteTimeUtc));
                        }
                    }
                }
                else if (isSmartQuery)
                {
                    var smartEntries = EnumerateSmartQueryEntries(smartKind, smartFilter, smartDays, ct, smartRoots, smartRecursive);
                    desired.Capacity = smartEntries.Count;
                    foreach (var entry in smartEntries)
                    {
                        ct.ThrowIfCancellationRequested();
                        var key = DesktopCanvasService.NormalizeKey(entry.Path);
                        if (existingByKey.TryGetValue(key, out var reusable))
                        {
                            metadataUpdates.Add((reusable, true, entry.LastWriteTimeUtc));
                            desired.Add(reusable);
                        }
                        else
                        {
                            desired.Add(new FenceItemViewModel(
                                new FenceItemModel { Path = entry.Path },
                                preferJumbo,
                                knownIsDirectory: entry.IsDirectory,
                                knownExists: true,
                                knownLastWriteTimeUtc: entry.LastWriteTimeUtc));
                        }
                    }
                }
                else if (modelItemsSnapshot is not null)
                {
                    desired.Capacity = modelItemsSnapshot.Count;
                    foreach (var item in modelItemsSnapshot)
                    {
                        ct.ThrowIfCancellationRequested();
                        var key = DesktopCanvasService.NormalizeKey(item.Path);
                        if (existingByKey.TryGetValue(key, out var reusable) && ReferenceEquals(reusable.Model, item))
                        {
                            var exists = reusable.IsShellVirtual || Directory.Exists(reusable.FullPath) || File.Exists(reusable.FullPath);
                            metadataUpdates.Add((reusable, exists, null));
                            desired.Add(reusable);
                        }
                        else
                        {
                            desired.Add(new FenceItemViewModel(item, preferJumbo));
                        }
                    }
                }

                if (sortMode != FenceSortMode.Manual)
                    desired = SortList(desired, sortMode);

                return (DirExists: dirExists, Desired: desired, MetadataUpdates: metadataUpdates);
            }, ct);

            if (ct.IsCancellationRequested || !IsCurrentReload(cts))
                return;

            _portalDirectoryExists = result.DirExists;

            foreach (var (vm, exists, lastWriteUtc) in result.MetadataUpdates)
            {
                vm.UpdateMetadata(exists, lastWriteUtc);
                vm.UpdateIconResolution(preferJumbo);
            }

            if (!isPortal && !isSmartQuery && sortMode != FenceSortMode.Manual)
                Model.Items = result.Desired.Select(vm => vm.Model).ToList();

            Items.ReplaceAll(result.Desired);
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmptyView));
            OnPropertyChanged(nameof(EmptyHint));
            OnPropertyChanged(nameof(EmptyStateGlyph));
            LogMessages.LogOperationTiming(_logger, $"ReloadItems({Title})", sw.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentReload(cts))
                IsLoading = false;
        }
        finally
        {
            lock (_reloadGate)
            {
                if (ReferenceEquals(_reloadCts, cts))
                    _reloadCts = null;
            }
            cts.Dispose();
        }
    }

    private CancellationTokenSource BeginReloadCts(CancellationToken externalCt)
    {
        lock (_reloadGate)
        {
            if (_reloadCts is { } prev)
            {
                try { prev.Cancel(); } catch { }
            }
            var next = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _reloadCts = next;
            return next;
        }
    }

    /// <summary>
    /// Marks this fence as undergoing interactive motion (drag, resize, spring roll-up).
    /// Background reloads and existence refreshes are coalesced and deferred until all holds release.
    /// </summary>
    public IDisposable BeginMotionHold()
    {
        _motionHoldCount++;
        var globalHold = MotionHoldCoordinator.BeginHold();
        return new FenceMotionHoldToken(this, globalHold);
    }

    private void EndMotionHold()
    {
        if (_motionHoldCount <= 0)
            return;

        _motionHoldCount--;
        if (_motionHoldCount > 0)
            return;

        if (_deferredReloadPending)
        {
            _deferredReloadPending = false;
            _deferredExistenceRefreshPending = false;
            ReloadItemsAsync().SafeFireAndForget(_logger, $"DeferredReload({Title})");
        }
        else if (_deferredExistenceRefreshPending)
        {
            _deferredExistenceRefreshPending = false;
            RefreshItemsExistenceAsync().SafeFireAndForget(_logger, $"DeferredExistence({Title})");
        }
    }

    /// <summary>
    /// Requests a background reload, deferring while interactive motion is underway
    /// (unless the fence has no visible content yet).
    /// </summary>
    public void RequestBackgroundReload()
    {
        if (IsMotionHeld && Items.Count > 0)
        {
            _deferredReloadPending = true;
            return;
        }

        ReloadItemsAsync().SafeFireAndForget(_logger, $"BackgroundReload({Title})");
    }

    /// <summary>
    /// Requests a background existence check, deferring while interactive motion is underway.
    /// </summary>
    public void RequestBackgroundExistenceRefresh()
    {
        if (IsMotionHeld)
        {
            _deferredExistenceRefreshPending = true;
            return;
        }

        RefreshItemsExistenceAsync().SafeFireAndForget(_logger, $"RefreshExistence({Title})");
    }

    private sealed class FenceMotionHoldToken(FenceViewModel owner, IDisposable globalHold) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    owner.EndMotionHold();
                }
                finally
                {
                    globalHold.Dispose();
                }
            }
        }
    }

    internal void CancelPendingReload()
    {
        lock (_reloadGate)
        {
            if (_reloadCts is { } prev)
            {
                _reloadCts = null;
                try { prev.Cancel(); } catch { }
            }
        }
    }

    private bool IsCurrentReload(CancellationTokenSource cts)
    {
        lock (_reloadGate)
        {
            return ReferenceEquals(_reloadCts, cts);
        }
    }

    public void RefreshIconResolution()
    {
        var preferJumbo = ShellIconService.ShouldPreferJumbo(IconSize);
        foreach (var item in Items)
            item.UpdateIconResolution(preferJumbo);
    }

    public void InvalidateItemIcons(bool onlyRecycleBin = false)
    {
        foreach (var item in Items)
        {
            if (!onlyRecycleBin || SystemShellIcons.IsRecycleBin(item.FullPath))
                item.InvalidateIcon();
        }
    }

    public void InvalidateItemIcons(IReadOnlySet<string> normalizedKeys)
    {
        if (normalizedKeys.Count == 0)
            return;

        foreach (var item in Items)
        {
            if (normalizedKeys.Contains(item.NormalizedKey))
                item.InvalidateIcon();
        }
    }

    public async Task RefreshItemsExistenceAsync(CancellationToken ct = default)
    {
        var snapshot = Items.Where(i => !i.IsShellVirtual).ToList();
        if (snapshot.Count == 0)
            return;

        var checks = await Task.Run(() =>
        {
            var list = new List<(FenceItemViewModel Item, bool Exists)>(snapshot.Count);
            foreach (var item in snapshot)
            {
                if (ct.IsCancellationRequested)
                    break;
                var exists = Directory.Exists(item.FullPath) || File.Exists(item.FullPath);
                list.Add((item, exists));
            }
            return list;
        }, ct);

        if (ct.IsCancellationRequested)
            return;

        foreach (var (item, exists) in checks)
            item.UpdateMetadata(exists, null);
    }

    private static IEnumerable<string>? ParseSmartQueryRoots(string? rawRoots)
    {
        if (string.IsNullOrWhiteSpace(rawRoots))
            return null;

        var list = rawRoots.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        return list.Count > 0 ? list : null;
    }

    private static (bool DirectoryExists, List<PortalEntrySnapshot> Entries) EnumeratePortalEntries(
        string portalPath,
        string? extensionFilter = null,
        bool showHidden = false,
        CancellationToken ct = default)
    {
        var dirs = new List<PortalEntrySnapshot>();
        var files = new List<PortalEntrySnapshot>();
        if (string.IsNullOrWhiteSpace(portalPath) || !Directory.Exists(portalPath))
            return (false, []);

        var hasExtFilter = !string.IsNullOrWhiteSpace(extensionFilter);

        try
        {
            var dirInfo = new DirectoryInfo(portalPath);
            foreach (var fsi in dirInfo.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();

                var fullName = fsi.FullName;
                if (AutoRuleEngine.ShouldIgnore(fullName))
                    continue;

                var attrs = fsi.Attributes;
                if (!showHidden && (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    continue;

                var isDir = (attrs & FileAttributes.Directory) != 0;
                if (!isDir && hasExtFilter && !ExtensionRuleMatcher.ExtensionMatches(Path.GetExtension(fullName), extensionFilter!))
                    continue;

                DateTime lastWriteUtc;
                try
                {
                    lastWriteUtc = fsi.LastWriteTimeUtc;
                }
                catch
                {
                    lastWriteUtc = DateTime.MinValue;
                }

                var snap = new PortalEntrySnapshot(fullName, isDir, lastWriteUtc);
                if (isDir)
                    dirs.Add(snap);
                else
                    files.Add(snap);
            }

            dirs.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path)));
            files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path)));

            var combined = new List<PortalEntrySnapshot>(dirs.Count + files.Count);
            combined.AddRange(dirs);
            combined.AddRange(files);
            return (true, combined);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (true, []);
        }
    }

    internal static List<PortalEntrySnapshot> EnumerateSmartQueryEntries(
        SmartQueryKind kind,
        string? filter,
        int days,
        CancellationToken ct = default,
        IEnumerable<string>? customScanRoots = null,
        bool recursive = false)
    {
        var results = new List<PortalEntrySnapshot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = customScanRoots?.ToList() ??
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        ];

        var cutoff = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 365));
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            MaxRecursionDepth = recursive ? 3 : 0,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            try
            {
                foreach (var fsi in new DirectoryInfo(root).EnumerateFileSystemInfos("*", enumOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    var fullName = fsi.FullName;
                    if (AutoRuleEngine.ShouldIgnore(fullName) || !seen.Add(fullName))
                        continue;

                    var attrs = fsi.Attributes;
                    var isDir = (attrs & FileAttributes.Directory) != 0;
                    DateTime mtime;
                    try { mtime = fsi.LastWriteTimeUtc; } catch { mtime = DateTime.MinValue; }

                    var matched = kind switch
                    {
                        SmartQueryKind.RecentModified => !isDir && mtime >= cutoff,
                        SmartQueryKind.BrokenShortcuts => !isDir
                            && fullName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                            && ShellLinkHelper.ResolveShortcutTarget(fullName) is { Exists: false },
                        SmartQueryKind.ByExtension => !isDir
                            && !string.IsNullOrWhiteSpace(filter)
                            && ExtensionRuleMatcher.ExtensionMatches(Path.GetExtension(fullName), filter),
                        _ => false
                    };

                    if (matched)
                        results.Add(new PortalEntrySnapshot(fullName, isDir, mtime));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Ignore inaccessible scan directories
            }
        }

        if (kind == SmartQueryKind.RecentModified)
            results.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        else
            results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path)));

        if (results.Count > 120)
            results.RemoveRange(120, results.Count - 120);

        return results;
    }

    private static List<FenceItemViewModel> SortList(List<FenceItemViewModel> source, FenceSortMode sortMode)
    {
        if (source.Count <= 1 || sortMode == FenceSortMode.Manual)
            return source;

        return sortMode switch
        {
            FenceSortMode.NameAsc => source
                .OrderByDescending(i => i.IsDirectory)
                .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FenceSortMode.NameDesc => source
                .OrderByDescending(i => i.IsDirectory)
                .ThenByDescending(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FenceSortMode.TypeAsc => source
                .OrderByDescending(i => i.IsDirectory)
                .ThenBy(i => i.Extension, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FenceSortMode.TypeDesc => source
                .OrderByDescending(i => i.IsDirectory)
                .ThenByDescending(i => i.Extension, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FenceSortMode.ModifiedDesc => source
                .Select(i => (Item: i, Modified: i.LastWriteTimeUtc))
                .OrderByDescending(x => x.Modified)
                .ThenBy(x => x.Item.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Item)
                .ToList(),
            FenceSortMode.ModifiedAsc => source
                .Select(i => (Item: i, Modified: i.LastWriteTimeUtc))
                .OrderBy(x => x.Modified)
                .ThenBy(x => x.Item.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Item)
                .ToList(),
            FenceSortMode.SizeDesc => source
                .Select(i => (Item: i, Size: i.FileSizeBytes))
                .OrderByDescending(x => x.Item.IsDirectory)
                .ThenByDescending(x => x.Size)
                .ThenBy(x => x.Item.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Item)
                .ToList(),
            FenceSortMode.SizeAsc => source
                .Select(i => (Item: i, Size: i.FileSizeBytes))
                .OrderByDescending(x => x.Item.IsDirectory)
                .ThenBy(x => x.Size)
                .ThenBy(x => x.Item.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Item)
                .ToList(),
            FenceSortMode.CreatedDesc => source
                .Select(i => (Item: i, Created: i.CreationTimeUtc))
                .OrderByDescending(x => x.Created)
                .ThenBy(x => x.Item.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Item)
                .ToList(),
            _ => source
        };
    }

    public void ApplySort()
    {
        if (Items.Count <= 1 || Model.SortMode == FenceSortMode.Manual)
            return;

        var sorted = SortList(Items.ToList(), Model.SortMode);

        var orderChanged = false;
        for (var i = 0; i < sorted.Count; i++)
        {
            if (!ReferenceEquals(Items[i], sorted[i]))
            {
                orderChanged = true;
                break;
            }
        }

        if (orderChanged)
            Items.ReplaceAll(sorted);

        if (!IsPortal && !IsSmartQuery)
            Model.Items = sorted.Select(vm => vm.Model).ToList();
    }

    public bool ReorderItem(FenceItemViewModel source, FenceItemViewModel target)
    {
        if (IsPortal || IsSmartQuery || ReferenceEquals(source, target))
            return false;

        CancelPendingReload();

        var oldIndex = Items.IndexOf(source);
        var newIndex = Items.IndexOf(target);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex)
            return false;

        Model.SortMode = FenceSortMode.Manual;
        OnPropertyChanged(nameof(SortMode));

        Items.Move(oldIndex, newIndex);

        var modelOldIndex = Model.Items.IndexOf(source.Model);
        var modelNewIndex = Model.Items.IndexOf(target.Model);
        if (modelOldIndex >= 0 && modelNewIndex >= 0 && modelOldIndex != modelNewIndex)
        {
            Model.Items.RemoveAt(modelOldIndex);
            Model.Items.Insert(modelNewIndex, source.Model);
        }

        NotifyConfigChanged();
        return true;
    }

    public void RenameItemDisplayName(FenceItemViewModel item, string? customName)
    {
        if (IsPortal || IsSmartQuery)
            return;

        item.SetCustomName(customName);
        if (Model.SortMode != FenceSortMode.Manual)
            ApplySort();
        if (HasFilter)
            ItemsView.Refresh();
        NotifyConfigChanged();
    }

    private List<FenceItemViewModel> GetVisibleItems()
        => HasFilter ? ItemsView.Cast<FenceItemViewModel>().ToList() : Items.ToList();

    public void SelectSingle(FenceItemViewModel item)
    {
        var visible = GetVisibleItems();
        foreach (var i in Items)
            i.IsSelected = ReferenceEquals(i, item);
        _selectionAnchorIndex = visible.IndexOf(item);
    }

    public void ToggleSelection(FenceItemViewModel item)
    {
        var visible = GetVisibleItems();
        item.IsSelected = !item.IsSelected;
        _selectionAnchorIndex = visible.IndexOf(item);
    }

    public void SelectRangeTo(FenceItemViewModel target)
    {
        var visible = GetVisibleItems();
        var targetIndex = visible.IndexOf(target);
        if (targetIndex < 0)
            return;

        if (_selectionAnchorIndex < 0 || _selectionAnchorIndex >= visible.Count)
        {
            SelectSingle(target);
            return;
        }

        var start = Math.Min(_selectionAnchorIndex, targetIndex);
        var end = Math.Max(_selectionAnchorIndex, targetIndex);
        var selectedVisible = new HashSet<FenceItemViewModel>();
        for (var i = start; i <= end; i++)
            selectedVisible.Add(visible[i]);

        foreach (var item in Items)
            item.IsSelected = selectedVisible.Contains(item);
    }

    public void SelectAll()
    {
        if (HasFilter)
        {
            var visible = ItemsView.Cast<FenceItemViewModel>().ToHashSet();
            foreach (var i in Items)
                i.IsSelected = visible.Contains(i);
        }
        else
        {
            foreach (var i in Items)
                i.IsSelected = true;
        }
    }

    public void ClearSelection()
    {
        foreach (var i in Items)
            i.IsSelected = false;
        _selectionAnchorIndex = -1;
    }

    public List<FenceItemViewModel> GetSelectedItems()
        => HasFilter
            ? ItemsView.Cast<FenceItemViewModel>().Where(i => i.IsSelected).ToList()
            : Items.Where(i => i.IsSelected).ToList();

    public async Task<int> AddPathsAsync(IEnumerable<string> paths)
        => (await AddPathsWithSucceededSourcesAsync(paths)).Count;

    public async Task<List<string>> AddPathsWithSucceededSourcesAsync(IEnumerable<string> paths)
    {
        if (IsSmartQuery)
            return [];

        if (!IsPortal)
        {
            CancelPendingReload();
            return AddPathsAndReturnSucceeded(paths);
        }

        var targetDir = ActivePortalPath;
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            return [];

        var copied = await FileOperationHelper.CopyEntriesWithMappingAsync(
            paths,
            targetDir,
            p => SystemShellIcons.IsShellVirtualPath(p) || AutoRuleEngine.ShouldIgnore(p),
            _logger);

        if (copied.Count > 0)
            await ReloadItemsAsync();

        return copied.Select(c => c.Source).ToList();
    }

    private List<string> AddPathsAndReturnSucceeded(IEnumerable<string> paths)
    {
        var succeeded = new List<string>();
        var existing = new HashSet<string>(
            Model.Items.Select(i => DesktopCanvasService.NormalizeKey(i.Path)),
            StringComparer.OrdinalIgnoreCase);

        var preferJumbo = ShellIconService.ShouldPreferJumbo(IconSize);
        var newVms = new List<FenceItemViewModel>();

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            var isVirtual = SystemShellIcons.IsShellVirtualPath(rawPath);
            if (!isVirtual && AutoRuleEngine.ShouldIgnore(rawPath))
                continue;

            var key = DesktopCanvasService.NormalizeKey(rawPath);
            if (!existing.Add(key))
                continue;

            var model = new FenceItemModel { Path = rawPath };
            Model.Items.Add(model);
            newVms.Add(new FenceItemViewModel(model, preferJumbo));
            succeeded.Add(rawPath);
        }

        if (succeeded.Count > 0)
        {
            if (Model.SortMode != FenceSortMode.Manual)
            {
                var combined = new List<FenceItemViewModel>(Items.Count + newVms.Count);
                combined.AddRange(Items);
                combined.AddRange(newVms);
                var sorted = SortList(combined, Model.SortMode);
                Model.Items = sorted.Select(vm => vm.Model).ToList();
                Items.ReplaceAll(sorted);
            }
            else
            {
                Items.AddRange(newVms);
            }

            NotifyConfigChanged();
            _messenger.Send(new FenceMembershipChangedMessage());
        }

        return succeeded;
    }

    public int AddPaths(IEnumerable<string> paths)
    {
        if (IsSmartQuery)
            return 0;

        if (!IsPortal)
        {
            CancelPendingReload();
            return AddPathsAndReturnSucceeded(paths).Count;
        }

        var added = 0;
        var targetPortal = ActivePortalPath;
        if (string.IsNullOrWhiteSpace(targetPortal) || !Directory.Exists(targetPortal))
            return 0;

        var normalizedPortal = FileOperationHelper.TrimTrailingSeparators(targetPortal);

        foreach (var src in paths)
        {
            if (string.IsNullOrWhiteSpace(src) || SystemShellIcons.IsShellVirtualPath(src) || AutoRuleEngine.ShouldIgnore(src))
                continue;

            var trimmedSrc = FileOperationHelper.TrimTrailingSeparators(src);
            var parent = Path.GetDirectoryName(trimmedSrc);
            if (string.Equals(parent, normalizedPortal, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var name = Path.GetFileName(trimmedSrc);
                var isDir = Directory.Exists(src);
                if (isDir && FileOperationHelper.IsSameOrSubPath(src, targetPortal))
                    continue;

                var dest = FileOperationHelper.GetUniquePath(targetPortal, name, isDir);
                if (isDir)
                {
                    FileOperationHelper.CopyDirectoryRecursive(src, dest);
                    added++;
                }
                else if (File.Exists(src))
                {
                    File.Copy(src, dest, overwrite: false);
                    added++;
                }
            }
            catch (Exception ex)
            {
                LogMessages.LogFileOperationFailed(_logger, ex, "AddPaths", src);
            }
        }

        if (added > 0)
            ReloadItems();

        return added;
    }

    public void RemoveItem(FenceItemViewModel item, bool sendToRecycleBin = false)
        => RemoveItems([item], sendToRecycleBin);

    public void RemoveItems(IEnumerable<FenceItemViewModel> targets, bool sendToRecycleBin = false)
    {
        var list = targets.ToList();
        if (list.Count == 0)
            return;

        if (IsPortal || IsSmartQuery)
        {
            if (!sendToRecycleBin)
                return;

            foreach (var item in list)
                FileOperationHelper.DeleteToRecycleBin(item.FullPath, _logger);

            ReloadItems();
            return;
        }

        CancelPendingReload();

        if (sendToRecycleBin)
        {
            foreach (var item in list)
            {
                if (!item.IsShellVirtual)
                    FileOperationHelper.DeleteToRecycleBin(item.FullPath, _logger);
            }
        }

        RemoveVirtualItemsFromCollections(list);
    }

    public async Task RemoveItemsAsync(IEnumerable<FenceItemViewModel> targets, bool sendToRecycleBin = false)
    {
        var list = targets.ToList();
        if (list.Count == 0)
            return;

        if (!sendToRecycleBin)
        {
            RemoveItems(list, sendToRecycleBin: false);
            return;
        }

        var pathsToDelete = (IsPortal || IsSmartQuery
                ? list.Select(i => i.FullPath)
                : list.Where(i => !i.IsShellVirtual).Select(i => i.FullPath))
            .ToList();

        if (pathsToDelete.Count > 0)
            await FileOperationHelper.DeleteToRecycleBinAsync(pathsToDelete, _logger);

        if (IsPortal || IsSmartQuery)
        {
            await ReloadItemsAsync();
            return;
        }

        CancelPendingReload();
        RemoveVirtualItemsFromCollections(list);
    }

    private void RemoveVirtualItemsFromCollections(List<FenceItemViewModel> list)
    {
        var itemSet = new HashSet<FenceItemViewModel>(list);
        var modelSet = new HashSet<FenceItemModel>(list.Select(i => i.Model));

        Model.Items.RemoveAll(m => modelSet.Contains(m));
        Items.RemoveRange(itemSet);

        NotifyConfigChanged();
        _messenger.Send(new FenceMembershipChangedMessage());
    }

    public int PruneBrokenItems()
    {
        if (IsPortal || IsSmartQuery)
            return 0;

        CancelPendingReload();
        var broken = Items.Where(i => !i.CheckExistsOnDisk()).ToList();
        if (broken.Count == 0)
            return 0;

        RemoveVirtualItemsFromCollections(broken);
        return broken.Count;
    }

    [RelayCommand]
    public void ToggleRollUp() => IsRolledUp = !IsRolledUp;

    public void RefreshSystemTheme()
    {
        if (!Model.FollowSystemTheme)
            return;

        RebuildBrushes();
        NotifyBrushPropertiesChanged();
    }

    public void ApplyAppearance(
        string backgroundHex,
        string headerHex,
        string textHex,
        string borderHex,
        double opacity,
        bool enableBlur,
        FenceCornerStyle? cornerStyle = null,
        bool? centerIconsHorizontally = null,
        bool? followSystemTheme = null)
    {
        var blurChanged = Model.EnableBlur != enableBlur;
        var resolvedCorner = cornerStyle ?? Model.CornerStyle;
        var cornerChanged = Model.CornerStyle != resolvedCorner;
        var resolvedCenterIcons = centerIconsHorizontally ?? Model.CenterIconsHorizontally;
        var resolvedFollowSystem = followSystemTheme ?? Model.FollowSystemTheme;

        Model.FollowSystemTheme = resolvedFollowSystem;
        Model.BackgroundHex = backgroundHex;
        Model.HeaderHex = headerHex;
        Model.TextHex = textHex;
        Model.BorderHex = borderHex;
        Model.Opacity = Math.Clamp(opacity, 0.18, 1.0);
        Model.EnableBlur = enableBlur;
        Model.CornerStyle = resolvedCorner;
        Model.CenterIconsHorizontally = resolvedCenterIcons;
        RebuildBrushes();

        OnPropertyChanged(nameof(FollowSystemTheme));
        OnPropertyChanged(nameof(FenceOpacity));
        OnPropertyChanged(nameof(EnableBlur));
        OnPropertyChanged(nameof(CornerStyle));
        OnPropertyChanged(nameof(OuterCornerRadiusValue));
        OnPropertyChanged(nameof(OuterCornerRadius));
        OnPropertyChanged(nameof(CenterIconsHorizontally));
        NotifyBrushPropertiesChanged();

        if (blurChanged || cornerChanged)
            BackdropChanged?.Invoke(enableBlur, resolvedCorner);

        NotifyConfigChanged();
    }

    public void ApplySettings(
        string title,
        string backgroundHex,
        string headerHex,
        string textHex,
        string borderHex,
        double opacity,
        bool enableBlur,
        int iconSize,
        string? portalPath,
        FenceViewMode viewMode,
        FenceCornerStyle? cornerStyle = null,
        bool? centerIconsHorizontally = null,
        bool? followSystemTheme = null)
    {
        Model.Title = string.IsNullOrWhiteSpace(title) ? Strings.Fence_Untitled : title.Trim();
        var clampedIcon = Math.Clamp(iconSize, 24, 64);
        var iconResChanged = ShellIconService.ShouldPreferJumbo(Model.IconSize) != ShellIconService.ShouldPreferJumbo(clampedIcon);
        Model.IconSize = clampedIcon;
        Model.ViewMode = viewMode;

        var portalPathChanged = false;
        if (IsPortal && !string.IsNullOrWhiteSpace(portalPath))
        {
            var trimmedPortal = portalPath.Trim();
            portalPathChanged = !string.Equals(
                DesktopCanvasService.NormalizeKey(Model.PortalPath ?? string.Empty),
                DesktopCanvasService.NormalizeKey(trimmedPortal),
                StringComparison.OrdinalIgnoreCase);
            Model.PortalPath = trimmedPortal;
            if (portalPathChanged)
            {
                _activePortalPath = trimmedPortal;
                OnPropertyChanged(nameof(ActivePortalPath));
                OnPropertyChanged(nameof(CanNavigatePortalUp));
                OnPropertyChanged(nameof(PortalBreadcrumbText));
            }
        }

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(IconSize));
        OnPropertyChanged(nameof(ItemTileWidth));
        OnPropertyChanged(nameof(ItemCellWidth));
        OnPropertyChanged(nameof(ItemCellHeight));
        OnPropertyChanged(nameof(ListIconSize));
        OnPropertyChanged(nameof(PortalPath));
        OnPropertyChanged(nameof(ViewMode));
        OnPropertyChanged(nameof(IsListView));

        if (iconResChanged)
        {
            var preferJumbo = ShellIconService.ShouldPreferJumbo(clampedIcon);
            foreach (var item in Items)
                item.UpdateIconResolution(preferJumbo);
        }

        ApplyAppearance(backgroundHex, headerHex, textHex, borderHex, opacity, enableBlur, cornerStyle, centerIconsHorizontally, followSystemTheme);

        if (IsPortal && portalPathChanged)
            ReloadItemsAsync().SafeFireAndForget(_logger, "ReloadPortalAfterSettings");
    }

    public void NotifyBoundsCommitted() => NotifyConfigChanged();

    private void RebuildBrushes()
    {
        var (bgHex, _, textHex, borderHex) = GetEffectivePalette();
        RebuildTintBrushes();
        var textColor = BrushHelper.ParseColor(textHex, System.Windows.Media.Color.FromRgb(255, 255, 255));
        _textBrush = BrushHelper.CreateFrozenBrush(textColor);
        _borderBrush = BrushHelper.CreateSolidBrush(borderHex, System.Windows.Media.Color.FromArgb(31, 255, 255, 255));
        _useIconTextShadow = FenceOpacity < 0.68 && (0.299 * textColor.R + 0.587 * textColor.G + 0.114 * textColor.B) > 150;

        var bgColor = BrushHelper.ParseColor(bgHex, System.Windows.Media.Color.FromRgb(32, 32, 32));
        var isLightSurface = (0.299 * bgColor.R + 0.587 * bgColor.G + 0.114 * bgColor.B) > 140;

        _headerDividerBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(24, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(26, 255, 255, 255));
        _headerButtonHoverBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(20, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(32, 255, 255, 255));
        _headerButtonPressedBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(34, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(50, 255, 255, 255));
        _subBarBackgroundBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(13, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(34, 0, 0, 0));
        _tileHoverFillBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(18, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(28, 255, 255, 255));
        _tileHoverBorderBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(30, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(42, 255, 255, 255));
        _inlineInputBackgroundBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(204, 255, 255, 255)
            : System.Windows.Media.Color.FromArgb(56, 0, 0, 0));
        _inlineInputBorderBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(40, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(52, 255, 255, 255));
        _topHighlightBrush = BrushHelper.CreateFrozenBrush(isLightSurface
            ? System.Windows.Media.Color.FromArgb(136, 255, 255, 255)
            : System.Windows.Media.Color.FromArgb(26, 255, 255, 255));
    }

    private void NotifyBrushPropertiesChanged()
    {
        OnPropertyChanged(nameof(BackgroundBrush));
        OnPropertyChanged(nameof(HeaderBrush));
        OnPropertyChanged(nameof(TextBrush));
        OnPropertyChanged(nameof(FenceBorderBrush));
        OnPropertyChanged(nameof(HeaderDividerBrush));
        OnPropertyChanged(nameof(HeaderButtonHoverBrush));
        OnPropertyChanged(nameof(HeaderButtonPressedBrush));
        OnPropertyChanged(nameof(SubBarBackgroundBrush));
        OnPropertyChanged(nameof(TileHoverFillBrush));
        OnPropertyChanged(nameof(TileHoverBorderBrush));
        OnPropertyChanged(nameof(InlineInputBackgroundBrush));
        OnPropertyChanged(nameof(InlineInputBorderBrush));
        OnPropertyChanged(nameof(TopHighlightBrush));
        OnPropertyChanged(nameof(UseIconTextShadow));
    }

    private void RebuildTintBrushes()
    {
        var (bgHex, headerHex, textHex, _) = GetEffectivePalette();
        _backgroundBrush = BrushHelper.CreateTintedBrush(bgHex, FenceOpacity);
        _headerBrush = BrushHelper.CreateTintedBrush(headerHex, Math.Min(1.0, FenceOpacity + 0.10));
        var textColor = BrushHelper.ParseColor(textHex, System.Windows.Media.Color.FromRgb(255, 255, 255));
        _useIconTextShadow = FenceOpacity < 0.68 && (0.299 * textColor.R + 0.587 * textColor.G + 0.114 * textColor.B) > 150;
    }

    private (string BgHex, string HeaderHex, string TextHex, string BorderHex) GetEffectivePalette()
        => Model.FollowSystemTheme
            ? ThemeService.GetDefaultFenceAppearance()
            : (Model.BackgroundHex, Model.HeaderHex, Model.TextHex, Model.BorderHex);

    private void NotifyConfigChanged()
    {
        SyncCurrentToActiveTab();
        _messenger.Send(new ConfigSaveRequestedMessage());
    }
}
