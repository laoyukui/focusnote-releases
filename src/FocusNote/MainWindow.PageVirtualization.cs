using Microsoft.UI.Xaml;

namespace FocusNote;

public sealed partial class MainWindow
{
    // ==================== 视口外页面折叠 ====================
    //
    // 0.9.69：大 PDF（实测 87MB / 260 页）缩放卡的根因不是位图预取，也不是菜单按钮
    // 反向缩放，而是 ScaleTransform 每帧都要让**全部 260 张纸**参与合成。
    // --zoom-frame-prof 在同一本讲义上实测（20 帧平均）：
    //   原样 95.5ms/帧；关低清 97.8ms；不写滚动条高度 89.4ms；
    //   折叠远处纸面 31.0ms；只折叠阴影 71.6ms。
    // 所以把离视口够远的页从视觉树上摘掉（Visibility.Collapsed），纸面坐标
    // 全靠 Canvas.SetLeft/Top 固定，折叠不会影响其它页的位置。
    //
    // 只在「页多」时启用：小本子的合成开销本来就小，多做一次遍历没意义。

    private const int VirtualizePageThreshold = 24;

    /// <summary>探针/应急开关：设了 FOCUSNOTE_NO_PAGE_VIRT=1 就退回旧行为。</summary>
    private static readonly bool PageVirtualizationDisabled =
        Environment.GetEnvironmentVariable("FOCUSNOTE_NO_PAGE_VIRT") == "1";

    private bool _pageVirtualizationActive;

    /// <summary>
    /// 视口上下各留 2~3 屏的余量：位图清理/低清预取的活动范围都在里面，
    /// 快速翻页时不会因为页面还没「放回来」而露出空白。
    /// </summary>
    private void UpdatePageVisibility()
    {
        if (PageVirtualizationDisabled) return;

        var session = _active;
        if (session is null || session.Pages.Count < VirtualizePageThreshold
            || Viewport.ActualHeight <= 0)
        {
            if (_pageVirtualizationActive) RestoreAllPages();
            return;
        }

        var view = Viewport.ActualHeight / Math.Max(0.01, _zoom);
        var top = _scrollY - view * 2;
        var bottom = _scrollY + view * 3;

        foreach (var page in session.Pages)
        {
            var show = page.Top + page.H >= top && page.Top <= bottom;
            if (show != page.VirtualHidden) continue;

            page.VirtualHidden = !show;
            var visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (page.Frame.Visibility != visibility) page.Frame.Visibility = visibility;
            if (page.Shadow.Visibility != visibility) page.Shadow.Visibility = visibility;
        }

        _pageVirtualizationActive = true;
    }

    /// <summary>切回小本子 / 关掉文档时把折叠过的页全部放回来。</summary>
    private void RestoreAllPages()
    {
        foreach (var session in _sessions)
            foreach (var page in session.Pages)
            {
                if (!page.VirtualHidden) continue;
                page.VirtualHidden = false;
                page.Frame.Visibility = Visibility.Visible;
                page.Shadow.Visibility = Visibility.Visible;
            }

        _pageVirtualizationActive = false;
    }
}
