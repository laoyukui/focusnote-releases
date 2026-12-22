using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace FocusNote.Services;

/// <summary>一笔墨迹的"纯数据"形态，脱离 WinRT 对象，便于丢到后台线程绘制。</summary>
public sealed class StrokeData
{
    public List<(double X, double Y)> Points { get; } = [];

    /// <summary>
    /// 每个点处的实际线宽（DIP），与 Points 一一对应。
    /// 空列表表示等宽线（荧光笔、圆珠笔这类不读压感的笔）。
    /// </summary>
    public List<double> Widths { get; } = [];

    public uint Argb { get; init; }
    public double Width { get; init; }
    public bool IsHighlighter { get; init; }

    /// <summary>有压感的笔（钢笔 / 书法笔）：导出时按每点线宽填充变宽多边形。</summary>
    public bool VariableWidth { get; init; }
}

public sealed class PageInkData
{
    public List<StrokeData> Strokes { get; } = [];

    /// <summary>美化后的文字对象。导出时用 PDF 的文字对象画，放大不糊、还能选中。</summary>
    public List<TextData> Texts { get; } = [];

    /// <summary>插入的图片。画在纸面底纹之上、墨迹之下，和屏幕上的层序一致。</summary>
    public List<ImageData> Images { get; } = [];

    /// <summary>
    /// 这一页在原文档里的页号（0 起）。
    ///
    /// <para>
    /// 0.9.89「导出选中页」之前，输出第几页就等于源 PDF 第几页，所以页号一直靠
    /// <c>List</c> 下标隐式表达。只导 1、4、6 页时下标变成 0、1、2，
    /// 再拿下标当源页号就会把原第 4 页导成第 2 页 —— 所以必须显式记下来。
    /// 默认 -1 表示"没有指定"，老调用方（缩略图只导第 0 页）不受影响。
    /// </para>
    /// </summary>
    public int SourcePageIndex { get; set; } = -1;

    /// <summary>
    /// 该页在界面上显示时的尺寸（DIP），墨迹坐标以此为单位。
    /// 1.1.0 起**含四边留白**（= 原纸 + 左 + 右），所以纸面上的东西一律按这个比例换算。
    /// </summary>
    public double DisplayWidth { get; set; }

    /// <summary>
    /// 该页**当前**的显示高度（DIP）——插了空白书写区的话，比
    /// <see cref="BaseDisplayHeight"/> 长出各带之和。
    /// </summary>
    public double DisplayHeight { get; set; }

    /// <summary>插空白 / 加留白之前（原纸）的显示高度（DIP）。原 PDF 内容就画这么高。</summary>
    public double BaseDisplayHeight { get; set; }

    /// <summary>原纸宽度（DIP，不含四边留白）。原 PDF 内容就画这么宽。</summary>
    public double BaseDisplayWidth { get; set; }

    /// <summary>左边 / 上边留白（DIP）：原页要按这个偏移贴到新纸上。</summary>
    public double MarginL { get; set; }
    public double MarginT { get; set; }

    /// <summary>
    /// 下边留白（DIP）。1.1.0 加它是为了让「原纸那一块」能算出来：
    /// 原纸高 = <see cref="DisplayHeight"/> - <see cref="MarginT"/> - <see cref="MarginB"/>
    /// —— 减去上下留白，剩下的正好是原纸 + 旧空白带。留白区要刷白纸，
    /// 就得知道这块区域到哪儿为止。
    /// </summary>
    public double MarginB { get; set; }

    /// <summary>这一页插入的空白书写区（原始坐标 + 高度，DIP）。没有就是空表。</summary>
    public List<PageBand> Bands { get; } = [];
}

/// <summary>一张插入图片（脱离 XAML 对象的形态）。几何与 ImageObject 完全一致：中心点 + 尺寸 + 旋转角。</summary>
public sealed class ImageData
{
    public string Path { get; init; } = "";
    public double X { get; init; }
    public double Y { get; init; }
    public double W { get; init; }
    public double H { get; init; }
    public double Angle { get; init; }

