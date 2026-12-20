#include "DesktopFilterHook.h"
#include "SharedProtocol.h"

#include <ObjBase.h>
#include <Ole2.h>
#include <OleAuto.h>
#include <CommCtrl.h>
#include <ExDisp.h>
#include <ShlObj.h>
#include <Shlwapi.h>
#include <algorithm>
#include <atomic>
#include <cwctype>
#include <string>
#include <unordered_set>
#include <vector>

namespace FishZeta::Concertante
{
    namespace
    {
        constexpr UINT_PTR kSubclassId = 0x465A4446u;
        constexpr int kMaxSeqlockRetries = 8;

        HMODULE g_selfModule = nullptr;
        HMODULE g_pinnedRef = nullptr;

        UINT g_wmAttach = 0;
        UINT g_wmSync = 0;
        UINT g_wmDetach = 0;
        UINT g_wmClearSel = 0;

        HWND g_defViewHwnd = nullptr;
        HWND g_listViewHwnd = nullptr;
        bool g_defViewSubclassed = false;
        bool g_listViewSubclassed = false;
        std::atomic<bool> g_attached{ false };
        std::atomic<bool> g_detaching{ false };

        HANDLE g_mapHandle = nullptr;
        const uint8_t* g_mapView = nullptr;

        HANDLE g_stopWatchEvent = nullptr;
        HANDLE g_watchThread = nullptr;

        bool g_enabled = false;
        uint32_t g_lastGeneration = 0;
        std::unordered_set<std::wstring> g_hiddenKeys;
        bool g_indexCacheDirty = true;
        std::unordered_set<int> g_hiddenIndices;

        std::wstring NormalizeKey(const wchar_t* raw)
        {
            if (raw == nullptr || raw[0] == L'\0')
                return {};

            std::wstring key;
            if (raw[0] == L':' && raw[1] == L':')
            {
                key = L"shell:::";
                key += (raw + 2);
            }
            else
            {
                key = raw;
            }

            while (!key.empty() && (key.back() == L'\\' || key.back() == L'/'))
                key.pop_back();

            std::transform(key.begin(), key.end(), key.begin(), [](wchar_t ch) {
                return static_cast<wchar_t>(std::towlower(ch));
            });
            return key;
        }

        bool EnsureMappingOpen() noexcept
        {
            if (g_mapView != nullptr)
                return true;

            g_mapHandle = OpenFileMappingW(FILE_MAP_READ, FALSE, kSharedMemoryName);
            if (g_mapHandle == nullptr)
                return false;

            g_mapView = static_cast<const uint8_t*>(
                MapViewOfFile(g_mapHandle, FILE_MAP_READ, 0, 0, kSharedMemoryCapacityBytes));
            if (g_mapView == nullptr)
            {
                CloseHandle(g_mapHandle);
                g_mapHandle = nullptr;
                return false;
            }

            return true;
        }

        void CloseMapping() noexcept
        {
            if (g_mapView != nullptr)
            {
                UnmapViewOfFile(g_mapView);
                g_mapView = nullptr;
            }
            if (g_mapHandle != nullptr)
            {
                CloseHandle(g_mapHandle);
                g_mapHandle = nullptr;
            }
        }

