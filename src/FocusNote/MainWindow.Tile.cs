using FocusNote.Services;
using WinRT;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace FocusNote;

/// <summary>
/// 视口高清补丁（0.9.2）：PDF 页在高倍缩放下的 1:1 清晰层。
///
/// <para>
/// 原理：整页位图受 3600 像素宽上限（内存），屏幕需要的像素密度一旦超过它，画面就只是在拉伸。
/// 高倍率下视口只露出一页的很小一块——把这一块按「屏幕物理像素 1:1」单独渲一张
/// 小位图（<see cref="PdfTileRenderer"/>，第二个独立 pdfium 实例），贴在整页位图之上，
/// 1600% 时文字照样锐利。
/// </para>
///
/// <para>
/// 生命周期完全搭 <see cref="EnsurePageBitmapsCoreAsync"/> 的便车：滚动/缩放停稳后的
/// 同一次防抖刷新里补齐（渲染 35~65ms + 上传一屏 50ms 左右），平时滚动时补丁作为
/// 页面内容的一部分跟着移动，只有视口滑出已覆盖区域才重渲。
/// </para>
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// 底图欠采样到什么程度才上补丁（0.9.77 改）。
    ///
    /// <para>
    /// 老版本写死「缩放 ≥ 6.5 倍才补」，隐含假设是「600% 时整页位图仍接近 1:1」——
    /// 这只在系统缩放 100% 时成立。底图宽封顶 <c>MaxPagePixelWidth</c>=3600 px、页宽 660 DIP，
    /// 它最多只能给出 5.45 的像素密度；而屏幕需要的密度是 <c>缩放 × 系统缩放</c>。
    /// 于是在 200% 缩放的机器上，273% 就已经在拉伸了，一路糊到 650% 才被补丁救回来——
    /// 用户感受到的就是「放到 500% 反而不如 900% 清楚」。
    /// </para>
    ///
    /// <para>
    /// 现在直接比这两个密度：需要 / 能给的 &gt; 1.15 才补。1.15 是肉眼阈值，
    /// 1.0~1.1 的轻微拉伸几乎看不出来，为它多渲一张几十 MB 的补丁不值。
    /// </para>
    /// </summary>
    private const double PatchDeficitOn = 1.15;

    /// <summary>已经补上之后，欠采样掉到这个比例以下才收掉（滞回，防止临界点来回建/清）。</summary>
    private const double PatchDeficitOff = 1.05;

    /// <summary>补丁位图单边像素上限。一屏 1:1 约 2732×3240，加边距后基本到不了这。</summary>
    private const int PatchMaxPixels = 4096;

    /// <summary>补丁比视口多覆盖的部分（倍数）：纵向上下各 0.6 屏、横向左右各 0.25 屏，
    /// 让慢速滚动不至于每停一下就重渲。</summary>
    private const double PatchMarginY = 0.6;
    private const double PatchMarginX = 0.25;

    // ==================== 生命周期 ====================

    /// <summary>
    /// 给视口附近的 PDF 页补高清补丁。在 <see cref="EnsurePageBitmapsCoreAsync"/> 末尾调用。
    /// </summary>
    private async Task EnsurePagePatchesAsync(EditorSession session)
    {
        if (session.Doc is null)
        {
            ClearSessionPatches(session);   // 空白笔记没有 PDF 底图
            return;
        }

        if (!PdfTileRenderer.Available)
        {
            ClearSessionPatches(session);
            return;
        }

        // 0.9.77：门槛不再看「缩放到没到 6.5 倍」，而是看底图到底够不够密。
        //   底图能给的密度 = 3600 px / 页宽（660 DIP）≈ 5.45，与缩放无关，它已经封顶了；
        //   屏幕要的密度   = 缩放 × 系统缩放。
        // 需要 > 能给 就是欠采样，跟 6.5 无关。这样 200% 屏从 ~313%、150% 屏从 ~418%、
        // 100% 屏从 ~627% 各自接管，不会再出现「500% 糊、900% 清楚」的台阶。
        var pageDipW = session.Pages.Count > 0 ? session.Pages[0].W : 660;
        var nativeDensity = MaxPagePixelWidth / Math.Max(1.0, pageDipW);
        var needDensity = _zoom * RasterScale;
        var gate = nativeDensity *
                   (session.Pages.Any(p => p.PatchScale > 0) ? PatchDeficitOff : PatchDeficitOn);
        if (needDensity <= gate)
        {
            ClearSessionPatches(session);
            return;
        }

        // 视口在内容坐标系里的位置（PageOffset 已含顶部呼吸空间，取反就是视口左上角）
        var contentX0 = -PageOffset.X / _zoom;
        var contentY0 = -PageOffset.Y / _zoom;
        var viewW = Viewport.ActualWidth / _zoom;
        var viewH = Viewport.ActualHeight / _zoom;
        if (viewW <= 0 || viewH <= 0) return;

        var doc = session.Doc;
        var desiredScale = _zoom * RasterScale;

        // 边距按「设备像素」自适应封顶：补丁永远是视口(1+2m)倍大小，
        // 视口本身很大时必须把 m 压小，否则一张补丁就吃掉大半预算。
        var viewDevW = Math.Max(1, Viewport.ActualWidth * RasterScale);
        var viewDevH = Math.Max(1, Viewport.ActualHeight * RasterScale);
        var marginX = Math.Min(PatchMarginX, Math.Max(0, (PatchMaxPixels / viewDevW - 1) / 2));
        var marginY = Math.Min(PatchMarginY, Math.Max(0, (PatchMaxPixels / viewDevH - 1) / 2));

        // 按离视口中心远近处理，最多 3 页（正常就 1~2 页看得见）
        var targets = new List<(PageView Page, Rect Region, double Scale)>();

        foreach (var page in session.Pages)
        {
            var pageLeft = Canvas.GetLeft(page.Frame);
            if (double.IsNaN(pageLeft)) continue;

            // 插过空白书写区的页不补视口补丁（0.9.46）：补丁是按「页内局部坐标 →
            // PDF 区域」一对一映射渲出来的，而这页的底图已经被空白带切成好几段，
            // 同一个页面坐标现在对应两处不同的 PDF 位置，映射不再唯一。
            // 这类页在高倍下用整页位图看着也够，别为它再维护一套分段补丁。
            // 1.1.0 起有页面留白的页也一样：补丁是按「页内局部坐标 → PDF 区域」一对一
            // 映射渲的，页面整体被留白挪过，(L, T) 一加就不再生效。这类页在高倍下
            // 用整页位图看着也够，别为它再维护一套带偏移的补丁。
            if (page.Bands.Count > 0 || page.HasMargin)
            {
                ClearPatch(page);
                continue;
            }

            // 想覆盖的区域 = 视口（含边距）∩ 页面，转成页内局部坐标
            var left = Math.Max(pageLeft, contentX0 - marginX * viewW);
            var top = Math.Max(page.Top, contentY0 - marginY * viewH);
            var right = Math.Min(pageLeft + page.W, contentX0 + viewW * (1 + marginX));
            var bottom = Math.Min(page.Top + page.H, contentY0 + viewH * (1 + marginY));

            if (right <= left || bottom <= top)
            {
                // 视口够不着这页：补丁没用了，当场收掉
                ClearPatch(page);
                continue;
            }

            // 1:1 像素密度；区域过大（低倍 + 大边距）时等比降，保住 4096 上限
            var scale = desiredScale;
            var wPx = (right - left) * scale;
            var hPx = (bottom - top) * scale;
            var shrink = Math.Max(Math.Max(wPx, hPx) / PatchMaxPixels, 1.0);
            if (shrink > 1.0) scale /= shrink;

            // 兜底：视口大到边距被压成 0 时，补丁密度可能还不如底图（4096 上限卡住），
            // 那种情况补了反而更糊，还要白吃几十 MB —— 直接放弃，让整页位图继续兜。
            if (scale <= nativeDensity * 1.02)
            {
                ClearPatch(page);
                continue;
            }

            // 已经盖住了（覆盖区域包含所需区域、密度一致）就不重渲
            if (page.PatchScale > 0 &&
                Math.Abs(page.PatchScale - scale) < scale * 0.02 &&
                page.PatchLeft <= left + 0.5 && page.PatchTop <= top + 0.5 &&
                page.PatchLeft + page.PatchW >= right - 0.5 &&
                page.PatchTop + page.PatchH >= bottom - 0.5)
            {
                continue;
            }

            targets.Add((page, new Rect(left, top, right - left, bottom - top), scale));
        }

        var centerY = contentY0 + viewH / 2;
        targets.Sort((a, b) => Math.Abs(a.Page.Top + a.Page.H / 2 - centerY)
                              .CompareTo(Math.Abs(b.Page.Top + b.Page.H / 2 - centerY)));

        var rendered = 0;
        foreach (var (page, region, scale) in targets)
        {
            if (rendered >= 3) break;
            if (!ReferenceEquals(_active, session)) return;   // 期间切走了文档

            page.PatchRequested = true;

            try
            {
                // ⚠️ UI 元素只能在 UI 线程读。页左坐标提前取好带进后台线程，
                // 在 Task.Run 里调 Canvas.GetLeft 会直接 0x8001010E（实测）。
                var pageLeft = Canvas.GetLeft(page.Frame);
                var bmp = await Task.Run(() => PdfTileRenderer.Render(
                    doc.FilePath, page.Index,
                    page.W, page.H,
                    region.X - pageLeft, region.Y - page.Top,
                    region.Width, region.Height,
                    scale));

                page.PatchRequested = false;
                if (bmp is null) continue;   // 渲失败（文件没了等）：整页位图兜底，下次刷新再试

                // 渲染期间文档切走了：别把旧文档的补丁贴到新文档的页上
                if (!ReferenceEquals(_active, session))
                {
                    bmp.Dispose();
                    ClearPatch(page);
                    return;
                }

                EnsurePatchElement(page);
                if (page.Patch is not { } patch || page.PatchSource is null) continue;

                await page.PatchSource.SetBitmapAsync(bmp);
                bmp.Dispose();

                patch.Width = region.Width;
                patch.Height = region.Height;
                patch.Margin = new Thickness(region.X - pageLeft, region.Y - page.Top, 0, 0);
                patch.Visibility = Visibility.Visible;

                page.PatchScale = scale;
                page.PatchLeft = region.X;
                page.PatchTop = region.Y;
                page.PatchW = region.Width;
                page.PatchH = region.Height;
                rendered++;

                InkProbe.Log($"PATCH p{page.Index} w={region.Width:F0}x{region.Height:F0} " +
                             $"px={(int)(region.Width * scale)}x{(int)(region.Height * scale)} " +
                             $"zoom={_zoom:F1} dens={needDensity:F2}/{nativeDensity:F2}");
            }
            catch (Exception ex)
            {
                page.PatchRequested = false;
                InkProbe.Log($"patch fail p{page.Index}: {ex.GetType().Name} hresult=0x{ex.HResult:X8} " +
                             $"msg={ex.Message}\n{ex.StackTrace}");
            }
        }
    }

    /// <summary>补丁的 Image 元素懒建：压在整页位图之上（ZIndex 1）、图片层（5）与墨迹（10）之下。</summary>
    private void EnsurePatchElement(PageView page)
    {
        if (page.Patch is not null && page.PatchSource is not null) return;

        var source = new SoftwareBitmapSource();
        var patch = new Image
        {
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            Source = source,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed
        };
        Canvas.SetZIndex(patch, 1);
        page.Frame.Children.Add(patch);
        page.Patch = patch;
        page.PatchSource = source;
    }

    /// <summary>收掉一页的补丁（元素留着，只还资源和状态）。</summary>
    private void ClearPatch(PageView page)
    {
        page.PatchRequested = false;
        page.PatchScale = 0;
        page.PatchLeft = page.PatchTop = page.PatchW = page.PatchH = 0;

        if (page.Patch is not { } patch) return;
        patch.Visibility = Visibility.Collapsed;
        patch.Source = null;
        page.PatchSource = null;
    }

    /// <summary>收掉一整个会话的所有补丁。</summary>
    private void ClearSessionPatches(EditorSession session)
    {
        foreach (var page in session.Pages)
        {
            if (page.PatchScale > 0 || page.PatchRequested || page.PatchSource is not null)
                ClearPatch(page);
        }
    }

    /// <summary>补丁占多少原生内存（预算清理用）。没补丁时为 0。</summary>
    private long EstimatePatchBytes(PageView page)
    {
        if (page.PatchScale <= 0 || page.PatchW <= 0) return 0;
        return (long)(page.PatchW * page.PatchScale) * (long)(page.PatchH * page.PatchScale) * 4;
    }

    // ==================== 自检 ====================

