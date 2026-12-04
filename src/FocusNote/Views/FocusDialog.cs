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

    /// <summary>取一个正的数值，取不到就用兜底值。</summary>
    internal double Number(string key, double fallback) =>
        _map.TryGetValue(key, out var v) && v is double d && d > 0 ? d : fallback;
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
    public string PrimaryButtonText { get; set; } = "";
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
    /// 单个弹窗想覆盖模式时写 true（强制小窗）/ false（强制原样大窗）。
    /// 留空 = 跟着当前页面自动判（见 <see cref="EditorModeProbe"/>）。
    /// </summary>
    public bool? Compact { get; set; }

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

    // Compact：0.9.32 修订后整体再缩一圈（原来 320 / 240 / 17）
    private const double DefaultWidth = 250;
    private const double DefaultMinWidth = 180;
    private const double CardPadding = 11;

    // Classic：0.9.31 的老样子，主页弹窗照这个来
    private const double ClassicWidth = 420;
    private const double ClassicMinWidth = 320;
    private const double ClassicMaxWidth = 640;
    private const double ClassicPadding = 24;

    public Task<ContentDialogResult> ShowAsync()
    {
        if (_closed) return Task.FromResult(_result);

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
        _needsTextInput = ContainsTextEditor(Content);
        _compact = _needsTextInput ? false : _wasEditorMode;
        _popup.ShouldConstrainToRootBounds = !_compact || _needsTextInput;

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

        // Compact 用透明遮罩：只吃掉弹窗外的点击，四周的手写照旧看得见。
        // Classic 恢复 0.9.31 的深色遮罩（主页没有墨迹，压暗一层更像原来的对话框）。
        // 不能给 null，null 的 Border 收不到指针。
        var veil = new Border
        {
            Width = hostW,
            Height = hostH,
            Background = new SolidColorBrush(_compact
                ? Color.FromArgb(0, 0, 0, 0)
                : Color.FromArgb(0x66, 0x1B, 0x18, 0x2E))
        };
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
        Themed(b => arrow.Background = b, "Surface", Color.FromArgb(255, 0xFA, 0xFA, 0xFC));
        Themed(b => arrow.BorderBrush = b, "Divider", Color.FromArgb(255, 0xDD, 0xDD, 0xE4));
        _arrow = arrow;
        canvas.Children.Add(arrow);

        var padding = _compact ? CardPadding : ClassicPadding;
        var minWidth = _compact
            ? DefaultMinWidth
            : Resources.Number("ContentDialogMinWidth", ClassicMinWidth);
        _minCardWidth = minWidth;

        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(_compact ? 12 : 16),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            MinWidth = minWidth,
            Padding = new Thickness(padding, _compact ? 10 : 20, padding, _compact ? 10 : 18)
        };
        _card = card;

        Themed(b => card.Background = b, "Surface", Color.FromArgb(255, 0xFA, 0xFA, 0xFC));
        Themed(b => card.BorderBrush = b, "Divider", Color.FromArgb(255, 0xDD, 0xDD, 0xE4));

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
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // Classic 底部按钮行

        // 标题行：左边标题，右上角 ✓ / 次要动作 / ✕
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement? titleUi = null;
        if (Title is not null)
        {
            if (Title is FrameworkElement fe)
            {
                titleUi = fe;
            }
            else
            {
                var titleBlock = new TextBlock
                {
                    Text = Title.ToString() ?? "",
                    FontSize = _compact ? 13.5 : 20,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = _compact ? new Thickness(0, 0, 6, 0) : new Thickness(0, 0, 10, 16)
                };
                Themed(b => titleBlock.Foreground = b, "TextPrimary",
                    Color.FromArgb(255, 0x1C, 0x1A, 0x18));
                titleUi = titleBlock;
            }
            Grid.SetColumn(titleUi, 0);
            header.Children.Add(titleUi);
        }

        // Compact：普通弹窗右上角 ✓ / ✕；工具栏快捷面板一个按钮都不要。
        // Classic：底部一整行「确定 / 取消」文字按钮，主页样式保持原样。
        FrameworkElement? buttons = _compact && !QuickPanel ? BuildButtons() : null;
        if (buttons is not null)
        {
            Grid.SetColumn(buttons, 1);
            header.Children.Add(buttons);
        }

        if (titleUi is not null || buttons is not null)
        {
            Grid.SetRow(header, 0);
            body.Children.Add(header);
        }

        if (!_compact)
        {
            var classicButtons = BuildClassicButtons();
            if (classicButtons is not null)
            {
                Grid.SetRow(classicButtons, 2);
                classicButtons.Margin = new Thickness(0, 20, 0, 0);
                body.Children.Add(classicButtons);
            }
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
                Margin = new Thickness(0,
                    titleUi is not null || buttons is not null ? (_compact ? 8 : 12) : 0, 0, 0)
            };
            Grid.SetRow(scroll, 1);
            body.Children.Add(scroll);
        }

        // 0.9.96：标题栏可拖着走，右下角可拖着改大小。
        // 两者都在卡片内部，遮罩「点卡片外面关窗」的矩形判据不用改。
        header.PointerPressed += CardDrag_Pressed;
        header.PointerMoved += CardDrag_Moved;
        header.PointerReleased += CardDrag_Released;
        header.PointerCanceled += CardDrag_Released;

        var grip = new Border
        {
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 2, 2),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = new TextBlock
            {
                Text = "◢",
                FontSize = 12,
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
        Hide();
    }

    // ==================== 拖动 / 缩放（0.9.96） ====================

    private void CardDrag_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (_card is null || _veil is null || e.OriginalSource is ButtonBase) return;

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

    /// <summary>右上角：✓ 主按钮、可选的次要动作、✕ 关闭。底部按钮行不再有。</summary>
    private StackPanel? BuildButtons()
    {
        var hasPrimary = !string.IsNullOrEmpty(PrimaryButtonText);
        var hasSecondary = !string.IsNullOrEmpty(SecondaryButtonText);
        // 始终给一枚 ✕：触屏上不能只靠 Esc，也不能让「只有一个确定按钮」的弹窗关不掉。
        // 注意：LockOpen 时这枚按钮**要留着** —— 它是「取消」，是用户中断长任务的唯一出口；
        // 拦的是点窗外和 Esc 这两种误触。
        const bool hasClose = true;

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        // 主按钮文字太长（例如「前往 Microsoft Store 买断」）时，✓ 旁边补一行小字，
        // 免得用户不知道那个勾到底会做什么；短文字就靠 ToolTip / 无障碍名。
        if (hasPrimary && PrimaryButtonText.Length > 6)
        {
            var label = new TextBlock
            {
                Text = PrimaryButtonText,
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 110,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Tag = "keep"
            };
            Themed(b => label.Foreground = b, "TextSecondary",
                Color.FromArgb(255, 0x6E, 0x6A, 0x64));
            row.Children.Add(label);
        }

        if (hasPrimary)
        {
            _primary = MakeRoundButton("✓", PrimaryButtonText);
            _primary.Click += (_, _) => InvokePrimary();
            row.Children.Add(_primary);
        }

        if (hasSecondary)
        {
            _secondary = new Button
            {
                Content = SecondaryButtonText,
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 10.5,
                CornerRadius = new CornerRadius(13),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(_secondary, SecondaryButtonText);
            _secondary.Click += (_, _) => InvokeSecondary();
            row.Children.Add(_secondary);
        }

        // 只有一个按钮时也补一枚 ✕，保证随时能收起
        if (hasClose || !hasPrimary)
        {
            _close = MakeRoundButton("✕", CloseButtonText.Length > 0 ? CloseButtonText : "关闭");
            _close.Click += (_, _) => InvokeClose();
            row.Children.Add(_close);
        }

        return row.Children.Count > 0 ? row : null;
    }

    /// <summary>
    /// Classic（主页）底部按钮行：0.9.31 那套「确定 / 取消」文字按钮，
    /// 主按钮用品牌紫，尺寸和位置都跟原来的 ContentDialog 一致。
    /// </summary>
    private StackPanel? BuildClassicButtons()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        Button Make(string text, bool primary)
        {
            var b = new Button
            {
                Content = text,
                MinWidth = primary ? 120 : 90,
                Height = 36,
                FontSize = 13,
                CornerRadius = new CornerRadius(8),
                UseSystemFocusVisuals = false
            };
            if (primary)
            {
                Themed(brush => b.Background = brush, "Accent", Color.FromArgb(255, 0x62, 0x56, 0xE8));
                b.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
                b.BorderThickness = new Thickness(0);
            }
            AutomationProperties.SetName(b, text);
            return b;
        }

        if (!string.IsNullOrEmpty(PrimaryButtonText))
        {
            _primary = Make(PrimaryButtonText, true);
            _primary.Click += (_, _) => InvokePrimary();
            row.Children.Add(_primary);
        }

        if (!string.IsNullOrEmpty(SecondaryButtonText))
        {
            _secondary = Make(SecondaryButtonText, false);
            _secondary.Click += (_, _) => InvokeSecondary();
            row.Children.Add(_secondary);
        }

        // 哪怕一个按钮都没写，也给一枚「关闭」，免得弹窗关不掉
        var closeText = string.IsNullOrEmpty(CloseButtonText) ? "关闭" : CloseButtonText;
        _close = Make(closeText, false);
        _close.Click += (_, _) => InvokeClose();
        row.Children.Add(_close);

        return row;
    }

    private static Button MakeRoundButton(string glyph, string name)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = glyph,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = "keep"
            },
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(13),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            UseSystemFocusVisuals = false
        };
        ToolTipService.SetToolTip(button, name);
        AutomationProperties.SetName(button, name);
        return button;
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
