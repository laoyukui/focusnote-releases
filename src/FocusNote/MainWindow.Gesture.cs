using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using WinRT;
using Windows.Foundation;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using StoredLayer = FocusNote.Services.NoteStore.StoredLayer;


namespace FocusNote;

public sealed partial class MainWindow
{
    // ==================== 滚动与缩放 ====================

    /// <summary>
    /// 纵向可滚动的最大值，单位是「内容坐标」（也就是没缩放时的 DIP）。
    /// 上下呼吸空间 PageTopPad/PageBottomPad 是屏幕尺寸、不参与缩放，所以要除以 zoom 换回内容坐标。
    /// </summary>
    private double MaxScroll => Math.Max(0,
        _contentHeight + (PageTopPad + PageBottomPad - Viewport.ActualHeight) / _zoom);

    private void SetScroll(double y)
    {
        var clamped = Math.Clamp(y, 0, MaxScroll);
        var delta = clamped - _scrollY;
        var moved = Math.Abs(delta) > 0.5;
        _scrollY = clamped;

        // 0.9.22 诊断：笔按在纸上时页面绝不该动。真动了就说明有别的东西在推纸
        // （手掌被当成平移、布局重算让 MaxScroll 变小后 clamp、某条自动滚动…）。
        // 只在这条罕见路径上写日志，对书写性能没有影响。
        if (moved && _writingDown)
            InkProbe.Log($"SCROLL while-writing {clamped - delta:F0}->{clamped:F0} "
                         + $"dy={delta:F1} tool={_tool}");

        // 给预取一个方向（0.7.6）：手指往哪边滑就先铺哪边的页。
        // 阈值取 0.5，和「算不算动了」同一个口径，免得抖动把方向反复翻。
        if (delta > 0.5) _scrollDir = 1;
        else if (delta < -0.5) _scrollDir = -1;

        ApplyViewTransform();

        UpdateCurrentPageFromScroll();
        UpdateScrollThumb();

        if (moved)
        {
            // 两条路并行：低清预取让滚动中就有内容，防抖那一轮负责停手后换高清
            ScheduleBitmapRefresh();
            KickLowResPrefetch();
        }

        UpdateAddPageButton();
        UpdatePageVisibility();
    }

    /// <summary>
    /// 把 (缩放, 横向偏移, 纵向偏移) 三个状态写到画布变换上。
    /// 屏幕位置 = 内容坐标 × zoom + offset。
    /// 横向：内容比视口窄就居中，比视口宽才允许左右拖（_scrollX 是内容坐标）。
    /// </summary>
    private void ApplyViewTransform()
    {
        PageZoom.ScaleX = _zoom;
        PageZoom.ScaleY = _zoom;

        // 每页右上角「⋯」按屏幕固尺寸显示：缩到 35% 时按钮也必须还是 40 DIP，
        // 否则只有 14 DIP，手指根本点不到。只在缩放真变了时写一次，滚动不碰它。
        var inv = 1.0 / _zoom;
        if (Math.Abs(inv - _menuButtonScale) > 0.001)
        {
            _menuButtonScale = inv;

            // 缩放帧耗时探针：这一圈要遍历所有标签、所有页，页数一多就是逐帧成本。
            // _zoomPerfSkipMenuLoop 只给 --zoom-frame-prof 做 A/B，正常跑恒为 false。
            var menuTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_zoomPerfSkipMenuLoop)
            {
                foreach (var session in _sessions)
                    foreach (var page in session.Pages)
                        if (page.MenuScale is { } scale)
                        {
                            scale.ScaleX = inv;
                            scale.ScaleY = inv;
                        }
            }
            _zoomPerfMenuTicks += System.Diagnostics.Stopwatch.GetTimestamp() - menuTicks;
        }

        // 选中框和手柄是按「屏幕尺寸固定」画的，缩放一变就得重算（没选中时立即返回）
        UpdateImageOverlay();
        // PageTopPad 是页面顶部的呼吸空间，让第一页不要贴着工具栏
        PageOffset.Y = PageTopPad - _scrollY * _zoom;

        var viewW = Viewport.ActualWidth;
        if (viewW <= 0) return;

