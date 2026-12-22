#include "FencesLayoutEngine.h"

#include <CommCtrl.h>
#include <Shlwapi.h>

#include <algorithm>
#include <cmath>
#include <cstdlib>

namespace FishZeta::Concertante::Laboratories
{
    namespace
    {
        constexpr int kDefaultStepX = 88;
        constexpr int kDefaultStepY = 96;
        constexpr int kMinStepPx = 48;

        struct ScopedBoolFlag
        {
            bool& Flag;
            explicit ScopedBoolFlag(bool& f) noexcept : Flag(f) { Flag = true; }
            ~ScopedBoolFlag() noexcept { Flag = false; }
        };

        POINT ComputeGridCellPoint(const DesktopGridMetrics& grid, int col, int row) noexcept
        {
            return POINT{
                grid.OriginX + static_cast<LONG>(col) * grid.StepX,
                grid.OriginY + static_cast<LONG>(row) * grid.StepY
            };
        }
    }

    bool FencesLayoutEngine::QueryAutoArrangeFlag(IFolderView* folderView) noexcept
    {
        if (folderView == nullptr)
            return false;

        IFolderView2* fv2 = nullptr;
        if (FAILED(folderView->QueryInterface(IID_PPV_ARGS(&fv2))) || fv2 == nullptr)
            return false;

        DWORD flags = 0;
        const bool enabled = SUCCEEDED(fv2->GetCurrentFolderFlags(&flags))
            && ((flags & FWF_AUTOARRANGE) != 0);
        fv2->Release();
        return enabled;
    }

    bool FencesLayoutEngine::SetAutoArrangeFlag(IFolderView* folderView, bool enabled) noexcept
    {
        if (folderView == nullptr)
            return false;

        IFolderView2* fv2 = nullptr;
        if (FAILED(folderView->QueryInterface(IID_PPV_ARGS(&fv2))) || fv2 == nullptr)
            return false;

        const HRESULT hr = fv2->SetCurrentFolderFlags(FWF_AUTOARRANGE, enabled ? FWF_AUTOARRANGE : 0u);
        fv2->Release();
        return SUCCEEDED(hr);
    }

    bool FencesLayoutEngine::IsNearPoint(POINT a, POINT b, int stepX, int stepY) noexcept
    {
        const LONG tolX = std::max<LONG>(24, (static_cast<LONG>(stepX) * 6) / 10);
        const LONG tolY = std::max<LONG>(24, (static_cast<LONG>(stepY) * 6) / 10);
        return std::abs(a.x - b.x) < tolX && std::abs(a.y - b.y) < tolY;
    }

    DesktopGridMetrics FencesLayoutEngine::MeasureDesktopGrid(
        HWND listViewHwnd,
        POINT referenceScreenPt,
        const std::vector<DesktopItemSnapshot>& items) noexcept
    {
        DesktopGridMetrics grid{};

        const DWORD spacing = static_cast<DWORD>(SendMessageW(listViewHwnd, LVM_GETITEMSPACING, FALSE, 0));
        const int rawX = static_cast<int>(LOWORD(spacing));
        const int rawY = static_cast<int>(HIWORD(spacing));
        grid.StepX = std::max(kMinStepPx, rawX > 0 ? rawX : kDefaultStepX);
        grid.StepY = std::max(kMinStepPx, rawY > 0 ? rawY : kDefaultStepY);

        RECT clientRect{};
        GetClientRect(listViewHwnd, &clientRect);
        grid.WorkClient = clientRect;

        HMONITOR hMon = MonitorFromPoint(referenceScreenPt, MONITOR_DEFAULTTOPRIMARY);
        if (hMon != nullptr)
        {
            MONITORINFO mi{};
            mi.cbSize = sizeof(mi);
            if (GetMonitorInfoW(hMon, &mi))
            {
                POINT tl{ mi.rcWork.left, mi.rcWork.top };
                POINT br{ mi.rcWork.right, mi.rcWork.bottom };
                if (ScreenToClient(listViewHwnd, &tl) && ScreenToClient(listViewHwnd, &br))
                {
                    if (br.x > tl.x + grid.StepX && br.y > tl.y + grid.StepY)
                    {
                        grid.WorkClient = RECT{ tl.x, tl.y, br.x, br.y };
                    }
                }
            }
        }

        // Infer native Explorer desktop grid origin offset from existing on-workarea items
        // so parked & compacted slots align cleanly to Explorer's own SnapToGrid lattice.
        grid.OriginX = grid.WorkClient.left;
        grid.OriginY = grid.WorkClient.top;
        bool foundOrigin = false;
        LONG minX = LONG_MAX;
        LONG minY = LONG_MAX;
        for (const auto& item : items)
        {
            if (item.Position.x >= grid.WorkClient.left
                && item.Position.x < grid.WorkClient.right - grid.StepX / 2
                && item.Position.y >= grid.WorkClient.top
                && item.Position.y < grid.WorkClient.bottom - grid.StepY / 2)
            {
                const LONG relX = item.Position.x - grid.WorkClient.left;
                const LONG relY = item.Position.y - grid.WorkClient.top;
                const LONG modX = relX % grid.StepX;
                const LONG modY = relY % grid.StepY;
                if (!foundOrigin || (item.Position.x < minX && item.Position.y <= minY))
                {
                    grid.OriginX = grid.WorkClient.left + modX;
                    grid.OriginY = grid.WorkClient.top + modY;
                    minX = item.Position.x;
                    minY = item.Position.y;
                    foundOrigin = true;
                }
            }
        }

        const LONG availW = std::max<LONG>(grid.StepX, grid.WorkClient.right - grid.OriginX);
        const LONG availH = std::max<LONG>(grid.StepY, grid.WorkClient.bottom - grid.OriginY);
        grid.Cols = std::max(1, static_cast<int>(availW / grid.StepX));
        grid.Rows = std::max(1, static_cast<int>(availH / grid.StepY));
        return grid;
    }

