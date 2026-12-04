# 从 FluentIcons.ttf 提取字形轮廓，转成 SVG path，供预览稿内联使用。
# 目的：预览稿不依赖 PUA 字体渲染（headless 截图会变豆腐块），直接用矢量轮廓，
#       图标形状与真机 FontIcon 完全一致。
#   python tools/gen-icon-svg.py
import json
import os

from fontTools.pens.svgPathPen import SVGPathPen
from fontTools.ttLib import TTFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, "src", "FocusNote", "Assets", "Fonts", "FluentIcons.ttf")
DST = os.path.join(ROOT, "tools", "_icons.js")

# 名称 -> 码点（与 build-icon-font.py 的 GLYPHS 同名同码点）
ICONS = {
    # 编辑页工具栏
    "undo": 0xF19A,
    "redo": 0xF16F,
    "calli": 0xF253,
    "ball": 0xE8D8,
    "high": 0xF47D,
    "laser": 0xEF1F,
    "eraser": 0xE5E5,
    "lasso": 0xF4C9,
    "image": 0xF489,
    "ruler": 0xF67D,
    "wand": 0xEE38,
    "layer": 0xF4CC,
    "clear": 0xF34D,
    "thumb": 0xF463,
    "roll": 0xF5A9,
    "calc": 0xE233,
    "export": 0xF151,
    # 首页左栏 / 标签栏
    "home": 0xF481,
    "notebook": 0xF570,
    "folder": 0xF419,
    "tag": 0xF77D,
    "trash": 0xF34D,
    "settings": 0xF6AA,
    "search": 0xF690,
    "more": 0xE825,
    "chevdown": 0xF2A4,
    "chevright": 0xF2B1,
    "tabs": 0xF78C,
    "pdf": 0xF3AD,
    "noteadd": 0xF56F,
    "document": 0xE558,
    "add": 0xF10A,
}


def main():
    font = TTFont(SRC)
    upm = font["head"].unitsPerEm
    cmap = font.getBestCmap()
    gs = font.getGlyphSet()

    out = {}
    missing = []
    for name, cp in ICONS.items():
        gn = cmap.get(cp)
        if not gn:
            missing.append(f"{name}=U+{cp:04X}")
            continue
        pen = SVGPathPen(gs)
        gs[gn].draw(pen)
        out[name] = pen.getCommands()

    js = "const ICON_PATHS = " + json.dumps(out, ensure_ascii=False, separators=(",", ":")) + ";\n"
    js += f"const ICON_UPM = {upm};\n"
    with open(DST, "w", encoding="utf-8") as f:
        f.write(js)

    print("upm", upm, "| extracted", len(out), "| missing", missing or "none")
    print("out", os.path.getsize(DST), "bytes", DST)


main()
