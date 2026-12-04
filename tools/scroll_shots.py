# 用 UIA 的 ScrollPattern 把首页卡片区滚到不同位置各截一张，用来一次看清几十张封面。
#   python tools/scroll_shots.py
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

import uiautomation as auto
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


def grab(path):
    ctypes.windll.shcore.SetProcessDpiAwareness(2)
    u, g = ctypes.windll.user32, ctypes.windll.gdi32
    u.FindWindowW.restype = wintypes.HWND
    u.GetDC.restype = wintypes.HDC
    u.GetDC.argtypes = [wintypes.HWND]
    u.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
    g.CreateCompatibleDC.restype = wintypes.HDC
    g.CreateCompatibleDC.argtypes = [wintypes.HDC]
    g.CreateCompatibleBitmap.restype = wintypes.HBITMAP
    g.CreateCompatibleBitmap.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int]
    g.SelectObject.restype = wintypes.HGDIOBJ
    g.SelectObject.argtypes = [wintypes.HDC, wintypes.HGDIOBJ]
    g.GetDIBits.argtypes = [wintypes.HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT,
                            ctypes.c_void_p, ctypes.c_void_p, wintypes.UINT]
    g.DeleteObject.argtypes = [wintypes.HGDIOBJ]
    g.DeleteDC.argtypes = [wintypes.HDC]
    u.PrintWindow.argtypes = [wintypes.HWND, wintypes.HDC, wintypes.UINT]

    hwnd = u.FindWindowW(None, "KG笔记")
    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    w, h = rc.right, rc.bottom
    hdc = u.GetDC(hwnd)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, w, h)
    g.SelectObject(mem, bmp)
    u.PrintWindow(hwnd, mem, 2)
    bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mem, bmp, 0, h, ctypes.cast(buf, ctypes.c_void_p), ctypes.byref(bmi), 0)
    Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB").save(path)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)


subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)
proc = subprocess.Popen([EXE])
time.sleep(9)
if proc.poll() is not None:
    print("APP EXITED code=%d" % proc.returncode)
    sys.exit(1)

win = auto.WindowControl(searchDepth=1, Name="KG笔记")
if not win.Exists(3):
    print("NO WINDOW")
    sys.exit(2)

# UIA 里卡片区不是标准 ScrollViewer（ItemsRepeater），直接发滚轮事件。
u = ctypes.windll.user32
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "KG笔记")
u.SetForegroundWindow(hwnd)
time.sleep(0.8)
rc = wintypes.RECT()
u.GetWindowRect(hwnd, ctypes.byref(rc))
cx = (rc.left + rc.right) // 2
cy = (rc.top + rc.bottom) // 2
u.SetCursorPos(cx, cy)
time.sleep(0.4)

MOUSEEVENTF_WHEEL = 0x0800


def wheel(notches):
    u.mouse_event(MOUSEEVENTF_WHEEL, 0, 0, -120 * notches, 0)
    time.sleep(1.2)


grab(os.path.join(ROOT, "tools", "_scroll0.png"))
print("shot 0")
for i in range(1, 4):
    wheel(3)
    grab(os.path.join(ROOT, "tools", "_scroll%d.png" % i))
    print("shot %d" % i)
sys.exit(0)

for i, pct in enumerate([0.0, 0.34, 0.68, 1.0]):
    scroller.GetScrollPattern().SetScrollPercent(-1, pct * 100)
    time.sleep(1.2)
    grab(os.path.join(ROOT, "tools", "_scroll%d.png" % i))
    print("shot %d at %.0f%%" % (i, pct * 100))
