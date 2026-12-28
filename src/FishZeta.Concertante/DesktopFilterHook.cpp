#include "DesktopFilterHook.h"
#include "DesktopLayoutEngine.h"
#include "SharedProtocol.h"

#include <ObjBase.h>
#include <Ole2.h>
#include <OleAuto.h>
#include <CommCtrl.h>
#include <ExDisp.h>
#include <shellapi.h>
#include <ShlObj.h>
#include <Shlwapi.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <new>
#include <string>
#include <string_view>
#include <vector>

namespace FishZeta::Concertante
{
    namespace
    {
        constexpr UINT_PTR kSubclassId = 0x465A4446u;
        constexpr int kMaxSeqlockRetries = 8;
        constexpr ULONGLONG kIndexCacheMaxAgeMs = 200u;
        constexpr ULONGLONG kRightDragUpdateThrottleMs = 14u;
        constexpr int kDropGridCols = 4;
        constexpr int kDefaultDropStepX = 88;
        constexpr int kDefaultDropStepY = 96;
        constexpr wchar_t kUserFilesKeyLower[] = L"shell:::{59031a47-3f72-44a7-89c5-5595fe6b30ee}";
        constexpr wchar_t kControlPanelKeyLower[] = L"shell:::{5399e694-6ce5-4d6c-8fce-1d8870fdcba0}";
        constexpr wchar_t kControlPanelAltKeyLower[] = L"shell:::{26ee0668-a00a-44d7-9371-beb064c98683}";

        HMODULE g_selfModule = nullptr;
        HMODULE g_pinnedRef = nullptr;
        INIT_ONCE g_globalsInitOnce = INIT_ONCE_STATIC_INIT;

        // FishZeta -> Explorer messages
        UINT g_wmAttach = 0;
        UINT g_wmSync = 0;
        UINT g_wmDetach = 0;
        UINT g_wmClearSel = 0;
        UINT g_wmSnapshot = 0;
        UINT g_wmDeferredRepaint = 0;
        UINT g_wmLayoutRelayout = 0;

        // Explorer -> FishZeta callback messages
        UINT g_wmDesktopDoubleClick = 0;
        UINT g_wmRightDragUpdate = 0;
        UINT g_wmRightDragComplete = 0;
        UINT g_wmRightDragCancel = 0;

        // OLE drag-and-drop clipboard formats produced by FishZeta
        UINT g_cfSourceFence = 0;
        UINT g_cfItemPaths = 0;

        class DesktopDropTargetProxy;

        HWND g_defViewHwnd = nullptr;
        HWND g_listViewHwnd = nullptr;
        HWND g_callbackHwnd = nullptr;
        HWND g_dropTargetHwnd = nullptr;
        DesktopDropTargetProxy* g_dropTargetProxy = nullptr;
        IDropTarget* g_origDropTarget = nullptr;
        bool g_dropTargetReplacedExisting = false;
        bool g_dropTargetInstalled = false;
        bool g_defViewSubclassed = false;
        bool g_listViewSubclassed = false;
        std::atomic<bool> g_attached{ false };
        std::atomic<bool> g_detaching{ false };
        std::atomic<int32_t> g_activeCallbacks{ 0 };
        std::atomic<bool> g_ownerWatchPipeFallback{ false };

        // Filter shared memory (FishZeta -> Explorer)
        HANDLE g_mapHandle = nullptr;
        const uint8_t* g_mapView = nullptr;

        // Event & diagnostics shared memory (Explorer -> FishZeta)
        HANDLE g_eventMapHandle = nullptr;
        uint8_t* g_eventMapView = nullptr;
        uint32_t g_eventGeneration = 0;
        uint32_t g_eventSeq = 0;

        // Snapshot shared memory (bidirectional on demand)
        HANDLE g_snapshotMapHandle = nullptr;
        uint8_t* g_snapshotMapView = nullptr;

        // Cached in-process desktop Shell COM interfaces (Explorer UI STA thread only)
        IShellView* g_cachedShellView = nullptr;
        IFolderView* g_cachedFolderView = nullptr;
        IShellFolder* g_cachedDesktopFolder = nullptr;

        HANDLE g_stopWatchEvent = nullptr;
        HANDLE g_watchThread = nullptr;

        // Diagnostics state (Explorer UI STA thread)
        uint32_t g_hookState = HookState_Detached;
        uint32_t g_lastFailureStage = FailStage_None;
        uint32_t g_lastWin32Error = 0;
        HRESULT g_lastComHResult = S_OK;
        uint32_t g_syncAckSeq = 0;

        // Filter & feature flags (Explorer UI STA thread)
        bool g_filterEnabled = false;
        bool g_doubleClickNotify = false;
        bool g_rightDragCreateFence = false;
        bool g_layoutRelayoutPosted = false;
        uint32_t g_lastGeneration = 0;
        uint32_t g_lastRepositionSeq = 0;
        KeySet g_hiddenKeys;
        DesktopLayoutEngine g_layoutEngine;

        // Track last visible icon drag origin for multi-item drop collision yielding
        bool g_hasLastDragStart = false;
        POINT g_lastDragStartClientPt{};

        // Count-verified, fail-open hidden index cache (Explorer UI STA thread)
        bool g_indexCacheDirty = true;
        bool g_indexCacheValid = false;
        bool g_deferredRepaintPosted = false;
        bool g_clearingSelection = false;
        int g_cachedLvCount = -1;
        ULONGLONG g_lastCacheBuildTick = 0;
        std::vector<uint8_t> g_hiddenMask;
        std::vector<int> g_hiddenIndexList;
        std::wstring g_normalizeScratch;
        std::wstring g_lowercaseScratch;
        std::wstring g_cachedProfileDirLower;

        // Right-drag desktop selection state
        bool g_rDragTracking = false;
        bool g_rDragActive = false;
        POINT g_rDragStartScreen{};
        POINT g_rDragCurrentScreen{};
        ULONGLONG g_rDragLastUpdateTick = 0;

        struct CallbackScopeGuard
        {
            CallbackScopeGuard() noexcept
            {
                g_activeCallbacks.fetch_add(1, std::memory_order_acq_rel);
            }
            ~CallbackScopeGuard() noexcept
            {
                g_activeCallbacks.fetch_sub(1, std::memory_order_acq_rel);
            }
        };

        struct BoolFlagGuard
        {
            bool& Flag;
            explicit BoolFlagGuard(bool& flag) noexcept : Flag(flag) { Flag = true; }
            ~BoolFlagGuard() noexcept { Flag = false; }
        };

        inline uint32_t ReadSeqlockAcquire(const uint32_t* ptr) noexcept
        {
            return static_cast<uint32_t>(ReadAcquire(reinterpret_cast<const volatile LONG*>(ptr)));
        }

        inline void WriteSeqlockRelease(uint32_t* ptr, uint32_t value) noexcept
        {
            WriteRelease(reinterpret_cast<volatile LONG*>(ptr), static_cast<LONG>(value));
        }

        BOOL CALLBACK InitGlobalsOnceProc(PINIT_ONCE /*initOnce*/, PVOID /*param*/, PVOID* /*context*/) noexcept
        {
            g_wmAttach = RegisterWindowMessageW(kMsgAttachName);
            g_wmSync = RegisterWindowMessageW(kMsgSyncName);
            g_wmDetach = RegisterWindowMessageW(kMsgDetachName);
            g_wmClearSel = RegisterWindowMessageW(kMsgClearSelName);
            g_wmSnapshot = RegisterWindowMessageW(kMsgSnapshotName);
            g_wmDeferredRepaint = RegisterWindowMessageW(L"FishZeta.Concertante.DeferredRepaint.v3");
            g_wmLayoutRelayout = RegisterWindowMessageW(L"FishZeta.Concertante.LayoutRelayout.v3");
            g_wmDesktopDoubleClick = RegisterWindowMessageW(kMsgDesktopDoubleClickName);
            g_wmRightDragUpdate = RegisterWindowMessageW(kMsgRightDragUpdateName);
            g_wmRightDragComplete = RegisterWindowMessageW(kMsgRightDragCompleteName);
            g_wmRightDragCancel = RegisterWindowMessageW(kMsgRightDragCancelName);
            g_cfSourceFence = RegisterClipboardFormatW(kClipFormatSourceFence);
            g_cfItemPaths = RegisterClipboardFormatW(kClipFormatItemPaths);
            return TRUE;
        }

        void RecordDiagnosticError(uint32_t stage, DWORD win32Err, HRESULT hr) noexcept
        {
            g_lastFailureStage = stage;
            if (win32Err != 0)
                g_lastWin32Error = win32Err;
            if (FAILED(hr))
                g_lastComHResult = hr;
        }

        void ClearDiagnosticError() noexcept
        {
            g_lastFailureStage = FailStage_None;
            g_lastWin32Error = 0;
            g_lastComHResult = S_OK;
        }

        void NormalizeKeyWithScratch(const wchar_t* raw, std::wstring& out, std::wstring& lowerScratch) noexcept
        {
            out.clear();
            if (raw == nullptr || raw[0] == L'\0')
                return;

            try
            {
                bool isVirtual = false;
                if (raw[0] == L':' && raw[1] == L':')
                {
                    out.assign(L"shell:::");
                    out.append(raw + 2);
                    isVirtual = true;
                }
                else
                {
                    if (raw[0] == L'\\' && raw[1] == L'\\' && raw[2] == L'?' && raw[3] == L'\\')
                        out.assign(raw + 4);
                    else
                        out.assign(raw);

                    if (out.size() >= 8 && _wcsnicmp(out.c_str(), L"shell:::", 8) == 0)
                        isVirtual = true;
                }

                if (!isVirtual)
                {
                    for (wchar_t& ch : out)
                    {
                        if (ch == L'/')
                            ch = L'\\';
                    }
                }

                while (!out.empty() && (out.back() == L'\\' || out.back() == L'/'))
                    out.pop_back();

                if (out.empty())
                    return;

                const int len = static_cast<int>(out.size());
                const int needed = LCMapStringEx(
                    LOCALE_NAME_INVARIANT,
                    LCMAP_LOWERCASE,
                    out.data(),
                    len,
                    nullptr,
                    0,
                    nullptr,
                    nullptr,
                    0);
                if (needed > 0)
                {
                    lowerScratch.resize(static_cast<size_t>(needed));
                    if (LCMapStringEx(
                            LOCALE_NAME_INVARIANT,
                            LCMAP_LOWERCASE,
                            out.data(),
                            len,
                            lowerScratch.data(),
                            needed,
                            nullptr,
                            nullptr,
                            0) == needed)
                    {
                        out.swap(lowerScratch);
                        return;
                    }
                }

                CharLowerBuffW(out.data(), static_cast<DWORD>(out.size()));
            }
            catch (...)
            {
                out.clear();
            }
        }

        void NormalizeKeyInto(const wchar_t* raw, std::wstring& out) noexcept
        {
            NormalizeKeyWithScratch(raw, out, g_lowercaseScratch);
        }

