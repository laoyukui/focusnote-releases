using System.Runtime.InteropServices;
using System.Text;
using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;
using InkPresenter = Microsoft.UI.Xaml.Controls.InkPresenter;

namespace FocusNote;

/// <summary>
/// 一笔成型：三种笔写完**停住不动**一会儿就当场变成标准形状（直线、圆/椭圆、
/// 矩形、三角形），不用等抬笔；变形后还能拖四角改大小。
/// 1.2.7：钢笔走自绘预览直接换轮廓；书法笔/圆珠笔靠 StrokeContinued 的
/// GetIntermediatePoints().Count 判停顿（心跳不计为移动），确认后提前提交湿墨。
///
/// <para>
/// ---- 为什么停顿时这么判（两个通道都实测过，别改回去）----
/// </para>
///
/// <para>
/// 1. <b>湿笔迹读不到</b>：笔没抬起来时，<c>StrokeContainer</c> 里一笔都没有
///    （<c>tools/hold_probe.py</c> 实测：抬手前 HOLDPROBE 一直 strokes=0）。
///    1.2.7 起不再因此放弃：钢笔走自绘引擎，预览本来就是自己画的，按住确认后
///    直接换成理想轮廓；书法笔/圆珠笔则在确认时瞬时摘笔让系统交出湿墨再替换。
/// </para>
///
/// <para>
/// 2. <b>但墨水线程自己的事件能用</b>：<c>InkPresenter.StrokeInput</c> 的
///    StrokeStarted / StrokeContinued / StrokeEnded 是照常触发的，而且
///    <b>笔按住不动期间不会再有 StrokeContinued</b>（实测按住 1.2 秒 → 事件间隔 1094ms）。
///    于是「最后一次新点到现在的时长」就是「笔按住了多久」，这正是需要的停顿判据。
/// </para>
///
/// <para>
/// 3. <b>停顿是「意图确认」，不是「实时预览」</b>：用户按住不动时就说明这一笔是图形，
///    松手立刻变形。好处是连续写字（笔一直在动）永远不会被误变。
/// </para>
///
/// ---- 缩放框为什么能吃到笔 ----
///
/// <para>
/// 四角圆点是独立于墨迹层的 XAML 元素，压在墨迹之上且可命中。
/// 笔按在圆点上时指针目标是圆点，<c>InkPresenter</c> 收不到这一下——
/// 所以笔既能拖手柄，也不会因此在纸上多出一笔。按在圆点以外的纸上照常写字。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>按住不动多久算「确认要变形状」。</summary>
    private const int SnapHoldMs = 600;

    /// <summary>
    /// 按住判定时容忍的轻微抖动（页面 DIP）。手写笔停在玻璃上时坐标仍会有几像素抖动；
    /// 以前 0.8 DIP 的移动门槛会被它反复刷新，导致按住再久也凑不满停顿。
    /// </summary>
    private const double SnapHoldSlop = 6.0;

    /// <summary>松手后多久没有新笔才算「确认」，保底路径用（毫秒）。</summary>
    private const int SnapWaitMs = 600;

    /// <summary>这段时间内已经写了两笔以上 = 正在写字，不猜形状（毫秒）。</summary>
    private const int SnapWritingMs = 1200;

    /// <summary>
    /// 0.9.58：真机笔按住时仍会送压力/倾斜心跳，事件间隔判据被它刷成很小的值，
    /// 600ms 停顿永远凑不满。改用「XAML 抽稀后的真实笔尖坐标是否还在变」判停顿，
    /// 心跳不改坐标 → 免疫。这是按住当下能变形的关键。
    /// </summary>
    private long _snapPenLastMoveAt;
    private Point _snapHoldAnchor;
    private bool _snapHoldAnchorSet;

    /// <summary>
    /// 1.2.7：书法笔 / 圆珠笔走系统湿墨，真机笔按住时每 5ms 送一次「心跳」
    /// StrokeContinued，eventGap 永远是 0；而 CurrentPoint / GetIntermediatePoints()[0]
    /// 在 WinUI3 桌面又抛 0x80004021，三条坐标通道全废（见 18:41 的 ink.log：
    /// cont=443 / penPts=0 / cursorPts=1）。唯一还活着的是 GetIntermediatePoints().Count：
    /// 笔停住时恒为 1，笔在动时才 >1。用它当「笔还在动」的代理时钟。
    /// </summary>
    private long _snapLastMidMoveAt;
    private int _snapLastMidCount;
    private const int SnapMidMoveCount = 3;

    /// <summary>这一笔有没有真的读到过 Count>1（没读到就不敢用 mid 判据，防误变）。</summary>
    private bool _snapMidSignalUsable;

    /// <summary>平台连 Count 都不给读时，整笔别再每 5ms 抛一次异常。</summary>
    private bool _snapMidReadFailed;

    /// <summary>mid 判据没有坐标佐证，门槛比真实笔尖通道更严一点，防慢写被误判成停顿。</summary>
    private const int SnapMidHoldMs = 900;

    /// <summary>缩放框放着不动多久自动消失。</summary>
    private const int SnapHandleIdleMs = 6000;

    /// <summary>变形后允许缩到的最小边长（DIP）。</summary>
    private const double SnapMinSize = 24;

    /// <summary>一笔成型总开关（设置里可关）。</summary>
    private bool _snapOn = true;

    // ---- 停顿检测 ----
    private readonly HashSet<InkPresenter> _snapWired = [];
    private DispatcherTimer? _snapHoldTimer;
    private bool _snapTimerOnUi;
    private long _snapLastPointAt;
    /// <summary>落笔时刻，用于保底路径的「按住时长」兜底判据（不被 Continued 刷新）。</summary>
    private long _snapStrokeStartAt;
    private long _cursorLastMoveAt;
    private volatile bool _snapStrokeActive;
    private volatile bool _snapHoldConfirmed;
    /// <summary>这一笔已经「按住确认」过，抬笔这一帧直接变形，不依赖 StrokeEnded 通知。</summary>
    private volatile bool _snapHoldLatched;
    /// <summary>
    /// 0.9.58：这一笔是否「停顿过」的粘滞标志。实时路径确认后即使被抬笔补点清掉
    /// _snapHoldConfirmed，这个标志仍保留，供保底路径区分「画完停一下」和「随手一划」。
    /// </summary>
    private volatile bool _snapEverHeld;
    private int _snapContinuedCount;
    private bool _snapPending;
    private long _snapPendingAt;
    private PageView? _snapStrokePage;

    // ---- 每笔一条的诊断（真机定位用，写完即丢，不影响性能）----
    private int _snapDiagContinued;
    private int _snapDiagHoldTicks;

    // ---- 保底路径：松手后等一会儿再认 ----
    private readonly List<long> _recentStrokeAt = [];
    private DispatcherTimer? _snapWaitTimer;
    private (PageView Page, InkContainer Box, InkStroke Stroke, int Index, string? LayerId)? _snapWait;

    // ---- 实时变形（按住不动、笔不抬直接变）----
    // 平台限制：湿笔迹读不到、没有公开 API 能移除它，所以书写的墨迹始终由系统画，
    // 这一层一个像素都不碰（0.9.5 试图藏掉湿墨自己画，真机翻车，见 SelfDraw.cs）。
    // 0.9.6 起几何来自 page.Frame 上的 XAML PointerMoved（handledEventsToo:true）：
    // 那是真正的笔尖坐标；GetCursorPos 光标轮询只留作兜底（真机笔尖不驱动光标）。
    // 停顿由 StrokeInput 的「多久没有新点」驱动，按住确认后在墨迹之上铺覆盖层，
    // 抬笔瞬间由 TrySnapStroke 换成真笔迹并同帧撤掉覆盖。
    private readonly List<long> _liveStrokeStarts = [];
    private readonly List<Point> _livePenPts = [];
    // 1.2.3：一笔之内只算一次视口→页内变换。原来每个 PointerMoved 都要
    // TransformToVisual 遍历一次可视化树，和自绘引擎每点重算坐标一样是发滞主因。
    private Microsoft.UI.Xaml.Media.GeneralTransform? _snapPenTransform;
    // 0.9.7：墨水线程 StrokeContinued 的 GetIntermediatePoints() 里带笔尖坐标。
    // 真机笔尖不走 XAML 指针、也不带动系统光标，这是唯一还活着的实时坐标通道。
    private readonly List<Point> _inkThreadPts = [];
    private readonly object _inkThreadLock = new();
    private bool _liveTried;
    private bool _liveOverlayOn;
    private Canvas? _liveOverlayHost;
    private PageView? _liveOverlayPage;
    private SnapShape? _liveOverlayShape;

    // ---- 1.2.7：钢笔自绘引擎「按住即变」----
    // 自绘预览本来就是程序自己画的，不需要纸色遮盖 / 强制提交湿墨：
    // 按住确认后把预览 Path 换成理想轮廓，抬笔直接提交这个形状。
    private SnapShape? _selfDrawMorphShape;
    private PageView? _selfDrawMorphPage;
    private Point _selfDrawMorphAnchor;
    private Microsoft.UI.Xaml.Shapes.Polyline? _selfDrawMorphLine;

    // ---- 0.9.7：拿不到实时坐标时，让系统提前把这一笔交出来 ----
    private bool _snapForceCommit;
    private PageView? _snapForceCommitPage;
    private long _snapForceCommitAt;

    // ---- 缩放框 ----
    private PageView? _snapPage;
    private SnapShape? _snapShape;
    private List<InkStroke> _snapInk = [];
    private int _snapPageIndex;
    private string? _snapLayerId;
    private Polygon? _snapFrame;
    private Polygon? _snapPreview;
    private readonly Canvas?[] _snapDots = new Canvas?[4];
    private readonly Ellipse?[] _snapDotVisuals = new Ellipse?[4];
    private readonly TextBlock?[] _snapAngleLabels = new TextBlock?[3];
    private Canvas? _snapAngleLayer;
    private Canvas? _snapRotateHost;
    private Ellipse? _snapRotateVisual;
    private Line? _snapRotateLine;
    private Border? _snapToolBar;
    private TextBlock? _snapToolLabel;
    private FontIcon? _snapRotateGlyph;
    private bool _snapBarPressed;
    private DispatcherTimer? _snapIdleTimer;
    // 套索圈中直线转来的端点手柄不自动消失：选中态要一直留着，直到点空白 / 换工具。
    private bool _snapIdleAutoHide = true;
    private bool _snapDrag;
    private int _snapDragCorner;
    private Rect _snapDragStart;
    private SnapShape? _snapDragShape;
    private Point _snapDragOrigin;
    private uint _snapDragPointer;
    /// <summary>
    /// 0.9.58：被 Snap 端点手柄消费的指针 id。图形工具下视口是 handledEventsToo，
    /// 按在端点上的 down/move/up 都会冒到 OnViewport*，靠这个 id 全程排除，别误画新形状。
    /// 抬手时才清（不是拖动的每一帧），因为 _snapDrag 在 host 的 released 里会先被清掉。
    /// </summary>
    private uint _snapConsumedPointer = uint.MaxValue;

    // ---- 直线端点拖动（对齐参考样：直线只有两个端点圆圈，拖端点改长度角度）----
    private bool _snapLineMode;
    private Point _snapDragLinePoint;
    // 0=未吸附 1=垂直 2=水平 3=竖直。带回滞：已经吸住的轴要退出得超过更大角度，
    // 避免指针停在 7° 临界线附近时对齐线来回跳。
    private int _snapLineAlign;
    // 直线端点拖动中：直接用墨迹的 PointTransform 实时做「绕固定端点旋转 + 缩放」，
    // 原笔迹跟着手走（不再留一条旧位置的黑线 + 细虚线预览）。
    private bool _snapLiveLine;
    // 按住选中的直线本体拖动 = 整条平移（手指 / 笔 / 鼠标都行）
    private bool _snapMoveMode;
    private Point _snapMoveDelta;

    // ---- 三角形顶点拖动 / 矩形拖角 / 三角形、矩形旋转 ----
    private bool _snapVertexMode;
    private bool _snapRotateMode;
    private Point _snapDragTargetPoint;
    private double _snapRotateStartAngle;
    private Point _snapRotateCenter;
    private double _snapDragRotateDelta;
    private int _snapRotateMoves;

    // ---- 1.2.11：直线调整时的虚线辅助线 ----
    // 拖端点时若接近水平 / 竖直 / 与页面另一条直线垂直，就把端点吸附到精确对齐，
    // 并画一条虚线 + 文字标签告诉用户「现在是水平 / 竖直 / 垂直」。
    private const double SnapGuideTolDeg = 7.0;   // 角度容差：7° 内认为对齐
    private const double SnapGuideHoldDeg = 10.5; // 已吸住后要超过这个角才脱开（回滞，防抖动）
    private Canvas? _snapGuideLayer;
    private readonly List<Line> _snapGuideLines = [];
    private TextBlock? _snapGuideLabel;
    // 按下端点手柄时一次性收集页面上其它直线（排除正在调的这一笔），拖动时只读不查墨迹。
    private readonly List<(Point A, Point B)> _snapRefLines = [];

    /// <summary>当前状态够不够格变形：开关开着、工具是三支笔、没在接管、没在自检。</summary>
    private bool SnapArmed =>
        _snapOn
        && _active is not null
        && _tool is ToolKind.Pen or ToolKind.Calligraphy or ToolKind.Ballpoint
        && !RulerTakeover
        && !_suppressUndo
        && Services.LicenseGate.CanEdit;
    // 0.9.28：自绘引擎摘笔后 InkPresenter 的 StrokeInput 整条不触发，
    // 但「松手 0.6 秒后认形状」这条保底路径不依赖那些事件，
    // 由 CommitFreehand 手动排一次，所以这里不放 ProgramInkTakeover。

    // ==================== 停顿检测 ====================

    /// <summary>给一个墨迹层挂上笔画事件。ConfigurePresenter 会反复调，按 presenter 去重。</summary>
    private void WireSnapInk(InkPresenter presenter, PageView page)
    {
        var input = presenter.StrokeInput;
        InkProbe.Log($"SNAP wire try dup={_snapWired.Contains(presenter)} input={(input is null ? "null" : "ok")}");

        // ⚠️ 只有拿到 StrokeInput 才算订阅成功。早期 ConfigurePresenter 可能在 presenter
        // 还没加载时跑过一次，那时 StrokeInput 是 null——若此时就放进 _snapWired，
        // 后面永远订阅不上，功能会整条静默失效（这正是 0.9.0「没反应」的现场）。
        if (input is null) return;
        if (!_snapWired.Add(presenter)) return;

        input.StrokeStarted += (_, _) => SnapStrokeStarted(page);
        input.StrokeContinued += (_, e) => SnapStrokeContinued(e);
        input.StrokeEnded += (_, _) => SnapStrokeEnded();
        input.StrokeCanceled += (_, _) => SnapStrokeCanceled();


        // 0.9.7：停顿定时器必须在 **UI 线程** 创建，而且建好就常驻，别在落笔回调里 Start/Stop。
        // 真机日志（0.9.6）里每一笔都有 "SNAP started"，却一条 "SNAP hold-confirm" 都没有，
        // 最后全靠松手 0.6 秒后的保底路径变形 —— 用户看到的就是「还是松手后才变」。
        // InkPresenter.StrokeInput 的回调线程与 XAML 不同，在那里 new/Start DispatcherTimer
        // 会静默不 tick（项目在 App.xaml.cs 也踩过「跨线程碰 DispatcherQueue 静默失败」）。
        // WireSnapInk 由 ConfigurePresenter 在 UI 线程调用，正好在这里一次建好。
        // 常驻空转只是每 90ms 两个布尔判断，没有可感知开销。
        if (_snapHoldTimer is null)
        {
            _snapHoldTimer = CreateSnapHoldTimer();
            _snapHoldTimer.Start();
            _snapTimerOnUi = true;
            InkProbe.Log($"SNAP hold-timer armed on UI thread={Environment.CurrentManagedThreadId}");
        }

        InkProbe.Log("SNAP wired ok");
    }

    private void SnapStrokeStarted(PageView page)
    {
        _snapStrokePage = page;
        try { InkProbe.Log($"SNAP container-start={page.Container?.GetStrokes().Count}"); }
        catch { }
        // 新的一笔：墨水线程点串在这里清（真机笔不产生 XAML PointerPressed，
        // 不能指望 Ink.cs 那边的 ResetLivePenPoints 被调到）
        lock (_inkThreadLock) _inkThreadPts.Clear();
        _snapStrokeActive = true;
        _snapHoldConfirmed = false;
        _snapHoldLatched = false;
        _snapEverHeld = false;
        _snapContinuedCount = 0;
        _snapDiagContinued = 0;
        _snapDiagHoldTicks = 0;
        _snapLastPointAt = Environment.TickCount64;
        _snapStrokeStartAt = _snapLastPointAt;
        _snapPenLastMoveAt = Environment.TickCount64;
        _snapHoldAnchorSet = false;
        _snapLastMidMoveAt = _snapPenLastMoveAt;
        _snapLastMidCount = 0;
        _snapMidSignalUsable = false;
        _snapMidReadFailed = false;
        _liveTried = false;
        _liveStrokeStarts.Add(Environment.TickCount64);

        InkProbe.Log($"SNAP started armed={SnapArmed} tool={_tool} on={_snapOn} "
                     + $"edit={Services.LicenseGate.CanEdit} thread={Environment.CurrentManagedThreadId} "
                     + $"timerUi={_snapTimerOnUi}");

        // 0.9.7：定时器常驻，不再在这里创建/Start（真机上落笔回调不在 UI 线程，
        // 那一套会静默不跑）。HideSnapLiveOverlay 也挪到 UI 线程的 tick 里做，
        // 避免从墨水线程碰 XAML 元素。
        if (!SnapArmed) return;
        StartCursorPoll();

        // 0.9.6 起书写全程由系统湿墨负责，程序一个像素都不碰（0.9.5 自绘在真机翻车）。
    }

    private DispatcherTimer CreateSnapHoldTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        timer.Tick += (_, _) => SnapHoldTick();
        return timer;
    }

    /// <summary>按可靠性优先级挑一条「最后真的动了」的通道，供停顿判定和重新起笔判断共用。</summary>
    private long SnapHoldGap(long now, long eventGap, out string source)
    {
        if (_livePenPts.Count >= 4)
        {
            source = "pen";
            return now - _snapPenLastMoveAt;
        }

        if (CursorPointCount() >= 8)
        {
            source = "cursor";
            return now - Interlocked.Read(ref _cursorLastMoveAt);
        }

        if (_snapMidSignalUsable)
        {
            source = "mid";
            return now - _snapLastMidMoveAt;
        }

        // 连 Count 都读不到才退回事件间隔。此时真机仍然只能靠保底路径，
        // 但至少不会把正在写的字误判成图形。
        source = "event";
        return eventGap;
    }

    private static int SnapHoldThresholdMs(string source)
        => source == "mid" ? SnapMidHoldMs : SnapHoldMs;

    private void SnapStrokeContinued(Windows.UI.Core.PointerEventArgs e)
    {
        var now = Environment.TickCount64;
        var gap = now - _snapLastPointAt;
        _snapLastPointAt = now;
        _snapContinuedCount++;
        _snapDiagContinued++;

        // 0.9.7 真机诊断：墨水线程的事件参数到底能不能给出笔尖坐标。
        // 本机实测：CurrentPoint 抛 0x80004021（未实现）；GetIntermediatePoints()
        // 的 Count 能读到 1，但取元素同样抛 0x80004021 —— 整条路是死的。
        // 只在一笔的第一个事件上探一次：几百个点每次都抛异常会拖慢墨水线程。
        // 真机日志里留这几条证据，以后不用再重复试。
        if (_snapDiagContinued == 1)
        {
            try
            {
                var cp = e.CurrentPoint.Position;
                InkProbe.Log($"SNAP diag CurrentPoint OK {cp.X:F0},{cp.Y:F0}");
            }
            catch (Exception ex)
            {
                InkProbe.Log($"SNAP diag CurrentPoint fail hr=0x{ex.HResult:X8}");
            }

            try
            {
                var mid = e.GetIntermediatePoints();
                if (mid is null)
                {
                    InkProbe.Log("SNAP diag Intermediate null");
                }
                else
                {
                    InkProbe.Log($"SNAP diag Intermediate count={mid.Count}");
                    try
                    {
                        var p0 = mid[0];
                        InkProbe.Log($"SNAP diag Mid[0] OK pos={p0.Position.X:F0},{p0.Position.Y:F0}");
                        lock (_inkThreadLock) _inkThreadPts.Add(p0.Position);
                    }
                    catch (Exception ex)
                    {
                        InkProbe.Log($"SNAP diag Mid[0] fail hr=0x{ex.HResult:X8}");
                    }
                }
            }
            catch (Exception ex)
            {
                InkProbe.Log($"SNAP diag Intermediate fail hr=0x{ex.HResult:X8}");
            }
        }

        // 1.2.7：真机笔按住不动时 StrokeContinued 照常每秒来 200 次心跳，但
        // GetIntermediatePoints().Count 只有 1；笔真的在动时才 >1。这是唯一
        // 还能拿到的「笔有没有动」信号，专门给书法笔/圆珠笔的系统湿墨路用。
        if (!_snapMidReadFailed)
        {
            try
            {
                var mid = e.GetIntermediatePoints();
                _snapLastMidCount = mid?.Count ?? 0;
                if (mid is not null)
                {
                    _snapMidSignalUsable = true;
                    if (mid.Count >= SnapMidMoveCount)
                        _snapLastMidMoveAt = now;
                }
            }
            catch
            {
                // 读不到 Count 就退回老的 eventGap 判据，不引入新的误变风险
                _snapMidReadFailed = true;
                _snapMidSignalUsable = false;
            }
        }

        var moveGap = SnapHoldGap(now, gap, out var moveSource);
        var holdMs = SnapHoldThresholdMs(moveSource);

        // 停了很久又动起来 = 上一段已经认过了，这一段重新给机会
        if (moveGap > holdMs) _liveTried = false;

        // ⚠️ 抬手那一下系统往往还会补一个点（实测：按住 1.2 秒后，抬笔前 156ms 又来一个
        // StrokeContinued）。如果见到新点就无条件作废确认，「按住不动 → 松手」永远变不成。
        // 所以只有「间隔很短的新点」才算真的重新起笔；停顿之后那一个补点不算。
        // 1.2.7：心跳不算新点，必须用 mid 信号判，否则确认后立刻被心跳清掉。
        if (_snapHoldConfirmed && moveGap < holdMs / 2)
        {
            _snapHoldConfirmed = false;
            CancelSelfDrawMorph();   // 自绘预览：笔又动了，恢复手绘线
            HideSnapLiveOverlay();   // 系统湿墨：刚才认的形状覆盖作废
        }
    }

    private void SnapStrokeEnded()
    {
        InkProbe.Log($"SNAP ended cont={_snapDiagContinued} ticks={_snapDiagHoldTicks} "
                     + $"confirmed={_snapHoldConfirmed} penPts={_livePenPts.Count} "
                     + $"cursorPts={CursorPointCount()} overlay={_liveOverlayOn} "
                     + $"thread={Environment.CurrentManagedThreadId}");

        _snapStrokeActive = false;
        // 0.9.7：常驻定时器不 Stop；覆盖层的撤除统一交给 UI 线程的 tick / StrokesCollected
        StopCursorPoll();
        ResetLivePenPoints();

        if (_snapHoldConfirmed)
        {
            _snapPending = true;
            _snapPendingAt = Environment.TickCount64;
        }

        _snapHoldConfirmed = false;
    }

    private void SnapStrokeCanceled()
    {
        _snapStrokeActive = false;
        _snapHoldConfirmed = false;
        _snapPending = false;
        if (_snapForceCommit) InkProbe.Log("SNAP force-commit canceled");
        // 0.9.7：常驻定时器不 Stop；XAML 覆盖层由 UI 线程的 tick 收尾，
        // 这里（墨水线程回调）一个 UI 元素都不碰。强制提交的还笔由 250ms 安全网负责。
        StopCursorPoll();
        CancelSelfDrawMorph();
        EndSelfDraw();
    }

    private void SnapHoldTick()
    {
        var now = Environment.TickCount64;

        // 强制提交的安全网：250ms 内没等到 StrokesCollected 就立刻还笔，
        // 退回原来的「松手后变」，绝不让这一页卡在写不了字的状态。
        if (_snapForceCommit && now - _snapForceCommitAt > 250)
            EndSnapForceCommit("timeout");

        // 0.9.7：表是常驻的，只靠状态空转，绝不 Stop（停了下一笔就再也起不来）。
        if (!_snapStrokeActive || !SnapArmed)
        {
            // 上一笔异常结束时可能留下按住期间的覆盖层，在 UI 线程顺手撤掉
            if (_liveOverlayOn) HideSnapLiveOverlay();
            return;
        }

        _snapDiagHoldTicks++;
        if (_snapHoldConfirmed || _snapForceCommit) return;

        var eventGap = now - _snapLastPointAt;
        var cursorGap = now - Interlocked.Read(ref _cursorLastMoveAt);
        var cursorPts = CursorPointCount();
        var penGap = now - _snapPenLastMoveAt;

        // 0.9.58 真机诊断：每秒一条（tick 90ms，约每 11 次），记录三条判据的实时值。
        // 真机试完发 ink.log 就能一眼看出：哪个通道有点、gap 有没有涨到 600ms、到底卡在哪。
        if (_snapDiagHoldTicks % 11 == 0)
            InkProbe.Log($"SNAP hold-tick ev={eventGap} pen={penGap} cur={cursorGap} "
                         + $"mid={now - _snapLastMidMoveAt} midOk={_snapMidSignalUsable} "
                         + $"midCnt={_snapLastMidCount} "
                         + $"penPts={_livePenPts.Count} curPts={cursorPts} "
                         + $"cont={_snapDiagContinued} gapUsed-now={(_livePenPts.Count >= 4 ? "pen" : cursorPts >= 8 ? "cursor" : _snapMidSignalUsable ? "mid" : "event")}");

        // 0.9.58 根因：真机笔按住不动时仍按固定采样率送 StrokeContinued（压力/倾斜心跳），
        // 把「距最后一个事件」一直刷成很小的值 → eventGap 永远凑不满 600ms，
        // 「按住确认」一次都不发生，只能退回保底路径（松手后才变、随手横线也变）。
        //
        // 修复：判定「笔是否真的停住」改用**真实笔尖坐标是否还在变**。
        // RecordLivePenPoint 记的是 XAML 抽稀后的笔尖位置（0.8 DIP 才记一个点），
        // 压力/倾斜心跳不改坐标，所以 penGap 不会被心跳刷新 —— 对真机免疫。
        // 三条判据按可靠性排序：真实笔尖 > 光标轨迹 > 事件间隔。
        var gap = SnapHoldGap(now, eventGap, out var gapUsed);

    // ⚠️ 0.9.63 的教训（已撤除，别再试）：曾经用「落笔时长 ≥ 600ms」强行确认 hold。
    // 结果写字 / 画线超过 600ms 时，笔明明还在动，也被判成「停住」→ ForceCommit
    // 摘掉这一页的笔输入 → StrokesCollected 提前落地 → **用户还在写，墨迹就没了**。
    // 「落笔时长」只能证明「这一笔已经画了多久」，证明不了「笔停住了」，
    // 而后者才是按住即变的唯一合法前提。这条判据从根上就不成立，已删除。
    //
    // 真机要判「停住」，必须先有**真实笔尖坐标**（Surface Pen 停住时 XAML 收不到
    // 指针事件，但 Win32 的 WM_POINTERUPDATE 仍会到窗口，见 MainWindow.PenPointer.cs）。
    // 拿不到坐标就老老实实等松手走保底，绝不能靠时长瞎猜、把用户正在写的字抹掉。
    var heldMs = now - _snapStrokeStartAt;
    if (_snapDiagHoldTicks % 11 == 0 && _livePenPts.Count < 4 && cursorPts < 8)
        InkProbe.Log($"SNAP duration-obs heldMs={heldMs} cont={_snapDiagContinued} (只观察，不触发)");

    // mid 通道没有坐标佐证，多给 300ms 余量，避免慢写中途被误判成停顿
    if (gap < SnapHoldThresholdMs(gapUsed)) return;

    _snapHoldConfirmed = true;
        _snapHoldLatched = true;
        _snapEverHeld = true;
        InkProbe.Log($"SNAP hold-confirm page={_snapStrokePage?.Index} eventGap={eventGap} "
                     + $"cursorGap={cursorGap} penGap={penGap} midGap={now - _snapLastMidMoveAt} gapUsed={gapUsed} "
                     + $"cont={_snapDiagContinued} ticks={_snapDiagHoldTicks} "
                     + $"penPts={_livePenPts.Count} cursorPts={cursorPts} "
                     + $"thread={Environment.CurrentManagedThreadId}");

        // 按住不动已确认：先尝试实时变形（笔不抬直接变）。失败的话
        // _snapHoldConfirmed 仍为 true，抬笔瞬间走老即时路径兜底。
        TryLiveMorph();
    }

    // ==================== 实时变形（笔不抬直接变）====================

    /// <summary>
    /// 按住不动已确认（600ms 无新点），笔还按在纸上 —— 现在就"变"，不等抬笔。
    ///
    /// <para>
    /// 平台现实（都实测过，别再试）：湿笔迹读不到；没有公开 API 能移除或隐藏它；
    /// StrokeContinued 拿不到 payload；Mode 中途切 None 对湿墨毫无作用。
    /// 所以采用<b>轮廓覆盖</b>：识别成功后立刻把理想形状用同色同宽的轮廓画在墨迹
    /// 之上（用户看到的就是"按住即变"，手绘线被理想线盖住大半），抬笔瞬间走
    /// 即时路径把真笔迹替换掉，覆盖同时撤掉 —— 视觉上无缝。
    /// </para>
    ///
    /// <para>
    /// 覆盖只是显示，不进撤销、不进文档；替换仍由 <see cref="TrySnapStroke"/> 完成
    /// （_snapHoldConfirmed 保持 true，抬笔必走）。识别失败则什么都不显示，
    /// 抬笔后老路径用真实笔迹再认一次（比事件点串更准）。
    /// </para>
    /// </summary>
    private void TryLiveMorph()
    {
        if (_liveTried) return;
        _liveTried = true;

        if (!SnapArmed || _snapStrokePage is not { } page) return;
        if (page.Ink is null || page.Container is null) return;

        // 1.2s 内已经开始过 ≥2 笔 = 在写字（与保底同一判据）：停顿多半是笔画间换气。
        // 这一条必须放在最前面 —— 连续写字时连「强制提交」都不该发生，否则会断笔。
        var now = Environment.TickCount64;
        _liveStrokeStarts.RemoveAll(t => now - t > SnapWritingMs);
        if (_liveStrokeStarts.Count >= 2)
        {
            InkProbe.Log("SNAP live skip writing");
            return;
        }

        // 1.2.7：钢笔的自绘引擎自己就有完整点串，而且预览也是自己画的 ——
        // 不需要纸色打底、不需要强制提交，直接把预览换成理想轮廓即可，
        // 抬笔时由 CommitFreehand 提交这个形状（见 Ink.cs）。
        if (_freeLiveInk && ReferenceEquals(_rulerDrawPage, page))
        {
            if (_freePts.Count < 8)
            {
                InkProbe.Log($"SNAP selfdraw live few pts={_freePts.Count}");
                return;
            }

            var selfShape = ShapeSnap.Recognize(_freePts, holdConfirmed: true);
            if (selfShape is null)
            {
                InkProbe.Log($"SNAP selfdraw live miss pts={_freePts.Count} {ShapeSnap.Explain(_freePts)}");
                return;
            }

            ShowSelfDrawShapePreview(page, selfShape);
            _selfDrawMorphShape = selfShape;
            _selfDrawMorphPage = page;
            _selfDrawMorphAnchor = _freePts[^1];
            InkProbe.Log($"SNAP selfdraw live-overlay {selfShape.Kind} pts={_freePts.Count}");
            return;
        }

        // 自检通道：本机鼠标会驱动光标，永远走不到「拿不到坐标」的真机分支。
        // 设 FOCUSNOTE_FORCE_COMMIT=1 可假装没有实时坐标，用来验证提前提交湿墨这条路。
        if (Environment.GetEnvironmentVariable("FOCUSNOTE_FORCE_COMMIT") == "1")
        {
            ForceCommitLiveStroke(page);
            return;
        }

        // 几何来源：0.9.6 优先用 XAML 拿到的真实笔尖点串，点不够才退到光标轨迹
        var pts = LiveStrokePoints(page);
        if (pts.Count < 8)
        {
            InkProbe.Log($"SNAP live no-geometry penPts={_livePenPts.Count} "
                         + $"cursorPts={CursorPointCount()} page={page.Index}");

            // 实测（WinAppSDK 2.5.4-experimental）：摘掉笔输入不会触发
            // StrokesCollected，反而取消湿墨；因此真机上「按住期间拿不到坐标」
            // 时不能再强交。保留按住标记，等抬笔的 StrokesCollected 用真笔迹
            // 在当前帧直接识别替换（不强制提交、不丢这一笔）。
            if (Environment.GetEnvironmentVariable("FOCUSNOTE_FORCE_COMMIT") == "1")
                ForceCommitLiveStroke(page);
            else
                InkProbe.Log("SNAP live no-geometry wait-release");
            return;
        }

        var shape = ShapeSnap.Recognize(pts, holdConfirmed: true);
        if (shape is null)
        {
            InkProbe.Log($"SNAP live miss pts={pts.Count} {ShapeSnap.Explain(pts)}");
            return;
        }

        // 0.9.6：自绘已停用。按住期间用「纸色打底 + 理想形状」的覆盖层把湿墨遮住，
        // 抬笔时 TrySnapStroke 换真笔迹、覆盖同帧撤除。
        ShowSnapLiveOverlay(page, shape, pts);
        InkProbe.Log($"SNAP live-overlay {shape.Kind} pts={pts.Count}");
    }

    // ==================== 1.2.7 自绘引擎「按住即变」 ====================

    /// <summary>自绘落笔：把这一笔接进 Snap 的停顿检测（StrokeInput 在这条路上整条静默）。</summary>
    private void SnapSelfDrawStarted(PageView page)
    {
        SnapStrokeStarted(page);
    }

    /// <summary>
    /// 所有笔尖坐标通道（XAML PointerMoved、WM_POINTER、自绘引擎）共用的记录点。
    /// 0.8 DIP 抽稀；按住锚点容忍 6 DIP 抖动，只有明显移动才刷新「最后移动时间」。
    /// </summary>
    private bool AddLivePenPoint(Point p)
    {
        if (_livePenPts.Count > 0)
        {
            var last = _livePenPts[^1];
            if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) < 0.8) return false;
        }

        _livePenPts.Add(p);
        var now = Environment.TickCount64;
        if (!_snapHoldAnchorSet)
        {
            _snapHoldAnchor = p;
            _snapHoldAnchorSet = true;
            _snapPenLastMoveAt = now;
        }
        else if (ShapeSnap.Distance(p, _snapHoldAnchor) > SnapHoldSlop)
        {
            _snapHoldAnchor = p;
            _snapPenLastMoveAt = now;
        }

        if (_livePenPts.Count > 4000) _livePenPts.RemoveAt(0);
        return true;
    }

    /// <summary>自绘每来一个真实点：喂给停顿判据。坐标已经是页内 DIP，无需换算。</summary>
    private void SnapSelfDrawPoint(PageView page, Windows.Foundation.Point p)
    {
        if (!SnapArmed) return;
        if (!ReferenceEquals(page, _snapStrokePage)) return;

        if (!AddLivePenPoint(p)) return;
        _snapLastPointAt = Environment.TickCount64;
    }

    /// <summary>自绘抬笔：通知 Snap 收尾（确认过的话保留形状，由 CommitFreehand 提交）。</summary>
    private void SnapSelfDrawEnded()
    {
        SnapStrokeEnded();
        // 自绘这条路不走 TrySnapStroke / StrokesCollected，别把「按住确认过」
        // 留给下一笔系统湿墨用（否则切到书法笔的第一笔可能被误变）。
        _snapPending = false;
        _snapHoldLatched = false;
    }

    /// <summary>
    /// 把自绘预览整条换成理想轮廓。无纸色打底 —— 这一页的笔输入已摘掉，
    /// 墨迹层根本没有湿墨，预览下面就是纸，铺底色反而会盖掉方格。
    /// </summary>
    private void ShowSelfDrawShapePreview(PageView page, SnapShape shape)
    {
        HideSelfDrawShapePreview();

        var outline = shape.Outline();
        if (outline.Count < 2) return;

        var attr = _freeAttr ?? CurrentInkAttributes();
        var color = attr.DrawAsHighlighter
            ? Windows.UI.Color.FromArgb(0x66, attr.Color.R, attr.Color.G, attr.Color.B)
            : attr.Color;
        // 1.2.8：钢笔预览按满宽归一化（成品用逐点压力 0.575 系数）；书法笔/圆珠笔
        // 成品是原生 Size.Width 的恒定粗细，预览用同值，按住和抬笔才一样粗。
        var width = _freeToolKind is ToolKind.Calligraphy or ToolKind.Ballpoint
            ? Math.Max(1.0, attr.Size.Width)
            : Math.Max(1.0, attr.Size.Width / PenFixedWidthScale);

        var host = EnsureLiveHost();
        if (_freeRibbon is not null) _freeRibbon.Visibility = Visibility.Collapsed;
        if (_freeRibbonCaps is not null) _freeRibbonCaps.Visibility = Visibility.Collapsed;

        var pc = new PointCollection();
        foreach (var p in Densify(outline, 2.0)) pc.Add(p);

        var line = new Microsoft.UI.Xaml.Shapes.Polyline
        {
            Stroke = new SolidColorBrush(color),
            StrokeThickness = width,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Points = pc,
            IsHitTestVisible = false
        };
        host.Children.Add(line);
        _selfDrawMorphLine = line;
    }

    /// <summary>只撤预览线，不动 _selfDrawMorphShape（抬笔提交还要用它）。</summary>
    private void HideSelfDrawShapePreview()
    {
        var line = _selfDrawMorphLine;
        _selfDrawMorphLine = null;
        if (line is null) return;
        try
        {
            if (line.Parent is Microsoft.UI.Xaml.Controls.Canvas c) c.Children.Remove(line);
        }
        catch { /* 页面已重建就算了 */ }
    }

    /// <summary>笔又动了：恢复手绘预览，这一笔照原样提交。</summary>
    private void CancelSelfDrawMorph()
    {
        if (_selfDrawMorphShape is null && _selfDrawMorphLine is null) return;
        HideSelfDrawShapePreview();
        _selfDrawMorphShape = null;
        _selfDrawMorphPage = null;
        if (_freeRibbon is not null) _freeRibbon.Visibility = Visibility.Visible;
        if (_freeRibbonCaps is not null) _freeRibbonCaps.Visibility = Visibility.Visible;
    }

    // ---- 按住期间的理想形状覆盖 ----

    /// <summary>
    /// 0.9.7：真机笔尖在按住期间不给应用任何坐标（XAML 收不到指针、系统光标也不动），
    /// 覆盖层画不出形状。这里瞬时摘掉这一页的「笔输入」，让 InkPresenter 把当前
    /// 湿墨当成完整的一笔交出来（StrokesCollected）；那一帧就能用真笔迹识别并替换，
    /// 笔还按着时形状已经变了。
    ///
    /// <para>只改 InputDeviceTypes，不动 Mode、不动 Opacity、不动任何已有笔迹，
    /// 书写显示链路一个像素都不碰。StrokesCollected / 250ms 超时 / 笔画取消
    /// 三条路都会把笔还回去，不会留下「这一页写不了字」。</para>
    /// </summary>
    private void ForceCommitLiveStroke(PageView page)
    {
        if (_snapForceCommit) return;
        if (page.Ink is null) return;
        try { InkProbe.Log($"SNAP container-pre-force={page.Container?.GetStrokes().Count}"); }
        catch { }

        _snapForceCommit = true;
        _snapForceCommitPage = page;
        _snapForceCommitAt = Environment.TickCount64;

        foreach (var layer in page.Layers)
        {
            if (layer.Ink is { } ink)
                ink.InkPresenter.InputDeviceTypes = Windows.UI.Core.CoreInputDeviceTypes.None;
        }

        if (page.LaserInk is { } laser)
            laser.InkPresenter.InputDeviceTypes = Windows.UI.Core.CoreInputDeviceTypes.None;

        InkProbe.Log($"SNAP force-commit pen off page={page.Index}");
    }

    /// <summary>还笔。ApplyPenInputTo 会自己按「缩放框是否亮着」决定要不要继续保持摘笔。</summary>
    private void EndSnapForceCommit(string why)
    {
        if (!_snapForceCommit) return;
        _snapForceCommit = false;
        var page = _snapForceCommitPage;
        _snapForceCommitPage = null;

        InkProbe.Log($"SNAP force-commit end why={why} page={page?.Index}");
        try { InkProbe.Log($"SNAP container-post-force={page?.Container?.GetStrokes().Count}"); }
        catch { }

        // 必须还笔，否则这一页从此写不出字。若变形成功，_snapPage 已指向这页，
        // ApplyPenInputTo 会因为 snapBlocking 继续保持摘笔（缩放框要用笔拖），
        // 用户点别处收框时自然还回来 —— 与现有变形后的行为完全一致。
        if (page is not null && _active is { } session && session.Pages.Contains(page))
            ApplyPenInputTo(page);
    }

    /// <summary>
    /// 按住期间把「手绘线」显示成理想形状：先沿真实笔尖轨迹铺一条纸色粗线盖住湿墨，
    /// 再画同色同宽的理想轮廓。纯显示，不进文档、不吃输入；抬笔同帧撤除。
    /// </summary>
    private void ShowSnapLiveOverlay(PageView page, SnapShape shape, IReadOnlyList<Point> trace)
    {
        HideSnapLiveOverlay();

        var outline = shape.Outline();
        if (outline.Count < 2) return;

        var attrs = CurrentInkAttributes();
        var dense = Densify(outline, 2.0);
        var width = Math.Max(1.5, attrs.Size.Width);

        var host = new Canvas
        {
            Width = page.W,
            Height = page.H,
            IsHitTestVisible = false
        };

        // 0.9.6：纸色打底。湿墨是系统画的、程序删不掉，但 XAML 层压在它上面，
        // 沿当前这一笔的轨迹铺一条不透明纸色粗线就能把它遮住 —— 用户看到的是
        // 「按住不动，手抖的线被擦成了规则形状」，而不是两条线叠在一起。
        // 只沿这一笔的轨迹，宽出笔迹 6 DIP，不会整片盖掉别的字。
        // PDF 讲义页的底是渲染出来的图片，没有单一纸色，只能不铺底（退化为轮廓覆盖）。
        if (PaperBackColor(page) is { } paper && trace.Count >= 2)
        {
            var wipe = new Polyline
            {
                Stroke = new SolidColorBrush(paper),
                StrokeThickness = width + 6,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            var tracePc = new PointCollection();
            foreach (var p in trace) tracePc.Add(p);
            wipe.Points = tracePc;
            host.Children.Add(wipe);
        }

        var line = new Polyline
        {
            Stroke = new SolidColorBrush(attrs.Color),
            StrokeThickness = width,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        var pc = new PointCollection();
        foreach (var p in dense) pc.Add(p);
        line.Points = pc;
        host.Children.Add(line);

        Canvas.SetZIndex(host, 66);   // 墨迹层（10~65）之上，保证盖住湿墨

        page.Frame.Children.Add(host);
        _liveOverlayHost = host;
        _liveOverlayPage = page;
        _liveOverlayShape = shape;
        _liveOverlayOn = true;
    }

    /// <summary>
    /// 当前页能不能用一种纯色把湿墨「盖」掉。颜色就是这一页的纸底色
    /// （米黄 #FBF4E2 / 纯白 #FFFFFF，见 PaperTint）；PDF 讲义的底是图片，只能返回 null（不铺底）。
    /// 与屏幕纸样 FillPaperPixels、PDF 导出 DrawPaper 的配色保持一致。
    /// </summary>
    private Windows.UI.Color? PaperBackColor(PageView page)
    {
        if (_active?.Entry?.IsPdf == true) return null;

        // 画布固定浅色纸面，和屏幕纸样、PDF 导出一致
        var (r, g, b) = PaperTint.ScreenRgb(page.Tint, false);
        return Windows.UI.Color.FromArgb(0xFF, r, g, b);
    }

    /// <summary>撤掉按住期间的形状覆盖。幂等。</summary>
    private void HideSnapLiveOverlay()
    {
        if (!_liveOverlayOn) return;
        _liveOverlayOn = false;

        var host = _liveOverlayHost;
        _liveOverlayHost = null;
        _liveOverlayPage = null;
        // 形状留给抬笔那一下用：StrokesCollected 会先撤覆盖再替换，
        // 这里清掉之前由调用方先把 _liveOverlayShape 取走（见 MainWindow.Ink.cs）
        _liveOverlayShape = null;

        try
        {
            if (host is not null && host.Parent is Grid g) g.Children.Remove(host);
        }
        catch
        {
            // 页面已经重建/拆除就算了，垃圾元素随页走
        }
    }

    // ==================== 保底路径：松手后认形状 ====================

    /// <summary>
    /// 松手后的保底判据 —— 这条路只依赖 <c>StrokesCollected</c>，不依赖墨迹线程的
    /// <c>StrokeInput</c> 事件，所以在任何机器上都一定有效。
    ///
    /// <para>
    /// 为什么必须有它：0.9.0 只做了「按住不动 → 抬笔立刻变」，而那一套要靠
    /// <c>InkPresenter.StrokeInput</c> 的 StrokeStarted/Continued/Ended。真机上这条链路
    /// <b>整条静默</b>（用户画了很多笔，日志里一条 SNAP 都没有），功能等于没做。
    /// </para>
    ///
    /// <para>
    /// 判据：抬笔 → 等 <see cref="SnapWaitMs"/> 没有新笔 → 认形状。
    /// 连续写字时下一笔必然在 0.6 秒内开始，候选直接被换掉，不会误变；
    /// 再加一层「1.2 秒内已经写了两笔以上 = 在写字」的上下文判据，
    /// 连写完一个字停手的那一笔也不会被乱认。
    /// </para>
    /// </summary>
    private void QueueSnapFallback(PageView page, InkContainer box, InkStroke stroke,
                                   int pageIndex, string? layerId, bool requireHold = false)
    {
        var now = Environment.TickCount64;

        _recentStrokeAt.RemoveAll(t => now - t > SnapWritingMs);
        var writing = _recentStrokeAt.Count >= 2;
        _recentStrokeAt.Add(now);

        ClearSnapWait();

        InkProbe.Log($"SNAP wait armed={SnapArmed} writing={writing} tool={_tool} on={_snapOn} "
                     + $"requireHold={requireHold} everHeld={_snapEverHeld}");

        if (writing || !SnapArmed) return;

        // 只有真正「按住确认过」的一笔才允许保底变形。
        // 以前用「从落笔到抬笔 ≥600ms」兜底，结果慢慢写出来的字/线也会被认成图形；
        // 现在统一由停顿检测给出的 _snapEverHeld 决定，不再看笔画总时长。
        if (requireHold && !_snapEverHeld)
        {
            InkProbe.Log($"SNAP wait skip: no hold-pause (随手一划，不变形) "
                         + $"heldMs={now - _snapStrokeStartAt}");
            return;
        }

        // 小笔画不参与：一个字的单笔通常只有几十 DIP，放进来只会被拉成直线。
        // 闭合的笔迹不看大小（小圈圈重点很常见），只有开口的才用大小筛。
        if (LooksLikeGlyphStroke(stroke)) return;

        _snapWait = (page, box, stroke, pageIndex, layerId);

        if (_snapWaitTimer is null)
        {
            _snapWaitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SnapWaitMs) };
            _snapWaitTimer.Tick += (_, _) => SnapWaitTick();
        }

        _snapWaitTimer.Stop();
        _snapWaitTimer.Start();
    }

    /// <summary>开口、且最大跨度不到 100 DIP 的一笔 —— 当它是写字的笔画，不做形状猜测。</summary>
    private static bool LooksLikeGlyphStroke(InkStroke stroke)
    {
        var pts = stroke.GetInkPoints();
        if (pts.Count < 2) return true;

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in pts)
        {
            var q = p.Position;
            if (q.X < minX) minX = q.X;
            if (q.X > maxX) maxX = q.X;
            if (q.Y < minY) minY = q.Y;
            if (q.Y > maxY) maxY = q.Y;
        }

        var w = maxX - minX;
        var h = maxY - minY;
        var diag = Math.Sqrt(w * w + h * h);
        if (diag <= 0) return true;

        var dx = pts[0].Position.X - pts[pts.Count - 1].Position.X;
        var dy = pts[0].Position.Y - pts[pts.Count - 1].Position.Y;
        var closed = Math.Sqrt(dx * dx + dy * dy) < Math.Max(7, 0.25 * diag);

        return !closed && Math.Max(w, h) < 100;
    }

    private void SnapWaitTick()
    {
        _snapWaitTimer?.Stop();

        if (_snapWait is not { } candidate) return;
        _snapWait = null;

        if (!SnapArmed) return;
        if (_active is not { } session || !session.Pages.Contains(candidate.Page)) return;

        // 这 0.6 秒里笔迹被撤销或擦掉了，就别再动它
        var alive = false;
        foreach (var s in candidate.Box.GetStrokes())
        {
            if (!ReferenceEquals(s, candidate.Stroke)) continue;
            alive = true;
            break;
        }
        if (!alive) return;

        if (SnapStrokeNow(candidate.Page, candidate.Box, candidate.Stroke,
                          candidate.Index, candidate.LayerId))
            InkProbe.Log("SNAP via wait");
    }

    private void ClearSnapWait()
    {
        _snapWaitTimer?.Stop();
        _snapWait = null;
    }

    // ==================== 变形 ====================

    /// <summary>
    /// 抬笔后调用：这一笔如果是「按住不动」结束的，就认形状并替换成标准形状。
    /// 返回 true 表示这一笔已经被接管（调用方不要再按原样记撤销）。
    /// </summary>
    private bool TrySnapStroke(PageView page, InkContainer box, InkStroke stroke, int pageIndex, string? layerId)
    {
        if (!_snapPending) return false;
        _snapPending = false;

        // 抬笔到集合回调之间正常只有几十毫秒，太久了说明这一笔不是刚才那一下
        if (Environment.TickCount64 - _snapPendingAt > 900) return false;
        if (!SnapArmed || !ReferenceEquals(page, _snapStrokePage)) return false;

        // 防御：只收到 StrokeStarted、收不到 StrokeContinued 的机器上（实测有这种），
        // 「最后一次新点」会一直停在落笔那一刻 —— 600ms 后必然「确认停顿」，
        // 结果是每一笔都被当成图形变形。宁可关掉即时路径（让保底路径接管），
        // 也不能让写字全被改掉。
        if (_snapContinuedCount < 3) return false;

        return SnapStrokeNow(page, box, stroke, pageIndex, layerId);
    }

    /// <summary>
    /// 真正做变形：认形状 → 换笔迹 → 记撤销 → 弹缩放框。
    /// 两条路都走这里：即时（按住不动）和保底（松手后等 0.6 秒）。
    /// </summary>
    private bool SnapStrokeNow(PageView page, InkContainer box, InkStroke stroke,
                               int pageIndex, string? layerId, SnapShape? knownShape = null)
    {
        var inkPoints = stroke.GetInkPoints();
        var points = new List<Point>(inkPoints.Count);
        foreach (var p in inkPoints) points.Add(p.Position);

        // 0.9.7：按住期间已经认出形状并画给用户看了，抬笔这一帧直接用同一个形状替换，
        // 不重新识别。实时轨迹和真笔迹是两条点串，稍有偏差就会认不出来，
        // 那样用户会看到「变直 → 弹回手绘线 → 0.6 秒后再变直」。
        var shape = knownShape ?? ShapeSnap.Recognize(points, holdConfirmed: _snapEverHeld);
        if (shape is null)
        {
            InkProbe.Log($"SNAP miss {ShapeSnap.Explain(points)}");
            return false;
        }

        var made = BuildSnapInk(shape, CloneAttributes(stroke.DrawingAttributes));
        if (made.Count == 0) return false;

        try
        {
            RemoveStrokes(box, [stroke]);
            box.AddStrokes(made);
        }
        catch (Exception ex)
        {
            InkProbe.Log($"SNAP fail {ex.GetType().Name} {ex.Message}");
            return false;
        }

        // 0.9.120：一笔成型造出的规则形状（直线/圆/矩形）不是字，绝不能进自动美化。
        // 原来没记账，抬笔 1.6 秒后 BeautifyPage 把它们当孤立图形重认，
        // 直线被 digit-tidy 当成「一/-」、圆被当成「0/O」偷偷改掉（用户报的「笔迹被美化」）。
        // 和胶带色带同理：标记为已判定，自动美化直接跳过。
        foreach (var s in made) page.BeautifySettled.Add(s.Id);

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = pageIndex,
                LayerId = layerId,
                Added = made,
                Removed = [stroke]
            });
        }

        InkProbe.Log($"SNAP {shape.Kind} pts={points.Count}");

        ShowSnapHandles(page, shape, made, pageIndex, layerId);
        return true;
    }

    /// <summary>用理想轮廓造一笔墨迹，属性照抄原笔迹（颜色、粗细、笔尖一个都不能变）。</summary>
    private static List<InkStroke> BuildSnapInk(SnapShape shape, InkDrawingAttributes attributes)
    {
        // 0.9.58 图形工具的虚线直线：拖端点后仍要虚线，复用图形工具那套「按弧长切段」的造法。
        // 一笔成形的直线永远 Dashed=false，走下面的实线路径，行为不变。
        if (shape.Kind == SnapKind.Line && shape.Dashed && shape.Vertices.Count >= 2)
            return BuildShapeStrokes(shape.Vertices[0], shape.Vertices[1], ShapeKind.Line, true, attributes);

        var outline = shape.Outline();
        if (outline.Count < 2) return [];

        // 必须加密：CreateStrokeFromInkPoints 自带曲线拟合，只喂角点会把直角拟成弧线
        var dense = Densify(outline, 2.0);
        var points = new List<InkPoint>(dense.Count);
        foreach (var p in dense) points.Add(new InkPoint(p, 0.5f));

        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(attributes);

        var stroke = builder.CreateStrokeFromInkPoints(points, System.Numerics.Matrix3x2.Identity);
        return stroke is null ? [] : [stroke];
    }

    // ==================== 缩放框 ====================

    private void ShowSnapHandles(PageView page, SnapShape shape, List<InkStroke> strokes,
                                 int pageIndex, string? layerId, bool autoHide = true)
    {
        var layer = EnsureSnapLayer(page);
        if (layer is null) return;

        // 0.9.58 诊断：记下形状类型与直线端点/虚线标记，自检与真机都靠它定位。
        // 图形直线会带 Vertices=[两端点]，一笔成形的直线同样如此，两者共用这套手柄。
        InkProbe.Log($"SNAP handles shown kind={shape.Kind} dashed={shape.Dashed} "
                     + $"pts={shape.Vertices.Count} bounds={shape.Bounds()} autoHide={autoHide}");

        CancelSnapDrag();

        _snapPage = page;
        _snapShape = shape;
        _snapInk = strokes;
        _snapPageIndex = pageIndex;
        _snapLayerId = layerId;
        _snapIdleAutoHide = autoHide;

        UpdateSnapVisual(shape, preview: false);
        layer.Visibility = Visibility.Visible;
        _snapPreview!.Visibility = Visibility.Collapsed;

        // 关键：墨迹层在 XAML 命中测试之前就把笔接走了（实测：按在圆点上手柄收不到指针，
        // 纸上反而多一道线）。所以缩放框一亮，这一页的笔必须摘掉——和直尺、橡皮同一套路。
        ApplyPenInputTo(page);

        _snapIdleTimer ??= CreateSnapIdleTimer();
        _snapIdleTimer.Stop();
        if (_snapIdleAutoHide) _snapIdleTimer.Start();
    }

    /// <summary>按页建一次缩放框，之后复用（每页一个 Canvas，切页不重建）。</summary>
    private Canvas? EnsureSnapLayer(PageView page)
    {
        if (page.SnapLayer is { } cached)
        {
            _snapFrame = cached.Children.OfType<Polygon>().FirstOrDefault();
            _snapPreview = cached.Children.OfType<Polygon>().Skip(1).FirstOrDefault();
            _snapToolBar = cached.Children.OfType<Border>()
                .FirstOrDefault(b => b.Tag as string == "selection-bar");
            _snapToolLabel = (_snapToolBar?.Child as StackPanel)?.Children
                .OfType<Border>().FirstOrDefault()?.Child as TextBlock;

            // 辅助线层 / 角度标注层 / 旋转手柄都不是顶点手柄，按 Tag 排除。
            var hosts = cached.Children.OfType<Canvas>()
                .Where(c => c.Tag as string is not ("rotate" or "guides" or "angles")
                            && !c.Children.OfType<TextBlock>().Any())
                .ToList();
            for (var i = 0; i < _snapDots.Length; i++)
            {
                _snapDots[i] = i < hosts.Count ? hosts[i] : null;
                _snapDotVisuals[i] = i < hosts.Count ? hosts[i].Children.OfType<Ellipse>().FirstOrDefault() : null;
            }

            var guideLayer = cached.Children.OfType<Canvas>()
                .FirstOrDefault(c => c.Tag as string == "guides");
            _snapGuideLayer = guideLayer;
            _snapGuideLines.Clear();
            if (guideLayer is not null)
                _snapGuideLines.AddRange(guideLayer.Children.OfType<Line>());
            _snapGuideLabel = guideLayer?.Children.OfType<TextBlock>().FirstOrDefault();

            _snapAngleLayer = cached.Children.OfType<Canvas>()
                .FirstOrDefault(c => c.Tag as string == "angles");
            for (var i = 0; i < _snapAngleLabels.Length; i++)
                _snapAngleLabels[i] = i < (_snapAngleLayer?.Children.Count ?? 0)
                    ? _snapAngleLayer!.Children[i] as TextBlock
                    : null;

            _snapRotateHost = cached.Children.OfType<Canvas>()
                .FirstOrDefault(c => c.Tag as string == "rotate");
            _snapRotateVisual = _snapRotateHost?.Children.OfType<Ellipse>().FirstOrDefault();
            _snapRotateLine = cached.Children.OfType<Line>()
                .FirstOrDefault(l => l.Tag as string == "rotate-line");

            return cached;
        }

        var canvas = new Canvas { Width = page.W, Height = page.H };
        Canvas.SetZIndex(canvas, 65);   // 墨迹之上、套索/图片选中框之下

        // 外框：纯装饰，不吃指针（吃了会把整页的笔都挡掉）
        var frame = new Polygon
        {
            Stroke = Res("Accent"),
            StrokeThickness = SelectionFrameThickness,
            StrokeDashArray = [4, 3],
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x12, 0x62, 0x56, 0xE8)),
            IsHitTestVisible = false
        };
        canvas.Children.Add(frame);

        // 拖动时的目标轮廓预览
        var preview = new Polygon
        {
            Stroke = Res("Accent"),
            StrokeThickness = SelectionFrameThickness,
            Opacity = 0.85,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        canvas.Children.Add(preview);

        // 1.2.11：直线对齐辅助线层。水平/竖直/垂直各一条虚线 + 一个文字标签，
        // 平时全隐藏；拖端点吸附到对齐时才亮。不吃指针，不挡手柄。
        var guides = new Canvas
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Tag = "guides"
        };
        for (var g = 0; g < 3; g++)
        {
            var line = new Line
            {
                Stroke = Res("Accent"),
                StrokeThickness = 1.2,
                StrokeDashArray = new DoubleCollection { 6, 4 },
                IsHitTestVisible = false
            };
            guides.Children.Add(line);
            _snapGuideLines.Add(line);
        }
        var guideLabel = new TextBlock
        {
            Foreground = Res("Accent"),
            FontSize = 12,
            IsHitTestVisible = false
        };
        guides.Children.Add(guideLabel);
        _snapGuideLabel = guideLabel;
        canvas.Children.Add(guides);
        _snapGuideLayer = guides;

        // 三角形三个内角的标注层；手柄 host 识别时要按 Tag 排除，不能当成顶点。
        var angles = new Canvas
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Tag = "angles"
        };
        for (var i = 0; i < 3; i++)
        {
            var label = new TextBlock
            {
                Foreground = Res("Accent"),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                IsHitTestVisible = false
            };
            angles.Children.Add(label);
            _snapAngleLabels[i] = label;
        }
        canvas.Children.Add(angles);
        _snapAngleLayer = angles;

        // 旋转手柄的连线放在顶点手柄下面，避免压住圆点。
        var rotateLine = new Line
        {
            Stroke = Res("Accent"),
            StrokeThickness = 1.4,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Tag = "rotate-line"
        };
        canvas.Children.Add(rotateLine);
        _snapRotateLine = rotateLine;

        // 按在圆点以外的纸上 = 放弃缩放：收起框、把笔还给墨迹层（这一下不写字）
        page.Frame.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, args) =>
            {
                // 点在选中工具条上不算「点空白处」，否则删除按钮还没收到 Click 框就被收掉了
                if (_snapBarPressed)
                {
                    _snapBarPressed = false;
                    return;
                }
                if (_snapDrag) return;
                if (!ReferenceEquals(_snapPage, page)) return;
                // 按在选中的直线本身上：不收起手柄，改为整条拖动平移
                if (TryBeginSnapBodyDrag(page, args)) { args.Handled = true; return; }
                HideSnapHandles();
            }),
            handledEventsToo: true);

        for (var i = 0; i < 4; i++)
        {
            var corner = i;

            // 命中区比视觉大一圈：笔尖按不准，18 DIP 的小圆点实际很难点中。
            // 宿主 Canvas 必须给透明背景才有命中（无背景的 Canvas 不参与命中）。
            var host = new Canvas
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };

            var visual = new Ellipse
            {
                Fill = Res("Surface"),
                Stroke = Res("Accent"),
                StrokeThickness = 2,
                IsHitTestVisible = false
            };
            host.Children.Add(visual);

            host.PointerPressed += (s, e) => SnapDotPressed(corner, s, e);
            host.PointerReleased += SnapDotReleased;
            host.PointerCaptureLost += (_, _) => EndSnapDrag(commit: true);

            canvas.Children.Add(host);
            _snapDots[i] = host;
            _snapDotVisuals[i] = visual;
        }

        // 三角形 / 矩形的旋转手柄：实心圆 + 连线，和顶点圆圈区分开。
        var rotateHost = new Canvas
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Visibility = Visibility.Collapsed,
            Tag = "rotate"
        };
        var rotateVisual = new Ellipse
        {
            Fill = Res("Surface"),
            Stroke = Res("Accent"),
            StrokeThickness = 2,
            IsHitTestVisible = false
        };
        rotateHost.Children.Add(rotateVisual);
        var rotateGlyph = new FontIcon
        {
            Glyph = "\uE7AD",
            FontFamily = IconFontFamily,
            FontSize = 12,
            Foreground = Res("Accent"),
            IsHitTestVisible = false
        };
        rotateHost.Children.Add(rotateGlyph);
        _snapRotateGlyph = rotateGlyph;
        rotateHost.PointerPressed += SnapRotatePressed;
        rotateHost.PointerMoved += SnapRotateMoved;
        rotateHost.PointerReleased += SnapRotateReleased;
        rotateHost.PointerCaptureLost += (_, _) => EndSnapDrag(commit: true);
        canvas.Children.Add(rotateHost);
        _snapRotateHost = rotateHost;
        _snapRotateVisual = rotateVisual;

        // 统一选中工具条：和套索 / 图形工具同一套外观，只放图形名称 + 删除。
        var toolLabel = new TextBlock
        {
            Text = "图形",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(LassoBarAccentInk),
            VerticalAlignment = VerticalAlignment.Center
        };
        var toolLabelHost = new Border
        {
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(LassoBarLabelWash),
            VerticalAlignment = VerticalAlignment.Center,
            Child = toolLabel
        };
        var toolRows = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        toolRows.Children.Add(toolLabelHost);
        toolRows.Children.Add(LassoBarButton("删除", 1.0, LassoBarKind.Danger,
            "删除选中的图形", _ => DeleteSnapSelection(), "\uF34D"));
        var toolBar = MakeSelectionBar(toolRows, 1.0);
        toolBar.Tag = "selection-bar";
        toolBar.RenderTransformOrigin = new Point(0, 0);
        toolBar.RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        toolBar.Visibility = Visibility.Collapsed;
        toolBar.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            _snapBarPressed = true;
        }), handledEventsToo: true);
        toolBar.PointerCaptureLost += (_, _) => _snapBarPressed = false;
        canvas.Children.Add(toolBar);
        _snapToolBar = toolBar;
        _snapToolLabel = toolLabel;

        page.Frame.Children.Add(canvas);
        page.SnapLayer = canvas;

        _snapFrame = frame;
        _snapPreview = preview;
        return canvas;
    }

    private DispatcherTimer CreateSnapIdleTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SnapHandleIdleMs) };
        timer.Tick += (_, _) => HideSnapHandles();
        return timer;
    }

    private void RestartSnapIdle()
    {
        if (_snapIdleTimer is null) return;
        _snapIdleTimer.Stop();
        if (_snapIdleAutoHide) _snapIdleTimer.Start();
    }

    /// <summary>把手柄摆到某个形状上。直线=两个端点圆圈；其余=四角圆圈。
    /// 虚线外框不再显示（对齐用户参考样：只有圆点手柄，没有框），元素保留是因为
    /// 非直线的包围盒缩放收尾还要从框点里读最终包围盒。</summary>
    private void UpdateSnapVisual(SnapShape shape, bool preview)
    {
        if (_snapFrame is null || _snapPage is null) return;

        var bounds = shape.Bounds();
        var zoom = _zoom > 0 ? _zoom : 1;
        var corners = new[]
        {
            new Point(bounds.X, bounds.Y),
            new Point(bounds.X + bounds.Width, bounds.Y),
            new Point(bounds.X + bounds.Width, bounds.Y + bounds.Height),
            new Point(bounds.X, bounds.Y + bounds.Height)
        };

        var framePoints = new PointCollection();
        foreach (var c in corners) framePoints.Add(c);
        _snapFrame.Points = framePoints;
        _snapFrame.StrokeThickness = SelectionFrameThickness / zoom;

        // 直线=两个端点圆圈：不画虚线外框，选中态只在两端出现两颗圆点。
        var lineMode = shape.Kind == SnapKind.Line && shape.Vertices.Count >= 2;
        _snapFrame.Visibility = preview || lineMode ? Visibility.Collapsed : Visibility.Visible;

        var radius = SelectionHandleRadius / zoom;      // 视觉圆点（与套索手柄同尺寸）
        var reach = 14 / zoom;       // 命中区半径（比视觉大 4 DIP）

        // 直线=两个端点；三角形=三个实际顶点；矩形=四个实际角点（会跟着旋转）；
        // 椭圆仍用外接框四角。
        var triangleMode = shape.Kind == SnapKind.Triangle && shape.Vertices.Count >= 3;
        var rectMode = shape.Kind == SnapKind.Rect;
        var outline = shape.Outline();

        Point[] anchors;
        if (lineMode)
            anchors = [shape.Vertices[0], shape.Vertices[1]];
        else if (triangleMode)
            anchors = [shape.Vertices[0], shape.Vertices[1], shape.Vertices[2]];
        else if (rectMode && outline.Count >= 5)
            anchors = [outline[0], outline[1], outline[2], outline[3]];
        else
            anchors = corners;

        for (var i = 0; i < 4; i++)
        {
            if (_snapDots[i] is not { } host) continue;

            if (i >= anchors.Length)
            {
                host.Visibility = Visibility.Collapsed;
                continue;
            }

            host.Visibility = Visibility.Visible;
            host.Width = host.Height = reach * 2;
            Canvas.SetLeft(host, anchors[i].X - reach);
            Canvas.SetTop(host, anchors[i].Y - reach);

            if (_snapDotVisuals[i] is not { } visual) continue;

            visual.Width = visual.Height = radius * 2;
            visual.StrokeThickness = 2 / zoom;
            Canvas.SetLeft(visual, reach - radius);
            Canvas.SetTop(visual, reach - radius);
        }

        // 三角形：在每个顶点内侧显示该角的角度。
        if (_snapAngleLayer is { } angleLayer)
        {
            angleLayer.Visibility = triangleMode ? Visibility.Visible : Visibility.Collapsed;
            if (triangleMode)
            {
                for (var i = 0; i < 3; i++)
                {
                    if (_snapAngleLabels[i] is not { } label) continue;

                    var v = shape.Vertices[i];
                    var prev = shape.Vertices[(i + 2) % 3];
                    var next = shape.Vertices[(i + 1) % 3];
                    var angle = TriangleAngleDeg(prev, v, next);
                    label.Text = $"{angle:0.#}°";
                    label.FontSize = Math.Max(8, 12 / zoom);

                    // 沿角平分线往三角形内部放，尽量不压住顶点圆圈。
                    var ax = prev.X - v.X;
                    var ay = prev.Y - v.Y;
                    var bx = next.X - v.X;
                    var by = next.Y - v.Y;
                    var al = Math.Sqrt(ax * ax + ay * ay);
                    var bl = Math.Sqrt(bx * bx + by * by);
                    var dirX = al > 1e-6 ? ax / al : 0;
                    var dirY = al > 1e-6 ? ay / al : 0;
                    if (bl > 1e-6)
                    {
                        dirX += bx / bl;
                        dirY += by / bl;
                    }
                    var dirLen = Math.Sqrt(dirX * dirX + dirY * dirY);
                    if (dirLen < 1e-6)
                    {
                        dirX = 0;
                        dirY = 1;
                        dirLen = 1;
                    }
                    dirX /= dirLen;
                    dirY /= dirLen;

                    var labelOffset = 24 / zoom;
                    var lx = v.X + dirX * labelOffset;
                    var ly = v.Y + dirY * labelOffset;
                    label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Canvas.SetLeft(label, lx - label.DesiredSize.Width / 2);
                    Canvas.SetTop(label, ly - label.DesiredSize.Height / 2);
                }
            }
        }

        // 三角形、矩形：旋转手柄。位置跟着形状自身的方向走，拖动时绕中心转。
        var showRotate = triangleMode || rectMode;
        if (_snapRotateLine is { } rotateLine)
        {
            rotateLine.Visibility = showRotate ? Visibility.Visible : Visibility.Collapsed;
            rotateLine.StrokeThickness = 1.4 / zoom;
        }
        if (_snapRotateHost is { } rotateHost)
        {
            rotateHost.Visibility = showRotate ? Visibility.Visible : Visibility.Collapsed;
            if (showRotate)
            {
                var offset = radius * 2 + 26 / zoom;
                Point basePoint, knob;

                if (rectMode && outline.Count >= 5)
                {
                    basePoint = new Point((outline[0].X + outline[1].X) / 2,
                                          (outline[0].Y + outline[1].Y) / 2);
                    // 矩形局部上方是 -uy
                    var uyX = -Math.Sin(shape.Angle);
                    var uyY = Math.Cos(shape.Angle);
                    knob = new Point(basePoint.X - uyX * offset,
                                     basePoint.Y - uyY * offset);
                }
                else
                {
                    // 三角形：挂在最高顶点的正上方，避免选到靠下的顶点时
                    // 旋转柄跑出页面/屏幕。
                    var top = shape.Vertices[0];
                    foreach (var v in shape.Vertices)
                        if (v.Y < top.Y) top = v;
                    basePoint = top;
                    knob = new Point(top.X, top.Y - offset);
                }

                if (_snapRotateLine is { } rotateLine2)
                {
                    rotateLine2.X1 = basePoint.X;
                    rotateLine2.Y1 = basePoint.Y;
                    rotateLine2.X2 = knob.X;
                    rotateLine2.Y2 = knob.Y;
                }

                rotateHost.Width = rotateHost.Height = reach * 2;
                Canvas.SetLeft(rotateHost, knob.X - reach);
                Canvas.SetTop(rotateHost, knob.Y - reach);

                if (_snapRotateVisual is { } rotateVisual)
                {
                    rotateVisual.Width = rotateVisual.Height = radius * 2;
                    rotateVisual.StrokeThickness = 2 / zoom;
                    Canvas.SetLeft(rotateVisual, reach - radius);
                    Canvas.SetTop(rotateVisual, reach - radius);
                }
                if (_snapRotateGlyph is { } rotateGlyph)
                {
                    rotateGlyph.FontSize = radius * 1.15;
                    Canvas.SetLeft(rotateGlyph, reach - radius * 0.55);
                    Canvas.SetTop(rotateGlyph, reach - radius * 0.68);
                }
            }
        }

        // 统一选中工具条：摆在图形正上方，放不下时翻到下方；随缩放反向缩放保持屏幕尺寸不变。
        if (_snapToolBar is { } bar && _snapToolLabel is { } toolLabel)
        {
            // 拖动预览时工具条一律收起，不再每帧 Measure 一遍布局（直线跟手卡顿的来源之一）
            if (preview)
            {
                bar.Visibility = Visibility.Collapsed;
            }
            else
            {
                toolLabel.Text = SnapKindName(shape.Kind);
                var shrink = 1 / zoom;
                if (bar.RenderTransform is ScaleTransform scale)
                {
                    scale.ScaleX = scale.ScaleY = shrink;
                }
                // 先显形再 Measure：Collapsed 的元素量出来是 0，会导致工具条从图形中心开始铺
                bar.Visibility = Visibility.Visible;
                bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var bw = bar.DesiredSize.Width * shrink;
                var bh = bar.DesiredSize.Height * shrink;
                var pageW = _snapPage?.W ?? 0;
                var pageH = _snapPage?.H ?? 0;
                var gap = 10 * shrink;
                var edge = 6 * shrink;
                var left = bounds.X + (bounds.Width - bw) / 2;
                if (pageW > bw + edge * 2) left = Math.Clamp(left, edge, pageW - bw - edge);
                var top = bounds.Y - bh - gap;
                if (top < edge)
                {
                    var below = bounds.Y + bounds.Height + gap;
                    top = pageH <= 0 || below + bh <= pageH - edge ? below : bounds.Y + gap;
                }
                Canvas.SetLeft(bar, left);
                Canvas.SetTop(bar, top);
                bar.Visibility = Visibility.Visible;
            }
        }

        if (_snapPreview is null) return;

        if (preview && !lineMode)
        {
            var previewOutline = shape.Outline();
            var pts = new PointCollection();
            foreach (var p in previewOutline) pts.Add(p);
            _snapPreview.Points = pts;
            _snapPreview.StrokeThickness = 1.4 / zoom;
            _snapPreview.Visibility = Visibility.Visible;
        }
        else
        {
            // 直线拖动时原笔迹本身已经跟着手指实时变形，不再叠一条细轮廓预览
            _snapPreview.Visibility = Visibility.Collapsed;
        }
    }

    // ---- 拖角改大小 ----

    /// <summary>三角形在顶点 v 处的内角（度）。</summary>
    private static double TriangleAngleDeg(Point prev, Point v, Point next)
    {
        var ax = prev.X - v.X;
        var ay = prev.Y - v.Y;
        var bx = next.X - v.X;
        var by = next.Y - v.Y;
        var al = Math.Sqrt(ax * ax + ay * ay);
        var bl = Math.Sqrt(bx * bx + by * by);
        if (al < 1e-6 || bl < 1e-6) return 0;
        var cos = Math.Clamp((ax * bx + ay * by) / (al * bl), -1, 1);
        return Math.Acos(cos) * 180 / Math.PI;
    }

    /// <summary>三角形拖顶点时保证它和另外两个顶点的距离不小于最小边长。</summary>
    private static Point ClampTriangleVertex(SnapShape shape, int index, Point p)
    {
        for (var i = 0; i < shape.Vertices.Count; i++)
        {
            if (i == index) continue;
            var o = shape.Vertices[i];
            var dx = p.X - o.X;
            var dy = p.Y - o.Y;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len > 0.001 && len < SnapMinSize)
                p = new Point(o.X + dx / len * SnapMinSize,
                              o.Y + dy / len * SnapMinSize);
        }
        return p;
    }

    private void SnapDotPressed(int corner, object sender, PointerRoutedEventArgs e)
    {
        if (_snapShape is null || _snapPage is null) return;
        if (sender is not Canvas handle) return;

        // 切过标签的话这一页已经不在当前会话里了：此时再按页号找容器会改到另一本文档
        if (_active is not { } session || !session.Pages.Contains(_snapPage))
        {
            HideSnapHandles();
            return;
        }

        e.Handled = true;
        handle.CapturePointer(e.Pointer);

        _snapDrag = true;
        _snapDragCorner = corner;
        _snapDragShape = _snapShape;
        _snapDragStart = _snapShape.Bounds();
        _snapDragOrigin = ToPagePoint(_snapPage, e.GetCurrentPoint(Viewport).Position);
        _snapDragPointer = e.Pointer.PointerId;
        _snapConsumedPointer = e.Pointer.PointerId;
        _snapVertexMode = false;
        _snapRotateMode = false;
        _snapDragRotateDelta = 0;
        _snapDragTargetPoint = _snapDragOrigin;
        _snapLineAlign = 0;
        _snapLiveLine = false;
        _snapMoveMode = false;

        // 直线：这一角就是端点编号（0=起点 1=终点），拖动走端点路径
        _snapLineMode = _snapShape.Kind == SnapKind.Line && _snapShape.Vertices.Count >= 2;
        _snapDragLinePoint = _snapLineMode
            ? _snapShape.Vertices[Math.Min(corner, _snapShape.Vertices.Count - 1)]
            : default;

        // 1.2.11：直线模式下收集当前页的其它直线作为「垂直」参考，
        // 一次收集、整段拖动只读，避免每帧遍历墨迹。
        if (_snapLineMode) CollectSnapReferenceLines();

        // 三角形：这一角就是顶点编号 0..2，拖动只改这个顶点。
        _snapVertexMode = _snapShape.Kind == SnapKind.Triangle
                          && corner < _snapShape.Vertices.Count;
        if (_snapVertexMode)
            _snapDragTargetPoint = _snapShape.Vertices[corner];
        InkProbe.Log($"SNAP dot down corner={corner} kind={_snapShape.Kind} vertex={_snapVertexMode}");

        RestartSnapIdle();
    }

    /// <summary>
    /// 视口统一转来的拖动（手柄 host 的 PointerMoved 在部分设备/命中路径下收不到；
    /// Viewport 是 handledEventsToo，移动事件一定能到这里）。端点手柄不再单独挂
    /// PointerMoved，免得一次移动进来跑两遍重活。
    /// </summary>
    private void SnapHandleMoveFromViewport(Point view)
    {
        if (!_snapDrag || _snapPage is null || _snapDragShape is null) return;
        RestartSnapIdle();
        var local = ToPagePoint(_snapPage, view);
        if (_snapMoveMode) ApplySnapMovePoint(local);
        else if (_snapRotateMode) ApplySnapRotatePoint(local);
        else ApplySnapDragPoint(local);
    }

    /// <summary>
    /// 漏在选中直线本体上的指针按下：开始整条平移。
    /// 命中区按屏幕 22px 换算到页面坐标（随缩放反向变化），整条线中线±tol 内都算按住。
    /// </summary>
    private bool TryBeginSnapBodyDrag(PageView page, PointerRoutedEventArgs e)
    {
        if (_snapShape is not { Kind: SnapKind.Line } line || line.Vertices.Count < 2) return false;
        if (!ReferenceEquals(_snapPage, page)) return false;
        if (_active is not { } session || !session.Pages.Contains(page)) return false;

        var local = ToPagePoint(page, e.GetCurrentPoint(Viewport).Position);
        var zoom = _zoom > 0 ? _zoom : 1;
        var tol = Math.Max(12.0, 22.0 / zoom);
        if (DistanceToSegment(local, line.Vertices[0], line.Vertices[1]) > tol) return false;

        _snapDrag = true;
        _snapDragCorner = -1;
        _snapDragShape = line;
        _snapDragStart = line.Bounds();
        _snapDragOrigin = local;
        _snapDragTargetPoint = local;
        _snapDragPointer = e.Pointer.PointerId;
        _snapConsumedPointer = e.Pointer.PointerId;
        _snapLineMode = false;
        _snapVertexMode = false;
        _snapRotateMode = false;
        _snapMoveMode = true;
        _snapMoveDelta = default;
        _snapLineAlign = 0;
        _snapLiveLine = false;
        HideSnapGuides();
        try { Viewport.CapturePointer(e.Pointer); } catch { }
        InkProbe.Log($"SNAP move down at=({local.X:F0},{local.Y:F0})");
        RestartSnapIdle();
        return true;
    }

    /// <summary>整条平移拖动：原笔迹用 PointTransform 跟着手指走，手柄 / 工具条同步。</summary>
    private void ApplySnapMovePoint(Point local)
    {
        if (_snapDragShape is not { } shape) return;
        var dx = local.X - _snapDragOrigin.X;
        var dy = local.Y - _snapDragOrigin.Y;
        _snapMoveDelta = new Point(dx, dy);
        var live = System.Numerics.Matrix3x2.CreateTranslation((float)dx, (float)dy);
        foreach (var stroke in _snapInk)
        {
            try { stroke.PointTransform = live; } catch { }
        }
        _snapLiveLine = true;
        UpdateSnapVisual(shape.Translated(dx, dy), preview: true);
    }

    private void ApplySnapDragPoint(Point local)
    {

        // ---- 直线：端点跟手，另一端固定 ----
        if (_snapLineMode && _snapDragShape is { Kind: SnapKind.Line } lineShape
            && lineShape.Vertices.Count >= 2)
        {
            var other = _snapDragCorner == 0 ? lineShape.Vertices[1] : lineShape.Vertices[0];

            // 拖得太短就没意义了：把端点沿当前方向顶到最小长度
            var dx = local.X - other.X;
            var dy = local.Y - other.Y;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len > 0.001 && len < SnapMinSize)
                local = new Point(other.X + dx / len * SnapMinSize,
                                  other.Y + dy / len * SnapMinSize);

            // 1.2.11：吸附到水平 / 竖直 / 与已有直线垂直，并亮出虚线辅助线
            local = ApplyLineAlignment(other, local);

            _snapDragLinePoint = local;

            // 原笔迹本身跟着手指实时旋转 / 伸缩：PointTransform 只是渲染期的仿射变换，
            // 不改点位数据、不进撤销栈（抬手时 EndSnapDrag 再按最终端点重建真笔迹）。
            // 以前只动一根细轮廓预览、原笔迹钉在原地，拖起来像卡住，还多出一条
            // 旧位置的黑线看着像「基准线跑偏」。
            var from = lineShape.Vertices[Math.Min(_snapDragCorner, lineShape.Vertices.Count - 1)];
            var live = LineEndpointTransform(other, from, local);
            foreach (var stroke in _snapInk)
            {
                try { stroke.PointTransform = live; } catch { }
            }
            _snapLiveLine = true;

            UpdateSnapVisual(lineShape.WithLineEndpoint(_snapDragCorner, local), preview: true);
            return;
        }

        // ---- 三角形：只拖动的那个顶点跟手，另外两个顶点固定 ----
        if (_snapVertexMode && _snapDragShape is { Kind: SnapKind.Triangle } triShape
            && _snapDragCorner < triShape.Vertices.Count)
        {
            local = ClampTriangleVertex(triShape, _snapDragCorner, local);
            _snapDragTargetPoint = local;
            UpdateSnapVisual(triShape.WithVertex(_snapDragCorner, local), preview: true);
            return;
        }

        // ---- 矩形：实际角点跟手，对角固定，保持旋转角 ----
        if (_snapDragShape is { Kind: SnapKind.Rect } rectShape)
        {
            _snapDragTargetPoint = local;
            UpdateSnapVisual(rectShape.ResizedFromCorner(_snapDragCorner, local), preview: true);
            return;
        }

        var dx2 = local.X - _snapDragOrigin.X;
        var dy2 = local.Y - _snapDragOrigin.Y;

        var left = _snapDragStart.X;
        var top = _snapDragStart.Y;
        var right = _snapDragStart.X + _snapDragStart.Width;
        var bottom = _snapDragStart.Y + _snapDragStart.Height;

        switch (_snapDragCorner)
        {
            case 0: left += dx2; top += dy2; break;      // 左上
            case 1: right += dx2; top += dy2; break;     // 右上
            case 2: right += dx2; bottom += dy2; break;  // 右下
            default: left += dx2; bottom += dy2; break;  // 左下
        }

        // 对角固定：拖过了就翻面，但尺寸不许小于下限
        var target = new Rect(
            Math.Min(left, right), Math.Min(top, bottom),
            Math.Max(SnapMinSize, Math.Abs(right - left)),
            Math.Max(SnapMinSize, Math.Abs(bottom - top)));

        UpdateSnapVisual(_snapDragShape.Resized(target), preview: true);
    }

    // ---- 1.2.11：直线对齐辅助线 ----

    /// <summary>
    /// 收集当前页「其它直线」的首尾点当垂直参考。只认近似直线（首尾距离 / 弧长 ≥ 0.98），
    /// 排除正在调整的这一笔（_snapInk 里的 stroke）。按下端点手柄时调一次。
    /// </summary>
    private void CollectSnapReferenceLines()
    {
        _snapRefLines.Clear();
        var container = LayerContainerOf(_snapPageIndex, _snapLayerId);
        if (container is null) return;

        var excluded = new HashSet<long>();
        foreach (var s in _snapInk) excluded.Add(s.Id);

        foreach (var stroke in container.GetStrokes())
        {
            if (excluded.Contains(stroke.Id)) continue;
            var pts = stroke.GetInkPoints();
            if (pts.Count < 2) continue;

            var a = pts[0].Position;
            var b = pts[^1].Position;
            var chord = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            if (chord < 8) continue;

            // 弧长：点串总长。弦/弧接近 1 才当成直线（弯曲线不算垂直参考）
            double arc = 0;
            for (var i = 1; i < pts.Count; i++)
            {
                var ax = pts[i].Position.X - pts[i - 1].Position.X;
                var ay = pts[i].Position.Y - pts[i - 1].Position.Y;
                arc += Math.Sqrt(ax * ax + ay * ay);
            }
            if (arc < 1 || chord / arc < 0.98) continue;

            _snapRefLines.Add((a, b));
        }
        InkProbe.Log($"SNAP ref-lines collected={_snapRefLines.Count}");
    }

    /// <summary>
    /// 直线端点拖动时给原笔迹用的仿射变换：固定 anchor 不动，把 from 映射到 to
    /// （等价于绕 anchor 旋转并等比缩放）。InkStroke.PointTransform 只影响渲染，
    /// 不改点位，抬手后 EndSnapDrag 会按最终端点重建新笔迹。
    /// </summary>
    private static System.Numerics.Matrix3x2 LineEndpointTransform(Point anchor, Point from, Point to)
    {
        var vx = from.X - anchor.X;
        var vy = from.Y - anchor.Y;
        var wx = to.X - anchor.X;
        var wy = to.Y - anchor.Y;
        var v2 = vx * vx + vy * vy;
        if (v2 < 1e-9) return System.Numerics.Matrix3x2.Identity;

        // 复数除法 (wx + i·wy) / (vx + i·vy) = 缩放·cosθ + i·缩放·sinθ
        var cs = (vx * wx + vy * wy) / v2;
        var sn = (vx * wy - vy * wx) / v2;
        var m31 = anchor.X - (anchor.X * cs - anchor.Y * sn);
        var m32 = anchor.Y - (anchor.X * sn + anchor.Y * cs);
        return new System.Numerics.Matrix3x2((float)cs, (float)sn, (float)-sn, (float)cs,
                                              (float)m31, (float)m32);
    }

    /// <summary>
    /// 把拖动端点吸附到最近的对齐目标，并画虚线提示。返回吸附后的端点。
    /// 优先级：与已有直线垂直 > 水平 > 竖直（垂直最能体现用户意图）。
    /// 已吸住的轴用更宽的退出门槛（回滞），避免停在临界角时对齐线来回跑、线看着「跑偏」。
    /// </summary>
    private Point ApplyLineAlignment(Point anchor, Point raw)
    {
        HideSnapGuides();
        var dx = raw.X - anchor.X;
        var dy = raw.Y - anchor.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.001) { _snapLineAlign = 0; return raw; }

        var ux = dx / len;
        var uy = dy / len;                       // 当前单位方向
        var tol = Math.Sin(SnapGuideTolDeg * Math.PI / 180.0);
        var tolHold = Math.Sin(SnapGuideHoldDeg * Math.PI / 180.0);
        var prev = _snapLineAlign;

        // ---- 与已有直线垂直：|当前方向 · 参考方向| < sin(tol) ----
        var bestPerp = double.MaxValue;
        (Point A, Point B)? bestLine = null;
        foreach (var (ra, rb) in _snapRefLines)
        {
            var rx = rb.X - ra.X;
            var ry = rb.Y - ra.Y;
            var rl = Math.Sqrt(rx * rx + ry * ry);
            if (rl < 1) continue;
            var dot = Math.Abs(ux * (rx / rl) + uy * (ry / rl));
            if (dot < bestPerp) { bestPerp = dot; bestLine = (ra, rb); }
        }
        if (bestPerp < (prev == 1 ? tolHold : tol) && bestLine is { } refLine)
        {
            _snapLineAlign = 1;
            // 把当前方向投影到参考线的垂线上，保持长度不变
            var rx = refLine.B.X - refLine.A.X;
            var ry = refLine.B.Y - refLine.A.Y;
            var rl = Math.Sqrt(rx * rx + ry * ry);
            var pnx = -ry / rl;                  // 参考线法向
            var pny = rx / rl;
            if (ux * pnx + uy * pny < 0) { pnx = -pnx; pny = -pny; }  // 取同向

            var snapped = new Point(anchor.X + pnx * len, anchor.Y + pny * len);
            // 参考线两端延长，让「垂直」关系一眼可见
            var pad = Math.Max(50, len * 0.5);
            var UR = new Point(rx / rl, ry / rl);
            var ga = new Point(refLine.A.X - UR.X * pad, refLine.A.Y - UR.Y * pad);
            var gb = new Point(refLine.B.X + UR.X * pad, refLine.B.Y + UR.Y * pad);
            ShowSnapGuideLine(ga, gb, "垂直 90°");
            return snapped;
        }

        // ---- 水平：竖直分量足够小。虚线覆盖两端并各延伸一段（支持反向拖）----
        if (Math.Abs(uy) < (prev == 2 ? tolHold : tol))
        {
            _snapLineAlign = 2;
            var snapped = new Point(raw.X, anchor.Y);
            var pad = Math.Max(40, len * 0.35);
            ShowSnapGuideLine(new Point(Math.Min(anchor.X, raw.X) - pad, anchor.Y),
                              new Point(Math.Max(anchor.X, raw.X) + pad, anchor.Y), "水平 0°");
            return snapped;
        }

        // ---- 竖直：水平分量足够小 ----
        if (Math.Abs(ux) < (prev == 3 ? tolHold : tol))
        {
            _snapLineAlign = 3;
            var snapped = new Point(anchor.X, raw.Y);
            var pad = Math.Max(40, len * 0.35);
            ShowSnapGuideLine(new Point(anchor.X, Math.Min(anchor.Y, raw.Y) - pad),
                              new Point(anchor.X, Math.Max(anchor.Y, raw.Y) + pad), "竖直 90°");
            return snapped;
        }

        _snapLineAlign = 0;
        return raw;
    }

    private void ShowSnapGuideLine(Point a, Point b, string label)
    {
        if (_snapGuideLayer is null || _snapGuideLines.Count == 0) return;
        var line = _snapGuideLines[0];
        line.X1 = a.X; line.Y1 = a.Y;
        line.X2 = b.X; line.Y2 = b.Y;
        line.Visibility = Visibility.Visible;

        for (var i = 1; i < _snapGuideLines.Count; i++)
            _snapGuideLines[i].Visibility = Visibility.Collapsed;

        if (_snapGuideLabel is not null)
        {
            _snapGuideLabel.Text = label;
            Canvas.SetLeft(_snapGuideLabel, (a.X + b.X) / 2 + 6);
            Canvas.SetTop(_snapGuideLabel, (a.Y + b.Y) / 2 - 20);
            _snapGuideLabel.Visibility = Visibility.Visible;
        }
        _snapGuideLayer.Visibility = Visibility.Visible;
    }

    private void HideSnapGuides()
    {
        if (_snapGuideLayer is not null) _snapGuideLayer.Visibility = Visibility.Collapsed;
        if (_snapGuideLabel is not null) _snapGuideLabel.Visibility = Visibility.Collapsed;
        foreach (var line in _snapGuideLines) line.Visibility = Visibility.Collapsed;
    }

    private void SnapDotReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Canvas handle) handle.ReleasePointerCapture(e.Pointer);
        EndSnapDrag(commit: true);
        e.Handled = true;
    }

    // ---- 三角形 / 矩形旋转 ----

    private void SnapRotatePressed(object sender, PointerRoutedEventArgs e)
    {
        if (_snapShape is null || _snapPage is null) return;
        if (_snapShape.Kind is not (SnapKind.Triangle or SnapKind.Rect)) return;
        if (sender is not Canvas handle) return;

        if (_active is not { } session || !session.Pages.Contains(_snapPage))
        {
            HideSnapHandles();
            return;
        }

        e.Handled = true;
        handle.CapturePointer(e.Pointer);

        _snapDrag = true;
        _snapDragCorner = -1;
        _snapDragShape = _snapShape;
        _snapDragStart = _snapShape.Bounds();
        _snapDragOrigin = ToPagePoint(_snapPage, e.GetCurrentPoint(Viewport).Position);
        _snapDragPointer = e.Pointer.PointerId;
        _snapConsumedPointer = e.Pointer.PointerId;
        _snapLineMode = false;
        _snapVertexMode = false;
        _snapMoveMode = false;
        _snapRotateMode = true;
        _snapDragRotateDelta = 0;
        _snapDragTargetPoint = _snapDragOrigin;
        _snapRotateCenter = _snapShape.C;
        _snapRotateStartAngle = Math.Atan2(_snapDragOrigin.Y - _snapRotateCenter.Y,
                                           _snapDragOrigin.X - _snapRotateCenter.X);
        _snapRotateMoves = 0;
        InkProbe.Log($"SNAP rotate down kind={_snapShape.Kind} at=({_snapDragOrigin.X:F0},{_snapDragOrigin.Y:F0})");
        RestartSnapIdle();
    }

    private void SnapRotateMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_snapDrag || !_snapRotateMode || _snapPage is null || _snapDragShape is null) return;
        if (e.Pointer.PointerId != _snapDragPointer) return;

        var local = ToPagePoint(_snapPage, e.GetCurrentPoint(Viewport).Position);
        ApplySnapRotatePoint(local);
        e.Handled = true;
    }

    private void ApplySnapRotatePoint(Point local)
    {
        var angle = Math.Atan2(local.Y - _snapRotateCenter.Y,
                               local.X - _snapRotateCenter.X);
        _snapDragRotateDelta = angle - _snapRotateStartAngle;
        if (++_snapRotateMoves == 1)
            InkProbe.Log($"SNAP rotate first-move delta={_snapDragRotateDelta:0.##}");
        UpdateSnapVisual(_snapDragShape.Rotated(_snapDragRotateDelta), preview: true);
    }

    private void SnapRotateReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Canvas handle) handle.ReleasePointerCapture(e.Pointer);
        InkProbe.Log($"SNAP rotate release moves={_snapRotateMoves} delta={_snapDragRotateDelta:0.##}");
        EndSnapDrag(commit: true);
        e.Handled = true;
    }

    private void CancelSnapDrag()
    {
        _snapDrag = false;
        _snapDragShape = null;
        _snapDragPointer = 0;
        _snapLineMode = false;
        _snapVertexMode = false;
        _snapRotateMode = false;
        _snapDragRotateDelta = 0;
        _snapLineAlign = 0;
        _snapMoveMode = false;
        _snapMoveDelta = default;
        // 直线拖动的实时变形只是渲染期 PointTransform，取消 / 收尾时恢复成点位原样
        if (_snapLiveLine)
        {
            foreach (var stroke in _snapInk)
            {
                try { stroke.PointTransform = System.Numerics.Matrix3x2.Identity; } catch { }
            }
            _snapLiveLine = false;
        }
        HideSnapGuides();
        _snapRefLines.Clear();
    }

    /// <summary>松手：按最终包围盒重建笔迹，整段拖动记一步撤销。</summary>
    private void EndSnapDrag(bool commit)
    {
        if (!_snapDrag) return;
        _snapDrag = false;
        HideSnapGuides();
        _snapRefLines.Clear();

        if (!commit || _snapDragShape is null || _snapPage is null)
        {
            CancelSnapDrag();
            return;
        }

        // 直线：按拖动后的端点重建；其余：按最终包围盒重建
        SnapShape final;
        if (_snapMoveMode)
        {
            // 只是轻点了一下直线、没真的拖动：不重建笔迹、不记撤销，选中状态保持
            if (Math.Abs(_snapMoveDelta.X) < 0.75 && Math.Abs(_snapMoveDelta.Y) < 0.75)
            {
                CancelSnapDrag();
                if (_snapShape is { } same) UpdateSnapVisual(same, preview: false);
                return;
            }
            final = _snapDragShape.Translated(_snapMoveDelta.X, _snapMoveDelta.Y);
        }
        else if (_snapVertexMode && _snapDragShape is { Kind: SnapKind.Triangle } vertexShape
            && _snapDragCorner < vertexShape.Vertices.Count)
        {
            final = vertexShape.WithVertex(_snapDragCorner, _snapDragTargetPoint);
        }
        else if (_snapRotateMode)
        {
            final = _snapDragShape.Rotated(_snapDragRotateDelta);
        }
        else if (_snapLineMode && _snapDragShape is { Kind: SnapKind.Line } lineShape
            && lineShape.Vertices.Count >= 2)
        {
            final = lineShape.WithLineEndpoint(_snapDragCorner, _snapDragLinePoint);
        }
        else if (_snapDragShape is { Kind: SnapKind.Rect } rectShape)
        {
            final = rectShape.ResizedFromCorner(_snapDragCorner, _snapDragTargetPoint);
        }
        else
        {
            final = _snapDragShape.Resized(CurrentSnapDragBounds());
        }

        var container = LayerContainerOf(_snapPageIndex, _snapLayerId);
        if (container is null)
        {
            CancelSnapDrag();
            return;
        }

        // 拖动中挂上去的 PointTransform 只是渲染用，重建 / 记撤销之前必须还原，
        // 否则进了 UndoStep.Removed 的旧笔迹带着变形，撤销回来位置会歪。
        if (_snapLiveLine)
        {
            foreach (var stroke in _snapInk)
            {
                try { stroke.PointTransform = System.Numerics.Matrix3x2.Identity; } catch { }
            }
            _snapLiveLine = false;
        }

        var before = _snapInk;
        var after = BuildSnapInk(final, CloneAttributes(before.Count > 0
            ? before[0].DrawingAttributes
            : CurrentInkAttributes()));

        try
        {
            if (before.Count > 0) RemoveStrokes(container, before);
            if (after.Count > 0) container.AddStrokes(after);
        }
        catch (Exception ex)
        {
            InkProbe.Log($"SNAP resize fail {ex.GetType().Name} {ex.Message}");
            CancelSnapDrag();
            return;
        }

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = _snapPageIndex,
                LayerId = _snapLayerId,
                Added = after,
                Removed = before
            });
        }

        _snapInk = after;
        _snapShape = final;
        _snapDragShape = null;
        _snapLiveLine = false;
        _snapLineAlign = 0;
        _snapMoveMode = false;
        _snapMoveDelta = default;

        UpdateSnapVisual(final, preview: false);
        RestartSnapIdle();

        if (_active is { } session) session.Dirty.Add(_snapPageIndex);
        ScheduleSave();
        InkProbe.Log($"SNAP resize {final.Kind} bounds={CurrentSnapDragBounds()}");
    }

    private Rect CurrentSnapDragBounds()
    {
        if (_snapFrame is null || _snapFrame.Points.Count < 4) return new Rect(0, 0, SnapMinSize, SnapMinSize);

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in _snapFrame.Points)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        return new Rect(minX, minY, Math.Max(SnapMinSize, maxX - minX), Math.Max(SnapMinSize, maxY - minY));
    }

    /// <summary>收起缩放框。笔迹原样留着——这里只关 UI，不改内容。</summary>
    private void HideSnapHandles()
    {
        _snapIdleTimer?.Stop();
        CancelSnapDrag();
        HideSnapLiveOverlay();
        HideSnapGuides();

        var page = _snapPage;

        if (page?.SnapLayer is { } layer)
            layer.Visibility = Visibility.Collapsed;

        if (_snapPreview is not null) _snapPreview.Visibility = Visibility.Collapsed;

        _snapPage = null;
        _snapShape = null;
        _snapInk = [];
        _snapConsumedPointer = uint.MaxValue;
        _snapBarPressed = false;

        // 把笔还给墨迹层，否则这一页会一直写不出字
        if (page is not null) ApplyPenInputTo(page);
    }

    private static string SnapKindName(SnapKind kind) => kind switch
    {
        SnapKind.Line => "直线",
        SnapKind.Ellipse => "圆",
        SnapKind.Rect => "矩形",
        SnapKind.Triangle => "三角形",
        _ => "图形"
    };

    /// <summary>删除当前选中的一笔成型 / 图形工具直线（可撤销）。</summary>
    private void DeleteSnapSelection()
    {
        if (_snapPage is not { } page) return;
        var removed = _snapInk.ToList();
        if (removed.Count == 0) return;

        if (page.Container is { } container) RemoveStrokes(container, removed);
        foreach (var s in removed) page.BeautifySettled.Remove(s.Id);

        Record(new UndoStep
        {
            Page = _snapPageIndex,
            LayerId = _snapLayerId,
            Removed = removed
        });
        MarkDirty(_snapPageIndex);
        InkProbe.Log($"SNAP delete strokes={removed.Count}");
        HideSnapHandles();
    }

    // ==================== 笔尖真实点串（0.9.6 主通道）====================
    //
    // 0.9.5 用 GetCursorPos 猜笔尖位置，真机上翻车：手写笔尖不驱动系统光标，
    // 于是这一笔的点串是空的（或停在别处），自绘线画不出来，湿墨又被藏了。
    //
    // 其实项目里早就有一条能用的通道：MainWindow.Ink.cs 给 page.Frame 挂了
    // AddHandler(PointerMovedEvent, handledEventsToo:true)（本来用于书写自动滚动），
    // 即使 InkPresenter 把指针事件标成已处理，XAML 层照样收得到，
    // e.GetCurrentPoint(Viewport).Position 就是真正的笔尖位置。
    // 这里只「读」，不改事件、不抢指针、不碰墨迹层，书写手感零影响。

    /// <summary>新的一笔开始：丢掉上一笔的点串（两条通道都清）。</summary>
    private void ResetLivePenPoints()
    {
        _livePenPts.Clear();
        _snapPenTransform = null;
        lock (_inkThreadLock) _inkThreadPts.Clear();
    }

    /// <summary>由 page.Frame 的 PointerPressed / PointerMoved 调用，记一个笔尖点（页内 DIP）。</summary>
    private void RecordLivePenPoint(PageView page, PointerRoutedEventArgs e)
    {
        if (!SnapArmed) return;
        if (e.Pointer.PointerDeviceType is not (Microsoft.UI.Input.PointerDeviceType.Pen
                                                or Microsoft.UI.Input.PointerDeviceType.Mouse)) return;

        try
        {
            var pointer = e.GetCurrentPoint(Viewport);

            // 只在「笔真的按在纸上」时记点：StrokeInput 事件链在部分机器上整条静默
            // （0.9.0 的老问题），所以同时看 XAML 的按下状态和指针自身的接触状态。
            var contact = pointer.Properties.IsLeftButtonPressed;
            if (!_snapStrokeActive && !_writingDown && !contact) return;

            var view = pointer.Position;
            _snapPenTransform ??= Viewport.TransformToVisual(page.Frame);
            var p = _snapPenTransform.TransformPoint(view);

            AddLivePenPoint(p);
        }
        catch
        {
            // 坐标换算偶发失败就跳过这一拍，绝不能影响书写
        }
    }

    /// <summary>形状识别用的点串：XAML 笔尖 → 光标轨迹 → 墨水线程中间点。</summary>
    private List<Point> LiveStrokePoints(PageView page)
    {
        // 自检开关：强制只用墨水线程中间点，验证坐标换算在真机同款链路上对不对
        if (Environment.GetEnvironmentVariable("FOCUSNOTE_FORCE_MID") == "1")
            return InkThreadPagePoints(page);

        if (_livePenPts.Count >= 8) return [.. _livePenPts];

        var cursor = CursorPagePoints(page);
        if (cursor.Count >= 8) return cursor;

        // 真机笔：光标只有一个点，XAML 一个点都没有 —— 全靠这条
        var mid = InkThreadPagePoints(page);
        if (mid.Count >= 8) return mid;
        return cursor.Count > 0 ? cursor : mid;
    }

    /// <summary>
    /// 把墨水线程采到的中间点换成页面坐标（只能在 UI 线程调用）。
    /// PointerPoint.Position 是窗口客户区 DIP，减去视口在窗口里的原点，
    /// 就和 e.GetCurrentPoint(Viewport).Position 是同一套坐标。
    /// </summary>
    private List<Point> InkThreadPagePoints(PageView page)
    {
        List<Point> raw;
        lock (_inkThreadLock) raw = [.. _inkThreadPts];

        var pts = new List<Point>(raw.Count);
        if (raw.Count == 0) return pts;

        Point vpOrigin;
        try
        {
            vpOrigin = Viewport.TransformToVisual(Root).TransformPoint(new Point(0, 0));
        }
        catch
        {
            return pts;
        }

        foreach (var r in raw)
            pts.Add(ToPagePoint(page, new Point(r.X - vpOrigin.X, r.Y - vpOrigin.Y)));

        return pts;
    }

    // ==================== 光标实时点跟踪（0.9.6 起仅作兜底）====================
    //
    // 实时变形需要「笔还在纸上」时的点串，四条常规路全堵死（均实测）：
    //   1) 湿笔迹读不到（StrokeContainer 在笔没抬前一笔都没有）；
    //   2) StrokeContinued 事件拿不到 payload（CurrentPoint 抛 0x80004021，未实现）；
    //   3) UnprocessedInput 在 WinUI3 桌面一条不触发；
    //   4) WM_POINTER 到不了任何我们能钩的窗口（顶层/内容岛/InputSite 都试过，
    //      ContentSite 的输入不走 Win32 指针消息）。
    //
    // 第五条路：GetCursorPos 后台轮询，5ms 一拍记屏幕坐标。
    // 0.9.6 更正：这一条**在真机手写笔上不成立**（笔尖不驱动系统光标，0.9.5 就栽在这），
    // 已降为兜底，主通道是上面的 XAML PointerMoved。保留它是因为鼠标书写的机器
    // （无笔设备、自检脚本）上它仍然准确，而且只读不写，零副作用。
    // 时机仍由 StrokeInput 的「多久没有新点」驱动；替换由 TrySnapStroke 在抬笔时做。

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerInfo(uint pointerId, out Win32PointerInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32PointerInfo
    {
        public uint PointerType;
        public uint PointerId;
        public uint FrameId;
        public uint PointerFlags;
        public IntPtr SourceDevice;
        public IntPtr HwndTarget;
        public NativePoint PixelLocation;
        public NativePoint HimetricLocation;
        public NativePoint PixelLocationRaw;
        public NativePoint HimetricLocationRaw;
        public uint Time;
        public uint HistoryCount;
        public int InputState;
        public uint KeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    private const uint WmPointerDown = 0x0246;
    private const uint WmPointerUpdate = 0x0245;
    private const uint PointerFlagInContact = 0x00000004;
    private static readonly bool SnapPointerDiag =
        Environment.GetEnvironmentVariable("FOCUSNOTE_SNAP_POINTER_DIAG") == "1";
    private static int _snapPointerSeen;
    private static int _snapSubclassMsgSeen;
    private Microsoft.UI.Input.InputPointerSource? _inputPointerSource;
    private int _inputPointerLogged;

    /// <summary>
    /// Windows App SDK 的窗口级指针事件源。InkPresenter 吃掉的钢笔事件在这里仍能拿到
    /// 真实笔尖坐标和 PointerId，不需要把书写渲染改成自绘。
    /// </summary>
    private void HookInputPointerSource()
    {
        try
        {
            if (_inputPointerSource is not null) return;
            var source = Microsoft.UI.Input.InputPointerSource.GetForWindowId(AppWindow.Id);
            _inputPointerSource = source;
            source.PointerPressed += (_, e) => InputPointerDiag("down", e);
            source.PointerMoved += (_, e) => InputPointerDiag("move", e);
            source.PointerReleased += (_, e) => InputPointerDiag("up", e);
            InkProbe.Log("SNAP input-pointer-source hooked");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"SNAP input-pointer-source fail {ex.GetType().Name} {ex.Message}");
        }
    }

    private void InputPointerDiag(string stage, Microsoft.UI.Input.PointerEventArgs e)
    {
        try
        {
            if (_inputPointerLogged >= 30) return;
            _inputPointerLogged++;
            var cp = e.CurrentPoint;
            InkProbe.Log($"SNAP input-source {stage} id={cp.PointerId} "
                         + $"pos=({cp.Position.X:F0},{cp.Position.Y:F0}) "
                         + $"type={cp.PointerDeviceType} contact={cp.IsInContact}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"SNAP input-source {stage} read fail {ex.GetType().Name}");
        }
    }

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);


    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private SubclassProc? _snapPointerSubclass;
    private readonly HashSet<IntPtr> _snapPointerHooked = [];
    private static readonly UIntPtr SnapPointerSubclassId = new(0x1A5F);

    /// <summary>
    /// WinUI 内容在子窗口（DesktopChildSiteBridge）里，WM_POINTER 不一定发给顶层窗口。
    /// 给顶层和所有子窗口都挂上子类化，手写笔坐标才能稳定进来。
    /// </summary>
    private void InstallSnapPointerHook()
    {
        try
        {
            _snapPointerSubclass ??= SnapPointerSubclass;
            var pfn = Marshal.GetFunctionPointerForDelegate(_snapPointerSubclass);

            void HookOne(IntPtr h)
            {
                if (h == IntPtr.Zero || _snapPointerHooked.Contains(h)) return;
                if (SetWindowSubclass(h, pfn, SnapPointerSubclassId, IntPtr.Zero))
                    _snapPointerHooked.Add(h);
            }

            HookOne(_hwnd);
            EnumChildWindows(_hwnd, (h, _) =>
            {
                HookOne(h);
                return true;
            }, IntPtr.Zero);
            InkProbe.Log($"SNAP pointer hook hwnds={_snapPointerHooked.Count}");
        }
        catch
        {
            // 挂不上只影响按住识别，不影响书写
        }
    }

    private IntPtr SnapPointerSubclass(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        try
        {
            if (SnapPointerDiag)
            {
                var seen = Interlocked.Increment(ref _snapSubclassMsgSeen);
                if (seen <= 12)
                    InkProbe.Log($"SNAP subclass msg=0x{uMsg:X} hwnd=0x{hWnd.ToInt64():X} w=0x{wParam.ToInt64():X}");
            }
            if (uMsg == WmPointerDown || uMsg == WmPointerUpdate)
                OnWin32PenPointer(wParam);
        }
        catch
        {
            // 窗口回调里不抛异常
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    /// <summary>
    /// 手写笔的真实坐标通道：真机上 InkPresenter 的 StrokeInput 坐标经常读不到，
    /// XAML 指针和系统光标也未必跟着动；但 WM_POINTER 更新仍会到窗口。
    /// 这里从窗口子类化回调里取笔尖位置，喂给停顿判定和实时变形。
    /// </summary>
    private void OnWin32PenPointer(IntPtr wParam)
    {
        try
        {
            var pointerId = (uint)(wParam.ToInt64() & 0xFFFF);
            if (!GetPointerInfo(pointerId, out var info))
            {
                if (SnapPointerDiag) InkProbe.Log($"SNAP win32-pointer fail id={pointerId}");
                return;
            }
            // 正常路径只在前几次（尤其是手写笔）记一条，方便真机排查；
            // FOCUSNOTE_SNAP_POINTER_DIAG=1 时才每一条都记。
            var seen = info.PointerType == 3 ? Interlocked.Increment(ref _snapPointerSeen) : 0;
            if (SnapPointerDiag || (info.PointerType == 3 && seen <= 3))
                InkProbe.Log($"SNAP win32-pointer id={pointerId} type={info.PointerType} "
                             + $"flags=0x{info.PointerFlags:X} active={_snapStrokeActive} "
                             + $"armed={SnapArmed} target=0x{info.HwndTarget.ToInt64():X}");

            if (!SnapArmed || !_snapStrokeActive) return;
            if (_snapStrokePage is not { } page) return;
            if (info.PointerType != 3) return;   // PT_PEN
            if ((info.PointerFlags & PointerFlagInContact) == 0) return;

            var pt = new NativePoint { X = info.PixelLocation.X, Y = info.PixelLocation.Y };
            if (!ScreenToClient(_hwnd, ref pt)) return;

            var scale = Root.XamlRoot?.RasterizationScale ?? 1;
            Point vpOrigin;
            try
            {
                vpOrigin = Viewport.TransformToVisual(Root).TransformPoint(new Point(0, 0));
            }
            catch
            {
                return;
            }

            var view = new Point(pt.X / scale - vpOrigin.X, pt.Y / scale - vpOrigin.Y);
            if (!AddLivePenPoint(ToPagePoint(page, view))) return;
            if (_livePenPts.Count == 1)
                InkProbe.Log("SNAP win32-pen sample");
            _snapLastPointAt = Environment.TickCount64;
        }
        catch
        {
            // 窗口回调里绝不能往外抛
        }
    }

    private Task? _cursorPoll;
    private CancellationTokenSource? _cursorPollCts;
    private readonly object _cursorLock = new();
    private readonly List<(long T, int X, int Y)> _cursorPts = [];   // 屏幕物理 px

    /// <summary>书写中开始跟踪光标轨迹（每 5ms 一拍，5ms×书写速度 ≈ 1~2px 间距）。</summary>
    private void StartCursorPoll()
    {
        StopCursorPoll();
        _cursorPts.Clear();
        Interlocked.Exchange(ref _cursorLastMoveAt, Environment.TickCount64);
        _cursorPollCts = new CancellationTokenSource();
        var ct = _cursorPollCts.Token;
        _cursorPoll = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (GetCursorPos(out var pt))
                    {
                        lock (_cursorLock)
                        {
                            var last = _cursorPts.Count > 0 ? _cursorPts[^1] : (0, -1, -1);
                            if (_cursorPts.Count == 0 || last.Item2 != pt.X || last.Item3 != pt.Y)
                            {
                                _cursorPts.Add((Environment.TickCount64, pt.X, pt.Y));
                                // 0.9.7：只有「位置真的变了」才刷新，笔停住时它就会停在最后一点
                                Interlocked.Exchange(ref _cursorLastMoveAt, Environment.TickCount64);
                            }

                            // 一笔上限 4000 点（≈20 秒的快写），防异常情况下内存膨胀
                            if (_cursorPts.Count > 4000) _cursorPts.RemoveAt(0);
                        }
                    }
                }
                catch
                {
                    // 取不到就算了，下一拍再来
                }

                try { await Task.Delay(5, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }, ct);
    }

    private void StopCursorPoll()
    {
        try { _cursorPollCts?.Cancel(); } catch { }
        _cursorPollCts = null;
        _cursorPoll = null;
    }

    /// <summary>这一笔的光标轨迹记到了几个不同位置（跨线程安全）。</summary>
    private int CursorPointCount()
    {
        lock (_cursorLock) return _cursorPts.Count;
    }

    /// <summary>把光标轨迹（屏幕物理 px）换算成页面坐标（DIP）。UI 线程调用。</summary>
    private List<Point> CursorPagePoints(PageView page)
    {
        List<(long T, int X, int Y)> snapshot;
        lock (_cursorLock) snapshot = [.. _cursorPts];
        if (snapshot.Count == 0) return [];

        var pts = new List<Point>(snapshot.Count);
        var scale = Root.XamlRoot?.RasterizationScale ?? 1;
        Point vpOrigin;
        try
        {
            vpOrigin = Viewport.TransformToVisual(Root).TransformPoint(new Point(0, 0));
        }
        catch
        {
            return pts;
        }

        foreach (var (_, sx, sy) in snapshot)
        {
            var p = new NativePoint { X = sx, Y = sy };
            if (!ScreenToClient(_hwnd, ref p)) continue;
            var view = new Point(p.X / scale - vpOrigin.X, p.Y / scale - vpOrigin.Y);
            pts.Add(ToPagePoint(page, view));
        }

        return pts;
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 自检：造一笔「手画的圆」和一笔涂鸦，走真实的变形路径，再把缩放框拖大一圈。
    /// 用 <c>FocusNote.exe --snap-demo</c> 跑，必须配 <c>FOCUSNOTE_LIBRARY</c> 临时库。
    /// </summary>
    public async Task SnapDemoForTestAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
            {
                InkProbe.Log("SNAP-DEMO refuse 必须设 FOCUSNOTE_LIBRARY，别往真库里建笔记");
                return;
            }

            var entry = NoteLibrary.Current.CreateNote(null, "一笔成型自检", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await Task.Delay(1600);

            if (_active is not { Pages.Count: > 0 } session)
            {
                InkProbe.Log("SNAP-DEMO no session");
                return;
            }

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            await Task.Delay(500);

            var layer = ActiveLayerOf(page);
            if (layer.Container is not { } container)
            {
                InkProbe.Log("SNAP-DEMO no container");
                return;
            }

            // 工具必须是两种笔之一，SnapArmed 才会放行
            _tool = ToolKind.Calligraphy;
            _snapOn = true;

            var cx = (page.W > 10 ? page.W : 793.0) / 2;
            var cy = 320.0;

            // ---- 1) 手画的圆（带抖动 + 收笔尾巴），期望变椭圆 ----
            var rnd = new Random(7);
            var circle = new List<Point>();
            for (var i = 0; i <= 52; i++)
            {
                var a = 2 * Math.PI * i / 52 * 1.04;
                circle.Add(new Point(cx + (95 + rnd.NextDouble() * 4) * Math.Cos(a),
                                     cy + (78 + rnd.NextDouble() * 4) * Math.Sin(a)));
            }

            var circleStroke = NewDemoStroke(circle);
            container.AddStrokes([circleStroke]);
            var before = container.GetStrokes().Count;

            ArmSnapForTest(page);
            var okCircle = TrySnapStroke(page, container, circleStroke, page.Index, layer.Id);
            var after = container.GetStrokes().Count;

            InkProbe.Log($"SNAP-DEMO circle ok={okCircle} strokes {before}->{after} "
                         + $"kind={_snapShape?.Kind.ToString() ?? "null"} "
                         + $"bounds={_snapShape?.Bounds()} handles={_snapPage?.SnapLayer?.Visibility}");

            // ---- 2) 缩放：把框往外拖 60×40，走真实的拖角收尾逻辑 ----
            if (_snapShape is { } shape0)
            {
                var b0 = shape0.Bounds();
                var target = new Rect(b0.X - 30, b0.Y - 20, b0.Width + 60, b0.Height + 40);

                _snapDrag = true;
                _snapDragShape = shape0;
                UpdateSnapVisual(shape0.Resized(target), preview: true);
                EndSnapDrag(commit: true);

                var b1 = _snapShape?.Bounds() ?? new Rect();
                var grew = b1.Width > b0.Width + 30 && b1.Height > b0.Height + 10;
                InkProbe.Log($"SNAP-DEMO resize before={b0} after={b1} grew={grew} "
                             + $"strokes={container.GetStrokes().Count}");
            }

            // ---- 3) 涂鸦不该变 ----
            var scribble = new List<Point>();
            for (var i = 0; i < 30; i++)
                scribble.Add(new Point(cx - 160 + i * 4, cy + 220 + Math.Sin(i * 1.1) * 26));

            var scribbleStroke = NewDemoStroke(scribble);
            container.AddStrokes([scribbleStroke]);

            ArmSnapForTest(page);
            var okScribble = TrySnapStroke(page, container, scribbleStroke, page.Index, layer.Id);
            InkProbe.Log($"SNAP-DEMO scribble snapped={okScribble}（期望 False）");

            // ---- 4) 保底路径：松手后等 0.6 秒再认 ----
            // 真机上走的就是这条（不依赖墨迹线程的 StrokeInput 事件）。这里模拟「一笔落下、
            // 之后 0.6 秒没有新笔」，期望它自己变成标准三角形。
            HideSnapHandles();
            _recentStrokeAt.Clear();

            var tri = new List<Point>();
            void Edge(Point a, Point b)
            {
                for (var i = 0; i < 7; i++)
                    tri.Add(new Point(a.X + (b.X - a.X) * i / 7.0, a.Y + (b.Y - a.Y) * i / 7.0));
            }

            var p1 = new Point(cx - 75, cy + 470);
            var p2 = new Point(cx + 75, cy + 470);
            var p3 = new Point(cx, cy + 340);
            Edge(p1, p2); Edge(p2, p3); Edge(p3, p1);
            tri.Add(p1);

            var triStroke = NewDemoStroke(tri);
            container.AddStrokes([triStroke]);

            QueueSnapFallback(page, container, triStroke, page.Index, layer.Id);
            await Task.Delay(1200);

            var waitOk = _snapShape is not null && ReferenceEquals(_snapPage, page);
            InkProbe.Log($"SNAP-DEMO wait-path snapped={waitOk}（期望 True）");

            // ---- 5) 手柄拖动：走视口兜底通道拖动三角形顶点 / 旋转 ----
            if (_snapShape is { Kind: SnapKind.Triangle } triNow)
            {
                var original = triNow.Vertices[0];
                var moved = new Point(original.X + 24, original.Y + 18);

                _snapDrag = true;
                _snapDragCorner = 0;
                _snapDragShape = triNow;
                _snapDragOrigin = ToPagePoint(page, ToViewPoint(page, original));
                _snapDragTargetPoint = original;
                _snapLineMode = false;
                _snapVertexMode = true;
                _snapRotateMode = false;
                SnapHandleMoveFromViewport(ToViewPoint(page, moved));
                EndSnapDrag(commit: true);

                var afterVertex = _snapShape is { Vertices.Count: > 0 } vShape
                    ? vShape.Vertices[0] : original;
                var vertexOk = Math.Abs(afterVertex.X - moved.X)
                               + Math.Abs(afterVertex.Y - moved.Y) < 1;
                InkProbe.Log($"SNAP-DEMO handle-vertex moved=({afterVertex.X:F1},{afterVertex.Y:F1}) "
                             + $"want=({moved.X:F1},{moved.Y:F1}) ok={vertexOk}");

                if (_snapShape is { } beforeRotate)
                {
                    var center = beforeRotate.C;
                    var start = new Point(center.X, center.Y - 100);
                    var target = new Point(center.X + 100 * Math.Sin(Math.PI / 6),
                                           center.Y - 100 * Math.Cos(Math.PI / 6));

                    _snapDrag = true;
                    _snapDragCorner = -1;
                    _snapDragShape = beforeRotate;
                    _snapDragOrigin = start;
                    _snapDragTargetPoint = start;
                    _snapLineMode = false;
                    _snapVertexMode = false;
                    _snapRotateMode = true;
                    _snapRotateCenter = center;
                    _snapRotateStartAngle = Math.Atan2(start.Y - center.Y, start.X - center.X);
                    SnapHandleMoveFromViewport(ToViewPoint(page, target));
                    EndSnapDrag(commit: true);

                    var rotatedOk = _snapShape is { } afterRotate
                        && (Math.Abs(afterRotate.Vertices[0].X - beforeRotate.Vertices[0].X)
                            + Math.Abs(afterRotate.Vertices[0].Y - beforeRotate.Vertices[0].Y)) > 2;
                    InkProbe.Log($"SNAP-DEMO handle-rotate kind={_snapShape?.Kind} "
                                 + $"changed={rotatedOk}");
                }
            }

            HideSnapHandles();

            InkProbe.Log($"SNAP-DEMO done strokes={container.GetStrokes().Count}");

            // 把右下角手柄的**窗口客户区像素**位置记出来：外部脚本要用它验「笔按在手柄上
            // 不会画出笔迹，而是进入缩放」。手柄是普通 XAML 元素，UIA 抓不到，只能这样给。
            if (_snapShape is { } finalShape && _snapPage is { } handlePage)
            {
                var bb = finalShape.Bounds();
                var se = ToViewPoint(handlePage, new Point(bb.X + bb.Width, bb.Y + bb.Height));
                var client = Viewport.TransformToVisual(Root).TransformPoint(se);
                var scale = Root.XamlRoot?.RasterizationScale ?? 1;
                InkProbe.Log($"SNAP-DEMO se-px={client.X * scale:F0},{client.Y * scale:F0}");
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log("SNAP-DEMO fail " + ex);
        }
    }

    /// <summary>
    /// 真实交互自检的准备：建一本干净笔记并进编辑页，不画任何东西、不弹缩放框。
    /// 外部脚本随后用真实指针落笔画一圈，验证「松手 0.6 秒 → 自己变形」这条保底路径。
    /// </summary>
    public async Task SnapLiveForTestAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY")))
            {
                InkProbe.Log("SNAP-LIVE refuse 必须设 FOCUSNOTE_LIBRARY");
                return;
            }

            var entry = NoteLibrary.Current.CreateNote(null, "一笔成型实测", PaperKind.Grid);
            await OpenEntryAsync(entry);
            await Task.Delay(1800);

            if (_active is not { Pages.Count: > 0 } session)
            {
                InkProbe.Log("SNAP-LIVE no session");
                return;
            }

            var page = session.Pages[0];
            await EnsurePageInkAsync(session, page);
            await Task.Delay(400);

            // 1.2.7：同一个探针能切三种笔，分别验系统湿墨（书法/圆珠）
            // 和自绘引擎（钢笔）的「按住即变」。
            var probeTool = Environment.GetEnvironmentVariable("FOCUSNOTE_PROBE_TOOL");
            _tool = probeTool switch
            {
                "Ballpoint" => ToolKind.Ballpoint,
                "Pen" => ToolKind.Pen,
                _ => ToolKind.Calligraphy
            };
            _snapOn = true;
            ApplyToolTo(page);

            InkProbe.Log($"SNAP-LIVE ready tool={_tool}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("SNAP-LIVE fail " + ex);
        }
    }

    /// <summary>自检用：伪造「刚才停顿确认过」的状态，绕开真实落笔时序。</summary>
    private void ArmSnapForTest(PageView page)
    {
        _snapStrokePage = page;
        _snapPending = true;
        _snapPendingAt = Environment.TickCount64;
        // 即时路径要求「Continued ≥3」防半通事件误确认（0.9.1），自检伪造时也要给足
        _snapContinuedCount = 10;
    }

    private static InkStroke NewDemoStroke(List<Point> points)
    {
        var builder = new InkStrokeBuilder();
        builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
        {
            Color = Windows.UI.Color.FromArgb(255, 32, 38, 44),
            Size = new Size(3, 3),
            IgnorePressure = true
        });

        var ink = new List<InkPoint>(points.Count);
        foreach (var p in points) ink.Add(new InkPoint(p, 0.5f));
        return builder.CreateStrokeFromInkPoints(ink, System.Numerics.Matrix3x2.Identity);
    }

}
