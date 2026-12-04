using System;
using System.Collections.Generic;
using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 封面选择器：顶上一排分组按钮（纯色 / A 纸感 / B 光景 / C 教室 / D 升级），
/// 下面一行是这一组的封面小样，点一张即选中；右边另有「首页缩略图」（不用封面图）。
///
/// 两处复用同一份构建逻辑：
/// <list type="bullet">
///   <item>「新建笔记」对话框里内嵌一块（跟着名字、纸张一起确认）；</item>
///   <item>卡片菜单「更换封面」弹独立对话框。</item>
/// </list>
///
/// 2026-11-15：新增 A/B/C/D 四组真实照片封面；0.9.44 扩容到 A~F 六组、每组 8 张共 48 张
/// （见 <see cref="CoverPhotos"/>），原来的 7 个纯色块和「自动」原样保留，老笔记的封面不会变。
/// 小样统一 60×54，就是首页卡片 168×150 的等比缩小。
///
/// 返回值语义：<c>-1</c> = 不用封面图，卡片显示文件首页缩略图；<c>0..6</c> = 纯色块；
/// <c>100..123</c> = 老四组照片；<c>200..223</c> = 新增照片（含 E/F 两组）。
/// 2026-11-23：首页卡片改成「手选封面优先、首页缩略图兜底」，所以 -1 的叫法从「自动」
/// 改成「首页缩略图」，让用户一眼看懂选它是要显示文件内容首页而不是色块。
/// </summary>
internal static class CoverPicker
{
    private const double CellW = 60;
    private const double CellH = 54;
    private const double Pad = 4;
    private const double Gap = 4;

    /// <summary>一行小样的高度（兼容旧调用方的命名）。</summary>
    public const double CellHeight = CellH;

    /// <summary>整个选择器占的高度：分组按钮 + 说明 + 一行小样，留一点余量。</summary>
    public const double RowHeight = 140;

    /// <summary>纯色块数量（橙黄/珊瑚红/海蓝/翡翠绿/紫罗兰/玫红/阳光黄）。</summary>
    public const int TintCount = 7;

    /// <summary>
    /// 网格总宽：按照片组 8 张算（8 格 + 7 个间距）。
    /// 纯色组只有 7 张，列数按实际张数重建，照样精确居中。
    /// </summary>
    public const double GridWidth =
        CoverPhotos.PerGroup * (CellW + Pad) + (CoverPhotos.PerGroup - 1) * Gap;

    /// <summary>
    /// 纯色块封面的鲜艳色板。NoteCard / NoteRow 的封面底色都从这里取，改色只改这一份。
    /// </summary>
    public static readonly Color[] SolidTints =
    [
        Color.FromArgb(255, 242, 162, 60),  // #F2A23C 橙黄
        Color.FromArgb(255, 236, 106, 87),  // #EC6A57 珊瑚红
        Color.FromArgb(255, 46, 155, 224),  // #2E9BE0 海蓝
        Color.FromArgb(255, 45, 185, 138),  // #2DB98A 翡翠绿
        Color.FromArgb(255, 152, 104, 214), // #9868D6 紫罗兰
        Color.FromArgb(255, 238, 122, 168), // #EE7AA8 玫红
        Color.FromArgb(255, 242, 194, 75),  // #F2C24B 阳光黄
    ];

    /// <summary>按索引取封面色（已做负数取模保护）。自动值（-1）交给调用方处理。</summary>
    public static Color TintAt(int index)
        => SolidTints[((index % TintCount) + TintCount) % TintCount];

