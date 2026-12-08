//
//  SdoGameUpdateServices.cs
//  XIVLauncher.NativeAOT
//
//  CN：国服游戏版本检查/更新（开发计划 §9.1）。与上游 SqexLauncher.CheckGameVersion 的差异：
//  URL 换 http://{AreaPatch}/http/win32/shanda_release_chs_game/{ver}（无 sessionId）；
//  body 换 boot 四文件哈希（{bootVer}=ffxivboot.exe/{len}/{sha1},...）；AreaPatch 来自
//  serverlist_new.js 的 GameServerEndpoint（合服后四区同机，不硬编码主机名）。
//  补丁文件 URL 自带完整地址（取自 patchlist 条目），下载侧不改 base URL。
//

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Serilog;
using XIVLauncher.Common;
using XIVLauncher.Common.Game.Patch.PatchList;
using XIVLauncher.Common.Util;
using XIVLauncher.Game;

namespace XIVLauncher.NativeAOT;

public record SdoUpdateCheckResult(string State, string Version, string UniqueId, PatchListEntry[] Patches);

public static class SdoGameUpdateServices
{
    // 与上游 SqexLauncher.FilesToHash 一致（§9.1：国服 boot 下四文件实测存在，完全对得上）
    private static readonly string[] FilesToHash =
    {
        "ffxivboot.exe",
        "ffxivboot64.exe",
        "ffxivlauncher64.exe",
        "ffxivupdater64.exe"
    };

    private static readonly HttpClient client = new(new HttpClientHandler { UseCookies = false });

    /// <summary>
    /// State: latest（已最新）/ needs-update（Patches + UniqueId 可直接进下载安装）
    /// / needs-boot-update（409：boot 哈希被改动，按上游语义提示修复而非静默）
    /// </summary>
    public static async Task<SdoUpdateCheckResult> CheckGameUpdateAsync(DirectoryInfo gamePath)
    {
        var gameVer = Repository.Ffxiv.GetVer(gamePath);
        var endpoint = await GameServerEndpoint.ResolveAsync().ConfigureAwait(false);

        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"http://{endpoint.AreaPatchHost}/http/win32/shanda_release_chs_game/{gameVer}");
        request.Headers.AddWithoutValidation("Connection", "Keep-Alive");
        request.Headers.AddWithoutValidation("User-Agent", Constants.PatcherUserAgent);
        request.Headers.AddWithoutValidation("X-Hash-Check", "enabled");
        request.Content = new StringContent(GetBootVersionHash(gamePath));

        var resp = await client.SendAsync(request).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        Log.Information("SDO update check: ver={Version} status={Status} bodyLen={BodyLen}", gameVer, (int)resp.StatusCode, text.Length);

        if (resp.StatusCode == HttpStatusCode.Conflict)
            return new SdoUpdateCheckResult("needs-boot-update", gameVer, string.Empty, []);

        string uniqueId = string.Empty;
        if (resp.Headers.TryGetValues("X-Patch-Unique-Id", out var uidVals))
            uniqueId = uidVals.First();

        if (string.IsNullOrWhiteSpace(text))
            return new SdoUpdateCheckResult("latest", gameVer, uniqueId, []);

        if (string.IsNullOrEmpty(uniqueId))
            throw new InvalidOperationException("版本检查响应缺少 X-Patch-Unique-Id，无法下载补丁");

        var patches = PatchListParser.Parse(text);
        Log.Information("SDO update check: {Count} patches pending", patches.Length);
        return new SdoUpdateCheckResult("needs-update", gameVer, uniqueId, patches);
    }

    private static string GetBootVersionHash(DirectoryInfo gamePath)
    {
        var result = Repository.Boot.GetVer(gamePath) + "=";

        for (var i = 0; i < FilesToHash.Length; i++)
        {
            result += $"{FilesToHash[i]}/{GetFileHash(Path.Combine(gamePath.FullName, "boot", FilesToHash[i]))}";

            if (i != FilesToHash.Length - 1)
                result += ",";
        }

        return result;
    }

    private static string GetFileHash(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var hash = SHA1.Create().ComputeHash(bytes);
        var hashString = string.Join("", hash.Select(b => b.ToString("x2")));
        var length = new FileInfo(file).Length;
        return length + "/" + hashString;
    }
}
