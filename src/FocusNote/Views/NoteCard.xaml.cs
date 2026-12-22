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
/// 首页的笔记卡（横条式：缩略图 + 标题 + 页数日期 + 更多）。
/// 刻意不做数据绑定：卡片数量有限、随时会被整体重建，直接由代码赋值最直观，
/// 也方便把「更多」菜单按回收站状态切换成不同项。
/// </summary>
public sealed partial class NoteCard : UserControl, IBatchCard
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

    /// <summary>
    /// 批量选择模式：点整张卡不再打开笔记，而是切换它的选中态。
    /// （0.9.16 起由首页的「选择」按钮开启）
    /// </summary>
    public bool BatchMode { get; private set; }

    /// <summary>这一张当前是否被勾上（只在 BatchMode 下有视觉意义）。</summary>
    public bool IsSelected { get; private set; }

    /// <summary>批量模式下点了卡片。首页接下来把 Id 记进选中集合。</summary>
    public event Action<NoteEntry>? SelectionToggled;

    public NoteCard()
    {
        InitializeComponent();
        RootCard.Tapped += OnTapped;
        MoreButton.Click += OnMore;

        // 点 ⋯ 时 Tapped 会冒泡到整张卡片，把笔记直接打开、菜单也被带关。
        // 在按钮上拦掉，点 ⋯ 就只弹菜单。
        MoreButton.Tapped += (_, e) => e.Handled = true;

        RootCard.PointerEntered += (_, _) => HoverVeil.Opacity = IsSelected ? 0 : 1;
        RootCard.PointerExited += (_, _) => HoverVeil.Opacity = 0;
    }

    public void Bind(NoteEntry entry)
    {
        Entry = entry;

        TitleText.Text = entry.Title;
        MetaText.Text = $"{(entry.IsPdf ? "PDF" : "笔记")} · {CardText.FriendlyDate(entry.UpdatedAt)}";
        ToolTipService.SetToolTip(RootCard, entry.Title);
        TypeDot.Fill = new SolidColorBrush(entry.IsPdf
            ? Color.FromArgb(255, 0xD7, 0x95, 0x59)
            : Color.FromArgb(255, 0x7A, 0x6A, 0xE4));
        CoverBack.Background = new SolidColorBrush(HomeTint.MatOf(entry.CoverId, entry.Id + "|" + entry.Title));

        // 无障碍 / 自动化都用得上：整张卡片对外就是「一本叫 xxx 的笔记」
        AutomationProperties.SetName(RootCard, entry.Title);

        // 封面共三种：自动（-1 → 按 Id 落到 0..23，取模成鲜艳纯色）、
        // 手选纯色（0..6）、六组真实照片（老段 100..123 + 新段 200..223）。
        ApplyCover(entry);
    }

    /// <summary>
    /// 46×46 的小方块：手选封面优先（纯色或照片兜底）；只有 CoverId = -1
    /// 才铺这本笔记的首页缩略图；缩略图还没生成时回落纯色块。
    ///
    /// <para>
    /// 用 Border.Background 而不是塞一个 Image：背景刷子由 Border 自己按
    /// CornerRadius 裁圆，不用另做 Clip 几何，和原来照片封面的画法一致。
    /// </para>
    /// </summary>
    private void ApplyCover(NoteEntry entry)
    {
        if (entry.CoverId >= 0)
        {
            if (CoverPhotos.IsPhoto(entry.CoverId))
            {
                Cover.Background = HomeTint.PhotoBrush(entry.CoverId, 180);
            }
            else
            {
                Cover.Background = new SolidColorBrush(CoverPicker.TintAt(entry.CoverId));
            }
            return;
        }

        if (entry.ThumbPath is { } path && File.Exists(path))
        {
            Cover.Background = new ImageBrush
            {
                ImageSource = new BitmapImage
                {
                    UriSource = new Uri(path),

                    // 59 DIP 宽的小封面按 3 倍屏解码就够，不吃内存
                    DecodePixelWidth = 180
                },
                Stretch = Stretch.Uniform
            };
            return;
        }

        Cover.Background = new SolidColorBrush(CoverPicker.TintAt(entry.CoverIndex));
    }

    /// <summary>后台补好首页缩略图后换掉这一张卡；任何手选封面的卡都不换。</summary>
    public void SetThumbnail(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (Entry?.ThumbPath != path) return;
        if (Entry.CoverId >= 0) return;

        ApplyCover(Entry);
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

    /// <summary>切换批量选择模式。</summary>
    public void SetBatchMode(bool on)
    {
        BatchMode = on;

        CheckBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        if (!on) SetSelected(false);
        else SetSelected(IsSelected);

        // 选择模式下「⋯」菜单容易误触（想勾选却弹了菜单），先藏起来
        MoreButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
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

        // 未选：半透明白底 + 细灰边（像一枚「待勾选的圆圈」，不是实心白点）；
        // 选中：主色实心 + 白勾。
        // 用 ThemeService 取刷子而不是硬编码：深色主题下主色是提亮版的紫，
        // 直接写死 #6256E8 会跟主题对不上
        CheckBadge.Background = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        CheckBadge.BorderBrush = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));
        CheckGlyph.Opacity = on ? 1 : 0;

        if (on) HoverVeil.Opacity = 0;

        AutomationProperties.SetName(RootCard,
            on ? $"{Entry?.Title}，已选中" : Entry?.Title ?? "");
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (Entry is null) return;

        // 菜单项和「紧凑列表」视图的行（NoteRow）共用一份，见 Views/NoteMenu.cs
        NoteMenu.Show(MoreButton, Entry, new NoteMenu.Actions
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
}
