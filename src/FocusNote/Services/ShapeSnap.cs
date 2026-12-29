using System.Text;
using Windows.Foundation;

namespace FocusNote.Services;

/// <summary>
/// 一个「理想形状」。存的是几何参数而不是点串，因为变形后要把形状换成新尺寸重建；
/// 拿点串缩放会把矩形拉成平行四边形（旋转过的尤其明显）。
/// </summary>
public sealed class SnapShape
{
    public SnapKind Kind { get; init; }
    public bool Closed { get; init; }

    /// <summary>中心。</summary>
    public Point C { get; init; }

    /// <summary>椭圆半轴 / 矩形半宽半高（三角形、直线不用）。</summary>
    public double Rx { get; init; }
    public double Ry { get; init; }

    /// <summary>矩形方向（弧度）。椭圆恒为 0，即横平竖直。</summary>
    public double Angle { get; init; }

    /// <summary>直线两个端点 / 三角形三个角点。</summary>
    public List<Point> Vertices { get; init; } = [];

    /// <summary>
    /// 0.9.58：图形工具的直线可以是虚线（多条短笔迹）。一笔成形的直线永远是实线，
    /// 这个标记只为「图形直线拖端点后重建仍保持虚线」而加，默认 false 不影响原逻辑。
    /// </summary>
    public bool Dashed { get; init; }

    /// <summary>形状占的轴对齐包围盒。缩放框、命中判定都用它。</summary>
    public Rect Bounds()
    {
        var outline = Outline();
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in outline)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    /// <summary>生成轮廓点（闭合形状带重复的收尾点），交给笔迹生成时再加密。</summary>
    public List<Point> Outline()
    {
        switch (Kind)
        {
            case SnapKind.Line:
            case SnapKind.Triangle:
                return Closed ? [.. Vertices, Vertices[0]] : [.. Vertices];

            case SnapKind.Rect:
            {
                var ux = new Point(Math.Cos(Angle), Math.Sin(Angle));
                var uy = new Point(-Math.Sin(Angle), Math.Cos(Angle));
                Point At(int su, int sv) => new(C.X + ux.X * Rx * su + uy.X * Ry * sv,
                                                C.Y + ux.Y * Rx * su + uy.Y * Ry * sv);
                return [At(-1, -1), At(1, -1), At(1, 1), At(-1, 1), At(-1, -1)];
            }

            case SnapKind.Ellipse:
            {
                var n = Math.Max(48, (int)(2 * Math.PI * Math.Max(Rx, Ry) / 6));
                var pts = new List<Point>(n + 1);
                for (var i = 0; i <= n; i++)
                {
                    var t = 2 * Math.PI * i / n;
                    pts.Add(new Point(C.X + Rx * Math.Cos(t), C.Y + Ry * Math.Sin(t)));
                }
                return pts;
            }

            default:
                return [];
        }
    }

    /// <summary>
    /// 换到新的包围盒。拖动四角时每帧都会调，必须保持形状本身的性质：
    /// 矩形还是矩形、圆还是椭圆，不能变成平行四边形。
    /// </summary>
    public SnapShape Resized(Rect target)
    {
        var old = Bounds();
        var sx = old.Width > 0.5 ? target.Width / old.Width : 1;
        var sy = old.Height > 0.5 ? target.Height / old.Height : 1;

        if (Kind is SnapKind.Line or SnapKind.Triangle)
        {
            var mapped = new List<Point>(Vertices.Count);
            foreach (var p in Vertices)
                mapped.Add(new Point(target.X + (p.X - old.X) * sx,
                                     target.Y + (p.Y - old.Y) * sy));

            return new SnapShape
            {
                Kind = Kind,
                Closed = Closed,
                C = new Point(target.X + target.Width / 2, target.Y + target.Height / 2),
                Vertices = mapped
            };
        }

        return new SnapShape
        {
            Kind = Kind,
            Closed = Closed,
            C = new Point(target.X + target.Width / 2, target.Y + target.Height / 2),
            Rx = Rx * sx,
            Ry = Ry * sy,
            Angle = Angle
        };
    }

    /// <summary>
    /// 直线专用的端点拖动：只动一个端点，另一端保持不动（长度、角度都跟着变）。
    /// 四角包围盒缩放对直线没意义——把斜线的包围盒拉大只会得到一条不成比例的线。
    /// </summary>
    public SnapShape WithLineEndpoint(int index, Point p)
    {
        if (Kind is not SnapKind.Line || index < 0 || index >= Vertices.Count) return this;

        var pts = new List<Point>(Vertices) { [index] = p };
        return new SnapShape
        {
            Kind = Kind,
            Closed = Closed,
            C = new Point((pts[0].X + pts[^1].X) / 2, (pts[0].Y + pts[^1].Y) / 2),
            Vertices = pts,
            Dashed = Dashed
        };
    }

