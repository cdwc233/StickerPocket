using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace StickerPocket.Core.Telegram;

/// <summary>tdata 下的一个已登录账号。</summary>
/// <param name="Id">账号目录名（本地密钥派生出的十六进制串）。</param>
/// <param name="Directory">账号目录的完整路径。</param>
/// <param name="ModifiedUtc">最近活跃时间，用于默认排序。</param>
/// <param name="Index">账号序号，0 为第一个；推不出来时为 -1。</param>
public sealed record TelegramAccount(string Id, string Directory, DateTime ModifiedUtc, int Index);

/// <summary>一次读取前后的文件签名，用于发现并发修改。</summary>
internal readonly record struct FileSignature(long Length, DateTime LastWriteUtc)
{
    public static FileSignature From(FileInfo info) => new(info.Length, info.LastWriteTimeUtc);
}

/// <summary>
/// 定位并解密 Telegram Desktop 的本地 tdata。
/// 全程只读，不写入、不上传，也不修改 Telegram 的任何文件。
/// </summary>
public static class TelegramTdata
{
    /// <summary>单个索引文件允许的最大字节数，与上游解析器保持一致。</summary>
    public const long MaxIndexBytes = 64L * 1024 * 1024;

    private static readonly byte[] TdfMagic = "TDF$"u8.ToArray();
    private static readonly byte[] TdefMagic = "TDEF"u8.ToArray();

    /// <summary>Telegram 桌面版是否正在运行。运行期间 binlog 会被独占，无法读取。</summary>
    public static bool IsRunning()
    {
        foreach (var name in new[] { "Telegram", "TelegramDesktop" })
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            try
            {
                if (processes.Length > 0) return true;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }

        return false;
    }

