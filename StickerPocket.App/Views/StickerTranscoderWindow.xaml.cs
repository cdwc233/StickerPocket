using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using StickerPocket.Core;
using StickerPocket.Core.Telegram;
using Windows.Graphics;

namespace StickerPocket.Views;

/// <summary>
/// 应用内转码窗口：在 WebView2 里把 TGS / WebM 转成 GIF。
/// 抖音导入窗口与 Telegram 导入共用同一个 WebView2 环境。
/// </summary>
public sealed partial class StickerTranscoderWindow : Window, ITelegramTranscoder
{
    /// <summary>屏幕外定位点：远离任何真实显示器，用户不可见。</summary>
    private const int OffScreenX = -32000;
    private const int OffScreenY = -32000;

    /// <summary>虚拟主机名：必须以 https 加载，否则 VideoDecoder 不暴露（非安全上下文）。</summary>
    private const string VirtualHost = "transcoder.local";

    private readonly Dictionary<string, TaskCompletionSource<TelegramConvertOutput?>> _pending = new();
    private CoreWebView2? _core;
    private TaskCompletionSource<bool>? _ready;
    private int _sequence;
    private string? _consoleNote;


    public StickerTranscoderWindow(int slot = 0)
    {
        InitializeComponent();
        HideFromUser(slot);
    }

    /// <summary>
    /// 把窗口移到屏幕外并移出任务栏 / Alt-Tab。
    /// 不能直接隐藏：WebView2 控件需要窗口处于显示状态才能完成初始化与渲染。
    /// </summary>
    private void HideFromUser(int slot)
    {
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Resize(new SizeInt32(480, 360));
        AppWindow.Move(new PointInt32(OffScreenX, OffScreenY + slot * 400));
    }

    /// <summary>初始化控件并注入转码引擎；每步都有超时，不会无限等待。</summary>
    public async Task EnsureReadyAsync()
    {
        if (_core != null) return;

        await RunStageAsync("正在等待控件加载…", WaitForLoadedAsync, 8);

        var environment = await RunStageAsync(
            "正在准备 WebView2 环境…",
            WebViewEnvironment.GetAsync,
            15);

        await RunStageAsync(
            "正在创建浏览器控件…",
            async () => await Browser.EnsureCoreWebView2Async(environment),
            20);

        _core = Browser.CoreWebView2;
        _core.Settings.IsWebMessageEnabled = true;
        _core.Settings.AreDefaultContextMenusEnabled = false;
        _core.Settings.AreDevToolsEnabled = false;
        _core.Settings.IsStatusBarEnabled = false;
        _core.WebMessageReceived += OnWebMessageReceived;

        _ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 必须导航到 https 安全上下文：VideoDecoder 只在安全上下文暴露，
        // 用 about:blank 会让 WebCodecs 路径不可用（实测 isSecureContext=false）。
        await RunStageAsync("正在加载转码页面…", NavigateToTranscoderPageAsync, 15);
        await RunStageAsync("正在注入转码脚本…", InjectScriptsAsync, 20);

        var completed = await Task.WhenAny(_ready.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        var isReady = completed == _ready.Task && await _ready.Task;
        if (!isReady)
        {
            var probe = await ProbeAsync();
            var detail = string.Join(
                "；",
                new[] { _consoleNote, probe }.Where(note => !string.IsNullOrWhiteSpace(note)));
            throw new InvalidOperationException(
                string.IsNullOrEmpty(detail)
                    ? "转码引擎初始化失败，页面未报告就绪。"
                    : $"转码引擎初始化失败：{detail}");
        }
    }

    private async Task RunStageAsync(string message, Func<Task> action, int seconds)
    {

        var task = action();
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) != task)
        {
            throw new TimeoutException($"{message.TrimEnd('…')}超时（{seconds} 秒）");
        }

