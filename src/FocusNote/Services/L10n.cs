using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FocusNote.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace FocusNote.Services;

/// <summary>界面语言。默认简体中文；English 为完整英文界面。</summary>
public enum AppLang
{
    Chinese = 0,
    English = 1
}

/// <summary>
/// 全应用本地化入口。
///
/// <para>
/// 以中文原文作为键，从 <c>Assets/Localization/en.json</c> 读取英译字典；
/// 通过遍历视觉树、菜单与弹窗把文本替换成目标语言，因此绝大多数 XAML 与业务代码
/// 不必逐处改写成资源引用，原有中文文案仍是默认与回退。
/// </para>
///
/// <para>
/// 对运行时拼接出来的文本（如「已选 5 页」），字典里登记模板「已选 {0} 页」，
/// 通过对齐数字/占位符做模板匹配，无需修改每一处插值调用。
/// </para>
/// </summary>
public static class L10n
{
    private static readonly CultureInfo ZhCulture = new("zh-CN");
    private static readonly CultureInfo EnCulture = new("en-US");

    private static Dictionary<string, string> _zhToEn = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _enToZh = new(StringComparer.Ordinal);
    private static List<(string[] ZhStatics, string[] EnStatics)> _patterns = new();

    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<string, object?>> Originals = new();

    // 数字、百分比、{0}/{0:F0} 占位符、# 通配符、Windows 路径：都是运行时会变的动态片段
    private static readonly Regex DynToken = new(
        @"(?:\{\d+(?::[^}]*)?\}|#|\d+(?:\.\d+)?%?|[A-Za-z]:\\(?:[^ \r\n""'）)];，。：]+))",
        RegexOptions.Compiled);

    public static AppLang Current { get; private set; } = AppLang.Chinese;

    public static bool IsEnglish => Current == AppLang.English;

    /// <summary>在 AppSettings.Load() 之后调用一次。</summary>
    public static void Init()
    {
        LoadDictionary();
        Set(AppSettings.Language == "English" ? AppLang.English : AppLang.Chinese, save: false);
    }