    public static ImageData From(ImageObject o) => new()
    {
        Path = o.FullPath,
        X = o.X,
        Y = o.Y,
        W = o.W,
        H = o.H,
        Angle = o.Angle
    };
}

/// <summary>一段美化文字（脱离 XAML 对象的形态）。</summary>
public sealed class TextData
{
    public string Text { get; init; } = "";
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double FontSize { get; init; }
    public string Font { get; init; } = "STKaiti";
    public uint Argb { get; init; }

    public static TextData From(TextObject t) => new()
    {
        Text = t.Text,
        X = t.X,
        Y = t.Y,
        Width = t.Width,
        FontSize = t.FontSize,
        Font = BeautifyFonts.Resolve(t.Font),
        Argb = t.Argb
    };
}

public static class PdfExporter
{
    /// <summary>
    /// 把墨迹叠加回 PDF。
    ///
    /// 不用「打开原文档直接在页上画」，因为那样必须把坐标反算回未旋转的页面空间，
    /// PDFsharp 1.50 在 /Rotate 页上对此处理不干净（实测色块会错位）。
    ///
    /// 改为：新建一页（尺寸 = 原页的可见尺寸，不带旋转）→ 用 XPdfForm 把原页
    /// 作为矢量画进去 → 再在可见坐标系里画墨迹。旋转在贴页时已被烘焙掉，
    /// 之后所有计算都只在「看到的这张纸」上做，不需要任何旋转变换。
    /// </summary>
    public static void Export(
        string sourcePath,
        string outputPath,
        IReadOnlyList<PageInkData> pages,
        Action<int, int>? progress = null)
    {
        // PDFsharp 1.50 依赖 Windows 代码页，.NET Core 默认没注册
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 老版本库里还留着带所有者密码的 PDF：PDFium 能看，PDFsharp 一读就抛
        // "Header checksum illegal"。导出前先做一份临时干净副本给 XPdfForm 用，
        // 不动库里的原件；新导入的 PDF 已经在 NoteLibrary 入口洗过了。
        var pdfSharpSource = PdfSecuritySanitizer.PrepareForPdfSharp(sourcePath);
        try
        {
            using var output = new PdfSharp.Pdf.PdfDocument();
            // 源 PDF 只打开一次：XPdfForm 官方也推荐复用同一实例、按页切换 PageNumber。
            // 以前每页 FromFile 一次，导出几十页的讲义会反复解析同一份源文件。
            using var form = XPdfForm.FromFile(pdfSharpSource ?? sourcePath);

            for (var i = 0; i < pages.Count; i++)
            {
                var data = pages[i];

                // 选页导出时，输出第 1 页可能来自源文档第 6 页 —— 必须按记住的源页号取。
                var sourceIndex = data.SourcePageIndex >= 0 ? data.SourcePageIndex : i;

                form.PageNumber = sourceIndex + 1;

                // DIP → pt 的比例。比例只跟**原纸**走（原页的矢量宽度 / 原纸显示宽度）——
                // 纸被留白撑大或插过空白之后，DisplayWidth 已经比原纸宽了，拿它当分母会缩放错。
                var baseW = data.BaseDisplayWidth > 0 ? data.BaseDisplayWidth : data.DisplayWidth;
                var scale = baseW > 0 ? form.Width / baseW : 1;
                var baseH = data.BaseDisplayHeight > 0 ? data.BaseDisplayHeight : data.DisplayHeight;

                // 新纸 = 原纸 + 留白（+ 旧空白带），原页按 (L, T) 贴上去
                var page = output.AddPage();
                page.Width = XUnit.FromPoint(data.DisplayWidth * scale);
                page.Height = XUnit.FromPoint(data.DisplayHeight * scale);

                var pageW = page.Width.Point;
                var pageH = page.Height.Point;
                var basePtH = baseH * scale;

                using var gfx = XGraphics.FromPdfPage(page);

                if (data.Bands.Count == 0)
                {
                    // 原页内容（矢量，文字仍可选中）。留白就是「原页在纸上偏了 (L, T)」
                    gfx.DrawImage(form,
                        data.MarginL * scale,
                        data.MarginT * scale,
                        form.Width,
                        basePtH);
                }
                else
                {
                    DrawSlicedForm(gfx, form, data, pageW, basePtH, scale);
                }

                DrawImages(gfx, pages[i], pageW, pageH);
                DrawInk(gfx, pages[i], pageW, pageH);
                DrawTexts(gfx, pages[i], pageW, pageH);

                progress?.Invoke(i + 1, pages.Count);
            }

            output.Save(outputPath);
        }
        finally
        {
            PdfSecuritySanitizer.DeleteTemp(pdfSharpSource);
        }
    }

