using System.Text.Json.Serialization;

namespace FocusNote.Services;

/// <summary>
/// 一页纸上插入的一段空白带（「加空白书写区」）。
///
/// <para>
/// 场景：PDF 试卷 / 课本上题目下方没有留白，学生要写计算过程却无处落笔。
/// 在指定位置插一段白纸，下面的印刷内容整体下移，纸面就变长了。
/// </para>
///
/// <para>
/// ⚠️ <see cref="At"/> 记的是**原始坐标**（还没插任何空白时的页内 Y），
/// 不是当前页面的 Y。这样连续插多条时，先插的那条不会因为后插的而错位：
/// 页面坐标 = 原始坐标 + 它上方所有空白带的高度（见 <see cref="ToPageY"/>）。
/// </para>
/// </summary>
public sealed class PageBand
{
    /// <summary>插入点在原始页面坐标里的 Y（DIP）。</summary>
    [JsonPropertyName("at")] public double At { get; set; }

    /// <summary>这段空白的高度（DIP）。</summary>
    [JsonPropertyName("h")] public double H { get; set; }

    public PageBand Clone() => new() { At = At, H = H };

    /// <summary>把一组空白带按位置排好（稳定排序：同位置的按插入先后）。</summary>
    public static List<PageBand> Sorted(IEnumerable<PageBand> bands) =>
        [.. bands.OrderBy(b => b.At)];

    public static double Total(IReadOnlyList<PageBand> bands)
    {
        var sum = 0.0;
        foreach (var b in bands) sum += b.H;
        return sum;
    }

    /// <summary>
    /// 原始坐标 → 页面坐标：加上它上方所有空白带的高度。
    /// </summary>
    public static double ToPageY(IReadOnlyList<PageBand> bands, double baseY)
    {
        var y = baseY;
        foreach (var b in bands)
            if (b.At <= baseY) y += b.H;
        return y;
    }

    /// <summary>
    /// 页面坐标 → 原始坐标（导出 / 取 PDF 区域时用）。
    /// 正好落在某条空白带**里面**的点（用户在插出来的空白上写的字）压到那条带的起点，
    /// 因为原 PDF 上没有这块地方。
    /// </summary>
    public static double ToBaseY(IReadOnlyList<PageBand> bands, double pageY)
    {
        var y = pageY;
        var acc = 0.0;

        foreach (var b in bands)
        {
            var start = b.At + acc;      // 这条带在页面坐标里的起点
            if (y < start) break;
            if (y < start + b.H) return b.At;   // 落在空白带里 → 压到带子起点

            y -= b.H;
            acc += b.H;
        }

        return y;
    }

    /// <summary>这条带在页面坐标里的起点（上沿）。</summary>
    public static double PageStartOf(IReadOnlyList<PageBand> bands, PageBand band)
    {
        var acc = 0.0;
        foreach (var b in bands)
        {
            if (ReferenceEquals(b, band)) break;
            if (b.At <= band.At) acc += b.H;
        }
        return band.At + acc;
    }
}
