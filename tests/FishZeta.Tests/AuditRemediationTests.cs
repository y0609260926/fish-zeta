using System.IO;
using System.IO.Compression;
using System.Text.Json;
using FishZeta.Models;
using FishZeta.Services;
using FishZeta.ViewModels;
using FishZeta.Views;
using Xunit;

namespace FishZeta.Tests;

public sealed class AuditRemediationTests
{
    [Fact]
    public void SingleInstanceIpcService_MultipleSequentialRequests_DoNotThrowOrSpin()
    {
        var pipeName = $"FishZeta_AuditTest_{Guid.NewGuid():N}";
        var count = 0;
        using var server = new SingleInstanceIpcService(pipeName);
        server.StartServer(req =>
        {
            Interlocked.Increment(ref count);
            return new IpcCommandResponse(true, $"echo:{req.Command}");
        });

        for (var i = 1; i <= 3; i++)
        {
            var resp = SingleInstanceIpcService.TrySendCommand($"ping-{i}", pipeName: pipeName, timeoutMs: 3000);
            Assert.NotNull(resp);
            Assert.True(resp!.Ok);
            Assert.Equal($"echo:ping-{i}", resp.Message);
        }

        Assert.Equal(3, count);
    }

    [Fact]
    public void LayoutBackupService_ComputeConfigHash_CoversAllPersistentFields_AndIgnoresTransients()
    {
        var a = new AppConfig();
        var b = new AppConfig { LastUpdateCheckUtc = DateTimeOffset.UtcNow };
        b.NativeHiddenAttributes[@"C:\Desktop\test.txt"] = 1;

        Assert.Equal(LayoutBackupService.ComputeConfigHash(a), LayoutBackupService.ComputeConfigHash(b));

        var withPageChange = new AppConfig { PageCount = 3 };
        var withHotkeyChange = new AppConfig { NextPageHotkey = "Ctrl+Alt+Right" };
        var withMonitorProfilesChange = new AppConfig { EnableMonitorProfiles = false };

        var baseHash = LayoutBackupService.ComputeConfigHash(a);
        Assert.NotEqual(baseHash, LayoutBackupService.ComputeConfigHash(withPageChange));
        Assert.NotEqual(baseHash, LayoutBackupService.ComputeConfigHash(withHotkeyChange));
        Assert.NotEqual(baseHash, LayoutBackupService.ComputeConfigHash(withMonitorProfilesChange));
    }

    [Fact]
    public void AppleBuildVersion_DefaultStructAndCasingNormalization_AreSafeAndConsistent()
    {
        AppleBuildVersion def = default;
        Assert.True(AppleBuildVersion.TryParse("26A100b", out var parsed));
        Assert.True(def < parsed);
        Assert.Equal(0, def.CompareTo(default));

        var constructed = new AppleBuildVersion(26, "a", 100, "B");
        Assert.Equal(parsed, constructed);
        Assert.Equal(0, parsed.CompareTo(constructed));
    }

    [Fact]
    public void AppConfig_JsonDeserialization_PreservesOrdinalIgnoreCaseDictionaries()
    {
        var original = new AppConfig();
        original.NativeIconPositions[@"C:\Users\Test\Desktop\Notes.txt"] = new DesktopIconPos { X = 100, Y = 200 };

        var json = JsonSerializer.Serialize(original, FishZetaJsonContext.Default.AppConfig);
        var restored = JsonSerializer.Deserialize(json, FishZetaJsonContext.Default.AppConfig);

        Assert.NotNull(restored);
        Assert.True(restored!.NativeIconPositions.ContainsKey(@"c:\users\test\desktop\notes.txt"));
    }

    [Fact]
    public void FenceViewModel_MultiTabMutationsSyncToActiveTab_AndDetachPreservesThemeAndSort()
    {
        var model = new FenceModel
        {
            Title = "Tab1",
            FollowSystemTheme = false,
            BackgroundHex = "#112233",
            SortMode = FenceSortMode.NameAsc
        };
        var vm = new FenceViewModel(model, isLocked: false);
        var other = new FenceModel { Title = "Tab2" };
        vm.MergeFromFenceModel(other);

        // Now active tab is Tab2 (index 1); add an item and rename
        vm.Title = "Tab2-Edited";
        vm.AddPaths([@"C:\NonExistent\sample.txt"]);

        // Switch away and back; edited state must survive
        vm.SelectTab(0);
        Assert.Equal("Tab1", vm.Title);
        vm.SelectTab(1);
        Assert.Equal("Tab2-Edited", vm.Title);
        Assert.Single(vm.Model.Items);

        // Detach preserves FollowSystemTheme and SortMode
        var detached = vm.DetachTab(1);
        Assert.NotNull(detached);
        Assert.False(detached!.FollowSystemTheme);
        Assert.Equal(FenceSortMode.NameAsc, detached.SortMode);
    }

