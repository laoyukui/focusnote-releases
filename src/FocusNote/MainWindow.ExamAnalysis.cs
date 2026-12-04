using System.Text;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;

namespace FocusNote;

/// <summary>
/// 试卷分析（0.9.98，0.9.100 起独立成板块）：导入 → 逐页出图 → DeepSeek 识别判分 →
/// 结构化报告落到本地 → WebView2 + KaTeX 展示，老师能手动改分。
///
/// <para>0.9.100 起**只吃 <see cref="AnalysisPaper"/>**：分析台有自己的卷子清单
/// （library/analysis），不再借试卷库的 ExamPaper。导入只要一个名字，科目交给 AI 认。</para>
///
/// <para>
/// 刻意不复用 <see cref="ShowAiAnswerPanelAsync"/>：那套面板的「贴到题目旁」依赖套索选区
/// （_lassoOwner / _aiTargetRegion），而试卷是从卡片发起的，根本没有选区。
/// 但它的 WebView2 初始化、KaTeX 离线资源、截图都复用，公式显示口径保持一致。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 出图长边。1600 对一页 A4 约等于 190 DPI，题号和手写答案都读得清；
    /// 再大只会让上传变慢（0.9.99 用 1600 的 PNG 是 4 MB 一页，够把连接撑断）。
    /// </summary>
    private const int AnalysisPagePixelWidth = 1600;

    /// <summary>JPEG 质量。80 时一页 200~400 KB，视觉模型看不出和 PNG 的差别。</summary>
    private const int AnalysisJpegQuality = 80;

    /// <summary>当前正在看的报告，改分后要重新渲染。</summary>
    private ExamAnalysisReport? _examReport;

    private FocusDialog? _examReportDialog;

    // ==================== 主流程 ====================

    /// <summary>分析进行中标记：一份卷子只能有一个分析在跑，否则两个请求会互相盖报告。</summary>
    private bool _analysisRunning;

    /// <summary>
    /// 分析入口：分析台上点一张卡进来。
    /// 已有报告且没要求重做时直接打开，不浪费一次 API 请求。
    /// </summary>
    private async Task RunAnalysisAsync(AnalysisPaper paper, bool force = false)
    {
        if (_analysisRunning) return;

        _analysisRunning = true;
        try
        {
            await RunAnalysisCoreAsync(paper, force);
        }
        finally
        {
            _analysisRunning = false;
        }
    }

    private async Task RunAnalysisCoreAsync(AnalysisPaper paper, bool force)
    {
        if (!force && ExamAnalysisStore.Exists(paper.Id))
        {
            var saved = ExamAnalysisStore.Load(paper.Id);
            if (saved is not null)
            {
                await ShowExamReportAsync(saved);
                return;
            }
        }

        AiCredentials.EnsureLoaded();
        if (!AiCredentials.HasKey)
        {
            await PromptForApiKeyAsync();
            return;
        }

        var pdf = AnalysisPaperStore.AbsPath(paper);
        if (!File.Exists(pdf))
        {
            await ShowMessageAsync("找不到试卷原件", $"这份卷子的 PDF 不在了：\n{pdf}");
            return;
        }

        using var cts = new CancellationTokenSource();

        // 进度对话框。取消必须真能中断逐页循环，不能只关窗口让它继续烧钱
        var label = new TextBlock
        {
            Text = "正在准备试卷页面…",
            FontSize = 13,
            Foreground = Res("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 320
        };
        var ring = new ProgressRing
        {
            IsActive = true, Width = 28, Height = 28,
            Foreground = Res("Accent"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(ring);
        row.Children.Add(label);

        var busy = new FocusDialog
        {
            Title = "试卷分析中",
            Content = row,
            CloseButtonText = "取消",
            XamlRoot = Root.XamlRoot,
            // 0.9.101：一页要几十秒、真花钱。手一滑点到遮盖层就关掉，用户以为分析断了，
            // 实际请求还在后台跑，再点一次就是两份同时烧。
            LockOpen = true
        };
        StyleDialog(busy);

        // 取消按钮是唯一出口：先收窗再取消，用户点完立刻有反馈，
        // 网络请求那边由 cts 在下一个检查点退出。
        busy.CloseButtonClick += (_, _) => { cts.Cancel(); busy.Hide(); };

        var op = busy.ShowAsync();

        ExamAnalysisReport? report = null;
        string? error = null;

        try
        {
            // 出图在后台线程：PDFium 串行渲染，一页几百毫秒，不能卡 UI。
            // 报告里的图必须和屏幕上看到的一致，所以 ink 一并叠进去（老师可能已在卷上批注过）。
            var pages = await RenderExamPagesForAnalysisAsync(pdf, paper.Id, cts.Token);

            label.Text = pages.Count > 1
                ? $"正在读第 1/{pages.Count} 页，一页大约 20~60 秒…"
                : "正在读题并判分，大约需要 20~60 秒…";

            var answer = await AiClient.AnalyzeAsync(
                pages, paper.Subject, AiCredentials.Settings, AiCredentials.ApiKey, cts.Token,
                progress: (done, total, note) =>
                {
                    // note 有值说明在续读或分批判分，直接用它 —— 那种阶段 done/total 是题数不是页数
                    label.Text = note
                                 ?? (total > 1
                                     ? $"正在读第 {done}/{total} 页，一页大约 20~60 秒…"
                                     : "正在读题并判分，大约需要 20~60 秒…");
                });

            if (!answer.Ok)
            {
                error = answer.Error;
            }
            else
            {
                var model = AiCredentials.Settings.TwoStage
                    ? AiCredentials.Settings.ProModel
                    : AiCredentials.Settings.Model;

                report = ExamAnalysisStore.ParseAiJson(answer.Text, paper, pages.Count, model);
                ExamAnalysisStore.Save(report);

                // 导入时没问科目，模型认出来就写回清单，卡片上能显示
                if (string.IsNullOrWhiteSpace(paper.Subject)
                    && !string.IsNullOrWhiteSpace(report.Subject))
                {
                    paper.Subject = report.Subject;
                    AnalysisPaperStore.Update(paper);
                }

                // 分析台开着就顺手刷新，报告卡片立刻从「还没分析」变成得分卡
                if (_analysisMode) RefreshAnalysisUi();

                InkProbe.Log($"EXAM-ANALYZE saved paper={paper.Id} q={report.Questions.Count} "
                            + $"score={report.ScoreText} chars={answer.Text.Length}");
            }
        }
        catch (OperationCanceledException)
        {
            error = "已取消。";
        }
        catch (Exception ex)
        {
            InkProbe.Log($"EXAM-ANALYZE fail {ex.GetType().Name} {ex.Message}");
            error = $"{ex.GetType().Name}：{ex.Message}";
        }
        finally
        {
            try { busy.Hide(); } catch { }
        }

        try { await op; } catch { }

        if (error is not null)
        {
            await ShowMessageAsync("没能分析出来", error);
            return;
        }

        if (report is not null)
            await ShowExamReportAsync(report);
    }

    /// <summary>
    /// 逐页渲染成 JPEG。PDFium 必须串行，所以这里一条线走完，不开 Parallel。
    /// 图片落到临时目录而不是库里：分析报告只留 JSON，不把几百 KB 的图塞进备份。
    /// </summary>
    private static async Task<List<byte[]>> RenderExamPagesForAnalysisAsync(
        string pdf, string paperId, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "focusnote-exam-analysis", paperId);
        Directory.CreateDirectory(dir);

        // 清掉上一次的页图，避免份数变了留下旧页（顺带清 0.9.99 遗留的 PNG）
        foreach (var old in Directory.GetFiles(dir, "page-*.*"))
            try { File.Delete(old); } catch { }

        return await Task.Run(() =>
        {
            var result = new List<byte[]>();
            using var doc = PdfDocument.Open(pdf);

            for (var i = 0; i < doc.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();

                var path = Path.Combine(dir, $"page-{i + 1:D2}.jpg");
                doc.RenderPageToJpeg(i, AnalysisPagePixelWidth, null, path, AnalysisJpegQuality);
                result.Add(File.ReadAllBytes(path));

                InkProbe.Log($"EXAM-ANALYZE render {i + 1}/{doc.PageCount} "
                            + $"bytes={result[^1].Length}");
            }

            return result;
        }, ct);
    }

    // ==================== 报告面板 ====================

    /// <summary>一条题目在面板里的三件套：整行（用来筛选）、详情（用来展开）、是否要复核。</summary>
    private sealed class ReportRow
    {
        public required FrameworkElement Host { get; init; }
        public required FrameworkElement Detail { get; init; }
        public required bool NeedsLook { get; init; }
    }

    private async Task ShowExamReportAsync(ExamAnalysisReport report, bool probeOnly = false)
    {
        _examReport = report;

        var body = new StackPanel { Spacing = 10, Width = AiPanelWidth };

        // 弹窗卡片的可用高度大约是这个数：FocusDialog 居中时把卡片限在 hostH-176 上下，
        // 标题行 + 底部三个按钮 + 内边距再吃掉约 150，报告头部（标题/得分/总评/薄弱点）约 300。
        var hostH = Root.ActualHeight > 200 ? Root.ActualHeight : 900;
        var listH = Math.Clamp(hostH - 620, 190, 520);

        // 0.9.104：改完内容以后在**原地**重画面板，不再关窗再开
        // （以前改完分旧面板直接 Hide，用户以为报告被关掉了，还得回首页再点一次）。
        void Fill()
        {
            body.Children.Clear();
            body.Children.Add(BuildReportView(report, listH, Fill));

            // 底部只留一句免责提示。「导出 PDF」已经挪到工具条右端（底边会被滚动区挤出去）。
            body.Children.Add(new TextBlock
            {
                Text = "AI 判分仅供参考。点「编辑报告」可以改总评、薄弱点和任意一道题，"
                       + "导出的 PDF 就是改完的样子。",
                FontSize = 11.5,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        Fill();

        var dialog = new FocusDialog
        {
            Title = "试卷分析报告",
            Content = body,
            PrimaryButtonText = "编辑报告",
            SecondaryButtonText = "复制文字",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        dialog.Resources["ContentDialogMaxWidth"] = AiPanelWidth + 60;
        dialog.Resources["ContentDialogMinWidth"] = AiPanelWidth + 60;
        StyleDialog(dialog);
        _examReportDialog = dialog;

        dialog.SecondaryButtonClick += (_, args) =>
        {
            try
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(ExamAnalysisStore.ToMarkdown(report));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            }
            catch (Exception ex) { InkProbe.Log($"EXAM-REPORT copy fail {ex.Message}"); }
            args.Cancel = true;
            ShowReportHint("已复制到剪贴板");
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;   // 编辑完要留在面板里看新结果
            if (!await EditExamReportAsync(report)) return;

            Fill();
            ShowReportHint("已保存，报告已按你的修改刷新");

            // 分析台开着的话，卡片上的分数也得跟着变
            if (_analysisMode) RefreshAnalysisUi();
        };

        if (probeOnly)
        {
            // 探针：弹窗构造成功就够，故意不 Show，否则会一直等人点关闭
            var ok = dialog.Title == "试卷分析报告" && body.Children.Count >= 2;
            InkProbe.Log($"EXAM-REPORT-PROBE card built={ok}");
            _examReportDialog = null;
            _examReport = null;
            return;
        }

        await dialog.ShowAsync();

        _examReportDialog = null;
        _examReport = null;
    }

    /// <summary>
    /// 报告正文：得分卡 + 总评 + 薄弱点 + 一行一题的清单。
    ///
    /// <para>0.9.101 从 WebView2 换成原生控件。原因不是「不想用网页」，而是实测这台机器上
    /// WebView2 连 <c>NavigateToString("ok")</c> 都报 ConnectionAborted，报告每次都退回
    /// 一大段 Markdown 文字 —— 用户看到的「内容太多」就是那个兜底。</para>
    ///
    /// <para>原生渲染还顺手解决了另一个问题：网页要等 WebView2 起来（一两秒，冷启动更久），
    /// 而这里点开就是最终样子。代价是公式降级成 Unicode（ρ、x²、√3），
    /// 和导出的 PDF 用的是同一套转换，两边看起来一致。</para>
    /// </summary>
    private FrameworkElement BuildReportView(
        ExamAnalysisReport report, double listHeight = 520, Action? rebuild = null)
    {
        var dark = ThemeService.IsDark;
        var ink = Res("TextPrimary");
        var muted = Res("TextTertiary");
        var accent = Res("Accent");

        var okBrush = new SolidColorBrush(dark ? Col(0x5F, 0xC4, 0x92) : Col(0x1B, 0x7F, 0x4B));
        var badBrush = new SolidColorBrush(dark ? Col(0xEE, 0x83, 0x79) : Col(0xC0, 0x39, 0x2B));
        var midBrush = new SolidColorBrush(dark ? Col(0xD9, 0xA4, 0x41) : Col(0xA8, 0x6A, 0x0B));

        var stack = new StackPanel { Spacing = 12 };

        // ---------- 头部 ----------
        var head = new StackPanel { Spacing = 3 };
        head.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(report.Title) ? "未命名试卷" : report.Title,
            FontSize = 17,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ink,
            TextWrapping = TextWrapping.Wrap
        });

        head.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", new[]
            {
                report.Subject,
                report.Pages > 0 ? $"{report.Pages} 页" : "",
                $"{report.Questions.Count} 题",
                report.CreatedAt.ToString("M月d日 HH:mm")
            }.Where(s => !string.IsNullOrWhiteSpace(s))),
            FontSize = 11.5,
            Foreground = muted
        });

        if (report.TotalScore > 0)
        {
            var scoreRow = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 7, 0, 0) };
            scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var big = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            big.Children.Add(new TextBlock
            {
                Text = report.ObtainedScore.ToString("G"),
                FontSize = 32,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ink
            });
            big.Children.Add(new TextBlock
            {
                Text = $"/ {report.TotalScore:G}",
                FontSize = 12.5,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 5)
            });
            scoreRow.Children.Add(big);

            var pct = Math.Clamp(report.ObtainedScore / report.TotalScore * 100, 0, 100);
            var bar = new ProgressBar
            {
                Value = pct,
                Minimum = 0,
                Maximum = 100,
                Height = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = accent
            };
            Grid.SetColumn(bar, 1);
            scoreRow.Children.Add(bar);

            var rate = new TextBlock
            {
                Text = $"{pct:0}%",
                FontSize = 11.5,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(rate, 2);
            scoreRow.Children.Add(rate);

            head.Children.Add(scoreRow);
        }

        if (report.Partial && !string.IsNullOrWhiteSpace(report.Note))
        {
            head.Children.Add(new Border
            {
                Background = new SolidColorBrush(dark ? Col(0x2A, 0x24, 0x14) : Col(0xFD, 0xF6, 0xE3)),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 6, 0, 0),
                Child = new TextBlock
                {
                    Text = "⚠ " + report.Note,
                    FontSize = 12,
                    Foreground = midBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }

        stack.Children.Add(head);

        // ---------- 总评 ----------
        if (!string.IsNullOrWhiteSpace(report.Summary))
        {
            stack.Children.Add(Section("总评", new TextBlock
            {
                Text = ExamAnalysisPdf.Plain(report.Summary),
                FontSize = 12.5,
                LineHeight = 21,
                Foreground = ink,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }, muted));
        }

        // ---------- 薄弱知识点 ----------
        if (report.WeakPoints.Count > 0)
        {
            var chips = new Views.WrapPanel { HorizontalSpacing = 0, VerticalSpacing = 0 };
            foreach (var w in report.WeakPoints)
            {
                chips.Children.Add(new Border
                {
                    Background = Res("Divider"),
                    CornerRadius = new CornerRadius(11),
                    Padding = new Thickness(9, 2, 9, 3),
                    Margin = new Thickness(0, 0, 6, 6),
                    Child = new TextBlock { Text = w, FontSize = 11.5, Foreground = ink }
                });
            }
            stack.Children.Add(Section("薄弱知识点", chips, muted));
        }

        // ---------- 逐题清单 ----------
        var rows = new List<ReportRow>();
        var list = new StackPanel { Spacing = 0 };

        if (report.Questions.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "没有读到题目。可能是照片太糊或页面空白，重拍后再试。",
                FontSize = 12.5,
                Foreground = muted,
                Margin = new Thickness(0, 12, 0, 12),
                TextWrapping = TextWrapping.Wrap
            });
        }

        foreach (var q in report.Questions)
        {
            var (brush, mark) = q.Verdict switch
            {
                "right" => (okBrush, "✓"),
                "wrong" => (badBrush, "✗"),
                "partial" => (midBrush, "−"),
                "blank" => (new SolidColorBrush(Col(0x98, 0xA0, 0xA6)), "○"),
                _ => (new SolidColorBrush(Col(0x98, 0xA0, 0xA6)), "?")
            };

            var detail = BuildQuestionDetail(q, report, okBrush, badBrush, accent, muted);
            detail.Visibility = Visibility.Collapsed;

            var chev = new TextBlock
            {
                Text = "›",
                FontSize = 13,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = new RotateTransform()
            };

            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(2, 7, 2, 7) };
            for (var c = 0; c < 6; c++)
                row.ColumnDefinitions.Add(new ColumnDefinition
                {
                    // 只有「知识点」那一列吃掉剩余宽度，得分和题号都按内容宽，靠左排齐
                    Width = c == 4 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
                });

            var no = new TextBlock
            {
                Text = q.No,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ink,
                MinWidth = 26,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(no);

            var type = new TextBlock
            {
                Text = q.Type,
                FontSize = 11,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = string.IsNullOrWhiteSpace(q.Type) ? Visibility.Collapsed : Visibility.Visible
            };
            Grid.SetColumn(type, 1);
            row.Children.Add(type);

            var badge = new Border
            {
                BorderBrush = brush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(6, 0, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = mark, FontSize = 10.5, Foreground = brush }
            };
            Grid.SetColumn(badge, 2);
            row.Children.Add(badge);

            var score = new TextBlock
            {
                Text = q.FullScore > 0 ? $"{q.Score:G} / {q.FullScore:G}" : "",
                FontSize = 11.5,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 34
            };
            Grid.SetColumn(score, 3);
            row.Children.Add(score);

            var kn = new TextBlock
            {
                Text = string.Join("、", q.Knowledge),
                FontSize = 11.5,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap
            };
            Grid.SetColumn(kn, 4);
            row.Children.Add(kn);

            var tail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            if (q.Confidence < 0.6)
            {
                tail.Children.Add(new TextBlock
                {
                    Text = "待核",
                    FontSize = 10.5,
                    Foreground = midBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            tail.Children.Add(chev);
            Grid.SetColumn(tail, 5);
            row.Children.Add(tail);

            // 整行做成按钮：命中区域比只点小箭头大得多，触摸屏上不至于点不中
            var hit = new Button
            {
                Content = row,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };

            var item = new StackPanel();
            item.Children.Add(hit);
            item.Children.Add(new Border
            {
                Height = 1,
                Background = Res("Divider"),
                Margin = new Thickness(0, 0, 0, 0)
            });
            item.Children.Add(detail);

            // 展开 / 收起：箭头转 90°，详情显示在分隔线下面
            hit.Click += (_, _) =>
            {
                var open = detail.Visibility == Visibility.Visible;
                detail.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
                if (chev.RenderTransform is RotateTransform rt)
                {
                    rt.Angle = open ? 0 : 90;
                    chev.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
                }
            };

            list.Children.Add(item);
            rows.Add(new ReportRow { Host = item, Detail = detail, NeedsLook = q.Verdict != "right" });
        }

        // ---------- 工具条 + 滚动区 ----------
        var look = rows.Count(static r => r.NeedsLook);

        var tools = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var allBtn = ToolButton($"全部 {report.Questions.Count}", true, accent, muted);
        tools.Children.Add(allBtn);

        var lookBtn = ToolButton($"要看 {look}", false, accent, muted);
        lookBtn.IsEnabled = look > 0;
        Grid.SetColumn(lookBtn, 1);
        tools.Children.Add(lookBtn);

        var expandBtn = ToolButton("全部展开", false, accent, muted);
        Grid.SetColumn(expandBtn, 5);
        tools.Children.Add(expandBtn);

        // 「编辑」「导出 PDF」都放在工具条右端，不放底部 —— 底部那行在 900 高的窗口里会被挤到
        // 滚动区外面（0.9.102 用户反馈「没有导出按钮」就是这么来的），工具条永远在第一屏。
        var editLink = new HyperlinkButton
        {
            Content = "编辑",
            FontSize = 12,
            Padding = new Thickness(8, 2, 4, 2),
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(editLink, "改总评、薄弱点和任意一道题，导出的 PDF 就是改后的样子");
        editLink.Click += async (_, _) =>
        {
            if (await EditExamReportAsync(report)) rebuild?.Invoke();
        };
        Grid.SetColumn(editLink, 3);
        tools.Children.Add(editLink);

        var exportLink = new HyperlinkButton
        {
            Content = "导出 PDF",
            FontSize = 12,
            Padding = new Thickness(6, 2, 8, 2),
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(exportLink, "先过一遍报告内容，确认后导出 A4 PDF");
        exportLink.Click += async (_, _) => await ExportWithReviewAsync(report, null, rebuild);
        Grid.SetColumn(exportLink, 4);
        tools.Children.Add(exportLink);

        void Mark(Button active)
        {
            foreach (var b in new[] { allBtn, lookBtn })
            {
                var on = ReferenceEquals(b, active);
                b.Background = on ? accent : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                b.Foreground = on ? new SolidColorBrush(Microsoft.UI.Colors.White) : muted;
                b.BorderBrush = on ? accent : Res("Divider");
            }
        }

        Mark(allBtn);

        allBtn.Click += (_, _) =>
        {
            foreach (var r in rows) r.Host.Visibility = Visibility.Visible;
            Mark(allBtn);
        };

        lookBtn.Click += (_, _) =>
        {
            foreach (var r in rows) r.Host.Visibility = r.NeedsLook ? Visibility.Visible : Visibility.Collapsed;
            Mark(lookBtn);
        };

        var expanded = false;
        expandBtn.Click += (_, _) =>
        {
            expanded = !expanded;
            foreach (var r in rows) r.Detail.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            expandBtn.Content = expanded ? "全部收起" : "全部展开";
        };

        var scroller = new ScrollViewer
        {
            Content = list,
            // 高度跟着窗口给：题少时卡片收紧，题多时这块封顶、自己在内部滚。
            // 给太高（写死 520）的话卡片下沿会把列表和底下的提示行一起裁掉 ——
            // 用户看到的是「清单被拦腰截断、下面没东西了」，比滚动条难受得多。
            MaxHeight = listHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(tools);
        root.Children.Add(scroller);
        stack.Children.Add(root);

        return stack;
    }

    /// <summary>「标题 + 内容」的一小段，标题用小号灰字，和报告里的层级统一。</summary>
    private static FrameworkElement Section(string title, FrameworkElement content, Brush muted)
    {
        var sp = new StackPanel { Spacing = 5 };
        sp.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = muted
        });
        sp.Children.Add(content);
        return sp;
    }

    private static Button ToolButton(string text, bool primary, Brush accent, Brush muted)
    {
        return new Button
        {
            Content = text,
            FontSize = 11.5,
            Padding = new Thickness(10, 3, 10, 4),
            CornerRadius = new CornerRadius(13),
            Background = primary ? accent : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = primary ? new SolidColorBrush(Microsoft.UI.Colors.White) : muted,
            BorderThickness = new Thickness(1),
            BorderBrush = primary ? accent : new SolidColorBrush(Microsoft.UI.Colors.Gray),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    /// <summary>展开后的详情：题目 / 我的作答 / 参考答案 / 错因 / 解析 / 人工备注。</summary>
    private FrameworkElement BuildQuestionDetail(
        ExamQuestionAnalysis q, ExamAnalysisReport report,
        Brush ok, Brush bad, Brush accent, Brush muted)
    {
        var sp = new StackPanel { Spacing = 3, Margin = new Thickness(30, 0, 2, 10) };

        void Add(string label, string text, Brush? fg = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            g.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                Foreground = muted,
                Margin = new Thickness(0, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Top
            });

            var value = new TextBlock
            {
                Text = ExamAnalysisPdf.Plain(text),
                FontSize = 12.5,
                LineHeight = 21,
                Foreground = fg ?? Res("TextPrimary"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(value, 1);
            g.Children.Add(value);

            sp.Children.Add(g);
        }

        Add("题目", q.Stem);
        // 空白作答要显式写出来：什么都不显示的话，整块详情像少了一行，老师会以为没读到
        Add("你的作答",
            string.IsNullOrWhiteSpace(q.StudentAnswer) ? "（未作答）" : q.StudentAnswer,
            string.IsNullOrWhiteSpace(q.StudentAnswer) ? muted : null);
        Add("参考答案", q.CorrectAnswer, ok);
        Add("错因", q.ErrorType, bad);
        // 0.9.108：照用户给的模板写三段详解。解读／点评段落长，靠这里整段换行展示。
        Add("分析", q.Analysis);
        Add("解答", q.Solution);
        Add("点评", q.Comment, accent);
        Add("解析", q.Explanation);   // 老报告只有这一段，保留兼容

        if (report.Edits.TryGetValue(q.No, out var edit) && !string.IsNullOrWhiteSpace(edit))
            Add("我的备注", edit, accent);

        return sp;
    }

    private static Windows.UI.Color Col(byte a, byte b, byte c) =>
        Windows.UI.Color.FromArgb(255, a, b, c);

    // ==================== 导出 PDF ====================

    /// <summary>
    /// 报告 → PDF。选路径交给系统保存框（用户能直接存到桌面/网盘），
    /// 排版本身在后台线程跑：一份 20 题的卷子要建几十个 XFont 子集，卡 UI 会有明显停顿。
    /// </summary>
    /// <param name="notify">
    /// 结果往哪说。报告面板里传 null（走面板内的一行提示）；
    /// 分析台没有那个面板，传自己的 toast，否则用户点完导出一点反馈都没有。
    /// </param>
    private async Task ExportExamReportPdfAsync(
        ExamAnalysisReport report, Action<string>? notify = null)
    {
        void Say(string text)
        {
            if (notify is null) ShowReportHint(text);
            else notify(text);
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = SafeFileStem(report.Title) + "-分析报告"
        };
        picker.FileTypeChoices.Add("PDF 文档", [".pdf"]);

        try
        {
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        }
        catch (Exception ex)
        {
            Say("无法打开保存框：" + ex.Message);
            return;
        }

        Windows.Storage.StorageFile? file;
        try { file = await picker.PickSaveFileAsync(); }
        catch (Exception ex)
        {
            Say("保存框出错：" + ex.Message);
            return;
        }
        if (file is null) return;

        try
        {
            Say("正在排版 PDF…");
            var pages = await WriteExamReportPdfAsync(report, file.Path);
            var size = new FileInfo(file.Path).Length / 1024;
            Say($"已导出 {pages} 页（约 {size} KB）：{file.Path}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXAM-REPORT-PDF fail " + ex);
            Say("导出失败：" + ex.Message);
        }
    }

    /// <summary>真正写文件（探针也走这里）。返回页数。</summary>
    private static async Task<int> WriteExamReportPdfAsync(ExamAnalysisReport report, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var pages = await Task.Run(() => ExamAnalysisPdf.Export(report, path));
        InkProbe.Log($"EXAM-REPORT-PDF ok pages={pages} bytes={new FileInfo(path).Length}");
        return pages;
    }

    /// <summary>文件名里不能有 \ / : * ? " &lt; &gt; |，标题里带「第3章：力」这种就会炸。</summary>
    private static string SafeFileStem(string title)
    {
        var name = string.IsNullOrWhiteSpace(title) ? "试卷" : title.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length > 60 ? name[..60] : name;
    }

    // ==================== 编辑报告 ====================

    private const double ReportEditorWidth = 640;
    private const double ReportEditorBodyHeight = 430;

    /// <summary>
    /// 导出前的「编辑报告内容」。
    ///
    /// <para>把报告发出去之前，老师往往要动几处：总评补一句自己的判断、薄弱点加上课上强调的点、
    /// 某道题的解析 AI 讲错了、或者把自己的批注写上去。0.9.103 之前只有一个
    /// 「题号 判定 得分 备注」的文本框 —— 判定和分数能改，题干、解析一个字都改不了。</para>
    ///
    /// <para>现在分两页：<b>卷面</b>（标题 / 科目 / 满分 / 得分 / 总评 / 薄弱点）和
    /// <b>逐题</b>（判定、得分、知识点、题干、学生作答、参考答案、错因、解析、我的备注）。
    /// 所有输入都写在草稿副本上，点「保存」才搬回原报告并写盘 —— 点「取消」一个字都不会变。</para>
    /// </summary>
    /// <returns>保存了返回 true（调用方据此重画面板）。</returns>
    private Task<bool> EditExamReportAsync(ExamAnalysisReport report) =>
        ShowReportEditorDialogAsync(report, "编辑报告内容", "保存");

    /// <summary>
    /// 「导出 PDF」的新流程（0.9.104）：<b>先开编辑窗让人过一遍，再排版</b>。
    ///
    /// <para>用户的原话是「导出 PDF 报告前可以对报告内容进行修改」。以前点导出就直接生成，
    /// 想改一个字得先关窗、回首页、再找到卡片才能编辑 —— 顺序是反的。
    /// 现在把「检查」这一步并进导出：确认没问题就点「保存并导出」，改了就带上改动。</para>
    /// </summary>
    private async Task ExportWithReviewAsync(
        ExamAnalysisReport report, Action<string>? notify = null, Action? afterSave = null)
    {
        if (!await ShowReportEditorDialogAsync(report, "导出前检查内容", "保存并导出")) return;

        afterSave?.Invoke();
        await ExportExamReportPdfAsync(report, notify);
    }

    /// <summary>
    /// 编辑窗本体：草稿副本 → 界面 → 点主按钮才搬回原报告并写盘。
    /// 编辑和导出共用这一套，差别只在标题和主按钮文案。
    /// </summary>
    private async Task<bool> ShowReportEditorDialogAsync(
        ExamAnalysisReport report, string title, string primaryText)
    {
        var draft = ExamAnalysisStore.Clone(report);
        var view = BuildReportEditor(draft, out var commit);

        var dialog = new FocusDialog
        {
            Title = title,
            Content = view,
            PrimaryButtonText = primaryText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        dialog.Resources["ContentDialogMaxWidth"] = ReportEditorWidth + 60;
        dialog.Resources["ContentDialogMinWidth"] = ReportEditorWidth + 60;
        StyleDialog(dialog);

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return false;

        commit();
        CopyInto(report, draft);
        ExamAnalysisStore.Save(report);

        // 标题跟卷子名保持一致，否则卡片、报告、PDF 三处对不上
        if (report.Title.Length > 0)
        {
            var paper = AnalysisPaperStore.Find(report.PaperId);
            if (paper is not null && paper.Title != report.Title)
            {
                paper.Title = report.Title;
                AnalysisPaperStore.Update(paper);
            }
        }

        InkProbe.Log($"EXAM-REPORT-EDIT saved q={report.Questions.Count} "
                     + $"score={report.ScoreText} weak={report.WeakPoints.Count} "
                     + $"summary={report.Summary.Length} via={title}");
        return true;
    }

    /// <summary>草稿 → 真报告。字段逐个搬，不整体替换引用（面板上还挂着这个对象）。纯函数。</summary>
    internal static void CopyInto(ExamAnalysisReport target, ExamAnalysisReport draft)
    {
        target.Title = draft.Title;
        target.Subject = draft.Subject;
        target.Summary = draft.Summary;
        target.TotalScore = draft.TotalScore;
        target.ObtainedScore = draft.ObtainedScore;
        target.WeakPoints = draft.WeakPoints;
        target.Questions = draft.Questions;
        target.Edits = draft.Edits;
        target.UpdatedAt = DateTime.Now;
    }

    /// <summary>
    /// 编辑页的界面本体。<paramref name="commit"/> 把界面上的值全部写回 <paramref name="draft"/>。
    ///
    /// <para>抽成「返回控件 + 一个提交委托」而不是直接在对话框里读值：逐题页每切一题就要把
    /// 当前输入落进草稿，提交动作在两处复用，免得两边各写一遍、字段漏一个。</para>
    /// </summary>
    private FrameworkElement BuildReportEditor(
        ExamAnalysisReport draft, out Action commit, int initialTab = 0)
    {
        var ink = Res("TextPrimary");
        var muted = Res("TextTertiary");
        var accent = Res("Accent");

        TextBox Box(string text, double height = 0, string placeholder = "")
        {
            var b = new TextBox
            {
                Text = text ?? "",
                AcceptsReturn = height > 0,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                PlaceholderText = placeholder,
                Foreground = ink
            };
            if (height > 0) b.Height = height;
            return b;
        }

        StackPanel Field(string label, FrameworkElement input, double top = 0)
        {
            var sp = new StackPanel { Spacing = 4 };
            if (top > 0) sp.Margin = new Thickness(0, top, 0, 0);
            sp.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = muted });
            sp.Children.Add(input);
            return sp;
        }

        static bool TryNum(string text, out double value) => double.TryParse((text ?? "").Trim(), out value);

        // ==================== 卷面 ====================
        var titleBox = Box(draft.Title, 0, "试卷名");
        var subjectBox = Box(draft.Subject, 0, "物理");
        var totalBox = Box(draft.TotalScore > 0 ? draft.TotalScore.ToString("G") : "", 0, "100");
        var gotBox = Box(draft.TotalScore > 0 ? draft.ObtainedScore.ToString("G") : "", 0, "78");
        var summaryBox = Box(draft.Summary, 130, "这段会写进 PDF 的「总评」");
        var weakBox = Box(string.Join("\n", draft.WeakPoints), 96, "一行一个知识点");

        var scoreRow = new Grid { ColumnSpacing = 10 };
        scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        scoreRow.Children.Add(Field("科目", subjectBox));
        var totalField = Field("卷面满分", totalBox);
        Grid.SetColumn(totalField, 1);
        scoreRow.Children.Add(totalField);
        var gotField = Field("得分", gotBox);
        Grid.SetColumn(gotField, 2);
        scoreRow.Children.Add(gotField);

        var recalc = new HyperlinkButton
        {
            Content = "按逐题得分重算满分与得分",
            FontSize = 11.5,
            Padding = new Thickness(0),
            Foreground = accent
        };

        var sheet = new StackPanel { Spacing = 10 };
        sheet.Children.Add(Field("标题", titleBox));
        sheet.Children.Add(scoreRow);
        sheet.Children.Add(recalc);
        sheet.Children.Add(Field("总评", summaryBox));
        sheet.Children.Add(Field("薄弱知识点", weakBox));

        var sheetScroll = new ScrollViewer
        {
            Content = sheet,
            Height = ReportEditorBodyHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        // ==================== 逐题 ====================
        var order = draft.Questions;
        var verdictKeys = new[] { "right", "wrong", "partial", "blank", "unclear" };
        var verdictNames = new[] { "正确", "错误", "部分正确", "未作答", "看不清" };
        var idx = 0;
        var loading = false;

        var picker = new ComboBox
        {
            Width = 230,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };

        var posText = new TextBlock
        {
            Text = order.Count > 0 ? $"第 1 / {order.Count} 题" : "没有题目",
            FontSize = 11.5,
            Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center
        };

        var verdictBox = new ComboBox { Width = 120, FontSize = 12.5 };
        foreach (var n in verdictNames) verdictBox.Items.Add(n);

        var scoreBox = new TextBox { Width = 84, FontSize = 12.5, PlaceholderText = "得分" };
        var fullBox = new TextBox { Width = 84, FontSize = 12.5, PlaceholderText = "满分" };
        var knowledgeBox = Box("", 0, "用顿号分隔，如：欧姆定律、串联电路");
        var stemBox = Box("", 76);
        var stuBox = Box("", 62);
        var corrBox = Box("", 62);
        var errBox = Box("", 44);
        // 0.9.108：模板三段式，解答最长给 150 高，点评按学生作答写，给 104
        var analysisBox = Box("", 86, "考点与解题思路");
        var solutionBox = Box("", 150, "完整推导过程：选择题逐选项、计算题列式代数据");
        var commentBox = Box("", 104, "针对这个学生写的答案点评：哪里对、哪里错、怎么改");
        var expBox = Box("", 88);
        var noteBox = Box("", 54, "只写在这份报告里，不会覆盖 AI 的判分");

        string Option(ExamQuestionAnalysis q) =>
            string.Join("   ", new[] { q.No, q.Type, q.VerdictText }
                                    .Where(s => !string.IsNullOrWhiteSpace(s)));

        foreach (var q in order) picker.Items.Add(Option(q));

        void Fill(ExamQuestionAnalysis q)
        {
            var v = Array.IndexOf(verdictKeys, q.Verdict);
            verdictBox.SelectedIndex = v >= 0 ? v : verdictNames.Length - 1;

            scoreBox.Text = q.Score.ToString("G");
            fullBox.Text = q.FullScore > 0 ? q.FullScore.ToString("G") : "";
            knowledgeBox.Text = string.Join("、", q.Knowledge);
            stemBox.Text = q.Stem;
            stuBox.Text = q.StudentAnswer;
            corrBox.Text = q.CorrectAnswer;
            errBox.Text = q.ErrorType;
            analysisBox.Text = q.Analysis;
            solutionBox.Text = q.Solution;
            commentBox.Text = q.Comment;
            expBox.Text = q.Explanation;
            noteBox.Text = draft.Edits.TryGetValue(q.No, out var n) ? n : "";
            posText.Text = $"第 {idx + 1} / {order.Count} 题";
        }

        void CommitCurrent()
        {
            if (order.Count == 0 || idx < 0 || idx >= order.Count) return;
            var q = order[idx];

            if (verdictBox.SelectedIndex >= 0) q.Verdict = verdictKeys[verdictBox.SelectedIndex];
            if (TryNum(scoreBox.Text, out var s)) q.Score = s;
            if (TryNum(fullBox.Text, out var f)) q.FullScore = f;
            else if (string.IsNullOrWhiteSpace(fullBox.Text)) q.FullScore = 0;

            q.Knowledge = knowledgeBox.Text
                .Split(['、', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            q.Stem = stemBox.Text.Trim();
            q.StudentAnswer = stuBox.Text.Trim();
            q.CorrectAnswer = corrBox.Text.Trim();
            q.ErrorType = errBox.Text.Trim();
            q.Analysis = analysisBox.Text.Trim();
            q.Solution = solutionBox.Text.Trim();
            q.Comment = commentBox.Text.Trim();
            q.Explanation = expBox.Text.Trim();

            var note = noteBox.Text.Trim();
            if (note.Length == 0) draft.Edits.Remove(q.No);
            else draft.Edits[q.No] = note;
        }

        void GoTo(int i)
        {
            if (order.Count == 0) return;
            var target = Math.Clamp(i, 0, order.Count - 1);
            if (target == idx) return;

            loading = true;
            CommitCurrent();
            idx = target;
            picker.SelectedIndex = idx;
            Fill(order[idx]);
            loading = false;
        }

        picker.SelectionChanged += (_, _) =>
        {
            if (loading) return;
            var target = picker.SelectedIndex;
            if (target < 0 || target >= order.Count || target == idx) return;

            loading = true;
            CommitCurrent();
            idx = target;
            Fill(order[idx]);
            loading = false;
        };

        var prev = ToolButton("上一题", false, accent, muted);
        var next = ToolButton("下一题", false, accent, muted);
        prev.IsEnabled = order.Count > 1;
        next.IsEnabled = order.Count > 1;
        prev.Click += (_, _) => GoTo(idx - 1);
        next.Click += (_, _) => GoTo(idx + 1);

        var nav = new Grid { ColumnSpacing = 8 };
        nav.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nav.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nav.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nav.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nav.Children.Add(picker);
        Grid.SetColumn(posText, 1);
        nav.Children.Add(posText);
        Grid.SetColumn(prev, 2);
        nav.Children.Add(prev);
        Grid.SetColumn(next, 3);
        nav.Children.Add(next);

        var scoreLine = new Grid { ColumnSpacing = 10 };
        scoreLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scoreLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scoreLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scoreLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scoreLine.Children.Add(Field("判定", verdictBox));
        var scoreField = Field("得分", scoreBox);
        Grid.SetColumn(scoreField, 1);
        scoreLine.Children.Add(scoreField);
        var fullField = Field("此题满分", fullBox);
        Grid.SetColumn(fullField, 2);
        scoreLine.Children.Add(fullField);

        var qPanel = new StackPanel { Spacing = 10 };
        qPanel.Children.Add(nav);
        qPanel.Children.Add(scoreLine);
        qPanel.Children.Add(Field("知识点", knowledgeBox));
        qPanel.Children.Add(Field("题目", stemBox));
        qPanel.Children.Add(Field("学生的作答", stuBox));
        qPanel.Children.Add(Field("正确答案", corrBox));
        qPanel.Children.Add(Field("错因", errBox));
        qPanel.Children.Add(Field("分析（考点与思路）", analysisBox));
        qPanel.Children.Add(Field("解答（完整推导）", solutionBox));
        qPanel.Children.Add(Field("点评（针对这个学生的作答）", commentBox));
        qPanel.Children.Add(Field("旧版解析", expBox));
        qPanel.Children.Add(Field("我的备注", noteBox));

        if (order.Count == 0)
        {
            qPanel.Children.Insert(0, new TextBlock
            {
                Text = "这份报告里没有题目（可能有几页没读出来），只能改上一页的卷面信息。",
                FontSize = 12,
                Foreground = muted,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            loading = true;
            picker.SelectedIndex = 0;
            Fill(order[0]);
            loading = false;
        }

        var questionScroll = new ScrollViewer
        {
            Content = qPanel,
            Height = ReportEditorBodyHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        // 逐题分数一改，卷面那两格就旧了；这里一键按逐题重算
        recalc.Click += (_, _) =>
        {
            CommitCurrent();
            totalBox.Text = order.Sum(q => q.FullScore).ToString("G");
            gotBox.Text = order.Sum(q => q.Score).ToString("G");
        };

        // ==================== 两页切换 ====================
        var sheetBtn = ToolButton("卷面", true, accent, muted);
        var questionBtn = ToolButton("逐题", false, accent, muted);

        void ShowTab(bool sheetOn)
        {
            sheetScroll.Visibility = sheetOn ? Visibility.Visible : Visibility.Collapsed;
            questionScroll.Visibility = sheetOn ? Visibility.Collapsed : Visibility.Visible;

            foreach (var (b, on) in new[] { (sheetBtn, sheetOn), (questionBtn, !sheetOn) })
            {
                b.Background = on ? accent : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                b.Foreground = on ? new SolidColorBrush(Microsoft.UI.Colors.White) : muted;
                b.BorderBrush = on ? accent : Res("Divider");
            }
        }

        sheetBtn.Click += (_, _) =>
        {
            CommitCurrent();
            ShowTab(true);
        };
        questionBtn.Click += (_, _) => ShowTab(false);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        tabs.Children.Add(sheetBtn);
        tabs.Children.Add(questionBtn);

        ShowTab(initialTab == 0);

        var root = new StackPanel { Spacing = 8, Width = ReportEditorWidth };
        root.Children.Add(tabs);
        root.Children.Add(sheetScroll);
        root.Children.Add(questionScroll);

        commit = () =>
        {
            CommitCurrent();

            draft.Title = titleBox.Text.Trim();
            draft.Subject = subjectBox.Text.Trim();
            draft.Summary = summaryBox.Text.Trim();
            draft.WeakPoints = weakBox.Text
                .Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

            draft.TotalScore = TryNum(totalBox.Text, out var t) ? t : order.Sum(q => q.FullScore);
            draft.ObtainedScore = TryNum(gotBox.Text, out var g) ? g : order.Sum(q => q.Score);

            // 0.9.103 及更早的「题号 判定 得分 备注」整段覆写已合并进逐题字段，
            // 留着会在下次 ApplyEdits 时把这里的修改顶回去
            draft.Edits.Remove("*");

            if (draft.Title.Length == 0) draft.Title = "未命名试卷";
        };

        return root;
    }

    /// <summary>把「题号 判定 得分 备注」覆写回 Questions，纯函数。</summary>
    internal static void ApplyEdits(ExamAnalysisReport report)
    {
        if (!report.Edits.TryGetValue("*", out var raw) || string.IsNullOrWhiteSpace(raw)) return;

        foreach (var line in raw.Split('\n'))
        {
            var tokens = line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;

            var q = report.Questions.FirstOrDefault(x => x.No == tokens[0]);
            if (q is null) continue;

            q.Verdict = tokens[1] switch
            {
                "对" or "right" => "right",
                "错" or "wrong" => "wrong",
                "半对" or "partial" => "partial",
                "未作答" or "空" or "blank" => "blank",
                "看不清" or "unclear" => "unclear",
                _ => q.Verdict
            };

            // 第三段是分数（可以留空表示不改），后面剩下的全部算备注。
            // 以前按 limit=3 切：「1 错 8 浮力方向写反」的第三段是「8 浮力方向写反」，
            // TryParse 失败 → 判定改了分数没改（自检里 edited=10/wrong 就是它）。
            var rest = tokens.Skip(2).ToList();

            if (rest.Count > 0 && double.TryParse(rest[0], out var s))
            {
                q.Score = s;
                rest.RemoveAt(0);
            }

            var note = rest.Count > 0 ? string.Join(" ", rest) : "";

            // 备注按题号单独存一份，报告页的「我的备注」和导出的 PDF 都读这里
            if (note.Length == 0) report.Edits.Remove(q.No);
            else report.Edits[q.No] = note;
        }
    }

    private void ShowReportHint(string text)
    {
        if (_examReportDialog?.Content is not StackPanel body) return;

        var hint = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = Res("Accent"),
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(hint);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => { timer.Stop(); body.Children.Remove(hint); };
        timer.Start();
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 联网自检：用用户自己的 Key 真发一次分析（一页假卷）。
    ///
    /// <para>0.9.99 的「模型返回为空」是两件事叠在一起，都只有真联网才验得出来：
    /// ① 一页 PNG 3.9 MB，上传时 TLS 被对端切断；② 思考预算吃光后 content 是空串。
    /// 不落库、不写报告，只花一次 token 的钱。</para>
    ///
    /// <para>用法：<c>FocusNote.exe --exam-live-probe</c></para>
    /// </summary>
    public async Task ExamLiveProbeForTestAsync()
    {
        try
        {
            AiCredentials.EnsureLoaded();
            var s = AiCredentials.Settings;

            InkProbe.Log($"EXAM-LIVE start hasKey={AiCredentials.HasKey} "
                         + $"model={s.Model} pro={s.ProModel} two={s.TwoStage}");

            if (!AiCredentials.HasKey)
            {
                InkProbe.Log("EXAM-LIVE skip: 没配 Key（先在设置里填一次再跑这个自检）");
                return;
            }

            var temp = Path.Combine(Path.GetTempPath(), "focusnote-exam-live");
            Directory.CreateDirectory(temp);
            var photo = Path.Combine(temp, "sheet.jpg");
            var pdf = Path.Combine(temp, "sheet.pdf");
            // 带「手写答案」的夹具：这一步同时验两件事 —— 图片发得出去，
            // 以及模型能不能把学生手写的那行蓝笔字抄进 studentAnswer
            MakeProbeImage(photo, 1, handwriting: true);
            ImageToPdf.Build([photo], pdf);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));

            var pages = await RenderExamPagesForAnalysisAsync(pdf, "live", cts.Token);
            InkProbe.Log($"EXAM-LIVE render pages={pages.Count} bytes={pages[0].Length}");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var answer = await AiClient.AnalyzeAsync(pages, "", s, AiCredentials.ApiKey, cts.Token);
            sw.Stop();

            var raw = answer.Ok ? answer.Text : answer.Error ?? "";
            var head = raw.Replace('\n', ' ').Replace('\r', ' ');
            if (head.Length > 180) head = head[..180] + "…";

            var hasQuestions = answer.Ok && answer.Text.Contains("\"questions\"");

            // 把真实返回喂给解析器再走一遍：只验「请求通了」不够，
            // 用户最终看到的是报告，JSON 里字段名对不上照样是空报告。
            var parsed = "";
            var answers = "";
            if (answer.Ok)
            {
                var probePaper = new AnalysisPaper { Id = "live", Title = "联网自检" };
                var report = ExamAnalysisStore.ParseAiJson(answer.Text, probePaper, 1, s.Model);
                parsed = $"q={report.Questions.Count} total={report.TotalScore:G} "
                         + $"got={report.ObtainedScore:G} subject={report.Subject} "
                         + $"weak={report.WeakPoints.Count}";

                // 手写答案的实测读数：抄到的就是模型从手写字里认出来的
                answers = string.Join(" / ", report.Questions
                    .Take(3)
                    .Select(q => $"{q.No}:[{(string.IsNullOrWhiteSpace(q.StudentAnswer) ? "空" : q.StudentAnswer)}]"
                                 + $"{q.Verdict}/{q.Score:G}分"));
            }

            InkProbe.Log($"EXAM-LIVE done ms={sw.ElapsedMilliseconds} ok={answer.Ok} "
                         + $"hasQuestions={hasQuestions} chars={(answer.Ok ? answer.Text.Length : 0)} "
                         + $"parse[{parsed}] answers[{answers}] head={head}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"EXAM-LIVE FAIL {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>探针：模型认不认「关掉思考」这个参数（决定抄题阶段要不要靠它）。</summary>
    public void ThinkingProbeForTest()
    {
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                AiCredentials.EnsureLoaded();
                var r = await AiClient.ThinkingProbeAsync(
                    AiCredentials.Settings, AiCredentials.ApiKey, CancellationToken.None);
                InkProbe.Log("AI-THINKING " + r);
            }
            catch (Exception ex)
            {
                InkProbe.Log($"AI-THINKING FAIL {ex.GetType().Name} {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 用**真实库里的一份卷子**跑一遍完整分析（渲染 → 逐页抄题 → 判分）。
    ///
    /// <para>为什么还要一个探针：<c>--exam-live-probe</c> 用的是程序画的假卷，一页三四道题，
    /// 密度远低于真题，测不出「一页十几道题时模型把 8K 输出全烧在思考上」这种事
    /// （0.9.101 用户实测 2 页卷子的第 2 页就是这么废掉的：reasoning=14240 字、content=0）。
    /// 这个探针拿库里第一份卷子跑，只解析不落库，不动用户的报告。</para>
    ///
    /// <para>用法：<c>FocusNote.exe --exam-paper-probe</c></para>
    /// </summary>
    public async Task ExamPaperProbeForTestAsync()
    {
        try
        {
            AiCredentials.EnsureLoaded();
            var s = AiCredentials.Settings;

            var paper = AnalysisPaperStore.All.FirstOrDefault();
            if (paper is null)
            {
                InkProbe.Log("EXAM-PAPER skip: 库里没有分析卷");
                return;
            }

            var pdf = AnalysisPaperStore.AbsPath(paper);
            if (!File.Exists(pdf))
            {
                InkProbe.Log($"EXAM-PAPER skip: 找不到 {pdf}");
                return;
            }

            InkProbe.Log($"EXAM-PAPER start paper={paper.Title} pages={paper.Pages} "
                         + $"model={s.Model} pro={s.ProModel} two={s.TwoStage}");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(900));

            var pages = await RenderExamPagesForAnalysisAsync(pdf, "probe-" + paper.Id, cts.Token);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var answer = await AiClient.AnalyzeAsync(pages, paper.Subject, s,
                AiCredentials.ApiKey, cts.Token,
                progress: (done, total, note) => InkProbe.Log($"EXAM-PAPER progress {done}/{total} {note}"));
            sw.Stop();

            if (!answer.Ok)
            {
                InkProbe.Log($"EXAM-PAPER done ms={sw.ElapsedMilliseconds} ok=False "
                             + $"err={answer.Error?.Replace('\n', ' ')}");
                return;
            }

            var report = ExamAnalysisStore.ParseAiJson(answer.Text, paper, pages.Count, s.Model);
            var nos = string.Join(",", report.Questions.Take(6).Select(q => q.No));

            // 把原始 JSON 落在日志旁边：题号有没有重、题干有没有被切缝斩断，
            // 光看「q=28」是看不出来的，得能直接翻。
            try
            {
                var dir = Path.GetDirectoryName(InkProbe.FilePath) ?? Path.GetTempPath();
                var dump = Path.Combine(dir, "exam-paper.json");
                File.WriteAllText(dump, answer.Text);
                InkProbe.Log($"EXAM-PAPER dump={dump}");
            }
            catch (Exception ex) { InkProbe.Log($"EXAM-PAPER dump fail {ex.Message}"); }

            InkProbe.Log($"EXAM-PAPER done ms={sw.ElapsedMilliseconds} ok=True "
                         + $"chars={answer.Text.Length} q={report.Questions.Count} "
                         + $"score={report.ObtainedScore:G}/{report.TotalScore:G} subject={report.Subject} "
                         + $"partial={report.Partial} nos={nos} note={report.Note}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"EXAM-PAPER FAIL {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 不联网的自检：造一份试卷落库 → 走完整解析/改分/渲染 → 备份 → 清理。
    /// AI 那段用假 JSON，验的是「模型返回之后」这条链，网络链路由 --ai-http-probe 单独守。
    /// </summary>
    public async Task ExamAnalysisProbeForTestAsync()
    {
        var steps = new List<string>();

        try
        {
            steps.Add(AnalysisPaperStore.SelfTest());
            steps.Add(ExamAnalysisStore.SelfTest());

            steps.Add("merge " + AiClient.MergeQuestions([
                "```json\n{\"subject\":\"物理\",\"questions\":[{\"no\":\"1\",\"page\":1}]}\n```",
                "{\"questions\":[{\"no\":\"2\",\"page\":2}]}"
            ]));

            var stamp = DateTime.Now.ToString("HHmmss");
            var temp = Path.Combine(Path.GetTempPath(), "focusnote-analysis-probe");
            Directory.CreateDirectory(temp);

            // 造一份「照片导入」的卷子：图片 → PDF → 落到分析台自己的 analysis/pdfs 里。
            // 整个流程不碰 exams.json / exampdfs，验的就是「两边互不牵连」。
            var photo = Path.Combine(temp, "sheet.jpg");
            MakeProbeImage(photo, 1);

            var paper = new AnalysisPaper
            {
                Id = "an" + stamp,
                Title = "分析自检卷",
                PdfRelPath = AnalysisPaperStore.NewPdfRelPath(),
                Pages = 1,
                Source = "photo"
            };
            var pdf = AnalysisPaperStore.AbsPath(paper);
            Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);
            ImageToPdf.Build([photo], pdf);
            AnalysisPaperStore.Add(paper);

            var stored = AnalysisPaperStore.Find(paper.Id);
            var isolated = stored is not null && File.Exists(pdf)
                           && paper.PdfRelPath.StartsWith("analysis/pdfs/", StringComparison.Ordinal);
            steps.Add($"paper store={(stored is not null ? "ok" : "FAIL")} "
                      + $"pdf={File.Exists(pdf)} rel={paper.PdfRelPath} {(isolated ? "ok" : "FAIL")}");

            // 真的从这份卷子的 PDF 里出一张图，确认渲染链能跑通（不是只测纯函数）
            List<byte[]> rendered;
            using (var cts = new CancellationTokenSource())
            {
                rendered = await RenderExamPagesForAnalysisAsync(pdf, paper.Id, cts.Token);
            }

            // 体积是这次修复的核心指标：0.9.99 的 PNG 一页 3.9 MB，上传直接把 TLS 掐断；
            // JPEG 必须落在几十~几百 KB，同时还得是合法 JPEG（FF D8 FF 打头）。
            var sizeOk = rendered.Count == 1
                         && rendered[0].Length > 20000
                         && rendered[0].Length < 1200000
                         && rendered[0].Length > 3
                         && rendered[0][0] == 0xFF && rendered[0][1] == 0xD8;
            steps.Add($"render pages={rendered.Count} bytes={rendered[0].Length} "
                      + $"{(sizeOk ? "ok" : "FAIL")}");

            var fakeAi = """
                {"subject":"物理","totalScore":100,"obtainedScore":85,"summary":"基础不错。","weakPoints":["浮力"],
                 "questions":[{"no":"1","page":1,"type":"计算题","stem":"求浮力 $F=\\rho g V$",
                 "studentAnswer":"5 N","correctAnswer":"5 N","verdict":"right","score":10,
                 "fullScore":10,"knowledge":["阿基米德原理"],"errorType":"","explanation":"代入公式。",
                 "confidence":0.9}]}
                """;
            var report = ExamAnalysisStore.ParseAiJson(fakeAi, paper, 1, "probe-model");

            // 导入时只给了名字，科目必须由模型认出来后回填
            steps.Add($"subject={report.Subject} title={report.Title} "
                      + $"{(report.Subject == "物理" && report.Title == "分析自检卷" ? "ok" : "FAIL")}");

            // 人工改分：把 1 题从 10 分改成 8 分
            report.Edits["*"] = "1 错 8 浮力方向写反";
            ApplyEdits(report);
            ExamAnalysisStore.Save(report);

            var back = ExamAnalysisStore.Load(paper.Id);
            var editOk = back is not null && back.Questions[0].Score == 8
                         && back.Questions[0].Verdict == "wrong"
                         && back.Questions[0].Knowledge.Count == 1;
            steps.Add($"report q={back?.Questions.Count} score={back?.ScoreText} "
                      + $"edited={back?.Questions[0].Score:G}/{back?.Questions[0].Verdict} "
                      + $"{(editOk ? "ok" : "FAIL")}");

            // 编辑报告（0.9.104）：草稿副本 → 建界面 → 提交 → 搬回原对象。
            // 界面不能真弹出来等人点，所以只建控件 + 调一次 commit，
            // 验的是「字段读进去再写回来不走样」，以及搬回时旧的整体覆写被清掉。
            var draft = ExamAnalysisStore.Clone(back!);
            var editorRoot = BuildReportEditor(draft, out var editorCommit);
            editorCommit();

            var roundTripOk = editorRoot is not null
                              && draft.Questions.Count == back!.Questions.Count
                              && draft.Questions[0].Score == 8
                              && draft.Questions[0].Verdict == "wrong"
                              && draft.Questions[0].Knowledge.Count == 1
                              && draft.Title == back.Title;

            draft.Summary = back.Summary + "（老师补一句）";
            draft.Questions[0].Explanation = "改过的解析";
            draft.Edits["1"] = "我的批注";
            var summaryBefore = back.Summary;

            CopyInto(back, draft);
            var copyOk = back.Summary != summaryBefore
                         && back.Questions[0].Explanation == "改过的解析"
                         && back.Edits.TryGetValue("1", out var myNote) && myNote == "我的批注"
                         && !back.Edits.ContainsKey("*");

            steps.Add($"editor built={editorRoot is not null} roundtrip={roundTripOk} copy={copyOk} "
                      + $"{(roundTripOk && copyOk ? "ok" : "FAIL")}");
            ExamAnalysisStore.Save(back);

            var md = ExamAnalysisStore.ToMarkdown(back!);
            steps.Add($"markdown chars={md.Length} "
                      + $"{(md.Contains("我的备注") && md.Contains("我的批注") ? "ok" : "FAIL")}");

            // 备份必须同时带上「卷子清单 + PDF」和「报告 JSON」——
            // 分析台独立存储后，只备份 exam-analysis 会还原出一堆找不到卷子的孤儿报告
            var backupDir = Path.Combine(temp, "backup");
            var info = BackupService.Create(backupDir, includePdf: false);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(info.FilePath))
            {
                var reportHit = zip.GetEntry("exam-analysis/" + paper.Id + ".json") is not null;
                var papersHit = zip.GetEntry("analysis/papers.json") is not null;
                var pdfHit = zip.GetEntry("analysis/pdfs/" + Path.GetFileName(pdf)) is not null;
                var ok = reportHit && papersHit && pdfHit;
                steps.Add($"backup report={reportHit} papers={papersHit} pdf={pdfHit} "
                          + $"{(ok ? "ok" : "FAIL")}");
            }

            // 导出 PDF：真的排版一份出来，验页数、体积、公式降级
            var pdfOut = Path.Combine(temp, "report.pdf");
            var pdfPages = await WriteExamReportPdfAsync(back!, pdfOut);
            var pdfBytes = new FileInfo(pdfOut).Length;
            var texOk = ExamAnalysisPdf.Plain("求浮力 $F=\\rho g V$，速度 $m/s^{2}$")
                        .Contains("ρ") && ExamAnalysisPdf.Plain("$x^{2}$").Contains("²");
            steps.Add($"pdf pages={pdfPages} bytes={pdfBytes} tex={texOk} "
                      + $"{(pdfPages >= 1 && pdfBytes > 3000 && texOk ? "ok" : "FAIL")}");

            // 长报告专门验分页：12 题 + 长解析，必须排到第 2 页以后（也是排版的样子货）
            var longOut = Path.Combine(temp, "report-long.pdf");
            var longPages = await WriteExamReportPdfAsync(BuildLongProbeReport(), longOut);
            var longBytes = new FileInfo(longOut).Length;
            steps.Add($"pdf long pages={longPages} bytes={longBytes} "
                      + $"{(longPages >= 2 && longBytes > 20000 ? "ok" : "FAIL")}");

            _examReport = back;
            await ShowExamReportAsync(back!, probeOnly: true);
            steps.Add("panel shown ok");

            // 分析台（首页板块）：必须能把这张报告卡建出来。
            // 不能断言「恰好 1 份」—— 用户库里本来就有他自己的分析报告，跑自检时会是 2 份。
            // 只验两件事：板块露出来了，且计数文字和卡片数对得上。
            ShowAnalysisBoard();
            var boardCards = AnalysisCardHost.Children.Count;
            var boardOk = AnalysisBoard.Visibility == Visibility.Visible && boardCards >= 1
                          && int.TryParse(CountAnalysis.Text, out var boardCount)
                          && boardCount == boardCards;
            steps.Add($"board cards={boardCards} count={CountAnalysis.Text} {(boardOk ? "ok" : "FAIL")}");
            HideAnalysisBoard();

            // 清理：报告 + 卷子清单 + PDF 一起收干净
            ExamAnalysisStore.Delete(paper.Id);
            AnalysisPaperStore.Remove(paper.Id);

            var gone = !ExamAnalysisStore.Exists(paper.Id)
                       && AnalysisPaperStore.Find(paper.Id) is null
                       && !File.Exists(pdf);
            steps.Add($"cleanup analysis={ExamAnalysisStore.Exists(paper.Id)} "
                      + $"paper={AnalysisPaperStore.Find(paper.Id) is null} "
                      + $"pdf={File.Exists(pdf)} {(gone ? "ok" : "FAIL")}");
        }
        catch (Exception ex)
        {
            steps.Add("FAIL " + ex.GetType().Name + " " + ex.Message);
            InkProbe.Log("EXAM-ANALYSIS-PROBE fail " + ex);
        }

        InkProbe.Log("EXAM-ANALYSIS-PROBE " + string.Join(" | ", steps));
    }

    /// <summary>
    /// 一份 30 题的长报告，供 PDF 分页自检和截图用：题多、解析长，一定要跨页；
    /// 也是报告面板「三十道题挤不挤」的唯一可信样本。不落库、不联网，纯内存对象。
    /// </summary>
    private static ExamAnalysisReport BuildLongProbeReport()
    {
        var report = new ExamAnalysisReport
        {
            Id = "along",
            PaperId = "along",
            Title = "九年级物理 · 期中质量检测",
            Subject = "物理",
            Pages = 4,
            TotalScore = 100,
            ObtainedScore = 73,
            Model = "probe-model",
            Summary = "整体掌握尚可：选择题正确率较高，浮力与压强的综合计算失分集中在第 3、6、9 题。\n\n"
                      + "下一步建议：① 把 F=ρgV 与 p=ρgh 的适用条件各默写一遍；"
                      + "② 每天两道浮力综合题，先画受力图再列式；③ 实验题留意单位换算（cm² → m²）。",
        };

        report.WeakPoints.AddRange(["阿基米德原理", "液体压强公式的适用条件", "单位换算（cm² → m²）"]);

        for (var i = 1; i <= 30; i++)
        {
            var wrong = i % 3 == 0;
            report.Questions.Add(new ExamQuestionAnalysis
            {
                No = i.ToString(),
                Page = (i - 1) / 8 + 1,
                Type = i <= 6 ? "选择题" : "计算题",
                Stem = i <= 6
                    ? $"第 {i} 题：关于物体所受浮力，下列说法正确的是（　　）"
                    : $"第 {i} 题：一个体积为 200 cm³ 的物体浸没在水中，求它受到的浮力（g 取 10 N/kg）。",
                StudentAnswer = wrong ? "认为浮力与浸没深度成正比" : "5 N",
                CorrectAnswer = i <= 6 ? "浮力大小等于物体排开液体所受的重力" : "2 N",
                Verdict = wrong ? "wrong" : "right",
                Score = wrong ? 0 : (i <= 6 ? 4 : 8),
                FullScore = i <= 6 ? 4 : 8,
                Knowledge = { "阿基米德原理" },
                ErrorType = wrong ? "把浮力与深度的关系记混" : "",
                Explanation = wrong
                    ? "浮力只与液体密度、排开液体的体积有关，与浸没深度无关。"
                      + "先求排开水的重力，再代入 F=ρgV；注意 cm³ 先换成 m³。"
                    : "按 F=ρgV 代入即可，注意体积单位先换算成 m³。",
                Confidence = 0.86
            });
        }

        return report;
    }
}
