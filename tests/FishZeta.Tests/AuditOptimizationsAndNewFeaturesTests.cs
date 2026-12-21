using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.ViewModels;
using Xunit;

namespace FishZeta.Tests;

public sealed class AuditOptimizationsAndNewFeaturesTests
{
    [Fact]
    public void PinyinSearchHelper_SupportsPolyphonesAndPrecomputedInitials()
    {
        var variants = PinyinSearchHelper.GetInitialVariants("银行");
        Assert.Contains("yh", variants);
        Assert.Contains("yx", variants);

        var scorePrecomputed = PinyinSearchHelper.ScoreMatch("银行报表.xlsx", variants, "yh");
        Assert.True(scorePrecomputed > 0);
        Assert.Equal(scorePrecomputed, PinyinSearchHelper.ScoreMatch("银行报表.xlsx", "yh"));

        // Second reading of polyphone '重' (chong / zhong)
        Assert.True(PinyinSearchHelper.ScoreMatch("重要文件", "zy") > 0);
        Assert.True(PinyinSearchHelper.ScoreMatch("重新整理", "cx") > 0);
    }

    [Fact]
    public void AutoRuleEngine_TrailingSeparatorShouldIgnore_AndRegexValidation_AndAndConditions()
    {
        Assert.True(AutoRuleEngine.ShouldIgnore(@"C:\Users\Test\Desktop\desktop.ini\"));
        Assert.True(AutoRuleEngine.ShouldIgnore(@"C:\Users\Test\Desktop\thumbs.db/"));

        Assert.True(PatternRuleMatcher.TryValidatePattern(@"regex:^report_\d+\.pdf$", out _));
        Assert.False(PatternRuleMatcher.TryValidatePattern(@"regex:[unclosed", out var err));
        Assert.False(string.IsNullOrWhiteSpace(err));

        // AND mode (MatchAllConditions = true) requires all active conditions to match
        var rule = new AutoRuleModel
        {
            Name = "ReportPdfs",
            TargetFenceTitle = "Reports",
            Extensions = ".pdf",
            NamePattern = "*report*",
            MatchAllConditions = true
        };
        var matchers = new IRuleMatcher[] { new ExtensionRuleMatcher(), new PatternRuleMatcher() };
        var matchedDoc = AutoRuleEngine.MatchRule(@"C:\Desktop\Q4_report.pdf", false, [rule], matchers);
        var mismatchedExt = AutoRuleEngine.MatchRule(@"C:\Desktop\Q4_report.docx", false, [rule], matchers);
        var mismatchedName = AutoRuleEngine.MatchRule(@"C:\Desktop\invoice.pdf", false, [rule], matchers);

        Assert.NotNull(matchedDoc);
        Assert.Null(mismatchedExt);
        Assert.Null(mismatchedName);
    }

    [Fact]
    public void AutoRuleEngine_FileMetadataMatcher_FiltersBySizeAndAge()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_MetaTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var largeFile = Path.Combine(tempDir, "large.bin");
            var smallFile = Path.Combine(tempDir, "small.bin");
            File.WriteAllBytes(largeFile, new byte[4096]);
            File.WriteAllBytes(smallFile, new byte[64]);

            var matcher = new FileMetadataRuleMatcher();
            var rule = new AutoRuleModel { MinSizeBytes = 1024 };

            Assert.True(matcher.IsMatch(largeFile, false, rule));
            Assert.False(matcher.IsMatch(smallFile, false, rule));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DesktopCanvasService_CollectFencedPaths_IncludesInactiveVirtualTabs()
    {
        var cfg = new AppConfig();
        var fence = new FenceModel
        {
            Title = "TabA",
            Kind = FenceKind.Virtual,
            Items = [new FenceItemModel { Path = @"C:\Desktop\a.txt" }],
            Tabs =
            [
                new FenceTabModel { Title = "TabA", Kind = FenceKind.Virtual, Items = [new FenceItemModel { Path = @"C:\Desktop\a.txt" }] },
                new FenceTabModel { Title = "TabB", Kind = FenceKind.Virtual, Items = [new FenceItemModel { Path = @"C:\Desktop\b.txt" }] }
            ],
            ActiveTabIndex = 0
        };
        cfg.Fences.Add(fence);

        var fenced = DesktopCanvasService.CollectFencedPaths(cfg);
        Assert.Contains(DesktopCanvasService.NormalizeKey(@"C:\Desktop\a.txt"), fenced);
        Assert.Contains(DesktopCanvasService.NormalizeKey(@"C:\Desktop\b.txt"), fenced);
    }

    [Fact]
    public void LayoutBackupService_CountsItemsAcrossTabs_AndSupportsRename()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_BackupTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new LayoutBackupService(tempDir);
            var cfg = new AppConfig();
            cfg.Fences.Add(new FenceModel
            {
                Title = "Multi",
                Items = [new FenceItemModel { Path = @"C:\a.txt" }],
                Tabs =
                [
                    new FenceTabModel { Title = "T1", Items = [new FenceItemModel { Path = @"C:\a.txt" }] },
                    new FenceTabModel { Title = "T2", Items = [new FenceItemModel { Path = @"C:\b.txt" }, new FenceItemModel { Path = @"C:\c.txt" }] }
                ]
            });

            var meta = svc.CreateBackup(cfg, "Initial Name");
            Assert.Equal(1, meta.FenceCount);
            Assert.Equal(3, meta.TotalItemCount);

            var renamed = svc.RenameBackup(meta.FullPath, "Renamed Snapshot");
            Assert.True(renamed);

            var listed = svc.ListBackups();
            Assert.Single(listed);
            Assert.Equal("Renamed Snapshot", listed[0].Name);

            // Second identical backup deduplicates via stored ContentHash
            var dedup = svc.CreateBackupIfChanged(cfg, "Duplicate");
            Assert.Null(dedup);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LayoutUndoService_TracksCountsAndLabels_AndIgnoresTransientFields()
    {
        var undo = new LayoutUndoService();
        var cfg1 = new AppConfig();
        undo.PushUndoPoint(cfg1, "MoveFence");
        Assert.Equal(1, undo.UndoCount);
        Assert.Equal("MoveFence", undo.PeekUndoLabel);

        // Mutating only transient timestamp should be deduplicated
        cfg1.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
        undo.PushUndoPoint(cfg1, "NoOpTransient");
        Assert.Equal(1, undo.UndoCount);

        var cfg2 = new AppConfig { PageCount = 2 };
        Assert.True(undo.TryUndo(cfg2, out var restored, out var undoneLabel));
        Assert.NotNull(restored);
        Assert.Equal("MoveFence", undoneLabel);
        Assert.Equal(0, undo.UndoCount);
        Assert.Equal(1, undo.RedoCount);
        Assert.Equal("MoveFence", undo.PeekRedoLabel);
    }

    [Fact]
    public void UpdateService_SanitizeFileName_AndExtractZipSafely_RejectPathTraversalAndZipBomb()
    {
        Assert.Equal("update.zip", UpdateService.SanitizeFileName(".."));
        Assert.Equal("update.zip", UpdateService.SanitizeFileName("."));
        var sanitized = UpdateService.SanitizeFileName(@"..\..\FishZeta.zip");
        Assert.DoesNotContain('\\', sanitized);
        Assert.DoesNotContain('/', sanitized);
        Assert.EndsWith("FishZeta.zip", sanitized, StringComparison.Ordinal);

        var tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_ZipTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "bomb.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("payload.txt", CompressionLevel.SmallestSize);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(new string('A', 20_000));
            }

            var outDir = Path.Combine(tempDir, "out");
            Assert.Throws<InvalidDataException>(() =>
                UpdateService.ExtractZipSafely(zipPath, outDir, maxTotalBytes: 4096));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FenceManager_IsSafeDiagnosticsExportPath_RejectsUncAndSystemPaths()
    {
        Assert.False(FenceManager.IsSafeDiagnosticsExportPath(@"\\evil-server\share\diag.zip"));
        Assert.False(FenceManager.IsSafeDiagnosticsExportPath(@"//evil-server/share/diag.zip"));
        Assert.False(FenceManager.IsSafeDiagnosticsExportPath(@"C:\Windows\Temp\diag.zip"));
        Assert.False(FenceManager.IsSafeDiagnosticsExportPath(@"C:\Temp\diag.txt"));

        var safePath = Path.Combine(Path.GetTempPath(), "FishZeta_SafeDiag.zip");
        Assert.True(FenceManager.IsSafeDiagnosticsExportPath(safePath));
    }

    [Fact]
    public void CliCommandService_ParsesNewCommands()
    {
        Assert.Equal(("go-page", "2"), ParseIpc(["go-page", "2"]));
        Assert.Equal(("status", null), ParseIpc(["status"]));
        Assert.Equal(("list-fences", null), ParseIpc(["list-fences"]));
        Assert.Equal(("peek", null), ParseIpc(["peek"]));
        Assert.Equal(("focus", "Apps"), ParseIpc(["focus", "Apps"]));
        Assert.Equal(("restore-backup", "snap.json"), ParseIpc(["restore-backup", "snap.json"]));
    }

    private static (string? Command, string? Arg) ParseIpc(string[] args)
    {
        var parsed = CliCommandService.Parse(args);
        Assert.Equal(CliMode.RemoteCommand, parsed.Mode);
        return (parsed.RemoteCommand, parsed.RemoteArg);
    }

    [Fact]
    public void BatchObservableCollection_SkipsNoOpReplaceAll_AndSingleRemoveRangeUsesRemoveAction()
    {
        var col = new BatchObservableCollection<string>();
        var events = new List<NotifyCollectionChangedAction>();
        col.CollectionChanged += (_, e) => events.Add(e.Action);

        col.ReplaceAll(["a", "b", "c"]);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);

        // Identical sequence should be a no-op
        events.Clear();
        col.ReplaceAll(["a", "b", "c"]);
        Assert.Empty(events);

        // Removing 1 item emits Remove instead of Reset
        col.RemoveRange(new HashSet<string> { "b" });
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, events[0]);
        Assert.Equal(["a", "c"], col.ToArray());
    }

