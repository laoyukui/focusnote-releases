using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace FocusNote.Views;

/// <summary>
/// 首页卡片区的面板（0.9.49 起替代原来的 WrapPanel），两种排法：
///
/// <list type="bullet">
///   <item>
///     <b>等宽列</b>（默认，<see cref="FixedItemWidth"/> = 0）：
///     按可用宽度算出能放几列，再把宽度平均分下去。文件夹卡和横条文件卡走这条 ——
///     横条卡必须把整行分满，否则右边永远空一大片。
///   </item>
///   <item>
///     <b>固定宽流式</b>（<see cref="FixedItemWidth"/> &gt; 0）：
///     每张卡按自己的尺寸排、排满一行就换行，和 WrapPanel 一样。
///     网格视图最后一层的 A4 封面卡（168×206）走这条 —— 封面卡不能被拉宽，
///     拉宽就不是 A4 比例了。
///   </item>
/// </list>
/// </summary>
public sealed class CardGridPanel : Panel
{
    /// <summary>理想列宽。列数 = 可用宽能放下几个「这么宽」的格子。</summary>
    public double TargetColumnWidth { get; set; } = 400;

    /// <summary>列宽下限：算出比这个还窄，就少放一列，宁可列变宽也不要挤成一条。</summary>
    public double MinColumnWidth { get; set; } = 300;

    /// <summary>
    /// &gt; 0 时切成「固定宽流式」：按这个宽度测量每张卡，排满一行换行，
    /// 卡片宽度不再被拉伸。用于 A4 封面卡。
    /// </summary>
    public double FixedItemWidth { get; set; }

    public double HorizontalSpacing { get; set; } = 14;
    public double VerticalSpacing { get; set; } = 14;

    private static bool IsUsable(double width)
        => !double.IsInfinity(width) && !double.IsNaN(width) && width > 0;

    /// <summary>按可用宽度算列数与列宽。宽度拿不到（Infinity/NaN）时按目标列宽单列排。</summary>
    private (int Columns, double ColumnWidth) Solve(double available)
    {
        if (!IsUsable(available)) return (1, TargetColumnWidth);

        var columns = Math.Max(1,
            (int)Math.Floor((available + HorizontalSpacing) / (TargetColumnWidth + HorizontalSpacing)));

        // 列多到每列比下限还窄，就减列（宁可少放几列，也别瘦成一条）
        while (columns > 1
               && (available - HorizontalSpacing * (columns - 1)) / columns < MinColumnWidth)
        {
            columns--;
        }

        return (columns, (available - HorizontalSpacing * (columns - 1)) / columns);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (FixedItemWidth > 0) return MeasureFlow(availableSize);
        return MeasureColumns(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (FixedItemWidth > 0) return ArrangeFlow(finalSize);
        return ArrangeColumns(finalSize);
    }

    // ---------- 等宽列 ----------

    private Size MeasureColumns(Size availableSize)
    {
        var (columns, columnWidth) = Solve(availableSize.Width);

        double y = 0, rowHeight = 0;
        var col = 0;

        foreach (var child in Children)
        {
            var span = SpanOf(child, columns);
            if (col > 0 && col + span > columns)
            {
                y += rowHeight + VerticalSpacing;
                rowHeight = 0;
                col = 0;
            }

            var width = columnWidth * span + HorizontalSpacing * (span - 1);
            child.Measure(new Size(width, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            col += span;

            if (col >= columns)
            {
                y += rowHeight + VerticalSpacing;
                rowHeight = 0;
                col = 0;
            }
        }

        // 最后一行没排满也要算进来（排满时上一轮已经把这一行算过了，不再多加一个行间距）
        if (col > 0) y += rowHeight;

        return new Size(availableSize.Width, y);
    }

    private Size ArrangeColumns(Size finalSize)
    {
        var (columns, columnWidth) = Solve(finalSize.Width);

        double y = 0, rowHeight = 0;
        var col = 0;

        foreach (var child in Children)
        {
            var span = SpanOf(child, columns);
            if (col > 0 && col + span > columns)
            {
                y += rowHeight + VerticalSpacing;
                rowHeight = 0;
                col = 0;
            }

            var width = columnWidth * span + HorizontalSpacing * (span - 1);
            var height = child.DesiredSize.Height;

            child.Arrange(new Rect(col * (columnWidth + HorizontalSpacing), y, width, height));

            rowHeight = Math.Max(rowHeight, height);
            col += span;

            if (col >= columns)
            {
                y += rowHeight + VerticalSpacing;
                rowHeight = 0;
                col = 0;
            }
        }

        return finalSize;
    }

    /// <summary>首页「继续上次」主卡跨两列；只有一列可用时退回占一列。</summary>
    private static int SpanOf(UIElement child, int columns)
        => columns > 1 && child is HomeResumeCard ? 2 : 1;

    // ---------- 固定宽流式 ----------

    private Size MeasureFlow(Size availableSize)
    {
        var limit = IsUsable(availableSize.Width) ? availableSize.Width : 100000;

        double x = 0, y = 0, rowHeight = 0;

        foreach (var child in Children)
        {
            child.Measure(new Size(FixedItemWidth, double.PositiveInfinity));
            var size = child.DesiredSize;

            if (x > 0 && x + size.Width > limit)
            {
                x = 0;
                y += rowHeight;
                rowHeight = 0;
            }

            x += size.Width;
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return new Size(limit, y + rowHeight);
    }

    private Size ArrangeFlow(Size finalSize)
    {
        double x = 0, y = 0, rowHeight = 0;

        foreach (var child in Children)
        {
            var size = child.DesiredSize;

            if (x > 0 && x + size.Width > finalSize.Width)
            {
                x = 0;
                y += rowHeight;
                rowHeight = 0;
            }

            child.Arrange(new Rect(x, y, size.Width, size.Height));
            x += size.Width;
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return finalSize;
    }
}
