using Windows.UI.Input.Inking;

namespace FocusNote.Services;

/// <summary>
/// 首页文件卡用的「首页缩略图」生成器。
///
/// <para>
/// PDF 直接复用 <see cref="NoteLibrary.EnsurePdfThumbAsync"/>（PDFium 渲第一页）；
/// 手写笔记没有现成的页面位图，走的是「存档 → 单页 PDF → PNG」这条路：
/// 先解出第一页的墨迹 / 文字 / 图片，用 <see cref="PdfExporter.ExportNote"/> 把纸面
/// 和这些内容画成一页临时 PDF，再让 PDFium 把这一页渲成 PNG。
/// 好处是底纹、笔锋、颜色全部复用导出那套代码，缩略图和导出结果一致，
/// 不用再抄一份 Skia 绘制逻辑；代价只是每本笔记第一次生成时多花一两百毫秒，
/// 之后 PNG 一直在 thumbs/ 里，翻首页只是解码一张小图。
/// </para>
///
/// <para>
/// ⚠️ ISF 解码和 InkStroke 读点必须留在 UI 线程（和 PDF 批注缩略图同一条规矩），
/// PDF 导出 / PDFium 渲染才丢到后台线程。
/// </para>
/// </summary>
public static class NoteThumbRenderer
{
    /// <summary>缩略图像素宽。卡片显示宽 168 DIP，200% 缩放下需要 336px，留余量。</summary>
    public const int ThumbPixelWidth = 420;

    /// <summary>空白笔记的页宽（DIP），和 MainWindow.NotePage 一致。</summary>
    private const double PageWidthDip = 660;

    /// <summary>空白笔记的页高（DIP）：595×842 的 A4 比例。</summary>
    private const double PageHeightDip = PageWidthDip * 842.0 / 595.0;

    /// <summary>抽稀步长。缩略图只有 168 DIP 宽，过密的点对观感没贡献。</summary>
    private const double InkStep = 1.0;

    private static readonly InkStrokeContainer InkDecoder = new();

    /// <summary>
    /// 确保这本笔记有首页缩略图，返回 PNG 绝对路径；失败返回 null（卡片回落到色块）。
    /// </summary>
    public static async Task<string?> EnsureAsync(NoteEntry entry, int pixelWidth = ThumbPixelWidth)
    {
        var library = NoteLibrary.Current;
        var target = Path.Combine(library.ThumbsDir, entry.Id + ".png");

        if (File.Exists(target))
        {
            if (entry.ThumbFile != $"thumbs/{entry.Id}.png")
            {
                entry.ThumbFile = $"thumbs/{entry.Id}.png";
                library.Save();
            }
            return target;
        }

        if (entry.IsPdf)
            return await library.EnsurePdfThumbAsync(entry, pixelWidth);

        return await EnsureNoteAsync(entry, target, pixelWidth);
    }

