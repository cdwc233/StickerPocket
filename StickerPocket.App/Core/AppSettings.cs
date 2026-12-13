using System.Text.Json;
using Microsoft.UI.Xaml;

namespace StickerPocket.Core;

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public string Theme { get; set; } = "system";

    /// <summary>主题色："system" 跟随 Windows，或 #RRGGBB 形式的预制颜色。</summary>
    public string AccentColor { get; set; } = AccentPalette.System;
    public string? AdbPath { get; set; }
    /// <summary>导入时自动 OCR 识别文字。默认关闭：模型推理会明显拖慢批量导入，需要时再开。</summary>
    public bool OcrEnabled { get; set; }

    /// <summary>导入时用本地模型自动打标签。默认关闭，理由同上。</summary>
    public bool TaggingEnabled { get; set; }

    /// <summary>手动指定的电脑 QQ 目录：可以是账号目录，也可以是它的上级根目录。</summary>
    public string? PcQqDirectory { get; set; }

    /// <summary>手动指定的微信目录：可以是账号目录、xwechat_files 或它的上级目录。</summary>
    public string? WeChatDirectory { get; set; }

    /// <summary>手动指定的 Telegram tdata 目录；为空则自动查找标准位置与运行中的客户端。</summary>
    public string? TelegramDirectory { get; set; }

    /// <summary>导入 Telegram 时使用的账号目录名；为空表示第一个账号。</summary>
    public string? TelegramAccount { get; set; }

    /// <summary>导入电脑 QQ 时使用的账号目录名；为空则取最近活跃的账号。</summary>
    public string? PcQqAccount { get; set; }

    /// <summary>导入微信时使用的账号目录名；为空则取最近活跃的账号。</summary>
    public string? WeChatAccount { get; set; }

    /// <summary>导入手机 QQ 时使用的 QQ 号；为空表示读取全部账号的收藏。</summary>
    public string? PhoneQqAccount { get; set; }

    /// <summary>MemeCub 账号的 API key（mb_ 开头）。为空时走匿名配额（每 IP 每天 20 次）。</summary>
    public string? MemecubApiKey { get; set; }

    public static AppSettings Load(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "settings.json");
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions)
                           ?? new AppSettings();
            settings.Theme = NormalizeTheme(settings.Theme);
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, "settings.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temp, path, true);
    }

    public ElementTheme ToElementTheme()
    {
        return Theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    private static string NormalizeTheme(string? theme)
    {
        return theme?.Trim().ToLowerInvariant() switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => "system",
        };
    }
}
