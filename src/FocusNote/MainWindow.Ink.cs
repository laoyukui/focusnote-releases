using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using WinRT;
using Windows.Foundation;
using FocusNote.Services;
using FocusNote.Services.Ink;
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

public sealed partial class MainWindow
{
    // ==================== 套索 ====================

    /// <summary>正在画的套索轨迹（页内坐标）。</summary>
    private readonly List<Point> _lassoPoints = [];

    /// <summary>被圈中的笔画。空表示当前没有选中任何东西。</summary>
    private readonly List<InkStroke> _lassoStrokes = [];

    /// <summary>选中的笔画属于哪一页。</summary>
    private PageView? _lassoOwner;

    private Polyline? _lassoTrail;
    private Rectangle? _lassoBox;
    private Button? _lassoDeleteButton;

    /// <summary>选中框右上角的「美化」按钮，在删除按钮左边一格。</summary>
    private Button? _lassoBeautifyButton;

    /// <summary>
    /// 0.9.41：选中框右上角的「还原手写」按钮。只在圈中了带原笔迹备份的
    /// 美化文字时才摆出来，让用户只退回圈错的那几个字，不必整页还原。
    /// </summary>
    private Button? _lassoRestoreButton;

    /// <summary>
    /// 0.9.65：选中框上的「指定字符」按钮 —— 圈住一段笔迹后，直接指定它是什么字或什么符号。
    ///
    /// <para>自动识别有天花板：Windows 中文手写识别器对快速连笔的单字经常给不出可靠结果。
    /// 与其让用户在「认不准就什么也不做」里干等，不如给一个出口：弹出识别器给的候选
    /// （以及常用数学符号），用户点哪个就是哪个。这样代价只是两次点击，
    /// 换来的是**绝不会把字改错**，而且认不回来的字也有救。</para>
    /// </summary>
    private Button? _lassoCharButton;

    /// <summary>
    /// 0.9.65：圈中的是**已经美化的文字**时，给一颗「改字」——把认错的字换成对的。
    ///
    /// <para>和 <see cref="_lassoCharButton"/> 的区别：那个替换手写笔迹，这个只改文字内容。
    /// 但两者共用同一个候选面板，候选都来自这段笔迹的原笔画（文字对象里存着 ISF 备份）。</para>
    /// </summary>
    private Button? _lassoFixButton;

    /// <summary>
    /// 被圈中的美化文字。和 <see cref="_lassoStrokes"/> 一起构成「选中内容」：
    /// 文字可以整体搬走、也可以整组放大缩小，笔迹只跟着搬。
    /// </summary>
    private readonly List<TextObject> _lassoTexts = [];

    /// <summary>0.9.12：被套索圈中的插入图片，和笔迹 / 文字一起构成「选中内容」。</summary>
    private readonly List<ImageObject> _lassoImages = [];

    /// <summary>
    /// 0.9.19：PDF 页上圈出来的那块区域（页内 DIP，套索多边形的外接矩形）。
    ///
    /// <para>
    /// 为什么要单独记一份：PDF 里的题目是 pdfium 画上去的像素，既不是 <see cref="InkStroke"/>，
    /// 也不是美化文字 <see cref="TextObject"/>，更不是插入图片 —— 三种选中判据一条都命中不了。
    /// 但用户要的就是在题目上圈一下让 AI 解题，所以给 PDF 页一种「虚拟选中」：
    /// 只认框、不搬内容，框住哪儿就取哪儿的图。
    /// </para>
    ///
    /// <para>
    /// 它和三项真实内容可以共存（学生在题目上写了字照样能圈），但一旦它存在，
    /// 移动/缩放/旋转全部禁用 —— 纸上的印刷内容挪不动，让框乱跑只会让人困惑。
    /// </para>
    /// </summary>
    private Rect? _lassoPdfRegion;

    /// <summary>选中框右上角的「AI」按钮（只有 PDF 区域选中才有）。</summary>
    private Button? _lassoAiButton;

    /// <summary>右下角的缩放手柄。</summary>
    private Border? _lassoScaleHandle;

    /// <summary>顶部中央的旋转手柄（只有纯笔画选中才有——文字没有旋转姿态）。</summary>
    private Border? _lassoRotateHandle;

    /// <summary>缩放手柄屏幕上的半径（DIP），跟着页面缩放走。</summary>
    private double _lassoHandleR = 8;

    private double _lassoRotateR = 9;

    /// <summary>正在拖右下角的缩放把手。</summary>
    private bool _lassoScaling;

    /// <summary>正在拖顶部中央的旋转把手。</summary>
    private bool _lassoRotating;

    /// <summary>按下时指针相对框中心的角度（弧度）。旋转角 = 当前角 - 起始角。</summary>
    private double _lassoRotateStart;

    /// <summary>本次旋转手势的累计角度（弧度，顺时针为正）。</summary>
    private double _lassoRotateAngle;

    /// <summary>
    /// 缩放/旋转手势开始时的笔画点快照（每笔一组）。全程从快照重建，
    /// 不做累乘，来回拖也不漂移。
    /// </summary>
    private List<List<InkPoint>> _lassoStrokeBase = [];

    /// <summary>套索缩放/旋转手势开始时的图片几何快照，用于实时预览与抬手重建。</summary>
    private List<ImageObject> _lassoImageBase = [];

    /// <summary>缩放的锚点（选中框左上角）与基准尺寸。</summary>
    private double _lassoAnchorX;
    private double _lassoAnchorY;
    private double _lassoBaseW;
    private double _lassoBaseH;
    private double _lassoScale = 1;

    /// <summary>缩放开始时的文字快照。全程按「快照 × 总比例」算，不做累乘，避免来回拖时漂移。</summary>
    private List<TextObject> _lassoTextBase = [];

    /// <summary>
    /// 0.9.66：选中后横在框上方的浮动工具条。
    ///
    /// <para>以前是散在框右上角的几颗圆钮，只能塞图标；功能加到「美化 / 字符 / 还原 / 改字」
    /// 以后，一排圆点谁也认不出谁，点错了还要撤销。改成一条白色胶囊、每个功能都带字，
    /// 和竞品「指针笔记」选中后的那条一致。</para>
    /// </summary>
    private Border? _lassoToolBar;

    /// <summary>工具条的页面坐标尺寸。建好后量一次存下来，拖动时不必反复 Measure。</summary>
    private double _lassoToolW;
    private double _lassoToolH;

    // 图形工具画完的矩形 / 圆 / 曲线 / 坐标系也走套索选中框存状态；
    // 记住这次选中的是图形，工具条只显示图形名称 + 删除，不出现「美化 / 字符」。
    private bool _lassoIsShapeSelection;
    private string _lassoShapeLabel = "";

    /// <summary>正在搬动选中框。</summary>
    private bool _lassoMoving;

    /// <summary>按下时的指针位置，以及框的起始左上角——移动用的是"起点 + 位移"。</summary>
    private Point _lassoGrab;
    private double _lassoBoxL;
    private double _lassoBoxT;
    private double _lassoBoxStartL;
    private double _lassoBoxStartT;

    /// <summary>套索层上的指针事件。只有笔和鼠标参与，手指留给滚动。</summary>
    private void WireLasso(PageView page)
    {
        var layer = page.Lasso;
        if (layer is null) return;

        layer.PointerPressed += (_, e) => LassoPressed(page, e);
        layer.PointerMoved += (_, e) => LassoMoved(page, e);
        layer.PointerReleased += (_, e) => LassoReleased(page, e);
        layer.PointerCaptureLost += (_, _) =>
        {
            // 拖动被系统打断（切窗口 / 笔离开）：预览的位移没落盘，必须撤回去，
            // 否则笔画停在半路、数据还在原地，下次一刷新就"跳回去"。
            if (_lassoMoving && _lassoOwner is { } moveOwner)
            {
                ResetStrokeMovePreview();
                RenderTexts(moveOwner);
            }
            _lassoMoving = false; _lassoScaling = false; _lassoRotating = false;
        };
    }

    private static bool IsPenOrMouse(PointerRoutedEventArgs e) =>
        e.Pointer.PointerDeviceType is Microsoft.UI.Input.PointerDeviceType.Pen
                                    or Microsoft.UI.Input.PointerDeviceType.Mouse;

    /// <summary>
    /// 点在浮动工具条上（含它里面的所有按钮）。判定比条本身大 4 DIP，笔尖好点。
    ///
    /// <para>0.9.66 之前是遍历每颗圆钮的坐标；现在是整条 Border 一个矩形，
    /// 按在条子里的空隙上也算「按到工具条」，不会顺手把选中清掉。</para>
    /// </summary>
    private bool InLassoButton(Point p)
    {
        if (_lassoToolBar is null) return false;

        var l = Canvas.GetLeft(_lassoToolBar);
        var t = Canvas.GetTop(_lassoToolBar);
        if (double.IsNaN(l) || double.IsNaN(t)) return false;

        var w = _lassoToolW > 0 ? _lassoToolW : _lassoToolBar.ActualWidth;
        var h = _lassoToolH > 0 ? _lassoToolH : _lassoToolBar.ActualHeight;

        var pad = 4 / Math.Max(0.35, PageZoom.ScaleX);

        return p.X >= l - pad && p.X <= l + w + pad
            && p.Y >= t - pad && p.Y <= t + h + pad;
    }

    /// <summary>点在右下角的缩放手柄上。判定半径比视觉大一圈，笔尖好抓。</summary>
    private bool InLassoHandle(Point p)
    {
        if (_lassoScaleHandle is null) return false;

        var l = Canvas.GetLeft(_lassoScaleHandle);
        var t = Canvas.GetTop(_lassoScaleHandle);
        if (double.IsNaN(l) || double.IsNaN(t)) return false;

        var cx = l + _lassoScaleHandle.Width / 2;
        var cy = t + _lassoScaleHandle.Height / 2;

        var dx = p.X - cx;
        var dy = p.Y - cy;
        var r = _lassoHandleR + 8;

        return dx * dx + dy * dy <= r * r;
    }

    /// <summary>点在顶部中央的旋转手柄上。判定半径比视觉大一圈，笔尖好抓。</summary>
    private bool InLassoRotateHandle(Point p)
    {
        if (_lassoRotateHandle is null) return false;

        var l = Canvas.GetLeft(_lassoRotateHandle);
        var t = Canvas.GetTop(_lassoRotateHandle);
        if (double.IsNaN(l) || double.IsNaN(t)) return false;

        var cx = l + _lassoRotateHandle.Width / 2;
        var cy = t + _lassoRotateHandle.Height / 2;

        var dx = p.X - cx;
        var dy = p.Y - cy;
        var r = _lassoRotateR + 8;

        return dx * dx + dy * dy <= r * r;
    }

    /// <summary>
    /// 视口坐标的一下有没有落在选中框 / 手柄 / 按钮上。给图形工具用：
    /// 图形画完即选中（0.4.17），选中态下笔按在框上要交给套索层移动旋转缩放，
    /// 不能同时开画新形状。必须和 LassoPressed 用同一套几何判定。
    /// </summary>
    private bool PressHitsLassoSelection(PageView page, Windows.Foundation.Point view)
    {
        // 1.2.15：PDF 区域与真内容共存后，这里也只看真内容 ——
        // 圈里有字时图形工具下按在框上要交给套索层搬动，不能同时开画新形状。
        if (_lassoOwner != page
            || (_lassoStrokes.Count == 0 && _lassoTexts.Count == 0 && _lassoImages.Count == 0)
            || _lassoBox is null
            || page.Lasso is null) return false;

        Point p;
        try { p = Viewport.TransformToVisual(page.Lasso).TransformPoint(view); }
        catch { return false; }

        if (InLassoButton(p)) return true;
        if (InLassoHandle(p)) return true;
        if (InLassoRotateHandle(p)) return true;

        return p.X >= _lassoBoxL && p.X <= _lassoBoxL + _lassoBox.Width
            && p.Y >= _lassoBoxT && p.Y <= _lassoBoxT + _lassoBox.Height;
    }

