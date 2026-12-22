# -*- coding: utf-8 -*-
"""渲染 4 组 × 8 张极简封面，写入 Assets/Covers 并生成 CoverPhotos.g.cs。

用法：python tools/build-cover-photos.py
依赖 Pillow + numpy。设计稿和渲染函数都在这个文件里，改图后重跑即可；
同时会在 design/new-covers-preview/ 下更新预览图和分组大图。
"""
from __future__ import annotations

import math
from pathlib import Path

import numpy as np
from PIL import Image, ImageChops, ImageDraw, ImageFilter, ImageFont


HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
ASSETS_DIR = ROOT / "src" / "FocusNote" / "Assets" / "Covers"
CS_PATH = ROOT / "src" / "FocusNote" / "Services" / "CoverPhotos.g.cs"
PREVIEW_DIR = ROOT / "design" / "new-covers-preview"
W, H = 504, 630
S = 2
PW, PH = W * S, H * S


def rgb(value: str, alpha: int = 255):
    value = value.lstrip("#")
    return (int(value[0:2], 16), int(value[2:4], 16), int(value[4:6], 16), alpha)


def box(x0, y0, x1, y1):
    return [round(x0 * S), round(y0 * S), round(x1 * S), round(y1 * S)]


def layer():
    return Image.new("RGBA", (PW, PH), (0, 0, 0, 0))


def gradient(top: str, bottom: str, diagonal: bool = False):
    c1 = np.array(rgb(top)[:3], dtype=np.float32)
    c2 = np.array(rgb(bottom)[:3], dtype=np.float32)
    y = np.linspace(0.0, 1.0, PH, dtype=np.float32)[:, None]
    x = np.linspace(0.0, 1.0, PW, dtype=np.float32)[None, :]
    t = ((x + y) / 2.0) if diagonal else y
    arr = np.empty((PH, PW, 4), dtype=np.uint8)
    for i in range(3):
        arr[:, :, i] = (c1[i] * (1.0 - t) + c2[i] * t).astype(np.uint8)
    arr[:, :, 3] = 255
    return Image.fromarray(arr, "RGBA")


def circle(d, cx, cy, radius, fill, alpha=255):
    d.ellipse(box(cx - radius, cy - radius, cx + radius, cy + radius), fill=rgb(fill, alpha))


def ellipse_rot(d, cx, cy, rx, ry, angle_deg, fill, alpha=255):
    a = math.radians(angle_deg)
    ca, sa = math.cos(a), math.sin(a)
    pts = []
    for i in range(72):
        t = math.tau * i / 72
        px, py = rx * math.cos(t), ry * math.sin(t)
        pts.append(((cx + px * ca - py * sa) * S, (cy + px * sa + py * ca) * S))
    d.polygon(pts, fill=rgb(fill, alpha))


def rounded(d, x, y, w, h, radius, fill, alpha=255):
    d.rounded_rectangle(box(x, y, x + w, y + h), radius=round(radius * S), fill=rgb(fill, alpha))


def poly(d, points, fill, alpha=255):
    d.polygon([(round(px * S), round(py * S)) for px, py in points], fill=rgb(fill, alpha))


def stroke(d, points, color, width, alpha=255):
    pts = [(round(px * S), round(py * S)) for px, py in points]
    w = max(1, round(width * S))
    if len(pts) >= 2:
        d.line(pts, fill=rgb(color, alpha), width=w, joint="curve")
    r = w / 2.0
    for px, py in (pts[0], pts[-1]):
        d.ellipse([px - r, py - r, px + r, py + r], fill=rgb(color, alpha))


def cubic(p0, p1, p2, p3, n=90):
    pts = []
    for i in range(n):
        t = i / (n - 1)
        u = 1.0 - t
        pts.append((
            u**3 * p0[0] + 3 * u * u * t * p1[0] + 3 * u * t * t * p2[0] + t**3 * p3[0],
            u**3 * p0[1] + 3 * u * u * t * p1[1] + 3 * u * t * t * p2[1] + t**3 * p3[1],
        ))
    return pts


def cubic_at(p0, p1, p2, p3, t):
    u = 1.0 - t
    x = u**3 * p0[0] + 3 * u * u * t * p1[0] + 3 * u * t * t * p2[0] + t**3 * p3[0]
    y = u**3 * p0[1] + 3 * u * u * t * p1[1] + 3 * u * t * t * p2[1] + t**3 * p3[1]
    dx = 3 * u * u * (p1[0] - p0[0]) + 6 * u * t * (p2[0] - p1[0]) + 3 * t * t * (p3[0] - p2[0])
    dy = 3 * u * u * (p1[1] - p0[1]) + 6 * u * t * (p2[1] - p1[1]) + 3 * t * t * (p3[1] - p2[1])
    return x, y, dx, dy


