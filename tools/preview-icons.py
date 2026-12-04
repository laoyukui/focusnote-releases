"""把 工具栏图标-预览v2.html 里的 A/B 两套图标用 PIL 真画出来，逐个核对外形。

为什么要这个：本机的无头浏览器被安全策略挡着，改完图标看不到实际渲染，
而图标坐标全是手写的，很容易画歪。这个脚本自己实现路径采样（M/L/H/V/C/A/Z）
直接出 PNG，不依赖浏览器。

用法：python tools/preview-icons.py
产出：tools/_set_A.png、tools/_set_B.png（6 列 × 3 行看板，含四档尺寸外的放大图）

改图标后先跑它看一眼，再交给用户。
"""
import io
import math
import re

from PIL import Image, ImageDraw, ImageFont

ROOT = r"C:\Users\laoyu\WorkBuddy\焦点笔记"
HTML = ROOT + r"\工具栏图标-预览v2.html"

src = io.open(HTML, encoding="utf-8").read()


def grab(name):
    """从 HTML 里取出 const A = [...]; 这一整段"""
    m = re.search(r"const %s = \[(.*?)\n\];" % name, src, re.S)
    body = m.group(1)
    items = []
    for line in body.split("\n"):
        line = line.strip()
        if not line.startswith("['"):
            continue
        mm = re.match(r"\['([^']+)','(.*)'\],?$", line)
        if mm:
            items.append((mm.group(1), mm.group(2)))
    return items


# ---------------- 路径解析与采样 ----------------

def _bez(p0, p1, p2, p3, t):
    mt = 1 - t
    return (mt ** 3 * p0[0] + 3 * mt ** 2 * t * p1[0] + 3 * mt * t ** 2 * p2[0] + t ** 3 * p3[0],
            mt ** 3 * p0[1] + 3 * mt ** 2 * t * p1[1] + 3 * mt * t ** 2 * p2[1] + t ** 3 * p3[1])


def _arc(p0, rx, ry, rot, large, sweep, p1, steps=28):
    """SVG 椭圆弧 → 折线点（端点参数化）"""
    x0, y0 = p0
    x1, y1 = p1
    if rx == 0 or ry == 0:
        return [p1]
    rx, ry = abs(rx), abs(ry)
    phi = math.radians(rot)
    dx2, dy2 = (x0 - x1) / 2, (y0 - y1) / 2
    cp, sp = math.cos(phi), math.sin(phi)
    x1p = cp * dx2 + sp * dy2
    y1p = -sp * dx2 + cp * dy2
    lam = (x1p ** 2) / (rx ** 2) + (y1p ** 2) / (ry ** 2)
    if lam > 1:
        s = math.sqrt(lam)
        rx, ry = rx * s, ry * s
    num = rx ** 2 * ry ** 2 - rx ** 2 * y1p ** 2 - ry ** 2 * x1p ** 2
    den = rx ** 2 * y1p ** 2 + ry ** 2 * x1p ** 2
    co = math.sqrt(max(0.0, num / den)) if den else 0.0
    if large == sweep:
        co = -co
    cxp = co * rx * y1p / ry
    cyp = -co * ry * x1p / rx
    cx = cp * cxp - sp * cyp + (x0 + x1) / 2
    cy = sp * cxp + cp * cyp + (y0 + y1) / 2

    def ang(ux, uy, vx, vy):
        d = (ux * vx + uy * vy) / (math.hypot(ux, uy) * math.hypot(vx, vy))
        a = math.acos(max(-1, min(1, d)))
        return -a if ux * vy - uy * vx < 0 else a

    th1 = ang(1, 0, (x1p - cxp) / rx, (y1p - cyp) / ry)
    dth = ang((x1p - cxp) / rx, (y1p - cyp) / ry,
              (-x1p - cxp) / rx, (-y1p - cyp) / ry)
    if not sweep and dth > 0:
        dth -= 2 * math.pi
    elif sweep and dth < 0:
        dth += 2 * math.pi
    out = []
    for i in range(1, steps + 1):
        t = th1 + dth * i / steps
        x = cx + rx * math.cos(t) * cp - ry * math.sin(t) * sp
        y = cy + rx * math.cos(t) * sp + ry * math.sin(t) * cp
        out.append((x, y))
    return out


TOK = re.compile(r"[MmLlHhVvCcSsQqAaZz]|-?\d*\.?\d+")


