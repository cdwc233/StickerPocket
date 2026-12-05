using System.Text.Json;
using StickerPocket.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Streams;

namespace StickerPocket.Views;

/// <summary>
/// 抖音收藏表情导入窗口：内置浏览器完成登录，页面同源接口读取清单，
/// 随后下载原图并交给页面侧转码，最终写入候选缓存。
/// </summary>
public sealed partial class DouyinImportWindow : Window, IDouyinTranscoder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static CoreWebView2Environment? _sharedEnvironment;

    private readonly LibraryStore _cache;
    private readonly DouyinEmojiService _service = new();
    private readonly TaskCompletionSource<DouyinImportResult?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly string _workingDirectory;

    private CoreWebView2? _core;
    private TaskCompletionSource<IReadOnlyList<DouyinEmojiItem>>? _pendingList;
    private TaskCompletionSource<IReadOnlyDictionary<int, string>>? _pendingConvert;
    private Dictionary<int, string> _converted = new();
    private readonly List<string> _convertErrors = new();
    private List<DouyinEmojiItem> _items = new();
    private bool _busy;
    private bool _closed;
    private bool _cancelRequested;

    public DouyinImportWindow(LibraryStore cache)
    {
        _cache = cache;
        _workingDirectory = Path.Combine(Path.GetTempPath(), "StickerPocket", "douyin", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workingDirectory);
        Directory.CreateDirectory(Path.Combine(_workingDirectory, "in"));
        Directory.CreateDirectory(Path.Combine(_workingDirectory, "out"));

        InitializeComponent();
        Title = "导入抖音收藏表情";
        RootGrid.RequestedTheme = ((App)Application.Current).Settings.ToElementTheme();

        // 与主窗口一致：内容延伸到标题栏，自绘标题区
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;
        }

        RootGrid.ActualThemeChanged += (_, _) => ApplyTitleBarColors();
        ApplyTitleBarColors();

        AppWindow.Resize(new SizeInt32(1120, 840));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        AppWindow.Move(new PointInt32(
            Math.Max(0, (area.WorkArea.Width - 1120) / 2),
            Math.Max(0, (area.WorkArea.Height - 840) / 2)));

        RootGrid.Loaded += OnRootLoaded;
        Closed += OnClosed;
    }

    private void ApplyTitleBarColors()
    {
        var titleBar = AppWindow.TitleBar;
        var isDark = RootGrid.ActualTheme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
        };

        var transparent = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        var foreground = isDark
            ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
            : Windows.UI.Color.FromArgb(255, 24, 24, 24);
        var inactive = isDark
            ? Windows.UI.Color.FromArgb(255, 150, 150, 150)
            : Windows.UI.Color.FromArgb(255, 120, 120, 120);
        var hover = isDark
            ? Windows.UI.Color.FromArgb(38, 255, 255, 255)
            : Windows.UI.Color.FromArgb(18, 0, 0, 0);
        var pressed = isDark
            ? Windows.UI.Color.FromArgb(56, 255, 255, 255)
            : Windows.UI.Color.FromArgb(28, 0, 0, 0);

        titleBar.ButtonBackgroundColor = transparent;
        titleBar.ButtonInactiveBackgroundColor = transparent;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonPressedBackgroundColor = pressed;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = inactive;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
    }

    /// <summary>显示窗口并等待导入结果；用户取消或关闭窗口时返回 null。</summary>
    public Task<DouyinImportResult?> RunAsync()
    {
        Activate();
        return _completion.Task;
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= OnRootLoaded;
        await InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        if (_core != null) return;

        try
        {
            SetStatus("正在启动内置浏览器…", indeterminate: true);
            var environment = await GetSharedEnvironmentAsync();
            await Browser.EnsureCoreWebView2Async(environment);

            _core = Browser.CoreWebView2;
            _core.Settings.IsWebMessageEnabled = true;
            _core.Settings.AreDevToolsEnabled = true;
            _core.Settings.AreDefaultContextMenusEnabled = true;
            _core.Settings.IsStatusBarEnabled = false;

            // 不能用 SetVirtualHostNameToFolderMapping：映射域名下的请求不会触发
            // WebResourceRequested（微软文档明确说明），CORS 头与 OPTIONS 预检就无从处理。
            // 这里用虚构域名 + 全量拦截，自行返回字节并补齐跨源头。
            _core.AddWebResourceRequestedFilter(
                "https://memesync.example/*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);

            _core.WebMessageReceived += OnWebMessage;
            _core.WebResourceRequested += OnWebResourceRequested;
            _core.NavigationCompleted += OnNavigationCompleted;
            _core.ProcessFailed += OnBrowserProcessFailed;
            _core.NewWindowRequested += (_, args) => args.Handled = true;

            SetStatus("正在加载抖音…", indeterminate: true);
            _core.Navigate("https://www.douyin.com/");
        }
        catch (Exception error)
        {
            SetStatus($"内置浏览器初始化失败：{error.Message}。请确认已安装 WebView2 运行时，且应用目录可写。", indeterminate: false);
        }
    }

    /// <summary>
    /// WebView2 环境必须全进程复用：同一控件换环境会抛
    /// "already initialized with a different CoreWebView2Environment"。
    /// 用户资料目录固定在 LocalAppData，避免应用目录不可写导致登录态丢失。
    /// </summary>
    private static async Task<CoreWebView2Environment> GetSharedEnvironmentAsync()
    {
        if (_sharedEnvironment != null) return _sharedEnvironment;

        var profile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StickerPocket",
            "douyin-profile");
        Directory.CreateDirectory(profile);

        _sharedEnvironment = await CoreWebView2Environment.CreateWithOptionsAsync(
            null,
            profile,
            new CoreWebView2EnvironmentOptions());
        return _sharedEnvironment;
    }

    private void OnBrowserProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        SetStatus($"内置浏览器进程异常退出（{args.ProcessFailedKind}），请关闭窗口后重试。", indeterminate: false);
    }

    private async void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess)
        {
            SetStatus($"页面加载失败（{args.WebErrorStatus}）。请检查网络或代理，或点「刷新页面」重试。", indeterminate: false);
            await InjectScriptsAsync();
            SetBusy(false);
            return;
        }

        await InjectScriptsAsync();
        SetBusy(false);
        SetStatus("请在页面上完成登录，然后点击「读取并导入收藏表情」。", indeterminate: false);
    }

    private async Task InjectScriptsAsync()
    {
        if (_core == null) return;

        try
        {
            var baseDirectory = AppContext.BaseDirectory;
            var gifencPath = Path.Combine(baseDirectory, "tools", "gifenc.js");
            var pagePath = Path.Combine(baseDirectory, "tools", "douyin-page.js");
            if (!File.Exists(pagePath))
            {
                SetStatus("缺少页面脚本 tools/douyin-page.js，请重新安装应用。", indeterminate: false);
                return;
            }

            var builder = new System.Text.StringBuilder();
            if (File.Exists(gifencPath))
            {
                builder.AppendLine("(function(){var module={exports:{}};var exports=module.exports;");
                builder.AppendLine(await File.ReadAllTextAsync(gifencPath));
                builder.AppendLine("window.gifenc=module.exports;})();");
            }
            builder.AppendLine(await File.ReadAllTextAsync(pagePath));

            await _core.ExecuteScriptAsync(builder.ToString());
        }
        catch (Exception error)
        {
            SetStatus($"注入页面脚本失败：{error.Message}", indeterminate: false);
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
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
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("type", out var typeElement)) return;

            switch (typeElement.GetString())
            {
                case "douyin-status":
                    OnScriptStatus(root);
                    break;
                case "douyin-channel":
                    OnChannelCheck(root);
                    break;
                case "douyin-progress":
                    OnFetchProgress(root);
                    break;
                case "douyin-list":
                    OnFetchList(root);
                    break;
                case "douyin-error":
                    OnScriptError(root);
                    break;
                case "douyin-convert":
                    OnConvertProgress(root);
                    break;
                case "douyin-converted":
                    OnConvertCompleted(root);
                    break;
            }
        }
    }

    private void OnFetchProgress(JsonElement root)
    {
        var page = root.TryGetProperty("page", out var pageElement) ? pageElement.GetInt32() : 0;
        var count = root.TryGetProperty("count", out var countElement) ? countElement.GetInt32() : 0;
        SetStatus($"正在读取收藏表情… 第 {page} 页，已找到 {count} 个", indeterminate: true);
    }

    private void OnScriptStatus(JsonElement root)
    {
        var message = root.TryGetProperty("message", out var element) ? element.GetString() : null;
        if (!string.IsNullOrWhiteSpace(message)) SetStatus(message, indeterminate: true);
    }

    /// <summary>
    /// 页面自检结果：能否跨源取到宿主提供的文件。异常时转码必然停在 Failed to fetch。
    /// </summary>
    private void OnChannelCheck(JsonElement root)
    {
        var ok = root.TryGetProperty("ok", out var okElement) && okElement.ValueKind == JsonValueKind.True;
        var detail = root.TryGetProperty("detail", out var detailElement) ? detailElement.GetString() : null;

        ChannelDot.Fill = new SolidColorBrush(ok
            ? Windows.UI.Color.FromArgb(255, 76, 175, 80)
            : Windows.UI.Color.FromArgb(255, 235, 110, 110));

        ChannelText.Text = ok
            ? "转码通道：正常"
            : $"转码通道：异常{(string.IsNullOrWhiteSpace(detail) ? "" : $"（{detail}）")}，动图将保留原图";
    }

    private void OnFetchList(JsonElement root)
    {
        var added = MergeItems(ParseItems(root));
        _pendingList?.TrySetResult(_items);

        if (_items.Count == 0)
        {
            SetStatus("没有读到收藏表情。若已登录仍为空，请点「刷新页面」后重试。", indeterminate: false);
            return;
        }

        var animated = _items.Count(item => item.Animated);
        SetStatus($"已读取 {_items.Count} 个（动图 {animated}，静态 {_items.Count - animated}），本次新增 {added} 个，正在开始导入…", indeterminate: false);
    }

    private void OnScriptError(JsonElement root)
    {
        var message = root.TryGetProperty("message", out var element) ? element.GetString() : null;
        message ??= "未知错误";

        _pendingList?.TrySetException(new InvalidOperationException(message));
        SetStatus($"读取失败：{message}。请确认已登录后重试。", indeterminate: false);
    }

    private static List<DouyinEmojiItem> ParseItems(JsonElement root)
    {
        var items = new List<DouyinEmojiItem>();
        if (!root.TryGetProperty("items", out var array) || array.ValueKind != JsonValueKind.Array) return items;

        foreach (var element in array.EnumerateArray())
        {
            var id = element.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            var url = element.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : null;
            var animated = element.TryGetProperty("animated", out var animatedElement)
                           && animatedElement.ValueKind == JsonValueKind.True;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url)) continue;
            items.Add(new DouyinEmojiItem(id, url, animated));
        }

        return items;
    }

    /// <summary>按 id 合并到当前清单，返回新增数量。</summary>
    private int MergeItems(IReadOnlyList<DouyinEmojiItem> incoming)
    {
        var merged = new Dictionary<string, DouyinEmojiItem>(StringComparer.Ordinal);
        foreach (var item in _items) merged[item.Id] = item;

        var added = 0;
        foreach (var item in incoming)
        {
            if (merged.TryAdd(item.Id, item)) added++;
        }

        _items = merged.Values.ToList();
        return added;
    }

    private void OnConvertProgress(JsonElement root)
    {
        var done = root.TryGetProperty("done", out var doneElement) ? doneElement.GetInt32() : 0;
        var failed = root.TryGetProperty("failed", out var failedElement) ? failedElement.GetInt32() : 0;
        var total = root.TryGetProperty("total", out var totalElement) ? totalElement.GetInt32() : 0;
        var index = root.TryGetProperty("index", out var indexElement) ? indexElement.GetInt32() : -1;
        var file = root.TryGetProperty("file", out var fileElement) ? fileElement.GetString() : null;
        var error = root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;

        if (index >= 0)
        {
            if (string.IsNullOrEmpty(file)) _converted.Remove(index);
            else _converted[index] = file;
        }

        if (!string.IsNullOrWhiteSpace(error) && _convertErrors.Count < 4)
        {
            _convertErrors.Add($"第 {index + 1} 张转换失败：{error}");
        }

        if (total > 0)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = Math.Min(100, (done + failed) * 100.0 / total);
            SetStatus($"正在转换格式… {done + failed}/{total}（已完成 {done}，失败 {failed}）", indeterminate: false);
        }
    }

    private void OnConvertCompleted(JsonElement root)
    {
        var done = root.TryGetProperty("done", out var doneElement) ? doneElement.GetInt32() : 0;
        var failed = root.TryGetProperty("failed", out var failedElement) ? failedElement.GetInt32() : 0;
        SetStatus($"格式转换完成：成功 {done} 张，失败 {failed} 张。", indeterminate: false);
        _pendingConvert?.TrySetResult(_converted);
    }

    private const string CorsHeaders =
        "Access-Control-Allow-Origin: *\r\n" +
        "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
        "Access-Control-Allow-Headers: content-type\r\n" +
        "Access-Control-Max-Age: 86400";

    /// <summary>
    /// 页面通过 https://memesync.example 与宿主交换图片字节。
    /// 必须显式补 CORS 头：页面来源是 www.douyin.com，跨源读取会被浏览器拦掉；
    /// POST 携带 image/* 的 content-type 属于非简单请求，还要应答 OPTIONS 预检。
    /// WebResourceRequested 是同步事件，处理器内一旦 await，事件就已返回，
    /// 此时 Response 仍为空会被当成"不拦截"，请求继续走 DNS 解析并失败（Failed to fetch）。
    /// 必须用 deferral 把事件生命周期延长到响应设置完成。
    /// </summary>
    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var environment = sender.Environment;
            var method = (args.Request.Method ?? "GET").ToUpperInvariant();
            var uri = new Uri(args.Request.Uri);
            var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            var isOutput = uri.AbsolutePath.StartsWith("/out/", StringComparison.OrdinalIgnoreCase);

            if (method == "OPTIONS")
            {
                args.Response = environment.CreateWebResourceResponse(null, 204, "No Content", CorsHeaders);
                return;
            }

            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                args.Response = environment.CreateWebResourceResponse(null, 400, "Bad Request", CorsHeaders);
                return;
            }

            if (method == "GET" && string.Equals(name, "ping", StringComparison.OrdinalIgnoreCase))
            {
                // 通道自检：页面注入后会先请求这里，能拿到 pong 说明拦截器与 CORS 都生效
                var payload = System.Text.Encoding.UTF8.GetBytes("pong");
                var stream = new MemoryStream(payload).AsRandomAccessStream();
                args.Response = environment.CreateWebResourceResponse(
                    stream, 200, "OK", $"{CorsHeaders}\r\nContent-Type: text/plain");
                return;
            }

            if (method == "GET" && !isOutput)
            {
                var source = Path.Combine(_workingDirectory, "in", name);
                if (!File.Exists(source))
                {
                    args.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", CorsHeaders);
                    return;
                }

                var stream = await FileRandomAccessStream.OpenAsync(source, FileAccessMode.Read);
                var headers = $"{CorsHeaders}\r\nContent-Type: {ContentTypeFor(name)}";
                args.Response = environment.CreateWebResourceResponse(stream, 200, "OK", headers);
                return;
            }

            if (method == "POST" && isOutput)
            {
                var content = args.Request.Content;
                if (content == null)
                {
                    args.Response = environment.CreateWebResourceResponse(null, 400, "Bad Request", CorsHeaders);
                    return;
                }

                var target = Path.Combine(_workingDirectory, "out", name);
                using (content)
                await using (var file = File.Create(target))
                {
                    await content.AsStreamForRead().CopyToAsync(file);
                }

                args.Response = environment.CreateWebResourceResponse(null, 200, "OK", CorsHeaders);
                return;
            }

            args.Response = environment.CreateWebResourceResponse(null, 405, "Method Not Allowed", CorsHeaders);
        }
        catch (Exception)
        {
            try
            {
                args.Response = sender.Environment.CreateWebResourceResponse(null, 500, "Failed", CorsHeaders);
            }
            catch
            {
                // 上下文已释放
            }
        }
        finally
        {
            try
            {
                deferral.Complete();
            }
            catch
            {
                // deferral 已关闭
            }
        }
    }

    private static string ContentTypeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream",
    };

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _core == null) return;
        _core.Reload();
        SetStatus("正在刷新页面…", indeterminate: true);
    }

    private async void OnFetchClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _core == null) return;

        SetBusy(true);
        if (!await FetchListAsync())
        {
            SetBusy(false);
            return;
        }

        if (_cancelRequested)
        {
            _completion.TrySetResult(null);
            Close();
            return;
        }

        if (_items.Count == 0)
        {
            SetBusy(false);
            return;
        }

        await RunImportAsync();
    }

    /// <summary>读取收藏清单；失败时状态栏已给出提示并返回 false，避免拿上一轮的旧清单去导入。</summary>
    private async Task<bool> FetchListAsync()
    {
        SetStatus("正在读取收藏表情…", indeterminate: true);

        _pendingList = new TaskCompletionSource<IReadOnlyList<DouyinEmojiItem>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await _core!.ExecuteScriptAsync("window.__memesyncDouyin ? window.__memesyncDouyin.fetchList() : 0");
            await _pendingList.Task.WaitAsync(TimeSpan.FromSeconds(120));
            return true;
        }
        catch (Exception error)
        {
            SetStatus($"读取失败：{error.Message}。请确认已登录后重试。", indeterminate: false);
            return false;
        }
        finally
        {
            _pendingList = null;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        var ready = !busy && _core != null;
        RefreshButton.IsEnabled = ready;
        FetchButton.IsEnabled = ready;
    }

    private async Task RunImportAsync()
    {
        SetBusy(true);
        Progress.IsIndeterminate = true;
        Progress.Value = 0;
        SetStatus("正在下载并转换表情…", indeterminate: true);

        // 输出格式固定：动图 → GIF，静态 → PNG（页面侧转码，失败时由服务层回退）
        const string format = "gif";
        var progress = new Progress<SyncProgress>(value =>
        {
            if (value.Total > 0)
            {
                Progress.IsIndeterminate = false;
                Progress.Value = Math.Min(100, value.Processed * 100.0 / value.Total);
            }
            else
            {
                Progress.IsIndeterminate = true;
            }

            SetStatus(value.Message, value.Total <= 0);
        });

        try
        {
            var result = await _service.ImportAsync(
                _cache,
                _items,
                format,
                _workingDirectory,
                this,
                progress,
                _cancellation.Token);

            foreach (var message in _convertErrors) result.Warnings.Add(message);
            _completion.TrySetResult(result);
            Close();
        }
        catch (OperationCanceledException)
        {
            _completion.TrySetResult(null);
            Close();
        }
        catch (Exception error)
        {
            SetStatus($"导入失败：{error.Message}", indeterminate: false);
            SetBusy(false);
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _cancellation.Cancel();
        if (_busy)
        {
            // 读取阶段无法中断脚本，等当前步骤返回后在 OnFetchClick 里收尾
            _cancelRequested = true;
            SetStatus("正在取消…", indeterminate: true);
            return;
        }

        _completion.TrySetResult(null);
        Close();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        if (!_cancellation.IsCancellationRequested) _cancellation.Cancel();
        _completion.TrySetResult(null);

        try
        {
            if (Directory.Exists(_workingDirectory)) Directory.Delete(_workingDirectory, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void SetStatus(string message, bool indeterminate)
    {
        if (_closed) return;
        StatusText.Text = message;
        Progress.IsIndeterminate = indeterminate;
    }

    /* ------------------------------------------------------------------ */
    /* IDouyinTranscoder                                                   */
    /* ------------------------------------------------------------------ */

    public Task PrepareAsync(string workingDirectory)
    {
        Directory.CreateDirectory(Path.Combine(workingDirectory, "in"));
        Directory.CreateDirectory(Path.Combine(workingDirectory, "out"));
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyDictionary<int, string>> ConvertAsync(
        IReadOnlyList<DouyinConvertJob> jobs,
        IProgress<(int Done, int Failed, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        if (_core == null) throw new InvalidOperationException("内置浏览器尚未就绪");

        _converted = new Dictionary<int, string>();
        _convertErrors.Clear();
        _pendingConvert = new TaskCompletionSource<IReadOnlyDictionary<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var payload = JsonSerializer.Serialize(
            jobs.Select(job => new { index = job.Index, src = job.SourceFile, @out = job.OutputStem }),
            JsonOptions);

        SetStatus($"正在转换 {jobs.Count} 张表情…", indeterminate: true);
        await _core.ExecuteScriptAsync(
            $"window.__memesyncDouyin ? window.__memesyncDouyin.convertAll({payload}, 'gif') : 0");

        var result = await _pendingConvert.Task.WaitAsync(TimeSpan.FromMinutes(30), cancellationToken);
        _pendingConvert = null;
        return result;
    }
}
