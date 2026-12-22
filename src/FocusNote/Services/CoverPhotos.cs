using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace FocusNote.Services;

/// <summary>
/// 极简设计封面：A 晨光 / B 几何 / C 绿意 / D 纸间，每组 8 张，共 32 张。
/// 图片在 <c>Assets/Covers/A1.jpg … D8.jpg</c>，由 <c>tools/build-cover-photos.py</c>
/// 渲染产出；每张的平均色也由同一脚本算进 <c>CoverPhotos.g.cs</c>，
/// 供卡片兜底取同色系。
///
/// <b>封面 Id 编码</b>
/// <list type="bullet">
///   <item><c>-1</c>：显示首页缩略图；没有缩略图时用 CoverArt 自动配色占位；</item>
///   <item><c>0..6</c>：原来的 7 个鲜艳纯色块；</item>
///   <item><c>300..331</c>：新四组设计封面（A1..D8）；</item>
///   <item><c>100..123 / 200..223</c>：旧版照片封面 Id，只做兼容读取，
///         按原显示顺序映射到新封面，避免老笔记升级后封面丢失。</item>
/// </list>
/// 新段从 300 起，和旧段彻底分开。旧 Id 不直接复用，读取时映射到新封面；
/// Id 与文件名一律查表，不靠算式。
/// </summary>
internal static partial class CoverPhotos
{
    public const int IdBase = 300;          // 新封面段：300..331
    public const int LegacyCount = 24;      // 旧 100..123
    public const int NewCount = 24;         // 旧 200..223
    private const int LegacyBase = 100;
    private const int LegacyBase2 = 200;

    public const int PerGroup = 8;
    public const int GroupCount = 4;

    /// <summary>
    /// 显示顺序 → 封面 Id。顺序必须与 <c>build-cover-photos.py</c> 产出的
    /// Tints / CoverNames / 文件名一致：A1..A8 / B1..B8 / C1..C8 / D1..D8。
    /// </summary>
    private static readonly int[] Ids =
    [
        // A 晨光
        300, 301, 302, 303, 304, 305, 306, 307,
        // B 几何
        308, 309, 310, 311, 312, 313, 314, 315,
        // C 绿意
        316, 317, 318, 319, 320, 321, 322, 323,
        // D 纸间
        324, 325, 326, 327, 328, 329, 330, 331,
    ];

    /// <summary>分组全名（第 0 组是原来的纯色块，不属于照片组）。</summary>
    public static readonly string[] GroupNames =
    [
        "纯色块", "A 晨光", "B 几何", "C 绿意", "D 纸间"
    ];

    /// <summary>分组副标题：短标签放不下完整名字，切换时在这里补一句说明。</summary>
    public static readonly string[] GroupTags =
    [
        "原来的 7 个纯色封面，最省事",
        "柔和的日光、山与海",
        "大面积色块与简单构图",
        "一枝叶、一朵花",
        "纸、便签与文具"
    ];

    /// <summary>分组切换按钮上的短标签（放不下时按钮行可横向滑）。</summary>
    public static readonly string[] TabLabels =
        ["纯色", "A 晨光", "B 几何", "C 绿意", "D 纸间"];

    private static readonly string[] Codes = MakeCodes();

    private static string[] MakeCodes()
    {
        var codes = new string[Count];
        for (var i = 0; i < Count; i++)
            codes[i] = "ABCD"[i / PerGroup].ToString() + (i % PerGroup + 1).ToString();
        return codes;
    }

    /// <summary>这个 Id 是不是一张设计封面（新段或旧版兼容段）。</summary>
    public static bool IsPhoto(int id)
        => (id >= IdBase && id < IdBase + PerGroup * GroupCount)
        || (id >= LegacyBase && id < LegacyBase + LegacyCount)
        || (id >= LegacyBase2 && id < LegacyBase2 + NewCount);

    /// <summary>组号 0..3、组内序号 0..7 → 封面 Id（查表，不是算式）。</summary>
    public static int IdOf(int group, int slot) => Ids[group * PerGroup + slot];

