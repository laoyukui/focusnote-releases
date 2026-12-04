# 一次性：启动 FocusNote --open-title <标题> --lasso-probe，等探针跑完，PrintWindow 离屏截图。
# 只读：探针只选不删。用 FOCUSNOTE_EXE / FOCUSNOTE_LIBRARY / LASSO_TITLE / LASSO_OUT 控制。
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes
from PIL import Image

EXE = os.environ.get("FOCUSNOTE_EXE") or os.path.join(
    os.environ.get("TEMP", "."), "kgtest-0966", "FocusNote.exe")
LIB = os.environ.get("FOCUSNOTE_LIBRARY") or os.path.join(
    os.environ.get("LOCALAPPDATA", "."), "FocusNote", "library")
TITLE = os.environ.get("LASSO_TITLE") or ""
PAGE_ARG = os.environ.get("LASSO_PAGE_ARG") or "--lasso-probe"
OUT = os.environ.get("LASSO_OUT") or os.path.join(
    os.path.dirname(os.path.abspath(__file__)), "_lasso_bar.png")
LOG = os.path.join(os.environ.get("LOCALAPPDATA", "."), "FocusNote", "ink.log")

print("exe=" + EXE)
print("lib=" + LIB)

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.2)
try:
    open(LOG, "w", encoding="utf-8").close()
except OSError:
    pass

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = LIB

args = [EXE, "--open-title", TITLE, PAGE_ARG] if TITLE else [EXE, PAGE_ARG]
proc = subprocess.Popen(args, env=env, stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL)

deadline = time.time() + 60
ready = False
while time.time() < deadline:
    try:
        text = open(LOG, "r", encoding="utf-8", errors="ignore").read()
    except OSError:
        text = ""
    if "LASSO-PROBE page=" in text or "LASSO-PROBE no strokes" in text:
        ready = True
        break
    if proc.poll() is not None:
        print("APP EXITED", proc.returncode)
        break
    time.sleep(0.4)

print("ready=", ready)
print([l for l in (text.splitlines() if ready else []) if "LASSO-PROBE" in l][-1:])

if not ready:
    proc.kill()
    raise SystemExit(2)

time.sleep(2.0)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "焦点笔记")
if not hwnd:
    import uiautomation as auto
    for c in auto.GetRootControl().GetChildren():
        if c.ControlTypeName == "WindowControl" and c.Name and (
                "焦点" in c.Name or "笔记" in c.Name or "PROBE" in c.Name):
            hwnd = c.NativeWindowHandle
            break
if not hwnd:
    print("NO WINDOW")
    proc.kill()
    raise SystemExit(3)

HDC = wintypes.HDC
u.GetDC.argtypes = [wintypes.HWND]; u.GetDC.restype = HDC
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL
u.PrintWindow.argtypes = [wintypes.HWND, HDC, wintypes.UINT]
u.PrintWindow.restype = wintypes.BOOL
u.ReleaseDC.argtypes = [wintypes.HWND, HDC]; u.ReleaseDC.restype = ctypes.c_int
g.CreateCompatibleDC.argtypes = [HDC]; g.CreateCompatibleDC.restype = HDC
g.CreateCompatibleBitmap.argtypes = [HDC, ctypes.c_int, ctypes.c_int]
g.CreateCompatibleBitmap.restype = wintypes.HBITMAP
g.SelectObject.argtypes = [HDC, wintypes.HGDIOBJ]
g.SelectObject.restype = wintypes.HGDIOBJ
g.DeleteObject.argtypes = [wintypes.HGDIOBJ]; g.DeleteObject.restype = wintypes.BOOL
g.DeleteDC.argtypes = [HDC]; g.DeleteDC.restype = wintypes.BOOL

rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
w, h = rc.right, rc.bottom
hdc = u.GetDC(hwnd)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, w, h)
g.SelectObject(mem, bmp)
u.PrintWindow(hwnd, mem, 2)


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(w * h * 4)
g.GetDIBits.argtypes = [HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT,
                        ctypes.c_void_p, ctypes.POINTER(BMIH), wintypes.UINT]
g.GetDIBits.restype = ctypes.c_int
g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
img = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
img.save(OUT)
print("saved", OUT, img.size)

g.DeleteObject(bmp)
g.DeleteDC(mem)
u.ReleaseDC(hwnd, hdc)
proc.kill()
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
