# 生成商店截图用的 PDF 样本：一页教材、一页讲义。
# 目的只是让首页卡片的「首页缩略图」看起来像真文档（标题 + 正文 + 插图 + 页码）。
# 输出：samples/截图用-九年级物理.pdf、samples/截图用-实验专题.pdf
import os

from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "samples")

W, H = 1240, 1754          # A4 @150dpi
INK = (33, 37, 41)
GREY = (110, 116, 122)
ACCENT = (45, 106, 79)

REG = r"C:\Windows\Fonts\msyh.ttc"
BOLD = r"C:\Windows\Fonts\msyhbd.ttc"


def font(path, size):
    return ImageFont.truetype(path, size)


def page_common(d, title_small):
    """页眉：细线 + 单元名 + 右侧「物理」"""
    d.text((96, 82), title_small, font=font(REG, 26), fill=GREY)
    d.text((W - 168, 82), "物理", font=font(REG, 26), fill=GREY)
    d.line([(96, 128), (W - 96, 128)], fill=(205, 210, 214), width=2)


def para(d, y, lines, size=27, gap=48, color=INK, x=96, width_chars=None):
    f = font(REG, size)
    for line in lines:
        d.text((x, y), line, font=f, fill=color)
        y += gap
    return y


def make_textbook():
    im = Image.new("RGB", (W, H), "white")
    d = ImageDraw.Draw(im)
    page_common(d, "第十六章 · 电磁感应")

    # 节标题
    d.text((96, 176), "第 3 节", font=font(BOLD, 34), fill=ACCENT)
    d.text((96, 226), "电磁感应现象", font=font(BOLD, 58), fill=INK)
    d.line([(96, 316), (96 + 132, 316)], fill=ACCENT, width=5)

    y = 360
    y = para(d, y, [
        "闭合电路的一部分导体在磁场中做切割磁感线运动时，",
        "导体中就产生电流。这种现象叫做电磁感应，产生的电",
        "流叫做感应电流。",
    ])

    # 探究小标题
    d.text((96, y + 24), "探究：感应电流产生的条件", font=font(BOLD, 32), fill=INK)
    y += 84
    y = para(d, y, [
        "① 电路必须是闭合的；",
        "② 导体要切割磁感线；",
        "③ 穿过回路的磁通量发生变化。",
    ], size=26, gap=44, color=(60, 66, 72))

    # 插图：线圈 + 磁铁 + 箭头
    bx, by, bw, bh = 96, y + 40, W - 192, 430
    d.rounded_rectangle([bx, by, bx + bw, by + bh], radius=10,
                        outline=(214, 219, 223), width=2)
    cx, cy = bx + bw // 2, by + bh // 2

    # 线圈（螺线管）
    d.ellipse([cx - 190, cy - 74, cx - 110, cy + 74], outline=(70, 78, 86), width=5)
    d.line([(cx - 150, cy - 74), (cx + 96, cy - 74)], fill=(70, 78, 86), width=5)
    d.line([(cx - 150, cy + 74), (cx + 96, cy + 74)], fill=(70, 78, 86), width=5)
    d.ellipse([cx + 56, cy - 74, cx + 136, cy + 74], outline=(70, 78, 86), width=5)
    # 磁铁
    d.rectangle([cx + 176, cy - 46, cx + 250, cy + 46], outline=(70, 78, 86), width=5)
    d.text((cx + 190, cy - 22), "N", font=font(BOLD, 34), fill=ACCENT)
    # 运动箭头
    d.line([(cx + 300, cy), (cx + 396, cy)], fill=ACCENT, width=6)
    d.polygon([(cx + 396, cy), (cx + 376, cy - 13), (cx + 376, cy + 13)], fill=ACCENT)
    d.text((cx + 300, cy - 52), "v", font=font(BOLD, 30), fill=ACCENT)

    d.text((bx + 20, by + bh - 46), "图 16-3  导体切割磁感线产生感应电流",
           font=font(REG, 23), fill=GREY)

    # 页码
    d.text((W // 2 - 14, H - 92), "32", font=font(REG, 26), fill=GREY)
    p = os.path.join(OUT, "截图用-九年级物理.pdf")
    im.save(p, "PDF", resolution=150)
    print("->", p)


def make_handout():
    im = Image.new("RGB", (W, H), "white")
    d = ImageDraw.Draw(im)
    page_common(d, "中考复习讲义 · 实验专题")

    d.text((96, 176), "实验 7", font=font(BOLD, 32), fill=ACCENT)
    d.text((96, 222), "探究影响浮力大小的因素", font=font(BOLD, 50), fill=INK)

    y = 320
    d.text((96, y), "【实验器材】", font=font(BOLD, 28), fill=INK)
    y = para(d, y + 46, [
        "弹簧测力计、圆柱体、烧杯、水、酒精、细线、刻度尺。",
    ], size=26, gap=44)

    # 表格
    y += 40
    col = [96, 336, 616, 900, W - 96]
    rows = 5
    d.rectangle([col[0], y, col[-1], y + 62 * rows], outline=(150, 158, 166), width=2)
    heads = ["实验次数", "液体", "浸入深度", "测力计示数/N"]
    body = [
        ["1", "水", "部分", "3.6"],
        ["2", "水", "全部", "3.0"],
        ["3", "酒精", "全部", "3.2"],
        ["4", "水", "更深", "3.0"],
    ]
    for i in range(1, rows):
        d.line([(col[0], y + 62 * i), (col[-1], y + 62 * i)], fill=(190, 196, 202), width=2)
    for c in col[1:-1]:
        d.line([(c, y), (c, y + 62 * rows)], fill=(190, 196, 202), width=2)

    # 表头底色
    d.rectangle([col[0] + 2, y + 2, col[-1] - 2, y + 60], fill=(233, 242, 237))
    for i, h in enumerate(heads):
        d.text((col[i] + 16, y + 18), h, font=font(BOLD, 24), fill=INK)
    for r, row in enumerate(body):
        for i, cell in enumerate(row):
            d.text((col[i] + 20, y + 62 * (r + 1) + 18), cell,
                   font=font(REG, 24), fill=(55, 61, 67))

    y += 62 * rows + 54
    d.text((96, y), "【实验结论】", font=font(BOLD, 28), fill=INK)
    y = para(d, y + 46, [
        "物体浸在液体中所受浮力的大小，等于它排开的液体所受的重力，",
        "即 F浮 = G排 = ρ液 g V排。",
    ], size=26, gap=46)

    d.text((W // 2 - 14, H - 92), "7", font=font(REG, 26), fill=GREY)
    p = os.path.join(OUT, "截图用-实验专题.pdf")
    im.save(p, "PDF", resolution=150)
    print("->", p)


if __name__ == "__main__":
    make_textbook()
    make_handout()
