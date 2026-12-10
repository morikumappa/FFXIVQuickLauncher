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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using XIVLauncher.Core.Constants;
using XIVLauncher.GamePatch;
using XIVLauncher.GamePatch.Update;
using XIVLauncher.GamePatch.Update.Models;
using XIVLauncher.Common;
using XIVLauncher.Common.Util;
using CommonRepository = XIVLauncher.Common.Repository;

namespace XIVLauncher.NativeAOT;

/// <summary>完整性校验单条结果：Kind = missing（清单有本地无）/ size-mismatch / md5-mismatch / extra（本地有清单无）</summary>
public record SdoIntegrityProblem(string Path, string Kind, long ExpectedSize, long ActualSize);

public record SdoIntegrityResult(string State, int TotalListed, int Checked, int Ok, SdoIntegrityProblem[] Problems);

/// <summary>修复进度（字节）</summary>
public record SdoRepairProgress(long Done, long Total);

/// <summary>单文件修复结果：Status = replaced（已重下替换）/ failed（下载或校验失败）/ missing-listed（清单缺失项无法定位）</summary>
public record SdoRepairFileResult(string Path, string Status, long Size);

public record SdoRepairResult(string State, int Repaired, int Failed, long TotalBytes, SdoRepairFileResult[] Details);

public static class SdoV3Services
{
    private const string CDN_KEY = "EKUWRI5KXXAIDlQ0mBNLa7XkjU1JNFuL";
    private const string V3_APP_ID = "100001900";

    private static readonly HttpClient client = new(new HttpClientHandler { UseCookies = false });

    /// <summary>修复进度（跨导出轮询用）：DoneBytes / TotalBytes，volatile 长整型</summary>
    public static long RepairDoneBytes;
    public static long RepairTotalBytes;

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

    // ---------- V3 按清单修复（重下 mismatch 文件，机制经 XIVLauncher 6.8.1-4 日志逆向破解） ----------

    private sealed record ListEntry(string WindowsPath, string UrlPath, string LocalPath, long Size, string Md5);

    /// <summary>下载 V3 清单并解析。头行：BaseUrl|AppID|DataVersion；条目 path|size|md5。</summary>
    private static async Task<(string BaseUrl, string DataVersion, List<ListEntry> Entries)> DownloadFileListAsync()
    {
        var listText = await client.GetStringAsync(SdoInfos.CLIENT_ALL_FILES_LIST_URL).ConfigureAwait(false);
        var lines    = listText.Trim().Split('\n');
        var header   = lines[0].Trim().Split('|');
        var baseUrl  = header[0].TrimEnd('/');
        var dataVersion = header.Length >= 3 ? header[2].Trim() : "0.0.0.0";

        var entries = new List<ListEntry>();
        for (var i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Trim().Split('|');
            if (parts.Length < 3) continue;
            if (!long.TryParse(parts[1], out var size)) continue;

            var windowsPath = parts[0].Trim();                       // game\sqpack\ffxiv\xxx（无前导反斜杠）
            var urlPath     = "/" + windowsPath.Replace('\\', '/');  // /game/sqpack/ffxiv/xxx
            var localPath   = windowsPath.Replace('\\', '/');        // game/sqpack/ffxiv/xxx
            entries.Add(new ListEntry(windowsPath, urlPath, localPath, size, parts[2].Trim().ToUpperInvariant()));
        }

        return (baseUrl, dataVersion, entries);
    }

    /// <summary>
    /// V3 内容寻址对象 key（XIVLauncher 6.8.1-4 SdoFileDownloadInstaller.GetFileKey 逆向实测一致）：
    /// MD5(UTF-16LE("{appId}_{dataVersion}_{game\win\path 无前导}")) 大写。
    /// </summary>
    private static string GetFileKey(string dataVersion, string windowsPath)
    {
        var input = Encoding.Unicode.GetBytes($"{V3_APP_ID}_{dataVersion}_{windowsPath}");
        return Convert.ToHexString(MD5.HashData(input));
    }

