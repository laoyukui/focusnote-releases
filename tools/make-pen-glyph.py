#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把两支手绘笔（毛笔 / 圆珠笔）的线稿描边，转成图标字体里的字形。

为什么不用 XAML 的 Shapes.Path：在工具栏的 RadioButton 里放 Path（不管套不套
Viewbox/Canvas、Stretch 设成什么），进编辑页必定 0xC000027B（Microsoft.UI.Xaml.dll
fail-fast）。FontIcon 走的是另一条渲染路径，实测稳定，而且天然支持 Foreground 变色
和任意 DPI。所以把笔做成字形：
  · 0xE739 书法笔（毛笔，造型来自「封面与书法笔-新版预览.html」的 PEN_OUTLINE）
  · 0xE8D8 圆珠笔（竖直笔身，本文件内定义顶点；原来的 Fluent pen_24 是斜握的，
    用户要求改成竖直方向）

描边 → 填充：SVG 的 stroke 在字体里没有对应概念（字形只能是填充轮廓），
所以用 shapely 把中心线按半个线宽做 buffer，得到"描边后的实心轮廓"，
视觉与 1.75 宽描边一致。

⚠️ 顺序：tools/build-icon-font.py 会从 FluentSystemIcons 重新子集化，
   把 0xE739 / 0xE8D8 冲回原字形。**重跑过 subset 之后必须再跑本脚本**。

