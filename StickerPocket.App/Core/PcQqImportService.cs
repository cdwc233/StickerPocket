using System.Diagnostics;
using System.Security.Cryptography;

namespace StickerPocket.Core;

public sealed record PcQqSource(
    string UserDirectory,
    string EmojiDirectory,
    string ThumbDirectory,
    string QqNumber,
    int FavoriteFileCount,
    DateTimeOffset ModifiedAt);

public sealed class PcQqImportService
{
    private const long MaxFileBytes = 60L * 1024 * 1024;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gif", ".png", ".jpg", ".jpeg", ".webp", ".bmp",
    };

    public PcQqSource? FindSource()
    {
        var candidates = new List<PcQqSource>();

        foreach (var root in EnumerateTencentFilesRoots())
        {
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> userDirectories;
            try
            {
                userDirectories = Directory.EnumerateDirectories(root);
            }
            catch
            {
                continue;
            }

            foreach (var userDirectory in userDirectories)
            {
                var qqNumber = Path.GetFileName(userDirectory);
                if (qqNumber.Length < 5 || !qqNumber.All(char.IsDigit)) continue;

                var emojiRoot = Path.Combine(userDirectory, "nt_qq", "nt_data", "Emoji");
                var emojiDirectory = Path.Combine(emojiRoot, "personal_emoji", "Ori");
                var thumbDirectory = Path.Combine(emojiRoot, "personal_emoji", "Thumb");

                var favoriteFileCount = CountFavorites(emojiDirectory, thumbDirectory);
                if (favoriteFileCount == 0) continue;

                candidates.Add(new PcQqSource(
                    userDirectory,
                    emojiDirectory,
                    thumbDirectory,
                    qqNumber,
                    favoriteFileCount,
                    MaxModifiedAt(emojiDirectory, thumbDirectory)));
            }
        }

        return candidates
            .OrderByDescending((source) => source.ModifiedAt)
            .ThenByDescending((source) => source.FavoriteFileCount)
            .FirstOrDefault();
    }

    public async Task<SyncResult> ImportAsync(
        LibraryStore library,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var reporter = progress ?? new Progress<SyncProgress>();
        var startedAt = Stopwatch.StartNew();
        var warnings = new List<string>();

        reporter.Report(new SyncProgress("pcqq-detect", "正在查找电脑 QQ 表情…"));
        var source = FindSource();
        if (source == null)
        {
            throw new InvalidOperationException(
                "未找到电脑 QQ 的收藏表情目录。请先登录 QQNT，并确认已有收藏表情。");
        }

        var thumbStems = LoadThumbnailStems(source.ThumbDirectory);
        // QQNT 给“我的收藏”生成 Thumb 缩略图，只有带缩略图的 Ori 文件才是收藏
        var entries = EnumerateSupportedFiles(source.EmojiDirectory)
            .Where((file) => thumbStems.Contains(Path.GetFileNameWithoutExtension(file)))
            .ToList();

        if (entries.Count == 0)
        {
            throw new InvalidOperationException(
                "电脑 QQ 中没有找到收藏表情。请先在 QQ 中收藏表情。");
        }

        var total = entries.Count;
        reporter.Report(new SyncProgress(
            "pcqq-scan",
            $"正在读取电脑 QQ 收藏… 0/{total}",
            0,
            total,
            0,
            0,
            0));

        var items = library.Data.Items;
        var known = new HashSet<string>(items.Select((item) => item.Id));
        var added = 0;
        var duplicates = 0;
        var skipped = 0;
        var processed = 0;

        foreach (var file in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                {
                    skipped++;
                }
                else
                {
                    var sourceBytes = await File.ReadAllBytesAsync(file, cancellationToken);
                    var decoded = await Task.Run(
                        () => ImageInspector.DecodeQqImage(sourceBytes), cancellationToken);
                    if (decoded == null)
                    {
                        skipped++;
                    }
                    else
                    {
                        var id = Convert.ToHexString(SHA256.HashData(decoded.Buffer)).ToLowerInvariant();
                        if (known.Contains(id))
                        {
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
                                known.Add(id);
                                items.Add(new LibraryItem
                                {
                                    Id = id,
                                    File = fileName,
                                    Name = "电脑 QQ 收藏",
                                    Mime = decoded.Mime,
                                    Width = decoded.Width,
                                    Height = decoded.Height,
                                    Bytes = decoded.Buffer.Length,
                                    Source = "favorite",
                                    PackId = null,
                                    Starred = false,
                                    AddedAt = DateTimeOffset.UtcNow,
                                    Origin = Path.GetFileName(file),
                                    FilePath = Path.Combine(library.StickersDirectory, fileName),
                                });
                                added++;
                            }
                            catch (Exception error) when (error is not OperationCanceledException)
                            {
                                warnings.Add($"保存 {Path.GetFileName(file)} 失败：{error.Message}");
                                skipped++;
                            }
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
                    "pcqq-scan",
                    $"正在读取电脑 QQ 收藏… {processed}/{total}",
                    processed,
                    total,
                    added,
                    duplicates,
                    skipped));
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
            null,
            "电脑 QQ",
            source.FavoriteFileCount,
            added,
            duplicates,
            skipped,
            0,
            warnings,
            library.Data.Items.Count,
            startedAt.ElapsedMilliseconds);
    }

    private static IEnumerable<string> EnumerateTencentFilesRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Tencent Files"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "Tencent Files"),
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            if (seen.Add(full)) yield return full;
        }

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            yield break;
        }

        foreach (var drive in drives)
        {
            string full;
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                full = Path.Combine(drive.RootDirectory.FullName, "Tencent Files");
            }
            catch
            {
                continue;
            }

            if (seen.Add(full)) yield return full;
        }
    }

    private static HashSet<string> LoadThumbnailStems(string directory)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(directory)) return stems;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return stems;
        }

        foreach (var file in files)
        {
            if (!SupportedExtensions.Contains(Path.GetExtension(file))) continue;
            stems.Add(Path.GetFileNameWithoutExtension(file));
        }

        return stems;
    }

    private static int CountFavorites(string emojiDirectory, string thumbDirectory)
    {
        var thumbStems = LoadThumbnailStems(thumbDirectory);
        return EnumerateSupportedFiles(emojiDirectory)
            .Count((file) => thumbStems.Contains(Path.GetFileNameWithoutExtension(file)));
    }

    private static DateTimeOffset MaxModifiedAt(params string[] directories)
    {
        var modifiedAt = DateTimeOffset.MinValue;
        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory)) continue;
                var modified = Directory.GetLastWriteTimeUtc(directory);
                if (modified > modifiedAt) modifiedAt = modified;
            }
            catch
            {
                // 忽略无法读取的时间戳
            }
        }
        return modifiedAt;
    }

    private static IEnumerable<string> EnumerateSupportedFiles(string directory)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            yield break;
        }

        foreach (var file in files)
        {
            if (SupportedExtensions.Contains(Path.GetExtension(file))) yield return file;
        }
    }
}