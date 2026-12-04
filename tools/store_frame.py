# 把「新建笔记」弹窗截图做成商店用的 1920x1080 功能特写：
# 自动找到弹窗边界 -> 裁出来 -> 居中放到浅色底 + 柔和投影。
#
# 用法：python tools/store_frame.py <源png> <输出png>
import sys

from PIL import Image, ImageDraw, ImageFilter

BG = (243, 245, 244)          # 浅灰偏绿，和墨绿主色一家的中性底
SHADOW = (24, 40, 32)
TARGET = (1920, 1080)


def find_dialog_box(im):
    """靠"接近纯白的像素占比"找弹窗。
    不能用行/列平均亮度：弹窗上方的窗口区域被遮罩压暗后仍然偏亮（≈180），
    平均值会把那一整块也算进弹窗，裁出来顶部多一条空白。
    弹窗本体是白（245+），遮罩层压不到这么亮，按占比判断边界很干脆。"""
    g = im.convert("L")
    px = g.load()
    W, H = g.size
    STEP_X, STEP_Y = 6, 4
    WHITE = 233

    def ratio_cols(y):
        return sum(1 for x in range(0, W, STEP_X) if px[x, y] > WHITE) / len(range(0, W, STEP_X))

    def ratio_rows(x):
        return sum(1 for y in range(0, H, STEP_Y) if px[x, y] > WHITE) / len(range(0, H, STEP_Y))

    def span(profile):
        idx = [i for i, v in enumerate(profile) if v > 0.30]
        return idx[0], idx[-1]

    row_profile = [ratio_cols(y) for y in range(0, H, STEP_Y)]
    col_profile = [ratio_rows(x) for x in range(0, W, STEP_X)]

    y0, y1 = span(row_profile)
    x0, x1 = span(col_profile)
    return x0 * STEP_X, y0 * STEP_Y, x1 * STEP_X, y1 * STEP_Y


def main():
    src = sys.argv[1]
    out = sys.argv[2]

    im = Image.open(src).convert("RGB")
    x0, y0, x1, y1 = find_dialog_box(im)
    # 负值=内缩：弹窗自带的 1px 描边和贴边阴影裁进来会变成一圈黑框，
    # 往里收 3px 就干净了（圆角只被切掉极小一角，看不出来）
    pad = -3
    box = (max(0, x0 - pad), max(0, y0 - pad),
           min(im.width, x1 + pad), min(im.height, y1 + pad))
    card = im.crop(box)
    print("dialog box", box, "->", card.size)

    # 目标高度：留出上下各 90px 的呼吸位
    max_h = TARGET[1] - 180
    scale = min(max_h / card.height, (TARGET[0] - 240) / card.width)
    card = card.resize((int(card.width * scale), int(card.height * scale)), Image.LANCZOS)

    canvas = Image.new("RGB", TARGET, BG)
    cx = (TARGET[0] - card.width) // 2
    cy = (TARGET[1] - card.height) // 2

    # 柔和投影：同尺寸圆角矩形 -> 高斯模糊 -> 叠在卡片下面
    shadow = Image.new("L", TARGET, 0)
    sd = ImageDraw.Draw(shadow)
    sd.rounded_rectangle([cx + 4, cy + 14, cx + card.width + 4, cy + card.height + 18],
                         radius=18, fill=90)
    shadow = shadow.filter(ImageFilter.GaussianBlur(26))
    shade = Image.new("RGB", TARGET, SHADOW)
    canvas = Image.composite(shade, canvas, shadow.point(lambda v: int(v * 0.55)))

    # 内缩裁切顺手把弹窗原来的圆角切成了直角，这里补一个圆角遮罩。
    # ContentDialog 圆角 8 DIP，源图是 200% DPI，所以原图 16px，按缩放比折回来。
    radius = max(8, int(16 * scale))
    mask = Image.new("L", card.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        [0, 0, card.width - 1, card.height - 1], radius=radius, fill=255)

    canvas.paste(card, (cx, cy), mask)
    canvas.save(out)
    print("saved", out, TARGET, "radius", radius)

if __name__ == "__main__":
    main()
