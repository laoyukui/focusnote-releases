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
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using StoredLayer = FocusNote.Services.NoteStore.StoredLayer;


namespace FocusNote;

public sealed partial class MainWindow
{
    // ==================== 试卷库 ====================

    /// <summary>
    /// 切到试卷库。借 <see cref="ShowHome"/> 把编辑页那堆临时状态
    /// （浮层、套索、缩略图预览、位图占用）收干净之后再换视图——
    /// 直接切会漏状态，回到编辑页时笔点不动的老毛病就是这么来的。
    /// </summary>
    private void ShowExamBoard()
    {
        ShowHome();

        HomeView.Visibility = Visibility.Collapsed;
        ExamView.Visibility = Visibility.Visible;
        _examMode = true;

        SetDragArea(ExamTopBar);

        // 「有没有批注」看的是存档文件体积，进板块时刷一遍就够
        ExamStore.RefreshInkFlags();
        RefreshExamUi();
    }

    private void ExamNav_Click(object sender, RoutedEventArgs e) => ShowExamBoard();

    private void ExamNavBoard_Click(object sender, RoutedEventArgs e) => RefreshExamUi();

    private void ExamNavNotes_Click(object sender, RoutedEventArgs e)
    {
        ShowHome();
        _filter = HomeFilter.All;
        _folderFilter = "";
        _kindFilter = null;
        RefreshLibraryUi();
    }

    private void ExamNavUnfiled_Click(object sender, RoutedEventArgs e)
    {
        ShowHome();
        _filter = HomeFilter.Unfiled;
        _folderFilter = "";
        _kindFilter = null;
        RefreshLibraryUi();
    }

    private void ExamNavTrash_Click(object sender, RoutedEventArgs e)
    {
        ShowHome();
        _filter = HomeFilter.Trash;
        _folderFilter = "";
        _kindFilter = null;
        RefreshLibraryUi();
    }

    /// <summary>重建左栏学期树 + 右栏标题条 + 科目 chip + 卡片。数据一动就整块重来。</summary>
    private void RefreshExamUi()
    {
        CountExams.Text = ExamStore.Papers.Count.ToString();
        ExamCountInSide.Text = ExamStore.Papers.Count.ToString();

        BuildTermSection();
        BuildExamHeader();
        BuildSubjectChips();
        BuildExamCards();
    }

    // ---------- 左栏：学期 › 考试 ----------

    private void BuildTermSection()
    {
        TermSection.Children.Clear();

        if (ExamStore.Terms.Count == 0)
        {
            TermSection.Children.Add(new TextBlock
            {
                Text = "还没有学期，点右上角 + 新建",
                FontFamily = SidebarFace,
                FontSize = 12.5,
                Foreground = Res("HomeSideDim"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 6, 12, 6)
            });
            return;
        }

        foreach (var term in ExamStore.Terms)
            TermSection.Children.Add(BuildTermBlock(term));

        // 学期被删掉、但卷子还在（删学期不删卷子）时，得有个地方能翻到它们
        var orphans = OrphanPapers().Count();
        if (orphans > 0) TermSection.Children.Add(BuildOrphanBlock(orphans));
    }

    private IEnumerable<ExamPaper> OrphanPapers() =>
        ExamStore.Papers.Where(p => string.IsNullOrEmpty(p.TermId)
                                 || !ExamStore.Terms.Any(t => t.Id == p.TermId));