        bool ReloadSharedFilter() noexcept
        {
            if (!EnsureMappingOpen())
            {
                g_enabled = false;
                g_hiddenKeys.clear();
                g_indexCacheDirty = true;
                return false;
            }

            const auto* header = reinterpret_cast<const DesktopFilterSharedHeader*>(g_mapView);
            for (int attempt = 0; attempt < kMaxSeqlockRetries; ++attempt)
            {
                const uint32_t gen1 = header->Generation;
                std::atomic_thread_fence(std::memory_order_acquire);

                if (header->Magic != kProtocolMagic || header->Version != kProtocolVersion)
                    return false;

                if ((gen1 & 1u) != 0)
                    continue;

                const uint32_t flags = header->Flags;
                const uint32_t payloadBytes = header->PayloadBytes;
                const size_t maxPayload = kSharedMemoryCapacityBytes - sizeof(DesktopFilterSharedHeader);
                if (payloadBytes > maxPayload)
                    return false;

                std::unordered_set<std::wstring> nextKeys;
                if ((flags & kFlagEnabled) != 0 && payloadBytes > 0)
                {
                    const auto* chars = reinterpret_cast<const wchar_t*>(g_mapView + sizeof(DesktopFilterSharedHeader));
                    const size_t charCount = payloadBytes / sizeof(wchar_t);
                    size_t start = 0;
                    for (size_t i = 0; i < charCount; ++i)
                    {
                        if (chars[i] == L'\0')
                        {
                            if (i > start)
                            {
                                std::wstring key(chars + start, i - start);
                                nextKeys.insert(std::move(key));
                            }
                            start = i + 1;
                        }
                    }
                }

                std::atomic_thread_fence(std::memory_order_acquire);
                const uint32_t gen2 = header->Generation;
                if (gen1 == gen2)
                {
                    g_enabled = (flags & kFlagEnabled) != 0 && !nextKeys.empty();
                    g_lastGeneration = gen1;
                    g_hiddenKeys = std::move(nextKeys);
                    g_indexCacheDirty = true;
                    return true;
                }
            }

            return false;
        }

        bool QueryDesktopFolderView(IFolderView** outFolderView, IShellFolder** outFolder) noexcept
        {
            *outFolderView = nullptr;
            *outFolder = nullptr;

            IShellWindows* shellWindows = nullptr;
            HRESULT hr = CoCreateInstance(CLSID_ShellWindows, nullptr, CLSCTX_LOCAL_SERVER | CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&shellWindows));
            if (FAILED(hr) || shellWindows == nullptr)
                return false;

            VARIANT emptyLoc{};
            VariantInit(&emptyLoc);
            long hwndOut = 0;
            IDispatch* desktopDisp = nullptr;
            hr = shellWindows->FindWindowSW(&emptyLoc, &emptyLoc, SWC_DESKTOP, &hwndOut, SWFO_NEEDDISPATCH, &desktopDisp);
            shellWindows->Release();
            if (FAILED(hr) || desktopDisp == nullptr)
                return false;

            IServiceProvider* sp = nullptr;
            hr = desktopDisp->QueryInterface(IID_PPV_ARGS(&sp));
            desktopDisp->Release();
            if (FAILED(hr) || sp == nullptr)
                return false;

