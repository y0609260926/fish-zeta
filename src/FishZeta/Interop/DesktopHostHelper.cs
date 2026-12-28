using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using FishZeta.Models;
using FishZeta.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Interop;

public readonly record struct DesktopWindowResolution(
    IntPtr DefViewHwnd,
    IntPtr ListViewHwnd,
    IntPtr HostHwnd,
    string HostClassName,
    uint ExplorerPid,
    string? ExplorerImagePath)
{
    public bool IsValid => DefViewHwnd != IntPtr.Zero && ListViewHwnd != IntPtr.Zero;
}

public static unsafe class DesktopHostHelper
{
    private static readonly ConcurrentDictionary<IntPtr, byte> RegisteredFenceHwnds = new();
    private static readonly uint WmTaskbarCreated = PInvoke.RegisterWindowMessage("TaskbarCreated");
    [ThreadStatic]
    private static bool _inSendToFenceLayer;
    private static long _lastExplorerRestartTick = -10_000L;
    private static HWND _cachedInsertAfterHwnd = HWND.Null;
    private static long _cachedInsertAfterTick = -10_000L;

    internal static uint TaskbarCreatedMessage => WmTaskbarCreated;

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
        ExtendFullGlassFrame(rawHwnd);

        var cornerPref = cornerStyle switch
        {
            FenceCornerStyle.RoundSmall => DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUNDSMALL,
            FenceCornerStyle.DoNotRound => DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DONOTROUND,
            _ => DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUND
        };
        PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(DWM_WINDOW_CORNER_PREFERENCE));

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

    internal static void NotifyExplorerRestartedDebounced()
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
                return cached;
            }
            else if (PInvoke.IsWindow(cached) && PInvoke.IsWindowVisible(cached))
            {
                return cached;
            }
        }

        return FindInsertAfterBeneathNormalApps(selfHwnd);
    }

    private static HWND FindInsertAfterBeneathNormalApps(IntPtr selfHwnd)
    {
        HWND lowestNonFishZeta = HWND.Null;
        var cur = PInvoke.GetWindow(new HWND(selfHwnd), GET_WINDOW_CMD.GW_HWNDLAST);
        Span<char> buf = stackalloc char[64];
        var guard = 0;

        while (cur != HWND.Null && guard++ < 512)
        {
            var raw = (IntPtr)cur;
            if (raw != selfHwnd && !RegisteredFenceHwnds.ContainsKey(raw)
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

    /// <summary>
    /// Robustly locates the active Windows desktop SHELLDLL_DefView and SysListView32 across
    /// Windows 10, Windows 11 22H2/23H2, Windows 11 24H2+ Raised Desktop, and dynamic wallpaper hosts
    /// (Wallpaper Engine, Lively, DeskScapes, etc.), verifying valid ListView and explorer.exe ownership.
    /// </summary>
    public static DesktopWindowResolution ResolveDesktopWindows()
    {
        DesktopWindowResolution fallbackCandidate = default;

        bool TryInspectDefView(HWND defView, out DesktopWindowResolution resolved)
        {
            resolved = default;
            if (defView == HWND.Null || !PInvoke.IsWindow(defView))
                return false;

            var listView = FindDesktopListViewFromDefView((IntPtr)defView);
            if (listView == IntPtr.Zero)
                return false;

            var parent = PInvoke.GetParent(defView);
            var host = parent != HWND.Null ? parent : PInvoke.GetAncestor(defView, GET_ANCESTOR_FLAGS.GA_ROOT);
            Span<char> clsBuf = stackalloc char[64];
            var hostClass = host != HWND.Null ? new string(clsBuf[..CopyClassName(host, clsBuf)]) : string.Empty;

            uint pid = 0;
            PInvoke.GetWindowThreadProcessId(defView, &pid);
            var imagePath = pid != 0 ? TryQueryProcessImagePath(pid) : null;
            var isExplorer = IsExplorerImagePath(imagePath);

            var candidate = new DesktopWindowResolution(
                DefViewHwnd: (IntPtr)defView,
                ListViewHwnd: listView,
                HostHwnd: (IntPtr)host,
                HostClassName: hostClass,
                ExplorerPid: pid,
                ExplorerImagePath: imagePath);

            if (isExplorer)
            {
                resolved = candidate;
                return true;
            }

            // Retain non-verified candidate (e.g. if QueryFullProcessImageName was denied by policy)
            // as a last-resort fallback only if no explorer.exe-verified candidate is found.
            if (!fallbackCandidate.IsValid)
                fallbackCandidate = candidate;
            return false;
        }

        // 1. Fast path: Progman direct child (Win10 default & Win11 24H2+ Raised Desktop).
        var progman = PInvoke.FindWindow("Progman", null);
        if (progman != HWND.Null)
        {
            var directDefView = PInvoke.FindWindowEx(progman, HWND.Null, "SHELLDLL_DefView", null);
            if (TryInspectDefView(directDefView, out var resolved))
                return resolved;

            // 2. Nested child WorkerW under Progman (Win11 24H2+ / dynamic wallpaper reparenting).
            DesktopWindowResolution nestedResolved = default;
            PInvoke.EnumChildWindows(progman, (childHwnd, _) =>
            {
                Span<char> clsBuf = stackalloc char[32];
                ReadOnlySpan<char> cls = clsBuf[..CopyClassName(childHwnd, clsBuf)];
                if (cls.SequenceEqual("SHELLDLL_DefView"))
                {
                    if (TryInspectDefView(childHwnd, out var hit))
                    {
                        nestedResolved = hit;
                        return false;
                    }
                }
                return true;
            }, default);

            if (nestedResolved.IsValid)
                return nestedResolved;
        }

        // 3. Top-level WorkerW / Progman scan (Win10/11 wallpaper slideshow, Wallpaper Engine, Lively).
        DesktopWindowResolution enumResolved = default;
        PInvoke.EnumWindows((hWnd, _) =>
        {
            Span<char> clsBuf = stackalloc char[32];
            ReadOnlySpan<char> cls = clsBuf[..CopyClassName(hWnd, clsBuf)];
            if (!cls.SequenceEqual("WorkerW") && !cls.SequenceEqual("Progman"))
                return true;

            var defView = PInvoke.FindWindowEx(hWnd, HWND.Null, "SHELLDLL_DefView", null);
            if (TryInspectDefView(defView, out var hit))
            {
                enumResolved = hit;
                return false;
            }

            // Also check deeper descendant SHELLDLL_DefView inside WorkerW if a wallpaper host wrapped it.
            DesktopWindowResolution deepHit = default;
            PInvoke.EnumChildWindows(hWnd, (childHwnd, _) =>
            {
                Span<char> cBuf = stackalloc char[32];
                ReadOnlySpan<char> cCls = cBuf[..CopyClassName(childHwnd, cBuf)];
                if (cCls.SequenceEqual("SHELLDLL_DefView") && TryInspectDefView(childHwnd, out var subHit))
                {
                    deepHit = subHit;
                    return false;
                }
                return true;
            }, default);

            if (deepHit.IsValid)
            {
                enumResolved = deepHit;
                return false;
            }

            return true;
        }, default);

        if (enumResolved.IsValid)
            return enumResolved;

        return fallbackCandidate;
    }

    public static IntPtr FindDesktopDefView()
        => ResolveDesktopWindows().DefViewHwnd;

    public static IntPtr FindDesktopHostWindow()
    {
        var res = ResolveDesktopWindows();
        if (res.HostHwnd != IntPtr.Zero)
            return res.HostHwnd;

        return (IntPtr)PInvoke.FindWindow("Progman", null);
    }

    public static IntPtr FindDesktopListView()
        => ResolveDesktopWindows().ListViewHwnd;

    internal static IntPtr FindDesktopListViewFromDefView(IntPtr defView)
    {
        if (defView == IntPtr.Zero)
            return IntPtr.Zero;

        var defHwnd = new HWND(defView);
        var listView = PInvoke.FindWindowEx(defHwnd, HWND.Null, "SysListView32", "FolderView");
        if (listView == HWND.Null)
            listView = PInvoke.FindWindowEx(defHwnd, HWND.Null, "SysListView32", null);

        return (IntPtr)listView;
    }

    /// <summary>
    /// Fast, read-only check whether a physical screen point lies over the Windows desktop window
    /// (Progman, WorkerW, SHELLDLL_DefView, or the desktop SysListView32) rather than a Fence or app window.
    /// Zero cross-process memory access.
    /// </summary>
    public static bool IsPointOnDesktopWindow(int screenX, int screenY)
    {
        var hwnd = PInvoke.WindowFromPoint(new System.Drawing.Point(screenX, screenY));
        var raw = (IntPtr)hwnd;
        if (raw == IntPtr.Zero || RegisteredFenceHwnds.ContainsKey(raw))
            return false;

        Span<char> buf = stackalloc char[64];
        ReadOnlySpan<char> className = buf[..CopyClassName(hwnd, buf)];
        if (className.SequenceEqual("Progman") || className.SequenceEqual("WorkerW") || className.SequenceEqual("SHELLDLL_DefView"))
            return true;

        if (className.SequenceEqual("SysListView32"))
        {
            var defView = FindDesktopDefView();
            if (defView != IntPtr.Zero && (IntPtr)PInvoke.GetParent(hwnd) == defView)
                return true;

            var root = PInvoke.GetAncestor(hwnd, GET_ANCESTOR_FLAGS.GA_ROOT);
            Span<char> rootBuf = stackalloc char[64];
            ReadOnlySpan<char> rootClass = rootBuf[..CopyClassName(root, rootBuf)];
            return rootClass.SequenceEqual("Progman") || rootClass.SequenceEqual("WorkerW");
        }

        return false;
    }

    internal static string? TryQueryProcessImagePath(uint pid)
    {
        if (pid == 0)
            return null;

        var hProcess = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess.IsNull)
            return null;

        try
        {
            Span<char> buffer = stackalloc char[512];
            uint size = (uint)buffer.Length;
            fixed (char* pBuf = buffer)
            {
                if (PInvoke.QueryFullProcessImageName(hProcess, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, new PWSTR(pBuf), &size)
                    && size > 0)
                {
                    return new string(buffer[..(int)size]);
                }
            }
            return null;
        }
        finally
        {
            PInvoke.CloseHandle(hProcess);
        }
    }

    internal static bool IsExplorerImagePath(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return false;

        var fileName = Path.GetFileName(imagePath);
        return string.Equals(fileName, "explorer.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static int CopyClassName(HWND hwnd, Span<char> buffer)
    {
        if (hwnd == HWND.Null)
            return 0;

        var len = PInvoke.GetClassName(hwnd, buffer);
        return len > 0 ? Math.Min(len, buffer.Length) : 0;
    }
}
