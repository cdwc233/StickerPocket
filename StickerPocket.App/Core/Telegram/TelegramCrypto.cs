using System.Buffers.Binary;
using System.Security.Cryptography;

namespace StickerPocket.Core.Telegram;

/// <summary>
/// Telegram Desktop 本地存储所需的密码学原语。
/// 仅用于解密本机 tdata，不涉及任何网络交互或凭据导出。
/// </summary>
internal static class TelegramCrypto
{
    /// <summary>tdata 本地密钥固定为 256 字节。</summary>
    public const int LocalKeyLength = 256;

    /// <summary>
    /// AES-256-IGE 解密，等价于 tgcrypto 的 ige256_decrypt。
    /// 链式规则：P[i] = D(C[i] ^ P[i-1]) ^ C[i-1]，初值 P[0]=iv[16..32]、C[0]=iv[0..16]。
    /// </summary>
    public static byte[] DecryptIge(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        if (cipher.Length == 0 || cipher.Length % 16 != 0)
        {
            throw new ArgumentException("IGE 密文长度必须是 16 的整数倍", nameof(cipher));
        }

        if (key.Length != 32 || iv.Length != 32)
        {
            throw new ArgumentException("IGE 需要 32 字节密钥与 32 字节初始向量", nameof(key));
        }

        var result = new byte[cipher.Length];
        using var aes = Aes.Create();
        aes.Key = key.ToArray();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var decryptor = aes.CreateDecryptor();

        var xPrev = new byte[16];
        var yPrev = new byte[16];
        iv[..16].CopyTo(xPrev);
        iv[16..].CopyTo(yPrev);

        var input = new byte[16];
        var output = new byte[16];
        for (var offset = 0; offset < cipher.Length; offset += 16)
        {
            var block = cipher.Slice(offset, 16);
            for (var index = 0; index < 16; index++)
            {
                input[index] = (byte)(block[index] ^ yPrev[index]);
            }

            decryptor.TransformBlock(input, 0, 16, output, 0);
            for (var index = 0; index < 16; index++)
            {
                result[offset + index] = (byte)(output[index] ^ xPrev[index]);
            }

            block.CopyTo(xPrev);
            result.AsSpan(offset, 16).CopyTo(yPrev);
        }

        return result;
    }

    /// <summary>
    /// AES-256-CTR 变换，计数器为 16 字节大端整数，从 iv 加 <paramref name="startBlock"/> 起递增。
    /// </summary>
    public static byte[] TransformCtr(
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> iv,
        long startBlock = 0)
    {
        if (key.Length != 32 || iv.Length != 16)
        {
            throw new ArgumentException("CTR 需要 32 字节密钥与 16 字节计数器", nameof(key));
        }

        var result = new byte[data.Length];
        if (data.Length == 0) return result;

        using var aes = Aes.Create();
        aes.Key = key.ToArray();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var encryptor = aes.CreateEncryptor();

        var counter = new byte[16];
        iv.CopyTo(counter);
        AddBigEndian(counter, startBlock);

        var keystream = new byte[16];
        for (var offset = 0; offset < data.Length; offset += 16)
        {
            encryptor.TransformBlock(counter, 0, 16, keystream, 0);
            var take = Math.Min(16, data.Length - offset);
            for (var index = 0; index < take; index++)
            {
                result[offset + index] = (byte)(data[offset + index] ^ keystream[index]);
            }

            AddBigEndian(counter, 1);
        }

        return result;
    }

    /// <summary>
    /// 由本地密钥与消息密钥派生 AES 的密钥与初始向量，等价于 telegram_source.py 的 _aes_key_iv。
    /// </summary>
    public static (byte[] Key, byte[] Iv) MessageKeys(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msgKey)
    {
        if (key.Length < 136 || msgKey.Length < 16)
        {
            throw new ArgumentException("派生消息密钥需要至少 136 字节本地密钥与 16 字节消息密钥");
        }

        // 四段派生全部使用 SHA-1，顺序与 telegram_source.py 一致。
        var msg = msgKey[..16];
        var shaA = Sha1Pair(msg, key[8..40]);
        var shaB = Sha1Triple(key[40..56], msg, key[56..72]);
        var shaC = Sha1Pair(key[72..104], msg);
        var shaD = Sha1Pair(msg, key[104..136]);

        var aesKey = new byte[32];
        shaA.AsSpan(0, 8).CopyTo(aesKey.AsSpan(0));
        shaB.AsSpan(8, 12).CopyTo(aesKey.AsSpan(8));
        shaC.AsSpan(4, 12).CopyTo(aesKey.AsSpan(20));

        var aesIv = new byte[32];
        shaA.AsSpan(8, 12).CopyTo(aesIv.AsSpan(0));
        shaB.AsSpan(0, 8).CopyTo(aesIv.AsSpan(12));
        shaC.AsSpan(16, 4).CopyTo(aesIv.AsSpan(20));
        shaD.AsSpan(0, 8).CopyTo(aesIv.AsSpan(24));

        return (aesKey, aesIv);
    }

