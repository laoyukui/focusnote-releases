# 实验：微软实验版 SDK 的「自定义干燥」能不能把湿墨也交给应用自己画。
#
# 对照两次运行（其他条件完全相同）：
#   --control     正常启动（ InkCanvas 自己画湿墨）
#   （默认）      带 --dry-probe 启动（InkCanvas 创建前调 ActivateCustomDrying）
# 比较「笔还按在纸上、画到一半」那一帧纸上有没有墨线：
#   对照有线、实验没线  → 湿墨层被关掉了，应用可以自己画 → 能真做「按住即变」
#   两组都有线          → 湿墨仍归系统 → 这条接口解决不了问题
#
# 用法：python tools/dry_probe.py [--control] [--same-line]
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
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-dry-probe")
OUTDIR = os.path.join(ROOT, "tools")

MODE = "hide" if "--hide" in sys.argv else ("ctrl" if "--control" in sys.argv else "dry")
CONTROL = MODE == "ctrl"
PREFIX = MODE
REGION_FILE = os.path.join(OUTDIR, "_dry_region.txt")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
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


def shot(box, path):
    subprocess.run([sys.executable, os.path.join(ROOT, "tools", "one_shot.py"),
                    path, str(box[0]), str(box[1]), str(box[2]), str(box[3])],
                   check=False, capture_output=True)


def dark_pixels(path):
    """数纸面区域里明显暗于网格线的像素（墨迹 / 品牌紫手柄）。"""
    try:
        from PIL import Image
        img = Image.open(path).convert("RGB")
        return sum(1 for r, g, b in img.getdata() if (r + g + b) / 3 < 155)
    except OSError:
        return -1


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

    extra = {"ctrl": [], "dry": ["--dry-probe"], "hide": ["--hide-probe"]}[MODE]
    args = [EXE, "--snap-live"] + extra
    out = open(os.path.join(os.environ.get("TEMP", "."), f"dry_probe_{PREFIX}.txt"), "wb")
    proc = subprocess.Popen(args, env=env, stdout=out, stderr=out)
    print("启动：", " ".join(args[1:]))

    deadline = time.time() + 90
    text = ""
    while time.time() < deadline:
        text = tail()
        if "SNAP-LIVE ready" in text or "SNAP-LIVE fail" in text:
            break
        time.sleep(1.0)
    if "SNAP-LIVE ready" not in text:
        print("FAIL 应用没就绪（看 dry_probe_*.txt 与 ink.log）")
        proc.kill()
        return 2

    hwnd = u.FindWindowW(None, "焦点笔记")
    origin = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    u.ShowWindow(hwnd, 9)
    u.SetForegroundWindow(hwnd)
    time.sleep(0.8)

    x0, y0 = origin.x + 1050, origin.y + 850
    x1, y1 = origin.x + 1500, origin.y + 700
    box = (min(x0, x1) - 40, min(y0, y1) - 40, max(x0, x1) + 40, max(y0, y1) + 40)
    with open(REGION_FILE, "w", encoding="utf-8") as f:
        f.write(" ".join(map(str, box)))

    shots = {}
    shot(box, os.path.join(OUTDIR, f"_{PREFIX}_A_blank.png"))
    shots["A 空白纸"] = dark_pixels(os.path.join(OUTDIR, f"_{PREFIX}_A_blank.png"))

    move_abs(x0, y0)
    time.sleep(0.35)
    u.mouse_event(0x0002, 0, 0, 0, 0)      # 按下
    time.sleep(0.12)

    steps = 36
    for i in range(1, steps + 1):
        t = i / steps
        wobble = 3.0 * math.sin(t * math.pi * 2)
        nx, ny = -(y1 - y0), (x1 - x0)
        nl = math.hypot(nx, ny)
        move_abs(x0 + (x1 - x0) * t + nx / nl * wobble,
                 y0 + (y1 - y0) * t + ny / nl * wobble)
        time.sleep(0.03)
        if i == 18:
            # 关键帧：笔还按着、正在画，hold 计时远没到 600ms，不会有 0.9.4 覆盖
            p = os.path.join(OUTDIR, f"_{PREFIX}_B_wet.png")
            shot(box, p)
            shots["B 画到一半"] = dark_pixels(p)

    time.sleep(1.2)                          # 按住不动：0.9.4 覆盖该出现
    p = os.path.join(OUTDIR, f"_{PREFIX}_C_hold.png")
    shot(box, p)
    shots["C 按住不动"] = dark_pixels(p)

    u.mouse_event(0x0004, 0, 0, 0, 0)      # 抬笔
    time.sleep(1.0)
    p = os.path.join(OUTDIR, f"_{PREFIX}_D_lift.png")
    shot(box, p)
    shots["D 抬笔后"] = dark_pixels(p)

    lines = tail().splitlines()
    keys = [ln for ln in lines if "DRYPROBE" in ln or "HIDEPROBE" in ln
            or "SNAP live-overlay" in ln or "SNAP Line" in ln or "UNHANDLED" in ln]
    print("---- 关键日志 ----")
    for ln in keys[-12:]:
        print(" ", ln)
    print("---- 墨迹像素（同一区域）----")
    for k, v in shots.items():
        print(f"  {k}: {v}")
    print("截图：", ", ".join(f"_{PREFIX}_*.png"))
    proc.kill()

    a = shots.get("A 空白纸", -1)
    b = shots.get("B 画到一半", -1)
    print("---- 本组判定 ----")
    if b < 0:
        print("  截图失败，无法判定")
    elif b - a > 300:
        print("  笔还按着时屏上有墨线（湿墨照常显示）")
    else:
        print("  笔还按着时屏上没有墨线（湿墨层被关掉 / 没画出来）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
