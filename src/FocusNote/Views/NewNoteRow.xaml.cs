using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FocusNote.Views;

/// <summary>列表视图顶部的「新建」虚线行。</summary>
public sealed partial class NewNoteRow : UserControl
{
    public event Action? NewNote;

    public NewNoteRow()
    {
        InitializeComponent();

        RootCard.PointerEntered += (_, _) =>
            DashedFrame.Background = ThemeService.Brush("AccentSoft");
        RootCard.PointerExited += (_, _) =>
            DashedFrame.Background = ThemeService.Brush("AccentFaint");

        RootCard.Tapped += (_, e) =>
        {
            e.Handled = true;
            NewNote?.Invoke();
        };

        AutomationProperties.SetName(RootCard, "新建笔记或导入 PDF");
        ToolTipService.SetToolTip(RootCard, "新建笔记或导入 PDF");
    }
}
