using System;
using System.Threading.Tasks;
using FocusNote.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 0.9.25 笔感设置：钢笔 / 书法笔的「压力灵敏度」「出墨速度」，钢笔另有「收笔笔锋」。
///
/// <para>样式照用户给的参照图：一张卡片、每行「标签 + 右侧百分比 + 一条滑条」，
/// 顶上一块纸面预览，拖滑条立刻看到笔迹变化。确定后由 MainWindow 落盘并重建笔迹。</para>
///
/// <para>⚠️ 这是 ContentDialog：0.9.25 之前所有编辑页弹窗都被 InkPresenter 抢笔，
/// 手写笔根本点不到滑块。现在 MainWindow 的浮层侦测会在对话框打开期间摘掉纸面笔输入，
/// 笔退化成普通指针，这里的滑条 / 复选框 / 按钮才收得到。</para>
/// </summary>
internal sealed class PenSettingsDialog
{
    /// <summary>一支笔的参数。压力 / 出墨 / 笔锋大小都是 0~100；LiveInk = 自绘引擎开关。</summary>
    internal sealed record Tuning(int Pressure, int Flow, bool Taper, int TaperStrength,
        bool LiveInk);

    // 0.9.32 修订：编辑页工具栏弹窗整体调小，面板从 380 收到 268
    private const double BodyW = 268;
    private const double PreviewH = 60;

    /// <summary>自检截图用：最近一次打开的面板正文。</summary>
    internal static FrameworkElement? LastBody { get; private set; }

    private readonly bool _isPen;
    private readonly SolidColorBrush _inkBrush;

    private Slider _pressure = null!, _flow = null!, _taperStrength = null!;
    private TextBlock _pressureText = null!, _flowText = null!, _taperStrengthText = null!;
    private CheckBox _taper = null!, _liveInk = null!;
    private Canvas _preview = null!;

    // 0.9.33：没有确定按钮了，控件一变就通知主窗口写盘（拖动时节流，关窗时补齐）
    private Action<Tuning>? _onChanged;
    private ChangeThrottle? _throttle;

    private PenSettingsDialog(bool isPen, Color ink)
    {
        _isPen = isPen;
        _inkBrush = new SolidColorBrush(ink);
    }

