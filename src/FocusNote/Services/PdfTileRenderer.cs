using System.Runtime.InteropServices;
using WinRT;
using Windows.Graphics.Imaging;

namespace FocusNote.Services;

/// <summary>
/// 视口高清补丁渲染器：把 PDF 页面上「当前看得见的那一小块」按屏幕物理像素 1:1 渲出来。
///
/// <para>
/// 为什么需要它：整页位图有 3600 像素宽的内存上限，1600% 缩放时一页 1:1 要 21000+ 像素
/// （80MB+ 一页），整页渲根本不可行。但高倍率下视口只露出一页的百分之几，
/// 把这一小块按 1:1 渲出来只要一屏大小的位图（约 20~55MB），就能做到真正的锐利。
/// </para>
///
/// <para>
/// 为什么用第二份 pdfium.dll（pdfium_tile.dll）：区域渲染必须直接调 PDFium 的 C API，
/// 而 PDFtoImage 内部那把锁我们碰不到——同一个 DLL 实例里混用两套绑定，
/// 并发时会原生崩溃（项目里实测过「同 doc 并发崩 / 独立 doc 并发也崩」）。
/// 拷成另一个文件名，Windows 加载的就是两个完全独立的模块，各自有各自的全局状态，
/// 这边不用和 PDFtoImage 共享任何锁。
/// </para>
/// </summary>
public static class PdfTileRenderer
{
    private const int FPDFBitmap_BGRA = 4;

    /// <summary>PDFium 全局串行锁；PdfSecuritySanitizer 也用同一把，避免和渲染抢模块状态。</summary>
    internal static readonly object Gate = new();

    private static IntPtr _libModule;
    private static bool _inited;
    private static IntPtr _doc;
    private static string _docPath = "";
    private static DateTime _docStamp;

