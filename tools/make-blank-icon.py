# -*- coding: utf-8 -*-
"""生成工具栏「插入空白书写区」图标 Assets/ToolIcons/blank.png。

造型：上下两条纸边（圆角细横条）+ 中间一个竖直双头箭头。
含义就是「把纸从中间撑开一段」，和同一排图标的蓝紫描边 + 浅色渐变填充风格一致。

用 4 倍超采样再 LANCZOS 缩到 128，边缘和 30px 显示时才不糊。
"""
from PIL import Image, ImageDraw

SIZE = 128
SUP = 4
S = SIZE * SUP

STROKE = (86, 96, 196, 255)      # #5660C4 描边（与 shape.png / layer.png 同族）
FILL_TOP = (246, 249, 255, 255)  # 浅蓝白
FILL_BOT = (203, 213, 240, 255)  # 稍深的蓝紫
ARROW = (104, 116, 210, 255)     # #6874D2 箭头（比横条描边略深，30px 下才不糊成一团）
LW = 3 * SUP                     # 描边粗细（4 倍空间）


def gradient_box(size, top, bottom):
    """竖直渐变的小方块，用来给横条当填充。"""
    w, h = size
    img = Image.new("RGBA", (1, h))
    px = img.load()
    for y in range(h):
        t = y / max(1, h - 1)
        px[0, y] = tuple(
            int(top[i] + (bottom[i] - top[i]) * t) for i in range(4)
        )
    return img.resize((w, h), Image.BILINEAR)


def rounded_bar(w, h, radius):
    """圆角横条：渐变填充 + 描边。"""
    layer = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    fill = gradient_box((w, h), FILL_TOP, FILL_BOT)

    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        [0, 0, w - 1, h - 1], radius=radius, fill=255
    )
    layer.paste(fill, (0, 0), mask)

    ImageDraw.Draw(layer).rounded_rectangle(
        [LW // 2, LW // 2, w - 1 - LW // 2, h - 1 - LW // 2],
        radius=max(1, radius - LW // 2),
        outline=STROKE,
        width=LW,
    )
    return layer


def main():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    # ---- 上下两条「纸边」 ----
    bar_h = 16 * SUP
    bar_w = 80 * SUP
    bar_x = (SIZE - 80) // 2 * SUP
    radius = 5 * SUP

    top_bar = rounded_bar(bar_w, bar_h, radius)
    bot_bar = rounded_bar(bar_w, bar_h, radius)

    img.paste(top_bar, (bar_x, 16 * SUP), top_bar)
    img.paste(bot_bar, (bar_x, (SIZE - 16 - 16) * SUP), bot_bar)

    # ---- 中间的双头箭头 ----
    cx = SIZE // 2 * SUP
    shaft_w = 8 * SUP
    shaft_top = 54 * SUP
    shaft_bot = 74 * SUP

    d.rounded_rectangle(
        [cx - shaft_w // 2, shaft_top, cx + shaft_w // 2, shaft_bot],
        radius=shaft_w // 2,
        fill=ARROW,
    )

    head_w = 14 * SUP     # 半个底边宽
    head_h = 16 * SUP

    # 上箭头
    d.polygon(
        [(cx, 40 * SUP), (cx - head_w, 40 * SUP + head_h), (cx + head_w, 40 * SUP + head_h)],
        fill=ARROW,
    )
    # 下箭头
    d.polygon(
        [(cx, 88 * SUP), (cx - head_w, 88 * SUP - head_h), (cx + head_w, 88 * SUP - head_h)],
        fill=ARROW,
    )

    out = img.resize((SIZE, SIZE), Image.LANCZOS)
    out.save("src/FocusNote/Assets/ToolIcons/blank.png")
    print("written", out.size)


if __name__ == "__main__":
    main()
