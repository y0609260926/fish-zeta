using System.Text.Json.Serialization;

namespace FishZeta.Models;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(LayoutBackupPackage))]
[JsonSerializable(typeof(DesktopLayoutSnapshotPackage))]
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
