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
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using StoredLayer = FocusNote.Services.NoteStore.StoredLayer;


namespace FocusNote;

public sealed partial class MainWindow
{
    // ==================== 自动保存 ====================

    /// <summary>
    /// 串行化 .fnote / index.json 的保存。定时保存、切标签保存、备份前 flush
    /// 可能同时请求；以前没有互斥，重入时 <c>Dirty.Clear()</c> 会吞掉新一轮的脏页。
    /// 锁只占住「序列化快照 + 等待写盘」，写盘本身在线程池，UI 线程在 await 期间可继续书写。
    /// </summary>
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>交给后台写盘的不可变快照：对象列表已在 UI 线程深拷贝，后台只读。</summary>
    private sealed record SaveSnapshot(
        string NoteId,
        List<byte[]?> Pages,
        List<List<StoredLayer>> Layers,
        List<List<TextObject>> Texts,
        List<List<ImageObject>> Images,
        List<List<TapeObject>> Tapes,
        List<List<PageBand>> Bands,
        List<PageMargin> Margins,
        List<string> MarginPapers,
        string IndexJson,
        long IndexGeneration);

    private static Task PersistSnapshotAsync(SaveSnapshot snapshot) => Task.Run(() =>
    {
        NoteStore.Save(snapshot.NoteId, snapshot.Pages, snapshot.Texts, snapshot.Images,
            snapshot.Layers, snapshot.Tapes, snapshot.Bands, snapshot.Margins, snapshot.MarginPapers);
        NoteLibrary.Current.SaveIndexSnapshot(snapshot.IndexJson, snapshot.IndexGeneration);
    });

    private void ScheduleSave()
    {
        if (_active is null) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async void SaveTimer_Tick(object? sender, object e)
    {
        _saveTimer.Stop();
        if (_busy || _active is null) return;

        try
        {
            await SaveActiveAsync();
        }
        catch (Exception ex)
        {
            // 落盘失败不打断书写，下次落笔会再试；但至少留下失败原因，别再完全静默。
            InkProbe.Log("SAVE timer fail " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private async Task SaveActiveAsync()
    {
        if (_active is null) return;
        var session = _active;

        await _saveGate.WaitAsync();
        try
        {
            // 激光笔迹是一次性的，绝不能写进存档
            FlushLaserStrokes();

            // 只序列化改过的页：整本都 dump 一遍在几十页时会明显卡手
            await FlushDirtyInkAsync(session);

            // PDF 的页数由文件固定，**绝不能按「写过字的页」裁剪**：一份 6 页的试卷
            // 只要一道批注都没写，保存后 PageCount 就变成 1，卡片、备份清单、缩略图
            // 全跟着少 5 页（打开时虽然会重新读 PDF 修正，但落盘的数据是错的）。
            // 每页纸型的真值在 PageView 上（页序会变，列表容易错位），落盘时才反推回来
            if (session.Doc is null)
            {
                session.Entry.PageCount = CountUsedPages(session);
                session.Entry.PagePapers = [.. session.Pages.Select(p => p.Paper)];
            }

            session.Entry.LastPage = session.PageIndex;
            session.Entry.UpdatedAt = DateTime.Now;

            // 手写笔记改过内容 → 首页缩略图作废，回首页时会重新生成。
            // 必须在序列化索引之前做：ThumbFile 置空要跟着 index.json 一起落盘。
            if (session.Doc is null) Services.NoteThumbRenderer.Invalidate(session.Entry);

            var (pages, layers, texts, images, tapes, bands, margins, marginPapers) = TrimForSave(session);
            var index = NoteLibrary.Current.CreateIndexSnapshot();
            var snapshot = new SaveSnapshot(
                session.Entry.Id, pages, layers, texts, images, tapes, bands,
                margins, marginPapers, index.Json, index.Generation);

            // 磁盘 IO 和 JSON 序列化都交给后台；UI 线程只等它完成，不在这里卡住。
            await PersistSnapshotAsync(snapshot);

            // 落盘成功 → 标记「有改动待备份 / 待打点」。后台服务到点会增量追加，不在这里直接打。
            BackupRepoService.Instance.MarkDirty();
            TimelineService.Instance.MarkDirty();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// 时间线 / 备份库打包前回调：把所有打开的会话先落盘，
    /// 保证快照里是最新内容（和「立即备份」按钮里那段 flush 同款）。
    /// </summary>
    private Task FlushAllSessionsForAutoBackup()
    {
        // 两个服务的“补跑”分支都可能在线程池续体上调用 FlushAll，而
        // SaveSessionAsync 会碰 InkStrokeContainer / ObservableCollection。
        // 统一回到 UI 线程执行，否则那些保存会在后台线程静默失败、备份包里缺最新内容。
        if (DispatcherQueue.HasThreadAccess) return FlushAllSessionsOnUiAsync();

        var done = new TaskCompletionSource();
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await FlushAllSessionsOnUiAsync();
                    done.TrySetResult();
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
            }))
        {
            done.TrySetException(new InvalidOperationException("UI 线程不可用，无法落盘打开的会话"));
        }

        return done.Task;
    }

    private async Task FlushAllSessionsOnUiAsync()
    {
        foreach (var session in _sessions.ToList())
        {
            try { await SaveSessionAsync(session); }
            catch (Exception ex) { InkProbe.Log("AUTOBACKUP flush-session-fail " + ex.Message); }
        }
    }

    /// <summary>备份 / 时间线状态变化时刷新面板（面板没开就什么都不做）。</summary>
    private void OnAutoBackupStateChanged()
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            BackupPanelRefresh?.Invoke();
        });
    }

    // ---- 商店上架：首启迁移向导 + 付费墙横幅 ----

    private bool _storeInitStarted;
    private InfoBar? _storeBanner;

    private async Task InitStoreFeaturesAsync()
    {
        if (_storeInitStarted) return;
        _storeInitStarted = true;

        // 1) 首启迁移向导：仅商店版（库被虚拟化）且检测到旧版安装库有数据时才问
        if (LibraryMigration.NeedsPrompt())
        {
            var dlg = new FocusDialog
            {
                Title = "发现旧版笔记库",
                Content = "检测到本地有旧版本留下的笔记库，要导入到当前应用吗？\n（导入后原数据保持不变，以后也能在设置里再次导入）",
                PrimaryButtonText = "导入",
                CloseButtonText = "暂不导入"
            };
            dlg.XamlRoot = Root.XamlRoot;
            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
            {
                LibraryMigration.Import();
                NoteLibrary.Current.Load(); // 重新加载索引，首页立即显示导入的笔记
            }
        }

        // 2) 付费墙：查授权；未购买时显示顶部横幅。非打包/查询失败一律按已购买（不骚扰用户）。
        //    统一走 LicenseGate，将来换授权源（授权码 / 自建账号）只改注册处，不用再翻散落的判定点。
        await LicenseGate.RefreshAsync();
        ShowOrHideStoreBanner();
        LicenseGate.StateChanged += ShowOrHideStoreBanner;
        // 授权态变化（试用→购买）后要重新配一次笔输入，否则画布还停在只读的禁笔状态
        LicenseGate.StateChanged += () => ApplyPagePenInput();

        // 3) 试用条款首启告知：商店政策要求「试用结束后限制访问用户创建的内容」必须提前说明。
        //    试用中与已过期的未购用户各看一次；官网免费版与已购用户不会被打扰。
        if (!LicenseGate.IsPaid && !AppSettings.TrialNoticeShown)
            await ShowTrialNoticeAsync();
    }

