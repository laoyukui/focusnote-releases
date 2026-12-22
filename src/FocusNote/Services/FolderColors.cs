using Windows.UI;

namespace FocusNote.Services;

/// <summary>文件夹图标的可选颜色。颜色键落盘，显示色值集中在这里。</summary>
public static class FolderColors
{
    public readonly record struct Option(string Key, string Name, Color Color);

    public static readonly Option[] Palette =
    [
        new("gold", "金黄", Color.FromArgb(255, 198, 153, 70)),
        new("purple", "紫色", Color.FromArgb(255, 132, 118, 226)),
        new("blue", "蓝色", Color.FromArgb(255, 88, 146, 207)),
        new("green", "绿色", Color.FromArgb(255, 94, 158, 120)),
        new("coral", "珊瑚", Color.FromArgb(255, 210, 121, 101)),
        new("teal", "青色", Color.FromArgb(255, 68, 158, 163)),
        new("rose", "玫红", Color.FromArgb(255, 196, 116, 155)),
        new("slate", "灰色", Color.FromArgb(255, 139, 146, 155))
    ];

    public const string DefaultKey = "gold";

    public static string Normalize(string? key)
        => Palette.Any(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase))
            ? key!.ToLowerInvariant()
            : DefaultKey;

    public static Option Find(string? key)
    {
        var normalized = Normalize(key);
        return Palette.First(x => x.Key == normalized);
    }
}
