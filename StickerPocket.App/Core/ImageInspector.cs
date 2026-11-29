using System.Text;

namespace StickerPocket.Core;

public sealed record ImageInfo(string Mime, int Width, int Height);

public sealed record DecodedImage(byte[] Buffer, string Mime, int Width, int Height, string Variant);

public static class ImageInspector
{
    private const int QqHeaderBytes = 24;
    private const long MaxGifFramePixels = 4096L * 4096L;
    private const int MaxGifFrameAttempts = 64;

    public static string? SniffMime(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length >= 3 && buffer[0] == 0xFF && buffer[1] == 0xD8 && buffer[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (buffer.Length >= 8
            && buffer[0] == 0x89 && buffer[1] == 0x50 && buffer[2] == 0x4E && buffer[3] == 0x47
            && buffer[4] == 0x0D && buffer[5] == 0x0A && buffer[6] == 0x1A && buffer[7] == 0x0A)
        {
            return "image/png";
        }

        if (buffer.Length >= 6)
        {
            var signature = Encoding.ASCII.GetString(buffer[..6]);
            if (signature is "GIF87a" or "GIF89a") return "image/gif";
        }

        if (buffer.Length >= 12
            && Encoding.ASCII.GetString(buffer[..4]) == "RIFF"
            && Encoding.ASCII.GetString(buffer.Slice(8, 4)) == "WEBP")
        {
            return "image/webp";
        }

        return null;
    }

    public static ImageInfo? Inspect(byte[] buffer)
    {
        var mime = SniffMime(buffer);
        if (mime == null) return null;

        if (mime == "image/gif" && !GifFirstFrameDecodes(buffer)) return null;

        var dimensions = ReadDimensions(buffer, mime);
        if (dimensions == null) return null;

        var (width, height) = dimensions.Value;
        if (width < 16 || height < 16 || width > 4096 || height > 4096) return null;

        return new ImageInfo(mime, width, height);
    }

    public static DecodedImage? DecodeQqImage(byte[] source)
    {
        var plain = Inspect(source);
        if (plain != null)
        {
            return new DecodedImage(source, plain.Mime, plain.Width, plain.Height, "plain");
        }

        var header = (byte[])source.Clone();
        ToggleOddLowBits(header, Math.Min(QqHeaderBytes, header.Length));
        var headerInfo = Inspect(header);
        if (headerInfo != null)
        {
            return new DecodedImage(header, headerInfo.Mime, headerInfo.Width, headerInfo.Height, "header");
        }

        var full = (byte[])source.Clone();
        ToggleOddLowBits(full, full.Length);
        var fullInfo = Inspect(full);
        if (fullInfo != null)
        {
            return new DecodedImage(full, fullInfo.Mime, fullInfo.Width, fullInfo.Height, "full");
        }

        return null;
    }

    public static string? ExtensionForMime(string mime)
    {
        return mime switch
        {
            "image/gif" => "gif",
            "image/jpeg" => "jpg",
            "image/png" => "png",
            "image/webp" => "webp",
            _ => null,
        };
    }

    private static (int Width, int Height)? ReadDimensions(byte[] buffer, string mime)
    {
        return mime switch
        {
            "image/gif" => GifDimensions(buffer),
            "image/jpeg" => JpegDimensions(buffer),
            "image/png" => PngDimensions(buffer),
            "image/webp" => WebpDimensions(buffer),
            _ => null,
        };
    }

    private static (int Width, int Height)? GifDimensions(byte[] buffer)
    {
        if (buffer.Length < 10) return null;
        return (buffer[6] | (buffer[7] << 8), buffer[8] | (buffer[9] << 8));
    }

    private static (int Width, int Height)? JpegDimensions(byte[] buffer)
    {
        var offset = 2;
        while (offset + 4 <= buffer.Length)
        {
            if (buffer[offset] != 0xFF)
            {
                offset++;
                continue;
            }

            var marker = buffer[offset + 1];
            if (marker is 0xD8 or 0xD9)
            {
                offset += 2;
                continue;
            }

            if (marker == 0xDA) break;

            var length = (buffer[offset + 2] << 8) | buffer[offset + 3];
            if (length < 2) return null;

            var isSof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isSof)
            {
                if (offset + 9 > buffer.Length) return null;
                var height = (buffer[offset + 5] << 8) | buffer[offset + 6];
                var width = (buffer[offset + 7] << 8) | buffer[offset + 8];
                return (width, height);
            }

            offset += 2 + length;
        }

        return null;
    }