def parse_path(d):
    """返回 [(子路径点列, closed), ...]"""
    toks = TOK.findall(d)
    i = 0
    subs = []
    cur = []
    pos = (0.0, 0.0)
    start = (0.0, 0.0)
    cmd = None
    closed = False

    def num():
        nonlocal i
        v = float(toks[i]); i += 1
        return v

    while i < len(toks):
        t = toks[i]
        if re.match(r"[A-Za-z]", t):
            cmd = t
            i += 1
            if cmd in "Zz":
                if cur:
                    subs.append((cur, True))
                cur = []
                pos = start
                continue
        if cmd is None:
            break
        rel = cmd.islower()
        c = cmd.upper()
        if c == "M":
            x, y = num(), num()
            if rel:
                x, y = pos[0] + x, pos[1] + y
            if cur:
                subs.append((cur, False))
            cur = [(x, y)]
            pos = start = (x, y)
            cmd = "l" if rel else "L"
        elif c == "L":
            x, y = num(), num()
            if rel:
                x, y = pos[0] + x, pos[1] + y
            cur.append((x, y)); pos = (x, y)
        elif c == "H":
            x = num()
            if rel:
                x = pos[0] + x
            cur.append((x, pos[1])); pos = (x, pos[1])
        elif c == "V":
            y = num()
            if rel:
                y = pos[1] + y
            cur.append((pos[0], y)); pos = (pos[0], y)
        elif c == "C":
            x1, y1, x2, y2, x, y = (num() for _ in range(6))
            if rel:
                x1, y1 = pos[0] + x1, pos[1] + y1
                x2, y2 = pos[0] + x2, pos[1] + y2
                x, y = pos[0] + x, pos[1] + y
            for k in range(1, 17):
                cur.append(_bez(pos, (x1, y1), (x2, y2), (x, y), k / 16))
            pos = (x, y)
        elif c == "A":
            rx, ry, rot = num(), num(), num()
            large, sweep = int(num()), int(num())
            x, y = num(), num()
            if rel:
                x, y = pos[0] + x, pos[1] + y
            cur.extend(_arc(pos, rx, ry, rot, large, sweep, (x, y)))
            pos = (x, y)
        else:
            raise ValueError("未支持的命令 " + cmd)
    if cur:
        subs.append((cur, False))
    return subs


# ---------------- 画 ----------------
FG = (46, 54, 65)
BG = (255, 255, 255)
MIC = 4          # 每个 24 网格单位放大到多少像素
SIZE = 24 * MIC


