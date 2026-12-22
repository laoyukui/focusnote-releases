using System.Security.Cryptography;
using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Pickers;
using Path = System.IO.Path;

namespace FocusNote;

/// <summary>
/// 备份与还原中心（1.9.0 重做）：约 780×640 的宽版双栏面板。
///
/// <para>
/// 左边两页导航：<b>还原</b>（本机时间线 + 备份库 + 旧版整包合并成一条时间线，选中一份看当时变了什么，
/// 勾选单本还原或整库回滚）与 <b>备份设置</b>（位置 / 自动备份 / 备份内容 / 空间与维护）。
/// 旧版单列滚动面板里的位置 / 范围 / 手动 / 间隔 / 份数 / 历史列表，收进这两页。
/// </para>
///
/// <para>
/// 还原分两条路：新快照（时间线 / 备份库）走 <see cref="BackupStore.Restore"/>，先自动打点再动磁盘，
/// 失败自动回滚；旧版整包继续走 <see cref="BackupService.Restore"/>（老包不重做，兼容为先）。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>面板开着时的状态刷新钩子（时间线 / 备份库状态变化时由 Settings 侧回调）。</summary>
    private Action? BackupPanelRefresh;

    private async void BackupNav_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ShowBackupDialogAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("备份与还原打不开", ex.Message);
        }
    }

    // ==================== 小工具 ====================

    private static Button BackupButton(string text, string kind = "secondary")
    {
        var b = new Button
        {
            Content = text,
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(13, 0, 13, 0),
            CornerRadius = new CornerRadius(9),
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            UseSystemFocusVisuals = false,
            Style = ThemeService.Find("DialogActionButton") as Style
        };

        void Apply()
        {
            if (kind == "primary")
            {
                b.Background = Res("Accent");
                b.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                b.BorderThickness = new Thickness(0);
            }
            else if (kind == "danger")
            {
                b.Background = Res("Surface");
                b.Foreground = Res("DangerText");
                b.BorderBrush = Res("DialogInputBorder");
                b.BorderThickness = new Thickness(1);
            }
            else
            {
                b.Background = Res("Surface");
                b.Foreground = Res("TextPrimary");
                b.BorderBrush = Res("DialogInputBorder");
                b.BorderThickness = new Thickness(1);
            }
        }

        Apply();
        b.PointerEntered += (_, _) =>
        {
            if (!b.IsEnabled) return;
            if (kind == "primary") b.Opacity = 0.9;
            else b.Background = Res("HoverBg");
        };
        b.PointerExited += (_, _) =>
        {
            b.Opacity = b.IsEnabled ? 1 : 0.45;
            Apply();
        };
        b.PointerCaptureLost += (_, _) =>
        {
            b.Opacity = b.IsEnabled ? 1 : 0.45;
            Apply();
        };
        return b;
    }

    private static void SetButtonEnabled(Button b, bool on)
    {
        b.IsEnabled = on;
        b.Opacity = on ? 1 : 0.45;
    }

    private static Border BackupCard(UIElement child, double padH = 12, double padV = 10) => new()
    {
        Background = Res("Surface"),
        BorderBrush = Res("Divider"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(padH, padV, padH, padV),
        Child = child
    };

    private static TextBlock BackupCaption(string text, double size = 12.5) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = Res("TextPrimary")
    };

    private static TextBlock BackupHint(string text, double size = 11.5) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Res("TextTertiary"),
        TextWrapping = TextWrapping.Wrap
    };

    private static Border BackupPill(string text, string bgKey, string fgKey) => new()
    {
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(7, 2, 7, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Background = Res(bgKey),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res(fgKey)
        }
    };

    private static string TriggerText(string? trigger) => trigger switch
    {
        "manual" => "手动",
        "import" => "导入",
        "exit" => "关窗兜底",
        "close" => "关笔记",
        "before-trash" => "移入回收站前",
        "before-delete" => "删除前",
        "before-restore" => "还原前自动",
        "legacy" => "旧版导入",
        _ => "自动"
    };

    private static string DayLabel(DateTime t)
    {
        var today = DateTime.Today;
        if (t.Date == today) return $"今天 · {t:M月d日}";
        if (t.Date == today.AddDays(-1)) return $"昨天 · {t:M月d日}";
        return t.Year == today.Year ? $"{t:M月d日}" : $"{t:yyyy年M月d日}";
    }

    private static string ClockText(DateTime t)
    {
        var today = DateTime.Today;
        if (t.Date == today) return $"今天 {t:HH:mm}";
        if (t.Date == today.AddDays(-1)) return $"昨天 {t:HH:mm}";
        return t.Year == DateTime.Today.Year ? $"{t:M月d日} {t:HH:mm}" : $"{t:yyyy年M月d日 HH:mm}";
    }

    private static string FormatBytes(long bytes) => VerifyReport.FormatBytes(bytes);

    // ==================== 数据模型 ====================

    private sealed class BackupItem
    {
        public string Key { get; init; } = "";
        public string Kind { get; init; } = "";          // timeline / repo / zip
        public DateTime Time { get; init; }
        public string SourceText { get; init; } = "";
        public string Trigger { get; init; } = "";
        public string SubText { get; init; } = "";
        public BackupStore? Store { get; init; }
        public SnapshotManifest? Manifest { get; init; }
        public BackupInfo? Zip { get; init; }
        public HashSet<string> ChangedNoteIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsRepo => Kind == "repo";
        public bool IsTimeline => Kind == "timeline";
        public bool IsZip => Kind == "zip";
    }

    private sealed class BackupLists
    {
        public List<BackupItem> Items { get; init; } = [];
        public BackupStore? TimelineStore { get; init; }
        public BackupStore? RepoStore { get; init; }
        public int ZipCount { get; init; }
        public string RepoDir { get; init; } = "";
    }

    /// <summary>后台读清单 + 算每份快照相对上一份新增了什么（只读清单，不碰对象内容）。</summary>
    private static BackupLists LoadBackupLists(string libRoot)
    {
        var items = new List<BackupItem>();

        List<BackupItem> FromStore(BackupStore? store, string kind, string sourceText)
        {
            var list = new List<BackupItem>();
            if (store is null) return list;
            var snaps = store.List();   // 新的在前
            var objSizeCache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            long ObjSize(string hash)
            {
                if (objSizeCache.TryGetValue(hash, out var s)) return s;
                try
                {
                    var p = store.ObjectPath(hash);
                    s = File.Exists(p) ? new FileInfo(p).Length : 0;
                }
                catch { s = 0; }
                objSizeCache[hash] = s;
                return s;
            }

            for (var i = 0; i < snaps.Count; i++)
            {
                var m = snaps[i];
                var older = i + 1 < snaps.Count ? snaps[i + 1] : null;
                var olderMap = older?.Entries
                    .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Hash, StringComparer.OrdinalIgnoreCase);

                var newFiles = 0;
                long newBytes = 0;
                var changedNotes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var e in m.Entries)
                {
                    if (olderMap is not null
                        && olderMap.TryGetValue(e.Path, out var oldHash)
                        && string.Equals(oldHash, e.Hash, StringComparison.OrdinalIgnoreCase))
                        continue;

                    newFiles++;
                    newBytes += ObjSize(e.Hash);
                    if (IsNotePath(e.Path)) changedNotes.Add(NoteIdOfPath(e.Path));
                }

                var sub = newFiles == 0
                    ? "没有文件变化"
                    : $"写入 {FormatBytes(newBytes)}（{newFiles} 个文件）";

                if (m.Trigger == "manual") sub += " · 手动永久保留";
                else if (m.Trigger == "import") sub += " · 导入·永久保留";

                list.Add(new BackupItem
                {
                    Key = kind + ":" + m.Id,
                    Kind = kind,
                    Time = m.CreatedAt.LocalDateTime,
                    SourceText = kind == "timeline" ? "本机时间线" : "备份库",
                    Trigger = m.Trigger,
                    SubText = sub,
                    Store = store,
                    Manifest = m,
                    ChangedNoteIds = changedNotes
                });
            }
            return list;
        }

        var timelineStore = BackupStore.Open(TimelineService.RootDir, createIfMissing: false);
        var repoDir = AppSettings.EffectiveBackupDir;
        var repoStore = BackupStore.Open(repoDir, createIfMissing: false);

        items.AddRange(FromStore(timelineStore, "timeline", "本机时间线"));
        items.AddRange(FromStore(repoStore, "repo", "备份库"));

        var legacyDir = BackupService.LegacyLocalDir;
        var zips = LegacyZip.List(repoDir, legacyDir);
        foreach (var info in zips)
        {
            var name = info.Broken ? "读不出来" : $"{info.FileName} · {info.SizeText} · {info.DetailText}";
            items.Add(new BackupItem
            {
                Key = "zip:" + info.FilePath,
                Kind = "zip",
                Time = info.Broken ? DateTime.MinValue : info.CreatedAt,
                SourceText = "旧版整包",
                Trigger = "legacy",
                SubText = name,
                Zip = info
            });
        }

        var ordered = items
            .OrderByDescending(x => x.Time)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .ToList();

        return new BackupLists
        {
            Items = ordered,
            TimelineStore = timelineStore,
            RepoStore = repoStore,
            ZipCount = zips.Count,
            RepoDir = repoDir
        };
    }

    private static bool IsNotePath(string rel) =>
        rel.StartsWith("notes/", StringComparison.OrdinalIgnoreCase)
        && rel.EndsWith(".fnote", StringComparison.OrdinalIgnoreCase)
        && rel.IndexOf('/', 6) < 0;

    private static string NoteIdOfPath(string rel) => Path.GetFileNameWithoutExtension(rel);

    // ==================== 还原中心面板 ====================

    private async Task ShowBackupDialogAsync()
    {
        var libRoot = NoteLibrary.Current.RootDir;
        // 弹窗尺寸别写死：窗口缩小或高 DPI 笔记本上固定 780×552 会被裁掉一块。
        // 卡片外框 = 内容 + 左右各 16 内边距 + 2 边框；上下还要留标题栏、关闭行和定位边距。
        var hostW = Root.ActualWidth > 0 ? Root.ActualWidth : 1280;
        var hostH = Root.ActualHeight > 0 ? Root.ActualHeight : 800;
        var panelW = Math.Min(780, Math.Max(460, hostW - 96));
        var panelH = Math.Clamp(hostH - 250, 320, 552);
        var stacked = panelW < 700;   // 窄窗口：列表在上、明细在下，不把明细挤成一条缝
        var lists = new BackupLists();
        var selected = (BackupItem?)null;
        var activeTab = 0;   // 0 还原 / 1 备份设置
        var filter = "all";  // all / timeline / repo
        var search = "";
        var detailSeq = 0;

        // ---------- 左栏 ----------
        FocusDialog dialog = null!;   // 留给各按钮闭包引用；真正创建在下面
        var railTabs = new StackPanel { Spacing = 4 };
        var tabButtons = new List<Button>();
        var tabLabels = new List<TextBlock>();
        Action applyTabAction = () => { };   // ApplyTab 定义在后面（要等两页都建好才捕获得到）

        Button MakeTab(string text, int index)
        {
            var label = new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            var b = new Button
            {
                Content = label,
                Height = 36,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false,
                Style = ThemeService.Find("DialogActionButton") as Style
            };
            b.Click += (_, _) =>
            {
                activeTab = index;
                applyTabAction();
            };
            tabButtons.Add(b);
            tabLabels.Add(label);
            return b;
        }

        railTabs.Children.Add(MakeTab("还原", 0));
        railTabs.Children.Add(MakeTab("备份设置", 1));

        var railDot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        var railState = new TextBlock
        {
            FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextSecondary")
        };
        var railLine1 = BackupHint("", 10.5);
        var railLine2 = BackupHint("", 10.5);

        var railFoot = new StackPanel { Spacing = 2, Margin = new Thickness(6, 0, 0, 0) };
        var railStateRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        railStateRow.Children.Add(railDot);
        railStateRow.Children.Add(railState);
        railFoot.Children.Add(railStateRow);
        railFoot.Children.Add(railLine1);
        railFoot.Children.Add(railLine2);

        var railInner = new Grid();
        railInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        railInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        railInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        railInner.Children.Add(new TextBlock
        {
            Text = "备份与还原",
            FontSize = 11,
            Foreground = Res("TextTertiary"),
            Margin = new Thickness(10, 2, 0, 10)
        });
        Grid.SetRow(railTabs, 1);
        railTabs.VerticalAlignment = VerticalAlignment.Top;
        railInner.Children.Add(railTabs);
        Grid.SetRow(railFoot, 2);
        railInner.Children.Add(railFoot);

        var rail = new Border
        {
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(10, 14, 10, 12),
            Child = railInner
        };

        // ---------- 还原页 ----------
        var healthDot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        var healthTitle = new TextBlock
        {
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        };
        var healthSub = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap
        };

        var healthTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        healthTitleRow.Children.Add(healthDot);
        healthTitleRow.Children.Add(healthTitle);

        var healthText = new StackPanel { Spacing = 2 };
        healthText.Children.Add(healthTitleRow);
        healthText.Children.Add(healthSub);

        var verifyButton = BackupButton("校验", "secondary");
        var backupButton = BackupButton("立即备份", "primary");

        var healthButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        healthButtons.Children.Add(verifyButton);
        healthButtons.Children.Add(backupButton);

        var healthGrid = new Grid { ColumnSpacing = 10 };
        healthGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        healthGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        healthGrid.Children.Add(healthText);
        Grid.SetColumn(healthButtons, 1);
        healthGrid.Children.Add(healthButtons);

        var healthCard = BackupCard(healthGrid, 12, 9);

        // 搜索 + 来源筛选
        var searchBox = new TextBox
        {
            PlaceholderText = "按笔记标题找历史版本…",
            Width = 228,
            Height = 32,
            MinHeight = 32,
            FontSize = 12.5,
            Padding = new Thickness(10, 5, 8, 5),
            CornerRadius = new CornerRadius(9),
            Background = Res("Surface"),
            BorderBrush = Res("DialogInputBorder"),
            Foreground = Res("TextPrimary")
        };

        var filterButtons = new List<(Button Btn, string Key, TextBlock Label)>();
        Action filterChangedAction = () => { };   // 实际动作在列表建好、RenderList 定义之后再挂

        Button MakeFilterChip(string text, string key)
        {
            var label = new TextBlock { Text = text, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            var b = new Button
            {
                Content = label,
                Height = 28,
                MinWidth = 0,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false,
                Style = ThemeService.Find("DialogActionButton") as Style
            };
            b.Click += (_, _) =>
            {
                filter = key;
                filterChangedAction();
            };
            filterButtons.Add((b, key, label));
            return b;
        }

        var filterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        filterRow.Children.Add(MakeFilterChip("全部", "all"));
        filterRow.Children.Add(MakeFilterChip("本机", "timeline"));
        filterRow.Children.Add(MakeFilterChip("备份库", "repo"));

        var searchRow = new Grid { ColumnSpacing = 10 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.Children.Add(searchBox);
        filterRow.HorizontalAlignment = HorizontalAlignment.Right;
        filterRow.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(filterRow, 1);
        searchRow.Children.Add(filterRow);

        // 列表 + 明细
        var listPanel = new StackPanel { Spacing = 1, Padding = new Thickness(4) };
        var listScroll = new ScrollViewer
        {
            Content = listPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var listContainer = BackupCard(listScroll, 2, 2);
        listContainer.Padding = new Thickness(2);

        var detailPanel = new StackPanel { Spacing = 8, Padding = new Thickness(4, 2, 4, 2) };
        var detailScroll = new ScrollViewer
        {
            Content = detailPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var detailContainer = BackupCard(detailScroll, 2, 2);
        detailContainer.Padding = new Thickness(2);

        var bodyGrid = new Grid { ColumnSpacing = 10 };
        if (!stacked)
        {
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(292) });
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bodyGrid.Children.Add(listContainer);
            Grid.SetColumn(detailContainer, 1);
            bodyGrid.Children.Add(detailContainer);
        }
        else
        {
            bodyGrid.RowSpacing = 8;
            bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(210) });
            bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            bodyGrid.Children.Add(listContainer);
            Grid.SetRow(detailContainer, 1);
            bodyGrid.Children.Add(detailContainer);
        }

        var restoreToast = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(2, 0, 0, 0)
        };

        var restorePage = new Grid { RowSpacing = 8 };
        restorePage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        restorePage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        restorePage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        restorePage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        restorePage.Children.Add(healthCard);
        Grid.SetRow(searchRow, 1);
        restorePage.Children.Add(searchRow);
        Grid.SetRow(bodyGrid, 2);
        restorePage.Children.Add(bodyGrid);
        Grid.SetRow(restoreToast, 3);
        restorePage.Children.Add(restoreToast);

        // ---------- 备份设置页 ----------
        var settingsStack = new StackPanel { Spacing = 9, Padding = new Thickness(0, 0, 8, 4) };

        // 位置
        var pathText = new TextBlock
        {
            FontSize = 12,
            Foreground = Res("TextPrimary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var changeDirButton = BackupButton("更改", "secondary");

        var pathRow = new Grid { ColumnSpacing = 8 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.Children.Add(pathText);
        Grid.SetColumn(changeDirButton, 1);
        pathRow.Children.Add(changeDirButton);

        var syncHint = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        };

        var useSyncLink = new HyperlinkButton
        {
            Content = "改用百度网盘同步空间",
            FontSize = 11.5,
            Padding = new Thickness(0),
            Foreground = Res("AccentDeep"),
            Visibility = Visibility.Collapsed
        };

        var posStack = new StackPanel { Spacing = 6 };
        posStack.Children.Add(BackupCaption("备份位置"));
        posStack.Children.Add(BackupHint("换电脑或重装时，从这里把整库拿回来"));
        posStack.Children.Add(new Border
        {
            Background = Res("HoverBg"),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 5, 5, 5),
            Child = pathRow
        });
        posStack.Children.Add(syncHint);
        posStack.Children.Add(useSyncLink);

        // 备份内容
        var notesInfoText = BackupHint("");
        var examInfoText = BackupHint("");
        var pdfInfoText = BackupHint("");
        var notesSizeText = new TextBlock { FontSize = 11.5, Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
        var examSizeText = new TextBlock { FontSize = 11.5, Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
        var pdfSizeText = new TextBlock { FontSize = 11.5, Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };

        var notesCheck = new CheckBox { IsChecked = true, IsEnabled = false, MinHeight = 0, Content = "笔记、图片与结构" };
        var examCheck = new CheckBox { IsChecked = true, IsEnabled = false, MinHeight = 0, Content = "试卷原件" };
        var pdfCheck = new CheckBox { IsChecked = AppSettings.BackupWithPdf, MinHeight = 0, Content = "PDF 原件" };
        foreach (var cb in new[] { notesCheck, examCheck, pdfCheck }) cb.FontSize = 12.5;

        pdfCheck.Checked += (_, _) => AppSettings.SetBackupWithPdf(true);
        pdfCheck.Unchecked += (_, _) => AppSettings.SetBackupWithPdf(false);

        Grid ContentRow(CheckBox cb, TextBlock info, TextBlock size)
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var left = new StackPanel { Spacing = 0 };
            left.Children.Add(cb);
            info.Margin = new Thickness(28, -2, 0, 0);
            left.Children.Add(info);
            g.Children.Add(left);
            Grid.SetColumn(size, 1);
            g.Children.Add(size);
            return g;
        }

        var contentStack = new StackPanel { Spacing = 4 };
        contentStack.Children.Add(BackupCaption("备份内容"));
        contentStack.Children.Add(BackupHint("包里有什么，还原就按什么对齐；密钥（ai-key.bin）永不落备份"));
        contentStack.Children.Add(ContentRow(notesCheck, notesInfoText, notesSizeText));
        contentStack.Children.Add(ContentRow(examCheck, examInfoText, examSizeText));
        contentStack.Children.Add(ContentRow(pdfCheck, pdfInfoText, pdfSizeText));

        // 自动备份
        var autoSwitch = new ToggleSwitch
        {
            IsOn = AppSettings.AutoBackup,
            OffContent = "关",
            OnContent = "开",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        Action refreshAllLater = () => { };   // RefreshAll 定义在后面（依赖整张面板建完）
        autoSwitch.Toggled += (_, _) =>
        {
            if (autoSwitch.IsOn == AppSettings.AutoBackup) return;
            AppSettings.SetAutoBackup(autoSwitch.IsOn);
            refreshAllLater();
            BackupRepoService.Instance.LoadStateFromDisk();
        };

        var autoStack = new StackPanel { Spacing = 4 };
        var autoRow = new Grid { ColumnSpacing = 8 };
        autoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        autoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var autoLeft = new StackPanel { Spacing = 1 };
        autoLeft.Children.Add(BackupCaption("写完自动备份"));
        autoLeft.Children.Add(BackupHint("安静 2 分钟后追加；只传变化的部分，通常不到 1 MB"));
        autoRow.Children.Add(autoLeft);
        Grid.SetColumn(autoSwitch, 1);
        autoRow.Children.Add(autoSwitch);

        var autoPolicy = BackupHint($"保留：手动永久 · 自动最近 {BackupRepoService.KeepAutoLatest} 份 + 每天 1 份 × {BackupRepoService.KeepDailyDays} 天");
        var autoStatus = BackupHint("");
        autoStack.Children.Add(autoRow);
        autoStack.Children.Add(autoPolicy);
        autoStack.Children.Add(autoStatus);

        // 空间与维护
        var repoUsageText = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Res("TextPrimary") };
        var repoUsageSub = BackupHint("");
        var timelineUsageText = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Res("TextPrimary") };
        var timelineUsageSub = BackupHint($"上限 1 GB · 留 30 天");

        Border StatBox(TextBlock main, TextBlock sub)
        {
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(main);
            sp.Children.Add(sub);
            return new Border
            {
                Background = Res("HoverBg"),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7, 10, 7),
                Child = sp
            };
        }

        var statsRow = new Grid { ColumnSpacing = 8 };
        statsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var statRepo = StatBox(repoUsageText, repoUsageSub);
        var statTimeline = StatBox(timelineUsageText, timelineUsageSub);
        statsRow.Children.Add(statRepo);
        Grid.SetColumn(statTimeline, 1);
        statsRow.Children.Add(statTimeline);

        var settingsBackupBtn = BackupButton("立即备份", "primary");
        var settingsVerifyBtn = BackupButton("校验备份", "secondary");
        var exportBtn = BackupButton("导出便携备份…", "secondary");
        var settingsButtons = new FocusNote.Views.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
        settingsButtons.Children.Add(settingsBackupBtn);
        settingsButtons.Children.Add(settingsVerifyBtn);
        settingsButtons.Children.Add(exportBtn);

        var settingsToast = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap
        };

        var maintenanceStack = new StackPanel { Spacing = 7 };
        maintenanceStack.Children.Add(BackupCaption("空间与维护"));
        maintenanceStack.Children.Add(statsRow);
        maintenanceStack.Children.Add(settingsButtons);
        maintenanceStack.Children.Add(settingsToast);
        maintenanceStack.Children.Add(BackupHint("导出 = 把一份快照打成 zip，给 U 盘或别的电脑用；旧版整包仍会出现在「还原」里，可照常还原。"));

        settingsStack.Children.Add(BackupCard(posStack));
        settingsStack.Children.Add(BackupCard(autoStack));
        settingsStack.Children.Add(BackupCard(contentStack));
        settingsStack.Children.Add(BackupCard(maintenanceStack));

        var settingsPage = new ScrollViewer
        {
            Content = settingsStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Visibility = Visibility.Collapsed
        };

        // ---------- 状态应用 ----------
        void ApplyTab()
        {
            restorePage.Visibility = activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
            settingsPage.Visibility = activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
            for (var i = 0; i < tabButtons.Count; i++)
            {
                var sel = i == activeTab;
                tabButtons[i].Background = sel ? Res("AccentSoft") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                tabLabels[i].Foreground = sel ? Res("AccentDeep") : Res("TextSecondary");
                tabLabels[i].FontWeight = sel
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal;
            }
        }
        applyTabAction = ApplyTab;

        void UpdateFilterVisuals()
        {
            foreach (var (btn, key, label) in filterButtons)
            {
                var sel = key == filter;
                btn.Background = sel ? Res("AccentSoft") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                label.Foreground = sel ? Res("AccentDeep") : Res("TextSecondary");
            }
        }

        void RefreshHealth()
        {
            var repo = BackupRepoService.Instance;
            var lastRepo = repo.LastSuccessAt;
            var lastTl = TimelineService.Instance.LastSnapshotAt;

            string title, sub;
            Brush dotBrush;

            if (!AppSettings.AutoBackup)
            {
                title = "自动备份已关闭";
                sub = "点「立即备份」才会生成快照；本机时间线仍在自动记录";
                dotBrush = Res("WarnSoftText");
            }
            else if (repo.IsPaused)
            {
                title = "已暂停：找不到备份位置";
                sub = "同步盘/备份目录不在，恢复后会自动补一份；上次成功 " +
                      (lastRepo == DateTime.MinValue ? "从未" : ClockText(lastRepo));
                dotBrush = Res("WarnSoftText");
            }
            else if (!string.IsNullOrEmpty(repo.LastError))
            {
                title = "最近一次失败";
                sub = repo.LastError + "（会按间隔自动重试）";
                dotBrush = Res("DangerText");
            }
            else if (lastRepo == DateTime.MinValue)
            {
                title = "还没备份过";
                sub = $"选好位置后点「立即备份」生成第一份；本机时间线 {(lastTl == DateTime.MinValue ? "还没快照" : ClockText(lastTl))}";
                dotBrush = Res("WarnSoftText");
            }
            else if (repo.HasPendingChanges)
            {
                title = "还有改动没备份";
                sub = $"上次备份 {ClockText(lastRepo)} · 写完安静约 {BackupRepoService.QuietMinutes} 分钟后自动追加 · 本机时间线 {(lastTl == DateTime.MinValue ? "—" : ClockText(lastTl))}";
                dotBrush = Res("WarnSoftText");
            }
            else
            {
                title = repo.Enabled ? "已保护" : "已保护（自动备份关闭）";
                sub = $"上次备份 {ClockText(lastRepo)} · 本机时间线 {(lastTl == DateTime.MinValue ? "—" : ClockText(lastTl))}";
                dotBrush = Res("OkSoftText");
            }

            healthTitle.Text = title;
            healthSub.Text = sub;
            healthDot.Fill = dotBrush;

            railDot.Fill = dotBrush;
            railState.Text = title;
            railLine1.Text = $"本机 {(lastTl == DateTime.MinValue ? "—" : lastTl.ToString("HH:mm"))}";
            railLine2.Text = $"备份库 {(lastRepo == DateTime.MinValue ? "—" : lastRepo.ToString("HH:mm"))}";
        }

        void RefreshSettings()
        {
            var dir = AppSettings.EffectiveBackupDir;
            pathText.Text = string.IsNullOrWhiteSpace(AppSettings.BackupDir) ? dir + "（默认位置）" : dir;

            var sync = BackupService.DetectNetdiskSyncDir();
            var inside = sync is not null && BackupService.IsInNetdiskSync(dir);
            useSyncLink.Visibility = sync is not null && !inside ? Visibility.Visible : Visibility.Collapsed;
            if (inside)
            {
                syncHint.Text = "在百度网盘同步空间里：写完客户端会自动上传，另一台电脑同步下来就能还原。";
                syncHint.Foreground = Res("TextSecondary");
            }
            else if (sync is null)
            {
                syncHint.Text = "这个位置不在百度网盘同步空间里：备份只留在本机（换机需要自己拷过去）。";
                syncHint.Foreground = Res("TextTertiary");
            }
            else
            {
                syncHint.Text = $"这个位置不在同步空间（{sync}）里：备份只留在本机。";
                syncHint.Foreground = Res("TextTertiary");
            }

            // 体积统计
            long notesBytes = 0, examBytes = 0, pdfBytes = 0;
            int examCount = 0, pdfCount = 0;
            try
            {
                foreach (var f in Directory.GetFiles(NoteLibrary.Current.NotesDir, "*.fnote")) notesBytes += new FileInfo(f).Length;
                foreach (var f in Directory.GetFiles(NoteLibrary.Current.ExamPdfDir, "*.pdf")) { examBytes += new FileInfo(f).Length; examCount++; }
                foreach (var f in Directory.GetFiles(NoteLibrary.Current.PdfDir, "*.pdf")) { pdfBytes += new FileInfo(f).Length; pdfCount++; }
            }
            catch { }

            notesInfoText.Text = $"笔记、插图、文件夹、标签、名单、字形记忆（deflate 后更小）";
            notesSizeText.Text = $"{NoteLibrary.Current.Notes.Count} 本 · 约 {FormatBytes(notesBytes)}";
            examInfoText.Text = examCount > 0
                ? $"{examCount} 份 · 总是打包，不受 PDF 开关影响"
                : "库里还没有试卷原件；有就总是打包";
            examSizeText.Text = examCount > 0 ? $"约 {FormatBytes(examBytes)}" : "";
            pdfInfoText.Text = pdfCount > 0
                ? $"{pdfCount} 个 · 只传一次，之后改动不再重复上传"
                : "库里还没有 PDF 原件";
            pdfSizeText.Text = pdfCount > 0 ? FormatBytes(pdfBytes) : "";
            if (pdfCheck.IsChecked != AppSettings.BackupWithPdf)
                pdfCheck.IsChecked = AppSettings.BackupWithPdf;

            autoSwitch.IsOn = AppSettings.AutoBackup;
            autoStatus.Text = BackupRepoService.Instance.StatusText;

            // 占用
            long repoBytes = 0;
            var repoObjCount = 0;
            try
            {
                if (lists.RepoStore is { } rs)
                {
                    repoBytes = rs.DiskUsageBytes();
                    repoObjCount = Directory.Exists(rs.ObjectsDir)
                        ? Directory.GetFiles(rs.ObjectsDir, "*", SearchOption.AllDirectories).Length
                        : 0;
                }
            }
            catch { }
            repoUsageText.Text = repoBytes > 0 ? FormatBytes(repoBytes) : "还没有备份库";
            repoUsageSub.Text = repoBytes > 0 ? $"{repoObjCount} 个对象 · 去重后实际占用" : "点「立即备份」创建第一份";

            long tlBytes = 0;
            try { if (lists.TimelineStore is { } ts) tlBytes = ts.DiskUsageBytes(); } catch { }
            timelineUsageText.Text = tlBytes > 0 ? FormatBytes(tlBytes) : "还没有快照";
            timelineUsageSub.Text = "上限 1 GB · 留 30 天";

            if (lists.ZipCount > 0)
                syncHint.Text += $"\n发现 {lists.ZipCount} 份旧版整包：在「还原」里点开可导入到新备份库。";
        }

        // ---------- 列表 ----------
        var rowMap = new Dictionary<string, Border>();

        void HighlightSelection()
        {
            foreach (var (key, row) in rowMap)
                row.Background = selected is not null && key == selected.Key
                    ? Res("AccentSoft")
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        IEnumerable<BackupItem> FilteredItems()
        {
            IEnumerable<BackupItem> q = lists.Items;
            if (filter == "timeline") q = q.Where(x => x.IsTimeline);
            else if (filter == "repo") q = q.Where(x => x.IsRepo);

            if (!string.IsNullOrWhiteSpace(search))
            {
                // 按笔记标题找：先找当前库里标题匹配的笔记，再只留「这些笔记有变化」的快照
                var ids = NoteLibrary.Current.Notes
                    .Where(n => !string.IsNullOrEmpty(n.Title)
                                && n.Title.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Select(n => n.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (ids.Count == 0) return [];
                q = q.Where(x => !x.IsZip && x.ChangedNoteIds.Any(ids.Contains));
            }
            return q;
        }

        void RenderList()
        {
            listPanel.Children.Clear();
            rowMap.Clear();

            var shown = FilteredItems().ToList();
            if (shown.Count == 0)
            {
                var hint = !string.IsNullOrWhiteSpace(search)
                    ? $"没有找到「{search.Trim()}」的历史版本。\n也可以在那本笔记的「⋯」菜单里点「历史版本…」只看这一本。"
                    : lists.Items.Count == 0
                        ? "还没有任何备份。\n点右上角「立即备份」生成第一份，或先在「备份设置」里选好位置。"
                        : "这个来源下没有快照。";
                listPanel.Children.Add(new TextBlock
                {
                    Text = hint,
                    FontSize = 12,
                    Foreground = Res("TextTertiary"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8, 12, 8, 8)
                });
                return;
            }

            string? lastDay = null;
            foreach (var item in shown)
            {
                var day = DayLabel(item.Time);
                if (day != lastDay)
                {
                    listPanel.Children.Add(new TextBlock
                    {
                        Text = day,
                        FontSize = 11,
                        Foreground = Res("TextTertiary"),
                        Margin = new Thickness(8, 8, 0, 3)
                    });
                    lastDay = day;
                }

                var top = new Grid();
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var timeText = new TextBlock
                {
                    Text = item.Time == DateTime.MinValue ? "—" : item.Time.ToString("HH:mm"),
                    FontSize = 12.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Res("TextPrimary")
                };
                top.Children.Add(timeText);

                var sourceText = item.IsZip
                    ? "旧版整包"
                    : item.IsRepo
                        ? $"备份库 · {TriggerText(item.Trigger)}"
                        : $"本机 · {TriggerText(item.Trigger)}";
                var sourceBlock = new TextBlock
                {
                    Text = sourceText,
                    FontSize = 10.5,
                    Foreground = item.IsZip ? Res("TextTertiary") : Res("AccentDeep"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(sourceBlock, 1);
                top.Children.Add(sourceBlock);

                var sub = new TextBlock
                {
                    Text = item.SubText,
                    FontSize = 11,
                    Foreground = Res("TextTertiary"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                    Margin = new Thickness(0, 2, 0, 0)
                };

                var sp = new StackPanel();
                sp.Children.Add(top);
                sp.Children.Add(sub);

                var row = new Border
                {
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(8, 6, 8, 6),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    Child = sp
                };
                row.PointerPressed += async (_, _) =>
                {
                    selected = item;
                    HighlightSelection();
                    await RenderDetailAsync();
                };
                listPanel.Children.Add(row);
                rowMap[item.Key] = row;
            }

            HighlightSelection();
        }
        filterChangedAction = () =>
        {
            UpdateFilterVisuals();
            RenderList();
        };

        // ---------- 明细 ----------
        void ShowDetailMessage(string title, string? body = null, string? emoji = null)
        {
            detailPanel.Children.Clear();
            detailPanel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Res("TextPrimary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 10, 8, 0)
            });
            if (!string.IsNullOrEmpty(body))
                detailPanel.Children.Add(new TextBlock
                {
                    Text = body,
                    FontSize = 12,
                    Foreground = Res("TextSecondary"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8, 4, 8, 6)
                });
        }

        async Task RenderDetailAsync()
        {
            var seq = ++detailSeq;
            var item = selected;

            if (item is null)
            {
                var def = "选中左侧任一份快照，看看当时改了什么、丢了哪本。";
                var body = def;
                if (!string.IsNullOrEmpty(AppSettings.BackupLastVerifyText))
                {
                    var at = DateTime.TryParse(AppSettings.BackupLastVerifyAtUtc, out var t) ? t.ToLocalTime() : DateTime.MinValue;
                    body += $"\n\n上次校验：{AppSettings.BackupLastVerifyText}" +
                            (at == DateTime.MinValue ? "" : $"（{at:M月d日 HH:mm}）");
                }
                ShowDetailMessage("选一份快照看变化", body);
                return;
            }

            if (item.IsZip)
            {
                RenderZipDetail(item);
                return;
            }

            ShowDetailMessage("正在对比…", "正在核对这份快照相对现在变了哪些文件。");
            try
            {
                var change = await Task.Run(() => item.Store!.CompareToCurrent(libRoot, item.Manifest!));
                if (seq != detailSeq || !ReferenceEquals(selected, item)) return;
                RenderSnapshotDetail(item, change);
            }
            catch (Exception ex)
            {
                if (seq != detailSeq) return;
                ShowDetailMessage("对比失败", ex.Message + "\n可以仍然尝试整库还原到这份快照。");
                AddWholeRestoreLink(item, null);
            }
        }

        void RenderZipDetail(BackupItem item)
        {
            detailPanel.Children.Clear();
            var info = item.Zip!;

            detailPanel.Children.Add(new TextBlock
            {
                Text = "旧版整包",
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Res("TextPrimary"),
                Margin = new Thickness(8, 6, 8, 0)
            });
            detailPanel.Children.Add(new TextBlock
            {
                Text = info.TimeText,
                FontSize = 12,
                Foreground = Res("TextSecondary"),
                Margin = new Thickness(8, 2, 8, 0)
            });
            detailPanel.Children.Add(new TextBlock
            {
                Text = $"{info.FileName}\n{info.SizeText} · {info.DetailText}",
                FontSize = 11.5,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 4, 8, 6)
            });

            if (info.Broken)
            {
                detailPanel.Children.Add(new TextBlock
                {
                    Text = "这个文件读不出来，可能不是焦点笔记的备份，或同步到一半。",
                    FontSize = 12,
                    Foreground = Res("DangerText"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8, 4, 8, 6)
                });
                return;
            }

            detailPanel.Children.Add(BackupHint("旧版整包一次覆盖整库（还原前会留安全副本）。也可以先导入到新备份库，之后就能按单本还原、去重和校验。", 11.5));

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(6, 6, 6, 0) };
            var restoreBtn = BackupButton("还原整库…", "primary");
            var importBtn = BackupButton("导入到新备份库", "secondary");

            restoreBtn.Click += async (_, _) =>
            {
                dialog.Hide();
                try
                {
                    await TimelineService.Instance.SnapshotNowAsync("before-restore", flush: true);
                }
                catch { }
                await RestoreFromBackupAsync(info);
            };

            importBtn.Click += async (_, _) =>
            {
                if (!importBtn.IsEnabled) return;
                SetButtonEnabled(importBtn, false);
                importBtn.Content = "正在导入…";
                try
                {
                    var snap = await Task.Run(() =>
                    {
                        var dir = AppSettings.EffectiveBackupDir;
                        Directory.CreateDirectory(dir);
                        var store = BackupStore.Open(dir, createIfMissing: true)
                                    ?? throw new IOException("备份位置不可写：" + dir);
                        return LegacyZip.Import(store, info.FilePath);
                    });
                    await RefreshAllAsync(selectKey: "repo:" + snap.Id);
                    ShowToast($"已把旧版整包导入备份库：{snap.Entries.Count} 个文件（永久保留）");
                }
                catch (Exception ex)
                {
                    ShowToast("导入失败：" + ex.Message);
                    SetButtonEnabled(importBtn, true);
                    importBtn.Content = "导入到新备份库";
                }
            };

            actions.Children.Add(restoreBtn);
            actions.Children.Add(importBtn);
            detailPanel.Children.Add(actions);

            detailPanel.Children.Add(new TextBlock
            {
                Text = "还原前会自动把当前版本存入本机时间线，随时能切回。",
                FontSize = 11,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 6, 8, 8)
            });
        }

        void AddWholeRestoreLink(BackupItem item, SnapshotChange? change)
        {
            var link = new HyperlinkButton
            {
                Content = "整库还原到此刻…",
                FontSize = 12,
                Padding = new Thickness(0),
                Foreground = Res("DangerText"),
                Margin = new Thickness(6, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            link.Click += async (_, _) => await ConfirmAndRestoreWholeAsync(item, change);
            detailPanel.Children.Add(link);
        }

        void RenderSnapshotDetail(BackupItem item, SnapshotChange change)
        {
            detailPanel.Children.Clear();
            var manifest = item.Manifest!;

            var source = item.IsRepo
                ? $"备份库 · {TriggerText(item.Trigger)}"
                : $"本机时间线 · {TriggerText(item.Trigger)}";

            detailPanel.Children.Add(new TextBlock
            {
                Text = $"{ClockText(item.Time)} · {source}",
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Res("TextPrimary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 6, 8, 0)
            });

            var summary = new List<string>();
            if (change.NotesModified > 0) summary.Add($"改过 {change.NotesModified} 本");
            if (change.NotesDeleted > 0) summary.Add($"已删除 {change.NotesDeleted} 本（可找回）");
            if (change.NotesAdded > 0) summary.Add($"新增 {change.NotesAdded} 本");
            if (change.ImagesChanged > 0) summary.Add($"图片 {change.ImagesChanged} 张不同");
            if (change.OtherFilesChanged > 0) summary.Add($"其他文件 {change.OtherFilesChanged} 处不同");

            detailPanel.Children.Add(new TextBlock
            {
                Text = summary.Count == 0 ? "与现在的库完全相同，没有需要还原的变化。" : "相对现在：" + string.Join(" · ", summary),
                FontSize = 11.5,
                Foreground = summary.Count == 0 ? Res("OkSoftText") : Res("TextSecondary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 3, 8, 4)
            });

            var checks = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 勾选变动时改文案/可用性，所以按钮要先建好（UpdateRestoreButton 捕获它）
            var restoreBtn = BackupButton("勾选要还原的笔记", "primary");
            restoreBtn.HorizontalAlignment = HorizontalAlignment.Left;
            restoreBtn.Margin = new Thickness(4, 6, 0, 0);

            var checkboxStyle = ThemeService.Find("DefaultCheckBoxStyle") as Style;

            foreach (var n in change.Notes)
            {
                titles[n.NoteId] = n.Title;

                var cb = new CheckBox
                {
                    MinWidth = 0,
                    MinHeight = 0,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 1, 0, 0),
                    IsEnabled = n.Kind != NoteChangeKind.Added,
                    Style = checkboxStyle
                };

                var title = new TextBlock
                {
                    Text = n.Title,
                    FontSize = 12.5,
                    Foreground = Res("TextPrimary"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap
                };

                var pages = n.Kind == NoteChangeKind.Added ? n.CurrentPages : n.SnapshotPages;
                var metaParts = new List<string> { $"{Math.Max(1, pages)} 页" };
                if (!string.IsNullOrWhiteSpace(n.Folder)) metaParts.Add(n.Folder);
                if (n.Kind == NoteChangeKind.Modified && n.CurrentPages > 0 && n.CurrentPages != n.SnapshotPages)
                    metaParts.Add($"现在 {n.CurrentPages} 页");

                var meta = new TextBlock
                {
                    Text = string.Join(" · ", metaParts),
                    FontSize = 11,
                    Foreground = Res("TextTertiary"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                    Margin = new Thickness(0, 1, 0, 0)
                };

                var texts = new StackPanel { Spacing = 0 };
                texts.Children.Add(title);
                texts.Children.Add(meta);

                Border badge;
                if (n.Kind == NoteChangeKind.Modified)
                    badge = BackupPill("改过", "AccentSoft", "AccentDeep");
                else if (n.Kind == NoteChangeKind.Deleted)
                    badge = BackupPill("已删除", "OkSoftBg", "OkSoftText");
                else
                    badge = BackupPill("新增", "WarnSoftBg", "WarnSoftText");
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.VerticalAlignment = VerticalAlignment.Top;

                var row = new Grid { ColumnSpacing = 6, Margin = new Thickness(4, 3, 4, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(cb);
                Grid.SetColumn(texts, 1);
                row.Children.Add(texts);
                Grid.SetColumn(badge, 2);
                row.Children.Add(badge);

                detailPanel.Children.Add(row);
                if (n.Kind != NoteChangeKind.Added)
                {
                    checks[n.NoteId] = cb;
                    cb.Checked += (_, _) => UpdateRestoreButton();
                    cb.Unchecked += (_, _) => UpdateRestoreButton();
                }
            }

            var unchanged = Math.Max(0, NoteLibrary.Current.Notes.Count - change.Notes.Count(n => n.Kind != NoteChangeKind.Added));
            if (change.Notes.Count > 0 && unchanged > 0)
            {
                detailPanel.Children.Add(new TextBlock
                {
                    Text = $"其余 {unchanged} 本没有变化",
                    FontSize = 11,
                    Foreground = Res("TextTertiary"),
                    Margin = new Thickness(8, 4, 8, 2)
                });
            }
            else if (change.Notes.Count == 0 && (change.ImagesChanged > 0 || change.OtherFilesChanged > 0))
            {
                detailPanel.Children.Add(BackupHint("这份快照里笔记本身没变，差在图片或结构文件；要回到那一刻请用下面的整库还原。", 11.5));
            }

            void UpdateRestoreButton()
            {
                var picked = checks.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
                if (picked.Count == 0)
                {
                    SetButtonEnabled(restoreBtn, false);
                    restoreBtn.Content = "勾选要还原的笔记";
                    return;
                }

                var deletedPicked = 0;
                foreach (var id in picked)
                {
                    var kind = change.Notes.FirstOrDefault(x => string.Equals(x.NoteId, id, StringComparison.OrdinalIgnoreCase))?.Kind;
                    if (kind == NoteChangeKind.Deleted) deletedPicked++;
                }

                SetButtonEnabled(restoreBtn, true);
                restoreBtn.Content = deletedPicked == picked.Count
                    ? $"找回选中的 {picked.Count} 本"
                    : deletedPicked > 0
                        ? $"还原选中的 {picked.Count} 本（含找回）"
                        : $"还原选中的 {picked.Count} 本";
            }

            UpdateRestoreButton();

            restoreBtn.Click += async (_, _) =>
            {
                var picked = checks.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
                if (picked.Count == 0) return;
                dialog.Hide();
                var label = picked.Count == 1 ? $"《{titles.GetValueOrDefault(picked[0], picked[0])}》" : $"选中的 {picked.Count} 本";
                await RestoreSnapshotWithFeedbackAsync(item.Store!, manifest, picked, whole: false, label);
            };

            detailPanel.Children.Add(restoreBtn);

            if (change.HasChanges)
                AddWholeRestoreLink(item, change);

            detailPanel.Children.Add(new TextBlock
            {
                Text = "还原前会自动把当前版本存入本机时间线，随时能切回。",
                FontSize = 11,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 4, 8, 8)
            });
        }

        // ---------- 还原流程 ----------
        async Task ConfirmAndRestoreWholeAsync(BackupItem item, SnapshotChange? change)
        {
            var manifest = item.Manifest!;
            var hasPdf = manifest.Entries.Any(e => e.Path.StartsWith("pdfs/", StringComparison.OrdinalIgnoreCase));

            var lines = new List<string>();
            if (change is not null)
            {
                if (change.NotesModified > 0) lines.Add($"· 改回当时内容的笔记：{change.NotesModified} 本");
                if (change.NotesDeleted > 0) lines.Add($"· 找回当时还在、现在没有的笔记：{change.NotesDeleted} 本");
                if (change.NotesAdded > 0) lines.Add($"· 移除快照里还没有的新笔记：{change.NotesAdded} 本");
                if (change.ImagesChanged > 0) lines.Add($"· 图片按该时刻对齐：{change.ImagesChanged} 张不同");
                if (change.OtherFilesChanged > 0) lines.Add($"· 结构 / 名单 / 报告等文件：{change.OtherFilesChanged} 处不同");
            }
            if (lines.Count == 0) lines.Add("· 这份快照与现在的库相同，执行后不会有可见变化");

            var impact = string.Join("\n", lines)
                + "\n"
                + (hasPdf ? "· PDF 原件：按该时刻补回（不删本机已有的）" : "· PDF 原件：不动")
                + "\n· 试卷原件：" + (manifest.Entries.Any(e => e.Path.StartsWith("exampdfs/", StringComparison.OrdinalIgnoreCase))
                    ? "按该时刻对齐"
                    : "不动");

            var confirm = new FocusDialog
            {
                Title = $"整库还原到 {ClockText(item.Time)}？",
                Content = $"将用那一刻的数据覆盖当前库：\n{impact}\n\n"
                          + "还原前会先把现在的整库存成一份快照（本机时间线 + 备份库，如可用），失败会自动回滚，选错了随时能回来。",
                PrimaryButtonText = "整库还原",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                Danger = true,
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(confirm);
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            dialog.Hide();
            await RestoreSnapshotWithFeedbackAsync(item.Store!, manifest, null, whole: true, null);
        }

        // 生命周期：把结果反馈出来（弹窗已关，用消息框 / 加载遮罩）
        async Task RestoreSnapshotWithFeedbackAsync(
            BackupStore store, SnapshotManifest manifest, IReadOnlyCollection<string>? noteIds,
            bool whole, string? singleLabel)
        {
            ShowLoading("正在还原…");
            try
            {
                await RestoreSnapshotCoreAsync(store, manifest, noteIds, whole, singleLabel);
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("还原失败", ex.Message);
            }
            finally
            {
                HideLoading();
            }
        }

        // ---------- 刷新 ----------
        void ShowToast(string text)
        {
            restoreToast.Text = text;
            restoreToast.Visibility = Visibility.Visible;
        }

        void SetToast(string text)
        {
            settingsToast.Text = text;
            restoreToast.Text = text;
            restoreToast.Visibility = Visibility.Visible;
        }

        async Task RefreshAllAsync(string? selectKey = null)
        {
            lists = await Task.Run(() => LoadBackupLists(libRoot));
            selected = selectKey is not null
                ? lists.Items.FirstOrDefault(x => x.Key == selectKey)
                : lists.Items.FirstOrDefault(x => x.Key == selected?.Key) ?? lists.Items.FirstOrDefault();

            RenderList();
            RefreshHealth();
            RefreshSettings();
            await RenderDetailAsync();
        }

        void RefreshAll()
        {
            _ = RefreshAllAsync();
        }
        refreshAllLater = RefreshAll;

        // ---------- 按钮行为 ----------
        backupButton.Click += async (_, _) =>
        {
            if (!backupButton.IsEnabled) return;
            await RunManualBackupAsync(backupButton);
        };
        settingsBackupBtn.Click += async (_, _) =>
        {
            if (!settingsBackupBtn.IsEnabled) return;
            await RunManualBackupAsync(settingsBackupBtn);
        };

        verifyButton.Click += async (_, _) => await RunVerifyAsync(verifyButton);
        settingsVerifyBtn.Click += async (_, _) => await RunVerifyAsync(settingsVerifyBtn);

        exportBtn.Click += async (_, _) =>
        {
            await ExportPortableAsync(exportBtn);
        };

        useSyncLink.Click += (_, _) =>
        {
            var sync = BackupService.DetectNetdiskSyncDir();
            if (sync is null) return;
            AppSettings.SetBackupDir(Path.Combine(sync, "焦点笔记备份"));
            RefreshAll();
            SetToast("备份位置已切到同步空间：" + Path.Combine(sync, "焦点笔记备份"));
        };

        changeDirButton.Click += async (_, _) =>
        {
            dialog.Hide();

            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                AppSettings.SetBackupDir(folder.Path);
                BackupRepoService.Instance.LoadStateFromDisk();
            }

            await Task.Delay(60);
            await ShowBackupDialogAsync();
        };

        searchBox.TextChanged += (_, _) =>
        {
            search = searchBox.Text ?? "";
            RenderList();
        };

        // ---------- 组装 ----------
        async Task RunManualBackupAsync(Button trigger)
        {
            SetButtonEnabled(trigger, false);
            SetButtonEnabled(backupButton, false);
            SetButtonEnabled(settingsBackupBtn, false);
            var original = trigger.Content;
            trigger.Content = "正在备份…";
            SetToast("正在备份：只写入有变化的文件（PDF 只首次上传）…");

            var progress = new Progress<string>(msg =>
            {
                restoreToast.Text = msg;
                restoreToast.Visibility = Visibility.Visible;
                settingsToast.Text = msg;
            });

            try
            {
                var manifest = await BackupRepoService.Instance.BackupNowAsync(progress);
                await RefreshAllAsync(selectKey: "repo:" + manifest.Id);
                SetToast($"已备份：{manifest.Entries.Count} 个文件 · {ClockText(manifest.CreatedAt.LocalDateTime)}（只写入变化的部分）");
            }
            catch (Exception ex)
            {
                SetToast("备份失败：" + ex.Message);
            }
            finally
            {
                trigger.Content = original;
                SetButtonEnabled(trigger, true);
                SetButtonEnabled(backupButton, true);
                SetButtonEnabled(settingsBackupBtn, true);
            }
        }

        async Task RunVerifyAsync(Button trigger)
        {
            var target = lists.RepoStore?.Latest() ?? lists.TimelineStore?.Latest();
            if (target is null)
            {
                SetToast("还没有可校验的快照。");
                return;
            }
            var store = lists.RepoStore?.Latest() is not null ? lists.RepoStore! : lists.TimelineStore!;

            SetButtonEnabled(trigger, false);
            SetToast($"正在校验 {target.Id}（逐文件核对 SHA-256）…");
            try
            {
                var report = await Task.Run(() => store.Verify(target.Id));
                AppSettings.SetBackupVerify(target.Id, report.Summary);
                var details = report.Ok
                    ? $"校验通过：{report.Entries} 个文件 · {report.Objects} 个对象 · {FormatBytes(report.Bytes)}（逐文件核对 SHA-256）"
                    : $"校验未通过：缺失 {report.Missing.Count} 个、损坏 {report.Corrupt.Count} 个对象"
                      + (report.Missing.Count > 0 ? "\n缺失：" + string.Join("、", report.Missing.Take(4)) : "")
                      + (report.Corrupt.Count > 0 ? "\n损坏：" + string.Join("、", report.Corrupt.Take(4)) : "");
                SetToast(details);
                RefreshHealth();
                RefreshSettings();
                await RenderDetailAsync();
            }
            catch (Exception ex)
            {
                SetToast("校验失败：" + ex.Message);
            }
            finally
            {
                SetButtonEnabled(trigger, true);
            }
        }

        async Task ExportPortableAsync(Button trigger)
        {
            var snapshot = lists.RepoStore?.Latest() ?? lists.TimelineStore?.Latest();
            if (snapshot is null)
            {
                SetToast("还没有可导出的快照，先点「立即备份」。");
                return;
            }
            var store = lists.RepoStore?.Latest() is not null ? lists.RepoStore! : lists.TimelineStore!;

            dialog.Hide();
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var folder = await picker.PickSingleFolderAsync();

            if (folder is null)
            {
                await Task.Delay(60);
                await ShowBackupDialogAsync();
                return;
            }

            var name = $"焦点笔记-便携备份-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
            var path = Path.Combine(folder.Path, name);

            ShowLoading("正在导出便携备份…");
            try
            {
                var progress = new Progress<string>(p => ShowLoading(p));
                await Task.Run(() => store.ExportPortableZip(snapshot.Id, path, progress));
                var size = new FileInfo(path).Length;
                HideLoading();
                await ShowMessageAsync("导出完成",
                    $"已导出到：\n{path}\n（{FormatBytes(size)} · {snapshot.Entries.Count} 个文件）\n\n"
                    + "这个 zip 可以拷到 U 盘、归档，或给还不会读新备份库的旧版本用。");
            }
            catch (Exception ex)
            {
                HideLoading();
                await ShowMessageAsync("导出失败", ex.Message);
            }

            await Task.Delay(60);
            await ShowBackupDialogAsync();
        }

        // ---------- 打开 ----------
        await RefreshAllAsync();

        var rootGrid = new Grid { Width = panelW, Height = panelH };
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rootGrid.Children.Add(rail);
        Grid.SetColumn(restorePage, 1);
        rootGrid.Children.Add(restorePage);
        Grid.SetColumn(settingsPage, 1);
        rootGrid.Children.Add(settingsPage);
        restorePage.Margin = new Thickness(14, 12, 12, 8);
        settingsPage.Margin = new Thickness(14, 12, 6, 8);

        ApplyTab();
        UpdateFilterVisuals();

        dialog = new FocusDialog
        {
            Title = "备份与还原",
            Subtitle = "本机时间线自动记，备份库管换机",
            Content = rootGrid,
            CloseButtonText = "关闭",
            QuickPanel = true,
            CompactBadge = "自动记 · 随时回退",
            StripExplanations = false,   // 面板里的说明句（保留策略、同步空间提示等）要留着
            XamlRoot = Root.XamlRoot
        };
        dialog.Resources["ContentDialogMaxWidth"] = 880.0;
        dialog.Resources["ContentDialogMinWidth"] = 400.0;

        Action refreshFromService = () =>
        {
            if (!ReferenceEquals(FocusDialog.Top, dialog)) return;
            RefreshHealth();
            RefreshSettings();
        };
        BackupPanelRefresh = refreshFromService;

        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(BackupPanelRefresh, refreshFromService))
                BackupPanelRefresh = null;
        };

        StyleDialog(dialog);
        await dialog.ShowAsync();
    }

    // ==================== 还原核心 ====================

    /// <summary>
    /// 把库重载到界面：还原之后必须重读索引、名单、课件、试卷与字形记忆，
    /// 否则界面还挂着还原前的旧数据（沿用老 <c>RestoreFromBackupAsync</c> 的重载清单）。
    /// </summary>
    private void ReloadLibraryAfterRestore(bool whole)
    {
        NoteLibrary.Current.Load(seedIfEmpty: false);
        RosterStore.Load();
        CoursewareStore.Invalidate();
        ExamStore.Load();
        _examRoundId = "";
        _examTermId = "";
        _examThumbs.Clear();
        try { AnalysisPaperStore.Invalidate(); } catch { }
        try { PersonalGlyphs.Load(force: true); } catch { }
        RefreshLibraryUi();
    }

    /// <summary>
    /// 新快照还原（整库或指定若干本）：先 flush + 打点，再关会话、写盘；
    /// 写盘失败自动用刚打的快照回滚；成功后重载界面并报告结果。
    /// </summary>
    private async Task RestoreSnapshotCoreAsync(
        BackupStore store, SnapshotManifest manifest, IReadOnlyCollection<string>? noteIds,
        bool whole, string? singleLabel)
    {
        var libRoot = NoteLibrary.Current.RootDir;

        // 1) 先把打开的会话落盘（打点要包含刚写的字）
        try { await FlushAllSessionsOnUiAsync(); } catch { }

        // 2) 打点：当前状态先存进本机时间线；打点失败就不动数据
        var safety = await TimelineService.Instance.SnapshotNowAsync("before-restore", flush: true);
        if (safety is null)
            throw new InvalidOperationException("没能把当前状态存入本机时间线（磁盘不可写 / 空间不足），为避免丢数据已取消还原。");

        // 整库还原时备份库里也留一份手动快照（best-effort）
        if (whole && !BackupService.SameDir(store.Root, TimelineService.RootDir))
        {
            try
            {
                await Task.Run(() =>
                {
                    var s = BackupStore.Open(store.Root, createIfMissing: true);
                    if (s is null) return;
                    s.CreateSnapshot(libRoot, BackupScope.Repo(AppSettings.BackupWithPdf), "manual");
                    BackupRepoService.ApplyRetention(s);
                });
            }
            catch (Exception ex) { InkProbe.Log("RESTORE before-snapshot-fail " + ex.Message); }
        }

        // 3) 关会话（整库：全部关掉；单本：只关要还原的那几本）
        var ids = noteIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var session in _sessions.ToList())
        {
            if (!whole && ids is not null && !ids.Contains(session.Entry.Id)) continue;
            try { await CloseSessionAsync(session); } catch { }
        }

        if (whole) ShowHome();

        // 4) 还原（后台）
        var selection = new RestoreSelection { WholeLibrary = whole, NoteIds = noteIds ?? [] };
        RestoreReport report;
        try
        {
            report = await Task.Run(() => store.Restore(libRoot, manifest.Id, selection));
        }
        catch (Exception ex)
        {
            InkProbe.Log("RESTORE2 fail " + ex);
            var rollback = "";
            try
            {
                var tl = BackupStore.Open(TimelineService.RootDir, createIfMissing: false);
                if (tl is not null)
                {
                    await Task.Run(() => tl.Restore(libRoot, safety.Id, new RestoreSelection { WholeLibrary = true }));
                    rollback = "已自动回滚到还原前的状态。";
                }
                else rollback = "找不到本机时间线，无法自动回滚。";
            }
            catch (Exception rex)
            {
                rollback = $"自动回滚也失败了（{rex.Message}）。还原前的状态在本机时间线快照 {safety.Id} 里，可在「还原」里选它整库还原。";
            }
            try { ReloadLibraryAfterRestore(whole); } catch { }
            throw new InvalidOperationException(ex.Message + "\n\n" + rollback);
        }

        // 5) 重载库与界面
        ReloadLibraryAfterRestore(whole);

        // 6) 反馈
        var tips = new List<string>();
        var when = ClockText(manifest.CreatedAt.LocalDateTime);
        string head;
        if (whole)
        {
            head = $"已整库还原到 {when}：还原 {report.NotesRestored} 本笔记、{report.ImagesRestored} 张图片"
                   + (report.NotesRemoved > 0 ? $"，移除 {report.NotesRemoved} 本快照里没有的笔记" : "") + "。";
        }
        else
        {
            head = $"已还原 {singleLabel ?? (report.NotesRestored + " 本笔记")}"
                   + (report.ImagesRestored > 0 ? $"（含 {report.ImagesRestored} 张图片）" : "") + "。";
        }
        tips.Add($"还原前的状态已存入本机时间线（{ClockText(safety.CreatedAt.LocalDateTime)}），随时能切回。");

        if (report.MissingPdf.Count > 0)
        {
            var names = string.Join("、", report.MissingPdf.Take(5));
            var more = report.MissingPdf.Count > 5 ? " 等" : "";
            tips.Add($"有 {report.MissingPdf.Count} 个 PDF 原件不在这台机器上（{names}{more}），这些笔记打开后会缺底图；重新导入同一份 PDF 就能和笔迹对上。");
        }

        // 让面板下次打开时默认选中刚还原出来的这份
        _lastRestoredRepoId = store.Root;

        InkProbe.Log($"RESTORE2 ok whole={whole} notes={report.NotesRestored} images={report.ImagesRestored} "
                     + $"removed={report.NotesRemoved} missingPdf={report.MissingPdf.Count} snapshot={manifest.Id}");

        await ShowMessageAsync(whole ? "整库还原完成" : "还原完成", head + "\n\n" + string.Join("\n\n", tips));
    }

    private string _lastRestoredRepoId = "";

    // ==================== 历史版本（单本） ====================

    private sealed class NoteVersion
    {
        public string? Hash { get; init; }
        public DateTimeOffset Newest { get; init; }
        public DateTimeOffset Oldest { get; set; }
        public BackupStore Store { get; init; } = null!;
        public SnapshotManifest Snap { get; init; } = null!;
    }

    private static string Sha256FileHex(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>笔记卡片「⋯ → 历史版本…」：同一套版本浏览器，只筛这一本。</summary>
    private async Task ShowNoteHistoryAsync(NoteEntry entry)
    {
        try
        {
            var noteId = entry.Id;
            var currentPath = Path.Combine(NoteLibrary.Current.NotesDir, noteId + ".fnote");
            var currentHash = File.Exists(currentPath) ? await Task.Run(() => Sha256FileHex(currentPath)) : "";
            var tlRoot = TimelineService.RootDir;

            var scan = await Task.Run(() =>
            {
                var collected = new List<(DateTimeOffset Time, BackupStore Store, SnapshotManifest Snap, string? Hash)>();
                foreach (var (root, _) in new[]
                         {
                             (tlRoot, "timeline"),
                             (AppSettings.EffectiveBackupDir, "repo")
                         })
                {
                    var st = BackupStore.Open(root, createIfMissing: false);
                    if (st is null) continue;
                    foreach (var m in st.List())
                    {
                        var e = m.Entries.FirstOrDefault(x =>
                            string.Equals(x.Path, "notes/" + noteId + ".fnote", StringComparison.OrdinalIgnoreCase));
                        collected.Add((m.CreatedAt, st, m, e?.Hash));
                    }
                }
                return collected.OrderByDescending(x => x.Time).ToList();
            });

            var versions = new List<NoteVersion>();
            foreach (var s in scan)
            {
                if (versions.Count > 0 && versions[^1].Hash == s.Hash)
                {
                    versions[^1].Oldest = s.Time;
                    continue;
                }
                versions.Add(new NoteVersion
                {
                    Hash = s.Hash, Newest = s.Time, Oldest = s.Time, Store = s.Store, Snap = s.Snap
                });
            }

            var stack = new StackPanel
            {
                Spacing = 6,
                Width = Math.Min(540, Math.Max(320, (Root.ActualWidth > 0 ? Root.ActualWidth : 900) - 120))
            };
            FocusDialog dialog = null!;
            if (versions.Count == 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "时间线和备份库里还没有这本笔记的历史快照。\n写完一本后安静约 2 分钟，本机时间线会自动记下第一份。",
                    FontSize = 12.5,
                    Foreground = Res("TextSecondary"),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            for (var i = 0; i < versions.Count; i++)
            {
                var v = versions[i];
                var isCurrent = v.Hash is not null && string.Equals(v.Hash, currentHash, StringComparison.OrdinalIgnoreCase);
                var isFirst = i == 0;

                var timeText = v.Oldest == v.Newest
                    ? ClockText(v.Newest.LocalDateTime)
                    : $"{v.Newest.LocalDateTime:MM-dd HH:mm} → {ClockText(v.Oldest.LocalDateTime)}";
                if (isFirst && v.Oldest == v.Newest) timeText = ClockText(v.Newest.LocalDateTime);

                var source = BackupService.SameDir(v.Store.Root, tlRoot) ? "本机时间线" : "备份库";

                var titleText = new TextBlock
                {
                    Text = timeText,
                    FontSize = 12.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Res("TextPrimary")
                };
                var metaText = new TextBlock
                {
                    Text = v.Hash is null
                        ? $"{source} · 当时还没有这本笔记"
                        : $"{source} · 快照 {v.Snap.Id}",
                    FontSize = 11,
                    Foreground = Res("TextTertiary"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var texts = new StackPanel { Spacing = 1 };
                texts.Children.Add(titleText);
                texts.Children.Add(metaText);

                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(texts);

                FrameworkElement right;
                if (v.Hash is null)
                {
                    var badge = BackupPill("当时还没有", "HoverBg", "TextTertiary");
                    badge.VerticalAlignment = VerticalAlignment.Center;
                    right = badge;
                }
                else if (isCurrent)
                {
                    var badge = BackupPill("当前版本", "OkSoftBg", "OkSoftText");
                    badge.VerticalAlignment = VerticalAlignment.Center;
                    right = badge;
                }
                else
                {
                    var btn = BackupButton(isFirst ? "还原这一版" : "回到这一版", "secondary");
                    btn.Click += async (_, _) =>
                    {
                        dialog.Hide();
                        ShowLoading("正在还原…");
                        try
                        {
                            await RestoreSnapshotCoreAsync(v.Store, v.Snap, [noteId], whole: false, $"《{entry.Title}》");
                        }
                        catch (Exception ex)
                        {
                            await ShowMessageAsync("还原失败", ex.Message);
                        }
                        finally
                        {
                            HideLoading();
                        }
                    };
                    right = btn;
                }
                Grid.SetColumn(right, 1);
                row.Children.Add(right);

                stack.Children.Add(new Border
                {
                    Background = Res("HoverBg"),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(11, 8, 9, 8),
                    Child = row
                });
            }

            stack.Children.Add(new TextBlock
            {
                Text = "还原前会自动把当前版本存入本机时间线，随时能切回。",
                FontSize = 11,
                Foreground = Res("TextTertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 0, 0)
            });

            var scroll = new ScrollViewer
            {
                Content = stack,
                MaxHeight = Math.Clamp(Root.ActualHeight - 300, 220, 460),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            dialog = new FocusDialog
            {
                Title = $"《{entry.Title}》· 历史版本",
                Subtitle = "只筛这一本；改过、误删都能从这里找回来",
                Content = scroll,
                CloseButtonText = "关闭",
                QuickPanel = true,
                StripExplanations = false,
                XamlRoot = Root.XamlRoot
            };
            dialog.Resources["ContentDialogMaxWidth"] = 640.0;
            StyleDialog(dialog);
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("历史版本打不开", ex.Message);
        }
    }

    private async void OnHistoryRequested(NoteEntry entry)
    {
        await ShowNoteHistoryAsync(entry);
    }

    // ==================== 自检探针 ====================

    public async Task TimelineProbeForTestAsync()
    {
        try
        {
            var log = await BackupDiagnostics.TimelineProbeAsync();
            foreach (var line in log) InkProbe.Log(line);
            var pass = log.Any(l => l.Contains("result=PASS"));
            Title = $"PROBE timeline {(pass ? "PASS" : "FAIL")}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("TIMELINE-PROBE fail " + ex);
        }
    }

    public async Task RepoProbeForTestAsync()
    {
        try
        {
            var log = await BackupDiagnostics.RepoProbeAsync();
            foreach (var line in log) InkProbe.Log(line);
            var pass = log.Any(l => l.Contains("result=PASS"));
            Title = $"PROBE repo {(pass ? "PASS" : "FAIL")}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("REPO-PROBE fail " + ex);
        }
    }

    public async Task RestoreProbe2ForTestAsync()
    {
        try
        {
            var log = await BackupDiagnostics.RestoreProbe2Async();
            foreach (var line in log) InkProbe.Log(line);
            var pass = log.Any(l => l.Contains("result=PASS"));
            Title = $"PROBE restore2 {(pass ? "PASS" : "FAIL")}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("RESTORE2-PROBE fail " + ex);
        }
        finally
        {
            await Task.CompletedTask;
        }
    }

    /// <summary>自检：把新的备份与还原面板打开，数一遍控件，确认界面真的建出来了。</summary>
    public async Task ShowBackupDialogForTestAsync()
    {
        InkProbe.Log("BACKUP-CENTER open");
        try
        {
            _ = ShowBackupDialogAsync();
            await Task.Delay(1200);

            var panel = FocusDialog.Top?.Card;
            if (panel is null)
            {
                InkProbe.Log("BACKUP-CENTER no-panel");
                return;
            }

            var texts = new List<string>();
            var buttons = 0;
            var checks = 0;
            Walk(panel, texts, ref buttons, ref checks);

            var shown = string.Join(" / ", texts.Take(30));
            var fit = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "card={0:0}x{1:0} host={2:0}x{3:0} fits={4}",
                panel.ActualWidth, panel.ActualHeight, Root.ActualWidth, Root.ActualHeight,
                panel.ActualWidth <= Root.ActualWidth + 1 && panel.ActualHeight <= Root.ActualHeight + 1);
            InkProbe.Log($"BACKUP-CENTER ok buttons={buttons} checks={checks} texts={texts.Count} {fit} : {shown}");
            Title = $"PROBE center buttons={buttons} texts={texts.Count}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("BACKUP-CENTER fail " + ex);
        }
    }
}
