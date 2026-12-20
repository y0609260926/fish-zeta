using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FishZeta.Bootstrapper.Interop
{
    public static class ShellInterop
    {
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        public static void NotifyShellIconChange()
        {
            try
            {
                const int ShcneAssocChanged = 0x08000000;
                const uint ShcnfIdList = 0x0000;
                SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);
            }
            catch
            {
                // Non-fatal
            }
        }

        public static void ApplyModernWindowChrome(Window window, bool isDark)
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero)
                    return;

                var darkValue = isDark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkValue, sizeof(int));

                var cornerPref = DwmwcpRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));
            }
            catch
            {
                // Older Windows 10 builds may not support DWMWA_WINDOW_CORNER_PREFERENCE.
            }
        }

        public static void CreateShortcut(
            string shortcutPath,
            string targetPath,
            string workingDirectory,
            string description,
            string? iconLocation = null)
        {
            var dir = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                return;

            object? shell = null;
            object? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                if (shell == null)
                    return;

                dynamic dynShell = shell;
                shortcut = dynShell.CreateShortcut(shortcutPath);
                if (shortcut == null)
                    return;

                dynamic dynShortcut = shortcut;
                dynShortcut.TargetPath = targetPath;
                dynShortcut.WorkingDirectory = workingDirectory;
                dynShortcut.Description = description;
                dynShortcut.IconLocation = string.IsNullOrWhiteSpace(iconLocation)
                    ? targetPath + ",0"
                    : iconLocation;
                dynShortcut.Save();
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut))
                    Marshal.ReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell))
                    Marshal.ReleaseComObject(shell);
            }
        }

        public static string? PickFolder(Window? owner, string initialPath, string description)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                dialog.Description = description;
                dialog.ShowNewFolderButton = true;
                if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
                    dialog.SelectedPath = initialPath;

                var ownerHandle = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
                var result = ownerHandle != IntPtr.Zero
                    ? dialog.ShowDialog(new Win32WindowAdapter(ownerHandle))
                    : dialog.ShowDialog();

                return result == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath)
                    ? dialog.SelectedPath
                    : null;
            }
        }

        private sealed class Win32WindowAdapter : System.Windows.Forms.IWin32Window
        {
            public IntPtr Handle { get; }
            public Win32WindowAdapter(IntPtr handle) => Handle = handle;
        }
    }
}
