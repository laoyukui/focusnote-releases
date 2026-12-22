# 生成《焦点笔记图文使用说明书》PDF。
# 输入：docs/说明书素材/截图/*.png（全部来自虚构演示库，不含用户文件）
# 输出：src/FocusNote/Assets/Help/焦点笔记-图文使用说明书.pdf
#       发布/焦点笔记-图文使用说明书.pdf
import base64
import io
import os
import shutil
import subprocess
import tempfile

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SHOTS = os.path.join(ROOT, "docs", "说明书素材", "截图")
OUT_PDF = os.path.join(ROOT, "src", "FocusNote", "Assets", "Help", "焦点笔记-图文使用说明书.pdf")
PUB_PDF = os.path.join(ROOT, "发布", "焦点笔记-图文使用说明书.pdf")
EDGE = r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"

# 物理像素裁剪框（截图是 2 倍屏 2880×1872）。只保留与讲解相关的区域。
CROPS = {
    "01-首页": (0, 0, 2880, 1840),
    "02-新建笔记": (840, 320, 2040, 1500),
    "04-手写笔迹": (0, 0, 2880, 1800),
    "05-调色盘": (1060, 240, 1820, 1160),
    "06-笔感设置": (860, 20, 1580, 600),
    "10-胶带": (0, 0, 2880, 1800),
    "11-PDF批注": (0, 0, 2880, 1800),
    "12-试卷库": (0, 0, 2880, 1800),
    "14-AI设置": (900, 400, 1980, 1450),
    "15-课件播放": (0, 0, 2880, 1800),
    "16-设置页": (0, 0, 2200, 1840),
    "17-备份还原": (820, 300, 2100, 1500),
    "18-点名转盘": (2050, 740, 2860, 1820),
    "19-深色书写": (0, 0, 2880, 1800),
}


def img(name):
    path = os.path.join(SHOTS, name + ".png")
    im = Image.open(path).convert("RGB")
    if name in CROPS:
        im = im.crop(CROPS[name])
    if im.width > 1400:
        im = im.resize((1400, round(im.height * 1400 / im.width)), Image.LANCZOS)
    buf = io.BytesIO()
    im.save(buf, "JPEG", quality=82, optimize=True)
    return "data:image/jpeg;base64," + base64.b64encode(buf.getvalue()).decode()


def figure(name, caption):
    return f'<figure><img src="{img(name)}"><figcaption>图：{caption}</figcaption></figure>'


CSS = """
@page { size: A4 portrait; margin: 14mm 13mm 16mm; }
* { box-sizing: border-box; }
body { font-family:"Microsoft YaHei","Segoe UI",sans-serif; font-size:10.2pt; line-height:1.62; color:#20242a; margin:0; }
h1 { font-size:21pt; color:#1c6b52; border-bottom:3px solid #1c6b52; padding-bottom:6px; margin:0 0 12px; }
h2 { font-size:13pt; color:#2c3e50; margin:16px 0 7px; }
h3 { font-size:11pt; color:#39495b; margin:12px 0 5px; }
p { margin:5px 0; }
ul,ol { margin:6px 0 8px; padding-left:22px; }
li { margin:3px 0; }
section { page-break-before: always; }
section.first { page-break-before: avoid; }
.cover { text-align:center; page-break-after:always; padding-top:52mm; }
.cover .mark { width:76px;height:76px;border-radius:20px;background:#1c6b52;color:white;
  font-size:38px;line-height:76px;margin:0 auto 22px;font-weight:bold; }
.cover h1 { font-size:32pt; border:none; color:#163d31; margin-bottom:8px; }
.cover .sub { font-size:15pt; color:#5b6b66; margin-bottom:30px; }
.cover .meta { font-size:10.5pt; color:#7a8883; margin-top:40px; }
.toc { columns:2; column-gap:16mm; font-size:10.5pt; }
.toc div { break-inside:avoid; margin:5px 0; }
figure { margin:9px 0 13px; page-break-inside:avoid; }
figure img { width:100%; border:1px solid #dfe4e2; border-radius:7px; display:block; }
figcaption { font-size:8.8pt; color:#78827e; margin-top:4px; text-align:center; }
.note { background:#eef6f2; border-left:4px solid #1c6b52; padding:8px 12px; border-radius:4px; margin:9px 0; }
.warn { background:#fff6e8; border-left:4px solid #d98a15; padding:8px 12px; border-radius:4px; margin:9px 0; }
table { width:100%; border-collapse:collapse; font-size:9.3pt; margin:8px 0; }
th,td { border:1px solid #dfe4e2; padding:5px 7px; text-align:left; vertical-align:top; }
th { background:#eef3f1; color:#26483d; }
code { background:#f0f2f1; border-radius:3px; padding:1px 4px; font-family:Consolas,monospace; font-size:9pt; }
.kbd { display:inline-block; min-width:19px; text-align:center; background:#f5f6f5; border:1px solid #cdd3d0;
  border-bottom-width:2px; border-radius:4px; padding:0 4px; font-size:8.5pt; }
.footer { margin-top:24px; padding-top:8px; border-top:1px solid #dfe4e2; font-size:8.5pt; color:#8a9490; }
"""


