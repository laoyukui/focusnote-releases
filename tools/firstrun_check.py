# 模拟审核员第一次启动：全新空库 + 无手写笔环境，看首启有没有阻塞性向导/弹窗。
import ctypes
import os
import shutil
import subprocess
import sys
import time
from ctypes import wintypes

from PIL import Image

ROOT = r"C:\Users\laoyu\WorkBuddy\焦点笔记"
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
TMPLIB = r"C:\Users\laoyu\AppData\Local\Temp\fn-firstrun-lib"
OUT = os.path.join(ROOT, "tools", "_firstrun.png")

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.2)

shutil.rmtree(TMPLIB, ignore_errors=True)
os.makedirs(TMPLIB, exist_ok=True)
print("temp lib = " + TMPLIB)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = TMPLIB

proc = subprocess.Popen([EXE], env=env)
print("pid=" + str(proc.pid))
time.sleep(14)
if proc.poll() is not None:
    print("EXITED code=" + str(proc.returncode))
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
print("client=%dx%d" % (w, h))

CLONG = ctypes.c_long


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", CLONG),
                ("biHeight", CLONG), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", CLONG),
                ("biYPelsPerMeter", CLONG), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


hdc = u.GetDC(hwnd)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, w, h)
g.SelectObject(mem, bmp)
ok = u.PrintWindow(hwnd, mem, 2)
bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(w * h * 4)
g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
im.save(OUT)
g.DeleteObject(bmp)
g.DeleteDC(mem)
u.ReleaseDC(hwnd, hdc)
print("saved %s printok=%s" % (OUT, ok))
