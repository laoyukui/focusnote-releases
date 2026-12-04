# 验证「Inking 模式下 XAML 到底收不收得到笔指针」。
#
# 背景：笔尾橡皮的擦除位置只能从笔的指针事件里拿。如果 InkPresenter 把笔整个吃掉
# （连 XAML 路由都不派发），那这条路根本走不通，再改代码也没用。
# 本机没有手写笔，用系统自带的合成笔注入 CreateSyntheticPointerDevice /
# InjectSyntheticPointerInput 伪造一次「笔尖按下 → 移动 → 抬起」，看应用日志里
# 有没有 PENTAIL xaml sees pen tip。
#
# 注意：合成注入**不能**伪造笔尾（PEN_FLAG_ERASER 只有真实硬件/驱动才上报），
# 所以这里只能证明「XAML 收得到 Pen」，不能证明「收得到 eraser 标记」。
# 但两者在 XAML 路由里是同一种指针，区别只在 PointerPointProperties.IsEraser。
#
# 用法：python tools/pentail_probe.py

import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

_CANDIDATES = [
    os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
    os.path.join(ROOT, "src", "FocusNote", "bin", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
]
_BEST = max(_CANDIDATES,
            key=lambda d: os.path.getmtime(os.path.join(d, "FocusNote.dll"))
            if os.path.exists(os.path.join(d, "FocusNote.dll")) else 0)
EXE = os.environ.get("FOCUSNOTE_EXE") or os.path.join(_BEST, "FocusNote.exe")
LOG = os.path.join(os.path.expanduser("~"), "AppData", "Local", "FocusNote", "ink.log")
print("exe=" + EXE)

# 进程 DPI 感知：合成笔的坐标是**物理像素**，不设的话在 200% 缩放下会偏一半
ctypes.windll.shcore.SetProcessDpiAwareness(2)

u = ctypes.windll.user32
u.SetForegroundWindow.argtypes = [wintypes.HWND]
u.SetForegroundWindow.restype = wintypes.BOOL
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
u.ClientToScreen.restype = wintypes.BOOL

k32 = ctypes.windll.kernel32
k32.GetTickCount.restype = wintypes.DWORD

PT_PEN = 3

FLAG_NEW = 0x00000001
FLAG_INRANGE = 0x00000002
FLAG_INCONTACT = 0x00000004
FLAG_FIRSTBUTTON = 0x00000010
FLAG_PRIMARY = 0x00002000
FLAG_DOWN = 0x00010000
FLAG_UPDATE = 0x00020000
FLAG_UP = 0x00040000

MASK_PRESSURE = 0x00000001

# POINTER_PEN_INFO.penFlags：笔倒过来当橡皮
PEN_FLAG_ERASER = 0x00000004

CHANGE_FIRST_DOWN = 1
CHANGE_FIRST_UP = 2


class POINT(ctypes.Structure):
    _fields_ = [("x", wintypes.LONG), ("y", wintypes.LONG)]


class POINTER_INFO(ctypes.Structure):
    _fields_ = [
        ("pointerType", ctypes.c_int),
        ("pointerId", wintypes.UINT),
        ("frameId", wintypes.UINT),
        ("pointerFlags", ctypes.c_int),
        ("sourceDevice", wintypes.HANDLE),
        ("hwndTarget", wintypes.HWND),
        ("ptPixelLocation", POINT),
        ("ptHimetricLocation", POINT),
        ("ptPixelLocationRaw", POINT),
        ("ptHimetricLocationRaw", POINT),
        ("dwTime", wintypes.DWORD),
        ("historyCount", wintypes.UINT),
        ("inputState", ctypes.c_int),
        ("dwKeyStates", wintypes.UINT),
        ("performanceCount", ctypes.c_ulonglong),
        ("buttonChangeType", ctypes.c_int),
    ]


class PEN_INPUT(ctypes.Structure):
    _fields_ = [
        ("pointerInfo", POINTER_INFO),
        ("penMask", wintypes.UINT),
        ("pressure", wintypes.UINT),
        ("rotation", wintypes.UINT),
        ("tiltX", ctypes.c_int),
        ("tiltY", ctypes.c_int),
        # 少了这一个字段，结构比真正的 POINTER_PEN_INFO 短 4 字节，
        # 于是永远伪造不出 PEN_FLAG_ERASER（0x4）——之前"合成笔造不出笔尾"
        # 的结论就是被这个漏字段误导的，不是系统限制。
        ("penFlags", wintypes.UINT),
    ]


class _Union(ctypes.Union):
    _fields_ = [("penInfo", PEN_INPUT)]


class POINTER_TYPE_INFO(ctypes.Structure):
    _fields_ = [("type", ctypes.c_int), ("u", _Union)]


u.CreateSyntheticPointerDevice.argtypes = [ctypes.c_int, wintypes.ULONG, ctypes.c_int]
u.CreateSyntheticPointerDevice.restype = wintypes.HANDLE
u.InjectSyntheticPointerInput.argtypes = [wintypes.HANDLE,
                                          ctypes.POINTER(POINTER_TYPE_INFO),
                                          wintypes.UINT]
u.InjectSyntheticPointerInput.restype = wintypes.BOOL
u.DestroySyntheticPointerDevice.argtypes = [wintypes.HANDLE]
u.DestroySyntheticPointerDevice.restype = None


def log_size():
    try:
        return os.path.getsize(LOG)
    except OSError:
        return 0


def tail_log(offset):
    try:
        with open(LOG, "rb") as f:
            f.seek(offset)
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)

    proc = subprocess.Popen([EXE])
    time.sleep(1.0)

    import uiautomation as auto
    win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
    if not win.Exists(12):
        print("NO WINDOW")
        proc.kill()
        return 2

    # 走用户路径进编辑页：首页 → 点第一张卡片（--open-first 会崩，不能用）
    found = []

    def walk(node, depth=0):
        if depth > 10:
            return
        for c in node.GetChildren():
            if c.ControlTypeName == "TextControl" and c.Name:
                r = c.BoundingRectangle
                if (r.width() > 80 and r.height() > 20 and r.top > 200 and r.left > 500
                        and "新建笔记" not in c.Name and "空白笔记" not in c.Name
                        and "导入" not in c.Name):
                    found.append(c)
            walk(c, depth + 1)

    walk(win)
    found.sort(key=lambda c: (c.BoundingRectangle.top, c.BoundingRectangle.left))
    if not found:
        print("NO CARD")
        proc.kill()
        return 3

    win.SetActive()
    time.sleep(0.5)
    print("card=%r" % found[0].Name)
    found[0].Click()
    time.sleep(6)

    hwnd = u.FindWindowW(None, "焦点笔记")
    if not hwnd:
        print("NO HWND")
        proc.kill()
        return 2
    print("hwnd=0x%X" % hwnd)

    u.SetForegroundWindow(hwnd)
    time.sleep(0.8)

    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    pt = wintypes.POINT(rc.right // 2, int(rc.bottom * 0.55))
    u.ClientToScreen(hwnd, ctypes.byref(pt))
    print("target screen px=(%d,%d) client=%dx%d" % (pt.x, pt.y, rc.right, rc.bottom))

    # 第三个参数是 POINTER_FEEDBACK_MODE：DEFAULT=1（给 0 会 ERROR_INVALID_PARAMETER）
    # 笔的 maxCount 只能是 1
    device = u.CreateSyntheticPointerDevice(PT_PEN, 1, 1)
    if not device:
        print("CreateSyntheticPointerDevice FAILED err=%d" % ctypes.get_last_error())
        proc.kill()
        return 4
    print("synthetic pen device ok")

    offset = log_size()

    info = POINTER_TYPE_INFO()
    info.type = PT_PEN
    p = info.u.penInfo
    p.pointerInfo.pointerType = PT_PEN
    p.pointerInfo.pointerId = 7
    p.pointerInfo.hwndTarget = hwnd
    p.penMask = MASK_PRESSURE
    p.pressure = 512
    p.tiltX = 0
    p.tiltY = 0

    # FOCUSNOTE_ERASER=1 时注入「倒过来的笔」：PEN_FLAG_ERASER=0x4。
    # 这是真机笔尾在系统里的唯一标记，也是之前伪造不出来的那一位。
    if os.environ.get("FOCUSNOTE_ERASER") == "1":
        p.penFlags = PEN_FLAG_ERASER
        print("injecting as ERASER (penFlags=0x4)")

    def send(x, y, flags, change):
        p.pointerInfo.pointerFlags = flags
        p.pointerInfo.buttonChangeType = change
        p.pointerInfo.ptPixelLocation = POINT(x, y)
        p.pointerInfo.ptHimetricLocation = POINT(x, y)
        p.pointerInfo.ptPixelLocationRaw = POINT(x, y)
        p.pointerInfo.ptHimetricLocationRaw = POINT(x, y)
        p.pointerInfo.dwTime = k32.GetTickCount()
        p.pointerInfo.historyCount = 1
        p.pointerInfo.frameId += 1
        ok = u.InjectSyntheticPointerInput(device, ctypes.byref(info), 1)
        if not ok:
            print("inject FAILED err=%d flags=0x%X" % (ctypes.get_last_error(), flags))
        return ok

    contact = FLAG_INRANGE | FLAG_INCONTACT | FLAG_FIRSTBUTTON | FLAG_PRIMARY
    send(pt.x, pt.y, contact | FLAG_DOWN | FLAG_NEW, CHANGE_FIRST_DOWN)
    time.sleep(0.05)
    for i in range(1, 9):
        send(pt.x + i * 4, pt.y + i * 2, contact | FLAG_UPDATE, 0)
        time.sleep(0.03)
    send(pt.x + 32, pt.y + 16, FLAG_INRANGE | FLAG_UP, CHANGE_FIRST_UP)

    time.sleep(2.5)
    u.DestroySyntheticPointerDevice(device)

    text = tail_log(offset)
    hits = [ln for ln in text.splitlines()
            if "PENTAIL" in ln or "PEN INPUT" in ln or "BEAUTIFY" in ln]
    print("---- log after injection ----")
    for ln in hits[:20]:
        print(ln)
    if not hits:
        print("(空)")

    print("---- 结论 ----")
    fake = os.environ.get("FOCUSNOTE_PENTAIL_FAKE") == "1"
    if any("sees pen tip" in ln or "sees eraser" in ln for ln in hits):
        print("XAML 收到了 Pen 指针 → 笔尾路径可行")
    elif fake and any("sees eraser" in ln for ln in hits):
        # fake 模式下 isEraser 恒为 true，所以只会打 eraser 那条
        print("XAML 收到了 Pen 指针 → 笔尾路径可行")
    else:
        print("XAML 没收到 Pen 指针 → 笔尾这条路走不通，要换方案")

    if fake:
        downs = [ln for ln in hits if "PENTAIL down" in ln or "PENTAIL unproc down" in ln]
        if any("ok=True" in ln for ln in downs):
            print("坐标换算正确：BeginErase 命中了页面（ok=True）")
        elif downs:
            print("BeginErase 没命中页面（ok=False）→ 坐标换算或 PenTailActive 条件有问题")
        else:
            print("连 down 都没有 → PenTailActive 把关挡掉了或被 XAML 收走")

    time.sleep(0.5)
    proc.kill()
    return 0


if __name__ == "__main__":
    sys.exit(main())
