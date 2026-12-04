# 工具栏图标预览：用真实 Fluent 字体字形 + 新画的竖直笔/波浪 Path，
# 按真实 DIP 尺寸渲染整条工具栏 PNG（2 倍放大便于看细节）。
# 纯离屏，不启动 app、不抓屏。
import os
from fontTools.ttLib import TTFont
from fontTools.pens.svgPathPen import SVGPathPen

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "tools", "_toolbar_preview.png")

font = TTFont(os.path.join(ROOT, "tools", "fonts", "FluentSystemIcons-Regular.ttf"))
glyphset = font.getGlyphSet()
cmap = font.getBestCmap()

def glyph_path(code):
    pen = SVGPathPen(glyphset)
    glyphset[cmap[code]].draw(pen)
    return pen.getCommands()

# ---- 新图标数据（与 MainWindow.xaml 完全一致）----
CALLIGRAPHY = "M6.7 15.2 V7.1 L13.2 4.7 V15.2 M6.7 15.2 H13.2 M6.7 10.1 H13.2"
BALLPOINT = "M7 8.4 L10 3.4 L13 8.4 M7 8.4 V13.7 M13 8.4 V13.7 M7 13.7 H13 M6.2 13.7 V16.6 M13.8 13.7 V16.6 M6.2 16.6 H13.8"
WAVE = "M2.4 10 C 4.8 4.9, 7.6 15.1, 10 10 S 15.2 4.9, 17.6 10"

# ---- 颜色令牌（Themes/Tokens.xaml）----
ICON = "#4A4A56"
INK = "#1E1B17"
SOFT = "#EDECFD"
BAR = "#FFFFFF"

S = 2  # 2 倍放大
H = 56 * S  # 工具栏高
parts = []

def tool_btn(x, data, glyph=False, th=None, selected=False, color=ICON, size=20):
    """44x44 按钮，内容居中。glyph=True 时 data 是 24 网格字体路径，缩放到 20。"""
    cx = (x + 22) * S
    cy = 28 * S
    if selected:
        parts.append(f'<rect x="{(x+3)*S}" y="{6*S}" width="{38*S}" height="{44*S}" rx="{10*S}" fill="{SOFT}"/>')
    scale = (20.0 / 24.0) if glyph else 1.0
    box = 20 if not glyph else 24
    px = cx - (box / 2) * S * scale
    py = cy - (box / 2) * S * scale
    sw = th if th is not None else 1.2
    if glyph:
        parts.append(f'<path d="{data}" transform="translate({px},{py}) scale({S*scale})" fill="{color}"/>')
    else:
        # stroke 粗细按 scale 反算，保证屏幕上视觉粗细 = th DIP
        parts.append(f'<path d="{data}" transform="translate({px},{py}) scale({S*scale})" fill="none" '
                     f'stroke="{color}" stroke-width="{sw/S}" stroke-linecap="round" stroke-linejoin="round"/>')

def color_dot(x, hexc, selected=True):
    cx = (x + 17) * S
    cy = 28 * S
    if selected:
        parts.append(f'<rect x="{(x+3)*S}" y="{6*S}" width="{34*S}" height="{44*S}" rx="{10*S}" fill="{SOFT}"/>')
    parts.append(f'<circle cx="{cx}" cy="{cy}" r="{8*S}" fill="{hexc}"/>')

def sep(x):
    parts.append(f'<rect x="{(x+6)*S}" y="{16*S}" width="1" height="{24*S}" fill="#E4E4EC"/>')

def wave_btn(x, th, selected):
    cx = (x + 19) * S
    cy = 28 * S
    if selected:
        parts.append(f'<rect x="{(x+3)*S}" y="{6*S}" width="{38*S}" height="{44*S}" rx="{10*S}" fill="{SOFT}"/>')
    px = cx - 10 * S
    py = cy - 10 * S
    parts.append(f'<path d="{WAVE}" transform="translate({px},{py}) scale({S})" fill="none" '
                 f'stroke="{INK}" stroke-width="{th/S}" stroke-linecap="round" stroke-linejoin="round"/>')

W = 940 * S
parts.insert(0, f'<rect width="{W}" height="{H}" fill="{BAR}"/>')

# ---- 行 1：返回 + 6 工具 ----
x = 6
tool_btn(x, glyph_path(0xF481), glyph=True, color=ICON)          # 房子
x += 40
sep(x); x += 14
tool_btn(x, glyph_path(0xF253), glyph=True)                       # 钢笔
x += 44
tool_btn(x, CALLIGRAPHY, selected=True)                           # 书法笔（新，竖直）
x += 44
tool_btn(x, BALLPOINT)                                            # 圆珠笔（新，竖直）
x += 44
tool_btn(x, glyph_path(0xF47D), glyph=True)                       # 荧光笔
x += 44
tool_btn(x, glyph_path(0xEF1F), glyph=True)                       # 激光笔
x += 44
tool_btn(x, glyph_path(0xE5E5), glyph=True)                       # 橡皮
x += 44
sep(x); x += 14
color_dot(x, "#1E1B17"); x += 34
color_dot(x, "#C0392B", selected=False); x += 34
color_dot(x, "#2F5876", selected=False); x += 34
sep(x); x += 14
wave_btn(x, 1.0, True); x += 38      # 细（step=1）
wave_btn(x, 1.74, False); x += 38    # 中（step=4）
wave_btn(x, 2.78, False)             # 粗（step=8）

parts.append(f'<text x="14" y="{H+18}" font-family="Segoe UI" font-size="13" fill="#5A5A66">'
             f'房子 · 钢笔 · 书法笔(新/选中) · 圆珠笔(新) · 荧光笔 · 激光笔 · 橡皮 ‖ 墨黑/朱红/靛蓝 ‖ 波浪细/中/粗（1.0/1.74/2.78 DIP）</text>')

svg = (f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H+28}" viewBox="0 0 {W} {H+28}">'
       + "".join(parts) + "</svg>")

svg_path = os.path.join(ROOT, "tools", "_toolbar_preview.svg")
with open(svg_path, "w", encoding="utf-8") as f:
    f.write(svg)

from svglib.svglib import svg2rlg
from reportlab.graphics import renderPM
drawing = svg2rlg(svg_path)
renderPM.drawToFile(drawing, OUT, fmt="PNG", bg=0xFFFFFF)
print("OK ->", OUT, os.path.getsize(OUT), "bytes")
