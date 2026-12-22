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
/// 封面选择器：顶部是「封面」标题与当前选择，下面是分组按钮和 4 列 × 2 行的封面小样。
/// 每组 8 张（纯色组 7 张）；第一格点选即选中，右上角出现主色勾选标记。
///
/// 两处复用同一份构建逻辑：
/// <list type="bullet">
///   <item>「新建笔记」对话框里内嵌一块（跟着名称、纸张一起确认）；</item>
///   <item>卡片菜单「更换封面」弹独立对话框。</item>
/// </list>
///
/// 返回值语义：<c>-1</c> = 首页缩略图；<c>0..6</c> = 纯色块；<c>300..331</c> = 4 组设计封面；
/// 旧版 <c>100..123 / 200..223</c> 按顺序映射到新封面。
/// </summary>
internal static class CoverPicker
{
    private const double CellW = 84;
    private const double CellH = 105;
    private const double CellGapX = 10;
    private const double CellGapY = 10;
    private const double LabelGap = 5;
    private const int Columns = 4;

    /// <summary>一张小样的高度（兼容旧调用方的命名）。</summary>
    public const double CellHeight = CellH;

    /// <summary>整个选择器占的高度：标题 + 分组 + 说明 + 两行小样。</summary>
    public const double RowHeight = 390;

    /// <summary>纯色块数量（橙黄/珊瑚红/海蓝/翡翠绿/紫罗兰/玫红/阳光黄）。</summary>
    public const int TintCount = 7;

    /// <summary>
    /// 选择器在对话框里的推荐内容宽度。小样网格宽 4×84 + 3×10 = 366，留出边距后取 420；
    /// 窗口很窄时调用方会自行收窄，小样区域有横向滚动兜底。
    /// </summary>
    public const double GridWidth = 420;

    /// <summary>
    /// 纯色块封面的鲜艳色板。NoteCard / NoteRow / CoverPicker 的底色都从这里取，改色只改这一份。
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

    /// <summary>按索引取封面色（已做负数取模保护）。首页缩略图（-1）交给调用方处理。</summary>
    public static Color TintAt(int index)
        => SolidTints[((index % TintCount) + TintCount) % TintCount];

