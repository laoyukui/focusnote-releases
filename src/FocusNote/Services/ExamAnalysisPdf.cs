using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace FocusNote.Services;

/// <summary>
/// 把试卷分析报告排成一份 A4 的 PDF（给老师存档 / 打印 / 发家长）。
///
/// <para>为什么不复用 <c>AiAnswerHtml.Build</c> 那套网页：那份 HTML 靠 KaTeX 在 WebView2 里
/// 现算公式，导出 PDF 得先截图，糊且慢。这里直接按报告模型画，纯矢量、能选中文字。
/// 代价是公式要「降级成文字」——<see cref="Plain"/> 负责把 LaTeX 变成 ½、x²、√3 这类可读形式。</para>
///
/// <para>排版是自己写的光标流（<see cref="Writer"/>）：PDFsharp 1.50 没有流式排版，
/// 只能一行一行往上堆，堆到页底就 <c>Break()</c>。中文按「逐字量宽」换行——CJK 没有空格，
/// 按单词切会切不动。</para>
/// </summary>
internal static class ExamAnalysisPdf
{
    // A4，单位 pt
    private const double PageW = 595.28;
    private const double PageH = 841.89;
    private const double MarginX = 46;
    private const double TopY = 50;
    private const double BottomLimit = PageH - 56;
    private const double ContentW = PageW - MarginX * 2;
    private const double FieldLabelW = 52;          // 「解析」这类两字标签的宽度
    private const double FieldTextX = MarginX + 64; // 字段正文的左边（统一缩进，便于扫读）

    // 打印配色：不跟随主题，白纸黑字要够深
    private static readonly XColor Ink = XColor.FromArgb(0x24, 0x28, 0x25);
    private static readonly XColor Muted = XColor.FromArgb(0x74, 0x7C, 0x77);
    private static readonly XColor Faint = XColor.FromArgb(0x97, 0x9E, 0x99);
    private static readonly XColor Accent = XColor.FromArgb(0x5B, 0x4F, 0xE0);
    private static readonly XColor AccentSoft = XColor.FromArgb(0xCF, 0xCA, 0xF7);
    private static readonly XColor CardBg = XColor.FromArgb(0xF6, 0xF5, 0xFE);
    private static readonly XColor Rule = XColor.FromArgb(0xE2, 0xE4, 0xE1);
    private static readonly XColor Zebra = XColor.FromArgb(0xFA, 0xFA, 0xF9);
    private static readonly XColor HeadBg = XColor.FromArgb(0xF0, 0xEF, 0xF8);
    private static readonly XColor Green = XColor.FromArgb(0x1B, 0x7F, 0x4B);
    private static readonly XColor Red = XColor.FromArgb(0xC0, 0x39, 0x2B);
    private static readonly XColor Amber = XColor.FromArgb(0xA8, 0x6A, 0x0B);

    private static readonly XSolidBrush InkBrush = new(Ink);
    private static readonly XSolidBrush MutedBrush = new(Muted);
    private static readonly XSolidBrush FaintBrush = new(Faint);
    private static readonly XSolidBrush AccentBrush = new(Accent);
    private static readonly XSolidBrush RuleBrush = new(Rule);
    private static readonly XPen RulePen = new(Rule, 0.6);

    private static readonly Dictionary<(double Size, bool Bold), XFont> FontCache = [];
    private static string? _family;

    // ==================== 入口 ====================

    /// <summary>
    /// 生成 PDF，返回页数。失败会抛异常，由调用方弹「导出失败」。
    /// </summary>
    public static int Export(ExamAnalysisReport report, string path)
    {
        // PDFsharp 1.50 走 GDI，依赖 Windows 代码页，.NET Core 默认没注册
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var doc = new PdfSharp.Pdf.PdfDocument();
        doc.Info.Title = "试卷分析 · " + report.Title;
        doc.Info.Creator = "KG笔记";
        doc.Info.Subject = report.Subject;

        var w = new Writer(doc);

        DrawHeader(w, report);
        DrawScoreCard(w, report);
        DrawSummary(w, report);
        DrawWeakPoints(w, report);
        DrawTable(w, report);
        DrawDetails(w, report);
        DrawEnding(w, report);

        w.Dispose();

        Decorate(doc, report);
        doc.Save(path);
        return doc.PageCount;
    }

