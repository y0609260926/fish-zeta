using System;
using System.Collections.Generic;
using System.Text;

namespace FishZeta.Bootstrapper.Services
{
    public sealed class CommandLineOptions
    {
        public bool IsUninstall { get; set; }
        public bool IsUninstallWorker { get; set; }
        public bool Quiet { get; set; }
        public bool AutoInstall { get; set; }
        public bool KeepUserData { get; set; } = true;
        public bool CreateDesktopShortcut { get; set; } = true;
        public bool CreateStartMenuShortcut { get; set; } = true;
        public bool EnableAutoStart { get; set; }
        public bool LaunchAfterInstall { get; set; } = true;
        public string? InstallDirectory { get; set; }
        public string? ManifestUrl { get; set; }
        public int WaitPid { get; set; }
        public bool Simulate { get; set; }
        public string? SimulationScenarioKey { get; set; }
        public bool Sandbox { get; set; }
        public bool SkipSelfUpdate { get; set; }
        public bool IsSelfUpdateWorker { get; set; }
        public bool IsSelfUpdateApply { get; set; }
        public string? SelfUpdateTargetPath { get; set; }

        public static CommandLineOptions Parse(string[]? args)
        {
            var opts = new CommandLineOptions();
            if (args == null || args.Length == 0)
                return opts;

            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (string.IsNullOrWhiteSpace(arg))
                    continue;

                if (arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    opts.IsUninstall = true;
                }
                else if (arg.Equals("--uninstall-worker", StringComparison.OrdinalIgnoreCase))
                {
                    opts.IsUninstall = true;
                    opts.IsUninstallWorker = true;
                }
                else if (arg.Equals("--quiet", StringComparison.OrdinalIgnoreCase) || arg.Equals("/S", StringComparison.OrdinalIgnoreCase))
                {
                    opts.Quiet = true;
                }
                else if (arg.Equals("--auto-install", StringComparison.OrdinalIgnoreCase))
                {
                    opts.AutoInstall = true;
                }
                else if (arg.Equals("--remove-data", StringComparison.OrdinalIgnoreCase))
                {
                    opts.KeepUserData = false;
                }
                else if (arg.Equals("--keep-data", StringComparison.OrdinalIgnoreCase))
                {
                    opts.KeepUserData = true;
                }
                else if (arg.Equals("--no-desktop-shortcut", StringComparison.OrdinalIgnoreCase))
                {
                    opts.CreateDesktopShortcut = false;
                }
                else if (arg.Equals("--no-start-menu", StringComparison.OrdinalIgnoreCase))
                {
                    opts.CreateStartMenuShortcut = false;
                }
                else if (arg.Equals("--auto-start", StringComparison.OrdinalIgnoreCase))
                {
                    opts.EnableAutoStart = true;
                }
                else if (arg.Equals("--no-launch", StringComparison.OrdinalIgnoreCase))
                {
                    opts.LaunchAfterInstall = false;
                }
                else if (arg.Equals("--install-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    opts.InstallDirectory = args[++i];
                }
                else if (arg.Equals("--manifest", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    opts.ManifestUrl = args[++i];
                }
                else if (arg.Equals("--wait-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out var pid) && pid > 0)
                        opts.WaitPid = pid;
                }
                else if (arg.Equals("--simulate", StringComparison.OrdinalIgnoreCase) || arg.Equals("--dev", StringComparison.OrdinalIgnoreCase))
                {
                    opts.Simulate = true;
                }
                else if (arg.Equals("--sim-scenario", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    opts.Simulate = true;
                    opts.SimulationScenarioKey = args[++i];
                }
                else if (arg.Equals("--sandbox", StringComparison.OrdinalIgnoreCase))
                {
                    opts.Sandbox = true;
                }
                else if (arg.Equals("--skip-self-update", StringComparison.OrdinalIgnoreCase))
                {
                    opts.SkipSelfUpdate = true;
                }
                else if (arg.Equals("--self-update-worker", StringComparison.OrdinalIgnoreCase))
                {
                    opts.IsSelfUpdateWorker = true;
                    opts.SkipSelfUpdate = true;
                }
                else if (arg.Equals("--apply-self-update", StringComparison.OrdinalIgnoreCase))
                {
                    opts.IsSelfUpdateApply = true;
                }
                else if (arg.Equals("--self-update-target", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    opts.SelfUpdateTargetPath = args[++i];
                }
            }

            return opts;
        }

        public string ToArgumentString()
        {
            var parts = new List<string>();
            if (IsUninstallWorker)
                parts.Add("--uninstall-worker");
            else if (IsUninstall)
                parts.Add("--uninstall");

            if (Quiet)
                parts.Add("--quiet");
            if (AutoInstall)
                parts.Add("--auto-install");
            if (!KeepUserData)
                parts.Add("--remove-data");
            if (!CreateDesktopShortcut)
                parts.Add("--no-desktop-shortcut");
            if (!CreateStartMenuShortcut)
                parts.Add("--no-start-menu");
            if (EnableAutoStart)
                parts.Add("--auto-start");
            if (!LaunchAfterInstall)
                parts.Add("--no-launch");
            if (!string.IsNullOrWhiteSpace(InstallDirectory))
                parts.Add("--install-dir " + QuoteArg(InstallDirectory!));
            if (!string.IsNullOrWhiteSpace(ManifestUrl))
                parts.Add("--manifest " + QuoteArg(ManifestUrl!));
            if (WaitPid > 0)
                parts.Add("--wait-pid " + WaitPid);
            if (Simulate)
                parts.Add("--simulate");
            if (!string.IsNullOrWhiteSpace(SimulationScenarioKey))
                parts.Add("--sim-scenario " + QuoteArg(SimulationScenarioKey!));
            if (Sandbox)
                parts.Add("--sandbox");
            if (IsSelfUpdateApply)
                parts.Add("--apply-self-update");
            if (!string.IsNullOrWhiteSpace(SelfUpdateTargetPath))
                parts.Add("--self-update-target " + QuoteArg(SelfUpdateTargetPath!));
            if (IsSelfUpdateWorker)
                parts.Add("--self-update-worker");
            if (SkipSelfUpdate)
                parts.Add("--skip-self-update");

            return string.Join(" ", parts);
        }

        public CommandLineOptions Clone()
        {
            return new CommandLineOptions
            {
                IsUninstall = IsUninstall,
                IsUninstallWorker = IsUninstallWorker,
                Quiet = Quiet,
                AutoInstall = AutoInstall,
                KeepUserData = KeepUserData,
                CreateDesktopShortcut = CreateDesktopShortcut,
                CreateStartMenuShortcut = CreateStartMenuShortcut,
                EnableAutoStart = EnableAutoStart,
                LaunchAfterInstall = LaunchAfterInstall,
                InstallDirectory = InstallDirectory,
                ManifestUrl = ManifestUrl,
                WaitPid = WaitPid,
                Simulate = Simulate,
                SimulationScenarioKey = SimulationScenarioKey,
                Sandbox = Sandbox,
                SkipSelfUpdate = SkipSelfUpdate,
                IsSelfUpdateWorker = IsSelfUpdateWorker,
                IsSelfUpdateApply = IsSelfUpdateApply,
                SelfUpdateTargetPath = SelfUpdateTargetPath
            };
        }

        internal static string QuoteArg(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "\"\"";

            var trimmed = value.TrimEnd('\\');
            // Preserve drive root like C:\
            if (trimmed.Length == 2 && trimmed[1] == ':')
                trimmed += "\\\\";
            else
                trimmed = value.EndsWith("\\", StringComparison.Ordinal) ? value + "\\" : value;

            var sb = new StringBuilder(trimmed.Length + 2);
            sb.Append('"');
            sb.Append(trimmed.Replace("\"", "\\\""));
            sb.Append('"');
            return sb.ToString();
        }
    }
}
