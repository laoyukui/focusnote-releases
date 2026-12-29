using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using FocusNote.Services;

namespace FocusNote.Views;

/// <summary>
/// 首页的文件夹卡。点整张卡 = 进入这个文件夹（右侧换成它的子文件夹和里面的笔记），
/// 「⋯」里是新建子文件夹 / 重命名 / 删除。
///
/// <para>
/// 和 NoteCard 一样不做数据绑定：文件夹数量少、改一次就整体重建，
/// 代码直接赋值比写模板省事，也方便把「里面有哪几本笔记」拼成缩略图。
/// </para>
/// </summary>
public sealed partial class FolderCard : UserControl
{
    /// <summary>这个卡片对应的文件夹路径（顶层就是名字，如 <c>2026秋季</c>）。</summary>
    public string Path { get; private set; } = "";

    public event Action<string>? Open;
    public event Action<string>? NewChild;
    public event Action<string>? Rename;
    public event Action<string>? Delete;
    public event Action<string>? MoveUp;
    public event Action<string>? MoveDown;

    private static MenuFlyout? _openMenu;
    private bool _canMoveUp = true;
    private bool _canMoveDown = true;

    public FolderCard()
    {
        InitializeComponent();

        RootCard.Tapped += OnTapped;
        MoreButton.Click += OnMore;

        // 点 ⋯ 只想弹菜单：Tapped 会冒泡到整张卡，把文件夹直接打开
        MoreButton.Tapped += (_, e) => e.Handled = true;

        RootCard.PointerEntered += (_, _) => HoverVeil.Opacity = 1;
        RootCard.PointerExited += (_, _) => HoverVeil.Opacity = 0;
    }

    /// <summary>
    /// 绑定一个文件夹。<paramref name="covers"/> 是里面最近更新的最多四本笔记的封面下标，
    /// 按顺序铺进 2×2 的四格；不足四格剩下的留空，一条都没有就显示文件夹图标。
    /// </summary>
    public void Bind(string path, string name, int noteCount, DateTime? latest, IReadOnlyList<NoteEntry> samples,
                     bool canMoveUp = true, bool canMoveDown = true)
    {
        Path = path;
        _canMoveUp = canMoveUp;
        _canMoveDown = canMoveDown;

        TitleText.Text = name;
        MetaText.Text = CardText.FolderMeta(noteCount, latest);
        ToolTipService.SetToolTip(RootCard, noteCount == 0 ? name : $"{name}（{noteCount} 个笔记）");
        AutomationProperties.SetName(RootCard, $"文件夹 {name}");
        AutomationProperties.SetHelpText(RootCard, "点开查看子文件夹和笔记");

        var cells = new[] { Thumb0, Thumb1, Thumb2, Thumb3 };

        for (var i = 0; i < cells.Length; i++)
        {
            if (i < samples.Count)
            {
                // 每格只有 22×30，按 72 宽解码够 200% 缩放；真实封面 / 缩略图优先
                cells[i].Background = HomeTint.TileBrush(samples[i], 72);
                cells[i].Visibility = Visibility.Visible;
            }
            else
            {
                cells[i].Background = null;
                cells[i].Visibility = Visibility.Collapsed;
            }
        }

        EmptyIcon.Visibility = samples.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Path.Length == 0) return;
        e.Handled = true;
        Open?.Invoke(Path);
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (Path.Length == 0) return;

        var flyout = new MenuFlyout();

        var up = new MenuFlyoutItem
        {
            Text = "上移", MinHeight = 44, Padding = new Thickness(12, 0, 24, 0), IsEnabled = _canMoveUp
        };
        up.Click += (_, _) => MoveUp?.Invoke(Path);
        flyout.Items.Add(up);

        var down = new MenuFlyoutItem
        {
            Text = "下移", MinHeight = 44, Padding = new Thickness(12, 0, 24, 0), IsEnabled = _canMoveDown
        };
        down.Click += (_, _) => MoveDown?.Invoke(Path);
        flyout.Items.Add(down);

        flyout.Items.Add(new MenuFlyoutSeparator());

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
        FocusNote.Services.L10n.Localize(flyout);
        flyout.ShowAt(MoreButton);
    }
}
