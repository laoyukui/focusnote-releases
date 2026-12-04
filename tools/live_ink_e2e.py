# 0.9.28 端到端验证：用系统合成笔输入真的写一笔，看自绘引擎收不收得到。
#
# 前面几个 --live-ink-* 探针都是直接调函数，验不到三件事：
#   1. 摘笔之后 XAML 到底还收不收得到笔指针（收不到就整页写不出字）
#   2. 指针坐标换算到页内之后落点对不对
#   3. 抬笔提交的笔迹是不是走完了补页 / 美化 / 自动滚动这些收尾
# 这里统统靠真指针走一遍：启动 → 开临时笔记 → 注入「落笔 → 40 段移动 → 抬笔」。
#
# 用法：python tools/live_ink_e2e.py

import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "FocusNote", "bin", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64")
EXE = os.path.join(BIN, "FocusNote.exe")
LIB = os.path.join(ROOT, "tools", "_probe_lib_e2e")
LOG = os.path.join(os.path.expanduser("~"), "AppData", "Local", "FocusNote", "ink.log")

print("exe=" + EXE)

# 合成笔的坐标是物理像素：不设 DPI 感知，200% 缩放下会偏一半
ctypes.windll.shcore.SetProcessDpiAwareness(2)

u = ctypes.windll.user32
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
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(POINT)]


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

    if os.path.isdir(LIB):
        import shutil
        shutil.rmtree(LIB, ignore_errors=True)
    os.makedirs(LIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = LIB

    # 先把上一轮的日志清掉：不然「等它准备好」会立刻匹配到旧内容，
    # 应用还没起来就去找窗口，必然 NO HWND。
    try:
        os.remove(LOG)
    except OSError:
        pass

    proc = subprocess.Popen([EXE, "--live-ink-e2e"], env=env)
    # 等它开好临时笔记并进编辑页
    for _ in range(40):
        time.sleep(0.5)
        if "LIVE-INK E2E ready" in tail_log(0):
            break

    prep = [ln for ln in tail_log(0).splitlines() if "LIVE-INK E2E" in ln]
    print("---- 准备阶段 ----")
    for ln in prep[-3:]:
        print(ln)
    if not prep or "ready" not in prep[-1]:
        print("准备失败：没进编辑页")
        proc.kill()
        return 2

    hwnd = u.FindWindowW(None, "PROBE LIVE-INK E2E")
    if not hwnd:
        hwnd = u.FindWindowW(None, "KG笔记")
    if not hwnd:
        print("NO HWND")
        proc.kill()
        return 3
    u.ShowWindow(hwnd, 3)
    u.SetForegroundWindow(hwnd)
    time.sleep(1.0)

    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    # 页面在窗口中央：从中间偏上起笔，向右画一条正弦波
    origin = POINT(rc.right // 2 - 200, int(rc.bottom * 0.32))
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    print("client=%dx%d start=%d,%d" % (rc.right, rc.bottom, origin.x, origin.y))

    device = u.CreateSyntheticPointerDevice(PT_PEN, 1, 1)
    if not device:
        print("CreateSyntheticPointerDevice FAILED err=%d" % ctypes.get_last_error())
        proc.kill()
        return 4

    offset = log_size()

    info = POINTER_TYPE_INFO()
    info.type = PT_PEN
    p = info.u.penInfo
    p.pointerInfo.pointerType = PT_PEN
    p.pointerInfo.pointerId = 9
    p.pointerInfo.hwndTarget = hwnd
    p.penMask = MASK_PRESSURE
    p.pressure = 512
    p.pointerInfo.frameId = 0

    def send(x, y, flags, change, pressure):
        p.pointerInfo.pointerFlags = flags
        p.pointerInfo.buttonChangeType = change
        p.pointerInfo.ptPixelLocation = POINT(x, y)
        p.pointerInfo.ptHimetricLocation = POINT(x, y)
        p.pointerInfo.ptPixelLocationRaw = POINT(x, y)
        p.pointerInfo.ptHimetricLocationRaw = POINT(x, y)
        p.pointerInfo.dwTime = k32.GetTickCount()
        p.pointerInfo.historyCount = 1
        p.pointerInfo.frameId += 1
        p.pressure = pressure
        return u.InjectSyntheticPointerInput(device, ctypes.byref(info), 1)

    import math

    contact = FLAG_INRANGE | FLAG_INCONTACT | FLAG_FIRSTBUTTON | FLAG_PRIMARY
    send(origin.x, origin.y, contact | FLAG_DOWN | FLAG_NEW, CHANGE_FIRST_DOWN, 700)
    time.sleep(0.05)

    steps = 40
    x, y = origin.x, origin.y
    for i in range(1, steps + 1):
        x = origin.x + i * 6
        y = origin.y + int(18 * math.sin(i * 0.22))
        # 压力从 700 缓慢收到 300，模拟正常收笔
        pressure = int(700 - 400 * i / steps)
        send(x, y, contact | FLAG_UPDATE, 0, pressure)
        time.sleep(0.012)

    send(x, y, FLAG_INRANGE | FLAG_UP, CHANGE_FIRST_UP, 300)
    time.sleep(2.5)
    u.DestroySyntheticPointerDevice(device)

    text = tail_log(offset)
    hits = [ln for ln in text.splitlines()
            if "LIVE-INK" in ln or "RULER" in ln or "SNAP wait" in ln
            or "BEAUTIFY" in ln or "UNHANDLED" in ln]
    print("---- 注入后日志 ----")
    for ln in hits[:24]:
        print(ln)

    down = any("RULER down" in ln and "live=True" in ln for ln in hits)
    commit = [ln for ln in hits if "LIVE-INK commit" in ln]
    fail = [ln for ln in hits if "fail" in ln.lower() or "UNHANDLED" in ln]

    print("---- 结论 ----")
    print(("PASS" if down else "FAIL") + " 真笔指针落进了自绘引擎")
    print(("PASS" if commit else "FAIL") + " 抬笔提交了一条真笔迹"
          + ("  " + commit[-1] if commit else ""))
    if fail:
        print("FAIL 过程中有异常：")
        for ln in fail[:5]:
            print("  " + ln)
    else:
        print("PASS 全程没有异常日志")

    time.sleep(0.5)
    if os.environ.get("FOCUSNOTE_E2E_KEEP") == "1":
        print("(保留窗口，便于截图)")
    else:
        proc.kill()
    return 0 if (down and commit and not fail) else 1


if __name__ == "__main__":
    sys.exit(main())