    /// <summary>
    /// 构建封面选择器。<paramref name="selected"/> 是初始选中值：
    /// -1 = 首页缩略图，0..6 = 纯色块，100..123 = 老照片，200..223 = 新增照片。
    /// <paramref name="maxWidth"/> 是可用宽度上限；窗口特别窄时两行都能横向滚，
    /// 不会像 0.9.42 那样把「纯色 / 自动 / 首尾小样」直接裁掉看不见。
    /// 返回的 getter 用来在确认时取用户最终选中的那张。
    /// </summary>
    public static (Grid Grid, Func<int> Selected) Build(
        int selected, Action<int>? onPick = null, double maxWidth = GridWidth)
    {
        // 自动分配留下的 0..23 不是用户手选，归到纯色组去显示对应的那一格；
        // 照片 Id 原样保留，绝不取模，否则一张 B4 会莫名其妙变成色块 2。
        var current = selected < 0 ? -1
            : CoverPhotos.IsPhoto(selected) ? selected
            : selected % TintCount;

        // 0 = 纯色组，1..4 = A/B/C/D。
        // 「自动」时默认停在 A 组：新建笔记一打开就能看见新加的照片封面；
        // 老笔记如果手选过纯色，打开「更换封面」仍回到纯色组并高亮原来那一格。
        var activeTab = CoverPhotos.IsPhoto(current) ? CoverPhotos.GroupOf(current) + 1
            : current >= 0 ? 0
            : 1;

        var root = new Grid
        {
            // 不写死 Width：窗口窄时允许跟着容器收缩，配合下面两行的横向滚动，
            // 保证 5 个分组按钮、7 张小样和「自动」永远都能看到（0.9.43 修裁切）。
            MaxWidth = maxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            RowSpacing = 6
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 第 0 行：分组按钮 + 「自动」 ----
        var tabRow = new Grid();
        tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var tabs = new List<Button>();
        for (var i = 0; i < CoverPhotos.TabLabels.Length; i++)
        {
            var tab = new Button
            {
                Content = CoverPhotos.TabLabels[i],
                FontSize = 11.5,
                Padding = new Thickness(9, 3, 9, 3),
                MinHeight = 28,
                MinWidth = 0
            };
            AutomationProperties.SetName(tab, "封面分组 " + CoverPhotos.GroupNames[i]);
            tabs.Add(tab);
            tabPanel.Children.Add(tab);
        }
        // 包一层横向滚动：窗口窄到放不下 5 个组名时，可以滑过去看，不会被裁掉。
        var tabScroller = new ScrollViewer
        {
            Content = tabPanel,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(tabScroller, 0);
        tabRow.Children.Add(tabScroller);

        var autoButton = new Button
        {
            Content = "首页缩略图",
            FontSize = 11.5,
            Padding = new Thickness(10, 3, 10, 3),
            MinHeight = 28,
            MinWidth = 0
        };
        AutomationProperties.SetName(autoButton, "首页缩略图封面");
        ToolTipService.SetToolTip(autoButton, "不用封面图片，卡片直接显示文件的第一页（PDF 或手写笔记首页）");
        Grid.SetColumn(autoButton, 1);
        tabRow.Children.Add(autoButton);

        Grid.SetRow(tabRow, 0);
        root.Children.Add(tabRow);

        // ---- 第 1 行：分组说明 + 当前选中 ----
        var hintRow = new Grid();
        hintRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hintRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hint = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeService.Brush("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(hint, 0);
        hintRow.Children.Add(hint);

        var chosen = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeService.Brush("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(chosen, 1);
        hintRow.Children.Add(chosen);

        Grid.SetRow(hintRow, 1);
        root.Children.Add(hintRow);

        // ---- 第 2 行：这一组的封面小样 ----
        var cellsGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            ColumnSpacing = Gap
        };
        // 列数在 RebuildCells 里按这一组实际张数重建（纯色 7 列 / 照片 8 列），
        // 不预留空列，免得多出一个空间距把整行推偏。

        // 八张小样最宽 540；容器比它窄时给一条横向滚动，绝不硬裁掉首尾两张。
        var cellsScroller = new ScrollViewer
        {
            Content = cellsGrid,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(cellsScroller, 2);
        root.Children.Add(cellsScroller);

        var cells = new List<(Border Frame, int Value)>();

        void PaintButton(Button b, bool on)
        {
            b.Background = on ? ThemeService.Brush("Accent") : ThemeService.Brush("AccentFaint");
            b.Foreground = on
                ? new SolidColorBrush(Microsoft.UI.Colors.White)
                : ThemeService.Brush("TextSecondary");
            b.BorderBrush = on ? ThemeService.Brush("Accent") : ThemeService.Brush("Divider");
            b.BorderThickness = new Thickness(1);
        }

        void RebuildCells()
        {
            cellsGrid.ColumnDefinitions.Clear();
            cellsGrid.Children.Clear();
            cells.Clear();

            var isPlain = activeTab == 0;
            var count = isPlain ? TintCount : CoverPhotos.PerGroup;
            for (var c = 0; c < count; c++)
                cellsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            for (var i = 0; i < count; i++)
            {
                var value = isPlain ? i : CoverPhotos.IdOf(activeTab - 1, i);

                // 纯色组就是一块颜色；照片组用统一的 Sample（自带圆角裁切和平均色兜底）
                var inner = isPlain
                    ? new Border
                    {
                        Width = CellW,
                        Height = CellH,
                        CornerRadius = new CornerRadius(4),
                        Background = new SolidColorBrush(SolidTints[i])
                    }
                    : CoverPhotos.Sample(value, CellW, CellH);

                var frame = new Border
                {
                    Width = CellW + Pad,
                    Height = CellH + Pad,
                    CornerRadius = new CornerRadius(5),
                    Child = inner
                };

                var cellValue = value;
                var button = new Button
                {
                    Width = CellW + Pad,
                    Height = CellH + Pad,
                    Style = ThemeService.Find("CoverCellButton") as Style,
                    Content = frame
                };

                var label = isPlain ? $"纯色 {i + 1}" : CoverPhotos.NameOf(value);
                AutomationProperties.SetName(button, label);
                ToolTipService.SetToolTip(button,
                    isPlain ? label : $"{CoverPhotos.GroupNames[activeTab]} · {label}");

                button.Click += (_, _) =>
                {
                    current = cellValue;
                    Refresh();
                    onPick?.Invoke(cellValue);
                };

                Grid.SetColumn(button, i);
                cellsGrid.Children.Add(button);
                cells.Add((frame, cellValue));
            }
        }

        void Refresh()
        {
            foreach (var (frame, value) in cells)
            {
                var on = value == current;
                frame.BorderBrush = ThemeService.Brush(on ? "Accent" : "Divider");
                frame.BorderThickness = new Thickness(on ? 2.5 : 1);
            }

            for (var i = 0; i < tabs.Count; i++) PaintButton(tabs[i], i == activeTab);
            PaintButton(autoButton, current < 0);

            hint.Text = $"{CoverPhotos.GroupNames[activeTab]} · {CoverPhotos.GroupTags[activeTab]}";
            chosen.Text = current < 0 ? "已选：首页缩略图"
                : CoverPhotos.IsPhoto(current) ? "已选：" + CoverPhotos.NameOf(current)
                : "已选：纯色 " + (current + 1);
        }

        // 事件订阅必须放在所有局部变量、局部函数都声明完之后：
        // C# 会分析局部函数捕获变量的「明确赋值」，太早订阅会报 CS0165。
        for (var i = 0; i < tabs.Count; i++)
        {
            var tabIndex = i;
            tabs[i].Click += (_, _) =>
            {
                activeTab = tabIndex;
                RebuildCells();
                Refresh();
            };
        }

        autoButton.Click += (_, _) =>
        {
            current = -1;
            Refresh();
            onPick?.Invoke(-1);
        };

        RebuildCells();
        Refresh();
        return (root, () => current);
    }

    /// <summary>
    /// 把选中那格滚进视野。改成分组后每组最多 7 张、单行一屏看全，用不着滚；
    /// 保留签名以兼容两处调用方。
    /// </summary>
    public static void EnsureVisible(ScrollViewer scroll, int index)
    {
        // 分组切换后所有小样都在第一行，本来就可见。
    }

    /// <summary>
    /// 独立的封面选择弹窗（卡片菜单「更换封面」用）。取消返回 null。
    /// </summary>
    public static async Task<int?> ShowAsync(XamlRoot root, int current)
    {
        // 0.9.43 修「更换封面显示不全」：FocusDialog 按 Content.Width 决定卡片宽度，
        // 这个独立弹窗的 Content 只有一块选择器，原先没写宽度 → 按默认 420 开卡，
        // 而选择器要 476，左右各被裁掉约 50：「纯色」「自动」和首尾两张小样全看不见。
        // 这里显式给出内容宽度，让卡片跟着撑到 526（和「新建笔记」那条路径一致）。
        // 反推可用宽度：卡片上限 min(640, 窗口宽-32)，卡片 = 内容宽 + 内边距 48 + 边框 2。
        double hostW = (root.Content as FrameworkElement)?.ActualWidth ?? 0;
        if (hostW <= 0) hostW = root.Size.Width;
        if (hostW <= 0) hostW = 1280;
        var ceiling = Math.Min(640d, hostW - 32);
        var contentWidth = Math.Clamp(GridWidth, 320, Math.Max(320, ceiling - 50));

        var (grid, selected) = Build(current, null, contentWidth);

        var scroll = new ScrollViewer
        {
            Content = grid,
            Width = contentWidth,
            // 分组按钮 + 说明 + 一行小样，给足余量，说明文字不会再被切掉
            MaxHeight = RowHeight + 40,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };

        var dialog = new FocusDialog
        {
            Title = "选择封面",
            Content = scroll,
            PrimaryButtonText = "使用这张",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root,
            RequestedTheme = ThemeService.IsDark ? ElementTheme.Dark : ElementTheme.Light
        };

        dialog.Opened += (_, _) => EnsureVisible(scroll, selected());

        return await dialog.ShowAsync() == ContentDialogResult.Primary ? selected() : null;
    }
}