    /// <summary>整体平移 dx,dy（按住图形本体拖动用）：顶点 / 中心一起挪，形状参数不变。</summary>
    public SnapShape Translated(double dx, double dy)
    {
        List<Point> pts = Vertices;
        if (Vertices.Count > 0)
        {
            pts = new List<Point>(Vertices.Count);
            foreach (var p in Vertices) pts.Add(new Point(p.X + dx, p.Y + dy));
        }

        return new SnapShape
        {
            Kind = Kind,
            Closed = Closed,
            C = new Point(C.X + dx, C.Y + dy),
            Rx = Rx,
            Ry = Ry,
            Angle = Angle,
            Vertices = pts,
            Dashed = Dashed
        };
    }

    /// <summary>
    /// 三角形拖动某一个顶点：另外两个顶点不动，重新算质心。
    /// 三角形三个角的角度由新的三点决定，UI 直接按返回的形状刷新标注。
    /// </summary>
    public SnapShape WithVertex(int index, Point p)
    {
        if (Kind is not SnapKind.Triangle || index < 0 || index >= Vertices.Count) return this;

        var pts = new List<Point>(Vertices) { [index] = p };
        return new SnapShape
        {
            Kind = Kind,
            Closed = Closed,
            C = new Point((pts[0].X + pts[1].X + pts[2].X) / 3,
                          (pts[0].Y + pts[1].Y + pts[2].Y) / 3),
            Vertices = pts,
            Dashed = Dashed
        };
    }

    /// <summary>
    /// 矩形拖动某一个角：对角固定，保持旋转角不变，只改两条边。
    /// 拖过对角时会翻面；半宽/半高有下限，防止塌成一条线。
    /// </summary>
    public SnapShape ResizedFromCorner(int corner, Point p)
    {
        if (Kind is not SnapKind.Rect || corner is < 0 or > 3) return this;

        const double minHalf = 12;   // 和 MainWindow.Snap 的 SnapMinSize/2 对齐

        var ux = new Point(Math.Cos(Angle), Math.Sin(Angle));
        var uy = new Point(-Math.Sin(Angle), Math.Cos(Angle));

        var dx = p.X - C.X;
        var dy = p.Y - C.Y;
        var u = dx * ux.X + dy * ux.Y;
        var v = dx * uy.X + dy * uy.Y;

        // 0=左上(-,-) 1=右上(+,-) 2=右下(+,+) 3=左下(-,+)
        var sx = corner is 1 or 2 ? 1 : -1;
        var sy = corner is 2 or 3 ? 1 : -1;

        // 对角在「以原中心为原点」的局部坐标里固定不动
        var fu = -sx * Rx;
        var fv = -sy * Ry;

        var du = u - fu;
        var dv = v - fv;
        if (Math.Abs(du) < minHalf * 2)
            du = (du == 0 ? sx : Math.Sign(du)) * minHalf * 2;
        if (Math.Abs(dv) < minHalf * 2)
            dv = (dv == 0 ? sy : Math.Sign(dv)) * minHalf * 2;

        var u2 = fu + du;
        var v2 = fv + dv;

        var cu = (fu + u2) / 2;
        var cv = (fv + v2) / 2;
        var center = new Point(C.X + cu * ux.X + cv * uy.X,
                               C.Y + cu * ux.Y + cv * uy.Y);

        return new SnapShape
        {
            Kind = Kind,
            Closed = Closed,
            C = center,
            Rx = Math.Abs(du) / 2,
            Ry = Math.Abs(dv) / 2,
            Angle = Angle,
            Dashed = Dashed
        };
    }

    /// <summary>
    /// 绕中心旋转（弧度，顺时针为正）。矩形改 Angle；三角形旋转三个顶点。
    /// 椭圆的旋转不在本功能范围内，原样返回。
    /// </summary>
    public SnapShape Rotated(double delta)
    {
        if (Kind is not (SnapKind.Rect or SnapKind.Triangle)) return this;

        if (Kind == SnapKind.Rect)
        {
            return new SnapShape
            {
                Kind = Kind,
                Closed = Closed,
                C = C,
                Rx = Rx,
                Ry = Ry,
                Angle = Angle + delta,
                Dashed = Dashed
            };
        }

        var c = Math.Cos(delta);
        var s = Math.Sin(delta);
        var pts = new List<Point>(Vertices.Count);
        foreach (var p in Vertices)
        {
            var dx = p.X - C.X;
            var dy = p.Y - C.Y;
            pts.Add(new Point(C.X + dx * c - dy * s,
                              C.Y + dx * s + dy * c));
        }

        return new SnapShape
        {
            Kind = Kind,
            Closed = Closed,
            C = C,
            Vertices = pts,
            Dashed = Dashed
        };
    }
}