def rotated_with_shadow(base, ov, angle, center, blur=16, offset=(7, 10), alpha=0.24):
    center_px = (round(center[0] * S), round(center[1] * S))
    rot = ov.rotate(angle, resample=Image.Resampling.BICUBIC, center=center_px)
    a = rot.split()[3].filter(ImageFilter.GaussianBlur(blur * S))
    a = a.point(lambda v: int(v * alpha))
    sh = Image.new("RGBA", (PW, PH), (24, 26, 34, 0))
    sh.putalpha(a)
    sh = ImageChops.offset(sh, round(offset[0] * S), round(offset[1] * S))
    base.alpha_composite(sh)
    base.alpha_composite(rot)


def cover_a1():
    base = gradient("#F8F1E6", "#F1E0CE")
    gl = layer()
    circle(ImageDraw.Draw(gl), 342, 214, 145, "#FDF0DC", 110)
    base.alpha_composite(gl)
    ov = layer()
    d = ImageDraw.Draw(ov)
    circle(d, 342, 214, 92, "#F3C18D")
    base.alpha_composite(ov)
    ov = layer()
    d = ImageDraw.Draw(ov)
    d.ellipse(box(140 - 380, 760 - 240, 140 + 380, 760 + 240), fill=rgb("#E6D2BD"))
    d.ellipse(box(420 - 400, 770 - 230, 420 + 400, 770 + 230), fill=rgb("#D5BAA2"))
    base.alpha_composite(ov)
    return base


def cover_a2():
    base = gradient("#F8E9D5", "#EFB58E")
    ov = layer()
    d = ImageDraw.Draw(ov)
    circle(d, 252, 320, 122, "#FCE9CF")
    base.alpha_composite(ov)
    ov = layer()
    d = ImageDraw.Draw(ov)
    d.rectangle(box(0, 410, W, H), fill=rgb("#E3A07E"))
    for y, w in ((452, 180), (492, 120), (532, 70)):
        rounded(d, 252 - w / 2, y, w, 7, 3.5, "#F9DFC8")
    base.alpha_composite(ov)
    return base


def cover_a3():
    base = gradient("#E7F2F4", "#C6DEE2")
    ov = layer()
    d = ImageDraw.Draw(ov)
    circle(d, 132, 150, 48, "#F6EEDC", 200)
    base.alpha_composite(ov)
    bands = [("A3-bg", 348, 18, 240, 0.4, "#B7D4D9"),
             ("A3-mid", 410, 22, 300, 1.8, "#9BC3CA"),
             ("A3-low", 478, 18, 210, 3.2, "#7FAAB4"),
             ("A3-front", 548, 14, 170, 4.7, "#6A98A2")]
    for _, y0, amp, wavelength, phase, color in bands:
        pts = [(x, y0 + amp * math.sin(math.tau * x / wavelength + phase)) for x in range(0, W + 1, 6)]
        poly(d, pts + [(W, H), (0, H)], color)
    base.alpha_composite(ov)
    ov = layer()
    d = ImageDraw.Draw(ov)
    foam = [(x, 348 + 18 * math.sin(math.tau * x / 240 + 0.4)) for x in range(0, W + 1, 6)]
    stroke(d, foam, "#F7FBFA", 3, 170)
    base.alpha_composite(ov)
    return base


def cover_a4():
    base = gradient("#293750", "#121B2D")
    ov = layer()
    d = ImageDraw.Draw(ov)
    for x, y, r, alpha in ((86, 110, 2.4, 210), (168, 216, 1.6, 180), (440, 300, 2.0, 190),
                           (118, 400, 1.4, 160), (398, 82, 2.0, 190), (300, 520, 1.4, 150)):
        circle(d, x, y, r, "#F5EEDC", alpha)
    circle(d, 348, 190, 86, "#F5EDD8")
    circle(d, 388, 164, 86, "#182336", 255)
    base.alpha_composite(ov)
    ov = layer()
    rounded(ImageDraw.Draw(ov), 58, 490, 280, 8, 4, "#AFC0D8", 64)
    base.alpha_composite(ov)
    return base