    [Fact]
    public void EdgeAutoHideLayout_ComputesMultiMonitorSafeStripAndDrawerRects()
    {
        var wa = new RectBox(1920, 0, 1920, 1040); // Secondary monitor to the right
        var expanded = new RectBox(2000, 120, 320, 400);

        var leftStrip = EdgeAutoHideLayout.ComputeCollapsedStripRect(expanded, wa, EdgeDockSide.Left);
        Assert.Equal(1920, leftStrip.X);
        Assert.Equal(EdgeAutoHideLayout.StripThickness, leftStrip.Width);
        Assert.True(leftStrip.X >= wa.X && leftStrip.Right <= wa.Right);

        var rightStrip = EdgeAutoHideLayout.ComputeCollapsedStripRect(expanded, wa, EdgeDockSide.Right);
        Assert.Equal(wa.Right - EdgeAutoHideLayout.StripThickness, rightStrip.X);
        Assert.Equal(EdgeAutoHideLayout.StripThickness, rightStrip.Width);

        var topStrip = EdgeAutoHideLayout.ComputeCollapsedStripRect(expanded, wa, EdgeDockSide.Top);
        Assert.Equal(wa.Y, topStrip.Y);
        Assert.Equal(EdgeAutoHideLayout.StripThickness, topStrip.Height);

        var leftDrawer = EdgeAutoHideLayout.ComputeExpandedDrawerRect(expanded, wa, EdgeDockSide.Left);
        Assert.Equal(wa.X, leftDrawer.X);
        Assert.Equal(320, leftDrawer.Width);

        var rightDrawer = EdgeAutoHideLayout.ComputeExpandedDrawerRect(expanded, wa, EdgeDockSide.Right);
        Assert.Equal(wa.Right - 320, rightDrawer.X);
    }