/// <summary>一笔成型认出来的形状。</summary>
public enum SnapKind
{
    None,
    Line,
    Ellipse,
    Rect,
    Triangle
}

/// <summary>
/// 一笔成型：从「随手画的一笔」里认出直线 / 椭圆 / 矩形 / 三角形，并给出理想形状的几何。
///
/// <para>
/// 这里只有几何计算，不碰 XAML、不碰墨迹：输入一串点，输出一个 <see cref="SnapShape"/>。
/// 之所以要拆开，是因为判据的松紧只能靠对数调——被误变的笔迹比变不成的笔迹更烦人。
/// 每条判据都能用 <see cref="SelfTest"/> 造样本验。
/// </para>
///
/// <para>
/// 三条原则（踩过就知道）：
/// 1. <b>宁可不变，也不能变错</b>：阈值全部偏严，认得含糊一律返回 null；
/// 2. <b>误差按包围盒对角线归一</b>：不然大圈和小圈要用两套阈值；
/// 3. <b>画圆收笔多出来的小尾巴要先剪掉</b>：不剪的话「首尾不相接」会让闭合判定全灭。
/// </para>
/// </summary>
public static class ShapeSnap
{
    // ---- 判据阈值（都按包围盒对角线归一，或按 DIP 的绝对下限）----

    /// <summary>小于这个对角线长度就不认：那是笔画，不是图形。</summary>
    public const double MinDiagonal = 24;

    /// <summary>直线：最大偏离 / 弦长。</summary>
    private const double LineMaxDeviation = 0.045;

    /// <summary>
    /// 明确按住确认过的一笔，直线判据可以更宽容：用户已经用停顿表达了「我要变直」。
    /// 手写笔在玻璃上常见的抖动常常超过 4.5% 的严格阈值。
    /// </summary>
    private const double HoldLineMaxDeviation = 0.12;

    /// <summary>直线的最短长度（DIP）。</summary>
    private const double MinLineLength = 28;

    /// <summary>椭圆：平均径向误差。</summary>
    private const double EllipseMaxError = 0.10;

    /// <summary>矩形：平均到理想四边的距离 / 对角线。</summary>
    private const double RectMaxError = 0.055;

    /// <summary>三角形：平均到理想三边的距离 / 对角线。</summary>
    private const double TriangleMaxError = 0.07;

    /// <summary>闭合图形的面积下限（DIP²）：防止把字里的小口字认成矩形。</summary>
    private const double MinClosedArea = 320;

    /// <summary>首尾距离小于这个比例就认为「画闭合了」。</summary>
    private const double ClosedRatio = 0.24;

    // ==================== 对外入口 ====================

    /// <summary>认一笔。认不出返回 null。点集是页内坐标（DIP）。</summary>
    public static SnapShape? Recognize(IReadOnlyList<Point> raw, bool holdConfirmed = false)
    {
        var pts = Clean(raw);
        if (pts.Count < 3) return null;

        var bounds = Bounds(pts);
        var diag = Math.Sqrt(bounds.Width * bounds.Width + bounds.Height * bounds.Height);
        if (diag < MinDiagonal) return null;

        pts = TrimTail(pts, diag);
        if (pts.Count < 3) return null;

        var total = PathLength(pts);

        // 只挡「来回抖一笔」这种退化输入：直线的手画长度本来就≈对角线，门槛不能高
        if (total < diag * 0.8) return null;

        var closed = Distance(pts[0], pts[^1]) < Math.Max(7, ClosedRatio * diag);

        SnapShape? best = null;
        var bestError = double.MaxValue;

        if (!closed) TryLine(pts, diag, holdConfirmed ? HoldLineMaxDeviation : LineMaxDeviation,
            ref best, ref bestError);

        if (closed && bounds.Width * bounds.Height > MinClosedArea)
        {
            TryEllipse(pts, bounds, ref best, ref bestError);
            TryPolygons(pts, diag, ref best, ref bestError);
        }

        return best;
    }

    // ==================== 直线 ====================

