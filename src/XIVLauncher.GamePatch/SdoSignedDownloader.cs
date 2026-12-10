// 该文件沿用 ottercorp 官方命名（Url/Id），关闭 CN 分析器的缩写风格检查
#pragma warning disable DR0009
using System;
using System.IO;
using System.Linq;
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
/// </summary>
public static class SdoSignedDownloader
{
    public const string CDN_KEY = "EKUWRI5KXXAIDlQ0mBNLa7XkjU1JNFuL";
    public const string V3_APP_ID = "100001900";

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
    /// 单文件签名下载：GET → 写 .tmp → MD5 校验 → 原子替换。校验失败删 tmp 抛异常（幂等可重跑）。
    /// </summary>
    public static async Task DownloadSignedFileAsync(
        System.Net.Http.HttpClient client, string url, string targetPath, string expectedMd5, long expectedSize,
        Action<long>? onBytesRead = null, CancellationToken cancellationToken = default)
    {
        var tmpPath = targetPath + ".tmp";
        try
        {
            using var resp = await client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using (var source = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var sink = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await sink.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                    onBytesRead?.Invoke(read);
                }
            }

            var actualSize = new FileInfo(tmpPath).Length;
            string actualMd5;
            await using (var fs = File.OpenRead(tmpPath))
                actualMd5 = Convert.ToHexString(MD5.HashData(fs)).Replace("-", "").ToLowerInvariant();

            if ((expectedSize > 0 && actualSize != expectedSize) ||
                (!string.IsNullOrEmpty(expectedMd5) && actualMd5 != expectedMd5.ToLowerInvariant()))
                throw new InvalidDataException($"签名下载校验失败: {targetPath} (size {actualSize}/{expectedSize}, md5 {actualMd5})");

            if (File.Exists(targetPath))
                File.Delete(targetPath);
            File.Move(tmpPath, targetPath);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* 清理失败忽略 */ }
            throw;
        }
    }
}
