using Microsoft.Web.WebView2.Core;

namespace StickerPocket.Core;

/// <summary>
/// 全进程共享的 WebView2 环境。
/// 同一个用户资料目录只能存在一个环境实例，重复创建会抛
/// "already initialized with a different CoreWebView2Environment"，
/// 因此所有承载 WebView2 的窗口都必须从这里取环境。
/// </summary>
public static class WebViewEnvironment
{
    /// <summary>沿用抖音导入首次使用的资料目录名，避免升级后丢失登录态。</summary>
    private const string ProfileFolder = "douyin-profile";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CoreWebView2Environment? _shared;

    public static async Task<CoreWebView2Environment> GetAsync()
    {
        if (_shared != null) return _shared;

        await Gate.WaitAsync();
        try
        {
            if (_shared != null) return _shared;

            var profile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StickerPocket",
                ProfileFolder);
            Directory.CreateDirectory(profile);

            _shared = await CoreWebView2Environment.CreateWithOptionsAsync(
                null,
                profile,
                new CoreWebView2EnvironmentOptions
                {
                    // 部分环境下默认的 GPU / 沙箱初始化会一直挂起，导致
                    // EnsureCoreWebView2Async 永不返回。这两个参数与 Edge 无头模式一致，
                    // 可稳定规避（实测本机初始化从“永不返回”变为 0.4 秒）。
                    // 后三个参数用于关闭遮挡节流：转码窗口定位在屏幕外，
                    // 否则 Chromium 会把页面判定为不可见并暂停解码与定时器。
                    AdditionalBrowserArguments =
                        "--disable-gpu --no-sandbox " +
                        "--disable-background-timer-throttling " +
                        "--disable-backgrounding-occluded-windows " +
                        "--disable-renderer-backgrounding",
                });
            return _shared;
        }
        finally
        {
            Gate.Release();
        }
    }
}
