using System.Security.Cryptography;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace FocusNote;

/// <summary>
/// 点名转盘（0.5.0）——编辑页工具栏最右那排里的「点名」。
///
/// 骨架和计算器一致：画布内非模态浮层、可拖动、Z 高于激光层、
/// 靠 <see cref="IsInOverlay"/> 挡住 Viewport 的指针逻辑。
///
/// 三条设计原则，改之前先看：
///  1. **先抽后转**。先定结果是哪个学生，再算一个让那一片停在指针下的角度。
///     反过来「看盘停哪算哪」没法和「本轮不重复」共存 —— 转到一半发现这人点过了，
///     要么食言要么重转，两种都很难看。
///  2. 指针和中央按钮**不在**旋转的 Canvas 里。塞进去就成指针跟着盘转，
///     一眼就看得出是假的（真转盘的指针是固定的）。
///  3. 转盘上只放得下 3~4 个字。人数一多（>16）就只画色块不画名字，
///     全名交给中央大字 —— 否则 42 个人就是一圈糊在一起的小字。
/// </summary>
public sealed partial class MainWindow
{
    // ==================== 状态 ====================

    private bool _rollVoice = true;
    private bool _rollSpinning;
    private bool _rollFullscreen;
    private double _rollAngle;              // 当前盘面角度（度，顺时针为正）
    private int _rollPickedIndex = -1;      // 停稳后指向名单里的下标
    private string? _rollLastPicked;        // 上一次念到的名字（「重播」用）
    private string _rollClassNameValue = ""; // 当前写进标题栏的班名（同值不重建 TextBlock）
    private List<string> _rollNames = [];   // 当前盘上名单的快照（转动中途不改，避免演出和结果错位）
    private readonly HashSet<string> _rollDrawn = new(StringComparer.Ordinal);  // 本轮已点
    private Dictionary<int, TextBlock> _rollLabels = [];   // 扇区里的姓名，停稳后把中奖那片加粗
    private Dictionary<int, XamlPath> _rollSlices = [];    // 扇区图形，停稳后给中奖那片描边高亮
    private double _rollLineW = 1;                          // 当前扇区分界线粗细（高亮时要按比例加粗）
    private Storyboard? _rollStory;
    private ScaleTransform? _rollPopScale;

    // 浮层拖动
    private bool _rollDragging;
    private uint _rollDragPointer;
    private double _rollDragX, _rollDragY;

    // 扇区配色：8 组中等明度的粉彩 + 深字。
    //
    // 0.5.1 之前用的是 #EEEDFE 这一档（几乎白），在笔记本屏幕上还看得出，
    // 投到教室投影仪/大屏上相邻扇区完全分不开，用户直接反馈「根本看不清」。
    // 这里整体压深一档：仍然浅于深色字，但相邻色相能一眼区分。
    private static readonly Color[] RollFillColors =
    [
        Color.FromArgb(0xFF, 0xD5, 0xCF, 0xF7),   // 紫
        Color.FromArgb(0xFF, 0xC2, 0xDC, 0xF3),   // 蓝
        Color.FromArgb(0xFF, 0xBE, 0xE8, 0xD6),   // 青绿
        Color.FromArgb(0xFF, 0xF7, 0xD6, 0xA6),   // 橙
        Color.FromArgb(0xFF, 0xD3, 0xE4, 0xA2),   // 黄绿
        Color.FromArgb(0xFF, 0xF6, 0xC2, 0xD2),   // 粉
        Color.FromArgb(0xFF, 0xF7, 0xC8, 0xB6),   // 珊瑚
        Color.FromArgb(0xFF, 0xD6, 0xD3, 0xC6),   // 米灰
    ];

    private static readonly Color[] RollInkColors =
    [
        Color.FromArgb(0xFF, 0x3C, 0x34, 0x89),
        Color.FromArgb(0xFF, 0x0C, 0x44, 0x7C),
        Color.FromArgb(0xFF, 0x08, 0x50, 0x41),
        Color.FromArgb(0xFF, 0x63, 0x38, 0x06),
        Color.FromArgb(0xFF, 0x27, 0x50, 0x0A),
        Color.FromArgb(0xFF, 0x72, 0x24, 0x3E),
        Color.FromArgb(0xFF, 0x71, 0x2B, 0x13),
        Color.FromArgb(0xFF, 0x44, 0x44, 0x41),
    ];

    // ==================== 开关 ====================

    private void RollToggle_Click(object sender, RoutedEventArgs e)
    {
        if (RollPanel.Visibility == Visibility.Visible) { HideRoll(); return; }
        ShowRoll();
    }

    private void RollClose_Click(object sender, RoutedEventArgs e) => HideRoll();

    private void ShowRoll()
    {
        // 抽中时的弹动作用在「名字」上，不再弹按钮：名字才是这一刻的焦点。
        // 顺带避开一个坑——按钮挂 ScaleTransform 之后，抽中后它的位置会算错
        // （UIA 报的矩形跑到面板右边、截图里整颗按钮消失），不挂就没有这件事。
        _rollPopScale ??= RollResultScale;

        _rollFullscreen = false;
        ApplyRollLayout();

        RollOffset.X = 0;
        RollOffset.Y = 0;
        ShowOverlayPopup(RollPanel);
        SyncCanvasInput();   // 0.9.25：点名面板也要能用手写笔点

        // 每次打开都重读名单：用户可能刚在对话框里改过，也可能换了台机器
        ReloadRollNames(resetRound: true);
        SyncRollVoiceUi();

        // 语音初始化放在**面板配置完之后**：第一次要加载语音包元数据，
        // 实测冷启动会卡 0.1~2 秒（偶发更久）。放在最前面的话，
        // 用户会看到「点了点名，半天没反应」。
        SpeechService.Init();
        SyncRollVoiceUi();

        InkProbe.Log($"ROLL open class={RosterStore.Active?.Name ?? "-"} names={_rollNames.Count} " +
                     $"voice={(SpeechService.IsAvailable ? SpeechService.VoiceLabel : "none")}");
    }

    /// <summary>收起面板并复位（关浮层 / 回首页 / 切文档都会调）。</summary>
    private void HideRoll()
    {
        StopRollSpin();

        HideOverlayPopup(RollPanel);
        SyncCanvasInput();              // 0.9.25：收起后立刻把笔还给纸面
        _overlayPointerIds.Clear();     // 和计算器共用一个集合，清干净不留幽灵指针
        _rollSpinning = false;
        _rollPickedIndex = -1;
        SpeechService.Stop();

        if (_rollFullscreen)
        {
            _rollFullscreen = false;
            ApplyRollLayout();
        }

        RollOffset.X = 0;
        RollOffset.Y = 0;
        SyncRollUi();
    }

    // ==================== 名单同步 / 状态 ====================