    /// <summary>CDN 签名：{host}/{md5utf8(CDN_KEY+uriPath+tsHex)}/{tsHex}{uriPath}（ottercorp CDNLinkSigner 同款）</summary>
    private static string SignUrl(string rawUrl)
    {
        var uri        = new Uri(rawUrl);
        var uriPath    = uri.AbsolutePath;
        var tsHex      = DateTimeOffset.Now.ToUnixTimeSeconds().ToString("x");
        var hash       = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(CDN_KEY + uriPath + tsHex))).ToLowerInvariant();
        return $"{uri.Scheme}://{uri.Host}/{hash}/{tsHex}{uriPath}";
    }

    private static string GetDownloadUrl(string baseUrl, string dataVersion, ListEntry entry)
    {
        // 正确结构：{host}/{签名md5}/{tsHex}{完整uriPath}。
        // uriPath = BaseURL 路径段 + 清单路径的目录部分（去掉文件名）+ fileKey——fileKey 替换文件名
        // （ottercorp GetDownloadUrl: pathParts.Take(pathParts.Length - 1)，2026-12-10 教训：fileKey 是追加在
        // 文件名后则 403/404；签名输入 = CDN_KEY + 完整 uriPath + tsHex）
        var fileKey       = GetFileKey(dataVersion, entry.WindowsPath);
        var baseUri       = new Uri(baseUrl);
        var segments      = entry.UrlPath.TrimStart('/').Split('/');
        var dirPath       = string.Join('/', segments.Take(segments.Length - 1));
        var uriPath       = baseUri.AbsolutePath.TrimEnd('/') + $"/{dirPath}/{fileKey}";
        var tsHex         = DateTimeOffset.Now.ToUnixTimeSeconds().ToString("x");
        var hash          = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(CDN_KEY + uriPath + tsHex))).ToLowerInvariant();
        return $"{baseUri.Scheme}://{baseUri.Host}/{hash}/{tsHex}{uriPath}";
    }

    /// <summary>
    /// V3 按清单修复：完整性校验（fast）→ mismatch/missing 文件逐个签名下载 → MD5 校验 → 原子替换。
    /// 只触碰清单覆盖的 game\ 文件；下载先写 .tmp，校验通过才替换，失败即删 tmp。可中断重跑（幂等）。
    /// </summary>
    public static async Task<SdoRepairResult> RepairFilesAsync(DirectoryInfo gamePath, int concurrentCount = 4)
    {
        var (baseUrl, dataVersion, entries) = await DownloadFileListAsync().ConfigureAwait(false);
        var gameDir = gamePath.FullName;

        // 找 mismatch（size 快校验；md5 在下载后统一比对，此处不重复读盘）
        var toRepair = new List<ListEntry>();
        foreach (var entry in entries)
        {
            var localPath = Path.Combine(gameDir, entry.LocalPath);
            if (!File.Exists(localPath))
            {
                toRepair.Add(entry);
                continue;
            }
            if (new FileInfo(localPath).Length != entry.Size)
                toRepair.Add(entry);
        }

        var totalBytes = toRepair.Sum(e => e.Size);
        Interlocked.Exchange(ref RepairTotalBytes, totalBytes);
        Interlocked.Exchange(ref RepairDoneBytes, 0);
        Log.Information("SDO repair: {Count} files, {Bytes} bytes to download (dataVersion={Version})", toRepair.Count, totalBytes, dataVersion);

        var details   = new ConcurrentBag<SdoRepairFileResult>();
        var repaired  = 0;
        var failed    = 0;
        var doneBytes = 0L;

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, concurrentCount) };
        await Parallel.ForEachAsync(toRepair, options, async (entry, ct) =>
        {
            var localPath = Path.Combine(gameDir, entry.LocalPath);
            var tmpPath   = localPath + ".tmp";
            try
            {
                var url = GetDownloadUrl(baseUrl, dataVersion, entry);
                Log.Information("SDO repair url: {Url}", url);
                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);

                using (var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    await using (var source = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var sink = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[1 << 20];
                        int read;
                        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            await sink.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            var done = Interlocked.Add(ref doneBytes, read);
                            Interlocked.Exchange(ref RepairDoneBytes, done);
                        }
                    }
                }

                // 校验下载内容
                var actualSize = new FileInfo(tmpPath).Length;
                string actualMd5;
                await using (var fs = File.OpenRead(tmpPath))
                    actualMd5 = Convert.ToHexString(await MD5.HashDataAsync(fs, ct).ConfigureAwait(false)).Replace("-", "").ToLowerInvariant();

                if (actualSize != entry.Size || actualMd5 != entry.Md5.ToLowerInvariant())
                    throw new InvalidDataException($"下载内容校验失败: {entry.WindowsPath}");

                if (File.Exists(localPath))
                    File.Delete(localPath);
                File.Move(tmpPath, localPath);
                Interlocked.Increment(ref repaired);
                details.Add(new SdoRepairFileResult(entry.LocalPath, "replaced", entry.Size));
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                Log.Warning(ex, "SDO repair failed: {Path}", entry.WindowsPath);
                details.Add(new SdoRepairFileResult(entry.LocalPath, "failed", entry.Size));
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* 清理失败忽略 */ }
            }
        }).ConfigureAwait(false);

        Interlocked.Exchange(ref RepairDoneBytes, totalBytes);
        var state = failed == 0 ? "ok" : (repaired > 0 ? "partial" : "failed");
        Log.Information("SDO repair done: state={State} repaired={Repaired} failed={Failed}", state, repaired, failed);
        return new SdoRepairResult(state, repaired, failed, totalBytes, details.ToArray());
    }

    // ---------- V3 增量更新（AtmoOmen GamePatch 架构：版本图 → 增量 zip → vcdiff 应用） ----------

    /// <summary>V3 增量更新进度（轮询用）</summary>
    public static string V3Phase  = string.Empty;
    public static string V3File   = string.Empty;
    public static long   V3Progress;
    public static long   V3Total;
    public static long   V3Speed;

    /// <summary>
    /// V3 版本检查：读本地 ffxivgame.ver → ver2.dat 版本图 BFS → null（已最新）或更新计划（包链）。
    /// </summary>
    public static async Task<SdoV3PlanResult> CheckV3UpdateAsync(DirectoryInfo gamePath)
    {
        var currentVersion = CommonRepository.Ffxiv.GetVer(gamePath);
        using var metadataClient = new GamePatchMetadataClient();
        var plan = await metadataClient.BuildUpdatePlan(currentVersion, forceUpdate: false).ConfigureAwait(false);

        if (plan == null)
            return new SdoV3PlanResult("up-to-date", currentVersion, currentVersion, []);

        var packages = plan.Packages
            .Select(p => new SdoV3PackageInfo(p.Name, p.From, p.To, p.VersionView))
            .ToArray();
        Log.Information("SDO V3 plan: {Count} packages {From} -> {To}", packages.Length, plan.CurrentDataVersion, plan.TargetDataVersion);
        return new SdoV3PlanResult("needs-update", plan.CurrentGameVersion, plan.TargetGameVersion, packages);
    }

    /// <summary>
    /// V3 增量更新执行：构建计划 → 逐包下载增量 zip → vcdiff 应用（需 libxivlauncher_xdelta_shim.dylib）。
    /// 阻塞式；进度经 V3Phase/V3Progress 静态字段轮询。
    /// </summary>
    public static async Task<SdoV3UpdateResult> RunV3UpdateAsync(DirectoryInfo gamePath, string patchStorePath)
    {
        var currentVersion = CommonRepository.Ffxiv.GetVer(gamePath);
        using var metadataClient = new GamePatchMetadataClient();
        var plan = await metadataClient.BuildUpdatePlan(currentVersion, forceUpdate: false).ConfigureAwait(false);

        if (plan == null)
            return new SdoV3UpdateResult("up-to-date", 0, 0, 0);

        // xdelta shim dylib 部署在 AppSupport/XIV on Mac/lib/（VCDIFFClient 从所在目录解析库文件）
        var shimLibDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "XIV on Mac", "lib");
        var shimPath = Path.Combine(shimLibDir,
            OperatingSystem.IsWindows() ? "xivlauncher_xdelta_shim.dll" : "libxivlauncher_xdelta_shim.dylib");

        if (!File.Exists(shimPath))
            return new SdoV3UpdateResult("shim-missing", 0, 0, 0);

        using var installer = new GamePatchInstaller();
        var vcdiff = new VCDIFFClient(shimPath);

        var progress = new Progress<GamePatchProgress>(p =>
        {
            V3Phase    = p.PhaseText;
            V3File     = p.CurrentFile;
            V3Progress = (long)p.Progress;
            V3Total    = (long)p.Total;
            V3Speed    = p.Speed;
        });

        var patchPath = Directory.CreateDirectory(patchStorePath);
        await installer.InstallAsync(
            plan, gamePath, patchPath, vcdiff,
            keepPatches: false,
            progressUpdateInterval: TimeSpan.FromMilliseconds(500),
            progress,
            CancellationToken.None).ConfigureAwait(false);

        var newVersion = CommonRepository.Ffxiv.GetVer(gamePath);
        Log.Information("SDO V3 update done: {From} -> {To} (ver now {New})", plan.CurrentDataVersion, plan.TargetDataVersion, newVersion);
        return new SdoV3UpdateResult("ok", plan.Packages.Count, plan.Packages.Count, 0);
    }
}

/// <summary>V3 版本检查结果：State = up-to-date / needs-update</summary>
public record SdoV3PlanResult(string State, string CurrentVersion, string TargetVersion, SdoV3PackageInfo[] Packages);

public record SdoV3PackageInfo(string Name, string From, string To, string VersionView);

public record SdoV3UpdateResult(string State, int PackagesApplied, int PackagesFailed, long TotalBytes);

public record SdoV3UpdateProgress(string Phase, string File, long Progress, long Total, long Speed);
