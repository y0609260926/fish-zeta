using System.Collections.Concurrent;
using System.Windows.Media;

namespace FishZeta.Services;

internal static class BrushHelper
{
    private const int MaxBrushCacheEntries = 256;

    private static readonly ConcurrentDictionary<uint, SolidColorBrush> BrushCache = new();

    public static bool TryParseColor(string? hex, out System.Windows.Media.Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        try
        {
            var parsed = System.Windows.Media.ColorConverter.ConvertFromString(hex.Trim());
            if (parsed is System.Windows.Media.Color c)
            {
                color = c;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static System.Windows.Media.Color ParseColor(string hex, System.Windows.Media.Color fallback)
        => TryParseColor(hex, out var parsed) ? parsed : fallback;

    public static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var key = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        if (BrushCache.TryGetValue(key, out var cached))
            return cached;

        if (BrushCache.Count >= MaxBrushCacheEntries)
        {
            var toRemove = BrushCache.Count / 2;
            foreach (var existingKey in BrushCache.Keys)
            {
                BrushCache.TryRemove(existingKey, out _);
                if (--toRemove <= 0)
                    break;
            }
        }

        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return BrushCache.GetOrAdd(key, brush);
    }

    public static SolidColorBrush CreateSolidBrush(string hex, System.Windows.Media.Color fallback)
    {
        var color = ParseColor(hex, fallback);
        return CreateFrozenBrush(color);
    }

    public static SolidColorBrush CreateTintedBrush(string hex, double opacity)
    {
        var fallback = System.Windows.Media.Color.FromRgb(32, 32, 32);
        var color = ParseColor(hex, fallback);
        var alpha = (byte)Math.Clamp(Math.Round(opacity * 255), 0, 255);
        return CreateFrozenBrush(System.Windows.Media.Color.FromArgb(alpha, color.R, color.G, color.B));
    }
}