    /// <summary>查找 tdata 目录。优先使用用户指定的路径，其次标准安装位置，最后反查运行中的 Telegram 进程。</summary>
    public static string? Find(string? configuredDirectory = null)
    {
        foreach (var candidate in EnumerateCandidates(configuredDirectory))
        {
            if (IsTdata(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    public static bool IsTdata(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
        return File.Exists(Path.Combine(path, "key_datas"))
               || File.Exists(Path.Combine(path, "key_data"));
    }

    /// <summary>
    /// 列出 tdata 下所有已登录账号。Telegram 桌面版最多可同时登录 3 个账号（Premium 4 个），
    /// 每个账号一个以本地密钥派生的十六进制目录，各自带 map 文件。
    /// </summary>
    public static List<TelegramAccount> FindAccounts(string? configuredDirectory = null)
    {
        var tdata = Find(configuredDirectory);
        if (tdata == null) return new List<TelegramAccount>();

        var accounts = new List<TelegramAccount>();
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(tdata);
        }
        catch (IOException)
        {
            return accounts;
        }

        foreach (var directory in directories)
        {
            var name = Path.GetFileName(directory);
            if (name.Length != 16 || !name.All(char.IsAsciiHexDigit)) continue;

            var map = FindTdfFile(directory, "map");
            if (map == null) continue;

            DateTime modified;
            try
            {
                modified = File.GetLastWriteTimeUtc(map);
            }
            catch (IOException)
            {
                modified = DateTime.MinValue;
            }

            accounts.Add(new TelegramAccount(name, directory, modified, AccountIndex(name)));
        }

        return accounts
            .OrderBy(account => account.Index < 0 ? int.MaxValue : account.Index)
            .ThenByDescending(account => account.ModifiedUtc)
            .ToList();
    }

    /// <summary>账号目录名还原成序号：0 表示第一个账号，-1 表示推不出来（例如被 -workdir 挪过）。</summary>
    public static int AccountIndex(string accountFolder)
    {
        for (var index = 0; index < 10; index++)
        {
            var dataName = index == 0 ? "data" : $"data#{index}";
            if (string.Equals(
                    TelegramFileKey.AccountFolder(dataName), accountFolder, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>账号目录里的 TDF 文件：新版本优先 "maps"，旧版本是 "map0"/"map1"。</summary>
    public static string? FindTdfFile(string parent, string name)
    {
        var safe = Path.Combine(parent, name + "s");
        if (File.Exists(safe)) return safe;

        var zero = Path.Combine(parent, name + "0");
        if (File.Exists(zero)) return zero;

        var one = Path.Combine(parent, name + "1");
        return File.Exists(one) ? one : null;
    }

    /// <summary>返回 tdata 目录的候选位置，供界面提示使用。</summary>
    public static IReadOnlyList<string> EnumerateCandidates(string? configuredDirectory = null)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try
            {
                full = Path.GetFullPath(path.Trim().Trim('"'));
            }
            catch
            {
                return;
            }

            if (seen.Add(full)) candidates.Add(full);
        }

        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            var configured = configuredDirectory.Trim().Trim('"');
            Add(configured);
            Add(Path.Combine(configured, "tdata"));
        }

        Add(Path.Combine(AppDataDirectory(), "Telegram Desktop", "tdata"));
        Add(Path.Combine(AppDataDirectory(), "Telegram Desktop Beta", "tdata"));

        foreach (var directory in RunningTelegramDirectories())
        {
            Add(Path.Combine(directory, "tdata"));
        }

        return candidates;
    }

    /// <summary>读取 key_datas 并解出 256 字节本地密钥。</summary>
    public static byte[] ReadLocalKey(string keyFile, string? passcode)
    {
        var file = ReadShared(keyFile);
        var payload = ReadTdfPayload(file).ToArray();
        var reader = new BigEndianReader(payload);
        var salt = reader.Blob().ToArray();
        var encrypted = reader.Blob().ToArray();
        reader.Blob();

        if (salt.Length != 32 || encrypted.Length != 288)
        {
            throw new TelegramFormatException("本地密钥信封结构无效");
        }

        var passKey = TelegramCrypto.DerivePassKey(salt, passcode ?? "");
        return TelegramCrypto.DecryptLocalKey(encrypted, passKey);
    }

    /// <summary>解密 TDF 容器（stdfile 等）。</summary>
    public static byte[] DecryptTdf(string path, byte[] key)
    {
        var file = ReadShared(path);
        return DecryptTdf(file, key);
    }

    internal static byte[] DecryptTdf(ReadOnlySpan<byte> file, ReadOnlySpan<byte> key)
    {
        var payload = ReadTdfPayload(file);
        var size = BinaryPrimitives.ReadUInt32BigEndian(payload);
        if (size > payload.Length - 4)
        {
            throw new TelegramFormatException("TDF 载荷长度无效");
        }

        return DecryptLocal(payload.Slice(4, (int)size), key);
    }

    /// <summary>解密 TDEF 容器（cache binlog、cache 值文件）。</summary>
    public static byte[] DecryptTdef(string path, byte[] key)
    {
        var file = ReadShared(path);
        return DecryptTdef(file, key);
    }

    /// <summary>
    /// 解密账号 map。TDF 载荷内依次是 legacy salt、encrypted key 与 encrypted map 三个 blob，
    /// 与 stdfile 的 [长度][密文] 结构不同，不能共用 DecryptTdf。
    /// </summary>
    public static byte[] ReadMap(string path, byte[] key)
    {
        var file = ReadShared(path);
        return ReadMap(file, key);
    }

    internal static byte[] ReadMap(ReadOnlySpan<byte> file, ReadOnlySpan<byte> key)
    {
        var reader = new BigEndianReader(ReadTdfPayload(file).ToArray());
        reader.Blob();
        reader.Blob();
        var encrypted = reader.Blob();
        reader.EnsureEnd();
        return DecryptLocal(encrypted, key);
    }

    internal static byte[] DecryptTdef(ReadOnlySpan<byte> file, ReadOnlySpan<byte> key)
    {
        if (file.Length < 116 || !file[..4].SequenceEqual(TdefMagic))
        {
            throw new TelegramFormatException("TDEF 文件头无效");
        }

        var salt = file.Slice(4, 64);
        var encryptedHeader = file.Slice(68, 48);
        var body = file[116..];

        if (key.Length != TelegramCrypto.LocalKeyLength)
        {
            throw new TelegramFormatException("TDEF 需要 256 字节本地密钥");
        }

        var half = key.Length / 2;
        var realKey = SHA256.HashData(Concat(key[..half], salt[..32]));
        var counter = SHA256.HashData(Concat(key[half..], salt[32..]));

        var header = TelegramCrypto.TransformCtr(encryptedHeader, realKey, counter[..16], 0);
        if (header[0] != 0)
        {
            throw new TelegramLocalKeyMismatchException();
        }

        var expected = SHA256.HashData(Concat(key, salt, header[..16]));
        if (!expected.AsSpan().SequenceEqual(header.AsSpan(16, 32)))
        {
            throw new TelegramLocalKeyMismatchException();
        }

        return TelegramCrypto.TransformCtr(body, realKey, counter[..16], encryptedHeader.Length / 16);
    }

    /// <summary>校验 TDF 头部的 MD5 尾校验并返回载荷主体。</summary>
    internal static ReadOnlySpan<byte> ReadTdfPayload(ReadOnlySpan<byte> file)
    {
        if (file.Length < 24 || !file[..4].SequenceEqual(TdfMagic))
        {
            throw new TelegramFormatException("TDF 文件头无效");
        }

        var version = file.Slice(4, 4);
        var data = file[8..];
        var payload = data[..^16];
        var checksum = data[^16..];

        if (payload.Length > MaxIndexBytes)
        {
            throw new TelegramFormatException("TDF 载荷超出上限");
        }

        var lengthBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lengthBytes, (uint)payload.Length);
        var computed = MD5.HashData(Concat(payload, lengthBytes, version, TdfMagic));
        if (!computed.AsSpan().SequenceEqual(checksum))
        {
            throw new TelegramFormatException("TDF 校验和不匹配");
        }

        return payload;
    }

    /// <summary>解密一层 AES-IGE 信封，并校验 16 字节 SHA-1 前缀。</summary>
    private static byte[] DecryptLocal(ReadOnlySpan<byte> encrypted, ReadOnlySpan<byte> passKey)
    {
        if (encrypted.Length < 32 || encrypted.Length % 16 != 0 || passKey.Length != TelegramCrypto.LocalKeyLength)
        {
            throw new TelegramFormatException("加密数据长度无效");
        }

        var msgKey = encrypted[..16];
        var (aesKey, aesIv) = TelegramCrypto.MessageKeys(passKey, msgKey);
        var decrypted = TelegramCrypto.DecryptIge(encrypted[16..], aesKey, aesIv);
        if (!SHA1.HashData(decrypted).AsSpan(0, 16).SequenceEqual(msgKey))
        {
            throw new TelegramLocalKeyMismatchException();
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(decrypted);
        if (size < 4 || size > decrypted.Length)
        {
            throw new TelegramFormatException("本地密钥长度无效");
        }

        return decrypted[4..(int)size];
    }

    /// <summary>
    /// 共享读模式读取文件，并校验读取期间未被并发改写。
    /// Telegram 运行时会持有字节范围锁，因此允许读写共享；仍失败时退回内存映射。
    /// </summary>
    internal static byte[] ReadShared(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Telegram 缓存文件不存在", path);
        }

        if (info.Length > MaxIndexBytes + 4096)
        {
            throw new TelegramFormatException("Telegram 缓存文件过大");
        }

        var before = FileSignature.From(info);
        var buffer = ReadWithFallback(path, (int)info.Length);
        var after = FileSignature.From(new FileInfo(path));
        if (before != after)
        {
            throw new TelegramFormatException("读取过程中 Telegram 缓存发生变化");
        }

        return buffer;
    }

    private static byte[] ReadWithFallback(string path, int expectedLength)
    {
        try
        {
            return ReadStream(path, expectedLength);
        }
        catch (IOException error)
        {
            if (error is FileNotFoundException or DirectoryNotFoundException) throw;

            // Telegram 运行期间会对 binlog 持有字节范围锁：流式读被拒，只读映射通常可以共存。
            try
            {
                return ReadMapped(path, expectedLength);
            }
            catch (IOException)
            {
                throw new TelegramCacheBusyException(IsRunning());
            }
        }
    }

    private static byte[] ReadStream(string path, int expectedLength)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        var length = (int)Math.Min(stream.Length, (long)expectedLength);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = stream.Read(buffer, read, length - read);
            if (count <= 0) break;
            read += count;
        }

        return read == length ? buffer : buffer[..read];
    }

    private static byte[] ReadMapped(string path, int expectedLength)
    {
        using var mapped = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
            path,
            FileMode.Open,
            null,
            0,
            System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        using var view = mapped.CreateViewAccessor(
            0,
            expectedLength,
            System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        var buffer = new byte[expectedLength];
        view.ReadArray(0, buffer, 0, expectedLength);
        return buffer;
    }

    private static string AppDataDirectory()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    }

    /// <summary>从运行中的 Telegram 进程反查便携版 tdata 所在目录。</summary>
    private static IEnumerable<string> RunningTelegramDirectories()
    {
        var names = new[] { "Telegram", "TelegramDesktop" };
        foreach (var name in names)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var process in processes)
            {
                string? directory = null;
                try
                {
                    var file = process.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(file)) directory = Path.GetDirectoryName(file);
                }
                catch
                {
                    // 访问其他会话的进程可能被拒绝，忽略即可。
                }
                finally
                {
                    process.Dispose();
                }

                if (!string.IsNullOrEmpty(directory)) yield return directory;
            }
        }
    }

    private static byte[] Concat(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        var result = new byte[first.Length + second.Length];
        first.CopyTo(result);
        second.CopyTo(result.AsSpan(first.Length));
        return result;
    }

    private static byte[] Concat(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third)
    {
        var result = new byte[first.Length + second.Length + third.Length];
        first.CopyTo(result);
        second.CopyTo(result.AsSpan(first.Length));
        third.CopyTo(result.AsSpan(first.Length + second.Length));
        return result;
    }

    private static byte[] Concat(
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third,
        ReadOnlySpan<byte> fourth)
    {
        var result = new byte[first.Length + second.Length + third.Length + fourth.Length];
        first.CopyTo(result);
        second.CopyTo(result.AsSpan(first.Length));
        third.CopyTo(result.AsSpan(first.Length + second.Length));
        fourth.CopyTo(result.AsSpan(first.Length + second.Length + third.Length));
        return result;
    }
}

/// <summary>
/// 本地缓存文件被占用，且内存映射也无法绕开。
/// 通常是 Telegram 运行期间对 binlog 持有独占锁。
/// </summary>
public sealed class TelegramCacheBusyException : Exception
{
    public TelegramCacheBusyException(bool telegramRunning)
        : base(telegramRunning
            ? "Telegram 桌面版正在运行，本地缓存文件被占用。请先完全退出 Telegram" +
              "（右键任务栏托盘里的 Telegram 图标 → 退出），然后再重新导入。"
            : "Telegram 本地缓存文件正被其他程序占用，请稍后重试；若一直失败，请退出所有" +
              "相关的 Telegram 进程后再导入。")
    {
    }
}
