using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using WinRT;
using Windows.Foundation;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using StoredLayer = FocusNote.Services.NoteStore.StoredLayer;


namespace FocusNote;

public sealed partial class MainWindow
{
    // ==================== 首页 ====================

    /// <summary>重建左栏计数、文件夹树和卡片区。数据变动后统一走这里。</summary>
    private void RefreshLibraryUi()
    {
        // 重建会把带焦点的控件从树上摘掉（FolderSection.Children.Clear / CardHost.Clear）。
        // 焦点元素一消失，系统就把焦点「回填」给视觉树里第一个可聚焦的控件 —— 正好是
        // 左栏那个搜索框，于是它亮起白底 + 主色描边，看起来就是「点一下文件夹，搜索框被选中了」。
        //
        // ⚠️ 不要试图用「重建前焦点是不是已经在搜索框」来决定收不收回：
        // 软件刚起来时系统默认就把焦点点在搜索框上（ClearStartupFocus 是异步才把它挪走），
        // 于是「启动后第一次点文件夹」恰好会命中那个判断，被当成「用户正在输入」放过一马。
        // 用户点的既然是文件夹，焦点本来也该离开搜索框；搜索词在 Text 里，不受焦点影响。
        ResetSearchShellVisual();

        InkProbe.Log("refresh: start");

        var notes = NoteLibrary.Current.Notes;

        CountUnfiled.Text = notes.Count(n => !n.Trashed && !n.IsExam && n.Folder.Length == 0).ToString();
        CountUntagged.Text = notes.Count(n => !n.Trashed && !n.IsExam && n.Tags.Count == 0).ToString();
        CountTrash.Text = notes.Count(n => n.Trashed).ToString();
        CountExams.Text = ExamStore.Papers.Count.ToString();

        InkProbe.Log("refresh: folders");
        BuildFolderSection();

        InkProbe.Log("refresh: tags");
        BuildTagSection();

        InkProbe.Log("refresh: nav");
        UpdateNavSelection();

        InkProbe.Log("refresh: cards");
        RebuildCards();

        InkProbe.Log("refresh: done");

        ClearStartupFocus();
    }

    /// <summary>左栏里被折叠起来的文件夹路径。0.9.78 起落盘（AppSettings.CollapsedFolders），
    /// 构造时恢复，每次增删改都写回。</summary>
    private readonly HashSet<string> _collapsedFolders = [];

    /// <summary>
    /// 正在把焦点从搜索框收回时置位。这段窗口期里搜索框即使短暂拿到焦点，
    /// 也不点亮外观 —— 否则重建时会出现「闪一下白框」。
    /// </summary>
    private bool _suppressSearchFocusVisual;

    /// <summary>文件夹的弹出菜单。必须留着引用，否则可能在显示前就被回收。</summary>
    private MenuFlyout? _folderMenu;

    private void BuildFolderSection()
    {
        FolderSection.Children.Clear();

        // 按路径排序天然就是「父在前、子紧随」，因为子路径都以父路径开头
        var all = NoteLibrary.Current.Folders
            .OrderBy(f => f, StringComparer.CurrentCulture)
            .ToList();

        if (all.Count == 0)
        {
            FolderSection.Children.Add(new TextBlock
            {
                Text = "暂无文件夹，点右上角 + 新建",
                FontSize = 12.5,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(34, 4, 12, 4)
            });
            return;
        }

        foreach (var path in all)
        {
            if (IsInsideCollapsedFolder(path)) continue;
            FolderSection.Children.Add(BuildFolderRow(path));
        }
    }

    /// <summary>祖先里有被折叠的，这一行就不显示。</summary>
    private bool IsInsideCollapsedFolder(string path)
    {
        var parent = NoteLibrary.ParentOf(path);
        while (parent.Length > 0)
        {
            if (_collapsedFolders.Contains(parent)) return true;
            parent = NoteLibrary.ParentOf(parent);
        }
        return false;
    }

    /// <summary>文件夹里的笔记数，含所有子孙文件夹。（试卷有自己的库，不算进来）</summary>
    private static int CountInFolder(string path)
    {
        var prefix = path + "/";
        return NoteLibrary.Current.Notes.Count(n => !n.Trashed && !n.IsExam
            && (n.Folder == path || n.Folder.StartsWith(prefix, StringComparison.Ordinal)));
    }

