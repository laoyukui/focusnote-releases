namespace FocusNote.Services;

/// <summary>
/// HTML 课件播放器里那层「能写字的玻璃」。
///
/// <para><b>为什么笔迹要画在网页里面，而不是叠一个 XAML 墨迹层？</b>
/// WinUI 3 的 WebView2 是独立的 WebView 进程 + 子窗口，XAML 内容压不到它上面
/// （airspace 限制）。做过实验的路线——透明叠加窗、WebView2CompositionControl——
/// 这个 WindowsAppSDK 版本里前者要自绘分层窗口、后者这个投影版本里没有。
/// 反过来做就完全没这个问题：往网页里注入一张全屏 canvas，笔迹本来就和课件同源，
/// 缩放 / 全屏 / 滚动全都天然对齐，还不影响课件自己的动画和视频。</para>
///
/// <para>对外只暴露 <c>window.__fnInk</c> 这一组命令（笔 / 手、颜色、粗细、橡皮、
/// 撤销、清空、全屏），C# 侧用 ExecuteScriptAsync 调用；页面反过来用
/// postMessage 把「用户按了退出全屏」「笔迹清空了」这类事件报回来。</para>
///
/// <para>坐标一律存归一化值（0~1），窗口尺寸一变（进 / 出全屏）重画一遍就对齐，
/// 不需要 C# 参与。</para>
/// </summary>
internal static class CoursewareInk
{
    /// <summary>
    /// 注入脚本。用 AddScriptToExecuteOnDocumentCreatedAsync 注册，每次导航都会自动执行，
    /// 页面内部跳转（很多课件是单页多屏）也不会把笔迹层弄丢。
    /// </summary>
    public const string Script = """
(function () {
  "use strict";

  var VER = 9;
  if (window.__fnInk && window.__fnInk.__ver === VER) {
    try { window.__fnInk.sync(); } catch (e) {}
    return;
  }

  var S = {
    pen: false,         // true = 允许书写（仅手写笔能落笔）；false = 不书写（光标/指针完全是网页的）
    eraser: false,
    color: "#E23B3B",
    width: 3,           // 基础笔宽，CSS 像素
    eraserWidth: 32,    // 橡皮直径，CSS 像素；和笔宽分开存，切换工具不串档
    full: false,        // 是否处于全屏播放
    strokes: [],
    cur: null,
    activePenId: null,  // 正在书写的那支笔的 pointerId；笔落下时记，抬起时清
    touchSaved: null,   // 书写期间临时关掉网页的 touch-action（防笔迹变滚页），抬笔恢复
    panTimer: null,     // 抬笔事件万一丢失时的兜底：一段时间没笔活动就恢复 touch-action
    canvas: null,
    ctx: null,
    bar: null,
    dpr: 1,
    w: 0,
    h: 0,
    btns: {}
  };

  // 全屏浮动条上的橡皮大小按钮就在这三档之间循环；播放条上的圆点用同一组值
  var ERASER_SIZES = [20, 32, 56];
  var ERASER_NAMES = ["细", "中", "粗"];

  function post(msg) {
    try { window.chrome.webview.postMessage(JSON.stringify(msg)); } catch (e) { }
  }

  function clamp01(v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }

  function effWidth(st, pressure) {
    if (st.e) return st.w;
    var p = (typeof pressure === "number" && pressure > 0) ? pressure : 0.55;
    return st.w * (0.42 + 0.58 * clamp01(p));
  }

  // ==================== 画布 ====================

  function makeCanvas() {
    var c = document.createElement("canvas");
    c.id = "__fn_ink";
    c.setAttribute("aria-hidden", "true");
    // 内联样式而不是样式表：课件的 CSS 再狠也盖不住它，也不会被页面的 * 选择器打乱。
    // pointer-events:none —— 画布只负责「显示」笔迹，绝不拦截指针：
    //   · 鼠标：光标始终是网页给的样式（箭头 / 链接手型），按钮、进度条照常点；
    //   · 手指：点按、滑动、缩放全部交给网页，滚动翻页不受影响；
    //   · 手写笔：由 window 捕获阶段的 onDown 按 pointerType==="pen" 单独接管落笔。
    // 光标不再强制 crosshair —— 写不写字，鼠标看到的一直是它自己的样式。
    // touch-action 用 pinch-zoom 而不是 none：画布本身 pointer-events:none 不参与命中，
    // 这行主要兜住极端情况——即便它参与了，也只拦单指平移、放行双指捏合缩放。
    c.style.cssText = "all:initial;position:fixed;left:0;top:0;width:100vw;height:100vh;" +
      "margin:0;padding:0;border:0;background:transparent;z-index:2147483000;" +
      "pointer-events:none;touch-action:pinch-zoom;";
    var host = document.body || document.documentElement;
    host.appendChild(c);
    return c;
  }

  function resize() {
    if (!S.canvas) return;
    var dpr = window.devicePixelRatio || 1;
    S.w = window.innerWidth || document.documentElement.clientWidth || 1;
    S.h = window.innerHeight || document.documentElement.clientHeight || 1;
    S.dpr = dpr;
    S.canvas.width = Math.max(1, Math.round(S.w * dpr));
    S.canvas.height = Math.max(1, Math.round(S.h * dpr));
    redraw();
  }

  function strokeSeg(ctx, st, a, b) {
    var x0 = a[0] * S.w, y0 = a[1] * S.h;
    var x1 = b[0] * S.w, y1 = b[1] * S.h;
    var w = (effWidth(st, a[2]) + effWidth(st, b[2])) / 2;
    ctx.globalCompositeOperation = st.e ? "destination-out" : "source-over";
    ctx.strokeStyle = st.c;
    ctx.fillStyle = st.c;
    ctx.lineWidth = w;
    ctx.lineCap = "round";
    ctx.lineJoin = "round";
    ctx.beginPath();
    ctx.moveTo(x0, y0);
    ctx.lineTo(x1, y1);
    ctx.stroke();
    // 圆头在两段粗细差得多的接缝处会有豁口，补一个圆点最省事也最稳
    ctx.beginPath();
    ctx.arc(x1, y1, w / 2, 0, Math.PI * 2);
    ctx.fill();
    ctx.globalCompositeOperation = "source-over";
  }

  function strokeDot(ctx, st, p) {
    var x = p[0] * S.w, y = p[1] * S.h, w = effWidth(st, p[2]);
    ctx.globalCompositeOperation = st.e ? "destination-out" : "source-over";
    ctx.fillStyle = st.c;
    ctx.beginPath();
    ctx.arc(x, y, w / 2, 0, Math.PI * 2);
    ctx.fill();
    ctx.globalCompositeOperation = "source-over";
  }

  function drawFrom(ctx, st, from) {
    for (var i = Math.max(1, from); i < st.pts.length; i++) {
      strokeSeg(ctx, st, st.pts[i - 1], st.pts[i]);
    }
  }

  function redraw() {
    if (!S.ctx) return;
    var ctx = S.ctx;
    ctx.setTransform(S.dpr, 0, 0, S.dpr, 0, 0);
    ctx.clearRect(0, 0, S.w, S.h);
    for (var i = 0; i < S.strokes.length; i++) {
      var st = S.strokes[i];
      if (!st.pts.length) continue;
      strokeDot(ctx, st, st.pts[0]);
      drawFrom(ctx, st, 1);
    }
    if (S.cur && S.cur.pts.length) {
      strokeDot(ctx, S.cur, S.cur.pts[0]);
      drawFrom(ctx, S.cur, 1);
    }
  }

  // ==================== 指针 ====================

  function pressureOf(e) {
    if (e.pointerType === "pen") {
      return (typeof e.pressure === "number" && e.pressure > 0) ? e.pressure : 0.5;
    }
    if (e.pointerType === "touch") {
      // 手指的 pressure 常常恒为 0 或 1，给个居中值，笔画粗细才不至于一刀切
      return 0.6;
    }
    return 0.5;
  }

  function pushPoint(st, e) {
    var x = e.clientX, y = e.clientY;
    var nx = x / S.w, ny = y / S.h;
    var last = st.pts[st.pts.length - 1];
    if (last) {
      var dx = (nx - last[0]) * S.w, dy = (ny - last[1]) * S.h;
      // 1.1px 以内不记：高频笔会塞进大量重复点，笔画反而变毛
      if (dx * dx + dy * dy < 1.21) return false;
    }
    st.pts.push([nx, ny, pressureOf(e)]);
    return true;
  }

  // ---- 书写期间临时关掉网页的「单指平移」，但保留双指捏合缩放 ----
  // canvas 是 pointer-events:none，笔的落点其实是网页元素；网页 touch-action:auto
  // 会让 Chromium 把笔的拖动判成「滚页面」，发 pointercancel 把笔画掐断（只留起笔一点）。
  // 笔按下时把根元素的 touch-action 暂改成 pinch-zoom：禁用单指平移（笔迹不滚页），
  // 同时放行双指捏合（书写时也能双指放大课件）。抬笔立刻还原网页原值。
  function suspendPagePan() {
    if (!S.touchSaved) {
      S.touchSaved = [];
      var els = [document.documentElement, document.body];
      for (var i = 0; i < els.length; i++) {
        var el = els[i];
        if (!el || !el.style) continue;
        try {
          S.touchSaved.push({ el: el, v: el.style.touchAction || "" });
          el.style.touchAction = "pinch-zoom";
        } catch (err) { }
      }
    }
    // 每次笔活动都续期；笔拿开 / hover 停止后自动还原。
    // touch-action 必须赶在 pointerdown 之前设好才拦得住手势 —— 所以靠 hover 提前布防，
    // 这里只管续期，真正的落笔已经落在“none”的保护里了。
    kickPanTimer();
  }

  function resumePagePan() {
    if (S.panTimer) { clearTimeout(S.panTimer); S.panTimer = null; }
    var saved = S.touchSaved;
    S.touchSaved = null;
    if (!saved) return;
    for (var i = 0; i < saved.length; i++) {
      try { saved[i].el.style.touchAction = saved[i].v; } catch (err) { }
    }
  }

  function kickPanTimer() {
    if (S.panTimer) clearTimeout(S.panTimer);
    // 笔抬离屏幕后 hover 就没了，600ms 足够短，手指放下时 touch-action 基本已还原；
    // 又不会短到在这一笔的 move 间隙误还原（move 每次都会续期）。
    S.panTimer = setTimeout(resumePagePan, 600);
  }

  // 只有「正在书写」这一件事才拦事件，而且拦的必须是手写笔（pen）。
  // 鼠标 / 手指在 canvas 上是穿透的（canvas pointer-events:none），它们的
  // pointer 事件根本不会进到这里的落笔流程；这里再判一次是为了兜住任何
  // 被捕获阶段送进来的杂事件，绝不让非笔指针画出墨迹。
  function isPenWriting(e) {
    return S.pen && S.cur !== null && e.pointerType === "pen" && e.pointerId === S.activePenId;
  }

  function onDown(e) {
    // 书写没开 → 一律放行；只认手写笔；鼠标左键以外 / 手指一律不落笔。
    if (!S.pen) return;
    if (e.pointerType !== "pen") return;
    // 落在浮动工具条上的笔点击要放行给按钮（上一页 / 退出全屏等），不能在按钮上落笔。
    if (S.bar && e.target && (e.target === S.bar || S.bar.contains(e.target))) return;
    if (S.cur) return;
    e.preventDefault();
    e.stopPropagation();
    S.activePenId = e.pointerId;
    try { S.canvas.setPointerCapture(e.pointerId); } catch (err) { }
    // 笔已落下：关掉网页平移手势，否则一拖动页面就滚、笔画被 pointercancel 掐断
    suspendPagePan();

    // 记下这一下：如果只是「轻点」没拖动，就当成用户想点页面上的东西，
    // 抬手时把它穿透给下面的元素（课件里的视频播放键、按钮全靠这个才点得动）
    S.tap = { x: e.clientX, y: e.clientY, t: Date.now(), moved: false };

    // drawn = 已经画到第几段（0 表示只落了起笔那个点）
    var st = { c: S.color, e: S.eraser, w: S.eraser ? S.eraserWidth : S.width, pts: [], drawn: 0 };
    pushPoint(st, e);
    S.cur = st;
    strokeDot(S.ctx, st, st.pts[0]);
  }

  function onMove(e) {
    if (!isPenWriting(e)) return;
    e.preventDefault();
    e.stopPropagation();
    kickPanTimer();   // 还在写，续期兜底定时器

    // 动了就不算轻点：4px 以内还是点击（笔抖 / 鼠标手抖都常见）
    if (S.tap) {
      var mdx = e.clientX - S.tap.x, mdy = e.clientY - S.tap.y;
      if (mdx * mdx + mdy * mdy > 16) S.tap.moved = true;
    }

    var list = (e.getCoalescedEvents && e.getCoalescedEvents()) || [];
    if (!list.length) list = [e];

    var added = false;
    for (var i = 0; i < list.length; i++) {
      if (pushPoint(S.cur, list[i])) added = true;
    }
    if (!added) return;

    // 只补画「还没画过的那几段」：整笔重画在 240Hz 的笔上会明显掉帧，
    // 但只画最后一段又会在一次合并事件带来 3~4 个点的时候留下虚线（断笔）。
    var n = S.cur.pts.length;
    for (var k = Math.max(1, S.cur.drawn + 1); k < n; k++) {
      strokeSeg(S.ctx, S.cur, S.cur.pts[k - 1], S.cur.pts[k]);
    }
    S.cur.drawn = n - 1;
  }

  function onUp(e) {
    if (!isPenWriting(e)) return;
    e.preventDefault();
    e.stopPropagation();
    try { S.canvas.releasePointerCapture(e.pointerId); } catch (err) { }
    resumePagePan();   // 抬笔：网页手势立刻还原，手指又能滚动

    var tap = S.tap;
    S.tap = null;

    var st = S.cur;
    S.cur = null;
    S.activePenId = null;

    // 轻点（没拖、时间也短）= 想点页面上的东西，不是想画：
    // 这一笔不进 strokes，重画一次把落笔那个点擦掉，再把点击交给下面的元素。
    if (tap && !tap.moved && e.type === "pointerup" && Date.now() - tap.t < 700) {
      redraw();
      setBarState();
      clickThrough(e.clientX, e.clientY);
      post({ t: "state", pen: S.pen, eraser: S.eraser, eraserWidth: S.eraserWidth, canUndo: S.strokes.length > 0 });
      return;
    }

    if (st.pts.length) S.strokes.push(st);
    setBarState();
    post({ t: "state", pen: S.pen, eraser: S.eraser, eraserWidth: S.eraserWidth, canUndo: S.strokes.length > 0 });
  }

  /**
   * 笔模式下 canvas 盖在最上面，课件里的视频播放键 / 按钮全被挡住。
   * 轻点时把这一下「穿透」下去：
   *  - 落点是 <video>（原生播放键在 shadow DOM 里，够不着）→ 直接切播放 / 暂停；
   *  - 落点是 iframe（同源才够得着）→ 往里面再找一层；
   *  - 其它 → 补一套 mousedown / mouseup / click，原生按钮和 onclick 都认。
   */
  function clickThrough(x, y) {
    var el = null;
    try {
      var list = document.elementsFromPoint(x, y) || [];
      for (var i = 0; i < list.length; i++) {
        var n = list[i];
        if (n === S.canvas) continue;
        if (S.bar && (n === S.bar || S.bar.contains(n))) continue;
        el = n;
        break;
      }
    } catch (err) { return; }

    if (!el) return;

    var v = el.tagName === "VIDEO" ? el : (el.closest ? el.closest("video") : null);
    if (v) {
      try { if (v.paused) { v.play(); } else { v.pause(); } return; } catch (err) { }
    }

    if (el.tagName === "IFRAME") {
      var r = el.getBoundingClientRect();
      try {
        var doc = el.contentDocument;
        if (!doc) throw new Error("cross-origin");
        var inner = doc.elementFromPoint(x - r.left, y - r.top);
        if (inner) { fireClick(inner, x, y); return; }
      } catch (err) {
        // 跨域 iframe（B 站 / 各类嵌入播放器）：合成的点击进不去，浏览器不让。
        // 唯一可靠的办法是让页面自己收事件 —— 直接替用户切到「手」，
        // 播放条上的按钮会同步变成手，他再点一下就播了，比「点了没反应」强。
        api.pen(false);
        setBarState();
        post({ t: "state", pen: false, eraser: false, canUndo: S.strokes.length > 0 });
        return;
      }
    }

    fireClick(el, x, y);
  }

  function fireClick(el, x, y) {
    var opts = { bubbles: true, cancelable: true, view: window, button: 0,
                 clientX: x, clientY: y };
    // 光补 click 不够：不少控件是听 mousedown 才按下高亮的
    try { el.dispatchEvent(new MouseEvent("mousedown", opts)); } catch (err) { }
    try { el.dispatchEvent(new MouseEvent("mouseup", opts)); } catch (err) { }
    try { el.dispatchEvent(new MouseEvent("click", opts)); } catch (err) { }
  }

  function bindCanvas(c) {
    // 事件挂在 window 的捕获阶段，而不是 canvas 自己身上：
    //   canvas 是 pointer-events:none，压根收不到指针事件，挂它身上等于没挂。
    //   挂 window 捕获则三种指针都会先经过这里 —— onDown / onMove / onUp 只拦
    //   「书写中的手写笔」，其余一律放行，网页照常点按钮、手指照常滑页面。
    // 手写笔一进屏幕（hover，此时 buttons=0）就提前把 touch-action 关掉。
    // 等真正 pointerdown 时手势判定读到的已经是 none，笔势就不会被当成滚页。
    // 鼠标不触发这段（pointerType=mouse 直接放行）。
    window.addEventListener("pointermove", function (e) {
      if (!S.pen || e.pointerType !== "pen" || e.buttons !== 0) return;
      if (S.cur) return;                 // 正在写就交给 onMove 续期
      suspendPagePan();
    }, true);

    window.addEventListener("pointerdown", onDown, true);
    window.addEventListener("pointermove", onMove, true);
    window.addEventListener("pointerup", onUp, true);
    window.addEventListener("pointercancel", onUp, true);
    window.addEventListener("contextmenu", function (e) {
      // 只有真的在落笔时才屏蔽右键菜单，免得把网页自己的右键菜单也一起禁掉
      if (S.cur && e.pointerType === "pen") e.preventDefault();
    }, true);
    // 滚轮**不要碰**：让浏览器顺着祖先滚 body/html，课件「滚轮翻屏」也照常收到。
  }

  // ==================== 全屏浮动工具条 ====================

  function mkButton(label, action) {
    var b = document.createElement("button");
    b.type = "button";
    b.textContent = label;
    b.setAttribute("data-fn-action", action);
    b.style.cssText = "all:unset;display:inline-flex;align-items:center;justify-content:center;" +
      "height:30px;min-width:34px;padding:0 10px;margin:0 1px;border-radius:9px;" +
      "font:13px/1 'Microsoft YaHei',system-ui,sans-serif;color:#EDF1EE;" +
      "cursor:pointer;user-select:none;-webkit-user-select:none;background:transparent;";
    b.addEventListener("pointerdown", function (e) { e.stopPropagation(); }, true);
    b.addEventListener("click", function (e) {
      e.preventDefault();
      e.stopPropagation();
      run(action);
    }, true);
    b.addEventListener("mouseenter", function () { b.style.background = "rgba(255,255,255,0.14)"; });
    b.addEventListener("mouseleave", function () { refreshButtonBg(); });
    return b;
  }

  function ensureBar() {
    if (S.bar) return;
    var bar = document.createElement("div");
    bar.id = "__fn_bar";
    bar.style.cssText = "all:initial;position:fixed;left:50%;bottom:18px;transform:translateX(-50%);" +
      "z-index:2147483001;display:none;align-items:center;gap:1px;padding:5px 6px;" +
      "border-radius:15px;background:rgba(22,24,26,0.92);" +
      "box-shadow:0 8px 26px rgba(0,0,0,0.38);opacity:0.42;" +
      "transition:opacity 0.16s ease;pointer-events:auto;";

    // 全屏时播放条整行都没了，触屏 / 没有翻页笔的时候得有地方点
    S.btns.prev = mkButton("‹ 上一页", "prev");
    S.btns.next = mkButton("下一页 ›", "next");
    S.btns.pen = mkButton("笔", "pen");
    S.btns.eraser = mkButton("橡皮", "eraser");
    S.btns.eraserSize = mkButton("橡皮大小", "eraserSize");
    S.btns.undo = mkButton("撤销", "undo");
    S.btns.clear = mkButton("清空", "clear");
    S.btns.exit = mkButton("退出全屏", "exit");

    bar.appendChild(S.btns.prev);
    bar.appendChild(S.btns.next);
    bar.appendChild(S.btns.pen);
    bar.appendChild(S.btns.eraser);
    bar.appendChild(S.btns.eraserSize);
    bar.appendChild(S.btns.undo);
    bar.appendChild(S.btns.clear);
    bar.appendChild(S.btns.exit);

    bar.addEventListener("mouseenter", function () { bar.style.opacity = "0.96"; });
    bar.addEventListener("mouseleave", function () { bar.style.opacity = "0.42"; });

    var host = document.body || document.documentElement;
    host.appendChild(bar);
    S.bar = bar;
  }

  function refreshButtonBg() {
    var on = "rgba(255,255,255,0.18)";
    setBg(S.btns.pen, (S.pen && !S.eraser) ? on : "transparent");
    setBg(S.btns.eraser, S.eraser ? "rgba(232,57,75,0.55)" : "transparent");

    // 橡皮大小只在橡皮模式下露出来；显示离当前直径最近的那档
    if (S.btns.eraserSize) {
      S.btns.eraserSize.style.display = S.eraser ? "" : "none";
      var nearest = 0, best = Infinity;
      for (var i = 0; i < ERASER_SIZES.length; i++) {
        var diff = Math.abs(ERASER_SIZES[i] - S.eraserWidth);
        if (diff < best) { best = diff; nearest = i; }
      }
      S.btns.eraserSize.textContent = "橡皮 " + ERASER_NAMES[nearest];
    }

    var canUndo = S.strokes.length > 0 || !!S.cur;
    setBg(S.btns.undo, "transparent");
    if (S.btns.undo) S.btns.undo.style.opacity = canUndo ? "1" : "0.42";
  }

  function setBg(el, v) {
    if (el) el.style.background = v;
  }

  function setBarState() {
    refreshButtonBg();
  }

  function run(action) {
    if (action === "prev") { pageStep(-1); }
    else if (action === "next") { pageStep(1); }
    else if (action === "pen") { api.pen(!S.pen || S.eraser); }
    else if (action === "eraser") { api.eraser(!S.eraser); }
    else if (action === "eraserSize") {
      var now = 0;
      for (var i = 0; i < ERASER_SIZES.length; i++)
        if (ERASER_SIZES[i] === S.eraserWidth) now = i;
      api.eraserWidth(ERASER_SIZES[(now + 1) % ERASER_SIZES.length]);
      post({ t: "state", pen: S.pen, eraser: S.eraser, eraserWidth: S.eraserWidth,
             canUndo: S.strokes.length > 0 });
    }
    else if (action === "undo") { api.undo(); }
    else if (action === "clear") { api.clear(); }
    else if (action === "exit") { post({ t: "exit" }); }
  }

  // ==================== 键盘 ====================

  function onKey(e) {
    if (e.key === "Escape" && S.full) {
      // 全屏时 Esc 一定是「退出全屏」，不让课件自己吞掉
      e.preventDefault();
      e.stopPropagation();
      post({ t: "exit" });
    } else if (e.key === "F11" || e.key === "F5") {
      // 翻页笔最上面那颗键基本都是 F5（模拟 PPT 的开始放映），F11 一起当全屏开关
      e.preventDefault();
      e.stopPropagation();
      post({ t: "full" });
    }
  }

  // ==================== 翻页笔 ====================

  // 翻页笔发的就是键盘：主流是 PageUp / PageDown（老款只发 keyCode 33 / 34），
  // 也有发 ↑ / ↓ 的。这里把它们统一成「上一页 / 下一页」。
  //
  // 难点不在收键，而在「别替课件多翻一页」：很多课件自己就听 PageDown。
  // 所以先让它处理，90ms 后看它有没有反应——DOM 动了 / 滚动了 / 阻止了默认行为，
  // 三种任一都算它处理过，我们就不插手；三样都没有，才由我们代翻。
  function navDir(e) {
    var k = e.key || "", c = e.keyCode || e.which || 0;
    if (k === "PageDown" || c === 34) return 1;
    if (k === "PageUp" || c === 33) return -1;
    if (k === "ArrowDown" || c === 40) return 1;
    if (k === "ArrowUp" || c === 38) return -1;
    return 0;
  }

  function scrollTopOf() {
    var d = document.scrollingElement || document.documentElement;
    return d ? d.scrollTop : 0;
  }

  function scrollByPage(dir) {
    var d = document.scrollingElement || document.documentElement;
    if (!d || d.scrollHeight - d.clientHeight < 8) return false;
    var before = d.scrollTop;
    // 不用 smooth：教室里「按了就得走」，连按时动画还会互相打断
    d.scrollTop = before + dir * Math.max(120, window.innerHeight * 0.86);
    return d.scrollTop !== before;
  }

  // 给课件补一个按键：H5 课件（reveal.js 那一类）基本都是听 ← → 翻页。
  // 只补一个键，不补两个 —— 同时补 ArrowRight 和 PageDown 会让两种都认的课件跳两页。
  function sendKey(key, code) {
    var t = document.activeElement || document.body || document.documentElement;
    if (!t) return;
    var types = ["keydown", "keyup"];
    for (var i = 0; i < types.length; i++) {
      var ev = new KeyboardEvent(types[i], {
        key: key, code: key, bubbles: true, cancelable: true, view: window,
        shiftKey: false, ctrlKey: false, altKey: false, metaKey: false
      });
      // 构造函数不收 keyCode，老课件只认它，只能自己补上去
      try {
        Object.defineProperty(ev, "keyCode", { get: function () { return code; } });
        Object.defineProperty(ev, "which", { get: function () { return code; } });
      } catch (err) { }
      t.dispatchEvent(ev);
    }
  }

  function pageStep(dir) {
    if (scrollByPage(dir)) return "scroll";
    if (dir > 0) sendKey("ArrowRight", 39);
    else sendKey("ArrowLeft", 37);
    return "key";
  }

  var nav = null;

  function onNavCapture(e) {
    var d = navDir(e);
    if (!d || nav) return;   // 上一次还没结算，连按先忽略，避免一步翻两页

    var rec = { d: d, top: scrollTopOf(), changed: false, mo: null };
    try {
      rec.mo = new MutationObserver(function () { rec.changed = true; });
      rec.mo.observe(document.documentElement, {
        subtree: true, childList: true, attributes: true, characterData: true
      });
    } catch (err) { rec.mo = null; }

    nav = rec;
    setTimeout(function () { settleNav(rec, e); }, 90);
  }

  function settleNav(rec, e) {
    try { if (rec.mo) rec.mo.disconnect(); } catch (err) { }
    if (nav === rec) nav = null;

    if (rec.changed) return;                        // 课件自己换了页（DOM 变了）
    if (e.defaultPrevented) return;                 // 课件明确接管了这个键
    if (scrollTopOf() !== rec.top) return;          // 课件自己滚了
    pageStep(rec.d);
  }

  // ==================== 对外命令 ====================

  var api = {
    __ver: VER,

    /** 装好画布。页面晚于脚本加载时（body 还没出来）由 sync 再调一次。 */
    attach: function () {
      if (!S.canvas) {
        S.canvas = makeCanvas();
        S.ctx = S.canvas.getContext("2d", { alpha: true });
        bindCanvas(S.canvas);
      } else if (!S.canvas.isConnected) {
        (document.body || document.documentElement).appendChild(S.canvas);
      }
      resize();
      api.pen(S.pen);
    },

    sync: function () {
      api.attach();
      api.full(S.full);
      setBarState();
    },

    pen: function (v) {
      S.pen = !!v;
      if (S.pen) S.eraser = false;
      // 切到「不书写」时若正好有一笔按着没抬，把半截笔收掉，
      // 否则 S.cur 会一直占着位，下次再开书写第一笔落不下去。
      if (!S.pen && S.cur) {
        S.cur = null;
        S.activePenId = null;
        S.tap = null;
        resumePagePan();
        redraw();
      }
      // 不碰 canvas 的 pointer-events / cursor：
      //   画布恒 pointer-events:none，光标永远是网页给的鼠标样式。
      //   是否书写只由 onDown 里的 pointerType==="pen" 决定。
      setBarState();
      return S.pen;
    },

    eraser: function (v) {
      S.eraser = !!v;
      if (S.eraser) S.pen = true;
      setBarState();
      return S.eraser;
    },

    color: function (c) {
      if (c) S.color = String(c);
      if (S.eraser) api.eraser(false);
      return S.color;
    },

    width: function (w) {
      var n = Number(w);
      if (isFinite(n) && n > 0) S.width = n;
      return S.width;
    },

    // 橡皮直径单独一条通道：笔换档不能把橡皮大小带走
    eraserWidth: function (w) {
      var n = Number(w);
      if (isFinite(n) && n > 0) S.eraserWidth = n;
      setBarState();
      return S.eraserWidth;
    },

    undo: function () {
      if (S.cur) { S.cur = null; }
      else if (S.strokes.length) { S.strokes.pop(); }
      redraw();
      setBarState();
      post({ t: "state", pen: S.pen, eraser: S.eraser, eraserWidth: S.eraserWidth, canUndo: S.strokes.length > 0 });
    },

    clear: function () {
      S.cur = null;
      S.strokes = [];
      redraw();
      setBarState();
      post({ t: "state", pen: S.pen, eraser: S.eraser, eraserWidth: S.eraserWidth, canUndo: false });
    },

    full: function (v) {
      S.full = !!v;
      ensureBar();
      if (!S.bar) return;
      S.bar.style.display = S.full ? "inline-flex" : "none";
      setBarState();
    },

    /** 翻一页：给「焦点不在网页上」的情况用（用户刚点过播放条上的按钮）。 */
    page: function (dir) {
      return pageStep(Number(dir) > 0 ? 1 : -1);
    },

    info: function () {
      return { pen: S.pen, eraser: S.eraser, strokes: S.strokes.length, full: S.full };
    }
  };

  window.__fnInk = api;
  window.addEventListener("keydown", onKey, true);
  window.addEventListener("keydown", onNavCapture, true);
  window.addEventListener("resize", resize);

  if (document.body) {
    api.attach();
    api.full(S.full);
  } else {
    document.addEventListener("DOMContentLoaded", function () {
      api.attach();
      api.full(S.full);
    });
  }
})();
""";
}
