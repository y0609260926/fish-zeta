using System.IO;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using FishZeta.ViewModels;
using Xunit;

namespace FishZeta.Tests;

public sealed class CanvasAndBackupTests
{
    [Fact]
    public void DesktopCanvasService_ExcludesFencedItemsWithoutMovingFilesOnDisk()
    {
        var tempDesktop = Path.Combine(Path.GetTempPath(), $"fishzeta_desk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDesktop);
        try
        {
            var file1 = Path.Combine(tempDesktop, "Report.docx");
            var file2 = Path.Combine(tempDesktop, "Notes.txt");
            var thisPc = $"{SystemShellIcons.ShellPrefix}{SystemShellIcons.ThisPcClsid}";
            File.WriteAllText(file1, "content-1");
            File.WriteAllText(file2, "content-2");

            var config = ConfigService.CreateDefaultConfig();
            var fenceVm = new FenceViewModel(config.Fences[0], isLocked: false);

            // Dragging Report.docx and This PC into fence leaves Report.docx untouched on disk
            fenceVm.AddPaths([file1, thisPc]);
            Assert.True(File.Exists(file1));

            // Desktop canvas excludes fenced items so there are ZERO duplicates
            var allDesktop = new[] { thisPc, file1, file2 };
            var uncategorized = DesktopCanvasService.FilterUncategorized(allDesktop, config);
            Assert.Single(uncategorized);
            Assert.Equal(file2, uncategorized[0]);

            // Removing Report.docx from fence makes it immediately reappear on desktop canvas
            fenceVm.RemoveItem(fenceVm.Items.Single(i => i.FullPath == file1));
            Assert.True(File.Exists(file1));
            var afterRemove = DesktopCanvasService.FilterUncategorized(allDesktop, config);
            Assert.Equal(2, afterRemove.Count);
            Assert.Contains(file1, afterRemove);
            Assert.Contains(file2, afterRemove);
        }
        finally
        {
            if (Directory.Exists(tempDesktop))
                Directory.Delete(tempDesktop, recursive: true);
        }
    }

    [Fact]
    public void DesktopCanvasService_AssignsNonOverlappingGridSlotsAndSnaps()
    {
        var positions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Desktop\Fixed.txt"] = new() { X = 16, Y = 16 }
        };

        var paths = new List<string>
        {
            @"C:\Desktop\Fixed.txt",
            @"C:\Desktop\New1.txt",
            @"C:\Desktop\New2.txt"
        };

        var wa = new RectBox(0, 0, 1920, 1040);
        DesktopCanvasService.EnsureGridPositions(paths, positions, wa);

        Assert.Equal(16, positions[@"C:\Desktop\Fixed.txt"].X);
        Assert.Equal(16, positions[@"C:\Desktop\Fixed.txt"].Y);

        // New1 and New2 should not collide with Fixed or each other
        var coords = paths.Select(p => (positions[p].X, positions[p].Y)).ToHashSet();
        Assert.Equal(3, coords.Count);

        var snapped = DesktopCanvasService.SnapToGrid(110, 120, wa);
        Assert.Equal(16 + DesktopCanvasService.DefaultCellWidth, snapped.X);
        Assert.Equal(16 + DesktopCanvasService.DefaultCellHeight, snapped.Y);
    }

    [Fact]
    public void LayoutBackupService_CreatesListsRestoresExportsAndImportsSnapshots()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fishzeta_bak_{Guid.NewGuid():N}");
        var backupDir = Path.Combine(root, "Backups");
        var exportFile = Path.Combine(root, "export.json");

