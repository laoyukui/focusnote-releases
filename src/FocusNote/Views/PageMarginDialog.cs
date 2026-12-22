using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FocusNote.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 1.1.0「页面留白调整」面板 —— 对标 StarNote 的同名窗口。
///
/// <para><b>它替换掉了原来的「插入空白书写区」：</b>那套交互是「在纸上画一条线，
/// 于是在线那儿插一段白纸」，只能改纵向，且插完就定型（要改只能再拖那条线）。
/// 留白是**从纸的四条边往外长**：原纸不动，四周各长出一圈空白，
/// 印刷内容和批注整体跟着往里让 —— 四条边都能加，也能随时拖回去。</para>
///
/// <para><b>交互：</b>中间一块预览：灰底整块是「留白后的整页」，中间的白色方块是
/// 「原纸（印刷内容）」，八个蓝色圆点挂在白块的四角和四边中点上。
/// 往纸外拖 = 那一侧加留白，往纸里拖 = 收回去；按住白块拖动 = 内容在纸里挪位置
/// （一边加、另一边减，整页大小不变）。</para>
///
/// <para><b>为什么用面板而不是直接拖纸边：</b>纸边常常在屏幕外（放大看题时更甚），
/// 面板里永远看得到整页，也不会误触到书写。确认后才真正改页面。</para>
/// </summary>
internal sealed class PageMarginDialog
{
    /// <summary>用户按下「确认」后要落地的结果。</summary>
    internal sealed record Result(PageMargin Margin, string Paper, bool ApplyAll, bool IncludeNew);

    // ---- 尺寸 ----

    private const double BodyW = 460;
    private const double PreviewW = 432;
    private const double PreviewH = 256;

    /// <summary>预览里整页四周的空档（留白再大也不会贴边，看得到纸的轮廓）。</summary>
    private const double Pad = 16;

    private const double HandleR = 5.5;

    /// <summary>1 mm 等于多少 DIP（96 DPI）。</summary>
    private const double MmToDip = 96.0 / 25.4;

    // ---- 状态 ----

    private readonly double _baseW;
    private readonly double _baseH;
    private readonly bool _isDoc;
    private readonly ImageSource? _thumb;
    private readonly string _tint = PaperTint.Cream;

    private PageMargin _margin;
    private string _paper;

    // ---- 控件 ----

    private Canvas _canvas = null!;
    private Border _pageBox = null!;
    private Border _docBox = null!;
    private readonly List<Ellipse> _handles = [];
    private TextBlock _valueText = null!;
    private ComboBox _sizeBox = null!;
    private readonly List<Button> _paperButtons = [];
    private CheckBox _applyAll = null!;
    private CheckBox _includeNew = null!;
    private readonly Dictionary<string, Slider> _sliders = new();
    private readonly Dictionary<string, TextBlock> _sliderValues = new();
    private bool _syncingSliders;

    // ---- 拖动 ----

    /// <summary>正在拖的手柄：0..7 见 <see cref="HandleSpecs"/>；-1 = 没在拖；-2 = 拖整块内容。</summary>
    private int _dragHandle = -1;

    private Point _lastPoint;
    private bool _dragging;

    private (double Scale, double Left, double Top) _geo;

    /// <summary>
    /// 八个手柄。Fraction 是它在「原纸矩形」里的相对位置，Edges 表示它改哪几条边：
    /// 'L' 左边 / 'R' 右边 / 'T' 上边 / 'B' 下边。
    /// </summary>
    private static readonly (double FX, double FY, string Edges)[] HandleSpecs =
    [
        (0, 0, "LT"), (0.5, 0, "T"), (1, 0, "RT"), (1, 0.5, "R"),
        (1, 1, "RB"), (0.5, 1, "B"), (0, 1, "LB"), (0, 0.5, "L")
    ];

