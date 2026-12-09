using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FishZeta.Bootstrapper.Models;
using Microsoft.Win32;

namespace FishZeta.Bootstrapper.Services
{
    public sealed class EnvironmentCheckService
    {
        public const int MinimumWindowsBuild = 19041;
        public const int RequiredDotNetMajor = 10;
        public const long RequiredDiskBytesWithRuntime = 150L * 1024L * 1024L;
        public const long RequiredDiskBytesNeedsRuntime = 450L * 1024L * 1024L;
        public const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FishZeta";

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OSVERSIONINFOEXW
        {
            public int dwOSVersionInfoSize;
            public int dwMajorVersion;
            public int dwMinorVersion;
            public int dwBuildNumber;
            public int dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szCSDVersion;
            public ushort wServicePackMajor;
            public ushort wServicePackMinor;
            public ushort wSuiteMask;
            public byte wProductType;
            public byte wReserved;
        }

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern int RtlGetVersion(ref OSVERSIONINFOEXW versionInfo);

        public static string GetDefaultInstallDirectory()
        {
            var existing = DetectExistingInstall();
            if (existing != null && !string.IsNullOrWhiteSpace(existing.InstallDirectory))
                return existing.InstallDirectory;

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "Programs", "FishZeta");
        }

        public EnvironmentCheckReport RunChecks(string? targetInstallDirectory = null)
        {
            var report = new EnvironmentCheckReport();

            // 1. OS version
            var (major, minor, build, displayName) = DetectWindowsVersion();
            report.OsBuildNumber = build;
            report.IsWindowsSupported = major > 10 || (major == 10 && build >= MinimumWindowsBuild);
            report.OsDisplayText = displayName;
            report.Items.Add(new EnvironmentCheckItem(
                "os",
                BootstrapStrings.CheckOsTitle,
                report.IsWindowsSupported ? displayName : $"{displayName} — {BootstrapStrings.CheckOsUnsupported}",
                report.IsWindowsSupported ? CheckSeverity.Passed : CheckSeverity.Failed));

            // 2. Architecture
            report.Is64BitOs = Environment.Is64BitOperatingSystem;
            report.Items.Add(new EnvironmentCheckItem(
                "arch",
                BootstrapStrings.CheckArchTitle,
                report.Is64BitOs ? BootstrapStrings.CheckArchX64 : BootstrapStrings.CheckArchUnsupported,
                report.Is64BitOs ? CheckSeverity.Passed : CheckSeverity.Failed));

            // 3. .NET 10 Desktop Runtime (x64)
            var dotNetVersion = DetectDotNet10DesktopRuntime();
            report.HasDotNet10DesktopRuntime = !string.IsNullOrWhiteSpace(dotNetVersion);
            report.InstalledDotNet10Version = dotNetVersion;
            report.Items.Add(new EnvironmentCheckItem(
                "dotnet10",
                BootstrapStrings.CheckDotNetTitle,
                report.HasDotNet10DesktopRuntime
                    ? string.Format(BootstrapStrings.CheckDotNetInstalledFmt, dotNetVersion)
                    : BootstrapStrings.CheckDotNetMissing,
                report.HasDotNet10DesktopRuntime ? CheckSeverity.Passed : CheckSeverity.ActionRequired));

            // 4. Disk space
            var checkDir = string.IsNullOrWhiteSpace(targetInstallDirectory)
                ? GetDefaultInstallDirectory()
                : targetInstallDirectory!;
            var requiredBytes = report.HasDotNet10DesktopRuntime
                ? RequiredDiskBytesWithRuntime
                : RequiredDiskBytesNeedsRuntime;
            report.RequiredDiskBytes = requiredBytes;
            report.AvailableDiskBytes = TryGetAvailableDiskBytes(checkDir);
            report.HasSufficientDiskSpace = report.AvailableDiskBytes < 0 || report.AvailableDiskBytes >= requiredBytes;

            var diskSummary = report.AvailableDiskBytes >= 0
                ? string.Format(
                    report.HasSufficientDiskSpace ? BootstrapStrings.CheckDiskOkFmt : BootstrapStrings.CheckDiskLowFmt,
                    BootstrapStrings.FormatBytes(report.AvailableDiskBytes),
                    BootstrapStrings.FormatBytes(requiredBytes))
                : BootstrapStrings.CheckDiskTitle;

            report.Items.Add(new EnvironmentCheckItem(
                "disk",
                BootstrapStrings.CheckDiskTitle,
                diskSummary,
                report.HasSufficientDiskSpace ? CheckSeverity.Passed : CheckSeverity.Failed));

            // 5. Existing installation & running processes
            report.ExistingInstall = DetectExistingInstall();
            report.RunningInstanceCount = CountRunningFishZetaProcesses();

            var installText = report.ExistingInstall != null
                ? string.Format(
                    BootstrapStrings.CheckInstallUpgradeFmt,
                    string.IsNullOrWhiteSpace(report.ExistingInstall.InstalledVersion)
                        ? "?"
                        : "v" + report.ExistingInstall.InstalledVersion)
                : BootstrapStrings.CheckInstallFresh;

            if (report.RunningInstanceCount > 0)
                installText += BootstrapStrings.CheckInstallRunningSuffix;

            report.Items.Add(new EnvironmentCheckItem(
                "state",
                BootstrapStrings.CheckInstallStateTitle,
                installText,
                report.RunningInstanceCount > 0 ? CheckSeverity.Warning : CheckSeverity.Passed));

            return report;
        }

