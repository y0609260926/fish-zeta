#include "DesktopFilterHook.h"
#include "SharedProtocol.h"

#include <sddl.h>
#include <cwchar>

namespace
{
    // Allows SYSTEM, Builtin Administrators, Owner, and Interactive User full access at Medium IL
    // so medium-integrity explorer.exe can open events/pipes created by an elevated FishZeta instance.
    constexpr wchar_t kCrossIlSddl[] = L"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;OW)(A;;GA;;;IU)S:(ML;;NW;;;ME)";

    HMODULE g_dllModule = nullptr;
    HHOOK g_getMsgHook = nullptr;
    HANDLE g_ownerWatchPipe = INVALID_HANDLE_VALUE;

    class CrossIlSecurityAttributes final
    {
    public:
        CrossIlSecurityAttributes() noexcept
        {
            if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    kCrossIlSddl,
                    SDDL_REVISION_1,
                    &m_sd,
                    nullptr)
                && m_sd != nullptr)
            {
                m_sa.nLength = sizeof(SECURITY_ATTRIBUTES);
                m_sa.lpSecurityDescriptor = m_sd;
                m_sa.bInheritHandle = FALSE;
                m_valid = true;
            }
        }

        ~CrossIlSecurityAttributes() noexcept
        {
            if (m_sd != nullptr)
            {
                LocalFree(m_sd);
                m_sd = nullptr;
            }
        }

        CrossIlSecurityAttributes(const CrossIlSecurityAttributes&) = delete;
        CrossIlSecurityAttributes& operator=(const CrossIlSecurityAttributes&) = delete;

        SECURITY_ATTRIBUTES* Get() noexcept { return m_valid ? &m_sa : nullptr; }

    private:
        PSECURITY_DESCRIPTOR m_sd = nullptr;
        SECURITY_ATTRIBUTES m_sa{};
        bool m_valid = false;
    };

    void CloseOwnerWatchPipe() noexcept
    {
        if (g_ownerWatchPipe != INVALID_HANDLE_VALUE)
        {
            CloseHandle(g_ownerWatchPipe);
            g_ownerWatchPipe = INVALID_HANDLE_VALUE;
        }
    }

    void EnsureOwnerWatchPipeCreated(SECURITY_ATTRIBUTES* sa) noexcept
    {
        CloseOwnerWatchPipe();

        wchar_t pipeName[128]{};
        _snwprintf_s(
            pipeName,
            _TRUNCATE,
            L"%s%lu",
            FishZeta::Concertante::kOwnerWatchPipePrefix,
            static_cast<unsigned long>(GetCurrentProcessId()));

        g_ownerWatchPipe = CreateNamedPipeW(
            pipeName,
            PIPE_ACCESS_OUTBOUND | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_WAIT,
            1,
            16,
            16,
            0,
            sa);
    }

    LRESULT CALLBACK GetMsgProc(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code >= 0 && wParam == PM_REMOVE && lParam != 0)
        {
            const auto* msg = reinterpret_cast<const MSG*>(lParam);
            if (msg->message == FishZeta::Concertante::GetAttachMessage() && msg->hwnd != nullptr)
            {
                const HWND defView = msg->hwnd;
                HWND listView = reinterpret_cast<HWND>(msg->lParam);
                if (listView == nullptr)
                {
                    listView = FindWindowExW(defView, nullptr, L"SysListView32", L"FolderView");
                    if (listView == nullptr)
                        listView = FindWindowExW(defView, nullptr, L"SysListView32", nullptr);
                }

                const DWORD ownerPid = static_cast<DWORD>(msg->wParam);
                FishZeta::Concertante::AttachToDesktop(defView, listView, ownerPid);
            }
        }

        return CallNextHookEx(nullptr, code, wParam, lParam);
    }

    void FillDiag(
        FishZeta::Concertante::FishZetaInstallDiagnostics* outDiag,
        uint32_t stage,
        DWORD win32Err,
        DWORD pid,
        DWORD tid,
        HWND listView) noexcept
    {
        if (outDiag == nullptr || outDiag->StructSize < sizeof(FishZeta::Concertante::FishZetaInstallDiagnostics))
            return;

        outDiag->FailureStage = stage;
        outDiag->Win32Error = win32Err;
        outDiag->TargetPid = pid;
        outDiag->TargetThreadId = tid;
        outDiag->ResolvedListViewHwnd = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(listView));
    }
}

extern "C" BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID /*lpReserved*/)
{
    switch (ul_reason_for_call)
    {
    case DLL_PROCESS_ATTACH:
        // Loader-lock safe: never invoke USER32/COM functions inside DllMain.
        g_dllModule = hModule;
        DisableThreadLibraryCalls(hModule);
        FishZeta::Concertante::SetSelfModule(hModule);
        break;
    case DLL_PROCESS_DETACH:
        break;
    }
    return TRUE;
}

