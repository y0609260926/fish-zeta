using System.Diagnostics;
using FishZeta.Models;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace FishZeta.Services;

public sealed record FocusRuleMatch(bool HideAllFences, string? HighlightFenceTitle);

/// <summary>
/// Lightweight foreground-window process monitor supporting app-linked auto-hide
/// and fence focus highlighting. Caches process lookup by foreground HWND to keep CPU near zero.
/// </summary>
public sealed unsafe class AppFocusMonitorService : IDisposable
{
    private readonly System.Threading.Timer _timer;
    private Func<bool>? _isEnabledProvider;
    private Func<IReadOnlyList<AppFocusRuleModel>>? _rulesProvider;
    private Action<FocusRuleMatch>? _onMatchChanged;
    private IntPtr _lastHwnd;
    private FocusRuleMatch _lastMatch = new(false, null);
    private int _inTick;
    private volatile bool _disposed;

    public AppFocusMonitorService()
    {
        _timer = new System.Threading.Timer(OnTick, null, Timeout.Infinite, Timeout.Infinite);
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
        _timer.Change(1000, 1000);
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

    private void OnTick(object? state)
    {
        if (_disposed || _isEnabledProvider is null || _rulesProvider is null || _onMatchChanged is null)
            return;

        if (Interlocked.Exchange(ref _inTick, 1) != 0)
            return;

        try
        {
            if (!_isEnabledProvider())
            {
                _lastHwnd = IntPtr.Zero;
                if (_lastMatch.HideAllFences || _lastMatch.HighlightFenceTitle is not null)
                {
                    _lastMatch = new FocusRuleMatch(false, null);
                    _onMatchChanged(_lastMatch);
                }
                return;
            }

            var rules = _rulesProvider();
            if (rules.Count == 0)
            {
                _lastHwnd = IntPtr.Zero;
                return;
            }

            var fgHwnd = PInvoke.GetForegroundWindow();
            var raw = (IntPtr)fgHwnd;
            if (raw == IntPtr.Zero || raw == _lastHwnd)
                return;

            _lastHwnd = raw;
            uint pid = 0;
            PInvoke.GetWindowThreadProcessId(fgHwnd, &pid);
            if (pid == 0)
                return;

            string? procName = null;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                return;
            }

            var match = Evaluate(procName, rules);
            if (match != _lastMatch)
            {
                _lastMatch = match;
                _onMatchChanged(match);
            }
        }
        catch
        {
            // Never crash background timer
        }
        finally
        {
            Volatile.Write(ref _inTick, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Dispose();
    }
}
