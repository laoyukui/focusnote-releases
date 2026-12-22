# 1.2.3 书写手感回归：跑 --pen-feel-probe / --live-ink-probe，抓屏并打印探针日志。
#   python tools/_probe_pen_feel.py <flag> <out.png> [wait_seconds]
import os
import subprocess
import sys
import time

import ctypes
from ctypes import wintypes

from PIL import ImageGrab


def bring_to_front(pid):
    """把本次启动的应用窗口提到最前面，避免别的软件弹窗挡住抓屏。"""
    user32 = ctypes.windll.user32
    found = []

    WndProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def visit(hwnd, _):
        p = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value == pid and user32.IsWindowVisible(hwnd):
            found.append(hwnd)
        return True

    user32.EnumWindows(WndProc(visit), 0)
    for hwnd in found:
        user32.ShowWindow(hwnd, 9)   # SW_RESTORE
        user32.SetForegroundWindow(hwnd)
    return len(found)

EXE = os.path.join(
    os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
    "src", "FocusNote", "bin", "x64", "Debug", "net9.0-windows10.0.19041.0",
    "win-x64", "FocusNote.exe",
)
FLAG = sys.argv[1]
OUT = sys.argv[2]
WAIT = float(sys.argv[3]) if len(sys.argv) > 3 else 12.0
LOG = os.path.join(os.environ["TEMP"], "fn-pen-feel.log")

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(0.8)
if os.path.exists(LOG):
    os.remove(LOG)

env = os.environ.copy()
env["FOCUSNOTE_LIBRARY"] = os.path.join(os.environ["TEMP"], "fn-pen-feel-lib")
env["FOCUSNOTE_PROBE_LOG"] = LOG
# Debug 产物是框架依赖的，显式告诉宿主 SDK 装在哪
env["DOTNET_ROOT"] = os.path.join(os.path.expanduser("~"), "dotnet")
env["PATH"] = env["DOTNET_ROOT"] + os.pathsep + env.get("PATH", "")
proc = subprocess.Popen([EXE, FLAG], env=env)
time.sleep(WAIT)
if proc.poll() is None:
    print("windows brought to front:", bring_to_front(proc.pid))
    time.sleep(0.6)
    ImageGrab.grab().save(OUT)
    print("saved", OUT)
    proc.terminate()
    try:
        proc.wait(timeout=5)
    except subprocess.TimeoutExpired:
        subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
else:
    print("APP EXITED", proc.returncode)

time.sleep(0.4)
if os.path.exists(LOG):
    for line in open(LOG, encoding="utf-8", errors="replace"):
        if any(k in line for k in ("PEN-FEEL", "LIVE-INK", "FAIL", "EXCEPTION", "UNHANDLED")):
            print(line.rstrip())
else:
    print("NO LOG", LOG)
