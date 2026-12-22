"""端到端验证「更换封面」：卡片 ⋯ → 更换封面… → 点第 5 张 → 使用这张 → 落盘。

跑法：python tools/cover_flow_test.py
（自己启动应用、自己的临时库，测完关闭）
"""
import json
import os
import subprocess
import sys
import tempfile
import time

import uiautomation as auto

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cover_shot import EXE, LIB, build_library  # noqa: E402

EXPECT = 4          # 「封面 5」的下标是 4
TARGET_TITLE = "九年级物理 · 电磁感应"   # UpdatedAt 最新的一本，卡片区第一张


def kill():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)


def start():
    kill()
    time.sleep(1.0)
    env = dict(os.environ, FOCUSNOTE_LIBRARY=LIB, FOCUSNOTE_FORCE_LICENSE="paid")
    p = subprocess.Popen([EXE], env=env)
    time.sleep(13)
    win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
    if not win.Exists(3):
        print("FAIL 窗口没起来")
        sys.exit(1)
    return p, win


def read_cover():
    with open(os.path.join(LIB, "index.json"), encoding="utf-8") as f:
        for e in json.load(f):
            if e["Title"] == TARGET_TITLE:
                return e.get("CoverId")
    return None


def main():
    build_library()
    proc, win = start()

    more = win.ButtonControl(Name="更多操作")
    if not more.Exists(3):
        print("FAIL 找不到卡片 ⋯ 按钮")
        sys.exit(1)

    # 第一张卡的 ⋯
    first = more.GetChildren()[0] if more.GetChildren() else more
    first.Click()
    time.sleep(1.0)

    item = auto.MenuItemControl(Name="更换封面…")
    if not item.Exists(2):
        print("FAIL 菜单里没有「更换封面…」")
        proc.terminate()
        sys.exit(1)
    print("OK 菜单项「更换封面…」存在")
    item.Click()
    time.sleep(1.2)

    cell = auto.ButtonControl(Name="纯色块 · 纯色 5")
    if not cell.Exists(2):
        print("FAIL 封面网格里的「纯色块 · 纯色 5」点不到（AutomationPeer 缺失？）")
        proc.terminate()
        sys.exit(1)
    print("OK 网格格子可被 UIA 找到，name=纯色块 · 纯色 5")
    cell.Click()
    time.sleep(0.6)

    use = auto.ButtonControl(Name="使用这张")
    if not use.Exists(2):
        print("FAIL 没有「使用这张」按钮")
        proc.terminate()
        sys.exit(1)
    use.Click()
    time.sleep(1.5)

    before = read_cover()
    proc.terminate()
    time.sleep(0.8)

    if before == EXPECT:
        print(f"OK 落盘 CoverId={before}（期望 {EXPECT}）")
    else:
        print(f"FAIL CoverId={before}（期望 {EXPECT}）")
        sys.exit(1)


if __name__ == "__main__":
    main()
