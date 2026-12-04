using FocusNote.Services;

namespace FocusNote;

/// <summary>
/// 缩放崩溃复现（0.9.76）：<c>--open-title X --zoom-note-probe</c>。
///
/// 为什么需要它：0.9.73~0.9.75 连续三个版本都在「缩小 → 停手 260ms → 重建纸面」
/// 这一段崩（Microsoft.UI.Xaml.dll / 0xC000027B），但 <c>--paper-stress</c> 复现不出来 ——
/// 它直接改 <c>_zoom</c> 字段，倍率被 <see cref="GridPixelScale"/> 的 2.0 天花板压住，
/// 也跳过了布局、视口度量、附近页补墨迹层这一整套真实副作用。
///
/// 这里走真正的 <see cref="ZoomAt"/>：缩小后视口变大，原本在屏幕外的页会进入
/// 「附近」范围，于是要现建墨迹层（日志里 touched=3→4 就是它），
/// 纸面位图也要按新倍率重出一张。这三件事叠在一起才是崩点。
/// </summary>
public partial class MainWindow
{
    public async Task ZoomNoteProbeForTestAsync()
    {
        const string tag = "ZOOM-NOTE";

        try
        {
            await WhenWindowReadyAsync();

            if (_active is not { } session)
            {
                InkProbe.Log($"{tag} fail 没有打开中的笔记");
                Title = $"{tag} fail no-session";
                return;
            }

            InkProbe.Log($"{tag} start title={session.Entry.Title} pages={session.Pages.Count} " +
                         $"zoom={_zoom:0.###} scale={GridPixelScale:0.###}");

            // 真实缩放序列：先缩到纸面位图倍率掉出 2.0 天花板（那时才会真的重画），
            // 来回三趟，正好是用户「缩一缩看看全局、再放大接着写」的动作。
            double[] steps =
            [
                0.85, 0.72, 0.64, 0.55,
                1.00, 1.30, 0.64,
                1.00, 0.58, 0.70,
                1.00, 0.64, 1.00,
            ];

            for (var i = 0; i < steps.Length; i++)
            {
                ZoomAt(steps[i], ViewportCenter);

                // 260ms 停手定时器 + 高清重渲，留足一轮的时间
                await Task.Delay(600);

                var mem = System.Diagnostics.Process.GetCurrentProcess();
                InkProbe.Log($"{tag} i={i} zoom={_zoom:0.###} scale={GridPixelScale:0.###} " +
                             $"cache={_paperCache.Count} " +
                             $"ws={mem.WorkingSet64 / (1024 * 1024)}MB");
            }

            InkProbe.Log($"{tag} done steps={steps.Length}");
            Title = $"{tag} done";
        }
        catch (Exception ex)
        {
            InkProbe.Log($"{tag} fail " + ex);
            Title = $"{tag} fail " + ex.GetType().Name;
        }
    }
}
