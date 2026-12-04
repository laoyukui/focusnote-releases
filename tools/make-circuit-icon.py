# -*- coding: utf-8 -*-
"""生成工具栏「电路图」图标 Assets/ToolIcons/circuit.png。

造型：一个方框回路，上边是断开的开关，下边是电池，右边是灯泡。
一眼就能看出是「画电路」用的，和同一排图标的蓝紫描边风格一致。

用 4 倍超采样再 LANCZOS 缩到 128，30px 显示时才不糊。
"""
from PIL import Image, ImageDraw

SIZE = 128
SUP = 4
S = SIZE * SUP

STROKE = (86, 96, 196, 255)   # #5660C4 描边
ACCENT = (104, 116, 210, 255)  # #6874D2 符号，比导线略深
LW = 3 * SUP                   # 描边粗细（4 倍空间）


def line(d, points, fill=STROKE, width=LW):
    d.line([(int(x * SUP), int(y * SUP)) for x, y in points], fill=fill,
           width=width, joint="curve")


def main():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    # 回路导线：左边整条、上边两段（中间留给开关）、下边两段（中间留给电池）
    line(d, [(20, 30), (20, 98)])
    line(d, [(20, 30), (52, 30)])
    line(d, [(68, 30), (108, 30)])
    line(d, [(20, 98), (60, 98)])
    line(d, [(70, 98), (108, 98)])

    # 上边的开关：两个分开的接线柱 + 一根抬起的闸刀
    for cx in (52, 68):
        r = 2 * SUP
        d.ellipse([(cx - r) * SUP, (30 - r) * SUP,
                   (cx + r) * SUP, (30 + r) * SUP], fill=ACCENT)
    line(d, [(52, 30), (64, 19)], fill=ACCENT, width=LW - SUP)

    # 下边的电池：长线是正极，短线是负极
    line(d, [(60, 88), (60, 108)], fill=ACCENT, width=LW + SUP)
    line(d, [(70, 92), (70, 104)], fill=ACCENT, width=LW)

    # 右边的灯泡：圆 + 叉
    cx, cy, r = 108, 64, 15
    d.ellipse([(cx - r) * SUP, (cy - r) * SUP,
               (cx + r) * SUP, (cy + r) * SUP], outline=ACCENT, width=LW)
    k = 8
    line(d, [(cx - k, cy - k), (cx + k, cy + k)], fill=ACCENT, width=LW - SUP)
    line(d, [(cx + k, cy - k), (cx - k, cy + k)], fill=ACCENT, width=LW - SUP)

    out = img.resize((SIZE, SIZE), Image.LANCZOS)
    out.save("src/FocusNote/Assets/ToolIcons/circuit.png")
    print("written", out.size)


if __name__ == "__main__":
    main()
