using System.Text.Json.Serialization;
using XIVLauncher.GamePatch.Models;

namespace XIVLauncher.GamePatch;

// CN mac NativeAOT：反射序列化被禁用，GamePatch 的 JSON 解析走 source-gen context
// （RemoteVersion=ver2.dat 版本图、GamePackageFileList=增量包 FileList.dat）
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RemoteVersion))]
[JsonSerializable(typeof(GamePackageFileList))]
internal partial class PatchJsonContext : JsonSerializerContext;
