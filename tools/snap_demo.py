# 一笔成型自检：跑 --snap-demo，抓一张编辑页截图，打印关键日志。
#
# 验证三件事：
#   1. 手画的圆 → 变椭圆（笔迹 1 笔 → 1 笔，形状是 Ellipse）；
#   2. 拖缩放框 → 形状确实变大（走真实的拖角收尾路径）；
#   3. 涂鸦 → 不变（snapped=False）。
#
# 用法：python tools/snap_demo.py

import ctypes
import os
import shutil
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_CANDIDATES = [
    os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
    os.path.join(ROOT, "src", "FocusNote", "bin", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
]
_BEST = max(_CANDIDATES,
            key=lambda d: os.path.getmtime(os.path.join(d, "FocusNote.dll"))
            if os.path.exists(os.path.join(d, "FocusNote.dll")) else 0)
EXE = os.environ.get("FOCUSNOTE_EXE") or os.path.join(_BEST, "FocusNote.exe")
LOG = os.path.join(os.path.expanduser("~"), "AppData", "Local", "FocusNote", "ink.log")
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-snap-lib")
OUT = os.path.join(ROOT, "tools", "_snap_demo.png")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
g = ctypes.windll.gdi32

u.FindWindowW.restype = wintypes.HWND
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL


def log_size():
    try:
        return os.path.getsize(LOG)
    except OSError:
        return 0


def tail(offset):
    try:
        with open(LOG, "rb") as f:
            f.seek(offset)
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def shot(hwnd, path):
    from PIL import Image

    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    w, h = rc.right, rc.bottom
    if w <= 0 or h <= 0:
        print("no client rect")
        return

    hdc = u.GetDC(hwnd)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, w, h)
    g.SelectObject(mem, bmp)
    u.PrintWindow(hwnd, mem, 2)

    class BMIH(ctypes.Structure):
        _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                    ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                    ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                    ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                    ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", wintypes.DWORD),
                    ("biClrImportant", wintypes.DWORD)]

    bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
    Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB").save(path)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)
    print("shot -> " + path)


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)

    shutil.rmtree(TMPLIB, ignore_errors=True)
    os.makedirs(TMPLIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = TMPLIB

    # 启动前清空日志：否则轮询会匹配到上一轮留下的 "SNAP-DEMO done" 抢跑误判 FAIL
    try:
        open(LOG, "w").close()
    except OSError:
        pass

    base = log_size()
    proc = subprocess.Popen([EXE, "--snap-demo"], env=env)

    deadline = time.time() + 90
    text = ""
    while time.time() < deadline:
        size = log_size()
        text = tail(0 if size < base else base)
        if "SNAP-DEMO done" in text or "SNAP-DEMO fail" in text or "SNAP-DEMO refuse" in text:
            break
        time.sleep(1.0)

    print("---- 关键日志 ----")
    for line in text.splitlines():
        if "SNAP" in line or "HOLDPROBE" in line:
            print(line)

    time.sleep(1.2)
    hwnd = u.FindWindowW(None, "KG笔记")
    if hwnd:
        shot(hwnd, OUT)

    proc.kill()

    ok = ("ok=True" in text and "kind=Ellipse" in text and "grew=True" in text
          and "scribble snapped=False" in text)
    print("---- 结论 ----")
    print("PASS 变形/缩放/防误变 全通过" if ok else "FAIL 见上面的日志")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
