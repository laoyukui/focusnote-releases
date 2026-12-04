using Windows.UI;

namespace FocusNote.Services;

/// <summary>
/// 深色主题下的「墨色换算」（0.9.54）。
///
/// <para>
/// 为什么需要它：InkPresenter 把笔迹光栅化缓存了，改 DrawingAttributes.Color 不改显示，
/// 想让老笔迹在深色纸上变白，只能在「加载进容器时」和「切主题时」把笔迹重建一遍。
/// 但存储（ISF / 文字对象的 Argb）不该被显示色污染 —— 否则切回浅色就回不来了。
/// </para>
///
/// <para>
/// 做法：把颜色分成「墨色系」和「彩色系」。墨色系（默认的近黑三支笔 + 形状描边 +
/// 它们的白色显示态）按主题在 <see cref="InkBlack"/>/<see cref="InkWhite"/> 之间来回换；
/// 彩色系（红、蓝、琥珀荧光、胶带的浅紫白……）原样不动。
/// 每次「加载 / 切主题」都把墨色系归一化成当前主题的目标色，于是来回切天然可逆，
/// 存储里存的是黑是白都无所谓 —— 下次加载一定会被归一到当前主题。
/// 导出 PDF 走 <see cref="Canonical"/>，强制落回墨黑，保证白纸黑字。
/// </para>
///
/// <para>⚠️ 判定容差要卡紧：胶带的浅紫白和墨白很接近，误判会让胶带在深色下变成墨白、功能失效。</para>
/// </summary>
public static class InkTheme
{
    /// <summary>浅色主题的墨色（也是存储/导出的标准色）：#1E1B17 暖黑。</summary>
    public static readonly Color InkBlack = Color.FromArgb(255, 0x1E, 0x1B, 0x17);

    /// <summary>深色主题的墨色：#F2EFE6 暖白（比纯白柔和，压在深灰纸上不刺眼）。</summary>
    public static readonly Color InkWhite = Color.FromArgb(255, 0xF2, 0xEF, 0xE6);

    /// <summary>形状工具用的描边色 (30,32,36)，同样算墨色系，深色下跟着变白。</summary>
    private static readonly Color ShapeInk = Color.FromArgb(255, 30, 32, 36);

    /// <summary>是不是需要随主题反转的墨色系。每个通道都要接近，避免把胶带/彩色误判进来。</summary>
    public static bool IsInkFamily(Color c) =>
        Near(c, InkBlack, 16) || Near(c, ShapeInk, 10) || Near(c, InkWhite, 14);

    private static bool Near(Color a, Color b, int tol) =>
        Math.Abs(a.R - b.R) <= tol && Math.Abs(a.G - b.G) <= tol && Math.Abs(a.B - b.B) <= tol;

    /// <summary>按当前主题取显示色：墨色系→黑/白，其它原样。</summary>
    public static Color Display(Color c, bool dark) =>
        IsInkFamily(c) ? (dark ? InkWhite : InkBlack) : c;

    /// <summary>导出/存档用的标准色：墨色系一律落回墨黑，其它原样。</summary>
    public static Color Canonical(Color c) => IsInkFamily(c) ? InkBlack : c;

    /// <summary>text/ISF 里存的是 ARGB 整数，这里给对应的换算入口。</summary>
    public static uint DisplayArgb(uint argb, bool dark) => ToArgb(Display(FromArgb(argb), dark));
    public static uint CanonicalArgb(uint argb) => ToArgb(Canonical(FromArgb(argb)));

    public static Color FromArgb(uint v) => Color.FromArgb(
        (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);

    public static uint ToArgb(Color c) =>
        (uint)(c.A << 24 | c.R << 16 | c.G << 8 | c.B);

    /// <summary>这个颜色在当前主题下需不需要重建（显示色和它不一致）。</summary>
    public static bool NeedsRecolor(Color c, bool dark) => IsInkFamily(c) && Display(c, dark) != c;
}
