using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Controls;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Interop;

public static unsafe class DesktopHostHelper
{
    private static readonly ConcurrentDictionary<IntPtr, byte> RegisteredFenceHwnds = new();
    private static IntPtr _desktopCanvasHwnd = IntPtr.Zero;
    [ThreadStatic]
    private static bool _inSendToFenceLayer;
    private static long _lastExplorerRestartTick = -10_000L;
    private static HWND _cachedInsertAfterHwnd = HWND.Null;
    private static long _cachedInsertAfterTick = -10_000L;

    public static void AttachDesktopCanvas(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var isFirstAttach = Volatile.Read(ref _desktopCanvasHwnd) != hwnd;
        Volatile.Write(ref _desktopCanvasHwnd, hwnd);

        ConfigureDesktopOwnership(hwnd);

        if (isFirstAttach)
        {
            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(CanvasZOrderHook);
            window.Closed += (_, _) =>
            {
                Interlocked.CompareExchange(ref _desktopCanvasHwnd, IntPtr.Zero, hwnd);
                source?.RemoveHook(CanvasZOrderHook);
            };
        }

        SendToAbsoluteBottom(hwnd);
    }

    public static void AttachToDesktopLayer(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var isFirstAttach = RegisteredFenceHwnds.TryAdd(hwnd, 1);

        ConfigureDesktopOwnership(hwnd);

        if (isFirstAttach)
        {
            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(FenceZOrderHook);
            window.Closed += (_, _) =>
            {
                RegisteredFenceHwnds.TryRemove(hwnd, out _);
                source?.RemoveHook(FenceZOrderHook);
            };
        }

        SendToFenceLayer(hwnd);
    }

    internal static void SetToolWindowStyle(Window window, WINDOW_EX_STYLE extraFlags = 0)
    {
        var rawHwnd = new WindowInteropHelper(window).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        SetToolWindowStyle(rawHwnd, extraFlags);
    }

