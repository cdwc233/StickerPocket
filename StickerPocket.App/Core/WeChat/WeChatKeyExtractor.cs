using System.Buffers.Binary;
using System.Text;

namespace StickerPocket.Core.WeChat;

public sealed record WeChatKeyResult(byte[] Key, string Mode, uint ProcessId);

public static class WeChatKeyExtractor
{
    private const ulong MaxUserAddress = 0x7FFF_FFFF_FFFF;
    private const int ChunkSize = 2 * 1024 * 1024;
    private const int LiteralChunkSize = 8 * 1024 * 1024;
    private static readonly byte[] Needle = Encoding.ASCII.GetBytes("com.Tencent.WCDB.Config.Cipher");
    private static readonly byte[] Mask = Convert.FromHexString(
        "d2c7442458020000004889442450488b"
        + "450048844c2448488944254048584c24");

    public static Task<WeChatKeyResult?> FindAsync(string databasePath, CancellationToken cancellationToken)
    {
        return Task.Run(() => Find(databasePath, cancellationToken), cancellationToken);
    }

    private static WeChatKeyResult? Find(string databasePath, CancellationToken cancellationToken)
    {
        var page1 = SqlCipher.ReadPage1(databasePath);
        if (page1.Length < SqlCipher.PageSize)
        {
            throw new InvalidOperationException("表情数据库文件过小");
        }

        var saltHex = Convert.ToHexString(page1.AsSpan(0, SqlCipher.SaltSize)).ToLowerInvariant();
        var processes = WeChatNative.WeixinProcesses();

        foreach (var (pid, _) in processes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var memory = WeChatNative.OpenProcessMemory(pid);
            if (memory == null) continue;

            try
            {
                var regions = memory.Regions();
                var key = ScanConfig(memory, regions, page1, saltHex, cancellationToken);
                if (key != null) return new WeChatKeyResult(key, "config-cipher", pid);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 某些微信子进程不可读，继续尝试下一个
            }
        }

        foreach (var (pid, _) in processes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var memory = WeChatNative.OpenProcessMemory(pid);
            if (memory == null) continue;

            try
            {
                var regions = memory.Regions();
                var key = ScanLiterals(memory, regions, page1, saltHex, cancellationToken);
                if (key != null) return new WeChatKeyResult(key, "memory-literal", pid);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 继续尝试下一个进程
            }
        }

        return null;
    }

    private static byte[]? ScanConfig(
        WeChatNative.ProcessMemory memory,
        List<(ulong BaseAddress, ulong Size)> regions,
        byte[] page1,
        string saltHex,
        CancellationToken cancellationToken)
    {
        var needleAddresses = new HashSet<ulong>();
        foreach (var (address, data) in Chunks(memory, regions, ChunkSize, Needle.Length - 1, cancellationToken))
        {
            var span = data.AsSpan();
            var search = 0;
            while (search <= span.Length - Needle.Length)
            {
                var relative = span[search..].IndexOf(Needle);
                if (relative < 0) break;
                var found = search + relative;
                needleAddresses.Add(address + (ulong)found);
                search = found + 1;
            }
        }

        if (needleAddresses.Count == 0) return null;

        var patterns = new List<byte[]>(needleAddresses.Count);
        foreach (var needleAddress in needleAddresses)
        {
            var pattern = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(pattern, needleAddress);
            BinaryPrimitives.WriteUInt64LittleEndian(pattern.AsSpan(8), (ulong)Needle.Length);
            patterns.Add(pattern);
        }

        foreach (var (address, data) in Chunks(memory, regions, ChunkSize, 0x80, cancellationToken))
        {
            var span = data.AsSpan();
            foreach (var pattern in patterns)
            {
                var search = 0;
                while (search <= span.Length - pattern.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = span[search..].IndexOf(pattern);
                    if (relative < 0) break;
                    var found = search + relative;
                    search = found + 1;

                    var qaddr = address + (ulong)found;
                    if (qaddr < 0x10) continue;

                    var node = memory.Read(qaddr - 0x10, 0x50);
                    if (node == null || node.Length < 0x40) continue;
                    if (!needleAddresses.Contains(U64(node, 0x10))) continue;
                    if (U64(node, 0x18) != (ulong)Needle.Length) continue;

                    var config = U64(node, 0x28);
                    if (config < 0x10000 || config >= MaxUserAddress) continue;

                    var descriptor = memory.Read(config + 0x88, 0x28);
                    if (descriptor == null || descriptor.Length < 0x18) continue;

                    var dataPointer = U64(descriptor, 0x8);
                    var dataLength = U64(descriptor, 0x10);
                    if (dataLength == 0 || dataLength > 1024 || dataPointer < 0x10000 || dataPointer >= MaxUserAddress)
                    {
                        continue;
                    }

                    var blob = memory.Read(dataPointer, (int)dataLength);
                    if (blob == null || blob.Length != (int)dataLength) continue;

                    var masked = XorMask(blob);
                    var key = TryLiterals(masked, page1, saltHex, configMode: true);
                    if (key != null) return key;
                }
            }
        }

        return null;
    }