    /// <summary>从 RosterStore 重读当前班，刷新盘面。</summary>
    private void ReloadRollNames(bool resetRound)
    {
        var cls = RosterStore.Active;
        _rollNames = cls?.Students is { Count: > 0 } s ? [.. s] : [];

        if (resetRound)
        {
            _rollDrawn.Clear();
        }
        else
        {
            // 保留还在名单里的已点记录（编辑名单后不该把整轮清空）
            _rollDrawn.RemoveWhere(n => !_rollNames.Contains(n));
        }

        _rollPickedIndex = -1;
        _rollLastPicked = null;

        RebuildWheel();
        SyncRollUi();
    }

    /// <summary>
    /// 班级名更新走「换一个新 TextBlock」，不原地改文本。
    ///
    /// 真因是一路对照出来的：同一段文字并排两份，一份 XAML 静态写死、从没被代码碰过，
    /// 另一份由代码赋同一个值 —— 静态那份干净，代码赋的那份首字「冠」必是双层轮廓。
    /// 换 Inlines.Clear()+Add(Run)、换 FontFamily、换 Normal/Bold、字号取整数、
    /// 去掉 XAML 初值、加「同值不重复赋值」守卫，全都无效；只要 TextBlock 在运行时
    /// 被赋过新文本，首个字形就和旧 layout 叠着画。
    ///
    /// 所以绕开这条路：换名时 new 一个 TextBlock 顶替旧元素，新元素的首帧等价于
    /// 静态文本。换名只发生在开面板/切班，重建一个文本元素的代价可以忽略。
    /// </summary>
    private void SetRollClassName(string name)
    {
        if (string.Equals(_rollClassNameValue, name, StringComparison.Ordinal)) return;
        _rollClassNameValue = name;

        var tb = new TextBlock
        {
            Text = name,
            FontSize = RollClassName.FontSize,
            FontWeight = RollClassName.FontWeight,
            Foreground = RollClassName.Foreground,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var idx = RollClassHost.Children.IndexOf(RollClassName);
        if (idx >= 0) RollClassHost.Children[idx] = tb;
        else RollClassHost.Children.Insert(0, tb);
        RollClassName = tb;
    }

    private void SyncRollUi()
    {
        var cls = RosterStore.Active;
        SetRollClassName(cls?.Name ?? "未选班级");
        RollCountText.Text = cls is null ? "" : $"{cls.Students.Count} 人";

        if (_rollSpinning)
        {
            RollStatusText.Text = "转动中…";
            SetRollResult("转动中…", big: false);
            RollCenterText.Text = "…";
        }
        else if (_rollNames.Count == 0)
        {
            RollStatusText.Text = "点「名单」导入学生";
            SetRollResult("还没有名单", big: false);
            RollCenterText.Text = "导入名单";
        }
        else if (_rollPickedIndex >= 0 && _rollLastPicked is { } last)
        {
            // 名字挪到转盘上方以后，这里只留「本轮进度」——名字本身不再重复显示
            RollStatusText.Text = $"本轮 {_rollDrawn.Count} / {_rollNames.Count} · 再点「再抽一次」";
            SetRollResult(last, big: true);
            RollCenterText.Text = "再抽一次";
        }
        else
        {
            RollStatusText.Text = _rollDrawn.Count > 0
                ? $"本轮 {_rollDrawn.Count} / {_rollNames.Count}"
                : "点「开始」转起来";
            SetRollResult("准备好了吗", big: false);
            RollCenterText.Text = "开始";
        }

        // 不用 IsEnabled：置灰会把紫底变灰，转的时候很难看。
        // 只摘命中测试，外观保持不变，也不吃指针。
        // 注意**空名单时仍然可点** —— 那一下正好用来把导入对话框弹出来。
        RollSpinButton.IsHitTestVisible = !_rollSpinning;
    }

    private void SetRollResult(string text, bool big)
    {
        // 同上：同值反复赋值会让首字重影，只在真变了才写
        if (!string.Equals(RollResultName.Text, text, StringComparison.Ordinal))
            RollResultName.Text = text;
        RollResultName.FontWeight = big
            ? Microsoft.UI.Text.FontWeights.Bold
            : Microsoft.UI.Text.FontWeights.Normal;
        RollResultName.FontSize = big ? (_rollFullscreen ? 64 : 34) : 14;
        RollResultName.Opacity = big ? 1.0 : 0.45;
    }

    // ==================== 盘面绘制 ====================

    private void RebuildWheel()
    {
        RollWheel.Children.Clear();
        _rollLabels.Clear();
        _rollSlices.Clear();

        var d = RollWheel.Width;
        if (double.IsNaN(d) || d < 40) d = 300;
        var r = d / 2;
        var n = _rollNames.Count;

        RollSpin.CenterX = r;
        RollSpin.CenterY = r;

        if (n == 0)
        {
            // 空盘：一圈浅灰，别留一个黑洞
            var empty = new Ellipse
            {
                Width = d - 6,
                Height = d - 6,
                Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0xF4, 0xF4, 0xF7)),
                Stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0xE9, 0xE9, 0xEF)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(empty, 3);
            Canvas.SetTop(empty, 3);
            RollWheel.Children.Add(empty);
            return;
        }

        // 一个人：整圆，没有分界。SectorGeometry 在 360° 时算不出弧（起终点重合）
        if (n == 1)
        {
            RollWheel.Children.Add(new Ellipse
            {
                Width = d,
                Height = d,
                Fill = new SolidColorBrush(RollFillColors[0]),
            });
            return;
        }

