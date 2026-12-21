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
using XIVLauncher.NativeAOT.Support;
using CommonRepository = XIVLauncher.Common.Repository;

namespace XIVLauncher.NativeAOT;

/// <summary>完整性校验单条结果：Kind = missing（清单有本地无）/ size-mismatch / md5-mismatch / extra（本地有清单无）</summary>
public record SdoIntegrityProblem(string Path, string Kind, long ExpectedSize, long ActualSize);

public record SdoIntegrityResult(string State, int TotalListed, int Checked, int Ok, SdoIntegrityProblem[] Problems);

/// <summary>校验槽位快照：并行校验时每个并发槽一个正在校验的文件</summary>
public record SdoVerifySlot(string File, long Done, long Total);

/// <summary>修复进度：Phase = verify（预检并行 MD5，Slots=各并发槽当前文件及单文件进度）/ download（重下替换）/ idle</summary>
public record SdoRepairProgress(string Phase, long Done, long Total, SdoVerifySlot[]? Slots);

/// <summary>单文件修复结果：Status = replaced（已重下替换）/ failed（下载或校验失败）/ missing-listed（清单缺失项无法定位）</summary>
public record SdoRepairFileResult(string Path, string Status, long Size);

public record SdoRepairResult(string State, int Repaired, int Failed, long TotalBytes, SdoRepairFileResult[] Details);

public static class SdoV3Services
{
    // P2-11：CDN_KEY / V3_APP_ID 去重——统一用 SdoInfos.CDN_KEY 与 SdoSignedDownloader.V3_APP_ID，
    // 此处不再重复定义（原重复定义从未被引用，属于漂移隐患）
    // P0-3 曾对预检 MD5 设 16MB 上限（≤16MB 合计仅 53MB）；2026-12-19 用户决策：修复的完整性
    // 优先于预检速度，上限取消——所有大小相符的文件一律 MD5，杜绝「大文件改内容不改大小」盲区
    // （对齐 XIVLauncher-CN Windows 版 GameFileDownloader.VerifyFiles 的行为）。
    // P2-10：修复单文件下载重试次数（指数退避 500ms/1s）
    private const int REPAIR_ATTEMPT_COUNT = 3;

    private static readonly HttpClient client = new(new HttpClientHandler { UseCookies = false });

    /// <summary>修复进度（跨导出轮询用）：DoneBytes / TotalBytes，volatile 长整型</summary>
    public static long RepairDoneBytes;
    public static long RepairTotalBytes;

    /// <summary>校验阶段进度（预检并行 MD5 期间）：全量 MD5 会让预检从秒级变成分钟到几十分钟级，
    /// 没有进度反馈用户会以为卡死。Done 在每个文件算完后推进。</summary>
    public static long RepairVerifyDoneBytes;
    public static long RepairVerifyTotalBytes;
    /// <summary>修复槽位：校验阶段与下载阶段共用，每槽显示一个正在处理的文件（文件名/已处理字节/总字节）。
    /// 写者=对应 worker（独占槽），导出线程只读（显示用，读竞态无害）。槽位分配 = Interlocked 递增计数 % 槽数，
    /// 活跃 worker 数 ≤ 槽数时各占一槽互不覆盖。校验槽数封顶 4，下载槽数=文件并发（8-16）</summary>
    public static string[] RepairSlotFiles = [];
    public static long[] RepairSlotDone = [];
    public static long[] RepairSlotTotal = [];
    /// <summary>修复阶段：verify / download / idle。string 引用类型，volatile 保证跨导出可见</summary>
    public static volatile string RepairPhase = "idle";

    /// <summary>修复/全量下载取消信号：tryGameRepairCancel 置位；每次 RepairFilesAsync 开头换新实例（CTS 取消后不可复用）</summary>
    public static CancellationTokenSource RepairCts = new();

    public static void CancelRepair() => RepairCts.Cancel();

    /// <summary>按挂载点找路径所在卷：Unix 的 Path.GetPathRoot 只认 "/"，外置盘路径会错查系统盘。
    /// 用 DriveInfo.GetDrives() 的最长前缀匹配定位真实挂载卷（/Volumes/xxx 会作为独立卷返回）。
    /// 复查 P1-3：根卷（"/"）必须保留——原写法按 name 长度不大于 1 过滤掉了 "/"，装在系统盘时
    /// 预检整段失效；前缀匹配要求分隔符边界，防 /Volumes/A 误配 /Volumes/AB/…。</summary>
    private static DriveInfo? FindDriveForPath(string path)
    {
        DriveInfo? best    = null;
        var        bestLen = 0;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                    continue;
                var name = drive.Name;
                // 只排除空名与 Windows 盘符形态（"X:"），根卷 "/" 保留
                if (string.IsNullOrEmpty(name) || (name.Length == 2 && name[1] == ':'))
                    continue;
                var norm = name == "/"
                    ? "/"
                    : name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (norm.Length == 0)
                    continue;
                var boundary = norm == "/" ? "/" : norm + "/";
                if (!path.Equals(norm, StringComparison.OrdinalIgnoreCase) &&
                    !path.StartsWith(boundary, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (norm.Length > bestLen)
                {
                    best    = drive;
                    bestLen = norm.Length;
                }
            }
            catch
            {
                // 热插拔卷枚举可能抛异常，跳过该卷
            }
        }
        // 无任何匹配（如相对路径）回退根卷，保证预检不因找不到卷而静默跳过
        return best ?? new DriveInfo("/");
    }

