using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace FocusNote.Services;

/// <summary>
/// 单数字 / 短符号的几何识别 + 笔迹规整（0.9.67）。
///
/// <para>为什么不再只靠识别器：真机把「美 力 力 力 3 3 4」逐个喂给
/// InkRecognizerContainer，专用识别器其实把「3」「4」认对了，但主流程用的
/// InkAnalyzer 把它们认成汉字，后面一长串「按汉字」的判据就把它们全拦掉了。
/// 换笔宽、换缩放都试过，识别器对连笔汉字的能力天花板改不了。</para>
///
/// <para>这一版换思路：数字是**几何上可判**的东西 —— 数笔画、数闭合环、看交叉
/// 和折角，不依赖「它像哪个字」。几何能唯一确定的（0/4/6/8/9/1/7）直接定案；
/// 曲线类的 2/3/5 让识别器在同类别候选里挑，几何再做一次一致性校验。
/// 两者都不敢认、但几何确实像个数字的，不硬转印刷体，改成**笔迹规整**
/// （去抖 + 拉直 + 匀笔宽），保持是数字形状又工整，绝不写错字。</para>
/// </summary>
public static class DigitGeometry
{
    /// <summary>归一化的形状类别。数字按几何结构分成这几族。</summary>
    public enum ShapeClass
    {
        /// <summary>一个闭合环：0 / 6 / 9。</summary>
        Oval,
        /// <summary>两个环或一个环带中段交叉：8。</summary>
        DoubleOval,
        /// <summary>笔画有交叉：4。</summary>
        Crossed,
        /// <summary>竖条、无环无交叉：1 / 7。</summary>
        Vertical,
        /// <summary>纯曲线、无环无交叉：2 / 3 / 5。</summary>
        Curve,
        /// <summary>不像一个孤立数字（笔画太多、太宽、太碎）。</summary>
        Other
    }

    public sealed class Verdict
    {
        public ShapeClass Shape { get; init; }
        public bool LooksLikeDigit { get; init; }
        public int StrokeCount { get; init; }
        public double Aspect { get; init; }
        /// <summary>闭合环中心的归一化 y（0=顶，100=底）。用来分 6 / 9 / 0。</summary>
        public double OvalCenterY { get; init; }
        /// <summary>闭合环占字框高度的比例。接近 1 说明是 0，明显小于 1 说明有出头。</summary>
        public double OvalFill { get; init; }
        /// <summary>顶部有没有一条独立的横（7 的那道顶横）。</summary>
        public bool HasTopBar { get; init; }
        /// <summary>笔形像 5：顶部一横 + 贴着左边往下的一段近竖直笔画。
        /// 5 和小写 s/z 的唯一硬区别就在这里（s 是两段弧、z 是斜线）。</summary>
        public bool LooksLikeFive { get; init; }
        /// <summary>闭合环 + 笔内自交的总数（原始计数，供宽松校验用）。</summary>
        public int Loops { get; init; }
        /// <summary>不同笔画之间的交叉点数。</summary>
        public int Crossings { get; init; }
        public string Why { get; init; } = "";
    }

    private const double Box = 100.0;

    /// <summary>一笔的量测结果（坐标已归一化到 0~100 字框）。</summary>
    private sealed class PathInfo
    {
        public List<Point> Pts = [];
        public double MinX, MinY, MaxX, MaxY;
        public double Len;
        public bool Closed;
        public int SelfLoops;

        public Point Start => Pts[0];
        public Point End => Pts[^1];
        public double W => MaxX - MinX;
        public double H => MaxY - MinY;
        public double CX => (MinX + MaxX) / 2;
        public double CY => (MinY + MaxY) / 2;
    }

    // ==================== 归一化 / 特征提取 ====================

