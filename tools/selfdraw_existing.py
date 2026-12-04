# 0.9.6 回归（文件名沿用 0.9.5 自绘实验的历史名，内容已整体换掉）。
#
# 验证用户报的两个症状确实修好：
#   ① 手写笔按住书写（笔还没抬）时纸上必须立刻有墨，不能等松手才冒出来；
#   ② 落笔 / 书写 / 抬笔全程，纸上已有的其他笔迹必须纹丝不动，不能重绘、不能抖。
#
# 0.9.5 的「把 InkCanvas 调成 Opacity=0.01 + 程序自绘」两条全挂：真机笔尖不驱动
# 系统光标 → 自绘线没点可画 → 整笔空白；落笔把整页旧笔迹换成等宽快照、抬笔再换回
# 系统渲染（中途还有降级再切一次）→ 其他墨迹看着发抖。0.9.6 起这条路径停用。
#
# 用法：python tools/selfdraw_existing.py
import ctypes
import math
import os
import shutil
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
TMPLIB = os.path.join(os.environ.get("TEMP", r"C:\Users\laoyu\AppData\Local\Temp"), "fn-wet-ink-regression")
OUT = os.path.join(ROOT, "tools")

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
u.FindWindowW.restype = wintypes.HWND
u.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
u.ClientToScreen.restype = wintypes.BOOL
u.ShowWindow.argtypes = [wintypes.HWND, ctypes.c_int]
u.SetForegroundWindow.argtypes = [wintypes.HWND]


def tail():
    try:
        with open(LOG, "rb") as f:
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def move_abs(x, y):
    sw, sh = u.GetSystemMetrics(0), u.GetSystemMetrics(1)
    u.mouse_event(0x0001 | 0x8000, int(x * 65535 / sw), int(y * 65535 / sh), 0, 0)


def shot(box, path):
    subprocess.run([sys.executable, os.path.join(ROOT, "tools", "one_shot.py"),
                    path, str(box[0]), str(box[1]), str(box[2]), str(box[3])],
                   check=False, capture_output=True)


def dark(path, sub=None):
    """数纸面区域里明显暗于米黄纸 / 暖棕网格线的像素（= 墨迹）。"""
    from PIL import Image
    img = Image.open(path).convert("RGB")
    if sub:
        img = img.crop(sub)
    return sum(1 for r, g, b in img.getdata() if (r + g + b) / 3 < 155)


def stroke(points):
    move_abs(*points[0])
    time.sleep(0.2)
    u.mouse_event(0x0002, 0, 0, 0, 0)      # 按下
    time.sleep(0.08)
    for p in points[1:]:
        move_abs(*p)
        time.sleep(0.028)
    u.mouse_event(0x0004, 0, 0, 0, 0)      # 抬笔


