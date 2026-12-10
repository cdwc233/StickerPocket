using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace StickerPocket.Core;

/// <summary>抖音收藏表情清单条目（来自页面同源接口）。</summary>
public sealed record DouyinEmojiItem(string Id, string Url, bool Animated);

/// <summary>一张待转换的表情：源文件位于工作目录 in/ 下，输出写入 out/。</summary>
public sealed record DouyinConvertJob(int Index, string SourceFile, string OutputStem);

/// <summary>
/// 页面侧转码桥。实现方通常持有 WebView2，负责把本地文件映射给页面并把结果写回。
/// </summary>
public interface IDouyinTranscoder
{
    Task PrepareAsync(string workingDirectory);

    Task<IReadOnlyDictionary<int, string>> ConvertAsync(
        IReadOnlyList<DouyinConvertJob> jobs,
        IProgress<(int Done, int Failed, int Total)>? progress,
        CancellationToken cancellationToken);
}

public sealed record DouyinImportResult(
    int Favorites,
    int Animated,
    int Added,
    int Duplicates,
    int Skipped,
    List<string> Warnings,
    long DurationMs);

/// <summary>
/// 抖音收藏表情导入：下载 CDN 原图 → 可选转 GIF/PNG → 写入候选缓存。
/// </summary>
public sealed class DouyinEmojiService
{
    private const long MaxFileBytes = 30L * 1024 * 1024;
    // 抖音图片 CDN 对并发比较宽容，6 路能明显快过 4 路，再高收益就变小了。
    private const int DownloadConcurrency = 6;

    private static readonly HttpClient Http = CreateClient();

    private sealed record Downloaded(int Index, DouyinEmojiItem Item, string SourceFile, string Mime, int Width, int Height);

    public async Task<DouyinImportResult> ImportAsync(
        LibraryStore cache,
        IReadOnlyList<DouyinEmojiItem> items,
        string format,
        string workingDirectory,
        IDouyinTranscoder? transcoder,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var reporter = progress ?? new Progress<SyncProgress>();
        var startedAt = Stopwatch.StartNew();
        var warnings = new List<string>();
        var skipped = 0;

        var inputDirectory = Path.Combine(workingDirectory, "in");
        var outputDirectory = Path.Combine(workingDirectory, "out");
        Directory.CreateDirectory(inputDirectory);
        Directory.CreateDirectory(outputDirectory);

        // 1. 并发下载原图
        var slots = new Downloaded?[items.Count];
        reporter.Report(new SyncProgress("douyin-download", $"正在下载表情… 0/{items.Count}", 0, items.Count));

        for (var start = 0; start < items.Count; start += DownloadConcurrency)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(DownloadConcurrency, items.Count - start);
            var batch = new Task<Downloaded?>[count];
            for (var offset = 0; offset < count; offset++)
            {
                batch[offset] = DownloadOneAsync(items[start + offset], start + offset, inputDirectory, cancellationToken);
            }

            var results = await Task.WhenAll(batch);
            for (var offset = 0; offset < results.Length; offset++)
            {
                slots[start + offset] = results[offset];
            }

            reporter.Report(new SyncProgress(
                "douyin-download",
                $"正在下载表情… {start + count}/{items.Count}",
                start + count,
                items.Count));
        }

        var downloaded = slots.Where(slot => slot != null).Select(slot => slot!).ToList();
        skipped += items.Count - downloaded.Count;
        if (skipped > 0) warnings.Add($"{skipped} 张原图下载失败或格式不受支持");

        if (downloaded.Count == 0)
        {
            throw new InvalidOperationException(
                "没有成功下载任何表情。请确认网络可访问抖音图片服务，或稍后重试。");
        }

        // 2. 转码（原图模式直接跳过）
        IReadOnlyDictionary<int, string> outputs;
        if (format == "gif" && transcoder != null)
        {
            var jobs = downloaded
                .Select(item => new DouyinConvertJob(item.Index, item.SourceFile, $"{item.Index:D4}"))
                .ToList();
            await transcoder.PrepareAsync(workingDirectory);

            var convertProgress = new Progress<(int Done, int Failed, int Total)>(value =>
                reporter.Report(new SyncProgress(
                    "douyin-convert",
                    $"正在转换格式… {value.Done + value.Failed}/{value.Total}",
                    value.Done + value.Failed,
                    value.Total,
                    value.Done,
                    value.Failed,
                    0)));

            outputs = await transcoder.ConvertAsync(jobs, convertProgress, cancellationToken);

            var failedConvert = downloaded.Count - outputs.Count;
            if (failedConvert > 0)
            {
                warnings.Add($"{failedConvert} 张未能转换，已保留原图");
            }
        }
        else
        {
            outputs = downloaded.ToDictionary(item => item.Index, item => item.SourceFile);
        }

