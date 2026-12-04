# 启动 → UIA 点一个按钮/文字 → 截图。用来一屏看全新封面选择器（24 张）。
#   python tools/shot_dialog.py "新建笔记" _cover_picker.png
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

BUTTON = sys.argv[1] if len(sys.argv) > 1 else "新建笔记"
OUT = sys.argv[2] if len(sys.argv) > 2 else "_dialog.png"


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


def grab(path):
    """PrintWindow 抓客户区（含 XAML 弹出层）存 PNG。GDI 句柄在 x64 上是 64 位，
    不显式声明 restype/argtypes 会按 c_int 传，直接 OverflowError。"""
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

    hwnd = u.FindWindowW(None, "焦点笔记")
    if not hwnd:
        print("NO WINDOW")
        sys.exit(2)

    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    w, h = rc.right, rc.bottom

    hdc = u.GetDC(hwnd)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, w, h)
    g.SelectObject(mem, bmp)
    ok = u.PrintWindow(hwnd, mem, 2)

    bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mem, bmp, 0, h, ctypes.cast(buf, ctypes.c_void_p), ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
    im.save(path)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)
    print("saved printok=%s -> %s %dx%d" % (ok, path, w, h))


subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)
proc = subprocess.Popen([EXE])
time.sleep(9)
if proc.poll() is not None:
    print("APP EXITED code=%d" % proc.returncode)
    sys.exit(1)

win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
if not win.Exists(3):
    print("NO WINDOW")
    sys.exit(2)

target = win.ButtonControl(Name=BUTTON)
if not target.Exists(2):
    # 卡片本身是 UserControl（不产生 UIA 按钮），但卡片里的标题文字有 Name，
    # 点文字中心就等于点卡片。
    target = win.TextControl(Name=BUTTON)
    if not target.Exists(3):
        print("找不到：" + BUTTON)
        sys.exit(3)

print("点击 %r @%s" % (target.Name, target.BoundingRectangle))
win.SetActive()
time.sleep(0.6)
try:
    target.GetInvokePattern().Invoke()
except Exception:
    target.Click()
time.sleep(2.5)

grab(os.path.join(ROOT, "tools", OUT))
