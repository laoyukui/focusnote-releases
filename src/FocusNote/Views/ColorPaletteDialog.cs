using System;
using System.Globalization;
using System.Threading.Tasks;
using FocusNote.Services;
using Microsoft.UI;   // Colors 在 Microsoft.UI（WinUI 3），Color 在 Windows.UI
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 0.9.24 调色盘：色相 / 饱和度 / 明度方阵 + 色相条 + Hex + 不透明度 + 常用色。
///
/// <para>
/// 顶上三个圆点是工具栏里的三个色位，点哪个就编辑哪个，所以「每个颜色都能自由调」，
/// 不用先把某个色点选中再点第二次。确定后由 MainWindow 写回色位并切换当前笔。
/// </para>
///
/// <para>
/// ⚠️ 不透明度不是真的 alpha：InkPresenter 不读 <see cref="Color.A"/>（0.9.14 激光笔
/// 那条死路），直接给半透明色写出来还是实心。这里的做法是按不透明度把颜色和白纸
/// 预先混成一个不透明色，用户看到的就是「调淡了」的笔迹，也不会出现假的透明度。
/// </para>
///
/// <para>
/// ⚠️ 方阵和色相条都是普通 Grid + 渐变矩形，自己接指针算坐标，不用 Slider 套模板：
/// WinUI 的 Slider 模板会把自绘背景盖掉，而且手写笔拖滑块容易被画布抢输入。
/// </para>
/// </summary>
internal sealed class ColorPaletteDialog
{
    // 0.9.32 修订：编辑页工具栏弹窗整体调小，方阵从 356×164 收到 244×112
    private const double PadW = 244;
    private const double PadH = 112;
    private const double HueH = 12;
    private const double BodyW = PadW + 8;       // 252
    private const double ScrollW = BodyW;        // 滚动条是 overlay，不用再预留一列空白

    /// <summary>自检截图用：最近一次打开的调色盘正文。</summary>
    internal static FrameworkElement? LastBody { get; private set; }

    private static readonly (string Name, string Hex)[] Presets =
    [
        ("墨黑", "#1E1B17"), ("石墨", "#5B5B66"), ("朱红", "#C0392B"), ("玫红", "#D6467E"),
        ("橘", "#E07A2F"), ("琥珀", "#E8A33D"), ("金", "#C9A227"), ("松绿", "#3F6B4E"),
        ("草绿", "#5B8C3A"), ("青", "#1F8A8A"), ("靛蓝", "#2F5876"), ("紫罗兰", "#7C6CF5"),
        ("天蓝", "#3E9BE8"), ("浅粉", "#F2B8C6"), ("浅黄", "#F6E6A8"), ("白色", "#FFFFFF")
    ];

    private readonly string[] _dotHex;
    private readonly Button[] _slotButtons = new Button[3];

    // HSV + 不透明度。h: 0~360，s/v/a: 0~1
    private double _h, _s, _v, _a = 1;
    private int _index;

    private SolidColorBrush _svBase = null!;
    private Ellipse _svRing = null!, _svCore = null!;
    private FrameworkElement _hueMark = null!;
    private TextBox _hexBox = null!;
    private Slider _alphaSlider = null!;
    private TextBlock _alphaText = null!;
    private Border _preview = null!;

    /// <summary>程序改控件值时置位，避免 Hex / 滑块回写造成回环。</summary>
    private bool _syncing;
    private bool _svDown, _hueDown;

    // 0.9.33：没有确定按钮了，颜色一变就通知主窗口写回色位并落盘（拖动时节流）
    private Action<int, Color>? _onChanged;
    private ChangeThrottle? _throttle;
    private bool _suppressNotify;

    private ColorPaletteDialog(string[] dotHex, int index)
    {
        _dotHex = dotHex;
        _index = Math.Clamp(index, 0, dotHex.Length - 1);
    }

