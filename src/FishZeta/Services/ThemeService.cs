using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using FishZeta.Interop;
using FishZeta.Views;
using Microsoft.Win32;
using MediaColor = System.Windows.Media.Color;

namespace FishZeta.Services;

public sealed class ThemeService : IDisposable
{
    private const string PersonalizeRegPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string DarkDictUri = "Themes/Dark.xaml";
    private const string LightDictUri = "Themes/Light.xaml";

    // Canonical Win11 Fluent neutral fence palettes
    public const string DefaultDarkBgHex = "#202020";
    public const string DefaultDarkHeaderHex = "#272727";
    public const string DefaultDarkTextHex = "#FFFFFF";
    public const string DefaultDarkBorderHex = "#1FFFFFFF";

    public const string DefaultLightBgHex = "#F3F3F3";
    public const string DefaultLightHeaderHex = "#EAEAEA";
    public const string DefaultLightTextHex = "#1B1B1B";
    public const string DefaultLightBorderHex = "#1F000000";

    private static ThemeService? _current;
    public static ThemeService? Current => _current;

    private bool _initialized;
    private bool _disposed;
    private bool _isLightTheme;
    private bool _isTaskbarLight;
    private Models.ThemePreference _preference = Models.ThemePreference.System;
    private MediaColor _accentColor = MediaColor.FromRgb(0, 120, 212);
    private ResourceDictionary? _activePaletteDict;

    public bool IsLightTheme => _initialized ? _isLightTheme : ResolveIsLightTheme(ReadSystemAppsUseLightTheme());
    public bool IsTaskbarLight => _initialized ? _isTaskbarLight : ReadSystemTaskbarUsesLightTheme();
    public Models.ThemePreference Preference => _preference;

    public void SetPreference(Models.ThemePreference preference)
    {
        if (!Enum.IsDefined(preference))
            preference = Models.ThemePreference.System;
        if (_preference == preference && _initialized)
            return;
        _preference = preference;
        if (_initialized)
            ApplySystemTheme(force: false);
    }

    private bool ResolveIsLightTheme(bool systemAppsLight) => _preference switch
    {
        Models.ThemePreference.Light => true,
        Models.ThemePreference.Dark => false,
        _ => systemAppsLight
    };

    public event EventHandler? ThemeChanged;

    public static bool IsCurrentLightTheme => _current?.IsLightTheme ?? ReadSystemAppsUseLightTheme();
    public static bool IsCurrentTaskbarLight => _current?.IsTaskbarLight ?? ReadSystemTaskbarUsesLightTheme();
    public static MediaColor CurrentAccentColor => _current?._accentColor ?? ReadSystemAccentColor();

    public static (string BgHex, string HeaderHex, string TextHex, string BorderHex) GetDefaultFenceAppearance(bool? isLightOverride = null)
    {
        var isLight = isLightOverride ?? IsCurrentLightTheme;
        return isLight
            ? (DefaultLightBgHex, DefaultLightHeaderHex, DefaultLightTextHex, DefaultLightBorderHex)
            : (DefaultDarkBgHex, DefaultDarkHeaderHex, DefaultDarkTextHex, DefaultDarkBorderHex);
    }

