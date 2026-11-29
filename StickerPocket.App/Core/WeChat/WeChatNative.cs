using System.Runtime.InteropServices;

namespace StickerPocket.Core.WeChat;

internal static class WeChatNative
{
    private const uint Th32CsSnapProcess = 0x00000002;
    private const uint Th32CsSnapModule = 0x00000008;
    private const uint Th32CsSnapModule32 = 0x00000010;
    private static readonly IntPtr InvalidHandle = new(-1);

    public static List<(uint Pid, uint Threads)> WeixinProcesses()
    {
        var processes = new List<(uint Pid, uint Threads)>();
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == InvalidHandle) return processes;

        try
        {
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            var ok = Process32FirstW(snapshot, ref entry);
            while (ok)
            {
                if (string.Equals(entry.szExeFile, "Weixin.exe", StringComparison.OrdinalIgnoreCase))
                {
                    processes.Add((entry.th32ProcessID, entry.cntThreads));
                }
                ok = Process32NextW(snapshot, ref entry);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return processes.OrderByDescending((item) => item.Threads).ToList();
    }

    public static string? FindModulePath(string moduleName)
    {
        foreach (var (pid, _) in WeixinProcesses())
        {
            var snapshot = CreateToolhelp32Snapshot(Th32CsSnapModule | Th32CsSnapModule32, pid);
            if (snapshot == InvalidHandle) continue;

            try
            {
                var entry = new ModuleEntry32W { dwSize = (uint)Marshal.SizeOf<ModuleEntry32W>() };
                var ok = Module32FirstW(snapshot, ref entry);
                while (ok)
                {
                    if (string.Equals(entry.szModule, moduleName, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(entry.szExePath)
                        && File.Exists(entry.szExePath))
                    {
                        return entry.szExePath;
                    }
                    ok = Module32NextW(snapshot, ref entry);
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        return null;
    }

    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private static readonly HashSet<uint> ReadableProtections = new()
    {
        0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80,
    };

    public static ProcessMemory? OpenProcessMemory(uint pid)
    {
        var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
        return handle == IntPtr.Zero ? null : new ProcessMemory(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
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
    private struct ModuleEntry32W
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public ulong BaseAddress;
        public ulong AllocationBase;
        public uint AllocationProtect;
        public uint Alignment1;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        public uint Alignment2;
    }

    public sealed class ProcessMemory : IDisposable
    {
        private readonly IntPtr _handle;

        internal ProcessMemory(IntPtr handle)
        {
            _handle = handle;
        }

        public List<(ulong BaseAddress, ulong Size)> Regions()
        {
            var regions = new List<(ulong BaseAddress, ulong Size)>();
            ulong address = 0;
            while (address < 0x7FFF_FFFF_FFFF)
            {
                var info = new MemoryBasicInformation();
                var result = VirtualQueryEx(
                    _handle,
                    (IntPtr)(long)address,
                    out info,
                    (nuint)Marshal.SizeOf<MemoryBasicInformation>());
                if (result == 0) break;

                if (info.State == MemCommit
                    && ReadableProtections.Contains(info.Protect)
                    && info.RegionSize > 0
                    && info.RegionSize <= 512UL * 1024 * 1024)
                {
                    regions.Add((info.BaseAddress, info.RegionSize));
                }

                var next = info.BaseAddress + info.RegionSize;
                if (next <= address) break;
                address = next;
            }
            return regions;
        }

        public byte[]? Read(ulong address, int size)
        {
            if (size <= 0) return Array.Empty<byte>();
            var buffer = new byte[size];
            if (!ReadProcessMemory(_handle, (IntPtr)(long)address, buffer, (nint)size, out var read) || read == IntPtr.Zero)
            {
                return null;
            }

            var actual = (int)(long)read;
            if (actual >= size) return buffer;
            var partial = new byte[actual];
            Array.Copy(buffer, partial, actual);
            return partial;
        }

        public void Dispose()
        {
            CloseHandle(_handle);
        }
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32W entry);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32W entry);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32FirstW(IntPtr snapshot, ref ModuleEntry32W entry);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32NextW(IntPtr snapshot, ref ModuleEntry32W entry);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32", SetLastError = true)]
    private static extern nuint VirtualQueryEx(
        IntPtr process,
        IntPtr address,
        out MemoryBasicInformation information,
        nuint length);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr process,
        IntPtr address,
        [Out] byte[] buffer,
        nint size,
        out IntPtr bytesRead);
}