    /// <summary>
    /// 0.9.33：弹窗里不再有确定 / 取消按钮。颜色一变就回调 <paramref name="onChanged"/>，
    /// 由主窗口实时写回色位、切当前笔并落盘；点弹窗外或按 Esc 收起。
    /// </summary>
    internal static async Task ShowAsync(
        XamlRoot root, string[] dotHex, int index, double windowHeight,
        Action<int, Color> onChanged)
    {
        var picker = new ColorPaletteDialog(dotHex, index);
        var body = picker.BuildUi();
        LastBody = body;

        picker._onChanged = onChanged;
        picker._throttle = new ChangeThrottle(picker.Notify);

        // 和设置页同一套规矩：ContentDialog 自己不滚动，内容一长直接被裁掉。
        var scroller = new ScrollViewer
        {
            Content = body,
            Width = ScrollW,
            MaxHeight = Math.Clamp(windowHeight - 180, 200, 420),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };

        var dialog = new FocusDialog
        {
            Title = "调色盘",
            Content = scroller,
            QuickPanel = true,   // 0.9.33：不画 ✓✕，改动实时保存
            XamlRoot = root
        };

        // 老 ContentDialog 的宽度提示（Compact 小窗按内容实测宽自适应，不会用到）
        dialog.Resources["ContentDialogMaxWidth"] = ScrollW + 24.0;
        dialog.Resources["ContentDialogMinWidth"] = ScrollW + 24.0;

        // 回填当前色位不能算「用户改了颜色」，否则一打开就白写一次设置文件
        picker._suppressNotify = true;
        picker.SetColor(ParseHex(picker._dotHex[picker._index]), 1);
        picker.RefreshSlots();
        picker._suppressNotify = false;

        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            // 拖到一半就点窗外收起时，把最后一次改动补写进设置文件
            picker._throttle?.Flush();
            picker._throttle?.Dispose();
        }
    }

    /// <summary>把当前选中的色位和颜色交给主窗口实时写回。</summary>
    private void Notify() => _onChanged?.Invoke(_index, ResultColor());

    // ==================== 界面 ====================

    private FrameworkElement BuildUi()
    {
        var body = new StackPanel
        {
            Width = BodyW,
            Spacing = 7,
            Padding = new Thickness(2, 0, 2, 4)
        };

        // ---- 1. 三个色位：选一个来编辑 ----
        var slotRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        slotRow.Children.Add(new TextBlock
        {
            Text = "改哪个颜色：",
            FontSize = 12,
            Tag = "keep",   // 必要标签，别被小窗的「说明文字清理」误删
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.Brush("TextSecondary")
        });

        for (var i = 0; i < 3; i++)
        {
            var slot = i;
            var btn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                Background = new SolidColorBrush(Colors.Transparent),
                UseSystemFocusVisuals = false,
                Content = new Ellipse
                {
                    Width = 20,
                    Height = 20,
                    Fill = new SolidColorBrush(ParseHex(_dotHex[i]))
                }
            };
            ToolTipService.SetToolTip(btn, $"第 {i + 1} 个颜色");
            btn.Click += (_, _) =>
            {
                _index = slot;
                SetColor(ParseHex(_dotHex[slot]), 1);
                RefreshSlots();
            };
            _slotButtons[i] = btn;
            slotRow.Children.Add(btn);
        }

        slotRow.Children.Add(new TextBlock
        {
            Text = "改完立刻用在当前笔上",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.Brush("TextTertiary")
        });
        body.Children.Add(slotRow);

        // ---- 2. 饱和度 / 明度方阵 ----
        var sv = new Grid
        {
            Width = PadW,
            Height = PadH,
            Background = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Left
        };

        _svBase = new SolidColorBrush(Colors.Red);
        sv.Children.Add(new Rectangle { Fill = _svBase });

        var white = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        white.GradientStops.Add(new GradientStop { Color = Colors.White, Offset = 0 });
        white.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 255, 255, 255), Offset = 1 });
        sv.Children.Add(new Rectangle { Fill = white });

        var black = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        black.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 0 });
        black.GradientStops.Add(new GradientStop { Color = Colors.Black, Offset = 1 });
        sv.Children.Add(new Rectangle { Fill = black });

        var svCanvas = new Canvas { IsHitTestVisible = false };
        _svRing = new Ellipse
        {
            Width = 16,
            Height = 16,
            Stroke = new SolidColorBrush(Colors.White),
            StrokeThickness = 2
        };
        // 深色圈叠在白圈里，黑白色块上都能看清落点
        _svCore = new Ellipse { Width = 9, Height = 9, StrokeThickness = 1 };
        svCanvas.Children.Add(_svRing);
        svCanvas.Children.Add(_svCore);
        sv.Children.Add(svCanvas);

        sv.PointerPressed += (s, e) =>
        {
            _svDown = true;
            sv.CapturePointer(e.Pointer);
            UpdateSv(sv, e);
        };
        sv.PointerMoved += (s, e) => { if (_svDown) UpdateSv(sv, e); };
        sv.PointerReleased += (s, e) =>
        {
            _svDown = false;
            try { sv.ReleasePointerCapture(e.Pointer); } catch { }
        };
        sv.PointerCanceled += (_, _) => _svDown = false;
        body.Children.Add(sv);

        // ---- 3. 色相条 ----
        var hue = new Grid
        {
            Width = PadW,
            Height = HueH,
            Background = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        (double Offset, string Hex)[] stops =
        [
            (0.00, "#FF0000"), (0.17, "#FFFF00"), (0.33, "#00FF00"),
            (0.50, "#00FFFF"), (0.67, "#0000FF"), (0.83, "#FF00FF"), (1.00, "#FF0000")
        ];
        foreach (var (offset, hex) in stops)
            rainbow.GradientStops.Add(new GradientStop { Color = ParseHex(hex), Offset = offset });
        hue.Children.Add(new Rectangle { Fill = rainbow });

        var hueCanvas = new Canvas { IsHitTestVisible = false };
        _hueMark = new Border
        {
            Width = 7,
            Height = HueH + 10,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x55, 0x55, 0x55)),
            BorderThickness = new Thickness(1)
        };
        hueCanvas.Children.Add(_hueMark);
        hue.Children.Add(hueCanvas);

        hue.PointerPressed += (s, e) =>
        {
            _hueDown = true;
            hue.CapturePointer(e.Pointer);
            UpdateHue(hue, e);
        };
        hue.PointerMoved += (s, e) => { if (_hueDown) UpdateHue(hue, e); };
        hue.PointerReleased += (s, e) =>
        {
            _hueDown = false;
            try { hue.ReleasePointerCapture(e.Pointer); } catch { }
        };
        hue.PointerCanceled += (_, _) => _hueDown = false;
        body.Children.Add(hue);

        body.Children.Add(new TextBlock
        {
            Text = "在方阵里点或拖选浓淡深浅，下面彩条换色相。",
            FontSize = 10.5,
            Foreground = ThemeService.Brush("TextTertiary")
        });

        // ---- 4. Hex + 预览 ----
        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        row1.Children.Add(new TextBlock
        {
            Text = "Hex",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.Brush("TextSecondary")
        });
        _hexBox = new TextBox
        {
            Width = 92,
            FontSize = 12,
            Text = "000000",
            FontFamily = new FontFamily("Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center
        };
        _hexBox.TextChanged += Hex_TextChanged;
        row1.Children.Add(_hexBox);

        _preview = new Border
        {
            Width = 44,
            Height = 26,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeService.Brush("Divider"),
            Background = new SolidColorBrush(Colors.Black),
            Margin = new Thickness(6, 0, 0, 0)
        };
        row1.Children.Add(_preview);
        row1.Children.Add(new TextBlock
        {
            Text = "效果",
            FontSize = 11,
            Tag = "keep",   // 短标签，不是说明文字
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.Brush("TextSecondary")
        });
        body.Children.Add(row1);

        // ---- 5. 不透明度 ----
        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        row2.Children.Add(new TextBlock
        {
            Text = "不透明度",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.Brush("TextSecondary")
        });
        _alphaSlider = new Slider
        {
            Width = 120,
            Minimum = 0,
            Maximum = 100,
            StepFrequency = 1,
            Value = 100,
            VerticalAlignment = VerticalAlignment.Center
        };
        _alphaSlider.ValueChanged += Alpha_ValueChanged;
        row2.Children.Add(_alphaSlider);
        _alphaText = new TextBlock
        {
            Text = "100%",
            MinWidth = 34,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.Brush("TextSecondary")
        };
        row2.Children.Add(_alphaText);
        body.Children.Add(row2);

        body.Children.Add(new TextBlock
        {
            Text = "调淡的颜色会先与白纸混合再写入笔迹；墨迹本身不支持透明。",
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("TextTertiary")
        });

        // ---- 6. 常用颜色 ----
        body.Children.Add(new TextBlock
        {
            Text = "常用颜色",
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = ThemeService.Brush("TextSecondary")
        });

        var swatches = new WrapPanel { Width = PadW };
        foreach (var (name, hex) in Presets)
        {
            var swatch = new Button
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 3, 3),
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(ParseHex(hex)),
                BorderThickness = new Thickness(1),
                BorderBrush = ThemeService.Brush("Divider"),
                UseSystemFocusVisuals = false
            };
            ToolTipService.SetToolTip(swatch, name);
            swatch.Click += (_, _) => SetColor(ParseHex(hex), 1);
            swatches.Children.Add(swatch);
        }
        body.Children.Add(swatches);

        return body;
    }

    // ==================== 交互 ====================

    private void UpdateSv(UIElement surface, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(surface).Position;
        _s = Math.Clamp(p.X / PadW, 0, 1);
        _v = 1 - Math.Clamp(p.Y / PadH, 0, 1);
        SyncFromState();
    }

    private void UpdateHue(UIElement surface, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(surface).Position;
        _h = Math.Clamp(p.X / PadW, 0, 1) * 360;
        SyncFromState();
    }

    private void Hex_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        if (!TryParseHex(_hexBox.Text, out var c)) return;

        var (h, s, v) = RgbToHsv(c);
        _h = h;
        _s = s;
        _v = v;
        SyncFromState(updateHex: false);   // 别把用户正在敲的内容改回去
    }

    private void Alpha_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncing) return;
        _a = Math.Clamp(e.NewValue / 100.0, 0, 1);
        SyncFromState(updateHex: false);
    }

    private void SetColor(Color c, double alpha)
    {
        var (h, s, v) = RgbToHsv(c);

        // 黑 / 白 / 灰这类中性色算出来的色相是随机的（墨黑会被算成橙色），
        // 打开时方阵刷成一片橙会让人以为选错了颜色。RGB 三通道差得很小，
        // 或者整体太暗的颜色，都保留默认色相（红）；拖一下彩条照样能换到任何色相。
        var max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0;
        var min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255.0;
        if (max - min >= 0.06 && v >= 0.25) _h = h;

        _s = s;
        _v = v;
        _a = Math.Clamp(alpha, 0, 1);
        SyncFromState();
    }

    /// <summary>把 HSV + 不透明度刷到方阵底色、两个指示器、Hex、滑块和预览上。</summary>
    private void SyncFromState(bool updateHex = true)
    {
        if (_svBase is null) return;

        _syncing = true;
        try
        {
            var pure = HsvToRgb(_h, _s, _v);
            _svBase.Color = HsvToRgb(_h, 1, 1);

            var x = _s * PadW;
            var y = (1 - _v) * PadH;
            Canvas.SetLeft(_svRing, x - 8);
            Canvas.SetTop(_svRing, y - 8);
            Canvas.SetLeft(_svCore, x - 4.5);
            Canvas.SetTop(_svCore, y - 4.5);
            _svCore.Fill = new SolidColorBrush(pure);
            _svCore.Stroke = new SolidColorBrush(Colors.Black);

            Canvas.SetLeft(_hueMark, _h / 360.0 * PadW - 3.5);
            Canvas.SetTop(_hueMark, -5);

            if (updateHex)
                _hexBox.Text = $"{pure.R:X2}{pure.G:X2}{pure.B:X2}";

            _alphaSlider.Value = _a * 100;
            _alphaText.Text = $"{Math.Round(_a * 100)}%";
            _preview.Background = new SolidColorBrush(ResultColor());
        }
        finally
        {
            _syncing = false;
        }

        // 预览每一帧都刷，写盘合并到停手后一次；回填当前颜色时 suppress，不算改动
        if (!_suppressNotify) _throttle?.Signal();
    }

    private void RefreshSlots()
    {
        var accent = new SolidColorBrush(Color.FromArgb(255, 0x62, 0x56, 0xE8));
        var clear = new SolidColorBrush(Colors.Transparent);
        for (var i = 0; i < _slotButtons.Length; i++)
            if (_slotButtons[i] is { } btn)
                btn.BorderBrush = i == _index ? accent : clear;
    }

    // ==================== 颜色换算 ====================

    /// <summary>最终写进笔里的颜色：按不透明度与白纸混合，A 恒 255（InkPresenter 不读 alpha）。</summary>
    private Color ResultColor()
    {
        var c = HsvToRgb(_h, _s, _v);
        byte Mix(byte x) => (byte)Math.Round(x * _a + 255 * (1 - _a));
        return Color.FromArgb(255, Mix(c.R), Mix(c.G), Mix(c.B));
    }

    private static (double H, double S, double V) RgbToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;

        double h = 0;
        if (d > 1e-9)
        {
            if (max == r) h = 60 * ((g - b) / d % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
        }
        if (h < 0) h += 360;

        return (h, max <= 0 ? 0 : d / max, max);
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360;
        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = v - c;
        double r, g, b;

        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }

        return Color.FromArgb(255,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private static Color ParseHex(string hex)
    {
        hex = hex.Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
        return Color.FromArgb(255,
            Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex.Substring(2, 2), 16),
            Convert.ToByte(hex.Substring(4, 2), 16));
    }

    private static bool TryParseHex(string text, out Color color)
    {
        color = Colors.Black;
        try
        {
            var hex = text.Trim().TrimStart('#');
            if (hex.Length == 3)
                hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
            if (hex.Length != 6) return false;
            color = Color.FromArgb(255,
                byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
