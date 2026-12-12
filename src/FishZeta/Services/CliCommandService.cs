using System.CommandLine;
using System.IO;
using FishZeta.Resources;

namespace FishZeta.Services;

public enum CliMode
{
    NormalGui = 0,
    Restore = 1,
    Watchdog = 2,
    RemoteCommand = 3,
    HelpOrError = 4,
    ApplyUpdate = 5,
    CrashWarning = 6
}

public sealed record CliParseOutcome(
    CliMode Mode,
    int ParentPid = 0,
    string GracefulEventName = "",
    string? RemoteCommand = null,
    string? RemoteArg = null,
    int ExitCode = 0,
    string? UpdateSourceDir = null,
    string? UpdateTargetDir = null,
    bool UpdateIsDelta = false,
    string? UpdateDeleteListPath = null);

public static class CliCommandService
{
    public static CliParseOutcome Parse(string[] args, TextWriter? output = null, TextWriter? error = null)
    {
        if (args.Length == 0)
            return new CliParseOutcome(CliMode.NormalGui);

        if (CrashRecoveryService.TryParseWatchdogArgs(args, out var parentPid, out var gracefulEventName))
        {
            return new CliParseOutcome(
                CliMode.Watchdog,
                ParentPid: parentPid,
                GracefulEventName: gracefulEventName);
        }

        if (CrashRecoveryService.TryParseCrashWarningArgs(args, out var crashParentPid))
        {
            return new CliParseOutcome(
                CliMode.CrashWarning,
                ParentPid: crashParentPid);
        }

        if (UpdateApplierService.TryParseApplyUpdateArgs(
                args,
                out var updateParentPid,
                out var updateSourceDir,
                out var updateTargetDir,
                out var updateIsDelta,
                out var updateDeleteListPath))
        {
            return new CliParseOutcome(
                CliMode.ApplyUpdate,
                ParentPid: updateParentPid,
                UpdateSourceDir: updateSourceDir,
                UpdateTargetDir: updateTargetDir,
                UpdateIsDelta: updateIsDelta,
                UpdateDeleteListPath: updateDeleteListPath);
        }

        CliParseOutcome? outcome = null;

        var root = new RootCommand(Strings.Cli_RootDescription);
        var restoreOption = new Option<bool>(CrashRecoveryService.RestoreArg)
        {
            Description = Strings.Cli_RestoreDescription
        };
        root.Add(restoreOption);
        root.SetAction(pr =>
        {
            outcome = pr.GetValue(restoreOption)
                ? new CliParseOutcome(CliMode.Restore)
                : new CliParseOutcome(CliMode.NormalGui);
            return 0;
        });

        AddSimpleRemoteCommand(root, "toggle", Strings.Cli_ToggleDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "show", Strings.Cli_ShowDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "hide", Strings.Cli_HideDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "organize", Strings.Cli_OrganizeDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "search", Strings.Cli_SearchDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "rollup", Strings.Cli_RollUpDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "lock", Strings.Cli_LockDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "next-page", Strings.Cli_NextPageDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "prev-page", Strings.Cli_PrevPageDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "peek", "Toggle edge-docked / peek fences above active windows", cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "status", "Query running FishZeta status as JSON", cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "list-fences", "List active fences", cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "undo", Strings.Cli_UndoDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));
        AddSimpleRemoteCommand(root, "redo", Strings.Cli_RedoDescription, cmd => outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: cmd));

        var goPageCmd = new Command("go-page", "Switch directly to a 1-based desktop page number");
        var pageArg = new Argument<int>("page") { Description = "1-based page number (1-9)" };
        goPageCmd.Add(pageArg);
        goPageCmd.SetAction(pr =>
        {
            outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: "go-page", RemoteArg: pr.GetValue(pageArg).ToString());
            return 0;
        });
        root.Add(goPageCmd);

        var focusCmd = new Command("focus", "Focus and highlight a fence by title");
        var focusArg = new Argument<string>("title") { Description = "Fence title" };
        focusCmd.Add(focusArg);
        focusCmd.SetAction(pr =>
        {
            outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: "focus", RemoteArg: pr.GetValue(focusArg));
            return 0;
        });
        root.Add(focusCmd);

        var restoreBackupCmd = new Command("restore-backup", "Restore a layout backup by name or filename");
        var backupTargetArg = new Argument<string>("name") { Description = "Backup name or filename" };
        restoreBackupCmd.Add(backupTargetArg);
        restoreBackupCmd.SetAction(pr =>
        {
            outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: "restore-backup", RemoteArg: pr.GetValue(backupTargetArg));
            return 0;
        });
        root.Add(restoreBackupCmd);

        var restoreCmd = new Command("restore", Strings.Cli_RestoreDescription);
        restoreCmd.SetAction(_ =>
        {
            outcome = new CliParseOutcome(CliMode.Restore);
            return 0;
        });
        root.Add(restoreCmd);

        var backupCmd = new Command("backup", Strings.Cli_BackupDescription);
        var backupNameOpt = new Option<string?>("--name", "-n")
        {
            Description = Strings.Cli_BackupNameOptionDescription
        };
        backupCmd.Add(backupNameOpt);
        backupCmd.SetAction(pr =>
        {
            outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: "backup", RemoteArg: pr.GetValue(backupNameOpt));
            return 0;
        });
        root.Add(backupCmd);

        var exportDiagCmd = new Command("export-diagnostics", Strings.Cli_ExportDiagnosticsDescription);
        var exportOutOpt = new Option<string?>("--output", "-o")
        {
            Description = Strings.Cli_ExportDiagnosticsOutputOptionDescription
        };
        exportDiagCmd.Add(exportOutOpt);
        exportDiagCmd.SetAction(pr =>
        {
            outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: "export-diagnostics", RemoteArg: pr.GetValue(exportOutOpt));
            return 0;
        });
        root.Add(exportDiagCmd);

        var clearCacheCmd = new Command("clear-cache", Strings.Cli_ClearCacheDescription);
        var clearDiskOpt = new Option<bool>("--disk")
        {
            Description = Strings.Cli_ClearCacheDiskOptionDescription
        };
        clearCacheCmd.Add(clearDiskOpt);
        clearCacheCmd.SetAction(pr =>
        {
            var arg = pr.GetValue(clearDiskOpt) ? "disk" : null;
            outcome = new CliParseOutcome(CliMode.RemoteCommand, RemoteCommand: "clear-cache", RemoteArg: arg);
            return 0;
        });
        root.Add(clearCacheCmd);

        var invocationConfig = new InvocationConfiguration
        {
            Output = output ?? Console.Out,
            Error = error ?? Console.Error,
            EnableDefaultExceptionHandler = false
        };

        var parseResult = root.Parse(args);
        var exitCode = parseResult.Invoke(invocationConfig);
        return outcome ?? new CliParseOutcome(CliMode.HelpOrError, ExitCode: exitCode);
    }

    private static void AddSimpleRemoteCommand(RootCommand root, string name, string description, Action<string> onMatched)
    {
        var cmd = new Command(name, description);
        cmd.SetAction(_ =>
        {
            onMatched(name);
            return 0;
        });
        root.Add(cmd);
    }
}
