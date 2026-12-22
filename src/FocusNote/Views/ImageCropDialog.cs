using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 插入图片的裁剪面板：预览图上盖一个可拖动的裁剪框，确认后按框出的像素区域裁出新图。
///
/// <para>裁剪框的状态用「预览图上的像素」存，换算成原图像素只在确认 / 显示读数时做一次；
/// 预览图本身按比例缩放居中，所以不管原图是 200px 还是 6000px，拖起来手感都一样。</para>
///
/// <para>和 <see cref="PageMarginDialog"/> 同一套路：Canvas 不吃现成控件的命中，
/// 自己按手柄圆心 / 矩形范围判定，笔和手指退化成普通指针后都能拖。</para>
/// </summary>
internal sealed class ImageCropDialog
{
    /// <summary>确认后要裁的原图像素矩形。</summary>
    internal readonly record struct CropRect(int X, int Y, int W, int H);

    private const double BodyW = 500;
    private const double PreviewW = 500;
    private const double PreviewH = 360;
    private const double Pad = 26;
    private const double HandleSize = 10;
    private const double HandleR = HandleSize / 2;
    private const double HandleHitReach = 17;

    private readonly string _imagePath;
    private readonly int _naturalW;
    private readonly int _naturalH;

    // 预览图在画布里的位置与大小
    private double _imgLeft, _imgTop, _imgW, _imgH;

    // 裁剪框（相对预览图左上角）
    private double _x, _y, _w, _h;
    private double _minSize;

    // 控件
    private Canvas _canvas = null!;
    private readonly Rectangle[] _masks = new Rectangle[4];
    private Rectangle _cropBorder = null!;
    private readonly Line[] _gridLines = new Line[4];
    private readonly List<Border> _handles = [];
    private TextBlock _readout = null!;

    // 拖动
    private int _dragHandle = -1;       // 0..7 见 HandleSpecs；-1 未拖；-2 整体移动；-3 重新拉框
    private Point _lastPoint;
    private Point _newAnchor;
    private (double X, double Y, double W, double H) _beforeNew;
    private bool _dragging;

    private static readonly (double FX, double FY, string Edges)[] HandleSpecs =
    [
        (0, 0, "LT"), (0.5, 0, "T"), (1, 0, "RT"), (1, 0.5, "R"),
        (1, 1, "RB"), (0.5, 1, "B"), (0, 1, "LB"), (0, 0.5, "L")
    ];

    private ImageCropDialog(string imagePath, int naturalW, int naturalH)
    {
        _imagePath = imagePath;
        _naturalW = Math.Max(1, naturalW);
        _naturalH = Math.Max(1, naturalH);
    }

    /// <summary>打开裁剪面板；取消 / 关窗返回 null。</summary>
    internal static async Task<CropRect?> ShowAsync(XamlRoot root, string imagePath, int naturalW, int naturalH)
    {
        var panel = new ImageCropDialog(imagePath, naturalW, naturalH);
        var body = panel.BuildUi();

        var dialog = new FocusDialog
        {
            Title = "裁剪图片",
            Subtitle = "框选要保留的区域，拖动边角或框内调整",
            FooterHint = "裁剪后会生成一份新图，原图保留；随时可以撤销恢复",
            Content = body,
            PrimaryButtonText = "裁剪",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Compact = false,
            // 和页面留白面板一样：要压住编辑页的墨迹合成层，又没有输入框，走窗口级 Popup
            OverInk = true,
            XamlRoot = root
        };

        dialog.Resources["ContentDialogMaxWidth"] = BodyW + 64;
        dialog.Resources["ContentDialogMinWidth"] = BodyW + 64;

        CropRect? result = null;
        dialog.PrimaryButtonClick += (_, _) => result = panel.Result();

        await dialog.ShowAsync();
        return result;
    }

    private CropRect? Result()
    {
        if (_imgW <= 0 || _imgH <= 0) return null;

        var x = (int)Math.Round(_x / _imgW * _naturalW);
        var y = (int)Math.Round(_y / _imgH * _naturalH);
        var w = (int)Math.Round(_w / _imgW * _naturalW);
        var h = (int)Math.Round(_h / _imgH * _naturalH);

        x = Math.Clamp(x, 0, Math.Max(0, _naturalW - 1));
        y = Math.Clamp(y, 0, Math.Max(0, _naturalH - 1));
        w = Math.Clamp(w, 1, _naturalW - x);
        h = Math.Clamp(h, 1, _naturalH - y);
        return new CropRect(x, y, w, h);
    }

    // ==================== 界面 ====================

