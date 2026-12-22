using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FocusNote.Views;

/// <summary>卡片区第一格的「新建」虚线卡。</summary>
public sealed partial class NewNoteCard : UserControl
{
    private const double CoverRatio = 1.25;

    public event Action? NewNote;

    public NewNoteCard()
    {
        InitializeComponent();

        RootCard.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0)
                CoverRow.Height = new GridLength(Math.Round(e.NewSize.Width * CoverRatio));
        };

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