    private static void LoadDictionary()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Localization", "en.json");
            if (!File.Exists(path)) return;

            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(path, Encoding.UTF8));
            if (loaded is null) return;

            _zhToEn = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (zh, en) in loaded)
            {
                if (string.IsNullOrWhiteSpace(zh) || string.IsNullOrWhiteSpace(en)) continue;
                // 字典按 C# 源码字面量登记（\n 是反斜杠+n 两个字符），运行时是真正的换行
                var z = UnescapeLiteral(zh);
                var e = UnescapeLiteral(en);
                _zhToEn[z] = e;
                if (!_enToZh.ContainsKey(e)) _enToZh[e] = z;
            }

            _patterns = new List<(string[], string[])>();
            foreach (var (zh, en) in _zhToEn)
            {
                var z = SplitTemplate(zh);
                var e = SplitTemplate(en);
                if (z.Count != e.Count || z.Count < 3) continue;
                _patterns.Add((Statics(z), Statics(e)));
            }
        }
        catch
        {
            // 本地化失败绝不能挡住启动，退回中文原文即可
        }
    }

    private static readonly bool ProbeEnabled =
        Environment.GetEnvironmentVariable("FOCUSNOTE_L10N_PROBE") == "1";
    private static int _probeCount;

    private static void Probe(string source, string target)
    {
        if (!ProbeEnabled || _probeCount >= 120 || source == target) return;
        _probeCount++;
        InkProbe.Log($"L10N {source.Replace("\r", " ").Replace("\n", " ")} => {target.Replace("\r", " ").Replace("\n", " ")}");
    }

    private static string UnescapeLiteral(string s) => s
        .Replace("\\r\n", "\r\n")
        .Replace("\\n", "\n")
        .Replace("\\r", "\r")
        .Replace("\\t", "\t")
        .Replace("\\\"", "\"");

    /// <summary>取一段界面文本在当前语言下的显示值。</summary>
    public static string T(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (Current == AppLang.Chinese) return text;

        if (_zhToEn.TryGetValue(text, out var exact)) return exact;
        return MatchPattern(text) ?? text;
    }

    /// <summary>取带 {0}/{1} 占位符的模板在当前语言下的显示值。</summary>
    public static string T(string template, params object?[] args)
    {
        if (string.IsNullOrEmpty(template)) return template ?? "";
        if (Current == AppLang.English && _zhToEn.TryGetValue(template, out var en))
        {
            try { return string.Format(EnCulture, en, args); }
            catch { return en; }
        }
        var zh = args.Length == 0 ? template : FormatZh(template, args);
        return T(zh);
    }

    private static string FormatZh(string template, object?[] args)
    {
        try { return string.Format(ZhCulture, template, args); }
        catch { return template; }
    }

    /// <summary>切换语言并持久化。applyRoot 传当前窗口，可立刻刷新已显示的界面。</summary>
    public static void Set(AppLang lang, bool save = true, DependencyObject? applyRoot = null)
    {
        Current = lang;
        var culture = lang == AppLang.English ? EnCulture : ZhCulture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        if (save) AppSettings.SetLanguage(lang == AppLang.English ? "English" : "Chinese");
        if (applyRoot is not null) Apply(applyRoot);
    }

    // ==================== 视觉树 / 菜单 / 弹窗 ====================

    /// <summary>把一棵已加载的视觉树（含挂载的 Flyout）刷新成当前语言。</summary>
    /// <summary>窗口标题（Window.Title 不在视觉树里，由 MainWindow 自行赋值）。</summary>
    public static string WindowTitle => Current == AppLang.English ? "FocusNote" : "焦点笔记";

    public static void Apply(DependencyObject? root)
    {
        if (root is null) return;
        Walk(root, 0);
    }

    /// <summary>ShowAt 之前调用，翻译动态创建的菜单/浮出层。</summary>
    public static void Localize(FlyoutBase? flyout)
    {
        if (flyout is null) return;
        if (flyout is MenuFlyout menu)
        {
            foreach (var item in menu.Items) LocalizeMenuItem(item);
        }
        else if (flyout is Flyout f && f.Content is DependencyObject content)
        {
            Apply(content);
        }
    }

    /// <summary>FocusDialog.ShowAsync 之前调用，翻译标题、正文与按钮文字。</summary>
    public static void LocalizeDialog(FocusDialog dialog)
    {
        if (Current == AppLang.Chinese) return;

        if (dialog.Title is string title)
            dialog.Title = T(title);
        if (dialog.Content is string content)
            dialog.Content = T(content);
        dialog.Subtitle = T(dialog.Subtitle);
        dialog.FooterHint = T(dialog.FooterHint);
        dialog.CompactBadge = T(dialog.CompactBadge);
        dialog.PrimaryButtonText = T(dialog.PrimaryButtonText);
        dialog.SecondaryButtonText = T(dialog.SecondaryButtonText);
        dialog.CloseButtonText = T(dialog.CloseButtonText);
        if (dialog.Content is DependencyObject contentEl)
            Apply(contentEl);
    }

    private static void LocalizeMenuItem(object? item)
    {
        if (item is MenuFlyoutItemBase mfi)
        {
            LocalizeObject(mfi);
            if (mfi is MenuFlyoutSubItem sub)
                foreach (var child in sub.Items) LocalizeMenuItem(child);
        }
        else if (item is DependencyObject dep)
        {
            Apply(dep);
        }
    }

    private static void Walk(DependencyObject obj, int depth)
    {
        if (depth > 80) return;
        LocalizeObject(obj);

        if (obj is FrameworkElement fe)
        {
            if (fe.ContextFlyout is { } cf) Localize(cf);
            if (FlyoutBase.GetAttachedFlyout(fe) is { } af) Localize(af);
        }

        // ContentControl 的 Content 有时不是 VisualTreeHelper 的直接子节点（例如按钮里的裸 TextBlock）
        if (obj is ContentControl cc && cc.Content is DependencyObject logical && logical != obj)
            Walk(logical, depth + 1);

        try
        {
            var count = VisualTreeHelper.GetChildrenCount(obj);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(obj, i);
                if (child is not null && !ReferenceEquals(child, obj)) Walk(child, depth + 1);
            }
        }
        catch
        {
            // 个别非 UIElement 的 DependencyObject 不支持视觉树查询
        }
    }

    private static void LocalizeObject(DependencyObject obj)
    {
        switch (obj)
        {
            case TextBlock tb:
                SetText(tb, TextBlock.TextProperty, tb.Text, "text");
                break;
            case TextBox box:
                SetText(box, TextBox.PlaceholderTextProperty, box.PlaceholderText, "placeholder");
                break;
            case PasswordBox pw:
                SetText(pw, PasswordBox.PlaceholderTextProperty, pw.PlaceholderText, "placeholder");
                break;
            case ToggleMenuFlyoutItem tmfi:
                SetText(tmfi, ToggleMenuFlyoutItem.TextProperty, tmfi.Text, "menutext");
                break;
            case RadioMenuFlyoutItem rmfi:
                SetText(rmfi, RadioMenuFlyoutItem.TextProperty, rmfi.Text, "menutext");
                break;
            case MenuFlyoutItem mfi:
                SetText(mfi, MenuFlyoutItem.TextProperty, mfi.Text, "menutext");
                break;
            case ContentControl:
                if (obj is not ButtonBase && obj is not ContentDialog)
                {
                    // Content 为字符串的控件（NavigationViewItem 等）
                    if (obj.GetValue(ContentControl.ContentProperty) is string s)
                        SetText(obj, ContentControl.ContentProperty, s, "content");
                }
                break;
        }

        if (obj is ButtonBase btn && btn.Content is string btnText)
            SetText(btn, ButtonBase.ContentProperty, btnText, "buttoncontent");

        if (obj is ContentDialog dlg)
        {
            if (dlg.Title is string t) SetText(dlg, ContentDialog.TitleProperty, t, "title");
            SetText(dlg, ContentDialog.PrimaryButtonTextProperty, dlg.PrimaryButtonText, "primary");
            SetText(dlg, ContentDialog.SecondaryButtonTextProperty, dlg.SecondaryButtonText, "secondary");
            SetText(dlg, ContentDialog.CloseButtonTextProperty, dlg.CloseButtonText, "close");
        }

        // ToolTipService.ToolTip 可能是字符串，也可能是 ToolTip（其 Content 还可嵌套 TextBlock）
        var tip = ToolTipService.GetToolTip(obj);
        if (tip is string tipText)
            SetTip(obj, tipText);
        else if (tip is ToolTip tipObj && tipObj.Content is string tipContent)
            SetText(tipObj, ToolTip.ContentProperty, tipContent, "tooltipcontent");
        else if (tip is ToolTip tipEl && tipEl.Content is DependencyObject tipTree)
            Walk(tipTree, 0);

        var autoName = AutomationProperties.GetName(obj);
        if (!string.IsNullOrEmpty(autoName)) SetAutoName(obj, autoName);
    }

    private static void SetText(DependencyObject obj, DependencyProperty prop, string? value, string keySuffix)
    {
        if (string.IsNullOrEmpty(value)) return;
        var table = Originals.GetValue(obj, _ => new Dictionary<string, object?>());
        var key = "prop:" + keySuffix;
        if (!table.TryGetValue(key, out var stored))
        {
            table[key] = value;
            stored = value;
        }
        var source = stored as string ?? value;
        var target = TranslateBackAndForth(source);
        Probe(source, target);
        if (!string.Equals(obj.GetValue(prop) as string, target, StringComparison.Ordinal))
            obj.SetValue(prop, target);
    }

    private static void SetTip(DependencyObject obj, string value)
    {
        var table = Originals.GetValue(obj, _ => new Dictionary<string, object?>());
        const string key = "tooltip";
        if (!table.TryGetValue(key, out var stored))
        {
            table[key] = value;
            stored = value;
        }
        var source = stored as string ?? value;
        var target = TranslateBackAndForth(source);
        if (!string.Equals(ToolTipService.GetToolTip(obj) as string, target, StringComparison.Ordinal))
            ToolTipService.SetToolTip(obj, target);
    }

    private static void SetAutoName(DependencyObject obj, string value)
    {
        var table = Originals.GetValue(obj, _ => new Dictionary<string, object?>());
        const string key = "autoname";
        if (!table.TryGetValue(key, out var stored))
        {
            table[key] = value;
            stored = value;
        }
        var source = stored as string ?? value;
        var target = TranslateBackAndForth(source);
        if (!string.Equals(AutomationProperties.GetName(obj), target, StringComparison.Ordinal))
            AutomationProperties.SetName(obj, target);
    }

    /// <summary>以中文原文为基准双向翻译，保证反复切中/英不会把英文当原文再翻一次。</summary>
    private static string TranslateBackAndForth(string source)
    {
        var zh = source;
        if (Current == AppLang.Chinese && _enToZh.TryGetValue(source, out var back))
        {
            // 只有「确是我们翻过去的英文」才还原，避免误伤用户笔记标题等原始英文
            zh = back;
        }
        return Current == AppLang.English ? T(zh) : zh;
    }

    // ==================== 模板匹配 ====================

    private static List<string> SplitTemplate(string s)
    {
        var parts = new List<string>();
        var pos = 0;
        foreach (Match m in DynToken.Matches(s))
        {
            parts.Add(s[pos..m.Index]);
            parts.Add(m.Value);
            pos = m.Index + m.Length;
        }
        parts.Add(s[pos..]);
        return parts;
    }

    private static string[] Statics(List<string> parts)
    {
        var result = new string[(parts.Count + 1) / 2];
        for (var i = 0; i < result.Length; i++) result[i] = parts[i * 2];
        return result;
    }

    private static string? MatchPattern(string text)
    {
        if (_patterns.Count == 0 || !text.Contains(' ')) return null;
        var parts = SplitTemplate(text);
        if (parts.Count < 3) return null;
        var statics = Statics(parts);
        foreach (var (zStatics, eStatics) in _patterns)
        {
            if (zStatics.Length != statics.Length) continue;
            var ok = true;
            for (var i = 0; i < statics.Length; i++)
                if (!string.Equals(zStatics[i], statics[i], StringComparison.Ordinal)) { ok = false; break; }
            if (!ok) continue;

            var sb = new StringBuilder();
            for (var i = 0; i < statics.Length; i++)
            {
                sb.Append(eStatics[i]);
                if (i * 2 + 1 < parts.Count) sb.Append(parts[i * 2 + 1]);
            }
            return sb.ToString();
        }
        return null;
    }
}
