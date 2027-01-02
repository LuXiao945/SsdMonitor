using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace SsdMonitor;

internal static class UpdateDownload
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(45) };

    // 只从固定仓库下载。GitHub 会把请求重定向到有时效的发行附件地址。
    internal static async Task<HttpResponseMessage> OpenAsync(HttpClient client, Uri url, CancellationToken token)
    {
        for (int i = 0; i < 5; i++)
        {
            if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.IdnHost is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("发行包下载地址不受信任。");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"SsdMonitor/{GitHubUpdates.Format(GitHubUpdates.Current)}");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    || response.Headers.Location is not Uri location)
                    throw new HttpRequestException("下载失败。", null, response.StatusCode);
                url = new Uri(url, location);
            }
        }
        throw new HttpRequestException("下载地址重定向次数过多。");
    }

    internal static async Task<string> FetchAsync(PublishedVersion release, string directory,
        IProgress<int> progress, CancellationToken token, HttpClient client = null)
    {
        var asset = release.Asset ?? throw new InvalidDataException("未找到可验证的 Windows x64 发行包。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        using var response = await OpenAsync(client ?? Client, new Uri(release.Download), ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != asset.Size)
            throw new InvalidDataException("发行包大小与 GitHub 记录不一致。");
        using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var zip = new FileStream(Path.Combine(directory, "download.zip"), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var buffer = new byte[81920];
        int last = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (zip.Length + read > asset.Size) throw new InvalidDataException("发行包超出预期大小。");
            await zip.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            int percent = (int)(zip.Position * 100 / asset.Size);
            if (percent != last) progress?.Report(last = percent);
        }
        if (zip.Length != asset.Size) throw new InvalidDataException("发行包下载不完整。");
        zip.Position = 0;
        string digest = Convert.ToHexString(await SHA256.HashDataAsync(zip, ct).ConfigureAwait(false));
        if (digest != asset.Sha256) throw new InvalidDataException("发行包 SHA-256 校验失败。");
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        var matches = archive.Entries.Where(e =>
            string.Equals(e.FullName, UpdateInstall.Exe, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || matches[0].Length is <= 0 or > 256 * 1024 * 1024)
            throw new InvalidDataException("发行包中没有唯一有效的 SsdMonitor.exe。");

        // 从不按 ZIP 中的路径解压，配置、数据、驱动及其他附件都不会被写到程序目录。
        string path = Path.Combine(directory, UpdateInstall.Payload);
        using (var entry = matches[0].Open())
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            while ((read = await entry.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > matches[0].Length) throw new InvalidDataException("程序文件大小异常。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            if (output.Length != matches[0].Length) throw new InvalidDataException("程序文件不完整。");
            output.Flush(true);
        }
        var metadata = FileVersionInfo.GetVersionInfo(path);
        if (metadata.ProductName != "SsdMonitor" || metadata.OriginalFilename != "SsdMonitor.dll" ||
            GitHubUpdates.Parse(metadata.FileVersion) != release.Number)
            throw new InvalidDataException("程序名称或版本与发行信息不符。");
        ct.ThrowIfCancellationRequested();
        return UpdateInstall.Hash(path);
    }
}
