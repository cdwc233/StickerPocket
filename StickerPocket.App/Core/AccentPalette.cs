namespace StickerPocket.Core;

public sealed record AccentPreset(string Hex, string Name);

/// <summary>
/// 主题色预制表。"system" 表示跟随 Windows 个性化里的主题色。
/// </summary>
public static class AccentPalette
{
    public const string System = "system";

    public static IReadOnlyList<AccentPreset> Presets { get; } = new[]
    {
        new AccentPreset("#0078D4", "Windows 蓝"),
        new AccentPreset("#7957F5", "靛紫"),
        new AccentPreset("#D13438", "红"),
        new AccentPreset("#F08C00", "橙"),
        new AccentPreset("#E0A100", "金"),
        new AccentPreset("#2E9E5B", "绿"),
        new AccentPreset("#4A5568", "石墨"),
    };

    /// <summary>解析 #RRGGBB 或 #AARRGGBB。</summary>
    public static bool TryParse(string? value, out Windows.UI.Color color)
    {
        color = Windows.UI.Color.FromArgb(255, 0, 120, 212);
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim();
        if (text.StartsWith('#')) text = text[1..];
        if (text.Length is not (6 or 8)) return false;
        if (!text.All(Uri.IsHexDigit)) return false;

        var offset = text.Length == 8 ? 2 : 0;
        byte Part(int index) => Convert.ToByte(text.Substring(index, 2), 16);

        var alpha = text.Length == 8 ? Part(0) : (byte)255;
        color = Windows.UI.Color.FromArgb(alpha, Part(offset), Part(offset + 2), Part(offset + 4));
        return true;
    }

    /// <summary>把颜色向白色（lighten）或黑色（darken）方向混合 amount（0~1）。</summary>
    public static Windows.UI.Color Mix(Windows.UI.Color color, double amount, bool lighten)
    {
        byte Adjust(byte value) => lighten
            ? (byte)Math.Clamp(value + (255 - value) * amount, 0, 255)
            : (byte)Math.Clamp(value * (1 - amount), 0, 255);

        return Windows.UI.Color.FromArgb(
            color.A, Adjust(color.R), Adjust(color.G), Adjust(color.B));
    }

    public static Windows.UI.Color WithAlpha(Windows.UI.Color color, byte alpha) =>
        Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B);
}
