using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using FocusNote.Services;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace FocusNote;

/// <summary>
/// PDF 选区取图（0.9.19 第一步）。
///
/// <para>
/// 目标链路是「套索圈住 PDF 里的题 → 出图 → 发给 AI 解题 → 答案贴回题目旁边」。
/// 这一步只做第一半：把圈中的区域渲成一张干净的 PNG 落到桌面，用来验证
/// 坐标映射对不对、字糊不糊。**还没接任何网络**。
/// </para>
///
/// <para>
/// 为什么这里不用截屏：手写墨迹在合成层，<c>RenderTargetBitmap</c> 抓不到；
/// 而 PDF 页面本身是 pdfium 画上去的，<see cref="PdfTileRenderer.Render"/>
/// 本来就是"按矩形渲染"的实现（1600% 放大补丁用的就是它），
/// 把套索框换算成它的几个参数就行，不需要新写一套绘制。
/// </para>
///
/// <para>
/// 这一版故意**只渲 PDF 本身、不叠加手写批注**：
/// 一来学生潦草的字压在题干上会把识别搅乱，二来只看印刷内容结果可复现。
/// 想连着批注一起给 AI 看，后面再加开关。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>送进模型的长边像素。DeepSeek 那边会把图缩到约 1300×1300，再多也是白给。</summary>
    private const double AiCropLongEdge = 1400;

    /// <summary>
    /// 送图前往外放多少 DIP。
    ///
    /// 实测踩到的：圈选框的左边正好压在正文第一个字上，取出来的图把「闭」字切掉了半个。
    /// 手圈永远带零点几毫米的误差，与其要求用户圈得准，不如取图时自己多带一圈 ——
    /// 模型对多余的边角内容是能自己忽略的，对被切掉的字却无能为力。
    /// 18 DIP 约等于一个正文字宽，圈偏一个字的量也能救回来。
    /// </summary>
    private const double AiCropPad = 18;

    /// <summary>
    /// 把当前套索圈中的 PDF 区域渲成 PNG 落到指定路径。
    /// 取图是整条 AI 链路的地基：坐标偏一点，模型就把题认错。
    /// </summary>
    /// <returns>输出图片的像素宽高。</returns>
    /// <exception cref="InvalidOperationException">当前没有圈中 PDF 区域。</exception>
    private async Task<(int W, int H)> RenderSelectionToPngAsync(string outPath)
    {
        if (_lassoOwner is not { } page || _lassoPdfRegion is not { } raw)
            throw new InvalidOperationException("当前没有圈中 PDF 区域。");

        if (PdfOfPage(page) is not { } doc)
            throw new InvalidOperationException("这一页不是 PDF 页。");

        // 圈选框是「页面坐标」，渲染器要的是「原纸坐标」：
        //   · 1.1.0 的页面留白：先把 (L, T) 减掉；
        //   · 老的空白书写区：再按带子的映射压回原纸。
        // 少做一步取出来的图就整体偏一截（AI 会把题号认错）。
        var regionX = raw.Left - page.Margin.L;
        var pageTop0 = raw.Top - page.Margin.T;
        var pageBottom0 = raw.Bottom - page.Margin.T;

        var baseTop = PageBand.ToBaseY(page.Bands, pageTop0);
        var baseBottom = PageBand.ToBaseY(page.Bands, pageBottom0);

        var mapped = page.Bands.Count == 0
            ? new Rect(regionX, pageTop0, raw.Width, raw.Height)
            : new Rect(regionX, baseTop, raw.Width, Math.Max(8, baseBottom - baseTop));

        // 渲染基准也要用原纸尺寸，不然缩放比例不对
        var baseW = page.BaseW;
        var baseH = page.BaseH;

        var region = InflateClamp(mapped, AiCropPad, baseW, baseH);
        var pxPerDip = PxPerDipFor(region);

        var (w, h) = await RenderPdfRegionPngAsync(
            doc.FilePath, page.Index, baseW, baseH, region, pxPerDip, outPath);

        InkProbe.Log($"AI-CROP ok page={page.Index} " +
                     $"圈={raw.Left:F0},{raw.Top:F0} {raw.Width:F0}x{raw.Height:F0} " +
                     $"取图={region.Left:F0},{region.Top:F0} {region.Width:F0}x{region.Height:F0} " +
                     $"out={w}x{h} ppd={pxPerDip:F2} file={outPath}");

        return (w, h);
    }

    /// <summary>
    /// 调试用：把当前圈中的区域导成 PNG 到桌面。
    /// 0.9.19 的「AI」按钮走的就是这里；0.9.20 起按钮改走解题流程，
    /// 这个保留下来给自检和排查取图问题用（打印在桌面，能直接看）。
    /// </summary>
    /// <param name="silent">自检用：不弹提示框，只写日志（否则会卡在对话框上）。</param>
    private async Task CropPdfRegionForAiAsync(bool silent = false)
    {
        if (_lassoOwner is not { } page)
        {
            InkProbe.Log("AI-CROP skip 当前没有 PDF 区域选中");
            return;
        }

        var outPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            $"AI取图-p{page.Index + 1}-{DateTime.Now:MMdd-HHmmss}.png");

        try
        {
            var (w, h) = await RenderSelectionToPngAsync(outPath);

            if (silent) return;

            await ShowMessageAsync("已导出选区",
                $"图片存到桌面了：\n{Path.GetFileName(outPath)}\n\n{w} × {h} 像素");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-CROP FAIL {ex.GetType().Name} {ex.Message}");
            if (!silent) await ShowMessageAsync("导出选区失败", ex.Message);
        }
    }

    /// <summary>把矩形往四周撑开 <paramref name="pad"/>，再夹回页面内。</summary>
    private static Rect InflateClamp(Rect r, double pad, double maxW, double maxH)
    {
        var l = Math.Max(0, r.Left - pad);
        var t = Math.Max(0, r.Top - pad);
        var right = Math.Min(maxW, r.Right + pad);
        var bottom = Math.Min(maxH, r.Bottom + pad);

        return new Rect(l, t, Math.Max(1, right - l), Math.Max(1, bottom - t));
    }

    /// <summary>
    /// 按区域渲一张 PNG。
    ///
    /// <paramref name="region"/> 是页内 DIP 坐标，和 <see cref="PdfTileRenderer.Render"/>
    /// 要求的参数同一套单位，不需要额外换算 —— 页面显示尺寸变了（缩放）也不影响，
    /// 因为它吃的是「内容 DIP」而不是屏幕像素。
    /// </summary>
    /// <returns>输出图片的实际像素宽高。</returns>
    private static async Task<(int W, int H)> RenderPdfRegionPngAsync(
        string pdfPath, int pageIndex,
        double pageWidthDip, double pageHeightDip,
        Rect region, double pxPerDip, string outPath)
    {
        // pdfium 这一侧是同步阻塞的（内部 lock 串行化），必须挪到后台线程，
        // 否则圈一大块的时候界面会卡一下
        var bitmap = await Task.Run(() => PdfTileRenderer.Render(
            pdfPath, pageIndex,
            pageWidthDip, pageHeightDip,
            region.Left, region.Top, region.Width, region.Height,
            pxPerDip));

        if (bitmap is null)
            throw new InvalidOperationException("PDF 区域渲染失败（pdfium 返回空）。可能是文件已被移动或加密。");

        using (bitmap)
        {
            using var stream = File.Create(outPath);

            var encoder = await BitmapEncoder.CreateAsync(
                BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());

            // PdfTileRenderer 返回的就是 Bgra8 + Premultiplied，和编码器要的格式一致，
            // 不用再做一次 CopyTo 转换（那会多一份整图内存）
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();

            return (bitmap.PixelWidth, bitmap.PixelHeight);
        }
    }

    /// <summary>
    /// 选区该按多高的像素密度渲。
    ///
    /// 目标是长边约 <see cref="AiCropLongEdge"/> 像素：小区域自动提高密度（下限 1.5 防止糊），
    /// 大区域也不无限拉高（上限 4，因为 PdfTileRenderer 内部会按「整页 × 密度」铺虚拟画布，
    /// 密度太大它要先算一张巨大的中间位图）。
    /// </summary>
    private static double PxPerDipFor(Rect region)
    {
        var longEdge = Math.Max(region.Width, region.Height);
        if (longEdge <= 0) return 2;

        return Math.Clamp(AiCropLongEdge / longEdge, 1.5, 4.0);
    }

    /// <summary>
    /// 自检：不开界面、不圈选，直接拿一个 PDF 渲几块区域出来，验证坐标映射和清晰度。
    ///
    /// 用法：<c>FocusNote.exe --ai-crop-probe=&lt;pdf 路径&gt;</c>
    /// 产物落到 <c>%TEMP%\focusnote-ai-crop\</c>，日志打 <c>AI-CROP-PROBE</c>。
    /// 这一步验证的是「取图」这条最大的风险，套索那一半靠真机点一下验证。
    /// </summary>
    public async Task AiCropProbeForTestAsync(string pdfPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
            {
                InkProbe.Log($"AI-CROP-PROBE fail 文件不存在：{pdfPath}");
                return;
            }

            var dir = Path.Combine(Path.GetTempPath(), "focusnote-ai-crop");
            Directory.CreateDirectory(dir);

            using var doc = PdfDocument.Open(pdfPath);

            // 只测前三页：旋转页 / 横版页的几何是最容易错的地方，多测两页就够
            var pages = Math.Min(doc.PageCount, 3);

            for (var i = 0; i < pages; i++)
            {
                var (w, h) = ComputeDisplaySize(doc.Pages[i]);

                // 模拟「圈住一道题」：页面横向 84%、纵向 22% 的一块
                var region = new Rect(w * 0.08, h * 0.10, w * 0.84, h * 0.22);
                var pxPerDip = PxPerDipFor(region);
                var outPath = Path.Combine(dir, $"crop-p{i}.png");

                var (ow, oh) = await RenderPdfRegionPngAsync(
                    doc.FilePath, i, w, h, region, pxPerDip, outPath);

                InkProbe.Log($"AI-CROP-PROBE p{i} page={w:F0}x{h:F0} " +
                             $"rect={region.Left:F0},{region.Top:F0} {region.Width:F0}x{region.Height:F0} " +
                             $"out={ow}x{oh} ppd={pxPerDip:F2} file={outPath}");
            }

            InkProbe.Log("AI-CROP-PROBE done");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-CROP-PROBE FAIL {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 自检公用：打开库里第一篇 PDF 笔记，在页面上部圈出一块像题目的区域。
    /// 返回 false 表示环境不具备（库里没 PDF / 打不开）。
    /// </summary>
    private async Task<bool> PrepareAiProbeSelectionAsync()
    {
        var lib = NoteLibrary.Current;
        var pdf = lib.Notes.FirstOrDefault(n => n.IsPdf);

        // 自检一律跑在临时库上（启动时带 FOCUSNOTE_LIBRARY），空库里当然没有 PDF。
        // 这时用 FOCUSNOTE_AI_PROBE_PDF 指定一份样例，先导进去再测 ——
        // 绝不碰用户真实笔记：贴图这类自检会改笔记内容，事后再想还原很麻烦。
        if (pdf is null
            && Environment.GetEnvironmentVariable("FOCUSNOTE_AI_PROBE_PDF") is { } seed
            && File.Exists(seed))
        {
            InkProbe.Log($"AI-PROBE import seed {seed}");
            pdf = await lib.ImportPdfAsync(seed);
            await Task.Delay(1200);
        }

        if (pdf is null)
        {
            InkProbe.Log("AI-PROBE skip 库里没有 PDF 笔记");
            return false;
        }

        InkProbe.Log($"AI-PROBE open {pdf.Title} pages={pdf.PageCount}");
        await OpenEntryAsync(pdf);
        await Task.Delay(4000);

        if (_active is not { } session || session.Doc is null || session.Pages.Count == 0)
        {
            InkProbe.Log($"AI-PROBE FAIL 没打开 active={_active?.Entry.Title} " +
                         $"doc={_active?.Doc is not null}");
            return false;
        }

        var page = session.Pages[0];

        // 造一段矩形套索轨迹（页内 DIP）：模拟「圈住页面上部的一道题」。
        // 留出正常余量（人圈题时会把边界画在文字外面），不是压在字上 ——
        // 压字那种极端情况由 AiCropPad 兜，验证不放在这里。
        var l = page.W * 0.05;
        var t = page.H * 0.08;
        var r = page.W * 0.95;
        var b = page.H * 0.36;

        _lassoPoints.Clear();
        _lassoPoints.Add(new Point(l, t));
        _lassoPoints.Add(new Point(r, t));
        _lassoPoints.Add(new Point(r, b));
        _lassoPoints.Add(new Point(l, b));
        _lassoPoints.Add(new Point(l, t));   // 首尾闭合，和 LassoReleased 里的做法一致

        SelectInLasso(page);

        // 选中态下套索层要显形，否则框和按钮都画在隐藏层上，截图里什么都看不到。
        // 真实流程里这一步由工具切换/抬起手时调，自检得自己补一次。
        SyncLassoLayers();

        return true;
    }

    /// <summary>
    /// 自检：在真实 PDF 笔记上走一遍「圈选 → 出 AI 按钮 → 导出」。
    ///
    /// <para>
    /// 用库里真实存在的 PDF 笔记，而不是造一个假 PageView：套索选中依赖
    /// <c>_active</c> / <c>session.Doc</c> / <c>page.Index</c> 三者的对应关系，
    /// 假对象测不出这个对应关系对不对 —— 而它正是最容易错的地方。
    /// </para>
    ///
    /// 用法：<c>FocusNote.exe --ai-lasso-probe</c>（库里要有一篇 PDF 笔记）。
    /// </summary>
    public async Task AiLassoProbeForTestAsync()
    {
        try
        {
            if (!await PrepareAiProbeSelectionAsync()) return;

            var region = _lassoPdfRegion is { } rg
                ? $"{rg.Left:F0},{rg.Top:F0} {rg.Width:F0}x{rg.Height:F0}"
                : "null";

            // 这里同时验证「PDF 区域不该给缩放/旋转手柄」——纸上的印刷内容缩不动，
            // 给了手柄用户一拖就露馅
            InkProbe.Log($"AI-LASSO sel region={region} ai={_lassoAiButton is not null} " +
                         $"del={_lassoDeleteButton is not null} " +
                         $"scale={_lassoScaleHandle is not null} rotate={_lassoRotateHandle is not null} " +
                         $"strokes={_lassoStrokes.Count} texts={_lassoTexts.Count}");

            if (_lassoPdfRegion is null || _lassoAiButton is null)
            {
                InkProbe.Log("AI-LASSO FAIL 选中没生效");
                return;
            }

            // 走一遍按钮实际会调的那个导出（静默：不弹对话框，免得卡住自检）
            await CropPdfRegionForAiAsync(silent: true);
            InkProbe.Log("AI-LASSO done");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-LASSO FAIL {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 0.9.84 自检（1.2.15 改为共存）：PDF 页上写过字以后再圈字，
    /// AI 解题和墨迹的移动/缩放/旋转必须**同时可用**。
    ///
    /// <para>先借 AI-LASSO 的公用入口打开一篇真实 PDF 笔记，再往第一页塞一条
    /// 临时墨迹、圈住它，核对选中项与手柄。临时墨迹检查完就摘掉，不动存档。</para>
    /// </summary>
    public async Task PdfInkLassoProbeForTestAsync()
    {
        try
        {
            if (!await PrepareAiProbeSelectionAsync()) return;

            var session = _active!;
            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            if (page.Container is not { } container)
            {
                InkProbe.Log("PDF-INK-LASSO FAIL 没有墨迹容器");
                return;
            }

            ClearLasso();

            // 在「题目区」正中造一条临时笔迹，模拟用户写在 PDF 上的字
            var cx = page.W * 0.5;
            var cy = page.H * 0.2;
            var builder = new Windows.UI.Input.Inking.InkStrokeBuilder();
            var attrs = new Windows.UI.Input.Inking.InkDrawingAttributes
            {
                Color = Windows.UI.Color.FromArgb(255, 0, 0, 0),
                Size = new Size(4, 4),
                IgnorePressure = true
            };
            builder.SetDefaultDrawingAttributes(attrs);
            var points = new List<Windows.UI.Input.Inking.InkPoint>
            {
                new(new Point(cx - 60, cy - 8), 0.5f),
                new(new Point(cx - 20, cy + 6), 0.5f),
                new(new Point(cx + 20, cy - 6), 0.5f),
                new(new Point(cx + 60, cy + 8), 0.5f)
            };
            var temp = builder.CreateStrokeFromInkPoints(points, System.Numerics.Matrix3x2.Identity);
            container.AddStrokes(new[] { temp });

            // 圈住这条临时笔迹（首尾闭合，和真实抬手一致）
            _lassoPoints.Clear();
            _lassoPoints.Add(new Point(cx - 90, cy - 40));
            _lassoPoints.Add(new Point(cx + 90, cy - 40));
            _lassoPoints.Add(new Point(cx + 90, cy + 40));
            _lassoPoints.Add(new Point(cx - 90, cy + 40));
            _lassoPoints.Add(new Point(cx - 90, cy - 40));

            SelectInLasso(page);
            SyncLassoLayers();

            var region = _lassoPdfRegion is { } rg
                ? $"{rg.Left:F0},{rg.Top:F0} {rg.Width:F0}x{rg.Height:F0}"
                : "null";
            // 1.2.15：PDF 区域与真内容共存 —— 圈里有墨迹时 AI 解题按钮和
            // 移动/缩放/旋转手柄必须同时都在，不能二选一。
            var ok = _lassoStrokes.Count > 0 && _lassoPdfRegion is not null
                     && _lassoAiButton is not null && _lassoScaleHandle is not null
                     && _lassoRotateHandle is not null;

            InkProbe.Log($"PDF-INK-LASSO {(ok ? "PASS" : "FAIL")} strokes={_lassoStrokes.Count} "
                         + $"region={region} ai={_lassoAiButton is not null} "
                         + $"scale={_lassoScaleHandle is not null} rotate={_lassoRotateHandle is not null} "
                         + $"del={_lassoDeleteButton is not null}");

            ClearLasso();
            RemoveStrokes(container, new List<Windows.UI.Input.Inking.InkStroke> { temp });
        }
        catch (Exception ex)
        {
            InkProbe.Log($"PDF-INK-LASSO FAIL {ex.GetType().Name} {ex.Message}");
        }
    }
}
