# 1.2.7 一笔成型「按住即变」端到端探针。
# 用法：python tools/_probe_snap_morph.py [Calligraphy|Ballpoint|Pen]
# 用系统合成笔注入（鼠标不能写字），画一条略抖的线 → 不抬笔停住 → 按住期间抓屏
# → 抬笔。检查 ink.log：按住时就该 hold-confirm + 变形，抬笔不该再走 0.6 秒保底。
import ctypes
import math
import os
import shutil
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ.get("FOCUSNOTE_EXE") or os.path.join(
    ROOT, "src", "FocusNote", "bin", "x64", "Debug",
    "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
LOG = os.path.join(os.path.expanduser("~"), "AppData", "Local", "FocusNote", "ink.log")
TOOL = sys.argv[1] if len(sys.argv) > 1 else "Calligraphy"
TMPLIB = os.path.join(os.environ.get("TEMP", "."), "fn-snap-morph-lib")
OUT = os.path.join(ROOT, "tools", f"_snap_morph_{TOOL}.png")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
k32 = ctypes.windll.kernel32
u.SetForegroundWindow.argtypes = [wintypes.HWND]
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
k32.GetTickCount.restype = wintypes.DWORD

PT_PEN = 3
FLAG_NEW, FLAG_INRANGE, FLAG_INCONTACT = 0x1, 0x2, 0x4
FLAG_FIRSTBUTTON, FLAG_PRIMARY = 0x10, 0x2000
FLAG_DOWN, FLAG_UPDATE, FLAG_UP = 0x10000, 0x20000, 0x40000
CHANGE_DOWN, CHANGE_UP = 1, 2
MASK_PRESSURE = 0x1


class POINT(ctypes.Structure):
    _fields_ = [("x", wintypes.LONG), ("y", wintypes.LONG)]


class POINTER_INFO(ctypes.Structure):
    _fields_ = [
        ("pointerType", ctypes.c_int), ("pointerId", wintypes.UINT),
        ("frameId", wintypes.UINT), ("pointerFlags", ctypes.c_int),
        ("sourceDevice", wintypes.HANDLE), ("hwndTarget", wintypes.HWND),
        ("ptPixelLocation", POINT), ("ptHimetricLocation", POINT),
        ("ptPixelLocationRaw", POINT), ("ptHimetricLocationRaw", POINT),
        ("dwTime", wintypes.DWORD), ("historyCount", wintypes.UINT),
        ("inputState", ctypes.c_int), ("dwKeyStates", wintypes.UINT),
        ("performanceCount", ctypes.c_ulonglong), ("buttonChangeType", ctypes.c_int),
    ]


class PEN_INPUT(ctypes.Structure):
    _fields_ = [
        ("pointerInfo", POINTER_INFO), ("penMask", wintypes.UINT),
        ("pressure", wintypes.UINT), ("rotation", wintypes.UINT),
        ("tiltX", ctypes.c_int), ("tiltY", ctypes.c_int),
        ("penFlags", wintypes.UINT),
    ]


class _Union(ctypes.Union):
    _fields_ = [("penInfo", PEN_INPUT)]


class POINTER_TYPE_INFO(ctypes.Structure):
    _fields_ = [("type", ctypes.c_int), ("u", _Union)]


u.CreateSyntheticPointerDevice.argtypes = [ctypes.c_int, wintypes.ULONG, ctypes.c_int]
u.CreateSyntheticPointerDevice.restype = wintypes.HANDLE
u.InjectSyntheticPointerInput.argtypes = [wintypes.HANDLE, ctypes.POINTER(POINTER_TYPE_INFO), wintypes.UINT]
u.InjectSyntheticPointerInput.restype = wintypes.BOOL
u.DestroySyntheticPointerDevice.argtypes = [wintypes.HANDLE]


def find_hwnd(pid):
    found = []
    CB = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def visit(h, _):
        p = wintypes.DWORD()
        u.GetWindowThreadProcessId(h, ctypes.byref(p))
        if p.value == pid and u.IsWindowVisible(h):
            n = u.GetWindowTextLengthW(h)
            b = ctypes.create_unicode_buffer(n + 1)
            u.GetWindowTextW(h, b, n + 1)
            cls = ctypes.create_unicode_buffer(256)
            u.GetClassNameW(h, cls, 256)
            found.append((h, b.value, cls.value))
        return True

    u.EnumWindows(CB(visit), 0)
    for h, title, cls in found:
        print(f"  window {h:#x} title={title!r} class={cls!r}")
    return found[0][0] if found else 0


def shot(hwnd, path):
    wr = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(wr))
    subprocess.run([sys.executable, os.path.join(ROOT, "tools", "one_shot.py"),
                    path, str(wr.left), str(wr.top), str(wr.right), str(wr.bottom)],
                   check=False, capture_output=True)


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(0.8)
    shutil.rmtree(TMPLIB, ignore_errors=True)
    os.makedirs(TMPLIB, exist_ok=True)
    try:
        open(LOG, "w").close()
    except OSError:
        pass

    env = os.environ.copy()
    env["FOCUSNOTE_LIBRARY"] = TMPLIB
    env["FOCUSNOTE_PROBE_TOOL"] = TOOL
    env["DOTNET_ROOT"] = os.path.join(os.path.expanduser("~"), "dotnet")
    env["PATH"] = env["DOTNET_ROOT"] + os.pathsep + env.get("PATH", "")
    out = open(os.path.join(os.environ.get("TEMP", "."), "fn-snap-morph.out"), "wb")
    proc = subprocess.Popen([EXE, "--snap-live"], env=env, stdout=out, stderr=out)

    deadline = time.time() + 90
    while time.time() < deadline:
        try:
            text = open(LOG, encoding="utf-8", errors="replace").read()
        except OSError:
            text = ""
        if "SNAP-LIVE ready" in text or "SNAP-LIVE fail" in text:
            break
        time.sleep(0.5)
    if "SNAP-LIVE ready" not in text:
        print("FAIL app not ready")
        proc.kill()
        return 2

    hwnd = find_hwnd(proc.pid)
    if not hwnd:
        print("FAIL no hwnd")
        proc.kill()
        return 2
    u.ShowWindow(hwnd, 9)
    u.SetForegroundWindow(hwnd)
    u.BringWindowToTop(hwnd)
    time.sleep(0.8)
    print(f"foreground={u.GetForegroundWindow():#x} (want {hwnd:#x})")

    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    pt = wintypes.POINT(rc.right // 2, int(rc.bottom * 0.52))
    u.ClientToScreen(hwnd, ctypes.byref(pt))
    x0, y0 = pt.x - 170, pt.y + 70
    x1, y1 = pt.x + 170, pt.y - 70

    device = u.CreateSyntheticPointerDevice(PT_PEN, 1, 1)
    if not device:
        print("FAIL synthetic pen device")
        proc.kill()
        return 4

    info = POINTER_TYPE_INFO()
    info.type = PT_PEN
    p = info.u.penInfo
    p.pointerInfo.pointerType = PT_PEN
    p.pointerInfo.pointerId = 7
    p.pointerInfo.hwndTarget = hwnd
    p.penMask = MASK_PRESSURE
    p.pressure = 512

    sends = [0, 0]
    print(f"hwnd={hwnd:#x} client={rc.right}x{rc.bottom} from=({x0},{y0}) to=({x1},{y1})")

    def send(x, y, flags, change):
        p.pointerInfo.pointerFlags = flags
        p.pointerInfo.buttonChangeType = change
        for fld in ("ptPixelLocation", "ptHimetricLocation",
                    "ptPixelLocationRaw", "ptHimetricLocationRaw"):
            setattr(p.pointerInfo, fld, POINT(int(x), int(y)))
        p.pointerInfo.dwTime = k32.GetTickCount()
        p.pointerInfo.historyCount = 1
        p.pointerInfo.frameId += 1
        ok = u.InjectSyntheticPointerInput(device, ctypes.byref(info), 1)
        sends[0 if ok else 1] += 1
        return ok

    contact = FLAG_INRANGE | FLAG_INCONTACT | FLAG_FIRSTBUTTON | FLAG_PRIMARY
    send(x0, y0, contact | FLAG_DOWN | FLAG_NEW, CHANGE_DOWN)
    time.sleep(0.08)
    steps = 36
    for i in range(1, steps + 1):
        t = i / steps
        wob = 3.0 * math.sin(t * math.pi * 2)
        nx, ny = -(y1 - y0), (x1 - x0)
        nl = math.hypot(nx, ny)
        send(x0 + (x1 - x0) * t + nx / nl * wob,
             y0 + (y1 - y0) * t + ny / nl * wob,
             contact | FLAG_UPDATE, 0)
        time.sleep(0.028)

    print("画完，按住不动 1.3 秒（此时应已变成直线）……")
    time.sleep(1.3)
    shot(hwnd, OUT)
    send(x1, y1, FLAG_INRANGE | FLAG_UP, CHANGE_UP)
    time.sleep(1.2)
    u.DestroySyntheticPointerDevice(device)

    text = open(LOG, encoding="utf-8", errors="replace").read()
    lines = [ln for ln in text.splitlines() if "SNAP" in ln]
    print(f"inject ok={sends[0]} fail={sends[1]}")
    print("---- SNAP 日志 ----")
    for ln in lines[-24:]:
        print(ln)

    hold = any("hold-confirm" in ln for ln in lines)
    live = any("live-overlay" in ln or "force-commit collected" in ln or "selfdraw commit" in ln
               for ln in lines)
    snapped = any("SNAP " in ln and any(k in ln for k in ("Line", "Rect", "Ellipse", "Triangle"))
                  for ln in lines if "SNAP-LIVE" not in ln)
    wait = any("SNAP via wait" in ln for ln in lines)
    print("---- 结论 ----")
    print(f"tool={TOOL} hold={hold} live={live} snapped={snapped} fallback={wait}")
    print("PASS 按住期间就变形" if hold and live else "FAIL 按住期间没变形")
    print("PASS 抬笔没有重复走保底" if not wait else "FAIL 抬笔又走了保底")
    print("shot -> " + OUT)
    proc.kill()
    return 0 if (hold and live and not wait) else 1


if __name__ == "__main__":
    sys.exit(main())
