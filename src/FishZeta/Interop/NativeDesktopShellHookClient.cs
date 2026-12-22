using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using FishZeta.Concertante.Laboratories;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace FishZeta.Interop;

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

/// <summary>
/// IPC client for the native x64 explorer.exe subclass DLL (FishZeta.Concertante.dll).
/// Publishes fenced desktop item keys, feature flags, and drop-point reposition requests into
/// lock-free seqlocked shared memory, and receives native Explorer callbacks (blank desktop
/// double-click and right-drag fence creation) over a lightweight message-only HWND sink.
/// When FishZeta.Concertante.dll is not present, all operations gracefully degrade to a no-op.
/// </summary>
public sealed class NativeDesktopShellHookClient : IDisposable
{
    public const string SharedMemoryName = @"Local\FishZeta_DesktopIconFilter_v1";
    public const string EventSharedMemoryName = @"Local\FishZeta_DesktopEvent_v1";
    public const string ReadyEventName = @"Local\FishZeta_DesktopIconFilter_Ready_v1";
    public const int SharedMemoryCapacityBytes = 512 * 1024;
    public const int EventSharedMemoryCapacityBytes = 64 * 1024;
    public const uint ProtocolMagic = 0x465A4446u; // 'FZDF'
    public const uint ProtocolVersion = 2u;
    public const uint FlagEnabled = 1u;
    public const uint FlagDoubleClickNotify = 2u;
    public const uint FlagRightDragCreateFence = 4u;
    public const uint FlagLabFencesLayout = FencesLayoutLab.FlagLabFencesLayout;
    public const string DllFileName = "FishZeta.Concertante.dll";

    // FishZeta -> Explorer messages
    public const string AttachMessageName = "FishZeta.Concertante.Attach";
    public const string SyncMessageName = "FishZeta.Concertante.Sync";
    public const string DetachMessageName = "FishZeta.Concertante.Detach";
    public const string ClearSelMessageName = "FishZeta.Concertante.ClearSel";

    // Explorer -> FishZeta callback messages
    public const string DesktopDoubleClickMessageName = "FishZeta.Concertante.DesktopDoubleClick";
    public const string RightDragUpdateMessageName = "FishZeta.Concertante.RightDragUpdate";
    public const string RightDragCompleteMessageName = "FishZeta.Concertante.RightDragComplete";
    public const string RightDragCancelMessageName = "FishZeta.Concertante.RightDragCancel";

    private static readonly int HeaderSize = Marshal.SizeOf<DesktopFilterSharedHeader>();
    private static readonly int EventHeaderSize = Marshal.SizeOf<DesktopEventSharedHeader>();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool InstallHookDelegate(IntPtr defViewHwnd);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool UninstallHookDelegate(IntPtr defViewHwnd);

    private readonly ILogger<NativeDesktopShellHookClient> _logger;
    private readonly string _dllPath;
    private readonly uint _wmSync;
    private readonly uint _wmDetach;
    private readonly uint _wmDesktopDoubleClick;
    private readonly uint _wmRightDragUpdate;
    private readonly uint _wmRightDragComplete;
    private readonly uint _wmRightDragCancel;
    private readonly Lock _syncLock = new();

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private MemoryMappedFile? _eventMmf;
    private MemoryMappedViewAccessor? _eventAccessor;
    private HwndMessageSink? _callbackSink;
    private IntPtr _moduleHandle;
    private InstallHookDelegate? _installHook;
    private UninstallHookDelegate? _uninstallHook;
    private IntPtr _attachedDefViewHwnd;
    private const long RepositionRetentionMs = 5000L;

    private uint _generation;
    private uint _repositionSeq;
    private int _lastRepositionX;
    private int _lastRepositionY;
    private long _lastRepositionTick;
    private List<string>? _lastRepositionKeys;
    private bool _missingDllLogged;
    private bool _disposed;

