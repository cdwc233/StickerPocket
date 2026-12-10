using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace StickerPocket.Core;

/// <summary>GitHub Releases 上最新的一个版本。</summary>
public sealed record ReleaseInfo(Version Version, string Tag, string PageUrl, string Notes);

/// <summary>
/// 检查更新：直接读公开仓库的 latest release。
/// 匿名调用不需要 token，限额是每 IP 每小时 60 次，正常点几下远远够用。
/// 仓库如果是私有的，这里会拿到 404，只能改成带 token 或自建版本清单。
/// </summary>
public static class UpdateService
{
    private const string Owner = "cdwc233";
    private const string Repo = "StickerPocket";

    public const string RepositoryUrl = $"https://github.com/{Owner}/{Repo}";

    private static readonly string ApiUrl = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    public static Version CurrentVersion =>
        typeof(UpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0);

    /// <summary>取最新正式版；仓库没有 release（或不可见）时返回 null。</summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(ApiUrl, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // draft / prerelease 不会出现在 latest 接口里，这里不用再判断。
        var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() ?? "" : "";
        var version = ParseVersion(tag);
        if (version == null)
        {
            return null;
        }

        var page = root.TryGetProperty("html_url", out var pageElement) ? pageElement.GetString() ?? "" : "";
        var notes = root.TryGetProperty("body", out var bodyElement) ? bodyElement.GetString() ?? "" : "";
        return new ReleaseInfo(version, tag, page.Length > 0 ? page : RepositoryUrl, notes);
    }

    private static Version? ParseVersion(string tag)
    {
        var trimmed = tag.Trim().TrimStart('v', 'V');
        return Version.TryParse(trimmed, out var version) ? version : null;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        // GitHub API 要求带 User-Agent，否则直接 403。
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"StickerPocket/{CurrentVersion.ToString(3)}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
