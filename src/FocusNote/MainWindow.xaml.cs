using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using WinRT;
using Windows.Foundation;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using StoredLayer = FocusNote.Services.NoteStore.StoredLayer;

namespace FocusNote;

public enum ToolKind
{
    /// <summary>钢笔：带压感，笔迹随力度变粗细。</summary>
    Pen,

    /// <summary>书法笔：圆头椭圆笔尖 2:1 +45°（0.9.86 起照 Inkodo），粗细恒定。</summary>
    Calligraphy,

    /// <summary>圆珠笔：不读压感，粗细恒定，线偏细。</summary>
    Ballpoint,

    Highlighter,
    Eraser,

    /// <summary>激光笔：能写字的临时笔迹，到设定时间整批消失，不落盘。</summary>
    Laser,

    /// <summary>
    /// 套索：圈住一块笔迹，整体拖动或删除。
    /// 它不写墨迹——这个模式下所有页的 InkPresenter 都不吃笔，指针交给页面里的套索层。
    /// </summary>
    Lasso,

    /// <summary>
    /// 图片：选中插入的图片后拖动、拉伸四角缩放、拖顶部圆点旋转。
    ///
    /// 和套索一样摘掉墨迹输入（笔当普通指针用），否则 InkPresenter 会把笔全吃掉，
    /// 一根手指都落不到图片上的手柄上。
    /// </summary>
    Image,

    /// <summary>
    /// 图形：画直线 / 矩形 / 圆形（可选虚线）。和图片工具一样摘掉墨迹输入，
    /// 把笔当普通指针交给视口，按下→拖动→抬起时用程序生成墨迹笔迹提交进活动层——
    /// 这样图形和手写笔画一样能保存、能导出 PDF、能撤销。
    /// </summary>
    Shape,

    /// <summary>
    /// 文本框（1.8.17）：在纸面上点一下放一个输入框，用键盘 / 输入法直接打字，
    /// 回车或点框外提交成页面上的 <see cref="TextObject"/>。
    /// 和套索 / 图片一样摘掉墨迹输入（笔当普通指针用，点纸面才收得到事件）。
    /// </summary>
    Text,

    /// <summary>
    /// 胶带（0.9.29）：在纸上拖出一段胶带盖住墨迹，再点一下掀开。
    ///
    /// <para>它不写墨迹、也不改墨迹 —— 只是盖在墨迹上面的一层贴纸。
    /// 和套索 / 图片 / 图形一样摘掉整页的笔输入，笔退化成普通指针，
    /// 贴和掀都在视口的指针逻辑里按几何判定（见 MainWindow.Tape.cs）。</para>
    /// </summary>
    Tape
}

/// <summary>首页左栏的筛选维度。</summary>
internal enum HomeFilter
{
    All,
    Unfiled,
    Untagged,
    Trash,
    Folder,
    Tag
}

/// <summary>首页卡片的排序方式（1.3.0 起可在筛选栏右侧切换）。</summary>
internal enum HomeSort
{
    Recent,
    Name,
    Created
}

public sealed partial class MainWindow : Window
{
    // ==================== 页面模型 ====================

    /// <summary>
    /// 一页纸。每页有自己独立的 InkCanvas，所以墨迹坐标天然是「页内坐标」，
    /// 不需要在保存/导出时做任何跨页平移——这是连续滚动能做到简单的关键。
    ///
    /// 但 InkCanvas 本身很重（每建一个都要初始化一整套 InkPresenter）。
    /// 一本 200 页的 PDF 全建出来要好几秒，表现就是「点进卡片没反应」。
    /// 所以 InkCanvas 改成按需创建：先只摆好空纸，滚到附近才补上墨迹层。
    /// </summary>
    private sealed class PageView
    {
        /// <summary>
        /// 页号。删页 / 插页之后整本要重排，所以这里不是 init：
        /// 一旦允许页序变化，Index 就必须可写，否则 PageInk 和页面会错位。
        /// </summary>
        public int Index { get; set; }

        /// <summary>这一页的纸张样式：blank 空白 / lined 横线 / grid 网格。PDF 页恒为 blank。</summary>
        public string Paper { get; set; } = PaperKind.Grid;

        /// <summary>
        /// 纸张底色：cream 米黄 / white 纯白。整本一个颜色，来自 <see cref="NoteEntry.Tint"/>，
        /// 换底色时把每一页的这个字段一起改掉（底图按它出）。
        /// </summary>
        public string Tint { get; set; } = PaperTint.Default;

        /// <summary>
        /// 纸张本体那块「底色板」（Frame 最底下那层 Border）。
        ///
        /// <para>
        /// 有底纹的页被底图整张盖住，看不见它；它真正露出来的是两处——
        /// ① 空白纸（没有底图）；② 插了空白书写区之后底图断开的那条缝。
        /// 所以底色必须写在这一层上：只改底图的话，米黄笔记本插一条空白就会露出白杠。
        /// </para>
        /// </summary>
        public Border? PaperBase { get; set; }

        /// <summary>
        /// 右上角的「⋯」按钮。点开是本页的页操作菜单（插入 / 删除 / 换纸）。
        /// 挂在 Frame 顶层（ZIndex 80），不在墨迹合成层之上——
        /// 用户在角上写字时墨迹会盖住它，这是 InkCanvas 的固有限制，接受。
        /// </summary>
        public Button? MenuButton { get; set; }

        /// <summary>菜单按钮的反向缩放：页面缩放时按钮屏幕尺寸不变，不然 35% 时点不到。</summary>
        public ScaleTransform? MenuScale { get; set; }

        /// <summary>纸张本体（白底 + 方格/PDF 底图 + 墨迹 + 激光）。</summary>
        public Grid Frame { get; init; } = null!;

        /// <summary>投影载体。必须是独立元素，阴影精灵画在它自身上面而不是纸面上。</summary>
        public Border Shadow { get; init; } = null!;

        /// <summary>0.9.69：视口外的页被折叠了（页面属性仍在，随时能放回来）。</summary>
        public bool VirtualHidden { get; set; }

        /// <summary>
        /// PDF 底图（第 0 片，页顶那段）。页面上没有空白带时它就是整页底图。
        ///
        /// <para>
        /// ⚠️ 它现在在 <see cref="BackDrop"/> 里面，不再是 Frame 的直接子元素 ——
        /// 所有「图层插在底图之后」的地方都要用 <see cref="BackDrop"/> 定位，别再用它。
        /// </para>
        /// </summary>
        public Image Background { get; init; } = null!;

        /// <summary>
        /// 底图承载层（ZIndex 0）。插入空白书写区之后，一页的 PDF 底图会被切成好几片
        /// 分别摆在不同高度（见 <see cref="BackSlices"/>），所以需要一个容器统一当锚点。
        /// </summary>
        public Canvas BackDrop { get; init; } = null!;

        /// <summary>
        /// 这一页「原封不动」时的高度（PDF 显示高度 / 空白页高度，DIP）。
        /// 插了空白带之后 <see cref="H"/> = BaseH + 各带高度之和。
        /// </summary>
        public double BaseH { get; set; }

        /// <summary>
        /// 本页插入的空白书写区。坐标是**原始坐标**（未插空白时的页内 Y），
        /// 页面坐标要靠 <see cref="PageBand.ToPageY"/> 换算。
        /// </summary>
        public List<PageBand> Bands { get; } = [];

        /// <summary>
        /// 底图切片：<see cref="Background"/> 是第 0 片，这里放第 1..n 片（可为空）。
        /// 每片都是同一张位图的不同区段（用 Clip 裁出来），所以不额外占显存。
        /// </summary>
        public List<Image> BackSlices { get; } = [];

        /// <summary>墨迹层（当前活动层的 InkCanvas 快捷引用）。为 null 表示还没建。</summary>
        public InkCanvas? Ink { get; set; }

        /// <summary>
        /// 激光笔专用墨迹层（ZIndex 15，压在普通墨迹之上、美化文字之下）。
        ///
        /// <para>
        /// 为什么激光笔要单独一层：淡出只能靠改**元素的 Opacity**。
        /// 改 <c>InkStroke.DrawingAttributes</c> 是没用的——InkPresenter 把墨迹光栅化缓存了，
        /// 属性改了读得回来，但画面一个像素都不会变（0.4.8 实测：alpha 252→2，截屏差异为 0）。
        /// 整笔一起淡出又必须只影响激光笔迹，不能连普通笔迹也一起透明，所以非分一层不可。
        /// </para>
        ///
        /// <para>顺带的好处：激光笔迹物理隔离，不可能漏进存档 / 导出 / 撤销栈。</para>
        /// </summary>
        public InkCanvas? LaserInk { get; set; }

        /// <summary>
        /// 激光笔的「光晕 + 白芯」画在这上面（0.9.13）。
        ///
        /// <para>
        /// 为什么不用 InkPresenter 画：普通墨迹**完全不吃 Color 的 alpha**，
        /// 连 DrawAsHighlighter 也一样 —— 实测 alpha 0.05~0.22 全按不透明渲染，
        /// 叠几层就是一坨实心红（0.4.9「12 层叠成红色塑料管」的真凶）。
        /// 墨迹层的透明度只能整层一起改，做不到「外圈淡、内圈亮」。
        /// 所以湿墨那一下仍由 InkPresenter 收（笔才跟手），抬笔后转成 XAML 描边：
        /// 每层一个 Path，颜色带 alpha，宽度往外递增，白芯压最上面。
        /// </para>
        /// </summary>
        public Canvas? LaserGlowLayer { get; set; }

        /// <summary>这一页的图层。至少一个。第 0 层是「图层 1」，写盘时按这里顺序叠回。
        /// 隐藏层（Visible=false）的容器仍在、笔迹仍在，只是切了 Visibility 不参与命中。
        /// </summary>
        public List<InkLayer> Layers { get; } = [];

        /// <summary>当前活动层下标。新笔迹、橡皮、套索都只作用于这一层。</summary>
        public int ActiveLayerIndex { get; set; }

        /// <summary>纸张本体上的滚动/自救指针事件是否已挂过（每页一次，不能每个图层重复挂）。</summary>
        public bool FrameWired { get; set; }

        public double W { get; set; }
        public double H { get; set; }

        /// <summary>
        /// 原纸宽度（PDF 页宽 / 纸张宽，DIP），**不含**四边留白。
        /// 底图、导出时的原页、AI 圈选取图都按这个宽度换算，页面本身则是 W = BaseW + L + R。
        /// </summary>
        public double BaseW { get; set; }

        /// <summary>
        /// 四边留白（1.1.0「页面留白」）。内容（印刷页 + 批注）整体按 (L, T) 偏移。
        /// 与 <see cref="Bands"/>（旧空白书写区）互不影响，各自的偏移叠加。
        /// </summary>
        public PageMargin Margin { get; set; } = PageMargin.None;

        /// <summary>
        /// 留白区的纸型：空白 / 横线 / 方格。只对 PDF 页有意义 ——
        /// 空白笔记的整页本来就是纸纹，留白区跟着纸纹长出去就够了。
        /// </summary>
        public string MarginPaper { get; set; } = PaperKind.Blank;

        /// <summary>
        /// 留白区纹样（上 / 下 / 左 / 右各一块，只对「PDF 页 + 留白不为 0 + 纸型不是空白」建）。
        /// WinUI 的 Clip 只能裁矩形，所以不做「整页挖洞」，直接按四条边切块摆。
        /// </summary>
        public List<Image> MarginPatterns { get; } = [];

        /// <summary>这一页有没有 PDF 底图。决定留白区要不要单独铺纹样。</summary>
        public bool IsDocPage { get; set; }

        public bool HasMargin => !Margin.IsZero;

        /// <summary>按原纸尺寸 + 四边留白 + 旧空白带重算页面尺寸。</summary>
        public void SyncSize()
        {
            W = BaseW + Margin.SumX;
            H = BaseH + Margin.SumY + PageBand.Total(Bands);
        }

        /// <summary>在长条画布里的纵向起点（DIP）。</summary>
        public double Top { get; set; }

        public bool BitmapRequested { get; set; }
        public bool HasBitmap { get; set; }

        /// <summary>这张位图是按多大缩放渲染的。放大后不够清晰就按新倍率重画。</summary>
        public double BitmapZoom { get; set; }

        /// <summary>
        /// 当前底图/纸底色板是按哪个主题生成的（0.9.54）。切主题时据此跳过无谓重画 ——
        /// 连着切几次主题若每次都重新分配一张 1320×1868 的位图，合成层会被推到 0xC000027B。
        /// </summary>
        public bool? PaperDark { get; set; }

        // ---- 视口高清补丁（MainWindow.Tile.cs）：6.5 倍以上才有 ----

        /// <summary>补丁图层，压在整页位图（默认 0）之上、图片层（5）之下。懒建。</summary>
        public Image? Patch { get; set; }

        /// <summary>补丁位图的 SoftwareBitmapSource。随补丁一起建/还。</summary>
        public SoftwareBitmapSource? PatchSource { get; set; }

        public bool PatchRequested { get; set; }

        /// <summary>渲染补丁时的像素密度（每内容 DIP 几个像素）。0 = 当前没有补丁。</summary>
        public double PatchScale { get; set; }

        /// <summary>补丁覆盖的区域（内容坐标）。判断「还盖不盖得住」用。</summary>
        public double PatchLeft { get; set; }
        public double PatchTop { get; set; }
        public double PatchW { get; set; }
        public double PatchH { get; set; }

        /// <summary>
        /// 套索层：套索轨迹、选中框、删除按钮都画在这上面。
        /// 它在墨迹层之上（ZIndex），平时 Collapsed 不参与命中。
        /// </summary>
        public Canvas? Lasso { get; set; }

        /// <summary>
        /// 文字层：手写美化后的文字对象。压在墨迹之上（ZIndex 55，仅低于套索），
        /// 但平时 IsHitTestVisible=false，笔会直接穿过去写字；
        /// 只有橡皮模式下才接命中——擦到文字块就把整块删掉。
        /// </summary>
        public Canvas? TextLayer { get; set; }

        /// <summary>
        /// 图片层（ZIndex 5）：插进来的图片画在这里，压在纸面底纹之上、墨迹之下，
        /// 所以能在图上写字。容器本身 IsHitTestVisible=false，
        /// 命中和拖动全在视口的指针逻辑里做（墨迹层不接笔时事件才到得了那儿）。
        /// </summary>
        public Canvas? ImageLayer { get; set; }

        /// <summary>这一页的图片对象，与 ImageLayer 里的子元素一一对应。</summary>
        public List<ImageObject> Images { get; } = [];

        /// <summary>图片对象 → 它在 ImageLayer 里的容器。改尺寸/角度时直接改元素属性。</summary>
        public Dictionary<ImageObject, Grid> ImageNodes { get; } = [];

        /// <summary>
        /// 胶带层（ZIndex 56）：只画两样东西 —— 拖动时的虚线预览框、以及「已掀开」
        /// 那段胶带的虚线轮廓。盖着的胶带本身是墨迹（见 MainWindow.Tape.cs 顶部说明）。
        /// 容器恒不吃指针，命中和拖动都在视口里按几何判定。
        /// </summary>
        public Canvas? TapeLayer { get; set; }

        /// <summary>这一页的胶带对象，与 TapeLayer 里的子元素一一对应。</summary>
        public List<TapeObject> Tapes { get; } = [];

        /// <summary>胶带对象 → 它在 TapeLayer 里的虚线轮廓（只对「已掀开」的胶带有值）。</summary>
        public Dictionary<TapeObject, Rectangle> TapeNodes { get; } = [];

        /// <summary>
        /// 选中图片时的外框 / 四角缩放手柄 / 顶部旋转手柄（ZIndex 70）。
        /// 纯装饰：IsHitTestVisible=false，命中判定按几何算，免得抓手柄和抓图打架。
        /// </summary>
        public Canvas? ImageEditLayer { get; set; }

        /// <summary>这一页的文字对象。与 TextLayer 里的子元素一一对应。</summary>
        public List<TextObject> Texts { get; } = [];
        /// <summary>
        /// 文字对象 → 它在 TextLayer 里的那个 TextBlock。
        /// 套索拖动 / 缩放时要实时改字号和位置，靠它改属性就够了，不用整页重建。
        /// </summary>
        public Dictionary<TextObject, TextBlock> TextNodes { get; } = [];

        /// <summary>
        /// 用户点过「还原手写」的笔画 id。自动美化时这些行跳过。
        /// 不记的话：刚把字改回手写、顺手补两笔 → 整页又被打回文字，用户会以为按钮没用。
        /// 手动套索美化不看这份清单（那是明确的意图）。
        /// </summary>
        public HashSet<uint> RestoredIds { get; } = [];

        /// <summary>
        /// 已经跑过一轮自动美化判定的笔画 id（0.9.18）。
        ///
        /// <para>
        /// 自动美化一直是「整页重新识别」的：只要抬笔，就把容器里**所有**墨迹再送去识别一遍。
        /// 后果是写完一行没被美化（公式、字数不够、笔画数不对…），接着在别处写字时，
        /// 这一行又会被重新识别一次，而识别器对同一批潦草笔迹给出的结果并不稳定 ——
        /// 现场就是把学生手写的「v甲 = s甲/t甲」认成「墀 遹 坤 泣」四个汉字直接替换掉了，
        /// 原稿被吃掉、还变成一堆不相干的字。
        /// </para>
        ///
        /// <para>
        /// 记下这份清单之后，自动美化只对**新写的笔画**生效，老墨迹原地不动 ——
        /// 也就是「各自独立」：一行没美化就永远是手写，直到用户自己用套索圈它。
        /// </para>
        ///
        /// <para>
        /// 关闭美化再打开会清空（那是用户明确要求把整页重新处理一遍）；
        /// 撤销 / 删除让集合里出现过期 id 时，每轮会按容器现状重整一次，不会越攒越大。
        /// </para>
        /// </summary>
        public HashSet<uint> BeautifySettled { get; } = [];

        /// <summary>
        /// 「一笔成型」的缩放框层（ZIndex 65）：虚线外框 + 四角圆点。
        /// 懒建，每页一个；圆点可命中（笔和手指都能拖），外框纯装饰。
        /// 详见 MainWindow.Snap.cs。
        /// </summary>
        public Canvas? SnapLayer { get; set; }

        public InkContainer? Container => Ink?.InkPresenter.StrokeContainer;
    }

    /// <summary>
    /// 一页里的一个图层。每个图层一个懒建的 InkCanvas，
    /// 只有「当前活动层」的 InkCanvas 会接到 <see cref="PageView.Ink"/> 上供现有写入/擦除/撤销复用。
    /// </summary>
    private sealed class InkLayer
    {
        /// <summary>全局唯一（Guid），撤销栈据此定位图层，不按下标（层删了会错位）。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string Name { get; set; } = "";

        public bool Visible { get; set; } = true;

        /// <summary>这个图层的墨迹层。为 null 表示还没建（懒建，和整页 InkCanvas 一个策略）。</summary>
        public InkCanvas? Ink { get; set; }

        /// <summary>这个图层的存档墨迹是否已装进容器。</summary>
        public bool InkLoaded { get; set; }

        /// <summary>
        /// 还没落到笔迹上的留白偏移（1.1.0）。
        ///
        /// <para>改留白时这一层可能压根没装进画布（远处页的懒加载）。容器里的笔迹
        /// 挪不动，存档里的 ISF 又是「旧坐标」——直接丢下不管，等滚到那一页时
        /// 笔迹就会停在原处、和印刷内容错开一整块留白。所以欠着，装层的时候一次补上。</para>
        /// </summary>
        public double PendingDx { get; set; }
        public double PendingDy { get; set; }

        public InkContainer? Container => Ink?.InkPresenter.StrokeContainer;
    }

    /// <summary>
    /// 一个打开中的文档。每个会话持有自己的一整组 PageView（各自带 InkCanvas），
    /// 切标签时只是把它的画布挂到 PagesHost 上，墨迹不用来回序列化，切页也没有卡顿。
    /// </summary>
    private sealed class EditorSession
    {
        public required NoteEntry Entry { get; init; }
        public PdfDocument? Doc { get; init; }

        /// <summary>每页墨迹的 ISF 备份。只有画过的页会被更新，用来落盘。</summary>
        public List<byte[]?> PageInk { get; set; } = [];

        /// <summary>
        /// 每页的图层数据（纯数据形态，落盘/读盘用；运行时以 PageView.Layers 为准）。
        /// 与 <see cref="PageInk"/> 的关系：v4 前两者一一对应（每页一个 ISF = 单图层）；
        /// 升级后 PageInk 退化为「当前活动层的缓存」，真正落盘读的是这一份。
        /// </summary>
        public List<List<StoredLayer>> PageLayers { get; set; } = [];

        /// <summary>每页文字对象的备份（手写美化）。没美化的页存空列表。</summary>
        public List<List<TextObject>> PageTexts { get; set; } = [];

        /// <summary>每页图片对象的备份（打开时用；落盘时以 PageView.Images 为准）。</summary>
        public List<List<ImageObject>> PageImages { get; set; } = [];

        /// <summary>每页胶带的备份（打开时用；落盘时以 PageView.Tapes 为准）。</summary>
        public List<List<TapeObject>> PageTapes { get; set; } = [];

        /// <summary>
        /// 每页插入的空白书写区（"加空白"）。与 <see cref="PageInk"/> 一样按页存，
        /// 打开时用它给 PageView 取初始值，落盘时以 PageView.Bands 为准。
        /// </summary>
        public List<List<PageBand>> PageBands { get; set; } = [];

        /// <summary>
        /// 每页的四边留白（1.1.0）。打开时给 PageView 取初始值，落盘时以 PageView.Margin 为准。
        /// </summary>
        public List<PageMargin> PageMargins { get; set; } = [];

        /// <summary>每页留白区的纸型（1.1.0）。</summary>
        public List<string> PageMarginPapers { get; set; } = [];

        /// <summary>
        /// 新加的页（空白笔记不断追加的那种）用多大的留白。
        /// 「应用于整本笔记 + 包含新增页面」勾上之后，这份种子会跟着存进 NoteEntry，
        /// 下次打开、以后再追加页都是同一套留白。
        /// </summary>
        public PageMargin MarginSeed { get; set; } = PageMargin.None;

        /// <summary>新页留白区的纸型（跟着 <see cref="MarginSeed"/> 走）。</summary>
        public string MarginPaperSeed { get; set; } = PaperKind.Blank;

        /// <summary>
        /// 打开时的「每页纸张」快照，只用来给 CreatePageView 取初始值。
        /// 之后每页的真实纸型存在 <see cref="PageView.Paper"/> 上（页序会变，列表容易错位）；
        /// 落盘时再从 Pages 反推回 <see cref="NoteEntry.PagePapers"/>。
        /// </summary>
        public List<string> PaperSeeds { get; set; } = [];

        public List<PageView> Pages { get; } = [];

        /// <summary>这一会话的整块画布，切换时挂到 PagesHost。</summary>
        public Canvas Surface { get; } = new()
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        /// <summary>自上次落盘以来被改过的页号，保存时只序列化这些页。</summary>
        public HashSet<int> Dirty { get; } = [];

        public double ScrollY { get; set; }
        public int PageIndex { get; set; }
        public RadioButton? Tab { get; set; }
        public TextBlock? TitleText { get; set; }
        public Image? TabCloseImage { get; set; }

        /// <summary>
        /// 撤销栈必须跟着文档走。混在一起的话，切到另一本笔记后按 Ctrl+Z，
        /// 栈里记的是上一本文档的页号，会改到当前这本的同号页上——直接改坏别人的内容。
        /// </summary>
        public List<UndoStep> Undo { get; } = [];
        public List<UndoStep> Redo { get; } = [];
    }

    private readonly List<EditorSession> _sessions = [];
    private EditorSession? _active;

    private static readonly List<UndoStep> EmptyStack = [];

    private List<UndoStep> UndoStack => _active?.Undo ?? EmptyStack;
    private List<UndoStep> RedoStack => _active?.Redo ?? EmptyStack;

    // 默认工具是书法笔（工具栏第一位）。与 MainWindow.xaml 里 ToolCalligraphy 的
    // IsChecked="True" 必须一致：启动时 XAML 先赋值，代码这边的初值只在
    // 极早期的路径里起作用，两边不一致会出现「看着选中钢笔、写出来却是斜扁笔」。
    private ToolKind _tool = ToolKind.Calligraphy;
    private double _width = 4;

    /// <summary>
    /// 每支笔有自己的颜色，换色只改当前选中的笔，切回来还是原来的颜色。
    /// 橡皮没有颜色，字典里不给它条目。
    /// </summary>
    private readonly Dictionary<ToolKind, Color> _toolColors = new()
    {
        [ToolKind.Pen] = Color.FromArgb(255, 0x1E, 0x1B, 0x17),
        [ToolKind.Calligraphy] = Color.FromArgb(255, 0x1E, 0x1B, 0x17),
        [ToolKind.Ballpoint] = Color.FromArgb(255, 0x1E, 0x1B, 0x17),
        [ToolKind.Highlighter] = Color.FromArgb(255, 0xE8, 0xA3, 0x3D),
        [ToolKind.Laser] = Color.FromArgb(255, 0xE8, 0x39, 0x4B),
        [ToolKind.Text] = Color.FromArgb(255, 0x1E, 0x1B, 0x17),
        // 图形工具也要有独立颜色条目：缺了它 SetToolColor 的 ContainsKey 直接丢弃，
        // 点色板完全没反应（画出来的形状永远黑）。颜色随 ToolColors 一起落盘。
        [ToolKind.Shape] = Color.FromArgb(255, 0x1E, 0x1B, 0x17),
    };

    /// <summary>当前工具的颜色（只读快捷方式）。</summary>
    private Color _color => _toolColors.TryGetValue(_tool, out var c) ? c : Color.FromArgb(255, 0x1E, 0x1B, 0x17);

    // ---- 激光笔状态：笔迹到点整批消失 ----
    private DispatcherTimer? _laserSweeper;
    private readonly List<LaserBatch> _laserBatches = [];
    private MenuFlyout? _laserMenu;

    /// <summary>激光笔迹多少秒后消失。0 = 不自动消失，值存进库目录的 settings.json。</summary>
    private int LaserSeconds { get; set; } = 3;

    private IntPtr _hwnd;

    // ---- 当前文档的工作副本 ----
    private PdfDocument? _doc;
    private int _pageIndex;
    private bool _suppressUndo;

    /// <summary>
    /// 主题换色重建笔迹时置位：RemoveStrokes/AddStrokes 会触发 StrokesErased/Collected，
    /// 那一整条链路（记撤销、认形状、排美化、自动补页）在"只是换个颜色"时一个都不能跑。
    /// 挂事件的两个处理函数开头都检查它（0.9.54）。
    /// </summary>
    private bool _suppressInkEvents;

    private bool _busy;
    private bool _switchingTab;

    /// <summary>切换过程中被点中的下一个标签。当前这次收尾后立刻补切，绝不丢。</summary>
    private EditorSession? _pendingSwitch;

    /// <summary>
    /// 打开文档的串行门闩（0.4.20）。
    /// 连点两本笔记时，两路 <c>OpenEntryAsync</c> 会并发 BuildPages / ReleaseIdle，
    /// 视觉树与纹理同时大批量变动 → 合成层 fail-fast（0xC000027B）。
    /// 一次只放一条进来，后来者排队，靠 loading 提示安抚用户。
    /// </summary>
    private readonly SemaphoreSlim _openGate = new(1, 1);

    /// <summary>
    /// 0.9.80：资源释放的串行门闩。回首页的释放是 fire-and-forget，紧接着打开笔记又会
    /// 释放一遍，两路并发会同时动位图 / PDFium 实例 —— 那是 0xC000027B 的典型诱因。
    /// </summary>
    private readonly SemaphoreSlim _releaseGate = new(1, 1);

    /// <summary>位图铺设是否正在跑（0.4.20 单飞）。多个调用方并发进来只会有一个真正执行。</summary>
    private bool _bitmapBusy;

    /// <summary>执行期间又被请求过一次：跑完再补一轮，保证最后的视口位置一定有图。</summary>
    private bool _bitmapPending;

    /// <summary>构造函数里的 Checked 事件会先于其他控件字段赋值触发，用它挡住。</summary>
    private bool _uiReady;

    /// <summary>
    /// 窗口首帧已经显示（Root.Loaded 时置位）。启动早期就切编辑页会让合成层崩，
    /// 见 <see cref="WhenWindowReadyAsync"/>。
    /// </summary>
    private readonly TaskCompletionSource _windowReady = new();

    /// <summary>侧栏拖拽中标记，以及拖拽起点（宽度 + 指针 X），用于换算实时宽度。</summary>
    private bool _sidebarResizing;
    private double _sidebarStartWidth;
    private double _sidebarStartX;

    /// <summary>笔/鼠标是否正按在纸上。只有这时才做边缘自动滚动，免得悬停就滚。</summary>
    private bool _writingDown;

    /// <summary>笔记页统一定义成 A4（pt），和 PDF 走同一套尺寸换算。</summary>
    private static readonly PdfPageInfo NotePage = new(0, 595, 842);

    private readonly DispatcherTimer _saveTimer;

    /// <summary>自动备份低频检查定时器（1 分钟一次），挂在已有保存链路之后。</summary>
    private readonly DispatcherTimer _autoBackupTimer;

    // ---- 手写美化（识别 + 字体渲染）----

    /// <summary>自动美化开关。关掉时抬笔什么都不做，已美化过的文字保持原样。</summary>
    private bool _beautify;

    /// <summary>当前页有没有能还原成手写的文字（字体美化菜单里那一项的可用状态）。</summary>
    private bool _canRestoreTexts;

    /// <summary>美化用的字体族名（存进 settings.json，重启后还在）。</summary>
    private string _beautifyFont = BeautifyFonts.DefaultFamily;

    /// <summary>抬笔后的防抖：连续书写时不要在每一笔都跑一次分析。</summary>
    private DispatcherTimer? _beautifyTimer;

    /// <summary>待美化的页。防抖期间新的笔迹会把它指向新的页。</summary>
    private PageView? _beautifyPage;

    /// <summary>内容代次（每来一批新笔迹 +1）。只用于诊断，不再作废结果。</summary>
    private int _beautifyToken;

    /// <summary>
    /// 页面/会话代次：切标签、回首页、清空页时才 +1。
    ///
    /// 分析结果只跟这一个走。之前用的是内容代次，等于「分析期间用户写了下一笔就作废」——
    /// 而分析本身要几百毫秒到一秒多，连着写的时候永远等不到一份能用的结果，
    /// 用户看到的就是「有时能用有时不能用」（停下来才生效）。
    /// </summary>
    private int _beautifyEpoch;

    /// <summary>一次美化正在进行，别叠加。</summary>
    private bool _beautifying;

    /// <summary>1.8.1：瞬时失败（分析器未就绪/被占用）的自动退避次数。新笔迹到来时清零。</summary>
    private int _beautifyTransientFailures;

    private const int BeautifyQuietMs = 1600;
    private const int BeautifyRetryBaseMs = 800;
    private const int BeautifyRetryMax = 3;

    // ---- 页布局 ----
    private const double PageGap = 22;

    /// <summary>纸张离视口顶/底的固定呼吸空间。工具栏占独立一行，不再浮在纸上，所以是常量。</summary>
    private const double PageTopPadBase = 20;
    private const double PageBottomPadBase = 60;

    private const double PageTopPad = PageTopPadBase;
    private const double PageBottomPad = PageBottomPadBase;

    private double _contentHeight;
    private double _contentWidth;

    // ---- 纸张底图缓存（纸型 × 底色各一张，同款的页共用，不重复占内存）----
    //
    // 0.9.50 起可选纸张底色，组合从「网格 / 横线」两种变成「纸型 × 米黄或纯白」四种，
    // 两个字段已经不够用，改成字典按 纸型 + 底色 + 尺寸 + 倍率 取。
    //
    // 0.9.52 血泪教训：上限 8 + 只清不释放 = 反复切底色 / 纸型再放大时，缓存里同时攒着
    // 6 张 2640×3736 的图（每张约 40MB），合成层纹理开销直接把 WinUI 顶到
    // 0xC000027B fail-fast（崩溃前日志连着 6 条 paper build）。现在：
    //   ① 上限 4（正好四种纸型×底色组合，旧倍率的换掉就淘汰）
    //   ② 淘汰时确认没有页面还在用，再 Dispose 掉，别等 GC 慢慢收
    //   ③ 底图像素倍率封顶 2.0（见 GridPixelScale），单张从 40MB 降到 10MB
    private readonly Dictionary<string, Task<SoftwareBitmapSource?>> _paperCache = [];

    private const int PaperCacheLimit = 4;

    /// <summary>缩放重建底图的代次。连续缩放时，上一轮还没画完的重建不能把旧倍率的图贴回去。</summary>
    private int _paperZoomGeneration;

    // ---- 滚动 ----
    private double _scrollY;
    private DispatcherTimer? _flingTimer;
    private double _flingVel;

    /// <summary>惯性滑行上一帧的时刻（0 = 还没开始），用来按真实帧间隔换算位移。</summary>
    private long _flingLastTicks;

    // ---- 首屏计时（诊断）----
    // 「白纸时间」= 开始激活 → 第一张页位图贴上去。没有这个数就只能靠感觉争论优化有没有用。
    private readonly System.Diagnostics.Stopwatch _firstPaintWatch = new();
    private bool _firstPaintLogged;

    /// <summary>
    /// 位图/预取的细粒度日志开关（0.7.6）。滚动时每轮都会打一条，平时开着等于
    /// 每几十毫秒往磁盘写一次 —— 那本身就是性能地雷。只在量跟随性时打开：
    /// <c>FOCUSNOTE_BITMAP_LOG=1</c>（tools/scroll_perf_probe.py 会自己设）。
    /// </summary>
    private static readonly bool BitmapLogEnabled =
        Environment.GetEnvironmentVariable("FOCUSNOTE_BITMAP_LOG") == "1";

    /// <summary>第一张页位图铺上去时记一笔（只记第一次，且不受日志开关限制）。</summary>
    private void NoteFirstPaint(int pageIndex, bool lowRes)
    {
        if (_firstPaintLogged) return;
        _firstPaintLogged = true;

        InkProbe.Log($"PAINT first p{pageIndex} {(lowRes ? "lowres" : "full")} " +
                     $"{_firstPaintWatch.ElapsedMilliseconds}ms");
    }

    private DispatcherTimer? _thumbTimer;
    private DispatcherTimer? _bitmapTimer;

    // ---- 滚动中的低清预取 ----
    // 防抖那套是给「停手」用的：手势期间一张图都不渲，于是快速上滑时
    // 页面内容要等手指停下来才出现，看着比墨迹慢一大截。
    // 这里补一条旁路：滚动中赶在不卡手的前提下先渲一张低清图铺上，
    // 停手后 _bitmapTimer 再把视口附近的页换成当前缩放对应的高清图。
    //
    // ⚠️ 0.7.6：宽度从 1100 降到 480。低清图的意义不在「渲染便宜」（PDFium 是
    // 矢量光栅化，560 宽和 1320 宽实测只差 8~11ms，成本在解析内容），而在
    // **上传便宜**：SoftwareBitmapSource.SetBitmapAsync 跑在 UI 线程，
    // 1224×1649 一次要 20~35ms，滚动时几乎每帧都在卡；
    // 480 宽只有 0.32M 像素（1/6.3），上传 5ms 以内，跟手感才回来。
    private const int LowResPrefetchWidth = 480;
    private const int LowResThrottleMs = 35;

    /// <summary>一次预取最多补几张（连续渲，不再每个节流窗口只出一张）。</summary>
    private const int LowResBatch = 3;
    private readonly HashSet<PageView> _lowResRendering = [];
    private bool _lowResBusy;
    private long _lowResLastKick;

    /// <summary>滚动方向：+1 向下（看后面的页），-1 向上，0 未知。预取据此决定先补哪一头。</summary>
    private int _scrollDir;