    public bool IsHookDllAvailable => File.Exists(_dllPath);
    public bool IsAttached { get; private set; }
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
        _wmDesktopDoubleClick = PInvoke.RegisterWindowMessage(DesktopDoubleClickMessageName);
        _wmRightDragUpdate = PInvoke.RegisterWindowMessage(RightDragUpdateMessageName);
        _wmRightDragComplete = PInvoke.RegisterWindowMessage(RightDragCompleteMessageName);
        _wmRightDragCancel = PInvoke.RegisterWindowMessage(RightDragCancelMessageName);
    }

    /// <summary>
    /// Initializes the message-only HWND callback sink on the calling UI thread so Explorer can
    /// post desktop double-click and right-drag notifications directly to FishZeta.
    /// </summary>
    public void EnsureCallbackSink()
    {
        if (_disposed || _callbackSink is not null)
            return;

        _callbackSink = new HwndMessageSink("FishZeta.ConcertanteCallbackSink", CallbackWndProc);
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

        // Mark generation odd during write so concurrent readers retry cleanly.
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

                var byteCount = Encoding.Unicode.GetByteCount(key) + 2; // null terminator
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
        string? customPublicDesktopDir = null,
        bool enableLabFencesLayout = false)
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

            if (!IsHookDllAvailable)
            {
                if (!_missingDllLogged)
                {
                    _missingDllLogged = true;
                    LogMessages.LogShellHookDllMissing(_logger, _dllPath);
                }
                return false;
            }

            var defView = DesktopHostHelper.FindDesktopDefView();
            var listView = DesktopHostHelper.FindDesktopListViewFromDefView(defView);
            if (defView == IntPtr.Zero || listView == IntPtr.Zero)
                return false;

            var filteredKeys = hideFencedIcons
                ? FilterDesktopKeys(fencedPaths, customUserDesktopDir, customPublicDesktopDir)
                : [];

            var extraFlags = FencesLayoutLab.BuildProtocolFlags(hideFencedIcons, enableLabFencesLayout);
            if (notifyDoubleClick)
                extraFlags |= FlagDoubleClickNotify;
            if (enableRightDragCreateFence)
                extraFlags |= FlagRightDragCreateFence;

            var callbackHwnd = _callbackSink?.Handle ?? IntPtr.Zero;

            var needsAttach = !IsAttached
                || _attachedDefViewHwnd != defView
                || !PInvoke.IsWindow(new HWND(_attachedDefViewHwnd));

            try
            {
                EnsureEventSharedMemoryAllocated();

                if (needsAttach && reposition is null)
                    ClearRetainedReposition();

                var writtenCount = WriteSharedMemory(
                    enabled: hideFencedIcons,
                    extraFlags: extraFlags,
                    defViewHwnd: defView,
                    listViewHwnd: listView,
                    callbackHwnd: callbackHwnd,
                    keys: filteredKeys,
                    reposition: reposition);

                if (needsAttach)
                {
                    if (!EnsureNativeLibraryLoaded())
                        return false;

                    if (_installHook is null || !_installHook(defView))
                        return false;

                    _attachedDefViewHwnd = defView;
                    IsAttached = true;
                    LogMessages.LogShellHookAttached(_logger, _dllPath, writtenCount);
                    return true;
                }

                if (_wmSync != 0)
                    PInvoke.PostMessage(new HWND(defView), _wmSync, default, default);

                return true;
            }
            catch (Exception ex)
            {
                LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(SyncDesktopState));
                return false;
            }
        }
    }

    public void DisableOrDetach()
    {
        lock (_syncLock)
        {
            try
            {
                ClearRetainedReposition();

                if (_accessor is not null)
                {
                    WriteSharedMemory(
                        enabled: false,
                        extraFlags: 0u,
                        defViewHwnd: _attachedDefViewHwnd,
                        listViewHwnd: IntPtr.Zero,
                        callbackHwnd: IntPtr.Zero,
                        keys: [],
                        reposition: null);
                }

                if (IsAttached && _attachedDefViewHwnd != IntPtr.Zero)
                {
                    var detached = false;
                    if (_uninstallHook is not null)
                    {
                        try { detached = _uninstallHook(_attachedDefViewHwnd); }
                        catch { /* fall back to PostMessage */ }
                    }

                    if (!detached && _wmDetach != 0)
                        PInvoke.PostMessage(new HWND(_attachedDefViewHwnd), _wmDetach, default, default);

                    _attachedDefViewHwnd = IntPtr.Zero;
                    IsAttached = false;
                    LogMessages.LogShellHookDetached(_logger);
                }
            }
            catch (Exception ex)
            {
                LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(DisableOrDetach));
            }
        }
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

    private void EnsureEventSharedMemoryAllocated()
    {
        if (_eventMmf is not null)
            return;

        _eventMmf = MemoryMappedFile.CreateOrOpen(
            EventSharedMemoryName,
            EventSharedMemoryCapacityBytes,
            MemoryMappedFileAccess.ReadWrite);
        _eventAccessor = _eventMmf.CreateViewAccessor(0, EventSharedMemoryCapacityBytes, MemoryMappedFileAccess.ReadWrite);
    }

    private unsafe bool TryReadEventSharedMemory(out DesktopEventSharedHeader header, out List<string> itemPaths)
    {
        header = default;
        itemPaths = [];

        var accessor = _eventAccessor;
        if (accessor is null || _disposed)
            return false;

        byte* ptr = null;
        try
        {
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            var span = new ReadOnlySpan<byte>(ptr, EventSharedMemoryCapacityBytes);
            return TryReadEventBuffer(span, out header, out itemPaths);
        }
        catch (Exception ex)
        {
            LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(TryReadEventSharedMemory));
            return false;
        }
        finally
        {
            if (ptr != null)
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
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

    private unsafe int WriteSharedMemory(
        bool enabled,
        uint extraFlags,
        IntPtr defViewHwnd,
        IntPtr listViewHwnd,
        IntPtr callbackHwnd,
        IReadOnlyCollection<string> keys,
        DesktopDropRepositionRequest? reposition)
    {
        if (_mmf is null)
        {
            _mmf = MemoryMappedFile.CreateOrOpen(
                SharedMemoryName,
                SharedMemoryCapacityBytes,
                MemoryMappedFileAccess.ReadWrite);
            _accessor = _mmf.CreateViewAccessor(0, SharedMemoryCapacityBytes, MemoryMappedFileAccess.ReadWrite);
        }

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

        // Preserve the last reposition sequence & payload briefly across rapid follow-up syncs
        // (e.g. FileSystemWatcher) so an unread drop request is never overwritten before Explorer reads it.
        // Explorer deduplicates strictly on RepositionSeq != g_lastRepositionSeq.
        var repSeq = _lastRepositionKeys is not null ? _repositionSeq : 0u;
        var repX = _lastRepositionKeys is not null ? _lastRepositionX : 0;
        var repY = _lastRepositionKeys is not null ? _lastRepositionY : 0;
        IReadOnlyCollection<string>? repKeys = _lastRepositionKeys;

        byte* ptr = null;
        try
        {
            _accessor!.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            var span = new Span<byte>(ptr, SharedMemoryCapacityBytes);
            var nextOddGen = unchecked(_generation + 1u);
            var count = WriteSharedBuffer(
                span,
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
        finally
        {
            if (ptr != null)
                _accessor!.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private void ClearRetainedReposition()
    {
        _repositionSeq = 0u;
        _lastRepositionX = 0;
        _lastRepositionY = 0;
        _lastRepositionTick = 0L;
        _lastRepositionKeys = null;
    }

    private bool EnsureNativeLibraryLoaded()
    {
        if (_moduleHandle != IntPtr.Zero && _installHook is not null)
            return true;

        if (!NativeLibrary.TryLoad(_dllPath, out var handle))
            return false;

        if (!NativeLibrary.TryGetExport(handle, "FishZetaHook_Install", out var installAddr))
        {
            NativeLibrary.Free(handle);
            return false;
        }

        UninstallHookDelegate? uninstall = null;
        if (NativeLibrary.TryGetExport(handle, "FishZetaHook_Uninstall", out var uninstallAddr))
            uninstall = Marshal.GetDelegateForFunctionPointer<UninstallHookDelegate>(uninstallAddr);

        _moduleHandle = handle;
        _installHook = Marshal.GetDelegateForFunctionPointer<InstallHookDelegate>(installAddr);
        _uninstallHook = uninstall;
        return true;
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
            _eventAccessor?.Dispose();
            _eventAccessor = null;
            _eventMmf?.Dispose();
            _eventMmf = null;
            _accessor?.Dispose();
            _accessor = null;
            _mmf?.Dispose();
            _mmf = null;
            _installHook = null;
            _uninstallHook = null;
            if (_moduleHandle != IntPtr.Zero)
            {
                NativeLibrary.Free(_moduleHandle);
                _moduleHandle = IntPtr.Zero;
            }
        }
    }
}
