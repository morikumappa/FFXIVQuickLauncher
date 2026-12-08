using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using XIVLauncher.Accounts.DeviceProfiles;

namespace XIVLauncher.NativeAOT.Support;

/// <summary>
/// device-profile.json 落盘结构（开发计划 §5.3.2）。
/// </summary>
public sealed class CnDeviceProfileFile
{
    [JsonPropertyName("Version")]
    public int Version { get; set; }

    [JsonPropertyName("DeviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("MacAddress")]
    public string MacAddress { get; set; } = string.Empty;

    [JsonPropertyName("HostName")]
    public string HostName { get; set; } = string.Empty;

    [JsonPropertyName("GeneratedUtcTicks")]
    public long GeneratedUtcTicks { get; set; }

    [JsonPropertyName("Remark")]
    public string Remark { get; set; } = string.Empty;
}

[JsonSerializable(typeof(CnDeviceProfileFile))]
internal partial class CnDeviceProfileJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 设备指纹生命周期（开发计划 §5.3.3）：
/// - 真源是 MacAddress + HostName（AtmoOmen FakeMachineInfo 生成规则，照抄不自创）；
/// - DeviceId 每次启动用 CreateDeviceID(mac, host) 重算并与盘上值比对（§5.3.1，不信任 JSON 字段）；
/// - 文件损坏/版本不符 → 改名 .bak.&lt;ts&gt; 后重建，日志明确记录；
/// - 不进 prefix（重建 prefix 不换身份）、不进 Keychain（非凭据）；
/// - 路径写死 "XIV on Mac CN"，不派生自 bundle id（§5.3.2）。
/// </summary>
public static class CnDeviceProfile
{
    private const int CurrentVersion = 1;

    private static string ProfileDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "XIV on Mac CN");

    private static string ProfilePath => Path.Combine(ProfileDir, "device-profile.json");

    public static DeviceProfileSnapshot Load()
    {
        Directory.CreateDirectory(ProfileDir);

        if (File.Exists(ProfilePath))
        {
            try
            {
                var file = JsonSerializer.Deserialize(File.ReadAllText(ProfilePath), CnDeviceProfileJsonContext.Default.CnDeviceProfileFile);

                if (file is { Version: CurrentVersion } &&
                    !string.IsNullOrWhiteSpace(file.MacAddress) &&
                    !string.IsNullOrWhiteSpace(file.HostName))
                {
                    // §5.3.1：重算比对，盘上的 DeviceId 只作漂移探测
                    var recomputed = FakeMachineInfo.CreateDeviceID(file.MacAddress, file.HostName);

                    if (!string.Equals(recomputed, file.DeviceId, StringComparison.Ordinal))
                    {
                        Log.Warning("CN device profile: DeviceId 重算值与盘上值不一致，以重算值为准并回写");
                        file.DeviceId = recomputed;
                        File.WriteAllText(ProfilePath, Serialize(file));
                    }

                    Log.Information("CN device profile: loaded (host={HostName})", file.HostName);
                    return new DeviceProfileSnapshot
                    {
                        DeviceID   = recomputed,
                        MacAddress = file.MacAddress,
                        HostName   = file.HostName
                    };
                }

                Log.Warning("CN device profile: 文件字段缺失或版本不符，将备份后重建");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "CN device profile: 解析失败，将备份后重建");
            }

            BackupExisting();
        }

        // 生成新指纹：CreateSnapshot 内部为纯随机（§5.3.1），真源落盘后即固定
        var snapshot = FakeMachineInfo.CreateSnapshot();
        File.WriteAllText(
            ProfilePath,
            Serialize(new CnDeviceProfileFile
            {
                Version           = CurrentVersion,
                DeviceId          = FakeMachineInfo.CreateDeviceID(snapshot.MacAddress, snapshot.HostName),
                MacAddress        = snapshot.MacAddress,
                HostName          = snapshot.HostName,
                GeneratedUtcTicks = DateTime.UtcNow.Ticks,
                Remark            = string.Empty
            }));

        Log.Information("CN device profile created (host={HostName})——首次登录可能需要叨鱼/短信验证（§5.3.5）", snapshot.HostName);
        return snapshot;
    }

    private static string Serialize(CnDeviceProfileFile file) =>
        JsonSerializer.Serialize(file, CnDeviceProfileJsonContext.Default.CnDeviceProfileFile);

    private static void BackupExisting()
    {
        try
        {
            var backup = $"{ProfilePath}.bak.{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Copy(ProfilePath, backup, overwrite: true);
            File.Delete(ProfilePath);
            Log.Information("CN device profile: 原文件已备份到 {Backup}", backup);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "CN device profile: 备份失败（继续重建）");
        }
    }
}
