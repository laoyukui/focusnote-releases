"""从 Assets/app.ico 抽 256×256 帧，存成 BrandMark.png（首页品牌区图标）。

为什么需要这一步：WinUI 的 Image 直接绑 .ico 时，WIC 解码只会拿到 ICO 里的第一个
条目（16×16），再放大到 38 DIP 显示 → 边缘全是插值糊。换成同源的 PNG 就正常了。

用法：python tools/make-brandmark.py
"""
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
ICO = ROOT / "src" / "FocusNote" / "Assets" / "app.ico"
OUT = ROOT / "src" / "FocusNote" / "Assets" / "BrandMark.png"
SIZE = 256

im = Image.open(ICO)
im.size = (SIZE, SIZE)
im.load()
im.convert("RGBA").save(OUT, optimize=True)
print(f"{OUT} <- {ICO} @ {SIZE}x{SIZE}")