    /// <summary>
    /// 由 salt 与可选本地口令派生 256 字节本地密钥所需的 PBKDF2 结果。
    /// 未设置口令时迭代 1 次，设置了口令时迭代 100000 次。
    /// </summary>
    public static byte[] DerivePassKey(ReadOnlySpan<byte> salt, string passcode)
    {
        if (salt.Length != 32)
        {
            throw new ArgumentException("本地密钥 salt 必须是 32 字节", nameof(salt));
        }

        var passcodeBytes = System.Text.Encoding.UTF8.GetBytes(passcode ?? "");
        var salted = new byte[salt.Length * 2 + passcodeBytes.Length];
        salt.CopyTo(salted.AsSpan(0));
        passcodeBytes.CopyTo(salted.AsSpan(salt.Length));
        salt.CopyTo(salted.AsSpan(salt.Length + passcodeBytes.Length));

        var key = SHA512.HashData(salted);
        var iterations = passcodeBytes.Length == 0 ? 1 : 100_000;
        return Rfc2898DeriveBytes.Pbkdf2(key, salt.ToArray(), iterations, HashAlgorithmName.SHA512, LocalKeyLength);
    }

    /// <summary>
    /// 解密 288 字节的本地密钥信封。校验失败通常意味着设置了本地口令或缓存无效。
    /// </summary>
    public static byte[] DecryptLocalKey(ReadOnlySpan<byte> encrypted, ReadOnlySpan<byte> passKey)
    {
        if (encrypted.Length < 32 || encrypted.Length % 16 != 0 || passKey.Length != LocalKeyLength)
        {
            throw new ArgumentException("本地密钥信封长度无效");
        }

        var msgKey = encrypted[..16];
        var (key, iv) = MessageKeys(passKey, msgKey);
        var decrypted = DecryptIge(encrypted[16..], key, iv);
        if (!SHA1.HashData(decrypted).AsSpan(0, 16).SequenceEqual(msgKey))
        {
            throw new TelegramLocalKeyMismatchException();
        }

        var size = BitConverter.ToUInt32(decrypted, 0);
        if (size < 4 || size > decrypted.Length)
        {
            throw new InvalidDataException("Telegram 本地密钥长度无效");
        }

        return decrypted[4..(int)size];
    }

    private static byte[] Sha1Pair(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(first);
        hash.AppendData(second);
        return hash.GetHashAndReset();
    }

    private static byte[] Sha1Triple(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(first);
        hash.AppendData(second);
        hash.AppendData(third);
        return hash.GetHashAndReset();
    }

    /// <summary>把 long 累加到 16 字节大端整数的最低位，溢出时进位。</summary>
    private static void AddBigEndian(Span<byte> counter, long value)
    {
        var carry = (ulong)value;
        for (var index = 15; index >= 0 && carry != 0; index--)
        {
            var sum = counter[index] + (carry & 0xFF);
            counter[index] = (byte)sum;
            carry = (carry >> 8) + (sum >> 8);
        }
    }

    /// <summary>
    /// XXH32（seed 0），lib_storage 明文记录校验用，等价于 telegram_index.py 的 xxh32。
    /// </summary>
    public static uint Xxh32(ReadOnlySpan<byte> data)
    {
        const uint P1 = 2654435761u;
        const uint P2 = 2246822519u;
        const uint P3 = 3266489917u;
        const uint P4 = 668265263u;
        const uint P5 = 374761393u;

        static uint Rotate(uint value, int bits) => (value << bits) | (value >> (32 - bits));

        var position = 0;
        var length = data.Length;
        uint hash;

        if (length >= 16)
        {
            var lane1 = unchecked(P1 + P2);
            var lane2 = P2;
            var lane3 = 0u;
            var lane4 = unchecked(0u - P1);
            while (position <= length - 16)
            {
                lane1 = Rotate(lane1 + BinaryPrimitives.ReadUInt32LittleEndian(data[position..]) * P2, 13) * P1;
                lane2 = Rotate(lane2 + BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..]) * P2, 13) * P1;
                lane3 = Rotate(lane3 + BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 8)..]) * P2, 13) * P1;
                lane4 = Rotate(lane4 + BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 12)..]) * P2, 13) * P1;
                position += 16;
            }

            hash = Rotate(lane1, 1) + Rotate(lane2, 7) + Rotate(lane3, 12) + Rotate(lane4, 18);
        }
        else
        {
            hash = P5;
        }

        hash += (uint)length;
        while (position <= length - 4)
        {
            hash = Rotate(hash + BinaryPrimitives.ReadUInt32LittleEndian(data[position..]) * P3, 17) * P4;
            position += 4;
        }

        while (position < length)
        {
            hash = Rotate(hash + data[position] * P5, 11) * P1;
            position++;
        }

        hash = (hash ^ (hash >> 15)) * P2;
        hash = (hash ^ (hash >> 13)) * P3;
        return hash ^ (hash >> 16);
    }
}

/// <summary>本地密钥与缓存不匹配：通常表示设置了 Telegram 本地口令。</summary>
public sealed class TelegramLocalKeyMismatchException : Exception
{
    public TelegramLocalKeyMismatchException() : base("Telegram 本地口令不正确或缓存无效")
    {
    }
}
