"""Decode WeChat WXGF favorites with VoipEngine.dll.

Animated stickers are stored as GIF; still images use the decoder's PNG
output. Runs in a separate process because VoipEngine can corrupt the
host process when called repeatedly.
"""

import argparse
import ctypes
import glob
import json
import multiprocessing
import os
import sys

TH32CS_SNAPPROCESS = 0x00000002
TH32CS_SNAPMODULE = 0x00000008
TH32CS_SNAPMODULE32 = 0x00000010
INVALID_HANDLE = ctypes.c_void_p(-1).value
MAX_OUTPUT = 64 * 1024 * 1024

MAGIC_EXT = {
    b"\x89PNG\r\n\x1a\n": "png",
    b"GIF87a": "gif",
    b"GIF89a": "gif",
    b"\xff\xd8\xff": "jpg",
}

kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)


class PROCESSENTRY32W(ctypes.Structure):
    _fields_ = [
        ("dwSize", ctypes.c_uint32),
        ("cntUsage", ctypes.c_uint32),
        ("th32ProcessID", ctypes.c_uint32),
        ("th32DefaultHeapID", ctypes.c_void_p),
        ("th32ModuleID", ctypes.c_uint32),
        ("cntThreads", ctypes.c_uint32),
        ("th32ParentProcessID", ctypes.c_uint32),
        ("pcPriClassBase", ctypes.c_long),
        ("dwFlags", ctypes.c_uint32),
        ("szExeFile", ctypes.c_wchar * 260),
    ]


class MODULEENTRY32W(ctypes.Structure):
    _fields_ = [
        ("dwSize", ctypes.c_uint32),
        ("th32ModuleID", ctypes.c_uint32),
        ("th32ProcessID", ctypes.c_uint32),
        ("GlblcntUsage", ctypes.c_uint32),
        ("ProccntUsage", ctypes.c_uint32),
        ("modBaseAddr", ctypes.c_void_p),
        ("modBaseSize", ctypes.c_uint32),
        ("hModule", ctypes.c_void_p),
        ("szModule", ctypes.c_wchar * 256),
        ("szExePath", ctypes.c_wchar * 260),
    ]


def weixin_pids():
    snap = kernel32.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
    if snap == INVALID_HANDLE:
        return []
    pids = []
    ent = PROCESSENTRY32W()
    ent.dwSize = ctypes.sizeof(PROCESSENTRY32W)
    ok = kernel32.Process32FirstW(snap, ctypes.byref(ent))
    while ok:
        if ent.szExeFile.lower() == "weixin.exe":
            pids.append(int(ent.th32ProcessID))
        ok = kernel32.Process32NextW(snap, ctypes.byref(ent))
    kernel32.CloseHandle(snap)
    return pids


def dll_from_process():
    flags = TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32
    for pid in weixin_pids():
        snap = kernel32.CreateToolhelp32Snapshot(flags, pid)
        if snap == INVALID_HANDLE:
            continue
        ent = MODULEENTRY32W()
        ent.dwSize = ctypes.sizeof(MODULEENTRY32W)
        ok = kernel32.Module32FirstW(snap, ctypes.byref(ent))
        while ok:
            if ent.szModule.lower() == "voipengine.dll" and os.path.isfile(ent.szExePath):
                path = ent.szExePath
                kernel32.CloseHandle(snap)
                return path
            ok = kernel32.Module32NextW(snap, ctypes.byref(ent))
        kernel32.CloseHandle(snap)
    return None


def dll_from_disk():
    bases = [
        os.environ.get("ProgramFiles"),
        os.environ.get("ProgramFiles(x86)"),
        r"D:\Program Files",
        r"D:\Program Files (x86)",
    ]
    for base in bases:
        if not base:
            continue
        pattern = os.path.join(base, "Tencent", "Weixin", "*", "VoipEngine.dll")
        hits = sorted(glob.glob(pattern))
        if hits:
            return hits[-1]
    return None


def find_dll(explicit):
    if explicit:
        return explicit if os.path.isfile(explicit) else None
    return dll_from_process() or dll_from_disk()


def make_decoder(dll_path):
    os.add_dll_directory(os.path.dirname(dll_path))
    dll = ctypes.WinDLL(dll_path)
    fn = dll.wxam_dec_wxam2pic_5
    fn.restype = ctypes.c_int64
    fn.argtypes = [
        ctypes.c_void_p,
        ctypes.c_int,
        ctypes.c_void_p,
        ctypes.POINTER(ctypes.c_int),
        ctypes.c_void_p,
    ]
    return fn


def extension_of(buf):
    for magic, ext in MAGIC_EXT.items():
        if buf.startswith(magic):
            return ext
    return None


def gif_frames(buf):
    if not buf.startswith((b"GIF87a", b"GIF89a")) or len(buf) < 14:
        return 0
    flags = buf[10]
    off = 13
    if flags & 0x80:
        off += 3 * (1 << ((flags & 7) + 1))
    frames = 0
    while off < len(buf):
        marker = buf[off]
        if marker == 0x3B:
            break
        if marker == 0x21:
            if off + 2 > len(buf):
                return frames
            off += 2
            while off < len(buf):
                size = buf[off]
                off += 1
                if size == 0:
                    break
                off += size
            continue
        if marker == 0x2C:
            if off + 10 > len(buf):
                return frames
            image_flags = buf[off + 9]
            off += 10
            if image_flags & 0x80:
                off += 3 * (1 << ((image_flags & 7) + 1))
            if off >= len(buf):
                return frames
            off += 1
            while off < len(buf):
                size = buf[off]
                off += 1
                if size == 0:
                    break
                off += size
            frames += 1
            continue
        break
    return frames


