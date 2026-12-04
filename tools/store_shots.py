# 商店列表截图：客户区精确 16:9（默认 2880x1620 @150% DPI）离屏抓图，再缩到 1920x1080。
#
# 用法：
#   python tools/store_shots.py                 # 出全部
#   python tools/store_shots.py home editor     # 只出指定几张
#   python tools/store_shots.py home --size 1920x1080
#   python tools/store_shots.py home --notes 8
#
# 库落在 %TEMP%\fn06_store，不碰用户真实库（FOCUSNOTE_LIBRARY 顶掉）。
# 用 Release 版 exe：商店里跑的就是 Release，截图要和线上一致。
import ctypes
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import uuid
from ctypes import wintypes

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(tempfile.gettempdir(), "fn06_store")
OUT_DIR = os.path.join(ROOT, "发布", "商店截图")
SAMPLE = os.path.join(ROOT, "samples", "截图用-九年级物理.pdf")
SAMPLE2 = os.path.join(ROOT, "samples", "截图用-实验专题.pdf")

CW, CH = 2880, 1620          # 客户区物理像素（默认）
TARGET = (1920, 1080)        # 商店要求


def find_exe():
    """按修改时间取最新的产物。
    ⚠️ 不能只认一个路径：带 -p:Platform=x64 编译输出到 bin/x64/Release，
    不给 Platform 才是 bin/Release，两个目录会同时存在不同版本的 exe，
    认错就会用上旧 dll —— 表现是新加的自检入口「没反应」。"""
    cands = []
    for cfg in ("Release", "x64/Release", "x64/Debug", "Debug"):
        d = os.path.join(ROOT, "src", "FocusNote", "bin", cfg,
                         "net9.0-windows10.0.19041.0", "win-x64")
        exe, dll = os.path.join(d, "FocusNote.exe"), os.path.join(d, "FocusNote.dll")
        # 以 dll 时间为准：exe 只是启动壳，不随代码重编
        if os.path.exists(exe) and os.path.exists(dll):
            cands.append((os.path.getmtime(dll), exe))
    if not cands:
        return None
    cands.sort(reverse=True)
    return cands[0][1]


EXE = find_exe()


def entry(title, kind=0, **kw):
    now = "2026-10-27T09:00:00"
    e = {
        "Id": uuid.uuid4().hex[:12],
        "Title": title,
        "Kind": kind,
        "PdfFile": None,
        "ThumbFile": None,
        "CoverId": -1,
        "IsExam": False,
        "Folder": "",
        "Tags": [],
        "CreatedAt": now,
        "UpdatedAt": now,
        "PageCount": 1,
        "LastPage": 0,
        "Paper": "grid",
        "PagePapers": None,
        "Trashed": False,
    }
    e.update(kw)
    return e


TITLES = [
    "九年级物理 · 电磁感应",
    "课堂随记 2026-10-26",
    "错题整理 · 力学综合",
    "光的折射 · 作图训练",
    "浮力与压强 复习提纲",
    "电路故障分析笔记",
    "家长会记录",
    "欧姆定律 · 板书",
    "电功率计算专项",
    "实验：测小灯泡电阻",
    "月考讲评 · 初三①班",
    "寒假作业清单",
]


