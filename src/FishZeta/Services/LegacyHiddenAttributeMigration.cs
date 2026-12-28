using System.IO;
using FishZeta.Interop;
using FishZeta.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.UI.Shell;

namespace FishZeta.Services;

/// <summary>
/// One-time startup upgrade migration helper for users upgrading from legacy versions (&lt; v1.3.11)
/// that persisted <c>FileAttributes.Hidden</c>/<c>System</c> or registry <c>HideDesktopIcons</c>
/// entries in <see cref="AppConfig.NativeHiddenAttributes"/>.
/// Strictly touches only file attributes / legacy registry keys: zero COM IFolderView calls,
/// zero position writes, zero polling or retry threads, and no runtime involvement.
/// </summary>
public static unsafe class LegacyHiddenAttributeMigration
{
    public static int CleanUpIfNeeded(
        AppConfig config,
        ILogger? logger = null,
        bool notifyShell = true)
    {
        if (config.NativeHiddenAttributes.Count == 0)
        {
            if (config.NativeIconPositions.Count > 0)
                config.NativeIconPositions.Clear();
            return 0;
        }

        var entries = config.NativeHiddenAttributes.ToList();
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touchedVirtual = false;
        var restoredCount = 0;

        foreach (var (rawPath, origVal) in entries)
        {
            var path = DesktopCanvasService.NormalizeKey(rawPath);
            if (string.IsNullOrEmpty(path))
            {
                config.NativeHiddenAttributes.Remove(rawPath);
                continue;
            }

            if (SystemShellIcons.IsShellVirtualPath(path))
            {
                if (TryRestoreVirtualIconRegistryValue(path, origVal))
                {
                    touchedVirtual = true;
                    restoredCount++;
                    config.NativeHiddenAttributes.Remove(rawPath);
                    config.NativeIconPositions.Remove(rawPath);
                }
                else if (logger is not null)
                {
                    LogMessages.LogRestoreIconFailed(logger, new IOException("Failed to write HideDesktopIcons registry value."), path);
                }
                continue;
            }

            var exists = File.Exists(path) || Directory.Exists(path);
            if (!exists)
            {
                config.NativeHiddenAttributes.Remove(rawPath);
                config.NativeIconPositions.Remove(rawPath);
                continue;
            }

            try
            {
                var current = File.GetAttributes(path);
                var orig = (FileAttributes)origVal;
                var restored = current;

                if ((orig & FileAttributes.Hidden) == 0)
                    restored &= ~FileAttributes.Hidden;
                if ((orig & FileAttributes.System) == 0)
                    restored &= ~FileAttributes.System;

                if (restored == 0)
                    restored = FileAttributes.Normal;

                if (restored != current)
                {
                    File.SetAttributes(path, restored);
                    var parent = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(parent))
                        touchedDirs.Add(parent);
                }

                restoredCount++;
                config.NativeHiddenAttributes.Remove(rawPath);
                config.NativeIconPositions.Remove(rawPath);
            }
            catch (UnauthorizedAccessException)
            {
                if (logger is not null)
                    LogMessages.LogRestorePermissionDenied(logger, path);
            }
            catch (Exception ex)
            {
                if (logger is not null)
                    LogMessages.LogRestoreIconFailed(logger, ex, path);
            }
        }

        if (config.NativeHiddenAttributes.Count == 0 && config.NativeIconPositions.Count > 0)
            config.NativeIconPositions.Clear();

        if (notifyShell)
        {
            foreach (var dir in touchedDirs)
            {
                fixed (char* pDir = dir)
                {
                    PInvoke.SHChangeNotify(
                        SHCNE_ID.SHCNE_UPDATEDIR,
                        SHCNF_FLAGS.SHCNF_PATHW | SHCNF_FLAGS.SHCNF_FLUSHNOWAIT,
                        pDir,
                        null);
                }
            }

            if (touchedVirtual)
            {
                PInvoke.SHChangeNotify(
                    SHCNE_ID.SHCNE_ASSOCCHANGED,
                    SHCNF_FLAGS.SHCNF_IDLIST | SHCNF_FLAGS.SHCNF_FLUSHNOWAIT,
                    null,
                    null);
            }
        }

        if (restoredCount > 0 && logger is not null)
            LogMessages.LogLegacyHiddenAttributesMigrated(logger, restoredCount);

        return restoredCount;
    }

    private static bool TryRestoreVirtualIconRegistryValue(string shellUri, int restoreValue)
    {
        try
        {
            var clsid = shellUri[SystemShellIcons.ShellPrefix.Length..];
            using var key = Registry.CurrentUser.CreateSubKey(SystemShellIcons.HideDesktopIconsSubKey, writable: true);
            if (key is null)
                return false;

            key.SetValue(clsid, restoreValue, RegistryValueKind.DWord);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