        const std::wstring& EnsureProfileDirLower() noexcept
        {
            if (!g_cachedProfileDirLower.empty())
                return g_cachedProfileDirLower;

            PWSTR rawPath = nullptr;
            if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_Profile, 0, nullptr, &rawPath)) && rawPath != nullptr)
            {
                NormalizeKeyInto(rawPath, g_cachedProfileDirLower);
                CoTaskMemFree(rawPath);
            }
            return g_cachedProfileDirLower;
        }

        bool ShouldHideKeyOnUiThread(std::wstring_view key) noexcept
        {
            if (!g_filterEnabled || key.empty())
                return false;
            if (g_hiddenKeys.find(key) != g_hiddenKeys.end())
                return true;
            if (g_hiddenKeys.find(std::wstring_view(kUserFilesKeyLower)) != g_hiddenKeys.end())
            {
                const auto& profileDir = EnsureProfileDirLower();
                if (!profileDir.empty() && key == profileDir)
                    return true;
            }
            if (g_hiddenKeys.find(std::wstring_view(kControlPanelKeyLower)) != g_hiddenKeys.end()
                && key == kControlPanelAltKeyLower)
            {
                return true;
            }
            if (g_hiddenKeys.find(std::wstring_view(kControlPanelAltKeyLower)) != g_hiddenKeys.end()
                && key == kControlPanelKeyLower)
            {
                return true;
            }
            return false;
        }

        std::wstring FormatOriginalParsingPath(const wchar_t* raw) noexcept
        {
            if (raw == nullptr || raw[0] == L'\0')
                return {};

            try
            {
                std::wstring path;
                if (raw[0] == L':' && raw[1] == L':')
                {
                    path.assign(L"shell:::");
                    path.append(raw + 2);
                }
                else
                {
                    path.assign(raw);
                }

                while (!path.empty() && (path.back() == L'\\' || path.back() == L'/'))
                    path.pop_back();

                return path;
            }
            catch (...)
            {
                return {};
            }
        }

        void ReleaseCachedDesktopCom() noexcept
        {
            if (g_cachedDesktopFolder != nullptr)
            {
                g_cachedDesktopFolder->Release();
                g_cachedDesktopFolder = nullptr;
            }
            if (g_cachedFolderView != nullptr)
            {
                g_cachedFolderView->Release();
                g_cachedFolderView = nullptr;
            }
            if (g_cachedShellView != nullptr)
            {
                g_cachedShellView->Release();
                g_cachedShellView = nullptr;
            }
        }

        bool EnsureDesktopFolderView(IFolderView** outFolderView, IShellFolder** outFolder) noexcept
        {
            *outFolderView = nullptr;
            *outFolder = nullptr;

            if (g_cachedFolderView != nullptr && g_cachedDesktopFolder != nullptr)
            {
                *outFolderView = g_cachedFolderView;
                *outFolder = g_cachedDesktopFolder;
                return true;
            }

            ReleaseCachedDesktopCom();

            IShellWindows* shellWindows = nullptr;
            HRESULT hr = CoCreateInstance(
                CLSID_ShellWindows,
                nullptr,
                CLSCTX_LOCAL_SERVER | CLSCTX_INPROC_SERVER,
                IID_PPV_ARGS(&shellWindows));
            if (FAILED(hr) || shellWindows == nullptr)
            {
                RecordDiagnosticError(FailStage_DesktopFolderViewCom, 0, FAILED(hr) ? hr : E_FAIL);
                return false;
            }

            VARIANT emptyLoc{};
            VariantInit(&emptyLoc);
            long hwndOut = 0;
            IDispatch* desktopDisp = nullptr;
            hr = shellWindows->FindWindowSW(&emptyLoc, &emptyLoc, SWC_DESKTOP, &hwndOut, SWFO_NEEDDISPATCH, &desktopDisp);
            shellWindows->Release();
            if (FAILED(hr) || desktopDisp == nullptr)
            {
                RecordDiagnosticError(FailStage_DesktopFolderViewCom, 0, FAILED(hr) ? hr : E_FAIL);
                return false;
            }

            IServiceProvider* sp = nullptr;
            hr = desktopDisp->QueryInterface(IID_PPV_ARGS(&sp));
            desktopDisp->Release();
            if (FAILED(hr) || sp == nullptr)
            {
                RecordDiagnosticError(FailStage_DesktopFolderViewCom, 0, FAILED(hr) ? hr : E_FAIL);
                return false;
            }

            IShellBrowser* browser = nullptr;
            hr = sp->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&browser));
            sp->Release();
            if (FAILED(hr) || browser == nullptr)
            {
                RecordDiagnosticError(FailStage_DesktopFolderViewCom, 0, FAILED(hr) ? hr : E_FAIL);
                return false;
            }

            IShellView* shellView = nullptr;
            hr = browser->QueryActiveShellView(&shellView);
            browser->Release();
            if (FAILED(hr) || shellView == nullptr)
            {
                RecordDiagnosticError(FailStage_DesktopFolderViewCom, 0, FAILED(hr) ? hr : E_FAIL);
                return false;
            }

            IFolderView* folderView = nullptr;
            hr = shellView->QueryInterface(IID_PPV_ARGS(&folderView));
            if (FAILED(hr) || folderView == nullptr)
            {
                shellView->Release();
                RecordDiagnosticError(FailStage_DesktopFolderViewCom, 0, FAILED(hr) ? hr : E_FAIL);
                return false;
            }

            IShellFolder* desktopFolder = nullptr;
            hr = folderView->GetFolder(IID_PPV_ARGS(&desktopFolder));
            if (FAILED(hr) || desktopFolder == nullptr)
            {
                folderView->Release();
                shellView->Release();
                RecordDiagnosticError(FailStage_DesktopFolderViewCom, 0, FAILED(hr) ? hr : E_FAIL);
                return false;
            }

            g_cachedShellView = shellView;
            g_cachedFolderView = folderView;
            g_cachedDesktopFolder = desktopFolder;
            *outFolderView = g_cachedFolderView;
            *outFolder = g_cachedDesktopFolder;
            return true;
        }

        bool EnsureMappingOpen() noexcept
        {
            if (g_mapView != nullptr)
                return true;

            g_mapHandle = OpenFileMappingW(FILE_MAP_READ, FALSE, kSharedMemoryName);
            if (g_mapHandle == nullptr)
            {
                RecordDiagnosticError(FailStage_OpenSharedMemory, GetLastError(), S_OK);
                return false;
            }

            g_mapView = static_cast<const uint8_t*>(
                MapViewOfFile(g_mapHandle, FILE_MAP_READ, 0, 0, kSharedMemoryCapacityBytes));
            if (g_mapView == nullptr)
            {
                RecordDiagnosticError(FailStage_OpenSharedMemory, GetLastError(), S_OK);
                CloseHandle(g_mapHandle);
                g_mapHandle = nullptr;
                return false;
            }

            return true;
        }

        bool EnsureEventMappingOpen() noexcept
        {
            if (g_eventMapView != nullptr)
                return true;

            g_eventMapHandle = OpenFileMappingW(FILE_MAP_WRITE | FILE_MAP_READ, FALSE, kEventSharedMemoryName);
            if (g_eventMapHandle == nullptr)
                return false;

            g_eventMapView = static_cast<uint8_t*>(
                MapViewOfFile(g_eventMapHandle, FILE_MAP_WRITE | FILE_MAP_READ, 0, 0, kEventSharedMemoryCapacityBytes));
            if (g_eventMapView == nullptr)
            {
                CloseHandle(g_eventMapHandle);
                g_eventMapHandle = nullptr;
                return false;
            }

            return true;
        }

        bool EnsureSnapshotMappingOpen() noexcept
        {
            if (g_snapshotMapView != nullptr)
                return true;

            g_snapshotMapHandle = OpenFileMappingW(FILE_MAP_WRITE | FILE_MAP_READ, FALSE, kSnapshotSharedMemoryName);
            if (g_snapshotMapHandle == nullptr)
            {
                RecordDiagnosticError(FailStage_SnapshotCommand, GetLastError(), S_OK);
                return false;
            }

            g_snapshotMapView = static_cast<uint8_t*>(
                MapViewOfFile(g_snapshotMapHandle, FILE_MAP_WRITE | FILE_MAP_READ, 0, 0, kSnapshotSharedMemoryCapacityBytes));
            if (g_snapshotMapView == nullptr)
            {
                RecordDiagnosticError(FailStage_SnapshotCommand, GetLastError(), S_OK);
                CloseHandle(g_snapshotMapHandle);
                g_snapshotMapHandle = nullptr;
                return false;
            }

            return true;
        }

        void CloseMappings() noexcept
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
            if (g_eventMapView != nullptr)
            {
                UnmapViewOfFile(g_eventMapView);
                g_eventMapView = nullptr;
            }
            if (g_eventMapHandle != nullptr)
            {
                CloseHandle(g_eventMapHandle);
                g_eventMapHandle = nullptr;
            }
            if (g_snapshotMapView != nullptr)
            {
                UnmapViewOfFile(g_snapshotMapView);
                g_snapshotMapView = nullptr;
            }
            if (g_snapshotMapHandle != nullptr)
            {
                CloseHandle(g_snapshotMapHandle);
                g_snapshotMapHandle = nullptr;
            }
        }

        void PublishDiagnostics(bool incrementAck) noexcept
        {
            if (!EnsureEventMappingOpen())
                return;

            auto* header = reinterpret_cast<DesktopEventSharedHeader*>(g_eventMapView);
            header->Magic = kProtocolMagic;
            header->Version = kProtocolVersion;

            uint32_t diagFlags = 0u;
            if (g_layoutEngine.IsManagedAutoArrange())
                diagFlags |= kDiagManagedAutoArrange;
            if (g_dropTargetInstalled)
                diagFlags |= kDiagDropTargetProxyInstalled;
            if (g_cachedFolderView != nullptr && g_cachedDesktopFolder != nullptr)
                diagFlags |= kDiagFolderViewCached;
            if (g_ownerWatchPipeFallback.load(std::memory_order_acquire))
                diagFlags |= kDiagOwnerWatchPipeFallback;
            if (g_layoutEngine.IsActive())
                diagFlags |= kDiagLayoutEngineActive;

            header->HookState = g_hookState;
            header->LastAppliedGeneration = g_lastGeneration;
            header->AppliedHiddenCount = static_cast<uint32_t>(g_hiddenKeys.size());
            header->ParkedIconCount = g_layoutEngine.GetTrackedParkedCount();
            header->DiagFlags = diagFlags;
            header->ExplorerPid = GetCurrentProcessId();
            header->AttachedDefViewHwnd = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(g_defViewHwnd));
            header->AttachedListViewHwnd = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(g_listViewHwnd));
            header->LastFailureStage = g_lastFailureStage;
            header->LastWin32Error = g_lastWin32Error;
            header->LastComHResult = static_cast<int32_t>(g_lastComHResult);

            std::atomic_thread_fence(std::memory_order_release);
            if (incrementAck)
                ++g_syncAckSeq;
            WriteSeqlockRelease(&header->SyncAckSeq, g_syncAckSeq);
        }

        bool WriteDesktopEventShared(const RECT& screenRect, const std::vector<std::wstring>& itemPaths, uint32_t& outSeq) noexcept
        {
            if (!EnsureEventMappingOpen())
                return false;

            auto* header = reinterpret_cast<DesktopEventSharedHeader*>(g_eventMapView);
            const uint32_t oddGen = (g_eventGeneration & 1u) != 0 ? g_eventGeneration : (g_eventGeneration + 1u);
            const uint32_t evenGen = oddGen + 1u;
            const uint32_t nextSeq = ++g_eventSeq;

            header->Magic = kProtocolMagic;
            header->Version = kProtocolVersion;
            WriteSeqlockRelease(&header->Generation, oddGen);
            std::atomic_thread_fence(std::memory_order_release);

            header->EventSeq = nextSeq;
            header->RectLeft = screenRect.left;
            header->RectTop = screenRect.top;
            header->RectRight = screenRect.right;
            header->RectBottom = screenRect.bottom;

            uint8_t* payload = g_eventMapView + sizeof(DesktopEventSharedHeader);
            const size_t maxBytes = kEventSharedMemoryCapacityBytes - sizeof(DesktopEventSharedHeader);
            size_t offset = 0;
            uint32_t writtenCount = 0;

            for (const auto& p : itemPaths)
            {
                if (p.empty())
                    continue;
                const size_t bytesNeeded = (p.size() + 1) * sizeof(wchar_t);
                if (offset + bytesNeeded > maxBytes)
                    break;

                std::memcpy(payload + offset, p.data(), p.size() * sizeof(wchar_t));
                offset += p.size() * sizeof(wchar_t);
                payload[offset++] = 0;
                payload[offset++] = 0;
                ++writtenCount;
            }

            header->EntryCount = writtenCount;
            header->PayloadBytes = static_cast<uint32_t>(offset);

            std::atomic_thread_fence(std::memory_order_release);
            WriteSeqlockRelease(&header->Generation, evenGen);
            g_eventGeneration = evenGen;
            outSeq = nextSeq;
            return true;
        }

        void InvalidateHiddenIndexCache() noexcept
        {
            g_indexCacheDirty = true;
        }

        void PostDeferredRepaintOnce() noexcept
        {
            if (g_deferredRepaintPosted || g_defViewHwnd == nullptr || g_wmDeferredRepaint == 0)
                return;
            if (IsWindow(g_defViewHwnd) && PostMessageW(g_defViewHwnd, g_wmDeferredRepaint, 0, 0))
                g_deferredRepaintPosted = true;
        }

        void PostLayoutRelayoutOnce() noexcept
        {
            if (g_layoutRelayoutPosted
                || !g_layoutEngine.IsActive()
                || g_layoutEngine.IsApplyingLayout()
                || g_defViewHwnd == nullptr
                || g_wmLayoutRelayout == 0)
            {
                return;
            }
            if (IsWindow(g_defViewHwnd) && PostMessageW(g_defViewHwnd, g_wmLayoutRelayout, 0, 0))
                g_layoutRelayoutPosted = true;
        }

        void EnsureHiddenIndexCacheFresh(bool isPrepaint) noexcept
        {
            if (!g_filterEnabled || g_hiddenKeys.empty() || g_listViewHwnd == nullptr)
            {
                g_hiddenMask.clear();
                g_hiddenIndexList.clear();
                g_cachedLvCount = 0;
                g_indexCacheValid = true;
                g_indexCacheDirty = false;
                return;
            }

            const int lvCount = static_cast<int>(SendMessageW(g_listViewHwnd, LVM_GETITEMCOUNT, 0, 0));
            const ULONGLONG now = GetTickCount64();
            const bool ageExpired = isPrepaint && (g_lastCacheBuildTick == 0 || (now - g_lastCacheBuildTick) >= kIndexCacheMaxAgeMs);

            if (!g_indexCacheDirty && g_indexCacheValid && lvCount == g_cachedLvCount && !ageExpired)
                return;

            g_hiddenMask.clear();
            g_hiddenIndexList.clear();
            g_indexCacheValid = false;

            if (lvCount <= 0)
            {
                g_cachedLvCount = 0;
                g_indexCacheValid = true;
                g_indexCacheDirty = false;
                g_lastCacheBuildTick = now;
                return;
            }

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
            {
                g_cachedLvCount = -1;
                g_indexCacheDirty = true;
                return;
            }

            int fvCount = 0;
            HRESULT hrCount = folderView->ItemCount(SVGIO_ALLVIEW, &fvCount);
            if (FAILED(hrCount))
            {
                ReleaseCachedDesktopCom();
                if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                {
                    g_cachedLvCount = -1;
                    g_indexCacheDirty = true;
                    return;
                }
                hrCount = folderView->ItemCount(SVGIO_ALLVIEW, &fvCount);
            }

            if (FAILED(hrCount) || fvCount != lvCount)
            {
                g_cachedLvCount = -1;
                g_indexCacheDirty = true;
                PostDeferredRepaintOnce();
                return;
            }

            try
            {
                g_hiddenMask.assign(static_cast<size_t>(fvCount), 0u);
                g_hiddenIndexList.reserve(std::min<size_t>(static_cast<size_t>(fvCount), g_hiddenKeys.size()));
            }
            catch (...)
            {
                g_hiddenMask.clear();
                g_hiddenIndexList.clear();
                g_cachedLvCount = -1;
                g_indexCacheDirty = true;
                return;
            }

            wchar_t buffer[2048];
            for (int i = 0; i < fvCount; ++i)
            {
                PITEMID_CHILD pidl = nullptr;
                if (FAILED(folderView->Item(i, &pidl)) || pidl == nullptr)
                    continue;

                STRRET strret{};
                if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret))
                    && SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
                {
                    NormalizeKeyInto(buffer, g_normalizeScratch);
                    if (ShouldHideKeyOnUiThread(g_normalizeScratch))
                    {
                        g_hiddenMask[static_cast<size_t>(i)] = 1u;
                        g_hiddenIndexList.push_back(i);
                    }
                }

                CoTaskMemFree(pidl);
            }

            g_cachedLvCount = lvCount;
            g_indexCacheValid = true;
            g_indexCacheDirty = false;
            g_lastCacheBuildTick = now;
        }

        inline bool IsHiddenIndex(int index) noexcept
        {
            if (!g_filterEnabled || index < 0)
                return false;
            EnsureHiddenIndexCacheFresh(false);
            if (!g_indexCacheValid)
                return false;
            const auto idx = static_cast<size_t>(index);
            return idx < g_hiddenMask.size() && g_hiddenMask[idx] != 0u;
        }

        bool IsHiddenIndexVerified(int index) noexcept
        {
            if (!g_filterEnabled || index < 0)
                return false;

            if (!IsHiddenIndex(index))
                return false;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                return false;

            PITEMID_CHILD pidl = nullptr;
            if (FAILED(folderView->Item(index, &pidl)) || pidl == nullptr)
                return false;

            bool hidden = false;
            wchar_t buffer[2048];
            STRRET strret{};
            if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret))
                && SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
            {
                NormalizeKeyInto(buffer, g_normalizeScratch);
                hidden = ShouldHideKeyOnUiThread(g_normalizeScratch);
            }

            CoTaskMemFree(pidl);
            if (!hidden)
                InvalidateHiddenIndexCache();
            return hidden;
        }

        void RepaintListView(HWND listView) noexcept
        {
            if (listView != nullptr && IsWindow(listView))
                RedrawWindow(listView, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_UPDATENOW);
        }

        void ClearHiddenSelectionRange(int fromIdx, int toIdx) noexcept
        {
            if (g_listViewHwnd == nullptr || !g_filterEnabled || g_clearingSelection)
                return;

            if (fromIdx < 0)
                fromIdx = 0;
            if (toIdx < fromIdx)
                return;

            EnsureHiddenIndexCacheFresh(false);
            if (!g_indexCacheValid || g_hiddenIndexList.empty())
                return;

            BoolFlagGuard guard(g_clearingSelection);
            constexpr UINT kMask = LVIS_SELECTED | LVIS_FOCUSED;
            for (int idx : g_hiddenIndexList)
            {
                if (idx < fromIdx || idx > toIdx)
                    continue;
                LVITEMW lvi{};
                lvi.stateMask = kMask;
                lvi.state = 0;
                SendMessageW(g_listViewHwnd, LVM_SETITEMSTATE, static_cast<WPARAM>(idx), reinterpret_cast<LPARAM>(&lvi));
            }
        }

        void ClearHiddenSelectionAndFocus() noexcept
        {
            if (g_listViewHwnd == nullptr || !g_filterEnabled || g_clearingSelection)
                return;

            EnsureHiddenIndexCacheFresh(false);
            if (!g_indexCacheValid || g_hiddenIndexList.empty())
                return;

            BoolFlagGuard guard(g_clearingSelection);
            constexpr UINT kMask = LVIS_SELECTED | LVIS_FOCUSED;
            for (int idx : g_hiddenIndexList)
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

            BoolFlagGuard guard(g_clearingSelection);
            LVITEMW lvi{};
            lvi.stateMask = LVIS_SELECTED;
            lvi.state = 0;
            SendMessageW(g_listViewHwnd, LVM_SETITEMSTATE, static_cast<WPARAM>(-1), reinterpret_cast<LPARAM>(&lvi));
        }

        // Synchronously places dropped-out fence items directly at the cursor drop point,
        // clamping strictly to the target monitor's work area (handling multi-monitor & negative coords)
        // and yielding any colliding parked hidden icon first.
        void ApplyDropRepositionNow(POINT screenPt, const std::vector<std::wstring>& dropKeys) noexcept
        {
            if (dropKeys.empty() || g_listViewHwnd == nullptr)
                return;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                return;

            if (DesktopLayoutEngine::QueryAutoArrangeFlag(folderView) || g_layoutEngine.IsManagedAutoArrange())
                return;

            // Yield any parked hidden icon if the user dropped right onto the bottom-right reserve.
            if (g_filterEnabled && !g_hiddenKeys.empty())
            {
                g_layoutEngine.YieldCollidingHiddenForDrop(
                    g_listViewHwnd,
                    folderView,
                    desktopFolder,
                    screenPt,
                    false,
                    POINT{},
                    false,
                    static_cast<UINT>(dropKeys.size()),
                    &NormalizeKeyInto,
                    &ShouldHideKeyOnUiThread);
            }

            POINT clientPt = screenPt;
            if (!ScreenToClient(g_listViewHwnd, &clientPt))
                return;

            const DWORD spacing = static_cast<DWORD>(SendMessageW(g_listViewHwnd, LVM_GETITEMSPACING, FALSE, 0));
            const int stepX = std::max(48, static_cast<int>(LOWORD(spacing)) > 0 ? static_cast<int>(LOWORD(spacing)) : kDefaultDropStepX);
            const int stepY = std::max(48, static_cast<int>(HIWORD(spacing)) > 0 ? static_cast<int>(HIWORD(spacing)) : kDefaultDropStepY);

            RECT workClient{};
            GetClientRect(g_listViewHwnd, &workClient);
            HMONITOR hMon = MonitorFromPoint(screenPt, MONITOR_DEFAULTTONEAREST);
            if (hMon != nullptr)
            {
                MONITORINFO mi{};
                mi.cbSize = sizeof(mi);
                if (GetMonitorInfoW(hMon, &mi))
                {
                    POINT tl{ mi.rcWork.left, mi.rcWork.top };
                    POINT br{ mi.rcWork.right, mi.rcWork.bottom };
                    if (ScreenToClient(g_listViewHwnd, &tl) && ScreenToClient(g_listViewHwnd, &br)
                        && br.x > tl.x + stepX && br.y > tl.y + stepY)
                    {
                        workClient = RECT{ tl.x, tl.y, br.x, br.y };
                    }
                }
            }

            LONG baseX = clientPt.x - stepX / 2;
            LONG baseY = clientPt.y - stepY / 2;
            if (workClient.right - workClient.left > stepX)
                baseX = std::clamp(baseX, workClient.left, workClient.right - stepX);
            else
                baseX = workClient.left;
            if (workClient.bottom - workClient.top > stepY)
                baseY = std::clamp(baseY, workClient.top, workClient.bottom - stepY);
            else
                baseY = workClient.top;

            KeySet wanted;
            try
            {
                for (const auto& k : dropKeys)
                {
                    if (!k.empty())
                        wanted.insert(k);
                }
            }
            catch (...)
            {
                return;
            }
            if (wanted.empty())
                return;

            int itemCount = 0;
            if (FAILED(folderView->ItemCount(SVGIO_ALLVIEW, &itemCount)) || itemCount <= 0)
                return;

            const auto& profileDir = EnsureProfileDirLower();
            std::vector<PCITEMID_CHILD> matchedPidls;
            std::vector<POINT> matchedPts;
            wchar_t buffer[2048];
            int placed = 0;

            for (int i = 0; i < itemCount; ++i)
            {
                PITEMID_CHILD pidl = nullptr;
                if (FAILED(folderView->Item(i, &pidl)) || pidl == nullptr)
                    continue;

                bool keep = false;
                STRRET strret{};
                if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret))
                    && SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
                {
                    NormalizeKeyInto(buffer, g_normalizeScratch);
                    if (!g_normalizeScratch.empty())
                    {
                        bool matched = wanted.find(std::wstring_view(g_normalizeScratch)) != wanted.end();
                        if (!matched && !profileDir.empty() && g_normalizeScratch == profileDir
                            && wanted.find(std::wstring_view(kUserFilesKeyLower)) != wanted.end())
                            matched = true;
                        if (!matched && g_normalizeScratch == kControlPanelAltKeyLower
                            && wanted.find(std::wstring_view(kControlPanelKeyLower)) != wanted.end())
                            matched = true;
                        if (!matched && g_normalizeScratch == kControlPanelKeyLower
                            && wanted.find(std::wstring_view(kControlPanelAltKeyLower)) != wanted.end())
                            matched = true;

                        if (matched)
                        {
                            const int col = placed % kDropGridCols;
                            const int row = placed / kDropGridCols;
                            POINT pt{
                                std::clamp(baseX + col * stepX, workClient.left, std::max(workClient.left, workClient.right - stepX)),
                                std::clamp(baseY + row * stepY, workClient.top, std::max(workClient.top, workClient.bottom - stepY))
                            };
                            matchedPidls.push_back(pidl);
                            matchedPts.push_back(pt);
                            ++placed;
                            keep = true;
                        }
                    }
                }

                if (!keep)
                    CoTaskMemFree(pidl);
            }

            if (!matchedPidls.empty())
            {
                folderView->SelectAndPositionItems(
                    static_cast<UINT>(matchedPidls.size()),
                    matchedPidls.data(),
                    matchedPts.data(),
                    SVSI_POSITIONITEM);
            }

            for (PCITEMID_CHILD p : matchedPidls)
                CoTaskMemFree(const_cast<PITEMID_CHILD>(p));
        }

        bool ReloadSharedFilter(
            KeySet& outRemovedKeys,
            bool& outHasDropReposition,
            POINT& outDropScreenPt,
            std::vector<std::wstring>& outDropKeys) noexcept
        {
            outRemovedKeys.clear();
            outHasDropReposition = false;
            outDropScreenPt = POINT{};
            outDropKeys.clear();

            const bool prevEnabled = g_filterEnabled;
            KeySet prevKeys;
            try { prevKeys = g_hiddenKeys; } catch (...) {}

            if (!EnsureMappingOpen())
            {
                g_filterEnabled = false;
                g_doubleClickNotify = false;
                g_rightDragCreateFence = false;
                g_callbackHwnd = nullptr;
                g_hiddenKeys.clear();
                InvalidateHiddenIndexCache();
                if (prevEnabled && !prevKeys.empty())
                    outRemovedKeys = std::move(prevKeys);
                return false;
            }

            const auto* header = reinterpret_cast<const DesktopFilterSharedHeader*>(g_mapView);
            for (int attempt = 0; attempt < kMaxSeqlockRetries; ++attempt)
            {
                const uint32_t gen1 = ReadSeqlockAcquire(&header->Generation);
                if ((gen1 & 1u) != 0)
                    continue;

                const uint32_t magic = header->Magic;
                const uint32_t version = header->Version;
                if (magic != kProtocolMagic || version != kProtocolVersion)
                {
                    RecordDiagnosticError(FailStage_OpenSharedMemory, ERROR_INVALID_DATA, E_INVALIDARG);
                    return false;
                }

                const uint32_t flags = header->Flags;
                const uint32_t payloadBytes = header->PayloadBytes;
                const uint64_t callbackHwndRaw = header->CallbackHwnd;
                const uint32_t repSeq = header->RepositionSeq;
                const int32_t repX = header->RepositionX;
                const int32_t repY = header->RepositionY;
                const uint32_t repBytes = header->RepositionBytes;

                const size_t maxPayload = kSharedMemoryCapacityBytes - sizeof(DesktopFilterSharedHeader);
                if (static_cast<size_t>(payloadBytes) > maxPayload
                    || static_cast<size_t>(repBytes) > maxPayload - static_cast<size_t>(payloadBytes))
                {
                    RecordDiagnosticError(FailStage_OpenSharedMemory, ERROR_BAD_LENGTH, E_INVALIDARG);
                    return false;
                }

                KeySet nextKeys;
                std::vector<std::wstring> nextRepKeys;
                try
                {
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
                                    nextKeys.emplace(chars + start, i - start);
                                start = i + 1;
                            }
                        }
                    }

                    if (repSeq != 0 && repSeq != g_lastRepositionSeq && repBytes > 0)
                    {
                        const auto* repChars = reinterpret_cast<const wchar_t*>(
                            g_mapView + sizeof(DesktopFilterSharedHeader) + payloadBytes);
                        const size_t repCharCount = repBytes / sizeof(wchar_t);
                        size_t start = 0;
                        for (size_t i = 0; i < repCharCount; ++i)
                        {
                            if (repChars[i] == L'\0')
                            {
                                if (i > start)
                                    nextRepKeys.emplace_back(repChars + start, i - start);
                                start = i + 1;
                            }
                        }
                    }
                }
                catch (...)
                {
                    return false;
                }

                std::atomic_thread_fence(std::memory_order_acquire);
                const uint32_t gen2 = ReadSeqlockAcquire(&header->Generation);
                if (gen1 == gen2)
                {
                    const bool nextEnabled = (flags & kFlagEnabled) != 0 && !nextKeys.empty();
                    if (prevEnabled)
                    {
                        try
                        {
                            for (const auto& k : prevKeys)
                            {
                                if (!nextEnabled || nextKeys.find(k) == nextKeys.end())
                                    outRemovedKeys.insert(k);
                            }
                        }
                        catch (...) {}
                    }

                    g_filterEnabled = nextEnabled;
                    g_doubleClickNotify = (flags & kFlagDoubleClickNotify) != 0;
                    g_rightDragCreateFence = (flags & kFlagRightDragCreateFence) != 0;
                    g_callbackHwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(callbackHwndRaw));
                    g_lastGeneration = gen1;
                    g_hiddenKeys = std::move(nextKeys);
                    InvalidateHiddenIndexCache();

                    if (repSeq != 0 && repSeq != g_lastRepositionSeq)
                    {
                        g_lastRepositionSeq = repSeq;
                        if (!nextRepKeys.empty())
                        {
                            outHasDropReposition = true;
                            outDropScreenPt = POINT{ repX, repY };
                            outDropKeys = std::move(nextRepKeys);
                        }
                    }

                    return true;
                }
            }

            return false;
        }

        void HandleFilterSync() noexcept
        {
            KeySet removedKeys;
            bool hasDropReposition = false;
            POINT dropScreenPt{};
            std::vector<std::wstring> dropKeys;
            const bool reloadOk = ReloadSharedFilter(removedKeys, hasDropReposition, dropScreenPt, dropKeys);

            if (reloadOk)
            {
                IFolderView* folderView = nullptr;
                IShellFolder* desktopFolder = nullptr;
                if (EnsureDesktopFolderView(&folderView, &desktopFolder))
                {
                    HRESULT layoutHr = S_OK;
                    g_layoutEngine.OnSyncLayout(
                        g_filterEnabled,
                        g_listViewHwnd,
                        folderView,
                        desktopFolder,
                        g_hiddenKeys,
                        removedKeys,
                        dropKeys,
                        &NormalizeKeyInto,
                        &ShouldHideKeyOnUiThread,
                        &layoutHr);

                    if (FAILED(layoutHr))
                    {
                        RecordDiagnosticError(FailStage_LayoutApply, 0, layoutHr);
                        g_hookState = HookState_Degraded;
                    }
                    else
                    {
                        if (g_lastFailureStage == FailStage_LayoutApply
                            || g_lastFailureStage == FailStage_DesktopFolderViewCom
                            || g_lastFailureStage == FailStage_OpenSharedMemory)
                        {
                            ClearDiagnosticError();
                        }
                        g_hookState = g_dropTargetInstalled ? HookState_Attached : HookState_Degraded;
                    }
                }
                else
                {
                    g_hookState = HookState_Degraded;
                }

                if (hasDropReposition && !dropKeys.empty())
                    ApplyDropRepositionNow(dropScreenPt, dropKeys);
            }
            else
            {
                g_hookState = HookState_Degraded;
            }

            EnsureHiddenIndexCacheFresh(false);
            ClearHiddenSelectionAndFocus();
            RepaintListView(g_listViewHwnd);
            PublishDiagnostics(true);
        }

        void SignalNamedEvent(const wchar_t* eventName) noexcept
        {
            HANDLE evt = OpenEventW(EVENT_MODIFY_STATE, FALSE, eventName);
            if (evt != nullptr)
            {
                SetEvent(evt);
                CloseHandle(evt);
            }
        }

        void HandleSnapshotCommand() noexcept
        {
            if (!EnsureSnapshotMappingOpen())
            {
                SignalNamedEvent(kSnapshotDoneEventName);
                PublishDiagnostics(false);
                return;
            }

            auto* header = reinterpret_cast<DesktopSnapshotSharedHeader*>(g_snapshotMapView);
            if (header->Magic != kProtocolMagic || header->Version != kProtocolVersion)
            {
                header->ResultHResult = static_cast<int32_t>(E_INVALIDARG);
                header->ResultSeq = header->CommandSeq;
                std::atomic_thread_fence(std::memory_order_release);
                SignalNamedEvent(kSnapshotDoneEventName);
                return;
            }

            const uint32_t cmdSeq = header->CommandSeq;
            const uint32_t cmdKind = header->CommandKind;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
            {
                header->ResultHResult = static_cast<int32_t>(FAILED(g_lastComHResult) ? g_lastComHResult : E_FAIL);
                header->AppliedCount = 0;
                header->EntryCount = 0;
                header->PayloadBytes = 0;
                std::atomic_thread_fence(std::memory_order_release);
                WriteSeqlockRelease(&header->ResultSeq, cmdSeq);
                SignalNamedEvent(kSnapshotDoneEventName);
                PublishDiagnostics(false);
                return;
            }

            uint8_t* payload = g_snapshotMapView + sizeof(DesktopSnapshotSharedHeader);
            const size_t maxPayload = kSnapshotSharedMemoryCapacityBytes - sizeof(DesktopSnapshotSharedHeader);

            if (cmdKind == SnapshotCmd_Capture)
            {
                std::vector<CapturedSnapshotItem> captured;
                bool autoArrange = false;
                bool snapToGrid = false;
                const HRESULT hr = g_layoutEngine.CaptureLayoutSnapshot(
                    g_listViewHwnd,
                    folderView,
                    desktopFolder,
                    &NormalizeKeyInto,
                    &ShouldHideKeyOnUiThread,
                    &FormatOriginalParsingPath,
                    captured,
                    autoArrange,
                    snapToGrid);

                size_t offset = 0;
                uint32_t writtenCount = 0;
                if (SUCCEEDED(hr))
                {
                    for (const auto& item : captured)
                    {
                        const size_t pathBytes = item.ParsingPath.size() * sizeof(wchar_t);
                        const size_t paddedPathBytes = (pathBytes + 3u) & ~size_t(3u);
                        const size_t recordBytes = sizeof(DesktopSnapshotItemRecordHeader) + paddedPathBytes;
                        if (offset + recordBytes > maxPayload)
                            break;

                        DesktopSnapshotItemRecordHeader rec{};
                        rec.X = item.Position.x;
                        rec.Y = item.Position.y;
                        rec.PathByteLength = static_cast<uint32_t>(pathBytes);
                        std::memcpy(payload + offset, &rec, sizeof(rec));
                        offset += sizeof(rec);
                        if (pathBytes > 0)
                            std::memcpy(payload + offset, item.ParsingPath.data(), pathBytes);
                        if (paddedPathBytes > pathBytes)
                            std::memset(payload + offset + pathBytes, 0, paddedPathBytes - pathBytes);
                        offset += paddedPathBytes;
                        ++writtenCount;
                    }
                }

                uint32_t resultFlags = 0u;
                if (autoArrange)
                    resultFlags |= kSnapshotFlagAutoArrange;
                if (snapToGrid)
                    resultFlags |= kSnapshotFlagSnapToGrid;

                header->ResultFlags = resultFlags;
                header->AppliedCount = writtenCount;
                header->EntryCount = writtenCount;
                header->PayloadBytes = static_cast<uint32_t>(offset);
                header->ResultHResult = static_cast<int32_t>(hr);
                if (FAILED(hr))
                    RecordDiagnosticError(FailStage_SnapshotCommand, 0, hr);
            }
            else if (cmdKind == SnapshotCmd_Apply)
            {
                const uint32_t payloadBytes = header->PayloadBytes;
                const uint32_t entryCount = header->EntryCount;
                HRESULT hr = S_OK;
                uint32_t appliedCount = 0;

                if (static_cast<size_t>(payloadBytes) > maxPayload)
                {
                    hr = E_INVALIDARG;
                }
                else
                {
                    PosMap targets;
                    try
                    {
                        targets.reserve(entryCount);
                        size_t offset = 0;
                        std::wstring rawPath;
                        std::wstring normKey;
                        for (uint32_t i = 0; i < entryCount; ++i)
                        {
                            if (offset + sizeof(DesktopSnapshotItemRecordHeader) > payloadBytes)
                                break;
                            DesktopSnapshotItemRecordHeader rec{};
                            std::memcpy(&rec, payload + offset, sizeof(rec));
                            offset += sizeof(rec);

                            const size_t pathBytes = rec.PathByteLength;
                            const size_t paddedPathBytes = (pathBytes + 3u) & ~size_t(3u);
                            if (offset + paddedPathBytes > payloadBytes)
                                break;

                            if (pathBytes >= sizeof(wchar_t))
                            {
                                rawPath.assign(reinterpret_cast<const wchar_t*>(payload + offset), pathBytes / sizeof(wchar_t));
                                NormalizeKeyInto(rawPath.c_str(), normKey);
                                if (!normKey.empty())
                                    targets[normKey] = POINT{ rec.X, rec.Y };
                            }
                            offset += paddedPathBytes;
                        }
                    }
                    catch (...)
                    {
                        hr = E_OUTOFMEMORY;
                    }

                    if (SUCCEEDED(hr))
                    {
                        hr = g_layoutEngine.ApplyLayoutSnapshot(
                            g_listViewHwnd,
                            folderView,
                            desktopFolder,
                            targets,
                            &NormalizeKeyInto,
                            &ShouldHideKeyOnUiThread,
                            appliedCount);
                    }
                }

                header->AppliedCount = appliedCount;
                header->ResultHResult = static_cast<int32_t>(hr);
                if (FAILED(hr))
                    RecordDiagnosticError(FailStage_SnapshotCommand, 0, hr);

                InvalidateHiddenIndexCache();
                EnsureHiddenIndexCacheFresh(false);
                ClearHiddenSelectionAndFocus();
                RepaintListView(g_listViewHwnd);
            }
            else
            {
                header->AppliedCount = 0;
                header->ResultHResult = static_cast<int32_t>(E_INVALIDARG);
            }

            std::atomic_thread_fence(std::memory_order_release);
            WriteSeqlockRelease(&header->ResultSeq, cmdSeq);
            SignalNamedEvent(kSnapshotDoneEventName);
            PublishDiagnostics(false);
        }

        std::vector<std::wstring> CollectVisibleItemsInScreenRect(const RECT& screenRect) noexcept
        {
            std::vector<std::wstring> result;
            if (g_listViewHwnd == nullptr)
                return result;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                return result;

            EnsureHiddenIndexCacheFresh(false);

            int itemCount = 0;
            if (FAILED(folderView->ItemCount(SVGIO_ALLVIEW, &itemCount)) || itemCount <= 0)
                return result;

            wchar_t buffer[2048];
            for (int i = 0; i < itemCount; ++i)
            {
                if (IsHiddenIndex(i))
                    continue;

                RECT itemRect{};
                itemRect.left = LVIR_BOUNDS;
                if (!SendMessageW(g_listViewHwnd, LVM_GETITEMRECT, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&itemRect)))
                    continue;

                POINT tl{ itemRect.left, itemRect.top };
                POINT br{ itemRect.right, itemRect.bottom };
                ClientToScreen(g_listViewHwnd, &tl);
                ClientToScreen(g_listViewHwnd, &br);

                RECT itemScreenRect{ tl.x, tl.y, br.x, br.y };
                RECT inter{};
                if (!IntersectRect(&inter, &itemScreenRect, &screenRect))
                    continue;

                PITEMID_CHILD pidl = nullptr;
                if (FAILED(folderView->Item(i, &pidl)) || pidl == nullptr)
                    continue;

                STRRET strret{};
                if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret))
                    && SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
                {
                    auto path = FormatOriginalParsingPath(buffer);
                    if (!path.empty())
                    {
                        try { result.push_back(std::move(path)); } catch (...) {}
                    }
                }

                CoTaskMemFree(pidl);
            }

            return result;
        }

        int RawHitTest(HWND listViewHwnd, LPARAM mouseLParam) noexcept
        {
            LVHITTESTINFO ht{};
            ht.pt.x = static_cast<short>(LOWORD(mouseLParam));
            ht.pt.y = static_cast<short>(HIWORD(mouseLParam));
            return static_cast<int>(DefSubclassProc(listViewHwnd, LVM_HITTEST, 0, reinterpret_cast<LPARAM>(&ht)));
        }

        RECT MakeNormalizedRect(POINT a, POINT b) noexcept
        {
            return RECT{
                std::min(a.x, b.x),
                std::min(a.y, b.y),
                std::max(a.x, b.x),
                std::max(a.y, b.y)
            };
        }

        void CancelRightDrag(bool releaseCapture) noexcept
        {
            const bool wasActive = g_rDragActive;
            g_rDragTracking = false;
            g_rDragActive = false;

            if (releaseCapture && g_listViewHwnd != nullptr && GetCapture() == g_listViewHwnd)
                ReleaseCapture();

            if (wasActive && g_callbackHwnd != nullptr && IsWindow(g_callbackHwnd) && g_wmRightDragCancel != 0)
                PostMessageW(g_callbackHwnd, g_wmRightDragCancel, 0, 0);
        }

        bool HasClipboardFormat(IDataObject* pDataObj, UINT cf) noexcept
        {
            if (pDataObj == nullptr || cf == 0)
                return false;

            FORMATETC fe{};
            fe.cfFormat = static_cast<CLIPFORMAT>(cf);
            fe.ptd = nullptr;
            fe.dwAspect = DVASPECT_CONTENT;
            fe.lindex = -1;
            fe.tymed = TYMED_HGLOBAL;
            return pDataObj->QueryGetData(&fe) == S_OK;
        }

        std::wstring GetKnownDesktopDir(REFKNOWNFOLDERID folderId) noexcept
        {
            PWSTR rawPath = nullptr;
            if (FAILED(SHGetKnownFolderPath(folderId, 0, nullptr, &rawPath)) || rawPath == nullptr)
                return {};

            std::wstring dir;
            try
            {
                dir.assign(rawPath);
                while (!dir.empty() && (dir.back() == L'\\' || dir.back() == L'/'))
                    dir.pop_back();
            }
            catch (...)
            {
                dir.clear();
            }
            CoTaskMemFree(rawPath);
            return dir;
        }

        bool IsDirectChildOfDir(const std::wstring& path, const std::wstring& dir) noexcept
        {
            if (path.empty() || dir.empty())
                return false;

            size_t end = path.size();
            while (end > 0 && (path[end - 1] == L'\\' || path[end - 1] == L'/'))
                --end;

            const size_t sep = path.find_last_of(L"\\/", end > 0 ? end - 1 : 0);
            if (sep == std::wstring::npos || sep == 0)
                return false;

            if (sep != dir.size())
                return false;

            return _wcsnicmp(path.c_str(), dir.c_str(), sep) == 0;
        }

        bool AreAllHdropFilesInDesktopFolders(IDataObject* pDataObj) noexcept
        {
            if (pDataObj == nullptr)
                return false;

            FORMATETC fe{};
            fe.cfFormat = CF_HDROP;
            fe.ptd = nullptr;
            fe.dwAspect = DVASPECT_CONTENT;
            fe.lindex = -1;
            fe.tymed = TYMED_HGLOBAL;

            STGMEDIUM stg{};
            if (FAILED(pDataObj->GetData(&fe, &stg)))
                return false;

            bool allOnDesktop = false;
            if (stg.tymed == TYMED_HGLOBAL && stg.hGlobal != nullptr)
            {
                const auto hDrop = static_cast<HDROP>(GlobalLock(stg.hGlobal));
                if (hDrop != nullptr)
                {
                    const UINT count = DragQueryFileW(hDrop, 0xFFFFFFFFu, nullptr, 0);
                    if (count > 0)
                    {
                        const std::wstring userDesktop = GetKnownDesktopDir(FOLDERID_Desktop);
                        const std::wstring publicDesktop = GetKnownDesktopDir(FOLDERID_PublicDesktop);
                        if (!userDesktop.empty() || !publicDesktop.empty())
                        {
                            allOnDesktop = true;
                            std::wstring filePath;
                            for (UINT i = 0; i < count; ++i)
                            {
                                const UINT chars = DragQueryFileW(hDrop, i, nullptr, 0);
                                if (chars == 0)
                                {
                                    allOnDesktop = false;
                                    break;
                                }

                                try
                                {
                                    filePath.assign(chars, L'\0');
                                    DragQueryFileW(hDrop, i, filePath.data(), chars + 1);
                                }
                                catch (...)
                                {
                                    allOnDesktop = false;
                                    break;
                                }

                                if (!IsDirectChildOfDir(filePath, userDesktop)
                                    && !IsDirectChildOfDir(filePath, publicDesktop))
                                {
                                    allOnDesktop = false;
                                    break;
                                }
                            }
                        }
                    }
                    GlobalUnlock(stg.hGlobal);
                }
            }

            ReleaseStgMedium(&stg);
            return allOnDesktop;
        }

        UINT GetHdropFileCount(IDataObject* pDataObj) noexcept
        {
            if (pDataObj == nullptr)
                return 0;

            FORMATETC fe{};
            fe.cfFormat = CF_HDROP;
            fe.ptd = nullptr;
            fe.dwAspect = DVASPECT_CONTENT;
            fe.lindex = -1;
            fe.tymed = TYMED_HGLOBAL;

            STGMEDIUM stg{};
            if (FAILED(pDataObj->GetData(&fe, &stg)))
                return 0;

            UINT count = 0;
            if (stg.tymed == TYMED_HGLOBAL && stg.hGlobal != nullptr)
            {
                const auto hDrop = static_cast<HDROP>(GlobalLock(stg.hGlobal));
                if (hDrop != nullptr)
                {
                    count = DragQueryFileW(hDrop, 0xFFFFFFFFu, nullptr, 0);
                    GlobalUnlock(stg.hGlobal);
                }
            }

            ReleaseStgMedium(&stg);
            return count;
        }

        class DesktopDropTargetProxy final : public IDropTarget
        {
        public:
            explicit DesktopDropTargetProxy(IDropTarget* inner) noexcept
                : m_inner(inner)
            {
                if (m_inner != nullptr)
                    m_inner->AddRef();
            }

            void DetachInner() noexcept
            {
                ReleaseActiveDataObj();
                if (m_inner != nullptr)
                {
                    m_inner->Release();
                    m_inner = nullptr;
                }
                m_interceptFenceDrag = false;
                m_blockSameFolderDrop = false;
                m_forwardedToInner = false;
            }

            IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override
            {
                if (ppvObject == nullptr)
                    return E_POINTER;

                if (riid == IID_IUnknown || riid == IID_IDropTarget)
                {
                    *ppvObject = static_cast<IDropTarget*>(this);
                    AddRef();
                    return S_OK;
                }

                *ppvObject = nullptr;
                return E_NOINTERFACE;
            }

            IFACEMETHODIMP_(ULONG) AddRef() override
            {
                return m_refCount.fetch_add(1, std::memory_order_relaxed) + 1;
            }

            IFACEMETHODIMP_(ULONG) Release() override
            {
                const ULONG remaining = m_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
                if (remaining == 0)
                    delete this;
                return remaining;
            }

            IFACEMETHODIMP DragEnter(IDataObject* pDataObj, DWORD grfKeyState, POINTL pt, DWORD* pdwEffect) override
            {
                CallbackScopeGuard guard;
                if (pdwEffect == nullptr)
                    return E_INVALIDARG;

                ReleaseActiveDataObj();
                m_interceptFenceDrag = false;
                m_blockSameFolderDrop = false;
                m_forwardedToInner = false;

                if (HasClipboardFormat(pDataObj, g_cfSourceFence))
                {
                    m_interceptFenceDrag = true;
                    *pdwEffect = (*pdwEffect & DROPEFFECT_MOVE) ? DROPEFFECT_MOVE : DROPEFFECT_NONE;
                    return S_OK;
                }

                if (HasClipboardFormat(pDataObj, g_cfItemPaths) && AreAllHdropFilesInDesktopFolders(pDataObj))
                {
                    m_blockSameFolderDrop = true;
                    if (pDataObj != nullptr)
                    {
                        m_activeDataObj = pDataObj;
                        m_activeDataObj->AddRef();
                    }
                    if ((grfKeyState & MK_CONTROL) == 0)
                    {
                        *pdwEffect = DROPEFFECT_NONE;
                        return S_OK;
                    }
                }

                if (m_inner != nullptr)
                {
                    m_forwardedToInner = true;
                    return m_inner->DragEnter(pDataObj, grfKeyState, pt, pdwEffect);
                }

                *pdwEffect = DROPEFFECT_NONE;
                return S_OK;
            }

            IFACEMETHODIMP DragOver(DWORD grfKeyState, POINTL pt, DWORD* pdwEffect) override
            {
                CallbackScopeGuard guard;
                if (pdwEffect == nullptr)
                    return E_INVALIDARG;

                if (m_interceptFenceDrag)
                {
                    *pdwEffect = (*pdwEffect & DROPEFFECT_MOVE) ? DROPEFFECT_MOVE : DROPEFFECT_NONE;
                    return S_OK;
                }

                if (m_blockSameFolderDrop)
                {
                    if ((grfKeyState & MK_CONTROL) == 0)
                    {
                        if (m_forwardedToInner && m_inner != nullptr)
                        {
                            m_inner->DragLeave();
                            m_forwardedToInner = false;
                        }
                        *pdwEffect = DROPEFFECT_NONE;
                        return S_OK;
                    }

                    if (!m_forwardedToInner && m_inner != nullptr && m_activeDataObj != nullptr)
                    {
                        m_forwardedToInner = true;
                        return m_inner->DragEnter(m_activeDataObj, grfKeyState, pt, pdwEffect);
                    }
                }

                if (m_forwardedToInner && m_inner != nullptr)
                    return m_inner->DragOver(grfKeyState, pt, pdwEffect);

                *pdwEffect = DROPEFFECT_NONE;
                return S_OK;
            }

            IFACEMETHODIMP DragLeave() override
            {
                CallbackScopeGuard guard;
                const bool wasForwarded = m_forwardedToInner;
                ReleaseActiveDataObj();
                m_interceptFenceDrag = false;
                m_blockSameFolderDrop = false;
                m_forwardedToInner = false;

                if (wasForwarded && m_inner != nullptr)
                    return m_inner->DragLeave();

                return S_OK;
            }

            IFACEMETHODIMP Drop(IDataObject* pDataObj, DWORD grfKeyState, POINTL pt, DWORD* pdwEffect) override
            {
                CallbackScopeGuard guard;
                if (pdwEffect == nullptr)
                    return E_INVALIDARG;

                const bool wasFence = m_interceptFenceDrag || HasClipboardFormat(pDataObj, g_cfSourceFence);
                const bool wasBlockedSameFolder = m_blockSameFolderDrop && ((grfKeyState & MK_CONTROL) == 0);
                const bool wasForwarded = m_forwardedToInner;
                ReleaseActiveDataObj();
                m_interceptFenceDrag = false;
                m_blockSameFolderDrop = false;
                m_forwardedToInner = false;

                if (wasFence || wasBlockedSameFolder)
                {
                    if (wasForwarded && m_inner != nullptr)
                        m_inner->DragLeave();
                    *pdwEffect = DROPEFFECT_NONE;
                    return S_OK;
                }

                if (m_inner != nullptr)
                {
                    if (g_filterEnabled && !g_hiddenKeys.empty() && g_listViewHwnd != nullptr)
                    {
                        IFolderView* folderView = nullptr;
                        IShellFolder* desktopFolder = nullptr;
                        if (EnsureDesktopFolderView(&folderView, &desktopFolder))
                        {
                            const bool internalDrag = AreAllHdropFilesInDesktopFolders(pDataObj);
                            const UINT dropCount = GetHdropFileCount(pDataObj);
                            g_layoutEngine.YieldCollidingHiddenForDrop(
                                g_listViewHwnd,
                                folderView,
                                desktopFolder,
                                POINT{ pt.x, pt.y },
                                g_hasLastDragStart,
                                g_lastDragStartClientPt,
                                internalDrag,
                                dropCount,
                                &NormalizeKeyInto,
                                &ShouldHideKeyOnUiThread);
                        }
                    }
                    g_hasLastDragStart = false;

                    if (!wasForwarded)
                    {
                        DWORD enterEffect = *pdwEffect;
                        m_inner->DragEnter(pDataObj, grfKeyState, pt, &enterEffect);
                    }
                    const HRESULT hr = m_inner->Drop(pDataObj, grfKeyState, pt, pdwEffect);
                    PostLayoutRelayoutOnce();
                    return hr;
                }

                g_hasLastDragStart = false;
                *pdwEffect = DROPEFFECT_NONE;
                return S_OK;
            }

        private:
            ~DesktopDropTargetProxy() noexcept
            {
                DetachInner();
            }

            void ReleaseActiveDataObj() noexcept
            {
                if (m_activeDataObj != nullptr)
                {
                    m_activeDataObj->Release();
                    m_activeDataObj = nullptr;
                }
            }

            std::atomic<ULONG> m_refCount{ 1 };
            IDropTarget* m_inner = nullptr;
            IDataObject* m_activeDataObj = nullptr;
            bool m_interceptFenceDrag = false;
            bool m_blockSameFolderDrop = false;
            bool m_forwardedToInner = false;
        };

        IDropTarget* GetRegisteredDropTarget(HWND hwnd) noexcept
        {
            if (hwnd == nullptr || !IsWindow(hwnd))
                return nullptr;
            return reinterpret_cast<IDropTarget*>(GetPropW(hwnd, L"OleDropTargetInterface"));
        }

        IDropTarget* FindOriginalDesktopDropTarget(HWND defViewHwnd, HWND listViewHwnd) noexcept
        {
            if (IDropTarget* dt = GetRegisteredDropTarget(listViewHwnd))
                return dt;
            if (IDropTarget* dt = GetRegisteredDropTarget(defViewHwnd))
                return dt;

            HWND parent = GetParent(defViewHwnd);
            if (IDropTarget* dt = GetRegisteredDropTarget(parent))
                return dt;

            HWND root = GetAncestor(defViewHwnd, GA_ROOT);
            if (root != parent)
            {
                if (IDropTarget* dt = GetRegisteredDropTarget(root))
                    return dt;
            }

            HWND progman = FindWindowW(L"Progman", nullptr);
            if (progman != parent && progman != root)
            {
                if (IDropTarget* dt = GetRegisteredDropTarget(progman))
                    return dt;
            }

            return nullptr;
        }

        void InstallDesktopDropTargetProxy(HWND defViewHwnd, HWND listViewHwnd) noexcept
        {
            if (g_dropTargetInstalled)
                return;

            HWND ownerHwnd = nullptr;
            IDropTarget* existingTarget = GetRegisteredDropTarget(listViewHwnd);
            if (existingTarget != nullptr)
            {
                ownerHwnd = listViewHwnd;
            }
            else if ((existingTarget = GetRegisteredDropTarget(defViewHwnd)) != nullptr)
            {
                ownerHwnd = defViewHwnd;
            }

            if (ownerHwnd != nullptr && existingTarget != nullptr)
            {
                existingTarget->AddRef();
                auto* proxy = new (std::nothrow) DesktopDropTargetProxy(existingTarget);
                if (proxy == nullptr)
                {
                    existingTarget->Release();
                    RecordDiagnosticError(FailStage_DropTargetProxy, 0, E_OUTOFMEMORY);
                    return;
                }

                const HRESULT hrRevoke = RevokeDragDrop(ownerHwnd);
                if (SUCCEEDED(hrRevoke))
                {
                    const HRESULT hrReg = RegisterDragDrop(ownerHwnd, proxy);
                    if (SUCCEEDED(hrReg))
                    {
                        g_dropTargetHwnd = ownerHwnd;
                        g_dropTargetProxy = proxy;
                        g_origDropTarget = existingTarget;
                        g_dropTargetReplacedExisting = true;
                        g_dropTargetInstalled = true;
                        return;
                    }

                    RecordDiagnosticError(FailStage_DropTargetProxy, 0, hrReg);
                    RegisterDragDrop(ownerHwnd, existingTarget);
                }
                else
                {
                    RecordDiagnosticError(FailStage_DropTargetProxy, 0, hrRevoke);
                }

                proxy->DetachInner();
                proxy->Release();
                existingTarget->Release();
                return;
            }

            HWND fallbackHwnd = (listViewHwnd != nullptr && IsWindow(listViewHwnd)) ? listViewHwnd : defViewHwnd;
            IDropTarget* origTarget = FindOriginalDesktopDropTarget(defViewHwnd, listViewHwnd);
            if (fallbackHwnd == nullptr || origTarget == nullptr)
            {
                RecordDiagnosticError(FailStage_DropTargetProxy, 0, E_NOINTERFACE);
                return;
            }

            auto* proxy = new (std::nothrow) DesktopDropTargetProxy(origTarget);
            if (proxy == nullptr)
            {
                RecordDiagnosticError(FailStage_DropTargetProxy, 0, E_OUTOFMEMORY);
                return;
            }

            const HRESULT hrReg = RegisterDragDrop(fallbackHwnd, proxy);
            if (SUCCEEDED(hrReg))
            {
                g_dropTargetHwnd = fallbackHwnd;
                g_dropTargetProxy = proxy;
                g_origDropTarget = nullptr;
                g_dropTargetReplacedExisting = false;
                g_dropTargetInstalled = true;
            }
            else
            {
                RecordDiagnosticError(FailStage_DropTargetProxy, 0, hrReg);
                proxy->DetachInner();
                proxy->Release();
            }
        }

        void UninstallDesktopDropTargetProxy() noexcept
        {
            if (g_dropTargetInstalled && g_dropTargetHwnd != nullptr && IsWindow(g_dropTargetHwnd))
            {
                RevokeDragDrop(g_dropTargetHwnd);
                if (g_dropTargetReplacedExisting && g_origDropTarget != nullptr)
                    RegisterDragDrop(g_dropTargetHwnd, g_origDropTarget);
            }

            g_dropTargetInstalled = false;
            g_dropTargetReplacedExisting = false;
            g_dropTargetHwnd = nullptr;

            if (g_dropTargetProxy != nullptr)
            {
                g_dropTargetProxy->DetachInner();
                g_dropTargetProxy->Release();
                g_dropTargetProxy = nullptr;
            }

            if (g_origDropTarget != nullptr)
            {
                g_origDropTarget->Release();
                g_origDropTarget = nullptr;
            }
        }

        DWORD WINAPI DeferredUnloadProc(LPVOID param) noexcept
        {
            auto* mod = static_cast<HMODULE>(param);

            bool safeToUnload = false;
            for (int i = 0; i < 200; ++i)
            {
                if (g_activeCallbacks.load(std::memory_order_acquire) <= 0)
                {
                    safeToUnload = true;
                    break;
                }
                Sleep(25);
            }

            if (!safeToUnload)
                return 0;

            Sleep(50);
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

            // Primary path (Medium-IL host): zero-overhead wait directly on process handle.
            HANDLE ownerProcess = OpenProcess(SYNCHRONIZE, FALSE, ownerPid);
            if (ownerProcess != nullptr)
            {
                g_ownerWatchPipeFallback.store(false, std::memory_order_release);
                HANDLE handles[2] = { stopEvent, ownerProcess };
                const DWORD waitResult = WaitForMultipleObjects(2, handles, FALSE, INFINITE);
                CloseHandle(ownerProcess);
                if (waitResult == WAIT_OBJECT_0 + 1 && IsWindow(defView))
                {
                    PostMessageW(defView, g_wmDetach, 0, 0);
                }
                return 0;
            }

            // Cross-IL fallback (Elevated High-IL FishZeta -> Medium-IL explorer.exe):
            // connect to owner's Medium-IL named pipe and perform overlapped read; OS kernel
            // breaks the pipe instantaneously on process crash or termination.
            wchar_t pipeName[128]{};
            _snwprintf_s(pipeName, _TRUNCATE, L"%s%lu", kOwnerWatchPipePrefix, static_cast<unsigned long>(ownerPid));
            HANDLE hPipe = CreateFileW(
                pipeName,
                GENERIC_READ,
                0,
                nullptr,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED,
                nullptr);

            if (hPipe != INVALID_HANDLE_VALUE)
            {
                g_ownerWatchPipeFallback.store(true, std::memory_order_release);
                OVERLAPPED ov{};
                ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
                if (ov.hEvent != nullptr)
                {
                    uint8_t dummy = 0;
                    DWORD bytesRead = 0;
                    const BOOL readOk = ReadFile(hPipe, &dummy, 1, &bytesRead, &ov);
                    const DWORD readErr = readOk ? ERROR_SUCCESS : GetLastError();
                    bool ownerDied = false;

                    if (!readOk && readErr == ERROR_IO_PENDING)
                    {
                        HANDLE handles[2] = { stopEvent, ov.hEvent };
                        const DWORD waitResult = WaitForMultipleObjects(2, handles, FALSE, INFINITE);
                        if (waitResult == WAIT_OBJECT_0)
                        {
                            CancelIoEx(hPipe, &ov);
                            DWORD ignored = 0;
                            GetOverlappedResult(hPipe, &ov, &ignored, TRUE);
                        }
                        else if (waitResult == WAIT_OBJECT_0 + 1)
                        {
                            ownerDied = true;
                        }
                    }
                    else
                    {
                        // Pipe broke or closed immediately before wait began.
                        ownerDied = (WaitForSingleObject(stopEvent, 0) != WAIT_OBJECT_0);
                    }

                    CloseHandle(ov.hEvent);
                    CloseHandle(hPipe);

                    if (ownerDied && IsWindow(defView))
                        PostMessageW(defView, g_wmDetach, 0, 0);
                    return 0;
                }

                CloseHandle(hPipe);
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

            g_ownerWatchPipeFallback.store(false, std::memory_order_release);
        }

        void StartWatchThread(DWORD ownerPid, HWND defViewHwnd) noexcept
        {
            StopWatchThread();
            if (ownerPid == 0 || defViewHwnd == nullptr)
                return;

            g_stopWatchEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (g_stopWatchEvent == nullptr)
                return;

            auto* args = new (std::nothrow) WatchThreadArgs{ ownerPid, defViewHwnd, g_stopWatchEvent };
            if (args == nullptr)
            {
                CloseHandle(g_stopWatchEvent);
                g_stopWatchEvent = nullptr;
                return;
            }

            g_watchThread = CreateThread(nullptr, 0, OwnerWatchThreadProc, args, 0, nullptr);
            if (g_watchThread == nullptr)
            {
                delete args;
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
            CallbackScopeGuard guard;

            if (uMsg == g_wmSync)
            {
                HandleFilterSync();
                return 0;
            }

            if (uMsg == g_wmSnapshot)
            {
                HandleSnapshotCommand();
                return 0;
            }

            if (uMsg == g_wmDeferredRepaint)
            {
                g_deferredRepaintPosted = false;
                InvalidateHiddenIndexCache();
                EnsureHiddenIndexCacheFresh(false);
                ClearHiddenSelectionAndFocus();
                RepaintListView(g_listViewHwnd);
                return 0;
            }

            if (uMsg == g_wmLayoutRelayout)
            {
                g_layoutRelayoutPosted = false;
                IFolderView* folderView = nullptr;
                IShellFolder* desktopFolder = nullptr;
                if (EnsureDesktopFolderView(&folderView, &desktopFolder))
                {
                    HRESULT layoutHr = S_OK;
                    g_layoutEngine.OnDesktopMutated(
                        g_listViewHwnd,
                        folderView,
                        desktopFolder,
                        &NormalizeKeyInto,
                        &ShouldHideKeyOnUiThread,
                        &layoutHr);
                    if (FAILED(layoutHr))
                        RecordDiagnosticError(FailStage_LayoutApply, 0, layoutHr);
                }
                InvalidateHiddenIndexCache();
                EnsureHiddenIndexCacheFresh(false);
                ClearHiddenSelectionAndFocus();
                RepaintListView(g_listViewHwnd);
                PublishDiagnostics(false);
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

            if (uMsg == WM_NOTIFY && lParam != 0)
            {
                const auto* nmhdr = reinterpret_cast<const NMHDR*>(lParam);
                if (nmhdr->hwndFrom == g_listViewHwnd)
                {
                    switch (nmhdr->code)
                    {
                    case LVN_ODCACHEHINT:
                    case LVN_INSERTITEM:
                    case LVN_DELETEITEM:
                    case LVN_DELETEALLITEMS:
                    case LVN_ENDLABELEDITW:
                        InvalidateHiddenIndexCache();
                        break;
                    default:
                        break;
                    }

                    if (g_filterEnabled)
                    {
                        switch (nmhdr->code)
                        {
                        case NM_CUSTOMDRAW:
                        {
                            const auto* cd = reinterpret_cast<const NMLVCUSTOMDRAW*>(lParam);
                            if (cd->nmcd.dwDrawStage == CDDS_PREPAINT)
                            {
                                EnsureHiddenIndexCacheFresh(true);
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
                            if (!g_clearingSelection
                                && ((nmlv->uNewState & (LVIS_SELECTED | LVIS_FOCUSED)) != 0)
                                && IsHiddenIndex(nmlv->iItem))
                            {
                                return TRUE;
                            }
                            break;
                        }
                        case LVN_ODSTATECHANGED:
                        {
                            const auto* od = reinterpret_cast<const NMLVODSTATECHANGE*>(lParam);
                            if (!g_clearingSelection && (od->uNewState & (LVIS_SELECTED | LVIS_FOCUSED)) != 0)
                            {
                                ClearHiddenSelectionRange(od->iFrom, od->iTo);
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
                            if (IsHiddenIndexVerified(nmlv->iItem))
                                return (nmhdr->code == LVN_BEGINLABELEDITW) ? TRUE : 0;
                            break;
                        }
                        default:
                            break;
                        }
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
            CallbackScopeGuard guard;

            if (uMsg == WM_NCDESTROY)
            {
                CancelRightDrag(false);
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
            case LVM_ARRANGE:
            {
                InvalidateHiddenIndexCache();
                const LRESULT res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                InvalidateHiddenIndexCache();
                PostLayoutRelayoutOnce();
                return res;
            }

            case LVM_REDRAWITEMS:
            case LVM_UPDATE:
            {
                InvalidateHiddenIndexCache();
                const LRESULT res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                InvalidateHiddenIndexCache();
                return res;
            }

            case LVM_HITTEST:
            case LVM_SUBITEMHITTEST:
            {
                const LRESULT hit = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                if (g_filterEnabled && lParam != 0)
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

            case LVM_GETNEXTITEM:
            {
                constexpr UINT kDirectionalMask = LVNI_ABOVE | LVNI_BELOW | LVNI_TOLEFT | LVNI_TORIGHT;
                if (g_filterEnabled && (static_cast<UINT>(lParam) & kDirectionalMask) != 0)
                {
                    int current = static_cast<int>(wParam);
                    for (int guardStep = 0; guardStep < 256; ++guardStep)
                    {
                        const int next = static_cast<int>(DefSubclassProc(hWnd, uMsg, static_cast<WPARAM>(current), lParam));
                        if (next < 0 || next == current)
                            return -1;
                        if (!IsHiddenIndex(next))
                            return next;
                        current = next;
                    }
                    return -1;
                }
                break;
            }

            case LVM_FINDITEMW:
            case LVM_FINDITEMA:
            {
                if (g_filterEnabled && lParam != 0)
                {
                    int start = static_cast<int>(wParam);
                    for (int guardStep = 0; guardStep < 256; ++guardStep)
                    {
                        const int found = static_cast<int>(DefSubclassProc(hWnd, uMsg, static_cast<WPARAM>(start), lParam));
                        if (found < 0)
                            return -1;
                        if (!IsHiddenIndex(found))
                            return found;
                        start = found;
                    }
                    return -1;
                }
                break;
            }

            case LVM_SETITEMSTATE:
            {
                if (g_filterEnabled && !g_clearingSelection && lParam != 0)
                {
                    const auto* lvi = reinterpret_cast<const LVITEMW*>(lParam);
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

            case WM_CONTEXTMENU:
            {
                if (g_filterEnabled)
                    ClearHiddenSelectionAndFocus();
                break;
            }

            case WM_LBUTTONDBLCLK:
            {
                const int hit = RawHitTest(hWnd, lParam);
                const bool onHidden = g_filterEnabled && IsHiddenIndexVerified(hit);
                const bool onBlank = (hit < 0) || onHidden;

                if (onBlank && g_doubleClickNotify && g_callbackHwnd != nullptr && IsWindow(g_callbackHwnd) && g_wmDesktopDoubleClick != 0)
                {
                    POINT pt{ static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)) };
                    ClientToScreen(hWnd, &pt);
                    PostMessageW(g_callbackHwnd, g_wmDesktopDoubleClick, static_cast<WPARAM>(pt.x), static_cast<LPARAM>(pt.y));
                }

                if (onHidden)
                    return 0;
                break;
            }

            case WM_LBUTTONDOWN:
            {
                if (g_rDragTracking)
                    CancelRightDrag(true);

                const int hit = RawHitTest(hWnd, lParam);
                if (g_filterEnabled && IsHiddenIndexVerified(hit))
                {
                    g_hasLastDragStart = false;
                    if ((wParam & (MK_CONTROL | MK_SHIFT)) == 0)
                        ClearAllSelection();
                    SetFocus(hWnd);
                    return 0;
                }

                if (hit >= 0)
                {
                    g_lastDragStartClientPt = POINT{
                        static_cast<short>(LOWORD(lParam)),
                        static_cast<short>(HIWORD(lParam))
                    };
                    g_hasLastDragStart = true;
                }
                else
                {
                    g_hasLastDragStart = false;
                }
                break;
            }

            case WM_RBUTTONDOWN:
            {
                const int hit = RawHitTest(hWnd, lParam);
                const bool onHidden = g_filterEnabled && IsHiddenIndexVerified(hit);
                const bool onBlank = (hit < 0) || onHidden;

                if (onBlank && g_rightDragCreateFence && g_callbackHwnd != nullptr && IsWindow(g_callbackHwnd))
                {
                    ClearAllSelection();
                    SetFocus(hWnd);
                    POINT pt{ static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)) };
                    ClientToScreen(hWnd, &pt);
                    g_rDragStartScreen = pt;
                    g_rDragCurrentScreen = pt;
                    g_rDragTracking = true;
                    g_rDragActive = false;
                    g_rDragLastUpdateTick = 0;
                    SetCapture(hWnd);
                    return 0;
                }

                if (onHidden)
                {
                    ClearAllSelection();
                    return 0;
                }
                break;
            }

            case WM_MOUSEMOVE:
            {
                if (g_rDragTracking)
                {
                    if ((wParam & MK_RBUTTON) == 0)
                    {
                        CancelRightDrag(true);
                        break;
                    }

                    POINT pt{ static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)) };
                    ClientToScreen(hWnd, &pt);
                    g_rDragCurrentScreen = pt;

                    if (!g_rDragActive)
                    {
                        const int minDx = std::max(8, GetSystemMetrics(SM_CXDRAG));
                        const int minDy = std::max(8, GetSystemMetrics(SM_CYDRAG));
                        if (std::abs(pt.x - g_rDragStartScreen.x) >= minDx
                            || std::abs(pt.y - g_rDragStartScreen.y) >= minDy)
                        {
                            g_rDragActive = true;
                        }
                    }

                    if (g_rDragActive && g_callbackHwnd != nullptr && IsWindow(g_callbackHwnd) && g_wmRightDragUpdate != 0)
                    {
                        const ULONGLONG now = GetTickCount64();
                        if (g_rDragLastUpdateTick == 0 || (now - g_rDragLastUpdateTick) >= kRightDragUpdateThrottleMs)
                        {
                            g_rDragLastUpdateTick = now;
                            const RECT rect = MakeNormalizedRect(g_rDragStartScreen, g_rDragCurrentScreen);
                            uint32_t seq = 0;
                            if (WriteDesktopEventShared(rect, {}, seq))
                                PostMessageW(g_callbackHwnd, g_wmRightDragUpdate, static_cast<WPARAM>(seq), 0);
                        }
                    }

                    return 0;
                }
                break;
            }

            case WM_RBUTTONUP:
            {
                if (g_rDragTracking)
                {
                    const bool wasActive = g_rDragActive;
                    g_rDragTracking = false;
                    g_rDragActive = false;
                    if (GetCapture() == hWnd)
                        ReleaseCapture();

                    POINT pt{ static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)) };
                    ClientToScreen(hWnd, &pt);

                    if (wasActive)
                    {
                        const RECT rect = MakeNormalizedRect(g_rDragStartScreen, pt);
                        auto capturedItems = CollectVisibleItemsInScreenRect(rect);
                        uint32_t seq = 0;
                        if (g_callbackHwnd != nullptr && IsWindow(g_callbackHwnd) && g_wmRightDragComplete != 0
                            && WriteDesktopEventShared(rect, capturedItems, seq))
                        {
                            PostMessageW(g_callbackHwnd, g_wmRightDragComplete, static_cast<WPARAM>(seq), 0);
                        }
                        return 0;
                    }

                    ClearAllSelection();
                    if (g_defViewHwnd != nullptr)
                        SendMessageW(g_defViewHwnd, WM_CONTEXTMENU, reinterpret_cast<WPARAM>(hWnd), MAKELPARAM(pt.x, pt.y));
                    return 0;
                }

                if (g_filterEnabled && IsHiddenIndexVerified(RawHitTest(hWnd, lParam)))
                {
                    ClearAllSelection();
                    POINT pt{ static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)) };
                    ClientToScreen(hWnd, &pt);
                    if (g_defViewHwnd != nullptr)
                        SendMessageW(g_defViewHwnd, WM_CONTEXTMENU, reinterpret_cast<WPARAM>(hWnd), MAKELPARAM(pt.x, pt.y));
                    return 0;
                }
                break;
            }

            case WM_CAPTURECHANGED:
            case WM_CANCELMODE:
            {
                if (g_rDragTracking)
                    CancelRightDrag(false);
                break;
            }

            case WM_KEYDOWN:
            {
                if (wParam == VK_ESCAPE && g_rDragTracking)
                {
                    CancelRightDrag(true);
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

    void SetSelfModule(HMODULE selfModule) noexcept
    {
        g_selfModule = selfModule;
    }

    void EnsureGlobalsInitialized() noexcept
    {
        InitOnceExecuteOnce(&g_globalsInitOnce, InitGlobalsOnceProc, nullptr, nullptr);
    }

    UINT GetAttachMessage() noexcept { EnsureGlobalsInitialized(); return g_wmAttach; }
    UINT GetSyncMessage() noexcept { EnsureGlobalsInitialized(); return g_wmSync; }
    UINT GetDetachMessage() noexcept { EnsureGlobalsInitialized(); return g_wmDetach; }
    UINT GetSnapshotMessage() noexcept { EnsureGlobalsInitialized(); return g_wmSnapshot; }
    bool IsAttached() noexcept { return g_attached.load(std::memory_order_acquire); }

    bool AttachToDesktop(HWND defViewHwnd, HWND listViewHwnd, DWORD ownerPid) noexcept
    {
        EnsureGlobalsInitialized();

        if (defViewHwnd == nullptr || listViewHwnd == nullptr || !IsWindow(defViewHwnd) || !IsWindow(listViewHwnd))
        {
            RecordDiagnosticError(FailStage_FindDesktopWindow, ERROR_INVALID_WINDOW_HANDLE, S_OK);
            g_hookState = HookState_Faulted;
            PublishDiagnostics(false);
            return false;
        }

        if (g_attached.load(std::memory_order_acquire))
        {
            if (g_defViewHwnd == defViewHwnd && g_listViewHwnd == listViewHwnd)
            {
                CloseMappings();
                g_lastRepositionSeq = 0;
                StartWatchThread(ownerPid, defViewHwnd);
                HandleFilterSync();
                SignalNamedEvent(kReadyEventName);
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
        g_lastRepositionSeq = 0;
        g_deferredRepaintPosted = false;
        g_layoutRelayoutPosted = false;
        g_hasLastDragStart = false;
        g_hookState = HookState_Attaching;
        ClearDiagnosticError();

        g_defViewSubclassed = SetWindowSubclass(defViewHwnd, DefViewSubclassProc, kSubclassId, 0) != FALSE;
        g_listViewSubclassed = SetWindowSubclass(listViewHwnd, ListViewSubclassProc, kSubclassId, 0) != FALSE;
        if (!g_defViewSubclassed || !g_listViewSubclassed)
        {
            RecordDiagnosticError(FailStage_SubclassWindow, GetLastError(), S_OK);
            g_hookState = HookState_Faulted;
            PublishDiagnostics(false);
            DetachFromDesktop(false);
            return false;
        }

        g_attached.store(true, std::memory_order_release);

        InstallDesktopDropTargetProxy(defViewHwnd, listViewHwnd);
        StartWatchThread(ownerPid, defViewHwnd);
        HandleFilterSync();
        SignalNamedEvent(kReadyEventName);
        return true;
    }

    void DetachFromDesktop(bool scheduleUnload) noexcept
    {
        bool expected = false;
        if (!g_detaching.compare_exchange_strong(expected, true, std::memory_order_acq_rel))
            return;

        g_hookState = HookState_Detaching;

        HWND listView = g_listViewHwnd;
        HWND defView = g_defViewHwnd;

        CancelRightDrag(false);
        UninstallDesktopDropTargetProxy();

        IFolderView* folderView = nullptr;
        IShellFolder* desktopFolder = nullptr;
        if (listView != nullptr && IsWindow(listView) && EnsureDesktopFolderView(&folderView, &desktopFolder))
        {
            g_layoutEngine.RestoreAllAndReset(listView, folderView, desktopFolder, &NormalizeKeyInto);
        }
        else
        {
            g_layoutEngine.RestoreAllAndReset(nullptr, nullptr, nullptr, &NormalizeKeyInto);
        }

        g_filterEnabled = false;
        g_doubleClickNotify = false;
        g_rightDragCreateFence = false;
        g_layoutRelayoutPosted = false;
        g_hasLastDragStart = false;
        g_callbackHwnd = nullptr;
        g_lastRepositionSeq = 0;
        g_hiddenKeys.clear();
        g_hiddenMask.clear();
        g_hiddenIndexList.clear();
        g_cachedLvCount = -1;
        g_indexCacheValid = false;
        g_indexCacheDirty = true;
        g_deferredRepaintPosted = false;

        if (g_listViewSubclassed && listView != nullptr && IsWindow(listView))
            RemoveWindowSubclass(listView, ListViewSubclassProc, kSubclassId);
        if (g_defViewSubclassed && defView != nullptr && IsWindow(defView))
            RemoveWindowSubclass(defView, DefViewSubclassProc, kSubclassId);

        g_listViewSubclassed = false;
        g_defViewSubclassed = false;
        g_defViewHwnd = nullptr;
        g_listViewHwnd = nullptr;
        g_attached.store(false, std::memory_order_release);
        g_hookState = HookState_Detached;

        PublishDiagnostics(false);
        ReleaseCachedDesktopCom();
        StopWatchThread();
        CloseMappings();

        // Repaint without IShellView::Refresh() so every icon immediately reappears at its native coordinate.
        RepaintListView(listView);

        // Signal host that all subclasses, COM references, and layouts have been restored cleanly.
        SignalNamedEvent(kDetachedEventName);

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
