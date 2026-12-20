using FishZeta.Interop;
using FishZeta.Models;

namespace FishZeta.Services;

public static class DesktopCanvasService
{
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

        foreach (var sys in SystemShellIcons.GetVisibleSystemIcons())
        {
            if (seen.Add(sys.ShellUri))
                paths.Add(sys.ShellUri);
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
