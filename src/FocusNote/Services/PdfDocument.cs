using PDFtoImage;
using SkiaSharp;
using WinRT;
using Windows.Graphics.Imaging;

namespace FocusNote.Services;

/// <summary>
/// 一页 PDF 的几何信息。注意 WidthPt/HeightPt 是 CropBox 尺寸且已应用 /Rotate，
/// 也就是"用户眼睛看到的那张纸"的尺寸，与渲染出的位图严格同比例。
/// </summary>
public sealed class PdfPageInfo
{
    public PdfPageInfo(int index, double widthPt, double heightPt)
    {
        Index = index;
        WidthPt = widthPt;
        HeightPt = heightPt;
    }

    public int Index { get; }
    public double WidthPt { get; }
    public double HeightPt { get; }
    public double AspectRatio => WidthPt / HeightPt;
}

/// <summary>
/// PDF 文档：打开时读一遍字节（避免文件被占用，也让翻页不必反复开关句柄）。
/// PDFium 不是线程安全的，但 PDFtoImage 内部已加锁串行化，可以放心从后台线程调用。
///
/// ⚠️ 大 PDF 的整份字节是几百兆级的常驻内存：90MB 的讲义 + 72MB 的讲义
/// 同时开着就吃掉 160MB 以上，再叠加每页位图就会把进程推到崩溃边缘
/// （症状是渲染层先丢资源、纸面变白，然后 UI 线程卡死、程序闪退）。
/// 所以字节改成「可回收」：切走的文档调 <see cref="ReleaseData"/> 把副本还掉，
/// 下次真的要渲染时再按路径读回来（几十毫秒，用户已经在那一页上了）。
/// </summary>
public sealed class PdfDocument : IDisposable
{
    /// <summary>渲染与卸载互斥：PDFium 本来就不支持并发，一把锁同时管住数据生命周期。</summary>
    private readonly object _gate = new();

    private byte[]? _data;

    private PdfDocument(byte[] data, string filePath, List<PdfPageInfo> pages)
    {
        _data = data;
        FilePath = filePath;
        Pages = pages;
        ByteSize = data.Length;
    }

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public IReadOnlyList<PdfPageInfo> Pages { get; }
    public int PageCount => Pages.Count;

    /// <summary>文件字节数（诊断用：判断有没有白占着内存）。</summary>
    public long ByteSize { get; }

    /// <summary>整份字节此刻是否在内存里。被 <see cref="ReleaseData"/> 回收后为 false。</summary>
    public bool IsLoaded
    {
        get { lock (_gate) return _data is not null; }
    }

    /// <summary>
    /// 把整份字节还掉。切到别的标签后调用，内存立刻降下来；
    /// 之后再渲染会自动重新读文件，功能上没有任何差别。
    /// </summary>
    public void ReleaseData()
    {
        lock (_gate) _data = null;
    }

    /// <summary>确保字节在内存里（调用方必须已经持有 _gate）。</summary>
    private byte[] AcquireDataLocked()
    {
        // 文件在打开之后被删/被移动的极端情况下，这里会抛，
        // 由渲染路径的 catch 兜住——此时页面就是渲不出来，但程序不能崩。
        return _data ??= File.ReadAllBytes(FilePath);
    }

    /// <summary>原始字节（渲染内部用；外部不要再长期持有引用）。</summary>
    public ReadOnlyMemory<byte> Data
    {
        get { lock (_gate) return AcquireDataLocked(); }
    }

    public static PdfDocument Open(string path)
    {
        var data = File.ReadAllBytes(path);

        int count;
        try
        {
            count = Conversion.GetPageCount(data);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("这个文件不是可读的 PDF，或者已加密。", ex);
        }

        if (count <= 0)
            throw new InvalidOperationException("PDF 里没有页面。");

        var pages = new List<PdfPageInfo>(count);

        // 一次性拿到所有页尺寸，而不是逐页 GetPageSize——
        // 每页都要单独开一次 PDFium 页对象，200 页就是 200 次来回，
        // 打开大 PDF 时这才是卡得最久的地方。批量版只解析一遍。
        var sizes = Conversion.GetPageSizes(data, null);
        var i = 0;
        foreach (var size in sizes)
        {
            if (i >= count) break;
            // 个别损坏文件会返回 0 尺寸，兜底成 A4，避免除零和布局塌陷
            var w = size.Width > 1 ? size.Width : 595;
            var h = size.Height > 1 ? size.Height : 842;
            pages.Add(new PdfPageInfo(i, w, h));
            i++;
        }

        // 极少数情况下批量接口返回的条数对不上，补漏
        while (pages.Count < count)
            pages.Add(new PdfPageInfo(pages.Count, 595, 842));

        return new PdfDocument(data, path, pages);
    }

