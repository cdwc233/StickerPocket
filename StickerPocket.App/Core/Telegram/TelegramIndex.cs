using System.Buffers.Binary;

namespace StickerPocket.Core.Telegram;

/// <summary>贴纸集合中的一个文档（静态 WebP / TGS / WebM）。</summary>
internal sealed record TelegramDocument(
    ulong Id,
    int Dc,
    string Mime,
    uint Size,
    int Position,
    string Extension,
    (ulong Key, ulong Id)? ThumbnailKey);

/// <summary>一个已安装的贴纸包，按 Telegram 记录的顺序排列。</summary>
internal sealed record TelegramPack(
    ulong Id,
    string Title,
    IReadOnlyList<TelegramDocument> Documents,
    int Total);

/// <summary>cache binlog 中的一条记录定位信息。</summary>
internal sealed record TelegramCacheEntry(byte[] Place, uint Size, uint Checksum);

/// <summary>
/// Telegram Desktop 的账号 map、贴纸索引与 cache binlog 解析。
/// 格式依据 storage/serialize_document.cpp 与 lib_storage 的 cache 记录。
/// </summary>
internal static class TelegramIndex
{
    public const int MaxPacks = 1000;
    public const int MaxDocuments = 100_000;

    private static readonly Dictionary<string, string> StickerExtensions = new(StringComparer.Ordinal)
    {
        ["image/webp"] = ".webp",
        ["application/x-tgsticker"] = ".tgs",
        ["video/webm"] = ".webm",
    };

    /// <summary>
    /// 从账号 map 中只取出「已安装贴纸包」指针（tag 11 / 0x10），其余字段按已知长度跳过。
    /// </summary>
    public static ulong ReadInstalledStickersKey(ReadOnlySpan<byte> payload)
    {
        var reader = new BigEndianReader(payload.ToArray());
        var singleKeys = new HashSet<uint>
        {
            4, 7, 8, 9, 10, 11, 12, 13, 14, 15, 17, 18, 19, 20,
            24, 26, 27, 28, 30, 31, 32,
        };

        ulong installed = 0;
        while (reader.Remaining > 0)
        {
            var tag = reader.ReadUInt32();
            if (singleKeys.Contains(tag))
            {
                var value = reader.ReadUInt64();
                if (tag == 11) installed = value;
            }
            else
            {
                switch (tag)
                {
                    case 0x10:
                        installed = reader.ReadUInt64();
                        reader.Take(24);
                        break;
                    case 0x16:
                    case 0x17:
                        reader.Take(24);
                        break;
                    case 1:
                    case 2:
                    case 0x1D:
                        reader.Take(reader.ReadCount(MaxDocuments) * 16);
                        break;
                    case 3:
                    case 5:
                    case 6:
                        reader.Take(reader.ReadCount(MaxDocuments) * 28);
                        break;
                    case 0x15:
                        reader.Blob();
                        break;
                    case 0x19:
                        reader.Blob();
                        reader.Blob();
                        break;
                    case 0x21:
                        var entries = reader.ReadCount(MaxDocuments);
                        for (var index = 0; index < entries; index++)
                        {
                            reader.ReadUInt64();
                            reader.Blob();
                        }

                        break;
                    default:
                        throw new TelegramFormatException("账号 map 中出现未知记录");
                }
            }
        }

        return installed;
    }

