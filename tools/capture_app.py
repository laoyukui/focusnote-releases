# 一次性：启动 FocusNote（--open-first）→ 等窗口就绪 → 离屏 PrintWindow 截图。
# 关键点（沿用 .workbuddy/capture_offscreen.py 的经验）：
#   DPI aware(2) + 用窗口自己的 GetDC 建兼容位图 + PW_RENDERFULLCONTENT(2)。
# 不抢焦点、不模拟鼠标。整条流程必须在同一次调用里跑完（子进程会随调用结束被回收）。
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes
from PIL import Image

CLONG = ctypes.c_long

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# 两套产物（bin/Release 与 bin/x64/Release）都可能存在，按 FocusNote.dll 的 mtime 取最新，
# 否则截图截的是上一次构建的旧包 —— 改了 UI 却看不到变化，最费时间。
_CANDIDATES = [
    os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
    os.path.join(ROOT, "src", "FocusNote", "bin", "Release",
                 "net9.0-windows10.0.19041.0", "win-x64"),
]
_BEST = max(_CANDIDATES,
            key=lambda d: os.path.getmtime(os.path.join(d, "FocusNote.dll"))
            if os.path.exists(os.path.join(d, "FocusNote.dll")) else 0)
EXE = os.path.join(_BEST, "FocusNote.exe")

# FOCUSNOTE_EXE：直接指向某个 exe（发版后冒烟「发布/焦点笔记/FocusNote.exe」用，
# 因为 bin 目录里的产物可能比发布的旧，拿它截图会误判）。
if os.environ.get("FOCUSNOTE_EXE"):
    EXE = os.environ["FOCUSNOTE_EXE"]
print("exe=" + EXE)

WAIT = float(sys.argv[1]) if len(sys.argv) > 1 else 10.0

# 杀旧实例，避免单例冲突
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"],
               capture_output=True)
time.sleep(1.0)

# 只截首页（不点卡片进编辑页）。核对首页新 UI 用这个。
HOME_ONLY = os.environ.get("FOCUSNOTE_HOME") == "1"

# 截首页并先切到「紧凑列表」视图（0.7.0 双视图）
HOME_LIST = os.environ.get("FOCUSNOTE_HOME_LIST") == "1"
# 通用写法：FOCUSNOTE_VIEW=封面视图 / 列表视图
VIEW_CLICK = os.environ.get("FOCUSNOTE_VIEW") or ("列表视图" if HOME_LIST else "")
# 点开第一行的「更多操作」菜单（核对卡片/列表行共用的 NoteMenu）
MORE_CLICK = os.environ.get("FOCUSNOTE_MORE") == "1"

VIA_CARD = os.environ.get("FOCUSNOTE_VIA_CARD") == "1"
START_HOME = VIA_CARD or HOME_ONLY or bool(VIEW_CLICK) or MORE_CLICK
proc = subprocess.Popen([EXE] if START_HOME else [EXE, "--open-first"])
if START_HOME:
    import uiautomation as auto
    win = auto.WindowControl(searchDepth=1, Name="KG笔记")
    if not win.Exists(8):
        print("NO WINDOW (home)")
        proc.kill()
        sys.exit(2)

if VIEW_CLICK:
    import uiautomation as auto
    target = []

    def find_view(node, depth=0):
        if depth > 10 or target:
            return
        for c in node.GetChildren():
            if c.Name == VIEW_CLICK:
                target.append(c)
                return
            find_view(c, depth + 1)

    find_view(win)
    if not target:
        print("NO VIEW BUTTON " + VIEW_CLICK)
        proc.kill()
        sys.exit(4)
    target[0].Click()
    time.sleep(1.5)

if MORE_CLICK:
    import uiautomation as auto
    hits = []

    def find_more(node, depth=0):
        if depth > 10 or hits:
            return
        for c in node.GetChildren():
            if c.Name == "更多操作":
                hits.append(c)
                return
            find_more(c, depth + 1)

    find_more(win)
    if not hits:
        print("NO MORE BUTTON")
        proc.kill()
        sys.exit(5)
    hits[0].Click()
    time.sleep(1.2)

    # MenuFlyout 是独立的 Popup 窗口，PrintWindow 抓不到它 —— 只能走 UIA 确认菜单真的弹了。
    import uiautomation as auto
    names = []

    def collect_menu(node, depth=0):
        if depth > 14:
            return
        for c in node.GetChildren():
            if c.Name in ("重命名", "更换封面…", "移动到文件夹…", "复制一份", "移到回收站"):
                names.append(c.Name)
            collect_menu(c, depth + 1)

    collect_menu(auto.GetRootControl())
    print("more-menu opened, items=" + repr(names))