    /// <summary>
    /// 左栏的一行文件夹：折叠箭头 + 图标 + 名字 + 数量 + 更多菜单。
    ///
    /// 外层用 Grid 而不是 Button：行里还要再放两个按钮，按钮套按钮时内层会把点击吃掉，
    /// 外层永远收不到。Grid 的 Tapped 只在空白处触发，正好分开两种操作。
    /// </summary>
    private FrameworkElement BuildFolderRow(string path)
    {
        var depth = NoteLibrary.DepthOf(path);
        var hasChildren = NoteLibrary.Current.Folders
            .Any(f => NoteLibrary.ParentOf(f) == path);
        var collapsed = _collapsedFolders.Contains(path);
        var selected = _filter == HomeFilter.Folder && _folderFilter == path;

        var row = new Grid { Height = 40, Tag = path };

        var bg = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = selected ? Res("AccentSoft") : new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        row.Children.Add(bg);

        var content = new Grid
        {
            Padding = new Thickness(4 + Math.Min(depth, 6) * 13, 0, 4, 0)
        };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        row.Children.Add(content);

        // 折叠箭头：没有子文件夹时不画，但位置留出来保证同级对齐
        var arrowText = new TextBlock
        {
            Text = collapsed ? "\u25B8" : "\u25BE",
            FontSize = 11,
            FontFamily = new FontFamily("Segoe UI"),
            Foreground = Res("IconMuted"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var arrow = new Button
        {
            Width = 20,
            Height = 30,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = arrowText,
            IsTabStop = false,
            Visibility = hasChildren ? Visibility.Visible : Visibility.Collapsed
        };
        arrow.Click += (_, _) =>
        {
            if (!_collapsedFolders.Remove(path)) _collapsedFolders.Add(path);

            // 0.9.78：折叠/展开状态要落盘，下次开软件保持原样（否则一重启全展开）
            AppSettings.SetCollapsedFolders(_collapsedFolders);

            // 不能在点击回调里直接重建：那会把正在处理事件的这行元素从树上摘掉，
            // WinUI 3 在收尾时会踩到已释放的对象，表现为无日志的即时退出。
            DispatcherQueue.TryEnqueue(BuildFolderSection);
        };
        arrow.Tapped += (_, e) => e.Handled = true;   // 同 more：别让点击冒泡到行
        Grid.SetColumn(arrow, 0);
        content.Children.Add(arrow);

        var icon = new FontIcon
        {
            Glyph = "\uF419",
            FontSize = 15,
            FontFamily = IconFace,
            Foreground = Res(selected ? "Accent" : "IconMuted"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(icon, 1);
        content.Children.Add(icon);

        var label = new TextBlock
        {
            Text = NoteLibrary.NameOf(path),
            // 0.6.1：与侧栏其他板块（未分类 / 未标签 / 回收站）一致，都用 15。
            // 选中态用 Bold 而不是 SemiBold：微软雅黑没有 SemiBold 这一档，
            // DirectWrite 的模拟粗体是偏移复制，笔画密的文件夹名会看着像重影。
            FontSize = 15,
            Foreground = Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = selected
                ? Microsoft.UI.Text.FontWeights.Bold
                : Microsoft.UI.Text.FontWeights.Normal
        };
        Grid.SetColumn(label, 2);
        content.Children.Add(label);

        var counter = new TextBlock
        {
            Text = CountInFolder(path).ToString(),
            FontSize = 12.5,
            Foreground = Res("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 4, 0)
        };
        Grid.SetColumn(counter, 3);
        content.Children.Add(counter);

        var more = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon
            {
                Glyph = "\uE825",
                FontSize = 14,
                FontFamily = IconFace,
                Foreground = Res("IconMuted")
            },
            IsTabStop = false
        };
        AutomationProperties.SetName(more, "文件夹操作");

        // 点按钮时 Tapped 会从按钮冒泡到整行；行的处理会重建 FolderSection，
        // 把这个按钮从树上摘掉——正在显示的菜单会被立刻关掉，
        // 表现就是「点三个点没反应」（UIA Invoke 不走路由事件，所以之前没测出来）。
        // 在按钮上拦掉 Tapped，不让它冒到行上。
        more.Tapped += (_, e) => e.Handled = true;

        more.Click += (_, _) =>
        {
            InkProbe.Log($"folder menu click {path}");

            // Flyout 必须留一个强引用：局部变量在方法返回后可能被回收，
            // 回收掉的话菜单弹不出来，且不报任何错。
            _folderMenu = BuildFolderMenu(path);
            InkProbe.Log($"folder menu built items={_folderMenu.Items.Count}");
            _folderMenu.ShowAt(more);
            InkProbe.Log("folder menu shown");
        };
        Grid.SetColumn(more, 4);
        content.Children.Add(more);

        // hover 只做装饰，触屏用户不依赖它；真正可点的是整行
        row.PointerEntered += (_, _) =>
        {
            if (_filter == HomeFilter.Folder && _folderFilter == path) return;
            bg.Background = Res("HoverBg");
        };
        row.PointerExited += (_, _) =>
        {
            var isOn = _filter == HomeFilter.Folder && _folderFilter == path;
            bg.Background = isOn
                ? Res("AccentSoft")
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        };

        row.Tapped += (_, e) =>
        {
            e.Handled = true;

            // 同上：重建会 Clear 掉这一行，必须等这次事件走完再做
            DispatcherQueue.TryEnqueue(() => NavigateToFolder(path));
        };

        return row;
    }

    private MenuFlyout BuildFolderMenu(string path)
    {
        var flyout = new MenuFlyout();

        var add = new MenuFlyoutItem
        {
            Text = "新建子文件夹",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0)
        };
        add.Click += (_, _) => _ = CreateSubfolderAsync(path);
        flyout.Items.Add(add);

        var rename = new MenuFlyoutItem
        {
            Text = "重命名",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0)
        };
        rename.Click += (_, _) => _ = RenameFolderAsync(path);
        flyout.Items.Add(rename);

        var remove = new MenuFlyoutItem
        {
            Text = "删除文件夹",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0),
            Foreground = Res("DangerText")
        };
        remove.Click += (_, _) => _ = DeleteFolderAsync(path);
        flyout.Items.Add(remove);

        return flyout;
    }

    /// <summary>统一的小输入框对话框。返回 null 表示用户取消或输入为空。</summary>
    private async Task<string?> PromptTextAsync(string title, string initial, string placeholder)
    {
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = placeholder,
            SelectionStart = initial.Length
        };

        var dialog = new FocusDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        // 0.9.35：焦点统一交给 FocusDialog（键盘焦点 + 全选，中文输入法才能立刻接管）。
        // 这里原来还挂了一次 Loaded → Focus(Programmatic)，会把刚接上的输入法上下文打断。
        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        var text = box.Text.Trim();
        return text.Length == 0 ? null : text;
    }

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var name = await PromptTextAsync("新建文件夹", "新建文件夹", "文件夹名称");
        if (name is null) return;

