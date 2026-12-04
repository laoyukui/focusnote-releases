# -*- coding: utf-8 -*-
"""做「工具栏整体加边界」的预览（只出图，不改程序）。

底图用真机截图 tools/_app_full.png，在各方案里只往工具栏下沿/四周叠加边界，
图标、纸张、笔记内容全部保持原样，所以看到的就是装到软件里的样子。

产物：
  预览/工具栏边界-预览.html      单文件交互预览，五种效果切换（图片已内嵌）
  预览/工具栏边界-方案对照.png    五排整页视角对照
  预览/工具栏边界-细节放大.png    五排工具栏下沿放大对照
  预览/工具栏边界/*.png          各方案的整页图 / 细节图
"""
import base64
import io
import json
import os

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, "tools", "_app_full.png")
OUT_DIR = os.path.join(ROOT, "预览", "工具栏边界")
os.makedirs(OUT_DIR, exist_ok=True)

# 真机 200% DPI：标签栏 40 DIP、工具栏 56 DIP → 物理 80 / 112 像素
BAR_TOP, BAR_BOT = 80, 192
ACCENT = (0x62, 0x56, 0xE8)
FULL_CROP = (0, 0, 2374, 640)
DETAIL_CROP = (0, 76, 1300, 250)
FULL_W, DETAIL_W = 1000, 1000

# 五种方案：键 / 名称 / 一句话 / 详细说明（给用户看的大白话）
PLANS = [
    ("now", "⓪ 现在这样（对照）", "工具栏和画布都是白的，中间没有线",
     "这是你现在的 0.9.9。工具栏纯白 #FFFFFF，下面的画布 #FCFCFC，两种白只差一点点，"
     "中间又没有任何线或阴影，所以整条工具栏像是直接「贴」在画布上，分不出层次。"),
    ("soft", "① 细线 + 淡阴影（推荐）", "底边一条浅紫灰细线，下面带一点点柔和投影",
     "改动最小、最不抢眼：工具栏还是通栏白底，只在下沿加 1 像素浅紫灰线，再往下铺一层很淡的投影。"
     "远看几乎没变，近看能明确感到工具栏「浮」在画布上面。和上面淡紫色的标签栏是同一套配色，不打架。"),
    ("frame", "② 四周细边框", "整条工具栏用一个 1 像素矩形框住",
     "最直白的「加个边界」：上下左右都描一圈浅紫灰细线，工具栏变成一条清清楚楚的独立区域。"
     "比①更正式、更规整，代价是顶部与标签栏之间也会多一条线，三层横线叠在一起，看久了可能略显密。"),
    ("accent", "③ 品牌紫底线", "下沿一条 2 像素主色紫线，最醒目",
     "用软件的主色紫 #6256E8 在工具栏下沿画一条细线，一眼就能把工具栏和画布切开，"
     "也和右侧紫色「导出 PDF」按钮、选中框呼应。存在感最强，但每翻一页都在眼前，"
     "如果嫌抢注意力，选①更稳。"),
    ("band", "④ 浅灰工具条 + 上下细线", "整条工具栏换成极浅的紫灰色，上下各一条线",
     "不是只加线，而是把工具栏整条底色从纯白换成极浅紫灰 #F6F5FB，再配上下细线。"
     "标签栏（淡紫）→ 工具栏（浅灰）→ 画布（近白）三层由深到浅，层次最分明；"
     "图标颜色不变。风格变化比前三种大一点，但不影响任何按钮位置。"),
]


def font(size):
    try:
        return ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", size)
    except OSError:
        return ImageFont.load_default()


def overlay(base):
    """返回一张可画的透明层，画完由调用方合成。"""
    ov = Image.new("RGBA", base.size, (0, 0, 0, 0))
    return ov, ImageDraw.Draw(ov)


def draw_shadow(ov, d, width, y0, height, max_alpha=26):
    """从工具栏下沿 y0 往下逐行画渐隐阴影，模拟工具栏浮在画布上。"""
    for i in range(height):
        a = int(max_alpha * (1.0 - i / float(height)) ** 1.4)
        if a <= 0:
            continue
        d.line([(0, y0 + i), (width, y0 + i)], fill=(58, 48, 104, a))


