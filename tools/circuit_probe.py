# -*- coding: utf-8 -*-
"""电路图功能真窗口自检：打开面板 → 放电池/灯泡 → 拖导线 → 截图。

只用于开发自检，不参与打包。运行：python tools/circuit_probe.py
"""
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes
from PIL import ImageGrab

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ.get("FOCUSNOTE_EXE") or os.path.join(
    ROOT, "src", "FocusNote", "bin", "x64", "Release",
    "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
OUT = os.path.join(ROOT, "发布", "自检")
os.makedirs(OUT, exist_ok=True)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32

# ---- SendInput 绝对坐标拖动（不能用 SetCursorPos，记忆里的老坑）----
class MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", wintypes.LONG), ("dy", wintypes.LONG),
                ("mouseData", wintypes.DWORD), ("dwFlags", wintypes.DWORD),
                ("time", wintypes.DWORD), ("dwExtraInfo", ctypes.c_void_p)]


class _INPUTunion(ctypes.Union):
    _fields_ = [("mi", MOUSEINPUT), ("padding", ctypes.c_byte * 24)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", wintypes.DWORD), ("u", _INPUTunion)]


MOVE, LEFTDOWN, LEFTUP, ABSOLUTE = 0x0001, 0x0002, 0x0004, 0x8000


def send(flags, x=0, y=0):
    inp = INPUT()
    inp.type = 0
    inp.u.mi = MOUSEINPUT(0, 0, 0, flags, 0, None)
    if flags & MOVE:
        vx, vy = u.GetSystemMetrics(76), u.GetSystemMetrics(77)
        vw, vh = u.GetSystemMetrics(78), u.GetSystemMetrics(79)
        inp.u.mi.dx = int(round((x - vx) * 65535 / (vw - 1)))
        inp.u.mi.dy = int(round((y - vy) * 65535 / (vh - 1)))
        inp.u.mi.dwFlags = flags | ABSOLUTE
    u.SendInput(1, ctypes.byref(inp), ctypes.sizeof(INPUT))


def drag(x1, y1, x2, y2, steps=14):
    send(MOVE, x1, y1)
    time.sleep(0.12)
    send(LEFTDOWN)
    time.sleep(0.08)
    for i in range(1, steps + 1):
        t = i / steps
        send(MOVE, int(x1 + (x2 - x1) * t), int(y1 + (y2 - y1) * t))
        time.sleep(0.03)
    time.sleep(0.12)
    send(LEFTUP)
    time.sleep(0.35)


def click(x, y):
    send(MOVE, x, y)
    time.sleep(0.08)
    send(LEFTDOWN)
    time.sleep(0.08)
    send(LEFTUP)
    time.sleep(0.3)


def find(node, name, depth=0):
    if depth > 16:
        return None
    try:
        if node.Name == name and node.ControlType == 50000:  # Button
            return node
        for child in node.GetChildren():
            hit = find(child, name, depth + 1)
            if hit is not None:
                return hit
    except Exception:
        pass
    return None


def center(node):
    r = node.BoundingRectangle
    return int(r.left + r.width() / 2), int(r.top + r.height() / 2)


def shot(name):
    p = os.path.join(OUT, name)
    ImageGrab.grab().save(p)
    print("截图", p)


subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)

import uiautomation as auto

print("exe=" + EXE)
proc = subprocess.Popen([EXE, "--open-first"])
win = auto.WindowControl(searchDepth=1, Name="KG笔记")
if not win.Exists(20):
    print("NO WINDOW")
    proc.kill()
    sys.exit(2)
try:
    u.SetForegroundWindow(int(win.NativeWindowHandle))
except Exception:
    win.SetFocus()
time.sleep(2.0)
shot("01_编辑页.png")

tool = find(win, "画电路图")
if tool is None:
    print("NO CIRCUIT BUTTON")
    proc.kill()
    sys.exit(3)
click(*center(tool))
time.sleep(1.0)
shot("02_电路面板.png")

for name in ("电池", "灯泡", "滑动变阻器", "敏感电阻", "电阻", "电流表"):
    btn = find(win, name)
    print(name, "找到" if btn else "没找到")

# 画布中央（避开右下角面板）：用窗口矩形按比例取
r = win.BoundingRectangle
left, top, w, h = r.left, r.top, r.width(), r.height()
cx, cy = int(left + w * 0.42), int(top + h * 0.52)

btn = find(win, "电池")
if btn:
    click(*center(btn))
    drag(cx - 190, cy + 90, cx - 120, cy + 90)

btn = find(win, "灯泡")
if btn:
    click(*center(btn))
    drag(cx + 120, cy + 90, cx + 190, cy + 90)

btn = find(win, "滑动变阻器")
if btn:
    click(*center(btn))
    # 画在上方，拖长一点让滑片符号清楚
    drag(cx - 80, cy - 70, cx + 80, cy - 70)

btn = find(win, "导线")
if btn:
    click(*center(btn))
    # 起点故意偏一点，验证会不会吸到电池右端
    drag(cx - 112, cy + 90, cx + 112, cy + 90)

time.sleep(1.0)
shot("03_电路成品.png")

# 放大滑动变阻器区域核对符号（矩形电阻 + 上方滑片箭头 + 第三根引线）
im = ImageGrab.grab()
im.crop((cx - 120, cy - 130, cx + 160, cy - 20)).resize(
    (1120, 440), __import__("PIL.Image", fromlist=["LANCZOS"]).LANCZOS).save(
    os.path.join(OUT, "05_滑动变阻器放大.png"))
print("截图 05_滑动变阻器放大.png")

# 撤销一次，确认笔迹纳入了撤销栈
import ctypes as _c
_c.windll.user32.keybd_event(0x11, 0, 0, 0)  # Ctrl
_c.windll.user32.keybd_event(0x5A, 0, 0, 0)  # Z
_c.windll.user32.keybd_event(0x5A, 0, 2, 0)
_c.windll.user32.keybd_event(0x11, 0, 2, 0)
time.sleep(0.8)
shot("04_撤销后.png")

print("DONE")
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
