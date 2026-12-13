using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace StickerPocket.Core.WeChat;

/// <summary>
/// 微信表情解码的独立进程入口（<c>StickerPocket.App.exe --wxam-decode</c>）。
/// 之所以单开进程：VoipEngine.dll 反复解码后可能干扰调用方进程，
/// 放在子进程里崩了也不影响主界面。
/// 协议与旧版 Python 脚本一致：stderr 每行 <c>PROGRESS 已完成/总数</c>，stdout 最后一行是结果 JSON。
/// </summary>
internal static class WxamWorker
{
    private const string Switch = "--wxam-decode";
    private const int SnapshotProcesses = 0x00000002;
    private const int SnapshotModules = 0x00000008 | 0x00000010;

    private static readonly IntPtr InvalidHandle = new(-1);

    public static bool TryHandle(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (!args.Any(arg => string.Equals(arg, Switch, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        exitCode = Run(args);
        return true;
    }

    private static int Run(string[] args)
    {
        var source = Value(args, "--src");
        var output = Value(args, "--out");
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(output))
        {
            WriteResult(new { ok = false, code = "args", message = "缺少 --src 或 --out" });
            return 1;
        }

        var dll = FindDll(Value(args, "--dll"));
        if (dll == null)
        {
            WriteResult(new
            {
                ok = false,
                code = "dll-missing",
                message = "未找到微信的 VoipEngine.dll。请确认本机已安装微信，并启动过一次。",
            });
            return 1;
        }

        WxamDecoder decoder;
        try
        {
            decoder = WxamDecoder.Load(dll);
        }
        catch (Exception error)
        {
            WriteResult(new { ok = false, code = "dll-load", message = error.Message });
            return 1;
        }

        Directory.CreateDirectory(output);
        var all = Directory.Exists(source)
            ? Directory.GetFiles(source, "*.wxgf").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray()
            : Array.Empty<string>();

        // 上层按批调用本进程：VoipEngine 解几十张之后内部状态会坏掉，
        // 换新进程相当于把它的脏状态一起丢掉（旧 Python 版靠多进程达到同样效果）。
        var skip = ParseInt(args, "--skip") ?? 0;
        var take = ParseInt(args, "--take") ?? all.Length;
        var files = all.Skip(Math.Max(0, skip)).Take(Math.Max(0, take)).ToArray();

        var decoded = 0;
        var animated = 0;
        var failed = new List<string>();

        using (decoder)
        {
            for (var index = 0; index < files.Length; index++)
            {
                var file = files[index];
                var stem = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var data = File.ReadAllBytes(file);
                    var result = decoder.Decode(data);
                    if (result is { } hit)
                    {
                        File.WriteAllBytes(Path.Combine(output, $"{stem}.{hit.Extension}"), hit.Bytes);
                        decoded++;
                        if (hit.Extension == "gif") animated++;
                    }
                    else
                    {
                        failed.Add(stem);
                    }
                }
                catch (IOException)
                {
                    failed.Add(stem);
                }
                catch (UnauthorizedAccessException)
                {
                    failed.Add(stem);
                }

                Console.Error.WriteLine($"PROGRESS {index + 1}/{files.Length}");
                Console.Error.Flush();
            }
        }

        WriteResult(new
        {
            ok = true,
            dll,
            total = files.Length,
            grand = all.Length,
            decoded,
            animated,
            jobs = 1,
            failed = failed.Take(20).ToArray(),
        });
        return 0;
    }

    private static int? ParseInt(string[] args, string name)
    {
        var raw = Value(args, name);
        return int.TryParse(raw, out var value) ? value : null;
    }

    private static void WriteResult(object payload)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(payload));
        Console.Out.Flush();
    }

    private static string? Value(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static string? FindDll(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("STICKERPOCKET_VOIPENGINE_DLL");
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment))
        {
            return fromEnvironment;
        }

        return FromRunningWeChat() ?? FromDisk();
    }

    /// <summary>微信正在运行：直接取它已加载的模块，版本一定对得上。</summary>
    private static string? FromRunningWeChat()
    {
        foreach (var pid in WeChatProcessIds())
        {
            var snapshot = CreateToolhelp32Snapshot(SnapshotModules, (uint)pid);
            if (snapshot == InvalidHandle) continue;

            try
            {
                var entry = new MODULEENTRY32W
                {
                    dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>(),
                    szModule = string.Empty,
                    szExePath = string.Empty,
                };

                if (!Module32FirstW(snapshot, ref entry)) continue;
                do
                {
                    if (entry.szModule.Equals("VoipEngine.dll", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(entry.szExePath)
                        && File.Exists(entry.szExePath))
                    {
                        return entry.szExePath;
                    }
                }
                while (Module32NextW(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        return null;
    }

    private static IEnumerable<int> WeChatProcessIds()
    {
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == InvalidHandle) yield break;

        try
        {
            var entry = new PROCESSENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>(),
                szExeFile = string.Empty,
            };

            if (!Process32FirstW(snapshot, ref entry)) yield break;
            do
            {
                if (entry.szExeFile.Equals("weixin.exe", StringComparison.OrdinalIgnoreCase))
                {
                    yield return (int)entry.th32ProcessID;
                }
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>微信未运行：按安装目录找，取版本号最大的那一份。</summary>
    private static string? FromDisk()
    {
        var roots = new List<string?>();
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        roots.Add(@"D:\Program Files");
        roots.Add(@"D:\Program Files (x86)");

        var hits = new List<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root)) continue;
            var weixin = Path.Combine(root, "Tencent", "Weixin");
            if (!Directory.Exists(weixin)) continue;

            foreach (var versionDirectory in Directory.GetDirectories(weixin))
            {
                var candidate = Path.Combine(versionDirectory, "VoipEngine.dll");
                if (File.Exists(candidate)) hits.Add(candidate);
            }
        }

        return hits.Count == 0 ? null : hits.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Last();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(int flags, uint processId);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32FirstW(IntPtr snapshot, ref MODULEENTRY32W entry);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32NextW(IntPtr snapshot, ref MODULEENTRY32W entry);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
