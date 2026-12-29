using System.Runtime.InteropServices;
using Fish.Precursor.Kernel.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fish.Precursor.Kernel.Engine;

public interface ISystemPerfEngine : IDisposable
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
    void SetSamplingInterval(TimeSpan interval);
    void SetPaused(bool paused);
    bool TryGetSnapshot(out SystemPerfSnapshot snapshot);
    bool TrySampleNow(out SystemPerfSnapshot snapshot);
}

public sealed class NativeSystemPerfEngine : ISystemPerfEngine
{
    private readonly ILogger<NativeSystemPerfEngine> _logger;
    private readonly object _sync = new();
    private PrecursorEngineSafeHandle? _handle;
    private bool _disposed;

    public bool IsAvailable => _handle is { IsInvalid: false, IsClosed: false };
    public string? UnavailableReason { get; private set; }

    public NativeSystemPerfEngine(
        TimeSpan? samplingInterval = null,
        ILogger<NativeSystemPerfEngine>? logger = null)
    {
        _logger = logger ?? NullLogger<NativeSystemPerfEngine>.Instance;
        var intervalMs = (uint)Math.Clamp((samplingInterval ?? TimeSpan.FromSeconds(1)).TotalMilliseconds, 250, 60_000);
        InitializeNative(intervalMs);
    }

    private void InitializeNative(uint intervalMs)
    {
        try
        {
            var abi = PrecursorEngineNative.GetAbiVersion();
            if (abi != PrecursorEngineNative.ExpectedAbiVersion)
            {
                UnavailableReason = $"ABI mismatch: expected {PrecursorEngineNative.ExpectedAbiVersion}, got {abi}.";
                _logger.LogWarning("Fish.Precursor.Engine.dll {Reason}", UnavailableReason);
                return;
            }

            var rawHandle = PrecursorEngineNative.Create(intervalMs);
            if (rawHandle == 0)
            {
                UnavailableReason = "Native engine creation returned null handle.";
                _logger.LogWarning("Fish.Precursor.Engine.dll {Reason}", UnavailableReason);
                return;
            }

            _handle = new PrecursorEngineSafeHandle(rawHandle);
        }
        catch (DllNotFoundException ex)
        {
            UnavailableReason = $"Missing {PrecursorEngineNative.DllName}.";
            _logger.LogWarning(ex, "Native telemetry engine unavailable: {Reason}", UnavailableReason);
        }
        catch (EntryPointNotFoundException ex)
        {
            UnavailableReason = $"Incompatible {PrecursorEngineNative.DllName} exports.";
            _logger.LogWarning(ex, "Native telemetry engine unavailable: {Reason}", UnavailableReason);
        }
        catch (BadImageFormatException ex)
        {
            UnavailableReason = $"Invalid architecture for {PrecursorEngineNative.DllName}.";
            _logger.LogWarning(ex, "Native telemetry engine unavailable: {Reason}", UnavailableReason);
        }
    }

    public void SetSamplingInterval(TimeSpan interval)
    {
        var ms = (uint)Math.Clamp(interval.TotalMilliseconds, 250, 60_000);
        lock (_sync)
        {
            if (_disposed || _handle is not { IsInvalid: false, IsClosed: false })
                return;
            PrecursorEngineNative.SetSamplingInterval(_handle.DangerousGetHandle(), ms);
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_sync)
        {
            if (_disposed || _handle is not { IsInvalid: false, IsClosed: false })
                return;
            PrecursorEngineNative.SetPaused(_handle.DangerousGetHandle(), paused ? 1 : 0);
        }
    }

    public unsafe bool TryGetSnapshot(out SystemPerfSnapshot snapshot)
    {
        snapshot = default;
        lock (_sync)
        {
            if (_disposed || _handle is not { IsInvalid: false, IsClosed: false })
                return false;

            PrecursorEngineNative.FpSystemPerfSnapshotNative native = default;
            if (PrecursorEngineNative.GetPerfSnapshot(_handle.DangerousGetHandle(), &native) == 0)
                return false;

            snapshot = ConvertSnapshot(in native);
            return true;
        }
    }

    public unsafe bool TrySampleNow(out SystemPerfSnapshot snapshot)
    {
        snapshot = default;
        lock (_sync)
        {
            if (_disposed || _handle is not { IsInvalid: false, IsClosed: false })
                return false;

            PrecursorEngineNative.FpSystemPerfSnapshotNative native = default;
            if (PrecursorEngineNative.SampleNow(_handle.DangerousGetHandle(), &native) == 0)
                return false;

            snapshot = ConvertSnapshot(in native);
            return true;
        }
    }

    private static unsafe SystemPerfSnapshot ConvertSnapshot(in PrecursorEngineNative.FpSystemPerfSnapshotNative native)
    {
        string gpuName;
        fixed (char* ptr = native.GpuName)
        {
            gpuName = new string(ptr, 0, GetNullTerminatedLength(ptr, 128)).Trim();
        }

        var timestamp = native.TimestampUtcMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)native.TimestampUtcMs)
            : DateTimeOffset.UtcNow;

        return new SystemPerfSnapshot(
            Sequence: native.Sequence,
            TimestampUtc: timestamp,
            CpuTotalPercent: Math.Clamp(native.CpuTotalPercent, 0.0, 100.0),
            CpuFrequencyMhz: native.CpuFrequencyMhz,
            CpuLogicalCores: native.CpuLogicalCores,
            MemoryUsedPercent: Math.Clamp(native.MemoryUsedPercent, 0.0, 100.0),
            MemoryUsedBytes: native.MemoryUsedBytes,
            MemoryTotalBytes: native.MemoryTotalBytes,
            GpuAvailable: native.GpuAvailable != 0,
            GpuName: gpuName,
            GpuUtilizationPercent: Math.Clamp(native.GpuUtilizationPercent, 0.0, 100.0),
            GpuVramUsedBytes: native.GpuVramUsedBytes,
            GpuVramTotalBytes: native.GpuVramTotalBytes,
            HasCpuData: (native.Flags & PrecursorEngineNative.FlagCpuValid) != 0,
            HasMemoryData: (native.Flags & PrecursorEngineNative.FlagMemoryValid) != 0,
            HasGpuUtilData: (native.Flags & PrecursorEngineNative.FlagGpuUtilValid) != 0,
            HasGpuVramData: (native.Flags & PrecursorEngineNative.FlagGpuVramValid) != 0,
            NetworkRxBytesPerSec: native.NetworkRxBytesPerSec,
            NetworkTxBytesPerSec: native.NetworkTxBytesPerSec,
            DiskReadBytesPerSec: native.DiskReadBytesPerSec,
            DiskWriteBytesPerSec: native.DiskWriteBytesPerSec,
            HasNetworkData: (native.Flags & PrecursorEngineNative.FlagNetValid) != 0,
            HasDiskData: (native.Flags & PrecursorEngineNative.FlagDiskValid) != 0);
    }

    private static unsafe int GetNullTerminatedLength(char* ptr, int maxLen)
    {
        for (var i = 0; i < maxLen; i++)
        {
            if (ptr[i] == '\0')
                return i;
        }
        return maxLen;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _handle?.Dispose();
            _handle = null;
        }
    }
}