    /// <summary>抢占一个空闲槽位并独占到显式释放（复查 P1-4）：原「每文件自增取模」在大文件
    /// 占槽期间会让后启动的任务抢到同一槽，UI 显示错文件/进度跳。活跃 worker 数 ≤ 槽数
    ///（两处调用点的并行度都等于槽数），必能拿到；全忙时短暂让出线程等归还。</summary>
    private static async Task<int> AcquireSlotAsync(int[] slotBusy, CancellationToken ct)
    {
        while (true)
        {
            for (var i = 0; i < slotBusy.Length; i++)
                if (Interlocked.CompareExchange(ref slotBusy[i], 1, 0) == 0)
                    return i;
            await Task.Delay(1, ct).ConfigureAwait(false);
        }
    }

    /// <summary>分块 MD5 校验，每读一块（1 MB）推进一次槽位进度——MD5.HashDataAsync 无中间回调，
    /// 大文件要几十秒才能算完，没有块级进度 UI 上该槽就静止了。吞吐与整块读等价（读盘瓶颈）。</summary>
    private static async Task<bool> VerifyFileMd5WithProgressAsync(string path, string expectedMd5, int slot, CancellationToken ct)
    {
        using var md5 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.MD5);
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                md5.AppendData(buffer, 0, read);
                // P2-12：跨线程可见的单文件进度用 Interlocked 累加（worker 独占槽位后单写者成立，
                // 但长整型读写在 32 位边界不保证原子，保持显式原子语义）
                Interlocked.Add(ref RepairSlotDone[slot], read);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        RepairSlotDone[slot] = RepairSlotTotal[slot];
        return string.Equals(Convert.ToHexString(md5.GetHashAndReset()), expectedMd5, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- V3 增量更新（P0-2 取消/续跑） ----------

    /// <summary>V3 增量更新取消源。RunV3UpdateAsync 开头重建（不能用已取消的旧实例），
    /// CancelV3Update 供导出层 tryGameV3UpdateCancel 调用。取消语义：停止派发新任务、
    /// 中断进行中下载，当前正在合并的文件完成后停止（shim 无取消接口）。</summary>
    public static CancellationTokenSource V3Cts = new();

    // 复查 P1-6：待取消标志。用户在导出真正开始前点取消会打在旧 CTS 实例上（本轮开头换新
    // CTS 后丢失）；置标志让下一轮 RunV3UpdateAsync 开头立刻以 cancelled 返回。
    // volatile：CancelV3Update 在 Swift 取消线程调用，RunV3UpdateAsync 在工作线程读
    private static volatile bool v3CancelPending;

    public static void CancelV3Update()
    {
        v3CancelPending = true;
        V3Cts.Cancel();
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
        var problems = new List<SdoIntegrityProblem>();
        var gameDir  = gamePath.FullName;

        // 清单路径是 Windows 形态 game\sqpack\...，game\ 前缀对应本地 <gamePath>/game/ 子目录（实测 v3.13）
        var entries      = ParseListEntries(lines);
        var listed       = 0;
        var okCount      = 0;
        var checkedCount = 0;

        foreach (var entry in entries)
        {
            var localPath = Path.Combine(gameDir, entry.LocalPath);
            listed++;

            if (!File.Exists(localPath))
            {
                problems.Add(new SdoIntegrityProblem(entry.LocalPath, "missing", entry.Size, 0));
                continue;
            }

            var actualSize = new FileInfo(localPath).Length;
            if (actualSize != entry.Size)
            {
                problems.Add(new SdoIntegrityProblem(entry.LocalPath, "size-mismatch", entry.Size, actualSize));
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
            foreach (var entry in entries)
                listedSet.Add(entry.LocalPath);

            foreach (var file in Directory.EnumerateFiles(Path.Combine(gameDir, "game"), "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(gameDir, file).Replace('\\', '/');
                if (listedSet.Contains(rel))
                    continue;

                // P1-6 白名单（复查 P2-11 与 GameIntegrityChecker.CollectFiles 口径对齐）：.bck 由修复
                // 流程主动生成、My Games 是用户 cfg/截图、repair_recycler 与 .tmp 是流程残留、
                // game/LocalVersion3.xml 是 V3 修复拉取的版本记录快照（上游精确跳过）、
                // shade 只对目录段判断（上游只查目录名；文件名含 shade 的清单外文件仍应报 extra）
                var name = Path.GetFileName(rel);
                var segments = rel.Split('/');
                if (name.Equals("ffxivgame.bck", StringComparison.OrdinalIgnoreCase)      ||
                    rel.Equals("game/LocalVersion3.xml", StringComparison.OrdinalIgnoreCase) ||
                    rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)             ||
                    rel.Contains("/My Games/", StringComparison.OrdinalIgnoreCase)       ||
                    rel.Contains("/repair_recycler/", StringComparison.OrdinalIgnoreCase)||
                    segments.Take(segments.Length - 1).Any(seg => seg.Contains("shade", StringComparison.OrdinalIgnoreCase)))
                    continue;

                problems.Add(new SdoIntegrityProblem(rel, "extra", 0, new FileInfo(file).Length));
            }
        }

        if (deep)
        {
            // deep 模式：对清单覆盖的全部文件做 MD5（含 size 已匹配的）。
            // P1-6 计数修正：fast 循环已计过 checked/ok，这里只把「MD5 不符」的文件从 ok 转为问题，
            // 不再重复累加 checked/ok（missing/size-mismatch 项也不重复复查）。
            // 注：deep 无 UI 入口（调用方只有 deep:false），单线程暂可接受；将来加入口时需并行+进度。
            foreach (var entry in entries)
            {
                var localPath = Path.Combine(gameDir, entry.LocalPath);
                if (!File.Exists(localPath)) continue;

                var      actual = new FileInfo(localPath).Length;
                if (actual != entry.Size) continue;

                using var stream  = File.OpenRead(localPath);
                var       md5     = System.Security.Cryptography.MD5.Create();
                var       hash    = Convert.ToHexString(md5.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                if (hash != entry.Md5.ToLowerInvariant())
                {
                    okCount--;
                    problems.Add(new SdoIntegrityProblem(entry.LocalPath, "md5-mismatch", entry.Size, actual));
                }
            }

        }

        var state = problems.Count == 0 ? "ok" : "damaged";
        Log.Information("SDO integrity: state={State} listed={Listed} checked={Checked} problems={Problems}", state, listed, checkedCount, problems.Count);
        return new SdoIntegrityResult(state, listed, checkedCount, okCount, problems.ToArray());
    }

    // ---------- V3 按清单修复（重下 mismatch 文件，机制经 XIVLauncher 6.8.1-4 日志逆向破解） ----------

    private sealed record ListEntry(string WindowsPath, string LocalPath, long Size, string Md5);

    /// <summary>
    /// 清单来自网络，路径字段不可信：拒绝绝对路径、盘符与 .. 段，保证 Path.Combine(gameDir, LocalPath)
    /// 只会落在 gameDir 内。否则一份被篡改的清单就能让「修复游戏文件」往任意路径写文件。
    /// </summary>
    private static bool IsSafeRelativePath(string relativePath)
    {
        if (relativePath.Length == 0 || relativePath.Contains(':') || Path.IsPathRooted(relativePath))
            return false;

        foreach (var segment in relativePath.Split('/'))
            if (segment == "..")
                return false;

        return true;
    }

    /// <summary>清单条目行 path|size|md5 → 条目；格式不对或路径不安全的行返回 false。</summary>
    private static bool TryParseListEntry(string line, out ListEntry entry)
    {
        entry = null!;

        var parts = line.Trim().Split('|');
        if (parts.Length < 3) return false;
        if (!long.TryParse(parts[1], out var size)) return false;

        // WindowsPath 必须是清单原文：CDN fileKey 按原文（UTF-16LE MD5）计算，改写会让签名 URL 全失效
        var windowsPath = parts[0].Trim();
        var localPath   = windowsPath.Replace('\\', '/').TrimStart('/');
        if (!IsSafeRelativePath(localPath)) return false;

        entry = new ListEntry(windowsPath, localPath, size, parts[2].Trim().ToUpperInvariant());
        return true;
    }

    /// <summary>解析清单条目行（跳过首行表头 BaseUrl|AppID|DataVersion）</summary>
    private static List<ListEntry> ParseListEntries(string[] lines)
    {
        var entries = new List<ListEntry>();
        var skipped = 0;

        for (var i = 1; i < lines.Length; i++)
        {
            if (TryParseListEntry(lines[i], out var entry))
                entries.Add(entry);
            else if (lines[i].Trim().Length > 0)
                skipped++;
        }

        if (skipped > 0)
            Log.Warning("SDO 清单：{Skipped} 行格式异常或路径不安全，已跳过", skipped);

        return entries;
    }

    /// <summary>下载 V3 清单并解析。头行：BaseUrl|AppID|DataVersion；条目 path|size|md5。</summary>
    private static async Task<(string BaseUrl, string DataVersion, List<ListEntry> Entries)> DownloadFileListAsync(CancellationToken cancellationToken)
    {
        var listText = await client.GetStringAsync(SdoInfos.CLIENT_ALL_FILES_LIST_URL, cancellationToken).ConfigureAwait(false);
        var lines    = listText.Trim().Split('\n');
        var header   = lines[0].Trim().Split('|');
        var baseUrl  = header[0].TrimEnd('/');
        var dataVersion = header.Length >= 3 ? header[2].Trim() : "0.0.0.0";

        return (baseUrl, dataVersion, ParseListEntries(lines));
    }

    // CN 去重（2026-12-11）：fileKey/签名/URL 构造唯一实现收敛到
    // XIVLauncher.GamePatch.Patching.SdoFileDownload.SdoSignedDownloader（GamePatch 引用链内）
    private static string GetDownloadUrl(string baseUrl, string dataVersion, ListEntry entry) =>
        GamePatch.Patching.SdoFileDownload.SdoSignedDownloader.GetDownloadUrl(baseUrl, dataVersion, entry.WindowsPath);

    /// <summary>
    /// V3 按清单修复：完整性校验（fast）→ mismatch/missing 文件逐个签名下载 → MD5 校验 → 原子替换。
    /// 只触碰清单覆盖的 game\ 文件；下载先写 .tmp，校验通过才替换，失败即删 tmp。可中断重跑（幂等）。
    /// </summary>
    public static async Task<SdoRepairResult> RepairFilesAsync(DirectoryInfo gamePath, int concurrentCount = 4)
    {
        // 取消信号必须在拉清单之前就绪：清单下载期间（弱网可达数十秒）CancelRepair 若打在上一轮遗留的
        // 实例上会完全无效，Swift 侧表现为「取消下载」点了没反应
        var cts = new CancellationTokenSource();
        RepairCts = cts;
        var repairCt = cts.Token;

        string           baseUrl;
        string           dataVersion;
        List<ListEntry>  entries;
        try
        {
            (baseUrl, dataVersion, entries) = await DownloadFileListAsync(repairCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 复查 P2-12：清单阶段取消也要复位相位（上一轮可能残留 verify/download，UI 会假显示进行中）
            RepairPhase = "idle";
            Log.Information("SDO repair cancelled while downloading the file list");
            return new SdoRepairResult("cancelled", 0, 0, 0, []);
        }

        var gameDir = gamePath.FullName;

        // 校验阶段进度：预检全量 MD5 耗时分钟到几十分钟级，必须让 Swift 轮询到 Phase="verify"。
        // 校验并发与下载并发解耦：下载侧 Swift 传 Clamp(CPU 核数, 8, 16)（对齐官方 GameInstaller），
        // 校验是纯读盘+算哈希，封顶 4 并发足够，槽位条数（=并发度）也不至于撑爆 UI
        var verifyConcurrency = Math.Clamp(concurrentCount, 1, 4);
        var slotCount = verifyConcurrency;
        if (RepairSlotFiles.Length != slotCount)
        {
            RepairSlotFiles = new string[slotCount];
            RepairSlotDone = new long[slotCount];
            RepairSlotTotal = new long[slotCount];
        }
        Array.Fill(RepairSlotFiles, "");
        Array.Clear(RepairSlotDone);
        Array.Clear(RepairSlotTotal);
        Interlocked.Exchange(ref RepairVerifyTotalBytes, entries.Sum(e => e.Size));
        Interlocked.Exchange(ref RepairVerifyDoneBytes, 0);
        RepairPhase = "verify";

        // 找 mismatch：size 快筛；大小相符的文件一律追加 MD5 校验（2026-12-19 用户决策：完整性
        // 优先于预检速度，取消 P0-3 的 16MB 上限）——所有 .ver 版本文件恒为 20 字节，「版本号写错
        // 但大小没变」只有内容校验能抓；大文件同理，杜绝改内容不改大小的静默损坏漏检。
        // 并行校验（同下载阶段的并发度）：纯读盘+算哈希，SSD 上近线性提速；
        // brokenFlags 按 manifest 下标记录，保持 toRepair 顺序与清单一致
        var brokenFlags = new bool[entries.Count];
        var verifyOptions = new ParallelOptions { MaxDegreeOfParallelism = verifyConcurrency, CancellationToken = repairCt };
        // 复查 P1-4：槽位 worker 独占（0=空闲 1=占用），worker 拿到槽后持有到当前文件结束
        var verifySlotBusy = new int[slotCount];
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, entries.Count), verifyOptions, async (entryIndex, ct) =>
        {
            var entry = entries[entryIndex];
            var slot  = await AcquireSlotAsync(verifySlotBusy, ct).ConfigureAwait(false);
            try
            {
                RepairSlotFiles[slot] = entry.WindowsPath;
                RepairSlotTotal[slot] = entry.Size;
                RepairSlotDone[slot] = 0;

                var localPath = Path.Combine(gameDir, entry.LocalPath);
                var broken = true;
                try
                {
                    if (!File.Exists(localPath))
                    {
                        // 缺失即坏，无内容可读
                    }
                    else if (new FileInfo(localPath).Length != entry.Size)
                    {
                        // 大小快筛已判坏
                    }
                    else if (await VerifyFileMd5WithProgressAsync(localPath, entry.Md5, slot, ct).ConfigureAwait(false))
                    {
                        broken = false;
                    }
                    else
                    {
                        Log.Information("SDO repair: MD5 不符, 加入修复 {Path}", entry.WindowsPath);
                    }
                }
                finally
                {
                    brokenFlags[entryIndex] = broken;
                    Interlocked.Add(ref RepairVerifyDoneBytes, entry.Size);
                }
            }
            finally
            {
                Volatile.Write(ref verifySlotBusy[slot], 0);
            }
        }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消打在校验阶段（全量 MD5 分钟级，取消大概率落在这一段）：对齐下载阶段的 cancelled
            // 语义——正常返回而不是让 TaskCanceledException 穿出导出层（否则 Swift 弹英文异常原文）
            RepairPhase = "idle";
            Log.Information("SDO repair cancelled during verify");
            return new SdoRepairResult("cancelled", 0, 0, 0, []);
        }
        catch (Exception)
        {
            // P2-12：非取消异常也要复位相位，否则 UI 停在 verify；异常继续上抛由导出层归一成错误 JSON
            RepairPhase = "idle";
            throw;
        }

        var toRepair = new List<ListEntry>();
        for (var i = 0; i < entries.Count; i++)
            if (brokenFlags[i])
                toRepair.Add(entries[i]);

        // 切下载阶段：槽位数改为文件并发（8-16），清空后由下载 worker 接管，接回原 RepairDoneBytes/TotalBytes 管道
        RepairPhase = "download";
        var downloadSlotCount = Math.Max(1, concurrentCount);
        if (RepairSlotFiles.Length != downloadSlotCount)
        {
            RepairSlotFiles = new string[downloadSlotCount];
            RepairSlotDone = new long[downloadSlotCount];
            RepairSlotTotal = new long[downloadSlotCount];
        }
        Array.Fill(RepairSlotFiles, "");
        Array.Clear(RepairSlotDone);
        Array.Clear(RepairSlotTotal);
        Interlocked.Exchange(ref RepairVerifyDoneBytes, 0);
        Interlocked.Exchange(ref RepairVerifyTotalBytes, 0);

        var totalBytes = toRepair.Sum(e => e.Size);

        // P2-8：修复磁盘预检，按待修复总字节 + 1 GB 余量，不足时提前失败。
        // 注意 Path.GetPathRoot 在 Unix 上只返回 "/"（不识别挂载点），DriveInfo("/") 查的是系统盘——
        // 游戏在外置盘时会误报磁盘不足（2026-12-19 实测：外置 200GB 可用却报 52GB 不足），必须按挂载点匹配
        var repairDrive = FindDriveForPath(gameDir);
        if (repairDrive != null)
        {
            var freeBytes = repairDrive.AvailableFreeSpace;
            if (freeBytes < totalBytes + 1_000_000_000)
            {
                Log.Warning("SDO repair: 磁盘空间不足, 卷 {Volume} 可用 {Free} 字节, 需约 {Need} 字节",
                    repairDrive.Name, freeBytes, totalBytes + 1_000_000_000);
                RepairPhase = "idle";
                return new SdoRepairResult("disk-full", 0, 0, totalBytes, []);
            }
        }

        Interlocked.Exchange(ref RepairTotalBytes, totalBytes);
        Interlocked.Exchange(ref RepairDoneBytes, 0);
        Log.Information("SDO repair: {Count} files, {Bytes} bytes to download (dataVersion={Version})", toRepair.Count, totalBytes, dataVersion);

        var details   = new ConcurrentBag<SdoRepairFileResult>();
        var repaired  = 0;
        var failed    = 0;
        var doneBytes = 0L;

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, concurrentCount), CancellationToken = repairCt };
        // 复查 P1-4：槽位 worker 独占（0=空闲 1=占用），注释原称「各 worker 稳定持有各自槽位」
        // 与旧的每文件取模实现不符，现实现为真正的独占：拿到槽持有到文件结束再归还
        var downloadSlotBusy = new int[downloadSlotCount];
        try
        {
            await Parallel.ForEachAsync(toRepair, options, async (entry, ct) =>
        {
            var slot = await AcquireSlotAsync(downloadSlotBusy, ct).ConfigureAwait(false);
            try
            {
                RepairSlotFiles[slot] = entry.WindowsPath;
                RepairSlotTotal[slot] = entry.Size;
                RepairSlotDone[slot] = 0;

                var localPath = Path.Combine(gameDir, entry.LocalPath);
                var tmpPath   = localPath + ".tmp";
                try
                {
                    var url = GetDownloadUrl(baseUrl, dataVersion, entry);
                    Log.Information("SDO repair url: {Url}", url);
                    Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);

                    // P2-10：单文件重试（指数退避），网络抖动一次就标 failed 太脆。
                    // 复查 P2-12：attemptBytes 记录本尝试已计入的全局字节，重试前回退——
                    // 原实现重复累加会让总进度回跳/超读
                    var attempt = 1;
                    var attemptBytes = 0L;
                    while (true)
                    {
                        try
                        {
                            RepairSlotDone[slot] = 0; // 重试清零单文件进度
                            // 去重：签名下载核心走 SdoSignedDownloader.DownloadSignedFileAsync（MD5 校验+原子替换内建）
                            await GamePatch.Patching.SdoFileDownload.SdoSignedDownloader.DownloadSignedFileAsync(
                                client, url, localPath, entry.Md5, entry.Size,
                                onBytesRead: read =>
                                {
                                    Interlocked.Add(ref attemptBytes, read);
                                    var done = Interlocked.Add(ref doneBytes, read);
                                    Interlocked.Exchange(ref RepairDoneBytes, done);
                                    Interlocked.Add(ref RepairSlotDone[slot], read); // P2-12 原子累加；slot 本 worker 独占
                                }, ct).ConfigureAwait(false);
                            break;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (attempt < REPAIR_ATTEMPT_COUNT)
                        {
                            Log.Warning(ex, "SDO repair attempt {Attempt}/{Count} failed: {Path}", attempt, REPAIR_ATTEMPT_COUNT, entry.WindowsPath);
                            var rolledBack = Interlocked.Exchange(ref attemptBytes, 0);
                            if (rolledBack > 0)
                            {
                                var done = Interlocked.Add(ref doneBytes, -rolledBack);
                                Interlocked.Exchange(ref RepairDoneBytes, done);
                            }
                            await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct).ConfigureAwait(false);
                            attempt++;
                        }
                        catch
                        {
                            // 复查 P2-9：最后一次重试失败不满足上面的 filter（attempt 已到上限），
                            // 原实现直接落到外层记 failed，attemptBytes 没回退会让 doneBytes 虚高。
                            // 回退本尝试已计入的字节后原样上抛，由外层统一记 failed
                            var rolledBack = Interlocked.Exchange(ref attemptBytes, 0);
                            if (rolledBack > 0)
                            {
                                var done = Interlocked.Add(ref doneBytes, -rolledBack);
                                Interlocked.Exchange(ref RepairDoneBytes, done);
                            }
                            throw;
                        }
                    }

                    Interlocked.Increment(ref repaired);
                    details.Add(new SdoRepairFileResult(entry.LocalPath, "replaced", entry.Size));
                }
                catch (OperationCanceledException)
                {
                    // P2-10：取消不再计入 failed，直接上抛交给外层返回 cancelled
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    Log.Warning(ex, "SDO repair failed: {Path}", entry.WindowsPath);
                    details.Add(new SdoRepairFileResult(entry.LocalPath, "failed", entry.Size));
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* 清理失败忽略 */ }
                }
                finally
                {
                    // 槽位收尾：充满表示该文件已处理完（UI 按 Done<Total 只显示活跃中的条目）
                    RepairSlotDone[slot] = RepairSlotTotal[slot];
                }
            }
            finally
            {
                // 复查 P1-4：归还槽位（异常路径也归还）
                Volatile.Write(ref downloadSlotBusy[slot], 0);
            }
        }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 用户取消（tryGameRepairCancel）：进行中的连接已中断，已替换文件保留，幂等续传
            RepairPhase = "idle";
            Interlocked.Exchange(ref RepairDoneBytes, doneBytes);
            Log.Information("SDO repair cancelled: repaired={Repaired} failed={Failed} doneBytes={Done}", repaired, failed, doneBytes);
            return new SdoRepairResult("cancelled", repaired, failed, doneBytes, details.ToArray());
        }
        catch (Exception)
        {
            // P2-12：非取消异常也要复位相位，否则 UI 停在 download；异常继续上抛由导出层归一成错误 JSON
            RepairPhase = "idle";
            throw;
        }

