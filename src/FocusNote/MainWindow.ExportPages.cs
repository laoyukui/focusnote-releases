using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace FocusNote;

/// <summary>
/// 导出选中页（0.9.89）。
///
/// <para>
/// 两条选页通道共用同一份选中集合：
/// ① 页码输入框（<see cref="PageRange"/> 解析，支持 1, 3-7, 12-）；
/// ② 缩略图网格（点一下勾选/取消，PDF 页显示实际缩略图）。
/// 两边实时互相同步，避免"我明明勾了 5 页，导出却只有 2 页"。
/// </para>
///
/// <para>
/// 缩略图只渲染容器划到的页（GridView 虚拟化 + 固定高度），
/// 并且复用整个程序唯一的那把 PDFium 信号量 <c>_thumbGate</c>——
/// PDFium 不能并行，几路一起压上去会原生崩溃。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    private sealed record ExportChoice(List<int> Pages, bool SkipUnmarked);

    private static readonly SolidColorBrush ExportTileNormal = new(Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ExportTileSelected = new(Color.FromArgb(255, 0xEE, 0xEC, 0xFD));
    private static readonly SolidColorBrush ExportBorderNormal = new(Color.FromArgb(255, 0xE0, 0xDE, 0xD8));
    private static readonly SolidColorBrush ExportBorderSelected = new(Color.FromArgb(255, 0x62, 0x56, 0xE8));
    private static readonly SolidColorBrush ExportBadge = new(Color.FromArgb(255, 0x62, 0x56, 0xE8));

    /// <summary>弹窗里的一格。选中态直接换算成画刷/可见性，模板里不需要转换器。</summary>
    private sealed class ExportPageItem : INotifyPropertyChanged
    {
        private bool _selected;
        private SoftwareBitmapSource? _source;

        public required int PageIndex { get; init; }

        public string PageNumber => $"{PageIndex + 1}";

        public bool IsSelected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                Raise(nameof(IsSelected));
                Raise(nameof(TileBrush));
                Raise(nameof(BorderBrush));
                Raise(nameof(CheckVisibility));
            }
        }

        public SoftwareBitmapSource? Source
        {
            get => _source;
            set
            {
                if (ReferenceEquals(_source, value)) return;
                _source = value;
                Raise(nameof(Source));
            }
        }

        public Brush TileBrush => _selected ? ExportTileSelected : ExportTileNormal;
        public Brush BorderBrush => _selected ? ExportBorderSelected : ExportBorderNormal;
        public Visibility CheckVisibility => _selected ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Raise(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public override string ToString() => PageNumber;
    }

    /// <summary>
    /// 弹出选页框。返回 null = 用户取消；否则是要导出的 0 起页号（升序）。
    /// </summary>
    private async Task<ExportChoice?> ShowExportRangeDialogAsync(
        EditorSession session, Action<FrameworkElement>? opened = null)
    {
        var total = session.Pages.Count;
        if (total <= 0) return null;

        var isPdf = session.Doc is not null;
        var selected = new HashSet<int>(Enumerable.Range(0, total));
        var syncing = false;

        var errorBrush = new SolidColorBrush(ThemeService.IsDark
            ? Color.FromArgb(255, 0xFF, 0x99, 0x99)
            : Color.FromArgb(255, 0xC4, 0x2B, 0x1C));
        var warnBrush = new SolidColorBrush(ThemeService.IsDark
            ? Color.FromArgb(255, 0xFF, 0xD4, 0x8A)
            : Color.FromArgb(255, 0x9D, 0x5D, 0x00));
        var mutedBrush = new SolidColorBrush(ThemeService.IsDark
            ? Color.FromArgb(255, 0xC9, 0xC9, 0xD4)
            : Color.FromArgb(255, 0x6B, 0x6B, 0x76));

        var items = new List<ExportPageItem>(total);
        for (var i = 0; i < total; i++)
            items.Add(new ExportPageItem { PageIndex = i, IsSelected = true });

        var rangeBox = new TextBox
        {
            Text = PageRange.Format(Enumerable.Range(0, total)),
            PlaceholderText = "全部页；例：1, 3, 5-8, 12-",
            FontSize = 14,
            Height = 42,
            CornerRadius = new CornerRadius(10)
        };

        var status = new TextBlock
        {
            Text = $"已选 {total} 页",
            FontSize = 12,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };

        var grid = new GridView
        {
            Height = 248,
            Padding = new Thickness(0, 4, 0, 4),
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true,
            ItemsSource = items,
            ItemTemplate = (DataTemplate)XamlReader.Load(ExportTileTemplate),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        void Paint()
        {
            foreach (var item in items) item.IsSelected = selected.Contains(item.PageIndex);
        }

        void Say(string text, Brush brush)
        {
            status.Text = text;
            status.Foreground = brush;
        }

        void SyncText()
        {
            syncing = true;
            rangeBox.Text = PageRange.Format(selected);
            syncing = false;
        }

        void Pick(IEnumerable<int> pages)
        {
            // 必须先快照：反选传进来的是 Where(i => !selected.Contains(i))，
            // 直接 Clear 后再枚举，条件会对所有页成立，反选变成全选。
            var snapshot = pages.ToList();

            selected.Clear();
            foreach (var page in snapshot) selected.Add(page);
            Paint();
            SyncText();
            Say(selected.Count == 0 ? "未选择页面" : $"已选 {selected.Count} 页", mutedBrush);
        }

        // 输入框 → 勾选状态。解析失败时保留上一次的选中集合，
        // 用户一边打「1, 3-」一边被清空会很恼火。
        rangeBox.TextChanged += (_, _) =>
        {
            if (syncing) return;

            if (string.IsNullOrWhiteSpace(rangeBox.Text))
            {
                selected.Clear();
                Paint();
                Say("未选择页面", mutedBrush);
                return;
            }

            if (!PageRange.TryParse(rangeBox.Text, total, out var parsed, out var message))
            {
                Say(message, errorBrush);
                return;
            }

            selected.Clear();
            foreach (var page in parsed) selected.Add(page);
            Paint();

            Say(message.Length > 0 ? message : $"已选 {selected.Count} 页",
                message.Length > 0 ? warnBrush : mutedBrush);
        };

        // 点缩略图 → 切换勾选，并把结果写回输入框
        grid.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is not ExportPageItem item) return;

            if (!selected.Remove(item.PageIndex)) selected.Add(item.PageIndex);
            item.IsSelected = selected.Contains(item.PageIndex);

            SyncText();
            Say(selected.Count == 0 ? "未选择页面" : $"已选 {selected.Count} 页", mutedBrush);
        };

        // 虚拟化滚到哪页才渲哪页：PDF 页拿真实缩略图，手写笔记把单页导成临时 PDF 再栅格化。
        var pending = new HashSet<int>();
        grid.ContainerContentChanging += async (_, args) =>
        {
            if (args.Item is not ExportPageItem item || item.Source is not null) return;
            if (!pending.Add(item.PageIndex)) return;

            try
            {
                SoftwareBitmap? bitmap;
                if (session.Doc is { } doc)
                {
                    // PDF 页：底图 + 批注，和侧栏缩略图共用那把 PDFium 信号量
                    await _thumbGate.WaitAsync();
                    try
                    {
                        if (item.Source is not null) return;
                        var ink = await CollectPageInkAsync(item.PageIndex);
                        bitmap = await Task.Run(() =>
                            doc.RenderPage(item.PageIndex, ThumbRenderWidth / 2, ink));
                    }
                    finally
                    {
                        _thumbGate.Release();
                    }
                }
                else
                {
                    // 手写笔记：没有原 PDF 可叠，走「单页 → 临时 PDF → 栅格化」。
                    // 这条路径和首页封面 / 真导出同源，纸纹、笔锋、文字、图片都在。
                    // PDFium 只在栅格化那一下要串行化，导 PDF 是 PDFsharp，不占锁。
                    bitmap = await RenderNotePageThumbAsync(session, item.PageIndex,
                        ThumbRenderWidth / 2);
                }

                if (bitmap is null) return;
                var source = new SoftwareBitmapSource();
                try { await source.SetBitmapAsync(bitmap); }
                finally { bitmap.Dispose(); }
                item.Source = source;
            }
            catch (Exception ex)
            {
                InkProbe.Log($"EXPORT-THUMB fail p{item.PageIndex + 1}: {ex.Message}");
            }
            finally
            {
                pending.Remove(item.PageIndex);
            }
        };

        var quick = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0)
        };

        Button Quick(string text, Action action)
        {
            var button = new Button
            {
                Content = text,
                FontSize = 12,
                Padding = new Thickness(10, 5, 10, 5)
            };
            button.Click += (_, _) => action();
            return button;
        }

        quick.Children.Add(Quick("全选", () => Pick(Enumerable.Range(0, total))));
        quick.Children.Add(Quick("清空", () => Pick(Array.Empty<int>())));
        quick.Children.Add(Quick("反选", () => Pick(
            Enumerable.Range(0, total).Where(i => !selected.Contains(i)))));

        var skip = new CheckBox
        {
            Content = isPdf ? "跳过没有批注的页" : "跳过空白页",
            IsChecked = false,
            FontSize = 12,
            Margin = new Thickness(0, 10, 0, 0)
        };

        // 步骤条：1 选择页面 · 2 导出设置 · 3 完成
        var steps = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, Margin = new Thickness(0, 0, 0, 2) };
        void AddStep(string label, bool done, bool active, bool last)
        {
            var circle = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = active ? Res("Accent") : done ? Res("OkSoftBg") : Res("HoverBg"),
                BorderBrush = active || done ? Res("Accent") : Res("Divider"),
                BorderThickness = new Thickness(active ? 0 : 1),
                Child = done
                    ? new FontIcon
                    {
                        Glyph = "\uF28E", FontFamily = IconFace, FontSize = 10,
                        Foreground = Res("OkSoftText"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : new TextBlock
                    {
                        Text = label[..1],
                        FontSize = 10.5,
                        Foreground = active ? new SolidColorBrush(Microsoft.UI.Colors.White) : Res("TextTertiary"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
            };
            var text = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = active ? Res("AccentDeep") : done ? Res("TextSecondary") : Res("TextTertiary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            item.Children.Add(circle);
            item.Children.Add(text);
            steps.Children.Add(item);
            if (!last)
            {
                steps.Children.Add(new Border
                {
                    Width = 28,
                    Height = 1,
                    Background = Res("Divider"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 8, 0)
                });
            }
        }
        AddStep("选择页面", false, true, false);
        AddStep("导出设置", false, false, false);
        AddStep("完成", false, false, true);

        var stack = new StackPanel { Width = 476, Spacing = 8 };
        stack.Children.Add(steps);
        stack.Children.Add(new TextBlock
        {
            Text = $"{session.Entry.Title} · 共 {total} 页",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        });
        stack.Children.Add(new TextBlock
        {
            Text = "选择要导出的页面",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextSecondary"),
            Margin = new Thickness(0, 4, 0, 0)
        });
        stack.Children.Add(rangeBox);
        stack.Children.Add(quick);
        stack.Children.Add(status);
        stack.Children.Add(new Border
        {
            Padding = new Thickness(11, 9, 11, 9),
            CornerRadius = new CornerRadius(11),
            Background = Res("AccentFaint"),
            Child = new TextBlock
            {
                Text = "点缩略图也能勾选；导出顺序始终按页码升序。",
                FontSize = 11.5,
                Foreground = Res("TextSecondary"),
                TextWrapping = TextWrapping.Wrap
            }
        });
        stack.Children.Add(grid);
        stack.Children.Add(skip);

        ExportChoice? choice = null;

        var dialog = new FocusDialog
        {
            Title = "导出选中页",
            Subtitle = $"第 1 步，共 3 步 · 已选 {total} 页",
            Content = stack,
            PrimaryButtonText = "下一步",
            PrimaryButtonIcon = "\uF2B1",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dialog);

        // 自检要截弹窗本体：Popup 的内容不在主窗口的 RenderTargetBitmap 里，
        // 只能把 Host（遮罩 + 卡片）交给探针自己渲。
        if (opened is not null)
        {
            dialog.Opened += (_, _) =>
            {
                if (dialog.Host is { } host) opened(host);
            };
        }

        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!PageRange.TryParse(rangeBox.Text, total, out var parsed, out var message))
            {
                args.Cancel = true;
                Say(message, errorBrush);
                rangeBox.Focus(FocusState.Programmatic);
                return;
            }

            if (parsed.Count == 0)
            {
                args.Cancel = true;
                Say("请至少选择一页。", errorBrush);
                return;
            }

            choice = new ExportChoice(parsed, skip.IsChecked == true);
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return choice;
    }

    /// <summary>
    /// 手写笔记某一页的缩略图。没有原 PDF 可叠，先把这一页导成单页临时 PDF，
    /// 再交给 PDFium 栅格化——和首页封面（<see cref="NoteThumbRenderer"/>）走同一条路，
    /// 纸型底纹、笔锋、美化后的文字、插入的图片全都复用导出那套代码，
    /// 不会像 RenderTargetBitmap 那样抓不到合成层上的墨迹。
    ///
    /// <para>纸色按屏幕走（matchScreenPaper）：弹窗是给用户认页用的，
    /// 米黄本就该显示米黄；真导出仍按白纸省墨，两条路互不影响。</para>
    /// </summary>
    private async Task<SoftwareBitmap?> RenderNotePageThumbAsync(
        EditorSession session, int index, int pixelWidth)
    {
        if (index < 0 || index >= session.Pages.Count) return null;

        var papers = new List<string>(session.Pages.Count);
        foreach (var p in session.Pages) papers.Add(p.Paper);
        var tint = PaperTint.Clean(session.Entry.Tint);

        // 墨迹层是按视口懒加载的；缩略图可能请求一个从没滚到过的页。
        // 先补装再 CollectInk，否则那一页的笔迹还在存档里没进容器，缩略图又是一张白纸。
        await EnsurePageInkAsync(session, session.Pages[index]);
        var pages = CollectInk([index]);
        if (pages.Count == 0) return null;

        var tempPdf = Path.Combine(
            Path.GetTempPath(), $"fn-export-thumb-{session.Entry.Id}-{index}-{Guid.NewGuid():N}.pdf");
        try
        {
            await Task.Run(() => PdfExporter.ExportNote(
                tempPdf, pages, papers, tint, matchScreenPaper: true));

            // PDFium 不能并行，栅格化那一下也必须过 _thumbGate
            await _thumbGate.WaitAsync();
            try
            {
                using var doc = Services.PdfDocument.Open(tempPdf);
                if (doc.PageCount == 0) return null;
                return doc.RenderPage(0, pixelWidth);
            }
            finally
            {
                _thumbGate.Release();
            }
        }
        finally
        {
            try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
        }
    }

    /// <summary>
    /// 自检：给每页写一条明显的墨迹并存盘，再打开选页弹窗截图。
    /// 专门验「手写笔记的导出缩略图能看见墨迹」——这条路径以前被整个跳过，
    /// 截图里三页全白，正是用户报的现象。
    /// </summary>
    public async Task ExportThumbInkProbeForTestAsync(string outDir)
    {
        if (_active is not { } session)
        {
            InkProbe.Log("EXPORT-THUMB-INK no session");
            return;
        }

        try
        {
            Directory.CreateDirectory(outDir);

            // 每页写一条横线 + 一条竖线，粗到缩略图里也一定看得见
            for (var i = 0; i < session.Pages.Count; i++)
            {
                var page = session.Pages[i];
                await EnsurePageInkAsync(session, page);
                AddProbeStroke(page, 40, 120, page.W - 40, 120);
                AddProbeStroke(page, 80, 60, 80, page.H - 60);
            }

            await SaveActiveAsync();
            InkProbe.Log($"EXPORT-THUMB-INK wrote strokes to {session.Pages.Count} pages");

            FrameworkElement? host = null;
            var task = ShowExportRangeDialogAsync(session, h => host = h);
            await Task.Delay(2200);

            var shot = "none";
            if (host is not null)
            {
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(host);
                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                var path = Path.Combine(outDir, "export-ink.png");
                using (var file = File.Create(path))
                {
                    var encoder = await BitmapEncoder.CreateAsync(
                        BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                        (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
                    await encoder.FlushAsync();
                }
                shot = path;
            }

            FocusDialog.CloseAll();
            await task;
            InkProbe.Log($"EXPORT-THUMB-INK ok shot={shot}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXPORT-THUMB-INK fail " + ex);
        }
    }

    /// <summary>
    /// 自检：按页码范围导出，并回读输出 PDF 的页数。
    ///
    /// <para>
    /// 只验"文件生成了"是不够的：选页导出最容易错在"把源第 5 页导成第 1 页"，
    /// 那种错误页数完全正确、肉眼不比对也发现不了。所以这里同时记录
    /// selected / actual，并把首尾页号打出来供人工核对。
    /// </para>
    /// </summary>
    public async Task ExportPagesProbeForTestAsync(string range, string target)
    {
        if (_active is not { } session)
        {
            InkProbe.Log("EXPORT-PAGES no session");
            return;
        }

        try
        {
            var total = session.Pages.Count;

            if (!PageRange.TryParse(range, total, out var pages, out var message))
            {
                InkProbe.Log($"EXPORT-PAGES fail parse range=\"{range}\" total={total} msg={message}");
                return;
            }

            await ExportToAsync(target, pages);

            var actual = -1;
            try
            {
                using var check = FocusNote.Services.PdfDocument.Open(target);
                actual = check.PageCount;
            }
            catch (Exception ex)
            {
                InkProbe.Log("EXPORT-PAGES read-back fail " + ex.Message);
            }

            var bytes = File.Exists(target) ? new FileInfo(target).Length : -1;
            var verdict = actual == pages.Count ? "ok" : "MISMATCH";

            var head = $"EXPORT-PAGES {verdict} range=\"{range}\" total={total} "
                       + $"selected={pages.Count} actual={actual} "
                       + $"first={pages[0] + 1} last={pages[^1] + 1} bytes={bytes} path={target}";

            InkProbe.Log(head);
            Title = "PROBE " + head;
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXPORT-PAGES fail " + ex);
        }
    }

    /// <summary>
    /// 自检：页码范围解析的边界（不依赖任何笔记，命令行 <c>--pagerange-probe</c>）。
    /// 中文输入法下的全角数字/逗号、开放区间、倒序、越界、去重都在这里钉住。
    /// </summary>
    public void PageRangeProbeForTest()
    {
        var ok = true;

        void Check(string text, int total, bool expectOk, int[] expect)
        {
            var got = PageRange.TryParse(text, total, out var pages, out var message);
            var pass = got == expectOk && (!got || pages.SequenceEqual(expect));

            ok &= pass;
            InkProbe.Log($"PAGERANGE {(pass ? "ok" : "FAIL")} \"{text}\" total={total} "
                         + $"ok={got} n={pages.Count} pages=[{string.Join(",", pages.Select(p => p + 1))}] "
                         + $"msg=\"{message}\"");
        }

        Check("1,3-5", 10, true, [0, 2, 3, 4]);
        Check("8-", 10, true, [7, 8, 9]);
        Check("-3", 10, true, [0, 1, 2]);
        Check("１，３－５", 10, true, [0, 2, 3, 4]);
        Check("7-3", 10, true, [2, 3, 4, 5, 6]);
        Check("2,2,2", 10, true, [1]);
        Check("1,99", 10, true, [0]);
        Check("99", 10, false, []);
        Check("abc", 10, false, []);
        Check("", 10, false, []);
        Check("全部", 4, true, [0, 1, 2, 3]);

        var formatted = PageRange.Format([0, 2, 3, 4, 7, 8, 9]);
        var formatOk = formatted == "1, 3-5, 8-10";
        ok &= formatOk;
        InkProbe.Log($"PAGERANGE {(formatOk ? "ok" : "FAIL")} format -> \"{formatted}\"");

        Title = ok ? "PROBE PAGERANGE ok" : "PROBE PAGERANGE FAIL";
    }

    /// <summary>
    /// 自检：打开选页弹窗、截一张图、再关掉。
    ///
    /// <para>
    /// 专门验模板：缩略图 DataTemplate 是 XamlReader 动态加载的，
    /// 编译期查不出问题；真到用户点导出才炸就太晚了。
    /// Popup 内容不在主窗口的可视化树里，所以截的是 FocusDialog.Host。
    /// </para>
    /// </summary>
    public async Task ExportDialogProbeForTestAsync(string outDir)
    {
        if (_active is not { } session)
        {
            InkProbe.Log("EXPORT-DIALOG no session");
            return;
        }

        try
        {
            Directory.CreateDirectory(outDir);

            FrameworkElement? host = null;
            var task = ShowExportRangeDialogAsync(session, h => host = h);

            // 等布局 + 首屏缩略图
            await Task.Delay(1600);

            if (task.IsFaulted)
            {
                InkProbe.Log("EXPORT-DIALOG fail " + task.Exception?.GetBaseException());
                return;
            }

            var shot = "none";
            if (host is not null)
            {
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(host);

                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                var path = Path.Combine(outDir, "export-dialog.png");

                using (var file = File.Create(path))
                {
                    var encoder = await BitmapEncoder.CreateAsync(
                        BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());

                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                        (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
                    await encoder.FlushAsync();
                }

                shot = $"{bitmap.PixelWidth}x{bitmap.PixelHeight} {path}";
            }

            FocusDialog.CloseAll();
            var choice = await task;

            InkProbe.Log($"EXPORT-DIALOG ok host={host is not null} "
                         + $"choice={(choice is null ? "null" : choice.Pages.Count.ToString())} shot={shot}");
            Title = "PROBE EXPORT-DIALOG ok";
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXPORT-DIALOG fail " + ex);
        }
    }

    /// <summary>
    /// 缩略图模板。用 XamlReader 而不是在主 XAML 里再加一份：
    /// 这份只在导出弹窗出现，放进 MainWindow.xaml 会让主界面的可视化树更重。
    /// 绑定到的属性都在 <see cref="ExportPageItem"/> 上算好，模板里不做转换。
    /// </summary>
    private const string ExportTileTemplate = """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Grid Width="66" Height="88" AutomationProperties.Name="{Binding PageNumber}">
            <Border Background="{Binding TileBrush}" BorderBrush="{Binding BorderBrush}"
                    BorderThickness="1.5" CornerRadius="6" />
            <Image Source="{Binding Source}" Stretch="Uniform" Margin="4" />
            <TextBlock Text="{Binding PageNumber}" FontSize="10.5" Foreground="#5F5E5A"
                       HorizontalAlignment="Center" VerticalAlignment="Bottom" Margin="0,0,0,3" />
            <Border Width="15" Height="15" CornerRadius="7.5" Background="#6256E8"
                    Visibility="{Binding CheckVisibility}"
                    HorizontalAlignment="Right" VerticalAlignment="Top" Margin="3">
              <TextBlock Text="✓" FontSize="9" Foreground="White"
                         HorizontalAlignment="Center" VerticalAlignment="Center" />
            </Border>
          </Grid>
        </DataTemplate>
        """;
}
