#include "TelemetryEngine.h"

#include <ws2tcpip.h>
#include <ws2ipdef.h>
#include <iphlpapi.h>
#include <netioapi.h>
#include <powrprof.h>
#include <pdhmsg.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <cwchar>
#include <unordered_map>

namespace
{

struct ProcessorPowerInformationLocal
{
    ULONG Number;
    ULONG MaxMhz;
    ULONG CurrentMhz;
    ULONG MhzLimit;
    ULONG MaxIdleState;
    ULONG CurrentIdleState;
};

constexpr uint32_t kMinSamplingIntervalMs = 250;
constexpr uint32_t kMaxSamplingIntervalMs = 60000;

std::wstring FormatAdapterLuidToken(LUID luid)
{
    wchar_t buf[64]{};
    swprintf_s(buf, L"luid_0x%08X_0x%08X", static_cast<unsigned int>(luid.HighPart), static_cast<unsigned int>(luid.LowPart));
    return std::wstring(buf);
}

std::wstring ExtractEngineTypeKey(const wchar_t* instanceName)
{
    if (!instanceName)
        return L"default";

    const wchar_t* engType = wcsstr(instanceName, L"engtype_");
    if (!engType)
        return L"default";

    engType += 8;
    const wchar_t* end = wcschr(engType, L'_');
    if (end)
        return std::wstring(engType, static_cast<size_t>(end - engType));

    return std::wstring(engType);
}

bool ContainsCaseInsensitive(const wchar_t* haystack, const std::wstring& needle)
{
    if (!haystack || needle.empty())
        return false;

    const size_t needleLen = needle.size();
    for (const wchar_t* p = haystack; *p != L'\0'; ++p)
    {
        if (_wcsnicmp(p, needle.c_str(), needleLen) == 0)
            return true;
    }
    return false;
}

} // namespace

