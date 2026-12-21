// 该文件沿用 ottercorp 官方命名（Url/Id），关闭 CN 分析器的缩写风格检查
#pragma warning disable DR0009
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XIVLauncher.GamePatch.Patching.SdoFileDownload;

/// <summary>
/// CN：V3 内容寻址签名下载的唯一实现（2026-12-11 去重：原先分散在
/// GameFileDownloader/CDNLinkSigner（GamePatch）与 NativeAOT SdoV3Services 三处）。
/// 机制逆向自 XIVLauncher 6.8.1-4 日志并实测：
///   fileKey = MD5(UTF-16LE("{appId}_{dataVersion}_{game\win\path 无前导}")).ToUpper()
///   URL     = {host}/{签名md5}/{tsHex}{完整uriPath}，uriPath = BaseUrl 路径段 + 清单路径目录 + fileKey
///             （fileKey 替换文件名），签名 = MD5(UTF8(CDN_KEY + 完整uriPath + tsHex))
/// 2026-12-12 全速下载：大文件（>256MB）按 Range 分段并行（CDN 实测支持 206 且并发线性扩展），
/// 全局连接数由 ConnLimiter 封顶（默认 16），文件级并发再高也不会打爆 CDN。
/// </summary>
public static class SdoSignedDownloader
{
    public const string CDN_KEY = "EKUWRI5KXXAIDlQ0mBNLa7XkjU1JNFuL";
    public const string V3_APP_ID = "100001900";

    /// <summary>全局并发连接上限（文件级并发 × 文件内分段 的总闸）。与官方 XIVLauncher-CN 对齐：
    /// GameFileDownloader 默认 8 文件并行、HttpClientWithProgress 全局 8 槽，均不超过 8 连接</summary>
    private static readonly SemaphoreSlim ConnLimiter = new(8, 8);
    /// <summary>超过该大小的文件按 Range 分段并行下载</summary>
    private const long SegmentThreshold = 256L << 20;
    /// <summary>单文件最大分段数</summary>
    private const int MaxSegmentsPerFile = 8;

    // ---------- 全局限速（Swift 设置页「限制下载速度」经 tryGameSetDownloadSpeedLimit 注入） ----------

    /// <summary>全局下载限速，byte/s；0 = 不限。所有连接（分段+文件级）共享同一个计数器</summary>
    public static long SpeedLimitBytesPerSecond;

    private static readonly Stopwatch ThrottleWatch = Stopwatch.StartNew();
    private static long ThrottleBytes;

    /// <summary>
    /// 设置限速（MB/s，0=不限）。值未变时不重置基线（复查第4轮 #3）：Swift 修复/更新
    /// 轮询每 250ms 同步一次设置，无条件重置会把令牌桶清零，字节被周期性「豁免」，
    /// 多连接并发时限速被放大失真。真正变更时仍重置——ThrottleBytes 是全程累计的，
    /// 若带着几十 GB 的历史累计切到新速率，expected = 累计/新速率 会算出天文等待
    /// </summary>
    public static void SetSpeedLimit(double mbPerSec)
    {
        var newLimit = mbPerSec > 0 ? (long)Math.Round(mbPerSec * 1_000_000) : 0;
        if (Volatile.Read(ref SpeedLimitBytesPerSecond) == newLimit)
            return;
        Volatile.Write(ref SpeedLimitBytesPerSecond, newLimit);
        Interlocked.Exchange(ref ThrottleBytes, 0);
        ThrottleWatch.Restart();
    }

    /// <summary>全局令牌桶：按累计字节对齐到限速应耗时间，超速则统一等待（对全部连接公平）。
    /// public：增量包下载 / 兜底全量下载的读循环也走它（P1-4 限速贯通）</summary>
    public static async Task ThrottleAsync(int bytes, CancellationToken ct)
    {
        if (Volatile.Read(ref SpeedLimitBytesPerSecond) <= 0) return;
        var total = Interlocked.Add(ref ThrottleBytes, bytes);
        var expected = TimeSpan.FromSeconds((double)total / Volatile.Read(ref SpeedLimitBytesPerSecond));
        var behind = expected - ThrottleWatch.Elapsed;
        if (behind > TimeSpan.Zero)
            await Task.Delay(behind, ct).ConfigureAwait(false);
    }

    /// <summary>V3 内容寻址对象 key（UTF-16LE MD5，Windows 反斜杠路径、无前导）</summary>
    public static string GetFileKey(string appId, string dataVersion, string windowsPath)
    {
        var input = Encoding.Unicode.GetBytes($"{appId}_{dataVersion}_{windowsPath}");
        return Convert.ToHexString(MD5.HashData(input));
    }

