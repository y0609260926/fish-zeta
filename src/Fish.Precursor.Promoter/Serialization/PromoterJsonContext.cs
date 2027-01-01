using System.Text.Json;
using System.Text.Json.Serialization;
using Fish.Precursor.Promoter.Models;

namespace Fish.Precursor.Promoter.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PromoterManifest))]
[JsonSerializable(typeof(PromoterFestival))]
[JsonSerializable(typeof(PromoterMenuItem))]
[JsonSerializable(typeof(PromoterTip))]
[JsonSerializable(typeof(PromoterWarning))]
[JsonSerializable(typeof(PromoterAsset))]
[JsonSerializable(typeof(PromoterAction))]
[JsonSerializable(typeof(PromoterCacheEnvelope))]
[JsonSerializable(typeof(PromoterInteractionState))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class PromoterJsonContext : JsonSerializerContext
{
}
