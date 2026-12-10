using Microsoft.UI.Dispatching;
using StickerPocket.Core.Telegram;

namespace StickerPocket.Views;

/// <summary>
/// 多窗口并行的转码池。
///
/// 每个 <see cref="StickerTranscoderWindow"/> 都持有独立的 WebView2 控件，
/// 在 Chromium 里对应独立的渲染进程，因此多个 worker 的 JS 真正并行执行。
/// 实测（24 核）：单张 512×512 WebM 约 0.5 秒，4 worker 并发转 4 张总耗时 0.65 秒，
/// 相对串行 2.3 秒接近线性（3.5x）。
///
/// 线程约束：WinUI 的 Window 只能在 UI 线程创建、激活与关闭，否则抛
/// COMException 0x8001010E（RPC_E_WRONG_THREAD），且该异常的 Message 为空串。
/// 由于导入流程整体运行在 Task.Run 的后台线程上，池内部的所有窗口操作都必须
/// 切回创建池时所在的 UI 线程。
/// </summary>
public sealed class StickerTranscoderPool : ITelegramTranscoder
{
    private const int MaxWorkers = 4;

    /// <summary>低于这个数量不做并行：初始化开销大于收益。</summary>
    private const int MinBatchForParallel = 8;

    private readonly DispatcherQueue? _ui;
    private readonly List<StickerTranscoderWindow> _workers = new();
    private bool _ready;

    public StickerTranscoderPool()
    {
        _ui = DispatcherQueue.GetForCurrentThread();
    }

    /// <summary>本批任务适合开几个 worker。</summary>
    public static int WorkerCountFor(int requestCount)
    {
        if (requestCount < MinBatchForParallel) return 1;

        var byCpu = Math.Clamp(Environment.ProcessorCount / 4, 1, MaxWorkers);
        var byCount = Math.Max(1, requestCount / MinBatchForParallel);
        return Math.Min(byCpu, byCount);
    }

    /// <summary>创建并初始化所有 worker；单个失败时降级为剩余可用的 worker。</summary>
    public Task EnsureReadyAsync(int workers)
    {
        if (_ready) return Task.CompletedTask;
        return RunOnUiAsync(() => EnsureReadyCoreAsync(workers));
    }

    private async Task EnsureReadyCoreAsync(int workers)
    {
        var count = Math.Clamp(workers, 1, MaxWorkers);
        var pending = new List<Task>(count);
        for (var slot = 0; slot < count; slot++)
        {
            var worker = new StickerTranscoderWindow(slot);
            _workers.Add(worker);

            // 窗口必须在显示状态下才能初始化 WebView2。
            worker.Activate();
            pending.Add(worker.EnsureReadyAsync());
        }

        var failures = new List<string>();
        foreach (var task in pending)
        {
            try
            {
                await task;
            }
            catch (Exception error)
            {
                failures.Add(Describe(error));
            }
        }

        // 只保留初始化成功的窗口。
        for (var index = _workers.Count - 1; index >= 0; index--)
        {
            if (index >= pending.Count || !pending[index].IsFaulted) continue;

            var worker = _workers[index];
            _workers.RemoveAt(index);
            try { worker.Shutdown(); } catch (Exception) { }
        }

        if (_workers.Count == 0)
        {
            throw new InvalidOperationException(
                failures.Count > 0 ? failures[0] : "转码引擎初始化失败");
        }

        _ready = true;
    }

    public async Task<IReadOnlyList<TelegramConvertOutput?>> ConvertAsync(
        IReadOnlyList<TelegramConvertRequest> requests,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        var results = new TelegramConvertOutput?[requests.Count];
        if (requests.Count == 0) return results;

        if (!_ready)
        {
            await EnsureReadyAsync(WorkerCountFor(requests.Count));
        }

        var count = Math.Min(_workers.Count, requests.Count);
        var completed = 0;

        // 轮转分配而非连续切块：单个贴纸的耗时差异可达数倍，轮转能让各 worker 更均衡。
        var tasks = new Task[count];
        for (var slot = 0; slot < count; slot++)
        {
            tasks[slot] = RunWorkerAsync(slot, count);
        }

        await Task.WhenAll(tasks);
        return results;

        async Task RunWorkerAsync(int slot, int workerCount)
        {
            var worker = _workers[slot];
            for (var index = slot; index < requests.Count; index += workerCount)
            {
                cancellationToken.ThrowIfCancellationRequested();

                TelegramConvertOutput? output = null;
                try
                {
                    // ConvertAsync 内部会切回窗口所在的 UI 线程，可从任意线程调用。
                    var single = await worker.ConvertAsync(
                        new[] { requests[index] },
                        null,
                        cancellationToken);
                    output = single.Count > 0 ? single[0] : null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // 单张失败不中断整批，按失败计数由调用方处理。
                    output = null;
                }

                results[index] = output;
                progress?.Report((Interlocked.Increment(ref completed), requests.Count));
            }
        }
    }

    public void Shutdown()
    {
        if (_ui == null || _ui.HasThreadAccess)
        {
            CloseAll();
            return;
        }

        _ui.TryEnqueue(CloseAll);
    }

    private void CloseAll()
    {
        foreach (var worker in _workers)
        {
            try { worker.Shutdown(); } catch (Exception) { }
        }

        _workers.Clear();
        _ready = false;
    }

    /// <summary>把动作切回 UI 线程执行；已在线程上时直接调用。</summary>
    private Task RunOnUiAsync(Func<Task> action)
    {
        if (_ui == null || _ui.HasThreadAccess) return action();

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ui.TryEnqueue(() => _ = InvokeAsync()))
        {
            return Task.FromException(
                new InvalidOperationException("无法切换到界面线程创建转码窗口。"));
        }

        return completion.Task;

        async Task InvokeAsync()
        {
            try
            {
                await action();
                completion.TrySetResult(true);
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        }
    }

    /// <summary>异常描述：部分 WinRT/COM 异常的 Message 为空，此时至少给出类型与 HRESULT。</summary>
    private static string Describe(Exception error)
    {
        var message = error.Message;
        if (!string.IsNullOrWhiteSpace(message)) return message;

        return $"{error.GetType().Name}（HRESULT 0x{error.HResult:X8}）";
    }
}
