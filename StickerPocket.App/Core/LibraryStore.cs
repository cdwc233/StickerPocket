using System.Text.Json;

namespace StickerPocket.Core;

public sealed class LibraryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public LibraryStore(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        StickersDirectory = Path.Combine(dataDirectory, "stickers");
        LibraryFile = Path.Combine(dataDirectory, "library.json");
    }

    public string DataDirectory { get; }
    public string StickersDirectory { get; }
    public string LibraryFile { get; }
    public LibraryData Data { get; private set; } = new();
    public string? LoadWarning { get; private set; }

    public async Task<LibraryData> LoadAsync()
    {
        Directory.CreateDirectory(StickersDirectory);
        LoadWarning = null;

        if (!File.Exists(LibraryFile))
        {
            Data = new LibraryData();
            return Data;
        }

        try
        {
            await using var stream = File.OpenRead(LibraryFile);
            Data = await JsonSerializer.DeserializeAsync<LibraryData>(stream, JsonOptions) ?? new LibraryData();
            Data.Items ??= new List<LibraryItem>();
        }
        catch (Exception error)
        {
            Data = new LibraryData();
            LoadWarning = $"读取 library.json 失败，已使用空库：{error.Message}";
        }

        foreach (var item in Data.Items)
        {
            item.FilePath = StickerPath(item) ?? "";
        }

        return Data;
    }

    public async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            Data.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(Data);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task WriteAsync(LibraryData data)
    {
        var temp = LibraryFile + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, data, JsonOptions);
        }
        File.Move(temp, LibraryFile, true);
    }

    public async Task<int> AddFromCacheAsync(LibraryStore cache, IReadOnlySet<string> selected)
    {
        await _saveGate.WaitAsync();
        var created = new List<string>();
        try
        {
            var known = Data.Items.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<LibraryItem>();
            foreach (var item in cache.Data.Items)
            {
                if (!selected.Contains(item.Id) || !known.Add(item.Id)) continue;
                var source = cache.StickerPath(item) ?? throw new InvalidDataException("候选图片路径无效");
                var target = StickerPath(item) ?? throw new InvalidDataException("入库图片路径无效");
                if (!File.Exists(target))
                {
                    var temp = target + $".{Guid.NewGuid():N}.tmp";
                    created.Add(temp);
                    await using (var input = File.OpenRead(source))
                    await using (var output = File.Create(temp))
                    {
                        await input.CopyToAsync(output);
                    }
                    File.Move(temp, target);
                    created.Add(target);
                }

                var copy = JsonSerializer.Deserialize<LibraryItem>(JsonSerializer.SerializeToUtf8Bytes(item, JsonOptions), JsonOptions)!;
                copy.FilePath = target;
                copy.AddedAt = DateTimeOffset.UtcNow;
                added.Add(copy);
            }

            if (added.Count == 0) return 0;
            var next = new LibraryData
            {
                Version = Data.Version,
                UpdatedAt = DateTimeOffset.UtcNow,
                Items = added.Concat(Data.Items).ToList(),
            };
            await WriteAsync(next);
            Data = next;
            return added.Count;
        }
        catch
        {
            foreach (var path in created)
            {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public LibraryItem? Get(string id)
    {
        return Data.Items.Find((item) => item.Id == id);
    }

    public async Task<bool?> ToggleStarAsync(string id)
    {
        var item = Get(id);
        if (item == null) return null;
        item.Starred = !item.Starred;
        await SaveAsync();
        return item.Starred;
    }

    public async Task<int> DeleteAsync(IEnumerable<string> ids, List<string>? warnings = null)
    {
        var targets = new HashSet<string>(ids, StringComparer.Ordinal);
        if (targets.Count == 0) return 0;

        var removed = 0;
        for (var index = Data.Items.Count - 1; index >= 0; index--)
        {
            var item = Data.Items[index];
            if (!targets.Contains(item.Id)) continue;

            var path = StickerPath(item);
            if (path != null)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception error)
                {
                    warnings?.Add($"删除 {Path.GetFileName(path)} 失败：{error.Message}");
                }
            }

            Data.Items.RemoveAt(index);
            removed++;
        }

        if (removed > 0)
        {
            await SaveAsync();
        }

        return removed;
    }

    public string? StickerPath(LibraryItem item)
    {
        var name = Path.GetFileName(item.File);
        if (string.IsNullOrEmpty(name)) return null;
        var full = Path.Combine(StickersDirectory, name);
        return full.StartsWith(StickersDirectory, StringComparison.OrdinalIgnoreCase) ? full : null;
    }
}