namespace fish::precursor
{

TelemetryEngine::TelemetryEngine(uint32_t samplingIntervalMs)
{
    const uint32_t clamped = std::clamp(samplingIntervalMs, kMinSamplingIntervalMs, kMaxSamplingIntervalMs);
    m_samplingIntervalMs.store(clamped, std::memory_order_relaxed);

    SYSTEM_INFO sysInfo{};
    GetNativeSystemInfo(&sysInfo);
    m_logicalCores = sysInfo.dwNumberOfProcessors > 0 ? sysInfo.dwNumberOfProcessors : 1;
    m_powerInfoBuffer.resize(static_cast<size_t>(m_logicalCores) * sizeof(ProcessorPowerInformationLocal));

    InitGpuAdapter();
    InitPdhCounters();
    PrimeNetworkBaseline();

    // Prime baseline counters so first real sample has a valid delta.
    FILETIME idle{}, kernel{}, user{};
    if (GetSystemTimes(&idle, &kernel, &user))
    {
        m_prevIdle = FileTimeToUint64(idle);
        m_prevKernel = FileTimeToUint64(kernel);
        m_prevUser = FileTimeToUint64(user);
        m_hasPrevCpuTimes = true;
    }

    FpSystemPerfSnapshot initial{};
    PerformSample(initial);
    {
        AcquireSRWLockExclusive(&m_snapshotLock);
        m_latestSnapshot = initial;
        ReleaseSRWLockExclusive(&m_snapshotLock);
    }

    m_wakeEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    m_workerThread = CreateThread(nullptr, 0, WorkerThreadProc, this, 0, nullptr);
}

TelemetryEngine::~TelemetryEngine()
{
    m_stopRequested.store(true, std::memory_order_release);
    if (m_wakeEvent)
    {
        SetEvent(m_wakeEvent);
    }

    if (m_workerThread)
    {
        WaitForSingleObject(m_workerThread, 3000);
        CloseHandle(m_workerThread);
        m_workerThread = nullptr;
    }

    if (m_wakeEvent)
    {
        CloseHandle(m_wakeEvent);
        m_wakeEvent = nullptr;
    }

    CleanupPdhCounters();
    m_gpuAdapter.Reset();
}

bool TelemetryEngine::SetSamplingInterval(uint32_t samplingIntervalMs)
{
    const uint32_t clamped = std::clamp(samplingIntervalMs, kMinSamplingIntervalMs, kMaxSamplingIntervalMs);
    m_samplingIntervalMs.store(clamped, std::memory_order_release);
    if (m_wakeEvent)
    {
        SetEvent(m_wakeEvent);
    }
    return true;
}

bool TelemetryEngine::SetPaused(bool paused)
{
    m_paused.store(paused, std::memory_order_release);
    if (m_wakeEvent)
    {
        SetEvent(m_wakeEvent);
    }
    return true;
}

bool TelemetryEngine::GetSnapshot(FpSystemPerfSnapshot* outSnapshot) const
{
    if (!outSnapshot)
        return false;

    AcquireSRWLockShared(&m_snapshotLock);
    *outSnapshot = m_latestSnapshot;
    ReleaseSRWLockShared(&m_snapshotLock);
    return true;
}

bool TelemetryEngine::SampleNow(FpSystemPerfSnapshot* outSnapshot)
{
    FpSystemPerfSnapshot snap{};
    AcquireSRWLockExclusive(&m_sampleLock);
    PerformSample(snap);
    ReleaseSRWLockExclusive(&m_sampleLock);

    AcquireSRWLockExclusive(&m_snapshotLock);
    m_latestSnapshot = snap;
    ReleaseSRWLockExclusive(&m_snapshotLock);

    if (outSnapshot)
    {
        *outSnapshot = snap;
    }
    return true;
}

DWORD WINAPI TelemetryEngine::WorkerThreadProc(LPVOID param)
{
    auto* self = static_cast<TelemetryEngine*>(param);
    if (self)
    {
        self->WorkerLoop();
    }
    return 0;
}

void TelemetryEngine::WorkerLoop()
{
    while (!m_stopRequested.load(std::memory_order_acquire))
    {
        if (m_paused.load(std::memory_order_acquire))
        {
            if (m_wakeEvent)
                WaitForSingleObject(m_wakeEvent, INFINITE);
            else
                Sleep(250);
            continue;
        }

        const uint32_t waitMs = m_samplingIntervalMs.load(std::memory_order_acquire);
        if (m_wakeEvent)
            WaitForSingleObject(m_wakeEvent, waitMs);
        else
            Sleep(waitMs);

        if (m_stopRequested.load(std::memory_order_acquire) || m_paused.load(std::memory_order_acquire))
            continue;

        FpSystemPerfSnapshot snap{};
        AcquireSRWLockExclusive(&m_sampleLock);
        PerformSample(snap);
        ReleaseSRWLockExclusive(&m_sampleLock);

        AcquireSRWLockExclusive(&m_snapshotLock);
        m_latestSnapshot = snap;
        ReleaseSRWLockExclusive(&m_snapshotLock);
    }
}

void TelemetryEngine::PerformSample(FpSystemPerfSnapshot& snapshot)
{
    std::memset(&snapshot, 0, sizeof(snapshot));
    snapshot.StructSize = sizeof(FpSystemPerfSnapshot);
    snapshot.AbiVersion = FP_ENGINE_ABI_VERSION;
    snapshot.Sequence = ++m_sequence;
    snapshot.TimestampUtcMs = GetCurrentUtcMs();

    uint32_t flags = 0;

    if (SampleCpu(snapshot.CpuTotalPercent, snapshot.CpuFrequencyMhz, snapshot.CpuLogicalCores))
    {
        flags |= FP_PERF_FLAG_CPU_VALID;
    }

    if (SampleMemory(snapshot.MemoryUsedPercent, snapshot.MemoryUsedBytes, snapshot.MemoryTotalBytes))
    {
        flags |= FP_PERF_FLAG_MEMORY_VALID;
    }

    bool gpuUtilValid = false;
    bool gpuVramValid = false;
    bool diskValid = false;
    SampleGpuAndDisk(
        snapshot.GpuUtilizationPercent,
        snapshot.GpuVramUsedBytes,
        snapshot.GpuVramTotalBytes,
        gpuUtilValid,
        gpuVramValid,
        snapshot.DiskReadBytesPerSec,
        snapshot.DiskWriteBytesPerSec,
        diskValid);
    if (gpuUtilValid)
        flags |= FP_PERF_FLAG_GPU_UTIL_VALID;
    if (gpuVramValid)
        flags |= FP_PERF_FLAG_GPU_VRAM_VALID;
    if (diskValid)
        flags |= FP_PERF_FLAG_DISK_VALID;

    if (SampleNetwork(snapshot.NetworkRxBytesPerSec, snapshot.NetworkTxBytesPerSec))
    {
        flags |= FP_PERF_FLAG_NET_VALID;
    }

    snapshot.GpuAvailable = (m_gpuAdapter != nullptr || gpuUtilValid || gpuVramValid) ? 1u : 0u;
    snapshot.Flags = flags;
    wcsncpy_s(snapshot.GpuName, m_gpuName, _TRUNCATE);
}

void TelemetryEngine::InitGpuAdapter()
{
    Microsoft::WRL::ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))) || !factory)
        return;

    Microsoft::WRL::ComPtr<IDXGIAdapter3> bestAdapter;
    DXGI_ADAPTER_DESC1 bestDesc{};
    uint64_t bestScore = 0;
    bool foundAny = false;

    for (UINT idx = 0;; ++idx)
    {
        Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter1;
        if (factory->EnumAdapters1(idx, &adapter1) == DXGI_ERROR_NOT_FOUND)
            break;
        if (!adapter1)
            continue;

        DXGI_ADAPTER_DESC1 desc{};
        if (FAILED(adapter1->GetDesc1(&desc)))
            continue;

        if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
            continue;

        Microsoft::WRL::ComPtr<IDXGIAdapter3> adapter3;
        if (FAILED(adapter1.As(&adapter3)) || !adapter3)
            continue;

        // Prefer discrete GPUs with larger dedicated VRAM; fallback to shared system memory for iGPUs.
        const uint64_t dedicated = static_cast<uint64_t>(desc.DedicatedVideoMemory);
        const uint64_t shared = static_cast<uint64_t>(desc.SharedSystemMemory);
        const uint64_t score = dedicated > 0 ? (dedicated + (1ull << 40)) : shared;

        if (!foundAny || score > bestScore)
        {
            bestScore = score;
            bestAdapter = adapter3;
            bestDesc = desc;
            foundAny = true;
        }
    }

    if (foundAny && bestAdapter)
    {
        m_gpuAdapter = bestAdapter;
        m_gpuLuid = bestDesc.AdapterLuid;
        m_hasGpuLuid = true;
        m_gpuDedicatedTotalBytes = static_cast<uint64_t>(bestDesc.DedicatedVideoMemory);
        m_gpuIsDedicated = m_gpuDedicatedTotalBytes > 0;
        wcsncpy_s(m_gpuName, bestDesc.Description, _TRUNCATE);
        m_gpuLuidToken = FormatAdapterLuidToken(m_gpuLuid);
    }
}