extern "C" __declspec(dllexport) BOOL WINAPI FishZetaHook_InstallEx(
    HWND defViewHwnd,
    FishZeta::Concertante::FishZetaInstallDiagnostics* outDiag)
{
    using namespace FishZeta::Concertante;
    EnsureGlobalsInitialized();

    if (defViewHwnd == nullptr || !IsWindow(defViewHwnd))
    {
        FillDiag(outDiag, FailStage_FindDesktopWindow, ERROR_INVALID_WINDOW_HANDLE, 0, 0, nullptr);
        return FALSE;
    }

    HWND listView = FindWindowExW(defViewHwnd, nullptr, L"SysListView32", L"FolderView");
    if (listView == nullptr)
        listView = FindWindowExW(defViewHwnd, nullptr, L"SysListView32", nullptr);
    if (listView == nullptr)
    {
        FillDiag(outDiag, FailStage_FindDesktopWindow, GetLastError(), 0, 0, nullptr);
        return FALSE;
    }

    DWORD processId = 0;
    const DWORD threadId = GetWindowThreadProcessId(defViewHwnd, &processId);
    if (threadId == 0)
    {
        FillDiag(outDiag, FailStage_FindDesktopWindow, GetLastError(), 0, 0, listView);
        return FALSE;
    }

    if (g_getMsgHook != nullptr)
    {
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = nullptr;
    }

    CrossIlSecurityAttributes crossIlSa;
    EnsureOwnerWatchPipeCreated(crossIlSa.Get());

    HANDLE readyEvent = CreateEventW(crossIlSa.Get(), TRUE, FALSE, kReadyEventName);
    if (readyEvent != nullptr)
        ResetEvent(readyEvent);

    g_getMsgHook = SetWindowsHookExW(WH_GETMESSAGE, GetMsgProc, g_dllModule, threadId);
    if (g_getMsgHook == nullptr)
    {
        const DWORD hookErr = GetLastError();
        if (readyEvent != nullptr)
            CloseHandle(readyEvent);
        CloseOwnerWatchPipe();
        FillDiag(outDiag, FailStage_SetWindowsHookEx, hookErr, processId, threadId, listView);
        return FALSE;
    }

    const UINT wmAttach = GetAttachMessage();
    if (!PostMessageW(defViewHwnd, wmAttach, static_cast<WPARAM>(GetCurrentProcessId()), reinterpret_cast<LPARAM>(listView)))
    {
        const DWORD postErr = GetLastError();
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = nullptr;
        if (readyEvent != nullptr)
            CloseHandle(readyEvent);
        CloseOwnerWatchPipe();
        FillDiag(outDiag, FailStage_SetWindowsHookEx, postErr, processId, threadId, listView);
        return FALSE;
    }

    BOOL ok = FALSE;
    DWORD waitResult = WAIT_FAILED;
    if (readyEvent != nullptr)
    {
        waitResult = WaitForSingleObject(readyEvent, 3500);
        ok = (waitResult == WAIT_OBJECT_0);
        CloseHandle(readyEvent);
    }

    if (g_getMsgHook != nullptr)
    {
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = nullptr;
    }

    if (!ok)
    {
        CloseOwnerWatchPipe();
        FillDiag(
            outDiag,
            FailStage_WaitReadyTimeout,
            waitResult == WAIT_TIMEOUT ? ERROR_TIMEOUT : GetLastError(),
            processId,
            threadId,
            listView);
        return FALSE;
    }

    FillDiag(outDiag, FailStage_None, ERROR_SUCCESS, processId, threadId, listView);
    return TRUE;
}

extern "C" __declspec(dllexport) BOOL WINAPI FishZetaHook_Install(HWND defViewHwnd)
{
    FishZeta::Concertante::FishZetaInstallDiagnostics diag{};
    diag.StructSize = sizeof(diag);
    return FishZetaHook_InstallEx(defViewHwnd, &diag);
}

extern "C" __declspec(dllexport) BOOL WINAPI FishZetaHook_UninstallEx(
    HWND defViewHwnd,
    DWORD waitTimeoutMs,
    BOOL* outConfirmed)
{
    using namespace FishZeta::Concertante;
    EnsureGlobalsInitialized();

    if (outConfirmed != nullptr)
        *outConfirmed = FALSE;

    if (g_getMsgHook != nullptr)
    {
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = nullptr;
    }

    if (defViewHwnd == nullptr || !IsWindow(defViewHwnd))
    {
        CloseOwnerWatchPipe();
        return FALSE;
    }

    CrossIlSecurityAttributes crossIlSa;
    HANDLE detachedEvent = CreateEventW(crossIlSa.Get(), TRUE, FALSE, kDetachedEventName);
    if (detachedEvent != nullptr)
        ResetEvent(detachedEvent);

    const BOOL posted = PostMessageW(defViewHwnd, GetDetachMessage(), 0, 0);
    if (posted && detachedEvent != nullptr && waitTimeoutMs > 0)
    {
        const DWORD waitRes = WaitForSingleObject(detachedEvent, waitTimeoutMs);
        if (outConfirmed != nullptr)
            *outConfirmed = (waitRes == WAIT_OBJECT_0) ? TRUE : FALSE;
    }

    if (detachedEvent != nullptr)
        CloseHandle(detachedEvent);

    CloseOwnerWatchPipe();
    return posted;
}

extern "C" __declspec(dllexport) BOOL WINAPI FishZetaHook_Uninstall(HWND defViewHwnd)
{
    BOOL confirmed = FALSE;
    return FishZetaHook_UninstallEx(defViewHwnd, 1500, &confirmed);
}
