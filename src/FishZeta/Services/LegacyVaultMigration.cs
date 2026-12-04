using System.IO;
using FishZeta.Models;

namespace FishZeta.Services;

/// <summary>
/// One-time migration safety helper: if any files were previously moved into
/// %LocalAppData%\FishZeta\Vault by an earlier version, restore them back onto the
/// user's Desktop without data loss and update fence references to point back to Desktop.
/// </summary>
public static class LegacyVaultMigration
{
    public static int MigrateBackToDesktopIfNeeded(AppConfig config)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var vaultRoot = Path.Combine(localAppData, "FishZeta", "Vault");
        if (!Directory.Exists(vaultRoot))
            return 0;

        var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var restored = 0;
        var pathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var fenceDir in Directory.EnumerateDirectories(vaultRoot))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(fenceDir).ToList())
                {
                    var isDir = Directory.Exists(entry);
                    var name = Path.GetFileName(entry);
                    var dest = FileOperationHelper.GetUniquePath(desktopDir, name, isDir);
                    try
                    {
                        MoveEntry(entry, dest, isDir);
                        pathMap[entry] = dest;
                        restored++;
                    }
                    catch
                    {
                        // Leave untouched if currently locked
                    }
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(fenceDir).Any())
                        Directory.Delete(fenceDir);
                }
                catch { }
            }

            if (!Directory.EnumerateFileSystemEntries(vaultRoot).Any())
                Directory.Delete(vaultRoot);
        }
        catch
        {
            // Ignore top-level IO issues
        }

        if (pathMap.Count > 0)
        {
            foreach (var fence in config.Fences.Where(f => f.Kind == FenceKind.Virtual))
            {
                foreach (var item in fence.Items)
                {
                    if (pathMap.TryGetValue(item.Path, out var newPath))
                        item.Path = newPath;
                }
            }
        }

        return restored;
    }

    private static void MoveEntry(string source, string destination, bool isDir)
    {
        var sameRoot = string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase);
        if (isDir)
        {
            if (sameRoot)
            {
                Directory.Move(source, destination);
            }
            else
            {
                FileOperationHelper.CopyDirectoryRecursive(source, destination);
                Directory.Delete(source, recursive: true);
            }
        }
        else
        {
            File.Move(source, destination, overwrite: false);
        }
    }
}
