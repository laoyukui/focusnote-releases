using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace FocusNote;

/// <summary>
/// 试卷分析台（0.9.99，0.9.100 起完全独立）—— 首页左栏的独立板块。
///
/// <para>它**不是**第四个全屏视图，而是盖在首页笔记卡片区之上的一层 Grid：
/// 左栏、顶栏、窗口拖拽区全部原样复用，省掉再抄一遍导航，也让「回笔记」
/// 只需要一处开关（<see cref="ShowHome"/> 里调 <see cref="HideAnalysisBoard"/>）。</para>
///
/// <para><b>和试卷库的关系：没有关系。</b>0.9.99 时这里是借试卷库的导入链（要填学期 / 轮次 /
/// 科目 / 年级 / 校区），卷子也落在 exams.json。0.9.100 起改成自己的
/// <see cref="AnalysisPaperStore"/>（library/analysis/papers.json + analysis/pdfs），
/// 导入只要一个名字，科目由 AI 认。删试卷库的卷子不会带走分析报告，反之亦然。</para>
/// </summary>
public sealed partial class MainWindow
{
    private bool _analysisMode;

    private void AnalysisNav_Click(object sender, RoutedEventArgs e) => ShowAnalysisBoard();

    private void ShowAnalysisBoard()
    {
        // ShowHome 会把编辑页的浮层/套索/位图都收干净，同时顺手关掉分析台，
        // 所以顺序必须是「先回家，再开门」。
        ShowHome();

        AnalysisBoard.Visibility = Visibility.Visible;
        _analysisMode = true;

        // 左栏标一下「当前就在这个板块」，否则点进来后看不出自己在哪儿
        if (NavAnalysisIcon is not null)
        {
            NavAnalysisIcon.Foreground = Res("Accent");
            NavAnalysisText.Foreground = Res("Accent");
            NavAnalysisText.FontWeight = FontWeights.SemiBold;
        }

        RefreshAnalysisUi();
    }

    /// <summary>
    /// 分析台盖在「笔记卡片区」那格里，左栏和搜索框还是首页那一套，开着的时候
    /// 照样能点。那几个入口只换筛选、不换视图（见 <see cref="Nav_Click"/>），
    /// 不在这里把板子收掉，用户点「全部笔记」看到的是「底下列表换了，眼前还是
    /// 分析台」——就是「点了没反应」。0.9.105 修的正是这条。
    /// </summary>
    private void LeaveAnalysisIfOpen()
    {
        if (_analysisMode) HideAnalysisBoard();
    }

    private void HideAnalysisBoard()
    {
        if (AnalysisBoard is null) return;

        AnalysisBoard.Visibility = Visibility.Collapsed;
        _analysisMode = false;

        if (NavAnalysisIcon is not null)
        {
            NavAnalysisIcon.Foreground = Res("IconMuted");
            NavAnalysisText.Foreground = Res("TextPrimary");
            NavAnalysisText.FontWeight = FontWeights.Normal;
        }
    }

    // ==================== 列表 ====================

    private void RefreshAnalysisUi()
    {
        if (AnalysisCardHost is null) return;

        var papers = AnalysisPaperStore.All;
        var reports = ExamAnalysisStore.LoadAll();

        AnalysisCardHost.Children.Clear();

        var withReport = 0;
        foreach (var paper in papers)
        {
            reports.TryGetValue(paper.Id, out var report);
            if (report is not null) withReport++;

            AnalysisCardHost.Children.Add(BuildAnalysisCard(paper, report));
        }

        AnalysisEmptyHint.Visibility = papers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AnalysisSectionTitle.Text = papers.Count == 0
            ? "我的试卷"
            : $"我的试卷 · {papers.Count} 份";

        CountAnalysis.Text = withReport.ToString();
        AnalysisSubtitle.Text = papers.Count == 0
            ? "导入试卷照片或 PDF，AI 逐题判分、写解析"
            : withReport == 0
                ? $"已导入 {papers.Count} 份，点卡片上的「开始分析」逐份跑"
                : $"已出 {withReport} 份报告，报告可导出成 PDF 存档";
    }

