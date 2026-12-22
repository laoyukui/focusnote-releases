using FocusNote.Services;
using Windows.UI.Input.Inking;

namespace FocusNote;

public sealed record TidyPair(List<InkStroke> Old, List<InkStroke> New);

public sealed class BeautifyResult
{
    public List<TextObject> Texts { get; } = new();
    public List<List<InkStroke>> Rows { get; } = new();
    public List<InkStroke> Taken { get; } = new();
    public List<TidyPair> TidyPairs { get; } = new();
    public List<string> Notes { get; } = new();
    public bool Any => Texts.Count > 0;
    public bool AnyTidy => TidyPairs.Count > 0;

    /// <summary>
    /// 分析器瞬时失败（未就绪、被占用、COM/运行时异常等），输入本身没有结论。
    /// 自动调度可退避重试；绝不能像“已经认真判过且决定保留手写”那样记成终态。
    /// </summary>
    public bool TransientFailure { get; set; }
}
