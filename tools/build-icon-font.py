# 把 Fluent 图标字体裁剪成只含项目用到的字形，输出到程序资源目录。
# 新增图标时：在 GLYPHS 里补一行，然后重跑本脚本。
#   python tools/build-icon-font.py
import os
from fontTools import subset

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, "tools", "fonts", "FluentSystemIcons-Regular.ttf")
DST = os.path.join(ROOT, "src", "FocusNote", "Assets", "Fonts", "FluentIcons.ttf")

# 名称 -> 码点（来自 FluentSystemIcons-Regular.json）
# 2026-10-27：书法笔改 ink_stroke_24（一道粗细变化的笔触，正好表达横粗竖细）、
# 圆珠笔改 pen_24（斜握的圆珠笔），两者都回到图标字体，不再用 XAML Path 手绘。
# 粗细三档的波浪墨迹仍是 Path 手绘，不占字形。
#
# ⚠️ 0xE739（书法笔）和 0xE8D8（圆珠笔）的字形是**自绘**的，本脚本会把它们冲回
#    Fluent 原字形。重跑本脚本之后必须再跑 `python tools/make-pen-glyph.py`。
GLYPHS = {
    "paint_brush_24": 0xF593,       # 书法笔（宽头刷，XAML 里转 180° 让刷头朝下）
    "ink_stroke_24": 0xE739,        # 书法笔：自绘毛笔字形（make-pen-glyph.py 覆盖）
    "pen_24": 0xE8D8,               # 圆珠笔：自绘竖直笔身（make-pen-glyph.py 覆盖）
    "calligraphy_pen_24": 0xF253,   # 钢笔（钢笔尖）
    "edit_24": 0xF3DE,              # 备用：斜握铅笔
    "highlight_24": 0xF47D,         # 荧光笔
    "eraser_24": 0xE5E5,            # 橡皮
    "laser_tool_20": 0xEF1F,        # 激光笔
    "arrow_undo_24": 0xF19A,        # 撤销
    "arrow_redo_24": 0xF16F,        # 重做
    "delete_24": 0xF34D,            # 清空 / 回收站
    "add_24": 0xF10A,               # 放大
    "subtract_24": 0xEBD1,          # 缩小
    "add_circle_24": 0xF10D,        # 加一页
    "arrow_left_24": 0xF15C,        # 返回
    "arrow_download_24": 0xF151,    # 导出
    "more_horizontal_24": 0xE825,   # 更多
    "note_add_24": 0xF56F,          # 新建笔记
    "note_24": 0xF56C,              # 笔记
    "history_24": 0xF47F,           # 历史
    "archive_24": 0xF13A,           # 归档
    "search_24": 0xF690,            # 搜索
    "notebook_24": 0xF570,          # 全部笔记
    "folder_24": 0xF419,            # 文件夹
    "tag_24": 0xF77D,               # 标签
    "grid_24": 0xF463,              # 切换视图（网格）
    "list_24": 0xF4EE,              # 切换视图（列表）— 0.7.0 首页封面/列表双视图
    "text_sort_ascending_24": 0xED5B,  # 排序
    "home_24": 0xF481,              # 主页 / 面包屑
    "square_multiple_24": 0xF78C,   # 多标签
    "checkbox_checked_24": 0xF28E,  # 批量选择（首页右上角）
    "chevron_down_24": 0xF2A4,      # 下拉
    "chevron_right_24": 0xF2B1,     # 层级
    "document_text_24": 0xE558,     # 文档
    "document_pdf_24": 0xF3AD,      # PDF 文档
    "dismiss_24": 0xF36A,           # 关闭
    "timer_24": 0xF827,             # 计时（激光笔消失时间）
    "lasso_24": 0xF4C9,             # 套索工具（lasso_24_regular）
    "ruler_24": 0xF67D,             # 直尺工具（ruler_24_regular）
    "image_24": 0xF489,             # 图片工具（image_24_regular）
    "image_add_24": 0xF48C,         # 插入图片（image_add_24_regular）
    "crop_24": 0xF331,              # 裁剪图片（crop_24_regular）
    "wand_24": 0xEE38,              # 手写美化（魔法棒）
    "text_font_24": 0xF7E5,         # 美化字体选择
    "cloud_24": 0xF2E5,             # 备份与还原（百度网盘）
    "settings_24": 0xF6AA,          # 设置（左栏底部）
    "weather_moon_24": 0xF87E,      # 深色主题
    "weather_sunny_24": 0xF8A2,     # 浅色主题
    "layer_24": 0xF4CC,             # 图层（layer_24_regular）
    "eye_24": 0xE5F3,               # 图层可见（眼睛）
    "eye_off_24": 0xE5F6,           # 图层隐藏（闭眼）
    "arrow_up_24": 0xF19C,          # 图层上移
    "arrow_down_24": 0xF149,
    "calculator_24": 0xE233,          # 计算器（编辑页工具栏入口）
    "rotate_24": 0xE7AD,              # 套索/图形选中框的旋转手柄

    # 点名转盘（0.5.0）
    "people_24": 0xF5A9,              # 点名（编辑页工具栏入口）
    "speaker_2_24": 0xEB43,           # 重播语音
    "arrow_counterclockwise_24": 0xF140,  # 重置本轮
    "arrow_maximize_24": 0xF160,      # 放大全屏
    "arrow_minimize_24": 0xF166,      # 退出全屏

    # 导出侧栏（0.9.91）：工具栏右上角那颗图标，点开「导出与页面」侧栏。
    # 收起态带箭头（指向右侧面板 = 拉出来），展开态换成无箭头的纯面板。
    "panel_right_contract_24": 0xE8C3,
    "panel_right_24": 0xE8BE,
}

def main():
    os.makedirs(os.path.dirname(DST), exist_ok=True)
    opts = subset.Options()
    opts.name_IDs = ["*"]
    opts.name_legacy = True
    opts.name_languages = ["*"]
    opts.notdef_outline = True
    opts.recalc_bounds = True
    opts.drop_tables = []

    font = subset.load_font(SRC, opts)
    sub = subset.Subsetter(options=opts)
    sub.populate(unicodes=set(GLYPHS.values()))
    sub.subset(font)
    subset.save_font(font, DST, opts)
    print("in  ", os.path.getsize(SRC), "bytes")
    print("out ", os.path.getsize(DST), "bytes", DST)
    print("glyphs", len(GLYPHS))

main()