    std::vector<DesktopItemSnapshot> FencesLayoutEngine::CaptureItems(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey) noexcept
    {
        std::vector<DesktopItemSnapshot> items;
        if (listViewHwnd == nullptr || folderView == nullptr || desktopFolder == nullptr || normalizeKey == nullptr)
            return items;

        int fvCount = 0;
        if (FAILED(folderView->ItemCount(SVGIO_ALLVIEW, &fvCount)) || fvCount <= 0)
            return items;

        const int lvCount = static_cast<int>(SendMessageW(listViewHwnd, LVM_GETITEMCOUNT, 0, 0));
        if (lvCount != fvCount)
            return items;

        try
        {
            items.reserve(static_cast<size_t>(fvCount));
        }
        catch (...)
        {
            return items;
        }

        wchar_t buffer[2048];
        for (int i = 0; i < fvCount; ++i)
        {
            PITEMID_CHILD pidl = nullptr;
            if (FAILED(folderView->Item(i, &pidl)) || pidl == nullptr)
                continue;

            std::wstring key;
            STRRET strret{};
            if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret))
                && SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
            {
                normalizeKey(buffer, key);
            }

            POINT pos{};
            if (FAILED(folderView->GetItemPosition(pidl, &pos)))
            {
                SendMessageW(listViewHwnd, LVM_GETITEMPOSITION, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&pos));
            }

            RECT bounds{};
            bounds.left = LVIR_BOUNDS;
            if (!SendMessageW(listViewHwnd, LVM_GETITEMRECT, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&bounds)))
            {
                bounds = RECT{ pos.x, pos.y, pos.x + kDefaultStepX, pos.y + kDefaultStepY };
            }

            const UINT state = static_cast<UINT>(SendMessageW(
                listViewHwnd,
                LVM_GETITEMSTATE,
                static_cast<WPARAM>(i),
                static_cast<LPARAM>(LVIS_SELECTED)));

            DesktopItemSnapshot snap{};
            snap.Index = i;
            snap.NormalizedKey = std::move(key);
            snap.Position = pos;
            snap.Bounds = bounds;
            snap.IsHidden = (shouldHideKey != nullptr) && shouldHideKey(snap.NormalizedKey);
            snap.IsSelected = (state & LVIS_SELECTED) != 0;
            snap.Pidl = pidl;

            try
            {
                items.push_back(std::move(snap));
            }
            catch (...)
            {
                CoTaskMemFree(pidl);
            }
        }

        return items;
    }

    void FencesLayoutEngine::FreeSnapshots(std::vector<DesktopItemSnapshot>& items) noexcept
    {
        for (auto& item : items)
        {
            if (item.Pidl != nullptr)
            {
                CoTaskMemFree(item.Pidl);
                item.Pidl = nullptr;
            }
        }
        items.clear();
    }

    bool FencesLayoutEngine::FindFreeParkingSlot(
        const DesktopGridMetrics& grid,
        const std::vector<POINT>& occupiedPoints,
        POINT& outSlot) noexcept
    {
        // Scan right-to-left, bottom-to-top so parked hidden icons stay as far away from the
        // user's top-left / primary desktop workspace as possible while staying strictly on-screen.
        for (int col = grid.Cols - 1; col >= 0; --col)
        {
            for (int row = grid.Rows - 1; row >= 0; --row)
            {
                const POINT candidate = ComputeGridCellPoint(grid, col, row);
                bool collision = false;
                for (const POINT& occ : occupiedPoints)
                {
                    if (IsNearPoint(candidate, occ, grid.StepX, grid.StepY))
                    {
                        collision = true;
                        break;
                    }
                }
                if (!collision)
                {
                    outSlot = candidate;
                    return true;
                }
            }
        }
        return false;
    }

    bool FencesLayoutEngine::YieldCollidingHiddenForDrop(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        POINT dropScreenPt,
        bool hasDragStart,
        POINT dragStartClientPt,
        bool isInternalDesktopDrag,
        UINT externalDropCount,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey) noexcept
    {
        if (m_applyingLayout || listViewHwnd == nullptr || folderView == nullptr || desktopFolder == nullptr)
            return false;

        if (QueryAutoArrangeFlag(folderView))
            return false;

        POINT dropClientPt = dropScreenPt;
        if (!ScreenToClient(listViewHwnd, &dropClientPt))
            return false;

        auto items = CaptureItems(listViewHwnd, folderView, desktopFolder, normalizeKey, shouldHideKey);
        if (items.empty())
            return false;

        bool anyHidden = false;
        for (const auto& item : items)
        {
            if (item.IsHidden)
            {
                anyHidden = true;
                break;
            }
        }
        if (!anyHidden)
        {
            FreeSnapshots(items);
            return false;
        }

        const DesktopGridMetrics grid = MeasureDesktopGrid(listViewHwnd, dropScreenPt, items);

        // Compute predicted landing point(s) for the dropped item(s).
        std::vector<POINT> landingPts;
        try
        {
            landingPts.push_back(dropClientPt);

            if (isInternalDesktopDrag && hasDragStart)
            {
                const LONG dx = dropClientPt.x - dragStartClientPt.x;
                const LONG dy = dropClientPt.y - dragStartClientPt.y;
                for (const auto& item : items)
                {
                    if (!item.IsHidden && item.IsSelected)
                    {
                        landingPts.push_back(POINT{
                            item.Position.x + dx + grid.StepX / 2,
                            item.Position.y + dy + grid.StepY / 2
                        });
                    }
                }
            }
            else if (externalDropCount > 1)
            {
                const UINT capped = std::min<UINT>(externalDropCount, 16u);
                const int cols = std::min<int>(4, static_cast<int>(capped));
                for (UINT k = 1; k < capped; ++k)
                {
                    const int c = static_cast<int>(k) % cols;
                    const int r = static_cast<int>(k) / cols;
                    landingPts.push_back(POINT{
                        dropClientPt.x + c * grid.StepX,
                        dropClientPt.y + r * grid.StepY
                    });
                }
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return false;
        }

        // Identify only the hidden icons that actually obstruct a landing cell.
        std::vector<size_t> collidingIndices;
        std::vector<POINT> occupied;
        try
        {
            occupied.reserve(items.size() + landingPts.size());
            for (const POINT& lp : landingPts)
            {
                occupied.push_back(POINT{
                    lp.x - grid.StepX / 2,
                    lp.y - grid.StepY / 2
                });
            }

            for (size_t i = 0; i < items.size(); ++i)
            {
                const auto& item = items[i];
                if (!item.IsHidden)
                {
                    occupied.push_back(item.Position);
                    continue;
                }

                bool collides = false;
                const POINT itemCenter{
                    item.Position.x + grid.StepX / 2,
                    item.Position.y + grid.StepY / 2
                };
                for (const POINT& lp : landingPts)
                {
                    if (PtInRect(&item.Bounds, lp) || IsNearPoint(itemCenter, lp, grid.StepX, grid.StepY))
                    {
                        collides = true;
                        break;
                    }
                }

                if (collides)
                    collidingIndices.push_back(i);
                else
                    occupied.push_back(item.Position);
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return false;
        }

        if (collidingIndices.empty())
        {
            FreeSnapshots(items);
            return false;
        }

        std::vector<PCITEMID_CHILD> movePidls;
        std::vector<POINT> movePts;
        try
        {
            movePidls.reserve(collidingIndices.size());
            movePts.reserve(collidingIndices.size());

            for (size_t idx : collidingIndices)
            {
                const auto& item = items[idx];
                POINT parkSlot{};
                if (!FindFreeParkingSlot(grid, occupied, parkSlot))
                    break;

                if (!item.NormalizedKey.empty()
                    && m_savedOriginalPositions.find(item.NormalizedKey) == m_savedOriginalPositions.end())
                {
                    m_savedOriginalPositions[item.NormalizedKey] = item.Position;
                }

                occupied.push_back(parkSlot);
                movePidls.push_back(item.Pidl);
                movePts.push_back(parkSlot);
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return false;
        }

        bool movedAny = false;
        if (!movePidls.empty())
        {
            ScopedBoolFlag guard(m_applyingLayout);
            if (SUCCEEDED(folderView->SelectAndPositionItems(
                    static_cast<UINT>(movePidls.size()),
                    movePidls.data(),
                    movePts.data(),
                    SVSI_POSITIONITEM)))
            {
                movedAny = true;
            }
        }

        FreeSnapshots(items);
        return movedAny;
    }

    void FencesLayoutEngine::RestoreRemovedKeysIfFree(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        const KeySet& removedKeys,
        const std::vector<std::wstring>& explicitDropKeys,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey) noexcept
    {
        if (m_applyingLayout || removedKeys.empty() || m_savedOriginalPositions.empty())
            return;

        KeySet explicitSet;
        try
        {
            for (const auto& k : explicitDropKeys)
            {
                if (!k.empty())
                {
                    explicitSet.insert(k);
                    m_savedOriginalPositions.erase(k);
                }
            }
        }
        catch (...) {}

        bool anySavedRemoved = false;
        for (const auto& rk : removedKeys)
        {
            if (explicitSet.find(rk) == explicitSet.end()
                && m_savedOriginalPositions.find(rk) != m_savedOriginalPositions.end())
            {
                anySavedRemoved = true;
                break;
            }
        }
        if (!anySavedRemoved)
            return;

        if (QueryAutoArrangeFlag(folderView))
        {
            for (const auto& rk : removedKeys)
                m_savedOriginalPositions.erase(rk);
            return;
        }

        auto items = CaptureItems(listViewHwnd, folderView, desktopFolder, normalizeKey, shouldHideKey);
        if (items.empty())
            return;

        const DesktopGridMetrics grid = MeasureDesktopGrid(listViewHwnd, POINT{ 0, 0 }, items);

        std::vector<POINT> visibleOccupied;
        try
        {
            visibleOccupied.reserve(items.size());
            for (const auto& item : items)
            {
                if (!item.IsHidden && removedKeys.find(item.NormalizedKey) == removedKeys.end())
                    visibleOccupied.push_back(item.Position);
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return;
        }

        std::vector<PCITEMID_CHILD> restorePidls;
        std::vector<POINT> restorePts;
        std::vector<std::wstring> consumedKeys;

        try
        {
            for (const auto& item : items)
            {
                if (item.NormalizedKey.empty() || removedKeys.find(item.NormalizedKey) == removedKeys.end())
                    continue;
                if (explicitSet.find(item.NormalizedKey) != explicitSet.end())
                    continue;

                auto it = m_savedOriginalPositions.find(item.NormalizedKey);
                if (it == m_savedOriginalPositions.end())
                    continue;

                const POINT origPt = it->second;
                bool slotTaken = false;
                for (const POINT& occ : visibleOccupied)
                {
                    if (IsNearPoint(origPt, occ, grid.StepX, grid.StepY))
                    {
                        slotTaken = true;
                        break;
                    }
                }

                if (!slotTaken)
                {
                    restorePidls.push_back(item.Pidl);
                    restorePts.push_back(origPt);
                    visibleOccupied.push_back(origPt);
                }

                consumedKeys.push_back(item.NormalizedKey);
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return;
        }

        if (!restorePidls.empty())
        {
            ScopedBoolFlag guard(m_applyingLayout);
            folderView->SelectAndPositionItems(
                static_cast<UINT>(restorePidls.size()),
                restorePidls.data(),
                restorePts.data(),
                SVSI_POSITIONITEM);
        }

        for (const auto& k : consumedKeys)
            m_savedOriginalPositions.erase(k);

        FreeSnapshots(items);
    }

    void FencesLayoutEngine::ParkHiddenItemsAndCompactIfNeeded(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey) noexcept
    {
        if (m_applyingLayout || !m_fencesLabActive || listViewHwnd == nullptr || folderView == nullptr || desktopFolder == nullptr)
            return;

        // If native AutoArrange is active (or was turned back on by the user), Fences Lab takes over
        // AutoArrange so visible unfenced icons compact tightly from top-left with zero blank gaps.
        if (QueryAutoArrangeFlag(folderView))
        {
            if (SetAutoArrangeFlag(folderView, false))
                m_managedAutoArrange = true;
        }

        auto items = CaptureItems(listViewHwnd, folderView, desktopFolder, normalizeKey, shouldHideKey);
        if (items.empty())
            return;

        const DesktopGridMetrics grid = MeasureDesktopGrid(listViewHwnd, POINT{ 0, 0 }, items);

        std::vector<size_t> visibleIndices;
        std::vector<size_t> hiddenIndices;
        try
        {
            visibleIndices.reserve(items.size());
            hiddenIndices.reserve(items.size());
            for (size_t i = 0; i < items.size(); ++i)
            {
                if (items[i].IsHidden)
                    hiddenIndices.push_back(i);
                else
                    visibleIndices.push_back(i);
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return;
        }

        std::vector<PCITEMID_CHILD> movePidls;
        std::vector<POINT> movePts;
        std::vector<POINT> occupied;

        try
        {
            occupied.reserve(items.size());

            if (m_managedAutoArrange)
            {
                // Preserve natural column-major reading order (left-to-right, top-to-bottom) for visible items.
                std::sort(visibleIndices.begin(), visibleIndices.end(), [&](size_t a, size_t b)
                {
                    const int colA = static_cast<int>((items[a].Position.x - grid.OriginX + grid.StepX / 2) / grid.StepX);
                    const int colB = static_cast<int>((items[b].Position.x - grid.OriginX + grid.StepX / 2) / grid.StepX);
                    if (colA != colB)
                        return colA < colB;
                    if (items[a].Position.y != items[b].Position.y)
                        return items[a].Position.y < items[b].Position.y;
                    return items[a].Index < items[b].Index;
                });

                int slotIdx = 0;
                for (size_t idx : visibleIndices)
                {
                    const int col = slotIdx / grid.Rows;
                    const int row = slotIdx % grid.Rows;
                    ++slotIdx;

                    const POINT target = ComputeGridCellPoint(grid, std::min(col, grid.Cols - 1), row);
                    occupied.push_back(target);

                    if (!IsNearPoint(items[idx].Position, target, grid.StepX / 2, grid.StepY / 2))
                    {
                        movePidls.push_back(items[idx].Pidl);
                        movePts.push_back(target);
                    }
                }
            }
            else
            {
                for (size_t idx : visibleIndices)
                    occupied.push_back(items[idx].Position);
            }

            // Park all hidden icons into the far bottom-right reserve so primary desktop grid slots
            // stay completely open for both manual drag-and-drop and newly created desktop files.
            for (size_t idx : hiddenIndices)
            {
                const auto& item = items[idx];
                if (!item.NormalizedKey.empty()
                    && m_savedOriginalPositions.find(item.NormalizedKey) == m_savedOriginalPositions.end())
                {
                    m_savedOriginalPositions[item.NormalizedKey] = item.Position;
                }

                POINT parkSlot{};
                if (!FindFreeParkingSlot(grid, occupied, parkSlot))
                {
                    occupied.push_back(item.Position);
                    continue;
                }

                occupied.push_back(parkSlot);
                if (!IsNearPoint(item.Position, parkSlot, grid.StepX / 2, grid.StepY / 2))
                {
                    movePidls.push_back(item.Pidl);
                    movePts.push_back(parkSlot);
                }
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return;
        }

        if (!movePidls.empty())
        {
            ScopedBoolFlag guard(m_applyingLayout);
            folderView->SelectAndPositionItems(
                static_cast<UINT>(movePidls.size()),
                movePidls.data(),
                movePts.data(),
                SVSI_POSITIONITEM);
        }

        FreeSnapshots(items);
    }

    void FencesLayoutEngine::OnSyncFencesLab(
        bool enableFencesLab,
        bool filterEnabled,
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        const KeySet& hiddenKeys,
        const KeySet& removedKeys,
        const std::vector<std::wstring>& explicitDropKeys,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey) noexcept
    {
        const bool shouldBeActive = enableFencesLab && filterEnabled && !hiddenKeys.empty();

        if (!shouldBeActive)
        {
            if (m_fencesLabActive)
            {
                DeactivateFencesLab(listViewHwnd, folderView, desktopFolder, normalizeKey);
            }
            else if (!removedKeys.empty())
            {
                RestoreRemovedKeysIfFree(
                    listViewHwnd,
                    folderView,
                    desktopFolder,
                    removedKeys,
                    explicitDropKeys,
                    normalizeKey,
                    shouldHideKey);
            }
            return;
        }

        m_fencesLabActive = true;

        if (!removedKeys.empty())
        {
            RestoreRemovedKeysIfFree(
                listViewHwnd,
                folderView,
                desktopFolder,
                removedKeys,
                explicitDropKeys,
                normalizeKey,
                shouldHideKey);
        }

        ParkHiddenItemsAndCompactIfNeeded(
            listViewHwnd,
            folderView,
            desktopFolder,
            normalizeKey,
            shouldHideKey);
    }

    void FencesLayoutEngine::OnDesktopMutated(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey) noexcept
    {
        if (!m_fencesLabActive || m_applyingLayout)
            return;

        ParkHiddenItemsAndCompactIfNeeded(
            listViewHwnd,
            folderView,
            desktopFolder,
            normalizeKey,
            shouldHideKey);
    }

    void FencesLayoutEngine::DeactivateFencesLab(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey) noexcept
    {
        RestoreAllAndReset(listViewHwnd, folderView, desktopFolder, normalizeKey);
    }

    void FencesLayoutEngine::RestoreAllAndReset(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey) noexcept
    {
        const bool restoreAutoArrange = m_managedAutoArrange;
        m_fencesLabActive = false;
        m_managedAutoArrange = false;

        if (listViewHwnd != nullptr && folderView != nullptr && desktopFolder != nullptr && !m_savedOriginalPositions.empty())
        {
            auto items = CaptureItems(listViewHwnd, folderView, desktopFolder, normalizeKey, nullptr);
            if (!items.empty())
            {
                const DesktopGridMetrics grid = MeasureDesktopGrid(listViewHwnd, POINT{ 0, 0 }, items);

                std::vector<POINT> nonSavedOccupied;
                try
                {
                    nonSavedOccupied.reserve(items.size());
                    for (const auto& item : items)
                    {
                        if (m_savedOriginalPositions.find(item.NormalizedKey) == m_savedOriginalPositions.end())
                            nonSavedOccupied.push_back(item.Position);
                    }
                }
                catch (...) {}

                std::vector<PCITEMID_CHILD> restorePidls;
                std::vector<POINT> restorePts;
                try
                {
                    for (const auto& item : items)
                    {
                        auto it = m_savedOriginalPositions.find(item.NormalizedKey);
                        if (it == m_savedOriginalPositions.end())
                            continue;

                        const POINT origPt = it->second;
                        bool taken = false;
                        for (const POINT& occ : nonSavedOccupied)
                        {
                            if (IsNearPoint(origPt, occ, grid.StepX, grid.StepY))
                            {
                                taken = true;
                                break;
                            }
                        }

                        if (!taken)
                        {
                            restorePidls.push_back(item.Pidl);
                            restorePts.push_back(origPt);
                            nonSavedOccupied.push_back(origPt);
                        }
                    }
                }
                catch (...) {}

                if (!restorePidls.empty())
                {
                    ScopedBoolFlag guard(m_applyingLayout);
                    folderView->SelectAndPositionItems(
                        static_cast<UINT>(restorePidls.size()),
                        restorePidls.data(),
                        restorePts.data(),
                        SVSI_POSITIONITEM);
                }

                FreeSnapshots(items);
            }
        }

        m_savedOriginalPositions.clear();

        if (restoreAutoArrange && folderView != nullptr)
        {
            ScopedBoolFlag guard(m_applyingLayout);
            SetAutoArrangeFlag(folderView, true);
        }
    }
}
