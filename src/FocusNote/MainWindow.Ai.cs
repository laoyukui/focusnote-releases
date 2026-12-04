using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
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

        var ring = new ProgressRing
        {
            IsActive = true,
            Width = 28,
            Height = 28,
            Foreground = Res("Accent"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var label = new TextBlock
        {
            Text = settings.TwoStage ? "正在读题，随后解题…" : "正在读题并解答…",
            FontSize = 13,
            Foreground = Res("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(ring);
        row.Children.Add(label);

        var busy = new FocusDialog
        {
            Title = "AI 解题中",
            Content = row,
            CloseButtonText = "取消",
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
        finally
        {
            // 用户点了取消的话弹框已经自己关了，这时再 Hide 会抛，忽略即可
            try { busy.Hide(); } catch { }
        }

        try { await op; } catch { }

        return answer;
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

        var body = new StackPanel { Spacing = 10, Width = 420 };

        body.Children.Add(new TextBlock
        {
            Text = "AI 解题连的是 DeepSeek，用你自己的 Key。Key 只存在这台电脑上"
                 + "（Windows 按当前用户加密），不会上传到我们的服务器。",
            FontSize = 12,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap
        });

        var status = new TextBlock
        {
            Text = AiCredentials.HasKey
                ? $"当前已配置：{AiCredentials.MaskKey(AiCredentials.ApiKey)}"
                : "当前还没配置 Key",
            FontSize = 12,
            Foreground = AiCredentials.HasKey ? Res("TextPrimary") : Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(status);

        body.Children.Add(new TextBlock
        {
            Text = "Key",
            FontSize = 12,
            Foreground = Res("TextSecondary")
        });

        var keyBox = new PasswordBox
        {
            PlaceholderText = AiCredentials.HasKey ? "填新的可替换，留空保持不变" : "sk-...",
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(keyBox);

        body.Children.Add(new TextBlock
        {
            Text = "模型",
            FontSize = 12,
            Foreground = Res("TextSecondary"),
            Margin = new Thickness(0, 4, 0, 0)
        });

        // 索引就是模型档位，别用可见文本反查（改了文案就全错）
        var modelBox = new ComboBox
        {
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        modelBox.Items.Add("deepseek-flash  ·  能读图，快且便宜（推荐）");
        modelBox.Items.Add("deepseek-v4-pro  ·  推理更强，但不读图");
        modelBox.SelectedIndex = AiCredentials.Settings.Model.Contains("pro", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        body.Children.Add(modelBox);

        var twoStageRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        twoStageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        twoStageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var twoStageTexts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        twoStageTexts.Children.Add(new TextBlock
        {
            Text = "先识题再解题",
            FontSize = 13,
            Foreground = Res("TextPrimary")
        });
        twoStageTexts.Children.Add(new TextBlock
        {
            Text = "先用能读图的模型把题抄成文字，再交给推理更强的模型解。难题更准，费用约 3 倍、慢几秒。",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 320
        });
        twoStageRow.Children.Add(twoStageTexts);

        var twoStageSwitch = new ToggleSwitch
        {
            IsOn = AiCredentials.Settings.TwoStage,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(twoStageSwitch, 1);
        twoStageRow.Children.Add(twoStageSwitch);
        body.Children.Add(twoStageRow);

        var hint = new TextBlock
        {
            Text = "",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextTertiary")
        };
        body.Children.Add(hint);

        body.Children.Add(new TextBlock
        {
            Text = "申请地址：platform.deepseek.com → 左侧「API keys」→ 创建。充 10 块钱能用很久，"
                 + "一次解题大约半分钱（工作日 9-12 点、14-18 点是峰时价，贵一倍）。",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });

        // 0.9.23：和设置页同一个坑 —— 内容比窗口高时 ContentDialog 直接裁掉，
        // 底部的「申请地址」和按钮会看不见也滑不动。窗口一矮就复现，所以照备份面板套一层。
        var contentScroll = new ScrollViewer
        {
            Content = body,
            Width = 432,
            MaxHeight = Math.Clamp(Root.ActualHeight - 230, 160, 520),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };

        var dialog = new FocusDialog
        {
            Title = "AI 解题设置",
            Content = contentScroll,
            PrimaryButtonText = "保存",
            SecondaryButtonText = "测试连接",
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
                Model = modelBox.SelectedIndex == 1 ? "deepseek-v4-pro" : "deepseek-flash",
                ProModel = AiCredentials.Settings.ProModel,
                TwoStage = twoStageSwitch.IsOn
            });

            status.Text = AiCredentials.HasKey
                ? $"当前已配置：{AiCredentials.MaskKey(AiCredentials.ApiKey)}"
                : "当前还没配置 Key";
            status.Foreground = AiCredentials.HasKey ? Res("TextPrimary") : Res("TextTertiary");
        }

        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            Persist();
            hint.Foreground = Res("TextSecondary");
            hint.Text = "已保存。";
        };

        dialog.SecondaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;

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