    private static async Task<string?> EnsureNoteAsync(NoteEntry entry, string target, int pixelWidth)
    {
        NoteStore.NoteFile? file;
        try
        {
            file = NoteStore.Load(entry.Id);
        }
        catch
        {
            return null;
        }

        if (file is null || file.Count == 0) return null;

        // 1.1.0：有留白的页，缩略图也得按「整页」出，不然笔迹会挤在原纸那一块的左上角。
        // 旧空白带（Bands）也算进整页高度里，和存储 / 屏幕上的口径一致。
        var margin = file.Margins.Count > 0 ? file.Margins[0] : PageMargin.None;
        var bandTotal = file.Bands.Count > 0 ? PageBand.Total(file.Bands[0]) : 0;

        var data = new PageInkData
        {
            DisplayWidth = PageWidthDip + margin.SumX,
            DisplayHeight = PageHeightDip + margin.SumY + bandTotal,
            BaseDisplayWidth = PageWidthDip,
            BaseDisplayHeight = PageHeightDip,
            MarginL = margin.L,
            MarginT = margin.T,
            MarginB = margin.B
        };

        if (file.Bands.Count > 0)
            data.Bands.AddRange(file.Bands[0]);

        var texts = file.Texts.Count > 0 ? file.Texts[0] : [];
        foreach (var t in texts) data.Texts.Add(TextData.From(t));

        var images = file.Images.Count > 0 ? file.Images[0] : [];
        foreach (var img in images)
            if (!string.IsNullOrEmpty(img.NoteId)) data.Images.Add(ImageData.From(img));

        // 多图层逐层解 ISF，隐藏层跳过；这些 WinRT 调用不能挪到后台线程
        try
        {
            if (file.Layers.Count > 0)
            {
                foreach (var layer in file.Layers[0])
                {
                    if (!layer.Visible || layer.Ink is not { Length: > 0 }) continue;

                    await InkSerializer.LoadAsync(InkDecoder, layer.Ink);
                    foreach (var stroke in InkDecoder.GetStrokes())
                        if (ToStrokeData(stroke, InkStep) is { } sd)
                            data.Strokes.Add(sd);
                    InkDecoder.Clear();
                }
            }
            else if (file.Pages.Count > 0)
            {
                // v1~v3 的老存档只有每页一份 ISF
                await InkSerializer.LoadAsync(InkDecoder, file.Pages[0]);
                foreach (var stroke in InkDecoder.GetStrokes())
                    if (ToStrokeData(stroke, InkStep) is { } sd)
                        data.Strokes.Add(sd);
                InkDecoder.Clear();
            }
        }
        catch
        {
            InkDecoder.Clear();
            return null;
        }

        var paper = entry.PagePapers is { Count: > 0 } ? entry.PagePapers[0] : entry.Paper;
        var tempPdf = Path.Combine(Path.GetTempPath(), $"fnote-thumb-{entry.Id}-{Guid.NewGuid():N}.pdf");

        try
        {
            await Task.Run(() =>
            {
                // 首页缩略图按屏幕纸色渲染（米黄本就米黄），普通 PDF 导出仍走白纸省墨。
                PdfExporter.ExportNote(tempPdf, [data], [paper], entry.Tint,
                    matchScreenPaper: true);

                using var doc = PdfDocument.Open(tempPdf);
                if (doc.PageCount == 0) return;
                doc.RenderPageToPng(0, Math.Max(120, pixelWidth), null, target);
            });

            if (!File.Exists(target)) return null;

            entry.ThumbFile = $"thumbs/{entry.Id}.png";
            NoteLibrary.Current.Save();
            return target;
        }
        catch
        {
            // 单本失败不该影响首页：删半截图，下次还能重试
            try { if (File.Exists(target)) File.Delete(target); } catch { }
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
        }
    }

    /// <summary>
    /// 一笔墨迹 → 纯数据。和 MainWindow.ToStrokeData 同一套口径（压感、颜色、抽稀），
    /// 这里独立放一份是因为那边是 MainWindow 的私有方法，缩略图服务不该反过来依赖窗口。
    /// </summary>
    private static StrokeData? ToStrokeData(InkStroke stroke, double minStep)
    {
        var attributes = stroke.DrawingAttributes;
        var points = stroke.GetInkPoints();
        if (points.Count == 0) return null;

        var variable = !attributes.IgnorePressure;
        var baseWidth = (attributes.Size.Width + attributes.Size.Height) / 2;
        var color = InkTheme.Canonical(attributes.Color);

        var data = new StrokeData
        {
            Argb = (uint)(color.A << 24 | color.R << 16 | color.G << 8 | color.B),
            Width = baseWidth,
            IsHighlighter = attributes.DrawAsHighlighter,
            VariableWidth = variable
        };

        var lastX = double.NaN;
        var lastY = 0.0;
        var lastPressure = -1.0;

        foreach (var point in points)
        {
            var x = point.Position.X;
            var y = point.Position.Y;
            var pressure = Math.Clamp((double)point.Pressure, 0, 1);

            if (minStep > 0 && !double.IsNaN(lastX))
            {
                var dx = x - lastX;
                var dy = y - lastY;
                if (dx * dx + dy * dy < minStep * minStep && Math.Abs(pressure - lastPressure) < 0.15)
                    continue;
            }

            data.Points.Add((x, y));
            data.Widths.Add(variable ? baseWidth * (0.25 + 0.75 * pressure) : baseWidth);

            lastX = x;
            lastY = y;
            lastPressure = pressure;
        }

        return data.Points.Count == 0 ? null : data;
    }

    /// <summary>编辑保存后调用：内容变了，旧缩略图就该重画。</summary>
    public static void Invalidate(NoteEntry entry)
    {
        if (entry.ThumbFile is null) return;

        try
        {
            var path = entry.ThumbPath;
            if (path is not null && File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉也不影响使用：下次生成会覆盖同名文件
        }

        entry.ThumbFile = null;
    }
}
