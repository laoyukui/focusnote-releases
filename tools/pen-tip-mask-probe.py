# -*- coding: utf-8 -*-
"""笔尖遮罩：只给笔尖上墨色，笔身保持原来的紫色。

每支笔的参数 = 尖点 + 笔轴方向 + 沿轴长度 + 羽化。
遮罩用「沿笔轴投影距离」算，不按矩形框切——斜放的笔用矩形切会歪。
"""
import importlib.util
import math
import os

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
spec = importlib.util.spec_from_file_location("pip", os.path.join(ROOT, "tools", "pen-icon-preview.py"))
PREV = importlib.util.module_from_spec(spec)
spec.loader.exec_module(PREV)

OUT = os.path.join(ROOT, "预览", "笔色图标")
os.makedirs(OUT, exist_ok=True)

# 尖点(x,y) / 笔轴方向(朝笔身) / 沿轴长度 / 羽化
TIPS = {
    "calligraphy": ((4, 121), (0.62, -0.79), 40, 4),
    "ballpoint":   ((13, 116), (0.60, -0.80), 31, 4),
    "highlighter": ((9, 113),  (0.70, -0.71), 31, 4),
    "laser":       ((15, 108), (0.58, -0.81), 27, 4),
}


def tip_mask(name, w=128, h=128):
    (x0, y0), (dx, dy), length, feather = TIPS[name]
    n = math.hypot(dx, dy)
    dx, dy = dx / n, dy / n
    yy, xx = np.mgrid[0:h, 0:w]
    proj = (xx - x0) * dx + (yy - y0) * dy          # 沿笔轴的距离
    lat = np.abs(-(xx - x0) * dy + (yy - y0) * dx)  # 垂直笔轴的距离（不限制，靠原图 alpha 收）
    a = np.clip((length - proj) / feather, 0, 1)
    return a  # 1 = 笔尖


def tint_tip(a, name, rgb, **kw):
    base = PREV.tint(a, rgb, **kw)
    m = tip_mask(name)[..., None]
    return a * (1 - m) + base * m


def demo(kw, colors=("墨黑 #1E1B17", "朱红 #C0392B", "靛蓝 #2F5876", "松绿 #3F6B4E")):
    cell, ipx, lab = 92, 76, 18
    rows = []
    font = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 13)
    for cname in colors:
        rgb = PREV.hex2rgb(cname.split()[-1])
        for dark in (False, True):
            bg = "#1A1E1B" if dark else "#FFFFFF"
            sh = Image.new("RGB", (lab + cell * 8, cell), bg)
            d = ImageDraw.Draw(sh)
            d.text((2, cell // 2 - 7), cname.split()[0], fill="#999" if dark else "#555", font=font)
            for i, pen in enumerate(PREV.PENS):
                ink = PREV.icon_ink(rgb, dark)
                # 左 4 个：只染笔尖；右 4 个：整体染色（对照）
                a = np.asarray(Image.open(os.path.join(PREV.ICON, pen + ".png")).convert("RGBA")).astype(np.float64)
                im1 = Image.fromarray(np.clip(tint_tip(a, pen, ink, **kw), 0, 255).astype(np.uint8), "RGBA")
                im2 = Image.fromarray(np.clip(PREV.tint(a, ink, **kw), 0, 255).astype(np.uint8), "RGBA")
                for j, im in ((0, im1), (1, im2)):
                    px = lab + (i + j * 4) * cell + (cell - ipx) // 2
                    sh.paste(im.resize((ipx, ipx), Image.LANCZOS), (px, (cell - ipx) // 2),
                             im.resize((ipx, ipx), Image.LANCZOS))
            rows.append(sh)
    W = max(r.width for r in rows)
    H = sum(r.height for r in rows)
    out = Image.new("RGB", (W, H), (232, 232, 238))
    y = 0
    for r in rows:
        out.paste(r, (0, y))
        y += r.height
    return out


if __name__ == "__main__":
    kw = dict(dark=0.72, span=0.26, gamma=1.1, ceiling=1.0)
    img = demo(kw)
    img.save(os.path.join(OUT, "_tip_demo.png"))
    print(img.size)

    # 遮罩本身也看一眼，确认切在笔尖上
    ms = Image.new("RGB", (128 * 4, 128), (255, 255, 255))
    for i, pen in enumerate(PREV.PENS):
        m = (tip_mask(pen) * 255).astype(np.uint8)
        ms.paste(Image.fromarray(np.stack([m] * 3, -1), "RGB"), (i * 128, 0))
    ms.save(os.path.join(OUT, "_tip_masks.png"))
