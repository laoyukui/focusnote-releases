"""验证卡片区第一格虚线卡点开后能弹出「新建笔记… / 导入 PDF 批注」菜单。

跑法：python tools/newcard_menu_test.py   （会自己启动应用，用临时库，测完关闭）
"""
import os, subprocess, sys, tempfile, time
import uiautomation as auto

EXE = os.path.join(os.path.dirname(__file__), "..", "src", "FocusNote", "bin", "x64", "Debug",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
EXE = os.path.abspath(EXE)
LIB = os.path.join(tempfile.gettempdir(), "focusnote_check_lib")

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = LIB
env["FOCUSNOTE_FORCE_LICENSE"] = "paid"
proc = subprocess.Popen([EXE], env=env)
time.sleep(14)

win = auto.WindowControl(searchDepth=1, Name="KG笔记")
if not win.Exists(3):
    print("FAIL 窗口没起来")
    sys.exit(1)

# 虚线卡里的「新建笔记」标签
label = win.TextControl(searchDepth=12, Name="新建笔记")
print("找到新建卡文字:", label.Exists(2), label.BoundingRectangle if label.Exists(1) else None)
if not label.Exists(1):
    print("FAIL 没找到虚线卡")
    sys.exit(1)

r = label.BoundingRectangle
auto.Click(r.left + 20, r.top + 6)
time.sleep(1.2)

menu_note = auto.MenuItemControl(searchDepth=10, Name="新建笔记…")
menu_pdf = auto.MenuItemControl(searchDepth=10, Name="导入 PDF 批注")
print("菜单-新建笔记…:", menu_note.Exists(1), " 菜单-导入 PDF 批注:", menu_pdf.Exists(1))
print("OK" if menu_note.Exists(1) and menu_pdf.Exists(1) else "FAIL 菜单没弹出来")
proc.terminate()
