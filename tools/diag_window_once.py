# 诊断：--snap-live 启动后窗口句柄、位置、PrintWindow 是否可用。
# 只启动、查状态、截一张图，不注入。
import ctypes
import os
import shutil
import subprocess
import time
from ctypes import wintypes

u = ctypes.windll.user32
g = ctypes.windll.gdi32
ctypes.windll.shcore.SetProcessDpiAwareness(2)

u.FindWindowW.restype = wintypes.HWND
u.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.PrintWindow.argtypes = [wintypes.HWND, wintypes.HDC, wintypes.UINT]
u.PrintWindow.restype = wintypes.BOOL

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TMPLIB = os.path.join(os.environ.get("TEMP"), "fn-snap-diag")
shutil.rmtree(TMPLIB, ignore_errors=True)
os.makedirs(TMPLIB, exist_ok=True)

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = TMPLIB
env["FOCUSNOTE_FORCE_NOPEN"] = "1"
exe = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
proc = subprocess.Popen([exe, "--snap-live"], env=env,
                        stdout=open(os.path.join(os.environ["TEMP"], "diag_out.txt"), "wb"))
time.sleep(12)

hwnd = u.FindWindowW(None, "焦点笔记")
print("hwnd=", hwnd)
if not hwnd:
    proc.kill()
    raise SystemExit("NO WINDOW")

wr = wintypes.RECT()
u.GetWindowRect(hwnd, ctypes.byref(wr))
print("winrect=", wr.left, wr.top, wr.right, wr.bottom,
      "visible=", u.IsWindowVisible(hwnd), "iconic=", u.IsIconic(hwnd),
      "fg=", u.GetForegroundWindow() == hwnd)

rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
print("client=", rc.right, "x", rc.bottom)

hdc = u.GetDC(hwnd)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, rc.right, rc.bottom)
g.SelectObject(mem, bmp)
ok = u.PrintWindow(hwnd, mem, 2)
print("PrintWindow ok=", ok)

from PIL import Image


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", ctypes.c_long),
                ("biClrImportant", ctypes.c_long)]


bmi = BMIH(ctypes.sizeof(BMIH), rc.right, -rc.bottom, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(rc.right * rc.bottom * 4)
g.GetDIBits(mem, bmp, 0, rc.bottom, buf, ctypes.byref(bmi), 0)
img = Image.frombuffer("RGBA", (rc.right, rc.bottom), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
out = os.path.join(ROOT, ".workbuddy", "tmp", "diag_win.png")
img.save(out)
small = list(img.resize((64, 36)).getdata())
print("mean=", sum(p[0] + p[1] + p[2] for p in small) / (2304 * 3))
print("saved", out)
proc.kill()
