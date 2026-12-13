using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace StickerPocket.Core.WeChat;

public sealed record WeChatImportResult(
    string Account,
    int Total,
    int Added,
    int Duplicates,
    int Skipped,
    int Removed,
    List<string> Warnings,
    long DurationMs);

public sealed partial class WeChatImportService
{
    /// <summary>
    /// 单个解码进程最多处理的文件数。VoipEngine 连续解码几十张之后内部状态会损坏，
    /// 表现为下一次调用直接访问冲突；按批换进程相当于把脏状态一起丢掉。
    /// </summary>
    private const int DecoderBatchSize = 30;
    private sealed class Entry
    {
        public required string Name { get; init; }
        public string? Caption { get; init; }
        public string? PackId { get; init; }
        public string? PackName { get; init; }
        public string Kind { get; set; } = "skip";
        public byte[]? Buffer { get; set; }
        public string? Mime { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed record DbRow(string Md5, string? Caption);
    private sealed record StoreRow(string PackId, string PackName, string Md5, long Offset, long Size);

    public async Task<WeChatImportResult> ImportAsync(
        LibraryStore library,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default,
        WeChatAccount? account = null)
    {
        var reporter = progress ?? new Progress<SyncProgress>();
        var startedAt = Stopwatch.StartNew();
        var warnings = new List<string>();

        reporter.Report(new SyncProgress("wechat-scan", "正在查找微信数据…"));
        if (account == null)
        {
            var accounts = WeChatPaths.FindAccounts();
            if (accounts.Count == 0)
            {
                throw new InvalidOperationException(
                    "未找到微信 4.x 数据目录，请确认已在此电脑登录微信；" +
                    "若微信数据目录不在默认位置，请在「设置 → 表情来源」里手动指定。");
            }

            account = accounts[0];
        }

        reporter.Report(new SyncProgress("wechat-scan", "正在确定微信账号…"));
        var resolved = WeChatAccountResolver.Resolve(account);
        var key = resolved.ContainerKey;

        var stageDir = Path.Combine(Path.GetTempPath(), $"StickerPocket-wechat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var dbCopy = Path.Combine(stageDir, "emoticon.db");
            File.Copy(account.DbPath, dbCopy, true);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                try
                {
                    File.Copy(account.DbPath + suffix, dbCopy + suffix, true);
                }
                catch
                {
                    // WAL/SHM 不存在时直接使用主库
                }
            }

            reporter.Report(new SyncProgress(
                "wechat-key",
                "正在读取微信数据库密钥…（如失败请在微信中打开表情面板）"));

            WeChatKeyResult? databaseKey;
            using (var keyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                keyCts.CancelAfter(TimeSpan.FromMinutes(3));
                try
                {
                    databaseKey = await WeChatKeyExtractor.FindAsync(dbCopy, keyCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException("读取微信密钥超时，请确认微信已登录后重试");
                }
            }

            if (databaseKey == null)
            {
                if (WeChatNative.WeixinProcesses().Count == 0)
                {
                    throw new InvalidOperationException("微信未运行，请先打开并登录微信后重试。");
                }

                throw new InvalidOperationException(
                    "未在微信进程中找到数据库密钥。请确认微信已登录，并在微信里打开过表情面板后重试；必要时以管理员身份运行。");
            }

            reporter.Report(new SyncProgress("wechat-db", "正在解密表情数据库…"));
            var plainDb = Path.Combine(stageDir, "emoticon.plain.db");
            SqlCipher.DecryptDatabase(dbCopy, plainDb, databaseKey.Key);
            List<DbRow> rows;
            try { rows = ReadFavorites(plainDb); }
            catch (SqliteException)
            {
                rows = new List<DbRow>();
                warnings.Add("无法读取微信收藏表情，已尝试导入套装。");
            }

            var storeRows = ReadStoreRows(plainDb, warnings);
            var total = rows.Count + storeRows.Count;
            reporter.Report(new SyncProgress("wechat-scan", "正在解密微信表情…", 0, total));
            var entries = new List<Entry>(total);
            for (var index = 0; index < rows.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = rows[index];
                var name = (row.Md5 ?? "").ToLowerInvariant();

                if (!Md5NamePattern().IsMatch(name))
                {
                    entries.Add(new Entry { Name = name, Caption = row.Caption });
                }
                else
                {
                    entries.Add(ReadEntry(account, name, row.Caption, key));
                }

                if ((index + 1) % 20 == 0 || index + 1 == rows.Count)
                {
                    reporter.Report(new SyncProgress(
                        "wechat-scan",
                        $"正在解密微信表情… {index + 1}/{total}",
                        index + 1,
                        total));
                }
            }

            var containers = new Dictionary<string, byte[]?>();
            foreach (var row in storeRows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entries.Add(ReadStoreEntry(account, row, key, containers, warnings));
            }
            containers.Clear();

            var wxgfCount = entries.Count((entry) => entry.Kind == "wxgf");
            if (wxgfCount > 0)
            {
                reporter.Report(new SyncProgress("wechat-decode", "正在转换微信表情… 0/" + wxgfCount, 0, wxgfCount));
                try
                {
                    await DecodeWxgfAsync(entries, stageDir, reporter, warnings, cancellationToken);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    warnings.Add($"微信表情转换失败，已跳过：{error.Message}");
                }
            }

            reporter.Report(new SyncProgress("prune", "正在整理微信表情…"));
            var (starredIds, starredOrigins, removed) = PruneWechat(library, warnings);

            var known = library.Data.Items.GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            var duplicates = 0;
            var skipped = 0;
            var processed = 0;

            foreach (var entry in entries)
            {
                processed++;
                if (entry.Kind != "image" || entry.Buffer == null || entry.Mime == null)
                {
                    skipped++;
                    continue;
                }

                var id = Convert.ToHexString(SHA256.HashData(entry.Buffer)).ToLowerInvariant();
                if (known.TryGetValue(id, out var existing))
                {
                    AddGroup(existing, entry);
                    duplicates++;
                    continue;
                }

                var extension = ImageInspector.ExtensionForMime(entry.Mime);
                if (extension == null)
                {
                    skipped++;
                    continue;
                }

                var fileName = $"{id}.{extension}";
                try
                {
                    await File.WriteAllBytesAsync(
                        Path.Combine(library.StickersDirectory, fileName),
                        entry.Buffer,
                        cancellationToken);

                    var caption = (entry.Caption ?? "").Trim();
                    var item = new LibraryItem
                    {
                        Id = id,
                        File = fileName,
                        Name = caption.Length > 0 ? caption : entry.PackName ?? "微信表情",
                        Mime = entry.Mime,
                        Width = entry.Width,
                        Height = entry.Height,
                        Bytes = entry.Buffer.Length,
                        Source = "wechat",
                        PackId = entry.PackId,
                        Starred = starredIds.Contains(id)
                                  || (!string.IsNullOrWhiteSpace(entry.Name) && starredOrigins.Contains(entry.Name)),
                        AddedAt = DateTimeOffset.UtcNow,
                        Origin = entry.Name,
                        FilePath = Path.Combine(library.StickersDirectory, fileName),
                    };
                    AddGroup(item, entry);
                    library.Data.Items.Add(item);
                    known.Add(id, item);
                    added++;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    warnings.Add($"保存微信表情 {entry.Name} 失败：{error.Message}");
                    skipped++;
                }
            }

            reporter.Report(new SyncProgress(
                "finish",
                "正在整理微信表情库…",
                processed,
                total,
                added,
                duplicates,
                skipped));

            library.Data.Items.Sort((left, right) => right.AddedAt.CompareTo(left.AddedAt));
            await library.SaveAsync();

            return new WeChatImportResult(
                account.Id,
                library.Data.Items.Count,
                added,
                duplicates,
                skipped,
                removed,
                warnings,
                startedAt.ElapsedMilliseconds);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            }
            catch
            {
                // 临时目录清理失败不影响导入结果
            }
        }
    }

