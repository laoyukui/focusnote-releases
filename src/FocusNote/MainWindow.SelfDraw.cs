using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using FocusNote.Services;

namespace FocusNote;

/// <summary>
/// 0.9.5「按住不动直接变」：笔还没抬起来时，那一笔由应用自己画。
///
/// <para>
/// 平台限制（都实测过）：WinUI 3 的 InkCanvas 把「笔落 → 抬笔」之间的湿墨画在系统
/// 低延迟图层里，程序读不到、删不掉，也没有单独关掉湿墨的接口。但实测发现一个可用的
/// 缝隙：把活动墨迹层的 <c>Opacity</c> 设成 <b>0.01</b>（肉眼完全看不见、但仍算「可见」），
/// 系统湿墨会一起消失，而 InkPresenter 的命中测试和笔画采集**照常工作**；
/// 设成 0 则连 StrokeStarted 都不触发，笔完全收不到。
/// </para>
///
/// <para>
/// 于是落笔时：活动墨迹层降到 0.01 → 本层已有笔迹用自绘快照顶上 → 用光标轨迹
/// （GetCursorPos 轮询，见 MainWindow.Snap.cs）实时画「当前这一笔」。停住 600ms
/// 识别成功后，直接把这条自绘线的点换成规则形状 —— 这是真的把线换了，不是盖一层。
/// 抬笔时 StrokesCollected 照常替换真笔迹，随后恢复 Opacity=1、撤掉自绘层，
/// 视觉上无缝。数据层（InkStroke、撤销、导出、缩略图、压感）一行没动。
/// </para>
///
/// <para>
/// 只在 <c>SnapArmed</c>（一笔成型开着 + 书法笔/圆珠笔）的这一笔期间生效；
/// 其他工具、开关关闭时，书写路径与 0.9.4 之前完全一致。
/// </para>
///
/// <para>
/// <b>0.9.6：整条路径已停用，代码只留作技术存档，别再打开。</b>
/// 真机（Surface Pen）实测两个致命问题：
/// ① 手写笔尖并不驱动系统光标，<c>GetCursorPos</c> 轮询拿不到笔尖轨迹，自绘的
///    Polyline 要么空、要么画歪；而系统湿墨已被 <c>Opacity=0.01</c> 藏掉 ——
///    用户看到「按住写字全程没墨，松手才整笔冒出来」。
/// ② 落笔时整页旧笔迹换成等宽自绘快照、抬笔时换回系统渲染，中途的 150ms 降级
///    和 800ms 兜底还会再切一次，其他墨迹因此被看成「抖了一下」。
/// 结论：湿墨这层不能碰。书写交回 InkCanvas，「按住不动直接变」改由
/// MainWindow.Snap.cs 里的 ShowSnapLiveOverlay 覆盖层实现。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 0.9.6 起默认恒关：任何残留调用都不会再接管书写渲染。
    /// 只有显式设环境变量 FOCUSNOTE_SELFDRAW=1 才打开，仅供以后换渲染框架时做隔离实验，
    /// 正式版永远不要开（真机两个症状见文件头）。
    /// </summary>
    private static bool SelfDrawEnabled =>
        Environment.GetEnvironmentVariable("FOCUSNOTE_SELFDRAW") == "1";

    private Canvas? _sdHost;
    private PageView? _sdPage;
    private InkCanvas? _sdInk;
    private Polyline? _sdLive;
    private DispatcherTimer? _sdTimer;
    private int _sdSeen;
    private bool _sdMorphed;
    private bool _sdActive;
    private double _sdSavedOpacity = 1;
    private long _sdEndAt;
    private long _sdNoPointAt;

    private sealed class StrokeGroup
    {
        public Windows.UI.Color Color;
        public double Width;
        public double Opacity;
        public PathGeometry Geometry = new();
    }

    /// <summary>落笔：接管这一笔的绘制。幂等，任何一步失败都完整回滚。</summary>
    private void BeginSelfDraw(PageView page)
    {
        if (!SelfDrawEnabled) return;   // 0.9.6：真机失败，见文件头说明
        EndSelfDraw();

        if (page.Ink is not { } ink || page.Container is not { } container) return;

        try
        {
            _sdSavedOpacity = ink.Opacity;
            ink.Opacity = 0.01;   // 0 = 完全不收笔（实测）；0.01 = 湿墨不可见但输入完好

            var host = new Canvas
            {
                Width = page.W,
                Height = page.H,
                IsHitTestVisible = false
            };
            Canvas.SetZIndex(host, 66);   // 墨迹层 10 / 激光 15 / 文字 55 之上，手柄 65 之下

            // 这一层已有的笔迹：书写期间由自绘层顶上，避免「一落笔之前的字全没了」。
            // 抬笔后立刻恢复系统渲染，所以这里只需近似（等宽圆头），不必还原压感笔锋。
            DrawExistingStrokes(host, container);

            var attrs = CurrentInkAttributes();
            _sdLive = new Polyline
            {
                Stroke = new SolidColorBrush(attrs.Color),
                StrokeThickness = Math.Max(1.5, attrs.Size.Width),
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            host.Children.Add(_sdLive);

            var at = page.Frame.Children.IndexOf(ink);
            if (at >= 0) page.Frame.Children.Insert(at + 1, host);
            else page.Frame.Children.Add(host);

            _sdHost = host;
            _sdPage = page;
            _sdInk = ink;
            _sdActive = true;
            _sdSeen = 0;
            _sdMorphed = false;
            _sdEndAt = 0;
            _sdNoPointAt = 0;

            _sdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _sdTimer.Tick += (_, _) => SelfDrawTick();
            _sdTimer.Start();

            InkProbe.Log($"SELFDRAW begin page={page.Index}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("SELFDRAW begin fail " + ex.Message);
            EndSelfDraw();
        }
    }

    /// <summary>把容器里已有的笔画画成自绘快照。按颜色/粗细分组，整组一个 Path，避免几百个元素。</summary>
    private static void DrawExistingStrokes(Canvas host, InkContainer container)
    {
        IReadOnlyList<InkStroke> strokes;
        try { strokes = container.GetStrokes(); }
        catch { return; }
        if (strokes is null || strokes.Count == 0) return;

        var groups = new Dictionary<string, StrokeGroup>();

        foreach (var stroke in strokes)
        {
            try
            {
                IReadOnlyList<InkPoint> pts = stroke.GetInkPoints();
                if (pts.Count < 2) continue;

                var attr = stroke.DrawingAttributes;
                var width = Math.Max(1.0, attr.Size.Width);
                var opacity = attr.DrawAsHighlighter ? 0.4 : 1.0;
                var key = $"{attr.Color.A},{attr.Color.R},{attr.Color.G},{attr.Color.B},{width:F2},{opacity}";

                if (!groups.TryGetValue(key, out var group))
                {
                    group = new StrokeGroup
                    {
                        Color = attr.Color,
                        Width = width,
                        Opacity = opacity
                    };
                    groups[key] = group;
                }

                var figure = new PathFigure { StartPoint = pts[0].Position, IsClosed = false };
                var segment = new PolyLineSegment();
                for (var i = 1; i < pts.Count; i++) segment.Points.Add(pts[i].Position);
                figure.Segments.Add(segment);
                group.Geometry.Figures.Add(figure);
            }
            catch
            {
                // 单笔读不出来就跳过，别让历史数据里的一笔坏数据毁掉整页书写
            }
        }

        foreach (var group in groups.Values)
        {
            host.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = group.Geometry,
                Stroke = new SolidColorBrush(group.Color),
                StrokeThickness = group.Width,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = group.Opacity,
                IsHitTestVisible = false
            });
        }
    }

    /// <summary>每 16ms 把新采集到的光标点追加到自绘的这一笔上。</summary>
    private void SelfDrawTick()
    {
        if (!_sdActive) return;

        // 兜底：抬笔后若 StrokesCollected 因任何原因没来，800ms 后自动把渲染权交还，
        // 否则 InkCanvas 会一直停在 0.01（等于整页笔迹消失）。
        if (!_snapStrokeActive)
        {
            if (_sdEndAt == 0) _sdEndAt = Environment.TickCount64 + 800;
            else if (Environment.TickCount64 > _sdEndAt) EndSelfDraw();
            return;
        }
        _sdEndAt = 0;

        if (_sdMorphed || _sdLive is null || _sdPage is null) return;

        var pts = CursorPagePoints(_sdPage);

        // 真机兜底：笔尖驱动系统光标这个假设万一在某台设备上不成立（或坐标换算失败），
        // 落笔 150ms 还一个点都采不到，就立刻把渲染权交还 InkCanvas —— 用户看到的是
        // 0.9.4 的行为（湿墨正常显示、抬笔后变），绝不会出现「写字全程空白」。
        var now = Environment.TickCount64;
        if (pts.Count == 0 && _sdSeen == 0)
        {
            if (_sdNoPointAt == 0) _sdNoPointAt = now;
            else if (now - _sdNoPointAt > 150)
            {
                InkProbe.Log("SELFDRAW fallback no-cursor-points");
                EndSelfDraw();
                return;
            }
        }
        else _sdNoPointAt = 0;

        if (pts.Count < _sdSeen)
        {
            // 环形缓冲被裁过（超长笔画）：从头重建一次
            _sdSeen = 0;
            _sdLive.Points.Clear();
        }
        if (pts.Count <= _sdSeen) return;

        for (var i = _sdSeen; i < pts.Count; i++) _sdLive.Points.Add(pts[i]);
        _sdSeen = pts.Count;
    }

    /// <summary>识别成功：把自绘的这一笔**直接换成**规则形状。返回 false 表示自绘没启用，走旧覆盖兜底。</summary>
    private bool MorphSelfDraw(SnapShape shape)
    {
        if (!_sdActive || _sdLive is null) return false;

        var outline = shape.Outline();
        if (outline.Count < 2) return false;

        var dense = Densify(outline, 2.0);
        var pc = new PointCollection();
        foreach (var p in dense) pc.Add(p);
        _sdLive.Points = pc;

        _sdMorphed = true;
        InkProbe.Log($"SELFDRAW morph {shape.Kind} pts={dense.Count}");
        return true;
    }

    /// <summary>形状确认后又继续动笔：这一笔继续跟着光标走，刚才认的形状作废。</summary>
    private void ResetSelfDraw()
    {
        if (!_sdActive || !_sdMorphed) return;
        _sdMorphed = false;
        _sdSeen = 0;
        _sdLive?.Points.Clear();
    }

    /// <summary>抬笔（或异常）后把渲染权完整交还 InkCanvas。幂等。</summary>
    private void EndSelfDraw()
    {
        if (!_sdActive) return;
        _sdActive = false;

        try { _sdTimer?.Stop(); } catch { }
        _sdTimer = null;

        var host = _sdHost;
        var ink = _sdInk;
        _sdHost = null;
        _sdInk = null;
        _sdPage = null;
        _sdLive = null;
        _sdMorphed = false;
        _sdSeen = 0;
        _sdEndAt = 0;
        _sdNoPointAt = 0;

        try
        {
            if (host is not null && host.Parent is Panel panel) panel.Children.Remove(host);
        }
        catch
        {
            // 页面已拆除就算了，元素随页一起回收
        }

        try
        {
            if (ink is not null) ink.Opacity = _sdSavedOpacity;
        }
        catch
        {
            // 同上
        }

        InkProbe.Log("SELFDRAW end");
    }
}