void TelemetryEngine::InitPdhCounters()
{
    if (PdhOpenQueryW(nullptr, 0, &m_pdhQuery) != ERROR_SUCCESS)
    {
        m_pdhQuery = nullptr;
        return;
    }

    bool anyAdded = false;

    if (PdhAddEnglishCounterW(
            m_pdhQuery,
            L"\\GPU Engine(*)\\Utilization Percentage",
            0,
            &m_pdhGpuCounter) == ERROR_SUCCESS)
    {
        anyAdded = true;
    }
    else
    {
        m_pdhGpuCounter = nullptr;
    }

    if (PdhAddEnglishCounterW(
            m_pdhQuery,
            L"\\PhysicalDisk(_Total)\\Disk Read Bytes/sec",
            0,
            &m_pdhDiskReadCounter) == ERROR_SUCCESS)
    {
        anyAdded = true;
    }
    else
    {
        m_pdhDiskReadCounter = nullptr;
    }

    if (PdhAddEnglishCounterW(
            m_pdhQuery,
            L"\\PhysicalDisk(_Total)\\Disk Write Bytes/sec",
            0,
            &m_pdhDiskWriteCounter) == ERROR_SUCCESS)
    {
        anyAdded = true;
    }
    else
    {
        m_pdhDiskWriteCounter = nullptr;
    }

    if (!anyAdded)
    {
        CleanupPdhCounters();
        return;
    }

    if (PdhCollectQueryData(m_pdhQuery) == ERROR_SUCCESS)
    {
        m_pdhWarmedUp = true;
    }
}

