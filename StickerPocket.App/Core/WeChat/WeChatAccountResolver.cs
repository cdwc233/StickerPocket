using System.Text.RegularExpressions;

namespace StickerPocket.Core.WeChat;

public sealed record ResolvedWeChatAccount(string Uin, string Wxid, byte[] ContainerKey);

public static partial class WeChatAccountResolver
{
    public static ResolvedWeChatAccount Resolve(WeChatAccount account)
    {
        var identity = Identity(account.Id);
        var candidates = UinCandidates();

        if (identity.Suffix != null)
        {
            var exact = candidates.FirstOrDefault(
                (uin) => WeChatCrypto.Md5Hex(uin).StartsWith(identity.Suffix, StringComparison.Ordinal));
            if (exact != null)
            {
                return new ResolvedWeChatAccount(exact, identity.Wxid, WeChatCrypto.KeyFor(exact, identity.Wxid));
            }
        }

        var samples = SamplePersistFiles(account, 4);
        string? bestUin = null;
        var bestScore = 0;
        foreach (var uin in candidates)
        {
            var key = WeChatCrypto.KeyFor(uin, identity.Wxid);
            var score = 0;
            foreach (var file in samples)
            {
                try
                {
                    var body = WeChatCrypto.DecryptContainer(File.ReadAllBytes(file), key);
                    if (body != null && WeChatCrypto.LooksKnown(body)) score++;
                }
                catch
                {
                    // 样本损坏时忽略
                }
            }

            if (bestUin == null || score > bestScore)
            {
                bestUin = uin;
                bestScore = score;
            }
        }

        if (bestUin != null && bestScore > 0)
        {
            return new ResolvedWeChatAccount(bestUin, identity.Wxid, WeChatCrypto.KeyFor(bestUin, identity.Wxid));
        }

        throw new InvalidOperationException("未能确定微信账号标识（UIN），请确认微信已登录后重试");
    }

    private static (string Wxid, string? Suffix) Identity(string accountId)
    {
        var match = AccountSuffixPattern().Match(accountId);
        if (!match.Success) return (accountId, null);
        return (match.Groups[1].Value, match.Groups[2].Value.ToLowerInvariant());
    }

    private static List<string> UinCandidates()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var baseDirectory = Path.Combine(appData, "Tencent", "xwechat");
        var found = new HashSet<string>(StringComparer.Ordinal);

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(baseDirectory, "net*");
        }
        catch
        {
            return new List<string>();
        }

        foreach (var directory in directories)
        {
            string[] names;
            try
            {
                names = Directory.GetFileSystemEntries(Path.Combine(directory, "kvcomm"))
                    .Select(Path.GetFileName)
                    .Where((name) => name != null)
                    .Cast<string>()
                    .ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var name in names)
            {
                var match = UinFilePattern().Match(name);
                if (match.Success) found.Add(match.Groups[1].Value);
            }
        }

        return found.ToList();
    }

    private static List<string> SamplePersistFiles(WeChatAccount account, int limit)
    {
        var files = new List<string>();
        var baseDirectory = Path.Combine(account.EmoticonDirectory, "Persist");

        string[] prefixes;
        try
        {
            prefixes = Directory.GetDirectories(baseDirectory);
        }
        catch
        {
            return files;
        }

        foreach (var prefix in prefixes)
        {
            string[] names;
            try
            {
                names = Directory.GetFiles(prefix);
            }
            catch
            {
                continue;
            }

            foreach (var name in names)
            {
                files.Add(name);
                if (files.Count >= limit) return files;
            }
        }

        return files;
    }

    [GeneratedRegex(@"^(.+)_([0-9a-f]{4})$", RegexOptions.IgnoreCase)]
    private static partial Regex AccountSuffixPattern();

    [GeneratedRegex(@"^(?:key_|reportnow_|monitordata_)?(\d{6,12})[_.]")]
    private static partial Regex UinFilePattern();
}