        NoteLibrary.Current.CreateFolder("", name);
        RefreshLibraryUi();
    }

    private async Task CreateSubfolderAsync(string parent)
    {
        var name = await PromptTextAsync(
            $"在「{NoteLibrary.NameOf(parent)}」里新建文件夹", "新建文件夹", "文件夹名称");
        if (name is null) return;

        NoteLibrary.Current.CreateFolder(parent, name);

        // 父级要是折叠着，新建完就看不见了，顺手展开
        if (_collapsedFolders.Remove(parent))
            AppSettings.SetCollapsedFolders(_collapsedFolders);
        RefreshLibraryUi();
    }

    private async Task RenameFolderAsync(string path)
    {
        var name = await PromptTextAsync("重命名文件夹", NoteLibrary.NameOf(path), "文件夹名称");
        if (name is null) return;

        var parent = NoteLibrary.ParentOf(path);
        var target = NoteLibrary.NormalizeFolder(parent.Length == 0 ? name : parent + "/" + name);

        NoteLibrary.Current.RenameFolder(path, name);

        // 0.9.78：折叠状态按路径记，改名后要把旧路径（含子文件夹）迁到新路径下，
        // 否则用户改个名，那一支的折叠状态就丢了，下次开软件又全展开。
        var moved = _collapsedFolders
            .Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal))
            .ToList();
        if (moved.Count > 0)
        {
            foreach (var p in moved)
            {
                _collapsedFolders.Remove(p);
                _collapsedFolders.Add(target + p[path.Length..]);
            }
            AppSettings.SetCollapsedFolders(_collapsedFolders);
        }

        // 当前正看着这个文件夹（或它的子文件夹）就把筛选一起改过去
        if (_filter == HomeFilter.Folder
            && (_folderFilter == path || _folderFilter.StartsWith(path + "/", StringComparison.Ordinal)))
        {
            _folderFilter = target + _folderFilter[path.Length..];
            SectionTitle.Text = "全部笔记 / " + _folderFilter.Replace("/", " / ");
        }

        RefreshLibraryUi();
    }

    private async Task DeleteFolderAsync(string path)
    {
        var dialog = new FocusDialog
        {
            Title = "删除文件夹",
            Content = $"「{NoteLibrary.NameOf(path)}」和它下面的子文件夹都会被删除。"
                      + "里面的笔记会移到上一级，不会丢失。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        NoteLibrary.Current.DeleteFolder(path);

        // 0.9.78：删掉的文件夹（连同子文件夹）从折叠记录里清掉，别在设置文件里越积越多
        var stale = _collapsedFolders
            .Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal))
            .ToList();
        if (stale.Count > 0)
        {
            foreach (var p in stale) _collapsedFolders.Remove(p);
            AppSettings.SetCollapsedFolders(_collapsedFolders);
        }

        if (_filter == HomeFilter.Folder
            && (_folderFilter == path || _folderFilter.StartsWith(path + "/", StringComparison.Ordinal)))
        {
            _filter = HomeFilter.All;
            _folderFilter = "";
            SectionTitle.Text = "全部笔记";
        }

        RefreshLibraryUi();
    }

    private void BuildTagSection()
    {
        TagSection.Children.Clear();

        var tags = NoteLibrary.Current.Notes
            .Where(n => !n.Trashed)
            .SelectMany(n => n.Tags)
            .GroupBy(t => t)
            .OrderBy(g => g.Key, StringComparer.CurrentCulture)
            .ToList();

        TagHint.Visibility = tags.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var group in tags)
            TagSection.Children.Add(BuildSideItem(
                "# " + group.Key, $"tag:{group.Key}", group.Count(), indent: 30));
    }

    /// <summary>左栏的文件夹 / 标签行，结构和 NavItem 一致，只是缩进更深。</summary>
    private Button BuildSideItem(string text, string tag, int count, double indent)
    {
        var icon = new FontIcon
        {
            Glyph = tag.StartsWith("tag:", StringComparison.Ordinal) ? "\uF77D" : "\uF419",
            FontSize = 16,
            FontFamily = IconFace,
            Foreground = Res("IconMuted"),
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var counter = new TextBlock
        {
            Text = count.ToString(),
            FontSize = 11.5,
            Foreground = Res("TextTertiary")
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(label, 1);
        Grid.SetColumn(counter, 2);
        grid.Children.Add(icon);
        grid.Children.Add(label);
        grid.Children.Add(counter);

        var button = new Button
        {
            Style = (Style)Application.Current.Resources["NavItem"],
            Padding = new Thickness(indent, 0, 12, 0),
            Height = 38,
            Tag = tag,
            Content = grid
        };
        button.Click += Nav_Click;
        return button;
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;

        // 分析台开着时左栏这几行照样能点，而这里只刷筛选、不换视图，
        // 所以必须先把分析台收掉，否则「全部笔记 / 未分类 / 回收站 / 文件夹」
        // 点下去看起来毫无反应（0.9.105）。
        LeaveAnalysisIfOpen();

        // HTML 课件库同理（0.9.126）
        LeaveCoursewareIfOpen();

        if (tag.StartsWith("folder:", StringComparison.Ordinal))
        {
            _filter = HomeFilter.Folder;
            _folderFilter = tag["folder:".Length..];
            SectionTitle.Text = _folderFilter.Replace("/", " / ");
        }
        else if (tag.StartsWith("tag:", StringComparison.Ordinal))
        {
            // 标签筛选下一版再接，先只把标题指过去
            return;
        }
        else
        {
            _filter = tag switch
            {
                "unfiled" => HomeFilter.Unfiled,
                "untagged" => HomeFilter.Untagged,
                "trash" => HomeFilter.Trash,
                _ => HomeFilter.All
            };
            _folderFilter = "";
            SectionTitle.Text = tag switch
            {
                "unfiled" => "未分类",
                "untagged" => "未标签",
                "trash" => "回收站",
                _ => "全部笔记"
            };
        }

        // 文件夹行自己维护选中态，这里整体重建一次最省事也不会错
        // 换筛选位置同样是换了一批卡片，先退出批量选择，避免勾选残留到看不见的笔记上
        ExitBatchMode();
        RefreshLibraryUi();
    }

    private void UpdateNavSelection()
    {
        var accentSoft = Res("AccentSoft");
        var accents = new List<(Button Btn, string Tag)>
        {
            (NavAll, "all"), (NavUnfiled, "unfiled"),
            (NavUntagged, "untagged"), (NavTrash, "trash")
        };

        foreach (var (btn, tag) in accents)
        {
            var selected = tag switch
            {
                "unfiled" => _filter == HomeFilter.Unfiled,
                "untagged" => _filter == HomeFilter.Untagged,
                "trash" => _filter == HomeFilter.Trash,
                _ => _filter == HomeFilter.All
            };
            btn.Background = selected ? accentSoft : null;
        }

        // 文件夹行的选中态在 BuildFolderRow 里按当前筛选算，这里不用再管
    }

    /// <summary>
    /// 首页卡片区是不是「文件夹层」（只有点进某个具体文件夹时才是）：
    /// 这时候右侧列子文件夹卡 + 直接放在这一层的文件卡。
    ///
    /// <para>
    /// 「全部笔记」根层不再算文件夹层 —— 直接摊开所有笔记的文件卡，
    /// 文件夹的浏览 / 新建 / 管理全部留在左栏文件夹树里。
    /// 搜索框里有字、或者点了「笔记 / PDF」分类同理，让位给结果列表。
    /// </para>
    /// </summary>
    private bool AtFolderLevel =>
        _searchText.Length == 0
        && _kindFilter is null
        && _filter == HomeFilter.Folder;

    /// <summary>当前正待在哪一层文件夹里。「全部笔记」根层是空串（见 CurrentFolder）。</summary>
    private bool Matches(NoteEntry entry, bool includeSubfolders = true)
    {
        // 试卷只活在试卷库里。混进笔记卡片流的话，「未分类」「全部笔记」里
        // 会凭空多出几十张点进去是批注页的卡片，两边的数量也对不上。
        if (entry.IsExam) return false;

        if (_filter == HomeFilter.Trash) return entry.Trashed;
        if (entry.Trashed) return false;

        if (_kindFilter is not null && entry.Kind != _kindFilter) return false;

        // 搜索框有关键字时，标题命中才显示
        if (_searchText.Length > 0
            && entry.Title.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        return _filter switch
        {
            HomeFilter.Unfiled => entry.Folder.Length == 0,
            HomeFilter.Untagged => entry.Tags.Count == 0,

            // 文件夹层里只看「直接放在这一层」的笔记 —— 子文件夹已经是一张卡片了，
            // 把它们里面的文件也摊在这里，就等于回到了改版前的平铺，层级又没了。
            //
            // 但「紧凑列表」视图仍然要看全部（includeSubfolders: true）：
            // 那个视图就是拿来跨层找文件的，缩进一层层点开反而慢。
            HomeFilter.Folder => includeSubfolders
                ? entry.Folder == _folderFilter
                  || entry.Folder.StartsWith(_folderFilter + "/", StringComparison.Ordinal)
                : entry.Folder == _folderFilter,

            _ => true
        };
    }

    /// <summary>搜索框输入即时过滤卡片。</summary>
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchText = (sender as TextBox)?.Text.Trim() ?? "";

        // 搜索框在左栏，分析台开着也能打字；不收起板子，搜出来的结果全在它底下
        LeaveAnalysisIfOpen();

        // 搜索会换掉整批卡片，批量选择的勾选跟着清掉（否则可能批量删到已看不见的笔记）
        ExitBatchMode();
        RebuildCards();
    }

    /// <summary>
    /// 搜索框的聚焦外观放在外层 SearchShell 上：底色从灰调到白、加一圈主色描边。
    /// TextBox 自己那套（白底 + accent 下划线 + 系统焦点框）在 XAML 里已经全压平，
    /// 否则窗口一激活它就先亮起来，「像是被选中」。
    /// </summary>
    private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        // 重建侧栏/卡片时系统会把焦点回填到搜索框，那不是用户想搜东西，别点亮
        if (_suppressSearchFocusVisual) return;
        if (SearchShell is null) return;
        SearchShell.Background = (Brush)Application.Current.Resources["Surface"];
        SearchShell.BorderBrush = (Brush)Application.Current.Resources["Accent"];
    }

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e) => ResetSearchShellVisual();

    /// <summary>把搜索框外观复位到未聚焦：灰底 + 无描边。</summary>
    private void ResetSearchShellVisual()
    {
        if (SearchShell is null) return;
        SearchShell.Background = (Brush)Application.Current.Resources["HoverBg"];
        SearchShell.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    /// <summary>
    /// 把焦点从搜索框上收回，交给首页那个 1×1 的透明接收器。
    ///
    /// <para>
    /// 两处都靠它：① 窗口激活时系统默认点中视觉树里第一个可聚焦控件（就是搜索框），
    /// 「搜索」前面一直闪着一个光标；② 重建侧栏/卡片时带焦点的控件被摘掉，系统又把
    /// 焦点回填给搜索框，于是「点一下文件夹，搜索框就被选中了」。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 不能用 SearchBox.Focus(FocusState.Unfocused) 去「取消焦点」：
    /// WinUI 3 对这种调用直接 E_INVALIDARG，进程当场 0xC000027B（实测过）。
    /// </para>
    /// </summary>
    private void ClearStartupFocus()
    {
        // 焦点回填排在布局之后，和这里同一个优先级时可能抢在它前面跑，
        // 所以排两次：第一次大概率还没回填，第二次一定落到它后面。
        _suppressSearchFocusVisual = true;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    if (HomeView is null || HomeView.Visibility != Visibility.Visible) return;
                    if (SearchBox is null || FocusSink is null) return;
                    if (SearchBox.FocusState == FocusState.Unfocused) return;
                    FocusSink.Focus(FocusState.Programmatic);
                }
                finally
                {
                    _suppressSearchFocusVisual = false;
                }
            });
        });
    }

    /// <summary>空提示当前是否该显示（切视图时要跟着一起藏起来）。</summary>
    private bool _emptyHintShown;

    private void RebuildCards()
    {
        CardHost.Children.Clear();
        RowList.Children.Clear();
        _cardsById.Clear();
        _rowsById.Clear();

        // 2026-11-23：卡片区上方面包屑已删除，不再重建 PathBar。

        // 网格视图一律用大卡：文件显示首页缩略图，文件夹显示 2×2 拼贴，
        // 新建入口是同尺寸的虚线卡。「全部笔记」根层也一样，不再混横条卡。
        // 横条卡只留在列表视图（RowList），那边走紧凑排版。
        const bool coverStyle = true;

        // 大卡固定 168 宽（加右边距 16），面板切成固定宽流式
        CardHost.FixedItemWidth = 184;

        // 两个视图建的是两套控件（同一个 UIElement 不能有两个父），
        // 数据完全一样，只是网格视图最后一层换成封面大卡。
        var shown = BuildContent(CardHost, _cardsById, coverStyle);
        BuildContent(RowList, _rowsById, coverStyle: false);

        // 空状态提示：文件夹层说「还没有笔记」，搜索结果说「没搜到」
        _emptyHintShown = shown == 0;
        EmptyHint.Text = _searchText.Length > 0
            ? $"没有找到包含「{_searchText}」的笔记"
            : AtFolderLevel
                ? "这里还没有笔记。点「新建」，或者把已有笔记移进来。"
                : "还没有笔记。点「新建」开始。";
        EmptyHint.Visibility = _emptyHintShown ? Visibility.Visible : Visibility.Collapsed;

        // 卡片/行都是新建的，批量选择态要重新刷一遍（选择的 Id 集合在重建期间是保留的）
        ApplyBatchState();

        // 老库里的 PDF 没有缩略图，慢慢补；补好一张换一张
        _ = SweepThumbnailsAsync();
    }

    /// <summary>
    /// 往一个容器里填内容（新建入口 + 文件夹卡 + 笔记卡），返回「有几个真实条目」。
    ///
    /// <para>
    /// 「全部笔记」根层（非文件夹层）不列文件夹，直接摊开所有笔记的卡片 ——
    /// 文件夹的浏览 / 新建 / 管理全在左栏文件夹树，主区只管展示文件。
    /// 只有点进某个文件夹（文件夹层）时才列当前层的主文件夹 + 直接放在这层的文件；
    /// 子文件夹不在这里出现，要点进去才看得到。
    /// </para>
    /// </summary>
    private int BuildContent(CardGridPanel host, Dictionary<string, IBatchCard> index, bool coverStyle)
    {
        // 新建入口永远是第一格。回收站、搜索无结果时也在，用户永远有地方点新建。
        AddNewEntry(host, coverStyle);

        if (!AtFolderLevel)
            return BuildNoteCards(host, index, includeSubfolders: true, coverStyle);

        var current = CurrentFolder;
        var subfolders = Subfolders(current);
        var shown = 0;

        foreach (var path in subfolders)
        {
            AddFolderCard(host, path, NoteLibrary.NameOf(path), coverStyle);
            shown++;
        }

        if (current.Length > 0)
        {
            // 文件夹里直接放着的文件，和子文件夹卡排在一起
            shown += BuildNoteCards(host, index, includeSubfolders: false, coverStyle);
            return shown;
        }

        if (subfolders.Count == 0)
        {
            // 还没有任何文件夹：直接显示笔记，别让首页空着
            shown += BuildNoteCards(host, index, includeSubfolders: true, coverStyle);
        }
        else if (NoteLibrary.Current.Notes.Count(n => !n.Trashed && !n.IsExam && n.Folder.Length == 0) > 0)
        {
            AddFolderCard(host, "", "未分类", coverStyle);
            shown++;
        }

        return shown;
    }

    /// <summary>当前层的直接子文件夹，按名字排序。</summary>
    private static List<string> Subfolders(string path)
        => NoteLibrary.Current.Folders
            .Where(f => NoteLibrary.ParentOf(f) == path)
            .OrderBy(f => NoteLibrary.NameOf(f), StringComparer.CurrentCulture)
            .ToList();

    /// <summary>「新建」第一格：跟这一层的卡片同尺寸，免得一排下来高低不齐。</summary>
    private void AddNewEntry(CardGridPanel host, bool coverStyle)
    {
        if (coverStyle)
        {
            var big = new Views.NewCoverCard();
            big.CreateNote += () => _ = CreateNoteAndOpenAsync();
            big.ImportPdf += () => _ = PickAndImportPdfAsync();
            host.Children.Add(big);
            return;
        }

        var card = new Views.NewNoteCard();
        card.CreateNote += () => _ = CreateNoteAndOpenAsync();
        card.ImportPdf += () => _ = PickAndImportPdfAsync();
        host.Children.Add(card);
    }

    /// <summary>
    /// 一张文件夹卡。缩略图是里面最近更新的最多四本笔记的封面，
    /// 数量和时间按「含所有子孙文件夹」算 —— 用户关心的是「这夹子里一共有多少东西」。
    /// <paramref name="path"/> 为空串时代表虚拟的「未分类」。
    /// 网格视图用 FolderCoverCard（和文件卡同尺寸），列表视图用横条 FolderCard。
    /// </summary>
    private void AddFolderCard(CardGridPanel host, string path, string name, bool coverStyle)
    {
        var inside = path.Length == 0
            ? NoteLibrary.Current.Notes
                .Where(n => !n.Trashed && !n.IsExam && n.Folder.Length == 0)
                .ToList()
            : NotesInFolder(path);

        var count = inside.Count;
        var latest = count > 0 ? inside.Max(n => n.UpdatedAt) : (DateTime?)null;
        var covers = inside.OrderByDescending(n => n.UpdatedAt).Take(4).Select(n => n.CoverIndex).ToList();

        // 点卡进下一层。必须排进队列：重建会把这一次点击的卡片从树上摘掉，
        // 在事件回调里直接重建，WinUI 3 收尾时会踩到已释放的对象（无日志闪退）。
        Action<string> open = p => DispatcherQueue.TryEnqueue(() =>
        {
            if (p.Length == 0) ShowUnfiled();
            else NavigateToFolder(p);
        });

        if (coverStyle)
        {
            var big = new Views.FolderCoverCard();
            big.Bind(path, name, count, latest, covers);
            big.Open += open;

            if (path.Length > 0)
            {
                big.NewChild += p => _ = CreateSubfolderAsync(p);
                big.Rename += p => _ = RenameFolderAsync(p);
                big.Delete += p => _ = DeleteFolderAsync(p);
            }

            host.Children.Add(big);
            return;
        }

        var card = new Views.FolderCard();
        card.Bind(path, name, count, latest, covers);
        card.Open += open;

        // 「未分类」是虚拟文件夹，没有子文件夹 / 改名 / 删除可谈
        if (path.Length > 0)
        {
            card.NewChild += p => _ = CreateSubfolderAsync(p);
            card.Rename += p => _ = RenameFolderAsync(p);
            card.Delete += p => _ = DeleteFolderAsync(p);
        }

        host.Children.Add(card);
    }

    /// <summary>把一个文件夹里的笔记（含所有子孙文件夹）列出来，试卷不算。</summary>
    private static List<NoteEntry> NotesInFolder(string path)
    {
        var prefix = path + "/";
        return NoteLibrary.Current.Notes
            .Where(n => !n.Trashed && !n.IsExam
                && (n.Folder == path || n.Folder.StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>
    /// 把当前筛选下的笔记做成卡片塞进容器，返回加了几张。
    /// <paramref name="coverStyle"/> 为真时用 A4 封面大卡，否则用横条卡。
    /// </summary>
    private int BuildNoteCards(
        CardGridPanel host,
        Dictionary<string, IBatchCard> index,
        bool includeSubfolders,
        bool coverStyle)
    {
        var items = NoteLibrary.Current.Notes
            .Where(n => Matches(n, includeSubfolders))
            .OrderByDescending(n => n.UpdatedAt)
            .ToList();

        foreach (var entry in items)
        {
            IBatchCard card = coverStyle ? new Views.NoteCoverCard() : new NoteCard();
            card.Bind(entry);

            card.Open += e => _ = OpenEntryAsync(e);
            card.Rename += OnRenameRequested;
            card.ChangeCover += OnChangeCoverRequested;
            card.Move += OnMoveRequested;
            card.Duplicate += OnDuplicateRequested;
            card.Trash += OnTrashRequested;
            card.Restore += OnRestoreRequested;
            card.Delete += OnDeleteRequested;
            card.SelectionToggled += ToggleBatchSelection;

            host.Children.Add((UIElement)card);

            // 卡片重建后要能按 Id 找到它：后台补出 PDF 缩略图时可能只换这一张，
            // 不重建整个卡片区（重建会把滚动位置和悬停状态全跳掉）
            index[entry.Id] = card;
        }

        return items.Count;
    }

    /// <summary>
    /// 进到某一层文件夹（<paramref name="path"/> 为空 = 回「全部笔记」根层）。
    /// 顶栏标题、面包屑、左栏选中态都跟着这一层走。
    /// </summary>
    private void NavigateToFolder(string path)
    {
        // 左栏文件夹行和分析台在同一层左栏上，点它同样要先收起分析台（见 Nav_Click）
        LeaveAnalysisIfOpen();

        if (path.Length == 0)
        {
            _filter = HomeFilter.All;
            _folderFilter = "";
            SectionTitle.Text = "全部笔记";
        }
        else
        {
            _filter = HomeFilter.Folder;
            _folderFilter = path;
            SectionTitle.Text = "全部笔记 / " + path.Replace("/", " / ");
        }

        ExitBatchMode();
        RefreshLibraryUi();

        // 换层回到顶部：从很下面点进文件夹，不归位会直接落在半空中
        HomeScroller?.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void ShowUnfiled()
    {
        _filter = HomeFilter.Unfiled;
        _folderFilter = "";
        SectionTitle.Text = "未分类";
        ExitBatchMode();
        RefreshLibraryUi();
        HomeScroller?.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>首页卡片区的卡，按笔记 Id 索引。网格视图最后一层是封面大卡，其余是横条卡。</summary>
    private readonly Dictionary<string, IBatchCard> _cardsById = [];

    /// <summary>列表视图的卡（也是横条卡），按笔记 Id 索引。</summary>
    private readonly Dictionary<string, IBatchCard> _rowsById = [];

    /// <summary>补缩略图的扫描正在跑，避免搜索/切标签反复触发。</summary>
    private bool _thumbSweepRunning;

    /// <summary>
    /// 后台把首页当前可见卡片缺的首页缩略图一张张补出来。
    /// 0.9.91 起横条卡也显示首页缩略图了（没选手选封面的卡都要用），
    /// 所以这里不再只扫封面大卡，整个卡片区一视同仁；串行 + 每张之间让一次线程。
    /// 补好一张只换那一张卡，不重建整个卡片区。
    /// </summary>
    private async Task SweepThumbnailsAsync()
    {
        if (_thumbSweepRunning) return;
        _thumbSweepRunning = true;

        try
        {
            var pending = CardHost.Children
                .OfType<Views.IBatchCard>()
                .Select(c => c.Entry)
                .Where(e => e is not null && (e.ThumbPath is not { } p || !File.Exists(p)))
                // 选了照片封面的卡根本不看缩略图，别为它白渲染一张
                .Where(e => !(e!.CoverId >= 0 && Services.CoverPhotos.IsPhoto(e.CoverId)))
                .DistinctBy(e => e!.Id)
                .Cast<NoteEntry>()
                .ToList();

            foreach (var entry in pending)
            {
                var path = await Services.NoteThumbRenderer.EnsureAsync(entry);
                if (path is null) continue;

                // 只换这一张卡：重建会把滚动位置和悬停状态全跳掉
                if (_cardsById.TryGetValue(entry.Id, out var card)) card.SetThumbnail(path);
                if (_rowsById.TryGetValue(entry.Id, out var row)) row.SetThumbnail(path);

                await Task.Yield();
            }
        }
        catch
        {
            // 补图是锦上添花，任何一张失败都不该弹窗打扰用户
        }
        finally
        {
            _thumbSweepRunning = false;
        }
    }

    /// <summary>卡片菜单「更换封面…」。选完立即落盘并重建卡片区。</summary>
    private async void OnChangeCoverRequested(NoteEntry entry)
    {
        var picked = await Views.CoverPicker.ShowAsync(Root.XamlRoot, entry.CoverId);
        if (picked is null) return;

        entry.CoverId = picked.Value;
        NoteLibrary.Current.Save();
        RebuildCards();
    }

    private void HomeTab_Checked(object sender, RoutedEventArgs e)
    {
        // 初始化阶段（CardHost 还没挂上）会先触发一次，跳过
        if (CardHost is null) return;

        _kindFilter = ReferenceEquals(sender, TabNotes) ? NoteKind.Note
            : ReferenceEquals(sender, TabPdf) ? NoteKind.Pdf
            : null;

        // 换分类等于换了一批卡片，还留着上一批的勾选会「删到看不见的东西」
        ExitBatchMode();
        RebuildCards();
    }

    /// <summary>左侧导航栏「新建笔记」：复用首页原有的新建流程。</summary>
    private void NavNewNote_Click(object sender, RoutedEventArgs e)
    {
        _ = CreateNoteAndOpenAsync();
    }

    /// <summary>
    /// 首页视图切换（封面卡片 ⇄ 紧凑列表，0.7.0）。
    /// 只改两块的可见性：数据在 RebuildCards 时两边都建好了，
    /// 所以切回来不重排、不闪，也不需要动数据源。
    /// </summary>
    private void HomeView_Checked(object sender, RoutedEventArgs e)
    {
        ApplyHomeView(isList: ReferenceEquals(sender, ViewListButton), persist: !_homeViewRestoring);
    }

    /// <summary>启动时按上次的选择恢复视图，这段期间不该再写一次盘。</summary>
    private bool _homeViewRestoring;

    /// <summary>
    /// 落视图状态。<paramref name="persist"/> 为 false 时只改界面不写 settings ——
    /// 启动时按上次的选择恢复，不该把「恢复」本身再写一遍盘。
    /// </summary>
    private void ApplyHomeView(bool isList, bool persist = true)
    {
        // 初始化阶段（XAML 刚解析、容器还没挂上）会先触发一次 Checked，跳过
        if (CardHost is null || RowHost is null) return;

        CardHost.Visibility = isList ? Visibility.Collapsed : Visibility.Visible;
        RowHost.Visibility = isList ? Visibility.Visible : Visibility.Collapsed;

        // 空提示只属于卡片视图（文件夹层）；列表视图为空时它不该单独挂着
        if (EmptyHint is not null)
        {
            EmptyHint.Visibility = !isList && _emptyHintShown
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (persist) AppSettings.SetHomeView(isList ? "list" : "cover");
    }

    /// <summary>左侧导航栏「导入 PDF」：复用首页原有的导入流程。</summary>
    private void NavImportPdf_Click(object sender, RoutedEventArgs e)
    {
        _ = PickAndImportPdfAsync();
    }

    /// <summary>
    /// 新建笔记：先弹一个对话框，一次性填好名字、选好纸张样式（空白/横线/网格），
    /// 确认后才创建进库并打开。都在当前选中的文件夹下。
    /// </summary>
    private async Task CreateNoteAndOpenAsync()
    {
        if (!await EnsureCanEditAsync("新建笔记")) return;

        var folder = _filter == HomeFilter.Folder ? _folderFilter : "";

        var nameBox = new TextBox
        {
            PlaceholderText = "不填就用「未命名笔记」",
            MinHeight = 44,
            FontSize = 14
        };

        // ---- 纸型小样 ----
        // 0.9.128：默认纸底是米黄，小样也得按米黄画，否则新建时选「方格」看到的还是白纸小样。

        // 三张迷你纸样预览，触屏好点
        RadioButton PaperOption(string label, string value, bool isChecked)
        {
            var (pr, pg, pb) = PaperTint.LightScreenRgb(PaperTint.Default);

            var preview = new Border
            {
                Width = 26,
                Height = 34,
                CornerRadius = new CornerRadius(3),
                BorderBrush = Res("Divider"),
                BorderThickness = new Thickness(1),
                // 和编辑页的真纸一个颜色（默认米黄 #FCF7E4）
                Background = new SolidColorBrush(new Color { A = 255, R = pr, G = pg, B = pb })
            };

            if (value != PaperKind.Blank)
            {
                // 线色跟纸色走：米黄纸用暖灰，和编辑页纸纹、PDF 导出同一套取色口。
                // 小样只有 26×34，按真纸的深灰画会糊成一团，这里半透明减淡一档。
                var (sr, sg, sb) = value == PaperKind.Lined
                    ? PaperTint.ScreenRuledRgb(dark: false, PaperTint.Default)
                    : PaperTint.ScreenGridRgb(dark: false, PaperTint.Default);
                var stroke = new SolidColorBrush(new Color { A = 140, R = sr, G = sg, B = sb });
                var lines = new Canvas { IsHitTestVisible = false };

                for (var i = 1; i <= 4; i++)
                {
                    var y = i * 7.0;

                    // 横线：横线纸画 3 条，网格纸画 4 条
                    if (value == PaperKind.Lined && i > 3) continue;
                    lines.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
                    {
                        X1 = 2, Y1 = y, X2 = 24, Y2 = y,
                        Stroke = stroke, StrokeThickness = 1
                    });

                    // 竖线只有网格纸画
                    if (value == PaperKind.Grid)
                    {
                        lines.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
                        {
                            X1 = y + 2, Y1 = 2, X2 = y + 2, Y2 = 32,
                            Stroke = stroke, StrokeThickness = 1
                        });
                    }
                }

                preview.Child = lines;
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(preview);
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });

            return new RadioButton
            {
                GroupName = "PaperOption",
                Tag = value,
                Content = row,
                IsChecked = isChecked,
                MinHeight = 44,
                UseSystemFocusVisuals = false
            };
        }

        var paperRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        paperRow.Children.Add(PaperOption("空白", PaperKind.Blank, false));
        paperRow.Children.Add(PaperOption("横线", PaperKind.Lined, false));
        paperRow.Children.Add(PaperOption("网格", PaperKind.Grid, true));


        // ---- 封面选择 ----
        // 先预生成 Id：默认封面就是「按 Id 自动分配」会得到的那张。
        // 不预生成的话，用户盯着默认那张点创建，回来会变成另一张，很难解释。
        var draftId = NoteLibrary.NextId();
        // 默认封面 = 自动（按 Id 分配鲜艳色），不锁死具体色块
        var (coverGrid, coverSelected) = Views.CoverPicker.Build(-1);

        var coverHeader = new Grid();
        coverHeader.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        coverHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var coverLabel = new TextBlock
        {
            Text = "封面",
            FontSize = 13,
            Foreground = Res("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var coverHint = new TextBlock
        {
            Text = "点组名切换，选一张照片或保持自动",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(coverLabel, 0);
        Grid.SetColumn(coverHint, 1);
        coverHeader.Children.Add(coverLabel);
        coverHeader.Children.Add(coverHint);

        var coverScroll = new ScrollViewer
        {
            Content = coverGrid,
            // 分组切换 + 一行小样，一屏看全，无需滚动（压矮窗口时仍可滚）。
            // 0.9.43：小样行带横向滚动兜底，多留一点高度余量，别把说明文字切掉。
            MaxHeight = Views.CoverPicker.RowHeight + 40,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };

        var panel = new StackPanel { Spacing = 14, Width = Views.CoverPicker.GridWidth };
        panel.Children.Add(nameBox);

        // 标签和它下面那行选项贴在一起（6），两块之间靠 panel 的 14 拉开
        TextBlock SectionLabel(string text) => new()
        {
            Text = text,
            FontSize = 13,
            Foreground = Res("TextSecondary")
        };

        var paperBlock = new StackPanel { Spacing = 6 };
        paperBlock.Children.Add(SectionLabel("纸张样式"));
        paperBlock.Children.Add(paperRow);

        panel.Children.Add(paperBlock);
        panel.Children.Add(new Border { Height = 1, Background = Res("Divider"), Margin = new Thickness(0, 2, 0, 0) });
        panel.Children.Add(coverHeader);
        panel.Children.Add(coverScroll);

        var dialog = new FocusDialog
        {
            Title = "新建笔记",
            Content = panel,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);

        // 打开时把当前选中的那组摆出来；封面选择器现在是「分组 + 单行小样」，
        // 一屏就能看全，EnsureVisible 留着兼容窗口被压矮的情况
        dialog.Opened += (_, _) => Views.CoverPicker.EnsureVisible(coverScroll, coverSelected());

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 0.9.45：弹窗刚关就「首页 → 编辑页」地切过去，两件事挤在同一帧里。
        // 新建笔记那条崩溃（0xC000027B / Microsoft.UI.Xaml.dll，托管层无栈）
        // 的时间线正好对得上：关窗 1ms 后开始 BuildPages，随后闪退。
        // 让出两帧，代价用户感觉不到，换掉一次合成层 fail-fast。
        await LetCompositorSettleAsync();

        var title = nameBox.Text.Trim();
        var paper = paperRow.Children.OfType<RadioButton>()
            .FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? PaperKind.Grid;
        var entry = NoteLibrary.Current.CreateNote(folder, title.Length > 0 ? title : null, paper,
                                                   coverSelected(), draftId, PaperTint.Default);
        await OpenEntryAsync(entry);
    }

    /// <summary>
    /// 等合成层把「刚关掉的弹窗」消化完，再动视图树（0.9.45）。
    ///
    /// <para>
    /// 窗口级 Popup（<see cref="Views.FocusDialog"/>）关闭、页面可见性切换、几百个页面元素
    /// 一次性进视觉树，这三件事如果落在同一帧，合成层会直接 fail-fast
    /// （0xC000027B，模块 Microsoft.UI.Xaml.dll，托管层拿不到任何异常）。
    /// 之前新建笔记就是这样闪退的：关窗到 BuildPages 之间只隔了 1ms。
    /// </para>
    /// <para>
    /// 这里只做「让出一帧多」：把 Low 优先级的收尾跑空，再给合成层一帧提交时间。
    /// 用户感知不到这几十毫秒，但视图树换人时就不再有半关闭的 Popup 挂在上面。
    /// </para>
    /// </summary>
    private async Task LetCompositorSettleAsync()
    {
        var done = new TaskCompletionSource();

        if (DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => done.TrySetResult()))
        {
            // 兜底：万一队列卡住也别把打开流程整体挂死
            await Task.WhenAny(done.Task, Task.Delay(500));
        }

        await Task.Delay(40);
    }

    // ---- 卡片菜单 ----

    private async void OnRenameRequested(NoteEntry entry)
    {
        var title = await PromptTextAsync("重命名", entry.Title, "笔记名称");
        if (title is null) return;

        NoteLibrary.Current.Rename(entry, title);
        RebuildCards();

        if (ReferenceEquals(_active?.Entry, entry))
        {
            SyncDocHeader();
            UpdateTabTitles();
        }
    }

    /// <summary>
    /// 移动到文件夹：把「未分类 + 全部文件夹」摊成一张列表，当前所在的预选上。
    /// 层级用缩进表达，比下拉框更适合触屏。
    /// </summary>
    private async void OnMoveRequested(NoteEntry entry)
    {
        var (ok, target) = await PickFolderAsync("移动到文件夹", entry.Folder);
        if (!ok || target == entry.Folder) return;

        NoteLibrary.Current.MoveToFolder(entry, target);
        RefreshLibraryUi();
    }

    /// <summary>
    /// 「选一个文件夹」的对话框（单本移动 / 批量移动共用）。
    /// 返回 <c>false</c> 表示用户取消；<c>true</c> 时 Folder 可能是空串（= 移出文件夹）。
    /// </summary>
    private async Task<(bool Ok, string Folder)> PickFolderAsync(string title, string initial)
    {
        var options = new List<string> { "" };
        options.AddRange(NoteLibrary.Current.Folders
            .OrderBy(f => f, StringComparer.CurrentCulture));

        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 320,
            MinWidth = 280
        };

        foreach (var path in options)
        {
            var depth = path.Length == 0 ? 0 : NoteLibrary.DepthOf(path);
            var text = path.Length == 0 ? "未分类（不放进文件夹）" : NoteLibrary.NameOf(path);

            var label = new TextBlock
            {
                Text = text,
                Margin = new Thickness(depth * 16, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            list.Items.Add(new ListViewItem
            {
                Content = label,
                Tag = path,
                MinHeight = 44,
                Padding = new Thickness(10, 0, 10, 0)
            });
        }

        var current = options.IndexOf(initial);
        list.SelectedIndex = current >= 0 ? current : 0;

        var dialog = new FocusDialog
        {
            Title = title,
            Content = list,
            PrimaryButtonText = "移动",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return (false, initial);

        return list.SelectedItem is ListViewItem { Tag: string target }
            ? (true, target)
            : (true, initial);
    }

    private void OnDuplicateRequested(NoteEntry entry)
    {
        NoteLibrary.Current.Duplicate(entry);
        RefreshLibraryUi();
    }

    private void OnTrashRequested(NoteEntry entry)
    {
        NoteLibrary.Current.MoveToTrash(entry);
        RefreshLibraryUi();
    }

    private void OnRestoreRequested(NoteEntry entry)
    {
        NoteLibrary.Current.Restore(entry);
        RefreshLibraryUi();
    }

    private async void OnDeleteRequested(NoteEntry entry)
    {
        var dialog = new FocusDialog
        {
            Title = "彻底删除",
            Content = $"「{entry.Title}」的笔记和批注都会被删除，无法恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        NoteLibrary.Current.DeleteForever(entry);
        RefreshLibraryUi();
    }

    // ==================== 批量选择 / 清空回收站（0.9.16） ====================

    /// <summary>是否在批量选择模式。纯界面状态，不落盘。</summary>
    private bool _batchMode;

    /// <summary>批量模式下勾上的笔记 Id。用 Id 而不是对象引用：重建卡片后对象还是那一批，但保不准哪天换了。</summary>
    private readonly HashSet<string> _batchSelected = [];

    /// <summary>当前在回收站视图 —— 这一页的「删除」是彻底删除，也没有「移动」。</summary>
    private bool InTrash => _filter == HomeFilter.Trash;

    private void BatchSelect_Click(object sender, RoutedEventArgs e)
    {
        _batchMode = true;
        _batchSelected.Clear();
        ApplyBatchState();
    }

    private void BatchDone_Click(object sender, RoutedEventArgs e) => ExitBatchMode();

    private void ExitBatchMode()
    {
        if (!_batchMode) return;

        _batchMode = false;
        _batchSelected.Clear();
        ApplyBatchState();
    }

    /// <summary>点了某张卡（批量模式下卡片的 Tapped 走这里，不再打开笔记）。</summary>
    private void ToggleBatchSelection(NoteEntry entry)
    {
        if (!_batchSelected.Remove(entry.Id)) _batchSelected.Add(entry.Id);
        ApplyBatchState();
    }

    private List<NoteEntry> SelectedEntries()
    {
        if (_batchSelected.Count == 0) return [];
        return NoteLibrary.Current.Notes.Where(n => _batchSelected.Contains(n.Id)).ToList();
    }

    /// <summary>把「是否在选择模式 / 选了哪些」同时刷到卡片、列表行和右上角按钮。</summary>
    private void ApplyBatchState()
    {
        foreach (var (id, card) in _cardsById)
        {
            card.SetBatchMode(_batchMode);
            card.SetSelected(_batchMode && _batchSelected.Contains(id));
        }

        foreach (var (id, row) in _rowsById)
        {
            row.SetBatchMode(_batchMode);
            row.SetSelected(_batchMode && _batchSelected.Contains(id));
        }

        SyncBatchBar();
    }

    /// <summary>
    /// 右上角那排按钮的显隐/文案。
    ///   平常  → 「选择」，回收站里再多一个「清空回收站」
    ///   选择中 → 「已选 N 项 / 移动 / 删除 / 完成」
    /// 回收站里不给「移动」（移到哪儿都没意义），删除改成「彻底删除」并走确认框。
    /// </summary>
    private void SyncBatchBar()
    {
        if (BatchBar is null) return;

        var n = _batchSelected.Count;
        var trashCount = NoteLibrary.Current.Notes.Count(x => x.Trashed);

        BatchCountText.Text = $"已选 {n} 项";
        BatchCountText.Visibility = _batchMode ? Visibility.Visible : Visibility.Collapsed;

        BatchSelectButton.Visibility = _batchMode ? Visibility.Collapsed : Visibility.Visible;
        BatchSelectButton.IsEnabled = _cardsById.Count > 0;

        EmptyTrashButton.Visibility = !_batchMode && InTrash && trashCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        BatchMoveButton.Visibility = _batchMode && !InTrash ? Visibility.Visible : Visibility.Collapsed;
        BatchMoveButton.IsEnabled = n > 0;

        BatchDeleteButton.Visibility = _batchMode ? Visibility.Visible : Visibility.Collapsed;
        BatchDeleteButton.Content = InTrash ? "彻底删除" : "删除";
        BatchDeleteButton.IsEnabled = n > 0;

        BatchDoneButton.Visibility = _batchMode ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>批量移动到同一个文件夹。</summary>
    private async void BatchMove_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedEntries();
        if (targets.Count == 0) return;

        var (ok, folder) = await PickFolderAsync($"移动 {targets.Count} 本笔记", "");
        if (!ok) return;

        NoteLibrary.Current.MoveManyToFolder(targets, folder);

        _batchMode = false;
        _batchSelected.Clear();
        RefreshLibraryUi();
    }

    /// <summary>批量删除：回收站里是彻底删除（先确认），别处是移进回收站。</summary>
    private async void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedEntries();
        if (targets.Count == 0) return;

        if (InTrash)
        {
            var dialog = new FocusDialog
            {
                Title = "彻底删除",
                Content = $"选中的 {targets.Count} 本笔记会被彻底删除，无法恢复。",
                PrimaryButtonText = "彻底删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot
            };

            StyleDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            NoteLibrary.Current.DeleteForeverMany(targets);
        }
        else
        {
            // 进回收站可以还原，所以不拦一道确认框
            NoteLibrary.Current.MoveManyToTrash(targets);
        }

        _batchMode = false;
        _batchSelected.Clear();
        RefreshLibraryUi();
    }

    /// <summary>一键清空回收站（只在回收站视图出现）。</summary>
    private async void EmptyTrash_Click(object sender, RoutedEventArgs e)
    {
        var count = NoteLibrary.Current.Notes.Count(x => x.Trashed);
        if (count == 0) return;

        var dialog = new FocusDialog
        {
            Title = "清空回收站",
            Content = $"回收站里的 {count} 本笔记会被彻底删除，笔记内容和批注都无法恢复。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var removed = NoteLibrary.Current.EmptyTrash();
        InkProbe.Log($"EMPTY-TRASH removed={removed}");

        ExitBatchMode();
        RefreshLibraryUi();
    }

    // ==================== 自检：文件夹折叠状态落盘 / 恢复（0.9.78） ====================

    /// <summary>
    /// 用 <c>FOCUSNOTE_FOLDER_PROBE=write</c> 跑一次、再用 <c>read</c> 跑一次，验证
    /// 「折叠状态写进 settings.json，重启后原样恢复」这条链路。
    ///
    /// <para>
    /// 分两次进程是有意的：同一个进程里读回来的永远是内存里那份，测不出落盘。
    /// 判据看日志里 <c>FOLDER-PROBE read</c> 那一行的 <c>childHidden=True</c>——
    /// 它直接调渲染判据，等于「左栏确实把子文件夹收起来了」。
    /// </para>
    /// </summary>
    public async Task FolderCollapseProbeForTestAsync()
    {
        const string parentName = "探针父级";
        const string childName = "探针子级";
        var mode = Environment.GetEnvironmentVariable("FOCUSNOTE_FOLDER_PROBE") ?? "read";

        try
        {
            if (mode == "write")
            {
                var parent = NoteLibrary.Current.CreateFolder("", parentName);
                var child = NoteLibrary.Current.CreateFolder(parent, childName);

                // 走和点箭头完全相同的两条路径：先改内存集合，再落盘，再重建左栏
                _collapsedFolders.Add(parent);
                AppSettings.SetCollapsedFolders(_collapsedFolders);
                RefreshLibraryUi();
                await Task.Delay(400);

                InkProbe.Log($"FOLDER-PROBE write parent={parent} child={child} " +
                             $"saved=[{string.Join("|", AppSettings.CollapsedFolders)}]");
                return;
            }

            await Task.Delay(600);

            var parentPath = NoteLibrary.Current.Folders
                .FirstOrDefault(f => f.EndsWith(parentName, StringComparison.Ordinal)) ?? "";
            var childPath = parentPath.Length == 0 ? "" : parentPath + "/" + childName;

            var restored = _collapsedFolders.Contains(parentPath);
            var childHidden = childPath.Length > 0 && IsInsideCollapsedFolder(childPath);

            InkProbe.Log($"FOLDER-PROBE read folders=[{string.Join("|", NoteLibrary.Current.Folders)}] " +
                         $"collapsed=[{string.Join("|", _collapsedFolders)}] " +
                         $"restored={restored} childHidden={childHidden} " +
                         $"rows={FolderSection.Children.Count}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("FOLDER-PROBE fail " + ex);
        }
    }

}
