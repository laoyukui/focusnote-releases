using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FocusNote.Views;

/// <summary>
/// 卡片区第一格的「新建」虚线卡。它不是一个文件，所以刻意不继承 NoteCard：
/// 没有 Entry、没有更多菜单，只有一个动作 —— 点开二选一。
/// </summary>
public sealed partial class NewNoteCard : UserControl
{
    public event Action? CreateNote;
    public event Action? ImportPdf;

    public NewNoteCard()
    {
        InitializeComponent();

        RootCard.Tapped += OnTapped;
        RootCard.PointerEntered += (_, _) => SetHot(true);
        RootCard.PointerExited += (_, _) => SetHot(false);
    }

    private void SetHot(bool hot)
    {
        // 悬停时虚线转主色并加粗一点：卡片区里没有别的东西可点，反馈给足一点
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

        // MenuFlyout 挂在局部变量上会被 GC 静默回收（弹不出来且无报错），必须留强引用。
        _openFlyout = flyout;
        flyout.ShowAt(this);
    }

    /// <summary>当前弹出的菜单。静态强引用防 GC，同一时刻最多一个。</summary>
    private static MenuFlyout? _openFlyout;
}