    /// <summary>CDN 防盗链签名：{host}/{md5utf8(key+uriPath+tsHex)}/{tsHex}{uriPath}</summary>
    public static string SignUrl(string rawUrl, string cdnKey = CDN_KEY)
    {
        var uri     = new Uri(rawUrl);
        var uriPath = uri.AbsolutePath;
        var tsHex   = DateTimeOffset.Now.ToUnixTimeSeconds().ToString("x");
        var hash    = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(cdnKey + uriPath + tsHex))).ToLowerInvariant();
        return $"{uri.Scheme}://{uri.Host}/{hash}/{tsHex}{uriPath}";
    }

    /// <summary>构造完整签名下载 URL：BaseUrl（清单头行）+ dataVersion + 清单 Windows 路径</summary>
    public static string GetDownloadUrl(string baseUrl, string dataVersion, string windowsPath, string appId = V3_APP_ID, string cdnKey = CDN_KEY)
    {
        var fileKey = GetFileKey(appId, dataVersion, windowsPath);
        var baseUri = new Uri(baseUrl);
        var segments = windowsPath.Replace('\\', '/').TrimStart('/').Split('/');
        var dirPath   = string.Join('/', segments.Take(segments.Length - 1));   // fileKey 替换文件名
        var uriPath   = baseUri.AbsolutePath.TrimEnd('/') + $"/{dirPath}/{fileKey}";
        var tsHex     = DateTimeOffset.Now.ToUnixTimeSeconds().ToString("x");
        var hash      = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(cdnKey + uriPath + tsHex))).ToLowerInvariant();
        return $"{baseUri.Scheme}://{baseUri.Host}/{hash}/{tsHex}{uriPath}";
    }

    /// <summary>
    /// 单文件签名下载：GET（大文件自动 Range 分段并行）→ 写 .tmp → MD5 校验 → 原子替换。
    /// 校验失败删 tmp 抛异常（幂等可重跑）；CDN 不支持 Range 时自动回退单流。
    /// </summary>
    public static async Task DownloadSignedFileAsync(
        HttpClient client, string url, string targetPath, string expectedMd5, long expectedSize,
        Action<long>? onBytesRead = null, CancellationToken cancellationToken = default)
    {
        var tmpPath = targetPath + ".tmp";
        try
        {
            var segmentCount = expectedSize > SegmentThreshold
                ? (int)Math.Min(MaxSegmentsPerFile, (expectedSize + SegmentThreshold - 1) / SegmentThreshold)
                : 1;
            if (segmentCount > 1)
            {
                try
                {
                    await DownloadSegmentedAsync(client, url, tmpPath, expectedSize, segmentCount, onBytesRead, cancellationToken).ConfigureAwait(false);
                }
                catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
                {
                    // CDN 对分段请求返回 200（不支持 Range）→ 清掉分段产物回退单流
                    await DownloadSingleStreamAsync(client, url, tmpPath, onBytesRead, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await DownloadSingleStreamAsync(client, url, tmpPath, onBytesRead, cancellationToken).ConfigureAwait(false);
            }

            var actualSize = new FileInfo(tmpPath).Length;
            string actualMd5;
            await using (var fs = File.OpenRead(tmpPath))
                actualMd5 = Convert.ToHexString(MD5.HashData(fs)).Replace("-", "").ToLowerInvariant();

            if ((expectedSize > 0 && actualSize != expectedSize) ||
                (!string.IsNullOrEmpty(expectedMd5) && actualMd5 != expectedMd5.ToLowerInvariant()))
                throw new InvalidDataException($"签名下载校验失败: {targetPath} (size {actualSize}/{expectedSize}, md5 {actualMd5})");

            // 复查第4轮 L1：tmp 与目标同目录同卷，File.Move(overwrite) 走 rename(2) 原子替换；
            // 原先先 Delete 再 Move 会留下「目标文件不存在」的空窗，进程被杀时目标丢失
            //（修复通道幂等可重下，但启动判定会误判为缺文件）
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* 清理失败忽略 */ }
            throw;
        }
    }

    /// <summary>单流下载（原实现 + 连接闸门）</summary>
    private static async Task DownloadSingleStreamAsync(
        HttpClient client, string url, string tmpPath, Action<long>? onBytesRead, CancellationToken ct)
    {
        await ConnLimiter.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using (var source = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var sink = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await sink.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                    onBytesRead?.Invoke(read);
                    await ThrottleAsync(read, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ConnLimiter.Release();
        }
    }

    /// <summary>
    /// Range 分段并行：预分配 .tmp → 各段独立连接写不同偏移（FileShare.Write + Seek，区间不相交）。
    /// 任一段失败/取消即中断其余段（链接 CTS）；CDN 忽略 Range 返回 200 时抛 NotSupportedException 由上层回退。
    /// </summary>
    private static async Task DownloadSegmentedAsync(
        HttpClient client, string url, string tmpPath, long size, int segmentCount,
        Action<long>? onBytesRead, CancellationToken ct)
    {
        await using (var pre = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            pre.SetLength(size);

        var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var chunk  = (size + segmentCount - 1) / segmentCount;
        var tasks  = Enumerable.Range(0, segmentCount).Select(i => Task.Run(async () =>
        {
            var start = (long)i * chunk;
            if (start >= size) return;
            var end = Math.Min(start + chunk, size) - 1;

            await ConnLimiter.WaitAsync(segCts.Token).ConfigureAwait(false);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(start, end);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, segCts.Token).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.OK)
                    throw new NotSupportedException("CDN 不支持 Range（返回 200）");
                resp.EnsureSuccessStatusCode();

                await using (var source = await resp.Content.ReadAsStreamAsync(segCts.Token).ConfigureAwait(false))
                await using (var sink = new FileStream(tmpPath, FileMode.Open, FileAccess.Write, FileShare.Write))
                {
                    sink.Seek(start, SeekOrigin.Begin);
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = await source.ReadAsync(buffer, segCts.Token).ConfigureAwait(false)) > 0)
                    {
                        await sink.WriteAsync(buffer, 0, read, segCts.Token).ConfigureAwait(false);
                        onBytesRead?.Invoke(read);
                        await ThrottleAsync(read, segCts.Token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                ConnLimiter.Release();
            }
        }, segCts.Token)).ToArray();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            segCts.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { /* 汇集中断异常用 */ }
            throw;
        }
    }
}