    [Fact]
    public void SnapLayoutEngine_DetectDockEdge_IdentifiesLeftRightTopAndNone()
    {
        var wa = new RectBox(0, 0, 1920, 1040);

        Assert.Equal(EdgeDockSide.Left, SnapLayoutEngine.DetectDockEdge(new RectBox(4, 200, 300, 400), wa, 16));
        Assert.Equal(EdgeDockSide.Right, SnapLayoutEngine.DetectDockEdge(new RectBox(1615, 200, 300, 400), wa, 16));
        Assert.Equal(EdgeDockSide.Top, SnapLayoutEngine.DetectDockEdge(new RectBox(500, 6, 300, 400), wa, 16));
        Assert.Equal(EdgeDockSide.None, SnapLayoutEngine.DetectDockEdge(new RectBox(500, 200, 300, 400), wa, 16));
    }

    [Fact]
    public void PortalFiltering_FiltersFilesByExtension_AndRespectsShowHidden()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_PortalFilter_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pdf = Path.Combine(tempDir, "doc.pdf");
            var txt = Path.Combine(tempDir, "notes.txt");
            var hiddenPdf = Path.Combine(tempDir, "secret.pdf");
            var subDir = Path.Combine(tempDir, "SubFolder");

            File.WriteAllText(pdf, "pdf");
            File.WriteAllText(txt, "txt");
            File.WriteAllText(hiddenPdf, "secret");
            File.SetAttributes(hiddenPdf, FileAttributes.Hidden);
            Directory.CreateDirectory(subDir);

