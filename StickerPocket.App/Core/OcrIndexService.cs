namespace StickerPocket.Core;

public sealed record OcrProgress(int Processed, int Total, int WithText, int Failed);

public sealed record OcrIndexResult(int Processed, int WithText, int Failed);

public sealed class OcrIndexService
{
    private readonly LibraryStore _store;
    private readonly OcrService _ocr;

    public OcrIndexService(LibraryStore store, OcrService ocr)
    {
        _store = store;
        _ocr = ocr;
    }

    public async Task<OcrIndexResult> RunAsync(bool force, IProgress<OcrProgress>? progress, CancellationToken cancellationToken)
    {
        // 手动编辑过的识别文字不参与批量覆盖
        var targets = _store.Data.Items
            .Where((item) => !item.OcrEdited
                             && (force || !item.OcrIndexed)
                             && !string.IsNullOrEmpty(item.FilePath)
                             && File.Exists(item.FilePath))
            .ToList();

        var processed = 0;
        var withText = 0;
        var failed = 0;

        try
        {
            foreach (var item in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var bytes = await File.ReadAllBytesAsync(item.FilePath, cancellationToken);
                    var read = await _ocr.RecognizeAsync(bytes, cancellationToken);
                    item.OcrText = read.Text;
                    item.OcrIndexed = true;
                    if (read.Text.Length > 0) withText++;
                    if (!read.Decoded) failed++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    item.OcrText = "";
                    item.OcrIndexed = true;
                    failed++;
                }

                processed++;
                if (processed % 10 == 0)
                {
                    await _store.SaveAsync();
                }
                progress?.Report(new OcrProgress(processed, targets.Count, withText, failed));
            }
        }
        finally
        {
            if (processed > 0)
            {
                await _store.SaveAsync();
            }
        }

        return new OcrIndexResult(processed, withText, failed);
    }
}
