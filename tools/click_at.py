# 往屏幕绝对坐标点一下（给自检用）。必须先 SetProcessDpiAwareness(2)，
# 否则 200% DPI 下传进去的是逻辑像素、点会偏一半屏。
# 用法：python tools/click_at.py <x> <y>
import ctypes
import sys
import time

u = ctypes.windll.user32
ctypes.windll.shcore.SetProcessDpiAwareness(2)

x, y = int(sys.argv[1]), int(sys.argv[2])
u.SetCursorPos(x, y)
time.sleep(0.15)
u.mouse_event(0x0002, 0, 0, 0, 0)   # LEFTDOWN
time.sleep(0.05)
u.mouse_event(0x0004, 0, 0, 0, 0)   # LEFTUP
print(f"clicked {x},{y}")
