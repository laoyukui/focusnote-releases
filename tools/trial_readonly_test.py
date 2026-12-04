# 只读态验收：强制授权为 expired，看横幅文案 + 点「新建笔记」是否被拦。
# 不 taskkill 已安装的商店版，按 PID 找窗口。
import ctypes
import os
import shutil
import subprocess
import sys
import time
from ctypes import wintypes

from PIL import Image

ROOT = r"C:\Users\laoyu\WorkBuddy\焦点笔记"
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
TMPLIB = r"C:\Users\laoyu\AppData\Local\Temp\fn-trial-lib"
SHOT_HOME = os.path.join(ROOT, "tools", "_trial_home.png")
SHOT_GATE = os.path.join(ROOT, "tools", "_trial_gate.png")

shutil.rmtree(TMPLIB, ignore_errors=True)
os.makedirs(TMPLIB, exist_ok=True)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = TMPLIB
env["FOCUSNOTE_FORCE_LICENSE"] = os.environ.get("FORCE", "expired")
proc = subprocess.Popen([EXE], env=env)
print("pid=%d force=%s" % (proc.pid, env["FOCUSNOTE_FORCE_LICENSE"]))
time.sleep(13)
if proc.poll() is not None:
    print("EXITED code=%s" % proc.returncode)
    sys.exit(1)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
WNDENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
found = []


def cb(hwnd, lp):
    pid = wintypes.DWORD()
    u.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    if pid.value == proc.pid and u.IsWindowVisible(hwnd):
        found.append(hwnd)
    return True


u.EnumWindows(WNDENUMPROC(cb), 0)
if not found:
    print("NO WINDOW")
    proc.terminate()
    sys.exit(2)
hwnd = found[0]

pt = wintypes.POINT(0, 0)
u.ClientToScreen(hwnd, ctypes.byref(pt))
ox, oy = pt.x, pt.y
rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
W, H = rc.right, rc.bottom
print("client=%dx%d origin=(%d,%d)" % (W, H, ox, oy))

CLONG = ctypes.c_long


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", CLONG),
                ("biHeight", CLONG), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", CLONG),
                ("biYPelsPerMeter", CLONG), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


def shot(path):
    # PrintWindow 拿客户区（ContentDialog 是独立弹层抓不到，所以弹窗靠 ink.log 里的 gate 记录验证）
    hdc = u.GetDC(hwnd)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, W, H)
    g.SelectObject(mem, bmp)
    u.PrintWindow(hwnd, mem, 2)
    bmi = BMIH(ctypes.sizeof(BMIH), W, -H, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(W * H * 4)
    g.GetDIBits(mem, bmp, 0, H, buf, ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (W, H), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
    im.save(path)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)
    print("saved " + path)


# 后台进程抢不到前台，SetForegroundWindow 常被系统拒绝；
# 用「临时置顶」把窗口压到浏览器之上，保证鼠标点击真的落在应用上。
HWND_TOPMOST, HWND_NOTOPMOST = -1, -2
SWP_NOSIZE, SWP_NOMOVE, SWP_SHOWWINDOW = 0x0001, 0x0002, 0x0040
u.SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_SHOWWINDOW)
time.sleep(0.8)
shot(SHOT_HOME)

# 自动定位「新建笔记」按钮：扫它那块浅绿底色 (232,244,238) 的外接矩形，点中心。
# 硬编码坐标会随窗口尺寸失效，扫码更稳。
im = Image.open(SHOT_HOME).convert("RGB")
pxs = im.load()
xs, ys = [], []
for yy in range(0, min(600, H), 2):
    for xx in range(0, min(700, W), 2):
        r, gg, b = pxs[xx, yy]
        if abs(r - 232) <= 4 and abs(gg - 244) <= 4 and abs(b - 238) <= 4:
            xs.append(xx)
            ys.append(yy)
if not xs:
    print("未找到新建按钮，跳过点击")
    proc.terminate()
    sys.exit(3)
cx = (min(xs) + max(xs)) // 2
cy = (min(ys) + max(ys)) // 2
print("button center in shot=(%d,%d)" % (cx, cy))

# PrintWindow 的截图坐标 = 客户区坐标，不需要再偏移
print("button center in client=(%d,%d)" % (cx, cy))

# 先点一下让窗口获得焦点（应用在后台时第一击常被吃掉），再点按钮
time.sleep(0.3)
u.SetCursorPos(ox + cx, oy + cy)
time.sleep(0.2)
u.mouse_event(0x0002, 0, 0, 0, 0)
time.sleep(0.06)
u.mouse_event(0x0004, 0, 0, 0, 0)
time.sleep(1.6)
u.SetCursorPos(ox + cx, oy + cy)
time.sleep(0.2)
u.mouse_event(0x0002, 0, 0, 0, 0)
time.sleep(0.06)
u.mouse_event(0x0004, 0, 0, 0, 0)
time.sleep(2.2)
shot(SHOT_GATE)
u.SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE)
proc.terminate()
