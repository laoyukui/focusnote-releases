using System.Drawing;
using System.Drawing.Imaging;
using PdfSharp.Drawing;

namespace FocusNote.Services;

/// <summary>
/// 把手机拍的一堆试卷照片合成一份多页 PDF。
///
/// <para>
/// **为什么是「合成 PDF」而不是「做成图片页」**：软件里翻页、双指缩放、缩略图预览、
/// 批注、导出、备份全都是围绕 PDF 页面写的。照片合成 PDF 之后，这份试卷和
/// 一个真的 PDF 试卷完全等同，一行新代码都不用写；要是再造一套「图片页」，
/// 就等于把这套东西再写一遍、再踩一遍坐标的坑。
/// </para>
///
/// <para>
/// 页面统一 A4（595×842 pt），照片等比缩放后居中。
/// 照片处理分三档：<see cref="ScanMode.Original"/> 保留原样（0.4.0 的老行为）；
/// <see cref="ScanMode.Enhanced"/> 和 <see cref="ScanMode.BlackWhite"/> 走扫描增强
/// （自动裁边 + 去阴影 + 黑白可选），把手机拍照变成扫描件效果。
/// 裁边带「面积太小就不裁」的保护，宁可留白边也不切题号页脚。
/// </para>
/// </summary>
public static class ImageToPdf
{
    /// <summary>照片导入时的处理档位。</summary>
    public enum ScanMode
    {
        /// <summary>只摆正 EXIF、必要时缩图，照片原样塞进 PDF。</summary>
        Original,

        /// <summary>扫描增强：自动裁边 + 去阴影 + 提对比 + 轻锐化。</summary>
        Enhanced,

        /// <summary>黑白扫描：在增强基础上做 Otsu 二值化，纸白字黑。</summary>
        BlackWhite
    }

    private const double PageWidthPt = 595;
    private const double PageHeightPt = 842;

    /// <summary>长边超过这个值才等比缩小，避免一张 1200 万像素的照片把单页撑到十几兆。</summary>
    private const int MaxSide = 3000;

    private const long JpegQuality = 92;

