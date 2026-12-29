using System.Globalization;

namespace FocusNote.Views;

/// <summary>
/// 卡片副标题上那几个字的统一写法（笔记卡 NoteCard 和文件夹卡 FolderCard 共用）。
///
/// <para>
/// 日期按「越近越具体」来写：1 小时内给「12 分钟前」，今天给「今天 14:32」，
/// 昨天给「昨天」，今年内给「09/10」，跨年才给完整年月日。
/// 一律写死 yyyy/MM/dd 的话，翻十张卡全是 2026/11/02，看不出来哪些是刚改过的。
/// </para>
/// </summary>
internal static class CardText
{
    /// <summary>笔记卡的副标题：<c>PDF · 32 页 · 09/10</c>（非 PDF 不带类型前缀）。</summary>
    public static string Meta(Services.NoteEntry entry)
    {
        var en = Services.L10n.IsEnglish;
        var pages = en ? $"{entry.PageCount} pages" : $"{entry.PageCount} 页";
        var date = FriendlyDate(entry.UpdatedAt);
        var meta = entry.IsPdf ? $"PDF · {pages} · {date}" : $"{pages} · {date}";
        if (entry.Tags.Count == 0) return meta;

        // 列表/横条卡才用 CardText.Meta；封面卡不套这一行，保持封面网格干净。
        var tags = string.Join(" ", entry.Tags.Take(2).Select(t => "#" + t));
        if (entry.Tags.Count > 2) tags += $" +{entry.Tags.Count - 2}";
        return meta + " · " + tags;
    }

    /// <summary>文件夹卡的副标题：<c>12 个笔记 · 09/10</c>；空文件夹只写「空文件夹」。</summary>
    public static string FolderMeta(int noteCount, DateTime? latest)
        => noteCount == 0 || latest is null
            ? Services.L10n.T("空文件夹")
            : Services.L10n.IsEnglish
                ? $"{noteCount} notes · {FriendlyDate(latest.Value)}"
                : $"{noteCount} 个笔记 · {FriendlyDate(latest.Value)}";

    /// <summary>把时间写成人话。未来时间（时钟偏差）当作「刚刚」，别显示成负数分钟。</summary>
    public static string FriendlyDate(DateTime time)
    {
        var now = DateTime.Now;
        var span = now - time;

        if (Services.L10n.IsEnglish)
        {
            if (span.TotalMinutes < 1) return "Just now";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min ago";
            if (time.Date == now.Date) return "Today " + time.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (time.Date == now.Date.AddDays(-1)) return "Yesterday";
            return time.ToString("MM/dd", CultureInfo.InvariantCulture);
        }

        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";

        if (time.Date == now.Date) return "今天 " + time.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (time.Date == now.Date.AddDays(-1)) return "昨天";
        if (time.Year == now.Year) return time.ToString("MM/dd", CultureInfo.InvariantCulture);
        return time.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
    }
}
