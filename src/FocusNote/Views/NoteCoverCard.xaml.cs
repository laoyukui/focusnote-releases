using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using FocusNote.Services;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 「纸间」首页的封面大卡（网格视图）。
///
/// <para>
/// 画框高度固定 244，宽度跟随 CardGridPanel 的等宽列；内部纸页始终是
/// 179 × 224 的 4:5 展示框，图片用 <see cref="Stretch.Uniform"/> 完整放入，
/// 所以讲义、目录、试卷不会被裁掉半页。封面外的色纸由 <see cref="HomeTint"/> 计算。
/// </para>
/// </summary>
public sealed partial class NoteCoverCard : UserControl, IBatchCard
{
    public NoteEntry? Entry { get; private set; }

    public event Action<NoteEntry>? Open;
    public event Action<NoteEntry>? Rename;
    public event Action<NoteEntry>? Tag;
    public event Action<NoteEntry>? ChangeCover;
    public event Action<NoteEntry>? Move;
    public event Action<NoteEntry>? Duplicate;
    public event Action<NoteEntry>? History;
    public event Action<NoteEntry>? Trash;
    public event Action<NoteEntry>? Restore;
    public event Action<NoteEntry>? Delete;

    public bool BatchMode { get; private set; }
    public bool IsSelected { get; private set; }
    public event Action<NoteEntry>? SelectionToggled;

    public NoteCoverCard()
    {
        InitializeComponent();

        RootCard.Tapped += OnTapped;
        TitleButton.Tapped += OnTitleTapped;
        MoreButton.Tapped += (_, e) => e.Handled = true;
        MoreButton.Click += (_, _) => ShowNoteMenu(MoreButton);

        RootCard.PointerEntered += (_, _) =>
        {
            if (BatchMode) return;
            MoreButton.Opacity = 1;
            Frame.Translation = new Vector3(0, -4, 0);
            TitleText.Foreground = ThemeService.Brush("HomeCardHoverTitle");
        };
        RootCard.PointerExited += (_, _) =>
        {
            MoreButton.Opacity = 0;
            Frame.Translation = Vector3.Zero;
            TitleText.Foreground = ThemeService.Brush("HomeCardTitle");
        };
    }

    public void Bind(NoteEntry entry)
    {
        Entry = entry;

        TitleText.Text = entry.Title;
        MetaText.Text = $"{(entry.IsPdf ? "PDF" : "笔记")} · {CardText.FriendlyDate(entry.UpdatedAt)}";
        ToolTipService.SetToolTip(RootCard, entry.Title);

        AutomationProperties.SetName(RootCard, entry.Title);
        AutomationProperties.SetName(TitleButton, entry.Title + " 的操作菜单");
        AutomationProperties.SetName(MoreButton, entry.Title + " 的更多操作");

        TypeDot.Fill = new SolidColorBrush(entry.IsPdf
            ? Color.FromArgb(255, 0xD7, 0x95, 0x59)
            : Color.FromArgb(255, 0x7A, 0x6A, 0xE4));
        Frame.Background = new SolidColorBrush(HomeTint.MatOf(entry.CoverId, entry.Id + "|" + entry.Title));
        PageFrame.Background = new SolidColorBrush(HomeTint.DocMat(entry.Id + "|" + entry.Title, ThemeService.IsDark));

        ApplyThumbnailOrCover(entry);
    }

    /// <summary>手选封面（照片 / 纯色）优先；-1 才显示文件首页缩略图，未生成时先铺纯色。</summary>
    private void ApplyThumbnailOrCover(NoteEntry entry)
    {
        if (entry.CoverId >= 0)
        {
            if (CoverPhotos.IsPhoto(entry.CoverId))
            {
                PageFrame.Background = HomeTint.PhotoBrush(entry.CoverId, 358);
            }
            else
            {
                PageFrame.Background = new SolidColorBrush(CoverPicker.TintAt(entry.CoverId));
            }
            return;
        }

        if (entry.ThumbPath is { } path && File.Exists(path))
        {
            ApplyThumbnail(path);
            return;
        }

        PageFrame.Background = new SolidColorBrush(CoverPicker.TintAt(entry.CoverIndex));
    }

    private void ApplyThumbnail(string path)
    {
        var image = new BitmapImage
        {
            UriSource = new Uri(path),
            DecodePixelWidth = 358
        };
        PageFrame.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.Uniform };
    }

    /// <summary>后台补好首页缩略图后只换这张卡的纸页；手选封面的卡不换。</summary>
    public void SetThumbnail(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (Entry?.ThumbPath != path) return;
        if (Entry.CoverId >= 0) return;
        ApplyThumbnail(path);
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Entry is null) return;
        e.Handled = true;

        if (BatchMode)
        {
            SelectionToggled?.Invoke(Entry);
            return;
        }

        Open?.Invoke(Entry);
    }

    private void ShowNoteMenu(FrameworkElement anchor)
    {
        if (Entry is null) return;
        NoteMenu.Show(anchor, Entry, new NoteMenu.Actions
        {
            Rename = n => Rename?.Invoke(n),
            Tag = n => Tag?.Invoke(n),
            ChangeCover = n => ChangeCover?.Invoke(n),
            Move = n => Move?.Invoke(n),
            Duplicate = n => Duplicate?.Invoke(n),
            History = n => History?.Invoke(n),
            Trash = n => Trash?.Invoke(n),
            Restore = n => Restore?.Invoke(n),
            Delete = n => Delete?.Invoke(n)
        });
    }

    public void SetBatchMode(bool on)
    {
        BatchMode = on;

        CheckBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        MoreButton.Opacity = 0;

        if (on)
        {
            Frame.Translation = Vector3.Zero;
            TitleText.Foreground = ThemeService.Brush("HomeCardTitle");
        }

        if (!on) SetSelected(false);
        else SetSelected(IsSelected);
    }

    public void SetSelected(bool on)
    {
        IsSelected = on;

        SelectRing.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        if (!BatchMode)
        {
            CheckBadge.Visibility = Visibility.Collapsed;
            return;
        }

        CheckBadge.Visibility = Visibility.Visible;
        CheckBadge.Background = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
        CheckBadge.BorderBrush = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        CheckGlyph.Opacity = on ? 1 : 0;

        AutomationProperties.SetName(RootCard,
            on ? $"{Entry?.Title}，已选中" : Entry?.Title ?? "");
    }

    private void OnTitleTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Entry is null) return;
        e.Handled = true;

        if (BatchMode)
        {
            SelectionToggled?.Invoke(Entry);
            return;
        }

        ShowNoteMenu(TitleButton);
    }
}