def draw_spec(d, spec, sw, canvas, ox, oy):
    """把一个图标画到 canvas 的 (ox,oy) 起点上"""
    ov = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    dv = ImageDraw.Draw(ov)
    rot = [0.0]

    def sc(pts):
        c, sn = math.cos(math.radians(rot[0])), math.sin(math.radians(rot[0]))
        out = []
        for px, py in pts:
            if rot[0]:
                dx, dy = px - 12, py - 12
                px, py = 12 + dx * c - dy * sn, 12 + dx * sn + dy * c
            out.append((ox + px * MIC, oy + py * MIC))
        return out

    for raw in spec.split("|"):
        seg = raw.strip()
        if not seg:
            continue
        if seg.startswith("T:"):
            rot[0] = float(seg[2:] or 0)
            continue
        if seg.startswith("FC:"):
            cx, cy, r = [float(v) for v in seg[3:].split()]
            cx, cy = sc([(cx, cy)])[0]
            cx, cy = (cx - ox) / MIC, (cy - oy) / MIC
            dv.ellipse([ox + (cx - r) * MIC, oy + (cy - r) * MIC,
                        ox + (cx + r) * MIC, oy + (cy + r) * MIC], fill=FG)
        elif seg.startswith("FR:"):
            x, y, w, h, rr = [float(v) for v in seg[3:].split()]
            dv.rounded_rectangle([ox + x * MIC, oy + y * MIC,
                                  ox + (x + w) * MIC, oy + (y + h) * MIC],
                                 radius=rr * MIC, fill=FG)
        elif seg.startswith("K:C:"):
            cx, cy, r = [float(v) for v in seg[4:].split()]
            dv.ellipse([ox + (cx - r) * MIC, oy + (cy - r) * MIC,
                        ox + (cx + r) * MIC, oy + (cy + r) * MIC],
                       outline=BG, width=round(1.7 * MIC))
        elif seg.startswith("K:R:"):
            x, y, w, h, rr = [float(v) for v in seg[4:].split()]
            dv.rounded_rectangle([ox + x * MIC, oy + y * MIC,
                                  ox + (x + w) * MIC, oy + (y + h) * MIC],
                                 radius=rr * MIC, outline=BG, width=round(1.7 * MIC))
        elif seg.startswith("K:"):
            for pts, closed in parse_path(seg[2:]):
                if len(pts) <= 2 and all(abs(pts[0][0] - q[0]) < .05 and abs(pts[0][1] - q[1]) < .05 for q in pts):
                    c0 = sc([pts[0]])[0]
                    r0 = 1.7 * MIC / 2
                    dv.ellipse([c0[0] - r0, c0[1] - r0, c0[0] + r0, c0[1] + r0], fill=BG)
                    continue
                p = sc(pts)
                if closed:
                    p.append(p[0])
                dv.line(p, fill=BG, width=round(1.7 * MIC), joint="curve")
        elif seg.startswith("C:"):
            cx, cy, r = [float(v) for v in seg[2:].split()]
            dv.ellipse([ox + (cx - r) * MIC, oy + (cy - r) * MIC,
                        ox + (cx + r) * MIC, oy + (cy + r) * MIC],
                       outline=FG, width=round(sw * MIC))
        elif seg.startswith("R:"):
            x, y, w, h, rr = [float(v) for v in seg[2:].split()]
            dv.rounded_rectangle([ox + x * MIC, oy + y * MIC,
                                  ox + (x + w) * MIC, oy + (y + h) * MIC],
                                 radius=rr * MIC, outline=FG, width=round(sw * MIC))
        elif seg.startswith("D:"):
            for pts, closed in parse_path(seg[2:]):
                p = sc(pts)
                if closed:
                    p.append(p[0])
                # 按长度切虚线
                dash, on = 2.7 * MIC, True
                acc, left = 0.0, dash
                cur = [p[0]]
                for k in range(1, len(p)):
                    x0, y0 = p[k - 1]
                    x1, y1 = p[k]
                    seglen = math.hypot(x1 - x0, y1 - y0)
                    t = 0.0
                    while seglen - t > left:
                        t += left
                        px = x0 + (x1 - x0) * t / seglen
                        py = y0 + (y1 - y0) * t / seglen
                        if on:
                            cur.append((px, py))
                            dv.line(cur, fill=FG, width=round(sw * MIC), joint="curve")
                        cur = [(px, py)]
                        on = not on
                        left = dash
                    left -= (seglen - t)
                    if on:
                        cur.append((x1, y1))
        elif seg.startswith("F:"):
            for pts, closed in parse_path(seg[2:]):
                if len(pts) >= 3:
                    dv.polygon(sc(pts), fill=FG)
        else:
            for pts, closed in parse_path(seg):
                p = sc(pts)
                if closed:
                    p.append(p[0])
                dv.line(p, fill=FG, width=round(sw * MIC), joint="curve")

    canvas.alpha_composite(ov, (0, 0))


def sheet(items, sw, title, out):
    cols, cell, pad = 6, 130, 16
    rows = (len(items) + cols - 1) // cols
    head = 54
    W = cols * cell + pad * 2
    H = head + rows * (cell + 26) + 10
    im = Image.new("RGB", (W, H), (250, 251, 252))
    d = ImageDraw.Draw(im)
    try:
        fnt = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 15)
        small = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 13)
    except Exception:
        fnt = small = ImageFont.load_default()
    d.text((pad, 14), title, fill=(40, 47, 56), font=fnt)

    for i, (nm, spec) in enumerate(items):
        r, c = divmod(i, cols)
        x = pad + c * cell
        y = head + r * (cell + 26)
        box = Image.new("RGBA", (SIZE, SIZE), BG + (255,))
        box.paste(Image.new("RGBA", (SIZE, SIZE), (255, 255, 255, 255)), (0, 0))
        draw_spec(None, spec, sw, box, 0, 0)
        big = box.resize((84, 84), Image.LANCZOS)
        im.paste(big, (x + (cell - 84) // 2, y), big)
        tw = d.textlength(nm, font=small)
        d.text((x + (cell - tw) / 2, y + 88), nm, fill=(90, 98, 108), font=small)

    im.save(out)
    print("saved", out, im.size)


A = grab("A")
B = grab("B")
print("A 套图标数:", len(A), " B 套图标数:", len(B))
sheet(A, 2.2, "方案 A · 圆润笔锋（2.2 描边 + 实心块）", ROOT + r"\tools\_set_A.png")
sheet(B, 2.8, "方案 B · 块面饱满（实心剪影 + 刻线）", ROOT + r"\tools\_set_B.png")
