using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using FishZeta.Models;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Memory;
using Windows.Win32.System.SystemInformation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Interop;

public enum HookLifecycleState : uint
{
    Detached = 0u,
    Attaching = 1u,
    Attached = 2u,
    Degraded = 3u,
    Detaching = 4u,
    Faulted = 5u
}

public enum HookFailureStage : uint
{
    None = 0u,
    FindDesktopWindow = 1u,
    LoadDll = 2u,
    ArchitectureMismatch = 3u,
    SetWindowsHookEx = 4u,
    WaitReadyTimeout = 5u,
    SubclassWindow = 6u,
    OpenSharedMemory = 7u,
    DesktopFolderViewCom = 8u,
    DropTargetProxy = 9u,
    LayoutApply = 10u,
    SnapshotCommand = 11u,
    DetachTimeout = 12u
}

internal enum SnapshotCommandKind : uint
{
    None = 0u,
    Capture = 1u,
    Apply = 2u
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DesktopFilterSharedHeader
{
    public uint Magic;
    public uint Version;
    public uint OwnerPid;
    public uint Generation;
    public uint Flags;
    public uint EntryCount;
    public uint PayloadBytes;
    public ulong DefViewHwnd;
    public ulong ListViewHwnd;
    public ulong CallbackHwnd;
    public uint RepositionSeq;
    public int RepositionX;
    public int RepositionY;
    public uint RepositionBytes;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DesktopEventSharedHeader
{
    public uint Magic;
    public uint Version;
    public uint Generation;
    public uint EventSeq;
    public int RectLeft;
    public int RectTop;
    public int RectRight;
    public int RectBottom;
    public uint EntryCount;
    public uint PayloadBytes;
    public uint HookState;
    public uint LastAppliedGeneration;
    public uint AppliedHiddenCount;
    public uint ParkedIconCount;
    public uint DiagFlags;
    public uint ExplorerPid;
    public ulong AttachedDefViewHwnd;
    public ulong AttachedListViewHwnd;
    public uint LastFailureStage;
    public uint LastWin32Error;
    public int LastComHResult;
    public uint SyncAckSeq;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DesktopSnapshotSharedHeader
{
    public uint Magic;
    public uint Version;
    public uint CommandSeq;
    public uint CommandKind;
    public uint ResultSeq;
    public int ResultHResult;
    public uint ResultFlags;
    public uint AppliedCount;
    public uint EntryCount;
    public uint PayloadBytes;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DesktopSnapshotItemRecordHeader
{
    public int X;
    public int Y;
    public uint PathByteLength;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct FishZetaInstallDiagnostics
{
    public uint StructSize;
    public uint FailureStage;
    public uint Win32Error;
    public uint TargetPid;
    public uint TargetThreadId;
    public ulong ResolvedListViewHwnd;
}

public readonly record struct DesktopScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

public readonly record struct DesktopDropRepositionRequest(
    int ScreenX,
    int ScreenY,
    IReadOnlyCollection<string> RawKeys);

public sealed record DesktopShellSnapshot(
    bool IsAvailable,
    Dictionary<string, DesktopIconPos> Positions,
    bool AutoArrange,
    bool SnapToGrid);

public interface IDesktopIconPositionProvider
{
    Dictionary<string, DesktopIconPos> CapturePositions();
    int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions);
}

public interface IDesktopShellViewProvider : IDesktopIconPositionProvider
{
    DesktopShellSnapshot CaptureDesktopSnapshot();
}

public sealed record DesktopHookDiagnosticsSnapshot(
    HookLifecycleState State,
    HookFailureStage LastFailureStage,
    uint LastWin32Error,
    int LastComHResult,
    uint ProtocolVersion,
    bool DllAvailable,
    bool IsElevated,
    string ProcessArchitecture,
    string ExplorerArchitecture,
    string OsVersion,
    string MonitorTopology,
    ulong DefViewHwnd,
    ulong ListViewHwnd,
    string HostClassName,
    uint ExplorerPid,
    uint LastAppliedGeneration,
    uint AppliedHiddenCount,
    uint ParkedIconCount,
    bool ManagedAutoArrange,
    bool DropTargetProxyInstalled,
    bool FolderViewCached,
    bool OwnerWatchPipeFallback,
    bool LayoutEngineActive,
    uint SyncAckSeq);

/// <summary>
/// Single-ownership IPC bridge to the native x64 explorer.exe subclass DLL (FishZeta.Concertante.dll, Protocol v3).
/// Owns all communication with the native desktop hook: hidden fenced icon keys, automatic slot parking &
/// AutoArrange takeover, drop-point positioning, blank desktop double-click, right-drag fence creation,
/// in-process desktop layout snapshot capture/apply, cross-IL security descriptors, and structured diagnostics.
/// </summary>
public sealed unsafe class NativeDesktopShellHookClient : IDesktopShellViewProvider, IDisposable
{
    public const string SharedMemoryName = @"Local\FishZeta_DesktopIconFilter_v3";
    public const string EventSharedMemoryName = @"Local\FishZeta_DesktopEvent_v3";
    public const string SnapshotSharedMemoryName = @"Local\FishZeta_DesktopSnapshot_v3";
    public const string ReadyEventName = @"Local\FishZeta_DesktopIconFilter_Ready_v3";
    public const string DetachedEventName = @"Local\FishZeta_DesktopIconFilter_Detached_v3";
    public const string SnapshotDoneEventName = @"Local\FishZeta_DesktopSnapshot_Done_v3";

    public const int SharedMemoryCapacityBytes = 512 * 1024;
    public const int EventSharedMemoryCapacityBytes = 64 * 1024;
    public const int SnapshotSharedMemoryCapacityBytes = 256 * 1024;

    public const uint ProtocolMagic = 0x465A4446u; // 'FZDF'
    public const uint ProtocolVersion = 3u;

    public const uint FlagEnabled = 1u;
    public const uint FlagDoubleClickNotify = 2u;
    public const uint FlagRightDragCreateFence = 4u;

    public const uint DiagManagedAutoArrange = 1u;
    public const uint DiagDropTargetProxyInstalled = 2u;
    public const uint DiagFolderViewCached = 4u;
    public const uint DiagOwnerWatchPipeFallback = 8u;
    public const uint DiagLayoutEngineActive = 16u;

    public const uint SnapshotFlagAutoArrange = 1u;
    public const uint SnapshotFlagSnapToGrid = 2u;

    public const string DllFileName = "FishZeta.Concertante.dll";

    // FishZeta -> Explorer messages (Protocol v3)
    public const string AttachMessageName = "FishZeta.Concertante.Attach.v3";
    public const string SyncMessageName = "FishZeta.Concertante.Sync.v3";
    public const string DetachMessageName = "FishZeta.Concertante.Detach.v3";
    public const string ClearSelMessageName = "FishZeta.Concertante.ClearSel.v3";
    public const string SnapshotMessageName = "FishZeta.Concertante.Snapshot.v3";

    // Explorer -> FishZeta callback messages (Protocol v3)
    public const string DesktopDoubleClickMessageName = "FishZeta.Concertante.DesktopDoubleClick.v3";
    public const string RightDragUpdateMessageName = "FishZeta.Concertante.RightDragUpdate.v3";
    public const string RightDragCompleteMessageName = "FishZeta.Concertante.RightDragComplete.v3";
    public const string RightDragCancelMessageName = "FishZeta.Concertante.RightDragCancel.v3";

    private const string CrossIlSddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;OW)(A;;GA;;;IU)S:(ML;;NW;;;ME)";
    private const uint SddlRevision1 = 1u;
    private const long RepositionRetentionMs = 5000L;
    private const uint SnapshotWaitTimeoutMs = 2500u;
    private const uint DetachWaitTimeoutMs = 1500u;

    private static readonly int HeaderSize = Marshal.SizeOf<DesktopFilterSharedHeader>();
    private static readonly int EventHeaderSize = Marshal.SizeOf<DesktopEventSharedHeader>();
    private static readonly int SnapshotHeaderSize = Marshal.SizeOf<DesktopSnapshotSharedHeader>();
    private static readonly int SnapshotItemHeaderSize = Marshal.SizeOf<DesktopSnapshotItemRecordHeader>();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool InstallHookExDelegate(IntPtr defViewHwnd, ref FishZetaInstallDiagnostics outDiag);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool UninstallHookExDelegate(IntPtr defViewHwnd, uint waitTimeoutMs, [MarshalAs(UnmanagedType.Bool)] out bool confirmed);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool InstallHookLegacyDelegate(IntPtr defViewHwnd);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool UninstallHookLegacyDelegate(IntPtr defViewHwnd);

    private readonly ILogger<NativeDesktopShellHookClient> _logger;
    private readonly string _dllPath;
    private readonly uint _wmSync;
    private readonly uint _wmDetach;
    private readonly uint _wmSnapshot;
    private readonly uint _wmDesktopDoubleClick;
    private readonly uint _wmRightDragUpdate;
    private readonly uint _wmRightDragComplete;
    private readonly uint _wmRightDragCancel;
    private readonly Lock _syncLock = new();

    private CrossIlSharedMemory? _filterMmf;
    private CrossIlSharedMemory? _eventMmf;
    private CrossIlSharedMemory? _snapshotMmf;
    private HANDLE _snapshotDoneEvent = HANDLE.Null;
    private HwndMessageSink? _callbackSink;
    private IntPtr _moduleHandle;
    private InstallHookExDelegate? _installHookEx;
    private UninstallHookExDelegate? _uninstallHookEx;
    private InstallHookLegacyDelegate? _installHookLegacy;
    private UninstallHookLegacyDelegate? _uninstallHookLegacy;
    private IntPtr _attachedDefViewHwnd;
    private IntPtr _attachedListViewHwnd;
    private string _lastHostClassName = string.Empty;
    private uint _lastExplorerPid;
    private string _lastProcessArch = RuntimeInformation.ProcessArchitecture.ToString();
    private string _lastExplorerArch = "Unknown";

    private HookLifecycleState _lifecycleState = HookLifecycleState.Detached;
    private HookFailureStage _lastClientFailureStage = HookFailureStage.None;
    private uint _lastClientWin32Error;
    private int _lastClientHResult;

    private uint _generation;
    private uint _repositionSeq;
    private uint _snapshotSeq;
    private int _lastRepositionX;
    private int _lastRepositionY;
    private long _lastRepositionTick;
    private List<string>? _lastRepositionKeys;
    private bool _missingDllLogged;
    private bool _disposed;

    public bool IsHookDllAvailable => File.Exists(_dllPath);
    public bool IsAttached => _lifecycleState is HookLifecycleState.Attached or HookLifecycleState.Degraded;
    public HookLifecycleState LifecycleState => _lifecycleState;
    public string DllPath => _dllPath;

    public event Action<int, int>? DesktopDoubleClicked;
    public event Action<DesktopScreenRect>? RightDragUpdated;
    public event Action<DesktopScreenRect, IReadOnlyList<string>>? RightDragCompleted;
    public event Action? RightDragCancelled;

    public NativeDesktopShellHookClient(
        ILogger<NativeDesktopShellHookClient>? logger = null,
        string? customDllPath = null)
    {
        _logger = logger ?? NullLogger<NativeDesktopShellHookClient>.Instance;
        _dllPath = string.IsNullOrWhiteSpace(customDllPath)
            ? Path.Combine(AppContext.BaseDirectory, DllFileName)
            : customDllPath;
        _wmSync = PInvoke.RegisterWindowMessage(SyncMessageName);
        _wmDetach = PInvoke.RegisterWindowMessage(DetachMessageName);
        _wmSnapshot = PInvoke.RegisterWindowMessage(SnapshotMessageName);
        _wmDesktopDoubleClick = PInvoke.RegisterWindowMessage(DesktopDoubleClickMessageName);
        _wmRightDragUpdate = PInvoke.RegisterWindowMessage(RightDragUpdateMessageName);
        _wmRightDragComplete = PInvoke.RegisterWindowMessage(RightDragCompleteMessageName);
        _wmRightDragCancel = PInvoke.RegisterWindowMessage(RightDragCancelMessageName);
    }

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Initializes the message-only HWND callback sink on the calling UI thread and explicitly
    /// allows Explorer callback messages through UIPI so elevated FishZeta instances still receive events.
    /// </summary>
    public void EnsureCallbackSink()
    {
        if (_disposed || _callbackSink is not null)
            return;

        _callbackSink = new HwndMessageSink("FishZeta.ConcertanteCallbackSink", CallbackWndProc);
        var hwnd = new HWND(_callbackSink.Handle);
        AllowWindowMessageThroughUipi(hwnd, _wmDesktopDoubleClick);
        AllowWindowMessageThroughUipi(hwnd, _wmRightDragUpdate);
        AllowWindowMessageThroughUipi(hwnd, _wmRightDragComplete);
        AllowWindowMessageThroughUipi(hwnd, _wmRightDragCancel);
    }

    private static void AllowWindowMessageThroughUipi(HWND hwnd, uint message)
    {
        if (hwnd == HWND.Null || message == 0)
            return;

        var filter = new CHANGEFILTERSTRUCT { cbSize = (uint)sizeof(CHANGEFILTERSTRUCT) };
        PInvoke.ChangeWindowMessageFilterEx(hwnd, message, WINDOW_MESSAGE_FILTER_ACTION.MSGFLT_ALLOW, &filter);
    }

    public static string NormalizeFilterKey(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return string.Empty;

        var trimmed = rawPath.Trim();
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            trimmed = trimmed[4..];

        var normalized = DesktopCanvasService.NormalizeKey(trimmed);
        if (string.IsNullOrEmpty(normalized))
            return string.Empty;

        if (!SystemShellIcons.IsShellVirtualPath(normalized))
            normalized = normalized.Replace('/', '\\').TrimEnd('\\');

        return normalized.ToLowerInvariant();
    }

    internal static int WriteSharedBuffer(
        Span<byte> buffer,
        uint ownerPid,
        uint generation,
        bool enabled,
        IntPtr defViewHwnd,
        IntPtr listViewHwnd,
        IReadOnlyCollection<string> rawKeys,
        uint extraFlags = 0u,
        IntPtr callbackHwnd = default,
        uint repositionSeq = 0u,
        int repositionX = 0,
        int repositionY = 0,
        IReadOnlyCollection<string>? repositionRawKeys = null)
    {
        if (buffer.Length < HeaderSize)
            return 0;

        var oddGen = (generation & 1u) != 0 ? generation : unchecked(generation + 1u);
        var evenGen = unchecked(oddGen + 1u);
        var flags = (enabled ? FlagEnabled : 0u) | extraFlags;

        var header = new DesktopFilterSharedHeader
        {
            Magic = ProtocolMagic,
            Version = ProtocolVersion,
            OwnerPid = ownerPid,
            Generation = oddGen,
            Flags = flags,
            EntryCount = 0u,
            PayloadBytes = 0u,
            DefViewHwnd = unchecked((ulong)defViewHwnd.ToInt64()),
            ListViewHwnd = unchecked((ulong)listViewHwnd.ToInt64()),
            CallbackHwnd = unchecked((ulong)callbackHwnd.ToInt64()),
            RepositionSeq = repositionSeq,
            RepositionX = repositionX,
            RepositionY = repositionY,
            RepositionBytes = 0u
        };
        MemoryMarshal.Write(buffer, in header);
        Interlocked.MemoryBarrier();

        var payloadSpan = buffer[HeaderSize..];
        var offset = 0;
        var count = 0;

        if (enabled && rawKeys.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in rawKeys)
            {
                var key = NormalizeFilterKey(raw);
                if (string.IsNullOrEmpty(key) || !seen.Add(key))
                    continue;

                var byteCount = Encoding.Unicode.GetByteCount(key) + 2;
                if (offset + byteCount > payloadSpan.Length)
                    break;

                offset += Encoding.Unicode.GetBytes(key, payloadSpan[offset..]);
                payloadSpan[offset++] = 0;
                payloadSpan[offset++] = 0;
                count++;
            }
        }

        var repositionOffsetStart = offset;
        if (repositionSeq != 0u && repositionRawKeys is { Count: > 0 })
        {
            var seenRep = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in repositionRawKeys)
            {
                var key = NormalizeFilterKey(raw);
                if (string.IsNullOrEmpty(key) || !seenRep.Add(key))
                    continue;

                var byteCount = Encoding.Unicode.GetByteCount(key) + 2;
                if (offset + byteCount > payloadSpan.Length)
                    break;

                offset += Encoding.Unicode.GetBytes(key, payloadSpan[offset..]);
                payloadSpan[offset++] = 0;
                payloadSpan[offset++] = 0;
            }
        }

        header.EntryCount = (uint)count;
        header.PayloadBytes = (uint)repositionOffsetStart;
        header.RepositionBytes = (uint)(offset - repositionOffsetStart);
        MemoryMarshal.Write(buffer, in header);

        Interlocked.MemoryBarrier();
        header.Generation = evenGen;
        MemoryMarshal.Write(buffer, in header);
        return count;
    }

    internal static bool TryReadSharedBuffer(
        ReadOnlySpan<byte> buffer,
        out DesktopFilterSharedHeader header,
        out List<string> keys,
        out List<string> repositionKeys)
    {
        keys = [];
        repositionKeys = [];
        header = default;
        if (buffer.Length < HeaderSize)
            return false;

        header = MemoryMarshal.Read<DesktopFilterSharedHeader>(buffer);
        if (header.Magic != ProtocolMagic || header.Version != ProtocolVersion)
            return false;

        if ((header.Generation & 1u) != 0)
            return false;

        var maxPayload = (uint)(buffer.Length - HeaderSize);
        if (header.PayloadBytes > maxPayload || header.RepositionBytes > maxPayload - header.PayloadBytes)
            return false;

        if (header.EntryCount > 0 && header.PayloadBytes > 0)
            ReadNullSeparatedUtf16(buffer.Slice(HeaderSize, (int)header.PayloadBytes), keys);

        if (header.RepositionBytes > 0)
            ReadNullSeparatedUtf16(buffer.Slice(HeaderSize + (int)header.PayloadBytes, (int)header.RepositionBytes), repositionKeys);

        return true;
    }

    internal static bool TryReadSharedBuffer(
        ReadOnlySpan<byte> buffer,
        out DesktopFilterSharedHeader header,
        out List<string> keys)
        => TryReadSharedBuffer(buffer, out header, out keys, out _);

    internal static bool TryReadEventBuffer(
        ReadOnlySpan<byte> buffer,
        out DesktopEventSharedHeader header,
        out List<string> itemPaths)
    {
        itemPaths = [];
        header = default;
        if (buffer.Length < EventHeaderSize)
            return false;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var h1 = MemoryMarshal.Read<DesktopEventSharedHeader>(buffer);
            Interlocked.MemoryBarrier();
            if (h1.Magic != ProtocolMagic || h1.Version != ProtocolVersion)
                return false;
            if ((h1.Generation & 1u) != 0)
                continue;
            if (h1.PayloadBytes > (uint)(buffer.Length - EventHeaderSize))
                return false;

            var parsed = new List<string>((int)Math.Min(h1.EntryCount, 1024u));
            if (h1.EntryCount > 0 && h1.PayloadBytes > 0)
                ReadNullSeparatedUtf16(buffer.Slice(EventHeaderSize, (int)h1.PayloadBytes), parsed);

            Interlocked.MemoryBarrier();
            var h2 = MemoryMarshal.Read<DesktopEventSharedHeader>(buffer);
            if (h1.Generation == h2.Generation)
            {
                header = h1;
                itemPaths = parsed;
                return true;
            }
        }

        return false;
    }

