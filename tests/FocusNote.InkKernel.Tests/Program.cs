using System.Text.Json;
using FocusNote.Services.Ink;

var results = new List<object>();
var failed = 0;

void Check(string name, bool ok, string detail)
{
    if (!ok) failed++;
    results.Add(new { name, status = ok ? "passed" : "failed", detail });
}

// 1) 采样清洗：坏数、时间倒退、重复点不应进入内核；极密但真实的点不能被 0.8 DIP 阈值吃掉。
var raw = new List<InkSample>();
for (var i = 0; i <= 100; i++) raw.Add(new InkSample(i * 0.1, 10, 0.5f, i * 1.0));
raw.Insert(3, new InkSample(double.NaN, 0, 0.5f, 2.5));
raw.Insert(4, raw[1]);
var cleaned = HandwritingKernel.Clean(raw);
Check("sampling.keeps-dense-points", cleaned.Count == 101,
    $"input=103 valid nonduplicate=101 actual={cleaned.Count}");
Check("sampling.rejects-nonfinite", cleaned.All(p => double.IsFinite(p.X) && double.IsFinite(p.Y)),
    "no NaN/Infinity survives Clean");

// 2) Chaikin：端点保留、凸组合不越界、直线不弯、尖角被圆滑。
var corner = new[] { new InkPoint2(0, 0), new InkPoint2(10, 0), new InkPoint2(10, 10) };
var beforeBounds = HandwritingKernel.Bounds(corner);
var smooth = HandwritingKernel.Chaikin(corner, 2);
var afterBounds = HandwritingKernel.Bounds(smooth);
Check("smooth.preserves-endpoints",
    smooth[0] == corner[0] && smooth[^1] == corner[^1],
    $"start={smooth[0]} end={smooth[^1]}");
Check("smooth.never-leaves-convex-bounds",
    afterBounds.Left >= beforeBounds.Left - 1e-9 && afterBounds.Top >= beforeBounds.Top - 1e-9
    && afterBounds.Right <= beforeBounds.Right + 1e-9 && afterBounds.Bottom <= beforeBounds.Bottom + 1e-9,
    $"before={beforeBounds} after={afterBounds}");
var beforeMaxTurn = HandwritingKernel.TurningAngles(corner).Max();
var afterMaxTurn = HandwritingKernel.TurningAngles(smooth).Max();
Check("smooth.rounds-sharp-corner", afterMaxTurn < beforeMaxTurn * 0.4,
    $"max turn {beforeMaxTurn * 180 / Math.PI:F1}deg -> {afterMaxTurn * 180 / Math.PI:F1}deg");
var line = new[] { new InkPoint2(0, 5), new InkPoint2(2, 5), new InkPoint2(8, 5), new InkPoint2(10, 5) };
var lineSmooth = HandwritingKernel.Chaikin(line, 2);
Check("smooth.keeps-straight-line-straight", lineSmooth.All(p => Math.Abs(p.Y - 5) < 1e-12),
    $"points={lineSmooth.Count} maxDeviation={lineSmooth.Max(p => Math.Abs(p.Y - 5)):E1}");

// 3) 圆珠笔：输出是纯中心线 + 常量笔宽，圆角/圆帽由渲染器处理，无偏移边自交源。
var penWidth = 3.4;
var ball = HandwritingKernel.BuildBallpoint(raw, penWidth);
Check("ballpoint.constant-width", Math.Abs(ball.Width - penWidth) < 1e-12,
    $"width={ball.Width}");
Check("ballpoint.no-raw-decimation", ball.Centerline.Count > raw.Count,
    $"raw={raw.Count} smoothed={ball.Centerline.Count}");
var shortStroke = HandwritingKernel.BuildBallpoint(
    new[] { new InkSample(1, 2, 0.5f, 0), new InkSample(1.3, 2.1f, 0.5f, 4) }, penWidth);
Check("ballpoint.short-stroke-survives", shortStroke.Centerline.Count == 2,
    $"two-sample short stroke centerline={shortStroke.Centerline.Count}");