    /// <summary>
    /// 把原 PDF 页按「空白书写区」切成 n+1 段贴上（矢量，不是截图）。
    ///
    /// 和界面上的做法完全同构：段与段之间空出来的那几块就是用户插的空白。
    /// 段用 <c>SetClip</c> 裁——整页每次都画，只是画在各自的偏移位置上再裁掉多余部分。
    /// </summary>
    private static void DrawSlicedForm(
        XGraphics gfx, XPdfForm form, PageInkData data,
        double pageW, double basePtH, double scale)
    {
        var baseH = data.BaseDisplayHeight;
        if (baseH <= 0) return;

        // 1.1.0：原页在纸上不是 (0,0)，而是让出左边 / 上边留白
        var left = data.MarginL * scale;
        var offsetTop = data.MarginT * scale;
        var formW = form.Width;

        var at = 0.0;
        foreach (var band in data.Bands)
        {
            var stop = Math.Clamp(band.At, at, baseH);

            if (stop > at)
            {
                var topPt = offsetTop + PageBand.ToPageY(data.Bands, at) * scale;
                var hPt = (stop - at) * scale;

                var state = gfx.Save();
                gfx.IntersectClip(new XRect(0, topPt, pageW, hPt));
                gfx.DrawImage(form, left, topPt - at * scale, formW, basePtH);
                gfx.Restore(state);
            }

            at = stop;
        }

        if (baseH > at)
        {
            var topPt = offsetTop + PageBand.ToPageY(data.Bands, at) * scale;
            var hPt = (baseH - at) * scale;

            var state = gfx.Save();
            gfx.IntersectClip(new XRect(0, topPt, pageW, hPt));
            gfx.DrawImage(form, left, topPt - at * scale, formW, basePtH);
            gfx.Restore(state);
        }
    }

    /// <summary>空白笔记本的页尺寸（pt）：A4，和界面上的 NotePage 是同一份定义。</summary>
    public const double NotePageWidthPt = 595;
    public const double NotePageHeightPt = 842;

    /// <summary>
    /// 空白笔记本导出：没有原 PDF 可叠，自己建文档、铺纸面底纹、再画墨迹与美化文字。
    ///
    /// 纸面用矢量画（不是把界面的位图塞进去），这样打印出来线是干净的，
    /// 也不会因为底图倍率不同而糊成一片。间距 / 颜色和屏幕上的方格纸一致。
    ///
    /// <paramref name="papers"/> 是**每页各自**的纸型：用户可能把某几页改成横线纸，
    /// 导出时要和屏幕上看到的一致。条目不够的页按末尾那条（或默认网格）处理。
    ///
    /// <paramref name="tint"/> 是**整本**的纸底色（cream 米黄 / white 纯白，见 PaperTint）。
    /// <paramref name="matchScreenPaper"/> 为 true 时按屏幕纸色铺底（首页缩略图用）；
    /// 默认 false 仍按白纸导出/打印，省墨，老行为不变。
    /// </summary>
    public static void ExportNote(
        string outputPath,
        IReadOnlyList<PageInkData> pages,
        IReadOnlyList<string> papers,
        string tint,
        Action<int, int>? progress = null,
        bool matchScreenPaper = false)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        using var output = new PdfSharp.Pdf.PdfDocument();

