using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime.InteropServices.WindowsRuntime;   // IBuffer.ToArray / AsRandomAccessStream
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace FocusNote;

/// <summary>
/// 页面留白（1.1.0，对标 StarNote 的「页面留白调整」）。
///
/// <para><b>它替换掉了 0.9.46 的「插入空白书写区」。</b>旧做法是「在纸上画一条线，
/// 在线那儿插一段白纸，下面的内容整体往下推」—— 只能加纵向、位置还得先画准，
/// 插完想改只能再拖那条线。留白是**从纸的四条边往外长**：原纸一页不动，
/// 四周各长出一圈空白，印刷内容和批注整体往里让 (L, T)，
/// 四条边都能加、也能随时拖回去，还能整本笔记一起套同一套边距。</para>
///
/// <para><b>为什么比空白带简单：</b>没有「原始坐标 ↔ 页面坐标」的双向映射。
/// 页面尺寸 = 原纸 + 留白，页面坐标 = 原纸坐标 + (L, T)，所以改留白只能是
/// 「把内容平移差值」——不会有映射歧义，也就不会出现「插一条带子之后全页数据都要重算」。</para>
///
/// <para><b>和旧空白带共存：</b>老存档里已经插过的空白带（<see cref="PageBand"/>）
/// 原样照旧渲染：底图按带子切段、内容按带子偏移。新加的留白是**再叠一层**偏移，
/// 两者互不干扰。新的入口不再产生空白带。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>留白区纹样的像素倍率。1.0 就够（纹样是细线，放大时由纸面本身的底图接管）。</summary>
    private const double MarginPatternScale = 1.0;

    // ==================== 底图 ====================

    /// <summary>
    /// 把底图摆成「原纸 + 留白」的样子。
    ///
    /// <para>PDF 页：底图仍是原纸大小（<see cref="PageView.BaseW"/> × <see cref="PageView.BaseH"/>），
    /// 左上角挪到 (L, T)；老空白带还要再按段落切开（见 <see cref="PageBand"/>）。</para>
    ///
    /// <para>空白笔记：纸纹位图只盖**原纸**那一块（左上角让出留白），外面那圈留白
    /// 露出底板 —— 底板在有留白时固定纯白（见 <see cref="SyncPaperBase"/>），
    /// 所以留白区是白纸，原纸仍是米黄纸纹。旧空白带那几段仍是纸纹的一部分，
    /// 高度上一起算进这张位图。</para>
    /// </summary>
    private void BuildBackdrop(PageView page)
    {
        foreach (var slice in page.BackSlices) page.BackDrop.Children.Remove(slice);
        page.BackSlices.Clear();

        var docW = page.BaseW;
        var baseH = page.BaseH;
        if (docW <= 0 || baseH <= 0) return;

        // 留白区一律白纸：底板跟着留白状态走（顺带兜住 PDF 页 —— 它的底板
        // 不走 ApplyPagePaperAsync，不在这儿刷就一直是主题纸色）
        SyncPaperBase(page);

        // ---- 空白笔记：纸纹只盖原纸 + 旧空白带，留白那圈让底板露白 ----
        if (!page.IsDocPage)
        {
            page.Background.Width = docW;
            page.Background.Height = baseH + PageBand.Total(page.Bands);
            Canvas.SetLeft(page.Background, page.Margin.L);
            Canvas.SetTop(page.Background, page.Margin.T);
            page.Background.Clip = null;
            return;
        }

        // ---- PDF 页：按原纸尺寸摆，左上角让出留白 ----
        var offsetX = page.Margin.L;
        var offsetY = page.Margin.T;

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
                Width = docW,
                Height = baseH,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                Source = page.Background.Source
            };

            image.Width = docW;
            image.Height = baseH;
            Canvas.SetLeft(image, offsetX);

            // 整张位图往上挪「段起点」，于是位图的第 sliceAt 行正好落在页面
            // offsetY + pageTop 处
            Canvas.SetTop(image, offsetY + pageTop - sliceAt);

            // 裁剪框在元素自己的坐标系里（元素已经从 offsetY+pageTop-sliceAt 开始），
            // 所以裁剪起点要补回 sliceAt
            image.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, sliceAt, docW, Math.Max(0, sliceH))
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
    /// 漏掉哪一个，那一层在留白区里就是被裁掉的（写不出字 / 看不见图）。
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

        foreach (var pattern in page.MarginPatterns)
        {
            pattern.Width = w;
            pattern.Height = h;
        }
    }

    // ==================== 留白区的底色 ====================

    /// <summary>
    /// 纸底色板（<see cref="PageView.PaperBase"/>，整页最底那一层）该刷什么颜色。
    ///
    /// <para><b>有留白时固定纯白</b>：留白区是「临时长出来的空白纸」，用户要的就是白纸
    /// —— 米黄笔记本上加一圈留白，那圈也得是白的，不然和原纸糊成一片、看不出边界。
    /// 原纸那一块由上面压着的底图（PDF 页图 / 空白笔记的纸纹位图）自己上色，
    /// 所以这里刷白不会把原纸也刷白。</para>
    ///
    /// <para>深色主题仍用深纸色：一圈纯白在暗色界面上像发光的框，眼睛受不了。
    /// 导出不受影响（<see cref="PaperTint.Rgb"/> 恒为白纸）。</para>
    /// </summary>
    private void SyncPaperBase(PageView page)
    {
        if (page.PaperBase is null) return;

        // 1.4.0：画布 / 纸张始终按浅色显示，深色主题不再把纸底刷成深灰。
        const bool dark = false;

        (byte R, byte G, byte B) rgb;
        if (page.HasMargin && !dark)
            rgb = (0xFF, 0xFF, 0xFF);                     // 留白 = 纯白
        else
            rgb = PaperTint.ScreenRgb(page.Tint, dark);   // 没留白 / 深色主题：本色纸

        page.PaperBase.Background = new SolidColorBrush(Color.FromArgb(0xFF, rgb.R, rgb.G, rgb.B));
    }

    // ==================== 留白区的纹样 ====================

    /// <summary>
    /// 留白区铺纸纹（横线 / 方格）。只对 PDF 页有意义：空白笔记整页本来就是纸纹。
    ///
    /// <para>做法：生成一张「整页大小」的纸纹位图，再按四条留白切成四块分别摆回去
    /// （上 / 下 / 左 / 右各一块，各自用矩形裁剪）。WinUI 的 <c>UIElement.Clip</c> 只认
    /// 矩形，做不了「挖个洞」这种几何，切成四块反而更简单，也和底图分段同一套路子。</para>
    /// </summary>
    private async Task EnsureMarginPatternAsync(PageView page)
    {
        var need = page.IsDocPage
                   && !page.Margin.IsZero
                   && PaperKind.CleanMargin(page.MarginPaper) is not PaperKind.Blank;

        if (!need)
        {
            ClearMarginPattern(page);
            return;
        }

        // 需要几块：上 / 下 / 左 / 右，各自不为 0 才有
        var rings = new List<Rect>(4);
        var m = page.Margin;
        var bandShift = PageBand.Total(page.Bands);
        var docTop = m.T + bandShift;

        if (m.T > 0.5) rings.Add(new Rect(0, 0, page.W, m.T));
        if (m.B > 0.5) rings.Add(new Rect(0, docTop + page.BaseH, page.W, m.B));
        if (m.L > 0.5) rings.Add(new Rect(0, docTop, m.L, page.BaseH));
        if (m.R > 0.5) rings.Add(new Rect(m.L + page.BaseW, docTop, m.R, page.BaseH));

        // 块数变了就重来（比如从「只加底部」改成「四边都加」）
        while (page.MarginPatterns.Count > rings.Count)
        {
            var extra = page.MarginPatterns[^1];
            page.BackDrop.Children.Remove(extra);
            page.MarginPatterns.RemoveAt(page.MarginPatterns.Count - 1);
        }

        while (page.MarginPatterns.Count < rings.Count)
        {
            var image = new Image
            {
                IsHitTestVisible = false,
                Stretch = Stretch.Fill,
                Opacity = 0    // 源到了再显形，别先闪一块白
            };
            Canvas.SetZIndex(image, 0);
            page.BackDrop.Children.Insert(page.MarginPatterns.Count, image);
            page.MarginPatterns.Add(image);
        }

        for (var i = 0; i < rings.Count; i++)
        {
            var image = page.MarginPatterns[i];
            image.Width = page.W;
            image.Height = page.H;
            Canvas.SetLeft(image, 0);
            Canvas.SetTop(image, 0);

            var ring = rings[i];
            image.Clip = new RectangleGeometry { Rect = ring };
        }

        // 留白区一律按**白纸**出纹样：底是纯白，线也要用白纸那套中性灰。
        // 拿米黄纸色出图会让留白区泛黄，跟底板（纯白）对不上，边上就是一道色差。
        // 深色主题不受影响 —— ScreenRgb(dark) 里 tint 根本不起作用。
        var source = await GetPaperSourceAsync(page.MarginPaper, PaperTint.White,
            page.W, page.H, MarginPatternScale);

        // 期间可能又改了一次留白 / 撤掉了纹样，这批元素已经不是当前那批
        if (page.MarginPatterns.Count != rings.Count) return;

        foreach (var image in page.MarginPatterns)
        {
            image.Source = source;
            image.Opacity = source is null ? 0 : 1;
        }
    }

    /// <summary>撤掉留白纹样那几块（留白归零 / 换成空白纸型时）。</summary>
    private static void ClearMarginPattern(PageView page)
    {
        if (page.MarginPatterns.Count == 0) return;

        foreach (var image in page.MarginPatterns) page.BackDrop.Children.Remove(image);
        page.MarginPatterns.Clear();
    }

    // ==================== 内容整体偏移 ====================

    /// <summary>
    /// 把整页内容（笔迹 / 文字 / 图片 / 胶带）平移 (dx, dy)。
    /// 改留白时只需要这一个动作：页面坐标 = 原纸坐标 + 留白。
    /// </summary>
    /// <returns>被重建过的笔迹数（> 0 说明撤销栈里的旧笔迹步骤已经握不住对象了）。</returns>
    private int ShiftPageContent(PageView page, double dx, double dy)
    {
        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01) return 0;

        // ---- 墨迹：逐层重建。容器里的笔迹几何改不了，只能拿点集造新的 ----
        var shifted = 0;
        foreach (var layer in page.Layers)
        {
            if (layer.Container is { } box)
            {
                shifted += ShiftContainer(box, dx, dy, page);
                layer.PendingDx = 0;
                layer.PendingDy = 0;
            }
            else
            {
                // 这一层还没装进画布（懒加载）：记下欠它的偏移，
                // 等它真被装起来的时候补上（见 EnsurePageInkAsync）。
                // 不记的话，「应用于整本笔记」会让远处那些页的笔迹停在原地。
                layer.PendingDx += dx;
                layer.PendingDy += dy;
            }
        }

        // ---- 文字 / 图片 / 胶带：内存对象，改坐标后重摆即可 ----
        foreach (var text in page.Texts) { text.X += dx; text.Y += dy; }
        foreach (var image in page.Images) { image.X += dx; image.Y += dy; }
        foreach (var tape in page.Tapes) { tape.X += dx; tape.Y += dy; }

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
    /// 把一个墨迹容器里的笔迹整体平移 (dx, dy)。
    ///
    /// <para>为什么要重建而不是「改个偏移」：InkStroke 一旦进了容器，几何就固定了，
    /// 没有可写的坐标属性；容器也不支持整体平移单个笔迹。唯一可靠的路子是
    /// 拿点集建一笔新的（<see cref="TranslateStroke"/>，撤销擦除也是这么干的）。</para>
    ///
    /// <para>代价是笔迹 Id 会变：<see cref="PageView.RestoredIds"/> /
    /// <see cref="PageView.BeautifySettled"/> 里存的是旧 Id，所以这里顺手把两份集合
    /// 映射到新 Id —— 不映射的话，改一次留白就会让「还原成手写」的行重新被美化。</para>
    /// </summary>
    private int ShiftContainer(InkContainer box, double dx, double dy, PageView page)
    {
        var strokes = box.GetStrokes();
        if (strokes.Count == 0) return 0;

        var olds = new List<InkStroke>(strokes.Count);
        var rebuilt = new List<InkStroke>(strokes.Count);
        var idMap = new Dictionary<uint, uint>();

        foreach (var old in strokes)
        {
            if (TranslateStroke(old, dx, dy) is not { } fresh) continue;
            olds.Add(old);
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

        InkProbe.Log($"MARGIN shift page={page.Index + 1} strokes={rebuilt.Count} d=({dx:F0},{dy:F0})");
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

    // ==================== 应用 / 清除 ====================

    /// <summary>
    /// 把这一页的留白换成 <paramref name="target"/>，纸型和内容一起跟上。
    /// </summary>
    /// <returns>被重建的笔迹数。</returns>
    private int ApplyMarginToPage(PageView page, PageMargin target, string paper)
    {
        ClearPatch(page);
        HideSnapHandles();

        var dx = target.L - page.Margin.L;
        var dy = target.T - page.Margin.T;

        page.Margin = target.Clone().Clamped();
        page.MarginPaper = PaperKind.CleanMargin(paper);
        page.SyncSize();

        ResizePageSurfaces(page);
        BuildBackdrop(page);

        var shifted = ShiftPageContent(page, dx, dy);

        // 空白笔记的整页纸纹按新尺寸重画；PDF 页只可能多一层留白纹样
        _ = RefreshPaperForMarginAsync(page);

        return shifted;
    }

    /// <summary>留白变了之后重贴纸面：空白笔记重画整页纸纹，PDF 页补 / 撤留白纹样。</summary>
    private async Task RefreshPaperForMarginAsync(PageView page)
    {
        if (page.IsDocPage)
        {
            await EnsureMarginPatternAsync(page);
            return;
        }

        await ApplyPagePaperAsync(page);
    }

    /// <summary>
    /// 工具栏「页面留白」：打开调整面板，确认后把留白落到页面上。
    /// </summary>
    private async void Blank_Click(object sender, RoutedEventArgs e)
    {
        if (_active is not { Pages.Count: > 0 } session) return;
        if (!await EnsureCanEditAsync("调整页面留白")) return;

        var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];

        var result = await PageMarginDialog.ShowAsync(
            Root.XamlRoot,
            Root.ActualHeight,
            page.BaseW,
            page.BaseH,
            page.IsDocPage,
            page.Margin,
            page.MarginPaper,
            page.Background.Source,
            $"第 {page.Index + 1} / {session.Pages.Count} 页",
            page.Tint);

        if (result is null) return;

        await ApplyMarginsAsync(session, page, result.Margin, result.Paper, result.ApplyAll, result.IncludeNew);
    }

    /// <summary>
    /// 落地一套留白。<paramref name="applyAll"/> 时整本笔记每一页都套同一套边距
    /// （一次撤销就能整本退回）。
    /// </summary>
    private async Task ApplyMarginsAsync(EditorSession session, PageView page,
        PageMargin margin, string paper, bool applyAll, bool includeNew)
    {
        margin = margin.Clone().Clamped();
        paper = PaperKind.CleanMargin(paper);

        ClearLasso();
        HideSnapHandles();

        List<PageView> targets = applyAll ? [.. session.Pages] : [page];
        var changes = new List<MarginChange>(targets.Count);
        var shifted = 0;

        foreach (var target in targets)
        {
            var before = target.Margin.Clone();
            var paperBefore = target.MarginPaper;

            shifted += ApplyMarginToPage(target, margin, paper);
            changes.Add(new MarginChange(target.Index, before, paperBefore, margin, paper));
        }

        PushMarginUndo(changes, purgeStrokeSteps: shifted > 0);

        // 会话里那份「每页留白」也同步一份：插页 / 删页 / 补齐页列表都按它对齐
        foreach (var target in targets)
        {
            while (session.PageMargins.Count <= target.Index) session.PageMargins.Add(PageMargin.None);
            while (session.PageMarginPapers.Count <= target.Index) session.PageMarginPapers.Add(PaperKind.Blank);
            session.PageMargins[target.Index] = margin.Clone();
            session.PageMarginPapers[target.Index] = paper;
        }

        // 「包含以后新增的页」：留在会话 / 笔记上，新页出生就带这套留白
        if (includeNew)
        {
            session.MarginSeed = margin.Clone();
            session.MarginPaperSeed = paper;

            session.Entry.MarginL = margin.L;
            session.Entry.MarginT = margin.T;
            session.Entry.MarginR = margin.R;
            session.Entry.MarginB = margin.B;
            session.Entry.MarginPaper = paper;
        }

        LayoutPages(session);
        foreach (var target in targets) MarkDirty(target.Index);

        _ = EnsurePageBitmapsAsync();

        InkProbe.Log($"MARGIN apply pages={(applyAll ? targets.Count : 1)} "
                     + $"{margin} paper={paper} shifted={shifted} "
                     + $"pageH={page.H:F0} pageW={page.W:F0}");
    }

    /// <summary>「清除本页留白」：四边归零，内容收回原位。</summary>
    private async Task ClearMarginsAsync(EditorSession session, PageView page)
    {
        if (!page.HasMargin) return;
        if (!await EnsureCanEditAsync("清除页面留白")) return;

        await ApplyMarginsAsync(session, page, PageMargin.None, page.MarginPaper,
            applyAll: false, includeNew: false);
    }

    // ==================== 撤销 ====================

    /// <summary>记一步「留白变更」。一步里可以带好几页（整本应用），撤销时一起退。</summary>
    private void PushMarginUndo(List<MarginChange> changes, bool purgeStrokeSteps)
    {
        if (_active is not { } session || changes.Count == 0) return;

        // 改留白会重建下方/右侧的笔迹，重建后 Id 全变；撤销栈里更早那些步骤握着的是
        // 失效的老对象，留着只会在撤销时静默失败（用户以为撤销坏了）。
        if (purgeStrokeSteps)
        {
            var pages = changes.Select(c => c.PageIndex).ToHashSet();
            session.Undo.RemoveAll(s => pages.Contains(s.Page) && (s.Added.Count > 0 || s.Removed.Count > 0));
        }

        session.Redo.Clear();

        session.Undo.Add(new UndoStep
        {
            Page = changes[0].PageIndex,
            MarginChanges = changes
        });

        UpdateButtons();
    }

    // ==================== 自检（--margin-probe）====================

    /// <summary>
    /// 自检：加留白 → 内容跟着偏移 → 写在留白区里 → 撤销/重做 → 存盘重读 → 导出 PDF → 清除。
    ///
    /// 跑法：<c>FocusNote.exe --open-title X --margin-probe</c>（配合临时库），
    /// 结果写进 ink.log 和窗口标题 —— UI 层崩起来托管抓不到。
    /// </summary>
    public async Task MarginProbeForTestAsync()
    {
        var log = new System.Text.StringBuilder("MARGIN-PROBE");

        try
        {
            if (_active is not { Pages.Count: > 0 } session)
            {
                log.Append(" | skip 没打开文档");
                InkProbe.Log(log.ToString());
                Title = "PROBE " + log;
                return;
            }

            var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
            await EnsurePageInkAsync(session, page);

            // 上一轮自检留下的留白先收干净
            if (page.HasMargin)
                await ApplyMarginsAsync(session, page, PageMargin.None, page.MarginPaper, false, false);

            var baseW = page.BaseW;
            var baseH = page.BaseH;

            var topStroke = AddProbeStroke(page, 40, 60, page.W - 40, 60);
            var ysBefore = YsOf(page);

            log.Append($" | open base={baseW:F0}x{baseH:F0} page={page.W:F0}x{page.H:F0}"
                     + $" strokes={ysBefore.Length}");

            // ---- 1) 四边各 60（PDF 页顺带验留白区纹样：四块环带都要出图）----
            await ApplyMarginsAsync(session, page, PageMargin.Uniform(60),
                page.IsDocPage ? PaperKind.Grid : PaperKind.Blank, false, false);
            await Task.Delay(300);

            var grewW = Math.Abs(page.W - (baseW + 120)) < 0.5;
            var grewH = Math.Abs(page.H - (baseH + 120)) < 0.5;

            var imgLeft = Canvas.GetLeft(page.Background);
            var imgTop = Canvas.GetTop(page.Background);
            var ysAfter = YsOf(page);
            var moved = ysBefore.Length > 0 && ysAfter.Length == ysBefore.Length
                        && Math.Abs(ysAfter[0] - (ysBefore[0] + 60)) < 1.5;

            var rings = page.MarginPatterns.Count;
            var ringsOk = !page.IsDocPage || rings == 4;

            // 留白区必须是纯白：① 底板刷白 ② 纸纹只盖原纸那一条（盖满整页 = 留白区里还是纸色）
            var baseColor = (page.PaperBase?.Background as SolidColorBrush)?.Color;
            var baseWhite = baseColor is { } bc
                            && bc.R == 0xFF && bc.G == 0xFF && bc.B == 0xFF;
            var texOnBase = Math.Abs(page.Background.Width - baseW) < 0.5;

            log.Append($" | apply w={page.W:F0} h={page.H:F0} grewW={grewW} grewH={grewH}"
                     + $" bg=({imgLeft:F0},{imgTop:F0}) bgW={page.Background.Width:F0}"
                     + $" contentMoved={moved} rings={rings} ringsOk={ringsOk}"
                     + $" baseWhite={baseWhite} texOnBase={texOnBase}");

            // ---- 2) 写在留白区里：坐标落在原纸之外，仍在页面之内 ----
            var marginStroke = AddProbeStroke(page, 20, page.H - 20, page.W - 20, page.H - 20);
            var inMargin = marginStroke is not null
                           && marginStroke.BoundingRect.Y > baseH;

            log.Append($" | write inMargin={inMargin}");

            // ---- 3) 撤销 / 重做 ----
            Undo();
            var undone = !page.HasMargin && Math.Abs(page.H - baseH) < 0.5
                         && Math.Abs(page.W - baseW) < 0.5;
            var backY = YsOf(page);

            Redo();
            var redone = page.HasMargin && Math.Abs(page.H - (baseH + 120)) < 0.5;
            var firstY = backY.Length > 0 ? backY[0] : -1;

            log.Append($" | undo ok={undone} redo ok={redone} y={firstY:F0}");

            // ---- 4) 存盘再读 ----
            await SaveActiveAsync();
            var file = NoteStore.Load(session.Entry.Id);
            var stored = file is not null && file.Margins.Count > page.Index
                ? file.Margins[page.Index]
                : PageMargin.None;

            log.Append($" | save margins={stored} match={Math.Abs(stored.L - 60) < 0.5 && Math.Abs(stored.B - 60) < 0.5}");

            // ---- 5) 导出 PDF：这一页应该更宽更高 ----
            var outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fn-margin-probe.pdf");
            try
            {
                await ExportToAsync(outPath);

                using var exported = PdfSharp.Pdf.IO.PdfReader.Open(outPath,
                    PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);

                var w1 = exported.Pages[0].Width.Point;
                var h1 = exported.Pages[0].Height.Point;
                var h2 = exported.PageCount > 1 ? exported.Pages[1].Height.Point : -1;
                var taller = h2 <= 0 || h1 > h2 + 1;

                log.Append($" | export pages={exported.PageCount} p1={w1:F0}x{h1:F0}pt p2h={h2:F0}pt"
                         + $" taller={taller}");
            }
            catch (Exception ex)
            {
                log.Append($" | export FAIL {ex.GetType().Name} {ex.Message}");
            }

            // ---- 6) 清除留白，恢复原样 ----
            await ClearMarginsAsync(session, page);
            var cleared = !page.HasMargin
                          && Math.Abs(page.W - baseW) < 0.5
                          && Math.Abs(page.H - baseH) < 0.5;

            var backColor = (page.PaperBase?.Background as SolidColorBrush)?.Color;
            var backHex = backColor is { } cc ? $"#{cc.R:X2}{cc.G:X2}{cc.B:X2}" : "null";

            log.Append($" | clear ok={cleared} page={page.W:F0}x{page.H:F0} baseBack={backHex}");

            if (page.Container is { } box)
            {
                var junk = box.GetStrokes()
                    .Where(x => ReferenceEquals(x, topStroke) || ReferenceEquals(x, marginStroke))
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
            InkProbe.Log($"MARGIN-PROBE failed: {ex}");
            Title = "PROBE MARGIN-PROBE failed " + ex.Message;
        }
    }

    /// <summary>
    /// 截图自检（命令行 <c>--open-title X --margin-demo</c>）：给当前页加一圈留白，
    /// 在留白里写几笔，把窗口渲成 PNG。用来核对「留白区里的纹样对不齐 / 原页有没有偏」——
    /// 这种问题只看日志看不出来。
    ///
    /// ⚠️ 墨迹走独立合成层，RenderTargetBitmap 抓不到笔迹，所以图里只有纸和纹样。
    /// </summary>
    public async Task MarginDemoForTestAsync()
    {
        if (_active is not { Pages.Count: > 0 } session)
        {
            InkProbe.Log("MARGIN-DEMO skip 没打开文档");
            return;
        }

        try
        {
            var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
            await EnsurePageInkAsync(session, page);

            await ApplyMarginsAsync(session, page,
                new PageMargin { L = 64, T = 48, R = 64, B = 220 },
                page.IsDocPage ? PaperKind.Grid : PaperKind.Lined,
                false, false);

            await Task.Delay(500);
            SetScroll(page.Top - 20 / _zoom);
            await Task.Delay(700);
            await LetCompositorSettleAsync();

            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(page.Frame);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();

            var outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fn-margin-demo.png");
            using (var file = File.Create(outPath))
            {
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                    Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                    file.AsRandomAccessStream());

                encoder.SetPixelData(
                    Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                    (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

                await encoder.FlushAsync();
            }

            var baseColor = (page.PaperBase?.Background as SolidColorBrush)?.Color;
            InkProbe.Log($"MARGIN-DEMO page={page.W:F0}x{page.H:F0} "
                         + $"rings={page.MarginPatterns.Count} "
                         + $"base={(baseColor is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "null")} "
                         + $"{bitmap.PixelWidth}x{bitmap.PixelHeight} -> {outPath}");
            Title = $"MARGIN-DEMO {page.W:F0}x{page.H:F0}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("MARGIN-DEMO fail " + ex);
            Title = "MARGIN-DEMO fail " + ex.Message;
        }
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
                // 画布固定浅色，探针笔画始终用墨黑
                Color = InkTheme.Display(Color.FromArgb(255, 0x1E, 0x1B, 0x17), false),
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
            InkProbe.Log("MARGIN-PROBE stroke fail " + ex.Message);
            return null;
        }
    }
}
