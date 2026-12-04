"""生成 Inno Setup 安装向导的配图（大图 164×314、小图 55×58）。

为什么自己做：默认是 Inno Setup 的打包盒图标，用户第一眼看到的应该是软件自己的形象。
"""
import os

from PIL import Image, ImageDraw, ImageFont

ACCENT = (98, 86, 232)
ACCENT_DARK = (74, 62, 208)
WHITE = (255, 255, 255)

LARGE = (164, 314)
SMALL = (55, 58)


def gradient(w, h):
    img = Image.new("RGB", (w, h))
    d = ImageDraw.Draw(img)
    for y in range(h):
        t = y / max(1, h - 1)
        d.line([(0, y), (w, y)], fill=(
            round(ACCENT[0] * (1 - t) + ACCENT_DARK[0] * t),
            round(ACCENT[1] * (1 - t) + ACCENT_DARK[1] * t),
            round(ACCENT[2] * (1 - t) + ACCENT_DARK[2] * t),
        ))
    return img


def pen_mask(target_h):
    """画笔尖，裁到实际轮廓后按目标高度缩放。返回灰度遮罩���"""
    S = 1024
    m = Image.new("L", (S, S), 0)
    d = ImageDraw.Draw(m)
    d.polygon([(660, 196), (742, 278), (452, 640), (370, 558)], fill=255)
    d.polygon([(370, 558), (452, 640), (300, 726)], fill=255)
    d.line([(352, 604), (404, 654)], fill=0, width=26)
    d.polygon([(660, 196), (742, 278), (700, 320), (618, 238)], fill=0)

    bbox = m.getbbox()
    m = m.crop(bbox)
    w = max(1, round(m.width * target_h / m.height))
    return m.resize((w, target_h), Image.LANCZOS)


def pick_font(size):
    for name in ("msyh.ttc", "msyhbd.ttc", "simhei.ttf"):
        p = os.path.join("C:\\Windows\\Fonts", name)
        if os.path.exists(p):
            try:
                return ImageFont.truetype(p, size)
            except Exception:
                pass
    return ImageFont.load_default()


def make_large():
    w, h = LARGE
    img = gradient(w, h)
    pen = pen_mask(round(h * 0.38))
    layer = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    layer.paste(Image.new("RGBA", pen.size, WHITE + (255,)),
                ((w - pen.size[0]) // 2, round(h * 0.17)), pen)
    img = Image.alpha_composite(img.convert("RGBA"), layer).convert("RGB")

    d = ImageDraw.Draw(img)
    f = pick_font(18)
    text = "KG笔记"
    tw = d.textlength(text, font=f)
    d.text(((w - tw) / 2, h * 0.72), text, font=f, fill=(236, 234, 255))

    f2 = pick_font(10)
    sub = "手写笔记 · PDF 批注"
    tw2 = d.textlength(sub, font=f2)
    d.text(((w - tw2) / 2, h * 0.72 + 26), sub, font=f2, fill=(200, 196, 245))
    return img


def make_small():
    w, h = SMALL
    img = gradient(w, h)
    pen = pen_mask(round(h * 0.55))
    layer = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    layer.paste(Image.new("RGBA", pen.size, WHITE + (255,)),
                ((w - pen.size[0]) // 2, (h - pen.size[1]) // 2), pen)
    return Image.alpha_composite(img.convert("RGBA"), layer).convert("RGB")


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    out = os.path.join(root, "installer")
    os.makedirs(out, exist_ok=True)

    large = make_large()
    small = make_small()
    large.save(os.path.join(out, "wizard-large.bmp"), format="BMP")
    small.save(os.path.join(out, "wizard-small.bmp"), format="BMP")
    print("wrote wizard-large.bmp", large.size, "wizard-small.bmp", small.size)

    # 预览用（2 倍放大，方便肉眼检查）
    prev = Image.new("RGB", (LARGE[0] + SMALL[0] + 30 + 200, LARGE[1] + 20), (245, 245, 248))
    prev.paste(large, (10, 10))
    prev.paste(small, (LARGE[0] + 25, 10))
    prev.paste(large.resize((LARGE[0] * 2, LARGE[1] * 2), Image.LANCZOS),
               (LARGE[0] + SMALL[0] + 45, 10))
    prev.save(os.path.join(root, "发布", "wizard-preview.png"))
    print("wrote wizard-preview.png")


if __name__ == "__main__":
    main()
