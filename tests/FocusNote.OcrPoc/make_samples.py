"""Create PP-OCRv5 rec smoke-test tensors from printed/handwriting-style fonts.

This is NOT a substitute for real user handwriting; it only validates preprocessing,
dictionary indices, CTC decoding and the important mixed number/punctuation case.
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
import struct
import sys

out = Path(sys.argv[1]); out.mkdir(parents=True, exist_ok=True)
fonts = {
    "xingkai": r"C:\Windows\Fonts\STXINGKA.TTF",
    "kaiti": r"C:\Windows\Fonts\simkai.ttf",
    "yahei": r"C:\Windows\Fonts\msyh.ttc",
}
samples = ["1、力学。", "力学", "人力学", "基础", "2026", "语文（上）", "F=ma", "hello"]
meta = []
for fontname, fontpath in fonts.items():
    for idx, text in enumerate(samples):
        font = ImageFont.truetype(fontpath, 64)
        probe = Image.new("L", (8, 8), 255)
        d = ImageDraw.Draw(probe)
        bbox = d.textbbox((0, 0), text, font=font)
        w, h = bbox[2] - bbox[0] + 32, bbox[3] - bbox[1] + 28
        img = Image.new("L", (max(w, 16), max(h, 16)), 255)
        ImageDraw.Draw(img).text((16 - bbox[0], 14 - bbox[1]), text, font=font, fill=0)
        new_w = max(8, round(img.width * 48.0 / img.height))
        img = img.resize((new_w, 48), Image.Resampling.BICUBIC)
        # grayscale replicated to 3 channels, (x/255-0.5)/0.5
        px = list(img.getdata())
        vals = [((v / 255.0) - 0.5) / 0.5 for v in px]
        name = f"{fontname}-{idx}.raw"
        with open(out / name, "wb") as f:
            for _ in range(3):
                f.write(struct.pack("<%df" % len(vals), *vals))
        meta.append((name, new_w, fontname, text))
with open(out / "samples.tsv", "w", encoding="utf-8") as f:
    for name, width, fontname, text in meta:
        f.write(f"{name}\t{width}\t{fontname}\t{text}\n")
print(f"wrote {len(meta)} samples to {out}")