def build_library(limit=None):
    """默认 9 本 + 1 张新建卡 = 10 格；注意卡片是纯色块（0.11.03 起不再用插画封面）。"""
    if os.path.isdir(LIB):
        shutil.rmtree(LIB)
    for d in ("notes", "pdfs", "images", "exampdfs", "thumbs"):
        os.makedirs(os.path.join(LIB, d))

    stamps = ["2026-10-27T08:30:00", "2026-10-26T14:00:00", "2026-10-25T19:20:00",
              "2026-10-24T10:00:00", "2026-10-23T09:15:00", "2026-10-22T20:40:00",
              "2026-10-21T16:30:00", "2026-10-20T11:00:00", "2026-10-19T15:40:00",
              "2026-10-18T09:00:00", "2026-10-17T14:20:00", "2026-10-16T10:10:00"]

    plain = 7 if limit is None else max(2, limit - 2)
    # 封面色显式指定（0 橙黄 / 1 珊瑚红 / 2 海蓝 / 3 翡翠绿 / 4 紫罗兰 / 5 玫红 / 6 阳光黄）。
    # 不指定就是按 Id 哈希随机取，12 张里经常连着四五张同色，截图一片橘。
    tint = [2, 1, 3, 0, 4, 5, 6, 2, 3, 1, 0, 4]
    notes = [entry(t, UpdatedAt=stamps[i % len(stamps)], CoverId=tint[i % len(tint)])
             for i, t in enumerate(TITLES[:plain])]

    # 两本 PDF：缩略图直接显示文档首页，一眼能认出是哪份资料
    for title, stamp, src in (("人教版九年级物理 上册", "2026-10-27T07:50:00", SAMPLE),
                              ("中考物理实验专题讲义", "2026-10-24T15:10:00", SAMPLE2)):
        e = entry(title, kind=1, UpdatedAt=stamp, PageCount=3)
        e["PdfFile"] = "pdfs/%s.pdf" % e["Id"]
        shutil.copy(src, os.path.join(LIB, e["PdfFile"]))
        notes.append(e)

    with open(os.path.join(LIB, "index.json"), "w", encoding="utf-8") as f:
        json.dump(notes, f, ensure_ascii=False, indent=2)
    with open(os.path.join(LIB, "folders.json"), "w", encoding="utf-8") as f:
        json.dump([], f)
    print("library ->", LIB, len(notes), "notes + 1 新建卡 =", len(notes) + 1, "格")


# ---------------- 窗口与抓图 ----------------

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u, g = ctypes.windll.user32, ctypes.windll.gdi32
u.FindWindowW.restype = wintypes.HWND


def find_window(deadline=45):
    end = time.time() + deadline
    while time.time() < end:
        hwnd = u.FindWindowW(None, "焦点笔记")
        if hwnd:
            return hwnd
        time.sleep(0.5)
    return None


def fit_client(hwnd, cw, ch):
    """迭代修正边框，让客户区精确等于 cw x ch。"""
    u.MoveWindow(hwnd, 0, 0, cw, ch, True)
    time.sleep(0.5)
    rc = wintypes.RECT()
    for _ in range(8):
        u.GetClientRect(hwnd, ctypes.byref(rc))
        dw, dh = cw - rc.right, ch - rc.bottom
        if abs(dw) <= 1 and abs(dh) <= 1:
            break
        pr = wintypes.RECT()
        u.GetWindowRect(hwnd, ctypes.byref(pr))
        u.MoveWindow(hwnd, 0, 0, pr.right - pr.left + dw, pr.bottom - pr.top + dh, True)
        time.sleep(0.4)


CLONG = ctypes.c_long


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", CLONG),
                ("biHeight", CLONG), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", CLONG),
                ("biYPelsPerMeter", CLONG), ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


def grab(hwnd):
    rc = wintypes.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rc))
    w, h = rc.right, rc.bottom
    hdc = u.GetDC(hwnd)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, w, h)
    g.SelectObject(mem, bmp)
    ok = u.PrintWindow(hwnd, mem, 2)

    bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")

    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)
    return im, ok, (w, h)


def kill():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)


def click(px, py):
    """按物理像素点击（窗口在 0,0，客户区坐标即屏幕坐标）。"""
    u.SetCursorPos(int(px), int(py))
    time.sleep(0.2)
    u.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.08)
    u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(0.2)


def wheel(px, py, notches):
    """滚轮：正数向上（内容下移），负数向下。"""
    u.SetCursorPos(int(px), int(py))
    time.sleep(0.2)
    for _ in range(abs(notches)):
        u.mouse_event(0x0800, 0, 0, 120 if notches > 0 else -120, 0)
        time.sleep(0.12)
    time.sleep(0.4)