    private PageMarginDialog(double baseW, double baseH, bool isDoc, PageMargin margin,
        string paper, ImageSource? thumb, string? tint)
    {
        _baseW = Math.Max(80, baseW);
        _baseH = Math.Max(80, baseH);
        _isDoc = isDoc;
        _margin = margin.Clone().Clamped();
        _paper = PaperKind.CleanMargin(paper);
        _thumb = thumb;
        _tint = PaperTint.Clean(tint);
    }

    /// <summary>
    /// 打开面板，等用户按「确认」。取消 / 关窗返回 null。
    /// </summary>
    internal static async Task<Result?> ShowAsync(XamlRoot root, double windowHeight,
        double baseW, double baseH, bool isDoc, PageMargin current, string paper,
        ImageSource? thumb, string pageLabel, string? tint = null)
    {
        var panel = new PageMarginDialog(baseW, baseH, isDoc, current, paper, thumb, tint);
        var body = panel.BuildUi(pageLabel);

        var dialog = new FocusDialog
        {
            Title = "页面留白调整",
            Subtitle = "拖动滑杆调整四边留白，实时预览",
            FooterHint = "留白从纸的四边向外延伸，原纸内容不动",
            Content = body,
            PrimaryButtonText = "确认",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Compact = false,          // 居中大卡片：这块预览要看得清，不挤成小窗
            // Compact=false 会退回主窗口内的普通 Popup，那个层级低于墨迹合成层 ——
            // 实测弹窗会被手写笔迹横穿。OverInk 保留居中大卡、改用窗口级 Popup。
            // 面板里没有输入框，不用担心 IME 问题。
            OverInk = true,
            XamlRoot = root
        };

        dialog.Resources["ContentDialogMaxWidth"] = BodyW + 64;
        dialog.Resources["ContentDialogMinWidth"] = BodyW + 64;

        Result? result = null;

        dialog.PrimaryButtonClick += (_, _) =>
        {
            result = new Result(
                panel._margin.Clone().Clamped(),
                panel._paper,
                panel._applyAll.IsChecked == true,
                panel._includeNew.IsChecked == true);
        };

        _ = windowHeight;
        await dialog.ShowAsync();
        return result;
    }

    // ==================== 界面 ====================

