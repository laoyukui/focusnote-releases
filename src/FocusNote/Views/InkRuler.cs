using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>尺子上被按住的是哪儿。</summary>
public enum RulerHit
{
    None,
    /// <summary>尺身：按住可以平移尺子。</summary>
    Body,
    /// <summary>左端手柄：按住绕右端旋转。</summary>
    HandleA,
    /// <summary>右端手柄：按住绕左端旋转。</summary>
    HandleB
}

internal enum RulerMode
{
    None,
    Move,
    Rotate
}

/// <summary>
/// 屏幕直尺：浮在纸面之上的一把半透明尺子，用来把笔画拉直。
///
/// 位置和角度都用**视口坐标**，不跟随页面缩放——它模拟的是放在桌上的一把真尺子，
/// 纸在底下滚、改变缩放，尺子都待在原地，刻度也始终是真实的毫米。
///
/// 拖动：手指按住尺身移动，按住两端的大手柄可以绕另一端旋转。
/// 笔仍然归墨迹层（InkPresenter 优先于 XAML 命中），所以笔不会被尺子挡住，
/// 也不会误把尺子拖走。
///
/// **尺子自己不接指针事件**：整块盖在纸面上的控件一旦吃掉触摸，Viewport 就收不到
/// 第二根手指，双指捏合缩放会直接失效。命中判定和拖拽都交给主窗口的视口手势
/// （<see cref="HitTest"/> + BeginMove/MoveTo/BeginRotate/RotateTo），
/// 第二根手指一落就切捏合——尺身挡着也能缩放。
/// </summary>
internal sealed class InkRuler : Canvas
{
    /// <summary>尺身长度（DIP）。约合 206mm，比 A4 纸的宽还长一截。</summary>
    public const double RulerLength = 780;

    /// <summary>尺身厚度（DIP）。</summary>
    public const double RulerThick = 84;

    /// <summary>两端旋转手柄的直径，满足触摸目标下限。</summary>
    private const double HandleSize = 44;

    /// <summary>1 毫米合多少 DIP（96 DPI 下）。</summary>
    private const double Mm = 96.0 / 25.4;

    /// <summary>笔尖离尺边多近就吸附（视口 DIP）。</summary>
    public const double SnapTolerance = 24;

    /// <summary>正中角度盘的直径。</summary>
    private const double DiscSize = 64;

    private readonly Border _body;
    private readonly Canvas _ticks;
    private readonly Canvas _disc;
    private readonly RotateTransform _pointerRot = new();
    private Line? _discPointer;
    private readonly TextBlock _angleText;
    private readonly Border _handleA;
    private readonly Border _handleB;

    /// <summary>位置和角度全靠它。复用同一个对象：拖尺、双指旋转每帧都要改，
    /// 每次 new 一个 CompositeTransform 会让动画有可感的顿挫。</summary>
    private readonly CompositeTransform _xform = new();

    /// <summary>指针坐标的参照系（放尺子的那层，也就是 Viewport）。</summary>
    private UIElement? _host;

    /// <summary>当前正在做什么。手势由主窗口统一驱动，见 <see cref="HitTest"/>。</summary>
    private RulerMode _mode;

    /// <summary>拖动开始时的指针位置与尺心位置，用来算位移。</summary>
    private Point _grabOrigin;
    private Point _grabCenter;

    /// <summary>旋转时不动的那一端（视口坐标）。</summary>
    private Point _pivot;

