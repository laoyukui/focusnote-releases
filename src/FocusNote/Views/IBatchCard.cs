using FocusNote.Services;

namespace FocusNote.Views;

/// <summary>
/// 首页里「代表一本笔记」的控件都实现这套最小接口。
///
/// <para>
/// 0.9.49 起首页有两种笔记卡：
/// <b>NoteCoverCard</b>（A4 封面大卡，网格视图最后一层用）和
/// <b>NoteCard</b>（横条卡，文件夹层和列表视图用）。
/// 建卡、刷批量选择都要对两者一视同仁，统一到接口上就不用到处 if / 类型转换。
/// </para>
/// </summary>
public interface IBatchCard
{
    NoteEntry? Entry { get; }

    void Bind(NoteEntry entry);

    void SetBatchMode(bool on);

    void SetSelected(bool on);

    /// <summary>首页缩略图补好后回写卡片；只有封面大卡关心，其余卡默认忽略。</summary>
    void SetThumbnail(string path) { }

    event Action<NoteEntry>? Open;
    event Action<NoteEntry>? Rename;
    event Action<NoteEntry>? Tag;
    event Action<NoteEntry>? ChangeCover;
    event Action<NoteEntry>? Move;
    event Action<NoteEntry>? Duplicate;
    event Action<NoteEntry>? History;
    event Action<NoteEntry>? Trash;
    event Action<NoteEntry>? Restore;
    event Action<NoteEntry>? Delete;
    event Action<NoteEntry>? SelectionToggled;
}