    /// <summary>把整组笔画等比缩放，使最长边 = 100，中心落在 (50,50)。</summary>
    private static List<List<Point>> Normalize(IReadOnlyList<InkStroke> strokes)
    {
        var all = new List<Point>();
        foreach (var s in strokes)
            foreach (var p in s.GetInkPoints())
                all.Add(new Point(p.Position.X, p.Position.Y));

        if (all.Count == 0) return [];

        double minX = all[0].X, maxX = all[0].X;
        double minY = all[0].Y, maxY = all[0].Y;
        foreach (var p in all)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        var span = Math.Max(maxX - minX, maxY - minY);
        if (span < 1) return [];
        var scale = Box / span;
        var cx = (minX + maxX) / 2;
        var cy = (minY + maxY) / 2;

        var paths = new List<List<Point>>();
        foreach (var s in strokes)
        {
            var pts = s.GetInkPoints();
            if (pts.Count < 2) continue;
            var path = new List<Point>(pts.Count);
            foreach (var p in pts)
            {
                path.Add(new Point(
                    (p.Position.X - cx) * scale + Box / 2,
                    (p.Position.Y - cy) * scale + Box / 2));
            }
            paths.Add(path);
        }
        return paths;
    }

    /// <summary>
    /// 抽稀：相邻点至少隔 minGap，且最多留 cap 个。
    /// 闭合环 / 自交检测是 O(n²)，不抽稀的话 Surface Pen 一笔几百点会明显卡。
    /// </summary>
    private static List<Point> Thin(List<Point> pts, double minGap, int cap)
    {
        if (pts.Count <= cap) return pts;
        var step = Math.Max(1, pts.Count / cap);
        var result = new List<Point>();
        var prev = pts[0];
        result.Add(prev);
        for (var i = step; i < pts.Count; i += step)
        {
            var p = pts[i];
            var dx = p.X - prev.X;
            var dy = p.Y - prev.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < minGap) continue;
            result.Add(p);
            prev = p;
        }
        if (!result.Contains(pts[^1])) result.Add(pts[^1]);
        return result;
    }

    private static PathInfo Measure(List<Point> pts)
    {
        var info = new PathInfo();
        var thin = Thin(pts, 2.0, 48);
        info.Pts = thin;

        info.MinX = info.MinY = double.MaxValue;
        info.MaxX = info.MaxY = double.MinValue;
        foreach (var p in thin)
        {
            if (p.X < info.MinX) info.MinX = p.X;
            if (p.X > info.MaxX) info.MaxX = p.X;
            if (p.Y < info.MinY) info.MinY = p.Y;
            if (p.Y > info.MaxY) info.MaxY = p.Y;
        }

        for (var i = 1; i < thin.Count; i++)
        {
            var dx = thin[i].X - thin[i - 1].X;
            var dy = thin[i].Y - thin[i - 1].Y;
            info.Len += Math.Sqrt(dx * dx + dy * dy);
        }

        var diag = Math.Sqrt(info.W * info.W + info.H * info.H);
        var gap = Distance(thin[0], thin[^1]);
        // 首尾合拢 + 路径确实绕了一圈 = 闭合环。「0」「6」「9」都靠这条。
        info.Closed = diag > 0 && gap <= diag * 0.22 && info.Len >= diag * 0.95;

        // 自己绕出环（8 字一笔写成时，中段自交）。
        // j 从 i+2 起是共享端点，要从 i+3 起才是真交叉；找到一处就够，记一个环。
        info.SelfLoops = 0;
        for (var i = 0; i < thin.Count - 1 && info.SelfLoops == 0; i++)
            for (var j = i + 3; j < thin.Count - 1; j++)
                if (SegIntersect(thin[i], thin[i + 1], thin[j], thin[j + 1]))
                {
                    info.SelfLoops = 1;
                    break;
                }

        return info;
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>两条线段是否相交（不含端点重合）。</summary>
    private static bool SegIntersect(Point a, Point b, Point c, Point d)
    {
        static double Cross(Point u, Point v, Point w) =>
            (v.X - u.X) * (w.Y - u.Y) - (v.Y - u.Y) * (w.X - u.X);

        var d1 = Cross(a, b, c);
        var d2 = Cross(a, b, d);
        var d3 = Cross(c, d, a);
        var d4 = Cross(c, d, b);
        return (d1 > 0 && d2 < 0 || d1 < 0 && d2 > 0)
            && (d3 > 0 && d4 < 0 || d3 < 0 && d4 > 0);
    }

    // ==================== 主判定 ====================

    /// <summary>提几何特征。不管认不认得出，都能拿它做日志和一致性校验。</summary>
    public static Verdict Analyze(IReadOnlyList<InkStroke> strokes)
    {
        var paths = Normalize(strokes);
        if (paths.Count == 0)
            return new Verdict { Why = "no-paths" };

        var infos = new List<PathInfo>(paths.Count);
        foreach (var p in paths) infos.Add(Measure(p));

        double minX = infos.Min(i => i.MinX);
        double maxX = infos.Max(i => i.MaxX);
        double minY = infos.Min(i => i.MinY);
        double maxY = infos.Max(i => i.MaxY);
        var w = Math.Max(1, maxX - minX);
        var h = Math.Max(1, maxY - minY);
        var aspect = w / h;

        var closed = infos.Where(i => i.Closed).ToList();
        var loops = closed.Count + infos.Sum(i => i.SelfLoops);

        // 跨笔交叉：不同笔画的线段相交
        var crossings = 0;
        for (var a = 0; a < infos.Count; a++)
            for (var b = a + 1; b < infos.Count; b++)
            {
                var pa = infos[a].Pts;
                var pb = infos[b].Pts;
                for (var i = 0; i < pa.Count - 1; i++)
                {
                    var hit = false;
                    for (var j = 0; j < pb.Count - 1; j++)
                        if (SegIntersect(pa[i], pa[i + 1], pb[j], pb[j + 1]))
                        { hit = true; break; }
                    if (hit) { crossings++; break; }
                }
            }

        // 顶部横线：7 / 5 的那一横。要够宽、够扁、够直、位置靠上。
        var hasTopBar = false;
        foreach (var info in infos)
        {
            if (info.Closed) continue;
            var straight = info.Len > 0 ? Distance(info.Start, info.End) / info.Len : 0;
            if (info.W >= w * 0.42 && info.H <= h * 0.20
                && info.CY <= minY + h * 0.34 && straight >= 0.72)
            { hasTopBar = true; break; }
        }

        // 0.9.128：5 的笔形证据 —— 顶部一横「紧跟着」一段贴着左边的竖（竖脖）。
        // 逐段看相邻点，不看「任意两点连线」：s 的左上到右下、z 的对角线都能连出
        // 一条假的竖线。必须「顶横的下一段就是竖」才认：6 的顶弧后面先斜着走
        // （dx 大），凑不成这个拐角，靠这一条把 6 挡在 5 之外。
        // 顶横 → 左竖脖，两段首尾相接，就是 5 的那个拐角。
        var fiveCorner = false;
        foreach (var info in infos)
        {
            var pts = info.Pts;
            for (var i = 1; i < pts.Count - 1; i++)
            {
                var topDx = Math.Abs(pts[i].X - pts[i - 1].X);
                var topDy = Math.Abs(pts[i].Y - pts[i - 1].Y);
                if (topDy > h * 0.12 || topDx < w * 0.35) continue;
                if (Math.Min(pts[i].Y, pts[i - 1].Y) > minY + h * 0.30) continue;
                var stemDx = Math.Abs(pts[i + 1].X - pts[i].X);
                var stemDy = Math.Abs(pts[i + 1].Y - pts[i].Y);
                if (stemDy >= h * 0.30 && stemDx <= h * 0.15 && pts[i].X <= minX + w * 0.45)
                {
                    fiveCorner = true;
                    break;
                }
            }
            if (fiveCorner) break;
        }

        // 孤立数字的几何边界：笔画不超过 3、不扁得离谱、环不超过 2。
        // aspect 下限放到 0.05：手写「1」常是一根几乎垂直的竖线，宽高比接近 0，
        // 卡 0.12 会把最该美化的数字 1 直接判成噪声。
        // 汉字「口」「日」也是单笔画闭合环，但它们往往还有别的笔画或自带折角，
        // strokeCount / loops 两道一起卡，能把绝大多数汉字挡在门外。
        var looksLike = infos.Count is >= 1 and <= 3
                        && aspect is >= 0.01 and <= 1.20
                        && loops <= 2
                        && h >= Box * 0.30;

        var shape = ShapeClass.Other;
        double ovalCenterY = 50;
        double ovalFill = 0;
        if (looksLike)
        {
            // 判定优先级：环的**数量和位置**是数字形状最硬的证据。
            // - 两个闭合环（真手写的 8 常是上下各一笔）= 8
            // - 一个环 + 笔内自交（一笔连写的 8）= 8
            // 注意：不能用「一个环 + 跨笔交叉」判 8 —— 手写的 9/6 就是上环
            // 加一根下伸的竖，竖穿过环天然产生一个跨笔交叉，那样会把 9 认成 8。
            if (loops >= 2)
            {
                shape = ShapeClass.DoubleOval;
            }
            else if (crossings >= 1)
            {
                // 有跨笔交叉但没有环：4 的斜横交叉，或 7 的顶横碰竖
                shape = hasTopBar ? ShapeClass.Vertical : ShapeClass.Crossed;
            }
            else if (closed.Count == 1)
            {
                shape = ShapeClass.Oval;
                var ring = closed[0];
                ovalCenterY = ring.CY;
                ovalFill = ring.H / h;
            }
            else if (aspect <= 0.55 || hasTopBar)
            {
                // 竖条或带顶横：1（纯竖）、7（顶横 + 斜竖）
                shape = ShapeClass.Vertical;
            }
            else
            {
                shape = ShapeClass.Curve;
            }
        }

        // 5 只在「曲线族 + 那个拐角 + 笔画不多」时成立。小写 s 是两段弧、z 是对角线
        // （都没有竖脖），6 的顶弧后面先斜走（拐角不成立）。
        var looksLikeFive = shape == ShapeClass.Curve && fiveCorner && infos.Count <= 2;

        var why = $"n={infos.Count} loops={loops} cross={crossings} "
                  + $"ar={aspect:F2} topbar={hasTopBar} five={looksLikeFive} "
                  + $"ovalY={ovalCenterY:F0} fill={ovalFill:F2}";

        return new Verdict
        {
            Shape = shape,
            LooksLikeDigit = looksLike,
            StrokeCount = infos.Count,
            Aspect = aspect,
            OvalCenterY = ovalCenterY,
            OvalFill = ovalFill,
            HasTopBar = hasTopBar,
            LooksLikeFive = looksLikeFive,
            Loops = loops,
            Crossings = crossings,
            Why = why
        };
    }

    /// <summary>
    /// 判一个数字。几何决定「这一族只可能是哪几个数字」，识别器候选决定「是哪个」，
    /// 两者必须一致才采信 —— 几何说是环、识别器说是 3，不予采信。
    ///
    /// <para>这个「几何定族 + 候选定字」的双向校验是关键：真机里「3」「4」其实被
    /// 专用识别器认对了，只是主流程的 InkAnalyzer 把它们认成汉字；而「十」两笔交叉、
    /// 「口」一笔闭合，单看几何会被误判成 4 / 0，靠识别器候选是汉字就把它们挡住。</para>
    ///
    /// 认不出返回 null，调用方按"保持手写"或"规整兜底"处理。
    /// </summary>
    public static char? Recognize(
        IReadOnlyList<InkStroke> strokes,
        IReadOnlyList<string> candidates,
        out Verdict verdict,
        bool loose = false)
    {
        verdict = Analyze(strokes);
        if (!verdict.LooksLikeDigit) return null;

        // 生产路径里识别器总在，候选为空说明它没工作 —— 这时候光靠几何太危险
        // （「十」「口」都长得像数字），宁可规整兜底也不硬判。
        if (candidates.Count == 0) return null;

        // 0.9.128：5 有独立的笔形证据，这时候允许越过「字母优先」——
        // 实测把 5 喂给模型，它的拉丁概率能到 0.7（判成 s），光看候选前几位永远回不来。
        if (verdict.LooksLikeFive)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidates[i] == "5") return '5';
            }
        }

        // 0.9.128：候选表是按概率排的（补在表尾的低分数字不算在字母之前），所以
        // 谁排前面就是模型的判断：字母排在数字前面，就当字母（o/l/s/z/b/q 这些和
        // 数字同形的，没有理由翻成数字）；数字排在前面（哪怕首选是「。」这种标点），
        // 就按下面的形状族继续判。
        var firstDigit = int.MaxValue;
        var firstLetter = int.MaxValue;
        for (var i = 0; i < candidates.Count && i < 12; i++)
        {
            var c = candidates[i];
            if (c.Length != 1) continue;
            if (c[0] is >= '0' and <= '9' && i < firstDigit) firstDigit = i;
            if (CharRecognizer.IsLatinLetter(c[0]) && i < firstLetter) firstLetter = i;
        }
        if (firstLetter <= firstDigit) return null;

        // 几何给这一族开出的「允许数字」。空串 = 几何没把握，不认。
        // 不只看首选：真机写「0」时识别器首选常是「。」（cands=[。,0,o,O]）。
        // 数字候选可能被排到表尾（自然顺序分支），所以这里扫全表，靠形状族把关。
        var allowed = verdict.Shape switch
        {
            ShapeClass.DoubleOval => "8",
            ShapeClass.Crossed => "4",
            ShapeClass.Oval => verdict.OvalFill >= 0.82
                               && verdict.OvalCenterY is >= 38 and <= 62 ? "0"
                               : verdict.OvalCenterY < 45 ? "96"
                               : verdict.OvalCenterY > 55 ? "60"
                               : "069",
            ShapeClass.Vertical => verdict.HasTopBar ? "71" : "17",
            // 曲线族 2/3/5/6 几何分不开（6 的下部环常写成开口 C，闭合检测抓不到），
            // 靠识别器候选定字。几何这一关只保证「不是环、不是交叉、不是竖条」——
            // 把明显该走 0/4/8/9 通道的形状挡在外面即可。
            ShapeClass.Curve => "2356",
            _ => ""
        };

        // loose（孤立图形通路）：这类笔画 InkAnalyzer 已判定「不是文字」，几何
        // looksLike 又确认是单个数字形状，识别器给了数字即可采信。 sacrifice
        // 一点「几何严格同族」换回像单笔 4 这种几何分不出、但识别器认对的数字。
        // 严格通路（文字行里的单字）仍走下面的同族校验，绝不放松。
        if (loose)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (c.Length == 1 && c[0] is >= '0' and <= '9') return c[0];
            }
            return null;
        }

        if (allowed.Length == 0) return null;

        // 几何定族、识别器定字，两者一致才放行。
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.Length == 1 && c[0] is >= '0' and <= '9' && allowed.Contains(c[0]))
                return c[0];
        }
        return null;
    }

    // ==================== 笔迹规整兜底 ====================

    /// <summary>
    /// 把一笔规整：轻去抖 + 近似直线拉直。点数和压感全部保留，只动坐标。
    /// 不做「强行变成某个字形」——那正是会写错字的地方。
    /// </summary>
    public static IReadOnlyList<InkPoint>? TidyStroke(InkStroke stroke)
    {
        var pts = stroke.GetInkPoints();
        if (pts.Count < 3) return null;

        // 3 点移动平均，只跑一遍：足够去掉 Surface Pen 的高频抖动，
        // 又不会把 「3」「5」 的转折抹平。
        var smoothed = new List<Point>(pts.Count);
        for (var i = 0; i < pts.Count; i++)
        {
            if (i is 0 or 1 || i == pts.Count - 1 || i == pts.Count - 2)
            {
                smoothed.Add(new Point(pts[i].Position.X, pts[i].Position.Y));
                continue;
            }
            var x = (pts[i - 1].Position.X + 2 * pts[i].Position.X + pts[i + 1].Position.X) / 4;
            var y = (pts[i - 1].Position.Y + 2 * pts[i].Position.Y + pts[i + 1].Position.Y) / 4;
            smoothed.Add(new Point(x, y));
        }

        // 近似直线拉直：弦长 / 路径长 > 0.97 时，把点投影到首尾连线上。
        // 写歪的「1」「7」竖横最受益；曲线（3、5、8）弦长短，不会被误拉。
        var pathLen = 0.0;
        for (var i = 1; i < smoothed.Count; i++)
            pathLen += Distance(smoothed[i - 1], smoothed[i]);
        var chord = Distance(smoothed[0], smoothed[^1]);
        var straight = pathLen > 0 ? chord / pathLen : 0;

        if (straight >= 0.97 && chord >= 6)
        {
            var ax = smoothed[0].X;
            var ay = smoothed[0].Y;
            var ux = (smoothed[^1].X - ax) / chord;
            var uy = (smoothed[^1].Y - ay) / chord;
            for (var i = 1; i < smoothed.Count - 1; i++)
            {
                var vx = smoothed[i].X - ax;
                var vy = smoothed[i].Y - ay;
                var t = Math.Clamp(vx * ux + vy * uy, 0, chord);
                smoothed[i] = new Point(ax + ux * t, ay + uy * t);
            }
        }

        var result = new List<InkPoint>(pts.Count);
        for (var i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            result.Add(new InkPoint(
                smoothed[i],
                p.Pressure, p.TiltX, p.TiltY, p.Timestamp));
        }
        return result;
    }

    // ==================== 自检 ====================

    /// <summary>用合成笔画验证整条链路：几何类别 + 数字判定 + 规整不报错。</summary>
    public static void SelfTest()
    {
        InkProbe.Log("DIGIT-PROBE start");
        Try('0', [[(50, 10), (78, 25), (85, 50), (78, 78), (50, 90), (22, 78), (15, 50), (22, 25), (50, 10)]]);
        Try('1', [[(50, 10), (50, 35), (50, 60), (50, 90)]]);
        Try('4', [[(72, 10), (30, 55), (85, 55)], [(70, 12), (70, 90)]]);
        // 6：上弧 + 下部闭合环（真手写 6 的下半是合拢的）
        Try('6', [[(72, 15), (42, 18), (22, 38), (22, 64), (42, 86), (66, 82), (78, 63), (70, 46), (48, 44), (32, 58), (38, 74), (58, 74), (70, 62)]]);
        Try('7', [[(20, 18), (50, 18), (82, 18)], [(80, 18), (58, 50), (35, 88)]]);
        // 8：上环 + 下环各一笔（真手写 8 最常见的写法）
        Try('8', [
            [(50, 48), (30, 36), (30, 16), (50, 10), (70, 18), (70, 36), (50, 48)],
            [(50, 48), (30, 62), (30, 84), (50, 90), (70, 82), (70, 62), (50, 48)]
        ]);
        // 9：上部闭合环 + 一根下伸的竖（竖不穿环，贴在环右侧往下）
        Try('9', [
            [(50, 10), (30, 20), (28, 38), (48, 50), (68, 38), (68, 20), (50, 10)],
            [(68, 30), (68, 60), (60, 88)]
        ]);
        Try('2', [[(18, 28), (38, 12), (68, 14), (82, 30), (72, 46), (45, 68), (18, 88), (85, 88)]]);
        Try('3', [[(20, 18), (60, 12), (78, 28), (58, 46), (35, 46), (62, 46), (82, 65), (62, 88), (20, 88)]]);
        Try('5', [[(78, 14), (25, 14), (22, 45), (50, 42), (72, 52), (78, 74), (58, 90), (28, 88)]]);
        // 0.9.128 字母护栏：同一笔完美闭环，候选里字母排在最前（写的是 o，不是 0），
        // 必须判「不是数字」，让它按字母走或保持手写。
        TryGuarded([[ (50, 10), (78, 25), (85, 50), (78, 78), (50, 90), (22, 78), (15, 50), (22, 25), (50, 10) ]],
                   ["o", "O", "0"]);
        TryGuarded([[ (72, 10), (30, 55), (85, 55), (70, 90) ]], ["v", "V", "4"]);
        TryGuarded([[ (78, 14), (25, 14), (22, 45), (50, 42), (72, 52), (78, 74), (58, 90), (28, 88) ]],
                   ["s", "S", "5"], '5');
        InkProbe.Log("DIGIT-PROBE done");
    }

    /// <summary>字母护栏自检：候选里字母在前时 Recognize 必须返回 null；
    /// <paramref name="expect"/> 有值时则要求返回它（5 的笔形证据）。</summary>
    private static void TryGuarded((int X, int Y)[][] strokes, string[] cands, char? expect = null)
    {
        try
        {
            var built = new List<InkStroke>();
            foreach (var stroke in strokes)
            {
                var pts = new List<InkPoint>();
                foreach (var p in stroke)
                    pts.Add(new InkPoint(new Point(p.X, p.Y), 0.5f));
                var builder = new InkStrokeBuilder();
                built.Add(builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity));
            }

            var looseGot = Recognize(built, cands, out var v, loose: true);
            var strictGot = Recognize(built, cands, out _);
            var label = string.Join(",", cands);
            var pass = expect.HasValue
                ? looseGot == expect.Value && strictGot == expect.Value
                : looseGot is null && strictGot is null;
            InkProbe.Log($"DIGIT-PROBE letter-guard [{label}] loose={(looseGot?.ToString() ?? "<null>")} "
                         + $"strict={(strictGot?.ToString() ?? "<null>")} "
                         + $"[{(pass ? "OK" : "MISS")}] "
                         + $"shape={v.Shape} like={v.LooksLikeDigit} five={v.LooksLikeFive}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"DIGIT-PROBE letter-guard fail {ex.GetType().Name} {ex.Message}");
        }
    }

    private static void Try(char label, (int X, int Y)[][] strokes)
    {
        try
        {
            var built = new List<InkStroke>();
            foreach (var stroke in strokes)
            {
                var pts = new List<InkPoint>();
                foreach (var p in stroke)
                    pts.Add(new InkPoint(new Point(p.X, p.Y), 0.5f));
                var builder = new InkStrokeBuilder();
                built.Add(builder.CreateStrokeFromInkPoints(
                    pts, System.Numerics.Matrix3x2.Identity));
            }

            var v = Analyze(built);
            // 自检模拟识别器刚好给出正确候选（真机由 CharRecognizer 给），
            // 这样才能验到「几何定族 + 候选定字」的整条链路。
            var got = Recognize(built, [label.ToString()], out _);
            var t0 = TidyStroke(built[0]);
            var ok = got == label ? "OK" : "MISS";
            InkProbe.Log($"DIGIT-PROBE '{label}' -> {(got?.ToString() ?? "<null>")} [{ok}] "
                         + $"shape={v.Shape} like={v.LooksLikeDigit} tidy={t0?.Count ?? 0} :: {v.Why}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"DIGIT-PROBE '{label}' fail {ex.GetType().Name} {ex.Message}");
        }
    }
}