/// <summary>
/// 补丁渲染正确性自检：用 PDFtoImage 渲一张整页高清图当基准，
/// 裁出几个区域，和 <see cref="PdfTileRenderer"/> 渲的同一区域逐像素比。
/// 两个路径用的是同一个版本的 PDFium，正确实现下平均差异应接近 0。
/// 需要 FOCUSNOTE_TILE_PDF 指向一个 PDF 文件。
/// </summary>
public async Task TileProbeForTestAsync()
{
    try
    {
        var path = Environment.GetEnvironmentVariable("FOCUSNOTE_TILE_PDF");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            InkProbe.Log("TILE-PROBE fail 没设 FOCUSNOTE_TILE_PDF 或文件不存在");
            return;
        }

        var doc = PdfDocument.Open(path);
        var pass = 0;
        var fail = 0;

        // 每页都测（最多 8 页）：旋转页的几何是最容易错的地方，逐页过一遍
        var pageCount = Math.Min(doc.PageCount, 8);
        for (var pageIndex = 0; pageIndex < pageCount; pageIndex++)
        {
            var info = doc.Pages[pageIndex];
            var (w, h) = ComputeDisplaySize(info);

            // 基准：整页 2000 像素宽（PDFtoImage 路径）
            using var full = doc.RenderPage(pageIndex, 2000);
            var fullScale = full.PixelWidth / w;
            var fullPx = GetPixels(full);

            var rotateHint = PdfTileRenderer.PageRotationForTest(path, pageIndex);
            InkProbe.Log($"TILE-PROBE p{pageIndex} disp={w:F0}x{h:F0} full={full.PixelWidth}x{full.PixelHeight} rotate={rotateHint}");

            async Task Compare(string name, double rx, double ry, double rw, double rh)
            {
                var fx = (int)Math.Round(rx * fullScale);
                var fy = (int)Math.Round(ry * fullScale);
                var fw = (int)Math.Round(rw * fullScale);
                var fh = (int)Math.Round(rh * fullScale);
                fx = Math.Clamp(fx, 0, full.PixelWidth - 1);
                fy = Math.Clamp(fy, 0, full.PixelHeight - 1);
                fw = Math.Clamp(fw, 1, full.PixelWidth - fx);
                fh = Math.Clamp(fh, 1, full.PixelHeight - fy);

                using var tile = PdfTileRenderer.Render(path, pageIndex, w, h, rx, ry, rw, rh, fullScale);
                if (tile is null)
                {
                    InkProbe.Log($"TILE-PROBE FAIL p{pageIndex} {name} 补丁渲染返回 null");
                    fail++;
                    return;
                }

                var tilePx = GetPixels(tile);

                double diff = 0;
                long cropSum = 0;
                var n = 0;
                for (var y = 0; y < Math.Min(fh, tile.PixelHeight); y++)
                {
                    var tileRow = y * tile.PixelWidth * 4;
                    var fullRow = ((fy + y) * full.PixelWidth + fx) * 4;
                    for (var x = 0; x < Math.Min(fw, tile.PixelWidth); x++)
                    {
                        var ti = tileRow + x * 4;
                        var fi = fullRow + x * 4;
                        diff += Math.Abs(tilePx[ti] - fullPx[fi])
                              + Math.Abs(tilePx[ti + 1] - fullPx[fi + 1])
                              + Math.Abs(tilePx[ti + 2] - fullPx[fi + 2]);
                        cropSum += fullPx[fi] + fullPx[fi + 1] + fullPx[fi + 2];
                        n += 3;
                    }
                }

                var meanDiff = diff / Math.Max(1, n);
                var meanCrop = cropSum / Math.Max(1.0, n);   // 区域亮度：全白说明裁到了空白处

                // 旋转语义 A/B：主判定失败且页面带旋转时，试「rotate=0」（即 pdfium 自动
                // 应用页面自身 /Rotate、参数只表示额外旋转）是否匹配
                if (meanDiff >= 12.0 && rotateHint > 0)
                {
                    using var alt = PdfTileRenderer.Render(path, pageIndex, w, h, rx, ry, rw, rh, fullScale, 0);
                    if (alt is not null && alt.PixelWidth == fw && alt.PixelHeight == fh)
                    {
                        var altPx = GetPixels(alt);
                        double ad = 0;
                        var an = 0;
                        for (var y = 0; y < Math.Min(fh, alt.PixelHeight); y++)
                        {
                            var tRow = y * alt.PixelWidth * 4;
                            var fRow = ((fy + y) * full.PixelWidth + fx) * 4;
                            for (var x = 0; x < Math.Min(fw, alt.PixelWidth); x++)
                            {
                                var ti = tRow + x * 4;
                                var fi = fRow + x * 4;
                                ad += Math.Abs(altPx[ti] - fullPx[fi])
                                    + Math.Abs(altPx[ti + 1] - fullPx[fi + 1])
                                    + Math.Abs(altPx[ti + 2] - fullPx[fi + 2]);
                                an += 3;
                            }
                        }

                        InkProbe.Log($"TILE-PROBE A/B p{pageIndex} {name} rotate0 meanDiff={ad / Math.Max(1, an):F2}");
                    }
                }

                var ok = meanDiff < 12.0;
                if (ok) pass++; else fail++;
                InkProbe.Log($"TILE-PROBE {(ok ? "PASS" : "FAIL")} p{pageIndex} {name} " +
                             $"meanDiff={meanDiff:F2} brightness={meanCrop:F0} " +
                             $"({fw}x{fh}px @({fx},{fy}))");

                // 失败时把两张图存下来人工对比（%TEMP%\tile_fail_*.png）
                if (!ok && tile.PixelWidth > 0)
                {
                    await SavePngAsync(tile, Path.Combine(Path.GetTempPath(), "tile_fail_tile.png"));

                    using var cropBmp = CropBitmap(fullPx, full.PixelWidth, fx, fy, fw, fh);
                    await SavePngAsync(cropBmp, Path.Combine(Path.GetTempPath(), "tile_fail_full.png"));
                }
            }

            await Compare("中心", w * 0.3, h * 0.3, w * 0.4, h * 0.4);
            await Compare("左上", 0, 0, w * 0.25, h * 0.25);
            await Compare("右下", w * 0.7, h * 0.7, w * 0.3, h * 0.3);
        }

        InkProbe.Log($"TILE-PROBE done pages={pageCount} pass={pass} fail={fail}");
        doc.Dispose();
    }
    catch (Exception ex)
    {
        InkProbe.Log("TILE-PROBE fail " + ex);
    }
}

