using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace FishZeta.Bootstrapper.Services
{
    public static class BootstrapThemeService
    {
        public static bool IsLightTheme { get; private set; }

        public static void ApplySystemTheme(ResourceDictionary resources)
        {
            IsLightTheme = ReadSystemAppsUseLightTheme();
            var accent = ReadSystemAccentColor(IsLightTheme);

            if (IsLightTheme)
            {
                SetBrush(resources, "SurfaceWindowBrush", "#F3F3F3");
                SetBrush(resources, "SurfaceCardBrush", "#CCFFFFFF");
                SetBrush(resources, "SurfaceCardSecondaryBrush", "#0A000000");
                SetBrush(resources, "SurfaceSectionBrush", "#A6FFFFFF");
                SetBrush(resources, "SurfaceWellBrush", "#0A000000");
                SetBrush(resources, "CardBorderBrush", "#1F000000");
                SetBrush(resources, "DividerStrokeBrush", "#18000000");
                SetBrush(resources, "ControlFillDefaultBrush", "#F6F6F6");
                SetBrush(resources, "ControlFillSecondaryBrush", "#EAEAEA");
                SetBrush(resources, "ControlStrokeDefaultBrush", "#28000000");
                SetBrush(resources, "SubtleFillHoverBrush", "#12000000");
                SetBrush(resources, "InputBgBrush", "#FFFFFF");
                SetBrush(resources, "InputBorderBrush", "#24000000");
                SetBrush(resources, "InputBottomBorderBrush", "#8A000000");
                SetBrush(resources, "TextPrimaryBrush", "#EB000000");
                SetBrush(resources, "TextSecondaryBrush", "#AD000000");
                SetBrush(resources, "TextMutedBrush", "#85000000");
                SetBrush(resources, "StatusSuccessBgBrush", "#DFF6DD");
                SetBrush(resources, "StatusSuccessFgBrush", "#0F7B0F");
                SetBrush(resources, "StatusWarningBgBrush", "#FFF4CE");
                SetBrush(resources, "StatusWarningFgBrush", "#9D5D00");
                SetBrush(resources, "StatusDangerBgBrush", "#FDE7E9");
                SetBrush(resources, "StatusDangerFgBrush", "#C42B1C");
                SetBrush(resources, "StatusDangerButtonBgBrush", "#C42B1C");
                SetBrush(resources, "StatusDangerButtonHoverBrush", "#D13B2C");
            }
            else
            {
                SetBrush(resources, "SurfaceWindowBrush", "#202020");
                SetBrush(resources, "SurfaceCardBrush", "#12FFFFFF");
                SetBrush(resources, "SurfaceCardSecondaryBrush", "#0CFFFFFF");
                SetBrush(resources, "SurfaceSectionBrush", "#0EFFFFFF");
                SetBrush(resources, "SurfaceWellBrush", "#26000000");
                SetBrush(resources, "CardBorderBrush", "#20FFFFFF");
                SetBrush(resources, "DividerStrokeBrush", "#1CFFFFFF");
                SetBrush(resources, "ControlFillDefaultBrush", "#1EFFFFFF");
                SetBrush(resources, "ControlFillSecondaryBrush", "#2AFFFFFF");
                SetBrush(resources, "ControlStrokeDefaultBrush", "#2CFFFFFF");
                SetBrush(resources, "SubtleFillHoverBrush", "#1CFFFFFF");
                SetBrush(resources, "InputBgBrush", "#18FFFFFF");
                SetBrush(resources, "InputBorderBrush", "#28FFFFFF");
                SetBrush(resources, "InputBottomBorderBrush", "#9EFFFFFF");
                SetBrush(resources, "TextPrimaryBrush", "#FFFFFF");
                SetBrush(resources, "TextSecondaryBrush", "#D4FFFFFF");
                SetBrush(resources, "TextMutedBrush", "#A3FFFFFF");
                SetBrush(resources, "StatusSuccessBgBrush", "#393D1B");
                SetBrush(resources, "StatusSuccessFgBrush", "#6CCB5F");
                SetBrush(resources, "StatusWarningBgBrush", "#433519");
                SetBrush(resources, "StatusWarningFgBrush", "#FCE100");
                SetBrush(resources, "StatusDangerBgBrush", "#442726");
                SetBrush(resources, "StatusDangerFgBrush", "#FF99A4");
                SetBrush(resources, "StatusDangerButtonBgBrush", "#9E2A2B");
                SetBrush(resources, "StatusDangerButtonHoverBrush", "#B83234");
            }

            // Compute accent shades with accessible foreground contrast
            var accentAdjusted = IsLightTheme ? Darken(accent, 0.08) : Lighten(accent, 0.18);
            var accentHover = IsLightTheme ? Lighten(accentAdjusted, 0.10) : Lighten(accentAdjusted, 0.12);
            var accentPressed = IsLightTheme ? Darken(accentAdjusted, 0.12) : Darken(accentAdjusted, 0.12);
            var accentOnText = GetRelativeLuminance(accentAdjusted) > 0.42 ? Colors.Black : Colors.White;

            SetColorBrush(resources, "AccentBrush", accentAdjusted);
            SetColorBrush(resources, "AccentHoverBrush", accentHover);
            SetColorBrush(resources, "AccentPressedBrush", accentPressed);
            SetColorBrush(resources, "AccentOnColorTextBrush", accentOnText);
            SetColorBrush(resources, "AccentSubtleFillBrush", Color.FromArgb(44, accentAdjusted.R, accentAdjusted.G, accentAdjusted.B));
        }

        private static bool ReadSystemAppsUseLightTheme()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var val = key?.GetValue("AppsUseLightTheme");
                    if (val is int intVal)
                        return intVal != 0;
                }
            }
            catch { }

            return false;
        }

        private static Color ReadSystemAccentColor(bool isLight)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                {
                    var raw = key?.GetValue("AccentColor");
                    if (raw is int abgr)
                    {
                        var r = (byte)(abgr & 0xFF);
                        var g = (byte)((abgr >> 8) & 0xFF);
                        var b = (byte)((abgr >> 16) & 0xFF);
                        return Color.FromRgb(r, g, b);
                    }
                }
            }
            catch { }

            return isLight ? Color.FromRgb(0, 95, 184) : Color.FromRgb(96, 205, 255);
        }

        private static void SetBrush(ResourceDictionary resources, string key, string hex)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            SetColorBrush(resources, key, color);
        }

        private static void SetColorBrush(ResourceDictionary resources, string key, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }

        private static Color Lighten(Color c, double factor)
        {
            return Color.FromRgb(
                (byte)Math.Min(255, c.R + (255 - c.R) * factor),
                (byte)Math.Min(255, c.G + (255 - c.G) * factor),
                (byte)Math.Min(255, c.B + (255 - c.B) * factor));
        }

        private static Color Darken(Color c, double factor)
        {
            return Color.FromRgb(
                (byte)Math.Max(0, c.R * (1.0 - factor)),
                (byte)Math.Max(0, c.G * (1.0 - factor)),
                (byte)Math.Max(0, c.B * (1.0 - factor)));
        }

        private static double GetRelativeLuminance(Color c)
        {
            double Linear(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        }
    }
}
