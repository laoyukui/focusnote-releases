# 1.2.5 文件夹自由排序回归：两阶段进程验证「上移」写进 folders.json、重启后顺序保留。
#   python tools/_probe_folder_order.py
import ctypes
import os
import shutil
import subprocess
import time
from ctypes import wintypes

from PIL import ImageGrab


def bring_to_front(pid):
    """把本次启动的窗口提到最前，避免 WPS 等弹窗挡住抓屏。"""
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
        user32.ShowWindow(hwnd, 9)
        user32.SetForegroundWindow(hwnd)
    return len(found)


ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(
    ROOT, "src", "FocusNote", "bin", "x64", "Debug", "net9.0-windows10.0.19041.0",
    "win-x64", "FocusNote.exe",
)
LIB = os.path.join(os.environ["TEMP"], "fn-folder-order-lib")
LOG = os.path.join(os.environ["TEMP"], "fn-folder-order.log")


def kill():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(0.6)


def run(mode, out=None):
    kill()
    if os.path.exists(LOG):
        os.remove(LOG)
    env = os.environ.copy()
    env["FOCUSNOTE_LIBRARY"] = LIB          # 两阶段共用同一个临时库，才测得出落盘
    env["FOCUSNOTE_PROBE_LOG"] = LOG
    env["FOCUSNOTE_FOLDER_ORDER_PROBE"] = mode
    env["DOTNET_ROOT"] = os.path.join(os.path.expanduser("~"), "dotnet")
    env["PATH"] = env["DOTNET_ROOT"] + os.pathsep + env.get("PATH", "")
    proc = subprocess.Popen([EXE, "--folder-order-probe"], env=env)
    time.sleep(9)
    if proc.poll() is None and out:
        bring_to_front(proc.pid)
        time.sleep(0.8)
        ImageGrab.grab().save(out)
        print("saved", out)
    kill()
    time.sleep(0.4)
    if os.path.exists(LOG):
        return [line.rstrip() for line in open(LOG, encoding="utf-8", errors="replace")]
    return []


# write 阶段从干净库开始；read 阶段复用它，模拟重启
if os.path.isdir(LIB):
    shutil.rmtree(LIB)

wlog = run("write", os.path.join(ROOT, "预览", "文件夹排序-调整后.png"))
rlog = run("read", os.path.join(ROOT, "预览", "文件夹排序-重启后.png"))

for line in wlog + rlog:
    if "FOLDER-ORDER-PROBE" in line:
        print(line)

w = next((l for l in wlog if "FOLDER-ORDER-PROBE write" in l), "")
r = next((l for l in rlog if "FOLDER-ORDER-PROBE read" in l), "")
ok_write = "moved=True" in w
ok_read = "orderKept=True" in r and "leftRows=" in r
print("FOLDER-ORDER", "ALL PASS" if (ok_write and ok_read) else "FAIL",
      f"write={ok_write} read={ok_read}")