    private static byte[]? ScanLiterals(
        WeChatNative.ProcessMemory memory,
        List<(ulong BaseAddress, ulong Size)> regions,
        byte[] page1,
        string saltHex,
        CancellationToken cancellationToken)
    {
        foreach (var (_, data) in Chunks(memory, regions, LiteralChunkSize, 320, cancellationToken))
        {
            var key = TryLiterals(data, page1, saltHex, configMode: false);
            if (key != null) return key;
        }
        return null;
    }

    private static byte[]? TryLiterals(ReadOnlySpan<byte> data, byte[] page1, string saltHex, bool configMode)
    {
        for (var index = 0; index + 3 < data.Length; index++)
        {
            if ((data[index] != (byte)'x' && data[index] != (byte)'X') || data[index + 1] != (byte)'\'')
            {
                continue;
            }

            var start = index + 2;
            var end = start;
            while (end < data.Length && end - start <= 192 && IsHex(data[end]))
            {
                end++;
            }

            var length = end - start;
            if (end >= data.Length || data[end] != (byte)'\'' || length < 64 || length > 192)
            {
                continue;
            }

            var key = TryLiteralCandidate(data.Slice(start, length), page1, saltHex, configMode);
            if (key != null) return key;

            index = end;
        }

        return null;
    }

    private static byte[]? TryLiteralCandidate(
        ReadOnlySpan<byte> run,
        byte[] page1,
        string saltHex,
        bool configMode)
    {
        if (configMode)
        {
            if (run.Length < 96) return null;
            var keySpan = run[..64];
            var saltSpan = run.Slice(64, 32);
            return CheckCandidate(keySpan, saltSpan, page1, saltHex);
        }

        if (run.Length == 96)
        {
            return CheckCandidate(run[..64], run.Slice(64, 32), page1, saltHex);
        }

        if (run.Length == 64)
        {
            return CheckCandidate(run[..64], Encoding.ASCII.GetBytes(saltHex), page1, saltHex);
        }

        if (run.Length > 96)
        {
            return CheckCandidate(run[..64], run[^32..], page1, saltHex);
        }

        return null;
    }

    private static byte[]? CheckCandidate(
        ReadOnlySpan<byte> keySpan,
        ReadOnlySpan<byte> saltSpan,
        byte[] page1,
        string saltHex)
    {
        var salt = Encoding.ASCII.GetString(saltSpan).ToLowerInvariant();
        if (!string.Equals(salt, saltHex, StringComparison.Ordinal)) return null;

        byte[] key;
        try
        {
            key = Convert.FromHexString(Encoding.ASCII.GetString(keySpan));
        }
        catch (FormatException)
        {
            return null;
        }

        if (key.Length != 32) return null;
        return SqlCipher.CheckPageHmac(key, page1) ? key : null;
    }

    private static IEnumerable<(ulong Address, byte[] Data)> Chunks(
        WeChatNative.ProcessMemory memory,
        List<(ulong BaseAddress, ulong Size)> regions,
        int chunkSize,
        int overlap,
        CancellationToken cancellationToken)
    {
        foreach (var (baseAddress, total) in regions)
        {
            ulong offset = 0;
            var tail = Array.Empty<byte>();
            var tailAt = baseAddress;

            while (offset < total)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var take = (int)Math.Min((ulong)chunkSize, total - offset);
                var data = memory.Read(baseAddress + offset, take) ?? Array.Empty<byte>();
                var at = tail.Length > 0 ? tailAt : baseAddress + offset;

                byte[] merged;
                if (tail.Length == 0)
                {
                    merged = data;
                }
                else
                {
                    merged = new byte[tail.Length + data.Length];
                    tail.CopyTo(merged, 0);
                    data.CopyTo(merged, tail.Length);
                }

                if (merged.Length > 0)
                {
                    yield return (at, merged);
                    var overlapLength = Math.Min(overlap, merged.Length);
                    tail = new byte[overlapLength];
                    Array.Copy(merged, merged.Length - overlapLength, tail, 0, overlapLength);
                    tailAt = at + (ulong)(merged.Length - tail.Length);
                }
                else
                {
                    tail = Array.Empty<byte>();
                    tailAt = baseAddress + offset + (ulong)take;
                }

                offset += (ulong)take;
            }
        }
    }

    private static byte[] XorMask(byte[] data)
    {
        var result = new byte[data.Length];
        for (var index = 0; index < data.Length; index++)
        {
            result[index] = (byte)(data[index] ^ Mask[index % Mask.Length]);
        }
        return result;
    }

    private static bool IsHex(byte value)
    {
        return value is >= (byte)'0' and <= (byte)'9'
            or >= (byte)'a' and <= (byte)'f'
            or >= (byte)'A' and <= (byte)'F';
    }

    private static ulong U64(byte[] buffer, int offset)
    {
        if (offset < 0 || offset + 8 > buffer.Length) return 0;
        return BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset, 8));
    }
}
