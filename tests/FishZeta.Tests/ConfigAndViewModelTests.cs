using System.IO;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using FishZeta.ViewModels;
using Xunit;

namespace FishZeta.Tests;

public sealed class ConfigAndViewModelTests
{
    [Fact]
    public void ConfigService_RoundTripsConfigAndRecoversFromCorruption()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"fishzeta_test_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new ConfigService(tempFile);
            var original = ConfigService.CreateDefaultConfig();
            original.IsLocked = true;
            original.GridSnapSize = 16;
            original.TakeOverDesktopIcons = true;
            original.HideFencedNativeIcons = true;
            original.DesktopRightClickMode = DesktopRightClickMode.DirectNativeMenu;
            original.DesktopIconPositions[@"C:\Users\Test\Desktop\Notes.txt"] = new DesktopIconPos { X = 104, Y = 112 };
            original.NativeHiddenAttributes[@"C:\Users\Test\Desktop\App.lnk"] = (int)FileAttributes.Archive;
            original.NativeIconPositions[@"C:\Users\Test\Desktop\App.lnk"] = new DesktopIconPos { X = 320, Y = 480 };
            original.Fences.Add(new FenceModel
            {
                Title = "项目门户",
                Kind = FenceKind.FolderPortal,
                PortalPath = @"C:\Projects",
                IsRolledUp = true,
                ExpandedHeight = 300,
                TextHex = "#ECFEFF",
                BorderHex = "#4522D3EE",
                EnableBlur = true,
                ViewMode = FenceViewMode.List,
                CenterIconsHorizontally = true
            });

            svc.Save(original);
            var loaded = svc.Load();

            Assert.True(loaded.IsLocked);
            Assert.Equal(16, loaded.GridSnapSize);
            Assert.True(loaded.TakeOverDesktopIcons);
            Assert.True(loaded.HideFencedNativeIcons);
            Assert.Equal(DesktopRightClickMode.DirectNativeMenu, loaded.DesktopRightClickMode);
            Assert.Equal(104, loaded.DesktopIconPositions[@"C:\Users\Test\Desktop\Notes.txt"].X);
            Assert.Equal((int)FileAttributes.Archive, loaded.NativeHiddenAttributes[@"C:\Users\Test\Desktop\App.lnk"]);
            Assert.Equal(320, loaded.NativeIconPositions[@"C:\Users\Test\Desktop\App.lnk"].X);
            Assert.Equal(480, loaded.NativeIconPositions[@"C:\Users\Test\Desktop\App.lnk"].Y);
            Assert.Equal(original.Fences.Count, loaded.Fences.Count);
            Assert.Contains(loaded.Fences, f =>
                f.Kind == FenceKind.FolderPortal &&
                f.PortalPath == @"C:\Projects" &&
                f.IsRolledUp &&
                f.TextHex == "#ECFEFF" &&
                f.ViewMode == FenceViewMode.List &&
                f.CenterIconsHorizontally);
            Assert.Equal(FenceViewMode.Icon, loaded.Fences[0].ViewMode);
            Assert.False(loaded.Fences[0].CenterIconsHorizontally);

            File.WriteAllText(tempFile, """{"Version":5,"Fences":[{"Title":"LegacyFence"}]}""");
            var legacyLoaded = svc.Load();
            Assert.Single(legacyLoaded.Fences);
            Assert.Equal(FenceViewMode.Icon, legacyLoaded.Fences[0].ViewMode);
            Assert.False(legacyLoaded.Fences[0].CenterIconsHorizontally);

            File.WriteAllText(tempFile, """{"Version":1,"TakeOverDesktopIcons":true}""");
            var migratedFromV1 = svc.Load();
            Assert.Equal(5, migratedFromV1.Version);
            Assert.False(migratedFromV1.TakeOverDesktopIcons);
            Assert.True(migratedFromV1.HideFencedNativeIcons);

            File.WriteAllText(tempFile, """{"Version":4,"TakeOverDesktopIcons":true}""");
            var migratedFromV4 = svc.Load();
            Assert.Equal(5, migratedFromV4.Version);
            Assert.False(migratedFromV4.TakeOverDesktopIcons);
            Assert.True(migratedFromV4.HideFencedNativeIcons);

