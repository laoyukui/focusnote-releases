# 0.9.3 端到端验证之二：画线变形后，拖终点圆圈手柄改线的长度/角度。
# 期望日志出现 SNAP resize Line，且截图里线变长。
# 用法：python tools/snap_line_drag.py
import ctypes
import math
import os
import shutil
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_CANDIDATES = [
    os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
    os.path.join(ROOT, "src", "FocusNote", "bin", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
]
_BEST = max(_CANDIDATES,
            key=lambda d: os.path.getmtime(os.path.join(d, "FocusNote.dll"))
            if os.path.exists(os.path.join(d, "FocusNote.dll")) else 0)
EXE = os.environ.get("FOCUSNOTE_EXE") or os.path.join(_BEST, "FocusNote.exe")
LOG = os.path.join(os.path.expanduser("~"), "AppData", "Local", "FocusNote", "ink.log")
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-snap-drag")
OUT = os.path.join(ROOT, "tools", "_snap_line_drag.png")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
g = ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
u.ClientToScreen.restype = wintypes.BOOL
u.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.ShowWindow.argtypes = [wintypes.HWND, ctypes.c_int]
u.SetForegroundWindow.argtypes = [wintypes.HWND]


def tail():
    try:
        with open(LOG, "rb") as f:
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def move_abs(x, y):
    sw, sh = u.GetSystemMetrics(0), u.GetSystemMetrics(1)
    u.mouse_event(0x0001 | 0x8000, int(x * 65535 / sw), int(y * 65535 / sh), 0, 0)


def shot(hwnd, path):
    wr = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(wr))
    subprocess.run([sys.executable, os.path.join(ROOT, "tools", "one_shot.py"),
                    path, str(wr.left), str(wr.top), str(wr.right), str(wr.bottom)],
                   check=False, capture_output=True)


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)
    shutil.rmtree(TMPLIB, ignore_errors=True)
    os.makedirs(TMPLIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = TMPLIB
    env["FOCUSNOTE_FORCE_NOPEN"] = "1"
    try:
        open(LOG, "w").close()
    except OSError:
        pass

    out = open(os.path.join(os.environ.get("TEMP", "."), "snap_drag_out.txt"), "wb")
    proc = subprocess.Popen([EXE, "--snap-live"], env=env, stdout=out, stderr=out)

    deadline = time.time() + 90
    text = ""
    while time.time() < deadline:
        text = tail()
        if "SNAP-LIVE ready" in text or "SNAP-LIVE fail" in text:
            break
        time.sleep(1.0)
    if "SNAP-LIVE ready" not in text:
        print("FAIL app not ready")
        proc.kill()
        return 2

    hwnd = u.FindWindowW(None, "焦点笔记")
    origin = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    u.ShowWindow(hwnd, 9)
    u.SetForegroundWindow(hwnd)
    time.sleep(0.8)

    # 1) 画一条略抖的斜线
    x0, y0 = origin.x + 1050, origin.y + 850
    x1, y1 = origin.x + 1500, origin.y + 700
    steps = 36
    move_abs(x0, y0)
    time.sleep(0.35)
    u.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.12)
    for i in range(1, steps + 1):
        t = i / steps
        wobble = 3.0 * math.sin(t * math.pi * 2)
        nx, ny = -(y1 - y0), (x1 - x0)
        nl = math.hypot(nx, ny)
        move_abs(x0 + (x1 - x0) * t + nx / nl * wobble,
                 y0 + (y1 - y0) * t + ny / nl * wobble)
        time.sleep(0.03)
    u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(1.6)   # 等保底路径变形

    # 2) 按住终点圆圈手柄，往右上方拖 160px（手柄命中区半径 14 DIP ≈ 28 物理px）
    hx, hy = x1, y1
    tx, ty = hx + 160, hy - 110
    move_abs(hx, hy)
    time.sleep(0.4)
    u.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.15)
    for i in range(1, 21):
        t = i / 20
        move_abs(hx + (tx - hx) * t, hy + (ty - hy) * t)
        time.sleep(0.03)
    time.sleep(0.2)
    u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(1.0)

    lines = [ln for ln in tail().splitlines() if "SNAP" in ln]
    print("---- SNAP 日志 ----")
    for ln in lines[-14:]:
        print(ln)
    shot(hwnd, OUT)
    proc.kill()

    ok = any("SNAP resize Line" in ln for ln in lines)
    print("---- 结论 ----")
    print("PASS 拖端点改线长（SNAP resize Line）" if ok
          else "FAIL 端点拖动没生效（见日志）")
    print("shot -> " + OUT)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
