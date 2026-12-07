using System.IO;

namespace FishZeta.Interop;

internal static class DesktopPathHelper
{
    public static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return string.Empty;

        try
        {
            return Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return dir.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public static List<string> GetDesktopDirectories(IEnumerable<string>? overrideDirs = null)
    {
        var dirs = new List<string>(2);
        if (overrideDirs is not null)
        {
            foreach (var d in overrideDirs)
            {
                var norm = NormalizeDir(d);
                if (!string.IsNullOrEmpty(norm) && !dirs.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(norm);
            }
            return dirs;
        }

        var userDesktop = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        if (!string.IsNullOrEmpty(userDesktop))
            dirs.Add(userDesktop);

        var publicDesktop = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        if (!string.IsNullOrEmpty(publicDesktop) && !dirs.Contains(publicDesktop, StringComparer.OrdinalIgnoreCase))
            dirs.Add(publicDesktop);

        return dirs;
    }

    public static bool IsDirectChildOfAny(string path, IReadOnlyList<string> normalizedDirs)
    {
        var parent = NormalizeDir(Path.GetDirectoryName(path));
        if (string.IsNullOrEmpty(parent))
            return false;

        foreach (var dir in normalizedDirs)
        {
            if (!string.IsNullOrEmpty(dir) && parent.Equals(dir, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