    private static void AddGroup(LibraryItem item, Entry entry)
    {
        item.PhoneImportGroups.TryAdd(entry.PackId ?? "", entry.PackName ?? "我的收藏");
        if (item.PackId == null && entry.PackId != null) item.PackId = entry.PackId;
    }

    private static Entry ReadStoreEntry(WeChatAccount account, StoreRow row, byte[] key,
        Dictionary<string, byte[]?> containers, List<string> warnings)
    {
        var name = row.Md5.ToLowerInvariant();
        var entry = new Entry { Name = name, PackId = row.PackId, PackName = row.PackName };
        if (!containers.TryGetValue(row.PackId, out var plain))
        {
            // Rows are ordered by package; keep only the current decrypted container.
            containers.Clear();
            var hash = WeChatCrypto.Md5Hex(row.PackId);
            var raw = ReadContainer(Path.Combine(account.EmoticonDirectory, "PersistStore", hash[..2], hash));
            plain = null;
            if (raw != null && raw.Length % 16 == 0)
            {
                try
                {
                    using var aes = Aes.Create();
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.None;
                    aes.Key = key;
                    aes.IV = key;
                    using var decryptor = aes.CreateDecryptor();
                    plain = decryptor.TransformFinalBlock(raw, 0, raw.Length);
                }
                catch (CryptographicException) { }
            }
            containers[row.PackId] = plain;
        }

        if (plain == null || !Md5NamePattern().IsMatch(name) || row.Offset < 0 || row.Size <= 0
            || row.Offset > plain.LongLength || row.Size > plain.LongLength - row.Offset)
        {
            warnings.Add($"微信套装「{row.PackName}」有缺失或损坏的表情，已跳过。");
            return entry;
        }

        var body = plain.AsSpan((int)row.Offset, (int)row.Size).ToArray();
        if (!string.Equals(Convert.ToHexString(MD5.HashData(body)), name, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"微信套装「{row.PackName}」的表情校验失败，已跳过。");
            return entry;
        }
        if (WeChatCrypto.IsWxgf(body))
        {
            entry.Kind = "wxgf";
            entry.Buffer = body;
        }
        else if (InspectImage(body) is { } image)
        {
            entry.Kind = "image";
            entry.Buffer = image.Buffer;
            entry.Mime = image.Info.Mime;
            entry.Width = image.Info.Width;
            entry.Height = image.Info.Height;
        }
        else warnings.Add($"微信套装「{row.PackName}」的图片损坏或格式不支持，已跳过。");
        return entry;
    }

