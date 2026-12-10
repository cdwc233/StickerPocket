namespace StickerPocket.Core.Telegram;

/// <summary>一个待转换的动画贴纸。Kind 为 tgs 或 webm。</summary>
public sealed record TelegramConvertRequest(string Kind, byte[] Source);

/// <summary>转换产物。转换失败的条目在结果列表中为 null。</summary>
public sealed record TelegramConvertOutput(byte[] Gif, int Frames, int Width, int Height);

/// <summary>
/// 把 TGS / WebM 动画贴纸转成 GIF 的宿主能力。
/// 实现方通常持有 WebView2：GIF 编码复用项目内已有的 gifenc。
/// </summary>
public interface ITelegramTranscoder
{
    Task<IReadOnlyList<TelegramConvertOutput?>> ConvertAsync(
        IReadOnlyList<TelegramConvertRequest> requests,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken);
}
