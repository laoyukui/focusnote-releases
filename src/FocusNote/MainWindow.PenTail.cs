using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace FocusNote;

/// <summary>
/// 笔尾橡皮：Surface Pen 倒过来直接擦美化后的文字，不用切工具。
///
/// ---- 为什么绕了这么大一圈（三次失败，别再试）----
///
/// | 试过的做法 | 结果 |
/// |---|---|
/// | <c>SetWindowSubclass</c> 挂顶层 HWND + <c>WM_POINTER</c> | 一条消息都收不到 |
/// | 顶层 + <c>EnumChildWindows</c> 全挂（5 个，含 InputSiteWindowClass） | 仍然一条都没有 |
/// | XAML 指针路由 <c>page.Frame</c>（handledEventsToo） | 书写期间一条都没有；只有橡皮工具下才有 |
///
/// 三条全空只有一个解释：<b>笔尾被 InkPresenter 整个吃掉了</b>。输入在墨水线程内部就闭环，
/// 连 <c>StrokesErased</c> 都不往外发（没擦到笔迹时）。所以只要开着
/// <c>IsEraserInputEnabled</c>，上层永远拿不到笔尾的位置——不管挂在哪一层。
///
/// 唯一可行的路是「别让它吃」：把 <c>IsEraserInputEnabled</c> 关掉
/// （见 <c>ConfigurePresenter</c>），笔尾就成了 InkPresenter **不处理**的输入，
/// 跟普通指针一样进 XAML 路由——那里 <c>Properties.IsEraser</c> 就是要的标记。
/// 这条等价性实测过：<c>InputProcessingConfiguration.Mode = None</c>（同样是「不处理」）时，
/// 合成笔立刻从 XAML 路由漏出来（<c>PENTAIL down ... ok=True</c>）。
///
/// 代价：系统的笔尾擦除没了，笔迹也得自己擦。正好工具栏橡皮早就是程序接管的，
/// 直接复用 <c>BeginErase / EraseAlong / EndErase</c>——判定一致、撤销一致、手感一致。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>笔尾手势进行中（按下到抬手之间）。</summary>
    private bool _penTailErasing;

    /// <summary>正在擦的笔尾手势的 pointerId；0 表示没有笔尾手势在进行。</summary>
    private uint _penTailPointerId;

    /// <summary>诊断：笔尖 / 笔尾各记一次「XAML 到底有没有收到」，不刷屏。</summary>
    private bool _penTailLoggedTip;
    private bool _penTailLoggedEraser;

    /// <summary>上一次笔尾手势结束的时刻。</summary>
    private long _penTailEraseEndAt;

    /// <summary>下一次 StrokesCollected 可能是笔尾误画出来的墨迹，需要丢掉。</summary>
    private bool _penTailGulpNext;

    /// <summary>
    /// 只有「笔的输入被墨水层接管」时才由这里接管擦除。
    ///
    /// <para><b>0.9.66 改过一次判断口径</b>：以前这里排除了直尺、图片、形状三种工具，
    /// 理由写的是「那些路径笔是普通指针，XAML 能收到，已经有自己的处理」——
    /// 但「有处理」的是**笔尖**（画形状、拖图、贴胶带），笔尾在那些路径上一条擦除逻辑都没有。
    /// 用户看到的就是「选了别的工具，倒转笔身擦不掉，非得先切回笔」。现在改成：
    /// 除了橡皮工具（自己就是擦，别双份），其余工具一律允许笔尾接管。</para>
    ///
    /// <para>同理不能要求 <see cref="_canvasInputEnabled"/>：套索、图片工具下这个标志
    /// 本来就是 false（见 SyncCanvasInput 的 custom 判定），而这恰恰是最需要用笔尾的时候。</para>
    /// </summary>
    private bool PenTailActive =>
        _active is not null
        && !_canvasHostBlocked          // 模态弹窗盖着时不能擦（笔会写进弹窗底下）
        && !HasOpenContentDialog()      // 对话框同理
        // 1.8.14：不再因为计算器 / 点名开着就停掉笔尾。
        // 1.8.13 起这两块面板是紧贴自身区域的窗口级 Popup，只压在各自那一块上，
        // 其余画布照常可写；笔尾在面板外应该同样能擦。笔落在面板上时指针属于
        // 那个 Popup 窗口，本来也不会走到画布的擦除逻辑。
        && Services.LicenseGate.CanEdit
        && _tool != ToolKind.Eraser     // 橡皮工具自己就在擦，别擦两份
        && ThumbPanel.Visibility != Visibility.Visible;

    /// <summary>
    /// 自检开关：<c>FOCUSNOTE_PENTAIL_FAKE=1</c> 时把笔尖也当笔尾处理。
    ///
    /// 存在的原因很具体：合成笔注入（<c>tools/pentail_probe.py</c>）伪造不出
    /// <c>PEN_FLAG_ERASER</c>——系统是按「输入设备」而不是报文位来认笔尾的。
    /// 没有这个开关，开发机上就验不了「拿到位置 → 换算页内坐标 → 擦字 → 合成一步撤销」
    /// 这条链，只能每改一次就麻烦用户拿笔试一次。正常启动永远为 false。
    /// </summary>
    private static readonly bool PenTailFake =
        Environment.GetEnvironmentVariable("FOCUSNOTE_PENTAIL_FAKE") == "1";

    /// <summary>
    /// XAML 指针路由里发现这一下是笔尾。返回 true 表示已经接管这次手势，
    /// 调用方不要再按「正在书写」处理（否则擦除途中页面会跟着自动滚动）。
    /// </summary>
    private bool PenTailPointerDown(PageView page,
                                    Windows.Foundation.Point view, uint pointerId, bool isEraser,
                                    string why = "")
    {
        // 诊断：每种落笔各记一次，用户一测就能从日志看出 XAML 有没有收到笔尾
        if (isEraser && !_penTailLoggedEraser)
        {
            _penTailLoggedEraser = true;
            Services.InkProbe.Log($"PENTAIL sees eraser at=({view.X:F0},{view.Y:F0}) "
                                  + $"active={PenTailActive} why={why}");
        }
        else if (!isEraser && !_penTailLoggedTip)
        {
            _penTailLoggedTip = true;
            Services.InkProbe.Log("PENTAIL sees pen tip");
        }

        if (!isEraser && !PenTailFake) return false;
        if (pointerId == 0) return false;

        // 同一根指针可能被两层看到：套索层先接管一次，page.Frame 的 handledEventsToo
        // 紧接着又看到一遍。已经在擦就直接认下，绝不能再 EndPenTailGesture 重开一轮
        // （那样会把这一擦的撤销记录拆成两段，还会闪一下）。
        if (_penTailPointerId == pointerId) return true;

        if (!PenTailActive) return false;

        // 上一轮没收到抬手的（笔被系统收走 / 切页），先收尾再开新的
        if (_penTailPointerId != 0) EndPenTailGesture();

        _penTailPointerId = pointerId;

        // 手势期间把墨水处理关成 None：笔尾理论上已经不被 InkPresenter 处理了，
        // 但万一某个驱动仍把它当普通笔尖，这里能保证画不出线来（抬手恢复）。
        EnterPenTailMode(page, page.Ink?.InkPresenter);

        // textsOnly 必须是 false：系统擦除已经关掉了（IsEraserInputEnabled = false），
        // 笔迹和文字都归我们擦。
        _penTailErasing = BeginErase(view, pointerId, textsOnly: false);

        Services.InkProbe.Log($"PENTAIL down view=({view.X:F0},{view.Y:F0}) id={pointerId} ok={_penTailErasing}");
        return true;
    }

    /// <summary>
    /// 笔尾守卫：「笔当普通指针」的工具入口（套索 / 胶带 / 图片 / 形状 / 直尺）在拿到指针的
    /// 第一时间问一句。返回 true 表示这一下是笔尾、已经接管，调用方立刻 return，
    /// 绝不能接着去画套索 / 拖图 / 画形状。
    ///
    /// <para>为什么每个入口都得问一遍：WinUI 只有冒泡的 PointerPressed，没有隧道事件。
    /// 页面里子元素（套索层）比 page.Frame 先拿到指针，Frame 上那一道拦不住它。</para>
    /// </summary>
    private bool PenTailTakeOver(PageView page, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Pen) return false;

        var pt = e.GetCurrentPoint(Viewport);
        if (!pt.Properties.IsEraser && !PenTailFake) return false;

        return PenTailPointerDown(page, pt.Position, e.Pointer.PointerId, pt.Properties.IsEraser,
                                  "guard:" + _tool);
    }

    /// <summary>笔尾移动：两个事件点之间插值补擦，划快了也不漏。</summary>
    private void PenTailPointerMove(Windows.Foundation.Point view)
    {
        if (!_penTailErasing) return;
        EraseAlong(view);
    }

    /// <summary>笔尾抬手（或指针被系统收走）：这一次手势删掉的东西合成一步撤销。</summary>
    private void EndPenTailGesture()
    {
        if (_penTailPointerId != 0)
        {
            _penTailPointerId = 0;
            _penTailEraseEndAt = Environment.TickCount64;
            _penTailGulpNext = true;
        }

        LeavePenTailMode();

        if (!_penTailErasing) return;
        _penTailErasing = false;

        // 0.9.66：笔尾现在在任何工具下都能擦，所以擦掉的可能正是套索框着的东西
        // （图形画完即选中、直接在套索工具下擦）。框子留着会指向已经不在页面上的笔迹，
        // 下一按「删除」就去删一堆不存在的笔画。擦完就收掉选中。
        var removedSomething = _eraseStrokes.Count > 0 || _eraseTexts.Count > 0;

        // 复用橡皮那套收尾：一次手势的全部删除合成一步撤销
        EndErase();

        if (removedSomething && _lassoOwner is not null) ClearLasso();

        Services.InkProbe.Log("PENTAIL up");
    }

    /// <summary>
    /// 笔尾手势期间不该有系统墨迹进来。真进来了就说明 eraser 被当成笔尖在画线，
    /// 那是绝对不能留的——当场丢掉，并留证据到日志。
    /// </summary>
    private bool GulpPenTailInk(Microsoft.UI.Xaml.Controls.InkStrokeContainer container,
                               IReadOnlyList<Windows.UI.Input.Inking.InkStroke> strokes)
    {
        if (strokes.Count == 0) return false;
        if (!_penTailGulpNext) return false;

        // 只认「刚刚结束的那一次笔尾手势」带进来的第一批墨迹。
        // 一次性 + 短窗口，是为了绝不错吞用户擦完紧接着写下的笔画。
        _penTailGulpNext = false;
        if (Environment.TickCount64 - _penTailEraseEndAt > 250) return false;

        Services.InkProbe.Log($"PENTAIL eraser drew strokes={strokes.Count} → 丢弃");

        foreach (var s in strokes) s.Selected = true;
        container.DeleteSelected();
        return true;
    }

    // ================= 自检 =================

    /// <summary>
    /// 自检（<c>--open-title X --pentail-probe</c>）：逐个工具核对「笔尾能不能接管」。
    ///
    /// <para>只改内存里的 <c>_tool</c>，不写笔记、不切 UI，跑在哪个库上都安全。
    /// 期望：写字类 / 套索 / 图片 / 形状 / 胶带 / 激光 全部 on，橡皮 off（它自己就在擦）。</para>
    /// </summary>
    public void PenTailProbeForTest()
    {
        if (_active is null)
        {
            Services.InkProbe.Log("PENTAIL-PROBE no session");
            return;
        }

        var saved = _tool;
        var ok = true;
        var parts = new List<string>();

        ToolKind[] shouldTakeOver =
        [
            ToolKind.Pen, ToolKind.Calligraphy, ToolKind.Ballpoint, ToolKind.Highlighter,
            ToolKind.Laser, ToolKind.Lasso, ToolKind.Image, ToolKind.Shape, ToolKind.Tape
        ];

        foreach (var t in shouldTakeOver)
        {
            _tool = t;
            var on = PenTailActive;
            parts.Add($"{t}={(on ? "on" : "OFF")}");
            if (!on) ok = false;
        }

        _tool = ToolKind.Eraser;
        var eraserOn = PenTailActive;
        parts.Add($"Eraser={(eraserOn ? "ON" : "off")}");
        if (eraserOn) ok = false;

        _tool = saved;

        Services.InkProbe.Log($"PENTAIL-PROBE {(ok ? "PASS" : "FAIL")} " + string.Join(" ", parts));
    }

    // ================= UnprocessedInput 通道（留着，但实测不触发） =================

    /// <summary>已订阅过的 presenter（ConfigurePresenter 会被反复调用，不能重复挂）。</summary>
    private readonly HashSet<InkPresenter> _penTailWired = [];

    /// <summary>诊断：UnprocessedInput 收到的第一条，只记一次。</summary>
    private bool _penTailLoggedUnproc;

    /// <summary>手势期间被临时改成 None 的 presenter。</summary>
    private InkPresenter? _penTailPresenter;
    private InkInputProcessingMode _penTailSavedMode;
    private bool _penTailModeSaved;

    /// <summary>手势期间临时改过模式的那一页。抬手后由它重新算一遍「接不接笔」。</summary>
    private PageView? _penTailPage;

    /// <summary>
    /// 实测结论：<b>WinUI 3 桌面应用里 InkPresenter.UnprocessedInput 一条都不触发</b>
    /// （0.7.4 实测：Mode=None 也不触发，输入直接走 XAML 路由——它依赖 UWP 的 CoreWindow）。
    ///
    /// 之所以不删：它是「InkPresenter 不处理的输入」的官方出口，万一某个 WinAppSDK
    /// 版本补上了，这条通道立刻能用，而且和 XAML 路由共用同一套处理，
    /// 由 <see cref="_penTailPointerId"/> 去重，不会重复擦。
    /// </summary>
    private void WirePenTailUnprocessed(PageView page, InkCanvas ink, InkPresenter presenter)
    {
        if (!_penTailWired.Add(presenter)) return;

        var un = presenter.UnprocessedInput;

        un.PointerPressed += (_, e) => OnPenTailUnprocessed(ink, presenter, e, PenTailStage.Down);
        un.PointerMoved += (_, e) => OnPenTailUnprocessed(ink, presenter, e, PenTailStage.Move);
        un.PointerReleased += (_, e) => OnPenTailUnprocessed(ink, presenter, e, PenTailStage.Up);
        un.PointerLost += (_, e) => OnPenTailUnprocessed(ink, presenter, e, PenTailStage.Up);
    }

    private enum PenTailStage { Down, Move, Up }

    private void OnPenTailUnprocessed(InkCanvas ink, InkPresenter presenter,
                                      Windows.UI.Core.PointerEventArgs e, PenTailStage stage)
    {
        var pt = e.CurrentPoint;
        var isEraser = pt.Properties.IsEraser;

        if (!_penTailLoggedUnproc)
        {
            _penTailLoggedUnproc = true;
            Services.InkProbe.Log(
                $"PENTAIL unproc first stage={stage} eraser={isEraser} "
                + $"at=({pt.Position.X:F0},{pt.Position.Y:F0}) id={pt.PointerId}");
        }

        if (!isEraser) return;
        e.Handled = true;

        if (stage == PenTailStage.Up)
        {
            EndPenTailGesture();
            return;
        }

        if (!PenTailActive) return;

        // 页内坐标（相对这个 InkCanvas）→ Viewport 坐标
        Windows.Foundation.Point view;
        try
        {
            view = ink.TransformToVisual(Viewport).TransformPoint(pt.Position);
        }
        catch
        {
            return;   // 还没布局，这一下丢掉
        }

        if (_penTailPointerId == 0)
        {
            _penTailPointerId = pt.PointerId == 0 ? 1u : pt.PointerId;

            // 这条通道不经过页面，拿不到 PageView —— 传 null，抬手只还原模式，
            // 不额外跑 ApplyPenInputTo（实测这条通道在 WinUI 3 里根本不触发）。
            EnterPenTailMode(null, presenter);
            _penTailErasing = BeginErase(view, _penTailPointerId, textsOnly: false);
            Services.InkProbe.Log(
                $"PENTAIL unproc down view=({view.X:F0},{view.Y:F0}) ok={_penTailErasing}");
        }
        else
        {
            EraseAlong(view);
        }
    }

    private void EnterPenTailMode(PageView? page, InkPresenter? presenter)
    {
        if (_penTailModeSaved || presenter is null) return;

        try
        {
            _penTailModeSaved = true;
            _penTailPresenter = presenter;
            _penTailPage = page;
            _penTailSavedMode = presenter.InputProcessingConfiguration.Mode;
            presenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.None;
        }
        catch
        {
            _penTailModeSaved = false;
            _penTailPresenter = null;
            _penTailPage = null;
        }
    }

    private void LeavePenTailMode()
    {
        if (!_penTailModeSaved) return;

        _penTailModeSaved = false;
        var presenter = _penTailPresenter;
        var page = _penTailPage;
        _penTailPresenter = null;
        _penTailPage = null;

        try
        {
            // 先原样还回去（这是这一层自己的状态），再让工具状态统一裁决一次。
            //
            // ⚠️ 老代码在这里「保存的是 None 就按 Inking 恢复」，在套索 / 图片 / 形状工具下
            // 等于擦完一次就把这一页的笔塞回墨迹层：接着画套索收不到指针、图形画不出来，
            // 用户只好切回笔再切回来——这正是「必须切回笔才能用笔尾」的另一半原因。
            if (presenter is not null)
                presenter.InputProcessingConfiguration.Mode = _penTailSavedMode;
        }
        catch
        {
            // presenter 所在页可能已经被回收，交给下面的 ApplyPenInputTo 兜底
        }

        // 由工具 / 直尺 / 只读 / 缩放框这些真实状态重新算一遍接不接笔。
        // 别在这里猜 Inking 还是 None —— 猜错就会出上面那种「擦一次工具就废」。
        if (page is not null) ApplyPenInputTo(page);
    }
}
