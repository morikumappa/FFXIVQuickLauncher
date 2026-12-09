//
//  SdoV3Services.cs
//  XIVLauncher.NativeAOT
//
//  CN：V3 补丁系统的服务层（计划 §9.2 修复地基）。V3 = 盛趣新官方启动器体系
//  （jijiagames.com 后端）：ver2.dat 版本图 + client_all_files_list.dat 文件清单。
//  旧 ZiPatch 通道（shanda_release POST 版本检查、ZiPatch 四补丁）已归档至
//  分支 archive/zi-patch-channel-v1（2026-12-09 实测 patchlist 停在 D2026.11.24，
//  11.25 更新只出现在 V3），待下次官方更新对账定论后决定是否彻底移除。
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Serilog;
using XIVLauncher.Core.Constants;

namespace XIVLauncher.NativeAOT;

/// <summary>完整性校验单条结果：Kind = missing（清单有本地无）/ size-mismatch / md5-mismatch / extra（本地有清单无）</summary>
public record SdoIntegrityProblem(string Path, string Kind, long ExpectedSize, long ActualSize);

public record SdoIntegrityResult(string State, int TotalListed, int Checked, int Ok, SdoIntegrityProblem[] Problems);

public static class SdoV3Services
{
    private static readonly HttpClient client = new(new HttpClientHandler { UseCookies = false });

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
                var relative = parts[0].Trim().Replace('\\', '/').TrimStart('/');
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
