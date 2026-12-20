#include "DesktopFilterHook.h"
#include "SharedProtocol.h"

namespace
{
    HMODULE g_dllModule = nullptr;
    HHOOK g_getMsgHook = nullptr;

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
}

extern "C" BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID /*lpReserved*/)
{
    switch (ul_reason_for_call)
    {
    case DLL_PROCESS_ATTACH:
        g_dllModule = hModule;
        DisableThreadLibraryCalls(hModule);
        FishZeta::Concertante::InitializeGlobals(hModule);
        break;
    case DLL_PROCESS_DETACH:
        break;
    }
    return TRUE;
}

extern "C" __declspec(dllexport) BOOL WINAPI FishZetaHook_Install(HWND defViewHwnd)
{
    if (defViewHwnd == nullptr || !IsWindow(defViewHwnd))
        return FALSE;

    HWND listView = FindWindowExW(defViewHwnd, nullptr, L"SysListView32", L"FolderView");
    if (listView == nullptr)
        listView = FindWindowExW(defViewHwnd, nullptr, L"SysListView32", nullptr);
    if (listView == nullptr)
        return FALSE;

    DWORD processId = 0;
    const DWORD threadId = GetWindowThreadProcessId(defViewHwnd, &processId);
    if (threadId == 0)
        return FALSE;

    if (g_getMsgHook != nullptr)
    {
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = nullptr;
    }

    HANDLE readyEvent = CreateEventW(nullptr, TRUE, FALSE, FishZeta::Concertante::kReadyEventName);
    if (readyEvent != nullptr)
        ResetEvent(readyEvent);

    g_getMsgHook = SetWindowsHookExW(WH_GETMESSAGE, GetMsgProc, g_dllModule, threadId);
    if (g_getMsgHook == nullptr)
    {
        if (readyEvent != nullptr)
            CloseHandle(readyEvent);
        return FALSE;
    }

    const UINT wmAttach = FishZeta::Concertante::GetAttachMessage();
    PostMessageW(defViewHwnd, wmAttach, static_cast<WPARAM>(GetCurrentProcessId()), reinterpret_cast<LPARAM>(listView));

    BOOL ok = FALSE;
    if (readyEvent != nullptr)
    {
        ok = (WaitForSingleObject(readyEvent, 2500) == WAIT_OBJECT_0);
        CloseHandle(readyEvent);
    }

    // Remove transient WH_GETMESSAGE hook once the DLL has self-pinned & subclassed Explorer's desktop view.
    if (g_getMsgHook != nullptr)
    {
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = nullptr;
    }

    return ok;
}

extern "C" __declspec(dllexport) BOOL WINAPI FishZetaHook_Uninstall(HWND defViewHwnd)
{
    if (g_getMsgHook != nullptr)
    {
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = nullptr;
    }

    if (defViewHwnd != nullptr && IsWindow(defViewHwnd))
    {
        PostMessageW(defViewHwnd, FishZeta::Concertante::GetDetachMessage(), 0, 0);
        return TRUE;
    }

    return FALSE;
}
