using System;
using System.Collections.Generic;
using System.Linq;

namespace FocusNote.Services.Ink;

public readonly record struct InkBox(int Index, double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
    public double CenterY => (Top + Bottom) * 0.5;
}

/// <summary>
/// 自动美化的前置版面分组（纯几何、无 UI 依赖）：先把笔迹按视觉行聚合，再在同一行内
/// 按大水平空隙切成独立书写块。旧流程把整页交给 InkAnalyzer；只按 Y 分行又会把页面左右
/// 两块无关练习拼成一行（真实探针出现“钢钢钢笔”的错误）。行级 OCR 必须以独立书写块为输入。
/// </summary>
public static class HandwritingLayout
{
    public sealed record Block(IReadOnlyList<int> Indices, double Left, double Top, double Right, double Bottom)
    {
        public double Width => Right - Left;
        public double Height => Bottom - Top;
    }

    public static List<Block> GroupLinesAndBlocks(IReadOnlyList<InkBox> boxes,
        double lineToleranceFactor = 0.9, double horizontalGapFactor = 0.85)
    {
        var rows = new List<(List<InkBox> Items, double Center, double HeightSum)>();
        foreach (var b in boxes.OrderBy(b => b.CenterY))
        {
            var found = false;
            var best = double.MaxValue;
            var bestIndex = -1;
            for (var i = 0; i < rows.Count; i++)
            {
                var avgH = Math.Max(1.0, rows[i].HeightSum / rows[i].Items.Count);
                var tol = Math.Max(14.0, Math.Max(b.Height, avgH) * lineToleranceFactor);
                var d = Math.Abs(b.CenterY - rows[i].Center);
                if (d <= tol && d < best) { best = d; bestIndex = i; }
            }
            if (bestIndex >= 0)
            {
                var row = rows[bestIndex];
                row.Items.Add(b);
                var n = row.Items.Count;
                row.Center = (row.Center * (n - 1) + b.CenterY) / n;
                row.HeightSum += b.Height;
                rows[bestIndex] = row;
                found = true;
            }
            if (!found) rows.Add((new List<InkBox> { b }, b.CenterY, b.Height));
        }

        var blocks = new List<Block>();
        foreach (var row in rows.OrderBy(r => r.Center))
        {
            var sorted = row.Items.OrderBy(b => b.Left).ToList();
            if (sorted.Count == 0) continue;
            var heights = sorted.Select(b => b.Height).OrderBy(x => x).ToList();
            var medianH = Math.Max(4.0, heights[heights.Count / 2]);
            var gapLimit = Math.Max(12.0, medianH * horizontalGapFactor);
            var run = new List<InkBox> { sorted[0] };
            var right = sorted[0].Right;
            for (var i = 1; i < sorted.Count; i++)
            {
                var b = sorted[i];
                // 若当前块自身还很小，不要仅因一个字内部的大空隙拆开：至少累计约两个字高再判块。
                if (b.Left - right > gapLimit && Math.Abs(right - run[0].Left) > medianH * 0.9)
                {
                    blocks.Add(Make(run));
                    run = new List<InkBox> { b };
                    right = b.Right;
                }
                else
                {
                    run.Add(b);
                    if (b.Right > right) right = b.Right;
                }
            }
            blocks.Add(Make(run));
        }
        return blocks;
    }

    private static Block Make(List<InkBox> items)
    {
        var l = items.Min(b => b.Left);
        var t = items.Min(b => b.Top);
        var r = items.Max(b => b.Right);
        var btm = items.Max(b => b.Bottom);
        return new Block(items.Select(x => x.Index).ToList(), l, t, r, btm);
    }
}
