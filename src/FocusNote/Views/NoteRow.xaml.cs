using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using FocusNote.Services;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 首页「紧凑列表」视图的一行。数据源和 NoteCard 完全一致，
/// 只是把大封面换成 38×54 的小纯色块、标题和元信息横排 ——
/// 卡片视图用来「逛」，列表视图用来「找」。
///
/// <para>
/// <b>0.9.49 起首页不再用它</b>：列表视图改成两列横条卡（NoteCard），
/// 和网格视图共用同一套文件夹层级，区别只在文件要不要封面大图。
/// 文件先留着 —— 单列密排以后可能还要用（比如「搜索结果全览」），
/// 删掉的话样式和事件绑定又得重写一遍。
/// </para>
///
/// 和 NoteCard 一样刻意不做数据绑定：行数有限、随时整体重建，
/// 代码直接赋值最直观，也方便按回收站状态换菜单项。
/// </summary>
public sealed partial class NoteRow : UserControl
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

    /// <summary>批量选择模式（0.9.16）：点整行 = 切换选中，不再打开笔记。</summary>
    public bool BatchMode { get; private set; }

    public bool IsSelected { get; private set; }

    public event Action<NoteEntry>? SelectionToggled;

    public NoteRow()
    {
        InitializeComponent();

        RowRoot.Tapped += OnTapped;

        // 行不像 Button，没有 hover 态，自己上；不然一整列行悬停毫无反馈，
        // 鼠标不知道点在哪一行。选中态优先，悬停不能把选中底色盖掉。
        RowRoot.PointerEntered += (_, _) => { if (!IsSelected) RowRoot.Background = ThemeService.Brush("HoverBg"); };
        RowRoot.PointerExited += (_, _) => { if (!IsSelected) RowRoot.Background = null; };

        MoreButton.Click += OnMore;

        // 点 ⋯ 只想弹菜单：Tapped 会冒泡到整行，把笔记直接打开、菜单也被带关
        MoreButton.Tapped += (_, e) => e.Handled = true;
    }

    public void Bind(NoteEntry entry)
    {
        Entry = entry;

        TitleText.Text = entry.Title;
        DateText.Text = entry.UpdatedText;
        MetaText.Text = $"{entry.KindText} · {entry.PageCount} 页";
        ToolTipService.SetToolTip(RowRoot, entry.Title);

        // 无障碍 / 自动化：整行对外就是「一本叫 xxx 的笔记」
        AutomationProperties.SetName(RowRoot, entry.Title);

        // 卡片视图和列表视图共用同一份封面数据，照片封面在两个视图里都要认得出来
        ApplyCover(entry.CoverIndex);
    }

    private void ApplyCover(int index)
    {
        if (CoverPhotos.IsPhoto(index))
        {
            // 小图只有 38×54，按 114 宽解码足够 200% 缩放，不浪费内存
            Cover.Background = CoverPhotos.PhotoBrush(index, 114);
        }
        else
        {
            Cover.Background = new SolidColorBrush(CoverPicker.TintAt(index));
        }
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

    /// <summary>切换批量选择模式：勾选点现身、「⋯」收起（避免想勾选却弹了菜单）。</summary>
    public void SetBatchMode(bool on)
    {
        BatchMode = on;
        CheckBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

        if (!on) SetSelected(false);
        else SetSelected(IsSelected);
    }

    /// <summary>选中外观：浅主色底 + 主色描边 + 勾选点实心；未选则全部还原。</summary>
    public void SetSelected(bool on)
    {
        IsSelected = on;

        if (on)
        {
            RowRoot.Background = ThemeService.Brush("AccentFaint");
            RowRoot.BorderBrush = ThemeService.Brush("Accent");
            RowRoot.BorderThickness = new Thickness(1.5);
        }
        else
        {
            RowRoot.Background = null;
            RowRoot.BorderBrush = null;
            RowRoot.BorderThickness = new Thickness(1);
        }

        if (!BatchMode) return;

        CheckBadge.Background = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        CheckBadge.BorderBrush = on
            ? ThemeService.Brush("Accent")
            : new SolidColorBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));
        CheckGlyph.Opacity = on ? 1 : 0;

        AutomationProperties.SetName(RowRoot,
            on ? $"{Entry?.Title}，已选中" : Entry?.Title ?? "");
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (Entry is null) return;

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
