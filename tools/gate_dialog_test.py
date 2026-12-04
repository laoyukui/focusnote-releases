# -*- coding: utf-8 -*-
"""验证只读态拦截（第 2 步）：先展开「新建笔记」分裂按钮的下拉菜单，再触发菜单项。
第 1 步已验证点击只展开菜单、不写日志；这里补点菜单项。
"""
import ctypes
import os
import subprocess
import time
from ctypes import wintypes

import uiautomation as auto
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(
    ROOT, "src", "FocusNote", "bin", "x64", "Release",
    "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe",
)
LIB = os.path.join(os.environ.get("TEMP", "."), "fn-gate-lib")
SHOT = os.path.join(ROOT, "tools", "_gate_dialog.png")
LOG = os.path.join(os.environ.get("LOCALAPPDATA", "."), "FocusNote", "ink.log")

u = ctypes.windll.user32
g = ctypes.windll.gdi32

# 不声明 restype 时 64 位句柄会被当 int 截断，CreateCompatibleDC 会报 OverflowError
u.GetDC.restype = wintypes.HDC
u.GetDC.argtypes = [wintypes.HWND]
g.CreateCompatibleDC.restype = wintypes.HDC
g.CreateCompatibleDC.argtypes = [wintypes.HDC]
g.CreateCompatibleBitmap.restype = wintypes.HBITMAP
g.CreateCompatibleBitmap.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int]
g.SelectObject.restype = wintypes.HGDIOBJ
g.SelectObject.argtypes = [wintypes.HDC, wintypes.HGDIOBJ]
g.BitBlt.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int, ctypes.c_int,
                     ctypes.c_int, wintypes.HDC, ctypes.c_int, ctypes.c_int, wintypes.DWORD]
g.GetDIBits.argtypes = [wintypes.HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT,
                        ctypes.c_void_p, ctypes.c_void_p, wintypes.UINT]
g.DeleteObject.argtypes = [wintypes.HGDIOBJ]
g.DeleteDC.argtypes = [wintypes.HDC]
u.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]


class BMIH(ctypes.Structure):
    _fields_ = [
        ("biSize", wintypes.DWORD), ("biWidth", wintypes.LONG),
        ("biHeight", wintypes.LONG), ("biPlanes", wintypes.WORD),
        ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
        ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", wintypes.LONG),
        ("biYPelsPerMeter", wintypes.LONG), ("biClrUsed", wintypes.DWORD),
        ("biClrImportant", wintypes.DWORD),
    ]


def shot_screen(path):
    w, h = u.GetSystemMetrics(0), u.GetSystemMetrics(1)
    hdc = u.GetDC(0)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, w, h)
    g.SelectObject(mem, bmp)
    g.BitBlt(mem, 0, 0, w, h, hdc, 0, 0, 0x00CC0020)
    bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
    im.save(path)
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(0, hdc)
    print("saved " + path)


def walk_all(win, depth=14):
    for ctrl, d in auto.WalkControl(win, maxDepth=depth):
        try:
            yield ctrl, d, ctrl.ControlTypeName, ctrl.Name
        except Exception:  # noqa: BLE001
            continue


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1)
    os.makedirs(LIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = LIB
    env["FOCUSNOTE_FORCE_LICENSE"] = "expired"
    proc = subprocess.Popen([EXE], env=env)

    win = None
    for _ in range(30):
        time.sleep(1)
        win = auto.WindowControl(searchDepth=1, Name="焦点笔记")
        if win.Exists(0, 0):
            break
    if win is None or not win.Exists(0, 0):
        print("窗口未找到")
        proc.terminate()
        return
    time.sleep(2)

    # 1) 展开分裂按钮
    split = None
    for ctrl, _d, tname, name in walk_all(win):
        if name == "新建笔记" and tname in ("ButtonControl", "SplitButtonControl"):
            split = ctrl
            break
    if split is None:
        print("未找到新建按钮")
        proc.terminate()
        return
    print("type of 新建笔记:", split.ControlTypeName)
    try:
        split.GetInvokePattern().Invoke()
    except Exception as exc:  # noqa: BLE001
        print("expand invoke 失败:", exc)
    time.sleep(1.5)

    # 2) 菜单展开后重新遍历，打印所有可点项
    print("---- 展开后的可点项 ----")
    candidates = []
    for ctrl, d, tname, name in walk_all(win):
        if tname in ("MenuItemControl", "ButtonControl", "ListItemControl") and name:
            print(f"  [{d}] {tname} '{name}'")
            candidates.append((ctrl, tname, name))

    # 3) 优先点 MenuItem，其次点名字恰好是「新建笔记」的项（排除已点过的分裂按钮）
    target = None
    for ctrl, tname, name in candidates:
        if tname == "MenuItemControl" and "新建" in name:
            target = ctrl
            break
    if target is None:
        for ctrl, tname, name in candidates:
            if name == "新建笔记" and ctrl != split:
                target = ctrl
                break
    if target is None:
        print("菜单项未找到")
    else:
        print("点击菜单项:", target.Name)
        try:
            target.GetInvokePattern().Invoke()
        except Exception:  # noqa: BLE001
            try:
                target.Click(simulateMove=False)
            except Exception as exc:  # noqa: BLE001
                print("点击失败:", exc)
        time.sleep(2.5)

    shot_screen(SHOT)
    print("---- 日志 ----")
    if os.path.exists(LOG):
        with open(LOG, encoding="utf-8", errors="ignore") as fh:
            for line in fh:
                if "STORE gate blocked" in line or "STORE forced" in line:
                    print("  " + line.rstrip())
    proc.terminate()
    print("done")


if __name__ == "__main__":
    main()
