#pragma once

#include <Windows.h>
#include <cstdint>

namespace FishZeta::Concertante
{
    // Protocol v3 named kernel objects (created with Medium-IL accessible DACL/SACL so
    // both medium-integrity and elevated FishZeta instances communicate seamlessly with explorer.exe).
    inline constexpr wchar_t kSharedMemoryName[] = L"Local\\FishZeta_DesktopIconFilter_v3";
    inline constexpr wchar_t kEventSharedMemoryName[] = L"Local\\FishZeta_DesktopEvent_v3";
    inline constexpr wchar_t kSnapshotSharedMemoryName[] = L"Local\\FishZeta_DesktopSnapshot_v3";
    inline constexpr wchar_t kReadyEventName[] = L"Local\\FishZeta_DesktopIconFilter_Ready_v3";
    inline constexpr wchar_t kDetachedEventName[] = L"Local\\FishZeta_DesktopIconFilter_Detached_v3";
    inline constexpr wchar_t kSnapshotDoneEventName[] = L"Local\\FishZeta_DesktopSnapshot_Done_v3";
    inline constexpr wchar_t kOwnerWatchPipePrefix[] = L"\\\\.\\pipe\\FishZeta_Concertante_OwnerWatch_v3_";

    inline constexpr size_t kSharedMemoryCapacityBytes = 512 * 1024;
    inline constexpr size_t kEventSharedMemoryCapacityBytes = 64 * 1024;
    inline constexpr size_t kSnapshotSharedMemoryCapacityBytes = 256 * 1024;

    inline constexpr uint32_t kProtocolMagic = 0x465A4446u; // 'FZDF'
    inline constexpr uint32_t kProtocolVersion = 3u;

    // DesktopFilterSharedHeader.Flags
    inline constexpr uint32_t kFlagEnabled = 1u;
    inline constexpr uint32_t kFlagDoubleClickNotify = 2u;
    inline constexpr uint32_t kFlagRightDragCreateFence = 4u;

    // DesktopEventSharedHeader.DiagFlags
    inline constexpr uint32_t kDiagManagedAutoArrange = 1u;
    inline constexpr uint32_t kDiagDropTargetProxyInstalled = 2u;
    inline constexpr uint32_t kDiagFolderViewCached = 4u;
    inline constexpr uint32_t kDiagOwnerWatchPipeFallback = 8u;
    inline constexpr uint32_t kDiagLayoutEngineActive = 16u;

    // DesktopSnapshotSharedHeader.ResultFlags
    inline constexpr uint32_t kSnapshotFlagAutoArrange = 1u;
    inline constexpr uint32_t kSnapshotFlagSnapToGrid = 2u;

    enum HookLifecycleState : uint32_t
    {
        HookState_Detached = 0u,
        HookState_Attaching = 1u,
        HookState_Attached = 2u,
        HookState_Degraded = 3u,
        HookState_Detaching = 4u,
        HookState_Faulted = 5u
    };

    enum HookFailureStage : uint32_t
    {
        FailStage_None = 0u,
        FailStage_FindDesktopWindow = 1u,
        FailStage_LoadDll = 2u,
        FailStage_ArchitectureMismatch = 3u,
        FailStage_SetWindowsHookEx = 4u,
        FailStage_WaitReadyTimeout = 5u,
        FailStage_SubclassWindow = 6u,
        FailStage_OpenSharedMemory = 7u,
        FailStage_DesktopFolderViewCom = 8u,
        FailStage_DropTargetProxy = 9u,
        FailStage_LayoutApply = 10u,
        FailStage_SnapshotCommand = 11u,
        FailStage_DetachTimeout = 12u
    };

    enum SnapshotCommandKind : uint32_t
    {
        SnapshotCmd_None = 0u,
        SnapshotCmd_Capture = 1u,
        SnapshotCmd_Apply = 2u
    };

    // FishZeta -> Explorer messages
    inline constexpr wchar_t kMsgAttachName[] = L"FishZeta.Concertante.Attach.v3";
    inline constexpr wchar_t kMsgSyncName[] = L"FishZeta.Concertante.Sync.v3";
    inline constexpr wchar_t kMsgDetachName[] = L"FishZeta.Concertante.Detach.v3";
    inline constexpr wchar_t kMsgClearSelName[] = L"FishZeta.Concertante.ClearSel.v3";
    inline constexpr wchar_t kMsgSnapshotName[] = L"FishZeta.Concertante.Snapshot.v3";

