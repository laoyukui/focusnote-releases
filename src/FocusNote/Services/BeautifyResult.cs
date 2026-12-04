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
}
