# 用真实鼠标输入测试：无手写笔时，画布上拖动到底会不会产生笔迹。
# 顺便验证审核员视角的"鼠标能不能用"。
import ctypes
import os
import subprocess
import time
from ctypes import wintypes

from PIL import Image

ROOT = r"C:\Users\laoyu\WorkBuddy\焦点笔记"
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
TMPLIB = r"C:\Users\laoyu\AppData\Local\Temp\fn-mouse-lib"
OUT = os.path.join(ROOT, "tools", "_mouse_ink.png")

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = TMPLIB
env["FOCUSNOTE_FORCE_NOPEN"] = "1"
proc = subprocess.Popen([EXE], env=env)
time.sleep(13)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.SetCursorPos.restype = wintypes.BOOL
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "焦点笔记")
if not hwnd:
    print("NO WINDOW")
    raise SystemExit(2)

pt = wintypes.POINT(0, 0)
u.ClientToScreen(hwnd, ctypes.byref(pt))
ox, oy = pt.x, pt.y
rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
print("client origin=(%d,%d) size=%dx%d" % (ox, oy, rc.right, rc.bottom))


def click(cx, cy, times=1):
    u.SetCursorPos(ox + cx, oy + cy)
    time.sleep(0.25)
    for _ in range(times):
        u.mouse_event(0x0002, 0, 0, 0, 0)
        time.sleep(0.05)
        u.mouse_event(0x0004, 0, 0, 0, 0)
        time.sleep(0.12)


def shot(path):
    w, h = rc.right, rc.bottom
    hdc = u.GetDC(hwnd)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, w, h)
    g.SelectObject(mem, bmp)
    u.PrintWindow(hwnd, mem, 2)

    CLONG = ctypes.c_long

    class BMIH(ctypes.Structure):
        _fields_ = [("biSize", wintypes.DWORD), ("biWidth", CLONG),
                    ("biHeight", CLONG), ("biPlanes", wintypes.WORD),
                    ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                    ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", CLONG),
                    ("biYPelsPerMeter", CLONG), ("biClrUsed", wintypes.DWORD),
                    ("biClrImportant", wintypes.DWORD)]

    bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
    im.save(path)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)


# 双击缩略图进入编辑页（客户区约 330,175）
click(726, 385, times=2)
time.sleep(3.5)
shot(os.path.join(ROOT, "tools", "_mouse_a_editor.png"))
print("editor shot saved")

# 在页面上用鼠标划一道
x0, y0 = 1450, 700
u.SetCursorPos(ox + x0, oy + y0)
time.sleep(0.3)
u.mouse_event(0x0002, 0, 0, 0, 0)
time.sleep(0.15)
for i in range(1, 31):
    u.SetCursorPos(ox + x0 + i * 8, oy + y0 + int(60 * (i / 30.0)))
    time.sleep(0.02)
time.sleep(0.15)
u.mouse_event(0x0004, 0, 0, 0, 0)
time.sleep(1.2)
shot(OUT)
print("after-drag shot saved -> " + OUT)