// 3b) 增量 Chaikin：每个前缀都必须与静态两遍 Chaikin 完全一致，不能为了性能改变形状。
var incremental = new HandwritingKernel.ChaikinIncremental();
var incrementalMaxError = 0.0;
var incrementalMatches = true;
for (var count = 1; count <= 37; count++)
{
    var p = new InkPoint2(count * 1.7, 20 + 13 * Math.Sin(count * 0.31) + (count % 4 == 0 ? 2.3 : 0));
    incremental.Add(p);
    var prefix = Enumerable.Range(1, count)
        .Select(k => new InkPoint2(k * 1.7, 20 + 13 * Math.Sin(k * 0.31) + (k % 4 == 0 ? 2.3 : 0))).ToList();
    var expected = HandwritingKernel.Chaikin(prefix, 2);
    if (expected.Count != incremental.Points.Count) { incrementalMatches = false; break; }
    for (var k = 0; k < expected.Count; k++)
    {
        var err = InkPoint2.Distance(expected[k], incremental.Points[k]);
        if (err > incrementalMaxError) incrementalMaxError = err;
        if (err > 1e-12) incrementalMatches = false;
    }
}
Check("ballpoint.incremental-chaikin-matches-batch", incrementalMatches && incremental.RawCount == 37,
    $"prefixes=37 maxError={incrementalMaxError:E1}");

// 4) 扁头方向性：45° 时横竖必然等粗；角度参数真的能改变方向对比，不再用写死椭圆+文案糊弄。
var d = 8.0;
var aspect = 2.0;
double pi = Math.PI;
double h45 = HandwritingKernel.BroadNibThickness(d, aspect, pi / 4, 0);
double v45 = HandwritingKernel.BroadNibThickness(d, aspect, pi / 4, pi / 2);
Check("broadnib.45-horizontal-equals-vertical", Math.Abs(h45 - v45) < 1e-9,
    $"H={h45:F4} V={v45:F4}");
double h90 = HandwritingKernel.BroadNibThickness(d, aspect, pi / 2, 0);
double v90 = HandwritingKernel.BroadNibThickness(d, aspect, pi / 2, pi / 2);
Check("broadnib.tunable-angle-produces-direction-contrast", Math.Abs(h90 / v90 - aspect) < 1e-9,
    $"angle=90deg H={h90:F4} V={v90:F4} ratio={h90 / v90:F3}");
Check("broadnib.thickness-never-exceeds-long-axis",
    new[] { 0.0, 0.3, pi / 4, 1.1, pi / 2 }.All(t =>
        HandwritingKernel.BroadNibThickness(d, aspect, 1.1, t) <= d + 1e-9
        && HandwritingKernel.BroadNibThickness(d, aspect, 1.1, t) >= d / aspect - 1e-9),
    $"bounds=[{d / aspect:F3},{d:F3}] DIP");

// 5) 压力低通只影响派生宽度，原始采样不改；宽度被限定在安全范围，无针尖。
var pressureRaw = new List<InkSample>
{
    new(0, 0, 0.5f, 0), new(1, 0, 0.5f, 2), new(2, 0, 1.0f, 4), new(3, 0, 0.5f, 6), new(4, 0, 0.5f, 8)
};
var widths = HandwritingKernel.SmoothPressureWidths(pressureRaw, 4.0);
var rawSwing = 4.0 * (1.18 - 0.58) * 0.5;
Check("fountain.raw-samples-untouched", pressureRaw[2].Pressure == 1.0f && widths.Length == 5,
    $"raw peak={pressureRaw[2].Pressure} widths={widths.Length}");
Check("fountain.pressure-is-smoothed", widths[2] - widths[0] < rawSwing * 0.65,
    $"peak rise={widths[2] - widths[0]:F3} vs unsmoothed half-range={rawSwing:F3}");
Check("fountain.has-safe-width-bounds", widths.All(w => w >= 4.0 * 0.58 - 1e-9 && w <= 4.0 * 1.18 + 1e-9),
    $"min={widths.Min():F3} max={widths.Max():F3}");

// 6) 速度使用真实时间戳，不拿相邻点距离冒充速度。
var fast = new[] { new InkSample(0, 0, .5f, 0), new InkSample(10, 0, .5f, 4) };
var slow = new[] { new InkSample(0, 0, .5f, 0), new InkSample(10, 0, .5f, 40) };
Check("dynamics.speed-uses-time", Math.Abs(HandwritingKernel.Speed(fast, 1) - 2.5) < 1e-9
    && Math.Abs(HandwritingKernel.Speed(slow, 1) - 0.25) < 1e-9,
    $"fast={HandwritingKernel.Speed(fast, 1):F2} slow={HandwritingKernel.Speed(slow, 1):F2} DIP/ms");

