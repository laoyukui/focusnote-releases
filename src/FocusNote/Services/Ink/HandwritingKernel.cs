using System;
using System.Collections.Generic;

namespace FocusNote.Services.Ink;

/// <summary>
/// 手写内核的原始采样单位。坐标是页内 DIP；TimeMs 使用同一时钟（相对毫秒即可）。
/// 这里保留设备原值，不做“笔迹美化”式的改写；归一化/滤波只产生派生轮廓。
/// 不引用任何 WinUI/WinRT 类型，因此可被离线回放、单元测试和将来的其他前端复用。
/// </summary>
public readonly record struct InkSample(
    double X, double Y, float Pressure, double TimeMs, float TiltX = 0, float TiltY = 0);

/// <summary>无压力含义的二维点，用于中心线与轮廓计算。</summary>
public readonly record struct InkPoint2(double X, double Y)
{
    public static InkPoint2 operator +(InkPoint2 a, InkPoint2 b) => new(a.X + b.X, a.Y + b.Y);
    public static InkPoint2 operator -(InkPoint2 a, InkPoint2 b) => new(a.X - b.X, a.Y - b.Y);
    public static InkPoint2 operator *(InkPoint2 a, double k) => new(a.X * k, a.Y * k);
    public double Length => Math.Sqrt(X * X + Y * Y);
    public static double Distance(InkPoint2 a, InkPoint2 b) => (a - b).Length;
}

/// <summary>一种笔的几何输出：渲染后端只需沿 Centerline 以恒定 Width 描圆头圆角线。</summary>
public sealed record ConstantWidthStroke(IReadOnlyList<InkPoint2> Centerline, double Width);

/// <summary>
/// 钢笔几何：中心线 + 逐点变宽 + 左右轮廓 + 两端圆帽半径。
/// 圆头笔宽度沿法向对称，故左右轮廓即中心线 ± 半宽；渲染器用左右边界拼闭合多边形填充，
/// 湿墨/干墨/导出共用同一份轮廓。纯几何，无 WinUI 依赖。
/// </summary>
public sealed record FountainStroke(
    IReadOnlyList<InkPoint2> Left,
    IReadOnlyList<InkPoint2> Right,
    IReadOnlyList<InkPoint2> Centerline,
    IReadOnlyList<double> Widths,
    double StartCapRadius,
    double EndCapRadius);

public readonly record struct InkBounds(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
    public bool Contains(InkPoint2 p) => p.X >= Left && p.X <= Right && p.Y >= Top && p.Y <= Bottom;
}

/// <summary>
/// 手写内核 PoC：先把最容易做对的圆珠笔/硬笔轮廓统一到一份与渲染器无关的几何上。
/// 关键约束：
/// 1) 采样距离阈值只去真正的重复点，不再用 0.8 DIP 把慢写的细节吃掉；
/// 2) Chaikin 切角只在控制点间生成凸组合点，不越出包围盒，不产生 Catmull-Rom 过冲；
/// 3) 返回“中心线 + 恒定线宽”，由渲染器用原生圆角/圆帽描边，不再手算左右偏移多边形，
///    从几何上避免急转处偏移边自交、折叠和 Nonzero 透明洞。
/// </summary>
public static class HandwritingKernel
{
    public const int DefaultSmoothingPasses = 2;

    /// <summary>
    /// 书法笔长轴与 +X 的夹角。0° 时长轴水平：横画法向落在短轴 → 横细；
    /// 竖画法向落在长轴 → 竖粗。旧值 +45° 会让横/竖都得到中等宽度，只剩两条对角线有粗细差。
    /// InkPresenter 的 PenTipTransform 与预览/测试都读这一个常量。
    /// </summary>
    public const double CalligraphyNibAngleRadians = 0.0;
    public const double CalligraphyAspect = 2.0;

    /// <summary>钢笔压力平滑后的宽度比范围：低压力也不会缩成针尖。</summary>
    public const double FountainMinWidthRatio = 0.30;
    public const double FountainMaxPressure = 0.80;

    /// <summary>去掉非有限值、时间倒退和真正重合的点。0.05 DIP 只用于去重，不承担平滑/抽稀。</summary>
    public static List<InkSample> Clean(IReadOnlyList<InkSample> raw)
    {
        var result = new List<InkSample>(raw.Count);
        double lastTime = double.NegativeInfinity;
        InkSample? last = null;
        foreach (var sample in raw)
        {
            if (!double.IsFinite(sample.X) || !double.IsFinite(sample.Y)
                || !double.IsFinite(sample.TimeMs)) continue;

            if (last is { } prev)
            {
                if (sample.TimeMs < prev.TimeMs) continue;
                if (InkPoint2.Distance(new InkPoint2(prev.X, prev.Y), new InkPoint2(sample.X, sample.Y)) < 0.05
                    && sample.TimeMs - prev.TimeMs <= 8.0) continue;
            }

            var cleaned = sample with
            {
                Pressure = float.IsFinite(sample.Pressure) ? Math.Clamp(sample.Pressure, 0f, 1f) : 0.5f
            };
            result.Add(cleaned);
            last = cleaned;
            lastTime = cleaned.TimeMs;
        }
        return result;
    }

