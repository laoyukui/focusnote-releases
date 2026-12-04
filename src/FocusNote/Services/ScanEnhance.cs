using System.Drawing;
using System.Drawing.Imaging;

namespace FocusNote.Services;

/// <summary>
/// 照片 → 扫描件效果。纯本地 GDI+ 像素处理，不联网、不上传试卷。
///
/// <para>
/// 和「OCR 重新排版」是两回事：这里**不认字、不重排**，只把拍照带来的
/// 阴影、歪斜纸边、灰底、噪点压掉，让白纸黑字看着像扫描仪扫出来的。
/// 试卷上的物理公式、电路图、手写批注原样保留——这些正是 OCR 最容易认错的东西。
/// </para>
///
/// <para>
/// 四步：自动裁边 → 光照归一化（去阴影）→ 对比度/锐化 →（可选）黑白二值化。
/// 每一步都带「拿不准就不动」的保护：裁边区域太小就当没找到，宁可留白边，
/// 也不能把题号页脚切掉（这是 0.4.0 就定下的原则）。
/// </para>
/// </summary>
internal static class ScanEnhance
{
    /// <summary>纸面占比低于这个值就认为裁边检测不可靠，整张留用。</summary>
    private const double MinPaperRatio = 0.35;

    /// <summary>裁边用缩略图的最长边。再大对定位没帮助，只是白烧 CPU。</summary>
    private const int DetectSide = 800;

    /// <summary>光照图缩到 1/8 估算，模糊后放大；字在这张图上已经糊成背景的一部分。</summary>
    private const int LightDivisor = 8;

    /// <summary>归一化后的纸面目标亮度。留一点余量，纯 255 会把浅灰铅笔字吃掉。</summary>
    private const int PaperWhite = 238;

    public static Bitmap Run(Image source, bool blackWhite)
    {
        // 统一到 24bpp：PNG 带 alpha 时 LockBits 的通道序不一样，逐像素处理会错位
        using var base24 = To24Bpp(source);

        var rect = FindPaperRect(base24);
        var work = rect is { } r && r.Width >= base24.Width * MinPaperRatio &&
                                   r.Height >= base24.Height * MinPaperRatio
            ? base24.Clone(r, base24.PixelFormat)
            : (Bitmap)base24.Clone();

        try
        {
            RemoveShadows(work);
            if (blackWhite) Binarize(work);

            // 所有权转移给调用方，由 Normalize 编码完 JPEG 后 Dispose
            return work;
        }
        catch
        {
            work.Dispose();
            throw;
        }
    }

    // ==================== 裁边 ====================

    /// <summary>
    /// 找纸张在照片里的矩形。思路：Otsu 把像素分成「纸（亮）」和「背景（暗）」
    /// 两类，再从画面中心往四边扩张，只认亮像素占多数的行/列。
    ///
    /// 从中心扩张（而不是从边缘往里找）是为了躲开会误判的深色阴影角；
    /// 行/列比例先做邻域取最大，是为了让黑字行不至于把纸边截断。
    /// </summary>
    private static Rectangle? FindPaperRect(Bitmap image)
    {
        var (sw, sh) = FitSize(image.Width, image.Height, DetectSide);
        using var thumb = new Bitmap(sw, sh, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(thumb))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(image, 0, 0, sw, sh);
        }

        var gray = Grayscale(thumb);

        // 判据用**每行/列的中位亮度**，不用「亮像素占比」：
        // 试卷上黑字再多也是少数，中位亮度仍接近纸的白色；桌面那几行中位数接近暗色。
        // 占比判据会被文字密度、Otsu 阈值带偏（实测满页文字时把纸裁成一条横带）。
        var rowLight = new double[sh];
        for (var y = 0; y < sh; y++)
        {
            var sample = new byte[sw];
            Array.Copy(gray, y * sw, sample, 0, sw);
            rowLight[y] = Median(sample);
        }

        var colLight = new double[sw];
        for (var x = 0; x < sw; x++)
        {
            var sample = new byte[sh];
            for (var y = 0; y < sh; y++) sample[y] = gray[y * sw + x];
            colLight[x] = Median(sample);
        }

