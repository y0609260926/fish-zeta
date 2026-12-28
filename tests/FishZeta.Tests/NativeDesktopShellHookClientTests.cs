using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FishZeta.Interop;
using FishZeta.Models;
using Xunit;

namespace FishZeta.Tests;

public sealed class NativeDesktopShellHookClientTests
{
    [Fact]
    public void DesktopSharedHeaders_SizesMatchNativeCppLayout()
    {
        Assert.Equal("FishZeta.Concertante.dll", NativeDesktopShellHookClient.DllFileName);
        Assert.Equal(3u, NativeDesktopShellHookClient.ProtocolVersion);
        Assert.Equal(68, Marshal.SizeOf<DesktopFilterSharedHeader>());
        Assert.Equal(96, Marshal.SizeOf<DesktopEventSharedHeader>());
        Assert.Equal(40, Marshal.SizeOf<DesktopSnapshotSharedHeader>());
        Assert.Equal(12, Marshal.SizeOf<DesktopSnapshotItemRecordHeader>());
        Assert.Equal(28, Marshal.SizeOf<FishZetaInstallDiagnostics>());
    }

    [Fact]
    public void WriteAndReadSharedBuffer_RoundTripsV3FlagsCallbackAndRepositionPayload()
    {
        var buffer = new byte[4096];
        var keys = new[]
        {
            @"C:\Users\Test\Desktop\Report.pdf",
            @"c:\users\test\desktop\report.pdf\",
            @"C:\Users\Test\Desktop\Folder\",
            $"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}"
        };
        var repositionKeys = new[]
        {
            @"C:\Users\Test\Desktop\DroppedItem.lnk",
            @"C:\Users\Test\Desktop\DroppedItem.lnk\"
        };

        var extraFlags = NativeDesktopShellHookClient.FlagDoubleClickNotify
                         | NativeDesktopShellHookClient.FlagRightDragCreateFence;

        var written = NativeDesktopShellHookClient.WriteSharedBuffer(
            buffer,
            ownerPid: 12345u,
            generation: 1u,
            enabled: true,
            defViewHwnd: new IntPtr(0x101AC),
            listViewHwnd: new IntPtr(0x101AE),
            rawKeys: keys,
            extraFlags: extraFlags,
            callbackHwnd: new IntPtr(0x202BF),
            repositionSeq: 7u,
            repositionX: -640,
            repositionY: 420,
            repositionRawKeys: repositionKeys);

        Assert.Equal(3, written);
        Assert.True(NativeDesktopShellHookClient.TryReadSharedBuffer(buffer, out var header, out var parsed, out var parsedReposition));
        Assert.Equal(NativeDesktopShellHookClient.ProtocolMagic, header.Magic);
        Assert.Equal(NativeDesktopShellHookClient.ProtocolVersion, header.Version);
        Assert.Equal(12345u, header.OwnerPid);
        Assert.Equal(2u, header.Generation);
        Assert.Equal(NativeDesktopShellHookClient.FlagEnabled | extraFlags, header.Flags);
        Assert.Equal(3u, header.EntryCount);
        Assert.Equal(0x101ACul, header.DefViewHwnd);
        Assert.Equal(0x101AEul, header.ListViewHwnd);
        Assert.Equal(0x202BFul, header.CallbackHwnd);
        Assert.Equal(7u, header.RepositionSeq);
        Assert.Equal(-640, header.RepositionX);
        Assert.Equal(420, header.RepositionY);
        Assert.Contains(@"c:\users\test\desktop\report.pdf", parsed);
        Assert.Contains(@"c:\users\test\desktop\folder", parsed);
        Assert.Contains($"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}".ToLowerInvariant(), parsed);
        Assert.Single(parsedReposition);
        Assert.Equal(@"c:\users\test\desktop\droppeditem.lnk", parsedReposition[0]);

        // Odd generation indicates writer in progress; reader must reject
        header.Generation = 3u;
        MemoryMarshal.Write(buffer, in header);
        Assert.False(NativeDesktopShellHookClient.TryReadSharedBuffer(buffer, out _, out _));

        // Disabled mode clears hidden entries while keeping extra flags if requested
        var disabledCount = NativeDesktopShellHookClient.WriteSharedBuffer(
            buffer,
            ownerPid: 12345u,
            generation: 3u,
            enabled: false,
            defViewHwnd: IntPtr.Zero,
            listViewHwnd: IntPtr.Zero,
            rawKeys: keys,
            extraFlags: NativeDesktopShellHookClient.FlagDoubleClickNotify);
        Assert.Equal(0, disabledCount);
        Assert.True(NativeDesktopShellHookClient.TryReadSharedBuffer(buffer, out var disabledHeader, out var disabledKeys, out var disabledRep));
        Assert.Equal(NativeDesktopShellHookClient.FlagDoubleClickNotify, disabledHeader.Flags);
        Assert.Equal(0u, disabledHeader.EntryCount);
        Assert.Empty(disabledKeys);
        Assert.Empty(disabledRep);
    }

