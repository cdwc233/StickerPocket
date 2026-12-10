using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StickerPocket.Core;

public sealed record QqPackInfo(
    string Id,
    string Name,
    int ImageCount,
    DateTimeOffset ModifiedAt);

/// <summary>手机 QQ 账号：Uin 为完整 QQ 号，Suffix 为收藏文件名使用的前缀（QQ 号后 6 位）。</summary>
public sealed record QqPhoneAccount(string Uin, string Suffix, int FavoriteCount);

public sealed record SyncProgress(
    string Stage,
    string Message,
    int Processed = 0,
    int Total = 0,
    int Added = 0,
    int Duplicates = 0,
    int Skipped = 0);

public sealed record SyncResult(
    string? DeviceSerial,
    string? DeviceModel,
    int Favorites,
    int Added,
    int Duplicates,
    int Skipped,
    int Removed,
    List<string> Warnings,
    int Total,
    long DurationMs,
    int Packs = 0);

public sealed partial class QqSyncService
{
    private const string FavoriteRemoteDirectory =
        "/sdcard/Android/data/com.tencent.mobileqq/Tencent/QQ_Favorite";
    private const string PackRemoteDirectory =
        "/sdcard/Android/data/com.tencent.mobileqq/Tencent/MobileQQ/.emotionsm";
    private const string AccountRemoteDirectory =
        "/sdcard/Android/data/com.tencent.mobileqq/Tencent/MobileQQ";
    private const int MinimumPackImages = 16;
    private const long MaxFileBytes = 60L * 1024 * 1024;

    private sealed record SyncEntry(string File, string? PackId, string? PackName);

    private readonly AdbService _adb;

    public QqSyncService(AdbService adb)
    {
        _adb = adb;
    }

    public async Task<IReadOnlyList<QqPackInfo>> DiscoverPacksAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var script =
            $"for f in {PackRemoteDirectory}/*/*.jtmp; do [ -f \"$f\" ] || continue; " +
            "d=${f%/*}; id=${d##*/}; case \"$id\" in *[!0-9]*) continue;; esac; " +
            "c=0; for g in \"$d\"/*; do [ -f \"$g\" ] || continue; b=${g##*/}; " +
            "case \"$b\" in *[!0-9a-fA-F]*) continue;; esac; [ ${#b} -eq 32 ] && c=$((c+1)); done; " +
            "[ \"$c\" -gt 0 ] || continue; " +
            "echo \"@@FILE $(stat -c %Y \"$f\" 2>/dev/null)|$c|$id\"; " +
            "cat \"$f\"; echo; done";

        var output = await _adb.ShellAsync(serial, script, cancellationToken);

        var packs = new List<QqPackInfo>();
        foreach (var block in output.Split("@@FILE ", StringSplitOptions.RemoveEmptyEntries))
        {
            var newline = block.IndexOf('\n');
            if (newline < 0) continue;

            var header = block[..newline].Trim();
            var json = block[(newline + 1)..];
            var headerParts = header.Split('|', 3);
            if (headerParts.Length != 3 || !int.TryParse(headerParts[1], out var count) || count < MinimumPackImages) continue;
            var id = headerParts[2];
            if (id.Length is < 1 or > 8 || !id.All(char.IsAsciiDigit)) continue;
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("id", out var metadataId)
                    || metadataId.ValueKind != JsonValueKind.String || metadataId.GetString() != id
                    || !root.TryGetProperty("name", out var label)
                    || label.ValueKind != JsonValueKind.String
                    || label.GetString() is not { } name || string.IsNullOrWhiteSpace(name)) continue;