            File.WriteAllText(tempFile, "{ invalid json !!!");
            var fallback = svc.Load();
            Assert.NotEmpty(fallback.Fences);
            Assert.NotEmpty(fallback.Rules);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void FenceViewModel_RollUpSortingReorderMultiSelectAndPruneWork()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_vm_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fileB = Path.Combine(tempDir, "beta.txt");
            var fileA = Path.Combine(tempDir, "alpha.pdf");
            var fileMissing = Path.Combine(tempDir, "deleted.lnk");
            var thisPcUri = $"{SystemShellIcons.ShellPrefix}{SystemShellIcons.ThisPcClsid}";
            File.WriteAllText(fileB, "b");
            File.WriteAllText(fileA, "a");

            var model = new FenceModel
            {
                Title = "测试栅栏",
                Kind = FenceKind.Virtual,
                Width = 320,
                Height = 260,
                ExpandedHeight = 260
            };

            var vm = new FenceViewModel(model, isLocked: false);

            vm.ToggleRollUp();
            Assert.True(vm.IsRolledUp);
            Assert.Equal(FenceViewModel.HeaderHeight, vm.Height);
            vm.ToggleRollUp();
            Assert.False(vm.IsRolledUp);
            Assert.Equal(260, vm.Height);

            var added = vm.AddPaths([fileB, fileA, fileB.ToUpperInvariant(), fileMissing, thisPcUri]);
            Assert.Equal(4, added);
            Assert.Equal(4, vm.Items.Count);

            // Adding to fence MUST NOT move or touch original files on disk
            Assert.True(File.Exists(fileB));
            Assert.True(File.Exists(fileA));

            // Virtual shell item resolves display name & Exists == true
            var thisPc = vm.Items.Single(i => i.IsShellVirtual);
            Assert.Equal("此电脑", thisPc.DisplayName);
            Assert.True(thisPc.Exists);

            // Sort by NameAsc
            vm.SortMode = FenceSortMode.NameAsc;
            Assert.Equal("alpha.pdf", vm.Items[0].DisplayName);

            // Manual drag reorder switches back to Manual
            Assert.True(vm.ReorderItem(vm.Items[1], vm.Items[0]));
            Assert.Equal(FenceSortMode.Manual, vm.SortMode);

            // Multi-select
            vm.SelectSingle(vm.Items[0]);
            vm.SelectRangeTo(vm.Items[2]);
            Assert.Equal(3, vm.GetSelectedItems().Count);
            vm.ToggleSelection(vm.Items[1]);
            Assert.Equal(2, vm.GetSelectedItems().Count);

