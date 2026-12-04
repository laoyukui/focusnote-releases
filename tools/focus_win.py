# 把 KG笔记 主窗口置前并打印窗口矩形（给 one_shot.py 用）。
# 用法：python tools/focus_win.py            → 输出 "l t r b"
#       python tools/focus_win.py --no-focus → 只打印矩形，不置前
import ctypes
import sys
from ctypes import wintypes

u = ctypes.windll.user32
ctypes.windll.shcore.SetProcessDpiAwareness(2)

TITLE = "KG笔记"


class RECT(ctypes.Structure):
    _fields_ = [("l", wintypes.LONG), ("t", wintypes.LONG),
                ("r", wintypes.LONG), ("b", wintypes.LONG)]


hwnd = 0


def pick(h, _):
    global hwnd
    if not u.IsWindowVisible(h):
        return True
    n = u.GetWindowTextLengthW(h)
    if n <= 0:
        return True
    buf = ctypes.create_unicode_buffer(n + 1)
    u.GetWindowTextW(h, buf, n + 1)
    if TITLE in buf.value:
        hwnd = h
        return False
    return True


u.EnumWindows(ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)(pick), 0)

if not hwnd:
    print("no-window")
    sys.exit(1)

if "--no-focus" not in sys.argv:
    u.ShowWindow(hwnd, 9)          # SW_RESTORE
    u.SetForegroundWindow(hwnd)

r = RECT()
u.GetWindowRect(hwnd, ctypes.byref(r))
print(f"{r.l} {r.t} {r.r} {r.b}")