    public void Initialize()
    {
        if (_initialized)
            return;

        _initialized = true;
        _current = this;

        ApplySystemTheme(force: true);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void ApplySystemTheme(bool force = false)
    {
        var (sysAppsLight, isTaskbarLight) = ReadSystemPersonalizeFlags();
        var isLight = ResolveIsLightTheme(sysAppsLight);
        var accent = ReadSystemAccentColor();

        if (!force && isLight == _isLightTheme && isTaskbarLight == _isTaskbarLight && accent == _accentColor)
            return;

        var modeChanged = force || isLight != _isLightTheme;
        var taskbarChanged = isTaskbarLight != _isTaskbarLight;
        var accentChanged = accent != _accentColor;
        _isLightTheme = isLight;
        _isTaskbarLight = isTaskbarLight;
        _accentColor = accent;

        var app = System.Windows.Application.Current;
        if (app is null)
            return;

        // Fast path: accent-only or taskbar-only change does not need full palette reload or screenshot crossfade
        if (!modeChanged)
        {
            ApplyAccentResources(app.Resources, accent, isLight);
            if (taskbarChanged || accentChanged)
                ThemeChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var crossFade = force ? ThemeCrossFade.Session.Empty : ThemeCrossFade.CaptureVisibleWindows(app);
        try
        {
            try
            {
                app.ThemeMode = isLight ? ThemeMode.Light : ThemeMode.Dark;
            }
            catch
            {
                // Fallback gracefully if OS/WPF rejects ThemeMode change
            }

            SwapPaletteDictionary(app, isLight);
            ApplyAccentResources(app.Resources, accent, isLight);

            foreach (Window win in app.Windows)
            {
                DesktopHostHelper.RefreshWindowTheme(win, isLight);
            }

            ThemeChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            crossFade.PlayAndRelease(durationMs: 200);
        }
    }

    private void SwapPaletteDictionary(System.Windows.Application app, bool isLight)
    {
        var targetUri = new Uri(isLight ? LightDictUri : DarkDictUri, UriKind.Relative);
        var merged = app.Resources.MergedDictionaries;

        var existingIndex = -1;
        if (_activePaletteDict is not null)
        {
            existingIndex = merged.IndexOf(_activePaletteDict);
        }
        else
        {
            for (var i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString;
                if (src is not null &&
                    (src.EndsWith(DarkDictUri, StringComparison.OrdinalIgnoreCase) ||
                     src.EndsWith(LightDictUri, StringComparison.OrdinalIgnoreCase)))
                {
                    existingIndex = i;
                    break;
                }
            }
        }

        var nextDict = new ResourceDictionary { Source = targetUri };
        if (existingIndex >= 0)
            merged[existingIndex] = nextDict;
        else
            merged.Insert(0, nextDict);

        _activePaletteDict = nextDict;
    }

    private static void ApplyAccentResources(ResourceDictionary resources, MediaColor baseAccent, bool isLight)
    {
        // In Dark mode, WinUI 3 uses a lightened accent (AccentLight2) for high contrast on #202020;
        // in Light mode, WinUI 3 uses a slightly darkened accent (AccentDark1) for contrast on #F3F3F3.
        var primary = isLight ? AdjustLuminance(baseAccent, -0.10) : AdjustLuminance(baseAccent, 0.24);
        var hover = isLight ? AdjustLuminance(primary, -0.06) : AdjustLuminance(primary, 0.08);
        var pressed = isLight ? AdjustLuminance(primary, -0.14) : AdjustLuminance(primary, -0.10);
        var textAccent = isLight ? AdjustLuminance(baseAccent, -0.22) : AdjustLuminance(baseAccent, 0.36);
        var onAccent = GetRelativeLuminance(primary) > 0.42
            ? MediaColor.FromRgb(0, 0, 0)
            : MediaColor.FromRgb(255, 255, 255);
        var switchGripOn = GetRelativeLuminance(primary) > 0.55
            ? AdjustLuminance(primary, -0.25)
            : primary;

        resources["AccentBrush"] = BrushHelper.CreateFrozenBrush(primary);
        resources["AccentHoverBrush"] = BrushHelper.CreateFrozenBrush(hover);
        resources["AccentPressedBrush"] = BrushHelper.CreateFrozenBrush(pressed);
        resources["AccentTextBrush"] = BrushHelper.CreateFrozenBrush(textAccent);
        resources["AccentOnColorTextBrush"] = BrushHelper.CreateFrozenBrush(onAccent);
        resources["AccentSubtleFillBrush"] = BrushHelper.CreateFrozenBrush(MediaColor.FromArgb(isLight ? (byte)36 : (byte)46, primary.R, primary.G, primary.B));
        resources["AccentSubtleHoverFillBrush"] = BrushHelper.CreateFrozenBrush(MediaColor.FromArgb(isLight ? (byte)52 : (byte)66, primary.R, primary.G, primary.B));
        resources["AccentSubtleBorderBrush"] = BrushHelper.CreateFrozenBrush(MediaColor.FromArgb(isLight ? (byte)110 : (byte)135, primary.R, primary.G, primary.B));
        resources["SwitchThumbGripOnBrush"] = BrushHelper.CreateFrozenBrush(switchGripOn);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed)
            return;

        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;

        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_disposed)
                ApplySystemTheme();
        });
    }

    private static (bool AppsLight, bool TaskbarLight) ReadSystemPersonalizeFlags()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegPath);
            var apps = key?.GetValue("AppsUseLightTheme") is int a && a != 0;
            var sys = key?.GetValue("SystemUsesLightTheme") is int s && s != 0;
            return (apps, sys);
        }
        catch
        {
            return (false, false);
        }
    }

    public static bool ReadSystemAppsUseLightTheme()
        => ReadSystemPersonalizeFlags().AppsLight;

    public static bool ReadSystemTaskbarUsesLightTheme()
        => ReadSystemPersonalizeFlags().TaskbarLight;

    public static MediaColor ReadSystemAccentColor()
    {
        try
        {
            var c = SystemParameters.WindowGlassColor;
            if (c.A > 0 && !(c.R == 0 && c.G == 0 && c.B == 0) && !(c.R == 255 && c.G == 255 && c.B == 255))
                return MediaColor.FromRgb(c.R, c.G, c.B);
        }
        catch
        {
            // Fallback to Windows default blue
        }

        return MediaColor.FromRgb(0, 120, 212);
    }

    private static MediaColor AdjustLuminance(MediaColor c, double delta)
    {
        if (delta >= 0)
        {
            var r = (byte)Math.Clamp(Math.Round(c.R + (255 - c.R) * delta), 0, 255);
            var g = (byte)Math.Clamp(Math.Round(c.G + (255 - c.G) * delta), 0, 255);
            var b = (byte)Math.Clamp(Math.Round(c.B + (255 - c.B) * delta), 0, 255);
            return MediaColor.FromRgb(r, g, b);
        }
        else
        {
            var factor = 1.0 + delta;
            var r = (byte)Math.Clamp(Math.Round(c.R * factor), 0, 255);
            var g = (byte)Math.Clamp(Math.Round(c.G * factor), 0, 255);
            var b = (byte)Math.Clamp(Math.Round(c.B * factor), 0, 255);
            return MediaColor.FromRgb(r, g, b);
        }
    }

    private static double GetRelativeLuminance(MediaColor c)
    {
        static double Linearize(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        if (ReferenceEquals(_current, this))
            _current = null;
    }
}