        if (pages.Count == 0) output.AddPage();

        for (var i = 0; i < pages.Count; i++)
        {
            var data = pages[i];

            // 1.1.0：纸按**整页**尺寸出（原纸 + 四边留白 + 旧空白带），
            // 比例只跟原纸走 —— 屏幕上怎么排，纸上就怎么排。
            var baseDisplayW = data.BaseDisplayWidth > 0 ? data.BaseDisplayWidth : data.DisplayWidth;
            var s = baseDisplayW > 0 ? NotePageWidthPt / baseDisplayW : 1;

            var pageW = data.DisplayWidth > 0 ? data.DisplayWidth * s : NotePageWidthPt;
            var pageH = data.DisplayHeight > 0 ? data.DisplayHeight * s : NotePageHeightPt;

            var page = output.AddPage();
            page.Width = XUnit.FromPoint(pageW);
            page.Height = XUnit.FromPoint(pageH);

            using var gfx = XGraphics.FromPdfPage(page);

            // 纸是白的：PDF 页本身默认透明，不显式填白，打印机会按底色处理，
            // 有些阅读器还会显示成灰底。
            gfx.DrawRectangle(new XSolidBrush(XColors.White), 0, 0, pageW, pageH);

            // 纸型也跟着源页号走：只导 4、6 两页时，papers[0] 是第 1 页的纸型，
            // 拿输出下标取会把第 6 页导成第 1 页的方格/横线。
            var sourceIndex = data.SourcePageIndex >= 0 ? data.SourcePageIndex : i;
            var paper = sourceIndex < papers.Count ? papers[sourceIndex]
                      : papers.Count > 0 ? papers[^1]
                      : PaperKind.Grid;

            DrawPaper(gfx, paper, data, pageW, pageH, tint, matchScreenPaper);
            DrawImages(gfx, data, pageW, pageH);
            DrawInk(gfx, data, pageW, pageH);
            DrawTexts(gfx, data, pageW, pageH);

            progress?.Invoke(i + 1, pages.Count);
        }

