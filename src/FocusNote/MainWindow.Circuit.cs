using System.Numerics;
using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;

namespace FocusNote;

/// <summary>
/// 电路图（初中物理）：工具栏面板里点一个元件，在纸上拖一下就落一个标准符号；
/// 导线自动走横平竖直，起止端靠近已有接线端时会吸附过去。
///
/// <para><b>为什么画出来的是笔迹：</b>符号和导线都用 InkStrokeBuilder 生成全新的 InkStroke，
/// 提交进当前活动墨迹层。这样保存（ISF 写进 .fnote）、导出 PDF、撤销（Ctrl+Z）
/// 全部走项目里现成的管线，不需要另建一套对象模型。</para>
///
/// <para><b>为什么接线端只在本次会话里记：</b>吸附点是为「画的时候对齐」服务的，
/// 画完之后纸面上留下的就是实打实的墨迹。重开笔记不用编辑，也就不需要这些点。
/// 按页号分开存，切页后不会吸附到别页的点上。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>面板上可选的元件。None 表示只开着面板、还没选东西。</summary>
    private enum CircuitKind
    {
        None, Wire, Battery, Switch, Bulb, Resistor, Rheostat,
        Ammeter, Voltmeter, Junction, Sensitive
    }

    private bool _circuitOpen;
    private CircuitKind _circuitKind;

    private PageView? _circuitPage;
    private bool _circuitDrawing;
    private uint _circuitPointerId;

    /// <summary>拖动起止点，页面坐标（已做过吸附）。预览和提交都用它，保证所见即所得。</summary>
    private Point _circuitStartPage;
    private Point _circuitCurPage;

    /// <summary>每页自己的接线端列表。只在本会话里有效，切页互不干扰。</summary>
    private readonly Dictionary<int, List<Point>> _circuitEndsByPage = [];

    /// <summary>上一次画电路时打开的笔记本。换本就清掉旧端点，免得吸到新本的页上。</summary>
    private EditorSession? _circuitSession;

    /// <summary>按钮里的符号只生成一次。它用的是纸上同一套几何，改这里就等于改纸上的符号。</summary>
    private bool _circuitIconsBuilt;

    /// <summary>预览用的折线，复用固定元素，不每帧新建。</summary>
    private readonly List<Polyline> _circuitPrevLines = [];

    // ---- 面板标题栏拖动 ----
    private bool _circuitDragging;
    private uint _circuitDragPointer;
    private double _circuitDragX;
    private double _circuitDragY;

    private const double CircuitSnapRadius = 14;   // 吸附半径（页面 DIP）
    private const int CircuitMaxEndsPerPage = 120; // 接线端上限，防止复杂图纸无限增长

    // ==================== 面板开关 ====================

    private void Circuit_Click(object sender, RoutedEventArgs e)
    {
        if (_circuitOpen) CloseCircuitPanel();
        else OpenCircuitPanel();
    }

    private void CircuitClose_Click(object sender, RoutedEventArgs e) => CloseCircuitPanel();

    private void OpenCircuitPanel()
    {
        // 换了笔记本就清掉上一本的接线端：页号会重用，留着会吸错位置
        if (!ReferenceEquals(_circuitSession, _active))
        {
            _circuitEndsByPage.Clear();
            _circuitSession = _active;
        }

        _circuitOpen = true;
        ShowOverlayPopup(CircuitPanel);
        if (!_circuitIconsBuilt)
        {
            BuildCircuitButtonIcons();
            _circuitIconsBuilt = true;
        }
        InkProbe.Log("CIRCUIT panel opened");

        // 默认选导线：面板一开就能直接拖线，少一次点击。
        SelectCircuitKind(CircuitKind.Wire);
        SyncCanvasInput();   // 摘掉墨迹输入，笔在纸上变成普通指针
    }

    private void CloseCircuitPanel()
    {
        if (!_circuitOpen && CircuitPanel.Visibility != Visibility.Visible) return;
        _circuitOpen = false;
        HideOverlayPopup(CircuitPanel);
        ResetCircuitPreview();
        SelectCircuitKind(CircuitKind.None);
        SyncCanvasInput();
        InkProbe.Log("CIRCUIT panel closed");
    }

    private void CircuitPart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (!Enum.TryParse(tag, out CircuitKind kind)) return;
        SelectCircuitKind(kind);

        if (kind == CircuitKind.Junction)
            InkProbe.Log("CIRCUIT selected Junction (点一下就放)");
    }

    private void SelectCircuitKind(CircuitKind kind)
    {
        _circuitKind = kind;
        ResetCircuitPreview();

        // 选中项染主色，其余恢复底色。靠 Tag 认按钮，不在 XAML 里逐个起名。
        foreach (var btn in DescendantButtons(CircuitPanel))
        {
            if (btn.Tag is not string tag || !Enum.TryParse(tag, out CircuitKind k)) continue;
            var on = k == kind;
            var ink = on
                ? (Brush)new SolidColorBrush(Microsoft.UI.Colors.White)
                : (Brush)Res("TextPrimary");
            btn.Background = (Brush)Res(on ? "Accent" : "HoverBg");
            btn.Foreground = ink;

            // 符号是 Polyline，不继承按钮的 Foreground，得单独刷一遍
            foreach (var shape in DescendantPolylines(btn.Content as DependencyObject))
                shape.Stroke = ink;
        }
    }

    private static IEnumerable<Polyline> DescendantPolylines(DependencyObject? root)
    {
        if (root is null) yield break;
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Polyline pl) yield return pl;
            foreach (var deeper in DescendantPolylines(child)) yield return deeper;
        }
    }

    private static IEnumerable<Button> DescendantButtons(DependencyObject root)
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b) yield return b;
            foreach (var deeper in DescendantButtons(child)) yield return deeper;
        }
    }

    /// <summary>按纸上同一套几何生成按钮符号，保证面板里看到的和画出来的一模一样。</summary>
    private void BuildCircuitButtonIcons()
    {
        foreach (var btn in DescendantButtons(CircuitPanel))
        {
            if (btn.Tag is not string tag || !Enum.TryParse(tag, out CircuitKind kind)) continue;
            btn.Content = MakeCircuitIcon(kind);
        }
    }

    private UIElement MakeCircuitIcon(CircuitKind kind)
    {
        // 起止点拉开一点，让符号两侧留出导线，按钮里才是课本上那个完整的样子
        var geos = BuildCircuitGeometry(kind, new Point(0, 0), new Point(70, 0));

        var minX = double.MaxValue; var minY = double.MaxValue;
        var maxX = double.MinValue; var maxY = double.MinValue;
        foreach (var geo in geos)
            foreach (var p in geo)
            {
                minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
            }
        if (minX > maxX) { minX = minY = 0; maxX = 70; maxY = 20; }

        var w = Math.Max(1, maxX - minX);
        var h = Math.Max(1, maxY - minY);
        var scale = Math.Min(84.0 / w, 20.0 / h);
        scale = Math.Min(scale, 2.2);

        var box = new Canvas
        {
            Width = 84,
            Height = 20,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var brush = (Brush)Res("TextPrimary");
        foreach (var geo in geos)
        {
            var pts = new PointCollection();
            foreach (var p in geo)
                pts.Add(new Point((p.X - minX) * scale + (84 - w * scale) / 2,
                                  (p.Y - minY) * scale + (20 - h * scale) / 2));
            box.Children.Add(new Polyline
            {
                Stroke = brush,
                StrokeThickness = 1.6,
                Points = pts,
                IsHitTestVisible = false
            });
        }
        return box;
    }

    // ---- 面板拖动（照抄计算器的标题栏方案） ----

    private void CircuitHeader_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsWithinButton(e.OriginalSource as DependencyObject)) return;
        try { CircuitPanel.CapturePointer(e.Pointer); } catch { }
        _circuitDragging = true;
        _circuitDragPointer = e.Pointer.PointerId;
        var p = e.GetCurrentPoint(CircuitPanel).Position;
        _circuitDragX = p.X;
        _circuitDragY = p.Y;
    }

    private void CircuitPanel_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (!_circuitDragging || e.Pointer.PointerId != _circuitDragPointer) return;
        var p = e.GetCurrentPoint(CircuitPanel).Position;
        CircuitOffset.X += p.X - _circuitDragX;
        CircuitOffset.Y += p.Y - _circuitDragY;
        SyncOverlayPopup(CircuitPanel);   // 面板在 Popup 里，拖动 = 挪弹窗位置
    }

    private void CircuitPanel_Released(object sender, PointerRoutedEventArgs e)
    {
        if (!_circuitDragging || e.Pointer.PointerId != _circuitDragPointer) return;
        _circuitDragging = false;
        try { CircuitPanel.ReleasePointerCapture(e.Pointer); } catch { }
    }

    // ==================== 画布交互：按下 → 拖动 → 抬起 ====================

    /// <summary>按下：命中纸面才接管，否则交回默认逻辑（平移等）。</summary>
    private bool CircuitPointerDown(Point view, uint pointerId)
    {
        if (!_circuitOpen || _circuitKind == CircuitKind.None) return false;
        if (_active is not { } session) return false;

        PageView? page = null;
        foreach (var p in session.Pages)
            if (PosInFrame(p, view)) { page = p; break; }
        if (page is null) return false;

        var ends = EndsOf(page.Index);
        _circuitPage = page;
        _circuitStartPage = SnapToEnd(ToPagePoint(page, view), ends);
        _circuitCurPage = _circuitStartPage;
        _circuitDrawing = true;
        _circuitPointerId = pointerId;

        UpdateCircuitPreview();
        return true;
    }

    private void CircuitPointerMove(Point view)
    {
        if (!_circuitDrawing || _circuitPage is not { } page) return;
        _circuitCurPage = SnapToEnd(ToPagePoint(page, view), EndsOf(page.Index));
        UpdateCircuitPreview();
    }

    private void CircuitPointerUp()
    {
        if (!_circuitDrawing || _circuitPage is null) return;
        _circuitDrawing = false;
        CommitCircuit();
        ResetCircuitPreview();
    }

    /// <summary>换工具、切页、关面板时收掉预览，别留一根假线在屏幕上。</summary>
    private void ResetCircuitPreview()
    {
        _circuitDrawing = false;
        _circuitPage = null;
        CircuitPreview.Visibility = Visibility.Collapsed;
        foreach (var line in _circuitPrevLines) line.Visibility = Visibility.Collapsed;
    }

    // ==================== 吸附 ====================

    private List<Point> EndsOf(int pageIndex)
    {
        if (!_circuitEndsByPage.TryGetValue(pageIndex, out var list))
        {
            list = [];
            _circuitEndsByPage[pageIndex] = list;
        }
        return list;
    }

    private static Point SnapToEnd(Point p, List<Point> ends)
    {
        var best = p;
        var bestD = CircuitSnapRadius;
        foreach (var e in ends)
        {
            var d = Dist(p, e);
            if (d < bestD) { bestD = d; best = e; }
        }
        return best;
    }

    // ==================== 几何：把元件变成一串串点 ====================

    /// <summary>一条笔画 = 一个点串；一个元件符号可能有好几笔（圆 + 叉）。均为页面坐标。</summary>
    private static List<List<Point>> BuildCircuitGeometry(CircuitKind kind, Point paIn, Point pbIn)
    {
        var result = new List<List<Point>>();

        // 节点是点一下就放的实心圆，不需要拖出长度
        if (kind == CircuitKind.Junction)
        {
            result.Add(CirclePts(paIn, 4.5, 20));
            result.Add(CirclePts(paIn, 2.2, 16));
            return result;
        }

        Axis(paIn, pbIn, out var pb, out var horiz);
        var len = Math.Abs(horiz ? pb.X - paIn.X : pb.Y - paIn.Y);
        if (len < 10) return result;

        // 导线：按主导方向先走一段，再拐到终点。这就是「一路走直」。
        if (kind == CircuitKind.Wire)
        {
            var corner = horiz ? new Point(pb.X, paIn.Y) : new Point(paIn.X, pb.Y);
            result.Add([paIn, corner, pbIn]);
            return result;
        }

        var ux = horiz ? Math.Sign(pb.X - paIn.X) : 0.0;
        var uy = horiz ? 0.0 : Math.Sign(pb.Y - paIn.Y);
        var nx = -uy;
        var ny = ux;
        var mx = (paIn.X + pb.X) / 2.0;
        var my = (paIn.Y + pb.Y) / 2.0;

        // along = 沿导线方向，across = 垂直导线方向
        Point P(double along, double across) =>
            new(mx + ux * along + nx * across, my + uy * along + ny * across);

        var mid = new Point(mx, my);
        double half;

        switch (kind)
        {
            case CircuitKind.Battery:
                half = 5;
                result.Add([P(-4, -11), P(-4, 11)]);   // 长线 = 正极
                result.Add([P(4, -6), P(4, 6)]);       // 短线 = 负极
                break;

            case CircuitKind.Switch:
                half = 13;
                result.Add(CirclePts(P(-12, 0), 2, 12));
                result.Add(CirclePts(P(12, 0), 2, 12));
                result.Add([P(-12, 0), P(10, -9)]);    // 抬起的闸刀
                break;

            case CircuitKind.Bulb:
                half = 12;
                result.Add(CirclePts(mid, 12, 24));
                result.Add([P(-7, -7), P(7, 7)]);
                result.Add([P(7, -7), P(-7, 7)]);
                break;

            case CircuitKind.Resistor:
                half = 15;
                result.Add([P(-15, -7), P(15, -7), P(15, 7), P(-15, 7), P(-15, -7)]);
                break;

            case CircuitKind.Sensitive:
                half = 15;
                result.Add([P(-15, -7), P(15, -7), P(15, 7), P(-15, 7), P(-15, -7)]);
                // 两条光线打向电阻，末端是小箭头 —— 初中课本里的光敏电阻画法。
                // 和滑动变阻器区分开：滑变是「矩形上方的滑片 + 引出的第三根线」，
                // 敏感电阻是「矩形 + 两根斜着打进来的光线」，没有第三根接线。
                result.Add([P(-26, -22), P(-11, -7)]);
                result.Add([P(-13, -22), P(2, -7)]);
                result.Add([P(-11, -7), P(-17, -8)]);
                result.Add([P(-11, -7), P(-12, -13)]);
                result.Add([P(2, -7), P(-4, -8)]);
                result.Add([P(2, -7), P(1, -13)]);
                break;

            case CircuitKind.Rheostat:
                // 课本画法：矩形电阻 + 上方一个朝下的滑片箭头 + 从滑片引出的线。
                // 只接左端和滑片这两根：右端不接线（用户要的就是这个画法）。
                half = 15;
                result.Add([P(-15, -7), P(15, -7), P(15, 7), P(-15, 7), P(-15, -7)]);
                result.Add([P(-3.5, -13), P(0, -7), P(3.5, -13)]);   // 滑片箭头，尖朝电阻
                result.Add([P(0, -13), P(0, -19), P(30, -19)]);       // 滑片引线（第二端）
                break;

            case CircuitKind.Ammeter:
            case CircuitKind.Voltmeter:
                half = 12;
                result.Add(CirclePts(mid, 12, 24));
                // 圈里的字母永远正着写，不跟着导线转
                if (kind == CircuitKind.Ammeter)
                {
                    result.Add([new Point(mx - 5, my + 5), new Point(mx, my - 6),
                                new Point(mx + 5, my + 5)]);
                    result.Add([new Point(mx - 3.5, my + 1), new Point(mx + 3.5, my + 1)]);
                }
                else
                {
                    result.Add([new Point(mx - 5, my - 6), new Point(mx, my + 6),
                                new Point(mx + 5, my - 6)]);
                }
                break;

            default:
                return result;
        }

        // 符号两端补上导线，接到用户拖出来的首尾
        if (len / 2 > half + 1)
        {
            result.Add([paIn, P(-half, 0)]);
            // 滑动变阻器右端不接线（滑片引线才是第二个接线端）
            if (kind != CircuitKind.Rheostat)
                result.Add([P(half, 0), pb]);
        }
        return result;
    }

    /// <summary>把任意方向的一次拖动，规整成水平或垂直的一条轴线。</summary>
    private static void Axis(Point pa, Point pb, out Point aligned, out bool horizontal)
    {
        horizontal = Math.Abs(pb.X - pa.X) >= Math.Abs(pb.Y - pa.Y);
        aligned = horizontal ? new Point(pb.X, pa.Y) : new Point(pa.X, pb.Y);
    }

    private static List<Point> CirclePts(Point center, double r, int segments)
    {
        var pts = new List<Point>(segments + 1);
        for (var i = 0; i <= segments; i++)
        {
            var t = 2 * Math.PI * i / segments;
            pts.Add(new Point(center.X + r * Math.Cos(t), center.Y + r * Math.Sin(t)));
        }
        return pts;
    }

    /// <summary>落笔后要登记成接线端的位置。滑动变阻器只登记左端 + 上方滑片引线末端。</summary>
    private static List<Point> CircuitTerminals(CircuitKind kind, Point pa, Point pbIn)
    {
        var ends = new List<Point>();
        if (kind == CircuitKind.Junction) { ends.Add(pa); return ends; }

        Axis(pa, pbIn, out var pb, out var horiz);
        ends.Add(pa);                                   // 左端（拖动起点）
        if (kind != CircuitKind.Rheostat) ends.Add(pb); // 滑变右端不接线，不登记

        if (kind == CircuitKind.Rheostat)
        {
            // 滑片引线末端：和 BuildCircuitGeometry 里的 P(30, -19) 用同一套局部坐标，
            // 保证登记的吸附点就是画面上那根线的端头。
            var ux = horiz ? Math.Sign(pb.X - pa.X) : 0.0;
            var uy = horiz ? 0.0 : Math.Sign(pb.Y - pa.Y);
            var nx = -uy;
            var ny = ux;
            var mx = (pa.X + pb.X) / 2.0;
            var my = (pa.Y + pb.Y) / 2.0;
            ends.Add(new Point(mx + ux * 30 - nx * 19, my + uy * 30 - ny * 19));
        }
        return ends;
    }

    // ==================== 预览 ====================

    private void UpdateCircuitPreview()
    {
        if (_circuitPage is not { } page) return;
        var geos = BuildCircuitGeometry(_circuitKind, _circuitStartPage, _circuitCurPage);

        CircuitPreview.Visibility = Visibility.Visible;

        // ⚠️ 一次拖动只算一次坐标变换。以前在逐点上调 ToViewPoint，
        // 每个点都去遍历可视化树，画个灯泡就能明显卡手（0.9.55 的书写延迟同款坑）。
        var toView = page.Frame.TransformToVisual(Viewport);

        while (_circuitPrevLines.Count < geos.Count)
        {
            var line = new Polyline
            {
                Stroke = (Brush)Res("Accent"),
                StrokeThickness = Math.Max(1.5, 2 * (_zoom > 0 ? _zoom : 1)),
                IsHitTestVisible = false
            };
            _circuitPrevLines.Add(line);
            CircuitPreview.Children.Add(line);
        }

        for (var i = 0; i < _circuitPrevLines.Count; i++)
        {
            var line = _circuitPrevLines[i];
            if (i >= geos.Count) { line.Visibility = Visibility.Collapsed; continue; }
            line.Visibility = Visibility.Visible;
            var pts = new PointCollection();
            foreach (var p in geos[i]) pts.Add(toView.TransformPoint(p));
            line.Points = pts;
        }
    }

    // ==================== 提交成真笔迹 ====================

    private void CommitCircuit()
    {
        if (_circuitPage is not { } page) return;

        var geos = BuildCircuitGeometry(_circuitKind, _circuitStartPage, _circuitCurPage);
        if (geos.Count == 0) return;
        if (page.Ink is null || page.Container is not { } container) return;

        // 电路图用固定的细黑线（深色主题下自动变暖白），不跟当前笔的粗细/荧光走
        var attr = new InkDrawingAttributes
        {
            Color = PenColorForTheme,
            Size = new Size(2.2, 2.2),
            IgnorePressure = true,
            PenTip = PenTipShape.Circle,
            FitToCurve = false,
            DrawAsHighlighter = false
        };

        try
        {
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attr);
            var strokes = new List<InkStroke>();

            foreach (var geo in geos)
            {
                // CreateStrokeFromInkPoints 自带曲线拟合，角点喂进去会被拟成圆弧。
                // 按 1.5 DIP 加密之后直角才立得住（图形工具踩过这个坑）。
                var pts = Densify(geo, 1.5)
                    .Select(p => new InkPoint(p, 0.5f)).ToList();
                if (pts.Count < 2) continue;
                strokes.Add(builder.CreateStrokeFromInkPoints(pts, Matrix3x2.Identity));
            }
            if (strokes.Count == 0) return;

            foreach (var s in strokes) container.AddStroke(s);

            _active?.Dirty.Add(page.Index);
            if (!_suppressUndo)
                Record(new UndoStep
                {
                    Page = page.Index,
                    LayerId = ActiveLayerId(page),
                    Added = strokes
                });
            ScheduleSave();

            // 登记接线端：下次从这里起笔就能吸上（滑变有第三个滑片端）
            var terminals = CircuitTerminals(_circuitKind, _circuitStartPage, _circuitCurPage);
            var ends = EndsOf(page.Index);
            foreach (var t in terminals)
            {
                if (ends.Count >= CircuitMaxEndsPerPage) break;
                if (ends.Any(e => Dist(e, t) < 0.01)) continue;
                ends.Add(t);
            }

            InkProbe.Log($"CIRCUIT committed kind={_circuitKind} strokes={strokes.Count}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"CIRCUIT commit failed: {ex.GetType().Name}");
        }
    }
}