        var scaledW = _contentWidth * _zoom;
        if (scaledW <= viewW + 0.5)
        {
            _scrollX = 0;
            PageOffset.X = (viewW - scaledW) / 2;
        }
        else
        {
            var maxX = Math.Max(0, _contentWidth - viewW / _zoom);
            _scrollX = Math.Clamp(_scrollX, 0, maxX);
            PageOffset.X = -_scrollX * _zoom;
        }
    }

    /// <summary>当前写到「⋯」按钮上的反向缩放，避免每帧都重设一遍。</summary>
    private double _menuButtonScale = 1.0;

    /// <summary>视口 40% 处落在哪一页，哪一页就算「当前页」。页码、清空都看它。</summary>
    private void UpdateCurrentPageFromScroll()
    {
        if (_active is null || _active.Pages.Count == 0) return;

        var probe = _scrollY + (Viewport.ActualHeight * 0.4 - PageTopPad) / _zoom;

        // 页 Top 是单调递增的，直接二分。以前每帧从头扫一遍 260 页 ——
        // 单次只有几微秒，但它是**每一帧**都跑的（滚动、捏合、惯性都调 SetScroll），
        // 260 页的讲义在 120Hz 屏上就是每秒 3 万次多余比较。
        var pages = _active.Pages;
        var lo = 0;
        var hi = pages.Count - 1;
        var index = 0;

        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (probe >= pages[mid].Top)
            {
                index = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (index == _pageIndex) return;

        _pageIndex = index;
        _active.PageIndex = index;
        UpdatePager();
    }

    private void UpdateScrollThumb()
    {
        var content = _contentHeight * _zoom + PageTopPad + PageBottomPad;
        var view = Viewport.ActualHeight;
        if (content <= view + 1)
        {
            if (ScrollTrack.Opacity > 0) ScrollTrack.Opacity = 0;
            return;
        }

        var trackH = Math.Max(1, view - 20);
        var ratio = Math.Min(1, view / content);
        var thumbH = Math.Max(46, trackH * ratio);

        // 这三个属性都在手势的每一帧被写到。Height 是布局属性（只在真变了才写），
        // 位置走 RenderTransform —— 纯合成，不引起 measure/arrange。
        // --zoom-frame-prof 的 A/B 开关：验证「Height 每帧变化是否逼整棵树重新布局」。
        if (!_zoomPerfSkipThumbHeight && Math.Abs(ScrollThumb.Height - thumbH) > 0.5)
            ScrollThumb.Height = thumbH;

        var maxScroll = MaxScroll;
        var shift = maxScroll > 0.001 ? (trackH - thumbH) * (_scrollY / maxScroll) : 0;
        if (Math.Abs(ScrollThumbShift.Y - shift) > 0.3) ScrollThumbShift.Y = shift;

        if (ScrollTrack.Opacity < 1) ScrollTrack.Opacity = 1;

        // 只有滚动量真的变了才重置「1.2 秒后淡出」的计时器。
        // 每帧 Stop+Start 会让它永远跑不到点（滚动条再也不淡出），也没必要。
        if (Math.Abs(_thumbLastScroll - _scrollY) > 0.01)
        {
            _thumbLastScroll = _scrollY;
            _thumbTimer?.Stop();
            _thumbTimer?.Start();
        }
    }

    /// <summary>上一次更新滚动条时用的滚动量，只为了给「淡出计时器」判是否真的动了。</summary>
    private double _thumbLastScroll = double.NaN;

    // ==================== 拖动滚动条（0.6.3）====================
    //
    // 轨道以前是「只提示、不接收指针」，鼠标想挪只能靠滚轮，长讲义里要跳到中段得滚半天。
    // 现在做成真滚动条：按住滑块拖，点滑块的上下空白直接跳过去。
    //
    // ⚠️ 三处必须同时在位，少一处就出怪象：
    //  1. XAML 里 ScrollTrack 要有 Background（Transparent 也算）+ 去掉 IsHitTestVisible=False，
    //     否则根本收不到指针；12 宽是命中区，看得见的滑块只有 4 宽。
    //  2. IsInOverlay() 里必须登记 ScrollTrack：Viewport 的按下是 handledEventsToo 注册的，
    //     光设 e.Handled 挡不住，拖滑块时纸张会跟着一起平移。
    //  3. 淡出目标是 ScrollIdleOpacity 而不是 0 —— 淡没了用户不知道这儿能拖。

    /// <summary>滚动条闲置透明度：留一层淡影，提示可以拖。</summary>
    private const double ScrollIdleOpacity = 0.65;

    private bool _thumbDragging;
    private bool _thumbHover;

    /// <summary>按下点相对滑块顶部的偏移，拖动时保持这个偏移，滑块才不会「跳一下再跟手」。</summary>
    private double _thumbGrabOffset;

    /// <summary>滑块可走的纵向行程 = 轨道高 − 滑块高（与 UpdateScrollThumb 用同一套边界）。</summary>
    private double ScrollThumbTravel
    {
        get
        {
            var trackH = Math.Max(1, Viewport.ActualHeight - 20);   // 上下各 10 的 Margin
            var thumbH = ScrollThumb.ActualHeight > 0 ? ScrollThumb.ActualHeight : 46;
            return Math.Max(1, trackH - thumbH);
        }
    }

    private void ScrollTrack_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _thumbHover = true;
        if (ScrollTrack.Opacity > 0) ScrollTrack.Opacity = 1;
        ScrollThumb.Width = 6;   // 变粗一档，当鼠标指针的形状没法改（ProtectedCursor 本版不可用）
    }

    private void ScrollTrack_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 拖动中被捕获时也会收到 Exited，别把它当成「离开」把手感打断
        if (_thumbDragging) return;

        _thumbHover = false;
        ScrollThumb.Width = 4;
        if (ScrollTrack.Opacity > 0) ScrollTrack.Opacity = ScrollIdleOpacity;
    }

    private void ScrollTrack_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (MaxScroll <= 0.5) return;

        var y = e.GetCurrentPoint(ScrollTrack).Position.Y;
        var thumbH = ScrollThumb.ActualHeight > 0 ? ScrollThumb.ActualHeight : 46;
        var travel = ScrollThumbTravel;
        var top = ScrollThumbShift.Y;

        // 点在滑块上下的空白：先把滑块挪到指针下（等于快速跳转），再接着按拖动处理
        if (y < top - 1 || y > top + thumbH + 1)
        {
            top = Math.Clamp(y - thumbH / 2, 0, travel);
            SetScroll(top / travel * MaxScroll);
        }

        _thumbGrabOffset = Math.Clamp(y - top, 0, thumbH);
        _thumbDragging = true;
        ScrollTrack.Opacity = 1;
        try { ScrollTrack.CapturePointer(e.Pointer); } catch { }
        e.Handled = true;
    }

    private void ScrollTrack_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_thumbDragging) return;

        var y = e.GetCurrentPoint(ScrollTrack).Position.Y;
        var travel = ScrollThumbTravel;
        var top = Math.Clamp(y - _thumbGrabOffset, 0, travel);

        // 滑块位置 → 内容坐标：绝对映射而不是累加，手抖/丢帧也不会越拖越偏
        SetScroll(top / travel * MaxScroll);
        e.Handled = true;
    }

    private void ScrollTrack_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_thumbDragging) return;
        ScrollTrack.ReleasePointerCaptures();
        EndThumbDrag();
        e.Handled = true;
    }

    private void ScrollTrack_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndThumbDrag();

    private void ScrollTrack_PointerCanceled(object sender, PointerRoutedEventArgs e) => EndThumbDrag();

    private void EndThumbDrag()
    {
        if (!_thumbDragging) return;
        _thumbDragging = false;

        ScrollThumb.Width = _thumbHover ? 6 : 4;
        ScrollTrack.Opacity = _thumbHover ? 1 : ScrollIdleOpacity;

        // 松手后重新开始淡出计时：停在 1 太扎眼，直接跳回 0.65 又太突然
        _thumbTimer?.Stop();
        _thumbTimer?.Start();
    }

    private void UpdateAddPageButton()
    {
        var show = _active?.Doc is null
                   && MaxScroll > 4
                   && _scrollY >= MaxScroll - 8;

        // 这个函数在每一帧滚动/缩放里都会被调用，Visibility 是布局属性，
        // 值没变就不要写（写同值也会让 XAML 走一遍失效标记）。
        var want = show ? Visibility.Visible : Visibility.Collapsed;
        if (AddPageButton.Visibility != want) AddPageButton.Visibility = want;
    }

    private void ScrollToPage(int index)
    {
        if (_active is null) return;
        index = Math.Clamp(index, 0, _active.Pages.Count - 1);
        SetScroll(_active.Pages[index].Top - 6);
    }

    private void OnViewportWheel(object sender, PointerRoutedEventArgs e)
    {
        // 预览面板打开时滚轮交给 GridView，别在这里缩放/滚动页面
        if (ThumbPanel is { Visibility: Visibility.Visible }) return;

        var delta = e.GetCurrentPoint(Viewport).Properties.MouseWheelDelta;
        if (delta == 0) return;

        // 直尺接管的那一笔画到一半：滚轮/缩放会让预览和纸面错开，这一笔直接作废，
        // 免得松手时把一条错位的线提交到纸上
        if (_rulerDrawing) CancelRulerDraw();

        // Ctrl + 滚轮 = 缩放（触控板的双指缩放也是以这个形式进来的）
        if (e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control))
        {
            ZoomAt(_zoom * (delta > 0 ? 1.12 : 1 / 1.12),
                   e.GetCurrentPoint(Viewport).Position);
            e.Handled = true;
            return;
        }

        // Shift + 滚轮 = 横向平移（放大之后用得上）
        if (e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift))
        {
            _scrollX -= delta * 0.6 / _zoom;
            SetScroll(_scrollY);
            e.Handled = true;
            return;
        }

        // 120 一格，一格约 56 DIP，接近系统手感
        SetScroll(_scrollY - delta * 0.47 / _zoom);
        e.Handled = true;
    }

    // ---- 手指拖动 / 双指捏合 ----

    private void OnViewportPressed(object sender, PointerRoutedEventArgs e)
    {
        // 缩略图预览面板盖在上面时，滚动/书写的指针逻辑全部让位，
        // 否则 Viewport 会 CapturePointer 抢走 GridView 的触摸手势（滑不动、点不到）。
        if (ThumbPanel is { Visibility: Visibility.Visible }) return;

        // 计算器浮层（0.4.14）：点它身上（含拖动标题栏）不能触发画布平移/书写/橡皮。
        // OnViewportPressed 用 handledEventsToo 注册，必须用「命中浮层就早退」来挡。
        // 同时记下这根指针的 id：移动/抬起阶段用它直接排除，避免手指拖动时画布一起平移。
        if (PressInOverlay(e))
        {
            _overlayPointerIds.Add(e.Pointer.PointerId);
            return;
        }

        var device = e.Pointer.PointerDeviceType;
        if (TextTouchSim && _tool == ToolKind.Text
            && device == Microsoft.UI.Input.PointerDeviceType.Mouse)
            device = Microsoft.UI.Input.PointerDeviceType.Touch;
        var pointerPoint = e.GetCurrentPoint(Viewport);
        var pos = pointerPoint.Position;

        // Snap 手柄 / 选中直线本体已经接管了这根指针（按压时先于这里登记过 id）：
        // 所有工具统一早退，免得被文本框、图形、套索、书写分支再吃一遍。
        if (e.Pointer.PointerId == _snapConsumedPointer) { e.Handled = true; return; }

        // 文本框工具（1.8.17）：笔 / 鼠标点纸面 = 新建或编辑文字框；笔尾仍只当橡皮。
        // 触摸（1.8.17 触屏适配）：按下先记成「候选轻点」，继续走普通触摸流程 ——
        // 轻点抬手时才开框 / 改字，拖动照常翻页，双指照常缩放。
        if (_tool == ToolKind.Text)
        {
            if (device == Microsoft.UI.Input.PointerDeviceType.Pen
                || device == Microsoft.UI.Input.PointerDeviceType.Mouse)
            {
                if (device == Microsoft.UI.Input.PointerDeviceType.Pen && pointerPoint.Properties.IsEraser)
                {
                    e.Handled = true;
                    return;
                }

                // 点在正在编辑的输入框上：交给 TextBox 自己放置光标 / 选区
                if (IsInTextEditor(e.OriginalSource)) return;

                TextToolPointerDown(pos);
                e.Handled = true;
                return;
            }

            if (device == Microsoft.UI.Input.PointerDeviceType.Touch)
            {
                // 手指按在输入框上：交给 TextBox 放光标 / 选区；记进浮层指针表，
                // 这样移动 / 抬手都不会被当成翻页或轻点。
                if (IsInTextEditor(e.OriginalSource))
                {
                    _overlayPointerIds.Add(e.Pointer.PointerId);
                    return;
                }

                // 仅登记候选；下面照常进入触摸平移逻辑（移动超阈值会取消候选）。
                TextTouchDown(e.Pointer.PointerId, pos);
            }
        }

        // 橡皮光标圈：只有笔按下才画（PointerPressed 本身就意味着接触，不用信 IsInContact）。
        // 手指 / 鼠标 pressing 不画圈。笔尾在 page.Frame 被接管的情形也能经 handledEventsToo 收到。
        UpdateEraserCursor(pos, device, inContact: true, e.Pointer.PointerId);

        // 电路图：面板开着且已经选了元件时，这根指针交给电路绘制。
        // 必须排在 PressInOverlay 之后——面板本身压在纸面上，不挡住的话点按钮会变成落笔。
        if (_circuitOpen && CircuitPointerDown(pos, e.Pointer.PointerId))
        {
            try { Viewport.CapturePointer(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        // 0.9.58：图形直线画完后给的是「两端点圆点」手柄（一笔成型那套 SnapLayer）。
        // 端点 host / 直线本体按压在更早的位置登记 _snapConsumedPointer 并已统一早退；
        // 这里再守一道（手指路径等），这根 id 直到抬手才清（见 released 守卫）。
        if (e.Pointer.PointerId == _snapConsumedPointer) { e.Handled = true; return; }

        // 图形工具：画形状，不写字、不平移。提前拦截，别走后面的书写 / 平移分支。
        // 0.9.119：手指不再画形状——手指按压只留给滚动/缩放（手掌拒绝）。
        // 图形是自绘路径、不过 InkPresenter，所以必须在这里用 IsDrawAllowedDevice 过滤：
        // 默认只认笔，无笔机器用 FOCUSNOTE_ALLOW_MOUSE=1 放行鼠标。
        // 0.9.120：笔尾（IsEraser）一律不画形状——倒转笔身无论选什么工具都只当橡皮，
        // 擦除由内层 page.Frame 的 PenTailPointerDown 接管（见 MainWindow.Ink.cs）。
        // 0.4.17：画完的形状立即处于选中态——笔按在选中框 / 手柄 / 按钮上要交给
        // 套索层去移动 / 旋转 / 缩放，不能同时开画新形状；按在框外先取消选中再画。
        if (_tool == ToolKind.Shape && IsDrawAllowedDevice(device))
        {
            // 0.9.120：笔尾守卫——倒转笔身只当橡皮，绝不画形状。
            // 擦除由这里接管（内层 Frame 的 PointerPressed 收不到形状层先吃的指针）。
            if (_active is { } tailSession && tailSession.Pages.Count > _pageIndex
                && PenTailTakeOver(tailSession.Pages[_pageIndex], e))
            {
                try { Viewport.CapturePointer(e.Pointer); } catch { }
                e.Handled = true;
                return;
            }

            if (_lassoOwner is { } selPage)
            {
                if (PressHitsLassoSelection(selPage, pos))
                {
                    // 手指不拦（手指永远留给滚动缩放），笔 / 鼠标交给 LassoPressed 处理
                    if (device != Microsoft.UI.Input.PointerDeviceType.Touch)
                    {
                        e.Handled = true;
                        return;
                    }
                }
                else
                {
                    ClearLasso();
                }
            }

            if (ShapePointerDown(pos, e.Pointer.PointerId))
            {
                try { Viewport.CapturePointer(e.Pointer); } catch { }
                e.Handled = true;
                return;
            }
        }

        // 触摸的统一入口：先清一次彻底失效的残留，再往下分发。
        // ⚠️ 这里**不能**再做手掌拒绝（0.3.13 的教训）：ContactRect 在不同驱动上
        // 差异极大，一旦误判真手指就直接「按下去完全没反应」，比原问题更糟。
        // 手掌现在由「按住不动就不算活跃」来排除，见 LiveTouches()。
        if (device == Microsoft.UI.Input.PointerDeviceType.Touch)
            DropStaleTouches();

        // 直尺接管期间笔是普通指针（这一页的 InputDeviceTypes 已被摘掉），落笔从这里进：
        // 贴着尺面就实时画直线，离得远就自由书写。两条都由程序画，笔迹在抬笔时提交。
        if (device == Microsoft.UI.Input.PointerDeviceType.Pen)
        {
            var pt = e.GetCurrentPoint(Viewport);

            // 笔尾只当橡皮（0.9.66）。page.Frame 上的笔尾逻辑比这里先跑（Frame 在内层），
            // 已经接管时这里必须立刻退出，绝不能落到下面的胶带 / 图片 / 形状 / 直尺分支；
            // 万一没接管（缩略图、弹窗、只读），也不许把它当普通笔去画东西。
            // 橡皮工具例外——它自己就在擦，让它走下面的 BeginErase。
            if (pt.Properties.IsEraser && _tool != ToolKind.Eraser)
            {
                e.Handled = true;
                return;
            }

            // 胶带：拖出一段新胶带，或者点在已有胶带上把它掀开 / 盖回。
            // 同样走「笔当普通指针」（ApplyPenInputTo 对 Tape 摘笔）。
            if (_tool == ToolKind.Tape)
            {
                if (TapePointerDown(pt.Position, e.Pointer.PointerId))
                {
                    try { Viewport.CapturePointer(e.Pointer); } catch { }
                    e.Handled = true;
                }

                return;
            }

            // 橡皮：这一页的笔输入被摘掉了（见 ApplyPenInputTo），笔到这里是普通指针。
            // 必须在直尺判定之前——橡皮下直尺不接管（RulerTakeover 排除了 Eraser）。
            if (_tool == ToolKind.Eraser)
            {
                if (BeginErase(pt.Position, e.Pointer.PointerId))
                {
                    // 抓住指针：划出页面也不会断，抬手一定回到 OnViewportReleased
                    try { Viewport.CapturePointer(e.Pointer); } catch { }
                    e.Handled = true;
                }

                return;
            }

            // 图片工具：拖图 / 拖角缩放 / 拖顶部圆点旋转。同样是「笔当普通指针」。
            if (_tool == ToolKind.Image)
            {
                if (ImagePointerDown(pt.Position, e.Pointer.PointerId))
                {
                    try { Viewport.CapturePointer(e.Pointer); } catch { }
                    e.Handled = true;
                }

                return;
            }

            // 笔尾（IsEraser）绝不能进书写通道：自绘引擎下笔是普通指针，
            // 不拦住的话倒转笔身会当成笔尖画出一条线。擦除由 page.Frame 的
            // PenTailPointerDown 接管（那边 PenTailActive 在自绘引擎下仍为 true）。
            if (!pt.Properties.IsEraser
                && RulerPenDown(pt.Position, pt.Properties.Pressure, e.Pointer.PointerId))
            {
                // 抓住这根指针：抬笔一定回到这里，不会被别的元素半路接走
                try { Viewport.CapturePointer(e.Pointer); } catch { }
                e.Handled = true;
            }

            return;
        }

        // 只有手指用来滚、鼠标用来拖尺子；笔是书写工具，不能抢
        if (device is not (Microsoft.UI.Input.PointerDeviceType.Touch
                           or Microsoft.UI.Input.PointerDeviceType.Mouse)) return;

        // 胶带工具下鼠标也能贴 / 掀（桌面用户没有笔）
        if (_tool == ToolKind.Tape && device == Microsoft.UI.Input.PointerDeviceType.Mouse)
        {
            if (TapePointerDown(pos, e.Pointer.PointerId))
            {
                try { Viewport.CapturePointer(e.Pointer); } catch { }
                e.Handled = true;
            }

            return;
        }

        // 图片工具下鼠标也当操作指针（桌面用户没有笔，不能因此做不了缩放）
        if (_tool == ToolKind.Image && device == Microsoft.UI.Input.PointerDeviceType.Mouse)
        {
            if (ImagePointerDown(pos, e.Pointer.PointerId))
            {
                try { Viewport.CapturePointer(e.Pointer); } catch { }
                e.Handled = true;
            }

            return;
        }

        // 图片工具下手指同样能拖图 / 拖角缩放 / 拖圆点旋转 ——
        // 平板拆了笔、或者笔没电的时候，不然图就改不了了。
        // 只有真按在图上才拦；按在空白处照常滚页面（所以用 requireHit）。
        if (_tool == ToolKind.Image && device == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            // 正在拖图时又落下一根手指 = 想缩放画布。先把图片这一步结算掉
            // （几何定稿、记一步撤销），再把手势交给捏合。
            if (_imgDragging)
            {
                ImagePointerUp(_imgPointerId);

                _flingTimer?.Stop();
                _panning = false;
                SetTouch(e.Pointer.PointerId, pos);
                try { Viewport.CapturePointer(e.Pointer); } catch { }

                if (!BeginPinch()) StartPan(e.Pointer.PointerId, pos);

                e.Handled = true;
                return;
            }

            if (ImagePointerDown(pos, e.Pointer.PointerId, requireHit: true))
            {
                _flingTimer?.Stop();

                // 也登记进 _touch：第二根手指落下时才能凑够两根进捏合
                SetTouch(e.Pointer.PointerId, pos);
                try { Viewport.CapturePointer(e.Pointer); } catch { }
                e.Handled = true;
                return;
            }
        }

        // 按在尺子上：这根手指是去拖/转尺子的。
        // 尺子自己不接指针（否则双指捏合永远到不了这里），由这里判定命中。
        if (Ruler is { Visibility: Visibility.Visible })
        {
            var hit = Ruler.HitTest(pos);
            if (hit != RulerHit.None)
            {
                if (device == Microsoft.UI.Input.PointerDeviceType.Touch)
                {
                    _flingTimer?.Stop();
                    SetTouch(e.Pointer.PointerId, pos);
                    try { Viewport.CapturePointer(e.Pointer); } catch { }

                    // 两根手指都在动：这不是拖尺子，是要缩放。尺子停在原地，
                    // 手势交给捏合，从此无论手指在尺子上还是纸上都能缩放。
                    if (LiveTouches(e.Pointer.PointerId) >= 2 && BeginPinch())
                    {
                        EndRulerGrip();
                        e.Handled = true;
                        return;
                    }
                }
                else
                {
                    try { Viewport.CapturePointer(e.Pointer); } catch { }
                }

                StartRulerGrip(hit, pos, e.Pointer.PointerId);
                e.Handled = true;
                return;
            }
        }

        if (device != Microsoft.UI.Input.PointerDeviceType.Touch) return;

        _flingTimer?.Stop();
        SetTouch(e.Pointer.PointerId, pos);
        try { Viewport.CapturePointer(e.Pointer); } catch { }

        // 「有几根手指真的在动」才决定捏合。压在纸上不动的手掌不算数，
        // 所以单指拖动不会被它凑成双指（原「写一会儿就变缩放」的根因）。
        if (LiveTouches(e.Pointer.PointerId) >= 2 && BeginPinch())
        {
            _panning = false;
            _flingVel = 0;
        }
        else
        {
            // 落笔这一刻还只有一根手指在动，就先当平移起步。
            // 第二根手指落下后真正动起来时，OnViewportMoved 会补上捏合。
            StartPan(e.Pointer.PointerId, pos);
        }

        e.Handled = true;
    }

    /// <summary>以这根手指为基准开始单指平移。</summary>
    private void StartPan(uint id, Windows.Foundation.Point pos)
    {
        _panning = true;
        _panId = id;
        _panLastX = pos.X;
        _panLastY = pos.Y;
        _panLastTicks = Environment.TickCount64;
        _panVel = 0;
    }

    private void StartRulerGrip(RulerHit hit, Windows.Foundation.Point at, uint pointerId)
    {
        _rulerGrip = hit;
        _rulerPointerId = pointerId;
        CancelTextTouchTap();   // 手指按在尺子上是去拖尺子，这一下不算文本框轻点

        if (hit == RulerHit.Body) Ruler.BeginMove(at);
        else Ruler.BeginRotate(hit);
    }

    private void EndRulerGrip()
    {
        if (_rulerGrip == RulerHit.None) return;

        Ruler.EndManipulation();
        _rulerGrip = RulerHit.None;
    }

    /// <summary>这根指针是不是正抓着尺子（拖尺身 / 转手柄）。</summary>
    private bool IsRulerPointer(PointerRoutedEventArgs e) =>
        _rulerGrip != RulerHit.None && e.Pointer.PointerId == _rulerPointerId;

    private void OnViewportMoved(object sender, PointerRoutedEventArgs e)
    {
        if (ThumbPanel is { Visibility: Visibility.Visible }) return;

        // 浮层上的手指：按下时已登记 id，这里直接跳过，绝不触发画布平移/缩放。
        if (_overlayPointerIds.Contains(e.Pointer.PointerId)) return;

        // 0.9.58：正在拖 Snap 端点手柄——这根指针归手柄，别触发画布平移/缩放/画形状。
        if (e.Pointer.PointerId == _snapConsumedPointer)
        {
            if (_snapDrag)
                SnapHandleMoveFromViewport(e.GetCurrentPoint(Viewport).Position);
            e.Handled = true;
            return;
        }

        // 电路图：拖动中的指针只更新元件 / 导线预览
        if (_circuitDrawing && e.Pointer.PointerId == _circuitPointerId)
        {
            CircuitPointerMove(e.GetCurrentPoint(Viewport).Position);
            e.Handled = true;
            return;
        }

        // 胶带：拖动中这根指针归胶带预览所有
        if (_tapeDrawing && e.Pointer.PointerId == _tapePointerId)
        {
            TapePointerMove(e.GetCurrentPoint(Viewport).Position);
            e.Handled = true;
            return;
        }

        // 图形工具：拖动中这根指针归形状预览所有，别触发画布平移/缩放
        if (_shapeDrawing && e.Pointer.PointerId == _shapePointerId)
        {
            ShapePointerMove(e.GetCurrentPoint(Viewport).Position);
            e.Handled = true;
            return;
        }

        var device = e.Pointer.PointerDeviceType;
        if (TextTouchSim && _tool == ToolKind.Text
            && device == Microsoft.UI.Input.PointerDeviceType.Mouse)
            device = Microsoft.UI.Input.PointerDeviceType.Touch;
        var pointerPoint = e.GetCurrentPoint(Viewport);
        var pos = pointerPoint.Position;

        // 系统湿墨（钢笔 / 书法笔）书写时，page.Frame 的 PointerMoved 往往收不到；
        // Viewport 这边 handledEventsToo 仍能拿到笔尖坐标，用同一条实时点串喂给
        // 一笔成型。否则按住判定只能依赖 Ink 事件的中间点，真机上经常不成立。
        if (device == Microsoft.UI.Input.PointerDeviceType.Pen
            && !ProgramInkTakeover
            && _snapStrokePage is { } snapPenPage)
        {
            var before = _livePenPts.Count;
            RecordLivePenPoint(snapPenPage, e);
            if (before == 0 && _livePenPts.Count > 0)
                Services.InkProbe.Log("SNAP viewport-pen sample");
        }

        // 光标圈必须放在各工具的早退之前：橡皮工具下笔尖跟手、笔尾擦除也要实时更新。
        // 只有 Pen 会被画圈；笔悬停（IsInContact=false）时把圈收掉。
        UpdateEraserCursor(pos, device, pointerPoint.IsInContact, e.Pointer.PointerId);

        if (device == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            DropStaleTouches();
            TextTouchMoved(e.Pointer.PointerId, pos);   // 手指挪开了就不算轻点（拖动翻页）
        }

        // 橡皮手势：这一根指针只擦，不参与直尺 / 滚动 / 缩放
        if (_erasing && e.Pointer.PointerId == _erasePointerId)
        {
            EraseAlong(pos);
            e.Handled = true;
            return;
        }

        // 图片拖动 / 缩放 / 旋转中的那一根指针
        if (_imgDragging && e.Pointer.PointerId == _imgPointerId)
        {
            ImagePointerMove(pos);

            // 手指要跟着更新，第二根手指进来时捏合的基点才是当前位置
            if (device == Microsoft.UI.Input.PointerDeviceType.Touch)
                SetTouch(e.Pointer.PointerId, pos);

            e.Handled = true;
            return;
        }

        // 直尺接管中的那一笔：直线只挪终点，自由书写逐段描线
        if (device == Microsoft.UI.Input.PointerDeviceType.Pen
            && _rulerDrawing && e.Pointer.PointerId == _rulerPenId)
        {
            // 1.8.1：自绘笔以前只吃当前点，一次移动跨过的中间轨迹被丢掉。
            // GetIntermediatePoints 按“最新在前”返回合并后的高频采样：倒序喂给内核，
            // 圆珠笔的 0.15 DIP 阈值/Chaikin 平滑才真正有原材料。取不到时退回当前点，不断笔。
            var fedIntermediate = false;
            try
            {
                var intermediate = e.GetIntermediatePoints(Viewport);
                if (intermediate is { Count: > 0 })
                {
                    for (var i = intermediate.Count - 1; i >= 0; i--)
                    {
                        var sample = intermediate[i];
                        RulerPenMove(sample.Position, sample.Properties.Pressure, deferRender: true);
                    }
                    // 整帧只重建一次预览；旧写法每个中间点都重建整条变宽路径/Chaikin，长笔画会成倍变慢。
                    FlushRulerPenMoveBatch();
                    fedIntermediate = true;
                }
            }
            catch { /* 个别驱动不支持中间点，下面仍用当前点继续 */ }
            if (!fedIntermediate) RulerPenMove(pos, pointerPoint.Properties.Pressure);
            e.Handled = true;
            return;
        }

        // 抓着尺子的那根指针（手指或鼠标）只管拖/转尺子，不参与滚动
        var gripDevice = device == Microsoft.UI.Input.PointerDeviceType.Touch
                         || device == Microsoft.UI.Input.PointerDeviceType.Mouse;

        if (gripDevice && IsRulerPointer(e))
        {
            if (_rulerGrip == RulerHit.Body) Ruler.MoveTo(pos);
            else Ruler.RotateTo(pos);

            if (device == Microsoft.UI.Input.PointerDeviceType.Touch)
                SetTouch(e.Pointer.PointerId, pos);

            e.Handled = true;
            return;
        }

        if (device != Microsoft.UI.Input.PointerDeviceType.Touch) return;

        // 平时一定在表里。万一按下事件被吞、或者触点被超时清掉，
        // 这里自己补登记并接管平移 —— 绝不能「什么都不动」。
        if (!_touch.ContainsKey(e.Pointer.PointerId))
        {
            SetTouch(e.Pointer.PointerId, pos);

            if (!_pinching) StartPan(e.Pointer.PointerId, pos);

            e.Handled = true;
            return;
        }

        SetTouch(e.Pointer.PointerId, pos);

        // 两根手指都真的动起来了才进捏合。只在 Pressed 里判定不够：
        // 手掌先压上、手指后落时两根都算活跃；等手掌静默下来这里再判断，
        // 就只剩真在写/画的那一根了。
        if (!_pinching && LiveTouches(e.Pointer.PointerId) >= 2 && BeginPinch())
        {
            _panning = false;
            _flingVel = 0;
        }

        if (_pinching)
        {
            // 捏合一旦建立就只认这两根，不看表里还有几根 —— 手掌压在纸上
            // 会让表里有三根，按数量取点会把缩放带偏。只有这两根之一真抬手
            // 才结束（Released 里处理），所以手指按住不动也不会中途断掉。
            if (!_touch.ContainsKey(_pinchA) || !_touch.ContainsKey(_pinchB))
            {
                EndPinchState();
                AdoptRemainingTouch();
            }
            else if (PinchPairHasStaleSide())
            {
                // 这一对里有一根长期没动静 = 手掌被误选进来了
                EndPinchState();

                if (!BeginPinch()) AdoptRemainingTouch();
            }
            else
            {
                ZoomByPinch(_touch[_pinchA].Pos, _touch[_pinchB].Pos);
                e.Handled = true;
                return;
            }
        }

        // 谁动谁接管：_panId 可能指向一根已经不动的手掌/僵尸，
        // 那就让现在正在动的这根接管。否则增量一直在跟旧坐标算，
        // 表现为「滑不动」「只能往一个方向滑」。
        if (!_panning)
        {
            StartPan(e.Pointer.PointerId, pos);
            e.Handled = true;
            return;
        }

        if (_panId != e.Pointer.PointerId)
        {
            // 能走到这里说明没在捏合，也就是「只有一根在动」。
            // 那就用这根，不管 _panId 指着谁 —— 唯一的例外是
            // 还有第二根在动（那时上面已经进捏合了，不会到这）。
            if (!IsTouchLive(_panId) || LiveTouches(e.Pointer.PointerId) <= 1)
            {
                StartPan(e.Pointer.PointerId, pos);
            }

            e.Handled = true;
            return;
        }

        var dx = pos.X - _panLastX;
        var dy = pos.Y - _panLastY;

        var now = Environment.TickCount64;
        var dt = Math.Max(1, now - _panLastTicks);
        _panVel = _panVel * 0.6 + (dy / dt) * 0.4;

        _panLastX = pos.X;
        _panLastY = pos.Y;
        _panLastTicks = now;

        // 手指位移是屏幕 DIP，换算回内容坐标
        _scrollX -= dx / _zoom;
        SetScroll(_scrollY - dy / _zoom);
        e.Handled = true;
    }

    /// <summary>按两根手指的当前位置做一次缩放（含直尺双指/转尺子的分派）。</summary>
    private void ZoomByPinch(Windows.Foundation.Point p0, Windows.Foundation.Point p1)
    {
        var mid = Midpoint(p0, p1);
        var dist = Math.Max(1, Distance(p0, p1));

        // 两指都压在尺身上、并且扭了起来 = 转尺子；只是开合就照常缩放画布
        if (TryRulerPinch(p0, p1, mid, dist)) return;

        var target = Math.Clamp(_pinchStartZoom * (dist / _pinchStartDist), ZoomMin, ZoomMax);

        // 缩放的同时让「捏合中点对应的那块内容」跟着手指中点走，
        // 这样两指一起移动就是在平移画布，不会出现内容乱跑的感觉。
        ZoomToContentPoint(target, _pinchAnchor, mid);
    }

    private void OnViewportReleased(object sender, PointerRoutedEventArgs e)
    {
        if (ThumbPanel is { Visibility: Visibility.Visible }) return;

        // 只有笔才画圈，所以也只有笔抬起时才收圈；手指 / 鼠标的抬手不碰它。
        // 橡皮工具抬笔后不再留最后一圈——圈只在笔接触纸面时显示。
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen)
            HideEraserCursor();

        // 0.9.58：这根指针被 Snap 端点手柄消费了——host 的 released 已提交拖动，
        // 这里只清登记并早退，绝不当成图形工具抬笔去落新形状。
        if (e.Pointer.PointerId == _snapConsumedPointer)
        {
            // 手柄 host 收不到 PointerMoved/Released 时，拖动的收尾由视口兜底。
            if (_snapDrag) EndSnapDrag(commit: true);
            _snapConsumedPointer = uint.MaxValue;
            e.Handled = true;
            return;
        }

        // 计算器浮层上的手指：抬手时清掉登记并跳过，不触发平移结束/惯性滑动。
        if (_overlayPointerIds.Remove(e.Pointer.PointerId)) return;

        // 电路图：抬起时把元件 / 导线写成真笔迹，并清掉预览
        if (_circuitDrawing && e.Pointer.PointerId == _circuitPointerId)
        {
            CircuitPointerUp();
            try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        // 胶带：抬起时把这一段定下来（太小就当没贴）
        if (_tapeDrawing && e.Pointer.PointerId == _tapePointerId)
        {
            TapePointerUp();
            try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        // 图形工具：抬起时提交形状并清掉预览
        if (_shapeDrawing && e.Pointer.PointerId == _shapePointerId)
        {
            ShapePointerUp();
            try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        var device = e.Pointer.PointerDeviceType;
        if (TextTouchSim && _tool == ToolKind.Text
            && device == Microsoft.UI.Input.PointerDeviceType.Mouse)
            device = Microsoft.UI.Input.PointerDeviceType.Touch;

        if (device == Microsoft.UI.Input.PointerDeviceType.Touch) DropStaleTouches();

        // 橡皮手势抬手：这一次擦掉的东西合一步撤销
        if (_erasing && e.Pointer.PointerId == _erasePointerId)
        {
            EndErase();
            try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        // 图片操作抬手：几何确定下来，这时才记一步撤销（拖动过程中不能一步一条）
        if (_imgDragging && e.Pointer.PointerId == _imgPointerId)
        {
            ImagePointerUp(e.Pointer.PointerId);
            _touch.Remove(e.Pointer.PointerId);
            try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        // 直尺接管中的那一笔：抬手就是把预览变成真笔迹
        if (device == Microsoft.UI.Input.PointerDeviceType.Pen
            && _rulerDrawing && e.Pointer.PointerId == _rulerPenId)
        {
            var pt = e.GetCurrentPoint(Viewport);
            RulerPenUp(pt.Position, pt.Properties.Pressure);

            try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        if (_rulerGrip != RulerHit.None && e.Pointer.PointerId == _rulerPointerId)
        {
            EndRulerGrip();
            try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
            if (device == Microsoft.UI.Input.PointerDeviceType.Touch)
                _touch.Remove(e.Pointer.PointerId);

            e.Handled = true;
            return;
        }

        if (device != Microsoft.UI.Input.PointerDeviceType.Touch) return;

        // 文本框工具下的手指轻点：抬手时没怎么动 = 新建 / 编辑文字框（拖动翻页不走这里）。
        if (_textTouchId == e.Pointer.PointerId)
        {
            var tapAt = _textTouchStart;
            var releaseAt = e.GetCurrentPoint(Viewport).Position;
            if (TryTakeTextTouchTap(e.Pointer.PointerId, releaseAt))
            {
                _panning = false;
                _flingVel = 0;
                _touch.Remove(e.Pointer.PointerId);
                try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }
                TextToolTouchTap(tapAt);
                e.Handled = true;
                return;
            }
        }

        _touch.Remove(e.Pointer.PointerId);

        if (_pinching)
        {
            // 抬起的是捏合锁定的那两根之一 → 这次捏合就结束了。
            // 若还剩两根能够成对（换指头），按新的一对重新定基准，避免跳一下。
            if (e.Pointer.PointerId == _pinchA || e.Pointer.PointerId == _pinchB
                || !IsTouchIdAlive(_pinchA) || !IsTouchIdAlive(_pinchB))
            {
                EndPinchState();
            }

            if (_pinching || BeginPinch())
            {
                // 换指成功，继续捏合
            }
            else
            {
                // 抬起一根、还剩一根：接过来继续平移。
                // 不接的话，双指缩放完收掉一根，剩下那根怎么拖都没反应。
                AdoptRemainingTouch();
            }

            if (!_panning) _flingVel = 0;
            e.Handled = true;
            return;
        }

        if (!_panning || e.Pointer.PointerId != _panId) return;

        _panning = false;
        try { Viewport.ReleasePointerCapture(e.Pointer); } catch { }

        // 松手后带一点惯性：0.6 DIP/ms 以上才滑，太快会失控
        var v = -Math.Clamp(_panVel, -2.4, 2.4);
        if (Math.Abs(v) > 0.25)
        {
            _flingVel = v;
            _flingLastTicks = 0;   // 让第一帧自己取时间基准
            _flingTimer?.Start();
        }

        e.Handled = true;
    }

    // ---- 触摸点表维护 ----
    //
    // 这套判定的核心只有一句：**「在动」才算数**。
    // 触屏上真在操作的手指会持续发 Moved（就算按住不动也有抖动上报），
    // 而压在纸上的手掌基本静默。所以只要看「多久没收到这个触点的事件」，
    // 就能把「手指」和「手掌/僵尸」分开，完全不用问系统的 IsInContact。

    /// <summary>登记 / 更新一根手指（同时刷新它的活跃时间）。</summary>
    private void SetTouch(uint id, Windows.Foundation.Point pos)
    {
        var now = Environment.TickCount64;

        if (_touch.TryGetValue(id, out var slot))
        {
            slot.Pos = pos;
            slot.LastSeen = now;
            return;
        }

        _touch[id] = new TouchPoint { Pos = pos, LastSeen = now };
    }

    /// <summary>这个 id 的触点还在不在「最近动过」的窗口里。</summary>
    private bool IsTouchLive(uint id, long windowMs = TouchActiveMs) =>
        _touch.TryGetValue(id, out var slot)
        && Environment.TickCount64 - slot.LastSeen <= windowMs;

    /// <summary>
    /// 还在表里（没被超时清掉）就算活着。用于捏合：一旦进入捏合就不能因为
    /// 手指「按住不动 350ms」而中途断掉，只有真抬手才算结束。
    /// </summary>
    private bool IsTouchIdAlive(uint id) => id != 0 && _touch.ContainsKey(id);

    /// <summary>
    /// 当前有几根手指「真的在操作」。
    /// ⚠️ 所有「是不是双指」的判断都必须走它，不能看 <c>_touch.Count</c> ——
    /// 手掌会被登记进表里但不算活跃，按数量判断就会把单指拖动变成捏合。
    /// </summary>
    /// <param name="justHeard">
    /// 刚收到事件的那根，无条件算活跃（避免时钟抖动把它自己判掉）。
    /// </param>
    private int LiveTouches(uint justHeard = 0)
    {
        var now = Environment.TickCount64;

        if (justHeard != 0 && _touch.TryGetValue(justHeard, out var self))
            self.LastSeen = now;

        var n = 0;
        foreach (var slot in _touch.Values)
            if (now - slot.LastSeen <= TouchActiveMs) n++;

        return n;
    }

    /// <summary>清掉长时间没有任何消息的触点（防表无限长大）。只在明确无害时调用。</summary>
    private void DropStaleTouches()
    {
        if (_touch.Count == 0) return;

        var now = Environment.TickCount64;
        List<uint>? dead = null;

        foreach (var pair in _touch)
            if (now - pair.Value.LastSeen > TouchStaleMs) (dead ??= []).Add(pair.Key);

        if (dead is null) return;

        foreach (var id in dead) _touch.Remove(id);

        // 手势指着的那根被清掉了，手势状态也要跟着收尾
        if (_panning && !_touch.ContainsKey(_panId))
        {
            _panning = false;
            _flingVel = 0;
        }

        if (_pinching && (!IsTouchIdAlive(_pinchA) || !IsTouchIdAlive(_pinchB)))
            EndPinchState();
    }

    /// <summary>
    /// 捏合的这一对是不是「一根有事件、另一根长期静默」—— 那是手掌被误选进来的特征。
    /// 真双指要么都在上报，要么一起静下来歇会儿，不会只动一边。
    /// </summary>
    private bool PinchPairHasStaleSide()
    {
        if (!_touch.TryGetValue(_pinchA, out var a) || !_touch.TryGetValue(_pinchB, out var b))
            return true;

        var now = Environment.TickCount64;
        return (now - a.LastSeen > TouchReleaseMs) != (now - b.LastSeen > TouchReleaseMs);
    }

    /// <summary>退出捏合（不重新定基准）。</summary>
    private void EndPinchState()
    {
        _pinching = false;
        _pinchA = 0;
        _pinchB = 0;
        _pinchOnRuler = false;
        _rulerTwist = false;
        _rulerZoom = false;
    }

    /// <summary>
    /// 捏合结束后还剩一根手指：就把它接管成单指平移。
    /// 不接的话，双指缩放完收掉一根，剩下那根怎么拖都没反应（_panning 停在 false）。
    ///
    /// 这里用宽松窗口（TouchReleaseMs）：刚停下来的那根不一定还在 TouchActiveMs 内，
    /// 但用户显然还想接着拖。
    /// </summary>
    private void AdoptRemainingTouch()
    {
        if (_panning) return;

        var now = Environment.TickCount64;
        uint best = 0;
        long bestSeen = long.MinValue;
        var live = 0;

        foreach (var pair in _touch)
        {
            if (now - pair.Value.LastSeen > TouchReleaseMs) continue;
            live++;

            if (pair.Value.LastSeen > bestSeen)
            {
                bestSeen = pair.Value.LastSeen;
                best = pair.Key;
            }
        }

        // 没有一根在宽松窗口内动过，但表里就只剩这一根 —— 那就是用户正按着的那根，
        // 不接的话双指缩放完抬手，画面就彻底不动了。
        if (live == 0 && _touch.Count == 1)
        {
            foreach (var pair in _touch)
            {
                best = pair.Key;
                break;
            }

            live = 1;
        }

        // 只剩一根才接管；有两根的话说明还能继续捏合，别抢
        if (live != 1 || best == 0) return;

        StartPan(best, _touch[best].Pos);
    }

    /// <summary>手指消失（被系统抢走 / 滑出窗口 / 指针作废）时清掉。</summary>
    private void ForgetTouch(uint id)
    {
        if (id == _textTouchId) CancelTextTouchTap();
        if (!_touch.Remove(id)) return;

        if (_pinching && (id == _pinchA || id == _pinchB)) EndPinchState();

        if (_panning && id == _panId)
        {
            _panning = false;
            _flingVel = 0;
        }
    }

    /// <summary>指针作废：触摸点表、直尺抓取、直尺画线三处状态一起清。</summary>
    private void ForgetPointer(uint id)
    {
        if (id == _rulerPointerId) EndRulerGrip();
        ForgetTouch(id);
    }

    /// <summary>
    /// 开始一次捏合。**选不到合适的两根就返回 false**，调用方退回单指平移 ——
    /// 这比强行用表里前两个点算距离要安全得多（那些可能有一根是手掌）。
    /// </summary>
    private bool BeginPinch()
    {
        if (!PickPinchPair(out var a, out var b)) return false;

        _pinchA = a;
        _pinchB = b;
        CancelTextTouchTap();   // 进入双指手势 = 这一下不是文本轻点

        var p0 = _touch[a].Pos;
        var p1 = _touch[b].Pos;

        _pinching = true;
        _pinchStartDist = Math.Max(1, Distance(p0, p1));
        _pinchStartZoom = _zoom;

        var mid = Midpoint(p0, p1);
        _pinchAnchor = new Windows.Foundation.Point(
            (mid.X - PageOffset.X) / _zoom,
            (mid.Y - PageOffset.Y) / _zoom);

        // 手指落在尺身上（尺子有 84 DIP 厚，但两指并排时容易有一根偏出去一点，
        // 所以只要有一根命中就算在操作尺子）：先记下扭角和尺子姿态，
        // 等手指扭起来再决定是转尺子还是缩放
        _pinchOnRuler = Ruler is { Visibility: Visibility.Visible }
                        && (Ruler.HitTest(p0) != RulerHit.None
                            || Ruler.HitTest(p1) != RulerHit.None);
        _rulerTwist = false;
        _rulerZoom = false;

        if (_pinchOnRuler)
        {
            _twistStart = Math.Atan2(p1.Y - p0.Y, p1.X - p0.X);
            _twistBaseAngle = Ruler.Angle;
            _twistBaseCenter = Ruler.Center;
            _twistStartMid = mid;
        }

        return true;
    }

    /// <summary>
    /// 挑出用来做捏合的两根手指：**最近在动**的两根。
    ///
    /// 为什么按「最近活动」挑而不是按表里的顺序：手掌压在纸上时表里会有三根，
    /// 随手取前两根很容易凑成「手指 + 手掌」，算出来的距离和方向全是错的，
    /// 表现就是双指缩放乱跳或者根本没反应。
    /// </summary>
    private bool PickPinchPair(out uint a, out uint b)
    {
        a = 0;
        b = 0;

        var now = Environment.TickCount64;
        uint idA = 0, idB = 0;
        long seenA = long.MinValue, seenB = long.MinValue;
        var n = 0;

        foreach (var pair in _touch)
        {
            if (now - pair.Value.LastSeen > TouchActiveMs) continue;

            n++;
            var t = pair.Value.LastSeen;

            if (t > seenA)
            {
                seenB = seenA;
                idB = idA;
                seenA = t;
                idA = pair.Key;
            }
            else if (t > seenB)
            {
                seenB = t;
                idB = pair.Key;
            }
        }

        if (n < 2 || idA == 0 || idB == 0) return false;

        a = idA;
        b = idB;
        return true;
    }

    /// <summary>
    /// 双指压在尺身上时的手势分流。返回 true 表示这一帧由「尺子」接管
    /// （转尺子，或者还没判定出来、谁也不动）。
    ///
    /// 关键在于判定前的那段死区：不能一边判一边缩放——那正是用户说的
    /// 「双指旋转偶尔会触发缩放」。一旦锁定就单向生效，本次手势内不来回切。
    /// </summary>
    private bool TryRulerPinch(Windows.Foundation.Point p0, Windows.Foundation.Point p1,
                               Windows.Foundation.Point mid, double dist)
    {
        if (!_pinchOnRuler) return false;

        // 已经判成缩放了，后面整段都交给缩放
        if (_rulerZoom) return false;

        var angle = Math.Atan2(p1.Y - p0.Y, p1.X - p0.X);

        if (!_rulerTwist)
        {
            var twist0 = angle - _twistStart;
            if (twist0 > Math.PI) twist0 -= Math.PI * 2;
            else if (twist0 < -Math.PI) twist0 += Math.PI * 2;

            if (Math.Abs(twist0) > 0.07)
            {
                // 锁定在「转尺子」。基准重设成当前这一帧，
                // 否则会一口气补上判定期内积累的那 4°，看起来像猛地跳一下。
                _rulerTwist = true;
                _twistStart = angle;
                _twistBaseAngle = Ruler.Angle;
                _twistBaseCenter = Ruler.Center;
                _twistStartMid = mid;
                return true;
            }

            if (Math.Abs(dist / _pinchStartDist - 1) > 0.08)
            {
                // 明确在开合 → 交给缩放，并把基准挪到当前，避免锁定时跳一下
                _rulerZoom = true;
                _pinchStartDist = Math.Max(1, dist);
                _pinchStartZoom = _zoom;
                _pinchAnchor = new Windows.Foundation.Point(
                    (mid.X - PageOffset.X) / _zoom,
                    (mid.Y - PageOffset.Y) / _zoom);
                return false;
            }

            // 死区：既没扭够也没开够，谁也不动
            return true;
        }

        var twist = angle - _twistStart;
        if (twist > Math.PI) twist -= Math.PI * 2;
        else if (twist < -Math.PI) twist += Math.PI * 2;

        // 尺子跟着两指的转动和位移走：先把「尺心相对起始中点」的向量转同样的角度，
        // 再挂到当前中点上——手感就像手底下压着一张纸，而不是绕尺心自转。
        var rx = _twistBaseCenter.X - _twistStartMid.X;
        var ry = _twistBaseCenter.Y - _twistStartMid.Y;
        var cos = Math.Cos(twist);
        var sin = Math.Sin(twist);

        Ruler.SetPose(
            new Windows.Foundation.Point(
                mid.X + rx * cos - ry * sin,
                mid.Y + rx * sin + ry * cos),
            _twistBaseAngle + twist);

        return true;
    }

    private (Windows.Foundation.Point, Windows.Foundation.Point) FirstTwoTouches()
    {
        if (!PickPinchPair(out var a, out var b))
        {
            // 不足两根活跃触点时的兜底（自检 / 异常路径用）
            a = 0;
            b = 0;

            foreach (var id in _touch.Keys)
            {
                if (a == 0) a = id;
                else if (b == 0) { b = id; break; }
            }
        }

        var pa = a != 0 && _touch.TryGetValue(a, out var sa)
            ? sa.Pos : default(Windows.Foundation.Point);
        var pb = b != 0 && _touch.TryGetValue(b, out var sb)
            ? sb.Pos : default(Windows.Foundation.Point);

        return (pa, pb);
    }

    private static Windows.Foundation.Point Midpoint(
        Windows.Foundation.Point a, Windows.Foundation.Point b)
        => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static double Distance(Windows.Foundation.Point a, Windows.Foundation.Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// 惯性滑行。
    ///
    /// ⚠️ 0.7.6：增量从「固定按 16ms 算」改成**按真实帧间隔**算。
    /// 以前每帧无条件推 <c>_flingVel * 16</c>，可 DispatcherTimer 的 16ms 只是
    /// 「最早什么时候来」——滚到需要现渲 PDF 页的位置时，一帧能拖到 40~60ms，
    /// 于是同样一次甩动，掉帧时滑出的距离只有顺滑时的三分之一。用户的原话
    /// 就是「上滑很慢」：手已经甩出去了，纸却只挪了一点点。
    /// 现在按 dt 换算位移、衰减也按时间走，掉帧只会少几帧画面，不会少走路。
    /// </summary>
    private void FlingTimer_Tick(object? sender, object e)
    {
        if (_panning || Math.Abs(_flingVel) < 0.02)
        {
            _flingTimer?.Stop();
            return;
        }

        var now = Environment.TickCount64;
        var dt = _flingLastTicks == 0
            ? 16.0
            : Math.Clamp(now - _flingLastTicks, 8, 64);
        _flingLastTicks = now;

        var before = _scrollY;
        SetScroll(_scrollY + _flingVel * dt / _zoom);

        // 0.92 是「每 16ms 剩 92%」。按真实 dt 折算，帧率变化时滑行总距离才一致
        _flingVel *= Math.Pow(0.92, dt / 16);

        // 撞到顶或底就停，别继续空转
        if (Math.Abs(_scrollY - before) < 0.1) _flingTimer?.Stop();
    }

    /// <summary>
    /// 写完一笔后，如果落点真的贴到了屏幕边（上/下 26 DIP 以内），把纸推一段。
    ///
    /// <para>
    /// 0.9.22 之前这里的行为是「落点在 90 DIP 以内就滚，滚到距边 180 才停」。
    /// ink.log 里留下的证据（14 条 <c>AUTOSCROLL up top=78/82/88 …</c>）说明：
    /// 用户在屏幕上部写字时，每抬一次笔纸就往上跳 1~18 DIP，连着写四笔就是
    /// 连续四次跳动 —— 用户的原话是「落笔和起笔时页面也会移动」。
    /// </para>
    ///
    /// <para>
    /// 现在把门槛收到「基本贴到屏幕边」才动手，并且一次只把落点带回安全区，
    /// 不再追求「落到距边两倍 edge 的位置」（那个目标位会让普通位置也触发滚动）。
    /// 书写过程中一律不滚 —— 那条实时滚动 0.9.22 已整个删掉。
    /// </para>
    /// </summary>
    private void AutoScrollAfterStroke(
        InkCanvas ink, IReadOnlyList<Windows.UI.Input.Inking.InkStroke> strokes)
    {
        if (RulerTakeover) return;

        if (_tool is not (ToolKind.Pen or ToolKind.Calligraphy or ToolKind.Ballpoint
            or ToolKind.Highlighter)) return;

        var h = Viewport.ActualHeight;
        if (h <= 0) return;

        var bottom = double.MinValue;
        var top = double.MaxValue;

        foreach (var stroke in strokes)
        {
            var r = stroke.BoundingRect;
            if (r.Y + r.Height > bottom) bottom = r.Y + r.Height;
            if (r.Y < top) top = r.Y;
        }

        if (bottom == double.MinValue) return;

        // 贴边才处理：26 DIP 大约是半个字高，正常书写不会碰到
        const double edge = 26;
        // 滚完把落点带到距屏幕边这么远，够写一行，又不会一抬笔又贴回去
        const double safe = 130;
        const double maxStep = 200;

        try
        {
            // 墨迹坐标是页面 DIP，缩放和滚动都在祖先的 RenderTransform 上，
            // 交给 TransformToVisual 一次算完，不自己拼 zoom/offset
            var toView = ink.TransformToVisual(Viewport);

            var yBottom = toView.TransformPoint(new Windows.Foundation.Point(0, bottom)).Y;
            if (yBottom > h - edge)
            {
                var delta = Math.Min(yBottom - (h - safe), maxStep);
                if (delta > 0)
                {
                    var before = _scrollY;
                    SetScroll(_scrollY + delta / _zoom);
                    InkProbe.Log($"AUTOSCROLL down bottom={yBottom:F0} h={h:F0} "
                                 + $"scroll={before:F0}->{_scrollY:F0}");
                }

                return;
            }

            var yTop = toView.TransformPoint(new Windows.Foundation.Point(0, top)).Y;
            if (yTop < edge)
            {
                var delta = Math.Min(safe - yTop, maxStep);
                if (delta > 0)
                {
                    var before = _scrollY;
                    SetScroll(_scrollY - delta / _zoom);
                    InkProbe.Log($"AUTOSCROLL up top={yTop:F0} "
                                 + $"scroll={before:F0}->{_scrollY:F0}");
                }
            }
        }
        catch
        {
            // 元素还没上树（新建页的第一笔）时 TransformToVisual 会抛，滚不动就算了，
            // 绝不能让滚动异常把「收笔迹」这条主路径带崩
        }
    }

    // ==================== 缩放 ====================

    /// <summary>
    /// 以视口内某一点为锚点缩放：缩放前后，该点下面的内容不动。
    /// 滚轮缩放传鼠标位置，捏合传双指中点，点按钮传视口中心。
    /// </summary>
    private void ZoomAt(double target, Windows.Foundation.Point anchor)
    {
        target = Math.Clamp(target, ZoomMin, ZoomMax);
        if (Math.Abs(target - _zoom) < 0.0005) return;

        // 锚点此刻对应的内容坐标
        var cx = (anchor.X - PageOffset.X) / _zoom;
        var cy = (anchor.Y - PageOffset.Y) / _zoom;

        _zoom = target;

        // 反解出新的滚动量，让同一个内容点仍然落在 anchor 上
        _scrollX = (cx * _zoom - anchor.X) / _zoom;
        _scrollY = (cy * _zoom + PageTopPad - anchor.Y) / _zoom;

        SetScroll(_scrollY);
        SyncZoomUi();
        QueueZoomSettle();
    }

    /// <summary>把「内容坐标 content」对齐到「屏幕坐标 screen」，同时把缩放设成 target。</summary>
    private void ZoomToContentPoint(double target, Windows.Foundation.Point content,
                                    Windows.Foundation.Point screen)
    {
        target = Math.Clamp(target, ZoomMin, ZoomMax);
        var changed = Math.Abs(target - _zoom) > 0.0005;

        _zoom = target;
        _scrollX = (content.X * _zoom - screen.X) / _zoom;
        _scrollY = (content.Y * _zoom + PageTopPad - screen.Y) / _zoom;

        SetScroll(_scrollY);

        if (changed)
        {
            SyncZoomUi();
            QueueZoomSettle();
        }
    }

    private Windows.Foundation.Point ViewportCenter
        => new(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2);

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomAt(NextZoomStep(+1), ViewportCenter);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomAt(NextZoomStep(-1), ViewportCenter);

    /// <summary>档位表里的下一个 / 上一个。当前值落在两档之间时（捏合过）也能正确找相邻档。</summary>
    private double NextZoomStep(int direction)
    {
        if (direction > 0)
        {
            foreach (var step in ZoomSteps)
                if (step > _zoom + 0.001) return step;
            return ZoomMax;
        }

        for (var i = ZoomSteps.Length - 1; i >= 0; i--)
            if (ZoomSteps[i] < _zoom - 0.001) return ZoomSteps[i];
        return ZoomMin;
    }

    /// <summary>点百分比复位到 100%（也是「适合宽度」：页面固定 660 DIP 宽）。</summary>
    private void ZoomReset_Click(object sender, RoutedEventArgs e) => ZoomAt(1.0, ViewportCenter);

    private void SyncZoomUi()
    {
        if (ZoomText is null) return;

        // 捏合时每帧都会走到这里，文本没变就别写：TextBlock.Text 改一次要重新排版
        var text = $"{Math.Round(_zoom * 100)}%";
        if (ZoomText.Text != text) ZoomText.Text = text;

        var canOut = _zoom > ZoomMin + 0.001;
        var canIn = _zoom < ZoomMax - 0.001;
        if (ZoomOutButton.IsEnabled != canOut) ZoomOutButton.IsEnabled = canOut;
        if (ZoomInButton.IsEnabled != canIn) ZoomInButton.IsEnabled = canIn;
    }

    /// <summary>缩放是新分辨率才有意义的事：停手一会儿再重画底图，过程中不要闪。</summary>
    private void QueueZoomSettle()
    {
        _zoomSettleTimer?.Stop();
        _zoomSettleTimer?.Start();
    }

    private async Task OnZoomSettledAsync()
    {
        if (_active is null) return;

        await EnsurePageBitmapsAsync();

        // 纸张底图是位图，放大后同样会糊，按新倍率重画一张
        if (_active.Doc is null) await RebuildPaperForZoomAsync();
    }

    /// <summary>
    /// 按当前缩放重建纸张底图（网格和横线各自重建）。图是共享的：
    /// 每张底图只对应一种纸型，重建后所有用这种纸的页都要换成新图，
    /// 否则切到另一本还是发虚的旧图。
    /// </summary>
    private async Task RebuildPaperForZoomAsync()
    {
        var generation = ++_paperZoomGeneration;

        // 0.9.76：留一条「这一轮到底跑没跑完」的痕迹。
        // 崩在重建中途的话，日志里就只剩 start 没有 done，一眼能判出来。
        var pages = 0;
        foreach (var s in _sessions) if (s.Doc is null) pages += s.Pages.Count;
        InkProbe.Log($"PAPER-REBUILD start gen={generation} pages={pages} " +
                     $"scale={GridPixelScale:0.###} zoom={_zoom:0.###} cache={_paperCache.Count}");

        foreach (var session in _sessions)
        {
            if (session.Doc is not null) continue;

            foreach (var page in session.Pages)
            {
                // 又缩放了一次：上一轮的图已经过时，别再花时间画、更别贴回旧倍率的图
                if (generation != _paperZoomGeneration)
                {
                    InkProbe.Log($"PAPER-REBUILD abort gen={generation} now={_paperZoomGeneration}");
                    return;
                }

                // 单页失败不许带崩整轮：底图只是底纹，缺一张顶多这一页白一点，
                // 但绝不能让异常从这里穿到 async void 上（那就是 0xC000027B）。
                try { await ApplyPagePaperAsync(page); }
                catch (Exception ex) { InkProbe.Log($"PAPER-REBUILD page{page.Index} fail " + ex); }
            }
        }

        if (generation == _paperZoomGeneration)
            InkProbe.Log($"PAPER-REBUILD done gen={generation} cache={_paperCache.Count}");
    }

    /// <summary>
    /// 底图位图的像素倍率 = 屏幕 DPI × 缩放。
    ///
    /// 0.9.52 从 4.0 降到 2.0：原来 200% DPI × 1.9 倍缩放就是 3.8，
    /// 一张 660×934 的纸要画到 2508×3549（约 36MB），反复切底色 / 纸型
    /// 再缩放，五六张这样的图同时挂在合成层上就 0xC000027B 闪退。
    /// 2.0 时单张约 10MB，格子线本来就是 1px 细线，交给 Image 拉伸后依然看得清，
    /// 而且放大到 2 倍之后倍率到顶，再缩放直接命中缓存，不再重新分配大图。
    /// </summary>
    private double GridPixelScale
    {
        get
        {
            var scale = RasterScale;
            if (scale <= 0) scale = 1;

            // 0.9.76：**缩小不再重画纸面。**
            //
            // 倍率 = 屏幕 DPI × 缩放。缩小会让它掉出 2.0 天花板，于是每停手一次就重出一张
            // 更小的纸（现场日志：@2 → @1.285 → …），并把这个新源重设到所有页和分段上。
            // 图确实变小了，但换来的是整页 Image 换源 + 合成层重建 —— 0.9.73~0.9.75
            // 反复 0xC000027B 就停在「纸面重建刚跑完」这一帧（0.9.76 已用 --zoom-note-probe
            // 稳定复现：缩到 0.55 再回 100% 就退）。
            //
            // 「缩小就该用更小的图」这个理由本身也站不住：一格不到一个屏幕像素时，
            // 大图降采样的结果比小图更干净。所以缩小直接沿用 100% 那档的倍率，
            // 放大仍按缩放走（那才是真的需要更多像素，且次数被停手防抖卡住）。
            if (_zoom < 1) return Math.Min(scale, 2.0);

            return Math.Min(scale * _zoom, 2.0);
        }
    }

    private void ScheduleBitmapRefresh()
    {
        if (_active is null) return;
        _bitmapTimer?.Stop();
        _bitmapTimer?.Start();
    }

    private void UpdateViewportMetrics()
    {
        var w = Viewport.ActualWidth;
        var h = Viewport.ActualHeight;
        if (w <= 0 || h <= 0) return;

        ViewportClip.Rect = new Windows.Foundation.Rect(0, 0, w, h);

        if (_active is not null)
        {
            LayoutPages(_active);
            SetScroll(_scrollY);
        }
    }

    /// <summary>
    /// 滚动中就给页面铺一张低清图。
    ///
    /// 为什么需要它：<see cref="ScheduleBitmapRefresh"/> 是 140ms 防抖，
    /// 手指连续滑动时定时器被反复重置，整个手势期间一张位图都不会渲，
    /// 于是「页面内容」要等手停下来才出现——这就是快速上滑时
    /// 页面比墨迹慢一大截的原因（墨迹层早就在，底图却是空白）。
    ///
    /// 0.7.6 调整：
    /// <list type="bullet">
    /// <item>低清图从 1100 宽降到 560 宽 —— 省的是 UI 线程上的纹理上传，不是渲染。</item>
    /// <item>一次进来连补 <see cref="LowResBatch"/> 张，不再「渲一张就等下一个节流窗口」。
    ///       以前一屏 4 页要 4 个 90ms 窗口才补齐（360ms），现在是 4×45ms 连着走。</item>
    /// <item><b>滚动中不再建墨迹层</b>。建一次 InkPresenter + 装回笔迹是几十毫秒的
    ///       UI 线程工作，夹在滚动里就是肉眼可见的顿挫；停手 140ms 后
    ///       <see cref="EnsurePageBitmapsAsync"/> 会补上，那时纸面已经不动了。</item>
    /// <item>按 <see cref="_scrollDir"/> 偏向滑动前进方向，手指往哪边走就先铺哪一头。</item>
    /// </list>
    /// </summary>
    private void KickLowResPrefetch()
    {
        if (_active?.Doc is null) return;
        if (_zoomPerfSuppressLowRes) return;

        var now = Environment.TickCount64;
        if (now - _lowResLastKick < LowResThrottleMs) return;
        _lowResLastKick = now;

        if (_lowResBusy) return;
        _zoomPerfLowResKicks++;
        _ = PrefetchLowResAsync();
    }

    private async Task PrefetchLowResAsync()
    {
        var session = _active;
        if (session?.Doc is not { } doc) return;

        _lowResBusy = true;
        try
        {
            var view = Viewport.ActualHeight / _zoom;
            if (view <= 0 || session.Pages.Count == 0) return;

            // 视口上下各多留半屏：手指滑过去时图已经就位
            var top = _scrollY - view * 0.5;
            var bottom = _scrollY + view * 1.5;

            // 顺手清掉离得太远的低清图，否则一路滑到底会攒下几十张
            var keepTop = _scrollY - view * 1.5;
            var keepBottom = _scrollY + view * 2.5;
            foreach (var p in session.Pages)
            {
                if (!p.HasBitmap || p.BitmapZoom > 0) continue;   // 只清低清图
                if (p.Top + p.H >= keepTop && p.Top <= keepBottom) continue;
                SetPageBitmap(p, null);
                p.HasBitmap = false;
                p.BitmapRequested = false;
            }

            // 视口中心的页永远排第一（用户正在看的就是它），其余按滑动方向偏置：
            // 前进方向的页权重更低（先铺），反方向的抬高一档（滑回去再铺）。
            var center = _scrollY + view / 2;
            var dir = _scrollDir;

            var candidates = new List<PageView>(4);
            foreach (var page in session.Pages)
            {
                if (page.HasBitmap && page.BitmapZoom > 0) continue;   // 已经有高清图
                if (page.HasBitmap || page.BitmapRequested) continue;
                if (_lowResRendering.Contains(page)) continue;
                if (page.Top + page.H < top || page.Top > bottom) continue;
                candidates.Add(page);
            }

            if (candidates.Count == 0) return;

            double PrefetchScore(PageView page)
            {
                var pageCenter = page.Top + page.H / 2;
                var score = Math.Abs(pageCenter - center);

                if (dir != 0)
                {
                    var ahead = (pageCenter - center) * dir > 0;   // 在前进方向上
                    score *= ahead ? 0.55 : 1.8;
                }

                return score;
            }

            candidates.Sort((a, b) => PrefetchScore(a).CompareTo(PrefetchScore(b)));

            var budget = LowResBatch;
            var painted = 0;
            foreach (var page in candidates)
            {
                if (budget <= 0) break;
                if (!_lowResRendering.Add(page)) continue;
                budget--;

                try
                {
                    var bitmap = await Task.Run(
                        () => doc.RenderPage(page.Index, LowResPrefetchWidth));

                    var source = new SoftwareBitmapSource();
                    await source.SetBitmapAsync(bitmap);
                    bitmap.Dispose();

                    // 期间可能已切走文档，别把旧文档的图贴到新文档的页上
                    if (!ReferenceEquals(_active, session)) return;

                    // 停手后的高清可能已经抢先到位了，那就别拿低清盖回去
                    if (!(page.HasBitmap && page.BitmapZoom > 0))
                    {
                        SetPageBitmap(page, source);
                        page.BitmapZoom = 0;   // 0 = 低清，停手后必然触发一次高清重渲
                        page.HasBitmap = true;
                        painted++;
                        NoteFirstPaint(page.Index, lowRes: true);
                    }
                }
                catch
                {
                    // 单页失败不影响别的页：接着试下一张
                }
                finally
                {
                    _lowResRendering.Remove(page);
                }
            }

            _zoomPerfLowResPainted += painted;
            if (painted > 0 && BitmapLogEnabled)
                InkProbe.Log($"BITMAP lowres painted={painted}");
        }
        finally
        {
            _lowResBusy = false;
        }
    }

    // ==================== PDF 位图按需加载 ====================

    /// <summary>
    /// 只保留视口附近的位图。整本 PDF 全渲染的话，200 页能吃掉几百兆内存，
    /// 而且绝大多数页用户根本不会看。
    /// </summary>
    /// <summary>
    /// 铺设当前文档视口附近的页位图。
    ///
    /// <para>
    /// ⚠️ 0.4.20 单飞：这个方法被 ShowEditor / ActivateAsync / 滚动 / 缩放多处
    /// **即发即忘**地调用，以前会多实例并行铺图 —— 同一页被两张图同时渲染、
    /// 互相把 <c>Background.Source</c> 清掉，纹理创建/释放在合成层上打架。
    /// 现在只放一个进来执行，其余请求合并成「跑完再补一轮」，保证最后一次视口一定有图。
    /// </para>
    /// </summary>
    private async Task EnsurePageBitmapsAsync()
    {
        if (_bitmapBusy)
        {
            _bitmapPending = true;
            return;
        }

        _bitmapBusy = true;
        try
        {
            do
            {
                _bitmapPending = false;
                await EnsurePageBitmapsCoreAsync();
            }
            while (_bitmapPending);
        }
        finally
        {
            _bitmapBusy = false;
        }
    }

    /// <summary>
    /// 一页位图在给定缩放下「应该渲染成多少像素宽」——判据和实际渲染必须用同一个口径。
    /// 与渲染循环 1920~1925 行的公式完全一致：min(zoom, EffRasterZoom) × DPI，封顶 3600。
    /// 这样判据天然带上了 3600 上限：超过上限后 wantPx 不再涨，就不会再触发无谓重渲。
    /// </summary>
    private int RasterPixelWidth(PageView page, double zoom)
    {
        // 1.1.0：底图只画「原纸」那一块，宽度要用 BaseW ——
        // 用 page.W 的话，加过留白的页会白白多渲一圈空白像素（最多 3600 封顶，白烧显存）。
        if (page.BaseW <= 0) return 1;
        var raster = Math.Min(zoom, EffRasterZoom) * RasterScale;
        return Math.Min(MaxPagePixelWidth, Math.Max(1, (int)Math.Round(page.BaseW * raster)));
    }

    /// <summary>
    /// 位图像素宽低于当前所需的这个比例才重渲。0.88 = 差 12% 以上才算「不够清晰」。
    /// 留这条容忍带是为了吃掉捏合时的小抖动：手指每帧微调 1~2% 不该触发 3600 宽重渲。
    /// </summary>
    private const double ZoomRedrawDeficit = 0.88;

    /// <summary>探针 A/B 开关：设了 FOCUSNOTE_ZOOM_OLD_RULE=1 就用改造前的重渲判据对照。</summary>
    private bool _zoomPerfOldRule =
        Environment.GetEnvironmentVariable("FOCUSNOTE_ZOOM_OLD_RULE") == "1";

    /// <summary>探针计数：本轮 EnsurePageBitmapsCoreAsync 真正重渲了几页。</summary>
    private int _zoomPerfRenders;

    // 缩放帧剖析（--zoom-frame-prof）：只记数，不写日志，正常运行时开销可忽略。
    private long _zoomPerfMenuTicks;
    private int _zoomPerfLowResKicks;
    private int _zoomPerfLowResPainted;
    private bool _zoomPerfSkipMenuLoop;
    private bool _zoomPerfSuppressLowRes;
    private bool _zoomPerfSkipThumbHeight;

    private async Task EnsurePageBitmapsCoreAsync()
    {
        var session = _active;
        if (session is null) return;

        if (session.Doc is null || session.Pages.Count == 0)
        {
            // 空白笔记没有 PDF 底图，只剩补墨迹层这一件事
            await EnsureNearInkAsync(session);
            if (ReferenceEquals(session, _active)) ApplyPagePenInput();
            return;
        }

        // page.Top / page.H 都是内容坐标，视口高度要除以缩放才能和它们比
        var view = Viewport.ActualHeight / _zoom;
        var top = _scrollY - view;
        var bottom = _scrollY + view * 2;

        // 先把离视口远的页清掉，再按「离视口中心远近」排序。
        //
        // ⚠️ 0.7.6：以前是**按页号从小到大**遍历。停在第一页时没问题，但一本
        // 260 页的讲义翻到第 120 页时，第一张渲的却是视口上方那一页（用户看不全），
        // 用户正盯着的那一页排在第三、第四位 —— 一屏 4 页 × 45ms ≈ 180ms 之后
        // 才轮到它，观感就是「点开/滑到位之后先白一下才出内容」。
        // 排完序后第一张永远是屏幕中间那页，感知延迟直接砍到 1/4。
        var center = _scrollY + view / 2;
        var targets = new List<PageView>(6);
        var rendered = 0;
        var viewportLogged = false;

        // 视口（不含上下预留那一屏）里还差几张图 —— 判断「用户眼前这一屏够不够看」。
        int VisibleGap(EditorSession s)
        {
            var visTop = _scrollY;
            var visBottom = _scrollY + view;
            var gap = 0;
            foreach (var p in s.Pages)
            {
                if (p.HasBitmap) continue;
                if (p.Top + p.H < visTop || p.Top > visBottom) continue;
                gap++;
            }
            return gap;
        }

        foreach (var page in session.Pages)
        {
            var pageTop = page.Top;
            var pageBottom = page.Top + page.H;
            var near = pageBottom >= top && pageTop <= bottom;

            if (!near)
            {
                if (page.HasBitmap)
                {
                    SetPageBitmap(page, null);
                    page.HasBitmap = false;
                    page.BitmapRequested = false;
                    page.BitmapZoom = 0;
                }
                ClearPatch(page);
                continue;
            }

            // 缩放停手后，只有「当前位图明显不够清晰」才重渲 —— 这是缩放跟手的关键。
            //
            // ⚠️ 0.9.57 修「缩放卡顿」：旧判据是 BitmapZoom < EffRasterZoom * 0.92（≈5.52），
            // 一个跟当前缩放无关的固定阈值。后果：位图只要没渲到 5.52 倍，
            // 哪怕是**缩小**、或捏合时**微调 1%**，停手都把视口每页按 3600 宽重渲一遍
            // （单页渲染 57~80ms + UI 线程上传几十 MB），几页串起来就是肉眼可见的顿一下。
            //
            // 新判据按「位图像素宽 vs 当前缩放需要的像素宽」比：
            //   - 缩小：需要的宽度变小，旧的大图缩小只会更清晰 → 不重渲；
            //   - 微调：差距落在 ZoomRedrawDeficit 容忍带内 → 不重渲；
            //   - 放大到 3600 上限后：需要的宽度被 RasterPixelWidth 卡住不再涨 → 不重渲
            //     （这正是旧判据在 6 倍以上靠视口补丁那层想做、却没做到的事）。
            // 不清空 Source，新图到了再替换，避免闪白。
            // ZoomPerfForTestAsync 探针里可用 FOCUSNOTE_ZOOM_OLD_RULE=1 复现旧判据做 A/B。
            bool needRedraw;
            if (_zoomPerfOldRule)
            {
                // 改造前的判据，仅供探针 A/B 对照，正常运行永远是 false
                needRedraw = page.HasBitmap && page.BitmapZoom < EffRasterZoom * 0.92;
            }
            else
            {
                // BitmapZoom=0 是滚动时垫的低清图（480 宽），必然要换高清
                var havePx = page.BitmapZoom > 0
                    ? RasterPixelWidth(page, page.BitmapZoom)
                    : LowResPrefetchWidth;
                var wantPx = RasterPixelWidth(page, _zoom);
                needRedraw = page.HasBitmap && havePx < wantPx * ZoomRedrawDeficit;
            }
            if (needRedraw) page.BitmapRequested = false;

            if (page.BitmapRequested) continue;
            targets.Add(page);
        }

        if (targets.Count > 1)
            targets.Sort((a, b) => Math.Abs(a.Top + a.H / 2 - center)
                                    .CompareTo(Math.Abs(b.Top + b.H / 2 - center)));

        // 0.9.45：先给「用户正盯着的那一页」垫一张低清图，再慢慢换高清。
        //
        // 3600 宽的整页渲染在复杂 PDF 上并不便宜：实测 244 页电子课本的封面页
        // 要 2.4 秒（PDFium 光栅化 + 60MB 纹理上传），这 2.4 秒里纸面是全白的，
        // 用户看到的就是「点了卡片，白屏两秒」。480 宽只要十几毫秒，
        // 先把纸点亮，高清到了再原地替换——观感从「等两秒」变成「点开就有」。
        if (targets.Count > 0)
            await PaintLowResFirstAsync(session, targets[0]);

        foreach (var page in targets)
        {
            // 出下一张之前先看总预算：别的文档可能刚占满了，
            // 不腾地方的话这一张就会在 SetBitmapAsync 里失败（表现是白页）
            EnforceBitmapBudget();

            page.BitmapRequested = true;

            try
            {
                var doc = session.Doc;
                var index = page.Index;
                if (index >= doc.PageCount) continue;

                // 按「页面显示宽度 × 缩放 × 屏幕 DPI」出图，放大才看得清。
                // 封顶 3600：A4 到这个宽度已是 400+ DPI，再往上单页 40MB 起步，
                // 而高倍清晰度交给视口补丁。用 RasterPixelWidth 与上面的判据共用口径。
                var pixelWidth = RasterPixelWidth(page, _zoom);

                var bitmap = await Task.Run(() => doc.RenderPage(index, pixelWidth));

                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap);
                bitmap.Dispose();

                // 期间可能已切走文档，别把旧文档的图贴到新文档的页上。
                // ⚠️ 必须把 BitmapRequested 复位：不清的话这一页会永远停在
                // 「已排队」状态，切回来时既没有图也不会重排，整页一直是白的。
                if (!ReferenceEquals(_active, session))
                {
                    page.BitmapRequested = false;
                    continue;
                }

                SetPageBitmap(page, source);
                // 记「有效倍率」而不是 _zoom：8 倍和 16 倍渲出来是同一张图，
                // 记 _zoom 会让每次改档位都白重渲一遍 73MB 的大图。
                page.BitmapZoom = Math.Min(_zoom, EffRasterZoom);
                page.HasBitmap = true;
                rendered++;
                _zoomPerfRenders++;
                NoteFirstPaint(index, lowRes: false);

                // 每出完一张就看一眼视口：这一轮只要「屏幕上真正看得见的那几页」
                // 都齐了就打一行 —— 那才是用户感知到的时刻，不是整轮跑完的时刻。
                if (!viewportLogged && BitmapLogEnabled && VisibleGap(session) == 0)
                {
                    viewportLogged = true;
                    InkProbe.Log($"BITMAP viewport ready {_firstPaintWatch.ElapsedMilliseconds}ms");
                }
            }
            catch (Exception ex)
            {
                page.BitmapRequested = false;
                // 以前这里静默吞掉：内存吃紧时 SetBitmapAsync 失败，
                // 用户只看到「页面是白的」，日志里一个字都没有
                InkProbe.Log($"bitmap fail p{page.Index} w={page.W:F0} zoom={_zoom:F2}: " +
                             $"{ex.GetType().Name} {ex.Message}");
            }
        }

        // 视口高清补丁（0.9.2）：6.5 倍以上才有，给看得见的那一小块补 1:1 清晰度。
        // 放在位图之后、墨迹之前——它和位图一样是「有没有内容」，比「有没有批注」急。
        await EnsurePagePatchesAsync(session);

        // 墨迹层放在图之后补（0.7.6）。建一次 InkPresenter + 把笔迹装回去是
        // 几十毫秒的 UI 线程工作，以前排在铺图之前 —— 首屏那一页的底图因此要
        // 多等一整轮才出来。图是「有没有内容」，笔迹是「有没有批注」，
        // 先给内容。
        await EnsureNearInkAsync(session);

        // 0.4.20：滚动会让「视口附近的页」整批换人。EnsureNearInkAsync 会跳过
        // 层已加载的页，所以那些页不会走 EnsurePageInkAsync 的补配 —— 这里按当前
        // 工具补一次接笔状态。ApplyPagePenInput 只处理活动文档视口内已建层的页，
        // 通常就几页，代价很小；不补的话滚回去写字会没墨迹。
        if (ReferenceEquals(session, _active)) ApplyPagePenInput();

        // 跟随性指标（0.7.6）：gap = 视口内还没图的页数。滚动结束到 gap 归零的
        // 时间就是用户能感知到的「跟上来的延迟」，调预取节奏靠它对数。
        if (rendered > 0 && BitmapLogEnabled)
            InkProbe.Log($"BITMAP full rendered={rendered} gap={VisibleGap(session)}");
    }

    /// <summary>
    /// 给「首屏那一页」抢一张低清图（0.9.45）。
    ///
    /// <para>
    /// 只做一页：首屏的痛点不是「几页都慢」，而是「用户正盯着的那一页要等两秒多」。
    /// 480 宽渲染 + 纹理上传总共十几毫秒，先把纸点亮，高清循环随后原地覆盖 Source，
    /// 中间不会闪白（不经过 null）。
    /// </para>
    /// <para>
    /// 走 <see cref="_lowResRendering"/> 登记，滚动预取那边就不会重复渲同一页。
    /// </para>
    /// </summary>
    private async Task PaintLowResFirstAsync(EditorSession session, PageView page)
    {
        if (session.Doc is not { } doc) return;
        if (page.HasBitmap) return;
        if (!_lowResRendering.Add(page)) return;

        var index = page.Index;

        try
        {
            if (index >= doc.PageCount) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var bitmap = await Task.Run(() => doc.RenderPage(index, LowResPrefetchWidth));
            var renderMs = watch.ElapsedMilliseconds;

            watch.Restart();
            var source = new SoftwareBitmapSource();

            try
            {
                await source.SetBitmapAsync(bitmap);
            }
            finally
            {
                bitmap.Dispose();
            }

            // 渲染与上传分开记：慢在哪儿决定了下一步改什么
            // （PDFtoImage 每次 ToImage 都会重新解析整本文档，那才是大头）
            InkProbe.Log($"lowres-first p{index} render={renderMs}ms " +
                         $"upload={watch.ElapsedMilliseconds}ms");

            // 期间可能已切走文档，别把旧文档的图贴到新文档的页上
            if (!ReferenceEquals(_active, session)) return;

            // 高清要是已经抢先到位，就别拿低清盖回去
            if (page.HasBitmap && page.BitmapZoom > 0) return;

            SetPageBitmap(page, source);
            page.BitmapZoom = 0;      // 0 = 低清：之后必然触发一次高清重渲
            page.HasBitmap = true;
            NoteFirstPaint(index, lowRes: true);
        }
        catch (Exception ex)
        {
            // 低清只是「先看一眼」，失败不影响高清那一轮；但要留痕
            InkProbe.Log($"lowres-first fail p{index}: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            _lowResRendering.Remove(page);
        }
    }

    /// <summary>
    /// 把「不是当前这本」的文档占着的大块资源还掉。
    ///
    /// 位图不在托管堆里，GC 永远看不到它；PDF 的整份字节虽然在大对象堆上，
    /// 但只要 session 还活着就一直有引用、也不会被回收。
    /// 两本 220 页讲义各自留着 69MB 字节 + 一整套页位图，再开第三本就会把
    /// 渲染层推到资源耗尽（纸面变白 → UI 卡死 → 闪退）。
    ///
    /// 墨迹层也一起卸：每页一个 InkCanvas 就意味着一整套 InkPresenter，
    /// 翻过整本 220 页讲义会攒下两百多个。切走时把笔迹落到 PageInk 再清空容器，
    /// 切回来 EnsurePageInkAsync 会照原样装回来（视觉树不动，只动数据）。
    /// </summary>
    private async Task ReleaseIdleResourcesAsync(EditorSession? keep)
    {
        // 0.9.80：回首页那条路是 fire-and-forget（`_ = ReleaseIdleResourcesAsync(_active)`），
        // 用户 1~2 秒后点开同一本笔记，两路释放／重建就会并发操作同一批位图与 PDFium 实例。
        // 合成层在这种并发下会直接 fail-fast（0xC000027B）。串行化后最多多等几十毫秒。
        await _releaseGate.WaitAsync();
        try
        {
            await ReleaseIdleResourcesCoreAsync(keep);
        }
        finally
        {
            _releaseGate.Release();
        }
    }

    /// <summary>释放资源的真正实现。所有调用方必须先拿到 <c>_releaseGate</c>（见上）。</summary>
    private async Task ReleaseIdleResourcesCoreAsync(EditorSession? keep)
    {
        foreach (var session in _sessions)
        {
            if (ReferenceEquals(session, keep)) continue;

            foreach (var page in session.Pages)
            {
                if (!page.HasBitmap) continue;
                SetPageBitmap(page, null);
                page.HasBitmap = false;
                page.BitmapRequested = false;
                page.BitmapZoom = 0;
            }

            // 补丁引用的是文件路径渲染的独立实例，整页位图还了它也该还
            ClearSessionPatches(session);

            session.Doc?.ReleaseData();

            // 撤销/重做里握着的是容器里的 InkStroke 对象，清空容器会让它们脱钩
            // （AddStrokes 会静默失败），所以有历史记录时干脆不动墨迹
            if (session.Undo.Count > 0 || session.Redo.Count > 0) continue;

            foreach (var page in session.Pages)
            {
                // 多图层：逐层把笔迹写回 PageLayers 再清空容器。顺序反了就是丢笔迹。
                var anyLoaded = false;
                foreach (var layer in page.Layers)
                {
                    if (layer.Ink is null || !layer.InkLoaded) continue;
                    if (layer.Container is not { } container) continue;

                    anyLoaded = true;
                    if (container.GetStrokes().Count == 0) { layer.InkLoaded = false; continue; }

                    try
                    {
                        var isf = await InkSerializer.SaveAsync(container);
                        var stored = session.PageLayers.Count > page.Index
                            ? session.PageLayers[page.Index].FirstOrDefault(l => l.Id == layer.Id)
                            : null;
                        if (stored is not null) stored.Ink = isf;

                        container.Clear();
                        layer.InkLoaded = false;
                    }
                    catch
                    {
                        // 序列化失败就别清，宁可多占内存也不能丢内容
                    }
                }

                if (!anyLoaded) continue;

                // 这一页的脏标记要一起清掉：保存流程会「从容器重新 dump」，
                // 容器已经空了，留着脏标记就会把 PageInk 覆盖成 null，笔迹真丢
                session.Dirty.Remove(page.Index);
            }
        }
    }

    /// <summary>
    /// 全部文档的位图总内存超预算时，从离当前视口最远的那一页开始丢。
    /// 丢掉的页下次滚回来会重渲，代价是几十毫秒；留着不放的代价是整个进程崩掉。
    /// </summary>
    private void EnforceBitmapBudget()
    {
        var total = 0L;
        var entries = new List<(PageView Page, double Distance)>();

        foreach (var session in _sessions)
        {
            foreach (var page in session.Pages)
            {
                if (!page.HasBitmap) continue;
                total += EstimateBitmapBytes(page) + EstimatePatchBytes(page);
                entries.Add((page, DistanceFromViewport(session, page)));
            }
        }

        if (total <= BitmapBudgetBytes) return;

        // 最远（距离最大）的先丢
        entries.Sort((a, b) => b.Distance.CompareTo(a.Distance));

        foreach (var (page, _) in entries)
        {
            if (total <= BitmapBudgetBytes) break;

            total -= EstimateBitmapBytes(page) + EstimatePatchBytes(page);
            SetPageBitmap(page, null);
            page.HasBitmap = false;
            page.BitmapRequested = false;
            page.BitmapZoom = 0;
            ClearPatch(page);
        }

        InkProbe.Log($"bitmap budget: trimmed to {total / 1048576}MB");
    }

    /// <summary>这一页离当前视口中心多远（内容坐标）。不在当前文档里的，按视口中心算。</summary>
    private double DistanceFromViewport(EditorSession session, PageView page)
    {
        var center = ReferenceEquals(session, _active)
            ? _scrollY + Viewport.ActualHeight / _zoom / 2
            : 0;

        return Math.Abs(page.Top + page.H / 2 - center);
    }

}
