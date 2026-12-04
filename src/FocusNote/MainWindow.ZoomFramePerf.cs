using System.Diagnostics;
using FocusNote.Services;
using Microsoft.UI.Xaml;

namespace FocusNote;

/// <summary>
/// 缩放帧剖析（--zoom-frame-prof）：把「跟手的那一段」和「停手补图的那一段」分开量。
///
/// 背景：0.9.57 已经修过停手后「缩小/微调也按 3600 宽重渲」的判据问题。
/// 大文件仍卡时，嫌疑换成两个跟缩放走、且只在大文件上变重的东西：
///   1. ApplyViewTransform 每帧给**所有标签的所有页**写「⋯」按钮反向缩放；
///   2. 缩放改了 scrollY → SetScroll 判定为移动 → 每 35ms 启动一轮 480 宽低清预取。
/// 本探针用同一串缩放动作跑三遍 A/B：原样 / 关低清 / 关低清+关菜单循环，
/// 输出每帧主线程耗时、停手补图耗时、低清渲染张数，靠数字定位是哪一段。
///
/// 启动：FOCUSNOTE_TILE_PDF=&lt;PDF&gt; FOCUSNOTE_BITMAP_LOG=1 --zoom-frame-prof
/// 建议同时设 FOCUSNOTE_PROBE_LOG 指向独立日志，别覆盖用户正在写的 ink.log。
/// </summary>
public partial class MainWindow
{
    public async Task ZoomFrameProfForTestAsync()
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("FOCUSNOTE_TILE_PDF");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                InkProbe.Log("ZOOM-FRAME fail 没设 FOCUSNOTE_TILE_PDF");
                return;
            }

            await LoadPdfFromPathAsync(path);
            await Task.Delay(1500);
            if (_active is not { Doc: not null, Pages.Count: > 0 } s)
            {
                InkProbe.Log("ZOOM-FRAME fail 没打开 PDF");
                return;
            }

            const int frames = 20;
            // 把视口以外的页整个收掉（只用于 A/B 验证「合成层要不要处理全部 260 页」）
        void HideFarPages(bool hide, bool shadowOnly = false, bool frameOnly = false)
        {
            if (_active is null) return;
            var view = Viewport.ActualHeight / Math.Max(0.01, _zoom);
            var top = _scrollY - view * 2;
            var bottom = _scrollY + view * 3;
            foreach (var p in _active.Pages)
            {
                var vis = !hide || (p.Top + p.H >= top && p.Top <= bottom)
                    ? Visibility.Visible : Visibility.Collapsed;
                if (!frameOnly) p.Shadow.Visibility = vis;
                if (!shadowOnly) p.Frame.Visibility = vis;
            }
        }

        async Task<(double FrameMs, double MenuMs, double SettleMs, int LowKicks,
                        int LowPainted, int HighRenders)> Run(
                            bool skipMenu, bool suppressLowRes, bool skipThumbHeight, bool hideFar,
                            bool shadowOnly = false, bool frameOnly = false)
            {
                // 每轮都回到 100% 并把位图补稳，保证三遍的起点一致
                _zoomSettleTimer?.Stop();
                if (Math.Abs(_zoom - 1.0) > 0.0005) ZoomAt(1.0, ViewportCenter);
                await Task.Delay(200);
                await EnsurePageBitmapsAsync();

                _zoomPerfSkipMenuLoop = skipMenu;
                _zoomPerfSuppressLowRes = suppressLowRes;
                _zoomPerfSkipThumbHeight = skipThumbHeight;
                if (hideFar) HideFarPages(true, shadowOnly, frameOnly);
                else RestoreAllPages();
                _zoomPerfMenuTicks = 0;
                _zoomPerfLowResKicks = 0;
                _zoomPerfLowResPainted = 0;
                _zoomPerfRenders = 0;

                var frameWatch = Stopwatch.StartNew();
                for (var i = 0; i < frames; i++)
                {
                    // 100% → 138%，每帧 2%，和捏合的量级接近
                    ZoomAt(1.0 + i * 0.02, ViewportCenter);
                    await Task.Delay(16);
                }
                var frameMs = frameWatch.Elapsed.TotalMilliseconds / frames;

                // 先把页面都放回来，再量停手补图（否则量到的是「隐藏态」的补图）。
                // 必须走 RestoreAllPages 同步标志位，直接写 Visibility 会让正式折叠逻辑
                // 以为页面已经折叠过而跳过，测出来的就是「折叠失效」的旧行为。
                RestoreAllPages();

                // 停手后那一轮：手动跑，避免 260ms 定时器把计时切碎
                _zoomSettleTimer?.Stop();
                var settleWatch = Stopwatch.StartNew();
                await EnsurePageBitmapsAsync();
                var settleMs = settleWatch.Elapsed.TotalMilliseconds;

                var menuMs = _zoomPerfMenuTicks * 1000.0 / Stopwatch.Frequency;
                return (frameMs, menuMs, settleMs,
                        _zoomPerfLowResKicks, _zoomPerfLowResPainted, _zoomPerfRenders);
            }

            var normal   = await Run(false, false, false, false);
            var noLow    = await Run(false, true,  false, false);
            var noHeight = await Run(false, true,  true,  false);
            var hidden   = await Run(false, false, false, true);
            var noShadow = await Run(false, false, false, true, shadowOnly: true);
            var noFrame  = await Run(false, false, false, true, frameOnly: true);
            var bare     = await Run(true,  true,  true,  false);

            InkProbe.Log($"ZOOM-FRAME pages={s.Pages.Count} frames={frames} " +
                        $"normal frame={normal.FrameMs:F1}ms menu={normal.MenuMs:F0}ms " +
                        $"settle={normal.SettleMs:F0}ms lowKick={normal.LowKicks} " +
                        $"lowPaint={normal.LowPainted} high={normal.HighRenders} | " +
                        $"noLow frame={noLow.FrameMs:F1}ms menu={noLow.MenuMs:F0}ms " +
                        $"settle={noLow.SettleMs:F0}ms high={noLow.HighRenders} | " +
                        $"noHeight frame={noHeight.FrameMs:F1}ms menu={noHeight.MenuMs:F0}ms " +
                        $"settle={noHeight.SettleMs:F0}ms high={noHeight.HighRenders} | " +
                        $"hidden frame={hidden.FrameMs:F1}ms menu={hidden.MenuMs:F0}ms " +
                        $"settle={hidden.SettleMs:F0}ms high={hidden.HighRenders} | " +
                        $"noShadow frame={noShadow.FrameMs:F1}ms high={noShadow.HighRenders} | " +
                        $"noFrame frame={noFrame.FrameMs:F1}ms high={noFrame.HighRenders} | " +
                        $"bare frame={bare.FrameMs:F1}ms menu={bare.MenuMs:F0}ms " +
                        $"settle={bare.SettleMs:F0}ms high={bare.HighRenders}");

            _zoomPerfSkipMenuLoop = false;
            _zoomPerfSuppressLowRes = false;
            _zoomPerfSkipThumbHeight = false;
            _menuButtonScale = double.NaN;   // 让下一帧把菜单按钮全部补回正确倍率
            ApplyViewTransform();
            InkProbe.Log("ZOOM-FRAME done");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"ZOOM-FRAME fail {ex.GetType().Name} {ex.Message}");
        }
    }
}