def launch(args, wait_window=45):
    kill()
    time.sleep(1.0)
    env = dict(os.environ, FOCUSNOTE_LIBRARY=LIB, FOCUSNOTE_FORCE_LICENSE="paid")
    subprocess.Popen([EXE] + args, env=env)
    hwnd = find_window(wait_window)
    if not hwnd:
        print("NO WINDOW for", args)
        return None
    u.ShowWindow(hwnd, 9)
    time.sleep(0.5)
    fit_client(hwnd, CW, CH)
    return hwnd


def save(name, im, ok, size):
    out = os.path.join(OUT_DIR, name + ".png")
    if size != TARGET:
        im = im.resize(TARGET, Image.LANCZOS)
    im.save(out)
    print("shot -> %s  %s  源=%dx%d printok=%s" % (out, TARGET, size[0], size[1], ok))


def shoot(name, wait=6.0, args=None, clicks=(), wheels=()):
    hwnd = launch(args or [])
    if not hwnd:
        return False
    time.sleep(wait)
    for cx, cy in clicks:
        click(cx, cy)
        time.sleep(0.8)
    for wx, wy, n in wheels:
        wheel(wx, wy, n)
    time.sleep(0.8)
    im, ok, size = grab(hwnd)
    kill()
    if size[0] < 800:
        print("bad client size", size)
        return False
    save(name, im, ok, size)
    return True


def main():
    global CW, CH
    if not EXE:
        print("missing exe")
        return 2
    print("exe:", EXE)

    argv = sys.argv[1:]
    want, notes, click_script, wheel_script = [], None, [], []
    i = 0
    while i < len(argv):
        if argv[i] == "--size":
            CW, CH = (int(v) for v in argv[i + 1].lower().split("x"))
            i += 2
        elif argv[i] == "--notes":
            notes = int(argv[i + 1])
            i += 2
        elif argv[i] == "--click":
            click_script.append(tuple(int(v) for v in argv[i + 1].split(",")))
            i += 2
        elif argv[i] == "--wheel":
            wheel_script.append(int(argv[i + 1]))
            i += 2
        else:
            want.append(argv[i])
            i += 1
    want = want or ["home", "editor", "pdf", "roll"]

    os.makedirs(OUT_DIR, exist_ok=True)

    # 默认取景：放大到 150% 再滚回页首 —— A4 竖版在 16:9 窗口里 100% 太瘦，
    # 两侧大片灰底；150% 后纸面占屏七成，字也看得清。
    zoom_clicks = click_script or [(2700, 1539), (2700, 1539)]
    zoom_wheels = wheel_script or [40]

    if "home" in want:
        build_library(notes)
        shoot("01-首页", wait=7.5, clicks=click_script)
    if "editor" in want:
        # 12s 定时器 + 打开笔记 + 注入板书，19s 后才是稳定画面
        wheels = [(CW // 2, CH // 2, n) for n in zoom_wheels]
        shoot("02-编辑页书写", wait=21.0, args=["--demo-ink"], clicks=zoom_clicks, wheels=wheels)
    if "pdf" in want:
        # 标题取自文件名，样张原名「截图用-…」不能进商店图，先换个正式名字
        nice = os.path.join(tempfile.gettempdir(), "九年级物理·电磁感应.pdf")
        shutil.copy(SAMPLE, nice)
        wheels = [(CW // 2, CH // 2, n) for n in zoom_wheels]
        shoot("03-PDF阅读", wait=11.0, args=[nice], clicks=zoom_clicks, wheels=wheels)
    if "roll" in want:
        # 右下角「放大」→ 投屏全屏形态，转盘才够大
        roll_clicks = click_script or [(2680, 1530)]
        shoot("04-点名转盘", wait=9.0, args=["--roll-live"], clicks=roll_clicks)
    return 0


if __name__ == "__main__":
    sys.exit(main())
