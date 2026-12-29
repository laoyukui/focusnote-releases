using System;

namespace FocusNote.Services.Ink;

/// <summary>
/// 行级 OCR 的保守自动提交闸门（实验规则，不是已校准概率）。
/// 只对短、清晰、平均/最小置信都高的独立书写块返回 Accept；其余保持手写或走手动确认。
/// 默认自动美化仍未接入/启用此闸门；先由真实标注校准验证精确率。
///
/// <para>纯数字/纯序号块（整块不含汉字）默认一律拒绝（no-han）；只有用户显式打开
/// <c>allowPureDigits</c>（设置「数字/序号也美化」，默认关）时才放行，并且走更严的
/// 置信门槛与白名单文法 <see cref="IsPureDigitOrdinal"/>，防止把公式里的孤立数字/字母误转。</para>
/// </summary>
public static class LineOcrAutoGate
{
    // 真实手写（用户“武功初三①班（笔记）”整页 24 块实测）：
    //   '①电能：' avg=.953 min=.819 —— 识别完全正确，却被旧门槛 .98/.90 拒掉；
    //   整页 24 块没有任何一块达到 .98/.90，等于自动美化对真实手写体完全不触发。
    // 放宽到 .92/.65：仍要求整块平均高置信 + 没有太离谱的单字，但正确行能过得了门。
    public const double MinAverageConfidence = 0.92;
    // 单个字可以因连笔/手写体波动到 .65 左右，低于它说明该字本身认不准（可能是公式/符号混入）。
    public const double MinCharConfidence = 0.65;
    // 纯数字/纯序号块没有汉字上下文兜底，认错一位整块就是错数，门槛比含汉字的块更高。
    public const double MinDigitAverageConfidence = 0.99;
    public const double MinDigitCharConfidence = 0.95;
    public const int MinStrokes = 2;
    public const double MinBlockHeight = 8.0;
    // 纯数字块最多 4 个数字字符（"2026"、"3.14"、"（12）"），避免把长串编号/算式当正文。
    public const int MaxDigitChars = 4;
    // 纯数字块的总字符数（数字 + 序号标点/圈码）："（12）"、"3.14"、"1234" 都是 4。
    public const int MaxPureTextChars = 4;

    public readonly record struct Decision(bool Accept, string Reason);

    public static Decision Decide(string? text, double averageConfidence, double minConfidence,
        int strokeCount, double blockWidth, double blockHeight, bool allowPureDigits = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(false, "empty");
        if (strokeCount < MinStrokes) return new(false, "too-few-strokes");
        if (blockHeight < MinBlockHeight || blockWidth < 4) return new(false, "tiny-block");
        if (averageConfidence < MinAverageConfidence) return new(false, "avg-below-gate");
        if (minConfidence < MinCharConfidence) return new(false, "min-below-gate");
        if (text.Length > 64) return new(false, "too-long");
        var solid = 0;
        var han = 0;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            if (ch is >= '一' and <= '鿿') { solid++; han++; continue; }
            if (char.IsAsciiLetterOrDigit(ch) || ch is >= '０' and <= '９') { solid++; continue; }
            // 带圈序号 ①-⑩ 与半/全角小数点只在用户显式开启纯序号模式后才算合法输出；
            // 关着时保持原有行为（unsupported-char），不扩大默认闸门的放行面。
            if (allowPureDigits && ch is >= '①' and <= '⑩') { solid++; continue; }
            if (allowPureDigits && ch is '.' or '．') continue;
            if ("、。，；：？！?（）()【】《》“”‘’…—～·=+-×÷/\\%<>^_°′″".Contains(ch)) continue;
            return new(false, "unsupported-char");
        }
        if (solid == 0) return new(false, "no-solid-char");
        // 自动闸门首版只接管含汉字的短块：避免把公式中的 "S="、"圆/" 等孤立符号/字母
        // 单独换成印刷体造成半公式混排。数字/字母与汉字同块（如「1、力学。」）仍允许。
        if (han == 0)
        {
            if (!allowPureDigits) return new(false, "no-han");
            if (!IsPureDigitOrdinal(text)) return new(false, "no-han-non-ordinal");
            if (averageConfidence < MinDigitAverageConfidence) return new(false, "digit-avg-below-gate");
            if (minConfidence < MinDigitCharConfidence) return new(false, "digit-min-below-gate");
            return new(true, "digit-ordinal-high-confidence");
        }
        return new(true, "high-confidence-short-block");
    }

    /// <summary>
    /// 纯数字/纯序号块的窄文法：只允许阿拉伯数字（半角/全角）、带圈数字 ①-⑩ 与序号标点
    /// <c>. ． 、 ) ） ( （</c>；必须含有数字，数字不超过 <see cref="MaxDigitChars"/> 个，
    /// 总字符不超过 <see cref="MaxPureTextChars"/> 个，且带左括号时必须有右括号收口。
    /// <para>还要求「带序号标点/圈码」或「多位数字」二者之一：单个裸数字（"5"）不自动转——
    /// 图上的标号、物理量系数、选项号是最容易被误换的高风险场景。</para>
    /// 含任何字母、运算符、单位、其它标点都判 false。
    /// </summary>
    public static bool IsPureDigitOrdinal(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var digits = 0;
        var chars = 0;
        var opened = 0;
        var closed = 0;
        var hasMarker = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            chars++;
            if (ch is >= '0' and <= '9') { digits++; continue; }
            if (ch is >= '０' and <= '９') { digits++; continue; }
            if (ch is >= '①' and <= '⑩') { digits++; hasMarker = true; continue; }
            if (ch is '.' or '．' or '、' or ')' or '）' or '(' or '（')
            {
                hasMarker = true;
                if (ch is '(' or '（') opened++;
                if (ch is ')' or '）') closed++;
                continue;
            }
            return false;
        }
        if (digits == 0 || digits > MaxDigitChars || chars > MaxPureTextChars) return false;
        if (opened > 0 && closed == 0) return false;   // 左括号没收口，多半认漏了右半边
        if (!hasMarker && digits < 2) return false;     // 单个裸数字不自动转
        return true;
    }
}
