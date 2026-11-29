using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace StickerPocket.Core;

public sealed record TagReadResult(IReadOnlyList<string> Tags, bool Decoded);

public sealed class ImageTagService : IDisposable
{
    private const int InputSize = 256;
    private const int MaxDecodeSide = 512;
    private const int EmbeddingSize = 512;
    private const float LogitScale = 100f;

    private static readonly string[] ColorNames =
    {
        "红色", "橙色", "黄色", "绿色", "青色", "蓝色", "紫色", "粉色", "棕色",
    };

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private InferenceSession? _session;
    private string _inputName = "pixel_values";
    private string[] _labels = Array.Empty<string>();
    private float[] _embeddings = Array.Empty<float>();

    public ImageTagService(string? modelDirectory = null)
    {
        ModelDirectory = modelDirectory ?? Path.Combine(AppContext.BaseDirectory, "Models", "tagging");
    }

    public string ModelDirectory { get; }

    public bool IsLoaded => _session != null;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_session != null) return;

        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_session != null) return;

            var labels = JsonSerializer.Deserialize<string[]>(
                             await File.ReadAllTextAsync(Path.Combine(ModelDirectory, "tag_labels.json"), cancellationToken))
                         ?? throw new InvalidDataException("标签名称文件无效");
            var embeddingBytes = await File.ReadAllBytesAsync(
                Path.Combine(ModelDirectory, "tag_embeddings.bin"), cancellationToken);
            if (embeddingBytes.Length != labels.Length * EmbeddingSize * sizeof(float))
            {
                throw new InvalidDataException("标签向量文件大小不匹配");
            }

            var embeddings = new float[labels.Length * EmbeddingSize];
            System.Buffer.BlockCopy(embeddingBytes, 0, embeddings, 0, embeddingBytes.Length);

            var options = new SessionOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
                InterOpNumThreads = 1,
            };
            var session = await Task.Run(
                () => new InferenceSession(Path.Combine(ModelDirectory, "vision.onnx"), options),
                cancellationToken);

            _labels = labels;
            _embeddings = embeddings;
            _inputName = session.InputMetadata.Keys.First();
            _session = session;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task<TagReadResult> RecognizeAsync(byte[] imageBytes, CancellationToken cancellationToken = default)
    {
        await LoadAsync(cancellationToken);
        var session = _session ?? throw new InvalidOperationException("标签模型尚未就绪");

        var image = await DecodeAsync(imageBytes);
        if (image == null) return new TagReadResult(Array.Empty<string>(), false);

        var tensor = MakeInputTensor(image.Value);

        await _runGate.WaitAsync(cancellationToken);
        try
        {
            var raw = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return session
                    .Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) })
                    .First()
                    .AsEnumerable<float>()
                    .ToArray();
            }, cancellationToken);

            var tags = PickModelTags(Normalize(raw));
            foreach (var color in DetectColors(image.Value))
            {
                if (!tags.Contains(color)) tags.Add(color);
            }

            return new TagReadResult(tags, true);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private List<string> PickModelTags(float[] imageEmbedding)
    {
        var scores = new float[_labels.Length];
        for (var label = 0; label < _labels.Length; label++)
        {
            var dot = 0f;
            var offset = label * EmbeddingSize;
            for (var i = 0; i < EmbeddingSize; i++)
            {
                dot += imageEmbedding[i] * _embeddings[offset + i];
            }
            scores[label] = dot;
        }

        var max = scores.Max();
        var weights = new float[scores.Length];
        var sum = 0f;
        for (var i = 0; i < scores.Length; i++)
        {
            weights[i] = MathF.Exp(LogitScale * (scores[i] - max));
            sum += weights[i];
        }

        var ranked = scores
            .Select((score, index) => (Index: index, Probability: weights[index] / sum))
            .OrderByDescending((entry) => entry.Probability)
            .Take(8);

        var tags = new List<string>();
        foreach (var entry in ranked)
        {
            var threshold = tags.Count == 0 ? 0.12f : 0.10f;
            if (entry.Probability < threshold) break;
            tags.Add(_labels[entry.Index]);
            if (tags.Count >= 3) break;
        }
        return tags;
    }

    private static List<string> DetectColors((byte[] Rgb, int Width, int Height) image)
    {
        var (rgb, width, height) = image;
        var step = Math.Max(1, Math.Max(width, height) / 128);
        var colorBins = new int[ColorNames.Length];
        int white = 0, black = 0, gray = 0, total = 0;

        for (var y = step / 2; y < height; y += step)
        {
            for (var x = step / 2; x < width; x += step)
            {
                var offset = (y * width + x) * 3;
                var r = rgb[offset] / 255f;
                var g = rgb[offset + 1] / 255f;
                var b = rgb[offset + 2] / 255f;
                var max = MathF.Max(r, MathF.Max(g, b));
                var min = MathF.Min(r, MathF.Min(g, b));
                var delta = max - min;
                var saturation = max <= 1e-6f ? 0 : delta / max;

                total++;
                if (saturation < 0.15f || delta < 0.08f)
                {
                    if (max >= 0.82f) white++;
                    else if (max <= 0.2f) black++;
                    else gray++;
                    continue;
                }

                if (max <= 0.12f)
                {
                    black++;
                    continue;
                }

                var hue = max == r
                    ? 60f * (((g - b) / delta) % 6f)
                    : max == g
                        ? 60f * (((b - r) / delta) + 2f)
                        : 60f * (((r - g) / delta) + 4f);
                if (hue < 0) hue += 360f;

                var bin = hue switch
                {
                    < 15f => 0,
                    < 40f => 1,
                    < 70f => 2,
                    < 160f => 3,
                    < 195f => 4,
                    < 255f => 5,
                    < 300f => 6,
                    < 345f => 7,
                    _ => 0,
                };

                if (hue is >= 15f and < 50f && max <= 0.72f && saturation >= 0.25f)
                {
                    bin = 8;
                }

                colorBins[bin]++;
            }
        }

        var tags = new List<string>();
        var minimum = Math.Max(3, (int)(total * 0.05));
        foreach (var (count, index) in colorBins.Select((count, index) => (count, index)).OrderByDescending((entry) => entry.count))
        {
            if (count < minimum) break;
            tags.Add(ColorNames[index]);
            if (tags.Count >= 2) break;
        }

        if (tags.Count == 0)
        {
            if (white >= total * 0.4) tags.Add("白色");
            else if (gray >= total * 0.4) tags.Add("灰色");
            else if (black >= total * 0.4) tags.Add("黑色");
        }

        return tags;
    }

    private static async Task<(byte[] Rgb, int Width, int Height)?> DecodeAsync(byte[] bytes)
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

            var scale = Math.Min(1.0, (double)MaxDecodeSide / Math.Max(width, height));
            var decodedWidth = Math.Max(1, (int)Math.Round(width * scale));
            var decodedHeight = Math.Max(1, (int)Math.Round(height * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)decodedWidth,
                ScaledHeight = (uint)decodedHeight,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            var bgra = data.DetachPixelData();

            var rgb = new byte[decodedWidth * decodedHeight * 3];
            for (var i = 0; i < decodedWidth * decodedHeight; i++)
            {
                var source = i * 4;
                var target = i * 3;
                var alpha = bgra[source + 3];
                var inverse = 255 - alpha;
                rgb[target] = (byte)((bgra[source + 2] * alpha + 255 * inverse) / 255);
                rgb[target + 1] = (byte)((bgra[source + 1] * alpha + 255 * inverse) / 255);
                rgb[target + 2] = (byte)((bgra[source] * alpha + 255 * inverse) / 255);
            }

            return (rgb, decodedWidth, decodedHeight);
        }
        catch
        {
            return null;
        }
    }

    private static DenseTensor<float> MakeInputTensor((byte[] Rgb, int Width, int Height) image)
    {
        var (rgb, width, height) = image;
        var scale = (float)InputSize / Math.Min(width, height);
        var resizedWidth = MathF.Round(width * scale);
        var resizedHeight = MathF.Round(height * scale);
        var offsetX = (resizedWidth - InputSize) / 2f;
        var offsetY = (resizedHeight - InputSize) / 2f;

        var tensor = new DenseTensor<float>(new[] { 1, 3, InputSize, InputSize });
        for (var y = 0; y < InputSize; y++)
        {
            for (var x = 0; x < InputSize; x++)
            {
                var u = (x + 0.5f + offsetX) / scale - 0.5f;
                var v = (y + 0.5f + offsetY) / scale - 0.5f;
                tensor[0, 0, y, x] = Sample(rgb, width, height, u, v, 0) / 255f;
                tensor[0, 1, y, x] = Sample(rgb, width, height, u, v, 1) / 255f;
                tensor[0, 2, y, x] = Sample(rgb, width, height, u, v, 2) / 255f;
            }
        }
        return tensor;
    }

    private static float Sample(byte[] rgb, int width, int height, float x, float y, int channel)
    {
        var x0 = (int)MathF.Floor(x);
        var y0 = (int)MathF.Floor(y);
        var fx = x - x0;
        var fy = y - y0;
        var x1 = Math.Clamp(x0 + 1, 0, width - 1);
        var y1 = Math.Clamp(y0 + 1, 0, height - 1);
        x0 = Math.Clamp(x0, 0, width - 1);
        y0 = Math.Clamp(y0, 0, height - 1);

        var c00 = rgb[(y0 * width + x0) * 3 + channel];
        var c10 = rgb[(y0 * width + x1) * 3 + channel];
        var c01 = rgb[(y1 * width + x0) * 3 + channel];
        var c11 = rgb[(y1 * width + x1) * 3 + channel];
        var top = c00 + (c10 - c00) * fx;
        var bottom = c01 + (c11 - c01) * fx;
        return top + (bottom - top) * fy;
    }

    private static float[] Normalize(float[] vector)
    {
        var norm = MathF.Sqrt(vector.Sum((value) => value * value));
        if (norm <= 1e-8f) return vector;
        for (var i = 0; i < vector.Length; i++) vector[i] /= norm;
        return vector;
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _loadGate.Dispose();
        _runGate.Dispose();
    }
}
