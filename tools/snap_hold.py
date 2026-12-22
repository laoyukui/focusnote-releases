# 0.9.4 实时变形端到端验证：按下 → 画略抖直线 → 不抬笔停住 → 期望在按住
# 600ms 后直接变成直线并弹端点手柄（SNAP LIVE 日志），然后才松开。
# 用法：python tools/snap_hold.py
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
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-snap-hold")
OUT = os.path.join(ROOT, "tools", "_snap_hold.png")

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

    out = open(os.path.join(os.environ.get("TEMP", "."), "snap_hold_out.txt"), "wb")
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

    # 1.2.7：WinUI3 窗口标题跟笔记名走（"一笔成型实测"），FindWindow("焦点笔记")
    # 永远找不到 —— 探针之前一直对着 hwnd=0 点，自然什么都没画。按进程找。
    WndProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    found = []

    def visit(h, _):
        p = wintypes.DWORD()
        u.GetWindowThreadProcessId(h, ctypes.byref(p))
        if p.value == proc.pid and u.IsWindowVisible(h):
            found.append(h)
        return True

    u.EnumWindows(WndProc(visit), 0)
    hwnd = found[0] if found else 0
    origin = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    u.ShowWindow(hwnd, 9)
    u.SetForegroundWindow(hwnd)
    time.sleep(0.8)

    # 画一条略抖的斜线（约 1.2s），然后不抬笔停住 1.2s，再抬笔
    # 1.2.7：坐标改成按窗口实际大小取，老写死的 1050/1500 在 1440 屏上
    # 已经落到纸外，探针会「什么都没画」却报告 FAIL。
    wr = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(wr))
    ww, wh = wr.right - wr.left, wr.bottom - wr.top
    x0, y0 = wr.left + int(ww * 0.34), wr.top + int(wh * 0.62)
    x1, y1 = wr.left + int(ww * 0.62), wr.top + int(wh * 0.45)
    steps = 36

    move_abs(x0, y0)
    time.sleep(0.35)
    u.mouse_event(0x0002, 0, 0, 0, 0)     # 按下
    time.sleep(0.12)

    for i in range(1, steps + 1):
        t = i / steps
        wobble = 3.0 * math.sin(t * math.pi * 2)
        nx, ny = -(y1 - y0), (x1 - x0)
        nl = math.hypot(nx, ny)
        move_abs(x0 + (x1 - x0) * t + nx / nl * wobble,
                 y0 + (y1 - y0) * t + ny / nl * wobble)
        time.sleep(0.03)

    print("画完，按住不动 1.2 秒（此时应直接变形）……")
    time.sleep(1.2)

    # 笔还按着就截图：此时画面上应已是直线 + 端点手柄
    shot(hwnd, OUT)

    u.mouse_event(0x0004, 0, 0, 0, 0)     # 抬笔
    time.sleep(1.0)

    lines = [ln for ln in tail().splitlines() if "SNAP" in ln]
    print("---- SNAP 日志 ----")
    for ln in lines[-20:]:
        print(ln)
    proc.kill()

    ok_live = any("SNAP live-overlay" in ln for ln in lines)
    ok_snap = any("SNAP Line" in ln for ln in lines)
    ok_dup = not any("SNAP via wait" in ln for ln in lines)
    print("---- 结论 ----")
    print("PASS 按住不动期间已显示理想形状覆盖（SNAP live-overlay）" if ok_live
          else "FAIL 按住期间没变形（见日志）")
    print("PASS 抬笔后替换成真笔迹（SNAP Line）" if ok_snap else "FAIL 抬笔替换失败")
    if ok_live and ok_snap:
        print("PASS 抬笔后没有走保底路径" if ok_dup else "WARN 抬笔后走了保底路径")
    print("shot(按住期间) -> " + OUT)
    return 0 if (ok_live and ok_snap) else 1


if __name__ == "__main__":
    sys.exit(main())
