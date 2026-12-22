using System.Globalization;
using System.Text.Json;
using FocusNote.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace FocusNote;

/// <summary>
/// HTML 课件板块（0.9.126）。
///
/// <para><b>两块东西：</b>① 课件库，和试卷分析台一样盖在首页笔记区之上；
/// ② 播放器，挂在 <c>Root</c> 最上层、整窗大小，标签栏 / 工具栏 / 画布全被它盖住。</para>
///
/// <para><b>为什么播放器是独立一层而不是第四个视图：</b>播放课件时用户不再需要
/// 标签栏、工具栏、页码浮岛，也不该有它们的占位。做成 Root 的最后一层以后，
/// 「全屏」只需要把播放条那一行的行高归零，剩下的就是纯课件，不存在任何空出来的
/// 工具条位置；退出播放把整层 Collapsed 掉，编辑页 / 首页原样回来。</para>
///
/// <para><b>手写：</b>笔迹画在网页里（<see cref="CoursewareInk"/>），不是 XAML 叠层。
/// WinUI 3 的 WebView2 是独立子窗口，XAML 压不上去，这是唯一可靠的写法，
/// 而且顺带解决了缩放 / 全屏 / 翻页时的对齐问题。</para>
/// </summary>
public sealed partial class MainWindow
{
    private const string CwWebHost = "courseware.focusnote.invalid";

    /// <summary>课件库这一层是不是开着（左栏高亮、拖放提示都看它）。</summary>
    private bool _coursewareMode;

    /// <summary>正在播放的课件。null = 播放器没开。</summary>
    private CoursewareItem? _cwItem;

    private WebView2? _cwWeb;

    /// <summary>当前播放的地址，刷新时重导航用。</summary>
    private string _cwUrl = "";

    private bool _cwFull;

    /// <summary>
    /// 是否书写：true = 手写笔可落笔；false = 不书写，鼠标 / 手指 / 笔都只操作网页。
    /// 默认不书写——光标保持系统鼠标样式，要写的人自己点一下「笔」。
    /// 注意书写开启后也只认手写笔，鼠标和手指仍旧是点击 / 翻页 / 滚动。
    /// </summary>
    private bool _cwPen = false;

    private bool _cwEraser;
    private string _cwColor = "#E23B3B";
    private double _cwWidth = 3.6;

    /// <summary>课件橡皮直径（CSS 像素）。笔宽和橡皮大小分开记，切换工具不串档。</summary>
    private double _cwEraserWidth = 32;

    /// <summary>代码在同步单选按钮时置位，避免 Checked 反过来又去改网页状态（来回打乒乓）。</summary>
    private bool _cwSyncing;

    private DispatcherTimer? _cwToastTimer;

    /// <summary>自检模式：不要弹模态框（弹了会把自检卡住，外面看不到任何后续日志）。</summary>
    private bool _cwProbeMode;

    /// <summary>
    /// 关掉 WebView2 渲染进程的沙箱。
    /// <para>有的机器（实测 WebView2 158.0.4370.45 那一版）渲染子进程一启动就
    /// <c>RenderProcessExited / Crashed</c>，页面全白、每 0.3 秒崩一次，
    /// 而且带不带 GPU、换不换用户数据目录都不影响。这时候只有一个办法有效：
    /// 起内核时加 <c>--no-sandbox</c>。</para>
    /// <para>默认<b>不</b>加，只在第一次播放被崩掉之后自动重试时才加 —— 能不关就
    /// 不关，别为了个别机器把所有用户的沙箱一起搭进去。</para>
    /// </summary>
    private bool _cwNoSandbox;

    /// <summary>已经在重建内核了，防止崩溃事件连着来几下时重复重建。</summary>
    private bool _cwRestarting;

    /// <summary>页面至少成功加载过一次。崩过之后再崩，就不是「沙箱起不来」的事了。</summary>
    private bool _cwLoadedOnce;

    // ==================== 课件库 ====================

    private void CoursewareNav_Click(object sender, RoutedEventArgs e) => ShowCoursewareBoard();

    private void ShowCoursewareBoard()
    {
        // 先回家（顺手收起编辑页的浮层、分析台），再开门
        ShowHome();

        CoursewareBoard.Visibility = Visibility.Visible;
        _coursewareMode = true;

        SyncBoardNavHighlights();
        UpdateNavSelection();

        RefreshCoursewareUi();
    }

    /// <summary>左栏别的入口被点中时收起课件库（和 <see cref="LeaveAnalysisIfOpen"/> 同一个道理）。</summary>
    private void LeaveCoursewareIfOpen()
    {
        if (_coursewareMode) HideCoursewareBoard();
    }

    private void HideCoursewareBoard()
    {
        if (CoursewareBoard is null) return;

        CoursewareBoard.Visibility = Visibility.Collapsed;
        _coursewareMode = false;
        SyncBoardNavHighlights();
    }

