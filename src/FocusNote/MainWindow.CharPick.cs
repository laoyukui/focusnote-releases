using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.UI.Input.Inking;

namespace FocusNote;

/// <summary>
/// 0.9.65：「指定字符」交互 —— 把一段笔迹交给用户自己判定是什么。
///
/// <para><b>为什么要有这个</b>：自动美化依赖 Windows 手写识别，它对孤立/连笔的单字经常
/// 拿不出可靠结果。之前的做法是「认不准就什么也不做」，用户看到的是「写了没反应」，
/// 既不知道为什么、也没有补救的办法，只能整段圈掉重写。而识别器其实几乎总能给出一串
/// 候选 —— 缺的只是「敢不敢替你定」。把这个决定权交回给你：弹一屏候选，点哪个是哪个。</para>
///
/// <para><b>两个入口共用一套面板</b>：
/// ① 圈住手写笔迹 → 替换成选中的字符（原来那块手写会被删掉）；
/// ② 圈住已经美化的文字 → 直接改字（错字补救，原笔迹备份保留，还能再还原手写）。</para>
///
/// <para>符号是同一个面板的另一半：α β θ Δ √ ≤ 这些本来就不该走「认字」，
/// 直接从面板上点比让识别器猜准得多。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>面板里的符号，按物理/数学笔记里出现的频率分组。</summary>
    private static readonly (string Label, string[] Items)[] CharPickerSymbols =
    [
        ("运算与关系", ["×", "÷", "±", "≈", "≠", "≤", "≥", "∝", "∞", "∠", "⊥", "∥"]),
        ("符号与箭头", ["°", "√", "∑", "∫", "△", "∴", "∵", "→", "←", "↑", "↓", "⇒"]),
        ("希腊字母", ["α", "β", "γ", "δ", "θ", "λ", "μ", "π", "ρ", "σ", "τ", "φ", "ω", "Δ", "Ω", "Σ"]),
    ];

    /// <summary>汉字字面高 ÷ 字号，和 <c>InkBeautify.CjkFill</c> 保持一致。</summary>
    private const double CharPickCjkFill = 0.86;

    // ==================== 入口一：圈中的手写笔迹 ====================

    /// <summary>圈住手写笔迹时，把这段笔迹认成用户指定的字符。</summary>
    private void ShowCharPicker(Button anchor)
    {
        if (_lassoOwner is not { } page || _lassoStrokes.Count == 0) return;
        var strokes = _lassoStrokes.ToList();

        ShowCharPickerCore(anchor, page, strokes, target: null);
    }

    /// <summary>圈住已美化文字时，改这个文字对象（错字补救）。</summary>
    private async void ShowCharFixer(Button anchor)
    {
        if (_lassoOwner is not { } page) return;

        // 一次只改一个对象：多选时改哪个都不明确，干脆只处理圈中的第一个带备份的。
        var target = _lassoTexts.FirstOrDefault(t => t.Strokes is { Length: > 0 });
        if (target is null) return;

        List<InkStroke> strokes;
        try
        {
            var temp = new Windows.UI.Input.Inking.InkStrokeContainer();
            await InkSerializer.LoadAsync(temp, target.Strokes!);
            strokes = temp.GetStrokes().ToList();
        }
        catch (Exception ex)
        {
            InkProbe.Log("CHARPICK load fail " + ex.Message);
            return;
        }

        if (strokes.Count == 0) return;
        ShowCharPickerCore(anchor, page, strokes, target);
    }

    // ==================== 面板 ====================

    private void ShowCharPickerCore(Button anchor, PageView page, List<InkStroke> strokes, TextObject? target)
    {
        IReadOnlyList<string> cands;
        try
        {
            cands = CharRecognizer.RecognizeChar(strokes);
        }
        catch (Exception ex)
        {
            InkProbe.Log("CHARPICK reco fail " + ex.Message);
            cands = [];
        }

        // 只留像样的候选：单字到短语，去掉空串和超长串（识别器偶尔吐整段垃圾）。
        var useful = cands
            .Where(c => !string.IsNullOrWhiteSpace(c) && c.Length <= 4)
            .Select(c => c.Trim())
            .Distinct()
            .Take(8)
            .ToArray();

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            ShouldConstrainToRootBounds = true,
        };

        void Pick(string text)
        {
            flyout.Hide();
            _ = ApplyCharChoiceAsync(page, strokes, text, target);
        }

        flyout.Content = BuildPickerContent(useful, target?.Text, Pick);
        L10n.Localize(flyout);
        flyout.ShowAt(anchor);

        InkProbe.Log($"CHARPICK open page={page.Index} strokes={strokes.Count} "
                     + $"cands=[{string.Join(",", useful)}] target='{target?.Text ?? "<none>"}'");
    }

    private UIElement BuildPickerContent(string[] cands, string? current, Action<string> pick)
    {
        var root = new StackPanel { Spacing = 12, MinWidth = 336, Padding = new Thickness(6, 4, 6, 6) };
        root.Children.Add(new TextBlock
        {
            Text = "指定字符",
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextPrimary")
        });

        if (current is { Length: > 0 })
            root.Children.Add(PickCaption($"现在是「{current}」，改成："));

        // ---- 识别候选 ----
        if (cands.Length > 0)
        {
            root.Children.Add(PickCaption("识别候选"));
            root.Children.Add(PickRow(cands, perRow: 8, cell: 40, pick));
        }
        else
        {
            root.Children.Add(PickCaption("这次没认出可靠的候选，可以先手写保留，或直接选下面的符号。"));
        }

        // ---- 符号 ----
        foreach (var (label, items) in CharPickerSymbols)
        {
            root.Children.Add(PickCaption(label));
            root.Children.Add(PickRow(items, perRow: 8, cell: 40, pick));
        }

        return root;
    }

    private static TextBlock PickCaption(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = ThemeService.Brush("TextSecondary"),
        TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>把字符按每行 <paramref name="perRow"/> 个摆成按钮网格。</summary>
    private static Panel PickRow(IReadOnlyList<string> items, int perRow, double cell, Action<string> pick)
    {
        var outer = new StackPanel { Spacing = 6 };

        for (var i = 0; i < items.Count; i += perRow)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

            for (var j = i; j < Math.Min(i + perRow, items.Count); j++)
            {
                var text = items[j];

                var button = new Button
                {
                    Width = cell,
                    Height = cell,
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                    CornerRadius = new CornerRadius(10),
                    Background = ThemeService.Brush("Surface"),
                    BorderBrush = ThemeService.Brush("DialogInputBorder"),
                    BorderThickness = new Thickness(1),
                    Foreground = ThemeService.Brush("TextPrimary"),
                    Content = new TextBlock
                    {
                        Text = text,
                        // 多字候选（「定义」这种）用小一号，单字给足视觉尺寸
                        FontSize = text.Length > 1 ? 14 : 20,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };

                ToolTipService.SetToolTip(button, text);
                button.Click += (_, _) => pick(text);
                row.Children.Add(button);
            }

            outer.Children.Add(row);
        }

        return outer;
    }

    // ==================== 落地 ====================

    /// <summary>
    /// 把选中的字符写进页面。
    ///
    /// <para><paramref name="target"/> 为 null：新建文字对象、删掉原来那段手写笔迹；
    /// 不为 null：只改这个对象的内容，原笔迹备份保留，随时还能「还原为手写」。</para>
    /// </summary>
    private async Task ApplyCharChoiceAsync(
        PageView page, List<InkStroke> strokes, string text, TextObject? target)
    {
        if (page.Container is not { } container) return;

        // 0.9.87：这一笔用户亲手认定成什么字，就记进个人字形库。
        // 只有「用户明确选了字」才进样本库；自动美化的识别结果永远不会回流。
        // 记在页面改动之前：万一后面哪一步炸了，样本还在。
        PersonalGlyphs.Remember(strokes, text);

        if (target is not null)
        {
            var before = target.Text;

            // 换成一个新对象而不是原地改 Text：撤销栈的语义是
            // 「TextAdded 撤掉、TextRemoved 加回」，原地改的话撤销时既改不回旧字，
            // 还会把这个对象重复加进页面。Clone 会带上原笔迹备份，还原手写不受影响。
            var replacement = target.Clone();
            replacement.Text = text;
            if (replacement.FontSize > 0) replacement.Width = EmWidth(text) * replacement.FontSize;

            page.Texts.Remove(target);
            page.Texts.Add(replacement);
            RenderTexts(page);

            if (!_suppressUndo)
            {
                Record(new UndoStep
                {
                    Page = page.Index,
                    TextAdded = [replacement],
                    TextRemoved = [target],
                });
            }

            MarkDirty(page.Index);
            ClearLasso();
            InkProbe.Log($"CHARPICK fix page={page.Index} '{before}' -> '{text}'");
            return;
        }

        BoundsOf(strokes, out var left, out var top, out var right, out var bottom);

        var boxW = Math.Max(1, right - left);
        var boxH = Math.Max(1, bottom - top);

        // 字号先按字面高推（汉字约占 0.86 em），再用原手写框的宽度收一下，
        // 免得印刷字比原来那截手写宽出一大块、压到旁边的内容上。
        var fontSize = Math.Clamp(boxH / CharPickCjkFill, 9, 160);
        var em = EmWidth(text);
        if (em > 0)
        {
            var fit = boxW / em;
            if (fit < fontSize) fontSize = Math.Max(9, fit);
        }

        var color = strokes[0].DrawingAttributes.Color;
        var argb = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

        var obj = new TextObject
        {
            Text = text,
            X = left,
            Y = top + (boxH - fontSize) / 2,
            Width = em * fontSize,
            Height = fontSize,
            FontSize = fontSize,
            Font = BeautifyFonts.Resolve(_beautifyFont),
            Argb = argb,
        };

        // 留一份原笔迹：用户选错了还能「还原为手写」退回原始字迹，
        // 这一条在存盘、撤销栈清空之后依然有效（ISF 存在文字对象里）。
        try
        {
            var temp = new Windows.UI.Input.Inking.InkStrokeContainer();
            var rebuilt = new List<InkStroke>(strokes.Count);
            foreach (var source in strokes)
                if (RebuildStroke(source) is { } one) rebuilt.Add(one);

            if (rebuilt.Count > 0)
            {
                temp.AddStrokes(rebuilt);
                obj.Strokes = await InkSerializer.SaveAsync(temp);
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log("CHARPICK backup fail " + ex.Message);
        }

        // 先删笔画再摆字，和美化同序：反过来会有一帧两份内容同时显示
        RemoveStrokes(container, strokes);
        page.Texts.Add(obj);
        RenderTexts(page);

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = page.Index,
                Removed = strokes,
                TextAdded = [obj],
            });
        }

        MarkDirty(page.Index);
        ClearLasso();

        InkProbe.Log($"CHARPICK set page={page.Index} text='{text}' fs={fontSize:F1} "
                     + $"strokes={strokes.Count} isf={obj.Strokes?.Length ?? 0}");
    }

    /// <summary>一段文字的等效全角宽度（中文 1 em，半角 0.5 em）。</summary>
    private static double EmWidth(string text)
    {
        var em = 0.0;
        foreach (var ch in text) em += ch < 0x2E80 ? 0.5 : 1.0;
        return em;
    }

    private static void BoundsOf(
        IReadOnlyList<InkStroke> strokes,
        out double left, out double top, out double right, out double bottom)
    {
        left = double.MaxValue;
        top = double.MaxValue;
        right = double.MinValue;
        bottom = double.MinValue;

        foreach (var stroke in strokes)
        {
            foreach (var point in stroke.GetInkPoints())
            {
                var v = point.Position;
                if (v.X < left) left = v.X;
                if (v.Y < top) top = v.Y;
                if (v.X > right) right = v.X;
                if (v.Y > bottom) bottom = v.Y;
            }
        }

        if (left > right || top > bottom)
        {
            left = 0;
            top = 0;
            right = 1;
            bottom = 1;
        }
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 自检（--charpick-probe）：用真实页面上的笔迹跑一遍「指定字符」，
    /// 确认删笔画、生成文字对象、ISF 备份、渲染这几步都不炸。
    ///
    /// <para>会改这一页，务必配 FOCUSNOTE_LIBRARY 临时库跑。</para>
    /// </summary>
    public void CharPickProbeForTest()
    {
        if (_active is not { } session || session.Pages.Count == 0)
        {
            InkProbe.Log("CHARPICK-PROBE no session");
            return;
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                var page = session.Pages[0];
                await EnsurePageInkAsync(session, page);
                await Task.Delay(300);

                if (page.Container is not { } container)
                {
                    InkProbe.Log("CHARPICK-PROBE no container");
                    return;
                }

                var all = container.GetStrokes();
                if (all.Count == 0)
                {
                    InkProbe.Log("CHARPICK-PROBE no strokes on page 1");
                    return;
                }

                // 取最靠左的几笔当「圈中的一块」：位置接近，字框不会离谱
                var picked = all
                    .OrderBy(s => s.GetInkPoints().Select(p => p.Position.X).DefaultIfEmpty(0).Average())
                    .Take(6)
                    .ToList();

                var cands = CharRecognizer.RecognizeChar(picked);
                InkProbe.Log($"CHARPICK-PROBE picked={picked.Count}/{all.Count} "
                             + $"cands=[{string.Join(",", cands.Take(8))}]");

                var textsBefore = page.Texts.Count;
                var inkBefore = all.Count;

                await ApplyCharChoiceAsync(page, picked, "测", target: null);

                var obj = page.Texts.LastOrDefault();
                InkProbe.Log($"CHARPICK-PROBE result texts={textsBefore}->{page.Texts.Count} "
                             + $"ink={inkBefore}->{container.GetStrokes().Count} "
                             + $"obj='{obj?.Text}' at=({obj?.X:F0},{obj?.Y:F0}) "
                             + $"fs={obj?.FontSize:F1} w={obj?.Width:F0} isf={obj?.Strokes?.Length ?? 0}");

                var ok = page.Texts.Count == textsBefore + 1
                         && container.GetStrokes().Count == inkBefore - picked.Count
                         && obj is { FontSize: >= 9 };

                InkProbe.Log($"CHARPICK-PROBE {(ok ? "PASS" : "FAIL")}");
            }
            catch (Exception ex)
            {
                InkProbe.Log("CHARPICK-PROBE fail " + ex);
            }
        });
    }
}
