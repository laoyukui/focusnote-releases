# 一次性自检：验证「新建笔记」弹窗里的纸张底色选项
#   1) 弹窗里有 纯白 / 米黄 两项，且默认选中纯白
#   2) 点米黄后纸型小样变色（人工看截图）
#   3) 点创建后落盘的 Tint 就是选的那一项
import ctypes
import json
import os
import subprocess
import sys
import tempfile
import time

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
if os.environ.get("FOCUSNOTE_EXE"):
    EXE = os.environ["FOCUSNOTE_EXE"]

LIB = os.path.join(tempfile.gettempdir(), "fn_newnote_tint")
os.makedirs(LIB, exist_ok=True)
# 清掉上一次的自检库，避免旧笔记混进「Tint 是什么」的判断
for f in os.listdir(LIB):
    p = os.path.join(LIB, f)
    if os.path.isfile(p):
        try:
            os.remove(p)
        except OSError:
            pass

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.2)

env = dict(os.environ, FOCUSNOTE_LIBRARY=LIB)
proc = subprocess.Popen([EXE, "--new-note"], env=env)


def shot(name):
    # 64 位句柄：restype 和 argtypes 必须整套声明，否则按 32 位 int 传参直接溢出
    from ctypes import wintypes
    u.GetDC.restype = wintypes.HDC
    u.GetDC.argtypes = [wintypes.HWND]
    u.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
    g.CreateCompatibleDC.restype = wintypes.HDC
    g.CreateCompatibleDC.argtypes = [wintypes.HDC]
    g.CreateCompatibleBitmap.restype = wintypes.HBITMAP
    g.CreateCompatibleBitmap.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int]
    g.SelectObject.argtypes = [wintypes.HDC, wintypes.HBITMAP]
    g.SelectObject.restype = wintypes.HGDIOBJ
    g.BitBlt.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
                         wintypes.HDC, ctypes.c_int, ctypes.c_int, ctypes.c_ulong]
    g.GetDIBits.argtypes = [wintypes.HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT,
                            ctypes.c_void_p, ctypes.c_void_p, wintypes.UINT]
    g.DeleteObject.argtypes = [wintypes.HGDIOBJ]
    g.DeleteDC.argtypes = [wintypes.HDC]
    u.GetSystemMetrics.argtypes = [ctypes.c_int]

    sw = u.GetSystemMetrics(0)
    sh = u.GetSystemMetrics(1)
    hdc = u.GetDC(0)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, sw, sh)
    g.SelectObject(mem, bmp)
    g.BitBlt(mem, 0, 0, sw, sh, hdc, 0, 0, 0x00CC0020)

    class BMIH(ctypes.Structure):
        _fields_ = [("biSize", ctypes.c_ulong), ("biWidth", ctypes.c_long),
                    ("biHeight", ctypes.c_long), ("biPlanes", ctypes.c_ushort),
                    ("biBitCount", ctypes.c_ushort), ("biCompression", ctypes.c_ulong),
                    ("biSizeImage", ctypes.c_ulong), ("biXPelsPerMeter", ctypes.c_long),
                    ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", ctypes.c_ulong),
                    ("biClrImportant", ctypes.c_ulong)]

    bmi = BMIH(ctypes.sizeof(BMIH), sw, -sh, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(sw * sh * 4)
    g.GetDIBits(mem, bmp, 0, sh, buf, ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (sw, sh), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
    out = os.path.join(ROOT, "tools", name)
    im.save(out)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(0, hdc)
    print("shot -> %s (%dx%d)" % (out, sw, sh))


time.sleep(13)
if proc.poll() is not None:
    print("APP EXITED code=%s" % proc.returncode)
    sys.exit(1)

import uiautomation as auto

win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
print("window exists:", win.Exists(8))

radios, labels = [], []


def walk(node, depth=0):
    if depth > 16:
        return
    for c in node.GetChildren():
        try:
            if c.ControlTypeName == "RadioButtonControl":
                radios.append((c.Name, c.BoundingRectangle))
            elif c.ControlTypeName == "TextControl" and c.Name:
                labels.append(c.Name)
        except Exception:
            pass
        walk(c, depth + 1)


walk(auto.GetRootControl())
print("radios:", [(n, (r.left, r.top, r.right, r.bottom)) for n, r in radios])
print("has 纸张底色 label:", any("纸张底色" in s for s in labels))
shot("_newnote_default.png")

# 默认选中态：UIA 的 SelectionItem 模式里 IsSelected 为 True 的那项
selected = []
for n, r in radios:
    try:
        ctrl = auto.ControlFromPoint((r.left + 10, r.top + 10))
    except Exception:
        ctrl = None
print("default selected guess -> see uia names above")

# 点「米黄」：RadioButton 的 UIA Name 是空的（内容里是图标+文字，不进 Name），
# 只能按位置点 —— 底色那一行（y 比纸型行大）里靠右的那个就是米黄。
max_top = max(r.top for _, r in radios)
bottom_row = [r for n, r in radios if r.top == max_top]
cream_rect = max(bottom_row, key=lambda r: r.right) if bottom_row else None
if cream_rect is not None:
    cx = (cream_rect.left + cream_rect.right) // 2
    cy = (cream_rect.top + cream_rect.bottom) // 2
    ctrl = auto.ControlFromPoint(cx, cy)
    if ctrl is not None:
        ctrl.Click()
    else:
        u.SetCursorPos(cx, cy)
        time.sleep(0.2)
        u.mouse_event(0x0002, 0, 0, 0, 0)
        time.sleep(0.05)
        u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(1.5)
    shot("_newnote_cream.png")
    print("clicked 米黄 at", cx, cy)
else:
    print("NO 米黄 RADIO")

# 点「创建」
create = None


def find_btn(node, depth=0):
    global create
    if depth > 16 or create is not None:
        return
    for c in node.GetChildren():
        try:
            if c.ControlTypeName == "ButtonControl" and (c.Name or "").strip() == "创建并打开":
                create = c
                return
        except Exception:
            pass
        find_btn(c, depth + 1)


find_btn(auto.GetRootControl())
if create is not None:
    create.Click()
    print("clicked 创建")
    time.sleep(6)
else:
    print("NO 创建 BUTTON")

idx = os.path.join(LIB, "index.json")
if os.path.exists(idx):
    data = json.load(open(idx, encoding="utf-8"))
    notes = data if isinstance(data, list) else data.get("Notes", [])
    for n in notes[:5]:
        print("note:", n.get("Title"), "Tint=", n.get("Tint"), "Paper=", n.get("Paper"))
else:
    print("NO index.json in", LIB)

proc.kill()
