using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Serilog;
using XIVLauncher.Core.Constants;
using XIVLauncher.GamePatch.Integrity.Models;
using XIVLauncher.GamePatch.Models;
using XIVLauncher.GamePatch.Update.Models;

namespace XIVLauncher.GamePatch.Update;

public sealed class GamePatchInstaller : IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        NumberHandling              = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver            = PatchJsonContext.Default
    };

    private readonly HttpClient client = new()
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy  = HttpVersionPolicy.RequestVersionOrLower
    };

    public GamePatchInstaller() =>
        client.DefaultRequestHeaders.UserAgent.ParseAdd(USER_AGENT);

    /// <summary>本轮已完整应用（含 .ver 推进）的更新包数（P0-2：取消时上报已完成进度）</summary>
    public int CompletedPackageCount { get; private set; }

    public void Dispose() =>
        client.Dispose();

    public async Task InstallAsync
    (
        GameUpdatePlan                plan,
        DirectoryInfo                 gamePath,
        DirectoryInfo                 patchPath,
        VCDIFFClient                  vcdiffClient,
        bool                          keepPatches,
        TimeSpan                      progressUpdateInterval,
        IProgress<GamePatchProgress>? progress,
        CancellationToken             cancellationToken
    )
    {
        var packageRoot = Path.Combine(patchPath.FullName, "v3");
        Directory.CreateDirectory(packageRoot);

        Log.Information
        (
            "[V3Patch] 开始安装更新, 游戏 {GamePath}, 补丁 {PatchPath}, 包数量 {PackageCount}, 保留补丁 {KeepPatches}",
            gamePath.FullName,
            patchPath.FullName,
            plan.Packages.Count,
            keepPatches
        );

        Log.Information("[V3Patch] 正在获取完整性清单 {Url}", SdoInfos.CLIENT_ALL_FILES_LIST_URL);
        var sourceFilesText = await client.GetStringAsync(SdoInfos.CLIENT_ALL_FILES_LIST_URL, cancellationToken).ConfigureAwait(false);
        var sourceFileLines = sourceFilesText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var sourceFiles     = new Dictionary<string, (long Size, string Md5, string DownloadPath)>(StringComparer.OrdinalIgnoreCase);
        var sourceBaseURL   = string.Empty;
        var sourceVersion   = string.Empty;

        if (sourceFileLines.Length > 0)
        {
            var headerParts = sourceFileLines[0].Split('|');
            if (headerParts.Length >= 1)
                sourceBaseURL = headerParts[0];

            if (headerParts.Length >= 3)
                sourceVersion = headerParts[2];
        }

        foreach (var line in sourceFileLines.Skip(1))
        {
            var lineParts = line.Split('|');
            if (lineParts.Length < 3)
                continue;

            if (!GamePathNormalizer.TryNormalizeGameRelativePath(lineParts[0], out var gameRelativePath) ||
                !long.TryParse(lineParts[1], out var fileSize)                                           ||
                fileSize < 0)
                continue;

            sourceFiles[gameRelativePath] = (fileSize, lineParts[2], GamePathNormalizer.NormalizeDownloadPath(lineParts[0]));
        }

        if (sourceFiles.Count == 0)
            throw new InvalidDataException("未能解析 V3 完整性清单");

        Log.Information("[V3Patch] 完整性清单解析完成, 版本 {SourceVersion}, 文件数 {FileCount}", sourceVersion, sourceFiles.Count);

        var reachedTargetFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var state              = new PackageApplyState();

        for (var packageIndex = 0; packageIndex < plan.Packages.Count; packageIndex++)
        {
            var package    = plan.Packages[packageIndex];
            var isFinalHop = string.Equals(sourceVersion, package.To, StringComparison.Ordinal);
            var packageName = string.IsNullOrWhiteSpace(package.Name) ?
                                  $"{package.From}-{package.To}" :
                                  package.Name;

            foreach (var invalidChar in Path.GetInvalidFileNameChars())
                packageName = packageName.Replace(invalidChar, '_');

            var packageDirectory = Path.Combine(packageRoot, packageName);
            Directory.CreateDirectory(packageDirectory);
            var packageDoneMarker = keepPatches ? packageDirectory + ".done" : null;

            var packagePhaseSuffix = plan.Packages.Count > 1 ?
                                         $"（更新包 {packageIndex + 1}/{plan.Packages.Count}）" :
                                         string.Empty;

            // 续跑（复查 P0-1）：标记存在不足以证明本地确实应用过该包——patchstore 跨安装共享、
            // 或本地文件被回退后，凭标记跳过会静默产出混合版本且永久卡住。标记内容记录包完成时的
            // 本地 game/ffxivgame.ver，跳过前要求本地版本不落后于它；读取失败或无法判定一律不跳过
            //（宁可重跑该包：幂等、已有文件按 size+MD5 复用，不会损坏）
            if (packageDoneMarker != null && File.Exists(packageDoneMarker))
            {
                var recordedVer = (await File.ReadAllTextAsync(packageDoneMarker, cancellationToken).ConfigureAwait(false)).Trim();
                var localVer    = ReadLocalGameVersion(gamePath.FullName);
                // 复查第3轮 P1-6：分段数值比较（字典序在版本号不补零时会误判，如 9 > 11）；
                // 任一版本为空或解析失败时 CompareGameVersion 返回 int.MinValue → 不跳过（宁可重跑）
                var canSkip     = CompareGameVersion(localVer, recordedVer) >= 0;
                if (canSkip)
                {
                    // 复查 P1-6：续跑跳过的包也计数（语义=本轮已确认完成的包数，含上轮遗留），
                    // 否则取消/中断上报的「已完成 N 个包」偏小
                    CompletedPackageCount++;
                    Log.Information("[V3Patch] 更新包上轮已完成, 续跑跳过 {PackageName}（本地版本 {Local} 不落后于标记 {Recorded}）",
                        packageName, localVer, recordedVer);
                    continue;
                }
                Log.Information("[V3Patch] 续跑标记校验未通过（标记记录 {Recorded}, 本地 {Local}）, 删除陈旧标记并重新处理 {PackageName}",
                    recordedVer, localVer, packageName);
                File.Delete(packageDoneMarker);
            }

            Log.Information
            (
                "[V3Patch] 开始处理更新包 {PackageIndex}/{PackageCount}, 名称 {PackageName}, 版本 {FromVersion} -> {ToVersion}, 清单 {FileListURL}",
                packageIndex + 1,
                plan.Packages.Count,
                packageName,
                package.From,
                package.To,
                package.FileListURL
            );

            progress?.Report
            (
                new()
                {
                    PhaseText   = $"正在获取更新清单{packagePhaseSuffix}",
                    CurrentFile = package.FileListURL
                }
            );

            var fileListURLs = BuildDownloadUrls(package.FileListURL, plan.BaseURL, plan.BackupBaseURL);
            var fileListJSON = await DownloadStringAsync(fileListURLs, cancellationToken).ConfigureAwait(false);
            var fileList     = JsonSerializer.Deserialize<GamePackageFileList>(fileListJSON, SerializerOptions) ?? throw new InvalidDataException("未能解析 V3 更新清单");

            if (fileList.FileList.Count == 0)
                throw new InvalidDataException("V3 更新清单为空");

            var  packageFiles  = BuildPackageFilePaths(packageDirectory, fileList.FileList);
            long totalDownload = 0;

            foreach (var entry in fileList.FileList)
            {
                if (entry.Size < 0 || long.MaxValue - totalDownload < entry.Size)
                    throw new InvalidDataException($"V3 更新包文件大小无效: {entry.Path}");

                totalDownload += entry.Size;
            }

            Log.Information("[V3Patch] 更新包清单解析完成, 文件数 {FileCount}, 下载大小 {TotalDownload}", fileList.FileList.Count, totalDownload);

            state.BeginPackage(progressUpdateInterval);

            await Parallel.ForAsync
            (
                0,
                fileList.FileList.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Math.Max(Environment.ProcessorCount, 1), MAX_PACKAGE_DOWNLOAD_CONCURRENCY),
                    CancellationToken      = cancellationToken
                },
                async (entryIndex, token) =>
                {
                    var entry         = fileList.FileList[entryIndex];
                    var localFilePath = packageFiles[entryIndex];
                    var fileName      = Path.GetFileName(localFilePath);

                    if (File.Exists(localFilePath))
                    {
                        var fileInfo = new FileInfo(localFilePath);

                        if (fileInfo.Length == entry.Size && await IsFileValidAsync(localFilePath, entry.Md5, token).ConfigureAwait(false))
                        {
                            Log.Information("[V3Patch] 更新包文件已存在且校验通过 {FileName}, 大小 {Size}", fileName, entry.Size);
                            Interlocked.Add(ref state.Downloaded, entry.Size);
                            Interlocked.Increment(ref state.ReusedPackageFileCount);
                            ReportDownloadProgress(fileName, 0, true);
                            return;
                        }
                    }

                    var primaryDownloadBaseURL = string.IsNullOrWhiteSpace(fileList.BaseURL) ?
                                                     plan.BaseURL :
                                                     fileList.BaseURL;
                    var backupDownloadBaseURL = string.IsNullOrWhiteSpace(fileList.BackupBaseURL) ?
                                                    plan.BackupBaseURL :
                                                    fileList.BackupBaseURL;
                    var downloadUrls = BuildDownloadUrls
                    (
                        entry.URL,
                        primaryDownloadBaseURL,
                        backupDownloadBaseURL,
                        plan.BaseURL,
                        plan.BackupBaseURL
                    );

                    await DownloadFileAsync
                        (
                            downloadUrls,
                            localFilePath,
                            entry.Md5,
                            entry.Size,
                            byteDelta => ReportDownloadProgress(fileName, byteDelta, false),
                            token
                        )
                        .ConfigureAwait(false);

                    ReportDownloadProgress(fileName, 0, true);
                }
            ).ConfigureAwait(false);

            List<KeyValuePair<string, string>>? deltaMap     = null;
            var                                 deltaEntries = new Dictionary<string, (int PackageFileIndex, string EntryName)>(StringComparer.OrdinalIgnoreCase);

            for (var packageFileIndex = 0; packageFileIndex < packageFiles.Length; packageFileIndex++)
            {
                await using var archive = await ZipFile.OpenReadAsync(packageFiles[packageFileIndex], cancellationToken).ConfigureAwait(false);

                if (deltaMap == null)
                {
                    var mapEntry = archive.GetEntry("patch_delta_direct.dat");

                    if (mapEntry != null)
                    {
                        await using var stream   = await mapEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
                        var             document = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);

                        deltaMap =
                        [
                            .. document.Descendants("DeltaPathSubItem")
                                       .Select
                                       (element => new KeyValuePair<string, string>
                                            (element.Attribute("Key")?.Value ?? string.Empty, element.Attribute("Value")?.Value ?? string.Empty)
                                       )
                                       .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Value))
                        ];
                    }
                }

                foreach (var entry in archive.Entries)
                {
                    if (!entry.FullName.EndsWith(".delta", StringComparison.OrdinalIgnoreCase))
                        continue;

                    deltaEntries.TryAdd(entry.FullName.Replace('\\', '/'), (packageFileIndex, entry.FullName));
                }
            }

            if (deltaMap == null)
                throw new InvalidDataException("更新包缺少 patch_delta_direct.dat");

            var deltaSources = new (int PackageFileIndex, string EntryName)[deltaMap.Count];

            for (var deltaIndex = 0; deltaIndex < deltaMap.Count; deltaIndex++)
            {
                var deltaEntryPath = deltaMap[deltaIndex].Value.Replace('\\', '/');

                if (!deltaEntries.TryGetValue(deltaEntryPath, out var source))
                    throw new FileNotFoundException($"更新包缺少差分文件: {deltaEntryPath}");

                deltaSources[deltaIndex] = source;
            }

            var applyTotal = deltaMap.Count;
            // P0-2：预检比对的是最新清单 MD5，干净路径下中间跳产物不可能命中，恒开会白读盘；
            // 检测到续跑痕迹（复用了上轮留下的包文件，或 patchstore 里有完成标记）才值得预检
            var verifyExistingFiles = state.ReusedPackageFileCount > 0 ||
                                      Directory.EnumerateFiles(packageRoot, "*.done").Any();

            Log.Information("[V3Patch] 更新包差分索引解析完成, 差分数 {DeltaCount}, 压缩包数 {ArchiveCount}", applyTotal,          packageFiles.Length);
            Log.Information("[V3Patch] 目标文件预检 {PrecheckTargetFiles}, 包 {PackageName}",      verifyExistingFiles, packageName);

            var regularIndices = new List<int>(applyTotal);
            var versionIndices = new List<int>(applyTotal);

            for (var deltaIndex = 0; deltaIndex < applyTotal; deltaIndex++)
            {
                var isVersion = deltaMap[deltaIndex].Key.EndsWith(".ver", StringComparison.OrdinalIgnoreCase);

                if (isVersion)
                    versionIndices.Add(deltaIndex);
                else
                    regularIndices.Add(deltaIndex);
            }

            await Parallel.ForAsync
            (
                0,
                regularIndices.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, MAX_CONCURRENT_MERGES),
                    CancellationToken      = cancellationToken
                },
                async (index, token) => await ApplyOneAsync(regularIndices[index], token).ConfigureAwait(false)
            ).ConfigureAwait(false);

            foreach (var deltaIndex in versionIndices)
                await ApplyOneAsync(deltaIndex, cancellationToken).ConfigureAwait(false);

            if (!keepPatches)
            {
                Log.Information("[V3Patch] 删除更新包缓存 {PackageDirectory}", packageDirectory);
                Directory.Delete(packageDirectory, true);
            }
            else
            {
                // 续跑标记（复查 P0-1）：内容记录包完成时的本地版本，重跑跳过前据它校验（见上方
                // 跳过逻辑）。旧版写空串、凭存在即跳过，跨安装/本地回退时会静默产出混合版本
                await File.WriteAllTextAsync(packageDoneMarker!, ReadLocalGameVersion(gamePath.FullName) ?? string.Empty, cancellationToken).ConfigureAwait(false);
            }

            CompletedPackageCount++;

            Log.Information("[V3Patch] 更新包处理完成 {PackageName}", packageName);

            continue;

            void ReportApplyProgress
            (
                string phaseText,
                string currentFile,
                double fileFraction,
                bool   force = false
            )
            {
                var ticks    = Stopwatch.GetTimestamp();
                var previous = Interlocked.Read(ref state.LastApplyReportTicks);

                if (!force &&
                    (ticks - previous < state.ReportIntervalTicks || Interlocked.CompareExchange(ref state.LastApplyReportTicks, ticks, previous) != previous))
                    return;

                var currentApplied = Interlocked.Read(ref state.Applied);
                progress?.Report
                (
                    new()
                    {
                        PhaseText      = phaseText,
                        CurrentFile    = currentFile,
                        Progress       = currentApplied + fileFraction,
                        Total          = applyTotal,
                        StatusText     = $"{currentApplied}/{applyTotal}",
                        IsByteProgress = false
                    }
                );
            }

            async Task ApplyOneAsync
            (
                int               deltaIndex,
                CancellationToken token
            )
            {
                var targetRelativePath = deltaMap[deltaIndex].Key;

                if (!GamePathNormalizer.TryNormalizeGameRelativePath(targetRelativePath, out var gameRelativePath))
                    throw new InvalidDataException($"更新包目标路径无效: {targetRelativePath}");

                var (packageFileIndex, entryName) = deltaSources[deltaIndex];
                var archivePath = packageFiles[packageFileIndex];
                var targetPath  = GamePathNormalizer.CombineWithRootPath(gamePath.FullName, gameRelativePath);
                var fileExists  = File.Exists(targetPath);

                if (reachedTargetFiles.ContainsKey(gameRelativePath))
                {
                    var skipped = Interlocked.Increment(ref state.Applied);
                    Log.Information("[V3Patch] 文件已回退至目标版本, 跳过后续差分 {Path}, 进度 {Applied}/{Total}", targetRelativePath, skipped, applyTotal);
                    ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);
                    return;
                }

                var expectedTargetMd5  = string.Empty;
                var expectedTargetSize = -1L;
                var targetDownloadPath = GamePathNormalizer.ToCanonicalSdoPathFromGameRelativePath(gameRelativePath);
                var hasTargetFile      = sourceFiles.TryGetValue(gameRelativePath, out var targetFile);

                if (hasTargetFile)
                {
                    expectedTargetMd5  = targetFile.Md5;
                    expectedTargetSize = targetFile.Size;
                    targetDownloadPath = targetFile.DownloadPath;
                }
                else if (string.Equals
                             (gameRelativePath, "game/ffxivgame.ver", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrWhiteSpace(plan.TargetGameVersion))
                {
                    var targetVersionBytes = Encoding.ASCII.GetBytes(plan.TargetGameVersion);
                    expectedTargetMd5  = Convert.ToHexString(MD5.HashData(targetVersionBytes));
                    expectedTargetSize = targetVersionBytes.Length;
                }

                if (isFinalHop && (expectedTargetSize < 0 || string.IsNullOrWhiteSpace(expectedTargetMd5)))
                {
                    // P2-7（复查）：最后一跳目标不在最新清单 = 该文件在新版被删除。普通文件跳过并登记，
                    // 不让整个更新失败，也不擅自删文件（多余文件交给「修复游戏文件」处理）。
                    // 版本文件例外必须硬失败：.ver 被跳过 = 版本不推进却可能报成功（与复查 P0-1 的
                    // incomplete 语义叠加成「成功但没更新」的静默混合版本）
                    if (gameRelativePath.EndsWith(".ver", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"版本文件不在最新清单且计划无目标版本, 版本无法推进, 更新中止: {targetRelativePath}");
                    Log.Warning("[V3Patch] 目标不在最新清单, 跳过差分 {Path}", targetRelativePath);
                    reachedTargetFiles.TryAdd(gameRelativePath, 0);
                    Interlocked.Increment(ref state.Applied);
                    ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);
                    return;
                }

                var isVersionFile    = gameRelativePath.EndsWith(".ver", StringComparison.OrdinalIgnoreCase);
                var isSmallFile      = expectedTargetSize is >= 0 and < SMALL_FILE_MD5_THRESHOLD;
                var isSmallOrVersion = isSmallFile || isVersionFile;
                var isLargeFile      = expectedTargetSize >= LARGE_FILE_THRESHOLD;
                var allowInPlace     = !isSmallOrVersion && fileExists;
                // P1-5（复查修正）：最终 hop 的 MD5 校验放宽到 ≤64MB（覆盖全部 .index/.index2/.dll/.ver）。
                // 注意 shim 在 compute_md5=true 时必走整文件重建（xdelta_bridge 只在 !compute_md5 时
                // 才允许原位合并），16–64MB 文件因此额外付出「写临时完整文件 + File.Move」的 I/O——
                // 保留 64MB 是有意取舍：换取这批中小文件的完整性硬校验。GB 级 .dat0/.bk2 保持
                // 大小 + xdelta 窗口校验，不做全量 MD5。
                var computeMd5       = isFinalHop        && (isVersionFile || expectedTargetSize is >= 0 and < MD5_COMPUTE_THRESHOLD);
                // 中间跳的差分产物是中间版本，大小与最新清单必然不同：合并校验不能用最新清单口径
                var verifyAgainstManifest = isFinalHop;

                if (verifyExistingFiles && fileExists && isSmallOrVersion && !string.IsNullOrWhiteSpace(expectedTargetMd5))
                {
                    var precheckStartTicks = Stopwatch.GetTimestamp();
                    var targetInfo         = new FileInfo(targetPath);
                    var isTargetVersion = (expectedTargetSize < 0 || targetInfo.Length == expectedTargetSize) &&
                                          await IsFileValidAsync(targetPath, expectedTargetMd5, token).ConfigureAwait(false);
                    Interlocked.Add(ref state.PrecheckTicks, Stopwatch.GetTimestamp() - precheckStartTicks);

                    if (isTargetVersion)
                    {
                        var skipped = Interlocked.Increment(ref state.Applied);
                        reachedTargetFiles.TryAdd(gameRelativePath, 0);
                        Log.Information("[V3Patch] 更新文件已是目标版本, 跳过 {Path}, 进度 {Applied}/{Total}", targetRelativePath, skipped, applyTotal);
                        ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);
                        return;
                    }
                }

                ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);

                var fileProgress = new InlineProgress<double>
                    (fraction => ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, fraction));

                // 复查 P1-3/P1-5：合并将走重建（非原位）时做空间预检——重建要写临时完整文件，
                // 原位合并不需要额外空间。实际是否原位由 shim 决定：allow_in_place 且 !compute_md5
                // 才原位（复查 §1.7），C# 侧按同一条件判定；尺寸取清单期望与现有文件长度的较大者
                //（中间跳产物 ≠ 最新清单尺寸，这是保守上限，shim 实际产物可能更小）
                var effectiveInPlace = fileExists && allowInPlace && !computeMd5;
                if (!effectiveInPlace)
                {
                    var existingLen = fileExists ? new FileInfo(targetPath).Length : 0;
                    var worstCase   = Math.Max(expectedTargetSize, existingLen);
                    if (worstCase > 0)
                        EnsureFreeSpaceForRebuild(targetPath, worstCase);
                }

                var gateHeld = false;

                if (isLargeFile)
                {
                    await state.LargeFileGate.WaitAsync(token).ConfigureAwait(false);
                    gateHeld = true;
                }

                try
                {
                    var               mergeStartTicks = Stopwatch.GetTimestamp();
                    VCDIFFApplyResult applyResult;

                    try
                    {
                        applyResult = await vcdiffClient.ApplyVCDIFFAsync
                                                        (
                                                            fileExists ?
                                                                targetPath :
                                                                string.Empty,
                                                            targetPath,
                                                            archivePath,
                                                            entryName,
                                                            verifyAgainstManifest ?
                                                                expectedTargetSize :
                                                                -1L,
                                                            allowInPlace,
                                                            computeMd5,
                                                            fileProgress,
                                                            token
                                                        )
                                                        .ConfigureAwait(false);

                        // 产物自校验放在内层 try 里：大小/摘要不符走 catch 的兜底全量下载，
                        // 而不是让整个更新失败。中间跳没有最新清单口径，用 shim 统计的目标字节数自校验。
                        // 注意（复查 §1.7）：重建路径的 TotalTargetBytes 取自写完后的实际文件大小，
                        // 比对是恒等式；只有原位路径（窗口累计）才有独立校验意义。
                        // TotalTargetBytes==0 时无法校验，打 warning 而不是静默放过
                        if (applyResult.TotalTargetBytes > 0 &&
                            new FileInfo(targetPath).Length != applyResult.TotalTargetBytes)
                            throw new InvalidDataException($"V3 差分产物大小不匹配: {targetRelativePath}");
                        else if (applyResult.TotalTargetBytes == 0)
                            Log.Warning("[V3Patch] shim 未上报目标字节数, 跳过产物大小自校验: {Path}", targetRelativePath);

                        if (computeMd5 && !VCDIFFDigestMatches(applyResult, expectedTargetMd5))
                            throw new InvalidDataException($"V3 差分产物校验失败: {targetRelativePath}");
                    }
                    catch (Exception ex) when
                        (!token.IsCancellationRequested &&
                         ex is IOException or InvalidDataException or TimeoutException or InvalidOperationException or Win32Exception
                             or UnauthorizedAccessException)
                    {
                        Interlocked.Add(ref state.MergeTicks, Stopwatch.GetTimestamp() - mergeStartTicks);

                        // 注意：这里比对的是最新版清单 MD5——只有「上次兜底/更新已把文件拉到最新版」的文件才会命中
                        if (!string.IsNullOrWhiteSpace(expectedTargetMd5) &&
                            File.Exists(targetPath)                       &&
                            await IsFileValidAsync(targetPath, expectedTargetMd5, token).ConfigureAwait(false))
                        {
                            var skipped = Interlocked.Increment(ref state.Applied);
                            reachedTargetFiles.TryAdd(gameRelativePath, 0);
                            Log.Information("[V3Patch] 更新文件已是目标版本, 跳过 {Path}, 进度 {Applied}/{Total}", targetRelativePath, skipped, applyTotal);
                            ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);
                            return;
                        }

                        Log.Warning(ex, "[V3Patch] 差分合并失败, 回退下载目标版本完整文件 {Path}", targetRelativePath);

                        if (string.IsNullOrWhiteSpace(sourceBaseURL) || !hasTargetFile)
                        {
                            Log.Error("[V3Patch] 目标清单缺少文件或缺少下载地址, 无法回退 {Path}", targetRelativePath);
                            throw;
                        }

                        ReportApplyProgress($"正在修复更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);

                        using var fallbackDownloader = new GameFileDownloader();
                        fallbackDownloader.ProgressReportInterval = Math.Max(1, (int)progressUpdateInterval.TotalMilliseconds);
                        fallbackDownloader.Construct
                        (
                            [
                                new IntegrityPathEntry
                                (
                                    0,
                                    targetDownloadPath,
                                    GamePathNormalizer.ToCanonicalSdoPathFromGameRelativePath(gameRelativePath),
                                    gameRelativePath,
                                    gameRelativePath["game/".Length..],
                                    expectedTargetMd5,
                                    (ulong)expectedTargetSize
                                )
                            ],
                            sourceBaseURL,
                            sourceVersion
                        );

                        // CN mac（2026-12-11）：回退全量下载也上报字节进度（走下载区），
                        // GB 级重下期间下载条/速度不能停摆；安装条保持当前 applied/total。
                        // 多个回退下载并发（LargeFileGate=4），必须聚合为全局累计，否则下载条在各文件间来回跳
                        Interlocked.Add(ref state.FallbackTotal, expectedTargetSize);
                        long fbLastBytes = 0;
                        fallbackDownloader.OnInstallProgress +=
                            (index, fileProgress, fileTotal, totalProgress, total, taskState) =>
                            {
                                var delta = Math.Max(0, totalProgress - Interlocked.Exchange(ref fbLastBytes, totalProgress));
                                var done = Interlocked.Add(ref state.FallbackDownloaded, delta);
                                // 速度取全局聚合窗口（所有并发回退文件的总速率），单文件速率会被误读为单路下载
                                var nowTicks = Stopwatch.GetTimestamp();
                                long speed = 0;
                                var lastTicks = Interlocked.Read(ref state.FallbackSpeedTicks);
                                if (lastTicks != 0)
                                {
                                    var dt = nowTicks - lastTicks;
                                    var db = done - Interlocked.Read(ref state.FallbackSpeedBytes);
                                    if (dt > 0 && db > 0)
                                        speed = db * Stopwatch.Frequency / dt;
                                }
                                Interlocked.Exchange(ref state.FallbackSpeedTicks, nowTicks);
                                Interlocked.Exchange(ref state.FallbackSpeedBytes, done);
                                progress?.Report
                                (
                                    new()
                                    {
                                        PhaseText      = $"正在下载完整文件{packagePhaseSuffix}",
                                        CurrentFile    = targetRelativePath,
                                        Progress       = done,
                                        Total          = Interlocked.Read(ref state.FallbackTotal),
                                        Speed          = speed,
                                        IsByteProgress = true
                                    }
                                );
                            };

                        await fallbackDownloader.VerifyFiles(gamePath.FullName, false, 1, token).ConfigureAwait(false);

                        if (fallbackDownloader.GetBrokenFiles().Count > 0)
                        {
                            fallbackDownloader.QueueInstall(0, targetDownloadPath);
                            await fallbackDownloader.Install(gamePath.FullName, 1, token).ConfigureAwait(false);
                        }

                        var repairedInfo = new FileInfo(targetPath);
                        if (repairedInfo.Length != expectedTargetSize ||
                            !await IsFileValidAsync(targetPath, expectedTargetMd5, token).ConfigureAwait(false))
                            throw new InvalidDataException($"完整目标文件回退校验失败: {targetRelativePath}", ex);

                        Interlocked.Increment(ref state.RebuildFileCount);
                        reachedTargetFiles.TryAdd(gameRelativePath, 0);
                        var repaired = Interlocked.Increment(ref state.Applied);
                        Log.Information("[V3Patch] 完整目标文件回退完成 {Path}, 进度 {Applied}/{Total}", targetRelativePath, repaired, applyTotal);
                        ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);
                        return;
                    }

                    Interlocked.Add(ref state.MergeTicks, Stopwatch.GetTimestamp() - mergeStartTicks);

                    if (applyResult.UsedInPlace)
                    {
                        Interlocked.Increment(ref state.InPlaceFileCount);
                        Interlocked.Add(ref state.TotalSkippedBytes, applyResult.SkippedBytes);
                    }
                    else
                    {
                        Interlocked.Increment(ref state.RebuildFileCount);
                    }

                    Interlocked.Add(ref state.TotalWrittenBytes, applyResult.WrittenBytes);

                    var completed = Interlocked.Increment(ref state.Applied);
                    Log.Information
                    (
                        "[V3Patch] 更新文件安装完成 {Path}, 原位 {InPlace}, 跳过 {SkippedBytes}, 写入 {WrittenBytes}, 进度 {Applied}/{Total}",
                        targetRelativePath,
                        applyResult.UsedInPlace,
                        applyResult.SkippedBytes,
                        applyResult.WrittenBytes,
                        completed,
                        applyTotal
                    );
                    ReportApplyProgress($"正在安装更新文件{packagePhaseSuffix}", targetRelativePath, 0, true);
                }
                finally
                {
                    if (gateHeld)
                        state.LargeFileGate.Release();
                }
            }


            void ReportDownloadProgress
            (
                string fileName,
                long   byteDelta,
                bool   force
            )
            {
                var current = Interlocked.Add(ref state.Downloaded, byteDelta);
                if (byteDelta != 0)
                    Interlocked.Add(ref state.NetworkDownloaded, byteDelta);

                var ticks    = Stopwatch.GetTimestamp();
                var previous = Interlocked.Read(ref state.LastDownloadReportTicks);
                if (!force &&
                    (ticks - previous                                                                < state.ReportIntervalTicks ||
                     Interlocked.CompareExchange(ref state.LastDownloadReportTicks, ticks, previous) != previous))
                    return;

                var elapsedTicks = ticks - state.DownloadStartTicks;
                // CN mac（2026-12-11）：瞬时窗口速度（最近两次上报间隔的字节速率），对齐上游 patch 下载；
                // 全程平均速度在长下载尾段会明显低于体感
                var speedTicks = Interlocked.Read(ref state.LastSpeedTicks);
                var speedBytes = Interlocked.Read(ref state.LastSpeedBytes);
                long speed;
                if (speedTicks == 0)
                {
                    speed = elapsedTicks <= 0 ?
                                0 :
                                Math.Max(0, Interlocked.Read(ref state.NetworkDownloaded)) * Stopwatch.Frequency / elapsedTicks;
                }
                else
                {
                    var windowTicks = ticks - speedTicks;
                    var windowBytes = Math.Max(0, Interlocked.Read(ref state.NetworkDownloaded) - speedBytes);
                    speed = windowTicks <= 0 ? 0 : windowBytes * Stopwatch.Frequency / windowTicks;
                }
                Interlocked.Exchange(ref state.LastSpeedTicks, ticks);
                Interlocked.Exchange(ref state.LastSpeedBytes, Interlocked.Read(ref state.NetworkDownloaded));

                progress?.Report
                (
                    new()
                    {
                        PhaseText      = $"正在下载更新包{packagePhaseSuffix}",
                        CurrentFile    = fileName,
                        Progress       = Math.Clamp(current, 0, totalDownload),
                        Total          = totalDownload,
                        Speed          = speed,
                        IsByteProgress = true
                    }
                );
            }
        }

        Log.Information
        (
            "[V3Patch] V3 更新安装流程完成, 原位安装 {InPlaceFiles} 个文件, 全量重建 {RebuildFiles} 个文件, 跳过字节 {SkippedBytes}, 写入字节 {WrittenBytes}, 累计预检 {PrecheckMs} ms, 累计合并 {MergeMs} ms",
            state.InPlaceFileCount,
            state.RebuildFileCount,
            state.TotalSkippedBytes,
            state.TotalWrittenBytes,
            ToMilliseconds(Interlocked.Read(ref state.PrecheckTicks)),
            ToMilliseconds(Interlocked.Read(ref state.MergeTicks))
        );
    }

    private static bool VCDIFFDigestMatches
    (
        VCDIFFApplyResult result,
        string            expectedMd5
    )
    {
        if (string.IsNullOrWhiteSpace(expectedMd5))
            return true;

        return result.Digest.Length >= 16 && string.Equals(Convert.ToHexString(result.Digest.AsSpan(0, 16)), expectedMd5, StringComparison.OrdinalIgnoreCase);
    }

    internal static string[] BuildPackageFilePaths
    (
        string                              packageDirectory,
        IReadOnlyList<GamePackageFileEntry> entries
    )
    {
        var paths     = new string[entries.Count];
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            var entry    = entries[entryIndex];
            var fileName = Path.GetFileName(entry.Path.Replace('\\', '/'));

            if (string.IsNullOrWhiteSpace(fileName))
                fileName = Path.GetFileName(entry.URL.Replace('\\', '/'));

            foreach (var invalidChar in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(invalidChar, '_');

            if (string.IsNullOrWhiteSpace(fileName))
                throw new InvalidDataException($"V3 更新包文件名无效: {entry.URL}");

            var uniqueName = fileName;

            if (!usedNames.Add(uniqueName))
            {
                uniqueName = $"{entryIndex:D4}_{fileName}";

                while (!usedNames.Add(uniqueName))
                    uniqueName = $"{entryIndex:D4}_{uniqueName}";
            }

            paths[entryIndex] = Path.Combine(packageDirectory, uniqueName);
        }

        return paths;
    }

    private static List<Uri> BuildDownloadUrls
    (
        string          relativeURL,
        params string[] baseURLs
    )
    {
        var urls           = new List<Uri>();
        var seen           = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // CN mac（2026-12-10）：Unix 路径（"/0.0.0.31-..."）在 mac 上会被 TryCreate 判成 file:// URI，
        // 导致 HttpClient NotSupportedException——只认 http/https 才算绝对 URL
        var hasAbsoluteURL = Uri.TryCreate(relativeURL, UriKind.Absolute, out var absoluteURL) &&
                             (absoluteURL.Scheme == Uri.UriSchemeHttp || absoluteURL.Scheme == Uri.UriSchemeHttps);

        foreach (var baseURL in baseURLs)
        {
            if (string.IsNullOrWhiteSpace(baseURL) && !hasAbsoluteURL)
                continue;

            var sourceURL = hasAbsoluteURL ?
                                absoluteURL! :
                                new Uri(new Uri(baseURL.TrimEnd('/') + "/"), relativeURL.TrimStart('/'));
            var signedURL = CDNLinkSigner.Sign(sourceURL);

            if (seen.Add(signedURL.AbsoluteUri))
                urls.Add(signedURL);
        }

        if (urls.Count == 0 && hasAbsoluteURL)
            urls.Add(CDNLinkSigner.Sign(absoluteURL!));

        return urls.Count > 0 ?
                   urls :
                   throw new InvalidDataException($"V3 下载地址无效: {relativeURL}");
    }

    private async Task<string> DownloadStringAsync
    (
        IReadOnlyList<Uri> sourceURLs,
        CancellationToken  cancellationToken
    )
    {
        Exception? lastException = null;

        foreach (var sourceURL in sourceURLs)
        {
            try
            {
                return await client.GetStringAsync(sourceURL, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when
                (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException or TaskCanceledException)
            {
                lastException = ex;
                Log.Warning(ex, "[V3Patch] 元数据下载失败, 尝试备用地址 {Url}", sourceURL.GetLeftPart(UriPartial.Path));
            }
        }

        throw new IOException("V3 元数据下载失败", lastException);
    }

    private async Task DownloadFileAsync
    (
        IReadOnlyList<Uri> sourceURLs,
        string             targetPath,
        string             expectedMd5,
        long               expectedSize,
        Action<long>       reportProgress,
        CancellationToken  cancellationToken
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? throw new InvalidOperationException());

        var        tempPath      = string.Concat(targetPath, TEMP_EXTENSION);
        Exception? lastException = null;

        foreach (var sourceURL in sourceURLs)
        {
            var complete       = false;
            var fileDownloaded = 0L;

            try
            {
                var downloadTicks = Stopwatch.GetTimestamp();
                Log.Information
                (
                    "[V3Patch] 开始下载更新包文件 {FileName}, 地址 {Url}, 目标 {TargetPath}, 期望 MD5 {Md5}",
                    Path.GetFileName(targetPath),
                    sourceURL.GetLeftPart(UriPartial.Path),
                    targetPath,
                    expectedMd5
                );

                using var response = await client.GetAsync(sourceURL, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value != expectedSize)
                    throw new InvalidDataException($"更新包大小不符: {Path.GetFileName(targetPath)}, 期望 {expectedSize}, 实际 {contentLength.Value}");

                var buffer = ArrayPool<byte>.Shared.Rent(FILE_STREAM_BUFFER_SIZE);

                try
                {
                    await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using var target = new FileStream
                    (
                        tempPath,
                        new FileStreamOptions
                        {
                            Mode              = FileMode.Create,
                            Access            = FileAccess.Write,
                            Share             = FileShare.None,
                            BufferSize        = FILE_STREAM_BUFFER_SIZE,
                            Options           = FileOptions.Asynchronous | FileOptions.SequentialScan,
                            PreallocationSize = expectedSize
                        }
                    );
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

                    while (true)
                    {
                        var read = await source.ReadAsync(buffer.AsMemory(0, FILE_STREAM_BUFFER_SIZE), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                            break;

                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        hash.AppendData(buffer.AsSpan(0, read));
                        fileDownloaded += read;
                        reportProgress(read);
                        // 限速贯通（P1-4）：增量包下载走全局令牌桶
                        await Patching.SdoFileDownload.SdoSignedDownloader.ThrottleAsync(read, cancellationToken).ConfigureAwait(false);
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);

                    if (fileDownloaded != expectedSize)
                        throw new InvalidDataException($"更新包大小不符: {Path.GetFileName(targetPath)}, 期望 {expectedSize}, 实际 {fileDownloaded}");

                    var actualMd5 = Convert.ToHexString(hash.GetHashAndReset());
                    if (!string.IsNullOrWhiteSpace(expectedMd5) && !string.Equals(actualMd5, expectedMd5, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"更新包校验失败: {Path.GetFileName(targetPath)}");
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                File.Move(tempPath, targetPath, true);
                Log.Information
                    ("[V3Patch] 更新包文件下载完成 {FileName}, 耗时 {ElapsedMs} ms", Path.GetFileName(targetPath), Stopwatch.GetElapsedTime(downloadTicks).TotalMilliseconds);
                complete = true;
                return;
            }
            catch (Exception ex) when
                (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
            {
                lastException = ex;
                if (fileDownloaded != 0)
                    reportProgress(-fileDownloaded);

                Log.Warning(ex, "[V3Patch] 更新包文件下载失败, 尝试备用地址 {Url}", sourceURL.GetLeftPart(UriPartial.Path));
            }
            finally
            {
                if (!complete)
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Warning(ex, "[V3Patch] 无法删除更新包临时文件 {Path}", tempPath);
                    }
                }
            }
        }

        throw new IOException($"更新包文件下载失败: {Path.GetFileName(targetPath)}", lastException);
    }

    private static async Task<bool> IsFileValidAsync
    (
        string            filePath,
        string            expectedMd5,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(expectedMd5))
            return true;

        await using var stream     = File.OpenRead(filePath);
        var             directHash = await MD5.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(directHash), expectedMd5, StringComparison.OrdinalIgnoreCase);
    }

    private static double ToMilliseconds
    (
        long stopwatchTicks
    ) =>
        (double)stopwatchTicks * 1000 / Stopwatch.Frequency;

    private sealed class InlineProgress<T>
    (
        Action<T> callback
    ) : IProgress<T>
    {
        public void Report
        (
            T value
        ) =>
            callback(value);
    }

    private sealed class PackageApplyState
    {
        public long Applied;
        public long Downloaded;
        public long DownloadStartTicks;
        public long FallbackDownloaded;
        public long FallbackSpeedBytes;
        public long FallbackSpeedTicks;
        public long FallbackTotal;
        public long LastApplyReportTicks;
        public long LastDownloadReportTicks;
        public long LastSpeedBytes;
        public long LastSpeedTicks;
        public long MergeTicks;
        public long NetworkDownloaded;
        public long PrecheckTicks;
        public long ReportIntervalTicks;
        public long TotalSkippedBytes;
        public long TotalWrittenBytes;
        public int  InPlaceFileCount;
        public int  RebuildFileCount;
        public int  ReusedPackageFileCount;

        // CN mac（2026-12-10）：大文件闸门原为 (1,1) 串行——43GB 回退下载被 6 个 10GB 级 dat0 排队拖慢。
        // 实测修复式 4 并发写外置盘 40MB/s 无压力，放开到 4。
        public SemaphoreSlim LargeFileGate { get; } = new(4, 4);

        public void BeginPackage
        (
            TimeSpan progressUpdateInterval
        )
        {
            Downloaded              = 0;
            NetworkDownloaded       = 0;
            FallbackDownloaded      = 0;
            FallbackSpeedBytes      = 0;
            FallbackSpeedTicks      = 0;
            FallbackTotal           = 0;
            LastDownloadReportTicks = 0;
            LastSpeedTicks          = 0;
            LastSpeedBytes          = 0;
            DownloadStartTicks      = Stopwatch.GetTimestamp();
            ReportIntervalTicks     = Stopwatch.Frequency * Math.Max(1, (int)progressUpdateInterval.TotalMilliseconds) / 1000;
            ReusedPackageFileCount  = 0;
            Applied                 = 0;
            LastApplyReportTicks    = 0;
        }
    }

    #region Constants

    private const int    FILE_STREAM_BUFFER_SIZE          = 131072;
    private const int    MAX_PACKAGE_DOWNLOAD_CONCURRENCY = 4;
    private const int    MAX_CONCURRENT_MERGES            = 4;
    private const long   SMALL_FILE_MD5_THRESHOLD         = 16L * 1024 * 1024;
    private const long   LARGE_FILE_THRESHOLD             = 64L * 1024 * 1024;
    // P1-5（复查修正）：最终 hop 产物做 MD5 校验的尺寸上限。代价：16MB~64MB 段的合并因
    // compute_md5 必走整文件重建（shim 原位与 MD5 互斥），额外一次临时文件写入
    private const long   MD5_COMPUTE_THRESHOLD            = 64L * 1024 * 1024;
    private const long   FREE_SPACE_RESERVE_BYTES         = 64L * 1024 * 1024;
    private const string TEMP_EXTENSION                   = ".tmp";
    private const string USER_AGENT                       = "FF14v3autopatch";

    #endregion

    /// <summary>
    /// 分段数值比较游戏版本号（如 2026.11.25.0000.0000，段数不齐按 0 补齐）。
    /// 复查第3轮 P1-6：字典序只在版本号零填充时等于数值序，将来出现不补零版本
    /// （2026.9.1.0000.0000）会把 9 判得比 11 大 → 错误跳过整包。
    /// 任一段解析失败返回 int.MinValue，调用方按「无法判定 → 不跳过」处理。
    /// </summary>
    private static int CompareGameVersion(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return int.MinValue;

        var pa = a.Split('.');
        var pb = b.Split('.');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            if (!int.TryParse(i < pa.Length ? pa[i] : "0", out var x)) return int.MinValue;
            if (!int.TryParse(i < pb.Length ? pb[i] : "0", out var y)) return int.MinValue;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    /// <summary>
    /// 读取本地 game/ffxivgame.ver（游戏版本口径，如 2026.11.25.0000.0000）。
    /// 读取失败返回 null——调用方按「无法判定」处理，续跑不跳过（复查 P0-1）。
    /// </summary>
    private static string? ReadLocalGameVersion(string gamePath)
    {
        try
        {
            var verFile = Path.Combine(gamePath, "game", "ffxivgame.ver");
            return File.Exists(verFile) ? File.ReadAllText(verFile).Trim() : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[V3Patch] 读取本地版本失败, 路径 {Path}", gamePath);
            return null;
        }
    }

    /// <summary>
    /// 重建（非原位）合并前的空间预检。复查 P1-3：挂载点查找统一走 UnixVolume
    /// （Path.GetPathRoot 在 macOS 只返回 "/"，外置盘会错查系统卷）。
    /// 口径（复查 P2-7）：逐文件的保守预检，只看本文件的最坏重建尺寸（<paramref name="expectedSize"/>），
    /// 不累计其他并发重建已写入的字节；极端多文件并发重建仍可能逼近写满。
    /// 预检是前置检查而非预留，不满足时提前给出明确报错即可，不做跨文件记账。
    /// </summary>
    private static void EnsureFreeSpaceForRebuild
    (
        string targetPath,
        long   expectedSize
    )
        => UnixVolume.EnsureFreeSpace(targetPath, expectedSize, FREE_SPACE_RESERVE_BYTES);
}