    [Fact]
    public void TryReadEventBuffer_RoundTripsRectDiagnosticsAndCapturedPathsAndRejectsOddGeneration()
    {
        var buffer = new byte[2048];
        var headerSize = Marshal.SizeOf<DesktopEventSharedHeader>();
        var items = new[]
        {
            @"C:\Users\Test\Desktop\MyDoc.pdf",
            $"{SystemShellIcons.ShellPrefix}{SystemShellIcons.ThisPcClsid}"
        };

        var payloadSpan = buffer.AsSpan(headerSize);
        var offset = 0;
        foreach (var item in items)
        {
            offset += Encoding.Unicode.GetBytes(item, payloadSpan[offset..]);
            payloadSpan[offset++] = 0;
            payloadSpan[offset++] = 0;
        }

        var evHeader = new DesktopEventSharedHeader
        {
            Magic = NativeDesktopShellHookClient.ProtocolMagic,
            Version = NativeDesktopShellHookClient.ProtocolVersion,
            Generation = 4u,
            EventSeq = 9u,
            RectLeft = -320,
            RectTop = 100,
            RectRight = 280,
            RectBottom = 520,
            EntryCount = 2u,
            PayloadBytes = (uint)offset,
            HookState = (uint)HookLifecycleState.Attached,
            LastAppliedGeneration = 12u,
            AppliedHiddenCount = 5u,
            ParkedIconCount = 5u,
            DiagFlags = NativeDesktopShellHookClient.DiagManagedAutoArrange
                        | NativeDesktopShellHookClient.DiagDropTargetProxyInstalled
                        | NativeDesktopShellHookClient.DiagFolderViewCached
                        | NativeDesktopShellHookClient.DiagLayoutEngineActive,
            ExplorerPid = 4321u,
            AttachedDefViewHwnd = 0x101ACul,
            AttachedListViewHwnd = 0x101AEul,
            LastFailureStage = (uint)HookFailureStage.None,
            LastWin32Error = 0u,
            LastComHResult = 0,
            SyncAckSeq = 12u
        };
        MemoryMarshal.Write(buffer, in evHeader);

        Assert.True(NativeDesktopShellHookClient.TryReadEventBuffer(buffer, out var parsedHeader, out var parsedPaths));
        Assert.Equal(9u, parsedHeader.EventSeq);
        Assert.Equal(-320, parsedHeader.RectLeft);
        Assert.Equal(100, parsedHeader.RectTop);
        Assert.Equal(280, parsedHeader.RectRight);
        Assert.Equal(520, parsedHeader.RectBottom);
        Assert.Equal((uint)HookLifecycleState.Attached, parsedHeader.HookState);
        Assert.Equal(12u, parsedHeader.LastAppliedGeneration);
        Assert.Equal(5u, parsedHeader.AppliedHiddenCount);
        Assert.Equal(5u, parsedHeader.ParkedIconCount);
        Assert.Equal(4321u, parsedHeader.ExplorerPid);
        Assert.Equal(0x101ACul, parsedHeader.AttachedDefViewHwnd);
        Assert.Equal(0x101AEul, parsedHeader.AttachedListViewHwnd);
        Assert.Equal(12u, parsedHeader.SyncAckSeq);
        Assert.Equal(items, parsedPaths);

        evHeader.Generation = 5u;
        MemoryMarshal.Write(buffer, in evHeader);
        Assert.False(NativeDesktopShellHookClient.TryReadEventBuffer(buffer, out _, out _));
    }

    [Fact]
    public void SnapshotBuffer_WriteApplyAndReadCapture_RoundTripsCoordinatesIncludingNegativeMonitorCoords()
    {
        var buffer = new byte[4096];
        var input = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Users\Test\Desktop\LeftMonitor.lnk"] = new() { X = -1420, Y = 180 },
            [@"C:\Users\Test\Desktop\Primary.txt"] = new() { X = 320, Y = 540 },
            [$"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}"] = new() { X = 40, Y = 40 }
        };

        var written = NativeDesktopShellHookClient.WriteSnapshotApplyBuffer(buffer, commandSeq: 17u, input);
        Assert.Equal(3, written);

        // Simulate native Concertante completing a Capture command with the same item record format
        var header = MemoryMarshal.Read<DesktopSnapshotSharedHeader>(buffer);
        Assert.Equal(NativeDesktopShellHookClient.ProtocolMagic, header.Magic);
        Assert.Equal(NativeDesktopShellHookClient.ProtocolVersion, header.Version);
        Assert.Equal(17u, header.CommandSeq);
        Assert.Equal((uint)SnapshotCommandKind.Apply, header.CommandKind);

