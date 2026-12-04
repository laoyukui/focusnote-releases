# 启动 FocusNote（可带参数）→ 离屏 PrintWindow 截主窗口 → tools/_ui.png。
# 与 capture_app.py 同一套 DPI-aware + PW_RENDERFULLCONTENT 做法，只是不硬编码 --open-first，
# 方便只看首页（不传参数）或看编辑页（--open-first）。
#   python tools/shot_ui.py            # 停在首页
#   python tools/shot_ui.py --open-first
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes
from PIL import Image

CLONG = ctypes.c_long

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")

ARGS = sys.argv[1:]
WAIT = 8.0
for a in ARGS[:]:
    if a.startswith("--wait="):
        WAIT = float(a.split("=", 1)[1])
        ARGS.remove(a)

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)

proc = subprocess.Popen([EXE] + ARGS)
time.sleep(WAIT)
if proc.poll() is not None:
    print("APP EXITED code=%d (0x%08X)" % (proc.returncode, proc.returncode & 0xFFFFFFFF))
    sys.exit(1)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "焦点笔记")
if not hwnd:
    print("NO WINDOW")
    sys.exit(2)

rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
w, h = rc.right, rc.bottom
dpi = u.GetDpiForWindow(hwnd)
scale = dpi / 96.0
print("client=%dx%d dpi=%d scale=%.2f" % (w, h, dpi, scale))

hdc = u.GetDC(hwnd)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, w, h)
g.SelectObject(mem, bmp)
ok = u.PrintWindow(hwnd, mem, 2)


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", CLONG),
                ("biHeight", CLONG), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", CLONG),
                ("biYPelsPerMeter", CLONG), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(w * h * 4)
g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")

out = os.path.join(ROOT, "tools", "_ui.png")
im.save(out)
g.DeleteObject(bmp)
g.DeleteDC(mem)
u.ReleaseDC(hwnd, hdc)
print("saved printok=%s -> %s %dx%d" % (ok, out, w, h))