                var modified = long.TryParse(headerParts[0], out var epoch) && epoch is > 0 and <= 253402300799
                    ? DateTimeOffset.FromUnixTimeSeconds(epoch) : DateTimeOffset.MinValue;
                packs.Add(new QqPackInfo(id, name.Trim(), count, modified));
            }
            catch (JsonException) { }
        }

        return packs
            .GroupBy((pack) => pack.Id)
            .Select((group) => group.First())
            .OrderByDescending((pack) => pack.ModifiedAt)
            .ThenBy((pack) => pack.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// 列出手机上登录过的 QQ 账号及其收藏数量。
    /// QQ 收藏文件名以 QQ 号后 6 位开头（例如 2241830325 → 830325），据此可以按账号拆分；
    /// 表情包缓存（.emotionsm）是应用级共用数据，元数据里没有账号信息，无法按账号区分。
    /// </summary>
    public async Task<IReadOnlyList<QqPhoneAccount>> DiscoverAccountsAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var script =
            $"ls {AccountRemoteDirectory} 2>/dev/null | grep '^[0-9][0-9]*$'; echo '@@'; " +
            $"ls {FavoriteRemoteDirectory} 2>/dev/null | cut -c1-6 | sort | uniq -c";

        var output = await _adb.ShellAsync(serial, script, cancellationToken);
        var blocks = output.Split("@@");
        var uins = blocks[0]
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select((line) => line.Trim())
            .Where((line) => line.Length >= 5 && line.All(char.IsAsciiDigit))
            .ToList();

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (blocks.Length > 1)
        {
            foreach (var line in blocks[1].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2) continue;
                if (!int.TryParse(fields[0], out var count)) continue;
                if (fields[1].Length == 0 || !fields[1].All(char.IsAsciiDigit)) continue;
                counts[fields[1]] = count;
            }
        }

        var accounts = new List<QqPhoneAccount>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uin in uins)
        {
            var suffix = uin.Length >= 6 ? uin[^6..] : uin;
            counts.TryGetValue(suffix, out var count);
            accounts.Add(new QqPhoneAccount(uin, suffix, count));
            seen.Add(suffix);
        }

        // 收藏里出现、但账号目录已不存在的（退出登录后被清理）也列出来，避免漏掉表情
        foreach (var (suffix, count) in counts)
        {
            if (seen.Add(suffix)) accounts.Add(new QqPhoneAccount(suffix, suffix, count));
        }

        return accounts
            .OrderByDescending((account) => account.FavoriteCount)
            .ThenBy((account) => account.Uin, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<SyncResult> SyncAsync(
        LibraryStore library,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? accountSuffix = null)
    {
        var reporter = progress ?? new Progress<SyncProgress>();
        var startedAt = Stopwatch.StartNew();
        var warnings = new List<string>();

        reporter.Report(new SyncProgress("device", "正在检测设备…"));
        var selection = await _adb.RequireDeviceAsync(cancellationToken);
        var device = selection.Device;
        var deviceLabel = device.Model ?? device.Serial;
        reporter.Report(new SyncProgress("device", $"已连接 {deviceLabel}"));

        reporter.Report(new SyncProgress("discover-packs", "正在查找手机 QQ 表情包缓存…"));
        IReadOnlyList<QqPackInfo> packs;
        try
        {
            packs = await DiscoverPacksAsync(device.Serial, cancellationToken);
        }
        catch (AdbException error)
        {
            warnings.Add(CleanPullError(error, "QQ 表情包列表"));
            packs = Array.Empty<QqPackInfo>();
        }

        var stageDir = Path.Combine(Path.GetTempPath(), $"StickerPocket-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            reporter.Report(new SyncProgress("pull-favorites", "正在拉取 QQ 收藏表情…"));
            var favoritesDir = Path.Combine(stageDir, "favorites");
            var favoritesPulled = false;
            try
            {
                favoritesPulled = await _adb.PullAsync(
                    device.Serial,
                    FavoriteRemoteDirectory,
                    favoritesDir,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                warnings.Add(CleanPullError(error, "QQ 收藏表情"));
            }

            var entries = new List<SyncEntry>();
            if (favoritesPulled)
            {
                var favorites = CollectFavorites(favoritesDir);
                if (!string.IsNullOrEmpty(accountSuffix))
                {
                    favorites = favorites
                        .Where((file) => Path.GetFileName(file)
                            .StartsWith(accountSuffix, StringComparison.Ordinal))
                        .ToList();
                }

                entries.AddRange(favorites.Select((file) => new SyncEntry(file, null, null)));
            }

            var packImages = 0;
            if (packs.Count > 0)
            {
                reporter.Report(new SyncProgress(
                    "pull-packs",
                    $"正在拉取 {packs.Count} 套 QQ 表情包…"));
                var packsDir = Path.Combine(stageDir, "packs");
                Directory.CreateDirectory(packsDir);

                for (var index = 0; index < packs.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var pack = packs[index];
                    var localDir = Path.Combine(packsDir, pack.Id);

                    try
                    {
                        var pulled = await _adb.PullAsync(
                            device.Serial,
                            $"{PackRemoteDirectory}/{pack.Id}",
                            localDir,
                            cancellationToken);
                        if (!pulled)
                        {
                            warnings.Add($"手机上未找到表情包「{pack.Name}」的缓存。");
                        }
                        else
                        {
                            var images = CollectPackImages(localDir, pack, warnings);
                            packImages += images.Count;
                            entries.AddRange(images);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        warnings.Add(CleanPullError(error, $"表情包「{pack.Name}」"));
                    }

                    reporter.Report(new SyncProgress(
                        "pull-packs",
                        $"正在拉取表情包… {index + 1}/{packs.Count}",
                        index + 1,
                        packs.Count));
                }
            }

            if (!favoritesPulled && entries.Count == 0)
            {
                var requested = packs.Count > 0
                    ? "QQ 收藏或表情包"
                    : "QQ 收藏表情";
                throw new InvalidOperationException(
                    $"未能从手机读取 {requested}。\n{string.Join("\n", warnings)}");
            }

            var total = entries.Count;
            var favoriteCount = entries.Count((entry) => entry.PackId == null);

            reporter.Report(new SyncProgress("scan", "正在解析 QQ 表情…", 0, total, 0, 0, 0));

            var items = library.Data.Items;
            var known = items.ToDictionary(item => item.Id);
            var added = 0;
            var duplicates = 0;
            var skipped = 0;
            var processed = 0;

            // 与电脑 QQ 同样的思路：读取 + 解密占主要耗时，先小批并发解完再串行落盘。
            const int DecodeBatch = 8;
            for (var start = 0; start < entries.Count; start += DecodeBatch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slice = entries.GetRange(start, Math.Min(DecodeBatch, entries.Count - start));
                var decodedSlice = await Task.WhenAll(slice.Select(async entry =>
                {
                    try
                    {
                        var info = new FileInfo(entry.File);
                        if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                        {
                            return (DecodedImage?)null;
                        }

                        var source = await File.ReadAllBytesAsync(entry.File, cancellationToken);
                        return await Task.Run(() => ImageInspector.DecodeQqImage(source), cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        return null;
                    }
                }));

                for (var index = 0; index < slice.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = slice[index];
                    var decoded = decodedSlice[index];

                    try
                    {
                        if (decoded == null)
                        {
                            skipped++;
                        }
                        else
                        {
                            var id = Convert.ToHexString(SHA256.HashData(decoded.Buffer)).ToLowerInvariant();
                            if (known.TryGetValue(id, out var existing))
                            {
                                AddGroup(existing, entry);
                                duplicates++;
                            }
                            else
                            {
                                var extension = ImageInspector.ExtensionForMime(decoded.Mime) ?? "bin";
                                var fileName = $"{id}.{extension}";
                                try
                                {
                                    await File.WriteAllBytesAsync(
                                        Path.Combine(library.StickersDirectory, fileName),
                                        decoded.Buffer,
                                        cancellationToken);
                                    var item = new LibraryItem
                                    {
                                        Id = id,
                                        File = fileName,
                                        Name = entry.PackId == null
                                            ? "QQ 收藏表情"
                                            : entry.PackName ?? "QQ 表情包",
                                        Mime = decoded.Mime,
                                        Width = decoded.Width,
                                        Height = decoded.Height,
                                        Bytes = decoded.Buffer.Length,
                                        // 表情包也归入 QQ 来源，避免被收藏同步的清理逻辑误删
                                        Source = "favorite",
                                        PackId = entry.PackId,
                                        Starred = false,
                                        AddedAt = DateTimeOffset.UtcNow,
                                        Origin = entry.PackId == null
                                            ? Path.GetFileName(entry.File)
                                            : $"{entry.PackId}/{Path.GetFileName(entry.File)}",
                                        FilePath = Path.Combine(library.StickersDirectory, fileName),
                                    };
                                    AddGroup(item, entry);
                                    known.Add(id, item);
                                    items.Add(item);
                                    added++;
                                }
                                catch (Exception error) when (error is not OperationCanceledException)
                                {
                                    warnings.Add($"保存 {Path.GetFileName(entry.File)} 失败：{error.Message}");
                                    skipped++;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        skipped++;
                    }

                    processed++;
                    if (processed % 25 == 0 || processed == total)
                    {
                        reporter.Report(new SyncProgress(
                            "scan",
                            $"正在解析 QQ 表情… {processed}/{total}",
                            processed,
                            total,
                            added,
                            duplicates,
                            skipped));
                    }
                }
            }

            reporter.Report(new SyncProgress(
                "finish",
                "正在整理表情库…",
                processed,
                total,
                added,
                duplicates,
                skipped));

            library.Data.Items.Sort((left, right) => right.AddedAt.CompareTo(left.AddedAt));
            await library.SaveAsync();

            return new SyncResult(
                device.Serial,
                device.Model,
                favoriteCount,
                added,
                duplicates,
                skipped,
                0,
                warnings,
                library.Data.Items.Count,
                startedAt.ElapsedMilliseconds,
                packImages);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            }
            catch
            {
                // 临时目录清理失败不影响同步结果
            }
        }
    }

    private static List<string> CollectFavorites(string root)
    {
        var files = new List<string>();
        var queue = new Stack<string>();
        queue.Push(root);

        while (queue.Count > 0)
        {
            var current = queue.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(current);
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        queue.Push(entry);
                    }
                    else if (File.Exists(entry) && !Path.GetFileName(entry).StartsWith('.'))
                    {
                        files.Add(entry);
                    }
                }
                catch
                {
                    // 跳过无法访问的条目
                }
            }
        }

        return files;
    }

    private static List<SyncEntry> CollectPackImages(
        string directory,
        QqPackInfo pack,
        List<string> warnings)
    {
        var files = new List<SyncEntry>();
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            warnings.Add($"无法读取表情包「{pack.Name}」的文件。");
            return files;
        }

        foreach (var file in entries)
        {
            var name = Path.GetFileName(file);
            if (name.Length != 32 || !name.All(Uri.IsHexDigit)) continue;
            files.Add(new SyncEntry(file, pack.Id, pack.Name));
        }

        if (files.Count == 0)
        {
            warnings.Add($"表情包「{pack.Name}」没有可导入的图片缓存。");
        }

        return files;
    }

    private static void AddGroup(LibraryItem item, SyncEntry entry)
    {
        item.PhoneImportGroups.TryAdd(entry.PackId ?? "", entry.PackName ?? "我的收藏");
    }

    private static string CleanPullError(Exception error, string label, string? missingHint = null)
    {
        var output = $"{error.Message}\n{(error as AdbException)?.StandardError}\n{(error as AdbException)?.StandardOutput}";
        if (MissingDirectoryPattern().IsMatch(output))
        {
            return $"手机上未找到「{label}」目录（{missingHint ?? "QQ 里可能还没有缓存"}）。";
        }

        var firstLine = error.Message.Split('\n').FirstOrDefault()?.Trim() ?? error.Message;
        return $"拉取{label}失败：{firstLine}";
    }

    [GeneratedRegex("does not exist|cannot stat|No such file", RegexOptions.IgnoreCase)]
    private static partial Regex MissingDirectoryPattern();
}