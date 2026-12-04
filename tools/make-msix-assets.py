#!/usr/bin/env python3
# 生成 MSIX 商店包所需的标准尺寸视觉资源（PNG）。
# 源：Assets/app.ico（应用图标）。底色调主题色石墨 #48535F。
# 输出：src/FocusNote/Assets/ 下一组 MSIX 标准文件名。
import os
from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ASSETS = os.path.join(ROOT, "src", "FocusNote", "Assets")
ICO = os.path.join(ASSETS, "app.ico")
PURPLE = (0x62, 0x56, 0xE8, 0xFF)   # #6256E8 品牌紫（恢复最初紫色主色）；变量名沿用历史写法

# (文件名, 宽, 高)
SPECS = [
    ("StoreLogo.png", 50, 50),
    ("Logo.png", 150, 150),          # Square150x150Logo
    ("SmallLogo.png", 44, 44),        # Square44x44Logo
    ("WideLogo.png", 310, 150),       # Wide310x150Logo
    ("LargeTile.png", 310, 310),      # Square310x310Logo
    ("SplashScreen.png", 620, 300),
    ("BadgeLogo.png", 24, 24),
]


def load_largest_ico(path):
    im = Image.open(path)
    frames = []
    try:
        for i in range(getattr(im, "n_frames", 1)):
            im.seek(i)
            f = im.convert("RGBA").copy()
            frames.append(f)
    except Exception:
        frames.append(im.convert("RGBA").copy())
    frames.sort(key=lambda f: f.width * f.height, reverse=True)
    return frames[0]


def center_icon(base, icon, pad_ratio=0.30):
    w, h = base.size
    # 短边决定图标可用区
    avail = int(min(w, h) * (1 - pad_ratio))
    ic = icon.copy()
    ic.thumbnail((avail, avail), Image.LANCZOS)
    x = (w - ic.width) // 2
    y = (h - ic.height) // 2
    base.alpha_composite(ic, (x, y))


def main():
    icon = load_largest_ico(ICO)
    for name, w, h in SPECS:
        base = Image.new("RGBA", (w, h), PURPLE)
        center_icon(base, icon)
        out = os.path.join(ASSETS, name)
        base.save(out, "PNG")
        print("wrote", os.path.relpath(out, ROOT), f"{w}x{h}")


if __name__ == "__main__":
    main()
