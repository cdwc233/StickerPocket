using System.Diagnostics;
using System.Security.Cryptography;

namespace StickerPocket.Core.Telegram;

/// <summary>Telegram 已添加贴纸包的导入结果。</summary>
public sealed record TelegramImportResult(
    string Account,
    int Packs,
    int Total,
    int Added,
    int Duplicates,
    int Missing,
    int Unsupported,
    int Invalid,
    List<string> Warnings,
    long DurationMs);

/// <summary>探测到的 Telegram 本地缓存位置。</summary>
public sealed record TelegramSourceProbe(string TdataPath);

/// <summary>
/// 从本机 Telegram Desktop 的 tdata 读取「已添加贴纸包」。
/// 只读缓存、不联网、不修改 Telegram 数据；静态 WebP 贴纸进入候选库，
/// TGS 与 WebM 需要专用渲染器，本版本计入「不支持」。
/// </summary>
public sealed class TelegramImportService
{
    /// <summary>写入表情库时使用的来源标识。</summary>
    public const string SourceName = "telegram";

    private const string FallbackPackTitle = "Telegram 贴纸包";

    /// <summary>探测本机 tdata，供界面显示连接状态。</summary>
    public TelegramSourceProbe? Find(string? configuredDirectory)
    {
        var path = TelegramTdata.Find(configuredDirectory);
        return path == null ? null : new TelegramSourceProbe(path);
    }

    public Task<TelegramImportResult> ImportAsync(
        LibraryStore library,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? configuredDirectory = null,
        ITelegramTranscoder? transcoder = null,
        string? accountId = null)
    {
        var reporter = progress ?? new Progress<SyncProgress>();
        return Task.Run(
            () => ImportCoreAsync(library, reporter, cancellationToken, configuredDirectory, transcoder, accountId),
            cancellationToken);
    }

    private static async Task<TelegramImportResult> ImportCoreAsync(
        LibraryStore library,
        IProgress<SyncProgress> reporter,
        CancellationToken cancellationToken,
        string? configuredDirectory,
        ITelegramTranscoder? transcoder,
        string? accountId)
    {
        var startedAt = Stopwatch.StartNew();
        var warnings = new List<string>();

        reporter.Report(new SyncProgress("telegram-scan", "正在查找 Telegram 数据…"));
        var tdata = TelegramTdata.Find(configuredDirectory)
                    ?? throw new InvalidOperationException(
                        "未找到 Telegram Desktop 的本地数据。请先在此电脑登录 Telegram 桌面版，" +
                        "并在「设置 → 表情来源」里手动指定 tdata 目录（若数据不在默认位置）。");

        var keyFile = new[] { "key_datas", "key_data" }
            .Select(name => Path.Combine(tdata, name))
            .FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("Telegram 数据目录缺少本地密钥文件，可能尚未完成登录。");

        reporter.Report(new SyncProgress("telegram-key", "正在解密本地密钥…"));
        byte[] key;
        try
        {
            key = TelegramTdata.ReadLocalKey(keyFile, null);
        }
        catch (TelegramLocalKeyMismatchException)
        {
            throw new InvalidOperationException(
                "无法解密 Telegram 本地数据。若在 Telegram 中设置了「本地密码」，本功能暂不支持；" +
                "否则请确认数据目录属于当前系统用户。");
        }
        catch (TelegramFormatException)
        {
            throw new InvalidOperationException("Telegram 本地密钥格式不受支持，可能是更新后的新版数据结构。");
        }

        // 用户在设置里选了账号就用它，否则退回第一个账号（data）
        var accountFolder = string.IsNullOrWhiteSpace(accountId)
            ? TelegramFileKey.AccountFolder()
            : accountId;
        var accountPath = Path.Combine(tdata, accountFolder);
        if (!Directory.Exists(accountPath))
        {
            throw new InvalidOperationException(
                "未找到所选的 Telegram 账号目录，可能已在 Telegram 里移除。请重新选择账号后再导入。");
        }

        reporter.Report(new SyncProgress("telegram-index", "正在读取已添加的贴纸包…"));
        var packs = ReadPacks(accountPath, key, warnings)
                     ?? throw new InvalidOperationException("Telegram 中还没有已添加的贴纸包。");

        var wanted = new HashSet<(ulong Key, ulong Id)>();
        foreach (var pack in packs)
        {
            foreach (var document in pack.Documents)
            {
                if (document.Extension.Length == 0) continue;
                wanted.Add(TelegramIndex.DocumentKey(document));
                if (document.ThumbnailKey is { } thumbnail) wanted.Add(thumbnail);
            }
        }

        var (cacheRoot, entries) = ReadCacheIndex(tdata, key, wanted, warnings);

        var total = packs.Sum(pack => pack.Total);
        var processed = 0;
        var added = 0;
        var duplicates = 0;
        var missing = 0;
        var unsupported = 0;
        var invalid = 0;

        var known = new Dictionary<string, LibraryItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in library.Data.Items)
        {
            known[existing.Id] = existing;
        }