    // ---- 位图总量控制 ----
    //
    // SoftwareBitmapSource 占的是原生内存（多数情况下等于显存），GC 完全看不到它：
    // 两本 220 页的讲义各留一整套页位图，再打开第三本时渲染层就会先丢资源
    // （症状：纸面一片白）、然后 UI 线程卡死、最后闪退。
    // 所以这里给全部文档一个共同的内存预算，超了就先丢离视口最远的页。
    // 0.9.2：上限从 96MB 提到 224MB。单页位图从 2600 宽提到 3600 宽（一页约 73MB），
    // 再加上高倍缩放时的视口补丁（一屏约 20~55MB），旧预算一页就爆。
    private const long BitmapBudgetBytes = 224L * 1024 * 1024;

    /// <summary>
    /// 单页位图的像素宽上限。页宽固定 660 DIP，3600 像素约等于 5.45 倍内容密度的 2 倍屏，
    /// 也就是 600% 缩放时仍接近 1:1。再往上靠视口补丁（PdfTileRenderer）补清晰度，
    /// 整页继续加宽只会白吃内存——1600% 时一页 1:1 要 21000+ 像素，根本不现实。
    /// </summary>
    private const int MaxPagePixelWidth = 3600;

    /// <summary>
    /// 整页位图按多大倍率渲染。缩放超过它之后，位图不再跟着变清晰
    /// （省下整页重渲），继续放大靠视口补丁补。
    /// </summary>
    private const double EffRasterZoom = 6.0;

    // ---- 缩放 ----
    // 缩放只作用在整块画布的 RenderTransform 上，页面本身的 Width/Height 一直是
    // A4 换算出来的固定值。墨迹、导出、撤销都按「页内坐标」走，跟缩放完全解耦。
    private const double ZoomMin = 0.35;
    private const double ZoomMax = 16.0;   // 0.9.2：800% → 1600%，最高档的清晰度由视口补丁保证

    /// <summary>
    /// 按钮点一下走的档位。捏合和 Ctrl+滚轮仍是连续的，只有点按钮才按档跳，
    /// 这样从 100% 到 800% 点四下就到，不用一路按十几次。
    /// </summary>
    private static readonly double[] ZoomSteps =
        [0.35, 0.5, 0.67, 0.8, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 4.0, 5.0, 6.0, 8.0, 10.0, 13.0, 16.0];

    private double _zoom = 1.0;
    private double _scrollX;
    private DispatcherTimer? _zoomSettleTimer;

    // ---- 触摸拖拽 ----
    private bool _panning;
    private uint _panId;
    private double _panLastX;
    private double _panLastY;
    private long _panLastTicks;
    private double _panVel;

    // ---- 双指捏合 ----
    //
    // 触摸点表：PointerId → 位置 + 最后一次收到事件的时间。
    //
    // ⚠️ 这里刻意**不存 Pointer、不查 IsInContact**。0.3.13 试过用 IsInContact 判活，
    // 结果在某些触摸驱动上对触摸恒报 false，把用户正按着的手指也剔掉了：
    // 双指永远凑不齐（缩放完全没反应）、单指每帧被打断（滑不动）。
    //
    // 现在改成「按时间判活」：真正在操作的触屏一定会持续发 Moved，
    // 手掌压在纸上不动就自然静默。既不用问系统状态，也不会误杀正在用的手指。
    //
    // 另外捏合一旦建立就只认 _pinchA/_pinchB 两个 id，不再看表里一共几根 ——
    // 手掌压着时表里会有三根，按数量判断会让缩放被手掌拖偏。
    private readonly Dictionary<uint, TouchPoint> _touch = [];

    private sealed class TouchPoint
    {
        public Windows.Foundation.Point Pos;
        public long LastSeen;
    }

    /// <summary>捏合锁定的两根手指。为空（0）表示当前没在捏合。</summary>
    private uint _pinchA;
    private uint _pinchB;

    /// <summary>多久没收到事件就不算「正在操作」。真双指时两根手指都在持续上报，350ms 足够。</summary>
    private const long TouchActiveMs = 350;

    /// <summary>多久没消息就当作彻底失效，从表里删掉（防表无限长大）。</summary>
    private const long TouchStaleMs = 8000;

    /// <summary>抬起一根之后，判断「还剩几根」用更宽松的窗口，避免刚停下的那根判不出来。</summary>
    private const long TouchReleaseMs = 1600;

    private bool _pinching;
    private double _pinchStartDist;
    private double _pinchStartZoom;

    /// <summary>捏合开始时双指中点落在哪个「内容坐标」上。缩放过程中它要一直跟着手指中点。</summary>
    private Windows.Foundation.Point _pinchAnchor;

    // ---- 直尺拖拽（尺子自己不接指针，统一走视口手势，双指捏合才不会被尺身吃掉）----
    private RulerHit _rulerGrip;
    private uint _rulerPointerId;

    // ---- 直尺实时画线（0.3.0 定型）----
    //
    // 系统的墨迹是"录下来就画"，几何改不了：等抬笔再拉直，画的过程中看到的
    // 仍然是手抖的弧线（用户为此反复反馈）。所以直尺打开、并且当前工具是笔的
    // 整个期间，这一页的笔输入**整个摘掉**（InputDeviceTypes=None + Mode=None），
    // 笔退化成普通指针，全部由 XAML 指针事件送进来，程序自己画：
    //   · 落在尺面带里 → 实时画一条贴尺直线，抬笔提交成两点笔迹
    //   · 落在带外     → 按压力逐段描线做实时预览，抬笔用 InkStrokeBuilder 提交真笔迹
    // 存盘 / 导出 / 撤销 / 缩略图看到的仍然是普通笔迹，和手写没有区别。
    //
    // 为什么不"落笔前预判"（0.2.13 的做法，真机完全无效）：InkCanvas 接收笔时
    // 连**悬停**都不交给 XAML，PointerMoved 根本不会触发，预判窗口并不存在。
    // 唯一可靠的时机是「直尺打开」这个确定时刻——那时就把整页交给程序。
    private bool _rulerDrawing;

    /// <summary>true = 这一笔贴着尺边（画直线）；false = 自由书写（逐段描线）。</summary>
    private bool _rulerLine;

    /// <summary>这一笔记在哪一页（尺子跨页时按落笔点算）。</summary>
    private PageView? _rulerDrawPage;

    /// <summary>直线的起点/终点（视口坐标，已投影到尺边所在直线上）。</summary>
    private Windows.Foundation.Point _rulerDrawStart;
    private Windows.Foundation.Point _rulerDrawEnd;

    /// <summary>落笔在尺子的哪一侧（true = 上沿）。整条线都投到这一条边上。</summary>
    private bool _rulerDrawTop;

    private Line? _rulerDrawPreview;

    /// <summary>正在画这一笔的指针 id：区分第二根笔和丢失的收尾事件。</summary>
    private uint _rulerPenId;

    /// <summary>自由书写：采样点（视口坐标）、每点压力、已经画出来的预览线段。</summary>
    private readonly List<Windows.Foundation.Point> _freePts = [];
    private readonly List<float> _freePressure = [];
    private readonly List<Line> _freeSegs = [];

    // 阶段 3 接线：统一内核的湿墨预览。用一组复用的圆角 Line 段画中心线+逐点宽度，
    // 不再用左右轮廓拼多边形（急转会自交成白洞/墨团）。 Stroke 段只在 canvas 里复用。
    private readonly List<Line> _kernelPreviewSegs = [];
    private readonly List<float> _freeRawPressure = [];
    private List<FocusNote.Services.Ink.InkPoint2> _freeKernelCenterline = [];
    private List<double> _freeKernelWidths = [];

    // 0.9.28 实时笔锋：每点的「基础压力」（还没被笔尖收细）、每段的基础线宽、
    // 累积弧长，以及上一帧被收细的起点。笔尖每往前走一点，就把身后那一小段
    // 恢复成正常粗细、再把新的笔尖段收细 —— 所以写字全程笔尖都带着尖。
    private readonly List<float> _freeBasePressure = [];
    private readonly List<double> _freeBaseWidth = [];
    private readonly List<double> _freeArc = [];
    private int _freeTipFrom;
    private float _freeRaw = 0.5f;
    // 1.8.1 统一内核：钢笔压力低通状态（每次 first=true 重置），预览/测试共用。
    private readonly FocusNote.Services.Ink.HandwritingKernel.FountainPressureFilter _freePressureFilter = new();
    // 1.8.1 性能诊断：每次实时预览几何重建的累计/最大耗时（仅开发日志，不影响绘制）。
    private long _freeRenderCount;
    private double _freeRenderTotalMs;
    private double _freeRenderMaxMs;
    private int _freeRenderMaxPoints;
    private int _freeGeometryDirtyFrom = int.MaxValue;
    // 1.8.1 性能：仅对间隔 <4ms 的超高频报点做尾随合并；常规 120/240Hz 笔仍每个事件立即渲染。
    private long _freeLastRenderAt;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _freeRenderTimer;
    // 1.2.8：落笔时锁定笔种。书法笔/圆珠笔也走自绘后，预览宽度、笔锋、提交属性
    // 都要按笔种分支；写字中途状态漂了也照落笔这套画完，避免前后不一致。
    private ToolKind _freeToolKind = ToolKind.Pen;

    // 1.2.3 书写性能：自绘引擎一笔只建一个 Path，逐点宽度写进一条变宽填充带。
    // 老毛病是每个采样点都 new Line + new SolidColorBrush 再塞进 Canvas，
    // 120Hz 笔一秒几百个 UIElement + 每帧重刷几十段 StrokeThickness —— 那就是延迟。
    // 现在一笔只有一个 UIElement、一把画笔、每帧一次 Data 赋值。
    private readonly List<double> _freeWidths = [];
    private Microsoft.UI.Xaml.Shapes.Path? _freeRibbon;
    // 1.8.1 手写内核 PoC：圆珠笔用“平滑中心线 + 原生圆角描边”，不再手算偏移多边形。
    private Polyline? _freePolyline;
    // 1.8.1 性能：圆珠笔预览按原始采样增量更新两遍 Chaikin/点集，不再每帧全量重算。
    private FocusNote.Services.Ink.HandwritingKernel.ChaikinIncremental? _freeBallpointStream;
    // 1.2.4：圆头单独一个 Path。和主墨带放在同一个 PathGeometry 里时，
    // 重叠区域会被填充规则判成「洞」，起笔/落笔处就透出纸底色（白圈）。
    private Microsoft.UI.Xaml.Shapes.Path? _freeRibbonCaps;
    private SolidColorBrush? _freeRibbonBrush;
    // 几何对象整笔复用：每帧只改 LineSegment.Point，不再 new 几百个 Segment
    private PathGeometry? _freeRibbonGeo;
    private PathGeometry? _freeCapGeo;
    private PathFigure? _freeOutline;
    private PolyLineSegment? _freePolylineSegment;
    private PointCollection? _freeOutlinePoints;
    private PathFigure? _freeStartCap;
    private PathFigure? _freeEndCap;
    private readonly List<Windows.Foundation.Point> _freeRibbonLeft = [];
    private readonly List<Windows.Foundation.Point> _freeRibbonRight = [];
    // 1.2.9：增量几何。书法笔/圆珠笔是恒定粗细笔，切向用「因果平滑」（只看已写的点），
    // 老点算完就不再变 —— 新点只往几何末尾插两段，长笔画不再每帧重排整条。
    // 顺带消掉 1.2.8 逐点差分方向造成的粗细闪跳。
    private int _freeRibbonBuilt;
    private readonly List<double> _freeRibbonR = [];

    // 0.9.55：整笔只算一次「视口→页面」坐标变换。书写期间纸不动，
    // 逐点调 TransformToVisual（每点遍历一次可视化树）是钢笔发滞的主因。
    private Microsoft.UI.Xaml.Media.GeneralTransform? _freePageTransform;

    /// <summary>落笔时记下这一笔走哪套：true = 0.9.28 自绘引擎，false = 老直尺自由书写。</summary>
    private bool _freeLiveInk;

    /// <summary>自检专用：临时库的授权状态不一定可写，旁路掉 CanEdit 才能验摘笔与渲染。</summary>
    private bool _liveInkProbeBypass;

    /// <summary>
    /// 0.9.28 自绘预览的宿主：挂在 page.Frame 里（页内坐标系），和真笔迹同一套坐标。
    /// 直尺老路径仍画在 RulerInkLayer（视口坐标系），这里为 null。
    /// </summary>
    private Canvas? _liveHost;
    private PageView? _liveHostPage;

    /// <summary>这一笔的绘制属性缓存（一笔之内不变，见 DrawFreeSeg）。</summary>
    private InkDrawingAttributes? _freeAttr;

    /// <summary>最后一次收到这一笔的时刻：用来判断「释放事件丢了」还是同一次落笔。</summary>
    private long _rulerDrawTick;


    // ---- 双指旋转直尺 ----
    // 两指都压在尺身上时有歧义：可能是要缩放画布，也可能是要转尺子。
    // 判定之前**什么也不做**（死区）：手上还没表达出明确意图就先缩放，
    // 用户就会看到"转尺子顺手把画布也缩了"。
    // 扭过 4° → 认定转尺子；两指开合超过 8% → 认定缩放。两者都锁定到手势结束。
    private bool _pinchOnRuler;
    private bool _rulerTwist;
    private bool _rulerZoom;
    private double _twistStart;
    private double _twistBaseAngle;
    private Windows.Foundation.Point _twistBaseCenter;
    private Windows.Foundation.Point _twistStartMid;

    // ---- 首页筛选状态 ----
    private HomeFilter _filter = HomeFilter.All;
    private string _folderFilter = "";
    private string _tagFilter = "";
    private NoteKind? _kindFilter;
    private string _searchText = "";
    private HomeSort _homeSort = HomeSort.Recent;

    // ---- 试卷库状态 ----
    /// <summary>当前是否停在试卷库视图（ShowHome / ShowEditor 会清掉）。</summary>
    private bool _examMode;

    /// <summary>这份文档是从试卷库打开的，返回时要回试卷库而不是笔记首页。</summary>
    private bool _returnToExam;

    /// <summary>当前看的是哪一场考试（空 = 不限）。</summary>
    private string _examRoundId = "";

    /// <summary>当前看的是哪个学期（<see cref="_examRoundId"/> 为空时才生效）。</summary>
    private string _examTermId = "";

    private string _examSubject = "";
    private string _examSearch = "";

    /// <summary>左栏里折叠起来的学期 Id（纯界面状态，不落盘）。</summary>
    private readonly HashSet<string> _collapsedTerms = [];

    /// <summary>试卷封面缓存，键是试卷 Id。一份试卷只有一张封面，数量不会失控。</summary>
    private readonly Dictionary<string, SoftwareBitmapSource> _examThumbs = [];

    /// <summary>同时只渲染两张封面：一次进几十份试卷时，全放开会把内存和磁盘打满。</summary>
    private readonly SemaphoreSlim _examThumbGate = new(2, 2);

    /// <summary>换考试/换学期时递增，让还在排队的旧封面渲染自己放弃。</summary>
    private int _examEpoch;

    public MainWindow()
    {
        InitializeComponent();
        _uiReady = true;

        // 顶栏搜索居中：宽度随可用空间变化（1.3.0）
        HomeTopSearchLayer.SizeChanged += (_, _) => SyncHomeSearchWidth();

        // 0.9.32：弹窗分两种样子 —— 编辑页贴图标的小窗，首页保持原来的居中大卡
        //（设置、备份、授权这些「主页的设置项」一个字、一个样式都不改）。
        // 用实时断言而不是切页时改开关，异步弹窗 / 切页途中弹提示都不会判错。
        // 0.9.96：试卷库不是编辑页。原先把它也算进去，设置弹窗会按「贴图标小窗」
        // 锚到左栏最底下的设置图标，结果被挤到窗口左下角、一半露在软件外面。
        FocusDialog.EditorModeProbe = () => EditorView.Visibility == Visibility.Visible;

        // 0.9.39：编辑页带输入框的弹窗回主窗口时，墨迹层临时收起，关窗原样放回。
        FocusDialog.InkVisibilityProbe = hidden => SetInkHiddenForDialog(hidden);

        SetupWindow();

        // 0.9.73：编辑页画布的点阵底纹（预览稿样式），跟着视口尺寸铺
        AttachCanvasDots();

        InkProbe.BeginSession();

        // 0.9.25：弹窗（ContentDialog / 点名 / 计算器）开着时统一摘掉纸面的笔输入，
        // 否则 InkPresenter 会绕过弹窗把笔整根抢走 —— 笔点滑块变成在纸背后写字。
        StartOverlayWatch();

        // 「按下瞬间这个点是不是选中的」只能这么记：抬手时 RadioButton 已经把自己
        // 改成 Checked 了。
        //
        // 两个都必须 AddHandler(handledEventsToo:true)：
        // RadioButton（ButtonBase）在类处理阶段就把 PointerPressed / PointerReleased /
        // Tapped 全标记成 Handled，XAML 属性挂的实例处理器一个都收不到。
        // 0.2.x 只修了 PointerPressed，结果"再点一次弹微调/弹色板"依旧全灭 ——
        // 用户报的「粗细弹窗失效」就是这个：按下状态记对了，点击这一下没人接。
        foreach (var dot in new[] { WidthDot0, WidthDot1, WidthDot2 })
        {
            dot.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler(WidthDot_PointerPressed), true);
            dot.AddHandler(UIElement.PointerReleasedEvent,
                new PointerEventHandler(WidthDot_PointerReleased), true);

            // 双保险：PointerReleased 与 Tapped 哪条先到都行，HandleWidthDotClick 自己去重。
            // 只挂 Released 也能工作，但某些输入法/远程会话下 ButtonBase 会吞掉 Released。
            dot.AddHandler(UIElement.TappedEvent,
                new TappedEventHandler((s, _) => HandleWidthDotClick(s)), true);
        }

        // 0.9.32：加减按钮搬进粗细小窗，由 ShowWidthDialogAsync 里自己挂连发，
        // 工具栏不再有那条细滑条，这里不用挂线了。

