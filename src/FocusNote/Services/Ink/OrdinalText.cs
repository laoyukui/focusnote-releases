using System;

namespace FocusNote.Services.Ink;

/// <summary>
/// 序号前缀（1. / 1、 / （1） / ① / 一、 / （一））的文本判据。
/// 纯字符串逻辑、无 WinRT 依赖，独立成文件以便单元测试直接链接。
///
/// <para>命中后调用方（InkBeautify.TryEmit）把实字门槛降到 1：单独一个「1.」或「一、」
/// 也能进入美化，而不是被 minHan=2 当成太短的噪声。</para>
/// </summary>
public static class OrdinalText
{
    /// <summary>
    /// 文本是否以序号前缀开头：①-⑳；括号包起来的数字/中文数字（(1) （一) (一)）；
    /// 或 数字/中文数字 + ) . 、 ） ． （1. / 1、 / 1) / 一、 / 一.）。
    /// <para><paramref name="allowCnNumeral"/> 为 true 时才识别中文数字序号（一、二、…、
    /// 十一、二十三、）；自动路径传 false 保持原行为，只有用户主动套索才传 true。</para>
    /// </summary>
    public static bool HasOrdinalPrefix(string? text, bool allowCnNumeral = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        char c = text[0];
        if (c >= '①' && c <= '⒇')
        {
            return true;
        }
        if (c == '(' || c == '（')
        {
            int j = 1;
            for (; j < text.Length && IsOrdinalNumeral(text[j], allowCnNumeral); j++)
            {
            }
            if (j > 1 && j < text.Length)
            {
                return text[j] == ')' || text[j] == '）';
            }
            return false;
        }
        int i = 0;
        for (; i < text.Length && IsOrdinalNumeral(text[i], allowCnNumeral); i++)
        {
        }
        if (i == 0 || i >= text.Length)
        {
            return false;
        }
        c = text[i];
        return c == ')' || c == '.' || c == '、' || c == '）' || c == '．';
    }

    private static bool IsOrdinalNumeral(char ch, bool allowCnNumeral)
    {
        if (IsFullOrHalfDigit(ch))
        {
            return true;
        }
        return allowCnNumeral && IsCnNumeral(ch);
    }

    /// <summary>中文序号常用的数字字：一~十、百、千、零、〇、两（「十一、」「二十三、」都覆盖）。</summary>
    public static bool IsCnNumeral(char ch)
    {
        return "一二三四五六七八九十百千零〇两".Contains(ch);
    }

    public static bool IsFullOrHalfDigit(char ch)
    {
        return ch is >= '0' and <= '9' or >= '０' and <= '９';
    }
}
