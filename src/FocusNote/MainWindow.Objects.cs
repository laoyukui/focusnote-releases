using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using WinRT;
using Windows.Foundation;
using FocusNote.Services;
using FocusNote.Services.Ink;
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
    // ==================== 手写美化：文字层 ====================
    //
    // 美化的产物不是笔迹，是页面上的文字对象（TextObject）。
    // 之所以不把字体字形转成笔画：汉字笔画密集，转成描边会是空心字，
    // 扫描线填充放大又有横纹；直接摆 TextBlock 最清晰，也还能再选中/再改。

    /// <summary>把一页的文字对象重建成 TextBlock。美化 / 删除 / 撤销之后都要调一次。</summary>
    private void RenderTexts(PageView page)
    {
        if (page.TextLayer is not { } layer) return;

        layer.Children.Clear();
        page.TextNodes.Clear();

        // 文字块永远不接命中：笔要能直接穿过去在字上继续写字。
        //
        // 擦除也不靠它——早期版本让 TextBlock 在橡皮模式下接命中，结果一笔都擦不掉：
        // 只要墨迹层的 InputDeviceTypes 含 Pen，笔输入就被 InkPresenter 直接消费，
        // XAML 指针路由根本收不到（实测日志里一条 TEXT erased 都没有）。
        // 现在橡皮改成程序接管（见「橡皮」小节），命中判定在那边做。

        foreach (var t in page.Texts)
        {
            var size = Math.Clamp(t.FontSize, 8, 200);
            // 老存档没有 fit 快照：以第一次渲染时的真实宽度/字号回填，之后换字体可以回到同一槽位重排。
            if (t.FitFontSize <= 0) t.FitFontSize = size;
            if (t.FitWidth <= 0) t.FitWidth = Math.Max(t.Width, t.RenderWidth > 0 ? t.RenderWidth : size);

            var block = new TextBlock
            {
                Text = t.Text,
                FontFamily = new FontFamily(BeautifyFonts.XamlFamily(BeautifyFonts.Resolve(t.Font))),
                FontSize = size,
                // 1.4.0：画布始终是浅色纸面，文字也按浅色显示（深色主题只压界面）。
                Foreground = new SolidColorBrush(InkTheme.Display(t.Color, false)),
                TextWrapping = TextWrapping.NoWrap,
                IsTextSelectionEnabled = false,

                // 行高钉成字号：不钉的话默认行高约 1.33 em，整行会往下掉三分之一字高
                LineHeight = size,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                IsHitTestVisible = false
            };

            // 量出真实宽高回填。存档里的 Width/Height 是按字号估的，换个字体能差两成，
            // 而橡皮的「点到第几个字」、套索的命中框、缩放的锚点全要用真实边框。
            block.Measure(new Windows.Foundation.Size(
                double.PositiveInfinity, double.PositiveInfinity));
            t.RenderWidth = block.DesiredSize.Width;
            t.RenderHeight = block.DesiredSize.Height;
            // 逐前缀量出差分 advance（含 kerning），给擦除/改字/套索命中使用。
            // 文字对象通常只有几个字到一行，n 次 Measure 远小于真实排版/识别的开销。
            try
            {
                var advances = new double[t.Text.Length];
                double previous = 0;
                for (var i = 0; i < t.Text.Length; i++)
                {
                    var probe = new TextBlock
                    {
                        Text = t.Text[..(i + 1)],
                        FontFamily = block.FontFamily,
                        FontSize = size,
                        LineHeight = size,
                        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        TextWrapping = TextWrapping.NoWrap
                    };
                    probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    var prefix = probe.DesiredSize.Width;
                    advances[i] = Math.Max(0, prefix - previous);
                    previous = prefix;
                }
                t.RenderAdvances = advances;
            }
            catch
            {
                t.RenderAdvances = null;
            }

            // 汉字在行框里略偏上（视觉中心约 45%），补 5% 字高把它压回中线
            Canvas.SetLeft(block, t.X);
            Canvas.SetTop(block, t.Y + size * 0.05);

            layer.Children.Add(block);
            page.TextNodes[t] = block;
        }
    }

    // ==================== 图片对象 ====================
    //
    // 图片不进墨迹层。墨迹是「一条条笔画」，图片是「一个可变换的对象」：
    // 混在一起的话，挪一下图片就得重建几百条笔画，还得把坐标一个个改掉。
    //
    // 现在每张图是 ImageLayer 里的一个 Grid，几何存在 ImageObject 上：
    //   中心点 + 未旋转尺寸 + 旋转角
    // 界面用 Canvas.Left/Top（= 中心减去半宽半高）+ RotateTransform 呈现，
    // 于是拖动只是改 X/Y，缩放改 W/H，旋转改 Angle，三者互不干扰。
    //
    // 交互全在视口的指针逻辑里做（见 OnViewportPressed 的 Image 分支）：
    // 图片工具下整页墨迹输入被摘掉，笔变成普通指针，事件才会正常到 XAML。

    /// <summary>当前选中的图片（没有则为 null）。</summary>
    private ImageObject? _selImage;

    /// <summary>选中的图片在哪一页。撤销、删除、重画外框都要用它。</summary>
    private PageView? _selImagePage;

    /// <summary>这次拖动动的是图身、某个角，还是旋转手柄。</summary>
    private ImageGrip _imgGrip = ImageGrip.None;

    private uint _imgPointerId;
    private bool _imgDragging;

    /// <summary>落笔点（页内 DIP）与拖动开始时的几何快照。
    /// 每一帧都从快照重算，不在上一帧结果上累加——那样缩放会越拖越飘。</summary>
    private Point _imgDownAt;
    private ImageObject? _imgSnapshot;

    private enum ImageGrip { None, Body, NW, NE, SE, SW, Rotate }

    /// <summary>缩放手柄的视觉半径（屏幕 DIP）。套索那个删除按钮也是按屏幕尺寸钉死的。</summary>
    private const double ImageHandleRadius = 9;

    /// <summary>把一页的图片对象重建成元素。插入、删除、撤销之后都要调一次。</summary>
    private void RenderImages(PageView page)
    {
        if (page.ImageLayer is not { } layer) return;

        layer.Children.Clear();
        page.ImageNodes.Clear();

        // 解码宽度按「这页显示宽度的两倍」封顶：一页 660 DIP，放大到 400% 也就 2600px，
        // 再大的原图（手机 4000px 照片）只是白占内存
        var decodeWidth = Math.Min(2600, Math.Max(320, (int)Math.Round(page.W * 2)));

        foreach (var image in page.Images)
        {
            if (image.W <= 1 || image.H <= 1) continue;

            var host = new Grid
            {
                Width = image.W,
                Height = image.H,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = image.Angle }
            };

            try
            {
                var path = image.FullPath;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    // DecodePixelWidth 必须在 Source 之前设，否则不生效
                    var source = new BitmapImage { DecodePixelWidth = decodeWidth };
                    source.UriSource = new Uri(path);
                    host.Children.Add(new Image { Source = source, Stretch = Stretch.Fill });
                }
            }
            catch
            {
                // 单张图坏了就空着，不影响其它图和笔迹
            }

            Canvas.SetLeft(host, image.X - image.W / 2);
            Canvas.SetTop(host, image.Y - image.H / 2);

            layer.Children.Add(host);
            page.ImageNodes[image] = host;
        }
    }

    /// <summary>几何变了之后同步这一个元素（不重建，拖动手感才跟得上）。</summary>
    private void UpdateImageElement(PageView page, ImageObject image)
    {
        if (!page.ImageNodes.TryGetValue(image, out var host)) return;

        host.Width = image.W;
        host.Height = image.H;
        Canvas.SetLeft(host, image.X - image.W / 2);
        Canvas.SetTop(host, image.Y - image.H / 2);

        if (host.RenderTransform is RotateTransform rotate) rotate.Angle = image.Angle;
        else host.RenderTransform = new RotateTransform { Angle = image.Angle };
    }

    // ---- 选中框 ----

    private Polygon? _imgSelFrame;
    private Ellipse? _imgSelRotate;
    private Line? _imgSelRotateLine;
    private readonly Ellipse[] _imgSelHandles = new Ellipse[4];

    /// <summary>
    /// 0.9.12：图片选中后再点一次才浮出来的删除按钮。
    /// 做成**纯视觉**元素（IsHitTestVisible=False），命中由 ImagePointerDown 按圆心+半径
    /// 判定，和四角手柄同一套路：既不用改 ImageEditLayer 的命中设置，也不会被
    /// ButtonBase 把笔指针吃掉（0.8.3 的老坑）。
    /// </summary>
    private Border? _imgDeleteButton;
    private bool _imgDeleteShown;
    private Point _imgDeleteCenter;
    private double _imgDeleteR;

    /// <summary>裁剪按钮：选中图片后常驻在图片外接矩形左上角外侧，点了弹裁剪面板。</summary>
    private Border? _imgCropButton;
    private Point _imgCropCenter;
    private double _imgCropR;
    private bool _imgCropDialogOpen;

    private void SelectImage(PageView page, ImageObject image)
    {
        _selImage = image;
        _selImagePage = page;
        BuildImageOverlay(page);
        UpdateImageOverlay();
    }

    private void DeselectImage()
    {
        _selImage = null;
        _selImagePage = null;

        foreach (var session in _sessions)
            foreach (var page in session.Pages)
            {
                page.ImageEditLayer?.Children.Clear();
                if (page.ImageEditLayer is { } layer)
                    layer.Visibility = Visibility.Collapsed;
            }

        _imgSelFrame = null;
        _imgSelRotate = null;
        _imgSelRotateLine = null;
        _imgDeleteButton = null;
        _imgDeleteShown = false;
        _imgCropButton = null;
        Array.Clear(_imgSelHandles);
    }

    /// <summary>按当前缩放建出外框与手柄。手柄尺寸要除以缩放，才能在屏幕上永远一样大。</summary>
    private void BuildImageOverlay(PageView page)
    {
        if (page.ImageEditLayer is not { } layer) return;

        layer.Children.Clear();

        var accent = Res("Accent");

        _imgSelFrame = new Polygon
        {
            Stroke = accent,
            StrokeThickness = 1.5,
            StrokeDashArray = [4, 3],
            IsHitTestVisible = false
        };
        layer.Children.Add(_imgSelFrame);

        for (var i = 0; i < 4; i++)
        {
            var dot = new Ellipse
            {
                Fill = Res("Surface"),
                Stroke = accent,
                StrokeThickness = 2,
                IsHitTestVisible = false
            };
            _imgSelHandles[i] = dot;
            layer.Children.Add(dot);
        }

        // 旋转手柄：顶部圆点 + 一根连线，和四角手柄一眼能区分
        _imgSelRotateLine = new Line { Stroke = accent, StrokeThickness = 1.5, IsHitTestVisible = false };
        _imgSelRotate = new Ellipse
        {
            Fill = accent,
            Stroke = Res("Surface"),
            StrokeThickness = 2,
            IsHitTestVisible = false
        };

        layer.Children.Add(_imgSelRotateLine);
        layer.Children.Add(_imgSelRotate);

        // 删除按钮：和套索那个圆形垃圾桶同一套外观，尺寸按屏幕 DIP 除以 zoom
        var z = _zoom > 0 ? _zoom : 1;
        var fit = 26 / z;
        _imgDeleteButton = new Border
        {
            Width = fit,
            Height = fit,
            CornerRadius = new CornerRadius(fit / 2),
            Background = Res("Surface"),
            BorderBrush = accent,
            BorderThickness = new Thickness(1.4 / z),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = new FontIcon
            {
                Glyph = "\uF34D",          // delete_24
                FontSize = 13 / z,
                FontFamily = IconFontFamily,
                Foreground = accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTipService.SetToolTip(_imgDeleteButton, "删除这张图片");
        layer.Children.Add(_imgDeleteButton);

        // 裁剪按钮：和删除按钮同一套圆形外观，钉在左上角外侧
        _imgCropButton = new Border
        {
            Width = fit,
            Height = fit,
            CornerRadius = new CornerRadius(fit / 2),
            Background = Res("Surface"),
            BorderBrush = accent,
            BorderThickness = new Thickness(1.4 / z),
            IsHitTestVisible = false,
            Visibility = Visibility.Visible,
            Child = new FontIcon
            {
                Glyph = "\uF331",          // crop_24
                FontSize = 13 / z,
                FontFamily = IconFontFamily,
                Foreground = accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTipService.SetToolTip(_imgCropButton, "裁剪图片");
        layer.Children.Add(_imgCropButton);

        layer.Visibility = Visibility.Visible;
    }

    /// <summary>把外框、四个角柄、旋转柄摆到当前几何上。拖动每一帧、缩放变化时都要调。</summary>
    private void UpdateImageOverlay()
    {
        if (_selImage is not { } image) return;
        if (_imgSelFrame is null) return;

        var zoom = _zoom > 0 ? _zoom : 1;
        var radius = ImageHandleRadius / zoom;

        var corners = new Point[4];
        for (var i = 0; i < 4; i++) corners[i] = image.Corner(i);

        var points = new PointCollection();
        foreach (var c in corners) points.Add(c);
        _imgSelFrame.Points = points;

        for (var i = 0; i < 4; i++)
        {
            var dot = _imgSelHandles[i];
            if (dot is null) continue;

            dot.Width = dot.Height = radius * 2;
            Canvas.SetLeft(dot, corners[i].X - radius);
            Canvas.SetTop(dot, corners[i].Y - radius);
        }

        // 上边中点往外推一段 = 旋转手柄的位置（方向跟着图片转）
        var topMid = new Point((corners[0].X + corners[1].X) / 2, (corners[0].Y + corners[1].Y) / 2);
        var (dx, dy) = ImageObject.Rotate(0, -1, image.Angle);
        var offset = radius * 2 + 22 / zoom;
        var knob = new Point(topMid.X + dx * offset, topMid.Y + dy * offset);

        if (_imgSelRotateLine is { } line)
        {
            line.X1 = topMid.X;
            line.Y1 = topMid.Y;
            line.X2 = knob.X;
            line.Y2 = knob.Y;
        }

        if (_imgSelRotate is { } rotate)
        {
            rotate.Width = rotate.Height = radius * 2;
            Canvas.SetLeft(rotate, knob.X - radius);
            Canvas.SetTop(rotate, knob.Y - radius);
        }

        // 删除按钮钉在图片外接矩形的右上角外侧；图片贴页边时夹回页内，别跑到纸外点不到
        if (_imgDeleteButton is { } del)
        {
            var dr = 13 / zoom;
            _imgDeleteR = dr;

            var maxX = double.MinValue;
            var minY = double.MaxValue;
            foreach (var c in corners)
            {
                maxX = Math.Max(maxX, c.X);
                minY = Math.Min(minY, c.Y);
            }

            var cx = maxX + dr * 0.15;
            var cy = minY - dr * 0.15;
            if (_selImagePage is { } owner)
            {
                cx = Math.Clamp(cx, dr, Math.Max(dr, owner.W - dr));
                cy = Math.Clamp(cy, dr, Math.Max(dr, owner.H - dr));
            }
            _imgDeleteCenter = new Point(cx, cy);

            del.Width = del.Height = dr * 2;
            del.CornerRadius = new CornerRadius(dr);
            del.BorderThickness = new Thickness(1.4 / zoom);
            if (del.Child is FontIcon icon) icon.FontSize = 13 / zoom;
            del.Visibility = _imgDeleteShown ? Visibility.Visible : Visibility.Collapsed;

            Canvas.SetLeft(del, cx - dr);
            Canvas.SetTop(del, cy - dr);
        }

        if (_imgCropButton is { } crop)
        {
            var cr = 13 / zoom;
            _imgCropR = cr;

            var minX = double.MaxValue;
            var minY = double.MaxValue;
            foreach (var c in corners)
            {
                minX = Math.Min(minX, c.X);
                minY = Math.Min(minY, c.Y);
            }

            var cx = minX - cr * 0.15;
            var cy = minY - cr * 0.15;
            if (_selImagePage is { } owner)
            {
                cx = Math.Clamp(cx, cr, Math.Max(cr, owner.W - cr));
                cy = Math.Clamp(cy, cr, Math.Max(cr, owner.H - cr));
            }
            _imgCropCenter = new Point(cx, cy);

            crop.Width = crop.Height = cr * 2;
            crop.CornerRadius = new CornerRadius(cr);
            crop.BorderThickness = new Thickness(1.4 / zoom);
            if (crop.Child is FontIcon icon) icon.FontSize = 13 / zoom;
            crop.Visibility = Visibility.Visible;

            Canvas.SetLeft(crop, cx - cr);
            Canvas.SetTop(crop, cy - cr);
        }
    }

    /// <summary>工具切换：离开图片工具就把选中收掉，外框留着也没法操作了。</summary>
    private void SyncImageLayers()
    {
        if (_active is null) return;

        foreach (var page in _active.Pages)
        {
            if (page.ImageEditLayer is not { } layer) continue;

            var on = _tool == ToolKind.Image && _selImage is not null && ReferenceEquals(page, _selImagePage);
            layer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ---- 命中与拖动 ----

    /// <summary>点在弹出的删除按钮上了吗（页内坐标，方形容差，和四角手柄一致）。</summary>
    private bool HitImageDeleteButton(Point local)
    {
        if (!_imgDeleteShown || _imgDeleteButton is null) return false;
        var zoom = _zoom > 0 ? _zoom : 1;
        var reach = _imgDeleteR + 4 / zoom;
        return Math.Abs(local.X - _imgDeleteCenter.X) <= reach
               && Math.Abs(local.Y - _imgDeleteCenter.Y) <= reach;
    }

    private bool HitImageCropButton(Point local)
    {
        if (_imgCropButton is null) return false;
        var zoom = _zoom > 0 ? _zoom : 1;
        var reach = _imgCropR + 4 / zoom;
        return Math.Abs(local.X - _imgCropCenter.X) <= reach
               && Math.Abs(local.Y - _imgCropCenter.Y) <= reach;
    }

    /// <summary>点在这只手柄上吗。返回 None 表示没点到手柄。</summary>
    private ImageGrip HitImageGrip(ImageObject image, Point local, double zoom)
    {
        var reach = (ImageHandleRadius + 6) / zoom;

        for (var i = 0; i < 4; i++)
        {
            var c = image.Corner(i);
            if (Math.Abs(local.X - c.X) <= reach && Math.Abs(local.Y - c.Y) <= reach)
                return i switch { 0 => ImageGrip.NW, 1 => ImageGrip.NE, 2 => ImageGrip.SE, _ => ImageGrip.SW };
        }

        // 旋转柄：算出来的位置和画出来的保持一致，否则点了没反应
        var topMid = new Point((image.Corner(0).X + image.Corner(1).X) / 2,
                               (image.Corner(0).Y + image.Corner(1).Y) / 2);
        var (dx, dy) = ImageObject.Rotate(0, -1, image.Angle);
        var offset = ImageHandleRadius * 2 / zoom + 22 / zoom;
        var knob = new Point(topMid.X + dx * offset, topMid.Y + dy * offset);

        if (Math.Abs(local.X - knob.X) <= reach && Math.Abs(local.Y - knob.Y) <= reach)
            return ImageGrip.Rotate;

        return ImageGrip.None;
    }

    /// <summary>视口坐标 → 页内坐标。必须走 TransformToVisual：页面还叠了缩放和平移。</summary>
    private Point ToPagePoint(PageView page, Point view)
    {
        try { return Viewport.TransformToVisual(page.Frame).TransformPoint(view); }
        catch { return view; }
    }

    /// <summary>页内坐标 → 视口坐标（自检用：假的指针事件也得给视口坐标）。</summary>
    private Point ToViewPoint(PageView page, Point local)
    {
        try { return page.Frame.TransformToVisual(Viewport).TransformPoint(local); }
        catch { return local; }
    }

    /// <summary>
    /// 图片工具下落笔。返回 true 表示这次按下被消费掉了。
    /// <para>
    /// <paramref name="requireHit"/>=true 时「没按到图」直接返回 false，交给调用方继续处理。
    /// 手指必须这样：按在空白处是想滚页面，不能因为「反正吃掉」就滚不动了。
    /// </para>
    /// </summary>
    private bool ImagePointerDown(Point view, uint pointerId, bool requireHit = false)
    {
        if (_active is not { } session) return false;

        PageView? page = null;
        foreach (var p in session.Pages)
        {
            if (PosInFrame(p, view)) { page = p; break; }
        }

        if (page is null)
        {
            if (requireHit) return false;

            // 点在纸外：取消选中，但仍吃掉这次按下，别让它变成滚动
            DeselectImage();
            return true;
        }

        var local = ToPagePoint(page, view);
        var zoom = _zoom > 0 ? _zoom : 1;

        // 裁剪按钮：选中图片后常驻，命中就弹裁剪面板并吃掉这次按下，不能变成拖图
        if (HitImageCropButton(local))
        {
            _imgDragging = false;
            _ = OpenImageCropAsync();
            return true;
        }

        // 0.9.12：弹出的删除按钮优先于一切。命中就删图并吃掉这次按下，
        // 不然会被当成拖图身、或者更糟——当成角手柄开始缩放。
        if (HitImageDeleteButton(local))
        {
            DeleteSelectedImage();
            return true;
        }

        // 手柄优先：选中的图角上那几个点，永远比图身好点
        if (_selImage is { } current && ReferenceEquals(page, _selImagePage))
        {
            var grip = HitImageGrip(current, local, zoom);
            if (grip != ImageGrip.None)
            {
                BeginImageDrag(page, current, grip, local, pointerId);
                return true;
            }
        }

        // 从后往前找（后插入的盖在上面），命中就选中并开始拖
        for (var i = page.Images.Count - 1; i >= 0; i--)
        {
            var image = page.Images[i];
            if (image.HitTest(local.X, local.Y))
            {
                var already = _selImage is { } cur && ReferenceEquals(cur, image)
                              && ReferenceEquals(page, _selImagePage);
                if (already)
                {
                    // 0.9.12：选中状态下再次点击 → 浮出删除按钮
                    _imgDeleteShown = true;
                }
                else
                {
                    SelectImage(page, image);
                    _imgDeleteShown = false;
                }

                BeginImageDrag(page, image, ImageGrip.Body, local, pointerId);
                UpdateImageOverlay();
                return true;
            }
        }

        if (requireHit) return false;

        DeselectImage();
        return true;
    }

    private void BeginImageDrag(PageView page, ImageObject image, ImageGrip grip, Point local, uint pointerId)
    {
        _selImage = image;
        _selImagePage = page;
        _imgGrip = grip;
        _imgPointerId = pointerId;
        _imgDragging = true;
        _imgDownAt = local;
        _imgSnapshot = image.Clone();

        _writingDown = false;
        UpdateImageOverlay();
    }

    private void ImagePointerMove(Point view)
    {
        if (!_imgDragging) return;
        if (_selImage is not { } image) return;
        if (_selImagePage is not { } page) return;
        if (_imgSnapshot is not { } snap) return;

        var local = ToPagePoint(page, view);

        switch (_imgGrip)
        {
            case ImageGrip.Body:
                image.X = snap.X + (local.X - _imgDownAt.X);
                image.Y = snap.Y + (local.Y - _imgDownAt.Y);
                break;

            case ImageGrip.NW:
            case ImageGrip.NE:
            case ImageGrip.SE:
            case ImageGrip.SW:
                ResizeImage(image, snap, local, _imgGrip);
                break;

            case ImageGrip.Rotate:
                var a0 = Math.Atan2(_imgDownAt.Y - snap.Y, _imgDownAt.X - snap.X);
                var a1 = Math.Atan2(local.Y - snap.Y, local.X - snap.X);
                image.Angle = NormalizeAngle(snap.Angle + (a1 - a0) * 180 / Math.PI);
                break;

            default:
                return;
        }

        UpdateImageElement(page, image);
        UpdateImageOverlay();
    }

    /// <summary>
    /// 拖角缩放：对角那个角钉住不动，按比例放大缩小（图片不按比例会拉变形）。
    /// 整个过程以拖动开始时的快照为基准，所以来回拖不会积累误差。
    /// </summary>
    private static void ResizeImage(ImageObject image, ImageObject snap, Point local, ImageGrip grip)
    {
        var sx = grip is ImageGrip.NW or ImageGrip.SW ? -1 : 1;
        var sy = grip is ImageGrip.NW or ImageGrip.NE ? -1 : 1;

        var (u, v) = snap.ToLocal(local.X, local.Y);

        var fixedU = -sx * snap.W / 2;
        var fixedV = -sy * snap.H / 2;

        var wantW = Math.Abs(u - fixedU);
        var wantH = Math.Abs(v - fixedV);

        var scale = Math.Max(wantW / Math.Max(1, snap.W), wantH / Math.Max(1, snap.H));

        // 下限 24 DIP：拖过头会让图缩成一条线，之后就再也抓不住了
        var minScale = 24 / Math.Max(1, Math.Max(snap.W, snap.H));
        scale = Math.Clamp(scale, Math.Min(1, minScale), 40);

        var w = Math.Max(24, snap.W * scale);
        var h = Math.Max(24, snap.H * scale);

        // 新中心 = 钉住的角 + 半个新尺寸，方向朝着被拖的那个角
        var cu = fixedU + sx * w / 2;
        var cv = fixedV + sy * h / 2;
        var (dx, dy) = ImageObject.Rotate(cu, cv, snap.Angle);

        image.W = w;
        image.H = h;
        image.X = snap.X + dx;
        image.Y = snap.Y + dy;
    }

    private void ImagePointerUp(uint pointerId)
    {
        if (!_imgDragging || pointerId != _imgPointerId) return;

        _imgDragging = false;
        _imgGrip = ImageGrip.None;

        if (_selImage is { } image && _selImagePage is { } page && _imgSnapshot is { } snap)
        {
            // 点一下只是选中，不该产生一步撤销
            if (!SameImageGeometry(snap, image))
            {
                Record(new UndoStep
                {
                    Page = page.Index,
                    ImageChanges = [new ImageChange(image, snap.Clone(), image.Clone())]
                });
                MarkDirty(page.Index);
            }

            UpdateImageElement(page, image);
            UpdateImageOverlay();
        }

        _imgSnapshot = null;
    }

    private static bool SameImageGeometry(ImageObject a, ImageObject b) =>
        Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01 &&
        Math.Abs(a.W - b.W) < 0.01 && Math.Abs(a.H - b.H) < 0.01 &&
        Math.Abs(a.Angle - b.Angle) < 0.01;

    private static double NormalizeAngle(double angle)
    {
        angle %= 360;
        if (angle < 0) angle += 360;
        return angle;
    }

    // ---- 插入 / 删除 ----

    /// <summary>按下这一下之前，图片按钮是不是已经选中了：区分「第一次点」和「再点一次」。</summary>
    private bool _imageToolPressedWasChecked;

    /// <summary>
    /// ButtonBase 会吞掉 PointerPressed，XAML 里挂属性收不到；必须像图形按钮那样
    /// 在 MainWindow.xaml.cs 用 AddHandler(handledEventsToo:true) 接住（0.8.3 的坑）。
    /// Click 触发时 RadioButton 早把自己设成 Checked，只有按下瞬间读到的是旧状态。
    /// </summary>
    private void ImageTool_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _imageToolPressedWasChecked = ToolImage.IsChecked == true;
    }

    /// <summary>
    /// 图片按钮：没选中时点一下 = 选中图片工具（拖 / 缩 / 转已有图片）；
    /// 已选中时再点 = 直接弹文件选择框插图片。0.9.12 起工具栏不再放
    /// 「插入图片」文字按钮，入口就是这一枚图标；Ctrl+I 仍可直接插图片。
    /// </summary>
    private async void ImageTool_Click(object sender, RoutedEventArgs e)
    {
        var pressedWasChecked = _imageToolPressedWasChecked;
        _imageToolPressedWasChecked = false;   // 用一次就清，键盘激活不会捡到陈旧值
        if (!_uiReady || !pressedWasChecked) return;
        await PickAndInsertImageAsync();
    }

    private async Task PickAndInsertImageAsync()
    {
        if (_active is null || _busy) return;

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            ViewMode = PickerViewMode.Thumbnail
        };

        // 只列系统图像解码器认得的格式。webp 在部分机器上没有解码器，
        // 列出来就是「选了却没反应」，不如不给选。
        foreach (var ext in NoteImageExtensions)
            picker.FileTypeFilter.Add(ext);

        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        await InsertImageAsync(file.Path);
    }

    /// <summary>
    /// 能插进笔记的图片扩展名。
    /// 「插入图片」的文件选择框和「拖进画布」共用这一份，别写两处——
    /// 一处能选、一处拖不进来，用户只会觉得拖放坏了。
    /// </summary>
    internal static readonly string[] NoteImageExtensions =
        [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"];

    /// <summary>扩展名是不是能插进笔记的图片（拖放时用来筛掉 pdf / docx 之类）。</summary>
    internal static bool IsNoteImage(string path) =>
        NoteImageExtensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>把一张图插到当前页（供按钮与命令行自检共用）。</summary>
    public Task InsertImageAsync(string sourcePath) => InsertImageCoreAsync(sourcePath, null, null);

    /// <summary>
    /// 把一张图插到指定页的指定位置（拖放用）。<paramref name="center"/> 是页内 DIP，
    /// 也是图片的中心点；拖到灰底上、没落到任何一页时调用方传 null 的那个重载。
    /// </summary>
    private Task InsertImageAsync(string sourcePath, PageView targetPage, Point center) =>
        InsertImageCoreAsync(sourcePath, targetPage, center);

    private async Task InsertImageCoreAsync(string sourcePath, PageView? targetPage, Point? center)
    {
        if (_active is not { } session || session.Pages.Count == 0) return;

        // 插入后立刻是可操作状态：不用再去点一次图片工具
        if (_tool != ToolKind.Image && ToolImage is not null) ToolImage.IsChecked = true;

        PageView? page = targetPage;
        if (page is null || !session.Pages.Contains(page))
            page = PageOf(_pageIndex) ?? session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];

        var (naturalW, naturalH) = await Task.Run(() => ImageLibrary.Measure(sourcePath));

        string fileName;
        try
        {
            fileName = ImageLibrary.Import(session.Entry.Id, sourcePath);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("插入图片失败", ex.Message);
            return;
        }

        var image = new ImageObject
        {
            File = fileName,
            NoteId = session.Entry.Id,
            NaturalW = naturalW,
            NaturalH = naturalH
        };

        FitImageOnPage(image, page, naturalW, naturalH, center);

        page.Images.Add(image);
        RenderImages(page);

        SelectImage(page, image);
        Record(new UndoStep
        {
            Page = page.Index,
            ImageChanges = [new ImageChange(image, null, image.Clone())]
        });
        MarkDirty(page.Index);
    }

    /// <summary>
    /// 给新插入的图定个合适的初始大小和位置：最多占页面七成。
    /// 位置默认落在当前视野中心（点「插入图片」的老行为）；
    /// 拖进来的时候 <paramref name="dropCenter"/> 给的是落点（页内 DIP），图就以落点为中心出现。
    /// </summary>
    private void FitImageOnPage(
        ImageObject image, PageView page, int naturalW, int naturalH, Point? dropCenter = null)
    {
        var maxW = page.W * 0.7;
        var maxH = page.H * 0.7;

        double w, h;
        if (naturalW > 0 && naturalH > 0)
        {
            w = Math.Min(naturalW, maxW);
            h = w * naturalH / naturalW;

            if (h > maxH)
            {
                h = maxH;
                w = h * naturalW / naturalH;
            }
        }
        else
        {
            // 量不出尺寸（少见解码器）：给个 4:3 的框，用户自己拖大小
            w = maxW;
            h = Math.Min(maxH, w * 0.75);
        }

        image.W = Math.Max(40, w);
        image.H = Math.Max(40, h);

        // 落了点就按落点摆；没落点（点按钮插入）就退到视野中心，视野不在这一页再用页中心。
        Point local;
        if (dropCenter is { } drop)
        {
            local = drop;
        }
        else
        {
            var center = new Point(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2);
            local = ToPagePoint(page, center);

            if (local.X < 0 || local.Y < 0 || local.X > page.W || local.Y > page.H)
                local = new Point(page.W / 2, page.H / 2);
        }

        image.X = Math.Clamp(local.X, image.W / 2, Math.Max(image.W / 2, page.W - image.W / 2));
        image.Y = Math.Clamp(local.Y, image.H / 2, Math.Max(image.H / 2, page.H - image.H / 2));
    }

    /// <summary>删除选中的图片（Delete 键与图片工具都用它）。</summary>
    private void DeleteSelectedImage()
    {
        if (_selImage is not { } image || _selImagePage is not { } page) return;
        if (_active is not { } session || !session.Pages.Contains(page)) return;

        page.Images.Remove(image);
        page.ImageNodes.Remove(image);
        RenderImages(page);

        Record(new UndoStep
        {
            Page = page.Index,
            ImageChanges = [new ImageChange(image, image.Clone(), null)]
        });

        DeselectImage();
        MarkDirty(page.Index);
    }

    /// <summary>
    /// 裁剪选中的图片：弹面板框选 → 按像素裁出新文件 → 换文件名并按裁剪比例重算几何。
    ///
    /// <para>图片可能已经旋转过：裁剪框是在「未旋转的图」上框的，所以新中心要按图片自己的
    /// 旋转角转回页面坐标；旋转角本身不变。旧文件不删 —— 撤销栈里还留着它的文件名，
    /// 撤销时 <see cref="ImageObject.CopyFrom"/> 会把文件名和几何一起换回去。</para>
    /// </summary>
    private async Task OpenImageCropAsync()
    {
        if (_imgCropDialogOpen) return;
        if (_selImage is not { } image || _selImagePage is not { } page) return;
        if (_active is not { } session || !session.Pages.Contains(page)) return;
        if (string.IsNullOrEmpty(image.FullPath) || !File.Exists(image.FullPath))
        {
            await ShowMessageAsync("裁剪失败", "找不到这张图片的原始文件。");
            return;
        }

        _imgCropDialogOpen = true;
        try
        {
            var nw = image.NaturalW;
            var nh = image.NaturalH;
            if (nw <= 0 || nh <= 0)
            {
                var (mw, mh) = await Task.Run(() => ImageLibrary.Measure(image.FullPath));
                if (mw > 0 && mh > 0)
                {
                    nw = mw;
                    nh = mh;
                    image.NaturalW = nw;
                    image.NaturalH = nh;
                }
            }
            if (nw <= 0 || nh <= 0)
            {
                await ShowMessageAsync("裁剪失败", "量不出这张图片的尺寸，可能格式不受支持。");
                return;
            }

            var rect = await ImageCropDialog.ShowAsync(Root.XamlRoot, image.FullPath, nw, nh);
            if (rect is not { } crop) return;
            if (crop.X == 0 && crop.Y == 0 && crop.W >= nw && crop.H >= nh) return;

            await ApplyImageCropAsync(session, page, image, crop.X, crop.Y, crop.W, crop.H, nw, nh);
        }
        finally
        {
            _imgCropDialogOpen = false;
        }
    }

    /// <summary>
    /// 把一次裁剪真正落到页面上：后台裁出新文件 → 换 File 并按比例重算几何 → 重建元素 / 记撤销。
    /// 单独拆出来是多给自检一个不用开弹窗的入口（<see cref="ImageProbeForTestAsync"/>）。
    /// </summary>
    private async Task<bool> ApplyImageCropAsync(
        EditorSession session, PageView page, ImageObject image,
        int cropX, int cropY, int cropW, int cropH, int nw, int nh)
    {
        // 弹窗期间页面可能切走 / 图片被删 / 被撤销：对象还在原页上才算数
        if (_active is not { } now || !ReferenceEquals(now, session)
            || !session.Pages.Contains(page) || !page.Images.Contains(image)) return false;

        var before = image.Clone();
        string newFile;
        try
        {
            newFile = await Task.Run(() => ImageLibrary.Crop(
                session.Entry.Id, before.File, cropX, cropY, cropW, cropH));
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("裁剪失败", ex.Message);
            return false;
        }

        // 后台裁剪期间状态又可能变了，再核一次
        if (_active is not { } after || !ReferenceEquals(after, session)
            || !session.Pages.Contains(page) || !page.Images.Contains(image)) return false;

        var fx = cropW / (double)nw;
        var fy = cropH / (double)nh;
        var centerFx = (cropX + cropW / 2.0) / nw;
        var centerFy = (cropY + cropH / 2.0) / nh;
        var (dx, dy) = ImageObject.Rotate(
            (centerFx - 0.5) * before.W,
            (centerFy - 0.5) * before.H,
            before.Angle);

        image.File = newFile;
        image.NaturalW = cropW;
        image.NaturalH = cropH;
        image.W = Math.Max(1, before.W * fx);
        image.H = Math.Max(1, before.H * fy);
        image.X = before.X + dx;
        image.Y = before.Y + dy;

        _imgDeleteShown = false;
        RenderImages(page);
        if (ReferenceEquals(_selImage, image) && ReferenceEquals(_selImagePage, page))
            SelectImage(page, image);
        else
            UpdateImageOverlay();

        Record(new UndoStep
        {
            Page = page.Index,
            ImageChanges = [new ImageChange(image, before, image.Clone())]
        });
        MarkDirty(page.Index);
        return true;
    }

    // ==================== 美化 → 手写：还原 ====================

    /// <summary>
    /// 把这一页的美化文字还原成手写笔迹。
    ///
    /// 原笔迹是美化时备份进 <see cref="TextObject.Strokes"/> 的（ISF），
    /// 所以这一步不依赖撤销栈——存盘几天之后再想改回手写也做得到。
    /// 老存档里那些只存了文字、没存笔迹的，会跳过并报出来（还原不了就是还原不了，
    /// 不能假装删掉）。
    /// </summary>
    /// <param name="targets">
    /// 0.9.41：只还原这几个文字对象（套索圈中的）。传 null = 整页还原，
    /// 也就是菜单里「还原为手写」的老行为。个别字美化得不对时，圈住它
    /// 还原这一块就够了，不必把整页满意的行一起退回手写。
    /// </param>
    /// <returns>还原了几行。</returns>
    private async Task<int> RestorePageTextsAsync(
        PageView page, IReadOnlyCollection<TextObject>? targets = null)
    {
        if (_active is not { } session || !session.Pages.Contains(page)) return 0;
        if (page.Texts.Count == 0) return 0;

        HashSet<TextObject>? picked = targets is null ? null : [.. targets];
        var list = picked is null
            ? page.Texts.ToArray()
            : page.Texts.Where(picked.Contains).ToArray();
        if (list.Length == 0) return 0;

        // 还原是「改回手写」的明确意图：正在跑的分析要作废，否则字刚落回笔迹又被打回文字
        _beautifyTimer?.Stop();
        _beautifyPage = null;
        _beautifyEpoch++;

        if (page.Container is null) await EnsurePageInkAsync(session, page);
        if (page.Container is not { } container) return 0;

        var restored = new List<InkStroke>();
        var done = new List<TextObject>();
        var skipped = 0;

        foreach (var text in list)
        {
            if (text.Strokes is not { Length: > 0 } isf)
            {
                skipped++;
                continue;
            }

            try
            {
                var temp = new Windows.UI.Input.Inking.InkStrokeContainer();
                await InkSerializer.LoadAsync(temp, isf);

                // ISF 解出来的虽然是全新对象，仍然统一重建一遍：
                // DeleteSelected 过的对象加不回容器这个坑已经吃过一次，不再赌
                foreach (var stroke in temp.GetStrokes())
                {
                    if (RebuildStroke(stroke) is not { } one) continue;
                    // 备份里可能是旧版本深色主题留下的暖白笔迹；画布固定浅色，统一归一回墨色。
                    var attr = CopyAttributes(one);
                    attr.Color = InkTheme.Display(attr.Color, false);
                    var builder = new Windows.UI.Input.Inking.InkStrokeBuilder();
                    builder.SetDefaultDrawingAttributes(attr);
                    var themed = builder.CreateStrokeFromInkPoints(
                        one.GetInkPoints(), System.Numerics.Matrix3x2.Identity);
                    restored.Add(themed);
                }

                done.Add(text);
            }
            catch (Exception ex)
            {
                InkProbe.Log($"RESTORE fail '{text.Text}' {ex.Message}");
                skipped++;
            }
        }

        if (done.Count == 0) return 0;

        if (restored.Count > 0)
        {
            container.AddStrokes(restored);

            // 这几行是用户明确要回手写的，自动美化别再碰它们
            foreach (var stroke in restored) page.RestoredIds.Add(stroke.Id);
        }

        foreach (var text in done) page.Texts.Remove(text);
        RenderTexts(page);

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = page.Index,
                Added = restored,
                TextRemoved = done
            });
        }

        MarkDirty(page.Index);

        InkProbe.Log($"RESTORE page={page.Index} texts={done.Count} "
                     + $"strokes={restored.Count} skipped={skipped}");

        SyncRestoreButton();

        return done.Count;
    }

    /// <summary>「还原为手写」入口（工具按钮已收进字体美化菜单，这里保留给事件与自检）。</summary>
    private async void RestoreTexts_Click(object sender, RoutedEventArgs e) => await RestoreTextsAsync();

    /// <summary>把当前页所有美化文字改回原笔迹。</summary>
    private async Task RestoreTextsAsync()
    {
        if (_active is not { } session || session.Pages.Count == 0) return;

        var page = session.Pages[Math.Clamp(session.PageIndex, 0, session.Pages.Count - 1)];
        if (page.Texts.Count == 0) return;

        var hasBackup = page.Texts.Count(t => t.Strokes is { Length: > 0 });
        if (hasBackup == 0)
        {
            await ShowMessageAsync("还原为手写",
                "这一页的美化文字没有留存原笔迹（是较早版本美化的），无法还原。");
            return;
        }

        var confirm = new FocusDialog
        {
            Title = "还原为手写",
            Content = hasBackup < page.Texts.Count
                ? $"这一页有 {page.Texts.Count} 行美化文字，其中 {hasBackup} 行能还原成原笔迹，"
                  + "另外几行是较早版本美化的、没有留存笔迹，会保持现状。继续吗？"
                : $"把这一页 {hasBackup} 行美化文字都还原成原来的手写笔迹？",
            PrimaryButtonText = "还原",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(confirm);
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        var count = await RestorePageTextsAsync(page);
        InkProbe.Log($"RESTORE-UI page={page.Index} done={count}");
    }

    /// <summary>
    /// 当前页有没有「留存了原笔迹」的美化文字（也就是能不能还原成手写）。
    /// 工具栏已经没有独立的还原按钮了，这个状态是给字体美化菜单里的
    /// 「还原为手写」项做灰显用的。
    /// </summary>
    private void SyncRestoreButton()
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            _canRestoreTexts = false;
            return;
        }

        var page = session.Pages[Math.Clamp(session.PageIndex, 0, session.Pages.Count - 1)];
        _canRestoreTexts = page.Texts.Any(t => t.Strokes is { Length: > 0 });
    }

    // ==================== 橡皮（程序接管） ====================
    //
    // 为什么不再用系统的 Erasing 模式：它只认识 InkStroke。
    // 美化后的文字是页面上的 TextBlock（TextObject），笔在字上划过系统什么都不会擦；
    // 而且 Erasing 模式下笔被 InkPresenter 独占，XAML 收不到指针，
    // 想给 TextBlock 挂 PointerPressed 补一发都做不到（实测日志里一条 TEXT erased 都没有）。
    //
    // 现在的做法：橡皮期间把整页的笔输入摘掉（InputDeviceTypes/Mode 都是 None），
    // 笔变成普通指针走 XAML 路由，由视口按「橡皮圆 vs 笔迹/文字框」判定，
    // 一次手势的全部删除合成一步撤销。
    //
    // 仍然只认笔：鼠标不参与书写也不参与擦除（用户明确要求）。

    /// <summary>
    /// 橡皮半径（页内 DIP）。0.9.121 起有自己独立的四档（见 MainWindow.EraserSize.cs），
    /// 不再跟着笔尖宽度走：擦坐标系这种小图形要细橡皮，擦整片草稿要超粗橡皮，
    /// 两者差别很大，共用笔的档位永远顾此失彼。
    /// </summary>
    private double EraserRadius => _eraserRadius;

    private bool _erasing;
    private uint _erasePointerId;
    private PageView? _erasePage;
    private Windows.Foundation.Point _eraseLastView;

    /// <summary>
    /// 这次手势只擦文字、不碰笔迹（笔尾橡皮）。
    ///
    /// 笔尾的擦除由系统自己做（InkPresenter 直连墨水线程，笔迹是它擦的），
    /// 我们只补上系统不认识的那部分：美化后的文字是 TextBlock，InkPresenter 看都不看。
    /// 两边都删同一笔的话，撤销里会出现两条指向同一笔的记录。
    /// </summary>
    private bool _eraseTextsOnly;

    private readonly List<InkStroke> _eraseStrokes = [];
    private readonly List<TextObject> _eraseTexts = [];

    /// <summary>
    /// 逐字擦字时**新生成**的那些残段。撤销要把它们删掉、把原行放回去，
    /// 所以和 <see cref="_eraseTexts"/>（被替换掉的原行）成对记录。
    /// </summary>
    private readonly List<TextObject> _eraseTextAdded = [];

    /// <summary>橡皮按下：找出手指/笔下面那一页，擦第一下。</summary>
    private bool BeginErase(Windows.Foundation.Point viewPoint, uint pointerId, bool textsOnly = false)
    {
        if (_active is null) return false;
        if (HitPageAt(viewPoint) is not { } target) return false;

        _erasing = true;
        _eraseTextsOnly = textsOnly;
        _erasePointerId = pointerId;
        _erasePage = target.Page;
        _eraseLastView = viewPoint;
        _eraseStrokes.Clear();
        _eraseTexts.Clear();
        _eraseTextAdded.Clear();

        EraseAt(target.Page, viewPoint);
        return true;
    }

    /// <summary>
    /// 橡皮移动：两个事件点之间插值补点，划快了也不漏擦。
    /// 1.2.13 性能优化：view→page 的变换矩阵只算一次（原来每个插值点都算一遍，
    /// 120Hz 快速擦除时每秒几千次 TransformToVisual，这是卡顿主因）；步长放宽到
    /// 一个橡皮半径（圆是实心的，半径步长有 50% 重叠，绝不会漏缝），上限 48→16。
    /// </summary>
    private void EraseAlong(Windows.Foundation.Point viewPoint)
    {
        if (!_erasing || _erasePage is not { } page) return;

        // 变换只取一次，下面所有插值点共用
        Microsoft.UI.Xaml.Media.GeneralTransform toPage;
        try { toPage = Viewport.TransformToVisual(page.Frame); }
        catch { return; }

        var dx = viewPoint.X - _eraseLastView.X;
        var dy = viewPoint.Y - _eraseLastView.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);

        // 步长一个半径：相邻两圆重叠一半，快速划过也不会留下没擦到的缝
        var step = Math.Max(6, EraserRadius);
        var count = Math.Clamp((int)Math.Ceiling(distance / step), 1, 16);

        for (var i = 1; i <= count; i++)
        {
            var t = (double)i / count;
            var local = toPage.TransformPoint(new Windows.Foundation.Point(
                _eraseLastView.X + dx * t, _eraseLastView.Y + dy * t));
            EraseAtLocal(page, local);
        }

        _eraseLastView = viewPoint;
    }

    /// <summary>抬手：这一次手势擦掉的东西合成一步撤销。</summary>
    private void EndErase()
    {
        if (!_erasing) return;
        _erasing = false;
        _eraseTextsOnly = false;

        var page = _erasePage;
        _erasePage = null;

        if (page is null)
        {
            _eraseStrokes.Clear();
            _eraseTexts.Clear();
            _eraseTextAdded.Clear();
            return;
        }

        if (_eraseStrokes.Count == 0 && _eraseTexts.Count == 0) return;

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = page.Index,
                Removed = [.. _eraseStrokes],
                TextRemoved = [.. _eraseTexts],
                TextAdded = [.. _eraseTextAdded]
            });
        }

        InkProbe.Log($"ERASE done page={page.Index} "
                     + $"strokes={_eraseStrokes.Count} texts={_eraseTexts.Count} "
                     + $"textPieces={_eraseTextAdded.Count}");

        _eraseStrokes.Clear();
        _eraseTexts.Clear();
        _eraseTextAdded.Clear();
        MarkDirty(page.Index);
    }

    /// <summary>手势被打断（指针被系统收走 / 切页）：已经擦掉的照样记一步撤销，别丢。</summary>
    private void CancelErase()
    {
        _erasing = false;
        _eraseTextsOnly = false;
        _erasePage = null;
        _eraseStrokes.Clear();
        _eraseTexts.Clear();
        _eraseTextAdded.Clear();
    }

    /// <summary>视口坐标落在哪一页上（返回页内坐标）。页可能还没建墨迹层，所以用 Frame 换算。</summary>
    private (PageView Page, Windows.Foundation.Point Local)? HitPageAt(Windows.Foundation.Point viewPoint)
    {
        if (_active is not { } session) return null;

        foreach (var page in session.Pages)
        {
            Windows.Foundation.Point local;

            try
            {
                local = Viewport.TransformToVisual(page.Frame).TransformPoint(viewPoint);
            }
            catch
            {
                // 页面还没进视觉树，跳过——总有一页会命中
                continue;
            }

            if (local.X >= -1 && local.Y >= -1 && local.X <= page.W + 1 && local.Y <= page.H + 1)
                return (page, local);
        }

        return null;
    }

    /// <summary>橡皮放在视口某点：换算到页内坐标再擦。</summary>
    private void EraseAt(PageView page, Windows.Foundation.Point viewPoint)
    {
        Windows.Foundation.Point local;

        try
        {
            local = Viewport.TransformToVisual(page.Frame).TransformPoint(viewPoint);
        }
        catch
        {
            return;
        }

        EraseAtLocal(page, local);
    }

    /// <summary>
    /// 橡皮放到页内某点：文字按**单字**删，笔迹按整笔删。
    ///
    /// 笔迹整笔删是有意的——美化前的原笔迹是汉字笔画，一笔一画删会很琐碎。
    /// 但文字对象不能整块删：一行十个字，改错一个就得整行重写，用户要的是「一个字一个字擦」。
    /// 删掉中间的字以后左右各自成段留在原位，右半边不会往左跳。
    /// </summary>
    private void EraseAtLocal(PageView page, Windows.Foundation.Point point)
    {
        var hits = ProbeAt(page, point, _eraseTextsOnly);

        var textsChanged = false;

        foreach (var text in hits.Texts)
        {
            // 一次只落一个字：按「与圆相交」判会一下点掉两三个
            var index = text.HitChar(point.X);
            if (index < 0) continue;

            if (!page.Texts.Remove(text)) continue;
            _eraseTexts.Add(text);

            var pieces = text.Without([index]);
            page.Texts.AddRange(pieces);
            _eraseTextAdded.AddRange(pieces);

            textsChanged = true;

            InkProbe.Log($"TEXT erased page={page.Index} '{text.Text}' -[{text.Text[index]}] "
                         + $"→ {pieces.Count} 段 [{string.Join(" | ", pieces.Select(p => p.Text))}]");
        }

        if (textsChanged) RenderTexts(page);

        // 笔尾橡皮：笔迹那部分由系统擦（它占着墨水线程），这里只补文字。
        // 再删一遍会多出一条重复的撤销记录，而且系统那边已经删掉的笔画再删会抛。
        if (_eraseTextsOnly) return;

        if (hits.Strokes.Count == 0 || page.Container is not { } container) return;

        RemoveStrokes(container, hits.Strokes);
        _eraseStrokes.AddRange(hits.Strokes);

        InkProbe.Log($"ERASED page={page.Index} strokes={hits.Strokes.Count}");
    }

    /// <summary>一次判定命中的内容。判定和删除分开，自检通道才能只试不删。</summary>
    private sealed record EraseHits(List<TextObject> Texts, List<InkStroke> Strokes);

    /// <summary>橡皮圆放在页内某点会命中哪些文字 / 笔迹（纯查询，不改数据）。</summary>
    /// <param name="textsOnly">
    /// 只看文字。笔尾擦除时笔迹是系统擦的，这里不必逐段算距离——
    /// 笔尾以 120Hz 移动，一页几百笔全扫一遍会让擦字明显发涩。
    /// </param>
    private EraseHits ProbeAt(PageView page, Windows.Foundation.Point point, bool textsOnly = false)
    {
        var radius = EraserRadius;

        var texts = new List<TextObject>();
        foreach (var text in page.Texts)
            if (TextHit(text, point, radius)) texts.Add(text);

        var strokes = new List<InkStroke>();
        if (!textsOnly && page.Container is { } container)
            foreach (var stroke in container.GetStrokes())
                if (StrokeHit(stroke, point, radius)) strokes.Add(stroke);

        return new EraseHits(texts, strokes);
    }

    /// <summary>橡皮圆与文字框是否相交。尺寸优先用渲染出来的真实值（存档里的是估算）。</summary>
    private static bool TextHit(TextObject text, Windows.Foundation.Point point, double radius)
    {
        var w = text.BoxWidth;
        var h = text.BoxHeight;

        // 圆心到矩形最近点的距离 —— 比「圆心在矩形内」宽容一圈，压着边擦也算命中
        var nearestX = Math.Clamp(point.X, text.X, text.X + w);
        var nearestY = Math.Clamp(point.Y, text.Y, text.Y + h);

        var dx = point.X - nearestX;
        var dy = point.Y - nearestY;

        return dx * dx + dy * dy <= radius * radius;
    }

    /// <summary>
    /// 橡皮圆与一笔是否相交。先拿包围盒挡掉绝大多数笔画，只剩相交的才逐段算距离。
    /// 逐段而不是逐点：快速划出来的笔迹点很稀（两个点能拉一条线），只看点会漏掉中间。
    /// </summary>
    private static bool StrokeHit(InkStroke stroke, Windows.Foundation.Point point, double radius)
    {
        var box = stroke.BoundingRect;
        var attributes = stroke.DrawingAttributes;

        // 线本身有宽度，笔尖越粗越容易蹭到
        var reach = radius + Math.Max(attributes.Size.Width, attributes.Size.Height) / 2;

        if (point.X < box.X - reach || point.X > box.X + box.Width + reach
            || point.Y < box.Y - reach || point.Y > box.Y + box.Height + reach) return false;

        var points = stroke.GetInkPoints();
        if (points.Count == 0) return false;
        if (points.Count == 1) return Distance(point, points[0].Position) <= reach;

        for (var i = 1; i < points.Count; i++)
        {
            if (DistanceToSegment(point, points[i - 1].Position, points[i].Position) <= reach)
                return true;
        }

        return false;
    }

    private static double DistanceToSegment(
        Windows.Foundation.Point point, Windows.Foundation.Point a, Windows.Foundation.Point b)
    {
        var vx = b.X - a.X;
        var vy = b.Y - a.Y;
        var length2 = vx * vx + vy * vy;

        if (length2 <= 1e-6) return Distance(point, a);

        var t = Math.Clamp(((point.X - a.X) * vx + (point.Y - a.Y) * vy) / length2, 0, 1);
        return Distance(point, new Windows.Foundation.Point(a.X + t * vx, a.Y + t * vy));
    }

    // ==================== 手写美化：开关与字体 ====================

    /// <summary>
    /// 字体美化图标：没开启时点一下 = 开启；已开启时再点 = 弹菜单（选字体 / 还原手写）。
    ///
    /// 为什么这里不是 ToggleButton：它的每一次点击都会先翻转 IsChecked，
    /// Checked/Unchecked 一响美化就被关掉了，想弹菜单还得把状态掰回去，来回都是坑。
    /// </summary>
    private void Beautify_Click(object sender, RoutedEventArgs e)
    {
        if (!_beautify)
        {
            ShowBeautify();
            return;
        }

        ShowBeautifyMenu();
    }

    /// <summary>按钮的选中底。模板只吃 Background，不靠 VSM（理由见 ToolToggle 的注释）。</summary>
    private void SetBeautifyButtonLit(bool lit)
    {
        BeautifyButton.Background = lit
            ? Res("AccentSoft")
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void ShowBeautify()
    {
        _beautify = true;
        SetBeautifyButtonLit(true);
        AppSettings.SetBeautify(true, _beautifyFont);
        InkProbe.Log("BEAUTIFY on");

        // 0.9.81：点亮开关不再「把眼前这一页重认一遍」。
        // 用户点这个图标只是「打开自动美化」，不是「现在把整页都美化」。
        // 以前这里清掉 BeautifySettled + ScheduleBeautify，等于把之前认不准、
        // 特意保持手写的字全部送去重认，认不准的就被硬凑成错字——正是用户报的
        // 「本来不打算美化，点一下全页都被美化了」。
        // 现在只开灯：从这一刻起新写的笔会照常触发自动识别，老笔一个都不碰。
        // 想让某一块老字重新识别，走套索框选（圈谁认谁），不再有整页重扫的入口。
    }

    private void HideBeautify()
    {
        _beautify = false;
        _beautifyTimer?.Stop();
        _beautifyPage = null;
        SetBeautifyButtonLit(false);
        AppSettings.SetBeautify(false, _beautifyFont);
        InkProbe.Log("BEAUTIFY off");
    }

    /// <summary>
    /// 字体美化菜单：开关、字体、还原手写都收在这一个浮层里。
    ///
    /// 走 MenuFlyout + ShowEditorFlyout，和色板/粗细同一条路：
    /// 打开时统一把画布输入摘掉（否则笔点在菜单上会被纸面吃掉），关闭后恢复。
    /// </summary>
    private async void ShowBeautifyMenu()
    {
        SyncRestoreButton();
        var panel = new StackPanel { Spacing = 10, Width = 300 };
        var master = new Grid { ColumnSpacing = 10 };
        master.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        master.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        master.Children.Add(new TextBlock { Text = "自动美化", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var autoSwitch = new ToggleSwitch { IsOn = _beautify, MinWidth = 0, OnContent = "", OffContent = "", Margin = new Thickness(0, 0, -10, 0) };
        Grid.SetColumn(autoSwitch, 1); master.Children.Add(autoSwitch);
        panel.Children.Add(new Border
        {
            Background = Res("AccentFaint"), BorderBrush = Res("DialogBorder"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13), Padding = new Thickness(12, 8, 12, 8), Child = master
        });
        panel.Children.Add(new TextBlock { Text = "美化字体", FontSize = 11, Foreground = Res("TextTertiary"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var fontGrid = new Grid { ColumnSpacing = 7, RowSpacing = 7 };
        fontGrid.ColumnDefinitions.Add(new ColumnDefinition()); fontGrid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var r = 0; r < Math.Max(1, (BeautifyFonts.Installed.Count + 1) / 2); r++) fontGrid.RowDefinitions.Add(new RowDefinition());
        var fontButtons = new List<Button>();
        void RefreshFonts()
        {
            foreach (var b in fontButtons)
            {
                var on = (string)b.Tag == _beautifyFont;
                b.Background = on ? Res("AccentSoft") : Res("Surface");
                b.BorderBrush = on ? Res("Accent") : Res("DialogBorder");
            }
        }
        for (var i = 0; i < BeautifyFonts.Installed.Count; i++)
        {
            var f = BeautifyFonts.Installed[i];
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock { Text = "永", FontFamily = new FontFamily(f.Uri ?? f.Family), FontSize = 23, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(new TextBlock { Text = f.Label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var b = new Button
            {
                Content = stack, Tag = f.Family, Height = 50, Padding = new Thickness(8, 4, 6, 4),
                CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left
            };
            b.Click += (_, _) =>
            {
                _beautifyFont = f.Family;
                AppSettings.SetBeautify(_beautify, _beautifyFont);
                RestyleAllTexts();
                RefreshFonts();
            };
            Grid.SetRow(b, i / 2); Grid.SetColumn(b, i % 2);
            fontGrid.Children.Add(b); fontButtons.Add(b);
        }
        RefreshFonts();
        panel.Children.Add(fontGrid);
        var actionRow = new Grid { ColumnSpacing = 7 };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition()); actionRow.ColumnDefinitions.Add(new ColumnDefinition());
        var restore = new Button { Content = "还原为手写", Height = 34, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Background = Res("Surface"), BorderBrush = Res("DialogBorder"), IsEnabled = _canRestoreTexts, FontSize = 12 };
        var manual = new Button { Content = "手动圈选美化", Height = 34, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Background = Res("Surface"), BorderBrush = Res("DialogBorder"), FontSize = 12 };
        Grid.SetColumn(manual, 1); actionRow.Children.Add(restore); actionRow.Children.Add(manual);
        panel.Children.Add(actionRow);
        var prefs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var single = new CheckBox { Content = "单字优先", IsChecked = AppSettings.BeautifySingle, FontSize = 11.5, MinWidth = 0 };
        var memory = new CheckBox { Content = "字形记忆", IsChecked = AppSettings.PersonalGlyphsEnabled, FontSize = 11.5, MinWidth = 0 };
        prefs.Children.Add(single); prefs.Children.Add(memory); panel.Children.Add(prefs);
        // 1.8.11：纯数字/纯序号块（不含汉字）也自动美化。默认关；单独一行避免 300 宽面板溢出。
        var digits = new CheckBox { Content = "数字/序号也美化（更严阈值）", IsChecked = AppSettings.BeautifyDigitsAuto, FontSize = 11.5, MinWidth = 0 };
        panel.Children.Add(digits);
        FocusDialog.SetAnchor(BeautifyButton);
        var dialog = new FocusDialog
        {
            Title = "字迹美化", CompactBadge = AppSettings.BeautifyLineOcrAuto ? "高置信才替换" : "",
            QuickPanel = true, Content = panel, XamlRoot = Root.XamlRoot, Anchor = BeautifyButton
        };
        StyleDialog(dialog);
        autoSwitch.Toggled += (_, _) =>
        {
            if (autoSwitch.IsOn == _beautify) return;
            if (autoSwitch.IsOn) ShowBeautify(); else HideBeautify();
        };
        single.Click += (_, _) => AppSettings.SetBeautifySingle(single.IsChecked == true);
        memory.Click += (_, _) => AppSettings.SetPersonalGlyphsEnabled(memory.IsChecked == true);
        digits.Click += (_, _) =>
        {
            AppSettings.SetBeautifyDigitsAuto(digits.IsChecked == true);
            InkProbe.Log($"BEAUTIFY digitsAuto={digits.IsChecked == true}");
        };
        restore.Click += (_, _) => { dialog.Hide(); _ = RestoreTextsAsync(); };
        manual.Click += (_, _) =>
        {
            dialog.Hide();
            _tool = ToolKind.Lasso; ApplyTool(); UpdateButtons(); SyncToolUi();
        };
        await dialog.ShowAsync();
    }

    /// <summary>菜单内容与 ShowAt 分开，自检才能直接数项、看灰显状态。</summary>
    private MenuFlyout BuildBeautifyMenu()
    {
        SyncRestoreButton();

        var flyout = new MenuFlyout();

        // ---- 开关：菜单里是唯一关掉自动美化的入口 ----
        var autoAllowed = AppSettings.BeautifyAutoCommit || AppSettings.BeautifyLineOcrAuto;
        var toggle = new ToggleMenuFlyoutItem
        {
            Text = AppSettings.BeautifyLineOcrAuto ? "自动美化（高置信才替换）" : AppSettings.BeautifyAutoCommit ? "自动美化" : "自动美化（校准模型接入前暂停）",
            IsChecked = autoAllowed && _beautify,
            IsEnabled = autoAllowed,
            Height = 38
        };
        toggle.Click += (_, _) =>
        {
            // ToggleMenuFlyoutItem 点完不会自己收（普通 MenuFlyoutItem 才收），
            // 这里手动收掉：用户关掉自动美化后，菜单留在屏幕上没有意义。
            HideBeautify();
            flyout.Hide();
        };
        flyout.Items.Add(toggle);
        if (!autoAllowed)
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = "当前仅保留：套索圈选后手动美化",
                IsEnabled = false,
                Height = 34
            });

        // ---- 单字也美化：0.9.68 起默认开，直接采信识别器首选 ----
        var single = new ToggleMenuFlyoutItem
        {
            Text = "单字也美化",
            IsChecked = AppSettings.BeautifySingle,
            Height = 38
        };
        single.Click += (_, _) =>
        {
            AppSettings.SetBeautifySingle(single.IsChecked);
            // 0.9.81：跟「点亮开关」同理——打开单字美化只是改了后续新字的判据，
            // 不再把这一页的老字清账重认。已经保持手写的字不会被硬凑成错字；
            // 想让某块老字重新识别，框选它即可。
        };
        flyout.Items.Add(single);

        // ---- 1.8.11：纯数字/纯序号块（不含汉字）也自动美化，默认关，与设置弹窗里的同项 ----
        var digits = new ToggleMenuFlyoutItem
        {
            Text = "数字/序号也美化",
            IsChecked = AppSettings.BeautifyDigitsAuto,
            Height = 38
        };
        digits.Click += (_, _) =>
        {
            AppSettings.SetBeautifyDigitsAuto(digits.IsChecked);
            InkProbe.Log($"BEAUTIFY digitsAuto={digits.IsChecked}");
        };
        flyout.Items.Add(digits);

        // ---- 0.9.87：个人字形记忆 ----
        // 用户用套索改过一次的字，形状再写一遍时优先按记忆认。
        // 开关只影响后续识别，不删样本；清空才真正删库。
        var memory = new ToggleMenuFlyoutItem
        {
            Text = "字形记忆",
            IsChecked = AppSettings.PersonalGlyphsEnabled,
            Height = 38
        };
        memory.Click += (_, _) =>
        {
            AppSettings.SetPersonalGlyphsEnabled(memory.IsChecked);
            InkProbe.Log($"GLYPH enabled={memory.IsChecked}");
        };
        flyout.Items.Add(memory);

        var forget = new MenuFlyoutItem
        {
            Text = "清空字形记忆",
            IsEnabled = PersonalGlyphs.Count > 0,
            Height = 38
        };
        forget.Click += (_, _) =>
        {
            PersonalGlyphs.Clear();
            InkProbe.Log("GLYPH cleared by menu");
        };
        flyout.Items.Add(forget);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // ---- 字体：只列本机装了的，点一个就换，已美化过的字跟着一起换 ----
        foreach (var font in BeautifyFonts.Installed)
        {
            var item = new MenuFlyoutItem
            {
                Text = font.Label,
                Tag = font.Family,
                // 用字体自己写自己的名字，一眼看出长什么样（内置字体要走 ms-appx URI）
                FontFamily = new FontFamily(font.Uri ?? font.Family),
                Height = 38
            };

            if (font.Family == _beautifyFont) item.Icon = new FontIcon { Glyph = "\uE73E" };

            item.Click += (_, _) =>
            {
                _beautifyFont = font.Family;
                AppSettings.SetBeautify(_beautify, _beautifyFont);
                RestyleAllTexts();
            };

            flyout.Items.Add(item);
        }

        if (BeautifyFonts.Installed.Count == 0)
            flyout.Items.Add(new MenuFlyoutItem { Text = "没有可用的字体", IsEnabled = false });

        // ---- 还原：这一页没有可还原的字就灰掉，别让用户点了没反应 ----
        flyout.Items.Add(new MenuFlyoutSeparator());

        var restore = new MenuFlyoutItem
        {
            Text = "还原为手写",
            IsEnabled = _canRestoreTexts,
            Height = 38
        };
        restore.Click += (_, _) => _ = RestoreTextsAsync();
        flyout.Items.Add(restore);

        return flyout;
    }

    /// <summary>
    /// 自检：验证「字体美化图标」的两段式交互。
    /// 第一次点 = 只开启（不许弹菜单）；第二次点 = 保持开启并弹菜单。
    /// 只动开关与浮层，不碰笔迹、不存盘。
    /// </summary>
    public async Task BeautifyMenuProbeForTestAsync()
    {
        try
        {
            var log = new System.Text.StringBuilder("BEAUTIFY-MENU-PROBE");

            if (_beautify) HideBeautify();   // 归零，保证第一次点走「开启」分支

            Beautify_Click(BeautifyButton, new RoutedEventArgs());
            log.Append($" | click1 on={_beautify} bg={LitColor()} flyouts={_openFlyouts.Count}");

            // 第一次点会照常安排一次「美化当前页」。probe 不能真的去改用户的数据，
            // 所以立刻把待办扔掉（这跟用户点开关时的行为完全一致，只是不落地）。
            _beautifyTimer?.Stop();
            _beautifyPage = null;
            _beautifyToken++;

            Beautify_Click(BeautifyButton, new RoutedEventArgs());

            // ShowAt 之后才会发 Opened，浮层是那时候才登记进 _openFlyouts 的；
            // 点完立刻查一定是空的（第一版 probe 就是这么被骗的）。
            await Task.Delay(400);

            var menu = _openFlyouts.Keys.OfType<MenuFlyout>().FirstOrDefault();
            var restore = menu?.Items.OfType<MenuFlyoutItem>()
                              .FirstOrDefault(i => i.Text.StartsWith("还原为手写"));

            log.Append($" | click2 on={_beautify} bg={LitColor()} "
                       + $"items={menu?.Items.Count ?? -1} restore='{restore?.Text}' enabled={restore?.IsEnabled}");

            menu?.Hide();

            log.Append($" | fonts={BeautifyFonts.Installed.Count} font={_beautifyFont}");
            InkProbe.Log(log.ToString());
            Title = "PROBE " + log;
        }
        catch (Exception ex)
        {
            InkProbe.Log("BEAUTIFY-MENU-PROBE fail " + ex);
        }
    }

    private string LitColor() =>
        BeautifyButton.Background is SolidColorBrush brush ? brush.Color.ToString() : "none";

    /// <summary>换字体：已美化的文字原地换字，不用重新识别。</summary>
    private void RestyleAllTexts()
    {
        foreach (var session in _sessions)
        {
            foreach (var page in session.Pages)
            {
                if (page.Texts.Count == 0) continue;

                foreach (var text in page.Texts)
                {
                    text.Font = _beautifyFont;
                    RefitTextToSlot(text);
                }

                RenderTexts(page);
                session.Dirty.Add(page.Index);
            }
        }

        ScheduleSave();
    }

    /// <summary>
    /// 换字体后从原始槽位/原始字号重新量真实字宽，必要时缩字号以回到原书写宽度。
    /// 旧实现只换 FontFamily，宽字体会直接压到邻字；现在每次换字体都走同一度量函数。
    /// 不把字号压到 9 DIP 以下：宁可保留最小可读字号，也不把字挤成不可辨的细条。
    /// </summary>
    private static void RefitTextToSlot(TextObject text)
    {
        // 不在当前页、还没经过 RenderTexts 的老对象：先把当时的字号/宽度固化成槽位快照，
        // 否则第一次换字体后再渲染会把已缩小的结果误当成原始槽位，来回切换越缩越小。
        if (text.FitFontSize <= 0) text.FitFontSize = Math.Clamp(text.FontSize, 8, 200);
        if (text.FitWidth <= 0) text.FitWidth = Math.Max(text.Width, text.RenderWidth);
        var baseSize = Math.Clamp(text.FitFontSize > 0 ? text.FitFontSize : text.FontSize, 8, 200);
        var slot = text.FitWidth > 0 ? text.FitWidth : Math.Max(text.Width, text.RenderWidth);
        var measured = InkBeautify.MeasureTextWidth(text.Text, text.Font, baseSize);
        var newSize = baseSize;
        if (measured > 0 && slot > 0 && measured > slot + 0.01)
        {
            var wanted = Math.Max(Math.Min(baseSize, 9.0), baseSize * slot / measured);
            newSize = Math.Clamp(wanted, 8, 200);
            measured = InkBeautify.MeasureTextWidth(text.Text, text.Font, newSize);
        }
        text.FontSize = newSize;
        text.Height = newSize;
        if (measured > 0) text.Width = measured;
        text.RenderWidth = 0;
        text.RenderHeight = 0;
        text.RenderAdvances = null;
    }

    // ==================== 手写美化：识别与替换 ====================

    /// <summary>抬笔后延迟一点再分析：连着写的时候不要在每一笔都跑一次。</summary>
    private void ScheduleBeautify(PageView page)
    {
        if (!_beautify || _active is null) return;
        // 1.8.1 安全闸：系统 InkAnalyzer 没有可校准置信度，真机仍会把连笔片段自动改成错词。
        // 在行级模型与独立校准集验收前，默认不自动提交；“圈选→美化”仍由用户主动触发。
        if (!AppSettings.BeautifyAutoCommit && !AppSettings.BeautifyLineOcrAuto)
        {
            InkProbe.Log("BEAUTIFY auto suppressed: uncalibrated recognizer (manual lasso only)");
            return;
        }

        // 只有笔类才有「手写」可言；橡皮擦掉的、激光笔临时的、套索框选的都不算。
        // 胶带（0.9.29）也排除：贴完一段胶带不该顺手把整页重认一遍 ——
        // 切回笔再写字时 _tool 已经不是 Tape，照常美化。
        if (_tool is ToolKind.Eraser or ToolKind.Laser or ToolKind.Lasso
            or ToolKind.Highlighter or ToolKind.Tape) return;

        // 电路图：符号和导线本来就是横平竖直的规则笔迹，不用送去认字。
        // 面板开着时新落的笔迹一律跳过，免得白跑一次识别、还混进「已判定」的记账里。
        if (_circuitOpen) return;

        if (ThumbPanel.Visibility == Visibility.Visible) return;

        _beautifyPage = page;
        _beautifyToken++;          // 内容变了，正在等结果的旧分析作废
        _beautifyTransientFailures = 0;

        _beautifyTimer?.Stop();
        if (_beautifyTimer is not null)
            _beautifyTimer.Interval = TimeSpan.FromMilliseconds(BeautifyQuietMs);
        _beautifyTimer?.Start();
    }

    /// <summary>
    /// 笔尖是否仍处于“正在写”状态。_writingDown 只覆盖系统墨迹路径；
    /// 圆珠笔/直尺自绘时 ProgramInkTakeover=true，_writingDown 恒 false，必须单独看 _rulerDrawing。
    /// 否则定时器会在下一笔写到一半时分析旧前缀，把半行当完整输入。
    /// </summary>
    private bool IsInkDownForBeautify =>
        _writingDown || (_rulerDrawing && !_rulerLine);

    private async void BeautifyTimer_Tick(object? sender, object e)
    {
        _beautifyTimer?.Stop();

        if (!_beautify || _active is null || _beautifyPage is not { } page) return;

        // 笔还按着（正在写）：等这一笔抬起来再说。
        // 美化一次判定就会把当前的笔画记成「已判定」，写到一半跑去判定等于把半行冻住。
        if (IsInkDownForBeautify)
        {
            _beautifyTimer?.Start();
            return;
        }

        _beautifyPage = null;

        // 这一页没有「新写的、还没判定过」的笔画：别再把整页送去识别一遍。
        // 省掉的是每次抬笔一次的识别开销，更重要的是避免老墨迹被反复重认 ——
        // 识别器对同一批潦草笔迹的结果不稳定，重认就是「手写公式被吃成乱字」的现场。
        if (!HasUnsettledStrokes(page))
        {
            InkProbe.Log($"BEAUTIFY idle page={page.Index} settled={page.BeautifySettled.Count}");
            return;
        }

        if (AppSettings.BeautifyLineOcrAuto)
            await BeautifyLineOcrAutoAsync(page);
        else
            await BeautifyPageAsync(page, null);
    }

    /// <summary>
    /// 1.8.1 新自动路径：离线行级 PP-OCRv5 逐独立书写块识别，只用保守闸门自动提交
    /// 高置信、含汉字的短块；低置信/公式/图形保持手写。旧未校准 InkAnalyzer 自动提交仍关闭。
    /// 与手动美化共用原件备份、原子提交、单步撤销和套索可还原，失败不改页面。
    /// </summary>
    private async Task<bool> BeautifyLineOcrAutoAsync(PageView page)
    {
        if (_active is not { } session || !session.Pages.Contains(page)) return false;
        if (_busy || page.Container is not { } container) return false;
        if (_beautifying) { _beautifyPage = page; _beautifyTimer?.Start(); return false; }
        if (!LineOcrRecognizer.Available)
        {
            InkProbe.Log("LINEO AUTO unavailable; keep handwriting");
            return false;
        }

        _beautifying = true;
        var epoch = _beautifyEpoch;
        var accepted = new List<(List<InkStroke> Source, TextObject Text)>();
        var rejected = new HashSet<uint>();
        List<InkStroke> all;
        try
        {
            var tapes = TapeStrokeIds(page);
            all = container.GetStrokes().Where(s => !tapes.Contains(s.Id) && !s.DrawingAttributes.DrawAsHighlighter).ToList();
            if (all.Count == 0) return false;

            // freshIds：本轮真正的新笔（未判定 / 未还原）。没有新笔就不用跑识别。
            var freshIds = all.Where(s => !page.BeautifySettled.Contains(s.Id) && !page.RestoredIds.Contains(s.Id))
                              .Select(s => s.Id).ToHashSet();
            if (freshIds.Count == 0) return false;
            // targetIds：整块可被消费的范围 = 除「用户明确还原成手写」之外的笔。
            // 修复「写一行字中途停顿就整行永远不再美化」：以前只允许消费未判定的新笔，
            // 先写半行停一下，这半行被拒并记 settled；后面接写的新笔永远因为「块里混有旧笔」
            // 被整块拒绝并白白记成已判定 —— 自动美化于是漏掉大量本来能美化的行。
            // 现在整块（含先前的半行）一起重新识别，整行高置信通过就整块转文字；
            // 用户明确「还原为手写」的笔仍然一票否决。
            var targetIds = all.Where(s => !page.RestoredIds.Contains(s.Id)).Select(s => s.Id).ToHashSet();

            var boxes = new List<InkBox>(all.Count);
            for (var i = 0; i < all.Count; i++)
            {
                var r = all[i].BoundingRect;
                boxes.Add(new InkBox(i, r.Left, r.Top, r.Right, r.Bottom));
            }
            var blocks = HandwritingLayout.GroupLinesAndBlocks(boxes);
            InkProbe.Log($"LINEO AUTO page={page.Index} strokes={all.Count} target={targetIds.Count} fresh={freshIds.Count} blocks={blocks.Count}");
            foreach (var block in blocks.OrderBy(b => b.Top).ThenBy(b => b.Left))
            {
                var subset = block.Indices.Select(i => all[i]).ToList();
                if (subset.Any(s => page.RestoredIds.Contains(s.Id)))
                {
                    // 混有用户明确还原成手写的笔：整块不动，只把块里的新笔记成已判定，免得每轮重试。
                    foreach (var s in subset) if (freshIds.Contains(s.Id)) rejected.Add(s.Id);
                    continue;
                }
                if (!subset.Any(s => freshIds.Contains(s.Id))) continue;   // 整块都是已判定旧笔：不用重跑
                if (subset.Count < LineOcrAutoGate.MinStrokes || block.Height < LineOcrAutoGate.MinBlockHeight)
                {
                    foreach (var s in subset) rejected.Add(s.Id);
                    continue;
                }

                var res = await LineOcrRecognizer.RecognizeStrokesAsync(subset);
                if (!res.Available || res.Error is not null)
                {
                    InkProbe.Log($"LINEO AUTO transient {res.Error}; keep unsettled");
                    return false;
                }
                var gate = LineOcrAutoGate.Decide(res.Text, res.AverageConfidence, res.MinConfidence,
                    subset.Count, block.Width, block.Height, AppSettings.BeautifyDigitsAuto);
                InkProbe.Log($"LINEO AUTO block n={subset.Count} pos=({block.Left:F0},{block.Top:F0}) "
                             + $"text='{res.Text}' avg={res.AverageConfidence:F3} min={res.MinConfidence:F3} "
                             + $"accept={gate.Accept} why={gate.Reason}");
                if (!gate.Accept)
                {
                    foreach (var s in subset) rejected.Add(s.Id);
                    continue;
                }

                var resolvedFont = BeautifyFonts.Resolve(_beautifyFont);
                var fs = Math.Clamp(block.Height / 0.86, 9.0, 160.0);
                var slot = Math.Max(4.0, block.Width * 0.97);
                var measured = InkBeautify.MeasureTextWidth(res.Text, resolvedFont, fs);
                if (measured <= 0)
                {
                    InkProbe.Log("LINEO AUTO no-font-metrics; keep handwriting");
                    foreach (var s in subset) rejected.Add(s.Id);
                    continue;
                }
                if (measured > slot)
                {
                    fs *= slot / measured;
                    if (fs < 9.0)
                    {
                        InkProbe.Log($"LINEO AUTO would-shrink-below-9 fs={fs:F1}; keep handwriting");
                        foreach (var s in subset) rejected.Add(s.Id);
                        continue;
                    }
                    measured = InkBeautify.MeasureTextWidth(res.Text, resolvedFont, fs);
                }
                var argb = DominantInkArgb(subset);
                var text = new TextObject
                {
                    Text = res.Text, X = block.Left, Y = block.Top + block.Height / 2 - fs / 2,
                    Width = measured, Height = fs, FontSize = fs, Font = resolvedFont, Argb = argb,
                    FitWidth = slot, FitFontSize = fs
                };

                // 与手动路径同样的 ISF 原件备份；一份失败整轮零改动，不先把字删掉再发现不能还原。
                var temp = new Windows.UI.Input.Inking.InkStrokeContainer();
                var rebuilt = new List<InkStroke>(subset.Count);
                foreach (var s in subset) if (RebuildStroke(s) is { } one) rebuilt.Add(one);
                temp.AddStrokes(rebuilt);
                if (rebuilt.Count != subset.Count || temp.GetStrokes().Count != subset.Count)
                {
                    InkProbe.Log("LINEO AUTO backup-count-mismatch; abort zero-change");
                    return false;
                }
                var isf = await InkSerializer.SaveAsync(temp);
                if (isf is not { Length: > 0 }) return false;
                text.Strokes = isf;
                accepted.Add((subset, text));
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log("LINEO AUTO fail " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
        finally { _beautifying = false; }

        if (epoch != _beautifyEpoch || _active is not { } active || !ReferenceEquals(_active, active)
            || !active.Pages.Contains(page) || !ReferenceEquals(page.Container, container))
        {
            InkProbe.Log("LINEO AUTO discard stale snapshot");
            return false;
        }
        var liveIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
        if (accepted.Any(c => c.Source.Any(s => !liveIds.Contains(s.Id))))
        {
            InkProbe.Log("LINEO AUTO abort changed-source");
            return false;
        }
        if (accepted.Count == 0)
        {
            SettleBeautify(page, container, all.Where(s => rejected.Contains(s.Id)));
            InkProbe.Log($"LINEO AUTO none accepted rejected={rejected.Count}; all stay handwritten");
            return false;
        }

        var toRemove = accepted.SelectMany(c => c.Source).Distinct().ToList();
        var texts = accepted.Select(c => c.Text).ToList();
        var wasEvents = _suppressInkEvents;
        var wasUndo = _suppressUndo;
        _suppressInkEvents = true;
        _suppressUndo = true;
        var applied = false;
        try
        {
            RemoveStrokes(container, toRemove);
            page.Texts.AddRange(texts);
            RenderTexts(page);
            var after = container.GetStrokes().Select(s => s.Id).ToHashSet();
            if (toRemove.Any(s => after.Contains(s.Id))) throw new InvalidOperationException("source still present");
            applied = true;
        }
        catch (Exception ex)
        {
            InkProbe.Log("LINEO AUTO commit fail -> rollback " + ex.GetType().Name + " " + ex.Message);
            try
            {
                foreach (var t in texts) page.Texts.Remove(t);
                RenderTexts(page);
                var back = new List<InkStroke>();
                foreach (var s in toRemove) if (RebuildStroke(s) is { } one) back.Add(one);
                container.AddStrokes(back);
                InkProbe.Log($"LINEO AUTO rollback restored={back.Count}/{toRemove.Count}");
            }
            catch (Exception rb) { InkProbe.Log("LINEO AUTO ROLLBACK FAIL " + rb.Message); }
        }
        finally { _suppressInkEvents = wasEvents; _suppressUndo = wasUndo; }
        if (!applied) return false;

        SettleBeautify(page, container, all.Where(s => rejected.Contains(s.Id)));
        if (!_suppressUndo)
            Record(new UndoStep
            {
                Page = page.Index, LayerId = ActiveLayerId(page), Removed = toRemove, TextAdded = texts
            });
        MarkDirty(page.Index);
        InkProbe.Log($"LINEO AUTO applied page={page.Index} blocks={accepted.Count} strokes={toRemove.Count} "
                     + $"rejectedStrokes={rejected.Count} font={_beautifyFont}");
        SyncRestoreButton();
        ScheduleSave();
        return true;
    }

    private static uint DominantInkArgb(List<InkStroke> strokes)
    {
        var counts = new Dictionary<uint, int>();
        foreach (var s in strokes)
        {
            var c = s.DrawingAttributes.Color;
            var argb = InkTheme.ToArgb(InkTheme.Canonical(Windows.UI.Color.FromArgb(c.A, c.R, c.G, c.B)));
            counts[argb] = counts.TryGetValue(argb, out var n) ? n + 1 : 1;
        }
        uint best = 0xFF1E1B17; var max = 0;
        foreach (var (argb, n) in counts) if (n > max) { best = argb; max = n; }
        return best;
    }

    /// <summary>
    /// 这一页还有没有任何「没被自动美化判定过」的笔画（0.9.18）。
    /// 容器还没建出来就当没有，交给下一次抬笔。
    /// </summary>
    private static bool HasUnsettledStrokes(PageView page)
    {
        if (page.Container is not { } container) return false;

        try
        {
            foreach (var stroke in container.GetStrokes())
                if (!page.BeautifySettled.Contains(stroke.Id) && !page.RestoredIds.Contains(stroke.Id)) return true;
        }
        catch
        {
            // 容器正在被销毁/清空：当作没有新笔画，下一轮再说
            return false;
        }

        return false;
    }

    /// <summary>
    /// 把「这一轮判定过的笔画」记账（0.9.18）。
    ///
    /// <para>
    /// 两步：先把已经不在任何图层里的 id 剔掉（撤销 / 删除 / 清空会让集合虚胖），
    /// 再把**本轮真正送进识别器的那批笔**记上（0.9.81）。
    /// </para>
    ///
    /// <para>
    /// 0.9.81：以前记的是「活动层容器里所有笔」。自动美化延迟 1.6 秒 + 识别期间
    /// 用户完全可能又写了新笔，那批笔根本没进这轮识别器，却被一起记成「已判定」，
    /// 从此永远不再美化 —— 正是「新写的字反而不认」的怪现象。现在只记
    /// <paramref name="judged"/> 里真正判过的，识别期间新落的笔留给下一轮。
    /// </para>
    ///
    /// <para>
    /// 不能简单 Clear：别的图层里的历史笔画也要一直算「判定过」，
    /// 否则切到那一层写两笔，整层旧内容又会被重认一遍。
    /// </para>
    /// </summary>
    private static void SettleBeautify(PageView page, InkContainer container,
                                       IEnumerable<InkStroke> judged)
    {
        try
        {
            var alive = new HashSet<uint>();
            foreach (var layer in page.Layers)
            {
                if (layer.Container is not { } c) continue;
                foreach (var stroke in c.GetStrokes()) alive.Add(stroke.Id);
            }

            page.BeautifySettled.RemoveWhere(id => !alive.Contains(id));

            foreach (var stroke in judged) page.BeautifySettled.Add(stroke.Id);

            // 胶带色带永远不是字（送识别前就被剔掉了），这里也一并记成「判定过」：
            // 不记的话 HasUnsettledStrokes 会一直因为那几笔返回 true，
            // 贴过胶带的页每抬一次笔都要白跑一遍整页识别。
            foreach (var id in TapeStrokeIds(page)) page.BeautifySettled.Add(id);
        }
        catch (Exception ex)
        {
            InkProbe.Log("BEAUTIFY settle fail " + ex.Message);
        }
    }

    /// <summary>
    /// 自动美化送识别的笔迹（0.9.81）：只给「这一轮新写、还没判定过」的笔。
    ///
    /// <para>老笔——认不准故意保持手写的、用户点过「还原手写」的、上一轮判过的——
    /// 根本不进识别器。这是「写新字绝不把老字带着重认」的落点：以前把整页送进去、
    /// 靠 exclude 事后拦，可只要这一行混进新笔，整段还是会被重认一遍，认不准的
    /// 老字就被硬凑成错字。现在老笔连识别都进不去，错字没有产生的机会。</para>
    ///
    /// <para>胶带色带在这里一并剔掉，理由见 <see cref="WithoutTapeStrokes"/>。</para>
    /// </summary>
    private static List<InkStroke> NewStrokesForBeautify(PageView page, InkContainer container)
    {
        var tapes = TapeStrokeIds(page);
        var list = new List<InkStroke>();
        foreach (var s in container.GetStrokes())
        {
            if (tapes.Contains(s.Id)) continue;
            if (page.BeautifySettled.Contains(s.Id)) continue;
            if (page.RestoredIds.Contains(s.Id)) continue;
            list.Add(s);
        }
        return list;
    }

    /// <summary>
    /// 送识别用的笔迹表：这一页贴过胶带就把色带那几笔剔掉，否则返回 null
    ///（表示「用原容器就行」，走原来那条重载，行为一字不改）。
    ///
    /// <para>为什么非要剔：胶带是几笔又宽又高的矩形色带，留在识别输入里会把旁边的
    /// 真手写并进同一行 —— 行分组一乱，「每字笔数」「整段宽高比」这些判据全失真，
    /// 结果是本来能美化的那一行反而被跳过（现场表现为「贴了胶带以后这页就不美化了」）。</para>
    /// </summary>
    private static List<InkStroke>? WithoutTapeStrokes(PageView page, InkContainer container)
    {
        var tapes = TapeStrokeIds(page);
        if (tapes.Count == 0) return null;

        var kept = new List<InkStroke>(container.GetStrokes().Count);
        foreach (var stroke in container.GetStrokes())
            if (!tapes.Contains(stroke.Id)) kept.Add(stroke);

        return kept;
    }

    /// <summary>
    /// 识别并替换一页里的手写。返回是否真的替换了什么。
    /// </summary>
    /// <param name="only">只处理这些笔画所在的行（套索用）；null = 整页。</param>
    private async Task<bool> BeautifyPageAsync(PageView page, IReadOnlyCollection<uint>? only)
    {
        // 必须是当前会话的页：切换标签后旧会话的 timer 还在跑的话，
        // 写进去的文字会跑到另一本笔记的撤销栈里
        if (_active is not { } session || !session.Pages.Contains(page)) return false;
        if (_busy) return false;
        if (page.Container is not { } container) return false;
        var lasso = only is not null;

        // 上一轮还没跑完：让 timer 稍后再来，别两边同时改容器
        if (_beautifying)
        {
            if (only is null) { _beautifyPage = page; _beautifyTimer?.Start(); }
            return false;
        }

        // 1.8.1：自动模式送“整页未还原笔迹”作只读行上下文，只有尚未判定且未还原的笔是本次目标。
        // 旧版只把新笔送进 InkAnalyzer，写到一半/停顿后变成半个字或一个偏旁，是最常见的错字来源。
        // InkBeautify 的 onlyIds 只决定可改哪些笔；上下文笔仍参与分组，但永远不会被消费。
        var allStrokes = WithoutTapeStrokes(page, container) ?? [.. container.GetStrokes()];
        HashSet<uint> targetIds;
        IReadOnlyCollection<uint>? exclude = null;
        IReadOnlyCollection<uint>? hardExclude = null;
        if (lasso)
        {
            targetIds = new HashSet<uint>(only!);
        }
        else
        {
            targetIds = new HashSet<uint>();
            foreach (var s in allStrokes)
                if (!page.BeautifySettled.Contains(s.Id) && !page.RestoredIds.Contains(s.Id))
                    targetIds.Add(s.Id);
            if (targetIds.Count == 0) return false;

            var merged = new HashSet<uint>(page.RestoredIds);
            merged.UnionWith(page.BeautifySettled);
            exclude = merged;
            hardExclude = page.RestoredIds.Count > 0 ? page.RestoredIds : null;
        }

        _beautifying = true;
        var epoch = _beautifyEpoch;

        BeautifyResult result;
        List<InkStroke> fed;
        try
        {
            var minHan = lasso ? 1 : 2;
            fed = allStrokes;
            InkProbe.Log($"BEAUTIFY feed page={page.Index} mode={(lasso ? "lasso" : "auto")} "
                         + $"context={fed.Count} target={targetIds.Count} all={container.GetStrokes().Count} "
                         + $"settled={page.BeautifySettled.Count} restored={page.RestoredIds.Count} "
                         + $"safeMode={AppSettings.BeautifySafeMode}");

            result = await InkBeautify.RunAsync(
                fed, _beautifyFont, targetIds, minHan, exclude, hardExclude, selectedByUser: lasso);
        }
        catch (Exception ex)
        {
            InkProbe.Log("BEAUTIFY fail " + ex);
            result = new BeautifyResult { TransientFailure = true };
            result.Notes.Add("beautify-exception=" + ex.GetType().Name);
            // finally 复位后走统一的重试/日志路径
            goto analyzed;
        }
        finally
        {
            _beautifying = false;
        }

    analyzed:
        // 切页/回首页/清空/撤销会让 epoch 前进；页面换了活动层则 Container 引用变化。
        // 分析期间落新笔不算作废——旧结果只消费自己的 target，新笔不在 result.Taken 里。
        if (epoch != _beautifyEpoch || _active is not { } active || !active.Pages.Contains(page)
            || !ReferenceEquals(page.Container, container))
        {
            InkProbe.Log($"BEAUTIFY discard stale page={page.Index} epoch={epoch}/{_beautifyEpoch}");
            return false;
        }

        foreach (var note in result.Notes) InkProbe.Log("  " + note);

        if (result.TransientFailure)
        {
            InkProbe.Log($"BEAUTIFY transient page={page.Index} mode={(lasso ? "lasso" : "auto")}");
            if (!lasso) ArmBeautifyTransientRetry(page);
            return false;
        }
        _beautifyTransientFailures = 0;

        if (!result.Any && !result.AnyTidy)
        {
            // 1.8.1：没有产出≠已经处理过。旧版在这里仍把这些笔记成 BeautifySettled，
            // 一次瞬时失败或一个暂时不达标的半行就被永久跳过。现在保持未判定，下一笔/下次可重试。
            InkProbe.Log($"BEAUTIFY none page={page.Index} tool={_tool} "
                         + $"strokes={container.GetStrokes().Count} font={_beautifyFont}");
            return false;
        }

        // 所有要动的原笔迹必须此刻仍在同一个容器里，否则说明期间被擦除/撤销/换层。
        var requiredIds = new HashSet<uint>();
        foreach (var s in result.Taken) requiredIds.Add(s.Id);
        foreach (var pair in result.TidyPairs)
            foreach (var s in pair.Old) requiredIds.Add(s.Id);
        var liveIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
        if (!requiredIds.IsSubsetOf(liveIds))
        {
            InkProbe.Log($"BEAUTIFY abort changed-source page={page.Index} "
                         + $"need={requiredIds.Count} missing={requiredIds.Count(id => !liveIds.Contains(id))}");
            return false;
        }

        // 1.8.1：手动圈选也先展示识别结果，由用户核对/改字/取消，绝不再点一下就直接替换。
        // 真实试用中系统把“1、力学。”里的汉字段认成“人力学”；没有确认步骤时用户只能事后还原。
        if (lasso && (result.Any || result.AnyTidy))
        {
            if (!await ConfirmBeautifyPreviewAsync(result))
            {
                InkProbe.Log($"BEAUTIFY manual cancelled page={page.Index}");
                return false;
            }
            // 对话框期间用户可能切页、撤销、擦除或换层：确认后重新验证。
            liveIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
            if (epoch != _beautifyEpoch || _active is not { } confirmActive
                || !ReferenceEquals(confirmActive, active) || !confirmActive.Pages.Contains(page)
                || !ReferenceEquals(page.Container, container) || !requiredIds.IsSubsetOf(liveIds))
            {
                InkProbe.Log($"BEAUTIFY abort changed-during-confirm page={page.Index}");
                return false;
            }
        }

        // —— 提交前准备：先把每一行原笔迹真正序列化好，全部成功才允许改页面 ——
        // 任何一行失败都返回 false，零删除、零添加、零撤销；旧版 catch 后继续删是数据丢失入口。
        if (result.Any)
        {
            if (result.Texts.Count != result.Rows.Count)
            {
                InkProbe.Log($"BEAUTIFY abort layout texts={result.Texts.Count} rows={result.Rows.Count}");
                return false;
            }
            for (var i = 0; i < result.Texts.Count; i++)
            {
                try
                {
                    var source = result.Rows[i];
                    if (source.Count == 0) throw new InvalidOperationException("empty source row");
                    var temp = new Windows.UI.Input.Inking.InkStrokeContainer();
                    var row = new List<InkStroke>(source.Count);
                    foreach (var one in source)
                        if (RebuildStroke(one) is { } rebuilt) row.Add(rebuilt);

                    temp.AddStrokes(row);
                    if (row.Count != source.Count || temp.GetStrokes().Count != source.Count)
                        throw new InvalidOperationException("backup stroke count mismatch");
                    var isf = await InkSerializer.SaveAsync(temp);
                    if (isf is not { Length: > 0 }) throw new InvalidOperationException("empty ISF");
                    result.Texts[i].Strokes = isf;

                    InkProbe.Log($"BEAUTIFY backup row={i} src={source.Count} "
                                 + $"rebuilt={row.Count} inTemp={temp.GetStrokes().Count} isf={isf.Length}");
                }
                catch (Exception ex)
                {
                    InkProbe.Log($"BEAUTIFY backup failed -> abort row={i} {ex.GetType().Name} {ex.Message}");
                    return false;
                }
            }
        }

        // SaveAsync 可以切换线程；恢复后必须重新核对会话、容器、代次和原件集合。
        liveIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
        if (epoch != _beautifyEpoch || _active is not { } stillActive || !ReferenceEquals(_active, active)
            || !stillActive.Pages.Contains(page) || !ReferenceEquals(page.Container, container)
            || !requiredIds.IsSubsetOf(liveIds))
        {
            InkProbe.Log($"BEAUTIFY abort changed-before-commit page={page.Index}");
            return false;
        }

        // —— 原子提交：整个美化（规整 + 换文字）只记一步撤销。 ——
        // 先删笔画再摆文字：反过来会有一帧两份内容同时显示。
        var tidyOld = result.TidyPairs.SelectMany(p => p.Old).ToList();
        var tidyNew = result.TidyPairs.SelectMany(p => p.New).ToList();
        var removedOriginals = new List<InkStroke>();
        var addedNow = new List<InkStroke>();
        var wasInkEvents = _suppressInkEvents;
        var wasUndo = _suppressUndo;
        _suppressInkEvents = true;
        _suppressUndo = true;
        var applied = false;
        try
        {
            foreach (var pair in result.TidyPairs)
            {
                foreach (var s in pair.Old) removedOriginals.Add(s);
                RemoveStrokes(container, pair.Old);
                // 先登记再 Add：即便 AddStrokes 部分成功后才抛/少加，回滚也能把已进去的新笔移走。
                addedNow.AddRange(pair.New);
                container.AddStrokes(pair.New);
                var nowIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
                if (pair.New.Any(s => !nowIds.Contains(s.Id)))
                    throw new InvalidOperationException("tidy add not committed");
            }

            if (result.Any)
            {
                foreach (var s in result.Taken) removedOriginals.Add(s);
                RemoveStrokes(container, result.Taken);
                page.Texts.AddRange(result.Texts);
                RenderTexts(page);
                var afterIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
                if (result.Taken.Any(s => afterIds.Contains(s.Id)))
                    throw new InvalidOperationException("beautify source still present");
            }
            applied = true;
        }
        catch (Exception ex)
        {
            InkProbe.Log($"BEAUTIFY commit failed -> rollback {ex.GetType().Name} {ex.Message}");
            try
            {
                // 只移走本次已经加进去的对象，再按几何把本次移走的原件重建回容器。
                var stillThere = container.GetStrokes().Select(s => s.Id).ToHashSet();
                var undoAdded = addedNow.Where(s => stillThere.Contains(s.Id)).ToList();
                if (undoAdded.Count > 0) RemoveStrokes(container, undoAdded);
                foreach (var t in result.Texts) page.Texts.Remove(t);
                if (result.Any) RenderTexts(page);

                var restored = new List<InkStroke>(removedOriginals.Count);
                foreach (var s in removedOriginals)
                    if (RebuildStroke(s) is { } one) restored.Add(one);
                if (restored.Count > 0) container.AddStrokes(restored);
                InkProbe.Log($"BEAUTIFY rollback restored={restored.Count}/{removedOriginals.Count}");
            }
            catch (Exception rollbackEx)
            {
                InkProbe.Log($"BEAUTIFY ROLLBACK FAIL {rollbackEx.GetType().Name} {rollbackEx.Message}");
            }
        }
        finally
        {
            _suppressInkEvents = wasInkEvents;
            _suppressUndo = wasUndo;
        }
        if (!applied) return false;

        // 规整后的新笔有新的 Id，必须继续排除在自动识别之外；被换掉的文字原件已不在容器。
        foreach (var s in tidyNew) page.BeautifySettled.Add(s.Id);
        SettleBeautify(page, container, []);

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = page.Index,
                LayerId = ActiveLayerId(page),
                Added = tidyNew,
                Removed = removedOriginals,
                TextAdded = result.Texts
            });
        }

        MarkDirty(page.Index);

        InkProbe.Log($"BEAUTIFY page={page.Index} tool={_tool} lines={result.Texts.Count} "
                     + $"strokes={result.Taken.Count} tidy={result.TidyPairs.Count} "
                     + $"removed={removedOriginals.Count} font={_beautifyFont} safeMode={AppSettings.BeautifySafeMode}");

        SyncRestoreButton();
        if (_beautify && !lasso) ScheduleBeautify(page);

        return true;
    }

    /// <summary>
    /// 分析器瞬时失败后的有界指数退避。次数耗尽后保持笔迹未判定：
    /// 用户下一次落笔仍会重新尝试，而不是像旧版那样把这次失败写成永久终态。
    /// </summary>
    private void ArmBeautifyTransientRetry(PageView page)
    {
        if (_beautifyTransientFailures >= BeautifyRetryMax)
        {
            InkProbe.Log($"BEAUTIFY retry exhausted page={page.Index}; will retry on next stroke");
            _beautifyTransientFailures = 0;
            _beautifyPage = null;
            return;
        }

        _beautifyTransientFailures++;
        var delay = BeautifyRetryBaseMs * (1 << (_beautifyTransientFailures - 1));
        _beautifyPage = page;
        if (_beautifyTimer is not null)
        {
            _beautifyTimer.Stop();
            _beautifyTimer.Interval = TimeSpan.FromMilliseconds(delay);
            _beautifyTimer.Start();
        }
        InkProbe.Log($"BEAUTIFY retry armed page={page.Index} attempt={_beautifyTransientFailures} delay={delay}ms");
    }

    /// <summary>
    /// 1.8.1：手动套索美化的确认/改字对话框。没有“直接替换”的快捷键，默认按钮是保持手写；
    /// 只有用户点主按钮且文字非空才返回 true。改字后在原槽位重新量宽，不改变圈选对应的笔迹备份。
    /// </summary>
    private async Task<bool> ConfirmBeautifyPreviewAsync(BeautifyResult result)
    {
        var body = new StackPanel { Spacing = 10, MinWidth = 300 };
        body.Children.Add(new TextBlock
        {
            Text = "请核对系统识别结果。认错、缺字、多字时请直接改字，或点“保持手写”取消。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("TextPrimary")
        });

        var boxes = new List<TextBox>(result.Texts.Count);
        for (var i = 0; i < result.Texts.Count; i++)
        {
            body.Children.Add(new TextBlock
            {
                Text = result.Texts.Count == 1 ? "将替换为" : $"第 {i + 1} 段将替换为",
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondary")
            });
            var box = new TextBox
            {
                Text = result.Texts[i].Text,
                AcceptsReturn = false,
                MinWidth = 280,
                FontSize = 20,
                TextWrapping = TextWrapping.NoWrap
            };
            boxes.Add(box);
            body.Children.Add(box);
        }
        if (result.AnyTidy)
            body.Children.Add(new TextBlock
            {
                Text = $"另会将 {result.TidyPairs.Count} 组未定字的笔画做轻微规整（不改成印刷字）。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondary")
            });
        body.Children.Add(new TextBlock
        {
            Text = "提示：序号和标点建议留在手写层，只圈选要换成印刷体的汉字；修改后的文字将从最小可读字号重新适配原位置。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("TextTertiary")
        });

        var dialog = new FocusDialog
        {
            Title = "确认美化结果",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = Math.Clamp(Root.ActualHeight - 260, 180, 380),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            PrimaryButtonText = result.Any ? "按此文字替换" : "规整笔迹",
            CloseButtonText = "保持手写",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;

        for (var i = 0; i < boxes.Count && i < result.Texts.Count; i++)
        {
            var edited = boxes[i].Text?.Trim() ?? "";
            if (edited.Length == 0)
            {
                InkProbe.Log($"BEAUTIFY manual rejected empty text index={i}");
                return false;
            }
            var old = result.Texts[i].Text;
            if (!string.Equals(old, edited, StringComparison.Ordinal))
            {
                result.Texts[i].Text = edited;
                RefitTextToSlot(result.Texts[i]);
                InkProbe.Log($"BEAUTIFY manual corrected index={i} oldLen={old.Length} newLen={edited.Length}");
            }
        }
        return true;
    }

    /// <summary>套索选中的那一块 → 美化。只有整行都被圈中才会替换。</summary>
    private async void BeautifyLassoSelection()
    {
        if (_lassoOwner is not { } page || _lassoStrokes.Count == 0) return;

        var ids = _lassoStrokes.Select(s => s.Id).ToArray();
        ClearLasso();

        // 自动美化正在跑的时候 BeautifyPageAsync 会拒绝服务。
        // 直接弹「没有可以美化的内容」是在骗人——用户圈的就是字。
        // 等它跑完再试，最多一秒。
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (await BeautifyPageAsync(page, ids)) return;
            if (!_beautifying) break;
            await Task.Delay(250);
        }

        await ShowMessageAsync("没有可以美化的内容",
            "圈住的这部分识别不出可靠的中文。\n\n"
            + "套索圈多少就美化多少——只圈「电源是提供电压的装置」这样的汉字短语就行，"
            + "前面的「1.定义：」不用圈，它会保持手写。\n\n"
            + "但如果圈里含有数字、字母、公式、×√ 这类记号，识别结果会变成错字，"
            + "这种情况保持手写原样不动。");
    }

    // ==================== 自检：美化「各自独立」（0.9.18）====================

    /// <summary>
    /// 自检（--beautify-isolate-probe）：验证自动美化只动新写的字。
    ///
    /// <para>
    /// 现场问题：学生手写的「v甲 = s甲/t甲」被一整页重认吃成「墀 遹 坤 泣」。
    /// 这里按「老墨迹一批 → 跑一轮 / 什么都不写再跑一轮 / 补一批新墨迹再跑一轮」三段走，
    /// 只要老笔画的 id 在后两轮里一个都没少，就说明不再被整页重认。
    /// </para>
    ///
    /// <para>
    /// 只在指定页上造几笔、跑美化，不动别的页、不落盘。
    /// </para>
    /// </summary>
    public void BeautifyIsolateProbeForTest(int pageIndex = 0)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            NoteEntry? temp = null;

            try
            {
                // 这个自检要往页面上写笔画、还会把笔画美化成文字，
                // 绝不能落在用户的真实笔记上 —— 单独造一本自检笔记，跑完彻底删掉。
                temp = NoteLibrary.Current.CreateNote(null, "美化独立自检", PaperKind.Grid);
                await OpenEntryAsync(temp);
                await Task.Delay(2200);

                if (_active is not { } session || session.Pages.Count == 0)
                {
                    InkProbe.Log("ISOLATE no session");
                    return;
                }

                var page = session.Pages[0];
                ScrollToPage(0);
                await EnsurePageInkAsync(session, page);
                await Task.Delay(400);

                if (page.Container is not { } container)
                {
                    InkProbe.Log("ISOLATE no container");
                    return;
                }

                // 从零开始，免得上一轮的记账影响判断
                page.BeautifySettled.Clear();

                // ---- 第 1 轮：写「一个字」——不到自动美化的两字门槛，会保持手写 ----
                // 这正是用户报的场景：写完一行没被美化，接着写别的东西时不该回头重认它。
                var seed = container.GetStrokes().Count == 0 ? AddProbeGlyphs(container, 40, 60, 1) : 0;

                var beforeIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
                await BeautifyPageAsync(page, null);

                var oldIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
                var covered = beforeIds.Count > 0 && beforeIds.All(id => page.BeautifySettled.Contains(id));

                InkProbe.Log($"ISOLATE 1 seed={seed} before={beforeIds.Count} after={oldIds.Count} "
                             + $"texts={page.Texts.Count} settled={page.BeautifySettled.Count} "
                             + $"covered={covered}");

                if (oldIds.Count == 0)
                {
                    InkProbe.Log("ISOLATE 1 no strokes left, abort");
                    return;
                }

                // ---- 第 2 轮：一笔都不写再跑一次。全被排除 ⇒ 不该有任何一个字被替换 ----
                var texts1 = page.Texts.Count;
                await BeautifyPageAsync(page, null);

                var idleKept = container.GetStrokes().Count;
                var idleTexts = page.Texts.Count;
                InkProbe.Log($"ISOLATE 2 ink={idleKept} texts={idleTexts} "
                             + $"newTexts={idleTexts - texts1} "
                             + $"ok={idleKept == oldIds.Count && idleTexts == texts1}");

                // ---- 第 3 轮：在别处写两个能美化的字。老笔画必须一个不少 ----
                var added = AddProbeGlyphs(container, 40, 300, 2);
                var unsettled = HasUnsettledStrokes(page);

                await BeautifyPageAsync(page, null);

                var final = container.GetStrokes().Select(s => s.Id).ToHashSet();
                var lost = oldIds.Count(id => !final.Contains(id));
                var freshLeft = final.Count(id => !oldIds.Contains(id));

                InkProbe.Log($"ISOLATE 3 added={added} fresh={unsettled} ink={final.Count} "
                             + $"texts={page.Texts.Count} oldLost={lost} freshLeft={freshLeft} ok={lost == 0}");

                // ---- 第 4 轮：紧贴着老字那一行接着写两个字 ----
                // 这一轮才是排除逻辑的真正考场：识别器八成会把「老字 + 新字」看成同一个词，
                // 没有「已判定」清单的话，老字会跟着一片被美化删掉。
                // 保住了就说明 exclude 真的传到了判据里；新字这次可能美化了、也可能被保守跳过。
                var tight = AddProbeGlyphs(container, 78, 62, 2);
                await BeautifyPageAsync(page, null);

                var tightIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
                var tightLost = oldIds.Count(id => !tightIds.Contains(id));

                InkProbe.Log($"ISOLATE 4 tight={tight} ink={tightIds.Count} "
                             + $"texts={page.Texts.Count} oldLost={tightLost} ok={tightLost == 0}");

                var head = $"ISOLATE old={oldIds.Count} covered={covered} "
                           + $"idleOk={idleKept == oldIds.Count && idleTexts == texts1} "
                           + $"oldLost={lost} tightLost={tightLost}";
                InkProbe.Log("ISOLATE done " + head);
                Title = "PROBE " + head;
            }
            catch (Exception ex)
            {
                InkProbe.Log("ISOLATE fail " + ex);
            }
            finally
            {
                // 自检笔记用完就彻底删掉，不在库里留垃圾
                try
                {
                    if (temp is not null)
                    {
                        ShowHome();
                        await Task.Delay(600);
                        NoteLibrary.Current.DeleteForever(temp);
                        InkProbe.Log("ISOLATE temp removed");
                    }
                }
                catch (Exception ex)
                {
                    InkProbe.Log("ISOLATE temp cleanup fail " + ex.Message);
                }
            }
        });
    }

    /// <summary>
    /// 自检（--beautify-incremental-probe）：0.9.81 三段式验证「只认新写的、老字不碰」。
    ///
    /// <para>比老的 isolate 探针更严：老探针第 1 轮造一个字，在「单字也美化」默认开时
    /// 会被直接美化掉、没有老笔留下，验不到关键的第二轮。这里改成：
    /// ① 先写一批「老笔」并强制跑一轮让它们进入已判定（不管认没认出来）；
    /// ② 在别处写一批「新笔」再跑一轮 —— 从 BEAUTIFY feed 日志看 fed 是第二批的笔数、
    ///    不是整页笔数；③ 断言老笔 id 一个没少、没被替换成文字。</para>
    /// </summary>
    public void BeautifyIncrementalProbeForTest()
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            NoteEntry? temp = null;
            try
            {
                temp = NoteLibrary.Current.CreateNote(null, "美化增量自检", PaperKind.Grid);
                await OpenEntryAsync(temp);
                await Task.Delay(2200);

                if (_active is not { } session || session.Pages.Count == 0)
                {
                    InkProbe.Log("INCR no session");
                    return;
                }

                var page = session.Pages[0];
                ScrollToPage(0);
                await EnsurePageInkAsync(session, page);
                await Task.Delay(400);

                if (page.Container is not { } container)
                {
                    InkProbe.Log("INCR no container");
                    return;
                }

                page.BeautifySettled.Clear();

                // ---- 第 1 轮：写一批「认不准的乱线」当老笔 ----
                // 用交叉斜线/折线而不是字形，识别器认不出 → 保持手写 → 有老笔留下。
                // 这正是用户场景：写了一批不想美化（也没法美化）的字，之后不该被重认。
                AddProbeScribbles(container, 40, 80);
                await BeautifyPageAsync(page, null);

                // 活下来的老笔（认不准保持手写的那些）。被美化成文字的不算。
                var oldIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
                var texts1 = page.Texts.Count;
                InkProbe.Log($"INCR 1 old={oldIds.Count} texts={texts1} settled={page.BeautifySettled.Count}");

                if (oldIds.Count == 0)
                {
                    // 整批都被美化成文字了，没有老笔可验 —— 放一句结论直接收尾
                    InkProbe.Log("INCR 1 all-beautified, no old strokes to verify");
                    return;
                }

                // ---- 第 2 轮：在远处写一批新笔，再跑一轮 ----
                AddProbeGlyphs(container, 40, 500, 3);
                await BeautifyPageAsync(page, null);

                // ---- 断言：老笔一个没少、文字只可能来自新笔 ----
                var finalIds = container.GetStrokes().Select(s => s.Id).ToHashSet();
                var oldLost = oldIds.Count(id => !finalIds.Contains(id));
                InkProbe.Log($"INCR 2 oldLost={oldLost} texts={page.Texts.Count} "
                             + $"oldKept={oldIds.Count - oldLost}/{oldIds.Count} "
                             + $"ok={(oldLost == 0)}");

                // ---- 第 3 轮：模拟「用户撤销一次美化结果」----
                // 现场日志同一个位置连续三次被认成错字（仁逊→众扯→众扯），
                // 每次前面都紧跟着 UNDO rebuild：撤销把印刷字换回手写、笔换了新 Id，
                // 下一轮就被当成刚写的又认一遍。这里走真实的 ApplyUndoStep(reverse:true)，
                // 断言重建出来的笔进了 BeautifySettled，再跑一轮也不许被替换掉。
                var undoStage = container.GetStrokes().Take(3).ToList();
                var undoMarked = -1;
                var undoLost = -1;
                if (undoStage.Count > 0)
                {
                    var wasSuppress = _suppressInkEvents;
                    _suppressInkEvents = true;
                    try { RemoveStrokes(container, undoStage); }
                    finally { _suppressInkEvents = wasSuppress; }

                    var step = new UndoStep
                    {
                        Page = page.Index,   // 美化步骤本来就不记 LayerId，照现场走
                        Removed = undoStage,
                        TextAdded = [new TextObject
                        {
                            Text = "测", X = 0, Y = 0, FontSize = 12, Font = _beautifyFont
                        }]
                    };
                    ApplyUndoStep(step, reverse: true);

                    var restored = step.Removed.Select(s => s.Id).ToHashSet();
                    undoMarked = restored.Count(id => page.BeautifySettled.Contains(id));

                    await BeautifyPageAsync(page, null);
                    var after = container.GetStrokes().Select(s => s.Id).ToHashSet();
                    undoLost = restored.Count(id => !after.Contains(id));

                    InkProbe.Log($"INCR 3 restored={restored.Count} marked={undoMarked} "
                                 + $"reBeautified={undoLost} "
                                 + $"ok={(undoMarked == restored.Count && undoLost == 0)}");
                }

                var head = $"INCR old={oldIds.Count} oldLost={oldLost} "
                           + $"undoMarked={undoMarked} undoReLost={undoLost} "
                           + $"ok={(oldLost == 0 && undoMarked >= 0 && undoLost == 0)}";
                InkProbe.Log("INCR done " + head);
                Title = "PROBE " + head;
            }
            catch (Exception ex)
            {
                InkProbe.Log("INCR fail " + ex);
            }
            finally
            {
                try
                {
                    if (temp is not null)
                    {
                        ShowHome();
                        await Task.Delay(600);
                        NoteLibrary.Current.DeleteForever(temp);
                        InkProbe.Log("INCR temp removed");
                    }
                }
                catch (Exception ex)
                {
                    InkProbe.Log("INCR temp cleanup fail " + ex.Message);
                }
            }
        });
    }

    /// <summary>
    /// 自检用：造几条横竖斜交叉的乱线，识别器认不成汉字 —— 用来模拟「认不准、
    /// 保持手写」的老笔，验证它们不会被后续美化带走。
    /// </summary>
    private static int AddProbeScribbles(InkContainer container, double x0, double y0)
    {
        var attrs = new InkDrawingAttributes
        {
            Color = Windows.UI.Color.FromArgb(255, 30, 32, 36),
            Size = new Windows.Foundation.Size(2.4, 2.4),
            FitToCurve = true,
            IgnorePressure = true,
            PenTip = PenTipShape.Circle,
        };
        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(attrs);

        // 互相穿插、不成字形的折线：横竖都在，但不是任何汉字的部件结构
        var lines = new List<List<Windows.Foundation.Point>>
        {
            new() { new(x0, y0 + 3), new(x0 + 34, y0 + 27), new(x0 + 4, y0 + 31) },
            new() { new(x0 + 30, y0), new(x0 + 2, y0 + 22), new(x0 + 36, y0 + 34) },
            new() { new(x0 + 8, y0 + 2), new(x0 + 26, y0 + 12), new(x0 + 6, y0 + 24) },
        };
        var made = 0;
        foreach (var pts in lines)
        {
            var ink = new List<InkPoint>(pts.Count);
            foreach (var p in pts) ink.Add(new InkPoint(p, 0.5f));
            container.AddStroke(builder.CreateStrokeFromInkPoints(
                ink, System.Numerics.Matrix3x2.Identity));
            made++;
        }
        return made;
    }

    /// <summary>
    /// 自检用：在 (x0, y0) 附近造几个简单笔画（每个「字」三笔：横、竖、撇捺）。
    /// 只为凑出「一批墨迹」，能被识别成什么不重要 —— 断言看的是老笔画有没有被动过。
    /// </summary>
    /// <param name="glyphs">造几个字形状：1 = 单字（不到两字门槛、会保持手写），2 = 两个字。</param>
    private static int AddProbeGlyphs(InkContainer container, double x0, double y0, int glyphs = 2)
    {
        var attrs = new InkDrawingAttributes
        {
            Color = Windows.UI.Color.FromArgb(255, 30, 32, 36),
            Size = new Windows.Foundation.Size(2.4, 2.4),
            FitToCurve = true,
            IgnorePressure = true,
            PenTip = PenTipShape.Circle,
        };

        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(attrs);

        // 横向间隔 46 DIP：太近会被当成一个字的部件，太远会被切成两个单字
        var shapes = new List<List<Windows.Foundation.Point>>();
        for (var g = 0; g < Math.Max(1, glyphs); g++)
        {
            var bx = x0 + g * 46.0;
            shapes.Add([new(bx, y0 + 6), new(bx + 18, y0 + 4)]);                       // 横
            shapes.Add([new(bx + 9, y0), new(bx + 9.5, y0 + 26)]);                     // 竖
            shapes.Add([new(bx - 2, y0 + 30), new(bx + 8, y0 + 22), new(bx + 20, y0 + 30)]); // 撇捺
        }

        var made = 0;
        foreach (var pts in shapes)
        {
            if (pts.Count < 2) continue;

            var ink = new List<InkPoint>(pts.Count);
            foreach (var p in pts) ink.Add(new InkPoint(p, 0.5f));

            container.AddStroke(builder.CreateStrokeFromInkPoints(
                ink, System.Numerics.Matrix3x2.Identity));
            made++;
        }

        return made;
    }

    // ==================== 图形工具（0.4.16）====================
    // 画直线 / 矩形 / 圆形（可虚线）。和图片工具一样把笔从 InkPresenter 摘掉交给程序，
    // 按下→拖动→抬起时生成墨迹笔迹提交进活动层，和手写笔画一样能存盘 / 导出 PDF / 撤销。
    // 预览层 ShapePreview 用视口坐标；落笔时用 TransformToVisual(ink) 转成页内坐标提交。
    //
    // 避坑（与激光笔 / 橡皮 / 图片同源）：
    //  · ApplyPenInputTo 里把 Shape 也排除出「接笔」名单，否则笔会被 InkPresenter 吃掉，
    //    程序收不到指针，形状一个都画不出来。
    //  · OnViewportPressed 在设备分发之前就拦截 Shape，笔 / 手指都走「画形状」分支，
    //    不触发书写、不触发单指平移。

    // 0.9.120：Axes = 第一象限坐标系（原点在左下，X 向右、Y 向上，带箭头与 O）
    private enum ShapeKind { Line, Rect, Circle, Curve, Axes, Ray }

    private bool _shapeDrawing;
    private uint _shapePointerId;
    private PageView? _shapePage;
    private Windows.Foundation.Point _shapeStartView;
    private Windows.Foundation.Point _shapeCurView;
    private ShapeKind _shapeKind = ShapeKind.Line;
    private bool _shapeDashed;

    // 0.9.82：曲线记录整条拖动轨迹（视口坐标），抬笔时平滑成一条真墨迹。
    // 直线/矩形/圆只用 start+cur，不碰这个表。
    private readonly List<Windows.Foundation.Point> _shapeTrail = new();

    private Line? _shapePrevLine;
    private Rectangle? _shapePrevRect;
    private Ellipse? _shapePrevEllipse;
    private Polyline? _shapePrevCurve;

    // 坐标系预览：X/Y 两轴 + 4 条箭头短线（原点不标 O）
    private readonly List<Line> _shapeAxesPrevLines = new();

    // 光线预览：主段复用 _shapePrevLine，另加 2 条箭头翼
    private readonly List<Line> _shapeRayPrevWings = new();
    private double _shapeRayWingView;

    /// <summary>按下这一下之前，图形按钮是不是已经选中了：区分「第一次点」和「再点一次」。</summary>
    private bool _shapePressedWasChecked;

    /// <summary>当前开着的形状面板。留强引用，顺便防重复弹。</summary>
    private FocusDialog? _shapeDialog;

    private void ShapeButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // 和色点同一条理由：Click 触发时 RadioButton 已经把自己设成 Checked，
        // 只有按下瞬间读到的才是「点之前」的状态。
        _shapePressedWasChecked = ToolShape.IsChecked == true;
    }

    /// <summary>
    /// 图形按钮：还没选中时点一下 = 选中这个工具（画当前形状）；
    /// 已经选中时再点 = 弹形状面板。和工具栏「字体美化」同一个套路。
    /// </summary>
    private void Shape_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || !_shapePressedWasChecked) return;
        ShowShapeMenu();
    }

    /// <summary>
    /// 0.9.34：形状面板原来是 <c>Flyout</c> —— 它的 Popup 里只有那一小块面板，
    /// 在「自己新建的笔记页」上压不住独立合成层的墨迹，黑线会横穿面板
    /// （PDF 页的墨迹不在那一层，所以看起来正常，用户实测也是这个差别）。
    ///
    /// 改成 <see cref="FocusDialog"/>：窗口级 Popup + 铺满窗口的透明遮罩，
    /// 和粗细 / 笔感 / 调色盘是同一条已验证能盖住墨迹的路。
    /// 顺带对齐这几个小窗的规矩：贴图标下方、没有 ✓✕、点窗外或 Esc 收起。
    /// </summary>
    private void ShowShapeMenu()
    {
        if (_shapeDialog is not null) return;   // 已经开着就不重开

        FocusDialog? dialog = null;
        var panel = BuildShapePanel(() => dialog?.Hide());

        FocusDialog.SetAnchor(ToolShape);
        dialog = new FocusDialog
        {
            Title = "图形",
            Content = panel,
            QuickPanel = true,             // 编辑页工具栏小窗：右上角 ✓✕ 一个都不要
            CompactBadge = "选择即应用",
            XamlRoot = Root.XamlRoot,
            Anchor = ToolShape,
            // 面板里全是几何示意图，没有说明文字可清理
            StripExplanations = false
        };
        StyleDialog(dialog);
        _shapeDialog = dialog;
        _ = ShowShapePanelAsync(dialog);
    }

    private async Task ShowShapePanelAsync(FocusDialog dialog)
    {
        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            InkProbe.Log("SHAPE-PANEL fail " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_shapeDialog, dialog)) _shapeDialog = null;
            InkProbe.Log("SHAPE-PANEL close");
        }
    }

    /// <summary>
    /// 形状面板：上排挑形状（直线 / 矩形 / 圆 / 曲线 / 坐标系 / 光线），下排挑线型（实线 / 虚线）。
    ///
    /// 两排是正交的 —— 「虚线矩形」「虚线圆」「虚线曲线」这种组合照样画得出来。
    /// 原来那排文字按钮把虚线做成和形状并列的第四项，实际上只有直线能虚。
    /// 每一格只画几何示意图，不写汉字；选完自动收起。
    /// </summary>
    private StackPanel BuildShapePanel(Action close)
    {
        // 6×48 + 5×6 = 318（0.9.120 加了坐标系格，光线再加一格），显式写宽度，小窗才不会被撑成默认宽
        var panel = new StackPanel { Spacing = 8, Width = 318 };
        var shapeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var dashRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        ToggleButton? lineCell = null, rectCell = null, circleCell = null, curveCell = null, axesCell = null, rayCell = null;
        ToggleButton? solidCell = null, dashedCell = null;

        void Refresh()
        {
            PaintShapeCell(lineCell, _shapeKind == ShapeKind.Line);
            PaintShapeCell(rectCell, _shapeKind == ShapeKind.Rect);
            PaintShapeCell(circleCell, _shapeKind == ShapeKind.Circle);
            PaintShapeCell(curveCell, _shapeKind == ShapeKind.Curve);
            PaintShapeCell(axesCell, _shapeKind == ShapeKind.Axes);
            PaintShapeCell(rayCell, _shapeKind == ShapeKind.Ray);
            PaintShapeCell(solidCell, !_shapeDashed);
            PaintShapeCell(dashedCell, _shapeDashed);
        }

        void Pick(Action apply)
        {
            apply();
            Refresh();
            close();       // 选完立刻收起，和原来 Flyout 的行为一致
        }

        lineCell = ShapeCell("直线", DiagonalGlyph(), () => Pick(() => _shapeKind = ShapeKind.Line));
        rectCell = ShapeCell("矩形", RectGlyph(), () => Pick(() => _shapeKind = ShapeKind.Rect));
        circleCell = ShapeCell("圆", CircleGlyph(), () => Pick(() => _shapeKind = ShapeKind.Circle));
        curveCell = ShapeCell("曲线", CurveGlyph(), () => Pick(() => _shapeKind = ShapeKind.Curve));
        axesCell = ShapeCell("坐标系", AxesGlyph(), () => Pick(() => _shapeKind = ShapeKind.Axes));
        rayCell = ShapeCell("光线", RayGlyph(), () => Pick(() => _shapeKind = ShapeKind.Ray));

        // 线型这排用水平线：和上排的对角斜线在视觉上分得开，不会看成同一个东西
        solidCell = ShapeCell("实线", HorizontalGlyph(dashed: false), () => Pick(() => _shapeDashed = false));
        dashedCell = ShapeCell("虚线", HorizontalGlyph(dashed: true), () => Pick(() => _shapeDashed = true));

        shapeRow.Children.Add(lineCell);
        shapeRow.Children.Add(rectCell);
        shapeRow.Children.Add(circleCell);
        shapeRow.Children.Add(curveCell);
        shapeRow.Children.Add(axesCell);
        shapeRow.Children.Add(rayCell);

        dashRow.Children.Add(solidCell);
        dashRow.Children.Add(dashedCell);

        TextBlock SectionLabel(string text)
        {
            var label = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeService.Brush("TextSecondary"),
                Margin = new Thickness(2, 0, 0, 0)
            };
            return label;
        }

        panel.Children.Add(SectionLabel("形状"));
        panel.Children.Add(shapeRow);
        panel.Children.Add(SectionLabel("线型"));
        panel.Children.Add(dashRow);

        Refresh();
        return panel;
    }

    /// <summary>面板里的一格：46×40 的方形按钮，悬停底和选中底复用工具栏那套模板。</summary>
    private ToggleButton ShapeCell(string tip, Canvas glyph, Action pick)
    {
        var btn = new ToggleButton
        {
            // 复用工具栏那套「背景只由代码控制」的模板：默认 ToggleButton 样式会用
            // 自己的 Checked 高亮，和这里手工刷的选中底打架
            Style = ThemeService.Find("ToolToggle") as Style,
            Width = 48,
            Height = 44,
            Content = glyph
        };

        // 文字只出现在悬浮提示和无障碍名字里，界面上不显示
        ToolTipService.SetToolTip(btn, tip);
        AutomationProperties.SetName(btn, tip);

        btn.Click += (_, _) => pick();
        return btn;
    }

    /// <summary>点亮 / 熄灭面板里的一格：选中 = 主色浅底 + 主色图形。</summary>
    private void PaintShapeCell(ToggleButton? btn, bool on)
    {
        if (btn is null) return;

        btn.Background = on ? Res("AccentSoft") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        if (btn.Content is Panel host)
        {
            var stroke = on ? Res("Accent") : Res("IconNormal");
            foreach (var child in host.Children)
                if (child is Shape s) s.Stroke = stroke;
        }
    }

    /// <summary>20×20 的画布，面板里的示意图都画在这上面。</summary>
    private static Canvas ShapeGlyphHost() => new() { Width = 20, Height = 20 };

    /// <summary>直线：一条对角斜线。</summary>
    private static Canvas DiagonalGlyph()
    {
        var host = ShapeGlyphHost();
        host.Children.Add(new Line
        {
            X1 = 3.5,
            Y1 = 16.5,
            X2 = 16.5,
            Y2 = 3.5,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        return host;
    }

    /// <summary>线型：一条水平线，dashed 时是虚线。</summary>
    private static Canvas HorizontalGlyph(bool dashed)
    {
        var host = ShapeGlyphHost();
        var line = new Line
        {
            X1 = 3,
            Y1 = 10,
            X2 = 17,
            Y2 = 10,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        if (dashed) line.StrokeDashArray = new DoubleCollection { 2.2, 1.8 };
        host.Children.Add(line);
        return host;
    }

    /// <summary>矩形轮廓。</summary>
    private static Canvas RectGlyph()
    {
        var host = ShapeGlyphHost();
        var rect = new Rectangle
        {
            Width = 14,
            Height = 11,
            StrokeThickness = 1.5,
            RadiusX = 1.5,
            RadiusY = 1.5
        };
        Canvas.SetLeft(rect, 3);
        Canvas.SetTop(rect, 4.5);
        host.Children.Add(rect);
        return host;
    }

    /// <summary>圆轮廓。</summary>
    private static Canvas CircleGlyph()
    {
        var host = ShapeGlyphHost();
        var ellipse = new Ellipse { Width = 13, Height = 13, StrokeThickness = 1.5 };
        Canvas.SetLeft(ellipse, 3.5);
        Canvas.SetTop(ellipse, 3.5);
        host.Children.Add(ellipse);
        return host;
    }

    /// <summary>曲线：一条 S 形贝塞尔（面板里只画示意，落笔走真实轨迹）。</summary>
    private static Canvas CurveGlyph()
    {
        var host = ShapeGlyphHost();
        var path = new Microsoft.UI.Xaml.Shapes.Path
        {
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = new PathGeometry
            {
                Figures = new PathFigureCollection
                {
                    new PathFigure
                    {
                        StartPoint = new Windows.Foundation.Point(3, 15),
                        Segments = new PathSegmentCollection
                        {
                            new BezierSegment
                            {
                                Point1 = new Windows.Foundation.Point(3, 5),
                                Point2 = new Windows.Foundation.Point(17, 15),
                                Point3 = new Windows.Foundation.Point(17, 5)
                            }
                        }
                    }
                }
            }
        };
        host.Children.Add(path);
        return host;
    }

    /// <summary>0.9.120 坐标系图标：只画第一象限，原点在左下，X 向右、Y 向上。</summary>
    private static Canvas AxesGlyph()
    {
        var host = ShapeGlyphHost();
        void Seg(double x1, double y1, double x2, double y2) => host.Children.Add(new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });
        const double ox = 4, oy = 16, ex = 18, ey = 3;   // 原点 / X 末端 / Y 末端（屏幕 Y 向下）
        Seg(ox, oy, ex, oy);                              // X 轴
        Seg(ox, oy, ox, ey);                              // Y 轴
        Seg(ex, oy, ex - 2.4, oy - 1.2);                  // X 箭头（小一点，别抢轴线）
        Seg(ex, oy, ex - 2.4, oy + 1.2);
        Seg(ox, ey, ox - 1.2, ey + 2.4);                  // Y 箭头
        Seg(ox, ey, ox + 1.2, ey + 2.4);
        return host;
    }

    /// <summary>光线面板图标：斜线 + 中后段方向箭头，和纯斜线的「直线」一眼分得开。</summary>
    private static Canvas RayGlyph()
    {
        var host = ShapeGlyphHost();
        var a = new Windows.Foundation.Point(3, 16);
        var b = new Windows.Foundation.Point(17, 4);
        var g = RayArrowGeometry(a, b, 4.6);
        host.Children.Add(new Line
        {
            X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        host.Children.Add(new Polyline
        {
            Points = new PointCollection
            {
                new(g.w1X, g.w1Y), new(g.tipX, g.tipY), new(g.w2X, g.w2Y)
            },
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        return host;
    }

    /// <summary>光线箭头翼长（页内 DIP）：随笔宽缩放，夹在 8~15 DIP，醒目但不像两把剪刀。</summary>
    private static double RayArrowWing(double penWidth)
        => Math.Clamp(penWidth * 3.5, 8.0, 15.0);

    /// <summary>
    /// 光线箭头几何：尖端落在线段 72% 处（物理课本里光线箭头在中后段表示传播方向，
    /// 光线本体还能继续往前延伸）；两翼从尖端往回折，且不超过线长 20%，短线不会长出大箭头。
    /// </summary>
    private static (double tipX, double tipY, double w1X, double w1Y, double w2X, double w2Y)
        RayArrowGeometry(Windows.Foundation.Point a, Windows.Foundation.Point b, double maxWing)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        var ux = len > 1e-6 ? dx / len : 1.0;
        var uy = len > 1e-6 ? dy / len : 0.0;
        var nx = -uy;
        var ny = ux;
        var tipX = a.X + dx * 0.72;
        var tipY = a.Y + dy * 0.72;
        var wing = Math.Min(maxWing, len * 0.20);
        var half = wing * 0.38;
        var bx = tipX - wing * ux;
        var by = tipY - wing * uy;
        return (tipX, tipY, bx + half * nx, by + half * ny, bx - half * nx, by - half * ny);
    }

    /// <summary>
    /// 坐标系箭头翼长：预览和落笔共用这一套，所见即所得。
    /// 按短边 4%、封顶 4 DIP（原来封顶 10 DIP，用细笔时翼线能有笔宽的七八倍，
    /// 看着像两把剪刀）。极小图保底 2 DIP 且不超过短边 1/5。
    /// </summary>
    private static double AxesArrowWing(double w, double h)
    {
        var side = Math.Min(w, h);
        var wing = side * 0.04;
        if (wing < 2) wing = Math.Min(2, side * 0.2);
        return Math.Min(4, wing);
    }

    private void CancelShapeDraw()
    {
        if (!_shapeDrawing) return;
        _shapeDrawing = false;
        _shapeTrail.Clear();
        ShapePreview.Visibility = Visibility.Collapsed;
    }

    /// <summary>按下：命中某页才画，否则返回 false 交给默认逻辑（平移等）。</summary>
    private bool ShapePointerDown(Windows.Foundation.Point view, uint pointerId)
    {
        if (_active is not { } session) return false;

        PageView? page = null;
        foreach (var p in session.Pages)
            if (PosInFrame(p, view)) { page = p; break; }

        if (page is null) return false;

        _shapePage = page;
        _shapeStartView = view;
        _shapeCurView = view;
        _shapeDrawing = true;
        _shapePointerId = pointerId;
        _shapeTrail.Clear();
        _shapeTrail.Add(view);

        ShowShapePreview();
        UpdateShapePreview(view, view);
        return true;
    }

    private void ShapePointerMove(Windows.Foundation.Point view)
    {
        if (!_shapeDrawing || _shapePage is null) return;
        _shapeCurView = view;

        if (_shapeKind == ShapeKind.Curve)
        {
            // 轨迹抽稀：视口坐标下相邻点不足 1.5 DIP 就丢掉，防止触控笔高频采样
            // 把点表撑爆（后面拟合还要做 RDP + 样条采样）
            if (_shapeTrail.Count == 0 || Dist(_shapeTrail[^1], view) >= 1.5)
                _shapeTrail.Add(view);
        }

        UpdateShapePreview(_shapeStartView, view);
    }

    private void ShapePointerUp()
    {
        if (!_shapeDrawing || _shapePage is null) return;
        _shapeDrawing = false;
        CommitShape();
        ShapePreview.Visibility = Visibility.Collapsed;
    }

    private void ShowShapePreview()
    {
        if (_shapePrevLine is null)
        {
            var attr = CurrentInkAttributes();
            var thick = Math.Max(1.5, attr.Size.Width * (_zoom > 0 ? _zoom : 1));
            var stroke = (Brush)Res("Accent");

            _shapePrevLine = new Line
            {
                Stroke = stroke,
                StrokeThickness = thick,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            _shapePrevRect = new Rectangle
            {
                Stroke = stroke,
                StrokeThickness = thick,
                IsHitTestVisible = false
            };
            _shapePrevEllipse = new Ellipse
            {
                Stroke = stroke,
                StrokeThickness = thick,
                IsHitTestVisible = false
            };
            _shapePrevCurve = new Polyline
            {
                Stroke = stroke,
                StrokeThickness = thick,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            ShapePreview.Children.Add(_shapePrevLine);
            ShapePreview.Children.Add(_shapePrevRect);
            ShapePreview.Children.Add(_shapePrevEllipse);
            ShapePreview.Children.Add(_shapePrevCurve);

            // 坐标系预览件：6 条线（两轴 + 四个箭头翼），原点不标字母
            for (var i = 0; i < 6; i++)
            {
                var ln = new Line
                {
                    Stroke = stroke,
                    StrokeThickness = thick,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed
                };
                _shapeAxesPrevLines.Add(ln);
                ShapePreview.Children.Add(ln);
            }

            // 光线预览：2 条箭头翼（主段复用 _shapePrevLine）
            for (var i = 0; i < 2; i++)
            {
                var ln = new Line
                {
                    Stroke = stroke,
                    StrokeThickness = thick,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed
                };
                _shapeRayPrevWings.Add(ln);
                ShapePreview.Children.Add(ln);
            }
            var z0 = _zoom > 0 ? _zoom : 1;
            _shapeRayWingView = RayArrowWing(attr.Size.Width) * z0;
        }
        ShapePreview.Visibility = Visibility.Visible;
    }

    private void UpdateShapePreview(Windows.Foundation.Point a, Windows.Foundation.Point b)
    {
        if (_shapePrevLine is null) return;

        var axes = _shapeKind == ShapeKind.Axes;
        var ray = _shapeKind == ShapeKind.Ray;
        _shapePrevLine.Visibility = _shapeKind == ShapeKind.Line || ray ? Visibility.Visible : Visibility.Collapsed;
        _shapePrevLine.StrokeDashArray = null;
        _shapePrevRect.Visibility = _shapeKind == ShapeKind.Rect ? Visibility.Visible : Visibility.Collapsed;
        _shapePrevEllipse.Visibility = _shapeKind == ShapeKind.Circle ? Visibility.Visible : Visibility.Collapsed;
        if (_shapePrevCurve is not null)
            _shapePrevCurve.Visibility = _shapeKind == ShapeKind.Curve ? Visibility.Visible : Visibility.Collapsed;
        foreach (var ln in _shapeAxesPrevLines) ln.Visibility = axes ? Visibility.Visible : Visibility.Collapsed;
        foreach (var ln in _shapeRayPrevWings) ln.Visibility = ray ? Visibility.Visible : Visibility.Collapsed;

        // 0.9.120 坐标系：拖出第一象限矩形，原点在左下 (x0,y1)，X 向右、Y 向上。
        if (axes)
        {
            var x0 = Math.Min(a.X, b.X);
            var x1 = Math.Max(a.X, b.X);
            var y0 = Math.Min(a.Y, b.Y);
            var y1 = Math.Max(a.Y, b.Y);
            // 预览是视口坐标、落笔是页内坐标：先除缩放还原成页内尺寸算翼长，再乘回去，
            // 这样任何缩放级别下预览和抬笔后的箭头都一样大。
            var z = _zoom > 0 ? _zoom : 1;
            var wing = AxesArrowWing(Math.Abs(x1 - x0) / z, Math.Abs(y1 - y0) / z) * z;
            // 线序与 BuildAxesStrokes 一致：X轴 / Y轴 / X两翼 / Y两翼
            var segs = new (double x1, double y1, double x2, double y2)[]
            {
                (x0, y1, x1, y1),                 // X 轴
                (x0, y1, x0, y0),                 // Y 轴
                (x1, y1, x1 - wing, y1 - wing * 0.5),
                (x1, y1, x1 - wing, y1 + wing * 0.5),
                (x0, y0, x0 - wing * 0.5, y0 + wing),
                (x0, y0, x0 + wing * 0.5, y0 + wing),
            };
            for (var i = 0; i < _shapeAxesPrevLines.Count && i < segs.Length; i++)
            {
                var s = segs[i];
                var ln = _shapeAxesPrevLines[i];
                ln.X1 = s.x1; ln.Y1 = s.y1; ln.X2 = s.x2; ln.Y2 = s.y2;
            }
            return;
        }

        if (_shapeKind == ShapeKind.Curve)
        {
            if (_shapePrevCurve is null) return;
            // 预览也走拟合，所见即所得：拖的时候看到的就是抬笔后的平滑曲线，
            // 不是锯齿轨迹 → 抬笔才突然变顺滑那种"货不对板"。
            var pts = new PointCollection();
            foreach (var p in FitSmoothCurve(_shapeTrail)) pts.Add(p);
            _shapePrevCurve.Points = pts;
            return;
        }

        if (ray)
        {
            var z = _zoom > 0 ? _zoom : 1;
            var dash = Math.Max(6.0, CurrentInkAttributes().Size.Width * 2.5) * z;
            if (_shapeDashed) _shapePrevLine.StrokeDashArray = new DoubleCollection { dash, dash * 0.8 };
            var g = RayArrowGeometry(a, b, _shapeRayWingView);
            _shapePrevLine.X1 = a.X; _shapePrevLine.Y1 = a.Y;
            _shapePrevLine.X2 = b.X; _shapePrevLine.Y2 = b.Y;
            var wings = new (double x1, double y1, double x2, double y2)[]
            {
                (g.w1X, g.w1Y, g.tipX, g.tipY),
                (g.w2X, g.w2Y, g.tipX, g.tipY)
            };
            for (var i = 0; i < _shapeRayPrevWings.Count && i < wings.Length; i++)
            {
                var s = wings[i];
                var ln = _shapeRayPrevWings[i];
                ln.X1 = s.x1; ln.Y1 = s.y1; ln.X2 = s.x2; ln.Y2 = s.y2;
            }
            return;
        }

        if (_shapeKind == ShapeKind.Line)
        {
            _shapePrevLine.X1 = a.X; _shapePrevLine.Y1 = a.Y;
            _shapePrevLine.X2 = b.X; _shapePrevLine.Y2 = b.Y;
        }
        else
        {
            var x = Math.Min(a.X, b.X);
            var y = Math.Min(a.Y, b.Y);
            var w = Math.Abs(a.X - b.X);
            var h = Math.Abs(a.Y - b.Y);
            var el = _shapeKind == ShapeKind.Rect ? (FrameworkElement)_shapePrevRect : _shapePrevEllipse;
            el.SetValue(Canvas.LeftProperty, x);
            el.SetValue(Canvas.TopProperty, y);
            el.Width = w;
            el.Height = h;
        }
    }

    private void CommitShape()
    {
        if (_shapePage is not { } page) return;

        // 点一下没拖出来 → 当取消，不落笔。
        // 曲线看整条轨迹的长度：画个 S / 弧线时起止点可能很近，按起止点判会误杀。
        var tooSmall = _shapeKind == ShapeKind.Curve
            ? TrailLength(_shapeTrail) < 8
            : Math.Abs(_shapeStartView.X - _shapeCurView.X) < 3
              && Math.Abs(_shapeStartView.Y - _shapeCurView.Y) < 3;
        if (tooSmall) return;

        if (page.Ink is not { } ink || page.Container is not { } container) return;

        var attr = CurrentInkAttributes();
        try
        {
            var toPage = Viewport.TransformToVisual(ink);
            var pa = toPage.TransformPoint(_shapeStartView);
            var pb = toPage.TransformPoint(_shapeCurView);

            List<InkStroke> strokes;
            if (_shapeKind == ShapeKind.Curve)
            {
                var pageTrail = _shapeTrail.Select(p => toPage.TransformPoint(p)).ToList();
                strokes = BuildShapeStrokes(FitSmoothCurve(pageTrail), _shapeDashed, attr);
            }
            else if (_shapeKind == ShapeKind.Axes)
            {
                strokes = BuildAxesStrokes(pa, pb, attr);
            }
            else if (_shapeKind == ShapeKind.Ray)
            {
                strokes = BuildRayStrokes(pa, pb, _shapeDashed, attr);
            }
            else
            {
                strokes = BuildShapeStrokes(pa, pb, _shapeKind, _shapeDashed, attr);
            }
            if (strokes.Count == 0) return;

            foreach (var s in strokes) container.AddStroke(s);

            // 0.9.120：图形工具造出的规则形状不是字，记账为已判定，自动美化不再碰它们
            // （否则直线/圆会被 digit-tidy 当成「一」「0」偷偷规整掉）。
            foreach (var s in strokes) page.BeautifySettled.Add(s.Id);

            _active?.Dirty.Add(page.Index);
            if (!_suppressUndo)
                Record(new UndoStep { Page = page.Index, LayerId = ActiveLayerId(page), Added = strokes });
            ScheduleSave();

            // 0.9.58 图形工具直线：画完给「两端点圆点」手柄（拖端点改长度 / 方向），
            // 复用一笔成型的 SnapShape(Line) + ShowSnapHandles，不再用套索矩形框。
            // 矩形 / 圆保持原来的套索选中（移动 / 旋转 / 缩放 / 删除）。
            if (_shapeKind == ShapeKind.Line)
            {
                // 清掉上一次画矩形/圆留下的套索选中，免得旧框与端点手柄叠加、抢指针
                ClearLasso();

                var shape = new SnapShape
                {
                    Kind = SnapKind.Line,
                    Closed = false,
                    Vertices = [pa, pb],
                    Dashed = _shapeDashed
                };
                ShowSnapHandles(page, shape, strokes, page.Index, ActiveLayerId(page));
            }
            else
            {
                // 0.4.17 画完即选中：立即给出移动 / 旋转 / 缩放 / 删除手柄，
                // 与套索选中共用同一套交互（_lasso* 状态）。切工具时 ApplyTool 会清掉。
                _lassoStrokes.Clear();
                _lassoStrokes.AddRange(strokes);
                _lassoTexts.Clear();
                _lassoImages.Clear();
                _lassoOwner = page;
                _lassoIsShapeSelection = true;
                _lassoShapeLabel = ShapeKindName(_shapeKind);

                if (page.Lasso is { } lassoLayer && lassoLayer.Visibility != Visibility.Visible)
                    lassoLayer.Visibility = Visibility.Visible;

                RefitLassoBox(page);
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log($"SHAPE commit failed: {ex.GetType().Name}");
        }
    }

    private static string ShapeKindName(ShapeKind kind) => kind switch
    {
        ShapeKind.Line => "直线",
        ShapeKind.Rect => "矩形",
        ShapeKind.Circle => "圆",
        ShapeKind.Curve => "曲线",
        ShapeKind.Axes => "坐标系",
        ShapeKind.Ray => "光线",
        _ => "图形"
    };

    private static List<InkStroke> BuildShapeStrokes(Windows.Foundation.Point pa, Windows.Foundation.Point pb,
        ShapeKind kind, bool dashed, InkDrawingAttributes attr)
        => BuildShapeStrokes(OutlinePoints(kind, pa, pb), dashed, attr);

    private static List<InkStroke> BuildShapeStrokes(List<Windows.Foundation.Point> outline,
        bool dashed, InkDrawingAttributes attr)
    {
        var strokes = new List<InkStroke>();
        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(attr);

        if (!dashed)
        {
            // ⚠️ CreateStrokeFromInkPoints 自带曲线拟合：只喂角点会把直角拟成弧线
            //（0.4.16 实测矩形画出来是个圆角团）。实线轮廓也按 2 DIP 加密，
            // 点够密拟合就没了发挥空间，直角才能立得住。虚线模式本来就加密，所以一直正常。
            var pts = Densify(outline, 2.0).Select(p => new InkPoint(p, 0.5f)).ToList();
            if (pts.Count >= 2)
                strokes.Add(builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity));
            return strokes;
        }

        // 虚线：把轮廓按弧长切成「实线 + 空白」交替的短笔迹
        var dense = Densify(outline, 2.0);
        var dash = Math.Max(6.0, attr.Size.Width * 2.5);
        var gap = dash * 0.8;
        double phase = 0;
        var cur = new List<InkPoint>();
        var on = true;

        for (var i = 0; i < dense.Count; i++)
        {
            var p = dense[i];
            if (phase < dash)
            {
                if (!on) { cur = new List<InkPoint>(); on = true; }
                cur.Add(new InkPoint(p, 0.5f));
            }
            else if (on)
            {
                if (cur.Count >= 2)
                    strokes.Add(builder.CreateStrokeFromInkPoints(cur, System.Numerics.Matrix3x2.Identity));
                on = false;
            }

            if (i > 0)
            {
                phase += Dist(dense[i - 1], p);
                if (phase >= dash + gap) phase -= dash + gap;
            }
        }
        if (on && cur.Count >= 2)
            strokes.Add(builder.CreateStrokeFromInkPoints(cur, System.Numerics.Matrix3x2.Identity));

        return strokes;
    }

    /// <summary>
    /// 光线：一条带方向箭头的直线。主段按实线 / 虚线走 <see cref="BuildShapeStrokes"/>，
    /// 箭头两翼始终是实线（免得虚线把箭头切碎），各成一笔，和主段一起存盘 / 撤销。
    /// </summary>
    private static List<InkStroke> BuildRayStrokes(Windows.Foundation.Point pa,
        Windows.Foundation.Point pb, bool dashed, InkDrawingAttributes attr)
    {
        var strokes = BuildShapeStrokes(new List<Windows.Foundation.Point> { pa, pb }, dashed, attr);
        var g = RayArrowGeometry(pa, pb, RayArrowWing(attr.Size.Width));
        var tip = new Windows.Foundation.Point(g.tipX, g.tipY);
        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(attr);
        InkStroke Seg(Windows.Foundation.Point a, Windows.Foundation.Point b)
        {
            var pts = Densify([a, b], 2.0).Select(p => new InkPoint(p, 0.5f)).ToList();
            return builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);
        }
        strokes.Add(Seg(new Windows.Foundation.Point(g.w1X, g.w1Y), tip));
        strokes.Add(Seg(new Windows.Foundation.Point(g.w2X, g.w2Y), tip));
        return strokes;
    }

    /// <summary>
    /// 第一象限坐标系：原点在拖动框左下角，X 轴向右、Y 轴向上，各带箭头，
    /// 原点不标字母。每部分各成一笔（系统墨迹按笔保存/撤销，互不影响）。
    /// </summary>
    private static List<InkStroke> BuildAxesStrokes(Windows.Foundation.Point pa,
        Windows.Foundation.Point pb, InkDrawingAttributes attr)
    {
        var strokes = new List<InkStroke>();
        var x0 = Math.Min(pa.X, pb.X);
        var x1 = Math.Max(pa.X, pb.X);
        var y0 = Math.Min(pa.Y, pb.Y);
        var y1 = Math.Max(pa.Y, pb.Y);
        var w = x1 - x0;
        var h = y1 - y0;
        if (w < 8 || h < 8) return strokes;

        var wing = AxesArrowWing(w, h);

        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(attr);
        InkStroke Seg(Windows.Foundation.Point a, Windows.Foundation.Point b)
        {
            var pts = Densify([a, b], 2.0).Select(p => new InkPoint(p, 0.5f)).ToList();
            return builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);
        }

        var origin = new Windows.Foundation.Point(x0, y1);
        var xEnd = new Windows.Foundation.Point(x1, y1);
        var yEnd = new Windows.Foundation.Point(x0, y0);

        strokes.Add(Seg(origin, xEnd));                                   // X 轴
        strokes.Add(Seg(origin, yEnd));                                   // Y 轴
        strokes.Add(Seg(xEnd, new Windows.Foundation.Point(x1 - wing, y1 - wing * 0.5))); // X 箭头两翼
        strokes.Add(Seg(xEnd, new Windows.Foundation.Point(x1 - wing, y1 + wing * 0.5)));
        strokes.Add(Seg(yEnd, new Windows.Foundation.Point(x0 - wing * 0.5, y0 + wing))); // Y 箭头两翼
        strokes.Add(Seg(yEnd, new Windows.Foundation.Point(x0 + wing * 0.5, y0 + wing)));

        return strokes;
    }

    private static List<Windows.Foundation.Point> OutlinePoints(ShapeKind kind,
        Windows.Foundation.Point pa, Windows.Foundation.Point pb)
    {
        var pts = new List<Windows.Foundation.Point>();

        // 曲线不走这里（CommitShape 直接用拖动轨迹）；留个退化直线兜底，
        // 免得将来有人误调用时画出个椭圆来。
        // 坐标系 / 光线各走专用多笔；这里兜底退化成一条对角线，绝不当圆画
        if (kind is ShapeKind.Line or ShapeKind.Curve or ShapeKind.Axes or ShapeKind.Ray)
        {
            pts.Add(pa);
            pts.Add(pb);
            return pts;
        }

        var x0 = Math.Min(pa.X, pb.X); var y0 = Math.Min(pa.Y, pb.Y);
        var x1 = Math.Max(pa.X, pb.X); var y1 = Math.Max(pa.Y, pb.Y);

        if (kind == ShapeKind.Rect)
        {
            pts.Add(new Windows.Foundation.Point(x0, y0));
            pts.Add(new Windows.Foundation.Point(x1, y0));
            pts.Add(new Windows.Foundation.Point(x1, y1));
            pts.Add(new Windows.Foundation.Point(x0, y1));
            pts.Add(new Windows.Foundation.Point(x0, y0));   // 闭合
            return pts;
        }

        // 圆形：包围盒里的椭圆
        var cx = (x0 + x1) / 2.0; var cy = (y0 + y1) / 2.0;
        var rx = (x1 - x0) / 2.0; var ry = (y1 - y0) / 2.0;
        var n = Math.Max(28, (int)(2 * Math.PI * Math.Max(rx, ry) / 6));
        for (var i = 0; i <= n; i++)
        {
            var t = 2 * Math.PI * i / n;
            pts.Add(new Windows.Foundation.Point(cx + rx * Math.Cos(t), cy + ry * Math.Sin(t)));
        }
        return pts;
    }

    /// <summary>
    /// 自检（<c>--shape-curve-probe</c>）：造一条带手抖噪声的正弦 S 形轨迹，
    /// 验证 RDP 把抖动点滤掉（关键点远少于原始点）、Catmull-Rom 重建的曲线
    /// 比原始轨迹更贴近理想曲线，且实线 / 虚线都真的产出笔迹。
    /// </summary>
    public void ShapeCurveProbeForTest()
    {
        try
        {
            var trail = new List<Windows.Foundation.Point>();
            for (var i = 0; i <= 80; i++)
            {
                var t = i / 80.0;
                var x = 100 + t * 300;
                var y = 300 + 70 * Math.Sin(t * 2 * Math.PI);
                // ±6 DIP 的确定性手抖（模拟用户画不直）
                var jitter = 6 * Math.Sin(i * 2.4) * Math.Cos(i * 0.7);
                trail.Add(new Windows.Foundation.Point(x, y + jitter));
            }

            var keys = RdpSimplify(trail, 8.0);
            var smooth = FitSmoothCurve(trail);

            // 平滑度＝相邻采样点方向的平均转角（弧度）。手抖轨迹来回拐，值大；
            // 样条曲线方向连续变化，值小。比「贴近理想曲线」更能反映「顺不顺」。
            static double Roughness(List<Windows.Foundation.Point> pts)
            {
                double sum = 0;
                for (var i = 2; i < pts.Count; i++)
                {
                    var a = Math.Atan2(pts[i - 1].Y - pts[i - 2].Y, pts[i - 1].X - pts[i - 2].X);
                    var b = Math.Atan2(pts[i].Y - pts[i - 1].Y, pts[i].X - pts[i - 1].X);
                    var d = b - a;
                    while (d > Math.PI) d -= 2 * Math.PI;
                    while (d < -Math.PI) d += 2 * Math.PI;
                    sum += Math.Abs(d);
                }
                return pts.Count < 3 ? 0 : sum / (pts.Count - 2);
            }

            var rawRough = Roughness(trail);
            var fitRough = Roughness(smooth);
            var attr = CurrentInkAttributes();
            var solid = BuildShapeStrokes(smooth, false, attr);
            var dashed = BuildShapeStrokes(smooth, true, attr);

            InkProbe.Log($"CURVE-PROBE trail={trail.Count} keys={keys.Count} smooth={smooth.Count} "
                       + $"rough={rawRough:F3}->{fitRough:F3} "
                       + $"solid={solid.Count} dashed={dashed.Count} "
                       + $"ok={keys.Count < trail.Count / 3 && fitRough < rawRough * 0.5 && solid.Count > 0 && dashed.Count > 0}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("CURVE-PROBE fail " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>曲线轨迹长度（视口 DIP），用于「点一下没拖出来」的取消判据。</summary>
    private static double TrailLength(List<Windows.Foundation.Point> trail)
    {
        double total = 0;
        for (var i = 1; i < trail.Count; i++) total += Dist(trail[i - 1], trail[i]);
        return total;
    }

    /// <summary>
    /// 0.9.83 曲线拟合：RDP 抽骨架关键点 → Catmull-Rom 样条重新采样。
    /// 和 0.9.82 的 Chaikin 磨角不同——Chaikin 每个点都留着，手抖只是被削平，
    /// 形状还是跟着手走；这里先把抖动点整个丢掉，只留决定走势的少数关键点，
    /// 再用 C1 连续的样条穿过它们，落笔是一条真正「比手稳」的平滑曲线。
    /// 预览也走这条链路，所见即所得。
    /// </summary>
    private static List<Windows.Foundation.Point> FitSmoothCurve(List<Windows.Foundation.Point> trail)
    {
        if (trail.Count < 3) return trail;

        // RDP 容差：轨迹包围盒对角线 × 2.5%，夹在 4~12 DIP。
        // 太小 → 手抖点全留下（等于没拟合）；太大 → 真弯曲被抹平。
        var minX = trail[0].X; var maxX = minX;
        var minY = trail[0].Y; var maxY = minY;
        foreach (var p in trail)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        var diag = Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY));
        var eps = Math.Clamp(diag * 0.025, 4.0, 12.0);

        var keys = RdpSimplify(trail, eps);
        if (keys.Count < 3) keys = CoarseThirds(trail);   // 近直线时保住 1/3、2/3 处的弧度

        // RDP 保留的是原始轨迹上的点，本身可能正好是抖动最大的那个采样点。
        // 直接让样条穿过它们会把手抖又带进曲线——用邻域质心重新定位每个骨架点，
        // 首尾端点不动（起止必须精确）。这一步才是「比手稳」的关键。
        for (var k = 1; k < keys.Count - 1; k++)
        {
            var near = 0;
            var best = double.MaxValue;
            for (var i = 0; i < trail.Count; i++)
            {
                var d = Dist(keys[k], trail[i]);
                if (d < best) { best = d; near = i; }
            }
            double sx = 0, sy = 0;
            var n = 0;
            for (var i = Math.Max(0, near - 3); i <= Math.Min(trail.Count - 1, near + 3); i++)
            {
                sx += trail[i].X; sy += trail[i].Y; n++;
            }
            keys[k] = new Windows.Foundation.Point(sx / n, sy / n);
        }

        return CatmullRomSample(keys, 2.0);
    }

    /// <summary>Ramer-Douglas-Peucker：递归丢掉「偏离折线不到 eps」的中间点。</summary>
    private static List<Windows.Foundation.Point> RdpSimplify(
        List<Windows.Foundation.Point> pts, double eps)
    {
        if (pts.Count <= 2) return new List<Windows.Foundation.Point>(pts);

        var a = pts[0];
        var b = pts[^1];
        var maxD = -1.0;
        var idx = 0;
        for (var i = 1; i < pts.Count - 1; i++)
        {
            var d = PerpDistance(pts[i], a, b);
            if (d > maxD) { maxD = d; idx = i; }
        }
        if (maxD <= eps) return new List<Windows.Foundation.Point> { a, b };

        var left = RdpSimplify(pts.GetRange(0, idx + 1), eps);
        var right = RdpSimplify(pts.GetRange(idx, pts.Count - idx), eps);
        left.AddRange(right.Skip(1));
        return left;
    }

    /// <summary>点到线段的距离（首尾重合时退化为点到点）。</summary>
    private static double PerpDistance(
        Windows.Foundation.Point p, Windows.Foundation.Point a, Windows.Foundation.Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 < 1e-9) return Dist(p, a);

        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0.0, 1.0);
        return Dist(p, new Windows.Foundation.Point(a.X + t * dx, a.Y + t * dy));
    }

    /// <summary>近直线兜底：按弧长取 1/3、2/3 处的点，别把用户想画的浅弧压成直线。</summary>
    private static List<Windows.Foundation.Point> CoarseThirds(List<Windows.Foundation.Point> trail)
    {
        var total = TrailLength(trail);
        if (total < 1e-6) return new List<Windows.Foundation.Point> { trail[0], trail[^1] };

        var marks = new List<Windows.Foundation.Point> { trail[0] };
        double acc = 0;
        var next = total / 3.0;
        for (var i = 1; i < trail.Count && marks.Count < 3; i++)
        {
            acc += Dist(trail[i - 1], trail[i]);
            if (acc >= next) { marks.Add(trail[i]); next += total / 3.0; }
        }
        while (marks.Count < 3) marks.Add(trail[Math.Min(trail.Count - 1, marks.Count * trail.Count / 3)]);
        marks.Add(trail[^1]);
        return marks;
    }

    /// <summary>Catmull-Rom（tension 0.5）样条：穿过每个关键点，段间 C1 连续。</summary>
    private static List<Windows.Foundation.Point> CatmullRomSample(
        List<Windows.Foundation.Point> keys, double step)
    {
        if (keys.Count < 2) return new List<Windows.Foundation.Point>(keys);

        var outp = new List<Windows.Foundation.Point> { keys[0] };
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var p0 = keys[Math.Max(0, i - 1)];
            var p1 = keys[i];
            var p2 = keys[i + 1];
            var p3 = keys[Math.Min(keys.Count - 1, i + 2)];

            var segs = Math.Max(2, (int)Math.Ceiling(Dist(p1, p2) / step));
            for (var s = 1; s <= segs; s++)
            {
                var t = (double)s / segs;
                var t2 = t * t;
                var t3 = t2 * t;
                outp.Add(new Windows.Foundation.Point(
                    0.5 * ((2 * p1.X) + (-p0.X + p2.X) * t
                        + (2 * p0.X - 5 * p1.X + 4 * p2.X - p3.X) * t2
                        + (-p0.X + 3 * p1.X - 3 * p2.X + p3.X) * t3),
                    0.5 * ((2 * p1.Y) + (-p0.Y + p2.Y) * t
                        + (2 * p0.Y - 5 * p1.Y + 4 * p2.Y - p3.Y) * t2
                        + (-p0.Y + 3 * p1.Y - 3 * p2.Y + p3.Y) * t3)));
            }
        }
        return outp;
    }

    private static List<Windows.Foundation.Point> Densify(List<Windows.Foundation.Point> poly, double step)
    {
        var outp = new List<Windows.Foundation.Point>();
        if (poly.Count == 0) return outp;
        outp.Add(poly[0]);
        for (var i = 1; i < poly.Count; i++)
        {
            var a = poly[i - 1]; var b = poly[i];
            var d = Dist(a, b);
            if (d < 1e-6) continue;
            var segs = Math.Max(1, (int)Math.Ceiling(d / step));
            for (var s = 1; s <= segs; s++)
            {
                var f = (double)s / segs;
                outp.Add(new Windows.Foundation.Point(a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f));
            }
        }
        return outp;
    }

    private static double Dist(Windows.Foundation.Point a, Windows.Foundation.Point b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    // ---- 解析与求值（递归下降；decimal 保精度；仅 + − × ÷ 和括号）----

    private enum CalcTok { Num, Add, Sub, Mul, Div, LP, RP }

    private sealed class CalcToken
    {
        public CalcTok Kind;
        public decimal Num;
    }

    private static List<CalcToken> CalcTokenize(string s)
    {
        var toks = new List<CalcToken>();
        var n = s.Length;
        var i = 0;
        while (i < n)
        {
            var c = s[i];
            if (c is ' ' or '\t') { i++; continue; }
            if (c == '.' || (c >= '0' && c <= '9'))
            {
                var j = i;
                while (j < n && (s[j] == '.' || (s[j] >= '0' && s[j] <= '9'))) j++;
                if (!decimal.TryParse(s.Substring(i, j - i),
                        System.Globalization.NumberStyles.Number,
                        System.Globalization.CultureInfo.InvariantCulture, out var val))
                    throw new FormatException("数字无效");
                toks.Add(new CalcToken { Kind = CalcTok.Num, Num = val });
                i = j;
                continue;
            }
            var op = c switch
            {
                '+' => CalcTok.Add,
                '−' => CalcTok.Sub,   // U+2212 减号（与显示一致）
                '×' => CalcTok.Mul,   // U+00D7 乘号
                '÷' => CalcTok.Div,   // U+00F7 除号
                '(' => CalcTok.LP,
                ')' => CalcTok.RP,
                _ => throw new FormatException("符号无效"),
            };
            toks.Add(new CalcToken { Kind = op });
            i++;
        }
        return toks;
    }

    private sealed class CalcParser
    {
        private readonly List<CalcToken> _t;
        private int _pos;
        public CalcParser(List<CalcToken> t) => _t = t;
        private CalcToken? Peek() => _pos < _t.Count ? _t[_pos] : null;
        private CalcToken Next() => _t[_pos++];

        public decimal Parse()
        {
            var v = Expr();
            if (_pos != _t.Count) throw new FormatException("多余的输入");
            return v;
        }
        private decimal Expr()
        {
            var v = Term();
            while (Peek() is { } tk && (tk.Kind == CalcTok.Add || tk.Kind == CalcTok.Sub))
            {
                Next();
                var r = Term();
                v = tk.Kind == CalcTok.Add ? v + r : v - r;
            }
            return v;
        }
        private decimal Term()
        {
            var v = Factor();
            while (Peek() is { } tk && (tk.Kind == CalcTok.Mul || tk.Kind == CalcTok.Div))
            {
                Next();
                var r = Factor();
                if (tk.Kind == CalcTok.Mul) v *= r;
                else
                {
                    if (r == 0) throw new DivideByZeroException();
                    v = RoundToSig(v / r, 10);   // 除法最多 10 位有效数字、去尾零
                }
            }
            return v;
        }
        private decimal Factor()
        {
            var tk = Peek() ?? throw new FormatException("表达式不完整");
            if (tk.Kind == CalcTok.Sub) { Next(); return -Factor(); }   // 一元负号
            if (tk.Kind == CalcTok.LP)
            {
                Next();
                var v = Expr();
                if (Peek()?.Kind != CalcTok.RP) throw new FormatException("括号不匹配");
                Next();
                return v;
            }
            if (tk.Kind == CalcTok.Num) { Next(); return tk.Num; }
            throw new FormatException("表达式不完整");
        }
    }

    private static decimal RoundToSig(decimal v, int sig)
    {
        if (v == 0) return 0;
        var av = (double)Math.Abs(v);
        var digits = (int)Math.Floor(Math.Log10(av)) + 1;
        var decimals = sig - digits;
        if (decimals < 0) decimals = 0;   // 大整数不舍入
        return Math.Round(v, decimals, MidpointRounding.AwayFromZero);
    }

    private static string FormatDecimal(decimal v)
    {
        v = RoundToSig(v, 10);
        if (v == 0) return "0";
        var s = v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (s.Contains('.')) s = s.TrimEnd('0').TrimEnd('.');
        return s;
    }

    /// <summary>求值；返回 (显示文本, 是否成功)。除零/语法错都转成可读提示，不抛。</summary>
    private (string text, bool ok) CalcCompute(string expr)
    {
        try
        {
            var toks = CalcTokenize(expr);
            if (toks.Count == 0) return ("0", true);
            var val = new CalcParser(toks).Parse();
            return (FormatDecimal(val), true);
        }
        catch (DivideByZeroException)
        {
            return ("不能除以 0", false);
        }
        catch
        {
            return ("算式有误", false);
        }
    }

    /// <summary>自检（命令行 <c>--calc-probe</c>）：四则运算 + 括号逐项核对。</summary>
    public void CalcProbeForTest()
    {
        var log = new System.Text.StringBuilder("CALC-PROBE");
        try
        {
            // 注意：一元负号用的是 U+2212（−），与界面显示一致
            (string expr, string expect)[] cases =
            {
                ("12+34×5", "182"),
                ("0.1+0.2", "0.3"),
                ("5÷0", "不能除以 0"),
                ("−3×−4", "12"),
                ("(3+5)×2", "16"),
            };
            var allOk = true;
            foreach (var (expr, expect) in cases)
            {
                var (text, ok) = CalcCompute(expr);
                var pass = text == expect;
                if (!pass) allOk = false;
                log.Append($" | {expr} => {text} (expect {expect}) {(pass ? "OK" : "FAIL")}");
            }
            log.Append(allOk ? " | ALL PASS" : " | HAS FAIL");
            Title = "PROBE " + (allOk ? "CALC OK" : "CALC FAIL");
        }
        catch (Exception ex)
        {
            log.Append(" | EXCEPTION " + ex.Message);
            Title = "PROBE CALC EXCEPTION";
        }
        InkProbe.Log(log.ToString());
    }
    #region 计算器（0.4.14）：编辑页内置四则运算，含括号，非模态浮层
    /*
     * 设计约束（来自需求）：
     *  - 纯本地 UI + ~40 行递归下降解析器，零外部依赖、零体积增加。
     *  - 入口在工具栏最右（计算器图标）；浮层从画布右下角浮出，可拖动。
     *  - 非模态：只在自身范围收点击、不遮罩画布，可以边看题边算。
     *  - 1.8.13 起面板挂在紧贴自身大小的窗口级 Popup 上（EnsureOverlayPopup）；
     *    留在 Viewport 里会被 InkCanvas 的独立合成层盖住，手写会横穿面板；
     *    铺满窗口的 Popup 又会挡住整张纸，所以只让 Popup 覆盖面板那一块。
     *  - 只响应屏幕点按，不抢物理键盘（数字键 1-8 是切工具快捷键，抢键盘会误切）。
     *  - 用 decimal（不是 double），避开 0.1+0.2 的浮点误差；除法最多 10 位有效数字、去尾零。
     *  - 除以零 → 显示「不能除以 0」，不崩。关计算器/回首页 → 清零不持久化。
     *  - 自检：--calc-probe 断言 12+34×5=182、0.1+0.2=0.3、5÷0=错误、-3×-4=12、(3+5)×2=16。
     */

    private string _calcExpr = "";
    private bool _calcJustEvaluated = false;
    private bool _calcDragging;
    private uint _calcDragPointer;
    private double _calcDragX, _calcDragY;

    // 1.8.13：所有工具浮层（计算器 / 点名 / 电路图）都离开 Viewport，挂在窗口级 Popup 上。
    // InkCanvas 的笔迹走独立合成层，普通 XAML 浮层哪怕 ZIndex=120 也会被它盖住
    //（胶带层、FocusDialog 都踩过同一个坑；见 MainWindow.Tape.cs 顶部注释）。
    //
    // ⚠️ Popup 是独立顶层 HWND：它的 Child 有多大、窗口就拦多大一块的输入。
    // 1.8.12 外层铺了整窗 Canvas，结果面板开着时整张纸都写不了字。
    // 1.8.13 起 Child 直接就是面板本身，Popup 窗口紧贴面板：
    //   · 面板内 → 命中 Popup，浮在墨迹层之上；
    //   · 面板外 → 不归 Popup 管，输入直接回到主窗口画布，照常书写。
    // 面板原本的 TranslateTransform（CalcOffset 等）只留作偏移数据，不再挂到面板上；
    // 位置由 SyncOverlayPopup 换算成 Popup 相对 XamlRoot 的偏移。
    private sealed class OverlayPopupState
    {
        public Popup Popup = null!;
        public TranslateTransform Offset = null!;
        public double Width;
    }
    private readonly Dictionary<FrameworkElement, OverlayPopupState> _overlayPopups = new();
    // 落在画布浮层（计算器 / 点名）上的手指/指针 id：按下时登记，移动/抬起阶段用它直接排除，
    // 避免手指拖动浮层时画布一起平移（OnViewportMoved 只对 Touch 做平移，
    // 所以鼠标拖浮层正常、手指拖却会带动画布；点按钮时轻微移动也会误触发平移）。
    // 所有非模态浮层共用这一个集合 —— 每个浮层各存一份的话，漏登记一处就是一次「点不动」。
    private readonly HashSet<uint> _overlayPointerIds = new();

    /// <summary>
    /// 第一次打开某个工具浮层时，把面板从 Viewport 迁到窗口级 Popup 里。
    /// 只迁一次；之后面板一直活在 Popup 中，靠 Visibility 开关。
    /// </summary>
    private void EnsureOverlayPopup(FrameworkElement panel)
    {
        if (_overlayPopups.ContainsKey(panel)) return;

        // 每个面板的基准宽度和拖动偏移（点和展开都在 Ensure 之前读，避免被布局改动带偏）
        TranslateTransform offset;
        double baseWidth;
        if (ReferenceEquals(panel, CalcPanel)) { offset = CalcOffset; baseWidth = 252; }
        else if (ReferenceEquals(panel, CircuitPanel)) { offset = CircuitOffset; baseWidth = 248; }
        else { offset = RollOffset; baseWidth = 360; }

        // 必须先摘掉原父级再挂进 popup：WinUI 不允许把「还挂在 Viewport 里」的元素
        // 直接 Add 到另一棵树，会抛 COMException 0x800F1000，点击就没反应。
        if (panel.Parent is Panel oldParent) oldParent.Children.Remove(panel);

        // 面板的布局改由 SyncOverlayPopup 接手：Popup 窗口大小 = 面板自身大小。
        // TranslateTransform 从视觉树摘下来（对象仍被 CalcOffset 等字段引用，留着存偏移量）。
        panel.RenderTransform = null;
        panel.Margin = new Thickness(0);
        panel.HorizontalAlignment = HorizontalAlignment.Left;
        panel.VerticalAlignment = VerticalAlignment.Top;
        panel.Width = baseWidth;
        panel.Height = double.NaN;

        var state = new OverlayPopupState { Offset = offset, Width = baseWidth };
        var popup = new Popup
        {
            XamlRoot = Root.XamlRoot,
            ShouldConstrainToRootBounds = false,   // 窗口级 popup，层级压得住墨迹合成层
            Child = panel
        };
        state.Popup = popup;
        _overlayPopups[panel] = state;

        // 内容变高/变矮（点名全屏切换、状态换行等）时重算位置。
        // 延后一拍：SizeChanged 在布局过程中触发，这里再调 Measure 会重入布局。
        panel.SizeChanged += (_, _) =>
            panel.DispatcherQueue.TryEnqueue(() => SyncOverlayPopup(panel));

        if (_overlayPopups.Count == 1)
        {
            Root.SizeChanged += (_, _) => SyncAllOverlayPopups();
            Viewport.SizeChanged += (_, _) => SyncAllOverlayPopups();
        }
        SyncOverlayPopup(panel);
    }

    private void SyncAllOverlayPopups()
    {
        foreach (var panel in _overlayPopups.Keys.ToArray()) SyncOverlayPopup(panel);
    }

    /// <summary>
    /// 让 popup 窗口始终只包住面板本身，并摆到该在的位置：
    /// 常规 = 视口右下角（Margin 16 + 拖动偏移）；点名全屏 = 铺满整个视口。
    /// Popup 坐标以 XamlRoot 左上角为原点，所以加上 Viewport 相对 Root 的 origin。
    /// </summary>
    private void SyncOverlayPopup(FrameworkElement panel)
    {
        if (!_overlayPopups.TryGetValue(panel, out var st)) return;
        if (panel.Visibility != Visibility.Visible) return;
        double vw = Viewport.ActualWidth, vh = Viewport.ActualHeight;
        if (vw <= 0 || vh <= 0) return;
        var origin = Viewport.TransformToVisual(Root).TransformPoint(new Point(0, 0));

        if (ReferenceEquals(panel, RollPanel) && _rollFullscreen)
        {
            // 全屏点名就是要盖住整块视口（投屏用）
            panel.Width = vw;
            panel.Height = vh;
            panel.Margin = new Thickness(0);
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            panel.VerticalAlignment = VerticalAlignment.Top;
            st.Popup.HorizontalOffset = origin.X;
            st.Popup.VerticalOffset = origin.Y;
            return;
        }

        panel.Width = st.Width;
        panel.Height = double.NaN;
        panel.Margin = new Thickness(0);
        panel.HorizontalAlignment = HorizontalAlignment.Left;
        panel.VerticalAlignment = VerticalAlignment.Top;
        panel.Measure(new Size(st.Width, double.PositiveInfinity));
        var ph = panel.DesiredSize.Height;
        if (double.IsNaN(ph) || ph <= 0) ph = panel.ActualHeight;
        st.Popup.HorizontalOffset = origin.X + vw - st.Width - 16 + st.Offset.X;
        st.Popup.VerticalOffset = origin.Y + vh - ph - 16 + st.Offset.Y;
    }

    /// <summary>显示工具浮层（计算器 / 点名 / 电路图共用）。</summary>
    private void ShowOverlayPopup(FrameworkElement panel)
    {
        EnsureOverlayPopup(panel);
        panel.Visibility = Visibility.Visible;
        SyncOverlayPopup(panel);   // 先量好面板高度、把窗口摆到正确位置，再打开
        _overlayPopups[panel].Popup.IsOpen = true;
    }

    /// <summary>收起工具浮层并关掉对应 popup。</summary>
    private void HideOverlayPopup(FrameworkElement panel)
    {
        panel.Visibility = Visibility.Collapsed;
        if (_overlayPopups.TryGetValue(panel, out var entry) && entry.Popup.IsOpen)
            entry.Popup.IsOpen = false;
    }

    private void CalcToggle_Click(object sender, RoutedEventArgs e)
    {
        if (CalcPanel.Visibility == Visibility.Visible) { HideCalc(); return; }

        // 打开：归位到右下角、清空上次结果
        CalcOffset.X = 0;
        CalcOffset.Y = 0;
        _calcExpr = "";
        _calcJustEvaluated = false;
        CalcShow("0");
        ShowOverlayPopup(CalcPanel);
        SyncCanvasInput();   // 0.9.25：浮层开着时摘掉纸面的笔，笔才能点计算器的按钮
    }

    private void CalcClose_Click(object sender, RoutedEventArgs e) => HideCalc();

    /// <summary>收起计算器并清零（关浮层 / 回首页都会调）。</summary>
    private void HideCalc()
    {
        HideOverlayPopup(CalcPanel);
        _overlayPointerIds.Clear();
        _calcExpr = "";
        _calcJustEvaluated = false;
        CalcShow("0");
        CalcOffset.X = 0;
        CalcOffset.Y = 0;
        SyncCanvasInput();   // 0.9.25：关掉浮层立刻把笔还给纸面
    }

    private void CalcKey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        var key = b.Tag as string ?? "";
        if (key.Length == 0) return;

        if (key == "C")
        {
            _calcExpr = "";
            _calcJustEvaluated = false;
        }
        else if (key == "←")
        {
            if (_calcExpr.Length > 0) _calcExpr = _calcExpr[..^1];
            _calcJustEvaluated = false;
        }
        else if (key == "=")
        {
            var expr = _calcExpr.TrimEnd('+', '−', '×', '÷');
            if (expr.Length == 0) { CalcShow("0"); return; }
            var (text, ok) = CalcCompute(expr);
            CalcShow(text);
            if (ok)
            {
                _calcExpr = text;          // 结果作为下一步的起点
                _calcJustEvaluated = true;
            }
            else
            {
                _calcExpr = "";            // 出错清空，按数字开新算式
                _calcJustEvaluated = false;
            }
            return;
        }
        else
        {
            // 数字 / 运算符 / 括号 / 小数点
            if (_calcJustEvaluated)
            {
                // 等号之后：运算符或左括号接着结果继续算；数字/右括号/小数点则开新算式
                if (key is "+" or "−" or "×" or "÷" or "(") _calcExpr += key;
                else _calcExpr = key;
                _calcJustEvaluated = false;
            }
            else
            {
                _calcExpr += key;
            }
        }

        CalcShow(_calcExpr.Length == 0 ? "0" : _calcExpr);
    }

    private void CalcShow(string s) => CalcDisplay.Text = s;

    // ---- 拖动（标题栏按下，指针被 CalcPanel 捕获，移动/抬起落到 CalcPanel 上）----

    private void CalcHeader_Pressed(object sender, PointerRoutedEventArgs e)
    {
        // 点关闭按钮（也是标题栏的子元素）不触发拖动
        if (IsWithinButton(e.OriginalSource as DependencyObject)) return;
        try { CalcPanel.CapturePointer(e.Pointer); } catch { }
        _calcDragging = true;
        _calcDragPointer = e.Pointer.PointerId;
        var p = e.GetCurrentPoint(CalcPanel).Position;
        _calcDragX = p.X;
        _calcDragY = p.Y;
    }

    private void CalcPanel_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (!_calcDragging || e.Pointer.PointerId != _calcDragPointer) return;
        var p = e.GetCurrentPoint(CalcPanel).Position;
        CalcOffset.X += p.X - _calcDragX;
        CalcOffset.Y += p.Y - _calcDragY;
        SyncOverlayPopup(CalcPanel);   // 面板在 Popup 里，拖动 = 挪弹窗位置
    }

    private void CalcPanel_Released(object sender, PointerRoutedEventArgs e)
    {
        if (!_calcDragging || e.Pointer.PointerId != _calcDragPointer) return;
        _calcDragging = false;
        try { CalcPanel.ReleasePointerCapture(e.Pointer); } catch { }
    }

    private static bool IsWithinButton(DependencyObject? o)
    {
        while (o != null)
        {
            if (o is Button) return true;
            o = VisualTreeHelper.GetParent(o);
        }
        return false;
    }

    // ---- 命中浮层守卫：OnViewportPressed 用 handledEventsToo，必须靠它早退 ----

    /// <summary>
    /// 这一点是不是落在某个可见浮层上（计算器 / 点名）。
    /// 新增浮层时**必须**在这里补一支 —— 漏了就等于没装守卫：面板上的每次点击
    /// 都会同时被 Viewport 当成平移起手，表现是「按钮点了没反应、画面还跟着跑」。
    /// </summary>
    private bool IsInOverlay(DependencyObject o) =>
        (CircuitPanel.Visibility == Visibility.Visible && ReferenceEquals(o, CircuitPanel)) ||
        (CalcPanel.Visibility == Visibility.Visible && ReferenceEquals(o, CalcPanel)) ||
        (RollPanel.Visibility == Visibility.Visible && ReferenceEquals(o, RollPanel)) ||
        // 滚动条本身就是要接指针的（拖滑块 / 点空白跳转），不算「浮层」，同样别让画布抢
        ReferenceEquals(o, ScrollTrack) ||
        // 右下角浮岛（缩放 / 页码 / 加空白）：按钮点下去不该同时平移画布
        ReferenceEquals(o, PageHud);

    private bool PressInOverlay(PointerRoutedEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        while (src != null)
        {
            if (IsInOverlay(src)) return true;
            src = VisualTreeHelper.GetParent(src);
        }
        return false;
    }
    #endregion
}
