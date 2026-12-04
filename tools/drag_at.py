# 在屏幕上按住拖动一段（给自检用）。
#
# ⚠️ 必须用 SendInput 的**绝对坐标**，不能用 SetCursorPos：
# 鼠标键按下期间 SetCursorPos 只挪光标、不产生 WM_MOUSEMOVE，
# 目标程序只会收到「按下」和「松开」两个事件，中间的移动全部丢失
# （表现为拖动功能「只能拖一步」，很难查）。
#
# 用法：python tools/drag_at.py <x1> <y1> <x2> <y2> [步数]
import ctypes
import sys
import time
from ctypes import wintypes

u = ctypes.windll.user32
ctypes.windll.shcore.SetProcessDpiAwareness(2)


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [
        ("dx", wintypes.LONG),
        ("dy", wintypes.LONG),
        ("mouseData", wintypes.DWORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ctypes.c_void_p),
    ]


class _INPUTunion(ctypes.Union):
    _fields_ = [("mi", MOUSEINPUT), ("padding", ctypes.c_byte * 24)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", wintypes.DWORD), ("u", _INPUTunion)]


MOVE = 0x0001
LEFTDOWN = 0x0002
LEFTUP = 0x0004
ABSOLUTE = 0x8000

SW, SH = 78, 79        # SM_CXVIRTUALSCREEN / SM_CYVIRTUALSCREEN
SX, SY = 76, 77        # SM_XVIRTUALSCREEN / SM_YVIRTUALSCREEN


def send(flags, x=0, y=0):
    inp = INPUT()
    inp.type = 0
    inp.u.mi = MOUSEINPUT(0, 0, 0, flags, 0, None)

    if flags & MOVE:
        vx, vy = u.GetSystemMetrics(SX), u.GetSystemMetrics(SY)
        vw, vh = u.GetSystemMetrics(SW), u.GetSystemMetrics(SH)
        inp.u.mi.dx = int(round((x - vx) * 65535 / (vw - 1)))
        inp.u.mi.dy = int(round((y - vy) * 65535 / (vh - 1)))
        inp.u.mi.dwFlags = flags | ABSOLUTE

    u.SendInput(1, ctypes.byref(inp), ctypes.sizeof(INPUT))


x1, y1, x2, y2 = (int(v) for v in sys.argv[1:5])
steps = int(sys.argv[5]) if len(sys.argv) > 5 else 16

send(MOVE, x1, y1)
time.sleep(0.12)
send(LEFTDOWN)
time.sleep(0.06)

for i in range(1, steps + 1):
    t = i / steps
    send(MOVE, int(x1 + (x2 - x1) * t), int(y1 + (y2 - y1) * t))
    time.sleep(0.025)

time.sleep(0.12)
send(LEFTUP)
print(f"dragged {x1},{y1} -> {x2},{y2} in {steps} steps")