// 7) 钢笔生产预览/设置弹窗共用的压力状态：首个点准确、尖峰被低通、灵敏度/出墨量确实改变派生压力。
var filter = new HandwritingKernel.FountainPressureFilter();
var firstP = filter.Step(0.5f, 1.0, first: true, 50, 60);
var spikeP = filter.Step(1.0f, 1.0, first: false, 50, 60);
var followingP = filter.Step(0.5f, 1.0, first: false, 50, 60);
Check("fountain-filter.neutral-first-is-half", Math.Abs(firstP - 0.5) < 1e-9,
    $"firstP={firstP:F4}");
Check("fountain-filter.spike-is-attenuated", spikeP > 0.5 && spikeP < 0.56 && followingP < spikeP,
    $"spikeP={spikeP:F4} nextP={followingP:F4} (raw-only would jump to ~0.56)");
var zeroSens = new HandwritingKernel.FountainPressureFilter().Step(1.0f, 1.0, true, 0, 60);
var fullSens = new HandwritingKernel.FountainPressureFilter().Step(1.0f, 1.0, true, 100, 60);
Check("fountain-filter.sensitivity-really-changes-pressure", fullSens > zeroSens + 0.05,
    $"sens0={zeroSens:F4} sens100={fullSens:F4}");
var dryFlow = new HandwritingKernel.FountainPressureFilter().Step(0.5f, 20.0, true, 50, 0);
var wetFlow = new HandwritingKernel.FountainPressureFilter().Step(0.5f, 20.0, true, 50, 60);
Check("fountain-filter.flow-only-lightly-dries-fast-stroke", dryFlow < wetFlow && dryFlow >= 0.20,
    $"flow0={dryFlow:F4} flow60={wetFlow:F4}");
var widthsMonotonic = new[] { 0.20, 0.50, 0.80 }.Select(p => HandwritingKernel.FountainPreviewWidth(4.0, p)).ToArray();
Check("fountain.width-monotonic-with-pressure", widthsMonotonic[0] < widthsMonotonic[1]
    && widthsMonotonic[1] < widthsMonotonic[2] && widthsMonotonic.All(w => w >= 1.0),
    string.Join(" < ", widthsMonotonic.Select(w => w.ToString("F2"))));

// 8) 收锋数学：温和渐细、有硬下限、不会在钩尾拉出细颈并接一个圆形“收笔墨点”。
var safeFloor = HandwritingKernel.TaperFloorFor(0.72);
var taper = new[] { 0.0, 0.25, 0.5, 0.75, 1.0, 1.5 }
    .Select(u => HandwritingKernel.TaperedPressure(0.52, u * 40.0, 40.0, safeFloor)).ToArray();
Check("fountain.taper-monotonic-and-bounded",
    taper.Zip(taper.Skip(1), (a, b) => b <= a + 1e-9).All(x => x)
    && taper.All(p => p >= HandwritingKernel.TaperFloorAtFull && p <= 0.52)
    && Math.Abs(taper[^1] - safeFloor) < 0.001,
    $"start={taper[0]:F3} end={taper[^1]:F3} floor72={safeFloor:F3}");
var oldExtremeClamped = HandwritingKernel.TaperedPressure(0.52, 100.0, 40.0, 0.13);
Check("fountain.taper-never-falls-to-lollipop-pressure",
    oldExtremeClamped >= HandwritingKernel.TaperFloorAtFull
    && HandwritingKernel.TaperFloorFor(1.0) == HandwritingKernel.TaperFloorAtFull
    && HandwritingKernel.TaperFloorFor(0.0) == HandwritingKernel.TaperFloorAtZero,
    $"oldFloorRequest=0.13 effective={oldExtremeClamped:F3} min={HandwritingKernel.TaperFloorAtFull:F2}");
