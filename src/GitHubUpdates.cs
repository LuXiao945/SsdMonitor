using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace SsdMonitor;

internal sealed record ReleaseAsset(string Name, long Size, string Sha256);

internal sealed record PublishedVersion(string Tag, Version Number, ReleaseAsset Asset = null)
{
    // 只允许打开固定仓库的正式版页面，不采用远端返回的任意 URL。
    public string Page => $"https://github.com/{GitHubUpdates.Repository}/releases/tag/{Uri.EscapeDataString(Tag)}";
    public string Display => GitHubUpdates.Format(Number);
    public string Download => $"https://github.com/{GitHubUpdates.Repository}/releases/download/{Uri.EscapeDataString(Tag)}/{Asset.Name}";
}

internal static class GitHubUpdates
{
    internal const string Repository = "LuXiao945/SsdMonitor";
    private const string Endpoint = $"https://api.github.com/repos/{Repository}/releases/latest";
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    internal static readonly Version Current = Normalize(typeof(GitHubUpdates).Assembly.GetName().Version);
    private static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    internal static string Format(Version v) => v.ToString(v.Revision > 0 ? 4 : 3);

    internal static Version Parse(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return null;
        string digits = tag[0] is 'v' or 'V' ? tag[1..] : tag;
        if (digits.Any(c => !char.IsAsciiDigit(c) && c != '.')) return null;
        return Version.TryParse(digits, out var v) ? Normalize(v) : null;
    }

    internal static bool ShouldNotify(PublishedVersion release, Version current, string ignored, bool manual) =>
        release != null && release.Number > Normalize(current) && (manual || release.Number != Parse(ignored));

    internal static async Task<PublishedVersion> LatestAsync(CancellationToken token, HttpClient client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd($"SsdMonitor/{Format(Current)}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? Client).SendAsync(request, token).ConfigureAwait(false);
        // 没有公开正式版时，GitHub 的 latest 接口会返回 404。
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("draft", out var draft) ||
            !root.TryGetProperty("prerelease", out var preview)) throw new JsonException();
        if (draft.ValueKind == JsonValueKind.True || preview.ValueKind == JsonValueKind.True) return null;
        if (draft.ValueKind != JsonValueKind.False || preview.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
            throw new JsonException();

        string name = tag.GetString();
        if (Parse(name) is not Version version)
            throw new FormatException("GitHub 正式版标签需要使用 v1.2.3 或 1.2.3 这样的版本号。");
        return new PublishedVersion(name, version, FindAsset(root, version));
    }

    private static ReleaseAsset FindAsset(JsonElement release, Version version)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        string name = $"SsdMonitor-{Format(version)}-win-x64.zip";
        foreach (var item in assets.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("name", out var file) || file.ValueKind != JsonValueKind.String || !file.ValueEquals(name) ||
                !item.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String || !state.ValueEquals("uploaded") ||
                !item.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out long bytes) ||
                bytes is <= 0 or > 128 * 1024 * 1024 ||
                !item.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String) continue;
            string hash = digest.GetString();
            if (hash.Length == 71 && hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) &&
                hash[7..].All(char.IsAsciiHexDigit))
                return new(name, bytes, hash[7..].ToUpperInvariant());
        }
        return null;
    }
}
