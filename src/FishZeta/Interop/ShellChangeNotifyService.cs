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
    private readonly string _userDesktopDir;
    private readonly string _publicDesktopDir;
    private HwndSource? _hwndSource;
    private uint _registrationId;
    private int _pendingInvalidateAll;
    private int _pendingIncludeRecycleBin;
    private bool _disposed;

    public ShellChangeNotifyService(
        IMessenger? messenger = null,
        ILogger<ShellChangeNotifyService>? logger = null)
    {
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? NullLogger<ShellChangeNotifyService>.Instance;
        _userDesktopDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        _publicDesktopDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        _debounceTimer = new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        if (_disposed || _hwndSource is not null)
            return;

        var parameters = new HwndSourceParameters("FishZeta.ShellNotifySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        var entry = new SHChangeNotifyEntry
        {
            pidl = null,
            fRecursive = false
        };

        const int events = (int)(SHCNE_ID.SHCNE_ASSOCCHANGED
            | SHCNE_ID.SHCNE_UPDATEIMAGE
            | SHCNE_ID.SHCNE_UPDATEITEM
            | SHCNE_ID.SHCNE_DELETE
            | SHCNE_ID.SHCNE_RMDIR);

        _registrationId = PInvoke.SHChangeNotifyRegister(
            new HWND(_hwndSource.Handle),
            SHCNRF_SOURCE.SHCNRF_ShellLevel | SHCNRF_SOURCE.SHCNRF_NewDelivery,
            events,
            WmShellNotify,
            1,
            in entry);

        if (_registrationId != 0)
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

        // Ignore filesystem item events outside Desktop / virtual Shell items
        if (!isAssocChanged && !isImageUpdate && !string.IsNullOrEmpty(path) && !IsRelevantPath(path))
            return;

        if (_logger.IsEnabled(LogLevel.Debug))
            LogMessages.LogShellChangeNotifyReceived(_logger, eventId, path);

        if (isAssocChanged || isImageUpdate)
            Interlocked.Exchange(ref _pendingInvalidateAll, 1);
        else
            Interlocked.Exchange(ref _pendingIncludeRecycleBin, 1);

        if (!_disposed)
        {
            try { _debounceTimer.Change(300, Timeout.Infinite); } catch { }
        }
    }

    private bool IsRelevantPath(string path)
    {
        if (SystemShellIcons.IsShellVirtualPath(path) || path.StartsWith("::", StringComparison.Ordinal))
            return true;

        var dir = System.IO.Path.GetDirectoryName(path);
        var normalizedDir = NormalizeDir(dir);
        if (string.IsNullOrEmpty(normalizedDir))
            return false;

        return (!string.IsNullOrEmpty(_userDesktopDir) && normalizedDir.Equals(_userDesktopDir, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(_publicDesktopDir) && normalizedDir.Equals(_publicDesktopDir, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeDir(string? dir)
        => string.IsNullOrWhiteSpace(dir) ? string.Empty : dir.Trim().TrimEnd('\\', '/');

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

        if (_registrationId != 0)
        {
            try { PInvoke.SHChangeNotifyDeregister(_registrationId); } catch { }
            _registrationId = 0;
        }

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
