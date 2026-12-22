using System.Collections.Generic;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace FocusNote;

/// <summary>
/// 橡皮粗细（0.9.121）：橡皮有自己独立的四档，不再跟着笔尖宽度走。
///
/// <para>为什么不做成工具栏里多加几个按钮：编辑页工具栏已经塞满了，
/// 按项目里的老规矩（钢笔笔感、图形面板、图片插入），「再点一次已选中的工具图标」
/// 就是打开这个工具自己的设置。橡皮图标左下角的小圆点直接画出当前档的大小。</para>
///
/// <para>半径单位是页内 DIP，和 <see cref="MainWindow.EraserRadius"/> 的命中判定同一套；
/// 写到 settings.json 后重启仍在。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>四档橡皮半径（页内 DIP）。直径分别是 12 / 24 / 44 / 80。</summary>
    internal static readonly double[] EraserRadii = [6, 12, 22, 40];

    private static readonly string[] EraserSizeNames = ["细", "中", "粗", "超粗"];

    /// <summary>真正参与命中判定的半径；定义在 Objects.cs 的 EraserRadius 里读它。</summary>
    private double _eraserRadius = 12;

    // 1.2.13：橡皮光标的当前直径，用于避免每帧重写 Width/Height 触发布局
    private double _eraserCursorD = -1;

    private int _eraserSizeIndex = 1;

    private FocusDialog? _eraserDialog;

    /// <summary>按下时橡皮是不是已经选中。Click 到达时 RadioButton 已变 Checked，只能这里取。</summary>
    private bool _eraserPressedWasChecked;

    private void EraserTool_PointerPressed(object sender, PointerRoutedEventArgs e) =>
        _eraserPressedWasChecked = ToolEraser.IsChecked == true;

    /// <summary>第一次点 = 选橡皮；已选中再点 = 弹四档粗细小窗。</summary>
    private void EraserTool_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || !_eraserPressedWasChecked) return;
        _eraserPressedWasChecked = false;   // 键盘 / 快捷键激活时没有 PointerPressed，别吃陈旧的旧值

        if (_tool != ToolKind.Eraser) return;
        ShowEraserSizeMenu();
    }

    private void ShowEraserSizeMenu()
    {
        if (_eraserDialog is not null) return;   // 已经开着就不重开

        FocusDialog? dialog = null;
        var panel = BuildEraserSizePanel(() => dialog?.Hide());

        FocusDialog.SetAnchor(ToolEraser);
        dialog = new FocusDialog
        {
            Title = "橡皮粗细",
            CompactBadge = "选择即应用",
            Content = panel,
            QuickPanel = true,             // 和形状面板一致：没有 ✓✕，点窗外 / Esc 收起
            XamlRoot = Root.XamlRoot,
            Anchor = ToolEraser,
            StripExplanations = false
        };
        StyleDialog(dialog);
        _eraserDialog = dialog;
        _ = ShowEraserSizePanelAsync(dialog);
    }

    private async Task ShowEraserSizePanelAsync(FocusDialog dialog)
    {
        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            InkProbe.Log("ERASER-SIZE panel fail " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_eraserDialog, dialog)) _eraserDialog = null;
        }
    }

    /// <summary>四格面板：圆点直径就是相对大小，下面写档名，选完立刻收起。</summary>
    private StackPanel BuildEraserSizePanel(Action close)
    {
        var panel = new StackPanel { Spacing = 6, Width = 258, Padding = new Thickness(8, 8, 8, 6) };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(row);

        var cells = new ToggleButton[EraserRadii.Length];
        var circles = new Ellipse[EraserRadii.Length];

        void Refresh()
        {
            for (var i = 0; i < cells.Length; i++)
            {
                var on = i == _eraserSizeIndex;
                if (cells[i] is null) continue;
                cells[i].Background = on
                    ? Res("AccentSoft")
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                if (circles[i] is not null)
                    circles[i].Fill = on ? Res("Accent") : Res("IconNormal");
            }
        }

        for (var i = 0; i < EraserRadii.Length; i++)
        {
            // 面板里的圆点不可能按 1:1 画（超粗那档有 80 DIP），按半径压缩到 6~21 px
            var d = Math.Clamp(3 + EraserRadii[i] * 0.45, 6, 21);
            var circle = new Ellipse
            {
                Width = d,
                Height = d,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            circles[i] = circle;

            var glyph = new Grid { Width = 26, Height = 24 };
            glyph.Children.Add(circle);

            var cell = new ToggleButton
            {
                Style = ThemeService.Find("ToolToggle") as Style,
                Width = 55,
                Height = 62,
                Content = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    Spacing = 3,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        glyph,
                        new TextBlock
                        {
                            Text = EraserSizeNames[i],
                            FontSize = 11,
                            Foreground = Res("TextSecondary"),
                            HorizontalAlignment = HorizontalAlignment.Center
                        }
                    }
                }
            };
            var size = EraserRadii[i];
            ToolTipService.SetToolTip(cell, $"{EraserSizeNames[i]} · 直径 {size * 2:0.#}");
            AutomationProperties.SetName(cell, $"橡皮{EraserSizeNames[i]}");
            var picked = i;
            cell.Click += (_, _) =>
            {
                SetEraserSize(picked);
                Refresh();
                close();          // 和形状面板一样，选完立刻收起
            };
            cells[i] = cell;
            row.Children.Add(cell);
        }

        Refresh();
        panel.Children.Add(BuildClearInkRow(close));
        return panel;
    }

    /// <summary>
    /// 橡皮面板底部那一行「清除本页墨迹」（0.9.12x）。
    ///
    /// <para>它是橡皮的「整页版」：橡皮擦一笔，这一行把这一页的笔迹一次全擦掉。
    /// 所以跟橡皮住在一起，不单占工具栏一格 —— 工具栏右侧那组本来就贴着窗口按钮了
    ///（见 PageMenuShotForTestAsync 里那条「默认窗宽 1187 DIP 会裁掉导出」的注释）。</para>
    ///
    /// <para>只清墨迹，美化出来的文字和插入的图片留着；不弹确认框，
    /// 整页笔迹记成一步撤销，Ctrl+Z 一次全回来。实现见 MainWindow.ClearInk.cs。</para>
    /// </summary>
    private FrameworkElement BuildClearInkRow(Action close)
    {
        var row = new Button
        {
            Style = ThemeService.Find("TextButton") as Style,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Height = 38,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new FontIcon
        {
            Glyph = "\uE5E5",                 // eraser_24，和橡皮工具同一个语义
            FontSize = 16,
            FontFamily = IconFace,
            Foreground = Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        line.Children.Add(new TextBlock
        {
            Text = "清除本页墨迹",
            FontSize = 13,
            Foreground = Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Content = line;

        ToolTipService.SetToolTip(row, "把这一页的笔迹一次擦干净 · 文字和图片保留 · 可撤销");
        AutomationProperties.SetName(row, "清除本页墨迹");
        row.Click += (_, _) =>
        {
            close();                 // 先收面板（和选粗细一致），再动手
            ClearCurrentPageInk();
        };

        var host = new StackPanel { Spacing = 0 };
        host.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(2, 2, 2, 4),
            Background = Res("Divider")
        });
        host.Children.Add(row);
        return host;
    }

    /// <summary>选中一档：改半径 → 落盘 → 刷图标角标 / 粗细圆点 → 立刻对下一笔生效。</summary>
    private void SetEraserSize(int index)
    {
        index = Math.Clamp(index, 0, EraserRadii.Length - 1);
        _eraserSizeIndex = index;
        _eraserRadius = EraserRadii[index];
        AppSettings.SetEraserRadius(_eraserRadius);

        SyncWidthUi();     // 橡皮模式下那三个圆点画的是橡皮尺寸，见 MainWindow.Settings.cs
        ApplyTool();

        InkProbe.Log($"ERASER-SIZE {EraserSizeNames[index]} radius={_eraserRadius:0.##}");
    }

    /// <summary>
    /// 纸面上的橡皮光标圈：只认笔（Pen）。手指 / 鼠标一律不画圈——它们压在纸上冒出一圈
    /// 既挡视线又误导（看着像能擦，实际擦除只交给笔），还会把正在擦的那支笔的圈挪走。
    /// 笔尖（橡皮工具）和笔尾（任意工具下倒转笔身）都走这里，直径按当前缩放换算，
    /// 画出来多少就擦掉多少。
    /// <para>笔悬停时 PointerMoved 也会来，那时 <paramref name="inContact"/> 为 false 就收圈；
    /// 已经进入擦除（_erasing）则无条件跟手，避免个别驱动误报 contact 让圈闪没。</para>
    /// </summary>
    private void UpdateEraserCursor(Windows.Foundation.Point viewPoint,
        Microsoft.UI.Input.PointerDeviceType device, bool inContact, uint pointerId)
    {
        if (EraserCursor is null || EraserCursorOffset is null) return;

        // 非笔指针直接忽略，不动圈的显示状态：另一支笔可能正在擦。
        if (device != Microsoft.UI.Input.PointerDeviceType.Pen) return;

        var erasingNow = _erasing && pointerId == _erasePointerId;
        if (_tool != ToolKind.Eraser && !erasingNow)
        {
            HideEraserCursor();
            return;
        }
        if (!inContact && !erasingNow)
        {
            HideEraserCursor();
            return;
        }

        var d = Math.Max(6, EraserRadius * 2 * _zoom);

        // 1.2.13：Width/Height 会触发布局，直径没变就别写（擦除过程中直径恒定）；
        // 跟手只靠 TranslateTransform，那是纯合成层变换，每帧写也不贵。
        if (Math.Abs(d - _eraserCursorD) > 0.01)
        {
            EraserCursor.Width = d;
            EraserCursor.Height = d;
            _eraserCursorD = d;
        }
        EraserCursorOffset.X = viewPoint.X - d / 2;
        EraserCursorOffset.Y = viewPoint.Y - d / 2;
        if (EraserCursor.Visibility != Visibility.Visible)
            EraserCursor.Visibility = Visibility.Visible;
    }

    private void HideEraserCursor()
    {
        // 书写时每个 PointerMoved 都会走这里。已经是 Collapsed 就别再写一次
        // Visibility —— 依赖属性赋值会让这个元素每帧白白参与一次失效重绘。
        if (EraserCursor is not null && EraserCursor.Visibility != Visibility.Collapsed)
            EraserCursor.Visibility = Visibility.Collapsed;
    }

    /// <summary>橡皮图标左下角的小圆点：直径随档位变，提示里写明当前是几档。</summary>
    private void SyncEraserBadge()
    {
        if (DotEraser is null || ToolEraser is null) return;

        var d = Math.Clamp(3.5 + _eraserRadius * 0.24, 4.5, 13);
        DotEraser.Width = d;
        DotEraser.Height = d;
        DotEraser.Fill = Res("Accent");

        var name = EraserSizeNames[Math.Clamp(_eraserSizeIndex, 0, EraserSizeNames.Length - 1)];
        ToolTipService.SetToolTip(ToolEraser,
            $"橡皮 · 当前{name}（直径 {_eraserRadius * 2:0.#}） · 再点一次选粗细  (6)");
        AutomationProperties.SetName(ToolEraser, $"橡皮，当前{name}");
    }
}