        public static (int Major, int Minor, int Build, string DisplayText) DetectWindowsVersion()
        {
            var major = Environment.OSVersion.Version.Major;
            var minor = Environment.OSVersion.Version.Minor;
            var build = Environment.OSVersion.Version.Build;

            try
            {
                var info = new OSVERSIONINFOEXW { dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOEXW)) };
                if (RtlGetVersion(ref info) == 0 && info.dwMajorVersion > 0)
                {
                    major = info.dwMajorVersion;
                    minor = info.dwMinorVersion;
                    build = info.dwBuildNumber;
                }
            }
            catch
            {
                // Fall back to Environment.OSVersion
            }

            string? releaseTag = null;
            try
            {
                using (var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    releaseTag = key?.GetValue("DisplayVersion") as string
                                 ?? key?.GetValue("ReleaseId") as string;
                }
            }
            catch
            {
                // Non-fatal
            }

            var osName = major == 10 && build >= 22000
                ? "Windows 11"
                : (major == 10 ? "Windows 10" : $"Windows {major}.{minor}");

            var display = !string.IsNullOrWhiteSpace(releaseTag)
                ? $"{osName} {releaseTag} (Build {build})"
                : $"{osName} (Build {build})";

            return (major, minor, build, display);
        }

        public static string? DetectDotNet10DesktopRuntime()
        {
            var candidateRoots = CollectDotNetRootDirectories();
            var detectedVersions = new List<string>();

            foreach (var root in candidateRoots)
            {
                var desktopDir = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
                var netCoreDir = Path.Combine(root, "shared", "Microsoft.NETCore.App");
                if (!Directory.Exists(desktopDir))
                    continue;

                var hasNetCore10 = Directory.Exists(netCoreDir) &&
                                   Directory.GetDirectories(netCoreDir)
                                       .Select(Path.GetFileName)
                                       .Any(name => TryParseDotNetMajor(name, out var m) && m == RequiredDotNetMajor);

                foreach (var versionDir in Directory.GetDirectories(desktopDir))
                {
                    var folderName = Path.GetFileName(versionDir);
                    if (!TryParseDotNetMajor(folderName, out var major) || major != RequiredDotNetMajor)
                        continue;

                    // Verify folder actually contains runtime binaries rather than an orphaned empty folder.
                    var hasRuntimeMarker =
                        File.Exists(Path.Combine(versionDir, "WindowsBase.dll")) ||
                        File.Exists(Path.Combine(versionDir, "Microsoft.WindowsDesktop.App.deps.json"));

                    if (hasRuntimeMarker && hasNetCore10 && folderName != null)
                        detectedVersions.Add(folderName);
                }
            }

            var best = FindHighestVersionForMajor(detectedVersions, RequiredDotNetMajor);
            if (!string.IsNullOrWhiteSpace(best))
                return best;

            // Secondary check: registry sharedfx list (handles non-standard layouts)
            var regVersions = ReadDotNetSharedFxVersionsFromRegistry("Microsoft.WindowsDesktop.App");
            return FindHighestVersionForMajor(regVersions, RequiredDotNetMajor);
        }

        internal static List<string> CollectDotNetRootDirectories()
        {
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddIfExists(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return;
                try
                {
                    var full = Path.GetFullPath(path!.Trim().TrimEnd('\\'));
                    if (Directory.Exists(full) && seen.Add(full))
                        roots.Add(full);
                }
                catch
                {
                    // Ignore malformed env/registry paths
                }
            }

            AddIfExists(Environment.GetEnvironmentVariable("DOTNET_ROOT(x64)"));
            AddIfExists(Environment.GetEnvironmentVariable("DOTNET_ROOT"));

            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view)
                        .OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64"))
                    {
                        AddIfExists(key?.GetValue("InstallLocation") as string);
                    }
                }
                catch
                {
                    // Ignore registry access failures
                }
            }

            // On 64-bit process, ProgramFiles is C:\Program Files; also handle ProgramW6432 fallback.
            AddIfExists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
            var programW6432 = Environment.GetEnvironmentVariable("ProgramW6432");
            if (!string.IsNullOrWhiteSpace(programW6432))
                AddIfExists(Path.Combine(programW6432, "dotnet"));

            return roots;
        }

        private static IEnumerable<string> ReadDotNetSharedFxVersionsFromRegistry(string frameworkName)
        {
            var results = new List<string>();
            var subPath = @"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\" + frameworkName;

            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view).OpenSubKey(subPath))
                    {
                        if (key == null)
                            continue;
                        foreach (var valueName in key.GetValueNames())
                        {
                            if (!string.IsNullOrWhiteSpace(valueName))
                                results.Add(valueName.Trim());
                        }
                    }
                }
                catch
                {
                    // Ignore registry read errors
                }
            }

            return results;
        }

        internal static bool TryParseDotNetMajor(string? rawVersion, out int major)
        {
            major = 0;
            if (string.IsNullOrWhiteSpace(rawVersion))
                return false;

            var trimmed = rawVersion!.Trim();
            var dotIdx = trimmed.IndexOf('.');
            if (dotIdx <= 0)
                return false;

            return int.TryParse(trimmed.Substring(0, dotIdx), out major) && major >= 0;
        }

        internal static string? FindHighestVersionForMajor(IEnumerable<string> rawVersions, int requiredMajor)
        {
            string? bestRaw = null;
            Version? bestCore = null;
            var bestIsStable = false;

            foreach (var raw in rawVersions)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var trimmed = raw.Trim();
                var dashIdx = trimmed.IndexOf('-');
                var coreText = dashIdx >= 0 ? trimmed.Substring(0, dashIdx) : trimmed;
                var isStable = dashIdx < 0;

                if (!Version.TryParse(coreText, out var parsed) || parsed.Major != requiredMajor)
                    continue;

                var normalized = new Version(
                    Math.Max(0, parsed.Major),
                    Math.Max(0, parsed.Minor),
                    Math.Max(0, parsed.Build),
                    Math.Max(0, parsed.Revision));

                if (bestCore == null)
                {
                    bestCore = normalized;
                    bestIsStable = isStable;
                    bestRaw = trimmed;
                    continue;
                }

                var cmp = normalized.CompareTo(bestCore);
                if (cmp > 0 || (cmp == 0 && isStable && !bestIsStable))
                {
                    bestCore = normalized;
                    bestIsStable = isStable;
                    bestRaw = trimmed;
                }
            }

            return bestRaw;
        }

        public static ExistingInstallInfo? DetectExistingInstall()
        {
            // 1. Check per-user uninstall registration first, then per-machine.
            var perUser = ReadExistingInstallFromRegistry(RegistryHive.CurrentUser, isPerMachine: false);
            if (perUser != null)
                return perUser;

            var perMachine = ReadExistingInstallFromRegistry(RegistryHive.LocalMachine, isPerMachine: true);
            if (perMachine != null)
                return perMachine;

            // 2. Fallback: check default local install directory.
            var defaultDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "FishZeta");
            var exePath = Path.Combine(defaultDir, "FishZeta.exe");
            if (File.Exists(exePath))
            {
                var version = TryReadFileVersion(exePath);
                return new ExistingInstallInfo(defaultDir, version, isPerMachine: false);
            }

            return null;
        }

        private static ExistingInstallInfo? ReadExistingInstallFromRegistry(RegistryHive hive, bool isPerMachine)
        {
            try
            {
                using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var key = baseKey.OpenSubKey(UninstallRegistrySubKey))
                {
                    if (key == null)
                        return null;

                    var location = key.GetValue("InstallLocation") as string;
                    if (string.IsNullOrWhiteSpace(location))
                        return null;

                    var trimmedDir = location!.Trim().TrimEnd('\\');
                    if (!Directory.Exists(trimmedDir) && !File.Exists(Path.Combine(trimmedDir, "FishZeta.exe")))
                        return null;

                    var version = key.GetValue("DisplayVersion") as string;
                    if (string.IsNullOrWhiteSpace(version))
                        version = TryReadFileVersion(Path.Combine(trimmedDir, "FishZeta.exe"));

                    return new ExistingInstallInfo(trimmedDir, version, isPerMachine);
                }
            }
            catch
            {
                return null;
            }
        }

        private static string? TryReadFileVersion(string exePath)
        {
            try
            {
                if (!File.Exists(exePath))
                    return null;
                var info = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(info.ProductVersion))
                {
                    var plusIdx = info.ProductVersion.IndexOf('+');
                    return plusIdx > 0 ? info.ProductVersion.Substring(0, plusIdx) : info.ProductVersion;
                }
                return info.FileVersion;
            }
            catch
            {
                return null;
            }
        }

        public static long TryGetAvailableDiskBytes(string path)
        {
            try
            {
                var fullPath = Path.GetFullPath(path);
                var root = Path.GetPathRoot(fullPath);
                if (string.IsNullOrWhiteSpace(root))
                    return -1;

                var drive = new DriveInfo(root);
                return drive.IsReady ? drive.AvailableFreeSpace : -1;
            }
            catch
            {
                return -1;
            }
        }

        public static int CountRunningFishZetaProcesses()
        {
            try
            {
                var procs = Process.GetProcessesByName("FishZeta");
                try
                {
                    return procs.Length;
                }
                finally
                {
                    foreach (var p in procs)
                        p.Dispose();
                }
            }
            catch
            {
                return 0;
            }
        }
    }
}
