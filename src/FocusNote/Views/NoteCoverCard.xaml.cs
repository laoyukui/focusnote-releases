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
/// 首页的 A4 封面卡（网格视图最后一层显示文件时用）。
///
/// <para>
/// 和 NoteCard（横条卡）刻意分成两个控件，而不是一个控件两套布局：
/// 两者的信息密度差得太多 —— 大卡靠封面认笔记、横条靠标题认文件，
/// 硬塞进一个 UserControl 会让 XAML 和状态同步都变得难读。
/// 公共的那点东西（Entry / 批量选择）已经收进 <see cref="IBatchCard"/>。
/// </para>
/// </summary>
public sealed partial class NoteCoverCard : UserControl, IBatchCard
{
    public NoteEntry? Entry { get; private set; }

    public event Action<NoteEntry>? Open;
    public event Action<NoteEntry>? Rename;
    public event Action<NoteEntry>? ChangeCover;
    public event Action<NoteEntry>? Move;
    public event Action<NoteEntry>? Duplicate;
    public event Action<NoteEntry>? Trash;
    public event Action<NoteEntry>? Restore;
    public event Action<NoteEntry>? Delete;

    /// <summary>批量选择模式：点整张卡不再打开笔记，而是切换它的选中态。</summary>
    public bool BatchMode { get; private set; }

    public bool IsSelected { get; private set; }

    public event Action<NoteEntry>? SelectionToggled;

    public NoteCoverCard()
    {
        InitializeComponent();
        RootCard.Tapped += OnTapped;

        // 操作菜单改挂到文件名上：点标题弹菜单、点封面开笔记。
        // 两种都是 ButtonBase 以外的元素，但 Tapped 一样会冒泡到 RootCard，
        // 这里必须 Handled，否则菜单刚弹出、笔记就被整卡 Tapped 打开了。
        TitleButton.Tapped += OnTitleTapped;
    }

    public void Bind(NoteEntry entry)
    {
        Entry = entry;

        TitleText.Text = entry.Title;
        DateText.Text = entry.UpdatedAt.ToString("yyyy-MM-dd");
        ToolTipService.SetToolTip(RootCard, entry.Title);

        AutomationProperties.SetName(RootCard, entry.Title);
        AutomationProperties.SetName(TitleButton, entry.Title + " 的操作菜单");

        ThumbImage.Source = null;
        ThumbImage.Visibility = Visibility.Collapsed;

        // 0.9.91：手选的照片封面优先；没选照片就显示文件首页缩略图
        //（PDF 第一页 / 手写笔记第一页），缩略图还没生成时先铺纯色占位。
        ApplyThumbnailOrCover(entry);
    }

    /// <summary>
    /// 照片封面优先、首页缩略图兜底（0.9.91 反过来了）。
    ///
    /// <para>
    /// 以前是「缩略图优先」：手选的照片只在缩略图还没生成时露一下，等于白选。
    /// 现在的规矩：<b>选了背景图片就显示图片</b>，没选（含手选纯色、自动配色）
    /// 就显示这本笔记的首页缩略图；只有缩略图还没生成时才回落纯色块。
    /// </para>
    /// </summary>
    private void ApplyThumbnailOrCover(NoteEntry entry)
    {
        if (entry.CoverId >= 0 && CoverPhotos.IsPhoto(entry.CoverId))
        {
            ApplyPhoto(entry.CoverId);
            return;
        }

        if (entry.ThumbPath is { } path && File.Exists(path))
        {
            ApplyThumbnail(path);
            return;
        }

        // 缩略图还没生成：先按封面配色铺一块纯色，补好之后 SetThumbnail 会换掉
        ThumbImage.Visibility = Visibility.Collapsed;
        ApplySolidColor(entry.CoverId >= 0 ? entry.CoverId : entry.CoverIndex);
    }

    /// <summary>后台补好首页缩略图后只换这一张卡，不重建整个卡片区。</summary>
    public void SetThumbnail(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (Entry?.ThumbPath != path) return;

        // 选了照片封面的卡不吃缩略图，否则用户选的图又被顶回去
        if (Entry.CoverId >= 0 && CoverPhotos.IsPhoto(Entry.CoverId)) return;

        ApplyThumbnail(path);
    }

    private void ApplyThumbnail(string path)
    {
        var image = new BitmapImage();
        image.UriSource = new Uri(path);
        ThumbImage.Source = image;
        ThumbImage.Visibility = Visibility.Visible;

        // 缩略图铺满整块圆角卡片后，底下不再垫封面层：
        // PDF 页面比例未必是精确 A4，留白会从边缘透出手选封面的色块 / 照片，
        // 变成缩略图上下一条突兀的背景边。清掉封面层，露出的就只是卡片底色。
        CoverPhoto.Visibility = Visibility.Collapsed;
        CoverPhoto.Background = null;
        CoverTint.Background = null;
    }

    /// <summary>真实照片封面：铺满缩略图块（照片优先，会盖掉缩略图那一层）。</summary>
    private void ApplyPhoto(int id)
    {
        ThumbImage.Source = null;
        ThumbImage.Visibility = Visibility.Collapsed;

        CoverTint.Background = new SolidColorBrush(CoverPhotos.TintOf(id));
        CoverPhoto.Background = CoverPhotos.PhotoBrush(id, 336);
        CoverPhoto.Visibility = Visibility.Visible;
    }

    /// <summary>纯色块占位：按索引取鲜艳色（单一数据源见 CoverPicker.SolidTints）。</summary>
    private void ApplySolidColor(int index)
    {
        CoverPhoto.Visibility = Visibility.Collapsed;
        CoverPhoto.Background = null;
        CoverTint.Background = new SolidColorBrush(CoverPicker.TintAt(index));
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

    /// <summary>切换批量选择模式：勾选点显示在封面左上角，下拉箭头收起来避免误以为能弹菜单。</summary>
    public void SetBatchMode(bool on)
    {
        BatchMode = on;

        CheckBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        TitleChevron.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

        if (!on) SetSelected(false);
        else SetSelected(IsSelected);
    }

    /// <summary>设置选中外观：整卡主色描边 + 勾选点亮成实心主色。</summary>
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

        // 用 ThemeService 取刷子而不是硬编码：深色主题下主色是提亮版的紫
        CheckBadge.Background = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        CheckBadge.BorderBrush = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));
        CheckGlyph.Opacity = on ? 1 : 0;

        AutomationProperties.SetName(RootCard,
            on ? $"{Entry?.Title}，已选中" : Entry?.Title ?? "");
    }

    /// <summary>点文件名：普通模式弹操作菜单；批量模式下等同点整卡（切换选中）。</summary>
    private void OnTitleTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Entry is null) return;
        e.Handled = true;

        if (BatchMode)
        {
            SelectionToggled?.Invoke(Entry);
            return;
        }

        NoteMenu.Show(TitleButton, Entry, new NoteMenu.Actions
        {
            Rename = n => Rename?.Invoke(n),
            ChangeCover = n => ChangeCover?.Invoke(n),
            Move = n => Move?.Invoke(n),
            Duplicate = n => Duplicate?.Invoke(n),
            Trash = n => Trash?.Invoke(n),
            Restore = n => Restore?.Invoke(n),
            Delete = n => Delete?.Invoke(n)
        });
    }
}