def build_html():
    parts = []
    parts.append("<!doctype html><html><head><meta charset='utf-8'><style>" + CSS + "</style></head><body>")

    # 封面
    parts.append("""
    <div class="cover">
      <div class="mark">焦</div>
      <h1>焦点笔记</h1>
      <div class="sub">图文使用说明书</div>
      <p>手写笔记 · PDF 批注 · 试卷管理 · AI 解题 · 课件播放</p>
      <div class="meta">版本 1.2.6　|　2026 年 12 月<br>本说明书全部截图使用虚构演示数据制作，不含任何真实笔记内容。</div>
    </div>
    """)

    # 目录
    parts.append("""
    <section class="first">
      <h1>目录与阅读说明</h1>
      <div class="toc">
        <div>01　快速开始：认识首页与编辑页</div>
        <div>02　笔记管理：新建、文件夹、标签、搜索</div>
        <div>03　手写工具箱：笔、橡皮、套索与辅助工具</div>
        <div>04　PDF 批注：导入、翻页、导出</div>
        <div>05　页面管理：留白、插页与换纸型</div>
        <div>06　AI 解题：圈题、解答、贴回笔记</div>
        <div>07　试卷库与试卷分析</div>
        <div>08　HTML 课件播放器</div>
        <div>09　课堂小工具：点名、计算器、电路图</div>
        <div>10　外观、备份与数据管理</div>
        <div>11　快捷键与常见问题</div>
      </div>
      <div class="note">这份说明书按“在哪点 → 会发生什么 → 用来干什么”的顺序写。每一节都配了软件真实界面的截图，截图里的笔记、班级、学生姓名都是为说明书专门造的演示数据。</div>
      <h2>三个不变的入口</h2>
      <ul>
        <li><b>首页左栏底部「使用说明」</b>：任何时候都能打开这份 PDF。</li>
        <li><b>试卷库左栏底部「使用说明」</b>：在试卷模块里也能查看。</li>
        <li><b>编辑页左上角「返回」右侧的书本图标</b>：正在写字时不用退回首页。</li>
      </ul>
      <p>设置页「关于」分组里也有一行「使用说明书」，效果相同。</p>
    </section>
    """)

    # 01 快速开始
    parts.append(f"""
    <section>
      <h1>01　快速开始：认识首页与编辑页</h1>
      {figure('01-首页', '首页：左栏是导航，右侧是笔记卡片；左下角是「使用说明」和「设置」')}
      <h2>首页四块区域</h2>
      <table>
        <tr><th>区域</th><th>能做什么</th></tr>
        <tr><td>左栏顶部</td><td>搜索框按标题即时过滤；下面依次是全部笔记、试卷库、试卷分析、HTML 课件、未分类、未标签、回收站。</td></tr>
        <tr><td>左栏中部</td><td>文件夹树和标签列表。文件夹可展开/收起，标题右侧的「＋」新建顶层文件夹。文件夹卡片右上角菜单里有「上移 / 下移」，顺序会保存。</td></tr>
        <tr><td>右侧卡片区</td><td>顶部「全部 / 笔记 / PDF」三个 Tab；右上角可切换封面视图 / 列表视图；第一格虚线卡是「新建」。</td></tr>
        <tr><td>左栏底部</td><td>「使用说明」打开本 PDF；「设置」里管主题、备份、AI Key、授权和更新。</td></tr>
      </table>
      <h2>进入编辑页</h2>
      <p>点任意笔记卡片即进入编辑页。顶部是标签栏（可开多本笔记，点右侧数字看全部标签页），第二行是工具栏，中间是纸张，右下角是页码与缩放浮岛。</p>
      <div class="note">写完后不用点保存：停笔约 0.6 秒会自动落盘，回到首页时封面缩略图也会刷新。</div>
    </section>
    """)

    # 02 笔记管理
    parts.append(f"""
    <section>
      <h1>02　笔记管理：新建、文件夹、标签、搜索</h1>
      {figure('02-新建笔记', '新建笔记弹窗：名称、保存位置、纸型、底色、封面一次选好')}
      <h2>新建一本笔记</h2>
      <ol>
        <li>在首页点第一张虚线「新建」卡，或左栏的「＋」入口。</li>
        <li>填标题；不填就用「未命名笔记」。</li>
        <li>选保存到的文件夹；纸型可选空白 / 横线 / 网格，底色可选米黄或纯白。</li>
        <li>封面可选自动色块或照片封面，点「创建」。</li>
      </ol>
      <h2>整理与查找</h2>
      <ul>
        <li><b>文件夹</b>：左栏「文件夹」行右侧「＋」建顶层文件夹；卡片右上角「⋯」里可重命名、删除、上移、下移。下移到底 / 上移到顶会自动置灰。</li>
        <li><b>标签</b>：笔记卡片菜单里加标签；左栏点标签即筛选。点「未标签」能找出还没归类的笔记。</li>
        <li><b>搜索</b>：左栏搜索框输入标题关键字，右侧卡片实时过滤。</li>
        <li><b>批量操作</b>：卡片区右上角「选择」进入多选，可批量移动、删除；回收站里可「清空回收站」。</li>
        <li><b>视图切换</b>：封面视图看缩略图，列表视图看标题 / 日期 / 页数，适合笔记多的时候。</li>
      </ul>
      <div class="warn">删除先进回收站，不是立刻彻底删除。真正清空回收站才会删掉数据。</div>
    </section>
    """)

    # 03 手写工具
    parts.append(f"""
    <section>
      <h1>03　手写工具箱：笔、橡皮、套索与辅助工具</h1>
      {figure('04-手写笔迹', '编辑页工具栏与纸张：示例笔迹由程序自动画出，非真实笔记')}
      <h2>工具栏工具一览</h2>
      <table>
        <tr><th>工具</th><th>快捷键</th><th>用途</th></tr>
        <tr><td>书法笔</td><td><span class="kbd">1</span></td><td>默认工具，斜切扁笔尖、横粗竖细，带压感。</td></tr>
        <tr><td>钢笔</td><td><span class="kbd">2</span></td><td>读压感、收笔带笔锋；再点一次已选中的钢笔图标，打开笔感设置。</td></tr>
        <tr><td>圆珠笔</td><td><span class="kbd">3</span></td><td>粗细恒定，没有压感，适合做标注。</td></tr>
        <tr><td>荧光笔</td><td><span class="kbd">4</span></td><td>宽头半透明，划重点不遮字。</td></tr>
        <tr><td>激光笔</td><td><span class="kbd">5</span></td><td>写字后到设定时间整批消失，不上屏保存；旁边按钮可选 1/3/5 秒。</td></tr>
        <tr><td>橡皮</td><td><span class="kbd">6</span></td><td>按笔迹擦除；再点一次已选中的橡皮图标选四档粗细。</td></tr>
        <tr><td>套索</td><td><span class="kbd">7</span></td><td>圈住一块笔迹后整体拖动或删除；圈题给 AI 解题也用它。</td></tr>
        <tr><td>胶带</td><td>—</td><td>在纸上拖出一段盖住墨迹，再点一下胶带掀开露出底下的字。</td></tr>
        <tr><td>图片</td><td><span class="kbd">8</span></td><td>点一下选中工具，再点一次弹文件框插入图片；选中图片后可拖动、缩放、旋转，点图片左上角的裁剪按钮可框选裁剪区域。</td></tr>
        <tr><td>图形</td><td><span class="kbd">9</span></td><td>点一下选中，再点一次选直线 / 矩形 / 圆、实线 / 虚线；拖出来就是墨迹。</td></tr>
        <tr><td>直尺</td><td><span class="kbd">L</span></td><td>独立开关，尺子可旋转，贴边画自动拉直。</td></tr>
      </table>
      {figure('05-调色盘', '色点：默认墨黑 / 朱红 / 靛蓝；点已选中的色点可换成任意颜色')}
      {figure('06-笔感设置', '钢笔笔感：出墨、压感、收笔笔锋都可以调')}
      <h2>颜色、粗细与笔感</h2>
      <ul>
        <li>工具栏三个色点是常用色。<b>点已选中的色点</b>弹调色盘，可把这一色位换成任意颜色，颜色会跟着当前笔走。</li>
        <li>三个圆点选细 / 中 / 粗；<b>点已选中的圆点</b>弹精确调节面板。</li>
        <li>钢笔笔感可压感、出墨、笔锋大小；书法笔保持原始手感，不提供这组参数。</li>
        <li>撤销 <span class="kbd">Ctrl</span>+<span class="kbd">Z</span>，重做 <span class="kbd">Ctrl</span>+<span class="kbd">Y</span>；撤销按钮旁边是重做。</li>
      </ul>
      {figure('10-胶带', '胶带：盖住答案，讲完再掀开')}
      <h2>其他编辑按钮</h2>
      <ul>
        <li><b>字体美化</b>：第一次点开启手写美化；再点选字体或还原手写。支持逐字、逐页美化。</li>
        <li><b>图层</b>：打开本页图层列表，可改可见性、上下层级。</li>
        <li><b>清空本页</b>：连文字、图片一起删，操作前会确认。</li>
        <li><b>缩放</b>：右下角 <span class="kbd">−</span> / 百分比 / <span class="kbd">+</span>，<span class="kbd">Ctrl</span>+滚轮或双指捏合也行；点百分比回 100%。</li>
      </ul>
    </section>
    """)

    # 04 PDF
    parts.append(f"""
    <section>
      <h1>04　PDF 批注：导入、翻页、导出</h1>
      {figure('11-PDF批注', 'PDF 作为底图打开，手写笔迹单独一层叠在页面上')}
      <h2>导入与阅读</h2>
      <ul>
        <li>首页右上角「导入 PDF」或把 PDF 直接拖进窗口；<span class="kbd">Ctrl</span>+<span class="kbd">O</span> 也能打开。</li>
        <li>PDF 原件会复制进笔记库，源文件删掉不影响使用。</li>
        <li>翻页用 <span class="kbd">PgUp</span> / <span class="kbd">PgDn</span>，或右下角页码框；滚轮滚动页面。</li>
        <li>工具栏「页面预览」只在 PDF 会话出现，可看所有页的缩略图并点击跳转。</li>
      </ul>
      <h2>批注与保存</h2>
      <ul>
        <li>选任意笔在 PDF 上写，笔迹存在独立层，不动原 PDF 文字。</li>
        <li>翻走再回来、关掉软件重开，批注都会自动恢复。</li>
        <li>套索可圈住批注整体移动或删除，也能圈题交给 AI 解答。</li>
      </ul>
      <h2>导出</h2>
      <ul>
        <li>工具栏右上角「导出与页面」图标打开右侧栏，可导出整本或选页。</li>
        <li>导出 PDF 时，原页面保持矢量（文字可选中），墨迹按所见位置叠加。</li>
        <li>选页弹窗里，手写笔记也会生成带墨迹的缩略图，不会是一片白纸。</li>
      </ul>
      <div class="note">纸质作业扫描件、电子课本、试卷都能当 PDF 打开；批注和原件一起进备份。</div>
    </section>
    """)

    # 05 页面管理
    parts.append("""
    <section>
      <h1>05　页面管理：留白、插页与换纸型</h1>
      <h2>右侧「导出与页面」栏</h2>
      <p>点工具栏最右侧面板图标拉出侧栏。栏顶显示当前是第几页，下面集中放本页操作：</p>
      <ul>
        <li><b>加一页</b>：在当前页后插入空白页；<b>删除本页</b>：删掉当前页；<b>换纸型</b>：空白 / 横线 / 网格切换。</li>
        <li><b>导出</b>：整本导出或只导选中页。</li>
        <li>多标签页时，顶部标签栏右侧数字按钮可列出所有打开的笔记，一键切换。</li>
      </ul>
      <h2>页面留白</h2>
      <p>工具栏「页面留白」按钮（图标是一张带空白边的纸）打开调整面板。拖八个手柄决定上、下、左、右各留多少：</p>
      <ul>
        <li>纸从四边往外长，留白区可以直接写字。</li>
        <li>可给当前页单独设置，也可一次套到整本笔记。</li>
        <li>留白区纸型可选横线或网格；新增页面也可继承这套留白。</li>
        <li>设置完保存，撤销 / 重做同样生效。</li>
      </ul>
      <div class="note">旧版“插入空白书写区”只能在纸上画一条线再插白纸，1.1.0 起换成这种四边留白，更接近纸质笔记的手感。</div>
    </section>
    """)

    # 06 AI
    parts.append(f"""
    <section>
      <h1>06　AI 解题：圈题、解答、贴回笔记</h1>
      {figure('14-AI设置', 'AI 解题设置：填一次 Key，选模型；Key 加密后只存本机')}
      <h2>第一次使用</h2>
      <ol>
        <li>打开「设置 → AI 解题设置」。</li>
        <li>填自己的 API Key（用自己账号的额度，Key 经 Windows DPAPI 加密存在本机，不上传）。</li>
        <li>选模型：默认 <code>deepseek-flash</code> 能读图、快且便宜；需要更强推理可开“先识图再解题”。</li>
        <li>点「测试连接」，再保存。</li>
      </ol>
      <h2>解题流程</h2>
      <ol>
        <li>在 PDF 或笔记页上用<b>套索</b>圈住题目。</li>
        <li>点圈选区域上的「AI 解答」。</li>
        <li>答案面板用 WebView2 + KaTeX 渲染，分式、根号、上下标都正常显示。</li>
        <li>点「贴到题目旁」，答案会截成一张图放进笔记；也可「复制文字」留原文。</li>
      </ol>
      <div class="warn">AI 解题需要网络，也依赖 WebView2 运行库（Win11 自带，Win10 多数已装）。没装时答案会退回纯文字，安装一次 Evergreen 版 WebView2 Runtime 即可。</div>
    </section>
    """)

    # 07 试卷
    parts.append(f"""
    <section>
      <h1>07　试卷库与试卷分析</h1>
      {figure('12-试卷库', '试卷以 PDF 形式打开，可以直接在上面批注')}
      <h2>试卷库</h2>
      <ul>
        <li>左栏点「试卷库」进入。右上角「导入试卷」，或直接把照片 / PDF 拖进来。</li>
        <li>多张照片会自动处理成扫描件并合成一份 PDF。</li>
        <li>左栏按<b>学期</b>分组；右侧可按科目筛选；试卷卡片菜单可改科目、年级、校区、标题。</li>
        <li>试卷能像普通 PDF 一样打开、批注；也能「搬到试卷分析」。</li>
      </ul>
      <h2>试卷分析</h2>
      <ol>
        <li>左栏点「试卷分析」，把试卷加进分析流程。</li>
        <li>程序识别题目、生成结构化报告（题目、分值、得分、错因）。</li>
        <li>报告可以在面板里手动改分、改文字；改完能回到试卷核对。</li>
        <li>报告可导出 PDF，连同试卷原件一起进备份。</li>
      </ol>
      <div class="note">试卷是独立的一套存储（学期 / 考试 / 试卷三层），不会混进普通笔记卡片；但备份时会一起打包。</div>
    </section>
    """)

    # 08 课件
    parts.append(f"""
    <section>
      <h1>08　HTML 课件播放器</h1>
      {figure('15-课件播放', '课件播放器：底部有笔、橡皮、手、颜色、粗细、撤销、清空、全屏')}
      <h2>加入与播放</h2>
      <ul>
        <li>左栏点「HTML 课件」，把 <code>.html</code> / <code>.htm</code> 文件拖进窗口即可加入课件库。</li>
        <li>点卡片播放；课件在独立 WebView2 里渲染，公式、动画、交互按钮都能用。</li>
        <li>底部工具条：<b>笔</b>在课件上直接写；<b>橡皮</b>擦掉笔迹；<b>手</b>把指针交回课件本身，用来点按钮、拖进度。</li>
        <li>颜色、粗细、撤销、清空、刷新、全屏都在同一条工具条上；<span class="kbd">F11</span> 切全屏，<span class="kbd">Esc</span> 退出。</li>
      </ul>
      <div class="warn">播放 HTML 课件需要 WebView2 运行库。软件首次播放时会检测，缺失会给出安装提示，不会白屏。</div>
    </section>
    """)

    # 09 课堂工具
    parts.append(f"""
    <section>
      <h1>09　课堂小工具：点名、计算器、电路图</h1>
      {figure('18-点名转盘', '点名转盘：名单来自示例班级，12 个名字都是演示数据')}
      <h2>随机点名</h2>
      <ul>
        <li>编辑页工具栏「点名」图标打开浮层，可拖动位置。</li>
        <li>点「名单」导入班级学生；支持多个班级切换。</li>
        <li>点「开始」转盘抽名字；可语音朗读、重播、重置本轮。</li>
        <li>点「放大」铺满画布，投屏时用；关掉浮层不会丢名单。</li>
      </ul>
      <h2>计算器</h2>
      <p>编辑页工具栏「计算器」图标打开，支持四则运算和括号，可拖动；关闭即清零，不写进笔记。</p>
      <h2>电路图（初中物理）</h2>
      <ul>
        <li>编辑页工具栏「画电路图」打开常驻小面板，选元件后在纸上拖一下，松手生成标准符号。</li>
        <li>导线自动横平竖直，并吸附到元件接线端。</li>
        <li>画出来的是真笔迹：能撤销、跟着笔记保存、导出 PDF 时一并输出。</li>
      </ul>
      <h2>深色书写</h2>
      {figure('19-深色书写', '深色主题下纸面变深灰、笔迹自动提亮，长时间投影更舒服')}
      <p>在「设置 → 外观」切深色 / 浅色 / 跟随系统。深色只影响屏幕，导出 PDF 仍是白纸。</p>
    </section>
    """)

    # 10 设置备份
    parts.append(f"""
    <section>
      <h1>10　外观、备份与数据管理</h1>
      {figure('16-设置页', '设置页：外观、书写、数据、AI、授权、关于；底部新增「使用说明书」')}
      <h2>设置页里有什么</h2>
      <ul>
        <li><b>外观</b>：跟随系统 / 浅色 / 深色。</li>
        <li><b>书写</b>：一键成型（写出直线 / 矩形 / 圆 / 三角形并可调大小）。</li>
        <li><b>数据</b>：备份与还原。</li>
        <li><b>AI 解题</b>：Key、模型、两阶段解题开关。</li>
        <li><b>授权</b>：查看授权状态、恢复购买。</li>
        <li><b>关于</b>：版本号、笔记库路径、使用说明书、检查更新。</li>
      </ul>
      {figure('17-备份还原', '备份与还原：把整个库打成一个包放进你指定的目录')}
      <h2>备份与还原</h2>
      <ol>
        <li>在备份面板「更改」选一个目录。指向网盘同步空间就自动上云；指向 U 盘就是本地备份。</li>
        <li>勾选是否连 PDF 原件一起备份。只备笔记数据会快很多，但换电脑后 PDF 需要手动找回。</li>
        <li>点「立即备份」生成包；还原时选中包，软件会先留一份安全副本再覆盖。</li>
        <li>可开自动备份，间隔 5–120 分钟，保留最近 N 份。</li>
      </ol>
      <h2>数据放在哪里</h2>
      <p>笔记库默认在 <code>%LOCALAPPDATA%\\FocusNote\\library</code>：</p>
      <ul>
        <li><code>index.json</code> 笔记索引，<code>folders.json</code> 文件夹树；</li>
        <li><code>notes\\*.fnote</code> 每页笔迹，<code>pdfs\\*.pdf</code> 导入的 PDF 副本；</li>
        <li><code>settings.json</code> 本机偏好，<code>roster.json</code> 班级名单。</li>
      </ul>
      <div class="note">卸载软件不会删笔记库。换电脑时装好软件，再用备份包还原即可。</div>
    </section>
    """)

    # 11 FAQ
    parts.append("""
    <section>
      <h1>11　快捷键与常见问题</h1>
      <h2>常用快捷键</h2>
      <table>
        <tr><th>按键</th><th>作用</th><th>按键</th><th>作用</th></tr>
        <tr><td><span class="kbd">1</span>–<span class="kbd">9</span></td><td>切换书法笔 / 钢笔 / 圆珠笔 / 荧光笔 / 激光笔 / 橡皮 / 套索 / 图片 / 图形</td><td><span class="kbd">L</span></td><td>直尺开关</td></tr>
        <tr><td><span class="kbd">Ctrl</span>+<span class="kbd">Z</span></td><td>撤销</td><td><span class="kbd">Ctrl</span>+<span class="kbd">Y</span></td><td>重做</td></tr>
        <tr><td><span class="kbd">Ctrl</span>+<span class="kbd">O</span></td><td>打开 PDF</td><td><span class="kbd">Ctrl</span>+<span class="kbd">E</span></td><td>导出整本</td></tr>
        <tr><td><span class="kbd">PgUp</span> / <span class="kbd">PgDn</span></td><td>上一页 / 下一页</td><td><span class="kbd">Ctrl</span>+滚轮</td><td>缩放页面</td></tr>
        <tr><td><span class="kbd">F11</span></td><td>课件全屏</td><td><span class="kbd">Esc</span></td><td>退出课件全屏</td></tr>
      </table>
      <h2>常见问题</h2>
      <table>
        <tr><th>问题</th><th>怎么办</th></tr>
        <tr><td>笔写起来有延迟</td><td>换用圆珠笔试试；钢笔可在笔感设置里调低出墨 / 压感。软件默认开启实时笔锋渲染。</td></tr>
        <tr><td>重开笔记批注不见了</td><td>确认没有在“清空本页”后直接关窗；批注会在停笔约 0.6 秒后落盘。极端情况下可从备份还原。</td></tr>
        <tr><td>导出的 PDF 没有字</td><td>检查导出时选的是“带批注 PDF”；只导出笔记数据时不会带 PDF 原件。</td></tr>
        <tr><td>AI 解题没反应</td><td>先确认 Key 已填且网络可用，再用「测试连接」；答案面板需要 WebView2 运行库。</td></tr>
        <tr><td>课件播放白屏</td><td>安装 Microsoft Edge WebView2 Runtime（Evergreen 版），重开软件。</td></tr>
        <tr><td>文件夹顺序乱了</td><td>1.2.5 起顺序按你调的保存；在文件夹菜单里用「上移 / 下移」重新排一次即可。</td></tr>
        <tr><td>找不到说明书</td><td>首页 / 试卷库左栏底部，编辑页标签栏书本图标，或设置 → 关于 → 使用说明书。</td></tr>
      </table>
      <div class="footer">焦点笔记 1.2.6 · 图文使用说明书　|　所有截图均使用专门构造的虚构演示数据，不含真实用户笔记、班级或学生信息。</div>
    </section>
    """)

    parts.append("</body></html>")
    return "".join(parts)


def main():
    html = build_html()
    tmpdir = tempfile.mkdtemp(prefix="fn-manual-")
    html_path = os.path.join(tmpdir, "manual.html")
    with open(html_path, "w", encoding="utf-8") as f:
        f.write(html)

    os.makedirs(os.path.dirname(OUT_PDF), exist_ok=True)
    os.makedirs(os.path.dirname(PUB_PDF), exist_ok=True)

    url = "file:///" + html_path.replace("\\", "/")
    cmd = [EDGE, "--headless=new", "--disable-gpu", "--no-pdf-header-footer",
           "--virtual-time-budget=8000", f"--print-to-pdf={OUT_PDF}", url]
    subprocess.run(cmd, check=True, timeout=180)
    shutil.copyfile(OUT_PDF, PUB_PDF)
    print("PDF:", OUT_PDF, os.path.getsize(OUT_PDF), "bytes")
    print("copy:", PUB_PDF)
    shutil.rmtree(tmpdir, ignore_errors=True)


if __name__ == "__main__":
    main()
