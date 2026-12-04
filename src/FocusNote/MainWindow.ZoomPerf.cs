using FocusNote.Services;

namespace FocusNote;

/// <summary>
/// 缩放卡顿自检（0.9.57）：量化「一次缩放动作会触发多少页高清重渲」。
///
/// 背景：缩放本身只改 RenderTransform（GPU，流畅），卡顿来自停手 260ms 后
/// EnsurePageBitmapsCoreAsync 里的高清重渲——单页 57~80ms 渲染 + UI 线程上传几十 MB。
/// 旧判据 BitmapZoom &lt; 5.52 与当前缩放无关，导致缩小/微调也全部重渲。
///
/// 探针用同一份样张、同一串缩放动作，分别跑新判据和旧判据，对比重渲页数：
///   ZOOM-PERF new shrink=0 tiny=0 big=3 | old shrink=3 tiny=3 big=3
/// 数字来自 _zoomPerfRenders（每渲一页 +1），不依赖截图或主观感受。
///
/// 启动：FOCUSNOTE_TILE_PDF=&lt;样张.pdf&gt; --zoom-perf
/// </summary>
public partial class MainWindow
{
    public async Task ZoomPerfForTestAsync()
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("FOCUSNOTE_TILE_PDF");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                InkProbe.Log("ZOOM-PERF fail 没设 FOCUSNOTE_TILE_PDF");
                return;
            }

            await LoadPdfFromPathAsync(path);
            await Task.Delay(1500);
            if (_active is not { Doc: not null, Pages.Count: > 0 } s)
            {
                InkProbe.Log("ZOOM-PERF fail 没打开 PDF");
                return;
            }

            // 每次测量前把视口附近页强制打回「无高清图」，让重渲次数只取决于判据。
            //  Initializes to a clean state: drop every page bitmap, then settle at 100%.
            async Task ResetAt(double zoom)
            {
                _zoomPerfOldRule = false;              // 复位时不走旧判据，避免影响基线
                ZoomAt(zoom, ViewportCenter);
                _zoomSettleTimer?.Stop();
                foreach (var p in s.Pages)
                {
                    SetPageBitmap(p, null);
                    p.HasBitmap = false;
                    p.BitmapRequested = false;
                    p.BitmapZoom = 0;
                    ClearPatch(p);
                }
                await EnsurePageBitmapsAsync();
                await Task.Delay(300);
            }

            // 测一次缩放动作的重渲页数：复位到 startZoom → 设判据 → ZoomAt → 等 settle 跑完。
            async Task<int> Measure(bool oldRule, double startZoom, double targetZoom)
            {
                await ResetAt(startZoom);
                _zoomPerfOldRule = oldRule;
                _zoomPerfRenders = 0;
                ZoomAt(targetZoom, ViewportCenter);
                _zoomSettleTimer?.Stop();
                await EnsurePageBitmapsAsync();
                return _zoomPerfRenders;
            }

            // 三个代表性动作：
            //   shrink 100%→67%（缩小，旧判据会白白重渲）、
            //   tiny   100%→106%（捏合微调，旧判据也会重渲）、
            //   big    100%→200%（真的放大，新旧都该重渲）。
            var newShrink = await Measure(false, 1.0, 0.67);
            var newTiny   = await Measure(false, 1.0, 1.06);
            var newBig    = await Measure(false, 1.0, 2.0);

            var oldShrink = await Measure(true, 1.0, 0.67);
            var oldTiny   = await Measure(true, 1.0, 1.06);
            var oldBig    = await Measure(true, 1.0, 2.0);

            InkProbe.Log(
                $"ZOOM-PERF new shrink={newShrink} tiny={newTiny} big={newBig} | " +
                $"old shrink={oldShrink} tiny={oldTiny} big={oldBig} " +
                $"pages={s.Pages.Count}");

            _zoomPerfOldRule = Environment.GetEnvironmentVariable("FOCUSNOTE_ZOOM_OLD_RULE") == "1";
            InkProbe.Log("ZOOM-PERF done");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"ZOOM-PERF fail {ex.GetType().Name} {ex.Message}");
        }
    }
}