void TelemetryEngine::CleanupPdhCounters()
{
    if (m_pdhQuery)
    {
        PdhCloseQuery(m_pdhQuery);
        m_pdhQuery = nullptr;
        m_pdhGpuCounter = nullptr;
        m_pdhDiskReadCounter = nullptr;
        m_pdhDiskWriteCounter = nullptr;
        m_pdhWarmedUp = false;
    }
}

void TelemetryEngine::PrimeNetworkBaseline()
{
    uint64_t dummyRx = 0;
    uint64_t dummyTx = 0;
    SampleNetwork(dummyRx, dummyTx);
}

bool TelemetryEngine::SampleCpu(double& outPercent, uint32_t& outFreqMhz, uint32_t& outLogicalCores)
{
    outLogicalCores = m_logicalCores;
    outFreqMhz = 0;
    outPercent = 0.0;

    if (!m_powerInfoBuffer.empty())
    {
        const LONG status = CallNtPowerInformation(
            ProcessorInformation,
            nullptr,
            0,
            m_powerInfoBuffer.data(),
            static_cast<ULONG>(m_powerInfoBuffer.size()));
        if (status == 0)
        {
            const auto* infos = reinterpret_cast<const ProcessorPowerInformationLocal*>(m_powerInfoBuffer.data());
            uint64_t sumCurrent = 0;
            uint64_t sumMax = 0;
            uint32_t currentCount = 0;
            for (uint32_t i = 0; i < m_logicalCores; ++i)
            {
                if (infos[i].CurrentMhz > 0)
                {
                    sumCurrent += infos[i].CurrentMhz;
                    ++currentCount;
                }
                sumMax += infos[i].MaxMhz;
            }

            if (currentCount > 0)
                outFreqMhz = static_cast<uint32_t>(sumCurrent / currentCount);
            else if (m_logicalCores > 0)
                outFreqMhz = static_cast<uint32_t>(sumMax / m_logicalCores);
        }
    }

    FILETIME idleFt{}, kernelFt{}, userFt{};
    if (!GetSystemTimes(&idleFt, &kernelFt, &userFt))
        return false;

    const uint64_t idle = FileTimeToUint64(idleFt);
    const uint64_t kernel = FileTimeToUint64(kernelFt);
    const uint64_t user = FileTimeToUint64(userFt);

    if (!m_hasPrevCpuTimes)
    {
        m_prevIdle = idle;
        m_prevKernel = kernel;
        m_prevUser = user;
        m_hasPrevCpuTimes = true;
        outPercent = 0.0;
        return true;
    }

    const uint64_t deltaIdle = idle >= m_prevIdle ? (idle - m_prevIdle) : 0;
    const uint64_t deltaKernel = kernel >= m_prevKernel ? (kernel - m_prevKernel) : 0;
    const uint64_t deltaUser = user >= m_prevUser ? (user - m_prevUser) : 0;

    m_prevIdle = idle;
    m_prevKernel = kernel;
    m_prevUser = user;

    const uint64_t total = deltaKernel + deltaUser;
    if (total == 0)
    {
        outPercent = 0.0;
        return true;
    }

    const uint64_t busy = total > deltaIdle ? (total - deltaIdle) : 0;
    outPercent = std::clamp((static_cast<double>(busy) * 100.0) / static_cast<double>(total), 0.0, 100.0);
    return true;
}

