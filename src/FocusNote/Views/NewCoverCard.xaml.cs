using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FocusNote.Views;

/// <summary>
/// A4 尺寸的「新建」虚线卡。和 NewNoteCard（横条版）是同一件事的两种排法：
/// 网格视图最后一层是大封面卡，这里也得跟着给 168×206，否则一排卡片高低不齐。
/// </summary>
public sealed partial class NewCoverCard : UserControl
{
    public event Action? CreateNote;
    public event Action? ImportPdf;

    public NewCoverCard()
    {
        InitializeComponent();

        RootCard.Tapped += OnTapped;
        RootCard.PointerEntered += (_, _) => SetHot(true);
        RootCard.PointerExited += (_, _) => SetHot(false);
    }

    private void SetHot(bool hot)
    {
        // 悬停时虚线转主色并加粗一点：这一格和旁边的真卡片比太安静，反馈给足
        DashRect.Stroke = Services.ThemeService.Brush(hot ? "Accent" : "DashedEdge");
        DashRect.StrokeThickness = hot ? 1.7 : 1.4;
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;

        var flyout = new MenuFlyout();
        var iconFont = Services.ThemeService.Find("IconFont") as FontFamily;

        var create = new MenuFlyoutItem { Text = "新建笔记…", MinHeight = 44, Padding = new Thickness(12, 0, 24, 0) };
        create.Icon = new FontIcon { Glyph = "\uF56F", FontFamily = iconFont };
        create.Click += (_, _) => CreateNote?.Invoke();

        var import = new MenuFlyoutItem { Text = "导入 PDF 批注", MinHeight = 44, Padding = new Thickness(12, 0, 24, 0) };
        import.Icon = new FontIcon { Glyph = "\uF3AD", FontFamily = iconFont };
        import.Click += (_, _) => ImportPdf?.Invoke();

        flyout.Items.Add(create);
        flyout.Items.Add(import);

        // MenuFlyout 挂在局部变量上会被 GC 静默回收（弹不出来且无报错），必须留强引用
        _openFlyout = flyout;
        flyout.ShowAt(this);
    }

    /// <summary>当前弹出的菜单。静态强引用防 GC，同一时刻最多一个。</summary>
    private static MenuFlyout? _openFlyout;
}