/// <summary>
/// 真机走一遍：导入样张 → 跳到指定倍率（默认 1600%，<c>FOCUSNOTE_TILE_ZOOM=5</c> 可指定）
/// → 等补丁出现。配合外部截图脚本，用来核对「补丁到底从哪一档开始上」。
/// </summary>
public async Task TileDemoForTestAsync()
{
    try
    {
        var path = Environment.GetEnvironmentVariable("FOCUSNOTE_TILE_PDF");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            InkProbe.Log("TILE-DEMO fail 没设 FOCUSNOTE_TILE_PDF");
            return;
        }

        // 0.9.77：倍率可指定，用来验证「中等倍率也该有补丁」这条判据
        var targetZoom = 16.0;
        if (double.TryParse(Environment.GetEnvironmentVariable("FOCUSNOTE_TILE_ZOOM"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var z) &&
            z > 1.0 && z <= 16.0)
        {
            targetZoom = z;
        }

        await LoadPdfFromPathAsync(path);
        await Task.Delay(1500);

        // 确定性锚点：低清渲一遍第一页，找「居中列里最暗的区块」（文字最多的地方），
        // 滚到那里再放大——不靠猜坐标，任何样张都能锚到文字上。
        if (_active is { Pages.Count: > 0 } session && session.Doc is not null)
        {
            var p0 = session.Pages[0];
            await Task.Delay(600);

            using var probeBmp = session.Doc.RenderPage(0, 400);
            var probePx = GetPixels(probeBmp);
            var pw = probeBmp.PixelWidth;
            var ph = probeBmp.PixelHeight;
            var pxToDip = p0.W / pw;

            var blockW = Math.Max(8, pw / 6);
            var blockH = Math.Max(8, ph / 6);
            double bestDark = -1, bestCx = 0, bestCy = 0;

            for (var by = 0; by + blockH <= ph; by += blockH / 2)
            for (var bx = 0; bx + blockW <= pw; bx += blockW / 2)
            {
                // 只看居中列（放大后水平仍留在视口里的部分）
                var bcx = (bx + blockW / 2.0) * pxToDip;
                if (Math.Abs(bcx - p0.W / 2) > p0.W / 4) continue;

                long dark = 0;
                for (var y = 0; y < blockH; y += 2)
                for (var x = 0; x < blockW; x += 2)
                {
                    var i = ((by + y) * pw + bx + x) * 4;
                    dark += 765 - probePx[i] - probePx[i + 1] - probePx[i + 2];
                }

                var cx = (bx + blockW / 2.0) * pxToDip;
                var cy = (by + blockH / 2.0) * pxToDip;
                if (dark > bestDark)
                {
                    bestDark = dark;
                    bestCx = cx;
                    bestCy = cy;
                }
            }

            InkProbe.Log($"TILE-DEMO anchor content=({bestCx:F0},{bestCy:F0}) dip dark={bestDark}");

            // 滚到锚点附近，再「以锚点当前屏幕位置为 ZoomAt 锚点」放大——
            // 注意不能用视口中心当 ZoomAt 锚点：水平方向页面是居中的，
            // 用中心锚会把锚点留在原地，放大 16 倍后它早就跑出视口了（实测全白）。
            var viewContentH = Viewport.ActualHeight / _zoom;
            SetScroll(Math.Max(0, p0.Top + bestCy - viewContentH / 2));
            await Task.Delay(500);

            var contentX = Math.Max(16, (Viewport.ActualWidth - p0.W) / 2) + bestCx;
            var contentY = p0.Top + bestCy;
            var anchorX = PageOffset.X + contentX * _zoom;
            var anchorY = PageOffset.Y + contentY * _zoom;
            ZoomAt(targetZoom, new Windows.Foundation.Point(anchorX, anchorY));
        }

        await EnsurePageBitmapsAsync();

        // 等补丁出现（EnsurePagePatchesAsync 在防抖刷新里跑）
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(250);
            if (_active?.Pages.Any(p => p.PatchScale > 0) == true) break;
        }

        var patched = _active?.Pages.Count(p => p.PatchScale > 0) ?? 0;
        InkProbe.Log($"TILE-DEMO done zoom={_zoom:F1} patched={patched}");
    }
    catch (Exception ex)
    {
        InkProbe.Log("TILE-DEMO fail " + ex);
    }
}