    private void LassoPressed(PageView page, PointerRoutedEventArgs e)
    {
        // 笔尾只当橡皮（0.9.66）：套索层是页面里**最先**拿到指针的一层，
        // 不在这里拦，倒转笔身擦字会同时在纸上画出一圈套索，抬手说不定还把圈到的东西选中。
        // 比 page.Frame 上的那一道更早，所以必须自己接管一次（PenTailPointerDown 会防重入）。
        if (PenTailTakeOver(page, e))
        {
            e.Handled = true;
            return;
        }

        // 套索工具下正常圈选；图形工具下（0.4.17 画完即选中）只允许操作已有选中。
        // 1.2.15：只看圈里有没有**真内容**（笔迹/文字/图片）—— PDF 区域与真内容
        // 现在可以共存，圈里有字就照常拖着搬；纯 PDF 区域（没有真内容）纸上的
        // 印刷品挪不动，拖框仍当「重新圈」。按钮点击在 InLassoButton 那关已让过。
        var hasSelection = _lassoOwner == page
                           && (_lassoStrokes.Count > 0 || _lassoTexts.Count > 0 || _lassoImages.Count > 0);
        if (_tool != ToolKind.Lasso && !hasSelection) return;
        if (page.Lasso is not { } layer) return;
        if (!IsPenOrMouse(e)) return;   // 手指仍然用来滚动页面

        var p = e.GetCurrentPoint(layer).Position;

        // 按在右上角那两个圆形按钮上：这里必须让位。
        // 按钮的 Click 要等 PointerReleased 之后才发，如果先在这里 CapturePointer
        // 再 ClearLasso（框和按钮一起被移除），按钮就永远点不到了。
        if (InLassoButton(p)) return;

        // 直线选中态（两端圆圈手柄）：按在直线本身上 = 整条拖动平移。
        // 套索层是页面里最先拿到指针的一层，必须先在这里接住；否则会先跑到下面的
        // ClearLasso + HideSnapHandles，手柄一收就变成「画新套索」了。
        if (ReferenceEquals(_snapPage, page) && TryBeginSnapBodyDrag(page, e))
        {
            e.Handled = true;
            return;
        }
        if (hasSelection && (_lassoStrokes.Count > 0 || _lassoImages.Count > 0)
            && _lassoTexts.Count == 0
            && InLassoRotateHandle(p))
        {
            BeginLassoRotate(p);
            layer.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        // 右下角缩放手柄：有选中就给。文字实时缩放；笔画/图片抬手时按快照重建。
        if (hasSelection
            && (_lassoTexts.Count > 0 || _lassoStrokes.Count > 0 || _lassoImages.Count > 0)
            && InLassoHandle(p))
        {
            BeginLassoScale(p);
            layer.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        // 按在选中框里面 → 搬动这批内容
        if (hasSelection
            && _lassoBox is not null
            && p.X >= _lassoBoxL && p.X <= _lassoBoxL + _lassoBox.Width
            && p.Y >= _lassoBoxT && p.Y <= _lassoBoxT + _lassoBox.Height)
        {
            _lassoMoving = true;
            _lassoGrab = p;
            _lassoBoxStartL = _lassoBoxL;
            _lassoBoxStartT = _lassoBoxT;
            layer.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        // 按在别处：先清掉上一次的选中，再开始新的一圈
        ClearLasso();

        // 上一次选中的是「两端圆圈」的直线（套索圈直线会转成 Snap 手柄）：
        // 按在圆圈和工具条以外时把端点手柄一起收掉，否则会和新一圈的套索框叠在一起。
        if (ReferenceEquals(_snapPage, page)) HideSnapHandles();

        if (_tool != ToolKind.Lasso)
        {
            // 图形选中态点空白 = 只取消选中。不 capture、不标 Handled，
            // 让事件继续冒泡到 Viewport，接着画新形状。
            return;
        }

        _lassoPoints.Clear();
        _lassoPoints.Add(p);

        _lassoTrail = new Polyline
        {
            Stroke = Res("Accent"),
            StrokeThickness = 1.6,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        _lassoTrail.Points.Add(p);
        layer.Children.Add(_lassoTrail);

        layer.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void LassoMoved(PageView page, PointerRoutedEventArgs e)
    {
        if (page.Lasso is not { } layer) return;
        if (!IsPenOrMouse(e)) return;

        var p = e.GetCurrentPoint(layer).Position;

        if (_lassoScaling)
        {
            UpdateLassoScale(p);
            e.Handled = true;
            return;
        }

        if (_lassoRotating)
        {
            UpdateLassoRotate(p);
            e.Handled = true;
            return;
        }

        if (_lassoMoving)
        {
            _lassoBoxL = _lassoBoxStartL + (p.X - _lassoGrab.X);
            _lassoBoxT = _lassoBoxStartT + (p.Y - _lassoGrab.Y);
            if (_lassoBox is not null)
            {
                Canvas.SetLeft(_lassoBox, _lassoBoxL);
                Canvas.SetTop(_lassoBox, _lassoBoxT);
            }
            PositionLassoButtons();

            var dx = _lassoBoxL - _lassoBoxStartL;
            var dy = _lassoBoxT - _lassoBoxStartT;

            // 文字改 Canvas.Left，笔画用 PointTransform 做渲染期平移，
            // 两类内容都实时跟手，拖的时候就能对准位置，抬手才真正落盘。
            PreviewTextMove(page, dx, dy);
            PreviewStrokeMove(dx, dy);

            e.Handled = true;
            return;
        }

        if (_lassoTrail is null) return;

        // 抽稀：每 2 DIP 才记一个点，几千个点会让判定和重绘都变慢
        var last = _lassoPoints[^1];
        if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) < 2) return;

        _lassoPoints.Add(p);
        _lassoTrail.Points.Add(p);
        e.Handled = true;
    }

    private void LassoReleased(PageView page, PointerRoutedEventArgs e)
    {
        if (page.Lasso is not { } layer) return;
        if (!IsPenOrMouse(e)) return;

        if (_lassoScaling)
        {
            _lassoScaling = false;
            layer.ReleasePointerCapture(e.Pointer);
            ApplyLassoScale(page);
            e.Handled = true;
            return;
        }

        if (_lassoRotating)
        {
            layer.ReleasePointerCapture(e.Pointer);
            ApplyLassoRotate(page);
            e.Handled = true;
            return;
        }

        if (_lassoMoving)
        {
            _lassoMoving = false;
            layer.ReleasePointerCapture(e.Pointer);
            // 先撤掉渲染期预览，再按框位移重建真笔迹，避免预览矩阵被叠进新笔迹。
            ResetStrokeMovePreview();
            ApplyLassoMove(page);
            e.Handled = true;
            return;
        }

        if (_lassoTrail is null) return;

        if (_lassoPoints.Count < 8)
        {
            // 点一下就抬手：当成"取消选中"
            ClearLasso();
            e.Handled = true;
            return;
        }

        _lassoPoints.Add(_lassoPoints[0]);   // 首尾闭合，判定用
        SelectInLasso(page);
        e.Handled = true;
    }

    /// <summary>
    /// 把圈里的内容挑出来：笔画按「多数点落在圈内」判，文字按「框上有 3/5 的采样点在圈内」判。
    ///
    /// 文字也得能选——美化过的行已经不是笔迹了，只能靠几何框判，
    /// 否则用户圈住一行打印体字什么都不会发生。
    /// </summary>
    private void SelectInLasso(PageView page)
    {
        _lassoStrokes.Clear();
        _lassoTexts.Clear();
        _lassoImages.Clear();
        _lassoPdfRegion = null;

        // 1.2.15：PDF 页上圈中笔迹的门槛放宽。原先一律要求「一半以上的点在圈内」，
        // 圈字时只要圈得紧一点（撇捺伸出圈外）就判不中，结果明明圈住了字却只给
        // AI 解题、搬不动。PDF 页现在只要一笔有 2 个点落在圈内就算圈到；反正
        // 1.2.15 起 PDF 区域与真内容共存，判中了也不会挤掉 AI 解题按钮。
        // 非 PDF 页维持老门槛，避免普通笔记本上误选。
        var pdfPage = PdfOfPage(page) is not null;
        if (page.Container is { } container)
        {
            foreach (var stroke in container.GetStrokes())
            {
                var points = stroke.GetInkPoints();
                if (points.Count == 0) continue;

                var inside = 0;
                foreach (var ip in points)
                {
                    if (PointInPolygon(ip.Position, _lassoPoints)) inside++;
                }

                var need = pdfPage ? Math.Min(points.Count, 2) : (points.Count + 1) / 2;
                if (inside >= need) _lassoStrokes.Add(stroke);
            }
        }

        foreach (var text in page.Texts)
            if (TextInLasso(text)) _lassoTexts.Add(text);

        // 0.9.12：插入的图片也能被套索圈中。图片不是笔画，只能靠几何框判，
        // 所以和文字一样用「四角 + 中心」抽样；四角已经是算过旋转的页面坐标。
        foreach (var image in page.Images)
            if (ImageInLasso(image)) _lassoImages.Add(image);

        // 0.9.19：PDF 页额外认一块「纸上的区域」。三项全空也照样算选中 ——
        // 否则在题目上圈一圈什么都不会发生，而那恰恰是用户最想圈的东西。
        //
        // 1.2.15：PDF 区域与真实内容**共存**，不再二选一。
        // 0.9.84 曾把两者互斥：圈到墨迹就不给 AI 解题，没圈到墨迹就不给移动/缩放。
        // 但学生在 PDF 上写过字以后，「圈住整道题让 AI 解」和「圈住自己写的字
        // 搬走/放大」是两种都很常见的意图，而且同一个圈里往往两样都有。
        // 现在 PDF 页照常记下圈出来的纸面区域（AI 取图用），圈到的笔迹/文字/图片
        // 照常选中（移动/缩放/美化用），工具条上两颗按钮同时出现，各管各的。
        var hasRealContent = _lassoStrokes.Count > 0 || _lassoTexts.Count > 0 || _lassoImages.Count > 0;
        _lassoPdfRegion = PdfRegionFromLasso(page);

        InkProbe.Log($"LASSO-SELECT doc={page.IsDocPage} strokes={_lassoStrokes.Count} "
                     + $"texts={_lassoTexts.Count} imgs={_lassoImages.Count} "
                     + $"pdfRegion={(_lassoPdfRegion is { } rg ? $"{rg.Width:F0}x{rg.Height:F0}" : "null")}");

        // 直线（图形工具画的实线 / 虚线直线、一笔成型变直的直线）：用套索圈中后不走
        // 矩形套索框，而是转成和「一笔成型」同一套 SnapShape(Line) 端点手柄 ——
        // 只在两端出现两颗圆圈，按住任意一颗拖动即可绕另一端旋转 + 缩放。
        if (_lassoStrokes.Count > 0 && _lassoTexts.Count == 0 && _lassoImages.Count == 0
            && TryGetSelectedLine(_lassoStrokes, out var lineShape))
        {
            var lineStrokes = _lassoStrokes.ToList();
            ClearLasso();
            ShowSnapHandles(page, lineShape, lineStrokes, page.Index, ActiveLayerId(page),
                            autoHide: false);
            InkProbe.Log($"LASSO line->snap endpoints=({lineShape.Vertices[0].X:F0},"
                         + $"{lineShape.Vertices[0].Y:F0})-({lineShape.Vertices[1].X:F0},"
                         + $"{lineShape.Vertices[1].Y:F0}) dashed={lineShape.Dashed}");
            return;
        }

        if (!hasRealContent && _lassoPdfRegion is null)
        {
            ClearLasso();
            return;
        }

        _lassoOwner = page;

        // PDF 区域选中时，框就是用户圈出来的那块纸。别再跟笔迹求并集：
        // 笔迹端点常压在圈线上，BoundingRect 会往外溢，框会莫名其妙大一圈。
        if (_lassoPdfRegion is { } region)
        {
            ShowLassoBox(page, region.Left, region.Top, region.Right, region.Bottom);
            return;
        }

        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        foreach (var s in _lassoStrokes)
        {
            var rect = s.BoundingRect;
            l = Math.Min(l, rect.Left);
            t = Math.Min(t, rect.Top);
            r = Math.Max(r, rect.Right);
            b = Math.Max(b, rect.Bottom);
        }

        foreach (var text in _lassoTexts)
        {
            l = Math.Min(l, text.X);
            t = Math.Min(t, text.Y);
            r = Math.Max(r, text.X + text.BoxWidth);
            b = Math.Max(b, text.Y + text.BoxHeight);
        }

        foreach (var image in _lassoImages)
            for (var i = 0; i < 4; i++)
            {
                var c = image.Corner(i);
                l = Math.Min(l, c.X);
                t = Math.Min(t, c.Y);
                r = Math.Max(r, c.X);
                b = Math.Max(b, c.Y);
            }

        ShowLassoBox(page, l, t, r, b);
    }

    /// <summary>
    /// 套索圈中的笔画是不是「一条直线」：图形工具的实线 / 虚线直线、一笔成型变直的直线
    /// （直尺直线同理）都满足「所有采样点严格落在同一直线上」。
    /// 三角 / 圆 / 矩形 / 曲线 / 手写笔画总有偏离直线的点，过不了 0.9 DIP 的容差。
    /// 多条短笔迹共线 = 图形工具的虚线直线（<see cref="SnapShape.Dashed"/> = true）。
    /// </summary>
    private static bool TryGetSelectedLine(List<InkStroke> strokes, out SnapShape shape)
    {
        shape = null!;
        if (strokes.Count == 0) return false;

        var pts = new List<Point>();
        foreach (var st in strokes)
        {
            var inkPts = st.GetInkPoints();
            if (inkPts.Count == 0) continue;
            foreach (var ip in inkPts) pts.Add(ip.Position);
        }
        if (pts.Count < 2) return false;

        // 最远点对 = 直线的两个端点（不需要知道点串顺序，虚线的多段短笔迹也能拼）
        static double Dist2(Point a, Point b)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        var seed = pts[0];
        var a = seed;
        var far = -1.0;
        foreach (var p in pts)
        {
            var d = Dist2(seed, p);
            if (d > far) { far = d; a = p; }
        }
        var b = a;
        far = -1.0;
        foreach (var p in pts)
        {
            var d = Dist2(a, p);
            if (d > far) { far = d; b = p; }
        }

        var len = Math.Sqrt(far);
        if (len < 8) return false;

        var ux = (b.X - a.X) / len;
        var uy = (b.Y - a.Y) / len;
        const double tol = 0.9;
        foreach (var p in pts)
        {
            var vx = p.X - a.X;
            var vy = p.Y - a.Y;
            // 到直线的垂距 + 保证不跑到两端点之外
            if (Math.Abs(vx * uy - vy * ux) > tol) return false;
            var along = vx * ux + vy * uy;
            if (along < -tol || along > len + tol) return false;
        }

        shape = new SnapShape
        {
            Kind = SnapKind.Line,
            Closed = false,
            C = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2),
            Vertices = [a, b],
            // 一条连续笔迹 → 实线；图形工具虚线按弧长切成多段短笔迹 → 虚线
            Dashed = strokes.Count > 1
        };
        return true;
    }

    /// <summary>
    /// 文字框有没有被圈住：抽样四个角加中心，过半在圈里就算。
    ///
    /// 只判中心不够用——圈住一整行字时，中心那个点可能恰好落在套索的缝隙里；
    /// 只判四角也不够，细长的行框四角很容易压在圈外。
    /// </summary>
    private bool TextInLasso(TextObject text)
    {
        var w = text.BoxWidth;
        var h = text.BoxHeight;

        Span<Point> samples =
        [
            new Point(text.X, text.Y),
            new Point(text.X + w, text.Y),
            new Point(text.X, text.Y + h),
            new Point(text.X + w, text.Y + h),
            new Point(text.X + w / 2, text.Y + h / 2)
        ];

        var hits = 0;
        foreach (var p in samples)
            if (PointInPolygon(p, _lassoPoints)) hits++;

        return hits >= 3;
    }

    /// <summary>
    /// 图片有没有被圈住：四个角（已按旋转算好）+ 中心，过半在圈里就算。
    /// 和文字同一套判据，圈整张图时中心点常落在套索缝隙里，只判中心会漏。
    /// </summary>
    private bool ImageInLasso(ImageObject image)
    {
        Span<Point> samples =
        [
            image.Corner(0), image.Corner(1), image.Corner(2), image.Corner(3),
            new Point(image.X, image.Y)
        ];

        var hits = 0;
        foreach (var p in samples)
            if (PointInPolygon(p, _lassoPoints)) hits++;

        return hits >= 3;
    }

    /// <summary>
    /// 0.9.19：套索圈在 PDF 页上时，把圈出来的那块纸算成一个可选中区域。
    /// 返回 null 表示这页不是 PDF、或者圈得太小（笔尖点一下也会走这条路）。
    /// </summary>
    private Rect? PdfRegionFromLasso(PageView page)
    {
        if (PdfOfPage(page) is null) return null;

        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        foreach (var p in _lassoPoints)
        {
            l = Math.Min(l, p.X);
            t = Math.Min(t, p.Y);
            r = Math.Max(r, p.X);
            b = Math.Max(b, p.Y);
        }

        if (l > r || t > b) return null;

        // 套索可能画到纸外面（页与页之间有缝），夹回页面内 ——
        // 否则交给 pdfium 的是负偏移，渲出来一片白
        l = Math.Clamp(l, 0, page.W);
        t = Math.Clamp(t, 0, page.H);
        r = Math.Clamp(r, 0, page.W);
        b = Math.Clamp(b, 0, page.H);

        // 太小的一块多半是笔尖误触或随手一划，不当选中 ——
        // 不然随便点一下都会冒出个 AI 按钮
        if (r - l < 16 || b - t < 16) return null;

        return new Rect(l, t, r - l, b - t);
    }

    /// <summary>
    /// 这一页对应的 PDF 文档；不是 PDF 页就返回 null。
    ///
    /// PDF 笔记的页号与 PDF 页号严格一一对应（建页、渲染、导出都按 index 直接用），
    /// 所以 page.Index 可以直接当 pdfium 的页号，不需要额外的映射表。
    /// </summary>
    private PdfDocument? PdfOfPage(PageView page)
    {
        if (_active is not { } session || session.Doc is not { } doc) return null;
        if (!session.Pages.Contains(page)) return null;
        return page.Index >= 0 && page.Index < doc.PageCount ? doc : null;
    }

    /// <summary>射线法：从点向右发一条水平线，数它穿过多边形边几次。</summary>
    private static bool PointInPolygon(Point p, List<Point> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];

            // 只统计跨过 p.Y 的那条边，顺带避开 b.Y - a.Y 为 0 的除零
            if ((a.Y > p.Y) != (b.Y > p.Y) &&
                p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private void ShowLassoBox(PageView page, double l, double t, double r, double b)
    {
        if (page.Lasso is not { } layer) return;

        // 缩放结束会重新画一次框，旧的必须摘掉，否则框和工具条会一层层叠上去
        if (_lassoBox is not null) layer.Children.Remove(_lassoBox);
        if (_lassoToolBar is not null) layer.Children.Remove(_lassoToolBar);
        if (_lassoScaleHandle is not null) layer.Children.Remove(_lassoScaleHandle);
        if (_lassoRotateHandle is not null) layer.Children.Remove(_lassoRotateHandle);

        _lassoBox = null;
        _lassoToolBar = null;
        _lassoToolW = 0;
        _lassoToolH = 0;
        _lassoDeleteButton = null;
        _lassoBeautifyButton = null;
        _lassoCharButton = null;
        _lassoFixButton = null;
        _lassoRestoreButton = null;
        _lassoAiButton = null;
        _lassoScaleHandle = null;
        _lassoRotateHandle = null;

        if (_lassoTrail is not null)
        {
            layer.Children.Remove(_lassoTrail);
            _lassoTrail = null;
        }

        // 留白跟着缩放走：放大到 260% 看细节时，固定 8 DIP 的留白会显得特别宽
        var zoom = Math.Max(0.35, PageZoom.ScaleX);
        var pad = 8 / zoom;

        _lassoBoxL = l - pad;
        _lassoBoxT = t - pad;
        var w = r - l + pad * 2;
        var h = b - t + pad * 2;

        var accent = Res("Accent");

        _lassoBox = new Rectangle
        {
            Width = w,
            Height = h,
            Stroke = accent,
            StrokeThickness = SelectionFrameThickness / zoom,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            RadiusX = 6 / zoom,
            RadiusY = 6 / zoom,
            Fill = new SolidColorBrush(Color.FromArgb(0x12, 0x62, 0x56, 0xE8)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_lassoBox, _lassoBoxL);
        Canvas.SetTop(_lassoBox, _lassoBoxT);
        layer.Children.Add(_lassoBox);

        // 浮动工具条（0.9.66）：视觉尺寸固定 26 DIP 高。套索层是跟着页面缩放的，
        // 尺寸必须除回 zoom，否则放大到 300% 时这条工具条会变成一块盖住半页的白板。
        var shrink = 1 / zoom;

        var hasRealContent = _lassoStrokes.Count > 0 || _lassoTexts.Count > 0 || _lassoImages.Count > 0;

        var rows = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2 * shrink,
            VerticalAlignment = VerticalAlignment.Center
        };

        void AddSep()
        {
            if (rows.Children.Count == 0) return;

            rows.Children.Add(new Border
            {
                Width = 1 * shrink,
                Height = 16 * shrink,
                Background = new SolidColorBrush(LassoBarLine),
                Margin = new Thickness(3 * shrink, 0, 3 * shrink, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (_lassoIsShapeSelection)
        {
            // 图形工具画完即选中：和一笔成型的图形选中条完全同一套视觉与动作。
            rows.Children.Add(SelectionBarLabel(
                _lassoShapeLabel.Length > 0 ? _lassoShapeLabel : "图形", shrink));
        }
        else
        {
            // 只能对笔迹用的两个：选中的全是文字/图片时没有意义，干脆不放。
            if (_lassoStrokes.Count > 0)
            {
                var beautify = LassoBarButton("美化", shrink, LassoBarKind.Primary,
                    "美化为印刷体（认不准的字会自动跳过）", _ => BeautifyLassoSelection(), "\uF593");
                _lassoBeautifyButton = beautify;
                rows.Children.Add(beautify);

                // 0.9.65：「指定字符」。自动美化认不准时（连笔单字最常见），
                // 圈住它点这里 —— 弹出识别器给的候选和常用数学符号，点哪个是哪个。
                // 和「美化」分开摆是故意的：美化是「你替我决定」，这个是「我自己决定」。
                var pick = LassoBarButton("字符", shrink, LassoBarKind.Normal,
                    "指定成某个字或符号", b => ShowCharPicker(b), "\uF7E5");
                _lassoCharButton = pick;
                rows.Children.Add(pick);
            }

            // 0.9.41：圈中的美化文字带原笔迹备份时，给「还原」和「改字」。
            // 某一行手写字和印刷字挤在一起、或者个别字认错了，圈住它改一颗字 / 退回手写
            // 就够了，不必整页「还原为手写」，更不用把整行全删了重写。
            if (_lassoTexts.Any(t => t.Strokes is { Length: > 0 }))
            {
                var restore = LassoBarButton("还原", shrink, LassoBarKind.Normal,
                    "把圈中的字还原为手写", _ => RestoreLassoTexts(), "\uF19A");
                _lassoRestoreButton = restore;
                rows.Children.Add(restore);

                var fix = LassoBarButton("改字", shrink, LassoBarKind.Normal,
                    "这个字认错了，换一个", b => ShowCharFixer(b), "\uF3DE");
                _lassoFixButton = fix;
                rows.Children.Add(fix);
            }

            // 0.9.19：PDF 区域选中 → 给「AI 解题」。用文字不用字体图标：
            // FluentIcons 里没合适的字形，渲成空白钮就白做了。
            if (_lassoPdfRegion is not null)
            {
                var ai = LassoBarButton("AI 解题", shrink, LassoBarKind.Primary,
                    "让 AI 解这道题", _1 => { _ = RunAiSolveAsync(); }, "\uEE38");
                _lassoAiButton = ai;
                rows.Children.Add(ai);
            }
        }

        // PDF 区域选中时，纸上印刷的题目是删不掉的。没有真实内容就干脆不给删除 ——
        // 给一颗点了没反应的按钮，比不给更让人困惑。
        if (hasRealContent)
        {
            AddSep();

            var del = LassoBarButton("删除", shrink, LassoBarKind.Danger,
                _lassoTexts.Count > 0 || _lassoImages.Count > 0 ? "删除选中的内容" : "删除选中的笔迹",
                _ => DeleteLassoSelection(), "\uF34D");
            _lassoDeleteButton = del;
            rows.Children.Add(del);
        }

        if (rows.Children.Count > 0)
        {
            _lassoToolBar = MakeSelectionBar(rows, shrink);

            layer.Children.Add(_lassoToolBar);

            // 量一次尺寸（定位全靠它）。之后拖动只改 Canvas.Left/Top，不再 Measure。
            _lassoToolBar.Measure(new Windows.Foundation.Size(double.PositiveInfinity,
                                                             double.PositiveInfinity));
            _lassoToolW = _lassoToolBar.DesiredSize.Width;
            _lassoToolH = _lassoToolBar.DesiredSize.Height;
        }

        // 右下角缩放手柄：有选中内容就给（文字实时缩放；笔画抬手重建，
        // 0.4.17 起用户明确要求笔画也能缩放，拖动时只有框在动，抬手笔画到位）。
        // 1.2.15：PDF 区域与真内容共存后不再挡手柄 —— 缩放只作用于圈中的
        // 笔迹/文字，纸上的印刷题不受影响，AI 按钮仍按原来的圈取图。
        if (_lassoTexts.Count > 0 || _lassoStrokes.Count > 0 || _lassoImages.Count > 0)
        {
            var hr = SelectionHandleRadius * shrink;
            _lassoHandleR = hr;

            _lassoScaleHandle = new Border
            {
                Width = hr * 2,
                Height = hr * 2,
                CornerRadius = new CornerRadius(hr),
                Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                BorderBrush = accent,
                BorderThickness = new Thickness(2 * shrink),
                IsHitTestVisible = false,
                Child = new Border
                {
                    Width = hr * 0.7,
                    Height = hr * 0.7,
                    CornerRadius = new CornerRadius(hr * 0.35),
                    Background = accent,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            ToolTipService.SetToolTip(_lassoScaleHandle, "拖动放大缩小");
            layer.Children.Add(_lassoScaleHandle);
        }

        // 顶部中央旋转手柄：笔画 / 图片可以旋转（文字没有旋转姿态，混选时转了也不跟）。
        if (_lassoTexts.Count == 0 && (_lassoStrokes.Count > 0 || _lassoImages.Count > 0))
        {
            var rr = (SelectionHandleRadius + 1.5) * shrink;
            _lassoRotateR = rr;

            _lassoRotateHandle = new Border
            {
                Width = rr * 2,
                Height = rr * 2,
                CornerRadius = new CornerRadius(rr),
                Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                BorderBrush = accent,
                BorderThickness = new Thickness(2 * shrink),
                IsHitTestVisible = false,
                Child = new FontIcon
                {
                    Glyph = "\uE7AD",          // rotate
                    FontSize = rr * 1.1,
                    FontFamily = IconFontFamily,
                    Foreground = accent
                },
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            ToolTipService.SetToolTip(_lassoRotateHandle, "拖动旋转");
            layer.Children.Add(_lassoRotateHandle);
        }

        PositionLassoButtons();
    }

    // ==================== 统一选中视觉（套索 / 图形工具 / 一笔成型共用） ====================
    // 纸面恒白（深色主题也不变），所以选中框、手柄与工具条用固定的一套浅底深字，不跟主题走。
    private const double SelectionFrameThickness = 1.6;
    private const double SelectionHandleRadius = 8.5;

    private static readonly Color LassoBarInk = Color.FromArgb(0xFF, 0x2B, 0x2F, 0x38);
    private static readonly Color LassoBarAccentInk = Color.FromArgb(0xFF, 0x4B, 0x40, 0xD6);
    private static readonly Color LassoBarAccentWash = Color.FromArgb(0xFF, 0xEE, 0xEC, 0xFD);
    private static readonly Color LassoBarDangerInk = Color.FromArgb(0xFF, 0xA9, 0x32, 0x26);
    private static readonly Color LassoBarDangerWash = Color.FromArgb(0xFF, 0xFB, 0xED, 0xEA);
    private static readonly Color LassoBarLine = Color.FromArgb(0xFF, 0xE4, 0xE3, 0xEC);
    private static readonly Color LassoBarHover = Color.FromArgb(0xFF, 0xF1, 0xF2, 0xF5);
    private static readonly Color LassoBarSurface = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
    private static readonly Color LassoBarBorder = Color.FromArgb(0xFF, 0xE4, 0xE3, 0xEC);
    private static readonly Color LassoBarLabelWash = Color.FromArgb(0xFF, 0xF6, 0xF5, 0xFE);

    private enum LassoBarKind { Normal, Primary, Danger }

    /// <summary>统一的选中浮动工具条外壳：白底、圆角 12、细描边、内边距 4（视觉高度约 38 DIP）。</summary>
    private static Border MakeSelectionBar(StackPanel rows, double shrink) => new()
    {
        Background = new SolidColorBrush(LassoBarSurface),
        BorderBrush = new SolidColorBrush(LassoBarBorder),
        BorderThickness = new Thickness(1 * shrink),
        CornerRadius = new CornerRadius(12 * shrink),
        Padding = new Thickness(4 * shrink),
        Child = rows
    };

    /// <summary>图形选中时工具条左侧的类型标签（矩形 / 圆 / 直线…）。</summary>
    private static Border SelectionBarLabel(string text, double shrink) => new()
    {
        Height = 28 * shrink,
        Padding = new Thickness(10 * shrink, 0, 10 * shrink, 0),
        CornerRadius = new CornerRadius(8 * shrink),
        Background = new SolidColorBrush(LassoBarLabelWash),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12.5 * shrink,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(LassoBarAccentInk),
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    /// <summary>
    /// 工具条上的一颗按钮（Fluent 图标 + 文字），视觉尺寸固定：高 28 DIP、字号 12.5。
    /// 传进来的 <paramref name="shrink"/> 是 1/zoom —— 选中层跟着页面缩放，所有尺寸都得除回去。
    ///
    /// <para><paramref name="click"/> 收按钮自己当参数：「字符 / 改字」弹出的候选面板要
    /// 以按钮为锚点定位。用 lambda 捕获局部变量不行 —— 那时按钮变量还没赋值。</para>
    /// </summary>
    private Button LassoBarButton(string label, double shrink, LassoBarKind kind,
                                  string tip, Action<Button> click, string glyph = "")
    {
        var ink = kind switch
        {
            LassoBarKind.Primary => LassoBarAccentInk,
            LassoBarKind.Danger => LassoBarDangerInk,
            _ => LassoBarInk
        };
        var fill = kind switch
        {
            LassoBarKind.Primary => LassoBarAccentWash,
            LassoBarKind.Danger => LassoBarDangerWash,
            _ => Color.FromArgb(0, 0, 0, 0)
        };
        var hover = kind switch
        {
            LassoBarKind.Primary => Color.FromArgb(0xFF, 0xE4, 0xE1, 0xFB),
            LassoBarKind.Danger => Color.FromArgb(0xFF, 0xF6, 0xE1, 0xDD),
            _ => LassoBarHover
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5 * shrink,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(glyph))
        {
            content.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontFamily = IconFontFamily,
                FontSize = 14 * shrink,
                Foreground = new SolidColorBrush(ink),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12.5 * shrink,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ink),
            VerticalAlignment = VerticalAlignment.Center
        });

        var button = new Button
        {
            Height = 28 * shrink,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(string.IsNullOrEmpty(glyph) ? 11 * shrink : 9 * shrink, 0,
                                    string.IsNullOrEmpty(glyph) ? 11 * shrink : 10 * shrink, 0),
            CornerRadius = new CornerRadius(8 * shrink),
            Background = new SolidColorBrush(fill),
            BorderThickness = new Thickness(0),
            UseSystemFocusVisuals = false,
            Content = content
        };
        button.PointerEntered += (_, _) => button.Background = new SolidColorBrush(hover);
        button.PointerExited += (_, _) => button.Background = new SolidColorBrush(fill);
        button.PointerCaptureLost += (_, _) => button.Background = new SolidColorBrush(fill);

        ToolTipService.SetToolTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => click(button);

        return button;
    }

    /// <summary>
    /// 摆工具条：横在选中框正上方、水平居中；框贴着页顶放不下时挪到框下方，
    /// 下方也没地方就压进框内上沿。右下角缩放手柄、顶部旋转手柄照旧贴角。
    /// </summary>
    private void PositionLassoButtons()
    {
        if (_lassoBox is null) return;

        var right = _lassoBoxL + _lassoBox.Width;
        var bottom = _lassoBoxT + _lassoBox.Height;
        var zoom = Math.Max(0.35, PageZoom.ScaleX);

        var gap = 8 / zoom;
        var edge = 6 / zoom;

        if (_lassoToolBar is { } bar)
        {
            var w = Math.Max(1, _lassoToolW);
            var h = Math.Max(1, _lassoToolH);

            // 居中于选中框。工具条比框宽是常态（圈住一个字也一样），居中看着最像「浮在内容上」。
            var left = _lassoBoxL + (_lassoBox.Width - w) / 2;

            // 别跑出纸外：纸外是背景色，工具条会飘在两页之间的缝上，看起来像坏了。
            var pageW = _lassoOwner?.W ?? 0;
            if (pageW > w + edge * 2) left = Math.Clamp(left, edge, pageW - w - edge);

            // 顶部有旋转手柄时把工具条再抬高一截，避免压住旋转按钮
            var rotateExtra = _lassoRotateHandle is { } rot ? rot.Height + gap : 0;
            var top = _lassoBoxT - h - gap - rotateExtra;
            if (top < edge)
            {
                // 框离页顶太近：放到框下面。下面也放不下就压在框内上沿（宁可盖住一点内容）
                var below = bottom + gap;
                var pageH = _lassoOwner?.H ?? 0;
                top = pageH <= 0 || below + h <= pageH - edge ? below : _lassoBoxT + gap;
            }

            Canvas.SetLeft(bar, left);
            Canvas.SetTop(bar, top);
        }

        if (_lassoScaleHandle is { } handle)
        {
            Canvas.SetLeft(handle, right - handle.Width / 2);
            Canvas.SetTop(handle, bottom - handle.Height / 2);
        }

        if (_lassoRotateHandle is { } rotate)
        {
            Canvas.SetLeft(rotate, _lassoBoxL + _lassoBox.Width / 2 - rotate.Width / 2);
            Canvas.SetTop(rotate, _lassoBoxT - rotate.Height - 8 / zoom);
        }
    }

    /// <summary>搬动结束：这时才真正重建笔画、改文字的页内坐标。拖动过程中只挪虚线框。</summary>
    private void ApplyLassoMove(PageView page)
    {
        var dx = _lassoBoxL - _lassoBoxStartL;
        var dy = _lassoBoxT - _lassoBoxStartT;
        if (Math.Abs(dx) < 0.4 && Math.Abs(dy) < 0.4) return;

        var oldStrokes = _lassoStrokes.ToList();
        var moved = new List<InkStroke>(oldStrokes.Count);

        if (page.Container is { } container && oldStrokes.Count > 0)
        {
            foreach (var stroke in oldStrokes) moved.Add(ShiftStroke(stroke, dx, dy));

            RemoveStrokes(container, oldStrokes);
            container.AddStrokes(moved);

            _lassoStrokes.Clear();
            _lassoStrokes.AddRange(moved);
        }

        // 文字：换成新实例（旧对象留给撤销栈），坐标直接加位移
        var oldTexts = _lassoTexts.ToList();
        var newTexts = new List<TextObject>(oldTexts.Count);

        foreach (var t in oldTexts)
        {
            var shot = t.Clone();
            shot.X += dx;
            shot.Y += dy;
            newTexts.Add(shot);
        }

        if (newTexts.Count > 0)
        {
            foreach (var t in oldTexts) page.Texts.Remove(t);
            page.Texts.AddRange(newTexts);
            RenderTexts(page);

            _lassoTexts.Clear();
            _lassoTexts.AddRange(newTexts);
        }

        // 0.9.12：圈中的图片跟着框一起平移。图片对象是就地改的（撤销栈里
        // 放同一个引用 + 几何快照），和文字「换成新实例」的做法不同。
        var oldImages = _lassoImages.ToList();
        var imageChanges = new List<ImageChange>(oldImages.Count);
        foreach (var img in oldImages)
        {
            var shot = img.Clone();
            img.X += dx;
            img.Y += dy;
            imageChanges.Add(new ImageChange(img, shot, img.Clone()));
            UpdateImageElement(page, img);
        }

        if (moved.Count == 0 && newTexts.Count == 0 && oldImages.Count == 0) return;

        Record(new UndoStep
        {
            Page = page.Index,
            LayerId = ActiveLayerId(page),
            Added = moved,
            Removed = oldStrokes,
            TextRemoved = oldTexts,
            TextAdded = newTexts,
            ImageChanges = imageChanges
        });
        MarkDirty(page.Index);

        // 框已经跟着指针走到了新位置，这里只需要挪按钮和手柄
        PositionLassoButtons();
    }

    /// <summary>拖动过程中让文字跟着框走（只改 Canvas 位置，不动数据）。</summary>
    private void PreviewTextMove(PageView page, double dx, double dy)
    {
        foreach (var t in _lassoTexts)
        {
            if (!page.TextNodes.TryGetValue(t, out var node)) continue;
            Canvas.SetLeft(node, t.X + dx);
            Canvas.SetTop(node, t.Y + t.FontSize * 0.05 + dy);
        }
    }

    /// <summary>
    /// 拖动过程中让笔画跟着框走。以前只有虚线框和文字实时跟手，笔画要等抬手
    /// 才重建（理由是每帧重建太贵），画坐标系这种纯笔画对象时就像"框走了图没走"，
    /// 没法对准位置。InkStroke.PointTransform 是渲染期的仿射矩阵，直接改它就能
    /// 实时平移，不碰点位数据，也不进撤销栈；抬手时 ApplyLassoMove 再按原始点位
    /// + 框位移重建真笔迹，结果和以前完全一样。
    /// </summary>
    private void PreviewStrokeMove(double dx, double dy)
    {
        var m = System.Numerics.Matrix3x2.CreateTranslation((float)dx, (float)dy);
        foreach (var stroke in _lassoStrokes) stroke.PointTransform = m;
    }

    /// <summary>撤掉拖动预览，让笔画回到点位数据所在的真实位置。</summary>
    private void ResetStrokeMovePreview()
    {
        foreach (var stroke in _lassoStrokes)
            stroke.PointTransform = System.Numerics.Matrix3x2.Identity;
    }

    // ==================== 套索缩放 ====================

    private void BeginLassoScale(Point p)
    {
        _lassoScaling = true;
        _lassoScale = 1;

        // 锚点 = 选中框左上角：缩放时它不动，字往右下长
        _lassoAnchorX = _lassoBoxL;
        _lassoAnchorY = _lassoBoxT;
        _lassoBaseW = Math.Max(4, _lassoBox?.Width ?? 4);
        _lassoBaseH = Math.Max(4, _lassoBox?.Height ?? 4);

        _lassoTextBase = _lassoTexts.Select(t => t.Clone()).ToList();
        _lassoStrokeBase = _lassoStrokes.Select(st => st.GetInkPoints().ToList()).ToList();
        _lassoImageBase = _lassoImages.Select(img => img.Clone()).ToList();

        InkProbe.Log($"LASSO scale begin texts={_lassoTexts.Count} strokes={_lassoStrokes.Count} "
                     + $"imgs={_lassoImages.Count} "
                     + $"base={_lassoBaseW:F0}x{_lassoBaseH:F0} at=({_lassoAnchorX:F0},{_lassoAnchorY:F0})");
    }

    /// <summary>拖手柄：按「指针相对锚点的比例」算缩放，实时改字号，抬手才落数据。</summary>
    private void UpdateLassoScale(Point p)
    {
        var w = p.X - _lassoAnchorX;
        var h = p.Y - _lassoAnchorY;

        // 两个方向取大的那个：往右下拖，横向纵向哪个先到就用哪个，
        // 不会出现「拖了很远还是不变大」
        var raw = Math.Max(w / _lassoBaseW, h / _lassoBaseH);

        // 字号有上下限（渲染时 clamp 到 8~200），按基准里最大/最小的字反推 s 的可用区间，
        // 否则拖过头会变成「拖了没反应」
        var minFs = double.MaxValue;
        var maxFs = 0.0;
        foreach (var b in _lassoTextBase)
        {
            if (b.FontSize <= 0) continue;
            minFs = Math.Min(minFs, b.FontSize);
            maxFs = Math.Max(maxFs, b.FontSize);
        }

        var lo = minFs < double.MaxValue ? Math.Max(0.2, 8 / minFs) : 0.2;
        var hi = maxFs > 0 ? Math.Min(4.0, 200 / maxFs) : 4.0;
        if (lo > hi) lo = hi;

        _lassoScale = Math.Clamp(raw, lo, hi);

        if (_lassoBox is not null)
        {
            _lassoBox.Width = _lassoBaseW * _lassoScale;
            _lassoBox.Height = _lassoBaseH * _lassoScale;
            PositionLassoButtons();
        }

        for (var i = 0; i < _lassoTexts.Count && i < _lassoTextBase.Count; i++)
        {
            var baseText = _lassoTextBase[i];
            var live = _lassoTexts[i];

            // ⚠️ 只改 TextBlock，不动 live 的字号/坐标。
            // 早期版本在这里直接写 live.FontSize，等于把「缩放前的原值」就地改成新值了，
            // 抬手撤销时加回去的还是新值 —— 实测「撤销缩放」完全无效（fs 24.1 没变回 17.2）。
            // 数据只在 ApplyLassoScale 里基于快照重建。
            var fs = Math.Clamp(baseText.FontSize * _lassoScale, 8, 200);
            var x = _lassoAnchorX + (baseText.X - _lassoAnchorX) * _lassoScale;
            var y = _lassoAnchorY + (baseText.Y - _lassoAnchorY) * _lassoScale;

            if (_lassoOwner is not { } owner) continue;
            if (!owner.TextNodes.TryGetValue(live, out var node)) continue;

            // 行高必须跟字号一起改：只改 FontSize 会被固定的 LineHeight 压住
            node.FontSize = fs;
            node.LineHeight = fs;
            Canvas.SetLeft(node, x);
            Canvas.SetTop(node, y + fs * 0.05);
        }

        // 图片：和文字一样实时预览，但几何只从快照重算，抬手才落盘并记撤销。
        if (_lassoOwner is { } ownerPage)
        {
            for (var i = 0; i < _lassoImages.Count && i < _lassoImageBase.Count; i++)
            {
                var baseImg = _lassoImageBase[i];
                var liveImg = _lassoImages[i];
                liveImg.W = baseImg.W * _lassoScale;
                liveImg.H = baseImg.H * _lassoScale;
                liveImg.X = _lassoAnchorX + (baseImg.X - _lassoAnchorX) * _lassoScale;
                liveImg.Y = _lassoAnchorY + (baseImg.Y - _lassoAnchorY) * _lassoScale;
                liveImg.Angle = baseImg.Angle;
                UpdateImageElement(ownerPage, liveImg);
            }
        }
    }

    private void ApplyLassoScale(PageView page)
    {
        var s = _lassoScale;
        _lassoScale = 1;

        if (Math.Abs(s - 1) < 0.015)
        {
            InkProbe.Log("LASSO scale noop");
            return;
        }

        var hasStrokes = _lassoStrokes.Count > 0 && _lassoStrokeBase.Count == _lassoStrokes.Count;
        var hasTexts = _lassoTextBase.Count > 0 && _lassoTexts.Count == _lassoTextBase.Count;
        var hasImages = _lassoImages.Count > 0 && _lassoImageBase.Count == _lassoImages.Count;
        if (!hasStrokes && !hasTexts && !hasImages) return;

        List<InkStroke>? oldStrokes = null, rebuilt = null;

        // 笔画：从快照按矩阵重建（锚点 = 框左上角），笔尖宽高同比例变。
        if (hasStrokes && page.Container is { } container)
        {
            var anchor = new System.Numerics.Vector2((float)_lassoAnchorX, (float)_lassoAnchorY);
            var m = System.Numerics.Matrix3x2.CreateScale((float)s, anchor);

            oldStrokes = _lassoStrokes.ToList();
            rebuilt = new List<InkStroke>(oldStrokes.Count);
            for (var i = 0; i < oldStrokes.Count; i++)
                rebuilt.Add(TransformStroke(oldStrokes[i], _lassoStrokeBase[i], m, s));

            RemoveStrokes(container, oldStrokes);
            container.AddStrokes(rebuilt);

            _lassoStrokes.Clear();
            _lassoStrokes.AddRange(rebuilt);
        }

        List<TextObject>? oldTexts = null, newTexts = null;

        // 文字：换新实例，字号/坐标按快照 × 总比例。
        if (hasTexts)
        {
            oldTexts = _lassoTexts.ToList();
            newTexts = new List<TextObject>(oldTexts.Count);

            for (var i = 0; i < oldTexts.Count; i++)
            {
                var baseText = _lassoTextBase[i];
                var shot = baseText.Clone();

                shot.FontSize = Math.Clamp(baseText.FontSize * s, 8, 200);
                // 缩放后的文字把“原槽位”等比放大；之后换字体仍以新尺寸重排，不会弹回缩放前。
                shot.FitFontSize = baseText.FitFontSize > 0 ? baseText.FitFontSize * s : shot.FontSize;
                shot.FitWidth = baseText.FitWidth > 0 ? baseText.FitWidth * s : baseText.Width * s;
                shot.X = _lassoAnchorX + (baseText.X - _lassoAnchorX) * s;
                shot.Y = _lassoAnchorY + (baseText.Y - _lassoAnchorY) * s;
                shot.Width = baseText.BoxWidth * s;
                shot.Height = baseText.BoxHeight * s;

                // 真实尺寸要重测，交给下一次 RenderTexts
                shot.RenderWidth = 0;
                shot.RenderHeight = 0;
                shot.RenderAdvances = null;

                newTexts.Add(shot);
            }

            foreach (var t in oldTexts) page.Texts.Remove(t);
            page.Texts.AddRange(newTexts);
            RenderTexts(page);

            _lassoTexts.Clear();
            _lassoTexts.AddRange(newTexts);
        }

        var imageChanges = new List<ImageChange>();
        if (hasImages)
        {
            for (var i = 0; i < _lassoImages.Count; i++)
            {
                var baseImg = _lassoImageBase[i];
                var live = _lassoImages[i];

                live.W = baseImg.W * s;
                live.H = baseImg.H * s;
                live.X = _lassoAnchorX + (baseImg.X - _lassoAnchorX) * s;
                live.Y = _lassoAnchorY + (baseImg.Y - _lassoAnchorY) * s;
                live.Angle = baseImg.Angle;
                imageChanges.Add(new ImageChange(live, baseImg, live.Clone()));
                UpdateImageElement(page, live);
            }
        }

        Record(new UndoStep
        {
            Page = page.Index,
            LayerId = ActiveLayerId(page),
            Added = rebuilt ?? [],
            Removed = oldStrokes ?? [],
            TextRemoved = oldTexts ?? [],
            TextAdded = newTexts ?? [],
            ImageChanges = imageChanges
        });
        MarkDirty(page.Index);

        // 框贴着新内容重画一遍（里面会先把旧框摘掉）
        RefitLassoBox(page);

        InkProbe.Log($"LASSO scale texts={newTexts?.Count ?? 0} strokes={rebuilt?.Count ?? 0} "
                     + $"imgs={imageChanges.Count} s={s:F2}");
    }

    // ==================== 套索旋转（0.4.17） ====================

    private void BeginLassoRotate(Point p)
    {
        if (_lassoBox is null) return;

        _lassoRotating = true;
        _lassoRotateAngle = 0;

        var cx = _lassoBoxL + _lassoBox.Width / 2;
        var cy = _lassoBoxT + _lassoBox.Height / 2;
        _lassoRotateStart = Math.Atan2(p.Y - cy, p.X - cx);

        _lassoStrokeBase = _lassoStrokes.Select(st => st.GetInkPoints().ToList()).ToList();
        _lassoImageBase = _lassoImages.Select(img => img.Clone()).ToList();

        InkProbe.Log($"LASSO rotate begin strokes={_lassoStrokes.Count} "
                     + $"imgs={_lassoImages.Count} start={_lassoRotateStart:F2}");
    }

    /// <summary>拖旋转手柄：按「指针相对框中心的角度差」算旋转角，框实时转着看，笔画抬手才重建。</summary>
    private void UpdateLassoRotate(Point p)
    {
        if (_lassoBox is null) return;

        var cx = _lassoBoxL + _lassoBox.Width / 2;
        var cy = _lassoBoxT + _lassoBox.Height / 2;
        var ang = Math.Atan2(p.Y - cy, p.X - cx);
        var delta = ang - _lassoRotateStart;

        // 归一到 (-π, π]，避免跨 ±180° 时整圈打转
        while (delta > Math.PI) delta -= 2 * Math.PI;
        while (delta < -Math.PI) delta += 2 * Math.PI;

        _lassoRotateAngle = SnapRotateAngle(delta);

        _lassoBox.RenderTransform = new RotateTransform
        {
            Angle = _lassoRotateAngle * 180.0 / Math.PI,
            CenterX = _lassoBox.Width / 2,
            CenterY = _lassoBox.Height / 2
        };
    }

    /// <summary>靠近 0°/±90°/180° 时吸附（±4° 内），摆正横竖不用手抖。</summary>
    private static double SnapRotateAngle(double rad)
    {
        var deg = rad * 180.0 / Math.PI;
        foreach (var target in new[] { 0.0, 90.0, -90.0, 180.0, -180.0 })
        {
            if (Math.Abs(deg - target) < 4)
                return target * Math.PI / 180.0;
        }
        return rad;
    }

    private void ApplyLassoRotate(PageView page)
    {
        _lassoRotating = false;
        if (_lassoBox is not null) _lassoBox.RenderTransform = null;

        var ang = _lassoRotateAngle;
        _lassoRotateAngle = 0;
        _lassoRotateStart = 0;

        if (Math.Abs(ang) < 0.015)
        {
            InkProbe.Log("LASSO rotate noop");
            return;
        }

        var hasStrokes = _lassoStrokes.Count > 0 && _lassoStrokeBase.Count == _lassoStrokes.Count;
        var hasImages = _lassoImages.Count > 0 && _lassoImageBase.Count == _lassoImages.Count;
        if (_lassoBox is null || (!hasStrokes && !hasImages)) return;

        var container = page.Container;
        if (hasStrokes && container is null) return;

        var cx = (float)(_lassoBoxL + _lassoBox.Width / 2);
        var cy = (float)(_lassoBoxT + _lassoBox.Height / 2);
        var m = System.Numerics.Matrix3x2.CreateRotation((float)ang, new System.Numerics.Vector2(cx, cy));

        var oldStrokes = _lassoStrokes.ToList();
        var rebuilt = new List<InkStroke>(oldStrokes.Count);
        if (hasStrokes && container is not null)
        {
            for (var i = 0; i < oldStrokes.Count; i++)
                rebuilt.Add(TransformStroke(oldStrokes[i], _lassoStrokeBase[i], m, 1.0));

            RemoveStrokes(container, oldStrokes);
            container.AddStrokes(rebuilt);

            _lassoStrokes.Clear();
            _lassoStrokes.AddRange(rebuilt);
        }

        var imageChanges = new List<ImageChange>();
        if (hasImages)
        {
            var cos = Math.Cos(ang);
            var sin = Math.Sin(ang);
            for (var i = 0; i < _lassoImages.Count; i++)
            {
                var baseImg = _lassoImageBase[i];
                var live = _lassoImages[i];
                var dx = baseImg.X - cx;
                var dy = baseImg.Y - cy;

                live.X = cx + dx * cos - dy * sin;
                live.Y = cy + dx * sin + dy * cos;
                live.Angle = NormalizeAngle(baseImg.Angle + ang * 180.0 / Math.PI);
                imageChanges.Add(new ImageChange(live, baseImg, live.Clone()));
                UpdateImageElement(page, live);
            }
        }

        Record(new UndoStep
        {
            Page = page.Index,
            LayerId = ActiveLayerId(page),
            Added = rebuilt,
            Removed = oldStrokes,
            ImageChanges = imageChanges
        });
        MarkDirty(page.Index);

        // 旋转后包围盒变大，框贴着新内容重画
        RefitLassoBox(page);

        InkProbe.Log($"LASSO rotate strokes={rebuilt.Count} imgs={imageChanges.Count} "
                     + $"deg={ang * 180.0 / Math.PI:F1}");
    }

    /// <summary>选中框贴着当前选中内容重画（笔画包围盒 + 文字框取并集）。没东西了就整体清掉。</summary>
    private void RefitLassoBox(PageView page)
    {
        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;

        foreach (var st in _lassoStrokes)
        {
            var rect = st.BoundingRect;
            l = Math.Min(l, rect.Left);
            t = Math.Min(t, rect.Top);
            r = Math.Max(r, rect.Right);
            b = Math.Max(b, rect.Bottom);
        }

        foreach (var tx in _lassoTexts)
        {
            l = Math.Min(l, tx.X);
            t = Math.Min(t, tx.Y);
            r = Math.Max(r, tx.X + tx.BoxWidth);
            b = Math.Max(b, tx.Y + tx.BoxHeight);
        }

        foreach (var img in _lassoImages)
        {
            for (var i = 0; i < 4; i++)
            {
                var c = img.Corner(i);
                l = Math.Min(l, c.X);
                t = Math.Min(t, c.Y);
                r = Math.Max(r, c.X);
                b = Math.Max(b, c.Y);
            }
        }

        if (l > r || t > b)
        {
            ClearLasso();
            return;
        }

        ShowLassoBox(page, l, t, r, b);
    }

    /// <summary>
    /// 0.9.41：只把套索圈中的那几个美化文字还原成手写。
    /// 整页还原会把已经满意的行一起退回，直接删掉又会把备份的原笔迹一起丢掉；
    /// 圈住出问题的那几个字单独还原，是几种补救里代价最小的。
    /// </summary>
    private async void RestoreLassoTexts()
    {
        if (_lassoOwner is not { } page) return;

        var targets = _lassoTexts
            .Where(t => t.Strokes is { Length: > 0 })
            .ToList();
        if (targets.Count == 0) return;

        // 先收起套索：还原会重建文字层，留着选中框会指向已经不在页面上的对象。
        // targets 是副本，ClearLasso 清空 _lassoTexts 不影响它。
        ClearLasso();
        await RestorePageTextsAsync(page, targets);
    }

    private void DeleteLassoSelection()
    {
        if (_lassoOwner is not { } page) return;

        var deletedStrokes = _lassoStrokes.ToList();
        var deletedTexts = _lassoTexts.ToList();
        var deletedImages = _lassoImages.ToList();

        if (deletedStrokes.Count == 0 && deletedTexts.Count == 0 && deletedImages.Count == 0) return;

        if (deletedStrokes.Count > 0 && page.Container is { } container)
            RemoveStrokes(container, deletedStrokes);

        foreach (var t in deletedTexts) page.Texts.Remove(t);
        if (deletedTexts.Count > 0) RenderTexts(page);

        foreach (var img in deletedImages)
        {
            page.Images.Remove(img);
            page.ImageNodes.Remove(img);
        }
        if (deletedImages.Count > 0) RenderImages(page);

        // 图片工具可能还记着其中一张（切工具时选中态没立刻清）：
        // 删完必须收掉，否则 _selImage 会指向已不在页面上的对象
        if (_selImage is { } selectedImage && deletedImages.Contains(selectedImage))
            DeselectImage();

        Record(new UndoStep
        {
            Page = page.Index,
            LayerId = ActiveLayerId(page),
            Removed = deletedStrokes,
            TextRemoved = deletedTexts,
            // 图片按「删除」记：撤销时把对象放回页面，几何用快照恢复
            ImageChanges = [.. deletedImages.Select(i => new ImageChange(i, i.Clone(), null))]
        });
        MarkDirty(page.Index);

        InkProbe.Log($"LASSO delete strokes={deletedStrokes.Count} texts={deletedTexts.Count} " +
                     $"images={deletedImages.Count}");
        ClearLasso();
    }

    /// <summary>清掉套索轨迹与选中状态。切工具、切页、点空白都要调。</summary>
    private void ClearLasso()
    {
        // 缩放 / 搬到一半被打断（切工具 / 切页）：数据没动，但预览已经把笔画和
        // TextBlock 挪走了，重渲染一次把画面拉回数据的真实状态。
        if ((_lassoScaling || _lassoMoving) && _lassoOwner is { } interruptedOwner)
        {
            ResetStrokeMovePreview();
            RenderTexts(interruptedOwner);
            if (_lassoScaling && _lassoImageBase.Count == _lassoImages.Count)
            {
                for (var i = 0; i < _lassoImages.Count; i++)
                {
                    _lassoImages[i].CopyFrom(_lassoImageBase[i]);
                    UpdateImageElement(interruptedOwner, _lassoImages[i]);
                }
            }
        }

        _lassoStrokes.Clear();
        _lassoTexts.Clear();
        _lassoImages.Clear();
        _lassoPdfRegion = null;
        _lassoIsShapeSelection = false;
        _lassoShapeLabel = "";
        _lassoTextBase = [];
        _lassoStrokeBase = [];
        _lassoImageBase = [];
        _lassoOwner = null;
        _lassoMoving = false;
        _lassoScaling = false;
        _lassoScale = 1;
        _lassoRotating = false;
        _lassoRotateAngle = 0;
        _lassoRotateStart = 0;
        _lassoTrail = null;
        _lassoBox = null;
        _lassoToolBar = null;
        _lassoToolW = 0;
        _lassoToolH = 0;
        _lassoDeleteButton = null;
        _lassoBeautifyButton = null;
        _lassoCharButton = null;
        _lassoFixButton = null;
        _lassoRestoreButton = null;
        _lassoAiButton = null;
        _lassoScaleHandle = null;
        _lassoRotateHandle = null;
        _lassoPoints.Clear();

        // 扫全部会话：切过标签以后，上一个会话的套索层里还留着框，
        // 那个画布的墨迹合成层只是 Visibility 藏起来了，内容还在
        foreach (var session in _sessions)
        {
            foreach (var page in session.Pages) page.Lasso?.Children.Clear();
        }

        // ⚠️ 选中没了，层也必须收掉：套索层是整页透明可命中的画布，
        // 它一直 Visible 会把所有指针吃在 InkCanvas 之前——笔就写不出字了。
        // （图形选中态切工具的路径不经过 SyncLassoLayers，必须在这里兜底。）
        if (_tool != ToolKind.Lasso)
        {
            foreach (var session in _sessions)
            {
                foreach (var page in session.Pages)
                {
                    if (page.Lasso is { } l && l.Visibility != Visibility.Collapsed)
                        l.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    /// <summary>
    /// 套索层在套索工具下显形；0.4.17 起图形画完即选中，选中所在页也要显形
    /// （选中框和手柄都画在这层上，藏了就点不到）。
    /// </summary>
    private void SyncLassoLayers()
    {
        if (_active is null) return;

        var on = _tool == ToolKind.Lasso;
        foreach (var page in _active.Pages)
        {
            if (page.Lasso is null) continue;

            // PDF 区域也要算「有选中」：它没有笔迹/文字/图片，只靠这三项判会把
            // 整层藏起来 —— 框和 AI 按钮都画在这层上，看不见也就点不到。
            var selected = _lassoOwner == page
                           && (_lassoPdfRegion is not null
                               || _lassoStrokes.Count > 0 || _lassoTexts.Count > 0
                               || _lassoImages.Count > 0);

            page.Lasso.Visibility = on || selected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static FontFamily IconFontFamily =>
        (FontFamily)Application.Current.Resources["IconFont"];

    /// <summary>把一笔整体平移：InkStroke 是只读的，只能按原点位重建。</summary>
    private static InkStroke ShiftStroke(InkStroke source, double dx, double dy)
    {
        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(CloneAttributes(source.DrawingAttributes));

        var moved = source.GetInkPoints().Select(p =>
            new InkPoint(new Point(p.Position.X + dx, p.Position.Y + dy), p.Pressure));

        return builder.CreateStrokeFromInkPoints(moved, System.Numerics.Matrix3x2.Identity);
    }

    /// <summary>
    /// 把一笔整体做矩阵变换（平移 / 缩放 / 旋转共用）：InkStroke 是只读的，
    /// 只能按快照点位重建。缩放时笔尖宽高同比例变（夹在 1~96 DIP）。
    /// </summary>
    private static InkStroke TransformStroke(InkStroke source, List<InkPoint> basePoints,
        System.Numerics.Matrix3x2 m, double scale)
    {
        var builder = new InkStrokeBuilder();
        var attr = CloneAttributes(source.DrawingAttributes);

        if (Math.Abs(scale - 1) > 0.01)
        {
            var w = Math.Clamp(attr.Size.Width * scale, 1.0, 96.0);
            var h = Math.Clamp(attr.Size.Height * scale, 1.0, 96.0);
            attr.Size = new Windows.Foundation.Size(w, h);
        }

        builder.SetDefaultDrawingAttributes(attr);

        var pts = new List<InkPoint>(basePoints.Count);
        foreach (var ip in basePoints)
        {
            var v = System.Numerics.Vector2.Transform(
                new System.Numerics.Vector2((float)ip.Position.X, (float)ip.Position.Y), m);
            pts.Add(new InkPoint(new Point(v.X, v.Y), ip.Pressure));
        }

        return builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);
    }

    /// <summary>InkDrawingAttributes 没有公开的克隆方法，逐项抄一遍。</summary>
    private static InkDrawingAttributes CloneAttributes(InkDrawingAttributes a) => new()
    {        Color = a.Color,
        Size = a.Size,
        PenTip = a.PenTip,
        FitToCurve = a.FitToCurve,
        IgnorePressure = a.IgnorePressure,
        IgnoreTilt = a.IgnoreTilt,
        DrawAsHighlighter = a.DrawAsHighlighter,
        PenTipTransform = a.PenTipTransform
    };

    // ==================== 直尺 ====================

    // ==================== 直尺：实时画直线 ====================
    //
    // 为什么非得自己画：系统墨迹是「录下来直接放」，一笔落下就交给合成层渲染，
    // XAML 改不了它的几何，InkPresenter 也没有逐帧改写的入口。等抬笔再替换，
    // 画的过程中看到的仍然是手抖的弧线——这正是用户反复反馈「还是不能画直线」的原因。
    //
    // 接管时机：直尺打开且工具是笔 → 整页 InputDeviceTypes/None + Mode/None。
    // 不用「悬停预判」，那条路真机走不通（笔悬停不进 XAML）。

    /// <summary>
    /// 直尺能拉直线的工具：笔类三支 + 荧光笔。橡皮 / 激光不参与
    /// （橡皮自己就在擦，激光笔是另一套淡出层）。
    /// </summary>
    private static bool IsRulerLineTool(ToolKind tool) =>
        tool is ToolKind.Pen or ToolKind.Calligraphy or ToolKind.Ballpoint or ToolKind.Highlighter;

    /// <summary>
    /// 1.8.15：尺子可见且当前工具在直线名单里。
    ///
    /// <para>这个判断**不看**「统一内核实时预览」开关（LiveInkEnabled）。那个开关
    /// 只决定离尺子的自由书写走哪套引擎；贴着尺边画线时，无论开关开没开，
    /// 都必须由程序实时投影预览线——否则用户一关开关，直尺就退回
    /// 「画的时候歪歪扭扭、抬笔才变直」的老毛病（1.8.14 用户实际遇到的就是它）。</para>
    /// </summary>
    private bool RulerLineCapable =>
        Ruler is { Visibility: Visibility.Visible }
        && IsRulerLineTool(_tool);

    /// <summary>
    /// 1.8.16：直尺接管整页笔输入——**只看尺子可见 + 当前工具在直线名单里**，
    /// 不再要求「统一内核实时预览」开着（AppSettings.LiveInkEnabled）。
    ///
    /// <para>开关只决定离开尺子的自由书写走哪套引擎：开着走统一内核，关着走系统墨迹
    /// （直尺打开时则退回老的直尺自绘路径）。贴着尺边画线必须永远由程序实时投影，
    /// 否则用户一关开关，直尺就退回「画的时候歪歪扭扭、抬笔才变直」的老毛病。</para>
    ///
    /// <para>为什么整页摘笔而不只摘尺边：InkPresenter 只要挂着 Pen，落笔就被它直接吃掉，
    /// XAML 根本收不到按下事件，也就来不及判断落点离尺子多远。所以尺子开着时整页
    /// 都由程序描：尺边 → 实时直线，尺外 → 自由书写。</para>
    /// </summary>
    private bool RulerTakeover =>
        RulerLineCapable;

    /// <summary>
    /// 1.2.14：圆珠笔接回自绘引擎，换「按住不动当场变直线/规则形状」。
    ///
    /// <para>全网核对（2026-12）：Windows Ink 官方没有「抬笔前替换湿墨几何」的接口 ——
    /// InkStroke 点集只读，InkStrokeBuilder.BeginStroke/AppendToStroke 明确不支持
    /// InkPresenter；CoreWetStrokeUpdateSource 只能"观察"湿墨（OneNote 的 Draw-and-Hold
    /// 是应用自己掌握渲染管道才做到的）。WinUI 3 里连 StrokeInput 的坐标都读不出来
    /// （microsoft-ui-xaml #12292，抛 0x80004021，正是我们真机日志的现象）。所以只要
    /// 还走系统湿墨，就只能在抬笔后变形。要"按住即变"必须自绘这一笔。</para>
    ///
    /// <para>选圆珠笔是因为它最适合自绘：固定圆头、恒定宽度、忽略压感，没有书法笔
    /// 椭圆扁头那套预览/成品对不齐的问题，也没有钢笔的逐点压力笔锋。三处分支
    /// （SmoothLivePressure / RebuildFreeRibbon / CommitFreehand）早已按笔种备好，
    /// 圆珠笔走的是最省的一条：固定压力、圆头、关 FitToCurve。</para>
    ///
    /// <para>钢笔 / 书法笔保持系统墨迹（原生压感 / 扁头，手感与外观不动）。荧光笔 /
    /// 激光笔本就走系统墨迹，直尺仍由 RulerTakeover 单独接管。_liveInkProbeBypass
    /// 只给开发自检用。</para>
    /// </summary>
    // 阶段 3：三支笔接回统一内核；设置里的「统一内核实时预览」就是一键切回系统路径的开关。
    // 荧光笔/激光笔仍走系统 InkPresenter，不在这里接管。
    private bool LiveInkTakeover =>
        AppSettings.LiveInkEnabled
        && _tool is ToolKind.Pen or ToolKind.Calligraphy or ToolKind.Ballpoint;

    /// <summary>这一页的笔是不是由程序自己描（直尺或自绘引擎）。摘笔判据统一走这里。</summary>
    private bool ProgramInkTakeover => RulerTakeover || LiveInkTakeover;

    /// <summary>
    /// 落笔：直尺或自绘引擎接管期间所有笔都从这里进来（XAML 指针，坐标已是视口坐标）。
    /// 返回 false 表示这一笔不该接管（不在纸上 / 不是笔类工具）。
    /// </summary>
    private bool RulerPenDown(Windows.Foundation.Point pos, float pressure, uint pointerId)
    {
        if (_active is null) return false;

        // 1.8.15：贴尺边的直线路径独立于 LiveInkEnabled。
        // 即使「统一内核实时预览」被关掉（自由书写走系统墨迹），只要落笔在尺边
        // 吸附带里，这一笔仍由程序接管实时投影成直线；离尺子远则原样交回系统墨迹，
        // 不悄悄改变关闭开关后的书写手感。荧光笔也吃这条实时直线。
        var rulerLineCapable = RulerLineCapable;
        bool bandTop = false;
        var lineBand = rulerLineCapable
                       && Ruler!.TryHitBand(pos, InkRuler.SnapTolerance + 6, out bandTop);
        if (!ProgramInkTakeover && !lineBand) return false;

        // 幂等：同一个落笔可能被两个处理入口各报一次，只认第一次
        if (_rulerDrawing)
        {
            // 上一次的释放事件彻底丢了才会走到这儿（2.5 秒内都算同一次落笔）
            if (Environment.TickCount64 - _rulerDrawTick < 2500) return true;
            EndRulerDraw();
        }

        // 落点在哪一页：尺子可能横跨两页，整条线记到落笔那一页
        PageView? page = null;
        foreach (var p in _active.Pages)
        {
            if (p.Ink is null) continue;
            if (PosInPage(p, pos)) { page = p; break; }
        }

        // 兜底：墨迹层还没建出来（刚滚到这一页、懒创建还没轮到）时，
        // 用页面容器再判一次并当场补建。宁可多建一个 InkCanvas，
        // 也绝不能让「笔按下去了却什么都没发生」——那等于整页写不出字。
        if (page is null)
        {
            foreach (var p in _active.Pages)
            {
                if (!PosInFrame(p, pos)) continue;
                page = p;
                EnsurePageInk(_active, p);
                break;
            }
        }

        if (page?.Ink is null || page.Container is null) return false;

        _rulerDrawing = true;
        _rulerDrawTick = Environment.TickCount64;
        _rulerDrawPage = page;
        _rulerPenId = pointerId;

        // 1.8.15：贴尺直线接管 / 自绘引擎：落笔这一刻再确认一次「这一页的笔已经摘干净」。
        // 正常切工具时 ApplyPagePenInput 已经摘过，但关掉统一内核时这一页本来挂着 Pen，
        // 或者程序里直接改过 _tool，都可能还挂着 —— 那样 InkPresenter 会同时画一条
        // 手抖的湿墨，屏幕上就是双重笔画（预览直线 + 底下的曲线）。
        // 只对「程序真正接管这一笔」的情况动手，离尺子的自由书写不受影响。
        var forceDetached = false;
        if ((LiveInkTakeover || lineBand) && page.Ink?.InkPresenter is { } presenter)
        {
            if ((presenter.InputDeviceTypes & CoreInputDeviceTypes.Pen) != 0)
            {
                presenter.InputDeviceTypes = CoreInputDeviceTypes.None;
                forceDetached = true;
            }
            if (presenter.InputProcessingConfiguration.Mode
                != Microsoft.UI.Xaml.Controls.InkInputProcessingMode.None)
            {
                presenter.InputProcessingConfiguration.Mode
                    = Microsoft.UI.Xaml.Controls.InkInputProcessingMode.None;
                forceDetached = true;
            }
        }

        // 画线期间不跟着自动滚动：预览线和页面必须待在同一个参照系里
        _writingDown = false;

        try
        {
            // 贴着尺面 → 直线；离得远（或压根没开尺子、是自绘引擎在写）→ 自由书写。
            // 判定比抬笔吸附松 6 DIP：宁可多拉直，也别让用户「明明贴着尺子画」却得到手抖线。
            if (lineBand)
            {
                _rulerLine = true;
                _rulerDrawTop = bandTop;

                // 起点直接贴到落笔那一侧的尺边上
                _rulerDrawStart = Ruler.ProjectOntoEdge(pos, bandTop);
                _rulerDrawEnd = _rulerDrawStart;
                UpdateRulerPreview();
            }
            else
            {
                _rulerLine = false;
                BeginFreehand(pos, pressure);
            }
        }
        catch (Exception ex)
        {
            // 落笔这一步出任何意外都要把「正在画」的状态收干净，
            // 否则这一页会永远卡在写不出字的状态。
            InkProbe.Log($"LIVE-INK down fail {ex.GetType().Name} {ex.Message}");
            EndRulerDraw();
            return false;
        }

        InkProbe.Log($"RULER down line={_rulerLine} live={_freeLiveInk} "
                     + $"page={page.Index} at={pos.X:0},{pos.Y:0} "
                     + $"detachedNow={forceDetached}");

        return true;
    }

    private void RulerPenMove(Windows.Foundation.Point pos, float pressure, bool deferRender = false)
    {
        if (!_rulerDrawing) return;
        _rulerDrawTick = Environment.TickCount64;

        try
        {
            if (_rulerLine)
            {
                _rulerDrawEnd = Ruler.ProjectOntoEdge(pos, _rulerDrawTop);
                UpdateRulerPreview();
            }
            else
            {
                AppendFreehand(pos, pressure, deferRender);
            }
        }
        catch (Exception ex)
        {
            // 单点描线出错不能把整条指针事件链打断：下一笔还能照常写
            InkProbe.Log($"LIVE-INK move fail {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 1.8.1：一次 PointerMoved 可能带多个中间点。批内只累积点串/宽度，
    /// 到本帧末尾统一做一次压力尾段计算与几何重建，避免 K 个中间点触发 K 次整笔 O(n) 重建。
    /// </summary>
    private void FlushRulerPenMoveBatch()
    {
        if (!_rulerDrawing || _rulerLine || !_freeLiveInk || _freePts.Count == 0) return;
        try { ScheduleFreehandRender(); }
        catch (Exception ex) { InkProbe.Log($"LIVE-INK batch render fail {ex.GetType().Name} {ex.Message}"); }
    }

    private void RenderFreehandNow()
    {
        _freeLastRenderAt = System.Diagnostics.Stopwatch.GetTimestamp();
        ApplyLiveTip();
    }

    /// <summary>
    /// 1.8.1：只有在报点间隔短于约 4ms（高于常见 120/240Hz 笔）时才合并多个 PointerMoved；
    /// 阈值刻意设小，宁可多画一次也不让常规 120Hz 笔多等一帧。定时器仅是高报点率安全阀。
    /// - 距上次渲染已过一个节拍：立即画，不增加低报点率/鼠标/合成测试的延迟；
    /// - 还在同一节拍内：只累积数据并启动一次单次定时器，不再每个事件重建整条几何；
    /// - 定时器到点统一画最新全部点，不在中途丢点。提交/抬笔仍同步画最终态并停止定时器。
    /// </summary>
    private void ScheduleFreehandRender()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_freeLastRenderAt != 0
            && System.Diagnostics.Stopwatch.GetElapsedTime(_freeLastRenderAt, now).TotalMilliseconds < 4.0)
        {
            if (_freeRenderTimer is { IsRunning: true }) return;
            if (_freeRenderTimer is null)
            {
                _freeRenderTimer = DispatcherQueue.CreateTimer();
                _freeRenderTimer.IsRepeating = false;
                _freeRenderTimer.Interval = TimeSpan.FromMilliseconds(4);
                _freeRenderTimer.Tick += (_, _) =>
                {
                    _freeRenderTimer?.Stop();
                    if (!_rulerDrawing || _rulerLine || !_freeLiveInk || _freePts.Count == 0) return;
                    try { RenderFreehandNow(); }
                    catch (Exception ex) { InkProbe.Log($"LIVE-INK frame render fail {ex.GetType().Name} {ex.Message}"); }
                };
            }
            _freeRenderTimer.Start();
            return;
        }
        RenderFreehandNow();
    }

    private void RulerPenUp(Windows.Foundation.Point pos, float pressure)
    {
        if (!_rulerDrawing) return;

        try
        {
            if (_rulerLine)
            {
                // 终点直接取抬起的位置：中途一次移动都没收到，也不至于只剩起点
                _rulerDrawEnd = Ruler.ProjectOntoEdge(pos, _rulerDrawTop);
                InkProbe.Log($"RULER up line=1 len={(Math.Abs(_rulerDrawEnd.X - _rulerDrawStart.X) + Math.Abs(_rulerDrawEnd.Y - _rulerDrawStart.Y)):0}");
                CommitRulerDraw();
                return;
            }

            InkProbe.Log($"RULER up line=0 live={_freeLiveInk} pts={_freePts.Count}");
            AppendFreehand(pos, pressure);
            if (_freeLiveInk) SnapSelfDrawEnded();
            CommitFreehand();
        }
        finally
        {
            // 无论中间哪一步抛异常，都不能把「正在画」的状态留在那儿：
            // 那会让这一页之后再也不接笔。EndRulerDraw 幂等，还会顺手还笔。
            if (_rulerDrawing) EndRulerDraw();
        }
    }

    // ==================== 自绘书写（直尺 / 0.9.28 实时笔锋）====================
    //
    // 这一页的笔被摘掉后，纸面上任何地方的笔都得自己描。预览用一条条圆头线段拼，
    // 抬笔时再用 InkStrokeBuilder 提交一条带每点压力的真笔迹 —— 存盘 / 导出 /
    // 撤销认的是后者，预览只负责跟手。
    //
    // 0.9.28 的关键：预览和成品用**同一个宽度公式** w = Size × (0.15 + 0.85 × p)，
    // 笔尖每往前走一点，就把身后那一小段恢复成正常粗细、再把新的笔尖段按
    // smoothstep 收细。于是「写的当下」笔尖就带着尖，抬笔提交的逐点压力正是
    // 预览里那组数，整条笔迹从头到尾没有「整体变样」。
    // 别在这里铺纸色：笔输入已摘掉，墨迹层根本没有湿墨，预览直接压在上层即可。

    private void BeginFreehand(Windows.Foundation.Point pos, float pressure)
    {
        _freePts.Clear();
        _freePressure.Clear();
        _freeRawPressure.Clear();
        _freeBasePressure.Clear();
        _freeBaseWidth.Clear();
        _freeWidths.Clear();
        _freeArc.Clear();
        _freeTipFrom = 0;
        _freeRenderCount = 0;
        _freeRenderTotalMs = 0;
        _freeRenderMaxMs = 0;
        _freeRenderMaxPoints = 0;
        _freeGeometryDirtyFrom = int.MaxValue;
        _freeRenderTimer?.Stop();
        _freeLastRenderAt = 0;
        ClearFreeSegs();
        _freeBallpointStream = new HandwritingKernel.ChaikinIncremental();
        _freeAttr = CurrentInkAttributes();
        _freeToolKind = _tool;
        // 一笔之内不换引擎/笔种：中途开关状态漂了也照落笔时这套画完。
        // 1.8.16：统一内核只由开关决定，直尺不再强制它。关着开关 + 尺子开着时，
        // 笔已经被摘掉（RulerTakeover），尺边仍走实时直线；尺外的自由书写退回
        // 老的直尺自绘路径（视口层逐段 Line 预览 + 抬笔提交），与关闭开关的手感一致。
        _freeLiveInk = LiveInkTakeover;

        // 0.9.55：视口→页内的变换整笔只算一次。写字期间纸不滚不缩，
        // 逐点重算 TransformToVisual（每点遍历一次可视化树）是钢笔发滞的主因。
        _freePageTransform = null;
        if (_freeLiveInk && _rulerDrawPage is { } drawPage)
        {
            try { _freePageTransform = Viewport.TransformToVisual(drawPage.Frame); }
            catch { /* 取不到就退回逐点 ToPagePoint，不让落笔断掉 */ }
        }

        var p = SmoothLivePressure(pressure, 0.0, first: true);
        var first = LiveViewToPage(pos);
        _freePts.Add(first);
        _freeRawPressure.Add(float.IsFinite(pressure) ? Math.Clamp(pressure, 0f, 1f) : 0.5f);
        _freePressure.Add(p);
        _freeBasePressure.Add(p);
        _freeArc.Add(0.0);

        // 单点也要看得见：画一段极短的点
        DrawFreeSeg(first, first, p);
        ApplyLiveTip();

        // 1.2.7：自绘引擎这一页的笔输入已摘掉，InkPresenter.StrokeInput
        // 整条静默；停顿检测改由这里接进 Snap（书法笔/圆珠笔仍走系统湿墨那条）。
        if (_freeLiveInk && _rulerDrawPage is { } snapPage)
            SnapSelfDrawStarted(snapPage);
    }

    /// <summary>
    /// 0.9.28：自绘引擎的预览画在 page.Frame 里，坐标必须是**页内坐标**。
    /// 直尺老路径仍用视口坐标、画在 RulerInkLayer，这里原样返回，一点不动。
    /// 两边都用 ToPagePoint（项目里一笔成型 / 图片工具同一套），预览和
    /// 抬笔提交的真笔迹就在同一个坐标系里，缩放 260% 也不会错开。
    /// </summary>
    private Windows.Foundation.Point LiveViewToPage(Windows.Foundation.Point view) =>
        _freeLiveInk && _freePageTransform is { } cached
            ? cached.TransformPoint(view)
            : _freeLiveInk && _rulerDrawPage is { } page ? ToPagePoint(page, view) : view;

    /// <summary>自绘预览的页面层宿主（墨迹层之上，抬笔同帧撤掉）。</summary>
    private Canvas EnsureLiveHost()
    {
        if (_liveHost is not null) return _liveHost;
        var page = _rulerDrawPage;
        if (page is null) return RulerInkLayer;

        var host = new Canvas
        {
            Width = page.W,
            Height = page.H,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(host, 66);
        page.Frame.Children.Add(host);
        _liveHost = host;
        _liveHostPage = page;
        return host;
    }

    private void ClearLiveHost()
    {
        try
        {
            if (_liveHost is not null && _liveHost.Parent is Grid g)
                g.Children.Remove(_liveHost);
        }
        catch { /* 收尾失败不影响下一笔 */ }
        _liveHost = null;
        _liveHostPage = null;
    }

    /// <summary>
    /// 原始压感 → 这一点的压力。自绘引擎用指数平滑抹掉单帧尖峰，压感灵敏度
    /// 只决定「跟力度变多少」，出墨速度只在快写处轻微扣一点，绝不断墨；
    /// 老直尺路径保持原来的 0.5 + 0.5×压感，一点不改。
    /// </summary>
    private float SmoothLivePressure(float raw, double dist, bool first = false)
    {
        var r = float.IsNaN(raw) || raw <= 0f ? 0.5f : Math.Clamp(raw, 0f, 1f);
        if (!_freeLiveInk) return 0.5f + 0.5f * r;

        // 书法笔仍由原生宽头模型画恒定截面；圆珠笔是常量细线，二者都不消费压力。
        if (_freeToolKind is ToolKind.Calligraphy or ToolKind.Ballpoint) return 0.5f;

        // 1.8.1：钢笔与设置弹窗预览/测试走同一个纯内核动态，先低通去尖峰再受限映射。
        var p = _freePressureFilter.Step(raw, dist, first, AppSettings.PenPressure, AppSettings.PenFlow);
        _freeRaw = (float)_freePressureFilter.SmoothedRaw;
        return (float)p;
    }

    private void AppendFreehand(Windows.Foundation.Point pos, float pressure, bool deferRender = false)
    {
        if (_freePts.Count == 0) { BeginFreehand(pos, pressure); return; }

        var last = _freePts[^1];
        var local = LiveViewToPage(pos);
        var dx = local.X - last.X;
        var dy = local.Y - last.Y;
        var dist = Math.Sqrt(dx * dx + dy * dy);

        // 1.2.7：按住不动已变成规则形状了。手抖的微小位移不理；
        // 真的继续画（离开锚点 8 DIP）就取消变形，恢复手绘预览接着写。
        if (_selfDrawMorphShape is not null && _rulerDrawPage is { } morphPage)
        {
            if (Math.Abs(local.X - _selfDrawMorphAnchor.X)
                + Math.Abs(local.Y - _selfDrawMorphAnchor.Y) <= 8)
                return;
            CancelSelfDrawMorph();
            _snapPenLastMoveAt = Environment.TickCount64;
            SnapSelfDrawPoint(morphPage, local);
        }

        // 自绘路径由内核/平滑压力处理密点：降到 0.15 DIP 保留慢写细节；只有旧直尺路径保持 0.8。
        var minStep = _freeLiveInk ? 0.15 : 0.8;
        if (dist < minStep) return;

        var p = SmoothLivePressure(pressure, dist);
        _freePts.Add(local);
        _freeRawPressure.Add(float.IsFinite(pressure) ? Math.Clamp(pressure, 0f, 1f) : 0.5f);
        _freePressure.Add(p);
        _freeBasePressure.Add(p);
        _freeArc.Add(_freeArc[^1] + dist);

        DrawFreeSeg(last, local, p);
        if (!deferRender) ApplyLiveTip();

        if (_freeLiveInk && _rulerDrawPage is { } snapPage)
            SnapSelfDrawPoint(snapPage, local);
    }

    private void DrawFreeSeg(Windows.Foundation.Point a, Windows.Foundation.Point b, float p)
    {
        // 笔的属性在一笔之内不会变，落笔时取一次就够：每段都新建一个
        // InkDrawingAttributes 会在快速书写时堆出可观的垃圾
        _freeAttr ??= CurrentInkAttributes();
        var attr = _freeAttr;

        var color = attr.Color;
        if (attr.DrawAsHighlighter)
            color = Windows.UI.Color.FromArgb(0x66, color.R, color.G, color.B);

        // 阶段 3 起湿墨直接画内核给出的逐点宽度，不再用这里的 p 反推线宽。
        // 这里的 width 只保留给旧的直尺路径；自绘预览挂在页面层里会随 PagesHost
        // 一起缩放，不需要再乘 _zoom，直尺老路径画在视口层才乘 _zoom。
        var width = _freeLiveInk
            ? HandwritingKernel.FountainPreviewWidth(attr.Size.Width, p)
            : Math.Max(1.0, attr.Size.Width * p * _zoom);

        if (_freeLiveInk)
        {
            // 阶段 3：湿墨走统一内核。这里只记一个占位宽度，真正的圆角段由
            // RebuildKernelPreview 按 BuildBallpoint/BuildCalligraphy/BuildFountain 的
            // 中心线+逐点宽度重建；段对象在 _kernelPreviewSegs 里复用。
            _freeWidths.Add(width);
            _freeBaseWidth.Add(width);
            return;
        }

        var seg = new Line
        {
            X1 = a.X,
            Y1 = a.Y,
            X2 = b.X,
            Y2 = b.Y,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = width,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };

        RulerInkLayer.Children.Add(seg);
        _freeSegs.Add(seg);
        _freeBaseWidth.Add(width);
    }

    /// <summary>自绘引擎的预览载体：一笔一个 Path、一把画笔、一套几何，全程复用。</summary>
    private void EnsureFreeRibbon(Windows.UI.Color color)
    {
        if (_freeRibbon is not null || _freePolyline is not null) return;
        _freeRibbonBrush = new SolidColorBrush(color);

        // 1.8.1：圆珠笔直接用 XAML 的原生圆角描边渲染内核给出的中心线。
        // 不再由应用手算左右偏移多边形，因此急转/回钩在几何上没有偏移边可折叠、可自交。
        if (_freeLiveInk && _freeToolKind == ToolKind.Ballpoint)
        {
            var line = new Polyline
            {
                Stroke = _freeRibbonBrush,
                StrokeThickness = Math.Max(1.0, _freeWidths.Count > 0 ? _freeWidths[^1] : 1.0),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false,
                Points = new PointCollection()
            };
            var liveHost = EnsureLiveHost();
            _freePolyline = line;
            liveHost.Children.Add(line);
            return;
        }

        var outline = new PathFigure { IsClosed = true, IsFilled = true };
        var startCap = MakeRibbonCap();
        var endCap = MakeRibbonCap();
        var geo = new PathGeometry();
        geo.FillRule = FillRule.Nonzero;
        // 1.8.1 性能分流：钢笔每帧整条墨带宽度/尾段都变，用单个 PolyLineSegment 一次替换更快；
        // 书法笔只改尾部 3 点，保留 LineSegment 增量原地写更快（实测整条替换反而慢近一倍）。
        if (_freeToolKind == ToolKind.Pen)
        {
            _freeOutlinePoints = new PointCollection();
            _freePolylineSegment = new PolyLineSegment { Points = _freeOutlinePoints };
            outline.Segments.Add(_freePolylineSegment);
        }
        geo.Figures.Add(outline);
        _freeOutline = outline;
        _freeRibbonGeo = geo;

        // 圆头必须待在另一个 Path 里：WinUI 的填充是逐 Path 计算的。
        // 同一 PathGeometry 里圆头和主墨带重叠的那半块会按 EvenOdd/Nonzero
        // 的绕数相互抵消，渲染成透明的洞 —— 用户看到的就是两端跟着笔走的白圈。
        var capGeo = new PathGeometry { FillRule = FillRule.Nonzero };
        capGeo.Figures.Add(startCap);
        capGeo.Figures.Add(endCap);
        _freeStartCap = startCap;
        _freeEndCap = endCap;
        _freeCapGeo = capGeo;

        var host = EnsureLiveHost();
        _freeRibbon = new Microsoft.UI.Xaml.Shapes.Path
        {
            Fill = _freeRibbonBrush,
            Data = geo,
            IsHitTestVisible = false
        };
        _freeRibbonCaps = new Microsoft.UI.Xaml.Shapes.Path
        {
            Fill = _freeRibbonBrush,
            Data = capGeo,
            IsHitTestVisible = false
        };
        host.Children.Add(_freeRibbon);
        host.Children.Add(_freeRibbonCaps);
    }

    private static PathFigure MakeRibbonCap()
    {
        var fig = new PathFigure { IsClosed = true, IsFilled = true };
        fig.Segments.Add(new ArcSegment
        {
            Size = new Size(1, 1), RotationAngle = 0,
            IsLargeArc = false, SweepDirection = SweepDirection.Clockwise
        });
        fig.Segments.Add(new ArcSegment
        {
            Size = new Size(1, 1), RotationAngle = 0,
            IsLargeArc = false, SweepDirection = SweepDirection.Clockwise
        });
        return fig;
    }

    private static void SetRibbonCap(PathFigure fig, Windows.Foundation.Point c, double r)
    {
        fig.StartPoint = new Windows.Foundation.Point(c.X - r, c.Y);
        var a = (ArcSegment)fig.Segments[0];
        a.Point = new Windows.Foundation.Point(c.X + r, c.Y);
        a.Size = new Size(r, r);
        var b = (ArcSegment)fig.Segments[1];
        b.Point = new Windows.Foundation.Point(c.X - r, c.Y);
        b.Size = new Size(r, r);
    }

    /// <summary>
    /// 用一个填充多边形代替几百条 Line：两侧按逐点宽度外扩，首尾各补一个圆头。
    ///
    /// 1.2.10 修复「掉墨白点 + 起笔锯齿」：
    /// - 切向改成中心差分（起笔用前向、收笔用后向）。1.2.9 只看「身后的点」，
    ///   拐角处平均方向可能与实际段方向垂直，左右两侧边界交叉 → 多边形自交，
    ///   Nonzero 填充把交叉区绕数抵消成透明洞，就是用户看到的掉墨白点。
    ///   中心差分在拐角处正好是角平分线，两侧对称外扩，不会交叉。
    /// - 起笔第一个点用 p1-p0 定方向，不再 fallback 到水平 (1,0)：
    ///   竖起笔/斜起笔时边界方向错了，起笔就会拧出锯齿。
    /// - 最近 3 个点的切向依赖「后面的点」，新点到来才能定稿，所以增量时
    ///   回溯重算这几段并写回老段。老点（超过 3 个）仍原地复用，长笔画不重排。
    /// 钢笔有逐点笔锋、尾部宽度会回头改，仍走整笔重建，行为一点不变。
    /// </summary>
    private void RebuildFreeRibbon()
    {
        if (_freeLiveInk && _freeToolKind == ToolKind.Ballpoint)
        {
            RebuildBallpointPolyline();
            return;
        }

        var outline = _freeOutline;
        var startCap = _freeStartCap;
        var endCap = _freeEndCap;
        if (outline is null || startCap is null || endCap is null) return;

        var n = _freePts.Count;
        if (n == 0 || _freeWidths.Count != n) return;

        // 只有「恒定粗细 + 恰好追加一个点」才增量。钢笔尾部会改宽度必须整笔重算；
        // 若某帧一次性来了多个点，插入两段的老推导不成立，也退回整笔重算。
        var incremental = _freeLiveInk
                          && _freeToolKind is ToolKind.Calligraphy or ToolKind.Ballpoint
                          && _freeRibbonBuilt >= 4 && _freeRibbonBuilt == n - 1;
        // 1.8.1 钢笔变宽笔触：只有收锋尾段/新追加点的法线宽度变了，前缀几何保持不变。
        // 只重算脏尾，不再每个事件对整条长笔画从第 0 点做方向/宽度计算。
        var penTailIncremental = _freeLiveInk && _freeToolKind == ToolKind.Pen && _freeRibbonBuilt > 0;
        var rebuildFrom = incremental ? Math.Max(0, _freeRibbonBuilt - 3)
            : penTailIncremental ? Math.Min(_freeRibbonBuilt, Math.Max(0, _freeGeometryDirtyFrom))
            : 0;
        _freeGeometryDirtyFrom = int.MaxValue;

        var calligraphy = _freeLiveInk && _freeToolKind == ToolKind.Calligraphy;
        var attr = calligraphy ? (_freeAttr ?? CurrentInkAttributes()) : null;
        // 1.8.1：书法笔预览改由与生产属性同一角度的椭圆支撑函数计算，不再写死 +45°。
        // 半径 r 是总可见宽度的一半；沿笔画方向平滑，避免报点方向抖动造成一帧粗一帧细。
        var nibAspect = attr is null || attr.Size.Height <= 0 ? HandwritingKernel.CalligraphyAspect
            : Math.Max(1.0, attr.Size.Width / attr.Size.Height);

        while (_freeRibbonLeft.Count < n)
        {
            _freeRibbonLeft.Add(default);
            _freeRibbonRight.Add(default);
        }
        while (_freeRibbonR.Count < n) _freeRibbonR.Add(0);

        for (var i = rebuildFrom; i < n; i++)
        {
            // 中心差分：中间点取 p[i+1]-p[i-1]（角平分线方向），
            // 起笔用前向、收笔用后向；只有单点笔迹才 fallback 到水平。
            double sx, sy;
            if (n == 1)
            {
                sx = 1; sy = 0;
            }
            else if (i == 0)
            {
                sx = _freePts[1].X - _freePts[0].X;
                sy = _freePts[1].Y - _freePts[0].Y;
            }
            else if (i < n - 1)
            {
                sx = _freePts[i + 1].X - _freePts[i - 1].X;
                sy = _freePts[i + 1].Y - _freePts[i - 1].Y;
            }
            else
            {
                sx = _freePts[i].X - _freePts[i - 1].X;
                sy = _freePts[i].Y - _freePts[i - 1].Y;
            }
            if (sx == 0 && sy == 0) { sx = 1; sy = 0; }
            var sl = Math.Sqrt(sx * sx + sy * sy);
            var ux = sx / sl;
            var uy = sy / sl;

            var r = Math.Max(0.4, _freeWidths[i] * 0.5);
            if (calligraphy)
            {
                var theta = Math.Atan2(uy, ux);
                var raw = HandwritingKernel.BroadNibThickness(
                    attr!.Size.Width, nibAspect, HandwritingKernel.CalligraphyNibAngleRadians, theta) * 0.5;
                r = i == 0 ? raw : _freeRibbonR[i - 1] * 0.55 + raw * 0.45;
                var minRadius = attr.Size.Width / nibAspect * 0.5;
                var maxRadius = attr.Size.Width * 0.5;
                r = Math.Clamp(r, minRadius * 0.8, maxRadius * 1.1);
            }
            _freeRibbonR[i] = r;

            _freeRibbonLeft[i] = new Windows.Foundation.Point(
                _freePts[i].X - uy * r, _freePts[i].Y + ux * r);
            _freeRibbonRight[i] = new Windows.Foundation.Point(
                _freePts[i].X + uy * r, _freePts[i].Y - ux * r);
        }
        _freeRibbonBuilt = n;

        outline.StartPoint = _freeRibbonLeft[0];
        if (_freePolylineSegment is not null)
        {
            // 钢笔：每帧宽度/尾段都变，用单个 PointCollection 一次替换整条主墨带，
            // 避免 2N 次逐个 LineSegment.Point 依赖属性通知。
            var ribbonPoints = new PointCollection();
            for (var i = 1; i < n; i++) ribbonPoints.Add(_freeRibbonLeft[i]);
            ribbonPoints.Add(_freeRibbonRight[n - 1]);
            for (var i = n - 2; i >= 0; i--) ribbonPoints.Add(_freeRibbonRight[i]);
            _freeOutlinePoints = ribbonPoints;
            _freePolylineSegment.Points = ribbonPoints;
        }
        else
        {
            // 书法笔：恒定截面只改尾部 3 个 LineSegment 的 Point，实测是最快的增量路径。
            var segs = outline.Segments;
            if (incremental)
            {
                segs.Insert(n - 2, new LineSegment { Point = _freeRibbonLeft[n - 1] });
                ((LineSegment)segs[n - 1]).Point = _freeRibbonRight[n - 1];
                segs.Insert(n, new LineSegment { Point = _freeRibbonRight[n - 2] });
                for (var i = rebuildFrom; i < n - 1; i++)
                {
                    if (i >= 1) ((LineSegment)segs[i - 1]).Point = _freeRibbonLeft[i];
                    ((LineSegment)segs[n + (n - 2 - i)]).Point = _freeRibbonRight[i];
                }
            }
            else
            {
                var needed = 2 * n - 1;
                while (segs.Count < needed) segs.Add(new LineSegment());
                while (segs.Count > needed) segs.RemoveAt(segs.Count - 1);
                for (var i = 1; i < n; i++) ((LineSegment)segs[i - 1]).Point = _freeRibbonLeft[i];
                ((LineSegment)segs[n - 1]).Point = _freeRibbonRight[n - 1];
                for (var i = n - 2; i >= 0; i--)
                    ((LineSegment)segs[n + (n - 2 - i)]).Point = _freeRibbonRight[i];
            }
        }

        SetRibbonCap(startCap, _freePts[0], Math.Max(0.5, _freeRibbonR[0]));
        SetRibbonCap(endCap, _freePts[n - 1], Math.Max(0.5, _freeRibbonR[n - 1]));
    }

    /// <summary>
    /// 1.8.1：圆珠笔预览与提交共用 <see cref="HandwritingKernel.BuildBallpoint"/>。
    /// 预览只负责把内核返回的同一组中心线/线宽交给 XAML 圆角描边，不再维护另一套偏移多边形。
    /// 单点笔迹补一个重合点，让 Round 端帽能画出落笔墨点。
    /// </summary>
    private void RebuildBallpointPolyline()
    {
        var line = _freePolyline;
        var stream = _freeBallpointStream;
        var n = _freePts.Count;
        if (line is null || stream is null || n == 0 || _freeWidths.Count != n || _freeRibbonBrush is null) return;

        var oldRaw = stream.RawCount;
        if (n <= oldRaw) return;
        for (var i = oldRaw; i < n; i++)
            stream.Add(new InkPoint2(_freePts[i].X, _freePts[i].Y));

        // 前三个原始采样阶段输出长度会从 1/2 跳到 12，直接换小点集；
        // 从第四个起点，每多一个采样只替换旧输出末尾 3 点并追加新尾部，不再分配整条 PointCollection。
        if (oldRaw < 3 || stream.RawCount <= 3)
        {
            var reset = new PointCollection();
            foreach (var p in stream.Points) reset.Add(new Point(p.X, p.Y));
            if (reset.Count == 1) reset.Add(reset[0]);
            line.Points = reset;
        }
        else
        {
            var points = line.Points;
            var oldCount = oldRaw * 4; // 两遍 Chaikin 对 N>=3 的输出长度为 4N
            if (points.Count != oldCount)
            {
                // 极少数外部重置导致不同步时回退到全量赋值，保证显示正确优先。
                var repair = new PointCollection();
                foreach (var p in stream.Points) repair.Add(new Point(p.X, p.Y));
                line.Points = repair;
            }
            else
            {
                for (var k = 0; k < 3 && points.Count > 0; k++) points.RemoveAt(points.Count - 1);
                for (var i = oldCount - 3; i < stream.Points.Count; i++)
                {
                    var p = stream.Points[i];
                    points.Add(new Point(p.X, p.Y));
                }
            }
        }

        // 圆珠笔宽度是常量；取本次落笔算出的实际 Size（已含 0.85 系数），不重新发明一套宽度。
        line.Stroke = _freeRibbonBrush;
        line.StrokeThickness = _freeWidths[^1];
    }

    /// <summary>
    /// 0.9.28：把笔尖往回一小段弧长按 smoothstep 收细，形成「一直跟着笔尖」的锋。
    /// 每来一个新点先把上一帧的尖端还原（否则整条尾巴会越写越细），再重算新的。
    /// 收细结果直接写回 _freePressure / _freeWidths，抬笔提交的就是这组数，
    /// 所以写字当下看到的就是成品的样子。
    /// </summary>
    private void ApplyLiveTip()
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            ApplyLiveTipCore();
        }
        finally
        {
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _freeRenderCount++;
            _freeRenderTotalMs += ms;
            if (ms > _freeRenderMaxMs) _freeRenderMaxMs = ms;
            if (_freePts.Count > _freeRenderMaxPoints) _freeRenderMaxPoints = _freePts.Count;
        }
    }

    private void ApplyLiveTipCore()
    {
        if (_freeLiveInk)
        {
            // 阶段 3：统一内核预览/提交同源，不再走旧的左右轮廓填充带。
            RebuildKernelPreview();
            return;
        }

        var n = _freeSegs.Count;
        if (n == 0) return;

        for (var i = _freeTipFrom; i < n; i++)
        {
            if (i >= _freeBaseWidth.Count || i >= _freeBasePressure.Count) break;
            _freeSegs[i].StrokeThickness = _freeBaseWidth[i];
            _freePressure[i] = _freeBasePressure[i];
        }
        _freeTipFrom = n;

        if (!AppSettings.PenTaper || n < 4 || _freeArc.Count < n) return;

        var attr = _freeAttr ?? CurrentInkAttributes();
        var w = attr.Size.Width * _zoom;
        var total = _freeArc[^1];
        var tipLen = Math.Min(total * 0.26, w * 14.0);
        if (total <= w * 4.0 || total >= w * 60.0) return;

        var start = n - 1;
        while (start > 0 && total - _freeArc[start] < tipLen) start--;
        _freeTipFrom = start;

        var strength = Math.Clamp(AppSettings.PenTaperStrength / 100.0, 0.0, 1.0);
        var tipFloor = HandwritingKernel.TaperFloorFor(strength);
        var span = Math.Max(0.001, total - _freeArc[start]);

        for (var i = start; i < n; i++)
        {
            var u = Math.Clamp((_freeArc[i] - _freeArc[start]) / span, 0.0, 1.0);
            var ease = u * u * (3.0 - 2.0 * u);
            var p = (float)(_freeBasePressure[i]
                            + (tipFloor - _freeBasePressure[i]) * ease);
            p = (float)Math.Clamp(p, 0.06, 0.80);
            _freePressure[i] = p;
            _freeSegs[i].StrokeThickness = Math.Max(1.0,
                attr.Size.Width * (0.15 + 0.85 * p) / PenFixedWidthScale * _zoom);
        }
    }

    /// <summary>
    /// 1.2.3 自绘引擎的笔锋：预览和成品共用同一套判据 —— 只改尾部宽度数组，
    /// 不再逐段写 DependencyObject 属性，也不再对长笔画关锋。
    /// </summary>
    private void ApplyLiveTipRibbon()
    {
        var n = _freeWidths.Count;
        if (n == 0) return;
        var changedFrom = _freeTipFrom;

        for (var i = _freeTipFrom; i < n; i++)
        {
            if (i >= _freeBaseWidth.Count || i >= _freeBasePressure.Count) break;
            _freeWidths[i] = _freeBaseWidth[i];
            _freePressure[i] = _freeBasePressure[i];
        }
        _freeTipFrom = n;

        // 1.2.8：书法笔 / 圆珠笔是恒定粗细笔，没有「收笔出锋」这回事。
        // 给它们上钢笔的 taper 会让写字当下的笔尖变细、抬笔成品又恒定 —— 变样。
        if (_freeToolKind is ToolKind.Calligraphy or ToolKind.Ballpoint) return;
        if (!AppSettings.PenTaper || n < 2 || _freeArc.Count < n)
        {
            _freeGeometryDirtyFrom = Math.Min(_freeGeometryDirtyFrom, changedFrom);
            return;
        }

        var attr = _freeAttr ?? CurrentInkAttributes();
        var w = Math.Max(0.8, attr.Size.Width);
        var total = _freeArc[^1];

        // 点和极短的顿笔没有「尾」可收；除此之外一律出锋。
        // 老代码还有个 total >= w*60 的上限，长横/长竖写到一半笔锋突然消失，
        // 这正是用户说的「笔锋有时有有时没有」——1.2.3 去掉它。
        if (total <= w * 3.0)
        {
            _freeGeometryDirtyFrom = Math.Min(_freeGeometryDirtyFrom, changedFrom);
            return;
        }

        var tipLen = Math.Min(total * 0.30, w * 16.0);
        var start = n - 1;
        while (start > 0 && total - _freeArc[start] < tipLen) start--;
        _freeTipFrom = start;
        _freeGeometryDirtyFrom = Math.Min(_freeGeometryDirtyFrom, Math.Min(changedFrom, start));

        var strength = Math.Clamp(AppSettings.PenTaperStrength / 100.0, 0.0, 1.0);
        var tipFloor = HandwritingKernel.TaperFloorFor(strength);
        // 与 PenSmoothPoints 的 0.82 平台一致：最后 18% 停在 tipFloor，
        // 渲染器对逐点压力做平滑时才收得干净。
        var span = Math.Max(0.001, total - _freeArc[start]) * 0.82;

        for (var i = start; i < n; i++)
        {
            var p = (float)HandwritingKernel.TaperedPressure(_freeBasePressure[i], _freeArc[i] - _freeArc[start], span, tipFloor);
            _freePressure[i] = p;
            _freeWidths[i] = HandwritingKernel.FountainPreviewWidth(attr.Size.Width, p);
        }
    }

    /// <summary>
    /// 阶段 3：把这一笔的原始采样交给生产内核，得到湿墨/干墨共用的中心线+逐点宽度。
    /// 参数映射沿用探针已验证的数值：书法笔长轴 10 / 比 2.2，钢笔基准宽度 8（_width=4）。
    /// </summary>
    private (List<InkPoint2> Centerline, List<double> Widths) BuildKernelGeometry()
    {
        var samples = new List<InkSample>(_freePts.Count);
        for (var i = 0; i < _freePts.Count; i++)
        {
            var raw = i < _freeRawPressure.Count ? _freeRawPressure[i] : _freePressure[i];
            samples.Add(new InkSample(_freePts[i].X, _freePts[i].Y, raw, i * 8.0));
        }

        var attr = _freeAttr ?? CurrentInkAttributes();
        switch (_freeToolKind)
        {
            case ToolKind.Ballpoint:
            {
                var s = HandwritingKernel.BuildBallpoint(samples, Math.Max(1.0, attr.Size.Width));
                return (s.Centerline.ToList(), Enumerable.Repeat(s.Width, s.Centerline.Count).ToList());
            }
            case ToolKind.Calligraphy:
            {
                var longAxis = CalligraphyLongAxis();
                var pressureAmount = 0.28 * Math.Clamp(AppSettings.CalligraphyPressure / 50.0, 0.0, 2.0);
                var s = HandwritingKernel.BuildCalligraphy(samples, longAxis, 2.2,
                    HandwritingKernel.CalligraphyNibAngleRadians, pressureAmount, 0.75, true);
                return (s.Centerline.ToList(), s.Widths.ToList());
            }
            default:
            {
                var baseWidth = Math.Max(1.0, _width * 2.0) * PenSizeScale(ToolKind.Pen);
                var strength = AppSettings.PenTaper ? AppSettings.PenTaperStrength / 100.0 : 0.0;
                var s = HandwritingKernel.BuildFountain(samples, baseWidth,
                    AppSettings.PenPressure, strength, 1.0, 1.5);
                return (s.Centerline.ToList(), s.Widths.ToList());
            }
        }
    }

    /// <summary>
    /// 阶段 3：湿墨预览。用一组复用的圆角 Line 段画内核给出的中心线；
    /// 不用左右轮廓闭合多边形，急转处不会再自交成白洞/墨团。
    /// </summary>
    private void RebuildKernelPreview()
    {
        if (_freePts.Count == 0) return;

        var (center, widths) = BuildKernelGeometry();
        _freeKernelCenterline = center;
        _freeKernelWidths = widths;
        _freeWidths.Clear();
        _freeWidths.AddRange(widths);

        // 让 _freePressure 与抬笔提交的压力同源：自检和日志读到的“预览末端压力”
        // 就是 InkStroke 里真正写入的压力，而不是旧的平滑压力数组。
        _freePressure.Clear();
        _freeBasePressure.Clear();
        var penBaseWidth = Math.Max(1.0, _width * 2.0) * PenSizeScale(ToolKind.Pen);
        var calligBaseWidth = CalligraphyLongAxis();
        for (var i = 0; i < widths.Count; i++)
        {
            // 钢笔、书法笔都由内核逐点宽度反算压力，收锋/横细竖粗/提按湿干同源；
            // 圆珠笔恒定截面给 0.5。书法笔的 baseWidth 取内核长轴（竖画最大宽度）。
            var p = _freeToolKind == ToolKind.Pen
                ? KernelWidthToPressure(widths[i], penBaseWidth)
                : _freeToolKind == ToolKind.Calligraphy
                    ? KernelWidthToPressure(widths[i], calligBaseWidth)
                    : 0.5f;
            _freePressure.Add(p);
            _freeBasePressure.Add(p);
        }

        var attr = _freeAttr ?? CurrentInkAttributes();
        var color = attr.DrawAsHighlighter
            ? Windows.UI.Color.FromArgb(0x66, attr.Color.R, attr.Color.G, attr.Color.B)
            : attr.Color;
        var brush = _freeRibbonBrush ??= new SolidColorBrush(color);
        var host = EnsureLiveHost();

        var need = Math.Max(1, center.Count - 1);
        while (_kernelPreviewSegs.Count < need)
        {
            var line = new Line
            {
                Stroke = brush,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            _kernelPreviewSegs.Add(line);
            host.Children.Add(line);
        }
        for (var i = 0; i < _kernelPreviewSegs.Count; i++)
            _kernelPreviewSegs[i].Visibility = i < need ? Visibility.Visible : Visibility.Collapsed;

        if (center.Count == 1)
        {
            var only = _kernelPreviewSegs[0];
            only.X1 = only.X2 = center[0].X;
            only.Y1 = only.Y2 = center[0].Y;
            only.StrokeThickness = Math.Max(0.5, widths.Count > 0 ? widths[0] : 1.0);
            return;
        }

        for (var i = 1; i < center.Count; i++)
        {
            var line = _kernelPreviewSegs[i - 1];
            // 抬笔停顿会攒下一串几乎重合的点；圆角 Line 在这里反复画圆帽，
            // 尾部就成了"墨团"，看起来像收笔变粗。距离小于半像素的段直接丢掉。
            if (InkPoint2.Distance(center[i - 1], center[i]) < 0.05)
            {
                line.Visibility = Visibility.Collapsed;
                continue;
            }
            line.Visibility = Visibility.Visible;
            line.X1 = center[i - 1].X;
            line.Y1 = center[i - 1].Y;
            line.X2 = center[i].X;
            line.Y2 = center[i].Y;
            line.StrokeThickness = Math.Max(0.5, (widths[i - 1] + widths[i]) * 0.5);
        }
    }

    private void ClearFreeSegs()
    {
        _freeRenderTimer?.Stop();
        if (_liveHost is not null)
        {
            ClearLiveHost();      // 整层摘掉，里面的预览段一起消失
        }
        else
        {
            foreach (var seg in _freeSegs) RulerInkLayer.Children.Remove(seg);
        }
        // 1.2.3：自绘路线的 Path 随 _liveHost 一起摘掉；直尺老路线没有它。
        _freeRibbon = null;
        _freePolyline = null;
        _freeBallpointStream = null;
        _freeRibbonCaps = null;
        _freeRibbonBrush = null;
        _freeRibbonGeo = null;
        _freeCapGeo = null;
        _freeOutline = null;
        _freePolylineSegment = null;
        _freeOutlinePoints = null;
        _freeStartCap = null;
        _freeEndCap = null;
        _freeRibbonLeft.Clear();
        _freeRibbonRight.Clear();
        _freeRibbonR.Clear();
        _freeRibbonBuilt = 0;
        _kernelPreviewSegs.Clear();
        _freeKernelCenterline.Clear();
        _freeKernelWidths.Clear();
        _freeSegs.Clear();
        _freeRawPressure.Clear();
        _freeBaseWidth.Clear();
        _freeBasePressure.Clear();
        _freeWidths.Clear();
        _freeArc.Clear();
        _freeTipFrom = 0;
        _freeAttr = null;
    }

    /// <summary>
    /// 抬笔：把采样点提交成真笔迹（每点压力都带上，笔锋不丢）。
    ///
    /// 0.9.28 自绘引擎下，逐点压力就是预览里那组（含笔尖收细），且
    /// <c>IgnorePressure</c> 必须改回 false —— 否则 InkPresenter 按固定压感 0.5
    /// 重画整条线，笔锋当场消失，又变回「抬笔后整体一变」。
    /// 摘笔后系统不会发 StrokesCollected，补页 / 美化 / 自动滚动这些原本
    /// 挂在那一帧的收尾，都在这里手动补上。
    /// </summary>
    private void CommitFreehand()
    {
        var page = _rulerDrawPage;
        var live = _freeLiveInk;
        InkStroke? committed = null;

        // 1.2.7：按住期间已经变成规则形状了 —— 抬笔直接提交这个形状，
        // 不走「手绘点 → 0.6 秒后再认一次」那条路（不会先弹回手抖线）。
        var morph = live ? _selfDrawMorphShape : null;
        List<InkStroke>? madeStrokes = null;

        if (morph is not null && page?.Container is { } morphBox)
        {
            try
            {
                var attr = CloneAttributes(_freeAttr ?? CurrentInkAttributes());
                attr.FitToCurve = true;
                // 1.2.8：形状也用当前笔的原生笔尖。钢笔维持圆头 + 逐点压力；
                // 书法笔/圆珠笔保留扁头/固定圆头与恒定粗细，形状看起来和用这支笔
                // 手画的一致，不会「一变形就换成另一种笔」。
                if (_freeToolKind is ToolKind.Pen)
                {
                    attr.IgnorePressure = false;
                    attr.PenTip = PenTipShape.Circle;
                    attr.PenTipTransform = System.Numerics.Matrix3x2.Identity;
                }

                madeStrokes = BuildSnapInk(morph, attr);
                if (madeStrokes.Count > 0)
                {
                    morphBox.AddStrokes(madeStrokes);
                    committed = madeStrokes[0];
                    _active?.Dirty.Add(page.Index);
                    foreach (var s in madeStrokes) page.BeautifySettled.Add(s.Id);
                    if (!_suppressUndo)
                        Record(new UndoStep
                        {
                            Page = page.Index, LayerId = ActiveLayerId(page), Added = madeStrokes
                        });
                    InkProbe.Log($"SNAP selfdraw commit {morph.Kind} shape-strokes={madeStrokes.Count}");
                }
            }
            catch (Exception ex)
            {
                InkProbe.Log($"SNAP selfdraw commit fail {ex.GetType().Name} {ex.Message}");
                madeStrokes = null;
                committed = null;
            }
        }
        else if (page?.Ink is { } ink && page.Container is { } container && _freePts.Count > 0)
        {
            // 0.9.28：自绘引擎的 _freePts 本来就是页内坐标（预览也画在页面层），
            // 直接提交即可 —— 这是「写在哪就落在哪」的关键。
            // 老直尺路径仍是视口坐标、画在 RulerInkLayer，才需要反向变换。
            var toPage = live ? null : Viewport.TransformToVisual(ink);

            var pts = new List<InkPoint>(_freePts.Count + 1);
            if (live && _freeKernelCenterline.Count > 0)
            {
                // 干墨直接用湿墨那一组内核中心线。钢笔、书法笔都把内核逐点宽度反算成
                // InkPresenter 压力（Size 用各自最大宽度），成品线宽 = Size×(0.15+0.85p)/0.575
                // 恰好等于内核宽度——收锋、横细竖粗、提按湿干同源，不再有固定椭圆盖章的串珠。
                // 圆珠笔恒定截面给 0.5。
                var penBaseWidth = Math.Max(1.0, _width * 2.0) * PenSizeScale(ToolKind.Pen);
                var calligBaseWidth = CalligraphyLongAxis();
                for (var i = 0; i < _freeKernelCenterline.Count; i++)
                {
                    var hasWidth = i < _freeKernelWidths.Count;
                    var p = _freeToolKind == ToolKind.Pen && hasWidth
                        ? KernelWidthToPressure(_freeKernelWidths[i], penBaseWidth)
                        : _freeToolKind == ToolKind.Calligraphy && hasWidth
                            ? KernelWidthToPressure(_freeKernelWidths[i], calligBaseWidth)
                            : 0.5f;
                    var c = _freeKernelCenterline[i];
                    pts.Add(new InkPoint(new Point(c.X, c.Y), p));
                }
            }
            else
            {
                var fixedPressure = live && _freeToolKind is ToolKind.Calligraphy or ToolKind.Ballpoint;
                for (var i = 0; i < _freePts.Count; i++)
                {
                    var local = toPage is null ? _freePts[i] : toPage.TransformPoint(_freePts[i]);
                    pts.Add(new InkPoint(local, fixedPressure ? 0.5f : _freePressure[i]));
                }
            }

            // 只点了一下：补一个极近的点，否则构不出笔迹
            if (pts.Count == 1)
                pts.Add(new InkPoint(
                    new Windows.Foundation.Point(pts[0].Position.X + 0.1, pts[0].Position.Y + 0.1),
                    pts[0].Pressure));

            try
            {
                var attr = CurrentInkAttributes();
                if (live)
                {
                    // 阶段 3：内核中心线已经平滑过，成品一律关掉系统曲线拟合，避免抬笔抖一下。
                    attr.FitToCurve = false;
                    if (_freeToolKind is ToolKind.Pen)
                    {
                        var baseWidth = Math.Max(1.0, _width * 2.0) * PenSizeScale(ToolKind.Pen);
                        // 实测（--ink-width-calib）：干墨线宽 = Size × (0.15+0.85p) / 0.575。
                        // 压力反算里已经乘过 0.575，这里再用 baseWidth/0.575 就除了两次，
                        // 整笔会放大 1/0.575≈1.74 倍。Size 直接用 baseWidth 才与湿墨同宽。
                        var renderSize = Math.Max(1.0, baseWidth);
                        attr.Size = new Windows.Foundation.Size(renderSize, renderSize);
                        attr.PenTip = PenTipShape.Circle;
                        attr.PenTipTransform = System.Numerics.Matrix3x2.Identity;
                        attr.IgnorePressure = false;
                    }
                    else if (_freeToolKind is ToolKind.Calligraphy)
                    {
                        // 圆笔尖 + 逐点压力，Size = 内核长轴。横细竖粗/收锋全部由内核宽度
                        // 经压力反算表达（见 KernelWidthToPressure），不再用固定椭圆盖章——
                        // 那种做法在密集采样点上反复盖章，收笔就堆成串珠墨团。
                        var longAxis = CalligraphyLongAxis();
                        var renderSize = Math.Max(1.0, longAxis);
                        attr.Size = new Windows.Foundation.Size(renderSize, renderSize);
                        attr.PenTip = PenTipShape.Circle;
                        attr.PenTipTransform = System.Numerics.Matrix3x2.Identity;
                        attr.IgnorePressure = false;
                    }
                    else if (_freeToolKind is ToolKind.Ballpoint)
                    {
                        var w = Math.Max(1.0, attr.Size.Width);
                        attr.Size = new Windows.Foundation.Size(w, w);
                        attr.PenTip = PenTipShape.Circle;
                        attr.PenTipTransform = System.Numerics.Matrix3x2.Identity;
                        attr.IgnorePressure = true;
                    }
                }

                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(attr);
                var stroke = builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);

                container.AddStroke(stroke);
                committed = stroke;
                _active?.Dirty.Add(page.Index);
                if (!_suppressUndo)
                    Record(new UndoStep
                    {
                        Page = page.Index, LayerId = ActiveLayerId(page), Added = [stroke]
                    });

                InkProbe.Log($"LIVE-INK commit pts={pts.Count} live={live} "
                             + $"p0={pts[0].Pressure:0.000} pEnd={pts[^1].Pressure:0.000} "
                             + $"ignorePressure={attr.IgnorePressure}");
            }
            catch (Exception ex)
            {
                InkProbe.Log($"FREEHAND commit failed: {ex.GetType().Name} {ex.Message}");
            }
        }

        if (_freeLiveInk && _freeRenderCount > 0)
        {
            InkProbe.Log($"LIVE-INK perf tool={_freeToolKind} renders={_freeRenderCount} "
                         + $"points={_freePts.Count} maxPts={_freeRenderMaxPoints} "
                         + $"totalMs={_freeRenderTotalMs:F1} avgMs={_freeRenderTotalMs / _freeRenderCount:F3} "
                         + $"maxMs={_freeRenderMaxMs:F3}");
        }

        _freePts.Clear();
        _freePressure.Clear();
        ClearFreeSegs();
        EndRulerDraw();

        // 按住即变的形状已经落纸：直接弹缩放框，不再排保底识别
        if (morph is not null && madeStrokes is not null && page is not null)
            ShowSnapHandles(page, morph, madeStrokes, page.Index, ActiveLayerId(page));

        // 摘笔后 StrokesCollected 不会来，下面这些收尾原本都挂那一帧
        if (live && committed is not null && page is not null && _active is { } session)
        {
            // 写到最后一页立刻补一页空白，用户不用先滑到底
            if (session.Doc is null && page.Index == session.Pages.Count - 1)
                AppendBlankPage(session);

            // 自动美化：延迟一小会儿再分析，连着写的时候不要每一笔都跑
            if (madeStrokes is null) ScheduleBeautify(page);

            // 一笔成型：摘笔后系统不会发 StrokesCollected，「松手 0.6 秒后
            // 认形状」这条保底路径要自己排一次，否则功能会整条静默失效。
            // 1.2.7：按住即变已经提交形状了，这里绝不能再认一次。
            if (madeStrokes is null && AppSettings.SnapShapes && page.Container is { } snapBox)
                QueueSnapFallback(page, snapBox, committed, page.Index,
                    ActiveLayerId(page), requireHold: true);

            // 写到视口边缘就把纸推一段
            if (page.Ink is { } liveInk)
                AutoScrollAfterStroke(liveInk, new List<InkStroke> { committed });
        }

        ScheduleSave();
    }

    /// <summary>这个视口坐标是不是落在这一页纸上。</summary>
    private bool PosInPage(PageView page, Windows.Foundation.Point pos)
    {
        if (page.Ink is null || page.Ink.ActualWidth <= 0) return false;

        var rect = page.Ink.TransformToVisual(Viewport).TransformBounds(
            new Windows.Foundation.Rect(0, 0, page.Ink.ActualWidth, page.Ink.ActualHeight));

        return rect.Contains(pos);
    }

    /// <summary>同上，但按页面容器判定：墨迹层还没建出来时的兜底。</summary>
    private bool PosInFrame(PageView page, Windows.Foundation.Point pos)
    {
        var frame = page.Frame;
        if (frame.ActualWidth <= 0 || frame.ActualHeight <= 0) return false;

        var rect = frame.TransformToVisual(Viewport).TransformBounds(
            new Windows.Foundation.Rect(0, 0, frame.ActualWidth, frame.ActualHeight));

        return rect.Contains(pos);
    }

    /// <summary>把预览线挪到当前的起止点（颜色和粗细跟着当前笔走）。</summary>
    private void UpdateRulerPreview()
    {
        if (!_rulerDrawing) return;

        if (_rulerDrawPreview is null)
        {
            _rulerDrawPreview = new Line
            {
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            RulerInkLayer.Children.Add(_rulerDrawPreview);
        }

        var attr = CurrentInkAttributes();

        var color = attr.Color;
        if (attr.DrawAsHighlighter)
            color = Windows.UI.Color.FromArgb(0x66, color.R, color.G, color.B);

        _rulerDrawPreview.Stroke = new SolidColorBrush(color);

        // 笔宽是页内 DIP，预览线在视口坐标系里，要跟着缩放
        _rulerDrawPreview.StrokeThickness = Math.Max(1, attr.Size.Width * _zoom);

        _rulerDrawPreview.X1 = _rulerDrawStart.X;
        _rulerDrawPreview.Y1 = _rulerDrawStart.Y;
        _rulerDrawPreview.X2 = _rulerDrawEnd.X;
        _rulerDrawPreview.Y2 = _rulerDrawEnd.Y;
    }

    /// <summary>笔抬起：把预览线提交成一条真正的笔迹（存盘、撤销、导出全都认它）。</summary>
    private void CommitRulerDraw()
    {
        if (!_rulerDrawing) return;

        var page = _rulerDrawPage;
        var startView = _rulerDrawStart;
        var endView = _rulerDrawEnd;

        // 只是点了尺子一下、没拖动：不留笔迹
        var valid = page?.Ink is not null && page.Container is not null
                    && Math.Abs(endView.X - startView.X) + Math.Abs(endView.Y - startView.Y) >= 3;

        // 先提交直线、再恢复笔：恢复之后墨迹层又会开始收笔，
        // 万一它把这一笔的收尾也收进去，纸上就多出一截手抖的尾巴
        InkStroke? stroke = null;
        if (valid) stroke = SubmitRulerLine(page!, startView, endView);

        EndRulerDraw();

        if (stroke is not null) ScheduleSave();
    }

    /// <summary>
    /// 把一条「视口坐标的直线段」提交成这一页的真笔迹。
    ///
    /// 单独抽出来是为了能被自检直接调到：实时画线的接管依赖真实笔输入，
    /// 自动化跑不了，但「提交直线」这段链路必须验证过才敢发版。
    /// </summary>
    private InkStroke? SubmitRulerLine(PageView page, Windows.Foundation.Point startView,
                                      Windows.Foundation.Point endView)
    {
        if (page.Ink is not { } ink || page.Container is not { } container) return null;

        var toPage = Viewport.TransformToVisual(ink);
        var a = toPage.TransformPoint(startView);
        var b = toPage.TransformPoint(endView);

        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(CurrentInkAttributes());

        var stroke = builder.CreateStrokeFromInkPoints(
            new[] { new InkPoint(a, 1.0f), new InkPoint(b, 1.0f) },
            System.Numerics.Matrix3x2.Identity);

        container.AddStroke(stroke);

        _active?.Dirty.Add(page.Index);
        if (!_suppressUndo) Record(new UndoStep { Page = page.Index, LayerId = ActiveLayerId(page), Added = [stroke] });

        return stroke;
    }

    /// <summary>这一笔作废：指针被系统抢走、切页、关尺子。</summary>
    private void CancelRulerDraw()
    {
        if (!_rulerDrawing) return;
        EndRulerDraw();
    }

    /// <summary>收尾：撤掉预览（直线和自由书写两种）、把笔还给墨迹层。</summary>
    private void EndRulerDraw()
    {
        _rulerDrawing = false;
        _rulerLine = false;
        _rulerDrawPage = null;

        if (_rulerDrawPreview is not null)
        {
            RulerInkLayer.Children.Remove(_rulerDrawPreview);
            _rulerDrawPreview = null;
        }

        _freePts.Clear();
        _freePressure.Clear();
        CancelSelfDrawMorph();
        ClearFreeSegs();
        _freePageTransform = null;

        ApplyPagePenInput();
    }

    /// <summary>
    /// 尺子打开时，把落在尺边附近的笔迹拉成直线。
    /// 返回被换掉的原笔画，调用方据此把"没被换的"那些正常记进撤销。
    /// </summary>
    private HashSet<InkStroke> StraightenWithRuler(PageView page, IReadOnlyList<InkStroke> strokes)
    {
        var done = new HashSet<InkStroke>();
        if (Ruler.Visibility != Visibility.Visible) return done;
        if (page.Container is not { } container || strokes.Count == 0) return done;
        if (page.Ink is not { } ink) return done;

        // 页内坐标 ↔ 视口坐标一律交给视觉树换算。
        //
        // 以前手写成 p*zoom + PageOffset，漏了页面自己在画布里的位移
        // （LayoutPages 里 Canvas.SetLeft/SetTop(page.Frame, x, page.Top)）：
        // 第一页 Top=0 还看不出来，翻到第二页后纵向整体偏出一整页高，
        // 屏幕上笔尖贴着尺边，算出来却离了几千 DIP —— 判定恒定不吸附。
        var toView = ink.TransformToVisual(Viewport);
        var toPage = Viewport.TransformToVisual(ink);

        var replaced = new List<InkStroke>();
        var originals = new List<InkStroke>();

        foreach (var stroke in strokes)
        {
            var points = stroke.GetInkPoints();
            if (points.Count < 2) continue;

            var viewPts = new List<Point>(points.Count);
            foreach (var ip in points) viewPts.Add(toView.TransformPoint(ip.Position));

            // 看整笔有没有贴着尺子画，而不是只看落笔点
            if (!Ruler.TrySnapStroke(viewPts, out var topEdge)) continue;

            // 首尾都投影到**同一条**尺边所在的直线：两端各投各的边会得到斜穿尺子的线
            var a = Ruler.ProjectOntoEdge(viewPts[0], topEdge);
            var b = Ruler.ProjectOntoEdge(viewPts[^1], topEdge);

            var pa = toPage.TransformPoint(a);
            var pb = toPage.TransformPoint(b);

            // 两个点几乎重合时不要替换，否则会得到一条看不见的笔迹
            if (Math.Abs(pa.X - pb.X) + Math.Abs(pa.Y - pb.Y) < 2) continue;

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(CloneAttributes(stroke.DrawingAttributes));
            var straight = builder.CreateStrokeFromInkPoints(
                new[] { new InkPoint(pa, 1.0f), new InkPoint(pb, 1.0f) },
                System.Numerics.Matrix3x2.Identity);

            originals.Add(stroke);
            replaced.Add(straight);
        }

        if (replaced.Count == 0) return done;

        Container_Replace(container, originals, replaced, page.Index, ActiveLayerId(page));
        foreach (var s2 in originals) done.Add(s2);
        return done;
    }

    /// <summary>删掉旧笔迹、加入新笔迹，并作为一步撤销记下来。</summary>
    private void Container_Replace(InkContainer container, List<InkStroke> oldOnes, List<InkStroke> newOnes, int pageIndex, string? layerId = null)
    {
        RemoveStrokes(container, oldOnes);
        container.AddStrokes(newOnes);

        // 原来的"新增这一笔"已经不存在了（笔迹被换掉了），这一步整个覆盖掉
        if (!_suppressUndo)
        {
            Record(new UndoStep { Page = pageIndex, LayerId = layerId, Added = newOnes, Removed = oldOnes });
        }
    }

    // ==================== 钢笔的笔迹（0.9.26 重做） ====================
    //
    // 0.9.25 的做法是「把一笔切成主体 + 两段笔尖，宽度 1.0 / 0.52 / 0.18」。
    // 用户录屏反馈「钢笔书写很不好看」，放大帧里能看清两个毛病：
    //  · 末段只有 18% 宽，每个收笔都拖出一根针尖鼠尾；
    //  · 三段是**固定宽度**的硬台阶，同一笔画里一段粗一段细，像软笔乱甩。
    // 再叠加系统压感未经约束（Surface Pen 抬笔时压力骤降），笔画中段也忽粗忽细。
    // 所以三段式整个作废，别再往回捡。
    //
    // 0.9.27 定案（整笔**始终只有一条笔迹**）：
    //  1. **写字过程中不再跟着力度忽粗忽细**：钢笔的绘制属性改成 IgnorePressure=true，
    //     湿墨按固定压感 0.5 画，线宽恒为 Size × (0.15+0.85×0.5) = Size × 0.575。
    //     以前湿墨读系统压感，Surface Pen 单帧尖峰 + 抬笔压力骤降会被实时画出来，
    //     用户说的「写字的时候一直在跳」就是它。
    //  2. 抬笔后的成品，主体压力也取 0.50 → 线宽同样是 Size × 0.575，
    //     **和湿墨逐像素对齐**，替换时整笔不再「啪」地变粗变细。
    //     注意成品必须把 IgnorePressure 改回 false，否则笔锋的压力曲线会被忽略。
    //  3. 压力灵敏度只控制主体窄带有多宽（默认 ±0.055），出墨只在快写处轻微扣压。
    //  4. 「笔锋」= 收笔最后约 26% 弧长里，压力用 smoothstep **绝对插值**到 tipFloor，
    //     不做乘法（乘法会让系统抬笔压感把末端乘成细针，0.9.25 就是这么翻车的）。
    //     tipFloor 由「笔锋大小」滑条决定：0% ≈ 主体 75% 宽，65% ≈ 47%，100% ≈ 35%，
    //     有硬下限，**永远不会变成针尖**。点、顿笔、长直线 / 大圈大框不出锋。
    //
    // 一条笔迹这个约束是硬性的：拆段会让「自动美化」按笔画数判字失败，
    // 也会让「按住不动变直线 / 形状」认不到这一笔。

    /// <summary>
    /// 0.9.25 出墨速度对「整笔基础粗细」的影响。放在绘制属性里，
    /// 湿墨（按住时看到的那一笔）和抬笔后重建的成品才会一样粗，不会跳一下。
    /// </summary>
    /// <summary>
    /// InkPresenter 在 IgnorePressure=true 时按固定压感 0.5 画，实测线宽是
    /// Size × (0.15 + 0.85 × 0.5) = Size × 0.575。直尺实时预览要照这个系数，
    /// 否则预览比真正的钢笔粗一截。
    /// </summary>
    private const double PenFixedWidthScale = 0.575;

    private static double PenSizeScale(ToolKind tool)
    {
        var flow = (tool == ToolKind.Pen ? AppSettings.PenFlow : AppSettings.CalligraphyFlow) / 100.0;
        // 60% 是默认值，必须恰好等于 1.0：装完新版本第一笔就和 0.9.24 一样粗。
        // 低于默认收细（出墨少），高于默认略微放粗（出墨多）。
        return 1.0 + (flow - 0.60) * 0.45;   // 0% → 0.73 倍，100% → 1.18 倍
    }

    /// <summary>
    /// 书法笔内核的长轴直径（竖画最大宽度）。内核宽度落在 [longAxis/aspect, longAxis]。
    /// 湿墨几何、干墨 Size、压力反算三处必须共用这一个值，否则湿干宽度对不上。
    /// </summary>
    private double CalligraphyLongAxis()
        => Math.Clamp(0.8 + _width * 2.3, 2.0, 24.0);

    /// <summary>
    /// 把内核逐点宽度反算成 InkPresenter 压力。实测干墨线宽 = Size×(0.15+0.85p)/0.575，
    /// 以 baseWidth（该笔种的最大宽度）为 Size 时，本式让成品宽度恰好等于内核宽度。
    /// 钢笔与书法笔共用：这样收锋、横细竖粗、提按都由内核唯一决定，湿干同源。
    /// </summary>
    private static float KernelWidthToPressure(double width, double baseWidth)
        => (float)Math.Clamp((width * PenFixedWidthScale / baseWidth - 0.15) / 0.85, 0.02, 1.0);

    /// <summary>
    /// 按「压力灵敏度 + 出墨速度」重写一笔的点串压力。
    ///
    /// <para>InkPresenter 的压感→线宽映射是 w = Size × (0.15 + 0.85 × p)，逐点压力会被
    /// 平滑抹开（见上面笔锋那节的实测）。所以这里不做「用尖压做笔锋」这种阶跃，
    /// 只做**平缓的整体响应**：灵敏度把 p 往 0.5 收（0% 就是完全恒定），出墨速度按
    /// 相邻点间距（≈行笔速度）在快写处缓缓扣一点压力，做出飞白感。</para>
    /// </summary>
    private static List<InkPoint>? PenDynamicsPoints(InkStroke source, ToolKind tool)
    {
        var pts = source.GetInkPoints();
        if (pts.Count == 0) return null;

        var sens = (tool == ToolKind.Pen
            ? AppSettings.PenPressure : AppSettings.CalligraphyPressure) / 100.0;
        var flow = (tool == ToolKind.Pen
            ? AppSettings.PenFlow : AppSettings.CalligraphyFlow) / 100.0;

        // 两个默认值（50% / 60%）＝ 完全保持系统原来的压感与出墨，
        // 一笔都不用重建，老用户的手感一点不变，也不会平白多一步撤销。
        if (Math.Abs(sens - 0.5) < 0.001 && Math.Abs(flow - 0.6) < 0.001) return null;

        // 系统按时间近似均匀采样，相邻点距离就是行笔速度的代理量
        var n = pts.Count;
        var dist = new double[n];
        var positive = new List<double>(n);
        for (var i = 1; i < n; i++)
        {
            var dx = pts[i].Position.X - pts[i - 1].Position.X;
            var dy = pts[i].Position.Y - pts[i - 1].Position.Y;
            dist[i] = Math.Sqrt(dx * dx + dy * dy);
            if (dist[i] > 0.001) positive.Add(dist[i]);
        }

        positive.Sort();
        var reference = positive.Count > 0 ? positive[positive.Count / 2] : 1.0;
        if (reference < 0.5) reference = 0.5;

        var result = new List<InkPoint>(n);
        for (var i = 0; i < n; i++)
        {
            var raw = Math.Clamp((double)pts[i].Pressure, 0.0, 1.0);

            // 50% = 原样（gain=1）；0% = 完全恒定粗细；100% = 压感反差加倍
            var gain = sens * 2.0;
            var p = 0.5 + gain * (raw - 0.5);

            // 只有比默认「出墨慢」才在快写处断墨，默认 60% 时 starve 恒为 0
            var speed = dist[i] / reference;
            var dry = Math.Max(0.0, 0.60 - flow) / 0.60;
            var starve = dry * 0.55 * Math.Clamp((speed - 1) / 3.0, 0.0, 1.0);
            p *= 1 - starve;

            // 下限 0.22：压得太低渲染器会把整笔压到四成宽，反而不像出墨少
            result.Add(new InkPoint(pts[i].Position, (float)Math.Clamp(p, 0.22, 1.0)));
        }

        return result;
    }

    /// <summary>
    /// 0.9.27 钢笔专用：把系统笔迹的点压力改写成「与湿墨等宽的主体 + 明显收锋」。
    /// 坐标一个不动、只改压力，整笔仍然是一条笔迹（不切段、不拆笔画数）。
    /// </summary>
    private static List<InkPoint> PenSmoothPoints(InkStroke source, bool taper)
    {
        var src = source.GetInkPoints();
        var n = src.Count;
        if (n == 0) return [];

        var sens = AppSettings.PenPressure / 100.0;
        var flow = AppSettings.PenFlow / 100.0;
        var w = Math.Max(0.8, (source.DrawingAttributes.Size.Width
                               + source.DrawingAttributes.Size.Height) / 2);

        // 弧长 + 相邻点距离（≈行笔速度）
        var acc = new double[n];
        var dist = new double[n];
        var positive = new List<double>(n);
        for (var i = 1; i < n; i++)
        {
            var dx = src[i].Position.X - src[i - 1].Position.X;
            var dy = src[i].Position.Y - src[i - 1].Position.Y;
            dist[i] = Math.Sqrt(dx * dx + dy * dy);
            acc[i] = acc[i - 1] + dist[i];
            if (dist[i] > 0.001) positive.Add(dist[i]);
        }
        positive.Sort();
        var reference = positive.Count > 0 ? positive[positive.Count / 2] : 1.0;
        if (reference < 0.5) reference = 0.5;
        var len = acc[n - 1];

        // 原始压感先做 5 点滑动平均：Surface Pen 的单帧压力尖峰，
        // 就是「同一笔画里忽粗忽细」的主要来源
        var smooth = new double[n];
        for (var i = 0; i < n; i++)
        {
            double sum = 0;
            var cnt = 0;
            for (var k = -2; k <= 2; k++)
            {
                var j = i + k;
                if (j < 0 || j >= n) continue;
                sum += Math.Clamp((double)src[j].Pressure, 0.0, 1.0);
                cnt++;
            }
            smooth[i] = sum / cnt;
        }

        // 正常笔画一律做同样的收笔。别用「像不像字」去挑笔画：
        // 相邻两笔一个出锋一个不出，视觉上反而更乱。
        // 1.2.3：去掉了原来的 len < 60w 上限 —— 长横、长竖、长撇同样要出锋，
        // 这才是 StarNote 那种「每一笔收尾都干净」的手感。只有点和极短顿笔不收。
        var doTaper = taper && len > w * 3.0;
        var tipStart = doTaper
            ? Math.Max(0.0, len - Math.Min(len * 0.26, w * 14.0))
            : double.MaxValue;
        var tipSpan = doTaper ? Math.Max(0.001, len - tipStart) : 1.0;

        // 笔锋大小 0~100 → 末端压力的硬下限。0.06 是安全线：
        // 再低就会被渲染器拉成 0.9.25 那种细针鼠尾。
        var strength = Math.Clamp(AppSettings.PenTaperStrength / 100.0, 0.0, 1.0);
        var tipFloor = HandwritingKernel.TaperFloorFor(strength);

        // 主体以 0.50 为中心：IgnorePressure=true 的湿墨正好也是固定压感 0.5，
        // 抬笔替换时整笔粗细逐像素对齐，不会再「跳」一下。
        var amp = 0.01 + sens * 0.10;      // 0% 几乎恒定，100% 也只有 ±0.11
        var dry = Math.Max(0.0, 0.60 - flow) / 0.60;

        var result = new List<InkPoint>(n);
        for (var i = 0; i < n; i++)
        {
            var p = 0.50 + amp * (smooth[i] - 0.5) * 2.0;

            // 只有比默认「出墨慢」才在快写处收一点，最多扣 0.06，不做断墨
            var fast = Math.Clamp((dist[i] / reference - 1.0) / 3.0, 0.0, 1.0);
            p -= dry * 0.06 * fast;

            if (doTaper && acc[i] > tipStart)
            {
                // 末端留一小段「已满」的平台：渲染器会平滑逐点压力，
                // 只有最后几个点全在 tipFloor，笔尖才真的收得下来。
                var u = Math.Clamp((acc[i] - tipStart) / (tipSpan * 0.82), 0.0, 1.0);
                var ease = u * u * (3.0 - 2.0 * u);   // smoothstep：连续渐细
                // 绝对插值，绝不乘 raw pressure —— 0.9.25 的针尖就是乘法叠出来的。
                p += (tipFloor - p) * ease;
            }

            var floor = doTaper ? Math.Min(0.36, tipFloor) : 0.36;
            result.Add(new InkPoint(src[i].Position,
                (float)Math.Clamp(p, floor, 0.66)));
        }

        return result;
    }

    /// <summary>
    /// 抬笔那一刻把钢笔的笔迹换成成品。
    ///
    /// <para>⚠️ 0.9.29：**只处理钢笔**。书法笔回到「加压感 / 出墨速度之前」的原始写法 ——
    /// 抬笔后一律不动它的笔迹。原因是这条重建路径（删旧笔 + 加新笔）在书法笔上
    /// 每写一笔都要跑一次，真机上就是「写完一个字要停一下」的发滞感；而书法笔的椭圆笔尖
    /// 本身已经靠系统 InkPresenter 做出方向粗细差，不需要再后处理。</para>
    /// </summary>
    private bool FinishPenStrokes(InkContainer box, ref List<InkStroke> strokes, ToolKind tool)
    {
        // 书法笔 / 其它工具：原样保留系统笔迹，既不重建也不改压力
        if (tool != ToolKind.Pen) return false;

        var oldOnes = new List<InkStroke>();
        var newOnes = new List<InkStroke>();
        var plain = new List<InkStroke>();

        foreach (var s in strokes)
        {
            var pts = PenSmoothPoints(s, AppSettings.PenTaper);
            if (pts is null || pts.Count == 0) { plain.Add(s); continue; }

            var attr = CloneAttributes(s.DrawingAttributes);
            // 湿墨是 IgnorePressure=true（恒定粗细），成品必须改回读压感：
            // 不然 PenSmoothPoints 写进去的收笔笔锋会被整笔忽略，只剩一条等宽线。
            attr.IgnorePressure = false;
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attr);
            oldOnes.Add(s);
            newOnes.Add(builder.CreateStrokeFromInkPoints(
                pts, System.Numerics.Matrix3x2.Identity));
        }

        // 撤销由 StrokesCollected 统一记一步（Added = 重建后的笔迹）。
        // 这里绝不能自己再记：一笔成型随后还会记一步，两次撤销会留下重影。

        if (newOnes.Count == 0) return false;

        var removed = false;
        var wasSuppress = _suppressUndo;
        try
        {
            // 删除会触发 StrokesErased，别让它顺手多记一步撤销
            _suppressUndo = true;
            RemoveStrokes(box, oldOnes);
            removed = true;
            box.AddStrokes(newOnes);
        }
        catch (Exception ex)
        {
            InkProbe.Log($"PEN-DYN fail {ex.GetType().Name} {ex.Message}");

            // 换笔迹失败就把这一笔救回来。旧对象已被 DeleteSelected 脱钩，
            // 直接加回去是静默失败，只能按几何重建。
            if (removed)
            {
                var back = new List<InkStroke>(oldOnes.Count + plain.Count);
                foreach (var s in oldOnes)
                    if (RebuildStroke(s) is { } one) back.Add(one);
                back.AddRange(plain);
                try { box.AddStrokes(back); } catch { }
            }

            return false;
        }
        finally
        {
            _suppressUndo = wasSuppress;
        }

        strokes = [.. newOnes, .. plain];
        return true;
    }

    private void Ruler_Checked(object sender, RoutedEventArgs e) => ShowRuler();

    private void Ruler_Unchecked(object sender, RoutedEventArgs e) => HideRuler();

    private void ShowRuler()
    {
        EndRulerGrip();
        CancelRulerDraw();

        // 默认摆在工作区中间偏上：那里通常是纸面，手也够得到两端手柄
        var w = Viewport.ActualWidth > 0 ? Viewport.ActualWidth : 900;
        var h = Viewport.ActualHeight > 0 ? Viewport.ActualHeight : 700;
        Ruler.ResetTo(new Point(w / 2, h * 0.42));
        Ruler.Visibility = Visibility.Visible;

        // 尺子一亮，整页的笔就交给程序（尺上画直线、尺外自由书写都由程序画）。
        // 这一步是「边画边直」的全部前提，必须在任何笔落下之前完成。
        ApplyPagePenInput();

        // 工具栏上的选中底色由这里给（模板直接吃 Background，不走 VisualState）
        RulerToggle.Background = Res("AccentSoft");
    }

    private void HideRuler()
    {
        // 关尺子时把「正在拖」和「正在画」的状态一起清掉，
        // 否则下一次打开尺子会接着上次的抓取，笔也可能一直留在被摘掉的状态
        EndRulerGrip();
        CancelRulerDraw();
        Ruler.Visibility = Visibility.Collapsed;
        RulerToggle.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        // 尺子关了，笔必须立刻还给墨迹层，否则整页都写不出字
        ApplyPagePenInput();
    }

    /// <summary>
    /// 本机有没有真正的手写笔。缓存一次：插拔笔后重启生效，避免每次配 presenter 都枚举设备。
    /// 判定为「无笔」时放行鼠标书写——认证机、普通台式机、只用鼠标的老师都靠这条才能写字；
    /// 有笔的设备保持原设计（纸面只认笔，鼠标只点按钮），书写手感一个字都不变。
    /// </summary>
    private static bool? _penPresent;

    private static bool PenPresent
    {
        get
        {
            if (_penPresent is null)
            {
                _penPresent = DetectPenPresent();
                InkProbe.Log("PEN-PRESENT " + _penPresent.Value);
            }

            return _penPresent.Value;
        }
    }

    private static bool DetectPenPresent()
    {
        // 自检/截图用：强制当作没有笔，验证鼠标书写路径。
        if (Environment.GetEnvironmentVariable("FOCUSNOTE_FORCE_NOPEN") == "1")
            return false;

        // WinRT 的 PenDevice.GetPenDevices 在当前投影里没生成，改用 User32 枚举指针设备。
        // 只看「集成笔 / 外接笔」两类；触摸屏不算笔。
        try
        {
            if (!GetPointerDevices(out var count, null))
                return false;

            if (count == 0)
                return false;

            var devices = new POINTER_DEVICE_INFO[count];
            if (!GetPointerDevices(out count, devices))
                return false;

            var pen = false;
            var types = new System.Text.StringBuilder();

            for (var i = 0; i < count && i < devices.Length; i++)
            {
                // 1 = POINTER_DEVICE_TYPE_INTEGRATED_PEN，2 = EXTERNAL_PEN
                var type = devices[i].pointerDeviceType;
                if (i > 0) types.Append(',');
                types.Append(type);

                if (type is 1 or 2) pen = true;
            }

            // 这条日志是「有没有笔」的唯一现场证据。只打 False 的话，
            // 分不清是「真的没笔」还是「枚举读成全 0」——上面那个 [Out] 的坑就是这么埋了半年。
            InkProbe.Log($"PEN-DEV count={count} types=[{types}] pen={pen}");
            return pen;
        }
        catch
        {
            // 枚举失败按无笔处理：宁可多放行鼠标，也不要让用户完全写不了字。
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct POINTER_DEVICE_INFO
    {
        public uint displayOrientation;
        public IntPtr device;
        public int pointerDeviceType;
        public IntPtr monitor;
        public uint startingCursorId;
        public ushort maxActiveContacts;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 520)]
        public string productString;
    }

    /// <summary>
    /// ⚠️ 数组参数必须是 <c>[Out]</c>，否则 marshaller 只把托管数组拷进非托管缓冲区、
    /// **不拷回来**，读到的每个字段都是默认值 —— 于是每个设备都被认成 MOUSE(type=0)，
    /// 笔永远判定为「不存在」。这个坑从 0.6.x 一直到现在：日志 `PEN-PRESENT False`
    /// 但系统明明有 2 支集成笔，鼠标因此被放行到纸面上乱画。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerDevices(out uint deviceCount,
        [Out] POINTER_DEVICE_INFO[]? devices);

    /// <summary>
    /// 接笔时该放行哪些设备。
    ///
    /// 0.9.117：默认严格只认触控笔。原来「没检测到笔就放行鼠标」的兜底会让
    /// 手掌按压屏幕落墨——平板上手指触摸常被系统转成鼠标指针事件，
    /// 混进笔迹后被 ochwpro 当成字的一部分，直接拉低单字识别率。
    /// 真没有笔的机器（认证审核员 / 只用鼠标的老师）用环境变量显式放行：
    ///   FOCUSNOTE_ALLOW_MOUSE=1
    /// 这样有笔的设备永远不会被手指误触污染，无笔设备也留了活路。
    /// </summary>
    private static CoreInputDeviceTypes InkInputDevices =>
        Environment.GetEnvironmentVariable("FOCUSNOTE_ALLOW_MOUSE") == "1"
            ? CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Mouse
            : CoreInputDeviceTypes.Pen;

    /// <summary>
    /// 自绘工具（图形直线/矩形/圆、直尺）走的是 Pointer 事件接管，不经过 InkPresenter，
    /// 因此不能用 InkInputDevices 过滤设备。这里用同一口径判定：默认只认笔；手指一律
    /// 不落墨（留给滚动/缩放）；无笔机器用 FOCUSNOTE_ALLOW_MOUSE=1 放行鼠标。
    /// 0.9.119：修「选图形后手指也能画直线」。
    /// </summary>
    private static bool IsDrawAllowedDevice(Microsoft.UI.Input.PointerDeviceType device)
        => device == Microsoft.UI.Input.PointerDeviceType.Pen
           || (Environment.GetEnvironmentVariable("FOCUSNOTE_ALLOW_MOUSE") == "1"
               && device == Microsoft.UI.Input.PointerDeviceType.Mouse);

    /// <summary>
    /// 每个 InkCanvas（= 每个图层）的 InkPresenter 都要单独配置：设备类型、手势、笔侧键、笔尾橡皮。
    /// 只有活动层（<paramref name="active"/>）接笔，其余层恒不接——否则笔会同时被多个叠放的 InkCanvas 抢。
    /// </summary>
    private void ConfigurePresenter(PageView page, EditorSession session, InkCanvas ink, bool active)
    {
        var presenter = ink.InkPresenter;

        // 纸面上优先只认笔：手指留给滚动/缩放，鼠标只负责点按钮和切换工具。
        // 唯一的例外是「本机根本没有笔」——那时鼠标就是唯一的书写手段，
        // 不给它放行，用户和认证审核员会在画布上画不出一笔（见 InkInputDevices）。
        //
        // 但画布若是「被前台浮层挡着」的状态，新页也要跟着禁笔，否则浮层开着时
        // 滚滚轮顺带建出来的新页会把笔吃走（在色板上写字）。
        //
        // 直尺接管期间同样不接笔：滚动时新建出来的页也必须跟着「不接」，
        // 否则笔落在新页上会绕过程序直接落墨。
        //
        // 橡皮期间也不接：擦除已经改成程序接管（见 ApplyPenInputTo 的说明），
        // 笔这时候要当普通指针用。图片工具同理（拖图/缩放/旋转全靠指针事件）。
        // 非活动图层恒不接笔——笔只进当前层。
        // 只读态（未购买 / 试用结束）整层不接笔：能翻页、能导出，但写不进去。
        // 一笔成型的缩放框在这一页亮着时也不接笔：圆点要能用笔拖（同 ApplyPenInputTo）。
        var snapBlocking = _snapPage is { } snapPage && ReferenceEquals(snapPage, page);

        presenter.InputDeviceTypes = active && _canvasInputEnabled && !ProgramInkTakeover && !snapBlocking
                                     && !_circuitOpen && LicenseGate.CanEdit
                                     && _tool is not (ToolKind.Eraser or ToolKind.Image or ToolKind.Shape
                                                      or ToolKind.Text)
            ? InkInputDevices
            : CoreInputDeviceTypes.None;

        // 系统的「长按 = 右键」手势识别器会插到墨迹采集里，长时间按住移动就会被收走指针，
        // 表现是笔迹每隔一小段断掉。三层都堵住：禁右键手势、禁用操作识别、Holding 标记已处理。
        ink.IsRightTapEnabled = false;
        ink.ManipulationMode = ManipulationModes.None;
        ink.Holding += (_, e) => e.Handled = true;

        // ---- 笔上的两个物理输入端，要分开对待 ----
        //
        // 1) 侧键（barrel button）。按下时系统会把笔尖就地切成橡皮，而且不经过
        //    InkPresenter 的模式判断，工具栏状态毫无变化。Slim Pen 2 的侧键正好
        //    落在握笔时拇指的位置，写快一点就会蹭到，笔划被系统当场收走——
        //    这才是之前"断触"的真正来源。必须关掉，擦除改走笔尾。
        presenter.InputConfiguration.IsPrimaryBarrelButtonInputEnabled = false;
        //
        // 2) 笔尾橡皮（eraser tip）。Surface Pen 的特色：倒转笔身直接擦，
        //    不占工具栏、不用切换工具，擦完接着写。
        //
        //    ⚠️ 这里必须给 false，不能交给 InkPresenter（0.7.4 实测翻案）：
        //    只要它接管笔尾，笔尾输入就被送进墨水线程，上层**全线静默**——
        //    XAML 指针路由收不到、Win32 窗口过程收不到、连 StrokesErased 都不发。
        //    结果是「笔迹擦得掉、美化文字擦不掉」，而且我们永远拿不到那个位置。
        //    关掉之后笔尾就是 InkPresenter「不处理」的输入，会从 UnprocessedInput
        //    出来（这正是该通道的用途），位置、笔尾标记都带得出来，自己擦即可。
        presenter.InputConfiguration.IsEraserInputEnabled = false;

        // 笔尾从 UnprocessedInput 出来，由这里接管（自己擦笔迹 + 文字）。
        // 同一层只订阅一次：ConfigurePresenter 会被反复调用（切工具、切页）。
        WirePenTailUnprocessed(page, ink, presenter);
        WireSnapInk(presenter, page);

        ApplyToolTo(page);

        // 新页也要立刻进入当前状态（尤其是直尺接管期间的「不接笔」和橡皮的 Erasing）
        ApplyPenInputTo(page);

        // 书写时的自动滚动挂在纸张本体上。这段是「每页一次」的——
        // 多图层会建多个 InkCanvas，每个都过这里，重复挂会让指针事件触发多次。
        if (page.FrameWired) return;
        page.FrameWired = true;

        // InkCanvas 处理掉指针后事件不再冒泡，只能靠 handledEventsToo 兜住。
        page.Frame.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, e) =>
            {
                // 自救：万一画布输入被某次没回位的禁用留着（浮层被系统收掉却不发
                // Closed 之类），笔按下的这一下就把它掰回来。这一笔救不回来，
                // 但不会让整页一直「点不动」——那正是用户报的偶发症状。
                if (!PagesHost.IsHitTestVisible
                    && ThumbPanel.Visibility != Visibility.Visible
                    && _openFlyouts.Count == 0)
                {
                    SyncCanvasInput();
                }

                // 兜底：万一这一页的墨迹层还没补建（滚得太快），落笔前立刻补上。
                // 这一笔本身可能收不进来，但不会让整页都写不了。
                EnsurePageInk(session, page);

                // 笔尾橡皮：系统的 InkPresenter 会自己擦笔迹（IsEraserInputEnabled），
                // 但美化后的文字是 TextBlock，它看都不看。这一条指针事件里带着
                // Properties.IsEraser，正好用来补擦文字（见 MainWindow.PenTail.cs）。
                // 必须在下面判断 _writingDown 之前处理，否则擦除途中页面会跟着自动滚动。
                var isPen = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen;
                if (isPen)
                {
                    var penPt = e.GetCurrentPoint(Viewport);
                    var props = penPt.Properties;

                    // 只认 IsEraser。曾经想加「Pen + 右键也算笔尾」兜底少数驱动，
                    // 实测（tools/pentail_probe.py 合成笔注入）发现普通的笔尖按下
                    // PointerUpdateKind 也报 RightButtonPressed —— 那条兜底会把每一笔
                    // 书写都当成擦除，属于灾难级误伤。IsEraser 才是唯一的可靠信号。
                    var eraser = props.IsEraser;
                    var why = $"isEraser={props.IsEraser} kind={props.PointerUpdateKind}";

                    if (PenTailPointerDown(page, penPt.Position, e.Pointer.PointerId, eraser, why))
                    {
                        _writingDown = false;
                        return;
                    }
                }

                // 只有笔会写字/擦除，自动滚动也只跟着笔走。
                // 直尺 / 自绘引擎期间整页由程序画，滚动会让预览和纸面错开，所以不跟着滚。
                _writingDown = isPen
                               && !ProgramInkTakeover
                               && _tool is ToolKind.Pen or ToolKind.Calligraphy or ToolKind.Ballpoint
                                   or ToolKind.Highlighter
                                   or ToolKind.Eraser or ToolKind.Laser;

                // 0.9.13 激光笔：这一页的笔已经被摘掉（见 ApplyPenInputTo），
                // 落笔到这里是普通指针。立刻按真实笔尖开一条实时描边，
                // 手底下直接就是「五圈红晕 + 白芯」，不再有湿墨那条实心红杠。
                if (isPen && _tool == ToolKind.Laser
                    && TryBeginLaserLive(page, e.GetCurrentPoint(Viewport).Position, e.Pointer.PointerId))
                {
                    ResetLivePenPoints();
                    return;
                }

                // 0.9.6：一笔成型从这里取真正的笔尖轨迹。只读坐标，不改事件、
                // 不抢指针、不碰墨迹层，书写手感与之前完全一致。
                ResetLivePenPoints();
                RecordLivePenPoint(page, e);
            }),
            handledEventsToo: true);

        page.Frame.AddHandler(UIElement.PointerMovedEvent,
            new PointerEventHandler((_, e) =>
            {
                // 笔尾擦除期间，移动只用来继续擦，绝不触发书写自动滚动
                if (_penTailPointerId != 0)
                {
                    if (e.Pointer.PointerId == _penTailPointerId)
                        PenTailPointerMove(e.GetCurrentPoint(Viewport).Position);
                    return;
                }

                // 0.9.22：这里原本是「书写中贴到视口边缘就实时滚」。实测（ink.log 里
                // 14 条 AUTOSCROLL）用户看到的就是「落笔、起笔时页面自己动」：
                // 笔在屏边附近书写时每一帧都推纸，字跟着平移，手感和位置全乱。
                // 书写中纸必须一动不动 —— 需要滚就等抬笔（见 AutoScrollAfterStroke），
                // 而且那条也只在真的贴到屏幕边时才动。别再往这里加滚动。

                // 0.9.13 激光笔：手在纸上走，实时描边跟着加一个点
                if (_laserLive is not null && e.Pointer.PointerId == _laserLive.PointerId)
                    AppendLaserLivePoint(page, e.GetCurrentPoint(Viewport).Position);

                // 0.9.6：真正的笔尖点串（按住不动变形状时的几何来源）。
                // 1.8.1：自绘期间 AppendFreehand→SnapSelfDrawPoint 已经记录同一笔尖，
                // 不再在这里重复 GetCurrentPoint/坐标变换/入表（原路径每事件重复记 2–3 次）。
                if (!ProgramInkTakeover) RecordLivePenPoint(page, e);
            }),
            handledEventsToo: true);

        page.Frame.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, e) =>
            {
                if (_penTailPointerId != 0 && e.Pointer.PointerId == _penTailPointerId)
                    EndPenTailGesture();

                // 0.9.13 激光笔：抬笔这一帧把实时描边换成成品，并开始倒计时淡出
                if (_laserLive is not null && e.Pointer.PointerId == _laserLive.PointerId)
                    EndLaserLive();

                _writingDown = false;
            }),
            handledEventsToo: true);

        page.Frame.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler((_, e) =>
            {
                // 指针被系统收走：已经擦掉的照样记一步撤销，别丢
                EndPenTailGesture();

                // 激光同理：收走也要收尾，否则这条线会一直挂在页面上不淡出
                if (_laserLive is not null && e.Pointer.PointerId == _laserLive.PointerId)
                    EndLaserLive();

                _writingDown = false;
            }),
            handledEventsToo: true);
    }

    private void WirePage(EditorSession session, PageView page, InkLayer layer, InkCanvas ink)
    {
        // ---- 直尺（0.3.0）----
        //
        // 这里不再挂任何笔事件。直尺接管靠的不是"在 InkCanvas 上拦笔"——那做不到：
        // 只要 InputDeviceTypes 含 Pen，笔（连悬停）就被 InkPresenter 直接消费，
        // XAML 收不到。接管是在直尺打开时把整页的笔输入摘掉（见 ApplyPagePenInput），
        // 笔随后就是普通指针，由视口上的 XAML 指针事件统一处理（见 OnViewportPressed）。

        ink.InkPresenter.StrokesCollected += (_, e) =>
        {
            // 主题换色重建笔迹也会走到这里（0.9.54）：那批笔迹要原样加回去，
            // 绝不能被认形状 / 自动美化 / 记撤销 / 补空白页。整条链路一步都不跑。
            if (_suppressInkEvents) return;

            // 注意这里不再有「激光笔」分支：激光笔迹落在专用的激光层上（见 EnsureLaserInk），
            // 根本不会进到图层容器里。只有「不自动消失」时激光笔才当普通笔用，走下面正常流程。
            session.Dirty.Add(page.Index);

            var strokes = (IReadOnlyList<InkStroke>)e.Strokes;

            // 0.9.7：这一批墨迹是「按住不动确认」时提前请系统交出来的（笔还按着）。
            // 这一帧就用真笔迹认形状并替换，不等抬笔、不等 0.6 秒保底。
            var forceCommit = _snapForceCommit && ReferenceEquals(_snapForceCommitPage, page);
            if (forceCommit) InkProbe.Log($"SNAP force-commit collected strokes={strokes.Count}");

            // 0.9.7：这一笔已经「按住确认」过。真机上 StrokeEnded 未必会来，
            // 老即时路径要等 _snapPending，等不到就退回 0.6 秒保底。
            // 这里直接接管，抬笔这一帧就用真笔迹变，不用再等。
            var holdLatched = _snapHoldLatched;
            _snapHoldLatched = false;

            if (strokes.Count == 0)
            {
                if (forceCommit) EndSnapForceCommit("empty");
                EndSelfDraw();
                return;
            }

            // 按住期间的形状覆盖该下场了：接下来要么原地替换、要么原样入库

            // 笔尾手势期间不该有系统墨迹进来。真进来了说明 eraser 被当成笔尖在画线
            // （关掉 IsEraserInputEnabled 的唯一副作用），当场丢掉，绝不能让用户看到线
            if (page.Container is { } gulp && GulpPenTailInk(gulp, strokes)) { EndSelfDraw(); return; }

            // 接管期间本不该有系统墨迹进来。真进来了说明「摘笔」在这台机器上没生效，
            // 功能会退回「抬笔后再拉直」，但至少要留下证据（用户把 ink.log 发来就能定案）
            if (RulerTakeover)
                InkProbe.Log($"RULER takeover-bypassed strokes={strokes.Count}");

            // 写到最后一页时立刻再补一页空白，用户不用先滑到底再等
            if (session.Doc is null && page.Index == session.Pages.Count - 1)
                AppendBlankPage(session);

            // 直尺打开时，贴着尺边的笔迹换成直线（里面会自己记一步撤销）
            var replaced = StraightenWithRuler(page, strokes);

            var rest = strokes.Where(x => !replaced.Contains(x)).ToList();

            // 0.9.7：按住期间已经把规则形状画给用户看了 —— 先把形状留下来，
            // 下面撤掉覆盖后，抬笔这一帧就直接用它换成真笔迹。
            // 否则真机上即时路径的门槛（_snapPending / Continued>=3）常不满足，
            // 会退回「松手 0.6 秒后」的保底路径，看起来就是「还是松手后才变」，
            // 中间还会先弹回手绘线再变一次。
            var hadLiveOverlay = _liveOverlayOn && ReferenceEquals(_liveOverlayPage, page);
            var liveShape = hadLiveOverlay ? _liveOverlayShape : null;

            // 又开始写新东西了：先把上一次的缩放框收掉（真变形的话下面会重新弹），
            // 按住期间的形状覆盖也一并撤掉（替换成功的同一帧里画的就是理想笔迹）
            if (rest.Count > 0)
            {
                HideSnapHandles();
                HideSnapLiveOverlay();
            }

            // 1.2.13：钢笔不再抬笔重建。湿墨已经是系统原生压感的成品，抬笔再换一笔
            // 就是两套渲染切换（抖一下 + 发滞）的来源，整条后处理关掉。
            // FinishPenStrokes 函数保留给自检脚本，正常路径不再调用。

            // 一笔成型，两条路：
            //   1) 即时：这一笔是「按住不动」结束的，抬笔当场换形状；
            //   2) 保底：松手后 0.6 秒没有新笔再认（只依赖这次回调，一定能触发）。
            var single = rest.Count == 1 ? rest[0] : null;
            var snapBox = single is null ? null : page.Container;

            var snapped = single is not null && snapBox is not null
                          && (TrySnapStroke(page, snapBox, single, page.Index, layer.Id)
                              || (liveShape is not null
                                  && SnapStrokeNow(page, snapBox, single, page.Index,
                                                   layer.Id, liveShape)));

            // 强制提交时笔画是「被摘笔输入」结束的，StrokeEnded 未必要来，
            // _snapPending 那道门槛可能不满足。这里直接用真笔迹再认一次 ——
            // 真笔迹的点串比任何实时猜测都准，这也是这条路最稳的地方。
            if ((forceCommit || holdLatched) && !snapped
                && single is not null && snapBox is not null)
                snapped = SnapStrokeNow(page, snapBox, single, page.Index, layer.Id);

            if (rest.Count > 0 && !snapped && !_suppressUndo)
                Record(new UndoStep { Page = page.Index, LayerId = layer.Id, Added = rest });

            // 强制提交这一帧已经完整认过了，不要再排「松手 0.6 秒后再变一次」
            // 0.9.58：系统墨迹这条保底路要求「这一笔停顿过」（_snapEverHeld）——
            // 随手一划不松手停顿的直线不再被认成形状。实时变形成功时 snapped=true 走不到这里，
            // 所以本门禁不影响正常的「按住不动→当场变直」。
            if (single is not null && snapBox is not null && !snapped
                && !forceCommit && !holdLatched)
                QueueSnapFallback(page, snapBox, single, page.Index, layer.Id, requireHold: true);

            // 自动美化：延迟一小会儿再分析，连着写的时候不要在每一笔都跑
            if (rest.Count > 0) ScheduleBeautify(page);

            // 写到视口边缘就把纸推一段，别让用户在屏幕底部挤着写
            if (rest.Count > 0) AutoScrollAfterStroke(ink, rest);

            ScheduleSave();

            // 0.9.5：真笔迹已经替换/入库完毕，此刻恢复 InkCanvas 的正常渲染并撤掉自绘层。
            // 放在最后：提前恢复会让「删旧笔 → 加新笔」的中间态被用户看见（闪一下）。
            EndSelfDraw();

            // 0.9.7 强制提交收尾：把笔还回去（缩放框亮着时 ApplyPenInputTo 会自己保持摘笔）。
            // 放在最后，同样是为了不让中间态被看见。
            if (forceCommit) EndSnapForceCommit("collected");
        };

        ink.InkPresenter.StrokesErased += (_, e) =>
        {
            // 主题换色删旧笔也会走到这里（0.9.54），别记撤销
            if (_suppressInkEvents) return;

            InkProbe.Log($"ERASED page={page.Index} strokes={e.Strokes.Count}");
            session.Dirty.Add(page.Index);
            if (_suppressUndo) return;
            Record(new UndoStep { Page = page.Index, LayerId = layer.Id, Removed = [.. e.Strokes] });
            ScheduleSave();
        };

        if (page.Index == 0)
        {
            ink.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler((_, e) =>
                {
                    var pt = e.GetCurrentPoint(ink);
                    InkProbe.Log($"POINTER down  dev={e.Pointer.PointerDeviceType} "
                                 + $"eraser={pt.Properties.IsEraser} "
                                 + $"barrel={pt.Properties.IsBarrelButtonPressed} "
                                 + $"at={pt.Position}");
                }), handledEventsToo: true);
        }
    }

    /// <summary>
    /// 1.7.0：标签关闭按钮的细线 ×。
    /// 贴图版：浅色用靛蓝线、深色用浅靛蓝线；切换主题时由 RefreshThemeVisuals
    /// 统一换源，避免在按钮内容里临时构造 Path 带来的 WinUI 合成崩溃。
    /// </summary>
    private static Image CreateChromeCloseImage()
    {
        return new Image
        {
            Source = ChromeCloseBitmap(),
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            Opacity = .7,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static BitmapImage ChromeCloseBitmap() => new(new Uri(ThemeService.IsDark
        ? "ms-appx:///Assets/ToolIcons/chrome_close_dark.png"
        : "ms-appx:///Assets/ToolIcons/chrome_close.png"));

    private void AddTab(EditorSession session)
    {
        var title = new TextBlock
        {
            Text = session.Entry.Title,
            FontSize = 12.5,
            Foreground = Res("TabIdleText"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var closeIcon = CreateChromeCloseImage();
        var close = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = closeIcon,
            Tag = session
        };
        close.Click += CloseTab_Click;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(title, 0);
        Grid.SetColumn(close, 1);
        grid.Children.Add(title);
        grid.Children.Add(close);

        var tab = new RadioButton
        {
            Style = (Style)Application.Current.Resources["DocTab"],
            GroupName = "DocTabs",
            Content = grid,
            Tag = session,
            IsTabStop = false
        };
        tab.Checked += (_, _) => _ = ActivateAsync(session);

        session.Tab = tab;
        session.TitleText = title;
        session.TabCloseImage = closeIcon;
        TabStrip.Children.Add(tab);

        UpdateTabChrome();

        // 0.4.21：打开的文件多到超出一行之后，新标签会排在 ScrollViewer 的可视区之外，
        // 标题栏上就「看不见刚打开的文件」。加完立刻把它滚进来。
        BringTabIntoView(tab);
    }

    /// <summary>
    /// 把标签滚进标题栏的可视区（0.4.21）。
    ///
    /// <para>
    /// 必须延到下一帧再滚：<c>StartBringIntoView</c> 依赖元素布局后的最终位置，
    /// 刚 Add 进 StackPanel 时还算不出来（会滚 0 距离）。
    /// <c>HorizontalAlignmentRatio=0.5</c> 让新标签露在中间，而不是贴着右边缘半个字母。
    /// </para>
    /// </summary>
    /// <summary>
    /// 已经排队「滚进可视区」的那个标签。同一次打开/切换里 AddTab 与 SyncTabVisual
    /// 都会调 BringTabIntoView，靠它把两次合并成一次（0.9.45，见方法内注释）。
    /// </summary>
    private RadioButton? _tabBringQueued;

    private void BringTabIntoView(RadioButton? tab)
    {
        if (tab is null) return;

        // 0.9.45：同一次「打开/切换」里 AddTab、SyncTabVisual 会各调一次，
        // 以前就是两次带动画的 StartBringIntoView 同时作用于同一个 Button，
        // 而且此刻它的可见性/父容器正在变（首页 → 编辑页）——
        // 崩溃日志里最后一条正是 TAB bring，随后 0xC000027B（Microsoft.UI.Xaml.dll，
        // 托管层无栈）。这里做两件事：同一标签只排队一次；滚过去不要动画。
        if (ReferenceEquals(_tabBringQueued, tab)) return;
        _tabBringQueued = tab;

        var name = (tab.Tag as EditorSession)?.Entry.Title ?? "?";
        InkProbe.Log($"TAB bring queued {name}");

        // defer 用「再排一次下面这个动作」实现，不能再走 BringTabIntoView——
        // 那样它会重设 _tabBringQueued，切换没完时可能自己排自己，无限循环。
        void TryBring()
        {
            if (ReferenceEquals(_tabBringQueued, tab)) _tabBringQueued = null;

            try
            {
                // 0.9.53：标签栏压根没超出可视区时，StartBringIntoView 什么也没做，
                // 却仍会让 ScrollViewer 在「刚切完文档」的合成层上走一遍布局。
                // 0.9.52 那次闪退前最后一条日志就是 TAB bring，而当时 scrollable=0、
                // content=view=402 —— 完全没有必要滚。这种情形直接跳过。
                if (TabScroll.ScrollableWidth <= 0.5)
                {
                    InkProbe.Log($"TAB bring skip {name} no-scroll");
                    return;
                }

                // 标签已被关掉 / 还没挂上树时调 BringIntoView 也容易出事
                if (tab.Parent is null || !tab.IsLoaded)
                {
                    InkProbe.Log($"TAB bring skip {name} not-loaded");
                    return;
                }

                // 切换还没彻底收尾（正在卸旧文档的几百页资源）时再让一帧，
                // 别把标签滚动和页面层的合成更新挤在同一帧里。
                if (_switchingTab || _pendingSwitch is not null)
                {
                    InkProbe.Log($"TAB bring defer {name} switching");
                    DispatcherQueue.TryEnqueue(
                        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, TryBring);
                    return;
                }

                // 不加动画：标签栏滚动本来就是一格的事，带动画反而会在
                // 视图切换的同一帧里再起一条合成动画。
                tab.StartBringIntoView(new BringIntoViewOptions
                {
                    AnimationDesired = false,
                    HorizontalAlignmentRatio = 0.5
                });

                InkProbe.Log($"TAB bring {name} offset={TabScroll.HorizontalOffset:F0} " +
                             $"scrollable={TabScroll.ScrollableWidth:F0} " +
                             $"view={TabScroll.ViewportWidth:F0} content={TabStrip.ActualWidth:F0}");
            }
            catch
            {
                // 标签可能已经被关掉了，忽略
            }
        }

        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, TryBring);
    }

    private void UpdateTabTitles()
    {
        foreach (var session in _sessions)
        {
            if (session.Tab?.Content is Grid { Children.Count: > 0 } grid
                && grid.Children[0] is TextBlock text)
            {
                text.Text = session.Entry.Title;
            }
        }
    }

    private void UpdateTabChrome()
    {
        TabCountText.Text = _sessions.Count.ToString();
    }

    /// <summary>切标签：只是把另一本笔记的整块画布挂上来，墨迹不用序列化往返。</summary>
    private async Task ActivateAsync(EditorSession session)
    {
        // ⚠️ 不能直接 return：标签按钮（RadioButton）在点击瞬间就已经变成选中状态，
        // 而「选中哪本」和「画布上是哪本」是两回事。上一次切换还没收尾时把这次丢掉，
        // 屏幕上就会停在另一本文档上——用户按什么都在响，但画面不动，
        // 感觉就是「软件卡死了」。这里记下来，等当前这次收尾后立刻补切。
        if (_switchingTab)
        {
            // 同一个目标不用重复排队：打开文档时 AddTab 的 Checked 和 OpenEntryAsync
            // 会各调一次 ActivateAsync，都记下来就等于每次切两遍
            if (!ReferenceEquals(_active, session) && !ReferenceEquals(_pendingSwitch, session))
            {
                _pendingSwitch = session;
                InkProbe.Log($"TAB switch queued -> {session.Entry.Title}");
            }
            return;
        }

        // 1.8.17：换文档前先把正在编辑的文本框落到原文档上，
        // 否则延迟的 LostFocus 提交会记到新切到的会话里。
        CommitTextEdit();
        CancelTextTouchTap();

        // 换文档：上一本选中的图片不能跟着过来（外框是画在那一页的图层上的）
        DeselectImage();

        if (ReferenceEquals(_active, session))
        {
            SyncTabVisual();
            UpdatePager();

            // 从首页回来时视口尺寸刚恢复，位图与墨迹层都要补一次
            _ = EnsurePageBitmapsAsync();
            return;
        }
        _switchingTab = true;
        try
        {
            InkProbe.Log($"TAB switch -> {session.Entry.Title}");

            // 预览面板是按当前文档铺的，切走之前必须先收掉；
            // 浮层记录同样清账（系统收浮层时不保证发 Closed）
            _openFlyouts.Clear();
            CloseThumbs();
            // 0.4.20：这里不再全量配笔。此刻 _active 还是旧文档、新文档的 Surface 也还没显形，
            // 全量遍历等于给几百个 InkPresenter 白改一遍属性 —— 合成层就是这么被顶崩的。
            // 新文档的接笔状态放到 SetScroll 之后、按「视口附近」配（见下方）。

            // 美化是异步的，切走后待办必须作废，别把文字写到上一本的页上
            _beautifyTimer?.Stop();
            _beautifyPage = null;
            _beautifyToken++;
            _beautifyEpoch++;

            if (_active is not null) _active.ScrollY = _scrollY;

            _active = session;
            _doc = session.Doc;

            // 关键：绝不能 PagesHost.Children.Clear() 再 Add 新会话的画布。
            // 那会让 InkCanvas 从视觉树上摘下再挂回，WinUI 3 的 InkCanvas 在这一步
            // 会于渲染线程崩溃（0xC000027B / Microsoft.UI.Xaml.dll），
            // 而且托管层毫无异常——日志里 "done" 都打完了才崩。
            // 改法：所有会话的画布常驻 PagesHost，切换只改 Visibility。
            foreach (var other in _sessions)
            {
                if (!ReferenceEquals(other, session))
                    other.Surface.Visibility = Visibility.Collapsed;
            }

            if (PagesHost.Children.IndexOf(session.Surface) < 0)
                PagesHost.Children.Add(session.Surface);

            session.Surface.Visibility = Visibility.Visible;
            InkProbe.Log($"TAB stage surface attached pages={session.Pages.Count}");

            SyncTabVisual();
            SyncDocHeader();

            LayoutPages(session);
            _pageIndex = Math.Clamp(session.PageIndex, 0, Math.Max(0, session.Pages.Count - 1));

            // 每本笔记各自记纵向位置；横向则回到居中（放大状态下切文档不会歪到一边）
            var viewW = Viewport.ActualWidth;
            _scrollX = viewW > 0
                ? Math.Max(0, (_contentWidth - viewW / _zoom) / 2)
                : 0;

            SetScroll(session.ScrollY);
            UpdatePager();
            UpdateButtons();   // 撤销/重做状态跟着当前文档走
            InkProbe.Log("TAB stage laid out");

            // 0.4.20：此刻 _active / _scrollY 都已就位，按视口附近配一次接笔状态（只几页）。
            ApplyPagePenInput();

            // 切走的那几本不能继续占着位图和 PDF 整份字节：
            // 每本 220 页讲义就是 69MB 字节 + 一整套页位图，
            // 三本叠在一起足以让渲染层丢资源（纸面变白 → 卡死 → 闪退）。
            // 现在切回来时按需重渲，代价只是第一屏几百毫秒。
            // 0.9.53：折叠 260 页讲义的整块画布 = 合成层一次性处理两百多个页面元素。
            // 以前紧接着就卸资源 / 渲新页，几件事挤在相邻帧里，WinUI 直接 fail-fast。
            // 先让出一帧多（几十毫秒，用户感觉不到），再动资源。
            await LetCompositorSettleAsync();

            // 细分 stage：260 页讲义切走时这段很重，崩在哪个阶段要能看出来。
            InkProbe.Log("TAB stage release-idle start");
            await ReleaseIdleResourcesAsync(session);
            InkProbe.Log("TAB stage release-idle done");

            InkProbe.Log("TAB stage bitmaps start");
            await EnsurePageBitmapsAsync();
            InkProbe.Log("TAB stage bitmaps done");
            InkProbe.Log("TAB switch done");
            LogResourceState("tab " + session.Entry.Title);
        }
        finally
        {
            _switchingTab = false;

            // 切换期间用户可能又点了别的标签，补切一次（只切最后一次）
            if (_pendingSwitch is { } next)
            {
                _pendingSwitch = null;
                if (_sessions.Contains(next)) _ = ActivateAsync(next);
            }
        }
    }

    private void SyncTabVisual()
    {
        foreach (var session in _sessions)
        {
            var isActive = ReferenceEquals(session, _active);

            if (session.Tab is not null)
            {
                session.Tab.IsChecked = isActive;

                // 0.4.21：从「所有打开的笔记」面板切过去时，目标标签可能在可视区外，
                // 让当前标签始终露在标题栏里。
                if (isActive) BringTabIntoView(session.Tab);
            }

            // 自定义模板里文字是 ContentPresenter 里的 TextBlock，
            // 单靠模板的 Checked 状态改不了它的颜色，必须在这里显式换。
            if (session.TitleText is not null)
            {
                // 1.4.0：选中标签用品牌紫文字 + 浅紫胶囊底（见 DocTab 样式）
                session.TitleText.Foreground = Res(isActive ? "Accent" : "TabIdleText");
                session.TitleText.FontWeight = isActive
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal;
            }
        }
        UpdateTabChrome();
    }

    private void SyncDocHeader()
    {
        if (_active is null) return;

        // 标题在标签栏已经显示了，工具栏不再重复占一行宽度。
        // 「N 页 / N 页有批注」这类细节放到页码的提示上，需要时停一下就能看到。
        var entry = _active.Entry;
        var detail = entry.Title;

        if (_doc is not null)
        {
            // 不能只看 InkCanvas：没滚到的页还没建墨迹层，
            // 它们的笔迹只在 PageInk 里存着，两边都要算上。
            var annotated = 0;
            for (var i = 0; i < _active.Pages.Count; i++)
            {
                var page = _active.Pages[i];
                var hasInk = page.Container is { } container
                    ? container.GetStrokes().Count > 0
                    : i < _active.PageInk.Count && _active.PageInk[i] is { Length: > 0 };
                if (hasInk) annotated++;
            }

            detail += annotated > 0
                ? $" · {_doc.PageCount} 页，{annotated} 页有批注"
                : $" · {_doc.PageCount} 页";
        }
        else
        {
            detail += " · A4 笔记本";
        }

        ToolTipService.SetToolTip(PageLabel, detail);

        UpdatePager();
        UpdateEditorTagButton();
    }

    private async void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EditorSession session }) return;
        await CloseSessionAsync(session);
    }

    private async Task CloseSessionAsync(EditorSession session)
    {
        await SaveSessionAsync(session);

        // 关笔记打点：本机时间线立刻记一份（不等 2 分钟去抖），误改错删随时找得回来
        try { _ = TimelineService.Instance.SnapshotNowAsync("close", flush: false, onlyIfDirty: true); }
        catch { }

        var index = _sessions.IndexOf(session);
        if (index < 0) return;

        _sessions.RemoveAt(index);
        if (session.Tab is not null) TabStrip.Children.Remove(session.Tab);

        // 会话真关闭了才摘画布，否则每关一本就漏掉一整套 InkCanvas
        session.Surface.Visibility = Visibility.Collapsed;
        PagesHost.Children.Remove(session.Surface);

        // 位图与整份 PDF 字节当场还掉：关掉一本 220 页讲义就能立刻收回 69MB+
        foreach (var page in session.Pages)
        {
            if (!page.HasBitmap) continue;
            SetPageBitmap(page, null);
            page.HasBitmap = false;
            page.BitmapZoom = 0;
        }
        ClearSessionPatches(session);
        session.Doc?.Dispose();

        if (ReferenceEquals(_active, session))
        {
            _active = null;
            _doc = null;
            _pageIndex = 0;
            UpdateButtons();

            if (_sessions.Count == 0)
            {
                // 从试卷库点开的卷子关掉标签后，人应该还在试卷库，
                // 一关就落到笔记首页会让人以为卷子丢了
                if (_returnToExam)
                {
                    _returnToExam = false;
                    ShowExamBoard();
                }
                else
                {
                    ShowHome();
                }

                // 0.9.80：把纸张底图缓存作废。会话关掉后这些 SoftwareBitmapSource 仍在字典里，
                // 用户再开同一本笔记时会把「旧源」赋给一套全新的 Image —— 已脱离视觉树的旧 Image
                // 与新 Image 同时引用同一张源，合成层在这一帧重建纹理时 fail-fast。
                // 只清字典不 Dispose：还在别的会话里用的源由 GC 决定何时回收。
                _paperCache.Clear();

                // 0.9.80：这一路刚把 Surface 从 PagesHost 摘掉、把每页位图设成 null，
                // 用户往往下一秒就点开同一本笔记。先让合成层把「移除」这一帧提交完，
                // 再去接「重建」，否则两边落在同一帧，0xC000027B。
                await LetCompositorSettleAsync();
                UpdateTabChrome();
                return;
            }

            var next = _sessions[Math.Clamp(index - 1, 0, _sessions.Count - 1)];
            await ActivateAsync(next);
        }

        UpdateTabChrome();
    }

    // ==================== 墨迹 ====================

    private void ApplyTool()
    {
        if (_active is null) return;

        // 1.8.17：换工具、改颜色、切笔触之前，先把正在编辑的文本框收下 ——
        // 否则输入框会跟着旧工具留在纸上，提交时状态也已经对不上。
        CommitTextEdit();
        CancelTextTouchTap();

        InkProbe.Log($"APPLY TOOL start tool={_tool} pages={_active.Pages.Count}");

        // 换工具时手上可能还有一笔（正贴着尺子画）：先收掉，
        // 否则预览线会留在屏幕上，抬笔时又拿新工具的颜色提交一条旧线
        CancelRulerDraw();
        CancelShapeDraw();
        CancelTapeDraw();
        ResetCircuitPreview();
        HideSnapHandles();

        foreach (var page in _active.Pages) ApplyToolTo(page);
        InkProbe.Log("APPLY TOOL pages done");

        // 套索层只在套索工具下显形；离开套索时把选中一起清掉，
        // 免得虚线框和删除按钮留在纸面上（那时已经点不到了）
        SyncLassoLayers();
        if (_tool != ToolKind.Lasso) ClearLasso();

        // 图片同理：外框和手柄只在图片工具下显示，离开时连选中一起收掉
        SyncImageLayers();
        if (_tool != ToolKind.Image) DeselectImage();

        // 胶带：掀开态的虚线只在胶带工具下显示，换走就藏起来
        SyncTapeLayers();

        // 套索模式要把墨迹输入摘掉（ApplyToolTo 刚把页面配回画笔状态，得再压一次）
        SyncCanvasInput();

        // 工具换了要重新算「直尺接管」：从笔切到橡皮/套索就得把笔还给系统，
        // 从橡皮切回笔则要重新摘掉。SyncCanvasInput 会在状态没变时早退，
        // 所以这里必须显式刷一次。
        InkProbe.Log("APPLY TOOL canvas synced");
        ApplyPagePenInput();
        InkProbe.Log("APPLY TOOL pen input done");
    }

    private void ApplyToolTo(PageView page)
    {
        // 激光笔的笔输入落在专用层上，属性也要配到那儿
        if (_tool == ToolKind.Laser)
        {
            if (page.LaserInk is { } laserInk)
                laserInk.InkPresenter.UpdateDefaultDrawingAttributes(CurrentInkAttributes());
            return;
        }

        // 墨迹层还没建的页不用配置：等它被建出来时（EnsurePageInk）会拿当前工具再配一次
        if (page.Ink is null) return;

        var presenter = page.Ink.InkPresenter;

        if (_tool == ToolKind.Eraser)
        {
            // 橡皮不在墨迹层上做文章：这一页的笔输入已经被摘掉（见 ApplyPenInputTo），
            // 擦除全在「橡皮」小节里由程序完成。
            //
            // 这里不再设置橡皮笔尖尺寸——DrawingAttributes 只管系统擦除，
            // 而现在一个笔画都不走系统。留着会误导：改了它擦除手感毫无变化，
            // 真正起作用的半径是 EraserRadius（跟着粗细档走）。
            return;
        }

        presenter.UpdateDefaultDrawingAttributes(CurrentInkAttributes());
    }

    /// <summary>
    /// 当前工具落笔应该用的绘制属性。
    ///
    /// 抽出来是因为有第二处需要它：直尺的实时画线是程序自己提交笔迹的，
    /// 生成的线必须和手写出来的完全一样（颜色、粗细、笔尖形状、荧光笔的透明）。
    /// </summary>
    private InkDrawingAttributes CurrentInkAttributes() => _tool switch
    {
        // 荧光笔：用它自己的颜色，DrawAsHighlighter 会让它自动变成半透明叠加，
        // 所以选什么颜色就得到什么颜色的高亮，图标和落笔颜色始终一致。
        // 0.9.79：笔尖从横向扁矩形改成圆头（用户要求）。直径由 HighlighterTip 按
        // 原来的宽度曲线折算出与扁头面积相当的值，所以调粗细照样有反应、整体不显细。
        ToolKind.Highlighter => new InkDrawingAttributes
        {
            Color = PenColorForTheme,
            Size = HighlighterTip(_width),
            PenTip = PenTipShape.Circle,
            DrawAsHighlighter = true,
            IgnorePressure = true
        },

        // 圆珠笔：完全忽略压感，线宽由粗细档位固定；线径比钢笔略细
        ToolKind.Ballpoint => new InkDrawingAttributes
        {
            Color = PenColorForTheme,
            Size = new Windows.Foundation.Size(_width * 0.85, _width * 0.85),
            PenTip = PenTipShape.Circle,
            FitToCurve = true,
            IgnorePressure = true,
            IgnoreTilt = true
        },

        // 激光笔：这一层只负责「笔尖在手底下走」的那道红光，抬笔后由 AddLaserGlow
        // 补外晕和白芯，做成「白芯 + 外发光」的激光效果（见「激光笔：白芯 + 外发光」小节）。
        //
        // ⚠️ 0.4.9 那版是「同色叠 12 层」，白纸上叠成了一根红色塑料管，当时被去掉了。
        // 那种做法缺的是**白芯**：只有 alpha 叠加、没有更亮的内芯，永远叠不出光。
        // 现在改成「一层红光 + 一层淡外晕 + 一层白芯」，颜色和透明度各管一段，才像激光。
        ToolKind.Laser => new InkDrawingAttributes
        {
            // 半透明：抬笔后外晕叠上来才透得出「光」的感觉，不透明会糊成实心管
            Color = WithAlpha(_color, 0.88),
            Size = new Windows.Foundation.Size(LaserBaseWidth() * 1.45, LaserBaseWidth() * 1.45),
            PenTip = PenTipShape.Circle,
            FitToCurve = true,

            // 三层要严格同心：压感会让外晕、白芯跟基础光的粗细对不上，接缝就露出来了
            IgnorePressure = true,
            IgnoreTilt = true
        },

        // 书法笔：圆头椭圆笔尖 + 旋转 +45°，走单独的方法构造（要旋转笔尖）
        ToolKind.Calligraphy => CalligraphyAttributes(),

        // 钢笔：1.2.13 起彻底走系统墨迹的原生压感，不再有「湿墨恒定 → 抬笔重建」两套渲染。
        // 写字当下就是成品：InkPresenter 按笔尖真实压力逐点画，抬笔不换笔迹、不抖一下。
        // 压力灵敏度 0% 时退回恒定粗细（IgnorePressure=true，照顾怕手抖的用户），
        // 其余值都交给系统原生压感 —— 这是「带压感就行」的直接实现。
        ToolKind.Pen => new InkDrawingAttributes
        {
            Color = PenColorForTheme,
            Size = new Windows.Foundation.Size(_width, _width),
            PenTip = PenTipShape.Circle,
            FitToCurve = true,
            IgnorePressure = false,
            IgnoreTilt = true
        },

        _ => new InkDrawingAttributes
        {
            Color = PenColorForTheme,
            Size = new Windows.Foundation.Size(_width, _width),
            PenTip = PenTipShape.Circle,
            FitToCurve = true,
            IgnorePressure = false,
            IgnoreTilt = true
        }
    };

    /// <summary>
    /// 书法笔的绘制属性：0.9.86 起照 Inkodo「钢笔」那套来做 ——
    /// 圆头椭圆笔尖 2:1、旋转 +45°、压感恒定。
    /// 粗细滑块 0.5~24 映射到笔尖长轴约 1.1~30 DIP（下限压到 1.1，是为了 260% 放大下不糊）。
    ///
    /// <para>0.9.38 起就是 IgnorePressure=true（固定压感 0.5），写字不再跟手抖忽粗忽细，这条照旧。
    /// 0.9.86 只换笔尖：原来矩形 2.4:1/-45° 边缘发方、横竖差得太多；
    /// Inkodo 数据库里默认「钢笔」是圆头 3×6（2:1）+ Angle=45° + IgnorePressure/IgnoreTilt=true
    /// + FitToCurve=true，边缘更圆润。WinUI 的 PenTipShape.Circle 配不等的 Size 就是椭圆，
    /// PenTipTransform 对椭圆照样生效（Inkodo 自己就是这么走的）。
    /// 抬笔后不重建（FinishPenStrokes 只管钢笔），属性原样留在成品笔迹上；
    /// 老笔记里已经写好的字是旧属性，加载后保持原样，不受影响。</para>
    /// </summary>
    private InkDrawingAttributes CalligraphyAttributes()
    {
        // 0.9.29：笔尖宽只跟粗细档走，不再乘出墨速度系数。
        var w = Math.Clamp(0.8 + _width * 0.6, 1.1, 30);
        // 1.8.1：按手写内核的扁头方向模型，长轴水平（0°）→ 横画落在短轴（细）、竖画落在长轴（粗）。
        // 旧的 +45° 会让横竖同宽，只剩对角线方向有粗细差；这是“书法笔像斜扁马克笔”的几何根因。
        var h = Math.Max(0.6, w / HandwritingKernel.CalligraphyAspect);

        return new InkDrawingAttributes
        {
            Color = PenColorForTheme,
            Size = new Windows.Foundation.Size(w, h),
            PenTip = PenTipShape.Circle,
            PenTipTransform = Matrix3x2.CreateRotation((float)HandwritingKernel.CalligraphyNibAngleRadians),
            FitToCurve = true,
            // 0.9.38：恒定粗细。别改回 false —— 改回去又变成「写字一直在跳」。
            IgnorePressure = true,
            IgnoreTilt = true
        };
    }

    // ==================== 激光笔：白芯 + 外发光 ====================

    // 用户 0.9.13 给的参照（PowerPoint 激光笔）：红色外晕把底下的字染粉，
    // 正中间是一道亮白线，笔画末尾还带拖尾淡出。
    //
    // 0.4.8 / 0.4.9 试过「一笔复制 12 份、由宽到窄叠出假发光」，白纸上像一根红色塑料管。
    // 那次失败的原因是只有同色 alpha 叠加、没有白芯 —— 叠得再密也只会更粗更实。
    // 现在由外到内分五圈红晕 + 一道白芯，各司其职。
    //
    // ⚠️ 落笔到抬笔这整段时间都必须由画布自己画（见下面的「实时描线」小节）。
    // 千万不要再把笔还给激光层的 InkPresenter：湿墨不吃 alpha，按住期间就是一条实心红杠，
    // 抬笔后才「点亮」成光晕 —— 这正是用户 0.9.13 报的毛病。

    /// <summary>激光光晕的层次：由外到内，越靠外越宽越淡。</summary>
    private static readonly (double Scale, double Alpha)[] LaserRings =
    [
        (4.0, 0.06),
        (3.2, 0.10),
        (2.5, 0.20),
        (1.9, 0.50),
        (1.45, 0.85)
    ];

    /// <summary>白芯的颜色：纯白留一点点透（0xF5），比全白柔和。</summary>
    private static Color LaserCoreColor => Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF);

    /// <summary>
    /// 白芯相对基础线宽的倍率。0.9.13 用 0.90，白纸上白芯几乎吃满整条线，
    /// 远看是「空心红边字」；参照录屏（PowerPoint 激光笔）里白芯约 0.72，
    /// 两侧留出明显的浓红边，才是一条会发光的线。
    /// </summary>
    private const double LaserCoreScale = 0.72;

    /// <summary>
    /// 激光笔的基础线宽（DIP）：跟当前粗细档走。
    /// 0.9.14 从 1.25 倍提到 2 倍：用户录屏里参照的白芯约 14 物理像素，
    /// 原来默认档只有 8 像素，远看像一条细描边，没有「激光」的体量。
    /// 三档 2/4/8 → 6 / 8 / 16，最外圈总宽约 24 / 32 / 64 DIP。
    /// </summary>
    // 1.8.6：旧公式最细 6 DIP（外晕总宽约24）过粗；改为2.4→18的更细响应曲线。
    private double LaserBaseWidth() => Math.Clamp(1.2 + _width * 1.3, 2.4, 18);

    // ==================== 激光笔：按住期间的实时描线（0.9.13）====================
    //
    // 问题：湿墨是 InkPresenter 自己光栅化的，完全不读 Color 的 alpha（0.4.9 逐值实测），
    // 所以只要让激光层收笔，按住时用户看到的就是一条实心大红杠，抬笔才换成光晕。
    //
    // 解法：和直尺、橡皮走同一条路 —— 激光层摘笔（见 ApplyPenInputTo），笔退化成普通指针，
    // page.Frame 的 PointerPressed/Moved 能稳定拿到真实笔尖坐标（0.9.7 换引擎实验已验证），
    // 于是落笔就用同一套「五圈红晕 + 白芯」实时铺线。手底下看到的样子 = 抬笔后的样子。

    /// <summary>一笔正在画的激光：点位、锚点、以及每层那条可增量加点的描边。</summary>
    private sealed class LaserLive
    {
        public required PageView Page { get; init; }
        public required uint PointerId { get; init; }

        /// <summary>描边的锚点（页面 DIP）。所有点都存成「相对锚点」的坐标。</summary>
        public required double Ax { get; init; }
        public required double Ay { get; init; }

        /// <summary>
        /// 元素比纸面四边各外扩这么多（DIP），描边永远落在自己的尺寸里。
        /// 0.9.13 用 80 且按「最大坐标」算宽高，笔画往左上走就超出布局框，
        /// 被 Shape 裁掉半个线宽 —— 用户看到的就是「上面和左边缺一点」。
        /// </summary>
        public const double Pad = 240;

        public List<Point> Pts { get; } = [];
        public List<Microsoft.UI.Xaml.Shapes.Polyline> Layers { get; } = [];
        public List<double> Thickness { get; } = [];
    }

    private LaserLive? _laserLive;

    /// <summary>落笔：开一条实时激光描边。返回 false 表示这一笔不归激光管（照常走后面的流程）。</summary>
    private bool TryBeginLaserLive(PageView page, Point viewPos, uint pointerId)
    {
        if (_tool != ToolKind.Laser || LaserSeconds <= 0 || !LicenseGate.CanEdit) return false;
        if (page.LaserGlowLayer is not { } glow) return false;

        // 上一笔没收到抬笔（系统吞了 Released）就先结掉，别让两条线串成一条
        if (_laserLive is not null) EndLaserLive();

        var p = ToPagePoint(page, viewPos);
        if (p.X < -LaserLive.Pad || p.Y < -LaserLive.Pad
            || p.X > page.W + LaserLive.Pad || p.Y > page.H + LaserLive.Pad) return false;

        // 锚点固定为「纸面左上角再往外 Pad」：整张纸连同四周余量都在元素尺寸内，
        // 无论笔往哪个方向走、线有多粗，圆头和光晕都不会被布局边界削掉。
        var live = new LaserLive
        {
            Page = page,
            PointerId = pointerId,
            Ax = -LaserLive.Pad,
            Ay = -LaserLive.Pad
        };
        var w = LaserBaseWidth();

        // 层次与抬笔后的 AddLaserGlowPoints 完全一致，观感才不会「一抬手就跳一下」
        foreach (var (scale, alpha) in LaserRings)
            AddLaserLiveLayer(live, glow, WithAlpha(_color, alpha), w * scale);
        AddLaserLiveLayer(live, glow, LaserCoreColor, w * LaserCoreScale);

        live.Pts.Add(p);
        PushLaserLivePoint(live);

        // 落笔这一下就把系统笔光标藏起来（那颗跟着笔尖跑的深灰小十字）
        SetLaserCursorHidden(true);

        _laserLive = live;
        return true;
    }

    private static void AddLaserLiveLayer(LaserLive live, Canvas glow, Color color, double thickness)
    {
        var line = new Microsoft.UI.Xaml.Shapes.Polyline
        {
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,

            // Shape 默认 Stretch=Fill，放进 Canvas 会塌成 0×0（实测画不出东西）
            Stretch = Stretch.None,

            // 尺寸一次给足（纸面 + 四周 Pad），后面只管往 Points 里加点。
            // 千万别改成「按已画到的最大坐标算宽高」——那样笔画往左上走时
            // 元素布局框不够大，Shape 会把上面和左边的那一截裁掉。
            Width = live.Page.W + LaserLive.Pad * 2,
            Height = live.Page.H + LaserLive.Pad * 2
        };

        Canvas.SetLeft(line, live.Ax);
        Canvas.SetTop(line, live.Ay);
        glow.Children.Add(line);

        live.Layers.Add(line);
        live.Thickness.Add(thickness);
    }

    /// <summary>笔在纸上移动：记一个点，六条描边各加一个点。（只读坐标，不碰指针）</summary>
    private void AppendLaserLivePoint(PageView page, Point viewPos)
    {
        if (_laserLive is not { } live || !ReferenceEquals(live.Page, page)) return;

        var p = ToPagePoint(page, viewPos);

        // 抽稀：0.8 DIP 以内不记，既省渲染也让端点圆头不至于密密麻麻
        if (live.Pts.Count > 0)
        {
            var last = live.Pts[^1];
            if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) < 0.8) return;
        }

        live.Pts.Add(p);
        PushLaserLivePoint(live);
    }

    private static void PushLaserLivePoint(LaserLive live)
    {
        var p = live.Pts[^1];
        var x = p.X - live.Ax;
        var y = p.Y - live.Ay;

        // 宽高在 AddLaserLiveLayer 里已经一次给足，这里只加点
        foreach (var line in live.Layers)
            line.Points.Add(new Point(x, y));
    }

    /// <summary>
    /// 抬笔：把实时那六条撤掉，用同一套点串重画一遍成品，并开始倒计时淡出。
    /// 之所以重画而不是直接留着实时的：成品按包围盒重新取原点，坐标更规整，
    /// 也保证「一键导出/截图」看到的和日志里记录的一致。
    /// </summary>
    private void EndLaserLive()
    {
        if (_laserLive is not { } live) return;
        _laserLive = null;

        // 抬笔就把光标还回去（无论下面画没画成，都不能让光标一直隐身）
        SetLaserCursorHidden(false);

        try
        {
            if (live.Page.LaserGlowLayer is { } glow)
                foreach (var line in live.Layers) glow.Children.Remove(line);

            if (live.Pts.Count < 2)
            {
                InkProbe.Log($"LASER live drop pts={live.Pts.Count}");
                return;   // 点一下没画线，不留痕迹
            }

            AddLaserGlowPoints(live.Page, [live.Pts]);
            EnqueueLaserBatch(live.Page);

            InkProbe.Log($"LASER live end pts={live.Pts.Count} w={LaserBaseWidth():0.0}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("LASER live end fail " + ex.Message);
        }
    }

    // ==================== 激光笔：藏掉系统的笔光标（0.9.14）====================
    //
    // 摘笔之后笔就成了普通指针，Windows 会在笔尖处画它自己的「笔光标」
    // （一个深灰的小菱形十字）。以前 InkPresenter 吃笔时系统不画这个东西，
    // 现在书写时它跟着笔尖跑，白纸上一颗灰点很扎眼。
    //
    // 它是标准光标（系统设置里 PenVisualization 那一套），所以能治：
    //   ① 落笔那一刻把窗口光标设成空；
    //   ② 子类化窗口过程拦 WM_SETCURSOR，别让系统每一帧又把它设回来。
    // 只在 _laserCursorHide 为真（激光笔正按着）时拦，鼠标和其它工具完全不受影响。
    // 任何一步失败都只是「光标照旧」，绝不影响书写 —— 全部 try 包着。

    private const int WmSetCursor = 0x0020;
    private const int IdcArrow = 32512;

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr cursorName);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, IntPtr pfnSubclass,
                                                 UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
                                        UIntPtr uIdSubclass, IntPtr dwRefData);