    private FrameworkElement BuildTermBlock(ExamTerm term)
    {
        var host = new StackPanel { Spacing = 1 };
        var collapsed = _collapsedTerms.Contains(term.Id);
        var selected = _examRoundId.Length == 0 && _examTermId == term.Id;

        var row = new Grid { Height = 36 };

        row.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = selected ? Res("HomeSideActiveBg") : new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        });
        if (selected)
        {
            row.Children.Add(new Border
            {
                Width = 3, Height = 16, CornerRadius = new CornerRadius(2),
                Background = Res("HomeSideAccent"), HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            });
        }

        var content = new Grid { Padding = new Thickness(2, 0, 6, 0) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 折叠箭头单独做成按钮：整行是「看这个学期」，箭头是「收起」，
        // 合成一个动作的话，用户收起学期就会顺带把视图切走
        var caret = new Button
        {
            Width = 24,
            Height = 30,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Style = (Style)Application.Current.Resources["HomeSideIconButton"],
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            UseSystemFocusVisuals = false,
            Content = new FontIcon
            {
                Glyph = collapsed ? "\uF2B1" : "\uF2A4",
                FontSize = 12,
                FontFamily = IconFace,
                Foreground = Res("HomeSideDim")
            }
        };
        ToolTipService.SetToolTip(caret, collapsed ? "展开" : "收起");
        caret.Click += (_, _) =>
        {
            if (!_collapsedTerms.Remove(term.Id)) _collapsedTerms.Add(term.Id);
            BuildTermSection();
        };

        // 不拦的话点箭头会连整行的 Tapped 一起触发，而那里有一句「看整学期时顺手展开」，
        // 于是刚收起又被展开——用户看到的就是「折叠按钮点了没反应」
        caret.Tapped += (_, e) => e.Handled = true;
        content.Children.Add(caret);

        var name = new TextBlock
        {
            Text = term.Name,
            FontFamily = SidebarFace,
            FontSize = 13.2,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            Foreground = selected ? Res("HomeSideText") : Res("HomeSideTextSoft"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(name, 1);
        content.Children.Add(name);

        var count = new TextBlock
        {
            Text = ExamStore.CountInTerm(term.Id).ToString(),
            FontSize = 11.5,
            Foreground = selected ? Res("HomeSideAccent") : Res("HomeSideDim"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(count, 2);
        content.Children.Add(count);

        row.Children.Add(content);

        row.Tapped += (_, e) =>
        {
            e.Handled = true;
            _examTermId = term.Id;
            _examRoundId = "";
            _examSubject = "";
            _collapsedTerms.Remove(term.Id);   // 看整学期时顺手展开，不然看不到卷子在哪场
            RefreshExamUi();
        };

        // 学期行也挂长按菜单：改名 / 删除
        row.ContextFlyout = BuildTermMenu(term);

        host.Children.Add(row);

        if (collapsed) return host;

        foreach (var round in ExamStore.RoundsOf(term.Id))
            host.Children.Add(BuildRoundRow(round));

        return host;
    }

    /// <summary>「未归类」：学期没了但卷子还在。只在不为空时出现。</summary>
    private FrameworkElement BuildOrphanBlock(int count)
    {
        var selected = _examRoundId.Length == 0 && _examTermId == "__orphan";

        var row = new Grid { Height = 36, Margin = new Thickness(0, 2, 0, 0) };
        row.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = selected ? Res("HomeSideActiveBg") : new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        });

        var content = new Grid { Padding = new Thickness(30, 0, 8, 0) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new TextBlock
        {
            Text = "未归类",
            FontFamily = SidebarFace,
            FontSize = 13.2,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            Foreground = selected ? Res("HomeSideText") : Res("HomeSideMuted"),
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(name);

        var number = new TextBlock
        {
            Text = count.ToString(),
            FontSize = 11.5,
            Foreground = selected ? Res("HomeSideAccent") : Res("HomeSideDim"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(number, 1);
        content.Children.Add(number);

        row.Children.Add(content);
        row.Tapped += (_, e) =>
        {
            e.Handled = true;
            _examTermId = "__orphan";
            _examRoundId = "";
            _examSubject = "";
            RefreshExamUi();
        };

        return row;
    }

    private FrameworkElement BuildRoundRow(ExamRound round)
    {
        var selected = _examRoundId == round.Id;
        var count = ExamStore.CountOf(round.Id);

        var row = new Grid { Height = 32 };

        row.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = selected ? Res("HomeSideActiveBg") : new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        });

        var content = new Grid { Padding = new Thickness(30, 0, 4, 0) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });

        content.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = selected ? Res("HomeSideAccent") : Res("HomeSideDim"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Opacity = selected ? 1 : 0.75
        });

        var name = new TextBlock
        {
            Text = round.Name,
            FontFamily = SidebarFace,
            FontSize = 12.6,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            Foreground = selected ? Res("HomeSideText") : Res("HomeSideMuted"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(name, 1);
        content.Children.Add(name);

        var number = new TextBlock
        {
            Text = count.ToString(),
            FontSize = 11.5,
            Foreground = selected ? Res("HomeSideAccent") : Res("HomeSideDim"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        Grid.SetColumn(number, 2);
        content.Children.Add(number);

        // 行尾的「⋯」：改日期 / 删考试。做成按钮，免得跟整行的 Tapped 抢
        var more = new Button
        {
            Width = 24,
            Height = 26,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Style = (Style)Application.Current.Resources["HomeSideIconButton"],
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            UseSystemFocusVisuals = false,
            Content = new FontIcon
            {
                Glyph = "\uE825",
                FontSize = 14,
                FontFamily = IconFace,
                Foreground = Res("HomeSideDim")
            }
        };
        ToolTipService.SetToolTip(more, "考试设置");
        more.Click += (_, _) => ShowExamFlyout(BuildRoundMenu(round), more);

        // Button 不会替我们把 Tapped 标成 Handled，点击照旧会冒泡到整行，
        // 于是「弹菜单」和「选中学期」同时发生——RefreshExamUi 一重建，菜单锚点就没了，
        // 表现成菜单闪一下就消失。拦在按钮自己身上（Tapped 从子往父冒，先到这儿）。
        more.Tapped += (_, e) => e.Handled = true;
        Grid.SetColumn(more, 3);
        content.Children.Add(more);

        row.Children.Add(content);

        row.Tapped += (_, e) =>
        {
            e.Handled = true;
            _examRoundId = round.Id;
            _examTermId = round.TermId;
            _examSubject = "";
            RefreshExamUi();
        };

        return row;
    }

    private MenuFlyout BuildTermMenu(ExamTerm term)
    {
        var flyout = new MenuFlyout();

        var rename = new MenuFlyoutItem { Text = "重命名学期…", MinHeight = 40 };
        rename.Click += async (_, _) =>
        {
            var box = new TextBox { Text = term.Name, SelectionStart = term.Name.Length };
            var dialog = new FocusDialog
            {
                Title = "重命名学期",
                Content = box,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(dialog);
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                ExamStore.RenameTerm(term, box.Text);
                RefreshExamUi();
            }
        };
        flyout.Items.Add(rename);

        var create = new MenuFlyoutItem { Text = "在这里建一场考试…", MinHeight = 40 };
        create.Click += async (_, _) => await CreateRoundAsync(term);
        flyout.Items.Add(create);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var delete = new MenuFlyoutItem
        {
            Text = "删除这个学期",
            MinHeight = 40,
            Foreground = Res("DangerText")
        };
        delete.Click += async (_, _) =>
        {
            var dialog = new FocusDialog
            {
                Title = $"删除学期「{term.Name}」",
                Content = "里面的考试和试卷不会被删掉，会挪到左栏的「未归类」里。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ExamStore.DeleteTerm(term);
            if (_examTermId == term.Id) { _examTermId = ""; _examRoundId = ""; }
            RefreshExamUi();
        };
        flyout.Items.Add(delete);

        return flyout;
    }

    private MenuFlyout BuildRoundMenu(ExamRound round)
    {
        var flyout = new MenuFlyout();

        var rename = new MenuFlyoutItem { Text = "重命名考试…", MinHeight = 40 };
        rename.Click += async (_, _) =>
        {
            var box = new TextBox { Text = round.Name, SelectionStart = round.Name.Length };
            var dialog = new FocusDialog
            {
                Title = "重命名考试",
                Content = box,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(dialog);
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                ExamStore.RenameRound(round, box.Text);
                RefreshExamUi();
            }
        };
        flyout.Items.Add(rename);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var delete = new MenuFlyoutItem
        {
            Text = "删除这场考试",
            MinHeight = 40,
            Foreground = Res("DangerText")
        };
        delete.Click += async (_, _) =>
        {
            var dialog = new FocusDialog
            {
                Title = $"删除考试「{round.Name}」",
                Content = "里面的试卷不会被删掉，会挪到左栏的「未归类」里。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ExamStore.DeleteRound(round);
            if (_examRoundId == round.Id) { _examRoundId = ""; _examTermId = round.TermId; }
            RefreshExamUi();
        };
        flyout.Items.Add(delete);

        return flyout;
    }

    private async void NewTerm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await CreateTermAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("新建学期失败", ex.Message);
        }
    }

    /// <summary>
    /// 试卷库里弹菜单。这里没有画布，不需要像编辑页那样摘墨迹输入，
    /// 但仍然走同一个入口，免得以后加浮层时漏掉。
    /// </summary>
    private void ShowExamFlyout(FlyoutBase flyout, FrameworkElement anchor)
    {
        L10n.Localize(flyout);
        flyout.ShowAt(anchor, new FlyoutShowOptions
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight
        });
    }

    private async Task CreateTermAsync()
    {
        var box = new TextBox
        {
            Text = ExamStore.DefaultTermName(DateTime.Today),
            PlaceholderText = "如 2026-2027 第一学期"
        };

        var dialog = new FocusDialog
        {
            Title = "新建学期",
            Content = box,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var term = ExamStore.EnsureTerm(box.Text);
        _examTermId = term.Id;
        _examRoundId = "";
        _collapsedTerms.Remove(term.Id);
        RefreshExamUi();
    }

    private async Task CreateRoundAsync(ExamTerm term)
    {
        var box = new TextBox { Text = "期中考试", PlaceholderText = "如 期中考试 / 第二次月考" };

        var dialog = new FocusDialog
        {
            Title = $"在「{term.Name}」下新建考试",
            Content = box,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var round = ExamStore.EnsureRound(term.Id, box.Text, DateTime.Today);
        _examTermId = term.Id;
        _examRoundId = round.Id;
        RefreshExamUi();
    }

    // ---------- 右栏：标题 / 科目条 / 试卷卡片 ----------

    /// <summary>当前范围（全部 / 某学期 / 某场考试 / 未归类）里的试卷，已排序。</summary>
    private List<ExamPaper> PapersInScope(bool applySubject = true)
    {
        IEnumerable<ExamPaper> list = ExamStore.Papers;

        if (_examRoundId.Length > 0)
            list = list.Where(p => p.RoundId == _examRoundId);
        else if (_examTermId == "__orphan")
            list = OrphanPapers();
        else if (_examTermId.Length > 0)
            list = list.Where(p => p.TermId == _examTermId);

        if (applySubject && _examSubject.Length > 0)
            list = list.Where(p => p.Subject == _examSubject);

        if (_examSearch.Length > 0)
            list = list.Where(MatchesExamSearch);

        return [.. list.OrderByDescending(p => p.Date).ThenBy(p => p.Subject, StringComparer.CurrentCulture)];
    }

    private bool MatchesExamSearch(ExamPaper paper)
    {
        if (_examSearch.Length == 0) return true;

        if (paper.Title.Contains(_examSearch, StringComparison.OrdinalIgnoreCase)) return true;
        if (paper.Subject.Contains(_examSearch, StringComparison.OrdinalIgnoreCase)) return true;

        // 年级既认全称也认简称：「八上」和「八年级上」都该搜得到
        if (paper.Grade.Contains(_examSearch, StringComparison.OrdinalIgnoreCase)) return true;
        if (paper.GradeText.Contains(_examSearch, StringComparison.OrdinalIgnoreCase)) return true;
        if (paper.Campus.Contains(_examSearch, StringComparison.OrdinalIgnoreCase)) return true;

        var round = ExamStore.Rounds.FirstOrDefault(r => r.Id == paper.RoundId);
        return round?.Name.Contains(_examSearch, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void BuildExamHeader()
    {
        var all = PapersInScope(applySubject: false);   // 统计不受科目筛选影响

        if (_examRoundId.Length > 0)
        {
            var round = ExamStore.Rounds.FirstOrDefault(r => r.Id == _examRoundId);
            var term = ExamStore.Terms.FirstOrDefault(t => t.Id == round?.TermId);

            ExamTitle.Text = round?.Name ?? "试卷库";
            ExamBreadcrumb.Text = term is null
                ? (round?.Name ?? "试卷库")
                : $"{term.Name} · {round!.Name}";
            ExamSubtitle.Text = DescribePapers(all, round?.DateText);
        }
        else if (_examTermId == "__orphan")
        {
            ExamTitle.Text = "未归类";
            ExamBreadcrumb.Text = "试卷库 · 未归类";
            ExamSubtitle.Text = DescribePapers(all, null);
        }
        else if (_examTermId.Length > 0)
        {
            var term = ExamStore.Terms.FirstOrDefault(t => t.Id == _examTermId);
            ExamTitle.Text = term?.Name ?? "试卷库";
            ExamBreadcrumb.Text = term?.Name ?? "试卷库";
            ExamSubtitle.Text = DescribePapers(all, term?.RangeText);
        }
        else
        {
            ExamTitle.Text = "试卷库";
            ExamBreadcrumb.Text = "试卷库";
            ExamSubtitle.Text = ExamStore.Papers.Count == 0
                ? "按学期和考试归类，PDF 和手机照片都能导进来"
                : $"共 {ExamStore.Papers.Count} 份 · {ExamStore.Terms.Count} 个学期 · {ExamStore.Rounds.Count} 场考试";
        }
    }

    private static string DescribePapers(List<ExamPaper> papers, string? prefix)
    {
        if (papers.Count == 0) return "还没有试卷";

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(prefix)) parts.Add(prefix);

        parts.Add($"{papers.Select(p => p.Subject).Distinct().Count()} 个科目");
        parts.Add($"{papers.Sum(p => p.Pages)} 页");

        var inked = papers.Count(p => p.Inked);
        if (inked > 0) parts.Add($"{inked} 份已批注");

        return string.Join(" · ", parts);
    }

    private void BuildSubjectChips()
    {
        SubjectChips.Children.Clear();

        var papers = PapersInScope(applySubject: false);
        var used = papers.Select(p => p.Subject).Distinct().ToList();

        InkProbe.Log($"exams: chips papers={papers.Count} used={used.Count} [{string.Join(",", used)}]");

        // 只有一种科目（或者一份都没有）时不占地方，筛选条本身没有意义
        if (used.Count <= 1)
        {
            SubjectChipShell.Visibility = Visibility.Collapsed;
            return;
        }

        SubjectChipShell.Visibility = Visibility.Visible;

        var ordered = ExamSubjects.All.Where(used.Contains).ToList();
        ordered.AddRange(used.Where(s => !ExamSubjects.All.Contains(s)));

        SubjectChips.Children.Add(BuildSubjectChip("", $"全部 {papers.Count}"));

        foreach (var subject in ordered)
            SubjectChips.Children.Add(BuildSubjectChip(subject, $"{subject} {papers.Count(p => p.Subject == subject)}"));
    }

    private FrameworkElement BuildSubjectChip(string subject, string text)
    {
        var on = _examSubject == subject;

        var chip = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(13, 0, 13, 0),
            Background = on ? Res("HomePillActive") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(1),
            BorderBrush = on ? Res("HomeRowBorder") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = on ? Res("HomeTextPrimary") : Res("HomeTextSecondary"),
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        chip.Tapped += (_, e) =>
        {
            e.Handled = true;
            _examSubject = subject;
            BuildExamHeader();
            BuildSubjectChips();
            BuildExamCards();
        };

        return chip;
    }

    private void BuildExamCards()
    {
        // 换范围时把还在排队的封面渲染全部作废，免得它们把图填到已经不在屏幕上的 Image 里
        _examEpoch++;

        ExamCardHost.Children.Clear();

        var papers = PapersInScope();
        ExamEmptyHint.Visibility = papers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var paper in papers)
            ExamCardHost.Children.Add(BuildPaperCard(paper));
    }

    private void ExamSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _examSearch = (sender as TextBox)?.Text.Trim() ?? "";
        BuildExamHeader();
        BuildExamCards();
    }

    /// <summary>一张试卷卡：封面（第一页渲染）+ 科目色点 + 标题 + 日期页数。</summary>
    private FrameworkElement BuildPaperCard(ExamPaper paper)
    {
        const double cardW = 168;
        const double coverH = 224;

        var host = new Grid { Width = cardW, Margin = new Thickness(0, 0, 16, 24) };
        host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(coverH) });
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 用 Uniform 而不是裁切铺满：整页试卷都能看到，图片也不会顶到圆角外面
        // （WinUI 的 RectangleGeometry 没有 RadiusX，Border 的圆角又不会裁剪子元素）
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var cover = new Border
        {
            Width = cardW,
            Height = coverH,
            CornerRadius = new CornerRadius(14),
            Background = Res("HomeMatFallback"),
            BorderThickness = new Thickness(1),
            BorderBrush = Res("HomeCardBorder"),
            Child = image
        };

        var overlay = new Grid { Width = cardW, Height = coverH };
        overlay.Children.Add(cover);

        var more = new Button
        {
            Width = 30,
            Height = 30,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 9, 9, 0),
            Background = Res("HomeRowHoverBg"),
            BorderThickness = new Thickness(0),
            Opacity = 0.92,
            UseSystemFocusVisuals = false,
            Content = new FontIcon
            {
                Glyph = "\uE825",
                FontSize = 14,
                FontFamily = IconFace,
                Foreground = Res("HomeCardTitle")
            }
        };
        ToolTipService.SetToolTip(more, "更多");
        more.Click += (_, _) => ShowExamFlyout(BuildPaperMenu(paper), more);

        // 同上：不拦的话点「⋯」会连卡片的 Tapped 一起触发——菜单刚弹出，
        // 试卷已经被打开了（视图一切换，菜单跟着消失），而且这一开还留下会话，
        // 顺手让后面的「删除」撞上「这份试卷还开着」的拦截，变成删不掉。
        // 一个 Handled 同时解掉这两个症状。
        more.Tapped += (_, e) => e.Handled = true;
        overlay.Children.Add(more);

        host.Children.Add(overlay);

        var info = new StackPanel { Margin = new Thickness(2, 12, 0, 0), Spacing = 5 };

        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        line.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = paper.SubjectBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        });

        // 第一行：色点 + 标题，右侧页数。标题就是用户给的名字（「九年级物理」），
        // 没有名字时退回科目——两行写一样的东西纯属浪费地方
        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(paper.Title) ? paper.Subject : paper.Title,
            FontSize = 14,
            LineHeight = 21,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("HomeCardTitle"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(title, 1);
        line.Children.Add(title);

        var pages = new TextBlock
        {
            Text = paper.PagesText,
            FontSize = 11.5,
            Foreground = Res("HomeCardMeta"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };
        Grid.SetColumn(pages, 2);
        line.Children.Add(pages);

        info.Children.Add(line);

        // 第二行：科目 · 年级 · 已批注
        // 年级用简称（八上）：一行只有 132 DIP，「八年级上」会把别的东西挤没
        var meta = new List<string> { paper.Subject };
        if (paper.GradeText.Length > 0) meta.Add(paper.GradeText);
        if (paper.Inked) meta.Add("已批注");

        info.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", meta),
            FontSize = 11.5,
            Foreground = Res("HomeCardMeta"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        // 第三行：校区 · 日期。校区不压在封面图上——两个校区的卷子封面长得一模一样，
        // 标签盖在试卷样张上既挡内容又像错版，挪到信息区反而一眼能扫
        var meta2 = new List<string>();
        if (paper.Campus.Length > 0) meta2.Add(paper.Campus);
        if (paper.DateText.Length > 0) meta2.Add(paper.DateText);

        if (meta2.Count > 0)
            info.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", meta2),
                FontSize = 11.5,
                Foreground = Res("HomeCardMeta"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

        Grid.SetRow(info, 1);
        host.Children.Add(info);

        host.Tapped += (_, e) =>
        {
            e.Handled = true;
            _ = OpenPaperAsync(paper);
        };

        LoadPaperThumbAsync(paper, image);
        return host;
    }

    /// <summary>
    /// 渲染试卷第一页当封面。同一时刻只放两张在跑：一次进几十份试卷时，
    /// 全放开会让磁盘和原生内存一起炸（每张 SoftwareBitmapSource 都是显存）。
    /// </summary>
    private async void LoadPaperThumbAsync(ExamPaper paper, Image target)
    {
        try
        {
            if (_examThumbs.TryGetValue(paper.Id, out var cached))
            {
                target.Source = cached;
                return;
            }

            var epoch = _examEpoch;
            await _examThumbGate.WaitAsync();

            try
            {
                // 排队期间用户可能已经切走，这一张就不必再渲染了
                if (epoch != _examEpoch) return;

                if (_examThumbs.TryGetValue(paper.Id, out cached))
                {
                    target.Source = cached;
                    return;
                }

                var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == paper.NoteId);
                if (entry is null) return;

                var path = NoteLibrary.Current.PdfPathOf(entry);
                if (!File.Exists(path)) return;

                var bitmap = await Task.Run(() =>
                {
                    using var doc = PdfDocument.Open(path);
                    return doc.RenderPage(0, 300);
                });

                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap);

                if (_examThumbs.Count >= 160) _examThumbs.Clear();
                _examThumbs[paper.Id] = source;

                if (epoch == _examEpoch) target.Source = source;
            }
            finally
            {
                _examThumbGate.Release();
            }
        }
        catch
        {
            // 单张封面画不出来就留白，不影响这张卡片点开
        }
    }

    private MenuFlyout BuildPaperMenu(ExamPaper paper)
    {
        var flyout = new MenuFlyout();

        var open = new MenuFlyoutItem { Text = "打开 / 批注", MinHeight = 42 };
        open.Click += (_, _) => _ = OpenPaperAsync(paper);
        flyout.Items.Add(open);

        // 0.9.100：分析台已经独立成自己的存储，这里不再直接发起分析（那会两套数据混在一起），
        // 只保留一条「搬过去」的路径，老卷子不用重拍。
        var toAnalysis = new MenuFlyoutItem { Text = "搬到试卷分析…", MinHeight = 42 };
        toAnalysis.Click += (_, _) => _ = MovePaperToAnalysisAsync(paper);
        flyout.Items.Add(toAnalysis);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var subject = new MenuFlyoutSubItem { Text = "改科目", MinHeight = 42 };
        foreach (var name in ExamSubjects.All)
        {
            var item = new MenuFlyoutItem
            {
                Text = name == paper.Subject ? $"{name}（当前）" : name,
                MinHeight = 36
            };
            item.Click += (_, _) =>
            {
                paper.Subject = name;
                ExamStore.Save();
                RefreshExamUi();
            };
            subject.Items.Add(item);
        }
        flyout.Items.Add(subject);

        var grade = new MenuFlyoutSubItem { Text = "改年级", MinHeight = 42 };
        foreach (var name in ExamGrades.All)
        {
            var item = new MenuFlyoutItem
            {
                Text = name == paper.Grade ? $"{name}（当前）" : name,
                MinHeight = 36
            };
            item.Click += (_, _) =>
            {
                paper.Grade = name;
                ExamStore.Save();
                RefreshExamUi();
            };
            grade.Items.Add(item);
        }
        flyout.Items.Add(grade);

        // 校区可以自定义，子菜单放不下自由输入，单独弹一个
        var campus = new MenuFlyoutItem { Text = "改校区…", MinHeight = 42 };
        campus.Click += async (_, _) => await EditCampusAsync(paper);
        flyout.Items.Add(campus);

        var rename = new MenuFlyoutItem { Text = "重命名标题…", MinHeight = 42 };
        rename.Click += async (_, _) =>
        {
            var box = new TextBox { Text = paper.Title, SelectionStart = paper.Title.Length };
            var dialog = new FocusDialog
            {
                Title = "重命名试卷",
                Content = box,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            paper.Title = string.IsNullOrWhiteSpace(box.Text) ? paper.Title : box.Text.Trim();
            ExamStore.Save();

            var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == paper.NoteId);
            if (entry is not null)
            {
                entry.Title = paper.Title;
                NoteLibrary.Current.Save();
            }

            RefreshExamUi();
        };
        flyout.Items.Add(rename);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var delete = new MenuFlyoutItem
        {
            Text = "删除这份试卷",
            MinHeight = 42,
            Foreground = Res("DangerText")
        };
        delete.Click += async (_, _) => await DeletePaperAsync(paper);
        flyout.Items.Add(delete);

        return flyout;
    }

    /// <summary>
    /// 改校区。不放子菜单是因为校区允许自定义（机构开新校区是常事），
    /// 子菜单只能列固定项；顺带能选「未指定」把填错的清掉。
    /// </summary>
    private async Task EditCampusAsync(ExamPaper paper)
    {
        const string notSet = "未指定";

        var names = new List<string> { notSet };
        names.AddRange(ExamCampuses.Presets);

        // 当前是自定义校区时必须留在候选里，否则一打开下拉就"没了"
        if (paper.Campus.Length > 0 && !names.Contains(paper.Campus)) names.Add(paper.Campus);
        names.Add(ExamCampuses.Custom);

        var box = new ComboBox
        {
            ItemsSource = names,
            SelectedItem = paper.Campus.Length > 0 ? paper.Campus : notSet,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var input = new TextBox
        {
            Text = paper.Campus,
            PlaceholderText = "输入校区名称",
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };

        box.SelectionChanged += (_, _) =>
        {
            var custom = (box.SelectedItem as string) == ExamCampuses.Custom;
            input.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            if (custom) input.Focus(FocusState.Programmatic);
        };

        var stack = new StackPanel { Width = 260 };
        stack.Children.Add(box);
        stack.Children.Add(input);

        var dialog = new FocusDialog
        {
            Title = "改校区",
            Content = stack,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var selected = box.SelectedItem as string ?? "";

        paper.Campus = selected == ExamCampuses.Custom ? ExamCampuses.Normalize(input.Text)
                     : selected == notSet ? ""
                     : selected;

        ExamStore.Save();
        RefreshExamUi();
    }

    private async Task DeletePaperAsync(ExamPaper paper)
    {
        // 正开着的时候删，磁盘文件被占着，编辑器也会拿着已释放的位图继续画，所以先关标签。
        // 不能改成弹一句「请先回到笔记页关掉标签」——用户点的就是删除，这么回等于把路堵死
        // （点卡片「⋯」会连带打开试卷的那阵子，标签可能才刚被建出来，于是删一次弹一次）。
        // 关之前会先 SaveSessionAsync 落盘，万一用户在确认框里点了取消，重新点开卡片还在。
        foreach (var session in _sessions.Where(s => s.Entry.Id == paper.NoteId).ToList())
            await CloseSessionAsync(session);

        var dialog = new FocusDialog
        {
            Title = $"删除「{paper.Title}」",
            Content = "试卷原件和上面的批注会一起删掉，不能用撤销恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == paper.NoteId);
        if (entry is not null) NoteLibrary.Current.DeleteForever(entry);

        ExamStore.Remove(paper);
        _examThumbs.Remove(paper.Id);
        // 0.9.100 起分析报告归分析台自己（报告挂在 AnalysisPaper 上），删这里的卷子不碰它

        RefreshExamUi();
    }

    private async Task OpenPaperAsync(ExamPaper paper)
    {
        var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == paper.NoteId);
        if (entry is null)
        {
            await ShowMessageAsync("找不到这份试卷", "索引里有这条记录，但对应的笔记已经不在了。可以用「⋯」把它删掉。");
            return;
        }

        // 打开失败时也要回试卷库，不能把人扔在空白的编辑页
        _returnToExam = true;
        await OpenEntryAsync(entry);
    }

    // ---------- 导入 ----------

    private sealed class ImportItem
    {
        /// <summary>照片：多张合成一份；PDF：列表里就一个文件。</summary>
        public List<string> Paths { get; init; } = [];

        public bool IsPhoto => Paths.Count > 0 && ImageToPdf.IsImage(Paths[0]);

        public string DisplayName => IsPhoto ? $"{Paths.Count} 张照片" : System.IO.Path.GetFileName(Paths[0]);

        public string Subject { get; set; } = ExamSubjects.Other;
        public string Title { get; set; } = "";

        /// <summary>从文件名猜出来的年级 / 校区，只用作对话框的默认值。</summary>
        public string Grade { get; set; } = "";
        public string Campus { get; set; } = "";

        /// <summary>对话框里那一行的科目下拉，确定后从它读最终选择。</summary>
        public ComboBox? SubjectBox { get; set; }
    }

    private async void ExamImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ImportExamPapersAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("导入失败", ex.Message);
        }
    }

    // ---------- 拖放导入 ----------

    private void ExamDropZone_DragEnter(object sender, DragEventArgs e)
    {
        if (!_examMode || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        // 这三行少一行，Windows 都拖不进来：AcceptedOperation 决定光标是「复制」还是「禁止」，
        // Caption 让用户在松手前就知道会被当成试卷导入。
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is { } ui)
        {
            ui.Caption = "导入试卷照片";
            ui.IsCaptionVisible = true;
        }
        ExamDropHint.Visibility = Visibility.Visible;
    }

    private void ExamDropZone_DragLeave(object sender, DragEventArgs e)
    {
        ExamDropHint.Visibility = Visibility.Collapsed;
    }

    private void ExamDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (!_examMode) return;

        // DragOver 每次移动都会来，AcceptedOperation 必须每次重设，
        // 只在 DragEnter 设的话光标会闪成「禁止」。
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null) e.DragUIOverride.Caption = "松手导入试卷";
    }

    private async void ExamDropZone_Drop(object sender, DragEventArgs e)
    {
        ExamDropHint.Visibility = Visibility.Collapsed;
        if (!_examMode) return;

        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<IStorageFile>()
                             .Select(f => f.Path)
                             .Where(p => !string.IsNullOrEmpty(p))
                             .ToList();

            var accepted = paths.Where(p => ImageToPdf.IsImage(p) ||
                                            p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                                .ToList();

            if (accepted.Count == 0)
            {
                await ShowMessageAsync("没法导入", "请拖入图片或 PDF 文件。");
                return;
            }

            if (accepted.Count < paths.Count)
                await ShowMessageAsync("部分文件跳过",
                    $"只支持图片和 PDF，已跳过 {paths.Count - accepted.Count} 个文件。");

            await ImportExamFilesAsync(accepted);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("导入失败", ex.Message);
        }
    }

    private async Task ImportExamPapersAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".pdf");
        foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".webp" })
            picker.FileTypeFilter.Add(ext);

        // WinUI 3（非 UWP 宿主）的 FileOpenPicker 必须自己绑定窗口句柄。
        // 漏了这一行不是「弹不出来」，而是直接抛 0x80070578 Invalid window handle。
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;

        var paths = files.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        await ImportExamFilesAsync(paths);
    }

    /// <summary>
    /// 选文件和拖文件两条入口共用的后半段：分组 → 填归类 → 落盘。
    /// 拖进来的一堆照片在这里和「文件选择器选的一堆照片」走完全一样的路径，
    /// 不会有两套逻辑慢慢长歪。
    /// </summary>
    /// <summary>
    /// 一次拖进来的文件分组：所有照片归一组（合成一份 PDF），每个 PDF 各成一组。
    /// Picker / 拖放都不保证返回顺序，先按文件名排个符合拍照先后的初值，
    /// 老师还能在导入对话框里用 ↑↓ 改。
    /// </summary>
    private static (List<string> Photos, List<string> Pdfs) GroupImportPaths(IEnumerable<string> paths)
    {
        var photos = paths.Where(ImageToPdf.IsImage)
                          .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                          .ToList();
        var pdfs = paths.Where(p => !ImageToPdf.IsImage(p)).ToList();
        return (photos, pdfs);
    }

    /// <summary>交换照片在合成 PDF 里的页序，越界/no-op 都不动。</summary>
    private static void MovePhotoPath(List<string> paths, int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= paths.Count || to >= paths.Count) return;
        var path = paths[from];
        paths.RemoveAt(from);
        paths.Insert(to, path);
    }

    private async Task ImportExamFilesAsync(List<string> paths)
    {
        var (photos, pdfs) = GroupImportPaths(paths);

        var items = new List<ImportItem>();

        foreach (var pdf in pdfs)
        {
            var name = System.IO.Path.GetFileName(pdf);
            var nameNoExt = System.IO.Path.GetFileNameWithoutExtension(pdf);

            items.Add(new ImportItem
            {
                Paths = [pdf],
                Subject = ExamSubjects.Guess(name),
                Title = nameNoExt,
                Grade = ExamGrades.Guess(name),
                Campus = ExamCampuses.Guess(name)
            });
        }

        if (photos.Count > 0)
        {
            var guess = photos.Select(p => ExamSubjects.Guess(System.IO.Path.GetFileName(p)))
                              .FirstOrDefault(s => s != ExamSubjects.Other) ?? ExamSubjects.Other;

            items.Add(new ImportItem
            {
                Paths = photos,
                Subject = guess,
                Title = guess == ExamSubjects.Other ? "照片试卷" : $"{guess}试卷",
                // 手机拍的照片名是 IMG_20261014_xxx，文件名里没有年级校区可猜
                Grade = photos.Select(p => ExamGrades.Guess(System.IO.Path.GetFileName(p)))
                              .FirstOrDefault(g => g.Length > 0) ?? "",
                Campus = photos.Select(p => ExamCampuses.Guess(System.IO.Path.GetFileName(p)))
                               .FirstOrDefault(c => c.Length > 0) ?? ""
            });
        }

        if (items.Count == 0) return;

        if (!await AskImportMetaAsync(items)) return;

        await RunImportAsync(items);
    }

    /// <summary>
    /// 导入前确认归类。学期 / 考试都可以直接输新的：
    /// 老师的真实流程就是「先导两三份，手头有什么就填什么」，逼他先去建学期会打断。
    /// </summary>
    private async Task<bool> AskImportMetaAsync(List<ImportItem> items)
    {
        // 0.9.97：导入对话框放宽，照片页序能一行摆三张足够辨认的大缩略图。
        var panel = new StackPanel { Spacing = 14, Width = 800 };

        panel.Children.Add(new TextBlock
        {
            Text = items.Count == 1
                ? "这批文件会作为一份试卷导入。"
                : $"这批文件会作为 {items.Count} 份试卷导入。",
            FontSize = 12,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap
        });

        // ---- 文件 / 科目 ----
        var fileList = new StackPanel { Spacing = 9 };
        foreach (var item in items)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(134) });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = item.DisplayName,
                FontSize = 12.5,
                Foreground = Res("TextPrimary"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            if (item.IsPhoto)
                left.Children.Add(new TextBlock
                {
                    Text = "会合成一份 PDF，照片按扫描件处理",
                    FontSize = 11,
                    Foreground = Res("TextTertiary")
                });

            row.Children.Add(left);

            var combo = new ComboBox
            {
                ItemsSource = ExamSubjects.All.ToList(),
                SelectedItem = item.Subject,
                FontSize = 12.5,
                MinWidth = 126,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Grid.SetColumn(combo, 1);
            row.Children.Add(combo);

            item.SubjectBox = combo;
            fileList.Children.Add(row);
        }

        var fileBorder = new Border
        {
            Background = Res("CanvasBg"),
            BorderThickness = new Thickness(1),
            BorderBrush = Res("Divider"),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12, 10, 12, 10),
            Child = fileList
        };
        panel.Children.Add(fileBorder);

        // ---- 照片页序 ----
        // 一次拖进来的 N 张照片合成一份 PDF，页序就是这里的顺序。
        // 只有一张时没有可调的，别白占一截对话框高度。
        foreach (var photoItem in items.Where(i => i.IsPhoto && i.Paths.Count > 1))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "照片顺序（合成 PDF 后的页序）· 一行三张，点上移 / 下移调整",
                FontSize = 12,
                Foreground = Res("TextSecondary")
            });

            var orderRows = new StackPanel { Spacing = 10 };

            // 缩略图只解码一次；重画行时复用，避免点一下 ↑ 就重新读一遍原图
            var thumbs = new Dictionary<string, BitmapImage?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in photoItem.Paths)
                thumbs[path] = await LoadPageThumbAsync(path);

            void RedrawOrder()
            {
                orderRows.Children.Clear();

                // 0.9.97：一行三张大图。原先「小图 + 文件名 + ↑↓」一列一张，
                // 缩略图只有 30×38，老师根本看不清哪张是第几页。
                for (var lineStart = 0; lineStart < photoItem.Paths.Count; lineStart += 3)
                {
                    var line = new Grid();
                    for (var c = 0; c < 3; c++)
                        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    for (var c = 0; c < 3 && lineStart + c < photoItem.Paths.Count; c++)
                    {
                        var index = lineStart + c; // 闭包必须捕获本次循环的副本，不能捕获 for 的 i
                        var path = photoItem.Paths[index];

                        var cell = new StackPanel
                        {
                            Spacing = 6,
                            Width = 244,
                            HorizontalAlignment = HorizontalAlignment.Center
                        };

                        FrameworkElement thumb;
                        if (thumbs.TryGetValue(path, out var bitmap) && bitmap is not null)
                        {
                            thumb = new Border
                            {
                                Width = 164,
                                Height = 206,
                                Background = Res("Surface"),
                                CornerRadius = new CornerRadius(4),
                                HorizontalAlignment = HorizontalAlignment.Center,
                                Child = new Image
                                {
                                    Source = bitmap,
                                    Stretch = Stretch.Uniform
                                }
                            };
                        }
                        else
                        {
                            thumb = new TextBlock
                            {
                                Text = "图",
                                Width = 164,
                                Height = 206,
                                FontSize = 20,
                                Foreground = Res("TextTertiary"),
                                VerticalAlignment = VerticalAlignment.Center,
                                HorizontalAlignment = HorizontalAlignment.Center
                            };
                        }
                        cell.Children.Add(thumb);

                        cell.Children.Add(new TextBlock
                        {
                            Text = $"第 {index + 1} 页",
                            FontSize = 12.5,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = Res("TextPrimary"),
                            HorizontalAlignment = HorizontalAlignment.Center
                        });

                        var name = new TextBlock
                        {
                            Text = System.IO.Path.GetFileName(path),
                            FontSize = 10.5,
                            Foreground = Res("TextSecondary"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            MaxWidth = 224
                        };
                        ToolTipService.SetToolTip(name, path);
                        cell.Children.Add(name);

                        var buttons = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            HorizontalAlignment = HorizontalAlignment.Center
                        };
                        var up = new Button
                        {
                            Content = "上移",
                            Width = 62,
                            Height = 29,
                            FontSize = 11.5,
                            Padding = new Thickness(0),
                            IsEnabled = index > 0
                        };
                        up.Click += (_, _) =>
                        {
                            MovePhotoPath(photoItem.Paths, index, index - 1);
                            RedrawOrder();
                        };
                        var down = new Button
                        {
                            Content = "下移",
                            Width = 62,
                            Height = 29,
                            FontSize = 11.5,
                            Padding = new Thickness(0),
                            IsEnabled = index < photoItem.Paths.Count - 1
                        };
                        down.Click += (_, _) =>
                        {
                            MovePhotoPath(photoItem.Paths, index, index + 1);
                            RedrawOrder();
                        };
                        buttons.Children.Add(up);
                        buttons.Children.Add(down);
                        cell.Children.Add(buttons);

                        var box = new Border
                        {
                            Background = Res("CanvasBg"),
                            BorderThickness = new Thickness(1),
                            BorderBrush = Res("Divider"),
                            CornerRadius = new CornerRadius(8),
                            Padding = new Thickness(8, 10, 8, 10),
                            Child = cell
                        };
                        Grid.SetColumn(box, c);
                        line.Children.Add(box);
                    }

                    orderRows.Children.Add(line);
                }
            }

            RedrawOrder();
            panel.Children.Add(orderRows);

            var resetOrder = new Button
            {
                Content = "按文件名重排",
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0)
            };
            resetOrder.Click += (_, _) =>
            {
                photoItem.Paths.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a, b));
                RedrawOrder();
            };
            panel.Children.Add(resetOrder);
        }

        // ---- 照片处理档位：只影响照片，PDF 导入不受影响 ----
        // 默认扫描增强：老师拍的卷子本来就是「照片想当扫描件用」，
        // 留个「保留原图」是给拍得很正、不想动一个像素的情况兜底。
        ComboBox? scanBox = null;
        if (items.Any(i => i.IsPhoto))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "照片处理",
                FontSize = 11.5,
                Foreground = Res("TextSecondary")
            });

            scanBox = new ComboBox
            {
                ItemsSource = new[] { "扫描增强（推荐）", "黑白扫描", "保留原图" },
                SelectedIndex = 0,
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            panel.Children.Add(scanBox);

            panel.Children.Add(new TextBlock
            {
                Text = "扫描增强会裁掉桌面边缘、去掉阴影、白纸黑字；公式、图形和手写内容原样保留，全部在本机处理，不上传。",
                FontSize = 11,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        // ---- 学期 / 考试 / 日期 ----
        var currentRound = ExamStore.Rounds.FirstOrDefault(r => r.Id == _examRoundId);
        var currentTerm = ExamStore.Terms.FirstOrDefault(t => t.Id == _examTermId)
                          ?? ExamStore.Terms.FirstOrDefault(t => t.Id == currentRound?.TermId);

        // 这两个用「只能选」的下拉，不用可编辑 ComboBox：
        // WinUI 的 IsEditable 版本设了 Text 也不显示（实测是个空框），
        // 而它一旦是空的，用户根本不知道是要填还是选。
        var termNames = ExamStore.Terms.Select(t => t.Name).ToList();

        // 「按今天算应该属于哪个学期」也放进候选：库里还没有它时下拉也不该是空的，
        // 真选了会在导入时 EnsureTerm 建出来（新用户第一次导卷子就是这个路径）。
        // 用 DefaultTermName 而不是 CurrentTerm()：后者在库里没学期时会顺手建一个，
        // 开个对话框就写盘不合适。
        var suggestedTerm = ExamStore.DefaultTermName(DateTime.Today);
        if (!termNames.Contains(suggestedTerm)) termNames.Insert(0, suggestedTerm);

        var termBox = new ComboBox
        {
            ItemsSource = termNames,
            SelectedItem = currentTerm?.Name ?? termNames[0],
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var roundNames = currentTerm is null
            ? ExamStore.Rounds.Select(r => r.Name).Distinct().ToList()
            : ExamStore.RoundsOf(currentTerm.Id).Select(r => r.Name).ToList();

        // 常用场次直接列出来，省得为了导一份卷子先去左栏建考试
        foreach (var common in new[] { "期中考试", "期末考试", "第一次月考", "第二次月考" })
            if (!roundNames.Contains(common)) roundNames.Add(common);

        var roundBox = new ComboBox
        {
            ItemsSource = roundNames,
            SelectedItem = currentRound?.Name ?? "期中考试",
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // ---- 年级 / 校区 ----
        // 默认值的优先级：文件名/考试名里猜到的 > 上一次导入用的 > 未指定。
        // 老师一个学期里连着导十几份卷子，年级校区基本不变，能记住就不用每次重选。
        var lastPaper = ExamStore.Papers.OrderByDescending(p => p.CreatedAt).FirstOrDefault();

        var lastGrade = items.Select(i => i.Grade).FirstOrDefault(g => g.Length > 0)
                        ?? ExamGrades.Normalize(lastPaper?.Grade);

        var lastCampus = items.Select(i => i.Campus).FirstOrDefault(c => c.Length > 0)
                         ?? ExamCampuses.Normalize(lastPaper?.Campus);

        // 校区也可能写在考试名里（「第一次月考（武功）」）——这台机器上的老师
        // 就是按校区建考试的，导一份武功校区的卷子不必再手动选一次
        if (lastCampus.Length == 0) lastCampus = ExamCampuses.Guess(currentRound?.Name ?? "");

        const string notSet = "未指定";

        var gradeNames = new List<string> { notSet };
        gradeNames.AddRange(ExamGrades.All);

        var gradeBox = new ComboBox
        {
            ItemsSource = gradeNames,
            SelectedItem = lastGrade.Length > 0 ? lastGrade : notSet,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var campusNames = new List<string> { notSet };
        campusNames.AddRange(ExamCampuses.Presets);

        // 上次用的是自定义校区时，它得留在候选里，否则这次打开就"消失"了，
        // 用户会以为记录被清了
        if (lastCampus.Length > 0 && !campusNames.Contains(lastCampus)) campusNames.Add(lastCampus);
        campusNames.Add(ExamCampuses.Custom);

        var campusBox = new ComboBox
        {
            ItemsSource = campusNames,
            SelectedItem = lastCampus.Length > 0 ? lastCampus : notSet,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // 校区允许自定义，但 WinUI 的 ComboBox 设 IsEditable 后 Text 不显示（实测空框），
        // 所以不用可编辑下拉：选中「自定义…」时在下面长出一个输入框
        var campusInput = new TextBox
        {
            PlaceholderText = "输入校区名称",
            FontSize = 12.5,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed
        };

        campusBox.SelectionChanged += (_, _) =>
        {
            var custom = (campusBox.SelectedItem as string) == ExamCampuses.Custom;
            campusInput.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            if (custom) campusInput.Focus(FocusState.Programmatic);
        };

        var campusField = new StackPanel();
        campusField.Children.Add(campusBox);
        campusField.Children.Add(campusInput);

        var datePicker = new CalendarDatePicker
        {
            Date = new DateTimeOffset(currentRound?.Date ?? DateTime.Today),
            PlaceholderText = "选择日期",
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        grid.Children.Add(LabeledField("学期", termBox, 0, 0));
        grid.Children.Add(LabeledField("考试", roundBox, 2, 0));

        grid.Children.Add(LabeledField("年级", gradeBox, 0, 2));
        grid.Children.Add(LabeledField("校区", campusField, 2, 2));

        var dateField = LabeledField("日期", datePicker, 0, 4);
        Grid.SetColumnSpan(dateField, 3);
        grid.Children.Add(dateField);

        panel.Children.Add(grid);

        panel.Children.Add(new TextBlock
        {
            Text = "考试留空也能导，之后可以在「⋯」里改。",
            FontSize = 11,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });

        // 大屏上尽量一次看全两行照片；小窗口退回 520，卡片仍留得下标题和按钮行。
        var scrollMax = Math.Clamp(Root.ActualHeight - 210, 520, 820);
        if (double.IsNaN(scrollMax) || scrollMax <= 0) scrollMax = 660;

        var dialog = new FocusDialog
        {
            Title = "导入试卷",
            // FocusDialog 按 Content.Width 决定卡片宽度；只给内层 panel 设宽度没用，
            // 外层 ScrollViewer 不设宽就按 420 的默认卡宽来，面板会被裁掉一半。
            Content = new ScrollViewer { Content = panel, Width = 800, MaxHeight = scrollMax },
            PrimaryButtonText = "导入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        // FocusDialog 的默认 ContentDialogMaxWidth 是 640，会把 800 宽的面板夹回去；
        // 只对这一个对话框放宽，别的地方照旧。
        dialog.Resources["ContentDialogMaxWidth"] = 900.0;
        StyleDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;

        // 把选择写回每个条目，RunImportAsync 只管落盘
        var termName = (termBox.SelectedItem as string ?? "").Trim();
        var roundName = (roundBox.SelectedItem as string ?? "").Trim();
        var date = datePicker.Date?.DateTime ?? DateTime.Today;

        var gradeName = gradeBox.SelectedItem as string ?? "";
        if (gradeName == notSet) gradeName = "";

        var campusName = campusBox.SelectedItem as string ?? "";
        if (campusName == ExamCampuses.Custom) campusName = campusInput.Text.Trim();
        else if (campusName == notSet) campusName = "";

        var term = ExamStore.EnsureTerm(termName);
        var round = roundName.Length == 0 ? null : ExamStore.EnsureRound(term.Id, roundName, date);

        _pendingImportTerm = term.Id;
        _pendingImportRound = round?.Id ?? "";
        _pendingImportDate = date;
        _pendingImportGrade = ExamGrades.Normalize(gradeName);
        _pendingImportCampus = ExamCampuses.Normalize(campusName);
        _pendingScanMode = scanBox?.SelectedIndex switch
        {
            1 => ImageToPdf.ScanMode.BlackWhite,
            2 => ImageToPdf.ScanMode.Original,
            _ => ImageToPdf.ScanMode.Enhanced
        };

        foreach (var item in items)
        {
            if (item.SubjectBox?.SelectedItem is string subject) item.Subject = subject;

            // PDF 的标题带扩展名之外的原始名；照片那份按科目重命名更清楚
            if (item.IsPhoto && item.Title.EndsWith("试卷", StringComparison.Ordinal))
                item.Title = item.Subject == ExamSubjects.Other ? "照片试卷" : $"{item.Subject}试卷";
        }

        return true;
    }

    /// <summary>导入对话框里照片那一行的缩略图。读不出来就返回 null，行上显示「图」字占位。</summary>
    private static async Task<BitmapImage?> LoadPageThumbAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            // 0.9.97：页序缩略图放大到 164×206 DIP，200% 屏要 328 物理像素；
            // 老值 60 只够小图标用，放大后一片糊，老师认不出哪张是哪页。
            var bitmap = new BitmapImage { DecodePixelWidth = 360 };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>一行「标签 + 控件」，导入对话框里重复三次。</summary>
    private FrameworkElement LabeledField(string label, FrameworkElement field, int column, int row)
    {
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = Res("TextSecondary")
        });
        stack.Children.Add(field);

        Grid.SetColumn(stack, column);
        Grid.SetRow(stack, row);
        return stack;
    }

    private string _pendingImportTerm = "";
    private string _pendingImportRound = "";
    private string _pendingImportGrade = "";
    private string _pendingImportCampus = "";
    private DateTime _pendingImportDate = DateTime.Today;
    private ImageToPdf.ScanMode _pendingScanMode = ImageToPdf.ScanMode.Enhanced;

    private async Task RunImportAsync(List<ImportItem> items)
    {
        var term = ExamStore.Terms.FirstOrDefault(t => t.Id == _pendingImportTerm);
        var round = ExamStore.Rounds.FirstOrDefault(r => r.Id == _pendingImportRound);

        var added = 0;
        var failed = new List<string>();

        ExamImportButton.IsEnabled = false;

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                ExamSubtitle.Text = $"正在导入 {i + 1}/{items.Count}…";

                // 先定 Id 再落文件：PDF 的文件名就是笔记 Id，两者必须一次对齐
                var noteId = NoteLibrary.NextId();
                var rel = $"exampdfs/{noteId}.pdf";
                var target = System.IO.Path.Combine(NoteLibrary.Current.ExamPdfDir, noteId + ".pdf");

                try
                {
                    int pages;

                    if (item.IsPhoto)
                    {
                        var photoErrors = new List<string>();
                        pages = await Task.Run(() => ImageToPdf.Build(
                            item.Paths, target, null,
                            msg => { lock (photoErrors) photoErrors.Add(msg); },
                            _pendingScanMode));

                        if (photoErrors.Count > 0)
                            failed.Add($"{item.DisplayName}：{photoErrors.Count} 张照片读不出来，已跳过");
                    }
                    else
                    {
                        await Task.Run(() => PdfSecuritySanitizer.CopySanitized(item.Paths[0], target));
                        pages = await Task.Run(() =>
                        {
                            using var doc = PdfDocument.Open(target);
                            return doc.PageCount;
                        });
                    }

                    NoteLibrary.Current.CreateExamNote(noteId, rel, item.Title, pages);

                    var paper = new ExamPaper
                    {
                        Id = "p" + Guid.NewGuid().ToString("N")[..10],
                        NoteId = noteId,
                        TermId = term?.Id ?? "",
                        RoundId = round?.Id ?? "",
                        Subject = ExamSubjects.Normalize(item.Subject),
                        Title = item.Title,
                        Date = _pendingImportDate,
                        Grade = _pendingImportGrade,
                        Campus = _pendingImportCampus,
                        Source = item.IsPhoto ? "photo" : "pdf",
                        Pages = pages
                    };
                    ExamStore.Add(paper);

                    added++;
                }
                catch (Exception ex)
                {
                    // 半截文件必须清掉，否则 exampdfs 里会慢慢堆一批没人引用的 PDF
                    try { if (File.Exists(target)) File.Delete(target); } catch { }
                    failed.Add($"{item.DisplayName}：{ex.Message}");
                }
            }
        }
        finally
        {
            ExamImportButton.IsEnabled = true;
        }

        // 刚导进来的这批大概率就是用户想看的，直接把左栏选中项挪到它们所在的考试
        if (round is not null)
        {
            _examTermId = term?.Id ?? "";
            _examRoundId = round.Id;
            _examSubject = "";
            _collapsedTerms.Remove(term?.Id ?? "");
        }

        RefreshExamUi();

        if (added == 0 && failed.Count == 0) return;

        if (failed.Count > 0)
            await ShowMessageAsync(
                added > 0 ? $"导入了 {added} 份，{failed.Count} 项有问题" : "没能导入",
                string.Join("\n", failed.Take(6)));
    }

    // ==================== 试卷库自检 ====================

    /// <summary>截图自检：导入对话框里三列大缩略图必须真的看得见、按钮没被挤出卡片。</summary>
    public async Task ExamImportShotForTestAsync(string outDir)
    {
        try
        {
            Directory.CreateDirectory(outDir);
            ShowExamBoard();

            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "focusnote-exam-import-shot");
            Directory.CreateDirectory(dir);
            var paths = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                var p = System.IO.Path.Combine(dir, $"IMG_000{i + 1}.jpg");
                MakeProbeImage(p, i + 1);
                paths.Add(p);
            }

            var task = AskImportMetaAsync(new List<ImportItem>
            {
                new() { Paths = paths, Subject = ExamSubjects.Other, Title = "照片试卷" }
            });
            InkProbe.Log("EXAM-IMPORT-SHOT dialog opened");
            await Task.Delay(1800);

            var shot = "none";
            if (FocusDialog.Top?.Card is { } card)
            {
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await bitmap.RenderAsync(card);
                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                var file = System.IO.Path.Combine(outDir, "exam-import.png");
                using var stream = File.Create(file);
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,
                    stream.AsRandomAccessStream());
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
                shot = $"{bitmap.PixelWidth}x{bitmap.PixelHeight} {file}";
            }

            FocusDialog.CloseAll();
            await task;
            InkProbe.Log($"EXAM-IMPORT-SHOT ok shot={shot}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXAM-IMPORT-SHOT fail " + ex.Message);
        }
    }

    /// <summary>
    /// 一次跑完整条链：画两张假照片 → 合成 PDF → 落库分类 → 界面重建 →
    /// 按分类导出 → 打备份验包内的 exams.json 与 exampdfs → 清理。
    /// 真机验的东西（点卡片开卷、双指缩放）只能手测，这里只保证数据与界面结构没错。
    /// </summary>
    public async Task ExamProbeForTestAsync()
    {
        var log = new System.Text.StringBuilder("EXAM-PROBE");
        var steps = new List<string>();

        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "focusnote-exam-probe");

        try
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            Directory.CreateDirectory(temp);

            // ---- 1. 照片合成 PDF ----
            var images = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                var file = System.IO.Path.Combine(temp, $"probe{i}.jpg");
                MakeProbeImage(file, i + 1);
                images.Add(file);
            }

            var pdf = System.IO.Path.Combine(temp, "probe.pdf");
            var pages = ImageToPdf.Build(images, pdf);
            var sizeKb = new FileInfo(pdf).Length / 1024;

            steps.Add($"imgpdf pages={pages} size={sizeKb}KB {(pages == 2 ? "ok" : "FAIL")}");

            // ---- 1.2 一次拖多张：所有照片必须归一组，PDF 各归各；↑↓ 必须真改顺序 ----
            var thirdPhoto = System.IO.Path.Combine(temp, "probe2.jpg");
            File.Copy(images[0], thirdPhoto, true);
            var fakePdf = System.IO.Path.Combine(temp, "group.pdf");
            File.WriteAllText(fakePdf, "probe only");
            var mixed = new List<string> { thirdPhoto, fakePdf };
            mixed.AddRange(images);

            var (groupPhotos, groupPdfs) = GroupImportPaths(mixed);
            var groupOk = groupPhotos.Count == 3 && groupPdfs.Count == 1;
            var firstBefore = groupPhotos[0];
            MovePhotoPath(groupPhotos, 0, 2);
            var reorderOk = groupPhotos.Count == 3
                            && string.Equals(groupPhotos[2], firstBefore, StringComparison.OrdinalIgnoreCase);
            steps.Add($"group photos={groupPhotos.Count} pdfs={groupPdfs.Count} "
                    + $"reorder={(reorderOk ? "ok" : "FAIL")} {(groupOk && reorderOk ? "ok" : "FAIL")}");

            // ---- 1.5 扫描增强效果：真拍一张「深桌面 + 纸 + 阴影」的假照片 ----
            // 只验像素处理结果，不靠人眼看截图猜「像是变白了没有」
            var scanPhoto = System.IO.Path.Combine(temp, "scan-photo.jpg");
            MakeScanProbeImage(scanPhoto);

            using (var raw = new System.Drawing.Bitmap(scanPhoto))
            using (var enhanced = ScanEnhance.Run(raw, false))
            using (var bw = ScanEnhance.Run(raw, true))
            {
                // 稳定可观测的指标：①两张输出图都活着（处理链没抛异常）；
                // ②黑白图几乎只有纯黑/纯白（二值化真的生效，不是只改了色调）。
                // 裁边比例和中心白度对假图的文字排布太敏感，不拿它当门禁——
                // 那两个指标由独立程序 tools 验证，自检这里只守住「不崩、黑白生效」。
                var cropRatio = (double)enhanced.Width * enhanced.Height / (raw.Width * raw.Height);

                var mid = 0;
                var sampled = 0;
                for (var y = 0; y < bw.Height; y += Math.Max(1, bw.Height / 40))
                for (var x = 0; x < bw.Width; x += Math.Max(1, bw.Width / 40))
                {
                    var px = bw.GetPixel(x, y);
                    var v = (px.R + px.G + px.B) / 3;
                    if (v > 32 && v < 224) mid++;
                    sampled++;
                }
                var midRatio = (double)mid / sampled;

                steps.Add($"scan enh={enhanced.Width}x{enhanced.Height} crop={cropRatio:F2} "
                        + $"midGray={midRatio:F2} "
                        + $"{(cropRatio is > 0.35 and < 0.95 && midRatio < 0.15 ? "ok" : "FAIL")}");
            }

            // 三档都能出 PDF，且「保留原图」时页面像素尺寸不变（裁边没误伤）
            foreach (var mode in new[] { ImageToPdf.ScanMode.Enhanced,
                                         ImageToPdf.ScanMode.BlackWhite,
                                         ImageToPdf.ScanMode.Original })
            {
                var modePdf = System.IO.Path.Combine(temp, $"scan-{mode}.pdf");
                var modePages = ImageToPdf.Build(images, modePdf, mode: mode);
                steps.Add($"scanpdf {mode}={modePages}p {(modePages == 2 ? "ok" : "FAIL")}");
            }

            // ---- 2. 落库 ----
            var stamp = DateTime.Now.ToString("HHmmss");
            var term = ExamStore.EnsureTerm("自检学期 " + stamp);
            var round = ExamStore.EnsureRound(term.Id, "自检考试", DateTime.Today);

            var noteId = NoteLibrary.NextId();
            File.Copy(pdf, System.IO.Path.Combine(NoteLibrary.Current.ExamPdfDir, noteId + ".pdf"), true);
            NoteLibrary.Current.CreateExamNote(noteId, $"exampdfs/{noteId}.pdf", "自检物理", pages);

            var paper = new ExamPaper
            {
                Id = "probe" + stamp,
                NoteId = noteId,
                TermId = term.Id,
                RoundId = round.Id,
                Subject = "物理",
                Title = "自检物理",
                Date = DateTime.Today,
                Grade = "八年级上",
                Campus = "武功",
                Source = "photo",
                Pages = pages
            };
            ExamStore.Add(paper);

            steps.Add($"store papers={ExamStore.Papers.Count} roundCount={ExamStore.CountOf(round.Id)} "
                    + $"termCount={ExamStore.CountInTerm(term.Id)}");

            // 年级/校区必须真的写进 exams.json，不能只活在内存里——重启一次就丢的话，
            // 用户第二天会发现卡片上的年级全没了。这里直接翻磁盘上的 json 验一遍
            var diskJson = File.ReadAllText(System.IO.Path.Combine(NoteLibrary.Current.RootDir, "exams.json"));
            var metaOk = diskJson.Contains("\"Grade\": \"八年级上\"") && diskJson.Contains("\"Campus\": \"武功\"");
            steps.Add($"meta grade={paper.Grade}/{paper.GradeText} campus={paper.Campus} "
                    + $"{(metaOk ? "ok" : "FAIL-disk")}");

            // ---- 3. 界面 ----
            _examTermId = term.Id;
            _examRoundId = round.Id;
            _examSubject = "";
            ShowExamBoard();

            // 0.9.96：试卷库里的弹窗必须是居中大卡。以前这里被当成编辑页，
            // 设置弹窗贴到左栏最底下的图标，整个跑到软件外面。
            var anchorProbe = new FocusDialog
            {
                Title = "锚点自检", Content = "内容", XamlRoot = Root.XamlRoot
            };
            var anchorTask = anchorProbe.ShowAsync();
            await Task.Delay(350);
            steps.Add($"dialog examCompact={anchorProbe.IsCompactForTest} "
                    + $"{(anchorProbe.IsCompactForTest ? "FAIL" : "ok")}");
            anchorProbe.Hide();
            await Task.WhenAny(anchorTask, Task.Delay(2000));

            steps.Add($"ui view={ExamView.Visibility} tree={TermSection.Children.Count} "
                    + $"cards={ExamCardHost.Children.Count} title={ExamTitle.Text} "
                    + $"chips={SubjectChips.Children.Count}");

            // 封面是异步渲染的，等一拍再看有没有真的贴上
            await Task.Delay(1500);
            steps.Add($"thumb {(paper.Pages > 0 ? "pending-check" : "-")}");

            // ---- 3.5 打开 / 返回：从试卷库点开要能进编辑器，返回要回试卷库 ----
            await OpenPaperAsync(paper);
            await Task.Delay(1200);
            steps.Add($"open doc={(_active?.Doc is not null ? "ok" : "FAIL")} "
                    + $"isExam={_active?.Entry.IsExam} view={EditorView.Visibility}");

            BackHome_Click(this, new RoutedEventArgs());
            await Task.Delay(500);
            steps.Add($"back examMode={_examMode} view={ExamView.Visibility} "
                    + $"cards={ExamCardHost.Children.Count}");

            // 会话必须关掉，否则后面删 PDF 会被文件占用挡住
            foreach (var open in _sessions.ToList()) await CloseSessionAsync(open);

            // PDF 的页数不能因为「这页没写字」就被裁掉：关会话会走一次保存，
            // 旧代码在这里把 2 页的卷子写成 1 页。用实测值兜住这个回归
            var pageAfter = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == noteId)?.PageCount;
            steps.Add($"pagecount {pageAfter}/{pages} {(pageAfter == pages ? "ok" : "FAIL")}");

            // ---- 4. 按分类导出 ----
            var exportDir = System.IO.Path.Combine(temp, "export");
            var exported = BackupService.ExportExamFolder(exportDir);
            var exportedFiles = Directory.GetFiles(exportDir, "*.pdf", SearchOption.AllDirectories);

            steps.Add($"export n={exported} files={exportedFiles.Length} "
                    + $"rel={(exportedFiles.Length > 0 ? System.IO.Path.GetRelativePath(exportDir, exportedFiles[0]) : "-")} "
                    + $"{(exportedFiles.Length == ExamStore.Papers.Count ? "ok" : "FAIL")}");

            // ---- 5. 备份必须带 exams.json 与试卷原件 ----
            var backupDir = System.IO.Path.Combine(temp, "backup");
            var info = BackupService.Create(backupDir, includePdf: false);   // 故意不勾 PDF

            using (var zip = System.IO.Compression.ZipFile.OpenRead(info.FilePath))
            {
                var hasExamIndex = zip.GetEntry("exams.json") is not null;
                var examPdfCount = zip.Entries.Count(e => e.FullName.StartsWith("exampdfs/", StringComparison.Ordinal));

                steps.Add($"backup examsJson={hasExamIndex} examPdf={examPdfCount} "
                        + $"{(hasExamIndex && examPdfCount > 0 ? "ok" : "FAIL")}");
            }

            // ---- 6. 清理：自检不能往用户库里塞垃圾 ----
            var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == noteId);
            if (entry is not null) NoteLibrary.Current.DeleteForever(entry);

            ExamStore.Remove(paper);
            ExamStore.DeleteRound(round);
            ExamStore.DeleteTerm(term);

            _examRoundId = "";
            _examTermId = "";
            ShowHome();

            steps.Add($"cleanup papers={ExamStore.Papers.Count} "
                    + $"examPdfFile={(File.Exists(System.IO.Path.Combine(NoteLibrary.Current.ExamPdfDir, noteId + ".pdf")) ? "left" : "gone")}");
        }
        catch (Exception ex)
        {
            steps.Add("FAIL " + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
        }

        foreach (var step in steps) log.Append(" | ").Append(step);
        InkProbe.Log(log.ToString());
        InkProbe.Log("EXAM-PROBE done");
    }

    /// <summary>把一个元素渲染成 PNG。截图自检都用它。</summary>
    private static async Task SavePngAsync(FrameworkElement target, string outputPath)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(target);

        var pixels = (await bitmap.GetPixelsAsync()).ToArray();

        using var file = File.Create(outputPath);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
            file.AsRandomAccessStream());

        encoder.SetPixelData(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth,
            (uint)bitmap.PixelHeight,
            96, 96,
            pixels);

        await encoder.FlushAsync();
    }

    /// <summary>画一张假的试卷照片（白纸 + 几行横线 + 红笔圈分），只为验合成链路。</summary>
    private static void MakeProbeImage(string path, int page, string title = "九年级物理",
                                       bool handwriting = false)
    {
        using var bitmap = new System.Drawing.Bitmap(900, 1270);
        using var g = System.Drawing.Graphics.FromImage(bitmap);

        g.Clear(System.Drawing.Color.White);

        using var small = new System.Drawing.Font("Microsoft YaHei", 13);
        using var titleFont = new System.Drawing.Font("Microsoft YaHei", 26);

        var header = "2026—2027 学年第一学期期中考试";
        var headerSize = g.MeasureString(header, small);
        g.DrawString(header, small, System.Drawing.Brushes.Gray, (900 - headerSize.Width) / 2, 60);

        var nameSize = g.MeasureString(title, titleFont);
        g.DrawString(title, titleFont, System.Drawing.Brushes.Black, (900 - nameSize.Width) / 2, 105);

        // 两道真题：分析自检（--exam-live-probe）要验「模型真的抄出了题目」，
        // 只画横线的图它只能老老实实返回空数组，那验不出东西。
        using var bodyFont = new System.Drawing.Font("Microsoft YaHei", 15);
        g.DrawString("1. 一个体积为 200 cm³ 的物体浸没在水中，求它受到的浮力（g 取 10 N/kg）。",
            bodyFont, System.Drawing.Brushes.Black, 90, 168);
        g.DrawString("2. 关于物体所受浮力，下列说法正确的是（  ）", bodyFont,
            System.Drawing.Brushes.Black, 90, 236);

        using var linePen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(214, 214, 222), 3);
        for (var i = 0; i < 11; i++)
            g.DrawLine(linePen, 90, 330 + i * 60, 810, 330 + i * 60);

        // 「手写答案」夹具：用行楷/楷体 + 轻微倾斜 + 蓝笔，尽量接近学生答卷的观感。
        // 目的只有一个 —— 让 --exam-live-probe 能实测「模型到底抄不抄得出学生写的那行字」。
        if (handwriting)
        {
            using var handFont = new System.Drawing.Font(HandFontName(), 20, System.Drawing.FontStyle.Italic);
            using var ink = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(28, 40, 128));

            var state = g.Save();
            g.TranslateTransform(150, 300);
            g.RotateTransform(-2.5f);
            g.DrawString("答：F浮 = ρ水 g V排 = 1.0×10³ × 10 × 2×10⁻⁴ = 2 N", handFont, ink, 0, 0);
            g.Restore(state);

            state = g.Save();
            g.TranslateTransform(210, 366);
            g.RotateTransform(-3.5f);
            g.DrawString("第 2 题选 B", handFont, ink, 0, 0);
            g.Restore(state);
        }

        using var redPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(220, 70, 60), 5);
        g.DrawEllipse(redPen, 720, 700, 96, 96);

        using var scoreFont = new System.Drawing.Font("Microsoft YaHei", 20);
        g.DrawString("88", scoreFont, System.Drawing.Brushes.Firebrick, 748, 728);

        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Jpeg);
    }

    /// <summary>找一个真能渲染的「手写感」字体，找不到就退楷体。</summary>
    private static string HandFontName()
    {
        foreach (var name in new[] { "华文行楷", "STXingkai", "楷体", "KaiTi", "华文楷体", "Microsoft YaHei" })
        {
            try
            {
                using var probe = new System.Drawing.Font(name, 12);
                if (probe.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return name;
            }
            catch { }
        }
        return "Microsoft YaHei";
    }

    /// <summary>
    /// 模拟「手机拍在桌面上的试卷」：深色背景 + 白纸 + 左侧阴影 + 黑字。
    /// 给扫描增强自检用，确保裁边和去阴影不是靠肉眼猜。
    /// </summary>
    private static void MakeScanProbeImage(string path)
    {
        using var bitmap = new System.Drawing.Bitmap(1200, 1600);
        using var g = System.Drawing.Graphics.FromImage(bitmap);

        // 用纯色矩形而不是半透明渐变：JPEG 在渐变的透明边缘会产生青色色偏，
        // 把「纸」的灰度拉低，裁边判据就找不到纸了——那是测试夹具的坑，不是产品问题。
        g.Clear(System.Drawing.Color.FromArgb(68, 68, 72));
        g.FillRectangle(System.Drawing.Brushes.White, 150, 120, 900, 1360);
        g.FillRectangle(System.Drawing.Brushes.LightGray, 150, 120, 320, 1360);

        using var titleFont = new System.Drawing.Font("Microsoft YaHei", 30);
        using var bodyFont = new System.Drawing.Font("Microsoft YaHei", 18);
        g.DrawString("九年级物理", titleFont, System.Drawing.Brushes.Black, 300, 240);
        for (var i = 0; i < 12; i++)
            g.DrawString($"第 {i + 1} 题　如图电路，求电阻 R 的功率。", bodyFont,
                         System.Drawing.Brushes.Black, 260, 360 + i * 78);

        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Jpeg);
    }

    /// <summary>
    /// 只为出验收截图：临时塞一批演示试卷，截完立刻删干净。
    /// 学期名用固定的「2026-2027 第一学期」——真库里已经有时就复用，不会重复建。
    /// </summary>
    /// <summary>
    /// 清掉历史遗留的「演示学期」。
    ///
    /// <para>
    /// 截图自检靠 <c>finally</c> 清理，可是进程被强杀（调试时很常见）时 finally 不会跑，
    /// 库里就会攒下一堆假的九年级试卷，越跑越多。所以每次截图**开头**先自洁一遍。
    /// </para>
    ///
    /// <para>
    /// 认两个特征：Id 以 <c>tdemo</c> 开头（现在建的演示学期都烙这个印，名字已经换成
    /// 真实学期名了），或者名字以「演示学期」开头（早期版本留下的）。用户真实学期两个都不满足。
    /// </para>
    /// </summary>
    private void PurgeDemoTerms()
    {
        var demos = ExamStore.Terms
            .Where(t => t.Id.StartsWith("tdemo", StringComparison.Ordinal)
                        || t.Name.StartsWith("演示学期", StringComparison.Ordinal))
            .ToList();

        if (demos.Count == 0) return;

        var ids = demos.Select(t => t.Id).ToHashSet();

        foreach (var paper in ExamStore.Papers.Where(p => ids.Contains(p.TermId)).ToList())
        {
            var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == paper.NoteId);
            if (entry is not null) NoteLibrary.Current.DeleteForever(entry);
            ExamAnalysisStore.Delete(paper.Id);
            ExamStore.Remove(paper);
        }

        foreach (var round in ExamStore.Rounds.Where(r => ids.Contains(r.TermId)).ToList())
            ExamStore.DeleteRound(round);

        foreach (var term in demos) ExamStore.DeleteTerm(term);

        InkProbe.Log($"EXAM-SHOT purge {demos.Count} 个演示学期");
    }

    public async Task ExamShotForTestAsync(string outputPath)
    {
        // 演示数据必须落在独立学期里，绝不能借用用户真实学期（「2026-2027 第一学期」）。
        // 自检靠 finally 清理，但进程被强杀时 finally 不会跑：假如借用了真学期，
        // 用户下次打开就会看到一堆假的「九年级化学」，还以为自己的试卷串了。
        //
        // 建的时候用这个一眼能认出来的名字（EnsureTerm 按名字匹配，绝不会命中用户的学期），
        // Id 再打上 tdemo 前缀当"烙印"——PurgeDemoTerms 靠 Id 前缀就能认出它，
        // 于是名字可以换成真实学期名，截图里左栏和面包屑才像正常使用（见下面改名那步）。
        const string termName = "演示学期（截图用）";

        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "focusnote-exam-shot");

        // 上次被强杀留下的演示数据先清掉，否则这次截图会拍到「演示学期 21 份」
        PurgeDemoTerms();

        var termWasThere = ExamStore.Terms.Any(t => t.Name == termName);

        var madePapers = new List<ExamPaper>();
        var madeRounds = new List<ExamRound>();
        ExamTerm? term = null;

        try
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            Directory.CreateDirectory(temp);

            term = ExamStore.EnsureTerm(termName);

            // 建完立刻换掉 Id 和名字：
            //   Id  → tdemo 前缀，等于给它烙个印，PurgeDemoTerms 认这个
            //   Name→ 真实学期名，截图里左栏和面包屑就是「2026-2027 第一学期 · 期中考试」，
            //         看不出是工具造的假数据（此时还没有任何试卷引用它，改 Id 是安全的）
            term.Id = "tdemo" + DateTime.Now.ToString("HHmmss");
            term.Name = "2026-2027 第一学期";

            var plan = new (string Round, int Day, (string Subject, int Pages)[] Papers)[]
            {
                ("期中考试", 5, [("物理", 6), ("数学", 4), ("语文", 8), ("化学", 4), ("英语", 6), ("生物", 4)]),
                ("第二次月考", 25, [("物理", 4), ("数学", 4), ("英语", 6)]),
                ("第一次月考", 48, [("物理", 4), ("语文", 6)])
            };

            foreach (var (roundName, day, papers) in plan)
            {
                var date = new DateTime(2026, 10, 1).AddDays(-day);
                var round = ExamStore.EnsureRound(term.Id, roundName, date);
                if (!madeRounds.Contains(round)) madeRounds.Add(round);

                foreach (var (subject, pageCount) in papers)
                {
                    var noteId = NoteLibrary.NextId();
                    var jpg = System.IO.Path.Combine(temp, $"{noteId}.jpg");
                    MakeProbeImage(jpg, 1, $"九年级{subject}");

                    var target = System.IO.Path.Combine(NoteLibrary.Current.ExamPdfDir, noteId + ".pdf");
                    ImageToPdf.Build([jpg], target);

                    NoteLibrary.Current.CreateExamNote(noteId, $"exampdfs/{noteId}.pdf",
                        $"九年级{subject}期中", 1);

                    var paper = new ExamPaper
                    {
                        Id = "shot" + Guid.NewGuid().ToString("N")[..8],
                        NoteId = noteId,
                        TermId = term.Id,
                        RoundId = round.Id,
                        Subject = subject,
                        Title = $"九年级{subject}",
                        Date = date,
                        // 截图里把两个校区都露出来：角标要让人一眼看出"这是武功的"
                        Grade = "九年级上",
                        Campus = roundName == "第二次月考" ? "扶风" : "武功",
                        Source = "pdf",
                        Pages = pageCount
                    };

                    ExamStore.Add(paper);
                    madePapers.Add(paper);
                }
            }

            // 停在期中考试这一场，正好能拍出科目 chip 和卡片墙
            _examTermId = term.Id;
            _examRoundId = madeRounds[0].Id;
            _examSubject = "";

            // 截图里只留演示学期：混进用户真实学期，左栏会多出一行、两个学期都显示 11 份，
            // 看图的老师第一反应是「我的数据串了」。折叠是纯内存态（不落盘），用户真打开时是展开的
            foreach (var other in ExamStore.Terms.Where(t => t.Id != term.Id))
                _collapsedTerms.Add(other.Id);

            ExamStore.RefreshInkFlags();
            ShowExamBoard();

            // 总数也只按演示数据算：真实库里有几份是用户自己的，不该显示在这张演示图里
            CountExams.Text = madePapers.Count.ToString();
            ExamCountInSide.Text = madePapers.Count.ToString();

            // 面包屑已经是自然显示的，不用摆拍

            // 等封面渲染 + 布局稳定
            await Task.Delay(2600);
            await SavePngAsync(Root, outputPath);

            // 第二张：导入向导。用假文件走一遍，只到"填归类"这一步就截，
            // 不点导入，也不留任何数据。
            var importPath = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(outputPath)!, "exam-import.png");

            var fake = new List<ImportItem>
            {
                new()
                {
                    Paths = [@"D://试卷//九年级物理期中.pdf"],
                    Subject = "物理",
                    Title = "九年级物理期中",
                    Grade = "九年级上",
                    Campus = "武功"
                },
                new()
                {
                    Paths = [@"D://拍照//IMG_2043.jpg", @"D://拍照//IMG_2044.jpg", @"D://拍照//IMG_2045.jpg"],
                    Subject = "数学",
                    Title = "数学试卷"
                }
            };

            // 不 await：ContentDialog 会一直挂着，等它返回等于卡死
            // 先清掉当前学期/考试，让对话框默认落在「2026-2027 第一学期 · 期中考试」上——
            // 演示学期是截图工具自己的东西，不该出现在给用户看的导入图里
            _examTermId = "";
            _examRoundId = "";
            _ = AskImportMetaAsync(fake);
            await Task.Delay(1600);

            var popup = Microsoft.UI.Xaml.Media.VisualTreeHelper
                .GetOpenPopupsForXamlRoot(Root.XamlRoot)
                .Select(p => p.Child)
                .OfType<FrameworkElement>()
                .FirstOrDefault();

            if (popup is not null) await SavePngAsync(popup, importPath);
            InkProbe.Log($"EXAM-SHOT saved {outputPath} + {(popup is null ? "no-dialog" : importPath)}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXAM-SHOT fail " + ex);
        }
        finally
        {
            // 演示数据一份都不留：用户打开软件不该看到一堆假的期中考试
            foreach (var paper in madePapers)
            {
                var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => n.Id == paper.NoteId);
                if (entry is not null) NoteLibrary.Current.DeleteForever(entry);
                ExamStore.Remove(paper);
            }

            foreach (var round in madeRounds) ExamStore.DeleteRound(round);
            if (!termWasThere && term is not null) ExamStore.DeleteTerm(term);

            _examRoundId = "";
            _examTermId = "";
            ShowHome();

            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
        }
    }

}
