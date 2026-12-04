using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FocusNote.Services;

/// <summary>
/// 首页卡片封面：3 组 × 8 张 = 24 张预设（风景 / 几何 / 简笔画），
/// 全部用「渐变底 + Canvas 矢量图元」当场画出来，不引入任何图片资源 ——
/// 安装包不变大，任何 DPI 下都锐利，深色主题下也不用另备一套图。
///
/// 取哪一张由笔记 Id 决定（FNV-1a，稳定）：同一本笔记每次进首页都是同一张封面，
/// 翻来覆去不会变，能形成固定的视觉记忆。
///
/// 0.6.1：整组换掉（原来是「渐变 + 横线/网格/斜纹」纸纹），配方不再手写，
/// 由 <c>tools/gen-covers.py</c> 从设计稿直接生成到 <c>CoverArt.Covers.g.cs</c>，
/// 改了设计稿重跑脚本即可，不用再手抄坐标。
/// </summary>
internal static partial class CoverArt
{
    public const double W = 168;
    public const double H = 238;

    /// <summary>按 Id 稳定取一张封面下标（0..23）。</summary>
    public static int IndexFor(string id)
    {
        // 不能用 string.GetHashCode()：.NET Core 起它每次进程启动都换种子，
        // 同一本笔记重启应用就会变一张封面。
        uint h = 2166136261;
        foreach (char ch in id)
        {
            h ^= ch;
            h *= 16777619;
        }
        return (int)(h % Count);
    }

    /// <summary>封面底色：对角渐变，纯色封面则退化成 SolidColorBrush。</summary>
    public static Brush Background(int index)
    {
        var (a, b) = Backdrops[Norm(index)];
        if (b is null) return new SolidColorBrush(ColorOf(a));

        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop { Color = ColorOf(a), Offset = 0 },
                new GradientStop { Color = ColorOf(b), Offset = 1 }
            }
        };
    }

    /// <summary>
    /// 封面上的图案层。画在 Canvas 上，w/h 即卡片的实际尺寸，所有坐标按 k = w / W 等比缩放，
    /// 所以同一份配方既能画 168×238 的大卡片，也能画封面选择器里 50×71 的小样。
    /// </summary>
    public static void Decorate(Canvas canvas, int index, double w = W, double h = H)
    {
        canvas.Children.Clear();
        DrawSpec(Norm(index), new Painter(canvas, w / W));
    }

    /// <summary>
    /// 画一张 w×h 的封面小样（圆角底色 + 图案层），给封面选择器当缩略图用。
    /// 图案等比缩放，所以 50×71 的小图和 168×238 的大卡片是同一张脸。
    /// </summary>
    public static Border Sample(int index, double w, double h)
    {
        var canvas = new Canvas { Width = w, Height = h, IsHitTestVisible = false };
        Decorate(canvas, index, w, h);

        return new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(3),
            Background = Background(index),
            Child = canvas
        };
    }

    private static int Norm(int index) => ((index % Count) + Count) % Count;

    /// <summary>#RRGGBB → Color。同一个色值在每张卡片上都要转几十次，缓存一下。</summary>
    private static readonly Dictionary<string, Color> ColorCache = new();

    internal static Color ColorOf(string hex)
    {
        if (ColorCache.TryGetValue(hex, out var c)) return c;

        if (hex.Length == 7 && hex[0] == '#')
        {
            c = Color.FromArgb(
                255,
                Convert.ToByte(hex.Substring(1, 2), 16),
                Convert.ToByte(hex.Substring(3, 2), 16),
                Convert.ToByte(hex.Substring(5, 2), 16));
        }
        else
        {
            c = Microsoft.UI.Colors.Transparent;
        }

        ColorCache[hex] = c;
        return c;
    }
}

/// <summary>
/// 把 SVG 坐标（0..168 × 0..238 用户单位）落地成 Canvas 图元的小画笔。
/// 只为绘图稿服务，不做通用 SVG 渲染 —— 复杂的地方（渐变、图案配方）都在生成器里定好了。
/// </summary>
internal sealed class Painter
{
    private readonly double _k;
    private readonly Stack<Canvas> _outer = new();
    private Canvas _cur;

    public Painter(Canvas root, double k)
    {
        _cur = root;
        _k = k;
    }

    /// <summary>
    /// 进入一个绕 (cx, cy) 旋转的图层。SVG 的 rotate(a cx cy) 是绕自身中心转，
    /// 用内层 Canvas + RotateTransform（CenterX/Y 就是本地坐标）最省事，
    /// 不必把每个坐标点都手工旋转一遍。
    /// </summary>
    public void PushRotate(double cx, double cy, double deg)
    {
        var layer = new Canvas
        {
            Width = CoverArt.W * _k,
            Height = CoverArt.H * _k,
            RenderTransform = new RotateTransform
            {
                Angle = deg,
                CenterX = cx * _k,
                CenterY = cy * _k
            }
        };
        _cur.Children.Add(layer);
        _outer.Push(_cur);
        _cur = layer;
    }

