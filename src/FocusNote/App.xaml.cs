using System.IO;
using Microsoft.UI.Xaml;
using FocusNote.Services;

namespace FocusNote;

public partial class App : Application
{
    private Window? _window;

    /// <summary>自检用的单次定时器。必须留字段引用，否则会被 GC 掉、永不触发。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _probeTimer;

    public App()
    {
        InitializeComponent();

        UnhandledException += (_, e) =>
        {
            // 0.4.20：0xC000027B 是合成层 fail-fast，托管层抓不到；这里能抓到的是
            // 「本来就在吞、但会让 UI 停在半完成状态」的那一类异常（例如 0x80071393 重复 Add）。
            // 光记类型不够，把 stage 和当前文档规模一起打出来，下次能直接定位在哪一步。
            InkProbe.Log($"UNHANDLED {e.Exception?.GetType().Name}: {e.Exception?.Message}");
            Log(e.Exception);

            // 吞掉之后做一次轻量复位，别让残缺状态继续累积（复位里再抛就放弃，交给系统）。
            try { (_window as MainWindow)?.RecoverFromUnhandled(); }
            catch (Exception recoverEx) { InkProbe.Log("UNHANDLED recover fail " + recoverEx.Message); }

            e.Handled = true;
        };

        // 0.9.75：补两个「XAML 之外」的崩溃口。
        //
        // Application.UnhandledException 只覆盖 XAML 线程上被框架捡到的那一类；
        // 后台线程直接抛的、以及没人 await 的 Task 抛的，以前一行日志都不留 ——
        // 19:53 那次 Microsoft.UI.Xaml.dll / 0xC000027B（套索美化后缩放时崩）
        // 现场就是「日志停在 PEN INPUT applied」，什么异常都没记下来。
        // 这两个口至少能留下类型 + 完整栈，哪怕进程随后就被系统杀掉。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            InkProbe.Log($"FATAL appdomain terminating={e.IsTerminating}");
            Log(e.ExceptionObject as Exception);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            InkProbe.Log("FATAL unobserved task");
            Log(e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 0.9.76：堵 async void 这个口子。必须在建窗口之前装好 ——
        // 窗口构造里挂的那些 async 事件处理器，是在「方法开始执行」时捕获当前同步上下文的。
        GuardAsyncVoid();

        // 0.9.87：个人字形样本库要在第一次识别之前装好。
        // NoteLibrary.Current 是静态单例，RootDir 在这里已经可用（FOCUSNOTE_LIBRARY 也已生效）。
        Services.PersonalGlyphs.Load();

        // 支持把 PDF 拖到 exe 上或用命令行传入，也方便自动化验证
        var cli = Environment.GetCommandLineArgs();

        // 实验开关必须在建窗口之前设好：页面里的 InkCanvas 一创建就要决定是否
        // 激活自定义干燥（Loaded 之后就晚了）。正常启动这里是 false。
        MainWindow.DryProbeEnabled = Array.IndexOf(cli, "--dry-probe") >= 0;
        MainWindow.HideProbeEnabled = Array.IndexOf(cli, "--hide-probe") >= 0;

        var window = new MainWindow();
        _window = window;
        window.Activate();

        InkProbe.Log("ARGS " + string.Join(" ", cli));

        // 一次可传多份 PDF（资源管理器多选后「打开方式」）；--export <路径> 是自检参数，
        // 紧跟其后的路径不算待导入文件。
        var launchPaths = new List<string>();
        string? exportTo = null;
        for (var i = 1; i < cli.Length; i++)
        {
            if (cli[i] == "--export" && i + 1 < cli.Length)
            {
                exportTo = cli[++i];
                continue;
            }
            if (File.Exists(cli[i])) launchPaths.Add(cli[i]);
        }

        if (launchPaths.Count > 0)
        {
            _ = window.DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    // 0.9.45：双击 PDF 交给本程序打开，是在窗口首帧之前就要切编辑页的。
                    // 那会让合成层 fail-fast（0xC000027B），所以先等窗口真的起来。
                    await window.WhenWindowReadyAsync();
                    if (launchPaths.Count == 1)
                        await window.LoadPdfFromPathAsync(launchPaths[0]);
                    else
                        await window.LoadPdfsFromPathsAsync(launchPaths);
                    if (exportTo is not null) await window.ExportToAsync(exportTo);
                }
                catch (Exception ex) { Log(ex); }
            });
            return;
        }

        if (cli.Length > 1 && cli[1] == "--open-first")
        {
            HandleOpenFirst(window, cli);
            return;
        }

        if (cli.Length > 2 && cli[1] == "--open-title")
        {
            HandleOpenTitle(window, cli);
            return;
        }

        // ---- 数据驱动的简单 probe / 截图：精确参数名 → 延迟秒 → 动作 ----
        // 这些 probe 没有额外参数解析，只差「延迟几秒跑哪个方法」，用一张表表达，
        // 加新 probe 只需补一行，不用再抄 20 行 timer 样板。
        var simple = new (string Arg, int Delay, string Tag, Action Run)[]
        {
            ("--theme-probe",      4, "THEME-PROBE scheduled",       () => _ = window.ThemeProbeForTestAsync()),
            ("--settings-dialog",  4, "SETTINGS-DIALOG scheduled",   () => _ = window.SettingsDialogProbeForTestAsync()),
            ("--touch-probe",      3, "TOUCH-PROBE scheduled",       () => window.TouchProbeForTest()),
            ("--backup-probe",     5, "BACKUP-PROBE scheduled",      () => _ = window.BackupProbeForTestAsync()),
            ("--timeline-probe",   4, "TIMELINE-PROBE scheduled",   () => _ = window.TimelineProbeForTestAsync()),
            ("--repo-probe",       4, "REPO-PROBE scheduled",       () => _ = window.RepoProbeForTestAsync()),
            ("--restore-probe2",   4, "RESTORE2-PROBE scheduled",   () => _ = window.RestoreProbe2ForTestAsync()),
            ("--backup-dialog",    5, "BACKUP-DIALOG scheduled",     () => _ = window.ShowBackupDialogForTestAsync()),
            ("--backupcenter-probe", 5, "BACKUPCENTER scheduled",   () => _ = window.ShowBackupDialogForTestAsync()),
            ("--laser-probe",      5, "LASER-PROBE scheduled",       () => _ = window.LaserProbeForTestAsync()),
            ("--laser-live-probe", 5, "LASER-LIVE scheduled",        () => _ = window.LaserLiveProbeForTestAsync()),
            ("--many-pdf-probe",   4, "MANY-PDF-PROBE scheduled",    () => _ = window.ManyPdfProbeForTestAsync()),
            ("--dialog-probe",     4, "DIALOG-PROBE scheduled",      () => _ = window.DialogProbeForTestAsync()),
            ("--pdf-then-new-probe", 4, "PDF-NEW-PROBE scheduled",   () => _ = window.PdfThenNewProbeForTestAsync()),
            ("--new-note-probe",   4, "NEW-NOTE-PROBE scheduled",    () => _ = window.NewNoteProbeForTestAsync()),
            ("--tool-probe",       5, "TOOL-PROBE scheduled",        () => _ = window.ToolProbeForTestAsync()),
            ("--layer-probe",      5, "LAYER-PROBE scheduled",       () => _ = window.LayerProbeForTestAsync()),
            ("--calc-probe",       3, "CALC-PROBE scheduled",        () => window.CalcProbeForTest()),
            ("--roll-probe",       3, "ROLL-PROBE scheduled",        () => window.RollProbeForTest()),
            ("--roll-live",        3, "ROLL-LIVE scheduled",         () => _ = window.RollLiveForTestAsync()),
            ("--new-note",         0, "NEW-NOTE scheduled",          () => _ = window.ShowNewNoteDialogForTestAsync()),
            ("--demo-ink",         12, "DEMO-INK scheduled",         () => _ = window.DemoInkForTestAsync()),
            ("--snap-probe",        1, "SNAP-PROBE scheduled",        () => Services.InkProbe.Log(Services.ShapeSnap.SelfTest())),
            ("--reco-probe",        1, "RECO-PROBE scheduled",        () => Services.CharRecognizer.SelfTest()),
            ("--stroke-rec-probe",  1, "STROKE-REC scheduled",        () => Services.StrokeRecognizer.SelfTest()),
            ("--glyph-learn-probe", 1, "GLYPH-LEARN scheduled",       () => Services.PersonalGlyphs.SelfTest()),
            ("--digit-probe",       1, "DIGIT-PROBE scheduled",       () => Services.DigitGeometry.SelfTest()),
            ("--digit-e2e",         8, "DIGIT-E2E scheduled",         () => window.DigitE2EForTest()),
            ("--single-e2e",        8, "SINGLE-E2E scheduled",        () => window.SingleE2EForTest()),
            ("--snap-demo",         4, "SNAP-DEMO scheduled",         () => _ = window.SnapDemoForTestAsync()),
            ("--snap-live",         4, "SNAP-LIVE scheduled",         () => _ = window.SnapLiveForTestAsync()),
            ("--tile-probe",        4, "TILE-PROBE scheduled",        () => _ = window.TileProbeForTestAsync()),
            ("--ai-lasso-probe",    5, "AI-LASSO scheduled",         () => _ = window.AiLassoProbeForTestAsync()),
            ("--pdf-ink-lasso-probe", 5, "PDF-INK-LASSO scheduled",  () => _ = window.PdfInkLassoProbeForTestAsync()),
            ("--ai-settings-probe", 4, "AI-SETTINGS scheduled",      () => _ = window.AiSettingsProbeForTestAsync()),
            ("--ai-http-probe",     4, "AI-HTTP scheduled",          () => _ = window.AiHttpProbeForTestAsync()),
            ("--exam-live-probe",   6, "EXAM-LIVE scheduled",        () => _ = window.ExamLiveProbeForTestAsync()),
            ("--exam-paper-probe",  6, "EXAM-PAPER scheduled",       () => _ = window.ExamPaperProbeForTestAsync()),
            ("--ai-thinking-probe", 4, "AI-THINKING scheduled",       () => window.ThinkingProbeForTest()),
            ("--ai-solve-probe",    4, "AI-SOLVE scheduled",         () => _ = window.AiSolveProbeForTestAsync()),
            ("--ai-panel-probe",    5, "AI-PANEL scheduled",         () => _ = window.AiPanelProbeForTestAsync()),
            ("--palette-probe",     5, "PALETTE-PROBE scheduled",     () => _ = window.PaletteProbeForTestAsync()),
            ("--pen-settings-probe", 5, "PEN-SETTINGS scheduled",     () => _ = window.PenSettingsProbeForTestAsync()),
            ("--dialog-pen-probe",  5, "DIALOG-PEN scheduled",        () => _ = window.DialogPenProbeForTestAsync()),
            ("--focus-dialog-probe", 5, "FOCUS-DIALOG-PROBE scheduled", () => _ = window.FocusDialogProbeForTestAsync()),
            ("--ime-probe",         5, "IME-PROBE scheduled",           () => _ = window.ImeProbeForTestAsync()),
            ("--quick-panel-probe",  5, "QUICK-PANEL scheduled",         () => _ = window.QuickPanelProbeForTestAsync()),
            ("--pen-ink-probe",    5, "PEN-INK scheduled",            () => _ = window.PenInkProbeForTestAsync()),
            ("--pen-preview",      5, "PEN-PREVIEW scheduled",        () => _ = window.PenPreviewProbeForTestAsync()),
            ("--live-ink-probe",   5, "LIVE-INK scheduled",            () => _ = window.LiveInkProbeForTestAsync()),
            ("--pen-feel-probe",   5, "PEN-FEEL scheduled",            () => _ = window.PenFeelProbeForTestAsync()),
            ("--live-ink-preview", 5, "LIVE-INK-PREVIEW scheduled",     () => _ = window.LiveInkPreviewForTestAsync()),
            ("--ink-width-calib", 5, "INK-WIDTH-CALIB scheduled",       () => _ = window.InkWidthCalibrationForTestAsync()),
            ("--live-ink-e2e",     5, "LIVE-INK-E2E scheduled",         () => _ = window.LiveInkE2EForTestAsync()),
            ("--tile-demo",         4, "TILE-DEMO scheduled",         () => _ = window.TileDemoForTestAsync()),
            ("--zoom-perf",         4, "ZOOM-PERF scheduled",         () => _ = window.ZoomPerfForTestAsync()),
            ("--zoom-frame-prof",   4, "ZOOM-FRAME scheduled",        () => _ = window.ZoomFrameProfForTestAsync()),
            ("--paper-stress",       5, "PAPER-STRESS scheduled",       () => _ = window.PaperStressForTestAsync()),
            ("--paper-style-probe",  1, "PAPER-STYLE scheduled",        () => window.PaperStyleProbeForTest()),
            ("--dark-mode-probe",     4, "DARK-PROBE scheduled",         () => _ = window.DarkModeProbeForTestAsync()),
            ("--dark-editor",         4, "DARK-EDITOR scheduled",         () => _ = window.DarkEditorForTestAsync()),
            ("--tape-probe",         6, "TAPE-PROBE scheduled",         () => _ = window.TapeProbeForTestAsync()),
            ("--tape-demo",          6, "TAPE-DEMO scheduled",          () => _ = window.TapeDemoForTestAsync()),
            ("--dialog-ink-demo",     7, "DIALOG-INK-DEMO scheduled",     () => _ = window.DialogInkDemoForTestAsync()),
            ("--folder-probe",        5, "FOLDER-PROBE scheduled",        () => _ = window.FolderCollapseProbeForTestAsync()),
            ("--folder-order-probe",  5, "FOLDER-ORDER-PROBE scheduled",  () => _ = window.FolderOrderProbeForTestAsync()),
            ("--home-probe",          4, "HOME-PROBE scheduled",          () => _ = window.HomeRedesignProbeForTestAsync()),
            ("--tool-width-probe",    5, "TOOL-WIDTH-PROBE scheduled",    () => _ = window.ToolWidthProbeForTestAsync()),
            ("--highlighter-probe",   5, "HL-PROBE scheduled",            () => _ = window.HighlighterProbeForTestAsync()),
            ("--reopen-probe",        5, "REOPEN-PROBE scheduled",        () => _ = window.ReopenProbeForTestAsync()),
            ("--shape-curve-probe",   5, "SHAPE-CURVE scheduled",         () => window.ShapeCurveProbeForTest()),
            ("--pagerange-probe",     1, "PAGERANGE scheduled",            () => window.PageRangeProbeForTest()),
            ("--exam-analysis-probe", 5, "EXAM-ANALYSIS scheduled",        () => _ = window.ExamAnalysisProbeForTestAsync()),
            ("--image-drop-probe",    4, "IMAGE-DROP scheduled",            () => _ = window.ImageDropProbeForTestAsync(DropProbeImagePath(cli))),
            ("--update-probe",        2, "UPDATE-PROBE scheduled",          () => window.UpdateProbeForTest()),
        };

        foreach (var (arg, delay, tag, run) in simple)
        {
            if (cli.Length > 1 && cli[1] == arg)
            {
                ScheduleProbe(window, delay, tag, run);
                return;
            }
        }

        // ---- 带参数的 probe / 截图（前缀匹配，需要解析参数）----
        if (cli.Length > 1 && cli[1].StartsWith("--dialog-ink-demo="))
        {
            var mode = cli[1]["--dialog-ink-demo=".Length..].Trim('"');
            ScheduleProbe(window, 7, $"DIALOG-INK-DEMO scheduled mode={mode}",
                () => _ = window.DialogInkDemoForTestAsync(mode));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--page-menu-shot="))
        {
            var path = cli[1]["--page-menu-shot=".Length..];
            ScheduleProbe(window, 4, $"PAGE-MENU-SHOT scheduled -> {path}",
                () => _ = window.PageMenuShotForTestAsync(path));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--pen-icon-shot="))
        {
            var dir = cli[1]["--pen-icon-shot=".Length..];
            ScheduleProbe(window, 4, $"PEN-ICON-SHOT scheduled -> {dir}",
                () => _ = window.PenIconShotForTestAsync(dir));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--ai-crop-probe="))
        {
            var pdf = cli[1]["--ai-crop-probe=".Length..].Trim('"');
            ScheduleProbe(window, 4, $"AI-CROP-PROBE scheduled -> {pdf}",
                () => _ = window.AiCropProbeForTestAsync(pdf));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--batch-shot="))
        {
            var dir = cli[1]["--batch-shot=".Length..];
            ScheduleProbe(window, 4, $"BATCH-SHOT scheduled -> {dir}",
                () => _ = window.BatchShotForTestAsync(dir));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--cw-probe="))
        {
            var html = cli[1]["--cw-probe=".Length..].Trim('"');
            ScheduleProbe(window, 5, $"CW-PROBE scheduled -> {html}",
                () => _ = window.CoursewareProbeForTestAsync(html));
            return;
        }

        if (cli.Length > 1 && cli[1] == "--beautify-isolate-probe")
        {
            // 造一本自检笔记跑「美化只动新字」，跑完自己删掉。
            // 建议配 FOCUSNOTE_LIBRARY 临时库，连库都不用碰。
            ScheduleProbe(window, 6, "ISOLATE scheduled",
                () => window.BeautifyIsolateProbeForTest());
            return;
        }

        if (cli.Length > 1 && cli[1] == "--beautify-incremental-probe")
        {
            // 0.9.81：三段式验证「只认新写的、老字一个不碰」。
            ScheduleProbe(window, 6, "INCR scheduled",
                () => window.BeautifyIncrementalProbeForTest());
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--analysis-shot="))
        {
            var dir = cli[1]["--analysis-shot=".Length..];
            ScheduleProbe(window, 4, $"ANALYSIS-SHOT scheduled -> {dir}",
                () => _ = window.AnalysisShotForTestAsync(dir));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--exam-import-shot="))
        {
            var dir = cli[1]["--exam-import-shot=".Length..];
            ScheduleProbe(window, 4, $"EXAM-IMPORT-SHOT scheduled -> {dir}",
                () => _ = window.ExamImportShotForTestAsync(dir));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--exam-shot="))
        {
            var path = cli[1]["--exam-shot=".Length..];
            ScheduleProbe(window, 3, $"EXAM-SHOT scheduled -> {path}",
                () => _ = window.ExamShotForTestAsync(path));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--theme-shot="))
        {
            // 写法：--theme-shot=Dark（首页）/ --theme-shot=Dark|editor / --theme-shot=Dark|settings
            var spec = cli[1]["--theme-shot=".Length..].Split('|');
            var mode = spec[0];
            var view = spec.Length > 1 ? spec[1] : "home";
            var path = Path.Combine(Path.GetTempPath(),
                $"focusnote-theme-{mode.ToLowerInvariant()}-{view}.png");

            ScheduleProbe(window, 4, $"THEME-SHOT scheduled {mode} view={view}",
                () => _ = window.ThemeShotForTestAsync(mode, path, view));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--cover-shot="))
        {
            // 写法：--cover-shot=<png>|home / new / pick
            var spec = cli[1]["--cover-shot=".Length..].Split('|');
            var path = spec[0];
            var mode = spec.Length > 1 ? spec[1] : "home";

            ScheduleProbe(window, 3, $"COVER-SHOT scheduled {mode} -> {path}",
                () => _ = window.CoverShotForTestAsync(path, mode));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--demo-shot="))
        {
            var path = cli[1]["--demo-shot=".Length..];
            ScheduleProbe(window, 12, $"DEMO-SHOT scheduled -> {path}",
                () => _ = window.DemoShotForTestAsync(path));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--image-shot="))
        {
            // 写法：--image-shot=<图片路径>|<输出png>
            var spec = cli[1]["--image-shot=".Length..].Split('|');
            var src = spec[0];
            var path = spec.Length > 1
                ? spec[1]
                : Path.Combine(Path.GetTempPath(), "focusnote-image-shot.png");

            ScheduleProbe(window, 4, $"IMAGE-SHOT scheduled {src} -> {path}",
                () => _ = window.ImageShotForTestAsync(src, path));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--roll-shot="))
        {
            // 写法：
            //   --roll-shot=<png>            只渲染浮层面板
            //   --roll-shot=<png>|full       渲染整个窗口（看工具栏按钮位置）
            //   --roll-shot=<png>|mid        24 人的班（最常见的班额）
            //   --roll-shot=<png>|many       42 人的班（看扇区变细以后的样子）
            //   --roll-shot=<png>|n=58       指定人数
            //   --roll-shot=<png>|fullscreen 先点「放大」再截（投屏形态）
            //   以上用逗号可以组合：|fullscreen,mid
            var spec = cli[1]["--roll-shot=".Length..].Split('|');
            var pngPath = spec[0];
            var flags = spec.Length > 1 ? spec[1].Split(',') : [];
            var full = flags.Contains("full");
            var fullscreen = flags.Contains("fullscreen");

            var count = flags.Contains("many") ? 42 : flags.Contains("mid") ? 24 : 12;
            var big = flags.Contains("big");
            var nFlag = flags.FirstOrDefault(x => x.StartsWith("n=", StringComparison.Ordinal));
            if (nFlag is not null && int.TryParse(nFlag[2..], out var nv)) count = Math.Clamp(nv, 0, 200);

            ScheduleProbe(window, 3, $"ROLL-SHOT scheduled -> {pngPath} full={full} n={count} screen={fullscreen} big={big}",
                () => _ = window.RollShotForTestAsync(pngPath, full, count, fullscreen, big));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--tint-demo="))
        {
            // 写法：--tint-demo=<png>|cream（不写底色就用默认的米黄）
            // 在探针库里新建一本笔记 → 插一条空白 → 切底色 → 渲染成 PNG。
            // 核对「纸底颜色 / 格线还在 / 空白带的缝同色」三件事，见 MainWindow.Tint.cs
            var spec = cli[1]["--tint-demo=".Length..].Split('|');
            var pngPath = spec[0];
            var demoTint = spec.Length > 1 && spec[1].Length > 0 ? spec[1] : Services.PaperTint.Default;

            ScheduleProbe(window, 5, $"TINT-DEMO scheduled -> {pngPath} tint={demoTint}",
                () => _ = window.TintDemoForTestAsync(pngPath, demoTint));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--roll-roster-shot="))
        {
            var pngPath = cli[1]["--roll-roster-shot=".Length..];
            ScheduleProbe(window, 3, $"ROLL-ROSTER-SHOT scheduled -> {pngPath}",
                () => _ = window.RollRosterShotForTestAsync(pngPath));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--roll-spin-shot="))
        {
            var pngPath = cli[1]["--roll-spin-shot=".Length..];
            ScheduleProbe(window, 3, $"ROLL-SPIN scheduled -> {pngPath}",
                () => _ = window.RollSpinProbeForTestAsync(pngPath));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--restore-probe="))
        {
            var zip = cli[1]["--restore-probe=".Length..];
            ScheduleProbe(window, 5, "RESTORE-PROBE scheduled " + zip,
                () => _ = window.RestoreProbeForTestAsync(zip));
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--stress-probe="))
        {
            // 用法：--stress-probe=九年级|冠森初二②班|冠森初二①班
            var titles = cli[1]["--stress-probe=".Length..]
                .Split('|', StringSplitOptions.RemoveEmptyEntries);

            _ = window.DispatcherQueue.TryEnqueue(async () =>
            {
                try { await window.StressProbeForTestAsync(titles); }
                catch (Exception ex) { Log(ex); }
            });
            return;
        }

        if (cli.Length > 1 && cli[1].StartsWith("--image-probe="))
        {
            // 用法：--image-probe=C:\path\pic.png
            var imagePath = cli[1]["--image-probe=".Length..];
            _ = window.DispatcherQueue.TryEnqueue(async () =>
            {
                try { await window.ImageProbeForTestAsync(imagePath); }
                catch (Exception ex) { Log(ex); }
            });
            return;
        }

        // 普通启动（没有 probe 参数）才检查更新：所有 probe / 打开文档的分支都已
        // 提前 return，能走到这里的就是正常启动。放到这里是因为它以前被写在
        // HandleOpenTitle 末尾，而那个方法只在 cli.Length > 2 时才会进入，
        // 里面的 cli.Length == 1 永远为假，启动检查实际上从未执行。
        // 仓库没配 / 20 小时内查过，方法内部会静默跳过。
        ScheduleProbe(window, 6, "UPDATE-CHECK scheduled",
            () => _ = window.CheckUpdateOnStartupAsync());
    }

    /// <summary>--open-first：跳过首页直接进最近的笔记，后面可跟 --ruler-probe / --beautify-probe 等子 probe。</summary>
    private void HandleOpenFirst(MainWindow window, string[] cli)
    {
        // 第二个参数 --width-tune：进入后自动展开粗细微调行（离屏验证用）
        // 第二个参数 --ruler-probe：进入后打开直尺并把吸附诊断写进标题栏和 ink.log
        // 第二个参数 --beautify-probe[=页码]：进入后对那一页跑一遍手写美化并写诊断
        var tune = cli.Length > 2 && cli[2] == "--width-tune";
        var widthProbe = cli.Length > 2 && cli[2] == "--width-probe";
        var probe = cli.Length > 2 && cli[2] == "--ruler-probe";
        var beautifyProbe = cli.Length > 2 && cli[2].StartsWith("--beautify-probe");

        var beautifyPage = 65;
        if (beautifyProbe)
        {
            var eq = cli[2].IndexOf('=');
            if (eq > 0 && int.TryParse(cli[2][(eq + 1)..], out var n)) beautifyPage = n - 1;
        }

        _ = window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                // 0.9.45：窗口首帧之前切编辑页会让合成层崩，先等它起来
                await window.WhenWindowReadyAsync();
                await window.OpenFirstNoteAsync();
                if (tune) window.ShowWidthTuneForTest();
                if (widthProbe) window.WidthClickProbeForTest();
            }
            catch (Exception ex) { Log(ex); }
        });

        // 直尺自检单独定时跑：OpenFirstNoteAsync 在大 PDF 上可能几十秒不返回，
        // 挂在它后面等，probe 就永远不执行（表现为日志里只有 TAB switch）。
        // 用 UI 线程自己的 DispatcherQueueTimer：跨线程碰 window.DispatcherQueue 会静默失败。
        if (probe)
            ScheduleProbe(window, 6, "PROBE scheduled", () => window.RulerProbeForTest());

        if (beautifyProbe)
            ScheduleProbe(window, 7, $"BEAUTIFY-PROBE scheduled page={beautifyPage + 1}",
                () => window.BeautifyProbeForTest(beautifyPage));

        // --beautify-menu-probe：验「字体美化图标」的两次点击（开启 / 弹菜单）
        if (cli.Length > 2 && cli[2] == "--beautify-menu-probe")
            ScheduleProbe(window, 8, "BEAUTIFY-MENU-PROBE scheduled",
                () => _ = window.BeautifyMenuProbeForTestAsync());

        // --margin-probe：页面留白（加留白 / 内容跟着挪 / 存盘 / 撤销 / 导出 / 清除）
        if (cli.Length > 2 && cli[2] == "--margin-probe")
            ScheduleProbe(window, 9, "MARGIN-PROBE scheduled",
                () => _ = window.MarginProbeForTestAsync());

        // --page-probe：本页菜单（插入 / 删除 / 换纸）逐项核对
        if (cli.Length > 2 && cli[2] == "--page-probe")
            ScheduleProbe(window, 6, "PAGE-PROBE scheduled",
                () => _ = window.PageProbeForTestAsync());

        // --margin-probe：页面留白（同上的短路径）
        if (cli.Length > 2 && cli[2] == "--margin-probe")
            ScheduleProbe(window, 6, "MARGIN-PROBE scheduled",
                () => _ = window.MarginProbeForTestAsync());

        // --exam-probe：试卷库（照片合成 / 分类 / 左栏树 / 卡片 / 导出 / 备份包含）
        if (cli.Length > 2 && cli[2] == "--exam-probe")
            ScheduleProbe(window, 6, "EXAM-PROBE scheduled",
                () => _ = window.ExamProbeForTestAsync());
    }

    /// <summary>--open-title：按标题片段直接打开某本笔记，后面可跟一堆 --xxx-probe 子自检。</summary>
    private void HandleOpenTitle(MainWindow window, string[] cli)
    {
        var text = cli[2];
        _ = window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await window.WhenWindowReadyAsync();
                await window.OpenByTitleAsync(text);
            }
            catch (Exception ex) { Log(ex); }
        });

        // 一堆「打开后延时跑」的子 probe，统一用「第 3 参数名 → 延迟 → 动作」表匹配。
        // 带页码参数的（--beautify-probe=N 之类）需要单独解析，单独分支。
        var pageArg = cli.Length > 3 ? cli[3] : null;

        // 先处理带参数的分支
        if (pageArg is not null && pageArg == "--pentail-probe")
        {
            ScheduleProbe(window, 8, "PENTAIL-PROBE scheduled",
                () => window.PenTailProbeForTest());
            return;
        }

        if (pageArg is not null && pageArg == "--charpick-probe")
        {
            ScheduleProbe(window, 9, "CHARPICK-PROBE scheduled",
                () => window.CharPickProbeForTest());
            return;
        }

        if (pageArg is not null && pageArg == "--line-ocr-probe")
        {
            ScheduleProbe(window, 8, "LINE-OCR-NOTE scheduled",
                () => _ = window.LineOcrNoteProbeForTestAsync());
            return;
        }

        if (pageArg is not null && pageArg == "--line-ocr-auto-probe")
        {
            ScheduleProbe(window, 8, "LINE-OCR-AUTO scheduled",
                () => _ = window.LineOcrAutoProbeForTestAsync());
            return;
        }

        // 0.9.76：缩放崩溃复现（缩小 → 停手重建纸面 → 附近页补墨迹层）
        if (pageArg is not null && pageArg == "--zoom-note-probe")
        {
            ScheduleProbe(window, 9, $"ZOOM-NOTE scheduled title={text}",
                () => _ = window.ZoomNoteProbeForTestAsync());
            return;
        }

        if (pageArg is not null && pageArg == "--margin-probe")
        {
            ScheduleProbe(window, 9, $"MARGIN-PROBE scheduled title={text}",
                () => _ = window.MarginProbeForTestAsync());
            return;
        }

        if (pageArg is not null && pageArg == "--margin-demo")
        {
            ScheduleProbe(window, 9, $"MARGIN-DEMO scheduled title={text}",
                () => _ = window.MarginDemoForTestAsync());
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--stroke-dump"))
        {
            var dumpPage = 0;
            var deq = pageArg.IndexOf('=');
            if (deq > 0 && int.TryParse(pageArg[(deq + 1)..], out var dn)) dumpPage = dn - 1;

            ScheduleProbe(window, 8, $"STROKE-DUMP scheduled page={dumpPage + 1}",
                () => window.StrokeDumpProbeForTest(dumpPage));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--beautify-probe"))
        {
            var page = 65;
            var eq = pageArg.IndexOf('=');
            if (eq > 0 && int.TryParse(pageArg[(eq + 1)..], out var n)) page = n - 1;

            ScheduleProbe(window, 8, $"BEAUTIFY-PROBE scheduled page={page + 1} title={text}",
                () => window.BeautifyProbeForTest(page));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--lasso-probe"))
        {
            var lassoPage = -1;
            var leq = pageArg.IndexOf('=');
            if (leq > 0 && int.TryParse(pageArg[(leq + 1)..], out var lp)) lassoPage = lp - 1;

            ScheduleProbe(window, 8, $"LASSO-PROBE scheduled page={lassoPage + 1}",
                () => window.LassoProbeForTest(lassoPage));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--lasso-beautify-probe"))
        {
            var lbPage = 0;
            var lbEq = pageArg.IndexOf('=');
            if (lbEq > 0 && int.TryParse(pageArg[(lbEq + 1)..], out var lbp)) lbPage = lbp - 1;

            ScheduleProbe(window, 8, $"LASSO-BEAUTIFY-PROBE scheduled page={lbPage + 1}",
                () => window.LassoBeautifyProbeForTest(lbPage));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--text-tools-probe"))
        {
            var ttPage = 66;
            var ttEq = pageArg.IndexOf('=');
            if (ttEq > 0 && int.TryParse(pageArg[(ttEq + 1)..], out var ttp)) ttPage = ttp - 1;

            ScheduleProbe(window, 8, $"TEXT-TOOLS-PROBE scheduled page={ttPage + 1}",
                () => window.TextToolsProbeForTest(ttPage));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--restore-probe"))
        {
            var restorePage = 65;
            var se = pageArg.IndexOf('=');
            if (se > 0 && int.TryParse(pageArg[(se + 1)..], out var sp)) restorePage = sp - 1;

            ScheduleProbe(window, 8, $"RESTORE-PROBE scheduled page={restorePage + 1}",
                () => window.RestoreProbeForTest(restorePage));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--erase-run"))
        {
            var runPage = 65;
            var re = pageArg.IndexOf('=');
            if (re > 0 && int.TryParse(pageArg[(re + 1)..], out var rp)) runPage = rp - 1;

            ScheduleProbe(window, 8, $"ERASE-RUN scheduled page={runPage + 1}",
                () => window.EraseRunForTest(runPage));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--erase-probe"))
        {
            var erasePage = 65;
            var ee = pageArg.IndexOf('=');
            if (ee > 0 && int.TryParse(pageArg[(ee + 1)..], out var ep)) erasePage = ep - 1;

            ScheduleProbe(window, 8, $"ERASE-PROBE scheduled page={erasePage + 1}",
                () => window.EraseProbeForTest(erasePage));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--thumb-probe"))
        {
            var thumbPage = 65;
            var thumbWidth = 240;

            var teq = pageArg.IndexOf('=');
            if (teq > 0)
            {
                var spec = pageArg[(teq + 1)..].Split('@');
                if (int.TryParse(spec[0], out var tp)) thumbPage = tp - 1;
                if (spec.Length > 1 && int.TryParse(spec[1], out var tw)) thumbWidth = tw;
            }

            ScheduleProbe(window, 8, $"THUMB-PROBE scheduled page={thumbPage + 1} w={thumbWidth}",
                () => window.ThumbProbeForTest(thumbPage, thumbWidth));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--beautify-scan="))
        {
            var range = pageArg["--beautify-scan=".Length..].Split('-');
            var from = int.TryParse(range[0], out var a) ? a - 1 : 0;
            var to = range.Length > 1 && int.TryParse(range[1], out var b) ? b - 1 : from;

            ScheduleProbe(window, 8, $"BEAUTIFY-SCAN scheduled {from + 1}..{to + 1}",
                () => window.BeautifyScanForTest(from, to));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--beautify-isolate-probe"))
        {
            // 可带页号：--beautify-isolate-probe=3（1 起算）
            var raw = pageArg.Length > "--beautify-isolate-probe".Length
                ? pageArg["--beautify-isolate-probe=".Length..]
                : "1";
            var pageNo = int.TryParse(raw, out var ip) ? ip - 1 : 0;

            ScheduleProbe(window, 8, $"ISOLATE scheduled page={pageNo + 1}",
                () => window.BeautifyIsolateProbeForTest(pageNo));
            return;
        }

        if (pageArg is not null && pageArg.StartsWith("--beautify-variants="))
        {
            var raw = pageArg["--beautify-variants=".Length..];
            var pageNo = int.TryParse(raw, out var p) ? p - 1 : 0;

            ScheduleProbe(window, 8, $"VARIANTS scheduled page={pageNo + 1}",
                () => window.BeautifyVariantsForTest(pageNo));
            return;
        }

        // 无参数子 probe：精确匹配
        var subSimple = new (string Arg, int Delay, string Tag, Action Run)[]
        {
            ("--beautify-menu-probe", 8, "BEAUTIFY-MENU-PROBE scheduled", () => _ = window.BeautifyMenuProbeForTestAsync()),
            ("--eraser-probe",       8, "ERASER-PROBE scheduled",         () => window.EraserProbeForTest()),
        };

        foreach (var (arg, delay, tag, run) in subSimple)
        {
            if (pageArg is not null && pageArg == arg)
            {
                ScheduleProbe(window, delay, tag, run);
                return;
            }
        }

        // --export-dialog-probe [截图目录]：打开选页弹窗、截图、关掉（0.9.89）
        if (pageArg is not null && pageArg == "--export-dialog-probe")
        {
            var shotDir = cli.Length > 4
                ? cli[4]
                : Path.Combine(Path.GetTempPath(), "focusnote-export-dialog");

            ScheduleProbe(window, 9, $"EXPORT-DIALOG scheduled dir={shotDir}",
                () => _ = window.ExportDialogProbeForTestAsync(shotDir));
            return;
        }

        // --export-thumb-ink-probe [截图目录]：给每页写墨迹，打开选页弹窗截图，
        // 验手写笔记的导出缩略图能看见墨迹（导出缩略图回归验证）
        if (pageArg is not null && pageArg == "--export-thumb-ink-probe")
        {
            var shotDir = cli.Length > 4
                ? cli[4]
                : Path.Combine(Path.GetTempPath(), "focusnote-export-ink");
            ScheduleProbe(window, 9, $"EXPORT-THUMB-INK scheduled dir={shotDir}",
                () => _ = window.ExportThumbInkProbeForTestAsync(shotDir));
            return;
        }

        // --export-pages=页码，输出路径紧跟在它后面（cli[4]）：
        // 用法 `--open-title <标题> --export-pages=1,3-5 <输出.pdf>`（0.9.89）
        if (pageArg is not null && pageArg.StartsWith("--export-pages="))
        {
            var range = pageArg["--export-pages=".Length..];
            var outPath = cli.Length > 4 ? cli[4] : "";

            if (outPath.Length == 0)
            {
                InkProbe.Log("EXPORT-PAGES missing output path");
                return;
            }

            ScheduleProbe(window, 8, $"EXPORT-PAGES scheduled range={range} path={outPath}",
                () => _ = window.ExportPagesProbeForTestAsync(range, outPath));
            return;
        }

        // --export-to=路径：把这本笔记导出成 PDF（自检用，绕开文件选择框）
        if (pageArg is not null && pageArg.StartsWith("--export-to="))
        {
            var outPath = pageArg["--export-to=".Length..];
            ScheduleProbe(window, 8, $"EXPORT-PROBE scheduled path={outPath}",
                () => _ = window.ExportProbeForTestAsync(outPath));
            return;
        }

    }

    /// <summary>
    /// 统一的自检调度：存字段（防 GC）→ 建单次 timer → 设间隔 → 挂 Tick → 启动。
    /// 全部自检都只是「延迟 N 秒跑一个方法」，没必要各自抄一遍这套样板。
    /// </summary>
    /// <summary>
    /// <c>--image-drop-probe=图片路径</c> 用的源图。没给（或给的路径不存在）就用自带的
    /// Assets/BrandMark.png —— 拖图自检不该依赖用户机器上有哪张图。
    /// </summary>
    private static string DropProbeImagePath(string[] cli)
    {
        const string prefix = "--image-drop-probe=";
        if (cli.Length > 1 && cli[1].StartsWith(prefix, StringComparison.Ordinal))
        {
            var path = cli[1][prefix.Length..].Trim('"');
            if (File.Exists(path)) return path;
        }

        return System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "BrandMark.png");
    }

    private void ScheduleProbe(MainWindow window, int delaySeconds, string logTag, Action run)
    {
        InkProbe.Log(logTag);
        _probeTimer = window.DispatcherQueue.CreateTimer();
        _probeTimer.Interval = TimeSpan.FromSeconds(delaySeconds);
        _probeTimer.IsRepeating = false;
        _probeTimer.Tick += (_, _) =>
        {
            try { run(); }
            catch (Exception ex) { Log(ex); }
        };
        _probeTimer.Start();
    }

    // ==================== 0.9.76：async void 兜底 ====================

    /// <summary>
    /// 给 UI 线程的同步上下文套一层壳，把 async void 里跑出来的异常接住。
    ///
    /// 为什么非这么做不可：
    /// <c>async void</c> 抛出的异常不会走 <see cref="Application.UnhandledException"/>，
    /// 也不会走 <c>AppDomain.UnhandledException</c>（那个只认真正在死掉的线程），
    /// 更不会被 <c>TaskScheduler.UnobservedTaskException</c> 看见（根本没有 Task）。
    /// 它的实际路径是：续体里抛 → <c>AsyncVoidMethodBuilder.SetException</c> →
    /// 往捕获到的 SynchronizationContext 上 Post 一个「重抛」回调 → WinUI 的原生回调
    /// 里没人接 → <c>RoFailFastWithErrorContext</c> → <b>0xC000027B</b>，进程直接没，
    /// 日志一行不留。
    ///
    /// 0.9.74 / 0.9.75 两次「日志停在 PEN INPUT applied 就没有了」都是这个形态：
    /// 缩放停手 260ms 后 <c>_zoomSettleTimer.Tick</c>（本身就是 async 匿名处理器）
    /// 去重建纸面，中途抛了什么，托管层完全没有痕迹。
    ///
    /// 套上这层壳以后，异常会在 Post 的回调里被接住、写进 ink.log（<c>FATAL asyncvoid</c>
    /// + 完整栈），进程继续活着 —— 最坏是这一帧没画完，而不是用户丢掉正在写的笔记。
    /// 同时这也是一次「取证」：下次日志里就能直接看到是哪一行抛的。
    /// </summary>
    private static void GuardAsyncVoid()
    {
        if (SynchronizationContext.Current is not { } inner) return;
        if (inner is GuardedSyncContext) return;

        SynchronizationContext.SetSynchronizationContext(new GuardedSyncContext(inner));
    }

    /// <summary>
    /// 只包 <see cref="Post"/>：async void 的续体和「重抛」都从 Post 进来。
    /// <see cref="Send"/> 是同步的，异常该原样抛回调用方，这里不拦。
    /// </summary>
    private sealed class GuardedSyncContext(SynchronizationContext inner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => inner.Post(s => Run(d, s), state);

        public override void Send(SendOrPostCallback d, object? state) => inner.Send(d, state);

        /// <summary>OperationStarted/Completed 必须转给里层：AsyncVoidMethodBuilder 靠它们配对。</summary>
        public override void OperationStarted() => inner.OperationStarted();

        public override void OperationCompleted() => inner.OperationCompleted();

        /// <summary>
        /// 交回自己是安全的（Post 最终还是落到里层），且能让
        /// <c>TaskScheduler.FromCurrentSynchronizationContext()</c> 的内联判定继续成立。
        /// </summary>
        public override SynchronizationContext CreateCopy() => this;

        private static void Run(SendOrPostCallback d, object? state)
        {
            try
            {
                d(state);
            }
            catch (Exception ex)
            {
                // 前缀是 FATAL，和之前那两个兜底口一致，grep 一个词就能拉出全部
                InkProbe.Log("FATAL asyncvoid " + ex.GetType().Name + ": " + ex.Message);
                Log(ex);
            }
        }
    }

    private static void Log(Exception? ex)
    {
        if (ex is null) return;

        // 同时写进 ink.log：那个文件用户找得到、方便直接发过来。
        // 只写 %TEMP% 的崩溃日志等于没有——真出问题时没人会去翻临时目录。
        InkProbe.Log("EXCEPTION " + ex);

        try
        {
            var path = Path.Combine(Path.GetTempPath(), "focusnote-crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{ex}\n\n");
        }
        catch
        {
            // 日志失败不应影响主流程
        }
    }
}
