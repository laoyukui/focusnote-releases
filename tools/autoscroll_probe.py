"""
验证「写到视口底部自动滚动」（AutoScrollAfterStroke）。

本机没有手写笔，合成笔又进不了 InkPresenter（见 pentail_probe.py 的说明），
所以这里用 FOCUSNOTE_FORCE_NOPEN=1 把鼠标当成书写设备 —— 它走的是同一条
StrokesCollected 回调，坐标换算、触发阈值、滚动量全都能如实验到。
唯一验不到的只有「真实笔的 InputDeviceTypes 是否放行」这一环。

用法：
    python tools/autoscroll_probe.py

判据（看 %LOCALAPPDATA%\\FocusNote\\ink.log）：
    有 AUTOSCROLL down bottom=... → 换算对、滚动对
    有 POINTER down / 有笔迹但无 AUTOSCROLL → 落点没到触发线，调 edge 或检查坐标
    连 POINTER down 都没有 → 鼠标没进画布，FORCE_NOPEN 通道有问题
"""

import ctypes
import os
import shutil
import subprocess
import sys
import tempfile
import time
from ctypes import wintypes

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
LOG = os.path.join(os.environ["LOCALAPPDATA"], "FocusNote", "ink.log")
NOTES = os.path.join(os.environ["LOCALAPPDATA"], "FocusNote", "library", "notes")

EXE = os.environ.get(
    "FOCUSNOTE_EXE",
    os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe"),
)

# ⚠️ 这个脚本会在**真实笔记**上画一笔（它得先进编辑页才有 InkCanvas）。
# 所以跑之前把 notes 整个复制一份，结束再对比：被改过的文件一律还原。
# 踩过一次：没还原，用户笔记里多出一道斜线，只能手写工具去删 ISF 里的笔迹。
def snapshot():
    out = {}
    for n in os.listdir(NOTES):
        if not n.endswith(".fnote"):
            continue
        fp = os.path.join(NOTES, n)
        out[n] = (os.path.getsize(fp), int(os.path.getmtime(fp)))
    return out


BACKUP = tempfile.mkdtemp(prefix="fnote-notes-")
shutil.copytree(NOTES, os.path.join(BACKUP, "notes"))
BEFORE = snapshot()

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"],
               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
time.sleep(1)

env = dict(os.environ)
env["FOCUSNOTE_FORCE_NOPEN"] = "1"   # 让鼠标能落到纸上

proc = subprocess.Popen([EXE], env=env)

try:
    time.sleep(8)
    if proc.poll() is not None:
        print("APP EXITED code=" + str(proc.returncode))
        sys.exit(1)

    import uiautomation as auto

    win = auto.WindowControl(searchDepth=1, Name="KG笔记")
    if not win.Exists(8):
        print("NO WINDOW")
        sys.exit(2)

    found = []

    def walk(node, depth=0):
        if depth > 10:
            return
        for c in node.GetChildren():
            if c.ControlTypeName == "TextControl" and c.Name:
                r = c.BoundingRectangle
                if (r.width() > 80 and r.height() > 20 and r.top > 200 and r.left > 500
                        and "新建笔记" not in c.Name and "空白笔记" not in c.Name
                        and "导入" not in c.Name):
                    found.append(c)
            walk(c, depth + 1)

    walk(win)
    found.sort(key=lambda c: (c.BoundingRectangle.top, c.BoundingRectangle.left))
    if not found:
        print("NO CARD")
        sys.exit(3)

    win.SetActive()
    time.sleep(0.5)
    print("card=%r" % found[0].Name)
    found[0].Click()
    time.sleep(7)

    ctypes.windll.shcore.SetProcessDpiAwareness(2)
    u = ctypes.windll.user32
    u.FindWindowW.restype = wintypes.HWND
    hwnd = u.FindWindowW(None, "KG笔记")
    if not hwnd:
        print("NO WINDOW (editor)")
        sys.exit(2)

    # 客户区 -> 屏幕坐标的偏移（钳制到客户区，去掉标题栏和边框）
    rect = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rect))
    pt = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(pt))
    cw, ch = rect.right, rect.bottom
    print(f"client={cw}x{ch} origin=({pt.x},{pt.y})")

    # 绝对坐标注入（0..65535 归一化）。SetCursorPos 不保证投递 WM_MOUSEMOVE。
    u.SetCursorPos.argtypes = [ctypes.c_int, ctypes.c_int]

    def move(x, y):
        u.mouse_event(0x0001 | 0x8000, int(x * 65535 / (u.GetSystemMetrics(0) - 1)),
                      int(y * 65535 / (u.GetSystemMetrics(1) - 1)), 0, 0)

    # 从纸面中部拖到接近底边：终点落在触发线内（视口底部 90 DIP 以内）
    x0, y0 = pt.x + int(cw * 0.40), pt.y + int(ch * 0.62)
    x1, y1 = pt.x + int(cw * 0.62), pt.y + int(ch * 0.93)

    u.SetCursorPos(x0, y0)
    time.sleep(0.25)
    u.mouse_event(0x0002, 0, 0, 0, 0)          # LEFTDOWN
    time.sleep(0.05)
    steps = 24
    for i in range(1, steps + 1):
        move(x0 + (x1 - x0) * i / steps, y0 + (y1 - y0) * i / steps)
        time.sleep(0.012)
    time.sleep(0.15)
    u.mouse_event(0x0004, 0, 0, 0, 0)          # LEFTUP
    time.sleep(3)

    print("---- 日志 ----")
    hits = []
    if os.path.exists(LOG):
        for ln in open(LOG, encoding="utf-8", errors="replace").read().splitlines():
            if "AUTOSCROLL" in ln or "POINTER down" in ln or ln.startswith("PEN-DEV"):
                hits.append(ln)
                print(ln)
    else:
        print("(no log)")

    print("---- 结论 ----")
    if any("AUTOSCROLL down" in ln for ln in hits):
        print("PASS 落点越过触发线并成功滚动")
    elif hits:
        print("PARTIAL 有输入记录但没滚动 —— 看 bottom 与 h 的差值是否够大")
    else:
        print("FAIL 画布没收到输入")

finally:
    try:
        proc.kill()
    except Exception:
        pass
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1)

    # 把被写过的笔记还原，绝不能让一次自检在用户笔记里留下一笔
    after = snapshot()
    changed = [n for n in after if BEFORE.get(n) != after[n]]
    for n in changed:
        shutil.copy2(os.path.join(BACKUP, "notes", n), os.path.join(NOTES, n))
        print(f"RESTORED {n}")

    for n in BEFORE:
        if n not in after:
            shutil.copy2(os.path.join(BACKUP, "notes", n), os.path.join(NOTES, n))
            print(f"RESTORED (recreated) {n}")

    shutil.rmtree(BACKUP, ignore_errors=True)
    if not changed:
        print("笔记库无改动")
