#include "TelemetryEngine.h"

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
    InitPdhGpuCounter();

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

    CleanupPdhGpuCounter();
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
    SampleGpu(snapshot.GpuUtilizationPercent, snapshot.GpuVramUsedBytes, snapshot.GpuVramTotalBytes, gpuUtilValid, gpuVramValid);
    if (gpuUtilValid)
        flags |= FP_PERF_FLAG_GPU_UTIL_VALID;
    if (gpuVramValid)
        flags |= FP_PERF_FLAG_GPU_VRAM_VALID;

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

void TelemetryEngine::InitPdhGpuCounter()
{
    if (PdhOpenQueryW(nullptr, 0, &m_pdhQuery) != ERROR_SUCCESS)
    {
        m_pdhQuery = nullptr;
        return;
    }

    const PDH_STATUS addStatus = PdhAddEnglishCounterW(
        m_pdhQuery,
        L"\\GPU Engine(*)\\Utilization Percentage",
        0,
        &m_pdhGpuCounter);
    if (addStatus != ERROR_SUCCESS)
    {
        CleanupPdhGpuCounter();
        return;
    }

    if (PdhCollectQueryData(m_pdhQuery) == ERROR_SUCCESS)
    {
        m_pdhWarmedUp = true;
    }
}

void TelemetryEngine::CleanupPdhGpuCounter()
{
    if (m_pdhQuery)
    {
        PdhCloseQuery(m_pdhQuery);
        m_pdhQuery = nullptr;
        m_pdhGpuCounter = nullptr;
        m_pdhWarmedUp = false;
    }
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

void TelemetryEngine::SampleGpu(
    double& outUtilPercent,
    uint64_t& outVramUsed,
    uint64_t& outVramTotal,
    bool& outUtilValid,
    bool& outVramValid)
{
    outUtilPercent = 0.0;
    outVramUsed = 0;
    outVramTotal = 0;
    outUtilValid = false;
    outVramValid = false;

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

    // 2. PDH GPU Engine Utilization (Task Manager style: sum per engine type, take max across engine types)
    if (!m_pdhQuery || !m_pdhGpuCounter)
        return;

    if (PdhCollectQueryData(m_pdhQuery) != ERROR_SUCCESS)
        return;

    if (!m_pdhWarmedUp)
    {
        m_pdhWarmedUp = true;
        return;
    }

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
            outUtilPercent = 0.0;
            outUtilValid = true;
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

    outUtilPercent = std::clamp(maxEngineUtil, 0.0, 100.0);
    outUtilValid = true;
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