        void AddItem(byte[] data, string mime, string name, string packId, string title, int width, int height)
        {
            var id = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            if (known.TryGetValue(id, out var duplicate))
            {
                duplicate.PhoneImportGroups.TryAdd(packId, title);
                duplicates++;
                return;
            }

            var extension = ImageInspector.ExtensionForMime(mime) ?? "bin";
            var fileName = $"{id}.{extension}";
            try
            {
                WriteCandidate(library.StickersDirectory, fileName, data);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                invalid++;
                if (warnings.Count < 5) warnings.Add($"{name}：写入候选目录失败");
                return;
            }

            var item = new LibraryItem
            {
                Id = id,
                File = fileName,
                Name = name,
                Mime = mime,
                Width = width,
                Height = height,
                Bytes = data.Length,
                Source = SourceName,
                PackId = packId,
                AddedAt = DateTimeOffset.UtcNow,
                Origin = title,
                FilePath = Path.Combine(library.StickersDirectory, fileName),
            };
            item.PhoneImportGroups.TryAdd(packId, title);
            library.Data.Items.Add(item);
            known[id] = item;
            added++;
        }

        var animated = new List<(TelegramDocument Document, string PackId, string Title, byte[] Data)>();

        foreach (var pack in packs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var packId = pack.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var title = string.IsNullOrWhiteSpace(pack.Title) ? FallbackPackTitle : pack.Title.Trim();

            // 媒体未下载到本机缓存的成员只体现在包总数里。
            var absent = Math.Max(0, pack.Total - pack.Documents.Count);
            if (absent > 0)
            {
                missing += absent;
                processed += absent;
            }

            foreach (var document in pack.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;

                if (document.Extension.Length == 0)
                {
                    unsupported++;
                    continue;
                }

                // 动画贴纸先取原图字节，等静态贴纸处理完再统一转 GIF。
                if (document.Extension is ".tgs" or ".webm")
                {
                    if (transcoder == null)
                    {
                        unsupported++;
                        continue;
                    }

                    if (!entries.TryGetValue(TelegramIndex.DocumentKey(document), out var animatedEntry))
                    {
                        missing++;
                        continue;
                    }

                    try
                    {
                        var raw = ReadCacheValue(cacheRoot, animatedEntry, key, document.Size);
                        if (!LooksLikeAnimated(document.Extension, raw))
                        {
                            invalid++;
                            if (warnings.Count < 5) warnings.Add($"{title} #{document.Position}：动画缓存格式不符");
                            continue;
                        }

                        animated.Add((document, packId, title, raw));
                    }
                    catch (FileNotFoundException)
                    {
                        missing++;
                    }
                    catch (Exception error) when (error is IOException or TelegramFormatException or TelegramLocalKeyMismatchException)
                    {
                        invalid++;
                        if (warnings.Count < 5) warnings.Add($"{title} #{document.Position}：动画缓存无效");
                    }

                    continue;
                }

                if (!entries.TryGetValue(TelegramIndex.DocumentKey(document), out var entry))
                {
                    missing++;
                    continue;
                }

                byte[] data;
                try
                {
                    data = ReadCacheValue(cacheRoot, entry, key, document.Size);
                }
                catch (FileNotFoundException)
                {
                    missing++;
                    continue;
                }
                catch (Exception error) when (error is IOException or TelegramFormatException or TelegramLocalKeyMismatchException)
                {
                    invalid++;
                    if (warnings.Count < 5) warnings.Add($"{title} #{document.Position}：缓存文件无效");
                    continue;
                }

                var info = ImageInspector.Inspect(data);
                if (info == null || info.Mime != "image/webp")
                {
                    invalid++;
                    if (warnings.Count < 5) warnings.Add($"{title} #{document.Position}：不是受支持的静态 WebP");
                    continue;
                }

                AddItem(data, info.Mime, $"{title} #{document.Position}", packId, title, info.Width, info.Height);

                if (processed % 8 == 0 || added % 8 == 0)
                {
                    reporter.Report(new SyncProgress(
                        "telegram-read",
                        $"正在读取贴纸… {processed}/{total}",
                        processed,
                        total,
                        added,
                        duplicates,
                        unsupported + missing + invalid));
                }
            }
        }