        // 纸面行的中位亮度很高，桌面行很低。阈值取最大中位亮度的 0.45：
        // 白纸 250 → 112，桌面 70、阴影下的纸 130~210 都在纸上沿之上。
        // 宁可多留一点桌面边，也别切掉题号——这是 0.4.0 定下的原则。
        var rowThreshold = Math.Max(80, Max(rowLight) * 0.45);
        var colThreshold = Math.Max(80, Max(colLight) * 0.45);
        var (y0, y1) = Expand(rowLight, sh / 2, rowThreshold);
        var (x0, x1) = Expand(colLight, sw / 2, colThreshold);

        // 缩略图上扩 1 像素当安全边，再映射回原图
        x0 = Math.Max(0, x0 - 1); y0 = Math.Max(0, y0 - 1);
        x1 = Math.Min(sw - 1, x1 + 1); y1 = Math.Min(sh - 1, y1 + 1);

        var left = x0 * image.Width / sw;
        var top = y0 * image.Height / sh;
        var right = (x1 + 1) * image.Width / sw;
        var bottom = (y1 + 1) * image.Height / sh;

        return new Rectangle(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
    }

    private static double Max(double[] values)
    {
        var max = 0.0;
        foreach (var v in values) if (v > max) max = v;
        return max;
    }

    /// <summary>中位数。黑字/噪点是少数派，不会像平均值那样把纸面亮度拉低。</summary>
    private static double Median(byte[] values)
    {
        if (values.Length == 0) return 0;
        var copy = (byte[])values.Clone();
        Array.Sort(copy);
        var mid = copy.Length / 2;
        return copy.Length % 2 == 0 ? (copy[mid - 1] + copy[mid]) / 2.0 : copy[mid];
    }

    /// <summary>邻域取最大：一行里有黑字也不要把整行判成「不是纸」。</summary>
    private static double[] SmoothMax(double[] values)
    {
        var result = new double[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            if (i > 0) v = Math.Max(v, values[i - 1]);
            if (i + 1 < values.Length) v = Math.Max(v, values[i + 1]);
            result[i] = v;
        }
        return result;
    }

    /// <summary>从中心向两边走，遇到连续低于阈值的位置停。</summary>
    private static (int Start, int End) Expand(double[] ratios, int center, double threshold)
    {
        var lo = center;
        var hi = center;

        while (lo > 0 && ratios[lo - 1] >= threshold) lo--;
        while (hi < ratios.Length - 1 && ratios[hi + 1] >= threshold) hi++;

        // 全图都判成背景（例如白桌面上放白纸）时别裁，交给调用方的占比保护兜底
        return (lo, hi);
    }

    // ==================== 去阴影 ====================

