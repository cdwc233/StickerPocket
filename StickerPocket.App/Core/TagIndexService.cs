namespace StickerPocket.Core;

public sealed record TagProgress(int Processed, int Total, int WithTags, int Failed);

public sealed record TagIndexResult(int Processed, int WithTags, int Failed);

public sealed class TagIndexService
{
    private readonly LibraryStore _store;
    private readonly ImageTagService _tagger;

    public TagIndexService(LibraryStore store, ImageTagService tagger)
    {
        _store = store;
        _tagger = tagger;
    }

    public async Task<TagIndexResult> RunAsync(bool force, IProgress<TagProgress>? progress, CancellationToken cancellationToken)
    {
        // 手动编辑过的标签不参与批量覆盖
        var targets = _store.Data.Items
            .Where((item) => !item.TagsEdited
                             && (force || !item.Tagged)
                             && !string.IsNullOrEmpty(item.FilePath)
                             && File.Exists(item.FilePath))
            .ToList();

        var processed = 0;
        var withTags = 0;
        var failed = 0;

        try
        {
            foreach (var item in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var bytes = await File.ReadAllBytesAsync(item.FilePath, cancellationToken);
                    var read = await _tagger.RecognizeAsync(bytes, cancellationToken);
                    item.Tags = read.Tags.ToList();
                    item.Tagged = true;
                    if (item.Tags.Count > 0) withTags++;
                    if (!read.Decoded) failed++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    item.Tags = new List<string>();
                    item.Tagged = true;
                    failed++;
                }

                processed++;
                if (processed % 10 == 0)
                {
                    await _store.SaveAsync();
                }
                progress?.Report(new TagProgress(processed, targets.Count, withTags, failed));
            }
        }
        finally
        {
            if (processed > 0)
            {
                await _store.SaveAsync();
            }
        }

        return new TagIndexResult(processed, withTags, failed);
    }
}
