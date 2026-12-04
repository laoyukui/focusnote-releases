# 一次性抓屏：全屏 BitBlt → 裁出指定矩形保存。
# 用法：python tools/one_shot.py <out.png> <left> <top> <right> <bottom>
# 单独进程跑（主脚本置过前台后同进程抓屏会全黑，原因未明，独立进程已验证可靠）。
import ctypes
import sys
from ctypes import wintypes

u = ctypes.windll.user32
g = ctypes.windll.gdi32
ctypes.windll.shcore.SetProcessDpiAwareness(2)

out = sys.argv[1]
l, t, r, b = (int(v) for v in sys.argv[2:6])

w, h = u.GetSystemMetrics(0), u.GetSystemMetrics(1)
hdc = u.GetDC(0)
mem = g.CreateCompatibleDC(hdc)
bmp = g.CreateCompatibleBitmap(hdc, w, h)
g.SelectObject(mem, bmp)
g.BitBlt(mem, 0, 0, w, h, hdc, 0, 0, 0x00CC0020)


class BMIH(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long), ("biPlanes", wintypes.WORD),
                ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long), ("biClrUsed", ctypes.c_long),
                ("biClrImportant", ctypes.c_long)]


bmi = BMIH(ctypes.sizeof(BMIH), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
buf = ctypes.create_string_buffer(w * h * 4)
g.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bmi), 0)

from PIL import Image

full = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1).convert("RGB")
box = (max(0, l), max(0, t), min(w, r), min(h, b))
full.crop(box).save(out)
print("one-shot saved", out, "box", box, "mean",
      round(sum(sum(p) for p in full.resize((48, 32)).getdata()) / (48 * 32 * 3), 1))
