namespace StickerPocket.Core;

public static class AppPaths
{
    public static string ResolveDataDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("STICKERPOCKET_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        foreach (var root in EnumerateRoots())
        {
            var desktopData = Path.Combine(root, "desktop", "data");
            if (File.Exists(Path.Combine(desktopData, "library.json")))
            {
                return desktopData;
            }

            var data = Path.Combine(root, "data");
            if (File.Exists(Path.Combine(data, "library.json")))
            {
                return data;
            }
        }

        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StickerPocket");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static IEnumerable<string> EnumerateRoots()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            yield return dir.FullName;
        }
    }
}
