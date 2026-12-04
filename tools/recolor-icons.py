#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""把应用图标的紫底换成墨绿底（构型不动，只换颜色）。

原理：原图标是「紫色渐变底 + 白色斜笔」。紫色饱和度 S 高（0.6~0.75），
白色饱和度 S 接近 0，所以可以用 S 反推「这个像素有多少比例是底色」，
再按 HSL 只改色相与明度：
    H → 152°（墨绿）
    S → S * 0.585
    L → L * 0.56 ** cov
抗锯齿像素（紫与白之间）cov 居中，会自然过渡成「淡绿→白」，不会留紫边。
白笔 S≈0 → cov≈0 → 原样保留，形状一个像素都不变。

用法：
    python tools/recolor-icons.py            # 直接覆盖 src/FocusNote/Assets
    python tools/recolor-icons.py --check    # 只生成对照图，不写文件
"""
import colorsys
import os
import struct
import sys
import io

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ASSETS = os.path.join(ROOT, "src", "FocusNote", "Assets")

PALETTE = {
    "hue": 152 / 360,   # 墨绿色相
    "sk": 0.585,        # 饱和度系数
    "lk": 0.56,         # 明度系数（cov=1 时）
}


def recolor(im):
    im = im.convert("RGBA")
    w, h = im.size
    px = im.load()
    out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    op = out.load()
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            if a == 0:
                continue
            _, l, s = colorsys.rgb_to_hls(r / 255, g / 255, b / 255)
            cov = max(0.0, min(1.0, (s - 0.08) / 0.37))
            if cov <= 0.002:
                op[x, y] = (r, g, b, a)
                continue
            nr, ng, nb = colorsys.hls_to_rgb(
                PALETTE["hue"], min(1.0, l * (PALETTE["lk"] ** cov)), s * PALETTE["sk"]
            )
            op[x, y] = (round(nr * 255), round(ng * 255), round(nb * 255), a)
    return out


def png_bytes(im):
    buf = io.BytesIO()
    im.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def build_ico(blobs):
    """blobs: [(size, png_bytes), ...]，按尺寸升序。手写 ICO 头以保留每个尺寸的独立渲染。"""
    n = len(blobs)
    header = struct.pack("<HHH", 0, 1, n)
    offset = 6 + 16 * n
    entries = b""
    for size, data in blobs:
        d = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", d, d, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    return header + entries + b"".join(d for _, d in blobs)


def main():
    check = "--check" in sys.argv

    ico_path = os.path.join(ASSETS, "app.ico")
    src = Image.open(ico_path)
    sizes = sorted({s[0] for s in src.ico.sizes()})
    blobs = []
    for s in sizes:
        frame = src.ico.getimage((s, s)).convert("RGBA")
        new = recolor(frame)
        blobs.append((s, png_bytes(new)))
        if check:
            new.save(os.path.join(ASSETS, f"_chk_{s}.png"))
    print(f"app.ico  : {len(sizes)} 个尺寸 -> {sizes}")
    if not check:
        with open(ico_path, "wb") as f:
            f.write(build_ico(blobs))
        print(f"           写回 {os.path.getsize(ico_path)} 字节")

    for name in ["BadgeLogo.png", "LargeTile.png", "Logo.png", "SmallLogo.png",
                 "SplashScreen.png", "StoreLogo.png", "WideLogo.png"]:
        p = os.path.join(ASSETS, name)
        if not os.path.exists(p):
            continue
        im = Image.open(p).convert("RGBA")
        new = recolor(im)
        print(f"{name:16s} {im.size[0]}x{im.size[1]}")
        if not check:
            new.save(p, optimize=True)


if __name__ == "__main__":
    main()
