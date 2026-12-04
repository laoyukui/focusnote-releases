# 0.9.29 胶带功能截图：跑 --tape-demo，把窗口置顶后用 PrintWindow 抓一张。
#
# 用法：python tools/tape_shot.py [out.png]
# 说明：胶带层是普通 XAML 元素，PrintWindow(PW_RENDERFULLCONTENT) 抓得到；
#      同进程抓屏会全黑，所以这个脚本是独立进程。

import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64")
EXE = os.path.join(BIN, "FocusNote.exe")
LIB = os.path.join(ROOT, "tools", "_probe_lib_tape")
OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, "预览", "0.9.29-胶带.png")

os.makedirs(LIB, exist_ok=True)
os.makedirs(os.path.dirname(OUT), exist_ok=True)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
g = ctypes.windll.gdi32

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = LIB
LOG = os.path.join(os.path.expanduser("~"), "AppData", "Local", "FocusNote", "ink.log")
try:
    os.remove(LOG)
except OSError:
    pass

proc = subprocess.Popen([EXE, "--tape-demo"], env=env,
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

HWND_TOPMOST = -1
SW_SHOWMAXIMIZED = 3


def find_window(title_part, timeout=40):
    end = time.time() + timeout
    found = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def cb(hwnd, _):
        n = u.GetWindowTextLengthW(hwnd)
        if n > 0:
            buf = ctypes.create_unicode_buffer(n + 1)
            u.GetWindowTextW(hwnd, buf, n + 1)
            if title_part in buf.value and u.IsWindowVisible(hwnd):
                found.append((hwnd, buf.value))
        return True

    while time.time() < end:
        found.clear()
        u.EnumWindows(cb, 0)
        if found:
            return found[0]
        time.sleep(0.4)
    return (None, None)


hwnd, title = find_window("TAPE-DEMO")
if not hwnd:
    print("找不到窗口（title 里没有 TAPE-DEMO）")
    proc.terminate()
    sys.exit(1)

print("window:", title)

u.ShowWindow(hwnd, SW_SHOWMAXIMIZED)
u.SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, 0x0001 | 0x0002)
u.SetForegroundWindow(hwnd)
time.sleep(2.0)

rect = wintypes.RECT()
u.GetWindowRect(hwnd, ctypes.byref(rect))
w, h = rect.right - rect.left, rect.bottom - rect.top

hdc = u.GetDC(hwnd)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, w, h)
g.SelectObject(mem, bmp)
# PW_RENDERFULLCONTENT = 2：能抓到合成的墨迹层
ok = u.PrintWindow(hwnd, mem, 2)
u.ReleaseDC(hwnd, hdc)


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", ctypes.c_long),
                ("biClrImportant", ctypes.c_long)]


bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(w * h * 4)
g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)

from PIL import Image

img = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
img.save(OUT)
print("saved", OUT, img.size, "printwindow=", ok)

proc.terminate()
try:
    proc.wait(timeout=5)
except subprocess.TimeoutExpired:
    proc.kill()
