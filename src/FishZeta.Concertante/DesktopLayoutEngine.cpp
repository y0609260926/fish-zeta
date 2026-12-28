#include "DesktopLayoutEngine.h"

#include <CommCtrl.h>
#include <Shlwapi.h>

#include <algorithm>
#include <cmath>
#include <cstdlib>

namespace FishZeta::Concertante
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

        struct MonitorEnumContext
        {
            HWND ListViewHwnd = nullptr;
            int StepX = kDefaultStepX;
            int StepY = kDefaultStepY;
            HMONITOR PreferredMonitor = nullptr;
            std::vector<DesktopGridMetrics>* OutGrids = nullptr;
        };

        BOOL CALLBACK EnumMonitorsForGridProc(HMONITOR hMon, HDC /*hdc*/, LPRECT /*lprc*/, LPARAM lParam) noexcept
        {
            auto* ctx = reinterpret_cast<MonitorEnumContext*>(lParam);
            if (ctx == nullptr || ctx->OutGrids == nullptr)
                return FALSE;

            MONITORINFO mi{};
            mi.cbSize = sizeof(mi);
            if (!GetMonitorInfoW(hMon, &mi))
                return TRUE;

            POINT tl{ mi.rcWork.left, mi.rcWork.top };
            POINT br{ mi.rcWork.right, mi.rcWork.bottom };
            if (!ScreenToClient(ctx->ListViewHwnd, &tl) || !ScreenToClient(ctx->ListViewHwnd, &br))
                return TRUE;

            if (br.x <= tl.x + ctx->StepX || br.y <= tl.y + ctx->StepY)
                return TRUE;

            DesktopGridMetrics grid{};
            grid.StepX = ctx->StepX;
            grid.StepY = ctx->StepY;
            grid.WorkClient = RECT{ tl.x, tl.y, br.x, br.y };
            grid.OriginX = tl.x;
            grid.OriginY = tl.y;
            grid.IsPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;

            try
            {
                if (hMon == ctx->PreferredMonitor)
                    ctx->OutGrids->insert(ctx->OutGrids->begin(), grid);
                else
                    ctx->OutGrids->push_back(grid);
            }
            catch (...)
            {
                return FALSE;
            }

            return TRUE;
        }

        void RefineGridOriginAndDims(
            DesktopGridMetrics& grid,
            const std::vector<DesktopItemSnapshot>& items) noexcept
        {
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
        }
    }

    bool DesktopLayoutEngine::QueryAutoArrangeFlag(IFolderView* folderView) noexcept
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

    bool DesktopLayoutEngine::QuerySnapToGridFlag(IFolderView* folderView) noexcept
    {
        if (folderView == nullptr)
            return false;

        IFolderView2* fv2 = nullptr;
        if (FAILED(folderView->QueryInterface(IID_PPV_ARGS(&fv2))) || fv2 == nullptr)
            return false;

        DWORD flags = 0;
        const bool enabled = SUCCEEDED(fv2->GetCurrentFolderFlags(&flags))
            && ((flags & FWF_SNAPTOGRID) != 0);
        fv2->Release();
        return enabled;
    }

    bool DesktopLayoutEngine::SetFolderFlag(IFolderView* folderView, DWORD flag, bool enabled) noexcept
    {
        if (folderView == nullptr)
            return false;

        IFolderView2* fv2 = nullptr;
        if (FAILED(folderView->QueryInterface(IID_PPV_ARGS(&fv2))) || fv2 == nullptr)
            return false;

        const HRESULT hr = fv2->SetCurrentFolderFlags(flag, enabled ? flag : 0u);
        fv2->Release();
        return SUCCEEDED(hr);
    }

    bool DesktopLayoutEngine::IsNearPoint(POINT a, POINT b, int stepX, int stepY) noexcept
    {
        const LONG tolX = std::max<LONG>(24, (static_cast<LONG>(stepX) * 6) / 10);
        const LONG tolY = std::max<LONG>(24, (static_cast<LONG>(stepY) * 6) / 10);
        return std::abs(a.x - b.x) < tolX && std::abs(a.y - b.y) < tolY;
    }

    std::vector<DesktopGridMetrics> DesktopLayoutEngine::MeasureAllMonitorGrids(
        HWND listViewHwnd,
        POINT preferredScreenPt,
        const std::vector<DesktopItemSnapshot>& items) noexcept
    {
        std::vector<DesktopGridMetrics> grids;
        if (listViewHwnd == nullptr)
            return grids;

        const DWORD spacing = static_cast<DWORD>(SendMessageW(listViewHwnd, LVM_GETITEMSPACING, FALSE, 0));
        const int rawX = static_cast<int>(LOWORD(spacing));
        const int rawY = static_cast<int>(HIWORD(spacing));
        const int stepX = std::max(kMinStepPx, rawX > 0 ? rawX : kDefaultStepX);
        const int stepY = std::max(kMinStepPx, rawY > 0 ? rawY : kDefaultStepY);

        HMONITOR preferredMon = MonitorFromPoint(preferredScreenPt, MONITOR_DEFAULTTOPRIMARY);
        MonitorEnumContext ctx{};
        ctx.ListViewHwnd = listViewHwnd;
        ctx.StepX = stepX;
        ctx.StepY = stepY;
        ctx.PreferredMonitor = preferredMon;
        ctx.OutGrids = &grids;

        EnumDisplayMonitors(nullptr, nullptr, EnumMonitorsForGridProc, reinterpret_cast<LPARAM>(&ctx));

        if (grids.empty())
        {
            DesktopGridMetrics fallback{};
            fallback.StepX = stepX;
            fallback.StepY = stepY;
            GetClientRect(listViewHwnd, &fallback.WorkClient);
            fallback.IsPrimary = true;
            try
            {
                grids.push_back(fallback);
            }
            catch (...)
            {
                return grids;
            }
        }
        else if (grids.size() > 1)
        {
            // Keep index 0 as the preferred/primary monitor and sort secondary monitors deterministically.
            std::sort(grids.begin() + 1, grids.end(), [](const DesktopGridMetrics& a, const DesktopGridMetrics& b)
            {
                if (a.IsPrimary != b.IsPrimary)
                    return a.IsPrimary;
                if (a.WorkClient.left != b.WorkClient.left)
                    return a.WorkClient.left < b.WorkClient.left;
                return a.WorkClient.top < b.WorkClient.top;
            });
        }

        for (auto& grid : grids)
            RefineGridOriginAndDims(grid, items);

        return grids;
    }

    DesktopGridMetrics DesktopLayoutEngine::MeasureDesktopGrid(
        HWND listViewHwnd,
        POINT referenceScreenPt,
        const std::vector<DesktopItemSnapshot>& items) noexcept
    {
        auto grids = MeasureAllMonitorGrids(listViewHwnd, referenceScreenPt, items);
        if (!grids.empty())
            return grids[0];

        DesktopGridMetrics fallback{};
        GetClientRect(listViewHwnd, &fallback.WorkClient);
        RefineGridOriginAndDims(fallback, items);
        return fallback;
    }

    std::vector<DesktopItemSnapshot> DesktopLayoutEngine::CaptureItems(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey,
        FormatOriginalPathFn formatOriginalPath) noexcept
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
            std::wstring origPath;
            STRRET strret{};
            if (SUCCEEDED(desktopFolder->GetDisplayNameOf(pidl, SHGDN_FORPARSING, &strret))
                && SUCCEEDED(StrRetToBufW(&strret, pidl, buffer, static_cast<UINT>(std::size(buffer)))))
            {
                normalizeKey(buffer, key);
                if (formatOriginalPath != nullptr)
                    origPath = formatOriginalPath(buffer);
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
            snap.OriginalParsingPath = std::move(origPath);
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

    void DesktopLayoutEngine::FreeSnapshots(std::vector<DesktopItemSnapshot>& items) noexcept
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

    bool DesktopLayoutEngine::FindFreeParkingSlotInGrids(
        const std::vector<DesktopGridMetrics>& grids,
        const std::vector<POINT>& occupiedPoints,
        POINT& outSlot) noexcept
    {
        // Scan right-to-left, bottom-to-top across monitors (preferred/primary first, then secondary
        // monitors if the primary screen is completely full) so parked hidden icons stay strictly
        // inside valid work areas and far away from the user's top-left workspace.
        for (const auto& grid : grids)
        {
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
        }
        return false;
    }

    bool DesktopLayoutEngine::YieldCollidingHiddenForDrop(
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

        const auto grids = MeasureAllMonitorGrids(listViewHwnd, dropScreenPt, items);
        if (grids.empty())
        {
            FreeSnapshots(items);
            return false;
        }
        const DesktopGridMetrics& grid = grids[0];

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
                if (!FindFreeParkingSlotInGrids(grids, occupied, parkSlot))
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

    void DesktopLayoutEngine::RestoreRemovedKeysIfFree(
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

    void DesktopLayoutEngine::ParkHiddenItemsAndCompactIfNeeded(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey,
        HRESULT* outLastHr) noexcept
    {
        if (outLastHr != nullptr)
            *outLastHr = S_OK;

        if (m_applyingLayout || !m_active || listViewHwnd == nullptr || folderView == nullptr || desktopFolder == nullptr)
            return;

        // If native AutoArrange is active (or was turned back on by the user), take over AutoArrange
        // so visible unfenced icons compact tightly from top-left with zero blank gaps.
        if (QueryAutoArrangeFlag(folderView))
        {
            if (SetFolderFlag(folderView, FWF_AUTOARRANGE, false))
                m_managedAutoArrange = true;
        }

        auto items = CaptureItems(listViewHwnd, folderView, desktopFolder, normalizeKey, shouldHideKey);
        if (items.empty())
            return;

        const auto grids = MeasureAllMonitorGrids(listViewHwnd, POINT{ 0, 0 }, items);
        if (grids.empty())
        {
            FreeSnapshots(items);
            return;
        }
        const DesktopGridMetrics& primaryGrid = grids[0];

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
                // Preserve natural column-major reading order (left-to-right, top-to-bottom),
                // using floor() so monitors to the left/top of primary (negative offsets) order cleanly.
                std::sort(visibleIndices.begin(), visibleIndices.end(), [&](size_t a, size_t b)
                {
                    const double colAf = std::floor(
                        static_cast<double>(items[a].Position.x - primaryGrid.OriginX + primaryGrid.StepX / 2)
                        / static_cast<double>(primaryGrid.StepX));
                    const double colBf = std::floor(
                        static_cast<double>(items[b].Position.x - primaryGrid.OriginX + primaryGrid.StepX / 2)
                        / static_cast<double>(primaryGrid.StepX));
                    const int colA = static_cast<int>(colAf);
                    const int colB = static_cast<int>(colBf);
                    if (colA != colB)
                        return colA < colB;
                    if (items[a].Position.y != items[b].Position.y)
                        return items[a].Position.y < items[b].Position.y;
                    return items[a].Index < items[b].Index;
                });

                // Place compacted visible icons across available monitor grids (primary first, then secondary).
                size_t gridIdx = 0;
                int slotInGrid = 0;
                for (size_t idx : visibleIndices)
                {
                    while (gridIdx + 1 < grids.size()
                        && slotInGrid >= grids[gridIdx].Cols * grids[gridIdx].Rows)
                    {
                        ++gridIdx;
                        slotInGrid = 0;
                    }

                    const auto& targetGrid = grids[gridIdx];
                    const int col = std::min(slotInGrid / targetGrid.Rows, targetGrid.Cols - 1);
                    const int row = slotInGrid % targetGrid.Rows;
                    ++slotInGrid;

                    const POINT target = ComputeGridCellPoint(targetGrid, col, row);
                    occupied.push_back(target);

                    if (!IsNearPoint(items[idx].Position, target, targetGrid.StepX / 2, targetGrid.StepY / 2))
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

            // Park all hidden icons into the far bottom-right reserve (overflowing to secondary
            // monitors if needed) so primary desktop grid slots stay open for new files & drops.
            for (size_t idx : hiddenIndices)
            {
                const auto& item = items[idx];
                if (!item.NormalizedKey.empty()
                    && m_savedOriginalPositions.find(item.NormalizedKey) == m_savedOriginalPositions.end())
                {
                    m_savedOriginalPositions[item.NormalizedKey] = item.Position;
                }

                POINT parkSlot{};
                if (!FindFreeParkingSlotInGrids(grids, occupied, parkSlot))
                {
                    occupied.push_back(item.Position);
                    continue;
                }

                occupied.push_back(parkSlot);
                if (!IsNearPoint(item.Position, parkSlot, primaryGrid.StepX / 2, primaryGrid.StepY / 2))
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
            const HRESULT hr = folderView->SelectAndPositionItems(
                static_cast<UINT>(movePidls.size()),
                movePidls.data(),
                movePts.data(),
                SVSI_POSITIONITEM);
            if (outLastHr != nullptr)
                *outLastHr = hr;
        }

        FreeSnapshots(items);
    }

    void DesktopLayoutEngine::OnSyncLayout(
        bool filterEnabled,
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        const KeySet& hiddenKeys,
        const KeySet& removedKeys,
        const std::vector<std::wstring>& explicitDropKeys,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey,
        HRESULT* outLastHr) noexcept
    {
        if (outLastHr != nullptr)
            *outLastHr = S_OK;

        const bool shouldBeActive = filterEnabled && !hiddenKeys.empty();

        if (!shouldBeActive)
        {
            if (m_active)
            {
                RestoreAllAndReset(listViewHwnd, folderView, desktopFolder, normalizeKey);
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

        m_active = true;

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
            shouldHideKey,
            outLastHr);
    }

    void DesktopLayoutEngine::OnDesktopMutated(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey,
        HRESULT* outLastHr) noexcept
    {
        if (outLastHr != nullptr)
            *outLastHr = S_OK;

        if (!m_active || m_applyingLayout)
            return;

        ParkHiddenItemsAndCompactIfNeeded(
            listViewHwnd,
            folderView,
            desktopFolder,
            normalizeKey,
            shouldHideKey,
            outLastHr);
    }

    HRESULT DesktopLayoutEngine::CaptureLayoutSnapshot(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey,
        FormatOriginalPathFn formatOriginalPath,
        std::vector<CapturedSnapshotItem>& outItems,
        bool& outAutoArrange,
        bool& outSnapToGrid) noexcept
    {
        outItems.clear();
        outAutoArrange = false;
        outSnapToGrid = false;

        if (listViewHwnd == nullptr || folderView == nullptr || desktopFolder == nullptr)
            return E_POINTER;

        outAutoArrange = QueryAutoArrangeFlag(folderView) || m_managedAutoArrange;
        outSnapToGrid = QuerySnapToGridFlag(folderView);

        auto items = CaptureItems(
            listViewHwnd,
            folderView,
            desktopFolder,
            normalizeKey,
            shouldHideKey,
            formatOriginalPath);

        try
        {
            outItems.reserve(items.size());
            for (const auto& item : items)
            {
                if (item.OriginalParsingPath.empty())
                    continue;

                // Report authentic pre-parked coordinates for hidden icons currently parked in the reserve.
                POINT pos = item.Position;
                if (item.IsHidden && !item.NormalizedKey.empty())
                {
                    auto it = m_savedOriginalPositions.find(item.NormalizedKey);
                    if (it != m_savedOriginalPositions.end())
                        pos = it->second;
                }

                CapturedSnapshotItem rec{};
                rec.ParsingPath = item.OriginalParsingPath;
                rec.Position = pos;
                outItems.push_back(std::move(rec));
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return E_OUTOFMEMORY;
        }

        FreeSnapshots(items);
        return S_OK;
    }

    HRESULT DesktopLayoutEngine::ApplyLayoutSnapshot(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        const PosMap& targetPositionsByNormalizedKey,
        NormalizeKeyFn normalizeKey,
        ShouldHideKeyFn shouldHideKey,
        uint32_t& outAppliedCount) noexcept
    {
        outAppliedCount = 0;
        if (listViewHwnd == nullptr || folderView == nullptr || desktopFolder == nullptr)
            return E_POINTER;
        if (targetPositionsByNormalizedKey.empty())
            return S_OK;

        auto items = CaptureItems(listViewHwnd, folderView, desktopFolder, normalizeKey, shouldHideKey);
        if (items.empty())
            return S_OK;

        const bool autoArrangeActive = QueryAutoArrangeFlag(folderView) || m_managedAutoArrange;
        std::vector<PCITEMID_CHILD> visiblePidls;
        std::vector<POINT> visiblePts;
        uint32_t updatedHidden = 0;

        try
        {
            visiblePidls.reserve(items.size());
            visiblePts.reserve(items.size());

            for (const auto& item : items)
            {
                if (item.NormalizedKey.empty())
                    continue;

                auto it = targetPositionsByNormalizedKey.find(item.NormalizedKey);
                if (it == targetPositionsByNormalizedKey.end())
                    continue;

                if (item.IsHidden && m_active)
                {
                    // Update saved pre-parked coordinate so future unfence/detach restores to snapshot coordinate.
                    m_savedOriginalPositions[item.NormalizedKey] = it->second;
                    ++updatedHidden;
                    continue;
                }

                if (!autoArrangeActive)
                {
                    visiblePidls.push_back(item.Pidl);
                    visiblePts.push_back(it->second);
                }
            }
        }
        catch (...)
        {
            FreeSnapshots(items);
            return E_OUTOFMEMORY;
        }

        HRESULT hr = S_OK;
        if (!visiblePidls.empty())
        {
            ScopedBoolFlag guard(m_applyingLayout);
            const bool hadSnapToGrid = QuerySnapToGridFlag(folderView);
            bool disabledSnap = false;
            if (hadSnapToGrid)
                disabledSnap = SetFolderFlag(folderView, FWF_SNAPTOGRID, false);

            hr = folderView->SelectAndPositionItems(
                static_cast<UINT>(visiblePidls.size()),
                visiblePidls.data(),
                visiblePts.data(),
                SVSI_POSITIONITEM);

            if (disabledSnap)
                SetFolderFlag(folderView, FWF_SNAPTOGRID, true);
        }

        if (SUCCEEDED(hr))
            outAppliedCount = static_cast<uint32_t>(visiblePidls.size()) + updatedHidden;

        FreeSnapshots(items);

        // Re-park hidden icons if any restored visible icon now occupies a reserve cell.
        if (SUCCEEDED(hr) && m_active)
        {
            ParkHiddenItemsAndCompactIfNeeded(
                listViewHwnd,
                folderView,
                desktopFolder,
                normalizeKey,
                shouldHideKey);
        }

        return hr;
    }

    void DesktopLayoutEngine::RestoreAllAndReset(
        HWND listViewHwnd,
        IFolderView* folderView,
        IShellFolder* desktopFolder,
        NormalizeKeyFn normalizeKey) noexcept
    {
        const bool restoreAutoArrange = m_managedAutoArrange;
        m_active = false;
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
            SetFolderFlag(folderView, FWF_AUTOARRANGE, true);
        }
    }
}