    /// <summary>
    /// pdfium_tile.dll 是否可用（构建时从 pdfium.dll 复制出来）。
    /// 找不到就返回 false，调用方自动降级为只用整页位图——功能少了但不炸。
    /// </summary>
    public static bool Available
    {
        get
        {
            lock (Gate)
            {
                if (_libModule != IntPtr.Zero) return true;
                try
                {
                    _libModule = LoadLibrary(Path.Combine(AppContext.BaseDirectory, "pdfium_tile.dll"));
                }
                catch
                {
                    _libModule = IntPtr.Zero;
                }

                return _libModule != IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// 渲一页的局部区域。
    ///
    /// <param name="pageWidthDip">页面的显示宽（DIP，已经应用过 /Rotate 的尺寸）。</param>
    /// <param name="pageHeightDip">页面的显示高（DIP）。</param>
    /// <param name="regionLeftDip / regionTopDip">区域在页内的左上角（页内局部 DIP）。</param>
    /// <param name="regionWidthDip / regionHeightDip">区域尺寸（DIP）。</param>
    /// <param name="pxPerDip">每个内容 DIP 渲多少像素。想要屏幕 1:1 就传 缩放 × 系统缩放比。</param>
    /// </summary>
    public static unsafe SoftwareBitmap? Render(string pdfPath, int pageIndex,
        double pageWidthDip, double pageHeightDip,
        double regionLeftDip, double regionTopDip,
        double regionWidthDip, double regionHeightDip,
        double pxPerDip, int rotateOverride = -1)
    {
        if (pxPerDip <= 0 || regionWidthDip <= 0 || regionHeightDip <= 0) return null;

        var w = (int)Math.Ceiling(regionWidthDip * pxPerDip);
        var h = (int)Math.Ceiling(regionHeightDip * pxPerDip);
        if (w <= 0 || h <= 0) return null;

        // 区域在页内的偏移换算成像素。渲染时整页被虚拟地铺在 (0,0) 起的大画布上，
        // 我们把画布往负方向挪，让「要看的那一小块」正好落进位图里。
        var startX = -(int)Math.Round(regionLeftDip * pxPerDip);
        var startY = -(int)Math.Round(regionTopDip * pxPerDip);

        // size 是「整页」的虚拟渲染尺寸 = 页面 DIP × pxPerDip（区域偏移用同一个系数，
        // 这样渲染结果的像素网格和屏幕像素网格严格对齐）。
        var sizeX = (int)Math.Round(pageWidthDip * pxPerDip);
        var sizeY = (int)Math.Round(pageHeightDip * pxPerDip);

        // 超大页 + 超高倍率的兜底：虚拟尺寸爆 int 就直接放弃（正常文档到不了）
        if (sizeX is <= 0 or > 1_000_000 || sizeY is <= 0 or > 1_000_000) return null;

        byte[] pixels;
        int stride;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        long docMs = 0, pageMs = 0, drawMs = 0;

        lock (Gate)
        {
            if (!EnsureDoc(pdfPath)) return null;
            docMs = watch.ElapsedMilliseconds;

            var page = FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return null;
            pageMs = watch.ElapsedMilliseconds;

            try
            {
                // ⚠️ rotate 参数一律传 0（实测 A/B 定论）：FPDF_RenderPageBitmap 会自动
                // 应用页面自带的 /Rotate，这个参数只表示「额外旋转」。传 FPDFPage_GetRotation
                // 会双重旋转，内容错位（自检 p1 右下 meanDiff 40.85 → 传 0 后 0.00）。
                // 我们给的 size 必须是「转过来之后」的尺寸——调用方传的 pageWidthDip/HeightDip 正是它。
                var rotate = Math.Max(0, rotateOverride);

                var bmp = FPDFBitmap_Create(w, h, 1);
                if (bmp == IntPtr.Zero) return null;

                try
                {
                    // 先铺白底：PDF 内容没画到的地方显示白色（与整页渲染的 BackgroundColor=White 一致）
                    FPDFBitmap_FillRect(bmp, 0, 0, w, h, 0xFFFFFFFF);

                    // flags 传 0：不渲 PDF 注释层，和 PDFtoImage 路径（WithAnnotations=false）一致
                    FPDF_RenderPageBitmap(bmp, page, startX, startY, sizeX, sizeY, rotate, 0);

                    stride = FPDFBitmap_GetStride(bmp);
                    var buf = FPDFBitmap_GetBuffer(bmp);
                    if (buf == IntPtr.Zero) return null;

                    pixels = new byte[stride * h];
                    unsafe
                    {
                        fixed (byte* dst = pixels)
                        {
                            Buffer.MemoryCopy((void*)buf, dst, pixels.Length, pixels.Length);
                        }
                    }
                }
                finally
                {
                    FPDFBitmap_Destroy(bmp);
                }
            }
            finally
            {
                FPDF_ClosePage(page);
            }
        }

        // 拆开记：doc（首次解析整本文档）/ page（取页对象）/ 总计（光栅化）。
        // 只看总数分不清是「重新解析文档」还是「这页本身复杂」，调不动。
        if (Environment.GetEnvironmentVariable("FOCUSNOTE_BITMAP_LOG") == "1")
        {
            InkProbe.Log($"tile render p{pageIndex} {w}x{h} doc={docMs}ms " +
                         $"page={pageMs - docMs}ms total={watch.ElapsedMilliseconds}ms");
        }

        // 行有 padding 时压成紧凑行
        var tight = w * 4;        if (stride != tight)
        {
            var compact = new byte[tight * h];
            for (var y = 0; y < h; y++)
                Buffer.BlockCopy(pixels, y * stride, compact, y * tight, tight);
            pixels = compact;
        }

        // WinUI3 投影里没有 SoftwareBitmap.CreateCopy，只能走 LockBuffer 直写
        var target = new SoftwareBitmap(
            BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);

        using var buffer = target.LockBuffer(BitmapBufferAccessMode.Write);
        using var reference = buffer.CreateReference();
        var access = reference.As<IMemoryBufferByteAccess>();
        access.GetBuffer(out var raw, out var capacity);

        unsafe
        {
            fixed (byte* src = pixels)
            {
                Buffer.MemoryCopy(src, (void*)raw, capacity, Math.Min(pixels.Length, (long)capacity));
            }
        }

        return target;
    }

    /// <summary>自检用：读某页的旋转标记（0~3）。</summary>
    public static int PageRotationForTest(string pdfPath, int pageIndex)
    {
        lock (Gate)
        {
            if (!EnsureDoc(pdfPath)) return -1;
            var page = FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return -1;
            try
            {
                return FPDFPage_GetRotation(page);
            }
            finally
            {
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>换文档时把句柄关掉（LRU 只留一本，反复打开同一本的场景零成本）。</summary>
    public static void ForgetDocument(string? path = null)
    {
        lock (Gate)
        {
            if (_doc == IntPtr.Zero) return;
            if (path is not null && !string.Equals(_docPath, path, StringComparison.OrdinalIgnoreCase)) return;

            FPDF_CloseDocument(_doc);
            _doc = IntPtr.Zero;
            _docPath = "";
        }
    }

    // ==================== 内部 ====================

    private static bool EnsureDoc(string path)
    {
        if (!_inited)
        {
            FPDF_InitLibrary();
            _inited = true;
        }

        DateTime stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return false;
        }

        if (_doc != IntPtr.Zero &&
            string.Equals(_docPath, path, StringComparison.OrdinalIgnoreCase) &&
            stamp == _docStamp)
        {
            return true;
        }

        if (_doc != IntPtr.Zero)
        {
            FPDF_CloseDocument(_doc);
            _doc = IntPtr.Zero;
        }

        // 文件被删/被挪的极端情况：返回失败即可，页面还有整页位图兜底
        _doc = FPDF_LoadDocument(path, null);
        if (_doc == IntPtr.Zero) return false;

        _docPath = path;
        _docStamp = stamp;
        return true;
    }

    // ==================== P/Invoke（pdfium_tile.dll） ====================
    // x64 只有一种调用约定，CallingConvention 写哪边都一样。

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern void FPDF_InitLibrary();

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private static extern IntPtr FPDF_LoadDocument(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern void FPDF_CloseDocument(IntPtr doc);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern void FPDF_ClosePage(IntPtr page);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern int FPDFPage_GetRotation(IntPtr page);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr FPDFBitmap_Create(int width, int height, int alpha);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page,
        int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern int FPDFBitmap_GetStride(IntPtr bitmap);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern void FPDFBitmap_Destroy(IntPtr bitmap);
}
