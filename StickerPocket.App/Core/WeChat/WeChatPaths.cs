namespace StickerPocket.Core.WeChat;

public sealed record WeChatAccount(string Id, string Directory, string DbPath, string EmoticonDirectory);

public static class WeChatPaths
{
    /// <summary>
    /// 扫描所有可用的微信账号。configuredDirectory 为用户在设置里手动指定的目录，
    /// 优先扫描；它可以是账号目录、xwechat_files，或它们的上级目录。
    /// </summary>
    public static List<WeChatAccount> FindAccounts(string? configuredDirectory = null)
    {
        var accounts = new List<WeChatAccount>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in CandidateRoots(configuredDirectory))
        {
            foreach (var searchRoot in SearchRoots(root))
            {
                if (!Directory.Exists(searchRoot)) continue;

                var direct = AccountAt(searchRoot);
                if (direct != null && seen.Add(direct.Directory))
                {
                    accounts.Add(direct);
                }

                string[] entries;
                try
                {
                    entries = Directory.GetDirectories(searchRoot);
                }
                catch
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    var account = AccountAt(entry);
                    if (account != null && seen.Add(account.Directory))
                    {
                        accounts.Add(account);
                    }
                }
            }
        }

        return accounts
            .OrderByDescending((account) =>
            {
                try
                {
                    return File.GetLastWriteTimeUtc(account.DbPath);
                }
                catch
                {
                    return DateTimeOffset.MinValue.UtcDateTime;
                }
            })
            .ToList();
    }

    /// <summary>
    /// 手动指定的目录可能少几层（盘根 / Tencent Files / WeChat / xwechat_files），
    /// 这里把常见形态都试一遍，避免用户必须精确选到 xwechat_files。
    /// </summary>
    private static IEnumerable<string> SearchRoots(string root)
    {
        yield return root;
        yield return Path.Combine(root, "xwechat_files");
        yield return Path.Combine(root, "WeChat", "xwechat_files");
        yield return Path.Combine(root, "Tencent Files", "xwechat_files");
        yield return Path.Combine(root, "Tencent Files", "WeChat", "xwechat_files");
    }

    public static IReadOnlyList<string> CandidateRoots(string? configuredDirectory = null)
    {
        var roots = new List<string>();

        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            try
            {
                roots.Add(Path.GetFullPath(configuredDirectory.Trim()));
            }
            catch
            {
                // 路径非法时退回自动扫描
            }
        }

        var environment = Environment.GetEnvironmentVariable("STICKERPOCKET_WECHAT_DIR");
        if (!string.IsNullOrWhiteSpace(environment)) roots.Add(environment);

        roots.AddRange(ConfigRoots());

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        roots.Add(@"D:\Tencent Files\WeChat\xwechat_files");
        roots.Add(@"C:\Tencent Files\WeChat\xwechat_files");
        roots.Add(Path.Combine(home, "Documents", "xwechat_files"));
        roots.Add(Path.Combine(home, "Documents", "WeChat Files"));

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> ConfigRoots()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var baseDir = Path.Combine(appData, "Tencent", "xwechat", "config");
        string[] entries;
        try
        {
            entries = Directory.GetFiles(baseDir, "*.ini");
        }
        catch
        {
            yield break;
        }

        foreach (var entry in entries)
        {
            string firstLine;
            try
            {
                firstLine = File.ReadLines(entry).FirstOrDefault()?.Trim() ?? "";
            }
            catch
            {
                continue;
            }

            if (Path.IsPathFullyQualified(firstLine))
            {
                yield return Path.Combine(firstLine, "xwechat_files");
            }
        }
    }

    private static WeChatAccount? AccountAt(string directory)
    {
        var dbPath = Path.Combine(directory, "db_storage", "emoticon", "emoticon.db");
        if (!File.Exists(dbPath)) return null;

        return new WeChatAccount(
            Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            directory,
            dbPath,
            Path.Combine(directory, "business", "emoticon"));
    }
}
