#pragma once

#include <Windows.h>

namespace FishZeta::Concertante
{
    void InitializeGlobals(HMODULE selfModule) noexcept;
    UINT GetAttachMessage() noexcept;
    UINT GetSyncMessage() noexcept;
    UINT GetDetachMessage() noexcept;

    bool AttachToDesktop(HWND defViewHwnd, HWND listViewHwnd, DWORD ownerPid) noexcept;
    void DetachFromDesktop(bool scheduleUnload) noexcept;
    bool IsAttached() noexcept;
}
