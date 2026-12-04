using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace FocusNote;

/// <summary>
/// 答案面板（0.9.21 第三步）：WebView2 + KaTeX 渲染公式，并能把答案截成一张图贴回题目旁边。
///
/// <para>
/// 为什么非要内嵌浏览器：答案里几乎一定有分式、根号、上下标、单位斜体。
/// <c>TextBlock</c> 只能显示 LaTeX 源码（<c>\frac{1}{2}</c>），比不渲染还难读。
/// KaTeX 是目前最省事的一条路 —— 一个 275KB 的脚本 + 一堆字体，离线可用、不用联网。
/// </para>
///
/// <para>
/// 为什么截图一定要用 <c>CapturePreviewAsync</c>，不能用 JS 转图库：
/// KaTeX 的公式**全靠一套专用字体**（KaTeX_Main / KaTeX_Math …）。
/// 用 html2canvas 之类的库转图时，字体经常带不进去，结果是关键符号全变方框 ——
/// 比不渲染更糟。让 WebView2 自己渲染完再截，字体天然正确，也不依赖第三方库。
/// </para>
///
/// <para>
/// 页面资源（KaTeX 脚本、样式、字体）走**虚拟主机映射**而不是 <c>file://</c>：
/// 字体是跨域受限资源，<c>file://</c> 页面的 origin 是 opaque，Chrome 内核会拒绝加载字体，
/// 结果又是方框。映射成一个 https 虚拟域，同源就没这个问题。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>虚拟主机名。只在进程内部有效，不会真的发请求出去。</summary>
    /// <summary>
    /// 虚拟主机名。必须用**永远不会被解析**的保留域名。
    ///
    /// <para>0.9.101 之前叫 <c>focusnote.ai</c> —— 那是个真实存在、会被 DNS 解析的域名，
    /// WebView2 156 之后对虚拟主机和真实域名同名的处理变了，导航直接
    /// <c>ConnectionAborted</c>，于是每次报告都退回纯文字兜底（就是「内容太多」的真相）。
    /// <c>.invalid</c> 是 RFC 2606 保留给文档示例的顶级域，DNS 保证解析不出来，
    /// 虚拟主机映射才是唯一解释者。</para>
    /// </summary>
    private const string AiWebHost = "focusnote.invalid";

    /// <summary>答案正文宽度（DIP）。和对话框宽度配套，改一个要改另一个。</summary>
    private const double AiPanelWidth = 720;

    /// <summary>面板里的浏览器。<see cref="CaptureAnswerPngAsync"/> 和贴图都要用它。</summary>
    private WebView2? _aiWeb;

    private FocusDialog? _aiPanel;

    /// <summary>「贴到题目旁」的目标页与目标区域（页内 DIP）。</summary>
    /// <remarks>
    /// 必须**在发请求之前**就记下来：解题要几秒钟，这期间用户可能已经点掉套索、
    /// 翻到别的页。等答案回来再去读 <c>_lassoPdfRegion</c>，多半已经是 null。
    /// </remarks>
    private PageView? _aiTargetPage;

    private Rect _aiTargetRegion;

    /// <summary>点 AI 那一刻把落点记下来，见 <see cref="_aiTargetPage"/> 的说明。</summary>
    private void CaptureAiTarget()
    {
        _aiTargetPage = _lassoOwner;
        _aiTargetRegion = _lassoPdfRegion ?? new Rect(0, 0, 0, 0);
    }

    // ==================== 资源准备 ====================

    /// <summary>
    /// WebView2 的运行时要装没装。
    ///
    /// <para>
    /// 用 Evergreen 模式（复用系统里的 Edge 运行时），安装包只多约 2MB；
    /// 代价是不能假设目标机器一定有 —— Win11 自带、Win10 绝大多数装了 Edge 的也有，
    /// 但必须检测，装不上就退回纯文字面板，不能白屏。
    /// </para>
    /// </summary>
    private static string? WebViewRuntimeVersion()
    {
        try
        {
            return CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>WebView2 的用户数据目录。</summary>
    /// <remarks>
    /// 一定要显式指定：默认会落在 exe 旁边，而 Inno 装在 Program Files 下，
    /// 那个目录普通用户**没有写权限**，初始化会直接失败（表现为点开一片空白）。
    /// </remarks>
    private static string AiWebUserDataDir()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FocusNote", "WebView2");

        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 把 KaTeX 资源和这一份页面铺到一个临时目录里，返回目录路径。
    /// 资源只在缺失或大小变化时复制一次（600KB，不值得每次解题都拷）。
    /// </summary>
    private static async Task<string> PrepareAiWebDirAsync(string html)
    {
        var dir = Path.Combine(Path.GetTempPath(), "focusnote-ai-web");
        Directory.CreateDirectory(dir);

        var src = Path.Combine(AppContext.BaseDirectory, "Assets", "katex");

        await Task.Run(() =>
        {
            CopyIfChanged(Path.Combine(src, "katex.min.js"), Path.Combine(dir, "katex.min.js"));
            CopyIfChanged(Path.Combine(src, "katex.min.css"), Path.Combine(dir, "katex.min.css"));

            var srcFonts = Path.Combine(src, "fonts");
            if (!Directory.Exists(srcFonts)) return;

            var dstFonts = Path.Combine(dir, "fonts");
            Directory.CreateDirectory(dstFonts);

            foreach (var f in Directory.GetFiles(srcFonts, "*.woff2"))
                CopyIfChanged(f, Path.Combine(dstFonts, Path.GetFileName(f)));
        });

        await File.WriteAllTextAsync(Path.Combine(dir, "page.html"), html, Encoding.UTF8);
        return dir;
    }

    private static void CopyIfChanged(string from, string to)
    {
        try
        {
            var a = new FileInfo(from);
            if (!a.Exists) return;

            var b = new FileInfo(to);
            if (b.Exists && b.Length == a.Length) return;

            File.Copy(from, to, overwrite: true);
        }
        catch
        {
            // 单个字体拷失败只是少一种字形，不值得让整条链路挂掉
        }
    }

    // ==================== 面板 ====================

    /// <summary>
    /// 显示答案。公式渲染可用就走 WebView2 面板，否则退回纯文字面板。
    ///
    /// <para>
    /// 失败（Key 错、超时、余额不足）仍然走老的文字面板 —— 错误说明是几行中文，
    /// 为它启一个浏览器毫无意义，还慢。
    /// </para>
    /// </summary>
    private async Task ShowAiAnswerPanelAsync(AiAnswer answer, string pngPath)
    {
        if (!answer.Ok || WebViewRuntimeVersion() is null)
        {
            await ShowAnswerDialogAsync(answer, pngPath);
            return;
        }

        var dark = ThemeService.IsDark;

        var html = AiAnswerHtml.Build(
            answer.Text, dark,
            // 浅色主题用纯白而不是画布灰（#FCFCFC）：这张图会被贴到纸面上，
            // 差三个色阶在屏幕上看不出来，贴在白纸上却是一块灰印子
            dark ? Hex("CanvasBg", "#121513") : "#FFFFFF",
            Hex("TextPrimary", dark ? "#EDEFED" : "#1C201D"),
            Hex("TextTertiary", dark ? "#7C848A" : "#98A0A6"),
            Hex("Accent", "#6256E8"),
            Hex("Divider", dark ? "#2A2F2B" : "#ECECEC"));

        var web = new WebView2
        {
            Width = AiPanelWidth,
            // 420 而不是 360：常见长度的解答刚好不到 400，多给一点就不会一上来就出滚动条。
            // 再长还是要滚，那是正常的。
            Height = 420,
            DefaultBackgroundColor = dark ? Windows.UI.Color.FromArgb(255, 18, 21, 19)
                                          : Windows.UI.Color.FromArgb(255, 255, 255, 255)
        };

        _aiWeb = web;

        var host = new Grid { Height = 420, HorizontalAlignment = HorizontalAlignment.Left };
        var ring = new ProgressRing
        {
            IsActive = true,
            Width = 26,
            Height = 26,
            Foreground = Res("Accent"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        host.Children.Add(ring);

        var body = new StackPanel { Spacing = 8, Width = AiPanelWidth };

        if (File.Exists(pngPath)) body.Children.Add(MakeQuestionThumb(pngPath, 116));

        body.Children.Add(new TextBlock
        {
            Text = "上面这张是发给 AI 的图。认错了就重新圈选再点一次。",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });

        body.Children.Add(host);

        var dialog = new FocusDialog
        {
            Title = "AI 的解答",
            Content = body,
            PrimaryButtonText = "贴到题目旁",
            SecondaryButtonText = "复制文字",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        // ContentDialog 默认最大宽度 548，装不下 720 的正文。
        // 这两个键是模板里查的主题资源，在实例上覆盖即可，不用改全局样式。
        dialog.Resources["ContentDialogMaxWidth"] = AiPanelWidth + 60;
        dialog.Resources["ContentDialogMinWidth"] = AiPanelWidth + 60;

        StyleDialog(dialog);
        _aiPanel = dialog;

        var ready = false;

        dialog.Opened += async (_, _) =>
        {
            host.Children.Clear();
            host.Children.Add(web);

            ready = await InitAiWebAsync(web, html);
            if (!ready)
            {
                host.Children.Clear();
                host.Children.Add(new TextBlock
                {
                    Text = "公式渲染没能启动，答案改用纯文字显示。",
                    FontSize = 12.5,
                    Foreground = Res("TextSecondary"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
        };

        dialog.SecondaryButtonClick += (_, args) =>
        {
            // 复制走的是**原文**（带 $ 的 Markdown），粘到别处还能再渲染；
            // 粘成渲染后的纯文本反而丢了公式结构
            try
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(answer.Text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            }
            catch (Exception ex)
            {
                InkProbe.Log($"AI-COPY fail {ex.Message}");
            }

            args.Cancel = true;   // 复制完不关窗，用户可能还要贴图
            ShowPanelHint("已复制到剪贴板");
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            // 关键：截图必须发生在**窗口还开着**的时候。
            // 一旦让它关掉，WebView2 随之销毁，CapturePreviewAsync 只能拿到空白。
            args.Cancel = true;

            var (ok, path) = await CaptureAnswerPngAsync(web);
            if (!ok || path is null)
            {
                ShowPanelHint("没能把答案转成图片，可以先「复制文字」。");
                return;
            }

            var placed = await PasteAnswerBesideQuestionAsync(path);
            if (placed) dialog.Hide();
            else ShowPanelHint("图片没贴上去，可能是这一页已经关掉了。");
        };

        await dialog.ShowAsync();

        // 面板关掉后把浏览器摘掉：它持有独立的渲染进程，留着白占内存
        try { web.Close(); } catch { }

        _aiWeb = null;
        _aiPanel = null;
    }

    /// <summary>面板底部那句灰色小提示，操作反馈都用它，不再弹二级对话框。</summary>
    private void ShowPanelHint(string text)
    {
        if (_aiPanel?.Content is not StackPanel body) return;

        var hint = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = Res("Accent"),
            TextWrapping = TextWrapping.Wrap
        };

        body.Children.Add(hint);

        // 3 秒后自己消失，免得堆一列提示
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            body.Children.Remove(hint);
        };
        timer.Start();
    }

    private Border MakeQuestionThumb(string pngPath, double maxHeight)
    {
        try
        {
            // DecodePixelWidth 要在 UriSource 之前设，否则不生效（和插图那边同一个坑）
            var src = new BitmapImage { DecodePixelWidth = 760 };
            src.UriSource = new Uri(pngPath);

            return new Border
            {
                MaxHeight = maxHeight,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = Res("Divider"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new Image { Source = src, Stretch = Stretch.Uniform }
            };
        }
        catch
        {
            return new Border { Height = 0 };
        }
    }

    private async Task<bool> InitAiWebAsync(WebView2 web, string html)
    {
        try
        {
            var dir = await PrepareAiWebDirAsync(html);

            // 用户数据目录必须显式指定：默认会落在 exe 旁边，而 Inno 装在 Program Files 下，
            // 普通用户没有写权限，初始化会失败（表现为点开一片空白）。
            //
            // 用官方环境变量而不是 CoreWebView2Environment.CreateAsync：
            // 这个 WebView2 投影版本里 CreateAsync 的重载签名和 .NET 包对不上，
            // 传 2 个或 3 个参数都编不过。环境变量在「第一次创建环境」时生效，效果一样，
            // 而且不用担心弄错参数顺序。
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", AiWebUserDataDir());

            await web.EnsureCoreWebView2Async();

            var core = web.CoreWebView2;
            if (core is null) return false;

            // 这是「本地文件夹当网站」的标准做法：页面和资源同源，
            // 字体才加载得出来（file:// 会被字体跨域规则挡掉，公式全变方框）
            core.SetVirtualHostNameToFolderMapping(
                AiWebHost, dir, CoreWebView2HostResourceAccessKind.Allow);

            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;

            // 调试口子：想单独看渲染效果时，把 page.html 丢进浏览器
            InkProbe.Log($"AI-WEB dir={dir} runtime={WebViewRuntimeVersion()}");

            async Task<bool> NavigateOnceAsync()
            {
                var done = new TaskCompletionSource<bool>();

                void OnDone(object? s, CoreWebView2NavigationCompletedEventArgs e)
                {
                    core.NavigationCompleted -= OnDone;
                    if (!e.IsSuccess) InkProbe.Log($"AI-WEB nav status={e.WebErrorStatus}");
                    done.TrySetResult(e.IsSuccess);
                }

                core.NavigationCompleted += OnDone;
                core.Navigate($"https://{AiWebHost}/page.html");
                return await done.Task;
            }

            var ok = await NavigateOnceAsync();

            // 0.9.101：WebView2 刚拉起来时第一下导航偶发失败（多是 ConnectionAborted，
            // 上一个进程的渲染子进程还没退干净）。等一拍重来一次，比直接退回纯文字强得多。
            if (!ok)
            {
                await Task.Delay(450);
                ok = await NavigateOnceAsync();
            }

            if (!ok)
            {
                InkProbe.Log("AI-WEB nav fail (retried)");
                return false;
            }

            // 字体是异步加载的，导航完成不代表公式已经排好版。
            // 不等这一步，截出来的图会有一两处符号错位。
            await Task.Delay(260);
            return true;
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-WEB INIT fail {ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    // ==================== 截图 ====================

    /// <summary>
    /// 把面板里的答案整篇截成一张 PNG。
    ///
    /// <para>
    /// <c>CapturePreviewAsync</c> 只截**视口**。答案比 380 高的时候直接截会丢下半截，
    /// 所以先问网页要真实内容高度，把控件临时撑到那么高，等它重排完再截。
    /// 控件被父容器裁掉不影响它自己的渲染面，截出来仍是完整高度。
    /// </para>
    /// </summary>
    private async Task<(bool Ok, string? Path)> CaptureAnswerPngAsync(WebView2 web)
    {
        try
        {
            if (web.CoreWebView2 is null) return (false, null);

            var raw = await web.ExecuteScriptAsync("Math.ceil(document.body.scrollHeight)");
            _ = int.TryParse(raw.Trim('"'), out var contentH);

            // 上限 4200：再长的答案也不该整页贴，撑太大 webview 会渲染失败
            var target = Math.Clamp(contentH > 0 ? contentH + 4 : 420, 140, 4200);

            var old = web.Height;
            web.Height = target;

            await Task.Delay(320);   // 等重排 + 渲染一帧

            var path = Path.Combine(
                Path.GetTempPath(), "focusnote-ai",
                $"answer-{DateTime.Now:MMdd-HHmmss}.png");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            using (var stream = new InMemoryRandomAccessStream())
            {
                await web.CoreWebView2.CapturePreviewAsync(
                    CoreWebView2CapturePreviewImageFormat.Png, stream);

                stream.Seek(0);
                using var file = File.Create(path);
                await stream.AsStreamForRead().CopyToAsync(file);
            }

            web.Height = old;

            var bytes = new FileInfo(path).Length;
            InkProbe.Log($"AI-CAP ok contentH={contentH} used={target} bytes={bytes} file={path}");

            return (bytes > 2000, path);
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-CAP FAIL {ex.GetType().Name} {ex.Message}");
            return (false, null);
        }
    }

    // ==================== 贴图 ====================

    /// <summary>把截出来的答案图贴到题目旁边。返回 false 表示当前页已经不可用。</summary>
    private async Task<bool> PasteAnswerBesideQuestionAsync(string pngPath)
    {
        if (_active is not { } session || _aiTargetPage is not { } page) return false;
        if (!session.Pages.Contains(page)) return false;

        var (nw, nh) = await Task.Run(() => ImageLibrary.Measure(pngPath));
        if (nw <= 0 || nh <= 0) return false;

        string fileName;
        try
        {
            fileName = ImageLibrary.Import(session.Entry.Id, pngPath);
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-PASTE import fail {ex.Message}");
            return false;
        }

        var image = new ImageObject
        {
            File = fileName,
            NoteId = session.Entry.Id,
            NaturalW = nw,
            NaturalH = nh
        };

        PlaceBesideQuestion(image, page, _aiTargetRegion, nw, nh);

        page.Images.Add(image);
        RenderImages(page);

        Record(new UndoStep
        {
            Page = page.Index,
            ImageChanges = [new ImageChange(image, null, image.Clone())]
        });

        MarkDirty(page.Index);

        InkProbe.Log($"AI-PASTE ok page={page.Index} n={nw}x{nh} " +
                     $"box={image.X:F0},{image.Y:F0} {image.W:F0}x{image.H:F0} " +
                     $"anchor={_aiTargetRegion.Left:F0},{_aiTargetRegion.Top:F0} " +
                     $"{_aiTargetRegion.Width:F0}x{_aiTargetRegion.Height:F0}");

        // 贴完就不再需要那个选中框了；不清掉的话框上还挂着「AI」按钮，
        // 用户会以为刚才没生效
        ClearLasso();
        return true;
    }

    /// <summary>
    /// 给答案图找个落点，优先级：题目右边 → 题目下方 → 右下角。
    ///
    /// <para>
    /// 三级避让不是过度设计：题目常常横跨整页宽，右边根本没地方；而贴着页底的一道题
    /// 下方也没地方。这时候只能缩到右下角 —— 宁可小一点，也不能把图甩到页面外面
    /// （页面外的东西打印和导出都会丢）。
    /// </para>
    /// </summary>
    private static void PlaceBesideQuestion(ImageObject img, PageView page, Rect q, int nw, int nh)
    {
        const double M = 26;     // 页边留白
        const double GAP = 18;   // 和题目的间距

        var aspect = (nw > 0 && nh > 0) ? (double)nh / nw : 1.4;
        var maxH = page.H - 2 * M;

        // ① 右边
        var spaceRight = page.W - M - (q.Right + GAP);
        if (q.Width > 0 && spaceRight >= 210)
        {
            var w = Math.Min(spaceRight, Math.Clamp(q.Width * 1.05, 240, 430));
            var h = w * aspect;

            if (h <= maxH)
            {
                img.W = w;
                img.H = h;
                img.X = q.Right + GAP + w / 2;
                img.Y = Math.Clamp(q.Top + h / 2, M + h / 2, page.H - M - h / 2);
                return;
            }
        }

        // ② 下方
        var spaceBottom = page.H - M - (q.Bottom + GAP);
        if (q.Height > 0 && spaceBottom >= 150)
        {
            var w = Math.Min(page.W - 2 * M, Math.Clamp(q.Width, 300, 560));
            var h = w * aspect;

            if (h > spaceBottom)
            {
                h = spaceBottom;
                w = h / aspect;
            }

            if (w >= 200)
            {
                img.W = w;
                img.H = h;
                img.X = Math.Clamp(q.Left + w / 2, M + w / 2, page.W - M - w / 2);
                img.Y = q.Bottom + GAP + h / 2;
                return;
            }
        }

        // ③ 右下角兜底：能读就行，用户自己拖
        var w3 = Math.Min(page.W * 0.42, Math.Max(200, page.W * 0.34));
        var h3 = w3 * aspect;

        if (h3 > maxH * 0.75)
        {
            h3 = maxH * 0.75;
            w3 = h3 / aspect;
        }

        img.W = w3;
        img.H = h3;
        img.X = page.W - M - w3 / 2;
        img.Y = page.H - M - h3 / 2;
    }

    /// <summary>取主题色，转成网页能用的 #RRGGBB。</summary>
    private static string Hex(string key, string fallback)
    {
        try
        {
            if (ThemeService.Find(key) is SolidColorBrush brush)
                return $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";
        }
        catch
        {
            // 主题还没加载完就退到默认值
        }

        return fallback;
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 自检：拿一段带公式的假答案走一遍「渲染 → 截图 → 贴到题目旁」。
    ///
    /// <para>
    /// 不用真 Key 也能验证这一步的全部风险：KaTeX 字体有没有加载（截图里能看出来）、
    /// 截图高度对不对（长答案不能只剩半截）、落点算得对不对（日志里有几何值）。
    /// </para>
    ///
    /// 用法：<c>FocusNote.exe --ai-panel-probe</c>（库里要有一篇 PDF 笔记）。
    /// </summary>
    public async Task AiPanelProbeForTestAsync()
    {
        try
        {
            if (!await PrepareAiProbeSelectionAsync()) return;

            CaptureAiTarget();

            // 造一段典型答案：行内公式、独立公式、列表、加粗、标题全都要过一遍。
            // 少了任何一类，对应的渲染分支就等于没测。
            var answer = new AiAnswer(true, """
                我看到的题目是：如图所示的电路中，电源电压恒为 6 V，闭合开关后电流表读数为 0.3 A，求电阻 R 的阻值。

                ## 解答

                由欧姆定律 $I = \dfrac{U}{R}$ 变形可得 $R = \dfrac{U}{I}$，代入数据：

                $$R = \frac{6\ \text{V}}{0.3\ \text{A}} = 20\ \Omega$$

                再验算一遍功率，确认数量级合理：

                $$P = UI = 6 \times 0.3 = 1.8\ \text{W}$$

                - 电阻为 $20\ \Omega$
                - 功率为 $1.8\ \text{W}$
                - 若换成 $10\ \Omega$ 的电阻，电流会变成 $0.6\ \text{A}$

                **答：电阻 R 的阻值是 20 Ω。**
                """, null);

            var pngPath = Path.Combine(
                Path.GetTempPath(), "focusnote-ai",
                $"probe-q-{DateTime.Now:MMdd-HHmmss}.png");

            Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);
            await RenderSelectionToPngAsync(pngPath);

            _ = ShowAiAnswerPanelAsync(answer, pngPath);

            // 等 WebView2 起进程、加载字体、排完版。首次启动最慢（要拉运行时），给足时间。
            await Task.Delay(5000);

            if (_aiWeb is not { } web)
            {
                InkProbe.Log("AI-PANEL FAIL 面板没建起来");
                return;
            }

            var (ok, cap) = await CaptureAnswerPngAsync(web);
            InkProbe.Log($"AI-PANEL capture ok={ok} file={cap}");

            if (ok && cap is not null)
            {
                var placed = await PasteAnswerBesideQuestionAsync(cap);
                InkProbe.Log($"AI-PANEL paste={placed}");
            }

            await Task.Delay(600);

            try { _aiPanel?.Hide(); } catch { }

            InkProbe.Log("AI-PANEL done");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-PANEL FAIL {ex.GetType().Name} {ex.Message}");
        }
    }
}
