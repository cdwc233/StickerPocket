using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StickerPocket.Core;

public sealed class MemecubResult
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("title_zh")] public string? TitleZh { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("thumb_url")] public string? ThumbUrl { get; set; }
    [JsonPropertyName("page_url")] public string? PageUrl { get; set; }
    [JsonPropertyName("license")] public JsonElement License { get; set; }
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("format")] public string? Format { get; set; }
    [JsonIgnore] public bool IsGif => string.Equals(Kind, "gif", StringComparison.OrdinalIgnoreCase) || string.Equals(Format, "gif", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public Microsoft.UI.Xaml.Visibility GifVisibility => IsGif ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
}

public sealed class MemecubSearchResult
{
    [JsonRequired, JsonPropertyName("data")] public List<MemecubResult> Data { get; set; } = new();
    [JsonRequired, JsonPropertyName("total")] public int Total { get; set; }
}

/// <summary>账号接口里挑出来的几项：昵称、邮箱、套餐、剩余额度。</summary>
public sealed record MemecubAccountInfo(string Name, string Email, string Plan, int? Credits);

public sealed class MemecubService
{
    private const int MaxImageBytes = 60 * 1024 * 1024;
    private const int MaxSearchBytes = 4 * 1024 * 1024;
    private static readonly Uri BaseUri = new("https://memecub.com/");
    private static readonly HttpClient SharedClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("StickerPocket/1.0");
        return client;
    }
    private readonly HttpClient _http;

    public MemecubService(HttpClient? httpClient = null) => _http = httpClient ?? SharedClient;

    /// <summary>
    /// 登录后拿到的 API key（mb_ 开头）。为空时走匿名配额：每 IP 每天 20 次；
    /// 带上 key 则按账号计费，每月 1000 credits（1 次搜索消耗 1 点）。
    /// </summary>
    public string? ApiKey
    {
        get => _apiKey;
        set => _apiKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private string? _apiKey;

    /// <summary>最近一次调用拿到的剩余额度；未知时为 null。</summary>
    public int? RemainingQuota { get; private set; }

    /// <summary>退出登录：清掉 key 与缓存的额度，回到匿名配额。</summary>
    public void SignOut()
    {
        _apiKey = null;
        RemainingQuota = null;
    }

    /// <summary>
    /// 用当前 key 探一次账号接口，确认 key 有效并顺便取额度。
    /// 返回 true 有效 / false 明确无效（401、403）/ null 无法判断（断网等）。
    /// </summary>
    public async Task<bool?> ValidateKeyAsync(CancellationToken cancellationToken = default)
    {
        if (_apiKey == null) return false;

        try
        {
            using var request = CreateRequest(new Uri(BaseUri, "api/v1/account"));
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden)
            {
                return false;
            }

            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            RemainingQuota = FindQuota(document.RootElement) ?? RemainingQuota;
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>在账号响应里宽松找额度字段，字段名不确定，命中常见的几个即可。</summary>
    private static int? FindQuota(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;

        foreach (var property in element.EnumerateObject())
        {
            var name = property.Name.ToLowerInvariant();
            var matched = name is "credits" or "remaining" or "balance" or "quota"
                or "remaining_credits" or "credits_remaining" or "monthly_credits";
            if (!matched) continue;

            if (property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetInt32(out var number))
            {
                return number;
            }
        }

        // 再看一层嵌套，常见于 {"data": {...}} 或 {"usage": {...}}。
        foreach (var property in element.EnumerateObject())
        {
            var nested = FindQuota(property.Value);
            if (nested != null) return nested;
        }

        return null;
    }

    /// <summary>拉取账号详情，供「已登录」弹窗展示；失败返回 null。</summary>
    public async Task<MemecubAccountInfo?> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        if (_apiKey == null) return null;

        try
        {
            using var request = CreateRequest(new Uri(BaseUri, "api/v1/account"));
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            // 有的接口会把内容包一层 data。
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }

            if (root.ValueKind != JsonValueKind.Object) return null;

            var credits = FindQuota(root);
            RemainingQuota = credits ?? RemainingQuota;

            // 只取昵称、邮箱、套餐三项，账号接口里其余字段（消耗点数、限流、订阅）不展示。
            return new MemecubAccountInfo(
                ReadString(root, "name"),
                ReadString(root, "email"),
                ReadString(root, "plan"),
                credits);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string ReadString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? ""
            : "";
    }

    private void CaptureQuota(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("x-quota-remaining", out var values)) return;
        var raw = values.FirstOrDefault();
        if (int.TryParse(raw, out var remaining))
        {
            RemainingQuota = remaining;
        }
    }

    private HttpRequestMessage CreateRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (_apiKey != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        return request;
    }

    public async Task<MemecubSearchResult> SearchAsync(string query, int offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var uri = new Uri(BaseUri, $"api/v1/search?q={Uri.EscapeDataString(query)}&offset={offset}&limit=50");
        using var request = CreateRequest(uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        // 额度信息在响应头里，402/429 时同样会给，所以要在判定成功之前读。
        CaptureQuota(response);
        response.EnsureSuccessStatusCode();
        var bytes = await ReadBoundedAsync(response.Content, MaxSearchBytes, cancellationToken);
        try
        {
            var result = JsonSerializer.Deserialize<MemecubSearchResult>(bytes);
            if (result?.Data == null) throw new InvalidDataException("MemeCub 搜索响应缺少结果列表。");
            return result;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("MemeCub 搜索响应格式无效。", error);
        }
    }

    // Returns true when added, false when the image already exists in the library.
    // groupId 为空表示保存到「未分组」，非空则直接归入对应分组。
    public async Task<bool> SaveAsync(LibraryStore library, MemecubResult result, string? groupId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(result);
        var bytes = await DownloadAsync(result, cancellationToken);
        var info = ImageInspector.Inspect(bytes)!;
        var extension = ImageInspector.ExtensionForMime(info.Mime) ?? throw new InvalidDataException("不支持该图片格式。");
        var id = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var fileName = $"{id}.{extension}";
        var cacheDirectory = Path.Combine(Path.GetTempPath(), "StickerPocket", Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new LibraryStore(cacheDirectory);
            await cache.LoadAsync();
            var path = Path.Combine(cache.StickersDirectory, fileName);
            await File.WriteAllBytesAsync(path, bytes, cancellationToken);
            cache.Data.Items.Add(new LibraryItem
            {
                Id = id,
                File = fileName,
                Name = !string.IsNullOrWhiteSpace(result.TitleZh) ? result.TitleZh :
                    !string.IsNullOrWhiteSpace(result.Title) ? result.Title : "MemeCub",
                Mime = info.Mime,
                Width = info.Width,
                Height = info.Height,
                Bytes = bytes.Length,
                Source = "memecub",
                Origin = result.PageUrl ?? result.Url,
                AddedAt = DateTimeOffset.UtcNow,
                FilePath = path,
            });
            cancellationToken.ThrowIfCancellationRequested();
            return await library.AddFromCacheAsync(cache, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id }, groupId) > 0;
        }
        finally
        {
            try { if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<LibraryItem> DownloadForCopyAsync(MemecubResult result)
    {
        var bytes = await DownloadAsync(result, CancellationToken.None);
        var info = ImageInspector.Inspect(bytes)!;
        var extension = ImageInspector.ExtensionForMime(info.Mime) ?? throw new InvalidDataException("不支持该图片格式。");
        var directory = Path.Combine(Path.GetTempPath(), "StickerPocket", "clipboard");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}.{extension}");
        await File.WriteAllBytesAsync(path, bytes);
        return new LibraryItem { FilePath = path, Mime = info.Mime };
    }

    private async Task<byte[]> DownloadAsync(MemecubResult result, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(BaseUri, result.Url, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidDataException("MemeCub 原图地址无效。");
        using var request = CreateRequest(uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var bytes = await ReadBoundedAsync(response.Content, MaxImageBytes, cancellationToken);
        _ = ImageInspector.Inspect(bytes) ?? throw new InvalidDataException("原图不是受支持的有效图片，或尺寸超出限制。");
        return bytes;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException($"下载内容超过大小限制（{limit / 1024 / 1024} MB）。");
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException($"下载内容超过大小限制（{limit / 1024 / 1024} MB）。");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }
}
