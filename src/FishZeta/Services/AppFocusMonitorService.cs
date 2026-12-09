using System.IO;
using System.Windows.Threading;
using FishZeta.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Accessibility;

namespace FishZeta.Services;

public sealed record FocusRuleMatch(bool HideAllFences, string? HighlightFenceTitle);

/// <summary>
/// Event-driven foreground-window process monitor using WinEventHook (EVENT_SYSTEM_FOREGROUND)
/// and QueryFullProcessImageName for near-zero idle overhead.
/// </summary>
public sealed unsafe class AppFocusMonitorService : IDisposable
{
    private readonly Lock _gate = new();
    private readonly WINEVENTPROC _winEventProc;
    private Dispatcher? _hookDispatcher;
    private HWINEVENTHOOK _winEventHook;
    private Func<bool>? _isEnabledProvider;
    private Func<IReadOnlyList<AppFocusRuleModel>>? _rulesProvider;
    private Action<FocusRuleMatch>? _onMatchChanged;
    private IntPtr _lastHwnd;
    private FocusRuleMatch _lastMatch = new(false, null);
    private volatile bool _disposed;

    public AppFocusMonitorService()
    {
        _winEventProc = OnWinEvent;
    }

    public void Start(
        Func<bool> isEnabledProvider,
        Func<IReadOnlyList<AppFocusRuleModel>> rulesProvider,
        Action<FocusRuleMatch> onMatchChanged)
    {
        if (_disposed)
            return;

        _isEnabledProvider = isEnabledProvider;
        _rulesProvider = rulesProvider;
        _onMatchChanged = onMatchChanged;
        _hookDispatcher = System.Windows.Application.Current?.Dispatcher;
        SyncMonitoringState();
    }

    /// <summary>
    /// Re-evaluates monitoring activation and clears cached HWND state after settings or rules change.
    /// </summary>
    public void SyncMonitoringState()
    {
        if (_disposed)
            return;

        void Apply()
        {
            if (_disposed)
                return;

            var enabled = _isEnabledProvider?.Invoke() == true;
            var rules = SnapshotRules();
            var shouldHook = enabled && rules.Length > 0;

            lock (_gate)
            {
                _lastHwnd = IntPtr.Zero;
                if (shouldHook)
                {
                    if (_winEventHook == HWINEVENTHOOK.Null)
                    {
                        _winEventHook = PInvoke.SetWinEventHook(
                            PInvoke.EVENT_SYSTEM_FOREGROUND,
                            PInvoke.EVENT_SYSTEM_FOREGROUND,
                            HMODULE.Null,
                            _winEventProc,
                            0,
                            0,
                            PInvoke.WINEVENT_OUTOFCONTEXT | PInvoke.WINEVENT_SKIPOWNPROCESS);
                    }
                }
                else
                {
                    UnhookLocked();
                }
            }

            if (!shouldHook)
            {
                ResetMatchIfNeeded();
                return;
            }

            EvaluateForegroundHwnd(PInvoke.GetForegroundWindow());
        }

        if (_hookDispatcher is { } dispatcher && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(Apply);
        else
            Apply();
    }

    private void OnWinEvent(
        HWINEVENTHOOK hWinEventHook,
        uint @event,
        HWND hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || @event != PInvoke.EVENT_SYSTEM_FOREGROUND)
            return;

        EvaluateForegroundHwnd(hwnd);
    }

    private void EvaluateForegroundHwnd(HWND fgHwnd)
    {
        if (_disposed || _isEnabledProvider is null || _rulesProvider is null || _onMatchChanged is null)
            return;

        try
        {
            if (!_isEnabledProvider())
            {
                ResetMatchIfNeeded();
                return;
            }

            var rules = SnapshotRules();
            if (rules.Length == 0)
            {
                ResetMatchIfNeeded();
                return;
            }

            var raw = (IntPtr)fgHwnd;
            if (raw == IntPtr.Zero)
                return;

            lock (_gate)
            {
                if (raw == _lastHwnd)
                    return;
                _lastHwnd = raw;
            }

            uint pid = 0;
            PInvoke.GetWindowThreadProcessId(fgHwnd, &pid);
            if (pid == 0)
                return;

            var procName = TryGetProcessNameFast(pid);
            if (string.IsNullOrEmpty(procName))
                return;

            var match = Evaluate(procName, rules);
            if (_disposed)
                return;

            FocusRuleMatch? toEmit = null;
            lock (_gate)
            {
                if (match != _lastMatch)
                {
                    _lastMatch = match;
                    toEmit = match;
                }
            }

            if (toEmit is not null && !_disposed)
                _onMatchChanged(toEmit);
        }
        catch
        {
            // Never crash foreground hook callback
        }
    }

    private void ResetMatchIfNeeded()
    {
        FocusRuleMatch? reset = null;
        lock (_gate)
        {
            _lastHwnd = IntPtr.Zero;
            if (_lastMatch.HideAllFences || _lastMatch.HighlightFenceTitle is not null)
            {
                _lastMatch = new FocusRuleMatch(false, null);
                reset = _lastMatch;
            }
        }

        if (reset is not null && !_disposed)
            _onMatchChanged?.Invoke(reset);
    }

    private AppFocusRuleModel[] SnapshotRules()
    {
        try
        {
            var list = _rulesProvider?.Invoke();
            if (list is null || list.Count == 0)
                return [];

            return list.ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string? TryGetProcessNameFast(uint pid)
    {
        var hProc = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc.IsNull)
            return null;

        try
        {
            Span<char> buffer = stackalloc char[512];
            var size = (uint)buffer.Length;
            fixed (char* pBuf = buffer)
            {
                if (!PInvoke.QueryFullProcessImageName(hProc, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, new PWSTR(pBuf), &size) || size == 0)
                    return null;
            }

            var fullPath = buffer[..(int)size];
            return Path.GetFileNameWithoutExtension(fullPath).ToString();
        }
        catch
        {
            return null;
        }
        finally
        {
            PInvoke.CloseHandle(hProc);
        }
    }

    public static FocusRuleMatch Evaluate(string? foregroundProcessName, IReadOnlyList<AppFocusRuleModel> rules)
    {
        if (string.IsNullOrWhiteSpace(foregroundProcessName) || rules.Count == 0)
            return new FocusRuleMatch(false, null);

        var normalized = foregroundProcessName.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^4];

        foreach (var rule in rules)
        {
            if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.ProcessName))
                continue;

            var ruleProc = rule.ProcessName.Trim();
            if (ruleProc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ruleProc = ruleProc[..^4];

            if (normalized.Equals(ruleProc, StringComparison.OrdinalIgnoreCase))
                return new FocusRuleMatch(rule.HideAllFences, string.IsNullOrWhiteSpace(rule.HighlightFenceTitle) ? null : rule.HighlightFenceTitle.Trim());
        }

        return new FocusRuleMatch(false, null);
    }

    private void UnhookLocked()
    {
        if (_winEventHook != HWINEVENTHOOK.Null)
        {
            try { PInvoke.UnhookWinEvent(_winEventHook); } catch { }
            _winEventHook = HWINEVENTHOOK.Null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        void Cleanup()
        {
            lock (_gate)
                UnhookLocked();
        }

        if (_hookDispatcher is { } dispatcher && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(Cleanup);
        else
            Cleanup();
    }
}