def cover_a5():
    base = gradient("#EDF3EB", "#DCE7DC")
    ov = layer()
    d = ImageDraw.Draw(ov)
    circle(d, 376, 164, 58, "#F7EBD2")
    poly(d, [(0, 405), (140, 232), (286, 405), (0, 405)], "#C4D3C6")
    poly(d, [(116, 482), (258, 306), (404, 482), (116, 482)], "#A6BDAE")
    poly(d, [(258, 548), (392, 360), (540, 548), (258, 548)], "#89A593")
    base.alpha_composite(ov)
    ov = layer()
    rounded(ImageDraw.Draw(ov), 0, 464, 504, 34, 17, "#F5F8F3", 150)
    base.alpha_composite(ov)
    return base


def cover_a6():
    base = gradient("#F9EBD8", "#EDC89F")
    ov = layer()
    circle(ImageDraw.Draw(ov), 318, 196, 96, "#F7D5AA")
    base.alpha_composite(ov)
    ov = layer()
    d = ImageDraw.Draw(ov)
    for p0, p1, p2, p3, color in (
        ((0, 462), (150, 392), (340, 530), (504, 420), "#E7B989"),
        ((0, 554), (180, 470), (360, 598), (504, 510), "#D9A370"),
        ((0, 610), (190, 548), (360, 642), (504, 580), "#CB9161"),
    ):
        pts = cubic(p0, p1, p2, p3, 80)
        poly(d, pts + [(W, H), (0, H)], color)
    base.alpha_composite(ov)
    return base


def cloud(d, cx, cy, scale, fill, alpha=255):
    rounded(d, cx - 96 * scale, cy + 2 * scale, 192 * scale, 44 * scale, 22 * scale, fill, alpha)
    circle(d, cx - 52 * scale, cy - 6 * scale, 36 * scale, fill, alpha)
    circle(d, cx - 4 * scale, cy - 27 * scale, 50 * scale, fill, alpha)
    circle(d, cx + 51 * scale, cy - 9 * scale, 36 * scale, fill, alpha)


def cover_a7():
    base = gradient("#EEF4F9", "#D4E2EE")
    ov = layer()
    d = ImageDraw.Draw(ov)
    cloud(d, 330, 245, 1.25, "#E5F0F8")
    cloud(d, 178, 438, 0.85, "#EDF5FA")
    base.alpha_composite(ov)
    ov = layer()
    d = ImageDraw.Draw(ov)
    cloud(d, 302, 214, 1.22, "#FBFDFF")
    cloud(d, 150, 396, 0.78, "#FBFDFF")
    base.alpha_composite(ov)
    return base


def cover_a8():
    base = gradient("#EAF4EF", "#CFE4DA")
    ov = layer()
    d = ImageDraw.Draw(ov)
    circle(d, 252, 246, 92, "#F5E6C9")
    base.alpha_composite(ov)
    ov = layer()
    d = ImageDraw.Draw(ov)
    d.ellipse(box(60 - 190, 500 - 80, 60 + 190, 500 + 80), fill=rgb("#A9C9BA"))
    d.rectangle(box(0, 420, W, H), fill=rgb("#B2D2C5"))
    rounded(d, 164, 458, 176, 7, 3.5, "#D8E9DF")
    rounded(d, 191, 492, 122, 6, 3, "#D8E9DF")
    rounded(d, 218, 526, 68, 5, 2.5, "#D8E9DF")
    base.alpha_composite(ov)
    return base