    private static Entry ReadEntry(WeChatAccount account, string name, string? caption, byte[] key)
    {
        var entry = new Entry { Name = name, Caption = caption };
        var fullPath = Path.Combine(account.EmoticonDirectory, "Persist", name[..2], name);
        byte[]? body = null;

        if (File.Exists(fullPath))
        {
            var raw = ReadContainer(fullPath);
            if (raw != null) body = WeChatCrypto.DecryptContainer(raw, key);
        }

        if (body != null && WeChatCrypto.IsWxgf(body))
        {
            entry.Kind = "wxgf";
            entry.Buffer = body;
            return entry;
        }

        var image = InspectImage(body);
        if (image != null)
        {
            entry.Kind = "image";
            entry.Buffer = image.Value.Buffer;
            entry.Mime = image.Value.Info.Mime;
            entry.Width = image.Value.Info.Width;
            entry.Height = image.Value.Info.Height;
            return entry;
        }

        var thumb = ReadThumb(account, name, key);
        var thumbImage = InspectImage(thumb);
        if (thumbImage != null)
        {
            entry.Kind = "image";
            entry.Buffer = thumbImage.Value.Buffer;
            entry.Mime = thumbImage.Value.Info.Mime;
            entry.Width = thumbImage.Value.Info.Width;
            entry.Height = thumbImage.Value.Info.Height;
        }

        return entry;
    }

