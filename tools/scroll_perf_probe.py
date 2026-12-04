# 滚动跟随性能探针：模拟「手指快速连续上滑」，量出视口补齐的延迟。
#
# 为什么需要它：「上滑很慢」是个主观描述，得翻译成一个数才好比较 ——
# 这里量的就是**最后一次滚轮事件 → 视口内所有页都有图（gap=0）** 的时间。
# 应用侧对应日志：`BITMAP full rendered=N gap=M` / `BITMAP lowres painted=N`。
#
#   python tools/scroll_perf_probe.py [滚轮次数] [每次间隔ms]
#
import ctypes
import os
import re
import subprocess
import sys
import time

import uiautomation as auto

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
LOG = os.path.join(os.environ["LOCALAPPDATA"], "FocusNote", "ink.log")

TICKS = int(sys.argv[1]) if len(sys.argv) > 1 else 30
GAP_MS = int(sys.argv[2]) if len(sys.argv) > 2 else 20

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
u.SetCursorPos.argtypes = [ctypes.c_int, ctypes.c_int]
u.SetCursorPos.restype = ctypes.wintypes.BOOL
u.mouse_event.argtypes = [ctypes.c_uint, ctypes.c_uint, ctypes.c_uint, ctypes.c_uint,
                          ctypes.c_void_p]
u.mouse_event.restype = None
WHEEL = 0x0800


def read_log():
    try:
        with open(LOG, encoding="utf-8", errors="replace") as f:
            return f.readlines()
    except OSError:
        return []


subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)

_env = dict(os.environ, FOCUSNOTE_BITMAP_LOG="1")
proc = subprocess.Popen([EXE], env=_env)
win = auto.WindowControl(searchDepth=1, Name="KG笔记")
if not win.Exists(10):
    print("NO WINDOW")
    proc.kill()
    sys.exit(2)

# 走用户路径：首页点第一张卡片（第一本就是那本 168 页讲义）
found = []


def walk(node, depth=0):
    if depth > 10:
        return
    for c in node.GetChildren():
        try:
            if c.ControlTypeName == "TextControl" and c.Name:
                r = c.BoundingRectangle
                if (r.width() > 80 and r.height() > 20 and r.top > 200 and r.left > 500
                        and "新建笔记" not in c.Name and "空白笔记" not in c.Name
                        and "导入" not in c.Name):
                    found.append(c)
        except Exception:
            pass
        walk(c, depth + 1)


walk(win)
found.sort(key=lambda c: (c.BoundingRectangle.top, c.BoundingRectangle.left))
if not found:
    print("NO CARD")
    proc.kill()
    sys.exit(3)

print("card=%r" % found[0].Name)
win.SetActive()
time.sleep(0.4)
found[0].Click()
time.sleep(3.0)

rc = win.BoundingRectangle
cx = (rc.left + rc.right) // 2
cy = (rc.top + rc.bottom) // 2
u.SetCursorPos(cx, cy)
time.sleep(0.2)

start_lines = len(read_log())

# 连续上滑（WheelDown = 往后面的页走）
u.mouse_event(WHEEL, 0, 0, ctypes.c_uint(-120 & 0xFFFFFFFF), None)
for _ in range(TICKS):
    u.mouse_event(WHEEL, 0, 0, ctypes.c_uint(-120 & 0xFFFFFFFF), None)
    time.sleep(GAP_MS / 1000.0)

t_end = time.time()

# 等 gap 归零（或超时 4s）
best = None
gap0_at = None
while time.time() - t_end < 4.0:
    lines = read_log()
    new = lines[start_lines:]
    for line in new:
        m = re.search(r"BITMAP (?:full rendered=\d+ gap=(\d+)|viewport ready (\d+)ms)", line)
        if m:
            best = (line.strip(), m.group(1))
            if "viewport ready" in line and gap0_at is None:
                gap0_at = time.time()
    if gap0_at:
        break
    time.sleep(0.05)

print("--- 滚轮 %d 次 × %dms ---" % (TICKS, GAP_MS))
for line in read_log()[start_lines:]:
    if "BITMAP" in line or "bitmap fail" in line:
        print(line.rstrip())

if gap0_at:
    print("视口补齐 %d ms" % int((gap0_at - t_end) * 1000))
else:
    print("4 秒内没有补齐，最后一条: %r" % (best[0] if best else None))

proc.kill()
