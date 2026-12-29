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

        CountAll.Text = notes.Count(n => !n.Trashed && !n.IsExam).ToString();
        CountUnfiled.Text = notes.Count(n => !n.Trashed && !n.IsExam && n.Folder.Length == 0).ToString();
        CountUntagged.Text = notes.Count(n => !n.Trashed && !n.IsExam && n.Tags.Count == 0).ToString();
        CountTrash.Text = notes.Count(n => n.Trashed).ToString();
        CountExams.Text = ExamStore.Papers.Count.ToString();

        // 1.3.0：分类胶囊上的数量（始终按全库统计，不跟着搜索/标签变）
        TabCountAll.Text = notes.Count(n => !n.Trashed && !n.IsExam).ToString();
        TabCountNotes.Text = notes.Count(n => !n.Trashed && !n.IsExam && n.Kind == NoteKind.Note).ToString();
        TabCountPdf.Text = notes.Count(n => !n.Trashed && !n.IsExam && n.Kind == NoteKind.Pdf).ToString();

        UpdateHomeChrome();

        InkProbe.Log("refresh: folders");
        BuildFolderSection();

        InkProbe.Log("refresh: tags");
        BuildTagSection();

        InkProbe.Log("refresh: nav");
        UpdateNavSelection();
        SyncBoardNavHighlights();

        InkProbe.Log("refresh: cards");
        RebuildCards();

        InkProbe.Log("refresh: done");

        ClearStartupFocus();
    }

    /// <summary>
    /// 试卷分析 / HTML 课件这两个独立板块的选中色是代码赋值的；主题一键切换时
    /// 不会自动重取色，所以这里按当前主题和板块开关重新刷一遍，避免深色下字变黑。
    /// </summary>
    private void SyncBoardNavHighlights()
    {
        if (NavAnalysisText is not null && NavAnalysisIcon is not null)
        {
            NavAnalysisText.Foreground = Res(_analysisMode ? "HomeSideAccent" : "HomeSideTextSoft");
            NavAnalysisIcon.Foreground = Res(_analysisMode ? "HomeSideAccent" : "HomeSideMuted");
            NavAnalysis.Background = _analysisMode ? Res("HomeSideActiveBg") : null;
        }

        if (NavCoursewareText is not null && NavCoursewareIcon is not null)
        {
            NavCoursewareText.Foreground = Res(_coursewareMode ? "HomeSideAccent" : "HomeSideTextSoft");
            NavCoursewareIcon.Foreground = Res(_coursewareMode ? "HomeSideAccent" : "HomeSideMuted");
            NavCourseware.Background = _coursewareMode ? Res("HomeSideActiveBg") : null;
        }
    }

    /// <summary>刷新首页顶栏和侧栏底部的状态：版本号。</summary>
    private void UpdateHomeChrome()
    {
        if (HomeVersionText is not null)
        {
            var version = typeof(App).Assembly.GetName().Version;
            HomeVersionText.Text = version is null ? "" : "v" + version.ToString(3);
        }

    }

    /// <summary>
    /// 顶栏搜索框居中：不写死宽度，按可用空间在 160~470 之间收缩，
    /// 窄窗口时也不会顶到最右边的系统窗口按钮。
    /// </summary>
    private void SyncHomeSearchWidth()
    {
        if (SearchShell is null || HomeTopSearchLayer is null) return;

        var available = HomeTopSearchLayer.ActualWidth;
        if (available <= 0) return;

        var width = Math.Clamp(available, 180, 328);
        if (Math.Abs(SearchShell.Width - width) > 0.5)
            SearchShell.Width = width;
    }

    /// <summary>窗口变窄时让搜索框先收窄，把位置留给标题和主按钮；很窄时收起搜索。</summary>
    private void HomeBody_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (HomeTopSearchLayer is null) return;
        var width = e.NewSize.Width;
        if (width <= 0) return;

        if (width < 640)
        {
            HomeTopSearchLayer.Visibility = Visibility.Collapsed;
            return;
        }

        HomeTopSearchLayer.Visibility = Visibility.Visible;
        var desired = Math.Clamp(width - 470, 190, 328);
        if (Math.Abs(HomeTopSearchLayer.Width - desired) > 0.5)
            HomeTopSearchLayer.Width = desired;
        SyncHomeSearchWidth();
    }

    /// <summary>页头：当前筛选下的笔记数量与最近编辑时间。</summary>
    private void UpdateHomeHeader()
    {
        if (HomeCountText is null || HomeSubtitle is null) return;

        var matched = NoteLibrary.Current.Notes
            .Where(n => Matches(n, includeSubfolders: true))
            .ToList();

        var en = L10n.IsEnglish;
        HomeCountText.Text = en ? $"{matched.Count} notes" : matched.Count + " 篇";

        var latest = matched.Count > 0 ? matched.Max(n => n.UpdatedAt) : (DateTime?)null;
        var when = latest is null ? "" : CardText.FriendlyDate(latest.Value);
        var query = _searchText.Trim();
        if (query.Length > 0)
        {
            HomeSubtitle.Text = matched.Count > 0
                ? en ? $"Found {matched.Count} items matching \"{query}\"" : $"找到 {matched.Count} 份与“{query}”相关的资料"
                : L10n.T("没有找到相关资料，换个关键词试试");
        }
        else if (_kindFilter is not null)
        {
            var kind = _kindFilter == NoteKind.Note ? (en ? "note" : "笔记") : "PDF";
            HomeSubtitle.Text = latest is null
                ? en ? $"No {kind} items here yet" : $"这里还没有 {kind} 资料"
                : en ? $"{matched.Count} {kind} items · Last edited {when}" : $"{matched.Count} 份{kind} · 最近编辑 {when}";
        }
        else if (_filter == HomeFilter.All)
        {
            HomeSubtitle.Text = latest is null
                ? L10n.T("还没有笔记，点右上角「新建笔记」开始")
                : en ? $"{matched.Count} items · Last edited {when}" : $"{matched.Count} 份资料 · 最近编辑 {when}";
        }
        else if (_filter == HomeFilter.Folder)
        {
            HomeSubtitle.Text = latest is null
                ? L10n.T("这个文件夹还是空的")
                : en ? $"{matched.Count} items · Last edited {when}" : $"{matched.Count} 份资料 · 最近编辑 {when}";
        }
        else if (_filter == HomeFilter.Unfiled)
        {
            HomeSubtitle.Text = en
                ? $"{matched.Count} items waiting to be placed in a folder"
                : $"{matched.Count} 份资料，等待放进合适的文件夹";
        }
        else if (_filter == HomeFilter.Untagged)
        {
            HomeSubtitle.Text = en
                ? $"{matched.Count} items have no tags yet"
                : $"{matched.Count} 份资料尚未添加标签";
        }
        else if (_filter == HomeFilter.Trash)
        {
            HomeSubtitle.Text = matched.Count == 0
                ? L10n.T("回收站是空的")
                : en ? $"{matched.Count} notes in the Recycle Bin" : $"{matched.Count} 份笔记已移入回收站";
        }
        else
        {
            HomeSubtitle.Text = latest is null
                ? en ? $"# {_tagFilter} · No matching items" : $"# {_tagFilter} · 还没有相关资料"
                : en ? $"# {_tagFilter} · {matched.Count} items · Last edited {when}"
                     : $"# {_tagFilter} · {matched.Count} 份资料 · 最近编辑 {when}";
        }
        UpdateHomeTitle();
    }

    private static string HomeGreeting()
    {
        var hour = DateTime.Now.Hour;
        if (L10n.IsEnglish)
        {
            if (hour < 6) return "It's late";
            if (hour < 12) return "Good morning";
            if (hour < 18) return "Good afternoon";
            return "Good evening";
        }
        if (hour < 6) return "夜深了";
        if (hour < 12) return "上午好";
        if (hour < 18) return "下午好";
        return "晚上好";
    }

    /// <summary>
    /// 首页大标题：「{时间段问候}，{欢迎语}」。前半句（夜深了/上午好/下午好/晚上好）始终随时间变，
    /// 自定义只换后半句，留空用「欢迎回来」。
    /// </summary>
    private static string HomeHeadline()
    {
        var tail = AppSettings.HomeGreetingCustom;
        if (L10n.IsEnglish)
            return $"{HomeGreeting()}, {(string.IsNullOrWhiteSpace(tail) ? "Welcome back" : tail)}";
        if (string.IsNullOrWhiteSpace(tail)) tail = "欢迎回来";
        return $"{HomeGreeting()}，{tail}";
    }

    private static string HomeTodayLine()
    {
        var now = DateTime.Now;
        if (L10n.IsEnglish)
        {
            var enDay = now.DayOfWeek switch
            {
                DayOfWeek.Monday => "Monday",
                DayOfWeek.Tuesday => "Tuesday",
                DayOfWeek.Wednesday => "Wednesday",
                DayOfWeek.Thursday => "Thursday",
                DayOfWeek.Friday => "Friday",
                DayOfWeek.Saturday => "Saturday",
                _ => "Sunday"
            };
            return $"{now.ToString("MMMM d", System.Globalization.CultureInfo.InvariantCulture)} · {enDay}";
        }
        var weekday = now.DayOfWeek switch
        {
            DayOfWeek.Monday => "星期一",
            DayOfWeek.Tuesday => "星期二",
            DayOfWeek.Wednesday => "星期三",
            DayOfWeek.Thursday => "星期四",
            DayOfWeek.Friday => "星期五",
            DayOfWeek.Saturday => "星期六",
            _ => "星期日"
        };
        return $"{now.Month}月{now.Day}日 · {weekday}";
    }

    /// <summary>标题跟随当前层级：全部笔记是随时间变化的问候语，文件夹里露出返回按钮。</summary>
    private void UpdateHomeTitle()
    {
        if (SectionTitle is null || HomeBackButton is null || HomeEyebrow is null) return;

        var inFolder = _filter == HomeFilter.Folder && _folderFilter.Length > 0;
        HomeBackButton.Visibility = inFolder && _searchText.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        var lib = L10n.IsEnglish ? "Library" : "资料库";
        var scope = _filter switch
        {
            HomeFilter.Folder when _folderFilter.Length > 0 => _folderFilter.Replace("/", " / "),
            HomeFilter.Unfiled => L10n.T("未分类"),
            HomeFilter.Untagged => L10n.T("未标签"),
            HomeFilter.Trash => L10n.T("回收站"),
            HomeFilter.Tag when _tagFilter.Length > 0 => "# " + _tagFilter,
            _ => ""
        };

        if (_searchText.Length > 0)
        {
            HomeEyebrow.Text = scope.Length > 0
                ? L10n.IsEnglish ? $"{lib} / {scope} / Search" : $"资料库 / {scope} / 搜索"
                : L10n.IsEnglish ? $"{lib} / Search" : "资料库 / 搜索";
            SectionTitle.Text = L10n.T("搜索结果");
            return;
        }

        if (inFolder)
        {
            HomeEyebrow.Text = $"{lib} / " + scope;
            SectionTitle.Text = NoteLibrary.NameOf(_folderFilter);
            return;
        }

        if (_filter == HomeFilter.All)
        {
            HomeEyebrow.Text = HomeTodayLine();
            SectionTitle.Text = HomeHeadline();
            return;
        }

        HomeEyebrow.Text = $"{lib} / " + scope;
        SectionTitle.Text = _filter switch
        {
            HomeFilter.Unfiled => L10n.T("未分类"),
            HomeFilter.Untagged => L10n.T("未标签"),
            HomeFilter.Trash => L10n.T("回收站"),
            HomeFilter.Tag when _tagFilter.Length > 0 => "# " + _tagFilter,
            _ => L10n.T("全部笔记")
        };
    }

    private void HomeBack_Click(object sender, RoutedEventArgs e)
    {
        if (_filter == HomeFilter.Folder && _folderFilter.Length > 0)
            NavigateToFolder(NoteLibrary.ParentOf(_folderFilter));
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

    /// <summary>首页「排序」的弹出菜单（同样必须留引用）。</summary>
    private MenuFlyout? _homeSortMenu;

    /// <summary>侧栏「新建笔记」菜单（新建 / 导入 PDF）。</summary>
    private MenuFlyout? _navNewNoteMenu;

    /// <summary>当前卡片区第一格的「新建」入口；批量选择时先把它们藏起来。</summary>
    private Views.NewNoteCard? _newNoteCard;
    private Views.NewNoteRow? _newNoteRow;

    /// <summary>「继续上次」主卡；只在默认首页的封面视图出现。</summary>
    private Views.HomeResumeCard? _resumeCard;

    /// <summary>左栏使用的 UI 字体（与右侧卡片标题一致，见 Tokens.xaml）。</summary>
    private static FontFamily SidebarFace =>
        (FontFamily)Application.Current.Resources["SidebarFont"];

    private void BuildFolderSection()
    {
        FolderSection.Children.Clear();

        // 1.2.5：按 Folders 里存的顺序渲染。这个顺序由「文件夹菜单 → 上移/下移」调整，
        // 落盘在 folders.json，重启后照旧。NoteLibrary.MoveFolder 保证父永远在子前面。
        var all = NoteLibrary.Current.Folders.ToList();

        if (all.Count == 0)
        {
            FolderSection.Children.Add(new TextBlock
            {
                Text = "暂无文件夹，点右上角 + 新建",
                FontFamily = SidebarFace,
                FontSize = 13.5,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(34, 6, 12, 6)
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
        var isRootLevel = depth == 0;
        var count = CountInFolder(path);

        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var row = new Grid
        {
            Height = isRootLevel ? 36 : 32,
            Tag = path,
            Background = transparent
        };

        var bg = new Border
        {
            CornerRadius = new CornerRadius(isRootLevel ? 9 : 8),
            Background = selected ? Res("HomeSideActiveBg") : transparent
        };
        row.Children.Add(bg);

        if (selected)
        {
            row.Children.Add(new Border
            {
                Width = 3,
                Height = isRootLevel ? 16 : 14,
                CornerRadius = new CornerRadius(2),
                Background = Res("HomeSideAccent"),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            });
        }

        if (!isRootLevel)
        {
            // 子文件夹左侧的一条细树干，提醒它们属于上面那一夹
            row.Children.Add(new Border
            {
                Width = 1,
                Background = Res("HomeSideDivider"),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(17 + (depth - 1) * 14, 0, 0, 0),
                IsHitTestVisible = false
            });
        }

        var content = new Grid
        {
            Padding = new Thickness(isRootLevel ? 2 : 30 + (depth - 1) * 14, 0, 4, 0)
        };
        row.Children.Add(content);

        TextBlock label;
        TextBlock counter;

        if (isRootLevel)
        {
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var arrow = new Button
            {
                Width = 22,
                Height = 28,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = transparent,
                Style = (Style)Application.Current.Resources["HomeSideIconButton"],
                IsTabStop = false,
                Visibility = hasChildren ? Visibility.Visible : Visibility.Collapsed,
                Content = new TextBlock
                {
                    Text = collapsed ? "\u25B8" : "\u25BE",
                    FontSize = 12,
                    FontFamily = new FontFamily("Segoe UI Symbol"),
                    Foreground = Res("HomeSideDim"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            arrow.Click += (_, _) =>
            {
                if (!_collapsedFolders.Remove(path)) _collapsedFolders.Add(path);
                AppSettings.SetCollapsedFolders(_collapsedFolders);
                DispatcherQueue.TryEnqueue(BuildFolderSection);
            };
            arrow.Tapped += (_, e) => e.Handled = true;
            Grid.SetColumn(arrow, 0);
            content.Children.Add(arrow);

            var folderColor = FolderColors.Find(NoteLibrary.Current.GetFolderColorKey(path)).Color;
            var icon = new FontIcon
            {
                Glyph = "\uF419",
                FontSize = 17,
                FontFamily = IconFace,
                Foreground = new SolidColorBrush(folderColor),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 1);
            content.Children.Add(icon);

            label = new TextBlock
            {
                Text = NoteLibrary.NameOf(path),
                FontFamily = SidebarFace,
                FontSize = 13.2,
                FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                Foreground = Res(selected ? "HomeSideText" : "HomeSideTextSoft"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(label, 2);
            content.Children.Add(label);

            counter = new TextBlock
            {
                Text = count > 0 ? count.ToString() : "",
                FontSize = 11.5,
                Foreground = Res(selected ? "HomeSideAccent" : "HomeSideDim"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(counter, 3);
            content.Children.Add(counter);
        }
        else
        {
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            label = new TextBlock
            {
                Text = NoteLibrary.NameOf(path),
                FontFamily = SidebarFace,
                FontSize = 12.6,
                FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                Foreground = Res(selected ? "HomeSideText" : "HomeSideMuted"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                CharacterSpacing = 15
            };
            Grid.SetColumn(label, 0);
            content.Children.Add(label);

            counter = new TextBlock
            {
                Text = count > 0 ? count.ToString() : "",
                FontSize = 11.5,
                Foreground = Res(selected ? "HomeSideAccent" : "HomeSideDim"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            Grid.SetColumn(counter, 1);
            content.Children.Add(counter);
        }

        row.ContextFlyout = BuildFolderMenu(path);
        ToolTipService.SetToolTip(row, $"{NoteLibrary.NameOf(path)} · 右键或长按管理");

        row.PointerEntered += (_, _) =>
        {
            if (!selected) bg.Background = Res("HomeSideHoverBg");
        };
        row.PointerExited += (_, _) =>
        {
            bg.Background = selected ? Res("HomeSideActiveBg") : transparent;
        };

        row.Tapped += (_, e) =>
        {
            e.Handled = true;
            // 重建会 Clear 掉这一行，等这次事件走完再导航
            DispatcherQueue.TryEnqueue(() => NavigateToFolder(path));
        };

        return row;
    }

    /// <summary>某一层里 path 是否还能往上/往下挪（决定菜单项要不要置灰）。</summary>
    private static bool CanMoveFolder(string path, bool up)
    {
        var parent = NoteLibrary.ParentOf(path);
        var siblings = NoteLibrary.Current.Folders
            .Where(f => NoteLibrary.ParentOf(f) == parent).ToList();
        var i = siblings.IndexOf(path);
        return i >= 0 && (up ? i > 0 : i < siblings.Count - 1);
    }

    /// <summary>
    /// 文件夹菜单「上移 / 下移」。改完整个左栏 + 卡片区一起重建；
    /// 重建会 Clear 掉当前行，所以排进队列等这次点击收尾后再做（同上，防闪退）。
    /// </summary>
    private void ReorderFolderFromMenu(string path, bool up)
    {
        InkProbe.Log($"FOLDER-ORDER menu click {(up ? "up" : "down")} {path} can={CanMoveFolder(path, up)}");
        if (!NoteLibrary.Current.MoveFolder(path, up)) return;
        DispatcherQueue.TryEnqueue(RefreshLibraryUi);
    }

    /// <summary>左栏文件夹行「⋯」菜单里的排序两项。</summary>
    private void AddFolderOrderMenuItems(MenuFlyout flyout, string path)
    {
        var up = new MenuFlyoutItem
        {
            Text = "上移",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0),
            IsEnabled = CanMoveFolder(path, up: true)
        };
        up.Click += (_, _) => ReorderFolderFromMenu(path, up: true);
        flyout.Items.Add(up);

        var down = new MenuFlyoutItem
        {
            Text = "下移",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0),
            IsEnabled = CanMoveFolder(path, up: false)
        };
        down.Click += (_, _) => ReorderFolderFromMenu(path, up: false);
        flyout.Items.Add(down);

        flyout.Items.Add(new MenuFlyoutSeparator());
    }

    private MenuFlyout BuildFolderMenu(string path)
    {
        var flyout = new MenuFlyout();
        AddFolderOrderMenuItems(flyout, path);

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

        var colorMenu = new MenuFlyoutSubItem { Text = "文件夹颜色" };
        var currentColor = NoteLibrary.Current.GetFolderColorKey(path);
        foreach (var option in FolderColors.Palette)
        {
            var colorItem = new MenuFlyoutItem
            {
                Text = (string.Equals(option.Key, currentColor, StringComparison.OrdinalIgnoreCase) ? "✓ " : "")
                       + option.Name,
                MinHeight = 40,
                Padding = new Thickness(12, 0, 24, 0),
                Icon = new FontIcon
                {
                    Glyph = "\u25CF",
                    FontFamily = new FontFamily("Segoe UI Symbol"),
                    Foreground = new SolidColorBrush(option.Color)
                }
            };
            var key = option.Key;
            colorItem.Click += (_, _) => SetFolderColor(path, key);
            colorMenu.Items.Add(colorItem);
        }
        flyout.Items.Add(colorMenu);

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

    private void SetFolderColor(string path, string key)
    {
        NoteLibrary.Current.SetFolderColor(path, key);
        DispatcherQueue.TryEnqueue(RefreshLibraryUi);
    }

    /// <summary>统一的小输入框对话框。返回 null 表示用户取消或输入为空。</summary>
    private async Task<string?> PromptTextAsync(string title, string initial, string placeholder,
        string subtitle = "", string hint = "", string info = "", string primary = "确定")
    {
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = placeholder,
            SelectionStart = initial.Length,
            MinHeight = 42,
            FontSize = 14,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var countText = new TextBlock
        {
            Text = $"{initial.Length} / 60",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        box.TextChanged += (_, _) => countText.Text = $"{box.Text.Length} / 60";

        var labelRow = new Grid();
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        labelRow.Children.Add(new TextBlock
        {
            Text = placeholder,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(countText, 1);
        labelRow.Children.Add(countText);

        var body = new StackPanel { Width = 406, Spacing = 6 };
        body.Children.Add(labelRow);
        body.Children.Add(box);
        if (!string.IsNullOrEmpty(hint))
        {
            body.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11.5,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap
            });
        }
        if (!string.IsNullOrEmpty(info))
        {
            var noteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            noteRow.Children.Add(new TextBlock
            {
                Text = "ⓘ",
                FontFamily = new FontFamily("Segoe UI Symbol"),
                FontSize = 14,
                Foreground = Res("Accent"),
                VerticalAlignment = VerticalAlignment.Top
            });
            noteRow.Children.Add(new TextBlock
            {
                Text = info,
                FontSize = 12,
                Foreground = Res("TextSecondary"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 360
            });
            body.Children.Add(new Border
            {
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(11, 10, 11, 10),
                CornerRadius = new CornerRadius(11),
                Background = Res("AccentFaint"),
                Child = noteRow
            });
        }

        var dialog = new FocusDialog
        {
            Title = title,
            Subtitle = subtitle,
            Content = body,
            PrimaryButtonText = primary,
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

    // ==================== 弹窗系统 2.0：确认框 / 危险确认共用件 ====================

    /// <summary>危险确认里的「对象卡片」：图标 + 名称 + 一行元信息。</summary>
    private Border ConfirmItemCard(string title, string meta, string glyph = "\uF56C")
    {
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontFamily = IconFace,
            FontSize = 17,
            Foreground = Res("AccentDeep"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var iconHost = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(10),
            Background = Res("AccentSoft"),
            Child = icon
        };
        var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrEmpty(meta))
        {
            texts.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 11.5,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap
            });
        }
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(iconHost);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        return new Border
        {
            Padding = new Thickness(10, 10, 12, 10),
            CornerRadius = new CornerRadius(12),
            Background = Res("HoverBg"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    /// <summary>危险提示条：浅红底 + 感叹号 + 「删除后无法恢复。」加粗。</summary>
    private Border ConfirmDangerNote(string bold, string rest)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock
        {
            Text = "⚠",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = Res("DangerSoftText"),
            VerticalAlignment = VerticalAlignment.Top
        });
        var text = new TextBlock
        {
            FontSize = 12,
            Foreground = Res("DangerSoftText"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 344
        };
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = bold,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = rest });
        row.Children.Add(text);
        return new Border
        {
            Padding = new Thickness(11, 10, 11, 10),
            CornerRadius = new CornerRadius(11),
            Background = Res("DangerSoftBg"),
            Child = row
        };
    }

    private StackPanel ConfirmBody(string title, string meta, string glyph, string bold, string rest)
    {
        var panel = new StackPanel { Width = 386, Spacing = 12 };
        panel.Children.Add(ConfirmItemCard(title, meta, glyph));
        panel.Children.Add(ConfirmDangerNote(bold, rest));
        return panel;
    }

    private async Task<bool> ShowDangerConfirmAsync(string title, FrameworkElement content,
        string primaryText, string footerHint = "")
    {
        var dialog = new FocusDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primaryText,
            PrimaryButtonIcon = "\uF34D",
            FooterHint = footerHint,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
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
        var folderNotes = NoteLibrary.Current.Notes
            .Count(n => n.Folder == path || n.Folder.StartsWith(path + "/", StringComparison.Ordinal));
        var subFolders = NoteLibrary.Current.Folders
            .Count(f => f.StartsWith(path + "/", StringComparison.Ordinal));
        var folderBody = new StackPanel { Width = 386, Spacing = 12 };
        folderBody.Children.Add(ConfirmItemCard(path.Replace("/", " / "),
            $"{folderNotes} 篇笔记 · {subFolders} 个子文件夹", "\uF419"));
        var folderMsg = new TextBlock
        {
            FontSize = 13,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        };
        folderMsg.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "删除后，" });
        folderMsg.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = "文件夹和子文件夹",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        });
        folderMsg.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "会被移除；里面的笔记会移到上一级目录，" });
        folderMsg.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = "不会丢失",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        });
        folderMsg.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "。" });
        folderBody.Children.Add(folderMsg);
        if (!await ShowDangerConfirmAsync("删除文件夹", folderBody, "删除文件夹")) return;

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

        var tags = NoteLibrary.Current.GetTagUsage();

        TagHint.Visibility = Visibility.Collapsed; // 空的「暂无标签」小字会把标签区顶到折叠线下面；入口本身已写在「标签 +」标题行

        foreach (var (name, count) in tags)
            TagSection.Children.Add(BuildTagChip(name, count, TagColorOf(name)));
    }

    /// <summary>标签芯片的圆点颜色（只做区分，不承载语义）。</summary>
    private static readonly Color[] TagDotColors =
    [
        Color.FromArgb(0xFF, 0x62, 0x56, 0xE8),
        Color.FromArgb(0xFF, 0x0E, 0x9B, 0xB5),
        Color.FromArgb(0xFF, 0xE0, 0x8A, 0x3C),
        Color.FromArgb(0xFF, 0x3E, 0x8E, 0x5B),
        Color.FromArgb(0xFF, 0xD9, 0x50, 0x43)
    ];

    /// <summary>标签颜色按名称稳定生成，增删其它标签时不会整片变色。</summary>
    private static Color TagColorOf(string tag)
    {
        uint hash = 2166136261;
        foreach (var ch in tag)
        {
            hash ^= ch;
            hash *= 16777619;
        }
        return TagDotColors[(int)(hash % (uint)TagDotColors.Length)];
    }

    /// <summary>左栏的标签芯片（1.3.0）：点一下按标签筛选笔记。</summary>
    private Button BuildTagChip(string tag, int count, Color dotColor)
    {
        var selected = _filter == HomeFilter.Tag
                       && string.Equals(_tagFilter, tag, StringComparison.OrdinalIgnoreCase);

        var label = new TextBlock
        {
            Text = "#" + tag,
            FontFamily = SidebarFace,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var counter = new TextBlock
        {
            Text = count.ToString(),
            FontSize = 10.5,
            Foreground = Res("HomeSideDim"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(dotColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        Grid.SetColumn(dot, 0);
        Grid.SetColumn(label, 1);
        Grid.SetColumn(counter, 2);
        grid.Children.Add(dot);
        grid.Children.Add(label);
        grid.Children.Add(counter);

        var button = new Button
        {
            Style = (Style)Application.Current.Resources["HomeTagChipButton"],
            Background = selected ? Res("HomeSideActiveBg") : Res("HomeSideHoverBg"),
            BorderBrush = selected ? Res("HomeSideAccent") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = selected ? Res("HomeSideAccent") : Res("HomeSideMuted"),
            Tag = "tag:" + tag,
            Content = grid
        };
        button.Click += Nav_Click;
        AutomationProperties.SetName(button, "#" + tag);
        label.Foreground = selected ? Res("HomeSideAccent") : Res("HomeSideMuted");

        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem
        {
            Text = "重命名标签…",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0)
        };
        rename.Click += (_, _) => _ = RenameTagAsync(tag);
        menu.Items.Add(rename);

        var delete = new MenuFlyoutItem
        {
            Text = "删除标签",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0),
            Foreground = Res("DangerText")
        };
        delete.Click += (_, _) => _ = DeleteTagAsync(tag);
        menu.Items.Add(delete);
        button.ContextFlyout = menu;
        ToolTipService.SetToolTip(button, $"#{tag} · 右键或长按可重命名 / 删除");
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
            // 1.3.0：标签筛选接上了（此前只改标题、卡片不变）
            _filter = HomeFilter.Tag;
            _tagFilter = tag["tag:".Length..];
            _folderFilter = "";
            SectionTitle.Text = "# " + _tagFilter;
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
        var accents = new List<(Button Btn, string Tag)>
        {
            (NavAll, "all"), (NavUnfiled, "unfiled"),
            (NavUntagged, "untagged"), (NavTrash, "trash")
        };

        foreach (var (btn, tag) in accents)
        {
            var selected = !_analysisMode && !_coursewareMode && tag switch
            {
                "unfiled" => _filter == HomeFilter.Unfiled,
                "untagged" => _filter == HomeFilter.Untagged,
                "trash" => _filter == HomeFilter.Trash,
                _ => _filter == HomeFilter.All
            };
            btn.Background = selected ? Res("HomeSideActiveBg") : null;
            ApplyNavItemForeground(btn, selected);
        }

        // 文件夹行的选中态在 BuildFolderRow 里按当前筛选算，这里不用再管
    }

    /// <summary>导航项选中时图标和文字一起换成主色（图标 / 计数也一起照顾到）。</summary>
    private void ApplyNavItemForeground(Button button, bool selected)
    {
        if (button.Content is not Grid grid) return;
        var minor = button.Name is "NavUnfiled" or "NavUntagged" or "NavTrash";

        foreach (var child in grid.Children)
        {
            switch (child)
            {
                case Border { Tag: "active-mark" } mark:
                    mark.Opacity = selected ? 1 : 0;
                    break;
                case FontIcon icon:
                    icon.Foreground = Res(selected ? "HomeSideAccent" : "HomeSideMuted");
                    break;
                case TextBlock text:
                    text.Foreground = text.FontSize < 14
                        ? Res(selected ? "HomeSideAccent" : "HomeSideDim")
                        : Res(selected ? "HomeSideText" : (minor ? "HomeSideMuted" : "HomeSideTextSoft"));
                    break;
            }
        }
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

        // 搜索同时匹配标题、标签和文件夹（标签允许输入 #物理 或 物理）
        if (_searchText.Length > 0)
        {
            var query = _searchText.Trim();
            var tagQuery = query.TrimStart('#');
            var hit = entry.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                      || (tagQuery.Length > 0 && entry.Tags.Any(t =>
                          t.IndexOf(tagQuery, StringComparison.OrdinalIgnoreCase) >= 0))
                      || (entry.Folder.Length > 0
                          && entry.Folder.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!hit) return false;
        }

        return _filter switch
        {
            HomeFilter.Unfiled => entry.Folder.Length == 0,
            HomeFilter.Untagged => entry.Tags.Count == 0,
            HomeFilter.Tag => entry.Tags.Any(t =>
                string.Equals(t, _tagFilter, StringComparison.OrdinalIgnoreCase)),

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

        // 每敲一个字就重建整个卡片区太重；等用户停手 160ms 再过滤。
        if (_searchDebounce is null)
        {
            _searchDebounce = DispatcherQueue.CreateTimer();
            _searchDebounce.Interval = TimeSpan.FromMilliseconds(160);
            _searchDebounce.IsRepeating = false;
            _searchDebounce.Tick += (_, _) =>
            {
                _searchDebounce?.Stop();
                RebuildCards();
            };
        }
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private DispatcherQueueTimer? _searchDebounce;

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
        SearchShell.Background = Res("HomeRowHoverBg");
        SearchShell.BorderBrush = Res("Accent");
    }

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e) => ResetSearchShellVisual();

    /// <summary>把搜索框外观复位到未聚焦：灰底 + 无描边。</summary>
    private void ResetSearchShellVisual()
    {
        if (SearchShell is null) return;
        SearchShell.Background = Res("HomeSearchBg");
        SearchShell.BorderBrush = Res("HomeSearchBorder");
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
        _newNoteCard = null;
        _newNoteRow = null;
        _resumeCard = null;

        // 2026-11-23：卡片区上方面包屑已删除，不再重建 PathBar。

        var isList = _homeViewIsList;

        CardHost.FixedItemWidth = 0;

        // 「继续上次」只出现在封面视图的默认首页（全部笔记 + 最近编辑 + 无搜索 / 分类筛选）。
        // 优先用最近打开过的笔记；没有记录（或已被删）时退回最近编辑的手写笔记。
        string? resumeId = null;
        if (!isList && _homeSort == HomeSort.Recent && _kindFilter is null
            && _searchText.Length == 0 && _filter == HomeFilter.All)
        {
            var pool = NoteLibrary.Current.Notes
                .Where(n => Matches(n, includeSubfolders: true))
                .ToList();
            var resume = PickResumeEntry(pool);
            if (resume is not null)
            {
                var hero = new Views.HomeResumeCard();
                hero.Bind(resume);
                hero.Open += e => _ = OpenEntryAsync(e);
                _resumeCard = hero;
                resumeId = resume.Id;
                CardHost.Children.Add(hero);
            }
        }

        // 只给当前视图建控件。以前不管显示的是哪套都同时建完网格和列表两套，
        // 切一次视图/搜索一次就要双倍构建与常驻内存。另一套在真正切过去时懒建。
        var shown = isList
            ? BuildContent(RowList, _rowsById, coverStyle: false)
            : BuildContent(CardHost, _cardsById, coverStyle: true, excludeId: resumeId);
        _coverViewBuilt = !isList;
        _listViewBuilt = isList;
        _homeViewUiStarted = true;

        // 空状态提示：文件夹层说「还没有笔记」，搜索结果说「没搜到」
        _emptyHintShown = shown == 0 && _resumeCard is null;
        EmptyHint.Text = _searchText.Length > 0
            ? L10n.IsEnglish
                ? $"No items containing \"{_searchText}\" found; try another keyword"
                : $"没有找到包含「{_searchText}」的资料，换个关键词试试"
            : AtFolderLevel
                ? L10n.T("这里还没有笔记。点右上角的「新建笔记」，或者把已有笔记移进来。")
                : L10n.T("还没有笔记。点右上角的「新建笔记」开始。");
        EmptyHint.Visibility = _emptyHintShown ? Visibility.Visible : Visibility.Collapsed;

        // 卡片/行都是新建的，批量选择态要重新刷一遍（选择的 Id 集合在重建期间是保留的）
        ApplyBatchState();

        // 老库里的 PDF 没有缩略图，慢慢补；补好一张换一张
        _ = SweepThumbnailsAsync();

        UpdateHomeHeader();
        L10n.Apply(HomeView);   // 重建出的卡片与空态提示同步当前语言
    }

    private static NoteEntry? PickResumeEntry(List<NoteEntry> pool)
    {
        if (pool.Count == 0) return null;

        var lastId = AppSettings.LastOpenedId;
        if (lastId.Length > 0)
        {
            var last = pool.FirstOrDefault(n => n.Id == lastId);
            if (last is not null) return last;
        }

        // 没有「最近打开」记录时，优先挑最近编辑的手写笔记，而不是扫进来的第一份 PDF。
        return pool.Where(n => n.Kind == NoteKind.Note)
                   .OrderByDescending(n => n.UpdatedAt)
                   .FirstOrDefault()
               ?? pool.OrderByDescending(n => n.UpdatedAt).FirstOrDefault();
    }

    /// <summary>
    /// 往一个容器里填内容（文件夹卡 + 笔记卡），返回「有几个真实条目」。
    ///
    /// <para>
    /// 「全部笔记」根层（非文件夹层）不列文件夹，直接摊开所有笔记的卡片 ——
    /// 文件夹的浏览 / 新建 / 管理全在左栏文件夹树，主区只管展示文件。
    /// 只有点进某个文件夹（文件夹层）时才列当前层的主文件夹 + 直接放在这层的文件；
    /// 子文件夹不在这里出现，要点进去才看得到。
    /// </para>
    /// </summary>
    private int BuildContent(CardGridPanel host, Dictionary<string, IBatchCard> index,
        bool coverStyle, string? excludeId = null)
    {
        if (!AtFolderLevel)
        {
            return BuildNoteCards(host, index, includeSubfolders: true, coverStyle, excludeId);
        }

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
            shown += BuildNoteCards(host, index, includeSubfolders: false, coverStyle, excludeId);
            return shown;
        }

        if (subfolders.Count == 0)
        {
            // 还没有任何文件夹：直接显示笔记，别让首页空着
            shown += BuildNoteCards(host, index, includeSubfolders: true, coverStyle, excludeId);
        }
        else if (NoteLibrary.Current.Notes.Count(n => !n.Trashed && !n.IsExam && n.Folder.Length == 0) > 0)
        {
            AddFolderCard(host, "", "未分类", coverStyle);
            shown++;
        }

        return shown;
    }

    /// <summary>卡片区第一格的「新建」：封面视图是虚线卡，列表视图是虚线行。</summary>
    private void AddNewNoteEntry(CardGridPanel host, bool coverStyle)
    {
        if (coverStyle)
        {
            var card = new Views.NewNoteCard();
            card.NewNote += () => ShowNewNoteMenu(card);
            _newNoteCard = card;
            host.Children.Add(card);
        }
        else
        {
            var row = new Views.NewNoteRow();
            row.NewNote += () => ShowNewNoteMenu(row);
            _newNoteRow = row;
            host.Children.Add(row);
        }
    }

    /// <summary>
    /// 当前层的直接子文件夹，按用户在首页调好的顺序（folders.json 里的先后顺序）。
    /// </summary>
    private static List<string> Subfolders(string path)
        => NoteLibrary.Current.Folders
            .Where(f => NoteLibrary.ParentOf(f) == path)
            .ToList();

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
        // 拿最近更新的四本笔记本身做 2×2 拼贴：这样每格能正确显示真实封面 / 首页缩略图，
        // 而不是只看兜底纯色。
        var samples = inside.OrderByDescending(n => n.UpdatedAt).Take(4).ToList();

        // 点卡进下一层。必须排进队列：重建会把这一次点击的卡片从树上摘掉，
        // 在事件回调里直接重建，WinUI 3 收尾时会踩到已释放的对象（无日志闪退）。
        Action<string> open = p => DispatcherQueue.TryEnqueue(() =>
        {
            if (p.Length == 0) ShowUnfiled();
            else NavigateToFolder(p);
        });

        // 1.2.5：「未分类」是虚拟卡，不参与排序；真实文件夹按同级位置决定能否上/下移
        var canUp = path.Length > 0 && CanMoveFolder(path, up: true);
        var canDown = path.Length > 0 && CanMoveFolder(path, up: false);

        if (coverStyle)
        {
            var big = new Views.FolderCoverCard();
            big.Bind(path, name, count, latest, samples, canUp, canDown);
            big.Open += open;

            if (path.Length > 0)
            {
                big.NewChild += p => _ = CreateSubfolderAsync(p);
                big.Rename += p => _ = RenameFolderAsync(p);
                big.Delete += p => _ = DeleteFolderAsync(p);
                big.MoveUp += p => ReorderFolderFromMenu(p, up: true);
                big.MoveDown += p => ReorderFolderFromMenu(p, up: false);
            }

            host.Children.Add(big);
            return;
        }

        var card = new Views.FolderCard();
        card.Bind(path, name, count, latest, samples, canUp, canDown);
        card.Open += open;

        // 「未分类」是虚拟文件夹，没有子文件夹 / 改名 / 删除可谈
        if (path.Length > 0)
        {
            card.NewChild += p => _ = CreateSubfolderAsync(p);
            card.Rename += p => _ = RenameFolderAsync(p);
            card.Delete += p => _ = DeleteFolderAsync(p);
            card.MoveUp += p => ReorderFolderFromMenu(p, up: true);
            card.MoveDown += p => ReorderFolderFromMenu(p, up: false);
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
        bool coverStyle,
        string? excludeId = null)
    {
        var items = NoteLibrary.Current.Notes
            .Where(n => Matches(n, includeSubfolders))
            .ToList();

        items = _homeSort switch
        {
            HomeSort.Name => items
                .OrderBy(n => n.Title, StringComparer.CurrentCulture)
                .ThenByDescending(n => n.UpdatedAt)
                .ToList(),
            HomeSort.Created => items
                .OrderByDescending(n => n.CreatedAt)
                .ToList(),
            _ => items
                .OrderByDescending(n => n.UpdatedAt)
                .ToList()
        };

        foreach (var entry in items)
        {
            if (excludeId is not null && entry.Id == excludeId) continue;

            IBatchCard card = coverStyle ? new Views.NoteCoverCard() : new NoteCard();
            card.Bind(entry);

            card.Open += e => _ = OpenEntryAsync(e);
            card.Rename += OnRenameRequested;
            card.Tag += OnTagRequested;
            card.ChangeCover += OnChangeCoverRequested;
            card.Move += OnMoveRequested;
            card.Duplicate += OnDuplicateRequested;
            card.History += OnHistoryRequested;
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

    /// <summary>首页当前显示的卡，按笔记 Id 索引（只建当前那一套视图）。</summary>
    private readonly Dictionary<string, IBatchCard> _cardsById = [];

    /// <summary>列表视图的卡（也是横条卡），按笔记 Id 索引。</summary>
    private readonly Dictionary<string, IBatchCard> _rowsById = [];

    /// <summary>当前是不是列表视图，以及两套卡片树各自是否已构建（按需懒建）。</summary>
    private bool _homeViewIsList;
    private bool _coverViewBuilt;
    private bool _listViewBuilt;
    private bool _homeViewUiStarted;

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
            var host = _homeViewIsList ? (Panel)RowList : CardHost;
            var pending = host.Children
                .OfType<Views.IBatchCard>()
                .Select(c => c.Entry)
                .Where(e => e is not null && (e.ThumbPath is not { } p || !File.Exists(p)))
                // 手选封面（纯色或照片）的卡不看缩略图，别为它白渲染一张
                .Where(e => e!.CoverId < 0)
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

    private async void OnTagRequested(NoteEntry entry) => await EditTagsAsync(entry);

    /// <summary>首页卡片菜单和编辑页标签按钮共用的标签编辑入口。</summary>
    private async Task EditTagsAsync(NoteEntry entry)
    {
        var tags = await Views.TagPicker.ShowAsync(Root.XamlRoot, entry);
        if (tags is null) return;

        NoteLibrary.Current.SetTags(entry, tags);
        RefreshLibraryUi();
        UpdateEditorTagButton();
    }

    /// <summary>编辑页标签按钮上的文字和提示：显示当前笔记的标签数。</summary>
    private void UpdateEditorTagButton()
    {
        if (EditorTagButton is null || EditorTagCountText is null) return;

        var tags = _active?.Entry.Tags ?? [];
        EditorTagCountText.Text = tags.Count == 0 ? "标签" : $"标签 {tags.Count}";
        var tip = tags.Count == 0
            ? "给当前笔记添加标签"
            : "当前标签：" + string.Join("、", tags.Select(t => "#" + t));
        ToolTipService.SetToolTip(EditorTagButton, tip);
        AutomationProperties.SetName(EditorTagButton,
            tags.Count == 0 ? "添加标签" : $"编辑标签，当前 {tags.Count} 个");
    }

    private async void EditorTagButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;
        await EditTagsAsync(_active.Entry);
    }

    private async Task RenameTagAsync(string oldTag)
    {
        var name = await PromptTextAsync("重命名标签", oldTag, "标签名称");
        if (name is null) return;

        var target = NoteLibrary.NormalizeTag(name);
        if (target.Length == 0
            || string.Equals(target, oldTag, StringComparison.OrdinalIgnoreCase))
            return;

        var exists = NoteLibrary.Current.GetTagUsage()
            .Any(t => string.Equals(t.Name, target, StringComparison.OrdinalIgnoreCase));
        if (exists)
        {
            var merge = new FocusDialog
            {
                Title = "合并标签",
                Content = $"已经存在「#{target}」。继续会把「#{oldTag}」合并到它里面，笔记不会丢失。",
                PrimaryButtonText = "合并",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(merge);
            if (await merge.ShowAsync() != ContentDialogResult.Primary) return;
        }

        var changed = NoteLibrary.Current.RenameTag(oldTag, target);
        if (changed == 0) return;

        if (_filter == HomeFilter.Tag
            && string.Equals(_tagFilter, oldTag, StringComparison.OrdinalIgnoreCase))
        {
            _tagFilter = target;
            SectionTitle.Text = "# " + _tagFilter;
        }

        RefreshLibraryUi();
        UpdateEditorTagButton();
    }

    private async Task DeleteTagAsync(string tag)
    {
        var usage = NoteLibrary.Current.GetTagUsage()
            .FirstOrDefault(t => string.Equals(t.Name, tag, StringComparison.OrdinalIgnoreCase));
        if (usage.Name is null || usage.Count == 0) return;

        var dialog = new FocusDialog
        {
            Title = "删除标签",
            Content = $"将从 {usage.Count} 本笔记上移除「#{tag}」标签；笔记本身不会被删除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (NoteLibrary.Current.DeleteTag(tag) == 0) return;

        if (_filter == HomeFilter.Tag
            && string.Equals(_tagFilter, tag, StringComparison.OrdinalIgnoreCase))
        {
            _filter = HomeFilter.All;
            _tagFilter = "";
            SectionTitle.Text = "全部笔记";
        }

        RefreshLibraryUi();
        UpdateEditorTagButton();
    }

    private async void ManageTags_Click(object sender, RoutedEventArgs e) => await ManageTagsAsync();

    /// <summary>左栏标签标题旁的小加号：列出所有标签，可重命名、合并或删除。</summary>
    private async Task ManageTagsAsync()
    {
        var usage = NoteLibrary.Current.GetTagUsage();
        if (usage.Count == 0)
        {
            var empty = new FocusDialog
            {
                Title = "标签",
                Content = new TextBlock
                {
                    Text = "还没有标签。\n\n在笔记卡片的「⋯ → 标签…」，或编辑页右上角的「标签」按钮里给笔记添加第一个标签。",
                    Width = 340,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    Foreground = Res("TextSecondary")
                },
                CloseButtonText = "好",
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(empty);
            await empty.ShowAsync();
            return;
        }

        string? renameTag = null;
        string? deleteTag = null;
        var list = new StackPanel { Spacing = 4, Width = 360 };
        FocusDialog? dialog = null;
        var actionStyle = (Style)Application.Current.Resources["HomeActionButton"];

        foreach (var (name, count) in usage)
        {
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = $"#{name}  ·  {count} 篇",
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Res("TextPrimary")
            });

            var rename = new Button
            {
                Content = "重命名",
                Style = actionStyle,
                FontSize = 11.5,
                Padding = new Thickness(8, 0, 8, 0)
            };
            rename.Click += (_, _) =>
            {
                renameTag = name;
                dialog?.Hide();
            };
            Grid.SetColumn(rename, 1);
            row.Children.Add(rename);

            var delete = new Button
            {
                Content = "删除",
                Style = actionStyle,
                FontSize = 11.5,
                Padding = new Thickness(8, 0, 8, 0),
                Foreground = Res("DangerText")
            };
            delete.Click += (_, _) =>
            {
                deleteTag = name;
                dialog?.Hide();
            };
            Grid.SetColumn(delete, 2);
            row.Children.Add(delete);
            list.Children.Add(row);
        }

        dialog = new FocusDialog
        {
            Title = "管理标签",
            Content = list,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);
        await dialog.ShowAsync();

        if (renameTag is not null)
        {
            await Task.Delay(80);
            await RenameTagAsync(renameTag);
        }
        else if (deleteTag is not null)
        {
            await Task.Delay(80);
            await DeleteTagAsync(deleteTag);
        }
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

    /// <summary>页头主按钮：打开新建 / 导入 PDF 的同一个入口。</summary>
    private void HomeNewButton_Click(object sender, RoutedEventArgs e)
    {
        ShowNewNoteMenu(HomeNewButton);
    }

    /// <summary>卡片区第一格「新建」：点开菜单，新建笔记和导入 PDF 都在这里。</summary>
    private void ShowNewNoteMenu(FrameworkElement anchor)
    {
        var flyout = new MenuFlyout();

        var create = new MenuFlyoutItem
        {
            Text = "新建笔记…",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0),
            Icon = new FontIcon { Glyph = "\uF56F", FontFamily = IconFace }
        };
        create.Click += (_, _) => _ = CreateNoteAndOpenAsync();
        flyout.Items.Add(create);

        var import = new MenuFlyoutItem
        {
            Text = "导入 PDF 批注…",
            MinHeight = 44,
            Padding = new Thickness(12, 0, 24, 0),
            Icon = new FontIcon { Glyph = "\uF3AD", FontFamily = IconFace }
        };
        import.Click += (_, _) => _ = PickAndImportPdfAsync();
        flyout.Items.Add(import);

        // MenuFlyout 只挂在局部变量上会被 GC 静默回收，必须留强引用。
        _navNewNoteMenu = flyout;
        L10n.Localize(flyout);
        flyout.ShowAt(anchor);
    }

    /// <summary>排序菜单：最近编辑 / 创建时间 / 名称。</summary>
    private void HomeSort_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();
        var modes = new (HomeSort Mode, string Text)[]
        {
            (HomeSort.Recent, "最近编辑"),
            (HomeSort.Created, "创建时间"),
            (HomeSort.Name, "按名称排列")
        };

        foreach (var (mode, text) in modes)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = text,
                IsChecked = _homeSort == mode,
                MinHeight = 44,
                Padding = new Thickness(12, 0, 24, 0)
            };
            item.Click += (_, _) =>
            {
                _homeSort = mode;
                HomeSortText.Text = text;
                ExitBatchMode();
                RebuildCards();
            };
            flyout.Items.Add(item);
        }

        _homeSortMenu = flyout;
        L10n.Localize(flyout);
        flyout.ShowAt(HomeSortButton);
    }

    /// <summary>
    /// 首页视图切换（封面卡片 ⇄ 紧凑列表，0.7.0）。
    /// 两套视图现在只建当前显示的那套；切到没建过的那套时按需补建一次。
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

        _homeViewIsList = isList;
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

        // 首次 RebuildCards 还没跑（启动中）时不用急，RefreshLibraryUi 会按当前视图建。
        // 之后切到未建过的那套视图，补建一次；已经建好则只切可见性。
        if (_homeViewUiStarted && !(isList ? _listViewBuilt : _coverViewBuilt))
            RebuildCards();
    }

    /// <summary>左侧导航栏「导入 PDF」：复用首页原有的导入流程。</summary>
    private void NavImportPdf_Click(object sender, RoutedEventArgs e)
    {
        _ = PickAndImportPdfAsync();
    }

    /// <summary>
    /// 新建笔记：紧凑弹窗里一次填好名字、保存位置、纸型（空白/横线/网格）、
    /// 纸色（白/米黄）和封面，确认后才创建进库并打开。
    /// </summary>
    private async Task CreateNoteAndOpenAsync()
    {
        if (!await EnsureCanEditAsync("新建笔记")) return;

        var folder = _filter == HomeFilter.Folder ? _folderFilter : "";

        var content = new NewNoteDialogContent(folder);

        var dialog = new FocusDialog
        {
            Title = "新建笔记",
            Subtitle = "填好名称、纸张与封面，一步开始书写",
            FooterHint = "创建后会直接打开这篇笔记",
            Content = content.Root,
            PrimaryButtonText = "创建并打开",
            PrimaryButtonIcon = "\uF28E",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);

        // 封面选择器现在是「分组 + 四列两行小样」，一屏看全；
        // EnsureVisible 留着兼容窗口被压矮的情况。
        dialog.Opened += (_, _) => Views.CoverPicker.EnsureVisible(content.CoverScroll, content.CoverId);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 0.9.45：弹窗刚关就「首页 → 编辑页」地切过去，两件事挤在同一帧里。
        // 新建笔记那条崩溃（0xC000027B / Microsoft.UI.Xaml.dll，托管层无栈）
        // 的时间线正好对得上：关窗 1ms 后开始 BuildPages，随后闪退。
        // 让出两帧，代价用户感觉不到，换掉一次合成层 fail-fast。
        await LetCompositorSettleAsync();

        var title = content.NameBox.Text.Trim();
        var draftId = NoteLibrary.NextId();
        var entry = NoteLibrary.Current.CreateNote(content.Folder, title.Length > 0 ? title : null,
                                                   content.Paper, content.CoverId, draftId,
                                                   content.Tint);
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
        var title = await PromptTextAsync("重命名笔记", entry.Title, "笔记名称",
            subtitle: "给这篇笔记起一个更好找的名字",
            hint: "名称会同步到首页卡片、标签和导出的 PDF 文件名。",
            info: "重命名不会改变笔记内容、封面和标签，随时可以再次修改。",
            primary: "保存");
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
        var selected = options.Contains(initial) ? initial : "";
        var allNotes = NoteLibrary.Current.Notes.Where(n => !n.Trashed).ToList();

        var body = new StackPanel { Width = 416, Spacing = 10 };
        var search = new TextBox
        {
            PlaceholderText = "搜索文件夹…",
            Height = 42,
            FontSize = 14,
            CornerRadius = new CornerRadius(10)
        };
        body.Children.Add(search);

        var rows = new StackPanel { Spacing = 4 };
        var scroller = new ScrollViewer
        {
            Content = rows,
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        body.Children.Add(scroller);

        var currentLabel = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        void RefreshCurrent() =>
            currentLabel.Text = "当前：" + (selected.Length == 0 ? "未分类" : NoteLibrary.NameOf(selected));

        void RefreshRows()
        {
            rows.Children.Clear();
            var query = (search.Text ?? "").Trim();
            foreach (var path in options)
            {
                var display = path.Length == 0 ? "未分类（不放进文件夹）" : NoteLibrary.NameOf(path);
                if (query.Length > 0 && !display.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                var on = string.Equals(path, selected, StringComparison.Ordinal);
                var depth = path.Length == 0 ? 0 : Math.Max(0, NoteLibrary.DepthOf(path) - 1);
                var count = path.Length == 0
                    ? allNotes.Count(n => string.IsNullOrEmpty(n.Folder))
                    : allNotes.Count(n => n.Folder == path);
                var icon = new FontIcon
                {
                    Glyph = path.Length == 0 ? "\uF13A" : "\uF419",
                    FontFamily = IconFace,
                    FontSize = 15,
                    Foreground = Res(on ? "AccentDeep" : "TextSecondary"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var iconHost = new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(8),
                    Background = Res(on ? "AccentSoft" : "HoverBg"),
                    Child = icon
                };
                var name = new TextBlock
                {
                    Text = display,
                    FontSize = 13,
                    FontWeight = on
                        ? Microsoft.UI.Text.FontWeights.SemiBold
                        : Microsoft.UI.Text.FontWeights.Normal,
                    Foreground = Res("TextPrimary"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var countBlock = new TextBlock
                {
                    Text = count > 0 ? $"{count} 篇" : "",
                    FontSize = 11,
                    Foreground = Res("TextTertiary"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var radio = new Border
                {
                    Width = 18,
                    Height = 18,
                    CornerRadius = new CornerRadius(9),
                    BorderThickness = new Thickness(1.5),
                    BorderBrush = Res(on ? "Accent" : "DialogInputBorder"),
                    Background = Res(on ? "Accent" : "Transparent"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new FontIcon
                    {
                        Glyph = "\uF28E",
                        FontFamily = IconFace,
                        FontSize = 10,
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Visibility = on ? Visibility.Visible : Visibility.Collapsed
                    }
                };

                var grid = new Grid { ColumnSpacing = 10, Margin = new Thickness(depth * 18, 0, 0, 0) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(iconHost);
                Grid.SetColumn(name, 1);
                grid.Children.Add(name);
                Grid.SetColumn(countBlock, 2);
                grid.Children.Add(countBlock);
                Grid.SetColumn(radio, 3);
                grid.Children.Add(radio);

                var row = new Button
                {
                    Content = grid,
                    Tag = path,
                    Height = 42,
                    Padding = new Thickness(8, 0, 10, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1),
                    BorderBrush = Res(on ? "Accent" : "Transparent"),
                    Background = Res(on ? "AccentFaint" : "Surface"),
                    UseSystemFocusVisuals = false
                };
                AutomationProperties.SetName(row, display);
                var captured = path;
                row.Click += (_, _) =>
                {
                    selected = captured;
                    RefreshCurrent();
                    RefreshRows();
                };
                rows.Children.Add(row);
            }
        }
        search.TextChanged += (_, _) => RefreshRows();
        RefreshCurrent();
        RefreshRows();

        var dialog = new FocusDialog
        {
            Title = title,
            Subtitle = "选择这篇笔记要放进的位置",
            Content = body,
            FooterLeft = currentLabel,
            PrimaryButtonText = "移动到此处",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return (false, initial);
        return (true, selected);
    }

    private void OnDuplicateRequested(NoteEntry entry)
    {
        NoteLibrary.Current.Duplicate(entry);
        RefreshLibraryUi();
    }

    private async void OnTrashRequested(NoteEntry entry)
    {
        // 危险操作前先给本机时间线打点：移进回收站之后还能从「历史版本…」找回。
        try { await TimelineService.Instance.SnapshotNowAsync("before-trash", flush: true); }
        catch { }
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
        var body = ConfirmBody(entry.Title, "笔记与手写批注", "\uF56C", "删除后无法恢复。",
            "笔记中的手写批注、插入的图片和附件会一起被清除。");
        if (!await ShowDangerConfirmAsync("彻底删除这篇笔记？", body, "彻底删除", "此操作不可撤销")) return;

        try { await TimelineService.Instance.SnapshotNowAsync("before-delete", flush: true); }
        catch { }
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

        if (_newNoteCard is not null)
            _newNoteCard.Visibility = _batchMode ? Visibility.Collapsed : Visibility.Visible;
        if (_newNoteRow is not null)
            _newNoteRow.Visibility = _batchMode ? Visibility.Collapsed : Visibility.Visible;
        if (_resumeCard is not null)
            _resumeCard.Visibility = _batchMode ? Visibility.Collapsed : Visibility.Visible;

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
        BatchSelectButton.IsEnabled = _cardsById.Count > 0 || _rowsById.Count > 0;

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
            var body = ConfirmBody($"选中的 {targets.Count} 本笔记", "手写批注与附件", "\uF56C",
                "删除后无法恢复。", "笔记内容、手写批注、插入的图片和附件都会一起被清除。");
            if (!await ShowDangerConfirmAsync("彻底删除选中的笔记？", body, "彻底删除", "此操作不可撤销")) return;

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

        var trashBody = ConfirmBody($"回收站里的 {count} 本笔记", "笔记内容与批注", "\uF34D",
            "删除后无法恢复。", "笔记内容、手写批注、插入的图片和附件都会一起被清除。");
        if (!await ShowDangerConfirmAsync("清空回收站？", trashBody, "清空回收站", "此操作不可撤销")) return;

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

    // ==================== 自检：文件夹自定义顺序落盘 / 恢复（1.2.5） ====================

    /// <summary>
    /// 用 <c>FOCUSNOTE_FOLDER_ORDER_PROBE=write</c> 跑一次、再 <c>read</c> 跑一次，验证
    /// 「上移 / 下移调整的顺序写进 folders.json，重启后左栏和首页卡片仍按这个顺序」。
    /// 分两次进程：同一进程里读到的永远是内存那份，测不出落盘。
    /// </summary>
    public async Task FolderOrderProbeForTestAsync()
    {
        const string a = "排序探针甲", b = "排序探针乙";
        var mode = Environment.GetEnvironmentVariable("FOCUSNOTE_FOLDER_ORDER_PROBE") ?? "read";

        try
        {
            if (mode == "write")
            {
                // 造两个顶层文件夹（名字序：甲 < 乙），建完默认是甲、乙
                NoteLibrary.Current.CreateFolder("", a);
                NoteLibrary.Current.CreateFolder("", b);
                RefreshLibraryUi();
                await Task.Delay(300);

                var before = NoteLibrary.Current.Folders.Where(f => NoteLibrary.DepthOf(f) == 0).ToList();
                // 把「乙」上移一位 → 变成 乙、甲（和名字序相反，能测出真的生效）
                var moved = NoteLibrary.Current.MoveFolder(b, up: true);
                RefreshLibraryUi();
                await Task.Delay(300);

                InkProbe.Log($"FOLDER-ORDER-PROBE write before=[{string.Join("|", before)}] " +
                             $"moved={moved} after=[{string.Join("|", NoteLibrary.Current.Folders)}] " +
                             $"leftRows={FolderSection.Children.Count}");
                return;
            }

            await Task.Delay(600);

            var top = NoteLibrary.Current.Folders.Where(f => NoteLibrary.DepthOf(f) == 0).ToList();
            var idxA = top.IndexOf(a);
            var idxB = top.IndexOf(b);
            var kept = idxA >= 0 && idxB >= 0 && idxB < idxA;   // 乙在甲前面 = 自定义顺序保住了
            var leftRows = FolderSection.Children.Count;

            InkProbe.Log($"FOLDER-ORDER-PROBE read top=[{string.Join("|", top)}] " +
                         $"orderKept={kept} leftRows={leftRows}");

            // 清场：探针文件夹删掉，别污染用户真库
            NoteLibrary.Current.DeleteFolder(a);
            NoteLibrary.Current.DeleteFolder(b);
            RefreshLibraryUi();
        }
        catch (Exception ex)
        {
            InkProbe.Log("FOLDER-ORDER-PROBE fail " + ex);
        }
    }

    // ==================== 自检：首页「纸间」改版 ====================

    /// <summary>
    /// 命令行 <c>--home-probe</c>（必须设 FOCUSNOTE_LIBRARY 临时库）：
    /// 走一遍默认首页、标签、搜索、文件夹、列表视图、排序、批量模式和最近打开记录，
    /// 把每项检查写进 %TEMP%\focusnote-home-probe.txt，便于回归。
    /// </summary>
    public async Task HomeRedesignProbeForTestAsync()
    {
        var report = new System.Text.StringBuilder();
        var passed = 0;
        var failed = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (ok) passed++; else failed++;
            var line = (ok ? "PASS " : "FAIL ") + name + (detail.Length > 0 ? " — " + detail : "");
            report.AppendLine(line);
            InkProbe.Log("HOME-PROBE " + line);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
            {
                InkProbe.Log("HOME-PROBE refuse 必须设 FOCUSNOTE_LIBRARY 临时库");
                return;
            }

            await Task.Delay(300);

            // 归位：全部 / 最近编辑 / 封面视图 / 无搜索 / 无批量
            ExitBatchMode();
            _filter = HomeFilter.All;
            _folderFilter = "";
            _kindFilter = null;
            _homeSort = HomeSort.Recent;
            _searchText = "";
            SearchBox.Text = "";
            HomeSortText.Text = "最近编辑";
            if (ViewCoverButton.IsChecked != true) ViewCoverButton.IsChecked = true;
            if (TabAll.IsChecked != true) TabAll.IsChecked = true;
            ApplyHomeView(isList: false, persist: false);
            RefreshLibraryUi();
            await Task.Delay(700);

            var allCards = CardHost.Children.OfType<Views.NoteCoverCard>().ToList();
            var hero = CardHost.Children.OfType<Views.HomeResumeCard>().FirstOrDefault();
            Check("默认首页：全部笔记 + 最近编辑 + 封面视图",
                _filter == HomeFilter.All && _homeSort == HomeSort.Recent && !_homeViewIsList);
            Check("默认首页：「继续上次」主卡存在", hero is not null,
                $"hero={hero?.Entry?.Title ?? "(none)"}");
            Check("默认首页：主卡 + 普通卡片 = 全部资料数",
                allCards.Count + (hero is null ? 0 : 1) == 28,
                $"normal={allCards.Count} total={allCards.Count + (hero is null ? 0 : 1)}");
            Check("标签计数：全部 28 / 笔记 11 / PDF 17",
                TabCountAll.Text == "28" && TabCountNotes.Text == "11" && TabCountPdf.Text == "17",
                $"all={TabCountAll.Text} notes={TabCountNotes.Text} pdf={TabCountPdf.Text}");
            Check("主卡标题与首页标题正确",
                SectionTitle.Text == HomeHeadline() && HomeEyebrow.Text == HomeTodayLine()
                && HomeSubtitle.Text.Contains("28 份资料"),
                $"title={SectionTitle.Text} eyebrow={HomeEyebrow.Text} sub={HomeSubtitle.Text}");
            if (hero is not null && allCards.Count > 0)
            {
                var regular = allCards[0];
                Check("主卡跨两列（约为普通卡的两倍宽）且同高",
                    hero.ActualWidth > regular.ActualWidth * 1.75
                    && Math.Abs(hero.ActualHeight - regular.ActualHeight) <= 6,
                    $"hero={hero.ActualWidth:F1}x{hero.ActualHeight:F1} card={regular.ActualWidth:F1}x{regular.ActualHeight:F1}");
            }

            // 标签：笔记 / PDF
            TabNotes.IsChecked = true;
            await Task.Delay(350);
            var noteCards = CardHost.Children.OfType<Views.NoteCoverCard>().ToList();
            Check("「笔记」标签：11 张笔记卡，无主卡",
                noteCards.Count == 11 && noteCards.All(c => c.Entry?.Kind == NoteKind.Note)
                && CardHost.Children.OfType<Views.HomeResumeCard>().Any() == false,
                $"cards={noteCards.Count}");

            TabPdf.IsChecked = true;
            await Task.Delay(350);
            var pdfCards = CardHost.Children.OfType<Views.NoteCoverCard>().ToList();
            Check("「PDF」标签：17 张 PDF 卡，无主卡",
                pdfCards.Count == 17 && pdfCards.All(c => c.Entry?.IsPdf == true),
                $"cards={pdfCards.Count}");

            TabAll.IsChecked = true;
            await Task.Delay(350);

            // 搜索：有结果 + 空结果
            SearchBox.Text = "物理";
            await Task.Delay(700);
            var hitCards = CardHost.Children.OfType<Views.NoteCoverCard>().Count();
            Check("搜索「物理」：显示搜索结果且无主卡",
                SectionTitle.Text == "搜索结果" && HomeEyebrow.Text == "资料库 / 搜索"
                && hitCards > 0 && hitCards < 28
                && HomeSubtitle.Text.Contains($"找到 {hitCards} 份"),
                $"cards={hitCards} sub={HomeSubtitle.Text}");

            SearchBox.Text = "绝不存在的关键词xyz";
            await Task.Delay(700);
            Check("搜索无结果：显示空状态提示",
                EmptyHint.Visibility == Visibility.Visible && CardHost.Children.Count == 0
                && HomeSubtitle.Text.Contains("没有找到"),
                $"empty={EmptyHint.Visibility} hint={EmptyHint.Text}");

            SearchBox.Text = "";
            await Task.Delay(700);
            Check("清除搜索：默认首页回来", CardHost.Children.OfType<Views.HomeResumeCard>().Any());

            // 文件夹层级
            NavigateToFolder("2026秋季");
            await Task.Delay(500);
            Check("进入 2026秋季：标题 / 面包屑 / 返回键",
                SectionTitle.Text == "2026秋季" && HomeEyebrow.Text == "资料库 / 2026秋季"
                && HomeBackButton.Visibility == Visibility.Visible
                && CardHost.Children.OfType<Views.FolderCoverCard>().Count() == 3,
                $"title={SectionTitle.Text} cards={CardHost.Children.Count} folders={CardHost.Children.OfType<Views.FolderCoverCard>().Count()}");

            NavigateToFolder("2026秋季/讲义");
            await Task.Delay(450);
            var handouts = CardHost.Children.OfType<Views.NoteCoverCard>().ToList();
            Check("讲义文件夹：8 张封面卡，全部整张竖版、无主卡",
                SectionTitle.Text == "讲义" && HomeEyebrow.Text == "资料库 / 2026秋季 / 讲义"
                && handouts.Count == 8 && handouts.All(c => c.Entry?.Folder == "2026秋季/讲义")
                && CardHost.Children.OfType<Views.HomeResumeCard>().Any() == false,
                $"cards={handouts.Count} folders={CardHost.Children.OfType<Views.FolderCoverCard>().Count()}");
            Check("讲义文件夹：每张卡的纸页展示框都是 179×224",
                handouts.Count == 8 && handouts.All(c =>
                {
                    var frame = c.FindName("PageFrame") as FrameworkElement;
                    return frame is not null && Math.Abs(frame.ActualWidth - 179) < 0.6
                           && Math.Abs(frame.ActualHeight - 224) < 0.6;
                }),
                "PageFrame Width=179 Height=224");

            HomeBack_Click(this, new RoutedEventArgs());
            await Task.Delay(350);
            Check("返回上一级：回到 2026秋季", SectionTitle.Text == "2026秋季");
            NavigateToFolder("");
            await Task.Delay(400);

            Nav_Click(NavUnfiled, new RoutedEventArgs());
            await Task.Delay(350);
            Check("未分类：1 份资料", SectionTitle.Text == "未分类"
                && CardHost.Children.OfType<Views.NoteCoverCard>().Count() == 1
                && HomeEyebrow.Text == "资料库 / 未分类",
                $"cards={CardHost.Children.Count} sub={HomeSubtitle.Text}");

            Nav_Click(NavAll, new RoutedEventArgs());
            await Task.Delay(350);

            // 列表视图
            ViewListButton.IsChecked = true;
            await Task.Delay(500);
            var rows = RowList.Children.OfType<Views.NoteCard>().ToList();
            Check("列表视图：28 行，CardHost 隐藏，无主卡",
                _homeViewIsList && RowHost.Visibility == Visibility.Visible
                && CardHost.Visibility == Visibility.Collapsed && rows.Count == 28,
                $"rows={rows.Count} rowHost={RowHost.Visibility} cardHost={CardHost.Visibility}");
            Check("列表视图：行高 90、首行整宽铺开",
                rows.Count > 0 && Math.Abs(rows[0].ActualHeight - 90) < 0.6
                && rows[0].ActualWidth > HomeBody.ActualWidth - 25,
                rows.Count > 0 ? $"row={rows[0].ActualWidth:F1}x{rows[0].ActualHeight:F1} body={HomeBody.ActualWidth:F1}" : "no rows");

            ViewCoverButton.IsChecked = true;
            await Task.Delay(500);
            Check("切回封面视图：主卡回来", _homeViewIsList == false
                && CardHost.Children.OfType<Views.HomeResumeCard>().Any());

            // 排序（直接驱动同一段状态 / RebuildCards 逻辑，菜单位于 HomeSort_Click 的 Toggle 项里）
            _homeSort = HomeSort.Name;
            HomeSortText.Text = "按名称排列";
            RebuildCards();
            await Task.Delay(350);
            Check("按名称排列：无主卡，28 张卡片",
                CardHost.Children.OfType<Views.NoteCoverCard>().Count() == 28
                && CardHost.Children.OfType<Views.HomeResumeCard>().Any() == false);
            _homeSort = HomeSort.Recent;
            HomeSortText.Text = "最近编辑";
            RebuildCards();
            await Task.Delay(350);

            // 批量模式
            BatchSelect_Click(this, new RoutedEventArgs());
            await Task.Delay(200);
            var batchHeroHidden = _resumeCard is null || _resumeCard.Visibility == Visibility.Collapsed;
            var firstCard = CardHost.Children.OfType<Views.NoteCoverCard>().FirstOrDefault();
            if (firstCard?.Entry is { } firstEntry)
                ToggleBatchSelection(firstEntry);
            await Task.Delay(150);
            Check("批量选择：主卡收起、可勾选卡片、计数更新",
                _batchMode && batchHeroHidden && BatchCountText.Text == "已选 1 项"
                && BatchDeleteButton.Visibility == Visibility.Visible
                && (firstCard?.IsSelected ?? false),
                $"heroHidden={batchHeroHidden} count={BatchCountText.Text}");
            BatchDone_Click(this, new RoutedEventArgs());
            await Task.Delay(200);
            Check("退出批量选择：主卡回来", _batchMode == false
                && _resumeCard is not null && _resumeCard.Visibility == Visibility.Visible);

            // 左栏的独立板块入口：改版不能把分析台 / 课件库 / 试卷库的进出弄坏
            ShowAnalysisBoard();
            await Task.Delay(450);
            Check("试卷分析入口：打开独立面板，左栏高亮切给分析台",
                _analysisMode && AnalysisBoard.Visibility == Visibility.Visible
                && NavAnalysis.Background is not null && NavAll.Background is null,
                $"mode={_analysisMode} navBg={(NavAnalysis.Background is not null)} allBg={(NavAll.Background is not null)}");
            ShowHome();
            await Task.Delay(450);
            Check("离开试卷分析：回首页且全部笔记重新高亮",
                !_analysisMode && AnalysisBoard.Visibility == Visibility.Collapsed
                && NavAnalysis.Background is null && NavAll.Background is not null
                && CardHost.Children.OfType<Views.HomeResumeCard>().Any());

            ShowCoursewareBoard();
            await Task.Delay(450);
            Check("HTML 课件入口：打开独立面板，左栏高亮切给课件库",
                _coursewareMode && CoursewareBoard.Visibility == Visibility.Visible
                && NavCourseware.Background is not null && NavAll.Background is null);
            ShowHome();
            await Task.Delay(450);
            Check("离开 HTML 课件：回首页且全部笔记重新高亮",
                !_coursewareMode && CoursewareBoard.Visibility == Visibility.Collapsed
                && NavCourseware.Background is null && NavAll.Background is not null);

            ShowExamBoard();
            await Task.Delay(500);
            Check("试卷库入口：打开试卷库", _examMode && ExamView.Visibility == Visibility.Visible
                && HomeView.Visibility == Visibility.Collapsed);
            ShowHome();
            await Task.Delay(500);
            Check("从试卷库回首页：卡片和主卡恢复",
                !_examMode && HomeView.Visibility == Visibility.Visible
                && ExamView.Visibility == Visibility.Collapsed
                && CardHost.Children.OfType<Views.HomeResumeCard>().Any());

            // 搜索框仍可通过点击获得焦点
            SearchBox.Focus(FocusState.Programmatic);
            await Task.Delay(100);
            Check("搜索框可获得焦点", SearchBox.FocusState != FocusState.Unfocused);
            ClearStartupFocus();
            await Task.Delay(150);

            // 最近打开：写入 LastOpenedId 后主卡应切到那本笔记（临时库）
            var target = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed && !n.IsExam
                && n.Title.Contains("武功初三①班（笔记）", StringComparison.Ordinal));
            if (target is not null)
            {
                AppSettings.SetLastOpened(target.Id);
                RefreshLibraryUi();
                await Task.Delay(400);
                var resumed = CardHost.Children.OfType<Views.HomeResumeCard>().FirstOrDefault()?.Entry;
                Check("最近打开记录：主卡切到刚打开的笔记",
                    resumed?.Id == target.Id, $"hero={resumed?.Title ?? "(none)"}");
            }
            else
            {
                Check("最近打开记录：测试库里有目标笔记", false, "未找到 武功初三①班（笔记）");
            }

            // 窄窗口响应式：恢复尺寸到 1200×820 DIP 再收窄到 800×600，检查搜索框收起与无溢出
            var original = AppWindow.Size;
            AppWindow.Resize(new SizeInt32(2400, 1640));
            await Task.Delay(600);
            var body1200 = HomeBody.ActualWidth;
            Check("1200×820：搜索框保留、宽度收窄到可容纳",
                HomeTopSearchLayer.Visibility == Visibility.Visible
                && HomeTopSearchLayer.ActualWidth <= body1200 - 470,
                $"body={body1200:F1} searchLayer={HomeTopSearchLayer.ActualWidth:F1}");

            AppWindow.Resize(new SizeInt32(1600, 1200));
            await Task.Delay(600);
            Check("800×600：搜索框收起，主按钮仍可见",
                HomeTopSearchLayer.Visibility == Visibility.Collapsed
                && HomeNewButton.Visibility == Visibility.Visible
                && HomeHeaderActions.ActualWidth < HomeBody.ActualWidth,
                $"body={HomeBody.ActualWidth:F1} actions={HomeHeaderActions.ActualWidth:F1} search={HomeTopSearchLayer.Visibility}");
            AppWindow.Resize(original);
            await Task.Delay(500);

            // 人工看截图时用：跑完回归后停在某个状态，外面用窗口截图核对（不影响正常启动）。
            var hold = Environment.GetEnvironmentVariable("FOCUSNOTE_HOME_PROBE_HOLD") ?? "";
            if (hold == "folder")
            {
                NavigateToFolder("2026秋季");
                await Task.Delay(500);
            }
            else if (hold == "handouts")
            {
                NavigateToFolder("2026秋季/讲义");
                await Task.Delay(500);
            }
            else if (hold == "list")
            {
                ViewListButton.IsChecked = true;
                await Task.Delay(500);
            }
            else if (hold == "search")
            {
                Nav_Click(NavAll, new RoutedEventArgs());
                await Task.Delay(250);
                SearchBox.Text = "物理";
                await Task.Delay(600);
            }
            else if (hold == "analysis")
            {
                ShowAnalysisBoard();
                await Task.Delay(500);
            }
            else if (hold == "courseware")
            {
                ShowCoursewareBoard();
                await Task.Delay(500);
            }

            report.AppendLine($"SUMMARY {passed}/{passed + failed} passed");
            File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "focusnote-home-probe.txt"), report.ToString());
            InkProbe.Log($"HOME-PROBE SUMMARY {passed}/{passed + failed} passed");
        }
        catch (Exception ex)
        {
            report.AppendLine("EXCEPTION " + ex);
            File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "focusnote-home-probe.txt"), report.ToString());
            InkProbe.Log("HOME-PROBE EXCEPTION " + ex);
        }
    }

}
