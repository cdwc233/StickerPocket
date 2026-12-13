using System.Runtime.InteropServices;

namespace StickerPocket.Core.WeChat;

/// <summary>
/// 用微信自带的 VoipEngine.dll 解码 .wxgf 表情容器，产出 GIF 或 PNG 字节。
/// 只在独立子进程里调用：该解码器反复使用后可能干扰调用方进程状态，
/// 因此上层始终通过 <see cref="WxamWorker"/> 起独立进程执行。
/// </summary>
internal sealed class WxamDecoder : IDisposable
{
    private const int MaxOutput = 64 * 1024 * 1024;
    private const int OptionsSize = 64; // 解码器只用到前 4 字节，留足余量防止它按结构体写越界
    private const uint LoadWithAlteredSearchPath = 0x00000008;

    private const uint MemCommit = 0x00001000;
    private const uint MemReserve = 0x00002000;
    private const uint MemRelease = 0x00008000;
    private const uint PageReadWrite = 0x04;

    private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] JpegMagic = { 0xFF, 0xD8, 0xFF };

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long DecodeWxam(IntPtr input, int inputLength, IntPtr output, ref int outputLength, IntPtr options);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32")]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32")]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);

    private static readonly byte[] ZeroOptions = new byte[OptionsSize];

    private readonly IntPtr _module;
    private readonly DecodeWxam _decode;

    private IntPtr _input;
    private int _inputSize;
    private IntPtr _output;
    private IntPtr _options;

    private WxamDecoder(IntPtr module, DecodeWxam decode)
    {
        _module = module;
        _decode = decode;
        // 用 VirtualAlloc 而不是 AllocHGlobal：它返回零页，与 Python 的 create_string_buffer 行为一致。
        // 解码器在深层路径会读取输出缓冲的既有内容，未初始化的脏内存会直接触发访问冲突。
        _output = VirtualAlloc(IntPtr.Zero, (UIntPtr)MaxOutput, MemCommit | MemReserve, PageReadWrite);
        _options = VirtualAlloc(IntPtr.Zero, (UIntPtr)OptionsSize, MemCommit | MemReserve, PageReadWrite);
        if (_output == IntPtr.Zero || _options == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"分配解码缓冲区失败（Win32 错误 {Marshal.GetLastWin32Error()}）");
        }
    }

    public string DllPath { get; private init; } = "";

    /// <summary>加载指定 DLL；不要用 NativeLibrary.Load，它会按默认搜索路径解析依赖。</summary>
    public static WxamDecoder Load(string dllPath)
    {
        var module = LoadLibraryExW(dllPath, IntPtr.Zero, LoadWithAlteredSearchPath);
        if (module == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"加载 VoipEngine.dll 失败（Win32 错误 {Marshal.GetLastWin32Error()}）：{dllPath}");
        }

        var address = GetProcAddress(module, "wxam_dec_wxam2pic_5");
        if (address == IntPtr.Zero)
        {
            FreeLibrary(module);
            throw new InvalidOperationException("VoipEngine.dll 中未找到解码函数 wxam_dec_wxam2pic_5");
        }

        var fn = Marshal.GetDelegateForFunctionPointer<DecodeWxam>(address);
        try
        {
            return new WxamDecoder(module, fn) { DllPath = dllPath };
        }
        catch
        {
            FreeLibrary(module);
            throw;
        }
    }

    /// <summary>按「动图优先」的顺序尝试解码，返回 (字节, 扩展名)。</summary>
    public (byte[] Bytes, string Extension)? Decode(byte[] data)
    {
        if (data.Length == 0) return null;

        // 微信表情以动图为主：先试动图模式，命中就返回，避免多跑一次 PNG 解码。
        var gif = DecodeMode(data, 3);
        if (gif != null && ExtensionOf(gif) == "gif" && GifFrameCount(gif) > 1)
        {
            return (gif, "gif");
        }

        var png = DecodeMode(data, 1);
        if (png != null && ExtensionOf(png) is { } pngExtension)
        {
            return (png, pngExtension);
        }

        if (gif != null && ExtensionOf(gif) is { } gifExtension)
        {
            return (gif, gifExtension);
        }

        foreach (var mode in new[] { 2, 0 })
        {
            var output = DecodeMode(data, mode);
            if (output != null && ExtensionOf(output) is { } extension)
            {
                return (output, extension);
            }
        }

        return null;
    }

    private byte[]? DecodeMode(byte[] data, int mode)
    {
        EnsureInput(data.Length);
        Marshal.Copy(data, 0, _input, data.Length);
        // 每次调用都把配置块恢复为零再写模式：解码器可能把它当 in/out 用，残留会带进下一次。
        Marshal.Copy(ZeroOptions, 0, _options, OptionsSize);
        Marshal.WriteInt32(_options, mode);

        var length = MaxOutput;
        var result = _decode(_input, data.Length, _output, ref length, _options);
        if (result != 0 || length <= 0 || length > MaxOutput)
        {
            return null;
        }

        var bytes = new byte[length];
        Marshal.Copy(_output, bytes, 0, length);
        return bytes;
    }

    private void EnsureInput(int length)
    {
        if (_inputSize >= length) return;
        if (_input != IntPtr.Zero) Marshal.FreeHGlobal(_input);
        _inputSize = Math.Max(length, 64 * 1024);
        _input = Marshal.AllocHGlobal(_inputSize);
    }

    private static string? ExtensionOf(byte[] buffer)
    {
        if (buffer.Length >= PngMagic.Length && buffer.AsSpan(0, PngMagic.Length).SequenceEqual(PngMagic))
        {
            return "png";
        }

        if (buffer.Length >= 6)
        {
            var head = System.Text.Encoding.ASCII.GetString(buffer, 0, 6);
            if (head is "GIF87a" or "GIF89a") return "gif";
        }

        if (buffer.Length >= JpegMagic.Length && buffer.AsSpan(0, JpegMagic.Length).SequenceEqual(JpegMagic))
        {
            return "jpg";
        }

        return null;
    }

    /// <summary>数 GIF 的图像描述符个数，用来区分动图与单帧图。</summary>
    internal static int GifFrameCount(byte[] buffer)
    {
        if (buffer.Length < 14) return 0;
        var head = System.Text.Encoding.ASCII.GetString(buffer, 0, 6);
        if (head is not ("GIF87a" or "GIF89a")) return 0;

        var flags = buffer[10];
        var offset = 13;
        if ((flags & 0x80) != 0)
        {
            offset += 3 * (1 << ((flags & 7) + 1));
        }

        var frames = 0;
        while (offset < buffer.Length)
        {
            var marker = buffer[offset];
            if (marker == 0x3B) break;

            if (marker == 0x21)
            {
                if (offset + 2 > buffer.Length) return frames;
                offset += 2;
                while (offset < buffer.Length)
                {
                    var size = buffer[offset];
                    offset += 1;
                    if (size == 0) break;
                    offset += size;
                }

                continue;
            }

            if (marker == 0x2C)
            {
                if (offset + 10 > buffer.Length) return frames;
                var imageFlags = buffer[offset + 9];
                offset += 10;
                if ((imageFlags & 0x80) != 0)
                {
                    offset += 3 * (1 << ((imageFlags & 7) + 1));
                }

                if (offset >= buffer.Length) return frames;
                offset += 1; // LZW 最小码长
                while (offset < buffer.Length)
                {
                    var size = buffer[offset];
                    offset += 1;
                    if (size == 0) break;
                    offset += size;
                }

                frames += 1;
                continue;
            }

            break;
        }

        return frames;
    }

    public void Dispose()
    {
        if (_input != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_input);
            _input = IntPtr.Zero;
        }

        if (_output != IntPtr.Zero)
        {
            VirtualFree(_output, UIntPtr.Zero, MemRelease);
            _output = IntPtr.Zero;
        }

        if (_options != IntPtr.Zero)
        {
            VirtualFree(_options, UIntPtr.Zero, MemRelease);
            _options = IntPtr.Zero;
        }

        if (_module != IntPtr.Zero) FreeLibrary(_module);
    }
}
