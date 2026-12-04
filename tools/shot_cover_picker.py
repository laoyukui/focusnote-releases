# 打开「更换封面」弹窗并截图（真实点击路径，UIA）。
#   python tools/shot_cover_picker.py
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

import uiautomation as auto
from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cover_shot import EXE, LIB, build_library  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


def grab(path):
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

    hwnd = u.FindWindowW(None, "焦点笔记")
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


build_library()
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)

env = dict(os.environ, FOCUSNOTE_LIBRARY=LIB, FOCUSNOTE_FORCE_LICENSE="paid")
proc = subprocess.Popen([EXE], env=env)
time.sleep(11)

win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
if not win.Exists(3):
    print("NO WINDOW")
    sys.exit(2)

more = win.ButtonControl(Name="更多操作")
if not more.Exists(3):
    print("找不到 ⋯ 按钮")
    sys.exit(3)
first = more.GetChildren()[0] if more.GetChildren() else more
first.Click()
time.sleep(1.2)

item = auto.MenuItemControl(Name="更换封面…")
if not item.Exists(2):
    print("菜单里没有「更换封面…」")
    proc.terminate()
    sys.exit(4)
item.Click()
time.sleep(2.0)

grab(os.path.join(ROOT, "tools", "_picker_shot.png"))
print("saved tools/_picker_shot.png")
proc.terminate()