var bodyWidthAtUserPressure = HandwritingKernel.FountainPreviewWidth(4.0, 0.43);
var taperTipWidthAt72 = HandwritingKernel.FountainPreviewWidth(4.0, safeFloor);
Check("fountain.taper-keeps-most-of-body-width", taperTipWidthAt72 / bodyWidthAtUserPressure > 0.85,
    $"tip/body={taperTipWidthAt72 / bodyWidthAtUserPressure:F2} (no thin neck)");

// 9) 书法笔当前生产角度：长轴水平 → 横细竖粗，竖/横=2；不再回到横竖等粗的 45°。
double calliH = HandwritingKernel.BroadNibThickness(d, HandwritingKernel.CalligraphyAspect,
    HandwritingKernel.CalligraphyNibAngleRadians, 0);
double calliV = HandwritingKernel.BroadNibThickness(d, HandwritingKernel.CalligraphyAspect,
    HandwritingKernel.CalligraphyNibAngleRadians, pi / 2);
Check("calligraphy.production-angle-horizontal-thin-vertical-thick",
    Math.Abs(calliV / calliH - HandwritingKernel.CalligraphyAspect) < 1e-9 && calliH < calliV,
    $"H={calliH:F3} V={calliV:F3} ratio={calliV / calliH:F3}");

// 10) 真实试用误识回归：用户写「1、力学。」，系统输出「人力学」→ 必须识别出无来源插入与丢失。
var trial = TextConservation.Diff("1、力学。", "人力学");
Check("conservation.real-trial-rejects-wrong-word",
    !trial.IsExact && trial.Inserted == "人" && trial.Deleted == "1、。",
    $"inserted='{trial.Inserted}' deleted='{trial.Deleted}'");
var unchanged = TextConservation.Diff("力学", "力学");
Check("conservation.exact-output-passes", unchanged.IsExact,
    $"inserted='{unchanged.Inserted}' deleted='{unchanged.Deleted}'");
var droppedPunct = TextConservation.Diff("1、力学。", "1、力学");
Check("conservation.dropped-punctuation-is-visible", !droppedPunct.IsExact
    && droppedPunct.Inserted.Length == 0 && droppedPunct.Deleted == "。",
    $"inserted='{droppedPunct.Inserted}' deleted='{droppedPunct.Deleted}'");

// 11) 版面分组：同一行里相隔很远的练习块不能拼成一个“句子”；紧邻的“1、力学。”必须留在同一块。
var boxes = new List<InkBox>
{
    new(0, 100, 0, 110, 20), new(1, 112, 0, 122, 20),
    new(2, 0, 0, 10, 20), new(3, 12, 0, 22, 20),
    new(4, 0, 50, 40, 70), new(5, 44, 50, 80, 70),
    new(6, 0, 100, 8, 120), new(7, 10, 104, 14, 118), new(8, 16, 100, 26, 120),
    new(9, 28, 100, 38, 120), new(10, 40, 114, 44, 118)
};
var blocks = HandwritingLayout.GroupLinesAndBlocks(boxes);
Check("layout.splits-distant-practice-blocks", blocks.Count == 4,
    $"blocks={blocks.Count} widths=[{string.Join(",", blocks.Select(b => b.Width.ToString("F0")))}]");
var firstRow = blocks.Where(b => b.Top == 0).OrderBy(b => b.Left).ToList();
Check("layout.keeps-tight-phrase-with-punctuation",
    firstRow.Count == 2 && firstRow[0].Indices.OrderBy(i => i).SequenceEqual(new[] { 2, 3 })
    && firstRow[1].Indices.OrderBy(i => i).SequenceEqual(new[] { 0, 1 }),
    string.Join(" | ", firstRow.Select(b => string.Join(",", b.Indices.OrderBy(i => i)))));
var mixed = blocks.Single(b => b.Top == 100);
Check("layout.keeps-number-punctuation-hanzi-together", mixed.Indices.Count == 5
    && mixed.Indices.OrderBy(i => i).SequenceEqual(new[] { 6, 7, 8, 9, 10 }),
    $"members={mixed.Indices.Count} width={mixed.Width:F0}");