    private static void TryLine(List<Point> pts, double diag, double maxDeviation,
        ref SnapShape? best, ref double bestError)
    {
        var a = pts[0];
        var b = pts[^1];
        var chord = Distance(a, b);
        if (chord < MinLineLength) return;

        var dev = MaxDeviationFromChord(pts, a, b);
        var error = dev / chord;
        if (error > maxDeviation || error >= bestError) return;

        // 端点用最小二乘投到弦上：手画的线两头常带一点回勾，直接取首末点会短一截
        var dir = Normalize(new Point(b.X - a.X, b.Y - a.Y));
        var t0 = Project(pts, a, dir, 0);
        var t1 = Project(pts, a, dir, pts.Count - 1);
        var p0 = new Point(a.X + dir.X * t0, a.Y + dir.Y * t0);
        var p1 = new Point(a.X + dir.X * t1, a.Y + dir.Y * t1);

        best = new SnapShape
        {
            Kind = SnapKind.Line,
            Closed = false,
            C = new Point((p0.X + p1.X) / 2, (p0.Y + p1.Y) / 2),
            Vertices = [p0, p1]
        };
        bestError = error;
    }

    private static double MaxDeviationFromChord(List<Point> pts, Point a, Point b)
    {
        var len = Distance(a, b);
        if (len < 1e-6) return 0;

        var max = 0.0;
        foreach (var p in pts)
        {
            var d = Math.Abs((b.X - a.X) * (a.Y - p.Y) - (a.X - p.X) * (b.Y - a.Y)) / len;
            if (d > max) max = d;
        }
        return max;
    }

    // ==================== 椭圆 ====================

    private static void TryEllipse(List<Point> pts, Rect bounds, ref SnapShape? best, ref double bestError)
    {
        var cx = bounds.X + bounds.Width / 2;
        var cy = bounds.Y + bounds.Height / 2;
        var rx = bounds.Width / 2;
        var ry = bounds.Height / 2;
        if (rx < 5 || ry < 5) return;

        // 手画圆常常只转了大半圈又绕回来，角度覆盖不全的不能算椭圆
        if (!CoversFullTurn(pts, cx, cy)) return;

        var sum = 0.0;
        foreach (var p in pts)
        {
            var nx = (p.X - cx) / rx;
            var ny = (p.Y - cy) / ry;
            sum += Math.Abs(Math.Sqrt(nx * nx + ny * ny) - 1);
        }

        var error = sum / pts.Count;
        if (error > EllipseMaxError || error >= bestError) return;

        best = new SnapShape
        {
            Kind = SnapKind.Ellipse,
            Closed = true,
            C = new Point(cx, cy),
            Rx = rx,
            Ry = ry
        };
        bestError = error;
    }

    /// <summary>点是不是把一圈都走遍了（最大角度空档不超过 ~70°）。</summary>
    private static bool CoversFullTurn(List<Point> pts, double cx, double cy)
    {
        const int bins = 24;
        var hit = new bool[bins];
        var any = false;

        foreach (var p in pts)
        {
            var a = Math.Atan2(p.Y - cy, p.X - cx);
            var idx = (int)Math.Floor((a + Math.PI) / (2 * Math.PI) * bins);
            idx = Math.Clamp(idx, 0, bins - 1);
            if (!hit[idx]) { hit[idx] = true; any = true; }
        }

        if (!any) return false;

        var filled = hit.Count(x => x);
        return filled >= bins * 0.72;
    }

    // ==================== 矩形 / 三角形 ====================

    private static void TryPolygons(List<Point> pts, double diag, ref SnapShape? best, ref double bestError)
    {
        // 闭合笔迹简化后会多出一个「回到起点」的重复点，这里统一去掉
        var poly = Simplify(pts, 0.045 * diag);
        if (poly.Count > 2 && Distance(poly[0], poly[^1]) < 0.1 * diag) poly.RemoveAt(poly.Count - 1);
        if (poly.Count is < 3 or > 6) return;

        TryRect(pts, poly, diag, ref best, ref bestError);

        // 手画三角形简化后经常剩 4 个点（某条边上多留了一个拐点），
        // 只认「正好 3 点」会让三角永远认不出来（实测就是这条把三角挡掉的）。
        if (poly.Count == 3)
            TryTriangle(pts, poly, diag, ref best, ref bestError);
        else if (poly.Count == 4)
            TryTriangleFromFour(pts, poly, diag, ref best, ref bestError);
    }

    /// <summary>4 个简化点时逐个去掉一个，取误差最小的三点组合当三角形。</summary>
    private static void TryTriangleFromFour(List<Point> pts, List<Point> poly, double diag,
        ref SnapShape? best, ref double bestError)
    {
        for (var skip = 0; skip < 4; skip++)
        {
            var three = new List<Point>(3);
            for (var i = 0; i < 4; i++)
            {
                if (i != skip) three.Add(poly[i]);
            }

            TryTriangle(pts, three, diag, ref best, ref bestError);
        }
    }

