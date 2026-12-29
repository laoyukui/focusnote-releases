using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace FocusNote.Views;

/// <summary>
/// 弹窗里那几种「按钮点下去要不要关窗」的额外数据。
/// 只要 <see cref="Cancel"/>，和 ContentDialogButtonClickEventArgs 的用法对齐。
/// </summary>
public sealed class FocusDialogButtonClickEventArgs : EventArgs
{
    /// <summary>置 true 表示这一下不算关窗（比如「测试连接」要留在窗口里看结果）。</summary>
    public bool Cancel { get; set; }
}

/// <summary>
/// <c>dialog.Resources["ContentDialogMaxWidth"] = 780;</c> 这种写法要继续能用。
/// ContentDialog 那边是 ResourceDictionary，这里只需要宽度两个键，做一个极简字典。
/// </summary>
public sealed class FocusDialogResources
{
    private readonly Dictionary<string, object?> _map = new(StringComparer.Ordinal);

    public object? this[string key]
    {
        get => _map.TryGetValue(key, out var v) ? v : null;
        set => _map[key] = value;
    }

    /// <summary>取一个正的数值，取不到就用兜底值。int / long 也认（写成 780 不会悄悄退回默认宽度）。</summary>
    internal double Number(string key, double fallback)
    {
        if (!_map.TryGetValue(key, out var v) || v is null) return fallback;
        try
        {
            var d = v is double dd ? dd : Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
            return d > 0 ? d : fallback;
        }
        catch
        {
            return fallback;
        }
    }
}

/// <summary>
/// 0.9.31 自己实现的弹窗，0.9.32 起改成「贴在触发图标下方的小窗」。
///
/// <para><b>为什么要自己造：</b>ContentDialog 挂在独立的 Popup 根上，而 InkCanvas 的笔迹
/// 走单独的合成层、层级在它之上 —— 弹窗一开，底下的手写会横穿弹窗面板。
/// 实测正解是自建 <see cref="Popup"/> 并设 <c>ShouldConstrainToRootBounds = false</c>
/// （窗口级 popup，和 Flyout 同一路），它的层级在墨迹之上。</para>
///
/// <para><b>0.9.35：</b>窗口级 Popup 会另开一个不激活的顶层窗口，输入法拿不到 IME 上下文，
/// 弹窗里的输入框打不出中文。所以只有编辑页（要压墨迹）继续用窗口级；
/// 首页 / 试卷页改回主窗口内的普通 Popup。另外打开时把键盘焦点交给内容里的输入框，
/// 而且输入框拿着焦点时不抢 Esc / 回车 —— 那两个键属于中文输入法。</para>
///
/// <para><b>0.9.32 改动：</b>只在「编辑页」用贴图标的小窗 —— 透明遮罩（只吃掉弹窗外的点击，
/// 四周墨迹照旧看得见）+ 一张小卡片，用 Canvas 绝对定位到触发图标正下方；
/// 标题行右上角放 ✓ / ✕ 两个小圆钮，底部按钮行撤掉；灰色小字说明句自动隐藏。</para>
///
/// <para><b>0.9.32 修订：</b>用户要求「主页的设置项样式保持原来的样子不变」——
/// 首页（设置、备份、授权、新建笔记等）一律走 <b>Classic</b>：0.9.31 那套深色遮罩 +
/// 居中大卡片 + 保留说明文字 + 底部「确定 / 取消」按钮行，一个字都不删。
/// 编辑页走 <b>Compact</b>：贴图标、小窗、去说明，而且整体再缩小一圈。
/// 判定靠 <see cref="EditorModeProbe"/>（主窗口注册），调用点不用逐个改。</para>
///
/// <para><b>0.9.33：</b>编辑页工具栏那几个设置小窗（粗细 / 笔感 / 调色盘 / 设置 / 备份）
/// 打上 <see cref="QuickPanel"/>，右上角 ✓✕ 一个都不画；改动在控件变化的当下就写盘，
/// 点弹窗外或按 Esc 收起。删除、清空这类必须点「确定」才执行动作的弹窗不加这个标记，
/// 否则按钮没了就没法操作。</para>
///
/// <para><b>门面跟 ContentDialog 一样：</b>Title / Content / *ButtonText / DefaultButton /
/// XamlRoot / Resources / ShowAsync / Hide，加 Opened / Closed / Primary 等按钮事件 ——
/// 原来 41 处调用点只把 <c>new ContentDialog</c> 换成 <c>new FocusDialog</c> 就够了，
/// 0.9.32 的锚定、去说明、缩尺寸也全在这一层做，调用点不用逐个改。</para>
/// </summary>
public sealed class FocusDialog
{
    // ==================== 当前开着哪些 ====================

    private static readonly List<FocusDialog> OpenDialogs = [];

    /// <summary>还有没有弹窗开着（画布要靠它决定要不要摘掉笔输入）。</summary>
    public static bool AnyOpen => OpenDialogs.Count > 0;

    /// <summary>开着几个（自检里的断言用）。</summary>
    public static int OpenCount => OpenDialogs.Count;

    /// <summary>最上面那个（自检关窗时用）。</summary>
    public static FocusDialog? Top => OpenDialogs.Count > 0 ? OpenDialogs[^1] : null;

    /// <summary>
    /// 「现在是不是在编辑页」。主窗口构造时注册一次，弹窗开的那一刻实时问一句：
    /// 编辑页 → Compact 小窗；首页 → Classic 原样。比在 ShowEditor/ShowHome 里改静态开关
    /// 更稳（异步弹窗、切页途中弹提示都不会判错）。
    /// </summary>
    public static Func<bool>? EditorModeProbe { get; set; }

    /// <summary>
    /// 0.9.39：编辑页里带输入框的弹窗必须回主窗口（独立顶层窗口拿不到 IME，中文打不出来），
    /// 但普通 Popup 压不住墨迹合成层，所以开这类弹窗时请主窗口把墨迹层临时收起，关窗再原样放回。
    /// 主窗口构造时注册一次，true=收起 / false=恢复；支持嵌套弹窗。
    /// </summary>
    public static Action<bool>? InkVisibilityProbe { get; set; }

    /// <summary>自检 / 异常兜底：把所有还开着的弹窗全部收掉。</summary>
    public static void CloseAll()
    {
        for (var i = OpenDialogs.Count - 1; i >= 0; i--) OpenDialogs[i].Hide();
    }

    // ==================== 锚点（0.9.32） ====================

    /// <summary>最近一次按下的是哪个控件。主窗口在根 Grid 上统一记，弹窗打开时取用。</summary>
    private static FrameworkElement? AnchorHint { get; set; }

    private static long _anchorAt;

    /// <summary>显式指定锚点（工具栏图标、色点、粗细圆点这些精确入口用）。</summary>
    public static void SetAnchor(FrameworkElement? element)
    {
        AnchorHint = element;
        _anchorAt = Environment.TickCount64;
    }

    /// <summary>2.5 秒内的按下才算「这次弹窗是它触发的」，避免定时器弹窗贴到很久以前点过的图标下。</summary>
    private static FrameworkElement? TakeAnchor() =>
        AnchorHint is { } a && Environment.TickCount64 - _anchorAt < 2500 ? a : null;

