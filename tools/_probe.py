# 临时排查脚本：启动首页 → 按 UIA 名字点一个元素（文件夹卡 / 面包屑）→ 截图。
# 用法：
#   EXE=... CLICK_NAME="文件夹 2026秋季" OUT=tools/_p1.png python tools/_probe.py
#   EXE=... CLICK_SEQ="文件夹 2026秋季|备课" OUT=tools/_p2.png python tools/_probe.py
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

from PIL import Image

CLONG = ctypes.c_long
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ["EXE"]
OUT = os.environ.get("OUT", os.path.join(ROOT, "tools", "_probe.png"))
SEQS = [s for s in os.environ.get("CLICK_SEQ", os.environ.get("CLICK_NAME", "")).split("|") if s]

import uiautomation as auto  # noqa: E402

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)
proc = subprocess.Popen([EXE])

win = auto.WindowControl(searchDepth=1, Name="KG笔记")
if not win.Exists(10):
    print("NO WINDOW")
    proc.kill()
    sys.exit(2)


def find(node, name, depth=0):
    if depth > 14:
        return None
    for c in node.GetChildren():
        if c.Name == name:
            return c
        hit = find(c, name, depth + 1)
        if hit:
            return hit
    return None


for name in SEQS:
    target = find(win, name)
    if not target:
        # 打印一下当前能看到的元素名，方便对齐
        names = []

        def dump(node, depth=0):
            if depth > 8:
                return
            for c in node.GetChildren():
                if c.Name:
                    names.append(c.Name)
                dump(c, depth + 1)

        dump(win)
        print("NOT FOUND: " + name)
        print("names=" + repr(names[:60]))
        proc.kill()
        sys.exit(3)
    target.Click()
    print("clicked " + name)
    time.sleep(2.0)

if proc.poll() is not None:
    print("APP EXITED code=" + str(proc.returncode))
    sys.exit(1)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "KG笔记")
print("hwnd=" + str(hwnd))

HDC = wintypes.HDC
u.GetDC.argtypes = [wintypes.HWND]
u.GetDC.restype = HDC
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL
u.GetDpiForWindow.argtypes = [wintypes.HWND]
u.GetDpiForWindow.restype = wintypes.UINT
u.PrintWindow.argtypes = [wintypes.HWND, HDC, wintypes.UINT]
u.PrintWindow.restype = wintypes.BOOL
u.ReleaseDC.argtypes = [wintypes.HWND, HDC]
u.ReleaseDC.restype = ctypes.c_int
g.CreateCompatibleDC.argtypes = [HDC]
g.CreateCompatibleDC.restype = HDC
g.CreateCompatibleBitmap.argtypes = [HDC, ctypes.c_int, ctypes.c_int]
g.CreateCompatibleBitmap.restype = wintypes.HBITMAP
g.SelectObject.argtypes = [HDC, wintypes.HGDIOBJ]
g.SelectObject.restype = wintypes.HGDIOBJ
g.DeleteObject.argtypes = [wintypes.HGDIOBJ]
g.DeleteObject.restype = wintypes.BOOL
g.DeleteDC.argtypes = [HDC]
g.DeleteDC.restype = wintypes.BOOL

rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
w, h = rc.right, rc.bottom
dpi = u.GetDpiForWindow(hwnd)
scale = dpi / 96.0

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
g.GetDIBits.argtypes = [HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT,
                        ctypes.c_void_p, ctypes.POINTER(BMIH), wintypes.UINT]
g.GetDIBits.restype = ctypes.c_int
g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
im.save(OUT)
print("saved %s printok=%s %dx%d scale=%.2f" % (OUT, ok, w, h, scale))
