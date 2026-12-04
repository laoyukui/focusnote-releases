using System.Text;

namespace FocusNote.Services;

/// <summary>
/// 「导出选中页」的页码范围解析（0.9.89）。
///
/// <para>
/// 用户输入的是**看得见的页码**（1 起），这里统一转成内部索引（0 起）：
/// <c>1, 3, 5-8, 12-</c> → {0,2,4,5,6,7,11..}。
/// 支持全角数字/逗号/破折号——中文输入法下很容易打出「１，３－５」，
/// 直接判错会让用户以为功能坏了。
/// </para>
///
/// <para>
/// 解析结果永远**去重 + 升序**：导出顺序必须跟原书一致，
/// 用户写成「7,2,5」也不会把 PDF 导成倒序。
/// 超出范围的段只忽略、不报错（末尾多写一个页码是常事），
/// 但会在 message 里说清楚忽略了几段。
/// </para>
/// </summary>
public static class PageRange
{
    /// <summary>
    /// 解析页码。成功返回 true，<paramref name="pages"/> 是 0 起索引；
    /// 失败返回 false，<paramref name="message"/> 是给用户看的原因。
    /// 成功时 message 也可能非空——那是"已忽略越界页码"这类提示。
    /// </summary>
    public static bool TryParse(string? text, int pageCount, out List<int> pages, out string message)
    {
        pages = [];
        message = "";

        if (pageCount <= 0)
        {
            message = "这份文件没有可导出的页。";
            return false;
        }

        var raw = Normalize(text);
        if (raw.Length == 0)
        {
            message = "请输入页码，或点「全选」。";
            return false;
        }

        if (raw is "全部" or "全选" or "所有" or "all" or "*")
        {
            pages = Enumerable.Range(0, pageCount).ToList();
            return true;
        }

        var picked = new SortedSet<int>();
        var ignored = 0;

        foreach (var token in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Contains('-'))
            {
                var dash = token.IndexOf('-');
                var left = token[..dash];
                var right = token[(dash + 1)..];

                // 「8-」表示到最后一页，「-5」表示从第一页开始
                var from = 1;
                var to = pageCount;

                if (left.Length > 0 && !int.TryParse(left, out from))
                {
                    message = $"看不懂「{token}」，请用 1, 3-7 这样的写法。";
                    return false;
                }

                if (right.Length > 0 && !int.TryParse(right, out to))
                {
                    message = $"看不懂「{token}」，请用 1, 3-7 这样的写法。";
                    return false;
                }

                if (from > to) (from, to) = (to, from);

                if (to < 1 || from > pageCount)
                {
                    ignored++;
                    continue;
                }

                for (var n = Math.Max(1, from); n <= Math.Min(pageCount, to); n++)
                    picked.Add(n - 1);

                continue;
            }

            if (!int.TryParse(token, out var single))
            {
                message = $"看不懂「{token}」，请用 1, 3-7 这样的写法。";
                return false;
            }

            if (single < 1 || single > pageCount)
            {
                ignored++;
                continue;
            }

            picked.Add(single - 1);
        }

        if (picked.Count == 0)
        {
            message = $"页码都超出了范围（共 {pageCount} 页）。";
            return false;
        }

        pages = picked.ToList();

        if (ignored > 0)
            message = $"有 {ignored} 段页码超出范围（共 {pageCount} 页），已忽略。";

        return true;
    }

    /// <summary>
    /// 把选中页压缩回用户可读的写法：{0,3,4,5} → "1, 4-6"。
    /// 输入框和缩略图勾选要互相同步，不压缩的话「全选」会写出几百个数字。
    /// </summary>
    public static string Format(IEnumerable<int> pages)
    {
        var sorted = pages.Distinct().OrderBy(x => x).ToList();
        if (sorted.Count == 0) return "";

        var sb = new StringBuilder();
        var start = sorted[0];
        var prev = start;

        void Flush()
        {
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(start == prev ? $"{start + 1}" : $"{start + 1}-{prev + 1}");
        }

        for (var i = 1; i < sorted.Count; i++)
        {
            var n = sorted[i];
            if (n == prev + 1)
            {
                prev = n;
                continue;
            }

            Flush();
            start = prev = n;
        }

        Flush();
        return sb.ToString();
    }

    /// <summary>全角数字/标点归一，避免中文输入法下「１，３－５」被判成看不懂。</summary>
    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Trim())
        {
            sb.Append(ch switch
            {
                >= '０' and <= '９' => (char)(ch - '０' + '0'),
                '，' or '、' or '；' => ',',
                '－' or '—' or '–' or '~' or '～' => '-',
                '　' => ' ',
                _ => ch
            });
        }

        return sb.ToString().Trim();
    }
}
