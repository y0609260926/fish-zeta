using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Interop;

public static unsafe class ShellContextMenuHelper
{
    public static bool ShowForItems(Window ownerWindow, IReadOnlyList<string> paths, ILogger? logger = null)
    {
        if (paths.Count == 0)
            return false;

        var hwnd = new HWND(new WindowInteropHelper(ownerWindow).Handle);
        if (hwnd == HWND.Null)
            return false;

        if (paths.Count == 1 && SystemShellIcons.IsShellVirtualPath(paths[0]))
            return ShowForSingleParseName(hwnd, SystemShellIcons.ToShellParseName(paths[0]), logger);

        var existingPaths = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (existingPaths.Count == 0)
            return false;

        if (existingPaths.Count == 1)
            return ShowForSingleParseName(hwnd, existingPaths[0], logger);

        var firstParent = Path.GetDirectoryName(FileOperationHelper.TrimTrailingSeparators(existingPaths[0]));
        var sameParent = existingPaths.All(p =>
            string.Equals(
                Path.GetDirectoryName(FileOperationHelper.TrimTrailingSeparators(p)),
                firstParent,
                StringComparison.OrdinalIgnoreCase));

        return sameParent
            ? ShowForMultipleInSameFolder(hwnd, existingPaths, logger)
            : ShowForSingleParseName(hwnd, existingPaths[0], logger);
    }

    public static bool ShowForDesktopBackground(Window ownerWindow, ILogger? logger = null)
    {
        var hwnd = new HWND(new WindowInteropHelper(ownerWindow).Handle);
        if (hwnd == HWND.Null)
            return false;

        IShellFolder? desktopFolder = null;
        IContextMenu? contextMenu = null;

        try
        {
            PInvoke.SHGetDesktopFolder(out desktopFolder);
            if (desktopFolder is null)
                return false;

            desktopFolder.CreateViewObject<IContextMenu>(hwnd, out contextMenu);
            if (contextMenu is null)
                return false;

            var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            return TrackAndInvoke(hwnd, contextMenu, desktopDir);
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogShellContextMenuFailed(logger, ex);
            return false;
        }
        finally
        {
            if (contextMenu is not null) Marshal.ReleaseComObject(contextMenu);
            if (desktopFolder is not null) Marshal.ReleaseComObject(desktopFolder);
        }
    }

    private static bool ShowForSingleParseName(HWND hwnd, string parseName, ILogger? logger = null)
    {
        ITEMIDLIST* pidl = null;
        IShellFolder? parentFolder = null;
        IContextMenu? contextMenu = null;

        try
        {
            if (PInvoke.SHParseDisplayName(parseName, null, out pidl, 0).Failed || pidl == null)
                return false;

            var iidFolder = typeof(IShellFolder).GUID;
            ITEMIDLIST* childPidl = null;
            if (PInvoke.SHBindToParent(pidl, &iidFolder, out var folderObj, &childPidl).Failed || folderObj is not IShellFolder folder)
                return false;

            parentFolder = folder;
            var iidCm = typeof(IContextMenu).GUID;
            parentFolder.GetUIObjectOf(hwnd, 1, &childPidl, in iidCm, out var cmObj);
            if (cmObj is not IContextMenu cm)
                return false;

            contextMenu = cm;
            return TrackAndInvoke(hwnd, contextMenu);
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogShellContextMenuFailed(logger, ex);
            return false;
        }
        finally
        {
            if (contextMenu is not null) Marshal.ReleaseComObject(contextMenu);
            if (parentFolder is not null) Marshal.ReleaseComObject(parentFolder);
            if (pidl != null) PInvoke.CoTaskMemFree(pidl);
        }
    }

    private static bool ShowForMultipleInSameFolder(HWND hwnd, List<string> paths, ILogger? logger = null)
    {
        var allocated = new List<IntPtr>(paths.Count);
        var childPidls = new IntPtr[paths.Count];
        var validCount = 0;
        IShellFolder? parentFolder = null;
        IContextMenu? contextMenu = null;

        try
        {
            var iidFolder = typeof(IShellFolder).GUID;
            foreach (var path in paths)
            {
                if (PInvoke.SHParseDisplayName(path, null, out var pidl, 0).Failed || pidl == null)
                    continue;

                allocated.Add((IntPtr)pidl);
                ITEMIDLIST* childPidl = null;
                if (PInvoke.SHBindToParent(pidl, &iidFolder, out var folderObj, &childPidl).Succeeded &&
                    folderObj is IShellFolder folder)
                {
                    if (parentFolder is null)
                        parentFolder = folder;
                    else
                        Marshal.ReleaseComObject(folder);

                    childPidls[validCount++] = (IntPtr)childPidl;
                }
            }

            if (parentFolder is null || validCount == 0)
                return false;

            var iidCm = typeof(IContextMenu).GUID;
            object? cmObj;
            fixed (IntPtr* pChildren = childPidls)
            {
                parentFolder.GetUIObjectOf(hwnd, (uint)validCount, (ITEMIDLIST**)pChildren, in iidCm, out cmObj);
            }

            if (cmObj is not IContextMenu cm)
                return false;

            contextMenu = cm;
            return TrackAndInvoke(hwnd, contextMenu);
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogShellContextMenuFailed(logger, ex);
            return false;
        }
        finally
        {
            if (contextMenu is not null) Marshal.ReleaseComObject(contextMenu);
            if (parentFolder is not null) Marshal.ReleaseComObject(parentFolder);
            foreach (var p in allocated)
                PInvoke.CoTaskMemFree((void*)p);
        }
    }