        try
        {
            var svc = new LayoutBackupService(backupDir);
            var cfg = ConfigService.CreateDefaultConfig();
            cfg.Fences[0].Title = "自定义快照栅栏";
            cfg.Fences[0].BackgroundHex = "#13262A";

            var meta = svc.CreateBackup(cfg, "工作模式布局");
            Assert.True(File.Exists(meta.FullPath));
            Assert.Equal("工作模式布局", meta.Name);
            Assert.Equal(cfg.Fences.Count, meta.FenceCount);

            var listed = svc.ListBackups();
            Assert.Single(listed);

            var restored = svc.LoadBackupConfig(meta.FullPath);
            Assert.NotNull(restored);
            Assert.Equal("自定义快照栅栏", restored!.Fences[0].Title);
            Assert.Equal("#13262A", restored.Fences[0].BackgroundHex);

            svc.ExportToFile(cfg, exportFile, "迁移导出");
            var imported = svc.ImportFromFile(exportFile);
            Assert.NotNull(imported);
            Assert.Equal("自定义快照栅栏", imported!.Fences[0].Title);

            svc.DeleteBackup(meta.FullPath);
            Assert.Empty(svc.ListBackups());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LayoutBackupService_CreateBackupIfChanged_DeduplicatesIdenticalConfig()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fishzeta_dedup_{Guid.NewGuid():N}");
        var backupDir = Path.Combine(root, "Backups");
        try
        {
            var svc = new LayoutBackupService(backupDir);
            var cfg = ConfigService.CreateDefaultConfig();

            var hash1 = LayoutBackupService.ComputeConfigHash(cfg);
            var hash2 = LayoutBackupService.ComputeConfigHash(cfg);
            Assert.Equal(hash1, hash2);

            var first = svc.CreateBackupIfChanged(cfg, "首次自动快照");
            Assert.NotNull(first);
            Assert.Single(svc.ListBackups());

            var duplicate = svc.CreateBackupIfChanged(cfg, "重复自动快照");
            Assert.Null(duplicate);
            Assert.Single(svc.ListBackups());

            cfg.Fences[0].Title = "已修改标题";
            var changed = svc.CreateBackupIfChanged(cfg, "变更后快照");
            Assert.NotNull(changed);
            Assert.Equal(2, svc.ListBackups().Count);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LayoutBackupService_LoadBackupConfig_ReturnsNullOnCorruptedJsonAndStripsHiddenState()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fishzeta_bak_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var svc = new LayoutBackupService(root);
            var corruptFile = Path.Combine(root, "corrupt.json");
            File.WriteAllText(corruptFile, "{ invalid json !!!");
            Assert.Null(svc.LoadBackupConfig(corruptFile));

            var validFile = Path.Combine(root, "valid.json");
            var cfg = ConfigService.CreateDefaultConfig();
            cfg.NativeHiddenAttributes[@"C:\Desktop\Secret.txt"] = 32;
            cfg.NativeIconPositions[@"C:\Desktop\Secret.txt"] = new DesktopIconPos { X = 120, Y = 240 };
            svc.ExportToFile(cfg, validFile, "Exported");

            var loaded = svc.LoadBackupConfig(validFile);
            Assert.NotNull(loaded);
            Assert.Empty(loaded!.NativeHiddenAttributes);
            Assert.Empty(loaded.NativeIconPositions);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DesktopLayoutSnapshotService_SavesAndRestoresNativeDesktopPositions()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fishzeta_snap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var snapshotPath = Path.Combine(root, "desktop-positions.json");
            var provider = new StubPositionProvider();
            provider.Live[@"C:\Desktop\A.lnk"] = new DesktopIconPos { X = 100, Y = 200 };
            provider.Live[@"C:\Desktop\B.lnk"] = new DesktopIconPos { X = 300, Y = 400 };

            var svc = new DesktopLayoutSnapshotService(provider, snapshotPath);
            Assert.False(svc.HasSavedLayout());

            var savedCount = svc.SaveCurrentLayout();
            Assert.Equal(2, savedCount);
            Assert.True(svc.HasSavedLayout());

            // Simulate Explorer scrambling desktop icons to top-left
            provider.Live[@"C:\Desktop\A.lnk"] = new DesktopIconPos { X = 0, Y = 0 };
            provider.Live[@"C:\Desktop\B.lnk"] = new DesktopIconPos { X = 0, Y = 88 };

            var (applied, saved) = svc.RestoreSavedLayout();
            Assert.Equal(2, saved);
            Assert.Equal(2, applied);
            Assert.Equal(100, provider.Live[@"C:\Desktop\A.lnk"].X);
            Assert.Equal(200, provider.Live[@"C:\Desktop\A.lnk"].Y);
            Assert.Equal(300, provider.Live[@"C:\Desktop\B.lnk"].X);
            Assert.Equal(400, provider.Live[@"C:\Desktop\B.lnk"].Y);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DesktopCanvasService_ImportNativePositions_ScalesOffsetsClampsAndPreservesExisting()
    {
        var native = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Desktop\A.txt"] = new() { X = 150, Y = 300 },
            [@"C:\Desktop\Existing.txt"] = new() { X = 900, Y = 900 },
            [@"C:\Desktop\Outside.txt"] = new() { X = 5000, Y = 5000 }
        };

        var target = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Desktop\Existing.txt"] = new() { X = 42, Y = 84 }
        };

        var bounds = new RectBox(0, 0, 1280, 720);
        var imported = DesktopCanvasService.ImportNativePositions(
            native,
            target,
            bounds,
            dpiScaleX: 1.5,
            dpiScaleY: 1.5,
            originOffsetPxX: 15,
            originOffsetPxY: 30,
            overwriteExisting: false);

        Assert.Equal(2, imported);
        Assert.Equal(110, target[@"C:\Desktop\A.txt"].X);
        Assert.Equal(220, target[@"C:\Desktop\A.txt"].Y);
        Assert.Equal(42, target[@"C:\Desktop\Existing.txt"].X);
        Assert.Equal(84, target[@"C:\Desktop\Existing.txt"].Y);
        Assert.Equal(1280 - DesktopCanvasService.DefaultCellWidth, target[@"C:\Desktop\Outside.txt"].X);
        Assert.Equal(720 - DesktopCanvasService.DefaultCellHeight, target[@"C:\Desktop\Outside.txt"].Y);

        var overwritten = DesktopCanvasService.ImportNativePositions(
            native,
            target,
            bounds,
            dpiScaleX: 1.0,
            dpiScaleY: 1.0,
            overwriteExisting: true);
        Assert.Equal(3, overwritten);
        Assert.Equal(900, target[@"C:\Desktop\Existing.txt"].X);
    }