    private FrameworkElement BuildUi(string pageLabel)
    {
        var body = new StackPanel { Width = BodyW, Spacing = 12 };
        _valueText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeService.Brush("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        body.Children.Add(BuildPreview());

        // ---- 四边滑杆（2×2，和设计稿一致）----
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void AddSlider(int row, int col, string key, string label,
            Func<PageMargin, double> get, Action<PageMargin, double> set)
        {
            var valueText = new TextBlock
            {
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeService.Brush("AccentDeep")
            };
            var valuePill = new Border
            {
                Background = ThemeService.Brush("AccentSoft"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = valueText
            };
            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeService.Brush("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(valuePill, 1);
            head.Children.Add(valuePill);

            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 30,
                StepFrequency = 1,
                SmallChange = 1,
                LargeChange = 5,
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 2, 0, 0)
            };
            slider.ValueChanged += (_, _) =>
            {
                if (_syncingSliders) return;
                var value = Math.Round(slider.Value) * MmToDip;
                set(_margin, value);
                Refresh();
            };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(head);
            stack.Children.Add(slider);
            Grid.SetRow(stack, row);
            Grid.SetColumn(stack, col);
            grid.Children.Add(stack);
            _sliders[key] = slider;
            _sliderValues[key] = valueText;
        }

        AddSlider(0, 0, "T", "上边距", m => m.T, (m, v) => m.T = v);
        AddSlider(0, 1, "B", "下边距", m => m.B, (m, v) => m.B = v);
        AddSlider(1, 0, "L", "左边距", m => m.L, (m, v) => m.L = v);
        AddSlider(1, 1, "R", "右边距", m => m.R, (m, v) => m.R = v);
        body.Children.Add(grid);

        // ---- 应用范围 ----
        var checks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        _applyAll = new CheckBox
        {
            Content = "应用到所有页面",
            FontSize = 13,
            IsChecked = true
        };
        _applyAll.Checked += (_, _) => SyncScopeEnabled();
        _applyAll.Unchecked += (_, _) => SyncScopeEnabled();

        _includeNew = new CheckBox
        {
            Content = "同时应用到新建页面",
            FontSize = 13,
            IsChecked = true
        };
        checks.Children.Add(_applyAll);
        checks.Children.Add(_includeNew);
        body.Children.Add(checks);

        Refresh();
        return body;
    }

    private static TextBlock RowLabel(string text) => new()
    {
        Text = text,
        Width = 46,
        FontSize = 12.5,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = ThemeService.Brush("TextSecondary")
    };

    /// <summary>一个纸型小方块：白底 + 几条示意线，选中的那一个描蓝边。</summary>
    private Button PaperTile(string label, string kind)
    {
        var preview = new Grid
        {
            Width = 40,
            Height = 30,
            Background = new SolidColorBrush(Colors.White)
        };

        if (kind is PaperKind.Lined)
        {
            for (var i = 1; i <= 3; i++)
                preview.Children.Add(new Rectangle
                {
                    Height = 0.8,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(4, i * 7, 4, 0),
                    Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0xC9, 0xC2, 0xB2))
                });
        }
        else if (kind is PaperKind.Grid)
        {
            for (var i = 1; i <= 2; i++)
            {
                preview.Children.Add(new Rectangle
                {
                    Width = 0.8,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(i * 13, 4, 0, 4),
                    Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0xC9, 0xC2, 0xB2))
                });
                preview.Children.Add(new Rectangle
                {
                    Height = 0.8,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(4, i * 10, 4, 0),
                    Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0xC9, 0xC2, 0xB2))
                });
            }
        }

        var tile = new Button
        {
            Padding = new Thickness(0),
            Width = 54,
            Height = 42,
            CornerRadius = new CornerRadius(9),
            Content = preview,
            Tag = kind
        };
        ToolTipService.SetToolTip(tile, $"留白区：{label}");
        tile.Click += (_, _) =>
        {
            _paper = kind;
            RefreshPaperTiles();
        };

        _paperButtons.Add(tile);
        return tile;
    }

    private FrameworkElement BuildPreview()
    {
        _canvas = new Canvas
        {
            Width = PreviewW,
            Height = PreviewH,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };

        // 整页（留白后的纸）：**纯白**（1.1.0 起留白区就是白纸）+ 一道细边，
        // 和外面那块灰底区分开。用 #FAFAFA 的话留白区和灰底太接近、看不出边界。
        _pageBox = new Border
        {
            Background = new SolidColorBrush(ThemeService.IsDark
                ? Color.FromArgb(0xFF, 0x3A, 0x3A, 0x3D)
                : Colors.White),
            CornerRadius = new CornerRadius(2),
            IsHitTestVisible = false
        };
        _canvas.Children.Add(_pageBox);

        // 原纸（印刷内容）：白底 + 一道细边，八个手柄挂在它的边上。
        // 有缩略图就铺缩略图（空白笔记的缩略图本身就是纸纹），没有才用白底。
        _docBox = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = AccentBrush(),
            BorderThickness = new Thickness(1.5),
            IsHitTestVisible = false
        };
        if (_thumb is not null)
        {
            _docBox.Background = new ImageBrush
            {
                ImageSource = _thumb,
                Stretch = Stretch.Uniform
            };
        }
        else if (!_isDoc)
        {
            // 空白笔记的空白页没有缩略图，就用笔记本的纸色填一下 ——
            // 否则纯白留白里那块「原纸」和白纸糊在一起，看不出留白加在哪儿。
            var (r, g, b) = PaperTint.ScreenRgb(_tint, ThemeService.IsDark);
            _docBox.Background = new SolidColorBrush(Color.FromArgb(0xFF, r, g, b));
        }
        _canvas.Children.Add(_docBox);

        var accent = AccentBrush();

        for (var i = 0; i < HandleSpecs.Length; i++)
        {
            var dot = new Ellipse
            {
                Width = HandleR * 2,
                Height = HandleR * 2,
                Fill = new SolidColorBrush(Colors.White),
                Stroke = accent,
                StrokeThickness = 2,
                IsHitTestVisible = false
            };
            _canvas.Children.Add(dot);
            _handles.Add(dot);
        }

        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += OnReleased;
        _canvas.PointerCanceled += OnReleased;
        _canvas.PointerCaptureLost += OnReleased;

        var readout = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10),
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(999),
            Background = ThemeService.Brush("Surface"),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1),
            Child = _valueText
        };
        var stage = new Grid { Width = PreviewW, Height = PreviewH };
        stage.Children.Add(_canvas);
        stage.Children.Add(readout);
        return new Border
        {
            Width = PreviewW + 2,
            Height = PreviewH + 2,
            Background = ThemeService.Brush("HoverBg"),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Child = stage
        };
    }

    private static SolidColorBrush AccentBrush() =>
        ThemeService.Brush("Accent") is SolidColorBrush b
            ? b
            : new SolidColorBrush(Color.FromArgb(0xFF, 0x2E, 0x6B, 0xF6));

    // ==================== 拖动 ====================

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;

        if (_docBox.Width > 0 && p.X >= Canvas.GetLeft(_docBox) && p.X <= Canvas.GetLeft(_docBox) + _docBox.Width
            && p.Y >= Canvas.GetTop(_docBox) && p.Y <= Canvas.GetTop(_docBox) + _docBox.Height)
        {
            _dragHandle = -2;
            _lastPoint = p;
            _dragging = true;
            _canvas.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        var hit = HitHandle(p);
        if (hit < 0) return;

        _dragHandle = hit;
        _lastPoint = p;
        _dragging = true;
        _canvas.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private int HitHandle(Point p)
    {
        for (var i = 0; i < _handles.Count; i++)
        {
            var dot = _handles[i];
            var cx = Canvas.GetLeft(dot) + HandleR;
            var cy = Canvas.GetTop(dot) + HandleR;
            var dx = p.X - cx;
            var dy = p.Y - cy;
            if (dx * dx + dy * dy <= 15 * 15) return i;
        }
        return -1;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;

        var p = e.GetCurrentPoint(_canvas).Position;
        var dx = p.X - _lastPoint.X;
        var dy = p.Y - _lastPoint.Y;
        _lastPoint = p;

        // 预览里的 1 px 对应纸面多少 DIP（按当前比例换算，拖起来才跟手）
        var s = Math.Max(0.02, _geo.Scale);
        var dl = dx / s;
        var dt = dy / s;

        if (_dragHandle == -2)
        {
            // 整块挪：纸的大小不变，一边加一边减
            var nl = Math.Clamp(_margin.L + dl, 0, PageMargin.Max);
            var nr = Math.Clamp(_margin.R - dl, 0, PageMargin.Max);
            var nt = Math.Clamp(_margin.T + dt, 0, PageMargin.Max);
            var nb = Math.Clamp(_margin.B - dt, 0, PageMargin.Max);
            _margin.L = nl;
            _margin.R = nr;
            _margin.T = nt;
            _margin.B = nb;
        }
        else if (_dragHandle >= 0)
        {
            var edges = HandleSpecs[_dragHandle].Edges;

            // 往外拖 = 那一侧加留白：左边 / 上边是「负方向」
            if (edges.Contains('L')) _margin.L = Math.Clamp(_margin.L - dl, 0, PageMargin.Max);
            if (edges.Contains('R')) _margin.R = Math.Clamp(_margin.R + dl, 0, PageMargin.Max);
            if (edges.Contains('T')) _margin.T = Math.Clamp(_margin.T - dt, 0, PageMargin.Max);
            if (edges.Contains('B')) _margin.B = Math.Clamp(_margin.B + dt, 0, PageMargin.Max);
        }

        Refresh();
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;

        _dragging = false;
        _dragHandle = -1;
        try { _canvas.ReleasePointerCapture(e.Pointer); } catch { }
    }

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e) => ApplyPreset(_sizeBox.SelectedIndex);

    private void ApplyPreset(int index)
    {
        switch (index)
        {
            case 1: _margin = PageMargin.Uniform(5 * MmToDip); break;
            case 2: _margin = PageMargin.Uniform(10 * MmToDip); break;
            case 3: _margin = PageMargin.Uniform(15 * MmToDip); break;
            case 4:
                // 「底部再留 1/4 页」——试卷刷题的典型需求：题目下面写计算过程
                var quarter = _baseH * 0.25;
                _margin = new PageMargin { L = _margin.L, R = _margin.R, T = _margin.T, B = quarter };
                break;
            default: return;   // 自定义：不动
        }

        Refresh();
    }

    private void SyncScopeEnabled()
    {
        // 不整本应用的话，「新增页」也无从谈起 —— 但用户可能只是想给这一页以后的新页用，
        // 所以不联动禁用，只调一下提示。
        _includeNew.Opacity = _applyAll.IsChecked == true ? 1 : 0.6;
    }

    // ==================== 刷新 ====================

    private void Refresh()
    {
        var pageW = _baseW + _margin.SumX;
        var pageH = _baseH + _margin.SumY;

        var scale = Math.Min((PreviewW - Pad * 2) / pageW, (PreviewH - Pad * 2) / pageH);
        var w = pageW * scale;
        var h = pageH * scale;
        var left = (PreviewW - w) / 2;
        var top = (PreviewH - h) / 2;
        _geo = (scale, left, top);

        _pageBox.Width = w;
        _pageBox.Height = h;
        Canvas.SetLeft(_pageBox, left);
        Canvas.SetTop(_pageBox, top);

        var docW = _baseW * scale;
        var docH = _baseH * scale;
        var docLeft = left + _margin.L * scale;
        var docTop = top + _margin.T * scale;

        _docBox.Width = docW;
        _docBox.Height = docH;
        Canvas.SetLeft(_docBox, docLeft);
        Canvas.SetTop(_docBox, docTop);

        for (var i = 0; i < HandleSpecs.Length; i++)
        {
            var (fx, fy, _) = HandleSpecs[i];
            Canvas.SetLeft(_handles[i], docLeft + docW * fx - HandleR);
            Canvas.SetTop(_handles[i], docTop + docH * fy - HandleR);
        }

        _valueText.Text =
            $"上 {Mm(_margin.T)} · 下 {Mm(_margin.B)} · 左 {Mm(_margin.L)} · 右 {Mm(_margin.R)} mm";

        _syncingSliders = true;
        void SyncSlider(string key, double dip)
        {
            if (_sliders.TryGetValue(key, out var slider))
                slider.Value = Math.Clamp(dip / MmToDip, 0, 30);
            if (_sliderValues.TryGetValue(key, out var text))
                text.Text = Mm(dip) + " mm";
        }
        SyncSlider("T", _margin.T);
        SyncSlider("B", _margin.B);
        SyncSlider("L", _margin.L);
        SyncSlider("R", _margin.R);
        _syncingSliders = false;

        RefreshPaperTiles();
    }

    private static string Mm(double dip) => (dip / MmToDip).ToString("0.#");

    private void RefreshPaperTiles()
    {
        var accent = AccentBrush();

        for (var i = 0; i < _paperButtons.Count; i++)
        {
            var tile = _paperButtons[i];
            var kind = tile.Tag as string ?? PaperKind.Blank;
            var on = kind == _paper;

            tile.BorderThickness = new Thickness(on ? 2 : 1);
            tile.BorderBrush = on ? accent : ThemeService.Brush("Divider");
            tile.Opacity = _isDoc ? 1 : 0.45;
            tile.IsEnabled = _isDoc;
        }
    }
}
