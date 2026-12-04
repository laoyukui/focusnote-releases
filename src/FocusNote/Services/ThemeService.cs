using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FocusNote.Services;

/// <summary>界面主题。System = 跟随 Windows 的设置。</summary>
public enum ThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

/// <summary>
/// 主题的唯一切换入口。
///
/// XAML 那边靠 <c>{ThemeResource}</c> 自动跟随，不用管；
/// 麻烦的是代码里手动赋过色的控件（标签标题、尺子按钮、导航选中底…），
/// 它们是"拍快照"，切主题不会自己变，得在 <c>RefreshThemeVisuals</c> 里重刷一遍。
/// </summary>
public static class ThemeService
{
    public static ThemeMode Current { get; private set; } = ThemeMode.System;

    public static ThemeMode Parse(string? text) => text switch
    {
        "Light" => ThemeMode.Light,
        "Dark" => ThemeMode.Dark,
        _ => ThemeMode.System
    };

    public static string ToKey(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => "Light",
        ThemeMode.Dark => "Dark",
        _ => "System"
    };

    public static string Label(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => "浅色",
        ThemeMode.Dark => "深色",
        _ => "跟随系统"
    };

    /// <summary>
    /// 当前实际生效的深色与否。
    /// System 模式下要看系统设置——不能只看 Current，否则跟随系统时会一直按浅色取值。
    /// </summary>
    public static bool IsDark => Current switch
    {
        ThemeMode.Dark => true,
        ThemeMode.Light => false,
        _ => Application.Current?.RequestedTheme == ApplicationTheme.Dark
    };

    /// <summary>
    /// 把主题应用到某个根元素。窗口没有 RequestedTheme，只能给内容根设，
    /// 子元素和由它派生的浮层（Flyout / ContentDialog）都会继承。
    /// </summary>
    public static void Apply(FrameworkElement? root, ThemeMode mode)
    {
        Current = mode;
        InvalidateCache();

        if (root is not null)
        {
            root.RequestedTheme = mode switch
            {
                ThemeMode.Light => ElementTheme.Light,
                ThemeMode.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        }
    }

    /// <summary>
    /// 按"当前生效主题"查一个资源。
    ///
    /// ⚠️ 颜色字典（Tokens.xaml）是 <b>合并</b> 进 Application.Resources 的，
    /// 所以 <c>Application.Current.Resources.ThemeDictionaries</c> 是空的 ——
    /// 必须逐层递归 MergedDictionaries 才找得到 Default / Dark 两套。
    /// 第一次写的时候直接查顶层，结果深色下 Res() 一直返回浅色值（XAML 好着，代码全错）。
    /// </summary>
    public static object? Find(string key)
    {
        if (_cache.TryGetValue(key, out var cached)) return cached;

        var value = Lookup(key);
        _cache[key] = value;
        return value;
    }

    private static object? Lookup(string key)
    {
        var res = Application.Current?.Resources;
        if (res is null) return null;

        // 先按生效主题那一套找颜色
        foreach (var name in new[] { IsDark ? "Dark" : "Default", "Default", "Dark" })
        {
            foreach (var dict in Walk(res))
            {
                if (dict.ThemeDictionaries.Count == 0) continue;

                if (dict.ThemeDictionaries.TryGetValue(name, out var theme)
                    && theme is ResourceDictionary themeDict
                    && themeDict.TryGetValue(key, out var found))
                {
                    return found;
                }
            }
        }

        // 再退到普通键（样式、字体这些不在主题字典里）
        foreach (var dict in Walk(res))
        {
            if (dict.TryGetValue(key, out var top)) return top;
        }

        return null;
    }

    /// <summary>自己 + 所有合并进来的字典（深度优先）。</summary>
    private static IEnumerable<ResourceDictionary> Walk(ResourceDictionary root)
    {
        yield return root;

        foreach (var merged in root.MergedDictionaries)
        {
            foreach (var inner in Walk(merged)) yield return inner;
        }
    }

    /// <summary>主题一变，上一次查到的画刷就全作废了。键值只有几十个，清空重查不心疼。</summary>
    private static void InvalidateCache() => _cache.Clear();

    private static readonly Dictionary<string, object?> _cache = [];

    public static Brush Brush(string key) =>
        Find(key) as Brush ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
}
