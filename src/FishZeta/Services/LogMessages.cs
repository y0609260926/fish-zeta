using System.Windows;
using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

internal static partial class LogMessages
{
    [LoggerMessage(EventId = 1000, Level = LogLevel.Information, Message = "FishZeta starting up.")]
    public static partial void LogStartingUp(ILogger logger);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Critical, Message = "Unhandled UI exception; restoring native desktop icons.")]
    public static partial void LogUnhandledUiException(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Critical, Message = "Unhandled domain exception; restoring native desktop icons.")]
    public static partial void LogUnhandledDomainException(ILogger logger, Exception? ex);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Information, Message = "Windows session ending ({Reason}); saving config and restoring desktop icons.")]
    public static partial void LogSessionEnding(ILogger logger, ReasonSessionEnding reason);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Information, Message = "FishZeta shutting down.")]
    public static partial void LogShuttingDown(ILogger logger);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning, Message = "Failed to load config from {Path}; falling back to defaults.")]
    public static partial void LogConfigLoadFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Information, Message = "Skipped redundant auto-backup; layout hash {Hash} unchanged.")]
    public static partial void LogBackupDeduplicated(ILogger logger, string hash);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Warning, Message = "Skipping unreadable backup file {File}")]
    public static partial void LogUnreadableBackup(ILogger logger, Exception ex, string file);

    [LoggerMessage(EventId = 1008, Level = LogLevel.Information, Message = "Migrated {Count} legacy vault files back to Desktop.")]
    public static partial void LogLegacyVaultMigrated(ILogger logger, int count);

    [LoggerMessage(EventId = 1009, Level = LogLevel.Information, Message = "Explorer restarted; re-applying desktop layer and icon state.")]
    public static partial void LogExplorerRestarted(ILogger logger);

    [LoggerMessage(EventId = 1010, Level = LogLevel.Information, Message = "FenceManager initialized with {FenceCount} fences (HideFencedNative={HideNative}).")]
    public static partial void LogManagerInitialized(ILogger logger, int fenceCount, bool hideNative);

    [LoggerMessage(EventId = 1012, Level = LogLevel.Information, Message = "Restored hidden native desktop icons.")]
    public static partial void LogRestoredHiddenIcons(ILogger logger);

    [LoggerMessage(EventId = 1013, Level = LogLevel.Information, Message = "Restored native Windows desktop icons visibility.")]
    public static partial void LogRestoredDesktopVisibility(ILogger logger);

    [LoggerMessage(EventId = 1014, Level = LogLevel.Information, Message = "Organized {Added} desktop entries across {Created} new fences.")]
    public static partial void LogDesktopOrganized(ILogger logger, int added, int created);

    [LoggerMessage(EventId = 1015, Level = LogLevel.Error, Message = "Failed to save config immediately.")]
    public static partial void LogImmediateSaveFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1016, Level = LogLevel.Warning, Message = "Debounced config save failed.")]
    public static partial void LogDebouncedSaveFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1017, Level = LogLevel.Warning, Message = "Public desktop item requires elevation to hide attribute: {Path}")]
    public static partial void LogPublicDesktopAccessDenied(ILogger logger, string path);

    [LoggerMessage(EventId = 1018, Level = LogLevel.Warning, Message = "Failed to hide native desktop icon for {Path}")]
    public static partial void LogHideIconFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 1019, Level = LogLevel.Warning, Message = "Insufficient permissions to restore attribute for {Path}")]
    public static partial void LogRestorePermissionDenied(ILogger logger, string path);

    [LoggerMessage(EventId = 1020, Level = LogLevel.Warning, Message = "Failed to restore native desktop icon for {Path}")]
    public static partial void LogRestoreIconFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 1027, Level = LogLevel.Information, Message = "Started zero-polling crash watchdog process (PID={WatchdogPid}).")]
    public static partial void LogWatchdogStarted(ILogger logger, int watchdogPid);

    [LoggerMessage(EventId = 1028, Level = LogLevel.Warning, Message = "Failed to start crash watchdog process.")]
    public static partial void LogWatchdogStartFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1029, Level = LogLevel.Information, Message = "Watchdog observed graceful exit for parent PID={ParentPid}.")]
    public static partial void LogWatchdogGracefulExitObserved(ILogger logger, int parentPid);

    [LoggerMessage(EventId = 1030, Level = LogLevel.Warning, Message = "Watchdog detected abnormal termination of parent PID={ParentPid}; releasing hidden desktop icons.")]
    public static partial void LogWatchdogAbnormalExitDetected(ILogger logger, int parentPid);

    [LoggerMessage(EventId = 1031, Level = LogLevel.Information, Message = "Standalone recovery restore completed (RestoredAny={RestoredAny}).")]
    public static partial void LogStandaloneRestoreCompleted(ILogger logger, bool restoredAny);

    [LoggerMessage(EventId = 1032, Level = LogLevel.Warning, Message = "Failed to load layout backup from {File}")]
    public static partial void LogBackupLoadFailed(ILogger logger, Exception ex, string file);

    [LoggerMessage(EventId = 1033, Level = LogLevel.Information, Message = "Registered global hotkey {Shortcut} ({Action}).")]
    public static partial void LogGlobalHotkeyRegistered(ILogger logger, string shortcut, string action);

    [LoggerMessage(EventId = 1034, Level = LogLevel.Warning, Message = "Failed to register global hotkey {Shortcut} ({Action}); it may already be in use by another application.")]
    public static partial void LogGlobalHotkeyFailed(ILogger logger, string shortcut, string action);

    [LoggerMessage(EventId = 1035, Level = LogLevel.Information, Message = "Saved manual desktop icon layout snapshot ({Count} icons).")]
    public static partial void LogDesktopLayoutSnapshotSaved(ILogger logger, int count);

    [LoggerMessage(EventId = 1036, Level = LogLevel.Information, Message = "Restored manual desktop icon layout snapshot: applied={Applied}/{Saved}.")]
    public static partial void LogDesktopLayoutSnapshotRestored(ILogger logger, int applied, int saved);

    [LoggerMessage(EventId = 1037, Level = LogLevel.Warning, Message = "Background task '{Operation}' failed.")]
    public static partial void LogBackgroundTaskFailed(ILogger logger, Exception ex, string operation);

    [LoggerMessage(EventId = 1038, Level = LogLevel.Warning, Message = "Backup content hash mismatch in {File} (expected={Expected}, actual={Actual}).")]
    public static partial void LogBackupHashMismatch(ILogger logger, string file, string expected, string actual);

    [LoggerMessage(EventId = 1039, Level = LogLevel.Debug, Message = "Skipped config disk write for sequence {Sequence}; content hash unchanged.")]
    public static partial void LogConfigSaveSkippedUnchanged(ILogger logger, long? sequence);

    [LoggerMessage(EventId = 1040, Level = LogLevel.Warning, Message = "FileSystemWatcher error for '{Key}' ({Path}).")]
    public static partial void LogPortalWatcherError(ILogger logger, Exception ex, string key, string path);

    [LoggerMessage(EventId = 1041, Level = LogLevel.Information, Message = "Rebuilt FileSystemWatcher for '{Key}' ({Path}).")]
    public static partial void LogPortalWatcherRebuilt(ILogger logger, string key, string path);

    [LoggerMessage(EventId = 1042, Level = LogLevel.Warning, Message = "Shell context menu operation failed.")]
    public static partial void LogShellContextMenuFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1043, Level = LogLevel.Warning, Message = "File operation '{Operation}' failed for {Path}.")]
    public static partial void LogFileOperationFailed(ILogger logger, Exception ex, string operation, string path);

    [LoggerMessage(EventId = 1044, Level = LogLevel.Warning, Message = "Startup registry operation failed (Enable={Enabled}).")]
    public static partial void LogStartupRegistryFailed(ILogger logger, Exception ex, bool enabled);

    [LoggerMessage(EventId = 1045, Level = LogLevel.Debug, Message = "Thumbnail extraction failed for {Path}.")]
    public static partial void LogThumbnailExtractionFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 1046, Level = LogLevel.Information, Message = "Cleared icon/thumbnail caches (IncludeDisk={IncludeDisk}).")]
    public static partial void LogIconCacheCleared(ILogger logger, bool includeDisk);

    [LoggerMessage(EventId = 1047, Level = LogLevel.Debug, Message = "Compacted memory icon cache by {Percentage:P0} (Remaining={RemainingCount}).")]
    public static partial void LogIconCacheCompacted(ILogger logger, double percentage, long remainingCount);

    [LoggerMessage(EventId = 1048, Level = LogLevel.Information, Message = "Registered Shell change notification listener.")]
    public static partial void LogShellChangeNotifyRegistered(ILogger logger);

    [LoggerMessage(EventId = 1049, Level = LogLevel.Debug, Message = "Received Shell change notification event 0x{EventId:X} ({Path}).")]
    public static partial void LogShellChangeNotifyReceived(ILogger logger, uint eventId, string path);

    [LoggerMessage(EventId = 1050, Level = LogLevel.Information, Message = "Exported diagnostics archive to {Path}.")]
    public static partial void LogDiagnosticsExported(ILogger logger, string path);

    [LoggerMessage(EventId = 1051, Level = LogLevel.Debug, Message = "{Operation} completed in {ElapsedMs:F1} ms.")]
    public static partial void LogOperationTiming(ILogger logger, string operation, double elapsedMs);

    [LoggerMessage(EventId = 1052, Level = LogLevel.Information, Message = "Started single-instance IPC pipe server '{PipeName}'.")]
    public static partial void LogIpcServerStarted(ILogger logger, string pipeName);

    [LoggerMessage(EventId = 1053, Level = LogLevel.Information, Message = "Executed IPC command '{Command}' (Arg={Arg}, Ok={Ok}).")]
    public static partial void LogIpcCommandExecuted(ILogger logger, string command, string? arg, bool ok);

    [LoggerMessage(EventId = 1054, Level = LogLevel.Debug, Message = "Interactive toast notification fallback or error: {Reason}")]
    public static partial void LogToastFallback(ILogger logger, string reason);

    [LoggerMessage(EventId = 1055, Level = LogLevel.Information, Message = "Checking for updates from {FeedUrl} (Current={CurrentVersion}, Manual={IsManual}).")]
    public static partial void LogUpdateCheckStarted(ILogger logger, string feedUrl, string currentVersion, bool isManual);

    [LoggerMessage(EventId = 1056, Level = LogLevel.Information, Message = "Update available: {RemoteVersion} (Current={CurrentVersion}).")]
    public static partial void LogUpdateAvailable(ILogger logger, string remoteVersion, string currentVersion);

    [LoggerMessage(EventId = 1057, Level = LogLevel.Information, Message = "Application is already up to date (Current={CurrentVersion}, Remote={RemoteVersion}).")]
    public static partial void LogUpdateUpToDate(ILogger logger, string currentVersion, string remoteVersion);

    [LoggerMessage(EventId = 1058, Level = LogLevel.Warning, Message = "Update check failed for {FeedUrl}.")]
    public static partial void LogUpdateCheckFailed(ILogger logger, Exception ex, string feedUrl);

    [LoggerMessage(EventId = 1059, Level = LogLevel.Information, Message = "Downloading update package {AssetName} from {DownloadUrl}.")]
    public static partial void LogUpdateDownloadStarted(ILogger logger, string assetName, string downloadUrl);

    [LoggerMessage(EventId = 1060, Level = LogLevel.Warning, Message = "Update package SHA-256 mismatch for {AssetName} (Expected={Expected}, Actual={Actual}).")]
    public static partial void LogUpdateHashMismatch(ILogger logger, string assetName, string expected, string actual);

    [LoggerMessage(EventId = 1061, Level = LogLevel.Information, Message = "Staged verified update {Version} at {StagingDir}.")]
    public static partial void LogUpdateStaged(ILogger logger, string version, string stagingDir);

    [LoggerMessage(EventId = 1062, Level = LogLevel.Information, Message = "Launching update applier {UpdaterPath} (Elevated={Elevated}).")]
    public static partial void LogUpdateApplierLaunched(ILogger logger, string updaterPath, bool elevated);

    [LoggerMessage(EventId = 1063, Level = LogLevel.Information, Message = "Update applier copied {FilesCopied} files into {TargetDir}.")]
    public static partial void LogUpdateApplySucceeded(ILogger logger, int filesCopied, string targetDir);

    [LoggerMessage(EventId = 1064, Level = LogLevel.Error, Message = "Update applier failed for {TargetDir} (RolledBack={RolledBack}).")]
    public static partial void LogUpdateApplyFailed(ILogger logger, Exception ex, string targetDir, bool rolledBack);

    [LoggerMessage(EventId = 1065, Level = LogLevel.Warning, Message = "Delta patch from {FromBuild} failed ({Reason}); falling back to full package.")]
    public static partial void LogUpdateDeltaFallback(ILogger logger, string fromBuild, string reason);

    [LoggerMessage(EventId = 1066, Level = LogLevel.Information, Message = "Repaired stale startup registry path from '{OldPath}' to '{NewPath}'.")]
    public static partial void LogStartupPathRepaired(ILogger logger, string oldPath, string newPath);

    [LoggerMessage(EventId = 1067, Level = LogLevel.Error, Message = "Update applier {UpdaterPath} exited prematurely with code 0x{ExitCode:X8}; aborting shutdown.")]
    public static partial void LogUpdateApplierPrematureExit(ILogger logger, string updaterPath, int exitCode);

    [LoggerMessage(EventId = 1068, Level = LogLevel.Error, Message = "Update applier aborted before applying files: {Reason}")]
    public static partial void LogUpdateApplyAborted(ILogger logger, string reason);

    [LoggerMessage(EventId = 1069, Level = LogLevel.Error, Message = "Update download or staging failed for {Version}.")]
    public static partial void LogUpdateDownloadFailed(ILogger logger, Exception ex, string version);

    [LoggerMessage(EventId = 1070, Level = LogLevel.Warning, Message = "Recorded crash report ({Kind}, PID={ProcessId}, Restored={DesktopIconsRestored}).")]
    public static partial void LogCrashReportRecorded(ILogger logger, string kind, int processId, bool desktopIconsRestored);

    [LoggerMessage(EventId = 1071, Level = LogLevel.Warning, Message = "Watchdog displayed abnormal exit warning for parent PID={ParentPid} (Action={Action}).")]
    public static partial void LogWatchdogCrashWarningShown(ILogger logger, int parentPid, string action);

    [LoggerMessage(EventId = 1072, Level = LogLevel.Warning, Message = "Detected pending crash report from previous session ({Kind}, PID={ProcessId}, ImmediateShown={ImmediateShown}).")]
    public static partial void LogPreviousCrashDetected(ILogger logger, string kind, int processId, bool immediateShown);

    [LoggerMessage(EventId = 1073, Level = LogLevel.Warning, Message = "Watchdog process (PID={WatchdogPid}) exited prematurely; attempting restart {Attempt}/{MaxAttempts}.")]
    public static partial void LogWatchdogExitedPrematurely(ILogger logger, int watchdogPid, int attempt, int maxAttempts);

    [LoggerMessage(EventId = 1074, Level = LogLevel.Error, Message = "Session-ending step '{Step}' failed.")]
    public static partial void LogSessionEndingStepFailed(ILogger logger, Exception ex, string step);

    [LoggerMessage(EventId = 1075, Level = LogLevel.Warning, Message = "Icon extraction failed for {Path}.")]
    public static partial void LogIconExtractionFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 1076, Level = LogLevel.Debug, Message = "Failed to extract icon index {IconIndex} from image list {ShilSize}.")]
    public static partial void LogImageListIconFailed(ILogger logger, Exception ex, int iconIndex, int shilSize);

    [LoggerMessage(EventId = 1077, Level = LogLevel.Information, Message = "DESKTOP_LIFECYCLE {Payload}")]
    public static partial void LogDesktopLifecycleEvent(ILogger logger, string payload);

    [LoggerMessage(EventId = 1078, Level = LogLevel.Warning, Message = "Cross-process layout state lock timed out after {TimeoutMs} ms; proceeding with atomic file replacement.")]
    public static partial void LogCrossProcessLockTimeout(ILogger logger, int timeoutMs);

    [LoggerMessage(EventId = 1079, Level = LogLevel.Debug, Message = "Desktop shell operation warning during {Operation}.")]
    public static partial void LogDesktopShellWarning(ILogger logger, Exception ex, string operation);

    [LoggerMessage(EventId = 1080, Level = LogLevel.Information, Message = "Attached native desktop filter hook ({DllPath}, hidden={HiddenCount}, state={State}, host={HostClass}, explorerPid={ExplorerPid}).")]
    public static partial void LogShellHookAttached(ILogger logger, string dllPath, int hiddenCount, string state, string hostClass, uint explorerPid);

    [LoggerMessage(EventId = 1081, Level = LogLevel.Information, Message = "Detached native desktop filter hook (Confirmed={Confirmed}).")]
    public static partial void LogShellHookDetached(ILogger logger, bool confirmed);

    [LoggerMessage(EventId = 1082, Level = LogLevel.Warning, Message = "Native desktop filter DLL not found at {DllPath}; desktop icon hiding and hooks are unavailable.")]
    public static partial void LogShellHookDllMissing(ILogger logger, string dllPath);

    [LoggerMessage(EventId = 1083, Level = LogLevel.Warning, Message = "Native desktop icon filter operation failed during {Operation}.")]
    public static partial void LogShellHookOperationFailed(ILogger logger, Exception ex, string operation);

    [LoggerMessage(EventId = 1084, Level = LogLevel.Warning, Message = "Concertante hook diagnostic ({Context}): {Details}")]
    public static partial void LogShellHookDiagnosticFailure(ILogger logger, string context, string details);

    [LoggerMessage(EventId = 1085, Level = LogLevel.Warning, Message = "Timed out waiting for explorer.exe to confirm hook detach for DefView 0x{DefViewHwnd:X}.")]
    public static partial void LogShellHookDetachTimeout(ILogger logger, long defViewHwnd);

    [LoggerMessage(EventId = 1086, Level = LogLevel.Information, Message = "One-time legacy hidden attribute migration cleaned {RestoredCount} entries.")]
    public static partial void LogLegacyHiddenAttributesMigrated(ILogger logger, int restoredCount);

    [LoggerMessage(EventId = 1087, Level = LogLevel.Information, Message = "Promoter sync completed (Status={Status}, Revision={Revision}, Festivals={Festivals}, Menus={Menus}, Tips={Tips}, Warnings={Warnings}).")]
    public static partial void LogPromoterSyncCompleted(ILogger logger, string status, string revision, int festivals, int menus, int tips, int warnings);

    [LoggerMessage(EventId = 1088, Level = LogLevel.Warning, Message = "Promoter sync failed: {Reason}")]
    public static partial void LogPromoterSyncFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 1089, Level = LogLevel.Warning, Message = "Blocked unsafe or unknown promoter action (Kind={Kind}, Target={Target}).")]
    public static partial void LogPromoterActionBlocked(ILogger logger, string kind, string? target);
}