/// <summary>从基准像素里裁一块出来（自检诊断用）。</summary>
private static unsafe SoftwareBitmap CropBitmap(byte[] src, int srcW, int fx, int fy, int fw, int fh)
{
    var crop = new SoftwareBitmap(BitmapPixelFormat.Bgra8, fw, fh, BitmapAlphaMode.Premultiplied);
    using var buf = crop.LockBuffer(BitmapBufferAccessMode.Write);
    using var rf = buf.CreateReference();
    var acc = rf.As<IMemoryBufferByteAccess>();
    acc.GetBuffer(out var raw, out var cap);

    var dst = new Span<byte>(raw, (int)cap);
    for (var y = 0; y < fh; y++)
    {
        var from = ((fy + y) * srcW + fx) * 4;
        src.AsSpan(from, fw * 4).CopyTo(dst.Slice(y * fw * 4, fw * 4));
    }

    return crop;
}

/// <summary>读出 SoftwareBitmap 的像素（Bgra8）。</summary>
private static unsafe byte[] GetPixels(SoftwareBitmap bmp)
{
    using var buffer = bmp.LockBuffer(BitmapBufferAccessMode.Read);
    using var reference = buffer.CreateReference();
    var access = reference.As<IMemoryBufferByteAccess>();
    access.GetBuffer(out var raw, out var capacity);
    var bytes = new byte[capacity];
    fixed (byte* dst = bytes)
    {
        Buffer.MemoryCopy(raw, dst, bytes.Length, bytes.Length);
    }

    return bytes;
}

    /// <summary>把 SoftwareBitmap 存成 PNG（自检诊断用）。</summary>
    private static async Task SavePngAsync(SoftwareBitmap bmp, string path)
    {
        try
        {
            using var stream = File.Create(path).AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetSoftwareBitmap(bmp);
            await encoder.FlushAsync();
        }
        catch
        {
            // 诊断图存不下来就算了，不影响判定
        }
    }
}
