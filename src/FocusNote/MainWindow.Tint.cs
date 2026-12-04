using System.Runtime.InteropServices.WindowsRuntime;
using WinRT;
using Windows.Graphics.Imaging;
using FocusNote.Services;

namespace FocusNote;

/// <summary>
/// 纸张底色（0.9.50）的自检入口。
///
/// 底色是「纸型 × 米黄/纯白」的组合，出图、遮盖、导出三处都得跟着变，
/// 任何一处漏掉的表现都是「看起来只是颜色不对」，肉眼看代码很难判定，所以留一条能出图的探针。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 自检（命令行 <c>--tint-demo=输出png|white</c>）：在**探针库**里新建一本网格笔记、
    /// 插一条空白、切到指定底色，再把窗口渲染成 PNG。
    ///
    /// 核对三件事：
    /// ① 纸底颜色对不对（米黄 #FBF4E2 / 纯白 #FFFFFF）；
    /// ② 格子线还在，且仍是暖棕 #C4BCA8；
    /// ③ 空白书写区那条缝和纸底是同一个颜色 —— 只改底图、忘了刷纸底色板时，这里会横着露一道白杠。
    ///
    /// ⚠️ 只允许在 FOCUSNOTE_LIBRARY 指定的临时库里跑：这条探针会新建笔记，
    /// 绝不能落到用户的真库里（和 ROLL-PROBE 同一个规矩）。
    /// </summary>
    public async Task TintDemoForTestAsync(string outputPath, string tint)
    {
        try
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
            {
                InkProbe.Log("TINT-DEMO refuse 必须设 FOCUSNOTE_LIBRARY，别往真库里建自检笔记");
                Title = "TINT-DEMO refuse 必须设 FOCUSNOTE_LIBRARY";
                return;
            }

            tint = PaperTint.Clean(tint);

            var entry = NoteLibrary.Current.CreateNote(null, $"底色自检-{tint}", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await WhenWindowReadyAsync();

            if (_active is not { Pages.Count: > 0 } session)
            {
                InkProbe.Log("TINT-DEMO 打开笔记失败");
                Title = "TINT-DEMO open fail";
                return;
            }

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);

            // 插一条空白：底图会在这里断开，露出来的就是纸底色板
            await InsertBandAsync(session, page, page.H * 0.45, DefaultBandHeightForView());

            await SetNoteTintAsync(session, tint);

            // 几笔深色墨迹，用来确认底色没把格线和笔迹一起冲掉
            AddProbeStroke(page, 60, 120, 360, 120);
            AddProbeStroke(page, 60, 220, 460, 220);

            SetScroll(page.Top);
            await Task.Delay(600);
            await LetCompositorSettleAsync();

            // 页面的墨迹在独立合成层，RenderTargetBitmap 抓不到笔迹 —— 这里只看纸面，够用
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(Root);

            var pixels = (await bitmap.GetPixelsAsync()).ToArray();

            using var file = File.Create(outputPath);
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                file.AsRandomAccessStream());

            encoder.SetPixelData(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

            await encoder.FlushAsync();

            InkProbe.Log($"TINT-DEMO tint={tint} bands={page.Bands.Count} "
                         + $"baseSrc={(page.Background.Source is null ? "null" : "ok")} "
                         + $"{bitmap.PixelWidth}x{bitmap.PixelHeight} -> {outputPath}");
            Title = $"TINT-DEMO {tint} {bitmap.PixelWidth}x{bitmap.PixelHeight}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("TINT-DEMO fail " + ex);
            Title = "TINT-DEMO fail " + ex.Message;
        }
    }

    /// <summary>
    /// 回归自检（命令行 <c>--paper-stress</c>，必须设 FOCUSNOTE_LIBRARY）：
    /// 模拟用户「切底色 → 切纸型 → 放大」反复若干轮，逐轮记录缓存条目数 / 底图像素倍率 / 工作集。
    ///
    /// 0.9.51 的崩法：底图上限 8 且只清不释放，六轮下来缓存里全是大图，
    /// 合成层 fail-fast（0xC000027B），日志停在最后一条 paper build。
    /// 修复后应当看到：scale 封顶 2.0、cache 始终 ≤ 4、内存基本不涨。
    /// </summary>
    public async Task PaperStressForTestAsync()
    {
        const string tag = "PAPER-STRESS";

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
        {
            InkProbe.Log($"{tag} refuse 必须设 FOCUSNOTE_LIBRARY，别往真库里建自检笔记");
            Title = $"{tag} refuse";
            return;
        }

        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "底图压力自检", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await WhenWindowReadyAsync();

            if (_active is not { Pages.Count: > 0 } session)
            {
                InkProbe.Log($"{tag} open fail");
                Title = $"{tag} open fail";
                return;
            }

            var page = session.Pages[0];
            var originalZoom = _zoom;

            for (var i = 0; i < 10; i++)
            {
                // 0.9.73：纸只有纯白，这一轮改成在「横线 / 网格」两种纸型间切换，
                // 验证换了新线色以后底图缓存和内存仍不涨
                var tint = PaperTint.White;
                var kind = i % 2 == 0 ? PaperKind.Lined : PaperKind.Grid;

                await SetNoteTintAsync(session, tint);
                await SetPagePaperAsync(session, page, kind);

                // 在两档缩放之间来回跳，模拟用户放大/缩小后停手
                _zoom = i % 2 == 0 ? 2.6 : 1.3;
                await RebuildPaperForZoomAsync();

                var ws = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
                InkProbe.Log($"{tag} i={i} zoom={_zoom:0.00} scale={GridPixelScale:0.00} "
                             + $"cache={_paperCache.Count} ws={ws}MB");
                await Task.Delay(80);
            }

            _zoom = originalZoom;
            await RebuildPaperForZoomAsync();
            InkProbe.Log($"{tag} done cache={_paperCache.Count}");
            Title = $"{tag} done cache={_paperCache.Count}";
        }
        catch (Exception ex)
        {
            InkProbe.Log($"{tag} fail " + ex);
            Title = $"{tag} fail " + ex.Message;
        }
    }

    /// <summary>
    /// 纸张样式自检（命令行 <c>--paper-style-probe</c>）：
    /// 直接在内存位图上跑 <see cref="FillPaperPixels"/>，核对四项硬指标（0.9.129 版）：
    /// ① 纸边留白＝PageInset，留白处必须是纸色；② 最外圈线与内部格线同色（不再加深）；
    /// ③ 格距等分，第一条线的位置＝PageInset + 纸芯 / 格数，线色＝ScreenGridRgb/ScreenRuledRgb；
    /// ④ 横线纸上不再有任何竖线（淡红批改线已删）。
    /// 不建笔记、不碰真库。
    /// </summary>
    public unsafe void PaperStyleProbeForTest()
    {
        try
        {
            const int size = 240;

            foreach (var kind in new[] { PaperKind.Grid, PaperKind.Lined })
            {
                using var bitmap = new SoftwareBitmap(
                    BitmapPixelFormat.Bgra8, size, size, BitmapAlphaMode.Premultiplied);
                FillPaperPixels(bitmap, size, size, kind, 1, PaperTint.White, dark: false);

                using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read);
                using var reference = buffer.CreateReference();
                var access = reference.As<IMemoryBufferByteAccess>();
                access.GetBuffer(out var raw, out var capacity);
                var stride = buffer.GetPlaneDescription(0).Stride;
                var span = new Span<byte>(raw, (int)capacity);

                var (lr, lg, lb) = kind == PaperKind.Grid
                    ? PaperTint.ScreenGridRgb(false, PaperTint.White)
                    : PaperTint.ScreenRuledRgb(false, PaperTint.White);
                var baseStep = kind == PaperKind.Grid ? PaperTint.GridStep : PaperTint.RuledStep;
                var inset = (int)PaperTint.PageInset;
                var inner = size - 1 - 2 * inset;

                // 和 FillPaperPixels 用同一套等分算法，才能算出“应该在第几行/列”
                var cells = Math.Max(1, (int)Math.Round(inner / baseStep));
                var step = inner / (double)cells;
                var firstInner = (int)Math.Round(inset + step);

                // ① 纸边留白处必须是纸色（白纸 → 纯白）
                var marginOk = IsProbeColor(span, stride, 2, 2, 0xFF, 0xFF, 0xFF)
                               && IsProbeColor(span, stride, inset - 3, 60, 0xFF, 0xFF, 0xFF);

                // ② 最外圈线 = 内部格线色
                var frameOk = IsProbeColor(span, stride, inset, 60, lr, lg, lb);

                // ③ 框内第一条横线
                var firstRow = -1;
                for (var y = inset + 2; y < size; y++)
                {
                    if (!IsProbeColor(span, stride, inset + 6, y, 0xFF, 0xFF, 0xFF)) { firstRow = y; break; }
                }

                var lineOk = firstRow == firstInner;
                if (lineOk) lineOk = IsProbeColor(span, stride, inset + 6, firstRow, lr, lg, lb);

                // ④ 竖线：网格纸在框内第一格；横线纸整页都不该有竖线
                var firstCol = -1;
                for (var x = inset + 2; x < size; x++)
                {
                    if (!IsProbeColor(span, stride, x, inset + 6, 0xFF, 0xFF, 0xFF)) { firstCol = x; break; }
                }

                var verticalOk = kind == PaperKind.Grid
                    ? firstCol == firstInner
                    : firstCol < 0;

                var pass = marginOk && frameOk && lineOk && verticalOk;
                InkProbe.Log($"PAPER-STYLE {kind} inset={inset} cells={cells} step={step:0.##}"
                             + $" firstLine={firstRow}/{firstInner} color=#{lr:X2}{lg:X2}{lb:X2}"
                             + $" firstCol={firstCol}"
                             + $" margin={(marginOk ? "ok" : "BAD")} frameok={(frameOk ? "ok" : "BAD")}"
                             + $" {(pass ? "PASS" : "FAIL")}");
            }

            InkProbe.Log($"PAPER-STYLE constants grid={PaperTint.GridStep:0} "
                         + $"ruled={PaperTint.RuledStep:0} inset={PaperTint.PageInset:0} "
                         + $"weight={PaperTint.LineWeightDip:0.##}DIP bg=#FFFFFF");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"PAPER-STYLE FAIL {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>自检用：取位图上某点，比对 BGRA 是否等于给定 RGB。</summary>
    private static bool IsProbeColor(Span<byte> span, int stride, int x, int y, byte r, byte g, byte b)
    {
        if (x < 0 || y < 0) return false;
        var o = y * stride + x * 4;
        if (o + 3 >= span.Length) return false;
        return span[o] == b && span[o + 1] == g && span[o + 2] == r;
    }
}