        foreach (var dot in ColorBar.Children.OfType<RadioButton>())
        {
            dot.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler(ColorDot_PointerPressed), true);
            dot.AddHandler(UIElement.PointerReleasedEvent,
                new PointerEventHandler(ColorDot_PointerReleased), true);
            dot.AddHandler(UIElement.TappedEvent,
                new TappedEventHandler((s, _) => HandleColorDotClick(s)), true);
        }

        // 图形按钮同一条坑（0.8.3）：XAML 属性挂的 PointerPressed 收不到（ButtonBase
        // 类处理吞掉），「按下瞬间记状态」永远不执行 → 再点一次弹形状面板全灭。
        // 只需要 Pressed 这一爪：Click 本身是 RadioButton 自己 Raise 的，不受影响。
        ToolShape.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(ShapeButton_PointerPressed), true);

        // 橡皮按钮同一个坑：XAML 属性挂的 PointerPressed 会被 RadioButton 吞掉，
        // 「按下瞬间它是不是已经选中」记不到，再点一次弹粗细面板就全灭。
        ToolEraser.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(EraserTool_PointerPressed), true);

        // 图片按钮同一个坑（0.9.12）：已选中时再点一次要弹文件选择框，
        // 也得在按下瞬间记住旧状态。
        ToolImage.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(ImageTool_PointerPressed), true);

        // 0.9.25：钢笔 / 书法笔「再点一次已选中的图标 = 打开笔感设置」。
        // 同样是 RadioButton 吞指针，必须 handledEventsToo 才收得到按下瞬间的旧状态。
        foreach (var pen in new[] { ToolPen, ToolCalligraphy })
            pen.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler(PenTool_PointerPressed), true);

        AppSettings.Load();
        L10n.Init();           // 界面语言：在 XAML 文本与动态 UI 构建之前定下来
        RestoreToolColors();   // 0.9.24：色位和每支笔的颜色都跟着设置文件恢复

        // 侧栏宽度：恢复上次的拖拽结果（0.4.19）
        ApplySidebarWidth(AppSettings.SidebarWidth);
        WireSidebarResize();

        // 首页视图：恢复上次用的是封面卡片还是紧凑列表（0.7.0）。
        // 恢复期间不写盘 —— 把「读出来的值」再写一遍没有意义，还会多一次文件 IO。
        _homeViewRestoring = true;
        var homeIsList = AppSettings.HomeView == "list";
        if (homeIsList) ViewListButton.IsChecked = true;
        else ViewCoverButton.IsChecked = true;
        ApplyHomeView(homeIsList, persist: false);
        _homeViewRestoring = false;

        // 0.9.78：文件夹板块的展开/折叠也从上一次会话恢复。
        // 存的是「哪些被折叠」，空集合＝全展开，跟老版本行为一致。
        _collapsedFolders.Clear();
        foreach (var folder in AppSettings.CollapsedFolders)
            _collapsedFolders.Add(folder);

        // 主题必须在这里定下来：下面 ApplyTool / UpdateButtons 就开始取色了，
        // 晚一步 Res() 还会按上一次（浅色）取值，工具栏会出现一串浅色残留。
        ApplyTheme(ThemeService.Parse(AppSettings.Theme), save: false);

        // 三档粗细和上次用的那一档，重启后还在
        _widthSteps = [.. AppSettings.InkWidths];

        // 0.9.79：每支笔各自记住自己的档位。先把设置里的工具名还原成枚举，
        // 坏名字/越界值一律丢掉（老设置文件里没有这一项，字典本来就是空的）。
        _toolWidthSteps.Clear();
        foreach (var (name, step) in AppSettings.ToolWidthSteps)
            if (Enum.TryParse<ToolKind>(name, ignoreCase: false, out var tool) && UsesWidthStep(tool))
                _toolWidthSteps[tool] = Math.Clamp(step, 0, _widthSteps.Length - 1);

        // 启动默认工具是书法笔：优先用它自己记住的档，没有才用全局上次的档
        _widthStep = WidthStepFor(_tool);
        _width = _widthSteps[_widthStep];

        // 橡皮粗细自己一套：不再从 _width 推算，重启后仍用上次选的档
        _eraserRadius = AppSettings.EraserRadius;
        _eraserSizeIndex = Array.IndexOf(EraserRadii, _eraserRadius);
        if (_eraserSizeIndex < 0) _eraserSizeIndex = 1;

        ApplyTool();
        UpdateButtons();
        SyncToolUi();

        // ---- 手写美化 ----
        // 字体和开关都跟着设置走；上次选的字体这台机器没有（换过机器）就退回默认
        _beautifyFont = BeautifyFonts.Resolve(AppSettings.BeautifyFont);
        _beautify = AppSettings.Beautify;
        SetBeautifyButtonLit(_beautify);

        // 一笔成型（设置里可关，默认开）
        _snapOn = AppSettings.SnapShapes;

        // 0.9.18：从 900ms 拉到 1600ms。美化现在是「判定过就不再重认」的，
        // 900ms 太短——用户写到半行停下来想一下，这半行就被判定成「不达标」并记账，
        // 之后接着写完也永远不美化了（要等整行重来）。拉长到 1.6 秒只按「一段写完了」算。
        _beautifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BeautifyQuietMs) };
        _beautifyTimer.Tick += BeautifyTimer_Tick;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += SaveTimer_Tick;

        // 备份引擎：低频 tick 同时喂「本机时间线」（去抖 2 分钟）与「备份库」（安静 2 分钟追加）。
        _autoBackupTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _autoBackupTimer.Tick += (_, _) =>
        {
            try { TimelineService.Instance.Tick(); }
            catch (Exception ex) { InkProbe.Log("TIMELINE tick-fail " + ex.Message); }
            try { BackupRepoService.Instance.Tick(); }
            catch (Exception ex) { InkProbe.Log("REPO tick-fail " + ex.Message); }
        };
        TimelineService.Instance.FlushAll = FlushAllSessionsForAutoBackup;
        TimelineService.Instance.StateChanged += OnAutoBackupStateChanged;
        BackupRepoService.Instance.FlushAll = FlushAllSessionsForAutoBackup;
        BackupRepoService.Instance.StateChanged += OnAutoBackupStateChanged;
        BackupRepoService.Instance.LoadStateFromDisk();

        // 工具栏：0.6.2 起回到固定占一行的形态，不再需要初始化停靠/拖拽
        AppWindow.Closing += OnMainWindowClosing;
        _autoBackupTimer.Start();

        _flingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _flingTimer.Tick += FlingTimer_Tick;

        _thumbTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _thumbTimer.Tick += (_, _) =>
        {
            _thumbTimer!.Stop();
            // 滚动条现在是可以拖的，不能淡到完全看不见——留一档淡影告诉用户「这儿能拖」。
            // 正在拖 / 鼠标停在条上时干脆不淡，免得手还没松就消失了。
            if (_thumbDragging || _thumbHover) return;
            ScrollTrack.Opacity = ScrollIdleOpacity;
        };

        // 停手判定：滚动停下多久之后开始换高清图。
        // 0.7.6 从 140ms 收到 90ms —— 手指停下来的那一刻起，这 140ms 完全是无谓的空白，
        // 而 90ms 已经足够吃掉「手抖一下」的误触发（连续滑动的相邻两帧间隔远小于 90）。
        _bitmapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _bitmapTimer.Tick += async (_, _) =>
        {
            _bitmapTimer!.Stop();

            // 0.9.76：第一次 await 之前抛的异常穿不进 SynchronizationContext 那层壳，
            // 会直接落到原生回调里变成 0xC000027B，所以这道 try 是必须的。
            try { await EnsurePageBitmapsAsync(); }
            catch (Exception ex) { InkProbe.Log("FATAL bitmap-tick " + ex); }
        };

        // 缩放过程中不重建底图（重建会闪白、还会拖慢手势），停手 260ms 后再统一重画
        _zoomSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _zoomSettleTimer.Tick += async (_, _) =>
        {
            _zoomSettleTimer!.Stop();
            try { await OnZoomSettledAsync(); }
            catch (Exception ex) { InkProbe.Log("FATAL zoom-tick " + ex); }
        };

        Viewport.Loaded += (_, _) => UpdateViewportMetrics();
        Viewport.SizeChanged += (_, _) => UpdateViewportMetrics();

        // PDFium 的冷启动开销（dll 加载 + 字体/图像解码器初始化 + 首次 xref 解析）
        // 全都要等「第一次真正解析 PDF」时才付：冷机第一次点开讲义，实测首屏要白等
        // 300~400ms（日志里 p0 渲染 419ms，p1 只有 33ms，差的就是这一段）。
        // 启动后趁用户在首页发呆，用一份一页的空 PDF 走一遍同样的路径把这份钱提前摊掉。
        _ = Task.Run(WarmUpPdfEngine);

        // 滚轮与触摸都必须用 handledEventsToo：页面里的 InkCanvas 会把指针事件标成已处理，
        // 普通订阅收不到，滚动就会在纸面上「失效」。
        Viewport.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnViewportWheel), handledEventsToo: true);
        Viewport.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(OnViewportPressed), handledEventsToo: true);
        Viewport.AddHandler(UIElement.PointerMovedEvent,
            new PointerEventHandler(OnViewportMoved), handledEventsToo: true);
        Viewport.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnViewportReleased), handledEventsToo: true);
        Viewport.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler((_, e) =>
            {
                _panning = false;

                // 笔被系统抢走（笔离开屏幕、切窗口、手势被接管）：这一笔作废，
                // 但必须把笔还给墨迹层，否则整页都写不出字
                if (_rulerDrawing && e.Pointer.PointerId == _rulerPenId) CancelRulerDraw();

                // 橡皮划到一半被打断：已经擦掉的东西要照样记一步撤销
                if (_erasing && e.Pointer.PointerId == _erasePointerId) EndErase();

                // 笔被系统收走时别把圈留在纸上；手指/鼠标的 capture 丢失不碰它
                if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen)
                    HideEraserCursor();

                // 拖图被系统打断（笔离开屏幕、切窗口）：按当前几何收尾，
                // 否则 _imgDragging 一直为真，下一根指针会被当成还在拖
                if (_imgDragging && e.Pointer.PointerId == _imgPointerId)
                    ImagePointerUp(e.Pointer.PointerId);

                // 拖胶带被打断：这一段没贴成，直接收掉。
                // 走「取消」而不是「按当前尺寸贴上去」——半截胶带盖在字上比没有更碍事。
                if (_tapeDrawing && e.Pointer.PointerId == _tapePointerId) CancelTapeDraw();
            }), handledEventsToo: true);

        // 手势被系统抢走 / 手指滑出窗口时，必须把触摸点表清干净，
        // 否则残留的「幽灵手指」会让下一次单指拖动被当成捏合。
        Viewport.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler((_, e) =>
            {
                ForgetPointer(e.Pointer.PointerId);
                if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen)
                    HideEraserCursor();
            }), handledEventsToo: true);

        // 笔悬停着离开纸面：圈不该留在原地（正在擦的时候指针有 capture，不走这条）
        Viewport.PointerExited += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen
                && !_erasing) HideEraserCursor();
        };
        Viewport.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler((_, e) => ForgetPointer(e.Pointer.PointerId)), handledEventsToo: true);

        Root.KeyDown += OnKeyDown;

        // 任何一次按下（工具栏按钮、纸面、空白处）都顺手核对一次画布输入状态。
        // 浮层的 Closed 事件在某些路径上会丢，只靠它在开/关那一刻同步，
        // 画布就会一直停在「不吃笔」——用户感受到的就是「进去以后笔点不动」。
        // 这里只探测、只在确认为过期时才恢复，代价是几次字典遍历，按一次键一次。
        Root.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, e) =>
            {
                if (_openFlyouts.Count > 0) SyncCanvasInput();

                // 0.9.32：记下这次按下的控件，弹窗据此贴在它正下方。
                // 没有对应图标的确认框、AI 面板等，靠这一条自动贴到触发按钮下方；
                // 工具栏图标 / 色点 / 粗细圆点还会在各自的入口显式 SetAnchor 覆盖。
                var anchor = FocusDialog.FindAnchor(e.OriginalSource as DependencyObject);
                if (anchor is not null) FocusDialog.SetAnchor(anchor);
            }),
            handledEventsToo: true);

        NoteLibrary.Current.Load();

        // 1.2.17：说明书随包发货，首次启动当作一份普通 PDF 笔记导进库。
        // 之后它就是用户自己的笔记：能删、能改名、能批注，点开走软件内置 PDF 界面。
        // 一次性标记保证只导一次，用户删了不会又冒回来。
        try
        {
            var manualSrc = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Help",
                "焦点笔记-图文使用说明书.pdf");
            NoteLibrary.Current.SeedManualPdf(manualSrc);
        }
        catch (Exception ex)
        {
            InkProbe.Log("MANUAL seed entry failed " + ex.Message);
        }

        // 1.0.0：老缩略图被 PDF 导出通道画成了白纸快照，作废后按笔记实际纸色重画。
        // 只跑一次，见 NoteLibrary.InvalidateNoteThumbsForPaperTint。
        NoteLibrary.Current.InvalidateNoteThumbsForPaperTint();

        // 商店上架：首启迁移向导 + 付费墙横幅。弹窗需要 XamlRoot 就绪，挂 Root.Loaded。
        Root.Loaded += async (_, _) =>
        {
            try { await InitStoreFeaturesAsync(); }
            catch (Exception ex) { InkProbe.Log("STORE init failed: " + ex.Message); }
        };

        // 点名名单（0.5.0）：和笔记库同目录（roster.json），库目录确定后就能读。
        // 语音不在启动时初始化 —— SpeechSynthesizer 要枚举系统音色，
        // 放在启动路径上只会让冷启动变慢，等第一次打开点名面板再建。
        RosterStore.Load();

        // 试卷索引必须在笔记库之后加载：它要按 Notes 里的 Id 清掉孤儿记录
        ExamStore.Load();

        ShowHome();
        SyncZoomUi();

        // 拖拽区是星号列，宽度跟着窗口变。官方推荐的刷新时机就是元素自己的
        // SizeChanged，而不是窗口的 Changed —— 后者在最大化 / 还原时可能先于
        // 布局完成，算出来的还是旧尺寸。
        HomeTopBar.SizeChanged += (_, _) => ApplyDragArea();
        EditorDragArea.SizeChanged += (_, _) => ApplyDragArea();

        Root.Loaded += (_, _) =>
        {
            // 整窗首次布局完成后，把 XAML 静态文本与已建卡片统一翻成当前语言
            Title = L10n.WindowTitle;
            L10n.Apply(Root);

            // 0.9.45：先记「窗口真的起来了」。启动早期直接切编辑页会让合成层 fail-fast
            // （双击 PDF 交给本程序打开、--open-first 都走这条路），见 WhenWindowReadyAsync。
            _windowReady.TrySetResult();

            // 1.0.0：启动后保持 SetupWindow 里设好的普通窗口，不再自动最大化。
            ApplyTitleBarInsets();
            ApplyDragArea();
            ClearStartupFocus();
            InstallSnapPointerHook();
            HookInputPointerSource();
        };

        // 最大化 / 还原 / 拉窗口都会同时改变让位宽度和拖拽区的位置。
        // 系统只在 SetTitleBar 那一刻记下矩形，不跟着布局走，所以每次都要重认一次。
        AppWindow.Changed += (_, args) =>
        {
            ApplyTitleBarInsets();
            if (args.DidSizeChange || args.DidPresenterChange) ApplyDragArea();
        };

        Root.SizeChanged += (_, _) => ApplyDragArea();

        // 窗口重新拿到焦点时再核对一次画布输入状态：切出去的时候系统会把浮层
        // 收掉，却不一定补发 Closed，回来以后笔必须还能写
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) return;
            if (_active is null) return;

            _openFlyouts.Clear();
            SyncCanvasInput();
            InstallSnapPointerHook();
        };
    }

    // ==================== 侧栏宽度拖拽（0.4.19） ====================

    /// <summary>把首页左栏宽度应用到 HomeView 的第 0 列。新版侧栏贯穿整窗高度，
    /// 顶部拖拽条已经在右侧主区里，不再需要同步第二条栏宽。</summary>
    private void ApplySidebarWidth(double width)
    {
        var gl = new GridLength(Math.Clamp(width, 200, 380), GridUnitType.Pixel);
        HomeView.ColumnDefinitions[0].Width = gl;
        if (ExamView is not null)
            ExamView.ColumnDefinitions[0].Width = gl;
    }

    /// <summary>给侧栏拖拽手柄接线：按下记录起点并捕获指针，移动时实时改宽，抬起落盘。</summary>
    private void WireSidebarResize()
    {
        // 注：本版 WindowsAppSDK 里 UIElement.ProtectedCursor 仍是 protected、且
        // InputSystemCursor 类型不存在，无法直接给 Border 设「左右调整」光标。
        // 故改用下方悬停高亮（竖线变主色）作为拖拽反馈，拖拽功能本身不受影响。

        SidebarResize.PointerPressed += (_, e) =>
        {
            _sidebarResizing = true;
            SidebarResize.CapturePointer(e.Pointer);
            _sidebarStartWidth = HomeView.ColumnDefinitions[0].Width.Value;
            _sidebarStartX = e.GetCurrentPoint(HomeView).Position.X;
            e.Handled = true;
        };

        SidebarResize.PointerMoved += (_, e) =>
        {
            if (!_sidebarResizing) return;
            var x = e.GetCurrentPoint(HomeView).Position.X;
            ApplySidebarWidth(_sidebarStartWidth + (x - _sidebarStartX));
            e.Handled = true;
        };

        SidebarResize.PointerReleased += (_, e) =>
        {
            if (!_sidebarResizing) return;
            _sidebarResizing = false;
            if (SidebarResize.PointerCaptures is { Count: > 0 } && SidebarResize.PointerCaptures.Contains(e.Pointer))
                SidebarResize.ReleasePointerCapture(e.Pointer);
            AppSettings.SetSidebarWidth(HomeView.ColumnDefinitions[0].Width.Value);
            e.Handled = true;
        };

        // 系统抢走指针（笔离开屏幕 / 切窗口）也要收尾落盘，否则残留 _sidebarResizing
        // 会让下一次拖拽直接被当成已在进行
        SidebarResize.PointerCaptureLost += (_, _) =>
        {
            if (!_sidebarResizing) return;
            _sidebarResizing = false;
            AppSettings.SetSidebarWidth(HomeView.ColumnDefinitions[0].Width.Value);
        };

        // 悬停高亮：给个可见的"可拖"反馈
        SidebarResize.PointerEntered += (_, _) => SidebarResizeLine.Fill = Res("HomeSideAccent");
        SidebarResize.PointerExited += (_, _) =>
        {
            if (_sidebarResizing) return;
            SidebarResizeLine.Fill = Res("HomeSideLine");
        };
    }

    /// <summary>
    /// ExtendsContentIntoTitleBar 之后系统的最小化/最大化/关闭按钮是浮在内容上方的，
    /// 右上角的图标必须让开这段宽度，否则会被压在一起。RightInset 是物理像素，要换算回 DIP。
    /// </summary>
    private void ApplyTitleBarInsets()
    {
        try
        {
            var scale = RasterScale <= 0 ? 1 : RasterScale;
            var right = AppWindow.TitleBar.RightInset / scale;

            // 系统按钮在最大化/全屏那类无边框状态下 RightInset 会是 0。
            // 以前这里直接 return，上一轮算出来的 150 就一直留着，右上角会多一截空白。
            if (right <= 0)
            {
                HomeRightInset.Width = new GridLength(8);
                ExamRightInset.Width = new GridLength(24);
                EditorRightInset.Width = new GridLength(12);
                if (CoursewareRightInset is not null) CoursewareRightInset.Width = new GridLength(12);
                return;
            }

            // 1.3.0：顶栏的主题 / 自动备份芯片紧贴窗口按钮左侧，只留 8 DIP 空隙。
            HomeRightInset.Width = new GridLength(right + 8);
            ExamRightInset.Width = new GridLength(right + 24);
            EditorRightInset.Width = new GridLength(right + 12);
            // 播放器的返回 / 全屏按钮在播放条最右边，同样要让开系统那三颗按钮
            if (CoursewareRightInset is not null) CoursewareRightInset.Width = new GridLength(right + 14);
            // 工具栏在第二行，系统的最小化/关闭按钮只压在第一行（标签栏）上，
            // 不需要让位。之前误用了 right+8，把撤销/重做/清空/导出整组往左顶了一大截。
            EditorBarInset.Width = new GridLength(8);
        }
        catch
        {
            // 拿不到就沿用 XAML 里的默认宽度
        }
    }

    // ==================== 窗口 ====================

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private void SetupWindow()
    {
        ExtendsContentIntoTitleBar = true;

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        // 激光笔落笔期间要压掉系统的笔光标（见 MainWindow.Ink.cs 的「藏笔光标」小节）
        InstallLaserCursorHook();

        var scale = GetDpiForWindow(_hwnd) / 96.0;

        var size = new SizeInt32((int)(1200 * scale), (int)(820 * scale));
        AppWindow.Resize(size);

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        AppWindow.Move(new PointInt32(
            area.WorkArea.X + (area.WorkArea.Width - size.Width) / 2,
            area.WorkArea.Y + (area.WorkArea.Height - size.Height) / 2));

        // 窗口被拖到极小时，标签栏里那条拖拽块会被让位列挤成 0 宽 ——
        // 拖拽区一旦没有面积，窗口就再也搬不动了。给个下限兜住，
        // 顺带也避免工具栏在极窄窗口里挤成一团。
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            // 0.9.97：最大化按钮恢复系统原生那颗（0.9.96 的自绘按钮已删）。
            // 系统按钮能跟着 Windows 主题/悬停态走，行为跟别的软件一致；
            // 标题栏让位宽度仍由 ApplyTitleBarInsets 从 TitleBar.RightInset 实时取。
            try
            {
                presenter.PreferredMinimumWidth = (int)(720 * scale);
                presenter.PreferredMinimumHeight = (int)(520 * scale);
            }
            catch
            {
                // 老系统上没有这个能力就退回系统默认下限
            }

            // 1.2.13：启动即最大化（用户要求，铺满屏幕写笔记更专注）。
            // Resize / Move 先设好「还原时的窗口尺寸」，再最大化；用户点还原按钮
            // 会回到上面那个 1200×820 居中的普通窗口，而不是缩成一小块。
            try { presenter.Maximize(); }
            catch { /* 老系统没有这个能力就保持普通窗口 */ }
        }
    }

    /// <summary>当前视图的窗口拖拽区（交给系统当标题栏）。</summary>
    private FrameworkElement? _dragArea;

    /// <summary>一次只排一个刷新，避免拉窗口时排成长队。</summary>
    private bool _dragSyncQueued;

    /// <summary>切视图时换拖拽区：首页在左栏顶部，编辑页在标签栏右侧的空白块。</summary>
    private void SetDragArea(FrameworkElement area)
    {
        _dragArea = area;
        ApplyDragArea();
    }

    /// <summary>
    /// 把当前拖拽区重新交给系统。
    ///
    /// 拖拽区是星号列，宽度跟着窗口变；系统记的是 SetTitleBar 那一刻的矩形，
    /// 所以窗口缩放（尤其是最大化 → 还原，右上角让位宽度会变）之后必须重设一次，
    /// 否则会出现「看得见标题栏，按下去拖不动」。
    /// </summary>
    private void ApplyDragArea()
    {
        if (_dragArea is null || _dragSyncQueued) return;
        _dragSyncQueued = true;

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _dragSyncQueued = false;
            PushDragArea(0);
        });
    }

    /// <summary>真正调 SetTitleBar。retry 用于等布局：元素还没有尺寸时最多再等两三帧。</summary>
    private void PushDragArea(int retry)
    {
        if (_dragArea is not { } area) return;

        // 元素还没布局出尺寸（刚切视图、或窗口被压到没空间），这一枪打出去是空的
        if (area.ActualWidth <= 0 || area.ActualHeight <= 0)
        {
            if (retry < 3)
            {
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,
                    () => PushDragArea(retry + 1));
            }
            return;
        }

        // 重复设同一个元素在 WinUI 里是幂等的：内部若已跟随布局，这次调用等于
        // no-op；万一没跟随，这一枪正好把矩形刷新到新位置。都不亏。
        try { SetTitleBar(area); } catch { /* 拖拽区丢了不影响使用 */ }
    }

    /// <summary>当前显示器的缩放比例。200% 下 1 DIP = 2 物理像素，位图必须按物理像素建，否则发虚。</summary>
    private double RasterScale => Root.XamlRoot?.RasterizationScale ?? 1.0;

    /// <summary>
    /// 给元素加一层柔和投影。WinUI 3 没有 WPF 的 DropShadowEffect，
    /// 只能走 Composition：造一个同尺寸的空 SpriteVisual，把 DropShadow 挂在它身上。
    /// </summary>
    private static void ApplySoftShadow(FrameworkElement host, float blur, float opacity, float offsetY)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(host);
            var compositor = visual.Compositor;

            var shadow = compositor.CreateDropShadow();
            shadow.BlurRadius = blur;
            shadow.Opacity = opacity;
            shadow.Offset = new Vector3(0, offsetY, 0);
            shadow.Color = Microsoft.UI.Colors.Black;

            var sprite = compositor.CreateSpriteVisual();
            sprite.Shadow = shadow;
            ElementCompositionPreview.SetElementChildVisual(host, sprite);

            void Sync() => sprite.Size = new Vector2(
                (float)host.ActualWidth, (float)host.ActualHeight);

            host.SizeChanged += (_, _) => Sync();
            Sync();
        }
        catch
        {
            // 阴影是装饰，拿不到就不拿
        }
    }

    // ==================== 视图切换 ====================

    private void ShowHome()
    {
        // 视图一变，编辑页的浮层必然已经被收掉，但系统不一定补发 Closed，
        // 所以这里直接清账，别让「画布禁用」的状态带到首页、再带回编辑页
        _openFlyouts.Clear();

        // 计算器浮层（0.4.14）：回首页直接收掉并清零，不留状态
        if (CalcPanel is { Visibility: Visibility.Visible }) HideCalc();

        // 点名转盘（0.5.0）：同理，回首页必须收 —— 它挂在 EditorView 里，
        // 光靠父级 Collapsed 藏起来会留下「还在转」的动画和半截状态
        if (RollPanel is { Visibility: Visibility.Visible }) HideRoll();

        // 不管从哪条路回首页（返回键、Esc、关会话），预览面板都不能留在首页上面
        CloseThumbs();

        // 套索选中和直尺都是编辑页的东西，回首页要收干净
        CommitTextEdit();   // 1.8.17：正在编辑的文本框也先落地，别把半截输入留在画布上
        CancelTextTouchTap();
        ClearLasso();
        DeselectImage();
        CancelErase();
        RulerToggle.IsChecked = false;

        // 美化是异步的：回首页时把待办扔掉，否则它会在后台改一本已经离开的笔记
        _beautifyTimer?.Stop();
        _beautifyPage = null;
        _beautifyToken++;
        _beautifyEpoch++;

        // 开关本来就是关的时不会触发 Unchecked，这里再兜一次：
        // 直尺悬停期间被关掉的墨迹必须还回来，否则下次进编辑页写不出字
        ApplyPagePenInput();

        EditorView.Visibility = Visibility.Collapsed;
        ExamView.Visibility = Visibility.Collapsed;
        HomeView.Visibility = Visibility.Visible;
        _examMode = false;

        // 试卷分析台是盖在首页笔记区上的一层，「回笔记」的所有入口都经过这里，
        // 统一在这一处收掉，省得每个导航处理各写一遍还漏。
        HideAnalysisBoard();

        // HTML 课件库同样是盖上去的一层（0.9.126），回首页一律收起
        HideCoursewareBoard();

        // 首页一露出来，系统会把焦点交给第一个可聚焦控件（就是搜索框），
        // 「搜索」前面就多了个闪烁光标。见 ClearStartupFocus 的说明。
        ClearStartupFocus();

        // 回首页就等于离开了「从试卷库打开」这条上下文，标记必须清掉，
        // 否则下次关掉一本普通笔记的标签会莫名其妙跳进试卷库
        _returnToExam = false;

        // 首页看不到画布，别的文档没必要继续占着位图和整份 PDF 字节。
        // 当前这本留着（用户在首页和编辑页之间来回切换很频繁，
        // 每次都重渲第一屏会显得很慢）。
        _ = ReleaseIdleResourcesAsync(_active);

        SetDragArea(HomeTopBar);
        RefreshLibraryUi();
    }

    private void ShowEditor()
    {
        HomeView.Visibility = Visibility.Collapsed;
        ExamView.Visibility = Visibility.Collapsed;
        EditorView.Visibility = Visibility.Visible;

        // 浮岛跟着编辑页显示/隐藏，回首页时不要留一个孤零零的页码
        PageHud.Visibility = Visibility.Visible;

        // 直尺状态和开关对齐（两边任一走偏都会出现「关了尺子按钮还亮着」）
        if (RulerToggle.IsChecked == true && Ruler.Visibility != Visibility.Visible) ShowRuler();
        if (RulerToggle.IsChecked != true && Ruler.Visibility == Visibility.Visible) HideRuler();

        SetDragArea(EditorDragArea);

        // 进编辑页就把笔输入摆正：上一次进来可能停在色板/缩略图里，
        // 那几个临时开关一旦没回位，手写笔就会「怎么点都没反应」（鼠标反而正常）
        _openFlyouts.Clear();
        SyncCanvasInput();

        // 当前页的墨迹层先建好，别等落笔那一刻才建——那样第一笔会被吞掉
        if (_active is { Pages.Count: > 0 } session)
            EnsurePageInk(session, session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)]);

        InkProbe.Log($"SHOW EDITOR ink ready active={_active?.Entry.Title} "
                     + $"pages={_active?.Pages.Count}");

        // 每次进编辑页都回到书法笔：上次可能停在橡皮/套索/图片上，
        // 那种状态下笔点下去没有墨迹，最容易被当成「写不出字」
        ResetToDefaultTool();
        InkProbe.Log("SHOW EDITOR tool reset");

        // 视口刚恢复可见时尺寸才成立，位图要在这之后补一次。
        //
        // 0.9.45：正在打开另一本文档时跳过。那条路径会先把编辑页露出来（_active 还是旧文档），
        // 于是这里会给「马上要被切走的那本」补一整轮页位图——用户等的是新文档，
        // 后台却在渲旧文档，既抢磁盘也让新文档的首屏更晚。新文档由 ActivateAsync 自己负责。
        if (_opening.Count == 0) _ = EnsurePageBitmapsAsync();
    }

    /// <summary>
    /// 把当前工具对齐到默认书法笔。进编辑页时调用。
    ///
    /// <para>
    /// 刻意不做「记住上次用的笔」：手写笔记最常见的翻车是上次停在橡皮或套索上，
    /// 打开新笔记一笔下去什么都没留下，看起来就像写不出字。每次进来都先给一支能写的笔。
    /// 只在进编辑页时做，切标签（<c>ActivateAsync</c>）不动 —— 那会打断正在用别的笔的会话。
    /// </para>
    /// </summary>
    private void ResetToDefaultTool()
    {
        InkProbe.Log($"DEFAULT TOOL start tool={_tool} calli={ToolCalligraphy.IsChecked} "
                     + $"active={_active?.Entry.Title}");

        // ⚠️ 已经是书法笔就立刻返回，**不要顺手对整本文档重配一遍**。
        // 0.4.12 在这里无条件调 ApplyTool()，而进编辑页的这一刻正好在合成/上传页位图，
        // 一本 260 页讲义就是 260 个 InkPresenter 连着改属性 + 改输入设备——
        // 用户新建第二本笔记时就是崩在这条路径上（Microsoft.UI.Xaml.dll / 0xc000027b）。
        // 页面自己的笔属性由 EnsureLayerInk 建层时配好，这里不需要再兜。
        if (_tool == ToolKind.Calligraphy && ToolCalligraphy.IsChecked == true)
        {
            InkProbe.Log("DEFAULT TOOL already calligraphy");
            return;
        }

        ToolCalligraphy.IsChecked = true;   // 正常路径：Checked 里已经 SyncToolUi + ApplyTool
        if (_tool == ToolKind.Calligraphy)
        {
            InkProbe.Log("DEFAULT TOOL switched by event");
            return;
        }

        // _uiReady 还没就位时 Checked 里会直接 return，这里补一次，保证状态一致
        _tool = ToolKind.Calligraphy;
        SyncToolUi();
        ApplyTool();

        InkProbe.Log("DEFAULT TOOL forced");
    }

    private void BackHome_Click(object sender, RoutedEventArgs e)
    {
        if (_active is not null)
        {
            _active.ScrollY = _scrollY;

            // 记下停在第几页：下次（哪怕关掉标签、甚至重启软件）再打开能回到这里
            _active.Entry.LastPage = _active.PageIndex;
            NoteLibrary.Current.Save();
        }

        // 从试卷库点进来的，返回时还回试卷库——直接扔回笔记首页会让人以为走错了
        if (_returnToExam)
        {
            _returnToExam = false;
            ShowExamBoard();
            return;
        }

        ShowHome();
    }

    // ==================== 打开 / 关闭文档 ====================

    /// <summary>
    /// 正在打开中的笔记 Id。打开一本 PDF 要读文件、解析页表、建页面，
    /// 期间卡片还是可点的；用户多戳一下就会走进同一个分支，建出两套页面、
    /// 标签栏里出现两个一模一样的标题（这就是「有时会出现两个相同的 PDF」）。
    /// </summary>
    private readonly HashSet<string> _opening = [];

    /// <summary>
    /// 加载遮罩的延迟句柄。打开一本笔记如果 200ms 内就完成了，遮罩闪一下反而
    /// 显得卡；延迟到 220ms 才真显示，期间完成就整个取消。
    /// </summary>
    private CancellationTokenSource? _loadingCts;

    /// <summary>
    /// PDF 引擎预热（0.7.6）。
    ///
    /// <para>
    /// pdfium.dll 的加载、CJK 字体与图像解码器的初始化、以及第一次 xref 解析，
    /// 都要等「第一次真正解析 PDF」时才付。实测冷机第一次点开一本 86MB 讲义：
    /// 第 0 页渲染 419ms，紧接着第 1 页只要 33ms —— 差的那 380ms 全是这段一次性开销，
    /// 用户看到的就是「点了卡片先白等半秒」。启动后趁首页还在加载，用一份一页的
    /// 空 PDF 走一遍同样的入口把它提前摊掉，用户点开时已经是热态。
    /// </para>
    ///
    /// <para>
    /// 刻意走 <c>PDFtoImage.Conversion</c> 而不是自己 P/Invoke：初始化的必须是应用
    /// 真正要用的那一套库状态，免得出现两份实例互相踩。
    /// </para>
    /// </summary>
    private static void WarmUpPdfEngine()
    {
        try
        {
            using var buffer = new MemoryStream();
            var seed = new PdfSharp.Pdf.PdfDocument();
            seed.AddPage();
            seed.Save(buffer, false);

            _ = PDFtoImage.Conversion.GetPageCount(buffer.ToArray());
        }
        catch
        {
            // 预热失败没有任何影响：真打开时该初始化什么还是初始化什么
        }
    }

    private async Task OpenEntryAsync(NoteEntry entry)
    {
        if (!_opening.Add(entry.Id)) return;
        AppSettings.SetLastOpened(entry.Id);

        // 从首页或试卷库点开时立刻切到编辑页，但**不弹转圈遮罩**（0.6.1）。
        // 实测端到端只有 ~0.7s，其中 260 页全部建完仅 200ms；遮罩一出现，
        // 反而把「打开」这件事显出一个多余的过程，用户看到的就是「转圈再出内容」。
        // 现在切过去纸面就在那儿，页面随建随补，观感是一点就开。
        var fromHome = HomeView.Visibility == Visibility.Visible
                       || ExamView.Visibility == Visibility.Visible;
        if (fromHome)
        {
            ShowEditor();
            // 0.9.45 埋点：这一行之后如果日志就断了，说明崩在「切完视图的下一帧」，
            // 而不是打开文档本身（这个路径以前完全没有日志，只能猜）。
            InkProbe.Log($"OPEN stage editor-shown {entry.Title}");

            // 0.9.80：ShowEditor 里会把工具重置成书法笔（一排笔图标染色 + 色点 + 粗细圆点），
            // 紧接着 BuildPages 又要往 PagesHost 挂整本页面的画布。两件事同帧时合成层压力最大，
            // 崩溃日志正是停在 BUILD 之后那一帧。先让「切视图 + 换工具」这一帧提交出去。
            await LetCompositorSettleAsync();
        }

        // 0.4.20：串行化。连点两本不同笔记时，两路 BuildPages / ReleaseIdle 会并发
        // 操作视觉树与纹理，合成层直接 fail-fast。排队后一次只建一本；
        // 等待期间上面已经 ShowLoading，用户不会觉得「点了没反应」。
        await _openGate.WaitAsync();
        InkProbe.Log($"OPEN stage gate {entry.Title}");
        try
        {
            var session = _sessions.FirstOrDefault(s => s.Entry.Id == entry.Id);

            if (session is null)
            {
                // 开新文档之前先把别的文档的大块资源还掉。
                // 尤其是「两本大 PDF 之后再点一本笔记」这条路：前两本的位图
                // 加上各自的整份字节，已经没有余量再给新文档铺页面了
                // （表现就是新开的笔记纸面一片白，然后卡死、闪退）。
                await ReleaseIdleResourcesAsync(null);
                InkProbe.Log("OPEN stage resources-released");

                var doc = default(PdfDocument);
                var pageCount = Math.Max(1, entry.PageCount);

                // 读笔记文件是纯 IO：整份 fnote 读进内存再反序列化（含每页 ISF）。
                // 以前这里是同步调用，占着 UI 线程跑——260 页的 PDF 笔记能把界面顶住
                // 好几百毫秒，用户看到的就是「点了卡片半天不动」。挪到后台，
                // 顺便和下面 PdfDocument.Open 并行，两件事本来就不互相依赖。
                var fileTask = Task.Run(() => NoteStore.Load(entry.Id));
                var openWatch = System.Diagnostics.Stopwatch.StartNew();

                try
                {
                    if (entry.IsPdf)
                    {
                        var path = NoteLibrary.Current.PdfPathOf(entry);
                        doc = await Task.Run(() => PdfDocument.Open(path));
                        pageCount = doc.PageCount;
                        entry.PageCount = pageCount;
                        InkProbe.Log($"OPEN pdf {openWatch.ElapsedMilliseconds}ms pages={pageCount}");
                    }
                }
                catch (Exception ex)
                {
                    // 失败路径马上切回首页，后台那个读文件的任务不等了，
                    // 但要把它的异常观察掉，别留成 UnobservedTaskException
                    _ = fileTask.ContinueWith(static t => _ = t.Exception,
                                              TaskContinuationOptions.OnlyOnFaulted);

                    await ShowMessageAsync("打不开这本笔记", ex.Message);
                    HideLoading();

                    // 从试卷库来的还回试卷库：把人扔到笔记首页，等于这次点击凭空消失
                    if (_returnToExam)
                    {
                        _returnToExam = false;
                        ShowExamBoard();
                    }
                    else if (fromHome)
                    {
                        ShowHome();
                    }

                    return;
                }

                var file = await fileTask;
                openWatch.Stop();
                InkProbe.Log($"OPEN store {openWatch.ElapsedMilliseconds}ms total");
                var restored = file?.Pages ?? [];
                // 空白笔记永远留一页空白在末尾，滚到底就能继续写；
                // PDF 的页数与文件一致，不追加。
                var total = Math.Max(pageCount, restored.Count);
                if (doc is null) total += 1;
                total = Math.Max(1, total);

                session = new EditorSession
                {
                    Entry = entry,
                    Doc = doc,
                    PageInk = Normalize(restored, total),
                    PageLayers = NormalizeLayers(file?.Layers, restored, total),
                    PageTexts = NormalizeTexts(file?.Texts, total),
                    PageImages = NormalizeImages(file?.Images, total),
                    PageTapes = NormalizeTapes(file?.Tapes, total),
                    PageBands = NormalizeBands(file?.Bands, total),

                    // 页面留白（1.1.0）：每页四边 + 留白区纸型；老存档没有 → 全 0
                    PageMargins = NormalizeMargins(file?.Margins, total,
                        entry.MarginSeed.Clone().Clamped()),
                    PageMarginPapers = NormalizeMarginPapers(file?.MarginPapers, total,
                        PaperKind.CleanMargin(entry.MarginPaper)),
                    MarginSeed = entry.MarginSeed.Clone().Clamped(),
                    MarginPaperSeed = PaperKind.CleanMargin(entry.MarginPaper),

                    // 每页纸型。PDF 页面上没有纸张底纹，这里给什么都不影响显示
                    PaperSeeds = doc is null
                        ? NormalizePapers(entry.PagePapers, total, entry.Paper)
                        : []
                };

                // 图片只存文件名，目录按笔记 Id 推出来：这里把 Id 补进去，
                // 后面无论从页面还是从会话里取，都能算出完整路径
                foreach (var pageImages in session.PageImages)
                    foreach (var image in pageImages)
                        if (string.IsNullOrEmpty(image.NoteId)) image.NoteId = entry.Id;

                await BuildPagesAsync(session);

                _sessions.Add(session);
                AddTab(session);

                // 0.9.80：BUILD 把整本页面的画布一次性挂进 PagesHost，紧接着 ActivateAsync
                // 还要挂 Surface、排布局、配笔输入。这些全挤在同一帧时，合成层会 fail-fast
                // （崩溃日志就停在 "TAB stage laid out" 之后、release-idle 之前）。
                // 先让这一帧提交出去，再继续下面的激活。
                await LetCompositorSettleAsync();
            }

            // 首屏计时（0.7.6 诊断用）：从「开始激活这本」到「第一张页位图贴上去」。
            // 这一段就是用户眼里的「白纸时间」，调渲染顺序前后靠它对数。
            _firstPaintWatch.Restart();
            _firstPaintLogged = false;

            await ActivateAsync(session);

            // 0.9.80：从首页进来时上面已经 ShowEditor 过一次（要让用户先看到编辑页），
            // 这里再调一遍会把 ResetToDefaultTool / EnsurePageInk / 补位图 全部重跑，
            // 等于在刚挂好的树上又刷一轮。只在非首页路径补这一下。
            if (!fromHome) ShowEditor();

            LogResourceState("open " + entry.Title);
        }
        finally
        {
            _openGate.Release();
            HideLoading();
            _opening.Remove(entry.Id);
        }
    }

    /// <summary>
    /// 全局 UnhandledException 吞掉异常后的轻量复位（0.4.20）。
    ///
    /// <para>
    /// 不重建任何东西，只把「可能停在半路」的几个开关收回正常态：
    /// 浮层记录、浮层指针、切标签标志、套索旋转态与套索层可见性、画布输入。
    /// 每一步单独 try —— 异常路径里绝不能再二次崩溃。
    /// </para>
    /// </summary>
    internal void RecoverFromUnhandled()
    {
        try { _openFlyouts.Clear(); } catch { }
        try { _overlayPointerIds.Clear(); } catch { }
        try { _switchingTab = false; _pendingSwitch = null; } catch { }
        try { _lassoRotating = false; ClearLasso(); } catch { }
        try { SyncCanvasInput(); } catch { }
        InkProbe.Log("UNHANDLED recovered");
    }

    /// <summary>
    /// 资源埋点（0.4.20）。进编辑页 / 切文档时打一行。
    /// 崩溃是合成层 fail-fast，托管层抓不到栈，只能靠「崩溃前的资源曲线」
    /// 判断是不是位图 / 墨迹层在单调累积。
    /// </summary>
    private void LogResourceState(string tag)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();

            var pages = _sessions.Sum(s => s.Pages.Count);
            var inkLayers = 0;
            var bitmaps = 0;
            foreach (var s in _sessions)
                foreach (var p in s.Pages)
                {
                    if (p.HasBitmap) bitmaps++;
                    foreach (var l in p.Layers)
                        if (l.Ink is not null) inkLayers++;
                }

            InkProbe.Log($"MEM {tag} sessions={_sessions.Count} pages={pages} " +
                         $"ink={inkLayers} bmp={bitmaps} " +
                         $"ws={proc.WorkingSet64 / 1048576}MB " +
                         $"priv={proc.PrivateMemorySize64 / 1048576}MB " +
                         $"handles={proc.HandleCount}");
        }
        catch
        {
            // 埋点绝不能影响主流程
        }
    }

    private async void ShowLoading(string text)
    {
        if (LoadingPanel is null) return;

        LoadingText.Text = text;

        _loadingCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadingCts = cts;

        // 220ms 内开完（小笔记、已经在缓存里）就干脆不出现遮罩，
        // 避免「白屏闪一下 → 内容出来」这种最像卡顿的观感
        try
        {
            await Task.Delay(220, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cts.IsCancellationRequested || LoadingPanel is null) return;

        LoadingRing.IsActive = true;
        LoadingPanel.Visibility = Visibility.Visible;
    }

    private void HideLoading()
    {
        _loadingCts?.Cancel();
        _loadingCts = null;

        if (LoadingPanel is null) return;
        LoadingRing.IsActive = false;
        LoadingPanel.Visibility = Visibility.Collapsed;
    }

    private static List<byte[]?> Normalize(List<byte[]?>? pages, int count)
    {
        var list = pages ?? [];
        while (list.Count < count) list.Add(null);
        if (list.Count > count) list.RemoveRange(count, list.Count - count);
        return list;
    }

    private static List<List<TextObject>> NormalizeTexts(List<List<TextObject>>? texts, int count)
    {
        var list = texts ?? [];
        while (list.Count < count) list.Add([]);
        if (list.Count > count) list.RemoveRange(count, list.Count - count);
        return list;
    }

    private static List<List<ImageObject>> NormalizeImages(List<List<ImageObject>>? images, int count)
    {
        var list = images ?? [];
        while (list.Count < count) list.Add([]);
        if (list.Count > count) list.RemoveRange(count, list.Count - count);
        return list;
    }

    private static List<List<TapeObject>> NormalizeTapes(List<List<TapeObject>>? tapes, int count)
    {
        var list = tapes ?? [];
        while (list.Count < count) list.Add([]);
        if (list.Count > count) list.RemoveRange(count, list.Count - count);
        return list;
    }

    /// <summary>每页的空白书写区对齐到页数（老存档没有这一项 → 全是空表）。</summary>
    private static List<List<PageBand>> NormalizeBands(List<List<PageBand>>? bands, int count)
    {
        var list = bands ?? [];
        while (list.Count < count) list.Add([]);
        if (list.Count > count) list.RemoveRange(count, list.Count - count);

        // 顺手把高度是 0 / 负数的脏数据剔掉，免得算出负数页高
        foreach (var pageBands in list)
            pageBands.RemoveAll(b => !(b.H > 1) || double.IsNaN(b.At) || double.IsNaN(b.H));

        return list;
    }

    /// <summary>
    /// 每页留白对齐到页数（1.1.0）。存档里没有的页（空白笔记末尾那页缓冲页、或老存档）
    /// 一律按「新页留白种子」出生 —— 用户勾过「包含以后新增的页」时，翻到底接着写的新页
    /// 就该和上面几页一样有留白。
    /// </summary>
    private static List<PageMargin> NormalizeMargins(List<PageMargin>? margins, int count, PageMargin seed)
    {
        var list = new List<PageMargin>(count);

        for (var i = 0; i < count; i++)
        {
            var margin = margins is not null && i < margins.Count ? margins[i] : null;
            list.Add(margin is null ? seed.Clone().Clamped() : margin.Clone().Clamped());
        }

        return list;
    }

    /// <summary>每页留白区纸型对齐到页数（1.1.0）。</summary>
    private static List<string> NormalizeMarginPapers(List<string>? papers, int count, string seed)
    {
        var list = new List<string>(count);

        for (var i = 0; i < count; i++)
        {
            var kind = papers is not null && i < papers.Count ? papers[i] : seed;
            list.Add(PaperKind.CleanMargin(kind));
        }

        return list;
    }

    /// <summary>
    /// 每页图层对齐到页数。读回来的图层列表（file.Layers）和页数（restored.Count）
    /// 可能不一致；缺的页补「单层空图层」，多的截掉。
    /// </summary>
    private static List<List<StoredLayer>> NormalizeLayers(
        List<List<StoredLayer>>? layers, List<byte[]?> restored, int count)
    {
        var list = layers ?? [];

        while (list.Count < count)
        {
            // 缺的页：优先从同页的旧 ISF 兜底成单层，否则空单层
            var i = list.Count;
            var isf = i < restored.Count ? restored[i] : null;
            list.Add(
            [
                new StoredLayer
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "图层 1",
                    Visible = true,
                    Ink = isf is { Length: > 0 } ? isf : null
                }
            ]);
        }

        if (list.Count > count) list.RemoveRange(count, list.Count - count);

        // 某页图层列表为空（理论上不该发生，但兜底）
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Count == 0)
            {
                list[i] =
                [
                    new StoredLayer
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = "图层 1",
                        Visible = true,
                        Ink = i < restored.Count && restored[i] is { Length: > 0 } r ? r : null
                    }
                ];
            }
        }

        return list;
    }

    /// <summary>
    /// 每页纸型对齐到页数：缺的按笔记默认纸型补，多的截掉，不认识的字符串当网格。
    /// 老数据没有 PagePapers（null）时，整本都用 Entry.Paper。
    /// </summary>
    private static List<string> NormalizePapers(List<string>? papers, int count, string fallback)
    {
        fallback = CleanPaper(fallback);

        var list = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var kind = papers is not null && i < papers.Count ? papers[i] : fallback;
            list.Add(CleanPaper(kind));
        }
        return list;
    }

    /// <summary>
    /// 按会话里的页表把 PageView 全建出来。
    ///
    /// 注意这里只建「空纸」（投影 + 白底 + 位图层），不建 InkCanvas：
    /// 一个 InkCanvas 就要初始化一整套 InkPresenter，200 页 PDF 光这个就好几秒。
    /// 墨迹层交给 EnsureNearInkAsync 按视口位置补，通常同时只存在三五页。
    /// </summary>
    private async Task BuildPagesAsync(EditorSession session)
    {
        session.Surface.Children.Clear();
        session.Pages.Clear();

        InkProbe.Log($"BUILD start pages={session.PageInk.Count} " +
                     $"kind={(session.Doc is null ? "note" : "pdf")} paper={session.Entry.Paper}");

        for (var i = 0; i < session.PageInk.Count; i++)
        {
            var page = CreatePageView(session, i);
            session.Pages.Add(page);
            session.Surface.Children.Add(page.Shadow);
            session.Surface.Children.Add(page.Frame);

            // 0.4.20：每 24 页让出一次 UI 线程。
            // 一本 260 页讲义 × 每页 6~7 个视觉元素，以前一口气同步建完，UI 线程被占死
            // 好几秒（用户看到的就是「卡住」），期间合成层还要处理纹理上传，很容易 fail-fast。
            // 分批后总耗时略增，但界面会呼吸，合成层也有机会把已提交的批次消化掉。
            if ((i + 1) % 24 == 0) await Task.Yield();
        }

        LayoutPages(session);

        // 回到上次读到的那一页。放在建墨迹层之前，才能一开始就把这一屏的页面建齐。
        var last = Math.Clamp(session.Entry.LastPage, 0, Math.Max(0, session.Pages.Count - 1));
        session.PageIndex = last;
        session.ScrollY = last <= 0 ? 0 : Math.Max(0, session.Pages[last].Top - 6);

        await EnsureNearInkAsync(session, force: true);

        // 空白笔记的纸张底图所有页共用一张，生成一次就够
        if (session.Doc is null) await ApplyPaperAsync(session);

        InkProbe.Log($"BUILD done pages={session.Pages.Count} " +
                     $"paperSet={session.Pages.Count(p => p.Background.Source is not null)}");
    }

    /// <summary>
    /// 补建视口附近的墨迹层。force=true 时一次多建几页（刚打开文档），
    /// 否则每次最多两页，避免滚动过程中反复初始化 InkPresenter 造成掉帧。
    /// </summary>
    private async Task EnsureNearInkAsync(EditorSession session, bool force = false)
    {
        if (session.Pages.Count == 0) return;

        var isActive = ReferenceEquals(session, _active);
        var scroll = isActive ? _scrollY : session.ScrollY;

        var viewH = Viewport.ActualHeight;
        if (viewH <= 0) viewH = 700;

        // 视口上下各多留一屏，滚动时才不会看到「白纸突然长出笔迹」
        var top = scroll - viewH / _zoom;
        var bottom = scroll + viewH * 2 / _zoom;

        var budget = force ? 6 : 2;

        foreach (var page in session.Pages)
        {
            if (budget <= 0) break;

            // InkCanvas 建过不代表笔迹装着：切走文档时容器会被清空来省内存，
            // 滚回来必须靠这里重新装回去。只看 Ink 非空会永久跳过，页面就空着。
            // 多图层：所有图层都装过了才跳过。
            if (page.Layers.Count > 0 && page.Layers.All(l => l.InkLoaded)) continue;

            if (page.Top + page.H < top || page.Top > bottom) continue;

            await EnsurePageInkAsync(session, page);
            budget--;
        }
    }

    /// <summary>
    /// 建当前活动图层的墨迹层（幂等）。<see cref="PageView.Ink"/> 始终指向活动层的 InkCanvas，
    /// 现有写入/擦除/套索/导出逻辑拿 <c>page.Container</c> 就是当前层，语义不变。
    /// </summary>
    private void EnsurePageInk(EditorSession session, PageView page)
    {
        if (page.Layers.Count == 0)
            page.Layers.Add(new InkLayer { Name = $"图层 {page.Layers.Count + 1}" });

        var layer = page.Layers[Math.Clamp(page.ActiveLayerIndex, 0, page.Layers.Count - 1)];
        EnsureLayerInk(session, page, layer);
        page.Ink = layer.Ink;
    }

    /// <summary>
    /// 建这一页的激光笔专用墨迹层（幂等，按需建——用不到激光笔的页不建）。
    ///
    /// <para>
    /// 它不属于任何一个图层，ZIndex 15：压在所有普通墨迹之上（激光本来就在最前面），
    /// 又低于美化文字（55），免得挡住文字。
    /// </para>
    /// </summary>
    private void EnsureLaserInk(EditorSession session, PageView page)
    {
        if (page.LaserInk is not null) return;

        var ink = new InkCanvas { Width = page.W, Height = page.H };
        Canvas.SetZIndex(ink, 15);

        // 0.9.13 起这一层**永远不接笔、永远不参与命中**（见 ApplyPenInputTo 的说明）：
        // 湿墨不吃 alpha，让它收笔就必然是「书写中一条实心红杠」。笔要穿过去落到 Frame 上，
        // 由程序按真实笔尖坐标实时描多层半透明描边（MainWindow.Ink.cs 的实时描线小节）。
        //
        // ⚠️ 这里**绝不能**用 Opacity=0 来「藏」这一层（0.4.8 就是这么写的，真机直接写不出字）：
        // 空层本来就不画任何东西，不需要藏；淡出只改 Opacity，清空时再复位成 1。
        ink.Opacity = 1;
        ink.Visibility = Visibility.Visible;
        ink.IsHitTestVisible = false;

        // 0.9.39：激光层也在合成层里，弹窗期间一起收起，别从卡片里穿出来。
        if (_inkHiddenDialogCount > 0)
        {
            _inkVisibilityBackup[ink] = ink.Visibility;
            ink.Visibility = Visibility.Collapsed;
        }

        page.LaserInk = ink;

        // 光晕画布：和激光层同尺寸、同坐标系，Z 高一档压在墨迹上面。
        // 恒不吃指针：它只是画，笔要留给下面的 InkPresenter。
        var glow = new Canvas
        {
            Width = page.W,
            Height = page.H,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(glow, 16);
        page.LaserGlowLayer = glow;

        var at = page.Frame.Children.IndexOf(page.BackDrop);
        if (at < 0) at = page.Frame.Children.Count - 1;
        page.Frame.Children.Insert(at + 1, glow);
        page.Frame.Children.Insert(at + 2, ink);

        ConfigurePresenter(page, session, ink, active: false);

        // 同上：新建的 presenter 是系统默认的圆头笔，激光笔要的压感红笔得显式写进去
        ink.InkPresenter.UpdateDefaultDrawingAttributes(CurrentInkAttributes());

        // 只挂落笔完成：补上外晕和白芯，再把这一页的到期时间往后推。
        // 不标脏、不进撤销——激光笔迹从头到尾就不属于文档内容。
        ink.InkPresenter.StrokesCollected += (_, e) =>
        {
            if (e.Strokes.Count == 0) return;

            // 0.9.13：抬笔这一帧把笔迹点亮成「白芯 + 外发光」。
            // 先补层再计时：否则淡出的第一帧可能扫在还没补完的笔迹上。
            AddLaserGlow(page, e.Strokes);

            EnqueueLaserBatch(page);
        };
    }

    /// <summary>为一个具体图层建墨迹层（幂等）。每个图层一个 InkCanvas + 一整套 InkPresenter。</summary>
    private void EnsureLayerInk(EditorSession session, PageView page, InkLayer layer)
    {
        if (layer.Ink is not null) return;

        var ink = new InkCanvas { Width = page.W, Height = page.H };

        // 实验探针：只有 --dry-probe 启动才会动 presenter，正常启动直接返回。
        // 必须早于 Loaded（也就是插入到 page.Frame.Children 之前）。
        DryProbeActivate(ink, $"page={page.Index} layer={layer.Id}");

        // 墨迹必须压在图片之上（在图上写字），又要低于美化文字（ZIndex 55）：
        // 显式给 10。多个图层叠在一起，全部用同一个 ZIndex（后插入的自然盖在前面的之上），
        // 顺序由 Layers 列表决定——列表里的先后 = 视觉上的上下。
        Canvas.SetZIndex(ink, 10);

        ink.Visibility = layer.Visible ? Visibility.Visible : Visibility.Collapsed;

        // 0.9.39：弹窗开着时新补的墨迹层也要一起收起（滚到别的页会懒建层）。
        if (_inkHiddenDialogCount > 0)
        {
            _inkVisibilityBackup[ink] = ink.Visibility;
            ink.Visibility = Visibility.Collapsed;
        }

        layer.Ink = ink;

        var at = page.Frame.Children.IndexOf(page.BackDrop);
        if (at < 0) at = page.Frame.Children.Count - 1;
        page.Frame.Children.Insert(at + 1, ink);

        var isActive = ReferenceEquals(layer, ActiveLayerOf(page));
        ConfigurePresenter(page, session, ink, isActive);

        // ⚠️ 新 InkPresenter 自带的是系统默认属性（圆头笔尖、无斜切、无压感），
        // 看着就是钢笔。不在这里拿当前工具覆盖一次，默认书法笔下新建的页写出来仍是
        // 钢笔样 —— 必须切一次工具被 ApplyToolTo 纠正才会「变回来」（0.4.11 用户报的正是这个）。
        // 默认笔是钢笔时看不出来，因为系统默认恰好就是圆头，把这个问题盖住了。
        ink.InkPresenter.UpdateDefaultDrawingAttributes(CurrentInkAttributes());

        WirePage(session, page, layer, ink);
    }

    /// <summary>当前活动层（下标越界或为空时兜底返回第 0 层）。</summary>
    private static InkLayer ActiveLayerOf(PageView page)
    {
        if (page.Layers.Count == 0)
            page.Layers.Add(new InkLayer { Name = "图层 1" });
        return page.Layers[Math.Clamp(page.ActiveLayerIndex, 0, page.Layers.Count - 1)];
    }

    /// <summary>当前活动层的 Id（撤销记录用）。</summary>
    private static string ActiveLayerId(PageView page) => ActiveLayerOf(page).Id;

    /// <summary>供撤销/重做定位指定图层（可能在当前页，也可能不是活动层）。</summary>
    private InkContainer? EnsurePageInkForLayer(EditorSession session, PageView page, InkLayer layer)
    {
        EnsureLayerInk(session, page, layer);
        return layer.Container;
    }

    /// <summary>建这一页所有图层的墨迹层并把存档里的笔迹装进去（幂等）。</summary>
    private async Task EnsurePageInkAsync(EditorSession session, PageView page)
    {
        EnsurePageInk(session, page);

        foreach (var layer in page.Layers)
        {
            EnsureLayerInk(session, page, layer);

            if (layer.InkLoaded || layer.Container is null) continue;
            layer.InkLoaded = true;

            var stored = StoredLayerAt(session, page.Index, layer.Id);
            if (stored?.Ink is { Length: > 0 } isf)
            {
                var wasSuppressed = _suppressUndo;
                _suppressUndo = true;
                try
                {
                    await InkSerializer.LoadAsync(layer.Container, isf);

                    // 0.9.54：存档里的墨迹颜色按当前主题归一化（深色下墨黑→暖白）。
                    // 存的是黑是白都无所谓，加载时统一成当前该显的颜色，来回切主题天然可逆。
                    // 这一步会重建笔迹（换 Id），必须在填 BeautifySettled 之前做。
                    // 1.4.0：画布内容始终按浅色纸面显示（深色主题只压工具栏 / 标签栏），
                    // 所以加载时不再把墨色换成深色主题的暖白。
                    var recolored = RecolorContainer(layer.Container, page, false);
                    if (recolored > 0)
                        InkProbe.Log($"INK-THEME load page={page.Index + 1} layer={layer.Id} n={recolored}");
                }
                finally { _suppressUndo = wasSuppressed; }

                // 1.1.0：这一页改过留白，但那会儿这一层还没装进画布 —— 现在把欠的偏移补上。
                // 放在标 BeautifySettled 之前（平移会重建笔迹、换 Id）。
                if (Math.Abs(layer.PendingDx) > 0.01 || Math.Abs(layer.PendingDy) > 0.01)
                {
                    var wasSuppressedMove = _suppressUndo;
                    _suppressUndo = true;
                    try { ShiftContainer(layer.Container, layer.PendingDx, layer.PendingDy, page); }
                    finally { _suppressUndo = wasSuppressedMove; }

                    layer.PendingDx = 0;
                    layer.PendingDy = 0;
                }

                // 0.9.18：从存档读出来的笔画一律算「历史内容」，自动美化不回头重认。
                // 不标的后果：打开旧笔记、随手补两笔 → 整页被重新识别一次，
                // 之前没美化过的手写（尤其公式）会被认成乱字直接替换掉。
                var loaded = 0;
                foreach (var stroke in layer.Container.GetStrokes())
                {
                    page.BeautifySettled.Add(stroke.Id);
                    loaded++;
                }

                InkProbe.Log($"BEAUTIFY settled-load page={page.Index + 1} layer={layer.Id} n={loaded} "
                             + $"total={page.BeautifySettled.Count}");
            }
        }

        // 0.4.20：ApplyPagePenInput 只配视口附近的页，滚回视口时新装的层必须在这里补配，
        // 否则这一页的笔输入还是上一轮的状态（最常见的表现：翻回来写字没墨迹）。
        // 只在自己的文档处于活动态时配 —— 后台文档的 Surface 是 Collapsed，配了没用，
        // 而且 ApplyPenInputTo 里的激光层分支是按 _active 取的，交叉配会张冠李戴。
        if (ReferenceEquals(session, _active))
            ApplyPenInputTo(page);
    }

    /// <summary>从会话的图层数据里取指定层的存档（按 Id 找；找不到退回 PageInk 兼容单层旧档）。</summary>
    private static StoredLayer? StoredLayerAt(EditorSession session, int pageIndex, string layerId)
    {
        if (pageIndex < session.PageLayers.Count)
        {
            var list = session.PageLayers[pageIndex];
            var hit = list.FirstOrDefault(l => l.Id == layerId);
            if (hit is not null) return hit;
        }

        return null;
    }

    /// <summary>导出这种全量操作前必须保证每一页都有墨迹层，否则会漏掉笔迹。</summary>
    private async Task EnsureAllInkAsync(EditorSession session)
    {
        foreach (var page in session.Pages) await EnsurePageInkAsync(session, page);
    }

    // ==================== 方格底图 ====================

    /// <summary>
    /// <summary>
    /// 纸张底图（空白笔记用）。原来是用 XAML Line 一条条画的，一页两百多条线，
    /// 现在页数变成几十页之后那样太重了——改成一张位图，同款纸张的页共享同一个 ImageSource，
    /// 内存只占一份，滚动时也不用为每页重画。
    ///
    /// 纸型是**逐页**的（每一页都可以单独换），所以这里按页取图，不再整本一张。
    /// </summary>
    private async Task ApplyPaperAsync(EditorSession session)
    {
        if (session.Pages.Count == 0) return;
        if (session.Doc is not null) return;   // PDF 页用渲染位图，不走这里

        foreach (var page in session.Pages) await ApplyPagePaperAsync(page);
    }

    /// <summary>缓存键：纸型 + 底色 + 尺寸 + 倍率。任何一项不同都得重画一张。</summary>
    private static string PaperKey(string kind, string tint, double w, double h, double scale, bool dark) =>
        $"{PaperKind.Clean(kind)}|{PaperTint.Clean(tint)}|{w:0.#}x{h:0.#}@{scale:0.###}|{(dark ? "dark" : "light")}";

    /// <summary>按纸型 + 底色取缓存底图；尺寸或倍率对不上就重画。并发调用只生成一次。</summary>
    private Task<SoftwareBitmapSource?> GetPaperSourceAsync(string kind, string tint, double w, double h, double pixelScale)
    {
        if (pixelScale <= 0) pixelScale = 1;

        // 1.4.0：纸面永远是浅色纸面；深色主题不参与页面位图上色。
        const bool dark = false;
        var key = PaperKey(kind, tint, w, h, pixelScale, dark);

        if (_paperCache.TryGetValue(key, out var known))
        {
            // 已经画好了就直接用；还在画就等同一个任务（别重复分配一张 1300×1900）
            if (!known.IsCompleted) return known;
            if (known.Status == TaskStatus.RanToCompletion && known.Result is not null) return known;
        }

        // 0.9.76：先插进字典再剪。
        //
        // 以前是先 Trim 后插入，而 Trim 开头是「Count <= 上限就返回」：正好 4 条时直接
        // 返回，插完变 5 条；下一轮又命中缓存提前 return，上限从此形同虚设。
        // 复现日志里 cache 就是这么一路涨到 5 的（每档缩放一张纸）。
        var task = BuildPaperSourceAsync(key, kind, tint, w, h, pixelScale, dark);
        _paperCache[key] = task;
        TrimPaperCache();
        return task;
    }

    /// <summary>
    /// 只淘汰「当前没有任何页面正在用」且已经画完的旧底图，并主动 Dispose。
    ///
    /// 不能像以前那样 Count>=8 就 Clear：Clear 只是扔掉字典里的引用，
    /// SoftwareBitmapSource 背后那张 2400×3600 的纹理要等 GC 才回收，
    /// 连续放大时几张老图同时压在合成层上，直接 0xC000027B。
    /// 正在被 Image.Source 引用的图必须留下（Dispose 它等于把用户眼前的纸抽掉）。
    /// </summary>
    private void TrimPaperCache()
    {
        if (_paperCache.Count <= PaperCacheLimit) return;

        // 收集所有还挂在页面上的底图（含空白书写区分出来的那几段）
        var inUse = new HashSet<SoftwareBitmapSource>();
        foreach (var session in _sessions)
        {
            foreach (var page in session.Pages)
            {
                if (page.Background.Source is SoftwareBitmapSource bg) inUse.Add(bg);
                foreach (var slice in page.BackSlices)
                    if (slice.Source is SoftwareBitmapSource ss) inUse.Add(ss);

                // 留白区那四块纹样（1.1.0）也是从这张缓存里取的图，漏掉它们
                // 等于把用户眼前的留白格线 Dispose 掉 —— 一圈格子会直接消失。
                foreach (var pattern in page.MarginPatterns)
                    if (pattern.Source is SoftwareBitmapSource ps) inUse.Add(ps);
            }
        }

        // Dictionary 的枚举顺序 ≈ 插入顺序，先淘汰最早放进去的（缩放后最不可能再用）
        var drop = _paperCache
            .Where(kv => kv.Value.Status == TaskStatus.RanToCompletion
                         && kv.Value.Result is not null
                         && !inUse.Contains(kv.Value.Result))
            .Take(_paperCache.Count - PaperCacheLimit)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in drop)
        {
            var source = _paperCache[key].Result;
            _paperCache.Remove(key);
            try { source?.Dispose(); }
            catch (Exception ex) { InkProbe.Log($"paper trim dispose {key}: {ex.GetType().Name}"); }
            InkProbe.Log($"paper trim {key}");
        }
    }

    /// <summary>
    /// 已经在缓存里的底图（只查不画）。追加页时用它把纸「立刻贴上去」，
    /// 不用等一帧 —— 但它只是加速，没命中就交给 ApplyPagePaperAsync 正常走一遍。
    /// </summary>
    private SoftwareBitmapSource? PeekPaperSource(string kind, string tint, double w, double h, double scale)
    {
        if (scale <= 0) scale = 1;

        return _paperCache.TryGetValue(PaperKey(kind, tint, w, h, scale, false), out var task)
               && task.Status == TaskStatus.RanToCompletion
            ? task.Result
            : null;
    }

    private async Task<SoftwareBitmapSource?> BuildPaperSourceAsync(
        string key, string kind, string tint, double w, double h, double scale, bool dark)
    {
        try
        {
            var pw = Math.Max(1, (int)Math.Round(w * scale));
            var ph = Math.Max(1, (int)Math.Round(h * scale));

            using var bitmap = new SoftwareBitmap(
                BitmapPixelFormat.Bgra8, pw, ph, BitmapAlphaMode.Premultiplied);

            FillPaperPixels(bitmap, pw, ph, kind, scale, tint, dark);

            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);

            InkProbe.Log($"paper build {key} -> {pw}x{ph}");
            return source;
        }
        catch (Exception ex)
        {
            // 绝不能静默：这一步失败的表现是「纸面一片白」，没有日志就完全查不出来
            InkProbe.Log($"paper build failed {key}: {ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>纸底 + 等距线，照 StarNote 的纸面写像素（0.9.128）。
    /// 横线纸：每 32 DIP 一条暖灰横线，不再有左侧那条淡红批改线；
    /// 方格纸：28 DIP 见方的暖灰网格；空白纸只有底色。
    /// 纸底按笔记本底色：米黄 #FCF7E4（默认）/ 纯白 #FFFFFF（见 <see cref="PaperTint"/>）；
    /// 导出 PDF 的 DrawPaper 走白纸，两边线色各取各的。</summary>
    private static unsafe void FillPaperPixels(SoftwareBitmap bitmap, int pw, int ph,
                                               string kind, double scale, string tint, bool dark)
    {
        using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Write);
        using var reference = buffer.CreateReference();

        var access = reference.As<IMemoryBufferByteAccess>();
        access.GetBuffer(out var raw, out var capacity);

        // SoftwareBitmap 的行跨距不保证等于 width*4，必须问缓冲区
        var stride = buffer.GetPlaneDescription(0).Stride;
        var span = new Span<byte>(raw, (int)capacity);

        // 纸底：浅色纯白；深色主题改深灰（导出 PDF 不走这里，仍是白纸）
        var (baseR, baseG, baseB) = PaperTint.ScreenRgb(tint, dark);

        for (var y = 0; y < ph; y++)
        {
            var row = span.Slice(y * stride, pw * 4);
            for (var x = 0; x < pw; x++)
            {
                row[x * 4] = baseB;
                row[x * 4 + 1] = baseG;
                row[x * 4 + 2] = baseR;
                row[x * 4 + 3] = 0xFF;
            }
        }

        if (kind is PaperKind.Blank) return;

        // 线宽：0.5 DIP（2 倍屏上正好 1 个物理像素）。0.9.128 用的是 1 DIP，
        // 在 2 倍屏上是 2 像素的浅灰，用户并排比 StarNote 时觉得"又粗又糊"。
        var thickness = Math.Max(1, (int)Math.Round(scale * PaperTint.LineWeightDip));

        // 纸面四周那圈留白：StarNote 的格线不顶到纸边，外面留一圈纸色。
        // 0.9.129 起左右/上下留白严格对称（原来从左边按固定格距往右铺，
        // 余数全堆在右边，最右一条格线离右边框只剩 17px，看着像"双线"）。
        var inset = (int)Math.Round(PaperTint.PageInset * scale);
        var fx0 = Math.Clamp(inset, 0, Math.Max(0, pw - 2));
        var fy0 = Math.Clamp(inset, 0, Math.Max(0, ph - 2));
        var fx1 = Math.Max(fx0 + 1, pw - 1 - inset);
        var fy1 = Math.Max(fy0 + 1, ph - 1 - inset);
        var innerW = fx1 - fx0;
        var innerH = fy1 - fy0;

        if (kind is PaperKind.Lined)
        {
            var (lr, lg, lb) = PaperTint.ScreenRuledRgb(dark, tint);

            // 行距等分：整行数铺满纸芯，最后一条横线不会剩半格的空档
            var rows = Math.Max(1, (int)Math.Round(innerH / (PaperTint.RuledStep * scale)));
            var rowStep = innerH / (double)rows;
            for (var i = 1; i < rows; i++)
                FillRowPixels(span, stride, pw, (int)Math.Round(fy0 + i * rowStep), thickness,
                              lr, lg, lb, fx0, fx1 + 1);

            // 0.9.128：左侧那条淡红批改线去掉了 —— StarNote 的横线纸上没有这道红线
            return;
        }

        var (gr, gg, gb) = PaperTint.ScreenGridRgb(dark, tint);

        // 格距等分：cols/rows 取最接近原格距的整数格，实际格距 = 纸芯宽 / 格数。
        // 这样第一列贴左框、最后一列贴右框，四条边就是最外圈的格线本身 ——
        // 不再另画一条更深的"外框"，也就不会出现右边两条线挤在一起的情况。
        var cols = Math.Max(1, (int)Math.Round(innerW / (PaperTint.GridStep * scale)));
        var rowsG = Math.Max(1, (int)Math.Round(innerH / (PaperTint.GridStep * scale)));
        var stepX = innerW / (double)cols;
        var stepY = innerH / (double)rowsG;

        for (var i = 0; i <= cols; i++)
            FillColumnPixels(span, stride, ph, (int)Math.Round(fx0 + i * stepX), thickness,
                             gr, gg, gb, fy0, fy1 + 1);

        for (var j = 0; j <= rowsG; j++)
            FillRowPixels(span, stride, pw, (int)Math.Round(fy0 + j * stepY), thickness,
                          gr, gg, gb, fx0, fx1 + 1);
    }

    /// <summary>在纸底位图上画一条横线（<paramref name="y"/> 是起始行，向下 <paramref name="thickness"/> 行）。
    /// <paramref name="x0"/>/<paramref name="x1"/> 限定横向范围（不含 x1），用来避开纸面留白。</summary>
    private static void FillRowPixels(Span<byte> span, int stride, int pw, int y, int thickness,
                                      byte r, byte g, byte b, int x0 = 0, int x1 = -1)
    {
        if (x1 < 0) x1 = pw;
        x0 = Math.Max(0, x0);
        x1 = Math.Min(pw, x1);
        if (x1 <= x0) return;

        for (var t = 0; t < thickness; t++)
        {
            var yy = y + t;
            if (yy < 0) continue;

            var o = yy * stride;
            // 0.9.74 修正：原来判界写的是 `yy * 4`，量纲不对（真实偏移是 yy*stride）。
            // 最后一行再叠 buff 到线宽之外时判不出来，会写出缓冲区。
            if (o < 0 || o + pw * 4 > span.Length) continue;

            o += x0 * 4;
            for (var x = x0; x < x1; x++)
            {
                span[o] = b;
                span[o + 1] = g;
                span[o + 2] = r;
                span[o + 3] = 0xFF;
                o += 4;
            }
        }
    }

    /// <summary>在纸底位图上画一条竖线（<paramref name="x"/> 是起始列，向右 <paramref name="thickness"/> 列）。
    /// <paramref name="y0"/>/<paramref name="y1"/> 限定纵向范围（不含 y1），用来避开纸面留白。</summary>
    private static void FillColumnPixels(Span<byte> span, int stride, int ph, int x, int thickness,
                                         byte r, byte g, byte b, int y0 = 0, int y1 = -1)
    {
        if (y1 < 0) y1 = ph;
        y0 = Math.Max(0, y0);
        y1 = Math.Min(ph, y1);
        if (y1 <= y0) return;

        for (var t = 0; t < thickness; t++)
        {
            var xx = x + t;
            if (xx < 0) continue;

            for (var y = y0; y < y1; y++)
            {
                var o = y * stride + xx * 4;
                if (o + 3 >= span.Length) continue;

                span[o] = b;
                span[o + 1] = g;
                span[o + 2] = r;
                span[o + 3] = 0xFF;
            }
        }
    }

    private PageView CreatePageView(EditorSession session, int index)
    {
        double w, baseH;

        if (session.Doc is not null && index < session.Doc.PageCount)
            (w, baseH) = ComputeDisplaySize(session.Doc.Pages[index]);
        else
            (w, baseH) = ComputeDisplaySize(NotePage);

        // ---- 1.1.0 页面留白 ----
        // 每页的四边留白（打开时从 .fnote 读进来）；超出页数的新页按会话的「种子」出生。
        var margin = index < session.PageMargins.Count
            ? session.PageMargins[index].Clone().Clamped()
            : session.MarginSeed.Clone().Clamped();

        var marginPaper = index < session.PageMarginPapers.Count
            ? PaperKind.CleanMargin(session.PageMarginPapers[index])
            : PaperKind.CleanMargin(session.MarginPaperSeed);

        // 原纸宽 / 原纸高留着给底图和导出用；页面本体是「原纸 + 留白」（+ 旧的空白带）。
        var baseW = w;

        // 这一页插过空白书写区的话，纸面比原始高度长。
        // 底图仍然是按 BaseH 摆的，多出来的是纯白纸（见 BuildBackdrop）。
        var bands = index < session.PageBands.Count ? session.PageBands[index] : [];

        // 下面一律按「整页尺寸」建视觉元素，所以直接把 w/h 换成整页口径。
        w = baseW + margin.SumX;
        var h = baseH + margin.SumY + PageBand.Total(bands);

        var shadow = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            IsHitTestVisible = false
        };
        ApplySoftShadow(shadow, blur: 30, opacity: 0.13f, offsetY: 8);

        var frame = new Grid { Width = w, Height = h, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };

        // 纸底色板（最底层）：空白页、留白区、插了空白带露出来的那条缝，看到的都是这一层。
        // 颜色不在这里定死 —— ApplyPagePaperAsync 会按笔记本的底色刷上去。
        var paperBase = new Border
        {
            Background = Res("Paper"),
            BorderBrush = Res("PaperEdge"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5)
        };
        frame.Children.Add(paperBase);

        // 底图容器：空白页没有位图，PDF 页在这里铺渲染出来的页图。
        // 墨迹层和激光层不在这里建——见 EnsurePageInk，按视口位置补。
        //
        // 为什么不是一个 Image 就完事：① 插过空白书写区的页，PDF 底图要切成好几段
        // 摆回各自的 Y；② 有留白的页，原页要按 (L, T) 偏移，留白区还要单独铺纹样。
        // 它们横竖都得有个共同锚点，而且「图层插在底图之后」也要有个稳定的参照物。
        var backdrop = new Canvas
        {
            Width = w,
            Height = h,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(backdrop, 0);

        var background = new Image
        {
            Width = baseW,
            Height = baseH,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(background, 1);
        backdrop.Children.Add(background);
        frame.Children.Add(backdrop);

        var page = new PageView
        {
            Index = index,
            Frame = frame,
            Shadow = shadow,
            Background = background,
            BackDrop = backdrop,
            BaseH = baseH,
            BaseW = baseW,
            W = w,
            H = h,
            Margin = margin,
            MarginPaper = marginPaper,
            IsDocPage = session.Doc is not null,
            Paper = PaperOf(session, index),
            Tint = PaperTint.Clean(session.Entry.Tint),
            PaperBase = paperBase
        };

        foreach (var band in bands) page.Bands.Add(band.Clone());
        BuildBackdrop(page);

        // 图层：从存档数据还原（Id/名字/可见性）。墨迹本身懒加载。
        if (index < session.PageLayers.Count)
        {
            foreach (var stored in session.PageLayers[index])
                page.Layers.Add(new InkLayer { Id = stored.Id, Name = stored.Name, Visible = stored.Visible });
        }

        // 兜底：存档里这页没有图层（理论上 NormalizeLayers 已保证至少一层），给个空图层
        if (page.Layers.Count == 0)
            page.Layers.Add(new InkLayer { Name = "图层 1" });

        // 墨迹层和激光层是懒建的（见 EnsurePageInk），presenter 配置和事件
        // 也跟着延迟到那时才做——这里 page.Ink 还是 null，不能碰。

        // 套索层：独立 Canvas，压在墨迹层之上（ZIndex 60，墨迹层默认 0）。
        // 平时 Collapsed，只有套索工具激活时才显形——常驻一层透明 Canvas
        // 会平白多一次命中测试，还没什么用。
        var lasso = new Canvas
        {
            Width = w,
            Height = h,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Visibility = Visibility.Collapsed
        };
        Canvas.SetZIndex(lasso, 60);
        frame.Children.Add(lasso);
        page.Lasso = lasso;
        WireLasso(page);

        // 文字层（手写美化的产物）：压在墨迹之上、套索之下。
        // 它本身是透明的、没有 Background，只有文字块自己参与命中；
        // 文字块平时 IsHitTestVisible=false，笔直接穿过去写字，橡皮时才打开。
        var texts = new Canvas { Width = w, Height = h };
        Canvas.SetZIndex(texts, 55);
        frame.Children.Add(texts);
        page.TextLayer = texts;

        // 图片层：ZIndex 5，压在白纸之上、墨迹（ZIndex 10）之下。
        // 容器不吃指针——图片的命中和拖动都在视口的指针逻辑里按几何算，
        // 因为墨迹层不接笔时笔是普通指针，事件到 Viewport 最方便统一处理。
        var images = new Canvas
        {
            Width = w,
            Height = h,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(images, 5);
        frame.Children.Add(images);
        page.ImageLayer = images;

        // 胶带层（0.9.29）：ZIndex 56 —— 盖在墨迹(10)、激光(16)、文字(55)之上，
        // 套索(60)之下。恒不吃指针：贴/掀全在视口按几何判定，免得动到笔的命中测试。
        var tapes = new Canvas
        {
            Width = w,
            Height = h,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(tapes, 56);
        frame.Children.Add(tapes);
        page.TapeLayer = tapes;

        // 选中框 / 缩放手柄 / 旋转手柄：画在最上层，同样不吃指针
        var editLayer = new Canvas
        {
            Width = w,
            Height = h,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        Canvas.SetZIndex(editLayer, 70);
        frame.Children.Add(editLayer);
        page.ImageEditLayer = editLayer;

        if (index < session.PageTexts.Count) page.Texts.AddRange(session.PageTexts[index]);
        RenderTexts(page);

        if (index < session.PageTapes.Count) page.Tapes.AddRange(session.PageTapes[index]);
        RenderTapes(page);

        if (index < session.PageImages.Count)
        {
            foreach (var image in session.PageImages[index])
            {
                if (string.IsNullOrEmpty(image.NoteId)) image.NoteId = session.Entry.Id;
                page.Images.Add(image);
            }
        }
        RenderImages(page);

        // 0.9.91：纸角那颗「⋯」撤掉了 —— 本页操作全部搬进工具栏图标打开的侧栏，
        // 页面上不再有任何常驻按钮压着纸（投影时也干净）。
        page.MenuButton = null;

        return page;
    }

    // ==================== 页管理 ====================

    /// <summary>三种纸张样式。任何不认识的字符串都当网格处理（老数据兜底）。</summary>
    private static bool IsPaperKind(string? kind) => PaperKind.IsValid(kind);

    private static string CleanPaper(string? kind) => PaperKind.Clean(kind);

    /// <summary>按页号取纸型：先看打开时的快照，超出就用整本默认。</summary>
    private static string PaperOf(EditorSession session, int index) =>
        index >= 0 && index < session.PaperSeeds.Count
            ? CleanPaper(session.PaperSeeds[index])
            : CleanPaper(session.Entry.Paper);

    /// <summary>
    /// 把每页的若干「按页存」的列表补齐到当前页数。
    ///
    /// PageTexts / PageImages 平时不跟着 Pages 一起 Add（只有打开时才有内容），
    /// 页数变多时它们会比 Pages 短。插页/删页前必须先补齐，
    /// 否则 Insert(index, ...) 直接越界，而错位又会让文字图片跑到别的页上。
    /// </summary>
    private static void PadPageLists(EditorSession session)
    {
        var fallback = CleanPaper(session.Entry.Paper);

        while (session.PageInk.Count < session.Pages.Count) session.PageInk.Add(null);
        while (session.PageTexts.Count < session.Pages.Count) session.PageTexts.Add([]);
        while (session.PageImages.Count < session.Pages.Count) session.PageImages.Add([]);
        while (session.PageTapes.Count < session.Pages.Count) session.PageTapes.Add([]);
        while (session.PageBands.Count < session.Pages.Count) session.PageBands.Add([]);
        while (session.PageMargins.Count < session.Pages.Count)
            session.PageMargins.Add(session.MarginSeed.Clone().Clamped());
        while (session.PageMarginPapers.Count < session.Pages.Count)
            session.PageMarginPapers.Add(PaperKind.CleanMargin(session.MarginPaperSeed));
        while (session.PaperSeeds.Count < session.Pages.Count) session.PaperSeeds.Add(fallback);
        while (session.PageLayers.Count < session.Pages.Count) session.PageLayers.Add([]);
    }

    /// <summary>页序变了之后把每页的 Index 重新按当前位置写一遍。</summary>
    private static void RenumberPages(EditorSession session)
    {
        for (var i = 0; i < session.Pages.Count; i++) session.Pages[i].Index = i;
    }

    /// <summary>
    /// 把脏页的墨迹序列化进图层数据（PageLayers）。
    ///
    /// 插页 / 删页会让页号整体移动，Dirty 里存的是旧页号，之后就不作数了。
    /// 所以在动页序之前必须先把脏页落地，然后才能安全地清空 Dirty。
    /// </summary>
    private static async Task FlushDirtyInkAsync(EditorSession session)
    {
        foreach (var index in session.Dirty.ToArray())
        {
            if (index < 0 || index >= session.Pages.Count)
            {
                session.Dirty.Remove(index);
                continue;
            }

            var page = session.Pages[index];

            // 把每个图层的容器墨迹写回 PageLayers（按 Id 对齐，不按下标）
            var layers = EnsureLayerData(session, index, page);
            foreach (var layer in page.Layers)
            {
                if (layer.Container is not { } container) continue;

                var isf = await InkSerializer.SaveAsync(container);
                var stored = layers.FirstOrDefault(l => l.Id == layer.Id);
                if (stored is not null)
                    stored.Ink = isf;
                else
                    layers.Add(new StoredLayer { Id = layer.Id, Name = layer.Name, Visible = layer.Visible, Ink = isf });
            }

            // PageInk 同步成当前活动层（兼容旧路径，导出/缩略图快速取当前层）
            var active = ActiveLayerOf(page);
            if (active.Container is not null)
                session.PageInk[index] = await InkSerializer.SaveAsync(active.Container);

            // 只移除这一轮真正写回的页号。以前结尾是 Dirty.Clear()：保存 await
            // 期间用户新写出来的脏页会被一起清掉，下一次保存就漏掉那一笔。
            session.Dirty.Remove(index);
        }
    }

    /// <summary>确保某页在会话里有图层数据列表，并保持与运行时 PageView.Layers 的 Id/名/可见性一致。</summary>
    private static List<StoredLayer> EnsureLayerData(EditorSession session, int index, PageView page)
    {
        while (session.PageLayers.Count <= index)
            session.PageLayers.Add([]);

        var list = session.PageLayers[index];

        // 运行时可能新建/删除了图层，这里以 PageView.Layers 为准对齐（删除的从数据里摘掉）
        var result = new List<StoredLayer>(page.Layers.Count);
        foreach (var layer in page.Layers)
        {
            var stored = list.FirstOrDefault(l => l.Id == layer.Id);
            if (stored is null)
            {
                result.Add(new StoredLayer { Id = layer.Id, Name = layer.Name, Visible = layer.Visible });
            }
            else
            {
                // 名字/可见性可能被改过，以运行时为准
                result.Add(new StoredLayer
                {
                    Id = stored.Id,
                    Name = layer.Name,
                    Visible = layer.Visible,
                    Ink = stored.Ink
                });
            }
        }

        session.PageLayers[index] = result;
        return result;
    }

    // 0.9.91：原来这里建的是每页右上角的「⋯」按钮（CreatePageMenuButton + BuildPageMenu）。
    // 那些操作全部搬进了工具栏那颗图标打开的「导出与页面」侧栏（MainWindow.SidePanel.cs），
    // 一份代码一个入口，免得以后加页面操作要改两处、改漏一处。

    /// <summary>在 <paramref name="index"/> 处插一页（0 = 最前，Count = 追加）。</summary>
    private async Task InsertPageAsync(EditorSession session, int index, string paper)
    {
        if (session.Doc is not null) return;
        if (session.Pages.Count >= 300) return;

        index = Math.Clamp(index, 0, session.Pages.Count);
        paper = CleanPaper(paper);

        // 页号要整体后移，先把脏页落地再清 Dirty（见 FlushDirtyInkAsync）
        await FlushDirtyInkAsync(session);
        PadPageLists(session);

        // 插到这个位置之前的那一页（追加时没有），视觉树要插在它前面
        var anchor = index < session.Pages.Count ? session.Pages[index] : null;

        // 先占位再建页：CreatePageView 会按页号取文字 / 图片 / 纸型，
        // 占位之后新页读到的才是空表
        session.PageInk.Insert(index, null);
        session.PageTexts.Insert(index, []);
        session.PageImages.Insert(index, []);
        session.PageTapes.Insert(index, []);
        session.PageBands.Insert(index, []);

        // 新页的留白跟着会话的「种子」走（用户勾过「包含以后新增的页」才有值）
        session.PageMargins.Insert(index, session.MarginSeed.Clone().Clamped());
        session.PageMarginPapers.Insert(index, PaperKind.CleanMargin(session.MarginPaperSeed));

        session.PaperSeeds.Insert(index, paper);
        session.PageLayers.Insert(index,
        [
            new StoredLayer
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "图层 1",
                Visible = true,
                Ink = null
            }
        ]);

        var page = CreatePageView(session, index);
        EnsurePageInk(session, page);
        session.Pages.Insert(index, page);

        await ApplyPagePaperAsync(page);

        var canvas = session.Surface.Children;
        var at = anchor is null ? -1 : canvas.IndexOf(anchor.Shadow);

        if (at < 0)
        {
            canvas.Add(page.Shadow);
            canvas.Add(page.Frame);
        }
        else
        {
            canvas.Insert(at, page.Shadow);
            canvas.Insert(at + 1, page.Frame);
        }

        RenumberPages(session);

        // 页号变了，撤销栈里的 Page 全部失效。宁可清掉，
        // 也不能让下一个 Ctrl+Z 落到别的页上（那是直接改坏内容）
        session.Undo.Clear();
        session.Redo.Clear();
        session.Dirty.Clear();
        if (ReferenceEquals(session, _active)) UpdateButtons();

        // 正在跑的美化用的是旧页号，作废
        _beautifyTimer?.Stop();
        _beautifyPage = null;
        _beautifyEpoch++;

        LayoutPages(session);

        session.PageIndex = Math.Clamp(index, 0, session.Pages.Count - 1);
        if (ReferenceEquals(session, _active))
        {
            _pageIndex = session.PageIndex;
            SetScroll(page.Top - 12 / _zoom);
            UpdatePager();
            _ = EnsurePageBitmapsAsync();
        }

        await SaveSessionAsync(session);
        InkProbe.Log($"PAGE insert at={index + 1} total={session.Pages.Count} paper={paper}");
    }

    /// <summary>删掉一页。页序整体前移，所以撤销栈也要清掉。</summary>
    private async Task DeletePageAsync(EditorSession session, PageView page)
    {
        if (session.Doc is not null) return;
        if (session.Pages.Count <= 1) return;
        if (!ReferenceEquals(session, _active)) return;
        if (session.Pages.IndexOf(page) < 0) return;

        var index = page.Index;

        var dialog = new FocusDialog
        {
            Title = $"删除第 {index + 1} 页",
            Content = "这一页上的笔迹、文字和图片都会一起删除，而且不能用撤销恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 对话框期间用户可能已经切走或关掉这本笔记
        if (!ReferenceEquals(session, _active)) return;

        await RemovePageCoreAsync(session, page);
    }

    /// <summary>
    /// 删除一页的实际动作（确认框在外面）。自检也直接调它，免得为了测试去弹对话框。
    /// </summary>
    private async Task RemovePageCoreAsync(EditorSession session, PageView page)
    {
        if (session.Doc is not null) return;
        if (session.Pages.Count <= 1) return;
        if (!ReferenceEquals(session, _active)) return;

        var index = session.Pages.IndexOf(page);
        if (index < 0) return;

        await FlushDirtyInkAsync(session);
        PadPageLists(session);

        _beautifyTimer?.Stop();
        _beautifyPage = null;
        _beautifyEpoch++;

        if (_selImagePage is not null && ReferenceEquals(_selImagePage, page)) DeselectImage();

        session.Pages.RemoveAt(index);
        session.PageInk.RemoveAt(index);
        session.PageTexts.RemoveAt(index);
        session.PageImages.RemoveAt(index);
        session.PageTapes.RemoveAt(index);
        session.PageBands.RemoveAt(index);
        if (index < session.PageMargins.Count) session.PageMargins.RemoveAt(index);
        if (index < session.PageMarginPapers.Count) session.PageMarginPapers.RemoveAt(index);
        session.PaperSeeds.RemoveAt(index);
        if (index < session.PageLayers.Count) session.PageLayers.RemoveAt(index);

        // 摘元素之前先把这一页的墨迹和位图引用还掉：
        // 拖着一个还挂着几百条笔迹的 InkCanvas 出视觉树，是渲染线程最容易出事的时刻
        // （0xC000027B 那一类）。清成空页再摘，风险小得多。
        foreach (var layer in page.Layers)
        {
            if (layer.Container is { } dropped) dropped.Clear();
            layer.InkLoaded = false;
        }

        // 激光层同理：先把笔迹清掉再随 Frame 一起摘掉
        if (page.LaserInk is { } laserInk)
        {
            laserInk.InkPresenter.StrokeContainer.Clear();
            page.LaserInk = null;
        }

        if (page.LaserGlowLayer is { } glow)
        {
            glow.Children.Clear();
            page.LaserGlowLayer = null;
        }

        SetPageBitmap(page, null);

        // 只摘这两个元素，绝不 Clear+Add 整个 Surface：
        // 那会把别的页的 InkCanvas 一起摘下来再挂回去（0xC000027B 的老坑）
        var canvas = session.Surface.Children;
        canvas.Remove(page.Shadow);
        canvas.Remove(page.Frame);

        page.MenuButton = null;
        page.MenuScale = null;

        RenumberPages(session);

        session.Undo.Clear();
        session.Redo.Clear();
        session.Dirty.Clear();
        UpdateButtons();

        LayoutPages(session);

        var target = Math.Clamp(index, 0, session.Pages.Count - 1);
        session.PageIndex = target;
        _pageIndex = target;
        SetScroll(session.Pages[target].Top - 6);
        UpdatePager();
        _ = EnsurePageBitmapsAsync();

        await SaveSessionAsync(session);
        InkProbe.Log($"PAGE delete at={index + 1} total={session.Pages.Count}");
    }

    /// <summary>改这一页的纸张。每页各自存，不影响别的页。</summary>
    private async Task SetPagePaperAsync(EditorSession session, PageView page, string kind)
    {
        if (session.Doc is not null) return;
        if (session.Pages.IndexOf(page) < 0) return;

        kind = CleanPaper(kind);
        if (page.Paper == kind) return;

        page.Paper = kind;

        // 快照也要跟着改：之后 CreatePageView 给新页取初始值用的就是它
        if (page.Index >= 0 && page.Index < session.PaperSeeds.Count)
            session.PaperSeeds[page.Index] = kind;

        await ApplyPagePaperAsync(page);
        await SaveSessionAsync(session);

        InkProbe.Log($"PAGE paper page={page.Index + 1} kind={kind}");
    }

    /// <summary>
    /// 换这本笔记的纸张底色（0.9.50）：米黄 / 纯白。**整本生效**，
    /// 因为用户说的是「这本笔记的底色」，逐页设反而要在每页上点一遍。
    /// 纸型（有没有线）不受影响。
    /// </summary>
    private async Task SetNoteTintAsync(EditorSession session, string tint)
    {
        if (session.Doc is not null) return;   // PDF 笔记的底是 PDF 自己渲染的图，改不了

        tint = PaperTint.Clean(tint);
        if (PaperTint.Clean(session.Entry.Tint) == tint) return;

        session.Entry.Tint = tint;

        foreach (var page in session.Pages)
        {
            page.Tint = tint;

            // 没有底图的页（远处的页是懒加载的）先只记下新底色，等它真正要出图时自然是对的；
            // 空白页和已经贴了图的页要立刻刷，否则用户点完菜单看到的还是旧色。
            // 判据用 Background.Source 而不是 HasBitmap：后者只服务 PDF 位图，空白笔记的底图不置位。
            if (page.Background.Source is not null || page.Paper is PaperKind.Blank)
                await ApplyPagePaperAsync(page);
        }

        await SaveSessionAsync(session);
        InkProbe.Log($"PAGE tint={tint} pages={session.Pages.Count}");
    }

    /// <summary>按这一页自己的纸型 + 笔记本底色贴底图。blank 直接清空（露出底色板）。</summary>
    private async Task ApplyPagePaperAsync(PageView page)
    {
        // 记下这张底图是按哪个主题画的，切主题时据此跳过无谓重画（0.9.54）
        // 1.4.0：深色主题下打开笔记也保持浅色画布，纸底 / 格线不再随主题变深。
        const bool dark = false;
        page.PaperDark = dark;

        // 底色先刷到纸底色板上：空白页、留白区、插了空白带露出来的那条缝看的都是它。
        // 有留白时这一层是**纯白**（留白区固定白纸），没留白才是笔记本底色 ——
        // 具体规则在 SyncPaperBase 里。
        SyncPaperBase(page);

        if (page.Paper is PaperKind.Blank)
        {
            SetPageBitmap(page, null);
            return;
        }

        // 1.1.0：纸纹只画**原纸**那一块（+ 旧空白带），留白那圈留给底板露白。
        // 尺寸必须用 BaseW / BaseH 而不是 W / H，否则格线会一路画进留白区，
        // 白纸边上突然铺一片格子。
        var textureW = page.BaseW;
        var textureH = page.BaseH + PageBand.Total(page.Bands);

        var source = await GetPaperSourceAsync(page.Paper, page.Tint, textureW, textureH, GridPixelScale);

        // 兜底：开着几本大 PDF 时，再分一张 1300×1900 的底图可能直接 OOM。
        // 降一档倍率重试（格子略糊但还在），总比整页变白强。
        if (source is null)
        {
            InkProbe.Log($"paper: {page.Paper}/{page.Tint} 底图生成失败，降倍率重试");
            source = await GetPaperSourceAsync(page.Paper, page.Tint, textureW, textureH, 1.0);
        }

        if (source is null)
        {
            InkProbe.Log("paper: 底图彻底失败，这一页退回底色板");
            return;
        }

        SetPageBitmap(page, source);
    }

    /// <summary>
    /// 自检（命令行 <c>--open-first --page-probe</c>）：插页 → 换纸 → 删页整套走一遍，
    /// 逐项核对页数、Index 连续性、底图有无、菜单结构，最后把纸型改回去。
    ///
    /// 不动用户已有的笔迹：新插的页当场删掉，纸型恢复原值，
    /// 唯一留下的痕迹是撤销栈被清空（页序变化本来就得清）。
    /// </summary>
    public async Task PageProbeForTestAsync()
    {
        var log = new System.Text.StringBuilder("PAGE-PROBE");

        try
        {
            // 只验空白笔记：PDF 的页由文件决定，本来就没有页菜单
            var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed && !n.IsPdf);
            if (entry is null)
            {
                log.Append(" | skip 库里没有空白笔记");
                InkProbe.Log(log.ToString());
                Title = "PROBE " + log;
                return;
            }

            await OpenEntryAsync(entry);

            var session = _active;
            if (session is null || session.Doc is not null)
            {
                log.Append(" | skip 没打开成空白笔记");
                InkProbe.Log(log.ToString());
                Title = "PROBE " + log;
                return;
            }

            static bool SeqOk(EditorSession s)
            {
                for (var i = 0; i < s.Pages.Count; i++)
                    if (s.Pages[i].Index != i) return false;
                return true;
            }

            var before = session.Pages.Count;
            var at = Math.Min(1, before - 1);
            var keepPaper = session.Pages[at].Paper;

            log.Append($" | open pages={before} at={at + 1} paper={keepPaper}"
                     + $" src={(session.Pages[at].Background.Source is null ? "null" : "ok")}");

            // ---- 插页 ----
            await InsertPageAsync(session, at + 1, PaperKind.Lined);
            var inserted = session.Pages[at + 1];

            log.Append($" | insert total={session.Pages.Count} back={session.Pages.Count == before + 1}"
                     + $" paper={inserted.Paper}"
                     + $" src={(inserted.Background.Source is null ? "null" : "ok")}"
                     + $" seq={SeqOk(session)}"
                     + $" ink={session.PageInk.Count}"
                     + $" seeds={session.PaperSeeds.Count}"
                     + $" canvas={session.Surface.Children.Count}");

            // ---- 换纸：空白要真的清底图，网格要真的贴回去 ----
            await SetPagePaperAsync(session, session.Pages[at], PaperKind.Blank);
            var cleared = session.Pages[at].Background.Source is null;

            await SetPagePaperAsync(session, session.Pages[at], PaperKind.Grid);
            var painted = session.Pages[at].Background.Source is not null;

            log.Append($" | paper blankCleared={cleared} gridPainted={painted}");

            // ---- 侧栏结构（0.9.91：页面操作从纸角「⋯」搬进工具栏侧栏）----
            var items = ActionPanelRowTexts(session, session.Pages[at]);

            log.Append($" | panel items={items.Count}"
                     + $" hasDelete={items.Any(t => t.Contains("删除"))}"
                     + $" hasInsert={items.Any(t => t.Contains("插入一页"))}"
                     + $" moreBtn={(session.Pages[at].MenuButton is not null)}");

            // ---- 删回 ----
            await RemovePageCoreAsync(session, inserted);

            log.Append($" | delete total={session.Pages.Count}"
                     + $" back={session.Pages.Count == before}"
                     + $" seq={SeqOk(session)}"
                     + $" ink={session.PageInk.Count}"
                     + $" canvas={session.Surface.Children.Count}"
                     + $" pairs={session.Surface.Children.Count == session.Pages.Count * 2}");

            // 纸型改回原值，别在用户笔记上留下痕迹
            await SetPagePaperAsync(session, session.Pages[at], keepPaper);

            log.Append($" | restored paper={session.Pages[at].Paper} same={session.Pages[at].Paper == keepPaper}");

            InkProbe.Log(log.ToString());
            Title = "PROBE " + log;
        }
        catch (Exception ex)
        {
            InkProbe.Log($"PAGE-PROBE failed: {ex}");
            Title = "PROBE PAGE-PROBE failed " + ex.Message;
        }
    }

    /// <summary>
    /// 自检（命令行 <c>--page-menu-shot=输出png</c>）：把本页菜单渲染成 PNG。
    /// 菜单在独立 Popup 里，抓 Root 是抓不到的，得抓 Popup 的 Child（同设置面板那条路）。
    /// </summary>
    /// <summary>把任意元素渲染成 PNG（自检用）。返回像素宽高。</summary>
    private static async Task<(int W, int H)> SaveShotAsync(FrameworkElement element, string path)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(element);

        var pixels = (await bitmap.GetPixelsAsync()).ToArray();

        using var file = File.Create(path);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
            file.AsRandomAccessStream());

        encoder.SetPixelData(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

        await encoder.FlushAsync();
        return (bitmap.PixelWidth, bitmap.PixelHeight);
    }

    public async Task PageMenuShotForTestAsync(string path)
    {
        try
        {
            var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed && !n.IsPdf);
            if (entry is null)
            {
                InkProbe.Log("PAGE-MENU-SHOT skip 没有空白笔记");
                return;
            }

            await OpenEntryAsync(entry);
            await Task.Delay(1400);

            var session = _active;
            if (session is null || session.Pages.Count == 0)
            {
                InkProbe.Log("PAGE-MENU-SHOT skip 没打开成空白笔记");
                return;
            }

            var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];

            // 0.9.91：菜单换了位置——不再贴在纸角，而是工具栏图标拉出的侧栏。
            // 窗口先放大：默认窗口宽 1187 DIP 时工具栏右端会被裁掉，
            // 导出按钮根本露不出来，测不到它。
            AppWindow.Resize(new Windows.Graphics.SizeInt32(3600, 2000));
            await Task.Delay(700);

            ShowActionPanel();
            await Task.Delay(900);
            var scale = Root.XamlRoot?.RasterizationScale ?? 1;
            var at = ExportButton.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(0, 0));
            InkProbe.Log($"PAGE-MENU-SHOT layout root={Root.ActualWidth:F0}x{Root.ActualHeight:F0}"
                         + $" scale={scale:F2} bar={BarRightGroup.ActualWidth:F0}"
                         + $" export=({at.X:F0},{at.Y:F0}) w={ExportButton.ActualWidth:F0}"
                         + $" vis={ExportButton.Visibility} gap={BarGapColumn.ActualWidth:F0}");


            // 两张图：整窗（看工具栏那颗图标）+ 侧栏内容本身。
            // 侧栏在 Popup 里，Popup 不在主视觉树 —— 截窗口截不到它，
            // 只能单独 RenderAsync 它的内容根。
            var dir = path;   // 参数就是输出目录
            Directory.CreateDirectory(dir);

            var shot = new List<string>();
            var (winW, winH) = await SaveShotAsync(Root, System.IO.Path.Combine(dir, "toolbar.png"));
            shot.Add($"window={winW}x{winH}");

            if (_actionPanelHost is { } host)
            {
                var (pw, ph) = await SaveShotAsync(host, System.IO.Path.Combine(dir, "panel.png"));
                shot.Add($"panel={pw}x{ph}");

                // 0.9.92：把第一行强行切到 PointerOver 再截一张，证明悬停底色真的会出现。
                // 真鼠标 hover 没法在无人值守里触发，GoToState 是同一套 VisualState，
                // 显示的底色跟真悬停完全一样。
                var firstRow = host.Children.OfType<Button>().FirstOrDefault(b => b.Tag is string);
                if (firstRow is not null)
                {
                    var ok = VisualStateManager.GoToState(firstRow, "PointerOver", false);
                    await Task.Delay(120);
                    var (hw, hh) = await SaveShotAsync(
                        host, System.IO.Path.Combine(dir, "panel-hover.png"));
                    shot.Add($"hover={(ok ? "ok" : "fail")} {hw}x{hh}");
                }
                else
                {
                    shot.Add("hover=<no-row>");
                }
            }
            else
            {
                shot.Add("panel=<null>");
            }

            InkProbe.Log($"PAGE-MENU-SHOT {string.Join(" ", shot)} -> {dir}");
            Title = $"PROBE PAGE-MENU-SHOT {string.Join(" ", shot)}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("PAGE-MENU-SHOT fail " + ex);
        }
    }

    /// <summary>追加一页空白并重排。只对空白笔记做，PDF 页数由文件决定。</summary>
    private PageView? AppendBlankPage(EditorSession session)
    {
        if (session.Doc is not null) return null;
        if (session.Pages.Count >= 300) return null;   // 防止手滑写出上千页

        // 末尾追加：沿用最后一页的纸型，不回到笔记默认值——
        // 用户把后半本都改成横线纸了，再加一页却又冒出格子，很莫名其妙
        var paper = session.Pages.Count > 0
            ? session.Pages[^1].Paper
            : CleanPaper(session.Entry.Paper);

        var page = CreatePageView(session, session.Pages.Count);
        page.Paper = paper;

        PadPageLists(session);
        session.PaperSeeds.Add(paper);

        // 纸张底图已经在缓存里，新页直接拿来贴，不用再走一次生成。
        // 命中不了也没事（比如刚换过底色）：底下的 ApplyPagePaperAsync 会补上。
        if (paper != PaperKind.Blank)
        {
            var src = PeekPaperSource(paper, page.Tint,
                page.BaseW, page.BaseH + PageBand.Total(page.Bands), GridPixelScale);
            if (src is not null) SetPageBitmap(page, src);
        }

        // 底色板（空白页 / 空白带的缝）必须刷，底图没命中时这里顺手补一张
        _ = ApplyPagePaperAsync(page);

        // 新加的页马上要写，墨迹层直接建好，不等滚动补建
        EnsurePageInk(session, page);

        session.Pages.Add(page);
        session.PageInk.Add(null);
        session.PageLayers.Add(
        [
            new StoredLayer
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "图层 1",
                Visible = true,
                Ink = null
            }
        ]);
        // 0.4.20：防御性守卫。同一元素重复加入同一 Children 集合会抛
        // COMException 0x80071393「此对象已在列表中」；该异常被全局 UnhandledException
        // 吞掉后 UI 会停在半完成状态，后续操作继续踩就是 0xC000027B。
        if (!session.Surface.Children.Contains(page.Shadow))
            session.Surface.Children.Add(page.Shadow);
        if (!session.Surface.Children.Contains(page.Frame))
            session.Surface.Children.Add(page.Frame);

        LayoutPages(session);
        if (ReferenceEquals(session, _active)) UpdateAddPageButton();

        return page;
    }

    private void AddPage_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;

        var page = AppendBlankPage(_active);
        if (page is null) return;

        // 滚到新页顶部，笔可以直接落下去
        _ = EnsurePageBitmapsAsync();
        SetScroll(page.Top - 12 / _zoom);
    }

    /// <summary>把每页按顺序摆进长条画布，算出总高度。</summary>
    private void LayoutPages(EditorSession session)
    {
        var viewportW = Viewport.ActualWidth;
        if (viewportW <= 0) viewportW = 800;

        double y = 0;
        var maxW = 0.0;

        foreach (var page in session.Pages)
        {
            page.Top = y;

            var x = Math.Max(16, (viewportW - page.W) / 2);
            Canvas.SetLeft(page.Shadow, x);
            Canvas.SetTop(page.Shadow, y);
            Canvas.SetLeft(page.Frame, x);
            Canvas.SetTop(page.Frame, y);

            y += page.H + PageGap;
            maxW = Math.Max(maxW, page.W);
        }

        _contentHeight = session.Pages.Count > 0 ? y - PageGap : 0;
        _contentWidth = Math.Max(viewportW, maxW + 32);

        session.Surface.Width = _contentWidth;
        session.Surface.Height = _contentHeight + PageTopPad + PageBottomPad;

        if (ReferenceEquals(session, _active))
        {
            PagesHost.Width = session.Surface.Width;
            PagesHost.Height = session.Surface.Height;
            SetScroll(_scrollY);
        }
    }

    // ==================== 打开 PDF ====================

    private async void OpenPdf_Click(object sender, RoutedEventArgs e) => await PickAndImportPdfAsync();

    /// <summary>首页的导入入口：导入完直接进编辑页。</summary>
    private async void OpenPdfHome_Click(object sender, RoutedEventArgs e) => await PickAndImportPdfAsync();

    /// <summary>
    /// 一次可选多份 PDF，逐份复制进库；导入完打开第一份（只选一份时行为不变）。
    /// </summary>
    private async Task PickAndImportPdfAsync()
    {
        if (_busy) return;
        if (!await EnsureCanEditAsync("导入 PDF")) return;

        IReadOnlyList<Windows.Storage.StorageFile>? files = null;
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add(".pdf");

            // 桌面应用必须在 picker 上挂 HWND，否则调用会直接抛异常
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

            files = await picker.PickMultipleFilesAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("打不开文件选择框", ex.Message);
            return;
        }

        if (files is null || files.Count == 0) return;

        var paths = files.Select(f => f.Path)
                         .Where(p => !string.IsNullOrWhiteSpace(p))
                         .ToList();
        if (paths.Count == 0) return;

        // 在哪个文件夹里点的新建，导入的 PDF 就落在哪个文件夹
        var (entries, failures) = await ImportPdfsAsync(paths, CurrentFolder);

        if (entries.Count == 0)
        {
            await ShowMessageAsync("打不开这些 PDF", failures.Count > 0
                ? string.Join("\n", failures)
                : "没有可导入的 PDF 文件");
            return;
        }

        if (failures.Count > 0)
            await ShowMessageAsync("部分 PDF 导入失败", string.Join("\n", failures));

        await OpenEntryAsync(entries[0]);

        // 首页卡片的封面：导入后就顺手把首页缩略图渲出来（后台跑，不挡打开）。
        // 批量导入时每一本都要补，不然退回首页会看到好几张图案封面。
        foreach (var entry in entries)
            _ = NoteLibrary.Current.EnsurePdfThumbAsync(entry);
    }

    /// <summary>当前正在看的文件夹；不在文件夹视图里就是「未分类」。</summary>
    private string CurrentFolder => _filter == HomeFilter.Folder ? _folderFilter : "";

    /// <summary>供命令行启动与自动化测试直接调用。</summary>
    public Task LoadPdfFromPathAsync(string path) => ImportPdfAsync(path);

    /// <summary>
    /// 供命令行一次打开多份 PDF（资源管理器多选后「打开方式」）。
    /// 全部入库后打开第一份，和文件选择框多选的行为一致。
    /// </summary>
    public async Task LoadPdfsFromPathsAsync(IEnumerable<string> paths)
    {
        var list = new List<string>();
        foreach (var p in paths)
            if (!string.IsNullOrWhiteSpace(p)) list.Add(p);
        if (list.Count == 0) return;

        var (entries, failures) = await ImportPdfsAsync(list);
        if (entries.Count == 0)
        {
            await ShowMessageAsync("打不开这些 PDF", failures.Count > 0
                ? string.Join("\n", failures)
                : "没有可导入的 PDF 文件");
            return;
        }

        if (failures.Count > 0)
            await ShowMessageAsync("部分 PDF 导入失败", string.Join("\n", failures));

        await OpenEntryAsync(entries[0]);
        foreach (var entry in entries)
            _ = NoteLibrary.Current.EnsurePdfThumbAsync(entry);
    }

    /// <summary>调试用：直接打开最近编辑的一本笔记（命令行 --open-first）。</summary>
    public async Task OpenFirstNoteAsync()
    {
        var entry = NoteLibrary.Current.Notes
            .Where(n => !n.Trashed)
            .OrderByDescending(n => n.UpdatedAt)
            .FirstOrDefault();

        if (entry is null)
        {
            InkProbe.Log($"OPEN by-first miss notes={NoteLibrary.Current.Notes.Count}");
            return;
        }

        await OpenEntryAsync(entry);
    }

    /// <summary>
    /// 等窗口首帧真正显示出来（0.9.45）。
    ///
    /// <para>
    /// 「启动后立刻打开一本书」的三条入口（双击 PDF 交给本程序、<c>--open-first</c>、
    /// <c>--open-title</c>）以前都在 <c>window.Activate()</c> 之后几毫秒就切编辑页：
    /// 首页消失、编辑页出现、浮动页码出现，三件事全落在窗口**还没渲染过一帧**的时候，
    /// 合成层直接 fail-fast（0xC000027B / Microsoft.UI.Xaml.dll，托管层无栈，
    /// 日志只停在 <c>SHOW EDITOR tool reset</c>）。
    /// </para>
    /// <para>
    /// 这里等到 <see cref="Root"/> 的 Loaded 再让出一帧，之后怎么切都不会碰上半成品窗口。
    /// 最多等 3 秒兜底：真有哪台机器 Loaded 迟迟不来，也还能打开，不要卡死在启动。
    /// </para>
    /// </summary>
    public async Task WhenWindowReadyAsync()
    {
        await Task.WhenAny(_windowReady.Task, Task.Delay(3000));

        // 再让一帧：Loaded 之后布局才提交，最大化动画也是从这一帧开始
        var frame = new TaskCompletionSource();
        if (DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => frame.TrySetResult()))
        {
            await Task.WhenAny(frame.Task, Task.Delay(500));
        }

        await Task.Delay(50);
    }

    /// <summary>
    /// 调试用（命令行 --ruler-probe）：把「算法认为的尺子位置」和「屏幕上实际的尺子位置」
    /// 并排打出来，用来查吸附判定为什么对不上。
    ///
    /// 这里不能靠肉眼比：尺子位置由 RenderTransform 摆，TrySnap 用的是 Center/Angle，
    /// 两者一旦错开几像素，屏幕上看着"笔贴着尺边"，算出来却离了二十多 DIP，永远不吸附。
    /// TransformToVisual 给的是元素真正被渲染到的位置，拿它和 Center 一比就知道有没有错开。
    /// </summary>
    public void RulerProbeForTest()
    {
        RulerToggle.IsChecked = true;
        ShowRuler();

        // 最关键的一条先同步打出来：接管有没有真的落到 InkPresenter 上。
        // 后面的几何诊断依赖布局，UI 线程被大 PDF 占住时 Low 优先级可能排不上。
        InkProbe.Log("PROBE0 " + TakeoverProbe());

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            var vis = Ruler
                .TransformToVisual(Viewport)
                .TransformPoint(new Windows.Foundation.Point(Ruler.Width / 2, Ruler.Height / 2));

            var top = Ruler.TopEdge;

            // 沿上沿外侧 8 DIP 取左端 / 中间 / 右端三个点，看 TrySnap 是不是都能认
            var edgeY = Ruler.Center.Y - InkRuler.RulerThick / 2 - 8;
            var probes = new System.Text.StringBuilder();
            foreach (var dx in new[] { -330.0, 0.0, 330.0 })
            {
                var p = new Windows.Foundation.Point(Ruler.Center.X + dx, edgeY);
                var ok = Ruler.TrySnap(p, out var s, out var tp);
                probes.Append($" [{dx:0}:{ok}/{tp}/{(ok ? s.Y : double.NaN):0}]");
            }

            var tw = Ruler.RenderTransform as CompositeTransform;

            // ② 整笔判定：一条压在尺面中间、上下抖动的线（用户实际就是这么画的），
            //    以及一条离尺子很远的线（不该被吸附）
            static List<Windows.Foundation.Point> Wavy(double cx, double cy, double dy)
            {
                var list = new List<Windows.Foundation.Point>();
                for (var i = 0; i <= 20; i++)
                    list.Add(new Windows.Foundation.Point(cx - 300 + i * 30, cy + (i % 2 == 0 ? -dy : dy)));
                return list;
            }

            var onBand = Ruler.TrySnapStroke(Wavy(Ruler.Center.X, Ruler.Center.Y, 10), out var bandTop);
            var farAway = Ruler.TrySnapStroke(Wavy(Ruler.Center.X, Ruler.Center.Y - 300, 10), out _);

            var msg = $"Ctr={Ruler.Center.X:0},{Ruler.Center.Y:0} "
                      + $"Vis={vis.X:0},{vis.Y:0} "
                      + $"Top=({top.A.X:0},{top.A.Y:0})-({top.B.X:0},{top.B.Y:0}) "
                      + $"Vp={Viewport.ActualWidth:0}x{Viewport.ActualHeight:0} "
                      + $"A={Ruler.Angle * 180 / Math.PI:0.0} "
                      + $"Tr={tw?.TranslateX:0},{tw?.TranslateY:0} "
                      + $"Zoom={PageZoom.ScaleX:0.00} "
                      + $"Off={PageOffset.X:0},{PageOffset.Y:0} "
                      + $"Snap={probes} "
                      + $"Band={onBand}/{bandTop} Far={farAway}";

            var probeText = msg + " " + RulerLiveProbe() + " "
                            + InkModeProbe() + " "
                            + TakeoverProbe() + " "
                            + RulerStraightenProbe() + Page2StraightenProbe();

            Title = "PROBE " + probeText;
            PageLabel.Text = msg;

            // 同时落进 ink.log：窗口标题只能靠 UIA 读，脚本化验证更省事的是日志
            InkProbe.Log("PROBE " + probeText);
        });
    }

    /// <summary>
    /// 自检：把当前页的全部笔迹当成套索选中的结果，直接把虚线框和右上角两个按钮摆出来。
    /// 套索本身要用笔在纸上画圈，自动化没法复现，但按钮的尺寸/位置/命中判定可以这样验。
    /// </summary>
    public void LassoProbeForTest(int pageIndex = -1)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("LASSO-PROBE no session");
            return;
        }

        if (pageIndex >= 0)
        {
            ScrollToPage(Math.Clamp(pageIndex, 0, session.Pages.Count - 1));
            session.PageIndex = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);
        }

        var page = session.Pages[Math.Clamp(session.PageIndex, 0, session.Pages.Count - 1)];
        if (page.Container is not { } container || container.GetStrokes().Count == 0)
        {
            InkProbe.Log("LASSO-PROBE no strokes");
            return;
        }

        // 先切到套索工具，套索层才会显形
        ToolLasso.IsChecked = true;

        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        foreach (var stroke in container.GetStrokes())
        {
            var rect = stroke.BoundingRect;
            l = Math.Min(l, rect.Left);
            t = Math.Min(t, rect.Top);
            r = Math.Max(r, rect.Right);
            b = Math.Max(b, rect.Bottom);
        }

        _lassoPoints.Clear();
        _lassoPoints.Add(new Point(l - 20, t - 20));
        _lassoPoints.Add(new Point(r + 20, t - 20));
        _lassoPoints.Add(new Point(r + 20, b + 20));
        _lassoPoints.Add(new Point(l - 20, b + 20));
        _lassoPoints.Add(new Point(l - 20, t - 20));

        SelectInLasso(page);

        var barWhere = _lassoToolBar is null
            ? "none"
            : $"({Canvas.GetLeft(_lassoToolBar):F0},{Canvas.GetTop(_lassoToolBar):F0})";

        var head = $"LASSO-PROBE page={page.Index + 1} selected={_lassoStrokes.Count} "
                   + $"del={_lassoDeleteButton is not null} beauty={_lassoBeautifyButton is not null} "
                   + $"bar={_lassoToolW:F0}x{_lassoToolH:F0}@{barWhere} "
                   + $"box=({_lassoBoxL:F0},{_lassoBoxT:F0})";

        InkProbe.Log(head);
        Title = "PROBE " + head;
    }

    /// <summary>
    /// 自检（只读）：把一段页号范围逐页跑一遍识别，只写日志不替换。
    /// 用来确认「哪几页的手写能被识别成整行汉字」，也不至于改坏真实笔记。
    /// </summary>
    public async void BeautifyScanForTest(int from, int to)
    {
        if (_active is not { } session)
        {
            InkProbe.Log("BEAUTIFY-SCAN no session");
            return;
        }

        var last = Math.Min(to, session.Pages.Count - 1);
        InkProbe.Log($"BEAUTIFY-SCAN {from + 1}..{last + 1} of {session.Pages.Count}");

        for (var i = Math.Max(0, from); i <= last; i++)
        {
            try
            {
                var page = session.Pages[i];
                await EnsurePageInkAsync(session, page);
                if (page.Container is not { } container) continue;

                var strokes = container.GetStrokes().Count;
                if (strokes == 0) continue;

                var r = await InkBeautify.RunAsync(container, _beautifyFont);
                var joined = string.Join(" ; ", r.Texts.Select(t => t.Text));

                // 判据为什么挡掉这一行，比「识别出几行」更有用：
                // 短行能不能美化全靠 notes 里的 han / perChar / aspect
                var notes = string.Join(" | ", r.Notes.Take(60));
                InkProbe.Log($"SCAN p{i + 1} strokes={strokes} lines={r.Texts.Count} [{joined}] {notes}");

                // 已经美化过的行：原笔迹被删了，只剩 TextObject.Strokes 备份，
                // 容器里扫不到。判据改了要能对历史数据回放，否则只能靠用户重写一遍才知道修没修好。
                foreach (var t in page.Texts)
                {
                    if (t.Strokes is not { Length: > 0 } isf) continue;

                    try
                    {
                        var temp = new Windows.UI.Input.Inking.InkStrokeContainer();
                        await InkSerializer.LoadAsync(temp, isf);

                        var replay = new List<InkStroke>();
                        foreach (var s in temp.GetStrokes())
                            if (RebuildStroke(s) is { } one) replay.Add(one);

                        if (replay.Count == 0) continue;

                        var rr = await InkBeautify.RunAsync(replay, _beautifyFont);
                        InkProbe.Log($"SCAN-TEXT '{t.Text}' strokes={replay.Count} "
                                     + $"lines={rr.Texts.Count} [{string.Join(" ; ", rr.Texts.Select(x => x.Text))}] "
                                     + string.Join(" | ", rr.Notes.Take(30)));
                    }
                    catch (Exception ex)
                    {
                        InkProbe.Log($"SCAN-TEXT fail '{t.Text}' {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                InkProbe.Log($"SCAN p{i + 1} fail " + ex.GetType().Name);
            }
        }

        InkProbe.Log("BEAUTIFY-SCAN done");
    }

    /// <summary>
    /// 0.9.67 端到端自检：把几个标准数字的合成笔画喂给完整美化链路
    ///（InkAnalyzer → 几何定族 → 识别器定字），验证它们真能变成印刷字，
    /// 而不只是几何自检里判对。真机里 3/4 被 InkAnalyzer 认成汉字、被判据链拦掉，
    /// 这个探针就是验证新通路把它绕过去了。
    /// </summary>
    public async void DigitE2EForTest()
    {
        InkProbe.Log("DIGIT-E2E start");
        try
        {
            // 单个数字，坐标放大到正常手写字号（InkAnalyzer 才有机会认成行）。
            var samples = new (char Label, (int X, int Y)[][] Strokes)[]
            {
                ('3', [[(20, 18), (60, 12), (78, 28), (58, 46), (35, 46), (62, 46), (82, 65), (62, 88), (20, 88)]]),
                ('4', [[(72, 10), (32, 58), (86, 58), (86, 20), (86, 92)]]),
                ('2', [[(18, 28), (38, 12), (68, 14), (82, 30), (72, 46), (45, 68), (18, 88), (85, 88)]]),
                ('0', [[(50, 10), (78, 25), (85, 50), (78, 78), (50, 90), (22, 78), (15, 50), (22, 25), (50, 10)]])
            };

            foreach (var (label, shape) in samples)
            {
                var strokes = new List<InkStroke>();
                foreach (var one in shape)
                {
                    var pts = new List<InkPoint>();
                    foreach (var p in one)
                        pts.Add(new InkPoint(new Point(200 + p.X * 2.0, 300 + p.Y * 2.0), 0.6f));
                    var b = new InkStrokeBuilder();
                    b.SetDefaultDrawingAttributes(new InkDrawingAttributes
                    {
                        Color = Colors.Black,
                        Size = new Size(2.5, 2.5),
                        PenTip = PenTipShape.Circle,
                        FitToCurve = true
                    });
                    strokes.Add(b.CreateStrokeFromInkPoints(pts, Matrix3x2.Identity));
                }

                var r = await InkBeautify.RunAsync(strokes, _beautifyFont);
                var got = string.Join(";", r.Texts.Select(t => t.Text));
                var notes = string.Join(" | ", r.Notes.Take(12));
                InkProbe.Log($"DIGIT-E2E '{label}' -> lines={r.Texts.Count} [{got}] tidy={r.TidyPairs.Count} :: {notes}");
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log("DIGIT-E2E fail " + ex.GetType().Name + " " + ex.Message);
        }
        InkProbe.Log("DIGIT-E2E done");
    }

    /// <summary>
    /// 0.9.68 端到端自检：孤立**汉字**单字能否变成印刷体。
    /// 真机里单字和单个数字一样会被 InkAnalyzer 归成 InkDrawing，走不到文字行；
    /// 这里用合成笔画喂完整 RunAsync，验证默认模式（直接采信识别器首选）确实生效。
    /// </summary>
    public async void SingleE2EForTest()
    {
        InkProbe.Log($"SINGLE-E2E start beautifySingle={AppSettings.BeautifySingle}");
        try
        {
            var samples = new (char Label, (int X, int Y)[][] Strokes)[]
            {
                ('一', [[(18, 50), (50, 50), (90, 50), (130, 50)]]),
                ('十', [[(15, 55), (55, 55), (95, 55), (130, 55)],
                        [(72, 12), (72, 45), (72, 78), (72, 100)]]),
                ('口', [[(25, 15), (65, 15), (110, 15), (110, 50), (110, 90),
                         (65, 90), (25, 90), (25, 50), (25, 15)]]),
                // 0.9.128：字母必须能穿过整条美化链路（IsTextChar → 实字数 → 字号宽度）。
                ('v', [[(25, 20), (48, 62), (60, 95), (74, 62), (95, 20)]]),
                ('L', [[(35, 15), (35, 50), (35, 85), (35, 105)],
                        [(35, 105), (60, 105), (85, 105), (105, 105)]]),
                ('c', [[(100, 32), (70, 18), (42, 26), (28, 55), (32, 85), (55, 105), (95, 108)]])
            };

            foreach (var (label, shape) in samples)
            {
                var strokes = new List<InkStroke>();
                foreach (var one in shape)
                {
                    var pts = new List<InkPoint>();
                    foreach (var p in one)
                        pts.Add(new InkPoint(new Point(200 + p.X * 2.0, 300 + p.Y * 2.0), 0.6f));
                    var b = new InkStrokeBuilder();
                    b.SetDefaultDrawingAttributes(new InkDrawingAttributes
                    {
                        Color = Colors.Black,
                        Size = new Size(2.5, 2.5),
                        PenTip = PenTipShape.Circle,
                        FitToCurve = true
                    });
                    strokes.Add(b.CreateStrokeFromInkPoints(pts, Matrix3x2.Identity));
                }

                var cands = CharRecognizer.RecognizeChar(strokes);
                var r = await InkBeautify.RunAsync(strokes, _beautifyFont);
                var got = string.Join(";", r.Texts.Select(t => t.Text));
                var notes = string.Join(" | ", r.Notes.Take(12));
                InkProbe.Log($"SINGLE-E2E '{label}' cands=[{string.Join(",", cands.Take(5))}] "
                             + $"-> lines={r.Texts.Count} [{got}] tidy={r.TidyPairs.Count} :: {notes}");
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log("SINGLE-E2E fail " + ex.GetType().Name + " " + ex.Message);
        }
        InkProbe.Log("SINGLE-E2E done");
    }

    /// <summary>
    /// 自检（只读）：同一批笔迹换成不同笔的绘制属性，重跑一遍识别。
    ///
    /// 用户报「只有钢笔能美化，换成书法笔/圆珠笔就不行」。可能是两种完全不同的原因：
    ///   ① 识别器对笔尖形状/粗细敏感，粗笔的字被认成图（InkDrawing）而不是行；
    ///   ② 判据（字数、宽高比、笔画数）把结果挡了，跟笔无关。
    /// 把同一页笔迹的点数据（含时间戳、压力）原样搬进离线容器、只改 DrawingAttributes，
    /// 跑出来的行数一比就能分清是哪一种。原始属性也跑一遍当基线。
    /// </summary>
    public async void BeautifyVariantsForTest(int pageIndex)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("VARIANTS no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);

        try
        {
            var page = session.Pages[index];
            ScrollToPage(index);
            await EnsurePageInkAsync(session, page);
            await Task.Delay(200);

            if (page.Container is not { } container)
            {
                InkProbe.Log($"VARIANTS p{index + 1} no container");
                return;
            }

            var source = container.GetStrokes();
            if (source.Count == 0)
            {
                InkProbe.Log($"VARIANTS p{index + 1} empty");
                return;
            }

            // 这一页实际上是用什么笔写的——「用户笔记里有没有别的笔」也一并回答
            var attrKinds = new Dictionary<string, int>();
            foreach (var s in source)
            {
                var d = s.DrawingAttributes;
                var key = $"{(d.DrawAsHighlighter ? "hl" : d.PenTip == PenTipShape.Rectangle ? "rect" : "circle")}"
                          + $"/{d.Size.Width:0.#}x{d.Size.Height:0.#}"
                          + $"/{(d.IgnorePressure ? "nop" : "prs")}";
                attrKinds[key] = attrKinds.TryGetValue(key, out var n) ? n + 1 : 1;
            }

            InkProbe.Log($"VARIANTS p{index + 1} strokes={source.Count} "
                         + "attrs=" + string.Join(",", attrKinds.Select(kv => $"{kv.Key}:{kv.Value}")));

            var variants = new (string Name, InkDrawingAttributes Attr)[]
            {
                ("pen", new InkDrawingAttributes
                {
                    Color = Microsoft.UI.Colors.Black,
                    Size = new Windows.Foundation.Size(2.4, 2.4),
                    PenTip = PenTipShape.Circle,
                    FitToCurve = true,
                    IgnorePressure = false,
                    IgnoreTilt = true
                }),
                ("calligraphy", new InkDrawingAttributes
                {
                    Color = Microsoft.UI.Colors.Black,
                    // 0.9.86：和 CalligraphyAttributes() 一致（圆头 2:1、+45°、粗细恒定）
                    Size = new Windows.Foundation.Size(4.4, 2.2),
                    PenTip = PenTipShape.Circle,
                    PenTipTransform = Matrix3x2.CreateRotation(MathF.PI / 4),
                    FitToCurve = true,
                    IgnorePressure = true,
                    IgnoreTilt = true
                }),
                ("ballpoint", new InkDrawingAttributes
                {
                    Color = Microsoft.UI.Colors.Black,
                    Size = new Windows.Foundation.Size(2.0, 2.0),
                    PenTip = PenTipShape.Circle,
                    FitToCurve = true,
                    IgnorePressure = true,
                    IgnoreTilt = true
                }),
                ("thick", new InkDrawingAttributes
                {
                    Color = Microsoft.UI.Colors.Black,
                    Size = new Windows.Foundation.Size(9, 9),
                    PenTip = PenTipShape.Circle,
                    FitToCurve = true,
                    IgnorePressure = true,
                    IgnoreTilt = true
                })
            };

            // 基线：原container（真实属性 + 真实 ink id）
            var baseline = await InkBeautify.RunAsync(container, _beautifyFont);
            InkProbe.Log($"VARIANT raw lines={baseline.Texts.Count} "
                         + $"[{string.Join(" ; ", baseline.Texts.Select(t => t.Text))}] "
                         + string.Join(" | ", baseline.Notes.Take(12)));

            foreach (var (name, attr) in variants)
            {
                try
                {
                    var builder = new InkStrokeBuilder();
                    builder.SetDefaultDrawingAttributes(attr);

                    // 点数据原样搬（含 Timestamp / Pressure），只换笔的绘制属性：
                    // 这样识别结果的差异只能归因于笔，而不是「丢了时间戳」
                    var moved = new List<InkStroke>(source.Count);
                    foreach (var s in source)
                        moved.Add(builder.CreateStrokeFromInkPoints(
                            s.GetInkPoints(), System.Numerics.Matrix3x2.Identity));

                    var r = await InkBeautify.RunAsync(moved, _beautifyFont);
                    InkProbe.Log($"VARIANT {name} in={moved.Count} lines={r.Texts.Count} "
                                 + $"[{string.Join(" ; ", r.Texts.Select(t => t.Text))}] "
                                 + string.Join(" | ", r.Notes.Take(12)));
                }
                catch (Exception ex)
                {
                    InkProbe.Log($"VARIANT {name} fail " + ex.GetType().Name + " " + ex.Message);
                }
            }

            InkProbe.Log("VARIANTS done");
            Title = $"PROBE variants p{index + 1} done";
        }
        catch (Exception ex)
        {
            InkProbe.Log("VARIANTS fail " + ex);
        }
    }


    /// 这条链在真机上是「写完一行自己变字」，验不了书写，但能验识别准不准、
    /// 文字对象有没有摆上去、字号和位置对不对。
    /// </summary>
    /// <summary>
    /// 自检：模拟「套索只圈住一行的一部分」。
    ///
    /// 把页内笔画按 x 排序，取中位线右边的那些当「圈中的笔画」，左边的当圈外。
    /// 期望：只美化圈内那一段（「电源是提供电压的装置」），圈外的（「1.定义：」）
    /// 既不美化也不被删。只读，不动容器。
    /// </summary>
    public void LassoBeautifyProbeForTest(int pageIndex = 0)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("LASSO-BEAUTIFY-PROBE no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[index];
                ScrollToPage(index);
                await EnsurePageInkAsync(session, page);
                await Task.Delay(350);

                if (page.Container is not { } container)
                {
                    InkProbe.Log("LASSO-BEAUTIFY-PROBE no container");
                    return;
                }

                var all = container.GetStrokes().ToList();
                if (all.Count == 0)
                {
                    InkProbe.Log("LASSO-BEAUTIFY-PROBE no strokes");
                    return;
                }

                // 造「圈中一半」：x 靠右的算圈内。这是唯一能自动造出的
                // 「部分圈选」场景——圈外的笔画必须原样留着，这就是要验的东西。
                var order = all.OrderBy(s => s.BoundingRect.X).ToList();
                var cut = order.Count / 2;
                var only = order.Skip(cut).Select(s => s.Id).ToList();

                var r = await InkBeautify.RunAsync(container, _beautifyFont, only, 2);

                InkProbe.Log($"LASSO-BEAUTIFY-PROBE page={index} all={all.Count} "
                             + $"only={only.Count} texts={r.Texts.Count} taken={r.Taken.Count}");

                foreach (var t in r.Texts)
                    InkProbe.Log($"  LB text='{t.Text}' x={t.X:F0} y={t.Y:F0} fs={t.FontSize:F1}");

                foreach (var note in r.Notes) InkProbe.Log("  " + note);
            }
            catch (Exception ex)
            {
                InkProbe.Log("LASSO-BEAUTIFY-PROBE fail " + ex);
            }
        });
    }

    /// <summary>
    /// 自检：「美化文字逐字擦除」＋「套索选中文字搬动/缩放」一次跑完。
    ///
    /// 会临时改这一页（美化 → 擦一个字 → 撤销 → 选中 → 缩放 → 撤销 → 搬动 → 还原手写），
    /// 结束时尽量把笔迹还原回原样。跑之前这一页最好是我们一直在用的测试页。
    /// </summary>
    public void TextToolsProbeForTest(int pageIndex = 66)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("TEXT-TOOLS-PROBE no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[index];
                ScrollToPage(index);
                await EnsurePageInkAsync(session, page);
                await Task.Delay(350);

                var inkBefore = page.Container?.GetStrokes().Count ?? -1;

                // ---- 1. 先美化，才有文字对象可操作 ----
                await BeautifyPageAsync(page, null);
                InkProbe.Log($"TT beautify texts={page.Texts.Count} "
                             + $"ink={page.Container?.GetStrokes().Count ?? -1}");

                if (page.Texts.Count == 0)
                {
                    InkProbe.Log("TT no texts, abort");
                    return;
                }

                // 拿最长的一行验：擦掉中间的字必须拆成左右两段、各自留在原位
                var first = page.Texts.OrderByDescending(t => t.Text.Length).First();
                var spans = first.CharSpans();

                InkProbe.Log($"TT spans '{first.Text}' n={spans.Count} "
                             + $"box={first.BoxWidth:F1}x{first.BoxHeight:F1} rw={first.RenderWidth:F1}");

                // 逐字定位：每个字符区间中点都应该落到自己身上
                var wrong = 0;
                for (var i = 0; i < spans.Count; i++)
                {
                    var probeX = (spans[i].L + spans[i].R) / 2;
                    if (first.HitChar(probeX) != i) wrong++;
                }
                InkProbe.Log($"TT hitchar wrong={wrong}/{spans.Count}");

                // ---- 2. 擦掉中间那个字 ----
                var mid = spans.Count / 2;
                var removedChar = first.Text[mid];
                var at = new Point((spans[mid].L + spans[mid].R) / 2,
                                   first.Y + first.BoxHeight / 2);

                var textsBefore = page.Texts.Count;
                EraseAtLocal(page, at);

                // 手工补一步撤销（不走 BeginErase/EndErase，那个要视口坐标）
                if (_eraseTexts.Count > 0 || _eraseTextAdded.Count > 0)
                {
                    Record(new UndoStep
                    {
                        Page = page.Index,
                        TextRemoved = [.. _eraseTexts],
                        TextAdded = [.. _eraseTextAdded]
                    });
                }

                _eraseTexts.Clear();
                _eraseTextAdded.Clear();

                InkProbe.Log($"TT erase '{removedChar}' texts {textsBefore}→{page.Texts.Count} "
                             + $"[{string.Join(" | ", page.Texts.Select(t => t.Text))}]");

                // 残段的位置必须和原来一致：左段贴原左边界，右段贴原右半段起点
                foreach (var t in page.Texts)
                    InkProbe.Log($"  seg '{t.Text}' x={t.X:F1} w={t.Width:F1}");

                // ---- 3. 撤销应该把整行还回来 ----
                Undo();
                InkProbe.Log($"TT undo texts={page.Texts.Count} "
                             + $"first='{(page.Texts.Count > 0 ? page.Texts[0].Text : "")}'");

                // ---- 4. 套索圈住整页，验证文字能被选中 ----
                var whole = new Point(-50, -50);
                var far = new Point(page.W + 50, page.H + 50);

                _lassoPoints.Clear();
                _lassoPoints.Add(whole);
                _lassoPoints.Add(new Point(far.X, whole.Y));
                _lassoPoints.Add(far);
                _lassoPoints.Add(new Point(whole.X, far.Y));
                _lassoPoints.Add(whole);

                SelectInLasso(page);

                InkProbe.Log($"TT lasso texts={_lassoTexts.Count} strokes={_lassoStrokes.Count} "
                             + $"handle={_lassoScaleHandle is not null} "
                             + $"beauty={_lassoBeautifyButton is not null} "
                             + $"box=({_lassoBoxL:F0},{_lassoBoxT:F0}) {_lassoBox?.Width:F0}x{_lassoBox?.Height:F0}");

                if (_lassoTexts.Count == 0) return;

                var baseFs = _lassoTexts[0].FontSize;
                var baseX = _lassoTexts[0].X;

                // ---- 5. 缩放到 1.4 倍 ----
                BeginLassoScale(new Point(_lassoBoxL, _lassoBoxT));
                UpdateLassoScale(new Point(_lassoBoxL + _lassoBaseW * 1.4,
                                           _lassoBoxT + _lassoBaseH * 1.4));
                InkProbe.Log($"TT scale s={_lassoScale:F2}");

                ApplyLassoScale(page);
                InkProbe.Log($"TT scaled fs={_lassoTexts[0].FontSize:F1} (base={baseFs:F1}) "
                             + $"x={_lassoTexts[0].X:F0} (base={baseX:F0}) texts={page.Texts.Count}");

                // ---- 6. 撤销缩放 ----
                Undo();
                InkProbe.Log($"TT undo-scale texts={page.Texts.Count} "
                             + $"fs={(page.Texts.Count > 0 ? page.Texts[0].FontSize : 0):F1}");

                // ---- 7. 搬动 40 DIP ----
                _lassoPoints.Clear();
                _lassoPoints.Add(whole);
                _lassoPoints.Add(new Point(far.X, whole.Y));
                _lassoPoints.Add(far);
                _lassoPoints.Add(new Point(whole.X, far.Y));
                _lassoPoints.Add(whole);
                SelectInLasso(page);

                if (_lassoTexts.Count > 0)
                {
                    var movedFrom = _lassoTexts[0].X;

                    _lassoBoxStartL = _lassoBoxL;
                    _lassoBoxStartT = _lassoBoxT;
                    _lassoBoxL += 40;
                    _lassoBoxT += 12;
                    ApplyLassoMove(page);

                    InkProbe.Log($"TT move x {movedFrom:F0}→{_lassoTexts[0].X:F0} "
                                 + $"y-shift=12 texts={page.Texts.Count}");

                    Undo();
                    InkProbe.Log($"TT undo-move texts={page.Texts.Count} "
                                 + $"x={(page.Texts.Count > 0 ? page.Texts[0].X : 0):F0}");
                }

                // ---- 8. 还原手写，把这一页清干净 ----
                ClearLasso();
                await RestorePageTextsAsync(page);

                InkProbe.Log($"TT restore ink={page.Container?.GetStrokes().Count ?? -1} "
                             + $"(before={inkBefore}) texts={page.Texts.Count}");
            }
            catch (Exception ex)
            {
                InkProbe.Log("TEXT-TOOLS-PROBE fail " + ex);
            }
        });
    }

    /// <summary>
    /// 自检：「美化 → 还原为手写」走一遍。
    ///
    /// 验三件事：原笔迹有没有真的被备份进文字对象、还原后笔画数能不能回到美化前、
    /// 文字对象是不是清干净了。这三条断了任意一条，用户点「还原手写」都是白点。
    /// </summary>
    public void RestoreProbeForTest(int pageIndex = 65)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("RESTORE-PROBE no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[index];
                ScrollToPage(index);
                await EnsurePageInkAsync(session, page);
                await Task.Delay(350);

                var before = page.Container?.GetStrokes().Count ?? -1;

                if (page.Texts.Count == 0)
                {
                    await BeautifyPageAsync(page, null);
                    await Task.Delay(250);
                }

                var afterBeautify = page.Container?.GetStrokes().Count ?? -1;
                var texts = page.Texts.Count;
                var withBackup = page.Texts.Count(t => t.Strokes is { Length: > 0 });
                var isfBytes = page.Texts.Sum(t => t.Strokes?.Length ?? 0);

                InkProbe.Log($"RESTORE-PROBE page={index + 1} strokes {before}->{afterBeautify} "
                             + $"texts={texts} withBackup={withBackup} isfBytes={isfBytes}");

                var done = await RestorePageTextsAsync(page);
                var afterRestore = page.Container?.GetStrokes().Count ?? -1;

                var head = $"RESTORE-PROBE done={done} strokes->{afterRestore} "
                           + $"texts->{page.Texts.Count} "
                           + $"recovered={afterRestore - afterBeautify}";

                InkProbe.Log(head);
                Title = "PROBE " + head;
            }
            catch (Exception ex)
            {
                InkProbe.Log("RESTORE-PROBE fail " + ex);
            }
        });
    }

    /// <summary>
    /// 自检：完整跑一次橡皮手势（按下 → 横扫 → 抬手），再撤销一步。
    ///
    /// 除了「指针从哪来」，走的是和真机完全相同的代码路径：
    /// BeginErase / EraseAlong / EndErase / UndoStep。
    /// 编不出来的只有笔输入本身，所以这条链跑通之后，剩下的就只差真机。
    /// </summary>
    public void EraseRunForTest(int pageIndex = 65)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("ERASE-RUN no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);
        ToolEraser.IsChecked = true;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[index];
                ScrollToPage(index);
                await EnsurePageInkAsync(session, page);
                await Task.Delay(350);

                if (page.Texts.Count == 0)
                {
                    InkProbe.Log($"ERASE-RUN page={index + 1} no-text");
                    return;
                }

                var t = page.Texts[0];
                var w = t.Width > 0 ? t.Width : Math.Max(t.FontSize, t.Text.Length * t.FontSize);
                var h = t.Height > 0 ? t.Height : t.FontSize;

                // 页内 → 视口：用布局算出来的变换，绝不手算（尺子那轮栽过一次）
                var toView = page.Frame.TransformToVisual(Viewport);
                var start = toView.TransformPoint(new Windows.Foundation.Point(t.X - 6, t.Y + h / 2));
                var end = toView.TransformPoint(new Windows.Foundation.Point(t.X + w + 6, t.Y + h / 2));

                var strokesBefore = page.Container?.GetStrokes().Count ?? -1;
                var textsBefore = page.Texts.Count;
                var undoBefore = UndoStack.Count;

                // 按下 → 分 8 步横扫 → 抬手
                var began = BeginErase(start, 0xF00D);

                for (var i = 1; i <= 8; i++)
                {
                    EraseAlong(new Windows.Foundation.Point(
                        start.X + (end.X - start.X) * i / 8.0,
                        start.Y + (end.Y - start.Y) * i / 8.0));
                }

                EndErase();

                var afterTexts = page.Texts.Count;
                var afterStrokes = page.Container?.GetStrokes().Count ?? -1;

                InkProbe.Log($"ERASE-RUN page={index + 1} began={began} "
                             + $"texts {textsBefore}->{afterTexts} "
                             + $"strokes {strokesBefore}->{afterStrokes} "
                             + $"undo {undoBefore}->{UndoStack.Count}");

                // 撤销一步：擦掉的文字必须原样回来
                Undo();

                InkProbe.Log($"ERASE-RUN undo texts={page.Texts.Count} "
                             + $"strokes={page.Container?.GetStrokes().Count ?? -1}");

                Title = $"PROBE ERASE-RUN p{index + 1} text {textsBefore}->{afterTexts} "
                        + $"undo->{page.Texts.Count}";

                // 第二段：擦一笔笔迹（走的是另一条删除路径 RemoveStrokes）
                if (page.Container is not { } container2) return;
                if (container2.GetStrokes().FirstOrDefault() is not { } one) return;

                var samplePoints = one.GetInkPoints();
                if (samplePoints.Count == 0) return;

                var onStrokeView = toView.TransformPoint(samplePoints[samplePoints.Count / 2].Position);

                var strokesA = container2.GetStrokes().Count;
                var textsA = page.Texts.Count;

                BeginErase(onStrokeView, 0xBEEF);
                EndErase();

                InkProbe.Log($"ERASE-RUN stroke strokes {strokesA}->{container2.GetStrokes().Count} "
                             + $"texts {textsA}->{page.Texts.Count}");

                Undo();

                InkProbe.Log($"ERASE-RUN stroke-undo strokes={container2.GetStrokes().Count} "
                             + $"texts={page.Texts.Count}");
            }
            catch (Exception ex)
            {
                InkProbe.Log("ERASE-RUN fail " + ex);
            }
        });
    }

    /// <summary>
    /// 自检：程序橡皮的命中判定对不对（只判定，不改任何数据）。
    ///
    /// 笔输入那一段（Mode=None → XAML 指针 → EraseAlong）只能真机验，
    /// 但几何判定最容易写错——尺子那轮就在这里栽过：坐标手算和错误公式自洽、全绿骗人。
    /// 所以这一层必须能脱机跑：文字中心该命中、空白处该零命中。
    /// </summary>
    public void EraseProbeForTest(int pageIndex = 65)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("ERASE-PROBE no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[index];
                await EnsurePageInkAsync(session, page);

                var strokes = page.Container?.GetStrokes().Count ?? -1;
                var radius = EraserRadius;

                // 1) 文字中心：应该命中 1 个文字对象
                foreach (var t in page.Texts)
                {
                    var w = t.Width > 0 ? t.Width : Math.Max(t.FontSize, t.Text.Length * t.FontSize);
                    var h = t.Height > 0 ? t.Height : t.FontSize;
                    var center = new Windows.Foundation.Point(t.X + w / 2, t.Y + h / 2);
                    var hit = ProbeAt(page, center);

                    InkProbe.Log($"ERASE-PROBE text '{t.Text}' at=({center.X:F0},{center.Y:F0}) "
                                 + $"box=({t.X:F0},{t.Y:F0},{w:F0},{h:F0}) "
                                 + $"hitTexts={hit.Texts.Count} hitStrokes={hit.Strokes.Count}");
                }

                // 2) 任意一笔的中点：必须命中这一笔（覆盖笔迹判定）
                var sample = page.Container?.GetStrokes().FirstOrDefault();
                if (sample is { } s)
                {
                    var pts = s.GetInkPoints();
                    var mid = pts.Count > 0
                        ? pts[pts.Count / 2].Position
                        : new Windows.Foundation.Point(0, 0);

                    var onStroke = ProbeAt(page, mid);
                    InkProbe.Log($"ERASE-PROBE stroke at=({mid.X:F0},{mid.Y:F0}) "
                                 + $"pts={pts.Count} hitStrokes={onStroke.Strokes.Count} "
                                 + $"hitTexts={onStroke.Texts.Count}");
                }

                // 3) 页面右下角空白：不该命中任何东西
                var blank = new Windows.Foundation.Point(page.W - 24, page.H - 24);
                var none = ProbeAt(page, blank);

                var head = $"ERASE-PROBE page={index + 1} strokes={strokes} "
                           + $"texts={page.Texts.Count} radius={radius:F1} "
                           + $"blankTexts={none.Texts.Count} blankStrokes={none.Strokes.Count}";

                InkProbe.Log(head);
                Title = "PROBE " + head;
            }
            catch (Exception ex)
            {
                InkProbe.Log("ERASE-PROBE fail " + ex);
            }
        });
    }

    public void BeautifyProbeForTest(int pageIndex = 65)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("BEAUTIFY-PROBE no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);
        ScrollToPage(index);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[index];
                await EnsurePageInkAsync(session, page);

                var strokes = page.Container?.GetStrokes().Count ?? -1;

                // 自检要的是「这一页现在重新识别一遍」，清掉 0.9.18 的判定记账，
                // 否则同一进程里跑第二遍会被当成「全是老墨迹」直接跳过。
                page.BeautifySettled.Clear();

                var ok = await BeautifyPageAsync(page, null);

                var head = $"BEAUTIFY-PROBE page={index + 1} strokes={strokes} "
                           + $"ok={ok} texts={page.Texts.Count}";

                InkProbe.Log(head);
                foreach (var t in page.Texts)
                {
                    InkProbe.Log($"  '{t.Text}' fs={t.FontSize:F1} "
                                 + $"at=({t.X:F0},{t.Y:F0}) w={t.Width:F0} font={t.Font}");
                }

                Title = "PROBE " + head;

                // 0.9.74：紧接一轮「一笔都不写」的第二次美化，复现用户崩溃时的现场。
                //
                // 用户每摘一次笔，1.6 秒后自动美化就跑一轮；之前孤立单字那条路完全不看
                // 「已判定」记账，于是整页单字被原样重认一遍，三十几个字之后进程直接消失
                // （0xc0000409 / ucrtbase）。这一轮就是用来确认修复真的生效：
                // 第二轮应当一次原生识别都不跑（日志里不该再出现 RECO char）。
                var texts1 = page.Texts.Count;
                var settled1 = page.BeautifySettled.Count;
                var ok2 = await BeautifyPageAsync(page, null);
                InkProbe.Log($"BEAUTIFY-PROBE second ok={ok2} texts={page.Texts.Count} "
                             + $"delta={page.Texts.Count - texts1} settled={settled1}");
            }
            catch (Exception ex)
            {
                InkProbe.Log("BEAUTIFY-PROBE fail " + ex);
            }
        });
    }

    /// <summary>
    /// 自检：把这一页的原始笔画点串导出成 JSON，供离线渲染成图肉眼核对。
    ///
    /// 为什么要这么干：美化判据现在卡在「InkAnalyzer 说这个是『涵』，专用识别器
    /// 说首选『等』」这种分歧上，光看日志没法判断谁对——只有把用户真实写的笔画
    /// 画出来，才知道该信哪个引擎。属于排障工具，正常使用不碰。
    /// </summary>
    public void StrokeDumpProbeForTest(int pageIndex = 0)
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("STROKE-DUMP no session");
            return;
        }

        var index = Math.Clamp(pageIndex, 0, session.Pages.Count - 1);
        ScrollToPage(index);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[index];
                await EnsurePageInkAsync(session, page);

                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var sb = new System.Text.StringBuilder();
                sb.Append("{\"page\":").Append(index + 1).Append(",\"strokes\":[");

                var first = true;
                var count = 0;
                if (page.Container is { } container)
                {
                    foreach (var s in container.GetStrokes())
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        count++;
                        sb.Append('[');
                        var p1 = true;
                        foreach (var p in s.GetInkPoints())
                        {
                            if (!p1) sb.Append(',');
                            p1 = false;
                            sb.Append('[')
                              .Append(((float)p.Position.X).ToString("F2", inv)).Append(',')
                              .Append(((float)p.Position.Y).ToString("F2", inv))
                              .Append(']');
                        }
                        sb.Append(']');
                    }
                }
                sb.Append("]}");

                var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "focusnote-strokes.json");
                System.IO.File.WriteAllText(path, sb.ToString());
                InkProbe.Log($"STROKE-DUMP page={index + 1} strokes={count} "
                             + $"chars={sb.Length} -> {path}");
            }
            catch (Exception ex)
            {
                InkProbe.Log("STROKE-DUMP fail " + ex);
            }
        });
    }
    /// <summary>
    /// 自检：切到橡皮后逐页看「笔输入到底配成什么样」。
    ///
    /// 擦不动只有三种可能，这三项能一次全排掉：
    /// `dev` 里没有 Pen → InkPresenter 根本不收笔；`mode` 不是 Erasing → 笔尖当画笔用；
    /// `er=false` → 笔尾橡皮被关掉了。
    /// </summary>
    public void EraserProbeForTest()
    {
        if (_active is not { } session)
        {
            InkProbe.Log("ERASER-PROBE no session");
            return;
        }

        ToolEraser.IsChecked = true;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"ERASER-PROBE tool={_tool} canvas={_canvasInputEnabled} ")
              .Append($"blocked={_canvasHostBlocked} ruler={Ruler.Visibility} ");

            foreach (var page in session.Pages)
            {
                if (page.Ink is null) continue;

                var presenter = page.Ink.InkPresenter;
                sb.Append($"[p{page.Index} dev={presenter.InputDeviceTypes}")
                  .Append($" mode={presenter.InputProcessingConfiguration.Mode}")
                  .Append($" er={presenter.InputConfiguration.IsEraserInputEnabled}")
                  .Append($" size={presenter.CopyDefaultDrawingAttributes().Size.Width:F1}]");
            }

            InkProbe.Log(sb.ToString());
            Title = "PROBE " + sb;
        });
    }

    /// <summary>
    /// 自检：绕开文件选择框直接把当前笔记导成 PDF，并报出文件大小。
    ///
    /// 为什么必须验：PDF 里的美化文字是清 PDFsharp 写文字对象画的，
    /// 每段都有 try 兜底，**字体嵌不进去就静默跳过** —— 不实测就发现不了
    /// 「导出的 PDF 里美化那几行凭空消失」。
    /// </summary>
    public async Task ExportProbeForTestAsync(string target)
    {
        if (_active is not { } session)
        {
            InkProbe.Log("EXPORT-PROBE no session");
            return;
        }

        try
        {
            await ExportToAsync(target);

            // 必须在导出之后数：文字的加载跟着墨迹层走（EnsurePageInk 里
            // AddRange(session.PageTexts[index])），而墨迹层是导出前才补齐的。
            // 以前在这里之前数，永远是 0，看着像「美化文字没存下来」。
            var texts = 0;
            foreach (var page in session.Pages) texts += page.Texts.Count;

            var bytes = File.Exists(target) ? new FileInfo(target).Length : -1;
            var head = $"EXPORT-PROBE ok pages={session.Pages.Count} texts={texts} bytes={bytes} path={target}";

            InkProbe.Log(head);
            Title = "PROBE " + head;
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXPORT-PROBE fail " + ex);
        }
    }

    /// <summary>
    /// 自检：按缩略图的规格把某一页渲成 PNG，确认「美化后的文字在缩略图里看得见」。
    ///
    /// 为什么要单独验：缩略图不是截屏，是 Skia 按笔迹点数据重画的
    /// （墨迹在合成层上，RenderTargetBitmap 抓不到）；而美化后的文字已经不是笔迹了，
    /// 走笔迹那条路会在缩略图上整行消失。文字必须单独用 Typeface 排一遍。
    ///
    /// 只读：不改笔迹、不改文字、不存盘。
    /// </summary>
    public async void ThumbProbeForTest(int pageIndex, int pixelWidth = ThumbRenderWidth)
    {
        if (_active is not { } session || session.Doc is not { } doc)
        {
            InkProbe.Log("THUMB-PROBE no session");
            return;
        }

        var count = Math.Min(session.Pages.Count, doc.PageCount);
        var index = Math.Clamp(pageIndex, 0, count - 1);

        try
        {
            var ink = await CollectPageInkAsync(index);
            if (ink is null)
            {
                InkProbe.Log($"THUMB-PROBE page={index + 1} ink=null");
                return;
            }

            var path = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "Local", "FocusNote", $"thumb-probe-{pixelWidth}.png");

            await Task.Run(() => doc.RenderPageToPng(index, pixelWidth, ink, path));

            var head = $"THUMB-PROBE page={index + 1} w={pixelWidth} strokes={ink.Strokes.Count} "
                       + $"texts={ink.Texts.Count} path={path}";

            InkProbe.Log(head);
            foreach (var t in ink.Texts)
                InkProbe.Log($"  '{t.Text}' fs={t.FontSize:F1} at=({t.X:F0},{t.Y:F0}) font={t.Font}");

            Title = "PROBE " + head;
        }
        catch (Exception ex)
        {
            InkProbe.Log("THUMB-PROBE fail " + ex);
        }
    }

    /// <summary>
    /// 自检：直尺接管到底有没有落到 InkPresenter 上。
    /// 真机「笔能不能进来」验不了，但「这一页的笔被摘掉了没有」必须验——
    /// 摘不掉就必然还是系统墨迹，抬笔前一定不是直线。
    /// </summary>
    private string TakeoverProbe()
    {
        var page = _active?.Pages.FirstOrDefault(p => p.Ink is not null);
        if (page?.Ink is not { } ink) return "tko=no-ink";

        var presenter = ink.InkPresenter;

        return $"tko={(RulerTakeover ? 1 : 0)}"
               + $"/dev={presenter.InputDeviceTypes}"
               + $"/mode={presenter.InputProcessingConfiguration.Mode}";
    }

    /// <summary>
    /// 自检：InputProcessingConfiguration.Mode 在这套 WinAppSDK 上能不能真的读写。
    /// 直尺实时画线全靠它在落笔前把墨迹关掉——这个开关要是不生效，
    /// 后面所有「自己画直线」的逻辑都是空谈，所以单独验一下。
    /// </summary>
    private string InkModeProbe()
    {
        var page = _active?.Pages.FirstOrDefault(p => p.Ink is not null);
        if (page?.Ink is not { } ink) return "mode=no-ink";

        try
        {
            var cfg = ink.InkPresenter.InputProcessingConfiguration;
            var before = cfg.Mode;

            cfg.Mode = Microsoft.UI.Xaml.Controls.InkInputProcessingMode.None;
            var off = cfg.Mode;

            cfg.Mode = Microsoft.UI.Xaml.Controls.InkInputProcessingMode.Inking;
            var on = cfg.Mode;

            // 测完恢复原值：直尺接管期间原值本来就是 None，
            // 不还原的话自检自己就把「不接笔」给解除了
            cfg.Mode = before;

            return $"mode={before}/{off}/{on}";
        }
        catch (Exception ex)
        {
            return "mode=err:" + ex.GetType().Name;
        }
    }

    /// <summary>
    /// 直尺「实时画线」的自检：验证接管之后真正走的那条提交链路。
    ///
    /// 接管本身要靠真实笔输入（不能模拟鼠标/笔），但接管之后就是 SubmitRulerLine。
    /// 这里沿尺边造一条 400 DIP 的线段提交上去，读回新笔迹的点数（2 = 严格直线），
    /// 再删干净。不存盘、不入撤销。
    /// </summary>
    private string RulerLiveProbe()
    {
        if (_active is null || _active.Pages.Count == 0) return "live=no-page";

        var page = _active.Pages[Math.Clamp(_pageIndex, 0, _active.Pages.Count - 1)];
        EnsurePageInk(_active, page);

        var container = page.Container;
        if (container is null) return "live=no-container";

        // 沿尺子上沿外侧 6 DIP，跨 400 DIP
        var y = Ruler.Center.Y - InkRuler.RulerThick / 2 - 6;
        var a = new Windows.Foundation.Point(Ruler.Center.X - 200, y);
        var b = new Windows.Foundation.Point(Ruler.Center.X + 200, y);

        // 实时接管在落笔那一刻用的就是这个判定
        var band = Ruler.TryHitBand(a, out var bandTop);
        var inside = Ruler.TryHitBand(new Windows.Foundation.Point(Ruler.Center.X, Ruler.Center.Y), out _);
        var outside = Ruler.TryHitBand(new Windows.Foundation.Point(Ruler.Center.X, y - 200), out _);

        var wasSuppress = _suppressUndo;
        _suppressUndo = true;

        InkStroke? stroke = null;
        var pts = -1;

        try
        {
            stroke = SubmitRulerLine(page, a, b);
            pts = stroke?.GetInkPoints().Count ?? -1;
        }
        finally
        {
            if (stroke is not null) RemoveStrokes(container, [stroke]);
            _suppressUndo = wasSuppress;
        }

        return $"live={band}/{bandTop} face={inside} far={outside} pts{pts}";
    }

    /// <summary>
    /// 翻到第 2 页再跑一次拉直自检。第 2 页在画布里纵向下移了整整一页高，
    /// 手算坐标时这一整页的偏差在上面的 dOff 里体现不出来（第 1 页 Top=0）。
    /// 没有第 2 页就返回空串。
    /// </summary>
    private string Page2StraightenProbe()
    {
        if (_active is not { Pages.Count: >= 2 }) return "";

        var page2 = _active.Pages[1];
        SetScroll(page2.Top - 4);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            Title += " | p2:" + RulerStraightenProbe();
        });

        return "";
    }

    /// <summary>
    /// 在内存里造一条"贴着尺边、手抖"的笔画，真跑一遍拉直流程，看笔迹有没有变成直线。
    ///
    /// 为什么要造笔画：吸附判定曾经恒为 false，所以「建直笔 + 换掉原笔」这段代码
    /// 从来没真正执行过。只验 TrySnap 的返回值证明不了链路通。
    /// 全程不调 ScheduleSave，测完把新增的笔画删掉，不会污染用户的笔记。
    /// </summary>
    private string RulerStraightenProbe()
    {
        if (_active is null || _active.Pages.Count == 0) return "straighten=no-page";

        var page = _active.Pages[Math.Clamp(_pageIndex, 0, _active.Pages.Count - 1)];
        EnsurePageInk(_active, page);

        var container = page.Container;
        if (container is null) return "straighten=no-container";

        var before = container.GetStrokes().ToList();

        try
        {
            // 一条明显手抖的横线：**压在尺面上**（用户就是这么画的，尺子半透明，
            // 笔尖落在尺身中间很自然），纵向 ±12 来回抖
            var edgeY = Ruler.Center.Y;
            var toPage = Viewport.TransformToVisual(page.Ink!);

            var pts = new List<InkPoint>();
            for (var i = 0; i <= 40; i++)
            {
                var vx = Ruler.Center.X - 200 + i * 10;
                var vy = edgeY + (i % 2 == 0 ? -12 : 12);
                pts.Add(new InkPoint(
                    toPage.TransformPoint(new Windows.Foundation.Point(vx, vy)), 1.0f));
            }

            // 顺带把「手算坐标」和「视觉树给的真坐标」的差值打出来：
            // 手算漏了页面在画布里的 Canvas.Left/Top，差值就是漏掉的那一段
            var toView = page.Ink!.TransformToVisual(Viewport);
            var real0 = toView.TransformPoint(pts[0].Position);
            var zoomNow = PageZoom.ScaleX <= 0 ? 1 : PageZoom.ScaleX;
            var hand0 = new Windows.Foundation.Point(
                pts[0].Position.X * zoomNow + PageOffset.X,
                pts[0].Position.Y * zoomNow + PageOffset.Y);
            var offMsg = $"dOff={real0.X - hand0.X:0},{real0.Y - hand0.Y:0} ";

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = Microsoft.UI.Colors.Black,
                Size = new Size(3, 3),
                PenTip = PenTipShape.Circle,
                FitToCurve = true
            });

            var probe = builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);
            container.AddStrokes(new[] { probe });

            var wasSuppressed = _suppressUndo;
            _suppressUndo = true;

            HashSet<InkStroke> replaced;
            try { replaced = StraightenWithRuler(page, new[] { probe }); }
            finally { _suppressUndo = wasSuppressed; }

            var added = container.GetStrokes().Where(s => !before.Contains(s)).ToList();
            var fresh = added.FirstOrDefault(s => !ReferenceEquals(s, probe));

            var result = offMsg + $"straighten=rep{replaced.Count}/add{added.Count}/"
                         + $"pts{(fresh is null ? -1 : fresh.GetInkPoints().Count)}";

            // 收拾干净：测试期间新增的笔画全部删掉，别留在用户笔记里
            try { RemoveStrokes(container, added); } catch { }

            return result;
        }
        catch (Exception ex)
        {
            return "straighten=ERR:" + ex.GetType().Name;
        }
    }

    /// <summary>调试用：启动即弹「新建笔记」对话框（命令行 --new-note），给自动化验证用。</summary>
    public async Task ShowNewNoteDialogForTestAsync()
    {
        // 视觉树要挂载后 XamlRoot 才有值，等它就绪再弹
        for (var i = 0; i < 100 && Root.XamlRoot is null; i++) await Task.Delay(100);
        await CreateNoteAndOpenAsync();
    }

    /// <summary>调试用：按标题片段打开一本笔记（命令行 --open-title &lt;片段&gt;）。</summary>
    public async Task OpenByTitleAsync(string text)
    {
        var entry = NoteLibrary.Current.Notes
            .Where(n => !n.Trashed && n.Title.Contains(text, StringComparison.Ordinal))
            .OrderByDescending(n => n.UpdatedAt)
            .FirstOrDefault();

        if (entry is null)
        {
            InkProbe.Log($"OPEN by-title miss \"{text}\" notes={NoteLibrary.Current.Notes.Count}");
            return;
        }

        await OpenEntryAsync(entry);
    }

    // ==================== 资源自检 ====================

    /// <summary>
    /// 自检：触摸手势判定（单指平移 / 双指捏合）。
    ///
    /// 历史教训：0.3.13 用 Pointer.IsInContact 判「手指还在不在屏上」，
    /// 结果某些触摸驱动对触摸恒报 false，把用户正按着的手指也剔掉了 ——
    /// 双指永远凑不齐（缩放完全没反应）、单指每帧被打断（滑不动、只往一边走）。
    /// 现在的判据只有一个：**最近有没有收到这个触点的事件**。
    ///
    /// 这里不需要真的触摸，直接把表塞成各种状态，验六件事：
    ///   1. 手掌（很久没动）+ 手指（刚落下）→ 只能算一根，不能进捏合
    ///   2. 两根都在动 → 能凑成一对，且挑的是最近动过的两根
    ///   3. 进入捏合后锁定这两根
    ///   4. 捏合中手指按住不动（静默超过活跃窗口）→ 不能中途断开
    ///   5. 抬起一根 → 捏合结束，剩下那根接管平移
    ///   6. 八秒没消息的触点被清掉，正在用的不受影响
    ///
    /// 用法：--touch-probe
    /// </summary>
    public void TouchProbeForTest()
    {
        var fails = 0;

        void Check(string name, bool ok, string detail)
        {
            if (!ok) fails++;
            InkProbe.Log($"TOUCH-PROBE {(ok ? "ok  " : "FAIL")} {name} {detail}");
        }

        var now = Environment.TickCount64;

        void Reset()
        {
            _touch.Clear();
            _panning = false;
            _pinching = false;
            _pinchA = 0;
            _pinchB = 0;
            _rulerGrip = RulerHit.None;
            _flingVel = 0;
        }

        // --- 1. 手掌压着（三秒没动）+ 手指刚落下：只能算一根 ---
        //     这正是「写着写着单指一拖就变缩放」的现场
        Reset();
        SetTouch(901, new Windows.Foundation.Point(100, 100));
        _touch[901].LastSeen = now - 3000;
        SetTouch(902, new Windows.Foundation.Point(200, 100));

        var live = LiveTouches();
        Check("palm-not-counted", live == 1, $"live={live}");

        var picked = PickPinchPair(out _, out _);
        Check("palm-no-pinch", !picked, $"picked={picked}");

        // --- 2. 两根都在动：能凑成一对，距离对得上 ---
        SetTouch(901, new Windows.Foundation.Point(100, 100));
        SetTouch(902, new Windows.Foundation.Point(200, 100));

        var okPair = PickPinchPair(out var pa, out var pb);
        var dist = okPair
            ? Math.Round(Distance(_touch[pa].Pos, _touch[pb].Pos))
            : -1;
        Check("pinch-pair", okPair && Math.Abs(dist - 100) < 0.5, $"dist={dist}");

        // --- 3. 建立捏合，两根要锁定住 ---
        var begun = BeginPinch();
        Check("pinch-begin", begun && _pinching && _pinchA != 0 && _pinchB != 0,
              $"begun={begun} pinch={_pinching} a={_pinchA} b={_pinchB}");

        // --- 4. 按住不动（静默超过活跃窗口）不能让捏合中途断掉 ---
        _touch[_pinchA].LastSeen = now - 6000;
        _touch[_pinchB].LastSeen = now - 6000;
        Check("pinch-sticky",
              _pinching && IsTouchIdAlive(_pinchA) && IsTouchIdAlive(_pinchB),
              $"pinch={_pinching} a={IsTouchIdAlive(_pinchA)} b={IsTouchIdAlive(_pinchB)}");

        // --- 4b. 一根有事件、一根长期静默 = 手掌混进来了，必须识别出来；
        //         但两根一起静默（用户按住不动）不能判成手掌 ---
        _touch[_pinchA].LastSeen = now - 6000;
        _touch[_pinchB].LastSeen = now;
        Check("pinch-stale-side", PinchPairHasStaleSide(), "stale side not detected");

        _touch[_pinchA].LastSeen = now - 6000;
        _touch[_pinchB].LastSeen = now - 6000;
        Check("pinch-both-idle", !PinchPairHasStaleSide(), "both idle wrongly flagged");

        // --- 5. 抬起一根：捏合结束，剩下那根接管平移 ---
        var keep = _pinchA;
        var lift = _pinchB;
        ForgetTouch(lift);

        Check("pinch-end", !_pinching, $"pinch={_pinching}");

        AdoptRemainingTouch();
        Check("adopt-pan", _panning && _panId == keep,
              $"pan={_panning} id={_panId} want={keep}");

        // --- 6. 超时清理：八秒没消息的清掉，新的留着 ---
        Reset();
        SetTouch(903, new Windows.Foundation.Point(50, 50));
        _touch[903].LastSeen = now - (TouchStaleMs + 1000);
        SetTouch(904, new Windows.Foundation.Point(60, 60));
        DropStaleTouches();
        Check("drop-stale", !_touch.ContainsKey(903) && _touch.ContainsKey(904),
              $"left={_touch.Count}");

        // --- 收尾：别把脏状态留给真正的用户操作 ---
        Reset();
        _selImage = null;

        InkProbe.Log($"TOUCH-PROBE done fails={fails}");
        try { Title = $"TOUCH-PROBE done fails={fails}"; } catch { }
    }

    /// <summary>
    /// 自检：按顺序打开多本笔记，每开一本打一次资源占用。
    ///
    /// 验的是「先开两本大 PDF，再开一本笔记 → 纸面变白、卡死、闪退」这条路径。
    /// 位图（SoftwareBitmapSource）不在 GC 堆里，看托管内存是看不出来的，
    /// 必须按每页的渲染像素自己算；PDF 整份字节则直接问 <see cref="PdfDocument.IsLoaded"/>。
    ///
    /// 用法：--stress-probe=九年级|冠森初二②班|冠森初二①班
    /// </summary>
    public async Task StressProbeForTestAsync(string[] titles)
    {
        LogResourceUsage("start");
        InkProbe.Log($"STRESS open list = {string.Join(" | ", titles)}");

        foreach (var title in titles)
        {
            InkProbe.Log($"STRESS opening -> {title}");
            try
            {
                await OpenByTitleAsync(title);
            }
            catch (Exception ex)
            {
                InkProbe.Log("STRESS open failed: " + ex.Message);
            }

            // 等位图补齐 + 防抖重渲跑完，不然统计到的是「刚建完空纸」的状态
            await Task.Delay(2000);
            LogResourceUsage($"after open {title}");

            // 只打开不翻页是复现不出来的：真正的峰值在「翻过整本 + 放大」之后
            await SweepActiveDocumentAsync();
            LogResourceUsage($"after sweep {title}");
        }

        // 切回第一本，验证「被卸掉的墨迹能原样装回来」（笔画数应该回到原值）。
        // 必须先滚回顶部：sweep 把位置留在了最后一页，那一页本来就没有笔迹。
        if (titles.Length > 0)
        {
            InkProbe.Log("STRESS back to first");
            await OpenByTitleAsync(titles[0]);
            await Task.Delay(600);
            SetScroll(0);
            await Task.Delay(1500);
            LogResourceUsage("back to first top");
        }

        InkProbe.Log("STRESS done");
    }

    /// <summary>把当前文档扫几个位置再放大一档，模拟用户翻讲义（自检用）。</summary>
    private async Task SweepActiveDocumentAsync()
    {
        if (_active is null) return;

        foreach (var frac in new[] { 0.15, 0.35, 0.55, 0.75, 0.95 })
        {
            SetScroll(_contentHeight * frac);
            await Task.Delay(700);
        }

        ZoomAt(2.0, ViewportCenter);
        await Task.Delay(1200);
        ZoomAt(1.0, ViewportCenter);
        await Task.Delay(800);
    }

    /// <summary>把进程内存与各会话的资源占用写进日志（位图占用自己算，GC 数不到）。</summary>
    private void LogResourceUsage(string tag)
    {
        long ws = 0, priv = 0;
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            p.Refresh();
            ws = p.WorkingSet64;
            priv = p.PrivateMemorySize64;
        }
        catch
        {
            // 拿不到就算了，别让自检本身抛
        }

        var gc = GC.GetTotalMemory(false);

        long bitmapBytes = 0;
        var bitmaps = 0;
        var inks = 0;
        var inkStrokes = 0;
        var docBytes = 0L;

        foreach (var s in _sessions)
        {
            if (s.Doc is { IsLoaded: true } doc) docBytes += doc.ByteSize;

            foreach (var page in s.Pages)
            {
                inks += page.Layers.Count(l => l.Ink is not null);
                foreach (var layer in page.Layers)
                    if (layer.InkLoaded && layer.Container is { } c) inkStrokes += c.GetStrokes().Count;

                if (!page.HasBitmap) continue;

                bitmaps++;
                bitmapBytes += EstimateBitmapBytes(page);
            }
        }

        InkProbe.Log(
            $"RES {tag}: ws={ws / 1048576}MB priv={priv / 1048576}MB gc={gc / 1048576}MB " +
            $"bitmaps={bitmaps}({bitmapBytes / 1048576}MB) ink={inks}/strokes={inkStrokes} " +
            $"pdfLoaded={docBytes / 1048576}MB sessions={_sessions.Count}");

        // 每本一行，能直接看出「切走的文档有没有把资源还回来」
        foreach (var s in _sessions)
        {
            var count = 0;
            var bytes = 0L;
            var pageInks = 0;
            var strokes = 0;
            foreach (var page in s.Pages)
            {
                pageInks += page.Layers.Count(l => l.Ink is not null);
                foreach (var layer in page.Layers)
                    if (layer.InkLoaded && layer.Container is { } c) strokes += c.GetStrokes().Count;

                if (!page.HasBitmap) continue;
                count++;
                bytes += EstimateBitmapBytes(page);
            }

            InkProbe.Log(
                $"RES   [{(ReferenceEquals(s, _active) ? "*" : " ")}] {s.Entry.Title} " +
                $"pages={s.Pages.Count} bmp={count}({bytes / 1048576}MB) ink={pageInks}/strokes={strokes} " +
                $"pageInk={s.PageInk.Sum(b => (long)(b?.Length ?? 0)) / 1024}KB " +
                $"pdf={(s.Doc is { IsLoaded: true } d ? $"{d.ByteSize / 1048576}MB" : "released")}");
        }
    }

    /// <summary>一页位图实际占多少字节：按渲染时的像素宽 × 高宽比 × 4 字节算。</summary>
    private long EstimateBitmapBytes(PageView page)
    {
        if (page.W <= 0) return 0;

        var pw = page.BitmapZoom > 0
            ? Math.Min(MaxPagePixelWidth,
                       (int)Math.Round(page.W * Math.Min(page.BitmapZoom, EffRasterZoom) * RasterScale))
            : LowResPrefetchWidth;

        var ph = (int)Math.Round(pw * page.H / page.W);
        return (long)pw * ph * 4;
    }

    /// <summary>
    /// 批量导入 PDF：先复制进库，再打开库内副本。
    /// 这样一来源文件被删、被移动、被别的程序独占，都不影响后续批注。
    /// 单份坏了不影响其它份，失败原因汇总给调用方提示。
    /// </summary>
    private async Task<(List<NoteEntry> Entries, List<string> Failures)> ImportPdfsAsync(
        IEnumerable<string> paths, string folder = "")
    {
        var entries = new List<NoteEntry>();
        var failures = new List<string>();

        _busy = true;
        try
        {
            foreach (var path in paths)
            {
                try
                {
                    var entry = await NoteLibrary.Current.ImportPdfAsync(path, folder);

                    // 老版本的批注是按 PDF 路径哈希存的，顺手搬过来，升级不丢笔迹
                    try
                    {
                        var legacy = NoteStore.LegacyPathFor(path);
                        var target = NoteStore.PathFor(entry.Id);
                        if (File.Exists(legacy) && !File.Exists(target)) File.Copy(legacy, target);
                    }
                    catch
                    {
                        // 迁移失败就当作没有旧批注
                    }

                    entries.Add(entry);
                }
                catch (Exception ex)
                {
                    failures.Add($"{System.IO.Path.GetFileName(path)}：{ex.Message}");
                }
            }
        }
        finally
        {
            _busy = false;
        }

        return (entries, failures);
    }

    /// <summary>单份导入（命令行打开、导出后重开等旧入口）：入库后直接打开。</summary>
    private async Task ImportPdfAsync(string path, string folder = "")
    {
        var (entries, failures) = await ImportPdfsAsync([path], folder);
        if (entries.Count == 0)
        {
            await ShowMessageAsync("打不开这个 PDF", failures.FirstOrDefault() ?? "未知错误");
            return;
        }

        if (failures.Count > 0)
            await ShowMessageAsync("导入失败", failures[0]);

        await OpenEntryAsync(entries[0]);

        // 首页卡片的封面：导入后就顺手把首页缩略图渲出来（后台跑，不挡打开）。
        // 不提前做的话，用户从编辑页退回首页会先看到一张图案封面，
        // 后台补图跑完才"啪"地换成文档首页，很跳眼。
        _ = NoteLibrary.Current.EnsurePdfThumbAsync(entries[0]);
    }

    /// <summary>
    /// 页面在界面上的显示尺寸（DIP）：以 660 宽为基准，极高的页面按 1400 限高反算。
    /// 导出时用它把墨迹坐标换算回 PDF 的 pt，所以必须和显示逻辑共用同一份计算。
    /// </summary>
    private static (double W, double H) ComputeDisplaySize(PdfPageInfo page)
    {
        const double maxWidth = 660;
        const double maxHeight = 1400;

        var w = maxWidth;
        var h = w / page.AspectRatio;
        if (h > maxHeight)
        {
            h = maxHeight;
            w = h * page.AspectRatio;
        }

        return (w, h);
    }

    // ==================== 导出 ====================

    private async void Export_Click(object sender, RoutedEventArgs e) =>
        await BeginExportAsync(selectPages: true);

    /// <summary>
    /// Ctrl+E 的快路径：不弹选页框，整本导出。
    /// tooltip 上一直写着 (Ctrl+E)，但快捷键此前从未实现（0.9.89 补上）。
    /// </summary>
    private async Task ExportAllQuickAsync() => await BeginExportAsync(selectPages: false);

    /// <summary>
    /// 导出入口。selectPages=true 时先弹「导出选中页」，false 是整本快路径。
    /// 弹窗返回后再开文件保存框——反过来先让用户选路径、再取消导出，会留下一个空文件。
    /// </summary>
    private async Task BeginExportAsync(bool selectPages)
    {
        if (_active is not { } session || _busy) return;

        var isPdf = session.Doc is not null;

        List<int>? chosen = null;
        var skipUnmarked = false;

        if (selectPages)
        {
            var choice = await ShowExportRangeDialogAsync(session);
            if (choice is null) return;

            // 弹窗是模态的，但用户可能用快捷键切了标签；别把新笔记导成旧笔记的页
            if (!ReferenceEquals(session, _active)) return;

            chosen = choice.Pages;
            skipUnmarked = choice.SkipUnmarked;
        }

        var suffix = isPdf ? "-批注" : "";
        if (chosen is not null && chosen.Count != session.Pages.Count) suffix += "-选页";

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(session.Entry.Title) + suffix
        };
        picker.FileTypeChoices.Add("PDF 文档", [".pdf"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

        var file = await picker.PickSaveFileAsync();
        if (file is null) return;

        try
        {
            await ExportToAsync(file.Path, chosen, skipUnmarked);

            var rangeNote = chosen is null || chosen.Count == session.Pages.Count
                ? ""
                : $"\n范围：{PageRange.Format(chosen)}（{chosen.Count} 页）";

            await ShowMessageAsync("导出完成",
                $"{(isPdf ? "批注已写入" : "已导出为 PDF")}：\n{file.Path}{rangeNote}");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("导出失败", ex.Message);
        }
    }

    /// <summary>把当前笔记写到指定 PDF。也供命令行直接调用。</summary>
    public Task ExportToAsync(string target) => ExportToAsync(target, null, false);

    /// <summary>
    /// 把当前笔记写到指定 PDF。
    /// <paramref name="pageIndices"/> 为 null 时导出全部页；否则只导出这些 0 起页号。
    /// <paramref name="skipUnmarked"/> 跳过没有任何笔迹/文字/图片/空白带的页
    /// （PDF 页就是"没批注过"，空白笔记就是"空白页"）。
    /// </summary>
    public async Task ExportToAsync(string target, IReadOnlyList<int>? pageIndices, bool skipUnmarked = false)
    {
        if (_active is not { } session) return;

        _busy = true;

        // 79 页的讲义导出要三十多秒，全程没有任何反馈的话，用户看到的就是
        // 「点了导出没反应」——实际是在跑。所以给页码进度。
        ShowLoading("正在导出…");
        try
        {
            // 墨迹层是按视口按需建的，导出要读整本，先全部补齐（含存档里的笔迹）。
            // 选页导出只补选中的页：几百页的 PDF 只为导 5 页去建全书墨迹层，
            // 既慢又白白把内存推高。
            await EnsureInkForAsync(session, pageIndices);

            var pages = CollectInk(pageIndices);

            if (skipUnmarked)
            {
                pages.RemoveAll(IsUnmarkedPage);
                if (pages.Count == 0)
                    throw new InvalidOperationException(
                        "选中的页都还没有内容，没有可导出的页。");
            }

            // 进度回调在后台线程上跑，改 XAML 必须回主线程
            void Report(int done, int total) => DispatcherQueue.TryEnqueue(() =>
            {
                if (LoadingPanel.Visibility == Visibility.Visible)
                    LoadingText.Text = $"正在导出 {done}/{total} 页…";
            });

            if (session.Doc is null)
            {
                // 空白笔记本：没有原 PDF 可叠，自己建一份。
                // 纸型逐页取——某几页改成横线纸之后，导出也得是横线的；
                // 底色整本取——用户为了投影切成纯白，导出的也得是纯白
                // 纸型要给「整本」的列表：ExportNote 内部按 SourcePageIndex 取，
                // 只传选中页的话，第 30 页会去 papers[29] 取到别页的纸型（或掉到末尾那条）。
                var papers = session.Pages.Select(p => p.Paper).ToList();
                var tint = PaperTint.Clean(session.Entry.Tint);
                await Task.Run(() => PdfExporter.ExportNote(target, pages, papers, tint, Report));
                return;
            }

            var source = NoteLibrary.Current.PdfPathOf(session.Entry);
            await Task.Run(() => PdfExporter.Export(source, target, pages, Report));
        }
        finally
        {
            HideLoading();
            _busy = false;
        }
    }

    /// <summary>只给选中的页补墨迹层；null 表示整本（老行为）。</summary>
    private async Task EnsureInkForAsync(EditorSession session, IReadOnlyList<int>? pageIndices)
    {
        if (pageIndices is null)
        {
            await EnsureAllInkAsync(session);
            return;
        }

        foreach (var index in pageIndices)
        {
            if (index >= 0 && index < session.Pages.Count)
                await EnsurePageInkAsync(session, session.Pages[index]);
        }
    }

    /// <summary>
    /// 这一页有没有用户写/贴/插的东西。
    /// 不看 PDF 原页内容——PDF 页只导批注时，"没批注"就是空页。
    /// </summary>
    private static bool IsUnmarkedPage(PageInkData page) =>
        page.Strokes.Count == 0
        && page.Texts.Count == 0
        && page.Images.Count == 0
        && page.Bands.Count == 0;

    /// <summary>
    /// 每页的容器里就是这一页的笔画，坐标已经是页内 DIP，
    /// 所以不需要「装载—读取—再装回去」那一套，直接读即可。
    /// </summary>
    private List<PageInkData> CollectInk(IReadOnlyList<int>? pageIndices = null)
    {
        var result = new List<PageInkData>();

        if (_active is null) return result;
        if (_active.Doc is null) return CollectNoteInk(_active, pageIndices);

        // 导出的 PDF 里也不该有激光笔迹
        FlushLaserStrokes();

        var doc = _active.Doc;
        var count = Math.Min(_active.Pages.Count, doc.PageCount);
        IEnumerable<int> indices = pageIndices ?? Enumerable.Range(0, count);

        foreach (var i in indices)
        {
            if (i < 0 || i >= count) continue;

            var page = _active.Pages[i];
            var (w, baseH) = ComputeDisplaySize(doc.Pages[i]);

            // DisplayHeight 用「插过空白之后」的高度：导出时这一页的纸会跟着变长，
            // 墨迹按同一套比例换算，写在空白区里的过程才不会掉出页面
            var data = new PageInkData
            {
                SourcePageIndex = i,
                // 整页尺寸含四边留白：墨迹坐标就是页面坐标，按整页比例换算即可
                DisplayWidth = page.W,
                DisplayHeight = page.H,
                BaseDisplayWidth = page.BaseW,
                BaseDisplayHeight = baseH,
                MarginL = page.Margin.L,
                MarginT = page.Margin.T,
                MarginB = page.Margin.B
            };
            _ = w;
            foreach (var band in page.Bands) data.Bands.Add(band.Clone());

            // 导出前已经 EnsureAllInk，正常都有容器；万一没有就当作这页没写过
            // 多图层：按层顺序合并所有可见层的笔迹，隐藏层不导出。
            CollectVisibleLayerStrokes(page, data, 0);

            // 美化后的文字不是笔迹，得单独带上；不带的话导出会少掉整段内容
            foreach (var text in page.Texts) data.Texts.Add(TextData.From(text));

            // 插入的图片同理：画在纸面上、墨迹下面的那一层
            foreach (var image in page.Images) data.Images.Add(ImageData.From(image));

            result.Add(data);
        }

        return result;
    }

    /// <summary>
    /// 把一页所有「可见」图层的笔迹按顺序合进 data（导出/缩略图共用）。
    /// <paramref name="minStep"/> 抽稀步长：导出给 0 不抽，缩略图给 ThumbInkStep。
    /// 隐藏层（Visible=false）跳过——隐藏就不导出。
    /// </summary>
    private void CollectVisibleLayerStrokes(PageView page, PageInkData data, double minStep)
    {
        foreach (var layer in page.Layers)
        {
            if (!layer.Visible) continue;
            if (layer.Container is not { } container) continue;

            foreach (var stroke in container.GetStrokes())
            {
                if (ToStrokeData(stroke, minStep) is { } strokeData) data.Strokes.Add(strokeData);
            }
        }
    }

    /// <summary>
    /// 空白笔记本的页数据。尺寸直接取界面上的 W/H——墨迹就是按这个尺寸写的，
    /// 导出时按 pt/DisplayWidth 等比缩放，屏幕上怎么排，纸上就怎么排。
    /// </summary>
    private List<PageInkData> CollectNoteInk(EditorSession session, IReadOnlyList<int>? pageIndices = null)
    {
        var result = new List<PageInkData>();

        FlushLaserStrokes();

        IEnumerable<int> indices = pageIndices ?? Enumerable.Range(0, session.Pages.Count);

        foreach (var i in indices)
        {
            if (i < 0 || i >= session.Pages.Count) continue;

            var page = session.Pages[i];
            var data = new PageInkData
            {
                SourcePageIndex = i,
                DisplayWidth = page.W,
                DisplayHeight = page.H,
                BaseDisplayWidth = page.BaseW,
                BaseDisplayHeight = page.BaseH,
                MarginL = page.Margin.L,
                MarginT = page.Margin.T,
                MarginB = page.Margin.B
            };
            foreach (var band in page.Bands) data.Bands.Add(band.Clone());

            CollectVisibleLayerStrokes(page, data, 0);

            foreach (var text in page.Texts) data.Texts.Add(TextData.From(text));
            foreach (var image in page.Images) data.Images.Add(ImageData.From(image));

            result.Add(data);
        }

        return result;
    }

    /// <summary>
    /// 一笔墨迹 → 纯数据（脱离 WinRT 对象，可以丢到后台线程画）。
    /// minStep > 0 时按步长抽稀：缩略图只有 240px 宽，密集点对观感毫无贡献，
    /// 却要多花几倍的 WinRT 往返时间，而这个转换是跑在 UI 线程上的。
    /// </summary>
    private static StrokeData? ToStrokeData(InkStroke stroke, double minStep)
    {
        var attributes = stroke.DrawingAttributes;
        var points = stroke.GetInkPoints();
        if (points.Count == 0) return null;

        // 有压感的笔（钢笔 / 书法笔）每点宽度不同，导出要逐点填；
        // 不读压感的笔（荧光笔 / 圆珠笔 / 激光笔）等宽，走原来的曲线路径。
        var variable = !attributes.IgnorePressure;

        // 书法笔是 2:1 的椭圆笔尖（0.9.86 起）：屏幕上不同方向的粗细差由笔尖方向决定，
        // 导出做不到逐方向扫掠，取宽窄两边的中值当基准，粗细变化靠压力。
        var baseWidth = (attributes.Size.Width + attributes.Size.Height) / 2;

        // 0.9.54：深色主题下屏幕上的墨是暖白，导出 PDF 必须落回标准墨黑（白纸黑字）。
        var exportColor = InkTheme.Canonical(attributes.Color);

        var data = new StrokeData
        {
            Argb = (uint)(exportColor.A << 24 | exportColor.R << 16
                        | exportColor.G << 8 | exportColor.B),
            Width = baseWidth,
            IsHighlighter = attributes.DrawAsHighlighter,
            VariableWidth = variable
        };

        var lastX = double.NaN;
        var lastY = 0.0;
        var lastPressure = -1.0;

        foreach (var point in points)
        {
            var x = point.Position.X;
            var y = point.Position.Y;
            var pressure = Math.Clamp((double)point.Pressure, 0, 1);

            // 抽稀：离上一点太近、压力也没明显变化的点直接跳过。
            // 压力变化必须留着——那是书法笔和钢笔笔锋的唯一来源。
            if (minStep > 0 && !double.IsNaN(lastX))
            {
                var dx = x - lastX;
                var dy = y - lastY;
                if (dx * dx + dy * dy < minStep * minStep && Math.Abs(pressure - lastPressure) < 0.15)
                    continue;
            }

            data.Points.Add((x, y));

            // InkPresenter 的压感映射不对外公开，用近似公式：
            // 轻按约 1/4、重按满宽。日常书写的压力区间里够接近。
            data.Widths.Add(variable ? baseWidth * (0.25 + 0.75 * pressure) : baseWidth);

            lastX = x;
            lastY = y;
            lastPressure = pressure;
        }

        return data.Points.Count == 0 ? null : data;
    }

    private void UpdatePager()
    {
        var total = Math.Max(1, _active?.Pages.Count ?? 1);

        // 连续滚动之后，页码只是一个指示器；翻页靠滚动和 PgUp/PgDn，工具栏不再放箭头
        PageLabel.Text = $"{_pageIndex + 1} / {total}";

        // 预览按钮跟着文档类型走：PDF 才显示
        SyncPdfUi();

        // 「还原手写」跟着这一页有没有可还原的美化文字走
        SyncRestoreButton();
    }

    private void PrevPage_Click(object sender, RoutedEventArgs e) => ScrollToPage(_pageIndex - 1);

    private void NextPage_Click(object sender, RoutedEventArgs e) => ScrollToPage(_pageIndex + 1);

    // ==================== PDF 缩略图预览 ====================
    // 工具栏「页面预览」按钮打开一个全屏网格，列出这本 PDF 的每一页。
    // 缩略图懒渲染：只有被 GridView 虚拟化划到的页才真正调 PDFium，
    // 渲染宽度固定 240px（显示 120 DIP 的 2 倍，高分屏不发虚），
    // 并发 2 路（PDFium 内部已串行化，再多也只是排队），缓存上限 100 张。

    /// <summary>缩略图缓存条数上限。超了按「最久没用」淘汰，防大 PDF 吃满内存。</summary>
    private const int ThumbCacheLimit = 100;

    /// <summary>缩略图渲染像素宽。显示 120 DIP，取 2 倍兼顾 200% 缩放。</summary>
    private const int ThumbRenderWidth = 240;

    /// <summary>网格每格的显示宽（DIP），与 XAML DataTemplate 保持一致。</summary>
    private const double ThumbCellWidth = 120;

    /// <summary>格子图片区最大高度（DIP）：196 总高减去 24 页码行。</summary>
    private const double ThumbImageMaxHeight = 172;

    private static readonly SolidColorBrush ThumbFrameNormal = new(Color.FromArgb(255, 0xED, 0xED, 0xF2));
    private static readonly SolidColorBrush ThumbFrameCurrent = new(Color.FromArgb(255, 0x62, 0x56, 0xE8));
    private static readonly SolidColorBrush ThumbLabelNormal = new(Color.FromArgb(255, 0x9C, 0x9C, 0xA9));
    private static readonly SolidColorBrush ThumbLabelCurrent = new(Color.FromArgb(255, 0x62, 0x56, 0xE8));

    private readonly ObservableCollection<ThumbItem> _thumbs = [];
    private readonly Dictionary<int, SoftwareBitmapSource> _thumbCache = [];
    private readonly List<int> _thumbCacheOrder = [];
    private readonly HashSet<int> _thumbPending = [];
    /// <summary>导出路径栅格化 PDF 页时共用的 PDFium 闸门（缩略图预览改用串行泵，不再走这里）。</summary>
    private readonly SemaphoreSlim _thumbGate = new(2);
    /// <summary>每次打开/关闭缩略图面板递增，用来让还在排队的旧渲染作废。</summary>
    private int _thumbEpoch;

    /// <summary>
    /// 划动停手多久后才开始补图（毫秒）。快速划动时容器被接连回收/重建，
    /// 这期间只留占位灰，不追着看不见的页渲染——既省 CPU，也避开高频换图把合成层拖垮。
    /// </summary>
    private const long ThumbSettleMs = 130;

    /// <summary>容器变化（要页 / 回收）的最后时刻，用来判断是否还在快速划动。</summary>
    private long _thumbLastChurnTicks;

    /// <summary>当前被容器“要着”的页（ContainerContentChanging 加、回收时删）。</summary>
    private readonly HashSet<int> _thumbWanted = [];

    /// <summary>排队等着渲染的页（配合 _thumbPending 去重）。</summary>
    private readonly Queue<int> _thumbQueue = [];

    /// <summary>渲染泵是否在跑：同一时刻只跑一条，串行出图。</summary>
    private bool _thumbPumpRunning;

    /// <summary>已经统计过“有批注”的页，同一页重渲时不重复计数。</summary>
    private readonly HashSet<int> _thumbInkedSeen = [];

    /// <summary>
    /// 缩略图面板里的一项。ImageWidth/ImageHeight 按页面比例预先算好，
    /// 未渲染时占位灰块就是最终图形的形状——横版 PDF 不会出现「一条白带」的丑态。
    /// Source 渲染完成后要通知界面刷新，必须实现 INPC——否则图出来了也不显示。
    /// </summary>
    private sealed class ThumbItem : System.ComponentModel.INotifyPropertyChanged
    {
        private SoftwareBitmapSource? _source;

        public required int PageIndex { get; init; }
        public required string PageNumber { get; init; }
        public required double ImageWidth { get; init; }
        public required double ImageHeight { get; init; }
        public required Brush FrameBrush { get; init; }
        public required Brush LabelBrush { get; init; }

        public SoftwareBitmapSource? Source
        {
            get => _source;
            set
            {
                if (ReferenceEquals(_source, value)) return;
                _source = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Source)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        /// <summary>让 UIA / 读屏软件把这一项念成页码，而不是类名。</summary>
        public override string ToString() => PageNumber;
    }

    /// <summary>预览按钮只在 PDF 会话出现；空白笔记没有 PDF 内容可预览。</summary>
    private void SyncPdfUi()
    {
        if (ThumbButton is null) return;
        ThumbButton.Visibility = _active?.Doc is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>相邻两张卡片之间期望的横向间距（DIP）。决定一行能排几列。</summary>
    private const double ThumbCellGap = 10;

    /// <summary>网格左右最小留白（DIP）。</summary>
    private const double ThumbSidePadding = 16;

    /// <summary>
    /// 竖向滚动条要占掉的宽度（DIP）。GridView 内部的 ScrollViewer 会从可用宽度里
    /// 扣掉这一截，不预留就会少排一列——真机表现是右边空出一大块、整片缩略图看着偏左。
    /// </summary>
    private const double ThumbScrollBarReserve = 18;

    /// <summary>
    /// 让整片缩略图水平居中。
    ///
    /// ItemsWrapGrid 永远从左边开始排，一行的余量全堆在右边，所以必须自己把宽度管起来：
    ///  · 能排满一行：把可用宽度均分给每一列（ItemWidth），左右天然对称，一格不浪费；
    ///  · 一行都填不满（两三页的短文档）：格子保持原尺寸，靠左右 padding 把这一行推到中间。
    /// 两种情况的左右留白都含了滚动条的预留量，所以视觉上是严格居中的。
    /// </summary>
    private void ThumbGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        CenterThumbGrid(e.NewSize.Width);

    private void CenterThumbGrid(double width)
    {
        if (width <= 0) return;

        // 还没有项、或者面板还没创建 ItemPanel 时拿不到 ItemsWrapGrid，等下一次 SizeChanged
        if (ThumbGrid.ItemsPanelRoot is not ItemsWrapGrid wrap) return;

        var side = ThumbSidePadding + ThumbScrollBarReserve / 2;
        var avail = width - side * 2;
        if (avail < ThumbCellWidth) return;

        var cell = ThumbCellWidth + ThumbCellGap;
        var rowCols = Math.Max(1, (int)Math.Floor(avail / cell));
        var cols = _thumbs.Count > 0 ? Math.Min(rowCols, _thumbs.Count) : rowCols;

        if (cols >= rowCols)
        {
            // 满行：均分宽度，铺满可用区（卡片在各自的槽里居中，左右天然对称）
            wrap.ItemWidth = avail / cols;
            ThumbGrid.Padding = new Thickness(side, 14, side, 24);
        }
        else
        {
            // 不满行：保持理想槽宽，整行居中
            wrap.ItemWidth = cell;
            var content = cols * cell;
            var half = Math.Max(0, (avail - content) / 2);
            ThumbGrid.Padding = new Thickness(Math.Round(side + half), 14,
                                              Math.Round(side + half), 24);
        }
    }

    private void Thumb_Click(object sender, RoutedEventArgs e) => OpenThumbs();

    /// <summary>打开缩略图预览：先铺框架（页码 + 占位灰），图在划动过程中异步补。</summary>
    private void OpenThumbs()
    {
        if (_active?.Doc is not { } doc || _active.Pages.Count == 0) return;

        _thumbEpoch++;
        ReleaseThumbSources();
        _thumbs.Clear();
        _thumbPending.Clear();
        _thumbWanted.Clear();
        _thumbQueue.Clear();
        _thumbInkedSeen.Clear();
        _thumbLastChurnTicks = 0;

        var current = _pageIndex;
        for (var i = 0; i < doc.PageCount; i++)
        {
            var page = doc.Pages[i];
            var h = Math.Min(ThumbCellWidth / page.AspectRatio, ThumbImageMaxHeight);
            var isCurrent = i == current;
            _thumbs.Add(new ThumbItem
            {
                PageIndex = i,
                PageNumber = $"{i + 1}",
                ImageWidth = h * page.AspectRatio,
                ImageHeight = h,
                FrameBrush = isCurrent ? ThumbFrameCurrent : ThumbFrameNormal,
                LabelBrush = isCurrent ? ThumbLabelCurrent : ThumbLabelNormal
            });
        }

        // 面板上的笔点击走普通 XAML 命中，但页面上若还停着「禁墨迹」状态，
        // 关掉面板之后那一页就写不出字了。开面板时一并恢复。
        ApplyPagePenInput();

        ThumbGrid.ItemsSource = _thumbs;
        _thumbInkedPages = 0;
        ThumbCount.Text = $"共 {doc.PageCount} 页";
        ThumbPanel.Visibility = Visibility.Visible;

        // 页数变了，居中要按新页数重算（面板还没布局时 ActualWidth 是 0，
        // 随后的 SizeChanged 会再算一次，这里只是让第一次打开时不留空窗）
        CenterThumbGrid(ThumbGrid.ActualWidth);

        // 预览期间不允许笔落到纸面上：面板盖在 PagesHost 之上本来就能挡住指针，
        // 但两层都要处理，否则三个交互（滚动 / 关闭 / 跳转）会一起失灵：
        //  1. InkPresenter 的笔输入不经过 XAML 命中测试，会直接抢笔——必须清空 InputDeviceTypes。
        //  2. 不能设 Viewport.IsHitTestVisible=false：ThumbPanel 是 Viewport 的子元素，
        //     整体禁命中会把面板里的 GridView / 关闭按钮也一起禁掉（真机点不动）。
        //  所以只禁 PagesHost（页面画布），面板自己保持可交互。
        PagesHost.IsHitTestVisible = false;
        SyncCanvasInput();

        // 墨迹渲染在独立合成层上，层级高于所有 XAML——面板挡不住它。
        // 不隐藏画布的话，主画布那几页的笔迹会「浮」在缩略图上面，
        // 而且不跟随面板滚动，看起来就是墨迹粘在屏幕上不动。
        _active.Surface.Visibility = Visibility.Collapsed;

        // 面板刚可见时 GridView 还没布局，ScrollIntoView 会打空，
        // 延迟一帧等布局落地，再滚到当前页。
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            // 到这里 ItemPanel 一定建好了，居中按真实页数再算一次
            CenterThumbGrid(ThumbGrid.ActualWidth);

            var idx = Math.Clamp(current, 0, _thumbs.Count - 1);
            if (idx >= 0 && idx < _thumbs.Count)
                ThumbGrid.ScrollIntoView(_thumbs[idx]);
        });
    }

    private void CloseThumbs()
    {
        _thumbEpoch++;
        _thumbPending.Clear();
        _thumbWanted.Clear();
        _thumbQueue.Clear();
        ReleaseThumbSources();
        ThumbGrid.ItemsSource = null;
        ThumbPanel.Visibility = Visibility.Collapsed;
        SyncCanvasInput();

        // 恢复画布（含墨迹合成层）。只恢复当前会话的：切标签时
        // ActivateAsync 会在 CloseThumbs 之后统一重设各 Surface 的可见性。
        if (_active is not null) _active.Surface.Visibility = Visibility.Visible;
    }

    /// <summary>断开列表项与原生位图的引用，并释放缓存里的 SoftwareBitmapSource。</summary>
    private void ReleaseThumbSources()
    {
        foreach (var item in _thumbs) item.Source = null;

        foreach (var source in _thumbCache.Values)
        {
            try { source.Dispose(); } catch { }
        }
        _thumbCache.Clear();
        _thumbCacheOrder.Clear();
    }

    private void ThumbClose_Click(object sender, RoutedEventArgs e) => CloseThumbs();

    /// <summary>点一张缩略图：跳过去，同时收起预览。</summary>
    private void ThumbGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ThumbItem item) return;
        CloseThumbs();
        ScrollToPage(item.PageIndex);
    }

    /// <summary>
    /// 虚拟化滚到哪一页，就给哪一页排队；真正的渲染交给 <see cref="PumpThumbsAsync"/> 串行做。
    ///
    /// 这里刻意保持同步、不用 async void：高频划动时，每个划过/回收的容器都会触发本事件，
    /// 旧做法每次都起一个 async 任务各自等闸门再改图，几十上百个任务叠在一起既卡 UI，
    /// 也容易在高频换图时触发合成层原生 fail-fast（0xC000027B，日志里什么都留不下）。
    /// </summary>
    private void ThumbGrid_ContainerContentChanging(
        Microsoft.UI.Xaml.Controls.ListViewBase sender,
        Microsoft.UI.Xaml.Controls.ContainerContentChangingEventArgs args)
    {
        _thumbLastChurnTicks = Environment.TickCount64;

        if (args.Item is not ThumbItem item) return;

        // 容器被回收：这一页已经不在视口里了，排队中的渲染会跳过它
        if (args.InRecycleQueue)
        {
            _thumbWanted.Remove(item.PageIndex);
            return;
        }

        if (item.Source is not null) return;
        _thumbWanted.Add(item.PageIndex);

        // 缓存命中：同步贴图，不用再渲
        if (_thumbCache.TryGetValue(item.PageIndex, out var cached))
        {
            item.Source = cached;
            return;
        }

        if (_thumbPending.Add(item.PageIndex))
            _thumbQueue.Enqueue(item.PageIndex);
        EnsureThumbPump();
    }

    private void EnsureThumbPump()
    {
        if (_thumbPumpRunning) return;
        if (ThumbPanel.Visibility != Visibility.Visible || _thumbQueue.Count == 0) return;
        _thumbPumpRunning = true;
        _ = PumpThumbsAsync();
    }

    /// <summary>
    /// 串行渲染泵：等划动停手 → 取一个仍“被要着”的页 → 抽批注 → 后台渲染 → 回 UI 贴图。
    /// 全链路不逃异常（不往 async void 漏），面板关闭 / 重开靠 _thumbEpoch 作废旧活。
    /// </summary>
    private async Task PumpThumbsAsync()
    {
        try
        {
            while (true)
            {
                if (ThumbPanel.Visibility != Visibility.Visible || _thumbQueue.Count == 0)
                {
                    _thumbPumpRunning = false;
                    return;
                }

                // 还在快速划动：等手停（容器不再接连变化）再出图
                if (Environment.TickCount64 - _thumbLastChurnTicks < ThumbSettleMs)
                {
                    await Task.Delay(35);
                    continue;
                }

                var index = _thumbQueue.Dequeue();
                _thumbPending.Remove(index);
                if (index < 0 || index >= _thumbs.Count) continue;

                var item = _thumbs[index];
                if (item.Source is not null) continue;
                if (!_thumbWanted.Contains(index)) continue;   // 已经滚出视口，不渲
                if (_thumbCache.TryGetValue(index, out var hit))
                {
                    item.Source = hit;
                    continue;
                }

                var epoch = _thumbEpoch;
                var doc = _active?.Doc;
                if (doc is null) continue;

                SoftwareBitmap? bitmap = null;
                PageInkData? ink = null;
                try
                {
                    // 批注先在 UI 线程抽成纯数据——InkStroke 是 WinRT 对象，不能拿到后台线程去碰
                    ink = await CollectPageInkAsync(index);
                    if (epoch != _thumbEpoch || ThumbPanel.Visibility != Visibility.Visible) continue;
                    if (!_thumbWanted.Contains(index)) continue;   // 抽批注期间滚走了

                    bitmap = await Task.Run(() => doc.RenderPage(index, ThumbRenderWidth, ink));
                }
                catch (Exception ex)
                {
                    bitmap?.Dispose();
                    InkProbe.Log($"THUMB render fail idx={index}: {ex.GetType().Name} {ex.Message}");
                    continue;                                       // 单页失败留占位灰，不影响其他页
                }

                if (bitmap is null) continue;

                SoftwareBitmapSource? source = null;
                try
                {
                    if (epoch != _thumbEpoch || ThumbPanel.Visibility != Visibility.Visible) continue;

                    source = new SoftwareBitmapSource();
                    await source.SetBitmapAsync(bitmap);
                }
                catch (Exception ex)
                {
                    InkProbe.Log($"THUMB set fail idx={index}: {ex.GetType().Name} {ex.Message}");
                    try { source?.Dispose(); } catch { }
                    source = null;
                }
                finally
                {
                    bitmap.Dispose();
                }

                if (source is null) continue;

                if (epoch != _thumbEpoch || ThumbPanel.Visibility != Visibility.Visible)
                {
                    try { source.Dispose(); } catch { }
                    continue;
                }

                // 有批注的页在缩略图里一眼能看出写了字：右上角给个总数
                if (ink is { Strokes.Count: > 0 } && _thumbInkedSeen.Add(index))
                {
                    _thumbInkedPages++;
                    ThumbCount.Text = $"共 {_thumbs.Count} 页 · 批注 {_thumbInkedPages} 页";
                }

                while (_thumbCacheOrder.Count > 0 && _thumbCache.Count >= ThumbCacheLimit)
                {
                    var oldest = _thumbCacheOrder[0];
                    _thumbCacheOrder.RemoveAt(0);
                    _thumbCache.Remove(oldest);
                }

                _thumbCache[index] = source;
                _thumbCacheOrder.Add(index);

                // 还看得见才贴上去；滚走了就留在缓存里，回来时 ContainerContentChanging 直接命中
                if (_thumbWanted.Contains(index))
                    item.Source = source;
            }
        }
        catch (Exception ex)
        {
            // 泵自己出错也别把队列卡死：复位标记，下一次容器变化会重新起泵
            InkProbe.Log($"THUMB pump fail: {ex.GetType().Name} {ex.Message}");
            _thumbPumpRunning = false;
        }
    }

    /// <summary>缩略图抽稀步长（DIP）。240px 宽的图上 0.7 DIP 已经远小于一个像素。</summary>
    private const double ThumbInkStep = 0.7;

    /// <summary>本次预览里已叠加批注的页数（显示在面板右上角）。</summary>
    private int _thumbInkedPages;

    /// <summary>
    /// 取某一页的批注（缩略图上要能看到写了什么）；这页没写过字返回 null。
    ///
    /// 两个来源：
    ///  1. 墨迹层已建好且装过存档 → 直接读实时容器，内容最全。
    ///  2. 墨迹层还没建（这页从没滚到过）→ 用 PageInk 里的 ISF 备份解到离线容器读。
    ///     绝不能为了缩略图给每页造一个 InkCanvas：几百页的 PDF 会卡死好几秒。
    /// </summary>
    private async Task<PageInkData?> CollectPageInkAsync(int index)
    {
        if (_active is not { } session || session.Doc is not { } doc) return null;
        if (index < 0 || index >= session.Pages.Count || index >= doc.PageCount) return null;

        var page = session.Pages[index];
        var (w, h) = ComputeDisplaySize(doc.Pages[index]);

        // 美化后的文字：页面建过就用实时的（美化刚做完、还没存盘时以它为准），
        // 没建过就从存档里那份读——两种来源都要，否则美化过的页在缩略图上是空白
        var texts = page.Texts.Count > 0
            ? page.Texts
            : index < session.PageTexts.Count ? session.PageTexts[index] : null;

        // 图片同理：页面上的实时数据优先，没建过页就从存档那份读
        var images = page.Images.Count > 0
            ? page.Images
            : index < session.PageImages.Count ? session.PageImages[index] : null;

        // 多图层：实时容器已建好的层直接读，还没建的层从 PageLayers 里解 ISF。
        // 隐藏层跳过（隐藏就不出现在缩略图）。
        var anyLayerLoaded = page.Layers.Any(l => l.InkLoaded && l.Container is not null);

        if (anyLayerLoaded)
        {
            var data = new PageInkData { DisplayWidth = w, DisplayHeight = h };
            CollectVisibleLayerStrokes(page, data, ThumbInkStep);
            foreach (var img in images ?? []) if (!string.IsNullOrEmpty(img.NoteId)) data.Images.Add(ImageData.From(img));
            foreach (var t in texts ?? []) data.Texts.Add(TextData.From(t));
            return data;
        }

        // 这一页从没建过墨迹层：从 PageLayers 的 ISF 离线解码，逐层合并（跳过隐藏层）
        var merged = await CollectStoredLayerStrokesAsync(session, index);

        if (merged is null)
            return texts is { Count: > 0 } || images is { Count: > 0 }
                ? BuildPageInk([], w, h, texts, images)
                : null;

        return BuildPageInk(merged, w, h, texts, images);
    }

    /// <summary>
    /// 从 PageLayers 的 ISF 离线解码出一页所有可见层的笔画（合并）。没任何可见层内容时返回 null。
    /// </summary>
    private static async Task<List<Windows.UI.Input.Inking.InkStroke>?> CollectStoredLayerStrokesAsync(
        EditorSession session, int index)
    {
        if (index >= session.PageLayers.Count) return null;

        var layers = session.PageLayers[index];
        var any = false;
        var result = new List<Windows.UI.Input.Inking.InkStroke>();

        // 每次调用用独立的临时容器：不共享可变 WinRT 容器，避免两次解码交错 Clear/Load
        // 把两页批注串在一起（绝不为了读一页批注去给每页建 InkCanvas）。
        var decoder = new Windows.UI.Input.Inking.InkStrokeContainer();

        foreach (var stored in layers)
        {
            if (!stored.Visible) continue;
            if (stored.Ink is not { Length: > 0 }) continue;

            any = true;
            await InkSerializer.LoadAsync(decoder, stored.Ink);
            result.AddRange(decoder.GetStrokes());
            decoder.Clear();
        }

        return any ? result : null;
    }

    private static PageInkData BuildPageInk(
        IReadOnlyList<Windows.UI.Input.Inking.InkStroke> strokes, double w, double h,
        IReadOnlyList<TextObject>? texts = null,
        IReadOnlyList<ImageObject>? images = null)
    {
        var data = new PageInkData { DisplayWidth = w, DisplayHeight = h };

        foreach (var stroke in strokes)
        {
            if (ToStrokeData(stroke, ThumbInkStep) is { } strokeData) data.Strokes.Add(strokeData);
        }

        // 图片是纸面上的一层内容，缩略图里没有它就等于没插过
        if (images is not null)
            foreach (var img in images)
                if (!string.IsNullOrEmpty(img.NoteId)) data.Images.Add(ImageData.From(img));

        // 美化替换掉的那几行已经没有笔迹了，不带上文字的话缩略图上整行凭空消失
        if (texts is not null)
            foreach (var t in texts) data.Texts.Add(TextData.From(t));

        return data;
    }

    /// <summary>
    /// 自检（命令行 --image-probe=图片路径）：
    /// 插入 → 旋转 30° → 拖角放大 → 存盘回读 → 导出 PDF。
    ///
    /// 为什么每一环都要打日志：图片是「模型 + 元素 + 文件」三份状态，
    /// 屏幕上看得到不代表存得下、存得下不代表导得出，只能每一步都落一份证据。
    /// </summary>
    public async Task ImageProbeForTestAsync(string imagePath)
    {
        InkProbe.Log($"IMG-PROBE start src={imagePath} exists={File.Exists(imagePath)}");

        // 自检不碰用户的笔记：新建一本临时笔记，跑完删掉。
        // 图片那条路会写 fnote、写 images 目录、还会改 index，直接在真笔记上试不合适。
        var entry = NoteLibrary.Current.CreateNote(title: "图片自检-临时", paper: PaperKind.Grid);
        await OpenEntryAsync(entry);

        if (_active is not { } session)
        {
            InkProbe.Log("IMG-PROBE open failed");
            NoteLibrary.Current.DeleteForever(entry);
            return;
        }

        await Task.Delay(700);

        await InsertImageAsync(imagePath);

        var page = PageOf(_pageIndex) ?? (session.Pages.Count > 0 ? session.Pages[0] : null);
        if (page is null || _selImage is null)
        {
            InkProbe.Log($"IMG-PROBE insert failed sel={_selImage is not null} page={page?.Index}");
            return;
        }

        var image = _selImage;

        InkProbe.Log(
            $"IMG-PROBE insert ok tool={_tool} page={page.Index} n={page.Images.Count} " +
            $"file={image.File} fileExists={File.Exists(image.FullPath)} " +
            $"geom=x{image.X:0.##} y{image.Y:0.##} w{image.W:0.##} h{image.H:0.##} a{image.Angle:0.##} " +
            $"natural={image.NaturalW}x{image.NaturalH}");

        // 裁剪：裁掉左上 1/4 起、保留中间一半，验证新文件 / 几何重算 / 撤销恢复文件 / 重做
        if (image.NaturalW > 3 && image.NaturalH > 3)
        {
            var nw = image.NaturalW;
            var nh = image.NaturalH;
            var cropX = nw / 4;
            var cropY = nh / 4;
            var cropW = Math.Max(1, nw / 2);
            var cropH = Math.Max(1, nh / 2);
            var fileBefore = image.File;
            var wBefore = image.W;
            var hBefore = image.H;
            var xBefore = image.X;
            var yBefore = image.Y;

            var cropOk = await ApplyImageCropAsync(session, page, image, cropX, cropY, cropW, cropH, nw, nh);
            InkProbe.Log(
                $"IMG-PROBE crop ok={cropOk} fileChanged={image.File != fileBefore} " +
                $"fileExists={File.Exists(image.FullPath)} natural={image.NaturalW}x{image.NaturalH} " +
                $"w={wBefore:0.##}->{image.W:0.##} h={hBefore:0.##}->{image.H:0.##} " +
                $"x={xBefore:0.##}->{image.X:0.##} y={yBefore:0.##}->{image.Y:0.##} undo={UndoStack.Count}");

            Undo();
            InkProbe.Log(
                $"IMG-PROBE crop-undo fileRestored={image.File == fileBefore} " +
                $"natural={image.NaturalW}x{image.NaturalH} " +
                $"w={image.W:0.##} h={image.H:0.##} x={image.X:0.##} y={image.Y:0.##}");
            Redo();
            InkProbe.Log(
                $"IMG-PROBE crop-redo fileBack={image.File != fileBefore} " +
                $"natural={image.NaturalW}x{image.NaturalH} " +
                $"w={image.W:0.##} h={image.H:0.##} x={image.X:0.##} y={image.Y:0.##}");
        }

        // 裁剪弹窗本身：能打开、能确认（默认整张 = 原尺寸矩形），别只测了后台裁剪
        {
            var dialogTask = ImageCropDialog.ShowAsync(
                Root.XamlRoot, image.FullPath, image.NaturalW, image.NaturalH);
            await Task.Delay(500);
            var opened = FocusDialog.OpenCount > 0;
            FocusDialog.Top?.ClickForTest(ContentDialogButton.Primary);
            var picked = await dialogTask;
            InkProbe.Log(
                $"IMG-PROBE crop-dialog opened={opened} " +
                (picked is { } pr
                    ? $"rect={pr.X},{pr.Y} {pr.W}x{pr.H} matches={pr.X == 0 && pr.Y == 0 && pr.W == image.NaturalW && pr.H == image.NaturalH}"
                    : "rect=null"));
        }

        // 元素真的挂上去了吗（不是只改了模型）
        var nodeOk = page.ImageNodes.TryGetValue(image, out var node);
        InkProbe.Log($"IMG-PROBE node present={nodeOk} " +
                     $"W={node?.Width:0.##} H={node?.Height:0.##} " +
                     $"left={Canvas.GetLeft(node ?? new Grid()):0.##} " +
                     $"angle={(node?.RenderTransform as RotateTransform)?.Angle:0.##} " +
                     $"overlay={page.ImageEditLayer?.Children.Count} vis={page.ImageEditLayer?.Visibility}");

        // 缩放：走真实手势路径（按下右下角手柄 → 拖出去 → 抬手），
        // 这样才覆盖「拖动 → 记撤销 → 标脏 → 落盘」整条链，
        // 直接改模型再 UpdateImageElement 是验证不了保存的。
        var seCorner = image.Corner(2);
        BeginImageDrag(page, image, ImageGrip.SE, seCorner, 9001);
        ImagePointerMove(ToViewPoint(page, new Point(seCorner.X + 140, seCorner.Y + 90)));
        ImagePointerUp(9001);

        InkProbe.Log(
            $"IMG-PROBE resize a={image.Angle:0.##} w={image.W:0.##} h={image.H:0.##} " +
            $"ratio={(image.H > 0 ? image.W / image.H : 0):0.###} x={image.X:0.##} y={image.Y:0.##} " +
            $"undo={UndoStack.Count}");

        // 旋转：按下顶部手柄 → 拖到右上 45° → 抬手
        var topMid = new Point((image.Corner(0).X + image.Corner(1).X) / 2,
                               (image.Corner(0).Y + image.Corner(1).Y) / 2);
        var (ux, uy) = ImageObject.Rotate(0, -1, image.Angle);
        var knob = new Point(topMid.X + ux * 40, topMid.Y + uy * 40);

        BeginImageDrag(page, image, ImageGrip.Rotate, knob, 9002);
        ImagePointerMove(ToViewPoint(page, new Point(image.X + 200, image.Y - 200)));
        ImagePointerUp(9002);

        InkProbe.Log(
            $"IMG-PROBE rotate a={image.Angle:0.##} w={image.W:0.##} h={image.H:0.##} " +
            $"x={image.X:0.##} y={image.Y:0.##} undo={UndoStack.Count} " +
            $"overlay={page.ImageEditLayer?.Children.Count} " +
            $"knobAngle={(page.ImageNodes.TryGetValue(image, out var n2) ? (n2.RenderTransform as RotateTransform)?.Angle : null):0.##}");

        // 撤销 / 重做一次（旋转这一步），验证几何快照能原样回放
        Undo();
        InkProbe.Log($"IMG-PROBE undo a={image.Angle:0.##} w={image.W:0.##} inPage={page.Images.Contains(image)}");
        Redo();
        InkProbe.Log($"IMG-PROBE redo a={image.Angle:0.##} w={image.W:0.##} inPage={page.Images.Contains(image)}");

        // 存盘 → 回读
        await SaveActiveAsync();

        var reloaded = NoteStore.Load(session.Entry.Id);
        var pageImages = reloaded is not null && page.Index < reloaded.Images.Count
            ? reloaded.Images[page.Index]
            : [];

        var first = pageImages.FirstOrDefault();
        InkProbe.Log($"IMG-PROBE save ok pages={reloaded?.Count} imgOnPage={pageImages.Count} " +
                     (first is null
                        ? "readback=null"
                        : $"readback=file:{first.File} x{first.X:0.##} y{first.Y:0.##} " +
                          $"w{first.W:0.##} h{first.H:0.##} a{first.Angle:0.##}"));

        // 导出 PDF：图片有没有真的画进纸上（文件大小与页码能说明它没崩）
        var outDir = System.IO.Path.GetDirectoryName(imagePath) ?? System.IO.Path.GetTempPath();
        var outPath = System.IO.Path.Combine(outDir, "image-probe.pdf");
        await ExportToAsync(outPath);

        var size = File.Exists(outPath) ? new FileInfo(outPath).Length : 0;
        InkProbe.Log($"IMG-PROBE export path={outPath} bytes={size} pages={session.Pages.Count}");

        // 关掉再打开：确认图片是「存下来的」而不是内存里那一个对象还在
        await CloseSessionAsync(session);
        await OpenEntryAsync(entry);
        await Task.Delay(500);

        var reopened = PageOf(0);
        var back = reopened?.Images.FirstOrDefault();
        InkProbe.Log($"IMG-PROBE reopen page0 n={reopened?.Images.Count} " +
                     (back is null
                        ? "restored=null"
                        : $"restored=file:{back.File} x{back.X:0.##} y{back.Y:0.##} " +
                          $"w{back.W:0.##} h{back.H:0.##} a{back.Angle:0.##} " +
                          $"node={reopened!.ImageNodes.ContainsKey(back)} " +
                          $"fileExists={File.Exists(back.FullPath)}"));

        // ---- 0.9.12 自检：选中后再点弹删除按钮、套索能圈中图片 ----
        // 走的是真实指针路径（ImagePointerDown / SelectInLasso），
        // 不是直接改模型：这样才能证明「点得到、删得掉、撤得回」。
        if (reopened is not null && back is not null)
        {
            var center = new Point(back.X, back.Y);
            var viewCenter = ToViewPoint(reopened, center);

            ImagePointerDown(viewCenter, 9101);     // 第一次：只选中
            ImagePointerUp(9101);
            var firstShown = _imgDeleteShown;

            ImagePointerDown(viewCenter, 9102);     // 第二次：浮出删除按钮
            ImagePointerUp(9102);
            var secondShown = _imgDeleteShown;
            var btnAt = _imgDeleteCenter;

            InkProbe.Log($"IMG-PROBE delete-btn first={firstShown} second={secondShown} " +
                         $"center={btnAt.X:F0},{btnAt.Y:F0} vis={_imgDeleteButton?.Visibility} " +
                         $"tool={_tool}");

            ImagePointerDown(ToViewPoint(reopened, btnAt), 9103);   // 第三次：点按钮删图
            InkProbe.Log($"IMG-PROBE after-delete n={reopened.Images.Count} " +
                         $"sel={_selImage is not null} undo={UndoStack.Count}");

            Undo();                                  // 撤回来，再验套索
            InkProbe.Log($"IMG-PROBE undo-delete n={reopened.Images.Count}");

            var restored = reopened.Images.LastOrDefault();
            if (restored is not null)
            {
                const double pad = 30;
                double l = double.MaxValue, t = double.MaxValue;
                double r = double.MinValue, b = double.MinValue;
                for (var ci = 0; ci < 4; ci++)
                {
                    var c = restored.Corner(ci);
                    l = Math.Min(l, c.X);
                    t = Math.Min(t, c.Y);
                    r = Math.Max(r, c.X);
                    b = Math.Max(b, c.Y);
                }
                l -= pad; t -= pad; r += pad; b += pad;

                _lassoPoints.Clear();
                _lassoPoints.Add(new Point(l, t));
                _lassoPoints.Add(new Point(r, t));
                _lassoPoints.Add(new Point(r, b));
                _lassoPoints.Add(new Point(l, b));
                _lassoPoints.Add(new Point(l, t));

                SelectInLasso(reopened);
                InkProbe.Log($"IMG-PROBE lasso images={_lassoImages.Count} " +
                             $"strokes={_lassoStrokes.Count} box={_lassoBox is not null} " +
                             $"delBtn={_lassoDeleteButton is not null} " +
                             $"rotHandle={_lassoRotateHandle is not null} " +
                             $"scaleHandle={_lassoScaleHandle is not null}");

                if (_lassoImages.Count == 1 && _lassoBox is not null)
                {
                    var lassoImage = _lassoImages[0];
                    var angle0 = lassoImage.Angle;
                    var width0 = lassoImage.W;

                    var bcx = _lassoBoxL + _lassoBox.Width / 2;
                    var bcy = _lassoBoxT + _lassoBox.Height / 2;
                    BeginLassoRotate(new Point(bcx, bcy - 100));
                    _lassoRotateAngle = Math.PI / 6;
                    ApplyLassoRotate(reopened);
                    var angle1 = lassoImage.Angle;

                    BeginLassoScale(new Point(_lassoBoxL + _lassoBox.Width,
                                              _lassoBoxT + _lassoBox.Height));
                    _lassoScale = 0.5;
                    ApplyLassoScale(reopened);
                    var width1 = lassoImage.W;

                    InkProbe.Log($"IMG-PROBE lasso-rotate angle={angle0:0.#}->{angle1:0.#} "
                                 + $"lasso-scale w={width0:0.#}->{width1:0.#}");
                }
                ClearLasso();
            }
        }

        // ---- PDF 笔记上的图片：缩略图 / 页面预览走的是 SkiaSharp 重画那条路，
        // 和导出用的 PDFsharp 完全是两套代码，得单独验一次。
        if (File.Exists(outPath))
        {
            await ImportPdfAsync(outPath);

            if (_active is { Doc: not null } pdfSession)
            {
                await Task.Delay(500);
                await InsertImageAsync(imagePath);

                var thumb = await CollectPageInkAsync(0);
                var thumbPng = System.IO.Path.Combine(outDir, "thumb-p0.png");

                if (thumb is not null)
                    pdfSession.Doc!.RenderPageToPng(0, 480, thumb, thumbPng);

                InkProbe.Log(
                    $"IMG-PROBE pdf-thumb strokes={thumb?.Strokes.Count ?? -1} " +
                    $"imgs={thumb?.Images.Count ?? -1} png={File.Exists(thumbPng)} " +
                    $"bytes={(File.Exists(thumbPng) ? new FileInfo(thumbPng).Length : 0)}");

                await CloseSessionAsync(pdfSession);
                NoteLibrary.Current.DeleteForever(pdfSession.Entry);
                RefreshLibraryUi();
            }
        }

        // 清理：临时笔记连同它的图片目录一起删掉
        if (_active is { } closing) await CloseSessionAsync(closing);
        NoteLibrary.Current.DeleteForever(entry);
        RefreshLibraryUi();

        InkProbe.Log($"IMG-PROBE cleanup imagesDirLeft=" +
                     $"{Directory.Exists(ImageLibrary.DirFor(entry.Id))}");
        InkProbe.Log("IMG-PROBE done");
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new FocusDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "好",
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);
        await dialog.ShowAsync();
    }
}
