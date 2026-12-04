# 模拟真实用户：启动首页 → 点一张笔记卡片进编辑页 → 停 6 秒 → 看进程是否还活着。
#   python tools/editor_stability.py [次数]
import os
import subprocess
import sys
import time

import uiautomation as auto

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
N = int(sys.argv[1]) if len(sys.argv) > 1 else 3

results = []
for i in range(N):
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.2)
    p = subprocess.Popen([EXE])
    time.sleep(9)
    if p.poll() is not None:
        results.append("首页就崩了")
        print(i, results[-1], flush=True)
        continue

    win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
    if not win.Exists(3):
        results.append("没有窗口")
        print(i, results[-1], flush=True)
        continue

    # 卡片标题是 TextControl；取第二张（第一张是「新建笔记」卡）
    cards = []
    def walk(node, depth=0):
        if depth > 10:
            return
        for c in node.GetChildren():
            if c.ControlTypeName == "TextControl" and c.Name:
                r = c.BoundingRectangle
                # 只看卡片区（屏幕坐标，2x DPI）：左边 500px 是导航栏；跳过「新建」那张卡
                if (r.width() > 80 and r.height() > 20 and r.top > 200 and r.left > 500
                        and "新建笔记" not in c.Name and "空白笔记" not in c.Name and "导入" not in c.Name):
                    cards.append(c)
            walk(c, depth + 1)
    walk(win)
    cards.sort(key=lambda c: (c.BoundingRectangle.top, c.BoundingRectangle.left))
    if not cards:
        results.append("找不到卡片")
        print(i, results[-1], flush=True)
        continue

    target = cards[0]
    win.SetActive()
    time.sleep(0.5)
    target.Click()
    time.sleep(6.5)

    log_path = os.path.join(os.environ.get("LOCALAPPDATA") or
                            os.path.expanduser(r"~\AppData\Local"),
                            "FocusNote", "ink.log")
    log = open(log_path, encoding="utf-8", errors="ignore").read()
    entered = "SHOW EDITOR ink ready active=" in log and "active= pages" not in log.split("SHOW EDITOR ink ready")[-1][:40]

    if p.poll() is None:
        results.append("进编辑页 OK" if entered else "没进编辑页但进程活着")
    else:
        results.append("进编辑页崩 %d" % p.returncode)
    print(i, results[-1], "title=%r" % target.Name, flush=True)
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)

print("结果:", results)
