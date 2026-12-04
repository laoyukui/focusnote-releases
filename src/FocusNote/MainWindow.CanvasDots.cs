using FocusNote.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace FocusNote;

/// <summary>
/// 画布点阵（0.9.73）：编辑页纸背后那层「22 DIP 一个点」的底纹，照 UI 预览稿做的。
///
/// 为什么不用位图平铺：WinUI 的 ImageBrush 没有 TileMode，铺不出重复点阵；
/// 按视口大小现画一张位图又会在 200% DPI 下糊成一片灰，窗口一拉还得重新分配几十 MB。
/// 现在用一个 <see cref="Path"/> 装一整组小圆几何 —— 单元素、单次绘制，缩放都是矢量的。
///
/// 约束：
/// · 只加在 <c>Viewport</c> 最底层（声明在 PagesHost 之前），绝不插进 PagesHost，
///   否则点阵会跟着页面缩放/平移跑，纸一动点就动。
/// · 不吃指针（IsHitTestVisible=False），笔和触摸照旧落在纸面上。
/// · 窗口拉伸时按 110ms 节流重铺，拖边框不会每帧重建几千个几何。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>点阵间距（DIP），和预览稿的 22px 一致。</summary>
    private const double CanvasDotStep = 22;

    /// <summary>点的半径（DIP）：直径 ~2.1，白纸上是个柔和的灰点，不像噪点。</summary>
    private const double CanvasDotRadius = 1.05;

    private DispatcherQueueTimer? _canvasDotTimer;
    private double _canvasDotW;
    private double _canvasDotH;

    /// <summary>挂一次就够：视口尺寸变化（切页 / 拉窗口 / 收放侧栏）都由 SizeChanged 兜住。</summary>
    private void AttachCanvasDots()
    {
        Viewport.SizeChanged += (_, _) => ScheduleCanvasDots();
        ScheduleCanvasDots();
    }

    /// <summary>节流重铺：停掉上一次的计时器再起，拖动窗口期间只有最后一次真正执行。</summary>
    private void ScheduleCanvasDots()
    {
        if (_canvasDotTimer is null)
        {
            _canvasDotTimer = DispatcherQueue.CreateTimer();
            _canvasDotTimer.Interval = TimeSpan.FromMilliseconds(110);
            _canvasDotTimer.IsRepeating = false;
            _canvasDotTimer.Tick += (_, _) => RebuildCanvasDots();
        }

        _canvasDotTimer.Stop();
        _canvasDotTimer.Start();
    }

    private void RebuildCanvasDots()
    {
        if (CanvasDots is null) return;

        var w = Viewport.ActualWidth;
        var h = Viewport.ActualHeight;

        if (w < 1 || h < 1)
        {
            CanvasDots.Data = null;
            _canvasDotW = _canvasDotH = 0;
            return;
        }

        // 尺寸没真的变（只是主题切换之类的重排）就别白建一遍几何
        if (Math.Abs(w - _canvasDotW) < 0.5 && Math.Abs(h - _canvasDotH) < 0.5) return;

        _canvasDotW = w;
        _canvasDotH = h;

        var group = new GeometryGroup();

        // 点在格子中心（step/2 起），和预览稿的铺法一致；最后一列/行超出视口就不画
        for (var y = CanvasDotStep / 2; y < h; y += CanvasDotStep)
        {
            for (var x = CanvasDotStep / 2; x < w; x += CanvasDotStep)
            {
                group.Children.Add(new EllipseGeometry
                {
                    Center = new Point(x, y),
                    RadiusX = CanvasDotRadius,
                    RadiusY = CanvasDotRadius
                });
            }
        }

        CanvasDots.Data = group;
        InkProbe.Log($"canvas dots {w:0}x{h:0} n={group.Children.Count}");
    }
}