def render_plan(base: Image.Image, key: str) -> Image.Image:
    """在真机截图上叠加某一方案的边界效果。"""
    w, h = base.size
    out = base.convert("RGBA")

    if key == "band":
        # 只给「接近白色的背景像素」染色，图标/文字保持原色（等价于实际改 BarBg）
        arr = np.array(out.convert("RGB")).copy()
        region = arr[BAR_TOP:BAR_BOT]
        near_white = region.min(axis=2) > 232
        tint = np.array([246, 245, 251], dtype=np.float32)
        region[near_white] = (region[near_white].astype(np.float32) * 0.30 + tint * 0.70).astype(np.uint8)
        arr[BAR_TOP:BAR_BOT] = region
        out = Image.fromarray(arr, "RGB").convert("RGBA")

    ov, d = overlay(base)

    if key == "soft":
        d.rectangle([0, BAR_BOT - 2, w, BAR_BOT - 1], fill=(213, 207, 235, 255))
        draw_shadow(ov, d, w, BAR_BOT, 18, max_alpha=36)

    elif key == "frame":
        d.rectangle([1, BAR_TOP, w - 2, BAR_BOT - 1],
                    outline=(219, 214, 237, 255), width=2)
        d.rectangle([0, BAR_BOT - 2, w, BAR_BOT - 1], fill=(205, 198, 231, 255))
        draw_shadow(ov, d, w, BAR_BOT, 8, max_alpha=14)

    elif key == "accent":
        d.rectangle([0, BAR_BOT - 3, w, BAR_BOT - 1], fill=(*ACCENT, 255))
        draw_shadow(ov, d, w, BAR_BOT, 12, max_alpha=20)

    elif key == "band":
        d.line([(0, BAR_TOP), (w, BAR_TOP)], fill=(229, 225, 243, 255), width=2)
        d.rectangle([0, BAR_BOT - 2, w, BAR_BOT - 1], fill=(220, 215, 238, 255))
        draw_shadow(ov, d, w, BAR_BOT, 10, max_alpha=18)

    return Image.alpha_composite(out, ov).convert("RGB")


def png_bytes(im: Image.Image) -> bytes:
    buf = io.BytesIO()
    im.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def data_uri(b: bytes) -> str:
    return "data:image/png;base64," + base64.b64encode(b).decode("ascii")


def build_board(items, title, subtitle, out_path, row_h):
    """把五张方案图纵向排成一张对照图。"""
    pad, label_h, title_h = 20, 40, 78
    w = FULL_W + pad * 2
    h = title_h + len(items) * (label_h + row_h + 12) + pad
    board = Image.new("RGB", (w, h), "#F7F6FB")
    d = ImageDraw.Draw(board)
    f_title, f_label, f_sub = font(23), font(16), font(13)
    d.text((pad, 16), title, font=f_title, fill="#2B2935")
    d.text((pad, 49), subtitle, font=f_sub, fill="#84818F")
    for i, (key, name, brief, _desc, im) in enumerate(items):
        y = title_h + i * (label_h + row_h + 12)
        d.rounded_rectangle((pad, y, w - pad, y + label_h + row_h + 4),
                            radius=10, fill="#FFFFFF", outline="#E7E4F2", width=1)
        d.text((pad + 14, y + 8), name, font=f_label,
               fill=("#6256E8" if key == "soft" else "#3A3844"))
        d.text((pad + 250, y + 11), brief, font=f_sub, fill="#8A8794")
        board.paste(im, (pad + 8, y + label_h))
    board.save(out_path)


def main():
    base = Image.open(BASE).convert("RGB")
    print("底图:", BASE, base.size)

    payload, items_full, items_detail = {}, [], []
    for key, name, brief, desc in PLANS:
        im = render_plan(base, key)
        full = im.crop(FULL_CROP)
        full = full.resize((FULL_W, round(full.height * FULL_W / full.width)), Image.LANCZOS)
        detail = im.crop(DETAIL_CROP)
        detail = detail.resize((DETAIL_W, round(detail.height * DETAIL_W / detail.width)), Image.LANCZOS)
        fb, db = png_bytes(full), png_bytes(detail)
        with open(os.path.join(OUT_DIR, f"{key}-整页.png"), "wb") as f:
            f.write(fb)
        with open(os.path.join(OUT_DIR, f"{key}-细节.png"), "wb") as f:
            f.write(db)
        payload[key] = {"name": name, "brief": brief, "desc": desc,
                        "full": data_uri(fb), "detail": data_uri(db)}
        items_full.append((key, name, brief, desc, full))
        items_detail.append((key, name, brief, desc, detail))
        print(f"  {name:<18} 整页 {len(fb)//1024}KB / 细节 {len(db)//1024}KB")

    build_board(items_full, "工具栏边界 · 五种效果对照（整页视角）",
                "底图是真实软件截图；只改工具栏的边界，图标、纸张、笔记内容一律没动",
                os.path.join(ROOT, "预览", "工具栏边界-方案对照.png"),
                items_full[0][4].height)
    build_board(items_detail, "工具栏边界 · 下沿细节放大",
                "放大看边界：线与阴影压在工具栏下沿，纸面从下方开始",
                os.path.join(ROOT, "预览", "工具栏边界-细节放大.png"),
                items_detail[0][4].height)

    html = HTML_TEMPLATE.replace("__PAYLOAD__", json.dumps(
        {"plans": payload, "order": [p[0] for p in PLANS]}, ensure_ascii=False))
    with open(os.path.join(ROOT, "预览", "工具栏边界-预览.html"), "w", encoding="utf-8") as f:
        f.write(html)
    print("\n预览页:", os.path.join(ROOT, "预览", "工具栏边界-预览.html"))