    /// <summary>
    /// 对折线做 Chaikin 切角（保留两个端点）。两次迭代后每个原始转角变成两段短边，
    /// 既保留书写意图，又把鼠标/触控/压低频报点形成的生硬拐角变圆。
    /// 这是凸组合，输出点一定在原折线包围盒内，不会像普通 Catmull-Rom 那样在急转处过冲。
    /// </summary>
    public static List<InkPoint2> Chaikin(IReadOnlyList<InkPoint2> points, int iterations = DefaultSmoothingPasses)
    {
        var current = new List<InkPoint2>(points);
        for (var pass = 0; pass < Math.Max(0, iterations) && current.Count >= 3; pass++)
        {
            var next = new List<InkPoint2>(current.Count * 2)
            {
                current[0]
            };
            for (var i = 0; i < current.Count - 1; i++)
            {
                var a = current[i];
                var b = current[i + 1];
                next.Add(a * 0.75 + b * 0.25);
                next.Add(a * 0.25 + b * 0.75);
            }
            next.Add(current[^1]);
            current = next;
        }
        return current;
    }

    /// <summary>
    /// 圆珠笔：常量线宽 + 平滑中心线。一/两个采样点保留为可画点或短线；
    /// 不在这里改变宽度、不添加纹理、不伪造压力，外观由调用方传入的真实笔宽决定。
    /// </summary>
    public static ConstantWidthStroke BuildBallpoint(IReadOnlyList<InkSample> raw, double width,
        int smoothingPasses = DefaultSmoothingPasses)
    {
        if (!double.IsFinite(width) || width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        var cleaned = Clean(raw);
        var points = new List<InkPoint2>(cleaned.Count);
        foreach (var sample in cleaned) points.Add(new InkPoint2(sample.X, sample.Y));
        return new ConstantWidthStroke(Chaikin(points, smoothingPasses), width);
    }

    /// <summary>
    /// 书法笔轮廓：左右边界点 + 每点法向宽度 + 中心线 + 两端帽半径。
    /// 渲染器用左右边界拼成闭合多边形填充（而非描边），因为宽度沿笔画方向变化。
    /// 纯几何、无 WinUI 依赖；湿墨/干墨/导出共用同一份轮廓。
    /// </summary>
    public sealed record CalligraphyStroke(
        IReadOnlyList<InkPoint2> Left,
        IReadOnlyList<InkPoint2> Right,
        IReadOnlyList<InkPoint2> Centerline,
        IReadOnlyList<double> Widths,
        double StartCapRadius,
        double EndCapRadius);

    /// <summary>
    /// 书法笔几何：中心线样条 + 椭圆支撑函数（横细竖粗）+ 压力提按 + 起收锋。
    /// 关键约束：
    /// 1) 宽度由宽头笔椭圆支撑函数在法向的投影决定，方向/倾角共用 BroadNibThickness；
    /// 2) 提按只做温和的整体缩放（默认 ±35%），不靠速度断墨，低压力不缩成针尖；
    /// 3) 收锋用 smoothstep 渐细到下限 floorRatio（0.34~0.48），末端保留圆帽 —— 不产生细颈+圆球；
    /// 4) 宽度变化率有界（smoothstep 最大斜率 1.5/tipLen，tipLen 至少 6 倍笔宽）。
    /// 直尺只改中心线（投影到尺边），不改这里任何笔形参数，故开尺/关尺笔形一致。
    /// </summary>
    public static CalligraphyStroke BuildCalligraphy(
        IReadOnlyList<InkSample> raw,
        double longAxisDiameter,
        double aspect,
        double nibAngleRadians,
        double pressureAmount = 0.35,
        double taperStrength = 0.6,
        bool pressureEnabled = true,
        int smoothingPasses = DefaultSmoothingPasses)
    {
        if (!double.IsFinite(longAxisDiameter) || longAxisDiameter <= 0)
            throw new ArgumentOutOfRangeException(nameof(longAxisDiameter));
        if (!double.IsFinite(aspect) || aspect < 1)
            throw new ArgumentOutOfRangeException(nameof(aspect));

        var cleaned = Clean(raw);
        if (cleaned.Count == 0)
            return new CalligraphyStroke(Array.Empty<InkPoint2>(), Array.Empty<InkPoint2>(),
                Array.Empty<InkPoint2>(), Array.Empty<double>(), 0, 0);

        // 中心线与压力同步做两遍 Chaikin（凸组合对压力同样成立），保证方向/压力逐点对齐
        var (pts, pressures) = ChaikinWithPressure(cleaned, smoothingPasses);
        var n = pts.Count;
        var widths = new double[n];

        // 弧长（用于收锋窗口）
        var arc = new double[n];
        for (var i = 1; i < n; i++)
            arc[i] = arc[i - 1] + InkPoint2.Distance(pts[i - 1], pts[i]);
        var total = arc[^1];

        // 收锋窗口：尾部 min(26% 弧长, 14×笔宽)，且笔画足够长才收
        var floorRatio = TaperFloorFor(taperStrength); // 0.34(强) ~ 0.48(弱)
        var tipFrom = n - 1;
        var tipLen = 0.0;
        if (total > longAxisDiameter * 4.0 && total < longAxisDiameter * 60.0)
        {
            tipLen = Math.Min(total * 0.26, longAxisDiameter * 14.0);
            tipFrom = n - 1;
            while (tipFrom > 0 && total - arc[tipFrom] < tipLen) tipFrom--;
            tipLen = Math.Max(1e-3, total - arc[tipFrom]);
        }

        // 提按幅度：最多 ±35%，低压力仍有主体 65% 宽度
        var amp = pressureEnabled ? Math.Clamp(pressureAmount, 0, 1) * 0.35 : 0.0;

        for (var i = 0; i < n; i++)
        {
            // 中心差分切线（中间点角平分线，起笔前向、收笔后向）
            double sx, sy;
            if (n == 1) { sx = 1; sy = 0; }
            else if (i == 0) { sx = pts[1].X - pts[0].X; sy = pts[1].Y - pts[0].Y; }
            else if (i < n - 1) { sx = pts[i + 1].X - pts[i - 1].X; sy = pts[i + 1].Y - pts[i - 1].Y; }
            else { sx = pts[i].X - pts[i - 1].X; sy = pts[i].Y - pts[i - 1].Y; }
            if (sx == 0 && sy == 0) { sx = 1; sy = 0; }
            var theta = Math.Atan2(sy, sx);

            // 椭圆支撑函数：横细竖粗（长轴水平时）
            var baseW = BroadNibThickness(longAxisDiameter, aspect, nibAngleRadians, theta);

            // 提按：压力归一化后温和缩放，clamp 防极端
            var p = Math.Clamp(pressures[i], 0f, 1f);
            var pressFactor = 1.0 + amp * (p - 0.5) * 2.0;
            pressFactor = Math.Clamp(pressFactor, 1.0 - amp * 2.0, 1.0 + amp * 2.0);

            // 收锋：smoothstep 渐细到 floorRatio，末端保留足够宽度 + 圆帽
            var taperFactor = 1.0;
            if (i >= tipFrom && tipLen > 0)
            {
                var u = Math.Clamp((arc[i] - arc[tipFrom]) / tipLen, 0, 1);
                var ease = u * u * (3.0 - 2.0 * u);
                taperFactor = 1.0 + (floorRatio - 1.0) * ease;
            }

            widths[i] = Math.Max(longAxisDiameter / aspect * 0.4, baseW * pressFactor * taperFactor);
        }

        // 左右轮廓：沿法向偏移半宽
        var left = new InkPoint2[n];
        var right = new InkPoint2[n];
        for (var i = 0; i < n; i++)
        {
            double sx, sy;
            if (n == 1) { sx = 1; sy = 0; }
            else if (i == 0) { sx = pts[1].X - pts[0].X; sy = pts[1].Y - pts[0].Y; }
            else if (i < n - 1) { sx = pts[i + 1].X - pts[i - 1].X; sy = pts[i + 1].Y - pts[i - 1].Y; }
            else { sx = pts[i].X - pts[i - 1].X; sy = pts[i].Y - pts[i - 1].Y; }
            if (sx == 0 && sy == 0) { sx = 1; sy = 0; }
            var sl = Math.Sqrt(sx * sx + sy * sy);
            var nx = -sy / sl;
            var ny = sx / sl;
            var half = widths[i] * 0.5;
            left[i] = new InkPoint2(pts[i].X + nx * half, pts[i].Y + ny * half);
            right[i] = new InkPoint2(pts[i].X - nx * half, pts[i].Y - ny * half);
        }

        return new CalligraphyStroke(left, right, pts, widths,
            Math.Max(0.4, widths[0] * 0.5), Math.Max(0.4, widths[^1] * 0.5));
    }

    /// <summary>中心线与压力同步两遍 Chaikin：凸组合，输出逐点对齐，供 BuildCalligraphy 使用。</summary>
    private static (List<InkPoint2> Points, List<double> Pressures) ChaikinWithPressure(
        IReadOnlyList<InkSample> cleaned, int iterations)
    {
        var pts = new List<InkPoint2>(cleaned.Count);
        var ps = new List<double>(cleaned.Count);
        foreach (var s in cleaned) { pts.Add(new InkPoint2(s.X, s.Y)); ps.Add(s.Pressure); }
        for (var pass = 0; pass < Math.Max(0, iterations) && pts.Count >= 3; pass++)
        {
            var np = new List<InkPoint2>(pts.Count * 2) { pts[0] };
            var nq = new List<double>(ps.Count * 2) { ps[0] };
            for (var i = 0; i < pts.Count - 1; i++)
            {
                var a = pts[i]; var b = pts[i + 1];
                np.Add(a * 0.75 + b * 0.25); np.Add(a * 0.25 + b * 0.75);
                nq.Add(ps[i] * 0.75 + ps[i + 1] * 0.25); nq.Add(ps[i] * 0.25 + ps[i + 1] * 0.75);
            }
            np.Add(pts[^1]); nq.Add(ps[^1]);
            pts = np; ps = nq;
        }
        return (pts, ps);
    }

    /// <summary>
    /// 圆珠笔实时预览的增量两遍 Chaikin。每加一个原始采样只更新尾部常数个点，
    /// 不再每帧 new List/全量重算；输出与 <see cref="Chaikin"/> 两遍逐点一致（回归测试锁定）。
    /// 直线上第四个点起走增量尾部更新；前三个点总量很小，直接重建完整两遍结果。
    /// </summary>
    public sealed class ChaikinIncremental
    {
        private readonly List<InkPoint2> _raw = new();
        private readonly List<InkPoint2> _pass1 = new();
        private readonly List<InkPoint2> _pass2 = new();

        public int RawCount => _raw.Count;
        public IReadOnlyList<InkPoint2> Points => _pass2;
        /// <summary>最近一次 Add 后，旧输出末尾应移除多少个点再追加新尾部。</summary>
        public int LastRemovedTail { get; private set; }
        /// <summary>true 表示前三个点阶段：直接重建整个很短的点集，不能按尾部差量改。</summary>
        public bool LastReset { get; private set; }

        public void Add(InkPoint2 point)
        {
            LastRemovedTail = 0;
            LastReset = false;
            _raw.Add(point);
            var n = _raw.Count;
            if (n <= 3)
            {
                _pass1.Clear();
                _pass1.AddRange(Chaikin(_raw, 1));
                _pass2.Clear();
                _pass2.AddRange(Chaikin(_pass1, 1));
                LastReset = true;
                return;
            }

            var prev = _raw[n - 2];
            // 第一遍：旧尾端 P(n-2) 被新的 q/r 对和最新原始端点 P(n-1) 替换。
            _pass1.RemoveAt(_pass1.Count - 1);
            _pass1.Add(prev * 0.75 + point * 0.25);
            _pass1.Add(prev * 0.25 + point * 0.75);
            _pass1.Add(point);

            // 第二遍：第一遍最后一段换掉后，旧输出末尾 3 点（旧末段 q/r + 旧端点）失效；
            // 新尾 = 旧末段重新计算 + 两个新增段 + 新端点，共 7 点。
            LastRemovedTail = Math.Min(3, _pass2.Count);
            _pass2.RemoveRange(_pass2.Count - LastRemovedTail, LastRemovedTail);
            var m = _pass1.Count;
            for (var i = m - 4; i <= m - 2; i++)
            {
                _pass2.Add(_pass1[i] * 0.75 + _pass1[i + 1] * 0.25);
                _pass2.Add(_pass1[i] * 0.25 + _pass1[i + 1] * 0.75);
            }
            _pass2.Add(_pass1[^1]);
        }

        public void Clear()
        {
            _raw.Clear();
            _pass1.Clear();
            _pass2.Clear();
            LastRemovedTail = 0;
            LastReset = false;
        }
    }

    /// <summary>把成对的 (时间, 位置) 原始点转成页内 DIP；时间单位毫秒。</summary>
    public static double Speed(IReadOnlyList<InkSample> samples, int index)
    {
        if (samples.Count < 2) return 0;
        index = Math.Clamp(index, 1, samples.Count - 1);
        var a = samples[index - 1];
        var b = samples[index];
        var dt = b.TimeMs - a.TimeMs;
        if (dt <= 0) return 0;
        return InkPoint2.Distance(new InkPoint2(a.X, a.Y), new InkPoint2(b.X, b.Y)) / dt; // DIP/ms
    }

    /// <summary>
    /// 宽头笔（硬笔书法/可调倾角扁笔）在给定行笔方向上的可见厚度。
    /// 长轴直径为 longAxisDiameter、长短轴比 aspect、长轴与 +X 的夹角 angleRadians。
    /// 这里不用“相邻点差分方向”的临时预览，也不写死 +45°；方向、倾角与投影都由同一函数决定。
    /// tangentAngleRadians 为笔画前进方向（0=向右，π/2=向下）。
    /// </summary>
    public static double BroadNibThickness(double longAxisDiameter, double aspect,
        double angleRadians, double tangentAngleRadians)
    {
        if (!double.IsFinite(longAxisDiameter) || longAxisDiameter <= 0)
            throw new ArgumentOutOfRangeException(nameof(longAxisDiameter));
        if (!double.IsFinite(aspect) || aspect < 1) throw new ArgumentOutOfRangeException(nameof(aspect));

        var a = longAxisDiameter * 0.5;
        var b = a / aspect;
        // 笔画法向 n = (-sin θ, cos θ)；椭圆长轴单位向量 e = (cos φ, sin φ)。
        // 投影 n·e = cosθ sinφ - sinθ cosφ = sin(φ-θ)。
        var alongMajor = Math.Sin(angleRadians - tangentAngleRadians);
        var alongMinor = 1.0 - alongMajor * alongMajor;
        var radius = Math.Sqrt(a * a * alongMajor * alongMajor + b * b * alongMinor);
        return radius * 2.0;
    }

    /// <summary>
    /// 钢笔的自绘压力动态（纯函数+一个平滑状态）。生产预览、设置弹窗示意和测试共用它：
    /// 1) 原始系统压力先做因果低通，压掉单帧尖峰；2) 灵敏度把结果约束在中心附近的小幅范围；
    /// 3) 低出墨量时快写才轻轻扣压，不靠速度断墨；4) 结果限制在 [0.20,0.80]，与下方宽度/收锋保持一致。
    /// 原始 InkSample 不被修改；调用方只在派生预览/提交时使用返回值。
    /// </summary>
    public sealed class FountainPressureFilter
    {
        private double _raw = 0.5;
        private bool _hasValue;
        public double SmoothedRaw => _raw;

        public void Reset(float firstRaw = 0.5f)
        {
            _raw = float.IsFinite(firstRaw) ? Math.Clamp(firstRaw, 0f, 1f) : 0.5;
            _hasValue = false;
        }

        public double Step(float raw, double distDip, bool first, double sensitivityPercent, double flowPercent)
        {
            var r = float.IsNaN(raw) || raw <= 0f ? 0.5 : Math.Clamp((double)raw, 0.0, 1.0);
            _raw = first || !_hasValue ? r : _raw * 0.65 + r * 0.35;
            _hasValue = true;

            var sens = Math.Clamp(sensitivityPercent, 0, 100) / 100.0;
            var flow = Math.Clamp(flowPercent, 0, 100) / 100.0;
            // 0% 真正关闭压力响应（含快写扣压），不是“几乎恒定”。
            var amp = sens <= 0 ? 0.0 : 0.01 + sens * 0.10;
            var p = 0.50 + amp * (_raw - 0.5) * 2.0;
            var dry = Math.Max(0.0, 0.60 - flow) / 0.60;
            if (sens > 0) p -= dry * 0.06 * Math.Clamp((distDip / 3.0 - 1.0) / 3.0, 0.0, 1.0);
            return Math.Clamp(p, 0.20, 0.80);
        }
    }

    /// <summary>钢笔预览宽度：把派生压力 p 换成提交时使用的同一满宽坐标系。</summary>
    public static double FountainPreviewWidth(double baseWidth, double pressure)
        => Math.Max(1.0, baseWidth * (0.15 + 0.85 * Math.Clamp(pressure, 0.06, 0.80)) / 0.575);

    /// <summary>
    /// 收笔收锋的纯数学部分：给定末尾点的基础压力与弧长位置，返回渐细后的压力。
    /// u=0 保持主体，u 到 0.82 时到达 hard tipFloor 并保持到笔尾；绝不做乘法叠成针尖。
    /// 1.8.1 修正：旧 tipFloor 最低可到 0.06/0.13，系统干墨在钩尾会渲染成细颈+圆球“收笔圆点”。
    /// 钢笔收锋现在只做温和的宽度收束（压力下限 0.34–0.48），仍保持接近主体的圆润末端。
    /// </summary>
    public static double TaperedPressure(double basePressure, double arcFromTipStart, double tipSpan,
        double tipFloor)
    {
        if (tipSpan <= 1e-9) return basePressure;
        var floor = Math.Clamp(tipFloor, TaperFloorAtFull, TaperFloorAtZero);
        var u = Math.Clamp(arcFromTipStart / (tipSpan * 0.82), 0.0, 1.0);
        var ease = u * u * (3.0 - 2.0 * u);
        var p = basePressure + (floor - basePressure) * ease;
        return Math.Clamp(p, 0.06, 0.80);
    }

    /// <summary>收锋压力下限只允许 0.34（强度100%）到 0.48（强度0%）。</summary>
    public const double TaperFloorAtFull = 0.34;
    public const double TaperFloorAtZero = 0.48;

    /// <summary>收锋强度 0..1 对应压力下限；生产预览、提交压力和弹窗示意共用，避免圆球收笔。</summary>
    public static double TaperFloorFor(double strength)
    {
        var s = Math.Clamp(strength, 0.0, 1.0);
        return TaperFloorAtZero + (TaperFloorAtFull - TaperFloorAtZero) * s;
    }

    /// <summary>
    /// 简化硬笔/钢笔的稳态压力映射：原始压力先做因果低通去尖峰，再映射到受限宽度比。
    /// 只产生宽度序列，不涉及轮廓；最小宽度比保证不会出现旧版“针尖鼠尾”。
    /// 只是后续接入统一渲染器的 PoC 基础函数，当前不改变生产钢笔路径。
    /// </summary>
    public static double[] SmoothPressureWidths(IReadOnlyList<InkSample> raw, double baseWidth,
        double minRatio = 0.58, double maxRatio = 1.18, double attack = 0.32)
    {
        if (baseWidth <= 0 || !double.IsFinite(baseWidth)) throw new ArgumentOutOfRangeException(nameof(baseWidth));
        if (!(minRatio > 0) || !(maxRatio >= minRatio)) throw new ArgumentOutOfRangeException(nameof(minRatio));
        var cleaned = Clean(raw);
        var widths = new double[cleaned.Count];
        if (cleaned.Count == 0) return widths;

        attack = Math.Clamp(attack, 0.02, 1.0);
        double pressure = Math.Clamp(cleaned[0].Pressure, 0f, 1f);
        for (var i = 0; i < cleaned.Count; i++)
        {
            var target = Math.Clamp(cleaned[i].Pressure, 0f, 1f);
            pressure += attack * (target - pressure);
            var ratio = minRatio + (maxRatio - minRatio) * pressure;
            widths[i] = baseWidth * ratio;
        }
        return widths;
    }

    /// <summary>
    /// One Euro 自适应低通（Casiez et al. 2012 的标量实现，按本项目用途改造）。
    /// 关键：截止频率 fc = fmin + β·|速度|，速度由笔尖移动（DIP/ms）给出并自身再做低通。
    /// - 慢写（速度≈0）→ fc≈fmin → 强平滑，压掉握笔抖动；
    /// - 快写（速度大）→ fc 升高 → 跟手，压力阶跃不拖尾。
    /// 与固定系数低通（FountainPressureFilter 的 0.65/0.35）不同，这里滞后随速度自适应。
    /// 纯 C#，无 WinUI 依赖；原始 InkSample 不被修改，只产生派生的滤波压力。
    /// </summary>
    public sealed class OneEuroFilter
    {
        private double _y;
        private double _speedHat;
        private bool _hasValue;
        private readonly double _minCutoffHz;
        private readonly double _beta;
        private readonly double _speedCutoffHz;

        /// <param name="minCutoffHz">静止时的截止频率（Hz），越低越稳。</param>
        /// <param name="beta">速度系数：每 (DIP/ms) 提高多少 Hz，越大越快写越跟手。</param>
        /// <param name="speedCutoffHz">速度自身低通的截止频率，抑制单帧速度尖峰。</param>
        public OneEuroFilter(double minCutoffHz = 1.0, double beta = 1.5, double speedCutoffHz = 1.0)
        {
            _minCutoffHz = Math.Max(0.01, minCutoffHz);
            _beta = Math.Max(0.0, beta);
            _speedCutoffHz = Math.Max(0.01, speedCutoffHz);
            _y = 0.5;
        }

        public void Reset(double initial = 0.5)
        {
            _y = double.IsFinite(initial) ? initial : 0.5;
            _speedHat = 0;
            _hasValue = false;
        }

        public double Smoothed => _y;
        public double CutoffHz => _minCutoffHz + _beta * _speedHat;

        private static double Alpha(double cutoffHz, double dtSec)
        {
            var tau = 1.0 / (2.0 * Math.PI * Math.Max(0.01, cutoffHz));
            return 1.0 / (1.0 + tau / Math.Max(1e-6, dtSec));
        }

        /// <param name="value">待滤波标量（归一化压力 0..1）。</param>
        /// <param name="speedDipPerMs">笔尖速度（DIP/ms），用于自适应截止频率。</param>
        /// <param name="dtMs">距上一点的采样间隔（ms）。</param>
        public double Step(double value, double speedDipPerMs, double dtMs)
        {
            var dt = Math.Max(0.0001, dtMs / 1000.0);
            var v = double.IsFinite(value) ? value : 0.5;
            if (!_hasValue)
            {
                _y = v;
                _speedHat = Math.Abs(double.IsFinite(speedDipPerMs) ? speedDipPerMs : 0);
                _hasValue = true;
                return _y;
            }
            var aSpeed = Alpha(_speedCutoffHz, dt);
            var sp = Math.Abs(double.IsFinite(speedDipPerMs) ? speedDipPerMs : 0);
            _speedHat = aSpeed * sp + (1.0 - aSpeed) * _speedHat;
            var fc = _minCutoffHz + _beta * _speedHat;
            var a = Alpha(fc, dt);
            _y = a * v + (1.0 - a) * _y;
            return _y;
        }
    }

    /// <summary>
    /// 设备压力归一化：把 Surface Pen 2 的原始压力基线（约 0.06 轻触 ~ 0.80 重压）
    /// 线性拉到 [0,1]，再用灵敏度以 0.5 为中心缩放。灵敏度 0% 时整条链路恒为 0.5
    /// （不只在某个分支 IgnorePressure=true），与方案 3.2 一致。
    /// </summary>
    public static double NormalizePressure(double raw, double sensitivityPercent = 60)
    {
        var r = double.IsFinite(raw) ? Math.Clamp(raw, 0.0, 1.0) : 0.5;
        var norm = Math.Clamp((r - 0.06) / (0.80 - 0.06), 0.0, 1.0);
        var sens = Math.Clamp(sensitivityPercent, 0, 100) / 100.0;
        return 0.5 + (norm - 0.5) * sens;
    }

    /// <summary>
    /// 钢笔几何：中心线样条 + 归一化压力经 One Euro 滤波 → 逐点变宽 + 速度驱动起收锋。
    /// 关键约束（对应方案 3.2）：
    /// 1) 宽度 = baseWidth × (FountainMinWidthRatio + (1-FountainMinWidthRatio)·p)，
    ///    低压力不低于 0.30 倍，绝不缩成针尖；
    /// 2) 压力走 One Euro 自适应低通：慢写稳、快写跟手，不依赖抬笔瞬间的压力骤降；
    /// 3) 起笔做 10% 弧长的轻微几何收锋，末端用速度包络 + 34% 弧长窗口 smoothstep 渐细到
    ///    TaperFloorFor 下限；两端保留圆帽，不产生细颈+圆球（墨点）；
    /// 4) 灵敏度 0% 时压力全程 0.5 → 恒定宽度。
    /// 直尺只改中心线，不改这里任何笔形参数，开尺/关尺笔形一致。
    /// </summary>
    public static FountainStroke BuildFountain(
        IReadOnlyList<InkSample> raw,
        double baseWidth,
        double sensitivityPercent = 60,
        double taperStrength = 0.6,
        double minCutoffHz = 1.0,
        double beta = 1.5,
        int smoothingPasses = DefaultSmoothingPasses)
    {
        if (!double.IsFinite(baseWidth) || baseWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(baseWidth));

        var cleaned = Clean(raw);
        if (cleaned.Count == 0)
            return new FountainStroke(Array.Empty<InkPoint2>(), Array.Empty<InkPoint2>(),
                Array.Empty<InkPoint2>(), Array.Empty<double>(), 0, 0);

        // 1) 原始压力 → 归一化 → One Euro（按笔尖速度自适应），得到逐点派生压力序列
        var filter = new OneEuroFilter(minCutoffHz, beta);
        filter.Reset(NormalizePressure(cleaned[0].Pressure, sensitivityPercent));
        var filtered = new List<double>(cleaned.Count);
        for (var i = 0; i < cleaned.Count; i++)
        {
            var s = cleaned[i];
            var speed = Speed(cleaned, i); // DIP/ms
            var dt = i == 0 ? 4.0 : s.TimeMs - cleaned[i - 1].TimeMs;
            var pIn = NormalizePressure(s.Pressure, sensitivityPercent);
            filtered.Add(filter.Step(pIn, speed, dt));
        }

        // 2) 中心线与滤波压力同步两遍 Chaikin，逐点对齐
        var withFiltered = new List<InkSample>(cleaned.Count);
        for (var i = 0; i < cleaned.Count; i++)
            withFiltered.Add(cleaned[i] with { Pressure = (float)filtered[i] });
        var (pts, pressures) = ChaikinWithPressure(withFiltered, smoothingPasses);
        var n = pts.Count;
        var widths = new double[n];

        // 3) 弧长与收锋窗口：钢笔比书法笔更需要明显笔锋，放宽到尾部 min(34% 弧长, 18×笔宽)。
        var arc = new double[n];
        for (var i = 1; i < n; i++)
            arc[i] = arc[i - 1] + InkPoint2.Distance(pts[i - 1], pts[i]);
        var total = arc[^1];
        var floorRatio = TaperFloorFor(taperStrength); // 0.34(强) ~ 0.48(弱)
        var tipFrom = n - 1;
        var tipLen = 0.0;
        // 上限放宽到 200×笔宽：正常书写笔画（数百 DIP）都要收锋，
        // 只有极长的直线（如画尺子辅助线 >1600 DIP）才不收。
        if (total > baseWidth * 4.0 && total < baseWidth * 200.0)
        {
            tipLen = Math.Min(total * 0.34, baseWidth * 18.0);
            tipFrom = n - 1;
            while (tipFrom > 0 && total - arc[tipFrom] < tipLen) tipFrom--;
            tipLen = Math.Max(1e-3, total - arc[tipFrom]);
        }

        // 起笔轻微几何收锋：不依赖压力骤降，只把前 10% 弧长从 0.72 倍平滑接到主体，
        // 与末端主收锋配合，才像钢笔的“锋”；极短笔画不处理。
        var startFrom = 0;
        var startLen = 0.0;
        if (total > baseWidth * 4.0)
        {
            startLen = Math.Min(total * 0.10, baseWidth * 5.0);
            while (startFrom < n - 1 && arc[startFrom] < startLen) startFrom++;
            startLen = Math.Max(1e-3, arc[startFrom]);
        }

        // 4) 速度包络：收笔处若速度持续很低（顿笔/提笔），收锋更强；
        //    快速甩笔时减弱收锋下限，避免拖出细尾。
        var speedAt = new double[n];
        for (var i = 0; i < n; i++)
        {
            var idx = (int)Math.Round(i * (cleaned.Count - 1) / (double)Math.Max(1, n - 1));
            speedAt[i] = Speed(cleaned, Math.Clamp(idx, 0, cleaned.Count - 1));
        }

        for (var i = 0; i < n; i++)
        {
            var p = Math.Clamp(pressures[i], 0f, 1f);
            var ratio = FountainMinWidthRatio + (1.0 - FountainMinWidthRatio) * p;
            var w = baseWidth * ratio;

            var taperFactor = 1.0;
            if (i <= startFrom && startLen > 0)
            {
                var u = Math.Clamp(arc[i] / startLen, 0, 1);
                var ease = u * u * (3.0 - 2.0 * u);
                taperFactor *= 1.0 + (0.72 - 1.0) * ease;
            }
            if (i >= tipFrom && tipLen > 0)
            {
                var u = Math.Clamp((arc[i] - arc[tipFrom]) / tipLen, 0, 1);
                var ease = u * u * (3.0 - 2.0 * u);
                // 速度低 → 用完整 floorRatio；速度高 → 收锋下限抬高（减弱细尾）。
                // 权重 0.70/0.30：即使快写也保留七成收锋，避免用户正常书写时笔锋被速度吃掉。
                var slowness = 1.0 - Math.Clamp(speedAt[i] / 0.6, 0, 1);
                var effectiveFloor = 1.0 - (1.0 - floorRatio) * (0.70 + 0.30 * slowness);
                var fl = Math.Max(FountainMinWidthRatio, effectiveFloor);
                taperFactor = 1.0 + (fl - 1.0) * ease;
            }
            widths[i] = Math.Max(baseWidth * FountainMinWidthRatio, w * taperFactor);
        }

        // 5) 左右轮廓：中心线 ± 半宽（圆头笔法向对称）
        var left = new InkPoint2[n];
        var right = new InkPoint2[n];
        for (var i = 0; i < n; i++)
        {
            double sx, sy;
            if (n == 1) { sx = 1; sy = 0; }
            else if (i == 0) { sx = pts[1].X - pts[0].X; sy = pts[1].Y - pts[0].Y; }
            else if (i < n - 1) { sx = pts[i + 1].X - pts[i - 1].X; sy = pts[i + 1].Y - pts[i - 1].Y; }
            else { sx = pts[i].X - pts[i - 1].X; sy = pts[i].Y - pts[i - 1].Y; }
            if (sx == 0 && sy == 0) { sx = 1; sy = 0; }
            var sl = Math.Sqrt(sx * sx + sy * sy);
            var nx = -sy / sl;
            var ny = sx / sl;
            var half = widths[i] * 0.5;
            left[i] = new InkPoint2(pts[i].X + nx * half, pts[i].Y + ny * half);
            right[i] = new InkPoint2(pts[i].X - nx * half, pts[i].Y - ny * half);
        }

        return new FountainStroke(left, right, pts, widths,
            Math.Max(0.4, widths[0] * 0.5), Math.Max(0.4, widths[^1] * 0.5));
    }

    public static InkBounds Bounds(IReadOnlyList<InkPoint2> points)
    {
        if (points.Count == 0) return new InkBounds(0, 0, 0, 0);
        double l = points[0].X, t = points[0].Y, r = l, b = t;
        foreach (var p in points)
        {
            if (p.X < l) l = p.X;
            if (p.X > r) r = p.X;
            if (p.Y < t) t = p.Y;
            if (p.Y > b) b = p.Y;
        }
        return new InkBounds(l, t, r, b);
    }

    /// <summary>
    /// 诊断用：相邻三点转角（弧度，0=直行）。只用于测试平滑是否把尖角抹平、
    /// 以及未来实时轮廓/性能监测，不直接显示给用户。
    /// </summary>
    public static double[] TurningAngles(IReadOnlyList<InkPoint2> points)
    {
        if (points.Count < 3) return Array.Empty<double>();
        var result = new List<double>(points.Count - 2);
        for (var i = 1; i < points.Count - 1; i++)
        {
            var a = points[i] - points[i - 1];
            var b = points[i + 1] - points[i];
            var denom = a.Length * b.Length;
            if (denom <= 1e-12) { result.Add(0); continue; }
            var c = Math.Clamp((a.X * b.X + a.Y * b.Y) / denom, -1.0, 1.0);
            result.Add(Math.Acos(c));
        }
        return result.ToArray();
    }
}
