# -*- coding: utf-8 -*-
"""笔色图标：算法定参 + 仿真工具栏预览。

产物（预览/笔色图标/）：
  toolbar_sim.png   浅色 / 深色两条仿真工具栏，默认四笔颜色
  algo_pick.png     两组参数对照
"""
import os

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ICON = os.path.join(ROOT, "src", "FocusNote", "Assets", "ToolIcons")
OUT = os.path.join(ROOT, "预览", "笔色图标")
os.makedirs(OUT, exist_ok=True)

PENS = ["calligraphy", "ballpoint", "highlighter", "laser"]
DEFAULT = {  # 与 _toolColors 默认值一致
    "calligraphy": "#1E1B17",
    "ballpoint": "#1E1B17",
    "highlighter": "#E8A33D",
    "laser": "#E8394B",
}


def hex2rgb(h):
    h = h.lstrip("#")
    return tuple(int(h[i:i + 2], 16) for i in (0, 2, 4))


def icon_ink(rgb, dark_theme):
    """复刻 IconInk：深色主题下把过暗的颜色往白里掺到看得清。"""
    if not dark_theme:
        return rgb
    lum = (0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2]) / 255.0
    if lum >= 0.58:
        return rgb
    k = (0.58 - lum) / (1 - lum)
    return tuple(c + (255 - c) * k for c in rgb)


def tint(a, rgb, dark=0.42, span=0.58, gamma=1.5, ceiling=0.85):
    """灰阶调制：最暗处 = 目标色，最亮处 = 白，中间按 gamma 过渡。"""
    r, g, b = a[..., 0], a[..., 1], a[..., 2]
    gray = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0
    t = np.clip((gray - dark) / span, 0.0, 1.0) ** gamma
    t = np.clip(t * ceiling, 0.0, 1.0)
    out = a.copy()
    for i, c in enumerate(rgb):
        out[..., i] = c * (1 - t) + 255 * t
    return out


def icon(name, hexcolor, dark_theme=False, **kw):
    a = np.asarray(Image.open(os.path.join(ICON, name + ".png")).convert("RGBA")).astype(np.float64)
    rgb = icon_ink(hex2rgb(hexcolor), dark_theme)
    return Image.fromarray(np.clip(tint(a, rgb, **kw), 0, 255).astype(np.uint8), "RGBA")


def bar(dark_theme, colors=None, cell=76, icon_px=60, kw=None):
    """仿真一条工具栏：白/深底 + 圆角按钮 + 图标。"""
    kw = kw or {}
    colors = colors or DEFAULT
    bg = "#1A1E1B" if dark_theme else "#FFFFFF"
    pad = 16
    w = pad * 2 + cell * len(PENS)
    h = cell + pad * 2
    sheet = Image.new("RGB", (w, h), bg)
    d = ImageDraw.Draw(sheet)
    for i, pen in enumerate(PENS):
        x = pad + i * cell
        # 未选中态：透明底；这里只画图标，模拟工具栏最普通的样子
        im = icon(pen, colors[pen], dark_theme, **kw).resize((icon_px, icon_px), Image.LANCZOS)
        sheet.paste(im, (x + (cell - icon_px) // 2, pad + (cell - icon_px) // 2), im)
    return sheet


def stack(rows, gap=10, bgc=(238, 238, 244)):
    w = max(r.width for r in rows)
    h = sum(r.height for r in rows) + gap * (len(rows) + 1)
    sheet = Image.new("RGB", (w + gap * 2, h), bgc)
    y = gap
    for r in rows:
        sheet.paste(r, (gap, y))
        y += r.height + gap
    return sheet


if __name__ == "__main__":
    # 1) 默认四笔颜色，浅色 + 深色
    rows = [bar(False), bar(True)]
    sim = stack(rows)
    sim.save(os.path.join(OUT, "toolbar_sim.png"))

    # 2) 五色 × 两支笔，看极端色（琥珀/松绿）
    demo = ["calligraphy", "highlighter"]
    cols = [("墨黑", "#1E1B17"), ("朱红", "#C0392B"), ("靛蓝", "#2F5876"),
            ("松绿", "#3F6B4E"), ("琥珀", "#E8A33D")]
    cell = 76
    sheet = Image.new("RGB", (cell * len(cols) * len(demo) + 20, cell + 20), "#FFFFFF")
    for ci, (_, hx) in enumerate(cols):
        for pi, pen in enumerate(demo):
            im = icon(pen, hx).resize((60, 60), Image.LANCZOS)
            sheet.paste(im, (10 + (ci * len(demo) + pi) * cell, 10), im)
    sheet.save(os.path.join(OUT, "colors_demo.png"))

    print(sim.size, sheet.size)