    /// <summary>
    /// 0.9.33：弹窗里不再有确定 / 取消按钮。控件值一变就回调 <paramref name="onChanged"/>，
    /// 由主窗口实时写盘并刷新笔迹；点弹窗外或按 Esc 收起。
    /// </summary>
    internal static async Task ShowAsync(XamlRoot root, string title, Tuning current,
        Color ink, bool isPen, double windowHeight, Action<Tuning> onChanged)
    {
        var page = new PenSettingsDialog(isPen, ink);
        var body = page.BuildUi(current);
        LastBody = body;

        // 先建完界面、刷完初始值，再挂回调 —— 免得「回填当前设置」被当成一次用户改动
        page._onChanged = onChanged;
        page._throttle = new ChangeThrottle(page.Notify);

        // ContentDialog 自己不滚动：内容比窗口高就整段裁掉。和设置页 / 调色盘同一套写法。
        var scroller = new ScrollViewer
        {
            Content = body,
            Width = BodyW + 8,
            MaxHeight = Math.Clamp(windowHeight - 180, 200, 420),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };

        var dialog = new FocusDialog
        {
            Title = title,
            Content = scroller,
            QuickPanel = true,   // 0.9.33：不画 ✓✕，改动实时保存
            XamlRoot = root
        };

        dialog.Resources["ContentDialogMaxWidth"] = BodyW + 32.0;
        dialog.Resources["ContentDialogMinWidth"] = BodyW + 32.0;

        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            // 拖到一半就点窗外收起时，把最后一次改动补写进设置文件
            page._throttle?.Flush();
            page._throttle?.Dispose();
        }
    }

    /// <summary>把当前几个控件的值打包交给主窗口（内存值 + 设置文件一起更新）。</summary>
    private void Notify()
    {
        if (_onChanged is null) return;
        _onChanged(new Tuning(
            (int)Math.Round(_pressure.Value),
            (int)Math.Round(_flow.Value),
            !_isPen || _taper.IsChecked == true,
            (int)Math.Round(_taperStrength.Value),
            _isPen && _liveInk.IsChecked == true));
    }

    // ==================== 界面 ====================

    private FrameworkElement BuildUi(Tuning current)
    {
        var body = new StackPanel { Width = BodyW, Spacing = 8 };

        // 纸面预览：拖滑条立刻能看出线条粗细怎么变
        _preview = new Canvas { Width = BodyW, Height = PreviewH };
        var paper = new Border
        {
            Width = BodyW,
            Height = PreviewH,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1),
            Child = _preview
        };
        body.Children.Add(paper);

        body.Children.Add(new TextBlock
        {
            Text = "写字过程中笔尖就带着收细的笔锋，抬笔后形状不变、不会突然变样。下面是预览效果。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("TextTertiary")
        });

        if (_isPen)
        {
            _liveInk = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = "实时笔锋（写字时就看得到）",
                    FontSize = 13,
                    Foreground = ThemeService.Brush("TextPrimary")
                },
                IsChecked = current.LiveInk
            };
            // 0.9.33：开关也要实时写盘，不能等「确定」（那个按钮已经没了）
            _liveInk.Checked += (_, _) => Refresh();
            _liveInk.Unchecked += (_, _) => Refresh();
            body.Children.Add(_liveInk);
            body.Children.Add(new TextBlock
            {
                Text = "关掉会退回 Windows 自带的书写方式（笔锋改回抬笔后才出现）。真机上若觉得不跟手，可以关掉。",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextTertiary")
            });
        }
        else
        {
            // 书法笔不走自绘引擎，但 ShowAsync 会读 _liveInk，不能是 null。
            _liveInk = new CheckBox { IsChecked = false, Visibility = Visibility.Collapsed };
        }

        _pressure = MakeSlider(current.Pressure);
        _pressureText = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        body.Children.Add(SliderRow("压力灵敏度", "0% = 粗细恒定，越大越能看出用力轻重（幅度很轻，不会忽粗忽细）",
            _pressure, _pressureText));
        _pressure.ValueChanged += (_, _) => Refresh();

        _flow = MakeSlider(current.Flow);
        _flowText = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        body.Children.Add(SliderRow("出墨速度", "出墨越慢，快写时线条越细；同时决定整笔的基础粗细",
            _flow, _flowText));
        _flow.ValueChanged += (_, _) => Refresh();

        if (_isPen)
        {
            _taper = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = "收笔带笔锋（笔画末尾略微收细）",
                    FontSize = 13,
                    Foreground = ThemeService.Brush("TextPrimary")
                },
                IsChecked = current.Taper
            };
            _taper.Checked += (_, _) => Refresh();
            _taper.Unchecked += (_, _) => Refresh();
            body.Children.Add(_taper);

            _taperStrength = MakeSlider(current.TaperStrength);
            _taperStrengthText = new TextBlock
            {
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            body.Children.Add(SliderRow("笔锋大小", "往右拖笔锋更明显；最右也只是圆润的尖，不会拖出细针",
                _taperStrength, _taperStrengthText));
            _taperStrength.ValueChanged += (_, _) => Refresh();
        }
        else
        {
            // 书法笔没有渐细笔锋这一说（扁笔尖本来就有粗细），
            // 但 _taper / _taperStrength 不能是 null：DrawPreview 与 ShowAsync 会读它们。
            _taper = new CheckBox { IsChecked = false, Visibility = Visibility.Collapsed };
            _taperStrength = MakeSlider(current.TaperStrength);
            _taperStrengthText = new TextBlock();
        }

        body.Children.Add(new TextBlock
        {
            Text = "设置只对这一支笔生效，换到另一支笔互不影响；重启软件也会记住。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("TextTertiary")
        });

        Refresh();
        return body;
    }

    private static Slider MakeSlider(int value) => new()
    {
        Minimum = 0,
        Maximum = 100,
        StepFrequency = 1,
        SmallChange = 1,
        LargeChange = 10,
        Value = Math.Clamp(value, 0, 100),
        Width = BodyW - 4,
        HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(0, 2, 0, 0)
    };

    private static FrameworkElement SliderRow(string label, string hint,
        Slider slider, TextBlock valueText)
    {
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        head.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(valueText, 1);
        head.Children.Add(valueText);

        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(head);
        row.Children.Add(slider);
        row.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("TextTertiary")
        });
        return row;
    }

    /// <summary>数值文字 + 预览笔迹一起刷新。</summary>
    private void Refresh()
    {
        if (_preview is null) return;

        _pressureText.Text = $"{_pressure.Value:0}%";
        _flowText.Text = $"{_flow.Value:0}%";
        _taperStrengthText.Text = $"{_taperStrength.Value:0}%";
        DrawPreview();

        // 预览每一帧都刷，写盘合并到停手后一次；初始化那次 _throttle 还没建，不会误写
        _throttle?.Signal();
    }

    /// <summary>
    /// 0.9.27：预览按 MainWindow.Ink.cs 的 PenSmoothPoints **同一套公式**画，
    /// 线宽再按渲染器的 `w = Size × (0.15 + 0.85 × p)` 换算。
    /// 主体固定 0.50（和写字时的湿墨等宽），收笔按「笔锋大小」绝对插值到 tipFloor。
    /// </summary>
    private void DrawPreview()
    {
        _preview.Children.Clear();

        var sens = _pressure.Value / 100.0;
        var flow = _flow.Value / 100.0;
        var taper = _isPen && _taper.IsChecked == true;
        var strength = Math.Clamp(_taperStrength.Value / 100.0, 0.0, 1.0);
        var tipFloor = 0.30 - 0.24 * strength;
        var amp = 0.01 + sens * 0.10;
        var dry = Math.Max(0.0, 0.60 - flow) / 0.60;

        const int n = 60;
        const double x0 = 10;
        var step = (BodyW - 20.0) / n;
        Windows.Foundation.Point? prev = null;

        for (var i = 0; i <= n; i++)
        {
            var t = i / (double)n;
            var x = x0 + i * step;
            // 预览区从 92 压到 60，笔迹的摆动幅度和中心线一起收，别画到框外
            var y = 30 + 10 * Math.Sin(t * Math.PI * 2.1) * (0.65 + 0.35 * t) - 5 * t;
            var cur = new Windows.Foundation.Point(x, y);

            // 平滑后的原始压感（Surface Pen 的尖峰在真实笔迹里会先被抹掉）
            var raw = 0.5 + 0.30 * Math.Sin(t * Math.PI * 1.7 + 0.4);
            var p = 0.50 + amp * (raw - 0.5) * 2.0;

            // 出墨速度：只在快写处轻微收一点
            var speed = 0.55 + 1.9 * Math.Abs(Math.Sin(t * Math.PI * 1.15));
            p -= dry * 0.06 * Math.Clamp((speed - 1.0) / 3.0, 0.0, 1.0);

            // 收笔最后 26% 连续渐细；绝对插值到 tipFloor，不会变成细针
            if (taper && t > 0.74)
            {
                var u = Math.Clamp((t - 0.74) / (0.26 * 0.82), 0.0, 1.0);
                var ease = u * u * (3.0 - 2.0 * u);
                p += (tipFloor - p) * ease;
            }

            p = Math.Clamp(p, taper ? Math.Min(0.36, tipFloor) : 0.36, 0.66);
            var w = 16.0 * (0.15 + 0.85 * p);

            if (prev is { } a)
            {
                _preview.Children.Add(new Line
                {
                    X1 = a.X, Y1 = a.Y, X2 = cur.X, Y2 = cur.Y,
                    Stroke = _inkBrush,
                    StrokeThickness = w,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
            }

            prev = cur;
        }
    }
}