        await task;
    }

    private async Task<T> RunStageAsync<T>(string message, Func<Task<T>> action, int seconds)
    {

        var task = action();
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) != task)
        {
            throw new TimeoutException($"{message.TrimEnd('…')}超时（{seconds} 秒）");
        }

        return await task;
    }

    /// <summary>导航到 https 虚拟主机上的转码载体页，等到导航真正完成。</summary>
    private async Task NavigateToTranscoderPageAsync()
    {
        if (_core == null) throw new InvalidOperationException("WebView2 尚未初始化。");

        var tools = Path.Combine(AppContext.BaseDirectory, "tools");
        if (!Directory.Exists(tools))
        {
            throw new DirectoryNotFoundException($"缺少转码资源目录：{tools}");
        }

        _core.SetVirtualHostNameToFolderMapping(
            VirtualHost,
            tools,
            CoreWebView2HostResourceAccessKind.Allow);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            _core!.NavigationCompleted -= OnCompleted;
            if (!args.IsSuccess)
            {
                _consoleNote = $"转码页面加载失败（{args.WebErrorStatus}）";
            }

            completion.TrySetResult(args.IsSuccess);
        }

        _core.NavigationCompleted += OnCompleted;
        _core.Navigate($"https://{VirtualHost}/transcoder.html");

        var done = await Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromSeconds(12)));
        if (done != completion.Task)
        {
            _core.NavigationCompleted -= OnCompleted;
            throw new TimeoutException("转码页面加载超时");
        }

        if (!await completion.Task)
        {
            throw new InvalidOperationException(
                _consoleNote ?? "转码页面加载失败，请确认应用目录下存在 tools\\transcoder.html。");
        }
    }

    private async Task InjectScriptsAsync()
    {
        if (_core == null) throw new InvalidOperationException("WebView2 尚未初始化。");

        var gifenc = await ReadScriptAsync("gifenc.js");
        var lottie = await ReadScriptAsync("lottie.min.js");
        var webm = await ReadScriptAsync("telegram-webm.js");
        var convert = await ReadScriptAsync("telegram-convert.js");

        // gifenc 用 IIFE 局部化 module，避免 lottie 的 UMD 走 CommonJS 分支而不挂到 window。
        await _core.ExecuteScriptAsync(
            "(function(){var module={exports:{}};var exports=module.exports;" +
            gifenc +
            "\nwindow.gifenc=module.exports;})();");
        await _core.ExecuteScriptAsync(lottie);
        await _core.ExecuteScriptAsync(webm);
        await _core.ExecuteScriptAsync(convert);
        await _core.ExecuteScriptAsync(HostScriptBody);
    }

    private static async Task<string> ReadScriptAsync(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "tools", name);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"缺少转码脚本 tools\\{name}，请重新安装应用。", path);
        }

        return await File.ReadAllTextAsync(path);
    }

    private async Task<string> ProbeAsync()
    {
        if (_core == null) return "";

        try
        {
            var json = await _core.ExecuteScriptAsync(
                "JSON.stringify({convert:!!window.TelegramConvert,gifenc:!!window.gifenc," +
                "lottie:!!window.lottie,webm:!!window.TelegramWebm,decoder:typeof VideoDecoder," +
                "secure:isSecureContext,state:document.readyState})");
            return $"页面状态 {json}";
        }
        catch (Exception error)
        {
            return $"页面状态探测失败：{error.Message}";
        }
    }

    /// <summary>页面侧脚本：接收 base64、回传 base64 结果。</summary>
    private const string HostScriptBody = """
        (function () {
          'use strict';
          var host = window.chrome && window.chrome.webview;
          var log = document.getElementById('log');

          function post(message) {
            // 直接传对象：WebView2 会序列化为 JSON，宿主的 WebMessageAsJson 就是对象本身。
            // 若在这里 JSON.stringify，宿主收到的会是一个字符串字面量，需要再解一层。
            if (host) host.postMessage(message);
          }

          function base64ToBytes(value) {
            var binary = atob(value);
            var bytes = new Uint8Array(binary.length);
            for (var index = 0; index < binary.length; index++) bytes[index] = binary.charCodeAt(index);
            return bytes;
          }

          function bytesToBase64(bytes) {
            var chunk = 0x8000;
            var parts = [];
            for (var offset = 0; offset < bytes.length; offset += chunk) {
              parts.push(String.fromCharCode.apply(null, bytes.subarray(offset, offset + chunk)));
            }
            return btoa(parts.join(''));
          }

          if (!host) {
            if (log) log.textContent = '未检测到宿主通道';
            return;
          }

          if (!window.TelegramConvert || !window.gifenc || !window.lottie) {
            var missing = 'convert=' + !!window.TelegramConvert +
              ' gifenc=' + !!window.gifenc +
              ' lottie=' + !!window.lottie;
            post({ type: 'fatal', message: missing });
            if (log) log.textContent = '引擎缺失：' + missing;
            return;
          }

          host.addEventListener('message', function (event) {
            var request = event.data;
            if (typeof request === 'string') {
              try { request = JSON.parse(request); } catch (error) { return; }
            }
            if (!request || request.type !== 'convert') return;

            TelegramConvert.convert(request.kind, base64ToBytes(request.data)).then(function (result) {
              post({
                type: 'done',
                id: request.id,
                data: bytesToBase64(result.bytes),
                frames: result.frames,
                width: result.width,
                height: result.height
              });
              if (log) log.textContent = '已完成 ' + request.kind + ' → GIF';
            }).catch(function (error) {
              post({ type: 'done', id: request.id, error: String((error && error.message) || error) });
              if (log) log.textContent = '转换失败：' + String((error && error.message) || error);
            });
          });

          post({ type: 'ready' });
        })();
        """;

    private async Task WaitForLoadedAsync()
    {
        if (Browser.IsLoaded) return;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            Browser.Loaded -= OnLoaded;
            completion.TrySetResult(true);
        }

        Browser.Loaded += OnLoaded;
        var completed = await Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromSeconds(6)));
        if (completed != completion.Task)
        {
            Browser.Loaded -= OnLoaded;
            throw new TimeoutException("浏览器控件未能加载到界面，请重试。");
        }
    }

    public Task<IReadOnlyList<TelegramConvertOutput?>> ConvertAsync(
        IReadOnlyList<TelegramConvertRequest> requests,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            return ConvertCoreAsync(requests, progress, cancellationToken);
        }

        var completion = new TaskCompletionSource<IReadOnlyList<TelegramConvertOutput?>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async void () =>
            {
                try
                {
                    completion.SetResult(await ConvertCoreAsync(requests, progress, cancellationToken));
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
            }))
        {
            completion.SetException(new InvalidOperationException("无法切换到界面线程执行转码。"));
        }

        return completion.Task;
    }

    private async Task<IReadOnlyList<TelegramConvertOutput?>> ConvertCoreAsync(
        IReadOnlyList<TelegramConvertRequest> requests,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync();

        var results = new List<TelegramConvertOutput?>(requests.Count);
        for (var index = 0; index < requests.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await ConvertOneAsync(requests[index], cancellationToken));
            progress?.Report((index + 1, requests.Count));
        }

        return results;
    }

    private async Task<TelegramConvertOutput?> ConvertOneAsync(
        TelegramConvertRequest request,
        CancellationToken cancellationToken)
    {
        if (_core == null) return null;

        var id = (++_sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var completion = new TaskCompletionSource<TelegramConvertOutput?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "convert",
                id,
                kind = request.Kind,
                data = Convert.ToBase64String(request.Source),
            });
            _core.PostWebMessageAsJson(payload);

            using var registration = cancellationToken.Register(
                () => completion.TrySetCanceled(cancellationToken));
            return await completion.Task;
        }
        finally
        {
            _pending.Remove(id);
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(args.WebMessageAsJson);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            var root = document.RootElement;

            // 兼容页面侧 postMessage(string) 的写法：此时 WebMessageAsJson 是一个字符串字面量，
            // 真正的 JSON 在字符串内部，需要再解析一层。
            if (root.ValueKind == JsonValueKind.String)
            {
                var inner = root.GetString();
                if (string.IsNullOrEmpty(inner)) return;
                using var nested = JsonDocument.Parse(inner);
                if (nested.RootElement.ValueKind != JsonValueKind.Object) return;
                root = nested.RootElement.Clone();
            }

            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("type", out var typeElement)
                || typeElement.GetString() is not { } type)
            {
                return;
            }

            if (type == "ready")
            {
                _ready?.TrySetResult(true);
                return;
            }

            if (type == "fatal")
            {
                _consoleNote = root.TryGetProperty("message", out var fatal)
                               && fatal.GetString() is { } text
                    ? $"页面脚本错误：{text}"
                    : "页面脚本初始化失败";
                _ready?.TrySetResult(false);
                return;
            }

            if (type != "done") return;
            if (!root.TryGetProperty("id", out var idElement)
                || idElement.GetString() is not { } id
                || !_pending.TryGetValue(id, out var completion))
            {
                return;
            }

            if (root.TryGetProperty("error", out _))
            {
                completion.TrySetResult(null);
                return;
            }

            if (!root.TryGetProperty("data", out var dataElement)
                || dataElement.GetString() is not { } base64)
            {
                completion.TrySetResult(null);
                return;
            }

            try
            {
                completion.TrySetResult(new TelegramConvertOutput(
                    Convert.FromBase64String(base64),
                    root.TryGetProperty("frames", out var frames) ? frames.GetInt32() : 0,
                    root.TryGetProperty("width", out var width) ? width.GetInt32() : 0,
                    root.TryGetProperty("height", out var height) ? height.GetInt32() : 0));
            }
            catch (FormatException)
            {
                completion.TrySetResult(null);
            }
        }
    }

    /// <summary>结束转换并关闭窗口。</summary>
    public void Shutdown()
    {
        _ready?.TrySetResult(false);
        foreach (var completion in _pending.Values)
        {
            completion.TrySetResult(null);
        }

        _pending.Clear();
        _core = null;
        Close();
    }
}