    private static bool TrackAndInvoke(HWND hwnd, IContextMenu contextMenu, string? workingDir = null)
    {
        var hMenu = PInvoke.CreatePopupMenu();
        if (hMenu == HMENU.Null)
            return false;

        var cm2 = contextMenu as IContextMenu2;
        var cm3 = contextMenu as IContextMenu3;
        var hwndSource = HwndSource.FromHwnd((IntPtr)hwnd);

        IntPtr MenuMsgHook(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            var uMsg = (uint)msg;
            if (cm3 is not null && (uMsg == PInvoke.WM_INITMENUPOPUP || uMsg == PInvoke.WM_DRAWITEM || uMsg == PInvoke.WM_MEASUREITEM || uMsg == PInvoke.WM_MENUCHAR))
            {
                try
                {
                    cm3.HandleMenuMsg2(uMsg, new WPARAM((nuint)wParam), new LPARAM(lParam), out var res);
                    handled = true;
                    return res.Value;
                }
                catch { }
            }
            else if (cm2 is not null && (uMsg == PInvoke.WM_INITMENUPOPUP || uMsg == PInvoke.WM_DRAWITEM || uMsg == PInvoke.WM_MEASUREITEM))
            {
                try
                {
                    cm2.HandleMenuMsg(uMsg, new WPARAM((nuint)wParam), new LPARAM(lParam));
                    handled = true;
                    return IntPtr.Zero;
                }
                catch { }
            }
            return IntPtr.Zero;
        }

        var hookAdded = false;
        try
        {
            const uint idCmdFirst = 1;
            const uint idCmdLast = 0x7FFF;
            contextMenu.QueryContextMenu(hMenu, 0, idCmdFirst, idCmdLast, PInvoke.CMF_NORMAL | PInvoke.CMF_EXPLORE);

            PInvoke.GetCursorPos(out var pt);
            PInvoke.SetForegroundWindow(hwnd);
            if (hwndSource is not null)
            {
                hwndSource.AddHook(MenuMsgHook);
                hookAdded = true;
            }

            var selected = PInvoke.TrackPopupMenuEx(
                hMenu,
                (uint)(TRACK_POPUP_MENU_FLAGS.TPM_LEFTALIGN | TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_RIGHTBUTTON),
                pt.X,
                pt.Y,
                hwnd,
                null);

            if (hookAdded)
            {
                hwndSource?.RemoveHook(MenuMsgHook);
                hookAdded = false;
            }

            PInvoke.PostMessage(hwnd, PInvoke.WM_NULL, default, default);

            var cmdId = (uint)selected.Value;
            if (cmdId >= idCmdFirst)
            {
                var cmdOffset = (nint)(cmdId - idCmdFirst);
                var ici = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = (uint)sizeof(CMINVOKECOMMANDINFOEX),
                    fMask = PInvoke.SEE_MASK_UNICODE | PInvoke.CMIC_MASK_PTINVOKE, // CMIC_MASK_UNICODE == SEE_MASK_UNICODE
                    hwnd = hwnd,
                    lpVerb = new PCSTR((byte*)cmdOffset),
                    lpVerbW = new PCWSTR((char*)cmdOffset),
                    nShow = (int)SHOW_WINDOW_CMD.SW_SHOWNORMAL,
                    ptInvoke = pt
                };

                if (!string.IsNullOrWhiteSpace(workingDir))
                {
                    fixed (char* pDir = workingDir)
                    {
                        ici.lpDirectoryW = new PCWSTR(pDir);
                        contextMenu.InvokeCommand((CMINVOKECOMMANDINFO*)&ici);
                    }
                }
                else
                {
                    contextMenu.InvokeCommand((CMINVOKECOMMANDINFO*)&ici);
                }
            }

            return true;
        }
        finally
        {
            if (hookAdded)
                hwndSource?.RemoveHook(MenuMsgHook);
            PInvoke.DestroyMenu(hMenu);
        }
    }
}