    private void RefreshCoursewareUi()
    {
        if (CoursewareCardHost is null) return;

        var items = CoursewareStore.All;
        CoursewareCardHost.Children.Clear();

        foreach (var item in items)
            CoursewareCardHost.Children.Add(BuildCoursewareCard(item));

        var missing = items.Count(i => !CoursewareStore.Exists(i));

        CoursewareEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CoursewareSectionTitle.Text = items.Count == 0
            ? "我的课件"
            : $"我的课件 · {items.Count} 个";

        CountCourseware.Text = items.Count.ToString();
        CoursewareSubtitle.Text = items.Count switch
        {
            0 => "把 .html 课件加进来，播放、全屏、边讲边写",
            _ when missing > 0 => $"共 {items.Count} 个，其中 {missing} 个文件已不在原处",
            _ => $"共 {items.Count} 个，点卡片开始播放；播放时可全屏、可用笔写"
        };
    }

    private FrameworkElement BuildCoursewareCard(CoursewareItem item)
    {
        var exists = CoursewareStore.Exists(item);
        var root = new StackPanel { Spacing = 0 };

        // ---- 标题行：方块图标 + 文件名 ----
        var titleRow = new Grid();
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = Res(exists ? "AccentSoft" : "HoverBg"),
            Child = new FontIcon
            {
                Glyph = "\uF160",
                FontSize = 15,
                FontFamily = IconFace,
                Foreground = Res(exists ? "Accent" : "IconMuted")
            }
        };
        titleRow.Children.Add(icon);

        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.Title) ? "未命名课件" : item.Title,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Grid.SetColumn(titleBlock, 1);
        titleRow.Children.Add(titleBlock);
        root.Children.Add(titleRow);

        // ---- 元信息 ----
        var meta = new List<string>();
        var folder = CoursewareStore.FolderOf(item);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            try { meta.Add(new DirectoryInfo(folder).Name); } catch { /* 路径怪就少一段信息 */ }
        }

        if (exists)
        {
            try
            {
                var info = new FileInfo(item.Path);
                meta.Add(info.LastWriteTime.ToString("M月d日 HH:mm"));
                meta.Add(FormatSize(info.Length));
            }
            catch { /* 读不到就只显示文件夹 */ }
        }

        root.Children.Add(new TextBlock
        {
            Text = exists
                ? string.Join(" · ", meta)
                : "文件不在了 · 可能被移动或删除",
            FontSize = 11.5,
            Foreground = Res(exists ? "TextTertiary" : "DangerText"),
            Margin = new Thickness(0, 10, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        // ---- 操作行 ----
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            Margin = new Thickness(0, 12, 0, 0)
        };

        if (exists)
        {
            var play = new Button
            {
                Content = "播放",
                FontSize = 12.5,
                Padding = new Thickness(16, 5, 16, 6),
                CornerRadius = new CornerRadius(8),
                Background = Res("AccentSoft"),
                Foreground = Res("Accent"),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false
            };
            play.Tapped += (_, e) => e.Handled = true;
            play.Click += async (_, _) => await PlayCoursewareAsync(item);
            actions.Children.Add(play);

            actions.Children.Add(LinkAction("打开文件夹", () => RevealInExplorer(item)));
        }

        actions.Children.Add(LinkAction("移除", () => RemoveCourseware(item)));
        root.Children.Add(actions);

        var card = new Border
        {
            Width = 322,
            MinHeight = 132,
            Background = Res("Surface"),
            BorderThickness = new Thickness(1),
            BorderBrush = Res("Divider"),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 13, 14, 12),
            Child = root
        };

        card.Tapped += async (_, _) =>
        {
            if (CoursewareStore.Exists(item)) await PlayCoursewareAsync(item);
            else await ShowMessageAsync("课件不在了",
                $"找不到这个文件：\n{item.Path}\n\n如果课件被移动过，重新点「添加课件」选一次就行。");
        };

        return card;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
        return (bytes / 1024.0 / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
    }

    private void ShowCoursewareToast(string text)
    {
        CoursewareToast.Text = text;
        CoursewareToast.Visibility = Visibility.Visible;

        _cwToastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _cwToastTimer.Stop();

        _cwToastTimer.Tick -= CwToastTick;
        _cwToastTimer.Tick += CwToastTick;
        _cwToastTimer.Start();
    }

    private void CwToastTick(object? sender, object e)
    {
        _cwToastTimer?.Stop();
        if (CoursewareToast is not null) CoursewareToast.Visibility = Visibility.Collapsed;
    }

    private void RemoveCourseware(CoursewareItem item)
    {
        CoursewareStore.Remove(item.Id);
        RefreshCoursewareUi();
        ShowCoursewareToast($"已移除「{item.Title}」（只从列表里去掉，原文件没动）");
    }

    private void RevealInExplorer(CoursewareItem item)
    {
        try
        {
            var args = CoursewareStore.Exists(item)
                ? $"/select,\"{item.Path}\""
                : $"\"{CoursewareStore.FolderOf(item)}\"";

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = args,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowCoursewareToast("打不开文件夹：" + ex.Message);
        }
    }

    // ==================== 导入 ====================

    private async void CoursewareAdd_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");

            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;

            await AddCoursewareFilesAsync(files.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToList());
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("添加课件失败", ex.Message);
        }
    }

    private static bool IsHtml(string path) =>
        path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

    private async Task AddCoursewareFilesAsync(List<string> paths)
    {
        var added = new List<CoursewareItem>();
        var skipped = 0;

        foreach (var path in paths)
        {
            if (!IsHtml(path)) { skipped++; continue; }
            if (!File.Exists(path)) { skipped++; continue; }
            added.Add(CoursewareStore.Add(path));
        }

        if (added.Count == 0)
        {
            ShowCoursewareToast("只收 .html / .htm 文件，其它类型没有加进来");
            return;
        }

        RefreshCoursewareUi();

        if (added.Count == 1)
        {
            await PlayCoursewareAsync(added[0]);
            return;
        }

        ShowCoursewareToast(skipped > 0
            ? $"已加入 {added.Count} 个课件（跳过 {skipped} 个不支持的文件），点卡片开始播放"
            : $"已加入 {added.Count} 个课件，点卡片开始播放");
    }

    private void CoursewareDropZone_DragEnter(object sender, DragEventArgs e)
    {
        if (!_coursewareMode || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is { } ui)
        {
            ui.Caption = "加入课件库";
            ui.IsCaptionVisible = true;
        }
        CoursewareDropHint.Visibility = Visibility.Visible;
    }

    private void CoursewareDropZone_DragLeave(object sender, DragEventArgs e) =>
        CoursewareDropHint.Visibility = Visibility.Collapsed;

    private void CoursewareDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (!_coursewareMode) return;

        // 每次移动都要重设，只设 Enter 会让光标闪成「禁止」
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null) e.DragUIOverride.Caption = "松手加入课件库";
    }

    private async void CoursewareDropZone_Drop(object sender, DragEventArgs e)
    {
        CoursewareDropHint.Visibility = Visibility.Collapsed;
        if (!_coursewareMode) return;

        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

            var items = await e.DataView.GetStorageItemsAsync();
            var paths = new List<string>();

            foreach (var entry in items)
            {
                switch (entry)
                {
                    case IStorageFile file when IsHtml(file.Path):
                        paths.Add(file.Path);
                        break;

                    // 拖进来一整个课件文件夹时，自动认里面的 index.html
                    case IStorageFolder folder:
                        foreach (var name in new[] { "index.html", "index.htm" })
                        {
                            var candidate = Path.Combine(folder.Path, name);
                            if (File.Exists(candidate)) { paths.Add(candidate); break; }
                        }
                        break;
                }
            }

            if (paths.Count == 0)
            {
                await ShowMessageAsync("没法加入", "请拖入 .html / .htm 课件文件，或者包含 index.html 的整个课件文件夹。");
                return;
            }

            await AddCoursewareFilesAsync(paths);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("加入课件失败", ex.Message);
        }
    }

    // ==================== 播放器：打开 / 关闭 ====================

    private async Task PlayCoursewareAsync(CoursewareItem item)
    {
        if (item is null) return;

        if (!CoursewareStore.Exists(item))
        {
            await ShowMessageAsync("课件不在了",
                $"找不到这个文件：\n{item.Path}\n\n如果课件被移动过，重新点「添加课件」选一次就行。");
            RefreshCoursewareUi();
            return;
        }

        if (WebViewRuntimeVersion() is null)
        {
            await ShowMessageAsync("缺少 WebView2 运行库",
                "播放 HTML 课件要用系统的 Microsoft Edge WebView2 运行库，这台机器上没找到。\n\n" +
                "装一次就好：搜「WebView2 Runtime 下载」，在微软官网下载 Evergreen 版安装，装完再点播放。");
            return;
        }

        _cwItem = item;
        CoursewareStore.Touch(item);
        _cwLoadedOnce = false;

        CoursewareTitle.Text = string.IsNullOrWhiteSpace(item.Title) ? "HTML 课件" : item.Title;
        CoursewareStatus.Text = "正在打开…";
        SetCoursewareLoading(true);

        CoursewarePlayer.Visibility = Visibility.Visible;
        SetDragArea(CoursewareDragArea);

        // 播放条的右端要让开系统的最小化 / 关闭按钮；窗口没变尺寸，只能自己补一次
        ApplyTitleBarInsets();

        // 每次进来都从「不书写」开始：光标保持鼠标样式、鼠标和手指照常操作课件，
        // 要写的人点一下「笔」或「橡皮」即可。写字节奏、颜色粗细仍沿用上次的选择，
        // 只是不再默认进入书写——避免一打开十字光标就去抢网页的点击。
        _cwPen = false;
        _cwEraser = false;
        // 继承编辑器里选好的橡皮大小（课件里的三档是细 / 中 / 粗）
        _cwEraserWidth = AppSettings.EraserRadius * 2;
        SyncCoursewareToolUi();

        try
        {
            await EnsureCoursewareWebAsync();
        }
        catch (Exception ex)
        {
            InkProbe.Log("CW play fail " + ex);
        }

        // 播放器打开后把焦点交给网页，方向键 / 空格翻页立刻就能用
        try { _cwWeb?.Focus(FocusState.Programmatic); } catch { /* 拿不到焦点不影响播放 */ }
    }

    private async Task EnsureCoursewareWebAsync()
    {
        var item = _cwItem;
        if (item is null) return;

        var folder = CoursewareStore.FolderOf(item);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            SetCoursewareLoading(false);
            await ShowMessageAsync("打不开课件", $"找不到课件所在的文件夹：\n{folder}");
            return;
        }

        try
        {
            var startedNoSandbox = _cwNoSandbox;

            if (_cwWeb is null)
            {
                var web = new WebView2
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    DefaultBackgroundColor = Microsoft.UI.Colors.White
                };
                CoursewareStage.Children.Add(web);
                _cwWeb = web;

                if (!await InitCoursewareWebAsync(web))
                {
                    // 内核压根没起来：先走「关沙箱重建」那条实测有效的路，别一上来就弹框。
                    // 重建这条路自己会再完整跑一遍打开流程，成功后用户根本看不出刚才出过错。
                    if (!_cwNoSandbox && !_cwRestarting)
                    {
                        InkProbe.Log("CW init failed -> no-sandbox rebuild");
                        _cwRestarting = true;
                        _cwNoSandbox = true;
                        _ = RestartCoursewareWebAsync();
                        return;
                    }

                    SetCoursewareLoading(false);
                    if (!_cwProbeMode)
                    {
                        await ShowMessageAsync("浏览器内核没起来",
                            "WebView2 初始化失败。关掉软件重开一次通常就好了；还不行就重装一次 WebView2 Runtime。");
                    }
                    CloseCoursewarePlayer();
                    return;
                }
            }

            var core = _cwWeb?.CoreWebView2;
            if (core is null) return;

            // 把课件所在目录映射成一个「网站」：同目录的 js / 图片 / 字体 / 音频
            // 都能按相对路径加载，而 file:// 会把字体和不少脚本挡掉。
            core.SetVirtualHostNameToFolderMapping(
                CwWebHost, folder, CoreWebView2HostResourceAccessKind.Allow);

            var fileName = Path.GetFileName(item.Path);
            _cwUrl = $"https://{CwWebHost}/{Uri.EscapeDataString(fileName)}";

            SetCoursewareLoading(true);
            CoursewareStatus.Text = "正在打开…";
            InkProbe.Log("CW nav " + _cwUrl);

            var ok = await NavigateCoursewareAsync(_cwUrl);

            // 渲染进程崩了、已经切到「关沙箱重建」那条路上了：这边就别再重试、
            // 更别再弹「课件没打开」——重建完会自己再走一遍完整的打开流程。
            if (_cwNoSandbox != startedNoSandbox)
            {
                InkProbe.Log("CW open superseded by no-sandbox retry");
                return;
            }

            // WebView2 刚拉起来时第一下导航常报 ConnectionAborted（上一个渲染子进程
            // 还没退干净）。等一拍重来一次，比直接弹「打不开」强得多。
            if (!ok)
            {
                await Task.Delay(500);
                ok = await NavigateCoursewareAsync(_cwUrl);
            }

            // 还不行就退回 file://。虚拟主机映射在个别机器 / WebView2 版本上会被拒
            // （表现就是 ConnectionAborted），而 file:// 对「单文件课件 + 同目录资源」
            // 一样能用，只是字体加载受同源策略约束。宁可少几种字体，也不能打不开。
            if (!ok)
            {
                var fileUrl = new Uri(item.Path).AbsoluteUri;
                InkProbe.Log("CW nav fallback file:// " + fileUrl);
                ok = await NavigateCoursewareAsync(fileUrl);
                if (ok) _cwUrl = fileUrl;
            }

            if (!ok)
            {
                SetCoursewareLoading(false);
                CoursewareStatus.Text = "打开失败";
                InkProbe.Log("CW open failed after retries");

                if (!_cwProbeMode)
                {
                    await ShowMessageAsync("课件没打开",
                        $"文件：{item.Path}\n\n浏览器内核没能加载这个页面。\n" +
                        "常见原因：文件被移走 / 课件里有个跳转地址写错了。改好以后点播放条上的「刷新」重试。");
                }
            }
        }
        catch (Exception ex)
        {
            SetCoursewareLoading(false);
            InkProbe.Log("CW open fail " + ex.GetType().Name + " " + ex.Message);
            await ShowMessageAsync("打不开课件", ex.Message);
        }
    }

    /// <summary>
    /// 课件播放器自己的 WebView2 用户数据目录。
    /// 和 AI 面板分开：两边的配置（缩放、缓存）互不影响，出问题也好单独清掉重建。
    /// <para>关掉沙箱那次要用<b>另一个</b>目录：同一个用户数据目录在同一个进程里
    /// 只能对应一套启动参数，复用旧目录会直接抛「已被另一套 environment 初始化」，
    /// 兜底就白兜了。</para>
    /// </summary>
    private string CoursewareWebDataDir()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FocusNote", _cwNoSandbox ? "WebView2-cw-ns" : "WebView2-cw");

        Directory.CreateDirectory(dir);
        return dir;
    }

    private async Task<bool> InitCoursewareWebAsync(WebView2 web)
    {
        try
        {
            // 用户数据目录必须显式指定（Inno 装在 Program Files 下没有写权限，
            // 默认会落在 exe 旁边导致初始化直接失败）
            var dataDir = CoursewareWebDataDir();
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", dataDir);

            InkProbe.Log("CW init: ensure start");
            // 启动参数走 WebView2 官方的环境变量：这个 WindowsAppSDK 的投影里
            // CoreWebView2Environment.CreateAsync 没有接 options 的重载，
            // 而 WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS 在「建内核之前」设好一样生效。
            if (_cwNoSandbox)
            {
                Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--no-sandbox");
                InkProbe.Log("CW init: additional args --no-sandbox");
            }
            // 强杀过进程 / 上一次的内核还没退干净时，Ensure 会「正常返回但拿不到 Core」。
            // 这种一次就判死太粗暴，等一拍再 ensure 一两次，绝大多数能自己活过来。
            CoreWebView2? core = null;
            for (var attempt = 0; attempt < 3 && core is null; attempt++)
            {
                try
                {
                    await web.EnsureCoreWebView2Async();
                    core = web.CoreWebView2;
                }
                catch (Exception ex)
                {
                    InkProbe.Log($"CW init: ensure throw {attempt} {ex.GetType().Name} {ex.Message}");
                }

                if (core is null)
                {
                    InkProbe.Log($"CW init: core null {attempt}");
                    await Task.Delay(400);
                }
            }

            if (core is null) return false;

            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            // 浏览器自己的 F11 / Ctrl+F 全部让路：F11 归我们用（全屏播放），
            // 其它组合键留给课件自己的快捷键
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            // Ctrl+滚轮 / +- 键缩放关掉（免得误触），但双指捏合放开通——老师上课
            // 常用两根手指放大课件某个区域。pinch 缩放属于浏览器视觉视口缩放，
            // 笔迹层和网页一起缩放，天然对齐，不需要 C# 参与。
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsPinchZoomEnabled = true;
            core.Settings.IsSwipeNavigationEnabled = false;

            core.WebMessageReceived += OnCoursewareWebMessage;
            core.NavigationCompleted += OnCoursewareNavigationCompleted;

            // 外部窗口（window.open / target=_blank）一律不开：
            // 教室里弹出的独立窗口会跑到播放器后面，看起来像「点了没反应」
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.ProcessFailed += OnCoursewareProcessFailed;

            // 注意：这里**不用** AddScriptToExecuteOnDocumentCreatedAsync。
            // 在这个 WindowsAppSDK / WebView2 组合上，它一旦在「还没有任何文档」时
            // 注册就会永远不返回（实测停在那一行，日志再没有下一行）。
            // 改成每次 NavigationCompleted 之后用 ExecuteScriptAsync 注入，效果一样，
            // 只是要等文档就绪 —— 这一小段间隙用户还没开始写，感知不到。
            InkProbe.Log($"CW web ready runtime={WebViewRuntimeVersion()}");
            return true;
        }
        catch (Exception ex)
        {
            InkProbe.Log("CW web init fail " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    private void OnCoursewareNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (CoursewarePlayer.Visibility != Visibility.Visible) return;

            SetCoursewareLoading(false);

            if (!e.IsSuccess)
            {
                // 失败重试与提示由 EnsureCoursewareWebAsync 统一处理；这里只标个状态，
                // 免得同一次失败既弹框又重试。
                CoursewareStatus.Text = "打开失败";
                InkProbe.Log($"CW nav fail {e.WebErrorStatus}");
                return;
            }

            CoursewareStatus.Text = "";

            _cwLoadedOnce = true;

            // 新文档 = 全新的笔迹层：先注入笔迹层，再把当前笔 / 颜色 / 模式 / 全屏状态按上去
            await InjectCoursewareInkAsync();
            await ApplyCoursewarePenStateAsync();
        });
    }

    /// <summary>
    /// 渲染进程崩了。页面还没成功显示过就崩 = 这台机器上沙箱起不来，
    /// 换一个关掉沙箱的内核重来一次；已经显示过页面再崩，只记日志不折腾。
    /// </summary>
    private void OnCoursewareProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
    {
        InkProbe.Log($"CW process fail kind={e.ProcessFailedKind} reason={e.Reason} " +
                     $"noSandbox={_cwNoSandbox} loaded={_cwLoadedOnce}");

        if (_cwNoSandbox || _cwRestarting || _cwLoadedOnce || _cwItem is null) return;

        // 内核在选择「崩溃 → 重建」这段路上会抖几下，重复进来会同时建出好几个 WebView
        _cwRestarting = true;
        _cwNoSandbox = true;
        _ = RestartCoursewareWebAsync();
    }

    /// <summary>把起不来的内核拆掉，用关掉沙箱的参数重建一遍。</summary>
    private async Task RestartCoursewareWebAsync()
    {
        try
        {
            await Task.Delay(900);

            try { _cwWeb?.Close(); } catch { /* 已经不在了 */ }
            if (_cwWeb is not null)
            {
                try { CoursewareStage.Children.Remove(_cwWeb); } catch { }
                _cwWeb = null;
            }

            if (_cwItem is null || CoursewarePlayer.Visibility != Visibility.Visible) return;

            SetCoursewareLoading(true);
            CoursewareStatus.Text = "正在重新打开…";
            InkProbe.Log("CW restart no-sandbox");
            await EnsureCoursewareWebAsync();
        }
        catch (Exception ex)
        {
            InkProbe.Log("CW restart fail " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            _cwRestarting = false;
        }
    }

    /// <summary>
    /// 导航到一个地址并等它结束。返回是否成功；20 秒不回来按失败算，
    /// 免得某次异常状态把播放器永远卡在「正在打开…」。
    /// </summary>
    private async Task<bool> NavigateCoursewareAsync(string url)
    {
        var web = _cwWeb;
        if (web?.CoreWebView2 is null) return false;

        var done = new TaskCompletionSource<bool>();

        void OnDone(CoreWebView2 s, CoreWebView2NavigationCompletedEventArgs e) =>
            done.TrySetResult(e.IsSuccess);

        var core = web.CoreWebView2;
        core.NavigationCompleted += OnDone;

        try
        {
            core.Navigate(url);
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception ex)
        {
            InkProbe.Log("CW nav wait fail " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
        finally
        {
            core.NavigationCompleted -= OnDone;
        }
    }

    /// <summary>
    /// 关掉播放器，回到课件库。
    /// </summary>
    private void CloseCoursewarePlayer()
    {
        if (CoursewarePlayer.Visibility != Visibility.Visible) return;

        if (_cwFull)
        {
            // 先恢复窗口，否则关掉播放器后整个程序还停在无边框全屏里
            SetCoursewareFullscreen(false);
        }

        CoursewarePlayer.Visibility = Visibility.Collapsed;
        CoursewareTitle.Text = "";
        CoursewareStatus.Text = "";
        _cwItem = null;
        _cwUrl = "";
        _cwLoadedOnce = false;
        SetCoursewareLoading(false);

        // WebView2 必须从树上摘掉并关掉：留着会继续占一个渲染进程，
        // 更糟的是有些机器上它会「透」到别的视图上面。
        var web = _cwWeb;
        _cwWeb = null;
        if (web is not null)
        {
            try { CoursewareStage.Children.Remove(web); } catch { /* 已经不在树上也无妨 */ }
            try { web.Close(); } catch { /* 关闭失败交给进程退出回收 */ }
        }

        SetDragArea(HomeTopBar);
        ApplyTitleBarInsets();
        RefreshCoursewareUi();
    }

    private void SetCoursewareLoading(bool busy)
    {
        if (CoursewareLoadingRing is null) return;

        CoursewareLoadingRing.IsActive = busy;
        CoursewareLoadingRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== 播放器：工具栏 ====================

    private void CoursewareBack_Click(object sender, RoutedEventArgs e) => CloseCoursewarePlayer();

    private async void CoursewareTool_Checked(object sender, RoutedEventArgs e)
    {
        // XAML 里 CwToolHand 的 IsChecked="True" 会在解析到它自己那一刻就触发 Checked，
        // 此时工具按钮可能还没全部建好 —— 必须挡住，否则构造函数里就 NRE。
        if (_cwSyncing || CwToolPen is null || CwToolEraser is null) return;

        _cwEraser = CwToolEraser.IsChecked == true;
        _cwPen = CwToolEraser.IsChecked == true || CwToolPen.IsChecked == true;
        await ApplyCoursewarePenStateAsync();
        FocusCoursewareWeb();
    }

    private async void CoursewareColor_Checked(object sender, RoutedEventArgs e)
    {
        if (_cwSyncing) return;
        if (sender is FrameworkElement { Tag: string hex } && hex.StartsWith('#')) _cwColor = hex;
        await ApplyCoursewarePenStateAsync();
        FocusCoursewareWeb();
    }

    private async void CoursewareWidth_Checked(object sender, RoutedEventArgs e)
    {
        if (_cwSyncing) return;
        if (sender is FrameworkElement { Tag: string text } &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var width))
        {
            _cwWidth = width;
            // 同一个圆点：笔模式下调笔宽，橡皮模式下调橡皮直径
            _cwEraserWidth = width <= 2.5 ? 20 : width <= 5 ? 32 : 56;
        }
        await ApplyCoursewarePenStateAsync();
        FocusCoursewareWeb();
    }

    private async void CoursewareUndo_Click(object sender, RoutedEventArgs e)
    {
        try { if (_cwWeb?.CoreWebView2 is not null) await _cwWeb.ExecuteScriptAsync("window.__fnInk && __fnInk.undo()"); }
        catch { /* 网页正在跳转时执行脚本会抛，忽略 */ }
        FocusCoursewareWeb();
    }

    private async void CoursewareClear_Click(object sender, RoutedEventArgs e)
    {
        try { if (_cwWeb?.CoreWebView2 is not null) await _cwWeb.ExecuteScriptAsync("window.__fnInk && __fnInk.clear()"); }
        catch { }
        FocusCoursewareWeb();
    }

    private async void CoursewareReload_Click(object sender, RoutedEventArgs e)
    {
        if (_cwWeb?.CoreWebView2 is null || _cwUrl.Length == 0) return;

        SetCoursewareLoading(true);
        CoursewareStatus.Text = "正在重新加载…";

        var ok = await NavigateCoursewareAsync(_cwUrl);
        FocusCoursewareWeb();
        if (ok) return;

        SetCoursewareLoading(false);
        CoursewareStatus.Text = "打开失败";
    }

    private void CoursewareFull_Click(object sender, RoutedEventArgs e)
    {
        SetCoursewareFullscreen(!_cwFull);
        FocusCoursewareWeb();
    }

    private void CoursewarePlayer_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        // 焦点一般都在网页里（那边由注入脚本处理），这里兜住焦点还在 XAML 上的情况
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            if (_cwFull) SetCoursewareFullscreen(false);
            else CloseCoursewarePlayer();
        }
        else if (e.Key == Windows.System.VirtualKey.F11 || e.Key == Windows.System.VirtualKey.F5)
        {
            // 翻页笔第一颗键通常是 F5（模拟 PPT 开始放映）
            e.Handled = true;
            SetCoursewareFullscreen(!_cwFull);
        }
        else if (e.Key == Windows.System.VirtualKey.PageDown ||
                 e.Key == Windows.System.VirtualKey.Down ||
                 e.Key == Windows.System.VirtualKey.PageUp ||
                 e.Key == Windows.System.VirtualKey.Up)
        {
            // 翻页笔的上下翻页：焦点不在网页上时（刚点过播放条按钮）替它转一手
            e.Handled = true;
            var dir = (e.Key == Windows.System.VirtualKey.PageDown ||
                       e.Key == Windows.System.VirtualKey.Down) ? 1 : -1;
            _ = PageCoursewareAsync(dir);
        }
    }

    /// <summary>让课件翻一页。方向 1 = 下一页，-1 = 上一页。</summary>
    private async Task PageCoursewareAsync(int dir)
    {
        try
        {
            if (_cwWeb?.CoreWebView2 is null) return;
            await _cwWeb.ExecuteScriptAsync($"window.__fnInk && __fnInk.page({(dir > 0 ? 1 : -1)})");
        }
        catch { /* 课件还没装好笔迹层时翻页失败不影响播放 */ }
    }

    /// <summary>
    /// 把焦点还给网页。
    /// 翻页笔的键只会送到「当前有焦点的那个控件」，用户点一下播放条上的笔 / 颜色，
    /// 焦点就留在按钮上了，接着按翻页笔会一点反应都没有 —— 所以每个工具按钮点完都还回去。
    /// </summary>
    private void FocusCoursewareWeb()
    {
        try { _cwWeb?.Focus(FocusState.Programmatic); } catch { /* 拿不到焦点不影响播放 */ }
    }

    private void SyncCoursewareToolUi()
    {
        _cwSyncing = true;
        try
        {
            if (_cwPen && _cwEraser) CwToolEraser.IsChecked = true;
            else if (_cwPen) CwToolPen.IsChecked = true;
            else CwToolHand.IsChecked = true;

            SyncCoursewareWidthUi();
        }
        finally
        {
            _cwSyncing = false;
        }
    }

    /// <summary>播放条上的三档圆点显示当前橡皮大小（全屏里点过大小按钮也要对得上）。</summary>
    private void SyncCoursewareWidthUi()
    {
        if (CwWidthThin is null || CwWidthMid is null || CwWidthThick is null) return;

        _cwSyncing = true;
        try
        {
            var dots = new[] { CwWidthThin, CwWidthMid, CwWidthThick };
            var idx = _cwEraserWidth <= 26 ? 0 : _cwEraserWidth <= 44 ? 1 : 2;
            for (var i = 0; i < dots.Length; i++) dots[i].IsChecked = i == idx;
        }
        finally { _cwSyncing = false; }
    }

    // ==================== 播放器：全屏 ====================

    /// <summary>
    /// 进 / 出全屏播放。
    ///
    /// <para>进全屏时把播放条那一行的高度真的设成 0、控件也 Collapsed —— 只改可见性
    /// 不改行高的话，54px 的空白会一直留在屏幕顶上，就是「工具栏删了但占位还在」。
    /// 窗口切到 FullScreen presenter 后标题栏和任务栏一起让位，屏幕上只剩课件。</para>
    /// </summary>
    private void SetCoursewareFullscreen(bool on)
    {
        if (_cwFull == on) return;
        _cwFull = on;
        InkProbe.Log($"CW full {on}");

        if (on)
        {
            CoursewareBar.Visibility = Visibility.Collapsed;
            CoursewareBarRow.Height = new GridLength(0);

            try { AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen); }
            catch (Exception ex) { InkProbe.Log("CW fullscreen fail " + ex.Message); }
        }
        else
        {
            try { AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped); }
            catch (Exception ex) { InkProbe.Log("CW restore fail " + ex.Message); }

            // 软件本来就是最大化启动的，退出全屏也回到最大化，而不是缩成一个小窗
            if (AppWindow.Presenter is OverlappedPresenter p)
            {
                try { p.Maximize(); } catch { /* 老系统没有这个能力就保持原样 */ }
            }

            CoursewareBar.Visibility = Visibility.Visible;
            CoursewareBarRow.Height = new GridLength(54);
            SetDragArea(CoursewareDragArea);
        }

        // 网页里的浮动工具条只在全屏时出现；笔迹层要按新尺寸重排
        _ = ApplyCoursewarePenStateAsync();
    }

    // ==================== 播放器：和网页通信 ====================

    /// <summary>
    /// 把笔迹层注进当前文档。脚本自己是幂等的（已装过就只做一次 sync），
    /// 所以每次导航完都无脑注一遍最省心。
    /// </summary>
    private async Task InjectCoursewareInkAsync()
    {
        var web = _cwWeb;
        if (web?.CoreWebView2 is null) return;

        try
        {
            await web.ExecuteScriptAsync(CoursewareInk.Script);
            InkProbe.Log("CW ink inject ok");
        }
        catch (Exception ex)
        {
            InkProbe.Log("CW ink inject fail " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private async Task ApplyCoursewarePenStateAsync()
    {        var web = _cwWeb;
        if (web?.CoreWebView2 is null) return;

        var js = string.Format(
            CultureInfo.InvariantCulture,
            "try{{var k=window.__fnInk;if(k){{k.color({0});k.width({1});k.eraserWidth({2});k.eraser({3});k.pen({4});k.full({5});k.sync();}}}}catch(e){{}}",
            JsonSerializer.Serialize(_cwColor),
            _cwWidth.ToString("0.##", CultureInfo.InvariantCulture),
            _cwEraserWidth.ToString("0.##", CultureInfo.InvariantCulture),
            _cwEraser ? "true" : "false",
            _cwPen ? "true" : "false",
            _cwFull ? "true" : "false");

        try { await web.ExecuteScriptAsync(js); }
        catch { /* 导航中 / 已关闭：下一轮 NavigationCompleted 会补 */ }
    }

    private void OnCoursewareWebMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string raw;
        try { raw = e.TryGetWebMessageAsString(); }
        catch { return; }

        if (string.IsNullOrEmpty(raw)) return;

        DispatcherQueue.TryEnqueue(() => HandleCoursewareMessage(raw));
    }

    private void HandleCoursewareMessage(string raw)
    {        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("t", out var type)) return;

            switch (type.GetString())
            {
                case "exit":
                    if (_cwFull) SetCoursewareFullscreen(false);
                    break;

                case "full":
                    SetCoursewareFullscreen(!_cwFull);
                    break;

                case "state":
                    // 全屏里的浮动工具条改了笔 / 橡皮，退出全屏后播放条要跟着对上
                    if (root.TryGetProperty("pen", out var pen) &&
                        root.TryGetProperty("eraser", out var eraser))
                    {
                        _cwPen = pen.GetBoolean();
                        _cwEraser = eraser.GetBoolean();
                        SyncCoursewareToolUi();
                    }

                    // 全屏浮动条上的「橡皮大小」按钮改了直径，回到播放条后圆点要跟着对上
                    if (root.TryGetProperty("eraserWidth", out var ew) &&
                        ew.TryGetDouble(out var eraserWidth) && eraserWidth > 0)
                    {
                        _cwEraserWidth = eraserWidth;
                        SyncCoursewareWidthUi();
                    }

                    if (root.TryGetProperty("canUndo", out var canUndo) && CwUndoButton is not null)
                        CwUndoButton.IsEnabled = canUndo.GetBoolean();
                    break;
            }
        }
        catch
        {
            // 网页发来的消息格式不对就当没收到，绝不能让它把播放器带崩
        }
    }

    // ==================== 自检 / 截图 ====================

    /// <summary>
    /// 自检（<c>--cw-probe=路径</c>）：加进课件库 → 打开课件库 → 播放 → 在网页里画几笔。
    /// 跑完窗口留着不动，外面截图看效果。建议同时设 FOCUSNOTE_LIBRARY 指向临时库，
    /// 免得往用户的真库里塞测试课件。
    /// </summary>
    public async Task CoursewareProbeForTestAsync(string htmlPath)
    {
        await WhenWindowReadyAsync();

        _cwProbeMode = true;

        var item = CoursewareStore.Add(htmlPath);
        ShowCoursewareBoard();
        InkProbe.Log($"CW-PROBE board items={CoursewareStore.All.Count} path={htmlPath}");

        await Task.Delay(700);
        await PlayCoursewareAsync(item);
        await Task.Delay(1200);

        // 诊断：地址与是否注入成功（不出现在正式流程里，只给自检看）
        try
        {
            var href = await _cwWeb!.ExecuteScriptAsync("location.href");
            InkProbe.Log("CW-PROBE href=" + href);
        }
        catch (Exception ex)
        {
            InkProbe.Log("CW-PROBE diag fail " + ex.Message);
        }

        await Task.Delay(200);

        // 用合成的 PointerEvent 走一遍真实的落笔 / 移动 / 抬笔，
        // 验证的是注入脚本本身，而不是「能不能调到一个假接口」
        const string draw = """
        (function(){
          var c = document.getElementById('__fn_ink');
          if (!c) return 'no-canvas';
          // 课件默认进来是「不书写」（手模式），自检要画就得先开书写
          if (window.__fnInk) window.__fnInk.pen(true);
          var W = window.innerWidth, H = window.innerHeight;
          function ev(t, x, y) {
            return new PointerEvent(t, { bubbles: true, cancelable: true,
              clientX: Math.round(x * W), clientY: Math.round(y * H),
              pointerId: 7, pointerType: 'pen', pressure: 0.72, isPrimary: true });
          }
          function stroke(pts) {
            c.dispatchEvent(ev('pointerdown', pts[0][0], pts[0][1]));
            for (var i = 1; i < pts.length; i++) c.dispatchEvent(ev('pointermove', pts[i][0], pts[i][1]));
            c.dispatchEvent(ev('pointerup', pts[pts.length - 1][0], pts[pts.length - 1][1]));
          }
          var wave = [];
          for (var i = 0; i <= 40; i++) wave.push([0.10 + i * 0.019, 0.66 + Math.sin(i / 4) * 0.07]);
          stroke(wave);
          stroke([[0.26,0.26],[0.38,0.20],[0.46,0.30],[0.34,0.40],[0.26,0.26]]);
          return 'ok';
        })()
        """;

        try
        {
            var res = await _cwWeb!.ExecuteScriptAsync(draw);
            InkProbe.Log("CW-PROBE draw " + res);
        }
        catch (Exception ex)
        {
            InkProbe.Log("CW-PROBE draw fail " + ex.Message);
        }

        await Task.Delay(400);
        InkProbe.Log($"CW-PROBE ready title={_cwItem?.Title} full={_cwFull} " +
                     $"web={(_cwWeb?.CoreWebView2 is not null)}");
    }
}