        // 对齐官方 GameInstaller：安装/修复完成后确保 ffxivgame.bck 与 .ver 一致。
        // .bck 是官方安装器的产物、不在清单里，缺了它客户端版本校验过不去（2026-12-12 全新安装实测黑屏）。
        // gameDir 是安装根而 .ver/.bck 在 game/ 下（复查 P0-2：原写法漏 game 段，File.Exists 恒 false，拷贝从未执行过）
        var verPath = Path.Combine(gameDir, "game", "ffxivgame.ver");
        var bckPath = Path.Combine(gameDir, "game", "ffxivgame.bck");
        if (File.Exists(verPath))
        {
            try { File.Copy(verPath, bckPath, overwrite: true); }
            catch (Exception ex) { Log.Warning(ex, "SDO repair: 写入 ffxivgame.bck 失败"); }
        }

        // 游戏存档根目录必须预先存在：缺了它客户端在大厅握手阶段卡死（2026-12-12 全新安装实测，补上空目录即恢复）。
        // 游戏自己只写这个目录里的文件、不会创建目录本身，官方安装器会建，V3 全量下载不会。
        // gameDir 是安装根目录而清单 LocalPath 自带 game/ 前缀，存档目录必须在 game/ 下
        //（与 Swift 侧 Settings.gameConfigPath = game/My Games/... 一致）；
        // 2026-12-19 发现原写法漏了 game 段，导致下载完成后根目录多出一个无人读取的 My Games
        try { Directory.CreateDirectory(Path.Combine(gameDir, "game", "My Games", "FINAL FANTASY XIV - A Realm Reborn")); }
        catch (Exception ex) { Log.Warning(ex, "SDO repair: 创建 My Games 存档目录失败"); }