        header.ResultSeq = 17u;
        header.ResultHResult = 0;
        header.ResultFlags = NativeDesktopShellHookClient.SnapshotFlagAutoArrange
                             | NativeDesktopShellHookClient.SnapshotFlagSnapToGrid;
        MemoryMarshal.Write(buffer, in header);

        Assert.True(NativeDesktopShellHookClient.TryReadSnapshotCaptureBuffer(buffer, expectedSeq: 17u, out var resultHeader, out var parsed));
        Assert.Equal(NativeDesktopShellHookClient.SnapshotFlagAutoArrange | NativeDesktopShellHookClient.SnapshotFlagSnapToGrid, resultHeader.ResultFlags);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(-1420, parsed[@"C:\Users\Test\Desktop\LeftMonitor.lnk"].X);
        Assert.Equal(180, parsed[@"C:\Users\Test\Desktop\LeftMonitor.lnk"].Y);
        Assert.Equal(320, parsed[@"C:\Users\Test\Desktop\Primary.txt"].X);
        Assert.Equal(540, parsed[@"C:\Users\Test\Desktop\Primary.txt"].Y);

        // Mismatched ResultSeq or failure HRESULT must be rejected
        Assert.False(NativeDesktopShellHookClient.TryReadSnapshotCaptureBuffer(buffer, expectedSeq: 18u, out _, out _));

        header.ResultHResult = unchecked((int)0x80004005); // E_FAIL
        MemoryMarshal.Write(buffer, in header);
        Assert.False(NativeDesktopShellHookClient.TryReadSnapshotCaptureBuffer(buffer, expectedSeq: 17u, out _, out _));
    }

    [Fact]
    public void SyncHiddenDesktopItems_WhenDllMissing_TransitionsToFaultedWithStructuredDiagnostics()
    {
        var missingDll = Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.dll");
        using var client = new NativeDesktopShellHookClient(customDllPath: missingDll);

        Assert.False(client.IsHookDllAvailable);
        Assert.False(client.IsAttached);
        Assert.Equal(HookLifecycleState.Detached, client.LifecycleState);

        Assert.False(client.SyncHiddenDesktopItems([@"C:\Users\Test\Desktop\A.lnk"], enabled: true));
        Assert.False(client.IsAttached);
        Assert.Equal(HookLifecycleState.Faulted, client.LifecycleState);

        var diag = client.GetDiagnosticsSnapshot();
        Assert.Equal(HookLifecycleState.Faulted, diag.State);
        Assert.Equal(HookFailureStage.LoadDll, diag.LastFailureStage);
        Assert.False(diag.DllAvailable);
        Assert.Equal(3u, diag.ProtocolVersion);
    }

    [Fact]
    public void NormalizeFilterKey_NormalizesExtendedPrefixSlashesAndVirtualPathsConsistentlyWithNativeCpp()
    {
        Assert.Equal(
            @"c:\users\test\desktop\report.pdf",
            NativeDesktopShellHookClient.NormalizeFilterKey(@"\\?\C:/Users/Test/Desktop/Report.pdf\"));

        Assert.Equal(
            @"c:\users\test\desktop\folder",
            NativeDesktopShellHookClient.NormalizeFilterKey(@"  C:\Users\Test\Desktop\Folder/  "));

        Assert.Equal(
            $"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}".ToLowerInvariant(),
            NativeDesktopShellHookClient.NormalizeFilterKey($"  {SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}  "));

        Assert.Equal(string.Empty, NativeDesktopShellHookClient.NormalizeFilterKey("   "));
    }

    [Fact]
    public void DesktopHostHelper_IsExplorerImagePath_MatchesExplorerCaseInsensitively()
    {
        Assert.True(DesktopHostHelper.IsExplorerImagePath(@"C:\Windows\explorer.exe"));
        Assert.True(DesktopHostHelper.IsExplorerImagePath(@"C:\WINDOWS\EXPLORER.EXE"));
        Assert.False(DesktopHostHelper.IsExplorerImagePath(@"C:\Windows\System32\notepad.exe"));
        Assert.False(DesktopHostHelper.IsExplorerImagePath(null));
        Assert.False(DesktopHostHelper.IsExplorerImagePath(""));
    }

    [Fact]
    public void MonitorHelper_ConvertPhysicalRectToDips_PreservesNegativeOriginSignAndPositiveExtent()
    {
        var rect = MonitorHelper.ConvertPhysicalRectToDips(-960, -240, 480, 320);
        Assert.True(rect.X < 0);
        Assert.True(rect.Y < 0);
        Assert.True(rect.Width > 0);
        Assert.True(rect.Height > 0);
    }
}