用法：python tools/make-pen-glyph.py
"""
import os
import re
import sys

from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont
from shapely.geometry import Polygon

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
HTML = os.path.join(ROOT, "封面与书法笔-新版预览.html")
FONT = os.path.join(ROOT, "src", "FocusNote", "Assets", "Fonts", "FluentIcons.ttf")
OUT_SVG = os.path.join(ROOT, "tools", "_pen_glyph.svg")

CALLI_CP = 0xE739           # 复用已弃用的 ink_stroke_24 槽位
BALL_CP = 0xE8D8            # pen_24 槽位（原为斜握圆珠笔，改竖直）
STROKE = 1.75               # 线宽（24 网格单位），与预览稿的 1.75/1.9 视觉一致
GRID = 24.0                 # 设计稿画布边长
CURVE_STEPS = 24            # 贝塞尔细分密度

# 竖直圆珠笔的剪影（24 网格，y 向下，对称轴 x=12）。自上而下：
#   笔杆（宽 7）→ 锥形收腰 → 笔头（窄，环形后成实心小球）
# 不画笔尾按扣：按扣与笔杆的宽度差在 20px 下不足 1 像素，台阶会被线宽吃掉，
# 只是白添复杂度。用剪影而不是中心线：build_outline() 本来就是把「面」的边界
# 当中心线做 ±线宽/2。
BALLPOINT_PTS = [
    (8.2, 2.4), (15.8, 2.4),                         # 笔杆顶部（宽 7.6，和毛笔的 8 贴近）
    (15.8, 15.0),                                    # 笔杆右侧到底
    (12.8, 20.2), (12.8, 22.3),                      # 锥体右侧 → 笔头右下
    (11.2, 22.3), (11.2, 20.2),                      # 笔头左下 → 锥体左侧
    (8.2, 15.0),                                     # 笔杆左侧回到顶部
]


def read_path():
    src = open(HTML, encoding="utf-8").read()
    m = re.search(r"const PEN_OUTLINE = `<path[^>]*?d=\"(.*?)\"", src, re.S)
    if not m:
        sys.exit("没在预览稿里找到 PEN_OUTLINE")
    return re.sub(r"\s+", " ", m.group(1)).strip()


def parse(d):
    """M / L / C / Z → 折线点列。设计稿里只用这四种命令。"""
    tokens = re.findall(r"[MLCZmlcz]|-?\d*\.?\d+", d)
    pts, cur, i, start = [], None, 0, None
    cmd = None

    def take():
        """读一个数并推进下标。必须每次推进，否则 M/L 的 x,y 会读到同一个数。"""
        nonlocal i
        v = float(tokens[i])
        i += 1
        return v

    while i < len(tokens):
        t = tokens[i]
        if t in "MLCZmlcz":
            cmd = t
            i += 1
            if cmd in "Zz":
                if start is not None:
                    pts.append(start)
                continue
            continue

        if cmd in "Mm":
            x, y = take(), take()
            if cmd == "m" and cur:
                x, y = cur[0] + x, cur[1] + y
            cur = (x, y)
            start = cur
            pts.append(cur)
            cmd = "L" if cmd == "M" else "l"
        elif cmd in "Ll":
            x, y = take(), take()
            if cmd == "l":
                x, y = cur[0] + x, cur[1] + y
            cur = (x, y)
            pts.append(cur)
        elif cmd in "Cc":
            v = [take() for _ in range(6)]
            p1 = (v[0], v[1]) if cmd == "C" else (cur[0] + v[0], cur[1] + v[1])
            p2 = (v[2], v[3]) if cmd == "C" else (cur[0] + v[2], cur[1] + v[3])
            p3 = (v[4], v[5]) if cmd == "C" else (cur[0] + v[4], cur[1] + v[5])
            p0 = cur
            for s in range(1, CURVE_STEPS + 1):
                t2 = s / CURVE_STEPS
                u = 1 - t2
                x = (u ** 3 * p0[0] + 3 * u * u * t2 * p1[0]
                     + 3 * u * t2 * t2 * p2[0] + t2 ** 3 * p3[0])
                y = (u ** 3 * p0[1] + 3 * u * u * t2 * p1[1]
                     + 3 * u * t2 * t2 * p2[1] + t2 ** 3 * p3[1])
                pts.append((x, y))
            cur = p3
        else:
            i += 1
    return pts


def build_outline(pts):
    """描边转填充：取轮廓曲线围成的面，向外扩半个线宽、向内缩半个线宽，两者相减得环形。

    只外扩不做差 => 整支笔变成实心块（踩过，视觉上从「线稿」退化成「实心」）。
    """
    poly = Polygon(pts).buffer(0)
    outer = poly.buffer(STROKE / 2, quad_segs=12, join_style="round")
    inner = poly.buffer(-STROKE / 2, quad_segs=12, join_style="round")
    ring = outer.difference(inner) if not inner.is_empty else outer

    parts = list(ring.geoms) if ring.geom_type == "MultiPolygon" else [ring]
    contours = []
    for part in parts:
        if part.is_empty or part.area < 1e-6:
            continue
        contours.append([tuple(p) for p in part.exterior.coords])
        for hole in part.interiors:
            contours.append([tuple(p) for p in hole.coords])
    return contours


def to_font(poly, upm):
    k = upm / GRID
    return [(x * k, (GRID - y) * k) for x, y in poly]


def svg_preview(contours, path):
    d = " ".join("M" + " L".join("%.2f %.2f" % p for p in c) + " Z" for c in contours)
    svg = (
        '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" width="240" height="240">'
        '<rect width="24" height="24" fill="#F3F3F7"/>'
        '<path d="%s" fill="#48535F" fill-rule="nonzero"/></svg>' % d
    )
    open(path, "w", encoding="utf-8").write(svg)
    return d


def write_glyph(font, cp, contours24):
    """把 24 网格的轮廓写进字体里 cp 对应的字形槽。"""
    upm = font["head"].unitsPerEm
    name = font.getBestCmap().get(cp)
    if not name:
        sys.exit("字体里没有 U+%04X" % cp)

    contours = []
    for c in contours24:
        pts_f = [(round(x), round(y)) for x, y in to_font(c, upm)]
        # 字体坐标取整后相邻点可能重合（零长度线段）。这种点会让 DirectWrite 的光栅化
        # 直接 fail-fast（0xC000027B），必须去掉。顺带把靠得太近的点也合并掉。
        clean = []
        for pt in pts_f:
            if not clean or (pt[0] - clean[-1][0]) ** 2 + (pt[1] - clean[-1][1]) ** 2 >= 4:
                clean.append(pt)
        if len(clean) > 2 and (clean[0][0] - clean[-1][0]) ** 2 + (clean[0][1] - clean[-1][1]) ** 2 < 4:
            clean.pop()
        contours.append(clean)

    pen = TTGlyphPen(None)
    for contour in contours:
        pen.moveTo(contour[0])
        for p in contour[1:]:
            pen.lineTo(p)
        pen.closePath()
    glyph = pen.glyph()

    font["glyf"][name] = glyph
    # bbox 由 TTFont.save 按新轮廓重算（recalcBBoxes 默认开）
    xs = [p[0] for c in contours for p in c]
    ys = [p[1] for c in contours for p in c]
    font["hmtx"][name] = (upm, round(min(xs)))

    print("已替换字形 %s (U+%04X)" % (name, cp))
    print("  %d 条轮廓，共 %d 点" % (len(contours), sum(len(c) for c in contours)))
    print("  bbox: x %d..%d  y %d..%d (upm %d)"
          % (min(xs), max(xs), min(ys), max(ys), upm))
    return contours


def main():
    font = TTFont(FONT)

    # 书法笔（毛笔）：造型来自预览稿的 PEN_OUTLINE
    calli = build_outline(parse(read_path()))
    svg_preview(calli, OUT_SVG)
    write_glyph(font, CALLI_CP, calli)

    # 圆珠笔：竖直剪影
    ball = build_outline(BALLPOINT_PTS)
    svg_preview(ball, os.path.join(ROOT, "tools", "_ballpoint_glyph.svg"))
    write_glyph(font, BALL_CP, ball)

    font.save(FONT)
    print("字体 ->", FONT, os.path.getsize(FONT), "bytes")


if __name__ == "__main__":
    main()
