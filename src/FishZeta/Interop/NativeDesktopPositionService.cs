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

public interface IDesktopIconPositionProvider
{
    Dictionary<string, DesktopIconPos> CapturePositions();
    int ApplyPositions(IReadOnlyDictionary<string, DesktopIconPos> positions);
}

/// <summary>
/// Captures and restores native Windows Desktop icon (X, Y) coordinates via the
/// official Shell COM IFolderView interface (zero polling, zero cross-process memory).
/// </summary>
public sealed unsafe class ShellDesktopPositionService : IDesktopIconPositionProvider
{
    private static readonly Guid ClsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SidTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    private readonly ILogger<ShellDesktopPositionService> _logger;

    public ShellDesktopPositionService(ILogger<ShellDesktopPositionService>? logger = null)
    {
        _logger = logger ?? NullLogger<ShellDesktopPositionService>.Instance;
    }

    public Dictionary<string, DesktopIconPos> CapturePositions()
        => RunOnSta(CapturePositionsCore) ?? new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, DesktopIconPos> CapturePositionsCore()
    {
        var result = new Dictionary<string, DesktopIconPos>(StringComparer.OrdinalIgnoreCase);
        var comObjects = new List<object>(6);

        try
        {
            if (!TryGetDesktopFolderView(out var folderView, out var desktopFolder, comObjects)
                || folderView is null
                || desktopFolder is null)
            {
                LogMessages.LogShellFolderViewUnavailable(_logger, nameof(CapturePositions));
                return result;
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
                catch
                {
                    // Skip individual item errors
                }
                finally
                {
                    if (pidl != null)
                        PInvoke.CoTaskMemFree(pidl);
                }
            }
        }
        catch (Exception ex)
        {
            LogMessages.LogShellPositionCaptureFailed(_logger, ex);
        }
        finally
        {
            ReleaseComObjects(comObjects);
        }

        return result;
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
                catch
                {
                    // Skip individual item errors
                }
                finally
                {
                    if (pidl != null && !keepPidl)
                        PInvoke.CoTaskMemFree(pidl);
                }
            }

            if (matchedPidls.Count == 0)
                return 0;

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

        Span<char> buffer = stackalloc char[512];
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
        for (var i = comObjects.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Marshal.IsComObject(comObjects[i]))
                    Marshal.ReleaseComObject(comObjects[i]);
            }
            catch
            {
                // Ignore cleanup failure
            }
        }
    }

    private static readonly ConcurrentQueue<Action> StaWorkQueue = new();
    private static readonly SemaphoreSlim StaSignal = new(0);
    private static int _staWorkerStarted;

    private static void EnsureStaWorkerStarted()
    {
        if (Volatile.Read(ref _staWorkerStarted) != 0)
            return;

        if (Interlocked.CompareExchange(ref _staWorkerStarted, 1, 0) != 0)
            return;

        var thread = new Thread(() =>
        {
            while (true)
            {
                StaSignal.Wait();
                if (!StaWorkQueue.TryDequeue(out var work))
                    continue;
                try { work(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "FishZeta.ShellPositionStaWorker"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private sealed class StaBox<T>
    {
        public bool Completed;
        public T Value = default!;
    }

    private static T RunOnSta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return action();

        EnsureStaWorkerStarted();
        var box = new StaBox<T>();
        StaWorkQueue.Enqueue(() =>
        {
            T value = default!;
            try
            {
                value = action();
            }
            catch
            {
                // Ignore transient COM errors
            }

            lock (box)
            {
                box.Value = value;
                box.Completed = true;
                Monitor.PulseAll(box);
            }
        });
        StaSignal.Release();

        lock (box)
        {
            if (!box.Completed)
                Monitor.Wait(box, 3000);
            return box.Completed ? box.Value : default!;
        }
    }
}