        if (transcoder != null && animated.Count > 0)
        {
            reporter.Report(new SyncProgress(
                "telegram-convert",
                $"正在转换动画贴纸… 0/{animated.Count}",
                0,
                animated.Count));

            IReadOnlyList<TelegramConvertOutput?> outputs;
            try
            {
                outputs = await transcoder.ConvertAsync(
                    animated.Select(job => new TelegramConvertRequest(
                        job.Document.Extension.TrimStart('.'), job.Data)).ToList(),
                    new Progress<(int Done, int Total)>(pair => reporter.Report(new SyncProgress(
                        "telegram-convert",
                        $"正在转换动画贴纸… {pair.Done}/{pair.Total}",
                        pair.Done,
                        pair.Total))),
                    cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 部分 WinRT/COM 异常的 Message 为空，此时至少带出类型与 HRESULT，
                // 否则用户只会看到一句没有下文的「动画贴纸转换失败：」。
                var detail = string.IsNullOrWhiteSpace(error.Message)
                    ? $"{error.GetType().Name}（HRESULT 0x{error.HResult:X8}）"
                    : error.Message;
                warnings.Add($"动画贴纸转换失败：{detail}");
                outputs = Array.Empty<TelegramConvertOutput?>();
            }

            for (var index = 0; index < animated.Count; index++)
            {
                var output = index < outputs.Count ? outputs[index] : null;
                if (output == null)
                {
                    invalid++;
                    continue;
                }

                var job = animated[index];
                AddItem(
                    output.Gif,
                    "image/gif",
                    $"{job.Title} #{job.Document.Position}（动图）",
                    job.PackId,
                    job.Title,
                    output.Width,
                    output.Height);
            }
        }

        await library.SaveAsync();

        reporter.Report(new SyncProgress(
            "telegram-done",
            $"已读取 {added} 张贴纸",
            total,
            total,
            added,
            duplicates,
            unsupported + missing + invalid));

        if (unsupported > 0)
        {
            warnings.Insert(0, $"{unsupported} 张动画/视频贴纸未导入（转码器不可用）");
        }

        if (missing > 0)
        {
            warnings.Insert(0, $"{missing} 张原图未缓存到本机，请在 Telegram 中打开对应贴纸包后重试");
        }

        return new TelegramImportResult(
            accountFolder,
            packs.Count,
            total,
            added,
            duplicates,
            missing,
            unsupported,
            invalid,
            warnings,
            startedAt.ElapsedMilliseconds);
    }

    /// <summary>读取账号 map 与已安装贴纸索引；没有任何贴纸包时返回 null。</summary>
    private static IReadOnlyList<TelegramPack>? ReadPacks(
        string accountPath,
        byte[] key,
        List<string> warnings)
    {
        var mapFile = ResolveTdfFile(accountPath, "map");
        var mapPayload = TelegramTdata.ReadMap(mapFile, key);
        var installedKey = TelegramIndex.ReadInstalledStickersKey(mapPayload);
        if (installedKey == 0) return null;

        var stickerFile = ResolveTdfFile(accountPath, TelegramFileKey.FilePart(installedKey));
        var payload = TelegramTdata.DecryptTdf(stickerFile, key);
        var packs = TelegramIndex.ReadInstalledPacks(payload);
        if (packs.Count == 0) return null;

        if (packs.Count > TelegramIndex.MaxPacks)
        {
            warnings.Add("贴纸包数量异常，仅处理前 1000 个");
            return packs.Take(TelegramIndex.MaxPacks).ToList();
        }

        return packs;
    }

