# 一笔成型·真实交互验证：
#   1）鼠标（当笔用）画一个圆 → 按住不动 1.2 秒 → 松手，看会不会变成标准椭圆；
#   2）变完之后按在右下角圆点上往外拖，看会不会缩放（而不是在纸上多画一道）。
#
# 落笔用相对位移的 mouse_event（SetCursorPos 不投递 WM_MOUSEMOVE，笔迹只有三个点）。
# 用法：python tools/snap_interact.py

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
OUT = os.path.join(ROOT, "tools", "_snap_interact.png")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
g = ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
u.ClientToScreen.restype = wintypes.BOOL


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
    env["FOCUSNOTE_FORCE_NOPEN"] = "1"   # 本机没有可用笔时放行鼠标，才能自动化落笔

    print("exe=" + EXE)
    base = log_size()
    out = open(os.path.join(os.environ.get("TEMP", "."), "snap_interact_out.txt"), "wb")
    proc = subprocess.Popen([EXE, "--snap-demo"], env=env, stdout=out, stderr=out)

    deadline = time.time() + 90
    text = ""
    while time.time() < deadline:
        size = log_size()
        text = tail(0 if size < base else base)
        if "SNAP-DEMO se-px=" in text or "SNAP-DEMO fail" in text:
            break
        time.sleep(1.0)

    if "SNAP-DEMO se-px=" not in text:
        print("exit=" + str(proc.poll()) + " logsize=" + str(log_size()) + " base=" + str(base))
        print("---- 没等到手柄坐标，日志尾部 ----")
        print("\n".join(text.splitlines()[-15:]))
        proc.kill()
        return 2

    line = [ln for ln in text.splitlines() if "SNAP-DEMO se-px=" in ln][0]
    px = line.split("se-px=")[1].strip()
    se_x, se_y = (float(v) for v in px.split(","))
    print("右下角手柄 client=(%.0f,%.0f)" % (se_x, se_y))

    hwnd = u.FindWindowW(None, "KG笔记")
    origin = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    sx, sy = origin.x + se_x, origin.y + se_y
    print("屏幕坐标=(%.0f,%.0f)" % (sx, sy))

    u.SetForegroundWindow(hwnd)
    time.sleep(0.6)

    offset = log_size()

    # ---- 从手柄往右下拖 120×80 像素 ----
    u.SetCursorPos(int(sx), int(sy))
    time.sleep(0.25)
    u.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.12)
    for i in range(12):
        u.mouse_event(0x0001, 10, 7, 0, 0)
        time.sleep(0.04)
    time.sleep(0.15)
    u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(1.2)

    text2 = tail(offset)
    print("---- 拖动后的日志 ----")
    hits = [ln for ln in text2.splitlines() if "SNAP" in ln or "BUILD" in ln]
    for ln in hits[:15]:
        print(ln)

    time.sleep(0.5)
    shot(hwnd, OUT)
    print("shot -> " + OUT)
    proc.kill()

    resized = any("SNAP resize" in ln for ln in hits)
    print("---- 结论 ----")
    if resized:
        print("PASS 按在手柄上进入缩放（没有在纸上多画一笔）")
        return 0
    print("FAIL 手柄没吃到指针（按下去变成写字了）")
    return 1


if __name__ == "__main__":
    sys.exit(main())
