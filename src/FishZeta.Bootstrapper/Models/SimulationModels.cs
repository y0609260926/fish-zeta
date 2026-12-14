using System;
using System.Collections.Generic;
using FishZeta.Bootstrapper.Services;

namespace FishZeta.Bootstrapper.Models
{
    public enum SimulationScenario
    {
        MissingDotNet = 0,
        FreshReady = 1,
        UpgradeRunning = 2,
        RuntimeNeedsReboot = 3,
        UnsupportedOs = 4,
        LowDiskSpace = 5,
        ManifestError = 6,
        HashMismatchError = 7,
        DotNetInstallError = 8,
        BootstrapperSelfUpdate = 9
    }

    public sealed class SimulationScenarioOption
    {
        public SimulationScenario Scenario { get; }
        public string CliKey { get; }
        public string DisplayName { get; }

        public SimulationScenarioOption(SimulationScenario scenario, string cliKey, string displayName)
        {
            Scenario = scenario;
            CliKey = cliKey;
            DisplayName = displayName;
        }

        public override string ToString() => DisplayName;
    }

    public static class SimulationScenarios
    {
        public static IReadOnlyList<SimulationScenarioOption> GetAll()
        {
            return new[]
            {
                new SimulationScenarioOption(SimulationScenario.MissingDotNet, "missing-dotnet", BootstrapStrings.SimScenarioMissingDotNet),
                new SimulationScenarioOption(SimulationScenario.FreshReady, "fresh-ready", BootstrapStrings.SimScenarioFreshReady),
                new SimulationScenarioOption(SimulationScenario.UpgradeRunning, "upgrade-running", BootstrapStrings.SimScenarioUpgradeRunning),
                new SimulationScenarioOption(SimulationScenario.RuntimeNeedsReboot, "reboot", BootstrapStrings.SimScenarioReboot),
                new SimulationScenarioOption(SimulationScenario.UnsupportedOs, "unsupported-os", BootstrapStrings.SimScenarioUnsupportedOs),
                new SimulationScenarioOption(SimulationScenario.LowDiskSpace, "low-disk", BootstrapStrings.SimScenarioLowDisk),
                new SimulationScenarioOption(SimulationScenario.ManifestError, "manifest-error", BootstrapStrings.SimScenarioManifestError),
                new SimulationScenarioOption(SimulationScenario.HashMismatchError, "hash-error", BootstrapStrings.SimScenarioHashError),
                new SimulationScenarioOption(SimulationScenario.DotNetInstallError, "dotnet-error", BootstrapStrings.SimScenarioDotNetError),
                new SimulationScenarioOption(SimulationScenario.BootstrapperSelfUpdate, "self-update", BootstrapStrings.SimScenarioSelfUpdate)
            };
        }

        public static bool TryParse(string? raw, out SimulationScenario scenario)
        {
            scenario = SimulationScenario.MissingDotNet;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            switch (raw!.Trim().ToLowerInvariant())
            {
                case "missing-dotnet":
                case "missingdotnet":
                    scenario = SimulationScenario.MissingDotNet;
                    return true;
                case "fresh-ready":
                case "freshready":
                case "ready":
                    scenario = SimulationScenario.FreshReady;
                    return true;
                case "upgrade-running":
                case "upgraderunning":
                case "upgrade":
                    scenario = SimulationScenario.UpgradeRunning;
                    return true;
                case "reboot":
                case "needs-reboot":
                    scenario = SimulationScenario.RuntimeNeedsReboot;
                    return true;
                case "unsupported-os":
                case "unsupportedos":
                    scenario = SimulationScenario.UnsupportedOs;
                    return true;
                case "low-disk":
                case "lowdisk":
                    scenario = SimulationScenario.LowDiskSpace;
                    return true;
                case "manifest-error":
                case "manifesterror":
                    scenario = SimulationScenario.ManifestError;
                    return true;
                case "hash-error":
                case "hasherror":
                case "hash-mismatch":
                    scenario = SimulationScenario.HashMismatchError;
                    return true;
                case "dotnet-error":
                case "dotneterror":
                    scenario = SimulationScenario.DotNetInstallError;
                    return true;
                case "self-update":
                case "selfupdate":
                    scenario = SimulationScenario.BootstrapperSelfUpdate;
                    return true;
                default:
                    return false;
            }
        }
    }
}
