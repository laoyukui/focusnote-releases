using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using FocusNote.Services;

namespace FocusNote.Views;

/// <summary>
/// 首页「继续上次」深色主卡。只做展示和打开事件，具体打开哪一本由 MainWindow.Home 决定
/// （优先「最后打开的笔记」，没有记录时退回最近编辑的笔记）。
/// </summary>
public sealed partial class HomeResumeCard : UserControl
{
    public NoteEntry? Entry { get; private set; }
    public event Action<NoteEntry>? Open;

    public HomeResumeCard()
    {
        InitializeComponent();
        RootCard.Tapped += OnTapped;
    }

    public void Bind(NoteEntry entry)
    {
        Entry = entry;
        TitleText.Text = entry.Title;
        MetaText.Text = Services.L10n.IsEnglish
            ? "Last edited · " + CardText.FriendlyDate(entry.UpdatedAt)
            : "上次编辑 · " + CardText.FriendlyDate(entry.UpdatedAt);
        ToolTipService.SetToolTip(RootCard, Services.L10n.T("继续编辑：") + entry.Title);
        AutomationProperties.SetName(RootCard, Services.L10n.T("继续上次：") + entry.Title);
        AutomationProperties.SetName(ContinueButton, Services.L10n.T("继续书写 ") + entry.Title);

        if (entry.CoverId >= 0 && CoverPhotos.IsPhoto(entry.CoverId))
        {
            CoverFrame.Background = HomeTint.PhotoBrush(entry.CoverId, 360);
        }
        else if (entry.CoverId >= 0)
        {
            CoverFrame.Background = new SolidColorBrush(CoverPicker.TintAt(entry.CoverId));
        }
        else if (entry.ThumbPath is { } path && File.Exists(path))
        {
            var image = new BitmapImage { UriSource = new Uri(path), DecodePixelWidth = 360 };
            CoverFrame.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.Uniform };
        }
        else
        {
            CoverFrame.Background = new SolidColorBrush(CoverPicker.TintAt(entry.CoverIndex));
        }
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Entry is null) return;
        e.Handled = true;
        Open?.Invoke(Entry);
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (Entry is null) return;
        Open?.Invoke(Entry);
    }
}