        var seg = 360.0 / n;
        // 分界线跟着盘尺寸走：全屏时 1px 白线在大盘上几乎看不见，
        // 相邻两块深色扇区就糊成一片了
        var lineW = Math.Clamp(r * 0.007, 1, 2.5);
        _rollLineW = lineW;
        for (var i = 0; i < n; i++)
        {
            var a0 = -90 + i * seg;
            var a1 = a0 + seg;

            var slice = new XamlPath
            {
                Data = SectorGeometry(r, r, r - 0.5, a0, a1),
                Fill = new SolidColorBrush(RollFillColors[i % RollFillColors.Length]),
                Stroke = new SolidColorBrush(Microsoft.UI.Colors.White),
                StrokeThickness = lineW
            };
            RollWheel.Children.Add(slice);
            _rollSlices[i] = slice;

            AddSectorLabel(i, r, a0, seg, _rollNames[i]);
        }
    }

    /// <summary>扇区标签的几何参数（纯函数，<c>--roll-probe</c> 直接验它）。</summary>
    internal readonly record struct SectorLabelMetrics(
        double Font, double Len, double Rot, double ThicknessInner);

    /// <summary>
    /// 算一片扇区里那行字的字号、长度、旋转角。
    ///
    /// 三个硬约束：
    /// <list type="number">
    /// <item>字号按<b>内端</b>（扇形最窄处）弦宽算 —— 文字框是矩形，按中段算的话内端会溢出到隔壁；</item>
    /// <item><c>Font*1.25 ≤ ThicknessInner</c>，保证行高不越界；</item>
    /// <item>左半边（rot 落在 ±90 之外）翻 180°，否则整圈有一半是倒着读的。</item>
    /// </list>
    /// </summary>
    internal static SectorLabelMetrics ComputeSectorLabel(double r, double seg, double midDeg, int charCount)
    {
        // 文字整体靠外：扇区越靠外越宽。内端让开中央按钮，外端让开指针。
        var inner = r * 0.58;
        var outer = r * 0.90;
        var len = Math.Max(36, outer - inner);

        var thicknessInner = 2 * inner * Math.Sin(seg / 2 * Math.PI / 180);

        var chars = Math.Max(1, charCount);
        var byThickness = thicknessInner * 0.66;      // 给行高留约 17% 间隙
        var byLength = len / (chars * 1.12);
        var byScale = r * 0.105;
        var font = Math.Clamp(Math.Min(byThickness, Math.Min(byLength, byScale)), 8.5, 30);

        // 旋转角归一化到 [-90, 90]：先收进 (-180,180]，再把左半边翻 180°。
        // 注意翻完还得再归一化一次 —— 只写成「rot += 180」的话 172.5° 会变成 352.5°，
        // 角度上等价于 -7.5°、看着没问题，但状态不可控（自检当场抓到）。
        var rot = ((midDeg % 360) + 360) % 360;
        if (rot > 180) rot -= 360;
        if (rot > 90) rot -= 180;
        else if (rot < -90) rot += 180;

        return new SectorLabelMetrics(font, len, rot, thicknessInner);
    }

    /// <summary>
    /// 扇区里的那行字：沿半径方向排（真转盘的做法）。
    ///
    /// 0.5.0 是水平摆放、宽度取「弦长」，于是 17 人以上扇区窄到放不下，
    /// 干脆整圈不画字（<c>count &gt; 16 return</c>）—— 24 人的班打开就是一圈纯色块，
    /// 用户会说「根本看不清」。改成径向排布后，窄扇区也能放下完整姓名。
    /// </summary>
    private void AddSectorLabel(int index, double r, double a0, double seg, string name)
    {
        var n = _rollNames.Count;
        if (n <= 1) return;                       // 单人整圆：中央大字已够，别叠两层

        var text = n > 60 ? (index + 1).ToString() : name;

        var midDeg = a0 + seg / 2;
        var mid = midDeg * Math.PI / 180;

        var m = ComputeSectorLabel(r, seg, midDeg, text.Length);
        var font = m.Font;
        var len = m.Len;

        var midR = (r * 0.58 + r * 0.90) / 2;
        var cx = r + midR * Math.Cos(mid);
        var cy = r + midR * Math.Sin(mid);

        var tb = new TextBlock
        {
            Text = text,
            FontSize = font,
            Foreground = new SolidColorBrush(RollInkColors[index % RollInkColors.Length]),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextScaleFactorEnabled = false,
        };

        // 用 Grid 包一层：Canvas 不参与布局对齐，TextBlock 直接摆在 Canvas 里时
        // VerticalAlignment 不生效、字贴框顶，看着歪。旋转也挂在 host 上。
        var host = new Grid
        {
            Width = len,
            Height = font * 1.25,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform { Angle = m.Rot },
        };
        host.Children.Add(tb);

        // 从 UIA 的控制视图里摘掉：几十个扇区名字会被读屏软件当成几十个条目念一遍，
        // 而中央按钮上的名字才是真正要传达的那个（也避免自动化脚本点到扇区小字）。
        AutomationProperties.SetAccessibilityView(host, AccessibilityView.Raw);

        Canvas.SetLeft(host, cx - len / 2);
        Canvas.SetTop(host, cy - font * 0.625);
        RollWheel.Children.Add(host);
        _rollLabels[index] = tb;
    }

    /// <summary>
    /// 停稳以后把中奖那片标出来。
    ///
    /// 注意：<b>不能</b>像 0.5.0 那样把字转回水平 —— 现在的字是沿半径排的，
    /// 旋转它会让字歪出自己那条扇区，看起来像贴错了位置。
    /// 中奖者反正会以大字出现在中央按钮上，这里只做「加粗 + 提亮 + 略微放大」。
    /// </summary>
    private void HighlightWinnerLabel(int idx)
    {
        foreach (var (i, tb) in _rollLabels)
        {
            var on = i == idx;
            tb.FontWeight = on ? Microsoft.UI.Text.FontWeights.Bold
                               : Microsoft.UI.Text.FontWeights.Normal;
            tb.Opacity = on ? 1 : 0.7;
        }

        // 再给中奖那片描一圈深边。大班里几十个名字必然挤，靠逐一读字很费劲，
        // 描边让「指针底下是哪一片」一眼可辨，全名交给中央大字。
        foreach (var (i, slice) in _rollSlices)
        {
            var on = i == idx;
            slice.Stroke = new SolidColorBrush(on
                ? Color.FromArgb(0xFF, 0x2E, 0x2E, 0x38)
                : Microsoft.UI.Colors.White);
            slice.StrokeThickness = on ? _rollLineW * 3.2 : _rollLineW;
        }
    }

    /// <summary>转下一轮之前把上一轮的高亮取消。</summary>
    private void ResetWheelLabels()
    {
        foreach (var tb in _rollLabels.Values)
        {
            tb.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            tb.Opacity = 1;
        }

        foreach (var slice in _rollSlices.Values)
        {
            slice.Stroke = new SolidColorBrush(Microsoft.UI.Colors.White);
            slice.StrokeThickness = _rollLineW;
        }
    }

    /// <summary>一块扇形：圆心 → 弧起点 → 弧 → 闭合。</summary>
    private static PathGeometry SectorGeometry(double cx, double cy, double r, double a0Deg, double a1Deg)
    {
        var fig = new PathFigure
        {
            StartPoint = new Point(cx, cy),
            IsClosed = true,
            IsFilled = true
        };
        fig.Segments.Add(new LineSegment { Point = Polar(cx, cy, r, a0Deg) });
        fig.Segments.Add(new ArcSegment
        {
            Point = Polar(cx, cy, r, a1Deg),
            Size = new Size(r, r),
            IsLargeArc = Math.Abs(a1Deg - a0Deg) >= 180,
            SweepDirection = SweepDirection.Clockwise
        });

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        return geo;
    }

    private static Point Polar(double cx, double cy, double r, double deg)
    {
        var rad = deg * Math.PI / 180;
        return new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
    }

    // ==================== 抽签 + 旋转 ====================

    private void RollSpin_Click(object sender, RoutedEventArgs e)
    {
        if (_rollSpinning) return;

        if (_rollNames.Count == 0)
        {
            _ = RollRosterDialogAsync();     // 没名单就直接把导入摆到面前，别让人猜
            return;
        }

        // 候选池 = 本轮还没点过的
        var pool = new List<int>();
        for (var i = 0; i < _rollNames.Count; i++)
            if (!_rollDrawn.Contains(_rollNames[i])) pool.Add(i);

        if (pool.Count == 0)
        {
            RollStatusText.Text = "本轮已抽完，点「重置」再开一轮";
            return;
        }

        // 先抽后转：结果在这一行就定死了，后面的动画只是把它演出来
        var idx = pool[RandomNumberGenerator.GetInt32(pool.Count)];
        _rollPickedIndex = idx;

        ResetWheelLabels();     // 上一轮扶正过的字要重新跟盘走

        // 至少转五圈，不然「点一下就停」缺少仪式感，也看不出盘在动
        var turns = 5 + RandomNumberGenerator.GetInt32(2);
        var target = ComputeSpinTarget(_rollAngle, idx, _rollNames.Count, turns);

        _rollSpinning = true;
        SyncRollUi();

        var anim = new DoubleAnimation
        {
            From = _rollAngle,
            To = target,
            Duration = new Duration(TimeSpan.FromMilliseconds(4200)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, RollSpin);
        Storyboard.SetTargetProperty(anim, "Angle");

        StopRollSpin();
        _rollStory = new Storyboard();
        _rollStory.Children.Add(anim);
        _rollStory.Completed += (_, _) => RollSettle(target);
        _rollStory.Begin();
    }

    private void StopRollSpin()
    {
        try { _rollStory?.Stop(); } catch { }
        _rollStory = null;

        // 中途停下（重置 / 关面板 / 换班）时盘面停在动画当前角度，而 _rollAngle 还是
        // 上一次停稳的值。不同步的话，下一次转动是从旧角度「跳」到新起点。
        _rollAngle = ((RollSpin.Angle % 360) + 360) % 360;
        RollSpin.Angle = _rollAngle;
    }

    /// <summary>
    /// 算出「让第 idx 片正中停在指针下」需要的目标角度。
    ///
    /// 坐标约定：0° 在 3 点方向、顺时针为正（和 RotateTransform / XAML 弧线一致），
    /// 指针固定在 12 点 = -90°。第 idx 片的中心角是 <c>-90 + (idx+0.5)*seg</c>，
    /// 要把它转到 -90°，盘面就得补偿 <c>-(idx+0.5)*seg</c>。
    ///
    /// 抽成纯函数是为了 <c>--roll-probe</c> 能直接验算法本身，
    /// 而不是在自检里抄一份公式自欺（本项目在粗细档位那件事上吃过这个亏）。
    /// </summary>
    internal static double ComputeSpinTarget(double currentAngle, int idx, int count, int turns)
    {
        if (count <= 0) return currentAngle;

        var seg = 360.0 / count;
        var want = -(idx + 0.5) * seg;

        // 差值归一到 [0,360)：动画只能越转越大，倒着转会看起来像被弹回去
        var delta = (want - currentAngle) % 360;
        if (delta < 0) delta += 360;

        return currentAngle + 360.0 * turns + delta;
    }

    /// <summary>盘停稳：定格角度 → 结算结果 → 弹一下 → 播报。</summary>
    private void RollSettle(double target)
    {
        _rollStory = null;
        _rollSpinning = false;

        // 归一化，免得连点几十次以后 Angle 变成几万度（精度和可读性都不好）
        _rollAngle = ((target % 360) + 360) % 360;
        RollSpin.Angle = _rollAngle;

        if (_rollPickedIndex < 0 || _rollPickedIndex >= _rollNames.Count)
        {
            SyncRollUi();
            return;
        }

        var name = _rollNames[_rollPickedIndex];
        _rollDrawn.Add(name);
        _rollLastPicked = name;

        HighlightWinnerLabel(_rollPickedIndex);
        SyncRollUi();
        PopCenterButton();

        InkProbe.Log($"ROLL pick idx={_rollPickedIndex} name={name} angle={_rollAngle:F1} round={_rollDrawn.Count}/{_rollNames.Count}");

        if (_rollVoice) _ = SpeechService.SpeakAsync(SpeechTextFor(name));
    }

    private void PopCenterButton()
    {
        if (_rollPopScale is null) return;

        var sb = new Storyboard();
        foreach (var prop in new[] { "ScaleX", "ScaleY" })
        {
            var a = new DoubleAnimation
            {
                From = 0.88,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(240)),
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 }
            };
            Storyboard.SetTarget(a, _rollPopScale);
            Storyboard.SetTargetProperty(a, prop);
            sb.Children.Add(a);
        }
        sb.Begin();
    }

    /// <summary>念什么。名单里已经带「同学」就不重复加。</summary>
    private static string SpeechTextFor(string name) =>
        name.Contains("同学", StringComparison.Ordinal) ? name : $"{name} 同学";

    // ==================== 底部按钮 ====================

    private void RollReplay_Click(object sender, RoutedEventArgs e)
    {
        if (_rollLastPicked is not { } name) return;

        if (!SpeechService.IsAvailable)
        {
            RollStatusText.Text = "这台机器没有中文语音，无法播报";
            return;
        }
        _ = SpeechService.SpeakAsync(SpeechTextFor(name));
    }

    private void RollReset_Click(object sender, RoutedEventArgs e)
    {
        StopRollSpin();
        _rollSpinning = false;
        _rollDrawn.Clear();
        _rollPickedIndex = -1;
        _rollLastPicked = null;
        SpeechService.Stop();
        SyncRollUi();
    }

    private void RollVoice_Click(object sender, RoutedEventArgs e)
    {
        _rollVoice = !_rollVoice;
        if (!_rollVoice) SpeechService.Stop();
        SyncRollVoiceUi();
    }

    private void SyncRollVoiceUi()
    {
        if (RollVoiceIcon is null) return;

        RollVoiceIcon.Foreground = _rollVoice ? Res("IconNormal") : Res("IconMuted");
        RollVoiceIcon.Opacity = _rollVoice ? 1 : 0.55;

        ToolTipService.SetToolTip(RollVoiceButton,
            _rollVoice
                ? (SpeechService.IsAvailable
                    ? $"语音播报：开（{SpeechService.VoiceLabel}）"
                    : "开着，但这台机器没有中文语音，播报会静默")
                : "语音播报：关");
    }

    // ==================== 全屏（投屏用，不是新窗口）====================

    private void RollFull_Click(object sender, RoutedEventArgs e)
    {
        _rollFullscreen = !_rollFullscreen;
        ApplyRollLayout();
    }

    private void ApplyRollLayout()
    {
        if (_rollFullscreen)
        {
            RollPanel.Width = double.NaN;
            RollPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            RollPanel.VerticalAlignment = VerticalAlignment.Stretch;
            RollPanel.Margin = new Thickness(0);
            RollOffset.X = 0;
            RollOffset.Y = 0;

            // 转盘行吃掉剩下的空间，盘按短边缩放 —— 竖屏/宽屏都不会溢出
            // （行号 2 = 转盘：0 标题栏 / 1 结果名 / 2 盘 / 3 开始按钮 / 4 状态 / 5 底部三键）
            RollPanelCard.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
            RollWheelHost.VerticalAlignment = VerticalAlignment.Center;

            var w = Math.Max(240, Viewport.ActualWidth);
            var h = Math.Max(240, Viewport.ActualHeight);

            // 高度扣掉标题栏 + 结果名 + 状态行 + 开始按钮 + 三个按钮 + 内边距，
            // 剩下的才是盘能用的大小。全屏时这些都放大了，扣得比小窗多一点（265 vs 240）。
            var d = Math.Clamp(Math.Min(w * 0.82, h - 265), 260, 780);
            SetWheelSize(d);
            ApplyFooterScale(true);
            RollPanelCard.Padding = new Thickness(12, 8, 12, 12);

            RollFullIcon.Glyph = "\uF166";
            RollFullText.Text = "退出";
        }
        else
        {
            RollPanel.Width = 360;
            RollPanel.HorizontalAlignment = HorizontalAlignment.Right;
            RollPanel.VerticalAlignment = VerticalAlignment.Bottom;
            RollPanel.Margin = new Thickness(0, 0, 16, 16);

            RollPanelCard.RowDefinitions[2].Height = GridLength.Auto;
            RollWheelHost.VerticalAlignment = VerticalAlignment.Center;
            SetWheelSize(300);
            ApplyFooterScale(false);
            RollPanelCard.Padding = new Thickness(14, 10, 14, 14);

            RollFullIcon.Glyph = "\uF160";
            RollFullText.Text = "放大";
        }

        // 全屏/小窗的结果名字号不一样，切回来要按新尺寸重排这一行
        RollResultHost.Height = _rollFullscreen ? 96 : 46;
        if (_rollPickedIndex >= 0 && _rollLastPicked is { } picked) SetRollResult(picked, big: true);
        else SetRollResult(RollResultName.Text, big: false);

        RebuildWheel();

        // 面板在 popup 里时，全屏 ⇄ 小窗要立刻改 popup 窗口的尺寸与位置
        SyncOverlayPopup(RollPanel);
    }

    /// <summary>转盘直径变了：Canvas、外圈、指针、开始按钮要一起改，全按比例缩放。</summary>
    private void SetWheelSize(double d)
    {
        RollWheelHost.Width = d;
        RollWheelHost.Height = d;
        RollWheel.Width = d;
        RollWheel.Height = d;
        RollWheelRing.Width = d;
        RollWheelRing.Height = d;

        // 指针从盘心伸向 12 点，长度取半径的 66%：扇区文字内端在半径 ~38% 处，
        // 所以还能再长一截而不压字，针越长「指哪一片」越明确
        var len = Math.Clamp(d * 0.33, 60, 260);
        RollPointer.Width = Math.Clamp(len * 0.16, 8, 40);
        RollPointer.Height = len;
        // 垂直居中会占 [-len/2, +len/2]，再上移半个长度 => 底端正好落在圆心
        RollPointer.Margin = new Thickness(0, -len / 2, 0, 0);

        // 轴心底座与针脚同比缩放：46 / 14 是盘径 300 时的观感基准
        RollPivot.Width = d * 0.153;
        RollPivot.Height = d * 0.153;
        RollPivotDot.Width = d * 0.047;
        RollPivotDot.Height = d * 0.047;

        // 开始按钮：胶囊形，宽度交给内容自适应，只按盘径定高度
        var btnH = Math.Clamp(d * 0.127, 34, 66);
        RollSpinButton.Height = btnH;
        RollSpinButton.Width = double.NaN;
        RollSpinButton.Padding = new Thickness(btnH * 0.9, 0, btnH * 0.9, 0);
        RollSpinButton.CornerRadius = new CornerRadius(btnH / 2);
        RollCenterText.FontSize = Math.Clamp(btnH * 0.38, 13, 26);
    }

    /// <summary>
    /// 底部三键与状态行的尺寸。全屏是投屏用的，老师站在讲台，
    /// 11.5px 的字和 34px 的按钮在投影上等于不存在。
    /// </summary>
    private void ApplyFooterScale(bool big)
    {
        var h = big ? 44 : 34;
        var fs = big ? 15 : 11.5;
        var icon = big ? 15 : 12;

        RollReplayButton.Height = h;
        RollResetButton.Height = h;
        RollFullButton.Height = h;

        RollReplayText.FontSize = fs;
        RollResetText.FontSize = fs;
        RollFullText.FontSize = fs;

        RollReplayIcon.FontSize = icon;
        RollResetIcon.FontSize = icon;
        RollFullIcon.FontSize = icon;

        RollStatusText.FontSize = big ? 18 : 11.5;
    }

    // ==================== 拖动 ====================

    private void RollHeader_Pressed(object sender, PointerRoutedEventArgs e)
    {
        // 全屏时铺满整个画布，拖动没有意义，还会把面板拖出边界
        if (_rollFullscreen) return;

        if (IsWithinButton(e.OriginalSource as DependencyObject)) return;
        try { RollPanel.CapturePointer(e.Pointer); } catch { }
        _rollDragging = true;
        _rollDragPointer = e.Pointer.PointerId;
        var p = e.GetCurrentPoint(RollPanel).Position;
        _rollDragX = p.X;
        _rollDragY = p.Y;
    }

    private void RollPanel_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (!_rollDragging || e.Pointer.PointerId != _rollDragPointer) return;
        var p = e.GetCurrentPoint(RollPanel).Position;
        RollOffset.X += p.X - _rollDragX;
        RollOffset.Y += p.Y - _rollDragY;
        SyncOverlayPopup(RollPanel);   // 面板在 Popup 里，拖动 = 挪弹窗位置
    }

    private void RollPanel_Released(object sender, PointerRoutedEventArgs e)
    {
        if (!_rollDragging || e.Pointer.PointerId != _rollDragPointer) return;
        _rollDragging = false;
        try { RollPanel.ReleasePointerCapture(e.Pointer); } catch { }
    }

    // ==================== 班级菜单 ====================

    private void RollClass_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();

        foreach (var cls in RosterStore.Classes)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = $"{cls.Name}（{cls.Students.Count} 人）",
                IsChecked = cls.Id == (RosterStore.Active?.Id ?? ""),
                MinHeight = 38
            };
            var id = cls.Id;
            item.Click += (_, _) =>
            {
                RosterStore.SetActive(id);
                ReloadRollNames(resetRound: true);
                SyncRollVoiceUi();
            };
            flyout.Items.Add(item);
        }

        if (RosterStore.Classes.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());

        var manage = new MenuFlyoutItem { Text = "名单管理…", MinHeight = 38 };
        manage.Click += async (_, _) => await RollRosterDialogAsync();
        flyout.Items.Add(manage);

        // 删班只能放在菜单里：对话框还开着时不许再弹确认框（WinUI 同时只允许一个 ContentDialog）
        if (RosterStore.Active is { } active)
        {
            var del = new MenuFlyoutItem
            {
                Text = $"删除「{active.Name}」…",
                MinHeight = 38,
                Foreground = Res("DangerText")
            };
            del.Click += async (_, _) => await DeleteClassAsync(active);
            flyout.Items.Add(del);
        }

        ShowEditorFlyout(flyout, RollClassButton);
    }

    private async Task DeleteClassAsync(RosterStore.ClassRoster cls)
    {
        var confirm = new FocusDialog
        {
            Title = "删除班级",
            Content = $"确定删除「{cls.Name}」吗？这个班的 {cls.Students.Count} 个名字会一起删掉，撤不回来。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(confirm);
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        RosterStore.RemoveClass(cls.Id);
        ReloadRollNames(resetRound: true);
        SyncRollVoiceUi();
    }

    // ==================== 名单管理对话框 ====================

    private async void RollRoster_Click(object sender, RoutedEventArgs e) => await RollRosterDialogAsync();

    /// <summary>
    /// 名单管理：选班 / 改名 / 编辑名单 / 从文件导入 / 新建班。
    /// 不用浮层内的输入框 —— 多行粘贴在浮层里会跟画布抢焦点，
    /// 而且 TextBox 一多，这个面板就不再是「一眼能看完」的东西了。
    /// </summary>
    private async Task RollRosterDialogAsync()
    {
        const string NewTag = "\u0000new";

        var classBox = new ComboBox
        {
            Header = "班级",
            Width = 420,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var nameBox = new TextBox
        {
            Header = "班级名称",
            PlaceholderText = "例如 高一(3)班",
            Width = 420
        };

        var listBox = new TextBox
        {
            Header = "学生名单",
            PlaceholderText = "每行一个名字，也可以从 Excel 复制一整列直接粘进来。\n带序号的（1. 张三 / 2、李四）会自动去掉序号。",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 180,
            FontSize = 13,
            Width = 420
        };

        var hint = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        var importBtn = new Button
        {
            Content = "从文件导入",
            FontSize = 12,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = Res("HoverBg"),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var hintRow = new Grid { Width = 420, ColumnSpacing = 8 };
        hintRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hintRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(importBtn, 1);
        hintRow.Children.Add(hint);
        hintRow.Children.Add(importBtn);

        var panel = new StackPanel { Width = 420, Spacing = 10 };
        panel.Children.Add(classBox);
        panel.Children.Add(nameBox);
        panel.Children.Add(listBox);
        panel.Children.Add(hintRow);

        var curId = NewTag;
        var suppress = false;

        void UpdateHint()
        {
            if (string.IsNullOrWhiteSpace(listBox.Text))
            {
                hint.Text = "名单还是空的";
                return;
            }

            var n = RosterStore.ParseNames(listBox.Text).Count;
            hint.Text = $"已识别 {n} 人 · 重复的自动合并";
        }

        void LoadCurrent()
        {
            curId = (classBox.SelectedItem as ComboBoxItem)?.Tag as string ?? NewTag;

            if (curId == NewTag)
            {
                nameBox.Text = "";
                listBox.Text = "";
            }
            else
            {
                var c = RosterStore.Classes.FirstOrDefault(x => x.Id == curId);
                nameBox.Text = c?.Name ?? "";
                listBox.Text = c is null ? "" : string.Join("\n", c.Students);
            }

            UpdateHint();
        }

        void RebuildItems(string? selectId)
        {
            suppress = true;
            classBox.Items.Clear();
            foreach (var c in RosterStore.Classes)
                classBox.Items.Add(new ComboBoxItem { Content = c.Name, Tag = c.Id });
            classBox.Items.Add(new ComboBoxItem { Content = "＋ 新建班级", Tag = NewTag });

            var idx = 0;
            if (selectId is not null)
            {
                for (var i = 0; i < classBox.Items.Count; i++)
                {
                    if ((string)((ComboBoxItem)classBox.Items[i]).Tag == selectId) { idx = i; break; }
                }
            }
            classBox.SelectedIndex = idx;
            suppress = false;
        }

        classBox.SelectionChanged += (_, _) => { if (!suppress) LoadCurrent(); };
        listBox.TextChanged += (_, _) => UpdateHint();

        importBtn.Click += async (_, _) =>
        {
            var text = await PickRosterFileAsync();
            if (string.IsNullOrWhiteSpace(text)) return;

            var cur = listBox.Text?.TrimEnd() ?? "";
            listBox.Text = cur.Length == 0 ? text : cur + "\n" + text;
        };

        RebuildItems(RosterStore.Active?.Id ?? RosterStore.Classes.FirstOrDefault()?.Id);
        LoadCurrent();

        var dialog = new FocusDialog
        {
            Title = "点名名单",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var cname = (nameBox.Text ?? "").Trim();
            var names = RosterStore.ParseNames(listBox.Text);

            if (cname.Length == 0)
            {
                args.Cancel = true;
                hint.Text = "先给班级起个名字";
                return;
            }

            if (names.Count == 0)
            {
                args.Cancel = true;
                hint.Text = "名单是空的 —— 粘几个人进来，或者点「从文件导入」";
                return;
            }

            // 一个班 200 人已经是天花板；再多转盘也没意义（扇区细到看不见）
            if (names.Count > 200)
            {
                args.Cancel = true;
                hint.Text = $"一次最多 200 人（识别到 {names.Count} 个），建议分班";
                return;
            }

            if (curId == NewTag)
            {
                RosterStore.AddClass(cname, names);
            }
            else
            {
                var c = RosterStore.Classes.FirstOrDefault(x => x.Id == curId);
                if (c is not null && c.Name != cname) RosterStore.RenameClass(curId, cname);
                RosterStore.SetStudents(curId, names);
                RosterStore.SetActive(curId);
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        ReloadRollNames(resetRound: true);
        SyncRollVoiceUi();
    }

    // ==================== 从文件导入 ====================

    /// <summary>
    /// 选一个 txt / csv 读成文本，交给 <see cref="RosterStore.ParseNames"/>。
    ///
    /// 两个坑：
    ///  · 编码。Excel 在国内「另存为 CSV」基本是 GBK，直接按 UTF-8 读会全是乱码。
    ///    这里先严格按 UTF-8 解，抛异常再退 GB18030。
    ///  · CSV 是多列表格（姓名,性别,学号），不处理的话性别学号都会被当成学生。
    ///    所以 csv 只取每行的第一列。
    /// </summary>
    private async Task<string?> PickRosterFileAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".txt");
        picker.FileTypeFilter.Add(".csv");

        // WinUI 3（非 UWP 宿主）的 FileOpenPicker 必须自己绑定窗口句柄
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

        var file = await picker.PickSingleFileAsync();
        if (file is null) return null;

        try
        {
            var bytes = await File.ReadAllBytesAsync(file.Path);

            string raw;
            try
            {
                raw = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetString(bytes)
                    .TrimStart('\uFEFF');
            }
            catch
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                raw = Encoding.GetEncoding("GB18030").GetString(bytes);
            }

            if (!file.FileType.Equals(".csv", StringComparison.OrdinalIgnoreCase)) return raw;

            // 只取第一列：CSV 的第一列才是姓名，后面是性别/学号/电话
            var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var firstCol = lines.Select(line =>
            {
                var cut = line.IndexOfAny([',', '\t', '，']);
                return cut > 0 ? line[..cut] : line;
            });
            return string.Join("\n", firstCol);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("读不了这个文件", ex.Message);
            return null;
        }
    }

    // ==================== 自检（--roll-probe）====================

    /// <summary>
    /// 点名逻辑自检。覆盖「不需要人眼看」的部分：
    /// 名单解析、目标角度是否真把该片送到指针下、扇区几何在 2~50 人时是否成立、
    /// 一轮不重复是否收敛。语音只能靠人耳，这里只打印音色。
    /// </summary>
    internal void RollProbeForTest()
    {
        var fails = 0;

        void Check(string label, bool ok, string detail = "")
        {
            if (!ok) fails++;
            InkProbe.Log($"ROLL-PROBE {(ok ? "OK  " : "FAIL")} {label}{(detail.Length > 0 ? "  [" + detail + "]" : "")}");
        }

        // ---- 1. 名单解析 ----
        var a = RosterStore.ParseNames("张三\n李四\n王五");
        Check("parse 换行", a.Count == 3 && a[0] == "张三" && a[2] == "王五", string.Join("|", a));

        var b = RosterStore.ParseNames("1. 张三\n2、李四\n3)王五\n4．赵六");
        Check("parse 去序倒", b.Count == 4 && b[0] == "张三" && b[3] == "赵六", string.Join("|", b));

        var c = RosterStore.ParseNames("张三,李四、王五；赵六");
        Check("parse 混合分隔", c.Count == 4, string.Join("|", c));

        var d = RosterStore.ParseNames("张三 李四 王五");
        Check("parse 空格单行", d.Count == 3, string.Join("|", d));

        var e = RosterStore.ParseNames("张三\n张三\n\n  \n李四");
        Check("parse 去重去空", e.Count == 2, string.Join("|", e));

        Check("parse 空串", RosterStore.ParseNames("").Count == 0);
        Check("parse null", RosterStore.ParseNames(null).Count == 0);

        var f = RosterStore.ParseNames("\"张三\"\n（李四）\n·王五");
        Check("parse 去包装", f.Count == 3 && f[0] == "张三" && f[1] == "李四", string.Join("|", f));

        // ---- 2. 目标角度：转完以后该片正中必须落在指针（-90°）上 ----
        foreach (var (n, idx) in new[] { (2, 0), (3, 2), (8, 7), (42, 21), (42, 41), (50, 0) })
        {
            // 从非零起点开始，模拟连点几次之后盘面已经有角度
            var target = ComputeSpinTarget(123.4, idx, n, 5);
            var seg = 360.0 / n;
            var landed = ((((target % 360) + (idx + 0.5) * seg) % 360) + 360) % 360;
            var err = Math.Min(landed, 360 - landed);
            Check($"角度落点 n={n} idx={idx}", err < 0.001, $"err={err:F6} turns_ok={target - 123.4 >= 1800}");
        }

        // ---- 3. 扇区几何：2~50 人逐片构造，不能抛，且不能超出外接框 ----
        var geoOk = true;
        var geoDetail = "";
        for (var n = 2; n <= 50 && geoOk; n++)
        {
            var seg = 360.0 / n;
            for (var i = 0; i < n; i++)
            {
                try
                {
                    var g = SectorGeometry(100, 100, 99, -90 + i * seg, -90 + (i + 1) * seg);
                    var bd = g.Bounds;
                    if (bd.Left < 0.5 || bd.Top < 0.5 || bd.Right > 199.5 || bd.Bottom > 199.5)
                    {
                        geoOk = false;
                        geoDetail = $"n={n} i={i} L={bd.Left:F2} T={bd.Top:F2} R={bd.Right:F2} B={bd.Bottom:F2}";
                        break;
                    }
                }
                catch (Exception ex)
                {
                    geoOk = false;
                    geoDetail = $"n={n} i={i} {ex.GetType().Name}: {ex.Message}";
                    break;
                }
            }
        }
        Check("扇区几何 2~50", geoOk, geoDetail);

        // ---- 4. 一轮不重复：抽满人数次就必然抽空 ----
        foreach (var total in new[] { 1, 5, 42 })
        {
            var names = Enumerable.Range(0, total).Select(i => $"S{i}").ToList();
            var drawn = new HashSet<string>(StringComparer.Ordinal);
            var picks = 0;

            for (var guard = 0; guard < total + 10; guard++)
            {
                var pool = names.Where(x => !drawn.Contains(x)).ToList();
                if (pool.Count == 0) break;
                drawn.Add(pool[RandomNumberGenerator.GetInt32(pool.Count)]);
                picks++;
            }

            Check($"不重复 {total} 人", picks == total && drawn.Count == total, $"picks={picks}");
        }

        // ---- 5. 扇区标签：人数再多也必须画字，且行高不能溢出扇区 ----
        // 0.5.0 的 bug 就是这里没有下限约束 —— 17 人以上直接 return，24 人的班一片空白。
        foreach (var n in new[] { 2, 8, 12, 16, 24, 30, 42, 55, 70 })
        {
            var seg = 360.0 / n;
            var worst = double.MaxValue;
            var overflow = 0.0;
            var rotBad = "";

            for (var i = 0; i < n; i++)
            {
                var midDeg = -90 + (i + 0.5) * seg;
                var m = ComputeSectorLabel(250, seg, midDeg, 3);
                worst = Math.Min(worst, m.Font);

                // 行高（Font*1.25）必须装得进最窄处
                overflow = Math.Max(overflow, m.Font * 1.25 - m.ThicknessInner);

                if (m.Rot < -90.001 || m.Rot > 90.001) rotBad = $"i={i} rot={m.Rot:F1}";
            }

            Check($"标签 n={n} 有字号", worst >= 8.5, $"minFont={worst:F2}");
            Check($"标签 n={n} 不溢出", overflow <= 0.001, $"overflow={overflow:F3}");
            Check($"标签 n={n} 不倒读", rotBad.Length == 0, rotBad);
        }

        // ---- 6. 语音（只报状态，不能断言：有没有声音得人耳听）----
        SpeechService.Init();
        Check("语音状态（信息项）", true,
            SpeechService.IsAvailable
                ? $"{SpeechService.VoiceLabel} / 可用中文音色 {SpeechService.ChineseVoices.Count} 个"
                : "无中文音色，播报将静默");

        InkProbe.Log($"ROLL-PROBE DONE fails={fails}");
    }

    // ==================== 截图自检（--roll-shot）====================

    /// <summary>
    /// 把点名面板渲染成 PNG，用于人眼验收视觉（转盘、扇区文字、按钮比例）。
    ///
    /// 用 RenderTargetBitmap 而不是抓屏：浮层是纯 XAML，不依赖合成层的墨迹，
    /// 应用内直接渲染更稳（PrintWindow 对 WinUI 3 基本是黑屏）。
    /// **必须**跑在 FOCUSNOTE_LIBRARY 临时库上 —— 它会新建一本自检笔记并写一份名单。
    /// </summary>
    internal async Task RollShotForTestAsync(string path, bool full, int count, bool fullscreen, bool big = false)
    {
        try
        {
            if (!await PrepareRollProbeAsync(count, big)) return;

            InkProbe.Log("ROLL-SHOT step prepared");

            if (fullscreen)
            {
                _rollFullscreen = true;
                ApplyRollLayout();
                InkProbe.Log("ROLL-SHOT step layout done");
                await Task.Delay(500);
                InkProbe.Log("ROLL-SHOT step delay done");
            }

            var target = full || fullscreen ? (FrameworkElement)Root : RollPanel;
            InkProbe.Log($"ROLL-SHOT step render begin {target.GetType().Name} {target.ActualWidth}x{target.ActualHeight}");
            InkProbe.Log($"ROLL-SHOT metrics wheel={RollWheel.Width:F0} center={RollSpinButton.Width:F0} " +
                         $"ptr={RollPointer.Width:F0} footerH={RollReplayButton.Height:F0}/{RollReplayButton.ActualHeight:F0} " +
                         $"footerFs={RollReplayText.FontSize:F1} statusFs={RollStatusText.FontSize:F1} " +
                         $"labels={_rollLabels.Count}");
            await SavePngAsync(target, path);
            InkProbe.Log("ROLL-SHOT step render done");
        }
        catch (Exception ex)
        {
            InkProbe.Log("ROLL-SHOT failed " + ex);
        }
    }

    /// <summary>自检：打开面板后保持原样，等外部脚本用真实鼠标点（验浮层命中守卫）。</summary>
    internal async Task RollLiveForTestAsync()
    {
        if (!await PrepareRollProbeAsync(24)) return;
        _rollVoice = false;
        InkProbe.Log("ROLL-LIVE ready 面板已打开，等外部点击");
    }

    /// <summary>自检：把「点名名单」对话框渲染成 PNG。</summary>
    internal async Task RollRosterShotForTestAsync(string path)
    {
        try
        {
            if (!await PrepareRollProbeAsync(24)) return;

            // 不 await：这个方法要等对话框关闭才返回，await 了就没机会截图
            _ = RollRosterDialogAsync();
            await Task.Delay(1400);

            // 0.9.31：弹窗换成 FocusDialog 之后，要截的是**卡片那一层**，
            // 不是遮罩（遮罩是全屏深色，截出来一张灰纸）。直接问最上面那个弹窗要卡片。
            var target = FocusDialog.Top?.Card;

            if (target is null)
            {
                InkProbe.Log("ROLL-ROSTER-SHOT fail 没有找到对话框那一层");
                return;
            }

            await SavePngAsync(target, path);
            InkProbe.Log($"ROLL-ROSTER-SHOT ok {path} {target.GetType().Name} {target.ActualWidth:F0}x{target.ActualHeight:F0}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("ROLL-ROSTER-SHOT failed " + ex);
        }
    }

    /// <summary>
    /// 自检：真点一次「开始」，等动画跑完，核对**停下以后指针底下那一片**
    /// 和**抽中的那个学生**是不是同一个。
    ///
    /// 这条链路最容易出问题（Storyboard 没跑、Completed 不触发、角度算错一位），
    /// 而且是纯逻辑，不靠人眼就能验 —— 所以单独做一个入口。
    /// </summary>
    internal async Task RollSpinProbeForTestAsync(string pngPath)
    {
        try
        {
            if (!await PrepareRollProbeAsync(24)) return;

            _rollVoice = false;                       // 自检不发声，别在机房里突然念名字
            RollSpin_Click(this, new RoutedEventArgs());
            await Task.Delay(5200);                   // 动画 4.2 秒 + 余量

            var idx = _rollPickedIndex;
            var seg = 360.0 / Math.Max(1, _rollNames.Count);
            var landed = ((((_rollAngle + (idx + 0.5) * seg) % 360) + 360) % 360);
            var err = Math.Min(landed, 360 - landed);

            var ok = !_rollSpinning && idx >= 0 && idx < _rollNames.Count && err < 0.01 && _rollDrawn.Count == 1;
            InkProbe.Log($"ROLL-SPIN {(ok ? "OK  " : "FAIL")} idx={idx} name={_rollLastPicked} " +
                         $"angle={_rollAngle:F2} err={err:F6} spinning={_rollSpinning} drawn={_rollDrawn.Count}");

            await SavePngAsync(RollPanel, pngPath);
        }
        catch (Exception ex)
        {
            InkProbe.Log("ROLL-SPIN failed " + ex);
        }
    }

    /// <summary>截图自检的公共准备：临时库 → 打开/新建一本笔记 → 备好名单 → 打开面板。</summary>
    private async Task<bool> PrepareRollProbeAsync(int count, bool big = false)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
        {
            InkProbe.Log("ROLL-PROBE refuse 必须设 FOCUSNOTE_LIBRARY，别往真库里建自检笔记");
            return false;
        }

        var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed && !n.IsPdf)
                    ?? NoteLibrary.Current.CreateNote(null, "点名自检", PaperKind.Grid);

        await OpenEntryAsync(entry);
        await Task.Delay(1500);

        // 投屏验收：窗口撑到接近投影分辨率再截。
        // 必须放在**打开笔记之后** —— 首页时 Viewport 是隐藏的，ActualWidth 为 0，
        // 盘会被 clamp 到最小 260，量出来的字号毫无意义。
        if (big)
        {
            try
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32(1680, 1000));
                await Task.Delay(900);
                InkProbe.Log($"ROLL-SHOT resized viewport={Viewport.ActualWidth:F0}x{Viewport.ActualHeight:F0}");
            }
            catch (Exception ex) { InkProbe.Log("ROLL-SHOT resize fail " + ex.Message); }
        }

        if (RosterStore.Classes.Count == 0)
        {
            var names = new List<string>();
            if (count >= 17)
            {
                // 大班：姓名要凑得不重样，才能看出扇区里的字有没有被截断
                string[] xing = ["李", "王", "陈", "赵", "周", "吴", "郑", "孙", "冯", "蒋", "沈", "韩", "杨", "朱", "秦", "许", "何", "吕"];
                string[] ming = ["思远", "梦琪", "嘉禾", "子轩", "雨桐", "梓涵", "一鸣", "诗涵", "亦寒", "沐辰", "书瑶", "子墨"];
                for (var i = 0; i < count; i++)
                    names.Add(xing[i % xing.Length] + ming[(i / xing.Length) % ming.Length]);
                RosterStore.AddClass($"高二({count})班", names);
            }
            else
            {
                string[] pool =
                [
                    "李思远", "王梦琪", "陈嘉禾", "赵子轩", "周雨桐", "吴梓涵",
                    "郑一鸣", "孙诗涵", "冯亦寒", "蒋沐辰", "沈书瑶", "韩子墨",
                    "杨清和", "朱语彤", "秦柏舟", "许知微", "何明远", "吕书宁"
                ];
                RosterStore.AddClass("高一(3)班", [.. pool.Take(count)]);
            }
        }

        ShowRoll();
        await Task.Delay(800);
        return true;
    }
}
