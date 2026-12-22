# 焦点笔记宣传演示视频：PIL 逐帧渲染 + ffmpeg 编码。
#   python tools/_make_promo_video.py
# 素材来自 tools/_capture_promo.py 抓的真实界面，配字幕与淡入淡出。
import json
import os
import subprocess

from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MAT = os.path.join(ROOT, "预览", "宣传素材")
OUT = os.path.join(ROOT, "发布", "焦点笔记-宣传演示.mp4")
FRAMES = os.path.join(os.environ["TEMP"], "fn-promo-frames")
AUD = os.path.join(os.environ["TEMP"], "fn-promo-audio")
FFMPEG = os.path.join(os.environ["APPDATA"],
                      "Python", "Python313", "site-packages", "imageio_ffmpeg",
                      "binaries", "ffmpeg-win-x86_64-v9.0.2.exe")

W, H = 1920, 1080
FPS = 24

FONT_REG = "C:/Windows/Fonts/msyh.ttc"
FONT_BOLD = "C:/Windows/Fonts/msyhbd.ttc"

# 品牌色（取自图标紫色）
PURPLE = (98, 86, 232)
PURPLE_DARK = (60, 50, 160)
INK = (32, 32, 48)
GRAY = (110, 110, 130)
BG = (248, 248, 252)
WHITE = (255, 255, 255)


def font(path, size):
    return ImageFont.truetype(path, size)


F_TITLE = font(FONT_BOLD, 92)
F_SUB = font(FONT_REG, 40)
F_HEAD = font(FONT_BOLD, 60)
F_BULLET = font(FONT_REG, 38)
F_SMALL = font(FONT_REG, 30)
F_ICON = font(FONT_BOLD, 150)


def text_w(draw, txt, f):
    b = draw.textbbox((0, 0), txt, font=f)
    return b[2] - b[0]


def rounded_bg(img, box, radius, fill):
    d = ImageDraw.Draw(img)
    d.rounded_rectangle(box, radius=radius, fill=fill)


def paste_fit(canvas, img, box, radius=24):
    """把素材等比缩放铺进 box（保持比例，居中，圆角裁切）。"""
    l, t, r, b = box
    bw, bh = r - l, b - t
    iw, ih = img.size
    scale = min(bw / iw, bh / ih)
    nw, nh = int(iw * scale), int(ih * scale)
    resized = img.resize((nw, nh), Image.LANCZOS)
    x = l + (bw - nw) // 2
    y = t + (bh - nh) // 2
    # 圆角遮罩
    mask = Image.new("L", (nw, nh), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, nw - 1, nh - 1), radius=radius, fill=255)
    canvas.paste(resized, (x, y), mask)


def base(color=BG):
    return Image.new("RGB", (W, H), color)


