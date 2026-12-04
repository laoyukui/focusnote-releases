# 模拟「全新用户首启」：临时空库 + 不干扰已安装的商店版（不 taskkill，按 PID 找窗口）。
# 产物：tools/_firstrun_clean.png（按物理像素原尺寸，用于判断清晰度）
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
TMPLIB = r"C:\Users\laoyu\AppData\Local\Temp\fn-clean-lib"
OUT = os.path.join(ROOT, "tools", "_firstrun_clean.png")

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

u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.EnumWindows.restype = wintypes.BOOL
WNDENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

found = []


def cb(hwnd, lp):
    pid = wintypes.DWORD()
    u.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    if pid.value == proc.pid and u.IsWindowVisible(hwnd):
        found.append(hwnd)
    return True


u.EnumWindows(WNDENUMPROC(cb), 0)
if not found:
    print("NO WINDOW for pid")
    proc.terminate()
    sys.exit(2)
hwnd = found[0]

# 顺带报告进程 DPI 感知级别（0=Unaware 2=PerMonitor）
k = ctypes.windll.kernel32
s = ctypes.windll.shcore
k.OpenProcess.restype = wintypes.HANDLE
h = k.OpenProcess(0x0400, False, proc.pid)
v = ctypes.c_int(0)
s.GetProcessDpiAwareness(wintypes.HANDLE(h), ctypes.byref(v))
k.CloseHandle(wintypes.HANDLE(h))
print("dpi awareness = %d" % v.value)

rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
w, hgt = rc.right, rc.bottom
print("client(物理像素)=%dx%d" % (w, hgt))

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
bmp = g.CreateCompatibleBitmap(hdc, w, hgt)
g.SelectObject(mem, bmp)
ok = u.PrintWindow(hwnd, mem, 2)
bmi = BMIH(ctypes.sizeof(BMIH), w, -hgt, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(w * hgt * 4)
g.GetDIBits(mem, bmp, 0, hgt, buf, ctypes.byref(bmi), 0)
im = Image.frombuffer("RGBA", (w, hgt), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
im.save(OUT)
g.DeleteObject(bmp)
g.DeleteDC(mem)
u.ReleaseDC(hwnd, hdc)
print("saved %s printok=%s" % (OUT, ok))
proc.terminate()