            // Prune broken items removes deleted.lnk only, keeps valid files and shell virtual icons
            var pruned = vm.PruneBrokenItems();
            Assert.Equal(1, pruned);
            Assert.Equal(3, vm.Items.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FenceViewModel_PruneBrokenItems_DetectsFileDeletedAfterLoad()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_prune_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var transientFile = Path.Combine(tempDir, "ephemeral.txt");
            var persistentFile = Path.Combine(tempDir, "keep.txt");
            File.WriteAllText(transientFile, "temp");
            File.WriteAllText(persistentFile, "keep");

            var vm = new FenceViewModel(new FenceModel { Title = "清理测试" }, isLocked: false);
            vm.AddPaths([transientFile, persistentFile]);
            Assert.True(vm.Items[0].Exists);

            File.Delete(transientFile);
            var pruned = vm.PruneBrokenItems();

            Assert.Equal(1, pruned);
            Assert.Single(vm.Items);
            Assert.Equal(persistentFile, vm.Items[0].FullPath);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ShellIconService_ExtractsAndCachesPngThumbnail_AndSkipsNonThumbnailExtensions()
    {
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\photo.png"));
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\clip.mp4"));
        Assert.True(ShellIconService.MayHaveThumbnail(@"C:\test\spec.pdf"));
        Assert.False(ShellIconService.MayHaveThumbnail(@"C:\test\app.exe"));
        Assert.False(ShellIconService.MayHaveThumbnail(@"C:\test\shortcut.lnk"));
        Assert.False(ShellIconService.MayHaveThumbnail(@"C:\test\desktop.ini"));
        Assert.False(ShellIconService.MayHaveThumbnail($"{SystemShellIcons.ShellPrefix}{SystemShellIcons.ThisPcClsid}"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_thumb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pngPath = Path.Combine(tempDir, "sample.png");
            using (var bmp = new System.Drawing.Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Transparent);
                    using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(220, 37, 99, 235));
                    g.FillRectangle(brush, 8, 8, 48, 48);
                }
                bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
            }

            var pngTicks = File.GetLastWriteTimeUtc(pngPath).Ticks;
            var pngTcs = new TaskCompletionSource<System.Windows.Media.ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ShellIconService.QueueThumbnail(pngPath, preferJumbo: false, pngTicks, img => pngTcs.TrySetResult(img));

            var thumb = await pngTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(thumb);
            Assert.True(thumb!.IsFrozen);

            Assert.True(ShellIconService.TryGetCachedThumbnail(pngPath, preferJumbo: false, pngTicks, out var cachedThumb, out var pngNoThumb));
            Assert.False(pngNoThumb);
            Assert.Same(thumb, cachedThumb);

            var txtPath = Path.Combine(tempDir, "plain.txt");
            File.WriteAllText(txtPath, "hello");
            var txtTicks = File.GetLastWriteTimeUtc(txtPath).Ticks;
            var txtTcs = new TaskCompletionSource<System.Windows.Media.ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ShellIconService.QueueThumbnail(txtPath, preferJumbo: false, txtTicks, img => txtTcs.TrySetResult(img));

            var txtThumb = await txtTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(txtThumb);

            Assert.True(ShellIconService.TryGetCachedThumbnail(txtPath, preferJumbo: false, txtTicks, out var cachedTxt, out var txtNoThumb));
            Assert.True(txtNoThumb);
            Assert.Null(cachedTxt);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigService_Normalize_EnforcesCaseInsensitiveDictionariesAndClearsRuntimeHiddenState()
    {
        var cfg = new AppConfig
        {
            Version = 3,
            TakeOverDesktopIcons = true,
            HideFencedNativeIcons = false,
            DesktopIconPositions = new Dictionary<string, DesktopIconPos>(StringComparer.Ordinal)
            {
                [@"C:\Desktop\File.txt"] = new() { X = 16, Y = 16 }
            },
            NativeHiddenAttributes = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [@"C:\Desktop\File.txt"] = 32
            },
            NativeIconPositions = new Dictionary<string, DesktopIconPos>(StringComparer.Ordinal)
            {
                [@"C:\Desktop\File.txt"] = new() { X = 100, Y = 200 }
            },
            Fences =
            [
                new FenceModel
                {
                    Title = "Test",
                    TextHex = "",
                    BorderHex = "",
                    ViewMode = (FenceViewMode)99,
                    Items =
                    [
                        new FenceItemModel { Path = "" },
                        new FenceItemModel { Path = @"C:\Desktop\File.txt" }
                    ]
                }
            ]
        };

        var normalized = ConfigService.Normalize(cfg, clearRuntimeHiddenState: true);

        Assert.Equal(5, normalized.Version);
        Assert.False(normalized.TakeOverDesktopIcons);
        Assert.True(normalized.HideFencedNativeIcons);
        Assert.True(normalized.DesktopIconPositions.ContainsKey(@"c:\desktop\file.txt"));
        Assert.Empty(normalized.NativeHiddenAttributes);
        Assert.Empty(normalized.NativeIconPositions);
        Assert.Single(normalized.Fences[0].Items);
        Assert.False(string.IsNullOrWhiteSpace(normalized.Fences[0].TextHex));
        Assert.False(string.IsNullOrWhiteSpace(normalized.Fences[0].BorderHex));
        Assert.Equal(FenceViewMode.Icon, normalized.Fences[0].ViewMode);
    }

    [Fact]
    public void FenceViewModel_ViewMode_UpdatesStateListIconSizeAndApplySettings()
    {
        var model = new FenceModel
        {
            Title = "ViewModeTest",
            Kind = FenceKind.Virtual
        };

        var vm = new FenceViewModel(model, isLocked: false);
        Assert.Equal(FenceViewMode.Icon, vm.ViewMode);
        Assert.False(vm.IsListView);
        Assert.Equal(20, vm.ListIconSize);

        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        vm.ViewMode = FenceViewMode.List;
        Assert.Equal(FenceViewMode.List, model.ViewMode);
        Assert.True(vm.IsListView);
        Assert.Contains(nameof(FenceViewModel.ViewMode), changedProps);
        Assert.Contains(nameof(FenceViewModel.IsListView), changedProps);

        changedProps.Clear();
        vm.IconSize = 28;
        Assert.Equal(16, vm.ListIconSize);
        Assert.Contains(nameof(FenceViewModel.ListIconSize), changedProps);

        vm.IconSize = 64;
        Assert.Equal(27, vm.ListIconSize);

        changedProps.Clear();
        vm.ApplySettings(
            "Updated",
            "#1B2028",
            "#252C38",
            "#F1F5F9",
            "#40FFFFFF",
            0.8,
            true,
            48,
            null,
            FenceViewMode.Icon);

        Assert.Equal(FenceViewMode.Icon, vm.ViewMode);
        Assert.False(vm.IsListView);
        Assert.Equal(20, vm.ListIconSize);
        Assert.Contains(nameof(FenceViewModel.ViewMode), changedProps);
        Assert.Contains(nameof(FenceViewModel.IsListView), changedProps);
        Assert.Contains(nameof(FenceViewModel.ListIconSize), changedProps);
    }

