using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace FocusNote.Services;

/// <summary>
/// 真实照片封面：A 纸感静物 / B 自然光景 / C 教室光影 / D 纯色升级 /
/// E 植物标本 / F 科学光影，每组 8 张，共 48 张。
/// 图片在 <c>Assets/Covers/A1.jpg … F8.jpg</c>，由 <c>tools/build-cover-photos.py</c>
/// 从原图裁水印、压缩产出；每张的平均色也由同一脚本算进 <c>CoverPhotos.g.cs</c>，
/// 供文件名条自动取同色系极浅版。
///
/// <b>封面 Id 编码（0.9.44 扩容，老数据完全兼容）</b>
/// <list type="bullet">
///   <item><c>-1</c>：自动，按 Id 哈希分配一个纯色块；</item>
///   <item><c>0..6</c>：原来的 7 个鲜艳纯色块；</item>
///   <item><c>100..123</c>：0.9.42 老照片（A1..A6 / B1..B6 / C1..C6 / D1..D6），
///         语义<b>永久冻结</b>，绝不随每组张数变化重新解释；</item>
///   <item><c>200..223</c>：0.9.44 新增的 24 张（A7/A8…D7/D8 共 8 张 + E/F 两组各 8 张）。</item>
/// </list>
/// 为什么新段从 200 起、并且用下面这张显式 <c>Ids</c> 表：老笔记的 CoverId 已经落盘，
/// 若直接把「100 + 组号×每组张数」里的 6 改成 8，原来选的 B1（106）会被解释成 A7，
/// 全库封面一次性错乱。老段原样不动、新段另起一段，再用 Ids 表按显示顺序串起来，
/// 既扩容又不碰任何一条已有笔记。Id 与文件名不再有简单算式关系，一律查表。
/// </summary>
internal static partial class CoverPhotos
{
    public const int IdBase = 100;          // 老照片段：100..123
    public const int LegacyCount = 24;      // 4 组 × 6 张
    public const int IdBase2 = 200;         // 新照片段：200..223
    public const int NewCount = 24;         // 补图 8 张 + 新两组 16 张

    public const int PerGroup = 8;
    public const int GroupCount = 6;

    /// <summary>
    /// 显示顺序 → 封面 Id。顺序必须与 <c>build-cover-photos.py</c> 产出的
    /// Tints / CoverNames / 文件名一致：A1..A8 / B1..B8 / … / F1..F8。
    /// </summary>
    private static readonly int[] Ids =
    [
        // A：老 A1..A6 + 新增 A7/A8
        100, 101, 102, 103, 104, 105, 200, 201,
        // B：老 B1..B6 + 新增 B7/B8
        106, 107, 108, 109, 110, 111, 202, 203,
        // C：老 C1..C6 + 新增 C7/C8
        112, 113, 114, 115, 116, 117, 204, 205,
        // D：老 D1..D6 + 新增 D7/D8
        118, 119, 120, 121, 122, 123, 206, 207,
        // E 植物标本：全新 8 张
        208, 209, 210, 211, 212, 213, 214, 215,
        // F 科学光影：全新 8 张
        216, 217, 218, 219, 220, 221, 222, 223,
    ];

    /// <summary>分组全名（第 0 组是原来的纯色块，不属于照片组）。</summary>
    public static readonly string[] GroupNames =
    [
        "纯色块", "A 纸感静物", "B 自然光景", "C 教室光影", "D 纯色升级",
        "E 植物标本", "F 科学光影"
    ];

    /// <summary>分组副标题：短标签放不下完整名字，切换时在这里补一句说明。</summary>
    public static readonly string[] GroupTags =
    [
        "原来的 7 个纯色封面，最省事",
        "桌面俯拍 · 暖色调",
        "山海晨昏 · 低饱和",
        "窗光 · 黑板 · 书架",
        "保留配色 · 只加一层光影",
        "干花叶脉 · 自然微观",
        "棱镜星空 · 实验台"
    ];

    /// <summary>分组切换按钮上的短标签（7 个要在一行里排开，放不下可横向滑）。</summary>
    public static readonly string[] TabLabels =
        ["纯色", "A 纸感", "B 光景", "C 教室", "D 升级", "E 标本", "F 光影"];

    private static readonly string[] Codes = MakeCodes();

    private static string[] MakeCodes()
    {
        var codes = new string[Count];
        for (var i = 0; i < Count; i++)
            codes[i] = "ABCDEF"[i / PerGroup].ToString() + (i % PerGroup + 1).ToString();
        return codes;
    }

    /// <summary>这个 Id 是不是一张真实照片封面（老段或新段）。</summary>
    public static bool IsPhoto(int id)
        => (id >= IdBase && id < IdBase + LegacyCount)
        || (id >= IdBase2 && id < IdBase2 + NewCount);

    /// <summary>组号 0..5、组内序号 0..7 → 封面 Id（查表，不是算式）。</summary>
    public static int IdOf(int group, int slot) => Ids[group * PerGroup + slot];

    /// <summary>封面 Id → 0..47 的显示下标（越界兜底到第一张，避免数组越界）。</summary>
    public static int IndexOf(int id)
    {
        var i = Array.IndexOf(Ids, id);
        return i >= 0 ? i : 0;
    }

    /// <summary>封面 Id → 照片组号 0..5。</summary>
    public static int GroupOf(int id) => IndexOf(id) / PerGroup;

    /// <summary>封面 Id → 文件名，如 "B4"、"F8"。</summary>
    public static string CodeOf(int id) => Codes[IndexOf(id)];

    /// <summary>封面 Id → 中文名，给提示文字和无障碍标签用。</summary>
    public static string NameOf(int id) => CoverNames[IndexOf(id)];

    /// <summary>封面 Id → 照片平均色，文件名条按它取极浅版。</summary>
    public static Color TintOf(int id) => CoverArt.ColorOf(Tints[IndexOf(id)]);

    /// <summary>封面 Id → 图片 URI。非打包应用里 ms-appx:/// 会按 exe 目录解析，csproj 必须复制这些 jpg。</summary>
    public static Uri UriOf(int id) => new("ms-appx:///Assets/Covers/" + CodeOf(id) + ".jpg");

    /// <summary>
    /// 按显示尺寸降采样解码。原图 504×450，首页卡片在 200% 缩放下也只要 336×300；
    /// 不设 DecodePixelWidth 的话每张都按 504×450 整张解码，一屏十几张白白吃掉几十 MB。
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