    /// <summary>
    /// 把指定页渲染成位图。pixelWidth 决定清晰度，调用方应按
    /// "显示宽度 × 显示器缩放" 传入，保证 200% 缩放下不发虚。
    ///
    /// <para>
    /// <b>0.9.45：整页渲染改走 <see cref="PdfTileRenderer"/>（独立 pdfium 句柄）。</b>
    /// 以前这里走 PDFtoImage 的 <c>Conversion.ToImage(byte[])</c>，而那套 API 每渲一页
    /// 都要把整本文档重新解析一遍：244 页的电子课本单个页面固定要 1.1~2.2 秒，
    /// 480 宽和 3600 宽几乎一样慢（说明成本在解析内容流，不在光栅化），
    /// 打开一本 PDF 就是「白纸两秒」，滚动时每一页再各付一次。
    /// 换成复用句柄的直连渲染后，同一页只要几十毫秒。
    /// </para>
    /// <para>
    /// 失败时（pdfium_tile.dll 缺失、文件被挪走、尺寸异常）自动退回原来的 PDFtoImage 路径，
    /// 功能不变，只是慢回去。
    /// </para>
    /// </summary>
    public SoftwareBitmap RenderPage(int index, int pixelWidth)
    {
        if (TryRenderPageDirect(index, pixelWidth) is { } direct) return direct;

        using var bitmap = RenderBitmap(index, pixelWidth, null);
        return ToSoftwareBitmap(bitmap);
    }

    /// <summary>
    /// 用独立 pdfium 句柄整页渲染（见 <see cref="RenderPage(int,int)"/> 的说明）。
    ///
    /// 坐标系沿用补丁渲染那一套：页面尺寸按「已应用 /Rotate 的显示尺寸」传入，
    /// 渲染区域就是整页 (0,0,W,H)，像素倍率由目标宽度反推。
    /// 这样输出位图的像素宽严格等于调用方要的 pixelWidth。
    /// </summary>
    private SoftwareBitmap? TryRenderPageDirect(int index, int pixelWidth)
    {
        if (index < 0 || index >= Pages.Count || pixelWidth <= 0) return null;
        if (!PdfTileRenderer.Available) return null;

        // 应急开关：直连渲染要是某台机器上表现异常，设这个变量就退回 PDFtoImage，
        // 不用重新发版（用户改不了环境变量，留给自检与排查用）。
        if (Environment.GetEnvironmentVariable("FOCUSNOTE_NO_DIRECT_RENDER") == "1") return null;

        var info = Pages[index];
        if (info.WidthPt <= 1 || info.HeightPt <= 1) return null;

        var pxPerDip = pixelWidth / info.WidthPt;

        try
        {
            // 页面尺寸这里用 pt 当 DIP 传入：Render 只用它算 size = 尺寸 × pxPerDip，
            // 与真实 DIP 的差别只是同一个比例因子，结果像素宽仍然是 pixelWidth。
            var bmp = PdfTileRenderer.Render(
                FilePath, index,
                info.WidthPt, info.HeightPt,
                0, 0, info.WidthPt, info.HeightPt,
                pxPerDip);

            if (bmp is null && !_directFailLogged)
            {
                _directFailLogged = true;
                InkProbe.Log($"direct render null p{index} w={pixelWidth} dll={PdfTileRenderer.Available}");
            }

            return bmp;
        }
        catch (Exception ex)
        {
            if (!_directFailLogged)
            {
                _directFailLogged = true;
                InkProbe.Log($"direct render fail p{index}: {ex.GetType().Name} {ex.Message}");
            }

            return null;
        }
    }

