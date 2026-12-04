# -*- coding: utf-8 -*-
"""把用户给的 11 张 AI 生成图标做成工具栏预览。

产物：
  预览/工具栏图标预览.html   可直接双击打开的仿真工具栏（图片已内嵌，单文件）
  预览/图标总览.png          11 枚新图标 + 对应工具名的一张总览图
  预览/图标/*.png            去白底后的透明图标（确认后正式替换程序时用这个）

说明：原图是 1536x1536 的方形贴片，带浅灰圆角底板和右下角「豆包 AI 生成」
水印。这里按固定中心框裁出图标主体，再按颜色算出透明度，得到干净的透明 PNG；
同时保留一版「带底板」的贴片，供用户比较两种放进工具栏的效果。
"""
import base64
import io
import json
import os

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC_DIR = os.path.join(os.path.expanduser("~"), ".workbuddy", "clipboard-images")
OUT_DIR = os.path.join(ROOT, "预览")
ICON_DIR = os.path.join(OUT_DIR, "图标")
FONT_PATH = os.path.join(ROOT, "src", "FocusNote", "Assets", "Fonts", "FluentIcons.ttf")
os.makedirs(ICON_DIR, exist_ok=True)

# 顺序 = 用户发来的 @image#1 ... @image#11，键 = 工具栏里的按钮
TOOLS = [
    ("layer",       "clipboard-2026-11-05T10-08-39-311Z-9c3e3748.jpg", "图层",       "",    0xF4CC, "重叠的两张卡片"),
    ("eraser",      "clipboard-2026-11-05T10-08-39-313Z-a81a5f87.jpg", "橡皮",       "6",   0xE5E5, "粉色橡皮擦"),
    ("lasso",       "clipboard-2026-11-05T10-08-39-314Z-03b8ae3d.jpg", "套索",       "7",   0xF4C9, "虚线圈 + 笔迹"),
    ("image",       "clipboard-2026-11-05T10-08-39-316Z-fe975b0b.jpg", "图片",       "8",   0xF489, "山峰相框"),
    ("ruler",       "clipboard-2026-11-05T10-08-39-318Z-e20d998b.jpg", "直尺",       "L",   0xF67D, "斜放的量尺"),
    ("beautify",    "clipboard-2026-11-05T10-08-39-321Z-36b791c6.jpg", "字体美化",   "",    0xEE38, "字母 A + 星星"),
    ("shape",       "clipboard-2026-11-05T10-08-39-323Z-e6039300.jpg", "图形",       "9",   None,   "四种几何形状"),
    ("ballpoint",   "clipboard-2026-11-05T10-08-39-325Z-6d6b0b03.jpg", "圆珠笔",     "3",   0xE8D8, "铅笔造型"),
    ("highlighter", "clipboard-2026-11-05T10-08-39-327Z-9b8c4a67.jpg", "荧光笔",     "4",   0xF47D, "宽头马克笔"),
    ("calligraphy", "clipboard-2026-11-05T10-08-39-329Z-a2f7f89f.jpg", "书法笔",     "1",   0xF253, "钢笔尖"),
    ("laser",       "clipboard-2026-11-05T10-08-39-332Z-19c63f07.jpg", "激光笔",     "5",   0xEF1F, "橙色光点"),
]

# 工具栏里的真实左右顺序（预览按这个排）
ORDER = ["calligraphy", "ballpoint", "highlighter", "laser", "eraser", "lasso",
         "image", "shape", "ruler", "beautify", "layer"]

ACCENT = "#6256E8"
ICON_GRAY = (0x6B, 0x72, 0x7A)


