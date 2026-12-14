using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;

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

        [DataMember(Name = "bootstrapper")]
        public BootstrapperManifest? Bootstrapper { get; set; }

        public bool RequiresDotNetDesktopRuntime =>
            !string.Equals(DeploymentMode, "self-contained", StringComparison.OrdinalIgnoreCase);

        public string DisplayVersion =>
            string.IsNullOrWhiteSpace(BuildVersion)
                ? Version
                : $"{Version} ({BuildVersion!.Trim()})";
    }

    [DataContract]
    public sealed class BootstrapperManifest
    {
        [DataMember(Name = "version")]
        public string Version { get; set; } = string.Empty;

        [DataMember(Name = "buildVersion")]
        public string? BuildVersion { get; set; }

        [DataMember(Name = "assetName")]
        public string? AssetName { get; set; }

        [DataMember(Name = "downloadUrl")]
        public string DownloadUrl { get; set; } = string.Empty;

        [DataMember(Name = "sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [DataMember(Name = "sizeBytes")]
        public long SizeBytes { get; set; }

        public string DisplayVersion =>
            string.IsNullOrWhiteSpace(BuildVersion)
                ? Version
                : $"{Version} ({BuildVersion!.Trim()})";
    }

    public enum SelfUpdateHandoffMode
    {
        InPlaceReplace = 0,
        RunFromTemp = 1
    }

    public readonly struct BootstrapperBuildVersion : IComparable<BootstrapperBuildVersion>, IEquatable<BootstrapperBuildVersion>
    {
        private static readonly Regex Pattern = new Regex(
            @"^(\d+)([A-Za-z]+)(\d+)([A-Za-z]?)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public int MajorTrain { get; }
        public string MinorTrain { get; }
        public int BuildNumber { get; }
        public string Suffix { get; }

        public BootstrapperBuildVersion(int majorTrain, string minorTrain, int buildNumber, string suffix = "")
        {
            MajorTrain = majorTrain;
            MinorTrain = (minorTrain ?? string.Empty).ToUpperInvariant();
            BuildNumber = buildNumber;
            Suffix = (suffix ?? string.Empty).ToLowerInvariant();
        }

        public static bool TryParse(string? raw, out BootstrapperBuildVersion result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            var match = Pattern.Match(raw!.Trim());
            if (!match.Success)
                return false;

            if (!int.TryParse(match.Groups[1].Value, out var major) || major < 0)
                return false;

            if (!int.TryParse(match.Groups[3].Value, out var build) || build < 0)
                return false;

            result = new BootstrapperBuildVersion(
                major,
                match.Groups[2].Value,
                build,
                match.Groups[4].Value);
            return true;
        }

        public int CompareTo(BootstrapperBuildVersion other)
        {
            var cmp = MajorTrain.CompareTo(other.MajorTrain);
            if (cmp != 0)
                return cmp;

            var leftMinor = MinorTrain ?? string.Empty;
            var rightMinor = other.MinorTrain ?? string.Empty;
            cmp = leftMinor.Length.CompareTo(rightMinor.Length);
            if (cmp != 0)
                return cmp;

            cmp = string.Compare(leftMinor, rightMinor, StringComparison.Ordinal);
            if (cmp != 0)
                return cmp;

            cmp = BuildNumber.CompareTo(other.BuildNumber);
            if (cmp != 0)
                return cmp;

            return string.Compare(Suffix ?? string.Empty, other.Suffix ?? string.Empty, StringComparison.Ordinal);
        }

        public bool Equals(BootstrapperBuildVersion other) => CompareTo(other) == 0;
        public override bool Equals(object? obj) => obj is BootstrapperBuildVersion other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = MajorTrain;
                hash = (hash * 397) ^ (MinorTrain ?? string.Empty).GetHashCode();
                hash = (hash * 397) ^ BuildNumber;
                hash = (hash * 397) ^ (Suffix ?? string.Empty).GetHashCode();
                return hash;
            }
        }

        public static bool operator <(BootstrapperBuildVersion left, BootstrapperBuildVersion right) => left.CompareTo(right) < 0;
        public static bool operator >(BootstrapperBuildVersion left, BootstrapperBuildVersion right) => left.CompareTo(right) > 0;
        public static bool operator <=(BootstrapperBuildVersion left, BootstrapperBuildVersion right) => left.CompareTo(right) <= 0;
        public static bool operator >=(BootstrapperBuildVersion left, BootstrapperBuildVersion right) => left.CompareTo(right) >= 0;
        public static bool operator ==(BootstrapperBuildVersion left, BootstrapperBuildVersion right) => left.Equals(right);
        public static bool operator !=(BootstrapperBuildVersion left, BootstrapperBuildVersion right) => !left.Equals(right);

        public override string ToString() => $"{MajorTrain}{MinorTrain}{BuildNumber}{Suffix}";
    }

    public sealed class BootstrapperVersionInfo
    {
        public Version DisplayVersion { get; }
        public string? BuildVersion { get; }

        public BootstrapperVersionInfo(Version displayVersion, string? buildVersion)
        {
            DisplayVersion = NormalizeVersion(displayVersion);
            BuildVersion = string.IsNullOrWhiteSpace(buildVersion)
                ? null
                : (BootstrapperBuildVersion.TryParse(buildVersion, out var parsed)
                    ? parsed.ToString()
                    : buildVersion!.Trim());
        }

        public string DisplayText => $"{DisplayVersion.Major}.{DisplayVersion.Minor}.{DisplayVersion.Build}";

        public string FullDisplayText => string.IsNullOrWhiteSpace(BuildVersion)
            ? DisplayText
            : $"{DisplayText} ({BuildVersion})";

        public bool TryGetParsedBuild(out BootstrapperBuildVersion build)
            => BootstrapperBuildVersion.TryParse(BuildVersion, out build);

        public static Version NormalizeVersion(Version version) => new Version(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));

        public static bool TryParseVersion(string? raw, out Version version)
        {
            version = new Version(0, 0, 0, 0);
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            var trimmed = raw!.Trim();
            if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(1);

            var suffixIdx = trimmed.IndexOfAny(new[] { '-', '+' });
            if (suffixIdx >= 0)
                trimmed = trimmed.Substring(0, suffixIdx);

            if (!Version.TryParse(trimmed, out var parsed))
                return false;

            version = NormalizeVersion(parsed);
            return true;
        }

        public static BootstrapperVersionInfo FromAssembly(Assembly? assembly = null)
        {
            var asm = assembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var rawVer = asm.GetName().Version ?? new Version(1, 0, 0, 0);
            var version = NormalizeVersion(rawVer);
            string? build = null;

            foreach (var attr in asm.GetCustomAttributes(typeof(AssemblyMetadataAttribute), inherit: false))
            {
                if (!(attr is AssemblyMetadataAttribute meta) || string.IsNullOrWhiteSpace(meta.Value))
                    continue;

                if (string.Equals(meta.Key, "AppBuildVersion", StringComparison.OrdinalIgnoreCase))
                {
                    build = meta.Value!.Trim();
                }
                else if (string.Equals(meta.Key, "AppDisplayVersion", StringComparison.OrdinalIgnoreCase) &&
                         TryParseVersion(meta.Value, out var metaVer))
                {
                    version = metaVer;
                }
            }

            if (string.IsNullOrWhiteSpace(build))
            {
                var infoAttr = Attribute.GetCustomAttribute(asm, typeof(AssemblyInformationalVersionAttribute))
                    as AssemblyInformationalVersionAttribute;
                var infoVer = infoAttr?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(infoVer))
                {
                    var plusIdx = infoVer!.IndexOf('+');
                    if (plusIdx >= 0 && plusIdx + 1 < infoVer.Length)
                    {
                        var candidate = infoVer.Substring(plusIdx + 1).Trim();
                        if (BootstrapperBuildVersion.TryParse(candidate, out var parsedBuild))
                            build = parsedBuild.ToString();
                    }
                }
            }

            return new BootstrapperVersionInfo(version, build);
        }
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
