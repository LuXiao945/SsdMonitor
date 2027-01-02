using System.Net;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SsdMonitor;

internal static class UpdateChecks
{
    private sealed class Stub(HttpStatusCode code, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            if (message.RequestUri.AbsoluteUri == GitHubUpdates.LatestPage)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            Check(message.Method == HttpMethod.Get &&
                message.RequestUri.AbsoluteUri == "https://api.github.com/repos/LuXiao945/SsdMonitor/releases/latest" &&
                message.Headers.UserAgent.Count > 0 && message.Headers.Authorization == null && message.Content == null,
                "GitHub 检查请求不符合预期");
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(json) });
        }
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static PublishedVersion Read(string json, HttpStatusCode code = HttpStatusCode.OK)
    {
        using var client = new HttpClient(new Stub(code, json));
        return GitHubUpdates.LatestAsync(CancellationToken.None, client).GetAwaiter().GetResult();
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"未捕获预期的 {typeof(T).Name}");
    }

    internal static void Run()
    {
        CheckReleaseFallback();
        CheckInvalidPackages();
        var current = new Version(1, 9, 9);
        var newer = Read("""{"tag_name":"v1.10.0","draft":false,"prerelease":false,"html_url":"https://example.org/"}""");
        Check(newer.Page == "https://github.com/LuXiao945/SsdMonitor/releases/tag/v1.10.0", "发布页地址错误");
        Check(GitHubUpdates.ShouldNotify(newer, current, "", false), "跨两位版本号比较失败");
        Check(!GitHubUpdates.ShouldNotify(newer, new Version(1, 10, 0), "", true) &&
              !GitHubUpdates.ShouldNotify(newer, new Version(2, 0), "", true), "同版或旧版出现更新提示");
        var settings = JsonSerializer.Deserialize<AppSettings>("{}");
        Check(settings.AutoCheckUpdates, "旧配置应默认自动检查");
        settings.IgnoredUpdateVersion = newer.Display;
        settings.AutoCheckUpdates = false;
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings));
        Check(!restored.AutoCheckUpdates && !GitHubUpdates.ShouldNotify(newer, current, restored.IgnoredUpdateVersion, false),
            "重新加载设置后仍提示被忽略的版本");
        Check(GitHubUpdates.ShouldNotify(newer, current, restored.IgnoredUpdateVersion, true), "手动检查未显示已忽略版本");
        var next = Read("""{"tag_name":"1.10.1","draft":false,"prerelease":false}""");
        Check(GitHubUpdates.ShouldNotify(next, current, restored.IgnoredUpdateVersion, false), "忽略单个版本阻止了下一版提醒");
        Check(GitHubUpdates.Parse("v1.10") == GitHubUpdates.Parse("1.10.0.0") &&
            GitHubUpdates.Parse("V1.10.0.1") > newer.Number && GitHubUpdates.Parse("v1.2.3/other") == null,
            "版本号规范化错误");
        Check(Read("", HttpStatusCode.NotFound) == null &&
              Read("""{"tag_name":"v9.0.0","draft":true,"prerelease":false}""") == null &&
              Read("""{"tag_name":"v9.0.0","draft":false,"prerelease":true}""") == null,
              "空仓库、草稿或预发布版误报更新");
        Expect<FormatException>(() => Read("""{"tag_name":"v2.0.0-rc1","draft":false,"prerelease":false}"""));
        Expect<JsonException>(() => Read("not-json"));
        Expect<HttpRequestException>(() => Read("", HttpStatusCode.Forbidden));
        Expect<HttpRequestException>(() => Read("", HttpStatusCode.Redirect));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var client = new HttpClient(new Stub(HttpStatusCode.OK, ""));
        Expect<OperationCanceledException>(() => GitHubUpdates.LatestAsync(cancelled.Token, client).GetAwaiter().GetResult());
        Console.WriteLine("GitHub 版本比较、配置恢复、单版忽略、手动检查、后续提醒、异常响应和取消均通过。");
    }

    private sealed class ReleaseStub(string redirect, string manifest, HttpStatusCode apiStatus, string api) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(request.Headers.Authorization == null && request.Headers.UserAgent.Count > 0 &&
                request.Method == HttpMethod.Get && request.Content == null, "检查请求包含多余数据");
            Calls++;
            var response = request.RequestUri.AbsoluteUri switch
            {
                GitHubUpdates.LatestPage => new HttpResponseMessage(HttpStatusCode.Found)
                    { Headers = { Location = new Uri(redirect, UriKind.RelativeOrAbsolute) } },
                "https://github.com/LuXiao945/SsdMonitor/releases/download/v1.9.0/update.json" =>
                    manifest == null ? new HttpResponseMessage(HttpStatusCode.NotFound) :
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) },
                "https://api.github.com/repos/LuXiao945/SsdMonitor/releases/latest" =>
                    new HttpResponseMessage(apiStatus) { Content = new StringContent(api) },
                _ => throw new InvalidOperationException("请求了意外地址 " + request.RequestUri)
            };
            return Task.FromResult(response);
        }
    }

    private static void CheckReleaseFallback()
    {
        const string tag = "/LuXiao945/SsdMonitor/releases/tag/v1.9.0";
        string hash = new('B', 64);
        string json = JsonSerializer.Serialize(new
        {
            tag_name = "v1.9.0", draft = false, prerelease = false,
            assets = new[] { new { name = "SsdMonitor-1.9.0-win-x64.zip", size = 1234, state = "uploaded", digest = "sha256:" + hash } }
        });
        PublishedVersion Probe(string location, string manifest, int calls, HttpStatusCode status = HttpStatusCode.Forbidden,
            string api = "", Version installed = null)
        {
            var handler = new ReleaseStub(location, manifest, status, api);
            using var client = new HttpClient(handler);
            var release = GitHubUpdates.LatestAsync(CancellationToken.None, client, installed ?? new Version(1, 0, 0))
                .GetAwaiter().GetResult();
            Check(handler.Calls == calls, "检查更新请求数异常");
            return release;
        }
        Check(Probe("https://github.com" + tag, json, 2)?.Asset == new ReleaseAsset("SsdMonitor-1.9.0-win-x64.zip", 1234, hash),
            "未通过正式版入口和校验文件识别发行包");
        Check(Probe(tag, null, 1, installed: new Version(1, 9, 0, 0))?.Tag == "v1.9.0", "同版多余请求");
        foreach (var invalid in new[] { null, "bad json", "[]", json.Replace(hash, "bad"),
            json.Replace("1.9.0", "1.8.0"), new string('a', 17000) })
            Check(Probe(tag, invalid, 3) is { Tag: "v1.9.0", Asset: null }, "限流时错误提供一键更新或丢失正式版");
        Check(Probe(tag, null, 3, HttpStatusCode.TooManyRequests) is { Tag: "v1.9.0", Asset: null }, "429 未降级");
        Check(Probe(tag, null, 3, HttpStatusCode.OK, json)?.Asset?.Sha256 == hash, "缺少校验文件时未使用官方 API");
        Check(Probe(tag, null, 3, HttpStatusCode.OK, json.Replace("1.9.0", "1.8.0")) is { Tag: "v1.9.0", Asset: null },
            "混用了不同发行版的校验信息");
        foreach (string location in new[] { "https://example.org" + tag, "http://github.com" + tag, tag + "/other", tag + "?x=1" })
            Check(Probe(location, null, 2, HttpStatusCode.NotFound) == null, "错误接受外部或无效版本地址");
        Console.WriteLine("正式版跳转、同版单请求、403/429 限流、校验文件和手动下载回退通过。");
    }

    private sealed class PackageStub(byte[] bytes, string redirect = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri.Host == "github.com", "访问了未授权的下载地址");
            if (redirect == null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            var result = new HttpResponseMessage(HttpStatusCode.Redirect);
            result.Headers.Location = new Uri(redirect);
            return Task.FromResult(result);
        }
    }

    private static void CheckInvalidPackages()
    {
        string id = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(AppContext.BaseDirectory, ".SsdMonitor-update-" + id);
        Directory.CreateDirectory(stage);
        try
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            {
                zip.CreateEntry("config.json");
                zip.CreateEntry("nested/SsdMonitor.exe");
                zip.CreateEntry("../unsafe.txt");
            }
            byte[] bytes = buffer.ToArray();
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            var release = Read(JsonSerializer.Serialize(new
            {
                tag_name = "v1.9.0", draft = false, prerelease = false,
                assets = new[] { new { name = "SsdMonitor-1.9.0-win-x64.zip", size = bytes.Length, digest = "sha256:" + hash, state = "uploaded" } }
            }));
            Check(release.Asset?.Sha256 == hash &&
                release.Download == "https://github.com/LuXiao945/SsdMonitor/releases/download/v1.9.0/SsdMonitor-1.9.0-win-x64.zip",
                "发行包选择错误");
            using var client = new HttpClient(new PackageStub(bytes));
            using var unsafeRedirect = new HttpClient(new PackageStub(bytes, "https://example.org/file.zip"));
            void Fetch(PublishedVersion version, HttpClient http) =>
                UpdateDownload.FetchAsync(version, stage, null, CancellationToken.None, http).GetAwaiter().GetResult();
            Expect<InvalidDataException>(() => Fetch(release, unsafeRedirect));
            Expect<InvalidDataException>(() => Fetch(release with { Asset = release.Asset with { Sha256 = new string('0', 64) } }, client));
            Expect<InvalidDataException>(() => Fetch(release with { Asset = release.Asset with { Size = 1 } }, client));
            Expect<InvalidDataException>(() => Fetch(release, client));
            Check(!Directory.EnumerateFileSystemEntries(stage).Any(), "无效压缩包写出了文件");
            Console.WriteLine("发行包选择、非法跳转、大小不符、摘要不符及缺失根目录 EXE 的拒绝测试通过。");
        }
        finally { UpdateInstall.Cleanup(id); }
    }

    internal static async Task TestDownload()
    {
        var release = await GitHubUpdates.LatestAsync(CancellationToken.None, installed: new Version(0, 0));
        Check(release?.Asset != null, "无可校验的正式版附件");
        string id = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(AppContext.BaseDirectory, ".SsdMonitor-update-" + id);
        Directory.CreateDirectory(stage);
        try
        {
            string hash = await UpdateDownload.FetchAsync(release, stage, null, CancellationToken.None);
            Check(Directory.GetFiles(stage).Length == 1 && File.Exists(Path.Combine(stage, UpdateInstall.Payload)),
                "解压了程序以外的文件");
            Console.WriteLine($"{release.Tag} 发行包大小、摘要与 EXE 版本验证通过。EXE SHA-256 {hash}");
        }
        finally { UpdateInstall.Cleanup(id); }
    }
}
