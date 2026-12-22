# 打开临时探针库里的空白笔记 → 点工具栏「页面留白」→ 抓窗口截图。
# 只对临时库动手，绝不碰用户真库。
#   python tools/_shot_margin_dialog.py <exe> <library> <title> <out.png>
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

import uiautomation as auto
from PIL import Image

EXE = sys.argv[1]
LIB = sys.argv[2]
TITLE = sys.argv[3] if len(sys.argv) > 3 else "留白自检"
OUT = sys.argv[4] if len(sys.argv) > 4 else "_margin_dialog.png"


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


def grab(hwnd, path):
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

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = LIB
env["FOCUSNOTE_PROBE_LOG"] = os.path.join(os.path.dirname(OUT) or ".", "_margin_dialog.log")

proc = subprocess.Popen([EXE, "--open-title", TITLE], env=env)
time.sleep(14)
if proc.poll() is not None:
    print("APP EXITED code=%d" % proc.returncode)
    sys.exit(1)

win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
if not win.Exists(3):
    # 标题可能被改成笔记名，退一步按进程找
    win = auto.WindowControl(searchDepth=1, ProcessId=proc.pid)
    if not win.Exists(3):
        print("NO WINDOW")
        sys.exit(2)

win.SetActive()
time.sleep(0.8)

btn = win.ButtonControl(Name="页面留白")
if not btn.Exists(3):
    btn = win.ButtonControl(Name="插入空白书写区")
if not btn.Exists(3):
    b = win.ButtonControl(searchDepth=6, Name="页面留白")
    if b.Exists(3):
        btn = b
    else:
        print("找不到「页面留白」按钮")
        names = [c.Name for c in win.GetChildren() if c.Name]
        print("顶层子元素：", names[:40])
        sys.exit(3)

print("点击 %r @%s" % (btn.Name, btn.BoundingRectangle))
try:
    btn.GetInvokePattern().Invoke()
except Exception:
    btn.Click()
time.sleep(2.5)

grab(win.NativeWindowHandle, OUT)

# 再抓一张真实屏幕（PrintWindow 对 WinUI 3 的合成层顺序不可靠，
# 判断「墨迹有没有压到弹窗上」必须看真实屏幕）
try:
    from PIL import ImageGrab
    r = win.BoundingRectangle
    shot = ImageGrab.grab(bbox=(r.left, r.top, r.right, r.bottom), all_screens=True)
    screen_out = OUT.replace(".png", "_screen.png")
    shot.save(screen_out)
    print("saved screen -> %s %dx%d" % (screen_out, shot.size[0], shot.size[1]))
except Exception as ex:
    print("screen grab failed:", ex)