bool TelemetryEngine::SampleMemory(double& outPercent, uint64_t& outUsedBytes, uint64_t& outTotalBytes)
{
    MEMORYSTATUSEX mem{};
    mem.dwLength = sizeof(mem);
    if (!GlobalMemoryStatusEx(&mem))
        return false;

    outTotalBytes = mem.ullTotalPhys;
    outUsedBytes = mem.ullTotalPhys >= mem.ullAvailPhys ? (mem.ullTotalPhys - mem.ullAvailPhys) : 0;
    outPercent = outTotalBytes > 0
        ? std::clamp((static_cast<double>(outUsedBytes) * 100.0) / static_cast<double>(outTotalBytes), 0.0, 100.0)
        : 0.0;
    return true;
}

void TelemetryEngine::SampleGpuAndDisk(
    double& outGpuUtilPercent,
    uint64_t& outVramUsed,
    uint64_t& outVramTotal,
    bool& outGpuUtilValid,
    bool& outVramValid,
    uint64_t& outDiskReadBps,
    uint64_t& outDiskWriteBps,
    bool& outDiskValid)
{
    outGpuUtilPercent = 0.0;
    outVramUsed = 0;
    outVramTotal = 0;
    outGpuUtilValid = false;
    outVramValid = false;
    outDiskReadBps = 0;
    outDiskWriteBps = 0;
    outDiskValid = false;

    // 1. DXGI VRAM usage & total
    if (m_gpuAdapter)
    {
        DXGI_QUERY_VIDEO_MEMORY_INFO localInfo{};
        if (SUCCEEDED(m_gpuAdapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &localInfo)))
        {
            outVramUsed = localInfo.CurrentUsage;
            outVramTotal = m_gpuIsDedicated
                ? m_gpuDedicatedTotalBytes
                : (localInfo.Budget > 0 ? localInfo.Budget : m_gpuDedicatedTotalBytes);
            if (outVramTotal > 0 || outVramUsed > 0)
            {
                outVramValid = true;
            }
        }
    }

    // 2. Shared PDH collection for GPU Engine Utilization & PhysicalDisk I/O
    if (!m_pdhQuery)
        return;

    if (PdhCollectQueryData(m_pdhQuery) != ERROR_SUCCESS)
        return;

    if (!m_pdhWarmedUp)
    {
        m_pdhWarmedUp = true;
        return;
    }

    // 2a. PhysicalDisk Read / Write throughput
    if (m_pdhDiskReadCounter || m_pdhDiskWriteCounter)
    {
        bool readOk = false;
        bool writeOk = false;

        if (m_pdhDiskReadCounter)
        {
            PDH_FMT_COUNTERVALUE readVal{};
            if (PdhGetFormattedCounterValue(m_pdhDiskReadCounter, PDH_FMT_DOUBLE, nullptr, &readVal) == ERROR_SUCCESS &&
                (readVal.CStatus == ERROR_SUCCESS || readVal.CStatus == PDH_CSTATUS_NEW_DATA) &&
                std::isfinite(readVal.doubleValue))
            {
                outDiskReadBps = readVal.doubleValue > 0.0 ? static_cast<uint64_t>(readVal.doubleValue) : 0ull;
                readOk = true;
            }
        }

        if (m_pdhDiskWriteCounter)
        {
            PDH_FMT_COUNTERVALUE writeVal{};
            if (PdhGetFormattedCounterValue(m_pdhDiskWriteCounter, PDH_FMT_DOUBLE, nullptr, &writeVal) == ERROR_SUCCESS &&
                (writeVal.CStatus == ERROR_SUCCESS || writeVal.CStatus == PDH_CSTATUS_NEW_DATA) &&
                std::isfinite(writeVal.doubleValue))
            {
                outDiskWriteBps = writeVal.doubleValue > 0.0 ? static_cast<uint64_t>(writeVal.doubleValue) : 0ull;
                writeOk = true;
            }
        }

        outDiskValid = readOk || writeOk;
    }

    // 2b. PDH GPU Engine Utilization (Task Manager style: sum per engine type, take max across engine types)
    if (!m_pdhGpuCounter)
        return;

    DWORD bufferSize = 0;
    DWORD itemCount = 0;
    PDH_STATUS status = PdhGetFormattedCounterArrayW(
        m_pdhGpuCounter,
        PDH_FMT_DOUBLE,
        &bufferSize,
        &itemCount,
        nullptr);

    if (status != static_cast<PDH_STATUS>(PDH_MORE_DATA) || bufferSize == 0)
    {
        if (status == ERROR_SUCCESS)
        {
            outGpuUtilPercent = 0.0;
            outGpuUtilValid = true;
        }
        return;
    }

    if (m_pdhBuffer.size() < bufferSize)
    {
        m_pdhBuffer.resize(bufferSize);
    }

    auto* items = reinterpret_cast<PDH_FMT_COUNTERVALUE_ITEM_W*>(m_pdhBuffer.data());
    status = PdhGetFormattedCounterArrayW(
        m_pdhGpuCounter,
        PDH_FMT_DOUBLE,
        &bufferSize,
        &itemCount,
        items);

    if (status != ERROR_SUCCESS)
        return;

    std::unordered_map<std::wstring, double> perEngineSum;
    bool matchedSelectedAdapter = false;

    for (DWORD i = 0; i < itemCount; ++i)
    {
        const auto& item = items[i];
        if (item.FmtValue.CStatus != ERROR_SUCCESS && item.FmtValue.CStatus != PDH_CSTATUS_NEW_DATA)
            continue;
        if (!item.szName)
            continue;
        if (m_hasGpuLuid && !ContainsCaseInsensitive(item.szName, m_gpuLuidToken))
            continue;

        matchedSelectedAdapter = true;
        const double val = item.FmtValue.doubleValue;
        if (std::isfinite(val) && val > 0.0)
        {
            perEngineSum[ExtractEngineTypeKey(item.szName)] += val;
        }
    }

    // Fallback: if selected adapter LUID had no matching PDH counters (e.g. headless/RDP), aggregate all adapters.
    if (!matchedSelectedAdapter)
    {
        for (DWORD i = 0; i < itemCount; ++i)
        {
            const auto& item = items[i];
            if (item.FmtValue.CStatus != ERROR_SUCCESS && item.FmtValue.CStatus != PDH_CSTATUS_NEW_DATA)
                continue;
            if (!item.szName)
                continue;

            const double val = item.FmtValue.doubleValue;
            if (std::isfinite(val) && val > 0.0)
            {
                perEngineSum[ExtractEngineTypeKey(item.szName)] += val;
            }
        }
    }

    double maxEngineUtil = 0.0;
    for (const auto& [_, sum] : perEngineSum)
    {
        if (sum > maxEngineUtil)
            maxEngineUtil = sum;
    }

    outGpuUtilPercent = std::clamp(maxEngineUtil, 0.0, 100.0);
    outGpuUtilValid = true;
}