def cover_b1():
    base = Image.new("RGBA", (PW, PH), rgb("#F5F0E6"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    circle(d, 332, 230, 132, "#2D4A5E")
    d.pieslice(box(-40, 360, 260, 660), 180, 360, fill=rgb("#D7785C"))
    circle(d, 332, 230, 51, "#F5F0E6")
    base.alpha_composite(ov)
    return base


def cover_b2():
    base = Image.new("RGBA", (PW, PH), rgb("#F2E8DF"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    for w, h, color in ((266, 430, "#DD8B6B"), (182, 320, "#F0B98F"), (100, 210, "#F8DEC0")):
        base_y = 566
        top = base_y - h
        r = w / 2
        d.ellipse(box(252 - r, top, 252 + r, top + w), fill=rgb(color))
        d.rectangle(box(252 - r, top + r, 252 + r, base_y), fill=rgb(color))
    base.alpha_composite(ov)
    return base


def cover_b3():
    base = Image.new("RGBA", (PW, PH), rgb("#F6F1E8"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    d.rectangle(box(124, 158, 388, 422), fill=rgb("#2D4A5E"))
    circle(d, 252, 318, 142, "#D7785C")
    circle(d, 252, 318, 56, "#F6F1E8")
    base.alpha_composite(ov)
    return base


def cover_b4():
    base = Image.new("RGBA", (PW, PH), rgb("#E9F1F4"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    for offset, width, color in ((-120, 90, "#C7DEE5"), (15, 62, "#2D4A5E"), (130, 110, "#B9D4DD")):
        pts = [(offset, 0), (offset + width, 0), (offset + width - 630, 630), (offset - 630, 630)]
        poly(d, pts, color)
    circle(d, 342, 302, 86, "#F7F3EC")
    circle(d, 342, 302, 30, "#D7785C")
    base.alpha_composite(ov)
    return base


def cover_b5():
    base = Image.new("RGBA", (PW, PH), rgb("#EEF0E8"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    circle(d, 118, 154, 56, "#E5C36B")
    poly(d, [(-30, 500), (142, 242), (332, 500)], "#B7C7B6")
    poly(d, [(162, 582), (334, 294), (520, 582)], "#7E9C8A")
    poly(d, [(296, 582), (398, 382), (508, 582)], "#D7785C")
    base.alpha_composite(ov)
    return base


def cover_b6():
    base = Image.new("RGBA", (PW, PH), rgb("#F4ECEF"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    for r, color in ((172, "#EBC0B4"), (138, "#F4ECEF"), (104, "#2D4A5E"),
                     (70, "#F4ECEF"), (36, "#D9A441")):
        circle(d, 252, 314, r, color)
    base.alpha_composite(ov)
    return base


def cover_b7():
    base = Image.new("RGBA", (PW, PH), rgb("#F6F1E4"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    colors = ["#2D4A5E", "#D7785C", "#D9A441", "#8EA391", "#F6F1E4", "#2D4A5E",
              "#D9A441", "#F6F1E4", "#D7785C"]
    size, gap = 92, 18
    start = (W - (size * 3 + gap * 2)) / 2
    top = (H - (size * 3 + gap * 2)) / 2 - 6
    for i, color in enumerate(colors):
        x = start + (i % 3) * (size + gap)
        y = top + (i // 3) * (size + gap)
        rounded(d, x, y, size, size, 16, color)
    base.alpha_composite(ov)
    return base


def cover_b8():
    base = Image.new("RGBA", (PW, PH), rgb("#F5F0E5"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    d.ellipse(box(300 - 166, 292 - 166, 300 + 166, 292 + 166), outline=rgb("#2D4A5E"), width=round(4 * S))
    circle(d, 176, 442, 30, "#D7785C")
    base.alpha_composite(ov)
    return base


def leaf_on_curve(d, p0, p1, p2, p3, t, side, offset, rx, ry, angle_extra, color):
    x, y, dx, dy = cubic_at(p0, p1, p2, p3, t)
    length = math.hypot(dx, dy) or 1.0
    nx, ny = -dy / length, dx / length
    cx, cy = x + nx * offset * side, y + ny * offset * side
    angle = math.degrees(math.atan2(dy, dx)) + angle_extra * side
    ellipse_rot(d, cx, cy, rx, ry, angle, color)


def cover_c1():
    base = Image.new("RGBA", (PW, PH), rgb("#F7F3E8"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    p0, p1, p2, p3 = (242, 574), (312, 432), (228, 252), (318, 102)
    stroke(d, cubic(p0, p1, p2, p3), "#55705B", 7)
    for i, t in enumerate((0.18, 0.30, 0.42, 0.54, 0.66, 0.77, 0.87, 0.95)):
        side = -1 if i % 2 == 0 else 1
        x, y, dx, dy = cubic_at(p0, p1, p2, p3, t)
        length = math.hypot(dx, dy) or 1.0
        nx, ny = -dy / length, dx / length
        size = 30 - i * 1.6
        circle(d, x + nx * 27 * side, y + ny * 27 * side, size, "#78967D" if i % 2 == 0 else "#92AB96")
    base.alpha_composite(ov)
    return base


def cover_c2():
    base = Image.new("RGBA", (PW, PH), rgb("#EEF4ED"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    p0, p1, p2, p3 = (248, 588), (318, 450), (222, 270), (342, 96)
    stroke(d, cubic(p0, p1, p2, p3), "#56735D", 7)
    for i in range(15):
        t = 0.12 + i * 0.056
        length = 78 - i * 3.1
        for side in (-1, 1):
            leaf_on_curve(d, p0, p1, p2, p3, t, side, length * 0.33, length * 0.48, 11.5,
                          58, "#78967D" if side < 0 else "#91AA95")
    base.alpha_composite(ov)
    return base


def cover_c3():
    base = Image.new("RGBA", (PW, PH), rgb("#F7F2E6"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    cx, cy = 252, 382
    radius = 194
    pts = []
    for i in range(101):
        ang = 205 + (335 - 205) * i / 100
        a = math.radians(ang)
        notch = 1.0 - 0.25 * math.exp(-((ang - 270) / 16) ** 2)
        r = radius * notch
        pts.append((cx + r * math.cos(a), cy + r * math.sin(a)))
    poly(d, [(cx, cy)] + pts, "#B7A36A")
    for ang in (214, 238, 260, 280, 302, 326):
        a = math.radians(ang)
        stroke(d, [(cx, cy), (cx + radius * 0.93 * math.cos(a), cy + radius * 0.93 * math.sin(a))],
               "#D7C99E", 2.2, 200)
    stroke(d, [(cx, cy), (cx - 2, 566)], "#6E775F", 7)
    base.alpha_composite(ov)
    return base


def cover_c4():
    base = Image.new("RGBA", (PW, PH), rgb("#F4F0E7"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    p0, p1, p2, p3 = (122, 552), (206, 420), (300, 278), (384, 126)
    stroke(d, cubic(p0, p1, p2, p3), "#6E7660", 5)
    for i, t in enumerate((0.16, 0.28, 0.40, 0.52, 0.64, 0.75, 0.85, 0.93)):
        for side in (-1, 1):
            leaf_on_curve(d, p0, p1, p2, p3, t + side * 0.015, side, 34,
                          36, 11.5, 62, "#7F9274" if side < 0 else "#9AA98C")
    for t in (0.34, 0.58, 0.80):
        x, y, _, _ = cubic_at(p0, p1, p2, p3, t)
        circle(d, x + 28, y + 10, 8, "#5D6652")
    base.alpha_composite(ov)
    return base


def cover_c5():
    base = Image.new("RGBA", (PW, PH), rgb("#EDF3ED"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    for x, top, color, width in ((166, 96, "#78947C", 13), (250, 78, "#8EA793", 15),
                                 (334, 118, "#A1B6A4", 12)):
        pts = [(x, 592), (x - 6, 380), (x + 4, top)]
        stroke(d, pts, color, width)
        for y in range(180, 560, 112):
            stroke(d, [(x - width / 1.4, y), (x + width / 1.4, y)], "#F1F6F1", 3)
    for cx, cy, ang, rx, ry, color in (
        (112, 236, -38, 52, 13, "#78947C"), (138, 196, -18, 46, 11, "#8EA793"),
        (308, 178, 32, 58, 14, "#8EA793"), (342, 218, 54, 48, 12, "#A1B6A4"),
        (398, 326, 28, 56, 13, "#78947C"), (216, 408, -42, 52, 12, "#8EA793"),
        (88, 420, -24, 46, 11, "#A1B6A4"),
    ):
        ellipse_rot(d, cx, cy, rx, ry, ang, color)
    base.alpha_composite(ov)
    return base


def cover_c6():
    base = Image.new("RGBA", (PW, PH), rgb("#F7ECE6"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    stroke(d, cubic((252, 590), (250, 474), (262, 360), (252, 262)), "#6B8069", 6)
    ellipse_rot(d, 206, 444, 20, 54, -44, "#8EA38C")
    ellipse_rot(d, 300, 492, 18, 48, 42, "#A3B49F")
    circle(d, 252, 226, 26, "#D7A64A")
    for i in range(9):
        ang = i * 40
        a = math.radians(ang)
        cx = 252 + math.cos(a) * 68
        cy = 226 + math.sin(a) * 68
        ellipse_rot(d, cx, cy, 22, 44, ang, "#FFF8EF")
    circle(d, 252, 226, 24, "#D7A64A")
    base.alpha_composite(ov)
    return base


def cover_c7():
    base = Image.new("RGBA", (PW, PH), rgb("#EDF3EE"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    p0, p1, p2, p3 = (104, 522), (208, 434), (298, 344), (404, 288)
    stroke(d, cubic(p0, p1, p2, p3), "#5E7059", 7)
    for t, count, length in ((0.26, 8, 52), (0.48, 9, 50), (0.70, 8, 44), (0.9, 7, 36)):
        x, y, dx, dy = cubic_at(p0, p1, p2, p3, t)
        base_ang = math.degrees(math.atan2(dy, dx))
        for i in range(count):
            ang = math.radians(base_ang - 105 + i * 210 / (count - 1))
            tx = x + math.cos(ang) * length
            ty = y + math.sin(ang) * length
            stroke(d, [(x, y), (tx, ty)], "#5F7D65", 3.5)
    base.alpha_composite(ov)
    return base


def cover_c8():
    base = Image.new("RGBA", (PW, PH), rgb("#F6F3E8"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    stroke(d, cubic((252, 576), (244, 460), (268, 354), (252, 274)), "#5F7B61", 7)
    ellipse_rot(d, 180, 304, 30, 82, -42, "#7F9C7E")
    ellipse_rot(d, 322, 276, 28, 88, 38, "#A2B59D")
    stroke(d, cubic((214, 334), (196, 306), (182, 282), (164, 262)), "#5F7B61", 2.2, 180)
    stroke(d, cubic((292, 326), (310, 300), (326, 272), (346, 250)), "#5F7B61", 2.2, 180)
    base.alpha_composite(ov)
    return base


def paper_canvas(bg, sheet, angle, content, shadow=0.24, offset=(7, 10), blur=18, center=(252, 315)):
    base = Image.new("RGBA", (PW, PH), rgb(bg))
    ov = layer()
    d = ImageDraw.Draw(ov)
    x, y, w, h, radius, fill = sheet
    rounded(d, x, y, w, h, radius, fill)
    content(d, x, y, w, h)
    rotated_with_shadow(base, ov, angle, center, blur=blur, offset=offset, alpha=shadow)
    return base


def cover_d1():
    def content(d, x, y, w, h):
        for gx in range(x + 28, x + w - 18, 28):
            stroke(d, [(gx, y + 22), (gx, y + h - 20)], "#E8E0D2", 1.5)
        for gy in range(y + 28, y + h - 18, 28):
            stroke(d, [(x + 22, gy), (x + w - 18, gy)], "#E8E0D2", 1.5)
        stroke(d, [(x + 56, y + 20), (x + 56, y + h - 20)], "#E7B0A0", 2.2)
    return paper_canvas("#F3EEE2", (88, 100, 328, 430, 10, "#FFFFFF"), -5, content)


def cover_d2():
    def content(d, x, y, w, h):
        for gy in range(y + 82, y + h - 30, 34):
            stroke(d, [(x + 28, gy), (x + w - 26, gy)], "#E4DAC6", 1.8)
        ink = cubic((x + 68, y + 262), (x + 140, y + 212), (x + 188, y + 324),
                    (x + 276, y + 252))
        stroke(d, ink, "#2D4155", 6)
    return paper_canvas("#F5EFE4", (90, 86, 324, 450, 9, "#FFFDF8"), 4, content)


def cover_d3():
    base = Image.new("RGBA", (PW, PH), rgb("#F1EDE5"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    rounded(d, 108, 150, 288, 304, 4, "#F5E2A4")
    rounded(d, 178, 134, 152, 34, 2, "#E7D8BC", 215)
    stroke(d, [(146, 292), (334, 292)], "#D5B66D", 2.2)
    stroke(d, [(146, 338), (292, 338)], "#D5B66D", 2.2)
    rotated_with_shadow(base, ov, 3, (252, 302), blur=15, offset=(7, 9), alpha=0.20)
    return base


def cover_d4():
    base = Image.new("RGBA", (PW, PH), rgb("#EEF2EF"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    poly(d, [(204, 110), (300, 110), (300, 532), (252, 500), (204, 532)], "#C46F5A")
    stroke(d, [(214, 143), (290, 143)], "#E2A28F", 3, 200)
    stroke(d, [(214, 154), (290, 154)], "#E2A28F", 2, 160)
    rotated_with_shadow(base, ov, -4, (252, 320), blur=16, offset=(7, 10), alpha=0.22)
    return base


def cover_d5():
    base = Image.new("RGBA", (PW, PH), rgb("#F4F0E6"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    rounded(d, 88, 100, 330, 432, 10, "#FFFDF8")
    d.rounded_rectangle(box(154, 170, 224, 354), radius=round(35 * S),
                        outline=rgb("#8E9B99"), width=round(9 * S))
    d.rounded_rectangle(box(174, 192, 204, 326), radius=round(15 * S),
                        outline=rgb("#8E9B99"), width=round(7 * S))
    stroke(d, [(189, 170), (189, 154), (204, 140)], "#8E9B99", 7)
    rotated_with_shadow(base, ov, -4, (252, 316), blur=17, offset=(8, 11), alpha=0.24)
    return base


def cover_d6():
    base = Image.new("RGBA", (PW, PH), rgb("#EDF1F0"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    rounded(d, 92, 178, 320, 238, 12, "#FBF8F0")
    poly(d, [(92, 190), (252, 318), (412, 190)], "#F0EADF")
    circle(d, 252, 330, 18, "#D5A13F")
    rotated_with_shadow(base, ov, 3, (252, 300), blur=17, offset=(7, 10), alpha=0.23)
    return base


def cover_d7():
    base = Image.new("RGBA", (PW, PH), rgb("#F3EEE5"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    rounded(d, 140, 136, 224, 296, 6, "#FFFFFF")
    # 齿孔：直接把边缘的 alpha 挖掉，影子也会跟着有缺口。
    for px in range(150, 360, 24):
        for py in (136, 432):
            circle(d, px, py, 8, "#000000", 0)
    for py in range(146, 432, 24):
        for px in (140, 364):
            circle(d, px, py, 8, "#000000", 0)
    d.rectangle(box(166, 162, 338, 406), outline=rgb("#2D4A5E"), width=round(3 * S))
    circle(d, 252, 264, 46, "#E7B45E")
    d.pieslice(box(166, 250, 338, 422), 180, 360, fill=rgb("#8CA895"))
    base.alpha_composite(ov)
    return base


def cover_d8():
    base = Image.new("RGBA", (PW, PH), rgb("#F5F0E5"))
    ov = layer()
    d = ImageDraw.Draw(ov)
    pts = [(90, 92), (344, 92), (414, 162), (414, 538), (90, 538)]
    poly(d, pts, "#FFFDF8")
    poly(d, [(344, 92), (414, 162), (344, 162)], "#EEE6D6")
    stroke(d, [(344, 92), (344, 162), (414, 162)], "#DCD2C0", 2)
    rotated_with_shadow(base, ov, 3, (252, 315), blur=18, offset=(8, 11), alpha=0.24)
    return base


def font(size, bold=False):
    for p in (Path("C:/Windows/Fonts/msyhbd.ttc" if bold else "C:/Windows/Fonts/msyh.ttc"),
              Path("C:/Windows/Fonts/simhei.ttf")):
        if p.exists():
            try:
                return ImageFont.truetype(str(p), size)
            except OSError:
                pass
    return ImageFont.load_default()


def rounded_thumb(img, w, h, radius):
    im = img.convert("RGB").resize((w, h), Image.Resampling.LANCZOS)
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, w, h), radius=radius, fill=255)
    out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    out.paste(im, (0, 0), mask)
    return out


GROUPS = [
    ("A", "晨光", "柔和的日光、山与海", [
        ("晨雾", cover_a1), ("日出", cover_a2), ("潮汐", cover_a3), ("月夜", cover_a4),
        ("山岚", cover_a5), ("沙丘", cover_a6), ("云影", cover_a7), ("湖光", cover_a8),
    ]),
    ("B", "几何", "大面积色块与简单构图", [
        ("圆与弧", cover_b1), ("拱门", cover_b2), ("方与圆", cover_b3), ("斜纹", cover_b4),
        ("峰", cover_b5), ("环", cover_b6), ("方寸", cover_b7), ("留白", cover_b8),
    ]),
    ("C", "绿意", "一枝叶、一朵花", [
        ("尤加利", cover_c1), ("蕨叶", cover_c2), ("银杏", cover_c3), ("橄榄", cover_c4),
        ("竹影", cover_c5), ("野花", cover_c6), ("松枝", cover_c7), ("新芽", cover_c8),
    ]),
    ("D", "纸间", "纸、便签与文具", [
        ("方格纸", cover_d1), ("横线纸", cover_d2), ("便签", cover_d3), ("书签", cover_d4),
        ("回形针", cover_d5), ("信封", cover_d6), ("邮票", cover_d7), ("折角", cover_d8),
    ]),
]


def main():
    assets_dir = ASSETS_DIR
    covers_dir = PREVIEW_DIR / "covers"
    sheets_dir = PREVIEW_DIR / "sheets"
    assets_dir.mkdir(parents=True, exist_ok=True)
    covers_dir.mkdir(parents=True, exist_ok=True)
    sheets_dir.mkdir(parents=True, exist_ok=True)

    expected = {f"{letter}{i}.jpg" for letter, _, _, entries in GROUPS for i in range(1, len(entries) + 1)}
    for old in assets_dir.glob("*.jpg"):
        if old.name not in expected:
            old.unlink()

    rendered = {}
    records = []
    for letter, group_name, tag, entries in GROUPS:
        for i, (name, fn) in enumerate(entries, 1):
            code = f"{letter}{i}"
            img = fn().resize((W, H), Image.Resampling.LANCZOS).convert("RGB")
            img.save(covers_dir / f"{code}.jpg", "JPEG", quality=92, optimize=True, progressive=True)
            img.save(covers_dir / f"{code}.png")
            img.save(assets_dir / f"{code}.jpg", "JPEG", quality=92, optimize=True, progressive=True)
            rendered[code] = img
            avg = img.resize((1, 1), Image.Resampling.BOX).getpixel((0, 0))
            records.append((code, name, "#%02X%02X%02X" % avg))

        cols, tile_w, tile_h = 4, 240, 300
        margin, gap, label_h = 32, 20, 34
        sheet_w = margin * 2 + cols * tile_w + (cols - 1) * gap
        row_h = tile_h + label_h
        sheet_h = 56 + 66 + 2 * row_h + 24 + 32
        sheet = Image.new("RGB", (sheet_w, sheet_h), (247, 245, 241))
        d = ImageDraw.Draw(sheet)
        d.text((margin, 28), f"{letter} · {group_name}", font=font(32, True), fill=(32, 38, 44))
        d.text((margin + 220, 38), tag, font=font(18), fill=(126, 132, 138))
        for i, (name, _) in enumerate(entries):
            code = f"{letter}{i + 1}"
            col, row = i % cols, i // cols
            x = margin + col * (tile_w + gap)
            y = 122 + row * (row_h + 24)
            sheet.paste(rounded_thumb(rendered[code], tile_w, tile_h, 16), (x, y), rounded_thumb(rendered[code], tile_w, tile_h, 16))
            label = f"{letter}{i + 1}  {name}"
            d.text((x + 4, y + tile_h + 8), label, font=font(18), fill=(70, 76, 82))
        sheet.save(sheets_dir / f"{letter}_{group_name}.png")

    # 总览：4 行（每组一行）× 8 列。
    tw, th = 142, 178
    margin_x, margin_y, gap_x, gap_y = 32, 26, 10, 14
    label_w = 128
    sheet_w = margin_x * 2 + label_w + 8 * tw + 7 * gap_x
    sheet_h = margin_y * 2 + 4 * (th + 26) + 3 * gap_y + 50
    overview = Image.new("RGB", (sheet_w, sheet_h), (247, 245, 241))
    d = ImageDraw.Draw(overview)
    d.text((margin_x, 20), "焦点笔记 · 新封面预览", font=font(30, True), fill=(32, 38, 44))
    d.text((margin_x + 330, 30), "4 组 × 8 张 · 4:5", font=font(18), fill=(126, 132, 138))
    for r, (letter, group_name, _, entries) in enumerate(GROUPS):
        y = 78 + r * (th + 26 + gap_y)
        d.text((margin_x, y + th // 2 - 28), letter, font=font(36, True), fill=(98, 86, 232))
        d.text((margin_x, y + th // 2 + 8), group_name, font=font(20), fill=(70, 76, 82))
        for c, (name, _) in enumerate(entries):
            code = f"{letter}{c + 1}"
            x = margin_x + label_w + c * (tw + gap_x)
            thumb = rounded_thumb(rendered[code], tw, th, 10)
            overview.paste(thumb, (x, y), thumb)
            d.text((x + 2, y + th + 6), f"{code}", font=font(14), fill=(120, 126, 132))
    overview.save(sheets_dir / "overview.png")

    lines = [
        "// <auto-generated>",
        "//   由 tools/build-cover-photos.py 生成，请勿手改。",
        "//   改了封面设计就重跑脚本；重命名、调色都不用手抄。",
        "// </auto-generated>",
        "",
        "namespace FocusNote.Services;",
        "",
        "internal static partial class CoverPhotos",
        "{",
        f"    private const int Count = {len(records)};",
        "",
        "    /// <summary>每张封面的平均色，供卡片兜底取同色系。顺序 A1..D8。</summary>",
        "    private static readonly string[] Tints =",
        "    [",
    ]
    lines += [f'        "{tint}",   // {code} · {name}' for code, name, tint in records]
    lines += [
        "    ];",
        "",
        "    /// <summary>32 张封面的中文名，给提示文字和无障碍标签用。</summary>",
        "    private static readonly string[] CoverNames =",
        "    [",
    ]
    lines += [f'        "{name}",   // {code}' for code, name, _ in records]
    lines += ["    ];", "}", ""]
    with open(CS_PATH, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines))

    print("assets ->", assets_dir)
    print("data   ->", CS_PATH)
    print("preview->", PREVIEW_DIR)
    print("done", len(records), "covers")


if __name__ == "__main__":
    main()
