using System.Diagnostics;
using System.Text;

namespace StickerPocket.Core;

public sealed record AdbInfo(string Path, string Version);

public sealed record AndroidDevice(string Serial, string State, string? Model, string? Product, string? Device);

public sealed record DeviceSelection(AdbInfo Adb, AndroidDevice Device);

public sealed class AdbException : Exception
{
    public AdbException(string message, string? standardOutput = null, string? standardError = null)
        : base(message)
    {
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    public string? StandardOutput { get; }
    public string? StandardError { get; }
}

public sealed class AdbService
{
    private static string ManagedToolsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StickerPocket", "platform-tools");
    private AdbInfo? _cachedAdb;

    public string? SelectedPath { get; set; }
    public void ResetDetection() => _cachedAdb = null;

    public async Task<AdbInfo> ValidateAsync(string path, CancellationToken cancellationToken = default)
    {
        var (stdout, _) = await ExecAsync(path, new[] { "version" }, cancellationToken);
        var version = stdout.Split('\n').FirstOrDefault()?.Trim() ?? "";
        if (!version.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("所选程序不是有效的 ADB。 ");
        return new AdbInfo(path, version);
    }

    private readonly SemaphoreSlim _detectLock = new(1, 1);

    public async Task<AdbInfo> DetectAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedAdb != null) return _cachedAdb;

        await _detectLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedAdb != null) return _cachedAdb;

            if (!string.IsNullOrWhiteSpace(SelectedPath))
            {
                try { return _cachedAdb = await ValidateAsync(SelectedPath, cancellationToken); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    throw new InvalidOperationException($"已选择的 ADB 不可用：{error.Message}", error);
                }
            }

            var errors = new List<string>();
            foreach (var candidate in AdbCandidates())
            {
                try
                {
                    var (stdout, _) = await ExecAsync(candidate, new[] { "version" }, cancellationToken);
                    var version = stdout.Split('\n').FirstOrDefault()?.Trim() ?? "";
                    _cachedAdb = new AdbInfo(candidate, version);
                    return _cachedAdb;
                }
                catch (Exception error)
                {
                    errors.Add($"{candidate}: {error.Message}");
                }
            }

