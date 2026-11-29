using System.Net.Http;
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

    public async Task<MemecubSearchResult> SearchAsync(string query, int offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var uri = new Uri(BaseUri, $"api/v1/search?q={Uri.EscapeDataString(query)}&offset={offset}&limit=50");
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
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
    public async Task<bool> SaveAsync(LibraryStore library, MemecubResult result, CancellationToken cancellationToken = default)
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
            return await library.AddFromCacheAsync(cache, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id }) > 0;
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
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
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