    private FrameworkElement BuildUi()
    {
        var scale = Math.Min((PreviewW - Pad * 2) / _naturalW, (PreviewH - Pad * 2) / _naturalH);
        _imgW = Math.Max(1, _naturalW * scale);
        _imgH = Math.Max(1, _naturalH * scale);
        _imgLeft = (PreviewW - _imgW) / 2;
        _imgTop = (PreviewH - _imgH) / 2;
        _minSize = Math.Max(1, Math.Min(24, Math.Min(_imgW, _imgH) * 0.35));

        // 初始裁剪框 = 整张图
        _x = 0;
        _y = 0;
        _w = _imgW;
        _h = _imgH;

        _canvas = new Canvas
        {
            Width = PreviewW,
            Height = PreviewH,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };

        var preview = new Image
        {
            Width = _imgW,
            Height = _imgH,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        try
        {
            var source = new BitmapImage
            {
                DecodePixelWidth = Math.Min(_naturalW, 1400)
            };
            source.UriSource = new Uri(_imagePath);
            preview.Source = source;
        }
        catch
        {
            // 预览加载失败时底图空着，裁剪框仍可拖；确认时再报真正的错误
        }
        Canvas.SetLeft(preview, _imgLeft);
        Canvas.SetTop(preview, _imgTop);
        _canvas.Children.Add(preview);

        // 裁剪框外的压暗遮罩（四块，铺满整个预览区）
        var maskBrush = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0));
        for (var i = 0; i < _masks.Length; i++)
        {
            _masks[i] = new Rectangle
            {
                Fill = maskBrush,
                IsHitTestVisible = false
            };
            _canvas.Children.Add(_masks[i]);
        }

        _cropBorder = new Rectangle
        {
            Fill = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Stroke = new SolidColorBrush(Microsoft.UI.Colors.White),
            StrokeThickness = 1.6,
            IsHitTestVisible = false
        };
        _canvas.Children.Add(_cropBorder);

        var gridBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
        for (var i = 0; i < _gridLines.Length; i++)
        {
            _gridLines[i] = new Line
            {
                Stroke = gridBrush,
                StrokeThickness = 1,
                IsHitTestVisible = false
            };
            _canvas.Children.Add(_gridLines[i]);
        }

        var accent = AccentBrush();
        for (var i = 0; i < HandleSpecs.Length; i++)
        {
            var handle = new Border
            {
                Width = HandleSize,
                Height = HandleSize,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                BorderBrush = accent,
                BorderThickness = new Thickness(2),
                IsHitTestVisible = false
            };
            _canvas.Children.Add(handle);
            _handles.Add(handle);
        }

        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += OnReleased;
        _canvas.PointerCanceled += OnReleased;
        _canvas.PointerCaptureLost += OnReleased;