    public void Pop()
    {
        if (_outer.Count > 0) _cur = _outer.Pop();
    }

    public void Rect(double x, double y, double w, double h,
                     string? fill, double op, string? stroke, double sw, double[]? dash)
    {
        var r = new Rectangle
        {
            Width = w * _k,
            Height = h * _k,
            Opacity = op
        };
        Apply(r, fill, stroke, sw, dash, _k);
        Place(r, x, y);
        _cur.Children.Add(r);
    }

    /// <summary>一块渐变底：设计稿里用 linearGradient 铺满某一块时（如海上落日的天空）照原样画。</summary>
    public void GradRect(double x, double y, double w, double h,
                         string a, string b, double op, string? stroke)
    {
        var r = new Rectangle
        {
            Width = w * _k,
            Height = h * _k,
            Opacity = op,
            Fill = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = CoverArt.ColorOf(a), Offset = 0 },
                    new GradientStop { Color = CoverArt.ColorOf(b), Offset = 1 }
                }
            }
        };
        if (stroke is not null)
        {
            r.Stroke = new SolidColorBrush(CoverArt.ColorOf(stroke));
            r.StrokeThickness = Math.Max(0.4, _k);
        }
        Place(r, x, y);
        _cur.Children.Add(r);
    }

    public void Circle(double cx, double cy, double r,
                       string? fill, double op, string? stroke, double sw, double[]? dash)
        => Ellipse(cx, cy, r, r, fill, op, stroke, sw, dash);

    public void Ellipse(double cx, double cy, double rx, double ry,
                        string? fill, double op, string? stroke, double sw, double[]? dash)
    {
        var e = new Ellipse
        {
            Width = rx * 2 * _k,
            Height = ry * 2 * _k,
            Opacity = op
        };
        Apply(e, fill, stroke, sw, dash, _k);
        Place(e, cx - rx, cy - ry);
        _cur.Children.Add(e);
    }

    public void Poly(double[] pts, string? fill, double op, string? stroke, double sw, double[]? dash)
    {
        var poly = new Polygon { Opacity = op };
        for (var i = 0; i + 1 < pts.Length; i += 2)
            poly.Points.Add(new Point(pts[i] * _k, pts[i + 1] * _k));
        Apply(poly, fill, stroke, sw, dash, _k);
        _cur.Children.Add(poly);
    }

    public void Line(double x1, double y1, double x2, double y2,
                     string? stroke, double sw, double op, double[]? dash)
    {
        if (stroke is null || sw <= 0) return;

        var ln = new Line
        {
            X1 = x1 * _k, Y1 = y1 * _k,
            X2 = x2 * _k, Y2 = y2 * _k,
            Stroke = new SolidColorBrush(CoverArt.ColorOf(stroke)),
            StrokeThickness = Math.Max(0.4, sw * _k),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = op
        };
        if (dash is { Length: > 0 }) ln.StrokeDashArray = DashOf(dash, sw);
        _cur.Children.Add(ln);
    }

    /// <summary>
    /// 路径。坐标在解析阶段就按 k 缩放好，**不要用 RenderTransform 缩放** ——
    /// 每张卡片几十条路径各带一个 RenderTransform，就等于几十个合成层，
    /// 从首页切到编辑页时合成层批量释放会直接 0xC000027B（fail-fast，托管层抓不到）。
    /// </summary>
    public void Path(string d, string? fill, double op, string? stroke, double sw, double[]? dash)
    {
        var geo = GeometryOf(d, _k);
        if (geo is null) return;

        var el = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = geo,
            Opacity = op,
            Stretch = Stretch.None
        };
        Apply(el, fill, stroke, sw, dash, _k);
        _cur.Children.Add(el);
    }

    /// <summary>
    /// 上色。<paramref name="scale"/> 只对「坐标已经乘过 k」的图元（矩形/圆/多边形）传 k；
    /// Path 走 RenderTransform 缩放，线宽跟着一起缩，这里传 1 即可，否则会缩两次。
    /// </summary>
    private static void Apply(Shape s, string? fill, string? stroke, double sw, double[]? dash, double scale)
    {
        if (fill is not null) s.Fill = new SolidColorBrush(CoverArt.ColorOf(fill));
        if (stroke is not null && sw > 0)
        {
            s.Stroke = new SolidColorBrush(CoverArt.ColorOf(stroke));
            s.StrokeThickness = Math.Max(0.4, sw * scale);
            s.StrokeLineJoin = PenLineJoin.Round;
            if (dash is { Length: > 0 }) s.StrokeDashArray = DashOf(dash, sw);
        }
    }

    private void Place(FrameworkElement el, double x, double y)
    {
        Canvas.SetLeft(el, x * _k);
        Canvas.SetTop(el, y * _k);
    }

    /// <summary>
    /// SVG 的 stroke-dasharray 是用户单位（绝对长度），WinUI 的 StrokeDashArray 是
    /// 「线宽倍数」，所以要除以线宽才能画出一样的间隔。
    /// </summary>
    private static DoubleCollection DashOf(double[] dash, double sw)
    {
        var c = new DoubleCollection();
        foreach (var v in dash) c.Add(sw > 0 ? v / sw : v);
        return c;
    }

    // ---- 路径字符串 → Geometry ----

    /// <summary>
    /// 把 "M10 2 L13 2 …Z" 这种 SVG 路径解析成 PathGeometry。
    ///
    /// 两个踩过的坑：
    /// ① 不用 XamlBindingHelper.ConvertValue —— 它偶尔返回一个赋给 Path.Data 就抛
    ///    E_INVALIDARG 的对象，还查不出规律；自己解析只多几十行，行为完全可控。
    /// ② 不缓存 Geometry 实例 —— 同一个 Geometry 被第二个 Path 拿走当 Data 时，
    ///    这里也会抛同样的 E_INVALIDARG（WinUI 的依赖对象有归属限制）。
    ///    路径都很短，每次重解析的代价可以忽略。
    /// 只支持设计稿里用到的命令：M / L / C / Q / A / Z（全大写绝对坐标）。
    /// </summary>
    private static Geometry? GeometryOf(string data, double k)
    {
        try
        {
            return ParsePath(data, k);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[COVER] 路径解析失败: {data} {ex.Message}");
            return null;
        }
    }

    private static Geometry ParsePath(string d, double k)
    {
        var geo = new PathGeometry();
        var i = 0;
        var cmd = '\0';
        PathFigure? fig = null;

        while (i < d.Length)
        {
            while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++;
            if (i >= d.Length) break;

            if (char.IsLetter(d[i]))
            {
                cmd = char.ToUpperInvariant(d[i]);
                i++;
            }

            switch (cmd)
            {
                case 'M':
                {
                    var p = ReadPoint(d, ref i, k);
                    if (fig is not null) geo.Figures.Add(fig);
                    fig = new PathFigure { StartPoint = p };
                    cmd = 'L';   // M 后面紧跟的裸坐标按 L 处理
                    break;
                }
                case 'L':
                {
                    var p = ReadPoint(d, ref i, k);
                    Need(fig).Segments.Add(new LineSegment { Point = p });
                    break;
                }
                case 'C':
                {
                    var c1 = ReadPoint(d, ref i, k);
                    var c2 = ReadPoint(d, ref i, k);
                    var c3 = ReadPoint(d, ref i, k);
                    Need(fig).Segments.Add(new BezierSegment { Point1 = c1, Point2 = c2, Point3 = c3 });
                    break;
                }
                case 'Q':
                {
                    var c1 = ReadPoint(d, ref i, k);
                    var c2 = ReadPoint(d, ref i, k);
                    Need(fig).Segments.Add(new QuadraticBezierSegment { Point1 = c1, Point2 = c2 });
                    break;
                }
                case 'A':
                {
                    var rx = ReadNumber(d, ref i);
                    var ry = ReadNumber(d, ref i);
                    var rot = ReadNumber(d, ref i);
                    var large = ReadNumber(d, ref i) != 0;
                    var sweep = ReadNumber(d, ref i) != 0;
                    var end = ReadPoint(d, ref i, k);
                    Need(fig).Segments.Add(new ArcSegment
                    {
                        Point = end,
                        Size = new Size(rx * k, ry * k),
                        RotationAngle = rot,
                        IsLargeArc = large,
                        SweepDirection = sweep ? SweepDirection.Clockwise : SweepDirection.Counterclockwise
                    });
                    break;
                }
                case 'Z':
                    Need(fig).IsClosed = true;
                    break;
                default:
                    throw new InvalidOperationException($"不支持的路径命令 {cmd}");
            }
        }

        if (fig is not null) geo.Figures.Add(fig);
        return geo;
    }

    private static PathFigure Need(PathFigure? fig) =>
        fig ?? throw new InvalidOperationException("路径里第一个命令不是 M");

    private static Windows.Foundation.Point ReadPoint(string d, ref int i, double k)
    {
        var x = ReadNumber(d, ref i);
        var y = ReadNumber(d, ref i);
        return new Windows.Foundation.Point(x * k, y * k);
    }

    private static double ReadNumber(string d, ref int i)
    {
        while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++;
        var start = i;
        if (i < d.Length && (d[i] == '-' || d[i] == '+')) i++;
        while (i < d.Length && (char.IsDigit(d[i]) || d[i] == '.')) i++;
        if (start == i) throw new InvalidOperationException($"第 {i} 个字符处不是数字");
        return double.Parse(d.AsSpan(start, i - start),
                            System.Globalization.CultureInfo.InvariantCulture);
    }
}
