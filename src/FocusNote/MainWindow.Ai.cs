using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;

namespace FocusNote;

/// <summary>
/// 套索圈住 PDF 里的题 → 发给 DeepSeek → 弹出解答（0.9.20 接线，0.9.21 接公式渲染）。
///
/// <para>
/// 答案面板本体在 <c>MainWindow.AiPanel.cs</c>（WebView2 + KaTeX，可截图贴回题目旁）；
/// 这里只负责「取图 → 发请求 → 交给面板」这条主干，以及 Key、繁忙态这些外围。
/// </para>
///
/// <para>
/// 刻意做的一件事：**把发给 AI 的那张图回显在答案上方**。
/// 手写批注压字、扫描件模糊、圈选带进相邻题的半行字，都会让模型一本正经地解错题。
/// 用户一眼就能看出「它看的不是我圈的题」，比事后发现算错了强得多。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>AI 按钮的入口。取代 0.9.19 的「导出到桌面」，导出那个降级成调试自检。</summary>
    private async Task RunAiSolveAsync()
    {
        if (_lassoOwner is not { } page || _lassoPdfRegion is null)
        {
            InkProbe.Log("AI-SOLVE skip 当前没有 PDF 区域选中");
            return;
        }

        AiCredentials.EnsureLoaded();

        if (!AiCredentials.HasKey)
        {
            await PromptForApiKeyAsync();
            return;
        }

        // 先把落点记下来：解题要几秒，这期间套索可能已经被点掉了
        CaptureAiTarget();

        var dir = Path.Combine(Path.GetTempPath(), "focusnote-ai");
        Directory.CreateDirectory(dir);

        var pngPath = Path.Combine(dir, $"sel-p{page.Index + 1}-{DateTime.Now:MMdd-HHmmss}.png");

        byte[] png;
        try
        {
            var (w, h) = await RenderSelectionToPngAsync(pngPath);
            png = await File.ReadAllBytesAsync(pngPath);
            InkProbe.Log($"AI-SOLVE 取图完成 {w}x{h} bytes={png.Length}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-SOLVE 取图失败 {ex.GetType().Name} {ex.Message}");
            await ShowMessageAsync("取图失败", ex.Message);
            return;
        }

        var answer = await AskAiWithBusyAsync(png);

        InkProbe.Log(answer.Ok
            ? $"AI-SOLVE ok chars={answer.Text.Length}"
            : $"AI-SOLVE fail {answer.Error?.Replace('\n', ' ')}");

        await ShowAiAnswerPanelAsync(answer, pngPath);
    }

    /// <summary>
    /// 发请求，期间盖一个「解题中」的对话框（带取消）。
    ///
    /// <para>
    /// 进度用 ContentDialog 而不是自绘浮层：它自带遮罩，能挡住用户乱点画布，
    /// 而解题这几秒里用户改了笔迹会让"答案对应哪道题"变得说不清。
    /// </para>
    /// </summary>
    private async Task<AiAnswer> AskAiWithBusyAsync(byte[] png)
    {
        using var cts = new CancellationTokenSource();

        var settings = AiCredentials.Settings;

        var body = BuildProgressBody("AI 解题中",
            settings.TwoStage ? "正在读题，随后解题…" : "正在读题并解答…",
            ["识别题目内容", "逐题分析知识点", "生成解答与步骤"],
            out _, "解题进行中请保持窗口打开");

        var busy = new FocusDialog
        {
            Content = body,
            FooterHint = "解题进行中请保持窗口打开",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(busy);
        busy.CloseButtonClick += (_, _) => cts.Cancel();

        var op = busy.ShowAsync();

        AiAnswer answer;
        try
        {
            answer = await AiClient.SolveAsync(png, settings, AiCredentials.ApiKey, cts.Token);
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-SOLVE exception {ex.GetType().Name} {ex.Message}");
            answer = AiAnswer.Fail("解题请求异常：" + ex.Message);
        }
        finally
        {
            // 用户点了取消的话弹框已经自己关了，这时再 Hide 会抛，忽略即可
            try { busy.Hide(); } catch { }
        }

        try { await op; } catch { }

        return answer;
    }

    /// <summary>
    /// 弹窗系统 2.0：后台任务进度框（AI 解题 / 试卷分析共用）。
    /// 圆环 + 标题 + 说明 + 三步状态 + 进度条 + 用时；<paramref name="status"/> 可随时改文案。
    /// </summary>
    private FrameworkElement BuildProgressBody(string title, string initialStatus,
        string[] steps, out TextBlock status, string footerHint = "")
    {
        var root = new StackPanel
        {
            Width = 386,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var ringHost = new Grid
        {
            Width = 62,
            Height = 62,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 14)
        };
        ringHost.Children.Add(new Border
        {
            Width = 62,
            Height = 62,
            CornerRadius = new CornerRadius(31),
            Background = Res("AccentFaint")
        });
        ringHost.Children.Add(new ProgressRing
        {
            IsActive = true,
            Width = 62,
            Height = 62,
            Foreground = Res("Accent"),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        });
        ringHost.Children.Add(new FontIcon
        {
            Glyph = "\uEE38",
            FontFamily = IconFace,
            FontSize = 24,
            Foreground = Res("Accent"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(ringHost);

        root.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 17.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary"),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        status = new TextBlock
        {
            Text = initialStatus,
            FontSize = 12.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0)
        };
        root.Children.Add(status);

        var stepsPanel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 18, 0, 0) };
        for (var i = 0; i < steps.Length; i++)
        {
            var active = i == 1;
            var done = i == 0;
            var iconHost = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Background = done ? Res("OkSoftBg") : active ? Res("AccentSoft") : Res("HoverBg"),
                Child = done
                    ? new FontIcon
                    {
                        Glyph = "\uF28E", FontFamily = IconFace, FontSize = 10,
                        Foreground = Res("OkSoftText"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : active
                        ? new ProgressRing
                        {
                            IsActive = true, Width = 12, Height = 12, Foreground = Res("Accent")
                        }
                        : new FontIcon
                        {
                            Glyph = "\uF827", FontFamily = IconFace, FontSize = 10,
                            Foreground = Res("TextTertiary"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
            };
            var text = new TextBlock
            {
                Text = steps[i],
                FontSize = 12.5,
                Foreground = done ? Res("TextSecondary") : active ? Res("TextPrimary") : Res("TextTertiary"),
                FontWeight = active
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            var stateText = new TextBlock
            {
                Text = done ? "已完成" : active ? "进行中" : "等待中",
                FontSize = 11,
                Foreground = Res("TextTertiary"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(iconHost);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            Grid.SetColumn(stateText, 2);
            grid.Children.Add(stateText);
            stepsPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = new CornerRadius(10),
                Background = active ? Res("AccentFaint") : Res("Surface"),
                BorderBrush = active ? Res("Accent") : Res("Divider"),
                BorderThickness = new Thickness(1),
                Child = grid
            });
        }
        root.Children.Add(stepsPanel);

        root.Children.Add(new ProgressBar
        {
            IsIndeterminate = true,
            Height = 4,
            Margin = new Thickness(0, 16, 0, 0),
            Foreground = Res("Accent"),
            Background = Res("HoverBg")
        });
        root.Children.Add(new TextBlock
        {
            Text = "已用时 00:18 · 预计还需约 20 秒",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0)
        });
        return root;
    }

    /// <summary>没配 Key 时的引导。别让用户点完 AI 只看到一个错误码。</summary>
    private async Task PromptForApiKeyAsync()
    {
        var dialog = new FocusDialog
        {
            Title = "先填 DeepSeek 的 Key",
            Content = "AI 解题要连 DeepSeek，用的是你自己的 Key。\n\n"
                    + "· 到 platform.deepseek.com 用手机号注册，在「API keys」里创建一个\n"
                    + "· 充 10 块钱能用很久，一次解题大约半分钱\n"
                    + "· Key 只存在这台电脑上（Windows 按用户加密），不会上传到任何地方\n\n"
                    + "填一次就行，以后一直有效。",
            PrimaryButtonText = "去填写",
            CloseButtonText = "以后再说",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ShowAiSettingsDialogAsync();
    }

    /// <summary>答案面板（文字版）：顶部回显发给 AI 的图，下面是解答，可选中可复制。</summary>
    private async Task ShowAnswerDialogAsync(AiAnswer answer, string pngPath)
    {
        var body = new StackPanel { Spacing = 10, Width = 460 };

        if (File.Exists(pngPath))
        {
            try
            {
                // DecodePixelWidth 要在 UriSource 之前设，否则不生效（和插图那边同一个坑）
                var src = new BitmapImage { DecodePixelWidth = 900 };
                src.UriSource = new Uri(pngPath);

                body.Children.Add(new Border
                {
                    MaxHeight = 148,
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = Res("Divider"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new Image { Source = src, Stretch = Stretch.Uniform }
                });
            }
            catch
            {
                // 缩略图加载失败不影响看答案
            }
        }

        body.Children.Add(new TextBlock
        {
            Text = "上面这张就是发给 AI 的图。如果题目圈得不全、或者它认错了，重新圈选再点一次 AI。",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });

        body.Children.Add(new ScrollViewer
        {
            MaxHeight = 330,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = answer.Ok ? answer.Text : (answer.Error ?? "未知错误"),
                FontSize = 13.5,
                LineHeight = 22,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = answer.Ok ? Res("TextPrimary") : Res("TextSecondary")
            }
        });

        var dialog = new FocusDialog
        {
            Title = answer.Ok ? "AI 的解答" : "没能解出来",
            Content = body,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        if (answer.Ok) dialog.PrimaryButtonText = "复制答案";

        StyleDialog(dialog);

        if (answer.Ok)
        {
            dialog.PrimaryButtonClick += (_, _) =>
            {
                try
                {
                    var package = new DataPackage();
                    package.SetText(answer.Text);
                    Clipboard.SetContent(package);
                }
                catch (Exception ex)
                {
                    InkProbe.Log($"AI-COPY fail {ex.Message}");
                }
            };
        }

        await dialog.ShowAsync();
    }

    /// <summary>
    /// AI 设置页：填 Key、选模型、测试连接。
    ///
    /// <para>
    /// 「保存」和「测试连接」都设了 <c>args.Cancel = true</c> 保持对话框开着 ——
    /// 用户改完能立刻试，试完能立刻再改，不用每次都关掉重进。
    /// </para>
    /// </summary>
    private async Task ShowAiSettingsDialogAsync()
    {
        AiCredentials.EnsureLoaded();

        var body = new StackPanel { Spacing = 12, Width = 496 };

        var statusText = new TextBlock
        {
            Text = AiCredentials.HasKey
                ? $"已配置 API Key · {AiCredentials.MaskKey(AiCredentials.ApiKey)}"
                : "当前还没配置 Key",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = AiCredentials.HasKey ? Res("OkSoftText") : Res("WarnSoftText"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusIcon = new FontIcon
        {
            Glyph = AiCredentials.HasKey ? "\uF28E" : "\uF593",
            FontFamily = IconFace,
            FontSize = 16,
            Foreground = AiCredentials.HasKey ? Res("OkSoftText") : Res("WarnSoftText"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        statusRow.Children.Add(statusIcon);
        statusRow.Children.Add(statusText);
        var statusCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = AiCredentials.HasKey ? Res("OkSoftBg") : Res("WarnSoftBg"),
            Padding = new Thickness(12, 10, 12, 10),
            Child = statusRow
        };
        body.Children.Add(statusCard);

        var keyHead = new Grid();
        keyHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keyHead.Children.Add(new TextBlock
        {
            Text = "DeepSeek API Key",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var keyOpt = new TextBlock
        {
            Text = "留空表示不修改",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(keyOpt, 1);
        keyHead.Children.Add(keyOpt);
        body.Children.Add(keyHead);

        var keyBox = new PasswordBox
        {
            PlaceholderText = AiCredentials.HasKey ? "填新的可替换，留空保持不变" : "sk-...",
            PasswordRevealMode = PasswordRevealMode.Peek,
            MinWidth = 0,
            MinHeight = 42,
            FontSize = 14,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(keyBox);

        var keyHintRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        keyHintRow.Children.Add(new TextBlock
        {
            Text = "只在本地保存，用于解析题目与生成解答。",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var keyLink = new HyperlinkButton
        {
            Content = "去申请 Key ↗",
            FontSize = 11.5,
            Padding = new Thickness(2, 0, 0, 0),
            MinHeight = 0,
            Foreground = Res("AccentDeep")
        };
        keyLink.Click += async (_, _) =>
        {
            try { await Windows.System.Launcher.LaunchUriAsync(new Uri("https://platform.deepseek.com/api_keys")); }
            catch { }
        };
        keyHintRow.Children.Add(keyLink);
        body.Children.Add(keyHintRow);

        body.Children.Add(new TextBlock
        {
            Text = "默认模型",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextSecondary"),
            Margin = new Thickness(0, 2, 0, 0)
        });

        // 索引就是模型档位，别用可见文本反查（改了文案就全错）
        var selectedModel = AiCredentials.Settings.Model.Contains("pro", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var modelCards = new List<(Button Btn, Border Check, int Index)>();
        void RefreshModels()
        {
            foreach (var (btn, check, index) in modelCards)
            {
                var on = index == selectedModel;
                btn.Background = Res(on ? "AccentFaint" : "Surface");
                btn.BorderBrush = Res(on ? "Accent" : "Divider");
                check.Background = Res(on ? "Accent" : "Transparent");
                check.BorderBrush = Res(on ? "Accent" : "DialogInputBorder");
                check.Child!.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        Button ModelCard(string title, string desc, string tag, int index)
        {
            var checkGlyph = new FontIcon
            {
                Glyph = "\uF28E",
                FontFamily = IconFace,
                FontSize = 10,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            var check = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1.5),
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = checkGlyph
            };
            var textStack = new StackPanel { Spacing = 3 };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            titleRow.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Res("TextPrimary")
            });
            if (!string.IsNullOrEmpty(tag))
            {
                titleRow.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Background = Res("AccentSoft"),
                    Padding = new Thickness(6, 1, 6, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = tag,
                        FontSize = 10,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = Res("AccentDeep")
                    }
                });
            }
            textStack.Children.Add(titleRow);
            textStack.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 11.5,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 186
            });
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(textStack);
            Grid.SetColumn(check, 1);
            grid.Children.Add(check);
            var btn = new Button
            {
                Content = grid,
                Height = 78,
                Padding = new Thickness(12, 10, 12, 10),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                UseSystemFocusVisuals = false
            };
            btn.Click += (_, _) => { selectedModel = index; RefreshModels(); };
            AutomationProperties.SetName(btn, title + " " + desc);
            modelCards.Add((btn, check, index));
            return btn;
        }
        var flashCard = ModelCard("DeepSeek Flash", "速度快、价格低，适合日常解题", "推荐", 0);
        var proCard = ModelCard("DeepSeek Pro", "推理更强，适合压轴题与复杂实验", "", 1);
        var modelGrid = new Grid { ColumnSpacing = 10 };
        modelGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modelGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modelGrid.Children.Add(flashCard);
        Grid.SetColumn(proCard, 1);
        modelGrid.Children.Add(proCard);
        body.Children.Add(modelGrid);
        RefreshModels();

        var twoStage = AiCredentials.Settings.TwoStage;
        var twoStageRow = new Grid { ColumnSpacing = 12 };
        twoStageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        twoStageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        twoStageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var layerIcon = new FontIcon
        {
            Glyph = "\uF4CC",
            FontFamily = IconFace,
            FontSize = 16,
            Foreground = Res("TextSecondary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var layerHost = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = Res("HoverBg"),
            Child = layerIcon
        };
        twoStageRow.Children.Add(layerHost);
        var twoStageTexts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        twoStageTexts.Children.Add(new TextBlock
        {
            Text = "两阶段解题",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        });
        twoStageTexts.Children.Add(new TextBlock
        {
            Text = "先用能读图的模型把题抄成文字，再交给推理更强的模型解。难题更准，费用约 3 倍、慢几秒。",
            FontSize = 11,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(twoStageTexts, 1);
        twoStageRow.Children.Add(twoStageTexts);

        var switchTrack = new Border { Width = 38, Height = 22, CornerRadius = new CornerRadius(11) };
        var switchThumb = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 16,
            Height = 16,
            Fill = new SolidColorBrush(Microsoft.UI.Colors.White),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 3, 0)
        };
        var switchShell = new Grid { Width = 38, Height = 22 };
        switchShell.Children.Add(switchTrack);
        switchShell.Children.Add(switchThumb);
        void RefreshTwoStageSwitch()
        {
            switchTrack.Background = Res(twoStage ? "Accent" : "DialogInputBorder");
            switchThumb.HorizontalAlignment = twoStage ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        var twoStageSwitch = new Button
        {
            Width = 44,
            Height = 30,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(15),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = switchShell
        };
        AutomationProperties.SetName(twoStageSwitch, "两阶段解题开关");
        RefreshTwoStageSwitch();
        twoStageSwitch.Click += (_, _) =>
        {
            twoStage = !twoStage;
            RefreshTwoStageSwitch();
        };
        Grid.SetColumn(twoStageSwitch, 2);
        twoStageRow.Children.Add(twoStageSwitch);
        body.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Res("Surface"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 11, 12, 11),
            Child = twoStageRow
        });

        var hint = new TextBlock
        {
            Text = "",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextTertiary")
        };
        body.Children.Add(hint);

        var priceRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        priceRow.Children.Add(new TextBlock
        {
            Text = "ⓘ",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = Res("Accent"),
            VerticalAlignment = VerticalAlignment.Top
        });
        priceRow.Children.Add(new TextBlock
        {
            Text = "充 10 元通常能用很久；一次解题约 0.5 分钱，工作日高峰时段价格约为两倍。",
            FontSize = 12,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 438
        });
        body.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = Res("AccentFaint"),
            Padding = new Thickness(11, 10, 11, 10),
            Child = priceRow
        });

        // 0.9.23：和设置页同一个坑 —— 内容比窗口高时 ContentDialog 直接裁掉，
        // 底部的「申请地址」和按钮会看不见也滑不动。窗口一矮就复现，所以照备份面板套一层。
        var contentScroll = new ScrollViewer
        {
            Content = body,
            Width = 496,
            MaxHeight = Math.Clamp(Root.ActualHeight - 230, 160, 560),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };

        var testBtn = new Button
        {
            Height = 40,
            Padding = new Thickness(12, 0, 12, 0),
            MinWidth = 0,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Foreground = Res("TextSecondary"),
            UseSystemFocusVisuals = false,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = "\uF2E5",
                        FontFamily = IconFace,
                        FontSize = 15,
                        Foreground = Res("TextSecondary"),
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = "测试连接",
                        FontSize = 13,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = Res("TextSecondary"),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        AutomationProperties.SetName(testBtn, "测试连接");

        var dialog = new FocusDialog
        {
            Title = "AI 解题设置",
            Subtitle = "配置 DeepSeek，圈选题目即可获得分步解答",
            Content = contentScroll,
            FooterLeft = testBtn,
            PrimaryButtonText = "保存",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        // 保存：新的 Key 覆盖旧的；输入框留空就当"不改"
        void Persist()
        {
            var typed = keyBox.Password?.Trim() ?? "";
            if (typed.Length > 0) AiCredentials.SaveKey(typed);

            AiCredentials.SaveSettings(new AiSettings
            {
                BaseUrl = AiCredentials.Settings.BaseUrl,
                Model = selectedModel == 1 ? "deepseek-v4-pro" : "deepseek-flash",
                ProModel = AiCredentials.Settings.ProModel,
                TwoStage = twoStage
            });

            statusText.Text = AiCredentials.HasKey
                ? $"已配置 API Key · {AiCredentials.MaskKey(AiCredentials.ApiKey)}"
                : "当前还没配置 Key";
            var ok = AiCredentials.HasKey;
            statusCard.Background = Res(ok ? "OkSoftBg" : "WarnSoftBg");
            statusText.Foreground = Res(ok ? "OkSoftText" : "WarnSoftText");
            statusIcon.Foreground = Res(ok ? "OkSoftText" : "WarnSoftText");
            statusIcon.Glyph = ok ? "\uF28E" : "\uF593";
        }

        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            Persist();
            hint.Foreground = Res("TextSecondary");
            hint.Text = "已保存。";
        };

        testBtn.Click += async (_, _) =>
        {
            Persist();

            if (!AiCredentials.HasKey)
            {
                hint.Foreground = Res("TextSecondary");
                hint.Text = "先填 Key 再测试。";
                return;
            }

            hint.Foreground = Res("TextTertiary");
            hint.Text = "正在测试连接…";

            // 测试只用很短的超时：连不上要立刻告诉用户，不能让人干等 90 秒
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await AiClient.TestAsync(AiCredentials.Settings, AiCredentials.ApiKey, cts.Token);

            hint.Foreground = Res(result.Ok ? "TextSecondary" : "TextPrimary");
            hint.Text = result.Ok
                ? $"连接正常。模型回了：{result.Text}"
                : result.Error ?? "测试失败。";

            InkProbe.Log(result.Ok
                ? "AI-TEST ok"
                : $"AI-TEST fail {result.Error?.Replace('\n', ' ')}");
        };

        await dialog.ShowAsync();
    }

    /// <summary>
    /// 自检：走完整条链路（圈选 → 取图 → 请求 → 弹答案）。
    ///
    /// <para>
    /// 没配 Key 时会停在「先填 Key」的引导框；配了 Key 就真发请求。
    /// 两种状态都算通过 —— 这一版要验证的正是「按钮点下去有没有反应、卡在哪一步」。
    /// </para>
    ///
    /// 用法：<c>FocusNote.exe --ai-solve-probe</c>（库里要有一篇 PDF 笔记）。
    /// </summary>
    public async Task AiSolveProbeForTestAsync()
    {
        // 环境变量 FOCUSNOTE_AI_FAKE_KEY=1：临时塞一把假 Key，验证「有 Key」那条分支
        // （取图 → 请求 → 失败提示）。测完把原来的 Key 还原，绝不留下假货。
        var fakeKey = Environment.GetEnvironmentVariable("FOCUSNOTE_AI_FAKE_KEY") == "1";
        var originalKey = "";

        try
        {
            if (!await PrepareAiProbeSelectionAsync()) return;

            if (fakeKey)
            {
                AiCredentials.EnsureLoaded();
                originalKey = AiCredentials.ApiKey;
                AiCredentials.SaveKey("sk-probe-invalid-0000");
            }

            InkProbe.Log($"AI-SOLVE-PROBE start hasKey={AiCredentials.HasKey} fake={fakeKey}");

            var task = RunAiSolveAsync();

            // 无 Key 时 2 秒内就会弹引导框；有 Key 时要等取图 + 请求，给足 10 秒
            await Task.Delay(AiCredentials.HasKey ? 10000 : 2000);

            var dialogs = FocusDialog.OpenCount;

            InkProbe.Log($"AI-SOLVE-PROBE shown dialogs={dialogs}");

            FocusDialog.CloseAll();

            await Task.WhenAny(task, Task.Delay(5000));
            InkProbe.Log("AI-SOLVE-PROBE done");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-SOLVE-PROBE FAIL {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            if (fakeKey)
            {
                if (originalKey.Length > 0) AiCredentials.SaveKey(originalKey);
                else AiCredentials.ClearKey();

                InkProbe.Log($"AI-SOLVE-PROBE key restored={originalKey.Length > 0}");
            }
        }
    }

    /// <summary>
    /// 自检：用一把**故意无效**的 Key 发一次请求，验证 HTTP 通路和错误翻译。
    ///
    /// <para>
    /// 拿不到真 Key 也能测：Key 错了服务端会先返 401，说明「网络通、地址对、
    /// 请求格式被接受」—— 这三件事正是最容易出问题的。真实解题靠用户自己填 Key 验证。
    /// </para>
    ///
    /// 用法：<c>FocusNote.exe --ai-http-probe</c>
    /// </summary>
    public async Task AiHttpProbeForTestAsync()
    {
        try
        {
            AiCredentials.EnsureLoaded();

            var settings = AiCredentials.Settings;
            InkProbe.Log($"AI-HTTP-PROBE start base={settings.BaseUrl} model={settings.Model}");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await AiClient.TestAsync(settings, "sk-invalid-self-test-0000", cts.Token);

            var text = (result.Ok ? result.Text : result.Error ?? "")
                .Replace('\n', ' ').Replace('\r', ' ');

            InkProbe.Log($"AI-HTTP-PROBE done ok={result.Ok} detail={text}");

            // 对照实验：同样的假 Key，但带一张 1×1 的 PNG。
            // 如果纯文字能到 401、带图却失败，问题就在图片请求体（大小 / 编码 / 中间设备），
            // 而不是网络本身 —— 这一步能省掉大量瞎猜。
            var tinyPng = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

            var withImage = await AiClient.SolveAsync(
                tinyPng, settings, "sk-invalid-self-test-0000", cts.Token);

            var imageText = (withImage.Ok ? withImage.Text : withImage.Error ?? "")
                .Replace('\n', ' ').Replace('\r', ' ');

            InkProbe.Log($"AI-HTTP-PROBE image ok={withImage.Ok} detail={imageText}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-HTTP-PROBE FAIL {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 自检：只验证「没配 Key 时会不会引导去填」和「设置页能不能打开」，不发真实请求。
    /// 用法：<c>FocusNote.exe --ai-settings-probe</c>
    /// </summary>
    public async Task AiSettingsProbeForTestAsync()
    {
        try
        {
            AiCredentials.EnsureLoaded();
            InkProbe.Log($"AI-SETTINGS hasKey={AiCredentials.HasKey} " +
                         $"model={AiCredentials.Settings.Model} " +
                         $"twoStage={AiCredentials.Settings.TwoStage}");

            var task = ShowAiSettingsDialogAsync();
            await Task.Delay(1500);

            var dialogs = FocusDialog.OpenCount;

            InkProbe.Log($"AI-SETTINGS-PROBE shown dialogs={dialogs} faulted={task.IsFaulted} " +
                         $"err={task.Exception?.GetBaseException().Message}");

            await Task.Delay(4000);

            InkProbe.Log("AI-SETTINGS-PROBE done");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-SETTINGS-PROBE FAIL {ex.GetType().Name} {ex.Message}");
        }
    }
}