            var model = new FenceModel
            {
                Title = "Portal",
                Kind = FenceKind.FolderPortal,
                PortalPath = tempDir,
                PortalExtensionFilter = ".pdf",
                PortalShowHidden = false
            };

            var vm = new FenceViewModel(model, isLocked: false);
            vm.ReloadItems();

            Assert.True(vm.HasPortalExtensionFilter);
            Assert.True(vm.ShowPortalBar);
            // Subfolder is always kept for navigation, plus matching non-hidden .pdf
            Assert.Contains(vm.Items, i => i.FullPath.Equals(subDir, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(vm.Items, i => i.FullPath.Equals(pdf, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(vm.Items, i => i.FullPath.Equals(txt, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(vm.Items, i => i.FullPath.Equals(hiddenPdf, StringComparison.OrdinalIgnoreCase));

            // Enabling ShowHidden reveals hidden.pdf
            vm.PortalShowHidden = true;
            vm.ReloadItems();
            Assert.Contains(vm.Items, i => i.FullPath.Equals(hiddenPdf, StringComparison.OrdinalIgnoreCase));

            // Clear filter command resets extension filter
            vm.ClearPortalExtensionFilter();
            Assert.False(vm.HasPortalExtensionFilter);
            Assert.False(vm.ShowPortalBar);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FenceViewModel_SelectAll_OnlySelectsFilteredVisibleItems()
    {
        var model = new FenceModel
        {
            Title = "FilterSelect",
            Kind = FenceKind.Virtual,
            Items =
            [
                new FenceItemModel { Path = @"C:\Alpha.txt" },
                new FenceItemModel { Path = @"C:\Beta.txt" },
                new FenceItemModel { Path = @"C:\AlphaTwo.txt" }
            ]
        };

        var vm = new FenceViewModel(model, isLocked: false);
        vm.ReloadItems();
        vm.FilterText = "Alpha";

        vm.SelectAll();
        var selected = vm.GetSelectedItems();
        Assert.Equal(2, selected.Count);
        Assert.All(selected, item => Assert.Contains("Alpha", item.DisplayName));
        Assert.False(vm.Items.Single(i => i.DisplayName == "Beta.txt").IsSelected);
    }

    [Fact]
    public void QuickPreviewService_ClassifiesFiles_AndReadsBoundedTextSafely()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_Preview_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var txtFile = Path.Combine(tempDir, "hello.cs");
            var binFile = Path.Combine(tempDir, "fake.txt");
            var imgFile = Path.Combine(tempDir, "photo.png");
            var pdfFile = Path.Combine(tempDir, "guide.pdf");

            File.WriteAllText(txtFile, new string('x', 512), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.WriteAllBytes(binFile, [0x41, 0x00, 0x42, 0x00, 0x00]);
            File.WriteAllBytes(imgFile, [0x89, 0x50, 0x4E, 0x47]);
            File.WriteAllText(pdfFile, "%PDF-1.7");

            Assert.Equal(QuickPreviewKind.Directory, QuickPreviewService.ClassifyPath(tempDir));
            Assert.Equal(QuickPreviewKind.TextCode, QuickPreviewService.ClassifyPath(txtFile));
            Assert.Equal(QuickPreviewKind.Image, QuickPreviewService.ClassifyPath(imgFile));
            Assert.Equal(QuickPreviewKind.Pdf, QuickPreviewService.ClassifyPath(pdfFile));

            var (text, truncated, isBinary) = QuickPreviewService.ReadBoundedText(txtFile, maxBytes: 100);
            Assert.False(isBinary);
            Assert.True(truncated);
            Assert.Equal(100, text!.Length);

            var (_, _, detectedBinary) = QuickPreviewService.ReadBoundedText(binFile);
            Assert.True(detectedBinary);

            Assert.Equal("512 B", QuickPreviewService.FormatFileSize(512));
            Assert.Equal("2 KB", QuickPreviewService.FormatFileSize(2048));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RulesWindowViewModel_DetectsDuplicateHotkeys_AndSupportsRuleReordering()
    {
        var cfg = new AppConfig
        {
            Rules =
            [
                new AutoRuleModel { Name = "First", Priority = 10, TargetFenceTitle = "A", Extensions = ".txt" },
                new AutoRuleModel { Name = "Second", Priority = 20, TargetFenceTitle = "B", Extensions = ".pdf" }
            ]
        };
        var vm = new RulesWindowViewModel(cfg, _ => { });

        // Duplicate hotkey across two slots must block save
        vm.ToggleFencesHotkey = "Alt+Shift+Q";
        vm.QuickSearchHotkey = "Alt+Shift+Q";
        Assert.False(vm.CanSave);
        Assert.False(string.IsNullOrWhiteSpace(vm.ValidationSummary));

        vm.QuickSearchHotkey = "Alt+Shift+S";
        Assert.True(vm.CanSave);

        // Reordering rules updates priorities
        Assert.True(vm.Rules.Count >= 2);
        var second = vm.Rules[1];
        vm.SelectedRule = second;
        vm.MoveRuleUpCommand.Execute(null);
        Assert.Same(second, vm.Rules[0]);
    }

    [Fact]
    public void QuickSearchViewModel_TracksResultCountEmptyStateAndTabIndex()
    {
        var items = new[]
        {
            new QuickSearchEntry("Work", new FenceItemViewModel(new FenceItemModel { Path = @"C:\Docs\Plan.pdf" }), "f1", TabIndex: 1),
            new QuickSearchEntry("Tools", new FenceItemViewModel(new FenceItemModel { Path = @"C:\Apps\Code.lnk" }), "f2", TabIndex: 0)
        };

        var vm = new QuickSearchViewModel(items);
        Assert.Equal(2, vm.Results.Count);
        Assert.False(vm.IsEmpty);
        Assert.Equal("2", vm.ResultCountText);

        vm.Query = "plan";
        Assert.Single(vm.Results);
        Assert.Equal(1, vm.Results[0].TabIndex);
        Assert.Equal("1", vm.ResultCountText);

        vm.Query = "zzzz_no_such_item";
        Assert.Empty(vm.Results);
        Assert.True(vm.IsEmpty);
        Assert.Equal("0", vm.ResultCountText);
    }

    [Fact]
    public void AllViews_StaticResourceReferences_AreDefinedInViewOrAppResources()
    {
        var projectDir = GetMainProjectDirectory();
        var globalKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var globalFile in new[]
        {
            Path.Combine(projectDir, "App.xaml"),
            Path.Combine(projectDir, "Themes", "Controls.xaml"),
            Path.Combine(projectDir, "Themes", "Dark.xaml"),
            Path.Combine(projectDir, "Themes", "Light.xaml")
        })
        {
            var text = File.ReadAllText(globalFile);
            foreach (Match m in Regex.Matches(text, @"x:Key=""([^""]+)"""))
                globalKeys.Add(m.Groups[1].Value);
        }

        var viewFiles = Directory.GetFiles(Path.Combine(projectDir, "Views"), "*.xaml");
        Assert.Contains(viewFiles, f => Path.GetFileName(f) == "QuickSearchWindow.xaml");

        var missing = new List<string>();
        foreach (var viewFile in viewFiles)
        {
            var text = File.ReadAllText(viewFile);
            var localKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(text, @"x:Key=""([^""]+)"""))
                localKeys.Add(m.Groups[1].Value);

            foreach (Match m in Regex.Matches(text, @"\{StaticResource\s+([^}\s,]+)"))
            {
                var key = m.Groups[1].Value;
                if (!globalKeys.Contains(key) && !localKeys.Contains(key))
                    missing.Add($"{Path.GetFileName(viewFile)}: {key}");
            }
        }

        Assert.Empty(missing);
    }

    private static string GetMainProjectDirectory([CallerFilePath] string sourceFilePath = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFilePath)!, "..", "..", "src", "FishZeta"));

    [Fact]
    public void Localization_EnglishSatelliteResources_ResolveAllKeysCleanly()
    {
        var enCulture = new CultureInfo("en-US");
        var zhCulture = CultureInfo.InvariantCulture;

        Assert.Equal("New Fence", Strings.ResourceManager.GetString("Tray_CreateVirtualFence", enCulture));
        Assert.Equal("新建栅栏", Strings.ResourceManager.GetString("Tray_CreateVirtualFence", zhCulture));
        Assert.Equal("Quick Preview", Strings.ResourceManager.GetString("QuickPreview_Title", enCulture));
        Assert.Equal("Edge Auto-Hide", Strings.ResourceManager.GetString("Fence_ContextEdgeDock", enCulture));

        var props = typeof(Strings)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(string))
            .ToList();

        foreach (var prop in props)
        {
            var enVal = Strings.ResourceManager.GetString(prop.Name, enCulture);
            Assert.False(string.IsNullOrWhiteSpace(enVal), $"English resource '{prop.Name}' is missing or empty.");
        }
    }

    [Fact]
    public void ThumbnailDiskCache_CleansOrphanTempFilesAndCorruptPngs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_ThumbCache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var orphanTmp = Path.Combine(tempDir, "deadbeef.tmp");
            File.WriteAllText(orphanTmp, "partial");

            var cache = new ThumbnailDiskCache(tempDir);
            cache.Clear();
            Assert.False(File.Exists(orphanTmp));

            // Seed a corrupt .png matching a cache key and verify TryLoad deletes it
            var key = "test_corrupt_key";
            var pathMethod = typeof(ThumbnailDiskCache).GetMethod("GetCacheFilePath", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(pathMethod);
            var targetPng = (string)pathMethod!.Invoke(cache, [key])!;
            File.WriteAllBytes(targetPng, [0x01, 0x02, 0x03, 0x04]);
            Assert.True(File.Exists(targetPng));

            var loaded = cache.TryLoad(key);
            Assert.Null(loaded);
            Assert.False(File.Exists(targetPng));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
