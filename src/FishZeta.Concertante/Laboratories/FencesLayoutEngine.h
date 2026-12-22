#pragma once

#include <Windows.h>
#include <ShlObj.h>

#include <functional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace FishZeta::Concertante::Laboratories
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
    };

    struct DesktopItemSnapshot
    {
        int Index = -1;
        std::wstring NormalizedKey;
        POINT Position{};
        RECT Bounds{};
        bool IsHidden = false;
        bool IsSelected = false;
        PITEMID_CHILD Pidl = nullptr; // Owned by snapshot vector; freed by helper
    };

    using NormalizeKeyFn = void (*)(const wchar_t* raw, std::wstring& out) noexcept;
    using ShouldHideKeyFn = bool (*)(std::wstring_view normalizedKey) noexcept;

    /// <summary>
    /// Experimental Fences-style desktop layout & slot-yielding engine hosted inside explorer.exe.
    /// Operates purely through public Win32/Shell COM interfaces (zero vtable patching, zero IShellView::Refresh):
    /// 1. Standard mode helper: YieldCollidingHiddenForDrop() moves only hidden icons colliding with an active
    ///    drag-and-drop target into a safe free grid slot right before Explorer's IDropTarget::Drop runs, and
    ///    restores them on unfence/detach when their original cell is free.
    /// 2. Optional Fences Lab mode (kFlagLabFencesLayout): proactively parks all hidden icons into a far
    ///    bottom-right reserve (preserving saved original coordinates) and, when Windows AutoArrange is active,
    ///    takes over AutoArrange to compact ONLY visible unfenced icons with zero blank gaps.
    /// </summary>
    class FencesLayoutEngine final
    {
    public:
        FencesLayoutEngine() noexcept = default;
        ~FencesLayoutEngine() noexcept = default;

        FencesLayoutEngine(const FencesLayoutEngine&) = delete;
        FencesLayoutEngine& operator=(const FencesLayoutEngine&) = delete;

        bool IsFencesLabActive() const noexcept { return m_fencesLabActive; }
        bool IsManagedAutoArrange() const noexcept { return m_managedAutoArrange; }
        bool IsApplyingLayout() const noexcept { return m_applyingLayout; }

        /// <summary>
        /// Yields any hidden icons colliding with the user's drop footprint right before Explorer processes Drop().
        /// Works in both Standard mode and Fences Lab mode (no-op when Windows native AutoArrange is active).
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
        /// Restores any previously yielded/parked icons whose keys were just removed from the hidden set
        /// (skipping keys in explicitDropKeys which are placed at the cursor drop point instead).
        /// Only restores to the saved original coordinate if that slot is currently unoccupied by a visible icon.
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
        /// Synchronizes the optional Fences Lab layout engine state on every filter sync.
        /// Transitions cleanly between inactive and active states without calling IShellView::Refresh().
        /// </summary>
        void OnSyncFencesLab(
            bool enableFencesLab,
            bool filterEnabled,
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            const KeySet& hiddenKeys,
            const KeySet& removedKeys,
            const std::vector<std::wstring>& explicitDropKeys,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey) noexcept;

        /// <summary>
        /// Re-applies Fences Lab parking & visible-only AutoArrange compaction after Explorer mutates the
        /// desktop item list (e.g., new file created, deleted, or sorted).
        /// </summary>
        void OnDesktopMutated(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey) noexcept;

        /// <summary>
        /// Restores all parked/yielded icons to their saved original coordinates (when slots are free)
        /// and restores the native FWF_AUTOARRANGE folder flag if Fences Lab took it over.
        /// </summary>
        void RestoreAllAndReset(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey) noexcept;

    private:
        static bool QueryAutoArrangeFlag(IFolderView* folderView) noexcept;
        static bool SetAutoArrangeFlag(IFolderView* folderView, bool enabled) noexcept;
        static DesktopGridMetrics MeasureDesktopGrid(
            HWND listViewHwnd,
            POINT referenceScreenPt,
            const std::vector<DesktopItemSnapshot>& items) noexcept;
        static std::vector<DesktopItemSnapshot> CaptureItems(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey) noexcept;
        static void FreeSnapshots(std::vector<DesktopItemSnapshot>& items) noexcept;
        static bool IsNearPoint(POINT a, POINT b, int stepX, int stepY) noexcept;
        static bool FindFreeParkingSlot(
            const DesktopGridMetrics& grid,
            const std::vector<POINT>& occupiedPoints,
            POINT& outSlot) noexcept;

        void ParkHiddenItemsAndCompactIfNeeded(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey,
            ShouldHideKeyFn shouldHideKey) noexcept;

        void DeactivateFencesLab(
            HWND listViewHwnd,
            IFolderView* folderView,
            IShellFolder* desktopFolder,
            NormalizeKeyFn normalizeKey) noexcept;

        bool m_fencesLabActive = false;
        bool m_managedAutoArrange = false;
        bool m_applyingLayout = false;
        PosMap m_savedOriginalPositions;
    };
}
