using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using FocusNote.Services;

namespace FocusNote;

/// <summary>
/// 把图片从资源管理器直接拖进笔记编辑页（0.9.107）。
///
/// 为什么挂在 <c>Viewport</c> 上：那一层是画布区唯一铺满、又有 Background 的容器，
/// 页面里的各图层（底图 / 墨迹 / 图片层 / 套索）都不声明 AllowDrop，
/// 拖放目标解析会沿祖先链一路冒泡到 Viewport。
///
/// 与试卷库那套的差别：这里要**记住落点**。拖到哪一页就插到哪一页，
/// 图以落点为中心出现（不是老行为里的「视野中心」），一次拖多张就阶梯错开。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 这次拖进来的东西里有没有图片。null = 还没探到（探的时候是异步的），
    /// 这时先按「可以放」处理——不能因为探测慢就让用户拖不进来。
    /// </summary>
    private bool? _dropImagesOk;

    /// <summary>当前这次拖动对应的探测令牌：拖着拖着手又换了一批文件时，老结果不能覆盖新结果。</summary>
    private string _dropPeekToken = "";

    /// <summary>提示胶囊现在是不是已经显示（DragOver 每次都来，只在状态真变时才写属性）。</summary>
    private bool _dropHintShown;

    /// <summary>拖放可用的前提：界面就绪、没有在忙、真的有一本笔记开着、编辑页在前台。</summary>
    private bool ImageDropReady =>
        _uiReady && !_busy && _active is { } session && session.Pages.Count > 0
        && EditorView.Visibility == Visibility.Visible;

    private async void CanvasDrop_DragEnter(object sender, DragEventArgs e)
    {
        _dropImagesOk = null;

        var token = Guid.NewGuid().ToString("N");
        _dropPeekToken = token;

        UpdateImageDropState(e);

        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        // 拖进来的一瞬间先探一眼是不是图片：是，光标就是「复制 + 松手插入图片」；
        // 不是（例如拖了个 pdf），光标当场变成「禁止」，比松手后再弹一句「只能插图片」友好。
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (_dropPeekToken != token) return;

            _dropImagesOk = items.OfType<IStorageFile>().Any(f => IsNoteImage(f.Path));
            UpdateImageDropState(e);
        }
        catch
        {
            // 探不出来就维持「可以放」，真放进来再按扩展名筛
        }
    }

    private void CanvasDrop_DragOver(object sender, DragEventArgs e) => UpdateImageDropState(e);

    private void CanvasDrop_DragLeave(object sender, DragEventArgs e)
    {
        _dropImagesOk = null;
        _dropPeekToken = "";
        HideImageDropHint();
    }

    private async void CanvasDrop_Drop(object sender, DragEventArgs e)
    {
        HideImageDropHint();
        _dropImagesOk = null;
        _dropPeekToken = "";

        if (!ImageDropReady) return;

        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

            // 落点要在 await 之前取：await 回来时指针已经抬了，GetPosition 不再可信。
            var view = e.GetPosition(Viewport);
            var page = PageUnderViewPoint(view);
            Point? at = page is null ? null : ToPagePoint(page, view);

            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<IStorageFile>()
                             .Select(f => f.Path)
                             .Where(p => !string.IsNullOrEmpty(p))
                             .ToList();
            if (paths.Count == 0) return;

            var images = paths.Where(IsNoteImage).ToList();
            if (images.Count == 0)
            {
                await ShowMessageAsync("不能插图", "只能把图片拖进来（png / jpg / bmp / gif / tif）。");
                return;
            }

            // 落点在哪一页，当前页就切到哪一页：页码、导出侧栏的「第 N 页」跟着对得上，
            // 不然拖到第 3 页插完，界面还停在原来的页，后面点「删页」会删错。
            if (page is { } target && target.Index != _pageIndex)
            {
                _pageIndex = target.Index;
                if (_active is { } session) session.PageIndex = target.Index;
                UpdatePager();
            }

            for (var i = 0; i < images.Count; i++)
            {
                if (page is { } hit && at is { } drop)
                {
                    // 一次拖好几张时阶梯错开，否则全叠在同一处、看着像只插进了一张
                    await InsertImageAsync(images[i], hit, new Point(drop.X + 24 * i, drop.Y + 24 * i));
                }
                else
                {
                    // 落在灰底 / 页缝上：按「当前页 + 视野中心」的老规矩插
                    await InsertImageAsync(images[i]);
                }
            }

            if (images.Count < paths.Count)
            {
                await ShowMessageAsync("部分文件跳过",
                    $"只支持图片，已跳过 {paths.Count - images.Count} 个文件。");
            }
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("插入图片失败", ex.Message);
        }
    }

    /// <summary>
    /// 拖放过程中的光标与提示。DragOver 每次移动都会来，所以
    /// AcceptedOperation / Caption 必须每次重设——只在 DragEnter 设的话光标会一路闪成「禁止」。
    /// </summary>
    private void UpdateImageDropState(DragEventArgs e)
    {
        if (!ImageDropReady || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            HideImageDropHint();
            return;
        }

        // 探出来「确实不是图片」才拒绝；还没探到（null）先放行
        if (_dropImagesOk == false)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            HideImageDropHint();
            if (e.DragUIOverride is { } no)
            {
                no.Caption = "只能插入图片";
                no.IsCaptionVisible = true;
            }
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is { } ui)
        {
            ui.Caption = "插入图片";
            ui.IsCaptionVisible = true;
            ui.IsContentVisible = true;
        }

        var view = e.GetPosition(Viewport);
        var page = PageUnderViewPoint(view);

        ImageDropHintText.Text = page is null
            ? "松手插到当前页"
            : $"松手插到第 {page.Index + 1} 页";

        ShowImageDropHintAt(view);
    }

    /// <summary>指针底下是哪一页；落在页缝 / 灰底上返回 null。</summary>
    private PageView? PageUnderViewPoint(Point view)
    {
        if (_active is not { } session) return null;

        foreach (var page in session.Pages)
            if (PosInFrame(page, view)) return page;

        return null;
    }

    /// <summary>提示胶囊贴着指针右下角；靠右 / 靠下就翻到另一边，别跑出画布。</summary>
    private void ShowImageDropHintAt(Point view)
    {
        if (!_dropHintShown || ImageDropHint.Visibility != Visibility.Visible)
        {
            ImageDropHint.Visibility = Visibility.Visible;
            _dropHintShown = true;
        }

        var w = ImageDropHint.ActualWidth;
        var h = ImageDropHint.ActualHeight;

        var x = view.X + 18;
        var y = view.Y + 16;

        if (w > 0 && x + w > Viewport.ActualWidth - 8) x = Math.Max(8, view.X - w - 18);
        if (h > 0 && y + h > Viewport.ActualHeight - 8) y = Math.Max(8, view.Y - h - 16);

        ImageDropHintShift.X = x;
        ImageDropHintShift.Y = y;
    }

    private void HideImageDropHint()
    {
        if (!_dropHintShown && ImageDropHint.Visibility == Visibility.Collapsed) return;

        ImageDropHint.Visibility = Visibility.Collapsed;
        _dropHintShown = false;
    }

    /// <summary>
    /// 自检（命令行 <c>--image-drop-probe=图片路径</c>）：验「拖进画布」这条链。
    ///
    /// 真拖放要跨进程灌一份 OLE 拖放数据，探针里造不出来（造不出来就什么都看不见），
    /// 所以这里验它下半段——也就是真正新写的那部分逻辑：
    /// 落点落在哪一页（<see cref="PageUnderViewPoint"/>）、图是不是以落点为中心插进**那一页**、
    /// 落点靠边时有没有夹回页内、一次拖多张有没有错开、存盘回读后还在原来那页。
    /// </summary>
    public async Task ImageDropProbeForTestAsync(string imagePath)
    {
        InkProbe.Log($"DROP-PROBE start src={imagePath} exists={File.Exists(imagePath)}");

        // 自检不碰用户的笔记：新建一本临时笔记，跑完连图片目录一起删掉
        var entry = NoteLibrary.Current.CreateNote(title: "拖图自检-临时", paper: PaperKind.Lined);
        await OpenEntryAsync(entry);

        if (_active is not { } session)
        {
            InkProbe.Log("DROP-PROBE open failed");
            NoteLibrary.Current.DeleteForever(entry);
            return;
        }

        await Task.Delay(700);

        // 两页才验得出「拖到哪一页就插到哪一页」
        if (session.Pages.Count < 2)
            await InsertPageAsync(session, session.Pages.Count, PaperKind.Lined);
        await Task.Delay(500);

        var p0 = session.Pages[0];
        var p1 = session.Pages[Math.Min(1, session.Pages.Count - 1)];

        // ① 落点 → 页：页内一点换成视口坐标，再反查必须还是同一页
        var mid = new Point(p0.W / 2, p0.H / 2);
        var nearCorner = new Point(p1.W * 0.1, p1.H * 0.12);

        var hit0 = PageUnderViewPoint(ToViewPoint(p0, mid));
        var hit1 = PageUnderViewPoint(ToViewPoint(p1, nearCorner));

        InkProbe.Log($"DROP-PROBE target p0={hit0?.Index.ToString() ?? "null"} " +
                     $"p1={hit1?.Index.ToString() ?? "null"} pages={session.Pages.Count} " +
                     $"ok={hit0?.Index == p0.Index && hit1?.Index == p1.Index}");

        // ② 以落点为心插一张（落点取页中心，不该被夹动）
        await InsertImageAsync(imagePath, p0, mid);
        var a = p0.Images.LastOrDefault();

        InkProbe.Log($"DROP-PROBE insert p0 n={p0.Images.Count} " +
                     (a is null
                        ? "img=null"
                        : $"at={a.X:0.#},{a.Y:0.#} want={mid.X:0.#},{mid.Y:0.#} " +
                          $"dw={Math.Abs(a.X - mid.X):0.#} dh={Math.Abs(a.Y - mid.Y):0.#} " +
                          $"w={a.W:0.#} h={a.H:0.#} file={File.Exists(a.FullPath)} " +
                          $"node={p0.ImageNodes.ContainsKey(a)}"));

        // ③ 一次拖两张的阶梯错开（拖放里就是这么加的）
        await InsertImageAsync(imagePath, p0, new Point(mid.X + 24, mid.Y + 24));
        var b = p0.Images.LastOrDefault();

        InkProbe.Log($"DROP-PROBE cascade n={p0.Images.Count} " +
                     (a is null || b is null
                        ? "img=null"
                        : $"dx={b.X - a.X:0.#} dy={b.Y - a.Y:0.#} expect=24,24"));

        // ④ 落点贴着纸角：图不能被摆到纸外面去
        await InsertImageAsync(imagePath, p1, nearCorner);
        var c = p1.Images.LastOrDefault();

        if (c is null)
        {
            InkProbe.Log($"DROP-PROBE clamp page={p1.Index} n={p1.Images.Count} img=null");
        }
        else
        {
            var inside = c.X - c.W / 2 >= -0.5 && c.Y - c.H / 2 >= -0.5
                         && c.X + c.W / 2 <= p1.W + 0.5 && c.Y + c.H / 2 <= p1.H + 0.5;

            InkProbe.Log(
                $"DROP-PROBE clamp page={p1.Index} n={p1.Images.Count} " +
                $"at={c.X:0.#},{c.Y:0.#} left={c.X - c.W / 2:0.#} top={c.Y - c.H / 2:0.#} " +
                $"right={c.X + c.W / 2:0.#} bottom={c.Y + c.H / 2:0.#} " +
                $"pageW={p1.W:0.#} pageH={p1.H:0.#} inside={inside}");
        }

        // ⑤ 拖放目标判定：纸上那个点，XAML 命中测试能沿祖先链走到一个 AllowDrop 的元素吗？
        // 这一步等于替系统跑一遍「松手时把 Drop 交给谁」——真拖放探针造不出来，
        // 但「目标找不找得到」正是最容易坏的一环（AllowDrop 挂错层就整条链哑掉）。
        if (Content is UIElement host)
        {
            var inHost = Viewport.TransformToVisual(host).TransformPoint(ToViewPoint(p0, mid));
            var hits = VisualTreeHelper.FindElementsInHostCoordinates(inHost, host);

            static IEnumerable<DependencyObject> Chain(DependencyObject? start)
            {
                for (var node = start; node is not null; node = VisualTreeHelper.GetParent(node))
                    yield return node;
            }

            var top = hits.FirstOrDefault();
            var chain = Chain(top).ToList();

            // AllowDrop 在 WinUI 里是会往下继承的：纸上那一层 Border 自己也会变成 true。
            // 那不影响结果——DragEnter/Over/Drop 都是冒泡的路由事件，只要祖先链里有
            // Viewport（我们挂了处理器的那个），事件就一定送到。
            var dropTarget = chain.OfType<UIElement>().FirstOrDefault(el => el.AllowDrop);
            var reachesViewport = chain.Any(el => ReferenceEquals(el, Viewport));

            string Name(DependencyObject el) => el switch
            {
                FrameworkElement fe when !string.IsNullOrEmpty(fe.Name) => fe.Name,
                _ => el.GetType().Name
            };

            InkProbe.Log(
                $"DROP-PROBE hittest top={Name(top ?? Viewport)} " +
                $"dropTarget={Name(dropTarget ?? Viewport)} " +
                $"reachesViewport={reachesViewport} " +
                $"chain={string.Join("<", chain.Take(10).Select(Name))} " +
                $"hintCollapsed={ImageDropHint.Visibility == Visibility.Collapsed}");
        }

        // ⑥ 存盘回读：图片得落在原来那页，别全挤到第 1 页去
        await SaveActiveAsync();
        var reloaded = NoteStore.Load(session.Entry.Id);

        InkProbe.Log($"DROP-PROBE save ok pages={reloaded?.Count} " +
                     $"p0={reloaded?.Images.ElementAtOrDefault(0)?.Count ?? -1} " +
                     $"p1={reloaded?.Images.ElementAtOrDefault(1)?.Count ?? -1}");

        // 清理
        await CloseSessionAsync(session);
        NoteLibrary.Current.DeleteForever(entry);
        RefreshLibraryUi();

        InkProbe.Log($"DROP-PROBE cleanup imagesDirLeft={Directory.Exists(ImageLibrary.DirFor(entry.Id))}");
        InkProbe.Log("DROP-PROBE done");
    }
}
