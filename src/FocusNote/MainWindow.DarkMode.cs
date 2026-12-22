using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using FocusNote.Services;
using Windows.UI;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;

namespace FocusNote;

/// <summary>
/// 深色主题下的「内容着色」（0.9.54）。
///
/// <para>
/// 界面变深由 XAML 的 ThemeResource 负责；这里管的是它管不了的两样东西：
/// ① 纸底位图（代码画的像素）；② 墨迹（InkPresenter 光栅化缓存，改 DrawingAttributes
/// 不改显示，只能重建笔迹）。美化出来的文字是普通 TextBlock，跟着 ThemeResource 走不了，
/// 但重新渲染一遍就能换色，也在 <see cref="RefreshTextColors"/> 里。
/// </para>
///
/// <para>
/// 颜色语义见 <see cref="InkTheme"/>：存储里存的是黑是白都行，因为
/// <see cref="RecolorContainer"/> 在「加载后 / 切主题时」都会把墨色笔迹归一化成当前主题该显的颜色。
/// 导出 PDF 另走 <see cref="InkTheme.Canonical"/>，保证白纸黑字。
/// </para>
///
/// <para>⚠️ 这条路径碰的是最脆弱的合成层：整页重建笔迹只在「切主题」这种低频动作里做，</para>
/// 且每页单独 try/catch，一页失败不能拖垮整次切换；加载时的归一化沿用已有的 suppressUndo 保护。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 当前工具落笔该用的颜色：浅色纸上就是原来的墨色，深色纸上默认墨色换成暖白。
    /// 彩色笔（红/蓝/琥珀荧光）不受影响 —— InkTheme.Display 会让它们原样返回。
    /// </summary>
    // 1.4.0：画布 / 纸张永远按浅色显示，落笔颜色不再跟深色主题翻成暖白。
    private Color PenColorForTheme => InkTheme.Display(_color, false);

    /// <summary>
    /// 把容器里的墨色笔迹按当前主题归一化（墨黑↔暖白）。只重建"确实需要换色"的笔，
    /// 彩色/荧光/胶带一律原样。重建会换 Id，所以顺手把两份 Id 集合映射过去，
    /// 否则「美化过的行」会被当成新笔迹重新识别（0.9.18 明令禁止的回归）。
    /// </summary>
    private int RecolorContainer(InkContainer box, PageView page, bool dark)
    {
        var strokes = box.GetStrokes();
        var olds = new List<InkStroke>();
        var fresh = new List<InkStroke>();
        var idMap = new Dictionary<uint, uint>();

        foreach (var s in strokes)
        {
            var color = s.DrawingAttributes.Color;
            if (!InkTheme.NeedsRecolor(color, dark)) continue;

            var attr = CopyAttributes(s);
            attr.Color = InkTheme.Display(color, dark);

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attr);
            var one = builder.CreateStrokeFromInkPoints(
                s.GetInkPoints(), Matrix3x2.Identity);

            olds.Add(s);
            fresh.Add(one);
            idMap[s.Id] = one.Id;
        }

        if (olds.Count == 0) return 0;

        // 换色用的删+加会触发 StrokesErased/Collected，整条链路（撤销/认形状/美化/
        // 补页）都必须在开关里挡掉，否则切个主题就把用户的手写认成形状了。
        var was = _suppressInkEvents;
        _suppressInkEvents = true;
        try
        {
            RemoveStrokes(box, olds);
            box.AddStrokes(fresh);
        }
        finally { _suppressInkEvents = was; }

        RemapIdSet(page.BeautifySettled, idMap);
        RemapIdSet(page.RestoredIds, idMap);
        return fresh.Count;
    }

    /// <summary>切主题后重刷所有已加载墨迹。逐页 try/catch，单页失败不影响其余内容。</summary>
    private void RecolorLoadedInk(bool dark)
    {
        var total = 0;
        var failed = 0;
        foreach (var session in _sessions)
        {
            foreach (var page in session.Pages)
            {
                foreach (var layer in page.Layers)
                {
                    if (!layer.InkLoaded || layer.Container is not { } box) continue;
                    try
                    {
                        total += RecolorContainer(box, page, dark);
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        InkProbe.Log($"INK-THEME fail page={page.Index}: {ex.GetType().Name} {ex.Message}");
                    }
                }
            }
        }
        InkProbe.Log($"INK-THEME applied dark={dark} rebuilt={total} failed={failed}");
    }

    /// <summary>美化文字是 TextBlock，不随 InkPresenter 变；按当前主题重新渲染一遍即可换色。</summary>
    private void RefreshTextColors()
    {
        var pages = 0;
        foreach (var session in _sessions)
            foreach (var page in session.Pages)
                if (page.Texts.Count > 0) { RenderTexts(page); pages++; }
        InkProbe.Log($"INK-THEME texts pages={pages}");
    }

    /// <summary>
    /// 切主题后重画纸底。只刷"已经贴了底图"或空白页 —— 远处懒加载的页等它真正出图时
    /// 自然会用新主题（PaperKey 已带主题维度）。PDF 页的底是 PDF 位图，跳过。
    /// </summary>
    private async Task RefreshPaperForThemeAsync()
    {
        var pages = 0;
        // 1.4.0：纸张不再跟深色主题重画；这里固定按浅色主题处理。
        const bool dark = false;

        // 纸底色板先单独刷一遍：不重画任何位图，成本为零。
        // PDF 页的底板不走 ApplyPagePaperAsync（它的底是 PDF 位图），
        // 但有留白的页那圈留白是“白纸 / 深色下深纸色”，切主题时必须跟着翻，
        // 漏了它就会出现「深色界面上 PDF 页外面镶一圈白框」。
        foreach (var session in _sessions)
            foreach (var page in session.Pages)
                SyncPaperBase(page);

        foreach (var session in _sessions)
        {
            if (session.Doc is not null) continue;
            foreach (var page in session.Pages)
            {
                if (page.Background.Source is null && page.Paper is not PaperKind.Blank) continue;

                // 已经是这个主题画的了就跳过：连着切主题时，少分配一张大位图就少一次合成层风险
                if (page.PaperDark == dark) continue;

                try
                {
                    await ApplyPagePaperAsync(page);
                    pages++;
                }
                catch (Exception ex)
                {
                    InkProbe.Log($"INK-THEME paper fail page={page.Index}: {ex.Message}");
                }
            }
        }
        InkProbe.Log($"INK-THEME paper pages={pages}");
    }

    // 主题内容刷新串行化：ApplyTheme 是同步的、调用方 fire-and-forget，
    // 连着切几次会同时排好几轮重画，几张 1320×1868 的位图一起压上合成层 → 0xC000027B。
    // 这里保证同时只有一轮在跑；期间又切了主题就记下来，收尾后再按最新主题跑一轮。
    private bool _contentThemeRefreshing;
    private bool _contentThemePending;

    /// <summary>
    /// ApplyTheme 的最后一步：内容跟着换色。先让合成层稳定，再重画纸、最后换墨迹 ——
    /// 避免在弹窗收起的同一帧动画布（0.9.53 的教训：合成层还没收尾就上重活会 fail-fast）。
    /// </summary>
    private async Task ApplyContentThemeAsync()
    {
        if (_contentThemeRefreshing) { _contentThemePending = true; return; }
        _contentThemeRefreshing = true;
        try
        {
            do
            {
                _contentThemePending = false;
                // 1.4.0：画布内容固定浅色；切换主题只刷新界面（标签栏 / 工具栏），
                // 但仍跑一遍归一化，把旧版本留下的暖白笔迹收回墨黑。
                const bool dark = false;
                try
                {
                    await LetCompositorSettleAsync();
                    await RefreshPaperForThemeAsync();
                    RecolorLoadedInk(dark);
                    RefreshTextColors();
                    InkProbe.Log($"INK-THEME done dark={dark}");
                }
                catch (Exception ex)
                {
                    // 主题切换绝不能把窗口搞崩：内容没换色最坏是看着不对，重开一次就好
                    InkProbe.Log($"INK-THEME aborted dark={dark}: {ex.GetType().Name} {ex.Message}");
                }
            }
            while (_contentThemePending);
        }
        finally { _contentThemeRefreshing = false; }
    }

    // ==================== 自检探针 ====================

    /// <summary>
    /// 命令行 <c>--dark-editor</c>：临时库建一本深色网格笔记 + 几笔黑墨，停在深色编辑页不退出，
    /// 供外部 PrintWindow 截图人工核对观感（不用 RenderTargetBitmap，避开合成层 fail-fast）。
    /// </summary>
    public async Task DarkEditorForTestAsync()
    {
        const string tag = "DARK-EDITOR";
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
        {
            InkProbe.Log($"{tag} refuse 必须设 FOCUSNOTE_LIBRARY");
            return;
        }

        try
        {
            ApplyTheme(ThemeMode.Dark, save: false);
            var entry = NoteLibrary.Current.CreateNote(null, "深色观感核对", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await WhenWindowReadyAsync();
            if (_active is not { Pages.Count: > 0 } session) return;

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            AddProbeStroke(page, 80, 160, 520, 160);
            AddProbeStroke(page, 80, 300, 460, 300);
            AddProbeStroke(page, 80, 440, 560, 440);
            SetScroll(page.Top);
            await Task.Delay(1500);
            // 别改窗口标题：外部 PrintWindow 截图靠 "焦点笔记" 找窗口
            InkProbe.Log($"{tag} ready theme={ThemeService.Current} dark={ThemeService.IsDark}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"{tag} fail {ex}");
        }
    }

    /// <summary>
    /// 命令行 <c>--dark-mode-probe</c>（必须设 FOCUSNOTE_LIBRARY 的临时库）：
    /// 在探针库建一本网格笔记 → 放默认黑笔 → 依次切浅/深/浅 → 每步核对：
    /// ① 纸底像素（浅=米黄、深=深灰）；② 容器里墨迹颜色（浅=墨黑、深=暖白）；
    /// ③ 来回切可逆（最后一步和第一步一致）；④ 导出 canonical 仍是墨黑。
    /// 顺带渲染一张深色 PNG 供人工核对格线 / 空白缝 / 白笔。
    /// </summary>
    public async Task DarkModeProbeForTestAsync()
    {
        const string tag = "DARK-PROBE";
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
        {
            InkProbe.Log($"{tag} refuse 必须设 FOCUSNOTE_LIBRARY");
            Title = $"{tag} refuse";
            return;
        }

        var savedTheme = ThemeService.Current;
        try
        {
            InkProbe.Log($"{tag} step1 open");
            var entry = NoteLibrary.Current.CreateNote(null, "深色模式自检", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await WhenWindowReadyAsync();
            InkProbe.Log($"{tag} step2 ready");
            if (_active is not { Pages.Count: > 0 } session)
            {
                InkProbe.Log($"{tag} open fail");
                Title = $"{tag} open fail";
                return;
            }

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            AddProbeStroke(page, 60, 120, 360, 120);
            AddProbeStroke(page, 60, 220, 460, 220);
            SetScroll(page.Top);
            await Task.Delay(250);

            // 读容器里第一笔的颜色（ing.log 里能直接看到黑↔白）
            Color InkColor() => page.Container?.GetStrokes().FirstOrDefault()?.DrawingAttributes.Color
                                ?? Windows.UI.Color.FromArgb(0, 0, 0, 0);

            ApplyTheme(ThemeMode.Light, save: false);
            await Task.Delay(500);
            var lightInk = InkColor();

            ApplyTheme(ThemeMode.Dark, save: false);
            await Task.Delay(900);
            var darkInk = InkColor();

            // 深色纸面渲染一张 PNG：RenderTargetBitmap 抓不到独立合成层的墨迹，
            // 这里主要核对纸底 / 格线色；墨色靠上面的 InkColor() 读容器验证。
            // 渲染 PNG 只在 --dark-mode-probe-shot 时做：RenderTargetBitmap 在快速切主题的
            // 同一进程里本身就可能触发合成层 fail-fast，不能让它污染「主题切换是否稳定」的判定。
            var wantShot = Environment.GetEnvironmentVariable("FOCUSNOTE_DARK_SHOT") == "1";
            byte paperB = 0, paperG = 0, paperR = 0;
            var png = "";
            if (wantShot)
            {
                InkProbe.Log($"{tag} step3 render");
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await bitmap.RenderAsync(Root);
                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                var mid = (pixels.Length / 4 / 2) * 4;
                paperB = pixels[mid];
                paperG = pixels[mid + 1];
                paperR = pixels[mid + 2];
                png = Path.Combine(Path.GetTempPath(), "focusnote-dark-mode.png");
                using var file = File.Create(png);
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                    Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                    file.AsRandomAccessStream());
                encoder.SetPixelData(
                    Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                    (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
            }

            ApplyTheme(ThemeMode.Light, save: false);
            await Task.Delay(1400);
            var backInk = InkColor();

            var lightHex = $"#{lightInk.R:X2}{lightInk.G:X2}{lightInk.B:X2}";
            var darkHex = $"#{darkInk.R:X2}{darkInk.G:X2}{darkInk.B:X2}";
            var backHex = $"#{backInk.R:X2}{backInk.G:X2}{backInk.B:X2}";
            var reversible = lightHex == backHex;

            // 导出：走一次 canonical 换算自检，确认暖白会落回墨黑
            var canonicalHex = "#" + string.Concat(
                InkTheme.Canonical(InkTheme.InkWhite).R.ToString("X2"),
                InkTheme.Canonical(InkTheme.InkWhite).G.ToString("X2"),
                InkTheme.Canonical(InkTheme.InkWhite).B.ToString("X2"));

            InkProbe.Log($"{tag} ink light={lightHex} dark={darkHex} back={backHex} "
                         + $"reversible={reversible} paperDark=BGR({paperB},{paperG},{paperR}) "
                         + $"exportCanonical={canonicalHex} png={png}");
            Title = $"{tag} light={lightHex} dark={darkHex} rev={reversible}";
        }
        catch (Exception ex)
        {
            InkProbe.Log($"{tag} fail {ex}");
            Title = $"{tag} fail {ex.Message}";
        }
        finally
        {
            ApplyTheme(savedTheme, save: false);
        }
    }
}
