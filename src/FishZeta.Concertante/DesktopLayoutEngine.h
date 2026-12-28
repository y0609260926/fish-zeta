#pragma once

#include <Windows.h>
#include <ShlObj.h>

#include <cstdint>
#include <functional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace FishZeta::Concertante
{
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

    struct DesktopGridMetrics
    {
        int StepX = 88;
        int StepY = 96;
        LONG OriginX = 0;
        LONG OriginY = 0;
        RECT WorkClient{};
        int Cols = 1;
        int Rows = 1;
        bool IsPrimary = false;
    };

    struct DesktopItemSnapshot
    {
        int Index = -1;
        std::wstring NormalizedKey;
        std::wstring OriginalParsingPath;
        POINT Position{};
        RECT Bounds{};
        bool IsHidden = false;
        bool IsSelected = false;
        PITEMID_CHILD Pidl = nullptr; // Owned by snapshot vector; freed by helper
    };

    struct CapturedSnapshotItem
    {
        std::wstring ParsingPath;
        POINT Position{};
    };

    using NormalizeKeyFn = void (*)(const wchar_t* raw, std::wstring& out) noexcept;
    using ShouldHideKeyFn = bool (*)(std::wstring_view normalizedKey) noexcept;
    using FormatOriginalPathFn = std::wstring(*)(const wchar_t* raw) noexcept;

    /// <summary>
    /// Core in-process desktop layout and slot-reclamation engine hosted inside explorer.exe
    /// (graduated from FishZeta::Concertante::Laboratories::FencesLayoutEngine).
    /// Operates strictly through public Win32/Shell COM interfaces (zero vtable patching, zero IShellView::Refresh):
    /// 1. Proactively parks all hidden fenced icons into a multi-monitor-aware bottom-right reserve while
    ///    preserving their pre-parked original coordinates.
    /// 2. Takes over native FWF_AUTOARRANGE when enabled so visible unfenced icons compact cleanly from
    ///    top-left with zero blank gaps, and restores FWF_AUTOARRANGE on disable/detach.
    /// 3. Yields any colliding hidden icons right before Explorer Drop() or fence drag-out positioning.
    /// 4. Provides atomic desktop layout snapshot capture & restore directly inside explorer.exe.
    /// </summary>
    class DesktopLayoutEngine final
    {
    public:
        DesktopLayoutEngine() noexcept = default;
        ~DesktopLayoutEngine() noexcept = default;

        DesktopLayoutEngine(const DesktopLayoutEngine&) = delete;
        DesktopLayoutEngine& operator=(const DesktopLayoutEngine&) = delete;

        bool IsActive() const noexcept { return m_active; }
        bool IsManagedAutoArrange() const noexcept { return m_managedAutoArrange; }
        bool IsApplyingLayout() const noexcept { return m_applyingLayout; }
        uint32_t GetTrackedParkedCount() const noexcept { return static_cast<uint32_t>(m_savedOriginalPositions.size()); }

        static bool QueryAutoArrangeFlag(IFolderView* folderView) noexcept;
        static bool QuerySnapToGridFlag(IFolderView* folderView) noexcept;
        static DesktopGridMetrics MeasureDesktopGrid(
            HWND listViewHwnd,
            POINT referenceScreenPt,
            const std::vector<DesktopItemSnapshot>& items) noexcept;

        /// <summary>
        /// Yields any hidden icons colliding with the user's drop footprint right before Explorer processes Drop()
        /// or before placing items dragged out of a Fence.
        /// </summary>
        bool YieldCollidingHiddenForDrop(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            POINT dropScreenPt,
            bool hasDragStart,
            POINT dragStartClientPt,
            bool isInternalDesktopDrag,
            UINT externalDropCount,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey) noexcept;

        /// <summary>
        /// Restores previously parked/yielded icons whose keys were removed from the hidden set
        /// (skipping keys in explicitDropKeys which are placed at the cursor drop point instead).
        /// </summary>
        void RestoreRemovedKeysIfFree(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            const KeySet& removedKeys,
            const std::vector<std::wstring>& explicitDropKeys,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey) noexcept;

        /// <summary>
        /// Synchronizes the core desktop layout engine state on every filter sync.
        /// Transitions cleanly between inactive and active states without calling IShellView::Refresh().
        /// </summary>
        void OnSyncLayout(
            bool filterEnabled,
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            const KeySet& hiddenKeys,
            const KeySet& removedKeys,
            const std::vector<std::wstring>& explicitDropKeys,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey,
            HRESULT* outLastHr = nullptr) noexcept;

        /// <summary>
        /// Re-applies hidden icon parking and visible-only AutoArrange compaction after Explorer mutates
        /// the desktop item list (new file created, deleted, sorted, or refreshed).
        /// </summary>
        void OnDesktopMutated(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey,
            HRESULT* outLastHr = nullptr) noexcept;

        /// <summary>
        /// Captures an authentic desktop icon coordinate snapshot (substituting saved pre-parked coordinates
        /// for any hidden fenced icons currently parked in the reserve).
        /// </summary>
        HRESULT CaptureLayoutSnapshot(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey,
            FormatOriginalPathFn formatOriginalPath,
            std::vector<CapturedSnapshotItem>& outItems,
            bool& outAutoArrange,
            bool& outSnapToGrid) noexcept;

        /// <summary>
        /// Atomically applies a saved desktop layout snapshot inside explorer.exe:
        /// updates saved original positions for currently hidden icons and repositions visible icons
        /// without fighting the parking engine.
        /// </summary>
        HRESULT ApplyLayoutSnapshot(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            const PosMap& targetPositionsByNormalizedKey,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey,
            uint32_t& outAppliedCount) noexcept;

        /// <summary>
        /// Restores all parked/yielded icons to their saved original coordinates (when slots are free)
        /// and restores the native FWF_AUTOARRANGE folder flag if taken over.
        /// </summary>
        void RestoreAllAndReset(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey) noexcept;

    private:
        static bool SetFolderFlag(IFolderView* folderView, DWORD flag, bool enabled) noexcept;
        static std::vector<DesktopGridMetrics> MeasureAllMonitorGrids(
            HWND listViewHwnd,
            POINT preferredScreenPt,
            const std::vector<DesktopItemSnapshot>& items) noexcept;
        static std::vector<DesktopItemSnapshot> CaptureItems(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey,
            FormatOriginalPathFn formatOriginalPath = nullptr) noexcept;
        static void FreeSnapshots(std::vector<DesktopItemSnapshot>& items) noexcept;
        static bool IsNearPoint(POINT a, POINT b, int stepX, int stepY) noexcept;
        static bool FindFreeParkingSlotInGrids(
            const std::vector<DesktopGridMetrics>& grids,
            const std::vector<POINT>& occupiedPoints,
            POINT& outSlot) noexcept;

        void ParkHiddenItemsAndCompactIfNeeded(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey,
            HRESULT* outLastHr = nullptr) noexcept;

        bool m_active = false;
        bool m_managedAutoArrange = false;
        bool m_applyingLayout = false;
        PosMap m_savedOriginalPositions;
    };
}
