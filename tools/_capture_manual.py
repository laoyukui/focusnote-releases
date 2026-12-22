# 使用说明书配图抓取：复制真实库到临时目录 → 启动软件各功能页 → 窗口置前 → 只截软件窗口。
#   python tools/_capture_manual.py
import ctypes
import os
import shutil
import subprocess
import sys
import time
from ctypes import wintypes

from PIL import ImageGrab

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Debug",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
OUT = os.path.join(ROOT, "docs", "说明书素材", "截图")

LIB = os.path.join(os.environ["TEMP"], "fn-manual-lib")
LOG = os.path.join(os.environ["TEMP"], "fn-manual.log")
MAKE_LIB = os.path.join(ROOT, "tools", "_make_manual_lib.py")

user32 = ctypes.windll.user32
try:
    ctypes.windll.shcore.SetProcessDpiAwareness(2)
except Exception:
    user32.SetProcessDPIAware()


def kill():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(0.5)


def window_rect(pid):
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
    user32.ShowWindow(hwnd, 3)
    user32.SetForegroundWindow(hwnd)
    time.sleep(1.0)
    user32.SetForegroundWindow(hwnd)
    time.sleep(0.4)
    sw = user32.GetSystemMetrics(0)
    sh = user32.GetSystemMetrics(1)
    img = ImageGrab.grab(bbox=(0, 0, sw, sh - 48))
    img.save(out, optimize=True)
    print("saved", os.path.basename(out), img.size)


def run(args, wait, name):
    kill()
    if os.path.exists(LOG):
        os.remove(LOG)
    env = os.environ.copy()
    env["FOCUSNOTE_LIBRARY"] = LIB
    env["FOCUSNOTE_PROBE_LOG"] = LOG
    env["DOTNET_ROOT"] = os.path.join(os.path.expanduser("~"), "dotnet")
    env["PATH"] = env["DOTNET_ROOT"] + os.pathsep + env.get("PATH", "")
    proc = subprocess.Popen([EXE] + args, env=env)
    time.sleep(wait)
    if proc.poll() is None:
        front_and_capture(proc.pid, os.path.join(OUT, name + ".png"))
        if os.path.exists(LOG):
            print("  log:", open(LOG, encoding="utf-8", errors="ignore").read()[-400:].replace("\n", " | "))
    else:
        print("PROC EXITED", name, proc.poll())
    kill()
    time.sleep(0.4)


def main():
    os.makedirs(OUT, exist_ok=True)
    # 只造虚构演示库，绝不碰真实笔记库（用户明确要求不泄露文件内容）
    subprocess.run([sys.executable, MAKE_LIB], check=True)
    print("clean demo library ready")

    cw = os.path.join(ROOT, "design", "prototype.html")

    shots = [
        ([],                                  8,  "01-首页"),
        (["--new-note"],                      6,  "02-新建笔记"),
        (["--folder-order-probe"],            7,  "03-文件夹排序"),
        (["--demo-ink"],                      15, "04-手写笔迹"),
        (["--palette-probe"],                 10, "05-调色盘"),
        (["--pen-settings-probe"],            10, "06-笔感设置"),
        (["--open-first", "--layer-probe"],   12, "07-图层"),
        (["--open-first", "--margin-probe"],  14, "08-页面留白"),
        (["--open-first", "--shape-curve-probe"], 10, "09-图形工具"),
        (["--tape-probe"],                    8,  "10-胶带"),
        (["--open-title", "示例 PDF：九年级物理"], 9, "11-PDF批注"),
        (["--open-first", "--exam-probe"],    11, "12-试卷库"),
        (["--exam-analysis-probe"],           8,  "13-试卷分析"),
        (["--ai-settings-probe"],             6,  "14-AI设置"),
        (["--cw-probe=" + cw],                10, "15-课件播放"),
        (["--settings-dialog"],               6,  "16-设置页"),
        (["--backup-dialog"],                 7,  "17-备份还原"),
        (["--roll-live"],                     7,  "18-点名转盘"),
        (["--dark-editor"],                   8,  "19-深色书写"),
        # 1.2.17：说明书已改成库里的一份普通 PDF 笔记，--help-probe 外部阅读器自检移除。
    ]

    for args, wait, name in shots:
        print("SHOT", name, args)
        run(args, wait, name)

    kill()


if __name__ == "__main__":
    main()
