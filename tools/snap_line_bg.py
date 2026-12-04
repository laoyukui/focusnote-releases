# 0.9.3 端到端验证：一笔成型（直线）+ 米黄纸背景。
#
# 1) 真实鼠标在纸面画一条略抖的斜线 → 松手等 0.6 秒 → 应变成笔直的直线，
#    且弹出「两个端点圆圈」手柄（0.9.3 新交互，不再是四角包围盒）。
# 2) 截图后采样空白纸面的像素，验证网格/横线纸换成了参考样的米黄底 #FBF4E2。
#
# 用法：python tools/snap_line_bg.py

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
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-snap-line")
OUT = os.path.join(ROOT, "tools", "_snap_line_bg.png")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
g = ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
u.ClientToScreen.restype = wintypes.BOOL
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL
u.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.PrintWindow.argtypes = [wintypes.HWND, wintypes.HDC, wintypes.UINT]
u.PrintWindow.restype = wintypes.BOOL
u.WindowFromPoint.restype = wintypes.HWND


def window_at(x, y):
    """注入那一刻鼠标点真正落在哪个窗口上（诊断注入打偏）。"""
    p = wintypes.POINT(x, y)
    h = u.WindowFromPoint(p)
    buf = ctypes.create_unicode_buffer(64)
    u.GetClassNameW(h, buf, 64)
    return h, buf.value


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
    """另起干净进程抓全屏再裁窗口。同进程里置过前台之后 GetDC(0)+BitBlt
    会抓到全黑（原因未明），独立进程反复验证可靠。"""
    wr = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(wr))
    subprocess.run([sys.executable,
                    os.path.join(ROOT, "tools", "one_shot.py"),
                    path,
                    str(wr.left), str(wr.top), str(wr.right), str(wr.bottom)],
                   check=False)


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

    print("exe=" + EXE)
    out = open(os.path.join(os.environ.get("TEMP", "."), "snap_line_out.txt"), "wb")
    proc = subprocess.Popen([EXE, "--snap-live"], env=env, stdout=out, stderr=out)

    deadline = time.time() + 90
    text = ""
    while time.time() < deadline:
        text = tail()
        if "SNAP-LIVE ready" in text or "SNAP-LIVE fail" in text:
            break
        time.sleep(1.0)

    if "SNAP-LIVE ready" not in text:
        print("exit=" + str(proc.poll()))
        print("\n".join(text.splitlines()[-12:]))
        proc.kill()
        return 2

    hwnd = u.FindWindowW(None, "KG笔记")
    origin = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    wr = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(wr))
    u.ShowWindow(hwnd, 9)          # SW_RESTORE：最小化状态下 PrintWindow 只会拿到黑图
    u.SetForegroundWindow(hwnd)
    u.SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x0043)   # TOPMOST | NOSIZE|NOMOVE
    u.SetWindowPos(hwnd, -2, 0, 0, 0, 0, 0x0043)   # NOTOPMOST：取消置顶但仍在前台
    time.sleep(0.8)

    # 诊断：屏幕尺寸、窗口位置、落笔点在哪个窗口上
    sw, sh = u.GetSystemMetrics(0), u.GetSystemMetrics(1)
    print(f"screen={sw}x{sh} win=({wr.left},{wr.top})-({wr.right},{wr.bottom}) fg={u.GetForegroundWindow() == hwnd}")
    probe_x, probe_y = origin.x + 1200, origin.y + 800
    print("落笔点所在窗口：", window_at(probe_x, probe_y))

    # 诊断：置前台后、注入前先抓一张，定位「黑屏」是置前台导致还是注入导致
    shot(hwnd, OUT.replace(".png", "_pre.png"))
    print("pre-shot saved")

    # 纸面中央画一条略抖的斜线（偏差 <4.5% 才认直线，抖动幅度控制在小幅）。
    # 纸在客户区里从 x≈538 开始（左右各留了边距），起点给 1050 保证落在纸上。
    x0, y0 = origin.x + 1050, origin.y + 850
    x1, y1 = origin.x + 1500, origin.y + 700
    steps = 36

    move_abs(x0, y0)
    time.sleep(0.35)
    u.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.12)

    for i in range(1, steps + 1):
        t = i / steps
        wobble = 3.0 * math.sin(t * math.pi * 2)   # ±3px 的手抖
        nx = -(y1 - y0)
        ny = (x1 - x0)
        nl = math.hypot(nx, ny)
        move_abs(x0 + (x1 - x0) * t + nx / nl * wobble,
                 y0 + (y1 - y0) * t + ny / nl * wobble)
        time.sleep(0.03)

    print("松手，等 1.6 秒（内部应在 0.6 秒时认出直线）")
    u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(1.6)

    lines = [ln for ln in tail().splitlines() if "SNAP" in ln]
    print("---- SNAP 日志 ----")
    for ln in lines[-25:] or ["（无）"]:
        print(ln)

    shot(hwnd, OUT)
    print("shot -> " + OUT)
    proc.kill()

    # ---- 结论 1：直线变形 + 端点手柄 ----
    ok_line = any("SNAP Line" in ln for ln in lines) and any("SNAP via wait" in ln for ln in lines)

    # ---- 结论 2：纸底颜色（统计整图接近 #FBF4E2 的像素占比，避免采样点撞上网格线）----
    ok_bg = False
    try:
        from PIL import Image
        img = Image.open(OUT).convert("RGB")
        w, h = img.size
        box = img.crop((int(w * 0.30), int(h * 0.25), int(w * 0.85), int(h * 0.75)))
        px = list(box.getdata())
        hit = sum(1 for r, gg, b in px
                  if abs(r - 0xFB) < 10 and abs(gg - 0xF4) < 10 and abs(b - 0xE2) < 10)
        ratio = hit / len(px)
        print(f"米黄像素占比 = {ratio:.1%}")
        ok_bg = ratio > 0.5
    except Exception as ex:
        print("采样失败：", ex)

    print("---- 结论 ----")
    print("PASS 直线一笔成型 + 端点手柄" if ok_line else "FAIL 直线没变（见日志）")
    print("PASS 纸底是米黄 #FBF4E2" if ok_bg else "FAIL 纸底颜色不对（见采样值）")
    return 0 if (ok_line and ok_bg) else 1


if __name__ == "__main__":
    sys.exit(main())
