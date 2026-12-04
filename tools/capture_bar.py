# 临时自检：启动 Debug 版 → 直接进编辑页 → 离屏截整窗 + 顶部两栏。
# 用 FOCUSNOTE_LIBRARY 指向临时库，避免污染真实笔记；FOCUSNOTE_FORCE_LICENSE=paid 跳过付费墙。
import ctypes
import os
import subprocess
import sys
import tempfile
import time
from ctypes import wintypes
from PIL import Image

CLONG = ctypes.c_long

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Debug",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")

WAIT = float(sys.argv[1]) if len(sys.argv) > 1 else 12.0
HOME = len(sys.argv) > 2 and sys.argv[2] == "home"
LIB = os.path.join(tempfile.gettempdir(), "focusnote_check_lib")
os.makedirs(LIB, exist_ok=True)

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = LIB
env["FOCUSNOTE_FORCE_LICENSE"] = "paid"
args = [EXE] if HOME else [EXE, "--open-first"]
proc = subprocess.Popen(args, env=env)
time.sleep(WAIT)
if proc.poll() is not None:
    print("APP EXITED code=" + str(proc.returncode))
    sys.exit(1)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "KG笔记")
if not hwnd:
    print("NO WINDOW")
    sys.exit(2)

rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
w, h = rc.right, rc.bottom
dpi = u.GetDpiForWindow(hwnd)
scale = dpi / 96.0
print("hwnd=%s client=%dx%d dpi=%d scale=%.2f" % (hwnd, w, h, dpi, scale))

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

out = os.path.join(ROOT, "tools")
im.save(os.path.join(out, "_bar_full.png"))
if HOME:
    # 首页：左栏品牌区 + 顶部栏
    im.crop((0, 0, int(700 * scale), int(300 * scale))).save(os.path.join(out, "_bar_home.png"))
else:
    # 标题栏 40 DIP + 工具栏 56 DIP
    im.crop((0, 0, w, int(96 * scale))).save(os.path.join(out, "_bar_two.png"))
g.DeleteObject(bmp)
g.DeleteDC(mem)
u.ReleaseDC(hwnd, hdc)
print("saved printok=%s %dx%d" % (ok, w, h))
