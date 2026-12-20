using System.IO;
using System.Runtime.InteropServices;
using FishZeta.Interop;
using Xunit;

namespace FishZeta.Tests;

public sealed class NativeDesktopShellHookClientTests
{
    [Fact]
    public void DesktopFilterSharedHeader_SizeMatchesNativeCppLayout()
    {
        Assert.Equal("FishZeta.Concertante.dll", NativeDesktopShellHookClient.DllFileName);
        Assert.Equal(44, Marshal.SizeOf<DesktopFilterSharedHeader>());
    }

    [Fact]
    public void WriteAndReadSharedBuffer_RoundTripsNormalizedKeysAndRejectsOddGeneration()
    {
        var buffer = new byte[4096];
        var keys = new[]
        {
            @"C:\Users\Test\Desktop\Report.pdf",
            @"c:\users\test\desktop\report.pdf\",
            @"C:\Users\Test\Desktop\Folder\",
            $"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}"
        };

        var written = NativeDesktopShellHookClient.WriteSharedBuffer(
            buffer,
            ownerPid: 12345u,
            generation: 1u,
            enabled: true,
            defViewHwnd: new IntPtr(0x101AC),
            listViewHwnd: new IntPtr(0x101AE),
            rawKeys: keys);

        Assert.Equal(3, written);
        Assert.True(NativeDesktopShellHookClient.TryReadSharedBuffer(buffer, out var header, out var parsed));
        Assert.Equal(NativeDesktopShellHookClient.ProtocolMagic, header.Magic);
        Assert.Equal(NativeDesktopShellHookClient.ProtocolVersion, header.Version);
        Assert.Equal(12345u, header.OwnerPid);
        Assert.Equal(2u, header.Generation);
        Assert.Equal(NativeDesktopShellHookClient.FlagEnabled, header.Flags);
        Assert.Equal(3u, header.EntryCount);
        Assert.Equal(0x101ACul, header.DefViewHwnd);
        Assert.Equal(0x101AEul, header.ListViewHwnd);
        Assert.Contains(@"c:\users\test\desktop\report.pdf", parsed);
        Assert.Contains(@"c:\users\test\desktop\folder", parsed);
        Assert.Contains($"{SystemShellIcons.ShellPrefix}{SystemShellIcons.RecycleBinClsid}".ToLowerInvariant(), parsed);

        // Odd generation indicates writer in progress; reader must reject
        header.Generation = 3u;
        MemoryMarshal.Write(buffer, in header);
        Assert.False(NativeDesktopShellHookClient.TryReadSharedBuffer(buffer, out _, out _));

        // Disabled mode clears entries
        var disabledCount = NativeDesktopShellHookClient.WriteSharedBuffer(
            buffer,
            ownerPid: 12345u,
            generation: 3u,
            enabled: false,
            defViewHwnd: IntPtr.Zero,
            listViewHwnd: IntPtr.Zero,
            rawKeys: keys);
        Assert.Equal(0, disabledCount);
        Assert.True(NativeDesktopShellHookClient.TryReadSharedBuffer(buffer, out var disabledHeader, out var disabledKeys));
        Assert.Equal(0u, disabledHeader.Flags);
        Assert.Equal(0u, disabledHeader.EntryCount);
        Assert.Empty(disabledKeys);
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
}
