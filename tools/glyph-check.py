# 把图标字体里的四支笔渲染成对照图（真实 20px 像素 + 放大），核对形状可辨性。
import os
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TTF = os.path.join(ROOT, "src", "FocusNote", "Assets", "Fonts", "FluentIcons.ttf")
OUT = os.path.join(ROOT, "tools", "_glyph_check.png")

PENS = [(0xE739, "书法笔"), (0xF253, "钢笔"), (0xE8D8, "圆珠笔"), (0xF47D, "荧光笔")]
INK = (72, 83, 95)

W, H = 620, 300
img = Image.new("RGB", (W, H), (246, 247, 249))
d = ImageDraw.Draw(img)
label = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 15)

# 三档字号：真实工具栏 20 / 详情 28 / 放大看形状 64
for row, size in enumerate([20, 28, 64]):
    y = 18 + row * 92
    d.text((14, y), f"{size}px", fill=(120, 126, 134), font=label)
    for col, (cp, name) in enumerate(PENS):
        f = ImageFont.truetype(TTF, size)
        x = 90 + col * 120
        d.text((x, y), chr(cp), fill=INK, font=f)
        if row == 0:
            d.text((x - 4, y + 40), name, fill=(120, 126, 134), font=label)

# 20px 下「选中」状态：石墨底 + 白笔，看反色后还能不能认出
d.rectangle([14, 268, W - 14, 296], fill=(72, 83, 95))
d.text((30, 271), "20px 选中态", fill=(220, 226, 232), font=label)
for col, (cp, name) in enumerate(PENS):
    f = ImageFont.truetype(TTF, 20)
    d.text((200 + col * 100, 271), chr(cp), fill=(255, 255, 255), font=f)

img.save(OUT)
print(OUT, img.size)