    private static (int Width, int Height)? PngDimensions(byte[] buffer)
    {
        if (buffer.Length < 24) return null;
        var width = (buffer[16] << 24) | (buffer[17] << 16) | (buffer[18] << 8) | buffer[19];
        var height = (buffer[20] << 24) | (buffer[21] << 16) | (buffer[22] << 8) | buffer[23];
        return (width, height);
    }

    private static (int Width, int Height)? WebpDimensions(byte[] buffer)
    {
        if (buffer.Length < 30) return null;
        var chunk = Encoding.ASCII.GetString(buffer, 12, 4);

        if (chunk == "VP8X")
        {
            var width = 1 + (buffer[24] | (buffer[25] << 8) | (buffer[26] << 16));
            var height = 1 + (buffer[27] | (buffer[28] << 8) | (buffer[29] << 16));
            return (width, height);
        }

        if (chunk == "VP8L")
        {
            var bits = buffer[21] | (buffer[22] << 8) | (buffer[23] << 16) | (buffer[24] << 24);
            return ((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1);
        }

        if (chunk == "VP8 ")
        {
            var start = FindSequence(buffer, new byte[] { 0x9D, 0x01, 0x2A }, 20);
            if (start < 0 || start + 7 > buffer.Length) return null;
            var width = (buffer[start + 3] | (buffer[start + 4] << 8)) & 0x3FFF;
            var height = (buffer[start + 5] | (buffer[start + 6] << 8)) & 0x3FFF;
            return (width, height);
        }

        return null;
    }

    private static int FindSequence(byte[] buffer, byte[] needle, int start)
    {
        for (var index = start; index <= buffer.Length - needle.Length; index++)
        {
            var match = true;
            for (var offset = 0; offset < needle.Length; offset++)
            {
                if (buffer[index + offset] == needle[offset]) continue;
                match = false;
                break;
            }
            if (match) return index;
        }
        return -1;
    }

    private static bool GifFirstFrameDecodes(byte[] buffer)
    {
        if (SniffMime(buffer) != "image/gif" || buffer.Length < 14) return false;

        var flags = buffer[10];
        var offset = 13;
        if ((flags & 0x80) != 0)
        {
            offset += 3 * (1 << ((flags & 0x07) + 1));
        }
        if (offset >= buffer.Length) return false;

        var bodyStart = offset;
        while (offset < buffer.Length)
        {
            var marker = buffer[offset];
            if (marker == 0x3B) break;

            if (marker == 0x21)
            {
                if (offset + 2 > buffer.Length) break;
                var next = SkipSubBlocks(buffer, offset + 2);
                if (next < 0) break;
                offset = next;
                continue;
            }

            if (marker == 0x2C)
            {
                return ParseGifFrameAt(buffer, offset) != null;
            }

            break;
        }

        return ScanForGifFrame(buffer, bodyStart) != null;
    }

    private static int SkipSubBlocks(byte[] buffer, int start)
    {
        var offset = start;
        while (offset < buffer.Length)
        {
            var size = buffer[offset++];
            if (size == 0) return offset;
            offset += size;
        }
        return -1;
    }

    private static (byte[] Data, int Offset)? ReadSubBlocks(byte[] buffer, int start)
    {
        var data = new List<byte>();
        var offset = start;
        while (offset < buffer.Length)
        {
            var size = buffer[offset++];
            if (size == 0)
            {
                return (data.ToArray(), offset);
            }
            if (offset + size > buffer.Length) return null;
            for (var index = 0; index < size; index++)
            {
                data.Add(buffer[offset + index]);
            }
            offset += size;
        }
        return null;
    }

    private static bool LzwFrameDecodes(byte[] data, int minCodeSize, long expectedPixels)
    {
        var clearCode = 1 << minCodeSize;
        var endCode = clearCode + 1;
        var codeSize = minCodeSize + 1;
        var dictionary = new List<byte[]?>();
        byte[]? previous = null;
        long bitOffset = 0;
        long pixels = 0;

        void Reset()
        {
            dictionary.Clear();
            for (var index = 0; index < clearCode; index++)
            {
                dictionary.Add(new[] { (byte)index });
            }
            dictionary.Add(null);
            dictionary.Add(null);
            codeSize = minCodeSize + 1;
            previous = null;
        }

        Reset();

        while (bitOffset + codeSize <= data.Length * 8L)
        {
            var code = 0;
            for (var bit = 0; bit < codeSize; bit++)
            {
                var value = data[(int)(bitOffset >> 3)];
                code |= ((value >> (int)(bitOffset & 7)) & 1) << bit;
                bitOffset++;
            }

            if (code == clearCode)
            {
                Reset();
                continue;
            }

            if (code == endCode)
            {
                return pixels == expectedPixels;
            }

            byte[] entry;
            if (code < dictionary.Count && dictionary[code] != null)
            {
                entry = dictionary[code]!;
            }
            else if (code == dictionary.Count && previous != null)
            {
                entry = new byte[previous.Length + 1];
                previous.CopyTo(entry, 0);
                entry[^1] = previous[0];
            }
            else
            {
                return false;
            }

            pixels += entry.Length;
            if (pixels > expectedPixels) return false;

            if (previous != null && dictionary.Count < 4096)
            {
                var next = new byte[previous.Length + 1];
                previous.CopyTo(next, 0);
                next[^1] = entry[0];
                dictionary.Add(next);
                if (dictionary.Count == 1 << codeSize && codeSize < 12)
                {
                    codeSize++;
                }
            }

            previous = entry;
        }

        return pixels == expectedPixels;
    }

    private static (int Width, int Height)? ParseGifFrameAt(byte[] buffer, int offset)
    {
        if (offset + 11 > buffer.Length) return null;

        var width = buffer[offset + 5] | (buffer[offset + 6] << 8);
        var height = buffer[offset + 7] | (buffer[offset + 8] << 8);
        long expectedPixels = (long)width * height;
        if (expectedPixels < 1 || expectedPixels > MaxGifFramePixels) return null;

        var imageFlags = buffer[offset + 9];
        var dataOffset = offset + 10;
        if ((imageFlags & 0x80) != 0)
        {
            dataOffset += 3 * (1 << ((imageFlags & 0x07) + 1));
        }
        if (dataOffset >= buffer.Length) return null;

        var minCodeSize = buffer[dataOffset++];
        if (minCodeSize is < 2 or > 8) return null;

        var blocks = ReadSubBlocks(buffer, dataOffset);
        if (blocks == null || blocks.Value.Data.Length == 0) return null;
        if (!LzwFrameDecodes(blocks.Value.Data, minCodeSize, expectedPixels)) return null;

        return (width, height);
    }

    private static (int Width, int Height)? ScanForGifFrame(byte[] buffer, int start)
    {
        var offset = start;
        for (var attempt = 0; attempt < MaxGifFrameAttempts; attempt++)
        {
            var found = Array.IndexOf(buffer, (byte)0x2C, offset);
            if (found < 0 || found + 11 > buffer.Length) return null;

            var frame = ParseGifFrameAt(buffer, found);
            if (frame != null) return frame;

            offset = found + 1;
        }
        return null;
    }

    private static void ToggleOddLowBits(byte[] buffer, int limit)
    {
        var end = Math.Min(limit, buffer.Length);
        for (var index = 1; index < end; index += 2)
        {
            buffer[index] ^= 1;
        }
    }
}
