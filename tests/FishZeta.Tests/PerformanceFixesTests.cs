using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using FishZeta.ViewModels;
using FishZeta.Views;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace FishZeta.Tests;

public sealed class PerformanceFixesTests
{
    [Fact]
    public void BatchObservableCollection_EmitsSingleResetForReplaceAddAndRemoveRange()
    {
        var collection = new BatchObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        collection.ReplaceAll(Enumerable.Range(0, 1000));
        Assert.Equal(1000, collection.Count);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);

        events.Clear();
        collection.AddRange(Enumerable.Range(1000, 500));
        Assert.Equal(1500, collection.Count);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);

        events.Clear();
        var toRemove = Enumerable.Range(0, 500).ToHashSet();
        collection.RemoveRange(toRemove);
        Assert.Equal(1000, collection.Count);
        Assert.Equal(500, collection[0]);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
    }

    [Fact]
    public void VirtualizingWrapPanel_RealizesOnlyVisibleContainersForLargeCollection()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var panelFactory = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
                panelFactory.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 80.0);
                panelFactory.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 100.0);

                var scrollViewerFactory = new FrameworkElementFactory(typeof(ScrollViewer));
                scrollViewerFactory.SetValue(ScrollViewer.CanContentScrollProperty, true);
                scrollViewerFactory.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
                scrollViewerFactory.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));

                var template = new ControlTemplate(typeof(ItemsControl))
                {
                    VisualTree = scrollViewerFactory
                };

                var itemsControl = new ItemsControl
                {
                    Width = 350,
                    Height = 260,
                    Template = template,
                    ItemsPanel = new ItemsPanelTemplate(panelFactory),
                    ItemsSource = Enumerable.Range(0, 2000).ToList()
                };
                VirtualizingPanel.SetIsVirtualizing(itemsControl, true);
                VirtualizingPanel.SetVirtualizationMode(itemsControl, VirtualizationMode.Recycling);
                ScrollViewer.SetCanContentScroll(itemsControl, true);

                itemsControl.Measure(new System.Windows.Size(350, 260));
                itemsControl.Arrange(new Rect(0, 0, 350, 260));
                itemsControl.UpdateLayout();

                var panel = FindVisualDescendant<VirtualizingWrapPanel>(itemsControl);
                Assert.NotNull(panel);
                Assert.True(panel!.RealizedChildrenCount > 0);
                Assert.True(panel.RealizedChildrenCount < 100, $"Expected < 100 realized children, got {panel.RealizedChildrenCount}");

                panel.SetVerticalOffset(5000);
                itemsControl.Measure(new System.Windows.Size(350, 260));
                itemsControl.Arrange(new Rect(0, 0, 350, 260));
                itemsControl.UpdateLayout();

                Assert.True(panel.VerticalOffset > 0);
                Assert.True(panel.RealizedChildrenCount > 0);
                Assert.True(panel.RealizedChildrenCount < 100, $"Expected < 100 realized children after scroll, got {panel.RealizedChildrenCount}");
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadEx is not null)
            throw threadEx;
    }

    [Fact]
    public void VirtualizingWrapPanel_RecyclingScrollDownAndBackUp_ReattachesAndPreparesContainers()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var panelFactory = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
                panelFactory.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 80.0);
                panelFactory.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 100.0);

                var scrollViewerFactory = new FrameworkElementFactory(typeof(ScrollViewer));
                scrollViewerFactory.SetValue(ScrollViewer.CanContentScrollProperty, true);
                scrollViewerFactory.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
                scrollViewerFactory.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));

                var template = new ControlTemplate(typeof(ItemsControl))
                {
                    VisualTree = scrollViewerFactory
                };

                var items = Enumerable.Range(0, 60).ToList();
                var itemsControl = new ItemsControl
                {
                    Width = 350,
                    Height = 260,
                    Template = template,
                    ItemsPanel = new ItemsPanelTemplate(panelFactory),
                    ItemsSource = items
                };
                VirtualizingPanel.SetIsVirtualizing(itemsControl, true);
                VirtualizingPanel.SetVirtualizationMode(itemsControl, VirtualizationMode.Recycling);
                ScrollViewer.SetCanContentScroll(itemsControl, true);

                void Relayout()
                {
                    itemsControl.Measure(new System.Windows.Size(350, 260));
                    itemsControl.Arrange(new Rect(0, 0, 350, 260));
                    itemsControl.UpdateLayout();
                }

                Relayout();

                var panel = FindVisualDescendant<VirtualizingWrapPanel>(itemsControl)!;
                var gen = (System.Windows.Controls.Primitives.IItemContainerGenerator)itemsControl.ItemContainerGenerator;

                void AssertRealizedChildrenValid()
                {
                    var count = VisualTreeHelper.GetChildrenCount(panel);
                    Assert.True(count > 0);
                    Assert.Equal(panel.RealizedChildrenCount, count);
                    for (var i = 0; i < count; i++)
                    {
                        var cp = Assert.IsType<ContentPresenter>(VisualTreeHelper.GetChild(panel, i));
                        var itemIndex = gen.IndexFromGeneratorPosition(new System.Windows.Controls.Primitives.GeneratorPosition(i, 0));
                        Assert.InRange(itemIndex, 0, items.Count - 1);
                        Assert.Equal(items[itemIndex], cp.Content);
                        Assert.Same(cp, itemsControl.ItemContainerGenerator.ContainerFromIndex(itemIndex));
                        Assert.True(cp.RenderSize.Width > 0 && cp.RenderSize.Height > 0);
                    }
                }

                AssertRealizedChildrenValid();

                for (var step = 0; step < 30; step++)
                {
                    panel.SetVerticalOffset(panel.VerticalOffset + 48);
                    Relayout();
                    AssertRealizedChildrenValid();
                }

                for (var step = 0; step < 30; step++)
                {
                    panel.SetVerticalOffset(panel.VerticalOffset - 48);
                    Relayout();
                    AssertRealizedChildrenValid();
                }

                Assert.Equal(0.0, panel.VerticalOffset, 2);
                Assert.NotNull(itemsControl.ItemContainerGenerator.ContainerFromIndex(0));
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadEx is not null)
            throw threadEx;
    }

    [Fact]
    public void VirtualizingWrapPanel_CenterHorizontally_CentersColumnGridAndClampsNarrowWidth()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var panelFactory = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
                panelFactory.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 80.0);
                panelFactory.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 100.0);

                var scrollViewerFactory = new FrameworkElementFactory(typeof(ScrollViewer));
                scrollViewerFactory.SetValue(ScrollViewer.CanContentScrollProperty, true);
                scrollViewerFactory.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
                scrollViewerFactory.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));

                var template = new ControlTemplate(typeof(ItemsControl))
                {
                    VisualTree = scrollViewerFactory
                };

                var itemsControl = new ItemsControl
                {
                    Width = 300,
                    Height = 260,
                    Template = template,
                    ItemsPanel = new ItemsPanelTemplate(panelFactory),
                    ItemsSource = Enumerable.Range(0, 4).ToList()
                };
                VirtualizingPanel.SetIsVirtualizing(itemsControl, true);
                VirtualizingPanel.SetVirtualizationMode(itemsControl, VirtualizationMode.Recycling);
                ScrollViewer.SetCanContentScroll(itemsControl, true);

                itemsControl.Measure(new System.Windows.Size(300, 260));
                itemsControl.Arrange(new Rect(0, 0, 300, 260));
                itemsControl.UpdateLayout();

                var panel = FindVisualDescendant<VirtualizingWrapPanel>(itemsControl)!;
                Assert.False(panel.CenterHorizontally);

                double GetContainerX(int index)
                {
                    var container = (UIElement)itemsControl.ItemContainerGenerator.ContainerFromIndex(index);
                    return container.TransformToAncestor(panel).Transform(new System.Windows.Point(0, 0)).X;
                }

                Assert.Equal(0.0, GetContainerX(0), 2);
                Assert.Equal(80.0, GetContainerX(1), 2);
                Assert.Equal(160.0, GetContainerX(2), 2);
                Assert.Equal(0.0, GetContainerX(3), 2);

                panel.CenterHorizontally = true;
                itemsControl.Measure(new System.Windows.Size(300, 260));
                itemsControl.Arrange(new Rect(0, 0, 300, 260));
                itemsControl.UpdateLayout();

                // 3 items fit in 300px (3 * 80 = 240px), leaving 60px -> 30px left/right margin; incomplete row aligns to col 0.
                Assert.Equal(30.0, GetContainerX(0), 2);
                Assert.Equal(110.0, GetContainerX(1), 2);
                Assert.Equal(190.0, GetContainerX(2), 2);
                Assert.Equal(30.0, GetContainerX(3), 2);

                // Width narrower than one cell clamps horizontal offset to 0 instead of shifting negative.
                itemsControl.Width = 60;
                itemsControl.Measure(new System.Windows.Size(60, 260));
                itemsControl.Arrange(new Rect(0, 0, 60, 260));
                itemsControl.UpdateLayout();

                Assert.Equal(0.0, GetContainerX(0), 2);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadEx is not null)
            throw threadEx;
    }

    [Fact]
    public void FenceViewModel_AsyncPortalLoadAndSort_HandlesLargeFolderWithSingleReset()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_perf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Exception? threadEx = null;

        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));

            var frame = new System.Windows.Threading.DispatcherFrame();
            _ = RunAsync();

            async Task RunAsync()
            {
                try
                {
                    for (var i = 0; i < 1500; i++)
                        File.WriteAllBytes(Path.Combine(tempDir, $"file_{i:D4}.txt"), []);

                    var model = new FenceModel
                    {
                        Title = "LargePortal",
                        Kind = FenceKind.FolderPortal,
                        PortalPath = tempDir
                    };

                    var vm = new FenceViewModel(model, isLocked: false, loadItemsImmediately: false);
                    Assert.True(vm.IsLoading);
                    Assert.Empty(vm.Items);

                    var changeActions = new List<NotifyCollectionChangedAction>();
                    vm.Items.CollectionChanged += (_, e) => changeActions.Add(e.Action);

                    await vm.ReloadItemsAsync();

                    Assert.False(vm.IsLoading);
                    Assert.Equal(1500, vm.Items.Count);
                    Assert.Single(changeActions);
                    Assert.Equal(NotifyCollectionChangedAction.Reset, changeActions[0]);
                    Assert.NotEqual(DateTime.MinValue, vm.Items[0].LastWriteTimeUtc);

                    changeActions.Clear();
                    vm.SortMode = FenceSortMode.NameDesc;
                    Assert.Single(changeActions);
                    Assert.Equal(NotifyCollectionChangedAction.Reset, changeActions[0]);
                    Assert.Equal("file_1499.txt", vm.Items[0].DisplayName);

                    // ApplySettings with unchanged PortalPath must not trigger reload
                    changeActions.Clear();
                    vm.ApplySettings(
                        "RenamedPortal",
                        model.BackgroundHex,
                        model.HeaderHex,
                        model.TextHex,
                        model.BorderHex,
                        model.Opacity,
                        model.EnableBlur,
                        model.IconSize,
                        tempDir,
                        model.ViewMode);
                    await Task.Delay(50);
                    Assert.Empty(changeActions);
                }
                catch (Exception ex)
                {
                    threadEx = ex;
                }
                finally
                {
                    frame.Continue = false;
                }
            }

            System.Windows.Threading.Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        try
        {
            thread.Start();
            thread.Join();

            if (threadEx is not null)
                throw threadEx;
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DesktopDoubleClickHook_LifecycleOnDedicatedThread_DoesNotThrowOrDeadlock()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var hook = new DesktopDoubleClickHook();
        hook.Start();
        hook.Enabled = false;
        hook.Enabled = true;
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected fast hook lifecycle without 2s lock deadlock, took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void VirtualizingWrapPanel_ScrollWithinSameRowRange_SkipsFullMeasurePass()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var panelFactory = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
                panelFactory.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 80.0);
                panelFactory.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 100.0);

                var scrollViewerFactory = new FrameworkElementFactory(typeof(ScrollViewer));
                scrollViewerFactory.SetValue(ScrollViewer.CanContentScrollProperty, true);
                scrollViewerFactory.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
                scrollViewerFactory.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));

                var template = new ControlTemplate(typeof(ItemsControl))
                {
                    VisualTree = scrollViewerFactory
                };

                var itemsControl = new ItemsControl
                {
                    Width = 350,
                    Height = 260,
                    Template = template,
                    ItemsPanel = new ItemsPanelTemplate(panelFactory),
                    ItemsSource = Enumerable.Range(0, 120).ToList()
                };
                VirtualizingPanel.SetIsVirtualizing(itemsControl, true);
                VirtualizingPanel.SetVirtualizationMode(itemsControl, VirtualizationMode.Recycling);
                ScrollViewer.SetCanContentScroll(itemsControl, true);

                itemsControl.Measure(new System.Windows.Size(350, 260));
                itemsControl.Arrange(new Rect(0, 0, 350, 260));
                itemsControl.UpdateLayout();

                var panel = FindVisualDescendant<VirtualizingWrapPanel>(itemsControl)!;
                var initialMeasures = panel.MeasurePassCount;

                // Small pixel scroll within the same row window should only invalidate arrange, not measure
                panel.SetVerticalOffset(10);
                itemsControl.UpdateLayout();
                panel.SetVerticalOffset(20);
                itemsControl.UpdateLayout();
                Assert.Equal(initialMeasures, panel.MeasurePassCount);

                // Crossing row boundaries must trigger a measure pass to realize new rows
                panel.SetVerticalOffset(350);
                itemsControl.UpdateLayout();
                Assert.True(panel.MeasurePassCount > initialMeasures);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadEx is not null)
            throw threadEx;
    }

    [Fact]
    public async Task ShellIconService_WhitelistAndAsyncIconQueueWork()
    {
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\photo.png"));
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\photo.jpg"));
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\video.mp4"));
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\doc.pdf"));
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\deck.pptx"));
        Assert.False(ShellIconService.MayHaveThumbnail(@"C:\test\notes.txt"));
        Assert.False(ShellIconService.MayHaveThumbnail(@"C:\test\code.cs"));
        Assert.False(ShellIconService.MayHaveThumbnail(@"C:\test\lib.dll"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_icon_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var txtPath = Path.Combine(tempDir, "sample.txt");
            File.WriteAllText(txtPath, "hello");

            ImageSource? fallback = null;
            Exception? staEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    fallback = ShellIconService.GetFastFallbackIcon(txtPath, isDirectory: false, preferJumbo: false);
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();

            if (staEx is not null)
                throw staEx;

            Assert.NotNull(fallback);
            Assert.True(fallback!.IsFrozen);

            var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ShellIconService.QueueIcon(txtPath, preferJumbo: false, knownIsDirectory: false, knownExists: true, img => tcs.TrySetResult(img));

            var resolved = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(resolved);
            Assert.True(resolved!.IsFrozen);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ShellIconService_QueueIcon_ExtractsRealExeIconWhileUiStaThreadIsAlive()
    {
        var notepadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
        Assert.True(File.Exists(notepadPath));

        using var uiStaReady = new ManualResetEventSlim(false);
        using var testDone = new ManualResetEventSlim(false);
        ImageSource? txtFallback = null;
        ImageSource? exeFallback = null;
        ImageSource? lnkFallback = null;
        Exception? staEx = null;

        var uiStaThread = new Thread(() =>
        {
            try
            {
                txtFallback = ShellIconService.GetFastFallbackIcon(@"C:\dummy\sample.txt", isDirectory: false, preferJumbo: false);
                exeFallback = ShellIconService.GetFastFallbackIcon(notepadPath, isDirectory: false, preferJumbo: false);
                lnkFallback = ShellIconService.GetFastFallbackIcon(@"C:\dummy\app.lnk", isDirectory: false, preferJumbo: false);
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
            finally
            {
                uiStaReady.Set();
            }

            testDone.Wait(TimeSpan.FromSeconds(10));
        });
        uiStaThread.SetApartmentState(ApartmentState.STA);
        uiStaThread.Start();

        try
        {
            Assert.True(uiStaReady.Wait(TimeSpan.FromSeconds(5)));
            if (staEx is not null)
                throw staEx;

            Assert.NotNull(txtFallback);
            Assert.Null(exeFallback);
            Assert.Null(lnkFallback);

            var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ShellIconService.QueueIcon(
                notepadPath,
                preferJumbo: false,
                knownIsDirectory: false,
                knownExists: true,
                img => tcs.TrySetResult(img));

            var exeIcon = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(exeIcon);
            Assert.True(exeIcon!.IsFrozen);
        }
        finally
        {
            testDone.Set();
            uiStaThread.Join();
        }
    }

    [Fact]
    public async Task ShellIconService_WorkerLoopsSurviveShouldProcessException_AndProcessSubsequentRequests()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_resilient_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var txtPath = Path.Combine(tempDir, "ok.txt");
            File.WriteAllText(txtPath, "hello");

            var pngPath = Path.Combine(tempDir, "ok.png");
            using (var bmp = new System.Drawing.Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                    g.Clear(System.Drawing.Color.CornflowerBlue);
                bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
            }

            using var memCache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 128 });
            var diskCache = new ThumbnailDiskCache(Path.Combine(tempDir, "thumbs"));
            using var svc = new ShellIconServiceInstance(memCache, diskCache, enableDiskCache: true);

            var badIconTcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.QueueIcon(
                txtPath,
                preferJumbo: false,
                knownIsDirectory: false,
                knownExists: true,
                img => badIconTcs.TrySetResult(img),
                shouldProcess: () => throw new InvalidOperationException("Simulated icon predicate failure"));

            Assert.Null(await badIconTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            var goodIconTcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.QueueIcon(
                txtPath,
                preferJumbo: false,
                knownIsDirectory: false,
                knownExists: true,
                img => goodIconTcs.TrySetResult(img));

            var goodIcon = await goodIconTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(goodIcon);
            Assert.True(goodIcon!.IsFrozen);

            var badThumbTcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.QueueThumbnail(
                pngPath,
                preferJumbo: false,
                knownLastWriteTicks: null,
                img => badThumbTcs.TrySetResult(img),
                shouldProcess: () => throw new InvalidOperationException("Simulated thumb predicate failure"));

            Assert.Null(await badThumbTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            var goodThumbTcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.QueueThumbnail(
                pngPath,
                preferJumbo: false,
                knownLastWriteTicks: File.GetLastWriteTimeUtc(pngPath).Ticks,
                img => goodThumbTcs.TrySetResult(img));

            var goodThumb = await goodThumbTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(goodThumb);
            Assert.True(goodThumb!.IsFrozen);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BrushHelper_CreateFrozenBrush_HandlesCapacityEvictionWithoutErrors()
    {
        for (var i = 0; i < 300; i++)
        {
            var color = System.Windows.Media.Color.FromRgb((byte)(i % 256), (byte)((i * 3) % 256), (byte)((i * 7) % 256));
            var brush = BrushHelper.CreateFrozenBrush(color);
            Assert.True(brush.IsFrozen);
            Assert.Equal(color, brush.Color);
        }
    }

    [Fact]
    public void ShellLinkHelper_TryGetCachedShortcutTarget_MissesWithoutDiskIoForUnknownPath()
    {
        Assert.False(ShellLinkHelper.TryGetCachedShortcutTarget(@"C:\nonexistent_path_xyz\missing.lnk", null, out var target));
        Assert.Null(target);
    }

    [Fact]
    public void PortalWatcherService_WatchUnwatchAndDispose_CleansUpSafely()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_watch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var svc = new PortalWatcherService();
            svc.Watch("k1", tempDir, () => { }, debounceMs: 50);
            svc.Unwatch("k1");
            svc.Watch("k2", tempDir, () => { }, debounceMs: 50);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ShellChangeNotifyService_ClassifyEvent_DoesNotInvalidateAllOnDesktopCreateOrDelete()
    {
        const uint ShcneDelete = 0x00000004;
        const uint ShcneRmdir = 0x00000010;
        const uint ShcneUpdateItem = 0x00002000;
        const uint ShcneUpdateImage = 0x00008000;
        const uint ShcneAssocChanged = 0x08000000;

        string[] desktopDirs = [@"C:\Users\Test\Desktop", @"C:\Users\Public\Desktop"];
        var desktopFile = @"C:\Users\Test\Desktop\temp.txt";
        var otherFile = @"D:\Data\other.txt";

        Assert.Equal(
            ShellChangeNotifyService.ShellNotifyAction.InvalidateRecycleBin,
            ShellChangeNotifyService.ClassifyEvent(ShcneDelete, desktopFile, desktopDirs));
        Assert.Equal(
            ShellChangeNotifyService.ShellNotifyAction.InvalidateRecycleBin,
            ShellChangeNotifyService.ClassifyEvent(ShcneRmdir, desktopFile, desktopDirs));
        Assert.Equal(
            ShellChangeNotifyService.ShellNotifyAction.InvalidatePath,
            ShellChangeNotifyService.ClassifyEvent(ShcneUpdateItem, desktopFile, desktopDirs));
        Assert.Equal(
            ShellChangeNotifyService.ShellNotifyAction.InvalidateRecycleBin,
            ShellChangeNotifyService.ClassifyEvent(ShcneUpdateItem, "::{645FF040-5081-101B-9F08-00AA002F954E}", desktopDirs));
        Assert.Equal(
            ShellChangeNotifyService.ShellNotifyAction.InvalidateAll,
            ShellChangeNotifyService.ClassifyEvent(ShcneAssocChanged, string.Empty, desktopDirs));
        Assert.Equal(
            ShellChangeNotifyService.ShellNotifyAction.InvalidateAll,
            ShellChangeNotifyService.ClassifyEvent(ShcneUpdateImage, string.Empty, desktopDirs));
        Assert.Equal(
            ShellChangeNotifyService.ShellNotifyAction.Ignore,
            ShellChangeNotifyService.ClassifyEvent(ShcneUpdateItem, otherFile, desktopDirs));
    }

    [Fact]
    public void FenceViewModel_InvalidateItemIconsByKeys_OnlyInvalidatesMatchingItems()
    {
        var model = new FenceModel
        {
            Title = "Test",
            Kind = FenceKind.Virtual,
            Items =
            [
                new FenceItemModel { Path = @"C:\Users\Test\Desktop\a.txt" },
                new FenceItemModel { Path = @"C:\Users\Test\Desktop\b.txt" }
            ]
        };

        var vm = new FenceViewModel(model, isLocked: false);
        var invalidated = new List<string>();
        foreach (var item in vm.Items)
        {
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(FenceItemViewModel.Icon))
                    invalidated.Add(item.FullPath);
            };
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            DesktopCanvasService.NormalizeKey(@"C:\Users\Test\Desktop\a.txt")
        };
        vm.InvalidateItemIcons(keys);

        Assert.Single(invalidated);
        Assert.Equal(@"C:\Users\Test\Desktop\a.txt", invalidated[0]);
    }

    [Fact]
    public async Task FenceManager_WaitAllWithTimeoutAsync_WaitsForAllTasksAndHandlesTimeoutOrFailure()
    {
        var tcs1 = new TaskCompletionSource();
        var tcs2 = new TaskCompletionSource();
        var waitTask = FenceManager.WaitAllWithTimeoutAsync([tcs1.Task, tcs2.Task], TimeSpan.FromSeconds(5));

        tcs1.SetResult();
        await Task.Delay(25);
        Assert.False(waitTask.IsCompleted);

        tcs2.SetResult();
        await waitTask;
        Assert.True(waitTask.IsCompletedSuccessfully);

        // Slow task does not block forever past timeout
        var slowTcs = new TaskCompletionSource();
        await FenceManager.WaitAllWithTimeoutAsync([slowTcs.Task], TimeSpan.FromMilliseconds(40));

        // Faulted task does not throw out of WaitAllWithTimeoutAsync
        var faulted = Task.FromException(new InvalidOperationException("boom"));
        await FenceManager.WaitAllWithTimeoutAsync([faulted], TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ShellIconService_MissingFile_ReturnsFrozenBrokenQuestionMarkPlaceholder()
    {
        using var svc = new ShellIconServiceInstance();
        string[] missingPaths =
        [
            @"C:\__fishzeta_nonexistent_dir__\missing.lnk",
            @"C:\__fishzeta_nonexistent_dir__\missing.exe",
            @"C:\__fishzeta_nonexistent_dir__\missing.txt"
        ];

        foreach (var path in missingPaths)
        {
            var icon = svc.GetIcon(path, preferJumbo: false, knownIsDirectory: false, knownExists: false);
            Assert.NotNull(icon);
            Assert.True(icon!.IsFrozen);
            Assert.Same(ShellIconService.BrokenIconPlaceholder, icon);

            Assert.True(svc.TryGetCachedIcon(path, preferJumbo: false, knownIsDirectory: false, knownExists: false, out var cached));
            Assert.Same(ShellIconService.BrokenIconPlaceholder, cached);
        }
    }

    [Fact]
    public void ShellIconService_BrokenShortcutAndBrokenUrl_ReturnBrokenQuestionMarkPlaceholder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_broken_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var missingTarget = Path.Combine(tempDir, "deleted_target.exe");
            var lnkPath = Path.Combine(tempDir, "broken.lnk");
            CreateShortcutFile(lnkPath, missingTarget);

            var urlPath = Path.Combine(tempDir, "broken.url");
            File.WriteAllText(
                urlPath,
                "[InternetShortcut]\r\nURL=https://example.com\r\nIconFile=C:\\__fishzeta_missing_ico_dir__\\missing.ico\r\nIconIndex=0\r\n");

            Exception? staEx = null;
            ImageSource? lnkIcon = null;
            ImageSource? urlIcon = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var svc = new ShellIconServiceInstance();
                    lnkIcon = svc.GetIcon(lnkPath, preferJumbo: false, knownIsDirectory: false, knownExists: true);
                    urlIcon = svc.GetIcon(urlPath, preferJumbo: false, knownIsDirectory: false, knownExists: true);
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (staEx is not null)
                throw staEx;

            Assert.Same(ShellIconService.BrokenIconPlaceholder, lnkIcon);
            Assert.Same(ShellIconService.BrokenIconPlaceholder, urlIcon);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ShellIconService_IsJumboTopLeftPadded_DetectsCornerPaddingAndAllowsFullIcon()
    {
        var padded = new WriteableBitmap(256, 256, 96, 96, PixelFormats.Bgra32, null);
        var paddedPixels = new byte[256 * 256 * 4];
        for (var y = 0; y < 48; y++)
        {
            for (var x = 0; x < 48; x++)
            {
                var idx = (y * 256 + x) * 4;
                paddedPixels[idx] = 255;
                paddedPixels[idx + 1] = 128;
                paddedPixels[idx + 2] = 64;
                paddedPixels[idx + 3] = 255;
            }
        }
        padded.WritePixels(new Int32Rect(0, 0, 256, 256), paddedPixels, 256 * 4, 0);
        padded.Freeze();

        var full = new WriteableBitmap(256, 256, 96, 96, PixelFormats.Bgra32, null);
        var fullPixels = new byte[256 * 256 * 4];
        for (var i = 0; i < fullPixels.Length; i += 4)
        {
            fullPixels[i] = 200;
            fullPixels[i + 1] = 100;
            fullPixels[i + 2] = 50;
            fullPixels[i + 3] = 255;
        }
        full.WritePixels(new Int32Rect(0, 0, 256, 256), fullPixels, 256 * 4, 0);
        full.Freeze();

        Assert.True(ShellIconServiceInstance.IsJumboTopLeftPadded(padded));
        Assert.False(ShellIconServiceInstance.IsJumboTopLeftPadded(full));
    }

    [Fact]
    public void ShellIconService_InvalidatePath_HandlesTrailingSlashAndNormalizedPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_inv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var withSlash = tempDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var withoutSlash = tempDir.TrimEnd(Path.DirectorySeparatorChar);

            using var svc = new ShellIconServiceInstance();
            ImageSource? loaded = null;
            Exception? staEx = null;
            var thread = new Thread(() =>
            {
                try
                {
                    loaded = svc.GetIcon(withSlash, preferJumbo: false, knownIsDirectory: true, knownExists: true);
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (staEx is not null)
                throw staEx;

            Assert.NotNull(loaded);
            Assert.True(svc.TryGetCachedIcon(withoutSlash, preferJumbo: false, knownIsDirectory: true, knownExists: true, out _));

            svc.InvalidatePath(withoutSlash);
            Assert.False(svc.TryGetCachedIcon(withSlash, preferJumbo: false, knownIsDirectory: true, knownExists: true, out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ShellIconService_ShouldPreferJumbo_AccountsForDpiScale()
    {
        Assert.False(ShellIconService.ShouldPreferJumbo(40, 1.0));
        Assert.False(ShellIconService.ShouldPreferJumbo(48, 1.0));
        Assert.True(ShellIconService.ShouldPreferJumbo(40, 1.5));
        Assert.True(ShellIconService.ShouldPreferJumbo(48, 1.5));
        Assert.True(ShellIconService.ShouldPreferJumbo(52, 1.0));
    }

    [Fact]
    public void FenceItemViewModel_UpdateMetadata_TransitionsExistsAndInvalidatesIcon()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_meta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var filePath = Path.Combine(tempDir, "restored.txt");
            var vm = new FenceItemViewModel(
                new FenceItemModel { Path = filePath },
                preferJumbo: false,
                knownIsDirectory: false,
                knownExists: false);

            Assert.False(vm.Exists);
            Assert.True(vm.IsKnownBroken);

            var changedProps = new List<string?>();
            vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

            File.WriteAllText(filePath, "restored");
            vm.UpdateMetadata(exists: true, File.GetLastWriteTimeUtc(filePath));

            Assert.True(vm.Exists);
            Assert.False(vm.IsKnownBroken);
            Assert.Contains(nameof(FenceItemViewModel.Exists), changedProps);
            Assert.Contains(nameof(FenceItemViewModel.IsKnownBroken), changedProps);
            Assert.Contains(nameof(FenceItemViewModel.Icon), changedProps);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void CreateShortcutFile(string lnkPath, string targetPath)
    {
        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            object? shell = null;
            object? shortcut = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell")
                    ?? throw new InvalidOperationException("WScript.Shell is unavailable.");
                shell = Activator.CreateInstance(shellType)!;
                dynamic dynShell = shell;
                shortcut = dynShell.CreateShortcut(lnkPath);
                dynamic dynShortcut = shortcut;
                dynShortcut.TargetPath = targetPath;
                dynShortcut.Save();
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
            finally
            {
                if (shortcut is not null && System.Runtime.InteropServices.Marshal.IsComObject(shortcut))
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcut);
                if (shell is not null && System.Runtime.InteropServices.Marshal.IsComObject(shell))
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staEx is not null)
            throw staEx;
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                return typed;
            var nested = FindVisualDescendant<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }
}
