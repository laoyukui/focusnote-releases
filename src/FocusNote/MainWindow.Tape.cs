using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace FocusNote;

/// <summary>
/// 胶带（0.9.29）：在纸上拉出一段胶带盖住墨迹，再点一下掀开、露出底下的字。
///
/// <para><b>为什么胶带本身是一段墨迹，而不是一层贴纸：</b>
/// WinUI 的 InkCanvas 把笔迹画在单独的合成层上 —— 试过把贴纸放在 Grid 里
/// ZIndex 56、甚至挪成最后一个子元素，真实屏幕上笔迹依然盖在贴纸上面
///（PrintWindow 和屏幕截图都验过）。贴纸永远压不住墨迹。</para>
///
/// <para>现在改成「胶带 = 几笔横向的粗笔迹」：它是真正的墨迹，加在当前层已有笔迹之后，
/// 于是天然盖在它们上面；掀开 = 把这几笔删掉，底下的字原样露出来（一笔都没动过）。
/// 附带的好处：胶带跟着 ISF 一起落盘、能撤销、能导出 PDF、橡皮也能擦。</para>
///
/// <para>贴纸层（<see cref="PageView.TapeLayer"/>）仍然保留，但只画两样东西：
/// 拖动时的虚线预览框，以及「已掀开」那段胶带的虚线轮廓（不然掀开之后就找不到它了）。</para>
/// </summary>
public sealed partial class MainWindow
{
    // 胶带最小尺寸（页内 DIP）：比这更小的拖动算「误点」，不落胶带
    private const double TapeMinW = 12;
    private const double TapeMinH = 8;

    /// <summary>胶带色带的主色（浅紫白）。</summary>
    private static readonly Color TapeFill = Color.FromArgb(0xFF, 0xEE, 0xEB, 0xF9);

    /// <summary>上下两条细边：让色带一眼读成「一截胶带」而不是一块涂白。</summary>
    private static readonly Color TapeEdge = Color.FromArgb(0xFF, 0xB0, 0xA9, 0xD4);

    /// <summary>顶部一道更亮的「反光」。</summary>
    private static readonly Color TapeSheen = Color.FromArgb(0xFF, 0xFB, 0xFA, 0xFF);

    // ---- 正在拖出来的那一段胶带 ----
    private bool _tapeDrawing;
    private uint _tapePointerId;
    private PageView? _tapePage;
    private Point _tapeStart;
    private Point _tapeLast;
    private Rectangle? _tapePreview;

    // ==================== 画 ====================

    /// <summary>
    /// 重建贴纸层：只画「已掀开」的虚线轮廓。盖着的胶带本身就是墨迹，页面上已经有它了。
    /// 贴 / 掀 / 撤销 / 打开笔记 / 切工具之后都调一次。
    /// </summary>
    private void RenderTapes(PageView page)
    {
        if (page.TapeLayer is not { } layer) return;

        layer.Children.Clear();
        page.TapeNodes.Clear();

        var active = _tool == ToolKind.Tape;

        foreach (var tape in page.Tapes)
        {
            if (!tape.Revealed || tape.W <= 0.5 || tape.H <= 0.5) continue;

            var outline = new Rectangle
            {
                Width = tape.W,
                Height = tape.H,
                Stroke = new SolidColorBrush(Color.FromArgb(0xB0, 0x6E, 0x68, 0xC0)),
                StrokeThickness = 1.3,
                StrokeDashArray = [3.2, 2.6],
                RadiusX = 2.5,
                RadiusY = 2.5,
                IsHitTestVisible = false,
                Visibility = active ? Visibility.Visible : Visibility.Collapsed
            };

            Canvas.SetLeft(outline, tape.X);
            Canvas.SetTop(outline, tape.Y);
            layer.Children.Add(outline);
            page.TapeNodes[tape] = outline;
        }
    }

    /// <summary>工具切换时刷新虚线轮廓的可见性（只有胶带工具下才显示）。</summary>
    private void SyncTapeLayers()
    {
        var active = _tool == ToolKind.Tape;

        foreach (var session in _sessions)
            foreach (var page in session.Pages)
                foreach (var (tape, node) in page.TapeNodes)
                    node.Visibility = tape.Revealed && active
                        ? Visibility.Visible
                        : Visibility.Collapsed;
    }

    // ==================== 胶带的笔迹 ====================

