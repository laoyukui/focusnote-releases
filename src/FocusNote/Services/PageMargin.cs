namespace FocusNote.Services;

/// <summary>
/// 页面四边留白（1.1.0「页面留白」，对标 StarNote 的页面留白调整）。
///
/// <para><b>和旧的「插入空白书写区」的区别：</b>旧做法是在纸面中间插一段白纸，
/// 下面的内容整体往下推 —— 只能加纵向、且是按「画一条线定位置」开始的。
/// 留白是**从纸的四条边往外长**：原纸不动，四周各长出一圈白纸，
/// 内容（印刷页 + 批注）整体跟着往里挪 (L, T)，所以四条边都能加，也能随时拖回去。</para>
///
/// <para><b>坐标口径：</b>单位都是 DIP，相对原纸边缘。
/// 页面尺寸 = 原纸 + 左右留白 / 原纸 + 上下留白（见 PageView.W / H）；
/// 页面坐标 = 原纸坐标 + (L, T)。改留白时只要把内容整体平移「差值」即可，
/// 不需要像空白带那样做双向映射。</para>
/// </summary>
public sealed class PageMargin
{
    /// <summary>左边留白。</summary>
    public double L { get; set; }

    /// <summary>上边留白。</summary>
    public double T { get; set; }

    /// <summary>右边留白。</summary>
    public double R { get; set; }

    /// <summary>下边留白。</summary>
    public double B { get; set; }

    /// <summary>单边上限：再大就不是「留白」而是要新开一页了，也会把滚动条拉爆。</summary>
    public const double Max = 1200;

    public static PageMargin None => new();

    public bool IsZero =>
        L < 0.5 && T < 0.5 && R < 0.5 && B < 0.5;

    public double SumX => L + R;
    public double SumY => T + B;

    public PageMargin Clone() => new() { L = L, T = T, R = R, B = B };

    /// <summary>数值是否一样（0.5 DIP 以内算一样，拖动时的亚像素抖动不该触发重排）。</summary>
    public bool Near(PageMargin? other, double tolerance = 0.5) =>
        other is not null
        && Math.Abs(L - other.L) < tolerance
        && Math.Abs(T - other.T) < tolerance
        && Math.Abs(R - other.R) < tolerance
        && Math.Abs(B - other.B) < tolerance;

    /// <summary>把四边夹到合法区间（负数 / NaN 都归零）。</summary>
    public PageMargin Clamped()
    {
        static double Fix(double v) =>
            double.IsNaN(v) || double.IsInfinity(v) ? 0 : Math.Clamp(v, 0, Max);

        return new PageMargin { L = Fix(L), T = Fix(T), R = Fix(R), B = Fix(B) };
    }

    /// <summary>四边同值（预设按钮 / 「四周各留 40」用）。</summary>
    public static PageMargin Uniform(double v) => new() { L = v, T = v, R = v, B = v };

    public override string ToString() => $"L{L:F0} T{T:F0} R{R:F0} B{B:F0}";
}