            IShellBrowser* browser = nullptr;
            hr = sp->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&browser));
            sp->Release();
            if (FAILED(hr) || browser == nullptr)
                return false;

            IShellView* shellView = nullptr;
            hr = browser->QueryActiveShellView(&shellView);
            browser->Release();
            if (FAILED(hr) || shellView == nullptr)
                return false;

            IFolderView* folderView = nullptr;
            hr = shellView->QueryInterface(IID_PPV_ARGS(&folderView));
            shellView->Release();
            if (FAILED(hr) || folderView == nullptr)
                return false;

            IShellFolder* desktopFolder = nullptr;
            hr = folderView->GetFolder(IID_PPV_ARGS(&desktopFolder));
            if (FAILED(hr) || desktopFolder == nullptr)
            {
                folderView->Release();
                return false;
            }

            *outFolderView = folderView;
            *outFolder = desktopFolder;
            return true;
        }

        void RebuildHiddenIndexCacheIfDirty() noexcept
        {
            if (!g_indexCacheDirty)
                return;

            g_indexCacheDirty = false;
            g_hiddenIndices.clear();

            if (!g_enabled || g_hiddenKeys.empty() || g_listViewHwnd == nullptr)
                return;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!QueryDesktopFolderView(&folderView, &desktopFolder))
                return;

            int itemCount = 0;
            if (SUCCEEDED(folderView->ItemCount(SVGIO_ALLVIEW, &itemCount)) && itemCount > 0)
            {
                wchar_t buffer[2048]{};
                for (int i = 0; i < itemCount; ++i)
                {
                    PITEMID_CHILD pidl = nullptr;
                    if (FAILED(folderView->Item(i, &pidl)) || pidl == nullptr)
                        continue;

                    STRRET strret{};
                    if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret)))
                    {
                        if (SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
                        {
                            auto key = NormalizeKey(buffer);
                            if (!key.empty() && g_hiddenKeys.find(key) != g_hiddenKeys.end())
                                g_hiddenIndices.insert(i);
                        }
                    }

                    CoTaskMemFree(pidl);
                }
            }

            desktopFolder->Release();
            folderView->Release();
        }

        bool IsHiddenIndex(int index) noexcept
        {
            if (!g_enabled || index < 0)
                return false;
            RebuildHiddenIndexCacheIfDirty();
            return g_hiddenIndices.find(index) != g_hiddenIndices.end();
        }

        void RepaintListView(HWND listView) noexcept
        {
            if (listView != nullptr && IsWindow(listView))
                RedrawWindow(listView, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_UPDATENOW);
        }

        void ClearHiddenSelectionAndFocus() noexcept
        {
            if (g_listViewHwnd == nullptr || g_hiddenIndices.empty())
                return;

            constexpr UINT kMask = LVIS_SELECTED | LVIS_FOCUSED;
            for (int idx : g_hiddenIndices)
            {
                LVITEMW lvi{};
                lvi.stateMask = kMask;
                lvi.state = 0;
                SendMessageW(g_listViewHwnd, LVM_SETITEMSTATE, static_cast<WPARAM>(idx), reinterpret_cast<LPARAM>(&lvi));
            }
        }

        void ClearAllSelection() noexcept
        {
            if (g_listViewHwnd == nullptr)
                return;

            LVITEMW lvi{};
            lvi.stateMask = LVIS_SELECTED;
            lvi.state = 0;
            SendMessageW(g_listViewHwnd, LVM_SETITEMSTATE, static_cast<WPARAM>(-1), reinterpret_cast<LPARAM>(&lvi));
        }

        int RawHitTest(HWND listViewHwnd, LPARAM mouseLParam) noexcept
        {
            LVHITTESTINFO ht{};
            ht.pt.x = static_cast<short>(LOWORD(mouseLParam));
            ht.pt.y = static_cast<short>(HIWORD(mouseLParam));
            return static_cast<int>(DefSubclassProc(listViewHwnd, LVM_HITTEST, 0, reinterpret_cast<LPARAM>(&ht)));
        }

        DWORD WINAPI DeferredUnloadProc(LPVOID param) noexcept
        {
            auto* mod = static_cast<HMODULE>(param);
            Sleep(60);
            FreeLibraryAndExitThread(mod, 0);
        }

        struct WatchThreadArgs
        {
            DWORD OwnerPid;
            HWND DefViewHwnd;
            HANDLE StopEvent;
        };

        DWORD WINAPI OwnerWatchThreadProc(LPVOID param) noexcept
        {
            auto* args = static_cast<WatchThreadArgs*>(param);
            const DWORD ownerPid = args->OwnerPid;
            const HWND defView = args->DefViewHwnd;
            const HANDLE stopEvent = args->StopEvent;
            delete args;

            HANDLE ownerProcess = OpenProcess(SYNCHRONIZE, FALSE, ownerPid);
            if (ownerProcess != nullptr)
            {
                HANDLE handles[2] = { stopEvent, ownerProcess };
                const DWORD waitResult = WaitForMultipleObjects(2, handles, FALSE, INFINITE);
                CloseHandle(ownerProcess);
                if (waitResult == WAIT_OBJECT_0 + 1 && IsWindow(defView))
                {
                    PostMessageW(defView, g_wmDetach, 0, 0);
                }
            }
            return 0;
        }

        void StopWatchThread() noexcept
        {
            if (g_stopWatchEvent != nullptr)
                SetEvent(g_stopWatchEvent);

            if (g_watchThread != nullptr)
            {
                WaitForSingleObject(g_watchThread, 500);
                CloseHandle(g_watchThread);
                g_watchThread = nullptr;
            }

            if (g_stopWatchEvent != nullptr)
            {
                CloseHandle(g_stopWatchEvent);
                g_stopWatchEvent = nullptr;
            }
        }

        LRESULT CALLBACK DefViewSubclassProc(
            HWND hWnd,
            UINT uMsg,
            WPARAM wParam,
            LPARAM lParam,
            UINT_PTR /*uIdSubclass*/,
            DWORD_PTR /*dwRefData*/)
        {
            if (uMsg == g_wmSync)
            {
                ReloadSharedFilter();
                RebuildHiddenIndexCacheIfDirty();
                ClearHiddenSelectionAndFocus();
                RepaintListView(g_listViewHwnd);
                return 0;
            }

            if (uMsg == g_wmClearSel)
            {
                ClearHiddenSelectionAndFocus();
                return 0;
            }

            if (uMsg == g_wmDetach)
            {
                DetachFromDesktop(true);
                return 0;
            }

            if (uMsg == WM_NCDESTROY)
            {
                DetachFromDesktop(true);
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            if (uMsg == WM_NOTIFY && g_enabled && lParam != 0)
            {
                const auto* nmhdr = reinterpret_cast<const NMHDR*>(lParam);
                if (nmhdr->hwndFrom == g_listViewHwnd)
                {
                    switch (nmhdr->code)
                    {
                    case NM_CUSTOMDRAW:
                    {
                        const auto* cd = reinterpret_cast<const NMLVCUSTOMDRAW*>(lParam);
                        if (cd->nmcd.dwDrawStage == CDDS_PREPAINT)
                        {
                            RebuildHiddenIndexCacheIfDirty();
                            return DefSubclassProc(hWnd, uMsg, wParam, lParam) | CDRF_NOTIFYITEMDRAW;
                        }
                        if ((cd->nmcd.dwDrawStage & CDDS_ITEMPREPAINT) == CDDS_ITEMPREPAINT)
                        {
                            if (IsHiddenIndex(static_cast<int>(cd->nmcd.dwItemSpec)))
                                return CDRF_SKIPDEFAULT;
                        }
                        break;
                    }
                    case LVN_ITEMCHANGING:
                    {
                        const auto* nmlv = reinterpret_cast<const NMLISTVIEW*>(lParam);
                        if (((nmlv->uNewState & (LVIS_SELECTED | LVIS_FOCUSED)) != 0)
                            && IsHiddenIndex(nmlv->iItem))
                        {
                            return TRUE; // Veto selection/focus on hidden fenced items
                        }
                        break;
                    }
                    case LVN_ODSTATECHANGED:
                    {
                        const auto* od = reinterpret_cast<const NMLVODSTATECHANGE*>(lParam);
                        if ((od->uNewState & (LVIS_SELECTED | LVIS_FOCUSED)) != 0)
                        {
                            for (int idx = od->iFrom; idx <= od->iTo; ++idx)
                            {
                                if (IsHiddenIndex(idx))
                                {
                                    PostMessageW(hWnd, g_wmClearSel, 0, 0);
                                    break;
                                }
                            }
                        }
                        break;
                    }
                    case LVN_GETINFOTIPW:
                    {
                        auto* tip = reinterpret_cast<NMLVGETINFOTIPW*>(lParam);
                        if (IsHiddenIndex(tip->iItem))
                        {
                            if (tip->pszText != nullptr && tip->cchTextMax > 0)
                                tip->pszText[0] = L'\0';
                            return 0;
                        }
                        break;
                    }
                    case LVN_HOTTRACK:
                    {
                        auto* nmlv = reinterpret_cast<NMLISTVIEW*>(lParam);
                        if (IsHiddenIndex(nmlv->iItem))
                        {
                            nmlv->iItem = -1;
                            return -1;
                        }
                        break;
                    }
                    case LVN_BEGINDRAG:
                    case LVN_BEGINRDRAG:
                    case LVN_ITEMACTIVATE:
                    case LVN_BEGINLABELEDITW:
                    {
                        const auto* nmlv = reinterpret_cast<const NMLISTVIEW*>(lParam);
                        if (IsHiddenIndex(nmlv->iItem))
                            return (nmhdr->code == LVN_BEGINLABELEDITW) ? TRUE : 0;
                        break;
                    }
                    default:
                        break;
                    }
                }
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        LRESULT CALLBACK ListViewSubclassProc(
            HWND hWnd,
            UINT uMsg,
            WPARAM wParam,
            LPARAM lParam,
            UINT_PTR /*uIdSubclass*/,
            DWORD_PTR /*dwRefData*/)
        {
            if (uMsg == WM_NCDESTROY)
            {
                DetachFromDesktop(true);
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            switch (uMsg)
            {
            case LVM_SETITEMCOUNT:
            case LVM_INSERTITEMW:
            case LVM_INSERTITEMA:
            case LVM_DELETEITEM:
            case LVM_DELETEALLITEMS:
            case LVM_SORTITEMS:
            case LVM_SORTITEMSEX:
                g_indexCacheDirty = true;
                break;

            case LVM_HITTEST:
            case LVM_SUBITEMHITTEST:
            {
                const LRESULT hit = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                if (g_enabled && lParam != 0)
                {
                    auto* ht = reinterpret_cast<LVHITTESTINFO*>(lParam);
                    if (ht->iItem >= 0 && IsHiddenIndex(ht->iItem))
                    {
                        ht->iItem = -1;
                        ht->iSubItem = -1;
                        ht->flags = LVHT_NOWHERE;
                        return -1;
                    }
                }
                return hit;
            }

            case LVM_SETITEMSTATE:
            {
                if (g_enabled && lParam != 0)
                {
                    auto* lvi = reinterpret_cast<LVITEMW*>(lParam);
                    const int targetIdx = static_cast<int>(wParam);
                    if ((lvi->stateMask & (LVIS_SELECTED | LVIS_FOCUSED)) != 0
                        && (lvi->state & (LVIS_SELECTED | LVIS_FOCUSED)) != 0)
                    {
                        if (targetIdx >= 0 && IsHiddenIndex(targetIdx))
                            return FALSE;

                        if (targetIdx == -1)
                        {
                            const LRESULT res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                            ClearHiddenSelectionAndFocus();
                            return res;
                        }
                    }
                }
                break;
            }

            case WM_LBUTTONDBLCLK:
            {
                if (g_enabled && IsHiddenIndex(RawHitTest(hWnd, lParam)))
                    return 0;
                break;
            }

            case WM_LBUTTONDOWN:
            {
                if (g_enabled && IsHiddenIndex(RawHitTest(hWnd, lParam)))
                {
                    if ((wParam & (MK_CONTROL | MK_SHIFT)) == 0)
                        ClearAllSelection();
                    SetFocus(hWnd);
                    return 0;
                }
                break;
            }

            case WM_RBUTTONDOWN:
            {
                if (g_enabled && IsHiddenIndex(RawHitTest(hWnd, lParam)))
                {
                    ClearAllSelection();
                    return 0;
                }
                break;
            }

            case WM_RBUTTONUP:
            {
                if (g_enabled && IsHiddenIndex(RawHitTest(hWnd, lParam)))
                {
                    ClearAllSelection();
                    POINT pt{ static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)) };
                    ClientToScreen(hWnd, &pt);
                    // Forward background context menu request directly to native Explorer SHELLDLL_DefView
                    // so Windows 11 renders its authentic Mica context menu.
                    if (g_defViewHwnd != nullptr)
                        SendMessageW(g_defViewHwnd, WM_CONTEXTMENU, reinterpret_cast<WPARAM>(hWnd), MAKELPARAM(pt.x, pt.y));
                    return 0;
                }
                break;
            }

            default:
                break;
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }
    }

    void InitializeGlobals(HMODULE selfModule) noexcept
    {
        g_selfModule = selfModule;
        g_wmAttach = RegisterWindowMessageW(kMsgAttachName);
        g_wmSync = RegisterWindowMessageW(kMsgSyncName);
        g_wmDetach = RegisterWindowMessageW(kMsgDetachName);
        g_wmClearSel = RegisterWindowMessageW(kMsgClearSelName);
    }

    UINT GetAttachMessage() noexcept { return g_wmAttach; }
    UINT GetSyncMessage() noexcept { return g_wmSync; }
    UINT GetDetachMessage() noexcept { return g_wmDetach; }
    bool IsAttached() noexcept { return g_attached.load(std::memory_order_acquire); }

    bool AttachToDesktop(HWND defViewHwnd, HWND listViewHwnd, DWORD ownerPid) noexcept
    {
        if (defViewHwnd == nullptr || listViewHwnd == nullptr || !IsWindow(defViewHwnd) || !IsWindow(listViewHwnd))
            return false;

        if (g_attached.load(std::memory_order_acquire))
        {
            if (g_defViewHwnd == defViewHwnd && g_listViewHwnd == listViewHwnd)
            {
                ReloadSharedFilter();
                RebuildHiddenIndexCacheIfDirty();
                ClearHiddenSelectionAndFocus();
                RepaintListView(g_listViewHwnd);
                return true;
            }
            DetachFromDesktop(false);
        }

        if (g_pinnedRef == nullptr)
        {
            GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                reinterpret_cast<LPCWSTR>(&AttachToDesktop),
                &g_pinnedRef);
        }

        g_detaching.store(false, std::memory_order_release);
        g_defViewHwnd = defViewHwnd;
        g_listViewHwnd = listViewHwnd;

        ReloadSharedFilter();

        g_defViewSubclassed = SetWindowSubclass(defViewHwnd, DefViewSubclassProc, kSubclassId, 0) != FALSE;
        g_listViewSubclassed = SetWindowSubclass(listViewHwnd, ListViewSubclassProc, kSubclassId, 0) != FALSE;
        if (!g_defViewSubclassed || !g_listViewSubclassed)
        {
            DetachFromDesktop(false);
            return false;
        }

        g_attached.store(true, std::memory_order_release);

        RebuildHiddenIndexCacheIfDirty();
        ClearHiddenSelectionAndFocus();
        RepaintListView(listViewHwnd);

        StopWatchThread();
        if (ownerPid != 0)
        {
            g_stopWatchEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (g_stopWatchEvent != nullptr)
            {
                auto* args = new WatchThreadArgs{ ownerPid, defViewHwnd, g_stopWatchEvent };
                g_watchThread = CreateThread(nullptr, 0, OwnerWatchThreadProc, args, 0, nullptr);
                if (g_watchThread == nullptr)
                {
                    delete args;
                    CloseHandle(g_stopWatchEvent);
                    g_stopWatchEvent = nullptr;
                }
            }
        }

        HANDLE readyEvent = OpenEventW(EVENT_MODIFY_STATE, FALSE, kReadyEventName);
        if (readyEvent != nullptr)
        {
            SetEvent(readyEvent);
            CloseHandle(readyEvent);
        }

        return true;
    }

    void DetachFromDesktop(bool scheduleUnload) noexcept
    {
        bool expected = false;
        if (!g_detaching.compare_exchange_strong(expected, true, std::memory_order_acq_rel))
            return;

        g_enabled = false;
        g_hiddenKeys.clear();
        g_hiddenIndices.clear();
        g_indexCacheDirty = true;

        HWND listView = g_listViewHwnd;
        HWND defView = g_defViewHwnd;

        if (g_listViewSubclassed && listView != nullptr && IsWindow(listView))
            RemoveWindowSubclass(listView, ListViewSubclassProc, kSubclassId);
        if (g_defViewSubclassed && defView != nullptr && IsWindow(defView))
            RemoveWindowSubclass(defView, DefViewSubclassProc, kSubclassId);

        g_listViewSubclassed = false;
        g_defViewSubclassed = false;
        g_defViewHwnd = nullptr;
        g_listViewHwnd = nullptr;
        g_attached.store(false, std::memory_order_release);

        StopWatchThread();
        CloseMapping();

        RepaintListView(listView);

        if (scheduleUnload && g_pinnedRef != nullptr)
        {
            HMODULE modToFree = g_pinnedRef;
            g_pinnedRef = nullptr;
            HANDLE hThread = CreateThread(nullptr, 0, DeferredUnloadProc, modToFree, 0, nullptr);
            if (hThread != nullptr)
                CloseHandle(hThread);
        }

        g_detaching.store(false, std::memory_order_release);
    }
}
