using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace FocusNote;

/// <summary>
/// 1.0.0 新建笔记弹窗的紧凑版内容。
///
/// <para>
/// 老版本把名称、纸型、封面一行行堆下来，弹窗又高又散。这里改成两栏：
/// 左边是随选择实时变化的预览，右边是名称 / 保存位置 / 纸张样式 / 纸张颜色；
/// 封面选择器放在下半部分的浅色圆角面板里，分组按钮 + 四列两行小样一次看全。
/// 整体宽 520。
/// </para>
/// </summary>
internal sealed class NewNoteDialogContent
{
    private readonly StackPanel _root;
    private readonly TextBox _nameBox = new()
    {
        PlaceholderText = "不填就用「未命名笔记」",
        MinHeight = 42,
        FontSize = 14,
        CornerRadius = new CornerRadius(10)
    };

    private readonly ComboBox _folderCombo = new()
    {
        MinHeight = 42,
        FontSize = 13,
        CornerRadius = new CornerRadius(10),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private readonly StackPanel _paperRow = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6
    };

    private readonly Border _previewHost = new()
    {
        Width = 128,
        Height = 160,
        CornerRadius = new CornerRadius(10),
        BorderBrush = ThemeService.Brush("Divider"),
        BorderThickness = new Thickness(1),
        HorizontalAlignment = HorizontalAlignment.Left
    };

    private readonly TextBlock _previewCaption = new()
    {
        FontSize = 11,
        Foreground = ThemeService.Brush("TextTertiary"),
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap
    };

    private readonly TextBlock _coverName = new()
    {
        Text = "不使用封面 · 首页缩略图",
        FontSize = 11.5,
        Foreground = ThemeService.Brush("TextTertiary"),
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Right
    };

    private readonly ScrollViewer _coverScroll;
    private Func<int>? _coverSelected;
    private string _tint = PaperTint.White;

    public FrameworkElement Root => _root;
    public TextBox NameBox => _nameBox;
    public ScrollViewer CoverScroll => _coverScroll;

