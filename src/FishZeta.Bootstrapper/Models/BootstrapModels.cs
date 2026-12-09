using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace FishZeta.Bootstrapper.Models
{
    public enum CheckSeverity
    {
        Passed = 0,
        ActionRequired = 1,
        Warning = 2,
        Failed = 3
    }

    public sealed class EnvironmentCheckItem
    {
        public string Id { get; }
        public string Title { get; }
        public string Summary { get; }
        public CheckSeverity Severity { get; }

        public EnvironmentCheckItem(string id, string title, string summary, CheckSeverity severity)
        {
            Id = id;
            Title = title;
            Summary = summary;
            Severity = severity;
        }
    }

    public sealed class ExistingInstallInfo
    {
        public string InstallDirectory { get; }
        public string? InstalledVersion { get; }
        public bool IsPerMachine { get; }

        public ExistingInstallInfo(string installDirectory, string? installedVersion, bool isPerMachine)
        {
            InstallDirectory = installDirectory;
            InstalledVersion = installedVersion;
            IsPerMachine = isPerMachine;
        }
    }

    public sealed class EnvironmentCheckReport
    {
        public bool IsWindowsSupported { get; set; }
        public string OsDisplayText { get; set; } = string.Empty;
        public int OsBuildNumber { get; set; }

        public bool Is64BitOs { get; set; }

        public bool HasDotNet10DesktopRuntime { get; set; }
        public string? InstalledDotNet10Version { get; set; }

        public bool HasSufficientDiskSpace { get; set; }
        public long AvailableDiskBytes { get; set; }
        public long RequiredDiskBytes { get; set; }

        public int RunningInstanceCount { get; set; }
        public ExistingInstallInfo? ExistingInstall { get; set; }

        public List<EnvironmentCheckItem> Items { get; } = new List<EnvironmentCheckItem>();

        public bool CanProceed => IsWindowsSupported && Is64BitOs && HasSufficientDiskSpace;
    }

    [DataContract]
    public sealed class ReleaseManifest
    {
        [DataMember(Name = "version")]
        public string Version { get; set; } = string.Empty;

        [DataMember(Name = "buildVersion")]
        public string? BuildVersion { get; set; }

        [DataMember(Name = "publishedAt")]
        public string? PublishedAt { get; set; }

        [DataMember(Name = "releaseNotes")]
        public string? ReleaseNotes { get; set; }

        [DataMember(Name = "releasePageUrl")]
        public string? ReleasePageUrl { get; set; }

        [DataMember(Name = "assetName")]
        public string AssetName { get; set; } = string.Empty;

        [DataMember(Name = "downloadUrl")]
        public string DownloadUrl { get; set; } = string.Empty;

        [DataMember(Name = "sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [DataMember(Name = "sizeBytes")]
        public long SizeBytes { get; set; }

        [DataMember(Name = "deploymentMode")]
        public string? DeploymentMode { get; set; }

        [DataMember(Name = "dotnetDesktopRuntimeVersion")]
        public string? DotNetDesktopRuntimeVersion { get; set; }

        public bool RequiresDotNetDesktopRuntime =>
            !string.Equals(DeploymentMode, "self-contained", StringComparison.OrdinalIgnoreCase);

        public string DisplayVersion =>
            string.IsNullOrWhiteSpace(BuildVersion)
                ? Version
                : $"{Version} ({BuildVersion!.Trim()})";
    }

    public sealed class DotNetRuntimeReleaseInfo
    {
        public string Version { get; }
        public string DownloadUrl { get; }
        public string? ExpectedSha512 { get; }

        public DotNetRuntimeReleaseInfo(string version, string downloadUrl, string? expectedSha512)
        {
            Version = version;
            DownloadUrl = downloadUrl;
            ExpectedSha512 = expectedSha512;
        }
    }

    public enum BootstrapStepId
    {
        StopRunningInstances = 0,
        InstallDotNetRuntime = 1,
        DownloadPackage = 2,
        ExtractAndDeploy = 3,
        RegisterSystemIntegration = 4
    }

    public enum StepVisualState
    {
        Pending = 0,
        Active = 1,
        Completed = 2,
        Skipped = 3,
        Failed = 4
    }

    public sealed class InstallOptions
    {
        public string InstallDirectory { get; set; } = string.Empty;
        public string ManifestUrl { get; set; } = string.Empty;
        public bool CreateDesktopShortcut { get; set; } = true;
        public bool CreateStartMenuShortcut { get; set; } = true;
        public bool EnableAutoStart { get; set; } = false;
        public bool LaunchAfterInstall { get; set; } = true;
        public bool SandboxMode { get; set; } = false;
    }

    public sealed class UninstallOptions
    {
        public string InstallDirectory { get; set; } = string.Empty;
        public bool KeepUserData { get; set; } = true;
        public bool SandboxMode { get; set; } = false;
    }

    public sealed class TransferProgress
    {
        public long BytesReceived { get; }
        public long TotalBytes { get; }
        public double BytesPerSecond { get; }

        public double Percentage =>
            TotalBytes > 0 ? Math.Max(0.0, Math.Min(100.0, BytesReceived * 100.0 / TotalBytes)) : 0.0;

        public TransferProgress(long bytesReceived, long totalBytes, double bytesPerSecond)
        {
            BytesReceived = bytesReceived;
            TotalBytes = totalBytes;
            BytesPerSecond = bytesPerSecond;
        }
    }

    public sealed class InstallProgressUpdate
    {
        public BootstrapStepId Step { get; }
        public StepVisualState StepState { get; }
        public double OverallPercent { get; }
        public bool IsIndeterminate { get; }
        public string StatusText { get; }
        public string DetailText { get; }

        public InstallProgressUpdate(
            BootstrapStepId step,
            StepVisualState stepState,
            double overallPercent,
            bool isIndeterminate,
            string statusText,
            string detailText = "")
        {
            Step = step;
            StepState = stepState;
            OverallPercent = overallPercent;
            IsIndeterminate = isIndeterminate;
            StatusText = statusText;
            DetailText = detailText;
        }
    }

    public sealed class OperationOutcome
    {
        public bool Succeeded { get; }
        public bool Canceled { get; }
        public bool RequiresElevationRestart { get; }
        public bool RebootRecommended { get; }
        public string? InstalledDirectory { get; }
        public string? InstalledVersion { get; }
        public string? ErrorMessage { get; }

        public OperationOutcome(
            bool succeeded,
            bool canceled = false,
            bool requiresElevationRestart = false,
            bool rebootRecommended = false,
            string? installedDirectory = null,
            string? installedVersion = null,
            string? errorMessage = null)
        {
            Succeeded = succeeded;
            Canceled = canceled;
            RequiresElevationRestart = requiresElevationRestart;
            RebootRecommended = rebootRecommended;
            InstalledDirectory = installedDirectory;
            InstalledVersion = installedVersion;
            ErrorMessage = errorMessage;
        }
    }
}
