using System.Windows.Interop;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;

namespace FishZeta.Interop;

public sealed unsafe class ShellChangeNotifyService : IDisposable
{
    private const uint WmShellNotify = 0x0400 + 0x5A1;

    private readonly IMessenger _messenger;
    private readonly ILogger<ShellChangeNotifyService> _logger;
    private readonly System.Threading.Timer _debounceTimer;
    private readonly List<string> _desktopDirs;
    private HwndMessageSink? _sink;
    private uint _globalRegId;
    private uint _desktopRegId;
    private int _pendingInvalidateAll;
    private int _pendingIncludeRecycleBin;
    private volatile bool _disposed;

    public ShellChangeNotifyService(
        IMessenger? messenger = null,
        ILogger<ShellChangeNotifyService>? logger = null)
    {
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? NullLogger<ShellChangeNotifyService>.Instance;
        _desktopDirs = DesktopPathHelper.GetDesktopDirectories();
        _debounceTimer = new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        if (_disposed || _sink is not null)
            return;

        var sink = new HwndMessageSink("FishZeta.ShellNotifySink", WndProc);
        var hwnd = new HWND(sink.Handle);

        // 1) Global registration ONLY for lightweight association / shell image list updates
        var globalEntry = new SHChangeNotifyEntry
        {
            pidl = null,
            fRecursive = false
        };
        const int globalEvents = (int)(SHCNE_ID.SHCNE_ASSOCCHANGED | SHCNE_ID.SHCNE_UPDATEIMAGE);
        _globalRegId = PInvoke.SHChangeNotifyRegister(
            hwnd,
            SHCNRF_SOURCE.SHCNRF_ShellLevel | SHCNRF_SOURCE.SHCNRF_NewDelivery,
            globalEvents,
            WmShellNotify,
            1,
            in globalEntry);

        // 2) Scoped registration ONLY for Desktop folders and Recycle Bin (avoids OS-wide file delete/update flood)
        var pidls = new List<IntPtr>(4);
        try
        {
            foreach (var dir in _desktopDirs)
            {
                if (PInvoke.SHParseDisplayName(dir, null, out var pidl, 0).Succeeded && pidl != null)
                    pidls.Add((IntPtr)pidl);
            }

            if (PInvoke.SHParseDisplayName("::{645FF040-5081-101B-9F08-00AA002F954E}", null, out var rbPidl, 0).Succeeded && rbPidl != null)
                pidls.Add((IntPtr)rbPidl);

            if (pidls.Count > 0)
            {
                Span<SHChangeNotifyEntry> entries = stackalloc SHChangeNotifyEntry[pidls.Count];
                for (var i = 0; i < pidls.Count; i++)
                {
                    entries[i] = new SHChangeNotifyEntry
                    {
                        pidl = (ITEMIDLIST*)pidls[i],
                        fRecursive = false
                    };
                }

                const int itemEvents = (int)(SHCNE_ID.SHCNE_UPDATEITEM | SHCNE_ID.SHCNE_DELETE | SHCNE_ID.SHCNE_RMDIR);
                fixed (SHChangeNotifyEntry* pEntries = entries)
                {
                    _desktopRegId = PInvoke.SHChangeNotifyRegister(
                        hwnd,
                        SHCNRF_SOURCE.SHCNRF_ShellLevel | SHCNRF_SOURCE.SHCNRF_InterruptLevel | SHCNRF_SOURCE.SHCNRF_NewDelivery,
                        itemEvents,
                        WmShellNotify,
                        entries.Length,
                        in *pEntries);
                }
            }
        }
        finally
        {
            foreach (var p in pidls)
                PInvoke.CoTaskMemFree((void*)p);
        }

        if (_globalRegId == 0 && _desktopRegId == 0)
        {
            sink.Dispose();
            return;
        }

        _sink = sink;
        LogMessages.LogShellChangeNotifyRegistered(_logger);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == WmShellNotify)
        {
            handled = true;
            ProcessShellNotification(wParam, lParam);
        }
        return IntPtr.Zero;
    }

    private void ProcessShellNotification(IntPtr wParam, IntPtr lParam)
    {
        ITEMIDLIST** ppidl = null;
        int lEvent = 0;
        var hLock = PInvoke.SHChangeNotification_Lock(
            new HANDLE(wParam),
            unchecked((uint)lParam.ToInt64()),
            &ppidl,
            &lEvent);

        if (hLock == HANDLE.Null)
            return;

        string path = string.Empty;
        try
        {
            if (ppidl != null && ppidl[0] != null)
            {
                Span<char> buf = stackalloc char[512];
                if (PInvoke.SHGetPathFromIDList(in *ppidl[0], buf))
                {
                    var idx = buf.IndexOf('\0');
                    path = (idx >= 0 ? buf[..idx] : buf).ToString();
                }
            }
        }
        finally
        {
            PInvoke.SHChangeNotification_Unlock(hLock);
        }

        var eventId = unchecked((uint)lEvent);
        var isAssocChanged = (eventId & (uint)SHCNE_ID.SHCNE_ASSOCCHANGED) != 0;
        var isImageUpdate = (eventId & (uint)SHCNE_ID.SHCNE_UPDATEIMAGE) != 0;
        var isItemOrDelete = (eventId & (uint)(SHCNE_ID.SHCNE_UPDATEITEM | SHCNE_ID.SHCNE_DELETE | SHCNE_ID.SHCNE_RMDIR)) != 0;

        if (!isAssocChanged && !isImageUpdate && !isItemOrDelete)
            return;

        var isDesktopFile = !string.IsNullOrEmpty(path) && DesktopPathHelper.IsDirectChildOfAny(path, _desktopDirs);
        var isVirtualOrRecycleBin = string.IsNullOrEmpty(path)
                                    || SystemShellIcons.IsShellVirtualPath(path)
                                    || path.StartsWith("::", StringComparison.Ordinal);

        if (!isAssocChanged && !isImageUpdate && !isDesktopFile && !isVirtualOrRecycleBin)
            return;

        if (_logger.IsEnabled(LogLevel.Debug))
            LogMessages.LogShellChangeNotifyReceived(_logger, eventId, path);

        if (isAssocChanged || isImageUpdate || isDesktopFile)
            Interlocked.Exchange(ref _pendingInvalidateAll, 1);
        else
            Interlocked.Exchange(ref _pendingIncludeRecycleBin, 1);

        if (!_disposed)
        {
            try { _debounceTimer.Change(300, Timeout.Infinite); } catch { }
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        if (_disposed)
            return;

        var invalidateAll = Interlocked.Exchange(ref _pendingInvalidateAll, 0) != 0;
        var includeRecycleBin = Interlocked.Exchange(ref _pendingIncludeRecycleBin, 0) != 0;

        if (invalidateAll)
            _messenger.Send(new ShellIconsChangedMessage(IncludeRecycleBin: false));
        else if (includeRecycleBin)
            _messenger.Send(new ShellIconsChangedMessage(IncludeRecycleBin: true));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _debounceTimer.Dispose();

        if (_desktopRegId != 0)
        {
            try { PInvoke.SHChangeNotifyDeregister(_desktopRegId); } catch { }
            _desktopRegId = 0;
        }

        if (_globalRegId != 0)
        {
            try { PInvoke.SHChangeNotifyDeregister(_globalRegId); } catch { }
            _globalRegId = 0;
        }

        if (_sink is not null)
        {
            _sink.Dispose();
            _sink = null;
        }
    }
}
