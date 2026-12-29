using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fish.Precursor.Kernel.Engine;

internal static partial class PrecursorEngineNative
{
    public const string DllName = "Fish.Precursor.Engine.dll";
    public const uint ExpectedAbiVersion = 2u;

    public const uint FlagCpuValid = 1u << 0;
    public const uint FlagMemoryValid = 1u << 1;
    public const uint FlagGpuUtilValid = 1u << 2;
    public const uint FlagGpuVramValid = 1u << 3;
    public const uint FlagNetValid = 1u << 4;
    public const uint FlagDiskValid = 1u << 5;

    [StructLayout(LayoutKind.Sequential, Pack = 8, CharSet = CharSet.Unicode)]
    public unsafe struct FpSystemPerfSnapshotNative
    {
        public uint StructSize;
        public uint AbiVersion;
        public ulong Sequence;
        public ulong TimestampUtcMs;

        public double CpuTotalPercent;
        public uint CpuFrequencyMhz;
        public uint CpuLogicalCores;

        public double MemoryUsedPercent;
        public ulong MemoryUsedBytes;
        public ulong MemoryTotalBytes;

        public double GpuUtilizationPercent;
        public ulong GpuVramUsedBytes;
        public ulong GpuVramTotalBytes;
        public uint GpuAvailable;
        public uint Flags;

        public ulong NetworkRxBytesPerSec;
        public ulong NetworkTxBytesPerSec;
        public ulong DiskReadBytesPerSec;
        public ulong DiskWriteBytesPerSec;

        public fixed char GpuName[128];
    }

    [LibraryImport(DllName, EntryPoint = "fp_engine_get_abi_version")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static partial uint GetAbiVersion();

    [LibraryImport(DllName, EntryPoint = "fp_engine_create")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static partial nint Create(uint samplingIntervalMs);

    [LibraryImport(DllName, EntryPoint = "fp_engine_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static partial void Destroy(nint handle);

    [LibraryImport(DllName, EntryPoint = "fp_engine_set_sampling_interval")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static partial int SetSamplingInterval(nint handle, uint samplingIntervalMs);

    [LibraryImport(DllName, EntryPoint = "fp_engine_set_paused")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static partial int SetPaused(nint handle, int paused);

    [LibraryImport(DllName, EntryPoint = "fp_engine_get_perf_snapshot")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static unsafe partial int GetPerfSnapshot(nint handle, FpSystemPerfSnapshotNative* outSnapshot);

    [LibraryImport(DllName, EntryPoint = "fp_engine_sample_now")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static unsafe partial int SampleNow(nint handle, FpSystemPerfSnapshotNative* outSnapshot);
}

internal sealed class PrecursorEngineSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public PrecursorEngineSafeHandle(nint existingHandle) : base(ownsHandle: true)
    {
        SetHandle(existingHandle);
    }

    protected override bool ReleaseHandle()
    {
        if (!IsInvalid)
        {
            try
            {
                PrecursorEngineNative.Destroy(handle);
            }
            catch
            {
                // Never throw from SafeHandle finalizer
            }
        }
        return true;
    }
}
