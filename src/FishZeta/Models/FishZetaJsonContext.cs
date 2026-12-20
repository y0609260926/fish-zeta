using System.Text.Json.Serialization;
using FishZeta.Services;

namespace FishZeta.Models;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(LayoutBackupPackage))]
[JsonSerializable(typeof(DesktopLayoutSnapshotPackage))]
[JsonSerializable(typeof(MonitorTopologySnapshot))]
[JsonSerializable(typeof(MonitorDescriptor))]
[JsonSerializable(typeof(DesktopLifecycleEventRecord))]
[JsonSerializable(typeof(DesktopIconDiffSample))]
[JsonSerializable(typeof(DiagnosticsReport))]
[JsonSerializable(typeof(IpcCommandRequest))]
[JsonSerializable(typeof(IpcCommandResponse))]
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(CrashReport))]
[JsonSerializable(typeof(ActiveSessionMarker))]
[JsonSerializable(typeof(Dictionary<string, DesktopIconPos>))]
internal sealed partial class FishZetaJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DesktopLifecycleEventRecord))]
[JsonSerializable(typeof(DesktopIconDiffSample))]
[JsonSerializable(typeof(CanonicalSnapshotHashPayload))]
internal sealed partial class FishZetaCompactJsonContext : JsonSerializerContext
{
}
