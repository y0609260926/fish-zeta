#pragma once

#include "PrecursorEngineApi.h"

#include <winsock2.h>
#include <windows.h>
#include <dxgi1_4.h>
#include <pdh.h>
#include <wrl/client.h>

#include <atomic>
#include <string>
#include <vector>

namespace fish::precursor
{

class TelemetryEngine final
{
public:
    explicit TelemetryEngine(uint32_t samplingIntervalMs);
    ~TelemetryEngine();

    TelemetryEngine(const TelemetryEngine&) = delete;
    TelemetryEngine& operator=(const TelemetryEngine&) = delete;

    bool SetSamplingInterval(uint32_t samplingIntervalMs);
    bool SetPaused(bool paused);
    bool GetSnapshot(FpSystemPerfSnapshot* outSnapshot) const;
    bool SampleNow(FpSystemPerfSnapshot* outSnapshot);

private:
    static DWORD WINAPI WorkerThreadProc(LPVOID param);
    void WorkerLoop();
    void PerformSample(FpSystemPerfSnapshot& snapshot);

    void InitGpuAdapter();
    void InitPdhCounters();
    void CleanupPdhCounters();
    void PrimeNetworkBaseline();

    bool SampleCpu(double& outPercent, uint32_t& outFreqMhz, uint32_t& outLogicalCores);
    bool SampleMemory(double& outPercent, uint64_t& outUsedBytes, uint64_t& outTotalBytes);
    void SampleGpuAndDisk(
        double& outGpuUtilPercent,
        uint64_t& outVramUsed,
        uint64_t& outVramTotal,
        bool& outGpuUtilValid,
        bool& outVramValid,
        uint64_t& outDiskReadBps,
        uint64_t& outDiskWriteBps,
        bool& outDiskValid);
    bool SampleNetwork(uint64_t& outRxBytesPerSec, uint64_t& outTxBytesPerSec);

    static uint64_t FileTimeToUint64(const FILETIME& ft);
    static uint64_t GetCurrentUtcMs();

    mutable SRWLOCK m_snapshotLock = SRWLOCK_INIT;
    SRWLOCK m_sampleLock = SRWLOCK_INIT;

    FpSystemPerfSnapshot m_latestSnapshot{};
    std::atomic<uint32_t> m_samplingIntervalMs{ 1000 };
    std::atomic<bool> m_paused{ false };
    std::atomic<bool> m_stopRequested{ false };
    uint64_t m_sequence = 0;

    HANDLE m_wakeEvent = nullptr;
    HANDLE m_workerThread = nullptr;

    // CPU sampling state
    bool m_hasPrevCpuTimes = false;
    uint64_t m_prevIdle = 0;
    uint64_t m_prevKernel = 0;
    uint64_t m_prevUser = 0;
    uint32_t m_logicalCores = 0;
    std::vector<BYTE> m_powerInfoBuffer;

    // Network sampling state
    bool m_hasPrevNetCounters = false;
    uint64_t m_prevNetInBytes = 0;
    uint64_t m_prevNetOutBytes = 0;
    uint64_t m_prevNetTickMs = 0;
    uint64_t m_lastNetRxBps = 0;
    uint64_t m_lastNetTxBps = 0;

    // GPU DXGI state
    Microsoft::WRL::ComPtr<IDXGIAdapter3> m_gpuAdapter;
    LUID m_gpuLuid{};
    bool m_hasGpuLuid = false;
    bool m_gpuIsDedicated = false;
    uint64_t m_gpuDedicatedTotalBytes = 0;
    wchar_t m_gpuName[128]{};
    std::wstring m_gpuLuidToken;

    // Shared PDH state (GPU engine + PhysicalDisk read/write)
    PDH_HQUERY m_pdhQuery = nullptr;
    PDH_HCOUNTER m_pdhGpuCounter = nullptr;
    PDH_HCOUNTER m_pdhDiskReadCounter = nullptr;
    PDH_HCOUNTER m_pdhDiskWriteCounter = nullptr;
    bool m_pdhWarmedUp = false;
    std::vector<BYTE> m_pdhBuffer;
};

} // namespace fish::precursor
