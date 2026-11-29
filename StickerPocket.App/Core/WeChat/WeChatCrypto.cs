using System.Security.Cryptography;
using System.Text;

namespace StickerPocket.Core.WeChat;

public static class WeChatCrypto
{
    public const string KeySalt = "EMOTICON";
    public const long MaxContainerBytes = 32L * 1024 * 1024;

    private static readonly byte[] WxgfMagic = Encoding.ASCII.GetBytes("wxgf");
    private static readonly byte[] Gif87Magic = Encoding.ASCII.GetBytes("GIF87a");
    private static readonly byte[] Gif89Magic = Encoding.ASCII.GetBytes("GIF89a");
    private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47 };
    private static readonly byte[] JpegMagic = { 0xFF, 0xD8, 0xFF };

    public static byte[] KeyFor(string uin, string wxid)
    {
        return MD5.HashData(Encoding.UTF8.GetBytes(uin + wxid + KeySalt));
    }

    public static string Md5Hex(string value)
    {
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    public static byte[]? DecryptContainer(byte[] buffer, byte[] key)
    {
        if (buffer.Length < 32 || buffer.Length % 16 != 0) return null;

        try
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = key;
            aes.IV = key;
            using var decryptor = aes.CreateDecryptor();
            var plain = decryptor.TransformFinalBlock(buffer, 0, buffer.Length);

            var pad = plain[^1];
            if (pad < 1 || pad > 16 || pad > plain.Length) return null;
            return plain[..^pad];
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static bool LooksKnown(ReadOnlySpan<byte> body)
    {
        return body.Length > WxgfMagic.Length && body[..WxgfMagic.Length].SequenceEqual(WxgfMagic)
            || body.Length > Gif87Magic.Length && body[..Gif87Magic.Length].SequenceEqual(Gif87Magic)
            || body.Length > Gif89Magic.Length && body[..Gif89Magic.Length].SequenceEqual(Gif89Magic)
            || body.Length > PngMagic.Length && body[..PngMagic.Length].SequenceEqual(PngMagic)
            || body.Length > JpegMagic.Length && body[..JpegMagic.Length].SequenceEqual(JpegMagic);
    }

    public static bool IsWxgf(ReadOnlySpan<byte> body)
    {
        return body.Length > WxgfMagic.Length && body[..WxgfMagic.Length].SequenceEqual(WxgfMagic);
    }
}
