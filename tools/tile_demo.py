# 端到端验证：导入样张 PDF → 直接跳到 1600% → 等视口高清补丁出现 → 截图。
#
# 验证点：
#   1. 补丁真的出现（日志 TILE-DEMO done patched>=1）
#   2. 截图上看 1600% 的文字是否锐利（人工核对 tools/_tile_demo.png）
#
# 用法：python tools/tile_demo.py [样张名]（默认 测试文档）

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
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-tile-demo")
OUT = os.path.join(ROOT, "tools", "_tile_demo.png")
PDF = os.path.join(ROOT, "samples", (sys.argv[1] if len(sys.argv) > 1 else "测试文档") + ".pdf")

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
    if not os.path.exists(PDF):
        print("找不到样张: " + PDF)
        return 1

    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)
    shutil.rmtree(TMPLIB, ignore_errors=True)
    os.makedirs(TMPLIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = TMPLIB
    env["FOCUSNOTE_TILE_PDF"] = PDF

    # 启动前清空日志，避免上一轮的 "TILE-DEMO done" 抢跑
    try:
        open(LOG, "w").close()
    except OSError:
        pass

    print("exe=" + EXE)
    print("pdf=" + PDF)
    out = open(os.path.join(os.environ.get("TEMP", "."), "tile_demo_out.txt"), "wb")
    proc = subprocess.Popen([EXE, "--tile-demo"], env=env, stdout=out, stderr=out)

    deadline = time.time() + 120
    text = ""
    while time.time() < deadline:
        text = tail()
        if "TILE-DEMO done" in text or "TILE-DEMO fail" in text:
            break
        time.sleep(1.0)

    if "TILE-DEMO done" not in text:
        print("exit=" + str(proc.poll()))
        print("\n".join(text.splitlines()[-15:]))
        proc.kill()
        return 2

    time.sleep(1.5)
    hwnd = u.FindWindowW(None, "焦点笔记")
    if hwnd:
        u.SetForegroundWindow(hwnd)
        time.sleep(0.6)
        shot(hwnd, OUT)
        print("shot -> " + OUT)

    for ln in text.splitlines():
        if "PATCH" in ln or "TILE-DEMO" in ln or "TILE-PROBE" in ln:
            print(ln)

    proc.kill()
    return 0


if __name__ == "__main__":
    sys.exit(main())