    [Fact]
    public void FenceViewModel_ReorderItem_HandlesBlankPathDirtyModelItems()
    {
        var model = new FenceModel
        {
            Title = "DirtyTest",
            Kind = FenceKind.Virtual,
            Items =
            [
                new FenceItemModel { Path = "" },
                new FenceItemModel { Path = @"C:\Test\First.txt" },
                new FenceItemModel { Path = "   " },
                new FenceItemModel { Path = @"C:\Test\Second.txt" }
            ]
        };

        var vm = new FenceViewModel(model, isLocked: false);
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(2, model.Items.Count);

        Assert.True(vm.ReorderItem(vm.Items[1], vm.Items[0]));
        Assert.Equal(@"C:\Test\Second.txt", vm.Items[0].FullPath);
        Assert.Equal(@"C:\Test\Second.txt", model.Items[0].Path);
        Assert.Equal(@"C:\Test\First.txt", model.Items[1].Path);
    }

    [Fact]
    public void FenceViewModel_FilterText_FiltersItemsAndSupportsCustomDisplayName()
    {
        var model = new FenceModel
        {
            Title = "FilterTest",
            Kind = FenceKind.Virtual,
            Items =
            [
                new FenceItemModel { Path = @"C:\Test\Report.pdf" },
                new FenceItemModel { Path = @"C:\Test\Notes.txt" }
            ]
        };

        var vm = new FenceViewModel(model, isLocked: false);
        vm.RenameItemDisplayName(vm.Items[0], "年度报告");
        Assert.Equal("年度报告", vm.Items[0].DisplayName);

        vm.FilterText = "年度";
        Assert.True(vm.HasFilter);
        var filtered = vm.ItemsView.Cast<FenceItemViewModel>().ToList();
        Assert.Single(filtered);
        Assert.Equal(@"C:\Test\Report.pdf", filtered[0].FullPath);

        vm.FilterText = string.Empty;
        Assert.False(vm.HasFilter);
        Assert.Equal(2, vm.ItemsView.Cast<FenceItemViewModel>().Count());
    }

    [Fact]
    public void FenceViewModel_ReloadItems_ReusesExistingViewModelInstances()
    {
        var model = new FenceModel
        {
            Title = "ReuseTest",
            Kind = FenceKind.Virtual,
            Items =
            [
                new FenceItemModel { Path = @"C:\Test\A.txt" },
                new FenceItemModel { Path = @"C:\Test\B.txt" }
            ]
        };

        var vm = new FenceViewModel(model, isLocked: false);
        var originalA = vm.Items[0];
        var originalB = vm.Items[1];

        model.Items.Add(new FenceItemModel { Path = @"C:\Test\C.txt" });
        vm.ReloadItems();

        Assert.Equal(3, vm.Items.Count);
        Assert.Same(originalA, vm.Items[0]);
        Assert.Same(originalB, vm.Items[1]);
    }

