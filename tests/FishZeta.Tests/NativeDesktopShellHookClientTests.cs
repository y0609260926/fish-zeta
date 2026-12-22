using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FishZeta.Concertante.Laboratories;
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
        Assert.Equal(2u, NativeDesktopShellHookClient.ProtocolVersion);
        Assert.Equal(68, Marshal.SizeOf<DesktopFilterSharedHeader>());
        Assert.Equal(40, Marshal.SizeOf<DesktopEventSharedHeader>());
    }

    [Fact]
    public void WriteAndReadSharedBuffer_RoundTripsV2FlagsCallbackAndRepositionPayload()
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
            repositionX: 640,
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
        Assert.Equal(640, header.RepositionX);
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
    public void TryReadEventBuffer_RoundTripsRectAndCapturedPathsAndRejectsOddGeneration()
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
            PayloadBytes = (uint)offset
        };
        MemoryMarshal.Write(buffer, in evHeader);

        Assert.True(NativeDesktopShellHookClient.TryReadEventBuffer(buffer, out var parsedHeader, out var parsedPaths));
        Assert.Equal(9u, parsedHeader.EventSeq);
        Assert.Equal(-320, parsedHeader.RectLeft);
        Assert.Equal(100, parsedHeader.RectTop);
        Assert.Equal(280, parsedHeader.RectRight);
        Assert.Equal(520, parsedHeader.RectBottom);
        Assert.Equal(items, parsedPaths);

        evHeader.Generation = 5u;
        MemoryMarshal.Write(buffer, in evHeader);
        Assert.False(NativeDesktopShellHookClient.TryReadEventBuffer(buffer, out _, out _));
    }

    [Fact]
    public void SyncHiddenDesktopItems_WhenDllMissing_DegradesGracefullyWithoutThrowing()
    {
        var missingDll = Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.dll");
        using var client = new NativeDesktopShellHookClient(customDllPath: missingDll);

        Assert.False(client.IsHookDllAvailable);
        Assert.False(client.IsAttached);
        Assert.False(client.SyncHiddenDesktopItems([@"C:\Users\Test\Desktop\A.lnk"], enabled: true));
        Assert.False(client.IsAttached);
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
    public void FencesLayoutLab_ResolvesModeAndRoundTripsLabProtocolFlag()
    {
        var cfg = new AppConfig();
        Assert.False(cfg.EnableLabFencesLayoutEngine);
        Assert.Equal(DesktopHookEngineMode.NativeStandard, FencesLayoutLab.ResolveMode(cfg));
        Assert.Equal(0u, FencesLayoutLab.BuildProtocolFlags(hideFencedIcons: true, enableLabFencesLayout: false));
        Assert.Equal(0u, FencesLayoutLab.BuildProtocolFlags(hideFencedIcons: false, enableLabFencesLayout: true));

        cfg.EnableLabFencesLayoutEngine = true;
        Assert.Equal(DesktopHookEngineMode.FencesLab, FencesLayoutLab.ResolveMode(cfg));
        Assert.Equal(
            NativeDesktopShellHookClient.FlagLabFencesLayout,
            FencesLayoutLab.BuildProtocolFlags(hideFencedIcons: true, enableLabFencesLayout: true));

        var buffer = new byte[1024];
        var flags = NativeDesktopShellHookClient.FlagDoubleClickNotify | FencesLayoutLab.FlagLabFencesLayout;
        NativeDesktopShellHookClient.WriteSharedBuffer(
            buffer,
            ownerPid: 42u,
            generation: 1u,
            enabled: true,
            defViewHwnd: new IntPtr(0x1111),
            listViewHwnd: new IntPtr(0x2222),
            rawKeys: [@"C:\Users\Test\Desktop\Doc.txt"],
            extraFlags: flags);

        Assert.True(NativeDesktopShellHookClient.TryReadSharedBuffer(buffer, out var header, out _));
        Assert.Equal(NativeDesktopShellHookClient.FlagEnabled | flags, header.Flags);
    }
}
