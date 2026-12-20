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
    /// <summary>随应用分发的 Android Platform-Tools（发布目录下的 tools\platform-tools）。统一只使用这一份 adb。</summary>
    public static string BundledAdbPath => Path.Combine(AppContext.BaseDirectory, "tools", "platform-tools", "adb.exe");

    private AdbInfo? _cachedAdb;

    public void ResetDetection() => _cachedAdb = null;

    private readonly SemaphoreSlim _detectLock = new(1, 1);

    public async Task<AdbInfo> DetectAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedAdb != null) return _cachedAdb;

        await _detectLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedAdb != null) return _cachedAdb;

            var path = BundledAdbPath;
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"未找到内置 ADB：{path}。请确认安装目录完整，或重新安装应用。");
            }

            try
            {
                var (stdout, _) = await ExecAsync(path, new[] { "version" }, cancellationToken);
                var version = stdout.Split('\n').FirstOrDefault()?.Trim() ?? "";
                if (!version.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"内置 ADB 无效（{path}）：未返回 Android Debug Bridge 版本信息。");
                }
                return _cachedAdb = new AdbInfo(path, version);
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new InvalidOperationException($"内置 ADB 无法运行（{path}）：{error.Message}", error);
            }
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