    /// <summary>一段胶带对应的那几笔：主色带 + 上下边 + 顶部反光。</summary>
    private static List<InkStroke> BuildTapeStrokes(TapeObject tape)
    {
        var strokes = new List<InkStroke>(4);
        var midY = tape.Y + tape.H / 2;

        // 主色带：矩形笔尖 + 恒定压感，一笔铺满整段
        strokes.Add(BandStroke(new Point(tape.X, midY), new Point(tape.X + tape.W, midY),
            Math.Max(2, tape.H), TapeFill));

        // 上下边与反光：贴着主色带的边线画，视觉上就是「一截有边的胶带」
        var inset = Math.Min(1.4, Math.Max(0.8, tape.H * 0.03));
        strokes.Add(BandStroke(new Point(tape.X, tape.Y + inset),
            new Point(tape.X + tape.W, tape.Y + inset), 2.2, TapeEdge));
        strokes.Add(BandStroke(new Point(tape.X, tape.Y + tape.H - inset),
            new Point(tape.X + tape.W, tape.Y + tape.H - inset), 2.2, TapeEdge));
        strokes.Add(BandStroke(new Point(tape.X + 1, tape.Y + Math.Min(tape.H * 0.22, 4)),
            new Point(tape.X + tape.W - 1, tape.Y + Math.Min(tape.H * 0.22, 4)),
            Math.Clamp(tape.H * 0.12, 1, 3), TapeSheen));

        return strokes;
    }

    /// <summary>
    /// 一笔「横带」：从 a 拉到 b，横跨 <paramref name="across"/> 粗，两端齐边。
    ///
    /// <para><b>Size 的两个分量别弄反（0.9.29 的现场）：</b>矩形笔尖下
    /// <c>Size.Width</c> 是**沿笔画方向**的长度，<c>Size.Height</c> 才是横跨宽度。
    /// 一开始两者都传 H（一条 470×120 的带子），结果带子左右各多出半个 H ——
    /// 截图里一眼就能看到「贴出来的胶带比虚线框宽一截」。
    /// 实测（--tape-probe 的 TAPE-TIP 那几行）：Size=(120,120) → 400 长的线画出 520；
    /// Size=(1,120) → 401 长、高 120，正合。所以沿方向给 1。</para>
    /// </summary>
    private static InkStroke BandStroke(Point a, Point b, double across, Color color)
    {
        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
        {
            Color = color,
            Size = new Windows.Foundation.Size(1, Math.Max(0.5, across)),
            PenTip = PenTipShape.Rectangle,
            // 直线不需要曲线拟合：拟了反而会把两端拉成圆弧
            FitToCurve = false,
            IgnorePressure = true,
            IgnoreTilt = true
        });

        const int n = 24;
        var pts = new List<InkPoint>(n + 1);
        for (var i = 0; i <= n; i++)
        {
            var t = i / (double)n;
            pts.Add(new InkPoint(
                new Point(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t), 0.5f));
        }

