using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using FocusNote.Services;

namespace FocusNote.Views;

/// <summary>
/// 「纸间」首页的文件夹大卡：244 固定画框 + 179 × 224 的 2×2 封面拼贴。
/// 和 NoteCoverCard 共用同一套宽度、高度与标题基线，混排时不会跳行。
/// </summary>
public sealed partial class FolderCoverCard : UserControl
{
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

    public FolderCoverCard()
    {
        InitializeComponent();

        RootCard.Tapped += OnTapped;
        TitleButton.Tapped += OnTitleTapped;

        RootCard.PointerEntered += (_, _) =>
        {
            Frame.Translation = new Vector3(0, -4, 0);
            TitleText.Foreground = ThemeService.Brush("HomeCardHoverTitle");
        };
        RootCard.PointerExited += (_, _) =>
        {
            Frame.Translation = Vector3.Zero;
            TitleText.Foreground = ThemeService.Brush("HomeCardTitle");
        };
    }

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

        var canManage = path.Length > 0;
        TitleChevron.Visibility = canManage ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(TitleButton, canManage ? name + " 的操作菜单" : name);
        ToolTipService.SetToolTip(TitleButton, canManage ? "点击展开文件夹操作菜单" : null);

        var tintSource = samples.FirstOrDefault(n => n.CoverId >= 0)?.CoverId ?? -1;
        Frame.Background = new SolidColorBrush(HomeTint.MatOf(tintSource, path + "|" + name));

        var cells = new[] { Thumb0, Thumb1, Thumb2, Thumb3 };
        for (var i = 0; i < cells.Length; i++)
        {
            if (i < samples.Count)
            {
                cells[i].Background = HomeTint.TileBrush(samples[i], 180);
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

    private void OnTitleTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;

        if (Path.Length == 0)
        {
            Open?.Invoke(Path);
            return;
        }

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

        _openMenu = flyout;
        FocusNote.Services.L10n.Localize(flyout);
        flyout.ShowAt(TitleButton);
    }
}
