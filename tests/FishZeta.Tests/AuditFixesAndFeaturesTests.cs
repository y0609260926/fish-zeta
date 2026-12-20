using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using FishZeta.ViewModels;
using FishZeta.Views;
using Xunit;

namespace FishZeta.Tests;

public sealed class AuditFixesAndFeaturesTests
{
    [Fact]
    public void IsSafeDiagnosticsExportPath_BlocksSystemDirectoriesAndNonZip()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.False(FenceManager.IsSafeDiagnosticsExportPath(Path.Combine(winDir, "System32", "evil.zip")));
        Assert.False(FenceManager.IsSafeDiagnosticsExportPath(Path.Combine(Path.GetTempPath(), "not_a_zip.exe")));
        Assert.False(FenceManager.IsSafeDiagnosticsExportPath(""));
        Assert.True(FenceManager.IsSafeDiagnosticsExportPath(Path.Combine(Path.GetTempPath(), "FishZeta_Diag.zip")));
    }

    [Fact]
    public void ConfigService_QuarantinesCorruptFileAndPreservesDisabledHotkeysAndEmptyCustomRules()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_cfg_audit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "config.json");
            File.WriteAllText(cfgPath, "{ broken json payload");

            var svc = new ConfigService(cfgPath);
            var fallback = svc.Load();
            Assert.NotEmpty(fallback.Fences);
            Assert.Single(Directory.GetFiles(tempDir, "config.json.corrupt.*.bak"));

            var custom = ConfigService.CreateDefaultConfig();
            custom.ToggleFencesHotkey = string.Empty;
            custom.Rules.Clear();
            custom.CustomRulesConfigured = true;
            svc.Save(custom);

            var reloaded = svc.Load();
            Assert.Equal(string.Empty, reloaded.ToggleFencesHotkey);
            Assert.Empty(reloaded.Rules);
            Assert.True(reloaded.CustomRulesConfigured);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FileOperationHelper_UniquePathAvoidsBatchCollision_AndStripsHiddenSystem()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_fileop_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var first = FileOperationHelper.GetUniquePath(tempDir, "report.txt", isDir: false, reserved);
            reserved.Add(first);
            var second = FileOperationHelper.GetUniquePath(tempDir, "report.txt", isDir: false, reserved);

            Assert.NotEqual(first, second);
            Assert.EndsWith("report.txt", first, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("report (1).txt", second, StringComparison.OrdinalIgnoreCase);

            var hiddenFile = Path.Combine(tempDir, "secret.txt");
            File.WriteAllText(hiddenFile, "hello");
            File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);

            FileOperationHelper.StripHiddenAndSystemAttributes(hiddenFile);
            var attrs = File.GetAttributes(hiddenFile);
            Assert.Equal(0, (int)(attrs & (FileAttributes.Hidden | FileAttributes.System)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                foreach (var f in Directory.GetFiles(tempDir))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void NativeDesktopIconController_TemporarilyUnhideAndReapplyForExternalDrag()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_drag_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file = Path.Combine(tempDir, "item.txt");
            File.WriteAllText(file, "x");
            var key = DesktopCanvasService.NormalizeKey(file);

            var cfg = new AppConfig();
            cfg.NativeHiddenAttributes[key] = (int)FileAttributes.Archive;
            File.SetAttributes(file, FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.System);

            var controller = new NativeDesktopIconController(positionProvider: null);
            var entries = controller.TemporarilyUnhideForExternalDrag(cfg, [file]);
            Assert.Single(entries);
            Assert.Equal(0, (int)(File.GetAttributes(file) & (FileAttributes.Hidden | FileAttributes.System)));

            controller.ReapplyHiddenAfterExternalDrag(cfg, entries);
            Assert.Equal(0, (int)(File.GetAttributes(file) & (FileAttributes.Hidden | FileAttributes.System)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                foreach (var f in Directory.GetFiles(tempDir))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void VirtualizingWrapPanel_MoveItem_PreservesContainerAlignment()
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
                scrollViewerFactory.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));

                var items = new ObservableCollection<string>(["A", "B", "C", "D", "E"]);
                var itemsControl = new ItemsControl
                {
                    Width = 350,
                    Height = 260,
                    Template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = scrollViewerFactory },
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
                items.Move(3, 1); // ["A", "D", "B", "C", "E"]
                Relayout();

                for (var i = 0; i < items.Count; i++)
                {
                    var cp = Assert.IsType<ContentPresenter>(itemsControl.ItemContainerGenerator.ContainerFromIndex(i));
                    Assert.Equal(items[i], cp.Content);
                }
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
    public async Task ShellIconService_SharedKeyWaiterIsolation_CancelledFirstWaiterDoesNotStarveSecond()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_waiter_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "one.txt");
            var file2 = Path.Combine(tempDir, "two.txt");
            File.WriteAllText(file1, "1");
            File.WriteAllText(file2, "2");

            using var svc = new ShellIconServiceInstance();
            var tcs2 = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);

            // First caller claims it no longer needs processing; second caller shares the same .txt key and still wants it.
            svc.QueueIcon(file1, preferJumbo: false, knownIsDirectory: false, knownExists: true, _ => { }, shouldProcess: () => false);
            svc.QueueIcon(file2, preferJumbo: false, knownIsDirectory: false, knownExists: true, img => tcs2.TrySetResult(img), shouldProcess: () => true);

            var img2 = await tcs2.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(img2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PatternRuleMatcher_SupportsGlobsRegexAndExclusionRulesWithPreview()
    {
        Assert.True(PatternRuleMatcher.PatternMatches("invoice_2026.pdf", "regex:^invoice_\\d{4}"));
        Assert.True(PatternRuleMatcher.PatternMatches("report_A.docx", "report_?.docx"));
        Assert.False(PatternRuleMatcher.PatternMatches("notes.txt", "report_?.docx"));

        var rules = new List<AutoRuleModel>
        {
            new() { Name = "排除临时", NamePattern = "temp_*", IsExclude = true, Priority = 1, Enabled = true },
            new() { Name = "发票正则", NamePattern = "regex:^invoice_\\d+", TargetFenceTitle = "财务", Priority = 5, Enabled = true },
            new() { Name = "兜底", MatchAllFallback = true, TargetFenceTitle = "其他", Priority = 99, Enabled = true }
        };

        var cfg = new AppConfig { Rules = rules };
        var entries = new List<DesktopEntry>
        {
            new(@"C:\Desktop\temp_draft.txt", false),
            new(@"C:\Desktop\invoice_2026.pdf", false),
            new(@"C:\Desktop\hello.txt", false)
        };

        var preview = AutoRuleEngine.PreviewOrganize(entries, cfg);
        Assert.Equal(3, preview.Count);
        Assert.True(preview[0].IsExcluded);
        Assert.Equal("财务", preview[1].TargetFenceTitle);
        Assert.Equal("其他", preview[2].TargetFenceTitle);

        var organized = AutoRuleEngine.OrganizeEntries(entries, cfg, 1920, 1080);
        Assert.Equal(2, organized.AddedItems.Count);
        Assert.DoesNotContain(organized.AddedItems, a => a.Item.Path.Contains("temp_draft"));
    }

    [Fact]
    public void PinyinSearchAndQuickSearch_MatchesChineseInitialsAndFuzzyQueries()
    {
        Assert.Equal("cyyy", PinyinSearchHelper.GetInitials("常用应用"));
        Assert.True(PinyinSearchHelper.ScoreMatch("常用应用", "cyyy") > 0);
        Assert.True(PinyinSearchHelper.ScoreMatch("VisualStudioCode", "vsc") > 0);

        var itemVm = new FenceItemViewModel(new FenceItemModel { Path = @"C:\Desktop\工作文档.docx" }, false, false, true);
        var qvm = new QuickSearchViewModel([new QuickSearchEntry("文档与工作", itemVm, "f1")]);

        qvm.Query = "gzwd";
        Assert.Single(qvm.Results);
        Assert.Equal("f1", qvm.Results[0].FenceId);
    }

    [Fact]
    public void FenceViewModel_HoverPeek_PortalBreadcrumbs_SmartQuery_AndTabbedFences()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_feat_{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempDir, "SubA");
        Directory.CreateDirectory(subDir);
        try
        {
            var rootFile = Path.Combine(tempDir, "root.pdf");
            var subFile = Path.Combine(subDir, "nested.txt");
            File.WriteAllText(rootFile, "pdf");
            File.WriteAllText(subFile, "txt");

            // Hover peek on rolled-up fence
            var portalVm = new FenceViewModel(new FenceModel
            {
                Title = "门户",
                Kind = FenceKind.FolderPortal,
                PortalPath = tempDir,
                Height = 260,
                ExpandedHeight = 260,
                HoverPeekEnabled = true
            }, isLocked: false);

            portalVm.IsRolledUp = true;
            Assert.Equal(FenceViewModel.HeaderHeight, portalVm.Height);
            Assert.False(portalVm.IsBodyVisible);

            portalVm.IsPeekExpanded = true;
            Assert.Equal(260, portalVm.Height);
            Assert.True(portalVm.IsBodyVisible);
            Assert.True(portalVm.IsRolledUp); // Model rolled-up flag stays intact

            // Portal in-place breadcrumbs
            Assert.False(portalVm.CanNavigatePortalUp);
            Assert.True(portalVm.NavigateIntoPortalFolder(subDir));
            Assert.True(portalVm.CanNavigatePortalUp);
            Assert.Equal("SubA", portalVm.PortalBreadcrumbText);
            portalVm.NavigatePortalUp();
            Assert.False(portalVm.CanNavigatePortalUp);

            // SmartQuery enumeration
            var recentEntries = FenceViewModel.EnumerateSmartQueryEntries(
                SmartQueryKind.RecentModified, filter: null, days: 7, customScanRoots: [tempDir]);
            Assert.Contains(recentEntries, e => e.Path.Equals(rootFile, StringComparison.OrdinalIgnoreCase));

            var extEntries = FenceViewModel.EnumerateSmartQueryEntries(
                SmartQueryKind.ByExtension, filter: ".pdf", days: 7, customScanRoots: [tempDir]);
            Assert.Single(extEntries);

            // Tabbed fence merge, switch, and detach
            var f1 = new FenceViewModel(new FenceModel { Title = "标签1", Items = [new FenceItemModel { Path = rootFile }] }, isLocked: false);
            var m2 = new FenceModel { Title = "标签2", Items = [new FenceItemModel { Path = subFile }] };
            f1.MergeFromFenceModel(m2);
            Assert.True(f1.HasTabs);
            Assert.Equal(2, f1.Tabs.Count);
            Assert.Equal("标签2", f1.Title);

            f1.SelectTab(0);
            Assert.Equal("标签1", f1.Title);

            var detached = f1.DetachTab(1);
            Assert.NotNull(detached);
            Assert.Equal("标签2", detached!.Title);
            Assert.False(f1.HasTabs);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LayoutUndoService_MonitorProfileService_AppFocusMonitor_AndPageCliWork()
    {
        // Undo / Redo stack
        var undo = new LayoutUndoService();
        var cfg = ConfigService.CreateDefaultConfig();
        var initialCount = cfg.Fences.Count;
        undo.PushUndoPoint(cfg, "BeforeAdd");
        cfg.Fences.Add(new FenceModel { Title = "临时栅栏" });

        Assert.True(undo.CanUndo);
        Assert.True(undo.TryUndo(cfg, out var undone, out _));
        Assert.Equal(initialCount, undone!.Fences.Count);
        Assert.True(undo.CanRedo);
        Assert.True(undo.TryRedo(undone, out var redone, out _));
        Assert.Equal(initialCount + 1, redone!.Fences.Count);

        // Monitor profiles
        var fId = cfg.Fences[0].Id;
        cfg.Fences[0].X = 120;
        MonitorProfileService.SaveCurrentTopologyLayout(cfg, "single_1080p");
        cfg.Fences[0].X = 2400;
        MonitorProfileService.SaveCurrentTopologyLayout(cfg, "dual_4k");

        Assert.True(MonitorProfileService.TryApplyTopologyLayout(cfg, "single_1080p", out var applied));
        Assert.True(applied >= 1);
        Assert.Equal(120, cfg.Fences.Single(f => f.Id == fId).X);

        // App focus rules
        var rules = new List<AppFocusRuleModel>
        {
            new() { ProcessName = "obs64.exe", HideAllFences = true, Enabled = true },
            new() { ProcessName = "Code", HideAllFences = false, HighlightFenceTitle = "开发", Enabled = true }
        };
        var obsMatch = AppFocusMonitorService.Evaluate("obs64", rules);
        Assert.True(obsMatch.HideAllFences);
        var codeMatch = AppFocusMonitorService.Evaluate("code.exe", rules);
        Assert.False(codeMatch.HideAllFences);
        Assert.Equal("开发", codeMatch.HighlightFenceTitle);

        // Arrow hotkeys & new CLI commands
        Assert.True(GlobalHotkeyService.IsValidHotkey("Alt+Shift+Right"));
        Assert.True(GlobalHotkeyService.IsValidHotkey("Alt+Shift+Left"));
        Assert.Equal("next-page", CliCommandService.Parse(["next-page"]).RemoteCommand);
        Assert.Equal("undo", CliCommandService.Parse(["undo"]).RemoteCommand);
        Assert.Equal("redo", CliCommandService.Parse(["redo"]).RemoteCommand);
    }
}
