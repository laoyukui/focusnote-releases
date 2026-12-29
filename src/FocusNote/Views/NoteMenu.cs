using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FocusNote.Views;

/// <summary>
/// 「⋯」菜单：卡片（NoteCard）和列表行（NoteRow）共用。
/// 两处显示的菜单项必须一模一样 —— 回收站里换成「恢复 / 彻底删除」，
/// 手写笔记才有「更换封面…」（PDF 的封面就是它的首页）。
///
/// 0.7.0 抽出来之前是各写一份的，改一处忘另一处就会两边不一致。
/// </summary>
internal static class NoteMenu
{
    /// <summary>菜单项要回调的动作。没接的就是不显示，不需要额外判断。</summary>
    internal sealed class Actions
    {
        public Action<NoteEntry>? Rename { get; init; }
        public Action<NoteEntry>? Tag { get; init; }
        public Action<NoteEntry>? ChangeCover { get; init; }
        public Action<NoteEntry>? Move { get; init; }
        public Action<NoteEntry>? Duplicate { get; init; }
        public Action<NoteEntry>? History { get; init; }
        public Action<NoteEntry>? Trash { get; init; }
        public Action<NoteEntry>? Restore { get; init; }
        public Action<NoteEntry>? Delete { get; init; }
    }

    public static void Show(FrameworkElement anchor, NoteEntry entry, Actions actions)
    {
        var flyout = new MenuFlyout();

        if (entry.Trashed)
        {
            Add(flyout, "恢复", () => actions.Restore?.Invoke(entry));
            Add(flyout, "彻底删除", () => actions.Delete?.Invoke(entry), danger: true);
        }
        else
        {
            Add(flyout, "重命名", () => actions.Rename?.Invoke(entry));
            Add(flyout, "标签…", () => actions.Tag?.Invoke(entry));

            // 现在所有卡片都是纯色块封面，手写笔记和 PDF 都能选色块
            Add(flyout, "更换封面…", () => actions.ChangeCover?.Invoke(entry));

            Add(flyout, "移动到文件夹…", () => actions.Move?.Invoke(entry));
            Add(flyout, "复制一份", () => actions.Duplicate?.Invoke(entry));
            Add(flyout, "历史版本…", () => actions.History?.Invoke(entry));
            Add(flyout, "移到回收站", () => actions.Trash?.Invoke(entry), danger: true);
        }

        // MenuFlyout 只挂在局部变量上会被 GC 静默回收（弹不出来且无任何报错），
        // 必须留一个强引用 —— 文件夹树菜单踩过同一个坑。
        _open = flyout;
        FocusNote.Services.L10n.Localize(flyout);
        flyout.ShowAt(anchor);
    }

    /// <summary>当前打开的菜单。静态强引用防 GC，同一时刻最多弹一个。</summary>
    private static MenuFlyout? _open;

    private static void Add(MenuFlyout flyout, string text, Action action, bool danger = false)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0)
        };

        if (danger) item.Foreground = ThemeService.Brush("DangerText");

        item.Click += (_, _) => action();
        flyout.Items.Add(item);
    }
}
