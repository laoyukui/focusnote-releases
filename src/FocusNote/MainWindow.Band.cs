using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace FocusNote;

/// <summary>
/// 空白书写区（0.9.46）：「有些题目要写计算过程，可原卷面没地方落笔」。
///
/// <para><b>怎么做的：</b>在页面某个高度处插进一段纯白纸，下面的印刷内容和笔迹
/// 整体往下推，纸本身变长。插多次就多段；导出 PDF 时按「变长后的纸」输出原页，
/// 印刷内容是矢量分段贴上去的（见 <see cref="PdfExporter"/>），不是截图。</para>
///
/// <para><b>为什么空白带记「原始坐标」：</b>同一条带插在 (At) 之后，页面坐标会整体
/// 下移；再插一条在上面，老那条的页面坐标就变了。如果记页面坐标，每插一次都得
/// 重算全页所有数据。记原始坐标 + 双向映射（<see cref="PageBand.ToPageY"/> /
/// <see cref="PageBand.ToBaseY"/>）之后，插入只是「把内容按映射挪一次」，其余全是纯布局。</para>
///
/// <para><b>为什么背景要切段：</b>PDF 底图是一整张位图。纸变长之后如果继续
/// <c>Stretch=Fill</c> 铺满，印刷内容会被纵向拉伸。所以把同一张位图按插入点切成
/// n+1 段，每段用 <c>Clip</c> 裁出来摆在各自的 Y 上——没有重新渲染，也不额外占显存。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>一次「加空白」默认插入的高度（DIP）。约等于 A4 页面的三分之一。</summary>
    private const double BandDefaultHeight = 320;

    /// <summary>那条线 + 高度胶囊的定位盒子高度（线摆在正中）。</summary>
    private const double BandOverlayHeight = 96;

    /// <summary>一段空白最小 / 最大高度，以及单页累计上限。太小点不到、太大滚不到底。</summary>
    private const double BandMinHeight = 60;
    private const double BandMaxHeight = 2000;
    private const double BandMaxTotal = 4000;

    /// <summary>这次「加空白」走到哪一步了。</summary>
    private enum BandMode
    {
        /// <summary>没在操作。</summary>
        None,

        /// <summary>等用户在纸面上画一条线，定插入位置。</summary>
        Draw,

        /// <summary>已经插好了，等用户拖那条线把空白撑到想要的高度。</summary>
        Adjust
    }

    /// <summary>
    /// 当前状态。<see cref="BandMode.None"/> 之外都算「画布正在被这个功能接管」——
    /// <see cref="SyncCanvasInput"/> 据此临时摘掉笔输入，否则这一下会写出一笔。
    /// </summary>
    private BandMode _bandMode;

    /// <summary>这次操作落在哪一页上。</summary>
    private PageView? _bandPage;

    /// <summary>画线 / 拖高度期间抓住的那根指针。</summary>
    private uint _bandPointerId;

    // ---- 画线阶段 ----

    private bool _bandDrawing;

    /// <summary>那条线现在在什么高度（内容坐标，含 <see cref="PageView.Top"/>）。</summary>
    private double _bandDrawY;

    // ---- 拖高度阶段 ----

    /// <summary>
    /// 正在调的那条空白带在 <see cref="PageView.Bands"/> 里的**下标**（列表始终按 At 排序）。
    ///
    /// 不能拿 At 去找：同一位置连插两条时 At 完全一样，按 At 找会命中上一条，
    /// 表现为「拖半天，动的是另一个空白」。布局每次重算都会换对象，但顺序不变，
    /// 所以下标是稳的。
    /// </summary>
    private int _bandIndex = -1;

    /// <summary>这条带的原始坐标，只用于日志。</summary>
    private double _bandAt;

    private bool _bandDragging;
    private double _bandDragFromH;
    private double _bandDragFromY;
    private double _bandDragLastY;

    /// <summary>拖动过程中一共重建过几笔（>0 说明撤销栈里的旧笔迹步骤已失效）。</summary>
    private int _bandDragShifted;

    /// <summary>按下那一刻的带子快照，抬手时拿它和现状做成一步撤销。</summary>
    private List<PageBand>? _bandDragBands;

    /// <summary>上一次真正套用布局的时刻与耗时，用来做自适应节流。</summary>
    private long _bandApplyTick;
    private double _bandApplyCost = 8;

    // ---- 覆盖层（线 / 胶囊 / 提示条），都挂在 Viewport 上，不吃指针 ----

    private Grid? _bandHost;
    private Rectangle? _bandLine;
    private Border? _bandChip;
    private TextBlock? _bandChipText;
    private Border? _bandHint;
    private bool _bandTicking;

    // ==================== 底图分段 ====================

    /// <summary>
    /// 按当前换行带把底图切成 n+1 段摆好。
    ///
    /// 每段都是「整页位图 + 裁剪框」：图片本身高度永远是 BaseH、位置在
    /// <c>-段起点</c>，裁剪框取它自己坐标系里的 [段起点, 段起点+段高]。
    /// 这样不管切几段，用的都是同一张 SoftwareBitmapSource，显存不变。
    /// </summary>
    private void BuildBackdrop(PageView page)
    {
        foreach (var slice in page.BackSlices) page.BackDrop.Children.Remove(slice);
        page.BackSlices.Clear();

        var w = page.W;
        var baseH = page.BaseH;
        if (w <= 0 || baseH <= 0) return;

        // 段 = (原始坐标起点, 可见高度)。空白带所在的那一段就是「没有底图的那一段」
        var pieces = new List<(double At, double H)>();
        var at = 0.0;

        foreach (var band in page.Bands)
        {
            var stop = Math.Clamp(band.At, at, baseH);
            if (stop > at) pieces.Add((at, stop - at));
            at = stop;
        }

        if (baseH > at) pieces.Add((at, baseH - at));
        if (pieces.Count == 0) pieces.Add((0, baseH));

        for (var i = 0; i < pieces.Count; i++)
        {
            var (sliceAt, sliceH) = pieces[i];

            // 这一段在**页面**坐标里的上沿（中间隔着空白带，所以不等于 sliceAt）
            var pageTop = PageBand.ToPageY(page.Bands, sliceAt);

            // 第 0 段就是 page.Background（不动它，Source 不用重新赋值）
            var image = i == 0 ? page.Background : new Image
            {
                Width = w,
                Height = baseH,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                Source = page.Background.Source
            };

            image.Width = w;
            image.Height = baseH;
            Canvas.SetLeft(image, 0);

            // 整张位图往上挪「段起点」，于是位图的第 sliceAt 行正好落在页面 pageTop 处
            Canvas.SetTop(image, pageTop - sliceAt);

            // 裁剪框在元素自己的坐标系里（元素已经从 pageTop-sliceAt 开始），
            // 所以裁剪起点要补回 sliceAt
            image.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, sliceAt, w, Math.Max(0, sliceH))
            };

            if (i > 0)
            {
                page.BackDrop.Children.Add(image);
                page.BackSlices.Add(image);
            }
        }
    }

    /// <summary>给这一页的底图（含所有分段）换一张源图。远处回收、低清垫图、高清替换都走这里。</summary>
    private void SetPageBitmap(PageView page, SoftwareBitmapSource? source)
    {
        // 0.9.76：**同一个源就别再赋一遍**。
        //
        // 缩放停手后 RebuildPaperForZoomAsync 会把每一页的底图重设一次。倍率没跨档时
        // 拿到的还是缓存里那一个 SoftwareBitmapSource，赋值前后完全一样 —— 但
        // Image.Source 写一次就要走合成层（重新建纹理引用、让这一层失效）。
        // 4 页 × 每页还带分段，一轮下来是一串无意义的合成层操作；
        // 0.9.76 的复现日志正好停在这种「重复赋同一个源」的那一轮之后，
        // Microsoft.UI.Xaml.dll / 0xC000027B，进程直接没。
        if (!ReferenceEquals(page.Background.Source, source))
            page.Background.Source = source;

        foreach (var slice in page.BackSlices)
            if (!ReferenceEquals(slice.Source, source))
                slice.Source = source;
    }

    /// <summary>
    /// 页面尺寸变了之后，把所有「按页尺寸建出来的画布」一起改成新尺寸。
    /// 漏掉哪一个，那一层在插入的空白区里就是被裁掉的（写不出字 / 看不见图）。
    /// </summary>
    private void ResizePageSurfaces(PageView page)
    {
        var w = page.W;
        var h = page.H;

        page.Frame.Width = w;
        page.Frame.Height = h;
        page.Shadow.Width = w;
        page.Shadow.Height = h;
        page.BackDrop.Width = w;
        page.BackDrop.Height = h;

        void Fit(FrameworkElement? element)
        {
            if (element is null) return;
            element.Width = w;
            element.Height = h;
        }

        foreach (var layer in page.Layers) Fit(layer.Ink);

        Fit(page.LaserInk);
        Fit(page.LaserGlowLayer);
        Fit(page.Lasso);
        Fit(page.TextLayer);
        Fit(page.ImageLayer);
        Fit(page.TapeLayer);
        Fit(page.ImageEditLayer);
        Fit(page.SnapLayer);
    }

    // ==================== 插入 / 移除 ====================

    /// <summary>
    /// 在页面坐标 <paramref name="pageY"/> 处插一段空白，高度 <paramref name="height"/>。
    /// </summary>
    /// <param name="keepScroll">
    /// 插入后**不要**补滚动。用户自己画线插入时必须传 true —— 那条线就在他眼皮底下，
    /// 再「补偿」一下会把纸推走，看起来像是页面自己乱跳。
    /// </param>
    /// <returns>新带子在 <see cref="PageView.Bands"/> 里的下标；没插成功返回 -1。</returns>
    private async Task<int> InsertBandAsync(EditorSession session, PageView page, double pageY,
                                            double height, bool keepScroll = false)
    {
        if (!await EnsureCanEditAsync("加空白书写区")) return -1;

        height = Math.Clamp(height, BandMinHeight, BandMaxHeight);
        if (PageBand.Total(page.Bands) + height > BandMaxTotal) return -1;

        // 图层墨迹可能还没装进容器（只建了活动层）。不装满的话，
        // 下面的平移只挪得动活动层，其它层的字会留在原处和空白带错位。
        await EnsurePageInkAsync(session, page);

        ClearLasso();
        HideSnapHandles();

        pageY = Math.Clamp(pageY, 0, page.H);

        var before = page.Bands.Select(b => b.Clone()).ToList();
        var after = before.Select(b => b.Clone()).ToList();

        var at = PageBand.ToBaseY(before, pageY);
        after.Add(new PageBand { At = at, H = height });
        after = PageBand.Sorted(after);

        // 排序是稳定的，刚加的那条一定排在「同 At 那批」的最后
        var index = -1;
        for (var i = after.Count - 1; i >= 0; i--)
        {
            if (Math.Abs(after[i].At - at) < 0.5 && Math.Abs(after[i].H - height) < 0.5)
            {
                index = i;
                break;
            }
        }

        // 插入点在视口上方时，下面的内容会整体下沉、视野里少了「刚刚在看的那一段」。
        // 跟着补一段滚动，纸面上的内容才不会跳。
        var absoluteY = page.Top + pageY;

        var shifted = ApplyBandLayout(page, before, after);
        PushBandUndo(page, before, after, purgeStrokeSteps: shifted > 0);

        InkProbe.Log($"BAND insert p{page.Index} at={pageY:F0} h={height:F0} "
                     + $"pageH={page.H:F0} bands={page.Bands.Count}");

        LayoutPages(session);
        if (!keepScroll && absoluteY < _scrollY) SetScroll(_scrollY + height);

        MarkDirty(page.Index);
        _ = EnsurePageBitmapsAsync();

        return index;
    }

    /// <summary>移除本页所有空白，内容整体收回去。</summary>
    private async Task RemoveBandsAsync(EditorSession session, PageView page)
    {
        if (page.Bands.Count == 0) return;
        if (!await EnsureCanEditAsync("移除空白")) return;

        await EnsurePageInkAsync(session, page);
        ClearLasso();
        HideSnapHandles();

        var before = page.Bands.Select(b => b.Clone()).ToList();
        var after = new List<PageBand>();

        var shifted = ApplyBandLayout(page, before, after);
        PushBandUndo(page, before, after, purgeStrokeSteps: shifted > 0);

        InkProbe.Log($"BAND remove p{page.Index} pageH={page.H:F0}");

        LayoutPages(session);
        MarkDirty(page.Index);
        _ = EnsurePageBitmapsAsync();
    }

    /// <summary>
    /// 把页面从 <paramref name="before"/> 这套空白带换成 <paramref name="after"/>。
    ///
    /// 核心只有一句：每个内容都按「原始坐标不变」重新算它在页面上的 Y。
    /// 原先在插入点上面的不动，下面的整体下移，刚好落在空白带里面（比如那条带被删了）的
    /// 内容会被 <see cref="PageBand.ToBaseY"/> 压到带子起点——不会凭空消失。
    /// </summary>
    private int ApplyBandLayout(PageView page, IReadOnlyList<PageBand> before, IReadOnlyList<PageBand> after)
    {
        ClearPatch(page);

        double Remap(double pageY) => PageBand.ToPageY(after, PageBand.ToBaseY(before, pageY));

        // ---- 文字 / 图片 / 胶带：改坐标就行 ----
        foreach (var text in page.Texts) text.Y = Remap(text.Y);
        foreach (var image in page.Images) image.Y = Remap(image.Y);
        foreach (var tape in page.Tapes) tape.Y = Remap(tape.Y);

        // ---- 墨迹：逐笔按包围盒中心重算偏移，只有真的要动的才重建 ----
        var shifted = 0;
        foreach (var layer in page.Layers)
            if (layer.Container is { } box) shifted += ShiftStrokes(box, Remap, page);

        page.Bands.Clear();
        page.Bands.AddRange(after.Select(b => b.Clone()));
        page.H = page.BaseH + PageBand.Total(page.Bands);

        ResizePageSurfaces(page);
        BuildBackdrop(page);

        // 三类对象的视觉元素重摆一遍（文字必须重排：位置和字号都要重新量）
        RenderTexts(page);
        RenderTapes(page);

        foreach (var (image, node) in page.ImageNodes)
        {
            Canvas.SetLeft(node, image.X - image.W / 2);
            Canvas.SetTop(node, image.Y - image.H / 2);
        }

        return shifted;
    }

    /// <summary>
    /// 把容器里的笔迹按 <paramref name="remap"/> 挪 Y。
    ///
    /// 为什么要重建而不是「改个偏移」：InkStroke 一旦进了容器，几何就固定了，
    /// 没有可写的坐标属性；容器也不支持整体平移单个笔迹。唯一可靠的路子是
    /// 拿点集建一笔新的（<see cref="RebuildStroke"/> 那条路，撤销擦除也是这么干的）。
    ///
    /// 代价是笔迹 Id 会变：<see cref="PageView.RestoredIds"/> /
    /// <see cref="PageView.BeautifySettled"/> 里存的是旧 Id，所以这里顺手把两份集合
    /// 映射到新 Id —— 不映射的话，插一次空白就会让「还原成手写」的行重新被美化，
    /// 整页看着被打回原形。
    /// </summary>
    private int ShiftStrokes(InkContainer box, Func<double, double> remap, PageView page)
    {
        var strokes = box.GetStrokes();
        if (strokes.Count == 0) return 0;

        var moved = new List<(InkStroke Old, double Dy)>();

        foreach (var stroke in strokes)
        {
            var bounds = stroke.BoundingRect;
            var center = bounds.Y + bounds.Height / 2;
            var dy = remap(center) - center;
            if (double.IsNaN(dy) || Math.Abs(dy) < 0.01) continue;
            moved.Add((stroke, dy));
        }

        if (moved.Count == 0) return 0;

        var olds = new List<InkStroke>(moved.Count);
        var rebuilt = new List<InkStroke>(moved.Count);
        var idMap = new Dictionary<uint, uint>();

        foreach (var (old, dy) in moved)
        {
            olds.Add(old);
            if (TranslateStroke(old, 0, dy) is not { } fresh) continue;
            rebuilt.Add(fresh);
            idMap[old.Id] = fresh.Id;
        }

        if (rebuilt.Count == 0) return 0;

        RemoveStrokes(box, olds);
        box.AddStrokes(rebuilt);

        if (idMap.Count > 0)
        {
            RemapIdSet(page.RestoredIds, idMap);
            RemapIdSet(page.BeautifySettled, idMap);
        }

        InkProbe.Log($"BAND shift page={page.Index} strokes={rebuilt.Count}");
        return rebuilt.Count;
    }

    private static void RemapIdSet(HashSet<uint> set, Dictionary<uint, uint> map)
    {
        if (set.Count == 0) return;

        var next = new HashSet<uint>(set.Count);
        foreach (var id in set) next.Add(map.TryGetValue(id, out var fresh) ? fresh : id);

        set.Clear();
        set.UnionWith(next);
    }

    // ==================== 撤销 ====================

    /// <summary>记一步「版面变更」。这一步只动布局，撤销时把两套空白带换回去即可。</summary>
    private void PushBandUndo(PageView page, List<PageBand> before, List<PageBand> after, bool purgeStrokeSteps)
    {
        if (_active is not { } session) return;

        // 换带子会重建下方笔迹，重建后 Id 全变；撤销栈里更早那些步骤握着的是
        // 失效的老对象，留着只会在撤销时静默失败（用户以为撤销坏了）。
        // 所以把这一步之前、发生在同一页的笔迹类步骤剔掉。文字 / 图片类步骤的
        // 对象引用没变，可以留。
        //
        // 只在**真的重建过笔迹**时才剔：插入点下方没有字的时候（最常见的情况）
        // 一笔都没动，撤销历史不该被清掉。
        if (purgeStrokeSteps)
            session.Undo.RemoveAll(s => s.Page == page.Index && (s.Added.Count > 0 || s.Removed.Count > 0));

        session.Redo.Clear();

        session.Undo.Add(new UndoStep
        {
            Page = page.Index,
            BandChanges = [new BandChange(before, after)]
        });

        UpdateButtons();
    }

    // ==================== 画线定型 + 拖高度 ====================

    /// <summary>
    /// 工具栏那枚「插入空白书写区」图标。<paramref name="e"/> 不用。
    ///
    /// 再点一次 = 结束这次操作（和点纸面其它地方一样）。这样用户迷路时
    /// 总有个一模一样的入口可以退出来。
    /// </summary>
    private void Blank_Click(object sender, RoutedEventArgs e)
    {
        if (_active is not { Pages.Count: > 0 } session) return;

        if (_bandMode != BandMode.None) { FinishBand(); return; }

        var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
        StartBandDraw(session, page);
    }

    /// <summary>自检（命令行 <c>--open-title X --band-pick</c>）：直接进入画线模式。</summary>
    public void BandPickForTest()
    {
        if (_active is not { Pages.Count: > 0 } session) return;

        var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
        StartBandDraw(session, page);

        InkProbe.Log($"BAND-PICK enter page={page.Index} h={page.H:F0} "
                     + $"scroll={_scrollY:F0} zoom={_zoom:F2}");
    }

    /// <summary>进入「在题目下面画一条线」的状态。</summary>
    private void StartBandDraw(EditorSession session, PageView page)
    {
        _bandMode = BandMode.Draw;
        _bandPage = page;
        _bandDrawing = false;
        _bandDragging = false;
        _bandDragBands = null;

        ShowBandHint("在题目下方画一条横线 —— 松手后可以拖它调高度（Esc 取消）");
        EnsureBandOverlay();
        HookBandTick();
        SyncCanvasInput();

        _ = EnsureCanEditAsync("插入空白书写区").ContinueWith(t =>
        {
            // 授权没过就别让用户白画一道线
            if (!t.Result && _bandMode == BandMode.Draw) FinishBand();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>退出画线 / 调整状态，把画布还给书写。</summary>
    private void FinishBand()
    {
        _bandMode = BandMode.None;
        _bandPage = null;
        _bandDrawing = false;
        _bandDragging = false;
        _bandDragBands = null;
        _bandDragShifted = 0;
        _bandIndex = -1;

        HideBandOverlay();
        HideBandHint();
        UnhookBandTick();
        SyncCanvasInput();
    }

    /// <summary>
    /// 视口按下。返回 true 表示这一下已经被吃掉（调用方别再走书写 / 平移）。
    /// <paramref name="screen"/> 是视口坐标。
    /// </summary>
    private bool BandPressed(Point screen, uint pointerId)
    {
        if (_bandMode == BandMode.None) return false;

        if (_active is not { } session || _bandPage is not { } page || !session.Pages.Contains(page))
        {
            FinishBand();
            return true;
        }

        var contentX = (screen.X - PageOffset.X) / _zoom;
        var contentY = (screen.Y - PageOffset.Y) / _zoom;

        var left = Canvas.GetLeft(page.Frame);
        if (double.IsNaN(left)) left = 0;

        // ---- 画线 ----
        if (_bandMode == BandMode.Draw)
        {
            // 点在纸外当取消：否则会插到别人根本没看的那一页上去
            if (contentX < left - 8 || contentX > left + page.W + 8 ||
                contentY < page.Top - 8 || contentY > page.Top + page.H + 8)
            {
                FinishBand();
                return true;
            }

            _bandPointerId = pointerId;
            _bandDrawing = true;
            _bandDrawY = Math.Clamp(contentY, page.Top, page.Top + page.H);
            UpdateBandOverlay();
            return true;
        }

        // ---- 拖高度：按在那条线上下 18 DIP 内就算抓住了 ----
        if (BandOf(page) is not { } band)
        {
            FinishBand();
            return true;
        }

        var lineY = PageOffset.Y + (page.Top + PageBand.PageStartOf(page.Bands, band)) * _zoom;

        if (Math.Abs(screen.Y - lineY) <= 18)
        {
            _bandPointerId = pointerId;
            BeginBandDrag(screen);
            return true;
        }

        // 按在别处 = 这次插完了
        FinishBand();
        return true;
    }

    /// <summary>视口移动。返回 true 表示这根指针归本功能所有。</summary>
    private bool BandMoved(Point screen, uint pointerId)
    {
        if (_bandMode == BandMode.None || pointerId != _bandPointerId) return false;

        if (_bandDragging)
        {
            DragBandTo(screen);
            return true;
        }

        if (_bandDrawing && _bandPage is { } page)
        {
            var contentY = (screen.Y - PageOffset.Y) / _zoom;
            _bandDrawY = Math.Clamp(contentY, page.Top, page.Top + page.H);
            UpdateBandOverlay();
            return true;
        }

        return false;
    }

    /// <summary>视口抬起。返回 true 表示这根指针归本功能所有。</summary>
    private bool BandReleased(uint pointerId)
    {
        if (_bandMode == BandMode.None || pointerId != _bandPointerId) return false;

        if (_bandDragging) { EndBandDrag(); return true; }
        if (_bandDrawing) { _ = CommitBandLineAsync(); return true; }

        return false;
    }

    /// <summary>
    /// 松手：就在这条线的高度插进去，然后切到「拖高度」状态。
    ///
    /// 为什么松手时先给一个默认高度（而不是 0 高再拖）：
    /// 一插进去就有看得见的一块空白，用户立刻明白「插在这里了、现在可以拖」；
    /// 0 高的话那条线就贴在字上，看着像没成功。
    /// 给多高见 <see cref="DefaultBandHeightForView"/>（跟视口大小走，别把下面的题推出屏幕）。
    /// </summary>
    private async Task CommitBandLineAsync()
    {
        _bandDrawing = false;

        if (_active is not { } session || _bandPage is not { } page)
        {
            FinishBand();
            return;
        }

        var pageY = Math.Clamp(_bandDrawY - page.Top, 0, page.H);

        // 画在**已有的空白里**就不再插一条。
        // 否则新带子会排在旧带子后面（同 At），纸面上一看：线「跳」到了旧空白下方，
        // 而且平白多出一段。这时用户真正想要的是「把这块空白撑大」。
        for (var i = 0; i < page.Bands.Count; i++)
        {
            var b = page.Bands[i];
            var top = PageBand.PageStartOf(page.Bands, b);

            if (pageY < top - 1 || pageY > top + b.H + 1) continue;

            EnterBandAdjust(page, i);
            return;
        }

        var index = await InsertBandAsync(session, page, pageY, DefaultBandHeightForView(), keepScroll: true);

        // 授权没过 / 超过累计上限 → -1，别进调整状态（那条线没东西可拖）
        if (index < 0 || index >= page.Bands.Count)
        {
            FinishBand();
            return;
        }

        EnterBandAdjust(page, index);

        // 覆盖层是用代码搭出来的，渲染不出来时只看业务日志完全没法定位，
        // 这里打一次实物尺寸（自检和排障都靠它）。
        // ⚠️ 用 await 而不是 Task.Delay().ContinueWith()：ContinueWith 跑在线程池上，
        // 里面再取 DispatcherQueue 容易静默失败，日志一条都出不来。
        await Task.Delay(400);

        if (_bandHost is { } tip)
        {
            InkProbe.Log($"BAND overlay vis={tip.Visibility} w={tip.Width:F0} h={tip.Height:F0}"
                         + $" actual={tip.ActualWidth:F0}x{tip.ActualHeight:F0}"
                         + $" x={(tip.RenderTransform as TranslateTransform)?.X:F0}"
                         + $" y={(tip.RenderTransform as TranslateTransform)?.Y:F0}"
                         + $" line={(_bandLine?.ActualWidth ?? -1):F0}x{(_bandLine?.ActualHeight ?? -1):F0}"
                         + $" vp={Viewport.ActualWidth:F0}x{Viewport.ActualHeight:F0}"
                         + $" pageTop={page.Top:F0} pageY={(BandOf(page) is { } bb ? PageBand.PageStartOf(page.Bands, bb) : -1):F0}"
                         + $" offY={PageOffset.Y:F0} scroll={_scrollY:F0}");
        }
    }

    /// <summary>
    /// 松手那一刻先给多高。
    ///
    /// <para>不能硬给 <see cref="BandDefaultHeight"/>：放大到 170% 时视口只剩 450 DIP 左右，
    /// 塞 320 下去会把插入点下方的题全推到屏幕外面 —— 用户当场看到的是一整屏白，
    /// 第一反应是「下面的内容丢了」，其实只是滚出去了。</para>
    ///
    /// <para>所以按「视口高度的一小半」给：一插进去就有一块看得见的空白（知道插成功了），
    /// 同时插入点下面还留着内容（知道东西没丢）。嫌小就按住那条线往下拖——
    /// 这本来就是「画条线再下拉调高度」的本意。</para>
    /// </summary>
    private double DefaultBandHeightForView()
    {
        var viewDips = Viewport.ActualHeight / Math.Max(0.3, _zoom);
        return Math.Clamp(viewDips * 0.32, BandMinHeight * 2, BandDefaultHeight);
    }

    /// <summary>切到「拖这条线调高度」的状态。</summary>
    private void EnterBandAdjust(PageView page, int index)
    {
        _bandIndex = index;
        _bandAt = page.Bands[index].At;
        _bandMode = BandMode.Adjust;

        ShowBandHint("按住这条线上下拖，调空白高度 · 点纸面其它地方完成");
        UpdateBandOverlay();
        SyncCanvasInput();
    }

    /// <summary>按 <see cref="_bandIndex"/> 取这条空白带；被撤销掉就返回 null。</summary>
    private PageBand? BandOf(PageView page) =>
        _bandIndex >= 0 && _bandIndex < page.Bands.Count ? page.Bands[_bandIndex] : null;

    private void BeginBandDrag(Point screen)
    {
        if (_bandPage is not { } page || BandOf(page) is not { } band) return;

        _bandDragging = true;
        _bandDragBands = page.Bands.Select(b => b.Clone()).ToList();
        _bandDragFromH = band.H;
        _bandDragFromY = (screen.Y - PageOffset.Y) / _zoom;
        _bandDragLastY = _bandDragFromY;
        _bandDragShifted = 0;
        _bandApplyTick = 0;
    }

    /// <summary>
    /// 拖动中：实时改高度。
    ///
    /// <para><b>为什么要节流：</b>改高度 = 整页重排一次，笔迹得逐笔重建
    /// （InkStroke 没有可写的坐标，只能拿点集造新的）。一页几十上百笔的时候
    /// 一帧一次会明显发涩，所以按上一次的实测耗时自适应降频：快的机器跟手，
    /// 慢的机器自动放缓，但始终在跟着手指走。</para>
    /// </summary>
    private void DragBandTo(Point screen)
    {
        if (_bandPage is not { } page || BandOf(page) is not { } band)
        {
            EndBandDrag();
            return;
        }

        var contentY = (screen.Y - PageOffset.Y) / _zoom;
        _bandDragLastY = contentY;

        var h = Math.Clamp(_bandDragFromH + (contentY - _bandDragFromY), BandMinHeight, BandMaxHeight);
        if (PageBand.Total(page.Bands) - band.H + h > BandMaxTotal) return;
        if (Math.Abs(h - band.H) < 0.5) return;

        var now = Environment.TickCount64;
        var gap = Math.Max(40, _bandApplyCost * 2.2);
        if (_bandApplyTick != 0 && now - _bandApplyTick < gap) return;
        _bandApplyTick = now;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        _bandDragShifted += ApplyBandHeight(page, h);
        watch.Stop();

        _bandApplyCost = watch.Elapsed.TotalMilliseconds;
        UpdateBandOverlay();
    }

    private void EndBandDrag()
    {
        _bandDragging = false;

        if (_bandPage is not { } page || _bandDragBands is not { } before
            || _active is not { } session)
            return;

        // 拖动是节流的，最后一帧可能没落在手指停下的地方，松手时补一次精确值
        var target = Math.Clamp(
            _bandDragFromH + (_bandDragLastY - _bandDragFromY), BandMinHeight, BandMaxHeight);
        if (PageBand.Total(page.Bands) - (BandOf(page)?.H ?? 0) + target <= BandMaxTotal)
            _bandDragShifted += ApplyBandHeight(page, target);

        var current = BandOf(page)?.H ?? _bandDragFromH;
        if (Math.Abs(current - _bandDragFromH) > 0.5)
        {
            var after = page.Bands.Select(b => b.Clone()).ToList();

            // 拖动中重建过笔迹 → 撤销栈里这一页更早的笔迹步骤已经握不住对象了，
            // 交给 PushBandUndo 清掉；一笔都没动就保留历史。
            PushBandUndo(page, before, after, purgeStrokeSteps: _bandDragShifted > 0);

            InkProbe.Log($"BAND drag p{page.Index} at={_bandAt:F0} "
                         + $"h={current:F0} pageH={page.H:F0} shifted={_bandDragShifted}");

            MarkDirty(page.Index);
        }

        _bandDragBands = null;
        UpdateBandOverlay();
    }

    /// <summary>把某条带的高度改成 <paramref name="h"/>，返回被重建的笔迹数。</summary>
    private int ApplyBandHeight(PageView page, double h)
    {
        if (_bandIndex < 0 || _bandIndex >= page.Bands.Count) return 0;
        if (Math.Abs(page.Bands[_bandIndex].H - h) < 0.5) return 0;

        var before = page.Bands.Select(b => b.Clone()).ToList();
        var after = before.Select(b => b.Clone()).ToList();
        after[_bandIndex].H = h;

        var shifted = ApplyBandLayout(page, before, after);

        if (_active is { } session) LayoutPages(session);

        return shifted;
    }

    // ==================== 覆盖层（那条线 + 高度胶囊）====================

    private void EnsureBandOverlay()
    {
        if (_bandHost is not null) return;

        var accent = Res("Accent");

        // 定位锚：高度别写 0 —— 零尺寸的元素在合成层里会被整块剔除，线根本画不出来。
        //
        // ⚠️ 定位只能用 RenderTransform，不能用 Canvas.SetLeft/SetTop：
        // Viewport 是 **Grid** 不是 Canvas（见 MainWindow.xaml，它有 ViewportClip），
        // Canvas.* 附加属性在这里完全没作用，元素会被锁在左上角。
        var host = new Grid
        {
            Width = 1,
            Height = BandOverlayHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,     // 命中判定全在 BandPressed 里用坐标算
            RenderTransform = new TranslateTransform()
        };

        var line = new Rectangle
        {
            Height = 2.5,
            Fill = accent,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RadiusX = 1.2,
            RadiusY = 1.2
        };
        host.Children.Add(line);

        var chipText = new TextBlock
        {
            Text = "插在这里",
            FontSize = 11.5,
            Foreground = Res("TextPrimary")
        };

        var chip = new Border
        {
            Background = Res("Surface"),
            BorderBrush = accent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(9, 4, 9, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            // 摆在线的**下方**：那里正是刚撑开的空白，一个字都没有；
            // 放线上方就会盖住紧邻插入点的那行印刷文字（实测挡得死死的）。
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, BandOverlayHeight / 2 + 14, 0, 0),
            Child = chipText
        };
        host.Children.Add(chip);

        Canvas.SetZIndex(host, 210);
        Viewport.Children.Add(host);

        _bandHost = host;
        _bandLine = line;
        _bandChip = chip;
        _bandChipText = chipText;
    }

    private void HideBandOverlay()
    {
        if (_bandHost is null) return;
        Viewport.Children.Remove(_bandHost);
        _bandHost = null;
        _bandLine = null;
        _bandChip = null;
        _bandChipText = null;
    }

    /// <summary>把线和胶囊摆到当前该在的位置（每帧一次，滚动/缩放/翻页都自动跟上）。</summary>
    private void UpdateBandOverlay()
    {
        if (_bandMode == BandMode.None || _bandHost is not { } host) return;

        if (_active is not { } session || _bandPage is not { } page || !session.Pages.Contains(page))
        {
            FinishBand();
            return;
        }

        double pageY;

        if (_bandMode == BandMode.Draw)
        {
            pageY = _bandDrawY - page.Top;
        }
        else
        {
            if (BandOf(page) is not { } band)
            {
                // 撤销把这条带撤掉了（或整页空白被清掉）
                FinishBand();
                return;
            }

            pageY = PageBand.PageStartOf(page.Bands, band);
        }

        var left = Canvas.GetLeft(page.Frame);
        if (double.IsNaN(left)) left = 0;

        var screenY = PageOffset.Y + (page.Top + pageY) * _zoom;

        // 高度数字先更新：这一步和「在不在视口里」无关，
        // 放进后面的早退分支里会让胶囊一直显示上一帧的数值。
        if (_bandChipText is not null)
        {
            var h = BandOf(page)?.H ?? 0;
            _bandChipText.Text = _bandMode == BandMode.Draw
                ? "插在这里"
                : $"空白 {Math.Round(h / 4) * 4:F0}";
        }

        // 滚出视口就藏起来，别在别的页上乱飘
        if (screenY < -100 || screenY > Viewport.ActualHeight + 100)
        {
            host.Visibility = Visibility.Collapsed;
            return;
        }

        host.Visibility = Visibility.Visible;
        host.Width = Math.Max(1, page.W * _zoom);

        if (host.RenderTransform is TranslateTransform move)
        {
            move.X = PageOffset.X + left * _zoom;
            move.Y = screenY - BandOverlayHeight / 2;
        }
    }

    private void HookBandTick()
    {
        if (_bandTicking) return;
        _bandTicking = true;
        CompositionTarget.Rendering += OnBandTick;
    }

    private void UnhookBandTick()
    {
        if (!_bandTicking) return;
        _bandTicking = false;
        CompositionTarget.Rendering -= OnBandTick;
    }

    private void OnBandTick(object? sender, object e) => UpdateBandOverlay();

    // ==================== 顶部提示条 ====================

    private void ShowBandHint(string text)
    {
        HideBandHint();

        var bar = new Border
        {
            Background = Res("Surface"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 9, 16, 9),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 16, 0, 0),
            IsHitTestVisible = false,
            Opacity = 0.97
        };

        bar.Child = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = Res("TextPrimary")
        };

        Canvas.SetZIndex(bar, 200);
        Viewport.Children.Add(bar);
        _bandHint = bar;
    }

    private void HideBandHint()
    {
        if (_bandHint is null) return;
        Viewport.Children.Remove(_bandHint);
        _bandHint = null;
    }

    // ==================== 自检（命令行 --band-drag）====================

    /// <summary>
    /// 自检（0.9.47 的画线交互）：画一条线定位置 → 松手插入 → 拖那条线把空白撑高 → 撤销 → 移除。
    ///
    /// <para>不注入真实指针：模拟按下/抬起要精确换算屏幕坐标，一旦 DPI 或缩放对不上
    /// 就变成「什么都没发生、自检却报绿」。这里直接走内部状态，验的是布局和撤销；
    /// 指针那一层靠人肉点一遍 + 截图。</para>
    ///
    /// 跑法：<c>FocusNote.exe --open-title X --band-drag</c>（配合临时库）。
    /// </summary>
    public async Task BandDragProbeForTestAsync()
    {
        var log = new System.Text.StringBuilder("BAND-DRAG");

        try
        {
            if (_active is not { Pages.Count: > 0 } session)
            {
                InkProbe.Log("BAND-DRAG | skip 没打开文档");
                return;
            }

            var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
            await EnsurePageInkAsync(session, page);

            // 上一轮自检可能在这页留了空白（临时库会被反复用），先收干净再测
            if (page.Bands.Count > 0) await RemoveBandsAsync(session, page);

            var baseH = page.BaseH;
            log.Append($" | open base={baseH:F0} h={page.H:F0} bands={page.Bands.Count} page={page.Index}");

            // ---- 1) 进画线状态 ----
            StartBandDraw(session, page);
            log.Append($" | draw mode={_bandMode} hint={_bandHint is not null} line={_bandHost is not null}");

            // ---- 2) 「在页面 55% 处画一条线」然后松手 ----
            _bandDrawing = true;
            _bandDrawY = page.Top + page.H * 0.55;

            // 默认高度是跟着视口算的（见 DefaultBandHeightForView），自检按同一口径取预期值
            var defH = DefaultBandHeightForView();

            await CommitBandLineAsync();

            var band = BandOf(page);
            if (band is null)
            {
                log.Append($" | commit FAIL mode={_bandMode} bands={page.Bands.Count}");
                InkProbe.Log(log.ToString());
                Title = "PROBE " + log;
                return;
            }

            var inserted = Math.Abs(page.H - (baseH + defH)) < 0.5;

            log.Append($" | commit mode={_bandMode} bands={page.Bands.Count}"
                     + $" h={band.H:F0} pageH={page.H:F0} inserted={inserted}"
                     + $" chip={_bandChipText?.Text}");

            // ---- 3) 拖那条线往下 150 ----
            var lineY = page.Top + PageBand.PageStartOf(page.Bands, band);
            var from = new Point(0, PageOffset.Y + lineY * _zoom);
            var to = new Point(0, from.Y + 150 * _zoom);

            BeginBandDrag(from);
            DragBandTo(to);
            var duringH = BandOf(page)?.H ?? -1;

            EndBandDrag();
            var dragH = BandOf(page)?.H ?? -1;

            // ---- 4) 拖动下方有笔迹时，上方不该动、下方正好下移 150 ----
            var topStroke = AddProbeStroke(page, 40, 60, page.W - 40, 60);
            var bottomStroke = AddProbeStroke(page, 40, page.H - 40, page.W - 40, page.H - 40);

            var ysBefore = YsOf(page);

            // 这一轮只往上沿 +100（from.Y 就是上沿）：用 to 再加会把上一轮的 150 叠进来
            BeginBandDrag(from);
            DragBandTo(new Point(0, from.Y + 100 * _zoom));
            EndBandDrag();

            var ysAfter = YsOf(page);

            var topHeld = ysBefore.Length > 1 && Math.Abs(ysAfter[0] - ysBefore[0]) < 1.5;
            var lowMoved = ysBefore.Length > 1 && ysAfter.Length == ysBefore.Length
                           && Math.Abs(ysAfter[^1] - (ysBefore[^1] + 100)) < 1.5;

            log.Append($" | drag h={dragH:F0} ok={Math.Abs(dragH - (defH + 150)) < 2}"
                     + $" during={duringH:F0} pageH={page.H:F0}"
                     + $" expect={baseH + (BandOf(page)?.H ?? 0):F0} topHeld={topHeld} lowMoved={lowMoved}");

            // ---- 5) 撤销：一次退掉最后一次拖动，再退掉插入 ----
            Undo();
            var undo1H = BandOf(page)?.H ?? -1;
            var undo1 = Math.Abs(undo1H - dragH) < 1.5;

            Undo();
            var undo2H = BandOf(page)?.H ?? -1;
            var undo2 = Math.Abs(undo2H - defH) < 1.5;

            log.Append($" | undo back={undo1H:F0}/{undo2H:F0} ok={undo1 && undo2}"
                     + $" pageH={page.H:F0} expect={baseH + defH:F0} def={defH:F0}");

            // 把手柄状态收掉，免得后面 RemoveBands 时覆盖层还在
            FinishBand();

            await RemoveBandsAsync(session, page);
            log.Append($" | remove h={page.H:F0} same={Math.Abs(page.H - baseH) < 0.5} bands={page.Bands.Count}");

            if (page.Container is { } box)
            {
                var junk = box.GetStrokes()
                    .Where(x => ReferenceEquals(x, topStroke) || ReferenceEquals(x, bottomStroke))
                    .ToList();
                if (junk.Count > 0) RemoveStrokes(box, junk);
            }

            session.Dirty.Add(page.Index);
            await SaveActiveAsync();

            InkProbe.Log(log.ToString());
            Title = "PROBE " + log;
        }
        catch (Exception ex)
        {
            InkProbe.Log($"BAND-DRAG failed: {ex}");
            Title = "PROBE BAND-DRAG failed " + ex.Message;
        }
    }

    // ==================== 自检（命令行 --band-probe）====================

    /// <summary>
    /// 自检：加空白 → 写在空白里 → 存盘重读 → 撤销/重做 → 导出 PDF → 移除空白。
    ///
    /// 跑法：<c>FocusNote.exe --open-title=串并联 --band-probe</c>（配合临时库）
    /// 结果写进 ink.log 和窗口标题，因为 UI 层崩起来托管抓不到。
    /// </summary>
    public async Task BandProbeForTestAsync()
    {
        var log = new System.Text.StringBuilder("BAND-PROBE");

        InkStroke? probeStroke = null;
        PageView? page = null;
        EditorSession? session = null;
        var baseH = 0.0;

        try
        {
            session = _active;
            if (session is null || session.Pages.Count == 0)
            {
                log.Append(" | skip 没打开文档");
                InkProbe.Log(log.ToString());
                Title = "PROBE " + log;
                return;
            }

            page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            baseH = page.BaseH;

            log.Append($" | open h={page.H:F0} base={baseH:F0} bands={page.Bands.Count}"
                     + $" slices={page.BackSlices.Count}");

            // ---- 1) 在页面中部插一段空白 ----
            var at = page.H * 0.5;
            await InsertBandAsync(session, page, at, BandDefaultHeight);

            var grew = Math.Abs(page.H - (baseH + BandDefaultHeight)) < 0.5;
            var sliceTop = page.BackSlices.Count > 0 ? Canvas.GetTop(page.BackSlices[0]) : -1;

            log.Append($" | insert h={page.H:F0} grew={grew} bands={page.Bands.Count}"
                     + $" slices={page.BackSlices.Count} slice0Top={sliceTop:F0}"
                     + $" frameH={page.Frame.Height:F0} backdropH={page.BackDrop.Height:F0}");

            // ---- 2) 在空白带里画一笔，确认落在空白区 ----
            // 带子的上沿（PageStartOf 才是上沿；ToPageY(band.At) 是下沿）
            var blankTop = PageBand.PageStartOf(page.Bands, page.Bands[0]);
            var writeY = blankTop + BandDefaultHeight / 2;

            probeStroke = AddProbeStroke(page, 60, writeY, page.W - 60, writeY);
            var strokeInBand = probeStroke is not null
                               && probeStroke.BoundingRect.Y >= blankTop - 1
                               && probeStroke.BoundingRect.Y + probeStroke.BoundingRect.Height
                                  <= blankTop + BandDefaultHeight + 1;

            log.Append($" | write y={writeY:F0} ok={probeStroke is not null} inBand={strokeInBand}");

            // ---- 3) 撤销 / 重做 ----
            var undoCount = session.Undo.Count;
            Undo();
            var backAfterUndo = Math.Abs(page.H - baseH) < 0.5 && page.Bands.Count == 0;

            Redo();
            var backAfterRedo = Math.Abs(page.H - (baseH + BandDefaultHeight)) < 0.5
                                && page.Bands.Count == 1;

            log.Append($" | undo steps={undoCount} undone={backAfterUndo} redone={backAfterRedo}");

            // ---- 4) 存盘再读 ----
            await SaveActiveAsync();
            var file = NoteStore.Load(session.Entry.Id);
            var stored = file?.Bands.Count > 0 ? file.Bands[0] : [];

            log.Append($" | save bands={stored.Count}"
                     + $" at={(stored.Count > 0 ? stored[0].At : -1):F0}"
                     + $" h={(stored.Count > 0 ? stored[0].H : -1):F0}"
                     + $" match={stored.Count == 1 && Math.Abs(stored[0].H - BandDefaultHeight) < 0.5}");

            // ---- 5) 导出 PDF：这一页应该比别的页长 ----
            var outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "fn-band-probe.pdf");

            try
            {
                await ExportToAsync(outPath);

                using var exported = PdfSharp.Pdf.IO.PdfReader.Open(outPath,
                    PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);

                var first = exported.Pages[0].Height.Point;
                var second = exported.PageCount > 1 ? exported.Pages[1].Height.Point : -1;

                log.Append($" | export pages={exported.PageCount} p1={first:F0}pt p2={second:F0}pt"
                         + $" taller={first > second + 1}");
            }
            catch (Exception ex)
            {
                log.Append($" | export FAIL {ex.GetType().Name} {ex.Message}");
            }

            // ---- 5.5) 已有笔迹的插入：上方那笔不动，下方那笔正好平移 ----
            //
            // 这是整套改动里风险最高的一条（笔迹要逐笔重建），所以要单独验：
            // 重建之后颜色 / 粗细可能丢，位置可能整体偏——只看「页高变了」看不出来。
            var strokeTop = AddProbeStroke(page, 40, 90, page.W - 40, 90);
            var strokeBottom = AddProbeStroke(page, 40, page.H - 40, page.W - 40, page.H - 40);

            var ysBefore = YsOf(page);
            await InsertBandAsync(session, page, page.H * 0.5, 200);
            var ysAfter = YsOf(page);

            var lowMoved = ysBefore.Length > 0 && ysAfter.Length == ysBefore.Length
                           && Math.Abs(ysAfter[^1] - (ysBefore[^1] + 200)) < 1.5;
            var topHeld = ysBefore.Length > 1 && Math.Abs(ysAfter[0] - ysBefore[0]) < 1.5;

            var inkKept = page.Container is { } finalBox
                          && finalBox.GetStrokes().Count == ysBefore.Length
                          && finalBox.GetStrokes().All(x =>
                              Math.Abs(x.DrawingAttributes.Size.Width - 3) < 0.01);

            log.Append($" | shift bands={page.Bands.Count} h={page.H:F0}"
                     + $" lowMoved={lowMoved} topHeld={topHeld} inkKept={inkKept}"
                     + $" ({ysBefore.Length}->{ysAfter.Length})");

            // 这两笔是自检画的，别留在用户笔记上
            if (page.Container is { } clean)
            {
                var junk = clean.GetStrokes()
                    .Where(x => Math.Abs(x.BoundingRect.Y - 90) < 2
                                || Math.Abs(x.BoundingRect.Y - (page.H - 40)) < 2)
                    .ToList();
                if (junk.Count > 0) RemoveStrokes(clean, junk);
            }

            // ---- 6) 移除空白，恢复原样 ----
            await RemoveBandsAsync(session, page);
            log.Append($" | remove h={page.H:F0} same={Math.Abs(page.H - baseH) < 0.5}"
                     + $" bands={page.Bands.Count} slices={page.BackSlices.Count}");

            // ---- 7) 侧栏：PDF 页也要有「加空白」入口，但不该出现插页/删页 ----
            // 0.9.91 起这些行在工具栏侧栏里（原来在纸角「⋯」菜单），
            // ActionPanelRowTexts 只读行文字，不开面板
            var texts = ActionPanelRowTexts(session, page);

            log.Append($" | panel items={texts.Count}"
                     + $" hasBlank={texts.Any(t => t.Contains("加空白"))}"
                     + $" noPageOps={!texts.Any(t => t.Contains("插入一页") || t.Contains("删除第"))}");

            if (probeStroke is not null && page.Container is { } box)
            {
                RemoveStrokes(box, [probeStroke]);
                probeStroke = null;
            }

            session.Dirty.Add(page.Index);
            await SaveActiveAsync();

            InkProbe.Log(log.ToString());
            Title = "PROBE " + log;
        }
        catch (Exception ex)
        {
            InkProbe.Log($"BAND-PROBE failed: {ex}");
            Title = "PROBE BAND-PROBE failed " + ex.Message;
        }
    }

    /// <summary>
    /// 截图自检（命令行 <c>--open-title X --band-dump=页号</c>）：不开新空白，只把这一页
    /// 存档里的空白带、分段底图、页面高度打出来，并把视口滚到插入处。
    /// 用来核对「存盘之后长什么样」——用户在真实使用里出的问题，往往在这一层。
    /// </summary>
    public async Task BandDumpForTestAsync(int pageIndex = 0)
    {
        if (_active is not { Pages.Count: > 0 } session) return;

        var page = session.Pages[Math.Clamp(pageIndex, 0, session.Pages.Count - 1)];
        await EnsurePageInkAsync(session, page);
        await EnsurePageBitmapsAsync();

        InkProbe.Log($"BAND-DUMP p{page.Index} bands={page.Bands.Count} "
                     + $"baseH={page.BaseH:F0} H={page.H:F0} "
                     + $"at={string.Join(",", page.Bands.Select(b => $"{b.At:F0}/{b.H:F0}"))} "
                     + $"sliceInfo={DescribeSlices(page)}");

        if (page.Bands.Count > 0)
            SetScroll(page.Top + PageBand.PageStartOf(page.Bands, page.Bands[0]) - 120 / _zoom);
        else
            SetScroll(page.Top);
    }

    /// <summary>
    /// 截图自检（命令行 <c>--open-title X --band-demo[=页号]</c>）：在页面上插一段空白
    /// 并把视口滚到插入处，方便抓图核对「底图有没有被拉伸 / 空白区是不是真的白」。
    /// </summary>
    public async Task BandDemoForTestAsync(int pageIndex = 0, double at = double.NaN,
                                           double zoom = double.NaN)
    {
        if (_active is not { Pages.Count: > 0 } session) return;

        var page = session.Pages[Math.Clamp(pageIndex, 0, session.Pages.Count - 1)];
        await EnsurePageInkAsync(session, page);

        // 复现「放大状态下插入」用：先缩放到指定倍率再插
        if (!double.IsNaN(zoom) && zoom > 0)
        {
            ZoomAt(zoom, new Windows.Foundation.Point(Viewport.ActualWidth / 2,
                                                      Viewport.ActualHeight / 2));
            await Task.Delay(600);
        }

        // 反复用同一个临时库做截图自检时，上一轮留下的空白会挡住这一轮 → 先收干净
        if (page.Bands.Count > 0) await RemoveBandsAsync(session, page);

        if (page.Bands.Count == 0)
            await InsertBandAsync(session, page, double.IsNaN(at) ? page.H * 0.45 : at,
                                  DefaultBandHeightForView());

        // 用 PageStartOf（带子的上沿），不能用 ToPageY(band.At)——那个返回的是带子的**下沿**
        var bandTop = PageBand.PageStartOf(page.Bands, page.Bands[0]);

        InkProbe.Log($"BAND-DEMO slices page={page.Index} bands={page.Bands.Count} "
                     + $"baseH={page.BaseH:F0} H={page.H:F0} "
                     + $"at={string.Join(",", page.Bands.Select(b => $"{b.At:F0}/{b.H:F0}"))} "
                     + $"sliceInfo={DescribeSlices(page)}");

        // 在空白区里写几笔，截图能看到「插出来的地方真的能写字」
        var y0 = bandTop + 70;
        AddProbeStroke(page, 60, y0, 300, y0);
        AddProbeStroke(page, 60, y0 + 60, 380, y0 + 60);
        AddProbeStroke(page, 60, y0 + 120, 220, y0 + 120);

        SetScroll(page.Top + bandTop - 120 / _zoom);

        InkProbe.Log($"BAND-DEMO page={page.Index} h={page.H:F0} bandTop={bandTop:F0} "
                     + $"scroll={_scrollY:F0}");
    }

    /// <summary>自检用：把这一页每段底图的实际摆放（Top / 裁剪 / 有没有图源）拼成一行。</summary>
    private static string DescribeSlices(PageView page)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"[bg top={Canvas.GetTop(page.Background):F0} h={page.Background.ActualHeight:F0} "
                  + $"src={(page.Background.Source is null ? "null" : "ok")}]");

        for (var i = 0; i < page.BackSlices.Count; i++)
        {
            var img = page.BackSlices[i];
            var clip = img.Clip is RectangleGeometry rg ? $"{rg.Rect.Y:F0}+{rg.Rect.Height:F0}" : "none";
            sb.Append($" [s{i} top={Canvas.GetTop(img):F0} h={img.Height:F0} "
                      + $"vis={img.Visibility} clip={clip} "
                      + $"src={(img.Source is null ? "null" : "ok")}]");
        }

        return sb.ToString();
    }

    /// <summary>自检用：这一页容器里所有笔迹的上沿 Y（升序），用来验证平移是否精准。</summary>
    private static double[] YsOf(PageView page)
    {
        if (page.Container is not { } box) return [];

        return [.. box.GetStrokes()
            .Select(s => s.BoundingRect.Y)
            .OrderBy(v => v)];
    }

    /// <summary>自检用：在指定位置画一条直线笔迹（不进撤销栈）。</summary>
    private InkStroke? AddProbeStroke(PageView page, double x1, double y1, double x2, double y2)
    {
        if (page.Container is not { } box) return null;

        try
        {
            var attributes = new InkDrawingAttributes
            {
                // 0.9.54：探针笔画也按当前主题取墨色，深色自检里才看得出白笔效果
                Color = InkTheme.Display(Color.FromArgb(255, 0x1E, 0x1B, 0x17), ThemeService.IsDark),
                Size = new Windows.Foundation.Size(3, 3),
                FitToCurve = true,
                IgnorePressure = true,
                PenTip = PenTipShape.Circle
            };

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attributes);

            var points = new List<InkPoint>();
            const int steps = 8;
            for (var i = 0; i <= steps; i++)
            {
                var t = i / (double)steps;
                points.Add(new InkPoint(
                    new Point(x1 + (x2 - x1) * t, y1 + (y2 - y1) * t), 0.5f));
            }

            var stroke = builder.CreateStrokeFromInkPoints(
                points, System.Numerics.Matrix3x2.Identity);

            if (stroke is null) return null;
            box.AddStrokes([stroke]);
            return stroke;
        }
        catch (Exception ex)
        {
            InkProbe.Log("BAND-PROBE stroke fail " + ex.Message);
            return null;
        }
    }
}
