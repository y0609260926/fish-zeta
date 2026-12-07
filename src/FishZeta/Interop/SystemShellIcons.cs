using System.Diagnostics;
using FishZeta.Resources;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace FishZeta.Interop;

public sealed record SystemShellIconInfo(string Clsid, string ShellUri, string DisplayName, bool VisibleByDefault);

public static class SystemShellIcons
{
    public const string ShellPrefix = "shell:::";
    public const string ThisPcClsid = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    public const string RecycleBinClsid = "{645FF040-5081-101B-9F08-00AA002F954E}";
    public const string UserFilesClsid = "{59031A47-3F72-44A7-89C5-5595FE6B30EE}";
    public const string NetworkClsid = "{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";
    public const string ControlPanelClsid = "{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}";

    internal const string HideDesktopIconsSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";

    private static readonly SystemShellIconInfo[] AllKnownIcons =
    [
        new(ThisPcClsid, $"{ShellPrefix}{ThisPcClsid}", Strings.ShellIcon_ThisPc, VisibleByDefault: true),
        new(RecycleBinClsid, $"{ShellPrefix}{RecycleBinClsid}", Strings.ShellIcon_RecycleBin, VisibleByDefault: true),
        new(UserFilesClsid, $"{ShellPrefix}{UserFilesClsid}", Environment.UserName, VisibleByDefault: false),
        new(NetworkClsid, $"{ShellPrefix}{NetworkClsid}", Strings.ShellIcon_Network, VisibleByDefault: false),
        new(ControlPanelClsid, $"{ShellPrefix}{ControlPanelClsid}", Strings.ShellIcon_ControlPanel, VisibleByDefault: false)
    ];

    public static bool IsShellVirtualPath(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           path.StartsWith(ShellPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsRecycleBin(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           path.Equals($"{ShellPrefix}{RecycleBinClsid}", StringComparison.OrdinalIgnoreCase);

    public static string ToShellParseName(string shellUri)
        => shellUri.StartsWith(ShellPrefix, StringComparison.OrdinalIgnoreCase)
            ? "::" + shellUri[ShellPrefix.Length..]
            : shellUri;

    public static string? TryGetDisplayName(string path)
    {
        var info = AllKnownIcons.FirstOrDefault(i => i.ShellUri.Equals(path, StringComparison.OrdinalIgnoreCase));
        return info?.DisplayName;
    }

    public static List<SystemShellIconInfo> GetVisibleSystemIcons()
    {
        var result = new List<SystemShellIconInfo>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(HideDesktopIconsSubKey, writable: false);
            foreach (var icon in AllKnownIcons)
            {
                var hiddenVal = key?.GetValue(icon.Clsid);
                var isVisible = hiddenVal is int intVal ? intVal == 0 : icon.VisibleByDefault;
                if (isVisible)
                    result.Add(icon);
            }
        }
        catch
        {
            result.AddRange(AllKnownIcons.Where(i => i.VisibleByDefault));
        }

        return result;
    }

    public static void Open(string shellUri)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = shellUri,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors
        }
    }

    public static void EmptyRecycleBin(IntPtr ownerHwnd)
    {
        try
        {
            var hr = PInvoke.SHEmptyRecycleBin(new HWND(ownerHwnd), null, 0);
            if (hr.Succeeded)
                ShellIconService.Current.InvalidateVirtualIcons();
        }
        catch
        {
            // Ignore cancel
        }
    }
}
