using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using Windows.UI.Input.Inking;

namespace FocusNote.Services;

public sealed record OcrLineResult(
    bool Available, string Text, double AverageConfidence, double MinConfidence,
    int Width, int Height, long ElapsedMs, string? Error = null)
{
    public bool HasText => Text.Length > 0;
}

/// <summary>
/// 1.8.1 行级离线手写识别 PoC：PP-OCRv5 mobile recognition（ONNX，Apache-2.0）。
/// 与旧单字分类器不同：整行渲染为 48px 高的灰度轨迹图，一个序列模型直接输出
/// 汉字/数字/拉丁/标点，能保留「1、力学。」这类序号+标点+短语。
/// 该服务当前只提供识别结果与置信指标，不直接改页面；自动提交必须等真实样本校准后再开。
/// </summary>
public static class LineOcrRecognizer
{
    private static readonly object Gate = new();
    private static InferenceSession? _session;
    private static string[] _dict = [];
    private static bool _initialized;
    private static bool _available;
    private static string? _initError;

    public static bool Available
    {
        get { Ensure(); return _available; }
    }

    private static void Ensure()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            try
            {
                var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "HWR");
                var model = Path.Combine(dir, "ppocrv5_mobile_rec.onnx");
                var dict = Path.Combine(dir, "ppocrv5_dict.txt");
                if (!File.Exists(model) || !File.Exists(dict))
                {
                    _initError = "line-ocr-model-missing";
                    return;
                }
                _dict = File.ReadAllLines(dict);
                _session = new InferenceSession(model);
                _available = _dict.Length > 0;
                InkProbe.Log($"LINEO CR loaded classes={_dict.Length + 2}");
            }
            catch (Exception ex)
            {
                _initError = ex.GetType().Name + ":" + ex.Message;
                _session?.Dispose();
                _session = null;
                _available = false;
                InkProbe.Log("LINEO CR init fail " + _initError);
            }
        }
    }

    /// <summary>把一行/一段 InkStroke 作为整体渲染成灰度图并交给行级模型。必须在 UI 线程取点。</summary>
    public static async Task<OcrLineResult> RecognizeStrokesAsync(IReadOnlyList<InkStroke> strokes)
    {
        Ensure();
        if (!_available || _session is null) return Fail(_initError ?? "line-ocr-unavailable", 0, 0);
        try
        {
            var bitmap = RenderStrokes(strokes);
            if (bitmap is null) return Fail("line-ocr-empty-ink", 0, 0);
            var pixels = ReadGray(bitmap, out var w, out var h);
            bitmap.Dispose();
            return await Task.Run(() => RecognizeGray(pixels, w, h)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            InkProbe.Log("LINEO CR stroke fail " + ex.GetType().Name + " " + ex.Message);
            return Fail(ex.GetType().Name, 0, 0);
        }
    }

    /// <summary>同步入口，供离线探针使用；调用方负责在线程外使用重载。</summary>
    public static OcrLineResult RecognizeStrokes(IReadOnlyList<InkStroke> strokes)
    {
        Ensure();
        if (!_available || _session is null) return Fail(_initError ?? "line-ocr-unavailable", 0, 0);
        using var bitmap = RenderStrokes(strokes);
        if (bitmap is null) return Fail("line-ocr-empty-ink", 0, 0);
        var pixels = ReadGray(bitmap, out var w, out var h);
        return RecognizeGray(pixels, w, h);
    }

    /// <summary>
    /// 手写墨迹→识别图：白底、抗锯齿黑线、48px 高、等比缩放并留边距。
    /// 只画中心线轨迹，不美化字形；粗细随原 DrawingAttributes 稍微缩放，颜色不影响 OCR。
    /// </summary>
    internal static SKBitmap? RenderStrokes(IReadOnlyList<InkStroke> strokes)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        var paths = new List<(SKPath Path, double Width)>(strokes.Count);
        double maxWidth = 1;
        foreach (var stroke in strokes)
        {
            var attr = stroke.DrawingAttributes;
            if (attr.DrawAsHighlighter) continue;
            var pts = stroke.GetInkPoints();
            if (pts.Count == 0) continue;
            var path = new SKPath();
            var first = pts[0].Position;
            path.MoveTo((float)first.X, (float)first.Y);
            minX = Math.Min(minX, first.X); maxX = Math.Max(maxX, first.X);
            minY = Math.Min(minY, first.Y); maxY = Math.Max(maxY, first.Y);
            for (var i = 1; i < pts.Count; i++)
            {
                var p = pts[i].Position;
                path.LineTo((float)p.X, (float)p.Y);
                minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
            }
            var pw = Math.Max(0.6, Math.Min(attr.Size.Width, attr.Size.Height));
            maxWidth = Math.Max(maxWidth, pw);
            paths.Add((path, pw));
        }
        if (paths.Count == 0 || maxX < minX || maxY < minY) return null;

        const double targetH = 36.0, canvasH = 48.0, pad = 6.0;
        var bw = Math.Max(1.0, maxX - minX + maxWidth);
        var bh = Math.Max(1.0, maxY - minY + maxWidth);
        var scale = targetH / bh;
        var outW = (int)Math.Ceiling(bw * scale + pad * 2);
        var clampedW = Math.Clamp(outW, 16, 2048);
        if (outW > 2048) scale *= (2048.0 - pad * 2) / (bw * scale);
        var usedW = Math.Min(clampedW, Math.Max(16, outW));
        var contentH = bh * scale;
        var ox = pad - (minX - maxWidth * 0.5) * scale;
        var oy = (canvasH - contentH) * 0.5 - (minY - maxWidth * 0.5) * scale;

        var bmp = new SKBitmap(usedW, (int)canvasH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        canvas.Save();
        canvas.Translate((float)ox, (float)oy);
        canvas.Scale((float)scale);
        using var paint = new SKPaint
        {
            Color = SKColors.Black, IsAntialias = true, Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round
        };
        foreach (var (path, pw) in paths)
        {
            paint.StrokeWidth = (float)Math.Max(1.25, pw * 0.55);
            if (path.PointCount <= 1)
            {
                var p = path.GetPoint(0);
                using var dot = new SKPaint { Color = SKColors.Black, IsAntialias = true, Style = SKPaintStyle.Fill };
                canvas.DrawCircle(p, paint.StrokeWidth * 0.5f, dot);
            }
            else canvas.DrawPath(path, paint);
            path.Dispose();
        }
        canvas.Restore();
        return bmp;
    }

    private static byte[] ReadGray(SKBitmap bitmap, out int width, out int height)
    {
        width = bitmap.Width;
        height = bitmap.Height;
        var pixels = bitmap.Pixels;
        var gray = new byte[pixels.Length];
        for (var i = 0; i < pixels.Length; i++)
        {
            var c = pixels[i];
            gray[i] = (byte)((c.Red * 77 + c.Green * 150 + c.Blue * 29) >> 8);
        }
        return gray;
    }

    private static OcrLineResult RecognizeGray(byte[] gray, int width, int height)
    {
        Ensure();
        if (!_available || _session is null) return Fail(_initError ?? "line-ocr-unavailable", width, height);
        try
        {
            var sw = Stopwatch.StartNew();
            var data = new float[3 * width * height];
            var plane = width * height;
            for (var i = 0; i < plane; i++)
            {
                var v = ((gray[i] / 255f) - 0.5f) / 0.5f;
                data[i] = v;
                data[plane + i] = v;
                data[plane * 2 + i] = v;
            }
            var tensor = new DenseTensor<float>(new Memory<float>(data), new[] { 1, 3, height, width });
            using var outputs = _session.Run(new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("x", tensor) });
            var logits = outputs.First().AsTensor<float>();
            var dims = logits.Dimensions.ToArray();
            if (dims.Length != 3) return Fail("line-ocr-output-rank", width, height);
            int steps = dims[1], classes = Math.Min(dims[2], _dict.Length + 2);
            var chars = new List<string>();
            var confs = new List<double>();
            int prev = 0;
            for (var t = 0; t < steps; t++)
            {
                var best = 0;
                var bestVal = double.NegativeInfinity;
                for (var c = 0; c < classes; c++)
                {
                    var v = logits[0, t, c];
                    if (v > bestVal) { bestVal = v; best = c; }
                }
                if (best != 0 && best != prev)
                {
                    var ch = best <= _dict.Length ? _dict[best - 1] : " ";
                    chars.Add(ch);
                    confs.Add(Math.Clamp(bestVal, 0.0, 1.0));
                }
                prev = best;
            }
            sw.Stop();
            var confAvg = confs.Count > 0 ? confs.Average() : 0;
            var confMin = confs.Count > 0 ? confs.Min() : 0;
            var text = string.Concat(chars);
            InkProbe.Log($"LINEO CR out='{text}' avg={confAvg:F3} min={confMin:F3} W={width} ms={sw.ElapsedMilliseconds}");
            return new OcrLineResult(true, text, confAvg, confMin, width, height, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            InkProbe.Log("LINEO CR run fail " + ex.GetType().Name + " " + ex.Message);
            return Fail(ex.GetType().Name, width, height);
        }
    }

    private static OcrLineResult Fail(string error, int w, int h) => new(false, "", 0, 0, w, h, 0, error);
}