    /// <summary>解析已安装贴纸包的序列化数据，返回 Telegram 记录的顺序。</summary>
    public static IReadOnlyList<TelegramPack> ReadInstalledPacks(ReadOnlySpan<byte> data)
    {
        var reader = new BigEndianReader(data.ToArray());
        if (reader.ReadUInt32() != 0xFFFFFFFF || reader.ReadUInt32() != 4)
        {
            throw new TelegramFormatException("贴纸包索引版本不受支持");
        }

        var records = new Dictionary<ulong, TelegramPack>();
        var documentCount = 0;
        var packCount = reader.ReadCount(MaxPacks);
        for (var index = 0; index < packCount; index++)
        {
            var setId = reader.ReadUInt64();
            reader.Take(16);
            var title = reader.ReadString();
            reader.Blob();
            var count = reader.ReadInt32();
            if (count == int.MinValue || records.ContainsKey(setId) || Math.Abs(count) > MaxDocuments - documentCount)
            {
                throw new TelegramFormatException("贴纸包条目无效");
            }

            documentCount += Math.Abs(count);
            reader.Take(20);
            ReadImageLocation(ref reader);

            var documents = new List<TelegramDocument>();
            if (count >= 0)
            {
                for (var position = 1; position <= count; position++)
                {
                    documents.Add(ReadDocument(ref reader, position));
                }

                var dates = reader.ReadCount(count);
                if (dates != 0 && dates != count)
                {
                    throw new TelegramFormatException("贴纸时间戳数量不匹配");
                }

                reader.Take(dates * 4);
                var extra = reader.ReadCount(MaxDocuments);
                for (var extraIndex = 0; extraIndex < extra; extraIndex++)
                {
                    reader.Blob();
                    reader.Take(reader.ReadCount(MaxDocuments) * 8);
                }
            }

            records[setId] = new TelegramPack(setId, title, documents, Math.Abs(count));
        }

        var orderCount = reader.ReadCount(MaxPacks);
        var order = new List<ulong>(orderCount);
        for (var index = 0; index < orderCount; index++)
        {
            order.Add(reader.ReadUInt64());
        }

        reader.EnsureEnd();

        if (order.Distinct().Count() != order.Count || order.Any(id => !records.ContainsKey(id)))
        {
            throw new TelegramFormatException("已安装贴纸包顺序无效");
        }

        return order.Select(id => records[id]).ToList();
    }

    /// <summary>重放 cache binlog，只保留我们需要的键。</summary>
    public static Dictionary<(ulong Key, ulong Id), TelegramCacheEntry> ReadCacheEntries(
        ReadOnlySpan<byte> data,
        HashSet<(ulong Key, ulong Id)> wanted)
    {
        var reader = new BigEndianReader(data.ToArray());
        var header = reader.Take(16);
        var flags = ReadUInt24Little(header[1..4]);
        if (header[0] != 0 || (flags & ~1u) != 0)
        {
            throw new TelegramFormatException("cache 记录格式不受支持");
        }

        var timed = (flags & 1u) != 0;
        var storeSize = timed ? 48 : 32;
        var result = new Dictionary<(ulong Key, ulong Id), TelegramCacheEntry>();

        void Store(ReadOnlySpan<byte> record)
        {
            if (record[0] != 1)
            {
                throw new TelegramFormatException("cache 记录类型无效");
            }

            var size = (uint)(record[2] | (record[3] << 8) | (record[4] << 16));
            if (size == 0)
            {
                throw new TelegramFormatException("cache 记录长度为零");
            }

            var key = BinaryPrimitives.ReadUInt64LittleEndian(record[16..]);
            var id = BinaryPrimitives.ReadUInt64LittleEndian(record[24..]);
            if (!wanted.Contains((key, id))) return;

            var checksum = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            result[(key, id)] = new TelegramCacheEntry(record[5..12].ToArray(), size, checksum);
        }

        while (reader.Remaining > 0)
        {
            var position = reader.Position;
            var kind = data[position];
            if (kind == 1)
            {
                Store(reader.Take(storeSize));
                continue;
            }

            if (kind != 2 && kind != 3 && kind != 4 || kind == 4 && !timed)
            {
                throw new TelegramFormatException("cache 批次类型不受支持");
            }

            var batch = reader.Take(16);
            var count = ReadUInt24Little(batch[1..4]);
            if (count == 0 || count > MaxDocuments)
            {
                throw new TelegramFormatException("cache 批次数量无效");
            }

            switch (kind)
            {
                case 2:
                    for (var index = 0u; index < count; index++)
                    {
                        Store(reader.Take(storeSize));
                    }

                    break;
                case 3:
                    for (var index = 0u; index < count; index++)
                    {
                        var key = reader.Take(16);
                        result.Remove((
                            BinaryPrimitives.ReadUInt64LittleEndian(key),
                            BinaryPrimitives.ReadUInt64LittleEndian(key[8..])));
                    }

                    break;
                default:
                    reader.Take((int)count * 16);
                    break;
            }
        }

        return result;
    }