    // ==================== 各段排版 ====================

    private static void DrawHeader(Writer w, ExamAnalysisReport r)
    {
        var g = w.G;
        g.DrawRectangle(AccentBrush, 0, 0, PageW, 5);

        w.Text(Spaced("试卷分析报告"), F(9.5), AccentBrush, MarginX, TopY);
        w.Y = TopY + 21;

        var titleFont = F(21, bold: true);
        var title = Plain(string.IsNullOrWhiteSpace(r.Title) ? "未命名试卷" : r.Title);
        var lines = w.Wrap(title, titleFont, ContentW);
        foreach (var line in lines)
        {
            w.Text(line, titleFont, InkBrush, MarginX, w.Y);
            w.Y += 29;
        }

        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(r.Subject)) meta.Add(r.Subject.Trim());
        if (r.Pages > 0) meta.Add($"共 {r.Pages} 页");
        meta.Add($"{r.Questions.Count} 题");
        if (r.TotalScore > 0) meta.Add($"满分 {Fmt(r.TotalScore)}");
        meta.Add(report_time(r));

        w.Text(string.Join(" · ", meta), F(9.5), MutedBrush, MarginX, w.Y);
        w.Y += 17;
        w.G.DrawLine(RulePen, MarginX, w.Y, PageW - MarginX, w.Y);
        w.Y += 12;
    }

    private static string report_time(ExamAnalysisReport r) =>
        (r.UpdatedAt == default ? r.CreatedAt : r.UpdatedAt).ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture);

    /// <summary>得分卡：左边大号得分率，右边得分与错题，底下一条进度条。</summary>
    private static void DrawScoreCard(Writer w, ExamAnalysisReport r)
    {
        const double h = 96;
        w.Ensure(h + 22);

        var y = w.Y + 4;
        var g = w.G;
        g.DrawRoundedRectangle(new XSolidBrush(CardBg), MarginX, y, ContentW, h, 12, 12);
        g.DrawRoundedRectangle(AccentBrush, MarginX, y + 18, 3.4, h - 36, 1.7, 1.7);

        var hasScore = r.TotalScore > 0;
        var rate = hasScore ? Math.Clamp(r.ObtainedScore / r.TotalScore, 0, 1) : 0;

        // 第一列：得分率
        var pct = hasScore ? $"{(int)Math.Round(rate * 100)}%" : "—";
        w.Text(pct, F(31, bold: true), AccentBrush, MarginX + 24, y + 20);
        w.Text("得分率", F(8.5), MutedBrush, MarginX + 26, y + 62);

        // 第二列：得分
        var col2 = MarginX + 172;
        w.Text("得分", F(8.5), MutedBrush, col2, y + 26);
        w.Text(hasScore ? $"{Fmt(r.ObtainedScore)} / {Fmt(r.TotalScore)}" : "未给出满分",
               F(15, bold: true), InkBrush, col2, y + 38);

        // 第三列：错题 / 待核
        var col3 = MarginX + 330;
        // 未作答也计进「错题」：0 分题，老师看总分时要能对上
        var wrong = r.Questions.Count(q => q.Verdict is "wrong" or "blank");
        var unclear = r.Questions.Count(q => q.Verdict == "unclear");
        var partial = r.Questions.Count(q => q.Verdict == "partial");
        w.Text("错题 / 部分对 / 待核", F(8.5), MutedBrush, col3, y + 26);
        w.Text($"{wrong} / {partial} / {unclear}", F(15, bold: true),
               new XSolidBrush(wrong > 0 ? Red : Ink), col3, y + 38);

        // 进度条
        var barX = MarginX + 24;
        var barW = ContentW - 48;
        var barY = y + h - 22;
        g.DrawRoundedRectangle(new XSolidBrush(XColor.FromArgb(0xE6, 0xE4, 0xF6)), barX, barY, barW, 6, 3, 3);
        if (rate > 0.004)
            g.DrawRoundedRectangle(AccentBrush, barX, barY, Math.Max(6, barW * rate), 6, 3, 3);

        w.Y = y + h + 16;
    }

    private static void DrawSummary(Writer w, ExamAnalysisReport r)
    {
        var text = Plain(r.Summary);
        if (string.IsNullOrWhiteSpace(text)) return;

        Heading(w, "总评");
        w.Paragraph(text, F(10.5), InkBrush, MarginX, ContentW, 17.4);
        w.Y += 6;
    }

    private static void DrawWeakPoints(Writer w, ExamAnalysisReport r)
    {
        if (r.WeakPoints.Count == 0) return;

        Heading(w, "薄弱知识点");
        foreach (var item in r.WeakPoints.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            var lines = w.Wrap(Plain(item), F(10.5), ContentW - 16);
            var first = true;
            foreach (var line in lines)
            {
                if (w.Y + 17 > BottomLimit) w.Break();
                if (first)
                {
                    w.G.DrawRectangle(AccentBrush, MarginX + 3, w.Y + 6, 3, 3);
                    first = false;
                }
                w.Text(line, F(10.5), InkBrush, MarginX + 16, w.Y);
                w.Y += 17;
            }
            w.Y += 3;
        }
        w.Y += 6;
    }

    /// <summary>逐题明细表：一眼看清哪几题丢分。</summary>
    private static void DrawTable(Writer w, ExamAnalysisReport r)
    {
        if (r.Questions.Count == 0) return;

        Heading(w, "逐题明细");

        const double colNo = MarginX + 10;
        const double colVerdict = MarginX + 64;
        const double colScore = MarginX + 136;
        const double colKnow = MarginX + 210;
        var knowW = PageW - MarginX - colKnow - 6;

        var headDrawn = false;

        void DrawHead()
        {
            w.Ensure(26);
            var g = w.G;
            g.DrawRectangle(new XSolidBrush(HeadBg), MarginX, w.Y, ContentW, 24);
            var f = F(8.5, bold: true);
            w.Text("题号", f, MutedBrush, colNo, w.Y + 7);
            w.Text("判定", f, MutedBrush, colVerdict, w.Y + 7);
            w.Text("得分", f, MutedBrush, colScore, w.Y + 7);
            w.Text("知识点", f, MutedBrush, colKnow, w.Y + 7);
            w.Y += 24;
            headDrawn = true;
        }

        DrawHead();

        for (var i = 0; i < r.Questions.Count; i++)
        {
            var q = r.Questions[i];
            var know = string.Join("、", q.Knowledge.Where(s => !string.IsNullOrWhiteSpace(s)));
            var knowLines = string.IsNullOrWhiteSpace(know)
                ? new List<string>()
                : w.Wrap(know, F(9), knowW);
            if (knowLines.Count > 2)
            {
                knowLines = knowLines.Take(2).ToList();
                knowLines[1] = TrimToWidth(w, knowLines[1] + "…", F(9), knowW);
            }

            var rowH = Math.Max(23, knowLines.Count * 13 + 10);
            if (w.Y + rowH > BottomLimit)
            {
                w.Break();
                DrawHead();
            }

            if (i % 2 == 1)
                w.G.DrawRectangle(new XSolidBrush(Zebra), MarginX, w.Y, ContentW, rowH);

            var f9 = F(9.5);
            w.Text(string.IsNullOrWhiteSpace(q.No) ? "?" : q.No, F(9.5, bold: true), InkBrush, colNo, w.Y + 7);
            w.Text(q.VerdictText, F(9.5, bold: true), new XSolidBrush(VerdictColor(q.Verdict)),
                   colVerdict, w.Y + 7);
            w.Text(q.FullScore > 0 ? $"{Fmt(q.Score)}/{Fmt(q.FullScore)}" : "—", f9, MutedBrush,
                   colScore, w.Y + 7);

            var ky = w.Y + 6;
            foreach (var line in knowLines)
            {
                w.Text(line, F(9), MutedBrush, colKnow, ky);
                ky += 13;
            }

            w.G.DrawLine(RulePen, MarginX, w.Y + rowH, PageW - MarginX, w.Y + rowH);
            w.Y += rowH;
        }

        w.Y += 14;
    }

    /// <summary>逐题详解：题目 / 作答 / 答案 / 解析。一块一块写，允许跨页。</summary>
    private static void DrawDetails(Writer w, ExamAnalysisReport r)
    {
        if (r.Questions.Count == 0)
        {
            Heading(w, "说明");
            w.Paragraph("没能从图片里读出题目。可能是照片太糊或页面空白，重拍后再试。",
                        F(10.5), MutedBrush, MarginX, ContentW, 17.4);
            return;
        }

        Heading(w, "逐题详解");

        // 一道题尽量不跨页：先估算整块高度，放不下就整块挪到下一页。
        // 不这么做的话，题目头留在页底、知识点和解析跑到下一页（长报告第 5 题就是），
        // 读者得来回翻才能对上号。
        double BlockHeight(ExamQuestionAnalysis q)
        {
            double h = 23;   // 标题行 + 标题下的细线
            // 高度按降级后的文字算：Field 里会调 Plain，不在这里同步会把横线/公式
            // 估算得过长（不过只是多留白，不会截断）。
            double FieldH(string? s)
            {
                var plain = Plain(s);
                return plain.Length == 0
                    ? 0
                    : w.Wrap(plain, F(10), ContentW - (FieldTextX - MarginX) - 2).Count * 16 + 4;
            }

            h += FieldH(q.Stem) + FieldH(q.StudentAnswer) + FieldH(q.CorrectAnswer);
            if (q.Knowledge.Count > 0) h += FieldH(string.Join("、", q.Knowledge));
            h += FieldH(q.ErrorType);
            // 0.9.108：三段详解可能比题干还长，整块高度必须把它们算进去，
            // 否则整块不换行直接写，题头留在页底而详解跑到下一页。
            h += FieldH(q.Analysis) + FieldH(q.Solution) + FieldH(q.Comment) + FieldH(q.Explanation);
            if (r.Edits.TryGetValue(q.No, out var note)) h += FieldH(note);
            return h;
        }

        foreach (var q in r.Questions)
        {
            var est = BlockHeight(q);
            if (w.Y + est > BottomLimit && est < BottomLimit - TopY - 40)
                w.Break();
            else
                w.Ensure(Math.Min(74, est));

            var g = w.G;
            var headY = w.Y;
            var color = VerdictColor(q.Verdict);

            g.DrawRectangle(new XSolidBrush(color), MarginX, headY + 2, 3, 12);

            var head = $"第 {q.No} 题";
            if (q.Page > 0) head += $" · 第 {q.Page} 页";
            if (!string.IsNullOrWhiteSpace(q.Type)) head += $" · {q.Type}";
            if (q.Confidence < 0.6) head += " · 置信度低";

            w.Text(head, F(11.5, bold: true), InkBrush, MarginX + 10, headY - 1);

            var right = q.FullScore > 0
                ? $"{q.VerdictText}　{Fmt(q.Score)} / {Fmt(q.FullScore)} 分"
                : q.VerdictText;
            w.Text(right, F(10.5, bold: true), new XSolidBrush(color),
                   PageW - MarginX, headY - 1, rightAlign: true);

            w.Y = headY + 19;
            g.DrawLine(RulePen, MarginX + 10, w.Y - 3, PageW - MarginX, w.Y - 3);
            w.Y += 4;

            var any = false;
            any |= Field(w, "题目", q.Stem);
            any |= Field(w, "作答",
                         string.IsNullOrWhiteSpace(q.StudentAnswer) ? "（未作答）" : q.StudentAnswer,
                         q.Verdict is "wrong" or "blank" ? Red : (XColor?)null);
            any |= Field(w, "答案", q.CorrectAnswer, Green);
            if (q.Knowledge.Count > 0)
                any |= Field(w, "知识点", string.Join("、", q.Knowledge));
            any |= Field(w, "错因", q.ErrorType, Amber);
            any |= Field(w, "分析", q.Analysis);
            any |= Field(w, "解答", q.Solution);
            any |= Field(w, "点评", q.Comment, Accent);
            any |= Field(w, "解析", q.Explanation);   // 老报告兼容

            if (r.Edits.TryGetValue(q.No, out var edit) && !string.IsNullOrWhiteSpace(edit))
                any |= Field(w, "我的备注", edit, Accent);

            if (!any)
                w.Paragraph("（这一题没读到有效内容）", F(10), FaintBrush, FieldTextX, ContentW - 64, 16);

            // 题与题之间来一条极淡的分隔线：只靠留白，长报告的题块会黏成一片
            if (!ReferenceEquals(q, r.Questions[^1]))
            {
                w.Y += 8;
                if (w.Y + 14 < BottomLimit)
                {
                    w.G.DrawLine(new XPen(XColor.FromArgb(0xF0, 0xF0, 0xEE), 0.5),
                                 MarginX + 10, w.Y, PageW - MarginX, w.Y);
                    w.Y += 10;
                }
            }
        }
    }

    private static void DrawEnding(Writer w, ExamAnalysisReport r)
    {
        w.Ensure(44);
        w.Y += 14;
        w.G.DrawLine(RulePen, MarginX, w.Y, PageW - MarginX, w.Y);
        w.Y += 9;
        w.Text("AI 判分与知识点仅供参考，请老师复核。", F(8.5), FaintBrush, MarginX, w.Y);
        w.Text($"导出于 {DateTime.Now:yyyy-MM-dd HH:mm}", F(8.5), FaintBrush,
               PageW - MarginX, w.Y, rightAlign: true);
    }

    /// <summary>画页脚。所有页排完后再统一补，才能写「第 x / y 页」。</summary>
    private static void Decorate(PdfSharp.Pdf.PdfDocument doc, ExamAnalysisReport r)
    {
        var total = doc.PageCount;
        for (var i = 0; i < total; i++)
        {
            using var g = XGraphics.FromPdfPage(doc.Pages[i], XGraphicsPdfPageOptions.Append);

            var y = PageH - 32;
            g.DrawLine(RulePen, MarginX, y - 9, PageW - MarginX, y - 9);
            g.DrawString("KG笔记 · 试卷分析报告", F(8), FaintBrush, MarginX, y, XStringFormats.TopLeft);
            g.DrawString($"第 {i + 1} / {total} 页", F(8), FaintBrush,
                         PageW - MarginX, y, XStringFormats.TopRight);

            if (i > 0)
                g.DrawString($"{Plain(r.Title)}（续）", F(8), FaintBrush, MarginX, 30, XStringFormats.TopLeft);
        }
    }

    // ==================== 小工具 ====================

    private static void Heading(Writer w, string text)
    {
        w.Ensure(48);
        w.Y += 8;
        w.G.DrawRectangle(AccentBrush, MarginX, w.Y + 4, 3.2, 12);
        w.Text(text, F(12.5, bold: true), InkBrush, MarginX + 11, w.Y);
        w.Y += 23;
    }

    /// <summary>标签 + 正文。正文换行后仍与标签后的位置对齐（悬挂缩进），跨页会重画标签。</summary>
    private static bool Field(Writer w, string label, string value, XColor? color = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        // 0.9.108：题目/答案里的 LaTeX 必须在 PDF 里降级成可读文字。
        // 之前这里直接把 q.Stem / q.CorrectAnswer 原样写进去，题目要求填空的
        // $\underline{\quad}$、单位的 \text{Hz} 全都露成源码（用户截图圈出来的）。
        value = Plain(value);
        if (value.Length == 0) return false;

        var bodyFont = F(10);
        var lines = w.Wrap(value.Trim(), bodyFont, ContentW - (FieldTextX - MarginX) - 2);
        if (lines.Count == 0) return false;

        var brush = new XSolidBrush(color ?? Ink);
        var needLabel = true;

        // 整块放得进一整页就先换页再画：否则会出现「解析」两个字孤零零留在页底、
        // 正文全跑到下一页的情况（长报告自检的第 10 题就是）。
        var need = lines.Count * 16 + 4;
        if (w.Y + need > BottomLimit && need < BottomLimit - TopY - 24)
            w.Break();

        foreach (var line in lines)
        {
            if (w.Y + 16 > BottomLimit)
            {
                w.Break();
                needLabel = true;
            }
            if (needLabel)
            {
                w.Text(label, F(8.5), MutedBrush, MarginX + 10, w.Y + 2);
                needLabel = false;
            }
            w.Text(line, bodyFont, brush, FieldTextX, w.Y);
            w.Y += 16;
        }

        w.Y += 4;
        return true;
    }

    private static XColor VerdictColor(string verdict) => verdict switch
    {
        "right" => Green,
        "wrong" => Red,
        "partial" => Amber,
        _ => Faint
    };

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Spaced(string s) => string.Join(" ", s.ToCharArray());

    private static string TrimToWidth(Writer w, string s, XFont font, double maxW)
    {
        if (w.G.MeasureString(s, font).Width <= maxW) return s;
        var sb = new StringBuilder(s);
        while (sb.Length > 1 && w.G.MeasureString(sb + "…", font).Width > maxW)
            sb.Length -= 1;
        return sb + "…";
    }

    // ---------- 字体 ----------

    private static string Family => _family ??= PickFamily();

    private static string PickFamily()
    {
        // PDFsharp 1.50 只能嵌单体 .ttf。微软雅黑（msyh.ttc）、宋体（simsun.ttc）是
        // 字体集合，一解析就抛 "Error while parsing an OpenType font"；
        // 异常被 catch 掉后一路退到 Segoe UI —— 拉丁字母正常、中文全是方框。
        // 等线 / 黑体 / 楷体 / 仿宋都是单体 ttf，能真正嵌进 PDF。
        foreach (var name in new[] { "DengXian", "等线", "SimHei", "黑体", "KaiTi", "楷体", "FangSong", "仿宋" })
            if (CanEmbed(name)) return name;

        return "Arial";
    }

    /// <summary>
    /// 真拿这个字体画一个中文字再存一次盘 —— 只有这一步才会暴露「字体集合解析失败」。
    /// 光读 <c>XFont.Height</c> 什么也验不出来（那是懒加载的）。
    /// </summary>
    private static bool CanEmbed(string name)
    {
        try
        {
            using var doc = new PdfSharp.Pdf.PdfDocument();
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(120);
            page.Height = XUnit.FromPoint(60);

            using (var g = XGraphics.FromPdfPage(page))
            {
                var font = new XFont(name, 12, XFontStyle.Regular,
                                     new XPdfFontOptions(PdfFontEncoding.Unicode));
                g.DrawString("中", font, XBrushes.Black, 6, 20);
            }

            using var ms = new MemoryStream();
            doc.Save(ms, false);
            return ms.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static XFont F(double size, bool bold = false)
    {
        var key = (size, bold);
        if (FontCache.TryGetValue(key, out var font)) return font;

        font = new XFont(Family, size, bold ? XFontStyle.Bold : XFontStyle.Regular,
                         new XPdfFontOptions(PdfFontEncoding.Unicode));
        FontCache[key] = font;
        return font;
    }

    // ---------- 文本降级：Markdown / LaTeX → 可读纯文本 ----------

    private static readonly Dictionary<string, string> TexMap = new()
    {
        ["times"] = "×", ["cdot"] = "·", ["div"] = "÷", ["pm"] = "±", ["mp"] = "∓",
        ["le"] = "≤", ["leq"] = "≤", ["ge"] = "≥", ["geq"] = "≥", ["ne"] = "≠", ["neq"] = "≠",
        ["approx"] = "≈", ["equiv"] = "≡", ["infty"] = "∞", ["propto"] = "∝",
        ["rightarrow"] = "→", ["to"] = "→", ["Rightarrow"] = "⇒", ["leftarrow"] = "←",
        ["leftrightarrow"] = "↔", ["therefore"] = "∴", ["because"] = "∵",
        ["sum"] = "∑", ["int"] = "∫", ["prod"] = "∏", ["ang"] = "∠", ["angle"] = "∠",
        ["parallel"] = "∥", ["perp"] = "⊥", ["degree"] = "°", ["circ"] = "°",
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["Delta"] = "Δ",
        ["epsilon"] = "ε", ["zeta"] = "ζ", ["eta"] = "η", ["theta"] = "θ", ["Theta"] = "Θ",
        ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν", ["xi"] = "ξ", ["pi"] = "π",
        ["rho"] = "ρ", ["sigma"] = "σ", ["Sigma"] = "Σ", ["tau"] = "τ", ["phi"] = "φ",
        ["varphi"] = "φ", ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω", ["Omega"] = "Ω",
        ["sin"] = "sin", ["cos"] = "cos", ["tan"] = "tan", ["cot"] = "cot",
        ["log"] = "log", ["ln"] = "ln", ["lg"] = "lg", ["exp"] = "exp",
        ["max"] = "max", ["min"] = "min", ["lim"] = "lim"
    };

    /// <summary>
    /// 报告里的文字是 Markdown + LaTeX（AI 的输出），PDF 里没有 KaTeX，只能降级：
    /// 标题井号、粗体星号全去掉，<c>$F=\rho gV$</c> 变成 <c>F=ρgV</c>，<c>x^{2}</c> 变成 <c>x²</c>。
    /// </summary>
    internal static string Plain(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";

        var t = s.Replace("\r\n", "\n").Replace('\r', '\n');

        // 代码围栏与行内代码：留内容不留标记
        t = Regex.Replace(t, "```[a-zA-Z]*\\n?", "");
        t = t.Replace("`", "");

        // Markdown 块级标记
        t = Regex.Replace(t, @"(?m)^\s{0,3}#{1,6}\s*", "");
        t = Regex.Replace(t, @"(?m)^\s{0,3}>\s?", "");
        t = Regex.Replace(t, @"(?m)^\s*[-*+]\s+", "· ");
        t = Regex.Replace(t, @"(?m)^\s*([-*_])\1{2,}\s*$", "");   // 分隔线
        t = Regex.Replace(t, @"!\[[^\]]*\]\([^)]*\)", "");
        t = Regex.Replace(t, @"\[([^\]]*)\]\([^)]*\)", "$1");     // 链接留文字
        t = t.Replace("**", "").Replace("__", "").Replace("~~", "");
        t = Regex.Replace(t, @"(?m)^\s*\|(.+)\|\s*$", m =>            // 简易表格行
            string.Join("　", m.Groups[1].Value.Split('|').Select(x => x.Trim())
                                    .Where(x => x.Length > 0 && !x.All(c => c is '-' or ':'))));

        // 数学块 / 行内公式
        t = Regex.Replace(t, @"\$\$(.+?)\$\$", m => Tex(m.Groups[1].Value), RegexOptions.Singleline);
        t = Regex.Replace(t, @"\\\[(.+?)\\\]", m => Tex(m.Groups[1].Value), RegexOptions.Singleline);
        t = Regex.Replace(t, @"\\\((.+?)\\\)", m => Tex(m.Groups[1].Value), RegexOptions.Singleline);
        t = Regex.Replace(t, @"\$(.+?)\$", m => Tex(m.Groups[1].Value), RegexOptions.Singleline);

        // 公式外的残留命令也别露出来
        t = Tex(t);

        t = Regex.Replace(t, @"[ \t]{2,}", " ");
        t = Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Trim();
    }

    private static string Tex(string t)
    {
        // 结构命令先处理：嵌套花括号的简单情形够用（AI 写的公式不会太刁）
        for (var i = 0; i < 3; i++)
        {
            var before = t;
            t = Regex.Replace(t, @"\\[dt]?frac\s*\{([^{}]*)\}\s*\{([^{}]*)\}", "$1/$2");
            t = Regex.Replace(t, @"\\sqrt\s*\[([^\]]*)\]\s*\{([^{}]*)\}", "($2)^(1/$1)");
            t = Regex.Replace(t, @"\\sqrt\s*\{([^{}]*)\}", "√($1)");
            // 填空题的横线：\underline{\quad} / \underline{\hspace{2em}} 里其实没有字，
            // 直接抹掉会变成「女高音和男低音主要是具有不同的。」——用一串下划线表示空。
            t = Regex.Replace(t, @"\\underline\s*\{([^{}]*)\}", m =>
            {
                var inner = Regex.Replace(m.Groups[1].Value,
                    @"\\quad|\\qquad|\\hspace\s*\{[^{}]*\}|\\,|~", " ").Trim();
                return inner.Length == 0 ? "______" : inner;
            });
            t = Regex.Replace(t, @"\\(?:text|mathrm|mathbf|mathit|mathbb|operatorname|textsf)\s*\{([^{}]*)\}", "$1");
            if (before == t) break;
        }

        t = Regex.Replace(t, @"\\(?:left|right|displaystyle|limits)\b", "");
        t = Regex.Replace(t, @"\\[,;:! ]|\\quad|\\qquad", " ");

        // 上下标：数字和正负号有真字符，其余用 ^ / _ 兜住
        t = Regex.Replace(t, @"\^\s*\{([^{}]*)\}", m => Sup(m.Groups[1].Value));
        t = Regex.Replace(t, @"_\s*\{([^{}]*)\}", m => Sub(m.Groups[1].Value));
        t = Regex.Replace(t, @"\^(\w)", m => Sup(m.Groups[1].Value));
        t = Regex.Replace(t, @"_(\w)", m => Sub(m.Groups[1].Value));

        // 剩余 \命令 → 符号表；表里没有的直接丢掉
        t = Regex.Replace(t, @"\\[a-zA-Z]+", m =>
            TexMap.TryGetValue(m.Value[1..], out var sym) ? sym : "");

        return t.Replace("\\", "").Replace("{", "").Replace("}", "").Replace("&", "");
    }

    private const string SupChars = "⁰¹²³⁴⁵⁶⁷⁸⁹";
    private const string SubChars = "₀₁₂₃₄₅₆₇₈₉";

    private static string Sup(string s)
    {
        if (s.Length is 0 or > 6) return "^" + s;
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (char.IsDigit(c)) sb.Append(SupChars[c - '0']);
            else if (c is '+' or '−') sb.Append(c == '+' ? '⁺' : '⁻');
            else if (c == 'n') sb.Append('ⁿ');
            else return "^" + s;
        }
        return sb.ToString();
    }

    private static string Sub(string s)
    {
        if (s.Length is 0 or > 6) return "_" + s;
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (char.IsDigit(c)) sb.Append(SubChars[c - '0']);
            else return "_" + s;
        }
        return sb.ToString();
    }

    // ==================== 排版游标 ====================

    /// <summary>
    /// 一个只会往下走的笔：Y 到页底就 <see cref="Break"/> 换页。
    /// 所有绘制方法都先 <see cref="Ensure"/> 再画，避免标题或表格行被页脚切断。
    /// </summary>
    private sealed class Writer(PdfSharp.Pdf.PdfDocument doc) : IDisposable
    {
        private XGraphics _g = null!;
        private bool _open;

        public double Y { get; set; } = TopY;

        public XGraphics G
        {
            get
            {
                if (!_open) NewPage(first: doc.PageCount == 0);
                return _g;
            }
        }

        private void NewPage(bool first = false)
        {
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(PageW);
            page.Height = XUnit.FromPoint(PageH);
            _g = XGraphics.FromPdfPage(page);
            _open = true;
            if (!first) Y = TopY + 16;
        }

        public void Ensure(double h)
        {
            if (Y + h > BottomLimit) Break();
        }

        public void Break()
        {
            Dispose();
            Y = TopY + 16;
            NewPage();
        }

        public void Text(string s, XFont font, XBrush brush, double x, double y, bool rightAlign = false)
        {
            G.DrawString(s, font, brush, x, y, rightAlign ? XStringFormats.TopRight : XStringFormats.TopLeft);
        }

        /// <summary>
        /// 按宽度折行。中文逐字量宽（没有空格可断），英文往回找最近的空格，
        /// 免得把 "velocity" 劈成 "veloc / ity"。
        /// </summary>
        public List<string> Wrap(string text, XFont font, double maxW)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text)) return lines;

            foreach (var para in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (para.Length == 0) { lines.Add(""); continue; }

                var cur = new StringBuilder();
                double width = 0;

                foreach (var ch in para)
                {
                    var cw = G.MeasureString(ch.ToString(), font).Width;

                    if (width + cw > maxW && cur.Length > 0)
                    {
                        var line = cur.ToString();
                        var cut = line.LastIndexOf(' ');

                        // 只在「断点落在后半段」时按空格切，否则整行原样断开（中文场景）
                        if (IsLatin(ch) && cut > line.Length / 2)
                        {
                            lines.Add(line[..cut]);
                            var rest = line[(cut + 1)..].TrimStart();
                            cur.Clear();
                            cur.Append(rest);
                            width = G.MeasureString(rest, font).Width;
                        }
                        else
                        {
                            lines.Add(line);
                            cur.Clear();
                            width = 0;
                        }
                    }

                    cur.Append(ch);
                    width += cw;
                }

                lines.Add(cur.ToString());
            }

            return lines;
        }

        public void Paragraph(string text, XFont font, XBrush brush, double x, double maxW, double lineH)
        {
            foreach (var line in Wrap(text, font, maxW))
            {
                if (string.IsNullOrEmpty(line)) { Y += lineH * 0.5; continue; }
                Ensure(lineH);
                Text(line, font, brush, x, Y);
                Y += lineH;
            }
        }

        private static bool IsLatin(char c) =>
            c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

        public void Dispose()
        {
            if (!_open) return;
            _g.Dispose();
            _open = false;
        }
    }
}
