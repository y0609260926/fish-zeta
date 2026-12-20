using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace FishZeta.Views;

public sealed partial class DesktopCanvasItemViewModel : ObservableObject
{
    [ObservableProperty]
    private double _x;

    [ObservableProperty]
    private double _y;

    [ObservableProperty]
    private int _iconSize;

    [ObservableProperty]
    private bool _isCut;

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private string _renameText = string.Empty;

    public FenceItemViewModel Item { get; }

    public DesktopCanvasItemViewModel(FenceItemViewModel item, double x, double y, int iconSize)
    {
        Item = item;
        _x = x;
        _y = y;
        _iconSize = iconSize;
    }
}

public partial class DesktopCanvasWindow : Window
{
    public const string DragSourceCanvasFormat = "FishZeta.DesktopCanvasSource";
    public const string DragSourceItemPathsFormat = "FishZeta.ItemPaths";

    private readonly Func<AppConfig>? _getConfig;
    private readonly Func<IReadOnlyList<(string Id, string Title)>>? _getVirtualFences;
    private readonly IMessenger _messenger;
    private readonly ILogger<DesktopCanvasWindow> _logger;
    private readonly BatchObservableCollection<DesktopCanvasItemViewModel> _items = [];
    private CancellationTokenSource? _refreshCts;

    private bool _isMarqueeSelecting;
    private System.Windows.Point _marqueeStart;
    private HashSet<DesktopCanvasItemViewModel>? _marqueePreSelected;

    private System.Windows.Point _iconDragStart;
    private DesktopCanvasItemViewModel? _iconDragCandidate;
    private bool _pendingSingleSelectOnMouseUp;

    public DesktopCanvasWindow(
        Func<AppConfig>? getConfig = null,
        Func<IReadOnlyList<(string Id, string Title)>>? getVirtualFences = null,
        IMessenger? messenger = null,
        ILogger<DesktopCanvasWindow>? logger = null)
    {
        InitializeComponent();

        _getConfig = getConfig;
        _getVirtualFences = getVirtualFences;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? NullLogger<DesktopCanvasWindow>.Instance;

        IconsControl.ItemsSource = _items;
        SyncBoundsToVirtualScreen();
    }

