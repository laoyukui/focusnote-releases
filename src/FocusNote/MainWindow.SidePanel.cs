using FocusNote.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace FocusNote;

/// <summary>
/// 工具栏右端那颗「导出」图标点开的侧栏（0.9.91）。
///
/// <para>
/// 以前导出是一个文字按钮，页面级操作（加空白 / 插页 / 删页 / 换纸型）藏在每页
/// 右上角的小「⋯」里，两处都得先找准位置。现在合并成一栏：点图标从右边滑出一块
/// 面板，上面是整本导出，下面是「本页」「页面」「纸张背景」，都作用于侧栏顶部
/// 写明的当前页。
/// </para>
///
/// <para>
/// <b>为什么用 Flyout 而不是真的往界面里插一列</b>：墨迹渲染在独立的合成层上，
/// 层级高于所有 XAML。真插一列会把 Viewport 挤窄，触发整本纸面重画——那正是
/// 0.9.76 之前反复 0xC000027B 的触发路径。Flyout 是同一个岛上的 Popup，
/// 能正常盖住墨迹，也不动布局。要盖住墨迹又不能动布局，只剩这一条路。
/// </para>
///
/// <para>
/// 以后加功能：在 <see cref="BuildActionPanel"/> 里再来一段
/// <c>PanelSection</c> + 几行 <c>PanelRow</c> 就行，不用碰工具栏和页面。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>当前打开的侧栏。强引用防 GC（Flyout 被回收会自己消失）。</summary>
    private Flyout? _actionPanel;

    /// <summary>侧栏内容根。自检要单独渲染它（Popup 不在主视觉树里，截窗口截不到）。</summary>
    private StackPanel? _actionPanelHost;

    private void ExportPanel_Click(object sender, RoutedEventArgs e)
    {
        // 再点一次同一个图标 = 收起
        if (_actionPanel is { IsOpen: true })
        {
            _actionPanel.Hide();
            return;
        }

        ShowActionPanel();
    }

    private void ShowActionPanel()
    {
        if (_active is not { } session || session.Pages.Count == 0) return;

        var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
        var flyout = BuildActionPanel(session, page);
        _actionPanel = flyout;

        // 图标双态：展开时换成无箭头的「打开态」，收起时回到带箭头那颗
        ExportImage.Source = new BitmapImage(new Uri("ms-appx:///Assets/ToolIcons/bar_export_open.png"));
        flyout.Closed += (_, _) =>
        {
            ExportImage.Source = new BitmapImage(new Uri("ms-appx:///Assets/ToolIcons/bar_export.png"));
            if (ReferenceEquals(_actionPanel, flyout)) _actionPanel = null;
        };

        // 贴右边缘向下展开，视觉上就是从右边拉出来的一条侧栏。
        // ShowEditorFlyout 会把它登记进 _openFlyouts —— 面板开着时笔不会落到纸上。
        flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        ShowEditorFlyout(flyout, ExportButton);
    }

    private void HideActionPanel() => _actionPanel?.Hide();

    private Flyout BuildActionPanel(EditorSession session, PageView page)
    {
        var content = BuildActionPanelContent(session, page);
        _actionPanelHost = content;
        return new Flyout { Content = content };
    }

    /// <summary>
    /// 自检用：把侧栏里所有「可点的行」的文字按顺序列出来。
    /// 不建立 Flyout、不显示，纯数据结构 —— 命令行探针据此断言
    /// 「PDF 会话里没有插页/删页」「空白笔记里三项纸型都在」这类规矩。
    /// </summary>
    private IReadOnlyList<string> ActionPanelRowTexts(EditorSession session, PageView page)
    {
        var content = BuildActionPanelContent(session, page);
        return content.Children
            .OfType<Button>()
            .Select(b => b.Tag as string ?? b.Content?.ToString() ?? "")
            .Where(t => t.Length > 0)
            .ToList();
    }

    private StackPanel BuildActionPanelContent(EditorSession session, PageView page)
    {
        var isPdf = session.Doc is not null;
        var index = page.Index;
        var count = session.Pages.Count;

        var root = new StackPanel
        {
            Width = 264,
            Padding = new Thickness(12, 10, 12, 12)
        };

        // ---- 抬头 ----
        root.Children.Add(new TextBlock
        {
            Text = "导出与页面",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = Res("TextPrimary")
        });

        root.Children.Add(new TextBlock
        {
            Text = $"第 {index + 1} 页 · 共 {count} 页",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            Margin = new Thickness(0, 2, 0, 0)
        });

        // ---- 导出 ----
        PanelSection(root, "导出");

        PanelRow(root, "导出整本为 PDF", "Ctrl+E", () => _ = ExportAllQuickAsync());
        PanelRow(root, "导出选中页…", "1, 3-5", () => _ = BeginExportAsync(selectPages: true));

        // ---- 本页：页面留白（PDF 页也有）----
        PanelSection(root, "本页");

        PanelRow(root, "页面留白调整…", null, () => Blank_Click(this, new RoutedEventArgs()));

        // 试卷刷题最常用的一个动作：题目下面直接留出一块能写计算过程的地方
        PanelRow(root, "底部再留 1/4 页", null, () =>
        {
            var bottom = Math.Max(page.Margin.B, page.BaseH * 0.25);
            _ = ApplyMarginsAsync(session, page,
                new PageMargin { L = page.Margin.L, T = page.Margin.T, R = page.Margin.R, B = bottom },
                page.MarginPaper, applyAll: false, includeNew: false);
        });

        PanelRow(root, page.HasMargin ? "清除本页留白" : "清除本页留白（还没加）", null,
            () => _ = ClearMarginsAsync(session, page), danger: true, enabled: page.HasMargin);

        // ---- 页面结构：只有空白笔记能做 ----
        // PDF 的页和文件一一对应，插页/删页会让整本批注错位，所以 PDF 会话不出现这一段。
        if (!isPdf)
        {
            PanelSection(root, "页面");

            PanelRow(root, "在前面插入一页", null,
                () => _ = InsertPageAsync(session, index, page.Paper));

            PanelRow(root, "在后面插入一页", null,
                () => _ = InsertPageAsync(session, index + 1, page.Paper));

            PanelRow(root, count <= 1 ? "删除这一页（至少要留一页）" : $"删除第 {index + 1} 页", null,
                () => _ = DeletePageAsync(session, page),
                danger: true, enabled: count > 1);

            PanelSection(root, "纸张背景");
            PanelPaperPicker(root, session, page);
        }

        return root;
    }

    /// <summary>一组小标题。缩进 4 让它和下面的行文字左对齐，看起来是一段而不是一行。</summary>
    private static void PanelSection(StackPanel host, string title)
    {
        host.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            Foreground = Res("TextTertiary"),
            Margin = new Thickness(4, 12, 0, 3)
        });
    }

    /// <summary>
    /// 一行操作：左边文字，右边灰色的快捷键/提示。点一下先收起侧栏再执行 ——
    /// 不收起的话，后面弹出的选页框会贴在侧栏上，而且插页之后这一栏的页数就过期了。
    /// </summary>
    private void PanelRow(StackPanel host, string text, string? hint, Action run,
                          bool danger = false, bool enabled = true)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = danger ? Res("DangerText") : Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (hint is not null)
        {
            var tail = new TextBlock
            {
                Text = hint,
                FontSize = 10.5,
                Foreground = Res("TextTertiary"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 2, 0)
            };
            Grid.SetColumn(tail, 1);
            grid.Children.Add(tail);
        }

        // 0.9.92：样式自带 hover / pressed 两层底色（见 Styles.xaml 的 PanelRowButton）。
        // 之前用默认 Button 模板 + 本地透明底，鼠标停上去看不出任何变化。
        var row = new Button
        {
            Style = (Style)Application.Current.Resources["PanelRowButton"],
            IsEnabled = enabled,
            Content = grid
        };

        // 自检（--page-manage-probe）靠这个 Tag 读行文字
        row.Tag = text;

        row.Click += (_, _) =>
        {
            // 先收起侧栏再执行：插页 / 导出都会让栏里写的页数过期，
            // 而且选页框贴在侧栏上很别扭
            _actionPanel?.Hide();
            host.DispatcherQueue.TryEnqueue(() => run());
        };

        host.Children.Add(row);
    }

    /// <summary>纸张背景三选一：分段按钮，当前纸型实心主色。</summary>
    private void PanelPaperPicker(StackPanel host, EditorSession session, PageView page)
    {
        var seg = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 2, 0, 0) };
        for (var i = 0; i < 3; i++) seg.ColumnDefinitions.Add(new ColumnDefinition());

        var kinds = new (string Label, string Kind)[]
        {
            ("空白", PaperKind.Blank),
            ("横线", PaperKind.Lined),
            ("网格", PaperKind.Grid)
        };

        for (var i = 0; i < kinds.Length; i++)
        {
            var (label, kind) = kinds[i];
            var active = page.Paper == kind;

            // 0.9.92：静止底色抽出来，hover 结束要还原成它
            var restBg = active ? Res("Accent") : Res("HoverBg");

            var cell = new Button
            {
                Height = 30,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false,
                FontSize = 12,
                Background = restBg,
                Foreground = active ? new SolidColorBrush(Microsoft.UI.Colors.White) : Res("TextPrimary"),
                Content = label
            };

            // 三选一也得给反馈：没选中的浮出淡紫（TabHoverBg），当前纸型直接压一点透明度
            cell.PointerEntered += (_, _) =>
            {
                if (active) cell.Opacity = 0.86;
                else cell.Background = Res("TabHoverBg");
            };
            cell.PointerExited += (_, _) =>
            {
                cell.Opacity = 1;
                cell.Background = restBg;
            };

            cell.Click += (_, _) =>
            {
                HideActionPanel();
                _ = SetPagePaperAsync(session, page, kind);
            };

            Grid.SetColumn(cell, i);
            seg.Children.Add(cell);
        }

        host.Children.Add(seg);
    }
}