    [Fact]
    public void DesktopCanvasService_MigrateIconPosition_MovesKeyToRenamedPath()
    {
        var map = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Desktop\old.txt"] = new() { X = 120, Y = 240 }
        };

        Assert.True(DesktopCanvasService.MigrateIconPosition(map, @"C:\Desktop\old.txt", @"C:\Desktop\new.txt"));
        Assert.False(map.ContainsKey(@"C:\Desktop\old.txt"));
        Assert.Equal(120, map[@"C:\Desktop\new.txt"].X);
        Assert.Equal(240, map[@"C:\Desktop\new.txt"].Y);
        Assert.False(DesktopCanvasService.MigrateIconPosition(map, @"C:\Desktop\missing.txt", @"C:\Desktop\x.txt"));
    }

    [Fact]
    public void FileOperationHelper_TryRenameEntry_HandlesNormalCaseOnlyInvalidAndDuplicate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fishzeta_rename_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var fileA = Path.Combine(root, "alpha.txt");
            var fileB = Path.Combine(root, "beta.txt");
            File.WriteAllText(fileA, "a");
            File.WriteAllText(fileB, "b");

            Assert.True(FileOperationHelper.TryRenameEntry(fileA, "gamma.txt", out var renamedFile, out var err));
            Assert.Null(err);
            Assert.False(File.Exists(fileA));
            Assert.True(File.Exists(renamedFile));

            Assert.False(FileOperationHelper.TryRenameEntry(renamedFile, "beta.txt", out _, out var dupErr));
            Assert.False(string.IsNullOrEmpty(dupErr));

            Assert.False(FileOperationHelper.TryRenameEntry(renamedFile, "bad|name.txt", out _, out var badErr));
            Assert.False(string.IsNullOrEmpty(badErr));

            var dirPath = Path.Combine(root, "myfolder");
            Directory.CreateDirectory(dirPath);
            Assert.True(FileOperationHelper.TryRenameEntry(dirPath, "MyFolder", out var casedDir, out var dirErr));
            Assert.Null(dirErr);
            var actualName = Path.GetFileName(Directory.GetDirectories(root).Single());
            Assert.Equal("MyFolder", actualName);
            Assert.Equal(Path.Combine(root, "MyFolder"), casedDir);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FileOperationHelper_SameDirectoryCopyAndMoveWorkAsExpected()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fishzeta_copymove_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(root, "src");
        var dstDir = Path.Combine(root, "dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);
        try
        {
            var file = Path.Combine(srcDir, "note.txt");
            File.WriteAllText(file, "hello");

            var copiedSame = await FileOperationHelper.CopyEntriesWithMappingAsync([file], srcDir, allowSameDirectoryCopy: true);
            Assert.Single(copiedSame);
            Assert.True(File.Exists(copiedSame[0].Dest));
            Assert.NotEqual(file, copiedSame[0].Dest);

            var movedSame = await FileOperationHelper.MoveEntriesWithMappingAsync([file], srcDir);
            Assert.Empty(movedSame);

            var movedCross = await FileOperationHelper.MoveEntriesWithMappingAsync([file], dstDir);
            Assert.Single(movedCross);
            Assert.False(File.Exists(file));
            Assert.True(File.Exists(movedCross[0].Dest));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StubPositionProvider : IDesktopIconPositionProvider
    {
        public Dictionary<string, DesktopIconPos> Live { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, DesktopIconPos> CapturePositions()
            => Live.ToDictionary(k => k.Key, k => new DesktopIconPos { X = k.Value.X, Y = k.Value.Y }, StringComparer.OrdinalIgnoreCase);

        public int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions)
        {
            var applied = 0;
            foreach (var (k, pos) in positions)
            {
                if (Live.ContainsKey(k))
                {
                    Live[k] = new DesktopIconPos { X = pos.X, Y = pos.Y };
                    applied++;
                }
            }
            return applied;
        }
    }
}