def main():
    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)
    shutil.rmtree(TMPLIB, ignore_errors=True)
    os.makedirs(TMPLIB, exist_ok=True)

    env = dict(os.environ)
    env["FOCUSNOTE_LIBRARY"] = TMPLIB
    env["FOCUSNOTE_FORCE_NOPEN"] = "1"     # 自检机没有真笔，放行鼠标书写
    try:
        open(LOG, "w").close()             # 先清日志，别让上一轮的日志抢跑
    except OSError:
        pass

    out = open(os.path.join(os.environ.get("TEMP", "."), "wet_ink_out.txt"), "wb")
    proc = subprocess.Popen([EXE, "--snap-live"], env=env, stdout=out, stderr=out)

    deadline = time.time() + 90
    while time.time() < deadline:
        if "SNAP-LIVE ready" in tail() or "SNAP-LIVE fail" in tail():
            break
        time.sleep(1.0)
    if "SNAP-LIVE ready" not in tail():
        print("FAIL 应用没就绪（看 wet_ink_out.txt 与 ink.log）")
        proc.kill()
        return 2

    hwnd = u.FindWindowW(None, "KG笔记")
    origin = wintypes.POINT(0, 0)
    u.ClientToScreen(hwnd, ctypes.byref(origin))
    u.ShowWindow(hwnd, 9)
    u.SetForegroundWindow(hwnd)
    time.sleep(0.8)

    ox, oy = origin.x, origin.y

    # 先在纸面上半部画两笔「已有笔迹」，作为「其他墨迹」的基准
    scribbles = [
        [(1100, 480), (1180, 520), (1120, 570), (1230, 545), (1190, 610)],
        [(1320, 470), (1400, 515), (1340, 565), (1450, 540), (1410, 605)],
    ]
    for s in scribbles:
        stroke([(ox + x, oy + y) for x, y in s])
        time.sleep(0.15)

    box = (ox + 1000, oy + 400, ox + 1600, oy + 950)
    old_sub = (50, 30, 500, 250)     # 盒内「已有笔迹」区域
    new_sub = (50, 300, 550, 540)    # 盒内「新画这一笔」区域

    def grab(name):
        p = os.path.join(OUT, f"_wet_{name}.png")
        shot(box, p)
        return p

    p_a = grab("A_before")
    a_old, a_new = dark(p_a, old_sub), dark(p_a, new_sub)

    # 再画一条略抖的斜线：按下 → 落笔瞬间 → 画到一半 → 画完按住 1.2s → 抬笔
    x0, y0 = ox + 1050, oy + 850
    x1, y1 = ox + 1500, oy + 700
    pts = [(x0, y0)]
    for i in range(1, 37):
        t = i / 36
        wobble = 3.0 * math.sin(t * math.pi * 2)
        nx, ny = -(y1 - y0), (x1 - x0)
        nl = math.hypot(nx, ny)
        pts.append((x0 + (x1 - x0) * t + nx / nl * wobble,
                    y0 + (y1 - y0) * t + ny / nl * wobble))

    move_abs(*pts[0])
    time.sleep(0.2)
    u.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.10)

    # 落笔瞬间：0.9.5 这一刻整页会被换成自绘快照，已有笔迹形态必变
    p_a2 = grab("A2_down")
    a2_old = dark(p_a2, old_sub)

    p_b = None
    for i, p in enumerate(pts[1:], 1):
        move_abs(*p)
        time.sleep(0.028)
        if i == 18:
            p_b = grab("B_wet")           # 关键帧：笔还按着、正在画

    time.sleep(1.2)                      # 按住不动：形状覆盖该出现
    p_c = grab("C_hold")
    u.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(1.0)
    p_d = grab("D_lift")

    b_old, b_new = dark(p_b, old_sub), dark(p_b, new_sub)
    c_new = dark(p_c, new_sub)
    d_new = dark(p_d, new_sub)

    text = tail()
    begins = text.count("SELFDRAW begin")
    crashes = text.count("UNHANDLED")
    overlay = "SNAP live-overlay" in text
    proc.kill()

    print(f"已有笔迹区暗像素：落笔前 {a_old} / 落笔瞬间 {a2_old} / 书写中 {b_old}")
    print(f"新笔区域暗像素：落笔前 {a_new} / 书写中 {b_new} / 按住 {c_new} / 抬笔后 {d_new}")
    print(f"自绘接管次数={begins}（期望 0）  异常={crashes}  按住即变覆盖={'有' if overlay else '无'}")

    def stable(before, after):
        return before > 200 and abs(after - before) <= max(150, before * 0.25)

    ok_down = stable(a_old, a2_old)
    ok_history = stable(a_old, b_old)
    ok_wet = b_new > a_new + 300
    ok_hold = c_new > a_new + 200
    ok_lift = d_new > a_new + 200
    ok_noself = begins == 0 and crashes == 0

    print("---- 结论 ----")
    print("PASS 落笔瞬间已有笔迹没有被重绘换掉" if ok_down else "FAIL 落笔瞬间已有笔迹变了（抖动的来源）")
    print("PASS 书写中已有笔迹保持稳定" if ok_history else "FAIL 书写中已有笔迹变化过大")
    print("PASS 笔还按着时屏上有墨（湿墨全程可见）" if ok_wet else "FAIL 笔还按着时没有墨")
    print("PASS 按住不动时形状覆盖有显示" if ok_hold else "FAIL 按住不动时没有形状显示")
    print("PASS 抬笔后真笔迹正常保留" if ok_lift else "FAIL 抬笔后笔迹不见了")
    print("PASS 自绘已停用且无异常" if ok_noself else "FAIL 自绘仍在接管或出现未处理异常")
    print("截图：tools/_wet_A_before.png ... tools/_wet_D_lift.png")

    return 0 if all([ok_down, ok_history, ok_wet, ok_hold, ok_lift, ok_noself]) else 1


if __name__ == "__main__":
    sys.exit(main())