    /// <summary>委托必须静态持有：一旦被 GC 回收，子类化回调会直接把进程打崩。</summary>
    private static SubclassProc? _laserSubclassKeepAlive;
    private static IntPtr _laserSubclassPtr;
    private static MainWindow? _laserSubclassOwner;
    private static readonly UIntPtr LaserSubclassId = (UIntPtr)0x1A5E;

    private bool _laserCursorHide;

    /// <summary>窗口一建好就挂上；装不上也不要紧，最多是那颗笔光标还在。</summary>
    private void InstallLaserCursorHook()
    {
        if (_laserSubclassPtr != IntPtr.Zero) return;

        try
        {
            _laserSubclassKeepAlive = LaserCursorSubclass;
            _laserSubclassPtr = Marshal.GetFunctionPointerForDelegate(_laserSubclassKeepAlive);
            _laserSubclassOwner = this;
            SetWindowSubclass(_hwnd, _laserSubclassPtr, LaserSubclassId, IntPtr.Zero);
        }
        catch
        {
            // 装不上就算了，书写和激光笔都不受影响
        }
    }

    private static IntPtr LaserCursorSubclass(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
                                              UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        try
        {
            var owner = _laserSubclassOwner;
            if (owner is not null && (uMsg == WmPointerDown || uMsg == WmPointerUpdate))
                owner.OnWin32PenPointer(wParam);

            if (uMsg == WmSetCursor && owner is not null && owner._laserCursorHide)
            {
                SetCursor(IntPtr.Zero);
                return 1;   // 已处理：系统别再把它设回来
            }
        }
        catch
        {
            // 这个回调里绝不能往外抛
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    /// <summary>激光笔落笔 / 抬笔时切换：藏笔光标 / 还回默认箭头。</summary>
    private void SetLaserCursorHidden(bool hide)
    {
        if (_laserCursorHide == hide) return;
        _laserCursorHide = hide;

        try
        {
            SetCursor(hide ? IntPtr.Zero : LoadCursor(IntPtr.Zero, (IntPtr)IdcArrow));
        }
        catch
        {
        }
    }

    /// <summary>补光晕期间的重入闸（见 AddLaserGlowPoints）。</summary>
    private bool _laserGlowBusy;
    /// <summary>
    /// 兼容旧路径：某些机器上「摘笔」万一没生效，笔迹还是会从 StrokesCollected 出来。
    /// 这时仍然把它点亮成光晕（最坏情况下按住期间是实心红，但笔迹绝不会丢）。
    /// </summary>
    private void AddLaserGlow(PageView page, IReadOnlyList<InkStroke> strokes)
    {
        var list = new List<IReadOnlyList<Point>>(strokes.Count);
        foreach (var src in strokes)
        {
            var pts = new List<Point>();
            foreach (var p in src.GetInkPoints()) pts.Add(p.Position);
            if (pts.Count >= 2) list.Add(pts);
        }

        AddLaserGlowPoints(page, list);
    }

    /// <summary>把若干条点串画成「外晕 + 白芯」。</summary>
    private void AddLaserGlowPoints(PageView page, IReadOnlyList<IReadOnlyList<Point>> strokes)
    {
        if (page.LaserGlowLayer is not { } glow || strokes.Count == 0) return;

        // 重入保护：万一某个系统版本在程序操作容器时也发 StrokesCollected，
        // 这里会被反复复制。加个闸，最坏情况只是少画一层。
        if (_laserGlowBusy) return;
        _laserGlowBusy = true;

        var w = LaserBaseWidth();

        try
        {
            foreach (var pts in strokes)
            {
                if (pts.Count < 2) continue;

                // 统一平移到以包围盒左上角为原点：Canvas 里再按 Left/Top 摆回去。
                // 直接把页面绝对坐标塞给 Shape 时，实测画面上什么都没有；
                // 相对坐标 + 显式定位是最稳的画法。
                var minX = double.MaxValue;
                var minY = double.MaxValue;
                foreach (var p in pts)
                {
                    minX = Math.Min(minX, p.X);
                    minY = Math.Min(minY, p.Y);
                }

                var local = new List<Point>(pts.Count);
                foreach (var p in pts) local.Add(new Point(p.X - minX, p.Y - minY));

                foreach (var (scale, alpha) in LaserRings)
                    glow.Children.Add(MakeLaserPath(local, minX, minY,
                        WithAlpha(_color, alpha), w * scale));

                // 白芯压最上面
                glow.Children.Add(MakeLaserPath(local, minX, minY,
                    LaserCoreColor, w * LaserCoreScale));
            }

            // 万一有湿墨漏进来（摘笔没生效的机器），墨迹层里的原件必须清掉，
            // 否则会露出一条不透明的实心红线（InkPresenter 不吃 alpha）。
            page.LaserInk?.InkPresenter.StrokeContainer.Clear();

            InkProbe.Log($"LASER glow strokes={strokes.Count} paths={glow.Children.Count} w={w:0.0}");
        }
        catch (Exception ex)
        {
            // 容器已失效（关标签/切页/清空）不用管；这里绝不能把书写链路带崩
            InkProbe.Log("LASER glow fail " + ex.Message);
        }
        finally
        {
            _laserGlowBusy = false;
        }
    }

    /// <summary>把一串页面坐标点画成一条圆头描边（激光笔的一层）。</summary>
    private static Microsoft.UI.Xaml.Shapes.Polyline MakeLaserPath(
        IReadOnlyList<Point> pts, double left, double top, Color color, double thickness)
    {
        // 用 Polyline 而不是 Path + PathGeometry：实测 PathGeometry.PolyLineSegment 拼出来
        // 的 Data.Bounds 是空的（0,0,0,0），一条都画不出来。Polyline 直接收点，稳。
        var line = new Microsoft.UI.Xaml.Shapes.Polyline
        {
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,

            // 关键：WinUI 的 Shape 默认 Stretch=Fill，放进 Canvas 后没有约束尺寸，
            // 会直接塌成 ActualWidth/Height = 0（实测就是这个，画面上什么都没有）。
            // 显式 None 让它按点自身的坐标画。
            Stretch = Stretch.None
        };

        // 四周留出「半个线宽 + 2」的余量。圆头端帽和斜接会画到点坐标以外，
        // 不留这一圈，Shape 的布局框就会把上边和左边那一小截削掉 ——
        // 0.9.13 用户看到的就是「写完上面和左边被裁一点」。
        var pad = thickness * 0.5 + 2;

        double maxX = 0, maxY = 0;
        foreach (var p in pts)
        {
            var q = new Point(p.X + pad, p.Y + pad);
            line.Points.Add(q);
            if (q.X > maxX) maxX = q.X;
            if (q.Y > maxY) maxY = q.Y;
        }

        line.Width = maxX + pad;
        line.Height = maxY + pad;

        Canvas.SetLeft(line, left - pad);
        Canvas.SetTop(line, top - pad);
        return line;
    }

    /// <summary>同一个颜色换个透明度（激光笔的三层都从当前笔色派生，改色就整条跟着变）。</summary>
    private static Color WithAlpha(Color c, double alpha) =>
        Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), c.R, c.G, c.B);