    /// <summary>弹窗确认时真正落盘的文件夹路径（"" = 全部笔记）。</summary>
    public string Folder => (_folderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    /// <summary>弹窗确认时真正落盘的纸型。</summary>
    public string Paper => CurrentPaper();

    /// <summary>弹窗确认时真正落盘的纸底色。</summary>
    public string Tint => _tint;

    /// <summary>弹窗确认时真正落盘的封面 Id。</summary>
    public int CoverId => _coverSelected?.Invoke() ?? -1;

    public NewNoteDialogContent(string currentFolder)
    {
        // ---- 保存位置：把当前层放进下拉框，允许这次新建直接换文件夹 ----
        _folderCombo.Items.Add(new ComboBoxItem { Content = "全部笔记", Tag = "" });
        foreach (var folder in NoteLibrary.Current.Folders
                     .OrderBy(f => f, StringComparer.CurrentCulture))
        {
            _folderCombo.Items.Add(new ComboBoxItem
            {
                Content = folder.Replace("/", " / "),
                Tag = folder
            });
        }

        _folderCombo.SelectedItem = _folderCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => Equals(i.Tag, currentFolder))
            ?? _folderCombo.Items[0];

        // ---- 纸张颜色：白色 / 米黄色 ----
        var swatchWhite = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(3),
            Background = ThemeService.Brush("Paper"),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1)
        };
        var swatchCream = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(PaperColor(PaperTint.Cream)),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1)
        };

        var whiteOption = ColorOption("白色", swatchWhite, PaperTint.White);
        var creamOption = ColorOption("米黄色", swatchCream, PaperTint.Cream);
        var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        colorRow.Children.Add(whiteOption);
        colorRow.Children.Add(creamOption);

        whiteOption.Checked += (_, _) =>
        {
            _tint = PaperTint.White;
            RebuildPaperRow();
            UpdatePreview();
        };
        creamOption.Checked += (_, _) =>
        {
            _tint = PaperTint.Cream;
            RebuildPaperRow();
            UpdatePreview();
        };
        whiteOption.IsChecked = true;

        // ---- 封面选择器：放在下半部分，限高一屏看全 ----
        var built = CoverPicker.Build(-1, onPick: _ => UpdatePreview(), maxWidth: 420,
            embedded: true, hideAuto: true);
        _coverScroll = new ScrollViewer
        {
            Content = built.Grid,
            MaxHeight = CoverPicker.RowHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };
        _coverSelected = built.Selected;

        var left = new StackPanel { Spacing = 7 };
        left.Children.Add(_previewHost);
        left.Children.Add(_previewCaption);

        var right = new StackPanel { Spacing = 12 };
        right.Children.Add(Labeled("笔记名称", _nameBox));
        right.Children.Add(Labeled("保存到", _folderCombo));
        right.Children.Add(Labeled("纸张样式", _paperRow));
        right.Children.Add(Labeled("纸张颜色", colorRow));

        var top = new Grid { ColumnSpacing = 18 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        top.Children.Add(left);
        top.Children.Add(right);

        _root = new StackPanel { Width = 592, Spacing = 12 };
        _root.Children.Add(top);
        _root.Children.Add(new Border
        {
            Height = 1,
            Background = ThemeService.Brush("Divider")
        });
        var coverHead = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        coverHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        coverHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        coverHead.Children.Add(new TextBlock
        {
            Text = "选择封面",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(_coverName, 1);
        coverHead.Children.Add(_coverName);
        _root.Children.Add(coverHead);
        _root.Children.Add(_coverScroll);

        RebuildPaperRow();
        UpdatePreview();
    }

    private RadioButton ColorOption(string label, Border swatch, string tint)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        row.Children.Add(swatch);
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });

        return new RadioButton
        {
            Tag = tint,
            Content = row,
            Style = ThemeService.Find("ChoiceChipRadio") as Style,
            MinHeight = 42,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center
        };
    }

    private static StackPanel Labeled(string label, UIElement control)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextSecondary"),
            Margin = new Thickness(0, 0, 0, 1)
        });
        panel.Children.Add(control);
        return panel;
    }

    private string CurrentPaper() => _paperRow.Children
        .OfType<RadioButton>()
        .FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? PaperKind.Blank;

    private void RebuildPaperRow()
    {
        var current = CurrentPaper();
        _paperRow.Children.Clear();

        foreach (var (label, value) in new[]
                 {
                     ("空白", PaperKind.Blank),
                     ("横线", PaperKind.Lined),
                     ("网格", PaperKind.Grid)
                 })
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(PaperPreview(value, _tint, 22, 28));
            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            var radio = new RadioButton
            {
                Tag = value,
                Content = row,
                Style = ThemeService.Find("ChoiceChipRadio") as Style,
                MinHeight = 44,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsChecked = value == current,
            };
            radio.Checked += (_, _) => UpdatePreview();
            _paperRow.Children.Add(radio);
        }
    }

    private void UpdatePreview()
    {
        var id = CoverId;

        if (id >= 0 && CoverPhotos.IsPhoto(id))
        {
            _previewHost.Child = CoverPhotos.Sample(id, 128, 160, 10);
        }
        else if (id >= 0)
        {
            _previewHost.Child = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(CoverPicker.TintAt(id))
            };
        }
        else
        {
            _previewHost.Child = PaperPreview(CurrentPaper(), _tint, 128, 160);
        }

        var paperName = CurrentPaper() switch
        {
            PaperKind.Blank => "空白纸",
            PaperKind.Lined => "横线纸",
            _ => "网格纸"
        };
        var tintName = _tint == PaperTint.White ? "白纸" : "米黄纸";

        _previewCaption.Text = id < 0
            ? $"{paperName} · {tintName}"
            : CoverPhotos.IsPhoto(id) ? "封面 · " + CoverPhotos.NameOf(id) : "纯色封面";
        _coverName.Text = id < 0
            ? "不使用封面 · 首页缩略图"
            : CoverPhotos.IsPhoto(id) ? "已选：" + CoverPhotos.NameOf(id) : "已选：纯色封面";
    }

    private static Color PaperColor(string tint)
    {
        var (r, g, b) = PaperTint.LightScreenRgb(tint);
        return new Color { A = 255, R = r, G = g, B = b };
    }

    private static Border PaperPreview(string paper, string tint, double width, double height)
    {
        var preview = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(PaperColor(tint)),
            BorderBrush = ThemeService.Brush("Divider"),
            BorderThickness = new Thickness(1)
        };

        if (paper == PaperKind.Blank) return preview;

        var (lr, lg, lb) = paper == PaperKind.Lined
            ? PaperTint.ScreenRuledRgb(dark: false, tint)
            : PaperTint.ScreenGridRgb(dark: false, tint);
        var stroke = new SolidColorBrush(new Color { A = 150, R = lr, G = lg, B = lb });
        var lines = new Canvas { IsHitTestVisible = false };

        for (var i = 1; i <= 4; i++)
        {
            var y = i * height / 5;
            lines.Children.Add(new Line
            {
                X1 = 2, Y1 = y, X2 = width - 2, Y2 = y,
                Stroke = stroke, StrokeThickness = 1
            });

            if (paper == PaperKind.Grid)
            {
                var x = i * width / 5;
                lines.Children.Add(new Line
                {
                    X1 = x, Y1 = 2, X2 = x, Y2 = height - 2,
                    Stroke = stroke, StrokeThickness = 1
                });
            }
        }

        preview.Child = lines;
        return preview;
    }
}
