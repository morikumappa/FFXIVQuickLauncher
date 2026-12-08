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
using XIVLauncher.Core;
using XIVLauncher.Core.Constants;
using XIVLauncher.Game;
using CommonRepository = XIVLauncher.Common.Repository;

namespace XIVLauncher.NativeAOT;

public record SdoUpdateCheckResult(string State, string Version, string UniqueId, PatchListEntry[] Patches);

/// <summary>完整性校验单条结果：Kind = missing（清单有本地无）/ size-mismatch / md5-mismatch / extra（本地有清单无）</summary>
public record SdoIntegrityProblem(string Path, string Kind, long ExpectedSize, long ActualSize);

public record SdoIntegrityResult(string State, int TotalListed, int Checked, int Ok, SdoIntegrityProblem[] Problems);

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
        var gameVer = CommonRepository.Ffxiv.GetVer(gamePath);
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
        var result = CommonRepository.Boot.GetVer(gamePath) + "=";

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

    // ---------- V3 完整性校验（修复工具地基，计划 §9.2） ----------

    /// <summary>
    /// 用 V3 官方清单（client_all_files_list.dat，path|size|md5）逐文件校验本地游戏。
    /// deep=false 只比 size（秒级，定位可疑文件）；deep=true 对 size 可疑 + 全部文件做 MD5（外置盘耗时可观）。
    /// 只读，不写任何文件。
    /// </summary>
    public static async Task<SdoIntegrityResult> CheckIntegrityAsync(DirectoryInfo gamePath, bool deep)
    {
        var listText = await client.GetStringAsync(SdoInfos.CLIENT_ALL_FILES_LIST_URL).ConfigureAwait(false);
        var lines    = listText.Trim().Split('\n');
        // 头行：BaseURL|AppID|DataVersion
        var headerParts = lines[0].Trim().Split('|');
        var problems    = new List<SdoIntegrityProblem>();
        var gameDir     = gamePath.FullName;

        var listed    = 0;
        var okCount   = 0;
        var checkedCount = 0;

        for (var i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Trim().Split('|');
            if (parts.Length < 3) continue;

            // 清单路径是 Windows 形态 game\sqpack\...，game\ 前缀对应本地 <gamePath>/game/ 子目录（实测 v3.13）
            var rawPath = parts[0].Trim();
            var relative = rawPath.Replace('\\', '/');
            if (relative.StartsWith('/')) relative = relative[1..];
            var localPath = Path.Combine(gameDir, relative);
            if (!long.TryParse(parts[1], out var expectedSize)) continue;
            var expectedMd5 = parts[2].Trim().ToLowerInvariant();
            listed++;

            if (!File.Exists(localPath))
            {
                problems.Add(new SdoIntegrityProblem(relative, "missing", expectedSize, 0));
                continue;
            }

            var actualSize = new FileInfo(localPath).Length;
            if (actualSize != expectedSize)
            {
                problems.Add(new SdoIntegrityProblem(relative, "size-mismatch", expectedSize, actualSize));
                continue;
            }

            // fast 模式到此即视为正常；deep 模式稍后统一做 MD5
            checkedCount++;
            okCount++;
        }

        // 本地有、清单没有的文件（版本差或多余文件；game 本体文件通常都有清单）
        if (Directory.Exists(Path.Combine(gameDir, "game", "sqpack")))
        {
            var listedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var parts = lines[i].Trim().Split('|');
                if (parts.Length >= 3)
                    listedSet.Add(parts[0].Trim().Replace('\\', '/').TrimStart('/'));
            }

            foreach (var file in Directory.EnumerateFiles(Path.Combine(gameDir, "game"), "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(gameDir, file).Replace('\\', '/');
                if (!listedSet.Contains(rel))
                    problems.Add(new SdoIntegrityProblem(rel, "extra", 0, new FileInfo(file).Length));
            }
        }

        if (deep)
        {
            // deep 模式：对清单覆盖的全部文件做 MD5（含 size 已匹配的）
            for (var i = 1; i < lines.Length; i++)
            {
                var parts = lines[i].Trim().Split('|');
                if (parts.Length < 3) continue;
                var relative = parts[0].Trim().Replace("game\\", "").Replace('\\', '/');
                if (relative.StartsWith('/')) relative = relative[1..];
                var localPath = Path.Combine(gameDir, relative);
                if (!File.Exists(localPath)) continue;
                if (!long.TryParse(parts[1], out var expectedSize)) continue;

                using var stream  = File.OpenRead(localPath);
                var       md5     = System.Security.Cryptography.MD5.Create();
                var       hash    = Convert.ToHexString(md5.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                var       actual  = new FileInfo(localPath).Length;
                checkedCount++;
                if (actual == expectedSize && hash == parts[2].Trim().ToLowerInvariant())
                    okCount++;
                else
                    problems.Add(new SdoIntegrityProblem(relative, "md5-mismatch", expectedSize, actual));
            }

        }

        var state = problems.Count == 0 ? "ok" : "damaged";
        Log.Information("SDO integrity: state={State} listed={Listed} checked={Checked} problems={Problems}", state, listed, checkedCount, problems.Count);
        return new SdoIntegrityResult(state, listed, checkedCount, okCount, problems.ToArray());
    }
}