    private static async Task DecodeWxgfAsync(
        List<Entry> entries,
        string stageDir,
        IProgress<SyncProgress> reporter,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var wxgf = entries.Where((entry) => entry.Kind == "wxgf").ToList();
        var wxgfDir = Path.Combine(stageDir, "wxgf");
        var decodedDir = Path.Combine(stageDir, "decoded");
        Directory.CreateDirectory(wxgfDir);

        foreach (var entry in wxgf)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await File.WriteAllBytesAsync(
                Path.Combine(wxgfDir, $"{entry.Name}.wxgf"),
                entry.Buffer!,
                cancellationToken);
            entry.Buffer = null;
        }

        await RunWxgfDecoderAsync(wxgfDir, decodedDir, reporter, cancellationToken);

        var decoded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(decodedDir))
        {
            foreach (var file in Directory.GetFiles(decodedDir))
            {
                decoded[Path.GetFileNameWithoutExtension(file)] = file;
            }
        }

        var failed = 0;
        foreach (var entry in wxgf)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!decoded.TryGetValue(entry.Name, out var file))
            {
                failed++;
                entry.Kind = "skip";
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
            var info = ImageInspector.Inspect(bytes);
            if (info == null)
            {
                failed++;
                entry.Kind = "skip";
                continue;
            }

            entry.Kind = "image";
            entry.Buffer = bytes;
            entry.Mime = info.Mime;
            entry.Width = info.Width;
            entry.Height = info.Height;
        }

        reporter.Report(new SyncProgress(
            "wechat-decode",
            $"正在转换微信表情… {wxgf.Count}/{wxgf.Count}",
            wxgf.Count,
            wxgf.Count));

        if (failed > 0)
        {
            warnings.Add($"有 {failed} 个微信表情转换失败");
        }
    }

    /// <summary>
    /// 起一个自身进程作为解码 worker：VoipEngine.dll 反复使用后可能影响调用方，
    /// 放在子进程里跑，即使崩掉也只损失这一次转换。
    /// </summary>
    private static async Task RunWxgfDecoderAsync(
        string sourceDirectory,
        string outputDirectory,
        IProgress<SyncProgress> reporter,
        CancellationToken cancellationToken)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            throw new InvalidOperationException("无法定位应用可执行文件，微信表情解码已中止");
        }

        var total = CountWxgfFiles(sourceDirectory);
        if (total == 0) return;

        var batches = new List<(int Skip, int Take)>();
        for (var skip = 0; skip < total; skip += DecoderBatchSize)
        {
            batches.Add((skip, Math.Min(DecoderBatchSize, total - skip)));
        }

        // 沿用旧脚本的并发口径：核数一半、最多 4 路。每一路都是独立进程，
        // 既吃满多核，又保证单个进程不会解太多而把解码器内部状态跑坏。
        var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, batches.Count);

        var completed = 0;
        var progressLock = new object();
        var failures = new List<Exception>();

        void ReportFileDone()
        {
            // 多路并行完成顺序不定，这里串行化，保证进度条单调递增不错位
            lock (progressLock)
            {
                var done = ++completed;
                reporter.Report(new SyncProgress(
                    "wechat-decode", $"正在转换微信表情… {done}/{total}", done, total));
            }
        }

        using var gate = new SemaphoreSlim(parallelism, parallelism);
        var running = batches.Select(async batch =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                await RunDecoderProcessAsync(
                    exe, sourceDirectory, outputDirectory, batch.Skip, batch.Take, ReportFileDone, cancellationToken);
            }
            catch (InvalidOperationException error)
            {
                // 某一路崩了不影响其他路：已转换的文件仍然有效
                lock (failures)
                {
                    failures.Add(error);
                }
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(running);

        if (failures.Count > 0 && !HasDecodedFiles(outputDirectory))
        {
            throw failures[0];
        }
    }

    private static int CountWxgfFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.wxgf").Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static bool HasDecodedFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory) && Directory.EnumerateFiles(directory).Any();
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task RunDecoderProcessAsync(
        string exe,
        string sourceDirectory,
        string outputDirectory,
        int skip,
        int take,
        Action onFileDone,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        startInfo.ArgumentList.Add("--wxam-decode");
        startInfo.ArgumentList.Add("--src");
        startInfo.ArgumentList.Add(sourceDirectory);
        startInfo.ArgumentList.Add("--out");
        startInfo.ArgumentList.Add(outputDirectory);
        startInfo.ArgumentList.Add("--skip");
        startInfo.ArgumentList.Add(skip.ToString());
        startInfo.ArgumentList.Add("--take");
        startInfo.ArgumentList.Add(take.ToString());

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        // stderr 逐行读：脚本每解码完一张就打一行 PROGRESS，实时转成进度，剩下的留作错误详情。
        var stderrTask = ReadDecoderStderrAsync(process.StandardError, onFileDone);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(true);
            }
            catch
            {
                // 进程可能已自行退出
            }

            if (cancellationToken.IsCancellationRequested) throw;
            throw new InvalidOperationException("转换微信表情超时");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        string? reportMessage = null;
        var reportOk = false;
        if (!string.IsNullOrEmpty(line))
        {
            try
            {
                using var report = JsonDocument.Parse(line);
                reportOk = report.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean();
                if (report.RootElement.TryGetProperty("message", out var message))
                {
                    reportMessage = message.GetString();
                }
            }
            catch (JsonException)
            {
                // 非 JSON 输出按失败处理
            }
        }

        if (process.ExitCode != 0 || !reportOk)
        {
            throw new InvalidOperationException(DescribeDecoderFailure(reportMessage, stderr, process.ExitCode));
        }
    }

    /// <summary>
    /// 原生解码器崩掉时 stderr 是 .NET 的崩溃堆栈，直接抛给用户没有意义；
    /// 这里换成能照着做的提示。
    /// </summary>
    private static string DescribeDecoderFailure(string? reportMessage, string stderr, int exitCode)
    {
        var crashed = stderr.Contains("Fatal error", StringComparison.Ordinal)
                      || stderr.Contains("0xC0000005", StringComparison.OrdinalIgnoreCase)
                      || stderr.Contains("AccessViolation", StringComparison.OrdinalIgnoreCase);

        if (crashed)
        {
            return "微信表情解码组件异常退出。通常是微信版本与解码接口不匹配，请把微信更新到最新版后重试；"
                   + "也可以先只导入微信的静态表情。";
        }

        if (!string.IsNullOrWhiteSpace(reportMessage)) return reportMessage;
        return stderr.Trim().Length > 0
            ? stderr.Trim()
            : $"微信表情解码进程退出（{exitCode}）";
    }

    /// <summary>逐行读解码器 stderr：PROGRESS 行转成进度回调，其余累积起来当作错误详情。</summary>
    private static async Task<string> ReadDecoderStderrAsync(StreamReader reader, Action onFileDone)
    {
        const string prefix = "PROGRESS ";
        var rest = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                onFileDone();
                continue;
            }

            rest.AppendLine(line);
        }

        return rest.ToString();
    }

    private static (HashSet<string> StarredIds, HashSet<string> StarredOrigins, int Removed) PruneWechat(
        LibraryStore library,
        List<string> warnings)
    {
        var items = library.Data.Items;
        var keptFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.Source == "wechat") continue;
            var file = Path.GetFileName(item.File);
            if (!string.IsNullOrEmpty(file)) keptFiles.Add(file);
        }

        var starredIds = new HashSet<string>();
        var starredOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removed = 0;
        for (var index = items.Count - 1; index >= 0; index--)
        {
            var item = items[index];
            if (item.Source != "wechat") continue;

            if (item.Starred)
            {
                starredIds.Add(item.Id);
                if (!string.IsNullOrWhiteSpace(item.Origin)) starredOrigins.Add(item.Origin);
            }
            removed++;

            var file = Path.GetFileName(item.File);
            if (string.IsNullOrEmpty(file) || keptFiles.Contains(file))
            {
                items.RemoveAt(index);
                continue;
            }

            try
            {
                File.Delete(Path.Combine(library.StickersDirectory, file));
            }
            catch (Exception error)
            {
                warnings.Add($"清理 {file} 失败：{error.Message}");
            }
            items.RemoveAt(index);
        }

        return (starredIds, starredOrigins, removed);
    }

    private static (byte[] Buffer, ImageInfo Info)? InspectImage(byte[]? body)
    {
        if (body == null) return null;
        var info = ImageInspector.Inspect(body);
        return info == null ? null : (body, info);
    }

    private static byte[]? ReadThumb(WeChatAccount account, string name, byte[] key)
    {
        var path = Path.Combine(account.EmoticonDirectory, "Thumb", name[..2], $"{name}.thumb");
        if (!File.Exists(path)) return null;
        var raw = ReadContainer(path);
        return raw == null ? null : WeChatCrypto.DecryptContainer(raw, key);
    }

    private static byte[]? ReadContainer(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > WeChatCrypto.MaxContainerBytes) return null;
            return File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }
    }

    private static List<StoreRow> ReadStoreRows(string plainDatabase, List<string> warnings)
    {
        var rows = new List<StoreRow>();
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = plainDatabase, Mode = SqliteOpenMode.ReadOnly,
            }.ToString());
            connection.Open();
            // Only use a known name column after verifying it exists in the package table.
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var schema = connection.CreateCommand())
            {
                schema.CommandText = "PRAGMA table_info(kStoreEmoticonPackageTable)";
                using var reader = schema.ExecuteReader();
                while (reader.Read()) columns.Add(reader.GetString(1));
            }
            var nameColumn = new[] { "package_name_", "product_name_", "name_", "title_" }
                .FirstOrDefault(columns.Contains);
            var nameSql = nameColumn == null ? "NULL" : $"p.\"{nameColumn}\"";
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT CAST(p.package_id_ AS TEXT), {nameSql}, CAST(f.md5_ AS TEXT),
                       CAST(f.emoticon_offset_ AS TEXT), CAST(f.emoticon_size_ AS TEXT)
                  FROM kStoreEmoticonPackageTable p
                  JOIN kStoreEmoticonFilesTable f ON f.package_id_ = p.package_id_
                 ORDER BY p.rowid, f.sort_order_, f.rowid
                """;
            using var data = command.ExecuteReader();
            while (data.Read())
            {
                var id = data.IsDBNull(0) ? "" : data.GetString(0);
                if (string.IsNullOrWhiteSpace(id))
                {
                    warnings.Add("微信套装缺少 ID，已跳过一项表情。");
                    continue;
                }
                var label = data.IsDBNull(1) ? null : Convert.ToString(data.GetValue(1));
                var name = string.IsNullOrWhiteSpace(label) ? $"微信套装 {id}" : label.Trim();
                var md5 = data.IsDBNull(2) ? "" : data.GetString(2);
                var offset = !data.IsDBNull(3) && long.TryParse(data.GetString(3), out var off) ? off : -1;
                var size = !data.IsDBNull(4) && long.TryParse(data.GetString(4), out var len) ? len : -1;
                rows.Add(new StoreRow(id, name, md5, offset, size));
            }
        }
        catch (SqliteException)
        {
            warnings.Add("无法读取微信商店套装表，收藏表情仍可导入。");
        }
        return rows;
    }

    private static List<DbRow> ReadFavorites(string plainDatabase)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = plainDatabase,
            Mode = SqliteOpenMode.ReadOnly,
        };

        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT n.md5 AS md5, n.caption AS caption
                  FROM kFavEmoticonOrderTable f
                  JOIN kNonStoreEmoticonTable n ON n.md5 = f.md5
                 ORDER BY f.rowid
                """;
            return ReadRows(command);
        }
        catch (SqliteException)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT md5, caption FROM kNonStoreEmoticonTable";
            return ReadRows(command);
        }
    }

    private static List<DbRow> ReadRows(SqliteCommand command)
    {
        var rows = new List<DbRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var md5 = reader.IsDBNull(0) ? "" : reader.GetString(0);
            var caption = reader.IsDBNull(1) ? null : reader.GetString(1);
            rows.Add(new DbRow(md5, caption));
        }
        return rows;
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex Md5NamePattern();
}