        _readout = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextPrimary")
        };

        var readoutPill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10),
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(999),
            Background = ThemeService.Brush("Surface"),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1),
            Child = _readout,
            IsHitTestVisible = false
        };

        var stage = new Grid { Width = PreviewW, Height = PreviewH };
        stage.Children.Add(_canvas);
        stage.Children.Add(readoutPill);

        var previewFrame = new Border
        {
            Width = PreviewW + 2,
            Height = PreviewH + 2,
            Background = ThemeService.Brush("HoverBg"),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Child = stage
        };

        var body = new StackPanel { Width = BodyW, Spacing = 10 };
        body.Children.Add(previewFrame);
        body.Children.Add(new TextBlock
        {
            Text = "拖四角或四边改大小，拖框内整体移动，在框外拖动可重新框选。",
            FontSize = 11.5,
            Foreground = ThemeService.Brush("TextSecondary"),
            TextWrapping = TextWrapping.Wrap
        });

        Refresh();
        return body;
    }

    private static SolidColorBrush AccentBrush() =>
        ThemeService.Brush("Accent") is SolidColorBrush b
            ? b
            : new SolidColorBrush(Color.FromArgb(0xFF, 0x2E, 0x6B, 0xF6));

    // ==================== 刷新 ====================

    private void Refresh()
    {
        var cx = _imgLeft + _x;
        var cy = _imgTop + _y;
        var right = cx + _w;
        var bottom = cy + _h;

        // 压暗遮罩：上方、下方、左侧、右侧
        Place(_masks[0], 0, 0, PreviewW, cy);
        Place(_masks[1], 0, bottom, PreviewW, PreviewH - bottom);
        Place(_masks[2], 0, cy, cx, _h);
        Place(_masks[3], right, cy, PreviewW - right, _h);

        Place(_cropBorder, cx, cy, _w, _h);

        var v1 = cx + _w / 3;
        var v2 = cx + _w * 2 / 3;
        var h1 = cy + _h / 3;
        var h2 = cy + _h * 2 / 3;
        SetLine(_gridLines[0], v1, cy, v1, bottom);
        SetLine(_gridLines[1], v2, cy, v2, bottom);
        SetLine(_gridLines[2], cx, h1, right, h1);
        SetLine(_gridLines[3], cx, h2, right, h2);

        for (var i = 0; i < HandleSpecs.Length; i++)
        {
            var (fx, fy, _) = HandleSpecs[i];
            Canvas.SetLeft(_handles[i], cx + _w * fx - HandleR);
            Canvas.SetTop(_handles[i], cy + _h * fy - HandleR);
        }

        var pxW = Math.Max(1, (int)Math.Round(_w / Math.Max(1, _imgW) * _naturalW));
        var pxH = Math.Max(1, (int)Math.Round(_h / Math.Max(1, _imgH) * _naturalH));
        _readout.Text = $"{Math.Min(_naturalW, pxW)} × {Math.Min(_naturalH, pxH)} 像素";
    }

    private static void Place(FrameworkElement element, double left, double top, double w, double h)
    {
        element.Width = Math.Max(0, w);
        element.Height = Math.Max(0, h);
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
    }

    private static void SetLine(Line line, double x1, double y1, double x2, double y2)
    {
        line.X1 = x1;
        line.Y1 = y1;
        line.X2 = x2;
        line.Y2 = y2;
    }

    // ==================== 拖动 ====================

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        _lastPoint = p;

        var hit = HitHandle(p);
        if (hit >= 0)
        {
            _dragHandle = hit;
            _dragging = true;
            _canvas.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        var cx = _imgLeft + _x;
        var cy = _imgTop + _y;
        if (p.X >= cx && p.X <= cx + _w && p.Y >= cy && p.Y <= cy + _h)
        {
            _dragHandle = -2;
            _dragging = true;
            _canvas.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        // 框外按下：先记住原框，拖动时从按下点拉一个新框；没拉动 / 拉得太小就恢复
        _dragHandle = -3;
        _beforeNew = (_x, _y, _w, _h);
        _newAnchor = ClampToImage(p);
        _lastPoint = _newAnchor;
        _dragging = true;
        _canvas.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private int HitHandle(Point p)
    {
        var cx = _imgLeft + _x;
        var cy = _imgTop + _y;
        for (var i = 0; i < HandleSpecs.Length; i++)
        {
            var (fx, fy, _) = HandleSpecs[i];
            var dx = p.X - (cx + _w * fx);
            var dy = p.Y - (cy + _h * fy);
            if (dx * dx + dy * dy <= HandleHitReach * HandleHitReach) return i;
        }
        return -1;
    }

    private Point ClampToImage(Point p) => new(
        Math.Clamp(p.X - _imgLeft, 0, _imgW),
        Math.Clamp(p.Y - _imgTop, 0, _imgH));

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;

        var p = e.GetCurrentPoint(_canvas).Position;
        var dx = p.X - _lastPoint.X;
        var dy = p.Y - _lastPoint.Y;

        if (_dragHandle == -3)
        {
            var cur = ClampToImage(p);
            var l = Math.Min(_newAnchor.X, cur.X);
            var t = Math.Min(_newAnchor.Y, cur.Y);
            var r = Math.Max(_newAnchor.X, cur.X);
            var b = Math.Max(_newAnchor.Y, cur.Y);
            _x = l;
            _y = t;
            _w = Math.Max(1, r - l);
            _h = Math.Max(1, b - t);
            Refresh();
            e.Handled = true;
            return;
        }

        if (_dragHandle == -2)
        {
            _x = Math.Clamp(_x + dx, 0, Math.Max(0, _imgW - _w));
            _y = Math.Clamp(_y + dy, 0, Math.Max(0, _imgH - _h));
            _lastPoint = p;
            Refresh();
            e.Handled = true;
            return;
        }

        var edges = HandleSpecs[_dragHandle].Edges;
        var x0 = _x;
        var y0 = _y;
        var x1 = _x + _w;
        var y1 = _y + _h;

        if (edges.Contains('L')) x0 = Math.Clamp(x0 + dx, 0, x1 - _minSize);
        if (edges.Contains('R')) x1 = Math.Clamp(x1 + dx, x0 + _minSize, _imgW);
        if (edges.Contains('T')) y0 = Math.Clamp(y0 + dy, 0, y1 - _minSize);
        if (edges.Contains('B')) y1 = Math.Clamp(y1 + dy, y0 + _minSize, _imgH);

        _x = x0;
        _y = y0;
        _w = Math.Max(_minSize, x1 - x0);
        _h = Math.Max(_minSize, y1 - y0);
        _lastPoint = p;
        Refresh();
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;

        if (_dragHandle == -3 && (_w < _minSize || _h < _minSize))
        {
            _x = _beforeNew.X;
            _y = _beforeNew.Y;
            _w = _beforeNew.W;
            _h = _beforeNew.H;
            Refresh();
        }

        _dragging = false;
        _dragHandle = -1;
        try { _canvas.ReleasePointerCapture(e.Pointer); } catch { }
    }
}