bool TelemetryEngine::SampleNetwork(uint64_t& outRxBytesPerSec, uint64_t& outTxBytesPerSec)
{
    outRxBytesPerSec = m_lastNetRxBps;
    outTxBytesPerSec = m_lastNetTxBps;

    PMIB_IF_TABLE2 table = nullptr;
    if (GetIfTable2(&table) != NO_ERROR || !table)
        return false;

    uint64_t totalIn = 0;
    uint64_t totalOut = 0;
    for (ULONG i = 0; i < table->NumEntries; ++i)
    {
        const MIB_IF_ROW2& row = table->Table[i];
        if (row.OperStatus != IfOperStatusUp)
            continue;
        if (row.Type == IF_TYPE_SOFTWARE_LOOPBACK || row.Type == IF_TYPE_TUNNEL)
            continue;
        if (row.InterfaceAndOperStatusFlags.FilterInterface)
            continue;

        totalIn += row.InOctets;
        totalOut += row.OutOctets;
    }

    FreeMibTable(table);

    const uint64_t nowTick = GetTickCount64();
    if (!m_hasPrevNetCounters)
    {
        m_prevNetInBytes = totalIn;
        m_prevNetOutBytes = totalOut;
        m_prevNetTickMs = nowTick;
        m_hasPrevNetCounters = true;
        outRxBytesPerSec = 0;
        outTxBytesPerSec = 0;
        return true;
    }

    const uint64_t deltaMs = nowTick >= m_prevNetTickMs ? (nowTick - m_prevNetTickMs) : 0;
    if (deltaMs < 50)
    {
        outRxBytesPerSec = m_lastNetRxBps;
        outTxBytesPerSec = m_lastNetTxBps;
        return true;
    }

    const uint64_t deltaIn = totalIn >= m_prevNetInBytes ? (totalIn - m_prevNetInBytes) : 0;
    const uint64_t deltaOut = totalOut >= m_prevNetOutBytes ? (totalOut - m_prevNetOutBytes) : 0;

    m_prevNetInBytes = totalIn;
    m_prevNetOutBytes = totalOut;
    m_prevNetTickMs = nowTick;

    m_lastNetRxBps = static_cast<uint64_t>((static_cast<double>(deltaIn) * 1000.0) / static_cast<double>(deltaMs));
    m_lastNetTxBps = static_cast<uint64_t>((static_cast<double>(deltaOut) * 1000.0) / static_cast<double>(deltaMs));

    outRxBytesPerSec = m_lastNetRxBps;
    outTxBytesPerSec = m_lastNetTxBps;
    return true;
}