    private static void SetToolWindowStyle(IntPtr rawHwnd, WINDOW_EX_STYLE extraFlags = 0)
    {
        var hwnd = new HWND(rawHwnd);
        var exStyle = PInvoke.GetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        exStyle |= (nint)(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | extraFlags);
        PInvoke.SetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, exStyle);
    }

    private static void ConfigureDesktopOwnership(IntPtr rawHwnd)
    {
        SetToolWindowStyle(rawHwnd);

        var desktopOwner = FindDesktopHostWindow();
        if (desktopOwner != IntPtr.Zero)
        {
            PInvoke.SetWindowLongPtr(new HWND(rawHwnd), WINDOW_LONG_PTR_INDEX.GWLP_HWNDPARENT, desktopOwner);
        }
    }

    private static void ExtendFullGlassFrame(IntPtr rawHwnd)
    {
        var source = HwndSource.FromHwnd(rawHwnd);
        if (source?.CompositionTarget is not null)
            source.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;

        var margins = new Windows.Win32.UI.Controls.MARGINS
        {
            cxLeftWidth = -1,
            cxRightWidth = -1,
            cyTopHeight = -1,
            cyBottomHeight = -1
        };
        PInvoke.DwmExtendFrameIntoClientArea(new HWND(rawHwnd), &margins);
    }

    private static void SetImmersiveDarkMode(HWND hwnd, bool isLight)
    {
        var darkMode = isLight ? 0 : 1;
        PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE, &darkMode, sizeof(int));
    }

    private const uint DwmwaColorNone = 0xFFFFFFFE;

    public static void ApplyBackdrop(Window window, bool enableBlur, FenceCornerStyle cornerStyle = FenceCornerStyle.Round)
    {
        var rawHwnd = new WindowInteropHelper(window).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        var hwnd = new HWND(rawHwnd);
        // Extend glass across the full client area so non-layered windows preserve per-pixel
        // transparency (both with and without acrylic blur) while allowing DWM corner clipping.
        ExtendFullGlassFrame(rawHwnd);

        var cornerPref = cornerStyle switch
        {
            FenceCornerStyle.RoundSmall => DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUNDSMALL,
            FenceCornerStyle.DoNotRound => DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DONOTROUND,
            _ => DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUND
        };
        PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(DWM_WINDOW_CORNER_PREFERENCE));

        // Suppress DWM's default 1px system border so WPF's custom OuterBorder renders without double borders.
        var borderColorNone = DwmwaColorNone;
        PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_BORDER_COLOR, &borderColorNone, sizeof(uint));

        ApplyAcrylicBlur(rawHwnd, enableBlur);
    }

    public static void ApplyFlyoutBackdrop(Window window)
    {
        var rawHwnd = new WindowInteropHelper(window).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        SetImmersiveDarkMode(new HWND(rawHwnd), ThemeService.IsCurrentLightTheme);
        ApplyBackdrop(window, enableBlur: true, FenceCornerStyle.Round);
    }

    public static void ApplyFluentDialogBackdrop(Window window)
    {
        var rawHwnd = new WindowInteropHelper(window).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        var hwnd = new HWND(rawHwnd);
        SetImmersiveDarkMode(hwnd, ThemeService.IsCurrentLightTheme);

        var cornerPref = DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUND;
        PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(DWM_WINDOW_CORNER_PREFERENCE));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            window.Background = System.Windows.Media.Brushes.Transparent;
            ExtendFullGlassFrame(rawHwnd);

            var backdrop = DWM_SYSTEMBACKDROP_TYPE.DWMSBT_MAINWINDOW;
            PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_SYSTEMBACKDROP_TYPE, &backdrop, sizeof(DWM_SYSTEMBACKDROP_TYPE));
        }
        else
        {
            window.SetResourceReference(Window.BackgroundProperty, "SurfaceWindowBrush");
        }
    }

    public static void RefreshWindowTheme(Window window, bool isLight)
    {
        var rawHwnd = new WindowInteropHelper(window).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        SetImmersiveDarkMode(new HWND(rawHwnd), isLight);
    }

    public static void SetWindowCloaked(Window window, bool cloaked)
    {
        var rawHwnd = new WindowInteropHelper(window).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        var value = cloaked ? 1 : 0;
        PInvoke.DwmSetWindowAttribute(
            new HWND(rawHwnd),
            DWMWINDOWATTRIBUTE.DWMWA_CLOAK,
            &value,
            sizeof(int));
    }

    public static void ApplyDragBackdrop(Window window, bool enableBlur, bool isDragging)
    {
        if (!enableBlur)
            return;

        var rawHwnd = new WindowInteropHelper(window).Handle;
        if (rawHwnd == IntPtr.Zero)
            return;

        ApplyAcrylicBlur(rawHwnd, enableBlur: true, lightweightDuringDrag: isDragging);
    }

    private static void ApplyAcrylicBlur(IntPtr hwnd, bool enableBlur, bool lightweightDuringDrag = false)
    {
        var accent = new Win32Supplemental.ACCENT_POLICY
        {
            AccentState = !enableBlur
                ? Win32Supplemental.ACCENT_DISABLED
                : (lightweightDuringDrag ? Win32Supplemental.ACCENT_ENABLE_BLURBEHIND : Win32Supplemental.ACCENT_ENABLE_ACRYLICBLURBEHIND),
            AccentFlags = 0,
            GradientColor = enableBlur && !lightweightDuringDrag ? 0x01000000u : 0u
        };

        var data = new Win32Supplemental.WINDOWCOMPOSITIONATTRIBDATA
        {
            Attribute = Win32Supplemental.WCA_ACCENT_POLICY,
            SizeOfData = (nuint)sizeof(Win32Supplemental.ACCENT_POLICY),
            Data = (IntPtr)(&accent)
        };
        Win32Supplemental.SetWindowCompositionAttribute(hwnd, ref data);
    }

    private static readonly HWND HwndBottom = new(1);

    public static void SendToAbsoluteBottom(IntPtr rawHwnd)
    {
        if (rawHwnd == IntPtr.Zero)
            return;

        PInvoke.SetWindowPos(
            new HWND(rawHwnd),
            HwndBottom,
            0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    public static void SendToFenceLayer(IntPtr rawHwnd)
    {
        if (rawHwnd == IntPtr.Zero)
            return;

        var insertAfter = FindInsertAfterBeneathNormalApps(rawHwnd);
        try
        {
            _inSendToFenceLayer = true;
            PInvoke.SetWindowPos(
                new HWND(rawHwnd),
                insertAfter,
                0, 0, 0, 0,
                SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        }
        finally
        {
            _inSendToFenceLayer = false;
        }

        var canvasHwnd = Volatile.Read(ref _desktopCanvasHwnd);
        if (canvasHwnd != IntPtr.Zero)
            SendToAbsoluteBottom(canvasHwnd);
    }

    private static bool HandleCommonDesktopLayerMessage(int msg, IntPtr wParam, ref bool handled)
    {
        if (WmTaskbarCreated != 0 && (uint)msg == WmTaskbarCreated)
        {
            NotifyExplorerRestartedDebounced();
            return true;
        }

        if ((uint)msg == PInvoke.WM_SYSCOMMAND && ((unchecked((int)wParam.ToInt64()) & 0xFFF0) == (int)PInvoke.SC_MINIMIZE))
        {
            handled = true;
            return true;
        }

        return false;
    }

    private static IntPtr CanvasZOrderHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (HandleCommonDesktopLayerMessage(msg, wParam, ref handled))
            return IntPtr.Zero;

        if ((uint)msg == PInvoke.WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero)
        {
            var pos = (WINDOWPOS*)lParam;
            if ((pos->flags & SET_WINDOW_POS_FLAGS.SWP_NOZORDER) == 0)
            {
                pos->hwndInsertAfter = HwndBottom;
            }
        }

        return IntPtr.Zero;
    }

    private static IntPtr FenceZOrderHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (HandleCommonDesktopLayerMessage(msg, wParam, ref handled))
            return IntPtr.Zero;

        if (!_inSendToFenceLayer && (uint)msg == PInvoke.WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero)
        {
            var pos = (WINDOWPOS*)lParam;
            if ((pos->flags & SET_WINDOW_POS_FLAGS.SWP_NOZORDER) == 0)
            {
                pos->hwndInsertAfter = GetCachedInsertAfterBeneathNormalApps(hwnd);
            }
        }

        return IntPtr.Zero;
    }

    private static void NotifyExplorerRestartedDebounced()
    {
        var now = Environment.TickCount64;
        while (true)
        {
            var prev = Interlocked.Read(ref _lastExplorerRestartTick);
            if (now - prev < 1000)
                return;

            if (Interlocked.CompareExchange(ref _lastExplorerRestartTick, now, prev) == prev)
            {
                WeakReferenceMessenger.Default.Send(new ExplorerRestartedMessage());
                return;
            }
        }
    }

    private static HWND GetCachedInsertAfterBeneathNormalApps(IntPtr selfHwnd)
    {
        var now = Environment.TickCount64;
        var cached = _cachedInsertAfterHwnd;
        if (cached != HWND.Null
            && now - Volatile.Read(ref _cachedInsertAfterTick) < 150)
        {
            if (cached == HwndBottom)
            {
                if (Volatile.Read(ref _desktopCanvasHwnd) == IntPtr.Zero)
                    return cached;
            }
            else if (PInvoke.IsWindow(cached) && PInvoke.IsWindowVisible(cached))
            {
                var exStyle = PInvoke.GetWindowLongPtr(cached, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
                var cloaked = 0;
                var isCloaked = PInvoke.DwmGetWindowAttribute(cached, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int)).Succeeded
                                && cloaked != 0;
                if ((exStyle & (nint)WINDOW_EX_STYLE.WS_EX_TOPMOST) == 0 && !isCloaked)
                    return cached;
            }
        }

        return FindInsertAfterBeneathNormalApps(selfHwnd);
    }

    private static HWND FindInsertAfterBeneathNormalApps(IntPtr selfHwnd)
    {
        // Walk bottom-up from the lowest Z-order window; hits the lowest normal app in O(few windows)
        // instead of scanning every top-level HWND via EnumWindows.
        HWND lowestNonFishZeta = HWND.Null;
        var cur = PInvoke.GetWindow(new HWND(selfHwnd), GET_WINDOW_CMD.GW_HWNDLAST);
        Span<char> buf = stackalloc char[64];
        var guard = 0;

        while (cur != HWND.Null && guard++ < 512)
        {
            var raw = (IntPtr)cur;
            if (raw != selfHwnd && raw != _desktopCanvasHwnd && !RegisteredFenceHwnds.ContainsKey(raw)
                && PInvoke.IsWindowVisible(cur))
            {
                ReadOnlySpan<char> cls = buf[..CopyClassName(cur, buf)];
                if (!cls.SequenceEqual("Progman")
                    && !cls.SequenceEqual("WorkerW")
                    && !cls.SequenceEqual("Shell_TrayWnd")
                    && !cls.SequenceEqual("Shell_SecondaryTrayWnd"))
                {
                    var exStyle = PInvoke.GetWindowLongPtr(cur, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
                    if ((exStyle & (nint)WINDOW_EX_STYLE.WS_EX_TOPMOST) == 0)
                    {
                        var cloaked = 0;
                        if (!(PInvoke.DwmGetWindowAttribute(cur, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int)).Succeeded
                              && cloaked != 0))
                        {
                            lowestNonFishZeta = cur;
                            break;
                        }
                    }
                }
            }

            cur = PInvoke.GetWindow(cur, GET_WINDOW_CMD.GW_HWNDPREV);
        }

        var result = lowestNonFishZeta != HWND.Null ? lowestNonFishZeta : HwndBottom;
        _cachedInsertAfterHwnd = result;
        Volatile.Write(ref _cachedInsertAfterTick, Environment.TickCount64);
        return result;
    }

    public static IntPtr FindDesktopDefView()
    {
        var progman = PInvoke.FindWindow("Progman", null);
        if (progman != HWND.Null)
        {
            var defView = PInvoke.FindWindowEx(progman, HWND.Null, "SHELLDLL_DefView", null);
            if (defView != HWND.Null)
                return (IntPtr)defView;
        }

        HWND found = HWND.Null;
        PInvoke.EnumWindows((hWnd, _) =>
        {
            Span<char> clsBuf = stackalloc char[32];
            ReadOnlySpan<char> cls = clsBuf[..CopyClassName(hWnd, clsBuf)];
            if (!cls.SequenceEqual("WorkerW") && !cls.SequenceEqual("Progman"))
                return true;

            var defView = PInvoke.FindWindowEx(hWnd, HWND.Null, "SHELLDLL_DefView", null);
            if (defView != HWND.Null)
            {
                found = defView;
                return false;
            }
            return true;
        }, default);

        return (IntPtr)found;
    }

    public static IntPtr FindDesktopHostWindow()
    {
        var defView = FindDesktopDefView();
        if (defView != IntPtr.Zero)
        {
            var parent = PInvoke.GetParent(new HWND(defView));
            if (parent != HWND.Null)
                return (IntPtr)parent;
        }

        return (IntPtr)PInvoke.FindWindow("Progman", null);
    }

    public static IntPtr FindDesktopListView()
    {
        var defView = FindDesktopDefView();
        if (defView == IntPtr.Zero)
            return IntPtr.Zero;

        var defHwnd = new HWND(defView);
        var listView = PInvoke.FindWindowEx(defHwnd, HWND.Null, "SysListView32", "FolderView");
        if (listView == HWND.Null)
            listView = PInvoke.FindWindowEx(defHwnd, HWND.Null, "SysListView32", null);

        return (IntPtr)listView;
    }

    public static bool TryGetDesktopListViewClientOrigin(out System.Drawing.Point originPx)
    {
        originPx = default;
        var listView = FindDesktopListView();
        if (listView == IntPtr.Zero)
            return false;

        var pt = new System.Drawing.Point(0, 0);
        if (!PInvoke.ClientToScreen(new HWND(listView), ref pt))
            return false;

        originPx = pt;
        return true;
    }

    public static (int X, int Y) GetVirtualScreenPixelOrigin()
        => (
            PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN),
            PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN));

    public static bool AreDesktopIconsVisible()
    {
        var listView = FindDesktopListView();
        return listView != IntPtr.Zero && PInvoke.IsWindowVisible(new HWND(listView));
    }

    private static readonly uint WmTaskbarCreated = PInvoke.RegisterWindowMessage("TaskbarCreated");
    private static volatile bool _usedExplorerToggleToHide;

    public static bool SetDesktopIconsVisible(bool visible)
    {
        var defView = FindDesktopDefView();
        var listView = FindDesktopListViewFromDefView(defView);
        if (listView != IntPtr.Zero)
        {
            var lvHwnd = new HWND(listView);
            if (PInvoke.IsWindowVisible(lvHwnd) != visible)
            {
                PInvoke.ShowWindow(lvHwnd, visible ? SHOW_WINDOW_CMD.SW_SHOW : SHOW_WINDOW_CMD.SW_HIDE);
            }

            if (PInvoke.IsWindowVisible(lvHwnd) == visible)
            {
                if (visible)
                    _usedExplorerToggleToHide = false;
                return true;
            }
        }

        // Fallback to Explorer SHELLDLL_DefView toggle command if ShowWindow did not change state
        if (defView != IntPtr.Zero)
        {
            var currentlyVisible = listView != IntPtr.Zero && PInvoke.IsWindowVisible(new HWND(listView));
            if (currentlyVisible != visible)
            {
                ToggleDesktopIcons(defView);
                _usedExplorerToggleToHide = !visible;
            }
        }

        var succeeded = listView != IntPtr.Zero
            ? PInvoke.IsWindowVisible(new HWND(listView)) == visible
            : AreDesktopIconsVisible() == visible;
        if (visible && succeeded)
            _usedExplorerToggleToHide = false;
        return succeeded;
    }

    public static void RestoreDesktopIconsVisibleForShutdown()
    {
        var defView = FindDesktopDefView();
        var listView = FindDesktopListViewFromDefView(defView);

        if (_usedExplorerToggleToHide && defView != IntPtr.Zero)
        {
            var currentlyVisible = listView != IntPtr.Zero && PInvoke.IsWindowVisible(new HWND(listView));
            if (!currentlyVisible)
                ToggleDesktopIcons(defView);
            _usedExplorerToggleToHide = false;
            return;
        }

        if (listView != IntPtr.Zero)
        {
            var lvHwnd = new HWND(listView);
            if (!PInvoke.IsWindowVisible(lvHwnd))
                PInvoke.ShowWindowAsync(lvHwnd, SHOW_WINDOW_CMD.SW_SHOW);
        }
    }

    private static IntPtr FindDesktopListViewFromDefView(IntPtr defView)
    {
        if (defView == IntPtr.Zero)
            return IntPtr.Zero;

        var defHwnd = new HWND(defView);
        var listView = PInvoke.FindWindowEx(defHwnd, HWND.Null, "SysListView32", "FolderView");
        if (listView == HWND.Null)
            listView = PInvoke.FindWindowEx(defHwnd, HWND.Null, "SysListView32", null);

        return (IntPtr)listView;
    }

    public static void ToggleDesktopIcons()
        => ToggleDesktopIcons(FindDesktopDefView());

    private static void ToggleDesktopIcons(IntPtr defView)
    {
        if (defView == IntPtr.Zero)
            return;

        nuint result = 0;
        PInvoke.SendMessageTimeout(
            new HWND(defView),
            PInvoke.WM_COMMAND,
            new WPARAM(Win32Supplemental.TOGGLE_DESKTOP_ICONS_CMD),
            default,
            SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG | SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_NORMAL,
            500,
            &result);
    }

    public static bool IsPointOnDesktopSurface(int screenX, int screenY)
    {
        var hwnd = PInvoke.WindowFromPoint(new System.Drawing.Point(screenX, screenY));
        var raw = (IntPtr)hwnd;
        if (raw == IntPtr.Zero || raw == Volatile.Read(ref _desktopCanvasHwnd) || RegisteredFenceHwnds.ContainsKey(raw))
            return false;

        Span<char> buf = stackalloc char[64];
        ReadOnlySpan<char> className = buf[..CopyClassName(hwnd, buf)];
        if (className.SequenceEqual("Progman") || className.SequenceEqual("WorkerW") || className.SequenceEqual("SHELLDLL_DefView"))
            return true;

        if (className.SequenceEqual("SysListView32"))
        {
            var defView = FindDesktopDefView();
            var isDesktopListView = defView != IntPtr.Zero && (IntPtr)PInvoke.GetParent(hwnd) == defView;
            if (!isDesktopListView)
            {
                var root = PInvoke.GetAncestor(hwnd, GET_ANCESTOR_FLAGS.GA_ROOT);
                Span<char> rootBuf = stackalloc char[64];
                ReadOnlySpan<char> rootClass = rootBuf[..CopyClassName(root, rootBuf)];
                if (!rootClass.SequenceEqual("Progman") && !rootClass.SequenceEqual("WorkerW"))
                    return false;
            }

            return !IsPointOnListViewItem(hwnd, screenX, screenY);
        }

        return false;
    }

    private static bool IsPointOnListViewItem(HWND listViewHwnd, int screenX, int screenY)
    {
        var clientPt = new System.Drawing.Point(screenX, screenY);
        if (!PInvoke.ScreenToClient(listViewHwnd, ref clientPt))
            return false;

        uint pid = 0;
        PInvoke.GetWindowThreadProcessId(listViewHwnd, &pid);
        if (pid == 0)
            return false;

        var hProcess = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_OPERATION | PROCESS_ACCESS_RIGHTS.PROCESS_VM_READ | PROCESS_ACCESS_RIGHTS.PROCESS_VM_WRITE,
            false,
            pid);

        if (hProcess.IsNull)
            return false;

        var structSize = (nuint)sizeof(LVHITTESTINFO);
        void* remoteMem = null;
        var canFreeRemoteMem = true;

        try
        {
            remoteMem = PInvoke.VirtualAllocEx(
                hProcess,
                null,
                structSize,
                VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT | VIRTUAL_ALLOCATION_TYPE.MEM_RESERVE,
                PAGE_PROTECTION_FLAGS.PAGE_READWRITE);

            if (remoteMem == null)
                return false;

            var hitInfo = new LVHITTESTINFO
            {
                pt = clientPt,
                iItem = -1,
                iSubItem = -1
            };

            if (!PInvoke.WriteProcessMemory(hProcess, remoteMem, &hitInfo, structSize, null))
                return false;

            nuint hitResult = 0;
            var sendOk = PInvoke.SendMessageTimeout(
                listViewHwnd,
                PInvoke.LVM_HITTEST,
                default,
                new LPARAM((nint)remoteMem),
                SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG | SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_NORMAL,
                250,
                &hitResult);
            if (sendOk == 0)
            {
                // Message may still be queued in explorer.exe; do not free remoteMem to avoid UAF crash in Explorer.
                canFreeRemoteMem = false;
                return false;
            }

            var hitIndex = unchecked((int)(nint)hitResult);
            if (hitIndex >= 0)
                return true;

            LVHITTESTINFO result = default;
            if (PInvoke.ReadProcessMemory(hProcess, remoteMem, &result, structSize, null))
                return result.iItem >= 0;

            return false;
        }
        finally
        {
            if (remoteMem != null && canFreeRemoteMem)
                PInvoke.VirtualFreeEx(hProcess, remoteMem, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);
            PInvoke.CloseHandle(hProcess);
        }
    }

    private static int CopyClassName(HWND hwnd, Span<char> buffer)
    {
        if (hwnd == HWND.Null)
            return 0;

        var len = PInvoke.GetClassName(hwnd, buffer);
        return len > 0 ? Math.Min(len, buffer.Length) : 0;
    }
}