    /// <summary>
    /// 构建封面选择器。<paramref name="selected"/> 是初始选中值：
    /// -1 = 首页缩略图，0..6 = 纯色块，300..331 = 4 组设计封面，旧版照片 Id 会自动映射。
    /// 返回的 getter 用来在确认时取用户最终选中的那张。
    /// </summary>
    public static (Grid Grid, Func<int> Selected) Build(
        int selected, Action<int>? onPick = null, double maxWidth = GridWidth,
        bool embedded = false, bool hideAuto = false)
    {
        // 旧版照片 Id（100..223）在换封面后仍要能落到一张有效的新封面；
        // 这里先把它们归一化成当前段 Id，选中框才能对上格子。
        if (selected >= 0 && CoverPhotos.IsPhoto(selected))
        {
            var index = CoverPhotos.IndexOf(selected);
            selected = CoverPhotos.IdOf(index / CoverPhotos.PerGroup, index % CoverPhotos.PerGroup);
        }

        var current = selected < 0 ? -1
            : CoverPhotos.IsPhoto(selected) ? selected
            : selected % TintCount;

        // 0 = 纯色组，1..4 = A/B/C/D。
        // -1 默认停在 A 组；老笔记如果手选过纯色，打开「更换封面」仍回到纯色组。
        var activeTab = CoverPhotos.IsPhoto(current) ? CoverPhotos.GroupOf(current) + 1
            : current >= 0 ? 0
            : 1;

        var root = new Grid
        {
            MaxWidth = maxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            RowSpacing = 10
        };
        for (var i = 0; i < 4; i++)
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 第 0 行：标题 + 当前选择（嵌进「新建笔记」时由外层提供标题，这里不重复画） ----
        var chosen = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        if (!embedded)
        {
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = "封面",
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeService.Brush("TextPrimary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            chosen.Visibility = Visibility.Visible;
            Grid.SetColumn(title, 0);
            Grid.SetColumn(chosen, 1);
            header.Children.Add(title);
            header.Children.Add(chosen);
            Grid.SetRow(header, 0);
            root.Children.Add(header);
        }

        // ---- 第 1 行：分组按钮 + 首页缩略图 ----
        var tabRow = new Grid();
        tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var tabs = new List<Button>();
        for (var i = 0; i < CoverPhotos.TabLabels.Length; i++)
        {
            var tab = new Button
            {
                Content = CoverPhotos.TabLabels[i],
                FontSize = 12.5,
                Padding = new Thickness(12, 4, 12, 4),
                MinHeight = 32,
                MinWidth = 0,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(0)
            };
            AutomationProperties.SetName(tab, "封面分组 " + CoverPhotos.GroupNames[i]);
            tabs.Add(tab);
            tabPanel.Children.Add(tab);
        }

        var tabScroller = new ScrollViewer
        {
            Content = tabPanel,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var tabHost = new Border
        {
            Background = ThemeService.Brush("HoverBg"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = tabScroller
        };
        Grid.SetColumn(tabHost, 0);
        tabRow.Children.Add(tabHost);

        var autoButton = new Button
        {
            Content = "首页缩略图",
            FontSize = 12.5,
            Padding = new Thickness(11, 4, 11, 4),
            MinHeight = 32,
            MinWidth = 0,
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(0)
        };
        AutomationProperties.SetName(autoButton, "首页缩略图封面");
        ToolTipService.SetToolTip(autoButton, "不用封面图片，卡片直接显示文件的第一页（PDF 或手写笔记首页）");
        Grid.SetColumn(autoButton, 1);
        tabRow.Children.Add(autoButton);
        if (hideAuto) autoButton.Visibility = Visibility.Collapsed;

        Grid.SetRow(tabRow, 1);
        root.Children.Add(tabRow);

        // ---- 第 2 行：分组说明 ----
        var hint = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeService.Brush("TextTertiary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = embedded ? Visibility.Collapsed : Visibility.Visible
        };
        Grid.SetRow(hint, 2);
        root.Children.Add(hint);

        // ---- 第 3 行：4 列 × 2 行封面小样 ----
        var cellsGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            ColumnSpacing = CellGapX,
            RowSpacing = CellGapY
        };
        for (var c = 0; c < Columns; c++)
            cellsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var r = 0; r < 2; r++)
            cellsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var cellsScroller = new ScrollViewer
        {
            Content = cellsGrid,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(cellsScroller, 3);
        root.Children.Add(cellsScroller);

        var cells = new List<(Border SelectionRing, Border CheckBadge, TextBlock Label, int Value)>();

        void PaintTab(Button b, bool on)
        {
            b.Background = on ? ThemeService.Brush("Surface") : ThemeService.Brush("Transparent");
            b.Foreground = on
                ? ThemeService.Brush("AccentDeep")
                : ThemeService.Brush("TextSecondary");
            b.BorderThickness = new Thickness(0);
        }

        void PaintOption(Button b, bool on)
        {
            b.Background = on ? ThemeService.Brush("AccentSoft") : ThemeService.Brush("AccentFaint");
            b.Foreground = on
                ? ThemeService.Brush("AccentDeep")
                : ThemeService.Brush("TextSecondary");
            b.BorderThickness = new Thickness(0);
        }

        void RebuildCells()
        {
            cellsGrid.Children.Clear();
            cells.Clear();

            var isPlain = activeTab == 0;
            var count = isPlain ? TintCount : CoverPhotos.PerGroup;
            var cellW = embedded ? 94 : CellW;
            var cellH = embedded ? 118 : CellH;

            for (var i = 0; i < count; i++)
            {
                var value = isPlain ? i : CoverPhotos.IdOf(activeTab - 1, i);

                // 纯色组是一块圆角色；设计封面组用 Sample（平均色兜底 + 圆角 ImageBrush）。
                var inner = isPlain
                    ? new Border
                    {
                        Width = cellW,
                        Height = cellH,
                        CornerRadius = new CornerRadius(11),
                        Background = new SolidColorBrush(SolidTints[i])
                    }
                    : CoverPhotos.Sample(value, cellW, cellH, 11);

                var image = new Grid
                {
                    Width = cellW,
                    Height = cellH
                };
                image.Children.Add(inner);

                var baseRing = new Border
                {
                    Width = cellW,
                    Height = cellH,
                    CornerRadius = new CornerRadius(11),
                    BorderBrush = ThemeService.Brush("Divider"),
                    BorderThickness = new Thickness(1),
                    IsHitTestVisible = false
                };
                image.Children.Add(baseRing);

                var selectionRing = new Border
                {
                    Width = cellW,
                    Height = cellH,
                    CornerRadius = new CornerRadius(11),
                    BorderBrush = ThemeService.Brush("Accent"),
                    BorderThickness = new Thickness(2.5),
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false
                };
                image.Children.Add(selectionRing);

                var checkBadge = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(12),
                    Background = ThemeService.Brush("Accent"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 6, 6),
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = "\uF28E",
                        FontFamily = ThemeService.Find("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons"),
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                image.Children.Add(checkBadge);

                var label = isPlain ? $"纯色 {i + 1}" : CoverPhotos.NameOf(value);
                var labelBlock = new TextBlock
                {
                    Text = label,
                    Width = cellW,
                    FontSize = 12.5,
                    Foreground = ThemeService.Brush("TextSecondary"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    Margin = new Thickness(0, LabelGap, 0, 0),
                    Visibility = embedded ? Visibility.Collapsed : Visibility.Visible
                };

                var tile = new Grid();
                tile.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                tile.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(image, 0);
                Grid.SetRow(labelBlock, 1);
                tile.Children.Add(image);
                tile.Children.Add(labelBlock);

                var cellValue = value;
                var button = new Button
                {
                    Width = cellW,
                    Height = embedded ? cellH : cellH + 28,
                    Style = ThemeService.Find("CoverCellButton") as Style,
                    Content = tile
                };

                AutomationProperties.SetName(button,
                    isPlain ? label : $"{CoverPhotos.GroupNames[activeTab]} · {label}");
                ToolTipService.SetToolTip(button,
                    isPlain ? label : $"{CoverPhotos.GroupNames[activeTab]} · {label}");

                button.Click += (_, _) =>
                {
                    current = cellValue;
                    Refresh();
                    onPick?.Invoke(cellValue);
                };

                Grid.SetColumn(button, i % Columns);
                Grid.SetRow(button, i / Columns);
                cellsGrid.Children.Add(button);
                cells.Add((selectionRing, checkBadge, labelBlock, cellValue));
            }
        }

        void Refresh()
        {
            foreach (var (selectionRing, checkBadge, label, value) in cells)
            {
                var on = value == current;
                selectionRing.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                checkBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                label.Foreground = ThemeService.Brush(on ? "Accent" : "TextSecondary");
                label.FontWeight = on
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal;
            }

            for (var i = 0; i < tabs.Count; i++) PaintTab(tabs[i], i == activeTab);
            PaintOption(autoButton, current < 0);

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
    /// 四列两行的小样在 390 高度内全部可见；保留签名以兼容两处调用方。
    /// </summary>
    public static void EnsureVisible(ScrollViewer scroll, int index)
    {
    }

    /// <summary>
    /// 独立的封面选择弹窗（卡片菜单「更换封面」用）。取消返回 null。
    /// </summary>
    public static async Task<int?> ShowAsync(XamlRoot root, int current)
    {
        var (grid, selected) = Build(current, null, 420, embedded: true);
        var body = new StackPanel { Width = 420, Spacing = 12 };
        body.Children.Add(grid);

        var noteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        noteRow.Children.Add(new TextBlock
        {
            Text = "ⓘ",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = ThemeService.Brush("Accent"),
            VerticalAlignment = VerticalAlignment.Top
        });
        noteRow.Children.Add(new TextBlock
        {
            Text = "封面只影响首页卡片与列表中的预览，不会改变笔记内容。",
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 362
        });
        body.Children.Add(new Border
        {
            Padding = new Thickness(11, 10, 11, 10),
            CornerRadius = new CornerRadius(11),
            Background = ThemeService.Brush("AccentFaint"),
            Child = noteRow
        });

        var dialog = new FocusDialog
        {
            Title = "选择封面",
            Subtitle = "挑一张和内容气质相配的封面",
            Content = body,
            PrimaryButtonText = "使用这张",
            PrimaryButtonIcon = "\uF28E",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root,
            RequestedTheme = ThemeService.IsDark ? ElementTheme.Dark : ElementTheme.Light
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary ? selected() : null;
    }
}
