# 宣传视频素材抓取：复制临时库 → 启动软件各功能页 → 窗口置前 → 只截软件窗口（去桌面/任务栏）。
#   python tools/_capture_promo.py
import ctypes
import os
import shutil
import subprocess
import time
from ctypes import wintypes

from PIL import ImageGrab

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Debug",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
OUT = os.path.join(ROOT, "预览", "宣传素材")

REAL_LIB = os.path.join(os.environ["LOCALAPPDATA"], "FocusNote", "library")
LIB = os.path.join(os.environ["TEMP"], "fn-promo-lib")
LOG = os.path.join(os.environ["TEMP"], "fn-promo.log")

user32 = ctypes.windll.user32
# DPI 感知：否则 GetWindowRect 返回逻辑像素、ImageGrab 用物理像素，截图错位
try:
    ctypes.windll.shcore.SetProcessDpiAwareness(2)
except Exception:
    user32.SetProcessDPIAware()


def kill():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(0.5)


def window_rect(pid):
    """找到该进程可见窗口的屏幕矩形，返回 (l,t,r,b)。"""
    found = []
    WndProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def visit(hwnd, _):
        p = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value == pid and user32.IsWindowVisible(hwnd):
            r = wintypes.RECT()
            user32.GetWindowRect(hwnd, ctypes.byref(r))
            if r.right - r.left > 400 and r.bottom - r.top > 300:
                found.append((hwnd, (r.left, r.top, r.right, r.bottom)))
        return True

    user32.EnumWindows(WndProc(visit), 0)
    return found


def front_and_capture(pid, out):
    wins = window_rect(pid)
    if not wins:
        print("NO WINDOW", out)
        return
    hwnd = wins[0][0]
    user32.ShowWindow(hwnd, 3)   # SW_MAXIMIZE
    user32.SetForegroundWindow(hwnd)
    time.sleep(1.2)
    user32.SetForegroundWindow(hwnd)
    time.sleep(0.4)
    # 最大化后全屏截取，裁掉底部任务栏（约 48px）和左右极窄边缘
    sw = user32.GetSystemMetrics(0)
    sh = user32.GetSystemMetrics(1)
    img = ImageGrab.grab(bbox=(0, 0, sw, sh - 48))
    img.save(out)
    print("saved", out, img.size)


def run(arg, wait, name):
    kill()
    if os.path.exists(LOG):
        os.remove(LOG)
    env = os.environ.copy()
    env["FOCUSNOTE_LIBRARY"] = LIB
    env["FOCUSNOTE_PROBE_LOG"] = LOG
    env["DOTNET_ROOT"] = os.path.join(os.path.expanduser("~"), "dotnet")
    env["PATH"] = env["DOTNET_ROOT"] + os.pathsep + env.get("PATH", "")
    cmd = [EXE] + ([arg] if arg else [])
    proc = subprocess.Popen(cmd, env=env)
    time.sleep(wait)
    if proc.poll() is None:
        front_and_capture(proc.pid, os.path.join(OUT, name + ".png"))
    else:
        print("PROC EXITED", name, proc.poll())
    kill()
    time.sleep(0.4)


def main():
    os.makedirs(OUT, exist_ok=True)
    # 复制真实库到临时目录，绝不碰用户数据
    if os.path.isdir(LIB):
        shutil.rmtree(LIB)
    shutil.copytree(REAL_LIB, LIB)
    print("temp lib copied")

    # 首页（默认启动）
    run(None, 8, "01-首页")

    # 演示墨迹书写
    run("--demo-ink", 16, "02-手写笔迹")

    # 点名转盘
    run("--roll-live", 6, "03-点名转盘")

    # 试卷批注
    run("--exam-paper-probe", 9, "04-试卷视图")

    # PDF 批注
    run("--pdf-then-new-probe", 7, "05-PDF批注")

    # 深色模式书写
    run("--dark-editor", 7, "06-深色书写")

    kill()


if __name__ == "__main__":
    main()