    /// <summary>把「按下去的那个元素」往上找到真正该贴着的控件（按钮 / 带提示的图标）。</summary>
    public static FrameworkElement? FindAnchor(DependencyObject? start)
    {
        var node = start;
        while (node is not null)
        {
            if (node is FrameworkElement fe &&
                (node is ButtonBase || ToolTipService.GetToolTip(fe) is not null))
                return fe;

            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    /// <summary>
    /// 把所有开着的弹窗按当前窗口尺寸重新铺遮罩、重新贴一次位置。
    ///
    /// <para>XamlRoot.Changed 在「窗口被最大化」这种情形下不一定及时送到
    /// （实测：脚本最大化窗口后遮罩仍按老尺寸铺，右边留一条亮边），
    /// 所以主窗口那个 90ms 的浮层探测顺带调它一次，成本只有几个赋值。</para>
    /// </summary>
    public static void SyncHostSizes()
    {
        for (var i = 0; i < OpenDialogs.Count; i++) OpenDialogs[i].ResizeToHost();
    }

    private void ResizeToHost()
    {
        if (_watchedRoot is null) return;
        XamlRoot_Changed(_watchedRoot, default);
    }

    // ==================== 与 ContentDialog 对齐的门面 ====================

    public object? Title { get; set; }
    public object? Content { get; set; }
    /// <summary>标题下方的浅色说明句（弹窗系统 2.0）。留空则不显示。</summary>
    public string Subtitle { get; set; } = "";
    /// <summary>底部按钮行左侧的小提示文字，例如「更改即时生效并自动保存」。</summary>
    public string FooterHint { get; set; } = "";
    /// <summary>底部操作行左侧的自定义控件（例如 AI 设置里的「测试连接」按钮）。优先级高于 FooterHint。</summary>
    public FrameworkElement? FooterLeft { get; set; }
    /// <summary>强制指定标题图标（FluentIcons.ttf 码点字符）。留空按标题/按钮文字自动挑。</summary>
    public string IconGlyph { get; set; } = "";
    /// <summary>强制危险语义（红色主按钮 + 红色图标底）。留空自动按「删除 / 清空 / 彻底」判断。</summary>
    public bool? Danger { get; set; }
    public string PrimaryButtonText { get; set; } = "";
    /// <summary>主按钮文字前的 Fluent 图标字形（可选）。</summary>
    public string PrimaryButtonIcon { get; set; } = "";
    public string SecondaryButtonText { get; set; } = "";
    public string CloseButtonText { get; set; } = "";
    public ContentDialogButton DefaultButton { get; set; } = ContentDialogButton.None;
    public XamlRoot? XamlRoot { get; set; }
    public FocusDialogResources Resources { get; } = new();

    /// <summary>显式锚点。留空就取「最近按下的控件」。</summary>
    public FrameworkElement? Anchor { get; set; }

    /// <summary>设 false 可退回居中大卡片（首页那类没有触发图标的场合）。</summary>
    public bool AutoAnchor { get; set; } = true;

    /// <summary>是否自动隐藏内容里的小字号说明句。个别面板可以关掉。仅 Compact 生效。</summary>
    public bool StripExplanations { get; set; } = true;

    /// <summary>
    /// 工具栏快捷面板：Compact（编辑页）时不画右上角 ✓ / ✕，也不画次要按钮。
    /// 面板里的改动必须自己实时写盘，收起只靠「点弹窗外 / Esc」。
    /// Classic（主页）不受影响，底部按钮行照旧 —— 用户明确要求主页保持原样。
    /// </summary>
    public bool QuickPanel { get; set; }
    /// <summary>
    /// 内容是纯 ASCII 输入（如调色盘的 Hex 框）时置 true：不因 TextBox 回主窗口 Popup，
    /// 保持编辑页贴图标小窗且不收起墨迹。中文输入类弹窗不要设这个。
    /// </summary>
    public bool SkipImeTextInput { get; set; }
    /// <summary>QuickPanel 小窗标题栏状态胶囊的文字，留空为「实时生效」。</summary>
    public string CompactBadge { get; set; } = "";

    /// <summary>
    /// 单个弹窗想覆盖模式时写 true（强制小窗）/ false（强制原样大窗）。
    /// 留空 = 跟着当前页面自动判（见 <see cref="EditorModeProbe"/>）。
    /// </summary>
    public bool? Compact { get; set; }

    /// <summary>
    /// 强制用**窗口级 Popup**（<c>ShouldConstrainToRootBounds = false</c>），但仍按
    /// Classic 居中大卡排 —— 给「编辑页里需要居中大卡、又必须压住手写墨迹」的弹窗用。
    ///
    /// <para>为什么需要：Compact 小窗本来就压在墨迹之上（见类注释），但
    /// <see cref="Compact"/> 写 false 会退回主窗口内的普通 Popup —— 那个层级 **低于**
    /// InkCanvas 的墨迹合成层，弹窗会被手写横穿（页面留白面板实测：一条笔迹横着划过卡片）。</para>
    ///
    /// <para>只给内容里没有输入框的弹窗用：窗口级 Popup 拿不到 IME 上下文，带 TextBox 的
    /// 面板会打不出中文（那种情况仍走主窗口 Popup + 临时收起墨迹，见 <see cref="InkVisibilityProbe"/>）。</para>
    /// </summary>
    public bool OverInk { get; set; }

    public event EventHandler? Opened;
    public event EventHandler? Closed;
    public event EventHandler<FocusDialogButtonClickEventArgs>? PrimaryButtonClick;
    public event EventHandler<FocusDialogButtonClickEventArgs>? SecondaryButtonClick;
    public event EventHandler<FocusDialogButtonClickEventArgs>? CloseButtonClick;

    private ElementTheme _requestedTheme = ElementTheme.Default;

    /// <summary>主题。设置页在弹窗开着的时候切主题，改这个会把整个窗口一起刷。</summary>
    public ElementTheme RequestedTheme
    {
        get => _requestedTheme;
        set
        {
            _requestedTheme = value;
            if (_veil is not null)
            {
                _veil.RequestedTheme = value != ElementTheme.Default
                    ? value
                    : ThemeService.IsDark ? ElementTheme.Dark : ElementTheme.Light;
            }
            RefreshThemeColors();
        }
    }

    // ==================== 内部 ====================

    // 0.9.35：默认留在主窗口的输入上下文里，弹窗里的输入框才认得中文输入法。
    // 编辑页的 Compact 小窗要压住墨迹合成层，才需要独立窗口级 Popup —— Build() 里按模式改。
    private readonly Popup _popup = new() { ShouldConstrainToRootBounds = true };

    private readonly TaskCompletionSource<ContentDialogResult> _done =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>每用一次主题色就记一条「重刷」动作，切主题时全部重放一遍。</summary>
    private readonly List<Action> _themeAppliers = [];

    private Border? _veil;
    private Canvas? _canvas;
    private Border? _card;
    private Border? _arrow;
    private XamlRoot? _watchedRoot;
    private bool _built;
    private bool _closed;
    private bool _compact;
    private ContentDialogResult _result = ContentDialogResult.None;
    private Button? _primary;
    private Button? _secondary;
    private Button? _close;

    // 0.9.96：弹窗可拖标题栏移动、可拖右下角改大小。
    // 用户手动动过之后，窗口缩放重排就不再把卡片拉回原位/原始尺寸。
    private bool _userMoved;
    private bool _userResized;
    private double _minCardWidth = ClassicMinWidth;
    private bool _dragging;
    private bool _resizing;
    private Point _dragStart;
    private double _dragLeft, _dragTop;
    private Point _resizeStart;
    private double _resizeWidth, _resizeHeight;

    /// <summary>弹窗里第一个输入框。它拿着焦点时，Esc / Enter 要留给输入法。</summary>
    private Control? _focusEditor;

    /// <summary>0.9.39：内容里有没有可编辑输入框（决定要不要回主窗口）。</summary>
    private bool _needsTextInput;

    /// <summary>开这个弹窗时本来是不是编辑页（只有编辑页要临时收墨迹）。</summary>
    private bool _wasEditorMode;

    /// <summary>这次是不是真的收过墨迹，关窗时只还自己收的那一次。</summary>
    private bool _hidInk;

    /// <summary>
    /// 第一次定位时把锚点钉死，之后窗口放大 / 拖动重算都还贴着同一个图标。
    /// 不能每次都去取 <c>TakeAnchor()</c>：它只有 2.5 秒时效，用户开着弹窗把窗口最大化，
    /// 过期后会被判成「没有锚点」而跳回屏幕正中（0.9.32 实测踩过）。
    /// </summary>
    private FrameworkElement? _resolvedAnchor;
    private bool _anchorResolved;

    private FrameworkElement? ResolveAnchor()
    {
        if (_anchorResolved) return _resolvedAnchor;
        _anchorResolved = true;
        _resolvedAnchor = Anchor ?? (AutoAnchor ? TakeAnchor() : null);
        return _resolvedAnchor;
    }

    /// <summary>卡片本体（自检要遍历里面的控件）。</summary>
    internal FrameworkElement? Card => _card;

    /// <summary>遮罩 + 卡片整层（自检截图用）。</summary>
    internal FrameworkElement? Host => _veil;

    /// <summary>自检：是不是独立窗口级 Popup（只有编辑页的 Compact 小窗才该是 true）。</summary>
    internal bool UsesWindowPopup => !_popup.ShouldConstrainToRootBounds;

    /// <summary>自检：这次是不是贴图标小窗。试卷库必须是居中大窗，否则会锚到左栏图标跑出屏幕。</summary>
    internal bool IsCompactForTest => _compact;

    // ==================== 输入框 / 输入法（0.9.35） ====================

    /// <summary>这些控件里的 Esc / Enter 属于输入法，不能当成弹窗的「取消 / 确定」。</summary>
    private static bool IsTextEditor(object? o) => o switch
    {
        TextBox { IsReadOnly: false } => true,
        RichEditBox { IsReadOnly: false } => true,
        PasswordBox => true,
        AutoSuggestBox => true,
        NumberBox => true,
        _ => false
    };

    /// <summary>
    /// 从事件源沿视觉树往上找输入框：KeyDown 的 OriginalSource 可能是输入框内部的模板元素。
    /// </summary>
    private static bool InTextEditor(DependencyObject? start)
    {
        var node = start;
        while (node is not null)
        {
            if (IsTextEditor(node)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>自检：给一个事件源，问「这一下 Esc / Enter 该不该被弹窗拦下来」。</summary>
    internal bool KeyShortcutAllowedForTest(object? source) =>
        !InTextEditor(source as DependencyObject);

    /// <summary>找内容里第一个可编辑的输入框，弹窗打开时把键盘焦点交给它。</summary>
    private static Control? FindTextEditor(DependencyObject? node)
    {
        if (node is null) return null;

        // 0.9.39：ComboBox 模板里也藏着一个 TextBox（可编辑模式用的，平时 Collapsed）。
        // 不过滤就会把焦点交给它 —— 「点名名单」里表现为「班级」下拉框亮着边框，
        // 敲什么都进不了「班级名称」。隐藏 / 禁用的控件整支跳过。
        if (node is UIElement ue && ue.Visibility != Visibility.Visible) return null;
        if (node is Control { IsEnabled: false }) return null;
        if (IsTextEditor(node) && node is Control c) return c;

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var hit = FindTextEditor(VisualTreeHelper.GetChild(node, i));
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>
    /// 0.9.39：Build() 时内容还没进视觉树（VisualTreeHelper 数不出子节点），
    /// 所以先按常见容器的「逻辑树」走一遍，再用视觉树兜底。
    /// 只要找到一个可编辑输入框，这个弹窗就必须回主窗口，否则中文输入法接不上。
    /// </summary>
    private static bool ContainsTextEditor(object? node)
    {
        if (node is null) return false;
        if (node is UIElement hidden && hidden.Visibility != Visibility.Visible) return false;
        if (IsTextEditor(node)) return true;

        switch (node)
        {
            case Panel p:
                foreach (var child in p.Children)
                    if (ContainsTextEditor(child)) return true;
                break;
            case Border b when b.Child is not null:
                if (ContainsTextEditor(b.Child)) return true;
                break;
            case ContentControl cc when cc.Content is not null:
                if (ContainsTextEditor(cc.Content)) return true;
                break;
            case ItemsControl ic:
                foreach (var item in ic.Items)
                    if (ContainsTextEditor(item)) return true;
                break;
        }

        // 已经挂进视觉树的元素（复用同一个 Content 时）再按视觉树补一遍
        if (node is DependencyObject dep)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(dep); i++)
                if (ContainsTextEditor(VisualTreeHelper.GetChild(dep, i))) return true;
        }
        return false;
    }

    // 弹窗系统 2.0：小窗 16px 内边距、大卡 22px 内边距
    private const double DefaultWidth = 300;
    private const double DefaultMinWidth = 220;
    private const double CardPadding = 16;

    private const double ClassicWidth = 460;
    private const double ClassicMinWidth = 320;
    private const double ClassicMaxWidth = 640;
    private const double ClassicPadding = 22;

    public Task<ContentDialogResult> ShowAsync()
    {
        if (_closed) return Task.FromResult(_result);

        Services.L10n.LocalizeDialog(this);

        if (!_built)
        {
            _built = true;
            try
            {
                Build();
            }
            catch (Exception ex)
            {
                InkProbe.Log("FOCUS-DIALOG build fail " + ex.GetType().Name + " " + ex.Message);
                Close(ContentDialogResult.None, force: true);
                return _done.Task;
            }
        }

        return _done.Task;
    }

    /// <summary>
    /// 锁住「点窗外 / Esc / ✕」这三种关闭方式。
    ///
    /// <para>0.9.101：试卷分析要花几十秒和真钱，用户手一滑点到遮盖层，进度框就没了 ——
    /// 看起来像分析被打断，实际任务还在后台烧 token，再点一次就是两份并发。</para>
    ///
    /// <para>置 true 后只有 <see cref="Hide"/>（代码主动收）能关；取消按钮由调用方
    /// 自己先 Hide 再取消任务，所以这里不用给它开口子。</para>
    /// </summary>
    public bool LockOpen { get; set; }

    /// <summary>关窗。等价于 ContentDialog 的「点右上角叉 / 按 Esc」—— 结果是 None。</summary>
    public void Hide() => Close(ContentDialogResult.None, force: true);

    private void Close(ContentDialogResult result, bool force = false)
    {
        if (_closed) return;
        if (LockOpen && !force) return;   // 分析中：点外面、按 Esc、点 ✕ 全都不理
        _closed = true;
        _result = result;

        try
        {
            _popup.IsOpen = false;
            _popup.Child = null;
        }
        catch (Exception ex)
        {
            InkProbe.Log("FOCUS-DIALOG close fail " + ex.Message);
        }

        // 0.9.39：不管怎么关的（按钮 / Esc / 点窗外 / 异常兜底）都要把墨迹放回来，
        // 否则纸面上写过的字会一直不见。
        if (_hidInk)
        {
            _hidInk = false;
            try { InkVisibilityProbe?.Invoke(false); }
            catch (Exception ex) { InkProbe.Log("FOCUS-DIALOG show-ink fail " + ex.Message); }
        }

        if (_watchedRoot is not null)
        {
            _watchedRoot.Changed -= XamlRoot_Changed;
            _watchedRoot = null;
        }

        OpenDialogs.Remove(this);

        try { Closed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { InkProbe.Log("FOCUS-DIALOG closed-handler fail " + ex.Message); }

        _done.TrySetResult(result);
    }

    // ==================== 搭界面 ====================

    private void Build()
    {
        // 编辑页 → 贴图标小窗；首页 → 0.9.31 原来的居中大卡
        _wasEditorMode = Compact ?? (EditorModeProbe?.Invoke() ?? false);

        // 0.9.39 通用修复：只要弹窗里有输入框，就一律回主窗口的普通 Popup + 居中大卡。
        // 0.9.35 只改了首页（Classic）；编辑页的 Compact 小窗仍是独立顶层窗口，
        // 那个窗口拿不到 IME 上下文 —— 点名「名单管理 / 新建班级」、编辑页的重命名、
        // AI 输入等所有带 TextBox 的弹窗都打不出中文。这里按内容自动判，一次覆盖全部调用点：
        // 有输入框 → 主窗口内普通 Popup（输入法正常）；没有 → 保持 0.9.35 的两种模式。
        // 代价是普通 Popup 压不住墨迹合成层，所以编辑页要临时收起墨迹（见 InkVisibilityProbe）。
        _needsTextInput = !SkipImeTextInput && ContainsTextEditor(Content);
        _compact = _needsTextInput ? false : _wasEditorMode;

        // OverInk：布局照旧（Classic 居中大卡），但换窗口级 Popup —— 只有窗口级那层
        // 才压得住 InkCanvas 的墨迹合成层。
        _popup.ShouldConstrainToRootBounds = _needsTextInput
            ? true
            : !OverInk && !_compact;

        var root = XamlRoot;
        if (root is null)
        {
            InkProbe.Log("FOCUS-DIALOG no-xamlroot title=" + (Title?.ToString() ?? "?"));
            throw new InvalidOperationException("FocusDialog 必须先设 XamlRoot");
        }

        // 优先用根元素（Window.Content）的实测尺寸：XamlRoot.Size 在某些布局下会偏小。
        // 0.9.31 实测：Popup 的 Child 原点与根元素原点对齐，所以下面算出来的
        // 锚点坐标可以直接当 Canvas.Left / Top 用。
        var host = root.Content as FrameworkElement;
        var hostW = host?.ActualWidth ?? 0;
        var hostH = host?.ActualHeight ?? 0;
        if (hostW <= 0 || hostH <= 0) { hostW = root.Size.Width; hostH = root.Size.Height; }
        if (hostW <= 0 || hostH <= 0) { hostW = 1280; hostH = 800; }

        // 弹窗系统 2.0：大卡用深色遮罩压暗背景，编辑页小窗只轻微压暗、不模糊。
        // 不能给 null，null 的 Border 收不到指针。
        var veil = new Border
        {
            Width = hostW,
            Height = hostH
        };
        Themed(b => veil.Background = b,
            _compact ? "DialogBackdropSoft" : "DialogBackdrop",
            _compact ? Color.FromArgb(0x12, 0x17, 0x14, 0x2D) : Color.FromArgb(0x61, 0x17, 0x14, 0x2D));
        veil.RequestedTheme = _requestedTheme != ElementTheme.Default
            ? _requestedTheme
            : ThemeService.IsDark ? ElementTheme.Dark : ElementTheme.Light;

        veil.PointerPressed += Veil_PointerPressed;
        veil.KeyDown += (_, e) => HandleKey(e);
        _veil = veil;

        var canvas = new Canvas { Width = hostW, Height = hostH };
        veil.Child = canvas;
        _canvas = canvas;

        // 小尖角：一个转了 45° 的小方块，放在卡片下层，露出上半截正好指向图标。
        // 只有 Compact 才有；Classic 的居中大卡不需要，直接藏掉。
        var arrow = new Border
        {
            Width = 12,
            Height = 12,
            BorderThickness = new Thickness(1, 1, 0, 0),
            RenderTransform = new RotateTransform { Angle = 45 },
            IsHitTestVisible = false,
            Visibility = _compact ? Visibility.Visible : Visibility.Collapsed
        };
        Themed(b => arrow.Background = b, "Surface", Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
        Themed(b => arrow.BorderBrush = b, "DialogBorder", Color.FromArgb(255, 0xE4, 0xE3, 0xEC));
        _arrow = arrow;
        canvas.Children.Add(arrow);

        var minWidth = _compact
            ? DefaultMinWidth
            : Resources.Number("ContentDialogMinWidth", ClassicMinWidth);
        _minCardWidth = minWidth;

        var card = new Border
        {
            BorderThickness = new Thickness(1),
            // 编辑页工具栏浮笺：更柔和的 19px 纸面卡片；大对话框维持 22px。
            CornerRadius = new CornerRadius(_compact ? 19 : 22),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            MinWidth = minWidth,
            Padding = new Thickness(0)
        };
        _card = card;

        Themed(b => card.Background = b, "Surface", Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
        Themed(b => card.BorderBrush = b, "DialogBorder", Color.FromArgb(255, 0xE4, 0xE3, 0xEC));

        // Compact：宽度跟着内容走，忽略 0.9.31 那批 ContentDialogMin/MaxWidth
        //（那是给居中大卡写的，留着会把小窗又撑回去）。
        // Classic：按内容宽度 + 老内边距，再尊重调用点显式写的 MaxWidth。
        var contentWidth = (Content as FrameworkElement)?.Width ?? 0;
        double wanted, ceiling;
        if (_compact)
        {
            wanted = contentWidth > 0 ? contentWidth + CardPadding * 2 + 2 : DefaultWidth;
            ceiling = Math.Max(DefaultMinWidth, hostW - 16);
        }
        else
        {
            wanted = contentWidth > 0 ? contentWidth + ClassicPadding * 2 + 2 : ClassicWidth;
            ceiling = Math.Max(ClassicMinWidth,
                Math.Min(hostW - 32, Resources.Number("ContentDialogMaxWidth", ClassicMaxWidth)));
        }
        card.Width = Math.Clamp(wanted, minWidth, Math.Max(minWidth, ceiling));
        card.MaxWidth = Math.Max(card.Width, ceiling);

        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 底部操作行

        // 弹窗系统 2.0：统一头部（图标色块 + 标题 + 副标题 + 常驻关闭）与底部操作行。
        var danger = Danger ?? AutoDanger();
        var glyph = ResolveGlyph(danger);
        var header = BuildDialogHeader(danger, glyph);
        var footer = BuildDialogFooter(danger);

        if (header is not null)
        {
            Grid.SetRow(header, 0);
            body.Children.Add(header);
        }

        if (footer is not null)
        {
            Grid.SetRow(footer, 2);
            body.Children.Add(footer);
        }

        if (Content is not null)
        {
            UIElement contentUi;
            if (Content is UIElement ui)
            {
                contentUi = ui;
                // 主页（Classic）必须保留原来的说明文字，一个字都不删
                if (_compact && StripExplanations) StripHints(ui);
            }
            else
            {
                var text = new TextBlock
                {
                    Text = Content.ToString() ?? "",
                    FontSize = _compact ? 13 : 14,
                    LineHeight = _compact ? 20 : 22,
                    TextWrapping = TextWrapping.Wrap
                };
                Themed(b => text.Foreground = b, "TextPrimary",
                    Color.FromArgb(255, 0x1C, 0x1A, 0x18));
                contentUi = text;
            }

            var scroll = new ScrollViewer
            {
                Content = contentUi,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollMode = ScrollMode.Auto,
                HorizontalScrollMode = ScrollMode.Disabled,
                Margin = new Thickness(
                    _compact ? CardPadding : ClassicPadding,
                    header is not null ? 0 : (_compact ? 14 : 20),
                    _compact ? CardPadding : ClassicPadding,
                    footer is not null ? 0 : (_compact ? 14 : 20))
            };
            Grid.SetRow(scroll, 1);
            body.Children.Add(scroll);
        }

        // 0.9.96：标题栏可拖着走，右下角可拖着改大小。
        // 两者都在卡片内部，遮罩「点卡片外面关窗」的矩形判据不用改。
        if (header is not null)
        {
            header.PointerPressed += CardDrag_Pressed;
            header.PointerMoved += CardDrag_Moved;
            header.PointerReleased += CardDrag_Released;
            header.PointerCanceled += CardDrag_Released;
        }

        var grip = new Border
        {
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 2, 2),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = new TextBlock
            {
                Text = "◢",
                FontSize = 10,
                Opacity = 0.7,
                Tag = "keep",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var gripText = (TextBlock)grip.Child;
        Themed(b => gripText.Foreground = b, "TextTertiary",
            Color.FromArgb(255, 0x9C, 0x9C, 0xA9));
        grip.PointerPressed += CardResize_Pressed;
        grip.PointerMoved += CardResize_Moved;
        grip.PointerReleased += CardResize_Released;
        grip.PointerCanceled += CardResize_Released;

        var shell = new Grid();
        shell.Children.Add(body);
        shell.Children.Add(grip);
        card.Child = shell;
        canvas.Children.Add(card);

        _popup.XamlRoot = root;
        _popup.Child = veil;

        // 修复「弹窗打开闪一下」：原来先 IsOpen=true（卡片还没设 Canvas.Left/Top，
        // 停在默认 0,0 左上角），低优先级回合才 PlaceCard() 挪到中间，视觉上就是
        // 先在左上角闪一下再跳到中间。现在打开时先让遮罩透明，等下面定位完
        // （那时 ActualHeight 已是真实值，位置一次到位）再显示，全程看不到跳位。
        // Opacity=0 不影响布局与命中测试，输入框焦点照常设置。
        _watchedRoot = root;
        root.Changed += XamlRoot_Changed;
        veil.Opacity = 0;
        _popup.IsOpen = true;

        // 0.9.39：编辑页里带输入框的弹窗现在用主窗口普通 Popup，压不住墨迹合成层。
        // 开着的这一小段时间把墨迹层收起来，关窗时原样放回（见 Close）。
        if (_needsTextInput && _wasEditorMode)
        {
            try { InkVisibilityProbe?.Invoke(true); _hidInk = true; }
            catch (Exception ex) { InkProbe.Log("FOCUS-DIALOG hide-ink fail " + ex.Message); }
        }

        _watchedRoot = root;
        root.Changed += XamlRoot_Changed;

        OpenDialogs.Add(this);

        // 布局完了才定位（要读 ActualWidth/Height），并排到下一调度回合发 Opened。
        veil.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            PlaceCard();
            veil.Opacity = 1;   // 定位完成，此时再显示，消除「先闪左上角再跳中间」

            try
            {
                // 0.9.35：弹窗里只要有输入框，先把键盘焦点交给它。
                // 原来一律把焦点放在「确定」按钮上：点开「新建文件夹」直接打字，字被按钮吃掉；
                // 中文输入法一按空格选字还会把按钮点下去，窗口当场关掉，看着就像「输不了中文」。
                var editor = FindTextEditor(_card);
                _focusEditor = editor;
                if (editor is not null)
                {
                    // Keyboard 焦点才会让输入法接管；Programmatic 在 Popup 里有时只给光标。
                    if (!editor.Focus(FocusState.Keyboard))
                        editor.Focus(FocusState.Programmatic);
                    if (editor is TextBox tb && tb.Text.Length > 0) tb.SelectAll();
                }
                else
                {
                    var target = DefaultButton switch
                    {
                        ContentDialogButton.Primary => _primary,
                        ContentDialogButton.Secondary => _secondary,
                        ContentDialogButton.Close => _close,
                        _ => _close ?? _primary ?? _secondary
                    };
                    target?.Focus(FocusState.Programmatic);
                }
            }
            catch (Exception ex)
            {
                InkProbe.Log("FOCUS-DIALOG focus fail " + ex.Message);
            }

            try { Opened?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { InkProbe.Log("FOCUS-DIALOG opened fail " + ex.Message); }
        });

        InkProbe.Log($"FOCUS-DIALOG open mode={(_compact ? "compact" : "classic")} "
                     + $"title={Title?.ToString() ?? "-"} "
                     + $"host={hostW:0}x{hostH:0} cardW={card.Width:0} open={OpenDialogs.Count} "
                     + $"anchor={(Anchor?.Name ?? (TakeAnchor()?.Name) ?? "none")}");
    }

    /// <summary>点卡片外面 = 收起（返回 None）；点卡片里面不拦，按钮照样收得到。</summary>
    private void Veil_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_card is null || _veil is null) return;

        // 锁住的弹窗（试卷分析进行中）：点外面只吃掉这一下，不关窗。
        // 注意这里不能走 Hide()，那个是强关（给代码兜底用的），一调就真关了。
        if (LockOpen) { e.Handled = true; return; }

        var p = e.GetCurrentPoint(_veil).Position;
        var left = Canvas.GetLeft(_card);
        var top = Canvas.GetTop(_card);
        var inside = !double.IsNaN(left) && !double.IsNaN(top) &&
                     new Rect(left, top, _card.ActualWidth, _card.ActualHeight).Contains(p);

        if (inside) return;

        e.Handled = true;
        // 弹窗系统 2.0：首页/编辑页的大卡弹窗是真正的模态窗，点遮罩不关（避免误触丢失填写内容），
        // 只能通过右上角 ✕、底部按钮或 Esc 关闭；编辑页贴图标小窗仍保持点外面收起。
        if (_compact) Hide();
    }

    // ==================== 拖动 / 缩放（0.9.96） ====================

    private void CardDrag_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (_card is null || _veil is null) return;
        // 按在按钮（含按钮内部的图标/文字）上时不要触发拖动
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase) return;
        }

        _dragStart = e.GetCurrentPoint(_veil).Position;
        _dragLeft = Canvas.GetLeft(_card);
        _dragTop = Canvas.GetTop(_card);
        if (double.IsNaN(_dragLeft)) _dragLeft = 0;
        if (double.IsNaN(_dragTop)) _dragTop = 0;
        _dragging = true;
        (sender as UIElement)?.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void CardDrag_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || _card is null || _veil is null) return;

        var p = e.GetCurrentPoint(_veil).Position;
        ApplyCardMove(p.X - _dragStart.X, p.Y - _dragStart.Y);
        e.Handled = true;
    }

    private void ApplyCardMove(double dx, double dy)
    {
        if (_card is null || _veil is null) return;

        var maxX = Math.Max(8, _veil.Width - _card.ActualWidth - 8);
        var maxY = Math.Max(8, _veil.Height - _card.ActualHeight - 8);
        Canvas.SetLeft(_card, Math.Clamp(_dragLeft + dx, 8, maxX));
        Canvas.SetTop(_card, Math.Clamp(_dragTop + dy, 8, maxY));
        _userMoved = true;
        // 挪开之后小尖角不再指着原来的图标，藏掉比指着空气好
        if (_arrow is not null) _arrow.Visibility = Visibility.Collapsed;
    }

    private void CardDrag_Released(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
    }

    private void CardResize_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (_card is null || _veil is null) return;

        _resizeStart = e.GetCurrentPoint(_veil).Position;
        _resizeWidth = _card.ActualWidth;
        _resizeHeight = _card.ActualHeight;
        _resizing = true;
        (sender as UIElement)?.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void CardResize_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizing || _card is null || _veil is null) return;

