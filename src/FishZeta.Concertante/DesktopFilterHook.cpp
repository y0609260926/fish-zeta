#include "DesktopFilterHook.h"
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
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <new>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace FishZeta::Concertante
{
    namespace
    {
        constexpr UINT_PTR kSubclassId = 0x465A4446u;
        constexpr UINT_PTR kPostRefreshPositionTimerId = 0x465A0001u;
        constexpr UINT_PTR kExpelHiddenTimerId = 0x465A0002u;
        constexpr UINT kPostRefreshPositionIntervalMs = 40u;
        constexpr int kPostRefreshPositionMaxTicks = 35;
        constexpr UINT kExpelHiddenDelayMs = 120u;
        constexpr ULONGLONG kExpelCooldownMs = 300u;
        constexpr ULONGLONG kExpelBudgetResetMs = 5000u;
        constexpr int kMaxExpelRefreshesPerGen = 2;
        constexpr int kMaxSeqlockRetries = 8;
        constexpr ULONGLONG kRightDragUpdateThrottleMs = 14;
        constexpr int kDropGridCols = 4;
        constexpr int kDropGridStepX = 88;
        constexpr int kDropGridStepY = 96;
        constexpr size_t kIShellFolderEnumObjectsVtblIndex = 4;
        constexpr wchar_t kUserFilesKeyLower[] = L"shell:::{59031a47-3f72-44a7-89c5-5595fe6b30ee}";
        constexpr wchar_t kControlPanelKeyLower[] = L"shell:::{5399e694-6ce5-4d6c-8fce-1d8870fdcba0}";
        constexpr wchar_t kControlPanelAltKeyLower[] = L"shell:::{26ee0668-a00a-44d7-9371-beb064c98683}";

        struct TransparentWStringHash
        {
            using is_transparent = void;

            size_t operator()(std::wstring_view sv) const noexcept
            {
                return std::hash<std::wstring_view>{}(sv);
            }

            size_t operator()(const std::wstring& s) const noexcept
            {
                return std::hash<std::wstring_view>{}(s);
            }
        };

        struct TransparentWStringEqual
        {
            using is_transparent = void;

            bool operator()(std::wstring_view a, std::wstring_view b) const noexcept
            {
                return a == b;
            }
        };

        using KeySet = std::unordered_set<std::wstring, TransparentWStringHash, TransparentWStringEqual>;
        using PosMap = std::unordered_map<std::wstring, POINT, TransparentWStringHash, TransparentWStringEqual>;

        struct FilterSnapshot
        {
            bool Enabled = false;
            KeySet HiddenKeys;
            std::wstring ProfileDirLower;
            bool HideControlPanelAlt = false;
        };

        using FnShellFolderEnumObjects = HRESULT(STDMETHODCALLTYPE*)(IShellFolder*, HWND, SHCONTF, IEnumIDList**);

        HMODULE g_selfModule = nullptr;
        HMODULE g_pinnedRef = nullptr;

        // FishZeta -> Explorer messages
        UINT g_wmAttach = 0;
        UINT g_wmSync = 0;
        UINT g_wmDetach = 0;
        UINT g_wmClearSel = 0;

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
        std::atomic<HWND> g_defViewHwndAtomic{ nullptr };
        std::atomic<HWND> g_listViewHwndAtomic{ nullptr };
        std::atomic<HWND> g_browserHwndAtomic{ nullptr };
        DesktopDropTargetProxy* g_dropTargetProxy = nullptr;
        bool g_dropTargetInstalled = false;
        bool g_defViewSubclassed = false;
        bool g_listViewSubclassed = false;
        std::atomic<bool> g_attached{ false };
        std::atomic<bool> g_detaching{ false };
        std::atomic<int32_t> g_activeCallbacks{ 0 };
        std::atomic<int32_t> g_activeEnumWrappers{ 0 };

        // IShellFolder::EnumObjects vtable hook state (CDesktopFolder, scoped to Desktop view only)
        void** g_desktopEnumSlot = nullptr;
        std::atomic<FnShellFolderEnumObjects> g_origDesktopEnumObjects{ nullptr };
        bool g_enumHookInstalled = false;
        bool g_enumHookSlotForeign = false;
        bool g_everFiltered = false;

        // Thread-safe immutable filter snapshot shared with background CItemCollection enum threads
        SRWLOCK g_filterSnapshotLock = SRWLOCK_INIT;
        std::shared_ptr<const FilterSnapshot> g_filterSnapshot;

        // Filter shared memory (FishZeta -> Explorer)
        HANDLE g_mapHandle = nullptr;
        const uint8_t* g_mapView = nullptr;

        // Event shared memory (Explorer -> FishZeta)
        HANDLE g_eventMapHandle = nullptr;
        uint8_t* g_eventMapView = nullptr;
        uint32_t g_eventGeneration = 0;
        uint32_t g_eventSeq = 0;

        // Cached in-process desktop Shell COM interfaces (Explorer UI STA thread only)
        IShellView* g_cachedShellView = nullptr;
        IFolderView* g_cachedFolderView = nullptr;
        IShellFolder* g_cachedDesktopFolder = nullptr;

        HANDLE g_stopWatchEvent = nullptr;
        HANDLE g_watchThread = nullptr;

        // Filter & feature flags (Explorer UI STA thread)
        bool g_filterEnabled = false;
        bool g_doubleClickNotify = false;
        bool g_rightDragCreateFence = false;
        uint32_t g_lastGeneration = 0;
        KeySet g_hiddenKeys;
        bool g_indexCacheDirty = true;
        std::vector<uint8_t> g_hiddenMask;
        std::vector<int> g_hiddenIndexList;
        std::wstring g_normalizeScratch;
        std::wstring g_lowercaseScratch;
        std::wstring g_cachedProfileDirLower;

        // Drop-point & pre-hide position restoration state (Explorer UI STA thread)
        uint32_t g_lastRepositionSeq = 0;
        POINT g_pendingRepositionScreenPt{};
        std::vector<std::wstring> g_pendingRepositionKeys;
        PosMap g_savedHiddenPositions;
        PosMap g_pendingRestorePositions;
        bool g_positionTimerActive = false;
        int g_positionTimerTicks = 0;

        // Debounced expel-hidden refresh guard for transient SHCNE_CREATE items
        bool g_expelTimerActive = false;
        uint32_t g_expelGeneration = 0;
        int g_expelCountForGen = 0;
        ULONGLONG g_lastExpelTick = 0;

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

        inline uint32_t ReadSeqlockAcquire(const uint32_t* ptr) noexcept
        {
            return static_cast<uint32_t>(ReadAcquire(reinterpret_cast<const volatile LONG*>(ptr)));
        }

        inline void WriteSeqlockRelease(uint32_t* ptr, uint32_t value) noexcept
        {
            WriteRelease(reinterpret_cast<volatile LONG*>(ptr), static_cast<LONG>(value));
        }

        void NormalizeKeyWithScratch(const wchar_t* raw, std::wstring& out, std::wstring& lowerScratch) noexcept
        {
            out.clear();
            if (raw == nullptr || raw[0] == L'\0')
                return;

            try
            {
                if (raw[0] == L':' && raw[1] == L':')
                {
                    out.assign(L"shell:::");
                    out.append(raw + 2);
                }
                else
                {
                    out.assign(raw);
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

        void NormalizeKeyLocal(const wchar_t* raw, std::wstring& out) noexcept
        {
            std::wstring localScratch;
            NormalizeKeyWithScratch(raw, out, localScratch);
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

        bool ShouldHideNormalizedKey(const FilterSnapshot& snap, std::wstring_view key) noexcept
        {
            if (!snap.Enabled || key.empty())
                return false;
            if (snap.HiddenKeys.find(key) != snap.HiddenKeys.end())
                return true;
            if (!snap.ProfileDirLower.empty() && key == snap.ProfileDirLower)
                return true;
            if (snap.HideControlPanelAlt && key == kControlPanelAltKeyLower)
                return true;
            return false;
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
            return false;
        }

        void PublishFilterSnapshot(bool enabled, const KeySet& keys) noexcept
        {
            std::shared_ptr<FilterSnapshot> next;
            if (enabled && !keys.empty())
            {
                try
                {
                    next = std::make_shared<FilterSnapshot>();
                    next->Enabled = true;
                    next->HiddenKeys = keys;
                    if (keys.find(std::wstring_view(kUserFilesKeyLower)) != keys.end())
                        next->ProfileDirLower = EnsureProfileDirLower();
                    next->HideControlPanelAlt = (keys.find(std::wstring_view(kControlPanelKeyLower)) != keys.end());
                }
                catch (...)
                {
                    next.reset();
                }
            }

            AcquireSRWLockExclusive(&g_filterSnapshotLock);
            g_filterSnapshot = std::move(next);
            ReleaseSRWLockExclusive(&g_filterSnapshotLock);
        }

        void ClearFilterSnapshot() noexcept
        {
            AcquireSRWLockExclusive(&g_filterSnapshotLock);
            g_filterSnapshot.reset();
            ReleaseSRWLockExclusive(&g_filterSnapshotLock);
        }

        std::shared_ptr<const FilterSnapshot> GetFilterSnapshot() noexcept
        {
            AcquireSRWLockShared(&g_filterSnapshotLock);
            auto snap = g_filterSnapshot;
            ReleaseSRWLockShared(&g_filterSnapshotLock);
            return snap;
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

            HWND browserHwnd = nullptr;
            if (SUCCEEDED(browser->GetWindow(&browserHwnd)) && browserHwnd != nullptr)
                g_browserHwndAtomic.store(browserHwnd, std::memory_order_release);

            IShellView* shellView = nullptr;
            hr = browser->QueryActiveShellView(&shellView);
            browser->Release();
            if (FAILED(hr) || shellView == nullptr)
                return false;

            IFolderView* folderView = nullptr;
            hr = shellView->QueryInterface(IID_PPV_ARGS(&folderView));
            if (FAILED(hr) || folderView == nullptr)
            {
                shellView->Release();
                return false;
            }

            IShellFolder* desktopFolder = nullptr;
            hr = folderView->GetFolder(IID_PPV_ARGS(&desktopFolder));
            if (FAILED(hr) || desktopFolder == nullptr)
            {
                folderView->Release();
                shellView->Release();
                return false;
            }

            g_cachedShellView = shellView;
            g_cachedFolderView = folderView;
            g_cachedDesktopFolder = desktopFolder;
            *outFolderView = g_cachedFolderView;
            *outFolder = g_cachedDesktopFolder;
            return true;
        }

        // Thread-safe IEnumIDList decorator that filters fenced items out of Desktop CDefView's
        // data source before they ever enter SysListView32 / CLVSlotsManager.
        class FilteringEnumIDList final : public IEnumIDList
        {
        public:
            FilteringEnumIDList(
                IEnumIDList* inner,
                IShellFolder* folder,
                std::shared_ptr<const FilterSnapshot> snapshot) noexcept
                : m_inner(inner)
                , m_folder(folder)
                , m_snapshot(std::move(snapshot))
            {
                g_activeEnumWrappers.fetch_add(1, std::memory_order_acq_rel);
                if (m_inner != nullptr)
                    m_inner->AddRef();
                if (m_folder != nullptr)
                    m_folder->AddRef();
            }

            IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override
            {
                if (ppvObject == nullptr)
                    return E_POINTER;

                if (riid == IID_IUnknown || riid == IID_IEnumIDList)
                {
                    *ppvObject = static_cast<IEnumIDList*>(this);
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

            IFACEMETHODIMP Next(ULONG celt, PITEMID_CHILD* rgelt, ULONG* pceltFetched) override
            {
                if (m_inner == nullptr || rgelt == nullptr)
                    return E_INVALIDARG;
                if (celt > 1 && pceltFetched == nullptr)
                    return E_INVALIDARG;
                if (celt == 0)
                {
                    if (pceltFetched != nullptr)
                        *pceltFetched = 0;
                    return S_OK;
                }

                ULONG filled = 0;
                wchar_t nameBuf[2048];
                std::wstring normalized;

                while (filled < celt)
                {
                    PITEMID_CHILD pidl = nullptr;
                    ULONG fetched = 0;
                    const HRESULT hr = m_inner->Next(1, &pidl, &fetched);
                    if (hr != S_OK || fetched == 0 || pidl == nullptr)
                        break;

                    bool skip = false;
                    if (m_snapshot && m_snapshot->Enabled && m_folder != nullptr)
                    {
                        STRRET strret{};
                        if (SUCCEEDED(m_folder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret)))
                        {
                            if (SUCCEEDED(StrRetToBufW(&strret, pidl, nameBuf, static_cast<UINT>(std::size(nameBuf)))))
                            {
                                NormalizeKeyLocal(nameBuf, normalized);
                                skip = ShouldHideNormalizedKey(*m_snapshot, normalized);
                            }
                        }
                    }

                    if (skip)
                    {
                        CoTaskMemFree(pidl);
                        continue;
                    }

                    rgelt[filled++] = pidl;
                }

                if (pceltFetched != nullptr)
                    *pceltFetched = filled;
                return (filled == celt) ? S_OK : S_FALSE;
            }

            IFACEMETHODIMP Skip(ULONG celt) override
            {
                if (m_inner == nullptr)
                    return E_FAIL;

                ULONG skipped = 0;
                while (skipped < celt)
                {
                    PITEMID_CHILD pidl = nullptr;
                    ULONG fetched = 0;
                    const HRESULT hr = Next(1, &pidl, &fetched);
                    if (pidl != nullptr)
                        CoTaskMemFree(pidl);
                    if (hr != S_OK || fetched == 0)
                        return S_FALSE;
                    ++skipped;
                }
                return S_OK;
            }

            IFACEMETHODIMP Reset() override
            {
                return m_inner != nullptr ? m_inner->Reset() : E_FAIL;
            }

            IFACEMETHODIMP Clone(IEnumIDList** ppenum) override
            {
                if (ppenum == nullptr)
                    return E_POINTER;
                *ppenum = nullptr;
                if (m_inner == nullptr)
                    return E_FAIL;

                IEnumIDList* innerClone = nullptr;
                const HRESULT hr = m_inner->Clone(&innerClone);
                if (FAILED(hr) || innerClone == nullptr)
                    return hr;

                auto* wrapped = new (std::nothrow) FilteringEnumIDList(innerClone, m_folder, m_snapshot);
                innerClone->Release();
                if (wrapped == nullptr)
                    return E_OUTOFMEMORY;

                *ppenum = wrapped;
                return S_OK;
            }

        private:
            ~FilteringEnumIDList() noexcept
            {
                if (m_inner != nullptr)
                    m_inner->Release();
                if (m_folder != nullptr)
                    m_folder->Release();
                g_activeEnumWrappers.fetch_sub(1, std::memory_order_acq_rel);
            }

            std::atomic<ULONG> m_refCount{ 1 };
            IEnumIDList* m_inner = nullptr;
            IShellFolder* m_folder = nullptr;
            std::shared_ptr<const FilterSnapshot> m_snapshot;
        };

        bool IsDesktopViewOwnerHwnd(HWND hwnd) noexcept
        {
            if (hwnd == nullptr)
                return false;

            const HWND defView = g_defViewHwndAtomic.load(std::memory_order_acquire);
            const HWND listView = g_listViewHwndAtomic.load(std::memory_order_acquire);
            const HWND browserHwnd = g_browserHwndAtomic.load(std::memory_order_acquire);

            if (hwnd == defView || hwnd == listView || (browserHwnd != nullptr && hwnd == browserHwnd))
                return true;

            if (defView != nullptr)
            {
                const HWND parent = GetParent(defView);
                if (parent != nullptr && hwnd == parent)
                    return true;
                const HWND root = GetAncestor(defView, GA_ROOT);
                if (root != nullptr && hwnd == root)
                    return true;
            }

            return false;
        }

        HRESULT STDMETHODCALLTYPE HookedDesktopEnumObjects(
            IShellFolder* This,
            HWND hwnd,
            SHCONTF grfFlags,
            IEnumIDList** ppenumIDList)
        {
            CallbackScopeGuard guard;
            FnShellFolderEnumObjects orig = g_origDesktopEnumObjects.load(std::memory_order_acquire);
            if (orig == nullptr)
                return E_FAIL;

            const HRESULT hr = orig(This, hwnd, grfFlags, ppenumIDList);
            if (SUCCEEDED(hr) && ppenumIDList != nullptr && *ppenumIDList != nullptr
                && IsDesktopViewOwnerHwnd(hwnd))
            {
                auto snap = GetFilterSnapshot();
                if (snap && snap->Enabled && !snap->HiddenKeys.empty())
                {
                    auto* wrapped = new (std::nothrow) FilteringEnumIDList(*ppenumIDList, This, std::move(snap));
                    if (wrapped != nullptr)
                    {
                        (*ppenumIDList)->Release();
                        *ppenumIDList = wrapped;
                    }
                }
            }

            return hr;
        }

        bool InstallDesktopEnumHook() noexcept
        {
            if (g_enumHookInstalled)
                return true;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder) || desktopFolder == nullptr)
                return false;

            void** vtbl = *reinterpret_cast<void***>(desktopFolder);
            if (vtbl == nullptr)
                return false;

            void** slot = &vtbl[kIShellFolderEnumObjectsVtblIndex];
            if (*slot == reinterpret_cast<void*>(&HookedDesktopEnumObjects))
            {
                g_desktopEnumSlot = slot;
                g_enumHookInstalled = (g_origDesktopEnumObjects.load(std::memory_order_acquire) != nullptr);
                return g_enumHookInstalled;
            }

            auto* initialOrig = reinterpret_cast<FnShellFolderEnumObjects>(*slot);
            if (initialOrig == nullptr)
                return false;

            // Publish the original pointer BEFORE swapping the vtable slot so any concurrent
            // background thread entering HookedDesktopEnumObjects immediately sees a valid target.
            g_origDesktopEnumObjects.store(initialOrig, std::memory_order_release);

            DWORD oldProt = 0;
            if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &oldProt))
                return false;

            void* prev = InterlockedExchangePointer(slot, reinterpret_cast<void*>(&HookedDesktopEnumObjects));
            DWORD dummy = 0;
            VirtualProtect(slot, sizeof(void*), oldProt, &dummy);

            if (prev != nullptr && prev != reinterpret_cast<void*>(&HookedDesktopEnumObjects))
                g_origDesktopEnumObjects.store(reinterpret_cast<FnShellFolderEnumObjects>(prev), std::memory_order_release);

            g_desktopEnumSlot = slot;
            g_enumHookInstalled = (g_origDesktopEnumObjects.load(std::memory_order_acquire) != nullptr);
            g_enumHookSlotForeign = false;
            return g_enumHookInstalled;
        }

        void UninstallDesktopEnumHook() noexcept
        {
            ClearFilterSnapshot();

            FnShellFolderEnumObjects orig = g_origDesktopEnumObjects.load(std::memory_order_acquire);
            if (!g_enumHookInstalled || g_desktopEnumSlot == nullptr || orig == nullptr)
            {
                g_enumHookInstalled = false;
                return;
            }

            DWORD oldProt = 0;
            if (VirtualProtect(g_desktopEnumSlot, sizeof(void*), PAGE_READWRITE, &oldProt))
            {
                void* prev = InterlockedCompareExchangePointer(
                    g_desktopEnumSlot,
                    reinterpret_cast<void*>(orig),
                    reinterpret_cast<void*>(&HookedDesktopEnumObjects));
                DWORD dummy = 0;
                VirtualProtect(g_desktopEnumSlot, sizeof(void*), oldProt, &dummy);

                if (prev != reinterpret_cast<void*>(&HookedDesktopEnumObjects))
                    g_enumHookSlotForeign = true;
            }
            else
            {
                g_enumHookSlotForeign = true;
            }

            g_enumHookInstalled = false;
            if (!g_enumHookSlotForeign)
            {
                g_desktopEnumSlot = nullptr;
                // Keep g_origDesktopEnumObjects valid until DLL unload so any concurrent
                // thread that entered HookedDesktopEnumObjects right before restoration still forwards cleanly.
            }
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

        void StopFilterTimers(HWND defViewHwnd) noexcept
        {
            if (defViewHwnd != nullptr && IsWindow(defViewHwnd))
            {
                if (g_positionTimerActive)
                    KillTimer(defViewHwnd, kPostRefreshPositionTimerId);
                if (g_expelTimerActive)
                    KillTimer(defViewHwnd, kExpelHiddenTimerId);
            }
            g_positionTimerActive = false;
            g_positionTimerTicks = 0;
            g_expelTimerActive = false;
        }

        bool IsAutoArrangeEnabled(IFolderView* folderView) noexcept
        {
            if (folderView == nullptr)
                return false;

            IFolderView2* fv2 = nullptr;
            if (FAILED(folderView->QueryInterface(IID_PPV_ARGS(&fv2))) || fv2 == nullptr)
                return false;

            DWORD flags = 0;
            const bool autoArrange = SUCCEEDED(fv2->GetCurrentFolderFlags(&flags))
                && ((flags & FWF_AUTOARRANGE) != 0);
            fv2->Release();
            return autoArrange;
        }

        void SnapshotPositionsForKeys(const KeySet& keysToCapture) noexcept
        {
            if (keysToCapture.empty())
                return;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                return;

            if (IsAutoArrangeEnabled(folderView))
                return;

            int itemCount = 0;
            if (FAILED(folderView->ItemCount(SVGIO_ALLVIEW, &itemCount)) || itemCount <= 0)
                return;

            const bool captureUserFiles = keysToCapture.find(std::wstring_view(kUserFilesKeyLower)) != keysToCapture.end();
            const std::wstring profileDir = captureUserFiles ? EnsureProfileDirLower() : std::wstring{};
            const bool captureControlPanel = keysToCapture.find(std::wstring_view(kControlPanelKeyLower)) != keysToCapture.end();

            wchar_t buffer[2048];
            for (int i = 0; i < itemCount; ++i)
            {
                PITEMID_CHILD pidl = nullptr;
                if (FAILED(folderView->Item(i, &pidl)) || pidl == nullptr)
                    continue;

                STRRET strret{};
                if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret))
                    && SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
                {
                    NormalizeKeyInto(buffer, g_normalizeScratch);
                    if (!g_normalizeScratch.empty())
                    {
                        bool matched = keysToCapture.find(std::wstring_view(g_normalizeScratch)) != keysToCapture.end();
                        if (!matched && captureUserFiles && !profileDir.empty() && g_normalizeScratch == profileDir)
                            matched = true;
                        if (!matched && captureControlPanel && g_normalizeScratch == kControlPanelAltKeyLower)
                            matched = true;

                        if (matched)
                        {
                            POINT pt{};
                            if (SUCCEEDED(folderView->GetItemPosition(pidl, &pt)))
                            {
                                try
                                {
                                    g_savedHiddenPositions[g_normalizeScratch] = pt;
                                    if (captureUserFiles && !profileDir.empty() && g_normalizeScratch == profileDir)
                                        g_savedHiddenPositions[kUserFilesKeyLower] = pt;
                                    if (captureControlPanel && g_normalizeScratch == kControlPanelAltKeyLower)
                                        g_savedHiddenPositions[kControlPanelKeyLower] = pt;
                                }
                                catch (...) {}
                            }
                        }
                    }
                }

                CoTaskMemFree(pidl);
            }
        }

        void RefreshDesktopView() noexcept
        {
            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder) || g_cachedShellView == nullptr)
                return;

            g_indexCacheDirty = true;
            g_cachedShellView->Refresh();
        }

        void ScheduleExpelHiddenIfNeeded() noexcept
        {
            if (!g_enumHookInstalled || !g_filterEnabled || g_hiddenIndexList.empty() || g_defViewHwnd == nullptr)
                return;
            if (g_expelTimerActive || !IsWindow(g_defViewHwnd))
                return;

            const ULONGLONG now = GetTickCount64();
            if (g_expelGeneration != g_lastGeneration
                || (g_lastExpelTick != 0 && (now - g_lastExpelTick) >= kExpelBudgetResetMs))
            {
                g_expelGeneration = g_lastGeneration;
                g_expelCountForGen = 0;
            }
            if (g_expelCountForGen >= kMaxExpelRefreshesPerGen)
                return;

            if (g_lastExpelTick != 0 && (now - g_lastExpelTick) < kExpelCooldownMs)
                return;

            if (SetTimer(g_defViewHwnd, kExpelHiddenTimerId, kExpelHiddenDelayMs, nullptr) != 0)
                g_expelTimerActive = true;
        }

        bool ReloadSharedFilter(bool& outFilterChanged, KeySet& outAddedKeys, KeySet& outRemovedKeys) noexcept
        {
            outFilterChanged = false;
            outAddedKeys.clear();
            outRemovedKeys.clear();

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
                g_indexCacheDirty = true;
                ClearFilterSnapshot();
                if (prevEnabled && !prevKeys.empty())
                {
                    outFilterChanged = true;
                    outRemovedKeys = std::move(prevKeys);
                }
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
                    return false;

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
                    try
                    {
                        if (nextEnabled)
                        {
                            for (const auto& k : nextKeys)
                            {
                                if (!prevEnabled || prevKeys.find(k) == prevKeys.end())
                                    outAddedKeys.insert(k);
                            }
                        }
                        if (prevEnabled)
                        {
                            for (const auto& k : prevKeys)
                            {
                                if (!nextEnabled || nextKeys.find(k) == nextKeys.end())
                                    outRemovedKeys.insert(k);
                            }
                        }
                    }
                    catch (...) {}

                    outFilterChanged = (prevEnabled != nextEnabled) || !outAddedKeys.empty() || !outRemovedKeys.empty();

                    g_filterEnabled = nextEnabled;
                    g_doubleClickNotify = (flags & kFlagDoubleClickNotify) != 0;
                    g_rightDragCreateFence = (flags & kFlagRightDragCreateFence) != 0;
                    g_callbackHwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(callbackHwndRaw));
                    g_lastGeneration = gen1;
                    g_hiddenKeys = std::move(nextKeys);
                    g_indexCacheDirty = true;

                    if (g_filterEnabled)
                        g_everFiltered = true;

                    PublishFilterSnapshot(g_filterEnabled, g_hiddenKeys);

                    if (repSeq != 0 && repSeq != g_lastRepositionSeq)
                    {
                        g_lastRepositionSeq = repSeq;
                        if (!nextRepKeys.empty())
                        {
                            g_pendingRepositionScreenPt = POINT{ repX, repY };
                            g_pendingRepositionKeys = std::move(nextRepKeys);
                        }
                    }

                    return true;
                }
            }

            return false;
        }

        void RebuildHiddenIndexCacheIfDirty(bool allowScheduleExpel = true) noexcept
        {
            if (!g_indexCacheDirty)
                return;

            g_indexCacheDirty = false;
            g_hiddenMask.clear();
            g_hiddenIndexList.clear();

            if (!g_filterEnabled || g_hiddenKeys.empty() || g_listViewHwnd == nullptr)
                return;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                return;

            int itemCount = 0;
            HRESULT hrCount = folderView->ItemCount(SVGIO_ALLVIEW, &itemCount);
            if (FAILED(hrCount))
            {
                ReleaseCachedDesktopCom();
                if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                    return;
                hrCount = folderView->ItemCount(SVGIO_ALLVIEW, &itemCount);
            }

            if (SUCCEEDED(hrCount) && itemCount > 0)
            {
                try
                {
                    g_hiddenMask.assign(static_cast<size_t>(itemCount), 0u);
                    g_hiddenIndexList.reserve(std::min<size_t>(static_cast<size_t>(itemCount), g_hiddenKeys.size()));
                }
                catch (...)
                {
                    g_hiddenMask.clear();
                    g_hiddenIndexList.clear();
                    return;
                }

                wchar_t buffer[2048];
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
                            NormalizeKeyInto(buffer, g_normalizeScratch);
                            if (ShouldHideKeyOnUiThread(g_normalizeScratch))
                            {
                                g_hiddenMask[static_cast<size_t>(i)] = 1u;
                                g_hiddenIndexList.push_back(i);
                            }
                        }
                    }

                    CoTaskMemFree(pidl);
                }
            }

            if (allowScheduleExpel && !g_hiddenIndexList.empty())
                ScheduleExpelHiddenIfNeeded();
        }

        inline bool IsHiddenIndex(int index) noexcept
        {
            if (!g_filterEnabled || index < 0)
                return false;
            RebuildHiddenIndexCacheIfDirty();
            const auto idx = static_cast<size_t>(index);
            return idx < g_hiddenMask.size() && g_hiddenMask[idx] != 0u;
        }

        // Attempts to position pending dropped-out items (at explicit cursor drop point) and
        // pending restored items (at saved pre-hide coordinates). Returns true once all pending
        // keys have been positioned (or no work remains).
        bool TryApplyPendingPositions() noexcept
        {
            if ((g_pendingRepositionKeys.empty() && g_pendingRestorePositions.empty()) || g_listViewHwnd == nullptr)
                return true;

            IFolderView* folderView = nullptr;
            IShellFolder* desktopFolder = nullptr;
            if (!EnsureDesktopFolderView(&folderView, &desktopFolder))
                return false;

            const bool autoArrange = IsAutoArrangeEnabled(folderView);
            if (autoArrange)
            {
                g_pendingRepositionKeys.clear();
                g_pendingRestorePositions.clear();
                return true;
            }

            int itemCount = 0;
            if (FAILED(folderView->ItemCount(SVGIO_ALLVIEW, &itemCount)) || itemCount <= 0)
                return false;

            POINT clientPt = g_pendingRepositionScreenPt;
            const bool hasDropKeys = !g_pendingRepositionKeys.empty() && ScreenToClient(g_listViewHwnd, &clientPt);

            KeySet wantedDrop;
            if (hasDropKeys)
            {
                try
                {
                    for (const auto& k : g_pendingRepositionKeys)
                    {
                        if (!k.empty())
                            wantedDrop.insert(k);
                    }
                }
                catch (...) {}
            }

            std::vector<PCITEMID_CHILD> matchedPidls;
            std::vector<POINT> matchedPts;
            std::vector<std::wstring> placedDropKeys;
            std::vector<std::wstring> placedRestoreKeys;
            wchar_t buffer[2048];
            int dropPlaced = 0;

            const auto& profileDir = EnsureProfileDirLower();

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
                        std::wstring_view matchedDropKey;
                        if (wantedDrop.find(std::wstring_view(g_normalizeScratch)) != wantedDrop.end())
                            matchedDropKey = g_normalizeScratch;
                        else if (!profileDir.empty() && g_normalizeScratch == profileDir
                            && wantedDrop.find(std::wstring_view(kUserFilesKeyLower)) != wantedDrop.end())
                            matchedDropKey = kUserFilesKeyLower;
                        else if (g_normalizeScratch == kControlPanelAltKeyLower
                            && wantedDrop.find(std::wstring_view(kControlPanelKeyLower)) != wantedDrop.end())
                            matchedDropKey = kControlPanelKeyLower;

                        if (!matchedDropKey.empty())
                        {
                            const int col = dropPlaced % kDropGridCols;
                            const int row = dropPlaced / kDropGridCols;
                            POINT pt{
                                clientPt.x + col * kDropGridStepX,
                                clientPt.y + row * kDropGridStepY
                            };
                            matchedPidls.push_back(pidl);
                            matchedPts.push_back(pt);
                            try { placedDropKeys.emplace_back(matchedDropKey); } catch (...) {}
                            ++dropPlaced;
                            keep = true;
                        }
                        else if (!g_pendingRestorePositions.empty())
                        {
                            auto it = g_pendingRestorePositions.find(g_normalizeScratch);
                            if (it == g_pendingRestorePositions.end() && !profileDir.empty() && g_normalizeScratch == profileDir)
                                it = g_pendingRestorePositions.find(std::wstring_view(kUserFilesKeyLower));
                            if (it == g_pendingRestorePositions.end() && g_normalizeScratch == kControlPanelAltKeyLower)
                                it = g_pendingRestorePositions.find(std::wstring_view(kControlPanelKeyLower));

                            if (it != g_pendingRestorePositions.end())
                            {
                                matchedPidls.push_back(pidl);
                                matchedPts.push_back(it->second);
                                try { placedRestoreKeys.push_back(it->first); } catch (...) {}
                                keep = true;
                            }
                        }
                    }
                }

                if (!keep)
                    CoTaskMemFree(pidl);
            }

            if (!matchedPidls.empty())
            {
                IFolderView2* fv2 = nullptr;
                bool suspendedSnapToGrid = false;
                if (matchedPidls.size() > 1 && SUCCEEDED(folderView->QueryInterface(IID_PPV_ARGS(&fv2))) && fv2 != nullptr)
                {
                    DWORD flags = 0;
                    if (SUCCEEDED(fv2->GetCurrentFolderFlags(&flags))
                        && (flags & FWF_SNAPTOGRID) != 0
                        && (flags & FWF_AUTOARRANGE) == 0)
                    {
                        if (SUCCEEDED(fv2->SetCurrentFolderFlags(FWF_SNAPTOGRID, 0)))
                            suspendedSnapToGrid = true;
                    }
                }

                folderView->SelectAndPositionItems(
                    static_cast<UINT>(matchedPidls.size()),
                    matchedPidls.data(),
                    matchedPts.data(),
                    SVSI_POSITIONITEM);

                if (suspendedSnapToGrid && fv2 != nullptr)
                    fv2->SetCurrentFolderFlags(FWF_SNAPTOGRID, FWF_SNAPTOGRID);
                if (fv2 != nullptr)
                    fv2->Release();
            }

            for (PCITEMID_CHILD p : matchedPidls)
                CoTaskMemFree(const_cast<PITEMID_CHILD>(p));

            if (!placedDropKeys.empty())
            {
                for (const auto& k : placedDropKeys)
                {
                    g_pendingRepositionKeys.erase(
                        std::remove(g_pendingRepositionKeys.begin(), g_pendingRepositionKeys.end(), k),
                        g_pendingRepositionKeys.end());
                    g_pendingRestorePositions.erase(k);
                    g_savedHiddenPositions.erase(k);
                }
            }

            for (const auto& k : placedRestoreKeys)
            {
                g_pendingRestorePositions.erase(k);
                g_savedHiddenPositions.erase(k);
            }

            return g_pendingRepositionKeys.empty() && g_pendingRestorePositions.empty();
        }

        void ApplyPendingPositionsOrArmTimer() noexcept
        {
            if (TryApplyPendingPositions())
            {
                if (g_positionTimerActive && g_defViewHwnd != nullptr && IsWindow(g_defViewHwnd))
                    KillTimer(g_defViewHwnd, kPostRefreshPositionTimerId);
                g_positionTimerActive = false;
                g_positionTimerTicks = 0;
                return;
            }

            if (g_defViewHwnd != nullptr && IsWindow(g_defViewHwnd))
            {
                g_positionTimerTicks = 0;
                if (!g_positionTimerActive
                    && SetTimer(g_defViewHwnd, kPostRefreshPositionTimerId, kPostRefreshPositionIntervalMs, nullptr) != 0)
                {
                    g_positionTimerActive = true;
                }
            }
        }

        void RepaintListView(HWND listView) noexcept;
        void ClearHiddenSelectionAndFocus() noexcept;

        void HandleFilterSync(bool initialAttach) noexcept
        {
            bool filterChanged = false;
            KeySet addedKeys;
            KeySet removedKeys;
            ReloadSharedFilter(filterChanged, addedKeys, removedKeys);

            if (!g_enumHookInstalled)
                InstallDesktopEnumHook();

            if (!addedKeys.empty())
                SnapshotPositionsForKeys(addedKeys);

            if (!removedKeys.empty())
            {
                KeySet dropSet;
                try
                {
                    for (const auto& dk : g_pendingRepositionKeys)
                        dropSet.insert(dk);
                }
                catch (...) {}

                for (const auto& rk : removedKeys)
                {
                    if (dropSet.find(rk) != dropSet.end())
                        continue;
                    auto it = g_savedHiddenPositions.find(rk);
                    if (it != g_savedHiddenPositions.end())
                    {
                        try { g_pendingRestorePositions[rk] = it->second; } catch (...) {}
                    }
                }
            }

            // Detect whether any hidden items are currently still present in IFolderView
            g_indexCacheDirty = true;
            RebuildHiddenIndexCacheIfDirty(false);
            const bool hasHiddenInView = !g_hiddenIndexList.empty();

            if (g_enumHookInstalled && (filterChanged || (initialAttach && hasHiddenInView) || hasHiddenInView))
            {
                if (g_expelTimerActive && g_defViewHwnd != nullptr && IsWindow(g_defViewHwnd))
                {
                    KillTimer(g_defViewHwnd, kExpelHiddenTimerId);
                    g_expelTimerActive = false;
                }
                RefreshDesktopView();
                if (!g_pendingRepositionKeys.empty() || !g_pendingRestorePositions.empty())
                {
                    // RefreshDesktopView enumerates asynchronously on CItemCollection's background
                    // thread; arm the short poll timer so dropped/restored icons are positioned once present.
                    if (g_defViewHwnd != nullptr && IsWindow(g_defViewHwnd))
                    {
                        g_positionTimerTicks = 0;
                        if (!g_positionTimerActive
                            && SetTimer(g_defViewHwnd, kPostRefreshPositionTimerId, kPostRefreshPositionIntervalMs, nullptr) != 0)
                        {
                            g_positionTimerActive = true;
                        }
                    }
                }
            }
            else
            {
                ApplyPendingPositionsOrArmTimer();
            }

            ClearHiddenSelectionAndFocus();
            RepaintListView(g_listViewHwnd);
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

            RebuildHiddenIndexCacheIfDirty();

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
                if (!DefSubclassProc(g_listViewHwnd, LVM_GETITEMRECT, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&itemRect)))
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
                if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret)))
                {
                    if (SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
                    {
                        auto path = FormatOriginalParsingPath(buffer);
                        if (!path.empty())
                        {
                            try { result.push_back(std::move(path)); } catch (...) {}
                        }
                    }
                }

                CoTaskMemFree(pidl);
            }

            return result;
        }

        void RepaintListView(HWND listView) noexcept
        {
            if (listView != nullptr && IsWindow(listView))
                RedrawWindow(listView, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_UPDATENOW);
        }

        void ClearHiddenSelectionAndFocus() noexcept
        {
            if (g_listViewHwnd == nullptr || g_hiddenIndexList.empty())
                return;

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

                m_interceptFenceDrag = false;
                m_blockSameFolderDrop = false;
                m_forwardedToInner = false;

                // Virtual fence drag: intercept directly in Explorer so dropping back onto the native
                // desktop never invokes Shell's file move/copy (which causes "same destination folder").
                if (HasClipboardFormat(pDataObj, g_cfSourceFence))
                {
                    m_interceptFenceDrag = true;
                    *pdwEffect = (*pdwEffect & DROPEFFECT_MOVE) ? DROPEFFECT_MOVE : DROPEFFECT_NONE;
                    return S_OK;
                }

                // FolderPortal / SmartQuery drag whose files already live directly on the Desktop:
                // block non-copy moves onto the Desktop to prevent Explorer's same-folder error dialog.
                if (HasClipboardFormat(pDataObj, g_cfItemPaths) && AreAllHdropFilesInDesktopFolders(pDataObj))
                {
                    m_blockSameFolderDrop = true;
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

                if (m_blockSameFolderDrop && (grfKeyState & MK_CONTROL) == 0)
                {
                    if (m_forwardedToInner && m_inner != nullptr)
                    {
                        m_inner->DragLeave();
                        m_forwardedToInner = false;
                    }
                    *pdwEffect = DROPEFFECT_NONE;
                    return S_OK;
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
                    return m_inner->Drop(pDataObj, grfKeyState, pt, pdwEffect);

                *pdwEffect = DROPEFFECT_NONE;
                return S_OK;
            }

        private:
            ~DesktopDropTargetProxy() noexcept
            {
                DetachInner();
            }

            std::atomic<ULONG> m_refCount{ 1 };
            IDropTarget* m_inner = nullptr;
            bool m_interceptFenceDrag = false;
            bool m_blockSameFolderDrop = false;
            bool m_forwardedToInner = false;
        };

        IDropTarget* FindOriginalDesktopDropTarget(HWND defViewHwnd, HWND listViewHwnd) noexcept
        {
            auto tryGet = [](HWND hwnd) noexcept -> IDropTarget*
            {
                if (hwnd == nullptr || !IsWindow(hwnd))
                    return nullptr;
                return reinterpret_cast<IDropTarget*>(GetPropW(hwnd, L"OleDropTargetInterface"));
            };

            if (IDropTarget* dt = tryGet(listViewHwnd))
                return dt;
            if (IDropTarget* dt = tryGet(defViewHwnd))
                return dt;

            HWND parent = GetParent(defViewHwnd);
            if (IDropTarget* dt = tryGet(parent))
                return dt;

            HWND root = GetAncestor(defViewHwnd, GA_ROOT);
            if (root != parent)
            {
                if (IDropTarget* dt = tryGet(root))
                    return dt;
            }

            HWND progman = FindWindowW(L"Progman", nullptr);
            if (progman != parent && progman != root)
            {
                if (IDropTarget* dt = tryGet(progman))
                    return dt;
            }

            return nullptr;
        }

        void InstallDesktopDropTargetProxy(HWND defViewHwnd, HWND listViewHwnd) noexcept
        {
            if (g_dropTargetInstalled)
                return;

            HWND targetHwnd = nullptr;
            if (defViewHwnd != nullptr && IsWindow(defViewHwnd) && GetPropW(defViewHwnd, L"OleDropTargetInterface") == nullptr)
                targetHwnd = defViewHwnd;
            else if (listViewHwnd != nullptr && IsWindow(listViewHwnd) && GetPropW(listViewHwnd, L"OleDropTargetInterface") == nullptr)
                targetHwnd = listViewHwnd;

            if (targetHwnd == nullptr)
                return;

            IDropTarget* origTarget = FindOriginalDesktopDropTarget(defViewHwnd, listViewHwnd);
            if (origTarget == nullptr)
                return;

            auto* proxy = new (std::nothrow) DesktopDropTargetProxy(origTarget);
            if (proxy == nullptr)
                return;

            if (SUCCEEDED(RegisterDragDrop(targetHwnd, proxy)))
            {
                g_dropTargetHwnd = targetHwnd;
                g_dropTargetProxy = proxy;
                g_dropTargetInstalled = true;
            }
            else
            {
                proxy->DetachInner();
                proxy->Release();
            }
        }

        void UninstallDesktopDropTargetProxy() noexcept
        {
            if (g_dropTargetInstalled && g_dropTargetHwnd != nullptr && IsWindow(g_dropTargetHwnd))
                RevokeDragDrop(g_dropTargetHwnd);

            g_dropTargetInstalled = false;
            g_dropTargetHwnd = nullptr;

            if (g_dropTargetProxy != nullptr)
            {
                g_dropTargetProxy->DetachInner();
                g_dropTargetProxy->Release();
                g_dropTargetProxy = nullptr;
            }
        }

        DWORD WINAPI DeferredUnloadProc(LPVOID param) noexcept
        {
            auto* mod = static_cast<HMODULE>(param);
            if (g_enumHookSlotForeign)
                return 0;

            // Wait until no Explorer thread is executing inside our subclass/vtable hooks
            // and all live FilteringEnumIDList wrappers have been released.
            bool safeToUnload = false;
            for (int i = 0; i < 200; ++i)
            {
                if (g_activeCallbacks.load(std::memory_order_acquire) <= 0
                    && g_activeEnumWrappers.load(std::memory_order_acquire) <= 0)
                {
                    safeToUnload = true;
                    break;
                }
                Sleep(25);
            }

            if (!safeToUnload)
                return 0;

            // Brief margin for the final stack frame to execute its return instruction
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
            CallbackScopeGuard guard;

            if (uMsg == g_wmSync)
            {
                HandleFilterSync(false);
                return 0;
            }

            if (uMsg == WM_TIMER)
            {
                if (wParam == kPostRefreshPositionTimerId)
                {
                    ++g_positionTimerTicks;
                    if (TryApplyPendingPositions() || g_positionTimerTicks >= kPostRefreshPositionMaxTicks)
                    {
                        KillTimer(hWnd, kPostRefreshPositionTimerId);
                        g_positionTimerActive = false;
                        g_positionTimerTicks = 0;
                        g_pendingRepositionKeys.clear();
                        g_pendingRestorePositions.clear();
                    }
                    return 0;
                }

                if (wParam == kExpelHiddenTimerId)
                {
                    KillTimer(hWnd, kExpelHiddenTimerId);
                    g_expelTimerActive = false;
                    if (g_enumHookInstalled && g_filterEnabled)
                    {
                        g_indexCacheDirty = true;
                        RebuildHiddenIndexCacheIfDirty(false);
                        if (!g_hiddenIndexList.empty())
                        {
                            const ULONGLONG now = GetTickCount64();
                            if (g_expelGeneration != g_lastGeneration
                                || (g_lastExpelTick != 0 && (now - g_lastExpelTick) >= kExpelBudgetResetMs))
                            {
                                g_expelGeneration = g_lastGeneration;
                                g_expelCountForGen = 0;
                            }
                            if (g_expelCountForGen < kMaxExpelRefreshesPerGen)
                            {
                                SnapshotPositionsForKeys(g_hiddenKeys);
                                ++g_expelCountForGen;
                                g_lastExpelTick = now;
                                RefreshDesktopView();
                            }
                        }
                    }
                    return 0;
                }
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

            if (uMsg == WM_NOTIFY && g_filterEnabled && lParam != 0)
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
                g_indexCacheDirty = true;
                break;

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
                if (g_filterEnabled && lParam != 0)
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
                const int hit = RawHitTest(hWnd, lParam);
                const bool onHidden = g_filterEnabled && IsHiddenIndex(hit);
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

                if (g_filterEnabled && IsHiddenIndex(RawHitTest(hWnd, lParam)))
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
                const int hit = RawHitTest(hWnd, lParam);
                const bool onHidden = g_filterEnabled && IsHiddenIndex(hit);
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

                    // Plain right-click without drag -> forward native Explorer Mica desktop context menu
                    ClearAllSelection();
                    if (g_defViewHwnd != nullptr)
                        SendMessageW(g_defViewHwnd, WM_CONTEXTMENU, reinterpret_cast<WPARAM>(hWnd), MAKELPARAM(pt.x, pt.y));
                    return 0;
                }

                if (g_filterEnabled && IsHiddenIndex(RawHitTest(hWnd, lParam)))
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

    void InitializeGlobals(HMODULE selfModule) noexcept
    {
        g_selfModule = selfModule;
        g_wmAttach = RegisterWindowMessageW(kMsgAttachName);
        g_wmSync = RegisterWindowMessageW(kMsgSyncName);
        g_wmDetach = RegisterWindowMessageW(kMsgDetachName);
        g_wmClearSel = RegisterWindowMessageW(kMsgClearSelName);
        g_wmDesktopDoubleClick = RegisterWindowMessageW(kMsgDesktopDoubleClickName);
        g_wmRightDragUpdate = RegisterWindowMessageW(kMsgRightDragUpdateName);
        g_wmRightDragComplete = RegisterWindowMessageW(kMsgRightDragCompleteName);
        g_wmRightDragCancel = RegisterWindowMessageW(kMsgRightDragCancelName);
        g_cfSourceFence = RegisterClipboardFormatW(kClipFormatSourceFence);
        g_cfItemPaths = RegisterClipboardFormatW(kClipFormatItemPaths);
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
                HandleFilterSync(false);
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
        g_defViewHwndAtomic.store(defViewHwnd, std::memory_order_release);
        g_listViewHwndAtomic.store(listViewHwnd, std::memory_order_release);
        g_browserHwndAtomic.store(nullptr, std::memory_order_release);

        g_defViewSubclassed = SetWindowSubclass(defViewHwnd, DefViewSubclassProc, kSubclassId, 0) != FALSE;
        g_listViewSubclassed = SetWindowSubclass(listViewHwnd, ListViewSubclassProc, kSubclassId, 0) != FALSE;
        if (!g_defViewSubclassed || !g_listViewSubclassed)
        {
            DetachFromDesktop(false);
            return false;
        }

        g_attached.store(true, std::memory_order_release);

        InstallDesktopDropTargetProxy(defViewHwnd, listViewHwnd);
        InstallDesktopEnumHook();
        HandleFilterSync(true);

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

        HWND listView = g_listViewHwnd;
        HWND defView = g_defViewHwnd;
        const bool needsRestoreRefresh = g_everFiltered || g_filterEnabled || !g_hiddenKeys.empty();

        StopFilterTimers(defView);
        CancelRightDrag(false);
        UninstallDesktopDropTargetProxy();
        UninstallDesktopEnumHook();

        g_filterEnabled = false;
        g_everFiltered = false;
        g_doubleClickNotify = false;
        g_rightDragCreateFence = false;
        g_callbackHwnd = nullptr;
        g_hiddenKeys.clear();
        g_hiddenMask.clear();
        g_hiddenIndexList.clear();
        g_pendingRepositionKeys.clear();
        g_pendingRestorePositions.clear();
        g_savedHiddenPositions.clear();
        g_indexCacheDirty = true;

        if (g_listViewSubclassed && listView != nullptr && IsWindow(listView))
            RemoveWindowSubclass(listView, ListViewSubclassProc, kSubclassId);
        if (g_defViewSubclassed && defView != nullptr && IsWindow(defView))
            RemoveWindowSubclass(defView, DefViewSubclassProc, kSubclassId);

        g_listViewSubclassed = false;
        g_defViewSubclassed = false;
        g_defViewHwnd = nullptr;
        g_listViewHwnd = nullptr;
        g_defViewHwndAtomic.store(nullptr, std::memory_order_release);
        g_listViewHwndAtomic.store(nullptr, std::memory_order_release);
        g_browserHwndAtomic.store(nullptr, std::memory_order_release);
        g_attached.store(false, std::memory_order_release);

        if (needsRestoreRefresh && g_cachedShellView != nullptr)
            g_cachedShellView->Refresh();

        ReleaseCachedDesktopCom();
        StopWatchThread();
        CloseMappings();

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
