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
        foreach (var fence in config.Fences.Where(f => f.Kind == FenceKind.Virtual))
        {
            foreach (var item in fence.Items)
            {
                if (!string.IsNullOrWhiteSpace(item.Path))
                    set.Add(NormalizeKey(item.Path));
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

        foreach (var path in paths)
        {
            var key = NormalizeKey(path);
            if (savedPositions.TryGetValue(key, out var pos))
            {
                var col = Math.Max(0, (int)Math.Round((pos.X - workArea.X - margin) / cellWidth));
                var row = Math.Max(0, (int)Math.Round((pos.Y - workArea.Y - margin) / cellHeight));
                occupied.Add((col, row));
            }
        }

        var nextCol = 0;
        var nextRow = 0;

        foreach (var path in paths)
        {
            var key = NormalizeKey(path);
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
                X = workArea.X + margin + nextCol * cellWidth,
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
