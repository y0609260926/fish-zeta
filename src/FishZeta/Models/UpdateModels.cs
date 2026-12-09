using System.Text.Json.Serialization;

namespace FishZeta.Models;

public enum UpdateStage
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    UpdateAvailable = 3,
    Downloading = 4,
    Verifying = 5,
    ReadyToInstall = 6,
    Applying = 7,
    Error = 8
}

public enum UpdateCheckStatus
{
    UpToDate = 0,
    UpdateAvailable = 1,
    Skipped = 2,
    Error = 3
}

public sealed class UpdatePatchManifest
{
    public string FromVersion { get; set; } = string.Empty;
    public string FromBuildVersion { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public List<string> DeletedFiles { get; set; } = [];
}

public sealed class UpdateManifest
{
    public string Version { get; set; } = string.Empty;
    public string? BuildVersion { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string ReleaseNotes { get; set; } = string.Empty;
    public string? ReleasePageUrl { get; set; }
    public string AssetName { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string? DeploymentMode { get; set; }
    public List<UpdatePatchManifest> Patches { get; set; } = [];

    [JsonIgnore]
    public string DisplayVersionWithBuild => !string.IsNullOrWhiteSpace(BuildVersion)
        ? $"{Version} ({BuildVersion.Trim()})"
        : Version;
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    Version CurrentVersion,
    UpdateManifest? Manifest = null,
    string? ErrorMessage = null);

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long TotalBytes)
{
    public double Percentage => TotalBytes > 0
        ? Math.Clamp(BytesReceived * 100.0 / TotalBytes, 0.0, 100.0)
        : 0.0;
}

public sealed record PreparedUpdate(
    UpdateManifest Manifest,
    string ZipPath,
    string StagingDirectory,
    string UpdaterExecutablePath,
    bool IsDeltaPatch = false,
    string? DeleteListPath = null);

public sealed record UpdateStateSnapshot(
    UpdateStage Stage,
    Version CurrentVersion,
    UpdateManifest? LatestManifest = null,
    PreparedUpdate? PreparedUpdate = null,
    UpdateDownloadProgress? Progress = null,
    string? ErrorMessage = null);
