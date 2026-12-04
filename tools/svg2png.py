# 轻量 SVG -> PNG 栅格化器（不依赖 cairo）。
# 支持本项目用到的子集：path(M/L/H/V/C/S/Z 绝对+相对)、rect(rx)、circle、
# fill/stroke/stroke-width/stroke-linecap/linejoin、translate+scale transform。
# 4x 超采样抗锯齿。文本 <text> 会被忽略（仅作标签用）。
# 用法：python tools/svg2png.py in.svg out.png [--scale 2]
import re
import sys
import xml.etree.ElementTree as ET
from PIL import Image, ImageDraw

SS = 4  # supersample


def tokenize_path(d):
    # 数字与命令分离
    tokens = re.findall(r"[MmLlHhVvCcSsZzQqTtAa]|-?\d*\.?\d+(?:[eE][-+]?\d+)?", d)
    return tokens


def flatten(d):
    """把 path 的 C/S 展平成折线点列（返回 list[list[(x,y)]]，每个子路径一个 list）。"""
    tokens = tokenize_path(d)
    subs = []
    cur = []
    x = y = 0.0
    sx = sy = 0.0  # subpath start
    prev_c2 = None  # 上一条三次曲线的第二控制点（供 S 反射）
    i = 0

    def num():
        nonlocal i
        v = float(tokens[i]); i += 1
        return v

    def bez2(p0, p1, p2, depth=0):
        # 二次贝塞尔 -> 三次后统一展平
        c1 = (p0[0] + 2.0/3.0*(p1[0]-p0[0]), p0[1] + 2.0/3.0*(p1[1]-p0[1]))
        c2 = (p2[0] + 2.0/3.0*(p1[0]-p2[0]), p2[1] + 2.0/3.0*(p1[1]-p2[1]))
        bez3(p0, c1, c2, p2, depth)

    def bez3(p0, p1, p2, p3, depth=0):
        # 递归细分到足够平
        def flat(a, b, c, dd):
            # 控制多边形长度 vs 弦长
            l1 = ((b[0]-a[0])**2 + (b[1]-a[1])**2) ** 0.5
            l2 = ((c[0]-b[0])**2 + (c[1]-b[1])**2) ** 0.5
            l3 = ((dd[0]-c[0])**2 + (dd[1]-c[1])**2) ** 0.5
            chord = ((dd[0]-a[0])**2 + (dd[1]-a[1])**2) ** 0.5
            return (l1 + l2 + l3) - chord
        if depth > 12 or flat(p0, p1, p2, p3) < 0.4:
            cur.append(p3)
            return
        p01 = ((p0[0]+p1[0])/2, (p0[1]+p1[1])/2)
        p12 = ((p1[0]+p2[0])/2, (p1[1]+p2[1])/2)
        p23 = ((p2[0]+p3[0])/2, (p2[1]+p3[1])/2)
        p012 = ((p01[0]+p12[0])/2, (p01[1]+p12[1])/2)
        p123 = ((p12[0]+p23[0])/2, (p12[1]+p23[1])/2)
        pm = ((p012[0]+p123[0])/2, (p012[1]+p123[1])/2)
        bez3(p0, p01, p012, pm, depth+1)
        bez3(pm, p123, p23, p3, depth+1)

    while i < len(tokens):
        t = tokens[i]; i += 1
        cmd = t.upper()
        rel = t.islower()
        if cmd == "M":
            if len(cur) > 1:
                subs.append(cur)
            x, y = num(), num()
            if rel:
                x += cur_x; y += cur_y  # 不会发生（M 前无点）
            sx, sy = x, y
            cur = [(x, y)]
            prev_c2 = None
            # 隐式后续 L
            while i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                x, y = num(), num()
                cur.append((x, y))
        elif cmd == "L":
            while i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                nx, ny = num(), num()
                if rel:
                    nx += x; ny += y
                x, y = nx, ny
                cur.append((x, y))
            prev_c2 = None
        elif cmd == "H":
            while i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                nx = num()
                if rel:
                    nx += x
                x = nx
                cur.append((x, y))
            prev_c2 = None
        elif cmd == "V":
            while i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                ny = num()
                if rel:
                    ny += y
                y = ny
                cur.append((x, y))
            prev_c2 = None
        elif cmd == "C":
            while i + 5 < len(tokens) + 1 and i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                x1, y1, x2, y2, nx, ny = num(), num(), num(), num(), num(), num()
                if rel:
                    x1 += x; y1 += y; x2 += x; y2 += y; nx += x; ny += y
                bez3((x, y), (x1, y1), (x2, y2), (nx, ny))
                prev_c2 = (x2, y2)
                x, y = nx, ny
        elif cmd == "S":
            while i + 3 < len(tokens) + 1 and i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                x2, y2, nx, ny = num(), num(), num(), num()
                if rel:
                    x2 += x; y2 += y; nx += x; ny += y
                if prev_c2 is None:
                    c1 = (x, y)
                else:
                    c1 = (2*x - prev_c2[0], 2*y - prev_c2[1])
                bez3((x, y), c1, (x2, y2), (nx, ny))
                prev_c2 = (x2, y2)
                x, y = nx, ny
        elif cmd == "Q":
            while i + 3 < len(tokens) + 1 and i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                x1, y1, nx, ny = num(), num(), num(), num()
                if rel:
                    x1 += x; y1 += y; nx += x; ny += y
                bez2((x, y), (x1, y1), (nx, ny))
                prev_c2 = (x1, y1)
                x, y = nx, ny
        elif cmd == "T":
            while i + 1 < len(tokens) + 1 and i < len(tokens) and tokens[i] not in "MmLlHhVvCcSsZzQqTtAa":
                nx, ny = num(), num()
                if rel:
                    nx += x; ny += y
                if prev_c2 is None:
                    c1 = (x, y)
                else:
                    c1 = (2*x - prev_c2[0], 2*y - prev_c2[1])
                bez2((x, y), c1, (nx, ny))
                prev_c2 = c1
                x, y = nx, ny
        elif cmd == "Z":
            cur.append((sx, sy))
            x, y = sx, sy
            prev_c2 = None
            if len(cur) > 1:
                subs.append(cur)
            cur = []
        else:
            raise ValueError("unsupported path command: " + t)
    if len(cur) > 1:
        subs.append(cur)
    return subs