        Interlocked.Exchange(ref RepairDoneBytes, totalBytes);
        RepairPhase = "idle";
        var state = failed == 0 ? "ok" : (repaired > 0 ? "partial" : "failed");
        Log.Information("SDO repair done: state={State} repaired={Repaired} failed={Failed}", state, repaired, failed);
        return new SdoRepairResult(state, repaired, failed, totalBytes, details.ToArray());
    }

    // ---------- V3 增量更新（AtmoOmen GamePatch 架构：版本图 → 增量 zip → vcdiff 应用） ----------

    /// <summary>V3 增量更新进度（轮询用）。复查第4轮 L9：进度回调线程写、导出轮询线程读，
    /// string/bool 用 volatile 保证跨线程可见性；long 写走 Volatile.Write 与导出侧 Volatile.Read 配对</summary>
    public static volatile string V3Phase  = string.Empty;
    public static volatile string V3File   = string.Empty;
    public static long   V3Progress;
    public static long   V3Total;
    public static long   V3Speed;
    public static volatile bool   V3IsByteProgress;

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
        // P0-2：取消源在每次运行开头重建——沿用上一轮遗留（可能已取消）的实例会让本轮立即被取消。
        // 复查第4轮 L9：旧实例有意不 Dispose——CancelV3Update 可能并发引用 V3Cts，
        // Dispose 需要与 Cancel 共用锁才安全，而每轮只泄漏一个 CTS 量级可忽略；保持现状
        var v3Cts = new CancellationTokenSource();
        V3Cts = v3Cts;

        // 复查第3轮 P0-2：先消费待取消标志——用户在上一轮导出开始前点的取消在此生效，
        // 本轮立即以 cancelled 返回；本轮内新到的取消请求经 V3Cts 直接生效
        var pending = v3CancelPending;
        v3CancelPending = false;
        if (pending)
        {
            Log.Information("SDO V3 update: 开始前收到取消请求, 以 cancelled 返回");
            return new SdoV3UpdateResult("cancelled", 0, 0, 0);
        }

        try
        {
            var currentVersion = CommonRepository.Ffxiv.GetVer(gamePath);
            using var metadataClient = new GamePatchMetadataClient();
            var plan = await metadataClient.BuildUpdatePlan(currentVersion, forceUpdate: false).ConfigureAwait(false);

            if (plan == null)
                return new SdoV3UpdateResult("up-to-date", 0, 0, 0);

            // xdelta shim dylib 解析顺序：AppSupport/lib（手动部署覆盖）→ app 包内 Frameworks/
            // （构建阶段 Embed Libraries 复制并签名）→ AppContext.BaseDirectory（开发期回退）。
            var shimFileName = OperatingSystem.IsWindows()
                                   ? "xivlauncher_xdelta_shim.dll"
                                   : "libxivlauncher_xdelta_shim.dylib";
            var executableDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            var shimCandidates = new[]
            {
                Path.Combine(CnPaths.ApplicationSupport, "lib", shimFileName),
                Path.Combine(executableDir, "..", "Frameworks", shimFileName),
                Path.Combine(AppContext.BaseDirectory, shimFileName),
            };

            var shimPath = shimCandidates.FirstOrDefault(File.Exists);
            if (shimPath == null)
                return new SdoV3UpdateResult("shim-missing", 0, 0, 0);

            using var installer = new GamePatchInstaller();
            var vcdiff = new VCDIFFClient(shimPath);

            var progress = new Progress<GamePatchProgress>(p =>
            {
                V3Phase    = p.PhaseText;
                V3File     = p.CurrentFile;
                Volatile.Write(ref V3Progress, (long)p.Progress);
                Volatile.Write(ref V3Total, (long)p.Total);
                Volatile.Write(ref V3Speed, p.Speed);
                V3IsByteProgress = p.IsByteProgress;
            });

            var patchPath = Directory.CreateDirectory(patchStorePath);

            // P2-8：磁盘空间预检。增量包大小要逐跳拉清单才可知，这里用保守下限（10 GB）——
            // 覆盖增量包 + 兜底全量下载（13 GB 级文件）的合理余量，不足时提前失败别让用户白等
            // 同修复预检：按挂载点找卷，Path.GetPathRoot 在 Unix 上会错查系统盘
            var updateDrive = FindDriveForPath(gamePath.FullName);
            if (updateDrive != null)
            {
                var freeBytes = updateDrive.AvailableFreeSpace;
                const long minFreeBytes = 10L * 1024 * 1024 * 1024;
                if (freeBytes < minFreeBytes)
                {
                    Log.Warning("SDO V3 update: 磁盘空间不足, 卷 {Volume} 可用 {Free} 字节, 预检下限 {Min} 字节",
                        updateDrive.Name, freeBytes, minFreeBytes);
                    return new SdoV3UpdateResult("disk-full", 0, 0, 0);
                }
            }

            try
            {
                await installer.InstallAsync(
                    plan, gamePath, patchPath, vcdiff,
                    // P0-2 续跑：保留包缓存（重跑按 size+MD5 复用）+ .done 标记支持整包跳过；
                    // 取消/失败时 patchstore 一并保留，只有全链成功后才清
                    keepPatches: true,
                    progressUpdateInterval: TimeSpan.FromMilliseconds(500),
                    progress,
                    v3Cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log.Information("SDO V3 update cancelled after {Packages} packages", installer.CompletedPackageCount);
                return new SdoV3UpdateResult("cancelled", installer.CompletedPackageCount, 0, 0);
            }

            var newVersion = CommonRepository.Ffxiv.GetVer(gamePath);
            Log.Information("SDO V3 update done: {From} -> {To} (ver now {New})", plan.CurrentDataVersion, plan.TargetDataVersion, newVersion);

            // 复查 P0-1：版本未推进到目标不能报 ok——否则 UI 提示「更新完成」而文件可能是混合版本。
            // 返回 incomplete 并保留 patchstore（含 .done 标记），用户重新点更新可续跑补齐
            if (!string.Equals(newVersion, plan.TargetGameVersion, StringComparison.Ordinal))
            {
                Log.Warning("[V3Patch] 版本未推进到目标（now {Now} / target {Target}）, 返回 incomplete 并保留更新包缓存 {Store}",
                    newVersion, plan.TargetGameVersion, patchStorePath);
                return new SdoV3UpdateResult("incomplete", installer.CompletedPackageCount, 0, 0);
            }

            // 版本已推进到目标才清空 patchstore（keepPatches:true 否则会无限累积）
            try
            {
                Directory.Delete(patchStorePath, true);
                Log.Information("[V3Patch] 全链完成, 清理更新包缓存 {Path}", patchStorePath);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[V3Patch] 清理更新包缓存失败（不影响更新结果）{Path}", patchStorePath);
            }

            return new SdoV3UpdateResult("ok", plan.Packages.Count, plan.Packages.Count, 0);
        }
        finally
        {
            // 复查第3轮 P0-2：任何退出路径（运行中被取消 / 正常完成 / 异常）都清空待取消标志，
            // 否则「取消一次 → 下一次更新被开头检查吞掉」；取消请求本身仍由 V3Cts 即时生效
            v3CancelPending = false;
        }
    }
}

/// <summary>V3 版本检查结果：State = up-to-date / needs-update</summary>
public record SdoV3PlanResult(string State, string CurrentVersion, string TargetVersion, SdoV3PackageInfo[] Packages);

public record SdoV3PackageInfo(string Name, string From, string To, string VersionView);

public record SdoV3UpdateResult(string State, int PackagesApplied, int PackagesFailed, long TotalBytes);

public record SdoV3UpdateProgress(string Phase, string File, long Progress, long Total, long Speed, bool IsByteProgress);