    /// <summary>读取 cache 目录下的 binlog，得到贴纸原文件的定位表。</summary>
    private static (string Root, Dictionary<(ulong Key, ulong Id), TelegramCacheEntry> Entries) ReadCacheIndex(
        string tdata,
        byte[] key,
        HashSet<(ulong Key, ulong Id)> wanted,
        List<string> warnings)
    {
        var cache = Path.Combine(tdata, "user_data", "cache");
        var generation = 0;
        var versionFile = Path.Combine(cache, "version");
        if (File.Exists(versionFile))
        {
            var version = TelegramTdata.ReadShared(versionFile);
            if (version.Length != 4) throw new TelegramFormatException("cache 版本文件无效");
            generation = BitConverter.ToInt32(version);
            if (generation < 0) throw new TelegramFormatException("cache 代数无效");
        }

        var root = Path.Combine(cache, generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (File.Exists(Path.Combine(root, "binlog-ready")))
        {
            throw new InvalidOperationException("Telegram 正在压缩本地缓存，请稍候再试。");
        }

        var binlog = Path.Combine(root, "binlog");
        if (!File.Exists(binlog))
        {
            warnings.Add("未找到 Telegram cache 索引，可能有贴纸尚未缓存到本机");
            return (root, new Dictionary<(ulong Key, ulong Id), TelegramCacheEntry>());
        }

        var payload = TelegramTdata.DecryptTdef(binlog, key);
        return (root, TelegramIndex.ReadCacheEntries(payload, wanted));
    }

    /// <summary>校验动画贴纸的容器魔数：TGS 是 gzip，WebM 是带 webm 标记的 EBML。</summary>
    private static bool LooksLikeAnimated(string extension, ReadOnlySpan<byte> data)
    {
        if (extension == ".tgs")
        {
            return data.Length >= 3 && data[0] == 0x1F && data[1] == 0x8B && data[2] == 0x08;
        }

        if (extension == ".webm")
        {
            if (data.Length < 64) return false;
            if (data[0] != 0x1A || data[1] != 0x45 || data[2] != 0xDF || data[3] != 0xA3) return false;
            return data[..64].IndexOf("webm"u8) >= 0;
        }

        return false;
    }

    /// <summary>读取并校验单个 cache 值文件。</summary>
    private static byte[] ReadCacheValue(string root, TelegramCacheEntry entry, byte[] key, uint documentSize)
    {
        if (documentSize != 0 && documentSize != entry.Size)
        {
            throw new TelegramFormatException("文档大小与缓存记录不一致");
        }

        var (first, second) = TelegramFileKey.CacheParts(entry.Place);
        var path = Path.Combine(root, first, second);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Telegram 缓存条目不存在", path);

        var expected = 116L + (entry.Size + 15) / 16 * 16;
        if (info.Length != expected)
        {
            throw new TelegramFormatException("Telegram 缓存条目长度不符");
        }

        var plain = TelegramTdata.DecryptTdef(path, key);
        var data = plain.AsSpan(0, (int)entry.Size).ToArray();
        if (TelegramCrypto.Xxh32(data) != entry.Checksum)
        {
            throw new TelegramFormatException("Telegram 缓存校验和不匹配");
        }

        return data;
    }

    /// <summary>
    /// Telegram 优先写入集合文件（名称加 s），旧版本才使用 0/1 交替文件。
    /// </summary>
    private static string ResolveTdfFile(string parent, string name)
    {
        var safe = Path.Combine(parent, name + "s");
        if (File.Exists(safe)) return safe;

        var candidates = new[] { name + "0", name + "1" }
            .Select(suffix => Path.Combine(parent, suffix))
            .Where(File.Exists)
            .OrderByDescending(path => new FileInfo(path).LastWriteTimeUtc)
            .ToList();

        return candidates.Count > 0
            ? candidates[0]
            : throw new FileNotFoundException($"Telegram 数据目录缺少 {name} 文件");
    }

    /// <summary>原子写入候选目录，避免中断留下半个文件。</summary>
    private static void WriteCandidate(string directory, string fileName, byte[] data)
    {
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, fileName);
        if (File.Exists(target) && new FileInfo(target).Length == data.Length) return;

        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, target, true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