def png_bytes(rgba: np.ndarray, size: int = 128) -> bytes:
    """RGBA ndarray -> PNG 字节（统一缩到 size x size）。"""
    img = Image.fromarray(rgba, "RGBA").resize((size, size), Image.LANCZOS)
    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def make_icon(rgb: np.ndarray) -> np.ndarray:
    """裁出中心图标并去掉白底 / 浅灰底板 / 阴影，只留彩色图形，输出透明 RGBA。"""
    # 所有原图都是同一套模板：底板约 190..1368，图形主体约 440..1100，中心 768。
    # 裁框收紧到 736，让图形在 30px 的按钮里占满而不是缩成一小团。
    crop = rgb[400:1136, 400:1136].astype(np.float32)
    mx = crop.max(axis=2)
    mn = crop.min(axis=2)
    sat = mx - mn

    # 到纯白的距离：白纸、底板、图标内部白色都接近 0
    d_white = np.linalg.norm(crop - 255.0, axis=2)
    alpha = np.clip((d_white - 14.0) / 30.0, 0.0, 1.0)

    # 浅中性色（底板渐变、投影、图标内白色填充）一律透明
    neutral = (sat < 18) & (mn > 205)
    alpha[neutral] = 0.0
    alpha[alpha < 0.12] = 0.0

    a8 = (alpha * 255).astype(np.uint8)
    # 去掉 JPEG 压缩留下的孤立彩色噪点
    a8 = cv2.morphologyEx(a8, cv2.MORPH_OPEN, np.ones((3, 3), np.uint8))
    a8 = cv2.GaussianBlur(a8, (3, 3), 0.45)

    rgba = np.dstack([crop.astype(np.uint8), a8])
    return rgba


def make_strong(rgba: np.ndarray) -> np.ndarray:
    """清晰版：略微加深线条、提高不透明度，保证缩到 30px 时还看得清。

    原图是淡彩细线稿，直接放进工具栏会显得发灰发虚；这里只动饱和度和
    明度，不改变蓝紫 / 粉 / 橙的配色，也不改图形本身。
    """
    hsv = cv2.cvtColor(rgba[:, :, :3], cv2.COLOR_RGB2HSV).astype(np.float32)
    hsv[:, :, 1] = np.clip(hsv[:, :, 1] * 1.28, 0, 255)   # 饱和度 +
    hsv[:, :, 2] = np.clip(hsv[:, :, 2] * 0.88, 0, 255)   # 明度 -
    rgb2 = cv2.cvtColor(hsv.astype(np.uint8), cv2.COLOR_HSV2RGB)
    a = np.clip(rgba[:, :, 3].astype(np.float32) * 1.45 + 10, 0, 255).astype(np.uint8)
    return np.dstack([rgb2, a])


def make_tile(rgb: np.ndarray) -> np.ndarray:
    """保留浅灰圆角底板的「贴片版」，裁掉外围白边与右下角水印。"""
    tile = cv2.resize(rgb[190:1368, 190:1368], (256, 256), interpolation=cv2.INTER_AREA)
    h, w = tile.shape[:2]
    yy, xx = np.mgrid[0:h, 0:w]
    r = 42  # 圆角半径，和原图底板的圆角一致
    # 圆角矩形：把每个像素吸附到最近的「圆角圆心」，超出半径的四角才透明
    cx = np.clip(xx, r, w - r - 1)
    cy = np.clip(yy, r, h - r - 1)
    inside = ((xx - cx) ** 2 + (yy - cy) ** 2) <= r * r
    a = np.where(inside, 255, 0).astype(np.uint8)
    return np.dstack([tile, a])


def make_old(glyph: int) -> np.ndarray:
    """用项目自带的 FluentIcons.ttf 渲染「现在的图标」，做替换前后对照。"""
    img = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    if glyph is not None:
        font = ImageFont.truetype(FONT_PATH, 92)
        d.text((64, 66), chr(glyph), font=font, fill=(*ICON_GRAY, 255), anchor="mm")
    else:
        # 图形工具在程序里本来就是自绘 Path：方框 + 圆
        d.rectangle((26, 28, 74, 76), outline=(*ICON_GRAY, 255), width=5)
        d.ellipse((74, 28, 112, 76), outline=(*ICON_GRAY, 255), width=5)
    return np.asarray(img)


def data_uri(b: bytes) -> str:
    return "data:image/png;base64," + base64.b64encode(b).decode("ascii")


