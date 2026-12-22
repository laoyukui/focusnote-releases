"""端到端走「新建笔记」真实弹窗：切封面分组 → 点创建 → 进编辑页。

跑法：python tools/new_note_e2e.py [次数]

为什么需要它：这条路径的崩溃（0xC000027B / Microsoft.UI.Xaml.dll）托管层拿不到异常，
内建 probe 只能复刻时序、抓不到「真弹窗 + 16 张封面照片解码」的实际开销，
只能在真实窗口上用 UI 自动化走一遍。

每次运行都重启进程（--new-note 会直接弹出新建对话框），
点两下分组按钮（会解码 16 张照片）再点「创建」，然后看进程还活着没有。
"""
import os
import subprocess
import sys
import time

import uiautomation as auto

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ.get(
    "FOCUSNOTE_EXE",
    os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe"),
)
LIB = os.environ.get("FOCUSNOTE_LIBRARY", r"C:\Temp\fnprobe2")
LOG = os.path.join(os.environ["LOCALAPPDATA"], "FocusNote", "ink.log")

ROUNDS = int(sys.argv[1]) if len(sys.argv) > 1 else 2


def log_tail(n=10):
    try:
        with open(LOG, encoding="utf-8", errors="replace") as f:
            return "".join(f.readlines()[-n:])
    except OSError:
        return "(no log)"


def click(win, name, seconds=5.0):
    ctrl = win.ButtonControl(Name=name)
    if not ctrl.Exists(seconds):
        return False
    ctrl.Click()
    return True


def one_round(i):
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)

    env = dict(os.environ, FOCUSNOTE_LIBRARY=LIB)
    proc = subprocess.Popen([EXE, "--new-note"], env=env)

    win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
    if not win.Exists(20):
        print("round %d: 没有窗口" % i)
        proc.kill()
        return False

    # 等对话框铺开（封面照片要解码）
    time.sleep(6.0)
    if proc.poll() is not None:
        print("round %d: 弹窗阶段就崩了 code=%s" % (i, proc.returncode))
        print(log_tail())
        return False

    # 分组按钮不一定被 UIA 暴露（Popup 里的自定义按钮），点不到就跳过 —— 主目标是「关窗后立刻切页」
    if not click(win, "E 标本", 3):
        print("  (note) 「E 标本」没暴露给 UIA，跳过分组切换")
    time.sleep(0.8)

    click(win, "F 光影", 2)
    time.sleep(0.8)

    if not click(win, "创建并打开", 5):
        print("round %d: 没找到「创建」" % i)
        print(log_tail())
        proc.kill()
        return False

    # 创建 → 关窗 → 建页 → 首屏
    time.sleep(6.0)
    if proc.poll() is not None:
        print("round %d: 创建后崩了 code=%s" % (i, proc.returncode))
        print(log_tail())
        return False

    print("round %d ok" % i)
    proc.kill()
    return True


def main():
    if not os.path.exists(EXE):
        print("NO EXE " + EXE)
        return 2

    for i in range(1, ROUNDS + 1):
        if not one_round(i):
            return 1

    print("ALL OK rounds=%d" % ROUNDS)
    return 0


if __name__ == "__main__":
    sys.exit(main())
