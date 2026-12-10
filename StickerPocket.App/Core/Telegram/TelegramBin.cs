using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace StickerPocket.Core.Telegram;

/// <summary>Telegram 存储格式不合法、被截断或与实际不符。</summary>
public sealed class TelegramFormatException : Exception
{
    public TelegramFormatException(string message) : base(message)
    {
    }
}

/// <summary>
/// Qt QDataStream（5.1，大端）读取器，带严格的边界检查。
/// 对应 telegram_index.py 的 Reader。
/// </summary>
internal sealed class BigEndianReader
{
    private const int MaxFieldBytes = 4 * 1024 * 1024;
    private readonly ReadOnlyMemory<byte> _data;
    private int _position;

    public BigEndianReader(ReadOnlyMemory<byte> data)
    {
        _data = data;
    }

    public int Remaining => _data.Length - _position;

    public int Position => _position;

    public ReadOnlySpan<byte> Take(int length)
    {
        if (length < 0 || length > Remaining)
        {
            throw new TelegramFormatException("索引被截断");
        }

        var slice = _data.Span.Slice(_position, length);
        _position += length;
        return slice;
    }

    public uint ReadUInt32()
    {
        return BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    }

    public int ReadInt32()
    {
        return BinaryPrimitives.ReadInt32BigEndian(Take(4));
    }

    public ulong ReadUInt64()
    {
        return BinaryPrimitives.ReadUInt64BigEndian(Take(8));
    }

    /// <summary>读取长度前缀的字节数组；0xFFFFFFFF 表示空数组。</summary>
    public ReadOnlySpan<byte> Blob()
    {
        var length = ReadUInt32();
        if (length == 0xFFFFFFFF) return ReadOnlySpan<byte>.Empty;
        if (length > MaxFieldBytes)
        {
            throw new TelegramFormatException("字段长度超出上限");
        }

        return Take((int)length);
    }

    /// <summary>读取 UTF-16BE 字符串（Qt QString 的存储形式）。</summary>
    public string ReadString()
    {
        var bytes = Blob();
        if (bytes.Length % 2 != 0)
        {
            throw new TelegramFormatException("字符串长度无效");
        }

        return Encoding.BigEndianUnicode.GetString(bytes);
    }

    /// <summary>读取元素数量并校验上限。</summary>
    public int ReadCount(int maximum)
    {
        var value = ReadUInt32();
        if (value > (uint)maximum)
        {
            throw new TelegramFormatException("索引条目数量超出上限");
        }

        return (int)value;
    }

    public void EnsureEnd()
    {
        if (Remaining != 0)
        {
            throw new TelegramFormatException("索引尾部存在多余数据");
        }
    }

    /// <summary>读取 32 位小端无符号整数，用于 cache binlog。</summary>
    public uint ReadUInt32Little()
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    }
}

/// <summary>Telegram 桌面端的文件键与目录名换算。</summary>
internal static class TelegramFileKey
{
    /// <summary>FileKey 转文件名：16 位大写十六进制的最小有效位在前（整串反转）。</summary>
    public static string FilePart(ulong value)
    {
        var text = value.ToString("X16", CultureInfo.InvariantCulture);
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var index = 0; index < source.Length; index++)
            {
                span[index] = source[source.Length - 1 - index];
            }
        });
    }

    /// <summary>默认账号目录名：md5("data") 前 8 字节按小端读取后转文件键。</summary>
    public static string AccountFolder(string dataName = "data")
    {
        var digest = MD5.HashData(Encoding.UTF8.GetBytes(dataName));
        var value = BinaryPrimitives.ReadUInt64LittleEndian(digest);
        return FilePart(value);
    }

    /// <summary>cache 记录位置转两级目录名：每字节十六进制位反转后拼接。</summary>
    public static (string First, string Second) CacheParts(ReadOnlySpan<byte> place)
    {
        var digits = new StringBuilder(place.Length * 2);
        foreach (var value in place)
        {
            digits.Append((value & 0x0F).ToString("X1", CultureInfo.InvariantCulture));
            digits.Append((value >> 4).ToString("X1", CultureInfo.InvariantCulture));
        }

        var text = digits.ToString();
        return text.Length >= 2 ? (text[..2], text[2..]) : (text, "");
    }
}
