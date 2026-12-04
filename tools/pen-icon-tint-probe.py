# -*- coding: utf-8 -*-
"""试验：把紫树立绘图标染成「当前笔色」。

只做离线试验，产出对比图供挑选算法参数；确认后再改成 C# 运行时染色。
"""
import colorsys
import os

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ICON = os.path.join(ROOT, "src", "FocusNote", "Assets", "ToolIcons")
OUT = os.path.join(ROOT, "预览", "笔色图标")
os.makedirs(OUT, exist_ok=True)

PENS = ["calligraphy", "ballpoint", "highlighter", "laser"]
COLORS = [("墨黑", "#1E1B17"), ("朱红", "#C0392B"), ("靛蓝", "#2F5876"),
          ("松绿", "#3F6B4E"), ("琥珀", "#E8A33D")]


def hex2rgb(h):
    h = h.lstrip("#")
    return tuple(int(h[i:i + 2], 16) for i in (0, 2, 4))


def load(name):
    im = Image.open(os.path.join(ICON, name + ".png")).convert("RGBA")
    a = np.asarray(im).astype(np.float64)
    return a  # H,W,4  (straight alpha)


def tint_gray(a, rgb, dark=0.30, span=0.70, gamma=1.2, floor=0.0):
    """灰阶调制：最暗处=目标色，最亮处=白；中间线性过渡。"""
    r, g, b, al = a[..., 0], a[..., 1], a[..., 2], a[..., 3]
    gray = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0
    t = np.clip((gray - dark) / span, 0.0, 1.0) ** gamma
    t = np.clip(t * 0.85 + floor, 0.0, 1.0)
    out = a.copy()
    for i, c in enumerate(rgb):
        out[..., i] = c * (1 - t) + 255 * t
    return out


def tint_hsl(a, rgb):
    """色相替换：hue 换成目标色，保留原图饱和度与明度结构。"""
    r, g, b = a[..., 0] / 255, a[..., 1] / 255, a[..., 2] / 255
    h, s, v = np.zeros_like(r), np.zeros_like(r), np.zeros_like(r)
    mx = np.max(a[..., :3], axis=-1) / 255
    mn = np.min(a[..., :3], axis=-1) / 255
    v = mx
    s = np.where(mx > 0, (mx - mn) / np.maximum(mx, 1e-6), 0)
    delta = np.maximum(mx - mn, 1e-6)
    rc = (mx - r) / delta
    gc = (mx - g) / delta
    bc = (mx - b) / delta
    h = np.where(mx == r, bc - gc, np.where(mx == g, 2.0 + rc - bc, 4.0 + gc - rc))
    h = (h / 6.0) % 1.0

    th, ts, tv = colorsys.rgb_to_hsv(*[c / 255 for c in rgb])
    nh = th if ts > 0.02 else h
    ns = s * (0.55 + ts * 0.9)
    # 目标色越暗，整体压暗，让黑笔看起来真的像黑笔
    gain = 0.55 + tv * 0.75
    nv = np.clip(v * gain, 0, 1)
    out = a.copy()
    for i in range(3):
        out[..., i] = nv * 255
    # 用 numpy 做 HSV→RGB
    i_ = np.floor(nh * 6).astype(int) % 6
    f = nh * 6 - np.floor(nh * 6)
    p = nv * (1 - ns)
    q = nv * (1 - f * ns)
    t_ = nv * (1 - (1 - f) * ns)
    r2 = np.choose(i_, [nv, q, p, p, t_, nv])
    g2 = np.choose(i_, [t_, nv, nv, q, p, p])
    b2 = np.choose(i_, [p, p, t_, nv, nv, q])
    out[..., 0] = r2 * 255
    out[..., 1] = g2 * 255
    out[..., 2] = b2 * 255
    return out


def to_img(a, size=128):
    return Image.fromarray(np.clip(a, 0, 255).astype(np.uint8), "RGBA").resize((size, size), Image.LANCZOS)


def row(algos, cols, cell=110, label_h=26):
    """一张对照表：行=算法，列=颜色，每格 4 支笔横排。"""
    W = len(cols) * cell * len(PENS) // 1
    per_col = cell * len(PENS)
    W = len(cols) * per_col
    H = len(algos) * (cell + label_h) + label_h
    sheet = Image.new("RGB", (W, H), (250, 250, 252))
    d = ImageDraw.Draw(sheet)
    try:
        font = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 16)
    except Exception:
        font = ImageFont.load_default()

    for ci, (cname, chex) in enumerate(cols):
        d.text((ci * per_col + 6, 4), f"{cname} {chex}", fill=(60, 60, 70), font=font)

    for ri, (aname, fn) in enumerate(algos):
        y = label_h + ri * (cell + label_h)
        d.text((4, y + 4), aname, fill=(90, 90, 100), font=font)
        y += label_h
        for ci, (cname, chex) in enumerate(cols):
            rgb = hex2rgb(chex)
            for pi, pen in enumerate(PENS):
                im = to_img(fn(load(pen), rgb), cell)
                sheet.paste(im, (ci * per_col + pi * cell, y), im)
    return sheet


ALGOS = [
    ("A 灰阶调制 d0.30 g1.2", lambda a, c: tint_gray(a, c, 0.30, 0.70, 1.2)),
    ("B 灰阶调制 d0.42 g1.5", lambda a, c: tint_gray(a, c, 0.42, 0.58, 1.5)),
    ("C 色相替换", tint_hsl),
]

if __name__ == "__main__":
    sheet = row(ALGOS, COLORS)
    sheet.save(os.path.join(OUT, "_algo_test.png"))
    print(sheet.size)
