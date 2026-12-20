using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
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
}

/// <summary>
/// IPC client for the optional native x64 explorer.exe subclass DLL (FishZeta.Concertante.dll).
/// Publishes fenced desktop item keys into lock-free seqlocked shared memory so the native
/// desktop SysListView32 can suppress drawing and interaction for fenced items without altering
/// any file attributes on disk or replacing the Windows 11 desktop view.
/// When FishZeta.Concertante.dll is not present, all operations gracefully degrade to a no-op.
/// </summary>
public sealed class NativeDesktopShellHookClient : IDisposable
{
    public const string SharedMemoryName = @"Local\FishZeta_DesktopIconFilter_v1";
    public const string ReadyEventName = @"Local\FishZeta_DesktopIconFilter_Ready_v1";
    public const int SharedMemoryCapacityBytes = 512 * 1024;
    public const uint ProtocolMagic = 0x465A4446u; // 'FZDF'
    public const uint ProtocolVersion = 1u;
    public const uint FlagEnabled = 1u;
    public const string DllFileName = "FishZeta.Concertante.dll";

    public const string AttachMessageName = "FishZeta.Concertante.Attach";
    public const string SyncMessageName = "FishZeta.Concertante.Sync";
    public const string DetachMessageName = "FishZeta.Concertante.Detach";

    private static readonly int HeaderSize = Marshal.SizeOf<DesktopFilterSharedHeader>();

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
    private readonly Lock _syncLock = new();

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private IntPtr _moduleHandle;
    private InstallHookDelegate? _installHook;
    private UninstallHookDelegate? _uninstallHook;
    private IntPtr _attachedDefViewHwnd;
    private uint _generation;
    private bool _missingDllLogged;
    private bool _disposed;

    public bool IsHookDllAvailable => File.Exists(_dllPath);
    public bool IsAttached { get; private set; }
    public string DllPath => _dllPath;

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
    }

    public static string NormalizeFilterKey(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return string.Empty;

        var normalized = DesktopCanvasService.NormalizeKey(rawPath);
        if (string.IsNullOrEmpty(normalized))
            return string.Empty;

        return normalized.ToLowerInvariant();
    }

    internal static int WriteSharedBuffer(
        Span<byte> buffer,
        uint ownerPid,
        uint generation,
        bool enabled,
        IntPtr defViewHwnd,
        IntPtr listViewHwnd,
        IReadOnlyCollection<string> rawKeys)
    {
        if (buffer.Length < HeaderSize)
            return 0;

        // Mark generation odd during write so concurrent readers retry cleanly.
        var oddGen = (generation & 1u) != 0 ? generation : unchecked(generation + 1u);
        var evenGen = unchecked(oddGen + 1u);

        var header = new DesktopFilterSharedHeader
        {
            Magic = ProtocolMagic,
            Version = ProtocolVersion,
            OwnerPid = ownerPid,
            Generation = oddGen,
            Flags = enabled ? FlagEnabled : 0u,
            EntryCount = 0u,
            PayloadBytes = 0u,
            DefViewHwnd = unchecked((ulong)defViewHwnd.ToInt64()),
            ListViewHwnd = unchecked((ulong)listViewHwnd.ToInt64())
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

        header.EntryCount = (uint)count;
        header.PayloadBytes = (uint)offset;
        MemoryMarshal.Write(buffer, in header);

        Interlocked.MemoryBarrier();
        header.Generation = evenGen;
        MemoryMarshal.Write(buffer, in header);
        return count;
    }

    internal static bool TryReadSharedBuffer(
        ReadOnlySpan<byte> buffer,
        out DesktopFilterSharedHeader header,
        out List<string> keys)
    {
        keys = [];
        header = default;
        if (buffer.Length < HeaderSize)
            return false;

        header = MemoryMarshal.Read<DesktopFilterSharedHeader>(buffer);
        if (header.Magic != ProtocolMagic || header.Version != ProtocolVersion)
            return false;

        if ((header.Generation & 1u) != 0)
            return false;

        if (header.PayloadBytes > (uint)(buffer.Length - HeaderSize))
            return false;

        if (header.EntryCount == 0 || header.PayloadBytes == 0)
            return true;

        var payload = buffer.Slice(HeaderSize, (int)header.PayloadBytes);
        var u16 = MemoryMarshal.Cast<byte, char>(payload);
        var start = 0;
        for (var i = 0; i < u16.Length; i++)
        {
            if (u16[i] == '\0')
            {
                if (i > start)
                    keys.Add(new string(u16[start..i]));
                start = i + 1;
            }
        }

        return true;
    }

    public bool SyncHiddenDesktopItems(
        IEnumerable<string> fencedPaths,
        bool enabled,
        string? customUserDesktopDir = null,
        string? customPublicDesktopDir = null)
    {
        if (!enabled)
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
            var listView = DesktopHostHelper.FindDesktopListView();
            if (defView == IntPtr.Zero || listView == IntPtr.Zero)
                return false;

            var filteredKeys = FilterDesktopKeys(fencedPaths, customUserDesktopDir, customPublicDesktopDir);

            try
            {
                var writtenCount = WriteSharedMemory(
                    enabled: true,
                    defViewHwnd: defView,
                    listViewHwnd: listView,
                    keys: filteredKeys);

                if (!IsAttached || _attachedDefViewHwnd != defView)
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
                LogMessages.LogShellHookOperationFailed(_logger, ex, nameof(SyncHiddenDesktopItems));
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
                if (_accessor is not null)
                {
                    WriteSharedMemory(
                        enabled: false,
                        defViewHwnd: _attachedDefViewHwnd,
                        listViewHwnd: IntPtr.Zero,
                        keys: []);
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
        IntPtr defViewHwnd,
        IntPtr listViewHwnd,
        IReadOnlyCollection<string> keys)
    {
        if (_mmf is null)
        {
            _mmf = MemoryMappedFile.CreateOrOpen(
                SharedMemoryName,
                SharedMemoryCapacityBytes,
                MemoryMappedFileAccess.ReadWrite);
            _accessor = _mmf.CreateViewAccessor(0, SharedMemoryCapacityBytes, MemoryMappedFileAccess.ReadWrite);
        }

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
                keys);
            _generation = unchecked(nextOddGen + 1u);
            return count;
        }
        finally
        {
            if (ptr != null)
                _accessor!.SafeMemoryMappedViewHandle.ReleasePointer();
        }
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
