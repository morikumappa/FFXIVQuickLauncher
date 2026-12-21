using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace XIVLauncher.Common.Util;

public class HttpClientDownloadWithProgress : IDisposable
{
    private readonly string downloadUrl;
    private readonly string destinationFilePath;

    private HttpClient httpClient;

    public delegate void ProgressChangedHandler(long? totalFileSize, long totalBytesDownloaded, double? progressPercentage);

    public event ProgressChangedHandler ProgressChanged;

    public HttpClientDownloadWithProgress(string downloadUrl, string destinationFilePath)
    {
        this.downloadUrl = downloadUrl;
        this.destinationFilePath = destinationFilePath;
    }

    public async Task Download(TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromDays(1);
        this.httpClient = new HttpClient { Timeout = timeout.Value };

        using var response = await this.httpClient.GetAsync(this.downloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await this.DownloadFileFromHttpResponseMessage(response).ConfigureAwait(false);
    }

    private async Task DownloadFileFromHttpResponseMessage(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();

        // 复查第4轮 L2：gzip 时 Content-Length 是压缩长度，而下方计数按解压后字节累加，
        // 拿它当分母会让百分比超 100——gzip 响应直接置 null（无分母，不报百分比）
        var totalBytes = response.Content.Headers.ContentEncoding.Contains("gzip")
            ? null
            : response.Content.Headers.ContentLength;

        using var contentStream = await this.GetDecompressedStream(response).ConfigureAwait(false);
        await this.ProcessContentStream(totalBytes, contentStream).ConfigureAwait(false);
    }

    /// <summary>
    /// CN：aonyx 的 CDN（OtterCloud）会把 gzip 变体缓存后吐给不带 Accept-Encoding 的客户端
    /// （x-cache 命中时，2026-12-11 实测 content-encoding: gzip + 1f8b body）——裸 HttpClient 不自动解压，
    /// 写下的文件不是合法 zip，ZipFile 报 "End of Central Directory record could not be found"。
    /// 声明 gzip 编码时解一层压缩，正常明文响应零影响。
    /// </summary>
    private async Task<Stream> GetDecompressedStream(HttpResponseMessage response)
    {
        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);

        if (response.Content.Headers.ContentEncoding.Contains("gzip"))
            return new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress);

        return stream;
    }

    private async Task ProcessContentStream(long? totalDownloadSize, Stream contentStream)
    {
        var totalBytesRead = 0L;
        var readCount = 0L;
        var buffer = new byte[8192];
        var isMoreToRead = true;

        using var fileStream = new FileStream(this.destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

        do
        {
            var bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);

            if (bytesRead == 0)
            {
                isMoreToRead = false;
                this.TriggerProgressChanged(totalDownloadSize, totalBytesRead);
                continue;
            }

            await fileStream.WriteAsync(buffer, 0, bytesRead).ConfigureAwait(false);

            totalBytesRead += bytesRead;
            readCount += 1;

            if (readCount % 100 == 0)
                this.TriggerProgressChanged(totalDownloadSize, totalBytesRead);
        } while (isMoreToRead);
    }

    private void TriggerProgressChanged(long? totalDownloadSize, long totalBytesRead)
    {
        if (this.ProgressChanged == null)
            return;

        double? progressPercentage = null;
        if (totalDownloadSize.HasValue && totalDownloadSize.Value > 0)
            progressPercentage = Math.Min(100, Math.Round((double)totalBytesRead / totalDownloadSize.Value * 100, 2));

        this.ProgressChanged(totalDownloadSize, totalBytesRead, progressPercentage);
    }

    public void Dispose()
    {
        this.httpClient?.Dispose();
    }
}