uint64_t TelemetryEngine::FileTimeToUint64(const FILETIME& ft)
{
    ULARGE_INTEGER uli{};
    uli.LowPart = ft.dwLowDateTime;
    uli.HighPart = ft.dwHighDateTime;
    return uli.QuadPart;
}

uint64_t TelemetryEngine::GetCurrentUtcMs()
{
    FILETIME ft{};
    GetSystemTimeAsFileTime(&ft);
    const uint64_t ticks100ns = FileTimeToUint64(ft);
    constexpr uint64_t kEpochDiff100ns = 116444736000000000ull;
    return ticks100ns > kEpochDiff100ns ? (ticks100ns - kEpochDiff100ns) / 10000ull : 0ull;
}

} // namespace fish::precursor

extern "C"
{

FP_ENGINE_API uint32_t __cdecl fp_engine_get_abi_version(void)
{
    return FP_ENGINE_ABI_VERSION;
}

FP_ENGINE_API FpEngineHandle __cdecl fp_engine_create(uint32_t samplingIntervalMs)
{
    try
    {
        return new fish::precursor::TelemetryEngine(samplingIntervalMs);
    }
    catch (...)
    {
        return nullptr;
    }
}

FP_ENGINE_API void __cdecl fp_engine_destroy(FpEngineHandle handle)
{
    if (!handle)
        return;

    auto* engine = static_cast<fish::precursor::TelemetryEngine*>(handle);
    delete engine;
}

FP_ENGINE_API int32_t __cdecl fp_engine_set_sampling_interval(FpEngineHandle handle, uint32_t samplingIntervalMs)
{
    if (!handle)
        return 0;

    auto* engine = static_cast<fish::precursor::TelemetryEngine*>(handle);
    return engine->SetSamplingInterval(samplingIntervalMs) ? 1 : 0;
}

FP_ENGINE_API int32_t __cdecl fp_engine_set_paused(FpEngineHandle handle, int32_t paused)
{
    if (!handle)
        return 0;

    auto* engine = static_cast<fish::precursor::TelemetryEngine*>(handle);
    return engine->SetPaused(paused != 0) ? 1 : 0;
}

FP_ENGINE_API int32_t __cdecl fp_engine_get_perf_snapshot(FpEngineHandle handle, FpSystemPerfSnapshot* outSnapshot)
{
    if (!handle || !outSnapshot)
        return 0;

    auto* engine = static_cast<fish::precursor::TelemetryEngine*>(handle);
    return engine->GetSnapshot(outSnapshot) ? 1 : 0;
}

FP_ENGINE_API int32_t __cdecl fp_engine_sample_now(FpEngineHandle handle, FpSystemPerfSnapshot* outSnapshot)
{
    if (!handle || !outSnapshot)
        return 0;

    auto* engine = static_cast<fish::precursor::TelemetryEngine*>(handle);
    return engine->SampleNow(outSnapshot) ? 1 : 0;
}

} // extern "C"