    internal static int WriteSnapshotApplyBuffer(
        Span<byte> buffer,
        uint commandSeq,
        IReadOnlyDictionary<string, DesktopIconPos> positions)
    {
        if (buffer.Length < SnapshotHeaderSize)
            return 0;

        var payload = buffer[SnapshotHeaderSize..];
        var offset = 0;
        var written = 0;

        foreach (var (rawPath, pos) in positions)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            var pathBytes = Encoding.Unicode.GetByteCount(rawPath);
            var paddedPathBytes = (pathBytes + 3) & ~3;
            var recordBytes = SnapshotItemHeaderSize + paddedPathBytes;
            if (offset + recordBytes > payload.Length)
                break;

            var rec = new DesktopSnapshotItemRecordHeader
            {
                X = (int)Math.Round(pos.X),
                Y = (int)Math.Round(pos.Y),
                PathByteLength = (uint)pathBytes
            };
            MemoryMarshal.Write(payload[offset..], in rec);
            offset += SnapshotItemHeaderSize;
            Encoding.Unicode.GetBytes(rawPath, payload[offset..]);
            if (paddedPathBytes > pathBytes)
                payload.Slice(offset + pathBytes, paddedPathBytes - pathBytes).Clear();
            offset += paddedPathBytes;
            written++;
        }

