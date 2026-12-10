using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace XIVLauncher.Common.Dalamud;

// CN（P3）：aonyx 的 VersionInfo 返回 PascalCase（AssemblyVersion…），goatcorp 是 camelCase（assemblyVersion…），
// 而 DalamudVersionInfo 的 JsonPropertyName 是 camelCase——必须大小写不敏感，否则反序列化整对象全 null（静默失败）
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(DalamudVersionInfo))]
internal partial class DalamudJsonContext : JsonSerializerContext
{
}