    /// <summary>一张分析卡。有报告的显示得分率，没报告的显示「开始分析」。</summary>
    private FrameworkElement BuildAnalysisCard(AnalysisPaper paper, ExamAnalysisReport? report)
    {
        var root = new StackPanel { Spacing = 0 };

        // ---- 标题行 ----
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        head.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(paper.Title) ? "未命名试卷" : paper.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextPrimary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        var more = new Button
        {
            Width = 26,
            Height = 26,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            UseSystemFocusVisuals = false,
            Content = new FontIcon
            {
                Glyph = "\uE825",
                FontSize = 12,
                FontFamily = IconFace,
                Foreground = Res("IconMuted")
            }
        };
        ToolTipService.SetToolTip(more, "更多");
        more.Click += (_, _) => ShowExamFlyout(BuildAnalysisMenu(paper, report), more);
        // 和试卷库卡片同款：不拦 Tapped，点「⋯」会连带打开卡片
        more.Tapped += (_, e) => e.Handled = true;
        Grid.SetColumn(more, 1);
        head.Children.Add(more);

        root.Children.Add(head);

        // ---- 元信息 ----
        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(paper.Subject)) meta.Add(paper.Subject);
        if (paper.Pages > 0) meta.Add($"{paper.Pages} 页");
        meta.Add(paper.CreatedAt.ToString("M月d日"));
        if (paper.Source == "photo") meta.Add("照片");