    /// <summary>
    /// 首次进入试用时把条款讲清楚（商店政策 10.8.4 的提前告知义务）。
    /// 只读态仍然可以导出，所以明确告诉用户「笔记不会锁、随时能带走」。
    /// </summary>
    private async Task ShowTrialNoticeAsync()
    {
        var intro = LicenseGate.IsExpired
            ? "当前为只读模式，请先了解规则：\n"
            : "试用期内全部功能都可以使用。\n\n请先了解试用结束后的规则：\n";

        var dlg = new FocusDialog
        {
            Title = LicenseGate.IsExpired ? "关于试用结束后的说明" : "开始 7 天免费试用",
            Content = intro
                    + "· 应用转为只读，你已经写好的笔记仍可打开、查看，并随时导出为 PDF，不会丢失或被锁定；\n"
                    + "· 新建笔记、书写、PDF 批注等写入功能会暂停；\n"
                    + $"· 一次性买断（{LicenseGate.PriceText}）后解锁全部功能，当前版本永久可用，无订阅、不收回已购功能。\n\n"
                    + "导出功能在任何状态下都保持可用，你始终能把自己的笔记带走。",
            PrimaryButtonText = "知道了",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        try { await dlg.ShowAsync(); }
        finally { AppSettings.MarkTrialNoticeShown(); }
    }

    private void ShowOrHideStoreBanner()
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            // 已买断 → 不显示；试用中 / 已过期 → 显示（两种文案完全不同）。
            bool show = !LicenseGate.IsPaid;
            if (show && _storeBanner is null) BuildStoreBanner();
            if (_storeBanner is null) return;

            if (LicenseGate.IsTrial)
            {
                _storeBanner.Severity = InfoBarSeverity.Informational;
                _storeBanner.Title = $"免费试用中，还剩 {LicenseGate.TrialDaysLeft} 天";
                _storeBanner.Message = "试用期内全部功能可用。试用结束后转为只读：已写好的笔记仍可查看并随时导出 PDF，但新建和书写会暂停。";
            }
            else if (LicenseGate.IsExpired)
            {
                _storeBanner.Severity = InfoBarSeverity.Warning;
                _storeBanner.Title = "试用已结束，当前为只读模式";
                _storeBanner.Message = "已写好的笔记仍可打开、查看并导出 PDF，不会丢失；新建笔记、书写、PDF 批注需买断后解锁。";
            }

            _storeBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    /// <summary>
    /// 写入前的统一闸门：只读态（未购买 / 试用结束）弹购买引导，返回 false 表示调用方应中止。
    /// 已购或试用中直接返回 true，零打扰。
    /// </summary>
    private async Task<bool> EnsureCanEditAsync(string action)
    {
        if (LicenseGate.CanEdit) return true;

        InkProbe.Log($"STORE gate blocked action={action} state={LicenseGate.State}");

        var dlg = new FocusDialog
        {
            Title = "试用已结束",
            Content = $"「{action}」需要买断后使用。\n\n已写好的笔记仍可打开、查看并导出 PDF，不会丢失或被锁定。\n买断后当前版本全部功能永久可用，无订阅、不收回已购功能。",
            PrimaryButtonText = $"前往 Microsoft Store 买断 {LicenseGate.PriceText}",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
            await LicenseGate.RequestPurchaseAsync();
        return false;
    }

    private void BuildStoreBanner()
    {
        var buy = new Button { Content = $"买断 {LicenseGate.PriceText} 解锁全部功能" };
        buy.Click += async (_, _) => { await LicenseGate.RequestPurchaseAsync(); };

        var banner = new InfoBar
        {
            Title = "免费试用中",
            Message = "试用期内全部功能可用；到期后已写好的笔记仍可导出。",
            Severity = InfoBarSeverity.Informational,
            IsOpen = true,
            ActionButton = buy,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        banner.CloseButtonClick += (_, _) =>
        {
            if (_storeBanner is not null) _storeBanner.Visibility = Visibility.Collapsed;
        };
        // 横幅是最后 Add 进 Root.Children 的，天然绘制在最上层，无需设 ZIndex
        Root.Children.Add(banner);
        _storeBanner = banner;
    }

    private bool _exitFlushStarted;
    private bool _windowCloseAllowed;

    /// <summary>
    /// 关窗兜底：有改动就补一次自动备份，最多等 60 秒（不再因为 5 分钟间隔跳过最后一次改动）。
    ///
    /// <para>这里绝不调用 <c>Wait()</c>：备份里的 FlushAll 需要回到 UI 线程，
    /// 在 Closing 事件里同步等待会把 UI 线程堵死，两边只能等到超时。
    /// 所以先取消这次关闭，异步把备份做完（或超时）后再真正 Close。</para>
    /// </summary>
    private void OnMainWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_windowCloseAllowed) return;

        bool needRepo, needTimeline;
        try
        {
            needRepo = AppSettings.AutoBackup && BackupRepoService.Instance.NeedExitFlush(TimeSpan.Zero);
            needTimeline = TimelineService.Instance.IsDirty;
            if (!needRepo && !needTimeline) return;
        }
        catch
        {
            return;
        }

        args.Cancel = true;
        if (_exitFlushStarted) return;
        _exitFlushStarted = true;
        _ = FinishExitBackupAsync(needRepo, needTimeline);
    }

    private async Task FinishExitBackupAsync(bool needRepo, bool needTimeline)
    {
        try
        {
            var jobs = new List<Task>();
            if (needRepo) jobs.Add(BackupRepoService.Instance.FlushNowAsync());
            if (needTimeline) jobs.Add(TimelineService.Instance.SnapshotNowAsync("exit", flush: true));

            if (jobs.Count > 0)
            {
                var all = Task.WhenAll(jobs);
                // 最多等 60 秒：超时就不等了，丢的只是一次快照，本地库本身是真相、完好无损。
                if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(60))) == all)
                    await all;
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log("EXIT-BACKUP fail " + ex.Message);
        }
        finally
        {
            _windowCloseAllowed = true;
            try { Close(); }
            catch (Exception ex) { InkProbe.Log("EXIT-BACKUP close fail " + ex.Message); }
        }
    }

    /// <summary>
    /// 有墨迹的最大页号 + 1，至少 1。末尾那页空白缓冲不算进页数。
    /// 页面的墨迹层是按需建的，没建的那种页只能看 PageInk 里存着的备份。
    /// </summary>
    private static int CountUsedPages(EditorSession session)
    {
        var last = 0;
        for (var i = 0; i < session.Pages.Count; i++)
        {
            var hasInk = session.Pages[i].Container is { } container
                ? container.GetStrokes().Count > 0
                : i < session.PageInk.Count && session.PageInk[i] is { Length: > 0 };

            // 被美化过的页上已经没有笔迹了（全换成了文字对象），但页是「用过」的；
            // 只贴了图片的页同理
            if (hasInk || session.Pages[i].Texts.Count > 0 || session.Pages[i].Images.Count > 0
                || session.Pages[i].Tapes.Count > 0 || session.Pages[i].Bands.Count > 0)
                last = i + 1;
        }
        return Math.Max(1, last);
    }

    /// <summary>
    /// 落盘前把尾部多余的空白页切掉。空白笔记写到最后一页就会自动补一页缓冲，
    /// 写了又撤、撤了又写会攒出十几页空页；全存下来的话下次打开会凭空多出一堆空白页
    /// （实测攒到过 10 页，页码显示 1/10）。只保留「最后一页有内容 + 1 页缓冲」。
    /// </summary>
    private static (List<byte[]?> Pages, List<List<StoredLayer>> Layers, List<List<TextObject>> Texts,
        List<List<ImageObject>> Images, List<List<TapeObject>> Tapes, List<List<PageBand>> Bands,
        List<PageMargin> Margins, List<string> MarginPapers)
        TrimForSave(EditorSession session)
    {
        var total = Math.Max(session.PageInk.Count, session.Pages.Count);

        var last = -1;
        for (var i = 0; i < total; i++)
        {
            var hasInk = i < session.PageInk.Count && session.PageInk[i] is { Length: > 0 };
            var hasText = i < session.Pages.Count && session.Pages[i].Texts.Count > 0;

            // 只贴了一张图的页也是「用过」的页：不算进来会被当成空白尾页裁掉，
            // 用户存盘再打开就发现图片没了
            var hasImage = i < session.Pages.Count && session.Pages[i].Images.Count > 0;

            // 只贴了胶带的页同样算「用过」
            var hasTape = i < session.Pages.Count && session.Pages[i].Tapes.Count > 0;

            // 只加了空白书写区的页也必须算「用过」：不然用户在最后一页插了空白
            // 还没来得及写就存盘，这份版面会被当成空白尾页裁掉，白插一次。
            var hasBand = i < session.Pages.Count && session.Pages[i].Bands.Count > 0;

            // 只调过留白的页同理（1.1.0）
            var hasMargin = i < session.Pages.Count && session.Pages[i].HasMargin;

            if (hasInk || hasText || hasImage || hasTape || hasBand || hasMargin) last = i;
        }

        var keep = Math.Max(1, last + 2);
        var pages = session.PageInk.Count > keep
            ? session.PageInk.GetRange(0, keep)
            : new List<byte[]?>(session.PageInk);

        // 文字 / 图片对象以 PageView 为准（页面上摆的就是它），和笔迹一起对齐到同一段页
        var texts = new List<List<TextObject>>(pages.Count);
        var images = new List<List<ImageObject>>(pages.Count);
        var tapes = new List<List<TapeObject>>(pages.Count);
        var bands = new List<List<PageBand>>(pages.Count);
        var margins = new List<PageMargin>(pages.Count);
        var marginPapers = new List<string>(pages.Count);

        // 图层数据：以 PageLayers 为准，但对齐到同一段页；缺的从 PageView 反推
        var layers = new List<List<StoredLayer>>(pages.Count);

        for (var i = 0; i < pages.Count; i++)
        {
            // 深拷贝一层：后台写盘期间用户还会继续写，列表/对象可能被下一页操作替换。
            texts.Add(i < session.Pages.Count ? [.. session.Pages[i].Texts.Select(t => t.Clone())] : []);
            images.Add(i < session.Pages.Count ? [.. session.Pages[i].Images.Select(t => t.Clone())] : []);
            tapes.Add(i < session.Pages.Count ? [.. session.Pages[i].Tapes.Select(t => t.Clone())] : []);
            bands.Add(i < session.Pages.Count ? [.. session.Pages[i].Bands.Select(t => t.Clone())] : []);
            margins.Add(i < session.Pages.Count ? session.Pages[i].Margin.Clone().Clamped() : PageMargin.None);
            marginPapers.Add(i < session.Pages.Count
                ? PaperKind.CleanMargin(session.Pages[i].MarginPaper)
                : PaperKind.Blank);

            if (i < session.PageLayers.Count && session.PageLayers[i].Count > 0)
            {
                layers.Add([.. session.PageLayers[i].Select(l => new StoredLayer
                {
                    Id = l.Id,
                    Name = l.Name,
                    Visible = l.Visible,
                    Ink = l.Ink
                })]);
            }
            else if (i < session.Pages.Count && session.Pages[i].Layers.Count > 0)
            {
                layers.Add([.. session.Pages[i].Layers.Select(l => new StoredLayer
                {
                    Id = l.Id,
                    Name = l.Name,
                    Visible = l.Visible,
                    Ink = i < session.PageInk.Count ? session.PageInk[i] : null
                })]);
            }
            else
            {
                layers.Add(
                [
                    new StoredLayer
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = "图层 1",
                        Visible = true,
                        Ink = i < session.PageInk.Count ? session.PageInk[i] : null
                    }
                ]);
            }
        }

        return (pages, layers, texts, images, tapes, bands, margins, marginPapers);
    }

    private async Task SaveSessionAsync(EditorSession session)
    {
        if (ReferenceEquals(session, _active))
        {
            await SaveActiveAsync();
            return;
        }

        await _saveGate.WaitAsync();
        try
        {
            await FlushDirtyInkAsync(session);

            // 同上：PDF 的页数由文件固定，不能按「写过字的页」裁剪
            if (session.Doc is null)
            {
                session.Entry.PageCount = CountUsedPages(session);
                session.Entry.PagePapers = [.. session.Pages.Select(p => p.Paper)];
            }

            session.Entry.LastPage = session.PageIndex;

            // 改过内容 → 旧缩略图作废；同样要在序列化索引前更新 ThumbFile。
            if (session.Doc is null) Services.NoteThumbRenderer.Invalidate(session.Entry);

            var (pages, layers, texts, images, tapes, bands, margins, marginPapers) = TrimForSave(session);
            var index = NoteLibrary.Current.CreateIndexSnapshot();
            var snapshot = new SaveSnapshot(
                session.Entry.Id, pages, layers, texts, images, tapes, bands,
                margins, marginPapers, index.Json, index.Generation);

            await PersistSnapshotAsync(snapshot);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    // ==================== 标签栏右侧 - 全部文档 ====================

    private void TabList_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();

        foreach (var session in _sessions)
        {
            var item = new MenuFlyoutItem
            {
                Text = session.Entry.Title,
                Height = 40,
                Tag = session
            };
            item.Click += (_, _) => _ = ActivateAsync(session);
            flyout.Items.Add(item);
        }

        if (_sessions.Count == 0)
            flyout.Items.Add(new MenuFlyoutItem { Text = "没有打开的笔记", IsEnabled = false });

        ShowEditorFlyout(flyout, (FrameworkElement)sender);
    }

    // ==================== 工具栏 ====================

    private void Tool_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<ToolKind>(tag, out var tool))
        {
            ExitWidthTune(save: true);   // 切工具时退出粗细微调，恢复圆点显示
            _tool = tool;
            if (tool != ToolKind.Eraser) HideEraserCursor();

            // 0.9.79：每支笔各自记粗细。切过去先把这支笔上次用的档换回来，
            // 再刷圆点（SyncWidthUi）和笔尖（ApplyTool）。颜色本来就已经分笔记了。
            if (UsesWidthStep(tool))
            {
                _widthStep = WidthStepFor(tool);
                _width = _widthSteps[_widthStep];
            }

            // 刚被选中这一下不算「再点一次」：键盘空格激活时收不到 PointerPressed，
            // 那个标志会是上一次的陈旧值，会把形状 / 图片 / 橡皮面板一起弹出来。
            _shapePressedWasChecked = false;
            _imageToolPressedWasChecked = false;   // 键盘 / 快捷键切工具时不算「再点一次」
            _eraserPressedWasChecked = false;

            SyncToolUi();
            ApplyTool();
        }
    }

    // ==================== 笔感：压感 / 出墨速度 / 笔锋 ====================

    /// <summary>按下这支笔的瞬间它是不是已经选中（ButtonBase 会吞事件，必须代码挂）。</summary>
    private bool _penToolPressedWasChecked;

    private void PenTool_PointerPressed(object sender, PointerRoutedEventArgs e) =>
        _penToolPressedWasChecked = sender is RadioButton { IsChecked: true };

    /// <summary>
    /// 已经选中的钢笔再点一次 = 打开笔感设置（0.9.29：原来那个「笔感」文字按钮撤掉了，
    /// 功能并进图标本身）。
    ///
    /// <para>0.9.33：书法笔再点一次什么都不弹。它没有可调参数（0.9.29 起回到最原始、
    /// 抬笔不做后处理的写法），按用户要求把那张说明小窗整个删了。</para>
    /// </summary>
    private void PenTool_Click(object sender, RoutedEventArgs e)
    {
        if (!_penToolPressedWasChecked) return;
        _penToolPressedWasChecked = false;
        // 阶段 3：再点一次钢笔打开笔感浮窗；里面同时有「统一内核实时预览」开关。
        _ = ShowPenSettingsAsync();
    }

    /// <summary>
    /// 钢笔笔感：0.9.33 起弹窗里没有「确定」按钮，滑杆 / 开关一变就实时写盘、实时改笔迹。
    /// </summary>
    private async Task ShowPenSettingsAsync()
    {
        if (_tool != ToolKind.Pen) return;

        // 1.8.1：钢笔重新由统一内核自绘预览，压力灵敏度/出墨量/收锋/自绘开关都是真实参数。
        var current = new Views.PenSettingsDialog.Tuning(
            AppSettings.PenPressure, AppSettings.PenFlow, AppSettings.PenTaper,
            AppSettings.PenTaperStrength, AppSettings.LiveInkEnabled);

        try
        {
            await Views.PenSettingsDialog.ShowAsync(
                Root.XamlRoot, "钢笔手感", current, _color, true, Root.ActualHeight,
                applied =>
                {
                    AppSettings.SetPenTuning(true, applied.Pressure, applied.Flow,
                        applied.Taper, applied.TaperStrength);
                    if (AppSettings.LiveInkEnabled != applied.LiveInk)
                        AppSettings.SetLiveInkEnabled(applied.LiveInk);

                    // 压力/出墨/收锋都进入自绘内核的预览与提交路径，切回/切出系统湿墨也立刻生效。
                    if (_tool != ToolKind.Eraser) ApplyTool();

                    InkProbe.Log($"PEN-TUNE pressure={applied.Pressure} flow={applied.Flow} "
                                 + $"taper={applied.Taper} strength={applied.TaperStrength} live={applied.LiveInk}");
                });
        }
        catch (Exception ex)
        {
            InkProbe.Log("PEN-TUNE fail " + ex.Message);
        }
    }

    /// <summary>
    /// 0.9.28：纸面上留一条「写字中的自绘预览（笔尖带锋，故意不抬笔）」和一条
    /// 「抬笔后的真笔迹（用同一组逐点压力）」，停在屏幕上供抓屏对比。
    /// 两条形状若一致，就说明抬笔那一刻不会再「整体变样」。只跑临时库。
    /// </summary>
    public async Task LiveInkPreviewForTestAsync()
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "实时笔锋对比", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(700);
            if (_active is not { } session || session.Pages.Count == 0) return;

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box || page.Ink is null) return;

            // 默认注入钢笔；合成探针可设置 FOCUSNOTE_E2E_CALLIGRAPHY=1 验证书法笔自绘路径。
            _tool = Environment.GetEnvironmentVariable("FOCUSNOTE_E2E_CALLIGRAPHY") == "1"
                ? ToolKind.Calligraphy : ToolKind.Pen;
            _liveInkProbeBypass = true;
            AppSettings.SetLiveInkEnabled(true);
            AppSettings.SetBeautify(false, "");   // 别让美化把对比用的直线换成印刷体
            _snapOn = false;                     // 别让一笔成型把直线换成规则形状
            box.Clear();

            // 用项目里一笔成型 / 图片工具同一对坐标函数造「假笔尖」：
            // ToViewPoint 基于 page.Frame，和页面渲染用的是同一个基准。
            Point V(double x, double y) => ToViewPoint(page, new Point(x, y));

            // 上排：真实走一遍「落笔 → 移动 → 抬笔提交」，就是用户抬笔后看到的样子
            RulerPenDown(V(80, 170), 0.5f, 1);
            for (var i = 1; i <= 70; i++)
                RulerPenMove(V(80 + i * 3.4, 170 + 7 * Math.Sin(i * 0.11)), 0.5f);
            RulerPenUp(V(80 + 71 * 3.4, 170 + 7 * Math.Sin(71 * 0.11)), 0.5f);

            // BLOB 模式：一组典型短笔画（点/短横/竖/横折/长撇）全部提交为干墨，
            // 专门看收笔端有没有「细颈+圆球」串珠墨团。走真实落笔/抬笔入口。
            if (Environment.GetEnvironmentVariable("FOCUSNOTE_PROBE_BLOB") == "1")
            {
                void Stroke(params Point[] poly)
                {
                    if (poly.Length < 2) return;
                    RulerPenDown(V(poly[0].X, poly[0].Y), 0.5f, 1);
                    for (var i = 1; i < poly.Length; i++)
                    {
                        // 段内补齐采样点，模拟真笔密集采样（每 3 DIP 一点）
                        var a = poly[i - 1]; var b = poly[i];
                        var dx = b.X - a.X; var dy = b.Y - a.Y;
                        var steps = Math.Max(1, (int)(Math.Sqrt(dx * dx + dy * dy) / 3));
                        for (var k = 1; k <= steps; k++)
                            RulerPenMove(V(a.X + dx * k / steps, a.Y + dy * k / steps), 0.5f);
                    }
                    RulerPenUp(V(poly[^1].X, poly[^1].Y), 0.5f);
                }
                // 一排：点、短横、短竖、横折、长撇（y=120 一带）
                Stroke(new Point(90, 120), new Point(92, 122));                  // 点
                Stroke(new Point(120, 120), new Point(160, 120));                // 短横
                Stroke(new Point(190, 100), new Point(190, 145));                // 短竖
                Stroke(new Point(220, 105), new Point(260, 105), new Point(260, 145)); // 横折
                Stroke(new Point(290, 100), new Point(310, 145));                // 长撇
                Stroke(new Point(340, 100), new Point(340, 145), new Point(380, 145)); // 竖折
            }

            // 下排：同一条轨迹、同一组参数，只画到「写字中」，整体下移 190 DIP。
            // 必须走真实落笔入口 RulerPenDown 再移动（不能直接 BeginFreehand）：
            // 落笔那一刻才会记下「这一笔属于哪一页」，预览才能画进页面坐标系。
            // 两条线 x 起点必须严格相同，否则说明坐标换算让笔画挪位了。
            RulerPenDown(V(80, 360), 0.5f, 2);
            for (var i = 1; i <= 70; i++)
                RulerPenMove(V(80 + i * 3.4, 360 + 7 * Math.Sin(i * 0.11)), 0.5f);

            // 坐标三联：探针给的视口点、预览记下的页内点、成品笔迹的实际包围盒。
            // 三者对不上时，一眼就能看出是换算错了还是绘制层偏了。
            var v0 = V(80, 170);
            var v1 = V(80, 360);
            var inkOrigin = page.Ink.TransformToVisual(Viewport).TransformPoint(new Point(0, 0));
            var hostOrigin = _liveHost is null
                ? new Point(-1, -1)
                : _liveHost.TransformToVisual(Viewport).TransformPoint(new Point(0, 0));
            var frames = string.Join("|", box.GetStrokes().Select(s =>
            {
                var r = s.BoundingRect;
                return $"{r.X:0.#},{r.Y:0.#},{r.Width:0.#},{r.Height:0.#}";
            }));
            InkProbe.Log($"LIVE-INK PREVIEW pts={_freePts.Count} "
                         + $"p0={_freePressure[0]:0.000} pEnd={_freePressure[^1]:0.000} "
                         + $"| view0={v0.X:0.#},{v0.Y:0.#} view1={v1.X:0.#},{v1.Y:0.#} "
                         + $"| free0={_freePts[0].X:0.#},{_freePts[0].Y:0.#} "
                         + $"| inkOrigin={inkOrigin.X:0.#},{inkOrigin.Y:0.#} "
                         + $"| hostOrigin={hostOrigin.X:0.#},{hostOrigin.Y:0.#} "
                         + $"| strokes={frames}");
            Title = "PROBE LIVE-INK PREVIEW";
        }
        catch (Exception ex)
        {
            InkProbe.Log("LIVE-INK PREVIEW fail " + ex.Message);
        }
    }

    /// <summary>
    /// 0.9.28 端到端自检：只把临时笔记和钢笔准备好，然后等外部注入**真笔指针**。
    /// 前面几个探针都是直接调函数，验不到「XAML 到底收不收得到笔、坐标对不对、
    /// 摘笔之后笔还能不能正常落到纸上」——这三件事只能靠真指针走一遍。
    /// </summary>
    /// <summary>
    /// 只读行级 OCR 探针：对已打开笔记的现有手写按 Y 粗分视觉行，整行渲染并识别，不改页面。
    /// 只用于临时复制的评测库 + --open-title ... --line-ocr-probe。
    /// </summary>
    public async Task LineOcrNoteProbeForTestAsync()
    {
        try
        {
            if (_active is not { } session || session.Pages.Count == 0) return;
            var page = session.Pages[Math.Clamp(session.PageIndex, 0, session.Pages.Count - 1)];
            if (page.Container is not { } box) return;
            var all = box.GetStrokes().Where(s => !s.DrawingAttributes.DrawAsHighlighter).ToList();
            if (all.Count == 0) { InkProbe.Log("LINEO NOTE no-strokes"); return; }
            var boxes = new List<FocusNote.Services.Ink.InkBox>(all.Count);
            for (var i = 0; i < all.Count; i++)
            {
                var r = all[i].BoundingRect;
                boxes.Add(new FocusNote.Services.Ink.InkBox(i, r.Left, r.Top, r.Right, r.Bottom));
            }
            var blocks = FocusNote.Services.Ink.HandwritingLayout.GroupLinesAndBlocks(boxes);
            blocks = blocks.OrderBy(b => b.Top).ThenBy(b => b.Left).Take(24).ToList();
            InkProbe.Log($"LINEO NOTE start strokes={all.Count} blocks={blocks.Count} available={LineOcrRecognizer.Available}");
            var idx = 0;
            foreach (var block in blocks)
            {
                idx++;
                var subset = block.Indices.Select(i => all[i]).ToList();
                var res = await LineOcrRecognizer.RecognizeStrokesAsync(subset);
                InkProbe.Log($"LINEO NOTE block={idx} n={subset.Count} at=({block.Left:F0},{block.Top:F0}) wh={block.Width:F0}x{block.Height:F0} available={res.Available} "
                             + $"text='{res.Text}' avg={res.AverageConfidence:F3} min={res.MinConfidence:F3} "
                             + $"W={res.Width} h={res.Height} ms={res.ElapsedMs} err={res.Error}");
            }
            Title = "PROBE LINE-OCR NOTE";
        }
        catch (Exception ex)
        {
            InkProbe.Log("LINEO NOTE fail " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>只在临时评测库：让整页现有笔迹作为新目标走一次新自动美化，验证提交/撤销后可完整还原。</summary>
    public async Task LineOcrAutoProbeForTestAsync()
    {
        try
        {
            if (_active is not { } session || session.Pages.Count == 0) return;
            var page = session.Pages[Math.Clamp(session.PageIndex, 0, session.Pages.Count - 1)];
            if (page.Container is not { } box) return;
            var beforeStrokes = box.GetStrokes().Count;
            var beforeTexts = page.Texts.Count;
            page.BeautifySettled.Clear();
            AppSettings.SetBeautify(true, _beautifyFont);
            _beautify = true;
            var ok = await BeautifyLineOcrAutoAsync(page);
            var afterStrokes = box.GetStrokes().Count;
            var afterTexts = page.Texts.Count;
            InkProbe.Log($"LINEO AUTO PROBE applied={ok} strokes={beforeStrokes}->{afterStrokes} "
                         + $"texts={beforeTexts}->{afterTexts} settled={page.BeautifySettled.Count}");
            if (ok)
            {
                Undo();
                var undoStrokes = box.GetStrokes().Count;
                var undoTexts = page.Texts.Count;
                InkProbe.Log($"LINEO AUTO PROBE undo strokes={undoStrokes} texts={undoTexts} "
                             + $"restored={undoStrokes == beforeStrokes} textsRestored={undoTexts == beforeTexts}");
            }
            Title = "PROBE LINE-OCR-AUTO";
        }
        catch (Exception ex) { InkProbe.Log("LINEO AUTO PROBE fail " + ex); }
    }

    public async Task LiveInkE2EForTestAsync()
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "自绘引擎端到端", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(600);
            if (_active is not { } session || session.Pages.Count == 0) return;

            var page = session.Pages[0];
            EnsurePageInk(session, page);

            // 默认注入钢笔；FOCUSNOTE_E2E_CALLIGRAPHY=1 / FOCUSNOTE_E2E_BALLPOINT=1 可切换同探针的笔种。
            _tool = Environment.GetEnvironmentVariable("FOCUSNOTE_E2E_BALLPOINT") == "1"
                ? ToolKind.Ballpoint
                : Environment.GetEnvironmentVariable("FOCUSNOTE_E2E_CALLIGRAPHY") == "1"
                    ? ToolKind.Calligraphy : ToolKind.Pen;
            AppSettings.SetLiveInkEnabled(true);
            AppSettings.SetBeautify(false, "");   // 端到端只看笔迹，别让美化换掉
            _snapOn = false;
            ApplyPagePenInput();                  // 和真实切工具一样，把笔摘掉

            Title = "PROBE LIVE-INK E2E";
            InkProbe.Log($"LIVE-INK E2E ready tool={_tool} live={LiveInkTakeover} "
                         + $"penInput={(page.Ink?.InkPresenter is { } p ? p.InputDeviceTypes.ToString() : "noink")}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("LIVE-INK E2E fail " + ex.Message);
        }
    }

    /// <summary>

    /// 抬笔提交的逐点压力与预览完全一致（这才是「不割裂」的硬指标），
    /// 以及关掉开关能干净退回系统引擎。只跑临时库，不碰真实笔记。
    /// </summary>
    public async Task LiveInkProbeForTestAsync()
    {
        var results = new List<string>();

        void Check(string name, bool ok, string detail = "")
        {
            var line = $"{(ok ? "PASS" : "FAIL")} {name}{(detail.Length > 0 ? " " + detail : "")}";
            results.Add(line);
            InkProbe.Log("LIVE-INK " + line);
        }

        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "自绘引擎自检", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(600);
            if (_active is not { } session || session.Pages.Count == 0)
            {
                Check("打开临时笔记", false);
                return;
            }

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box || page.Ink is null)
            {
                Check("墨迹层就绪", false);
                return;
            }

            _tool = ToolKind.Pen;
            _liveInkProbeBypass = true;
            AppSettings.SetLiveInkEnabled(true);
            ApplyPagePenInput();

            Check("自绘引擎已摘笔",
                page.Ink.InkPresenter.InputDeviceTypes == CoreInputDeviceTypes.None,
                $"types={page.Ink.InkPresenter.InputDeviceTypes}");

            var toView = page.Ink.TransformToVisual(Viewport);
            Point V(double x, double y) => toView.TransformPoint(new Point(x, y));

            box.Clear();
            Check("落笔被接管", RulerPenDown(V(80, 120), 0.5f, 1));

            // 步长 1.5 DIP：60 点约 95 DIP，覆盖正常的出锋区间。
            // 1.2.3 起长笔画也出锋，不再有 60w 上限。
            for (var i = 1; i <= 60; i++)
                RulerPenMove(V(80 + i * 1.5, 120 + 2 * Math.Sin(i * 0.2)), 0.5f);

            // 关键：抬笔**之前**就看预览，笔尖必须已经收细
            var widths = _freeWidths.ToArray();
            // 阶段 3 起钢笔有 10% 弧长的起笔收锋，跳过前 40 点再取主体，避免把起笔算进“跳变”。
            var body = widths.Skip(40).Take(40).Average();
            var bodySwing = widths.Skip(40).Take(40).Max() - widths.Skip(40).Take(40).Min();
            var tip = widths[^1];
            Check("写字过程中笔尖已收细", widths.Length > 80 && tip < body * 0.75,
                $"body={body:0.00} tip={tip:0.00} n={widths.Length}");
            Check("主体粗细恒定不跳", bodySwing < 0.5, $"swing={bodySwing:0.000}");

            var previewTip = _freePressure[^1];
            RulerPenUp(V(80 + 61 * 1.5, 120), 0.5f);

            var strokes = box.GetStrokes().ToList();
            Check("抬笔提交一条笔迹", strokes.Count == 1, $"count={strokes.Count}");
            if (strokes.Count == 1)
            {
                var inkPts = strokes[0].GetInkPoints();
                var bodyP = inkPts.Skip(60).Take(60).Average(x => x.Pressure);
                Check("成品读逐点压力", !strokes[0].DrawingAttributes.IgnorePressure,
                    $"ignore={strokes[0].DrawingAttributes.IgnorePressure}");
                Check("抬笔前后末端压力一致（不割裂）",
                    Math.Abs(inkPts[^1].Pressure - previewTip) < 0.02,
                    $"preview={previewTip:0.000} stroke={inkPts[^1].Pressure:0.000}");
                // 内核宽度下限 0.30×基准，反算压力约 0.026；这里是宽度下限，不是细针。
                Check("成品有笔锋且不出细针",
                    inkPts[^1].Pressure < bodyP * 0.75 && inkPts[^1].Pressure > 0.02,
                    $"last={inkPts[^1].Pressure:0.000} body={bodyP:0.000}");
            }

            // 关掉开关：笔必须还回墨迹层，否则老手感回不来
            AppSettings.SetLiveInkEnabled(false);
            _liveInkProbeBypass = false;
            ApplyPagePenInput();
            Check("关开关后退回系统引擎", !LiveInkTakeover
                && page.Ink.InkPresenter.InputDeviceTypes != CoreInputDeviceTypes.None,
                $"types={page.Ink.InkPresenter.InputDeviceTypes}");
        }
        catch (Exception ex)
        {
            Check("异常", false, ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            _liveInkProbeBypass = false;
            AppSettings.SetLiveInkEnabled(true);
        }

        var allOk = results.Count > 0 && !results.Any(r => r.StartsWith("FAIL"));
        InkProbe.Log($"LIVE-INK {(allOk ? "ALL PASS" : "HAS FAIL")} | {string.Join(" | ", results)}");
        Title = "PROBE " + (allOk ? "LIVE-INK OK" : "LIVE-INK FAIL");
    }

    /// <summary>
    /// 临时标定：直接造几条水平直线，量 InkPresenter 真正画出来的线宽。
    /// 用来校准湿墨/干墨宽度映射，不参与正常功能。
    /// </summary>
    public async Task InkWidthCalibrationForTestAsync()
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "Ink宽度标定", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(600);
            if (_active is not { } session || session.Pages.Count == 0) return;
            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box || page.Ink is null) return;
            box.Clear();

            void Add(string tag, double w, double h, bool ignore, float pressure, double y)
            {
                var attr = new InkDrawingAttributes
                {
                    Color = Colors.Black,
                    Size = new Windows.Foundation.Size(w, h),
                    PenTip = PenTipShape.Circle,
                    FitToCurve = false,
                    IgnorePressure = ignore,
                    IgnoreTilt = true
                };
                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(attr);
                var pts = new[]
                {
                    new InkPoint(new Point(100, y), pressure),
                    new InkPoint(new Point(300, y), pressure)
                };
                var stroke = builder.CreateStrokeFromInkPoints(pts, Matrix3x2.Identity);
                box.AddStroke(stroke);
                InkProbe.Log($"INK-WIDTH {tag} size={w:0.00}x{h:0.00} ignore={ignore} p={pressure:0.000} "
                             + $"rect={stroke.BoundingRect.Width:0.00}x{stroke.BoundingRect.Height:0.00}");
            }

            Add("pen8-p50", 8, 8, false, 0.50f, 80);
            Add("pen13.9-p286", 13.9, 13.9, false, 0.286f, 140);
            Add("ball3.4-ignore", 3.4, 3.4, true, 0.50f, 200);
            Add("calli10x4.5-ignore", 10, 4.55, true, 0.50f, 260);
            Title = "PROBE INK-WIDTH CALIB";
        }
        catch (Exception ex)
        {
            InkProbe.Log("INK-WIDTH fail " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 0.9.27 自检：拿临时笔记的墨迹容器，真的走一遍「抬笔后重建笔迹」。
    /// 重点检查「写字一直在跳」的根治：湿墨 IgnorePressure=true（恒定粗细），
    /// 成品主体压力 0.50 与湿墨线宽逐像素对齐；笔锋明显但末端有硬下限、不会成针。
    /// 另外照旧检查整笔不切段、长直线不出锋、书法笔默认不重建。
    /// 只跑临时库，不碰真实笔记。
    /// </summary>
    public async Task PenInkProbeForTestAsync()
    {
        var results = new List<string>();

        void Check(string label, bool ok, string detail)
        {
            results.Add($"{label}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"PEN-INK {(ok ? "OK  " : "FAIL")} {label} [{detail}]");
        }

        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "笔迹自检", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(700);
            if (_active is not { } session || session.Pages.Count == 0)
            {
                InkProbe.Log("PEN-INK FAIL 没有可用的墨迹容器");
                return;
            }

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box)
            {
                InkProbe.Log("PEN-INK FAIL 墨迹层没建出来");
                return;
            }
            box.Clear();

            // 故意用带尖峰的压感（模拟 Surface Pen 单帧抖动），笔尖统一 4 DIP，
            // 免得 CurrentInkAttributes 跟着当前选中的工具变
            InkStroke MakeStroke(double length)
            {
                var builder = new InkStrokeBuilder();
                var attr = CurrentInkAttributes();
                attr.Size = new Windows.Foundation.Size(4, 4);
                attr.PenTip = PenTipShape.Circle;
                attr.PenTipTransform = Matrix3x2.Identity;
                attr.IgnorePressure = false;
                builder.SetDefaultDrawingAttributes(attr);
                var spikes = new[] { 0.10, 0.95, 0.18, 0.88, 0.25, 0.92, 0.15 };
                var pts = new List<InkPoint>();
                for (var i = 0; i <= 20; i++)
                    pts.Add(new InkPoint(
                        new Point(length * i / 20.0, Math.Sin(i / 3.0) * 6),
                        (float)spikes[i % spikes.Length]));
                return builder.CreateStrokeFromInkPoints(pts, Matrix3x2.Identity);
            }

            List<InkStroke> Feed(double length)
            {
                var one = MakeStroke(length);
                box.AddStrokes([one]);
                return [one];
            }

            void Clear() => box.Clear();

            static double[] Pressures(InkStroke s) =>
                s.GetInkPoints().Select(p => (double)p.Pressure).ToArray();

            // A) 钢笔 + 笔锋 + 短笔画：仍是一整笔、压感尖峰被压平、收笔明显但不成针
            AppSettings.SetPenTuning(true, 50, 60, true, 65);
            Clear();
            var a = Feed(70);
            FinishPenStrokes(box, ref a, ToolKind.Pen);
            var pa = Pressures(a[0]);
            var body = pa[..14];
            var bodyAvg = body.Average();
            var bodySwing = body.Max() - body.Min();
            InkProbe.Log($"PEN-INK curve A [{string.Join(",", pa.Select(x => x.ToString("0.00")))}]");
            Check("钢笔短笔画仍是一整笔", box.GetStrokes().Count == 1 && a.Count == 1
                  && pa.Length == 21,
                  $"strokes={box.GetStrokes().Count} rest={a.Count} pts={pa.Length}");
            Check("压感尖峰被压平", bodySwing < 0.12 && bodyAvg > 0.42 && bodyAvg < 0.60,
                  $"bodyAvg={bodyAvg:0.000} swing={bodySwing:0.000}");
            Check("收笔笔锋看得出来且不是细针",
                  pa[^1] < bodyAvg * 0.45 && pa[^1] >= 0.05,
                  $"last={pa[^1]:0.000} body={bodyAvg:0.000} "
                  + $"widthRatio={(0.15 + 0.85 * pa[^1]) / (0.15 + 0.85 * bodyAvg):0.00}");

            // 0.9.27 的核心：湿墨恒定粗细、成品主体与湿墨等宽 → 抬笔不再跳
            var savedTool = _tool;
            _tool = ToolKind.Pen;
            var wet = CurrentInkAttributes();
            _tool = savedTool;
            var dryAttr = a[0].DrawingAttributes;
            Check("湿墨不读压感（写字时粗细恒定）", wet.IgnorePressure,
                  $"wet.IgnorePressure={wet.IgnorePressure}");
            Check("成品读压感（笔锋才画得出来）", !dryAttr.IgnorePressure,
                  $"dry.IgnorePressure={dryAttr.IgnorePressure}");
            var wetWidth = wet.Size.Width * 0.575;
            var dryWidth = dryAttr.Size.Width * (0.15 + 0.85 * bodyAvg);
            Check("湿墨与成品主体等宽（不跳粗细）",
                  Math.Abs(wetWidth - dryWidth) < wetWidth * 0.03,
                  $"wet={wetWidth:0.000} dry={dryWidth:0.000}");

            // B) 钢笔 + 笔锋 + 长笔画：一整笔且不出锋（长直线不能被削尖）
            Clear();
            var b = Feed(300);
            FinishPenStrokes(box, ref b, ToolKind.Pen);
            var pb = Pressures(b[0]);
            Check("钢笔长笔画不切碎不出锋",
                  box.GetStrokes().Count == 1 && b.Count == 1
                  && pb[^1] > pb[..14].Average() * 0.90,
                  $"strokes={box.GetStrokes().Count} last={pb[^1]:0.000}");

            // C) 书法笔默认参数：一笔都不重建（0.9.38 的恒定粗细只作用于新写的字，老笔迹不受影响）
            AppSettings.SetPenTuning(false, 50, 60, false);
            Clear();
            var c = Feed(70);
            var cSame = ReferenceEquals(c[0], box.GetStrokes()[0]);
            var untouched = FinishPenStrokes(box, ref c, ToolKind.Calligraphy);
            Check("书法笔默认不重建", !untouched && cSame && box.GetStrokes().Count == 1,
                  $"changed={untouched} same={cSame} strokes={box.GetStrokes().Count}");

            // D) 0.9.29：书法笔就算参数被改过也一律不重建（回到加压感 / 出墨之前的写法）。
            // 这一条就是「书法笔写字发滞」的守门人：只要有人把重建路径接回书法笔，这里立刻 FAIL。
            AppSettings.SetPenTuning(false, 90, 20, false);
            Clear();
            var d = Feed(70);
            var dOld = d[0];
            var rebuilt = FinishPenStrokes(box, ref d, ToolKind.Calligraphy);
            var dSame = ReferenceEquals(d[0], dOld) && box.GetStrokes().Count == 1;
            _tool = ToolKind.Calligraphy;
            var calliAttr = CurrentInkAttributes();
            _tool = savedTool;
            Check("书法笔改参数也不重建（写字不发滞）", !rebuilt && dSame,
                  $"changed={rebuilt} same={dSame} strokes={box.GetStrokes().Count}");
            Check("书法笔笔尖宽只跟粗细档走（不乘出墨）",
                  Math.Abs(calliAttr.Size.Width - Math.Clamp(0.8 + _width * 0.6, 1.1, 30)) < 0.01,
                  $"tip={calliAttr.Size.Width:0.00} want={Math.Clamp(0.8 + _width * 0.6, 1.1, 30):0.00}");

            // 0.9.38 起宽度不变＝不读压感，照旧；0.9.86 笔尖换成 Inkodo 那套圆头 2:1/+45°
            Check("书法笔粗细恒定（不读压感）", calliAttr.IgnorePressure,
                  $"ignorePressure={calliAttr.IgnorePressure}");
            Check("书法笔是圆头 2:1 椭圆 +45°（Inkodo 钢笔）",
                  calliAttr.PenTip == PenTipShape.Circle
                  && Math.Abs(calliAttr.Size.Width / calliAttr.Size.Height - 2.0) < 0.02
                  && Math.Abs(calliAttr.PenTipTransform.M12 - 0.7071) < 0.01,
                  $"tip={calliAttr.PenTip} size={calliAttr.Size.Width:0.00}x{calliAttr.Size.Height:0.00} "
                  + $"m12={calliAttr.PenTipTransform.M12:0.000}");

            // E) 关掉笔锋：整笔均匀，末端不再收细
            AppSettings.SetPenTuning(true, 50, 60, false);
            Clear();
            var e = Feed(70);
            FinishPenStrokes(box, ref e, ToolKind.Pen);
            var pe = Pressures(e[0]);
            Check("笔锋关闭整笔均匀", e.Count == 1
                  && pe[^1] > pe[..14].Average() * 0.90,
                  $"last={pe[^1]:0.000} body={pe[..14].Average():0.000}");

            // F) 笔锋拉满：末端有硬下限，绝不能变成 0.9.25 那种细针鼠尾
            AppSettings.SetPenTuning(true, 50, 60, true, 100);
            Clear();
            var f = Feed(70);
            FinishPenStrokes(box, ref f, ToolKind.Pen);
            var pf = Pressures(f[0]);
            var fRatio = (0.15 + 0.85 * pf[^1]) / (0.15 + 0.85 * pf[..14].Average());
            Check("笔锋拉满仍不是细针", pf[^1] >= 0.055 && fRatio > 0.30,
                  $"last={pf[^1]:0.000} ratio={fRatio:0.00}");

            // G) 笔锋调到最小：几乎看不出收细，但也不是完全没变
            AppSettings.SetPenTuning(true, 50, 60, true, 0);
            Clear();
            var g = Feed(70);
            FinishPenStrokes(box, ref g, ToolKind.Pen);
            var pg = Pressures(g[0]);
            Check("笔锋最小仍保留一点点收笔", pg[^1] < pg[..14].Average() * 0.92
                  && pg[^1] > pg[..14].Average() * 0.50,
                  $"last={pg[^1]:0.000} body={pg[..14].Average():0.000}");

            // 自检把设置改回默认，别污染临时库里的下一次启动
            AppSettings.SetPenTuning(true, 50, 60, true, 65);
            AppSettings.SetPenTuning(false, 50, 60, false);
            Clear();
        }
        catch (Exception ex)
        {
            Check("异常", false, ex.GetType().Name + " " + ex.Message);
        }

        var allOk = !results.Any(r => r.EndsWith("FAIL", StringComparison.Ordinal));
        InkProbe.Log($"PEN-INK {(allOk ? "ALL PASS" : "HAS FAIL")} | {string.Join(" | ", results)}");
        Title = "PROBE " + (allOk ? "PEN-INK OK" : "PEN-INK FAIL");
    }

    /// <summary>
    /// 0.9.55 自检：钢笔书写手感的两处修复。
    /// ① 视口→页内变换整笔只算一次（原来逐点 TransformToVisual 是发滞主因）；
    /// ② 短笔画写字当下就出锋（原来预览门槛 7.7w 比成品 4w 严，短笔画「有时不出锋」）。
    /// 直接走 RulerPenDown/Move/Up 喂点，能读到预览段的真实粗细。只跑临时库。
    /// </summary>
    public async Task PenFeelProbeForTestAsync()
    {
        var results = new List<string>();
        void Check(string name, bool ok, string detail = "")
        {
            results.Add($"{name}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"PEN-FEEL {(ok ? "OK  " : "FAIL")} {name} [{detail}]");
        }

        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "书写手感自检", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(600);
            if (_active is not { } session || session.Pages.Count == 0)
            {
                Check("打开笔记", false);
                return;
            }

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box)
            {
                Check("墨迹层", false);
                return;
            }
            box.Clear();

            _tool = ToolKind.Pen;
            _liveInkProbeBypass = true;
            AppSettings.SetLiveInkEnabled(true);
            AppSettings.SetPenTuning(true, 50, 60, true, 65);
            ApplyPagePenInput();

            var toView = page.Ink!.TransformToVisual(Viewport);
            Point V(double x, double y) => toView.TransformPoint(new Point(x, y));

            // ---- 短笔画：约 24 DIP（默认笔宽 4 → 6w）。旧门槛 7.7w 不出锋，新门槛 4w 出锋 ----
            RulerPenDown(V(80, 120), 0.5f, 1);
            var cached = _freePageTransform;
            Check("落笔建立坐标变换缓存", cached is not null,
                  $"cached={cached is not null}");

            for (var i = 1; i <= 8; i++)
                RulerPenMove(V(80 + i * 3.0, 120 + 2 * Math.Sin(i * 0.5)), 0.5f);

            Check("整笔复用同一坐标变换（不逐点重算）",
                  ReferenceEquals(cached, _freePageTransform),
                  $"same={ReferenceEquals(cached, _freePageTransform)}");

            var widths = _freeWidths.ToArray();
            var body = widths.Length >= 4 ? widths.Take(widths.Length - 3).Average() : 0;
            var tip = widths.Length > 0 ? widths[^1] : 0;
            Check("短笔画写字当下就出锋", widths.Length >= 4 && tip < body * 0.75,
                  $"n={widths.Length} body={body:0.00} tip={tip:0.00} "
                  + $"ratio={(body > 0 ? tip / body : 0):0.00}");

            var previewTip = _freePressure.Count > 0 ? _freePressure[^1] : 0;
            RulerPenUp(V(104, 120), 0.5f);
            var strokes = box.GetStrokes().ToList();
            if (strokes.Count == 1)
            {
                var pts = strokes[0].GetInkPoints();
                var last = pts.Count > 0 ? pts[^1].Pressure : 0;
                Check("抬笔成品也有锋（与预览一致）",
                      last < 0.40 && Math.Abs(last - previewTip) < 0.03,
                      $"last={last:0.000} preview={previewTip:0.000}");
                Check("成品是一整条笔迹（没被切段）", strokes.Count == 1,
                      $"strokes={strokes.Count}");
            }
            else Check("抬笔提交一条笔迹", false, $"strokes={strokes.Count}");

            Check("抬笔后清掉变换缓存", _freePageTransform is null,
                  $"cached={_freePageTransform is not null}");

            // ---- 1.2.3：长直线同样出锋（老版有 60w 上限，长横写着写着锋就没了）----
            box.Clear();
            RulerPenDown(V(60, 160), 0.5f, 1);
            for (var i = 1; i <= 60; i++)
                RulerPenMove(V(60 + i * 4.0, 160), 0.5f);
            var longWidths = _freeWidths.ToArray();
            var longBody = longWidths.Skip(5).Take(15).Average();
            var longTip = longWidths[^1];
            Check("长直线也出锋", longTip < longBody * 0.75,
                  $"body={longBody:0.00} tip={longTip:0.00}");
            RulerPenUp(V(60 + 61 * 4.0, 160), 0.5f);
        }
        catch (Exception ex)
        {
            Check("异常", false, ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            _liveInkProbeBypass = false;
            AppSettings.SetLiveInkEnabled(true);
            AppSettings.SetPenTuning(true, 50, 60, true, 65);
        }

        var pass = results.Count > 0 && results.All(r => r.EndsWith("OK", StringComparison.Ordinal));
        InkProbe.Log($"PEN-FEEL {(pass ? "ALL PASS" : "HAS FAIL")} | {string.Join(" | ", results)}");
        Title = "PROBE " + (pass ? "PEN-FEEL OK" : "PEN-FEEL FAIL");
    }

    /// <summary>
    /// 0.9.27 自检：纸面上画三排一模一样的笔画 —— 写字时的湿墨（恒定粗细）、
    /// 抬笔后默认笔锋、笔锋拉满。三排主体应当一样粗，只有收笔不同。
    /// 停在屏幕上供抓屏对比。只跑临时库，不碰真实笔记。
    /// </summary>
    public async Task PenPreviewProbeForTestAsync()
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "笔迹对比", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await Task.Delay(700);
            if (_active is not { } session || session.Pages.Count == 0) return;

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box) return;
            box.Clear();

            // 五条模拟手写笔画：横 / 竖 / 撇 / 捺 / 横折
            var paths = new[]
            {
                new[] { new Point(0, 0), new Point(95, 5) },
                new[] { new Point(0, 0), new Point(7, 105) },
                new[] { new Point(0, 0), new Point(42, 46), new Point(78, 105) },
                new[] { new Point(0, 0), new Point(40, 48), new Point(86, 100) },
                new[] { new Point(0, 0), new Point(88, 2), new Point(86, 98) }
            };

            static List<Point> Sample(Point[] keys, double ox, double oy)
            {
                var path = new List<Point>(64);
                var segs = keys.Length - 1;
                for (var i = 0; i < 64; i++)
                {
                    var u = (double)i / 63 * segs;
                    var k = Math.Min(segs - 1, (int)u);
                    var t = u - k;
                    var x = keys[k].X + (keys[k + 1].X - keys[k].X) * t;
                    var y = keys[k].Y + (keys[k + 1].Y - keys[k].Y) * t;
                    path.Add(new Point(x + ox, y + oy + Math.Sin(u * 2.1) * 1.1));
                }
                return path;
            }

            InkStroke MakeStroke(Point[] keys, double ox, double oy, bool wet)
            {
                var builder = new InkStrokeBuilder();
                var attr = CurrentInkAttributes();
                attr.Size = new Size(6, 6);
                attr.PenTip = PenTipShape.Circle;
                attr.PenTipTransform = Matrix3x2.Identity;
                // wet=true = 写字过程中看到的湿墨（0.9.27 起恒定粗细）
                attr.IgnorePressure = wet;
                builder.SetDefaultDrawingAttributes(attr);

                var path = Sample(keys, ox, oy);
                var pts = new List<InkPoint>(path.Count);
                for (var i = 0; i < path.Count; i++)
                {
                    var u = (double)i / (path.Count - 1);
                    // 模拟 Surface Pen 的单帧压力抖动，以及抬笔瞬间压力骤降
                    // （后者就是 0.9.25 之前针尖鼠尾的来源）
                    var jitter = 0.5 + 0.38 * Math.Sin(i * 2.9) * Math.Cos(i * 0.7);
                    var lift = u > 0.88 ? Math.Max(0.02, 1.0 - (u - 0.88) / 0.12 * 0.97) : 1.0;
                    pts.Add(new InkPoint(path[i],
                        (float)Math.Clamp(jitter * lift, 0.02, 1.0)));
                }
                return builder.CreateStrokeFromInkPoints(pts, Matrix3x2.Identity);
            }

            // 三排：写字时的湿墨 / 抬笔后默认笔锋 / 笔锋拉满。
            // 主体三排应当一样粗（这就是「不跳」），只有末尾的收锋不同。
            var rows = new (double Y, int Strength, bool Wet, string Tag)[]
            {
                (140,  0, true,  "wet"),
                (350, 65, false, "default"),
                (560, 100, false, "max")
            };

            foreach (var row in rows)
            {
                var list = new List<InkStroke>();
                for (var i = 0; i < paths.Length; i++)
                    list.Add(MakeStroke(paths[i], 100 + i * 125, row.Y, row.Wet));
                box.AddStrokes(list);

                if (!row.Wet)
                {
                    AppSettings.SetPenTuning(true, 50, 60, true, row.Strength);
                    FinishPenStrokes(box, ref list, ToolKind.Pen);
                }
                InkProbe.Log($"PEN-PREVIEW row={row.Tag} y={row.Y} strokes={list.Count}");
            }
            AppSettings.SetPenTuning(true, 50, 60, true, 65);

            InkProbe.Log($"PEN-PREVIEW box={box.GetStrokes().Count}");
            Title = "PROBE PEN-PREVIEW OK";
        }
        catch (Exception ex)
        {
            InkProbe.Log($"PEN-PREVIEW FAIL {ex.GetType().Name} {ex.Message}");
            Title = "PROBE PEN-PREVIEW FAIL";
        }
    }

    /// <summary>自检：直接把钢笔设置面板打开停在屏幕上，方便抓屏核对控件。</summary>
    public async Task PenSettingsProbeForTestAsync()
    {
        var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
        if (entry is not null && _active is null)
        {
            await OpenEntryAsync(entry);
            await Task.Delay(1000);
        }

        ToolPen.IsChecked = true;
        await Task.Delay(200);
        Title = "PROBE PEN-SETTINGS";

        _ = ShowPenSettingsAsync();   // 故意不 await，让面板留在屏幕上
        await Task.Delay(900);
        // 0.9.27 多了一行「笔锋大小」：ContentDialog 不滚动也不提示，
        // 直接从 ScrollViewer 读可滚动量，确认内容没被裁掉（比截图可靠）。
        var body = Views.PenSettingsDialog.LastBody;
        var scroller = body?.Parent as ScrollViewer;
        InkProbe.Log($"PEN-SETTINGS-PROBE tool={_tool} "
                     + $"body={(body is not null ? "ok" : "missing")} "
                     + $"bodyH={body?.ActualHeight:0} "
                     + $"extent={scroller?.ExtentHeight:0} "
                     + $"viewport={scroller?.ViewportHeight:0} "
                     + $"scrollable={scroller?.ScrollableHeight:0} "
                     + $"canvasInput={_canvasInputEnabled}");
    }

    /// <summary>
    /// 0.9.25 自检：四类编辑页弹层打开时，墨迹层必须已经摘掉笔输入；
    /// 关掉之后必须还回来。任何一项不满足都说明「弹窗用手写笔点不动」又回来了。
    /// 只跑临时库，不写用户笔记。
    /// </summary>
    public async Task DialogPenProbeForTestAsync()
    {
        var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
        if (entry is null)
        {
            // 临时库里一本笔记都没有：先造一本，否则墨迹层根本没建出来，
            // 「弹窗期间墨迹收起来了没」就没东西可测。
            entry = NoteLibrary.Current.CreateNote(null, "弹窗自检", PaperKind.Blank);
        }

        if (_active is null)
        {
            await OpenEntryAsync(entry);
            await Task.Delay(900);
        }

        if (_active is { } seedSession && seedSession.Pages.Count > 0)
        {
            var seedPage = seedSession.Pages[0];
            EnsurePageInk(seedSession, seedPage);
            if (seedPage.Container is { } seedBox && seedBox.GetStrokes().Count == 0)
                seedBox.AddStrokes([BandStroke(new Point(120, 200), new Point(560, 200), 6,
                    Color.FromArgb(255, 0x1E, 0x1B, 0x17))]);
        }

        await Task.Delay(200);

        var results = new List<string>();

        void Check(string where, bool want)
        {
            var ok = _canvasInputEnabled == want;
            results.Add($"{where}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"DIALOG-PEN {where} canvasInput={_canvasInputEnabled} "
                         + $"want={want} {(ok ? "OK" : "FAIL")}");
        }

        // 0.9.31：弹窗换成自家 FocusDialog 之后，纸面墨迹**不再收起** ——
        // 弹窗那一层稳稳压在墨迹之上，字留在周围反而更像在纸上写东西。
        // 这段断言就是防止哪天有人又把「弹窗时把墨迹藏起来」加回去。
        void CheckInk(string where, bool wantVisible)
        {
            var (visible, total) = CountVisibleInk();
            var ok = wantVisible ? visible == total && total > 0 : visible == 0;
            results.Add($"{where}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"DIALOG-PEN {where} inkVisible={visible}/{total} "
                         + $"want={(wantVisible ? "全显" : "全收")} {(ok ? "OK" : "FAIL")}");
        }

        void CheckDialog(string where, int want)
        {
            var ok = FocusDialog.OpenCount == want;
            results.Add($"{where}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"DIALOG-PEN {where} open={FocusDialog.OpenCount} "
                         + $"want={want} {(ok ? "OK" : "FAIL")}");
        }

        Check("baseline", true);
        CheckInk("baseline-墨迹在", true);

        _ = ShowPaletteAsync();
        await Task.Delay(800);
        Check("调色盘", false);
        CheckDialog("调色盘-弹窗已开", 1);
        CheckInk("调色盘-墨迹留在纸面", true);
        CloseOpenContentDialogForTest();
        await Task.Delay(350);
        Check("调色盘-关闭", true);
        CheckDialog("调色盘-已收", 0);
        CheckInk("调色盘-墨迹仍在", true);

        ToolPen.IsChecked = true;
        await Task.Delay(200);
        _ = ShowPenSettingsAsync();
        await Task.Delay(800);
        Check("笔感设置", false);
        CheckDialog("笔感设置-弹窗已开", 1);
        CheckInk("笔感设置-墨迹留在纸面", true);
        CloseOpenContentDialogForTest();
        await Task.Delay(350);
        Check("笔感设置-关闭", true);
        CheckDialog("笔感设置-已收", 0);
        CheckInk("笔感设置-墨迹仍在", true);

        CalcToggle_Click(this, new RoutedEventArgs());
        await Task.Delay(250);
        Check("计算器", false);
        // 计算器是页面内的浮层（不是 Popup），墨迹不用收
        CheckInk("计算器-墨迹不收起", true);
        HideCalc();
        await Task.Delay(250);
        Check("计算器-关闭", true);

        RollToggle_Click(this, new RoutedEventArgs());
        await Task.Delay(250);
        Check("点名", false);
        CheckInk("点名-墨迹不收起", true);
        HideRoll();
        await Task.Delay(250);
        Check("点名-关闭", true);

        var allOk = !results.Any(r => r.EndsWith("FAIL", StringComparison.Ordinal));
        InkProbe.Log($"DIALOG-PEN {(allOk ? "ALL PASS" : "HAS FAIL")} | {string.Join(" | ", results)}");
        Title = "PROBE " + (allOk ? "DIALOG-PEN OK" : "DIALOG-PEN FAIL");
    }

    /// <summary>
    /// 0.9.31 自检：换掉 ContentDialog 之后，四条语义必须还是原来的样子 ——
    /// 主按钮返回 Primary、Cancel 能拦住关窗、关闭按钮返回 None、Hide 也能收。
    /// 41 处调用点全靠这几条，任何一条走偏都表现为「点了没反应」或者「该留的窗口自己关了」。
    /// </summary>
    public async Task FocusDialogProbeForTestAsync()
    {
        var results = new List<string>();

        void Check(string what, bool ok)
        {
            results.Add($"{what}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"FOCUS-DIALOG-PROBE {what} {(ok ? "OK" : "FAIL")}");
        }

        // 1) 主按钮
        var d1 = new FocusDialog
        {
            Title = "自检", Content = "内容",
            PrimaryButtonText = "确定", CloseButtonText = "取消",
            XamlRoot = Root.XamlRoot
        };
        var t1 = d1.ShowAsync();
        await Task.Delay(700);
        Check("弹窗已打开", FocusDialog.OpenCount == 1);
        d1.ClickForTest(ContentDialogButton.Primary);
        var done1 = await Task.WhenAny(t1, Task.Delay(3000)) == t1;
        Check("主按钮 → Primary", done1 && await t1 == ContentDialogResult.Primary);

        // 2) Cancel 拦住关窗
        var d2 = new FocusDialog
        {
            Title = "自检", Content = "内容",
            PrimaryButtonText = "保存", CloseButtonText = "取消",
            XamlRoot = Root.XamlRoot
        };
        d2.PrimaryButtonClick += (_, args) => args.Cancel = true;
        var t2 = d2.ShowAsync();
        await Task.Delay(600);
        d2.ClickForTest(ContentDialogButton.Primary);
        await Task.Delay(300);
        Check("Cancel 后窗口还开着", FocusDialog.OpenCount == 1);
        d2.ClickForTest(ContentDialogButton.Close);
        var done2 = await Task.WhenAny(t2, Task.Delay(3000)) == t2;
        Check("再点关闭 → None", done2 && await t2 == ContentDialogResult.None);

        // 3) Hide / 没有按钮的弹窗
        var d3 = new FocusDialog { Title = "自检", Content = "内容", XamlRoot = Root.XamlRoot };
        var t3 = d3.ShowAsync();
        await Task.Delay(600);
        Check("无按钮弹窗也能开", FocusDialog.OpenCount == 1);
        d3.Hide();
        var done3 = await Task.WhenAny(t3, Task.Delay(3000)) == t3;
        Check("Hide → None", done3 && await t3 == ContentDialogResult.None);

        // 4) 0.9.35 中文输入法这三条必须同时成立：
        //    首页弹窗留在主窗口内、打开就把焦点交给输入框、输入框里的 Esc / 回车让给输入法。
        //    少任何一条，现象都是「新建文件夹打不出中文」。
        var box = new TextBox { Text = "测试" };
        var d4 = new FocusDialog
        {
            Title = "自检", Content = box,
            PrimaryButtonText = "确定", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Compact = false,
            XamlRoot = Root.XamlRoot
        };
        var t4 = d4.ShowAsync();
        await Task.Delay(700);
        Check("首页弹窗在主窗口内", !d4.UsesWindowPopup);
        Check("输入框拿到键盘焦点", box.FocusState != FocusState.Unfocused);
        Check("输入框里不抢回车Esc", !d4.KeyShortcutAllowedForTest(box));
        Check("焦点不在输入框仍可回车", d4.KeyShortcutAllowedForTest(new Button()));
        d4.Hide();
        var done4 = await Task.WhenAny(t4, Task.Delay(3000)) == t4;
        Check("输入框弹窗能关掉", done4);

        // 5) 0.9.39：编辑页里带输入框的弹窗也必须回主窗口，否则「点名名单 / 新建班级」
        //    还是打不出中文。这里把「现在在编辑页」临时钉成 true 来验证通用判定。
        var savedProbe = FocusDialog.EditorModeProbe;
        FocusDialog.EditorModeProbe = () => true;
        // 前面故意放一个隐藏输入框：ComboBox 模板里就有这种东西，焦点绝不能给它
        var hiddenBox = new TextBox { Visibility = Visibility.Collapsed };
        var editBox = new TextBox();
        var editPanel = new StackPanel();
        editPanel.Children.Add(hiddenBox);
        editPanel.Children.Add(editBox);
        var d5 = new FocusDialog
        {
            Title = "自检", Content = editPanel,
            PrimaryButtonText = "保存", CloseButtonText = "取消",
            XamlRoot = Root.XamlRoot
        };
        var t5 = d5.ShowAsync();
        await Task.Delay(700);
        Check("编辑页输入框弹窗回主窗口", !d5.UsesWindowPopup);
        Check("编辑页输入框拿到键盘焦点", editBox.FocusState != FocusState.Unfocused);
        Check("焦点跳过隐藏输入框", hiddenBox.FocusState == FocusState.Unfocused);
        Check("编辑页输入框不抢回车Esc", !d5.KeyShortcutAllowedForTest(editBox));
        d5.Hide();
        var done5 = await Task.WhenAny(t5, Task.Delay(3000)) == t5;
        Check("编辑页输入框弹窗能关掉", done5);

        // 6) 没有输入框的编辑页弹窗仍用窗口级 Popup，压墨迹的能力不能丢
        var d6 = new FocusDialog
        {
            Title = "自检", Content = "纯文字内容",
            PrimaryButtonText = "确定", XamlRoot = Root.XamlRoot
        };
        var t6 = d6.ShowAsync();
        await Task.Delay(600);
        Check("编辑页纯文字弹窗仍是窗口级", d6.UsesWindowPopup);
        d6.Hide();
        await Task.WhenAny(t6, Task.Delay(3000));
        FocusDialog.EditorModeProbe = savedProbe;

        // 7) 0.9.96：弹窗能拖能放大，且窗口尺寸变化重排时不会被拉回原位
        var d7 = new FocusDialog
        {
            Title = "可拖动自检", Content = "内容",
            PrimaryButtonText = "确定", XamlRoot = Root.XamlRoot
        };
        var t7 = d7.ShowAsync();
        await Task.Delay(700);
        var rectBefore = d7.CardRectForTest();
        d7.MoveCardForTest(60, 40);
        d7.ResizeCardForTest(80, 60);
        var rectAfter = d7.CardRectForTest();
        FocusDialog.SyncHostSizes();
        var rectRelayout = d7.CardRectForTest();
        Check("弹窗可移动+缩放", rectBefore != rectAfter);
        Check("重排后保留手动位置尺寸", rectAfter == rectRelayout);
        d7.Hide();
        await Task.WhenAny(t7, Task.Delay(3000));

        Check("全部收干净", FocusDialog.OpenCount == 0);

        var allOk = !results.Any(r => r.EndsWith("FAIL", StringComparison.Ordinal));
        InkProbe.Log($"FOCUS-DIALOG-PROBE {(allOk ? "ALL PASS" : "HAS FAIL")} | {string.Join(" | ", results)}");
        Title = "PROBE " + (allOk ? "FOCUS-DIALOG OK" : "FOCUS-DIALOG FAIL");
    }

    /// <summary>
    /// 0.9.39 自检：进编辑页后直接打开「点名名单」弹窗，供真机用拼音敲中文验收。
    /// 只跑临时笔记库，不碰真实笔记；弹窗一直开着等输入 / 截图，关掉才返回。
    /// </summary>
    public async Task ImeProbeForTestAsync()
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "输入法自检-临时", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await Task.Delay(700);
            InkProbe.Log($"IME-PROBE editor={EditorView.Visibility} tool={_tool}");
            await RollRosterDialogAsync();
        }
        catch (Exception ex)
        {
            InkProbe.Log("IME-PROBE failed " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 0.9.33 自检：书法笔再点一次不弹窗；工具栏三个小窗没有 ✓✕；
    /// 粗细 / 笔感 / 调色盘的改动不用点任何按钮就写进设置文件。
    /// 只跑临时库，跑完把改过的设置还原。
    /// </summary>
    public async Task QuickPanelProbeForTestAsync()
    {
        var results = new List<string>();

        void Check(string what, bool ok)
        {
            results.Add($"{what}={(ok ? "OK" : "FAIL")}");
            InkProbe.Log($"QUICK-PANEL {what} {(ok ? "OK" : "FAIL")}");
        }

        var savedDots = AppSettings.ColorDots.ToArray();
        var savedWidth = AppSettings.InkWidths.Length > _widthStep
            ? AppSettings.InkWidths[_widthStep] : 4.0;
        var savedPressure = AppSettings.PenPressure;
        // 0.9.79：自检会点档位，分笔记忆也得原样还原，别把测试档位留在真实设置里
        var savedToolSteps = _toolWidthSteps.ToDictionary(kv => kv.Key, kv => kv.Value);
        var savedStep = _widthStep;

        try
        {
            var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
            if (entry is null)
                entry = NoteLibrary.Current.CreateNote(null, "弹窗自检", PaperKind.Blank);
            if (_active is null) { await OpenEntryAsync(entry); await Task.Delay(900); }

            // ---- 1) 书法笔：再点一次图标什么都不能弹 ----
            ToolCalligraphy.IsChecked = true;
            await Task.Delay(250);
            _penToolPressedWasChecked = true;
            PenTool_Click(ToolCalligraphy, new RoutedEventArgs());
            await Task.Delay(350);
            Check("书法笔再点不弹窗", FocusDialog.OpenCount == 0);

            // ---- 2) 粗细：小窗无按钮 + 改一下立刻写盘 ----
            _ = ShowWidthDialogAsync(WidthDots);
            await Task.Delay(450);
            var widthDlg = FocusDialog.Top;
            Check("粗细小窗已开", widthDlg is not null && FocusDialog.OpenCount == 1);
            Check("粗细小窗QuickPanel", widthDlg?.QuickPanel == true);
            Check("粗细小窗无√×", widthDlg is not null && !HasDialogActionButtons(widthDlg.Card));

            SetTuneWidth(11.25);
            await Task.Delay(400);
            Check("粗细实时写盘", Math.Abs(AppSettings.InkWidths[_widthStep] - 11.25) < 0.01);
            SetTuneWidth(savedWidth);
            FocusDialog.CloseAll();
            await Task.Delay(250);

            // ---- 3) 笔感：小窗无按钮 + 拖压感滑杆立刻写盘 ----
            ToolPen.IsChecked = true;
            await Task.Delay(250);
            FocusDialog.SetAnchor(ToolPen);
            _ = ShowPenSettingsAsync();
            await Task.Delay(500);
            var penDlg = FocusDialog.Top;
            Check("笔感小窗已开", penDlg is not null && FocusDialog.OpenCount == 1);
            Check("笔感小窗无√×", penDlg is not null && !HasDialogActionButtons(penDlg.Card));

            var sliders = FindControls<Slider>(Views.PenSettingsDialog.LastBody);
            if (sliders.Count > 0)
            {
                var want = savedPressure >= 90 ? 20 : savedPressure + 7;
                sliders[0].Value = want;
                await Task.Delay(400);
                Check("笔感实时写盘", AppSettings.PenPressure == want);
            }
            else Check("笔感滑杆存在", false);
            FocusDialog.CloseAll();
            await Task.Delay(250);

            // ---- 4) 调色盘：小窗无按钮 + 改 Hex 立刻写盘 ----
            FocusDialog.SetAnchor(ColorBar);
            _ = ShowPaletteAsync(0);
            await Task.Delay(500);
            var palDlg = FocusDialog.Top;
            Check("调色盘小窗已开", palDlg is not null && FocusDialog.OpenCount == 1);
            Check("调色盘小窗无√×", palDlg is not null && !HasDialogActionButtons(palDlg.Card));

            var hexBox = FindControls<TextBox>(Views.ColorPaletteDialog.LastBody).FirstOrDefault();
            if (hexBox is not null)
            {
                hexBox.Text = "C0392B";
                await Task.Delay(400);
                Check("调色实时写盘", string.Equals(AppSettings.ColorDots[0], "#C0392B",
                    StringComparison.OrdinalIgnoreCase));
            }
            else Check("调色Hex框存在", false);
            FocusDialog.CloseAll();
            await Task.Delay(250);

            // ---- 5) 图形形状面板（0.9.34）：必须走 FocusDialog ----
            // 原来是 Flyout，在自建笔记页压不住墨迹；谁再改回 Flyout 这里立刻报警。
            ToolShape.IsChecked = true;
            await Task.Delay(180);
            ShowShapeMenu();
            await Task.Delay(450);
            var shapeDlg = FocusDialog.Top;
            Check("图形面板已开", shapeDlg is not null && FocusDialog.OpenCount == 1);
            Check("图形面板QuickPanel", shapeDlg?.QuickPanel == true);
            Check("图形面板无√×", shapeDlg is not null && !HasDialogActionButtons(shapeDlg.Card));
            var shapeCells = shapeDlg is null ? 0 : FindControls<ToggleButton>(shapeDlg.Card).Count;
            Check("图形面板选项齐全", shapeCells == 7);
            FocusDialog.CloseAll();
            await Task.Delay(280);
            Check("图形面板可收起", FocusDialog.OpenCount == 0);
            ToolPen.IsChecked = true;
        }
        catch (Exception ex)
        {
            Check("异常 " + ex.GetType().Name, false);
            InkProbe.Log("QUICK-PANEL fail " + ex);
        }
        finally
        {
            FocusDialog.CloseAll();
            // 自检改过的设置还原，别把测试值留在设置文件里
            _toolWidthSteps.Clear();
            foreach (var (tool, step) in savedToolSteps) _toolWidthSteps[tool] = step;
            _widthStep = savedStep;
            _width = _widthSteps[Math.Clamp(savedStep, 0, _widthSteps.Length - 1)];
            AppSettings.SetInkWidths(AppSettings.InkWidths.Select((w, i) =>
                i == _widthStep ? savedWidth : w).ToArray(), _widthStep,
                _toolWidthSteps.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value));
            AppSettings.SetPenTuning(true, savedPressure, AppSettings.PenFlow,
                AppSettings.PenTaper, AppSettings.PenTaperStrength);
            if (savedDots.Length == 3) AppSettings.SetColors(savedDots, AppSettings.ToolColors);
            RestoreToolColors();

            var allOk = !results.Any(r => r.EndsWith("FAIL", StringComparison.Ordinal));
            InkProbe.Log($"QUICK-PANEL {(allOk ? "ALL PASS" : "HAS FAIL")} | {string.Join(" | ", results)}");
            Title = "PROBE " + (allOk ? "QUICK-PANEL OK" : "QUICK-PANEL FAIL");
        }
    }

    /// <summary>弹窗卡片里还有没有 ✓ / ✕ 这类动作圆钮。</summary>
    private static bool HasDialogActionButtons(DependencyObject? root)
    {
        if (root is null) return false;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is TextBlock tb && (tb.Text == "✓" || tb.Text == "✕")) return true;
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(node, i));
        }
        return false;
    }

    /// <summary>
    /// 在面板的视觉树里找某一类控件（自检用）。必须按界面顺序返回：
    /// 笔感面板第一个 Slider 是「压力灵敏度」，用栈倒着弹会拿到「笔锋大小」。
    /// </summary>
    private static List<T> FindControls<T>(DependencyObject? root) where T : DependencyObject
    {
        var found = new List<T>();
        if (root is null) return found;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is T hit) found.Add(hit);
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
        return found;
    }

    /// <summary>当前活动文档里「可见墨迹层 / 总墨迹层」的数量，供弹窗自检用。</summary>
    private (int Visible, int Total) CountVisibleInk()
    {
        var visible = 0;
        var total = 0;
        if (_active is not { } session) return (0, 0);

        foreach (var page in session.Pages)
        {
            foreach (var layer in page.Layers)
            {
                if (layer.Ink is not { } ink) continue;
                total++;
                if (ink.Visibility == Visibility.Visible) visible++;
            }
        }

        return (visible, total);
    }

    /// <summary>
    /// 截图用（<c>--dialog-ink-demo</c> / <c>--dialog-ink-demo=menu</c>）：
    /// 纸面写满墨迹，再把弹窗（或页面菜单）开在上面，停在屏幕上配合
    /// tools/dialog_ink_shot.py 抓真实屏幕 —— 用来核对「弹层到底压不压得住底下的墨迹」。
    /// </summary>
    public async Task DialogInkDemoForTestAsync(string mode = "dialog")
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "弹窗遮挡演示", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(700);

            var cs = AppWindow.ClientSize;
            InkProbe.Log($"DIALOG-INK-DEMO size root={Root.ActualWidth:0}x{Root.ActualHeight:0} "
                         + $"client={cs.Width}x{cs.Height} scale={Root.XamlRoot?.RasterizationScale} "
                         + $"contentIsRoot={ReferenceEquals(Content, Root)} "
                         + $"rootOff={Root.TransformToVisual(null).TransformPoint(new Point(0, 0))}");
            if (_active is not { } session || session.Pages.Count == 0) return;

            var page = session.Pages[0];
            EnsurePageInk(session, page);
            if (page.Container is not { } box) return;
            box.Clear();
            page.Tapes.Clear();

            _tool = ToolKind.Ballpoint;
            ToolBallpoint.IsChecked = true;
            AppSettings.SetBeautify(false, "");   // 演示要的是手写，别换成印刷体

            var attr = CurrentInkAttributes();
            attr.Size = new Windows.Foundation.Size(9, 9);
            attr.PenTip = PenTipShape.Circle;
            attr.PenTipTransform = System.Numerics.Matrix3x2.Identity;
            attr.IgnorePressure = true;
            attr.Color = Color.FromArgb(255, 0x1E, 0x1B, 0x17);

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attr);

            void Wave(double y, double x0, double x1, double amp, double k)
            {
                var pts = new List<InkPoint>();
                for (var i = 0; i <= 160; i++)
                {
                    var t = i / 160.0;
                    var x = x0 + (x1 - x0) * t;
                    pts.Add(new InkPoint(new Point(x, y + Math.Sin(t * k) * amp), 0.5f));
                }

                box.AddStrokes([builder.CreateStrokeFromInkPoints(pts,
                    System.Numerics.Matrix3x2.Identity)]);
            }

            // 横线铺满整页：弹窗盖在中间，能不能压住一眼就看出来
            for (var i = 0; i < 9; i++) Wave(130 + i * 84, 60, 760, 18, 9 + i);
            // 中间竖着来两道，穿过弹窗位置
            for (var i = 0; i < 2; i++)
            {
                var pts = new List<InkPoint>();
                for (var j = 0; j <= 80; j++)
                    pts.Add(new InkPoint(new Point(250 + i * 260, 120 + j * 9.5), 0.5f));
                box.AddStrokes([builder.CreateStrokeFromInkPoints(pts,
                    System.Numerics.Matrix3x2.Identity)]);
            }

            await Task.Delay(200);

            if (mode == "width")
            {
                // 0.9.32：粗细小窗必须正好贴在三个粗细圆点下方，且不被墨迹穿透。
                // 演示里没有真实点击，显式给锚点，模拟「再点一次已选中的圆点」。
                FocusDialog.SetAnchor(WidthDots);
                _ = ShowWidthDialogAsync(WidthDots);
                await Task.Delay(1000);
                InkProbe.Log($"DIALOG-INK-DEMO width strokes={box.GetStrokes().Count} "
                             + $"dialogs={FocusDialog.OpenCount} canvasInput={_canvasInputEnabled}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            if (mode == "palette")
            {
                // 调色盘：SV 方阵是自绘的，换小窗之后要确认没被压变形
                FocusDialog.SetAnchor(ColorBar);
                _ = ShowPaletteAsync();
                await Task.Delay(1200);
                InkProbe.Log($"DIALOG-INK-DEMO palette strokes={box.GetStrokes().Count} "
                             + $"dialogs={FocusDialog.OpenCount}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            if (mode == "backup")
            {
                // 备份面板：两列布局 + 小窗高度，看有没有被裁
                FocusDialog.SetAnchor(RollButton);
                _ = ShowBackupDialogAsync();
                await Task.Delay(1200);
                InkProbe.Log($"DIALOG-INK-DEMO backup strokes={box.GetStrokes().Count} "
                             + $"dialogs={FocusDialog.OpenCount}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            if (mode is "settings" or "dark")
            {
                // 设置页是内容最长、带滚动的那一个 —— 换弹窗之后它最容易出问题；
                // dark 模式再叠一层深色主题，验弹窗会不会在深色界面里变成一块白板。
                if (mode == "dark")
                {
                    ApplyTheme(ThemeMode.Dark, save: false);
                    await Task.Delay(500);
                }

                // 演示里没有真实点击，把锚点钉在工具栏右侧的点名按钮上，
                // 顺便核对「宽两列的小窗贴右边图标时不会越出窗口」
                FocusDialog.SetAnchor(RollButton);
                _ = ShowSettingsDialogAsync();
                await Task.Delay(1200);
                InkProbe.Log($"DIALOG-INK-DEMO {mode} strokes={box.GetStrokes().Count} "
                             + $"dialogs={FocusDialog.OpenCount} canvasInput={_canvasInputEnabled} "
                             + $"dark={ThemeService.IsDark}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            if (mode is "popup" or "popupx")
            {
                // 想做的浮层：自建的 Popup + 遮罩 + 居中卡片（既像弹窗又能自己控制外观）。
                // 前提是 Popup 的层级跟 Flyout 一样能盖住墨迹 —— 这两个模式就是在验它。
                //   popup  = 约束在窗口内（XAML island 内的 Popup）
                //   popupx = 不约束（走窗口级 popup，和 Flyout 同一路）
                var veil = new Grid
                {
                    Width = Root.ActualWidth,
                    Height = Root.ActualHeight,
                    Background = new SolidColorBrush(Color.FromArgb(0x8A, 0x1B, 0x18, 0x2E))
                };
                veil.Children.Add(new Border
                {
                    Width = 640,
                    Height = 480,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xFF, 0xFF)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x53, 0x4C, 0xC4)),
                    BorderThickness = new Thickness(4),
                    CornerRadius = new CornerRadius(16),
                    Child = new TextBlock
                    {
                        Text = "POPUP 测试卡片\n墨迹若压在深色遮罩和这块白卡上，说明 Popup 也压不住",
                        TextWrapping = TextWrapping.Wrap,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = 22
                    }
                });

                var popup = new Popup
                {
                    XamlRoot = Root.XamlRoot,
                    ShouldConstrainToRootBounds = mode == "popup",
                    Child = veil
                };
                popup.IsOpen = true;
                await Task.Delay(900);

                InkProbe.Log($"DIALOG-INK-DEMO {mode} strokes={box.GetStrokes().Count} "
                             + $"open={popup.IsOpen} constrain={popup.ShouldConstrainToRootBounds}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            if (mode == "calc")
            {
                // 1.8.13 起计算器是紧贴面板自身的窗口级 Popup，这个探针做回归验证：
                // 墨迹不该再横穿面板，且面板外照常能写（canvasInput 应为 True）。
                CalcToggle_Click(this, new RoutedEventArgs());
                await Task.Delay(500);
                // 计算器默认在右下角空白区，跟纸面不重叠 —— 挪到纸面上才有意义
                CalcOffset.X = -430;
                CalcOffset.Y = -260;
                SyncOverlayPopup(CalcPanel);
                await Task.Delay(900);

                InkProbe.Log($"DIALOG-INK-DEMO calc strokes={box.GetStrokes().Count} "
                             + $"calcVisible={CalcPanel.Visibility} canvasInput={_canvasInputEnabled} "
                             + $"popup={CalcPanel.Parent?.GetType().Name} {CalcPanel.ActualWidth:F0}x{CalcPanel.ActualHeight:F0}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            if (mode == "shape")
            {
                // 0.9.34：形状面板原是 Flyout，在笔记页被墨迹穿透；改成 FocusDialog 后
                // 用这个模式复验。面板贴在工具栏正下方、正好压着纸面最上沿，
                // 所以额外补几条靠上的横线，穿透与否一眼可见。
                for (var i = 0; i < 3; i++) Wave(18 + i * 26, 60, 760, 5, 5 + i);
                _tool = ToolKind.Shape;
                ToolShape.IsChecked = true;
                await Task.Delay(150);
                ShowShapeMenu();
                await Task.Delay(900);

                var shapePopups = Microsoft.UI.Xaml.Media.VisualTreeHelper
                    .GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .Select(p => p.Child?.GetType().Name ?? "null");
                InkProbe.Log($"DIALOG-INK-DEMO shape strokes={box.GetStrokes().Count} "
                             + $"popups=[{string.Join(",", shapePopups)}] canvasInput={_canvasInputEnabled}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            if (mode == "menu")
            {
                // 侧栏（Flyout）也是 Popup —— 但它和墨迹在同一个岛上，能正常盖住墨迹。
                // 这个模式就是留着重测这件事的（0.9.91 起截的是工具栏拉出的导出侧栏）。
                ShowActionPanel();
                await Task.Delay(900);

                var popups = Microsoft.UI.Xaml.Media.VisualTreeHelper
                    .GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .Select(p => p.Child?.GetType().Name ?? "null");
                InkProbe.Log($"DIALOG-INK-DEMO menu strokes={box.GetStrokes().Count} "
                             + $"popups=[{string.Join(",", popups)}] canvasInput={_canvasInputEnabled}");
                Title = "PROBE DIALOG-INK";
                return;
            }

            // 笔感面板只在「当前是钢笔 / 书法笔」时才愿意开（ShowPenSettingsAsync 头一行就挡）
            ToolPen.IsChecked = true;
            await Task.Delay(250);

            // 演示里没有真实点击，显式把锚点钉在钢笔图标上，模拟「再点一次钢笔图标」
            FocusDialog.SetAnchor(ToolPen);
            _ = ShowPenSettingsAsync();
            await Task.Delay(1000);

            InkProbe.Log($"DIALOG-INK-DEMO ready strokes={box.GetStrokes().Count} "
                         + $"dialog={HasOpenContentDialog()} canvasInput={_canvasInputEnabled}");
            Title = "PROBE DIALOG-INK";
        }
        catch (Exception ex)
        {
            InkProbe.Log("DIALOG-INK-DEMO fail " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>自检专用：把当前开着的弹窗收掉，好接着测下一个弹层。</summary>
    private void CloseOpenContentDialogForTest()
    {
        try
        {
            FocusDialog.Top?.Hide();
        }
        catch (Exception ex)
        {
            InkProbe.Log("DIALOG-PEN close fail " + ex.Message);
        }
    }

    private void Color_Checked(object sender, RoutedEventArgs e)
    {
        // SyncToolUi 里反设色板选中态时也会走到这里，别当作用户操作
        if (!_uiReady || _syncingToolUi) return;

        if (sender is RadioButton { Tag: string hex })
        {
            // 只改当前选中的笔：每支笔有自己的颜色，互不影响
            SetToolColor(ParseHex(hex));
            SyncToolUi();

            if (_tool != ToolKind.Eraser) ApplyTool();
        }
    }

    /// <summary>
    /// 按下这个色点时，它原本是不是选中的。
    ///
    /// 不能用 Tapped 里的 IsChecked 判断——Tapped 在 PointerReleased 之后才发，
    /// 那时 RadioButton 已经把自己设成 Checked 了，于是「点任何色点都是已选中」，
    /// 每个都弹色板（用户报的就是这个）。按下瞬间读到的才是旧状态。
    /// </summary>
    private bool _colorPressedWasChecked;

    /// <summary>按下时是否按在这个点上、按在哪里。抬手时用位移判断「这是点击还是拖动」。</summary>
    private bool _colorDown;
    private Point _colorDownAt;

    private void ColorDot_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _colorPressedWasChecked = sender is RadioButton { IsChecked: true };
        _colorDown = true;
        _colorDownAt = e.GetCurrentPoint((UIElement)sender).Position;
    }

    private void ColorDot_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_colorDown) return;
        _colorDown = false;

        if (!IsTapAt(e, (UIElement)sender, _colorDownAt)) return;
        HandleColorDotClick(sender);
    }

    /// <summary>色点点击去重（抬手与 Tapped 都会来）。</summary>
    private RadioButton? _colorClickDot;
    private long _colorClickAt;

    private void HandleColorDotClick(object sender)
    {
        if (!_uiReady || _syncingToolUi) return;
        if (sender is not RadioButton dot) return;

        var now = Environment.TickCount64;
        if (ReferenceEquals(dot, _colorClickDot) && now - _colorClickAt < 400) return;
        _colorClickDot = dot;
        _colorClickAt = now;

        // 第一次点：Checked 已经把颜色切过去了，这里什么都不用做
        if (!_colorPressedWasChecked) return;

        // 再点一次同一个色点 = 打开调色盘，把这个色位换成任意颜色。
        // 0.9.29：原来这里弹的是「12 个常用色」的小浮层，而调色盘另有一个「调色」按钮；
        // 用户要求把调色并进颜色图标，所以现在直接进调色盘（里面本来就有「常用颜色」一节）。
        var slot = Math.Clamp(Array.IndexOf(ColorDots(), dot), 0, 2);
        FocusDialog.SetAnchor(dot);   // 0.9.32：调色盘贴在这个色点正下方
        _ = ShowPaletteAsync(slot);
    }

    /// <summary>
    /// 抬起点离按下点够近就算点击。手写笔点按几乎一定会带一两个 DIP 的抖动，
    /// 阈值给到 12 既能容抖动，也不至于把「按住拖走」误判成点击。
    /// </summary>
    private static bool IsTapAt(PointerRoutedEventArgs e, UIElement element, Point downAt)
    {
        var p = e.GetCurrentPoint(element).Position;
        return Math.Abs(p.X - downAt.X) <= 12 && Math.Abs(p.Y - downAt.Y) <= 12;
    }

    /// <summary>这次按下是不是落在某个元素上（坐标换到 <paramref name="relativeTo"/> 再比矩形）。</summary>
    private static bool HitsElement(FrameworkElement element, PointerRoutedEventArgs e, UIElement relativeTo)
    {
        if (element.Visibility != Visibility.Visible) return false;

        try
        {
            var p = e.GetCurrentPoint(relativeTo).Position;
            var origin = element.TransformToVisual(relativeTo).TransformPoint(new Point(0, 0));
            return new Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight).Contains(p);
        }
        catch
        {
            // 元素还没进视觉树 / 正在布局，算不出来就当没命中（不能因此卡在微调里）
            return false;
        }
    }

    /// <summary>工具栏上的三个色位。</summary>
    private RadioButton[] ColorDots() => ColorBar.Children.OfType<RadioButton>().ToArray();

    // 0.9.29：原来这里有个「换成这个颜色」的小浮层（12 个常用色 + 自定义入口）。
    // 用户要求把调色并进颜色图标，现在再点一次色点直接进调色盘（里面本来就有常用色一节），
    // 这条浮层路径整个撤掉，少维护一套配色表。

    // ==================== 自由调色盘（0.9.24） ====================


    /// <summary>
    /// 打开调色盘。<paramref name="slot"/> 是从某个色点进来时优先编辑的色位；
    /// 从工具栏按钮进来就自动定位到「当前笔颜色所在的色位」。
    /// 0.9.33：没有确定按钮了，颜色一变就写回色位、切当前笔并落盘，不用再点任何东西。
    /// </summary>
    private async Task ShowPaletteAsync(int? slot = null)
    {
        try
        {
            var dots = ColorDots();
            if (dots.Length == 0) return;

            var hex = dots.Select(d => (string)d.Tag).ToArray();
            var current = HexOf(_color);

            var initial = slot ?? Array.FindIndex(hex,
                h => string.Equals(h, current, StringComparison.OrdinalIgnoreCase));
            if (initial < 0)
                initial = Math.Clamp(Array.FindIndex(dots, d => d.IsChecked == true), 0, dots.Length - 1);

            void ApplyColor(int index, Color color)
            {
                var rb = dots[Math.Clamp(index, 0, dots.Length - 1)];
                var value = HexOf(color);
                rb.Tag = value;
                rb.Background = new SolidColorBrush(color);
                // hex 和面板里的色位数组是同一个引用：切色位时能读到刚改过的最新颜色
                hex[Math.Clamp(index, 0, hex.Length - 1)] = value;

                // 选中这个色位。Color_Checked 里会把当前笔的颜色一起切过去，
                // 这里先用 syncing 挡住半路重入，收尾统一刷一次界面。
                _syncingToolUi = true;
                try { rb.IsChecked = true; }
                finally { _syncingToolUi = false; }

                SetToolColor(color);
                SyncToolUi();
                if (_tool != ToolKind.Eraser) ApplyTool();
                PersistColors();

                InkProbe.Log($"PALETTE live slot={index} color={value}");
            }

            await Views.ColorPaletteDialog.ShowAsync(
                Root.XamlRoot, hex, initial, Root.ActualHeight, ApplyColor);
        }
        catch (Exception ex)
        {
            InkProbe.Log("PALETTE fail " + ex.Message);
        }
    }

    /// <summary>三个色位 + 每支笔自己的颜色一起落盘，重启后配色不会丢。</summary>
    private void PersistColors()
    {
        AppSettings.SetColors(
            ColorDots().Select(d => (string)d.Tag).ToArray(),
            _toolColors.ToDictionary(kv => kv.Key.ToString(), kv => HexOf(kv.Value)));
    }

    /// <summary>
    /// 自检（<c>--palette-probe</c>）：打开调色盘并停在屏幕上，配合独立进程抓屏核对。
    /// 用临时库跑，别把测试配色写进真实笔记库的设置文件。
    /// </summary>
    public async Task PaletteProbeForTestAsync()
    {
        var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
        if (entry is not null && _active is null)
        {
            await OpenEntryAsync(entry);
            await Task.Delay(1000);
        }

        InkProbe.Log($"PALETTE-PROBE dots={string.Join(",", ColorDots().Select(d => (string)d.Tag))} "
                     + $"tool={_tool} color={HexOf(_color)}");
        Title = "PROBE PALETTE";

        _ = ShowPaletteAsync();   // 故意不 await：让弹窗留在屏幕上
        await Task.Delay(1000);
        InkProbe.Log($"PALETTE-PROBE body={(Views.ColorPaletteDialog.LastBody is not null ? "ok" : "missing")}");
    }

    /// <summary>启动时把三个色位和每支笔的颜色恢复回来（只改状态，不触发 Checked 事件）。</summary>
    private void RestoreToolColors()
    {
        var dots = ColorDots();
        for (var i = 0; i < dots.Length && i < AppSettings.ColorDots.Length; i++)
        {
            dots[i].Tag = AppSettings.ColorDots[i];
            dots[i].Background = new SolidColorBrush(ParseHex(AppSettings.ColorDots[i]));
        }

        foreach (var (name, hex) in AppSettings.ToolColors)
            if (Enum.TryParse<ToolKind>(name, out var tool) && _toolColors.ContainsKey(tool))
                _toolColors[tool] = ParseHex(hex);
    }

    private bool _syncingToolUi;

    /// <summary>
    /// 让界面与「每支笔自己的颜色」保持一致：
    /// 色板高亮 = 当前工具的颜色；笔图标各自上各自的颜色；
    /// 激光笔消失时间按钮只在激光笔选中时出现。
    /// </summary>
    private void SyncToolUi()
    {
        if (ColorBar is null) return;

        _syncingToolUi = true;

        var current = _toolColors.TryGetValue(_tool, out var c)
            ? c
            : Color.FromArgb(255, 0x1E, 0x1B, 0x17);
        var hex = HexOf(current);

        var dots = ColorBar.Children.OfType<RadioButton>().ToList();

        foreach (var rb in dots)
            rb.IsChecked = string.Equals((string?)rb.Tag, hex, StringComparison.OrdinalIgnoreCase);

        // 0.9.24：当前笔的颜色不在三个色位里时，不再把第一格「顶成」这个颜色。
        // 三个色位现在都能用调色盘自由配色，悄悄覆盖掉用户自定义的第一格是不可接受的。
        // 0.9.29：调色按钮撤掉之后，「现在用的是什么颜色」由笔图标上的墨点表达
        //（SyncPenIconColors），色点的选中态照旧高亮，不会出现看不见颜色的情况。

        // 0.9.15：笔的图标跟着各自的墨色变（选了红笔，那支笔的图标就是红的）。
        // 只看颜色条三个色点的做法用户不认——图标本身必须能看出「现在用的是什么色」。
        SyncPenIconColors();

        if (LaserTimeButton is not null)
        {
            LaserTimeButton.Visibility = _tool == ToolKind.Laser
                ? Visibility.Visible
                : Visibility.Collapsed;
            LaserTimeText.Text = LaserSeconds > 0 ? $"{LaserSeconds} 秒后消失" : "不自动消失";
        }

        // 0.9.29：笔感设置不再有独立按钮，改成「再点一次已选中的钢笔图标」（PenTool_Click），
        // 这里不再需要按工具切按钮可见性。

        // 0.9.12：工具栏不再有「插入图片」文字按钮。插图片改为图片工具图标
        // 「已选中时再点一次」（见 ImageTool_Click），Ctrl+I 也一直保留。

        SyncWidthUi();

        _syncingToolUi = false;
    }

    private static string HexOf(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>
    /// 四支笔的图标不染色，改成在笔尖位置点一颗「墨色小圆点」。
    ///
    /// <para>
    /// 一开始试的是把整个图标按墨色重新上色（0.9.15 第一版）：颜色确实一眼就懂，
    /// 但原来那套紫色立绘的味道全没了，黑笔整支变黑块、荧光笔的琥珀色笔帽也没了。
    /// 用户要的是「不破坏图标、又能看出颜色」，所以改成一颗点。
    /// </para>
    ///
    /// <para>
    /// 每支笔有独立颜色（<c>_toolColors</c>），所以四颗点各显各的色：
    /// 不点开、切走再回来也能看出每支笔现在是什么颜色，不用选中才知道。
    /// </para>
    ///
    /// <para>
    /// 深色主题下黑点等于隐身，所以颜色先过一遍 <see cref="IconInk"/>，
    /// 与粗细圆点同一套提亮规则——两者不会出现「圆点看得见、墨点看不见」的割裂。
    /// </para>
    /// </summary>
    private void SyncPenIconColors()
    {
        if (DotCalligraphy is null) return;

        (ToolKind Tool, Ellipse? Dot)[] pens =
        [
            (ToolKind.Pen, DotPen),
            (ToolKind.Calligraphy, DotCalligraphy),
            (ToolKind.Ballpoint, DotBallpoint),
            (ToolKind.Highlighter, DotHighlighter),
            (ToolKind.Laser, DotLaser),
        ];

        foreach (var (tool, dot) in pens)
        {
            if (dot is null) continue;

            var color = _toolColors.TryGetValue(tool, out var c)
                ? c
                : Color.FromArgb(255, 0x1E, 0x1B, 0x17);

            dot.Fill = new SolidColorBrush(IconInk(color));
        }
    }

    /// <summary>
    /// 给当前工具记颜色。橡皮在字典里没有条目（它本来就不需要颜色），
    /// 用 TryGetValue 的写法兜住——直接下标赋值会在橡皮状态下点色点时抛异常。
    /// </summary>
    private void SetToolColor(Color color)
    {
        if (_toolColors.ContainsKey(_tool)) _toolColors[_tool] = color;
    }

    // ==================== 粗细：三档 + 贴图标下方的小窗（0.9.32） ====================

    /// <summary>
    /// 荧光笔的笔尖尺寸（0.9.79 起是圆头，宽高相等＝直径）。
    ///
    /// <para>
    /// 宽度曲线沿用原来的扁头版本：基准档（4）≈ 22 DIP，最粗封顶 64 DIP。
    /// 直径再乘 0.76 —— 这是「面积等效」系数：原扁头是 22 × 9.9 的矩形，
    /// 换成面积相同的圆，直径 ≈ 2·√(22×9.9/π) ≈ 16.6，正好是宽度的 0.76 倍。
    /// 不这么折算直接拿宽度当直径，荧光笔会粗成一条胖虫；拿高度当直径又会细一半。
    /// </para>
    /// </summary>
    private static Windows.Foundation.Size HighlighterTip(double width)
    {
        var w = Math.Clamp(8 + width * 3.5, 10, 64);
        var d = Math.Clamp(w * 0.76, 8, 48);
        return new Windows.Foundation.Size(d, d);
    }

    /// <summary>三档粗细的实际值（DIP），可以在小窗里各自单独调，存进 settings.json。</summary>
    private double[] _widthSteps = [2, 4, 8];

    /// <summary>当前用的是第几档（0=细 1=中 2=粗）。</summary>
    private int _widthStep = 1;

    /// <summary>
    /// 0.9.79：每支笔各自记住的档位。切笔时按这里的值换粗细，没有记录就沿用
    /// <see cref="AppSettings.WidthStep"/>（老行为）。只记档位，三档的具体 DIP 值仍全局共享。
    /// </summary>
    private readonly Dictionary<ToolKind, int> _toolWidthSteps = [];

    /// <summary>
    /// 这支笔吃不吃粗细档。只有会落到纸上的工具才算——套索/图片/图形/胶带
    /// 不改笔尖，给它们记档位没有意义，反而会让「切回来档位莫名变了」。
    /// 0.9.121 起橡皮有自己的四档（见 MainWindow.EraserSize.cs），不再占笔的档位。
    /// </summary>
    private static bool UsesWidthStep(ToolKind tool) => tool is
        ToolKind.Pen or ToolKind.Calligraphy or ToolKind.Ballpoint or
        ToolKind.Highlighter or ToolKind.Laser;

    /// <summary>某支笔该用第几档：优先它自己的记录，没有就退回全局上次的档位。</summary>
    private int WidthStepFor(ToolKind tool) =>
        _toolWidthSteps.TryGetValue(tool, out var step)
            ? Math.Clamp(step, 0, _widthSteps.Length - 1)
            : Math.Clamp(AppSettings.WidthStep, 0, _widthSteps.Length - 1);

    /// <summary>
    /// 粗细相关设置统一从这里写盘：三档值 + 当前档 + 每支笔的档位。
    /// 分散着调 <c>SetInkWidths</c> 很容易漏传字典，把那支笔的记忆悄悄清掉。
    /// </summary>
    private void PersistWidthSettings() =>
        AppSettings.SetInkWidths(_widthSteps, _widthStep,
            _toolWidthSteps.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value));

    private void Width_Checked(object sender, RoutedEventArgs e)
    {
        InkProbe.Log($"WIDTH check tag={(sender as FrameworkElement)?.Tag} "
                     + $"ui={_uiReady} sync={_syncingToolUi} tuning={_widthTuning}");

        if (!_uiReady || _syncingToolUi) return;
        if (sender is not RadioButton { Tag: string raw } dot) return;
        if (!int.TryParse(raw, out var idx) || idx < 0 || idx >= _widthSteps.Length) return;

        // 橡皮模式下这三个圆点改的是橡皮大小，不动笔的档位。
        // 第四档「超粗」放不进三个点里，点橡皮图标再点一次那个小窗选。
        if (_tool == ToolKind.Eraser)
        {
            SetEraserSize(idx);
            return;
        }

        _widthStep = idx;
        _widthTuneStep = idx;
        _width = _widthSteps[idx];

        // 0.9.79：把这一档记在当前这支笔名下，切走再切回来还是这一档。
        if (UsesWidthStep(_tool)) _toolWidthSteps[_tool] = idx;

        SyncWidthUi();
        SyncWidthTune();
        ApplyTool();
        PersistWidthSettings();
    }

    /// <summary>粗细小窗是不是开着（加减连发只在开着时有效）。</summary>
    private bool _widthTuning;

    /// <summary>小窗里正在调第几档。</summary>
    private int _widthTuneStep;

    /// <summary>小窗里的控件引用，关窗后一并清空。</summary>
    private FocusDialog? _widthDialog;
    private Canvas? _widthDlgSlider;
    private Border? _widthDlgTrackFill;
    private Ellipse? _widthDlgThumb;

    /// <summary>按下粗细档时它原本是不是选中的（抬手时 IsChecked 已经变了）。</summary>
    private bool _widthPressedWasChecked;

    /// <summary>按下时是否按在这个档上、按在哪里（抬手判定点击用）。</summary>
    private bool _widthDown;
    private Point _widthDownAt;

    private void WidthDot_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _widthPressedWasChecked = sender is RadioButton { IsChecked: true };
        _widthDown = true;
        _widthDownAt = e.GetCurrentPoint((UIElement)sender).Position;

        InkProbe.Log($"WIDTH down tag={(sender as FrameworkElement)?.Tag} "
                     + $"was={_widthPressedWasChecked} tuning={_widthTuning}");
    }

    private void WidthDot_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_widthDown) return;
        _widthDown = false;

        if (!IsTapAt(e, (UIElement)sender, _widthDownAt)) return;
        HandleWidthDotClick(sender);
    }

    /// <summary>上一次成功处理的档位与时刻，用来给「抬手」和「Tapped」去重。</summary>
    private int _widthClickIdx = -1;
    private long _widthClickAt;

    private void HandleWidthDotClick(object sender)
    {
        if (!_uiReady || _syncingToolUi) return;

        if (sender is not RadioButton { Tag: string raw }) return;
        if (!int.TryParse(raw, out var idx) || idx < 0 || idx >= _widthSteps.Length) return;

        var now = Environment.TickCount64;
        if (idx == _widthClickIdx && now - _widthClickAt < 400) return;
        _widthClickIdx = idx;
        _widthClickAt = now;

        InkProbe.Log($"WIDTH click tag={raw} was={_widthPressedWasChecked} "
                     + $"ui={_uiReady} sync={_syncingToolUi}");

        // 已选中的档再点一次 = 在圆点正下方弹出粗细小窗；第一次点只是选档。
        if (_widthPressedWasChecked)
        {
            _ = ShowWidthDialogAsync((FrameworkElement)sender);
            return;
        }

        // 点了别的档：小窗开着就先收起来（改动已经实时生效，收起时统一落盘）
        ExitWidthTune(save: true);
    }

    /// <summary>收起粗细小窗。所有改动在拖/点的当下就已经生效，收起只负责落盘。</summary>
    private void ExitWidthTune(bool save)
    {
        if (_widthDialog is not null) { _widthDialog.Hide(); return; }
        if (!_widthTuning) return;

        _widthTuning = false;
        _widthRepeatTimer?.Stop();
        if (save) PersistWidthSettings();
    }

    /// <summary>调试用：直接把粗细小窗开在当前档位上（--open-first --width-tune）。</summary>
    public void ShowWidthTuneForTest() => _ = ShowWidthDialogAsync(WidthDots);

    // ---- 幂曲线：细端放大，粗端压缩（0.9.24，别改回线性） ----
    private const double WidthMin = 1.0;
    private const double WidthMax = 24.0;
    private const double WidthGamma = 2.6;

    private static double SliderToWidth(double t) =>
        WidthMin + (WidthMax - WidthMin) * Math.Pow(Math.Clamp(t, 0, 100) / 100.0, WidthGamma);

    private static double WidthToSlider(double v) =>
        100.0 * Math.Pow(Math.Clamp((v - WidthMin) / (WidthMax - WidthMin), 0, 1), 1.0 / WidthGamma);

    /// <summary>加减按钮的步长：越细走得越细，粗笔才用整步。</summary>
    private static double WidthNudgeStep(double v) =>
        v < 2 ? 0.1 : v < 5 ? 0.25 : v < 10 ? 0.5 : 1.0;

    /// <summary>拖滑杆、点加减按钮都走这里：写档位 → 改当前笔 → 刷新数值 / 滑杆 / 预览。</summary>
    private void SetTuneWidth(double v)
    {
        if (!_widthTuning) return;

        // 统一量化到 0.05，别让幂曲线算出 2.3716… 这种没法读的数
        v = Math.Clamp(Math.Round(v * 20.0) / 20.0, WidthMin, WidthMax);
        _widthSteps[_widthTuneStep] = v;

        if (_widthTuneStep == _widthStep)
        {
            _width = v;
            ApplyTool();
        }

        SyncWidthTune();
        SyncWidthUi();

        // 0.9.33：没有确定按钮了，拖/点的当下就安排写盘（150ms 合并一次），
        // 收起时 finally 再补一次，保证改动不会因为没有「保存」而丢
        _widthSaveThrottle?.Signal();
    }

    // ---- 加减按钮：点一下走一步，按住 0.4 秒后连发 ----

    private int _widthRepeatDelta;
    private int _widthRepeatTicks;
    private DispatcherTimer? _widthRepeatTimer;
    private ChangeThrottle? _widthSaveThrottle;

    /// <summary>0.9.34：滑杆只在「按住」时才跟手。悬停（没按下）绝不能改粗细。</summary>
    private bool _widthSliderDown;

    /// <summary>
    /// 两个按钮都必须 AddHandler(handledEventsToo:true)：ButtonBase 在类处理阶段
    /// 会把 PointerPressed / Released 标记成 Handled，XAML 属性挂的处理器收不到。
    /// </summary>
    private void WireWidthNudge(Button button, int delta)
    {
        button.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((s, e) => WidthNudgePressed(s, e, delta)), true);
        button.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((s, e) => WidthNudgeReleased(s, e)), true);
        button.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler((s, e) => WidthNudgeReleased(s, e)), true);
    }

    private void WidthNudgePressed(object sender, PointerRoutedEventArgs e, int delta)
    {
        if (!_widthTuning) return;

        _widthRepeatDelta = delta;
        _widthRepeatTicks = 0;
        NudgeWidth(delta);   // 按下的那一下就先走一步，单击也是一步

        if (_widthRepeatTimer is null)
        {
            _widthRepeatTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
            _widthRepeatTimer.Tick += WidthRepeat_Tick;
        }
        _widthRepeatTimer.Start();

        try { ((UIElement)sender).CapturePointer(e.Pointer); }
        catch { /* 指针已被别处捕获就算了，不影响单击这一步 */ }
    }

    private void WidthRepeat_Tick(object? sender, object e)
    {
        // 前 4 拍空转 ≈ 440ms 的长按判定，避免「单击」被算成两步
        if (++_widthRepeatTicks < 4) return;
        NudgeWidth(_widthRepeatDelta);
    }

    private void WidthNudgeReleased(object sender, PointerRoutedEventArgs e)
    {
        _widthRepeatTimer?.Stop();
        try { ((UIElement)sender).ReleasePointerCapture(e.Pointer); }
        catch { }
    }

    private void NudgeWidth(int delta)
    {
        if (!_widthTuning) return;
        var v = _widthSteps[_widthTuneStep];
        var step = WidthNudgeStep(v);
        var snapped = Math.Round(v / step) * step;   // 先落到步长网格，值才不会越点越碎
        SetTuneWidth(snapped + delta * step);
    }

    /// <summary>刷新小窗里滑杆的已走段与滑块位置（0.9.32 修订后小窗只剩这一行）。</summary>
    private void SyncWidthTune()
    {
        var v = _widthSteps[Math.Clamp(_widthTuneStep, 0, _widthSteps.Length - 1)];

        if (_widthDlgSlider is not null && _widthDlgSlider.Width > 0)
        {
            var span = _widthDlgSlider.Width;
            var x = Math.Clamp(WidthToSlider(v) / 100.0 * span, 0, span);
            if (_widthDlgTrackFill is not null) _widthDlgTrackFill.Width = Math.Max(3, x);
            if (_widthDlgThumb is not null)
            {
                var tw = _widthDlgThumb.Width;
                Canvas.SetLeft(_widthDlgThumb, Math.Clamp(x - tw / 2, 0, Math.Max(0, span - tw)));
            }
        }
    }

    /// <summary>
    /// 粗细小窗（0.9.32 修订）：按用户要求只留「− 滑块 +」一行，整体缩小。
    /// 三格笔迹档位、数值、底部预览全部撤掉；加减仍走长按连发。
    /// 0.9.33：不画 ✓✕，改动实时写盘，点小窗外面就收起。
    /// </summary>
    private async Task ShowWidthDialogAsync(FrameworkElement anchor)
    {
        if (_widthDialog is not null) return;

        _widthTuning = true;
        _widthTuneStep = _widthStep;
        _widthSliderDown = false;
        _widthRepeatTimer?.Stop();

        _widthSaveThrottle?.Dispose();
        _widthSaveThrottle = new ChangeThrottle(
            () => PersistWidthSettings());

        var accent = new SolidColorBrush(Color.FromArgb(255, 0x62, 0x56, 0xE8));
        var trackBg = new SolidColorBrush(Color.FromArgb(255, 0xE7, 0xE4, 0xF0));

        // 36 + 8 + 128 + 8 + 36 = 216，比原来 280 的面板窄了一圈
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Width = 216 };

        Button SmallButton(string glyph, string name)
        {
            var b = new Button
            {
                Content = glyph,
                Width = 36,
                Height = 36,
                FontSize = 20,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                UseSystemFocusVisuals = false
            };
            AutomationProperties.SetName(b, name);
            b.Foreground = accent;
            return b;
        }

        var minus = SmallButton("−", "调细一点");
        var plus = SmallButton("+", "调粗一点");

        // ---- 滑杆（自绘：轨道 + 已走段 + 20px 滑块，整块接收指针） ----
        const double sliderW = 128;
        var slider = new Canvas
        {
            Width = sliderW,
            Height = 28,
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0))
        };
        var track = new Border
        {
            Width = sliderW, Height = 8, CornerRadius = new CornerRadius(4), Background = trackBg
        };
        Canvas.SetTop(track, 10);
        var fill = new Border
        {
            Height = 8, CornerRadius = new CornerRadius(4), Background = accent, Width = 20
        };
        Canvas.SetTop(fill, 10);
        var thumb = new Ellipse
        {
            Width = 20, Height = 20, Fill = accent,
            Stroke = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 2
        };
        Canvas.SetTop(thumb, 4);
        slider.Children.Add(track);
        slider.Children.Add(fill);
        slider.Children.Add(thumb);
        _widthDlgSlider = slider;
        _widthDlgTrackFill = fill;
        _widthDlgThumb = thumb;

        void ApplyFromPointer(PointerRoutedEventArgs e)
        {
            // 双保险：不管事件从哪条路进来，没按下就不动粗细
            if (!_widthSliderDown) return;
            var p = e.GetCurrentPoint(slider).Position;
            var t = Math.Clamp(p.X / slider.Width, 0, 1) * 100;
            SetTuneWidth(SliderToWidth(t));
        }
        // 0.9.34 修复：以前 PointerMoved 不判按下状态，鼠标光是移到滑杆上
        // （没点）滑块就跟着跑、粗细也跟着变。现在只有按住拖动（或单击轨道）才生效。
        slider.PointerPressed += (s, e) =>
        {
            _widthSliderDown = true;
            ((UIElement)s).CapturePointer(e.Pointer);
            ApplyFromPointer(e);
            e.Handled = true;
        };
        slider.PointerMoved += (_, e) =>
        {
            if (_widthTuning && _widthSliderDown) ApplyFromPointer(e);
        };
        slider.PointerReleased += (s, e) =>
        {
            _widthSliderDown = false;
            ((UIElement)s).ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        };
        slider.PointerCanceled += (_, _) => _widthSliderDown = false;
        slider.PointerCaptureLost += (_, _) => _widthSliderDown = false;

        row.Children.Add(minus);
        row.Children.Add(slider);
        row.Children.Add(plus);

        WireWidthNudge(minus, -1);
        WireWidthNudge(plus, 1);

        SyncWidthTune();

        FocusDialog.SetAnchor(anchor);
        var dialog = new FocusDialog
        {
            Title = "笔尖粗细",
            Content = row,
            QuickPanel = true,   // 0.9.33：右上角 ✓✕ 一个都不要
            XamlRoot = Root.XamlRoot,
            Anchor = anchor,
            // 面板里只有短标签和数字，不需要再跑一遍说明文字清理
            StripExplanations = false
        };
        StyleDialog(dialog);
        _widthDialog = dialog;

        InkProbe.Log($"WIDTH-DIALOG open step={_widthStep} value={_widthSteps[_widthStep]:0.##}");

        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            InkProbe.Log("WIDTH-DIALOG fail " + ex.Message);
        }
        finally
        {
            _widthDialog = null;
            _widthTuning = false;
            _widthSliderDown = false;
            _widthRepeatTimer?.Stop();
            _widthDlgSlider = null;
            _widthDlgTrackFill = null;
            _widthDlgThumb = null;

            // 拖动中途直接点窗外收起时，把还没落盘的最后一次改动补上
            _widthSaveThrottle?.Flush();
            _widthSaveThrottle?.Dispose();
            _widthSaveThrottle = null;

            // 兜底：不论怎么收起，档位与当前档都一定写进设置文件
            PersistWidthSettings();
            SyncWidthUi();
            InkProbe.Log($"WIDTH-DIALOG close steps={string.Join("/", _widthSteps.Select(x => x.ToString("0.##")))} "
                         + $"step={_widthStep}");
        }
    }

    /// <summary>
    /// 自检：模拟「再点一次已经选中的粗细档」，验证小窗确实起来了、去重没把第一次点击吃掉。
    /// 笔点下去有没有反应（指针路由）只能在真机验，这里验的是状态那一半。
    /// </summary>
    public void WidthClickProbeForTest()
    {
        var dots = new[] { WidthDot0, WidthDot1, WidthDot2 };
        var dot = dots[Math.Clamp(_widthStep, 0, dots.Length - 1)];

        InkProbe.Log($"WIDTH-PROBE before tuning={_widthTuning} dialog={FocusDialog.OpenCount} "
                     + $"_width={_width:0.#} step={_widthStep}");

        _widthPressedWasChecked = true;   // 模拟「按下的就是当前选中的那一档」
        HandleWidthDotClick(dot);

        var first = _widthDialog is not null;

        // 400ms 内再来一次（Tapped 紧跟 PointerReleased 的那一下）：必须被去重，不能开出第二个窗口
        HandleWidthDotClick(dot);

        var head = $"WIDTH-PROBE dialog={FocusDialog.OpenCount} tuning={_widthTuning} "
                   + $"first={first} dedupe={(first && FocusDialog.OpenCount == 1 ? "ok" : "broken")}";
        InkProbe.Log(head);
        Title = "PROBE " + head;
    }

    /// <summary>
    /// 编辑页里弹浮层：先把画布的笔输入摘掉再弹。
    /// InkCanvas 的墨迹是独立合成层，笔落在浮层上时输入会被纸面直接接走
    /// （表现就是拖滑块变成了写字），所以弹层打开期间画布必须不吃指针。
    /// </summary>
    private void ShowEditorFlyout(FlyoutBase flyout, FrameworkElement anchor)
    {
        flyout.Opened += (_, _) =>
        {
            _openFlyouts[flyout] = Environment.TickCount64;
            SyncCanvasInput();
        };
        flyout.Closed += (_, _) =>
        {
            _openFlyouts.Remove(flyout);
            SyncCanvasInput();
        };
        L10n.Localize(flyout);
        flyout.ShowAt(anchor);
    }

    // ==================== 图层 ====================

    /// <summary>当前打开的图层面板。强引用防 GC。</summary>
    private Flyout? _layerFlyout;

    /// <summary>工具栏右侧的「图层」按钮：弹当前页的图层面板。</summary>
    private void Layer_Click(object sender, RoutedEventArgs e)
    {
        if (_active is not { } session || session.Pages.Count == 0) return;

        var page = PageOf(_pageIndex) ?? session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
        ShowLayerPanel(page);
    }

    /// <summary>
    /// 图层面板：列出当前页的图层，支持切换 / 新建 / 重命名 / 显隐 / 调序 / 删除。
    /// 用 Flyout + 自定义 StackPanel（不是 MenuFlyout）——每行有眼睛、名字、移动/删除按钮，
    /// 菜单项表达不了这种布局。
    /// </summary>
    private void ShowLayerPanel(PageView page)
    {
        var panel = new StackPanel { Width = 260, Spacing = 6 };

        // 标题行
        panel.Children.Add(new TextBlock
        {
            Text = "图层",
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary"),
            Margin = new Thickness(2, 0, 0, 2)
        });

        var rowsHost = new StackPanel { Spacing = 3 };

        void Rebuild()
        {
            rowsHost.Children.Clear();

            for (var i = 0; i < page.Layers.Count; i++)
            {
                var layer = page.Layers[i];
                var isActive = i == page.ActiveLayerIndex;

                var row = BuildLayerRow(page, layer, isActive);
                rowsHost.Children.Add(row);
            }
        }

        Rebuild();

        panel.Children.Add(rowsHost);

        // 新建图层
        var addButton = new Button
        {
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(8),
            Background = Res("HoverBg"),
            BorderThickness = new Thickness(0),
            UseSystemFocusVisuals = false,
            FontSize = 12.5,
            Content = "＋ 新建图层"
        };
        addButton.Click += (_, _) =>
        {
            AddLayer(page);
            Rebuild();
        };
        panel.Children.Add(addButton);

        var flyout = new Flyout { Content = panel };
        _layerFlyout = flyout;
        ShowEditorFlyout(flyout, LayerButton);
    }

    /// <summary>构建一行图层项：可见性眼睛 + 名字 + 上移/下移 + 删除。点整行切换当前层。</summary>
    private Border BuildLayerRow(PageView page, InkLayer layer, bool isActive)
    {
        var name = new TextBlock
        {
            Text = layer.Name,
            FontSize = 12.5,
            Foreground = isActive ? Res("AccentDeep") : Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(name, 1);

        // 可见性眼睛：点一下切换显隐
        var eye = new Button
        {
            Content = new FontIcon
            {
                Glyph = layer.Visible ? "\uE5F3" : "\uE5F6",  // 眼睛 / 闭眼
                FontSize = 15,
                FontFamily = IconFace,
                Foreground = layer.Visible ? Res("IconNormal") : Res("IconMuted")
            },
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            UseSystemFocusVisuals = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(eye, 0);
        eye.Click += (_, _) =>
        {
            ToggleLayerVisible(page, layer);
            _layerFlyout?.Hide();
            ShowLayerPanel(page);
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(eye);
        grid.Children.Add(name);

        // 上移 / 下移 / 删除
        var up = MakeLayerIconButton("\uF19C", "上移一层");
        Grid.SetColumn(up, 2);
        up.Click += (_, _) =>
        {
            MoveLayer(page, layer, -1);
            _layerFlyout?.Hide();
            ShowLayerPanel(page);
        };

        var down = MakeLayerIconButton("\uF149", "下移一层");
        Grid.SetColumn(down, 3);
        down.Click += (_, _) =>
        {
            MoveLayer(page, layer, 1);
            _layerFlyout?.Hide();
            ShowLayerPanel(page);
        };

        var del = MakeLayerIconButton("\uF36A", "删除图层");
        Grid.SetColumn(del, 4);
        del.Click += async (_, _) =>
        {
            // 先把面板收掉再问：ContentDialog 和 Flyout 是两层浮层，同时开着会互相遮，
            // 而且点「删除」后这一行马上就没了，面板留着也没意义
            _layerFlyout?.Hide();

            await DeleteLayerAsync(page, layer);

            // 取消删除也把面板恢复回来，用户不用再点一次图标
            ShowLayerPanel(page);
        };

        grid.Children.Add(up);
        grid.Children.Add(down);
        grid.Children.Add(del);

        var row = new Border
        {
            Background = isActive ? Res("AccentSoft") : Res("HoverBg"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 2, 6, 2),
            Child = grid
        };

        // 点整行 = 切到这一层
        row.PointerPressed += (_, _) =>
        {
            if (page.ActiveLayerIndex == page.Layers.IndexOf(layer)) return;
            SetActiveLayer(page, page.Layers.IndexOf(layer));
            _layerFlyout?.Hide();
            ShowLayerPanel(page);
        };

        return row;
    }

    private static Button MakeLayerIconButton(string glyph, string tip)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 13, FontFamily = IconFace, Foreground = Res("IconMuted") },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            UseSystemFocusVisuals = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, tip);
        return b;
    }

    /// <summary>切换当前活动层：重新指向 page.Ink，并重配接笔状态（新层接笔、旧层摘笔）。</summary>
    private void SetActiveLayer(PageView page, int index)
    {
        if (index < 0 || index >= page.Layers.Count) return;

        page.ActiveLayerIndex = index;

        var layer = page.Layers[index];
        if (_active is not { } session) return;

        EnsureLayerInk(session, page, layer);
        page.Ink = layer.Ink;

        // 接笔状态重配：只有活动层接笔
        ApplyPenInputTo(page);

        // 当前工具的颜色/笔尖也要落到新活动层的 presenter 上
        ApplyToolTo(page);
    }

    /// <summary>新建图层：插到当前活动层上方（视觉上更靠前），并切到新层。</summary>
    private void AddLayer(PageView page)
    {
        var layer = new InkLayer { Name = $"图层 {page.Layers.Count + 1}" };
        page.Layers.Add(layer);

        SetActiveLayer(page, page.Layers.Count - 1);
        MarkDirty(page.Index);
    }

    /// <summary>
    /// 删除图层。至少留一层；删除当前层则切到相邻层。
    ///
    /// <para>
    /// 三件事必须一起做，少一件就是 bug：
    /// ① 把这一层的 InkCanvas 从 Frame 里摘掉 —— 只从 Layers 列表里移除的话，
    /// 画布还挂在页面上，墨迹照样画在纸面上（用户报的「删了图层墨迹还在」就是漏了这步）；
    /// ② 把撤销栈里指向这一层的步骤剔掉 —— 层没了以后这些步骤的 LayerId 再也定位不到容器，
    /// 留着只会让撤销落到别的层上改错地方；
    /// ③ 层上有内容就先问一句 —— 删层不可撤销，笔迹是真没了。
    /// </para>
    /// </summary>
    private async Task<bool> DeleteLayerAsync(PageView page, InkLayer layer)
    {
        if (page.Layers.Count <= 1) return false;
        if (!page.Layers.Contains(layer)) return false;

        // 层上有内容才值得拦一下。空层直接删，别打扰。
        // 判据要看两处：已建画布的看实时笔迹，还没建画布的看存档里的 ISF
        // ——只看容器的话，一层有笔迹但还没滚到（容器为 null）就会被当成空层静默删掉。
        var strokeCount = layer.Container?.GetStrokes().Count ?? 0;
        var hasStoredInk = _active is { } s0
                           && page.Index < s0.PageLayers.Count
                           && s0.PageLayers[page.Index].FirstOrDefault(l => l.Id == layer.Id)?.Ink is { Length: > 0 };

        if (strokeCount > 0 || hasStoredInk)
        {
            var dialog = new FocusDialog
            {
                Title = $"删除「{layer.Name}」",
                Content = strokeCount > 0
                    ? $"这一层有 {strokeCount} 笔内容，删除后无法用撤销恢复。"
                    : "这一层有内容，删除后无法用撤销恢复。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot
            };

            StyleDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        }

        return DeleteLayerCore(page, layer);
    }

    /// <summary>
    /// 真正执行删除（不弹确认）。自检走这条，界面上由 <see cref="DeleteLayerAsync"/> 问过再调。
    /// </summary>
    private bool DeleteLayerCore(PageView page, InkLayer layer)
    {
        if (page.Layers.Count <= 1) return false;

        var index = page.Layers.IndexOf(layer);
        if (index < 0) return false;

        page.Layers.RemoveAt(index);

        // ---- ① 摘掉画布 ----
        // 只从 Layers 列表里移除是不够的：画布还挂在 Frame 上，墨迹照样画在纸面上
        // （用户报的「删了图层墨迹还在」就是漏了这步）。
        // 先清容器再摘元素：拖着一个还挂着几百条笔迹的 InkCanvas 出视觉树，
        // 是渲染线程最容易出事的时刻（0xC000027B 那一类）。和删页的处理保持一致。
        if (layer.Ink is { } cut)
        {
            cut.InkPresenter.StrokeContainer.Clear();
            page.Frame.Children.Remove(cut);
            layer.Ink = null;
        }

        // 被删的是活动层 → 切到相邻层
        if (page.ActiveLayerIndex >= page.Layers.Count)
            page.ActiveLayerIndex = page.Layers.Count - 1;
        else if (page.ActiveLayerIndex > index)
            page.ActiveLayerIndex--;

        // 重新指向活动层的 InkCanvas（被删的那层已经没有了，必须重指）
        if (_active is not null)
            SetActiveLayer(page, page.ActiveLayerIndex);

        // ---- ② 剔掉失效的撤销步骤 ----
        DropUndoStepsOfLayer(page, layer.Id);

        // ---- 存档数据也立刻摘掉 ----
        // 虽然落盘时 EnsureLayerData 也会按 Layers 对齐，但那要等下一次 Save；
        // 中间若发生「导出缩略图 / 备份」，仍会从 PageLayers 里读到这一层。
        if (_active is { } session && page.Index < session.PageLayers.Count)
            session.PageLayers[page.Index].RemoveAll(l => l.Id == layer.Id);

        MarkDirty(page.Index);
        return true;
    }

    /// <summary>图层被删后，撤销/重做栈里指向它的步骤已经没有归宿，整条剔掉。</summary>
    private void DropUndoStepsOfLayer(PageView page, string layerId)
    {
        if (_active is not { } session) return;

        session.Undo.RemoveAll(s => s.Page == page.Index && s.LayerId == layerId);
        session.Redo.RemoveAll(s => s.Page == page.Index && s.LayerId == layerId);

        // 栈是「当前会话的那两个」——如果删的是当前会话的层，界面上的按钮状态要跟着变
        UpdateButtons();
    }

    /// <summary>切换图层显隐。</summary>
    private void ToggleLayerVisible(PageView page, InkLayer layer)
    {
        layer.Visible = !layer.Visible;

        if (layer.Ink is not null)
            layer.Ink.Visibility = layer.Visible ? Visibility.Visible : Visibility.Collapsed;

        MarkDirty(page.Index);
    }

    /// <summary>上/下移动图层（改变叠放顺序）。</summary>
    private void MoveLayer(PageView page, InkLayer layer, int delta)
    {
        var index = page.Layers.IndexOf(layer);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= page.Layers.Count) return;

        page.Layers.RemoveAt(index);
        page.Layers.Insert(target, layer);

        // 活动层下标跟着动
        if (page.ActiveLayerIndex == index) page.ActiveLayerIndex = target;
        else if (page.ActiveLayerIndex == target) page.ActiveLayerIndex = index;

        // 叠放顺序变了，视觉上要重排 Frame 里 InkCanvas 的插入顺序。
        // 简单做法：把这一页所有图层的 InkCanvas 摘出来按新顺序重插（不新建，只重排）。
        ReorderLayerCanvases(page);

        MarkDirty(page.Index);
    }

    /// <summary>按 Layers 列表顺序重排这一页各图层 InkCanvas 在 Frame 里的叠放顺序。</summary>
    private void ReorderLayerCanvases(PageView page)
    {
        // 收集已建出的 InkCanvas（按层顺序），从 Frame 里摘出
        var built = page.Layers
            .Where(l => l.Ink is not null && page.Frame.Children.Contains(l.Ink))
            .Select(l => l.Ink!)
            .ToList();

        foreach (var ink in built)
            page.Frame.Children.Remove(ink);

        // 按层顺序重新插回背景层之后。后插入的在上面。
        foreach (var layer in page.Layers)
        {
            if (layer.Ink is null) continue;
            var at = page.Frame.Children.IndexOf(page.BackDrop);
            if (at < 0) at = page.Frame.Children.Count - 1;
            page.Frame.Children.Insert(at + 1, layer.Ink);
        }
    }

    /// <summary>
    /// 当前打开的编辑页浮层（色板 / 粗细滑块）。
    ///
    /// 用字典而不是「Opened 加一 / Closed 减一」：切视图、切标签、窗口失活时
    /// 系统可能直接把浮层收掉却不触发 Closed，成对计数只要漏一次，
    /// 画布的 InputDeviceTypes 就永远停在 None —— 症状正是鼠标点得动、
    /// 手写笔怎么点都没反应。
    ///
    /// 值里存的是打开时刻，配合 <see cref="SyncCanvasInput"/> 的实地探测做自愈：
    /// 刚打开的头半秒不做判断，避免「Opened 已发、Popup 还没登记到 XamlRoot」时误判。
    /// </summary>
    private readonly Dictionary<FlyoutBase, long> _openFlyouts = [];

    /// <summary>自愈前的最短等待（毫秒），见 <see cref="_openFlyouts"/>。</summary>
    private const long FlyoutProbeGraceMs = 600;

    /// <summary>
    /// XamlRoot 上是不是真的开着浮层。
    ///
    /// 只认 <c>FlyoutPresenter</c>：ToolTip 和 ContentDialog 的 <c>Popup.Child</c>
    /// 是它们自己，不会被误算成「画布要让位」。探测失败按「没开」处理——
    /// 宁可让画布恢复可用，也不要让笔彻底废掉。
    /// </summary>
    private bool HasOpenFlyoutPresenter()
    {
        var root = Root?.XamlRoot;
        if (root is null) return false;

        try
        {
            foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            {
                if (popup.Child is FlyoutPresenter) return true;
            }
        }
        catch
        {
            // 枚举不到就当作没有浮层
        }

        return false;
    }

    /// <summary>
    /// 0.9.25：XamlRoot 上是不是开着弹窗。
    ///
    /// <para>调色盘、设置页、AI 面板、点名名单、笔设置……全都是弹窗。
    /// 它们不挂在主窗口的视觉树上，不会给主窗口发任何「我开了」的通知；
    /// 而只要墨迹层的 InputDeviceTypes 还含 Pen，InkPresenter 就不走 XAML 命中测试、
    /// 直接把笔输入整根抢走（笔点在弹窗上，字却写到了纸背后）。</para>
    ///
    /// <para>0.9.31：弹窗已经换成自家的 <see cref="FocusDialog"/>（窗口级 Popup），
    /// 它自己知道开没开，不用再去 XamlRoot 上翻 Popup 了 —— 那套探测本来就是
    /// ContentDialog 不给通知才被迫做的。</para>
    /// </summary>
    private bool HasOpenContentDialog() => FocusDialog.AnyOpen;

    // 1.8.14：删掉了 HasOpenEditorPanel()（计算器 / 点名是否开着）。
    // 1.8.13 起两块面板是紧贴自身的窗口级 Popup，不再据此摘画布输入或停用笔尾；
    // 见 SyncCanvasInput 与 PenTailActive。

    /// <summary>
    /// 0.9.25：ContentDialog 和两块非模态浮层都不发 Opened/Closed 给主窗口，
    /// 只在打开/关闭那一刻同步是来不及的。用一个很轻的定时器做「开关探测」，
    /// 状态没变时 SetCanvasInputEnabled 会立刻早退，不会每 90ms 刷一遍页面。
    /// </summary>
    private DispatcherQueueTimer? _overlayWatch;

    private void StartOverlayWatch()
    {
        if (_overlayWatch is not null) return;

        _overlayWatch = DispatcherQueue.CreateTimer();
        _overlayWatch.Interval = TimeSpan.FromMilliseconds(90);
        _overlayWatch.IsRepeating = true;
        _overlayWatch.Tick += (_, _) => SyncCanvasInput();
        _overlayWatch.Start();
    }

    // ==================== 输入弹窗期间临时收起墨迹（0.9.39）====================
    //
    // 编辑页里带输入框的 FocusDialog 必须回主窗口（独立顶层窗口拿不到 IME，中文打不出来），
    // 可主窗口内的普通 Popup 压不住 InkCanvas 的墨迹合成层，手写字会横穿弹窗。
    // 所以开弹窗这一小段时间把墨迹层收起来，关窗按原样放回。
    // 用「原 Visibility 备份 + 计数」而不是一律设回 Visible：图层本身可能是隐藏的。
    private int _inkHiddenDialogCount;
    private readonly Dictionary<InkCanvas, Visibility> _inkVisibilityBackup = new();

    /// <summary>弹窗通知：true=收起墨迹，false=恢复。支持嵌套弹窗。</summary>
    private void SetInkHiddenForDialog(bool hidden)
    {
        _inkHiddenDialogCount = Math.Max(0, _inkHiddenDialogCount + (hidden ? 1 : -1));
        SyncInkVisibility();
    }

    /// <summary>把已建的墨迹层同步到当前该有的可见性（滚动后新补的层也在这里兜住）。</summary>
    private void SyncInkVisibility()
    {
        if (_inkHiddenDialogCount <= 0)
        {
            foreach (var kv in _inkVisibilityBackup)
                if (kv.Key.Visibility != kv.Value) kv.Key.Visibility = kv.Value;
            _inkVisibilityBackup.Clear();
            return;
        }

        if (_active is not { Pages.Count: > 0 } session) return;
        foreach (var page in session.Pages)
        {
            foreach (var child in page.Frame.Children)
            {
                if (child is not InkCanvas ink) continue;
                if (!_inkVisibilityBackup.ContainsKey(ink))
                    _inkVisibilityBackup[ink] = ink.Visibility;
                if (ink.Visibility != Visibility.Collapsed)
                    ink.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// 按「现在是否真的需要挡住画布」同步一次开关。
    /// 别处不要直接调 SetCanvasInputEnabled，统一走这里，状态才不会跑偏。
    /// </summary>
    private void SyncCanvasInput()
    {
        // 0.9.39：带输入框的弹窗开着时墨迹保持收起；滚动 / 切页新建的层也在这里补上。
        // 放在早退之前，90ms 一次只比较 Visibility，不碰原生层。
        if (_inkHiddenDialogCount > 0 || _inkVisibilityBackup.Count > 0) SyncInkVisibility();

        // 自愈：记录还在，屏幕上却早就没有浮层了（Closed 被系统吃掉）。
        // 只在所有记录都过了宽限期之后才清，避免把刚弹出的浮层误判成已关闭。
        if (_openFlyouts.Count > 0 && !HasOpenFlyoutPresenter())
        {
            var now = Environment.TickCount64;
            var stale = true;
            foreach (var t in _openFlyouts.Values)
            {
                if (now - t <= FlyoutProbeGraceMs) { stale = false; break; }
            }
            if (stale) _openFlyouts.Clear();
        }

        // 窗口刚被最大化 / 拖大时，弹窗遮罩要跟着重铺（XamlRoot.Changed 不一定送来）
        if (FocusDialog.AnyOpen) FocusDialog.SyncHostSizes();

        // 模态：对话框、Flyout、缩略图预览——连页面的命中一起挡。
        // 1.8.13：计算器 / 点名已改成紧贴面板自身的独立 Popup 窗口，面板外不拦输入，
        // 所以不再摘墨迹输入——开着计算器/点名也能照常落笔书写。
        // 电路图画线时仍要把笔当普通指针用（custom 里的 _circuitOpen），保留原逻辑。
        // 套索和图片工具只摘掉墨迹输入——它们的图层本身就长在页面里，
        // 页面不能一起禁，否则点不到自己画的东西。
        var modal = HasOpenContentDialog()
                    || ThumbPanel.Visibility == Visibility.Visible
                    || _openFlyouts.Count > 0;
        var custom = _tool is ToolKind.Lasso or ToolKind.Image or ToolKind.Text || _circuitOpen;

        SetCanvasInputEnabled(!(modal || custom), blockHost: modal);

        // 0.9.30 在这行收过一次墨迹，0.9.31 撤掉了：
        // 弹窗换成自家的 FocusDialog（窗口级 Popup，层级在墨迹之上），
        // 它自己就能盖住纸面，底下的字不再需要消失 —— 这正是这次改动要达到的效果。
        // 详见 Views/FocusDialog.cs 顶部。
    }

    // ==================== 弹窗期间收起墨迹（0.9.30 加，0.9.31 撤）====================
    //
    // 0.9.30 在这里加过 HideInkForDialog / RestoreInkAfterDialog：ContentDialog 挂在独立
    // Popup 上，InkCanvas 的笔迹合成层却在它之上，弹窗会被手写划花，只能让墨迹暂时消失。
    //
    // 0.9.31 换成 FocusDialog（ShouldConstrainToRootBounds = false 的窗口级 Popup）之后，
    // 实测弹窗整层稳稳压在墨迹之上，墨迹不用再收 —— 原来那套 hide/restore 连同
    // _inkHiddenForDialog / _laserHiddenForDialog / _inkHiddenForDialogState 一并删掉。
    // 别因为「弹窗又被划花」就把它捡回来：先在真实屏幕上抓图确认。真被穿的话，
    // 该修的是 FocusDialog 的 popup 层级，而不是让整页墨迹消失。


    /// <summary>
    /// 弹层打开期间让画布彻底不吃笔。
    ///
    /// 只设 <c>Viewport.IsHitTestVisible=false</c> 是不够的：InkPresenter 的笔输入
    /// 不经过 XAML 命中测试，它会直接把笔事件接走（表现就是笔落在弹层上却在写字）。
    /// 所以还要把每个墨迹层的 <c>InputDeviceTypes</c> 临时清空——
    /// 这样 InkPresenter 不再接收笔，事件才会正常路由到弹层里的滑块/按钮。
    /// </summary>
    private void SetCanvasInputEnabled(bool enabled, bool blockHost = true)
    {
        if (Viewport is null) return;

        // 状态没变就不重复刷一遍所有页面：这个函数会被视图切换、指针按下、
        // 浮层开关反复调到，逐页改 InputDeviceTypes 是要走原生层的。
        if (_canvasInputEnabled == enabled && _canvasHostBlocked == blockHost) return;
        _canvasInputEnabled = enabled;
        _canvasHostBlocked = blockHost;
        InkProbe.Log($"CANVAS INPUT enabled={enabled} blockHost={blockHost}");

        // 不再碰 Viewport.IsHitTestVisible：缩略图预览面板是 Viewport 的子元素，
        // 禁整个 Viewport 的命中测试会连带禁掉面板里的 GridView / 关闭按钮。
        // 这里只管把每个墨迹层的笔输入清空，防 InkPresenter 抢笔。
        PagesHost.IsHitTestVisible = enabled || !blockHost;
        if (!enabled) _writingDown = false;

        ApplyPagePenInput();
    }

    /// <summary>
    /// 按当前状态刷一遍每一页的「笔输入」：用不用笔、用什么处理模式。
    ///
    /// 只留一个出口：InputDeviceTypes / Mode 一旦有多处各写各的，就会出现
    /// 「浮层早关了、画布却还不吃笔」这种只吞笔不吞鼠标的怪状态。
    ///
    /// 直尺接管期间（尺子开着 + 当前是笔）**连 InputDeviceTypes 一起摘**。
    /// 这是「保证笔不进墨迹层」唯一确定的做法：0.2.13 只切 Mode、靠笔悬停预判，
    /// 真机完全无效——InkCanvas 接收笔时连悬停都不交给 XAML，预判窗口根本不存在。
    /// 整页摘笔之后笔就是普通指针，事件稳定走 XAML，程序想怎么画就怎么画。
    ///
    /// 摘笔必须整体摘、且在落笔之前摘：画到一半改 InputDeviceTypes，
    /// InkPresenter 会当场丢掉正在写的那一笔（断在起点）。
    /// </summary>
    /// <summary>
    /// 把当前工具的接笔状态对齐到页面。
    ///
    /// <para>
    /// ⚠️ 0.4.20：**只配当前文档、已建墨迹层、且在视口附近**的页。
    /// 以前这里遍历 <c>_sessions × Pages × Layers</c>：一本 260 页讲义、几本一起开，
    /// 切一次文件就是数百个 InkPresenter 连续改 <c>InputDeviceTypes</c> + <c>Mode</c>，
    /// 与位图上传、布局切换叠在一起会把合成层顶崩（Microsoft.UI.Xaml.dll / 0xC000027B，
    /// 0.3.10 起就存在，0.4.13 只堵了 ResetToDefaultTool 那一处）。
    /// 非活动文档的 Surface 是 Collapsed，根本收不到笔，配了纯属浪费且危险。
    /// </para>
    /// <para>
    /// 收窄的代价：滚回视口时新装的层必须有人补配 —— 由 <see cref="EnsurePageInkAsync"/>
    /// 在自己文档处于活动态时调 <see cref="ApplyPenInputTo"/> 兜住，否则那页会写不出字。
    /// </para>
    /// </summary>
    private void ApplyPagePenInput()
    {
        // 0.9.75：防重入。写 InputDeviceTypes 会同步进原生层，布局 / 命中测试那一侧
        // 有可能绕回来再调一次；两层叠着改同一批 InkPresenter 毫无意义，
        // 外层这一次做完就已经是最终状态了。
        if (_applyingPenInput) return;

        _applyingPenInput = true;
        try { ApplyPagePenInputCore(); }
        finally { _applyingPenInput = false; }
    }

    /// <summary>0.9.75：ApplyPagePenInput 是否正在跑（防重入用）。</summary>
    private bool _applyingPenInput;

    /// <summary>0.9.75：ApplyPagePenInput 的实际实现，外面那层只管防重入。</summary>
    private void ApplyPagePenInputCore()
    {
        if (_active is not { } session) return;

        var viewH = Viewport.ActualHeight;
        if (viewH <= 0) viewH = 700;
        var top = _scrollY - viewH / _zoom;
        var bottom = _scrollY + viewH * 2 / _zoom;

        var touched = 0;
        foreach (var page in session.Pages)
        {
            if (page.Ink is null) continue;                                  // 没建层，配了也没用
            if (page.Top + page.H < top || page.Top > bottom) continue;      // 不在视口附近

            ApplyPenInputTo(page);
            touched++;
        }

        InkProbe.Log($"PEN INPUT applied active={session.Entry.Title} " +
                     $"pages={session.Pages.Count} touched={touched}");
    }

    /// <summary>单页版本：新建页 / 切页时单独配一次，不用遍历全部页面。</summary>
    private void ApplyPenInputTo(PageView page)
    {
        if (page.Ink is null) return;

        // 激光笔要落到专用层上：切到激光工具时才建（用不到的页不白占内存）
        if (_tool == ToolKind.Laser && LaserSeconds > 0 && _active is { } laserSession
            && page.LaserInk is null)
        {
            EnsureLaserInk(laserSession, page);
            ApplyToolTo(page);
        }

        // 橡皮也走「不接笔」这条路。
        //
        // 系统的 Erasing 模式只认 InkStroke：美化后的文字是 XAML TextBlock，
        // 笔在字上划过系统什么都不会擦；而且 Erasing 下笔被 InkPresenter 独占，
        // XAML 收不到指针，想在 TextBlock 上补一发 PointerPressed 都做不到
        // （实测日志里一条 TEXT erased 都没有）。所以橡皮期间整页摘笔，
        // 笔当普通指针交给视口，由程序统一擦「笔迹 + 文字」（见「橡皮」小节）。
        //
        // 图片工具也一样：拖图、拉角、转角度都要指针事件，笔必须先变回普通指针。
        // 胶带工具同理：拖出胶带、点胶带掀开，都要拿到笔的指针事件。
        // 一笔成型的缩放框同理：四角圆点要能用笔拖，这一页就必须先摘掉笔。
        // 只摘「放着缩放框的那一页」，别的页照常写字（滚到另一页接着写不会被牵连）。
        var snapBlocking = _snapPage is { } snapPage && ReferenceEquals(snapPage, page);

        var wantPen = _canvasInputEnabled && !ProgramInkTakeover && !snapBlocking && !_circuitOpen
                      && _tool is not (ToolKind.Eraser or ToolKind.Image or ToolKind.Shape
                                       or ToolKind.Tape or ToolKind.Text);

        var mode = wantPen
            ? Microsoft.UI.Xaml.Controls.InkInputProcessingMode.Inking
            : Microsoft.UI.Xaml.Controls.InkInputProcessingMode.None;

        // 活动层接笔，其余图层恒不接笔——笔只落进当前层。
        // 激光笔例外：笔要交给专用的激光层（普通层全都不接），
        // 否则激光笔迹会混进普通墨迹里，既擦不掉也淡不出来。
        // 「不自动消失」时激光笔就是普通笔，照常写进活动层（这样内容会被保存）。
        var active = ActiveLayerOf(page);
        var laser = _tool == ToolKind.Laser && LaserSeconds > 0;

        foreach (var layer in page.Layers)
        {
            var ink = layer.Ink;
            if (ink is null) continue;

            var isActive = ReferenceEquals(layer, active);
            var presenter = ink.InkPresenter;

            // 0.9.75：**只在值真的变了才写**。
            //
            // 这里以前是无条件赋值，等于每次缩放/滚动/抬笔都把所有可见页、所有图层的
            // InputDeviceTypes 重写一遍。这个属性不是普通 CLR 字段：写一次就要走原生层
            // （InkPresenter 重算接笔设备 + 合成/布局失效）。缩放时一秒能刷十几次，
            // 再叠上纸面位图重建，就能把合成层顶崩 —— 0.9.74 的
            // Microsoft.UI.Xaml.dll / 0xC000027B（19:53 现场：套索美化后连刷 5 轮、
            // 同时 paper build @1.951，随后进程消失）就是这条。
            //
            // 同样的值再写一遍对行为没有任何影响，纯属拿原生层做无用功，所以直接跳过。
            var wantDevices = wantPen && isActive && !laser && LicenseGate.CanEdit
                ? InkInputDevices
                : CoreInputDeviceTypes.None;

            if (presenter.InputDeviceTypes != wantDevices)
                presenter.InputDeviceTypes = wantDevices;

            if (presenter.InputProcessingConfiguration.Mode != mode)
                presenter.InputProcessingConfiguration.Mode = mode;
        }

        // 激光层：0.9.13 起**永不接笔**（这是「书写中实心大红、抬笔才变光晕」的根治点）。
        //
        // 原因：湿墨是 InkPresenter 自己光栅化出来的，它完全不吃 Color 的 alpha
        // （0.4.9 逐个 alpha 值实测过，0.05~0.22 全按不透明画，DrawAsHighlighter 也不行）。
        // 只要让激光层收笔，按住期间就必然是「一条实心红杠」，抬笔才由 AddLaserGlow 替换成
        // 白芯 + 外晕——这正是用户 0.9.13 报的症状，改颜色/改透明度都救不了。
        //
        // 现在改成和直尺、橡皮同一条路：这一层摘掉笔，笔退化成普通指针，
        // 由 page.Frame 的指针事件实时描多层半透明描边（见 BeginLaserLive）。
        // 抬笔后照旧交给 AddLaserGlow 换成完整的一套「外晕 + 白芯」。
        // 「不自动消失」时激光笔就是普通笔，走活动层的正常书写链路，不碰这里。
        if (page.LaserInk is { } laserInk)
        {
            var wantLaser = laser && LicenseGate.CanEdit;
            var lp = laserInk.InkPresenter;

            // 0.9.75：同上，激光层恒为 None，值没变就别再写原生属性。
            if (lp.InputDeviceTypes != CoreInputDeviceTypes.None)
                lp.InputDeviceTypes = CoreInputDeviceTypes.None;

            // 激光层是整页最大的一块，盖在最上面；它自己不吃指针，
            // 笔要能穿过去落到 Frame 上，命中测试必须恒关。
            laserInk.IsHitTestVisible = false;

            // Collapsed 的元素同样参与不了命中，激光工具下必须可见。
            // 顺手复位「上一轮淡出留下的半透明」——不复位的话下一串字整串发灰；
            // 只有在淡出进行中（这一页还在批次表里）才保留当前透明度，
            // 否则切走再切回来的那一瞬间，正淡出的笔迹会「复活」闪一下。
            if (wantLaser)
            {
                if (laserInk.Visibility != Visibility.Visible)
                    laserInk.Visibility = Visibility.Visible;

                if (laserInk.Opacity < 1
                    && !_laserBatches.Any(b => ReferenceEquals(b.Page, page)))
                    laserInk.Opacity = 1;

                // 光晕画布同理：淡出中途切走再回来，别让半透明的笔迹「复活」闪一下
                if (page.LaserGlowLayer is { } glow
                    && glow.Opacity < 1
                    && !_laserBatches.Any(b => ReferenceEquals(b.Page, page)))
                    glow.Opacity = 1;
            }

            if (lp.InputProcessingConfiguration.Mode != mode)
                lp.InputProcessingConfiguration.Mode = mode;
        }
    }

    /// <summary>画布当前是否可写（上一轮真正设下去的值），见 SetCanvasInputEnabled。</summary>
    private bool _canvasInputEnabled = true;

    /// <summary>上一次是否连页面命中一起挡掉了，见 SetCanvasInputEnabled。</summary>
    private bool _canvasHostBlocked = false;

    /// <summary>
    /// 三个大小不同的圆点：直径反映各自的实际粗细，选中态跟着当前档走。
    /// 0.9.121：橡皮模式下这三个点改画橡皮的前三档（第四档在橡皮图标小窗里），
    /// 颜色也换成强调色，免得用户误以为调的还是笔尖。
    /// </summary>
    private void SyncWidthUi()
    {
        var wasSyncing = _syncingToolUi;
        _syncingToolUi = true;

        var dots = new[] { WidthDot0, WidthDot1, WidthDot2 };
        var circles = new[] { WidthCircle0, WidthCircle1, WidthCircle2 };
        var eraserMode = _tool == ToolKind.Eraser;
        var penTips = new[] { "细 · 再点一次调粗细", "中 · 再点一次调粗细", "粗 · 再点一次调粗细" };
        var ink = eraserMode
            ? Res("Accent")
            : new SolidColorBrush(IconInk(_toolColors.TryGetValue(_tool, out var c)
                ? c
                : Color.FromArgb(255, 0x1E, 0x1B, 0x17)));
        var active = eraserMode ? Math.Min(_eraserSizeIndex, dots.Length - 1) : _widthStep;

        for (var i = 0; i < dots.Length; i++)
        {
            var dot = dots[i];
            var circle = circles[i];
            if (dot is null || circle is null) continue;

            // 笔：档值 → 圆点直径，默认 2/4/8 DIP 约 7/10/17；
            // 橡皮：半径 6/12/22 DIP 约 7/10/15，封顶 18（按钮只有 38 宽）。
            var d = eraserMode
                ? Math.Clamp(3.0 + EraserRadii[i] * 0.55, 6.0, 18.0)
                : Math.Clamp(4.0 + _widthSteps[i] * 1.6, 6.0, 18.0);
            circle.Width = d;
            circle.Height = d;
            circle.Fill = ink;

            dot.IsChecked = i == active;
            ToolTipService.SetToolTip(dot, eraserMode
                ? $"橡皮{EraserSizeNames[i]} · 直径 {EraserRadii[i] * 2:0.#}"
                : penTips[i]);
        }

        _syncingToolUi = wasSyncing;
        SyncEraserBadge();
    }

    /// <summary>
    /// 工具图标、粗细圆点画的都是「笔的颜色」。
    /// 但墨黑笔在深色工具栏上等于隐身（黑图标压深底），所以深色下把过暗的颜色往白里掺，
    /// 掺到看得清为止 —— 既保住「这图标是哪支笔的颜色」，又不至于看不见。
    /// </summary>
    private static Color IconInk(Color color)
    {
        if (!ThemeService.IsDark) return color;

        // sRGB 相对亮度的近似值，够判断"暗不暗"了
        var lum = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255.0;
        const double floor = 0.58;
        if (lum >= floor) return color;

        var k = (floor - lum) / (1 - lum);
        return Color.FromArgb(color.A,
            (byte)(color.R + (255 - color.R) * k),
            (byte)(color.G + (255 - color.G) * k),
            (byte)(color.B + (255 - color.B) * k));
    }

    private static Color ParseHex(string hex)
    {
        hex = hex.TrimStart('#');
        return Color.FromArgb(255,
            Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex.Substring(2, 2), 16),
            Convert.ToByte(hex.Substring(4, 2), 16));
    }

    /// <summary>
    /// 按当前生效主题取一个画刷。
    /// 颜色都在 ThemeDictionaries 里，直接索引 Application.Resources 会扑空，
    /// 统一走 ThemeService（它知道现在是深色还是浅色）。
    /// </summary>
    private static Brush Res(string key) => ThemeService.Brush(key);

    /// <summary>图标字体。XAML 里用 {StaticResource IconFont}，代码里用这个，保证是同一种字体。</summary>
    private static FontFamily IconFace => (FontFamily)Application.Current.Resources["IconFont"];

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null || _active.Pages.Count == 0) return;

        var page = PageOf(_pageIndex);
        if (page is null) return;

        // 清空本页 = 清掉所有图层的笔迹 + 文字 + 图片
        var all = new List<InkStroke>();
        foreach (var layer in page.Layers)
            if (layer.Container is { } c) all.AddRange(c.GetStrokes());

        var texts = page.Texts.ToList();
        var images = page.Images.ToList();

        if (all.Count == 0 && texts.Count == 0 && images.Count == 0) return;

        var dialog = new FocusDialog
        {
            Title = $"清空第 {_pageIndex + 1} 页",
            Content = "本页所有图层、美化后的文字和图片都会被删除，可以用撤销恢复。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 分析可能正在跑：它用的是清空之前的笔画快照，回来会把文字摆到空页上
        _beautifyTimer?.Stop();
        _beautifyPage = null;
        _beautifyEpoch++;

        Record(new UndoStep
        {
            Page = _pageIndex,
            Removed = all,
            TextRemoved = texts,
            // 图片按「删除」记：撤销时把对象放回页面，几何用快照恢复
            ImageChanges = [.. images.Select(i => new ImageChange(i, i.Clone(), null))]
        });

        foreach (var layer in page.Layers)
            layer.Container?.Clear();

        // 激光笔迹也算这一页的内容（虽然不入撤销、不进存档），一起清掉
        ClearLaserLayer(page);

        page.Texts.Clear();
        page.RestoredIds.Clear();

        // 0.9.18：清空 = 这一页的墨迹全没了，判定记账也跟着作废。
        // 不清的话新写的笔画万一撞到旧 id，会被当成「已判定过」而永远不美化。
        page.BeautifySettled.Clear();

        RenderTexts(page);

        if (images.Count > 0)
        {
            page.Images.Clear();
            RenderImages(page);
            if (_selImage is not null && ReferenceEquals(page, _selImagePage)) DeselectImage();
        }

        MarkDirty(_pageIndex);
    }

    // ==================== 快捷键 ====================

    private async void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        // 首页快捷键（1.3.0）：Ctrl+K 聚焦搜索。
        // 编辑页的工具快捷键与这里无关，所以先处理首页再按原逻辑退出。
        if (HomeView.Visibility == Visibility.Visible)
        {
            if (ctrl && e.Key == Windows.System.VirtualKey.K)
            {
                e.Handled = true;
                SearchBox?.Focus(FocusState.Programmatic);
            }
            return;
        }

        // 编辑页以外的视图不需要画笔快捷键
        if (EditorView.Visibility != Visibility.Visible || _active is null) return;

        // 1.8.17：正在文本框里打字时，键盘全部让给输入框（字符、输入法、框内 Ctrl+Z 都归它）。
        // 这里只兜底 Esc / Enter 收尾，且必须在下面的工具快捷键之前 —— 否则打个数字就把笔换了。
        if (_textEditBox is not null)
        {
            if (e.Key is Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                CommitTextEdit();
            }

            return;
        }

        if (ctrl)
        {
            switch (e.Key)
            {
                case Windows.System.VirtualKey.Z: Undo(); e.Handled = true; return;
                case Windows.System.VirtualKey.Y: Redo(); e.Handled = true; return;
                case Windows.System.VirtualKey.O:
                    e.Handled = true;
                    await PickAndImportPdfAsync();
                    return;

                case Windows.System.VirtualKey.I:
                    e.Handled = true;
                    await PickAndInsertImageAsync();
                    return;
                case Windows.System.VirtualKey.W:
                    e.Handled = true;
                    await CloseSessionAsync(_active);
                    return;

                // 0.9.89：tooltip 上写了很久的 Ctrl+E 终于接上了 —— 整本直接导出，
                // 选页导出走工具栏按钮（会先弹范围框）。
                case Windows.System.VirtualKey.E:
                    e.Handled = true;
                    await ExportAllQuickAsync();
                    return;

                // 缩放：Ctrl + / - / 0
                case Windows.System.VirtualKey.Add:
                case (Windows.System.VirtualKey)0xBB:      // 主键盘的 =
                    e.Handled = true;
                    ZoomAt(NextZoomStep(+1), ViewportCenter);
                    return;
                case Windows.System.VirtualKey.Subtract:
                case (Windows.System.VirtualKey)0xBD:      // 主键盘的 -
                    e.Handled = true;
                    ZoomAt(NextZoomStep(-1), ViewportCenter);
                    return;
                case Windows.System.VirtualKey.Number0:
                    e.Handled = true;
                    ZoomAt(1.0, ViewportCenter);
                    return;
            }
            return;
        }

        switch (e.Key)
        {
            // 数字键 → 工具按钮的映射。集中在这里，和工具栏 tooltip 里的 (n) 必须一一对应。
            // 0.9.25：钢笔回归，快捷键 2 重新启用（0.6.1 之后一直留空）。
            case Windows.System.VirtualKey.Number1: ToolCalligraphy.IsChecked = true; break;
            case Windows.System.VirtualKey.Number2: ToolPen.IsChecked = true; break;
            case Windows.System.VirtualKey.Number3: ToolBallpoint.IsChecked = true; break;
            case Windows.System.VirtualKey.Number4: ToolHighlighter.IsChecked = true; break;
            case Windows.System.VirtualKey.Number5: ToolLaser.IsChecked = true; break;
            case Windows.System.VirtualKey.Number6: ToolEraser.IsChecked = true; break;
            case Windows.System.VirtualKey.Number7: ToolLasso.IsChecked = true; break;
            case Windows.System.VirtualKey.Number8: ToolImage.IsChecked = true; break;
            case Windows.System.VirtualKey.Number9: ToolShape.IsChecked = true; break;
            case Windows.System.VirtualKey.L: RulerToggle.IsChecked = !RulerToggle.IsChecked; break;
            case Windows.System.VirtualKey.T: ToolText.IsChecked = true; break;   // 1.8.17：文本框

            // 套索选中后按删除：这是最顺手的删法（图形上也有同样的按钮）
            case Windows.System.VirtualKey.Delete:
            case Windows.System.VirtualKey.Back:
                if (_snapPage is not null)
                {
                    e.Handled = true;
                    DeleteSnapSelection();
                    break;
                }
                if (_selImage is not null)
                {
                    e.Handled = true;
                    DeleteSelectedImage();
                    break;
                }

                if (_lassoStrokes.Count == 0 && _lassoTexts.Count == 0 && _lassoImages.Count == 0)
                {
                    // PDF 区域里没有可删的东西，但 Delete 至少该把选中收掉 ——
                    // 什么都不做会让人以为键盘失灵
                    if (_lassoPdfRegion is not null) ClearLasso();
                    break;
                }
                e.Handled = true;
                DeleteLassoSelection();
                break;

            case Windows.System.VirtualKey.PageUp:
                e.Handled = true;
                ScrollToPage(_pageIndex - 1);
                break;
            case Windows.System.VirtualKey.PageDown:
                e.Handled = true;
                ScrollToPage(_pageIndex + 1);
                break;
            case Windows.System.VirtualKey.Escape:
                e.Handled = true;
                // 逐层退：预览面板 → 取消选中（图片 / 套索）→ 回首页
                if (ThumbPanel.Visibility == Visibility.Visible) CloseThumbs();
                else if (_selImage is not null) DeselectImage();
                else if (_snapPage is not null) HideSnapHandles();
                else if (_lassoStrokes.Count > 0 || _lassoTexts.Count > 0 || _lassoImages.Count > 0
                         || _lassoPdfRegion is not null) ClearLasso();
                else ShowHome();
                break;

            // 触屏没有滚轮，键盘上下键是最好的补充
            case Windows.System.VirtualKey.Down:
                e.Handled = true;
                SetScroll(_scrollY + 120);
                break;
            case Windows.System.VirtualKey.Up:
                e.Handled = true;
                SetScroll(_scrollY - 120);
                break;
        }
    }

    // ==================== 主题与设置 ====================

    /// <summary>
    /// 换主题。XAML 里用 ThemeResource 的会自动跟着变，
    /// 但代码里手动赋过色的控件是"拍快照"，得靠 <see cref="RefreshThemeVisuals"/> 重刷。
    /// </summary>
    private void ApplyTheme(ThemeMode mode, bool save)
    {
        ThemeService.Apply(Root, mode);

        if (save) AppSettings.SetTheme(ThemeService.ToKey(mode));

        // 标题栏三颗按钮是系统画的，只认系统主题，不认 Root.RequestedTheme，
        // 不管的话「系统浅色 + 应用深色」时关闭按钮是黑的，压在深色工具栏上看不见
        SyncTitleBarButtons();

        RefreshThemeVisuals();

        // 0.9.54：纸底 + 墨迹 + 美化文字不归 ThemeResource 管，单独重刷。
        // fire-and-forget：里面会等合成层稳定，绝不能阻塞设置弹窗的关闭。
        _ = ApplyContentThemeAsync();
    }

    /// <summary>按当前主题给系统的窗口按钮（最小化/最大化/关闭）配色。</summary>
    private void SyncTitleBarButtons()
    {
        try
        {
            var bar = AppWindow.TitleBar;
            var dark = ThemeService.IsDark;

            var ink = dark ? Color.FromArgb(255, 0xE9, 0xE9, 0xF0) : Color.FromArgb(255, 0x1D, 0x1D, 0x22);
            var idle = dark ? Color.FromArgb(255, 0x70, 0x70, 0x7E) : Color.FromArgb(255, 0x9C, 0x9C, 0xA9);

            bar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;

            bar.ButtonForegroundColor = ink;
            bar.ButtonInactiveForegroundColor = idle;
            bar.ButtonHoverForegroundColor = dark ? Microsoft.UI.Colors.White : ink;
            bar.ButtonPressedForegroundColor = dark ? Microsoft.UI.Colors.White : ink;

            bar.ButtonHoverBackgroundColor = dark
                ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x14, 0x00, 0x00, 0x00);
            bar.ButtonPressedBackgroundColor = dark
                ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x20, 0x00, 0x00, 0x00);
        }
        catch (Exception ex)
        {
            InkProbe.Log("titlebar theme failed " + ex.Message);
        }
    }

    /// <summary>
    /// 把"代码赋色"的控件重新取一遍色。切换主题后必须调，否则会留下上一套的残色：
    /// 工具栏按钮的选中底、标签标题、尺子按钮、首页卡片与导航选中项，都是构建时写死的画刷。
    /// </summary>
    private void RefreshThemeVisuals()
    {
        try
        {
            // 首页卡片、文件夹/标签计数、导航选中底全在里面重建
            RefreshLibraryUi();
        }
        catch (Exception ex)
        {
            InkProbe.Log("theme refresh home failed " + ex.Message);
        }

        SetBeautifyButtonLit(_beautify);

        // 工具图标、粗细圆点用的是笔色，深色下要重新算一遍提亮值
        SyncToolUi();
        SyncWidthUi();

        RulerToggle.Background = Ruler.Visibility == Visibility.Visible
            ? Res("AccentSoft")
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        foreach (var session in _sessions)
        {
            if (session.TabCloseImage is { } closeImage) closeImage.Source = ChromeCloseBitmap();
            if (session.TitleText is not { } title) continue;
            var isActive = ReferenceEquals(session, _active);
            title.Foreground = Res(isActive ? "Accent" : "TabIdleText");
            title.FontWeight = isActive
                ? Microsoft.UI.Text.FontWeights.SemiBold
                : Microsoft.UI.Text.FontWeights.Normal;
        }
    }

    private async void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ShowSettingsDialogAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("设置打不开", ex.Message);
        }
    }

    /// <summary>
    /// 自检：深色主题到底有没有落到控件上。
    /// 光看 <c>Res()</c> 返回值不够——那只是"查表查到了"，
    /// 真正的风险是 XAML 里还留着 StaticResource，切了主题也不动。
    /// 所以这里读的是控件的实际画刷。
    /// </summary>
    public async Task ThemeProbeForTestAsync()
    {
        var log = new System.Text.StringBuilder("THEME-PROBE");
        var saved = ThemeService.Current;

        try
        {
            ApplyTheme(ThemeMode.Dark, save: false);
            await Task.Delay(220);   // 让 ThemeResource 重解析落地

            log.Append($" | dark actual={Root.ActualTheme}"
                       + $" cur={ThemeService.Current} isDark={ThemeService.IsDark}"
                       + $" sys={Application.Current.RequestedTheme}"
                       + $" keys=[{string.Join(',', Application.Current.Resources.ThemeDictionaries.Keys)}]"
                       + $" root={Hex(Root.Background)}"
                       + $" sidebar={Hex(SideBar.Background)}"
                       + $" editor={Hex(EditorView.Background)}"
                       + $" title={Hex(SectionTitle.Foreground)}"
                       + $" tabs={Hex(TabCountText.Foreground)}"
                       + $" text={Hex(Res("TextPrimary"))}"
                       + $" accent={Hex(Res("AccentSoft"))}"
                       + $" paper={Hex(Res("Paper"))}"
                       + $" icon={Hex(Res("IconNormal"))}");

            // Collapsed 的元素不参与主题传播（ThemeResource 要等首次渲染才求值），
            // 所以上面读到的标签栏颜色还是浅色。让编辑页显形一次再读，确认真到了深色。
            var wasVisible = EditorView.Visibility;
            EditorView.Visibility = Visibility.Visible;
            await Task.Delay(120);
            log.Append($" | shown tabs={Hex(TabCountText.Foreground)}"
                       + $" tabbar={Hex(FindTabBar()?.Background)}");
            EditorView.Visibility = wasVisible;

            ApplyTheme(ThemeMode.Light, save: false);
            await Task.Delay(220);

            log.Append($" | light actual={Root.ActualTheme}"
                       + $" sidebar={Hex(SideBar.Background)}"
                       + $" title={Hex(SectionTitle.Foreground)}"
                       + $" text={Hex(Res("TextPrimary"))}"
                       + $" accent={Hex(Res("AccentSoft"))}");
        }
        catch (Exception ex)
        {
            log.Append(" | fail " + ex.Message);
        }
        finally
        {
            // 别把自检用的主题留在用户设置里
            ApplyTheme(saved, save: false);
            await Task.Delay(120);
        }

        log.Append($" | restored={ThemeService.Current}/{Root.ActualTheme}");
        InkProbe.Log(log.ToString());
        Title = "PROBE " + log;
    }

    private static string Hex(Brush? brush) =>
        brush is SolidColorBrush { Color: var color } ? $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}" : "-";

    /// <summary>标签栏那一格（编辑页第一行）。自检只想读它的底色。</summary>
    private Panel? FindTabBar()
    {
        // TabStrip → ScrollViewer → 标签栏 Grid
        DependencyObject? current = TabStrip;
        while (current is not null)
        {
            if (current is Grid grid) return grid;
            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    /// <summary>
    /// 自检：插一张图、选中它，把编辑页渲染成 PNG —— 用来确认
    /// 「选中框 / 四角手柄 / 顶部旋转柄 / 图片在纸上」这套视觉真的对。
    /// 图片是普通 XAML 元素，RenderTargetBitmap 能抓到（墨迹在合成层抓不到，这里也没墨迹）。
    /// </summary>
    public async Task ImageShotForTestAsync(string imagePath, string outputPath)
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(title: "图片演示", paper: PaperKind.Grid);
            await OpenEntryAsync(entry);
            await Task.Delay(900);

            await InsertImageAsync(imagePath);
            await Task.Delay(500);

            if (_selImage is { } image && _selImagePage is { } page)
            {
                // 摆得像「贴进笔记里的样子」：占七成宽，落在页面上方
                image.W = page.W * 0.62;
                image.H = image.W * (image.NaturalH > 0
                    ? (double)image.NaturalH / image.NaturalW
                    : 0.75);
                image.X = page.W / 2;
                image.Y = page.H * 0.34;
                image.Angle = 0;

                UpdateImageElement(page, image);
                UpdateImageOverlay();
            }

            await Task.Delay(600);

            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(Root);

            var pixels = (await bitmap.GetPixelsAsync()).ToArray();

            using var file = File.Create(outputPath);
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                file.AsRandomAccessStream());

            encoder.SetPixelData(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

            await encoder.FlushAsync();

            InkProbe.Log($"IMAGE-SHOT {bitmap.PixelWidth}x{bitmap.PixelHeight} -> {outputPath}");

            // 演示用的笔记不留在库里
            if (_active is { } closing) await CloseSessionAsync(closing);
            NoteLibrary.Current.DeleteForever(entry);
            RefreshLibraryUi();

            InkProbe.Log("IMAGE-SHOT done");
        }
        catch (Exception ex)
        {
            InkProbe.Log("IMAGE-SHOT fail " + ex);
        }
    }


    /// <summary>
    /// 自检：把当前界面按指定主题渲染成 PNG。
    /// 不用抓屏——RenderTargetBitmap 是让 XAML 自己重画一遍，
    /// 拿到的就是布局后的真实像素（墨迹在合成层，抓不到，但首页没有墨迹）。
    /// </summary>
    public async Task ThemeShotForTestAsync(string themeKey, string outputPath, string view = "home")
    {
        try
        {
            ApplyTheme(ThemeService.Parse(themeKey), save: false);
            await Task.Delay(500);   // 等主题重解析 + 首页重建落地

            if (view == "editor")
            {
                // 编辑页的工具栏几乎全是代码赋色，必须单独看一眼
                var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
                if (entry is not null)
                {
                    await OpenEntryAsync(entry);
                    await Task.Delay(2200);   // 等页面、底图、墨迹层都挂上
                }
            }
            else if (view == "settings")
            {
                var opening = ShowSettingsDialogAsync();
                await Task.Delay(700);
                _ = opening;   // 面板开着不关，截完由进程退出收尾
            }

            // 对话框在独立的 Popup 里，抓 Root 是抓不到的，得抓 Popup 的 Child
            FrameworkElement target = Root;
            if (view == "settings")
            {
                target = Microsoft.UI.Xaml.Media.VisualTreeHelper
                    .GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .Select(p => p.Child)
                    .OfType<FrameworkElement>()
                    .FirstOrDefault() ?? Root;
            }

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
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

            await encoder.FlushAsync();

            InkProbe.Log($"THEME-SHOT {themeKey} {bitmap.PixelWidth}x{bitmap.PixelHeight} -> {outputPath}");
            Title = $"PROBE THEME-SHOT {themeKey} {bitmap.PixelWidth}x{bitmap.PixelHeight}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("THEME-SHOT fail " + ex);
        }
    }

    /// <summary>
    /// 自检（0.9.15）：把工具栏那一行按几种墨色各渲染一张 PNG，用来核对
    /// 「笔的图标是不是真的跟着墨色变了」。用法：<c>--pen-icon-shot=&lt;目录&gt;</c>
    ///
    /// <para>
    /// 只渲染 <c>EditorBarInner</c> 而不是整个窗口：工具栏是固定 56 高的横条，
    /// 渲染它拿到的就是 1:1 的真实像素，几张图能直接拼起来对比，不用再裁。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 自检会临时改四支笔的颜色，结束时必须原样还回去（用户自己的配色不能被自检吃掉）。
    /// </para>
    /// </summary>
    public async Task PenIconShotForTestAsync(string outDir)
    {
        var backup = _toolColors.ToDictionary(kv => kv.Key, kv => kv.Value);
        var beforeTheme = ThemeService.Current;

        try
        {
            Directory.CreateDirectory(outDir);

            // 工具栏只在编辑页存在
            var entry = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
            if (entry is not null && _active is null)
            {
                await OpenEntryAsync(entry);
                await Task.Delay(2200);
            }

            async Task Shoot(string name)
            {
                SyncToolUi();
                await Task.Delay(420);   // 等染色位图解码完 + 布局刷新

                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await bitmap.RenderAsync(EditorBarInner);

                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                var path = System.IO.Path.Combine(outDir, name + ".png");

                using (var file = File.Create(path))
                {
                    var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                        Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                        file.AsRandomAccessStream());

                    encoder.SetPixelData(
                        Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                        Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                        (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

                    await encoder.FlushAsync();
                }

                InkProbe.Log($"PEN-ICON-SHOT {name} {bitmap.PixelWidth}x{bitmap.PixelHeight} -> {path}");
            }

            (string Name, string? Hex)[] cases =
            [
                ("01-default", null),          // 各笔自己的颜色（黑/黑/琥珀/红）
                ("02-black", "#1E1B17"),
                ("03-red", "#C0392B"),
                ("04-indigo", "#2F5876"),
                ("05-green", "#3F6B4E"),
                ("06-amber", "#E8A33D"),
            ];

            foreach (var (name, hex) in cases)
            {
                if (hex is null)
                {
                    foreach (var key in backup.Keys) _toolColors[key] = backup[key];
                }
                else
                {
                    var c = ParseHex(hex);
                    foreach (var key in _toolColors.Keys.ToList()) _toolColors[key] = c;
                }

                await Shoot(name);
            }

            // 深色主题再来一遍：黑笔放在深底上最容易「隐身」，
            // 必须确认 IconInk 的提亮在这条链路上也生效（图标不是 FontIcon，不走 Foreground）。
            ApplyTheme(ThemeService.Parse("Dark"), save: false);
            await Task.Delay(600);

            foreach (var key in backup.Keys) _toolColors[key] = backup[key];
            await Shoot("07-dark-default");

            var darkInk = ParseHex("#1E1B17");
            foreach (var key in _toolColors.Keys.ToList()) _toolColors[key] = darkInk;
            await Shoot("08-dark-black");

            Title = "PROBE PEN-ICON-SHOT done";
        }
        catch (Exception ex)
        {
            InkProbe.Log("PEN-ICON-SHOT fail " + ex);
        }
        finally
        {
            foreach (var (key, value) in backup) _toolColors[key] = value;

            // 自检改过的主题和笔色都要还回去，别把用户自己的设置留在截图状态
            ApplyTheme(beforeTheme, save: false);
            SyncToolUi();
        }
    }

    /// <summary>
    /// 自检（0.6.0）：把封面相关的三处界面各渲染一张 PNG，用来核对
    /// 「新建对话框里的 32 张封面网格 / 更换封面弹窗 / PDF 卡片首页缩略图」。
    /// 用法：--cover-shot=&lt;png&gt;|home / new / pick
    /// </summary>
    public async Task CoverShotForTestAsync(string outputPath, string mode)
    {
        try
        {
            // home 要多等：PDF 缩略图是后台一张张补的，补完还要等 BitmapImage 解码
            await Task.Delay(mode == "home" ? 7000 : 1200);

            // sheet：把 32 张设计封面按 4 行 × 8 列排一张大图，一次看全，不用滚首页。
            // 放进 Popup 而不是替换 Root 内容——替换会把 Ink 初始化搅乱。
            FrameworkElement? sheetRoot = null;
            if (mode == "sheet")
            {
                var grid = new Grid
                {
                    Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                    Padding = new Thickness(12),
                    RowSpacing = 10,
                    ColumnSpacing = 10
                };
                for (var c = 0; c < CoverPhotos.PerGroup; c++)
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                for (var r = 0; r < CoverPhotos.GroupCount; r++)
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                // 新封面 Id 在 300..331，必须走 IdOf 查表
                for (var g = 0; g < CoverPhotos.GroupCount; g++)
                    for (var s = 0; s < CoverPhotos.PerGroup; s++)
                    {
                        var cell = CoverPhotos.Sample(CoverPhotos.IdOf(g, s), 168, 210, 8);
                        Grid.SetRow(cell, g);
                        Grid.SetColumn(cell, s);
                        grid.Children.Add(cell);
                    }

                var popup = new Microsoft.UI.Xaml.Controls.Primitives.Popup
                {
                    XamlRoot = Root.XamlRoot,
                    Child = grid,
                    IsOpen = true
                };
                _ = popup;
                await Task.Delay(700);
                sheetRoot = grid;
            }

            if (mode == "new")
            {
                _ = CreateNoteAndOpenAsync();
                await Task.Delay(1600);
            }
            else if (mode == "pick")
            {
                var note = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.IsPdf && !n.Trashed);
                if (note is not null)
                {
                    _ = Views.CoverPicker.ShowAsync(Root.XamlRoot, note.CoverId);
                    await Task.Delay(1600);
                }
            }
            else if (mode.StartsWith("folder:", StringComparison.Ordinal))
            {
                // 用于核对文件夹视图（返回按钮、居中日期、简洁卡片）
                NavigateToFolder(mode["folder:".Length..]);
                await Task.Delay(1200);
            }
            else if (mode == "tags")
            {
                // 用于核对标签选择器（已有标签、已选标签、输入新标签）
                var note = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
                if (note is not null)
                {
                    _ = Views.TagPicker.ShowAsync(Root.XamlRoot, note);
                    await Task.Delay(1600);
                }
            }

            FrameworkElement target = sheetRoot ?? Root;
            if (sheetRoot is null && mode != "home")
            {
                // 对话框在独立 Popup 里，抓 Root 抓不到
                target = Microsoft.UI.Xaml.Media.VisualTreeHelper
                    .GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .Select(p => p.Child)
                    .OfType<FrameworkElement>()
                    .FirstOrDefault() ?? Root;
            }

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
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

            await encoder.FlushAsync();

            InkProbe.Log($"COVER-SHOT {mode} {bitmap.PixelWidth}x{bitmap.PixelHeight} -> {outputPath}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("COVER-SHOT fail " + ex);
        }
    }

    // ==================== 商店截图的板书笔迹 ====================

    /// <summary>
    /// 自检（0.6.0）：打开第一本笔记，往第 1 页程序化注入一页「板书」。
    /// 只为商店列表图用 —— 手写应用的商品图如果是空白网格纸，等于什么都没展示。
    ///
    /// ⚠️ 只注入、不截图：InkCanvas 的笔迹在合成层，<see cref="Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap"/>
    /// 抓出来是空白纸（实测量到 strokes=20 但图上什么都没有）。截图交给外部 PrintWindow。
    /// </summary>
    public async Task DemoInkForTestAsync()
    {
        try
        {
            var note = NoteLibrary.Current.Notes
                .Where(n => !n.IsPdf && !n.Trashed)
                .OrderByDescending(n => n.UpdatedAt)
                .FirstOrDefault();
            if (note is null) { InkProbe.Log("DEMO-INK no note"); return; }

            await OpenEntryAsync(note);
            await Task.Delay(2400);

            var session = _active;
            if (session is null || session.Pages.Count == 0)
            {
                InkProbe.Log("DEMO-INK no session");
                return;
            }

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            await Task.Delay(400);

            var container = ActiveLayerOf(page).Container;
            if (container is null)
            {
                InkProbe.Log("DEMO-INK no container");
                return;
            }

            // 用 InkCanvas 自己的尺寸做坐标基准（page.W/H），不是 ActualWidth：
            // 笔迹是「页内坐标」，跟屏幕上的缩放无关
            var w = page.W > 10 ? page.W : 793.0;
            var h = page.H > 10 ? page.H : 1123.0;

            var attrs = new InkDrawingAttributes
            {
                Color = Windows.UI.Color.FromArgb(255, 32, 38, 44),
                Size = new Windows.Foundation.Size(3.0, 3.0),
                FitToCurve = true,
                IgnorePressure = true,
                PenTip = PenTipShape.Circle,
            };

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attrs);

            var made = 0;
            foreach (var pts in DemoBoardStrokes(w, h))
            {
                if (pts.Count < 2) continue;
                // CreateStrokeFromInkPoints 要的是 InkPoint（点 + 压力），不是裸 Point
                var inkPts = new List<InkPoint>(pts.Count);
                foreach (var p in pts) inkPts.Add(new InkPoint(p, 0.5f));

                container.AddStroke(builder.CreateStrokeFromInkPoints(
                    inkPts, System.Numerics.Matrix3x2.Identity));
                made++;
            }

            _active?.Dirty.Add(page.Index);
            InkProbe.Log($"DEMO-INK strokes={made} total={container.GetStrokes().Count} " +
                         $"canvas={page.Ink?.ActualWidth:F0}x{page.Ink?.ActualHeight:F0} page={w:F0}x{h:F0}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("DEMO-INK fail " + ex);
        }
    }

    /// <summary>
    /// 自检（0.9.80）：复现「打开 → 回首页 → 再打开同一本」这条崩溃路径。
    ///
    /// <para>
    /// 用户实际崩溃序列：在 4 页笔记里写、关标签回首页，1.8 秒后再点开同一本，
    /// 日志停在 BUILD 之后那一帧（Microsoft.UI.Xaml.dll / 0xC000027B / 0x3ad68d）。
    /// 这个探针把那段动作压缩成循环，跑得通不代表绝对不崩，但能证明「建页/挂载/释放」
    /// 已经被拆到不同帧里，不再是同帧并发。
    /// </para>
    /// </summary>
    public async Task ReopenProbeForTestAsync()
    {
        try
        {
            var note = NoteLibrary.Current.Notes
                .Where(n => !n.IsPdf && !n.Trashed)
                .OrderByDescending(n => n.UpdatedAt)
                .FirstOrDefault();
            if (note is null)
                note = NoteLibrary.Current.CreateNote(null, "重开自检", PaperKind.Grid);

            for (var round = 1; round <= 5; round++)
            {
                await OpenEntryAsync(note);
                await Task.Delay(500);

                // 每轮真的写三笔：只建页面不写墨迹的话，会漏掉「墨迹序列化 → 重开恢复」这条路径，
                // 而用户崩溃的那本笔记第 1 页有 281 条笔迹。
                if (_active is { Pages.Count: > 0 } session)
                {
                    var page = session.Pages[0];
                    await EnsurePageInkAsync(session, page);
                    if (ActiveLayerOf(page).Container is { } container)
                    {
                        var builder = new InkStrokeBuilder();
                        builder.SetDefaultDrawingAttributes(CurrentInkAttributes());
                        for (var k = 0; k < 3; k++)
                        {
                            var y = 80 + k * 40;
                            var pts = Enumerable.Range(0, 12)
                                .Select(i => new InkPoint(
                                    new Windows.Foundation.Point(60 + i * 18, y + (i % 2 == 0 ? 0 : 14)), 0.5f))
                                .ToList();
                            container.AddStroke(builder.CreateStrokeFromInkPoints(
                                pts, System.Numerics.Matrix3x2.Identity));
                        }
                        _active.Dirty.Add(page.Index);
                    }
                }

                var pages = _active?.Pages.Count ?? 0;
                if (_active is { } closing) await CloseSessionAsync(closing);
                await Task.Delay(1200);   // 模拟「在首页停一下再点开」

                InkProbe.Log($"REOPEN round={round} pages={pages} " +
                             $"sessions={_sessions.Count} active={(_active is null ? "null" : _active.Entry.Title)}");
            }

            InkProbe.Log($"REOPEN done rounds=5 sessions={_sessions.Count}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("REOPEN fail " + ex);
        }
    }

    /// <summary>
    /// 自检（0.9.79）：切到荧光笔，用真实笔尖属性注入三条笔迹（横线 / 折线 / 波浪），
    /// 留在屏幕上供外部截图核对「圆头」。
    ///
    /// <para>
    /// 笔迹必须用 <see cref="CurrentInkAttributes"/> 建，不能手写 attrs ——
    /// 否则验的是探针，不是用户真正落笔会得到的东西。末端的圆角和折角处最能区分圆头/扁头。
    /// </para>
    /// </summary>
    public async Task HighlighterProbeForTestAsync()
    {
        try
        {
            var note = NoteLibrary.Current.Notes
                .Where(n => !n.IsPdf && !n.Trashed)
                .OrderByDescending(n => n.UpdatedAt)
                .FirstOrDefault();
            if (note is null)
                note = NoteLibrary.Current.CreateNote(null, "荧光笔自检", PaperKind.Blank);

            await OpenEntryAsync(note);
            await Task.Delay(2200);

            ToolHighlighter.IsChecked = true;   // 走真实 Tool_Checked，连带把笔尖属性配到页面
            await Task.Delay(400);

            var session = _active;
            if (session is null || session.Pages.Count == 0) { InkProbe.Log("HL-PROBE no session"); return; }

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            await Task.Delay(300);

            var container = ActiveLayerOf(page).Container;
            if (container is null) { InkProbe.Log("HL-PROBE no container"); return; }

            var attrs = CurrentInkAttributes();
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attrs);

            var w = page.W > 10 ? page.W : 793.0;
            var h = page.H > 10 ? page.H : 1123.0;
            var y0 = h * 0.22;

            // 三条：横向直线、Z 字折线、正弦波浪。折角与末端是圆头/扁头的分水岭。
            var shapes = new List<List<Windows.Foundation.Point>>
            {
                Enumerable.Range(0, 40)
                    .Select(i => new Windows.Foundation.Point(w * 0.12 + i * (w * 0.76 / 39), y0))
                    .ToList(),
                Enumerable.Range(0, 40)
                    .Select(i => new Windows.Foundation.Point(
                        w * 0.12 + i * (w * 0.76 / 39),
                        y0 + h * 0.18 + (i / 10 % 2 == 0 ? 0 : h * 0.11)))
                    .ToList(),
                Enumerable.Range(0, 60)
                    .Select(i => new Windows.Foundation.Point(
                        w * 0.12 + i * (w * 0.76 / 59),
                        y0 + h * 0.48 + Math.Sin(i / 4.0) * h * 0.05))
                    .ToList(),
            };

            var made = 0;
            foreach (var pts in shapes)
            {
                var inkPts = pts.Select(p => new InkPoint(p, 0.5f)).ToList();
                container.AddStroke(builder.CreateStrokeFromInkPoints(
                    inkPts, System.Numerics.Matrix3x2.Identity));
                made++;
            }

            _active?.Dirty.Add(page.Index);
            InkProbe.Log($"HL-PROBE strokes={made} tool={_tool} tip={attrs.PenTip} " +
                         $"size={attrs.Size.Width:F1}x{attrs.Size.Height:F1} highlighter={attrs.DrawAsHighlighter} " +
                         $"w={w:F0} h={h:F0}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("HL-PROBE fail " + ex);
        }
    }

    /// <summary>
    /// 自检（0.6.0）：注入板书后自己截一张（RenderTargetBitmap）。
    /// 墨迹抓不到，只用于快速确认布局；正式商品图走 <see cref="DemoInkForTestAsync"/> + PrintWindow。
    /// </summary>
    public async Task DemoShotForTestAsync(string outputPath)
    {
        try
        {
            var note = NoteLibrary.Current.Notes
                .Where(n => !n.IsPdf && !n.Trashed)
                .OrderByDescending(n => n.UpdatedAt)
                .FirstOrDefault();
            if (note is null) { InkProbe.Log("DEMO-SHOT no note"); return; }

            await OpenEntryAsync(note);
            await Task.Delay(2400);

            var session = _active;
            if (session is null || session.Pages.Count == 0)
            {
                InkProbe.Log("DEMO-SHOT no session");
                return;
            }

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            await Task.Delay(400);

            var container = ActiveLayerOf(page).Container;
            if (container is not null)
            {
                // 页面 Width/Height 是 A4 换算值；拿不到就按 595pt 兜底
                var w = page.Frame.ActualWidth > 10 ? page.Frame.ActualWidth : 793.0;
                var h = page.Frame.ActualHeight > 10 ? page.Frame.ActualHeight : 1123.0;

                var attrs = new InkDrawingAttributes
                {
                    Color = Windows.UI.Color.FromArgb(255, 32, 38, 44),
                    Size = new Windows.Foundation.Size(3.4, 3.4),
                    FitToCurve = true,
                    IgnorePressure = true,
                    PenTip = PenTipShape.Circle,
                };

                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(attrs);

                var made = 0;
                foreach (var pts in DemoBoardStrokes(w, h))
                {
                    if (pts.Count < 2) continue;
                    // CreateStrokeFromInkPoints 要的是 InkPoint（点 + 压力），不是裸 Point
                    var inkPts = new List<InkPoint>(pts.Count);
                    foreach (var p in pts) inkPts.Add(new InkPoint(p, 0.5f));

                    container.AddStroke(builder.CreateStrokeFromInkPoints(
                        inkPts, System.Numerics.Matrix3x2.Identity));
                    made++;
                }
                InkProbe.Log($"DEMO-SHOT strokes={made} total={container.GetStrokes().Count} page={w:F0}x{h:F0}");
            }

            await Task.Delay(1400);

            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(Root);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();

            using var file = File.Create(outputPath);
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                file.AsRandomAccessStream());

            encoder.SetPixelData(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

            await encoder.FlushAsync();
            InkProbe.Log($"DEMO-SHOT {bitmap.PixelWidth}x{bitmap.PixelHeight} -> {outputPath}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("DEMO-SHOT fail " + ex);
        }
    }

    /// <summary>一页物理板书的笔迹点集（页内坐标）。内容固定，便于截图可复现。</summary>
    private static List<List<Windows.Foundation.Point>> DemoBoardStrokes(double w, double h)
    {
        var list = new List<List<Windows.Foundation.Point>>();

        // 以 A4 为基准等比缩放，换纸张尺寸也不会跑出纸外
        double k = w / 793.0;
        double X(double v) => v * k;
        double Y(double v) => v * k;

        // ⚠️ 版面必须压在「纸内 0..~830」这一段：窗口客户区只有 810 DIP 高，
        // A4 纸 934 DIP 装不下，超出视口的笔迹会被裁掉（第一版把电路画到 872、手写行画到 1040，
        // 截图里就只剩半张图）。

        // ---- 1. 课题下划线（带一点起伏，像手画的）----
        var underline = new List<Windows.Foundation.Point>();
        for (var x = 96.0; x <= 432; x += 4)
            underline.Add(new Windows.Foundation.Point(X(x), Y(118) + Math.Sin(x / 26) * 1.6));
        list.Add(underline);

        // ---- 2. 坐标轴 ----
        double ox = 120, oy = 400, rx = 690;
        list.Add(Straight(X(ox), Y(oy), X(rx), Y(oy)));              // x 轴
        list.Add(Straight(X(ox), Y(oy), X(ox), Y(212)));             // y 轴
        list.Add(Straight(X(rx), Y(oy), X(rx - 18), Y(oy - 8)));     // x 箭头
        list.Add(Straight(X(rx), Y(oy), X(rx - 18), Y(oy + 8)));
        list.Add(Straight(X(ox), Y(212), X(ox - 8), Y(230)));        // y 箭头
        list.Add(Straight(X(ox), Y(212), X(ox + 8), Y(230)));

        // ---- 3. 正弦波：两个周期 ----
        var sine = new List<Windows.Foundation.Point>();
        for (var i = 0; i <= 260; i++)
        {
            var t = i / 260.0;
            var x = ox + t * (rx - ox);
            var y = oy - Math.Sin(t * Math.PI * 4) * 76;
            sine.Add(new Windows.Foundation.Point(X(x), Y(y)));
        }
        list.Add(sine);

        // ---- 4. 电路回路（矩形 + 电池 + 电阻）----
        double lx = 152, rxx = 548, ty = 530, by = 742;
        list.Add(Straight(X(lx), Y(ty), X(rxx), Y(ty)));
        list.Add(Straight(X(rxx), Y(ty), X(rxx), Y(by)));
        list.Add(Straight(X(rxx), Y(by), X(lx), Y(by)));
        list.Add(Straight(X(lx), Y(by), X(lx), Y(ty + 62)));
        list.Add(Straight(X(lx), Y(ty - 62), X(lx), Y(ty)));

        // 电池：两长一短
        var midY = (ty + by) / 2;
        list.Add(Straight(X(lx - 22), Y(midY - 26), X(lx + 22), Y(midY - 26)));
        list.Add(Straight(X(lx - 12), Y(midY + 2), X(lx + 12), Y(midY + 2)));
        list.Add(Straight(X(lx - 22), Y(midY + 26), X(lx + 22), Y(midY + 26)));

        // 顶边上画个电阻锯齿
        var zig = new List<Windows.Foundation.Point>();
        for (var i = 0; i <= 24; i++)
        {
            var t = i / 24.0;
            var x = 300 + t * 120;
            var y = ty + (i % 2 == 0 ? -16 : 16);
            zig.Add(new Windows.Foundation.Point(X(x), Y(y)));
        }
        list.Add(zig);

        // ---- 5. 一行「手写」----
        var line = new List<Windows.Foundation.Point>();
        for (var x = 152.0; x <= 626; x += 3.5)
        {
            var amp = 8.0 * Math.Sin(x / 11.0) + 3.4 * Math.Sin(x / 4.1);
            if ((int)(x / 92) % 2 == 1) continue;      // 断开一下，像字间距
            line.Add(new Windows.Foundation.Point(X(x), Y(772 - Math.Abs(amp) * 0.55)));
        }
        list.Add(line);

        // ---- 6. 圈注：把正弦波的峰圈一下 ----
        var circle = new List<Windows.Foundation.Point>();
        // 正弦两个峰的 x：120 + 570*0.125 = 191（第一个）、120 + 570*0.625 = 476（第二个）
        double ccx = 476, ccy = 322, rrx = 92, rry = 60;
        for (var i = 0; i <= 190; i++)
        {
            var a = i / 190.0 * Math.PI * 2 * 0.97;    // 差一点闭合，手画的圈
            circle.Add(new Windows.Foundation.Point(
                X(ccx + Math.Cos(a) * rrx),
                Y(ccy + Math.Sin(a) * rry)));
        }
        list.Add(circle);

        return list;
    }

    /// <summary>两点之间的直线点集（步长 3px，够 StrokeBuilder 拟合出平滑线）。</summary>
    private static List<Windows.Foundation.Point> Straight(double x1, double y1, double x2, double y2)
    {
        var pts = new List<Windows.Foundation.Point>();
        var len = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
        var n = Math.Max(2, (int)(len / 3));
        for (var i = 0; i <= n; i++)
        {
            var t = (double)i / n;
            pts.Add(new Windows.Foundation.Point(x1 + (x2 - x1) * t, y1 + (y2 - y1) * t));
        }
        return pts;
    }

    /// <summary>自检：设置面板能不能起、里面有几项，以及「设置 → 备份与还原」这个跳转会不会打架。</summary>
    public async Task SettingsDialogProbeForTestAsync()
    {
        InkProbe.Log("SETTINGS-DIALOG open");
        try
        {
            var task = ShowSettingsDialogAsync();
            // 6 秒是留给截图用的：600ms 够判定，但不够外面那个独立进程抓屏
            await Task.Delay(6000);

            var dialogs = FocusDialog.OpenCount;

            InkProbe.Log($"SETTINGS-DIALOG shown dialogs={dialogs} theme={ThemeService.Current}");
            Title = $"PROBE SETTINGS-DIALOG dialogs={dialogs} theme={ThemeService.Current}";

            FocusDialog.CloseAll();

            await task;
            InkProbe.Log("SETTINGS-DIALOG closed");

            // 设置里点「备份与还原」走的就是这条路：先收设置，隔一帧再开备份面板
            await Task.Delay(150);
            var backup = ShowBackupDialogAsync();
            await Task.Delay(700);

            var backupDialogs = FocusDialog.OpenCount;

            InkProbe.Log($"SETTINGS-DIALOG chain backup={backupDialogs}");
            Title = $"PROBE SETTINGS-DIALOG chain backup={backupDialogs}";

            FocusDialog.CloseAll();

            await backup;
            InkProbe.Log("SETTINGS-DIALOG backup closed");
        }
        catch (Exception ex)
        {
            InkProbe.Log("SETTINGS-DIALOG fail " + ex);
        }
    }

    /// <summary>
    /// 设置面板：外观（主题）与数据（备份与还原）都收在这里，
    /// 左栏底部只留一个入口，笔记再多也不会被挤走。
    /// </summary>
    private async Task ShowSettingsDialogAsync(string initialPanel = "通用")
    {
        // 弹窗系统 2.0：左侧分类 + 右侧内容，常用项一屏可见。
        const double PanelW = 538;
        StackPanel NewPanel(string title, string subtitle)
        {
            var p = new StackPanel { Spacing = 9, Width = PanelW };
            p.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Res("TextPrimary")
            });
            p.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11.5,
                Foreground = Res("TextTertiary"),
                Margin = new Thickness(0, 0, 0, 4)
            });
            return p;
        }
        var generalPanel = NewPanel("通用", "外观与启动偏好");
        var writingPanel = NewPanel("书写", "笔、压感与防误触");
        var dataPanel = NewPanel("数据", "备份与更新");
        var aiPanel = NewPanel("AI 解题", "DeepSeek 与解题偏好");
        var licensePanel = NewPanel("授权", "查看授权状态与恢复购买");
        var aboutPanel = NewPanel("关于", "版本信息与程序目录");
        var target = generalPanel;
        void Add(UIElement el) => target.Children.Add(el);

        FocusDialog? settingsDialog = null;
        // 代码里赋的色都是建面板那一刻的「快照」，切主题不会自己跟着变：
        // 所以点主题按钮时把整个设置窗收掉、按新主题重建，并回到刚才那一页。
        var currentPanelLabel = string.IsNullOrEmpty(initialPanel) ? "通用" : initialPanel;
        var reopeningForTheme = false;
        var reopeningForLang = false;

        // ---------- 外观 ----------
        var themeOptions = new List<(Button Btn, ThemeMode Mode)>();
        var themeTrack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        void RefreshThemeOptions()
        {
            foreach (var (btn, mode) in themeOptions)
            {
                var on = mode == ThemeService.Current;
                btn.Background = on ? Res("Surface") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                if (btn.Content is TextBlock tb)
                {
                    tb.Foreground = Res(on ? "AccentDeep" : "TextSecondary");
                    tb.FontWeight = on
                        ? Microsoft.UI.Text.FontWeights.SemiBold
                        : Microsoft.UI.Text.FontWeights.Normal;
                }
            }
        }
        var themeRow = new Grid { ColumnSpacing = 12 };
        themeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        themeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        themeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var themeIcon = new FontIcon
        {
            Glyph = "\uF8A2",
            FontFamily = IconFace,
            FontSize = 16,
            Foreground = Res("TextSecondary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var themeIconHost = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = Res("HoverBg"),
            Child = themeIcon
        };
        themeRow.Children.Add(themeIconHost);
        var themeTexts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        themeTexts.Children.Add(new TextBlock
        {
            Text = "主题",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        });
        themeTexts.Children.Add(new TextBlock
        {
            Text = "切换整个界面的浅色 / 深色外观",
            FontSize = 11,
            Foreground = Res("TextTertiary")
        });
        Grid.SetColumn(themeTexts, 1);
        themeRow.Children.Add(themeTexts);

        foreach (var mode in new[] { ThemeMode.System, ThemeMode.Light, ThemeMode.Dark })
        {
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = ThemeService.Label(mode),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                },
                Height = 30,
                MinHeight = 0,
                MinWidth = 0,
                Padding = new Thickness(11, 0, 11, 0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                UseSystemFocusVisuals = false
            };
            AutomationProperties.SetName(btn, "主题：" + ThemeService.Label(mode));
            var picked = mode;
            btn.Click += async (_, _) =>
            {
                ApplyTheme(picked, save: true);
                RefreshThemeOptions();
                if (settingsDialog is null || reopeningForTheme) return;
                reopeningForTheme = true;
                var keep = currentPanelLabel;
                settingsDialog.Hide();
                await Task.Delay(160);
                await ShowSettingsDialogAsync(keep);
            };
            themeOptions.Add((btn, picked));
            themeTrack.Children.Add(btn);
        }
        RefreshThemeOptions();
        var themeTrackHost = new Border
        {
            Background = Res("HoverBg"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = themeTrack
        };
        Grid.SetColumn(themeTrackHost, 2);
        themeRow.Children.Add(themeTrackHost);
        Add(new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = Res("Surface"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 11, 12, 11),
            Child = themeRow
        });

        // ---------- 界面语言 ----------
        var langOptions = new List<(Button Btn, AppLang Lang)>();
        var langTrack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        void RefreshLangOptions()
        {
            foreach (var (btn, lang) in langOptions)
            {
                var on = lang == L10n.Current;
                btn.Background = on ? Res("Surface") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                if (btn.Content is TextBlock tb)
                {
                    tb.Foreground = Res(on ? "AccentDeep" : "TextSecondary");
                    tb.FontWeight = on
                        ? Microsoft.UI.Text.FontWeights.SemiBold
                        : Microsoft.UI.Text.FontWeights.Normal;
                }
            }
        }
        var langRow = new Grid { ColumnSpacing = 12 };
        langRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        langRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        langRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var langIcon = new FontIcon
        {
            Glyph = "\uF2B7",
            FontFamily = IconFace,
            FontSize = 16,
            Foreground = Res("TextSecondary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var langIconHost = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = Res("HoverBg"),
            Child = langIcon
        };
        langRow.Children.Add(langIconHost);
        var langTexts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        langTexts.Children.Add(new TextBlock
        {
            Text = "语言",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        });
        langTexts.Children.Add(new TextBlock
        {
            Text = "切换整个界面的显示语言",
            FontSize = 11,
            Foreground = Res("TextTertiary")
        });
        Grid.SetColumn(langTexts, 1);
        langRow.Children.Add(langTexts);

        foreach (var lang in new[] { AppLang.Chinese, AppLang.English })
        {
            var label = lang == AppLang.Chinese ? "简体中文" : "English";
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                },
                Height = 30,
                MinHeight = 0,
                MinWidth = 0,
                Padding = new Thickness(11, 0, 11, 0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                UseSystemFocusVisuals = false
            };
            AutomationProperties.SetName(btn, "语言：" + label);
            var picked = lang;
            btn.Click += async (_, _) =>
            {
                if (L10n.Current == picked || reopeningForLang) return;
                reopeningForLang = true;
                var keep = currentPanelLabel;
                L10n.Set(picked, save: true, applyRoot: Root);
                Title = L10n.WindowTitle;
                if (settingsDialog is not null)
                {
                    settingsDialog.Hide();
                    await Task.Delay(160);
                }
                L10n.Apply(Root);
                await ShowSettingsDialogAsync(keep);
            };
            langOptions.Add((btn, picked));
            langTrack.Children.Add(btn);
        }
        RefreshLangOptions();
        var langTrackHost = new Border
        {
            Background = Res("HoverBg"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = langTrack
        };
        Grid.SetColumn(langTrackHost, 2);
        langRow.Children.Add(langTrackHost);
        Add(new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = Res("Surface"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 11, 12, 11),
            Child = langRow
        });

        // ---------- 首页问候语 ----------
        var greetingBox = new TextBox
        {
            Text = AppSettings.HomeGreetingCustom,
            PlaceholderText = "欢迎回来",
            MaxLength = AppSettings.HomeGreetingMaxLength,
            FontSize = 12.5,
            Height = 34,
            MinHeight = 34,
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = Res("Surface"),
            BorderBrush = Res("DialogInputBorder"),
            Foreground = Res("TextPrimary"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(greetingBox, "首页问候语");
        greetingBox.GotFocus += (_, _) => greetingBox.BorderBrush = Res("Accent");
        greetingBox.LostFocus += (_, _) => greetingBox.BorderBrush = Res("DialogInputBorder");

        var greetingReset = new HyperlinkButton
        {
            Content = "恢复默认",
            FontSize = 11.5,
            Padding = new Thickness(0),
            Foreground = Res("AccentDeep"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = string.IsNullOrEmpty(AppSettings.HomeGreetingCustom) ? Visibility.Collapsed : Visibility.Visible
        };
        AutomationProperties.SetName(greetingReset, "恢复默认问候语");

        var greetingHead = new Grid();
        greetingHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        greetingHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        greetingHead.Children.Add(new TextBlock
        {
            Text = "首页欢迎语",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(greetingReset, 1);
        greetingHead.Children.Add(greetingReset);

        var greetingStack = new StackPanel { Spacing = 7 };
        greetingStack.Children.Add(greetingHead);
        greetingStack.Children.Add(greetingBox);
        greetingStack.Children.Add(new TextBlock
        {
            Text = "只换首页大标题逗号后的「欢迎回来」，前半句（夜深了 / 上午好 / 下午好 / 晚上好）仍随时间自动变。留空 = 欢迎回来。",
            FontSize = 11,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });

        void ApplyGreeting()
        {
            AppSettings.SetHomeGreeting(greetingBox.Text ?? "");
            greetingReset.Visibility = string.IsNullOrEmpty(AppSettings.HomeGreetingCustom)
                ? Visibility.Collapsed
                : Visibility.Visible;
            UpdateHomeTitle();
        }

        greetingBox.TextChanged += (_, _) => ApplyGreeting();
        greetingReset.Click += (_, _) =>
        {
            greetingBox.Text = "";
            ApplyGreeting();
        };

        Add(new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = Res("Surface"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 11, 12, 11),
            Child = greetingStack
        });

        // ---------- 书写 ----------
        target = writingPanel;

        var snapRow = new Grid { ColumnSpacing = 12 };
        snapRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        snapRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        snapRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var snapIcon = new FontIcon
        {
            Glyph = "\uEE38",
            FontFamily = IconFace,
            FontSize = 16,
            Foreground = Res("TextSecondary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var snapIconHost = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = Res("HoverBg"),
            VerticalAlignment = VerticalAlignment.Top,
            Child = snapIcon
        };
        Grid.SetColumn(snapIconHost, 0);
        snapRow.Children.Add(snapIconHost);

        var snapTexts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        snapTexts.Children.Add(new TextBlock
        {
            Text = "一笔成型",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        });
        snapTexts.Children.Add(new TextBlock
        {
            Text = "圆珠笔按住不动约半秒，笔不抬就变成直线、圆、方框或三角；钢笔/书法笔停住后抬笔的瞬间变形。直接松手不会变。变形后可拖四角改大小",
            FontSize = 11,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(snapTexts, 1);
        snapRow.Children.Add(snapTexts);

        // 自绘开关：和弹窗系统 2.0 其它控件同一套视觉，不依赖 ToggleSwitch 默认模板
        var switchTrack = new Border
        {
            Width = 38,
            Height = 22,
            CornerRadius = new CornerRadius(11)
        };
        var switchThumb = new Ellipse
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
        void RefreshSnapSwitch()
        {
            switchTrack.Background = Res(_snapOn ? "Accent" : "DialogInputBorder");
            switchThumb.HorizontalAlignment = _snapOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        var snapSwitch = new Button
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
        ToolTipService.SetToolTip(snapSwitch, "开启 / 关闭一笔成型");
        AutomationProperties.SetName(snapSwitch, "一笔成型开关");
        RefreshSnapSwitch();
        snapSwitch.Click += (_, _) =>
        {
            _snapOn = !_snapOn;
            RefreshSnapSwitch();
            AppSettings.SetSnapShapes(_snapOn);
            if (!_snapOn) HideSnapHandles();
        };
        Grid.SetColumn(snapSwitch, 2);
        snapRow.Children.Add(snapSwitch);
        Add(new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = Res("Surface"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Child = snapRow
        });

        // ---------- 数据 ----------
        target = dataPanel;
        Add(SectionLabel("备份"));

        var backupRow = SettingsRow("\uF2E5", "备份与还原",
            "本机时间线自动记历史版本，备份库管换机；丢了的笔记可以从这里找回");

        backupRow.Click += async (_, _) =>
        {
            // 两个 ContentDialog 不能叠着弹：先收设置，等这一轮布局过去再开备份面板
            settingsDialog?.Hide();
            await Task.Delay(120);
            await ShowBackupDialogAsync();
        };

        Add(backupRow);

        // ---------- AI 解题（0.9.20） ----------
        target = aiPanel;

        AiCredentials.EnsureLoaded();

        var aiRow = SettingsRow(AiBadge(), "AI 解题设置",
            AiCredentials.HasKey
                ? $"已配置 {AiCredentials.MaskKey(AiCredentials.ApiKey)} · 用套索圈住 PDF 里的题，点 AI 解答"
                : "还没填 Key · 填一次就能用套索圈题让 AI 解答");

        aiRow.Click += async (_, _) =>
        {
            // 两个 ContentDialog 不能叠着弹：先收设置，等这一轮布局过去再开 AI 设置
            settingsDialog?.Hide();
            await Task.Delay(120);
            await ShowAiSettingsDialogAsync();
        };

        Add(aiRow);

        // ---------- 授权 ----------
        target = licensePanel;

        var licenseRow = SettingsRow("\uF2E5", "我的授权",
            "查看授权状态、恢复购买，了解换电脑后怎么继续用");
        licenseRow.Click += async (_, _) =>
        {
            // 两个 ContentDialog 不能叠着弹：先收设置，等这一轮布局过去再开授权页
            settingsDialog?.Hide();
            await Task.Delay(120);
            await ShowLicenseDialogAsync();
        };
        Add(licenseRow);

        // ---------- 关于 ----------
        target = aboutPanel;

        var about = new StackPanel { Spacing = 3, Margin = new Thickness(4, 2, 0, 0) };
        about.Children.Add(new TextBlock
        {
            // 读 csproj 的 <Version>，改版本号时不用再来改这里
            Text = "焦点笔记  "
                 + (typeof(App).Assembly.GetName().Version is { } v ? v.ToString(3) : ""),
            FontSize = 12.5,
            Foreground = Res("TextPrimary")
        });
        about.Children.Add(new TextBlock
        {
            Text = NoteLibrary.Current.RootDir,
            FontSize = 11.5,
            Tag = "keep",
            Foreground = Res("TextTertiary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        });
        Add(about);

        // ---------- 在线更新（1.2.0） ----------
        target = dataPanel;
        Add(SectionLabel("更新"));
        var appVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "";
        var updateRow = SettingsRow("\uF2E5", "检查更新",
            Packaging.IsPackaged
                ? $"当前 {appVersion} · 由 Microsoft Store 自动更新"
                : GitHubUpdater.IsConfigured
                    ? $"当前 {appVersion} · 启动时自动检查新版本"
                    : $"当前 {appVersion} · 还没配置更新源，可手动检查");
        updateRow.Click += async (_, _) =>
        {
            // 两个弹窗不能叠着开：先收设置，等这一轮布局过去再查
            settingsDialog?.Hide();
            await Task.Delay(120);
            await CheckForUpdateAsync(manual: true);
        };
        Add(updateRow);

        // ---------- 左侧分类 + 右侧内容（弹窗系统 2.0） ----------
        var panels = new (string Label, string Glyph, StackPanel Panel)[]
        {
            ("通用", "\uF6AA", generalPanel),
            ("书写", "\uF253", writingPanel),
            ("数据", "\uF2E5", dataPanel),
            ("AI 解题", "\uEE38", aiPanel),
            ("授权", "\uF28E", licensePanel),
            ("关于", "\uE558", aboutPanel)
        };
        var nav = new StackPanel { Spacing = 3 };
        var navItems = new List<(Button Btn, FontIcon Icon, TextBlock Text, StackPanel Panel, string Label)>();
        var contentHost = new Border { Padding = new Thickness(24, 14, 24, 20), Child = generalPanel };
        var contentScroll = new ScrollViewer
        {
            Content = contentHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled
        };
        foreach (var (label, glyph, panel) in panels)
        {
            var icon = new FontIcon
            {
                Glyph = glyph,
                FontFamily = IconFace,
                FontSize = 16,
                Foreground = Res("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var text = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                Foreground = Res("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
            content.Children.Add(icon);
            content.Children.Add(text);
            var navBtn = new Button
            {
                Content = content,
                Style = ThemeService.Find("DialogNavButton") as Style,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            AutomationProperties.SetName(navBtn, "设置分类：" + label);
            var capturedPanel = panel;
            navBtn.Click += (_, _) => SelectPanel(capturedPanel);
            nav.Children.Add(navBtn);
            navItems.Add((navBtn, icon, text, panel, label));
        }

        void SelectPanel(StackPanel panel)
        {
            foreach (var item in navItems)
            {
                if (ReferenceEquals(item.Panel, panel)) currentPanelLabel = item.Label;
                var on = ReferenceEquals(item.Panel, panel);
                item.Btn.Background = on
                    ? Res("AccentSoft")
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                var fg = Res(on ? "AccentDeep" : "TextSecondary");
                item.Icon.Foreground = fg;
                item.Text.Foreground = fg;
                item.Text.FontWeight = on
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal;
            }
            contentHost.Child = panel;
            contentScroll.ChangeView(null, 0, null, true);
        }

        var navHost = new Border
        {
            Background = Res("DialogFooterBg"),
            BorderBrush = Res("DialogBorder"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(10, 12, 10, 12),
            Child = nav
        };
        Grid.SetColumn(navHost, 0);
        Grid.SetColumn(contentScroll, 1);

        var settingsRoot = new Grid
        {
            Width = 746,
            Height = Math.Clamp(Root.ActualHeight - 420, 340, 380)
        };
        settingsRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        settingsRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        settingsRoot.Children.Add(navHost);
        settingsRoot.Children.Add(contentScroll);
        SelectPanel(generalPanel);
        if (currentPanelLabel != "通用")
        {
            foreach (var item in navItems)
                if (item.Label == currentPanelLabel) { SelectPanel(item.Panel); break; }
        }

        // 诊断（0.9.23）：scrollable>0 才算真的能滚。
        contentScroll.Loaded += (_, _) => InkProbe.Log(
            $"SETTINGS-SCROLL extent={contentScroll.ExtentHeight:F0} "
            + $"viewport={contentScroll.ViewportHeight:F0} "
            + $"scrollable={contentScroll.ScrollableHeight:F0}");

        settingsDialog = new FocusDialog
        {
            Title = "设置",
            Subtitle = "外观、书写与数据都在这里",
            FooterHint = "更改即时生效并自动保存",
            Content = settingsRoot,
            QuickPanel = true,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        // 双栏设置面板需要更宽：默认 ClassicMaxWidth=640 会把右侧开关/内容裁掉
        settingsDialog.Resources["ContentDialogMaxWidth"] = 840.0;
        settingsDialog.Resources["ContentDialogMinWidth"] = 760.0;

        // 设置窗的静态文案统一按当前语言刷新（含各分类标题、开关行与按钮）
        L10n.Apply(settingsRoot);

        StyleDialog(settingsDialog);

        await settingsDialog.ShowAsync();
    }

    /// <summary>
    /// 「我的授权」：把「换电脑还能用」这件事显示出来。
    /// 只读本机商店授权状态，不收集任何个人信息，不需要账号登录。
    /// </summary>
    private async Task ShowLicenseDialogAsync()
    {
        await LicenseGate.RefreshAsync();

        string title, detail, extra;
        if (LicenseGate.IsPaid)
        {
            title = "已买断 · 全部功能永久可用";
            detail = "当前版本全部功能已解锁，无订阅、无广告、不收回已购功能。";
            extra = "购买记录由你的微软账号管理。换电脑或重装后，登录同一个微软账号并从 Microsoft Store 重新安装，授权会自动恢复，笔记数据请通过备份迁移。";
        }
        else if (LicenseGate.IsTrial)
        {
            title = $"免费试用中 · 还剩 {LicenseGate.TrialDaysLeft} 天";
            detail = "试用期内全部功能可用。";
            extra = "试用结束后转为只读：已写好的笔记仍可打开、查看并导出 PDF；新建、书写与批注需买断后解锁。导出在任何状态下都可用。";
        }
        else
        {
            title = "试用已结束 · 当前为只读";
            detail = "已写好的笔记仍可打开、查看并导出 PDF，不会丢失或被锁定。";
            extra = "新建笔记、书写、PDF 批注等写入功能暂停，买断后解锁全部功能。";
        }

        var body = new StackPanel { Spacing = 12, Width = 456 };

        // 顶部渐变卡片：状态 + 大字 + 副说明 + 进度条
        var cardText = new StackPanel { Spacing = 2 };
        var stateRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        stateRow.Children.Add(new FontIcon
        {
            Glyph = "\uF28E",
            FontFamily = IconFace,
            FontSize = 14,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            VerticalAlignment = VerticalAlignment.Center
        });
        stateRow.Children.Add(new TextBlock
        {
            Text = LicenseGate.IsPaid ? "已买断" : LicenseGate.IsTrial ? "免费试用中" : "试用已结束",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            VerticalAlignment = VerticalAlignment.Center
        });
        cardText.Children.Add(stateRow);
        cardText.Children.Add(new TextBlock
        {
            Text = LicenseGate.IsPaid ? "全部功能已解锁" : LicenseGate.IsTrial ? $"还剩 {LicenseGate.TrialDaysLeft} 天" : "当前为只读",
            FontSize = 26,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            Margin = new Thickness(0, 4, 0, 0)
        });
        cardText.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        });
        var cardBar = new ProgressBar
        {
            MinWidth = 0,
            Minimum = 0,
            Maximum = 14,
            Value = LicenseGate.IsPaid ? 14 : LicenseGate.IsTrial ? Math.Clamp(14 - LicenseGate.TrialDaysLeft, 0, 14) : 14,
            Height = 5,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            Background = new SolidColorBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF))
        };
        cardText.Children.Add(cardBar);
        var planCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 15, 16, 15),
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0xFF, 0x6E, 0x63, 0xF0), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0xFF, 0x5A, 0x4E, 0xE4), Offset = 0.55 },
                    new GradientStop { Color = Color.FromArgb(0xFF, 0x4C, 0x41, 0xD8), Offset = 1 }
                }
            },
            Child = cardText
        };
        body.Children.Add(planCard);

        var features = new Grid { ColumnSpacing = 14, RowSpacing = 8 };
        features.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        features.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        features.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        features.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] featLabels = ["无限笔记与文件夹", "PDF 批注与导出", "AI 解题与讲评", "课件与试卷分析"];
        for (var i = 0; i < featLabels.Length; i++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(new FontIcon
            {
                Glyph = "\uF28E",
                FontFamily = IconFace,
                FontSize = 13,
                Foreground = Res("OkSoftText"),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = featLabels[i],
                FontSize = 12,
                Foreground = Res("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(row, i % 2);
            Grid.SetRow(row, i / 2);
            features.Children.Add(row);
        }
        body.Children.Add(features);

        var warnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        warnRow.Children.Add(new TextBlock
        {
            Text = "ⓘ",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = Res(LicenseGate.IsPaid ? "Accent" : "WarnSoftText"),
            VerticalAlignment = VerticalAlignment.Top
        });
        warnRow.Children.Add(new TextBlock
        {
            Text = LicenseGate.IsPaid
                ? extra
                : "试用结束后转为只读：已有笔记仍可打开、查看并导出 PDF，不会丢失或被锁定；新建与书写功能在买断后解锁。",
            FontSize = 12,
            Foreground = Res(LicenseGate.IsPaid ? "TextSecondary" : "WarnSoftText"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 402
        });
        body.Children.Add(new Border
        {
            Padding = new Thickness(11, 10, 11, 10),
            CornerRadius = new CornerRadius(11),
            Background = Res(LicenseGate.IsPaid ? "AccentFaint" : "WarnSoftBg"),
            Child = warnRow
        });
        // 1.2.5：删掉原先「官网安装包版免费提供全部功能」那句 —— 商店审核会实际运行应用，
        // 授权弹窗里出现引导去官网拿免费版的字眼，正好坐实 10.1.5「促进商店外获取软件」。
        // 这里只讲本商店版本身的规则，不再提任何商店外的渠道。

        var dlg = new FocusDialog
        {
            Title = title,
            Subtitle = "一次买断，无订阅、无广告",
            Content = body,
            PrimaryButtonText = LicenseGate.IsPaid ? "完成" : $"买断 {LicenseGate.PriceText}",
            PrimaryButtonIcon = "\uF28E",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };
        StyleDialog(dlg);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !LicenseGate.IsPaid)
            await LicenseGate.RequestPurchaseAsync();
    }

    /// <summary>主题选项：一行字 + 一句说明，触屏也好点。</summary>
    private UIElement ThemeOptionContent(ThemeMode mode)
    {
        var stack = new StackPanel { Spacing = 1 };
        stack.Children.Add(new TextBlock
        {
            Text = ThemeService.Label(mode),
            FontSize = 13.5,
            Foreground = Res("TextPrimary")
        });
        stack.Children.Add(new TextBlock
        {
            Text = mode switch
            {
                ThemeMode.Light => "白底，默认观感",
                ThemeMode.Dark => "界面和纸张一起转深色，默认黑色笔迹显示为白色（像 OneNote）",
                _ => "跟 Windows 的浅色/深色一起变"
            },
            FontSize = 11.5,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });
        return stack;
    }

    private TextBlock SectionLabel(string text) => new()
    {
        Text = text,
        FontSize = 12,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = Res("TextSecondary"),
        Margin = new Thickness(4, 4, 0, 2)
    };

    private Border SettingsDivider() => new()
    {
        Height = 1,
        Background = Res("Divider"),
        Margin = new Thickness(4, 10, 4, 6)
    };

    /// <summary>设置里那种「图标 + 标题 + 说明 + 箭头」的整行按钮。</summary>
    private Button SettingsRow(string glyph, string title, string subtitle) =>
        SettingsRow(new FontIcon
        {
            Glyph = glyph,
            FontSize = 18,
            FontFamily = IconFace,
            Foreground = Res("IconMuted"),
            VerticalAlignment = VerticalAlignment.Center
        }, title, subtitle);

    /// <summary>
    /// 同上，但图标可以由调用方给任意元素。
    ///
    /// AI 那一行用的是文字徽标而不是 FontIcon：FluentIcons 这套字体只裁了 58 个字形，
    /// 里面没有能表达「AI」的图标，硬凑一个反而让人认不出来。
    /// </summary>
    private Button SettingsRow(FrameworkElement icon, string title, string subtitle)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (icon is FontIcon fi)
        {
            fi.FontSize = 16;
            fi.Foreground = Res("TextSecondary");
            fi.HorizontalAlignment = HorizontalAlignment.Center;
            fi.VerticalAlignment = VerticalAlignment.Center;
        }
        var iconHost = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = Res("HoverBg"),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon
        };
        grid.Children.Add(iconHost);

        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("TextPrimary")
        });
        texts.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = Res("TextTertiary"),
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var arrow = new FontIcon
        {
            Glyph = "\uF2B1",
            FontSize = 12,
            FontFamily = IconFace,
            Foreground = Res("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(arrow, 2);
        grid.Children.Add(arrow);

        var button = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Res("Surface"),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12, 10, 12, 10),
            MinHeight = 56,
            UseSystemFocusVisuals = false
        };
        AutomationProperties.SetName(button, title);
        return button;
    }

    /// <summary>「AI」文字徽标，占位和 18 号的 FontIcon 对齐。</summary>
    private FrameworkElement AiBadge() => new Border
    {
        Width = 24,
        Height = 20,
        CornerRadius = new CornerRadius(6),
        Background = Res("HoverBg"),
        BorderThickness = new Thickness(1),
        BorderBrush = Res("Divider"),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = "AI",
            FontSize = 10.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Res("Accent"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    /// <summary>让对话框按当前主题显示（它是独立 Popup，不会自动继承 Root 的 RequestedTheme）。</summary>
    private static void StyleDialog(FocusDialog dialog) =>
        dialog.RequestedTheme = ThemeService.IsDark ? ElementTheme.Dark : ElementTheme.Light;

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        Foreground = Res("TextSecondary")
    };

    private static void Walk(DependencyObject node, List<string> texts, ref int buttons, ref int checks)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);

            if (child is Button) buttons++;
            if (child is CheckBox) checks++;
            if (child is TextBlock { Text: { Length: > 0 } text }) texts.Add(text);

            Walk(child, texts, ref buttons, ref checks);
        }
    }

    /// <summary>
    /// 自检：真跑一次还原，核对笔记数与 fnote 文件数。**会重写库**，
    /// 所以只拿「刚备份出来的当前状态」当输入，等价于原地重写一遍。
    /// </summary>
    public async Task RestoreProbeForTestAsync(string zipPath)
    {
        try
        {
            var lib = NoteLibrary.Current;
            var beforeNotes = lib.Notes.Count;
            var beforeFiles = Directory.GetFiles(lib.NotesDir, "*.fnote").Length;
            var beforePdf = Directory.GetFiles(lib.PdfDir, "*.pdf").Length;

            var result = await Task.Run(() => BackupService.Restore(zipPath, false));

            lib.Load(seedIfEmpty: false);

            var afterFiles = Directory.GetFiles(lib.NotesDir, "*.fnote").Length;
            var afterPdf = Directory.GetFiles(lib.PdfDir, "*.pdf").Length;

            var log = $"RESTORE-PROBE notes {beforeNotes}->{lib.Notes.Count} "
                    + $"files {beforeFiles}->{afterFiles} pdfs {beforePdf}->{afterPdf} "
                    + $"missing={result.MissingPdf.Count} src={System.IO.Path.GetFileName(zipPath)}";

            InkProbe.Log(log);
            Title = "PROBE " + log;

            RefreshLibraryUi();
        }
        catch (Exception ex)
        {
            InkProbe.Log("RESTORE-PROBE fail " + ex);
        }
    }

    /// <summary>
    /// 自检：图层（新建 / 落盘 / 回读 / 导出取墨迹合并）。
    /// 用 FOCUSNOTE_LIBRARY 指向的临时库跑，不碰真实数据。
    /// </summary>
    /// <summary>
    /// 自检：连续新建并打开多本笔记（0.4.12 用户报「新建第二本后卡死闪退」）。
    ///
    /// <para>
    /// 崩溃点在 <c>OpenEntryAsync → ActivateAsync → ShowEditor</c> 这段，托管层抓不到异常
    /// （0xC000027B 是渲染线程 fail-fast），只能靠 stage 日志定位。所以每步都打一条，
    /// 日志停在哪个 stage 就是哪一段出的事。
    /// </para>
    /// </summary>
    public async Task NewNoteProbeForTestAsync()
    {
        try
        {
            for (var i = 1; i <= 3; i++)
            {
                InkProbe.Log($"NEW-NOTE {i} create");
                var entry = NoteLibrary.Current.CreateNote(null, $"自检笔记{i}", PaperKind.Grid);
                await OpenEntryAsync(entry);
                await Task.Delay(1200);
                InkProbe.Log($"NEW-NOTE {i} opened active={_active?.Entry.Title}");

                ShowHome();
                await Task.Delay(600);
            }

            InkProbe.Log("NEW-NOTE all done");
        }
        catch (Exception ex)
        {
            InkProbe.Log("NEW-NOTE probe failed " + ex);
        }
    }

    /// <summary>
    /// 自检：把库里所有 200+ 页 PDF 依次打开（模拟用户当时标签栏挂着多本讲义），
    /// 再新建两本笔记。用户报的「新建第二本崩」就发生在这样的资源状态下。
    /// </summary>
    public async Task ManyPdfProbeForTestAsync()
    {
        try
        {
            var lib = NoteLibrary.Current;
            var pdfs = lib.Notes.Where(n => n.IsPdf && n.PageCount >= 200).ToList();
            InkProbe.Log($"MANY-PDF found {pdfs.Count}");

            foreach (var pdf in pdfs)
            {
                InkProbe.Log($"MANY-PDF open {pdf.Title} pages={pdf.PageCount}");
                await OpenEntryAsync(pdf);
                await Task.Delay(3500);
                InkProbe.Log($"MANY-PDF opened {pdf.Title} sessions={_sessions.Count}");
            }

            for (var i = 1; i <= 2; i++)
            {
                InkProbe.Log($"MANY-PDF create note {i}");
                var note = lib.CreateNote(null, $"自检多PDF笔记{i}", PaperKind.Grid);
                await OpenEntryAsync(note);
                await Task.Delay(1600);
                InkProbe.Log($"MANY-PDF note {i} opened active={_active?.Entry.Title}");
                ShowHome();
                await Task.Delay(700);
            }

            InkProbe.Log("MANY-PDF all done");
        }
        catch (Exception ex)
        {
            InkProbe.Log("MANY-PDF failed " + ex);
        }
    }

    /// <summary>
    /// 自检：走**真实的新建流程**（弹 ContentDialog，由外部 UIA 点「创建」），连续两次。
    ///
    /// <para>
    /// 之前用「CreateNote + OpenEntryAsync」直连复现不出崩溃，而用户是点「新建」格 →
    /// 弹窗填名字 → 创建。区别就在 ContentDialog 关闭这一下：它关在合成层上，
    /// 与紧接着的视图切换（首页 → 编辑页）挤在同一帧里。这条通道必须走一次。
    /// </para>
    /// </summary>
    public async Task DialogProbeForTestAsync()
    {
        try
        {
            for (var i = 1; i <= 2; i++)
            {
                // 复刻 CreateNoteAndOpenAsync 的关键时序：弹一个 ContentDialog → 关掉 →
                // 立刻建笔记并打开。真实差别只有「点了哪个按钮」，这里用 Hide() 代替。
                var dlg = new FocusDialog
                {
                    Title = "自检新建",
                    Content = new TextBlock { Text = "自检用，稍后自动关闭" },
                    PrimaryButtonText = "创建",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Root.XamlRoot
                };

                StyleDialog(dlg);

                var op = dlg.ShowAsync();
                await Task.Delay(700);
                dlg.Hide();
                await op;

                InkProbe.Log($"DIALOG-PROBE closed {i}");

                var entry = NoteLibrary.Current.CreateNote(null, $"自检弹窗笔记{i}", PaperKind.Grid);
                await OpenEntryAsync(entry);
                await Task.Delay(1500);
                InkProbe.Log($"DIALOG-PROBE opened {i} active={_active?.Entry.Title}");

                ShowHome();
                await Task.Delay(900);
            }

            InkProbe.Log("DIALOG-PROBE all done");
        }
        catch (Exception ex)
        {
            InkProbe.Log("DIALOG-PROBE failed " + ex);
        }
    }

    /// <summary>
    /// 自检：先打开一本 200+ 页的大 PDF，再新建笔记（0.4.12 用户报的崩溃现场）。
    ///
    /// <para>
    /// 用户日志里的顺序是「切到 220 页讲义 → 新建笔记 → 崩」。大 PDF 的会话带着整套
    /// 页位图与 69MB 字节，此时 <c>ShowEditor</c> 会对**旧会话的每一页**做一遍工具重配，
    /// 那是全量触碰 220 个 InkPresenter 的属性/输入设备——正好在渲染线程最脆的时候。
    /// </para>
    /// </summary>
    public async Task PdfThenNewProbeForTestAsync()
    {
        try
        {
            var lib = NoteLibrary.Current;
            var pdf = lib.Notes.FirstOrDefault(n => n.IsPdf && n.PageCount >= 200);
            if (pdf is null)
            {
                InkProbe.Log("PDF-NEW no big pdf in library");
                return;
            }

            InkProbe.Log($"PDF-NEW open pdf {pdf.Title} pages={pdf.PageCount}");
            await OpenEntryAsync(pdf);
            await Task.Delay(4500);
            InkProbe.Log($"PDF-NEW pdf opened active={_active?.Entry.Title} pages={_active?.Pages.Count}");

            for (var i = 1; i <= 2; i++)
            {
                InkProbe.Log($"PDF-NEW create {i}");
                var note = lib.CreateNote(null, $"自检新笔记{i}", PaperKind.Grid);
                await OpenEntryAsync(note);
                await Task.Delay(1600);
                InkProbe.Log($"PDF-NEW note {i} opened active={_active?.Entry.Title}");

                ShowHome();
                await Task.Delay(600);

                // 再切回大 PDF，把「大文档 ↔ 新笔记」来回走一遍
                await OpenEntryAsync(pdf);
                await Task.Delay(2600);
                InkProbe.Log($"PDF-NEW back to pdf {i}");
            }

            InkProbe.Log("PDF-NEW all done");
        }
        catch (Exception ex)
        {
            InkProbe.Log("PDF-NEW probe failed " + ex);
        }
    }

    /// <summary>
    /// 自检：默认工具是书法笔，且每次进编辑页都会回到它。
    ///
    /// <para>
    /// 只查 <c>IsChecked</c> 不算数 —— 那只是按钮外观。真凭据是活动层的
    /// <c>InkPresenter.DefaultDrawingAttributes</c>：书法笔是「椭圆 +45°」笔尖（W≠H），
    /// 钢笔是正圆（W=H），数值上能一眼分开。两者不一致正是「图标亮着、写出来却是另一支笔」的病。
    /// </para>
    /// </summary>
    public async Task ToolProbeForTestAsync()
    {
        try
        {
            var lib = NoteLibrary.Current;
            var entry = lib.CreateNote(null, "默认工具自检-临时", PaperKind.Grid);

            await OpenEntryAsync(entry);
            await Task.Delay(700);

            var opened = $"TOOL-PROBE open tool={_tool} calli={ToolCalligraphy.IsChecked} "
                         + $"tip={DescribeActiveTip()}";

            // 模拟「上次停在橡皮上」，再回首页重进
            ToolEraser.IsChecked = true;
            await Task.Delay(250);
            var strayed = $"eraser tool={_tool}";

            ShowHome();
            await Task.Delay(500);

            await OpenEntryAsync(entry);
            await Task.Delay(700);

            var reopened = $"reopen tool={_tool} calli={ToolCalligraphy.IsChecked} "
                           + $"eraser={ToolEraser.IsChecked} tip={DescribeActiveTip()}";

            InkProbe.Log($"{opened} | {strayed} | {reopened}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("TOOL-PROBE failed " + ex.Message);
        }
    }

    /// <summary>把当前工具的笔尖属性写成人能读的一串（自检用）。</summary>
    private string DescribeActiveTip()
    {
        if (_active is not { Pages.Count: > 0 } session) return "no-session";

        var page = session.Pages[Math.Clamp(session.PageIndex, 0, session.Pages.Count - 1)];
        if (ActiveLayerOf(page).Ink is null) return "no-ink";

        // InkPresenter 只有 UpdateDefaultDrawingAttributes（写），没有读回的入口；
        // 而 ApplyToolTo 写进去的正是 CurrentInkAttributes()，读它等价。
        var attrs = CurrentInkAttributes();
        return $"{attrs.PenTip}/{attrs.Size.Width:0.#}x{attrs.Size.Height:0.#}";
    }

    public async Task LayerProbeForTestAsync()
    {
        try
        {
            var lib = NoteLibrary.Current;

            var entry = lib.CreateNote(null, "图层自检-临时", PaperKind.Grid);
            await OpenEntryAsync(entry);

            if (_active is not { } session || session.Pages.Count == 0)
            {
                InkProbe.Log("LAYER-PROBE open failed");
                return;
            }

            await Task.Delay(500);

            var page = session.Pages[0];

            // 1. 初始单图层
            var start = $"LAYER-PROBE start layers={page.Layers.Count} names={string.Join(",", page.Layers.Select(l => l.Name))}";

            // 2. 新建两个图层
            AddLayer(page);
            AddLayer(page);
            var afterAdd = $"layers={page.Layers.Count} active={page.ActiveLayerIndex}";

            // 3. 切到第 0 层，写一笔（用程序直接 AddStroke，模拟落笔）
            SetActiveLayer(page, 0);
            var stroke = MakeProbeStroke();
            page.Container?.AddStroke(stroke);
            session.Dirty.Add(page.Index);
            var wrote = $"layer0 strokes={page.Container?.GetStrokes().Count}";

            // 4. 落盘再回读
            await SaveActiveAsync();
            var file = NoteStore.Load(entry.Id);
            var reload = file is null
                ? "reload=null"
                : $"pages={file.Pages.Count} page0Layers={(file.Layers.Count > 0 ? file.Layers[0].Count : -1)} "
                  + $"l0ink={(file.Layers.Count > 0 && file.Layers[0].Count > 0 ? file.Layers[0][0].Ink?.Length ?? 0 : -1)}";

            InkProbe.Log($"{start} | {afterAdd} | {wrote} | {reload}");

            // 5. 删掉有笔迹的那一层：页面上那块墨迹层必须跟着消失
            //    （0.4.6 的 bug：只从 Layers 列表移除，InkCanvas 还挂在 Frame 上，墨迹照旧显示）
            var canvasesBefore = page.Frame.Children.OfType<InkCanvas>().Count();
            var victim = page.Layers[0];
            var deleted = DeleteLayerCore(page, victim);
            var canvasesAfter = page.Frame.Children.OfType<InkCanvas>().Count();

            var del = $"del={deleted} canvas {canvasesBefore}->{canvasesAfter} "
                      + $"layers={page.Layers.Count} active={page.ActiveLayerIndex} "
                      + $"stored={(session.PageLayers.Count > 0 ? session.PageLayers[0].Count : -1)}";

            // 6. 再落盘回读：被删的层不能在存档里复活
            await SaveActiveAsync();
            var file2 = NoteStore.Load(entry.Id);
            var reload2 = file2 is null
                ? "reload2=null"
                : $"reload2 layers={(file2.Layers.Count > 0 ? file2.Layers[0].Count : -1)}";

            InkProbe.Log($"LAYER-PROBE del {del} | {reload2}");
            Title = $"PROBE layers={page.Layers.Count} canvas={canvasesAfter}";

            // 清理：删掉临时笔记
            await CloseSessionAsync(session);
            lib.DeleteForever(entry);
            InkProbe.Log("LAYER-PROBE done");
        }
        catch (Exception ex)
        {
            InkProbe.Log("LAYER-PROBE fail " + ex);
        }
    }

    /// <summary>
    /// 自检：激光笔的笔迹落盘与到点渐隐。
    ///
    /// <para>
    /// 发光效果在墨迹合成层里，<c>RenderTargetBitmap</c> 抓不到，只能从屏幕上抓，
    /// 所以这个自检**故意不自退**：造好笔迹留着窗口，由外部截屏看效果。
    /// 日志里验的是数据链路（笔迹 ×4 层、各层 alpha 不同、到期后清空）。
    /// </para>
    /// </summary>
    public async Task LaserProbeForTestAsync()
    {
        try
        {
            var lib = NoteLibrary.Current;

            var entry = lib.CreateNote(null, "激光自检-临时", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(600);

            if (_active is not { } session || session.Pages.Count == 0)
            {
                InkProbe.Log("LASER-PROBE open failed");
                return;
            }

            // 走界面那条路切工具，和用户点按钮等价
            ToolLaser.IsChecked = true;
            await Task.Delay(250);

            var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
            EnsurePageInk(session, page);

            // 2 秒后到点：让 LaserSweep 走真正的「自动淡出 → 清空」，
            // 而不是自检手动设个透明度糊弄过去
            LaserSeconds = 30;   // 观察期：留够截图时间，不走淡出
            ApplyPenInputTo(page);

            if (page.LaserInk is not { } laserInk)
            {
                InkProbe.Log("LASER-PROBE no laser layer");
                return;
            }

            // ---- 真实路径诊断 ----
            // 0.4.8 的自检直接把笔迹塞进容器，绕过了「层看不看得见、笔进不进得来」，
            // 所以 Opacity=0 这种致命问题一路绿灯。这里补查真实状态 + 命中链。
            var activeInk = ActiveLayerOf(page).Ink;
            InkProbe.Log($"LASER-PROBE state tool={_tool} sec={LaserSeconds} "
                         + $"canvasInput={_canvasInputEnabled} ruler={RulerTakeover} "
                         + $"pages={session.Pages.Count} index={_pageIndex}");
            InkProbe.Log($"LASER-PROBE laser vis={laserInk.Visibility} op={laserInk.Opacity:0.00} "
                         + $"hit={laserInk.IsHitTestVisible} "
                         + $"dev={laserInk.InkPresenter.InputDeviceTypes} "
                         + $"mode={laserInk.InkPresenter.InputProcessingConfiguration.Mode} "
                         + $"z={Canvas.GetZIndex(laserInk)} "
                         + $"size={laserInk.ActualWidth:0}x{laserInk.ActualHeight:0} "
                         + $"attrs={laserInk.InkPresenter.CopyDefaultDrawingAttributes().Size.Width:0.0}");
            if (activeInk is not null)
                InkProbe.Log($"LASER-PROBE activeLayer dev={activeInk.InkPresenter.InputDeviceTypes} "
                             + $"mode={activeInk.InkPresenter.InputProcessingConfiguration.Mode} "
                             + $"hit={activeInk.IsHitTestVisible} vis={activeInk.Visibility} "
                             + $"z={Canvas.GetZIndex(activeInk)}");

            // 笔能不能落进来，先看这一层在不在命中链最上面
            try
            {
                var pt = laserInk.TransformToVisual(Root).TransformPoint(
                    new Windows.Foundation.Point(laserInk.ActualWidth / 2, laserInk.ActualHeight / 2));
                var hits = Microsoft.UI.Xaml.Media.VisualTreeHelper
                    .FindElementsInHostCoordinates(pt, Root).ToList();
                var names = hits.Take(6).Select(h =>
                    ReferenceEquals(h, laserInk) ? "LASERINK"
                    : ReferenceEquals(h, activeInk) ? "ACTIVEINK"
                    : h.GetType().Name
                      + (h is FrameworkElement { Name.Length: > 0 } fe ? "#" + fe.Name : ""));
                InkProbe.Log($"LASER-PROBE hits({hits.Count}) {string.Join(" > ", names)}");
            }
            catch (Exception ex)
            {
                InkProbe.Log("LASER-PROBE hit test fail " + ex.Message);
            }

            var box = laserInk.InkPresenter.StrokeContainer;
            var strokes = BuildLaserProbeStrokes();
            foreach (var stroke in strokes) box.AddStroke(stroke);

            // 0.9.13：照真实落笔那样补上外晕和白芯，截图才看得到最终观感
            AddLaserGlow(page, strokes);

            if (page.LaserGlowLayer is { } g)
            {
                var first = g.Children.OfType<Microsoft.UI.Xaml.Shapes.Polyline>().FirstOrDefault();
                InkProbe.Log($"LASER glow layer vis={g.Visibility} op={g.Opacity:0.00} "
                             + $"size={g.ActualWidth:0}x{g.ActualHeight:0} kids={g.Children.Count} "
                             + $"z={Canvas.GetZIndex(g)} parent={g.Parent?.GetType().Name} "
                             + $"frameKids={page.Frame.Children.Count} "
                             + $"pts={first?.Points.Count ?? -1} "
                             + $"at={Canvas.GetLeft(first):0},{Canvas.GetTop(first):0} "
                             + $"aw={first?.ActualWidth:0}x{first?.ActualHeight:0} "
                             + $"sw={first?.StrokeThickness:0.0} "
                             + $"stroke={(first?.Stroke as SolidColorBrush)?.Color.ToString() ?? "none"}");
            }

            EnqueueLaserBatch(page);

            InkProbe.Log($"LASER-PROBE tool={_tool} src={strokes.Count} "
                         + $"inLaser={box.GetStrokes().Count}");

            Title = $"LASER-PROBE strokes={box.GetStrokes().Count}";

            // 6 秒后（足以走完 2 秒等待 + 400ms 淡出）检查是不是真的清干净了
            var check = DispatcherQueue.CreateTimer();
            check.Interval = TimeSpan.FromSeconds(6);
            check.IsRepeating = false;
            check.Tick += (_, _) =>
            {
                var left = page.LaserInk?.InkPresenter.StrokeContainer.GetStrokes().Count ?? -1;
                var opacity = page.LaserInk?.Opacity ?? -1;
                var vis = page.LaserInk?.Visibility.ToString() ?? "none";
                InkProbe.Log($"LASER-PROBE expired strokes={left} opacity={opacity:0.00} vis={vis}");
                Title = $"LASER-PROBE expired strokes={left}";
            };
            check.Start();
        }
        catch (Exception ex)
        {
            InkProbe.Log("LASER-PROBE fail " + ex);
        }
    }

    /// <summary>
    /// 自检：激光笔**真的能被笔写出来**——用 InputInjector 注入一段真实笔迹。
    ///
    /// <para>
    /// 之前所有激光自检都是往 StrokeContainer 里塞 InkStroke，等于跳过了整条落笔链路，
    /// 0.4.8「激光层 Opacity=0，整层收不到笔」这种致命问题就这么全绿过去了。
    /// 这里走完整路径：切工具 → 注入笔 → 数激光层和普通层的笔迹条数。
    /// </para>
    /// </summary>
    public async Task LaserLiveProbeForTestAsync()
    {
        try
        {
            var entry = NoteLibrary.Current.CreateNote(null, "激光自检-实写", PaperKind.Blank);
            await OpenEntryAsync(entry);
            await Task.Delay(800);

            Activate();
            await Task.Delay(400);

            if (_active is not { } session || session.Pages.Count == 0)
            {
                InkProbe.Log("LASER-LIVE open failed");
                return;
            }

            var page = session.Pages[Math.Clamp(_pageIndex, 0, session.Pages.Count - 1)];
            EnsurePageInk(session, page);

            // ---- 注入器 + 屏幕坐标 ----
            var injector = Windows.UI.Input.Preview.Injection.InputInjector.TryCreate();
            if (injector is null)
            {
                InkProbe.Log("LASER-LIVE injector unavailable");
                return;
            }

            var scale = GetDpiForWindow(_hwnd) / 96.0;
            var origin = new NativePoint();
            ClientToScreen(_hwnd, ref origin);

            var center = Viewport.TransformToVisual(Root).TransformPoint(
                new Windows.Foundation.Point(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2));
            var sx = origin.X + center.X * scale;
            var sy = origin.Y + center.Y * scale;

            InkProbe.Log($"LASER-LIVE geom scale={scale:0.00} origin={origin.X},{origin.Y} "
                         + $"dip={center.X:0},{center.Y:0} px={sx:0},{sy:0} "
                         + $"win={AppWindow.Position.X},{AppWindow.Position.Y} "
                         + $"rootSize={Root.ActualWidth:0}x{Root.ActualHeight:0}");

            const uint pointerId = 91;
            void Pen(double x, double y,
                     Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions options,
                     double pressure)
            {
                var info = new Windows.UI.Input.Preview.Injection.InjectedInputPenInfo
                {
                    PointerInfo = new Windows.UI.Input.Preview.Injection.InjectedInputPointerInfo
                    {
                        PointerId = pointerId,
                        PointerOptions = options,
                        PixelLocation = new Windows.UI.Input.Preview.Injection.InjectedInputPoint
                        {
                            PositionX = (int)Math.Round(x),
                            PositionY = (int)Math.Round(y)
                        }
                    },
                    PenButtons = Windows.UI.Input.Preview.Injection.InjectedInputPenButtons.None,
                    Rotation = 0,
                    TiltX = 0,
                    TiltY = 0
                };

                if (pressure > 0)
                {
                    info.PenParameters = Windows.UI.Input.Preview.Injection.InjectedInputPenParameters.Pressure;
                    info.Pressure = pressure;
                }

                injector.InjectPenInput(info);
            }

            const Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions InRange =
                Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions.InRange;
            const Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions InContact =
                Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions.InContact;
            const Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions PointerDown =
                Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions.PointerDown;
            const Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions PointerUp =
                Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions.PointerUp;
            const Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions Update =
                Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions.Update;
            const Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions New =
                Windows.UI.Input.Preview.Injection.InjectedInputPointerOptions.New;

            // 在 (sx, sy+dy) 处画一条带压感的波浪线
            async Task InjectWaveAsync(double dy)
            {
                var half = 130 * scale;
                var amp = 32 * scale;
                var y0 = sy + dy;

                Pen(sx - half, y0, InRange | New, 0);
                await Task.Delay(60);
                Pen(sx - half, y0, InRange | InContact | PointerDown, 0.55);
                await Task.Delay(70);

                const int steps = 16;
                for (var i = 1; i <= steps; i++)
                {
                    Pen(sx - half + 2 * half * i / steps,
                        y0 + Math.Sin(i / (double)steps * Math.PI) * amp,
                        InRange | InContact | Update,
                        0.55);
                    await Task.Delay(16);
                }

                Pen(sx + half, y0, InRange | PointerUp, 0);
                await Task.Delay(700);
            }

            // ---- 0) 默认笔实写：打开笔记后一支笔都没切过，写出来到底是不是书法笔 ----
            //
            // 只读 CurrentInkAttributes() 是自欺 —— 它算的是「应该用什么」，不是 presenter 里
            // 实际是什么。0.4.11 就是这么漏的：图标是书法笔，可新建的 presenter 还带着系统
            // 默认圆头笔，落笔出来全是钢笔样，切一次工具才被 ApplyToolTo 纠正。
            // 真实笔输入的 DrawingAttributes 才是唯一能证明「落笔用了哪支笔」的东西。
            var firstInk = ActiveLayerOf(page).Ink;
            var firstBefore = firstInk?.InkPresenter.StrokeContainer.GetStrokes().Count ?? -1;
            await InjectWaveAsync(-168 * scale);
            var firstStrokes = firstInk?.InkPresenter.StrokeContainer.GetStrokes();
            var firstAttrs = firstStrokes is { Count: > 0 } fs ? fs[fs.Count - 1].DrawingAttributes : null;
            InkProbe.Log($"LASER-LIVE default-pen tool={_tool} strokes={firstBefore}->{firstStrokes?.Count} "
                         + $"tip={firstAttrs?.PenTip} size={firstAttrs?.Size.Width:0.#}x{firstAttrs?.Size.Height:0.#}");

            // ---- 1) 校准：先用钢笔画一笔，确认注入链路本身是通的 ----
            // 注入不通的话，激光那边「一条笔迹都没有」是假阴性，会白查半天。
            ToolCalligraphy.IsChecked = true;
            await Task.Delay(280);

            var activeInk = ActiveLayerOf(page).Ink;
            var penBefore = activeInk?.InkPresenter.StrokeContainer.GetStrokes().Count ?? -1;
            await InjectWaveAsync(-90 * scale);
            var penAfter = activeInk?.InkPresenter.StrokeContainer.GetStrokes().Count ?? -1;
            var penAttrs = activeInk?.InkPresenter.StrokeContainer.GetStrokes() is { Count: > 0 } ps
                ? ps[ps.Count - 1].DrawingAttributes
                : null;

            // 同一容器里紧跟着上一笔：上一笔（默认笔）应该是 Rectangle，这一笔（钢笔）应该是
            // Circle。两条并排出现，才说明这个探针真能区分两支笔，不是恒为同一个值。
            InkProbe.Log($"LASER-LIVE calib pen {penBefore}->{penAfter} tip={penAttrs?.PenTip}");

            // ---- 2) 激光笔：切工具后按住画一笔，**中途**就查一次画面 ----
            // 0.9.13 的重点就是这个「中途」：激光层已经摘笔（见 ApplyPenInputTo），
            // 笔按住时不再有湿墨，必须已经能看到六条描边。以前只查抬笔后的结果，
            // 「书写中是实心大红」这种毛病正好漏过去。
            ToolLaser.IsChecked = true;
            LaserSeconds = 30;   // 观察期别让它淡掉
            await Task.Delay(300);
            ApplyPenInputTo(page);
            await Task.Delay(200);

            if (page.LaserInk is not { } laserInk || page.LaserGlowLayer is not { } glow)
            {
                InkProbe.Log("LASER-LIVE no laser layer");
                return;
            }

            var box = laserInk.InkPresenter.StrokeContainer;
            box.Clear();

            var beforeActive = activeInk?.InkPresenter.StrokeContainer.GetStrokes().Count ?? -1;
            var glowBefore = glow.Children.Count;

            InkProbe.Log($"LASER-LIVE laser vis={laserInk.Visibility} op={laserInk.Opacity:0.00} "
                         + $"hit={laserInk.IsHitTestVisible} dev={laserInk.InkPresenter.InputDeviceTypes} "
                         + $"z={Canvas.GetZIndex(laserInk)} "
                         + $"size={laserInk.ActualWidth:0}x{laserInk.ActualHeight:0} "
                         + $"activeDev={activeInk?.InkPresenter.InputDeviceTypes} glow={glowBefore}");

            var half = 120 * scale;
            var amp = 30 * scale;
            var y0 = sy + 70 * scale;

            Pen(sx - half, y0, InRange | New, 0);
            await Task.Delay(60);
            Pen(sx - half, y0, InRange | InContact | PointerDown, 0.55);
            await Task.Delay(80);

            double Wave(double t) => Math.Sin(t * Math.PI) * amp;

            for (var i = 1; i <= 6; i++)
            {
                Pen(sx - half + 2 * half * i / 12.0, y0 + Wave(i / 12.0),
                    InRange | InContact | Update, 0.55);
                await Task.Delay(16);
            }

            await Task.Delay(160);

            // 这就是用户投诉的那一刻：笔还按着，画面上必须已经是光晕
            var midLayers = _laserLive?.Layers.Count ?? 0;
            var midPts = _laserLive?.Pts.Count ?? 0;
            var midGlow = glow.Children.Count;
            var midWet = box.GetStrokes().Count;
            InkProbe.Log($"LASER-LIVE holding live={(_laserLive is null ? "null" : "on")} "
                         + $"layers={midLayers} pts={midPts} glow={midGlow} wet={midWet}");

            // 自检专用：让「笔还按着」的画面停住几秒，方便独立进程抓屏比对
            if (Environment.GetEnvironmentVariable("FOCUSNOTE_LASER_HOLD_SHOT") == "1")
                await Task.Delay(4000);

            for (var i = 7; i <= 12; i++)
            {
                Pen(sx - half + 2 * half * i / 12.0, y0 + Wave(i / 12.0),
                    InRange | InContact | Update, 0.55);
                await Task.Delay(16);
            }

            Pen(sx + half, y0, InRange | PointerUp, 0);
            await Task.Delay(400);

            var afterWet = box.GetStrokes().Count;
            var afterActive = activeInk?.InkPresenter.StrokeContainer.GetStrokes().Count ?? -1;
            var glowAfter = glow.Children.Count;
            var ok = midLayers >= 6 && midPts >= 3 && midGlow > glowBefore
                     && midWet == 0 && afterWet == 0 && glowAfter > glowBefore
                     && afterActive == beforeActive;

            InkProbe.Log($"LASER-LIVE after glow={glowAfter} wet={afterWet} "
                         + $"active={beforeActive}->{afterActive} "
                         + $"midLayers={midLayers} midPts={midPts} ok={ok}");
            Title = $"LASER-LIVE mid={midPts}pts glow={glowAfter} ok={ok}";
        }
        catch (Exception ex)
        {
            InkProbe.Log("LASER-LIVE fail " + ex);
        }
    }

    /// <summary>造几条有手写感、带压感的曲线（圈 / 波浪 / 勾），用来观察激光笔迹和到点淡出。</summary>
    private List<InkStroke> BuildLaserProbeStrokes()
    {
        var builder = new InkStrokeBuilder();
        // 样本笔画用「当前激光笔」的颜色和粗细，截出来的才是用户真会看到的样子
        builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
        {
            Color = WithAlpha(_color, 0.88),
            Size = new Windows.Foundation.Size(LaserBaseWidth(), LaserBaseWidth()),
            PenTip = PenTipShape.Circle,
            FitToCurve = true,
            IgnorePressure = true,
            IgnoreTilt = true
        });

        var result = new List<InkStroke>();

        InkStroke Build(IReadOnlyList<Windows.Foundation.Point> pts, Func<int, int, float> pressure)
        {
            var list = new List<InkPoint>(pts.Count);
            for (var i = 0; i < pts.Count; i++) list.Add(new InkPoint(pts[i], pressure(i, pts.Count)));
            return builder.CreateStrokeFromInkPoints(list, System.Numerics.Matrix3x2.Identity);
        }

        // 一个圈：中间粗、两头细
        var loop = new List<Windows.Foundation.Point>();
        const double cx = 340, cy = 240, rx = 150, ry = 110;
        for (var i = 0; i <= 120; i++)
        {
            var a = i / 120.0 * Math.PI * 2 - 1.4;
            loop.Add(new Windows.Foundation.Point(
                cx + Math.Cos(a) * rx,
                cy + Math.Sin(a) * ry));
        }
        result.Add(Build(loop, (i, n) => (float)(0.5 + 0.5 * Math.Sin(i / (double)n * Math.PI))));

        // 一条水平波浪线
        var wave = new List<Windows.Foundation.Point>();
        for (var i = 0; i <= 60; i++)
            wave.Add(new Windows.Foundation.Point(120 + i * 7, 480 + Math.Sin(i * 0.42) * 26));
        result.Add(Build(wave, (i, n) => (float)(0.85 - 0.35 * i / n)));

        // 一个勾
        var tick = new List<Windows.Foundation.Point>
        {
            new(620, 180), new(660, 240), new(700, 300), new(760, 170), new(800, 120)
        };
        result.Add(Build(tick, (i, _) => (float)(0.7 + i * 0.06)));

        // 一条贴着纸面左上角起笔的长斜线：专门验「笔画挨着边时上面的圆头会不会被削掉」
        var edge = new List<Windows.Foundation.Point>();
        for (var i = 0; i <= 40; i++)
            edge.Add(new Windows.Foundation.Point(4 + i * 14, 4 + i * 7));
        result.Add(Build(edge, (_, _) => 0.95f));

        return result;
    }

    private static InkStroke MakeProbeStroke()
    {
        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
        {
            Color = Windows.UI.Color.FromArgb(255, 0x1E, 0x1B, 0x17),
            Size = new Windows.Foundation.Size(3, 3),
            PenTip = PenTipShape.Circle,
            FitToCurve = true
        });
        return builder.CreateStrokeFromInkPoints(
            new[]
            {
                new InkPoint(new Windows.Foundation.Point(100, 100), 1.0f),
                new InkPoint(new Windows.Foundation.Point(200, 200), 1.0f),
                new InkPoint(new Windows.Foundation.Point(300, 150), 1.0f)
            },
            System.Numerics.Matrix3x2.Identity);
    }

    /// <summary>
    /// 自检：备份能不能成包、包里的东西对不对、能不能被列出来。
    /// **不做还原**——还原会重写整个库，自检不该碰用户数据。
    /// </summary>
    public async Task BackupProbeForTestAsync()
    {
        try
        {
            // 探测是纯环境查询，但必须能验：认不出同步空间 = 备份静默留在本机，
            // 用户以为上了云，实际上一个字节都没出去（0.4.4 修的正是这个）。
            // 放在最前面单独打一行，探测本身卡住时一眼能看出来。
            var syncDir = BackupService.DetectNetdiskSyncDir();
            InkProbe.Log($"BACKUP-PROBE sync={syncDir ?? "none"} default={BackupService.DefaultDir}");
            InkProbe.Log($"BACKUP-PROBE raw={AppSettings.BackupDir} effective={AppSettings.EffectiveBackupDir}");
            InkProbe.Log($"BACKUP-PROBE cand {BackupService.DescribeCandidates()}");

            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "focusnote-backup-probe");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);

            var log = new System.Text.StringBuilder("BACKUP-PROBE");
            log.Append($" | sync={(syncDir is null ? "none" : "ok")}");

            await SaveActiveAsync();

            // 图片也得进包：往一本真笔记的图片目录里临时塞一张 1×1 的 PNG，
            // 备份完立刻删掉。不然「插了图的笔记还原回来图全丢」这种问题测不出来。
            string? probeImage = null;
            var note = NoteLibrary.Current.Notes.FirstOrDefault(n => !n.Trashed);
            if (note is not null)
            {
                try
                {
                    var imgDir = ImageLibrary.DirFor(note.Id);
                    Directory.CreateDirectory(imgDir);
                    probeImage = System.IO.Path.Combine(imgDir, "probe-backup.png");
                    File.WriteAllBytes(probeImage, Convert.FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
                }
                catch (Exception ex)
                {
                    InkProbe.Log("BACKUP-PROBE image seed fail " + ex.Message);
                }
            }

            var info = await Task.Run(() => BackupService.Create(dir, false));
            log.Append($" | create bytes={info.Bytes} notes={info.NoteCount} name={info.FileName}");

            var list = BackupService.List(dir);
            log.Append($" | list={list.Count} size={list[0].SizeText} broken={list[0].Broken}");

            using (var zip = System.IO.Compression.ZipFile.OpenRead(info.FilePath))
            {
                var names = zip.Entries.Select(e => e.FullName).ToList();
                var noteEntries = names.Count(n => n.StartsWith("notes/"));
                var imageEntries = names.Count(n => n.StartsWith("images/"));
                log.Append($" | entries={names.Count} index={names.Contains("index.json")} "
                         + $"folders={names.Contains("folders.json")} notes={noteEntries} "
                         + $"images={imageEntries} manifest={names.Contains("manifest.json")}");
            }

            if (probeImage is not null)
            {
                try
                {
                    File.Delete(probeImage);
                    var parent = System.IO.Path.GetDirectoryName(probeImage)!;
                    if (Directory.Exists(parent) && Directory.GetFileSystemEntries(parent).Length == 0)
                        Directory.Delete(parent);
                }
                catch { }
            }

            // 备份目录放进库目录里必须被拒，否则会把备份自己打包进去、越滚越大
            var guard = false;
            try
            {
                BackupService.Create(System.IO.Path.Combine(NoteLibrary.Current.RootDir, "loop"), false);
            }
            catch (InvalidOperationException) { guard = true; }
            log.Append($" | guard={guard}");

            InkProbe.Log(log.ToString());
            Title = "PROBE " + log;
        }
        catch (Exception ex)
        {
            InkProbe.Log("BACKUP-PROBE fail " + ex);
        }
    }

    /// <summary>从备份包还原整个库。会先关掉所有标签、把当前数据留底。</summary>
    private async Task RestoreFromBackupAsync(BackupInfo info)
    {
        var confirm = new FocusDialog
        {
            Title = "还原到这个备份？",
            Content = $"将用「{info.TimeText}」的备份（{info.NoteCount} 本笔记）覆盖当前的笔记和文件夹。\n\n"
                    + "还原前已把现在的整库存进本机时间线（「备份与还原 → 还原」里随时能切回）；旧版整包还原还会另留一份 restore-safety 副本。",
            PrimaryButtonText = "还原",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        StyleDialog(confirm);
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        ShowLoading("正在还原备份…");

        try
        {
            // 必须先把打开着的笔记落盘并关干净：内存里的会话会在下一次自动保存时
            // 把还原结果盖回去，看起来就是「还原了但内容没变」。
            foreach (var session in _sessions.ToList())
                await CloseSessionAsync(session);

            ShowHome();

            var result = await Task.Run(() => BackupService.Restore(info.FilePath, info.IncludePdf));

            // 还原出来是空库就空着，不能凭空塞示例笔记
            NoteLibrary.Current.Load(seedIfEmpty: false);

            // 名单和课件索引也在备份里；重读内存缓存，否则界面上还是还原前的旧名单/旧课件。
            RosterStore.Load();
            CoursewareStore.Invalidate();

            // 试卷索引要跟着重载：exams.json 也被还原覆盖了，
            // 不重读的话左栏还挂着备份里那本笔记的旧试卷
            ExamStore.Load();
            _examRoundId = "";
            _examTermId = "";
            _examThumbs.Clear();

            RefreshLibraryUi();

            var tips = new List<string>();

            if (result.MissingPdf.Count > 0)
            {
                var names = string.Join("、", result.MissingPdf.Take(5));
                var more = result.MissingPdf.Count > 5 ? " 等" : "";
                tips.Add($"有 {result.MissingPdf.Count} 个 PDF 原件不在这台机器上（{names}{more}），"
                       + "这些笔记打开后会缺底图；重新导入同一份 PDF 就能和笔迹对上。");
            }

            if (result.SafetyDir.Length > 0) tips.Add($"还原前的数据已留底：{result.SafetyDir}");

            InkProbe.Log($"RESTORE ok notes={result.NoteCount} pdf={result.RestoredPdf} "
                       + $"missing={result.MissingPdf.Count} src={info.FileName}");

            await ShowMessageAsync("还原完成",
                $"已还原 {result.NoteCount} 本笔记" + (tips.Count > 0 ? "\n\n" + string.Join("\n\n", tips) : ""));
        }
        catch (Exception ex)
        {
            InkProbe.Log("RESTORE fail " + ex.Message);
            await ShowMessageAsync("还原失败", ex.Message);
        }
        finally
        {
            HideLoading();
        }
    }

    /// <summary>
    /// 自检（<c>--tool-width-probe</c>）：验证「每支笔各自记住粗细」。
    ///
    /// <para>
    /// 走的完全是真实路径——直接设工具栏 RadioButton 的 IsChecked，让
    /// <c>Tool_Checked</c> / <c>Width_Checked</c> 自己去跑，不另开一条测试专用入口。
    /// </para>
    ///
    /// <para>
    /// 分两次进程：<c>FOCUSNOTE_TOOL_WIDTH_PROBE=write</c> 设定并存盘，
    /// 再以 <c>read</c> 启动，验证真能从 settings.json 恢复。
    /// </para>
    /// </summary>
    public async Task ToolWidthProbeForTestAsync()
    {
        var mode = Environment.GetEnvironmentVariable("FOCUSNOTE_TOOL_WIDTH_PROBE") ?? "read";

        void PickWidth(int idx)
        {
            var dots = new[] { WidthDot0, WidthDot1, WidthDot2 };
            // 同一组 RadioButton：先落到别的档，保证目标档这次一定触发 Checked
            //（已经是选中态时再赋 true 不发事件，探针就会漏掉「记录档位」那一步）。
            dots[(idx + 1) % 3].IsChecked = true;
            dots[idx].IsChecked = true;
        }

        try
        {
            await Task.Delay(600);

            if (mode == "write")
            {
                ToolPen.IsChecked = true;
                await Task.Delay(250);
                PickWidth(2);                       // 钢笔：粗
                await Task.Delay(250);

                ToolHighlighter.IsChecked = true;
                await Task.Delay(250);
                PickWidth(0);                       // 荧光笔：细
                await Task.Delay(400);

                var pen = _toolWidthSteps.TryGetValue(ToolKind.Pen, out var p) ? p : -1;
                var high = _toolWidthSteps.TryGetValue(ToolKind.Highlighter, out var h) ? h : -1;
                InkProbe.Log($"TOOL-WIDTH-PROBE write pen={pen} high={high} " +
                             $"saved=[{string.Join("|", AppSettings.ToolWidthSteps.Select(kv => $"{kv.Key}={kv.Value}"))}]");

                // 写完之后切回钢笔，确认「切走再切回来」当场也是对的
                ToolPen.IsChecked = true;
                await Task.Delay(300);
                InkProbe.Log($"TOOL-WIDTH-PROBE write back tool={_tool} step={_widthStep} " +
                             $"width={_width:0.##} penWidth={_widthSteps[2]:0.##}");
                return;
            }

            InkProbe.Log($"TOOL-WIDTH-PROBE read restored=[" +
                         $"{string.Join("|", _toolWidthSteps.Select(kv => $"{kv.Key}={kv.Value}"))}] " +
                         $"startTool={_tool} startStep={_widthStep}");

            ToolPen.IsChecked = true;
            await Task.Delay(300);
            var penStep = _widthStep;
            var penOk = penStep == 2 && Math.Abs(_width - _widthSteps[2]) < 0.001;

            ToolHighlighter.IsChecked = true;
            await Task.Delay(300);
            var highStep = _widthStep;
            var highOk = highStep == 0 && Math.Abs(_width - _widthSteps[0]) < 0.001;

            InkProbe.Log($"TOOL-WIDTH-PROBE read penStep={penStep} penOk={penOk} " +
                         $"highStep={highStep} highOk={highOk} ok={penOk && highOk}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("TOOL-WIDTH-PROBE fail " + ex);
        }
    }

}
