using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using StickerPocket.Core.WeChat;

namespace StickerPocket;

/// <summary>
/// 进程入口。带 <c>--wxam-decode</c> 时作为微信表情解码的子进程运行（不创建任何窗口），
/// 否则进入正常的 WinUI 启动流程。
/// XAML 生成的默认 Main 会直接启动界面、无法拦截命令行参数，因此这里用
/// DISABLE_XAML_GENERATED_MAIN 关掉它，自行提供入口。
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (WxamWorker.TryHandle(args, out var exitCode))
        {
            Environment.Exit(exitCode);
            return;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