    // Explorer -> FishZeta callback messages
    inline constexpr wchar_t kMsgDesktopDoubleClickName[] = L"FishZeta.Concertante.DesktopDoubleClick.v3";
    inline constexpr wchar_t kMsgRightDragUpdateName[] = L"FishZeta.Concertante.RightDragUpdate.v3";
    inline constexpr wchar_t kMsgRightDragCompleteName[] = L"FishZeta.Concertante.RightDragComplete.v3";
    inline constexpr wchar_t kMsgRightDragCancelName[] = L"FishZeta.Concertante.RightDragCancel.v3";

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
        uint32_t Generation;              // Seqlock for Rect & captured item paths
        uint32_t EventSeq;                // Monotonic right-drag event counter
        int32_t  RectLeft;                // Screen pixels
        int32_t  RectTop;
        int32_t  RectRight;
        int32_t  RectBottom;
        uint32_t EntryCount;              // Number of captured visible desktop item paths
        uint32_t PayloadBytes;            // UTF-16LE null-separated parsing paths (original casing)
        // Diagnostics & atomic ACK block (updated by explorer.exe, read by FishZeta)
        uint32_t HookState;               // HookLifecycleState
        uint32_t LastAppliedGeneration;   // Last even Command Generation processed by C++
        uint32_t AppliedHiddenCount;      // Active hidden key count inside C++
        uint32_t ParkedIconCount;         // Hidden icons currently tracked in saved-position map
        uint32_t DiagFlags;               // Bitmask of kDiag*
        uint32_t ExplorerPid;             // Host explorer.exe PID
        uint64_t AttachedDefViewHwnd;     // Subclassed SHELLDLL_DefView HWND
        uint64_t AttachedListViewHwnd;    // Subclassed SysListView32 HWND
        uint32_t LastFailureStage;        // HookFailureStage
        uint32_t LastWin32Error;          // Win32 GetLastError()
        int32_t  LastComHResult;          // Last failing COM HRESULT (0 = S_OK)
        uint32_t SyncAckSeq;              // Monotonic ACK counter incremented on every sync
    };

    struct DesktopSnapshotSharedHeader
    {
        uint32_t Magic;
        uint32_t Version;
        uint32_t CommandSeq;      // Monotonic request ID written by C#
        uint32_t CommandKind;     // SnapshotCommandKind
        uint32_t ResultSeq;       // Set to CommandSeq by C++ upon completion
        int32_t  ResultHResult;   // S_OK or failure HRESULT
        uint32_t ResultFlags;     // Bitmask of kSnapshotFlag*
        uint32_t AppliedCount;    // Icons captured (Capture) or positioned (Apply)
        uint32_t EntryCount;      // Number of serialized DesktopSnapshotItemRecordHeader items
        uint32_t PayloadBytes;    // Payload bytes immediately following header
    };

    struct DesktopSnapshotItemRecordHeader
    {
        int32_t  X;
        int32_t  Y;
        uint32_t PathByteLength;  // UTF-16LE bytes (excluding null), padded to 4-byte boundary
    };

    struct FishZetaInstallDiagnostics
    {
        uint32_t StructSize;
        uint32_t FailureStage;
        uint32_t Win32Error;
        uint32_t TargetPid;
        uint32_t TargetThreadId;
        uint64_t ResolvedListViewHwnd;
    };
#pragma pack(pop)

    static_assert(sizeof(DesktopFilterSharedHeader) == 68, "DesktopFilterSharedHeader layout must match C# Pack=4 struct (68 bytes).");
    static_assert(sizeof(DesktopEventSharedHeader) == 96, "DesktopEventSharedHeader layout must match C# Pack=4 struct (96 bytes).");
    static_assert(sizeof(DesktopSnapshotSharedHeader) == 40, "DesktopSnapshotSharedHeader layout must match C# Pack=4 struct (40 bytes).");
    static_assert(sizeof(DesktopSnapshotItemRecordHeader) == 12, "DesktopSnapshotItemRecordHeader layout must match C# Pack=4 struct (12 bytes).");
    static_assert(sizeof(FishZetaInstallDiagnostics) == 28, "FishZetaInstallDiagnostics layout must match C# Pack=4 struct (28 bytes).");
}