    private static readonly string[] Extensions =
        [".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".webp"];

    public static bool IsImage(string path) =>
        Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>
    /// 按 <paramref name="files"/> 的顺序生成 PDF，返回页数。
    /// 中途某张图读不出来就跳过它（其余页照常），不会整份失败。
    /// </summary>
    public static int Build(IReadOnlyList<string> files, string outputPath,
                            Action<int, int>? progress = null, Action<string>? warn = null,
                            ScanMode mode = ScanMode.Enhanced)
    {
        // PDFsharp 1.50 内部按 1252 读字体/资源表，.NET 9 默认不带这套编码
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        // 先写到临时文件再改名：中途失败不会留下半个 PDF 骗人
        var temp = outputPath + ".part";

        try
        {
            // PdfSharp 的 PdfDocument 和本项目自己的同名渲染类会撞名，这里必须写全名
            using (var document = new PdfSharp.Pdf.PdfDocument())
            {
                var done = 0;

                foreach (var file in files)
                {
                    progress?.Invoke(done, files.Count);

                    MemoryStream? jpeg = null;
                    try
                    {
                        jpeg = Normalize(file, warn, mode);
                        if (jpeg is null) continue;

                        using var ximg = XImage.FromStream(jpeg);

                        var page = document.AddPage();
                        page.Width = XUnit.FromPoint(PageWidthPt);
                        page.Height = XUnit.FromPoint(PageHeightPt);

                        using var gfx = XGraphics.FromPdfPage(page);

                        // 铺白底：PDF 页本身透明，不填的话某些阅读器会显示成灰底
                        gfx.DrawRectangle(XBrushes.White, 0, 0, PageWidthPt, PageHeightPt);

                        var scale = Math.Min(PageWidthPt / ximg.PixelWidth, PageHeightPt / ximg.PixelHeight);
                        var w = ximg.PixelWidth * scale;
                        var h = ximg.PixelHeight * scale;

                        gfx.DrawImage(ximg, (PageWidthPt - w) / 2, (PageHeightPt - h) / 2, w, h);
                    }
                    catch (Exception ex)
                    {
                        warn?.Invoke($"{Path.GetFileName(file)}：{ex.Message}");
                    }
                    finally
                    {
                        jpeg?.Dispose();
                    }

                    done++;
                }

                if (document.PageCount == 0)
                    throw new InvalidOperationException("这些图片都读不出来，没能生成试卷。");

                document.Save(temp);
            }

            File.Move(temp, outputPath, overwrite: true);
            progress?.Invoke(files.Count, files.Count);

            using var check = PdfDocument.Open(outputPath);
            return check.PageCount;
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 摆正 + 必要时缩放，统一编码成一份 JPEG 流交给 PDFsharp。
    ///
    /// <para>
    /// 这里没有走「JPEG 原样直嵌」：手机竖拍的照片 EXIF 方向几乎都是 6，
    /// 不摆正就是横躺的，而 PDFsharp 自己不看 EXIF。做一次 q92 重编码
    /// （试卷以文字为主，肉眼看不出来）换取「方向永远正确」，值得。
    /// </para>
    /// </summary>
    private static MemoryStream? Normalize(string path, Action<string>? warn, ScanMode mode)
    {
        var bytes = File.ReadAllBytes(path);
        using var source = Image.FromStream(new MemoryStream(bytes), false, false);

        ApplyOrientation(source);

        var (w, h) = (source.Width, source.Height);
        var longSide = Math.Max(w, h);

        Bitmap? resized = null;
        Bitmap? scanned = null;
        try
        {
            var target = source;

            if (longSide > MaxSide)
            {
                var scale = (double)MaxSide / longSide;
                resized = new Bitmap(source, (int)Math.Round(w * scale), (int)Math.Round(h * scale));
                target = resized;
            }

            // 扫描增强放在缩放之后：像素少一半多，逐像素处理快得多，肉眼无差。
            // 处理失败不让整张照片丢掉——退回原图仍是一份能用的试卷。
            if (mode != ScanMode.Original)
            {
                try
                {
                    scanned = ScanEnhance.Run(target, mode == ScanMode.BlackWhite);
                    target = scanned;
                }
                catch (Exception ex)
                {
                    warn?.Invoke($"{Path.GetFileName(path)}：扫描增强没成功，已按原图导入（{ex.Message}）");
                }
            }

            var output = new MemoryStream();
            var codec = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid)
                ?? throw new InvalidOperationException("系统没有可用的 JPEG 编码器");

            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
                target.Save(output, codec, parameters);
            }

            output.Position = 0;
            return output;
        }
        finally
        {
            scanned?.Dispose();
            resized?.Dispose();
        }
    }

    /// <summary>按 EXIF 0x0112 摆正。读不到就按正常方向处理（不报错）。</summary>
    private static void ApplyOrientation(Image image)
    {
        int orientation;
        try
        {
            var item = image.GetPropertyItem(0x0112);
            orientation = item?.Value is { Length: >= 2 } value ? BitConverter.ToUInt16(value, 0) : 1;
        }
        catch
        {
            // 没有 EXIF 段（PNG/BMP 转来的、截图工具裁过的）就当正常
            orientation = 1;
        }

        var flip = orientation switch
        {
            2 => RotateFlipType.RotateNoneFlipX,
            3 => RotateFlipType.Rotate180FlipNone,
            4 => RotateFlipType.RotateNoneFlipY,
            5 => RotateFlipType.Rotate90FlipX,
            6 => RotateFlipType.Rotate90FlipNone,
            7 => RotateFlipType.Rotate270FlipX,
            8 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone
        };

        if (flip != RotateFlipType.RotateNoneFlipNone) image.RotateFlip(flip);
    }
}
