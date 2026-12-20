using FishZeta.Interop;
using FishZeta.Models;

namespace FishZeta.Services;

public static class DesktopCanvasService
{
    public const double DefaultCellWidth = 88;
    public const double DefaultCellHeight = 96;
    public const double DefaultMargin = 16;

    public static HashSet<string> CollectFencedPaths(AppConfig config)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fence in config.Fences)
        {
            if (fence.Kind == FenceKind.Virtual)
            {
                foreach (var item in fence.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Path))
                        set.Add(NormalizeKey(item.Path));
                }
            }

            if (fence.Tabs is { Count: > 0 })
            {
                foreach (var tab in fence.Tabs)
                {
                    if (tab.Kind != FenceKind.Virtual)
                        continue;

                    foreach (var item in tab.Items)
                    {
                        if (!string.IsNullOrWhiteSpace(item.Path))
                            set.Add(NormalizeKey(item.Path));
                    }
                }
            }
        }
        return set;
    }

    public static List<string> CollectAllDesktopItemPaths(AppConfig config)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (config.ShowSystemDesktopIcons)
        {
            foreach (var sys in SystemShellIcons.GetVisibleSystemIcons())
            {
                if (seen.Add(sys.ShellUri))
                    paths.Add(sys.ShellUri);
            }
        }

        foreach (var entry in AutoRuleEngine.ScanDesktopEntries(config.IncludePublicDesktop, config.NativeHiddenAttributes))
        {
            var key = NormalizeKey(entry.Path);
            if (seen.Add(key))
                paths.Add(entry.Path);
        }

        return paths;
    }

    public static List<string> FilterUncategorized(IEnumerable<string> allDesktopPaths, AppConfig config)
    {
        var fenced = CollectFencedPaths(config);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in allDesktopPaths)
        {
            var key = NormalizeKey(path);
            if (!fenced.Contains(key) && seen.Add(key))
                result.Add(path);
        }

        return result;
    }

    public static void EnsureGridPositions(
        IReadOnlyList<string> paths,
        Dictionary<string, DesktopIconPos> savedPositions,
        RectBox workArea,
        double cellWidth = DefaultCellWidth,
        double cellHeight = DefaultCellHeight,
        double margin = DefaultMargin)
    {
        var occupied = new HashSet<(int Col, int Row)>();
        var maxRows = Math.Max(1, (int)Math.Floor((workArea.Height - margin * 2) / cellHeight));
        var normalizedKeys = new string[paths.Count];
        var activeKeySet = new HashSet<string>(paths.Count, StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < paths.Count; i++)
        {
            var key = NormalizeKey(paths[i]);
            normalizedKeys[i] = key;
            activeKeySet.Add(key);
            if (savedPositions.TryGetValue(key, out var pos))
            {
                var col = Math.Max(0, (int)Math.Round((pos.X - workArea.X - margin) / cellWidth));
                var row = Math.Max(0, (int)Math.Round((pos.Y - workArea.Y - margin) / cellHeight));
                occupied.Add((col, row));
            }
        }

        // Prune stale keys for removed desktop files so DesktopIconPositions does not grow unboundedly
        if (savedPositions.Count > paths.Count + 64)
        {
            var stale = savedPositions.Keys.Where(k => !activeKeySet.Contains(k)).ToList();
            foreach (var s in stale)
                savedPositions.Remove(s);
        }

        var nextCol = 0;
        var nextRow = 0;
        var maxX = Math.Max(workArea.X + margin, workArea.Right - cellWidth);

        for (var i = 0; i < normalizedKeys.Length; i++)
        {
            var key = normalizedKeys[i];
            if (savedPositions.ContainsKey(key))
                continue;

            while (occupied.Contains((nextCol, nextRow)))
            {
                nextRow++;
                if (nextRow >= maxRows)
                {
                    nextRow = 0;
                    nextCol++;
                }
            }

            occupied.Add((nextCol, nextRow));
            savedPositions[key] = new DesktopIconPos
            {
                X = Math.Min(maxX, workArea.X + margin + nextCol * cellWidth),
                Y = workArea.Y + margin + nextRow * cellHeight
            };
        }
    }

    public static DesktopIconPos SnapToGrid(
        double x,
        double y,
        RectBox workArea,
        double cellWidth = DefaultCellWidth,
        double cellHeight = DefaultCellHeight,
        double margin = DefaultMargin)
    {
        var col = Math.Max(0, Math.Round((x - workArea.X - margin) / cellWidth));
        var row = Math.Max(0, Math.Round((y - workArea.Y - margin) / cellHeight));

        var snappedX = Math.Clamp(workArea.X + margin + col * cellWidth, workArea.X + margin, Math.Max(workArea.X + margin, workArea.Right - cellWidth));
        var snappedY = Math.Clamp(workArea.Y + margin + row * cellHeight, workArea.Y + margin, Math.Max(workArea.Y + margin, workArea.Bottom - cellHeight));

        return new DesktopIconPos { X = snappedX, Y = snappedY };
    }

    public static int ImportNativePositions(
        IReadOnlyDictionary<string, DesktopIconPos> nativePixelPositions,
        Dictionary<string, DesktopIconPos> targetCanvasPositions,
        RectBox canvasBoundsDip,
        double dpiScaleX,
        double dpiScaleY,
        double originOffsetPxX = 0,
        double originOffsetPxY = 0,
        bool overwriteExisting = false,
        double tileWidth = DefaultCellWidth,
        double tileHeight = DefaultCellHeight)
    {
        if (nativePixelPositions.Count == 0)
            return 0;

        var safeScaleX = dpiScaleX > 0.1 ? dpiScaleX : 1.0;
        var safeScaleY = dpiScaleY > 0.1 ? dpiScaleY : 1.0;
        var maxX = Math.Max(canvasBoundsDip.X, canvasBoundsDip.Right - tileWidth);
        var maxY = Math.Max(canvasBoundsDip.Y, canvasBoundsDip.Bottom - tileHeight);
        var imported = 0;

        foreach (var (rawKey, pxPos) in nativePixelPositions)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || pxPos is null)
                continue;

            var key = NormalizeKey(rawKey);
            if (string.IsNullOrEmpty(key))
                continue;

            if (!overwriteExisting && targetCanvasPositions.ContainsKey(key))
                continue;

            var dipX = Math.Clamp((pxPos.X + originOffsetPxX) / safeScaleX, canvasBoundsDip.X, maxX);
            var dipY = Math.Clamp((pxPos.Y + originOffsetPxY) / safeScaleY, canvasBoundsDip.Y, maxY);

            targetCanvasPositions[key] = new DesktopIconPos
            {
                X = Math.Round(dipX),
                Y = Math.Round(dipY)
            };
            imported++;
        }

        return imported;
    }

    public static bool MigrateIconPosition(
        Dictionary<string, DesktopIconPos> savedPositions,
        string oldPath,
        string newPath)
    {
        var oldKey = NormalizeKey(oldPath);
        var newKey = NormalizeKey(newPath);
        if (string.IsNullOrEmpty(oldKey) || string.IsNullOrEmpty(newKey))
            return false;

        if (!savedPositions.TryGetValue(oldKey, out var pos))
            return false;

        savedPositions[newKey] = pos;
        if (!oldKey.Equals(newKey, StringComparison.OrdinalIgnoreCase))
            savedPositions.Remove(oldKey);
        return true;
    }

    public static string NormalizeKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        if (SystemShellIcons.IsShellVirtualPath(path))
            return path.Trim();

        try
        {
            return System.IO.Path.GetFullPath(path.Trim()).TrimEnd('\\', '/');
        }
        catch
        {
            return path.Trim().TrimEnd('\\', '/');
        }
    }
}
