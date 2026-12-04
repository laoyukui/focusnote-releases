# 走真实点击路径进编辑页，截整窗 + 裁工具栏，用来看图标实际效果。
#   python tools/shot_editor.py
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
    ok = u.PrintWindow(hwnd, mem, 2)
    bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mem, bmp, 0, h, ctypes.cast(buf, ctypes.c_void_p), ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
    im.save(path)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)
    return im, ok


subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.2)
proc = subprocess.Popen([EXE])
time.sleep(9)

win = auto.WindowControl(searchDepth=1, Name="KG笔记")
if not win.Exists(3):
    print("NO WINDOW")
    sys.exit(2)

cards = []


def walk(node, depth=0):
    if depth > 10:
        return
    for c in node.GetChildren():
        if c.ControlTypeName == "TextControl" and c.Name:
            r = c.BoundingRectangle
            if (r.width() > 80 and r.height() > 20 and r.top > 200 and r.left > 500
                    and "新建笔记" not in c.Name and "空白笔记" not in c.Name
                    and "导入" not in c.Name):
                cards.append(c)
        walk(c, depth + 1)


walk(win)
cards.sort(key=lambda c: (c.BoundingRectangle.top, c.BoundingRectangle.left))
if not cards:
    print("没有卡片")
    sys.exit(3)

win.SetActive()
time.sleep(0.5)
print("打开：", cards[0].Name)
cards[0].Click()
time.sleep(4.5)

im, ok = grab(os.path.join(ROOT, "tools", "_editor_full.png"))
print("full ->", im.size, "printok=", ok)

scale = im.size[0] / 1187.0     # 客户区 1187 DIP
bar = im.crop((0, 0, im.size[0], int(104 * scale)))
bar.save(os.path.join(ROOT, "tools", "_editor_bar.png"))

# 工具图标那一段放大 3 倍，方便看笔画细节
tools = im.crop((int(240 * scale), 0, int(700 * scale), int(104 * scale)))
tools = tools.resize((tools.size[0] * 2, tools.size[1] * 2), Image.LANCZOS)
tools.save(os.path.join(ROOT, "tools", "_editor_tools_zoom.png"))
print("bar / zoom saved")
