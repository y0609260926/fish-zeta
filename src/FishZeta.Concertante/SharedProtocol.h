#pragma once

#include <Windows.h>
#include <cstdint>

namespace FishZeta::Concertante
{
    inline constexpr wchar_t kSharedMemoryName[] = L"Local\\FishZeta_DesktopIconFilter_v1";
    inline constexpr wchar_t kReadyEventName[] = L"Local\\FishZeta_DesktopIconFilter_Ready_v1";
    inline constexpr size_t kSharedMemoryCapacityBytes = 512 * 1024;

    inline constexpr uint32_t kProtocolMagic = 0x465A4446u; // 'FZDF'
    inline constexpr uint32_t kProtocolVersion = 1u;
    inline constexpr uint32_t kFlagEnabled = 1u;

    inline constexpr wchar_t kMsgAttachName[] = L"FishZeta.Concertante.Attach";
    inline constexpr wchar_t kMsgSyncName[] = L"FishZeta.Concertante.Sync";
    inline constexpr wchar_t kMsgDetachName[] = L"FishZeta.Concertante.Detach";
    inline constexpr wchar_t kMsgClearSelName[] = L"FishZeta.Concertante.ClearSel";

#pragma pack(push, 4)
    struct DesktopFilterSharedHeader
    {
        uint32_t Magic;
        uint32_t Version;
        uint32_t OwnerPid;
        uint32_t Generation;    // Seqlock: odd during write, even when stable
        uint32_t Flags;         // Bit 0: kFlagEnabled
        uint32_t EntryCount;
        uint32_t PayloadBytes;
        uint64_t DefViewHwnd;
        uint64_t ListViewHwnd;
    };
#pragma pack(pop)

    static_assert(sizeof(DesktopFilterSharedHeader) == 44, "DesktopFilterSharedHeader layout must match C# Pack=4 struct (44 bytes).");
}