    /// <summary>
    /// 估计每张照片的「光照底图」，再用除法把它压平：out = in × 目标白 / 底色。
    /// 底色用 1/8 缩略图 + 三次盒模糊估计，文字在这种尺度上已经不影响底图。
    /// </summary>
    private static void RemoveShadows(Bitmap image)
    {
        var (sw, sh) = FitSize(image.Width, image.Height, Math.Max(64, image.Width / LightDivisor));
        using var small = new Bitmap(sw, sh, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(image, 0, 0, sw, sh);
        }

        var light = BoxBlur(Grayscale(small), sw, sh, Math.Max(2, Math.Min(sw, sh) / 12), 3);
        var full = UpscaleGray(light, sw, sh, image.Width, image.Height);

        var rect = new Rectangle(0, 0, image.Width, image.Height);
        var data = image.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
        try
        {
            var stride = data.Stride;
            var bytes = new byte[stride * data.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);

            for (var y = 0; y < data.Height; y++)
            {
                var row = y * stride;
                for (var x = 0; x < data.Width; x++)
                {
                    var p = row + x * 3;
                    var bg = Math.Max(60, (int)full[y * data.Width + x]);
                    var factor = Math.Min(3.0, (double)PaperWhite / bg);

                    bytes[p] = Clamp(bytes[p] * factor);
                    bytes[p + 1] = Clamp(bytes[p + 1] * factor);
                    bytes[p + 2] = Clamp(bytes[p + 2] * factor);
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        }
        finally
        {
            image.UnlockBits(data);
        }
    }

    // ==================== 增强 / 二值化 ====================

    /// <summary>彩色模式：轻对比度 + 3×3 锐化。别把强度调大，试卷的浅色铅笔字会很脆。</summary>
    private static void EnhanceColor(Bitmap image)
    {
        PrepareRows(image, out var bytes, out var data);
        try
        {
            var w = data.Width;
            var h = data.Height;
            var stride = data.Stride;
            var src = new byte[stride * h];
            Array.Copy(bytes, src, bytes.Length);

            for (var y = 1; y < h - 1; y++)
            {
                var row = y * stride;
                for (var x = 1; x < w - 1; x++)
                {
                    var p = row + x * 3;
                    for (var c = 0; c < 3; c++)
                    {
                        var center = src[p + c];
                        var sum = src[p - 3 + c] + src[p + 3 + c] +
                                  src[p - stride + c] + src[p + stride + c];

                        // (v-128)*1.12+128 提对比；再叠 0.22 的拉普拉斯锐化
                        var v = (center - 128) * 1.12 + 128;
                        v += 0.22 * (4 * center - sum);
                        bytes[p + c] = Clamp(v);
                    }
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        }
        finally
        {
            image.UnlockBits(data);
        }
    }

    /// <summary>黑白模式：Otsu 全局阈值 + 16 级软过渡，避免二值化后字边锯齿。</summary>
    private static void Binarize(Bitmap image)
    {
        var gray = Grayscale(image);
        var threshold = Otsu(gray);

        PrepareRows(image, out var bytes, out var data);
        try
        {
            var stride = data.Stride;
            for (var y = 0; y < data.Height; y++)
            {
                var row = y * stride;
                for (var x = 0; x < data.Width; x++)
                {
                    var p = row + x * 3;
                    var v = gray[y * data.Width + x];
                    var outValue = SoftThreshold(v, threshold);
                    bytes[p] = outValue;
                    bytes[p + 1] = outValue;
                    bytes[p + 2] = outValue;
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        }
        finally
        {
            image.UnlockBits(data);
        }
    }

    private static byte SoftThreshold(int value, int threshold)
    {
        const int band = 16;
        if (value <= threshold - band) return 0;
        if (value >= threshold + band) return 255;
        return (byte)((value - threshold + band) * 255 / (2 * band));
    }

    // ==================== 基础工具 ====================

    private static void PrepareRows(Bitmap image, out byte[] bytes, out BitmapData data)
    {
        var rect = new Rectangle(0, 0, image.Width, image.Height);
        data = image.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
        bytes = new byte[data.Stride * data.Height];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
    }

    private static Bitmap To24Bpp(Image source)
    {
        if (source.PixelFormat == PixelFormat.Format24bppRgb)
            return (Bitmap)source.Clone();

        var copy = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(copy))
        {
            g.Clear(Color.White); // 透明区按白纸处理，别变成黑块
            g.DrawImage(source, 0, 0, copy.Width, copy.Height);
        }
        return copy;
    }

    private static (int Width, int Height) FitSize(int width, int height, int maxSide)
    {
        if (Math.Max(width, height) <= maxSide) return (width, height);
        var scale = (double)maxSide / Math.Max(width, height);
        return (Math.Max(1, (int)Math.Round(width * scale)),
                Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static byte[] Grayscale(Bitmap image)
    {
        var rect = new Rectangle(0, 0, image.Width, image.Height);
        var data = image.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var result = new byte[image.Width * image.Height];
            var stride = data.Stride;
            var bytes = new byte[stride * data.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);

            for (var y = 0; y < image.Height; y++)
            {
                var row = y * stride;
                for (var x = 0; x < image.Width; x++)
                {
                    var p = row + x * 3;
                    result[y * image.Width + x] =
                        (byte)((bytes[p] * 299 + bytes[p + 1] * 587 + bytes[p + 2] * 114) / 1000);
                }
            }
            return result;
        }
        finally
        {
            image.UnlockBits(data);
        }
    }

    /// <summary>大津法：试卷对比强，全局阈值足够，不必上 Sauvola 那种逐窗算法。</summary>
    private static int Otsu(byte[] gray)
    {
        if (gray.Length == 0) return 128;

        var histogram = new long[256];
        foreach (var v in gray) histogram[v]++;

        var total = (double)gray.Length;
        var sum = 0.0;
        for (var i = 0; i < 256; i++) sum += i * histogram[i];

        var sumBack = 0.0;
        var weightBack = 0.0;
        var best = 0.0;
        var threshold = 128;

        for (var i = 0; i < 256; i++)
        {
            weightBack += histogram[i];
            if (weightBack == 0) continue;
            var weightFore = total - weightBack;
            if (weightFore == 0) break;

            sumBack += i * histogram[i];
            var meanBack = sumBack / weightBack;
            var meanFore = (sum - sumBack) / weightFore;
            var between = weightBack * weightFore * (meanBack - meanFore) * (meanBack - meanFore);

            if (between > best)
            {
                best = between;
                threshold = i;
            }
        }
        return threshold;
    }

    /// <summary>可分离盒模糊，跑三遍近似高斯。</summary>
    private static byte[] BoxBlur(byte[] gray, int width, int height, int radius, int passes)
    {
        var current = (byte[])gray.Clone();
        var temp = new byte[gray.Length];
        var output = new byte[gray.Length];

        for (var pass = 0; pass < passes; pass++)
        {
            for (var y = 0; y < height; y++)
            {
                var row = y * width;
                var sum = 0;
                for (var k = -radius; k <= radius; k++)
                    sum += current[row + Math.Clamp(k, 0, width - 1)];

                var count = 2 * radius + 1;
                for (var x = 0; x < width; x++)
                {
                    temp[row + x] = (byte)(sum / count);
                    sum -= current[row + Math.Clamp(x - radius, 0, width - 1)];
                    sum += current[row + Math.Clamp(x + radius + 1, 0, width - 1)];
                }
            }

            for (var x = 0; x < width; x++)
            {
                var sum = 0;
                for (var k = -radius; k <= radius; k++)
                    sum += temp[Math.Clamp(k, 0, height - 1) * width + x];

                var count = 2 * radius + 1;
                for (var y = 0; y < height; y++)
                {
                    output[y * width + x] = (byte)(sum / count);
                    sum -= temp[Math.Clamp(y - radius, 0, height - 1) * width + x];
                    sum += temp[Math.Clamp(y + radius + 1, 0, height - 1) * width + x];
                }
            }

            (current, output) = (output, current);
        }
        return current;
    }

    /// <summary>双线性放大光照图，避免放大后出现块状明暗边界。</summary>
    private static byte[] UpscaleGray(byte[] small, int sw, int sh, int width, int height)
    {
        var result = new byte[width * height];
        var xRatio = sw > 1 ? (sw - 1) / (double)(width - 1) : 0;
        var yRatio = sh > 1 ? (sh - 1) / (double)(height - 1) : 0;

        for (var y = 0; y < height; y++)
        {
            var sy = y * yRatio;
            var y0 = (int)sy;
            var y1 = Math.Min(sh - 1, y0 + 1);
            var fy = sy - y0;

            for (var x = 0; x < width; x++)
            {
                var sx = x * xRatio;
                var x0 = (int)sx;
                var x1 = Math.Min(sw - 1, x0 + 1);
                var fx = sx - x0;

                var top = small[y0 * sw + x0] * (1 - fx) + small[y0 * sw + x1] * fx;
                var bottom = small[y1 * sw + x0] * (1 - fx) + small[y1 * sw + x1] * fx;
                result[y * width + x] = (byte)(top * (1 - fy) + bottom * fy);
            }
        }
        return result;
    }

    private static byte Clamp(double value) =>
        (byte)(value < 0 ? 0 : value > 255 ? 255 : value + 0.5);
}