def decode_mode(fn, out_buf, data, mode):
    in_buf = ctypes.create_string_buffer(bytes(data), len(data))
    out_len = ctypes.c_int(MAX_OUTPUT)
    cfg = ctypes.c_int(mode)
    ret = fn(
        ctypes.cast(in_buf, ctypes.c_void_p),
        len(data),
        ctypes.cast(out_buf, ctypes.c_void_p),
        ctypes.byref(out_len),
        ctypes.byref(cfg),
    )
    size = out_len.value
    if ret != 0 or size <= 0 or size > MAX_OUTPUT:
        return None
    return out_buf.raw[:size]


def decode_one(fn, out_buf, data):
    # 微信表情以动图为主：先试动图模式，命中就直接返回，
    # 省掉原来无论结果如何都会多跑一次 PNG 解码的开销。
    gif = decode_mode(fn, out_buf, data, 3)
    if gif and extension_of(gif) == "gif" and gif_frames(gif) > 1:
        return gif, "gif"

    png = decode_mode(fn, out_buf, data, 1)
    if png:
        ext = extension_of(png)
        if ext:
            return png, ext
    if gif:
        ext = extension_of(gif)
        if ext:
            return gif, ext

    for mode in (2, 0):
        output = decode_mode(fn, out_buf, data, mode)
        if not output:
            continue
        ext = extension_of(output)
        if ext:
            return output, ext
    return None, None


_WORKER = None


def init_worker(dll_path):
    """子进程初始化：各自加载一份解码器，避免多进程共享 DLL 内部状态。"""
    global _WORKER
    _WORKER = (make_decoder(dll_path), ctypes.create_string_buffer(MAX_OUTPUT))


def decode_file(job):
    """子进程任务：解一个文件并直接落盘，返回 (stem, ext)；失败时 ext 为 None。"""
    src, out_dir = job
    fn, out_buf = _WORKER
    stem = os.path.splitext(os.path.basename(src))[0]
    try:
        data = open(src, "rb").read()
    except OSError:
        return stem, None

    out, ext = decode_one(fn, out_buf, data)
    if not out:
        return stem, None

    with open(os.path.join(out_dir, f"{stem}.{ext}"), "wb") as fh:
        fh.write(out)
    return stem, ext


def resolve_jobs(requested, total):
    if requested is not None:
        return max(1, min(requested, 8))
    # 默认取核数一半、最多 4 路：再高就是争抢 CPU 和磁盘，收益反而变小。
    if total < 8:
        return 1
    return max(1, min((os.cpu_count() or 2) // 2, 4))


def run_serial(fn, files, out_dir, total):
    decoded = 0
    animated = 0
    failed = []
    out_buf = ctypes.create_string_buffer(MAX_OUTPUT)
    for index, src in enumerate(files, 1):
        stem = os.path.splitext(os.path.basename(src))[0]
        try:
            try:
                data = open(src, "rb").read()
            except OSError:
                failed.append(stem)
                continue
            out, ext = decode_one(fn, out_buf, data)
            if not out:
                failed.append(stem)
                continue
            with open(os.path.join(out_dir, f"{stem}.{ext}"), "wb") as fh:
                fh.write(out)
            decoded += 1
            if ext == "gif":
                animated += 1
        finally:
            # 进度走 stderr，stdout 末尾那行 JSON 才是调用方解析的结果。
            print(f"PROGRESS {index}/{total}", file=sys.stderr, flush=True)

    return decoded, animated, failed


def run_parallel(dll_path, files, out_dir, jobs, total):
    decoded = 0
    animated = 0
    failed = []
    with multiprocessing.Pool(jobs, initializer=init_worker, initargs=(dll_path,)) as pool:
        for index, (stem, ext) in enumerate(
            pool.imap_unordered(decode_file, [(src, out_dir) for src in files]), 1
        ):
            if ext:
                decoded += 1
                if ext == "gif":
                    animated += 1
            else:
                failed.append(stem)
            print(f"PROGRESS {index}/{total}", file=sys.stderr, flush=True)

    return decoded, animated, failed


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--dll")
    ap.add_argument("--jobs", type=int, default=None, help="并发进程数，默认按 CPU 核数自动选择")
    args = ap.parse_args()

    dll_path = find_dll(args.dll)
    if not dll_path:
        print(json.dumps({"ok": False, "code": "dll-missing", "message": "未找到 VoipEngine.dll"}, ensure_ascii=False))
        return 1

    try:
        fn = make_decoder(dll_path)
    except OSError as exc:
        print(json.dumps({"ok": False, "code": "dll-load", "message": str(exc)}, ensure_ascii=False))
        return 1

    os.makedirs(args.out, exist_ok=True)
    files = sorted(glob.glob(os.path.join(args.src, "*.wxgf")))
    total = len(files)

    jobs = resolve_jobs(args.jobs, total)
    decoded = animated = 0
    failed = []
    if jobs > 1:
        try:
            decoded, animated, failed = run_parallel(dll_path, files, args.out, jobs, total)
        except Exception as exc:  # 进程池崩了就退回单进程，慢一点但不会整段失败
            print(f"并发解码失败（{exc}），改用单进程", file=sys.stderr, flush=True)
            decoded, animated, failed = run_serial(fn, files, args.out, total)
    else:
        decoded, animated, failed = run_serial(fn, files, args.out, total)

    print(
        json.dumps(
            {
                "ok": True,
                "dll": dll_path,
                "total": len(files),
                "decoded": decoded,
                "animated": animated,
                "jobs": jobs,
                "failed": failed[:20],
            },
            ensure_ascii=False,
        )
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
