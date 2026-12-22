using FocusNote.Services;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;

namespace FocusNote;

/// <summary>
/// 在线更新（1.2.0）的界面部分：
/// 每次启动静默查一次 GitHub Release；设置 → 关于里也能手动查。
/// 网络不通、仓库没配、没有新版本，都安静返回，不打扰离线使用的朋友。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>启动后延迟几秒调用；每次启动都查。跳过/稍后提醒在下面单独处理。</summary>
    public async Task CheckUpdateOnStartupAsync()
    {
        if (Packaging.IsPackaged)
        {
            InkProbe.Log("UPDATE-CHECK skip packaged (store managed)");
            return;
        }

        if (!GitHubUpdater.IsConfigured) return;

        // 记下检查时间（诊断用）；不再用 20 小时节流，否则新版本刚发布后
        // 用户下次打开软件会直接跳过检查。
        AppSettings.MarkUpdateChecked();
        await CheckForUpdateAsync(manual: false);
    }

    /// <summary>设置页「检查更新」按钮走这里，始终真查并给出结果提示。</summary>
    private async Task CheckForUpdateAsync(bool manual)
    {
        if (Packaging.IsPackaged)
        {
            if (manual) await ShowStoreUpdateDialogAsync();
            return;
        }

        UpdateInfo? info = null;
        try { info = await GitHubUpdater.CheckAsync(); }
        catch (Exception ex) { InkProbe.Log($"UPDATE-CHECK 失败 {ex.GetType().Name}"); }

        InkProbe.Log($"UPDATE-CHECK manual={manual} repo={GitHubUpdater.Repo} "
                     + $"found={info?.Version ?? "none"} cur={GitHubUpdater.CurrentVersion}");

        if (info is null)
        {
            if (manual) await ShowNoUpdateDialogAsync();
            return;
        }

        if (!manual && AppSettings.SkippedUpdate == info.Version) return;
        if (!manual
            && AppSettings.SnoozedUpdateVersion == info.Version
            && DateTime.TryParse(AppSettings.SnoozedUpdateUntilUtc,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var snoozeUntil)
            && DateTime.UtcNow < snoozeUntil)
            return;

        await ShowUpdateFoundDialogAsync(info);
    }

    private async Task ShowUpdateFoundDialogAsync(UpdateInfo info)
    {
        var mb = info.Size > 0 ? info.Size / 1024.0 / 1024.0 : 0;
        var body = new StackPanel { Spacing = 12, Width = 426 };

        var noteList = new StackPanel { Spacing = 7 };
        var lines = (info.Notes ?? "")
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().TrimStart('-', '·', '*', ' '))
            .Where(l => l.Length > 0)
            .Take(12)
            .ToList();
        if (lines.Count == 0) lines.Add("常规更新与问题修复");
        foreach (var line in lines)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(new FontIcon
            {
                Glyph = "\uF28E",
                FontFamily = IconFace,
                FontSize = 13,
                Foreground = Res("OkSoftText"),
                VerticalAlignment = VerticalAlignment.Top
            });
            row.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 12,
                Foreground = Res("TextSecondary"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 370
            });
            noteList.Children.Add(row);
        }
        var releaseBox = new StackPanel { Spacing = 8 };
        releaseBox.Children.Add(new TextBlock
        {
            Text = $"{info.Version} 更新内容",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextSecondary")
        });
        releaseBox.Children.Add(new ScrollViewer
        {
            Content = noteList,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        body.Children.Add(new Border
        {
            Padding = new Thickness(12, 12, 14, 12),
            CornerRadius = new CornerRadius(12),
            Background = Res("HoverBg"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            Child = releaseBox
        });

        var meta = new TextBlock
        {
            Text = $"当前版本 {GitHubUpdater.CurrentVersion}"
                   + (mb > 0 ? $" · 安装包 {mb:F0} MB" : "")
                   + " · 已适配 Windows 11",
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        body.Children.Add(meta);

        var infoRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        infoRow.Children.Add(new TextBlock
        {
            Text = "ⓘ",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = Res("Accent"),
            VerticalAlignment = VerticalAlignment.Top
        });
        infoRow.Children.Add(new TextBlock
        {
            Text = "更新不会影响已有笔记、封面与设置，更新完成后自动重启。",
            FontSize = 12,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 368
        });
        body.Children.Add(new Border
        {
            Padding = new Thickness(11, 10, 11, 10),
            CornerRadius = new CornerRadius(11),
            Background = Res("AccentFaint"),
            Child = infoRow
        });

        var dlg = new FocusDialog
        {
            Title = $"发现新版本 {info.Version}",
            Subtitle = mb > 0 ? $"一项 {mb:F0} MB 的常规更新" : "一项常规更新",
            Content = body,
            PrimaryButtonText = "立即更新",
            PrimaryButtonIcon = "\uF151",
            SecondaryButtonText = "跳过此版",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            OverInk = true,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dlg);

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await DownloadAndInstallAsync(info);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            AppSettings.SkipUpdate(info.Version);
        }
        else
        {
            // 稍后：同一版本 6 小时内不再重复弹，避免用户一重启就被打扰
            AppSettings.SnoozeUpdate(info.Version, TimeSpan.FromHours(6));
        }
    }

    private async Task DownloadAndInstallAsync(UpdateInfo info)
    {
        var text = new TextBlock
        {
            Text = "正在下载 " + info.Version,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var percentText = new TextBlock
        {
            Text = "0%",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("AccentDeep"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(text);
        Grid.SetColumn(percentText, 1);
        head.Children.Add(percentText);

        var bar = new ProgressBar
        {
            MinWidth = 0,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 8,
            Foreground = Res("Accent"),
            Background = Res("HoverBg"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var statusHint = new TextBlock
        {
            Text = "已下载 0 MB · 约 18 秒",
            FontSize = 11.5,
            Foreground = Res("TextTertiary")
        };
        var infoRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        infoRow.Children.Add(new TextBlock
        {
            Text = "ⓘ",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = Res("Accent"),
            VerticalAlignment = VerticalAlignment.Top
        });
        infoRow.Children.Add(new TextBlock
        {
            Text = "下载在后台进行，期间可以继续使用当前版本的笔记。",
            FontSize = 12,
            Foreground = Res("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 368
        });

        var body = new StackPanel { Spacing = 10, Width = 426 };
        body.Children.Add(head);
        body.Children.Add(bar);
        body.Children.Add(statusHint);
        body.Children.Add(new Border
        {
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(11, 10, 11, 10),
            CornerRadius = new CornerRadius(11),
            Background = Res("AccentFaint"),
            Child = infoRow
        });

        var dlg = new FocusDialog
        {
            Title = "正在下载更新",
            Subtitle = "请保持网络连接，下载完成后会自动提示重启",
            Content = body,
            FooterHint = "下载中…",
            CloseButtonText = "取消下载",
            OverInk = true,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dlg);

        var clock = Stopwatch.StartNew();
        var progress = new Progress<double>(p =>
        {
            var percent = p * 100;
            bar.Value = percent;
            var seconds = clock.Elapsed.TotalSeconds;
            percentText.Text = $"{percent:F0}%";
            if (seconds > 0.5 && info.Size > 0)
            {
                var speedKb = p * info.Size / 1024.0 / seconds;
                statusHint.Text = $"已下载 {p * info.Size / 1024.0 / 1024.0:F1} MB / {info.Size / 1024.0 / 1024.0:F0} MB · {speedKb:F0} KB/s";
                text.Text = $"正在下载 {info.Version}";
            }
            else
            {
                statusHint.Text = $"已下载 {percent:F0}%";
            }
        });

        var downloading = dlg.ShowAsync();
        try
        {
            var path = await GitHubUpdater.DownloadAsync(info, progress);
            dlg.Hide();
            try { await downloading; } catch { /* Hide 会让 ShowAsync 提前结束 */ }

            GitHubUpdater.LaunchInstaller(path);
            // 安装程序带 /CLOSEAPPLICATIONS，自己退出免得占用文件；装完会按 [Run] 拉起来
            Application.Current.Exit();
        }
        catch (Exception ex)
        {
            dlg.Hide();
            try { await downloading; } catch { }
            InkProbe.Log($"UPDATE-DOWNLOAD 失败 {ex.GetType().Name} {ex.Message}");

            var fail = new FocusDialog
            {
                Title = "下载失败",
                Content = new TextBlock
                {
                    Text = "没能下载安装包，请检查网络后重试。也可以到 GitHub Release 页面手动下载。\n"
                           + ex.Message,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12.5,
                    Foreground = Res("TextSecondary")
                },
                CloseButtonText = "知道了",
                XamlRoot = Root.XamlRoot
            };
            StyleDialog(fail);
            await fail.ShowAsync();
        }
    }

    private async Task ShowNoUpdateDialogAsync()
    {
        var dlg = new FocusDialog
        {
            Title = "检查更新",
            Content = new TextBlock
            {
                Text = GitHubUpdater.IsConfigured
                    ? "当前已是最新版本。"
                    : "这个版本没有配置在线更新源。\n\n想开启的话，用记事本打开安装目录里的 update-config.json，把 manifestUrl 填成以 https:// 开头的更新清单网址（推荐，可放腾讯云 COS / 阿里云 OSS），重启软件即可。也可以填 repo 走 GitHub。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Foreground = Res("TextSecondary")
            },
            CloseButtonText = "好",
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dlg);
        await dlg.ShowAsync();
    }

    /// <summary>商店版点「检查更新」时的说明：更新只走 Microsoft Store。</summary>
    private async Task ShowStoreUpdateDialogAsync()
    {
        var dlg = new FocusDialog
        {
            Title = "检查更新",
            Content = new TextBlock
            {
                Text = "当前是 Microsoft Store 商店版，更新由商店自动完成，不会从外部仓库下载安装包。\n\n"
                       + "想确认是否有新版本，打开 Microsoft Store →「库」→「获取更新」即可。\n"
                       + "商店版和普通安装版的数据相互独立，商店更新不会改动你的笔记。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Foreground = Res("TextSecondary")
            },
            CloseButtonText = "好",
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dlg);
        await dlg.ShowAsync();
    }

    /// <summary>自检：不联网验证版本解析、比较和安装包挑选逻辑。</summary>
    public void UpdateProbeForTest()
    {
        const string fixture = """
            {"tag_name":"v99.0.0","body":"测试更新说明\n第二行","assets":[
              {"name":"source.zip","browser_download_url":"https://example.invalid/src.zip","size":1},
              {"name":"焦点笔记-Setup-99.0.0.exe","browser_download_url":"https://example.invalid/setup.exe","size":12345678}
            ]}
            """;

        var newer = GitHubUpdater.ParseLatest(fixture, GitHubUpdater.CurrentVersion);
        var older = GitHubUpdater.ParseLatest(
            fixture.Replace("99.0.0", "0.0.1"), GitHubUpdater.CurrentVersion);
        var noExe = GitHubUpdater.ParseLatest(
            fixture.Replace(".exe", ".msi"), GitHubUpdater.CurrentVersion);

        const string manifest = """
            {"version":"99.0.0","url":"https://example.cos.myqcloud.com/焦点笔记-Setup-99.0.0.exe",
             "notes":"修了更新\n第二行","size":98765432,"sha256":"ABCDEF"}
            """;
        var mNew = GitHubUpdater.ParseManifest(manifest, GitHubUpdater.CurrentVersion);
        var mOld = GitHubUpdater.ParseManifest(
            manifest.Replace("99.0.0", "0.0.1"), GitHubUpdater.CurrentVersion);

        InkProbe.Log($"UPDATE-PROBE cur={GitHubUpdater.CurrentVersion} "
                     + $"packaged={Packaging.IsPackaged} "
                     + $"configured={GitHubUpdater.IsConfigured} source={GitHubUpdater.SourceName} "
                     + $"repo={GitHubUpdater.Repo} manifest={GitHubUpdater.ManifestUrl} "
                     + $"new={newer?.Version ?? "null"} urlOk={newer?.DownloadUrl.EndsWith("setup.exe")} "
                     + $"sizeOk={newer?.Size == 12345678} notesOk={newer?.Notes.Contains("第二行")} "
                     + $"oldSkipped={older is null} noExeSkipped={noExe is null} "
                     + $"manifestNew={mNew?.Version} manifestNotesOk={mNew?.Notes.Contains("第二行")} "
                     + $"manifestShaOk={mNew?.Sha256 == "ABCDEF"} manifestOldSkipped={mOld is null}");
    }

}
