using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using FishZeta.Models;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;

namespace FishZeta.Interop;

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

/// <summary>
/// Captures and restores native Windows Desktop icon (X, Y) coordinates via the
/// official Shell COM IFolderView interface (zero polling, zero cross-process memory).
/// </summary>
public sealed unsafe class ShellDesktopPositionService : IDesktopShellViewProvider
{
    private static readonly Guid ClsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SidTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    private readonly ILogger<ShellDesktopPositionService> _logger;

    public ShellDesktopPositionService(ILogger<ShellDesktopPositionService>? logger = null)
    {
        _logger = logger ?? NullLogger<ShellDesktopPositionService>.Instance;
    }

    public Dictionary<string, DesktopIconPos> CapturePositions()
        => CaptureDesktopSnapshot().Positions;

    public DesktopShellSnapshot CaptureDesktopSnapshot()
        => RunOnSta(CaptureDesktopSnapshotCore)
           ?? new DesktopShellSnapshot(
               IsAvailable: false,
               Positions: new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase),
               AutoArrange: false,
               SnapToGrid: false);

    private DesktopShellSnapshot CaptureDesktopSnapshotCore()
    {
        var result = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        var autoArrange = false;
        var snapToGrid = false;
        var comObjects = new List<object>(6);

        try
        {
            if (!TryGetDesktopFolderView(out var folderView, out var desktopFolder, comObjects)
                || folderView is null
                || desktopFolder is null)
            {
                LogMessages.LogShellFolderViewUnavailable(_logger, nameof(CapturePositions));
                return new DesktopShellSnapshot(IsAvailable: false, result, autoArrange, snapToGrid);
            }

            if (folderView is IFolderView2 folderView2)
            {
                try
                {
                    folderView2.GetCurrentFolderFlags(out var currentFlags);
                    var flags = (FOLDERFLAGS)currentFlags;
                    autoArrange = (flags & FOLDERFLAGS.FWF_AUTOARRANGE) != 0;
                    snapToGrid = (flags & FOLDERFLAGS.FWF_SNAPTOGRID) != 0;
                }
                catch (Exception ex)
                {
                    LogMessages.LogDesktopShellWarning(_logger, ex, "GetCurrentFolderFlags(Capture)");
                }
            }

            folderView.ItemCount(_SVGIO.SVGIO_ALLVIEW, out var count);
            for (var i = 0; i < count; i++)
            {
                ITEMIDLIST* pidl = null;
                try
                {
                    folderView.Item(i, &pidl);
                    if (pidl == null)
                        continue;

                    if (!TryGetNormalizedItemKey(desktopFolder, pidl, out var key))
                        continue;

                    System.Drawing.Point pt = default;
                    folderView.GetItemPosition(pidl, &pt);
                    result[key] = new DesktopIconPos { X = pt.X, Y = pt.Y };
                }
                catch (Exception ex)
                {
                    LogMessages.LogDesktopShellWarning(_logger, ex, "CaptureItemPosition");
                }
                finally
                {
                    if (pidl != null)
                        PInvoke.CoTaskMemFree(pidl);
                }
            }

            return new DesktopShellSnapshot(IsAvailable: true, result, autoArrange, snapToGrid);
        }
        catch (Exception ex)
        {
            LogMessages.LogShellPositionCaptureFailed(_logger, ex);
            return new DesktopShellSnapshot(IsAvailable: false, result, autoArrange, snapToGrid);
        }
        finally
        {
            ReleaseComObjects(comObjects);
        }
    }

    public int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions)
    {
        if (positions.Count == 0)
            return 0;

        return RunOnSta(() => ApplyPositionsCore(positions));
    }

    private int ApplyPositionsCore(IReadOnlyDictionary<string, DesktopIconPos> positions)
    {
        var comObjects = new List<object>(6);
        var matchedPidls = new List<IntPtr>(positions.Count);
        var matchedPts = new List<System.Drawing.Point>(positions.Count);
        IFolderView2? folderView2 = null;
        var disabledSnapToGrid = false;

        try
        {
            if (!TryGetDesktopFolderView(out var folderView, out var desktopFolder, comObjects)
                || folderView is null
                || desktopFolder is null)
            {
                LogMessages.LogShellFolderViewUnavailable(_logger, nameof(ApplyPositions));
                return 0;
            }

            folderView.ItemCount(_SVGIO.SVGIO_ALLVIEW, out var count);
            for (var i = 0; i < count; i++)
            {
                ITEMIDLIST* pidl = null;
                var keepPidl = false;
                try
                {
                    folderView.Item(i, &pidl);
                    if (pidl == null)
                        continue;

                    if (TryGetNormalizedItemKey(desktopFolder, pidl, out var key)
                        && positions.TryGetValue(key, out var pos))
                    {
                        matchedPidls.Add((IntPtr)pidl);
                        matchedPts.Add(new System.Drawing.Point((int)Math.Round(pos.X), (int)Math.Round(pos.Y)));
                        keepPidl = true;
                    }
                }
                catch (Exception ex)
                {
                    LogMessages.LogDesktopShellWarning(_logger, ex, "ApplyMatchItem");
                }
                finally
                {
                    if (pidl != null && !keepPidl)
                        PInvoke.CoTaskMemFree(pidl);
                }
            }

            if (matchedPidls.Count == 0)
                return 0;

            // Temporarily suspend SnapToGrid while repositioning so icons swapping occupied grid slots
            // do not collide and get displaced into neighboring cells by Explorer.
            folderView2 = folderView as IFolderView2;
            if (folderView2 is not null)
            {
                try
                {
                    folderView2.GetCurrentFolderFlags(out var currentFlags);
                    var flags = (FOLDERFLAGS)currentFlags;
                    if ((flags & FOLDERFLAGS.FWF_SNAPTOGRID) != 0 && (flags & FOLDERFLAGS.FWF_AUTOARRANGE) == 0)
                    {
                        folderView2.SetCurrentFolderFlags((uint)FOLDERFLAGS.FWF_SNAPTOGRID, 0);
                        disabledSnapToGrid = true;
                    }
                }
                catch (Exception ex)
                {
                    LogMessages.LogDesktopShellWarning(_logger, ex, "SuspendSnapToGrid");
                }
            }

            var pidlArray = matchedPidls.ToArray();
            var ptArray = matchedPts.ToArray();

            fixed (IntPtr* pPidls = pidlArray)
            fixed (System.Drawing.Point* pPts = ptArray)
            {
                folderView.SelectAndPositionItems(
                    (uint)pidlArray.Length,
                    (ITEMIDLIST**)pPidls,
                    pPts,
                    (uint)_SVSIF.SVSI_POSITIONITEM);
            }

            return pidlArray.Length;
        }
        catch (Exception ex)
        {
            LogMessages.LogShellPositionApplyFailed(_logger, ex);
            return 0;
        }
        finally
        {
            if (disabledSnapToGrid && folderView2 is not null)
            {
                try
                {
                    folderView2.SetCurrentFolderFlags((uint)FOLDERFLAGS.FWF_SNAPTOGRID, (uint)FOLDERFLAGS.FWF_SNAPTOGRID);
                }
                catch (Exception ex)
                {
                    LogMessages.LogDesktopShellWarning(_logger, ex, "RestoreSnapToGrid");
                }
            }

            foreach (var p in matchedPidls)
            {
                if (p != IntPtr.Zero)
                    PInvoke.CoTaskMemFree((void*)p);
            }

            ReleaseComObjects(comObjects);
        }
    }

    private static bool TryGetDesktopFolderView(
        out IFolderView? folderView,
        out IShellFolder? desktopFolder,
        List<object> comObjects)
    {
        folderView = null;
        desktopFolder = null;

        var shellWindowsType = Type.GetTypeFromCLSID(ClsidShellWindows);
        if (shellWindowsType is null)
            return false;

        var shellWindowsObj = Activator.CreateInstance(shellWindowsType);
        if (shellWindowsObj is null)
            return false;
        comObjects.Add(shellWindowsObj);

        if (shellWindowsObj is not IShellWindows shellWindows)
            return false;

        object emptyLoc = null!;
        var desktopDisp = shellWindows.FindWindowSW(
            in emptyLoc,
            in emptyLoc,
            ShellWindowTypeConstants.SWC_DESKTOP,
            out _,
            ShellWindowFindWindowOptions.SWFO_NEEDDISPATCH);

        if (desktopDisp is null)
            return false;
        comObjects.Add(desktopDisp);

        if (desktopDisp is not Windows.Win32.System.Com.IServiceProvider serviceProvider)
            return false;

        var sidBrowser = SidTopLevelBrowser;
        var iidBrowser = typeof(IShellBrowser).GUID;
        serviceProvider.QueryService(&sidBrowser, &iidBrowser, out var browserPtr);
        var browserObj = WrapAndReleaseUnknown(browserPtr, comObjects);
        if (browserObj is not IShellBrowser shellBrowser)
            return false;

        shellBrowser.QueryActiveShellView(out var shellView);
        if (shellView is null)
            return false;
        comObjects.Add(shellView);

        if (shellView is not IFolderView fv)
            return false;

        var iidFolder = typeof(IShellFolder).GUID;
        fv.GetFolder(&iidFolder, out var folderPtr);
        var folderObj = WrapAndReleaseUnknown(folderPtr, comObjects);
        if (folderObj is not IShellFolder sf)
            return false;

        folderView = fv;
        desktopFolder = sf;
        return true;
    }

    private static object? WrapAndReleaseUnknown(void* ptr, List<object> comObjects)
    {
        if (ptr == null)
            return null;

        try
        {
            var obj = Marshal.GetObjectForIUnknown((IntPtr)ptr);
            comObjects.Add(obj);
            return obj;
        }
        finally
        {
            Marshal.Release((IntPtr)ptr);
        }
    }

    private static bool TryGetNormalizedItemKey(IShellFolder desktopFolder, ITEMIDLIST* childPidl, out string key)
    {
        key = string.Empty;
        STRRET strret = default;
        desktopFolder.GetDisplayNameOf(childPidl, SHGDNF.SHGDN_FORPARSING, &strret);

        Span<char> buffer = stackalloc char[2048];
        fixed (char* pBuf = buffer)
        {
            if (PInvoke.StrRetToBuf(&strret, childPidl, new PWSTR(pBuf), (uint)buffer.Length).Failed)
                return false;
        }

        var nullIdx = buffer.IndexOf('\0');
        var raw = (nullIdx >= 0 ? buffer[..nullIdx] : buffer).ToString().Trim();
        if (string.IsNullOrEmpty(raw))
            return false;

        key = raw.StartsWith("::", StringComparison.Ordinal)
            ? SystemShellIcons.ShellPrefix + raw[2..]
            : DesktopCanvasService.NormalizeKey(raw);
        return !string.IsNullOrEmpty(key);
    }

    private static void ReleaseComObjects(List<object> comObjects)
    {
        var released = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (var i = comObjects.Count - 1; i >= 0; i--)
        {
            var obj = comObjects[i];
            if (!released.Add(obj))
                continue;

            try
            {
                if (Marshal.IsComObject(obj))
                    Marshal.ReleaseComObject(obj);
            }
            catch
            {
                // Ignore cleanup failure
            }
        }
    }

    private static readonly StaMessagePumpWorker StaWorker = new("FishZeta.ShellPositionStaWorker");

    private static T RunOnSta<T>(Func<T> action)
        => StaWorker.Run(action, timeoutMs: 3000)!;
}
