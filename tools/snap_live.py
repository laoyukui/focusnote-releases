# 真实指针端到端验证：落笔 → 画一圈 → 松手 → 停 0.6 秒 → 应自己变成标准椭圆。
#
# 这条走的是「保底路径」（StrokesCollected + 定时器），不依赖墨迹线程事件，
# 也正是真机上唯一可靠的那条路。
#
# 用法：python tools/snap_live.py

import ctypes
import math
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
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-snap-live")
OUT = os.path.join(ROOT, "tools", "_snap_live.png")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
g = ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
u.ClientToScreen.restype = wintypes.BOOL
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL


def tail():
    try:
        with open(LOG, "rb") as f:
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def move_abs(x, y):
    """绝对坐标移动。相对位移会经过指针加速曲线，画出来是条斜线而不是圆。"""
    sw, sh = u.GetSystemMetrics(0), u.GetSystemMetrics(1)
    u.mouse_event(0x0001 | 0x8000, int(x * 65535 / sw), int(y * 65535 / sh), 0, 0)


def shot(hwnd, path):
    from PIL import Image
    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    w, h = rc.right, rc.bottom
    if w <= 0 or h <= 0:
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


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)
    shutil.rmtree(TMPLIB, ignore_errors=True)
    os.makedirs(TMPLIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = TMPLIB
    env["FOCUSNOTE_FORCE_NOPEN"] = "1"   # 让鼠标能当笔落墨

    # 启动前清空日志：否则第一轮轮询会匹配到上一次留下的 "SNAP-LIVE ready" 而抢跑
    try:
        open(LOG, "w").close()
    except OSError:
        pass

    print("exe=" + EXE)
    out = open(os.path.join(os.environ.get("TEMP", "."), "snap_live_out.txt"), "wb")
    proc = subprocess.Popen([EXE, "--snap-live"], env=env, stdout=out, stderr=out)

    deadline = time.time() + 90
    text = ""
    while time.time() < deadline:
        text = tail()
        if "SNAP-LIVE ready" in text or "SNAP-LIVE fail" in text:
            break
        time.sleep(1.0)

    if "SNAP-LIVE ready" not in text:
        print("exit=" + str(proc.poll()))
        print("\n".join(text.splitlines()[-12:]))
        proc.kill()
        return 2

    hwnd = u.FindWindowW(None, "KG笔记")
    origin = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    u.SetForegroundWindow(hwnd)
    time.sleep(0.8)

    # 纸面中央画一个半径 80 的圆，约 1.2 秒画完
    cx, cy = origin.x + 620, origin.y + 400
    radius = 80
    steps = 40

    move_abs(cx + radius, cy)
    time.sleep(0.35)
    u.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.12)

    for i in range(1, steps + 1):
        a = 2 * math.pi * i / steps
        move_abs(cx + radius * math.cos(a), cy + radius * math.sin(a))
        time.sleep(0.03)

    print("松手，然后等 1.6 秒（内部应在 0.6 秒时认出来）")
    u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(1.6)

    lines = [ln for ln in tail().splitlines() if "SNAP" in ln]
    print("---- SNAP 日志 ----")
    for ln in lines[-25:]:
        print(ln)

    shot(hwnd, OUT)
    print("shot -> " + OUT)
    proc.kill()

    ok = any("SNAP via wait" in ln for ln in lines) and any("SNAP Ellipse" in ln for ln in lines)
    print("---- 结论 ----")
    print("PASS 松手后自己变成了标准椭圆" if ok else "FAIL 没有变形（见上面的日志）")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