    private static void TryRect(List<Point> pts, List<Point> poly, double diag,
        ref SnapShape? best, ref double bestError)
    {
        if (poly.Count is < 4 or > 5) return;

        // 以最长边定方向：手画矩形长边最直，跟着它转不容易歪
        var angle = 0.0;
        var longest = 0.0;
        for (var i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            var d = Distance(a, b);
            if (d <= longest) continue;
            longest = d;
            angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
        }
        if (longest < 0.3 * diag) return;

        // 把点投到「矩形自己的坐标系」里，取范围就是双半轴
        var ux = new Point(Math.Cos(angle), Math.Sin(angle));
        var uy = new Point(-Math.Sin(angle), Math.Cos(angle));

        double minU = double.MaxValue, maxU = double.MinValue;
        double minV = double.MaxValue, maxV = double.MinValue;
        foreach (var p in pts)
        {
            var u = p.X * ux.X + p.Y * ux.Y;
            var v = p.X * uy.X + p.Y * uy.Y;
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        var halfW = (maxU - minU) / 2;
        var halfH = (maxV - minV) / 2;
        if (halfW < 4 || halfH < 4) return;

        var cu = (minU + maxU) / 2;
        var cv = (minV + maxV) / 2;
        var center = new Point(cu * ux.X + cv * uy.X, cu * ux.Y + cv * uy.Y);

        // 误差：每个点到理想四边的最短距离
        var corners = new[]
        {
            new Point(center.X - ux.X * halfW - uy.X * halfH, center.Y - ux.Y * halfW - uy.Y * halfH),
            new Point(center.X + ux.X * halfW - uy.X * halfH, center.Y + ux.Y * halfW - uy.Y * halfH),
            new Point(center.X + ux.X * halfW + uy.X * halfH, center.Y + ux.Y * halfW + uy.Y * halfH),
            new Point(center.X - ux.X * halfW + uy.X * halfH, center.Y - ux.Y * halfW + uy.Y * halfH)
        };

        var sum = 0.0;
        foreach (var p in pts) sum += DistanceToPolyline(p, corners, true);
        var error = sum / pts.Count / diag;

        if (error > RectMaxError || error >= bestError) return;

        best = new SnapShape
        {
            Kind = SnapKind.Rect,
            Closed = true,
            C = center,
            Rx = halfW,
            Ry = halfH,
            Angle = angle
        };
        bestError = error;
    }

    private static void TryTriangle(List<Point> pts, List<Point> poly, double diag,
        ref SnapShape? best, ref double bestError)
    {
        var a = poly[0];
        var b = poly[1];
        var c = poly[2];

        var ab = Distance(a, b);
        var bc = Distance(b, c);
        var ca = Distance(c, a);
        if (Math.Min(ab, Math.Min(bc, ca)) < 0.18 * diag) return;

        var area = Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2;
        if (area < 0.06 * diag * diag) return;

        var tri = new[] { a, b, c };
        var sum = 0.0;
        foreach (var p in pts) sum += DistanceToPolyline(p, tri, true);
        var error = sum / pts.Count / diag;

        if (error > TriangleMaxError || error >= bestError) return;

        best = new SnapShape
        {
            Kind = SnapKind.Triangle,
            Closed = true,
            C = new Point((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3),
            Vertices = [a, b, c]
        };
        bestError = error;
    }

    // ==================== 点集预处理 ====================

    /// <summary>去掉挨得极近的重复点：墨迹点很密，重复点会把方向判断搞乱。</summary>
    private static List<Point> Clean(IReadOnlyList<Point> raw)
    {
        var outp = new List<Point>(raw.Count);
        foreach (var p in raw)
            if (outp.Count == 0 || Distance(outp[^1], p) > 0.6)
                outp.Add(p);
        return outp;
    }

    /// <summary>
    /// 剪掉收笔多出来的小尾巴。画圆/画框最常见的收笔动作是「绕回去多画一小段」，
    /// 不剪的话首尾距离永远超出闭合阈值，整个功能就废在这一步。
    /// </summary>
    private static List<Point> TrimTail(List<Point> pts, double diag)
    {
        var total = PathLength(pts);
        if (total < 1e-6) return pts;

        var tolerance = Math.Max(6, 0.14 * diag);
        var from = (int)(pts.Count * 0.55);

        for (var i = from; i < pts.Count - 1; i++)
        {
            if (Distance(pts[i], pts[0]) > tolerance) continue;

            var tail = PathLength(pts, i, pts.Count - 1);
            if (tail > total * 0.32) continue;

            return pts.GetRange(0, i + 1);
        }

        return pts;
    }

    private static List<Point> Simplify(List<Point> pts, double tolerance)
    {
        if (pts.Count < 3) return [.. pts];

        var keep = new bool[pts.Count];
        keep[0] = true;
        keep[^1] = true;
        SimplifyRange(pts, 0, pts.Count - 1, tolerance, keep);

        var outp = new List<Point>();
        for (var i = 0; i < pts.Count; i++)
            if (keep[i]) outp.Add(pts[i]);
        return outp;
    }

    private static void SimplifyRange(List<Point> pts, int first, int last, double tolerance, bool[] keep)
    {
        if (last <= first + 1) return;

        var maxDist = -1.0;
        var index = -1;
        for (var i = first + 1; i < last; i++)
        {
            var d = PointToSegment(pts[i], pts[first], pts[last]);
            if (d <= maxDist) continue;
            maxDist = d;
            index = i;
        }

        if (maxDist <= tolerance || index < 0) return;

        keep[index] = true;
        SimplifyRange(pts, first, index, tolerance, keep);
        SimplifyRange(pts, index, last, tolerance, keep);
    }

    // ==================== 小几何工具 ====================

    private static Rect Bounds(List<Point> pts)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in pts)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    public static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double PathLength(List<Point> pts, int from = 0, int to = -1)
    {
        if (to < 0) to = pts.Count - 1;
        var sum = 0.0;
        for (var i = from + 1; i <= to; i++) sum += Distance(pts[i - 1], pts[i]);
        return sum;
    }

    private static Point Normalize(Point p)
    {
        var len = Math.Sqrt(p.X * p.X + p.Y * p.Y);
        return len < 1e-9 ? new Point(1, 0) : new Point(p.X / len, p.Y / len);
    }

    /// <summary>点 p 在「过 origin、方向 dir」的直线上投影的距离（相对 origin）。</summary>
    private static double Project(List<Point> pts, Point origin, Point dir, int index)
    {
        var p = pts[index];
        return (p.X - origin.X) * dir.X + (p.Y - origin.Y) * dir.Y;
    }

    public static double PointToSegment(Point p, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 < 1e-9) return Distance(p, a);

        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        return Distance(p, new Point(a.X + dx * t, a.Y + dy * t));
    }