HTML_TEMPLATE = r"""<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>KG笔记 · 工具栏边界预览</title>
<style>
  :root{ --accent:#6256E8; --ink:#2B2935; --sub:#84818F; --line:#E9E6F3; }
  *{box-sizing:border-box}
  body{margin:0;background:#F5F4FA;color:var(--ink);
       font-family:"Microsoft YaHei","PingFang SC",system-ui,sans-serif;}
  .wrap{max-width:1080px;margin:0 auto;padding:26px 24px 64px;}
  h1{font-size:25px;margin:0 0 6px}
  .lead{font-size:13.5px;color:var(--sub);margin:0 0 18px;line-height:1.9}
  .lead b{color:var(--accent)}
  .seg{display:flex;flex-wrap:wrap;background:#fff;border:1px solid var(--line);
       border-radius:12px;padding:5px;gap:4px;margin-bottom:16px;
       box-shadow:0 2px 10px rgba(48,38,100,.05)}
  .seg button{border:0;background:transparent;color:#65636F;font-size:13px;padding:9px 14px;
              border-radius:9px;cursor:pointer;font-family:inherit;white-space:nowrap}
  .seg button.on{background:var(--accent);color:#fff;font-weight:600;
                 box-shadow:0 2px 7px rgba(98,86,232,.3)}
  .card{background:#fff;border:1px solid var(--line);border-radius:14px;padding:14px;
        box-shadow:0 8px 28px rgba(48,38,100,.07);margin-bottom:14px}
  .cap{display:flex;justify-content:space-between;align-items:baseline;margin:2px 4px 11px;
       font-size:13px;color:var(--sub)}
  .cap b{color:var(--ink);font-size:15px}
  .shot{width:100%;display:block;border:1px solid #ECEAF4;border-radius:8px}
  .detail{margin-top:16px}
  .desc{background:#fff;border:1px solid var(--line);border-left:4px solid var(--accent);
        border-radius:11px;padding:16px 19px;font-size:13.5px;line-height:2;color:#514F5C}
  .desc h3{margin:0 0 7px;font-size:16px;color:var(--ink)}
  .note{margin-top:16px;background:#fff;border:1px solid var(--line);border-radius:11px;
        padding:15px 19px;font-size:13px;color:#6A6775;line-height:2}
  .note b{color:var(--ink)}
</style>
</head>
<body>
<div class="wrap">
  <h1>工具栏边界 · 效果预览</h1>
  <p class="lead">现在工具栏是纯白，下面的画布也是近白，中间没有任何线，看着像粘在一起。
     下面 <b>5 种效果</b>都用你真实笔记的截图合成，图标和笔记内容一个像素没动，只改工具栏的边界。
     <b>点上面的按钮切换着看</b>，选一个告诉我就行。</p>

  <div class="seg" id="modes"></div>

  <div class="card">
    <div class="cap"><b id="capName"></b><span>编辑页上半部分 · 真实界面</span></div>
    <img class="shot" id="full" alt="整页效果">
    <div class="detail">
      <div class="cap"><b>边界细节放大</b><span>看工具栏下沿那条线和投影</span></div>
      <img class="shot" id="detail" alt="边界细节">
    </div>
  </div>

  <div class="desc"><h3 id="descName"></h3><div id="descText"></div></div>

  <div class="note">
    <b>这一轮只是预览，程序一个字都没改</b>，你手上的 0.9.9 完全不受影响。<br>
    确认方案之后我再改界面、重新打包给你安装；到时候版本号会跟着升一档。<br>
    四种新方案都<b>不动任何按钮的位置和大小</b>，只是给整条工具栏加线 / 加阴影 / 换底色，
    所以书写、一笔成型、导出这些功能都不会受影响。
  </div>
</div>
<script>
const DATA = __PAYLOAD__;
const P = DATA.plans, ORDER = DATA.order;
const modes = document.getElementById('modes');
ORDER.forEach((key, i)=>{
  const b = document.createElement('button');
  b.textContent = P[key].name;
  b.dataset.key = key;
  if(i===1) b.className='on';
  b.onclick = ()=>select(key);
  modes.appendChild(b);
});
function select(key){
  document.querySelectorAll('#modes button').forEach(b=>b.classList.toggle('on', b.dataset.key===key));
  const p = P[key];
  document.getElementById('capName').textContent = p.name + ' · ' + p.brief;
  document.getElementById('descName').textContent = p.name;
  document.getElementById('descText').textContent = p.desc;
  document.getElementById('full').src = p.full;
  document.getElementById('detail').src = p.detail;
}
select('soft');
</script>
</body>
</html>
"""


if __name__ == "__main__":
    main()