def intro(alpha):
    """片头：紫色底 + 图标方块 + 软件名 + 标语。"""
    img = base(PURPLE)
    d = ImageDraw.Draw(img)
    # 图标方块
    sq = 240
    x, y = (W - sq) // 2, 300
    d.rounded_rectangle((x, y, x + sq, y + sq), radius=52, fill=WHITE)
    # 用 BrandMark 当图标
    mark = Image.open(os.path.join(ROOT, "src", "FocusNote", "Assets", "BrandMark.png")).convert("RGBA")
    mark = mark.resize((200, 200), Image.LANCZOS)
    img.paste(mark, (x + 20, y + 20), mark)
    # 名称
    name = "焦点笔记"
    d.text(((W - text_w(d, name, F_TITLE)) // 2, 590), name, font=F_TITLE, fill=WHITE)
    slogan = "为老师和学生打造的手写笔记软件"
    d.text(((W - text_w(d, slogan, F_SUB)) // 2, 730), slogan, font=F_SUB, fill=(235, 232, 255))
    return fade(img, alpha)


def scene(img_path, head, bullets, alpha, index):
    """功能幕：左侧文字说明，右侧软件界面截图。"""
    img = base(BG)
    d = ImageDraw.Draw(img)
    # 顶部色条
    d.rectangle((0, 0, W, 10), fill=PURPLE)
    # 序号圆点
    d.ellipse((90, 96, 150, 156), fill=PURPLE)
    d.text((105, 104), str(index), font=F_SMALL, fill=WHITE)
    # 标题
    d.text((180, 100), head, font=F_HEAD, fill=INK)
    # 功能点
    yy = 200
    for b in bullets:
        d.ellipse((96, yy + 12, 110, yy + 26), fill=PURPLE)
        d.text((130, yy), b, font=F_BULLET, fill=(70, 70, 90))
        yy += 66
    # 底部小字
    tag = "焦点笔记 · 本地优先 · Surface Pen 手写优化"
    d.text((96, H - 70), tag, font=F_SMALL, fill=GRAY)
    # 右侧界面截图
    if img_path and os.path.exists(img_path):
        src = Image.open(img_path).convert("RGB")
        paste_fit(img, src, (760, 150, W - 70, H - 110), radius=20)
    return fade(img, alpha)


def outro(alpha):
    img = base(PURPLE)
    d = ImageDraw.Draw(img)
    lines = ["书写 · 批注 · 归档 · 点名", "一切教学内容，都在一台电脑上完成"]
    d.text(((W - text_w(d, lines[0], F_HEAD)) // 2, 420), lines[0], font=F_HEAD, fill=WHITE)
    d.text(((W - text_w(d, lines[1], F_SUB)) // 2, 540), lines[1], font=F_SUB, fill=(235, 232, 255))
    # 图标
    mark = Image.open(os.path.join(ROOT, "src", "FocusNote", "Assets", "BrandMark.png")).convert("RGBA")
    mark = mark.resize((160, 160), Image.LANCZOS)
    img.paste(mark, ((W - 160) // 2, 660), mark)
    name = "焦点笔记"
    d.text(((W - text_w(d, name, F_SUB)) // 2, 840), name, font=F_SUB, fill=WHITE)
    return fade(img, alpha)


def fade(img, alpha):
    if alpha >= 1:
        return img
    return Image.blend(base((0, 0, 0)), img, alpha)


def ease(t):
    """淡入淡出缓动：0→1→1→0。"""
    if t < 0.12:
        return t / 0.12
    if t > 0.88:
        return (1 - t) / 0.12
    return 1.0


def build():
    os.makedirs(FRAMES, exist_ok=True)
    # 场景定义：(素材, 标题, 功能点, 秒数)
    scenes = [
        (os.path.join(MAT, "01-首页.png"), "笔记与试卷，一目了然", [
            "按学期、按考试归档试卷和笔记",
            "缩略图一眼找到，文件夹自由排序",
        ], 4.5),
        (os.path.join(MAT, "02-手写笔迹.png"), "五种笔型，压感书写", [
            "书法笔 / 钢笔 / 圆珠笔 / 荧光笔 / 激光笔",
            "笔锋随力度自然变化，写完一键美化",
        ], 4.5),
        (os.path.join(MAT, "04-试卷批注原图.png"), "PDF 原卷批注", [
            "直接在原卷上圈画、写字、贴批注",
            "批注完成导出新 PDF，发给学生",
        ], 4.5),
        (os.path.join(MAT, "03-点名转盘.png"), "课堂点名转盘", [
            "随机抽取学生，扇形径向排列",
            "转起来带语音播报，提问分组都能用",
        ], 4.5),
        (os.path.join(MAT, "06-深色书写.png"), "护眼深色模式", [
            "夜间批改不刺眼",
            "纸张、笔迹、工具栏整体适配",
        ], 3.5),
    ]
    # 读旁白时间轴：每段画面停留时长 = 旁白长度，保证音画同步
    meta_path = os.path.join(AUD, "timeline.json")
    if os.path.exists(meta_path):
        meta = json.load(open(meta_path, encoding="utf-8"))
        durs = {s["key"]: s["dur"] for s in meta["segments"]}
        total_audio = meta["total"]
    else:
        durs, total_audio = {}, None
    timeline = [
        ("intro", durs.get("intro", 2.5)),
        *[("scene", i, s, durs.get(f"s{i}", s[3])) for i, s in enumerate(scenes)],
        ("outro", durs.get("outro", 2.5)),
    ]

    idx = 0
    for item in timeline:
        kind = item[0]
        if kind == "intro":
            dur = item[1]
            n = int(dur * FPS)
            for f in range(n):
                intro(ease(f / n)).save(os.path.join(FRAMES, f"{idx:05d}.png"))
                idx += 1
        elif kind == "outro":
            dur = item[1]
            n = int(dur * FPS)
            for f in range(n):
                outro(ease(f / n)).save(os.path.join(FRAMES, f"{idx:05d}.png"))
                idx += 1
        else:
            _, i, (path, head, bullets, _), dur = item
            n = int(dur * FPS)
            for f in range(n):
                scene(path, head, bullets, ease(f / n), i + 1).save(
                    os.path.join(FRAMES, f"{idx:05d}.png"))
                idx += 1
        print("rendered", kind, idx)

    total = idx
    print("total frames", total, "seconds", total / FPS)

    # ---- ffmpeg 合成：画面 + 7 段旁白（按时点延迟）+ 背景音乐 ----
    cmd = [FFMPEG, "-y", "-framerate", str(FPS),
           "-i", os.path.join(FRAMES, "%05d.png")]
    # 逐个输入旁白
    keys = ["intro", "s0", "s1", "s2", "s3", "s4", "outro"]
    seg = {s["key"]: s for s in meta["segments"]} if os.path.exists(meta_path) else {}
    for k in keys:
        cmd += ["-i", os.path.join(AUD, k + ".mp3")]
    music_idx = 1 + len(keys)
    cmd += ["-i", os.path.join(AUD, "music.wav")]

    # 滤镜：旁白按 start 延迟对齐，音乐整体压低 18dB 不盖人声
    filters, labels = [], []
    for j, k in enumerate(keys, start=1):
        start_ms = int(seg.get(k, {}).get("start", 0) * 1000)
        filters.append(f"[{j}:a]aresample=48000,adelay={start_ms}:all=1,volume=1.0[a{j}]")
        labels.append(f"[a{j}]")
    filters.append(f"[{music_idx}:a]aresample=48000,volume=0.12[bgm]")
    labels_all = "".join(labels) + "[bgm]"
    filters.append(f"{labels_all}amix=inputs={len(keys)+1}:duration=longest:dropout_transition=0:normalize=0,alimiter=limit=0.95[aout]")
    cmd += ["-filter_complex", ";".join(filters),
            "-map", "0:v", "-map", "[aout]",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "20",
            "-c:a", "aac", "-b:a", "160k", "-ac", "2",
            "-movflags", "+faststart", OUT]
    subprocess.run(cmd, check=True, capture_output=True)
    print("VIDEO:", OUT, os.path.getsize(OUT) // 1024 // 1024, "MB")


if __name__ == "__main__":
    build()
