# -*- coding: utf-8 -*-
"""用 UIAutomation 探测应用窗口内的按钮，作为「只读态拦截」验证的前置。
不用模拟鼠标：应用在后台时 SetForegroundWindow 会被拒绝，点击会落到别的窗口上。
"""
import os
import subprocess
import time

import uiautomation as auto

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(
    ROOT, "src", "FocusNote", "bin", "x64", "Release",
    "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe",
)
LIB = os.path.join(os.environ.get("TEMP", "."), "fn-gate-lib")


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1)
    os.makedirs(LIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = LIB
    env["FOCUSNOTE_FORCE_LICENSE"] = "expired"
    proc = subprocess.Popen([EXE], env=env)

    win = None
    for _ in range(30):
        time.sleep(1)
        win = auto.WindowControl(searchDepth=1, Name="KG笔记")
        if win.Exists(0, 0):
            break
    if win is None or not win.Exists(0, 0):
        print("窗口未找到")
        proc.terminate()
        return

    print("window found:", win.Name)
    auto.SetForegroundWindow(win.NativeWindowHandle)
    time.sleep(1)

    # 列出所有按钮，方便定位「新建笔记」
    buttons = []
    for ctrl, depth in auto.WalkControl(win, maxDepth=12):
        if ctrl.ControlType == auto.ControlType.ButtonControl:
            try:
                buttons.append((ctrl.Name, depth))
            except Exception:
                pass
    print("buttons:", len(buttons))
    for name, depth in buttons:
        print(f"  {'  ' * min(depth, 6)}[{depth}] '{name}'")

    proc.terminate()
    print("done")


if __name__ == "__main__":
    main()