        return builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);
    }

    /// <summary>把一段胶带的色带写进当前活动层。</summary>
    private List<InkStroke> AddTapeStrokes(PageView page, TapeObject tape)
    {
        if (page.Container is not { } box) return [];

        var strokes = BuildTapeStrokes(tape);
        box.AddStrokes(strokes);
        return strokes;
    }

    /// <summary>颜色是不是胶带自己的三种色之一（用来把胶带笔迹和用户笔迹分开）。</summary>
    private static bool IsTapeColor(Color c) =>
        SameRgb(c, TapeFill) || SameRgb(c, TapeEdge) || SameRgb(c, TapeSheen);

    private static bool SameRgb(Color a, Color b) =>
        Math.Abs(a.R - b.R) <= 6 && Math.Abs(a.G - b.G) <= 6 && Math.Abs(a.B - b.B) <= 6;

    /// <summary>
    /// 这一页上所有胶带色带的笔画 Id（跨图层）。
    ///
    /// <para>胶带在墨迹层里就是几笔，但它们是「遮住字的一层色带」，不是字。
    /// 送进手写识别之前必须剔出去：色带又宽又高，留着会把挨着的真手写
    /// 并成同一行，行判据（每字笔数、宽高比）全部失真，本来是字的那一行反而没美化。
    /// 自动美化、套索美化都走这里。</para>
    ///
    /// <para>没贴过胶带的页直接返回空表，不扫笔迹。</para>
    /// </summary>
    private static HashSet<uint> TapeStrokeIds(PageView page)
    {
        var ids = new HashSet<uint>();
        if (page.Tapes.Count == 0) return ids;

        foreach (var layer in page.Layers)
        {
            if (layer.Container is not { } box) continue;

            foreach (var stroke in box.GetStrokes())
                if (IsTapeColor(stroke.DrawingAttributes.Color)) ids.Add(stroke.Id);
        }

        return ids;
    }

    /// <summary>
    /// 找出一段胶带在纸上的那几笔。按「胶带专用色 + 包围盒落在胶带矩形里」判定，
    /// 不依赖笔画 Id —— 落盘读回之后 Id 会变。
    /// </summary>
    private static List<InkStroke> FindTapeStrokes(PageView page, TapeObject tape)
    {
        var found = new List<InkStroke>(4);
        if (page.Container is not { } box) return found;

        var pad = 3.0;
        foreach (var stroke in box.GetStrokes())
        {
            if (!IsTapeColor(stroke.DrawingAttributes.Color)) continue;

            var r = stroke.BoundingRect;
            var cx = r.X + r.Width / 2;
            var cy = r.Y + r.Height / 2;

            // 中线落在胶带里就算（边线很细，包围盒本身只有 1~2 DIP 高）
            if (cx >= tape.X - pad && cx <= tape.X + tape.W + pad
                && cy >= tape.Y - pad && cy <= tape.Y + tape.H + pad)
                found.Add(stroke);
        }

        return found;
    }

    // ==================== 交互 ====================

    /// <summary>落点处最上面的一段胶带（后贴的在上），没有就是 null。</summary>
    private static TapeObject? HitTape(PageView page, Point local)
    {
        for (var i = page.Tapes.Count - 1; i >= 0; i--)
            if (page.Tapes[i].HitTest(local.X, local.Y)) return page.Tapes[i];

        return null;
    }

    /// <summary>
    /// 胶带工具下落笔（笔 / 鼠标都走这里）。返回 true 表示这次按下被消费掉了。
    /// <para>点在已有胶带上 = 掀开 / 盖回；点在空白处 = 开始拖一段新胶带。</para>
    /// </summary>
    private bool TapePointerDown(Point view, uint pointerId)
    {
        if (_active is not { } session) return false;

        PageView? page = null;
        foreach (var p in session.Pages)
            if (PosInFrame(p, view)) { page = p; break; }

        if (page is null) return false;

        var local = ToPagePoint(page, view);

        if (HitTape(page, local) is { } hit)
        {
            ToggleTape(page, hit);
            return true;
        }

        _tapePage = page;
        _tapeStart = local;
        _tapeLast = local;
        _tapePointerId = pointerId;
        _tapeDrawing = true;

        ShowTapePreview(page, local, local);
        return true;
    }

    private void TapePointerMove(Point view)
    {
        if (!_tapeDrawing || _tapePage is not { } page) return;
        ShowTapePreview(page, _tapeStart, ToPagePoint(page, view));
    }

    private void TapePointerUp()
    {
        if (!_tapeDrawing) return;
        _tapeDrawing = false;

        var page = _tapePage;
        _tapePage = null;
        HideTapePreview();

        if (page is null || _active is null) return;

        var a = _tapeStart;
        var b = _tapeLast;

        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        var w = Math.Abs(a.X - b.X);
        var h = Math.Abs(a.Y - b.Y);

        // 点一下没拖出来 → 当取消，不贴一段看不见的小胶带
        if (w < TapeMinW || h < TapeMinH) return;

        // 贴到纸外面去没有意义：裁到页内
        x = Math.Clamp(x, 0, Math.Max(0, page.W - 4));
        y = Math.Clamp(y, 0, Math.Max(0, page.H - 4));
        w = Math.Min(w, page.W - x);
        h = Math.Min(h, page.H - y);

        var tape = new TapeObject { X = x, Y = y, W = w, H = h };
        page.Tapes.Add(tape);

        var strokes = AddTapeStrokes(page, tape);

        _active.Dirty.Add(page.Index);
        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = page.Index,
                LayerId = ActiveLayerId(page),
                Added = strokes,
                TapeChanges = [new TapeChange(tape, null, tape.Clone())]
            });
        }

        ScheduleSave();

        InkProbe.Log($"TAPE add page={page.Index + 1} x={x:0} y={y:0} w={w:0} h={h:0} "
                     + $"strokes={strokes.Count} total={page.Tapes.Count}");
    }

    /// <summary>拖动中的虚线预览框（只是引导，真正贴上去是抬笔时）。</summary>
    private void ShowTapePreview(PageView page, Point a, Point b)
    {
        _tapeLast = b;

        if (page.TapeLayer is not { } layer) return;

        if (_tapePreview is null)
        {
            _tapePreview = new Rectangle
            {
                Stroke = new SolidColorBrush(Color.FromArgb(0xC0, 0x6E, 0x68, 0xC0)),
                StrokeThickness = 1.6,
                StrokeDashArray = [4, 3],
                RadiusX = 2.5,
                RadiusY = 2.5,
                Fill = new SolidColorBrush(Color.FromArgb(0x22, 0x8C, 0x86, 0xC8)),
                IsHitTestVisible = false
            };
        }

        if (!layer.Children.Contains(_tapePreview)) layer.Children.Add(_tapePreview);

        _tapePreview.Width = Math.Max(1, Math.Abs(a.X - b.X));
        _tapePreview.Height = Math.Max(1, Math.Abs(a.Y - b.Y));
        Canvas.SetLeft(_tapePreview, Math.Min(a.X, b.X));
        Canvas.SetTop(_tapePreview, Math.Min(a.Y, b.Y));
        _tapePreview.Visibility = Visibility.Visible;
    }

    private void HideTapePreview()
    {
        if (_tapePreview is null) return;

        foreach (var session in _sessions)
            foreach (var page in session.Pages)
                page.TapeLayer?.Children.Remove(_tapePreview);

        _tapePreview = null;
    }

    /// <summary>掀开 / 盖回一段胶带（底下的笔迹一笔都不动）。</summary>
    private void ToggleTape(PageView page, TapeObject tape)
    {
        var before = tape.Clone();

        if (!tape.Revealed)
        {
            // 掀开：把胶带那几笔删掉，底下的字原样露出来
            var removed = FindTapeStrokes(page, tape);
            if (page.Container is { } box) RemoveStrokes(box, removed);
            tape.Revealed = true;

            RecordTapeStep(page, removed, [], tape, before);
            InkProbe.Log($"TAPE peel page={page.Index + 1} w={tape.W:0} strokes={removed.Count}");
        }
        else
        {
            // 盖回：照几何重新铺一遍
            var added = AddTapeStrokes(page, tape);
            tape.Revealed = false;

            RecordTapeStep(page, [], added, tape, before);
            InkProbe.Log($"TAPE cover page={page.Index + 1} w={tape.W:0} strokes={added.Count}");
        }

        RenderTapes(page);
        _active?.Dirty.Add(page.Index);
        ScheduleSave();
    }

    private void RecordTapeStep(PageView page, List<InkStroke> removed, List<InkStroke> added,
        TapeObject tape, TapeObject before)
    {
        if (_suppressUndo || _active is null) return;

        Record(new UndoStep
        {
            Page = page.Index,
            LayerId = ActiveLayerId(page),
            Removed = removed,
            Added = added,
            TapeChanges = [new TapeChange(tape, before, tape.Clone())]
        });
    }

    /// <summary>切工具 / 开新文档时把拖了一半的胶带收掉。</summary>
    private void CancelTapeDraw()
    {
        if (!_tapeDrawing) return;
        _tapeDrawing = false;
        _tapePage = null;
        HideTapePreview();
    }

    // ==================== 截图用演示 ====================

    /// <summary>
    /// 截图用（<c>--tape-demo</c>）：临时笔记上写几行「字」，贴两段胶带 ——
    /// 一段盖着（字看不见），一段掀开（露出字 + 一圈虚线）。
    /// 停在屏幕上，配合 tools/tape_screen_shot.py 抓图核对样子。
    /// </summary>
    public async Task TapeDemoForTestAsync()
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "胶带演示", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await Task.Delay(700);
            if (_active is not { } session || session.Pages.Count == 0) return;

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box) return;
            box.Clear();
            page.Tapes.Clear();

            _tool = ToolKind.Ballpoint;
            ToolBallpoint.IsChecked = true;
            AppSettings.SetBeautify(false, "");   // 别把演示用的手写换成印刷体

            var attr = CurrentInkAttributes();
            attr.Size = new Windows.Foundation.Size(6, 6);
            attr.PenTip = PenTipShape.Circle;
            attr.PenTipTransform = System.Numerics.Matrix3x2.Identity;
            attr.IgnorePressure = true;
            attr.Color = Color.FromArgb(255, 0x1E, 0x1B, 0x17);

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attr);

            void Line(double y, double x0, double x1)
            {
                var pts = new List<InkPoint>();
                for (var i = 0; i <= 120; i++)
                {
                    var t = i / 120.0;
                    var x = x0 + (x1 - x0) * t;
                    var yy = y + Math.Sin(t * 34) * 8 + Math.Sin(t * 7) * 3;
                    pts.Add(new InkPoint(new Point(x, yy), 0.7f));
                }

                box.AddStrokes([builder.CreateStrokeFromInkPoints(pts,
                    System.Numerics.Matrix3x2.Identity)]);
            }

            for (var i = 0; i < 4; i++) Line(150 + i * 34, 90, 520);
            for (var i = 0; i < 4; i++) Line(320 + i * 34, 90, 520);

            // 下半部分盖着（字被遮住），上半部分已经掀开（露出字 + 虚线轮廓）
            var coveredTape = new TapeObject { X = 70, Y = 300, W = 470, H = 120 };
            page.Tapes.Add(coveredTape);
            AddTapeStrokes(page, coveredTape);

            var openedTape = new TapeObject { X = 70, Y = 130, W = 470, H = 110, Revealed = true };
            page.Tapes.Add(openedTape);

            _tool = ToolKind.Tape;
            ToolTape.IsChecked = true;
            RenderTapes(page);
            await Task.Delay(200);

            InkProbe.Log($"TAPE-DEMO ready tapes={page.Tapes.Count} "
                         + $"strokes={box.GetStrokes().Count}");
            Title = "PROBE TAPE-DEMO";
        }
        catch (Exception ex)
        {
            InkProbe.Log("TAPE-DEMO fail " + ex.GetType().Name + " " + ex.Message);
        }
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 自检（<c>--tape-probe</c>）：造一本临时笔记，写两笔、拖一段胶带盖上去，
    /// 再点一下掀开，最后落盘读回来核对。只跑临时库。
    /// </summary>
    public async Task TapeProbeForTestAsync()
    {
        var results = new List<string>();

        void Check(string label, bool ok, string detail)
        {
            results.Add($"{label}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"TAPE-PROBE {(ok ? "OK  " : "FAIL")} {label} [{detail}]");
        }

        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "胶带自检", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(700);

            if (_active is not { } session || session.Pages.Count == 0)
            {
                InkProbe.Log("TAPE-PROBE FAIL 没有可用的页面");
                return;
            }

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box) return;

            var builder = new InkStrokeBuilder();
            var attr = CurrentInkAttributes();
            attr.Size = new Windows.Foundation.Size(6, 6);
            attr.PenTip = PenTipShape.Circle;
            attr.PenTipTransform = System.Numerics.Matrix3x2.Identity;
            builder.SetDefaultDrawingAttributes(attr);

            List<InkPoint> Points(double x0, double y0, double x1, double y1)
            {
                var pts = new List<InkPoint>(24);
                for (var i = 0; i <= 20; i++)
                    pts.Add(new InkPoint(
                        new Point(x0 + (x1 - x0) * i / 20.0, y0 + (y1 - y0) * i / 20.0), 0.6f));
                return pts;
            }

            box.AddStrokes([
                builder.CreateStrokeFromInkPoints(Points(90, 150, 330, 150),
                    System.Numerics.Matrix3x2.Identity),
                builder.CreateStrokeFromInkPoints(Points(210, 90, 210, 260),
                    System.Numerics.Matrix3x2.Identity)
            ]);

            var before = box.GetStrokes().Count;

            // 诊断：矩形笔尖的 Size 到底哪个分量是「沿笔方向」，哪个是「横跨」。
            // 现场（0.9.29 截图）：Size=(H,H) 的色带左右各多出半个 H —— 说明沿笔方向
            // 也吃了 H。理想是一条 x=100..500、高 120 的带子。
            foreach (var (label, size) in new (string, Windows.Foundation.Size)[]
                     {
                         ("H,H", new Windows.Foundation.Size(120, 120)),
                         ("H,1", new Windows.Foundation.Size(120, 1)),
                         ("1,H", new Windows.Foundation.Size(1, 120))
                     })
            {
                var probeBuilder = new InkStrokeBuilder();
                probeBuilder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = TapeFill,
                    Size = size,
                    PenTip = PenTipShape.Rectangle,
                    FitToCurve = false,
                    IgnorePressure = true,
                    IgnoreTilt = true
                });

                var probePts = new List<InkPoint>(25);
                for (var i = 0; i <= 24; i++)
                    probePts.Add(new InkPoint(new Point(100 + 400 * i / 24.0, 300), 0.5f));

                var probeStroke = probeBuilder.CreateStrokeFromInkPoints(probePts,
                    System.Numerics.Matrix3x2.Identity);
                var rr = probeStroke.BoundingRect;
                InkProbe.Log($"TAPE-TIP {label} x={rr.X:0.0} y={rr.Y:0.0} "
                             + $"w={rr.Width:0.0} h={rr.Height:0.0}");
            }

            _tool = ToolKind.Tape;
            ToolTape.IsChecked = true;
            await Task.Delay(150);

            Point V(double x, double y) => ToViewPoint(page, new Point(x, y));

            TapePointerDown(V(70, 120), 900);
            for (var i = 1; i <= 10; i++)
                TapePointerMove(V(70 + i * 27, 120 + i * 12));
            TapePointerUp();
            await Task.Delay(120);

            var tape = page.Tapes.LastOrDefault();
            var bandStrokes = box.GetStrokes().Count - before;

            Check("拖出一段胶带", page.Tapes.Count == 1 && tape is not null
                  && tape.W > 200 && tape.H > 100,
                  $"count={page.Tapes.Count} w={tape?.W:0} h={tape?.H:0}");
            Check("胶带是盖在上面的一层笔迹", bandStrokes == 4, $"newStrokes={bandStrokes}");
            Check("盖住时底下的墨迹一笔没动", box.GetStrokes().Count == before + 4,
                  $"total={box.GetStrokes().Count} before={before}");

            // 再点一下同一段胶带 = 掀开
            TapePointerDown(V(150, 160), 901);
            TapePointerUp();
            await Task.Delay(120);
            var afterPeel = box.GetStrokes().Count;
            Check("再点一下掀开（胶带收走、露出字）",
                  page.Tapes.Count == 1 && page.Tapes[0].Revealed && afterPeel == before,
                  $"count={page.Tapes.Count} revealed={page.Tapes.FirstOrDefault()?.Revealed} "
                  + $"strokes={afterPeel}");

            // 撤销这一步 → 回到盖住
            Undo();
            await Task.Delay(150);
            Check("撤销回到盖住",
                  page.Tapes.Count == 1 && !page.Tapes[0].Revealed
                  && box.GetStrokes().Count == before + 4,
                  $"revealed={page.Tapes.FirstOrDefault()?.Revealed} strokes={box.GetStrokes().Count}");

            // 连点两次：先掀开、再盖回（几何还在，照几何重铺）
            TapePointerDown(V(150, 160), 902);
            TapePointerUp();
            await Task.Delay(100);
            var midRevealed = page.Tapes.FirstOrDefault()?.Revealed;

            TapePointerDown(V(150, 160), 903);
            TapePointerUp();
            await Task.Delay(100);
            Check("掀开后再点能盖回",
                  page.Tapes.Count == 1 && midRevealed == true
                  && !page.Tapes[0].Revealed && box.GetStrokes().Count == before + 4,
                  $"mid={midRevealed} revealed={page.Tapes.FirstOrDefault()?.Revealed} "
                  + $"strokes={box.GetStrokes().Count}");

            // 落盘 → 读回来
            await SaveActiveAsync();
            var file = NoteStore.Load(entry.Id);
            var reloaded = file?.Tapes.FirstOrDefault() ?? [];
            Check("落盘读回胶带几何", reloaded.Count == 1 && reloaded[0].W > 200,
                  $"count={reloaded.Count} w={(reloaded.Count > 0 ? reloaded[0].W : 0):0}");
            Check("没有胶带时是空表", TapeStore.Serialize([]).Length == 0,
                  $"json={TapeStore.Serialize([]).Length}");
        }
        catch (Exception ex)
        {
            Check("异常", false, ex.GetType().Name + " " + ex.Message);
        }

        var allOk = !results.Any(r => r.EndsWith("FAIL", StringComparison.Ordinal));
        InkProbe.Log($"TAPE-PROBE {(allOk ? "ALL PASS" : "HAS FAIL")} | {string.Join(" | ", results)}");
        Title = "PROBE " + (allOk ? "TAPE OK" : "TAPE FAIL");
    }
}
