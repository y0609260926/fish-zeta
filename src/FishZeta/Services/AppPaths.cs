using System.IO;

namespace FishZeta.Services;

internal static class AppPaths
{
    public static string DataRoot
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FishZeta");

    public static string ConfigFile => Path.Combine(DataRoot, "config.json");
    public static string SessionLayoutSnapshotFile => Path.Combine(DataRoot, "session-layout-snapshot.json");
    public static string CrashReportFile => Path.Combine(DataRoot, "crash-report.json");
    public static string SessionMarkerFile => Path.Combine(DataRoot, "session-active.json");
    public static string BackupsDirectory => Path.Combine(DataRoot, "Backups");
    public static string LogsDirectory => Path.Combine(DataRoot, "logs");
    public static string SnapshotsDirectory => Path.Combine(DataRoot, "Snapshots");
    public static string ThumbCacheDirectory => Path.Combine(DataRoot, "ThumbCache");
    public static string UpdatesDirectory => Path.Combine(DataRoot, "Updates");
    public static string VaultDirectory => Path.Combine(DataRoot, "Vault");
    public static string WidgetCacheDirectory => Path.Combine(DataRoot, "WidgetCache");
    public static string PromoterCacheDirectory => Path.Combine(DataRoot, "Promoter");
}