if VIA_CARD:
    # --open-first 是条老的不稳定路径（构造期直接进编辑页），偶尔会 0xC000027B。
    # 需要核对真实界面时改走用户路径：启动到首页 → UIA 点第一张卡片进编辑页。
    # 用法：FOCUSNOTE_VIA_CARD=1 python tools/capture_app.py 12
    import uiautomation as auto
    win = auto.WindowControl(searchDepth=1, Name="KG笔记")
    if not win.Exists(8):
        print("NO WINDOW (home)")
        proc.kill()
        sys.exit(2)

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
        sys.exit(3)
    win.SetActive()
    time.sleep(0.5)
    print("card=%r" % found[0].Name)
    found[0].Click()
    time.sleep(7)

time.sleep(WAIT)
if proc.poll() is not None:
    print("APP EXITED code=" + str(proc.returncode))
    sys.exit(1)

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND
hwnd = u.FindWindowW(None, "KG笔记")
if not hwnd:
    print("NO WINDOW")
    sys.exit(2)
print("hwnd=" + str(hwnd))

# ⚠️ 句柄是 64 位，只声明 restype 不够：参数侧的 argtypes 也要声明，
# 否则 ctypes 按 32 位 int 传参，句柄一大就 OverflowError: int too long to convert。
HDC = wintypes.HDC
u.GetDC.argtypes = [wintypes.HWND]
u.GetDC.restype = HDC
u.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
u.GetClientRect.restype = wintypes.BOOL
u.GetDpiForWindow.argtypes = [wintypes.HWND]
u.GetDpiForWindow.restype = wintypes.UINT
u.PrintWindow.argtypes = [wintypes.HWND, HDC, wintypes.UINT]
u.PrintWindow.restype = wintypes.BOOL
u.ReleaseDC.argtypes = [wintypes.HWND, HDC]
u.ReleaseDC.restype = ctypes.c_int
g.CreateCompatibleDC.argtypes = [HDC]
g.CreateCompatibleDC.restype = HDC
g.CreateCompatibleBitmap.argtypes = [HDC, ctypes.c_int, ctypes.c_int]
g.CreateCompatibleBitmap.restype = wintypes.HBITMAP
g.SelectObject.argtypes = [HDC, wintypes.HGDIOBJ]
g.SelectObject.restype = wintypes.HGDIOBJ
g.DeleteObject.argtypes = [wintypes.HGDIOBJ]
g.DeleteObject.restype = wintypes.BOOL
g.DeleteDC.argtypes = [HDC]
g.DeleteDC.restype = wintypes.BOOL

rc = wintypes.RECT()
u.GetClientRect(hwnd, ctypes.byref(rc))
w, h = rc.right, rc.bottom
dpi = u.GetDpiForWindow(hwnd)
scale = dpi / 96.0
print("client=%dx%d dpi=%d scale=%.2f" % (w, h, dpi, scale))

hdc = u.GetDC(hwnd)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, w, h)
g.SelectObject(mem, bmp)
ok = u.PrintWindow(hwnd, mem, 2)


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", CLONG),
                ("biHeight", CLONG), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", CLONG),
                ("biYPelsPerMeter", CLONG), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(w * h * 4)
g.GetDIBits.argtypes = [HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT,
                        ctypes.c_void_p, ctypes.POINTER(BMIH), wintypes.UINT]
g.GetDIBits.restype = ctypes.c_int
g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")

full = os.path.join(ROOT, "tools", "_app_full.png")
im.save(full)
# 工具栏：标签栏 40 DIP 高，工具栏 56 DIP
bar = im.crop((0, int(40 * scale), w, int((40 + 56) * scale)))
bar.save(os.path.join(ROOT, "tools", "_app_bar.png"))
g.DeleteObject(bmp)
g.DeleteDC(mem)
u.ReleaseDC(hwnd, hdc)
print("saved printok=%s %dx%d" % (ok, w, h))