            throw new InvalidOperationException(
                "未找到 adb。请安装 Android SDK Platform-Tools，或在启动前设置 ADB_PATH 指向 adb.exe。",
                new AggregateException(errors.Select((message) => new InvalidOperationException(message))));
        }
        finally
        {
            _detectLock.Release();
        }
    }

    public async Task<(AdbInfo Adb, List<AndroidDevice> Devices)> ListDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        var adb = await DetectAsync(cancellationToken);
        var (stdout, _) = await ExecAsync(adb.Path, new[] { "devices", "-l" }, cancellationToken);
        return (adb, ParseDevices(stdout));
    }

    public static AndroidDevice PickDevice(IReadOnlyList<AndroidDevice> devices)
    {
        var wanted = Environment.GetEnvironmentVariable("ADB_SERIAL");
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var found = devices.FirstOrDefault((device) => device.Serial == wanted);
            if (found == null) throw new InvalidOperationException($"没有找到序列号为 {wanted} 的设备");
            return found;
        }

        var online = devices.FirstOrDefault((device) => device.State == "device");
        if (online != null) return online;

        var unauthorized = devices.FirstOrDefault((device) => device.State == "unauthorized");
        if (unauthorized != null) throw new InvalidOperationException("手机未授权 USB 调试，请在手机上点“允许”。");

        var offline = devices.FirstOrDefault((device) => device.State == "offline");
        if (offline != null) throw new InvalidOperationException("设备处于 offline 状态，请重新插拔 USB 后再试。");

        throw new InvalidOperationException("未检测到 Android 设备，请连接数据线并确认 USB 调试已开启。");
    }

    public async Task<DeviceSelection> RequireDeviceAsync(CancellationToken cancellationToken = default)
    {
        var (adb, devices) = await ListDevicesAsync(cancellationToken);
        return new DeviceSelection(adb, PickDevice(devices));
    }

    public async Task OpenDeveloperSettingsAsync(CancellationToken cancellationToken = default)
    {
        var selection = await RequireDeviceAsync(cancellationToken);
        await ExecAsync(
            selection.Adb.Path,
            new[]
            {
                "-s",
                selection.Device.Serial,
                "shell",
                "am",
                "start",
                "-a",
                "android.settings.APPLICATION_DEVELOPMENT_SETTINGS",
            },
            cancellationToken);
    }

    public async Task<string> ShellAsync(
        string serial,
        string command,
        CancellationToken cancellationToken = default)
    {
        var adb = await DetectAsync(cancellationToken);
        var (stdout, _) = await ExecAsync(
            adb.Path,
            new[] { "-s", serial, "shell", command },
            cancellationToken);
        return stdout;
    }

    public async Task<bool> PullAsync(
        string serial,
        string remoteDirectory,
        string localDirectory,
        CancellationToken cancellationToken = default)
    {
        var adb = await DetectAsync(cancellationToken);

        if (Directory.Exists(localDirectory))
        {
            Directory.Delete(localDirectory, true);
        }
        else if (File.Exists(localDirectory))
        {
            File.Delete(localDirectory);
        }

        var parent = Path.GetDirectoryName(localDirectory);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        await ExecAsync(
            adb.Path,
            new[] { "-s", serial, "pull", remoteDirectory, localDirectory },
            cancellationToken);

        return Directory.Exists(localDirectory) || File.Exists(localDirectory);
    }

    /// <summary>常见的 adb.exe 所在目录，顺序与自动检测一致；也供文件选择框定位起始位置。</summary>
    public static IReadOnlyList<string> CandidateDirectories()
    {
        var directories = new List<string>();

        var configured = Environment.GetEnvironmentVariable("ADB_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var directory = Path.GetDirectoryName(configured);
            if (!string.IsNullOrWhiteSpace(directory)) directories.Add(directory);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            directories.Add(Path.Combine(localAppData, "Android", "Sdk", "platform-tools"));
        }

        foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var root = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(root)) directories.Add(Path.Combine(root, "platform-tools"));
        }

        directories.Add(ManagedToolsDirectory);

        return directories.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IReadOnlyList<string> AdbCandidates()
    {
        var candidates = new List<string>();

        var configured = Environment.GetEnvironmentVariable("ADB_PATH");
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);

        foreach (var directory in CandidateDirectories())
        {
            var exe = Path.Combine(directory, "adb.exe");
            if (File.Exists(exe)) candidates.Add(exe);
        }

        candidates.Add("adb");
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<AndroidDevice> ParseDevices(string stdout)
    {
        var devices = new List<AndroidDevice>();
        foreach (var rawLine in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.Ordinal) || line.StartsWith('*'))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var serial = parts[0];
            var state = parts[1];
            var info = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts.Skip(2))
            {
                var index = part.IndexOf(':');
                if (index > 0)
                {
                    info[part[..index]] = part[(index + 1)..];
                }
            }

            info.TryGetValue("model", out var model);
            info.TryGetValue("product", out var product);
            info.TryGetValue("device", out var device);
            devices.Add(new AndroidDevice(serial, state, model, product, device));
        }
        return devices;
    }

    private static async Task<(string Stdout, string Stderr)> ExecAsync(
        string fileName,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"无法启动 {fileName}");
            }
        }
        catch (Exception error) when (error is not InvalidOperationException)
        {
            throw new InvalidOperationException($"无法启动 {fileName}: {error.Message}", error);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new AdbException(
                $"adb 执行失败（退出码 {process.ExitCode}）：{detail.Trim()}",
                stdout,
                stderr);
        }

        return (stdout, stderr);
    }
}
