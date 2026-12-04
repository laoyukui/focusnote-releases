# 0.9.29 弹窗遮挡核对（真实屏幕版）：跑 --dialog-ink-demo，把窗口置顶后用 BitBlt 抓整屏再裁。
#
# 为什么必须用整屏 BitBlt：ContentDialog 挂在独立的 Popup 根上，
# PrintWindow(PW_RENDERFULLCONTENT) 是「重新渲染一遍 XAML」，抓不到那个 Popup，
# 也就判断不了墨迹到底画在弹窗上面还是下面。只有抓真实屏幕才作数。
#
# 用法：python tools/dialog_ink_shot.py [out.png]
# 环境变量 FOCUSNOTE_BIN 可指向 Debug 输出目录（省得为看一张图重打 Release）。

import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.environ.get("FOCUSNOTE_BIN") or os.path.join(
    ROOT, "src", "FocusNote", "bin", "x64", "Release",
    "net9.0-windows10.0.19041.0", "win-x64")
EXE = os.path.join(BIN, "FocusNote.exe")
LIB = os.path.join(ROOT, "tools", "_probe_lib_dialog_ink")
OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, "预览", "_dialog_ink.png")
MODE = sys.argv[2] if len(sys.argv) > 2 else ""          # 空 = 笔感弹窗；menu = 页面菜单
SHOT = os.path.join(ROOT, "tools", "one_shot.py")

os.makedirs(LIB, exist_ok=True)
os.makedirs(os.path.dirname(OUT), exist_ok=True)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = LIB
LOG = os.path.join(os.path.expanduser("~"), "AppData", "Local", "FocusNote", "ink.log")
try:
    os.remove(LOG)
except OSError:
    pass

proc = subprocess.Popen([EXE, "--dialog-ink-demo" + (f"={MODE}" if MODE else "")], env=env,
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

HWND_TOPMOST = -1
SW_SHOWMAXIMIZED = 3


def find_window(title_part, timeout=60):
    end = time.time() + timeout
    found = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def cb(hwnd, _):
        n = u.GetWindowTextLengthW(hwnd)
        if n > 0:
            buf = ctypes.create_unicode_buffer(n + 1)
            u.GetWindowTextW(hwnd, buf, n + 1)
            if title_part in buf.value and u.IsWindowVisible(hwnd):
                found.append((hwnd, buf.value))
        return True

    while time.time() < end:
        found.clear()
        u.EnumWindows(cb, 0)
        if found:
            return found[0]
        time.sleep(0.4)
    return None, None


hwnd, title = find_window("PROBE DIALOG-INK")
if not hwnd:
    print("窗口没等到，放弃")
    proc.terminate()
    sys.exit(1)

print("window:", title)

# 菜单 / 浮层模式不能抢焦点：SetForegroundWindow 会直接把 Flyout 收掉，
# 抓出来的图上根本没有菜单。这两种模式只读窗口矩形，立刻抓。
if MODE not in ("menu", "shape"):
    # 先置顶再抓：普通窗口被别的窗口压住时，BitBlt 抓到的是压在上面的那个
    u.SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, 0x0002 | 0x0001)
    u.ShowWindow(hwnd, SW_SHOWMAXIMIZED)
    u.SetForegroundWindow(hwnd)
    time.sleep(2.0)

rect = wintypes.RECT()
u.GetWindowRect(hwnd, ctypes.byref(rect))
box = (rect.left, rect.top, rect.right, rect.bottom)
print("rect:", box)

# 抓屏交给独立进程（同进程抓屏会全黑）
subprocess.run([sys.executable, SHOT, OUT, *[str(v) for v in box]], check=False)

try:
    if os.path.exists(LOG):
        for line in open(LOG, encoding="utf-8", errors="replace").read().splitlines():
            if "DIALOG-INK-DEMO" in line or "FOCUS-DIALOG open" in line or "WIDTH-DIALOG" in line:
                print(line)
except OSError:
    pass

proc.terminate()
print("saved", OUT)
