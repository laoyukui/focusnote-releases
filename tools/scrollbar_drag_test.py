# 验证「鼠标拖动右侧滚动条能否滚动页面」。
# 做法：启动 → UIA 点卡片进编辑页 → 记下右下角页码 → 真实鼠标按住滑块往下拖
#       → 再读页码，看是否从第 1 页跳到靠后的页。
#   python tools/scrollbar_drag_test.py
import ctypes
import os
import subprocess
import sys
import time

import uiautomation as auto

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
u.SetCursorPos.argtypes = [ctypes.c_int, ctypes.c_int]
u.SetCursorPos.restype = ctypes.wintypes.BOOL
u.mouse_event.argtypes = [ctypes.c_uint, ctypes.c_uint, ctypes.c_uint, ctypes.c_uint,
                          ctypes.c_void_p]

LEFTDOWN, LEFTUP = 0x0002, 0x0004
MOVE, ABSOLUTE = 0x0001, 0x8000
u.GetSystemMetrics.restype = ctypes.c_int
u.mouse_event.restype = None


def page_label(win):
    """右下角浮岛里的页码，x:Name=PageLabel → AutomationId=PageLabel，文本形如「81 / 260」。"""
    found = []

    def walk(node, depth=0):
        if depth > 12:
            return
        try:
            kids = node.GetChildren()
        except Exception:
            return
        for c in kids:
            try:
                if c.ControlTypeName == "TextControl" and c.AutomationId == "PageLabel":
                    found.append(c.Name)
            except Exception:
                pass
            walk(c, depth + 1)

    walk(win)
    return found[0] if found else None


def client_rect_of(window_name):
    """客户区在屏幕上的物理坐标（含边框的窗口矩形不可靠，右边会多出十几像素）。"""
    from ctypes import wintypes
    hwnd = u.FindWindowW(None, window_name)
    rc = wintypes.RECT()
    u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
    u.GetClientRect(hwnd, ctypes.byref(rc))

    class POINT(ctypes.Structure):
        _fields_ = [("x", ctypes.c_long), ("y", ctypes.c_long)]

    pt = POINT(0, 0)
    u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(POINT)]
    u.ClientToScreen(hwnd, ctypes.byref(pt))
    return pt.x, pt.y, rc.right, rc.bottom


def move_to(x, y):
    """绝对坐标移动鼠标。
    ⚠️ 不能用 SetCursorPos：它只挪光标，不保证给非前台窗口投递 WM_MOUSEMOVE，
    表现是「GetCursorPos 读回对得上，应用侧坐标却纹丝不动」。必须走 mouse_event。"""
    sw = u.GetSystemMetrics(0)
    sh = u.GetSystemMetrics(1)
    ax = int(x * 65535 / max(1, sw - 1))
    ay = int(y * 65535 / max(1, sh - 1))
    u.mouse_event(MOVE | ABSOLUTE, ax, ay, 0, None)


def drag(x1, y1, x2, y2, steps=14):
    move_to(x1, y1)
    time.sleep(0.25)
    u.mouse_event(LEFTDOWN, 0, 0, 0, None)
    time.sleep(0.12)
    for i in range(1, steps + 1):
        nx = x1 + (x2 - x1) * i // steps
        ny = y1 + (y2 - y1) * i // steps
        move_to(nx, ny)
        if i in (1, steps):
            time.sleep(0.05)
            print("  光标读回:", read_cursor(), "期望:", (nx, ny))
        time.sleep(0.035)
    time.sleep(0.25)
    u.mouse_event(LEFTUP, 0, 0, 0, None)
    time.sleep(0.9)


def read_cursor():
    from ctypes import wintypes

    class POINT(ctypes.Structure):
        _fields_ = [("x", ctypes.c_long), ("y", ctypes.c_long)]

    p = POINT()
    u.GetCursorPos(ctypes.byref(p))
    return (p.x, p.y)


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.2)
    proc = subprocess.Popen([EXE])
    time.sleep(9)
    if proc.poll() is not None:
        print("首页就崩了 code=%d" % proc.returncode)
        return 1

    win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
    if not win.Exists(6):
        print("没有窗口")
        return 2

    cards = []

    def walk(node, depth=0):
        if depth > 10:
            return
        for c in node.GetChildren():
            if c.ControlTypeName == "TextControl" and c.Name:
                r = c.BoundingRectangle
                if (r.width() > 80 and r.height() > 20 and r.top > 200 and r.left > 500
                        and "新建笔记" not in c.Name and "空白笔记" not in c.Name
                        and "导入" not in c.Name):
                    cards.append(c)
            walk(c, depth + 1)

    walk(win)
    if not cards:
        print("找不到笔记卡片")
        return 3
    cards.sort(key=lambda c: (c.BoundingRectangle.top, c.BoundingRectangle.left))
    win.SetActive()
    time.sleep(0.5)

    # 首页刚起来时卡片可能还在做入场动画，点一次不一定进得去 —— 轮询重试，别把
    # 「没进编辑页」误报成「拖动失效」。
    for attempt in range(3):
        cards[0].Click()
        for _ in range(12):
            time.sleep(1)
            if page_label(win):
                break
        if page_label(win):
            break
        print("第 %d 次点卡片没进编辑页，重试" % (attempt + 1))
        time.sleep(1)

    if proc.poll() is not None:
        print("进编辑页崩了 code=%d" % proc.returncode)
        return 4

    win.SetActive()
    time.sleep(0.5)

    rect = win.BoundingRectangle
    cx, cy, cw, ch = client_rect_of("焦点笔记")
    print("客户区 origin=(%d,%d) %dx%d" % (cx, cy, cw, ch))

    before = page_label(win)
    print("拖动前页码:", before)
    if before is None:
        print("没找到 PageLabel —— 可能没进编辑页")
        subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
        return 4

    # 滚动条：右边距 4 DIP + 12 DIP 命中区 → 中心距客户区右边缘 10 DIP = 20 物理像素
    # 轨道顶 = 标签栏 40 + 工具栏 56 + 上边距 10 = 106 DIP；滑块高 46 DIP，取中段起拖
    # 轨道底 = 客户区高 − 上下边距 10 DIP —— 拖到接近底部
    scale = 2
    x = cx + cw - 10 * scale
    y1 = cy + (96 + 10 + 23) * scale
    y2 = cy + (ch // scale - 10 - 14) * scale
    print("拖动 (%d,%d) → (%d,%d)" % (x, y1, x, y2))

    drag(x, y1, x, y2)

    after = page_label(win)
    print("拖动后页码:", after)

    alive = proc.poll() is None
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)

    ok = bool(before) and bool(after) and before != after
    print("结果:", "拖动滚动条生效" if ok else "页码没变，拖动可能没接上", "| 进程存活:", alive)
    return 0 if ok and alive else 5


if __name__ == "__main__":
    sys.exit(main())
