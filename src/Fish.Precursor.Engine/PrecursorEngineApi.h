#pragma once

#include <stdint.h>
#include <wchar.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(FISH_PRECURSOR_ENGINE_EXPORTS)
#define FP_ENGINE_API __declspec(dllexport)
#else
#define FP_ENGINE_API __declspec(dllimport)
#endif

#define FP_ENGINE_ABI_VERSION 2u

#define FP_PERF_FLAG_CPU_VALID      (1u << 0)
#define FP_PERF_FLAG_MEMORY_VALID   (1u << 1)
#define FP_PERF_FLAG_GPU_UTIL_VALID (1u << 2)
#define FP_PERF_FLAG_GPU_VRAM_VALID (1u << 3)
#define FP_PERF_FLAG_NET_VALID      (1u << 4)
#define FP_PERF_FLAG_DISK_VALID     (1u << 5)

typedef void* FpEngineHandle;

#pragma pack(push, 8)
typedef struct FpSystemPerfSnapshot
{
    uint32_t StructSize;
    uint32_t AbiVersion;
    uint64_t Sequence;
    uint64_t TimestampUtcMs;

    double   CpuTotalPercent;
    uint32_t CpuFrequencyMhz;
    uint32_t CpuLogicalCores;

    double   MemoryUsedPercent;
    uint64_t MemoryUsedBytes;
    uint64_t MemoryTotalBytes;

    double   GpuUtilizationPercent;
    uint64_t GpuVramUsedBytes;
    uint64_t GpuVramTotalBytes;
    uint32_t GpuAvailable;
    uint32_t Flags;

    uint64_t NetworkRxBytesPerSec;
    uint64_t NetworkTxBytesPerSec;
    uint64_t DiskReadBytesPerSec;
    uint64_t DiskWriteBytesPerSec;

    wchar_t  GpuName[128];
} FpSystemPerfSnapshot;
#pragma pack(pop)

FP_ENGINE_API uint32_t __cdecl fp_engine_get_abi_version(void);
FP_ENGINE_API FpEngineHandle __cdecl fp_engine_create(uint32_t samplingIntervalMs);
FP_ENGINE_API void __cdecl fp_engine_destroy(FpEngineHandle handle);
FP_ENGINE_API int32_t __cdecl fp_engine_set_sampling_interval(FpEngineHandle handle, uint32_t samplingIntervalMs);
FP_ENGINE_API int32_t __cdecl fp_engine_set_paused(FpEngineHandle handle, int32_t paused);
FP_ENGINE_API int32_t __cdecl fp_engine_get_perf_snapshot(FpEngineHandle handle, FpSystemPerfSnapshot* outSnapshot);
FP_ENGINE_API int32_t __cdecl fp_engine_sample_now(FpEngineHandle handle, FpSystemPerfSnapshot* outSnapshot);

#ifdef __cplusplus
}
#endif