    private static double DistanceToPolyline(Point p, IReadOnlyList<Point> corners, bool closed)
    {
        var min = double.MaxValue;
        var n = closed ? corners.Count : corners.Count - 1;
        for (var i = 0; i < n; i++)
        {
            var d = PointToSegment(p, corners[i], corners[(i + 1) % corners.Count]);
            if (d < min) min = d;
        }
        return min;
    }

    // ==================== 诊断 ====================

    /// <summary>
    /// 认不出来时把各项误差打出来。调阈值只能靠这个 —— 光看「没变」永远不知道是
    /// 「太严」还是「这根本不是图形」。
    /// </summary>
    public static string Explain(IReadOnlyList<Point> raw)
    {
        var pts = Clean(raw);
        if (pts.Count < 3) return $"pts={pts.Count} 太少";

        var bounds = Bounds(pts);
        var diag = Math.Sqrt(bounds.Width * bounds.Width + bounds.Height * bounds.Height);
        var trimmed = TrimTail(pts, diag);
        var total = PathLength(trimmed);
        var closed = trimmed.Count > 0 && Distance(trimmed[0], trimmed[^1]) < Math.Max(7, ClosedRatio * diag);

        var lineErr = 0.0;
        if (trimmed.Count >= 2)
        {
            var chord = Distance(trimmed[0], trimmed[^1]);
            lineErr = chord < 1e-6 ? 9 : MaxDeviationFromChord(trimmed, trimmed[0], trimmed[^1]) / chord;
        }

        var ellipseErr = 9.0;
        if (closed && bounds.Width > 10 && bounds.Height > 10)
        {
            var cx = bounds.X + bounds.Width / 2;
            var cy = bounds.Y + bounds.Height / 2;
            var rx = bounds.Width / 2;
            var ry = bounds.Height / 2;
            var sum = 0.0;
            foreach (var p in trimmed)
            {
                var nx = (p.X - cx) / rx;
                var ny = (p.Y - cy) / ry;
                sum += Math.Abs(Math.Sqrt(nx * nx + ny * ny) - 1);
            }
            ellipseErr = sum / trimmed.Count;
        }

        var poly = Simplify(trimmed, 0.045 * diag);
        if (poly.Count > 2 && Distance(poly[0], poly[^1]) < 0.1 * diag) poly.RemoveAt(poly.Count - 1);

        return $"pts={pts.Count} trimmed={trimmed.Count} bbox={bounds.Width:F0}x{bounds.Height:F0} "
               + $"diag={diag:F0} closed={closed} poly={poly.Count} "
               + $"lineErr={lineErr:F3} ellipseErr={ellipseErr:F3}";
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 造样本对判据：四个形状各若干（带抖动/斜画/收笔尾巴），再加一批「不该变」的笔迹。
    /// 用 <c>FocusNote.exe --snap-probe</c> 跑。
    /// </summary>
    public static string SelfTest()
    {
        var sb = new StringBuilder();
        var fails = 0;

        void Check(string name, List<Point> pts, SnapKind expect)
        {
            var got = Recognize(pts);
            var kind = got?.Kind ?? SnapKind.None;
            var ok = kind == expect;
            if (!ok) fails++;
            sb.AppendLine($"{(ok ? "PASS" : "FAIL")} {name} 期望={expect} 实际={kind}");
            return;
        }

        var rnd = new Random(20261104);

        List<Point> Jitter(IEnumerable<Point> src, double amount)
        {
            var list = new List<Point>();
            foreach (var p in src)
                list.Add(new Point(p.X + (rnd.NextDouble() - 0.5) * amount,
                                    p.Y + (rnd.NextDouble() - 0.5) * amount));
            return list;
        }

        // 圆（带收笔尾巴）
        for (var r = 0; r < 3; r++)
        {
            var cx = 300.0; var cy = 400.0; var rad = 60 + r * 25;
            var circle = new List<Point>();
            for (var i = 0; i <= 48; i++)
            {
                var a = 2 * Math.PI * i / 48 * 1.06;   // 多转一点点
                circle.Add(new Point(cx + rad * Math.Cos(a) * (0.9 + r * 0.06),
                                     cy + rad * Math.Sin(a)));
            }
            Check($"椭圆 r={rad}", Jitter(circle, 2.4), SnapKind.Ellipse);
        }

        // 矩形（含斜画）
        for (var r = 0; r < 3; r++)
        {
            var rect = new List<Point>();
            var ang = r * 0.18;
            var (w, h) = (120.0 + r * 30, 80.0 + r * 20);
            var pts = new[]
            {
                new Point(200, 300), new Point(200 + w, 300),
                new Point(200 + w, 300 + h), new Point(200, 300 + h), new Point(200, 300)
            };
            foreach (var p in pts)
            {
                var dx = p.X - 200; var dy = p.Y - 300;
                rect.Add(new Point(200 + dx * Math.Cos(ang) - dy * Math.Sin(ang),
                                   300 + dx * Math.Sin(ang) + dy * Math.Cos(ang)));
                // 每条边补点，模拟手画
                rect.Add(new Point(200 + dx * Math.Cos(ang) - dy * Math.Sin(ang) + 2,
                                   300 + dx * Math.Sin(ang) + dy * Math.Cos(ang) + 1));
            }
            Check($"矩形 角度={ang:F2}", Jitter(rect, 2.0), SnapKind.Rect);
        }

        // 三角形
        for (var r = 0; r < 2; r++)
        {
            var tri = new List<Point>();
            var pts = new[] { new Point(400, 300), new Point(500, 480), new Point(300, 470), new Point(400, 300) };
            foreach (var p in pts)
            {
                tri.Add(p);
                tri.Add(new Point(p.X + r * 3 + 1, p.Y + r * 2));
            }
            Check($"三角形 {r}", Jitter(tri, 2.0), SnapKind.Triangle);
        }

        // 直线
        Check("横线", Jitter(new List<Point> { new(150, 500), new(320, 505), new(500, 502) }, 1.5), SnapKind.Line);
        Check("斜线", Jitter(new List<Point> { new(150, 500), new(300, 380), new(450, 260) }, 1.5), SnapKind.Line);
        Check("密集横线", Jitter(Enumerable.Range(0, 40).Select(i =>
            new Point(150 + i * 9, 500 + Math.Sin(i * 0.08) * 1.5)).ToList(), 1.0), SnapKind.Line);

        // ---- 真实笔迹密度（真笔 240Hz，一个大圈几百个点）----
        Check("密集圆 320 点", Jitter(Enumerable.Range(0, 320).Select(i =>
        {
            var a = 2 * Math.PI * i / 318 * 1.03;
            return new Point(400 + 110 * Math.Cos(a), 420 + 92 * Math.Sin(a));
        }).ToList(), 0.9), SnapKind.Ellipse);

        Check("密集矩形 260 点", Jitter(Enumerable.Range(0, 260).Select(i =>
        {
            // 沿矩形一圈均匀取点：周长 2*(240+150)=780，每点约 3 DIP
            var t = i / 259.0 * 780;
            if (t < 240) return new Point(200 + t, 300);
            t -= 240;
            if (t < 150) return new Point(440, 300 + t);
            t -= 150;
            if (t < 240) return new Point(440 - t, 450);
            t -= 240;
            return new Point(200, 450 - t);
        }).ToList(), 0.9), SnapKind.Rect);

        // ---- 不该变的 ----
        Check("波浪线", Jitter(Enumerable.Range(0, 40).Select(i =>
            new Point(150 + i * 8, 500 + Math.Sin(i * 0.7) * 18)).ToList(), 1.2), SnapKind.None);
        Check("S 形", Jitter(Enumerable.Range(0, 40).Select(i =>
            new Point(200 + Math.Sin(i * 0.25) * 40, 300 + i * 6)).ToList(), 1.2), SnapKind.None);
        Check("短撇", Jitter(new List<Point> { new(300, 300), new(303, 310), new(306, 322) }, 0.8), SnapKind.None);
        Check("大半圆", Jitter(Enumerable.Range(0, 30).Select(i =>
        {
            var a = Math.PI * i / 29;
            return new Point(300 + 60 * Math.Cos(a), 400 + 60 * Math.Sin(a));
        }).ToList(), 1.5), SnapKind.None);
        Check("锯齿", Jitter(new List<Point>
        {
            new(200, 400), new(240, 340), new(280, 400), new(320, 340), new(360, 400)
        }, 1.2), SnapKind.None);

        // ---- 手柄几何：拖三角形顶点 / 拖矩形角 / 旋转 ----
        void CheckCond(string name, bool ok, string? detail = null)
        {
            if (!ok) fails++;
            sb.AppendLine($"{(ok ? "PASS" : "FAIL")} {name}{(detail is null ? "" : "  " + detail)}");
        }

        static double Dist(Point a, Point b) =>
            Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        var tri0 = new SnapShape
        {
            Kind = SnapKind.Triangle,
            Closed = true,
            C = new Point(100, 100),
            Vertices = [new Point(40, 120), new Point(160, 120), new Point(100, 20)]
        };
        var triMoved = tri0.WithVertex(2, new Point(110, 30));
        CheckCond("三角形拖顶点：另外两点不动",
            triMoved.Vertices[0] == tri0.Vertices[0]
            && triMoved.Vertices[1] == tri0.Vertices[1]
            && triMoved.Vertices[2] == new Point(110, 30));
        CheckCond("三角形拖顶点：质心重算",
            Math.Abs(triMoved.C.X - (triMoved.Vertices[0].X + triMoved.Vertices[1].X + triMoved.Vertices[2].X) / 3) < 1e-3
            && Math.Abs(triMoved.C.Y - (triMoved.Vertices[0].Y + triMoved.Vertices[1].Y + triMoved.Vertices[2].Y) / 3) < 1e-3);

        var triRot = tri0.Rotated(Math.PI / 2);
        var triRotOk = true;
        for (var i = 0; i < 3; i++)
            if (Math.Abs(Dist(triRot.Vertices[i], tri0.C) - Dist(tri0.Vertices[i], tri0.C)) > 1e-6)
                triRotOk = false;
        CheckCond("三角形旋转：顶点绕质心等距", triRotOk);

        var rect0 = new SnapShape
        {
            Kind = SnapKind.Rect,
            Closed = true,
            C = new Point(100, 100),
            Rx = 60,
            Ry = 40,
            Angle = 0.4
        };
        var rectRot = rect0.Rotated(Math.PI / 2);
        CheckCond("矩形旋转：中心/半轴不变，角度累加",
            rectRot.C == rect0.C && rectRot.Rx == rect0.Rx && rectRot.Ry == rect0.Ry
            && Math.Abs(rectRot.Angle - (rect0.Angle + Math.PI / 2)) < 1e-9);

        var rectCorners0 = rect0.Outline();
        var dragTo = new Point(rectCorners0[2].X + 20, rectCorners0[2].Y + 30);
        var rectResized = rect0.ResizedFromCorner(2, dragTo);
        var rectCorners1 = rectResized.Outline();
        CheckCond("矩形拖右下角：对角固定",
            Dist(rectCorners1[0], rectCorners0[0]) < 0.5, $"delta={Dist(rectCorners1[0], rectCorners0[0]):F2}");
        CheckCond("矩形拖右下角：拖动角落到鼠标点",
            Dist(rectCorners1[2], dragTo) < 0.5, $"delta={Dist(rectCorners1[2], dragTo):F2}");
        CheckCond("矩形拖角：旋转角不变",
            Math.Abs(rectResized.Angle - rect0.Angle) < 1e-9);

        sb.AppendLine(fails == 0 ? "SNAP-PROBE ALL PASS" : $"SNAP-PROBE {fails} FAIL");
        return sb.ToString();
    }
}
