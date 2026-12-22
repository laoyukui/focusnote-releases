using FocusNote.Services;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 「纸间」首页的色纸衬底：取封面自己的色调，再往纸张底色里兑一点，
/// 得到低饱和的柔雾色。白底讲义不靠封面图（没有主色），按 Id 稳定地
/// 从几块暖灰 / 雾绿 / 米色纸里挑一块，避免整页 17 份 PDF 全是一模一样的灰框。
/// </summary>
internal static class HomeTint
{
    private static readonly Color[] DocLight =
    [
        Color.FromArgb(255, 0xEF, 0xE9, 0xDF),
        Color.FromArgb(255, 0xE4, 0xE9, 0xE2),
        Color.FromArgb(255, 0xEC, 0xE4, 0xD8),
        Color.FromArgb(255, 0xE8, 0xE5, 0xDE),
        Color.FromArgb(255, 0xE3, 0xEA, 0xE4)
    ];

    private static readonly Color[] DocDark =
    [
        Color.FromArgb(255, 0x34, 0x36, 0x43),
        Color.FromArgb(255, 0x2F, 0x3A, 0x3F),
        Color.FromArgb(255, 0x3C, 0x36, 0x42),
        Color.FromArgb(255, 0x36, 0x36, 0x42),
        Color.FromArgb(255, 0x2E, 0x3B, 0x3A)
    ];

    public static Color MatOf(int coverId, string seed)
    {
        var dark = ThemeService.IsDark;

        if (coverId < 0)
            return DocMat(seed, dark);

        var source = CoverPhotos.IsPhoto(coverId)
            ? CoverPhotos.TintOf(coverId)
            : CoverPicker.TintAt(coverId);
        var paper = dark
            ? Color.FromArgb(255, 0x2B, 0x2D, 0x3B)
            : Color.FromArgb(255, 0xEC, 0xE5, 0xDA);

        // 56% 纸色 + 44% 封面色：既有辨识度，又不会比纸张更抢眼。
        return Mix(source, paper, dark ? 0.58 : 0.56);
    }

    public static Color DocMat(string seed, bool dark)
    {
        uint hash = 2166136261;
        foreach (var ch in seed ?? "")
        {
            hash ^= ch;
            hash *= 16777619;
        }

        var palette = dark ? DocDark : DocLight;
        return palette[(int)(hash % (uint)palette.Length)];
    }

    public static Color Mix(Color a, Color b, double weightB)
    {
        var t = Math.Clamp(weightB, 0, 1);
        return Color.FromArgb(255,
            (byte)Math.Round(a.R * (1 - t) + b.R * t),
            (byte)Math.Round(a.G * (1 - t) + b.G * t),
            (byte)Math.Round(a.B * (1 - t) + b.B * t));
    }

    /// <summary>
    /// 设计封面把图片直接铺进 Border.Background；从安装目录读原图、按显示宽度解码，
    /// 不走 ms-appx（新版 WinUI 下 ImageBrush 跨进程解析偶发空白）。Stretch 在构造时
    /// 一起设好，保证整张 4:5 封面完整显示。
    /// </summary>
    public static ImageBrush PhotoBrush(int coverId, int decodeWidth, Stretch stretch = Stretch.Uniform)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Covers", CoverPhotos.CodeOf(coverId) + ".jpg");
        var image = new BitmapImage { DecodePixelWidth = decodeWidth, UriSource = new Uri(path) };
        return new ImageBrush { Stretch = stretch, ImageSource = image };
    }

    /// <summary>文件夹 2×2 拼贴里的一格：优先真实封面 / 首页缩略图，未生成时才用纯色兜底。</summary>
    public static Brush TileBrush(NoteEntry entry, int decodeWidth)
    {
        if (entry.CoverId >= 0)
        {
            return CoverPhotos.IsPhoto(entry.CoverId)
                ? PhotoBrush(entry.CoverId, decodeWidth, Stretch.UniformToFill)
                : new SolidColorBrush(CoverPicker.TintAt(entry.CoverId));
        }

        if (entry.ThumbPath is { } path && File.Exists(path))
        {
            var image = new BitmapImage { DecodePixelWidth = decodeWidth, UriSource = new Uri(path) };
            return new ImageBrush { Stretch = Stretch.UniformToFill, ImageSource = image };
        }

        return new SolidColorBrush(CoverPicker.TintAt(entry.CoverIndex));
    }
}
