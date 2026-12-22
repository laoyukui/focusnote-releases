using System;
using System.Threading.Tasks;
using FocusNote.Services;
using FocusNote.Services.Ink;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 笔感设置：压力灵敏度 + 出墨速度。1.2.13 起钢笔走系统原生压感，抬笔不再重建，
/// 所以原来的「实时笔锋 / 收笔笔锋 / 笔锋大小」三项已撤掉。
///
/// <para>一张卡片、每行「标签 + 右侧百分比 + 一条滑条」，顶上一块纸面预览，
/// 拖滑条立刻看到笔迹变化、实时落盘。</para>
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
    private const double PreviewH = 86;

    /// <summary>自检截图用：最近一次打开的面板正文。</summary>
    internal static FrameworkElement? LastBody { get; private set; }

    private readonly bool _isPen;
    private readonly SolidColorBrush _inkBrush;

    private Slider _pressure = null!, _flow = null!;
    private TextBlock _pressureText = null!, _flowText = null!;
    // 1.2.13：笔锋三件套撤掉，但字段留着给 DrawPreview / Notify 读，避免空引用。
    private Slider _taperStrength = null!;
    private TextBlock _taperStrengthText = null!;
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
            FooterHint = "",
            StripExplanations = false,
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
        // 1.2.13：笔锋/自绘三项恒为关，回调形态不变但不再有那三个开关。
        _onChanged(new Tuning(
            (int)Math.Round(_pressure.Value),
            (int)Math.Round(_flow.Value),
            _taper.IsChecked == true,
            (int)Math.Round(_taperStrength.Value),
            _liveInk.IsChecked == true));
    }

    // ==================== 界面 ====================

    private FrameworkElement BuildUi(Tuning current)
    {
        var body = new StackPanel { Width = BodyW, Spacing = 12 };

        // 纸面预览：拖滑条立刻能看出线条粗细怎么变
        _preview = new Canvas { Width = BodyW, Height = PreviewH };
        var paper = new Border
        {
            Width = BodyW,
            Height = PreviewH,
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1),
            Child = _preview
        };
        body.Children.Add(paper);

        _pressure = MakeSlider(current.Pressure);
        _pressureText = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        body.Children.Add(SliderRow("压力灵敏度", "越大，越能看出用力的轻重；内核先平滑掉单帧压力尖峰",
            _pressure, _pressureText));
        _pressure.ValueChanged += (_, _) => Refresh();

        _flow = MakeSlider(current.Flow);
        _flowText = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        body.Children.Add(SliderRow("出墨量", "决定基础线宽；低出墨时快写只会轻轻收细，不断墨",
            _flow, _flowText));
        _flow.ValueChanged += (_, _) => Refresh();

        _taper = new CheckBox
        {
            Content = "收笔收锋",
            IsChecked = current.Taper,
            MinHeight = 32
        };
        body.Children.Add(_taper);
        _taper.Checked += (_, _) => Refresh();
        _taper.Unchecked += (_, _) => Refresh();

        _taperStrength = MakeSlider(current.TaperStrength);
        _taperStrengthText = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        body.Children.Add(SliderRow("收锋强度", "0% 最轻，100% 稍明显；温和收束，不会拉出细颈圆点",
            _taperStrength, _taperStrengthText));
        _taperStrength.ValueChanged += (_, _) => Refresh();

        _liveInk = new CheckBox
        {
            Content = "统一内核实时预览",
            IsChecked = current.LiveInk,
            MinHeight = 32
        };
        body.Children.Add(_liveInk);
        _liveInk.Checked += (_, _) => Refresh();
        _liveInk.Unchecked += (_, _) => Refresh();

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
        Foreground = new SolidColorBrush(Color.FromArgb(255, 0x5B, 0x4E, 0xD8)),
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
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(valueText, 1);
        head.Children.Add(valueText);

        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(head);
        row.Children.Add(slider);
        // 提示词全部去掉：标签 + 数值 + 滑杆已经足够自解释。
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
    /// 阶段 3：预览直接调生产内核 BuildFountain / BuildCalligraphy，
    /// 再沿中心线逐段圆角描边。这样滑条看到的收锋、变宽和纸面真实笔迹是同一套几何。
    /// </summary>
    private void DrawPreview()
    {
        _preview.Children.Clear();

        const int n = 60;
        const double x0 = 10;
        var step = (BodyW - 20.0) / n;
        var samples = new List<InkSample>(n + 1);
        for (var i = 0; i <= n; i++)
        {
            var t = i / (double)n;
            var x = x0 + i * step;
            var y = PreviewH / 2 + 13 * Math.Sin(t * Math.PI * 2.1) * (0.65 + 0.35 * t) - 5 * t;
            // 合成压力波形只作控件示意；真正写字时这里来自 Surface Pen 原始压力。
            var raw = 0.5f + 0.45f * (float)Math.Sin(t * Math.PI * 3.0 + 0.35);
            samples.Add(new InkSample(x, y, raw, i * 8.0));
        }

        var flow = _flow.Value / 100.0;
        IReadOnlyList<InkPoint2> center;
        IReadOnlyList<double> widths;

        if (_isPen)
        {
            var baseWidth = 16.0 * (1.0 + (flow - 0.60) * 0.45);
            var strength = _taper.IsChecked == true
                ? Math.Clamp(_taperStrength.Value / 100.0, 0.0, 1.0)
                : 0.0;
            var s = HandwritingKernel.BuildFountain(samples, baseWidth,
                _pressure.Value, strength, 1.0, 1.5);
            center = s.Centerline;
            widths = s.Widths;
        }
        else
        {
            var longAxis = 18.0 * (1.0 + (flow - 0.60) * 0.45);
            var amount = 0.28 * Math.Clamp(_pressure.Value / 50.0, 0.0, 2.0);
            var s = HandwritingKernel.BuildCalligraphy(samples, longAxis, 2.2,
                HandwritingKernel.CalligraphyNibAngleRadians, amount, 0.75, true);
            center = s.Centerline;
            widths = s.Widths;
        }

        for (var i = 1; i < center.Count; i++)
        {
            _preview.Children.Add(new Line
            {
                X1 = center[i - 1].X, Y1 = center[i - 1].Y,
                X2 = center[i].X, Y2 = center[i].Y,
                Stroke = _inkBrush,
                StrokeThickness = Math.Max(0.5, (widths[i - 1] + widths[i]) * 0.5),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        }
    }
}
