using System.Windows.Interop;
using FishZeta.Models;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace FishZeta.Interop;

public enum HotkeyAction
{
    ToggleFences = 0x5A01,
    QuickSearch = 0x5A02,
    ToggleRollUpAll = 0x5A03,
    ToggleLock = 0x5A04,
    NextPage = 0x5A05,
    PrevPage = 0x5A06,
    PeekFences = 0x5A07
}

public sealed class GlobalHotkeyService : IDisposable
{
    private readonly ILogger<GlobalHotkeyService> _logger;
    private readonly Dictionary<HotkeyAction, string> _registeredLabels = [];
    private readonly Dictionary<HotkeyAction, string> _failedBindings = [];
    private HwndMessageSink? _sink;
    private bool _disposed;

    public event Action<HotkeyAction>? HotkeyPressed;
    public event Action<IReadOnlyDictionary<HotkeyAction, string>>? RegistrationConflictsDetected;

    public IReadOnlyDictionary<HotkeyAction, string> ActiveBindings => _registeredLabels;

    public GlobalHotkeyService(ILogger<GlobalHotkeyService>? logger = null)
    {
        _logger = logger ?? NullLogger<GlobalHotkeyService>.Instance;
    }

    public void Start(AppConfig? config = null)
    {
        if (_disposed || _sink is not null)
            return;

        _sink = new HwndMessageSink("FishZeta.HotkeySink", WndProc);

        ReloadBindings(config ?? new AppConfig());
    }

    public void ReloadBindings(AppConfig config)
    {
        if (_disposed || _sink is null)
            return;

        UnregisterAll();
        _failedBindings.Clear();

        RegisterSingle(HotkeyAction.ToggleFences, config.ToggleFencesHotkey);
        RegisterSingle(HotkeyAction.QuickSearch, config.QuickSearchHotkey);
        RegisterSingle(HotkeyAction.ToggleRollUpAll, config.ToggleRollUpAllHotkey);
        RegisterSingle(HotkeyAction.ToggleLock, config.ToggleLockHotkey);
        RegisterSingle(HotkeyAction.NextPage, config.NextPageHotkey);
        RegisterSingle(HotkeyAction.PrevPage, config.PrevPageHotkey);
        RegisterSingle(HotkeyAction.PeekFences, config.PeekFencesHotkey);

        if (_failedBindings.Count > 0)
            RegistrationConflictsDetected?.Invoke(new Dictionary<HotkeyAction, string>(_failedBindings));
    }

    private void RegisterSingle(HotkeyAction action, string? shortcut)
    {
        if (_sink is null || string.IsNullOrWhiteSpace(shortcut))
            return;

        if (!TryParseHotkey(shortcut, out var modifiers, out var vk))
        {
            _failedBindings[action] = shortcut.Trim();
            LogMessages.LogGlobalHotkeyFailed(_logger, shortcut, action.ToString());
            return;
        }

        var ok = PInvoke.RegisterHotKey(
            new HWND(_sink.Handle),
            (int)action,
            modifiers | HOT_KEY_MODIFIERS.MOD_NOREPEAT,
            vk);

        if (ok)
        {
            _registeredLabels[action] = shortcut.Trim();
            LogMessages.LogGlobalHotkeyRegistered(_logger, shortcut.Trim(), action.ToString());
        }
        else
        {
            _failedBindings[action] = shortcut.Trim();
            LogMessages.LogGlobalHotkeyFailed(_logger, shortcut.Trim(), action.ToString());
        }
    }

    private void UnregisterAll()
    {
        if (_sink is null)
            return;

        foreach (var action in _registeredLabels.Keys.ToList())
        {
            PInvoke.UnregisterHotKey(new HWND(_sink.Handle), (int)action);
        }
        _registeredLabels.Clear();
    }

    public static bool IsValidHotkey(string? text)
        => TryParseHotkey(text, out _, out _);

    internal static bool TryParseHotkey(string? text, out HOT_KEY_MODIFIERS modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return false;

        foreach (var part in parts[..^1])
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase))
                modifiers |= HOT_KEY_MODIFIERS.MOD_CONTROL;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                modifiers |= HOT_KEY_MODIFIERS.MOD_ALT;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                modifiers |= HOT_KEY_MODIFIERS.MOD_SHIFT;
            else if (part.Equals("Win", StringComparison.OrdinalIgnoreCase) || part.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                modifiers |= HOT_KEY_MODIFIERS.MOD_WIN;
            else
                return false;
        }

        if (modifiers == 0)
            return false;

        var keyToken = parts[^1];
        if (keyToken.Length == 1)
        {
            var ch = char.ToUpperInvariant(keyToken[0]);
            if (ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                vk = ch;
                return true;
            }
            return false;
        }

        if (keyToken.Equals("Space", StringComparison.OrdinalIgnoreCase))
        {
            vk = 0x20;
            return true;
        }

        if (keyToken.Equals("Tab", StringComparison.OrdinalIgnoreCase))
        {
            vk = 0x09;
            return true;
        }

        if (keyToken.Equals("Left", StringComparison.OrdinalIgnoreCase)) { vk = 0x25; return true; }
        if (keyToken.Equals("Up", StringComparison.OrdinalIgnoreCase)) { vk = 0x26; return true; }
        if (keyToken.Equals("Right", StringComparison.OrdinalIgnoreCase)) { vk = 0x27; return true; }
        if (keyToken.Equals("Down", StringComparison.OrdinalIgnoreCase)) { vk = 0x28; return true; }
        if (keyToken.Equals("Home", StringComparison.OrdinalIgnoreCase)) { vk = 0x24; return true; }
        if (keyToken.Equals("End", StringComparison.OrdinalIgnoreCase)) { vk = 0x23; return true; }
        if (keyToken.Equals("PageUp", StringComparison.OrdinalIgnoreCase) || keyToken.Equals("PgUp", StringComparison.OrdinalIgnoreCase)) { vk = 0x21; return true; }
        if (keyToken.Equals("PageDown", StringComparison.OrdinalIgnoreCase) || keyToken.Equals("PgDn", StringComparison.OrdinalIgnoreCase)) { vk = 0x22; return true; }
        if (keyToken.Equals("Insert", StringComparison.OrdinalIgnoreCase)) { vk = 0x2D; return true; }
        if (keyToken.Equals("Delete", StringComparison.OrdinalIgnoreCase)) { vk = 0x2E; return true; }
        if (keyToken.Equals("`", StringComparison.Ordinal) || keyToken.Equals("Oem3", StringComparison.OrdinalIgnoreCase) || keyToken.Equals("Backtick", StringComparison.OrdinalIgnoreCase)) { vk = 0xC0; return true; }

        if (keyToken.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(keyToken[6..], out var numPadDigit)
            && numPadDigit is >= 0 and <= 9)
        {
            vk = (uint)(0x60 + numPadDigit);
            return true;
        }

        if ((keyToken.StartsWith('F') || keyToken.StartsWith('f'))
            && int.TryParse(keyToken[1..], out var fNum)
            && fNum is >= 1 and <= 24)
        {
            vk = (uint)(0x70 + (fNum - 1));
            return true;
        }

        return false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == PInvoke.WM_HOTKEY)
        {
            var id = unchecked((int)wParam.ToInt64());
            var action = (HotkeyAction)id;
            if (Enum.IsDefined(action))
            {
                HotkeyPressed?.Invoke(action);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_sink is not null)
        {
            UnregisterAll();
            _sink.Dispose();
            _sink = null;
        }
    }
}