// 12) 保守自动闸门：真实标注抽查中高置信块通过；低置信/高置信但低最小字/单笔装饰线拒绝。
var gateAccepted = new[]
{
    LineOcrAutoGate.Decide("钢笔", .990, .957, 13, 69, 36),
    LineOcrAutoGate.Decide("钢", .994, .994, 7, 23, 21),
    LineOcrAutoGate.Decide("1、力学。", .992, .970, 9, 140, 32),
    LineOcrAutoGate.Decide("电流所做的功叫电功", .989, .929, 43, 280, 36)
};
Check("gate.accepts-calibrated-high-confidence-blocks", gateAccepted.All(d => d.Accept),
    string.Join(",", gateAccepted.Select(d => d.Reason)));
var gateRejected = new[]
{
    LineOcrAutoGate.Decide("钢笔", .954, .909, 14, 147, 30), // correct but below conservative gate
    LineOcrAutoGate.Decide("钢笔", .990, .890, 14, 147, 30), // average high but one character too uncertain
    LineOcrAutoGate.Decide("圆", .750, .750, 4, 16, 24),
    LineOcrAutoGate.Decide("", .999, .999, 12, 40, 20),
    LineOcrAutoGate.Decide("上", .990, .990, 1, 10, 19),    // one-stroke decor/partial char
    LineOcrAutoGate.Decide("—————", .990, .990, 3, 71, 5), // no solid char, too flat
    LineOcrAutoGate.Decide("S=?", .986, .980, 5, 30, 13),   // correct-looking but pure formula fragment: no Han
    LineOcrAutoGate.Decide("S=", .999, .998, 3, 21, 16),
    LineOcrAutoGate.Decide("😀", .999, .999, 4, 20, 20)       // unsupported output
};
Check("gate.rejects-uncertain-or-nontext", gateRejected.All(d => !d.Accept),
    string.Join(",", gateRejected.Select(d => d.Reason)));

// 12b) 1.8.11：纯数字/纯序号块（整块不含汉字）。默认关（allowPureDigits=false）保持旧行为一律拒绝；
// 显式打开后只放行白名单文法 + 更严置信度（avg≥.99 / min≥.95），单个裸数字与公式片段仍拒绝。
var pureDigitDefaultOff = new[]
{
    LineOcrAutoGate.Decide("12", .995, .980, 3, 26, 30),
    LineOcrAutoGate.Decide("（3）", .997, .990, 4, 42, 30),
    LineOcrAutoGate.Decide("1.", .995, .980, 2, 14, 30),
    LineOcrAutoGate.Decide("①", .997, .990, 3, 22, 28)
};
Check("gate.pure-digit-blocked-unless-switch-on", pureDigitDefaultOff.All(d => !d.Accept),
    string.Join(",", pureDigitDefaultOff.Select(d => d.Reason)));
Check("gate.pure-digit-off-keeps-old-reasons",
    pureDigitDefaultOff.Take(2).All(d => d.Reason == "no-han") && pureDigitDefaultOff.Skip(2).All(d => d.Reason == "unsupported-char"),
    string.Join(",", pureDigitDefaultOff.Select(d => d.Reason)));
var pureDigitAccepted = new[]
{
    LineOcrAutoGate.Decide("1.", .995, .980, 2, 14, 30, allowPureDigits: true),
    LineOcrAutoGate.Decide("2、", .993, .962, 2, 18, 30, allowPureDigits: true),
    LineOcrAutoGate.Decide("(3)", .995, .975, 4, 36, 30, allowPureDigits: true),
    LineOcrAutoGate.Decide("（12）", .994, .970, 5, 52, 30, allowPureDigits: true),
    LineOcrAutoGate.Decide("12", .992, .960, 3, 26, 30, allowPureDigits: true),
    LineOcrAutoGate.Decide("3.14", .995, .980, 4, 46, 30, allowPureDigits: true),
    LineOcrAutoGate.Decide("①", .997, .990, 3, 22, 28, allowPureDigits: true),
    LineOcrAutoGate.Decide("３．１４", .995, .980, 4, 46, 30, allowPureDigits: true)
};
Check("gate.pure-digit-accepted-with-strict-confidence",
    pureDigitAccepted.All(d => d.Accept && d.Reason == "digit-ordinal-high-confidence"),
    string.Join(",", pureDigitAccepted.Select(d => d.Reason)));
