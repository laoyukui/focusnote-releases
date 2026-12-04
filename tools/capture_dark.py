# 深色编辑器观感核对：启动 --dark-editor（临时库），PrintWindow 离屏截图。
# 用 PrintWindow 不走 app 内的 RenderTargetBitmap，避开合成层 fail-fast。
import ctypes
import os
import shutil
import subprocess
import time
from ctypes import wintypes
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
TMPLIB = os.path.join(os.environ.get("TEMP", "."), "fn_dark_capture_lib")
OUT = os.path.join(ROOT, ".workbuddy", "tmp", "dark_editor.png")
LOG = os.path.join(os.environ.get("LOCALAPPDATA", "."), "FocusNote", "ink.log")

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)
shutil.rmtree(TMPLIB, ignore_errors=True)
os.makedirs(TMPLIB, exist_ok=True)
os.makedirs(os.path.dirname(OUT), exist_ok=True)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = TMPLIB
env["FOCUSNOTE_FORCE_LICENSE"] = "paid"
env["FOCUSNOTE_FORCE_NOPEN"] = "1"
try:
    open(LOG, "w").close()
except OSError:
    pass

proc = subprocess.Popen([EXE, "--dark-editor"], env=env,
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

# 等探针 ready
deadline = time.time() + 40
ready = False
while time.time() < deadline:
    try:
        text = open(LOG, "r", encoding="utf-8", errors="ignore").read()
    except OSError:
        text = ""
    if "DARK-EDITOR ready" in text:
        ready = True
        break
    if proc.poll() is not None:
        print("APP EXITED", proc.returncode)
        break
    time.sleep(0.5)
print("ready=", ready)
if not ready:
    proc.kill()
    raise SystemExit(2)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "焦点笔记")
if not hwnd:
    hwnd = u.FindWindowW(None, "DARK-EDITOR ready")
if not hwnd:
    # 标题可能是任意探针态，取顶层可见的第一个非空标题窗口兜底
    import uiautomation as auto
    wins = [c for c in auto.GetRootControl().GetChildren()
            if c.ControlTypeName == "WindowControl" and c.Name]
    for cw in wins:
        if "FocusNote" in cw.Name or "笔记" in cw.Name or "DARK" in cw.Name:
            hwnd = cw.NativeWindowHandle
            break
if not hwnd:
    print("NO WINDOW")
    proc.kill()
    raise SystemExit(3)

HDC = wintypes.HDC
u.GetDC.argtypes = [wintypes.HWND]; u.GetDC.restype = HDC
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL
u.GetDpiForWindow.argtypes = [wintypes.HWND]; u.GetDpiForWindow.restype = wintypes.UINT
u.PrintWindow.argtypes = [wintypes.HWND, HDC, wintypes.UINT]; u.PrintWindow.restype = wintypes.BOOL
u.ReleaseDC.argtypes = [wintypes.HWND, HDC]; u.ReleaseDC.restype = ctypes.c_int
g.CreateCompatibleDC.argtypes = [HDC]; g.CreateCompatibleDC.restype = HDC
g.CreateCompatibleBitmap.argtypes = [HDC, ctypes.c_int, ctypes.c_int]
g.CreateCompatibleBitmap.restype = wintypes.HBITMAP
g.SelectObject.argtypes = [HDC, wintypes.HGDIOBJ]; g.SelectObject.restype = wintypes.HGDIOBJ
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

g.DeleteObject(bmp); g.DeleteDC(mem); u.ReleaseDC(hwnd, hdc)
proc.kill()
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
