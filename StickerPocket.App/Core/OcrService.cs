using System.Text;
using Sdcb.SimdPaddleOCR;
using Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace StickerPocket.Core;

public sealed record OcrReadResult(string Text, int LineCount, bool Decoded);

public sealed class OcrService : IDisposable
{
    private const int MaxSide = 1600;
    private const int MaxTextLength = 400;

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private PaddleOcrAll? _ocr;

    public bool IsLoaded => _ocr != null;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_ocr != null) return;

        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_ocr != null) return;
            var options = new PaddleOcrOptions
            {
                UseDirectionClassification = true,
                DetIntraOpThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8),
                LineWorkerCount = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            };
            _ocr = await Task.Run(
                async () => await PaddleOcrAll.LoadAsync(ChineseV6TinyModels.Default, options, cancellationToken),
                cancellationToken);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task<OcrReadResult> RecognizeAsync(byte[] imageBytes, CancellationToken cancellationToken = default)
    {
        await LoadAsync(cancellationToken);
        var ocr = _ocr ?? throw new InvalidOperationException("OCR 模型尚未就绪");

        var image = await DecodeToBgrAsync(imageBytes);
        if (image == null) return new OcrReadResult("", 0, false);

        await _runGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = ocr.Run(image.Value.Bgr, image.Value.Width, image.Value.Height);
                var text = CollectText(result);
                return new OcrReadResult(text, result.Lines?.Length ?? 0, true);
            }, cancellationToken);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private static string CollectText(PaddleOcrResult result)
    {
        if (result.Lines == null || result.Lines.Length == 0) return "";

        var builder = new StringBuilder();
        foreach (var line in result.Lines)
        {
            if (line.RecognitionScore < 0.4f) continue;
            var text = CollapseWhitespace(line.Text);
            if (text.Length == 0) continue;
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(text);
            if (builder.Length >= MaxTextLength) break;
        }

        var combined = builder.ToString();
        return combined.Length <= MaxTextLength ? combined : combined[..MaxTextLength].TrimEnd();
    }

    private static string CollapseWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    private static async Task<(byte[] Bgr, int Width, int Height)?> DecodeToBgrAsync(byte[] bytes)
    {
        try
        {
            using var ras = new InMemoryRandomAccessStream();
            var writer = new DataWriter(ras);
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
            writer.Dispose();
            ras.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ras);
            var width = (int)decoder.PixelWidth;
            var height = (int)decoder.PixelHeight;
            if (width <= 0 || height <= 0) return null;

            var transform = new BitmapTransform();
            var scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
            var outWidth = width;
            var outHeight = height;
            if (scale < 1.0)
            {
                outWidth = Math.Max(1, (int)Math.Round(width * scale));
                outHeight = Math.Max(1, (int)Math.Round(height * scale));
                transform.ScaledWidth = (uint)outWidth;
                transform.ScaledHeight = (uint)outHeight;
                transform.InterpolationMode = BitmapInterpolationMode.Fant;
            }

            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            var bgra = data.DetachPixelData();

            var bgr = new byte[outWidth * outHeight * 3];
            for (var y = 0; y < outHeight; y++)
            {
                var sourceRow = y * outWidth * 4;
                var targetRow = y * outWidth * 3;
                for (var x = 0; x < outWidth; x++)
                {
                    var s = sourceRow + x * 4;
                    var t = targetRow + x * 3;
                    var alpha = bgra[s + 3];
                    if (alpha == 255)
                    {
                        bgr[t] = bgra[s];
                        bgr[t + 1] = bgra[s + 1];
                        bgr[t + 2] = bgra[s + 2];
                    }
                    else
                    {
                        var inverse = 255 - alpha;
                        bgr[t] = (byte)((bgra[s] * alpha + 255 * inverse) / 255);
                        bgr[t + 1] = (byte)((bgra[s + 1] * alpha + 255 * inverse) / 255);
                        bgr[t + 2] = (byte)((bgra[s + 2] * alpha + 255 * inverse) / 255);
                    }
                }
            }

            return (bgr, outWidth, outHeight);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _ocr?.Dispose();
        _ocr = null;
        _loadGate.Dispose();
        _runGate.Dispose();
    }
}