    /// <summary>封面 Id → 0..31 的显示下标；旧版 Id 映射到新封面，越界兜底到第一张。</summary>
    public static int IndexOf(int id)
    {
        var i = Array.IndexOf(Ids, id);
        if (i >= 0) return i;
        return TryLegacyIndex(id, out var legacy) ? legacy % Count : 0;
    }

    /// <summary>旧版 48 张照片封面的显示顺序；新封面组数不同，用取模映射。</summary>
    private static bool TryLegacyIndex(int id, out int index)
    {
        index = 0;
        if (id >= LegacyBase && id < LegacyBase + 24)
        {
            var group = (id - LegacyBase) / 6;
            var slot = (id - LegacyBase) % 6;
            index = group * 8 + slot;
            return true;
        }
        if (id >= LegacyBase2 && id < LegacyBase2 + 8)
        {
            var group = (id - LegacyBase2) / 2;
            var slot = 6 + (id - LegacyBase2) % 2;
            index = group * 8 + slot;
            return true;
        }
        if (id >= LegacyBase2 + 8 && id < LegacyBase2 + 24)
        {
            index = 32 + (id - (LegacyBase2 + 8));
            return true;
        }
        return false;
    }

    /// <summary>封面 Id → 分组号 0..3。</summary>
    public static int GroupOf(int id) => IndexOf(id) / PerGroup;

    /// <summary>封面 Id → 文件名，如 "B4"、"D8"。</summary>
    public static string CodeOf(int id) => Codes[IndexOf(id)];

    /// <summary>封面 Id → 中文名，给提示文字和无障碍标签用。</summary>
    public static string NameOf(int id) => CoverNames[IndexOf(id)];

    /// <summary>封面 Id → 照片平均色，文件名条按它取极浅版。</summary>
    public static Color TintOf(int id) => CoverArt.ColorOf(Tints[IndexOf(id)]);

    /// <summary>封面 Id → 图片 URI。非打包应用里 ms-appx:/// 会按 exe 目录解析，csproj 必须复制这些 jpg。</summary>
    public static Uri UriOf(int id) => new("ms-appx:///Assets/Covers/" + CodeOf(id) + ".jpg");

    /// <summary>
    /// 按显示尺寸降采样解码。原图 504×630（4:5），首页卡片在 200% 缩放下也只要 336×420；
    /// 不设 DecodePixelWidth 的话每张都按 504×630 整张解码，一屏十几张白白吃掉几十 MB。
    /// </summary>
    public static BitmapImage Load(int id, int decodeWidth) => new()
    {
        DecodePixelWidth = decodeWidth,
        UriSource = UriOf(id)
    };

    /// <summary>
    /// 把照片做成 ImageBrush，铺到带 <c>CornerRadius</c> 的 Border.Background 上。
    ///
    /// 为什么不挂 Image.Clip：WinUI3 的 UIElement.Clip 只接受 <b>RectangleGeometry</b>，
    /// 圆角 PathGeometry 赋不进去；而 Border 画自己的 Background 时会按圆角裁剪。
    /// 用 Brush 正好让照片自己长出圆角，也不用多一层合成层。
    /// </summary>
    public static ImageBrush PhotoBrush(int id, int decodeWidth) => new()
    {
        ImageSource = Load(id, decodeWidth),
        Stretch = Stretch.UniformToFill
    };

    /// <summary>
    /// 画一张 w×h 的照片封面小样，封面选择器和自检大图共用。
    /// 外层先铺一层平均色兜底（本地小图解码虽快，但切换分组时仍可能闪一下白），
    /// 内层再用 ImageBrush 盖上去，两层都带同样的圆角。
    /// </summary>
    public static Border Sample(int id, double w, double h, double radius = 4)
    {
        var photo = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = PhotoBrush(id, w > 100 ? 336 : 132),
            IsHitTestVisible = false
        };

        return new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(radius),
            Background = new SolidColorBrush(TintOf(id)),
            Child = photo
        };
    }
}