    [Fact]
    public void FileOperationHelper_IsSameOrSubPath_DetectsCircularDirectoryCopy()
    {
        Assert.True(FileOperationHelper.IsSameOrSubPath(@"C:\Work\Parent", @"C:\Work\Parent"));
        Assert.True(FileOperationHelper.IsSameOrSubPath(@"C:\Work\Parent\", @"c:\work\parent\Sub\Deep"));
        Assert.False(FileOperationHelper.IsSameOrSubPath(@"C:\Work\Parent", @"C:\Work\ParentSibling"));
        Assert.False(FileOperationHelper.IsSameOrSubPath(@"C:\Work\Parent", @"D:\Work\Parent\Sub"));
    }

    [Fact]
    public void FenceSettings_CenterIconsHorizontally_AppliesAndSyncsViaAppearance()
    {
        var primary = new FenceViewModel(new FenceModel { Title = "Primary", CenterIconsHorizontally = true }, isLocked: false);
        var secondary = new FenceViewModel(new FenceModel { Title = "Secondary", CenterIconsHorizontally = false }, isLocked: false);

        var dialogVm = new FenceSettingsDialogViewModel(primary);
        Assert.True(dialogVm.CenterIconsHorizontally);

        dialogVm.CenterIconsHorizontally = false;
        primary.ApplySettings(
            dialogVm.Title,
            dialogVm.BackgroundHex,
            dialogVm.HeaderHex,
            dialogVm.TextHex,
            dialogVm.BorderHex,
            dialogVm.Opacity,
            dialogVm.EnableBlur,
            dialogVm.IconSize,
            dialogVm.PortalPath,
            dialogVm.ViewMode,
            dialogVm.CornerStyle,
            dialogVm.CenterIconsHorizontally);
        Assert.False(primary.CenterIconsHorizontally);

        secondary.ApplyAppearance(
            dialogVm.BackgroundHex,
            dialogVm.HeaderHex,
            dialogVm.TextHex,
            dialogVm.BorderHex,
            dialogVm.Opacity,
            dialogVm.EnableBlur,
            dialogVm.CornerStyle,
            centerIconsHorizontally: true);
        Assert.True(secondary.CenterIconsHorizontally);
    }

    [Fact]
    public void FenceCornerStyle_MapsToExpectedOuterAndPreviewCornerRadii()
    {
        var vm = new FenceViewModel(new FenceModel { CornerStyle = FenceCornerStyle.Round }, isLocked: false);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal(8.0, vm.OuterCornerRadiusValue);
        Assert.Equal(new System.Windows.CornerRadius(8), vm.OuterCornerRadius);

        vm.CornerStyle = FenceCornerStyle.RoundSmall;
        Assert.Equal(4.0, vm.OuterCornerRadiusValue);
        Assert.Equal(new System.Windows.CornerRadius(4), vm.OuterCornerRadius);
        Assert.Contains(nameof(FenceViewModel.OuterCornerRadiusValue), changed);
        Assert.Contains(nameof(FenceViewModel.OuterCornerRadius), changed);

        changed.Clear();
        vm.ApplyAppearance(
            vm.Model.BackgroundHex,
            vm.Model.HeaderHex,
            vm.Model.TextHex,
            vm.Model.BorderHex,
            vm.FenceOpacity,
            vm.EnableBlur,
            FenceCornerStyle.DoNotRound);
        Assert.Equal(0.0, vm.OuterCornerRadiusValue);
        Assert.Equal(new System.Windows.CornerRadius(0), vm.OuterCornerRadius);
        Assert.Contains(nameof(FenceViewModel.OuterCornerRadiusValue), changed);
        Assert.Contains(nameof(FenceViewModel.OuterCornerRadius), changed);

        var dialogVm = new FenceSettingsDialogViewModel(vm);
        Assert.Equal(new System.Windows.CornerRadius(0), dialogVm.PreviewOuterCornerRadius);
        Assert.Equal(new System.Windows.CornerRadius(0, 0, 0, 0), dialogVm.PreviewHeaderCornerRadius);
        Assert.Equal(new System.Windows.CornerRadius(0, 0, 0, 0), dialogVm.PreviewBodyCornerRadius);

        dialogVm.CornerStyle = FenceCornerStyle.RoundSmall;
        Assert.Equal(new System.Windows.CornerRadius(4), dialogVm.PreviewOuterCornerRadius);
        Assert.Equal(new System.Windows.CornerRadius(3, 3, 0, 0), dialogVm.PreviewHeaderCornerRadius);
        Assert.Equal(new System.Windows.CornerRadius(0, 0, 3, 3), dialogVm.PreviewBodyCornerRadius);

        dialogVm.CornerStyle = FenceCornerStyle.Round;
        Assert.Equal(new System.Windows.CornerRadius(8), dialogVm.PreviewOuterCornerRadius);
        Assert.Equal(new System.Windows.CornerRadius(7, 7, 0, 0), dialogVm.PreviewHeaderCornerRadius);
        Assert.Equal(new System.Windows.CornerRadius(0, 0, 7, 7), dialogVm.PreviewBodyCornerRadius);
    }
}