    private volatile bool _isClosed;

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        var cts = Interlocked.Exchange(ref _refreshCts, null);
        try { cts?.Cancel(); } catch { }
        base.OnClosed(e);
    }

    private AppConfig QueryConfig()
        => _getConfig?.Invoke() ?? _messenger.Send(new GetConfigRequestMessage()).Response;

    private IReadOnlyList<(string Id, string Title)> QueryVirtualFences()
        => _getVirtualFences?.Invoke() ?? _messenger.Send(new GetVirtualFencesRequestMessage()).Response;

    public void SyncBoundsToVirtualScreen()
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    public void RefreshIcons()
        => RefreshIconsAsync().SafeFireAndForget(_logger, "DesktopCanvas.RefreshIcons");

    public async Task RefreshIconsAsync()
    {
        if (_isClosed)
            return;

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _refreshCts, cts);
        try { prev?.Cancel(); } catch { }
        var ct = cts.Token;

        var config = QueryConfig();
        IconsControl.Visibility = config.ShowDesktopCanvasIcons ? Visibility.Visible : Visibility.Collapsed;
        if (!config.ShowDesktopCanvasIcons)
        {
            if (_items.Count > 0)
                _items.ReplaceAll([]);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _refreshCts, null, cts), cts))
                cts.Dispose();
            return;
        }

        var includePublic = config.IncludePublicDesktop;
        var showSystem = config.ShowSystemDesktopIcons;
        var hiddenSnapshot = new Dictionary<string, int>(config.NativeHiddenAttributes, StringComparer.OrdinalIgnoreCase);
        var fencedSnapshot = DesktopCanvasService.CollectFencedPaths(config);
        var iconSize = Math.Clamp(config.DesktopIconSize, 28, 64);
        var preferJumbo = ShellIconService.ShouldPreferJumbo(iconSize);

        var existingByKey = new Dictionary<string, DesktopCanvasItemViewModel>(_items.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in _items)
            existingByKey.TryAdd(existing.Item.NormalizedKey, existing);

        try
        {
            var scanResult = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var paths = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (showSystem)
                {
                    foreach (var sys in SystemShellIcons.GetVisibleSystemIcons())
                    {
                        if (seen.Add(sys.ShellUri))
                            paths.Add(sys.ShellUri);
                    }
                }

                foreach (var entry in AutoRuleEngine.ScanDesktopEntries(includePublic, hiddenSnapshot))
                {
                    var key = DesktopCanvasService.NormalizeKey(entry.Path);
                    if (seen.Add(key))
                        paths.Add(entry.Path);
                }

                var uncategorized = new List<string>();
                var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in paths)
                {
                    var key = DesktopCanvasService.NormalizeKey(path);
                    if (!fencedSnapshot.Contains(key) && dedup.Add(key))
                        uncategorized.Add(path);
                }

                var metadata = new List<(string Path, string Key, bool IsDir, bool Exists, DateTime? LastWriteUtc)>(uncategorized.Count);
                foreach (var path in uncategorized)
                {
                    ct.ThrowIfCancellationRequested();
                    var key = DesktopCanvasService.NormalizeKey(path);
                    if (SystemShellIcons.IsShellVirtualPath(path))
                    {
                        metadata.Add((path, key, false, true, null));
                    }
                    else
                    {
                        var isDir = Directory.Exists(path);
                        var exists = isDir || File.Exists(path);
                        DateTime? mtime = null;
                        try
                        {
                            if (isDir) mtime = Directory.GetLastWriteTimeUtc(path);
                            else if (exists) mtime = File.GetLastWriteTimeUtc(path);
                        }
                        catch { }
                        metadata.Add((path, key, isDir, exists, mtime));
                    }
                }

                return (Uncategorized: uncategorized, Metadata: metadata);
            }, ct);

            if (ct.IsCancellationRequested || _isClosed)
                return;

            var primaryWa = SystemParameters.WorkArea;
            var localWa = new RectBox(
                primaryWa.Left - Left,
                primaryWa.Top - Top,
                primaryWa.Width,
                primaryWa.Height);

            DesktopCanvasService.EnsureGridPositions(scanResult.Uncategorized, config.DesktopIconPositions, localWa);

            var desired = new List<DesktopCanvasItemViewModel>(scanResult.Metadata.Count);
            foreach (var entry in scanResult.Metadata)
            {
                var pos = config.DesktopIconPositions[entry.Key];
                if (existingByKey.TryGetValue(entry.Key, out var reusable))
                {
                    reusable.X = pos.X;
                    reusable.Y = pos.Y;
                    reusable.IconSize = iconSize;
                    reusable.Item.UpdateMetadata(entry.Exists, entry.LastWriteUtc);
                    reusable.Item.UpdateIconResolution(preferJumbo);
                    desired.Add(reusable);
                }
                else
                {
                    var itemVm = new FenceItemViewModel(
                        new FenceItemModel { Path = entry.Path },
                        preferJumbo,
                        knownIsDirectory: entry.IsDir,
                        knownExists: entry.Exists,
                        knownLastWriteTimeUtc: entry.LastWriteUtc);
                    desired.Add(new DesktopCanvasItemViewModel(itemVm, pos.X, pos.Y, iconSize));
                }
            }

            _items.ReplaceAll(desired);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh or window close
        }
        finally
        {
            Interlocked.CompareExchange(ref _refreshCts, null, cts);
            cts.Dispose();
        }
    }

    public void InvalidateItemIcons(bool onlyRecycleBin = false)
    {
        foreach (var vm in _items)
        {
            if (!onlyRecycleBin || SystemShellIcons.IsRecycleBin(vm.Item.FullPath))
                vm.Item.InvalidateIcon();
        }
    }

    public void InvalidateItemIcons(IReadOnlySet<string> normalizedKeys)
    {
        if (normalizedKeys.Count == 0)
            return;

        foreach (var vm in _items)
        {
            if (normalizedKeys.Contains(vm.Item.NormalizedKey))
                vm.Item.InvalidateIcon();
        }
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        DesktopHostHelper.AttachDesktopCanvas(this);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
    }

    private void ClearSelection()
    {
        foreach (var vm in _items)
            vm.Item.IsSelected = false;
    }

    private List<DesktopCanvasItemViewModel> GetSelected() => _items.Where(i => i.Item.IsSelected).ToList();

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();

        if (e.ClickCount == 2)
        {
            if (QueryConfig().DoubleClickDesktopToHide)
                _messenger.Send(new ToggleFencesVisibilityMessage());
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            ClearSelection();
            _marqueePreSelected = null;
        }
        else
        {
            _marqueePreSelected = _items.Where(i => i.Item.IsSelected).ToHashSet();
        }

        _isMarqueeSelecting = true;
        _marqueeStart = e.GetPosition(RootGrid);
        Canvas.SetLeft(MarqueeRect, _marqueeStart.X);
        Canvas.SetTop(MarqueeRect, _marqueeStart.Y);
        MarqueeRect.Width = 0;
        MarqueeRect.Height = 0;
        MarqueeRect.Visibility = Visibility.Visible;
        RootGrid.CaptureMouse();
    }

    private void RootGrid_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isMarqueeSelecting)
            return;

        var current = e.GetPosition(RootGrid);
        var x = Math.Min(_marqueeStart.X, current.X);
        var y = Math.Min(_marqueeStart.Y, current.Y);
        var w = Math.Abs(current.X - _marqueeStart.X);
        var h = Math.Abs(current.Y - _marqueeStart.Y);

        Canvas.SetLeft(MarqueeRect, x);
        Canvas.SetTop(MarqueeRect, y);
        MarqueeRect.Width = w;
        MarqueeRect.Height = h;

        var right = x + w;
        var bottom = y + h;
        var desktopIconSize = QueryConfig().DesktopIconSize;
        const double tileW = 82.0;
        var tileH = desktopIconSize + 38.0;
        foreach (var icon in _items)
        {
            var isHit = (icon.X <= right && icon.X + tileW >= x && icon.Y <= bottom && icon.Y + tileH >= y)
                        || (_marqueePreSelected?.Contains(icon) == true);
            if (icon.Item.IsSelected != isHit)
                icon.Item.IsSelected = isHit;
        }
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndMarquee();
    private void RootGrid_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e) => EndMarquee();

    private void EndMarquee()
    {
        if (!_isMarqueeSelecting)
            return;

        _isMarqueeSelecting = false;
        _marqueePreSelected = null;
        MarqueeRect.Visibility = Visibility.Collapsed;
        if (RootGrid.IsMouseCaptured)
            RootGrid.ReleaseMouseCapture();
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var clickPos = e.GetPosition(RootGrid);
        var mode = QueryConfig().DesktopRightClickMode;

        if (mode == DesktopRightClickMode.DirectNativeMenu)
        {
            if (ShellContextMenuHelper.ShowForDesktopBackground(this, _logger))
            {
                e.Handled = true;
                return;
            }
        }

        ShowFishZetaDesktopBackgroundMenu(clickPos.X + Left, clickPos.Y + Top, clickPos);
        e.Handled = true;
    }

    private void ShowFishZetaDesktopBackgroundMenu(double screenDipX, double screenDipY, System.Windows.Point? clickLocalPos = null)
    {
        var menu = new ContextMenu();

        var newVirtual = new MenuItem { Header = Strings.Canvas_MenuCreateVirtualFenceHere };
        newVirtual.Click += (_, _) => _messenger.Send(new CreateVirtualFenceMessage(screenDipX, screenDipY));
        menu.Items.Add(newVirtual);

        var newPortal = new MenuItem { Header = Strings.Canvas_MenuCreateFolderPortal };
        newPortal.Click += (_, _) => _messenger.Send(new CreateFolderPortalMessage());
        menu.Items.Add(newPortal);

        if (ContainsClipboardFileDropList())
        {
            menu.Items.Add(new Separator());
            var pasteItem = new MenuItem { Header = Strings.Fence_ContextPaste };
            pasteItem.Click += (_, _) => PasteClipboardToDesktopAsync(clickLocalPos).SafeFireAndForget(_logger, "CanvasPasteMenu");
            menu.Items.Add(pasteItem);
        }

        menu.Items.Add(new Separator());

        var organize = new MenuItem { Header = Strings.Canvas_MenuOrganizeNow };
        organize.Click += (_, _) => _messenger.Send(new OrganizeDesktopRequestedMessage());
        menu.Items.Add(organize);

        var refresh = new MenuItem { Header = Strings.Canvas_MenuRefreshIcons };
        refresh.Click += (_, _) => RefreshIcons();
        menu.Items.Add(refresh);

        var toggleFences = new MenuItem { Header = Strings.Canvas_MenuToggleFences };
        toggleFences.Click += (_, _) => _messenger.Send(new ToggleFencesVisibilityMessage());
        menu.Items.Add(toggleFences);

        menu.Items.Add(new Separator());

        var backups = new MenuItem { Header = Strings.Canvas_MenuBackups };
        backups.Click += (_, _) => _messenger.Send(new OpenBackupManagerMessage());
        menu.Items.Add(backups);

        var settings = new MenuItem { Header = Strings.Canvas_MenuRulesAndSettings };
        settings.Click += (_, _) => _messenger.Send(new OpenRulesWindowMessage());
        menu.Items.Add(settings);

        var about = new MenuItem { Header = Strings.Canvas_MenuAbout };
        about.Click += (_, _) => _messenger.Send(new OpenAboutWindowMessage());
        menu.Items.Add(about);

        menu.Items.Add(new Separator());

        var nativeMenu = new MenuItem { Header = Strings.Canvas_MenuNativeDesktop };
        nativeMenu.Click += (_, _) => ShellContextMenuHelper.ShowForDesktopBackground(this, _logger);
        menu.Items.Add(nativeMenu);

        menu.IsOpen = true;
    }

    private void DesktopIcon_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsFromTextBox(e.OriginalSource))
            return;

        if (sender is not FrameworkElement { DataContext: DesktopCanvasItemViewModel vm })
            return;

        Focus();

        if (e.ClickCount == 2)
        {
            vm.Item.Open();
            _iconDragCandidate = null;
            _pendingSingleSelectOnMouseUp = false;
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            vm.Item.IsSelected = !vm.Item.IsSelected;
            _pendingSingleSelectOnMouseUp = false;
        }
        else
        {
            if (vm.Item.IsSelected && GetSelected().Count > 1)
            {
                _pendingSingleSelectOnMouseUp = true;
            }
            else
            {
                ClearSelection();
                vm.Item.IsSelected = true;
                _pendingSingleSelectOnMouseUp = false;
            }
        }

        _iconDragStart = e.GetPosition(RootGrid);
        _iconDragCandidate = vm;
        e.Handled = true;
    }

    private void DesktopIcon_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingSingleSelectOnMouseUp && sender is FrameworkElement { DataContext: DesktopCanvasItemViewModel vm })
        {
            ClearSelection();
            vm.Item.IsSelected = true;
        }
        _pendingSingleSelectOnMouseUp = false;
        _iconDragCandidate = null;
    }

    private void DesktopIcon_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_iconDragCandidate is null || e.LeftButton != MouseButtonState.Pressed)
            return;

        var current = e.GetPosition(RootGrid);
        if (Math.Abs(current.X - _iconDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _iconDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var primary = _iconDragCandidate;
        _iconDragCandidate = null;
        _pendingSingleSelectOnMouseUp = false;

        var selected = GetSelected();
        if (!selected.Contains(primary))
            selected = [primary];

        var allPaths = selected.Select(i => i.Item.FullPath).ToArray();
        var filePaths = allPaths.Where(p => !SystemShellIcons.IsShellVirtualPath(p)).ToArray();

        var data = new System.Windows.DataObject();
        data.SetData(DragSourceCanvasFormat, true);
        data.SetData(DragSourceItemPathsFormat, allPaths);
        if (filePaths.Length > 0)
            data.SetData(System.Windows.DataFormats.FileDrop, filePaths);

        DragDrop.DoDragDrop(this, data, System.Windows.DragDropEffects.Move | System.Windows.DragDropEffects.Copy);
    }

    private void DesktopIcon_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DesktopCanvasItemViewModel vm })
            return;

        if (!vm.Item.IsSelected)
        {
            ClearSelection();
            vm.Item.IsSelected = true;
        }

        var selected = GetSelected();
        if (selected.Count == 0)
            selected = [vm];

        var paths = selected.Select(i => i.Item.FullPath).ToList();

        if (QueryConfig().DesktopRightClickMode == DesktopRightClickMode.DirectNativeMenu)
        {
            if (ShellContextMenuHelper.ShowForItems(this, paths))
            {
                _ = Dispatcher.BeginInvoke(RefreshIcons);
                e.Handled = true;
                return;
            }
        }

        ShowFishZetaIconMenu(selected, sender as UIElement);
        e.Handled = true;
    }

    private void ShowFishZetaIconMenu(List<DesktopCanvasItemViewModel> selected, UIElement? placementTarget)
    {
        var menu = new ContextMenu();
        var paths = selected.Select(i => i.Item.FullPath).ToList();
        var single = selected.Count == 1 ? selected[0] : null;

        var openItem = new MenuItem { Header = selected.Count > 1 ? string.Format(Strings.ItemMenu_OpenMultiFormat, selected.Count) : Strings.ItemMenu_OpenSingle };
        openItem.Click += (_, _) =>
        {
            foreach (var s in selected)
                s.Item.Open();
        };
        menu.Items.Add(openItem);

        var fences = QueryVirtualFences();
        if (fences.Count > 0)
        {
            var moveMenu = new MenuItem { Header = Strings.Canvas_MenuMoveToFence };
            foreach (var (id, title) in fences)
            {
                var targetId = id;
                var fenceItem = new MenuItem { Header = title };
                fenceItem.Click += (_, _) => _messenger.Send(new MoveItemsToFenceMessage(targetId, paths));
                moveMenu.Items.Add(fenceItem);
            }
            menu.Items.Add(moveMenu);
        }

        if (single is not null && SystemShellIcons.IsRecycleBin(single.Item.FullPath))
        {
            var emptyBin = new MenuItem { Header = Strings.ItemMenu_EmptyRecycleBin };
            emptyBin.Click += (_, _) =>
            {
                SystemShellIcons.EmptyRecycleBin(new WindowInteropHelper(this).Handle);
                RefreshIcons();
            };
            menu.Items.Add(emptyBin);
        }

        if (single is not null && !single.Item.IsShellVirtual)
        {
            var previewItem = new MenuItem { Header = Strings.Fence_ContextQuickPreview };
            previewItem.Click += (_, _) => _messenger.Send(new QuickPreviewRequestedMessage(single.Item.FullPath));
            menu.Items.Add(previewItem);

            var openLoc = new MenuItem { Header = Strings.ItemMenu_OpenLocation };
            openLoc.Click += (_, _) => single.Item.OpenLocation();
            menu.Items.Add(openLoc);

            var copyPath = new MenuItem { Header = Strings.ItemMenu_CopyPath };
            copyPath.Click += (_, _) => single.Item.CopyPath();
            menu.Items.Add(copyPath);

            var propsItem = new MenuItem { Header = Strings.ItemMenu_Properties };
            propsItem.Click += (_, _) => single.Item.ShowProperties(new WindowInteropHelper(this).Handle);
            menu.Items.Add(propsItem);
        }

        menu.Items.Add(new Separator());

        var nativeMenu = new MenuItem { Header = Strings.ItemMenu_NativeMenu };
        nativeMenu.Click += (_, _) =>
        {
            ShellContextMenuHelper.ShowForItems(this, paths);
            _ = Dispatcher.BeginInvoke(RefreshIcons);
        };
        menu.Items.Add(nativeMenu);

        var deletable = selected.Where(s => !s.Item.IsShellVirtual).ToList();
        if (deletable.Count > 0)
        {
            menu.Items.Add(new Separator());

            var cutItem = new MenuItem { Header = Strings.Fence_ContextCut };
            cutItem.Click += (_, _) => CopySelectionToClipboard(isCut: true);
            menu.Items.Add(cutItem);

            var copyItem = new MenuItem { Header = Strings.Fence_ContextCopy };
            copyItem.Click += (_, _) => CopySelectionToClipboard(isCut: false);
            menu.Items.Add(copyItem);

            if (single is not null && !single.Item.IsShellVirtual)
            {
                var renameItem = new MenuItem { Header = Strings.Fence_ContextRenameFile };
                renameItem.Click += (_, _) => BeginInlineRename(single);
                menu.Items.Add(renameItem);
            }

            menu.Items.Add(new Separator());
            var deleteItem = new MenuItem { Header = deletable.Count > 1 ? string.Format(Strings.Canvas_MenuDeleteMultiFormat, deletable.Count) : Strings.Canvas_MenuDeleteSingle };
            deleteItem.Click += (_, _) => DeleteItemsToRecycleBinAsync(deletable).SafeFireAndForget(_logger, "CanvasDeleteMenu");
            menu.Items.Add(deleteItem);
        }

        menu.PlacementTarget = placementTarget;
        menu.IsOpen = true;
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (IsFromTextBox(e.OriginalSource))
            return;

        if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            foreach (var vm in _items) vm.Item.IsSelected = true;
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            CopySelectionToClipboard(isCut: false);
            e.Handled = true;
        }
        else if (e.Key == Key.X && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            CopySelectionToClipboard(isCut: true);
            e.Handled = true;
        }
        else if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            PasteClipboardToDesktopAsync(dropPointDip: null).SafeFireAndForget(_logger, "CanvasPasteKey");
            e.Handled = true;
        }
        else if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
        {
            var selected = GetSelected();
            if (selected.Count == 1 && !selected[0].Item.IsShellVirtual)
            {
                BeginInlineRename(selected[0]);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape)
        {
            ClearSelection();
            ClearCutIndicators();
            e.Handled = true;
        }
        else if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            var selected = GetSelected();
            if (selected.Count == 1 && !selected[0].Item.IsShellVirtual)
            {
                _messenger.Send(new QuickPreviewRequestedMessage(selected[0].Item.FullPath));
                e.Handled = true;
            }
        }
        else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            NavigateDesktopSelectionByArrow(e.Key);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            RefreshIcons();
            e.Handled = true;
        }
        else if (e.Key == Key.System && e.SystemKey == Key.Enter)
        {
            var selected = GetSelected();
            if (selected.Count > 0)
            {
                selected[0].Item.ShowProperties(new WindowInteropHelper(this).Handle);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Enter)
        {
            foreach (var s in GetSelected()) s.Item.Open();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            var deletable = GetSelected().Where(s => !s.Item.IsShellVirtual).ToList();
            if (deletable.Count > 0)
            {
                DeleteItemsToRecycleBinAsync(deletable).SafeFireAndForget(_logger, "CanvasDeleteKey");
                e.Handled = true;
            }
        }
    }

    private static bool IsFromTextBox(object? originalSource)
    {
        var current = originalSource as DependencyObject;
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.TextBoxBase)
                return true;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void ClearCutIndicators()
    {
        foreach (var vm in _items)
            vm.IsCut = false;
    }

    private void BeginInlineRename(DesktopCanvasItemViewModel target)
    {
        if (target.Item.IsShellVirtual)
            return;

        foreach (var vm in _items)
        {
            if (!ReferenceEquals(vm, target) && vm.IsRenaming)
                vm.IsRenaming = false;
        }

        target.RenameText = Path.GetFileName(FileOperationHelper.TrimTrailingSeparators(target.Item.FullPath));
        target.IsRenaming = true;
    }

    private void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox textBox || textBox.Visibility != Visibility.Visible)
            return;

        if (textBox.DataContext is not DesktopCanvasItemViewModel vm)
            return;

        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (!vm.IsRenaming || textBox.Visibility != Visibility.Visible)
                return;

            textBox.Focus();
            var text = textBox.Text ?? string.Empty;
            if (!vm.Item.IsDirectory)
            {
                var dotIdx = text.LastIndexOf('.');
                if (dotIdx > 0)
                {
                    textBox.Select(0, dotIdx);
                    return;
                }
            }
            textBox.SelectAll();
        });
    }

    private void RenameBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox { DataContext: DesktopCanvasItemViewModel vm })
            return;

        if (e.Key == Key.Enter)
        {
            CommitInlineRename(vm);
            Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.IsRenaming = false;
            Focus();
            e.Handled = true;
        }
    }

    private void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox { DataContext: DesktopCanvasItemViewModel { IsRenaming: true } vm })
            CommitInlineRename(vm);
    }

    private void CommitInlineRename(DesktopCanvasItemViewModel vm)
    {
        if (!vm.IsRenaming)
            return;

        var requestedName = vm.RenameText;
        vm.IsRenaming = false;

        if (FileOperationHelper.TryRenameEntry(vm.Item.FullPath, requestedName, out var newPath, out var errorMessage, _logger))
        {
            var config = QueryConfig();
            if (DesktopCanvasService.MigrateIconPosition(config.DesktopIconPositions, vm.Item.FullPath, newPath))
                _messenger.Send(new ConfigSaveRequestedMessage());
            RefreshIconsAsync().SafeFireAndForget(_logger, "CanvasRenameRefresh");
        }
        else if (!string.IsNullOrEmpty(errorMessage))
        {
            FluentMessageBox.Show(
                string.Format(Strings.Canvas_RenameFailedFormat, errorMessage),
                Strings.App_Name,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static bool ContainsClipboardFileDropList()
    {
        try
        {
            return System.Windows.Clipboard.ContainsFileDropList();
        }
        catch
        {
            return false;
        }
    }

    private void CopySelectionToClipboard(bool isCut)
    {
        var selected = GetSelected().Where(i => !i.Item.IsShellVirtual).ToList();
        if (selected.Count == 0)
            return;

        try
        {
            var data = new System.Windows.DataObject();
            var dropList = new System.Collections.Specialized.StringCollection();
            foreach (var item in selected)
                dropList.Add(item.Item.FullPath);
            data.SetFileDropList(dropList);
            var effectBytes = BitConverter.GetBytes(isCut ? 2 : 5); // DROPEFFECT_MOVE : DROPEFFECT_COPY | DROPEFFECT_LINK
            data.SetData("Preferred DropEffect", new MemoryStream(effectBytes));
            System.Windows.Clipboard.SetDataObject(data, copy: true);

            var selectedSet = selected.ToHashSet();
            foreach (var vm in _items)
                vm.IsCut = isCut && selectedSet.Contains(vm);
        }
        catch
        {
            // Ignore clipboard contention
        }
    }

    private async Task PasteClipboardToDesktopAsync(System.Windows.Point? dropPointDip)
    {
        List<string> sources = [];
        var isCut = false;
        try
        {
            if (!System.Windows.Clipboard.ContainsFileDropList())
                return;

            var list = System.Windows.Clipboard.GetFileDropList();
            foreach (var p in list)
            {
                if (!string.IsNullOrWhiteSpace(p))
                    sources.Add(p);
            }

            if (System.Windows.Clipboard.GetDataObject()?.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
            {
                var buf = ms.ToArray();
                isCut = (BitConverter.ToInt32(buf, 0) & 2) != 0;
            }
        }
        catch
        {
            return;
        }

        if (sources.Count == 0)
            return;

        var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        static bool ShouldSkip(string p) => SystemShellIcons.IsShellVirtualPath(p) || AutoRuleEngine.ShouldIgnore(p);

        List<(string Source, string Dest)> changed;
        if (isCut)
        {
            changed = await FileOperationHelper.MoveEntriesWithMappingAsync(sources, desktopDir, ShouldSkip, _logger);
            if (changed.Count > 0)
            {
                try { System.Windows.Clipboard.Clear(); } catch { }
            }
        }
        else
        {
            changed = await FileOperationHelper.CopyEntriesWithMappingAsync(
                sources,
                desktopDir,
                ShouldSkip,
                _logger,
                allowSameDirectoryCopy: true);
        }

        ClearCutIndicators();

        if (changed.Count > 0)
        {
            if (dropPointDip is { } pt)
            {
                var config = QueryConfig();
                var canvasBounds = new RectBox(0, 0, Width, Height);
                for (var i = 0; i < changed.Count; i++)
                {
                    config.DesktopIconPositions[DesktopCanvasService.NormalizeKey(changed[i].Dest)] = DesktopCanvasService.SnapToGrid(
                        pt.X - 41,
                        pt.Y - 40 + i * DesktopCanvasService.DefaultCellHeight,
                        canvasBounds);
                }
            }

            await RefreshIconsAsync();
            _messenger.Send(new ConfigSaveRequestedMessage());
        }
    }

    private void NavigateDesktopSelectionByArrow(Key key)
    {
        if (_items.Count == 0)
            return;

        var selected = GetSelected();
        if (selected.Count == 0)
        {
            _items[0].Item.IsSelected = true;
            return;
        }

        var current = selected[^1];
        DesktopCanvasItemViewModel? best = null;
        var bestScore = double.MaxValue;

        foreach (var candidate in _items)
        {
            if (ReferenceEquals(candidate, current))
                continue;

            var dx = candidate.X - current.X;
            var dy = candidate.Y - current.Y;

            var matchesDirection = key switch
            {
                Key.Left => dx < -10,
                Key.Right => dx > 10,
                Key.Up => dy < -10,
                Key.Down => dy > 10,
                _ => false
            };

            if (!matchesDirection)
                continue;

            // Favor alignment on the primary axis while penalizing cross-axis drift
            var primary = key is Key.Left or Key.Right ? Math.Abs(dx) : Math.Abs(dy);
            var cross = key is Key.Left or Key.Right ? Math.Abs(dy) : Math.Abs(dx);
            var score = primary + cross * 2.5;
            if (score < bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        if (best is not null)
        {
            ClearSelection();
            best.Item.IsSelected = true;
        }
    }

    private async Task DeleteItemsToRecycleBinAsync(List<DesktopCanvasItemViewModel> targets)
    {
        var prompt = targets.Count == 1
            ? string.Format(Strings.ItemMenu_ConfirmRecycleSingleFormat, targets[0].Item.DisplayName)
            : string.Format(Strings.Canvas_ConfirmRecycleMultiFormat, targets.Count);

        if (FluentMessageBox.Show(prompt, Strings.App_Name, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await FileOperationHelper.DeleteToRecycleBinAsync(targets.Select(t => t.Item.FullPath).ToList(), _logger);
        await RefreshIconsAsync();
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DragSourceCanvasFormat) ||
            e.Data.GetDataPresent(FenceWindow.DragSourceFenceFormat) ||
            e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = e.Data.GetDataPresent(DragSourceCanvasFormat) || e.Data.GetDataPresent(FenceWindow.DragSourceFenceFormat)
                ? System.Windows.DragDropEffects.Move
                : System.Windows.DragDropEffects.Copy;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        var dropPt = e.GetPosition(RootGrid);
        var config = QueryConfig();
        var canvasBounds = new RectBox(0, 0, Width, Height);

        if (e.Data.GetDataPresent(DragSourceCanvasFormat) &&
            e.Data.GetData(DragSourceItemPathsFormat) is string[] canvasPaths &&
            canvasPaths.Length > 0)
        {
            var byKey = new Dictionary<string, DesktopCanvasItemViewModel>(_items.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var vm in _items)
                byKey.TryAdd(vm.Item.NormalizedKey, vm);

            for (var i = 0; i < canvasPaths.Length; i++)
            {
                var key = DesktopCanvasService.NormalizeKey(canvasPaths[i]);
                var snapped = DesktopCanvasService.SnapToGrid(
                    dropPt.X - 41,
                    dropPt.Y - 40 + i * DesktopCanvasService.DefaultCellHeight,
                    canvasBounds);

                config.DesktopIconPositions[key] = snapped;
                if (byKey.TryGetValue(key, out var match))
                {
                    match.X = snapped.X;
                    match.Y = snapped.Y;
                }
            }

            _messenger.Send(new ConfigSaveRequestedMessage());
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(FenceWindow.DragSourceFenceFormat) &&
            e.Data.GetData(FenceWindow.DragSourceFenceFormat) is string sourceFenceId)
        {
            var transferredPaths = e.Data.GetDataPresent(DragSourceItemPathsFormat)
                ? e.Data.GetData(DragSourceItemPathsFormat) as string[]
                : e.Data.GetData(System.Windows.DataFormats.FileDrop) as string[];

            if (transferredPaths is { Length: > 0 })
            {
                for (var i = 0; i < transferredPaths.Length; i++)
                {
                    var key = DesktopCanvasService.NormalizeKey(transferredPaths[i]);
                    config.DesktopIconPositions[key] = DesktopCanvasService.SnapToGrid(
                        dropPt.X - 41,
                        dropPt.Y - 40 + i * DesktopCanvasService.DefaultCellHeight,
                        canvasBounds);
                }

                _messenger.Send(new RemoveItemsFromFenceMessage(sourceFenceId, transferredPaths));
            }

            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] externalPaths &&
            externalPaths.Length > 0)
        {
            e.Handled = true;
            CompleteExternalDropAsync(externalPaths, dropPt, config, canvasBounds).SafeFireAndForget(_logger, "CanvasExternalDrop");
        }
    }

    private async Task CompleteExternalDropAsync(
        string[] externalPaths,
        System.Windows.Point dropPt,
        AppConfig config,
        RectBox canvasBounds)
    {
        var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        try
        {
            var created = await FileOperationHelper.CopyEntriesAsync(
                externalPaths,
                desktopDir,
                AutoRuleEngine.ShouldIgnore,
                _logger);

            for (var i = 0; i < created.Count; i++)
            {
                config.DesktopIconPositions[DesktopCanvasService.NormalizeKey(created[i])] = DesktopCanvasService.SnapToGrid(
                    dropPt.X - 41,
                    dropPt.Y - 40 + i * DesktopCanvasService.DefaultCellHeight,
                    canvasBounds);
            }

            if (created.Count > 0)
            {
                await RefreshIconsAsync();
                _messenger.Send(new ConfigSaveRequestedMessage());
            }
        }
        catch (Exception ex)
        {
            LogMessages.LogFileOperationFailed(_logger, ex, "CanvasExternalDrop", desktopDir);
        }
    }
}