def build_compare(icons: dict, order: list, out_path: str):
    """四种风格并排对照：同一排工具栏，各画一遍，方便不打开网页也能比较。"""
    row_h, cell, label_w = 78, 56, 176
    board = Image.new("RGB", (label_w + len(order) * cell + 24, 4 * row_h + 92), "#FFFFFF")
    bd = ImageDraw.Draw(board)
    try:
        f_title = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 22)
        f_label = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 15)
        f_small = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 12)
    except OSError:
        f_title = f_label = f_small = ImageFont.load_default()
    bd.text((20, 18), "同一排工具栏 · 四种风格对照", font=f_title, fill="#26252E")
    bd.text((20, 50), "按钮 36px、图标 30px，与软件里的真实尺寸一致；第一枚为选中态", font=f_small, fill="#8C8C99")
    modes = [("strong", "① 清晰版（推荐）"), ("icon", "② 原色透明"),
             ("tile", "③ 带方块底"), ("old", "④ 现在的图标")]
    for r, (mode, label) in enumerate(modes):
        y0 = 82 + r * row_h
        bd.text((20, y0 + 22), label, font=f_label, fill="#3A3844")
        bd.rounded_rectangle((label_w, y0 + 2, label_w + len(order) * cell, y0 + 58),
                             radius=8, fill="#FAFAFD", outline="#EDEBF5", width=1)
        for i, key in enumerate(order):
            x0 = label_w + i * cell + 3
            if i == 0:
                bd.rounded_rectangle((x0, y0 + 12, x0 + 36, y0 + 48), radius=8,
                                     fill="#EDEAFD", outline="#C9C1FA", width=1)
            raw = base64.b64decode(icons[key][mode].split(",", 1)[1])
            im = Image.open(io.BytesIO(raw)).resize((30, 30), Image.LANCZOS)
            board.paste(im, (x0 + 3, y0 + 15), im)
    board.save(out_path)