var pureDigitRejected = new[]
{
    LineOcrAutoGate.Decide("1.", .995, .940, 2, 14, 30, allowPureDigits: true),    // min below .95
    LineOcrAutoGate.Decide("1.", .985, .970, 2, 14, 30, allowPureDigits: true),    // avg below .99
    LineOcrAutoGate.Decide("12", .992, .920, 3, 26, 30, allowPureDigits: true),    // min below .95
    LineOcrAutoGate.Decide("5", .999, .999, 3, 12, 28, allowPureDigits: true),     // lone bare digit
    LineOcrAutoGate.Decide("12345", .999, .999, 6, 80, 30, allowPureDigits: true), // too many digits
    LineOcrAutoGate.Decide("(12).", .999, .999, 6, 58, 30, allowPureDigits: true), // too many chars (5 > 4)
    LineOcrAutoGate.Decide("(1", .999, .999, 3, 24, 28, allowPureDigits: true),    // unclosed paren
    LineOcrAutoGate.Decide("1+1", .999, .999, 4, 40, 28, allowPureDigits: true),   // formula operator
    LineOcrAutoGate.Decide("S=", .999, .999, 3, 21, 16, allowPureDigits: true),    // formula fragment
    LineOcrAutoGate.Decide("1.", .999, .999, 1, 10, 28, allowPureDigits: true)     // too few strokes
};
Check("gate.pure-digit-rejects-strictness-and-formulas", pureDigitRejected.All(d => !d.Accept),
    string.Join(",", pureDigitRejected.Select(d => d.Reason)));

// 12c) 1.8.11 第 2 步：序号前缀判据。阿拉伯数字/圈码/括号版本始终识别（旧行为不变）；
// 中文数字序号（一、/（一）/十一、/二十三、）只在 allowCnNumeral=true（手动套索）时识别。
var ordAlways = new[] { "1.", "2、", "3)", "（4）", "(5)", "6．", "①", "⑩", "1.5", "(12)" };
Check("ordinal.arabic-and-circled-always", ordAlways.All(t => OrdinalText.HasOrdinalPrefix(t)),
    string.Join(",", ordAlways.Where(t => !OrdinalText.HasOrdinalPrefix(t))));
var ordCnGated = new[] { "一、", "二、", "十、", "十一、", "二十三、", "（一）", "(三)", "(一)", "一.", "一)", "一）", "两百、" };
Check("ordinal.chinese-numerals-lasso-only",
    ordCnGated.All(t => !OrdinalText.HasOrdinalPrefix(t) && OrdinalText.HasOrdinalPrefix(t, allowCnNumeral: true)),
    string.Join(",", ordCnGated.Select(t => $"{t}:{OrdinalText.HasOrdinalPrefix(t)}/{OrdinalText.HasOrdinalPrefix(t, true)}")));
var ordNo = new[] { "", "一", "第一、", "一，", "1，", "（一", "(一", "力学", "1", "（1", "一二", "、1", "1a." };
Check("ordinal.rejects-non-prefix",
    ordNo.All(t => !OrdinalText.HasOrdinalPrefix(t) && !OrdinalText.HasOrdinalPrefix(t, allowCnNumeral: true)),
    string.Join(",", ordNo.Where(t => OrdinalText.HasOrdinalPrefix(t, true))));
Check("ordinal.cn-numeral-charset",
    "一二三四五六七八九十百千零〇两".All(c => OrdinalText.IsCnNumeral(c))
    && !OrdinalText.IsCnNumeral('第') && !OrdinalText.IsCnNumeral('a') && !OrdinalText.IsCnNumeral('1'),
    "一..两 true; 第/a/1 false");


var report = new
{
    suite = "FocusNote.InkKernel.Tests",
    timestampUtc = DateTime.UtcNow.ToString("O"),
    total = results.Count,
    passed = results.Count - failed,
    failed,
    results
};
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
if (args.Length > 0) File.WriteAllText(args[0], json);
Console.WriteLine($"InkKernel tests: {results.Count - failed}/{results.Count} passed, {failed} failed");
foreach (var obj in results)
{
    var type = obj.GetType();
    var status = type.GetProperty("status")!.GetValue(obj);
    var name = type.GetProperty("name")!.GetValue(obj);
    var detail = type.GetProperty("detail")!.GetValue(obj);
    if (type.GetProperty("status")!.GetValue(obj)?.ToString() != "passed")
        Console.WriteLine($"FAIL {name}: {detail}");
}
return failed == 0 ? 0 : 1;