    [Fact]
    public void FenceViewModel_SmartQueryGuards_BlockVirtualMutations()
    {
        var model = new FenceModel
        {
            Title = "Recent",
            Kind = FenceKind.SmartQuery,
            SmartQueryKind = SmartQueryKind.RecentModified
        };
        var vm = new FenceViewModel(model, isLocked: false);

        Assert.Equal(0, vm.AddPaths([@"C:\NonExistent\file.txt"]));
        Assert.Empty(vm.Model.Items);
        Assert.Equal(0, vm.PruneBrokenItems());
    }

    [Fact]
    public void FenceViewModel_FenceOpacitySetter_UpdatesUseIconTextShadow()
    {
        var model = new FenceModel
        {
            FollowSystemTheme = false,
            TextHex = "#FFFFFF",
            Opacity = 0.85
        };
        var vm = new FenceViewModel(model, isLocked: false);
        Assert.False(vm.UseIconTextShadow);

        vm.FenceOpacity = 0.45;
        Assert.True(vm.UseIconTextShadow);
    }

    [Fact]
    public void UpdateService_ExtractZipSafely_RejectsTooManyEntries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_ZipTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, "many.zip");
        var destDir = Path.Combine(tempDir, "out");
        try
        {
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                for (var i = 0; i < 4097; i++)
                    archive.CreateEntry($"f{i}.txt");
            }

            Assert.Throws<InvalidDataException>(() => UpdateService.ExtractZipSafely(zipPath, destDir));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FenceWindow_ShouldInterceptDesktopDrop_PreventsExplorerSameFolderErrorOnVirtualFenceDrop()
    {
        var desktopDirs = new[] { @"C:\Users\Test\Desktop", @"C:\Users\Public\Desktop" };
        var desktopFiles = new[] { @"C:\Users\Test\Desktop\Notes.txt" };
        var publicDesktopFiles = new[] { @"C:\Users\Public\Desktop\App.lnk" };
        var portalFiles = new[] { @"D:\Projects\Spec.md" };

        // Virtual fence drops onto desktop must be intercepted before Explorer runs IDropTarget::Drop
        Assert.True(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.Virtual,
            escapePressed: false,
            System.Windows.DragAction.Drop,
            System.Windows.DragDropKeyStates.None,
            isPointOnDesktop: true,
            desktopFiles,
            desktopDirs));

        Assert.True(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.Virtual,
            escapePressed: false,
            System.Windows.DragAction.Drop,
            System.Windows.DragDropKeyStates.ControlKey,
            isPointOnDesktop: true,
            publicDesktopFiles,
            desktopDirs));

        // Virtual shell icons (no physical FileDrop entries) dropped onto desktop are also intercepted
        Assert.True(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.Virtual,
            escapePressed: false,
            System.Windows.DragAction.Drop,
            System.Windows.DragDropKeyStates.None,
            isPointOnDesktop: true,
            [],
            desktopDirs));

        // Escape cancellation or ongoing drag or non-desktop targets must never be intercepted
        Assert.False(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.Virtual,
            escapePressed: true,
            System.Windows.DragAction.Cancel,
            System.Windows.DragDropKeyStates.None,
            isPointOnDesktop: true,
            desktopFiles,
            desktopDirs));

        Assert.False(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.Virtual,
            escapePressed: false,
            System.Windows.DragAction.Continue,
            System.Windows.DragDropKeyStates.LeftMouseButton,
            isPointOnDesktop: true,
            desktopFiles,
            desktopDirs));

        Assert.False(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.Virtual,
            escapePressed: false,
            System.Windows.DragAction.Drop,
            System.Windows.DragDropKeyStates.None,
            isPointOnDesktop: false,
            desktopFiles,
            desktopDirs));

        // FolderPortal with non-desktop files dropped onto desktop must still be handled by Explorer
        Assert.False(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.FolderPortal,
            escapePressed: false,
            System.Windows.DragAction.Drop,
            System.Windows.DragDropKeyStates.None,
            isPointOnDesktop: true,
            portalFiles,
            desktopDirs));

        // Portal / SmartQuery dragging Desktop-resident files onto desktop without Ctrl is intercepted,
        // while Ctrl+drag (explicit copy) is allowed through to Explorer
        Assert.True(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.SmartQuery,
            escapePressed: false,
            System.Windows.DragAction.Drop,
            System.Windows.DragDropKeyStates.None,
            isPointOnDesktop: true,
            desktopFiles,
            desktopDirs));

        Assert.False(FenceWindow.ShouldInterceptDesktopDrop(
            FenceKind.SmartQuery,
            escapePressed: false,
            System.Windows.DragAction.Drop,
            System.Windows.DragDropKeyStates.ControlKey,
            isPointOnDesktop: true,
            desktopFiles,
            desktopDirs));
    }
}