    public InkRuler()
    {
        Width = RulerLength + HandleSize * 2;
        Height = RulerThick + HandleSize * 2;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Background = null;

        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _xform;

        _body = new Border
        {
            Width = RulerLength,
            Height = RulerThick,
            CornerRadius = new CornerRadius(4),
            // 半透明的浅灰塑料片（照着用户给的参考录屏调）：
            // 太实会挡住底下的字，太淡又分不清尺边在哪
            Background = new SolidColorBrush(Color.FromArgb(0xC4, 0xE9, 0xEB, 0xEF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x9A, 0x93, 0x99, 0xA6)),
            BorderThickness = new Thickness(1)
        };
        SetLeft(_body, HandleSize);
        SetTop(_body, HandleSize);
        Children.Add(_body);

        _ticks = new Canvas
        {
            Width = RulerLength,
            Height = RulerThick,
            IsHitTestVisible = false
        };
        SetLeft(_ticks, HandleSize);
        SetTop(_ticks, HandleSize);
        Children.Add(_ticks);
        BuildTicks();

        // 正中一块角度盘：一圈虚线 + 短刻度 + 红指针，角度数字写在中间
        _disc = new Canvas
        {
            Width = DiscSize,
            Height = DiscSize,
            IsHitTestVisible = false
        };
        SetLeft(_disc, HandleSize + RulerLength / 2 - DiscSize / 2);
        SetTop(_disc, HandleSize + RulerThick / 2 - DiscSize / 2);
        Children.Add(_disc);
        BuildAngleDisc();

        // 中间显示当前角度：用户要的是旋转角度，不是刻度数字
        _angleText = new TextBlock
        {
            Width = RulerLength,
            TextAlignment = TextAlignment.Center,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x4A, 0x50, 0x5C)),
            IsHitTestVisible = false
        };
        SetLeft(_angleText, HandleSize);
        Children.Add(_angleText);

        _handleA = MakeHandle();
        _handleB = MakeHandle();
        Children.Add(_handleA);
        Children.Add(_handleB);

        Loaded += (_, _) =>
        {
            _host = Parent as UIElement;
            UpdateVisual();
        };
    }

    /// <summary>尺心（视口坐标）。</summary>
    public Point Center { get; private set; } = new(420, 260);

    /// <summary>尺身方向（弧度），0 = 水平。</summary>
    public double Angle { get; private set; }

    /// <summary>正在被手指拖动或旋转——这时候 Viewport 的滚动手势要让位。</summary>
    public bool IsManipulating => _mode != RulerMode.None;

    /// <summary>位置或角度变化（主窗口据此判断是否需要重画吸附提示）。</summary>
    public event EventHandler? Changed;

    /// <summary>尺子顶边所在直线的两端（视口坐标）。这是书写引导边。</summary>
    public (Point A, Point B) TopEdge
    {
        get
        {
            var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
            var n = new Point(Math.Sin(Angle), -Math.Cos(Angle));   // 指向尺子上侧（屏幕上方）
            var mid = new Point(
                Center.X + n.X * RulerThick / 2,
                Center.Y + n.Y * RulerThick / 2);

            return (new Point(mid.X - d.X * RulerLength / 2, mid.Y - d.Y * RulerLength / 2),
                    new Point(mid.X + d.X * RulerLength / 2, mid.Y + d.Y * RulerLength / 2));
        }
    }

    /// <summary>
    /// 笔尖离尺边够近就返回投影点。
    ///
    /// 上下两条边都算：用户可能贴着尺子上沿画，也可能把尺子压在线下方贴着下沿画，
    /// 只认一条边会让一半的用法失效。
    /// </summary>
    public bool TrySnap(Point p, out Point snapped) => TrySnap(p, out snapped, out _);

    /// <summary>
    /// 同上，并告诉调用方命中的是**哪一条边**（true = 上沿）。
    ///
    /// 首尾必须投到同一条边所在的直线上：落笔在上沿、抬笔时手划到下沿，
    /// 若各投各的边，就会得到一条斜穿尺子的线——比不吸附还难看。
    /// </summary>
    public bool TrySnap(Point p, out Point snapped, out bool top)
    {
        snapped = p;
        top = true;

        var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var n = new Point(Math.Sin(Angle), -Math.Cos(Angle));

        var half = RulerThick / 2;
        var best = double.MaxValue;
        var hit = false;

        // side = +1 顶边，-1 底边
        foreach (var side in new[] { 1.0, -1.0 })
        {
            var mid = new Point(Center.X + n.X * half * side, Center.Y + n.Y * half * side);

            var vx = p.X - mid.X;
            var vy = p.Y - mid.Y;

            var along = vx * d.X + vy * d.Y;       // 沿尺身方向、相对**边中点**的偏移
            var away = Math.Abs(vx * n.X + vy * n.Y);  // 离这条边的垂直距离

            if (away > SnapTolerance) continue;

            // along 是从边中点量起的，有效范围只有 ±RulerLength/2。
            // 早先误写成 [-SnapTolerance, RulerLength + SnapTolerance]，结果是
            // 尺子中心左边超过 24 DIP 的地方全都判成"不在尺子上"——
            // 用户贴左半截尺边画的线一条都拉不直（2026-10-20 实测定位）。
            if (Math.Abs(along) > RulerLength / 2 + SnapTolerance) continue;

            if (away >= best) continue;
            best = away;
            snapped = new Point(mid.X + d.X * along, mid.Y + d.Y * along);
            top = side > 0;
            hit = true;
        }

        return hit;
    }

    /// <summary>
    /// 把点投影到最近的那条尺边所在**直线**上（不限尺子长度）。
    ///
    /// 和 <see cref="TrySnap"/> 的分工：TrySnap 判断"这一笔算不算贴着尺子写"，
    /// 带吸附距离和长度范围；这里不管多远都投，笔画出尺子范围了线也还是直的。
    /// </summary>
    public Point ProjectOntoEdge(Point p, out bool top)
    {
        var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var n = new Point(Math.Sin(Angle), -Math.Cos(Angle));   // 指向尺子上侧

        var vx = p.X - Center.X;
        var vy = p.Y - Center.Y;

        var along = vx * d.X + vy * d.Y;    // 沿尺身方向的位置
        var away = vx * n.X + vy * n.Y;     // 偏离尺心的法向距离，正数在尺子上侧

        top = away >= 0;
        return ProjectOntoEdge(p, top);
    }

    /// <summary>投影到指定的那条边所在的直线（true = 上沿）。</summary>
    public Point ProjectOntoEdge(Point p, bool top)
    {
        var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var n = new Point(Math.Sin(Angle), -Math.Cos(Angle));   // 指向尺子上侧

        var vx = p.X - Center.X;
        var vy = p.Y - Center.Y;

        var along = vx * d.X + vy * d.Y;
        var edge = top ? RulerThick / 2 : -RulerThick / 2;

        return new Point(
            Center.X + d.X * along + n.X * edge,
            Center.Y + d.Y * along + n.Y * edge);
    }

    /// <summary>
    /// 点是不是落在「尺面 + 边缘外 SnapTolerance」这条带子里，并告诉是哪一侧。
    ///
    /// 和 <see cref="TrySnap"/> 的区别：TrySnap 还会把点吸到边上（要输出投影点），
    /// 这里只回答「在不在带子里」——实时画线在落笔那一刻就要决定接管与否，
    /// 用不着投影值。整条尺面都算在内：尺子是半透明的，用户很自然会压着尺面写。
    /// </summary>
    public bool TryHitBand(Point p, out bool top) => TryHitBand(p, SnapTolerance, out top);

    /// <summary>
    /// 同上，但可以指定边外扩多少（<paramref name="reach"/>）。
    ///
    /// 用得上两档：落笔判定用默认的 24 DIP；笔**悬停**预判要用更大的一圈——
    /// 悬停判成「不在带内」、落笔却落在带内的话，那一笔已经开始录墨迹，救不回来了。
    /// </summary>
    public bool TryHitBand(Point p, double reach, out bool top)
    {
        top = true;

        var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var n = new Point(Math.Sin(Angle), -Math.Cos(Angle));

        var vx = p.X - Center.X;
        var vy = p.Y - Center.Y;

        var along = vx * d.X + vy * d.Y;
        var away = vx * n.X + vy * n.Y;

        if (Math.Abs(along) > RulerLength / 2 + reach) return false;
        if (Math.Abs(away) > RulerThick / 2 + reach) return false;

        top = away >= 0;
        return true;
    }

    /// <summary>把尺子摆到指定位置（默认水平）。打开工具时调用。</summary>
    public void ResetTo(Point center, double angle = 0)
    {
        Center = center;
        Angle = angle;
        UpdateVisual();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 直接给定尺心与角度。双指旋转用它——两个手指的扭角和中点位移
    /// 由主窗口按手势起点换算好，这里只管落位。
    /// </summary>
    public void SetPose(Point center, double angle)
    {
        Angle = angle;

        // 和单指拖动一样的边界约束：至少留半截尺身可见，别拖丢了抓不回来
        if (_host is FrameworkElement host && host.ActualWidth > 0)
        {
            var half = RulerLength / 2;
            center = new Point(
                Math.Clamp(center.X, -half, host.ActualWidth + half),
                Math.Clamp(center.Y, -RulerThick, host.ActualHeight + RulerThick));
        }

        Center = center;
        UpdateVisual();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------- 视觉

    private void UpdateVisual()
    {
        // 先绕自身中心旋转，再把中心平移到 Center
        _xform.Rotation = Angle * 180 / Math.PI;
        _xform.TranslateX = Center.X - Width / 2;
        _xform.TranslateY = Center.Y - Height / 2;

        var deg = Angle * 180 / Math.PI;
        _pointerRot.Angle = deg;

        var up = (Math.Round(deg) % 360 + 360) % 360;
        _angleText.Text = $"{up:0}°";

        var cy = HandleSize + RulerThick / 2;

        // TextBlock 给固定高度时文字是靠上排的，不能直接把 Height 设成尺身厚度，
        // 否则角度数字会跑到尺子上沿、被刻度线穿过去
        _angleText.Height = 18;
        SetTop(_angleText, cy - 9);

        PlaceHandle(_handleA, HandleSize, cy);
        PlaceHandle(_handleB, HandleSize + RulerLength, cy);
    }

    private static void PlaceHandle(Border handle, double cx, double cy)
    {
        SetLeft(handle, cx - HandleSize / 2);
        SetTop(handle, cy - HandleSize / 2);
    }

    /// <summary>
    /// 一把尺子的刻度：1mm 短线、5mm 中线、10mm 长线，**上下两边都有**（真尺子就是这样，
    /// 换个方向拿也能量），不画数字——数字在这么细的刻度上根本看不清。
    /// </summary>
    private void BuildTicks()
    {
        var brush = new SolidColorBrush(Color.FromArgb(0xFF, 0x5E, 0x65, 0x72));
        var count = (int)(RulerLength / Mm);

        for (var i = 0; i <= count; i++)
        {
            var len = i % 10 == 0 ? 22 : i % 5 == 0 ? 14 : 8;
            var thick = i % 10 == 0 ? 1.3 : 0.9;

            // 上沿：从 0 往下画
            _ticks.Children.Add(new Line
            {
                X1 = i * Mm,
                X2 = i * Mm,
                Y1 = 0,
                Y2 = len,
                Stroke = brush,
                StrokeThickness = thick
            });

            // 下沿：从底边往上画
            _ticks.Children.Add(new Line
            {
                X1 = i * Mm,
                X2 = i * Mm,
                Y1 = RulerThick,
                Y2 = RulerThick - len,
                Stroke = brush,
                StrokeThickness = thick
            });
        }
    }

    /// <summary>
    /// 正中那块角度盘：一圈虚线、12 个短刻度、一根红指针指向当前方向。
    /// 照参考录屏做的——比干巴巴一行「27°」直观得多：一眼看出尺子转了多少。
    /// </summary>
    private void BuildAngleDisc()
    {
        var faint = new SolidColorBrush(Color.FromArgb(0x99, 0x7C, 0x83, 0x92));
        var c = DiscSize / 2;

        var ring = new Ellipse
        {
            Width = DiscSize - 4,
            Height = DiscSize - 4,
            Stroke = faint,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 3 }
        };
        SetLeft(ring, 2);
        SetTop(ring, 2);
        _disc.Children.Add(ring);

        for (var i = 0; i < 12; i++)
        {
            var a = i * Math.PI / 6;
            var r0 = c - 8;
            var r1 = c - (i % 3 == 0 ? 4 : 6);

            _disc.Children.Add(new Line
            {
                X1 = c + Math.Cos(a) * r0,
                Y1 = c + Math.Sin(a) * r0,
                X2 = c + Math.Cos(a) * r1,
                Y2 = c + Math.Sin(a) * r1,
                Stroke = faint,
                StrokeThickness = 1
            });
        }

        // 指针：坐标相对盘心摆放，绕 (0,0) 旋转就等于绕盘心转
        _discPointer = new Line
        {
            X1 = 0,
            Y1 = 0,
            X2 = c - 6,
            Y2 = 0,
            Stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0xD1, 0x4B, 0x4B)),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransformOrigin = new Point(0, 0),
            RenderTransform = _pointerRot
        };
        SetLeft(_discPointer, c);
        SetTop(_discPointer, c);
        _disc.Children.Add(_discPointer);
    }

    private static Border MakeHandle() => new()
    {
        Width = HandleSize,
        Height = HandleSize,
        CornerRadius = new CornerRadius(HandleSize / 2),
        Background = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x9A, 0xA0, 0xAC)),
        BorderThickness = new Thickness(1.5),
        Child = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0x6E, 0x75, 0x84)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    // ---------------------------------------------------------------- 手势
    //
    // 尺子**不自己接指针**：它整块盖在纸面上，一旦吃掉触摸，Viewport 就收不到
    // 第二根手指，双指捏合缩放直接失效（用户反馈就是这个）。
    // 现在改成由主窗口的视口手势统一判定：先把手指位置交给 HitTest，
    // 命中尺子才拖/转尺子，第二根手指一落就切捏合缩放——尺身挡着也能缩放。

    /// <summary>
    /// 整笔判断「这一笔是不是用尺子画的」，并给出该投到哪条边。
    ///
    /// 为什么不能只看落笔点（0.2.10 之前就是这么写的，于是怎么画都不直）：
    /// - 尺子是半透明的，用户很自然地**把笔压在尺面上**写，笔尖离最近的那条边
    ///   可能有三四十 DIP，远超吸附距离；
    /// - 线往往比尺子长，从尺子外面起笔。
    /// 这两种情况下落笔点都不在吸附带里，可整条线明显是沿着尺边走的。
    ///
    /// 所以改成看整笔：落在「尺面 + 边缘外 SnapTolerance」这条带子里的点够多
    /// （比例超过三分之一，或者连续贴着一大段），就认定是尺子画的。
    /// </summary>
    public bool TrySnapStroke(IReadOnlyList<Point> pts, out bool top)
    {
        top = true;
        if (pts.Count < 2) return false;

        var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var n = new Point(Math.Sin(Angle), -Math.Cos(Angle));

        // 吸附带 = 整个尺面 + 两条边各外扩 SnapTolerance
        var band = RulerThick / 2 + SnapTolerance;

        var inside = 0;
        var above = 0;
        var below = 0;

        // 最长的一段连续贴边（沿尺身方向的长度）
        var longest = 0.0;
        var runStart = double.NaN;
        var lastAlong = 0.0;

        foreach (var p in pts)
        {
            var vx = p.X - Center.X;
            var vy = p.Y - Center.Y;

            var along = vx * d.X + vy * d.Y;    // 沿尺身方向
            var away = vx * n.X + vy * n.Y;     // 垂直尺身，正数在尺子上侧

            if (Math.Abs(along) <= RulerLength / 2 + SnapTolerance && Math.Abs(away) <= band)
            {
                inside++;
                if (away >= 0) above++;
                else below++;

                if (double.IsNaN(runStart)) runStart = along;
                lastAlong = along;
            }
            else if (!double.IsNaN(runStart))
            {
                longest = Math.Max(longest, Math.Abs(lastAlong - runStart));
                runStart = double.NaN;
            }
        }

        if (!double.IsNaN(runStart)) longest = Math.Max(longest, Math.Abs(lastAlong - runStart));

        var ok = inside >= 2 && (inside >= pts.Count * 0.34 || longest >= 60);
        if (!ok) return false;

        // 多数点在哪一侧，就把线画到哪条边上
        top = above >= below;
        return true;
    }

    /// <summary>当前角度下，视口坐标点落在尺子的哪个部位。</summary>
    public RulerHit HitTest(Point p)
    {
        if (Visibility != Visibility.Visible) return RulerHit.None;

        var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var half = RulerLength / 2;

        // 两端手柄优先：它们压在尺身两端，判定半径比尺身高一截
        var endA = new Point(Center.X - d.X * half, Center.Y - d.Y * half);
        var endB = new Point(Center.X + d.X * half, Center.Y + d.Y * half);
        var reach = HandleSize / 2 + 6;

        if (Near(p, endA, reach)) return RulerHit.HandleA;
        if (Near(p, endB, reach)) return RulerHit.HandleB;

        // 尺身：换算到「沿尺身 / 垂直尺身」两个方向
        var n = new Point(Math.Sin(Angle), -Math.Cos(Angle));
        var vx = p.X - Center.X;
        var vy = p.Y - Center.Y;

        var along = Math.Abs(vx * d.X + vy * d.Y);
        var away = Math.Abs(vx * n.X + vy * n.Y);

        return along <= half && away <= RulerThick / 2 ? RulerHit.Body : RulerHit.None;
    }

    private static bool Near(Point a, Point b, double r)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy <= r * r;
    }

    /// <summary>开始拖尺身。grip 是手指按下的视口坐标。</summary>
    public void BeginMove(Point grip)
    {
        _mode = RulerMode.Move;
        _grabOrigin = grip;
        _grabCenter = Center;
    }

    /// <summary>拖尺身中。p 是当前手指的视口坐标。</summary>
    public void MoveTo(Point p)
    {
        if (_mode != RulerMode.Move) return;

        var cx = _grabCenter.X + (p.X - _grabOrigin.X);
        var cy = _grabCenter.Y + (p.Y - _grabOrigin.Y);

        // 别让尺子被拖到视口外抓不回来：至少保证有半截尺身留在可见区域里
        if (_host is FrameworkElement host && host.ActualWidth > 0)
        {
            var half = RulerLength / 2;
            cx = Math.Clamp(cx, -half, host.ActualWidth + half);
            cy = Math.Clamp(cy, -RulerThick, host.ActualHeight + RulerThick);
        }

        Center = new Point(cx, cy);
        UpdateVisual();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>开始旋转：拖一端手柄，绕另一端转。</summary>
    public void BeginRotate(RulerHit handle)
    {
        var pivotIsB = handle == RulerHit.HandleA;
        var d = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var half = RulerLength / 2;

        _pivot = pivotIsB
            ? new Point(Center.X + d.X * half, Center.Y + d.Y * half)
            : new Point(Center.X - d.X * half, Center.Y - d.Y * half);

        _pivotIsB = pivotIsB;
        _mode = RulerMode.Rotate;
    }

    /// <summary>旋转中。p 是当前手指的视口坐标。</summary>
    public void RotateTo(Point p)
    {
        if (_mode != RulerMode.Rotate) return;

        var dx = p.X - _pivot.X;
        var dy = p.Y - _pivot.Y;

        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return;

        Angle = Math.Atan2(dy, dx);

        // 尺心永远在自己和支点之间：拖 B 时尺心在支点顺方向半尺长处
        var sign = _pivotIsB ? 1 : -1;
        var half = RulerLength / 2 * sign;
        Center = new Point(
            _pivot.X + Math.Cos(Angle) * half,
            _pivot.Y + Math.Sin(Angle) * half);

        UpdateVisual();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>松手 / 手势被别的手势接管：停在原地，别让尺子跟着继续跑。</summary>
    public void EndManipulation() => _mode = RulerMode.None;

    /// <summary>当前旋转是不是「拖 A、绕 B 转」。决定尺心落在支点的哪一侧。</summary>
    private bool _pivotIsB;
}
