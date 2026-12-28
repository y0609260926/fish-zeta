#pragma once

#include <Windows.h>

namespace FishZeta::Concertante
{
    void SetSelfModule(HMODULE selfModule) noexcept;
    void EnsureGlobalsInitialized() noexcept;

    UINT GetAttachMessage() noexcept;
    UINT GetSyncMessage() noexcept;
    UINT GetDetachMessage() noexcept;
    UINT GetSnapshotMessage() noexcept;

    bool AttachToDesktop(HWND defViewHwnd, HWND listViewHwnd, DWORD ownerPid) noexcept;
    void DetachFromDesktop(bool scheduleUnload) noexcept;
    bool IsAttached() noexcept;
}
