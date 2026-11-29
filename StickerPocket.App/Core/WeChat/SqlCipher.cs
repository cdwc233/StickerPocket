using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace StickerPocket.Core.WeChat;

public static class SqlCipher
{
    public const int PageSize = 4096;
    public const int Reserve = 80;
    public const int SaltSize = 16;
    public const int IvSize = 16;
    public const int HmacSize = 64;
    public const int IvOffset = PageSize - Reserve;

    private static readonly byte[] SqliteHeader = Encoding.ASCII.GetBytes("SQLite format 3\0");

    public static bool CheckPageHmac(byte[] encryptionKey, byte[] page1)
    {
        if (encryptionKey.Length != 32 || page1.Length < PageSize) return false;

        var salt = page1.AsSpan(0, SaltSize);
        var expected = page1.AsSpan(PageSize - HmacSize);
        var macKey = MacKeyOf(encryptionKey, salt);
        var computed = PageHmac(macKey, page1, 1);
        return CryptographicOperations.FixedTimeEquals(computed, expected);
    }

    public static (int Pages, int WalFrames) DecryptDatabase(string source, string destination, byte[] encryptionKey)
    {
        if (encryptionKey.Length != 32) throw new InvalidOperationException("数据库密钥格式无效");

        var input = File.ReadAllBytes(source);
        var pages = (input.Length + PageSize - 1) / PageSize;
        if (pages == 0) throw new InvalidOperationException("数据库文件为空");

        var output = new byte[pages * PageSize];
        for (var index = 0; index < pages; index++)
        {
            var start = index * PageSize;
            var length = Math.Min(PageSize, input.Length - start);
            var page = new byte[PageSize];
            Array.Copy(input, start, page, 0, length);
            var plain = DecryptPage(encryptionKey, page, (uint)(index + 1));
            Array.Copy(plain, 0, output, start, PageSize);
        }

        if (!output.AsSpan(0, SqliteHeader.Length).SequenceEqual(SqliteHeader))
        {
            throw new InvalidOperationException("数据库解密失败：文件头不正确");
        }

        File.WriteAllBytes(destination, output);

        var frames = ReadWalFrames(source, encryptionKey);
        if (frames.Count == 0) return (pages, 0);

        using var stream = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        foreach (var frame in frames)
        {
            var plain = DecryptPage(encryptionKey, frame.Page, frame.PageNumber);
            stream.Position = (long)(frame.PageNumber - 1) * PageSize;
            stream.Write(plain, 0, plain.Length);
        }

        return (pages, frames.Count);
    }

    public static byte[] ReadPage1(string path)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[PageSize];
        var read = stream.Read(buffer, 0, buffer.Length);
        return buffer[..read];
    }

    private static byte[] MacKeyOf(byte[] encryptionKey, ReadOnlySpan<byte> salt)
    {
        var macSalt = new byte[salt.Length];
        for (var index = 0; index < salt.Length; index++)
        {
            macSalt[index] = (byte)(salt[index] ^ 0x3A);
        }
        return Rfc2898DeriveBytes.Pbkdf2(encryptionKey, macSalt, 2, HashAlgorithmName.SHA512, 32);
    }

    private static byte[] PageHmac(byte[] macKey, byte[] page, uint pageNumber)
    {
        using var hmac = new HMACSHA512(macKey);
        hmac.TransformBlock(page, SaltSize, IvOffset + IvSize - SaltSize, null, 0);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(number, pageNumber);
        hmac.TransformBlock(number.ToArray(), 0, 4, null, 0);
        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return hmac.Hash!;
    }

    private static byte[] DecryptPage(byte[] encryptionKey, byte[] page, uint pageNumber)
    {
        if (page.Length != PageSize) throw new InvalidOperationException("SQLCipher 页大小不正确");

        var iv = page.AsSpan(IvOffset, IvSize).ToArray();
        var bodyStart = pageNumber == 1 ? SaltSize : 0;
        var bodyLength = IvOffset - bodyStart;
        var body = new byte[bodyLength];
        Array.Copy(page, bodyStart, body, 0, bodyLength);

        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = encryptionKey;
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        var plain = decryptor.TransformFinalBlock(body, 0, body.Length);

        var output = new byte[PageSize];
        var offset = 0;
        if (pageNumber == 1)
        {
            Array.Copy(SqliteHeader, output, SqliteHeader.Length);
            offset = SqliteHeader.Length;
        }
        Array.Copy(plain, 0, output, offset, plain.Length);
        return output;
    }

    private static List<(uint PageNumber, byte[] Page)> ReadWalFrames(string databasePath, byte[] encryptionKey)
    {
        var walPath = databasePath + "-wal";
        byte[] wal;
        try
        {
            wal = File.ReadAllBytes(walPath);
        }
        catch (IOException)
        {
            return new List<(uint, byte[])>();
        }
        catch (UnauthorizedAccessException)
        {
            return new List<(uint, byte[])>();
        }

        const int walHeaderSize = 32;
        const int frameSize = 24 + PageSize;
        if (wal.Length <= walHeaderSize) return new List<(uint, byte[])>();

        var salt1 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(16, 4));
        var salt2 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(20, 4));

        var frames = new List<(uint PageNumber, byte[] Page)>();
        var lastCommit = -1;
        for (var offset = walHeaderSize; offset + frameSize <= wal.Length; offset += frameSize)
        {
            var pageNumber = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset, 4));
            var databaseSize = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset + 4, 4));
            var frameSalt1 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset + 8, 4));
            var frameSalt2 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset + 12, 4));
            if (frameSalt1 != salt1 || frameSalt2 != salt2) continue;
            if (pageNumber < 1 || pageNumber > 1_000_000) continue;

            var page = new byte[PageSize];
            Array.Copy(wal, offset + 24, page, 0, PageSize);
            frames.Add((pageNumber, page));
            if (databaseSize != 0) lastCommit = frames.Count - 1;
        }

        if (lastCommit >= 0)
        {
            frames.RemoveRange(lastCommit + 1, frames.Count - lastCommit - 1);
        }
        else
        {
            frames.Clear();
        }

        return frames;
    }
}