    /// <summary>直连渲染失败只记一次日志，别在滚动时每页刷一条。</summary>
    private bool _directFailLogged;

    /// <summary>
    /// 渲染成位图并叠加手写批注（缩略图用）。
    ///
    /// 为什么要在位图上"重画"而不是把 InkCanvas 拍下来：
    /// WinUI 的墨迹渲染在独立合成层上，层级高于整个 XAML 树，
    /// RenderTargetBitmap 抓不到它，全屏浮层也压不住它。
    /// 所以缩略图里的批注只能按 InkStroke 的点数据用 Skia 重新描一遍。
    ///
    /// ink 为 null 时就是一张干净的 PDF 页。
    /// </summary>
    public SoftwareBitmap RenderPage(int index, int pixelWidth, PageInkData? ink)
    {
        using var bitmap = RenderBitmap(index, pixelWidth, ink);
        return ToSoftwareBitmap(bitmap);
    }

    /// <summary>
    /// 同 <see cref="RenderPage(int,int,PageInkData?)"/>，但直接写成 PNG 文件。
    /// 自检用：缩略图是 Skia 重画的，屏幕截图看不出文字位置对不对，只能导出图来比对。
    /// </summary>
    public void RenderPageToPng(int index, int pixelWidth, PageInkData? ink, string path)
    {
        using var bitmap = RenderBitmap(index, pixelWidth, ink);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }

    /// <summary>
    /// 同 <see cref="RenderPageToPng"/>，但写成 JPEG。
    ///
    /// <para>0.9.100 起的试卷分析必须用它：一页 1600px 的扫描件 PNG 有 3~4 MB，
    /// base64 再涨三成，发到模型那一步会直接把连接撑断（实测 TLS 被对端切断，
    /// 报 "Received an unexpected EOF"）。同一张图转 80 质量 JPEG 只有 200~400 KB，
    /// 视觉模型照样看得清，而体积降了一个数量级。</para>
    /// </summary>
    public void RenderPageToJpeg(int index, int pixelWidth, PageInkData? ink, string path,
                                int quality = 80)
    {
        using var bitmap = RenderBitmap(index, pixelWidth, ink);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }

    /// <summary>渲染 PDF 页 + 叠加墨迹/文字，返回原始 Skia 位图。</summary>
    private SKBitmap RenderBitmap(int index, int pixelWidth, PageInkData? ink)
    {
        var page = Pages[index];

        // 由目标像素宽反推 DPI，比直接给 DPI 更精确地命中目标尺寸
        var dpi = 72.0 * pixelWidth / page.WidthPt;

        SKBitmap bitmap;
        // 整段渲染都在锁里：既串行化 PDFium，也保证 _data 不会渲到一半被 ReleaseData 抽走
        lock (_gate)
        {
            bitmap = Conversion.ToImage(AcquireDataLocked(), index, options: new RenderOptions
            {
                Dpi = (int)Math.Round(dpi),
                DpiRelativeToBounds = false,
                BackgroundColor = SKColors.White,
                // 不渲染 PDF 自带的注释层，避免和我们的墨迹层视觉打架
                WithAnnotations = false
            });
        }

        if (ink is not null)
        {
            DrawImages(bitmap, ink);
            DrawInk(bitmap, ink);
            DrawTexts(bitmap, ink);
        }

        return bitmap;
    }

    /// <summary>
    /// 把插入的图片描到页位图上（缩略图 / 导出图用）。
    /// 几何和界面上完全一致：平移到中心 → 旋转 → 以中心为原点贴图。
    /// </summary>
    private static void DrawImages(SKBitmap bitmap, PageInkData ink)
    {
        if (ink.Images.Count == 0) return;
        if (ink.DisplayWidth <= 0 || ink.DisplayHeight <= 0) return;

        var scale = (float)(bitmap.Width / ink.DisplayWidth);

        using var canvas = new SKCanvas(bitmap);

        foreach (var image in ink.Images)
        {
            if (image.W <= 0 || image.H <= 0) continue;

            SKBitmap? source = null;
            try
            {
                source = SKBitmap.Decode(image.Path);
                if (source is null) continue;

                canvas.Save();
                canvas.Translate((float)(image.X * scale), (float)(image.Y * scale));
                if (image.Angle != 0) canvas.RotateDegrees((float)image.Angle);

                var w = (float)(image.W * scale);
                var h = (float)(image.H * scale);

                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawBitmap(source,
                    new SKRect(0, 0, source.Width, source.Height),
                    new SKRect(-w / 2, -h / 2, w / 2, h / 2),
                    paint);

                canvas.Restore();
            }
            catch
            {
                // 图片文件读不出来就跳过这一张，别让整页渲染失败
            }
            finally
            {
                source?.Dispose();
            }
        }
    }