        // 3. 写入候选缓存
        var known = new HashSet<string>(cache.Data.Items.Select(item => item.Id), StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var duplicates = 0;
        var processed = 0;

        foreach (var item in downloaded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;

            var relative = outputs.TryGetValue(item.Index, out var produced) ? produced : item.SourceFile;
            var path = ResolveOutputFile(outputDirectory, inputDirectory, relative);
            if (path == null)
            {
                skipped++;
                reporter.Report(new SyncProgress("douyin-save", $"正在写入表情库… {processed}/{downloaded.Count}", processed, downloaded.Count, added, duplicates, skipped));
                continue;
            }

            try
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                var info = ImageInspector.Inspect(bytes) ?? new ImageInfo(ImageInspector.SniffMime(bytes) ?? item.Mime, item.Width, item.Height);
                var id = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

                if (!known.Add(id))
                {
                    duplicates++;
                }
                else
                {
                    var extension = ImageInspector.ExtensionForMime(info.Mime) ?? "bin";
                    var fileName = $"{id}.{extension}";
                    var target = Path.Combine(cache.StickersDirectory, fileName);
                    await File.WriteAllBytesAsync(target, bytes, cancellationToken);

                    cache.Data.Items.Add(new LibraryItem
                    {
                        Id = id,
                        File = fileName,
                        Name = "抖音收藏",
                        Mime = info.Mime,
                        Width = info.Width,
                        Height = info.Height,
                        Bytes = bytes.Length,
                        Source = "douyin",
                        PackId = null,
                        Starred = false,
                        AddedAt = DateTimeOffset.UtcNow,
                        Origin = item.Item.Id,
                        FilePath = target,
                    });
                    added++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                skipped++;
                warnings.Add($"保存表情失败：{error.Message}");
            }

            if (processed % 10 == 0 || processed == downloaded.Count)
            {
                reporter.Report(new SyncProgress(
                    "douyin-save",
                    $"正在写入表情库… {processed}/{downloaded.Count}",
                    processed,
                    downloaded.Count,
                    added,
                    duplicates,
                    skipped));
            }
        }

        cache.Data.Items.Sort((left, right) => right.AddedAt.CompareTo(left.AddedAt));
        await cache.SaveAsync();

        return new DouyinImportResult(
            items.Count,
            items.Count(item => item.Animated),
            added,
            duplicates,
            skipped,
            warnings,
            startedAt.ElapsedMilliseconds);
    }

    private static async Task<Downloaded?> DownloadOneAsync(
        DouyinEmojiItem item,
        int index,
        string directory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.Url)) return null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, item.Url);
                request.Headers.Referrer = new Uri("https://www.douyin.com/");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/webp"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode is 403 or 404) return null;
                    continue;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length == 0 || bytes.Length > MaxFileBytes) return null;

                var mime = ImageInspector.SniffMime(bytes);
                if (mime == null) return null;

                var inspected = ImageInspector.Inspect(bytes);
                var extension = ImageInspector.ExtensionForMime(mime) ?? "bin";
                var fileName = $"{index:D4}.{extension}";
                await File.WriteAllBytesAsync(Path.Combine(directory, fileName), bytes, cancellationToken);

                return new Downloaded(
                    index,
                    item,
                    fileName,
                    mime,
                    inspected?.Width ?? 0,
                    inspected?.Height ?? 0);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                if (attempt == 1) return null;
            }
            catch (IOException)
            {
                if (attempt == 1) return null;
            }
        }

        return null;
    }

    private static string? ResolveOutputFile(string outputDirectory, string inputDirectory, string relative)
    {
        var name = Path.GetFileName(relative);
        if (string.IsNullOrEmpty(name)) return null;

        var inOutput = Path.Combine(outputDirectory, name);
        if (File.Exists(inOutput)) return inOutput;

        var inInput = Path.Combine(inputDirectory, name);
        if (File.Exists(inInput)) return inInput;

        return null;
    }

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(60),
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        return client;
    }
}