        var p = e.GetCurrentPoint(_veil).Position;
        ApplyCardResize(p.X - _resizeStart.X, p.Y - _resizeStart.Y);
        e.Handled = true;
    }

    private void ApplyCardResize(double dx, double dy)
    {
        if (_card is null || _veil is null) return;

        var left = Canvas.GetLeft(_card);
        var top = Canvas.GetTop(_card);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;
        var maxW = Math.Max(_minCardWidth, _veil.Width - left - 8);
        var maxH = Math.Max(160, _veil.Height - top - 8);
        _card.Width = Math.Clamp(_resizeWidth + dx, _minCardWidth, maxW);
        _card.Height = Math.Clamp(_resizeHeight + dy, 160, maxH);
        _card.MaxHeight = _card.Height;
        _userResized = true;
    }

    // ---- 自检入口：跳过真实指针命中，直接验「拖完之后位置尺寸对不对、会不会被重排冲掉」 ----

    internal string CardRectForTest() => _card is null
        ? "none"
        : $"{Canvas.GetLeft(_card):0},{Canvas.GetTop(_card):0},{_card.ActualWidth:0},{_card.ActualHeight:0}";

    internal void MoveCardForTest(double dx, double dy)
    {
        if (_card is null) return;
        _dragLeft = Canvas.GetLeft(_card);
        _dragTop = Canvas.GetTop(_card);
        if (double.IsNaN(_dragLeft)) _dragLeft = 0;
        if (double.IsNaN(_dragTop)) _dragTop = 0;
        ApplyCardMove(dx, dy);
    }

    internal void ResizeCardForTest(double dx, double dy)
    {
        if (_card is null) return;
        _resizeWidth = _card.ActualWidth;
        _resizeHeight = _card.ActualHeight;
        ApplyCardResize(dx, dy);
    }

    private void CardResize_Released(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizing) return;
        _resizing = false;
        (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
    }

    /// <summary>
    /// 把卡片贴到锚点正下方。锚点在根元素的视觉树里，坐标用
    /// <c>TransformToVisual(root.Content)</c> 换算 —— 和 Popup Child 的原点一致（0.9.31 已验）。
    /// </summary>
    private void PlaceCard()
    {
        if (_card is null || _canvas is null || _veil is null || _watchedRoot is null) return;

        var hostW = _veil.Width;
        var hostH = _veil.Height;
        if (hostW <= 0 || hostH <= 0) return;

        var w = _card.Width > 0 ? _card.Width : _card.ActualWidth;
        if (w <= 0) w = _compact ? DefaultWidth : ClassicWidth;

        // Classic（主页）：0.9.31 的老样子 —— 居中、不要小尖角、不贴任何图标。
        if (!_compact)
        {
            var h = _card.ActualHeight > 40 ? _card.ActualHeight : Math.Min(hostH - 48, 560);
            double left, top;
            if (_userMoved)
            {
                var savedLeft = Canvas.GetLeft(_card);
                var savedTop = Canvas.GetTop(_card);
                left = double.IsNaN(savedLeft) ? 16 : Math.Clamp(savedLeft, 8, Math.Max(8, hostW - w - 8));
                top = double.IsNaN(savedTop) ? 16 : Math.Clamp(savedTop, 8, Math.Max(8, hostH - h - 8));
            }
            else
            {
                left = Math.Max(16, (hostW - w) / 2);
                top = Math.Max(16, (hostH - h) / 2);
            }
            Canvas.SetLeft(_card, left);
            Canvas.SetTop(_card, top);
            if (!_userResized) _card.MaxHeight = Math.Max(180, hostH - top - 16);
            if (_arrow is not null) _arrow.Visibility = Visibility.Collapsed;
            return;
        }

        var anchor = ResolveAnchor();
        var host = _watchedRoot.Content as FrameworkElement;
        double x, y, cx;

        if (anchor is not null && host is not null && anchor.ActualWidth > 0)
        {
            try
            {
                var origin = anchor.TransformToVisual(host).TransformPoint(new Point(0, 0));
                cx = origin.X + anchor.ActualWidth / 2;
                x = cx - w / 2;
                y = origin.Y + anchor.ActualHeight + 8;
            }
            catch
            {
                cx = hostW / 2;
                x = cx - w / 2;
                y = 24;
            }
        }
        else
        {
            cx = hostW / 2;
            x = cx - w / 2;
            y = 24;
        }

        if (_userMoved)
        {
            var savedLeft = Canvas.GetLeft(_card);
            var savedTop = Canvas.GetTop(_card);
            if (!double.IsNaN(savedLeft)) x = Math.Clamp(savedLeft, 8, Math.Max(8, hostW - w - 8));
            if (!double.IsNaN(savedTop)) y = Math.Clamp(savedTop, 8, Math.Max(8, hostH - 120));
        }
        else
        {
            x = Math.Clamp(x, 8, Math.Max(8, hostW - w - 8));
            // 贴近底部时把卡片翻到图标上方，别让下沿被窗口裁掉
            if (y > hostH - 120) y = Math.Max(8, hostH - 120);
        }

        Canvas.SetLeft(_card, x);
        Canvas.SetTop(_card, y);
        if (!_userResized) _card.MaxHeight = Math.Max(150, hostH - y - 12);

        if (_arrow is not null)
        {
            if (_userMoved)
            {
                _arrow.Visibility = Visibility.Collapsed;
            }
            else
            {
                var ax = Math.Clamp(cx - x - 7, 14, Math.Max(14, w - 28));
                Canvas.SetLeft(_arrow, x + ax);
                Canvas.SetTop(_arrow, y - 7);
                // 从下方翻上来时尖角不要朝上指着空白处
                _arrow.Visibility = y > 40 && anchor is not null
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
    }

    // ==================== 弹窗系统 2.0：头部 / 底部 / 图标 ====================

    private Button? _headerClose;

    private static FontFamily IconFontFamily() =>
        Application.Current.Resources["IconFont"] as FontFamily
        ?? new FontFamily("Segoe Fluent Icons");

    /// <summary>主按钮是「删除 / 清空 / 彻底」这类动作时自动按危险语义绘制。</summary>
    private bool AutoDanger()
    {
        var p = PrimaryButtonText ?? "";
        return p.Contains("删除", StringComparison.Ordinal)
               || p.Contains("清空", StringComparison.Ordinal)
               || p.Contains("彻底", StringComparison.Ordinal);
    }

    /// <summary>按标题 / 主按钮文字挑一个 Fluent 图标字形。</summary>
    private string ResolveGlyph(bool danger)
    {
        if (!string.IsNullOrEmpty(IconGlyph)) return IconGlyph;
        var t = (Title?.ToString() ?? "") + " " + (PrimaryButtonText ?? "");
        if (danger) return "\uF34D";                                   // delete
        if (t.Contains("新建", StringComparison.Ordinal) || t.Contains("创建", StringComparison.Ordinal))
            return "\uF56F";                                           // note_add
        if (t.Contains("重命名", StringComparison.Ordinal) || t.Contains("改校区", StringComparison.Ordinal)
            || t.Contains("编辑", StringComparison.Ordinal))
            return "\uF3DE";                                           // edit
        if (t.Contains("标签", StringComparison.Ordinal)) return "\uF77D";   // tag
        if (t.Contains("文件夹", StringComparison.Ordinal)) return "\uF419"; // folder
        if (t.Contains("封面", StringComparison.Ordinal) || t.Contains("图片", StringComparison.Ordinal))
            return "\uF489";                                           // image
        if (t.Contains("设置", StringComparison.Ordinal) && !t.Contains("AI", StringComparison.Ordinal))
            return "\uF6AA";                                           // settings
        if (t.Contains("备份", StringComparison.Ordinal) || t.Contains("还原", StringComparison.Ordinal)
            || t.Contains("更新", StringComparison.Ordinal) || t.Contains("下载", StringComparison.Ordinal)
            || t.Contains("导出", StringComparison.Ordinal) || t.Contains("导入", StringComparison.Ordinal))
            return "\uF151";                                           // arrow_download
        if (t.Contains("AI", StringComparison.Ordinal) || t.Contains("解题", StringComparison.Ordinal)
            || t.Contains("分析", StringComparison.Ordinal) || t.Contains("报告", StringComparison.Ordinal)
            || t.Contains("讲评", StringComparison.Ordinal))
            return "\uEE38";                                           // wand
        if (t.Contains("调色", StringComparison.Ordinal) || t.Contains("笔感", StringComparison.Ordinal)
            || t.Contains("粗细", StringComparison.Ordinal))
            return "\uF593";                                           // paint_brush
        if (t.Contains("留白", StringComparison.Ordinal) || t.Contains("页面", StringComparison.Ordinal))
            return "\uE8BE";                                           // panel_right
        if (t.Contains("授权", StringComparison.Ordinal) || t.Contains("试用", StringComparison.Ordinal)
            || t.Contains("买断", StringComparison.Ordinal))
            return "\uF28E";                                           // checkbox_checked
        if (t.Contains("检查更新", StringComparison.Ordinal) || t.Contains("发现新版本", StringComparison.Ordinal))
            return "\uF151";
        return "\uE558";                                               // document_text
    }

    private Border BuildLivePill(string text = "实时生效")
    {
        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        Themed(b => dot.Fill = b, "OkSoftText", Color.FromArgb(255, 0x28, 0x7B, 0x57));
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Themed(b => label.Foreground = b, "OkSoftText", Color.FromArgb(255, 0x28, 0x7B, 0x57));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        row.Children.Add(dot);
        row.Children.Add(label);
        var pill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = row
        };
        Themed(b => pill.Background = b, "OkSoftBg", Color.FromArgb(255, 0xEA, 0xF6, 0xF0));
        return pill;
    }

    private Button MakeIconButton(string name, double size, double glyphSize, double radius)
    {
        var glyph = new FontIcon
        {
            Glyph = "\uF36A",
            FontFamily = IconFontFamily(),
            FontSize = glyphSize
        };
        var button = new Button
        {
            Width = size,
            Height = size,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(radius),
            Content = glyph,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            UseSystemFocusVisuals = false,
            Style = ThemeService.Find("DialogActionButton") as Style
        };
        void Apply()
        {
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var fg = Brush("TextSecondary", Color.FromArgb(255, 0x58, 0x5D, 0x6B));
            button.Foreground = fg;
            glyph.Foreground = fg;
        }
        Apply();
        _themeAppliers.Add(Apply);
        button.PointerEntered += (_, _) =>
        {
            button.Background = Brush("HoverBg", Color.FromArgb(255, 0xF1, 0xF2, 0xF2));
        };
        button.PointerExited += (_, _) => Apply();
        button.PointerCaptureLost += (_, _) => Apply();
        ToolTipService.SetToolTip(button, name);
        AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>统一的弹窗头部：大卡 = 图标色块 + 标题 + 副标题 + 关闭；小窗 = 标题 + 实时生效 + 关闭。</summary>
    private Grid? BuildDialogHeader(bool danger, string glyph)
    {
        if (_compact)
        {
            if (Title is null) return null;
            var compact = new Grid
            {
                Margin = new Thickness(CardPadding, 14, 10, 8),
                ColumnSpacing = 8
            };
            compact.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            FrameworkElement titleUi;
            if (Title is FrameworkElement fe)
            {
                titleUi = fe;
            }
            else
            {
                var titleBlock = new TextBlock
                {
                    Text = Title.ToString() ?? "",
                    // 「纸间浮笺」标题：紧凑工具栏小窗统一宋体大标题，正文仍用无衬线字体。
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("SimSun"),
                    FontSize = 19,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Themed(b => titleBlock.Foreground = b, "TextPrimary", Color.FromArgb(255, 0x1B, 0x1D, 0x24));
                titleUi = titleBlock;
            }
            Grid.SetColumn(titleUi, 0);
            compact.Children.Add(titleUi);

            if (QuickPanel)
            {
                var pill = BuildLivePill(string.IsNullOrEmpty(CompactBadge) ? "实时生效" : CompactBadge);
                Grid.SetColumn(pill, 1);
                compact.Children.Add(pill);
            }

            var close = MakeIconButton("关闭", 28, 12, 8);
            close.Click += (_, _) => InvokeClose();
            Grid.SetColumn(close, 2);
            compact.Children.Add(close);
            _headerClose = close;
            _close = close;
            return compact;
        }

        if (Title is null && string.IsNullOrEmpty(Subtitle)) return null;

        var header = new Grid
        {
            Margin = new Thickness(ClassicPadding, 20, 14, 12),
            ColumnSpacing = 12
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tile = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(11),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new FontIcon
            {
                Glyph = glyph,
                FontFamily = IconFontFamily(),
                FontSize = 19,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var icon = (FontIcon)tile.Child;
        if (danger)
        {
            Themed(b => tile.Background = b, "DangerSoftBg", Color.FromArgb(255, 0xFB, 0xED, 0xEA));
            Themed(b => icon.Foreground = b, "DangerSoftText", Color.FromArgb(255, 0xA9, 0x32, 0x26));
        }
        else
        {
            Themed(b => tile.Background = b, "AccentSoft", Color.FromArgb(255, 0xEE, 0xEC, 0xFD));
            Themed(b => icon.Foreground = b, "AccentDeep", Color.FromArgb(255, 0x4B, 0x40, 0xD6));
        }
        Grid.SetColumn(tile, 0);
        header.Children.Add(tile);

        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 0) };
        if (Title is FrameworkElement titleFe)
        {
            titles.Children.Add(titleFe);
        }
        else
        {
            var titleBlock = new TextBlock
            {
                Text = Title?.ToString() ?? "",
                FontSize = 17,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 24
            };
            Themed(b => titleBlock.Foreground = b, "TextPrimary", Color.FromArgb(255, 0x1B, 0x1D, 0x24));
            titles.Children.Add(titleBlock);
        }
        if (!string.IsNullOrEmpty(Subtitle))
        {
            var subtitle = new TextBlock
            {
                Text = Subtitle,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            };
            Themed(b => subtitle.Foreground = b, "TextTertiary", Color.FromArgb(255, 0x6B, 0x6E, 0x77));
            titles.Children.Add(subtitle);
        }
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        var closeBtn = MakeIconButton("关闭", 32, 14, 9);
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        closeBtn.Margin = new Thickness(0, -4, 0, 0);
        closeBtn.Click += (_, _) => InvokeClose();
        Grid.SetColumn(closeBtn, 2);
        header.Children.Add(closeBtn);
        _headerClose = closeBtn;
        return header;
    }

    private Button MakeActionButton(string text, string kind, bool danger, double height)
    {
        var labelBlock = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center
        };
        FrameworkElement content = labelBlock;
        FontIcon? iconBlock = null;
        if (kind == "primary" && !string.IsNullOrEmpty(PrimaryButtonIcon))
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center
            };
            iconBlock = new FontIcon
            {
                Glyph = PrimaryButtonIcon,
                FontFamily = IconFontFamily(),
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(iconBlock);
            row.Children.Add(labelBlock);
            content = row;
        }
        var button = new Button
        {
            Content = content,
            Height = height,
            MinWidth = kind == "primary" ? 96 : (kind == "secondary" ? 80 : 64),
            Padding = new Thickness(18, 0, 18, 0),
            CornerRadius = new CornerRadius(10),
            FontSize = 13.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            UseSystemFocusVisuals = false,
            // 用自定义模板挡掉系统默认样式的 PointerOver 灰底覆盖：
            // 否则白字压在系统灰底上，看着像「按钮变灰、看不清名字」。
            Style = ThemeService.Find("DialogActionButton") as Style
        };

        void Apply()
        {
            if (kind == "primary")
            {
                button.Background = danger
                    ? Brush("DangerButton", Color.FromArgb(255, 0xC0, 0x39, 0x2B))
                    : Brush("Accent", Color.FromArgb(255, 0x62, 0x56, 0xE8));
                button.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                button.BorderThickness = new Thickness(0);
            }
            else if (kind == "secondary")
            {
                button.Background = Brush("Surface", Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
                button.Foreground = Brush("TextPrimary", Color.FromArgb(255, 0x1B, 0x1D, 0x24));
                button.BorderBrush = Brush("DialogInputBorder", Color.FromArgb(255, 0xD9, 0xD8, 0xE5));
                button.BorderThickness = new Thickness(1);
            }
            else
            {
                button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                button.Foreground = Brush("TextSecondary", Color.FromArgb(255, 0x58, 0x5D, 0x6B));
                button.BorderThickness = new Thickness(0);
            }
            labelBlock.Foreground = button.Foreground;
            if (iconBlock is not null) iconBlock.Foreground = button.Foreground;
            button.Opacity = 1;
        }
        Apply();
        _themeAppliers.Add(Apply);
        button.PointerEntered += (_, _) =>
        {
            if (kind == "primary")
            {
                if (danger) button.Background = Brush("DangerButtonHover", Color.FromArgb(255, 0xA8, 0x32, 0x26));
                else button.Opacity = 0.9;
            }
            else
            {
                button.Background = Brush("HoverBg", Color.FromArgb(255, 0xF1, 0xF2, 0xF2));
            }
        };
        button.PointerExited += (_, _) => Apply();
        button.PointerCaptureLost += (_, _) => Apply();
        AutomationProperties.SetName(button, text);
        return button;
    }

    /// <summary>统一的底部操作行：左侧可放提示，右侧按主 / 次 / 关闭排按钮。</summary>
    private Border? BuildDialogFooter(bool danger)
    {
        if (_compact && QuickPanel)
        {
            if (string.IsNullOrEmpty(FooterHint)) return null;
            var tip = new TextBlock
            {
                Text = FooterHint,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            };
            Themed(b => tip.Foreground = b, "TextTertiary", Color.FromArgb(255, 0x6B, 0x6E, 0x77));
            var slim = new Border
            {
                Padding = new Thickness(16, 10, 16, 11),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = tip
            };
            Themed(b => slim.BorderBrush = b, "DialogBorder", Color.FromArgb(255, 0xE4, 0xE3, 0xEC));
            return slim;
        }

        var hasPrimary = !string.IsNullOrEmpty(PrimaryButtonText);
        var hasSecondary = !string.IsNullOrEmpty(SecondaryButtonText);
        var addClose = !_compact || !string.IsNullOrEmpty(CloseButtonText) || (!hasPrimary && !hasSecondary);

        if (!hasPrimary && !hasSecondary && !addClose) return null;

        var height = _compact ? 36 : 40;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (addClose)
        {
            var closeText = string.IsNullOrEmpty(CloseButtonText) ? "关闭" : CloseButtonText;
            _close = MakeActionButton(closeText, "ghost", false, height);
            _close.Click += (_, _) => InvokeClose();
            row.Children.Add(_close);
        }

        if (hasSecondary)
        {
            _secondary = MakeActionButton(SecondaryButtonText, "secondary", false, height);
            _secondary.Click += (_, _) => InvokeSecondary();
            row.Children.Add(_secondary);
        }

        if (hasPrimary)
        {
            _primary = MakeActionButton(PrimaryButtonText, "primary", danger, height);
            _primary.Click += (_, _) => InvokePrimary();
            row.Children.Add(_primary);
        }

        var layout = new Grid { ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (FooterLeft is not null)
        {
            FooterLeft.HorizontalAlignment = HorizontalAlignment.Left;
            FooterLeft.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(FooterLeft, 0);
            layout.Children.Add(FooterLeft);
        }
        else if (!string.IsNullOrEmpty(FooterHint))
        {
            var hint = new TextBlock
            {
                Text = FooterHint,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = _compact ? 180 : 300
            };
            Themed(b => hint.Foreground = b, "TextTertiary", Color.FromArgb(255, 0x6B, 0x6E, 0x77));
            Grid.SetColumn(hint, 0);
            layout.Children.Add(hint);
        }
        Grid.SetColumn(row, 1);
        layout.Children.Add(row);

        var footer = new Border
        {
            Padding = _compact ? new Thickness(16, 10, 16, 10) : new Thickness(22, 14, 22, 14),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = layout
        };
        Themed(b => footer.Background = b, "DialogFooterBg", Color.FromArgb(255, 0xF7, 0xF7, 0xFB));
        Themed(b => footer.BorderBrush = b, "DialogBorder", Color.FromArgb(255, 0xE4, 0xE3, 0xEC));
        return footer;
    }

    /// <summary>
    /// 隐藏面板里的「解释性小字」：字号 ≤12.5、长度 ≥20、含中文的灰色说明句。
    /// 短标签（「压感 50%」「保留份数」「4.0」）和数字都不动，标了 Tag="keep" 的也不动。
    /// 这样 41 处弹窗不必逐个改文字，设置页 / 备份 / 笔感 / 调色盘一次全清干净。
    /// </summary>
    private static void StripHints(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);

        // 说明句一律用「次要 / 更淡」的文字色，标签和数字用主文字色或没设前景。
        // 按画刷引用区分就不会误删「打包间隔（分钟）」「保留份数」这类必要标签。
        var tertiary = ThemeService.Find("TextTertiary") as Brush;
        var secondary = ThemeService.Find("TextSecondary") as Brush;

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node)) continue;

            try
            {
                Walk(node);
            }
            catch (Exception ex)
            {
                InkProbe.Log("FOCUS-DIALOG strip-skip " + ex.GetType().Name);
            }
        }

        void Walk(DependencyObject node)
        {
            if (node is TextBlock tb &&
                tb.FontSize <= 12.5 &&
                (tb.Text?.Length ?? 0) >= 6 &&
                !string.Equals(tb.Tag as string, "keep", StringComparison.Ordinal) &&
                (ReferenceEquals(tb.Foreground, tertiary) ||
                 ReferenceEquals(tb.Foreground, secondary)) &&
                HasChinese(tb.Text))
            {
                tb.Visibility = Visibility.Collapsed;
            }

            // 复选框 / 单选按钮里「实时笔锋（写字时就看得到）」这类括号解释也删掉，
            // 只留短标签。按钮、输入框里的文字一个字都不动。
            if (node is CheckBox or RadioButton)
            {
                var cc = (ContentControl)node;
                // 两种写法都要照顾：直接给字符串，或者塞一个 TextBlock（笔感面板就是后者）
                if (cc.Content is string label)
                    cc.Content = CutParen(label);
                else if (cc.Content is TextBlock labelBlock)
                    labelBlock.Text = CutParen(labelBlock.Text);
            }

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                stack.Push(VisualTreeHelper.GetChild(node, i));

            // 未加载的控件在视觉树里可能还没展开，按常见容器属性再走一遍
            switch (node)
            {
                case ScrollViewer sv when sv.Content is DependencyObject d: stack.Push(d); break;
                case ContentControl cc when cc.Content is DependencyObject d: stack.Push(d); break;
                case Border b when b.Child is DependencyObject d: stack.Push(d); break;
                case Panel p:
                    foreach (var child in p.Children) stack.Push(child);
                    break;
            }
        }
    }

    /// <summary>去掉「（……）」这类跟在标签后面的解释，只留短标签本身。</summary>
    private static string CutParen(string label)
    {
        var a = label.IndexOf('（');
        var b = label.IndexOf('(');
        var cut = a < 0 ? b : b < 0 ? a : Math.Min(a, b);
        return cut > 0 ? label[..cut].TrimEnd() : label;
    }

    private static bool HasChinese(string? s)
    {
        if (s is null) return false;
        foreach (var c in s)
            if (c is >= '\u4e00' and <= '\u9fff') return true;
        return false;
    }

    /// <summary>窗口尺寸变了（最大化 / 还原 / 拖边），重铺遮罩、重贴卡片。</summary>
    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_veil is null || _canvas is null) return;

        var host = sender.Content as FrameworkElement;
        var w = host?.ActualWidth ?? 0;
        var h = host?.ActualHeight ?? 0;
        if (w <= 0) w = sender.Size.Width;
        if (h <= 0) h = sender.Size.Height;
        if (w <= 0 || h <= 0) return;

        _veil.Width = w;
        _veil.Height = h;
        _canvas.Width = w;
        _canvas.Height = h;
        if (_card is not null)
        {
            var min = _compact
                ? DefaultMinWidth
                : Resources.Number("ContentDialogMinWidth", ClassicMinWidth);
            _card.Width = Math.Clamp(_card.Width, min, Math.Max(min, w - 16));
        }
        PlaceCard();
    }

    /// <summary>
    /// 自检用：等价于点一下某个按钮（不经过鼠标命中，只验「点完之后结果对不对」）。
    /// 鼠标能不能点到由 Popup 的结构保证，那是另一回事。
    /// </summary>
    internal void ClickForTest(ContentDialogButton which)
    {
        switch (which)
        {
            case ContentDialogButton.Primary: InvokePrimary(); break;
            case ContentDialogButton.Secondary: InvokeSecondary(); break;
            case ContentDialogButton.Close: InvokeClose(); break;
        }
    }

    private void InvokePrimary()
    {
        var args = new FocusDialogButtonClickEventArgs();
        try { PrimaryButtonClick?.Invoke(this, args); }
        catch (Exception ex) { InkProbe.Log("FOCUS-DIALOG primary fail " + ex.Message); }

        if (!args.Cancel) Close(ContentDialogResult.Primary);
    }

    private void InvokeSecondary()
    {
        var args = new FocusDialogButtonClickEventArgs();
        try { SecondaryButtonClick?.Invoke(this, args); }
        catch (Exception ex) { InkProbe.Log("FOCUS-DIALOG secondary fail " + ex.Message); }

        if (!args.Cancel) Close(ContentDialogResult.Secondary);
    }

    private void InvokeClose()
    {
        var args = new FocusDialogButtonClickEventArgs();
        try { CloseButtonClick?.Invoke(this, args); }
        catch (Exception ex) { InkProbe.Log("FOCUS-DIALOG close-btn fail " + ex.Message); }

        if (!args.Cancel) Close(ContentDialogResult.None);
    }

    /// <summary>键盘：Esc 关窗、回车走默认按钮。</summary>
    internal void HandleKey(KeyRoutedEventArgs e)
    {
        // 0.9.35：焦点在输入框里时，Esc / Enter 是输入法的键（取消候选词、拼音串上屏）。
        // 原来在这里直接收窗 / 触发「确定」，汉字还没上屏对话框就没了 —— 中文永远输不进去。
        // 要取消就点「取消」或点弹窗外；这两个键一律还给输入框和输入法。
        if (InTextEditor(e.OriginalSource as DependencyObject)
            || _focusEditor is { FocusState: not FocusState.Unfocused }) return;

        switch (e.Key)
        {
            case VirtualKey.Escape:
                Close(ContentDialogResult.None);
                e.Handled = true;
                break;

            case VirtualKey.Enter:
                switch (DefaultButton)
                {
                    case ContentDialogButton.Primary when _primary is not null:
                        InvokePrimary();
                        e.Handled = true;
                        break;
                    case ContentDialogButton.Close when _close is not null:
                        Close(ContentDialogResult.None);
                        e.Handled = true;
                        break;
                }
                break;
        }
    }

    // ==================== 主题色 ====================

    /// <summary>
    /// 上一次用它取过一次颜色，同时记下「怎么再刷一次」——
    /// <c>ThemeService</c> 切主题时换的是它自己缓存里的 Brush 对象，
    /// 已经赋给控件的旧 Brush 不会自己变，只能重放一遍赋值。
    /// </summary>
    private void Themed(Action<Brush> apply, string key, Color fallback)
    {
        void Run() => apply(Brush(key, fallback));
        Run();
        _themeAppliers.Add(Run);
    }

    private void RefreshThemeColors()
    {
        for (var i = 0; i < _themeAppliers.Count; i++)
        {
            try { _themeAppliers[i](); }
            catch { /* 单条刷不上不影响别的 */ }
        }
    }

    private static Brush Brush(string key, Color fallback)
    {
        var brush = ThemeService.Find(key) as Brush;
        return brush is null || brush is SolidColorBrush { Color.A: 0 }
            ? new SolidColorBrush(fallback)
            : brush;
    }
}

/// <summary>
/// 快捷面板的「改动实时保存」节流器（0.9.33）。
///
/// <para>拖滑杆、拖调色方阵时每一帧都会变一次值，若每帧都写一次设置文件会拖慢手写笔。
/// 这里把「落盘」合并成停手 150ms 后的一次；内存里的值由面板自己同步改，预览照样实时刷新。
/// 关窗时调 <see cref="Flush"/> 补最后一次，保证收起后一定已经写进文件。</para>
/// </summary>
internal sealed class ChangeThrottle
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Action _apply;
    private bool _pending;
    private bool _disposed;

    public ChangeThrottle(Action apply)
    {
        _apply = apply;
        _timer.Tick += (_, _) => Flush();
    }

    /// <summary>记一次改动。连续调用会一直往后推，停手 150ms 后落盘。</summary>
    public void Signal()
    {
        if (_disposed) return;
        _pending = true;
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>把还没落盘的最后一次改动补上（关窗、切页面时调用）。</summary>
    public void Flush()
    {
        _timer.Stop();
        if (!_pending || _disposed) return;
        _pending = false;
        _apply();
    }

    /// <summary>面板销毁后不再触发落盘。</summary>
    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
    }
}