def parse_transform(s):
    tx = ty = 0.0
    sc = 1.0
    for m in re.finditer(r"(translate|scale)\(([^)]*)\)", s):
        kind, args = m.group(1), [float(v) for v in re.split(r"[,\s]+", m.group(2).strip()) if v]
        if kind == "translate":
            tx, ty = args[0], args[1]
        else:
            sc = args[0]
    return tx, ty, sc


def apply_tf(pts, tx, ty, sc):
    return [((px*sc + tx) * SS, (py*sc + ty) * SS) for px, py in pts]


def draw_svg(svg_text, out_path, scale=2):
    root = ET.fromstring(svg_text)
    ns = "{http://www.w3.org/2000/svg}"
    def tag(el):
        return el.tag.replace(ns, "")
    # viewBox
    vb = [float(v) for v in root.get("viewBox", "0 0 100 100").split()]
    w = float(root.get("width", vb[2]))
    h = float(root.get("height", vb[3]))
    img = Image.new("RGB", (int(w * scale * SS), int(h * scale * SS)), (255, 255, 255))
    dr = ImageDraw.Draw(img)

    def color_of(el, attr, default):
        v = el.get(attr, default)
        if v is None or v == "none":
            return None
        if v.startswith("#") and len(v) == 7:
            return tuple(int(v[i+1:i+3], 16) for i in (0, 2, 4))
        return (0, 0, 0)

    for el in root.iter():
        t = tag(el)
        tx, ty, sc = parse_transform(el.get("transform", ""))
        if t == "rect":
            def numattr(el, name, dflt):
                v = el.get(name, dflt)
                try:
                    return float(v)
                except (TypeError, ValueError):
                    return float(dflt)
            x = numattr(el, "x", 0); y = numattr(el, "y", 0)
            rw = numattr(el, "width", 0); rh = numattr(el, "height", 0)
            rx = numattr(el, "rx", 0)
            fill = color_of(el, "fill", None)
            if fill:
                box = [(x+tx)*scale*SS, (y+ty)*scale*SS, (x+rw+tx)*scale*SS, (y+rh+ty)*scale*SS]
                if rx > 0:
                    dr.rounded_rectangle(box, radius=rx*scale*SS, fill=fill)
                else:
                    dr.rectangle(box, fill=fill)
        elif t == "circle":
            cx = float(el.get("cx", 0)); cy = float(el.get("cy", 0))
            r = float(el.get("r", 0))
            fill = color_of(el, "fill", None)
            if fill:
                dr.ellipse([(cx+tx-r)*scale*SS, (cy+ty-r)*scale*SS,
                            (cx+tx+r)*scale*SS, (cy+ty+r)*scale*SS], fill=fill)
        elif t == "path":
            d = el.get("d", "")
            fill = color_of(el, "fill", None)
            stroke = color_of(el, "stroke", None)
            sw = float(el.get("stroke-width", 1))
            for sub in flatten(d):
                pts = apply_tf(sub, tx, ty, sc)
                pts = [(px * scale, py * scale) for px, py in pts]
                if fill:
                    dr.polygon(pts, fill=fill)
                if stroke:
                    wpx = max(1, int(round(sw * SS * scale)))
                    dr.line(pts, fill=stroke, width=wpx, joint="curve")
                    cap = el.get("stroke-linecap", "butt")
                    join = el.get("stroke-linejoin", "miter")
                    if cap == "round":
                        for p in (pts[0], pts[-1]):
                            dr.ellipse([p[0]-wpx/2, p[1]-wpx/2, p[0]+wpx/2, p[1]+wpx/2], fill=stroke)
                    if join == "round":
                        for p in pts[1:-1]:
                            dr.ellipse([p[0]-wpx/2, p[1]-wpx/2, p[0]+wpx/2, p[1]+wpx/2], fill=stroke)
        elif t == "text":
            continue

    img = img.resize((int(w*scale), int(h*scale)), Image.LANCZOS)
    img.save(out_path)
    return out_path


if __name__ == "__main__":
    src, dst = sys.argv[1], sys.argv[2]
    sc = 2
    if "--scale" in sys.argv:
        sc = float(sys.argv[sys.argv.index("--scale")+1])
    with open(src, encoding="utf-8") as f:
        text = f.read()
    # 去掉 BOM
    if text.startswith("\ufeff"):
        text = text[1:]
    print("OK ->", draw_svg(text, dst, sc))