    // ==================== 激光笔：到点渐隐 ====================

    /// <summary>淡出分几步、每步多少毫秒。总时长 ≈ 步数 × 间隔，太长会让人觉得笔迹赖着不走。</summary>
    private const int LaserFadeSteps = 6;
    private const int LaserFadeStepMs = 60;

    private sealed class LaserBatch
    {
        /// <summary>哪一页还有没消失的激光笔迹。整页共用一个激光层，所以按页记。</summary>
        public required PageView Page { get; init; }

        public DateTime Expire { get; set; }

        /// <summary>已经淡出了几步。0 = 还没开始。</summary>
        public int FadeStep { get; set; }
    }

    /// <summary>
    /// 激光笔落墨完成：把这一页的到期时间往后推。
    /// 只要还在一笔接一笔地写，倒计时就不断重置——
    /// 写一串汉字时前面的笔画不会中途消失，停笔之后才整体开始倒数。
    /// </summary>
    private void EnqueueLaserBatch(PageView page)
    {
        var seconds = Math.Max(0, LaserSeconds);
        if (seconds <= 0) return;   // 「不自动消失」时笔根本不落激光层（见 ApplyPenInputTo）

        var batch = _laserBatches.FirstOrDefault(b => ReferenceEquals(b.Page, page));
        if (batch is null)
        {
            batch = new LaserBatch { Page = page };
            _laserBatches.Add(batch);
        }

        batch.Expire = DateTime.Now.AddSeconds(seconds);   // 每写完一笔都重新计时

        // 淡到一半又续写：整层重新点亮。激光层是整页共用的，
        // 不恢复的话新写的会跟着旧的一起半透明，同一串字会花
        batch.FadeStep = 0;
        if (page.LaserInk is { } ink)
        {
            ink.Visibility = Visibility.Visible;
            ink.Opacity = 1;
        }

        // 光晕画布是独立元素，透明度得单独复位，否则新写的笔迹整条发灰
        if (page.LaserGlowLayer is { } glow) glow.Opacity = 1;

        if (_laserSweeper is null)
        {
            _laserSweeper = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LaserFadeStepMs) };
            _laserSweeper.Tick += (_, _) => LaserSweep();
        }
        _laserSweeper.Start();
    }

    private void LaserSweep()
    {
        var now = DateTime.Now;

        for (var i = _laserBatches.Count - 1; i >= 0; i--)
        {
            var batch = _laserBatches[i];

            if (batch.Expire > now) continue;

            // 到期后先渐隐，别一刀切掉。瞬间消失的观感很硬——
            // 用户给的效果参照就是「淡下去」，不是「啪一下没了」。
            batch.FadeStep++;

            if (batch.FadeStep > LaserFadeSteps)
            {
                ClearLaserLayer(batch.Page);
                _laserBatches.RemoveAt(i);
                continue;
            }

            // 只改元素 Opacity。改 InkStroke 的颜色 alpha 是没用的：
            // InkPresenter 把墨迹光栅化缓存了，属性读得回来但画面不动（实测差异 0 像素）。
            var t = 1.0 - (double)batch.FadeStep / (LaserFadeSteps + 1);

            if (batch.Page.LaserInk is { } ink)
                ink.Opacity = t * t;   // 平方：前段慢、收尾利落

            // 真正看得见的是画布那几层，它必须同步淡，否则墨迹层空了画面还亮着
            if (batch.Page.LaserGlowLayer is { } glow)
                glow.Opacity = t * t;
        }

        if (_laserBatches.Count == 0) _laserSweeper?.Stop();
    }

    /// <summary>清空一页的激光层。</summary>
    private void ClearLaserLayer(PageView page)
    {
        // 正在画的那一笔也要扔掉：否则清完之后它还会继续往空画布上加描边
        if (_laserLive is { } live && ReferenceEquals(live.Page, page))
        {
            _laserLive = null;
            SetLaserCursorHidden(false);
        }

        // 画布先清：它才是眼睛看到的那些层
        if (page.LaserGlowLayer is { } glow)
        {
            glow.Children.Clear();
            glow.Opacity = 1;
        }

        if (page.LaserInk is not { } ink) return;

        try
        {
            ink.InkPresenter.StrokeContainer.Clear();
        }
        catch
        {
            // 容器已失效（关标签/清空），不用管
        }

        // 清完容器这一层就是空的，画面没有任何东西，
        // 所以透明度和可见性都要复位——否则下一次落笔的第一笔是「隐身」的，
        // 要等抬笔时才被 EnqueueLaserBatch 点亮。
        ink.Opacity = 1;
        ink.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 立刻清掉所有激光笔迹。保存、导出、关页面前都要调——
    /// 激光层本来就不参与存档和导出，但清掉能省内存，也让「导出前的画面」和导出一致。
    /// </summary>
    private void FlushLaserStrokes()
    {
        if (_active is { } session)
            foreach (var page in session.Pages)
                ClearLaserLayer(page);

        _laserBatches.Clear();
        _laserSweeper?.Stop();
    }

    /// <summary>工具栏「激光笔消失时间」按钮：弹出时长选择。</summary>
    private async void LaserTime_Click(object sender, RoutedEventArgs e)
    {
        // 1.8.4：激光时长从系统菜单改为「纸间浮笺」六格触控卡（选择即应用）。
        var panel = new StackPanel { Spacing = 8, Width = 258 };
        var grid = new Grid { RowSpacing = 6, ColumnSpacing = 6 };
        for (var c = 0; c < 3; c++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var r = 0; r < 2; r++) grid.RowDefinitions.Add(new RowDefinition());
        FocusDialog? dialog = null;
        (string Label, int Seconds)[] options =
        [
            ("1 秒", 1), ("2 秒", 2), ("3 秒", 3),
            ("5 秒", 5), ("10 秒", 10), ("不消失", 0)
        ];
        var buttons = new List<Button>();
        void Refresh()
        {
            foreach (var b in buttons)
            {
                var on = (int)b.Tag == LaserSeconds;
                b.Background = on ? Res("AccentSoft") : Res("Surface");
                b.BorderBrush = on ? Res("Accent") : Res("DialogBorder");
                b.Foreground = on ? Res("AccentDeep") : Res("TextPrimary");
            }
        }
        for (var i = 0; i < options.Length; i++)
        {
            var (label, seconds) = options[i];
            var b = new Button
            {
                Content = label, Tag = seconds, Height = 38, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12
            };
            b.Click += (_, _) =>
            {
                LaserSeconds = seconds;
                AppSettings.SetLaserSeconds(seconds);
                ApplyPagePenInput();
                SyncToolUi();
                Refresh();
                dialog?.Hide();
            };
            Grid.SetRow(b, i / 3); Grid.SetColumn(b, i % 3);
            grid.Children.Add(b); buttons.Add(b);
        }
        Refresh();
        panel.Children.Add(grid);
        FocusDialog.SetAnchor((FrameworkElement)sender);
        dialog = new FocusDialog
        {
            Title = "激光停留", CompactBadge = "选择即应用", QuickPanel = true,
            Content = panel, XamlRoot = Root.XamlRoot, Anchor = (FrameworkElement)sender
        };
        StyleDialog(dialog);
        await dialog.ShowAsync();
    }

    // ==================== 撤销 / 重做 ====================

    private sealed class UndoStep
    {
        /// <summary>这一步发生在第几页。撤销/重做必须回到那一页去改，不能改到当前页。</summary>
        public int Page { get; init; }

        /// <summary>
        /// 这一步发生在哪个图层（图层 Id）。撤销时可能已经切到别的层，必须按它定位回去；
        /// 图层被删了（Id 已不存在）就落到当前活动层——那是最接近的合理归宿。
        /// </summary>
        public string? LayerId { get; init; }

        public List<InkStroke> Added { get; init; } = [];
        public List<InkStroke> Removed { get; init; } = [];

        /// <summary>
        /// 按图层核销的笔迹（「清除本页墨迹」用）：图层 Id → 那一层被清掉的笔。
        ///
        /// <para>为什么不直接塞进 <see cref="Removed"/>：那条老路只带一个
        /// <see cref="LayerId"/>，撤销时会把所有层的笔迹全倒进当前活动层。
        /// 整页清墨迹是好几个层同时清空，必须各回各家。</para>
        /// </summary>
        public Dictionary<string, List<InkStroke>> RemovedByLayer { get; init; } = [];

        /// <summary>这一步新增的文字对象（美化）。撤销时移除。</summary>
        public List<TextObject> TextAdded { get; init; } = [];

        /// <summary>这一步删掉的文字对象（橡皮擦字）。撤销时恢复。</summary>
        public List<TextObject> TextRemoved { get; init; } = [];

        /// <summary>这一步动过的图片：插入 / 删除 / 拖动 / 缩放 / 旋转。</summary>
        public List<ImageChange> ImageChanges { get; init; } = [];

        /// <summary>这一步动过的胶带（0.9.29）：贴 / 掀开。</summary>
        public List<TapeChange> TapeChanges { get; init; } = [];

        /// <summary>
        /// 这一步改过的页面留白（1.1.0）：四边数值 + 留白区纸型。
        /// 一步里可以带好几页（「应用于整本笔记」），撤销就是把它们换回去。
        /// </summary>
        public List<MarginChange> MarginChanges { get; init; } = [];
    }

    /// <summary>
    /// 一次留白变更（1.1.0）。只记「改之前」和「改之后」两套数值 ——
    /// 内容偏移是按这两套数值算出来的，撤销时再算一次就回到原位。
    /// </summary>
    private sealed class MarginChange(int pageIndex, PageMargin before, string paperBefore,
        PageMargin after, string paperAfter)
    {
        public int PageIndex { get; } = pageIndex;
        public PageMargin Before { get; } = before.Clone();
        public PageMargin After { get; } = after.Clone();
        public string PaperBefore { get; } = paperBefore;
        public string PaperAfter { get; } = paperAfter;
    }

    /// <summary>
    /// 一段胶带的一步变化。语义和 <see cref="ImageChange"/> 完全一样：
    /// <see cref="Before"/> 为 null 表示「这一步是贴上去」；
    /// <see cref="After"/> 为 null 表示「这一步是撕掉」；
    /// 两者都有就是掀开 / 盖回。
    /// </summary>
    private sealed class TapeChange(TapeObject target, TapeObject? before, TapeObject? after)
    {
        public TapeObject Target { get; } = target;
        public TapeObject? Before { get; } = before;
        public TapeObject? After { get; } = after;
    }

    /// <summary>
    /// 一张图片的一步变化。
    /// <see cref="Before"/> 为 null 表示「这一步是插入」；
    /// <see cref="After"/> 为 null 表示「这一步是删除」；
    /// 两者都有就是几何变化（拖动 / 缩放 / 旋转）。
    /// </summary>
    private sealed class ImageChange(ImageObject target, ImageObject? before, ImageObject? after)
    {
        public ImageObject Target { get; } = target;
        public ImageObject? Before { get; } = before;
        public ImageObject? After { get; } = after;
    }

    private void Record(UndoStep step)
    {
        // 没有活动会话时 UndoStack 指向共享的空栈，写进去会污染全局
        if (_active is null) return;

        UndoStack.Add(step);
        if (UndoStack.Count > 100) UndoStack.RemoveAt(0);
        RedoStack.Clear();
        UpdateButtons();
    }

    private InkContainer? ContainerOf(int pageIndex)
    {
        var pages = _active?.Pages;
        if (pages is null || pages.Count == 0) return null;
        var i = Math.Clamp(pageIndex, 0, pages.Count - 1);
        return pages[i].Container;
    }

    /// <summary>
    /// 按图层 Id 定位那一页某个图层的容器（撤销/重做用）。
    ///
    /// <para>
    /// 层被删了（Id 找不到）就返回 null 让这步撤销作废，**绝不能落回当前活动层**——
    /// 那会把「原本在已删层里的笔迹」塞进别的层，「撤销删除」变成往另一层乱加东西。
    /// 删除图层时 <see cref="DropUndoStepsOfLayer"/> 已经把这类步骤从栈里剔掉了，
    /// 这里的 null 是双保险。
    /// </para>
    /// </summary>
    private InkContainer? LayerContainerOf(int pageIndex, string? layerId)
    {
        var page = PageOf(pageIndex);
        if (page is null) return null;

        if (!string.IsNullOrEmpty(layerId))
        {
            var layer = page.Layers.FirstOrDefault(l => l.Id == layerId);
            if (layer is null) return null;

            if (_active is { } session) EnsurePageInkForLayer(session, page, layer);
            return layer.Container;
        }

        // 没记层的步骤（文字/图片）才落回当前层
        return page.Container;
    }

    private PageView? PageOf(int pageIndex)
    {
        var pages = _active?.Pages;
        if (pages is null || pageIndex < 0 || pageIndex >= pages.Count) return null;
        return pages[pageIndex];
    }

    private void Undo()
    {
        if (UndoStack.Count == 0) return;

        // 缩放框里握着的是旧的笔迹引用，撤销后这些对象已经脱钩，必须收掉
        HideSnapHandles();
        _beautifyEpoch++;   // 正在跑的分析用的是撤销前的快照，回来别把撤销结果又盖掉
        var step = UndoStack[^1];
        UndoStack.RemoveAt(UndoStack.Count - 1);
        ApplyUndoStep(step, reverse: true);
        RedoStack.Add(step);
        UpdateButtons();
        MarkDirty(step.Page);
    }

    private void Redo()
    {
        if (RedoStack.Count == 0) return;
        HideSnapHandles();
        _beautifyEpoch++;
        var step = RedoStack[^1];
        RedoStack.RemoveAt(RedoStack.Count - 1);
        ApplyUndoStep(step, reverse: false);
        UndoStack.Add(step);
        UpdateButtons();
        MarkDirty(step.Page);
    }

    private void MarkDirty(int pageIndex)
    {
        if (_active is null) return;
        _active.Dirty.Add(pageIndex);
        ScheduleSave();
    }

    private void ApplyUndoStep(UndoStep step, bool reverse)
    {
        // 版面类步骤（页面留白）单独收掉：它会把整页内容按新留白挪一次，
        // 和处理完再走笔迹的结果会打架，所以处理完直接返回。
        if (step.MarginChanges.Count > 0)
        {
            if (_active is { } marginSession)
            {
                foreach (var change in step.MarginChanges)
                {
                    if (change.PageIndex < 0 || change.PageIndex >= marginSession.Pages.Count) continue;

                    ApplyMarginToPage(
                        marginSession.Pages[change.PageIndex],
                        reverse ? change.Before : change.After,
                        reverse ? change.PaperBefore : change.PaperAfter);
                }

                LayoutPages(marginSession);
                _ = EnsurePageBitmapsAsync();

                // 一步可能带好几页（整本应用），逐页标脏 —— 只标第一页的话，
                // 撤销之后别的页的留白改动不会被写进存档
                foreach (var change in step.MarginChanges) MarkDirty(change.PageIndex);
            }

            return;
        }

        // 图片不依赖墨迹容器，也不依赖文字层：单独一节处理，处理完再走笔迹
        if (step.ImageChanges.Count > 0 && PageOf(step.Page) is { } imagePage)
        {
            foreach (var change in step.ImageChanges)
            {
                var target = reverse ? change.Before : change.After;

                if (target is null)
                {
                    // 反向撤销「插入」或者正向重做「删除」：把图从页面上摘掉
                    imagePage.Images.Remove(change.Target);
                    imagePage.ImageNodes.Remove(change.Target);
                }
                else
                {
                    if (!imagePage.Images.Contains(change.Target)) imagePage.Images.Add(change.Target);
                    change.Target.CopyFrom(target);
                }
            }

            RenderImages(imagePage);

            // 选中框是按旧几何画的，撤销后位置会错，直接收掉
            if (_selImage is not null && ReferenceEquals(imagePage, _selImagePage)) DeselectImage();
        }

        // 胶带同样不依赖墨迹容器：贴 / 掀开都只是改这一层贴纸
        if (step.TapeChanges.Count > 0 && PageOf(step.Page) is { } tapePage)
        {
            foreach (var change in step.TapeChanges)
            {
                var target = reverse ? change.Before : change.After;

                if (target is null)
                {
                    // 反向撤销「贴上」或者正向重做「撕掉」：把胶带从页面上摘掉
                    tapePage.Tapes.Remove(change.Target);
                    tapePage.TapeNodes.Remove(change.Target);
                }
                else
                {
                    if (!tapePage.Tapes.Contains(change.Target)) tapePage.Tapes.Add(change.Target);
                    change.Target.CopyFrom(target);
                }
            }

            RenderTapes(tapePage);
        }

        // 文字对象不依赖墨迹容器：撤销一页的文字时，那一页的 InkCanvas 可能压根没建
        if ((step.TextAdded.Count > 0 || step.TextRemoved.Count > 0) && PageOf(step.Page) is { } page)
        {
            // reverse：撤回「新增的文字」+ 恢复「删掉的文字」；正着走反过来
            if (reverse)
            {
                foreach (var t in step.TextAdded) page.Texts.Remove(t);
                page.Texts.AddRange(step.TextRemoved);
            }
            else
            {
                foreach (var t in step.TextRemoved) page.Texts.Remove(t);
                page.Texts.AddRange(step.TextAdded);
            }

            RenderTexts(page);
        }

        // 整页清墨迹（清除本页墨迹）：一层一层各回各家。
        // 不能借用下面 Removed 那条路 —— 它只有一个 LayerId，会把好几层的笔全倒进当前层。
        if (step.RemovedByLayer.Count > 0)
        {
            foreach (var layerId in step.RemovedByLayer.Keys.ToArray())
            {
                if (LayerContainerOf(step.Page, layerId) is not { } layerBox) continue;

                var strokes = step.RemovedByLayer[layerId];

                if (reverse)
                {
                    // 同 Removed 那条路：被 Clear() 摘掉的 InkStroke 已经和容器脱钩，
                    // 直接 AddStrokes 回去是静默失败，只能按几何重建；
                    // 重建出来的是新对象，必须写回 step，否则重做时删的是一批死引用。
                    var rebuilt = new List<InkStroke>(strokes.Count);
                    foreach (var stroke in strokes)
                        if (RebuildStroke(stroke) is { } one) rebuilt.Add(one);

                    layerBox.AddStrokes(rebuilt);
                    step.RemovedByLayer[layerId] = rebuilt;

                    InkProbe.Log($"UNDO clearink layer={layerId} want={strokes.Count} ok={rebuilt.Count}");
                }
                else RemoveStrokes(layerBox, strokes);
            }
        }

        var container = LayerContainerOf(step.Page, step.LayerId);
        if (container is null) return;

        if (step.Added.Count > 0)
        {
            if (reverse) RemoveStrokes(container, step.Added);
            else
            {
                // 同下：撤销时被 DeleteSelected 脱钩过的 InkStroke 直接 AddStrokes 回去是
                // **静默失败**（redo 写字/画线以前一直是坏的，只是没人注意）。
                // 还在容器里的（没被删过）原样留着，脱钩的按几何重建，否则会重复一笔。
                var live = container.GetStrokes();
                var back = new List<InkStroke>(step.Added.Count);
                foreach (var stroke in step.Added)
                {
                    if (live.Contains(stroke)) { back.Add(stroke); continue; }
                    if (RebuildStroke(stroke) is { } one) back.Add(one);
                }

                container.AddStrokes(back);
                step.Added.Clear();
                step.Added.AddRange(back);
            }
        }

        if (step.Removed.Count > 0)
        {
            if (reverse)
            {
                // ❗不能直接 AddStrokes(step.Removed)：DeleteSelected() 删掉的 InkStroke
                // 已经和容器脱钩，加回去是**静默失败**（实测 want=1 before=62 after=62）。
                // 系统橡皮擦除、清空页、套索删除全都走这条路，所以「撤销擦除」以前一直是坏的。
                // 唯一可靠的办法是拿它剩下的几何数据重建一笔，再把 step 里的引用换掉，
                // 否则重做时删的还是那些失效对象。
                var rebuilt = new List<InkStroke>(step.Removed.Count);
                foreach (var stroke in step.Removed)
                    if (RebuildStroke(stroke) is { } one) rebuilt.Add(one);

                container.AddStrokes(rebuilt);

                InkProbe.Log($"UNDO rebuild want={step.Removed.Count} "
                             + $"ok={rebuilt.Count} total={container.GetStrokes().Count}");

                // 0.9.88：撤销「手写→文字」的美化后，原笔迹是按几何重建出来的**新 Id**。
                // 不记账的话，下一轮抬笔会把这批笔当成「刚写的」又送识别器 ——
                // 用户明明撤回了错字、想保留手写，结果被硬认成另一个错字。
                // 现场日志：同一位置同一批笔连续三次（仁逊 → 众扯 → 众扯），
                // 每次前面都紧跟着一条 UNDO rebuild。
                //
                // 只记 BeautifySettled、不记 RestoredIds：这批笔不再被自动重认，
                // 但用户在这行后面接着写的新字仍能正常美化（RestoredIds 是整段硬排除，
                // 塞进去会把同行的新笔一起挡掉，等于「后面的字不美化」）。
                if (step.TextAdded.Count > 0 && PageOf(step.Page) is { } revertedPage)
                {
                    foreach (var s in rebuilt) revertedPage.BeautifySettled.Add(s.Id);
                    InkProbe.Log($"UNDO beautify-reverted page={revertedPage.Index} "
                                 + $"settled={rebuilt.Count} total={revertedPage.BeautifySettled.Count}");
                }

                step.Removed.Clear();
                step.Removed.AddRange(rebuilt);
            }
            else RemoveStrokes(container, step.Removed);
        }
    }

    /// <summary>
    /// 用一笔的几何数据重新造一笔。
    ///
    /// 必须这么做的原因：<c>InkStrokeContainer.DeleteSelected()</c> 删掉的 InkStroke
    /// 已经和容器脱钩，再 <c>AddStrokes</c> 回去是**静默失败**（实测 want=1、before=62、after=62）。
    /// 所以撤销笔迹删除不能"把原对象放回去"，只能拿 InkPoints + DrawingAttributes 重建。
    ///
    /// 代价：重建后采样点被固定，和原来的平滑曲线可能有一像素级的差别，
    /// 但颜色、粗细、笔尖形状、压感（InkPoint 里带着）都保留。
    /// </summary>
    private static InkStroke? RebuildStroke(InkStroke source)
    {
        try
        {
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(CopyAttributes(source));

            return builder.CreateStrokeFromInkPoints(
                source.GetInkPoints(), System.Numerics.Matrix3x2.Identity);
        }
        catch (Exception ex)
        {
            InkProbe.Log("REBUILD fail " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 把一笔整体平移 (dx, dy) 后重建成新的一笔（「加空白书写区」把下方内容推下去用）。
    ///
    /// 走的是和 <see cref="RebuildStroke"/> 同一条路：容器里的笔迹几何改不了，
    /// 只能拿点集重新造。这里逐点改坐标，压感 / 倾角 / 时间戳原样带走 ——
    /// 用 <c>Matrix3x2</c> 传平移也行，但点集自己搬更直观，也不依赖矩阵是否作用在笔尖上。
    /// </summary>
    private static InkStroke? TranslateStroke(InkStroke source, double dx, double dy)
    {
        try
        {
            var points = new List<InkPoint>();
            foreach (var point in source.GetInkPoints())
            {
                var moved = new Point(point.Position.X + dx, point.Position.Y + dy);
                points.Add(new InkPoint(moved, point.Pressure, point.TiltX, point.TiltY, point.Timestamp));
            }

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(CopyAttributes(source));

            return builder.CreateStrokeFromInkPoints(points, System.Numerics.Matrix3x2.Identity);
        }
        catch (Exception ex)
        {
            InkProbe.Log("REBUILD move fail " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 复制一笔的绘制属性。<c>InkDrawingAttributes</c> 没有 Clone()，只能逐项抄。
    /// 漏掉哪一项，重建出来的笔画就会变样（尤其是荧光笔的 DrawAsHighlighter、
    /// 书法笔的 PenTipTransform）。
    /// </summary>
    private static InkDrawingAttributes CopyAttributes(InkStroke source)
    {
        var from = source.DrawingAttributes;

        return new InkDrawingAttributes
        {
            Color = from.Color,
            Size = from.Size,
            PenTip = from.PenTip,
            // 书法笔椭圆笔尖的 +45° 旋转就是这一项。漏了它，还原手写后笔尖会变成正对行笔方向，
            // 同一句话一半斜切一半不斜切，看得出是「被改过」的
            PenTipTransform = from.PenTipTransform,
            FitToCurve = from.FitToCurve,
            IgnorePressure = from.IgnorePressure,
            IgnoreTilt = from.IgnoreTilt,
            DrawAsHighlighter = from.DrawAsHighlighter
        };
    }

    /// <summary>
    /// WinUI 3 的 InkStrokeContainer 没有 RemoveStrokes，只能走
    /// "标记 Selected + DeleteSelected" 这条路。
    /// </summary>
    private static void RemoveStrokes(InkContainer container, List<InkStroke> strokes)
    {
        foreach (var stroke in strokes) stroke.Selected = true;
        container.DeleteSelected();
        foreach (var stroke in strokes) stroke.Selected = false;
    }

    private void UpdateButtons()
    {
        UndoButton.IsEnabled = UndoStack.Count > 0;
        RedoButton.IsEnabled = RedoStack.Count > 0;
    }

}
