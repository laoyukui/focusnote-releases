# 商店截图：把 FocusNote 客户区调整到固定物理尺寸，再用 PrintWindow 离屏抓图。
# 屏幕是 200% DPI，所以按物理像素设窗 -> 布局等价于 1440x810 DIP 的宽屏，再缩到 1920x1080。
# 用法：python store_shot.py <out.png> [clientW clientH]
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")

OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, "tools", "_shot.png")
CW = int(sys.argv[2]) if len(sys.argv) > 2 else 2880
CH = int(sys.argv[3]) if len(sys.argv) > 3 else 1620

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND


def find():
    return u.FindWindowW(None, "焦点笔记")


hwnd = find()
if not hwnd:
    proc = subprocess.Popen([EXE, "--open-first"])
    print("launch pid=" + str(proc.pid))
    for _ in range(60):
        time.sleep(0.5)
        hwnd = find()
        if hwnd:
            break
if not hwnd:
    print("NO WINDOW")
    sys.exit(2)
print("hwnd=" + str(hwnd))

# 先最大化再普通，避免被记忆的"全屏"状态影响
u.ShowWindow(hwnd, 9)
time.sleep(0.4)
u.ShowWindow(hwnd, 9 if False else 9)

# 迭代修正边框，让客户区精确等于 CW x CH
u.MoveWindow(hwnd, 0, 0, CW, CH, True)
time.sleep(0.5)
rc = wintypes.RECT()
for _ in range(6):
    u.GetClientRect(hwnd, ctypes.byref(rc))
    dw, dh = CW - rc.right, CH - rc.bottom
    if abs(dw) <= 1 and abs(dh) <= 1:
        break
    pr = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(pr))
    ww, wh = pr.right - pr.left + dw, pr.bottom - pr.top + dh
    u.MoveWindow(hwnd, 0, 0, ww, wh, True)
    time.sleep(0.4)

u.GetClientRect(hwnd, ctypes.byref(rc))
w, h = rc.right, rc.bottom
print("client=%dx%d" % (w, h))

time.sleep(0.8)
hdc = u.GetDC(hwnd)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, w, h)
g.SelectObject(mem, bmp)
ok = u.PrintWindow(hwnd, mem, 2)

CLONG = ctypes.c_long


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
im.save(OUT)
g.DeleteObject(bmp)
g.DeleteDC(mem)
u.ReleaseDC(hwnd, hdc)
print("saved %s printok=%s %dx%d" % (OUT, ok, w, h))