def main():
    icons = {}
    for key, fn, name, hotkey, glyph, desc in TOOLS:
        path = os.path.join(SRC_DIR, fn)
        rgb = cv2.cvtColor(cv2.imread(path), cv2.COLOR_BGR2RGB)
        icon = make_icon(rgb)
        strong = make_strong(icon)
        tile = make_tile(rgb)
        old = make_old(glyph)
        ico_b, str_b = png_bytes(icon), png_bytes(strong)
        tile_b, old_b = png_bytes(tile), png_bytes(old)
        with open(os.path.join(ICON_DIR, key + ".png"), "wb") as f:
            f.write(ico_b)
        with open(os.path.join(ICON_DIR, "清晰版_" + key + ".png"), "wb") as f:
            f.write(str_b)
        icons[key] = {"name": name, "key": key, "hotkey": hotkey, "desc": desc,
                      "strong": data_uri(str_b), "icon": data_uri(ico_b),
                      "tile": data_uri(tile_b), "old": data_uri(old_b),
                      "iconFile": "图标/清晰版_" + key + ".png"}
        print(f"  {name:<6} {desc:<12} 清晰 {len(str_b)//1024}KB / 原色 {len(ico_b)//1024}KB / 贴片 {len(tile_b)//1024}KB")

    # ---- 一张总览 PNG，方便在聊天里直接看 ----
    card_w, card_h, cols = 210, 226, 6
    rows = (len(ORDER) + cols - 1) // cols
    board = Image.new("RGB", (cols * card_w + 40, rows * card_h + 110), "#F7F7FB")
    bd = ImageDraw.Draw(board)
    try:
        f_title = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 26)
        f_name = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 19)
        f_desc = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 14)
    except OSError:
        f_title = f_name = f_desc = ImageFont.load_default()
    bd.text((24, 20), "KG笔记 · 新工具栏图标（11 枚）", font=f_title, fill="#2B2B33")
    bd.text((24, 58), "已去掉白边与水印 · 按工具栏真实顺序排列", font=f_desc, fill="#7A7A88")
    for i, key in enumerate(ORDER):
        col, row = i % cols, i // cols
        x0, y0 = 20 + col * card_w, 100 + row * card_h
        bd.rounded_rectangle((x0, y0, x0 + card_w - 12, y0 + card_h - 14),
                             radius=14, fill="#FFFFFF", outline="#E7E5F2", width=2)
        im = Image.open(os.path.join(ICON_DIR, "清晰版_" + key + ".png")).resize((110, 110), Image.LANCZOS)
        board.paste(im, (x0 + (card_w - 12 - 110) // 2, y0 + 12), im)
        info = icons[key]
        label = info["name"] + (f"  ({info['hotkey']})" if info["hotkey"] else "")
        bd.text((x0 + 16, y0 + 132), label, font=f_name, fill="#2B2B33")
        bd.text((x0 + 16, y0 + 166), info["desc"], font=f_desc, fill="#8C8C99")
    board.save(os.path.join(OUT_DIR, "图标总览.png"))
    build_compare(icons, ORDER, os.path.join(OUT_DIR, "四种风格对照.png"))

    # ---- 单文件 HTML 预览 ----
    payload = json.dumps({"icons": icons, "order": ORDER}, ensure_ascii=False)
    html = HTML_TEMPLATE.replace("__PAYLOAD__", payload).replace("__ACCENT__", ACCENT)
    with open(os.path.join(OUT_DIR, "工具栏图标预览.html"), "w", encoding="utf-8") as f:
        f.write(html)
    print("\n预览页:", os.path.join(OUT_DIR, "工具栏图标预览.html"))
    print("总览图:", os.path.join(OUT_DIR, "图标总览.png"))
    print("透明图标:", ICON_DIR)


HTML_TEMPLATE = r"""<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>KG笔记 · 工具栏图标预览</title>
<style>
  :root{ --accent:__ACCENT__; --ink:#26252E; --sub:#7B7B89; --line:#E9E7F2; }
  *{box-sizing:border-box}
  body{margin:0;background:#F4F3F9;color:var(--ink);
       font-family:"Microsoft YaHei","PingFang SC",system-ui,sans-serif;}
  .wrap{max-width:1360px;margin:0 auto;padding:26px 28px 60px;}
  h1{font-size:25px;margin:0 0 6px;letter-spacing:.5px}
  .lead{font-size:13.5px;color:var(--sub);margin:0 0 20px;line-height:1.8}
  .lead b{color:var(--accent)}
  .bar-switch{display:flex;flex-wrap:wrap;gap:8px;align-items:center;margin-bottom:18px}
  .seg{display:flex;background:#fff;border:1px solid var(--line);border-radius:11px;padding:4px;gap:3px;
       box-shadow:0 2px 8px rgba(40,30,90,.04)}
  .seg button{border:0;background:transparent;color:#65636F;font-size:13px;padding:8px 15px;
              border-radius:8px;cursor:pointer;font-family:inherit}
  .seg button.on{background:var(--accent);color:#fff;font-weight:600;box-shadow:0 2px 6px rgba(98,86,232,.28)}
  .hint{font-size:12.5px;color:var(--sub);margin-left:6px}
  .window{background:#fff;border:1px solid #E4E2EF;border-radius:14px;overflow:hidden;
          box-shadow:0 12px 34px rgba(48,38,100,.10)}
  .titlebar{height:38px;background:#EFEEFA;display:flex;align-items:center;gap:12px;padding:0 14px;
            font-size:12.5px;color:#5B5873;border-bottom:1px solid #E3E0F3}
  .back{color:var(--accent);font-weight:600}
  .titlebar .sp{flex:1}
  .winbtns{display:flex;gap:14px;color:#8C88A6;font-size:13px}
  .toolbar{height:56px;background:#fff;display:flex;align-items:center;gap:2px;padding:0 8px;
           border-bottom:1px solid #EEEDF4;overflow:hidden}
  .tool{width:36px;height:36px;flex:0 0 36px;border:0;background:transparent;border-radius:9px;
        display:flex;align-items:center;justify-content:center;cursor:pointer;padding:0;position:relative}
  .tool:hover{background:#F2F1F9}
  .tool.on{background:#EDEAFD;box-shadow:inset 0 0 0 1.5px #C9C1FA}
  .tool img{width:30px;height:30px;object-fit:contain;display:none}
  body[data-mode="strong"] .tool img.v-strong,
  body[data-mode="icon"] .tool img.v-icon,
  body[data-mode="tile"] .tool img.v-tile,
  body[data-mode="old"]  .tool img.v-old{display:block}
  body[data-mode="old"] .tool img{filter:none}
  .sep{width:1px;height:22px;background:#E7E5EF;margin:0 7px;flex:0 0 1px}
  .dots{display:flex;gap:7px;align-items:center;margin:0 4px}
  .dot{width:15px;height:15px;border-radius:50%;border:2px solid #fff;box-shadow:0 0 0 1px #DDD}
  .wave{width:22px;height:22px;opacity:.65}
  .toolbar .sp{flex:1}
  .txtbtn{font-size:12px;color:#6B727A;padding:7px 9px;border-radius:8px;white-space:nowrap}
  .export{background:var(--accent);color:#fff;font-size:12px;font-weight:600;padding:8px 14px;
          border-radius:9px;white-space:nowrap}
  .paper{height:330px;position:relative;overflow:hidden;background:#FBF4E2}
  .paper .grid{position:absolute;inset:0;
    background-image:linear-gradient(to right,#C4BCA8 1px,transparent 1px),
                     linear-gradient(to bottom,#C4BCA8 1px,transparent 1px);
    background-size:28px 28px;opacity:.55}
  .papernote{position:absolute;left:52%;top:28px;transform:translateX(-50%);
             width:min(640px,76%);height:270px;background:#fff;border-radius:3px;
             box-shadow:0 3px 16px rgba(90,74,40,.13);padding:20px 26px;opacity:.96}
  .papernote h3{margin:0 0 8px;font-size:17px;color:#33313A}
  .papernote p{margin:0 0 6px;font-size:13px;color:#5C5A63;line-height:1.9}
  .mockink{position:absolute;left:0;top:0;width:100%;height:100%}
  .caption{display:flex;justify-content:space-between;align-items:center;margin:14px 2px 10px;
           font-size:13px;color:var(--sub)}
  .caption b{color:var(--ink);font-size:15px}
  .cards{display:grid;grid-template-columns:repeat(auto-fill,minmax(178px,1fr));gap:13px}
  .card{background:#fff;border:1px solid var(--line);border-radius:13px;padding:15px 12px 13px;
        text-align:center;cursor:pointer;transition:.15s;box-shadow:0 2px 8px rgba(40,30,90,.04)}
  .card:hover{transform:translateY(-2px);border-color:#C9C1FA;box-shadow:0 8px 18px rgba(98,86,232,.12)}
  .card.on{border-color:var(--accent);box-shadow:0 0 0 2px #E0DAFD}
  .card .box{height:100px;display:flex;align-items:center;justify-content:center;background:#F8F8FC;
             border-radius:10px;margin-bottom:11px}
  .card img{width:86px;height:86px;object-fit:contain;display:none}
  body[data-mode="strong"] .card img.v-strong,
  body[data-mode="icon"] .card img.v-icon,
  body[data-mode="tile"] .card img.v-tile,
  body[data-mode="old"]  .card img.v-old{display:block}
  .card .nm{font-size:14px;font-weight:600}
  .card .ds{font-size:11.5px;color:#92909E;margin-top:4px}
  .card .no{font-size:11px;color:#B4B1C0;margin-top:6px}
  .note{margin-top:22px;background:#fff;border:1px solid var(--line);border-left:4px solid var(--accent);
        border-radius:10px;padding:15px 18px;font-size:13px;color:#55535F;line-height:2}
  .note b{color:var(--ink)}
</style>
</head>
<body data-mode="strong">
<div class="wrap">
  <h1>工具栏图标 · 替换预览</h1>
  <p class="lead">把你给的 <b>11 张图</b> 按真实工具栏顺序摆好了。原图带浅灰方块底和「豆包 AI 生成」水印，已裁掉。
     <b>点下面任意图标</b>可以看到被选中的样子；四种显示方式切换着看，选一个你喜欢的告诉我就行。</p>

  <div class="bar-switch">
    <div class="seg" id="modes">
      <button data-mode="strong" class="on">① 清晰版（推荐）</button>
      <button data-mode="icon">② 原色透明</button>
      <button data-mode="tile">③ 带方块底</button>
      <button data-mode="old">④ 现在的图标（对照）</button>
    </div>
    <span class="hint">工具栏高度、按钮大小、颜色都按软件里的真实尺寸还原</span>
  </div>

  <div class="window">
    <div class="titlebar">
      <span class="back">‹ 返回首页</span><span>KG笔记 · 随记</span>
      <span class="sp"></span><span class="winbtns">—　▢　✕</span>
    </div>
    <div class="toolbar" id="toolbar">
      <button class="tool" title="撤销"><span style="font-size:19px;color:#6B727A">↶</span></button>
      <button class="tool" title="重做"><span style="font-size:19px;color:#6B727A">↷</span></button>
      <span class="sep"></span>
      <span id="toolslot" style="display:flex;align-items:center;gap:2px"></span>
      <span class="sep"></span>
      <span class="dots"><i class="dot" style="background:#1E1B17"></i><i class="dot" style="background:#C0392B"></i><i class="dot" style="background:#2F5876"></i></span>
      <span class="sep"></span>
      <svg class="wave" viewBox="0 0 20 20"><path d="M2 10 C5 4,7 16,10 10 S15 4,18 10" fill="none" stroke="#6B727A" stroke-width="1.1" stroke-linecap="round"/></svg>
      <svg class="wave" viewBox="0 0 20 20"><path d="M2 10 C5 4,7 16,10 10 S15 4,18 10" fill="none" stroke="#6B727A" stroke-width="1.7" stroke-linecap="round"/></svg>
      <svg class="wave" viewBox="0 0 20 20"><path d="M2 10 C5 4,7 16,10 10 S15 4,18 10" fill="none" stroke="#6B727A" stroke-width="2.5" stroke-linecap="round"/></svg>
      <span class="sp"></span>
      <span class="txtbtn">清空</span><span class="txtbtn">页面预览</span><span class="txtbtn">点名</span>
      <span class="export">导出 PDF</span>
    </div>
    <div class="paper">
      <div class="grid"></div>
      <div class="papernote">
        <h3>欧姆定律</h3>
        <p>导体中的电流，跟导体两端的电压成正比，跟导体的电阻成反比。</p>
        <p>I = U / R　　R = U / I　　U = I × R</p>
        <svg class="mockink" viewBox="0 0 640 270" preserveAspectRatio="none">
          <path d="M28 150 C90 118,150 182,215 140 S340 100,420 146" fill="none" stroke="#2F5876" stroke-width="3.2" stroke-linecap="round"/>
          <path d="M40 205 C120 190,190 214,268 198" fill="none" stroke="#C0392B" stroke-width="2.6" stroke-linecap="round"/>
          <path d="M460 90 L560 90 M470 112 L550 112" fill="none" stroke="#C0392B" stroke-width="2.4" stroke-linecap="round"/>
        </svg>
      </div>
    </div>
  </div>

  <div class="caption"><b>11 枚新图标 · 逐个看</b><span>点卡片 = 在上方工具栏里选中它</span></div>
  <div class="cards" id="cards"></div>

  <div class="note">
    <b>这一轮只是预览，程序一个字都没改</b>，你正在用的 0.9.8 完全不受影响。<br>
    ① <b>清晰版（推荐）</b>：白底和方块已抠掉、四周留白收紧，线条略微加深 —— 这些图原本是淡彩细线稿，原样缩到 30px 会发虚，这一版在真实按钮尺寸下最清楚。<br>
    ② 原色透明：和①一样抠掉白底，但保留原本的淡彩和留白，更清淡、也更小一点。<br>
    ③ 带方块底：保留原图设计的小方卡片，11 个按钮变成一排彩色小方块；风格更活泼，但图形被底板挤小，和现在的工具栏差别也最大。<br>
    ④ 现在的图标：用程序自带的图标字体渲染，纯粹给你做替换前后对照。<br>
    确认用哪种之后，我再改程序、重新打包给你安装。撤销 / 重做 / 颜色 / 粗细 / 导出这些不是工具，这 11 张图里没有对应图标，会保持原样。
  </div>
</div>
<script>
const DATA = __PAYLOAD__;
const I = DATA.icons, ORDER = DATA.order;
const slot = document.getElementById('toolslot');
const cards = document.getElementById('cards');

function imgs(key){
  return `<img class="v-strong" src="${I[key].strong}" alt=""><img class="v-icon" src="${I[key].icon}" alt=""><img class="v-tile" src="${I[key].tile}" alt=""><img class="v-old" src="${I[key].old}" alt="">`;
}
ORDER.forEach((key,idx)=>{
  const t=I[key];
  const b=document.createElement('button');
  b.className='tool'+(idx===0?' on':''); b.dataset.key=key;
  b.title=t.name+(t.hotkey?`  (${t.hotkey})`:'');
  b.innerHTML=imgs(key);
  b.onclick=()=>select(key);
  slot.appendChild(b);

  const c=document.createElement('div');
  c.className='card'+(idx===0?' on':''); c.dataset.key=key;
  c.innerHTML=`<div class="box">${imgs(key)}</div>
    <div class="nm">${t.name}${t.hotkey?` <span style="font-size:11px;color:#A6A3B2">${t.hotkey}</span>`:''}</div>
    <div class="ds">${t.desc}</div><div class="no">第 ${idx+1} 位</div>`;
  c.onclick=()=>select(key);
  cards.appendChild(c);
});
function select(key){
  document.querySelectorAll('.tool,.card').forEach(el=>el.classList.toggle('on',el.dataset.key===key));
}
document.querySelectorAll('#modes button').forEach(btn=>{
  btn.onclick=()=>{
    document.body.dataset.mode=btn.dataset.mode;
    document.querySelectorAll('#modes button').forEach(b=>b.classList.toggle('on',b===btn));
  };
});
</script>
</body>
</html>
"""


if __name__ == "__main__":
    main()