        root.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", meta),
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            Margin = new Thickness(0, 3, 0, 0)
        });

        // ---- 分数 / 待分析 ----
        if (report is not null)
        {
            var scoreRow = new Grid { Margin = new Thickness(0, 11, 0, 0) };
            scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var hasScore = report.TotalScore > 0;
            var rate = hasScore ? report.ObtainedScore / report.TotalScore : 0;

            var pct = new TextBlock
            {
                Text = hasScore ? $"{(int)Math.Round(rate * 100)}%" : "—",
                FontSize = 25,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res("Accent"),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            scoreRow.Children.Add(pct);

            var score = new TextBlock
            {
                Text = hasScore
                    ? $"{FmtScore(report.ObtainedScore)} / {FmtScore(report.TotalScore)}"
                    : "卷面没标分值",
                FontSize = 12,
                Foreground = Res("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(8, 0, 0, 4)
            };
            Grid.SetColumn(score, 1);
            scoreRow.Children.Add(score);

            var wrong = new TextBlock
            {
                Text = $"错 {report.Questions.Count(q => q.Verdict is "wrong" or "unclear" or "blank")} · 共 {report.Questions.Count} 题",
                FontSize = 11.5,
                Foreground = Res("TextTertiary"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 4)
            };
            Grid.SetColumn(wrong, 2);
            scoreRow.Children.Add(wrong);

            root.Children.Add(scoreRow);
        }
        else
        {
            root.Children.Add(new TextBlock
            {
                Text = "还没分析 · 点卡片开始分析",
                FontSize = 12,
                Foreground = Res("TextTertiary"),
                Margin = new Thickness(0, 12, 0, 1)
            });
        }

        // ---- 操作行 ----
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            Margin = new Thickness(0, 12, 0, 0)
        };

        if (report is not null)
        {
            actions.Children.Add(LinkAction("看报告", () => _ = ShowExamReportAsync(report)));
            actions.Children.Add(LinkAction("编辑", () => _ = EditReportFromBoardAsync(report)));
            actions.Children.Add(LinkAction("导出 PDF", () => _ = ExportWithReviewAsync(
                report, ShowAnalysisToast,
                () => { if (_analysisMode) RefreshAnalysisUi(); })));
        }
        else
        {
            var run = new Button
            {
                Content = "开始分析",
                FontSize = 12.5,
                Padding = new Thickness(14, 5, 14, 6),
                CornerRadius = new CornerRadius(8),
                Background = Res("AccentSoft"),
                Foreground = Res("Accent"),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false
            };
            run.Tapped += (_, e) => e.Handled = true;
            run.Click += async (_, _) => await StartAnalysisAsync(paper);
            actions.Children.Add(run);
        }

        root.Children.Add(actions);

        var card = new Border
        {
            Width = 322,
            MinHeight = 152,          // 对齐卡片高度：一张有分数一张没分数时，底边不会参差
            Background = Res("Surface"),
            BorderThickness = new Thickness(1),
            BorderBrush = Res("Divider"),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 13, 12, 12),
            Child = root
        };

        // 整卡可点：有报告就打开报告，没有就开始分析
        card.Tapped += async (_, _) =>
        {
            if (report is not null) await ShowExamReportAsync(report);
            else await StartAnalysisAsync(paper);
        };

        return card;
    }

    /// <summary>分析台卡片上的「编辑」：改完顺手刷新板块，卡片上的分数立刻跟着变。</summary>
    private async Task EditReportFromBoardAsync(ExamAnalysisReport report)
    {
        if (!await EditExamReportAsync(report)) return;
        if (_analysisMode) RefreshAnalysisUi();
        ShowAnalysisToast("报告已按你的修改保存");
    }

    private HyperlinkButton LinkAction(string text, Action run)
    {
        var link = new HyperlinkButton
        {
            Content = text,
            FontSize = 12.5,
            Padding = new Thickness(0),
            Foreground = Res("Accent")
        };
        link.Tapped += (_, e) => e.Handled = true;
        link.Click += (_, _) => run();
        return link;
    }

    private static string FmtScore(double v) => v.ToString("0.##");

    private async Task StartAnalysisAsync(AnalysisPaper paper)
    {
        await RunAnalysisAsync(paper);
        if (_analysisMode) RefreshAnalysisUi();
    }

    private MenuFlyout BuildAnalysisMenu(AnalysisPaper paper, ExamAnalysisReport? report)
    {
        var flyout = new MenuFlyout();

        if (report is not null)
        {
            var open = new MenuFlyoutItem { Text = "查看报告", MinHeight = 42 };
            open.Click += async (_, _) => await ShowExamReportAsync(report);
            flyout.Items.Add(open);

            var edit = new MenuFlyoutItem { Text = "编辑报告内容", MinHeight = 42 };
            edit.Click += async (_, _) => await EditReportFromBoardAsync(report);
            flyout.Items.Add(edit);

            var pdf = new MenuFlyoutItem { Text = "导出 PDF", MinHeight = 42 };
            pdf.Click += async (_, _) => await ExportWithReviewAsync(
                report, ShowAnalysisToast,
                () => { if (_analysisMode) RefreshAnalysisUi(); });
            flyout.Items.Add(pdf);

            var redo = new MenuFlyoutItem { Text = "重新分析", MinHeight = 42 };
            redo.Click += async (_, _) =>
            {
                await RunAnalysisAsync(paper, force: true);
                if (_analysisMode) RefreshAnalysisUi();
            };
            flyout.Items.Add(redo);

            flyout.Items.Add(new MenuFlyoutSeparator());
        }
        else
        {
            var run = new MenuFlyoutItem { Text = "开始分析", MinHeight = 42 };
            run.Click += async (_, _) => await StartAnalysisAsync(paper);
            flyout.Items.Add(run);
        }

        var rename = new MenuFlyoutItem { Text = "重命名", MinHeight = 42 };
        rename.Click += async (_, _) => await RenameAnalysisPaperAsync(paper);
        flyout.Items.Add(rename);

        flyout.Items.Add(new MenuFlyoutSeparator());

        if (report is not null)
        {
            var delReport = new MenuFlyoutItem { Text = "删除报告（保留卷子）", MinHeight = 42 };
            delReport.Click += async (_, _) => await DeleteAnalysisReportAsync(paper);
            flyout.Items.Add(delReport);
        }

        var delPaper = new MenuFlyoutItem { Text = "删除这份试卷", MinHeight = 42 };
        delPaper.Click += async (_, _) => await DeleteAnalysisPaperAsync(paper);
        flyout.Items.Add(delPaper);

        return flyout;
    }

    private async Task RenameAnalysisPaperAsync(AnalysisPaper paper)
    {
        var box = new TextBox { Text = paper.Title, FontSize = 13, MaxLength = 80 };

        var panel = new StackPanel { Spacing = 10, Width = 360 };
        panel.Children.Add(box);

        var dialog = new FocusDialog
        {
            Title = "重命名试卷",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);
        dialog.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var name = box.Text.Trim();
        if (name.Length == 0) return;

        paper.Title = name;
        AnalysisPaperStore.Update(paper);

        // 报告标题跟着改，否则卡片叫新名、报告页顶还是旧名
        var report = ExamAnalysisStore.Load(paper.Id);
        if (report is not null)
        {
            report.Title = name;
            ExamAnalysisStore.Save(report);
        }

        RefreshAnalysisUi();
    }

    private async Task DeleteAnalysisReportAsync(AnalysisPaper paper)
    {
        var dialog = new FocusDialog
        {
            Title = "删除这份分析报告？",
            Content = $"「{paper.Title}」的报告会被删掉，试卷本身和原件都保留，"
                      + "以后还能重新分析。",
            PrimaryButtonText = "删除报告",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        ExamAnalysisStore.Delete(paper.Id);
        RefreshAnalysisUi();
    }

    private async Task DeleteAnalysisPaperAsync(AnalysisPaper paper)
    {
        var dialog = new FocusDialog
        {
            Title = "删除这份试卷？",
            Content = $"「{paper.Title}」的 PDF 和它的分析报告都会删掉，不能恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        ExamAnalysisStore.Delete(paper.Id);
        AnalysisPaperStore.Remove(paper.Id);   // 连 PDF 一起
        RefreshAnalysisUi();
    }

    private void ShowAnalysisToast(string text)
    {
        if (AnalysisToast is null) return;

        AnalysisToast.Text = text;
        AnalysisToast.Visibility = Visibility.Visible;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) => { timer.Stop(); AnalysisToast.Visibility = Visibility.Collapsed; };
        timer.Start();
    }

    // ==================== 从试卷库搬过来 ====================

    /// <summary>
    /// 试卷库右键「搬到试卷分析…」：把 exampdfs 里的 PDF 复制一份到 analysis/pdfs，
    /// 建成分析台自己的卷子。复制而不是引用 —— 之后删试卷库的卷子不能把分析台的也带走。
    /// </summary>
    private async Task MovePaperToAnalysisAsync(ExamPaper source)
    {
        var src = Path.Combine(NoteLibrary.Current.ExamPdfDir, source.NoteId + ".pdf");
        if (!File.Exists(src))
        {
            await ShowMessageAsync("找不到试卷原件", $"这份卷子的 PDF 不在了：\n{src}");
            return;
        }

        var title = string.IsNullOrWhiteSpace(source.Title) ? "未命名试卷" : source.Title;

        // 同一份卷子反复点「搬」不该搬出好几张一样的卡
        var dup = AnalysisPaperStore.All.FirstOrDefault(p => p.Title == title && p.Pages == source.Pages);
        if (dup is not null)
        {
            ShowAnalysisBoard();
            ShowAnalysisToast($"「{title}」已经在分析台里了");
            return;
        }

        var paper = new AnalysisPaper
        {
            Id = "ap" + Guid.NewGuid().ToString("N")[..10],
            Title = title,
            PdfRelPath = AnalysisPaperStore.NewPdfRelPath(),
            Source = source.Source == "photo" ? "photo" : "pdf",
            Subject = source.Subject == ExamSubjects.Other ? "" : source.Subject,
            Pages = source.Pages,
            CreatedAt = DateTime.Now
        };

        try
        {
            var dest = AnalysisPaperStore.AbsPath(paper);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(src, dest, overwrite: true);
            AnalysisPaperStore.Add(paper);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("搬不过来", ex.Message);
            return;
        }

        ShowAnalysisBoard();
        ShowAnalysisToast("已搬到分析台，点卡片上的「开始分析」");
    }

    // ==================== 导入 ====================

    private async void AnalysisImportPhoto_Click(object sender, RoutedEventArgs e) =>
        await PickAndAnalyzeAsync(photosOnly: true);

    private async void AnalysisImportPdf_Click(object sender, RoutedEventArgs e) =>
        await PickAndAnalyzeAsync(photosOnly: false);

    private async Task PickAndAnalyzeAsync(bool photosOnly)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = photosOnly
                    ? PickerLocationId.PicturesLibrary
                    : PickerLocationId.DocumentsLibrary
            };

            if (photosOnly)
                foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".heic", ".heif", ".webp" })
                    picker.FileTypeFilter.Add(ext);
            else
                picker.FileTypeFilter.Add(".pdf");

            // WinUI 3 不绑句柄会直接抛 0x80070578
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;

            await AnalysisImportAsync(
                files.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToList());
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("导入失败", ex.Message);
        }
    }

    /// <summary>
    /// 导入 → 只问一个名字 → 落成自己的卷子 →（只有一份就）直接分析。
    ///
    /// <para>分组规则和老师手上的东西对齐：照片不管几张都算**一份卷子的各页**（按文件名自然序合成一份 PDF）；
    /// PDF 一个文件就是一份。所以「拖十张照片」= 一份，「拖三个 PDF」= 三份。</para>
    /// </summary>
    private async Task AnalysisImportAsync(List<string> paths)
    {
        var images = paths.Where(ImageToPdf.IsImage)
                          .OrderBy(p => Path.GetFileName(p), NaturalNameComparer.Instance)
                          .ToList();

        var pdfs = paths.Where(p => p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(p => Path.GetFileName(p), NaturalNameComparer.Instance)
                        .ToList();

        if (images.Count == 0 && pdfs.Count == 0)
        {
            await ShowMessageAsync("没法分析", "请拖入图片或 PDF 文件。");
            return;
        }

        // 图片合成一份；每个 PDF 各一份
        var jobs = new List<(string Title, bool IsPhoto, List<string> Files)>();

        if (images.Count > 0)
            jobs.Add(("", true, images));

        foreach (var pdf in pdfs)
            jobs.Add((Path.GetFileNameWithoutExtension(pdf), false, [pdf]));

        // 只有一份才值得问名字；多份硬要一个名字反而别扭，各自用文件名
        if (jobs.Count == 1)
        {
            var fallback = jobs[0].Title.Length > 0
                ? jobs[0].Title
                : $"{DateTime.Today:M月d日} 试卷";

            var name = await AskAnalysisNameAsync(fallback, jobs[0].Files.Count, jobs[0].IsPhoto);
            if (name is null) return;

            jobs[0] = (name, jobs[0].IsPhoto, jobs[0].Files);
        }

        var made = new List<AnalysisPaper>();

        try
        {
            foreach (var job in jobs)
            {
                var paper = new AnalysisPaper
                {
                    Id = "ap" + Guid.NewGuid().ToString("N")[..10],
                    Title = job.Title,
                    PdfRelPath = AnalysisPaperStore.NewPdfRelPath(),
                    Source = job.IsPhoto ? "photo" : "pdf",
                    CreatedAt = DateTime.Now
                };

                var pdf = AnalysisPaperStore.AbsPath(paper);
                Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);

                if (job.IsPhoto)
                {
                    // 照片按扫描件增强（自动裁边 + 去阴影），再合成一份 A4 PDF
                    paper.Pages = ImageToPdf.Build(job.Files, pdf);
                }
                else
                {
                    File.Copy(job.Files[0], pdf, overwrite: true);
                    paper.Pages = CountPdfPages(pdf);
                }

                if (paper.Pages <= 0)
                    throw new InvalidOperationException(
                        Path.GetFileName(job.Files[0]) + " 里没读到可用的页面。");

                AnalysisPaperStore.Add(paper);
                made.Add(paper);
            }
        }
        catch (Exception ex)
        {
            // 已经建好的回滚掉，别在台上留半份打不开的卡
            foreach (var p in made) AnalysisPaperStore.Remove(p.Id);
            RefreshAnalysisUi();
            await ShowMessageAsync("导入失败", ex.Message);
            return;
        }

        RefreshAnalysisUi();

        if (made.Count == 1)
        {
            await StartAnalysisAsync(made[0]);
        }
        else
        {
            ShowAnalysisToast($"已导入 {made.Count} 份，点卡片上的「开始分析」逐个跑");
        }
    }

    /// <summary>
    /// 导入时唯一要填的东西：名字。默认值已经填好（照片用日期，PDF 用文件名），
    /// 回车就过 —— 科目、学期这些一概不问，科目交给 AI 认。
    /// </summary>
    private async Task<string?> AskAnalysisNameAsync(string defaultName, int fileCount, bool isPhoto)
    {
        var panel = new StackPanel { Spacing = 10, Width = 360 };

        panel.Children.Add(new TextBlock
        {
            Text = isPhoto
                ? $"{fileCount} 张照片会按顺序合成一份 PDF，再逐页分析。"
                : "这个 PDF 会存进分析台，逐页分析。",
            FontSize = 12,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap
        });

        var box = new TextBox
        {
            Text = defaultName,
            FontSize = 13,
            MaxLength = 80,
            Header = "试卷名称"
        };

        panel.Children.Add(box);
        panel.Children.Add(new TextBlock
        {
            Text = "只需要起个名字，其他都不用填。",
            FontSize = 11.5,
            Foreground = Res("TextTertiary")
        });

        var dialog = new FocusDialog
        {
            Title = "导入到这里分析",
            Content = panel,
            PrimaryButtonText = "导入并分析",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);
        dialog.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        var name = box.Text.Trim();
        return name.Length == 0 ? defaultName : name;
    }

    private static int CountPdfPages(string path)
    {
        try
        {
            using var doc = PdfDocument.Open(path);
            return doc.PageCount;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>照片默认按文件名自然序：page2 排在 page10 前面，而不是字典序反过来。</summary>
    private sealed class NaturalNameComparer : IComparer<string>
    {
        public static readonly NaturalNameComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            x ??= "";
            y ??= "";

            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                {
                    var si = i;
                    var sj = j;
                    while (i < x.Length && char.IsDigit(x[i])) i++;
                    while (j < y.Length && char.IsDigit(y[j])) j++;

                    var nx = long.TryParse(x[si..i], out var a) ? a : 0;
                    var ny = long.TryParse(y[sj..j], out var b) ? b : 0;
                    if (nx != ny) return nx.CompareTo(ny);
                }
                else
                {
                    var c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                    if (c != 0) return c;
                    i++;
                    j++;
                }
            }

            return (x.Length - i).CompareTo(y.Length - j);
        }
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 截图自检：分析台要同时立得住「已出报告的卡」和「还没分析的卡」。
    /// 造两份假卷子（一份带报告）→ 渲 PNG → 自己清干净。全程只碰 analysis 目录。
    /// </summary>
    public async Task AnalysisShotForTestAsync(string outDir)
    {
        PurgeShotPapers();

        var made = new List<AnalysisPaper>();
        ExamAnalysisReport? shotReport = null;

        try
        {
            Directory.CreateDirectory(outDir);
            ShowAnalysisBoard();

            var titles = new[] { "九年级物理 · 期中质量检测", "八年级物理 · 单元测验" };

            for (var i = 0; i < titles.Length; i++)
            {
                var img = Path.Combine(Path.GetTempPath(), "focusnote-analysis-shot", $"s{i}.jpg");
                Directory.CreateDirectory(Path.GetDirectoryName(img)!);
                MakeProbeImage(img, i + 1);

                var paper = new AnalysisPaper
                {
                    Id = "shot" + DateTime.Now.ToString("HHmmss") + i,
                    Title = titles[i],
                    PdfRelPath = AnalysisPaperStore.NewPdfRelPath(),
                    Source = "photo",
                    Subject = "物理",
                    Pages = 1,
                    CreatedAt = DateTime.Today.AddDays(-i * 3)
                };

                var pdf = AnalysisPaperStore.AbsPath(paper);
                Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);
                ImageToPdf.Build([img], pdf);
                AnalysisPaperStore.Add(paper);
                made.Add(paper);

                if (i == 0)
                {
                    var report = BuildLongProbeReport();
                    report.Id = "a" + DateTime.Now.ToString("HHmmss");
                    report.PaperId = paper.Id;
                    report.Title = paper.Title;

                    // 30 题：正是一份真实卷子的量。截图要看的就是「题多的时候还挤不挤」，
                    // 拿四道题的假数据拍出来永远是好看的。
                    report.TotalScore = report.Questions.Sum(q => q.FullScore);
                    report.ObtainedScore = report.Questions.Sum(q => q.Score);
                    report.Summary = "整体掌握尚可：选择题正确率较高，浮力与压强的综合计算失分集中在第 3、6、9 题。\n\n"
                                     + "下一步建议：① 把 F=ρgV 与 p=ρgh 的适用条件各默写一遍；"
                                     + "② 每天两道浮力综合题，先画受力图再列式；③ 实验题留意单位换算（cm² → m²）。";
                    ExamAnalysisStore.Save(report);
                    shotReport = report;
                }
            }

            RefreshAnalysisUi();
            await Task.Delay(700);

            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(AnalysisBoard);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();
            var file = Path.Combine(outDir, "analysis-board.png");

            using (var stream = File.Create(file))
            {
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                    Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
                encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                    (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
            }

            InkProbe.Log($"ANALYSIS-SHOT ok {bitmap.PixelWidth}x{bitmap.PixelHeight} "
                         + $"cards={AnalysisCardHost.Children.Count} -> {file}");

            // 再拍一张整窗：左栏的「试卷分析」入口和这一层是一起看的，单拍右半边看不出关系
            var full = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await full.RenderAsync(Root);
            var fullPixels = (await full.GetPixelsAsync()).ToArray();
            var fullFile = Path.Combine(outDir, "analysis-board-full.png");
            using (var stream = File.Create(fullFile))
            {
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                    Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
                encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                    (uint)full.PixelWidth, (uint)full.PixelHeight, 96, 96, fullPixels);
                await encoder.FlushAsync();
            }
            InkProbe.Log($"ANALYSIS-SHOT full {full.PixelWidth}x{full.PixelHeight} -> {fullFile}");

            // 报告面板也拍一张：新加的「导出 PDF」在底部那一行，得确认没被挤出卡片
            if (shotReport is not null)
            {
                var opening = ShowExamReportAsync(shotReport);
                await Task.Delay(2200);

                var panelFile = "none";
                if (FocusDialog.Top?.Card is { } card)
                {
                    var shot = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await shot.RenderAsync(card);
                    var bytes = (await shot.GetPixelsAsync()).ToArray();
                    panelFile = Path.Combine(outDir, "analysis-report-panel.png");

                    using (var stream = File.Create(panelFile))
                    {
                        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
                        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                            (uint)shot.PixelWidth, (uint)shot.PixelHeight, 96, 96, bytes);
                        await encoder.FlushAsync();
                    }

                    panelFile = $"{shot.PixelWidth}x{shot.PixelHeight} {panelFile}";
                }

                FocusDialog.CloseAll();
                try { await opening; } catch { }
                InkProbe.Log($"ANALYSIS-SHOT panel {panelFile}");
            }

            // 导入命名对话框也拍一张：这是 0.9.100 的主改动，只有名字一个输入框
            await ShotNameDialogAsync(outDir);

            // 编辑报告（0.9.104）：两页都要拍，卷面页看字段顺序，逐题页看长文本会不会挤
            if (shotReport is not null)
                await ShotReportEditorAsync(shotReport, outDir);

            // 叠加场景：报告面板开着时再开「导出前检查内容」，确认新流程里第二层盖得上去
            if (shotReport is not null)
                await ShotExportReviewAsync(shotReport, outDir);

            // 0.9.105：「进了分析台，再点左栏『全部笔记』没反应」的守门断言。
            // 必须走真实 Click 通道（Nav_Click），别直接调 HideAnalysisBoard ——
            // 要守的正是「导航处理忘了收板子」这条回归。
            Nav_Click(NavAll, new RoutedEventArgs());
            var navClosed = AnalysisBoard.Visibility == Visibility.Collapsed && !_analysisMode;
            InkProbe.Log($"ANALYSIS-SHOT nav-all closed={navClosed} "
                         + $"board={AnalysisBoard.Visibility} analysisMode={_analysisMode}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("ANALYSIS-SHOT fail " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            foreach (var paper in made)
            {
                ExamAnalysisStore.Delete(paper.Id);
                AnalysisPaperStore.Remove(paper.Id);
            }

            RefreshAnalysisUi();
        }
    }

    /// <summary>单独拍「只问名字」的导入框，确认没有残留的科目/学期控件。</summary>
    private async Task ShotNameDialogAsync(string outDir)
    {
        try
        {
            var opening = AskAnalysisNameAsync("11月30日 试卷", 3, isPhoto: true);
            await Task.Delay(1200);

            var path = "none";
            if (FocusDialog.Top?.Card is { } card)
            {
                var shot = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await shot.RenderAsync(card);
                var bytes = (await shot.GetPixelsAsync()).ToArray();
                path = Path.Combine(outDir, "analysis-import-name.png");

                using (var stream = File.Create(path))
                {
                    var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                        Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
                    encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                        Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                        (uint)shot.PixelWidth, (uint)shot.PixelHeight, 96, 96, bytes);
                    await encoder.FlushAsync();
                }

                path = $"{shot.PixelWidth}x{shot.PixelHeight} {path}";
            }

            FocusDialog.CloseAll();
            try { await opening; } catch { }
            InkProbe.Log($"ANALYSIS-SHOT name-dialog {path}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("ANALYSIS-SHOT name-dialog fail " + ex.Message);
        }
    }

    /// <summary>
    /// 拍「编辑报告内容」的两页。用草稿副本建界面，点不点保存都不影响真报告 ——
    /// 截图探针跑到这里时 shotReport 是 30 题的样张，正好看逐题页的长文本会不会挤。
    /// </summary>
    private async Task ShotReportEditorAsync(ExamAnalysisReport report, string outDir)
    {
        foreach (var (tab, name) in new[] { (0, "analysis-editor-sheet.png"), (1, "analysis-editor-questions.png") })
        {
            try
            {
                var draft = ExamAnalysisStore.Clone(report);
                var view = BuildReportEditor(draft, out _, tab);

                var dialog = new FocusDialog
                {
                    Title = "编辑报告内容",
                    Content = view,
                    PrimaryButtonText = "保存",
                    CloseButtonText = "取消",
                    XamlRoot = Root.XamlRoot
                };
                dialog.Resources["ContentDialogMaxWidth"] = ReportEditorWidth + 60;
                dialog.Resources["ContentDialogMinWidth"] = ReportEditorWidth + 60;
                StyleDialog(dialog);

                var opening = dialog.ShowAsync();
                await Task.Delay(1000);

                var path = "none";
                if (dialog.Card is { } card)
                {
                    var shot = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await shot.RenderAsync(card);
                    var bytes = (await shot.GetPixelsAsync()).ToArray();
                    path = Path.Combine(outDir, name);

                    using (var stream = File.Create(path))
                    {
                        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
                        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                            (uint)shot.PixelWidth, (uint)shot.PixelHeight, 96, 96, bytes);
                        await encoder.FlushAsync();
                    }

                    path = $"{shot.PixelWidth}x{shot.PixelHeight} {path}";
                }

                dialog.Hide();
                try { await opening; } catch { }
                InkProbe.Log($"ANALYSIS-SHOT editor-tab{tab} {path}");
            }
            catch (Exception ex)
            {
                InkProbe.Log($"ANALYSIS-SHOT editor-tab{tab} fail {ex.GetType().Name} {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 「导出前检查内容」压在报告面板上时的样子。两层弹窗是新流程的常态
    /// （面板 → 导出 → 编辑窗），自检顺手确认第二层真的盖在上面、能单独关掉。
    /// </summary>
    private async Task ShotExportReviewAsync(ExamAnalysisReport report, string outDir)
    {
        try
        {
            var panel = ShowExamReportAsync(report);
            await Task.Delay(1200);

            var review = ShowReportEditorDialogAsync(report, "导出前检查内容", "保存并导出");
            await Task.Delay(1200);

            var layers = FocusDialog.OpenCount;
            var path = "none";
            if (FocusDialog.Top?.Card is { } card)
            {
                var shot = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await shot.RenderAsync(card);
                var bytes = (await shot.GetPixelsAsync()).ToArray();
                path = Path.Combine(outDir, "analysis-export-review.png");

                using (var stream = File.Create(path))
                {
                    var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                        Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
                    encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                        Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                        (uint)shot.PixelWidth, (uint)shot.PixelHeight, 96, 96, bytes);
                    await encoder.FlushAsync();
                }

                path = $"{shot.PixelWidth}x{shot.PixelHeight} {path}";
            }

            FocusDialog.CloseAll();
            try { await review; } catch { }
            try { await panel; } catch { }
            InkProbe.Log($"ANALYSIS-SHOT export-review layers={layers} {path}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"ANALYSIS-SHOT export-review fail {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>上一轮被强杀留下的截图演示卷子（Id 以 shot 打头）。</summary>
    private static void PurgeShotPapers()
    {
        foreach (var paper in AnalysisPaperStore.All.Where(p => p.Id.StartsWith("shot", StringComparison.Ordinal)).ToList())
        {
            ExamAnalysisStore.Delete(paper.Id);
            AnalysisPaperStore.Remove(paper.Id);
        }
    }

    // ---------- 拖放 ----------
    private void AnalysisDropZone_DragEnter(object sender, DragEventArgs e)
    {
        if (!_analysisMode || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is { } ui)
        {
            ui.Caption = "导入并分析试卷";
            ui.IsCaptionVisible = true;
        }
        AnalysisDropHint.Visibility = Visibility.Visible;
    }

    private void AnalysisDropZone_DragLeave(object sender, DragEventArgs e) =>
        AnalysisDropHint.Visibility = Visibility.Collapsed;

    private void AnalysisDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (!_analysisMode) return;

        // 每次移动都要重设，只设 DragEnter 会让光标闪成「禁止」
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null) e.DragUIOverride.Caption = "松手导入并分析";
    }

    private async void AnalysisDropZone_Drop(object sender, DragEventArgs e)
    {
        AnalysisDropHint.Visibility = Visibility.Collapsed;
        if (!_analysisMode) return;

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
                await ShowMessageAsync("没法分析", "请拖入图片或 PDF 文件。");
                return;
            }

            if (accepted.Count < paths.Count)
                await ShowMessageAsync("部分文件跳过",
                    $"只支持图片和 PDF，已跳过 {paths.Count - accepted.Count} 个文件。");

            await AnalysisImportAsync(accepted);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("导入失败", ex.Message);
        }
    }
}
