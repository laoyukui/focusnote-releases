"""生成应用图标 app.ico。

设计：石墨圆角方块（主色 #48535F）+ 白色笔尖。
笔尖在小尺寸下仍能看清，不会被压成糊块。
输出多尺寸 ico（16~256），供 exe、安装包、快捷方式共用。
"""
import os

from PIL import Image, ImageDraw

ACCENT = (98, 86, 232)        # #6256E8 品牌紫（恢复到最初的紫色主色）
ACCENT_DARK = (75, 64, 214)   # #4B40D6 底部微暗，做一点立体感
WHITE = (255, 255, 255)

S = 1024  # 超采样画布


def rounded_mask(size, radius_ratio=0.225):
    m = Image.new("L", (size, size), 0)
    d = ImageDraw.Draw(m)
    r = int(size * radius_ratio)
    d.rounded_rectangle([0, 0, size - 1, size - 1], radius=r, fill=255)
    return m


def draw_icon():
    # 竖向渐变底
    base = Image.new("RGB", (S, S))
    d = ImageDraw.Draw(base)
    for y in range(S):
        t = y / (S - 1)
        d.line([(0, y), (S, y)], fill=(
            round(ACCENT[0] * (1 - t) + ACCENT_DARK[0] * t),
            round(ACCENT[1] * (1 - t) + ACCENT_DARK[1] * t),
            round(ACCENT[2] * (1 - t) + ACCENT_DARK[2] * t),
        ))

    # 白色笔尖：笔杆（右上）+ 笔头三角（左下）
    ink = Image.new("L", (S, S), 0)
    di = ImageDraw.Draw(ink)

    # 笔杆：从 (0.66,0.20) 到 (0.36,0.60) 的斜长方形
    di.polygon([(660, 196), (742, 278), (452, 640), (370, 558)], fill=255)
    # 笔尖三角
    di.polygon([(370, 558), (452, 640), (300, 726)], fill=255)
    # 笔尖中缝：挖一道紫色细缝，做出钢笔尖的样子
    di.line([(352, 604), (404, 654)], fill=0, width=26)
    # 笔杆顶端切平一点，显得是「折断的笔画」
    di.polygon([(660, 196), (742, 278), (700, 320), (618, 238)], fill=0)

    # 用 ink 当遮罩，把白色画进透明的笔尖图层
    canvas = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    canvas.paste(Image.new("RGBA", (S, S), WHITE + (255,)), (0, 0), ink)

    # 叠到紫色圆角底上
    bg = base.convert("RGBA")
    bg.putalpha(rounded_mask(S))
    out = Image.alpha_composite(bg, canvas)
    return out


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    big = draw_icon()

    out_dir = os.path.join(root, "src", "FocusNote", "Assets")
    os.makedirs(out_dir, exist_ok=True)
    ico_path = os.path.join(out_dir, "app.ico")

    sizes = [256, 128, 64, 48, 40, 32, 24, 20, 16]
    big.save(ico_path, format="ICO",
             sizes=[(s, s) for s in sizes])
    print("wrote", ico_path, os.path.getsize(ico_path), "bytes")

    # 顺带留一张 512 的 png 方便预览
    png = os.path.join(root, "发布", "icon-preview.png")
    os.makedirs(os.path.dirname(png), exist_ok=True)
    big.resize((512, 512), Image.LANCZOS).save(png)
    print("wrote", png)

    # 小尺寸预览条，检查 16/24/32 下是否还认得出
    strip = Image.new("RGBA", (16 + 24 + 32 + 48 + 64 + 5 * 12, 64), (240, 240, 244, 255))
    x = 0
    for s in (16, 24, 32, 48, 64):
        im = big.resize((s, s), Image.LANCZOS)
        strip.paste(im, (x, (64 - s) // 2), im)
        x += s + 12
    strip.resize((strip.width * 3, strip.height * 3), Image.NEAREST).save(
        os.path.join(root, "发布", "icon-sizes.png"))
    print("wrote icon-sizes.png")


if __name__ == "__main__":
    main()