    /// <summary>文档整体键：低 8 位为 DC，其余按 0x100 标记。</summary>
    public static (ulong Key, ulong Id) DocumentKey(TelegramDocument document)
    {
        return ((ulong)(0x100 | document.Dc), document.Id);
    }

    /// <summary>读取 3 字节小端无符号整数，cache 记录中的长度字段是这个宽度。</summary>
    private static uint ReadUInt24Little(ReadOnlySpan<byte> data)
    {
        return (uint)(data[0] | (data[1] << 8) | (data[2] << 16));
    }

    private static TelegramDocument ReadDocument(ref BigEndianReader reader, int position)
    {
        var id = reader.ReadUInt64();
        reader.Take(12);
        reader.Blob();

        if (reader.ReadUInt32() != 0x7FFFFFFF)
        {
            throw new TelegramFormatException("文档版本标记不受支持");
        }

        var version = reader.ReadUInt32();
        if (version is < 3 or > 6)
        {
            throw new TelegramFormatException("文档版本不受支持");
        }

        reader.Blob();
        var mime = reader.ReadString();
        var dc = reader.ReadInt32();
        var size = reader.ReadUInt32();
        reader.Take(8);
        var kind = reader.ReadInt32();

        int? setType = null;
        if (kind == 3)
        {
            reader.Blob();
            setType = reader.ReadInt32();
            if (setType is < 0 or > 4)
            {
                throw new TelegramFormatException("贴纸类型不受支持");
            }

            reader.Take(version == 6 ? 8 : 4);
            if (version >= 4) reader.Take(4);
            if (version >= 5) reader.Take(4);
        }
        else
        {
            reader.Take(version == 6 ? 8 : 4);
        }

        var thumbnail = ReadImageLocation(ref reader);
        reader.Take(4);
        ReadImageLocation(ref reader);
        reader.Take(8);
        reader.Blob();

        if (id == 0 || dc is < 0 or > 255 || size > 0x7FFFFFFF)
        {
            throw new TelegramFormatException("文档字段无效");
        }

        var extension = "";
        if (kind == 3 && dc > 0 && setType is 0 or 1 or 2)
        {
            extension = StickerExtensions.GetValueOrDefault(mime, "");
        }

        return new TelegramDocument(
            id,
            dc,
            mime,
            size,
            position,
            extension,
            extension.Length > 0 ? ReadThumbnailKey(thumbnail, id, dc) : null);
    }

    private static ReadOnlySpan<byte> ReadImageLocation(ref BigEndianReader reader)    {
        if (reader.ReadUInt32() != 0x80000000)
        {
            throw new TelegramFormatException("图片位置格式不受支持");
        }

        return reader.Blob();
    }

    /// <summary>由文档缩略图的 StorageFileLocation 推导 cache 键。</summary>
    private static (ulong Key, ulong Id)? ReadThumbnailKey(ReadOnlySpan<byte> location, ulong documentId, int dc)
    {
        if (location.Length < 52) return null;

        var locationDc = BinaryPrimitives.ReadUInt16BigEndian(location);
        var kind = location[2];
        var sizeLetter = location[3];
        var locationId = BinaryPrimitives.ReadUInt64BigEndian(location[8..]);

        if (kind != 0x22 || locationDc != dc || locationId != documentId || sizeLetter == 0)
        {
            return null;
        }

        return (((ulong)sizeLetter << 16) | 0x500u | (uint)dc, documentId);
    }
}
