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

            var block = new TextBlock
            {
                Text = t.Text,
                FontFamily = new FontFamily(BeautifyFonts.XamlFamily(BeautifyFonts.Resolve(t.Font))),
                FontSize = size,
                // 0.9.54：存档里 t.Color 永远是标准墨黑，深色主题下屏幕上要显示成暖白。
                // 和手写笔迹走同一套换算；导出 PDF 不用这里（导出仍取 canonical 黑）。
                Foreground = new SolidColorBrush(InkTheme.Display(t.Color, ThemeService.IsDark)),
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
                    // 0.9.54：备份是在美化时留的，可能是深色主题下的暖白笔迹。
                    // 还原时按当前主题归一成该显的颜色，切主题后还原也是对的。
                    var attr = CopyAttributes(one);
                    attr.Color = InkTheme.Display(attr.Color, ThemeService.IsDark);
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
    /// 橡皮半径（页内 DIP）。跟工具栏的粗细档走（_width * 5 是直径，和以前的系统橡皮一致），
    /// 但下限提到 6：最细档擦一笔要来回蹭好几遍，比不给擦好不了多少。
    /// </summary>
    private double EraserRadius => Math.Clamp(_width * 2.5, 6, 24);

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

    /// <summary>橡皮移动：两个事件点之间按半径的一半插值补点，划快了也不漏擦。</summary>
    private void EraseAlong(Windows.Foundation.Point viewPoint)
    {
        if (!_erasing || _erasePage is not { } page) return;

        var dx = viewPoint.X - _eraseLastView.X;
        var dy = viewPoint.Y - _eraseLastView.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);

        // 插值步长取半个橡皮直径：再密就是白算，再疏中间会留下没擦到的缝
        var step = Math.Max(4, EraserRadius * 0.5);
        var count = Math.Clamp((int)Math.Ceiling(distance / step), 1, 48);

        for (var i = 1; i <= count; i++)
        {
            var t = (double)i / count;
            EraseAt(page, new Windows.Foundation.Point(
                _eraseLastView.X + dx * t, _eraseLastView.Y + dy * t));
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
    private void ShowBeautifyMenu()
    {
        ShowEditorFlyout(BuildBeautifyMenu(), BeautifyButton);
    }

    /// <summary>菜单内容与 ShowAt 分开，自检才能直接数项、看灰显状态。</summary>
    private MenuFlyout BuildBeautifyMenu()
    {
        SyncRestoreButton();

        var flyout = new MenuFlyout();

        // ---- 开关：菜单里是唯一关掉自动美化的入口 ----
        var toggle = new ToggleMenuFlyoutItem
        {
            Text = "自动美化 · 写完自动变成字体字",
            IsChecked = true,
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

        // ---- 单字也美化：0.9.68 起默认开，直接采信识别器首选 ----
        var single = new ToggleMenuFlyoutItem
        {
            Text = "单字也美化 · 直接采信识别器首选",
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

        // ---- 0.9.87：个人字形记忆 ----
        // 用户用套索改过一次的字，形状再写一遍时优先按记忆认。
        // 开关只影响后续识别，不删样本；清空才真正删库。
        var memory = new ToggleMenuFlyoutItem
        {
            Text = $"字形记忆 · 改过的字下次直接认（已记 {PersonalGlyphs.CharCount} 字）",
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
            Text = PersonalGlyphs.Count > 0
                ? $"清空字形记忆（{PersonalGlyphs.Count} 条样本）"
                : "清空字形记忆（还没有样本）",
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
            Text = _canRestoreTexts ? "还原为手写" : "还原为手写（这一页没有可还原的字）",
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

                foreach (var text in page.Texts) text.Font = _beautifyFont;

                RenderTexts(page);
                session.Dirty.Add(page.Index);
            }
        }

        ScheduleSave();
    }

    // ==================== 手写美化：识别与替换 ====================

    /// <summary>抬笔后延迟一点再分析：连着写的时候不要在每一笔都跑一次。</summary>
    private void ScheduleBeautify(PageView page)
    {
        if (!_beautify || _active is null) return;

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

        _beautifyTimer?.Stop();
        _beautifyTimer?.Start();
    }

    private async void BeautifyTimer_Tick(object? sender, object e)
    {
        _beautifyTimer?.Stop();

        if (!_beautify || _active is null || _beautifyPage is not { } page) return;

        // 笔还按着（正在写）：等这一笔抬起来再说。
        // 美化一次判定就会把当前的笔画记成「已判定」，写到一半跑去判定等于把半行冻住。
        if (_writingDown)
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

        await BeautifyPageAsync(page, null);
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
                if (!page.BeautifySettled.Contains(stroke.Id)) return true;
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

        // 上一轮还没跑完：让 timer 稍后再来，别两边同时改容器
        if (_beautifying)
        {
            if (only is null) { _beautifyPage = page; _beautifyTimer?.Start(); }
            return false;
        }

        _beautifying = true;
        var epoch = _beautifyEpoch;

        // 自动模式要排除两类笔画：
        //   ① 用户点过「还原手写」的行（RestoredIds）；
        //   ② 上一轮已经判定过、当时没美化的（BeautifySettled）—— 0.9.18 的「各自独立」。
        // 两类合成一份传下去：InkBeautify 里是「片段里出现任一被排除的笔画就整段跳过」。
        IReadOnlyCollection<uint>? exclude = null;
        if (only is null && (page.RestoredIds.Count > 0 || page.BeautifySettled.Count > 0))
        {
            var merged = new HashSet<uint>(page.RestoredIds);
            merged.UnionWith(page.BeautifySettled);
            exclude = merged;
        }

        // 0.9.40：「还原手写」是用户逐行的明确选择，任何一笔都不许再碰；
        // 其余 exclude（上一轮落败的旧笔迹）只挡「整段全是旧笔迹」的行，
        // 让用户先写几个字、再补成一整句时这一行能重新判定（否则永远美化不了）。
        // 套索是用户主动圈的，不受还原记录限制。
        IReadOnlyCollection<uint>? hardExclude =
            only is null && page.RestoredIds.Count > 0 ? page.RestoredIds : null;

        BeautifyResult result;
        List<InkStroke> fed;
        try
        {
            // 0.9.40：普通文字仍是 2 字起判（孤立单字容易被凑成「毗」「硪」
            // 这类一眼假的生僻字），套索是用户主动圈的，允许单字。
            // 序号「1.」「(2)」只有一个数字，在 InkBeautify 里单独放宽。
            // 「一大段字没美化」靠的是不再整行否决、逐字切分，不是降门槛。
            //
            // 还原过 / 已判定过的手写不在自动美化范围内（套索手动美化不受限）。
            var minHan = only is not null ? 1 : 2;

            // 0.9.81 核心：自动模式只送「新写的笔」进识别器，老笔一个都不送。
            // 这样老字（含认不准保持手写的、还原过的）不存在被重新认一遍的可能，
            // 从源头掐掉「点一下美化 / 接着写新字，老字跟着变成错字」。
            // 套索模式（only 非空）是用户主动圈的，保持原来的全量行为 —— 他圈哪些
            // 就只认哪些，认不准的可以靠圈选逐个指定。
            // 两种模式都走「直接喂笔迹」重载：识别与判据是同一套，只是识别器
            // 看到的笔迹集合不同（新笔 / 圈中的笔 + 剔掉胶带色带）。
            fed = only is null
                ? NewStrokesForBeautify(page, container)
                : WithoutTapeStrokes(page, container) ?? [.. container.GetStrokes()];

            // 取证：自动模式下 fed 必须只含新笔（fed << 总数、settled 越多差越大）。
            // 老笔一旦混进 fed，就会被重认成错字——这条日志是「只送新笔」是否生效的直证。
            InkProbe.Log($"BEAUTIFY feed page={page.Index} mode={(only is null ? "auto" : "lasso")} "
                         + $"fed={fed.Count} all={container.GetStrokes().Count} "
                         + $"settled={page.BeautifySettled.Count} restored={page.RestoredIds.Count}");

            result = await InkBeautify.RunAsync(fed, _beautifyFont, only, minHan, exclude, hardExclude);
        }
        catch (Exception ex)
        {
            InkProbe.Log("BEAUTIFY fail " + ex);
            return false;
        }
        finally
        {
            _beautifying = false;
        }

        // 这一轮判定过的笔画记账：不管美化成没成功，同一批墨迹都不再参与下一轮自动美化。
        //
        // 必须在 epoch 作废判断**之前**记 —— 否则切页/清空那一刻这一轮白算，
        // 回到这页又要把同样的笔迹重认一遍，正是「写到一半整页乱掉」的来源。
        // 套索模式不记账：那是用户主动圈的一次，圈完就该只影响这一次。
        if (only is null) SettleBeautify(page, container, fed);

        // 只有「切走了 / 清空了」才作废。用户接着写下一笔不算 —— 那正是最常见的用法，
        // 作废等于永远不生效（见 _beautifyEpoch 的说明）。
        if (epoch != _beautifyEpoch) return false;

        // 失败也要留下识别过程：判断「为什么没美化」全靠这几行
        foreach (var note in result.Notes) InkProbe.Log("  " + note);

        // 没有可美化的行时也要留一行汇总（含当前工具）。
        // 用户报「这支笔美化不了」时，日志里 tool 是唯一的现场证据：
        // 实测识别器对笔的类型完全不敏感，真正挡住的只可能是上面那些判据。
        if (!result.Any && !result.AnyTidy)
        {
            InkProbe.Log($"BEAUTIFY none page={page.Index} tool={_tool} "
                         + $"strokes={container.GetStrokes().Count} font={_beautifyFont}");
            return false;
        }

        if (_active is not { } active || !active.Pages.Contains(page)) return false;

        // 0.9.67：认不准的短数字走笔迹规整（去抖 + 拉直），不硬凑印刷字。
        // 这里就地把旧笔换成规整后的新笔。用 _suppressInkEvents 挡住 StrokesCollected，
        // 免得新笔被当成「用户新写的」触发记撤销 / 认形状 / 再排一轮美化。
        if (result.AnyTidy)
        {
            var wasSuppress = _suppressInkEvents;
            _suppressInkEvents = true;
            var replacedOld = new List<InkStroke>();
            var replacedNew = new List<InkStroke>();
            try
            {
                foreach (var pair in result.TidyPairs)
                {
                    RemoveStrokes(container, pair.Old);
                    container.AddStrokes(pair.New);
                    replacedOld.AddRange(pair.Old);
                    replacedNew.AddRange(pair.New);
                }
            }
            finally { _suppressInkEvents = wasSuppress; }

            // 新笔有新的 Id，补记 settled —— 否则每次抬笔都会把这段又规整一遍。
            // 旧笔已删，RemoveWhere 会在下一轮 SettleBeautify 清掉它们的旧 Id。
            // 不写 RestoredIds：那是「文字还原成手写」的专用记账，规整笔本就是手写，
            // 塞进去只会让「还原手写」按钮误亮。
            foreach (var s in replacedNew) page.BeautifySettled.Add(s.Id);

            if (!_suppressUndo && replacedNew.Count > 0)
                Record(new UndoStep
                {
                    Page = page.Index,
                    LayerId = ActiveLayerId(page),
                    Added = replacedNew,
                    Removed = replacedOld
                });

            MarkDirty(page.Index);
            InkProbe.Log($"BEAUTIFY tidy page={page.Index} groups={result.TidyPairs.Count} "
                         + $"old={replacedOld.Count} new={replacedNew.Count}");

            // 只有规整、没有文字替换：到此为止，别再记一个空的文字撤销步骤。
            if (!result.Any) return true;
        }

        // 给每一行把原笔迹留底（ISF）。
        //
        // 美化马上要把这些笔画从容器里删掉，不备份的话「还原为手写」就只剩 Ctrl+Z 一条路，
        // 一存盘、撤销栈清空就彻底没救了。代价是文字对象大一截（一行几 KB），
        // 换的是「任何时候都能改回手写」。
        for (var i = 0; i < result.Texts.Count && i < result.Rows.Count; i++)
        {
            try
            {
                var temp = new Windows.UI.Input.Inking.InkStrokeContainer();

                // 跨容器直接 AddStrokes 会静默失败（墨迹层那个容器不接受外面搬来的笔画），
                // 所以先按几何数据重建，再加进离线容器
                var row = new List<InkStroke>(result.Rows[i].Count);
                foreach (var source in result.Rows[i])
                    if (RebuildStroke(source) is { } one) row.Add(one);

                temp.AddStrokes(row);
                result.Texts[i].Strokes = await InkSerializer.SaveAsync(temp);

                InkProbe.Log($"BEAUTIFY backup row={i} src={result.Rows[i].Count} "
                             + $"rebuilt={row.Count} inTemp={temp.GetStrokes().Count} "
                             + $"isf={result.Texts[i].Strokes?.Length ?? 0}");
            }
            catch (Exception ex)
            {
                InkProbe.Log("BEAUTIFY backup fail " + ex.Message);
            }
        }

        // 先删笔画再摆文字：反过来会有那么一帧两份内容同时显示（重影）
        RemoveStrokes(container, result.Taken);
        page.Texts.AddRange(result.Texts);
        RenderTexts(page);

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = page.Index,
                Removed = result.Taken,
                TextAdded = result.Texts
            });
        }

        MarkDirty(page.Index);

        InkProbe.Log($"BEAUTIFY page={page.Index} tool={_tool} lines={result.Texts.Count} "
                     + $"strokes={result.Taken.Count} font={_beautifyFont}");

        SyncRestoreButton();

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
    private enum ShapeKind { Line, Rect, Circle, Curve, Axes }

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

    // 0.9.120 坐标系预览：X/Y 两轴 + 4 条箭头短线 + 原点 O
    private readonly List<Line> _shapeAxesPrevLines = new();
    private TextBlock? _shapeAxesPrevO;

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
            Content = panel,
            QuickPanel = true,             // 编辑页工具栏小窗：右上角 ✓✕ 一个都不要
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
    /// 形状面板：上排挑形状（直线 / 矩形 / 圆 / 曲线），下排挑线型（实线 / 虚线）。
    ///
    /// 两排是正交的 —— 「虚线矩形」「虚线圆」「虚线曲线」这种组合照样画得出来。
    /// 原来那排文字按钮把虚线做成和形状并列的第四项，实际上只有直线能虚。
    /// 每一格只画几何示意图，不写汉字；选完自动收起。
    /// </summary>
    private StackPanel BuildShapePanel(Action close)
    {
        // 5×46 + 4×6 = 254（0.9.120 加了坐标系格），显式写宽度，小窗才不会被撑成默认 250
        var panel = new StackPanel { Spacing = 6, Width = 262 };
        var shapeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var dashRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        ToggleButton? lineCell = null, rectCell = null, circleCell = null, curveCell = null, axesCell = null;
        ToggleButton? solidCell = null, dashedCell = null;

        void Refresh()
        {
            PaintShapeCell(lineCell, _shapeKind == ShapeKind.Line);
            PaintShapeCell(rectCell, _shapeKind == ShapeKind.Rect);
            PaintShapeCell(circleCell, _shapeKind == ShapeKind.Circle);
            PaintShapeCell(curveCell, _shapeKind == ShapeKind.Curve);
            PaintShapeCell(axesCell, _shapeKind == ShapeKind.Axes);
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

        // 线型这排用水平线：和上排的对角斜线在视觉上分得开，不会看成同一个东西
        solidCell = ShapeCell("实线", HorizontalGlyph(dashed: false), () => Pick(() => _shapeDashed = false));
        dashedCell = ShapeCell("虚线", HorizontalGlyph(dashed: true), () => Pick(() => _shapeDashed = true));

        shapeRow.Children.Add(lineCell);
        shapeRow.Children.Add(rectCell);
        shapeRow.Children.Add(circleCell);
        shapeRow.Children.Add(curveCell);
        shapeRow.Children.Add(axesCell);

        dashRow.Children.Add(solidCell);
        dashRow.Children.Add(dashedCell);

        panel.Children.Add(shapeRow);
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
            Width = 46,
            Height = 40,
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
        Seg(ex, oy, ex - 3.5, oy - 2.8);                  // X 箭头
        Seg(ex, oy, ex - 3.5, oy + 2.8);
        Seg(ox, ey, ox - 2.8, ey + 3.5);                  // Y 箭头
        Seg(ox, ey, ox + 2.8, ey + 3.5);
        return host;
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

            // 0.9.120 坐标系预览件：6 条线（两轴 + 四个箭头翼）+ 原点 O 文字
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
            _shapeAxesPrevO = new TextBlock
            {
                Text = "O",
                Foreground = stroke,
                FontSize = Math.Max(11, thick * 7),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            ShapePreview.Children.Add(_shapeAxesPrevO);
        }
        ShapePreview.Visibility = Visibility.Visible;
    }

    private void UpdateShapePreview(Windows.Foundation.Point a, Windows.Foundation.Point b)
    {
        if (_shapePrevLine is null) return;

        var axes = _shapeKind == ShapeKind.Axes;
        _shapePrevLine.Visibility = _shapeKind == ShapeKind.Line ? Visibility.Visible : Visibility.Collapsed;
        _shapePrevRect.Visibility = _shapeKind == ShapeKind.Rect ? Visibility.Visible : Visibility.Collapsed;
        _shapePrevEllipse.Visibility = _shapeKind == ShapeKind.Circle ? Visibility.Visible : Visibility.Collapsed;
        if (_shapePrevCurve is not null)
            _shapePrevCurve.Visibility = _shapeKind == ShapeKind.Curve ? Visibility.Visible : Visibility.Collapsed;
        foreach (var ln in _shapeAxesPrevLines) ln.Visibility = axes ? Visibility.Visible : Visibility.Collapsed;
        if (_shapeAxesPrevO is not null) _shapeAxesPrevO.Visibility = axes ? Visibility.Visible : Visibility.Collapsed;

        // 0.9.120 坐标系：拖出第一象限矩形，原点在左下 (x0,y1)，X 向右、Y 向上。
        if (axes)
        {
            var x0 = Math.Min(a.X, b.X);
            var x1 = Math.Max(a.X, b.X);
            var y0 = Math.Min(a.Y, b.Y);
            var y1 = Math.Max(a.Y, b.Y);
            var wing = Math.Min(14, Math.Max(5, Math.Min(x1 - x0, y1 - y0) * 0.18));
            // 线序与 BuildAxesStrokes 一致：X轴 / Y轴 / X两翼 / Y两翼
            var segs = new (double x1, double y1, double x2, double y2)[]
            {
                (x0, y1, x1, y1),                 // X 轴
                (x0, y1, x0, y0),                 // Y 轴
                (x1, y1, x1 - wing, y1 - wing * 0.7),
                (x1, y1, x1 - wing, y1 + wing * 0.7),
                (x0, y0, x0 - wing * 0.7, y0 + wing),
                (x0, y0, x0 + wing * 0.7, y0 + wing),
            };
            for (var i = 0; i < _shapeAxesPrevLines.Count && i < segs.Length; i++)
            {
                var s = segs[i];
                var ln = _shapeAxesPrevLines[i];
                ln.X1 = s.x1; ln.Y1 = s.y1; ln.X2 = s.x2; ln.Y2 = s.y2;
            }
            if (_shapeAxesPrevO is not null)
            {
                Canvas.SetLeft(_shapeAxesPrevO, x0 - 14);
                Canvas.SetTop(_shapeAxesPrevO, y1 + 2);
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
    /// 0.9.120 第一象限坐标系：原点在拖动框左下角，X 轴向右、Y 轴向上，各带箭头，
    /// 原点旁写一个 O。每部分各成一笔（系统墨迹按笔保存/撤销，互不影响）。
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

        var wing = Math.Min(w, h) * 0.16;
        if (wing < 4) wing = Math.Min(w, h) * 0.25;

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
        strokes.Add(Seg(xEnd, new Windows.Foundation.Point(x1 - wing, y1 - wing * 0.7))); // X 箭头两翼
        strokes.Add(Seg(xEnd, new Windows.Foundation.Point(x1 - wing, y1 + wing * 0.7)));
        strokes.Add(Seg(yEnd, new Windows.Foundation.Point(x0 - wing * 0.7, y0 + wing))); // Y 箭头两翼
        strokes.Add(Seg(yEnd, new Windows.Foundation.Point(x0 + wing * 0.7, y0 + wing)));

        // 原点 O：用一圈椭圆近似，避免依赖字体渲染成墨迹（要能被保存/导出）
        var oR = Math.Max(2.5, Math.Min(w, h) * 0.05);
        var oCx = x0 - oR * 1.6;
        var oCy = y1 + oR * 1.6;
        var o = new List<Windows.Foundation.Point>();
        var steps = 16;
        for (var i = 0; i <= steps; i++)
        {
            var t = 2 * Math.PI * i / steps;
            o.Add(new Windows.Foundation.Point(oCx + oR * Math.Cos(t), oCy + oR * Math.Sin(t)));
        }
        var oPts = o.Select(p => new InkPoint(p, 0.5f)).ToList();
        strokes.Add(builder.CreateStrokeFromInkPoints(oPts, System.Numerics.Matrix3x2.Identity));

        return strokes;
    }

    private static List<Windows.Foundation.Point> OutlinePoints(ShapeKind kind,
        Windows.Foundation.Point pa, Windows.Foundation.Point pb)
    {
        var pts = new List<Windows.Foundation.Point>();

        // 曲线不走这里（CommitShape 直接用拖动轨迹）；留个退化直线兜底，
        // 免得将来有人误调用时画出个椭圆来。
        // 坐标系走 BuildAxesStrokes 专用多笔；这里兜底退化成一条对角线，绝不当圆画
        if (kind is ShapeKind.Line or ShapeKind.Curve or ShapeKind.Axes)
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
     *  - Z 必须 > 激光层(Z=15)，否则点数字会被当成激光笔落纸（OnViewportPressed 有 PressInOverlay 守卫）。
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
    // 落在画布浮层（计算器 / 点名）上的手指/指针 id：按下时登记，移动/抬起阶段用它直接排除，
    // 避免手指拖动浮层时画布一起平移（OnViewportMoved 只对 Touch 做平移，
    // 所以鼠标拖浮层正常、手指拖却会带动画布；点按钮时轻微移动也会误触发平移）。
    // 所有非模态浮层共用这一个集合 —— 每个浮层各存一份的话，漏登记一处就是一次「点不动」。
    private readonly HashSet<uint> _overlayPointerIds = new();

    private void CalcToggle_Click(object sender, RoutedEventArgs e)
    {
        if (CalcPanel.Visibility == Visibility.Visible) { HideCalc(); return; }

        // 打开：归位到右下角、清空上次结果
        CalcOffset.X = 0;
        CalcOffset.Y = 0;
        _calcExpr = "";
        _calcJustEvaluated = false;
        CalcShow("0");
        CalcPanel.Visibility = Visibility.Visible;
        SyncCanvasInput();   // 0.9.25：浮层开着时摘掉纸面的笔，笔才能点计算器的按钮
    }

    private void CalcClose_Click(object sender, RoutedEventArgs e) => HideCalc();

    /// <summary>收起计算器并清零（关浮层 / 回首页都会调）。</summary>
    private void HideCalc()
    {
        CalcPanel.Visibility = Visibility.Collapsed;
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