        var header = new DesktopSnapshotSharedHeader
        {
            Magic = ProtocolMagic,
            Version = ProtocolVersion,
            CommandSeq = commandSeq,
            CommandKind = (uint)SnapshotCommandKind.Apply,
            ResultSeq = 0u,
            ResultHResult = 0,
            ResultFlags = 0u,
            AppliedCount = 0u,
            EntryCount = (uint)written,
            PayloadBytes = (uint)offset
        };
        MemoryMarshal.Write(buffer, in header);
        Interlocked.MemoryBarrier();
        return written;
    }

    internal static bool TryReadSnapshotCaptureBuffer(
        ReadOnlySpan<byte> buffer,
        uint expectedSeq,
        out DesktopSnapshotSharedHeader header,
        out Dictionary<string, DesktopIconPos> positions)
    {
        header = default;
        positions = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        if (buffer.Length < SnapshotHeaderSize)
            return false;

        Interlocked.MemoryBarrier();
        header = MemoryMarshal.Read<DesktopSnapshotSharedHeader>(buffer);
        if (header.Magic != ProtocolMagic
            || header.Version != ProtocolVersion
            || header.ResultSeq != expectedSeq
            || header.ResultHResult < 0)
        {
            return false;
        }

        var maxPayload = (uint)(buffer.Length - SnapshotHeaderSize);
        if (header.PayloadBytes > maxPayload)
            return false;

        var payload = buffer.Slice(SnapshotHeaderSize, (int)header.PayloadBytes);
        var offset = 0;
        for (uint i = 0; i < header.EntryCount; i++)
        {
            if (offset + SnapshotItemHeaderSize > payload.Length)
                break;

            var rec = MemoryMarshal.Read<DesktopSnapshotItemRecordHeader>(payload[offset..]);
            offset += SnapshotItemHeaderSize;

            var pathBytes = (int)rec.PathByteLength;
            var paddedPathBytes = (pathBytes + 3) & ~3;
            if (pathBytes < 0 || offset + paddedPathBytes > payload.Length)
                break;

            if (pathBytes >= 2)
            {
                var rawPath = Encoding.Unicode.GetString(payload.Slice(offset, pathBytes));
                var key = DesktopCanvasService.NormalizeKey(rawPath);
                if (!string.IsNullOrEmpty(key))
                    positions[key] = new DesktopIconPos { X = rec.X, Y = rec.Y };
            }

            offset += paddedPathBytes;
        }

        return true;
    }

    private static void ReadNullSeparatedUtf16(ReadOnlySpan<byte> bytes, List<string> target)
    {
        var u16 = MemoryMarshal.Cast<byte, char>(bytes);
        var start = 0;
        for (var i = 0; i < u16.Length; i++)
        {
            if (u16[i] == '\0')
            {
                if (i > start)
                    target.Add(new string(u16[start..i]));
                start = i + 1;
            }
        }
    }

    public DesktopHookDiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        lock (_syncLock)
        {
            return BuildDiagnosticsSnapshotLocked();
        }
    }

    public bool SyncHiddenDesktopItems(
        IEnumerable<string> fencedPaths,
        bool enabled,
        string? customUserDesktopDir = null,
        string? customPublicDesktopDir = null)
        => SyncDesktopState(
            fencedPaths,
            hideFencedIcons: enabled,
            notifyDoubleClick: false,
            enableRightDragCreateFence: false,
            reposition: null,
            customUserDesktopDir: customUserDesktopDir,
            customPublicDesktopDir: customPublicDesktopDir);

    public bool SyncDesktopState(
        IEnumerable<string> fencedPaths,
        bool hideFencedIcons,
        bool notifyDoubleClick,
        bool enableRightDragCreateFence,
        DesktopDropRepositionRequest? reposition = null,
        string? customUserDesktopDir = null,
        string? customPublicDesktopDir = null)
    {
        var needsHook = hideFencedIcons || notifyDoubleClick || enableRightDragCreateFence || reposition is not null;
        if (!needsHook)
        {
            DisableOrDetach();
            return false;
        }

        lock (_syncLock)
        {
            if (_disposed)
                return false;

            return SyncDesktopStateLocked(
                fencedPaths,
                hideFencedIcons,
                notifyDoubleClick,
                enableRightDragCreateFence,
                reposition,
                customUserDesktopDir,
                customPublicDesktopDir);
        }
    }

    private bool SyncDesktopStateLocked(
        IEnumerable<string> fencedPaths,
        bool hideFencedIcons,
        bool notifyDoubleClick,
        bool enableRightDragCreateFence,
        DesktopDropRepositionRequest? reposition,
        string? customUserDesktopDir,
        string? customPublicDesktopDir)
    {
        if (!IsHookDllAvailable)
        {
            RecordClientFaultLocked(HookFailureStage.LoadDll, 2u /* ERROR_FILE_NOT_FOUND */, 0);
            if (!_missingDllLogged)
            {
                _missingDllLogged = true;
                LogMessages.LogShellHookDllMissing(_logger, _dllPath);
            }
            return false;
        }

        var desktop = DesktopHostHelper.ResolveDesktopWindows();
        if (!desktop.IsValid)
        {
            var err = (uint)Marshal.GetLastWin32Error();
            RecordClientFaultLocked(HookFailureStage.FindDesktopWindow, err, 0);
            LogDiagnosticsLocked("ResolveDesktopWindows failed");
            return false;
        }

        _lastHostClassName = desktop.HostClassName;
        _lastExplorerPid = desktop.ExplorerPid;

        if (!VerifyArchitectureMatchLocked(desktop.ExplorerPid))
        {
            RecordClientFaultLocked(HookFailureStage.ArchitectureMismatch, 193u /* ERROR_BAD_EXE_FORMAT */, 0);
            LogDiagnosticsLocked("Process/Explorer architecture mismatch");
            return false;
        }

        var filteredKeys = hideFencedIcons
            ? FilterDesktopKeys(fencedPaths, customUserDesktopDir, customPublicDesktopDir)
            : [];

        uint extraFlags = 0u;
        if (notifyDoubleClick)
            extraFlags |= FlagDoubleClickNotify;
        if (enableRightDragCreateFence)
            extraFlags |= FlagRightDragCreateFence;

        var callbackHwnd = _callbackSink?.Handle ?? IntPtr.Zero;

        var needsAttach = !IsAttached
            || _attachedDefViewHwnd != desktop.DefViewHwnd
            || _attachedListViewHwnd != desktop.ListViewHwnd
            || !PInvoke.IsWindow(new HWND(_attachedDefViewHwnd));

        try
        {
            EnsureEventSharedMemoryAllocatedLocked();

            if (needsAttach && reposition is null)
                ClearRetainedReposition();

            var writtenCount = WriteSharedMemoryLocked(
                enabled: hideFencedIcons,
                extraFlags: extraFlags,
                defViewHwnd: desktop.DefViewHwnd,
                listViewHwnd: desktop.ListViewHwnd,
                callbackHwnd: callbackHwnd,
                keys: filteredKeys,
                reposition: reposition);

            if (needsAttach)
            {
                _lifecycleState = HookLifecycleState.Attaching;
                if (!EnsureNativeLibraryLoadedLocked())
                    return false;

                var installDiag = new FishZetaInstallDiagnostics
                {
                    StructSize = (uint)Marshal.SizeOf<FishZetaInstallDiagnostics>()
                };

                bool installed;
                if (_installHookEx is not null)
                    installed = _installHookEx(desktop.DefViewHwnd, ref installDiag);
                else if (_installHookLegacy is not null)
                    installed = _installHookLegacy(desktop.DefViewHwnd);
                else
                    installed = false;

                if (!installed)
                {
                    var stage = installDiag.FailureStage != 0
                        ? (HookFailureStage)installDiag.FailureStage
                        : HookFailureStage.SetWindowsHookEx;
                    RecordClientFaultLocked(stage, installDiag.Win32Error, 0);
                    LogDiagnosticsLocked($"Attach failed (TargetPid={installDiag.TargetPid}, TargetTid={installDiag.TargetThreadId})");
                    return false;
                }

                _attachedDefViewHwnd = desktop.DefViewHwnd;
                _attachedListViewHwnd = desktop.ListViewHwnd;
                RefreshStateFromNativeDiagnosticsLocked();
                LogMessages.LogShellHookAttached(
                    _logger,
                    _dllPath,
                    writtenCount,
                    _lifecycleState.ToString(),
                    desktop.HostClassName,
                    desktop.ExplorerPid);
                return true;
            }

            if (_wmSync != 0)
            {
                if (!PInvoke.PostMessage(new HWND(desktop.DefViewHwnd), _wmSync, default, default))
                {
                    var err = (uint)Marshal.GetLastWin32Error();
                    RecordClientFaultLocked(HookFailureStage.FindDesktopWindow, err, 0);
                    LogDiagnosticsLocked("PostMessage(Sync) failed");
                    return false;
                }
            }

            RefreshStateFromNativeDiagnosticsLocked();
            return true;
        }
        catch (Exception ex)
        {
            RecordClientFaultLocked(HookFailureStage.OpenSharedMemory, (uint)Marshal.GetLastWin32Error(), ex.HResult);
            LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(SyncDesktopState));
            return false;
        }
    }

    public DesktopShellSnapshot CaptureDesktopSnapshot()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return new DesktopShellSnapshot(
                    IsAvailable: false,
                    Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase),
                    AutoArrange: false,
                    SnapToGrid: false);
            }

            var attachedTemporarily = false;
            if (!IsAttached)
            {
                if (!TryAttachPassiveForSnapshotLocked())
                {
                    return new DesktopShellSnapshot(
                        IsAvailable: false,
                        Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase),
                        AutoArrange: false,
                        SnapToGrid: false);
                }
                attachedTemporarily = true;
            }

            try
            {
                if (!EnsureSnapshotChannelLocked())
                {
                    return new DesktopShellSnapshot(
                        IsAvailable: false,
                        Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase),
                        AutoArrange: false,
                        SnapToGrid: false);
                }

                var seq = NextSnapshotSeqLocked();
                var header = new DesktopSnapshotSharedHeader
                {
                    Magic = ProtocolMagic,
                    Version = ProtocolVersion,
                    CommandSeq = seq,
                    CommandKind = (uint)SnapshotCommandKind.Capture,
                    ResultSeq = 0u,
                    ResultHResult = 0,
                    ResultFlags = 0u,
                    AppliedCount = 0u,
                    EntryCount = 0u,
                    PayloadBytes = 0u
                };
                MemoryMarshal.Write(_snapshotMmf!.AsSpan(), in header);
                Interlocked.MemoryBarrier();
                PInvoke.ResetEvent(_snapshotDoneEvent);

                if (_wmSnapshot == 0 || !PInvoke.PostMessage(new HWND(_attachedDefViewHwnd), _wmSnapshot, default, default))
                {
                    LogMessages.LogShellHookDiagnosticFailure(_logger, "SnapshotCapture.PostMessage", BuildDiagnosticsSnapshotLocked().ToString());
                    return new DesktopShellSnapshot(false, new(StringComparer.OrdinalIgnoreCase), false, false);
                }

                var waitRes = PInvoke.WaitForSingleObject(_snapshotDoneEvent, SnapshotWaitTimeoutMs);
                if (waitRes != WAIT_EVENT.WAIT_OBJECT_0)
                {
                    RecordClientFaultLocked(HookFailureStage.SnapshotCommand, 1460u /* ERROR_TIMEOUT */, 0);
                    LogDiagnosticsLocked("SnapshotCapture timed out waiting for explorer.exe");
                    return new DesktopShellSnapshot(false, new(StringComparer.OrdinalIgnoreCase), false, false);
                }

                if (!TryReadSnapshotCaptureBuffer(_snapshotMmf.AsReadOnlySpan(), seq, out var resultHeader, out var positions))
                {
                    RecordClientFaultLocked(HookFailureStage.SnapshotCommand, 0, resultHeader.ResultHResult);
                    LogDiagnosticsLocked($"SnapshotCapture failed (HR=0x{resultHeader.ResultHResult:X8})");
                    return new DesktopShellSnapshot(false, new(StringComparer.OrdinalIgnoreCase), false, false);
                }

                return new DesktopShellSnapshot(
                    IsAvailable: true,
                    Positions: positions,
                    AutoArrange: (resultHeader.ResultFlags & SnapshotFlagAutoArrange) != 0,
                    SnapToGrid: (resultHeader.ResultFlags & SnapshotFlagSnapToGrid) != 0);
            }
            finally
            {
                if (attachedTemporarily)
                    DisableOrDetachLocked();
            }
        }
    }

    public Dictionary<string, DesktopIconPos> CapturePositions()
        => CaptureDesktopSnapshot().Positions;

    public int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions)
    {
        if (positions.Count == 0)
            return 0;

        lock (_syncLock)
        {
            if (_disposed)
                return 0;

            var attachedTemporarily = false;
            if (!IsAttached)
            {
                if (!TryAttachPassiveForSnapshotLocked())
                    return 0;
                attachedTemporarily = true;
            }

            try
            {
                if (!EnsureSnapshotChannelLocked())
                    return 0;

                var seq = NextSnapshotSeqLocked();
                var written = WriteSnapshotApplyBuffer(_snapshotMmf!.AsSpan(), seq, positions);
                if (written == 0)
                    return 0;

                PInvoke.ResetEvent(_snapshotDoneEvent);
                if (_wmSnapshot == 0 || !PInvoke.PostMessage(new HWND(_attachedDefViewHwnd), _wmSnapshot, default, default))
                {
                    LogDiagnosticsLocked("SnapshotApply.PostMessage failed");
                    return 0;
                }

                var waitRes = PInvoke.WaitForSingleObject(_snapshotDoneEvent, SnapshotWaitTimeoutMs);
                if (waitRes != WAIT_EVENT.WAIT_OBJECT_0)
                {
                    RecordClientFaultLocked(HookFailureStage.SnapshotCommand, 1460u, 0);
                    LogDiagnosticsLocked("SnapshotApply timed out waiting for explorer.exe");
                    return 0;
                }

                Interlocked.MemoryBarrier();
                var resultHeader = MemoryMarshal.Read<DesktopSnapshotSharedHeader>(_snapshotMmf.AsReadOnlySpan());
                if (resultHeader.ResultSeq != seq || resultHeader.ResultHResult < 0)
                {
                    RecordClientFaultLocked(HookFailureStage.SnapshotCommand, 0, resultHeader.ResultHResult);
                    LogDiagnosticsLocked($"SnapshotApply failed (HR=0x{resultHeader.ResultHResult:X8})");
                    return 0;
                }

                return (int)resultHeader.AppliedCount;
            }
            finally
            {
                if (attachedTemporarily)
                    DisableOrDetachLocked();
            }
        }
    }

    public void DisableOrDetach()
    {
        lock (_syncLock)
        {
            DisableOrDetachLocked();
        }
    }

    private void DisableOrDetachLocked()
    {
        try
        {
            ClearRetainedReposition();

            if (_filterMmf is not null)
            {
                WriteSharedMemoryLocked(
                    enabled: false,
                    extraFlags: 0u,
                    defViewHwnd: _attachedDefViewHwnd,
                    listViewHwnd: IntPtr.Zero,
                    callbackHwnd: IntPtr.Zero,
                    keys: [],
                    reposition: null);
            }

            if (_attachedDefViewHwnd != IntPtr.Zero)
            {
                _lifecycleState = HookLifecycleState.Detaching;
                var detached = false;
                var confirmed = false;

                if (_uninstallHookEx is not null)
                {
                    try { detached = _uninstallHookEx(_attachedDefViewHwnd, DetachWaitTimeoutMs, out confirmed); }
                    catch { /* fall back to PostMessage */ }
                }
                else if (_uninstallHookLegacy is not null)
                {
                    try { detached = _uninstallHookLegacy(_attachedDefViewHwnd); }
                    catch { /* fall back to PostMessage */ }
                }

                if (!detached && _wmDetach != 0 && PInvoke.IsWindow(new HWND(_attachedDefViewHwnd)))
                    PInvoke.PostMessage(new HWND(_attachedDefViewHwnd), _wmDetach, default, default);

                if (detached && !confirmed && PInvoke.IsWindow(new HWND(_attachedDefViewHwnd)))
                {
                    _lastClientFailureStage = HookFailureStage.DetachTimeout;
                    LogMessages.LogShellHookDetachTimeout(_logger, _attachedDefViewHwnd.ToInt64());
                }

                _attachedDefViewHwnd = IntPtr.Zero;
                _attachedListViewHwnd = IntPtr.Zero;
                _lifecycleState = HookLifecycleState.Detached;
                LogMessages.LogShellHookDetached(_logger, confirmed);
            }
            else if (_lifecycleState != HookLifecycleState.Faulted)
            {
                _lifecycleState = HookLifecycleState.Detached;
            }
        }
        catch (Exception ex)
        {
            LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(DisableOrDetach));
        }
    }

    private bool TryAttachPassiveForSnapshotLocked()
        => SyncDesktopStateLocked(
            fencedPaths: [],
            hideFencedIcons: false,
            notifyDoubleClick: false,
            enableRightDragCreateFence: false,
            reposition: null,
            customUserDesktopDir: null,
            customPublicDesktopDir: null);

    private uint NextSnapshotSeqLocked()
    {
        _snapshotSeq = unchecked(_snapshotSeq + 1u);
        if (_snapshotSeq == 0u)
            _snapshotSeq = 1u;
        return _snapshotSeq;
    }

    private bool VerifyArchitectureMatchLocked(uint explorerPid)
    {
        var (currentMachine, nativeMachine) = QueryProcessMachine(PInvoke.GetCurrentProcess());
        var effectiveSelf = currentMachine != IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN ? currentMachine : nativeMachine;
        _lastProcessArch = FormatMachine(effectiveSelf);

        if (explorerPid == 0)
        {
            _lastExplorerArch = "Unknown";
            return true;
        }

        var hExplorer = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, explorerPid);
        if (hExplorer.IsNull)
        {
            // Cannot query (policy/security); do not block attachment blindly.
            _lastExplorerArch = "Unreadable";
            return true;
        }

        try
        {
            var (expMachine, expNative) = QueryProcessMachine(hExplorer);
            var effectiveExplorer = expMachine != IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN ? expMachine : expNative;
            _lastExplorerArch = FormatMachine(effectiveExplorer);

            if (effectiveSelf != IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN
                && effectiveExplorer != IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN
                && effectiveSelf != effectiveExplorer)
            {
                return false;
            }
            return true;
        }
        finally
        {
            PInvoke.CloseHandle(hExplorer);
        }
    }

    private static (IMAGE_FILE_MACHINE ProcessMachine, IMAGE_FILE_MACHINE NativeMachine) QueryProcessMachine(HANDLE hProcess)
    {
        IMAGE_FILE_MACHINE procMachine = IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN;
        IMAGE_FILE_MACHINE nativeMachine = IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN;
        if (PInvoke.IsWow64Process2(hProcess, &procMachine, &nativeMachine))
            return (procMachine, nativeMachine);
        return (IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN, IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN);
    }

    private static string FormatMachine(IMAGE_FILE_MACHINE machine) => machine switch
    {
        IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_AMD64 => "x64",
        IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_ARM64 => "ARM64",
        IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_I386 => "x86",
        IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_UNKNOWN => "Unknown",
        _ => $"0x{(ushort)machine:X4}"
    };

    private void RefreshStateFromNativeDiagnosticsLocked()
    {
        if (TryReadNativeDiagHeaderLocked(out var diag))
        {
            _lifecycleState = Enum.IsDefined((HookLifecycleState)diag.HookState)
                ? (HookLifecycleState)diag.HookState
                : HookLifecycleState.Attached;
            if (_lifecycleState == HookLifecycleState.Degraded || diag.LastFailureStage != 0)
            {
                LogDiagnosticsLocked($"Native hook reported state={_lifecycleState}");
            }
        }
        else
        {
            _lifecycleState = HookLifecycleState.Attached;
        }
    }

    private bool TryReadNativeDiagHeaderLocked(out DesktopEventSharedHeader header)
    {
        header = default;
        if (_eventMmf is null || _disposed)
            return false;

        Interlocked.MemoryBarrier();
        header = MemoryMarshal.Read<DesktopEventSharedHeader>(_eventMmf.AsReadOnlySpan());
        return header.Magic == ProtocolMagic && header.Version == ProtocolVersion;
    }

    private void RecordClientFaultLocked(HookFailureStage stage, uint win32Err, int hr)
    {
        _lifecycleState = HookLifecycleState.Faulted;
        _lastClientFailureStage = stage;
        _lastClientWin32Error = win32Err;
        _lastClientHResult = hr;
    }

    private void LogDiagnosticsLocked(string context)
    {
        var snap = BuildDiagnosticsSnapshotLocked();
        LogMessages.LogShellHookDiagnosticFailure(
            _logger,
            context,
            $"State={snap.State};Stage={snap.LastFailureStage};Win32={snap.LastWin32Error};HR=0x{snap.LastComHResult:X8};OS={snap.OsVersion};Elevated={snap.IsElevated};Arch={snap.ProcessArchitecture}/{snap.ExplorerArchitecture};DefView=0x{snap.DefViewHwnd:X};ListView=0x{snap.ListViewHwnd:X};Host={snap.HostClassName};ExplorerPid={snap.ExplorerPid};DPI={snap.MonitorTopology}");
    }

    private DesktopHookDiagnosticsSnapshot BuildDiagnosticsSnapshotLocked()
    {
        var hasNative = TryReadNativeDiagHeaderLocked(out var native);
        var state = _lifecycleState;
        var failureStage = hasNative && native.LastFailureStage != 0
            ? (HookFailureStage)native.LastFailureStage
            : _lastClientFailureStage;
        var win32Err = hasNative && native.LastWin32Error != 0
            ? native.LastWin32Error
            : _lastClientWin32Error;
        var hr = hasNative && native.LastComHResult != 0
            ? native.LastComHResult
            : _lastClientHResult;

        return new DesktopHookDiagnosticsSnapshot(
            State: state,
            LastFailureStage: failureStage,
            LastWin32Error: win32Err,
            LastComHResult: hr,
            ProtocolVersion: ProtocolVersion,
            DllAvailable: IsHookDllAvailable,
            IsElevated: IsCurrentProcessElevated(),
            ProcessArchitecture: _lastProcessArch,
            ExplorerArchitecture: _lastExplorerArch,
            OsVersion: Environment.OSVersion.VersionString,
            MonitorTopology: MonitorHelper.GetMonitorTopologySignature(),
            DefViewHwnd: hasNative && native.AttachedDefViewHwnd != 0
                ? native.AttachedDefViewHwnd
                : unchecked((ulong)_attachedDefViewHwnd.ToInt64()),
            ListViewHwnd: hasNative && native.AttachedListViewHwnd != 0
                ? native.AttachedListViewHwnd
                : unchecked((ulong)_attachedListViewHwnd.ToInt64()),
            HostClassName: _lastHostClassName,
            ExplorerPid: hasNative && native.ExplorerPid != 0 ? native.ExplorerPid : _lastExplorerPid,
            LastAppliedGeneration: hasNative ? native.LastAppliedGeneration : 0u,
            AppliedHiddenCount: hasNative ? native.AppliedHiddenCount : 0u,
            ParkedIconCount: hasNative ? native.ParkedIconCount : 0u,
            ManagedAutoArrange: hasNative && (native.DiagFlags & DiagManagedAutoArrange) != 0,
            DropTargetProxyInstalled: hasNative && (native.DiagFlags & DiagDropTargetProxyInstalled) != 0,
            FolderViewCached: hasNative && (native.DiagFlags & DiagFolderViewCached) != 0,
            OwnerWatchPipeFallback: hasNative && (native.DiagFlags & DiagOwnerWatchPipeFallback) != 0,
            LayoutEngineActive: hasNative && (native.DiagFlags & DiagLayoutEngineActive) != 0,
            SyncAckSeq: hasNative ? native.SyncAckSeq : 0u);
    }

    private IntPtr CallbackWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        var uMsg = unchecked((uint)msg);
        if (uMsg == 0 || _disposed)
            return IntPtr.Zero;

        if (uMsg == _wmDesktopDoubleClick)
        {
            handled = true;
            var screenX = unchecked((int)wParam.ToInt64());
            var screenY = unchecked((int)lParam.ToInt64());
            DesktopDoubleClicked?.Invoke(screenX, screenY);
            return IntPtr.Zero;
        }

        if (uMsg == _wmRightDragUpdate)
        {
            handled = true;
            if (TryReadEventSharedMemory(out var header, out _))
            {
                RightDragUpdated?.Invoke(new DesktopScreenRect(
                    header.RectLeft,
                    header.RectTop,
                    header.RectRight,
                    header.RectBottom));
            }
            return IntPtr.Zero;
        }

        if (uMsg == _wmRightDragComplete)
        {
            handled = true;
            if (TryReadEventSharedMemory(out var header, out var paths))
            {
                RightDragCompleted?.Invoke(
                    new DesktopScreenRect(header.RectLeft, header.RectTop, header.RectRight, header.RectBottom),
                    paths);
            }
            return IntPtr.Zero;
        }

        if (uMsg == _wmRightDragCancel)
        {
            handled = true;
            RightDragCancelled?.Invoke();
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void EnsureEventSharedMemoryAllocatedLocked()
    {
        _eventMmf ??= CrossIlSharedMemory.CreateOrOpen(EventSharedMemoryName, EventSharedMemoryCapacityBytes);
    }

    private bool EnsureSnapshotChannelLocked()
    {
        try
        {
            _snapshotMmf ??= CrossIlSharedMemory.CreateOrOpen(SnapshotSharedMemoryName, SnapshotSharedMemoryCapacityBytes);
            if (_snapshotDoneEvent == HANDLE.Null)
                _snapshotDoneEvent = CreateCrossIlManualResetEvent(SnapshotDoneEventName);
            return _snapshotDoneEvent != HANDLE.Null;
        }
        catch (Exception ex)
        {
            RecordClientFaultLocked(HookFailureStage.SnapshotCommand, (uint)Marshal.GetLastWin32Error(), ex.HResult);
            LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(EnsureSnapshotChannelLocked));
            return false;
        }
    }

    private bool TryReadEventSharedMemory(out DesktopEventSharedHeader header, out List<string> itemPaths)
    {
        header = default;
        itemPaths = [];

        lock (_syncLock)
        {
            if (_eventMmf is null || _disposed)
                return false;

            try
            {
                return TryReadEventBuffer(_eventMmf.AsReadOnlySpan(), out header, out itemPaths);
            }
            catch (Exception ex)
            {
                LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(TryReadEventSharedMemory));
                return false;
            }
        }
    }

    private static List<string> FilterDesktopKeys(
        IEnumerable<string> fencedPaths,
        string? customUserDesktopDir,
        string? customPublicDesktopDir)
    {
        var userDesktop = DesktopPathHelper.NormalizeDir(customUserDesktopDir
            ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var publicDesktop = DesktopPathHelper.NormalizeDir(customPublicDesktopDir
            ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in fencedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var key = DesktopCanvasService.NormalizeKey(raw);
            if (string.IsNullOrEmpty(key))
                continue;

            var isVirtual = SystemShellIcons.IsShellVirtualPath(key);
            var isDesktopChild = false;
            if (!isVirtual)
            {
                var parent = DesktopPathHelper.NormalizeDir(Path.GetDirectoryName(key));
                isDesktopChild = !string.IsNullOrEmpty(parent)
                                 && ((!string.IsNullOrEmpty(userDesktop) && parent.Equals(userDesktop, StringComparison.OrdinalIgnoreCase))
                                     || (!string.IsNullOrEmpty(publicDesktop) && parent.Equals(publicDesktop, StringComparison.OrdinalIgnoreCase)));
            }

            if ((isVirtual || isDesktopChild) && seen.Add(key))
                result.Add(key);
        }

        return result;
    }

    private int WriteSharedMemoryLocked(
        bool enabled,
        uint extraFlags,
        IntPtr defViewHwnd,
        IntPtr listViewHwnd,
        IntPtr callbackHwnd,
        IReadOnlyCollection<string> keys,
        DesktopDropRepositionRequest? reposition)
    {
        _filterMmf ??= CrossIlSharedMemory.CreateOrOpen(SharedMemoryName, SharedMemoryCapacityBytes);

        var nowTick = Environment.TickCount64;
        if (reposition is { RawKeys.Count: > 0 } rep)
        {
            _repositionSeq = unchecked(_repositionSeq + 1u);
            if (_repositionSeq == 0u)
                _repositionSeq = 1u;
            _lastRepositionX = rep.ScreenX;
            _lastRepositionY = rep.ScreenY;
            _lastRepositionKeys = rep.RawKeys.ToList();
            _lastRepositionTick = nowTick;
        }
        else if (_lastRepositionKeys is not null && (nowTick - _lastRepositionTick) > RepositionRetentionMs)
        {
            _lastRepositionKeys = null;
        }

        var repSeq = _lastRepositionKeys is not null ? _repositionSeq : 0u;
        var repX = _lastRepositionKeys is not null ? _lastRepositionX : 0;
        var repY = _lastRepositionKeys is not null ? _lastRepositionY : 0;
        IReadOnlyCollection<string>? repKeys = _lastRepositionKeys;

        var nextOddGen = unchecked(_generation + 1u);
        var count = WriteSharedBuffer(
            _filterMmf.AsSpan(),
            unchecked((uint)Environment.ProcessId),
            nextOddGen,
            enabled,
            defViewHwnd,
            listViewHwnd,
            keys,
            extraFlags: extraFlags,
            callbackHwnd: callbackHwnd,
            repositionSeq: repSeq,
            repositionX: repX,
            repositionY: repY,
            repositionRawKeys: repKeys);
        _generation = unchecked(nextOddGen + 1u);
        return count;
    }

    private void ClearRetainedReposition()
    {
        _repositionSeq = 0u;
        _lastRepositionX = 0;
        _lastRepositionY = 0;
        _lastRepositionTick = 0L;
        _lastRepositionKeys = null;
    }

    private bool EnsureNativeLibraryLoadedLocked()
    {
        if (_moduleHandle != IntPtr.Zero && (_installHookEx is not null || _installHookLegacy is not null))
            return true;

        try
        {
            _moduleHandle = NativeLibrary.Load(_dllPath);
        }
        catch (Exception ex)
        {
            RecordClientFaultLocked(HookFailureStage.LoadDll, (uint)Marshal.GetLastWin32Error(), ex.HResult);
            LogMessages.LogShellHookOperationFailed(_logger, ex, $"LoadLibrary({_dllPath})");
            return false;
        }

        if (NativeLibrary.TryGetExport(_moduleHandle, "FishZetaHook_InstallEx", out var installExAddr))
            _installHookEx = Marshal.GetDelegateForFunctionPointer<InstallHookExDelegate>(installExAddr);
        if (NativeLibrary.TryGetExport(_moduleHandle, "FishZetaHook_UninstallEx", out var uninstallExAddr))
            _uninstallHookEx = Marshal.GetDelegateForFunctionPointer<UninstallHookExDelegate>(uninstallExAddr);
        if (NativeLibrary.TryGetExport(_moduleHandle, "FishZetaHook_Install", out var installAddr))
            _installHookLegacy = Marshal.GetDelegateForFunctionPointer<InstallHookLegacyDelegate>(installAddr);
        if (NativeLibrary.TryGetExport(_moduleHandle, "FishZetaHook_Uninstall", out var uninstallAddr))
            _uninstallHookLegacy = Marshal.GetDelegateForFunctionPointer<UninstallHookLegacyDelegate>(uninstallAddr);

        if (_installHookEx is null && _installHookLegacy is null)
        {
            NativeLibrary.Free(_moduleHandle);
            _moduleHandle = IntPtr.Zero;
            RecordClientFaultLocked(HookFailureStage.LoadDll, 127u /* ERROR_PROC_NOT_FOUND */, 0);
            LogDiagnosticsLocked("Missing FishZetaHook_Install export");
            return false;
        }

        return true;
    }

    private static HANDLE CreateCrossIlManualResetEvent(string eventName)
    {
        var hasSd = PInvoke.ConvertStringSecurityDescriptorToSecurityDescriptor(CrossIlSddl, SddlRevision1, out var sd, out _);
        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = (uint)sizeof(SECURITY_ATTRIBUTES),
                lpSecurityDescriptor = sd.Value,
                bInheritHandle = false
            };

            fixed (char* pName = eventName)
            {
                return PInvoke.CreateEvent(hasSd ? &sa : null, true, false, new PCWSTR(pName));
            }
        }
        finally
        {
            if (hasSd && sd.Value != null)
                PInvoke.LocalFree(new HLOCAL(sd.Value));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        DisableOrDetach();

        lock (_syncLock)
        {
            _disposed = true;
            _callbackSink?.Dispose();
            _callbackSink = null;
            if (_snapshotDoneEvent != HANDLE.Null)
            {
                PInvoke.CloseHandle(_snapshotDoneEvent);
                _snapshotDoneEvent = HANDLE.Null;
            }
            _snapshotMmf?.Dispose();
            _snapshotMmf = null;
            _eventMmf?.Dispose();
            _eventMmf = null;
            _filterMmf?.Dispose();
            _filterMmf = null;
            _installHookEx = null;
            _uninstallHookEx = null;
            _installHookLegacy = null;
            _uninstallHookLegacy = null;
            if (_moduleHandle != IntPtr.Zero)
            {
                NativeLibrary.Free(_moduleHandle);
                _moduleHandle = IntPtr.Zero;
            }
        }
    }

    private sealed class CrossIlSharedMemory : IDisposable
    {
        private HANDLE _mappingHandle;
        private MEMORY_MAPPED_VIEW_ADDRESS _view;
        private readonly int _capacity;

        private CrossIlSharedMemory(HANDLE mappingHandle, MEMORY_MAPPED_VIEW_ADDRESS view, int capacity)
        {
            _mappingHandle = mappingHandle;
            _view = view;
            _capacity = capacity;
        }

        public static CrossIlSharedMemory CreateOrOpen(string name, int capacityBytes)
        {
            var hasSd = PInvoke.ConvertStringSecurityDescriptorToSecurityDescriptor(CrossIlSddl, SddlRevision1, out var sd, out _);
            try
            {
                var sa = new SECURITY_ATTRIBUTES
                {
                    nLength = (uint)sizeof(SECURITY_ATTRIBUTES),
                    lpSecurityDescriptor = sd.Value,
                    bInheritHandle = false
                };

                HANDLE hMap;
                fixed (char* pName = name)
                {
                    hMap = PInvoke.CreateFileMapping(
                        new HANDLE(new IntPtr(-1)),
                        hasSd ? &sa : null,
                        PAGE_PROTECTION_FLAGS.PAGE_READWRITE,
                        0u,
                        (uint)capacityBytes,
                        new PCWSTR(pName));
                }

                if (hMap.IsNull)
                    throw new IOException($"CreateFileMapping failed for '{name}' (Win32={Marshal.GetLastWin32Error()}).");

                var view = PInvoke.MapViewOfFile(hMap, FILE_MAP.FILE_MAP_ALL_ACCESS, 0u, 0u, (nuint)capacityBytes);
                if (view.Value == null)
                {
                    var err = Marshal.GetLastWin32Error();
                    PInvoke.CloseHandle(hMap);
                    throw new IOException($"MapViewOfFile failed for '{name}' (Win32={err}).");
                }

                return new CrossIlSharedMemory(hMap, view, capacityBytes);
            }
            finally
            {
                if (hasSd && sd.Value != null)
                    PInvoke.LocalFree(new HLOCAL(sd.Value));
            }
        }

        public Span<byte> AsSpan() => new(_view.Value, _capacity);
        public ReadOnlySpan<byte> AsReadOnlySpan() => new(_view.Value, _capacity);

        public void Dispose()
        {
            if (_view.Value != null)
            {
                PInvoke.UnmapViewOfFile(_view);
                _view = default;
            }
            if (!_mappingHandle.IsNull)
            {
                PInvoke.CloseHandle(_mappingHandle);
                _mappingHandle = HANDLE.Null;
            }
        }
    }
}
