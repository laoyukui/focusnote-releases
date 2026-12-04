using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using FocusNote.Services;

namespace FocusNote.Views;

/// <summary>
/// 首页大卡版本的文件夹卡。点整张卡进入这一层，点文件名弹出「新建子文件夹 / 重命名 / 删除」。
/// 逻辑和 FolderCard（横条版）一样，只是排版改成和文件卡同高同宽。
/// </summary>
public sealed partial class FolderCoverCard : UserControl
{
    public string Path { get; private set; } = "";

    public event Action<string>? Open;
    public event Action<string>? NewChild;
    public event Action<string>? Rename;
    public event Action<string>? Delete;

    private static MenuFlyout? _openMenu;

    public FolderCoverCard()
    {
        InitializeComponent();

        RootCard.Tapped += OnTapped;

        // 文件名弹菜单：Tapped 会冒泡到整张卡，把文件夹直接打开、菜单也被带关，
        // 这里必须 Handled（和 NoteCoverCard 的标题按钮同一条规矩）。
        TitleButton.Tapped += OnTitleTapped;
    }

    public void Bind(string path, string name, int noteCount, DateTime? latest, IReadOnlyList<int> covers)
    {
        Path = path;

        TitleText.Text = name;
        MetaText.Text = CardText.FolderMeta(noteCount, latest);
        ToolTipService.SetToolTip(RootCard, noteCount == 0 ? name : $"{name}（{noteCount} 个笔记）");
        AutomationProperties.SetName(RootCard, $"文件夹 {name}");
        AutomationProperties.SetHelpText(RootCard, "点开查看子文件夹和笔记");

        // 「未分类」是虚拟文件夹，没有子文件夹 / 改名 / 删除可谈 —— 收起箭头，不弹菜单
        var canManage = path.Length > 0;
        TitleChevron.Visibility = canManage ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(TitleButton, canManage ? name + " 的操作菜单" : name);
        ToolTipService.SetToolTip(TitleButton, canManage ? "点击展开文件夹操作菜单" : null);

        var cells = new[] { Thumb0, Thumb1, Thumb2, Thumb3 };
        for (var i = 0; i < cells.Length; i++)
        {
            if (i < covers.Count)
            {
                var id = covers[i];
                cells[i].Background = CoverPhotos.IsPhoto(id)
                    ? CoverPhotos.PhotoBrush(id, 120)
                    : new SolidColorBrush(CoverPicker.TintAt(id));
            }
            else
            {
                cells[i].Background = null;
            }
        }

        EmptyIcon.Visibility = covers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Path.Length == 0) return;
        e.Handled = true;
        Open?.Invoke(Path);
    }

    /// <summary>点文件名：普通文件夹弹操作菜单；未分类等同整卡（进入未分类）。</summary>
    private void OnTitleTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;

        if (Path.Length == 0)
        {
            Open?.Invoke(Path);
            return;
        }

        var flyout = new MenuFlyout();

        var add = new MenuFlyoutItem { Text = "新建子文件夹", MinHeight = 44, Padding = new Thickness(12, 0, 24, 0) };
        add.Click += (_, _) => NewChild?.Invoke(Path);
        flyout.Items.Add(add);

        var rename = new MenuFlyoutItem { Text = "重命名", MinHeight = 44, Padding = new Thickness(12, 0, 24, 0) };
        rename.Click += (_, _) => Rename?.Invoke(Path);
        flyout.Items.Add(rename);

        var remove = new MenuFlyoutItem
        {
            Text = "删除文件夹",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0),
            Foreground = ThemeService.Brush("DangerText")
        };
        remove.Click += (_, _) => Delete?.Invoke(Path);
        flyout.Items.Add(remove);

        // MenuFlyout 挂在局部变量上会被 GC 静默回收（弹不出来且无报错），必须留强引用
        _openMenu = flyout;
        flyout.ShowAt(TitleButton);
    }
}
