namespace StickerPocket.Core.WeChat;

public sealed record WeChatAccount(string Id, string Directory, string DbPath, string EmoticonDirectory);

public static class WeChatPaths
{
    public static List<WeChatAccount> FindAccounts()
    {
        var accounts = new List<WeChatAccount>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in CandidateRoots())
        {
            if (!Directory.Exists(root)) continue;

            var direct = AccountAt(root);
            if (direct != null && seen.Add(direct.Directory))
            {
                accounts.Add(direct);
            }

            string[] entries;
            try
            {
                entries = Directory.GetDirectories(root);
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

    public static IReadOnlyList<string> CandidateRoots()
    {
        var roots = new List<string>();
        var configured = Environment.GetEnvironmentVariable("STICKERPOCKET_WECHAT_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) roots.Add(configured);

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