        output.Save(outputPath);
    }

    /// <summary>按笔记本的纸张样式画底纹，和屏幕上 <c>FillPaperPixels</c> 同一套线色：
    /// 空白不画线 / 横线纸每 32 DIP 一条暖灰横线 / 方格纸 28 DIP 的暖灰网格；
    /// 不再画左侧那条淡红批改线（StarNote 的纸上没有）。
    /// <paramref name="matchScreenPaper"/> 为 false 时纸底恒为纯白（导出/打印省墨）；
    /// 为 true 时按笔记本实际纸色铺底，供首页缩略图使用，避免卡片还是白纸快照。
    ///
    /// <para>1.1.0：纸色只铺在**原纸**那一块，四边留白一律白纸（和屏幕上一致 ——
    /// 屏幕上有留白的页，底板就是纯白，纸纹只盖原纸）。</para></summary>
    private static void DrawPaper(XGraphics gfx, string paper, PageInkData ink, double pageW, double pageH,
                                  string tint, bool matchScreenPaper)
    {
        var paperTint = matchScreenPaper ? PaperTint.Clean(tint) : PaperTint.White;

        // 整页先铺白：留白区、以及空着的角落都是这张白纸
        gfx.DrawRectangle(new XSolidBrush(XColors.White), 0, 0, pageW, pageH);

        // 原纸那一块（含旧空白带）在整页里的位置与大小
        var s = ink.DisplayWidth > 0 ? pageW / ink.DisplayWidth : 1;
        var baseW = ink.BaseDisplayWidth > 0 ? ink.BaseDisplayWidth : ink.DisplayWidth;
        var baseH = Math.Max(0, ink.DisplayHeight - ink.MarginT - ink.MarginB);
        if (baseW <= 0 || baseH <= 0)
        {
            baseW = ink.DisplayWidth > 0 ? ink.DisplayWidth : pageW / (s <= 0 ? 1 : s);
            baseH = ink.DisplayHeight > 0 ? ink.DisplayHeight : pageH / (s <= 0 ? 1 : s);
        }

        var baseX = ink.MarginL * s;
        var baseY = ink.MarginT * s;
        var baseWpt = baseW * s;
        var baseHpt = baseH * s;

        // 纸底先铺：空白纸也要铺，否则「空白笔记里的空白页」导出来是一个洞
        var (tr, tg, tb) = matchScreenPaper
            ? PaperTint.LightScreenRgb(paperTint)
            : PaperTint.Rgb(paperTint);
        gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(tr, tg, tb)), baseX, baseY, baseWpt, baseHpt);

        if (paper is PaperKind.Blank) return;
        if (ink.DisplayWidth <= 0) return;

        // 线宽跟着纸面走（0.5 DIP），导出比原来细一半，和屏幕上的观感一致；
        // 再细就打印不出来，0.3pt 兜底。
        var width = Math.Max(0.3, PaperTint.LineWeightDip * s);

        // 纸面四周留白 + 等分格距，和屏幕上 FillPaperPixels 的几何完全一致
        // （基准是原纸的左上角，不是整页的左上角）
        var inset = PaperTint.PageInset * s;
        var fx0 = baseX + inset;
        var fy0 = baseY + inset;
        var fx1 = Math.Max(fx0 + 1, baseX + baseWpt - inset);
        var fy1 = Math.Max(fy0 + 1, baseY + baseHpt - inset);
        var innerW = fx1 - fx0;
        var innerH = fy1 - fy0;

        if (paper == PaperKind.Lined)
        {
            var baseStep = PaperTint.RuledStep * s;
            if (baseStep < 4) return;

            var rows = Math.Max(1, (int)Math.Round(innerH / baseStep));
            var rowStep = innerH / rows;

            var (lr, lg, lb) = PaperTint.ScreenRuledRgb(dark: false, paperTint);
            var pen = new XPen(XColor.FromArgb(lr, lg, lb), width);
            for (var i = 1; i < rows; i++)
                gfx.DrawLine(pen, fx0, fy0 + i * rowStep, fx1, fy0 + i * rowStep);

            return;
        }

        var baseGrid = PaperTint.GridStep * s;
        if (baseGrid < 4) return;

        var cols = Math.Max(1, (int)Math.Round(innerW / baseGrid));
        var rowsG = Math.Max(1, (int)Math.Round(innerH / baseGrid));
        var stepX = innerW / cols;
        var stepY = innerH / rowsG;

        var (gr, gg, gb) = PaperTint.ScreenGridRgb(dark: false, paperTint);
        var gridPen = new XPen(XColor.FromArgb(gr, gg, gb), width);

        // 首尾两条就是边框（和内部同色同粗），不再单独加深
        for (var j = 0; j <= rowsG; j++)
            gfx.DrawLine(gridPen, fx0, fy0 + j * stepY, fx1, fy0 + j * stepY);

        for (var i = 0; i <= cols; i++)
            gfx.DrawLine(gridPen, fx0 + i * stepX, fy0, fx0 + i * stepX, fy1);
    }

    /// <summary>
    /// 画插入的图片。
    ///
    /// 每张图单独一段「平移 → 旋转 → 以中心为原点画」，和界面上的
    /// Canvas.Left/Top + RenderTransformOrigin=0.5 是同一套几何，
    /// 所以屏幕上转多少度、导出就是多少度。
    ///
    /// 单张图读不出来（文件被删、格式不认识）就跳过这一张：
    /// 一张图缺了能看出来，整份导出崩掉就没法用了。
    /// </summary>
    private static void DrawImages(XGraphics gfx, PageInkData ink, double pageW, double pageH)
    {
        if (ink.Images.Count == 0) return;
        if (ink.DisplayWidth <= 0 || ink.DisplayHeight <= 0) return;

        var s = pageW / ink.DisplayWidth;

        foreach (var image in ink.Images)
        {
            if (image.W <= 0 || image.H <= 0) continue;

            try
            {
                using var ximg = XImage.FromFile(image.Path);

                gfx.Save();
                try
                {
                    gfx.TranslateTransform(image.X * s, image.Y * s);
                    if (image.Angle != 0) gfx.RotateTransform(image.Angle);

                    gfx.DrawImage(ximg,
                        -image.W * s / 2, -image.H * s / 2,
                        image.W * s, image.H * s);
                }
                finally
                {
                    gfx.Restore();
                }
            }
            catch
            {
                // 这张图没了就算了
            }
        }
    }

    private static void DrawInk(XGraphics gfx, PageInkData ink, double pageW, double pageH)
    {
        if (ink.Strokes.Count == 0) return;
        if (ink.DisplayWidth <= 0 || ink.DisplayHeight <= 0) return;

        // DIP → pt：按"所见页面"等比换算，这是唯一需要的变换
        var sx = pageW / ink.DisplayWidth;
        var sy = pageH / ink.DisplayHeight;

        gfx.Save();
        try
        {
            foreach (var stroke in ink.Strokes)
            {
                if (stroke.Points.Count == 0) continue;

                var points = new XPoint[stroke.Points.Count];
                for (var i = 0; i < stroke.Points.Count; i++)
                {
                    points[i] = new XPoint(stroke.Points[i].X * sx, stroke.Points[i].Y * sy);
                }

                var width = Math.Max(0.4, stroke.Width * (sx + sy) / 2);

                // 有压感的笔走变宽填充：按每个点的线宽生成上下边沿，
                // 填成封闭多边形。这样导出的 PDF 里也能看到起笔粗、行笔细的变化
                // （否则书法笔导出后会退化成一条等粗线，屏幕上的效果全丢）。
                if (stroke.VariableWidth && stroke.Widths.Count == stroke.Points.Count
                    && points.Length >= 2)
                {
                    var w = new double[points.Length];
                    for (var i = 0; i < points.Length; i++)
                        w[i] = Math.Max(0.3, stroke.Widths[i] * (sx + sy) / 2);

                    // PDFsharp 1.50：填充走 DrawPolygon/DrawEllipse（Fill* 是 6.x 的命名），
                    // 且 XBrush / XPen 不带 IDisposable，不用 using。
                    var brush = new XSolidBrush(ToXColor(stroke.Argb, stroke.IsHighlighter));
                    FillVariableStroke(gfx, brush, points, w);
                    continue;
                }

                var pen = new XPen(ToXColor(stroke.Argb, stroke.IsHighlighter), width)
                {
                    LineCap = XLineCap.Round,
                    LineJoin = XLineJoin.Round
                };

                try
                {
                    if (points.Length >= 3) gfx.DrawCurve(pen, points);
                    else if (points.Length == 2) gfx.DrawLine(pen, points[0], points[1]);
                    else gfx.DrawEllipse(pen, points[0].X - width / 2, points[0].Y - width / 2, width, width);
                }
                catch
                {
                    // 极少数退化曲线（点全重合）会让 DrawCurve 抛异常，退化成折线
                    gfx.DrawLines(pen, points);
                }
            }
        }
        finally
        {
            gfx.Restore();
        }
    }

    /// <summary>
    /// 画美化后的文字。
    ///
    /// 不把文字转成笔画路径再描：汉字笔画密集，描边会变空心字，扫描填充又有横纹。
    /// 直接写 PDF 的文字对象，导出后还能选中、放大不糊。
    /// 中文字体嵌入在 PDFsharp 1.50 上偶尔会失败（.ttc、非 TTF 轮廓），
    /// 所以每段单独 try——一段失败只是这一段不出字，不会让整份导出崩掉。
    /// </summary>
    private static void DrawTexts(XGraphics gfx, PageInkData ink, double pageW, double pageH)
    {
        if (ink.Texts.Count == 0) return;
        if (ink.DisplayWidth <= 0 || ink.DisplayHeight <= 0) return;

        var s = pageW / ink.DisplayWidth;

        foreach (var t in ink.Texts)
        {
            try
            {
                var font = new XFont(t.Font, Math.Max(1, t.FontSize * s), XFontStyle.Regular,
                    new XPdfFontOptions(PdfFontEncoding.Unicode));

                var brush = new XSolidBrush(ToXColor(t.Argb, false));
                var rect = new XRect(t.X * s, t.Y * s,
                    Math.Max(1, t.Width * s), Math.Max(1, t.FontSize * s));

                gfx.DrawString(t.Text, font, brush, rect, XStringFormats.CenterLeft);
            }
            catch
            {
                // 字体不可嵌入（或 GDI 里找不到这个字体名）：这一段跳过
            }
        }
    }

    /// <summary>
    /// 按每点线宽把一笔填成变宽多边形：
    /// 路径两侧各偏移半个线宽得到上下边沿，两端补圆头。
    /// </summary>
    private static void FillVariableStroke(XGraphics gfx, XBrush brush,
                                           XPoint[] points, double[] widths)
    {
        var n = points.Length;

        // 每个点的法线方向：取前后两段差分的平均，端点用单侧
        var normals = new double[n][];
        for (var i = 0; i < n; i++)
        {
            double dx, dy;
            if (i == 0)
            {
                dx = points[1].X - points[0].X;
                dy = points[1].Y - points[0].Y;
            }
            else if (i == n - 1)
            {
                dx = points[n - 1].X - points[n - 2].X;
                dy = points[n - 1].Y - points[n - 2].Y;
            }
            else
            {
                dx = points[i + 1].X - points[i - 1].X;
                dy = points[i + 1].Y - points[i - 1].Y;
            }

            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9)
            {
                // 两点重合：沿用上一个点的法线，实在没有就指向右上
                normals[i] = i > 0 ? normals[i - 1] : [0.7071, -0.7071];
            }
            else
            {
                normals[i] = [-dy / len, dx / len];
            }
        }

        // 上边沿正序 + 下边沿倒序，围成封闭多边形
        var poly = new XPoint[n * 2];
        for (var i = 0; i < n; i++)
        {
            var hw = widths[i] / 2;
            poly[i] = new XPoint(points[i].X + normals[i][0] * hw,
                                 points[i].Y + normals[i][1] * hw);
            poly[n * 2 - 1 - i] = new XPoint(points[i].X - normals[i][0] * hw,
                                             points[i].Y - normals[i][1] * hw);
        }

        try
        {
            gfx.DrawPolygon(brush, poly, XFillMode.Alternate);
        }
        catch
        {
            // 退化多边形（几乎零长度）时 DrawPolygon 可能抛异常，退化成折线
            var color = brush is XSolidBrush solid ? solid.Color : XColors.Black;
            var pen = new XPen(color, widths[0]) { LineCap = XLineCap.Round };
            gfx.DrawLines(pen, points);
        }

        // 两端圆头（PDFsharp 1.50 里填充同样走 DrawEllipse）
        gfx.DrawEllipse(brush,
            points[0].X - widths[0] / 2, points[0].Y - widths[0] / 2,
            widths[0], widths[0]);
        gfx.DrawEllipse(brush,
            points[n - 1].X - widths[n - 1] / 2, points[n - 1].Y - widths[n - 1] / 2,
            widths[n - 1], widths[n - 1]);
    }

    private static XColor ToXColor(uint argb, bool highlighter)
    {
        // 0.9.54：深色主题下屏幕墨迹是暖白，但导出永远白纸黑字。
        // 这里是所有导出颜色（笔迹 + 美化文字）的唯一入口，归一一次最稳妥。
        argb = InkTheme.CanonicalArgb(argb);

        var a = (byte)(argb >> 24);
        var r = (byte)(argb >> 16);
        var g = (byte)(argb >> 8);
        var b = (byte)argb;

        // 荧光笔在 PDF 里没有原生 multiply 混合，用降低不透明度近似；
        // 但保持足够可见，太小会看不出覆盖效果。
        if (highlighter) a = Math.Min(a, (byte)110);

        return XColor.FromArgb(a, r, g, b);
    }
}
