#pragma once

#include <Windows.h>
#include <cstdint>

namespace FishZeta::Concertante
{
    inline constexpr wchar_t kSharedMemoryName[] = L"Local\\FishZeta_DesktopIconFilter_v1";
    inline constexpr wchar_t kEventSharedMemoryName[] = L"Local\\FishZeta_DesktopEvent_v1";
    inline constexpr wchar_t kReadyEventName[] = L"Local\\FishZeta_DesktopIconFilter_Ready_v1";
    inline constexpr size_t kSharedMemoryCapacityBytes = 512 * 1024;
    inline constexpr size_t kEventSharedMemoryCapacityBytes = 64 * 1024;

    inline constexpr uint32_t kProtocolMagic = 0x465A4446u; // 'FZDF'
    inline constexpr uint32_t kProtocolVersion = 2u;
    inline constexpr uint32_t kFlagEnabled = 1u;
    inline constexpr uint32_t kFlagDoubleClickNotify = 2u;
    inline constexpr uint32_t kFlagRightDragCreateFence = 4u;
    inline constexpr uint32_t kFlagLabFencesLayout = 8u;

    // FishZeta -> Explorer messages
    inline constexpr wchar_t kMsgAttachName[] = L"FishZeta.Concertante.Attach";
    inline constexpr wchar_t kMsgSyncName[] = L"FishZeta.Concertante.Sync";
    inline constexpr wchar_t kMsgDetachName[] = L"FishZeta.Concertante.Detach";
    inline constexpr wchar_t kMsgClearSelName[] = L"FishZeta.Concertante.ClearSel";

    // Explorer -> FishZeta callback messages
    inline constexpr wchar_t kMsgDesktopDoubleClickName[] = L"FishZeta.Concertante.DesktopDoubleClick";
    inline constexpr wchar_t kMsgRightDragUpdateName[] = L"FishZeta.Concertante.RightDragUpdate";
    inline constexpr wchar_t kMsgRightDragCompleteName[] = L"FishZeta.Concertante.RightDragComplete";
    inline constexpr wchar_t kMsgRightDragCancelName[] = L"FishZeta.Concertante.RightDragCancel";

    // OLE drag-and-drop clipboard formats produced by FishZeta FenceWindow
    inline constexpr wchar_t kClipFormatSourceFence[] = L"FishZeta.SourceFenceId";
    inline constexpr wchar_t kClipFormatItemPaths[] = L"FishZeta.ItemPaths";

#pragma pack(push, 4)
    struct DesktopFilterSharedHeader
    {
        uint32_t Magic;
        uint32_t Version;
        uint32_t OwnerPid;
        uint32_t Generation;      // Seqlock: odd during write, even when stable
        uint32_t Flags;           // Bitmask of kFlag*
        uint32_t EntryCount;      // Number of hidden desktop keys
        uint32_t PayloadBytes;    // UTF-16LE null-separated hidden keys bytes
        uint64_t DefViewHwnd;
        uint64_t ListViewHwnd;
        uint64_t CallbackHwnd;    // FishZeta message-only callback window HWND
        uint32_t RepositionSeq;   // Monotonic counter when FishZeta requests drop-point positioning
        int32_t  RepositionX;     // Screen X in physical pixels
        int32_t  RepositionY;     // Screen Y in physical pixels
        uint32_t RepositionBytes; // UTF-16LE null-separated normalized keys immediately after hidden keys
    };

    struct DesktopEventSharedHeader
    {
        uint32_t Magic;
        uint32_t Version;
        uint32_t Generation;      // Seqlock: odd during write, even when stable
        uint32_t EventSeq;        // Monotonic event counter
        int32_t  RectLeft;        // Screen pixels
        int32_t  RectTop;
        int32_t  RectRight;
        int32_t  RectBottom;
        uint32_t EntryCount;      // Number of captured visible desktop item paths
        uint32_t PayloadBytes;    // UTF-16LE null-separated parsing paths (original casing)
    };
#pragma pack(pop)

    static_assert(sizeof(DesktopFilterSharedHeader) == 68, "DesktopFilterSharedHeader layout must match C# Pack=4 struct (68 bytes).");
    static_assert(sizeof(DesktopEventSharedHeader) == 40, "DesktopEventSharedHeader layout must match C# Pack=4 struct (40 bytes).");
}