    /// <summary>
    /// 缩略图上线宽的下限（像素）。120 DIP 的缩略图里，1.2 DIP 的钢笔
    /// 换算下来只有 0.35px——照原样画等于看不见，用户就以为批注没带上。
    /// 压到 1.3px 既保证看得出来，又不会把细笔伪装成粗笔。
    /// </summary>
    private const float MinInkPixels = 1.3f;

    /// <summary>
    /// 把一页的墨迹描到已经渲染好的 PDF 位图上。
    /// 逐段画线并让相邻段取平均线宽，压感/书法笔的粗细变化能保住；
    /// 圆头圆角让折线接缝看不出来。
    /// </summary>
    private static void DrawInk(SKBitmap bitmap, PageInkData ink)
    {
        if (ink.Strokes.Count == 0) return;
        if (ink.DisplayWidth <= 0 || ink.DisplayHeight <= 0) return;

        var scale = (float)(bitmap.Width / ink.DisplayWidth);

        using var canvas = new SKCanvas(bitmap);

        foreach (var stroke in ink.Strokes)
        {
            var n = stroke.Points.Count;
            if (n == 0) continue;

            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = ToSkColor(stroke.Argb, stroke.IsHighlighter),
                Style = SKPaintStyle.Stroke,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round
            };

            // 书法笔/钢笔逐点线宽，其余等宽
            var perPoint = stroke.VariableWidth && stroke.Widths.Count == n;
            float WidthAt(int i) =>
                Math.Max((float)((perPoint ? stroke.Widths[i] : stroke.Width) * scale), MinInkPixels);

            if (n == 1)
            {
                // 单点（点一下没拖动）：画个圆点，否则这一笔凭空消失
                paint.Style = SKPaintStyle.Fill;
                canvas.DrawCircle(ToPoint(stroke, 0, scale), WidthAt(0) / 2, paint);
                continue;
            }

            for (var i = 1; i < n; i++)
            {
                paint.StrokeWidth = (WidthAt(i - 1) + WidthAt(i)) / 2;
                canvas.DrawLine(ToPoint(stroke, i - 1, scale), ToPoint(stroke, i, scale), paint);
            }
        }
    }

    private static SKPoint ToPoint(StrokeData stroke, int i, float scale) =>
        new((float)(stroke.Points[i].X * scale), (float)(stroke.Points[i].Y * scale));

    /// <summary>
    /// 缩略图里文字的最小字号（像素）。240px 宽的缩略图上，20 DIP 的字只有 2px 高，
    /// 不保底等于没画——用户会以为美化把整行内容弄丢了。
    /// </summary>
    private const float MinTextPixels = 4f;

    /// <summary>族名 → Typeface。DirectWrite 查字体不便宜，缩略图会逐页问，必须缓存。</summary>
    private static readonly Dictionary<string, SKTypeface> TypefaceCache = [];

    /// <summary>
    /// 把美化后的文字对象描到缩略图上。
    ///
    /// 文字不是笔迹（美化时原件笔画已经删掉了），墨迹那条渲染路径带不出来，
    /// 所以这里必须单独用 Typeface 排一遍。不然美化过的行在缩略图上是整段空白。
    ///
    /// 纵向按「字形视觉框中心 = 行中心」放：<see cref="TextObject.Y"/> 存的是行框顶，
    /// 行中心就是 Y + FontSize/2，与 XAML 里 TextBlock 的排法一致，两边看起来不会错位。
    /// </summary>
    private static void DrawTexts(SKBitmap bitmap, PageInkData ink)
    {
        if (ink.Texts.Count == 0) return;
        if (ink.DisplayWidth <= 0 || ink.DisplayHeight <= 0) return;

        var scale = (float)(bitmap.Width / ink.DisplayWidth);

        using var canvas = new SKCanvas(bitmap);

        foreach (var t in ink.Texts)
        {
            if (string.IsNullOrEmpty(t.Text)) continue;

            var size = Math.Max((float)(t.FontSize * scale), MinTextPixels);

            // SkiaSharp 3.x 把文字度量从 SKPaint 挪到了 SKFont，这里用新 API
            using var font = new SKFont(ResolveTypeface(t.Font), size)
            {
                Edging = SKFontEdging.Antialias,
                Subpixel = false
            };

            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = ToSkColor(t.Argb, false),
                Style = SKPaintStyle.Fill
            };

            var metrics = font.Metrics;
            var baselineY = (float)((t.Y + t.FontSize / 2) * scale)
                            - (metrics.Ascent + metrics.Descent) / 2;

            canvas.DrawText(t.Text, (float)(t.X * scale), baselineY,
                SKTextAlign.Left, font, paint);
        }
    }

    /// <summary>族名 → Typeface；本机没装就退回默认字体，绝不让整行消失。</summary>
    private static SKTypeface ResolveTypeface(string family)
    {
        var key = string.IsNullOrWhiteSpace(family) ? "" : family;

        // 缩略图渲染跑在后台线程上，多个页面可能同时来问
        lock (TypefaceCache)
        {
            if (TypefaceCache.TryGetValue(key, out var cached)) return cached;

            var typeface = key.Length > 0 ? SKTypeface.FromFamilyName(key) : null;
            typeface ??= SKTypeface.Default;

            TypefaceCache[key] = typeface;
            return typeface;
        }
    }

    /// <summary>ARGB → SKColor；荧光笔的 Color 本身不透明，靠 DrawAsHighlighter 才变淡，
    /// 这里补上同样的不透明度，不然缩略图上会糊成一块实色。</summary>
    private static SKColor ToSkColor(uint argb, bool highlighter)
    {
        var a = (byte)(argb >> 24);
        if (highlighter) a = Math.Min(a, (byte)110);
        return new SKColor((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb, a);
    }

    /// <summary>
    /// SKBitmap(Bgra8888) → SoftwareBitmap(Bgra8)。
    /// 直接拷像素，不走 PNG 编码，省掉每页几十到几百毫秒的开销。
    /// </summary>
    private static unsafe SoftwareBitmap ToSoftwareBitmap(SKBitmap source)
    {
        var width = source.Width;
        var height = source.Height;

        var target = new SoftwareBitmap(
            BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);

        using var pixels = source.PeekPixels();
        var sourceSpan = pixels.GetPixelSpan();
        var sourceStride = pixels.RowBytes;
        var tightRow = width * 4;

        using var buffer = target.LockBuffer(BitmapBufferAccessMode.Write);
        using var reference = buffer.CreateReference();

        // CsWinRT 里不能直接用 (IMemoryBufferByteAccess) 强转 IInspectable，
        // 必须走 As<T>() 让它做 QueryInterface。
        var access = reference.As<IMemoryBufferByteAccess>();
        access.GetBuffer(out var raw, out var capacity);

        var targetSpan = new Span<byte>(raw, (int)capacity);

        if (sourceStride == tightRow)
        {
            sourceSpan[..(tightRow * height)].CopyTo(targetSpan);
        }
        else
        {
            // 行有 padding 时逐行拷，不能整块复制
            for (var y = 0; y < height; y++)
            {
                sourceSpan.Slice(y * sourceStride, tightRow)
                          .CopyTo(targetSpan.Slice(y * tightRow, tightRow));
            }
        }

        return target;
    }

    public void Dispose()
    {
        // 字节数组由 GC 管理；显式还掉副本，别让「关掉标签」还占着 90MB
        ReleaseData();
    }
}

[System.Runtime.InteropServices.ComImport]
[System.Runtime.InteropServices.Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
[System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
internal unsafe interface IMemoryBufferByteAccess
{
    void GetBuffer(out byte* buffer, out uint capacity);
}
