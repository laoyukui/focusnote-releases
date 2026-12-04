using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.UI.Input.Inking;

namespace FocusNote.Services;

/// <summary>
/// 个人字形记忆库（0.9.87）：用户用套索「改字」时记下这一堆笔画对应的字，
/// 下次写同一个字时优先按记忆认，不再完全听系统识别器的。
///
/// <para><b>为什么不能直接训练系统识别器</b>：Windows 的 InkRecognizerContainer 是
/// 系统级的、无状态的，WinUI 没有暴露「喂用户样本训练」的接口。所以只能在本机
/// 自己做一层字形比对：识别前先问记忆库，命中就用用户标注的字覆盖候选。</para>
///
/// <para><b>匹配口径</b>：和 <see cref="CharRecognizer"/> 一样先把笔画归一化到统一字框
/// （最长边 120、中心 (120,120)），再栅格化成 64×64 位图；两边各算「自己的墨点
/// 有多大比例能在对方 3×3 邻域里找到墨点」，取较小值当相似度。这个口径对书写
/// 大小和位置的差异不敏感，但对笔画结构差异敏感。</para>
///
/// <para><b>防误伤</b>：① 笔画数差超过 1 直接跳过；② 相似度必须 ≥ 0.86；
/// ③ 两个不同的字得分接近（差 &lt; 0.04）时谁都不认，宁可保持手写；
/// ④ 同一个字最多 6 个样本、全局最多 400 个，旧样本自动淘汰；
/// ⑤ 一条字形被重复标注成同一个字时不重复存。记忆只来自用户明确的改字动作，
/// 自动美化的识别结果绝不回流进样本库。</para>
///
/// <para>数据落在库目录的 <c>personal-glyphs.json</c>，跟笔记数据一起备份，
/// 不上传、不联网。文件坏了当空库处理，绝不影响启动和识别。</para>
/// </summary>
public static class PersonalGlyphs
{
    private const int Grid = 64;
    private const double Box = 240.0;
    private const double HitScore = 0.86;
    private const double AmbiguousGap = 0.04;
    private const int MaxPerChar = 6;
    private const int MaxTotal = 400;
    private const int MaxStrokes = 12;

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string FilePath => Path.Combine(NoteLibrary.Current.RootDir, "personal-glyphs.json");

    private static List<Sample> _samples = [];
    private static bool _loaded;

    private sealed class Sample
    {
        public string Char { get; set; } = "";
        public List<List<double[]>> Points { get; set; } = [];
        public int StrokeCount { get; set; }
        public DateTime At { get; set; } = DateTime.Now;

        [JsonIgnore] public ulong[]? Ink { get; set; }
    }

    private sealed class Data
    {
        public int V { get; set; } = 1;
        public List<Sample> S { get; set; } = [];
    }

    /// <summary>启动时装一次。重复调用会强制重读（自检用来验持久化）。</summary>
    public static void Load(bool force = false)
    {
        lock (Gate)
        {
            if (_loaded && !force) return;
            _loaded = true;
            _samples = [];
            try
            {
                if (!File.Exists(FilePath)) return;
                var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath), JsonOpts);
                if (data?.S is null) return;

                foreach (var raw in data.S)
                {
                    if (string.IsNullOrEmpty(raw.Char) || raw.Char.Length != 1) continue;
                    if (raw.Points is null || raw.Points.Count is 0 or > MaxStrokes) continue;

                    var pts = new List<List<double[]>>();
                    var ok = true;
                    foreach (var stroke in raw.Points)
                    {
                        if (stroke is null || stroke.Count == 0) { ok = false; break; }
                        var clean = new List<double[]>();
                        foreach (var p in stroke)
                        {
                            if (p is null || p.Length != 2) { ok = false; break; }
                            if (!double.IsFinite(p[0]) || !double.IsFinite(p[1])) { ok = false; break; }
                            clean.Add(p);
                        }
                        if (!ok || clean.Count == 0) { ok = false; break; }
                        pts.Add(clean);
                    }
                    if (!ok || pts.Count == 0) continue;

                    raw.Points = pts;
                    raw.StrokeCount = pts.Count;
                    raw.Ink = Rasterize(pts);
                    if (raw.Ink is not null) _samples.Add(raw);
                }

                InkProbe.Log($"GLYPH load samples={_samples.Count}");
            }
            catch (Exception ex)
            {
                // 样本库是增强功能，坏了当没有，绝不影响启动
                _samples = [];
                InkProbe.Log("GLYPH load fail " + ex.Message);
            }
        }
    }

    public static int Count
    {
        get { lock (Gate) return _samples.Count; }
    }

    public static int CharCount
    {
        get { lock (Gate) return _samples.Select(s => s.Char).Distinct().Count(); }
    }

    /// <summary>
    /// 查记忆库：命中返回用户标注的单字，没命中返回 null。
    /// <see cref="CharRecognizer.RecognizeChar"/> 把它放在系统识别之前。
    /// </summary>
    public static string? TryMatch(IReadOnlyList<InkStroke> strokes)
    {
        if (!AppSettings.PersonalGlyphsEnabled) return null;
        if (strokes.Count is 0 or > MaxStrokes) return null;

        lock (Gate)
        {
            if (!_loaded) Load();
            if (_samples.Count == 0) return null;

            var ink = Rasterize(strokes);
            if (ink is null) return null;

            // 按「字」汇总最高分，避免同一个字的多个样本互相把第二名抬起来，
            // 被下面那道歧义防护误伤。
            var byChar = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var s in _samples)
            {
                if (Math.Abs(s.StrokeCount - strokes.Count) > 1) continue;
                if (s.Ink is null) continue;
                var score = Score(ink, s.Ink);
                if (score > byChar.GetValueOrDefault(s.Char)) byChar[s.Char] = score;
            }

            if (byChar.Count == 0) return null;
            var ranked = byChar.OrderByDescending(kv => kv.Value).ToArray();
            var best = ranked[0];
            var second = ranked.Length > 1 ? ranked[1].Value : 0;

            if (best.Value < HitScore) return null;
            // 两个不同的字都像 → 不猜。认错比不认糟得多。
            if (best.Value - second < AmbiguousGap)
            {
                InkProbe.Log($"GLYPH ambiguous '{best.Key}'={best.Value:F3} "
                             + $"'{ranked[1].Key}'={second:F3}");
                return null;
            }

            InkProbe.Log($"GLYPH hit '{best.Key}' score={best.Value:F3} "
                         + $"second={second:F3} strokes={strokes.Count}");
            return best.Key;
        }
    }

    /// <summary>
    /// 记一条样本。只接受单字（符号也算），多字候选不进字形库。
    /// 返回 true 表示真的写进去了（重复样本返回 false）。
    /// </summary>
    public static bool Remember(IReadOnlyList<InkStroke> strokes, string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length != 1 || char.IsWhiteSpace(text[0])) return false;
        if (strokes.Count is 0 or > MaxStrokes) return false;
        if (text[0] is >= '\uD800' and <= '\uDFFF') return false; // 代理对不当单字样本

        lock (Gate)
        {
            if (!_loaded) Load();
            var ink = Rasterize(strokes);
            if (ink is null) return false;

            // 同一个字写得差不多了就不重复攒样本；用户又改一次说明写法变了，
            // 那就把最老的那条换掉，让记忆跟着最近的习惯走。
            var same = _samples.Where(s => s.Char == text).ToList();
            foreach (var s in same)
            {
                if (s.Ink is null) continue;
                if (Score(ink, s.Ink) >= 0.94)
                {
                    InkProbe.Log($"GLYPH dup '{text}' strokes={strokes.Count}");
                    return false;
                }
            }
            if (same.Count >= MaxPerChar)
            {
                var oldest = same.OrderBy(s => s.At).First();
                _samples.Remove(oldest);
            }
            while (_samples.Count >= MaxTotal)
            {
                var oldest = _samples.OrderBy(s => s.At).FirstOrDefault();
                if (oldest is null) break;
                _samples.Remove(oldest);
            }

            _samples.Add(new Sample
            {
                Char = text,
                Points = Normalize(strokes),
                StrokeCount = strokes.Count,
                At = DateTime.Now,
                Ink = ink,
            });
            Save();
            InkProbe.Log($"GLYPH learn '{text}' strokes={strokes.Count} total={_samples.Count}");
            return true;
        }
    }

    /// <summary>清空全部记忆（菜单里的入口，以及自检归零用）。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            var n = _samples.Count;
            _samples = [];
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (Exception ex)
            {
                InkProbe.Log("GLYPH clear fail " + ex.Message);
            }
            if (n > 0) InkProbe.Log($"GLYPH cleared samples={n}");
        }
    }

    private static void Save()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(NoteLibrary.Current.RootDir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(new Data
                {
                    V = 1,
                    S = _samples,
                }, JsonOpts));
            }
            catch (Exception ex)
            {
                // 写不进去只影响下次启动，本次会话照样能用
                InkProbe.Log("GLYPH save fail " + ex.Message);
            }
        }
    }

    // ==================== 归一化 / 栅格化 ====================

    /// <summary>
    /// 和 CharRecognizer 同一套口径：最长边缩到 120，中心落在 (120,120)，
    /// 只做等比缩放 + 平移，保持笔画之间的相对位置和形状。
    /// </summary>
    private static List<List<double[]>> Normalize(IReadOnlyList<InkStroke> strokes)
    {
        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;
        foreach (var s in strokes)
        {
            foreach (var p in s.GetInkPoints())
            {
                var x = p.Position.X;
                var y = p.Position.Y;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
        }
        if (minX > maxX || minY > maxY) return [];

        var bw = Math.Max(1.0, maxX - minX);
        var bh = Math.Max(1.0, maxY - minY);
        var scale = 120.0 / Math.Max(bw, bh);
        var dx = 120.0 - (minX + bw / 2) * scale;
        var dy = 120.0 - (minY + bh / 2) * scale;

        var result = new List<List<double[]>>();
        foreach (var s in strokes)
        {
            var pts = new List<double[]>();
            foreach (var p in s.GetInkPoints())
            {
                var x = Math.Round((p.Position.X * scale + dx) * 10) / 10;
                var y = Math.Round((p.Position.Y * scale + dy) * 10) / 10;
                pts.Add([x, y]);
            }
            if (pts.Count > 0) result.Add(pts);
        }
        return result;
    }

    private static ulong[]? Rasterize(IReadOnlyList<InkStroke> strokes)
    {
        var pts = Normalize(strokes);
        return Rasterize(pts);
    }

    private static ulong[]? Rasterize(List<List<double[]>> strokes)
    {
        if (strokes.Count == 0) return null;
        var ink = new ulong[Grid];
        var any = false;

        foreach (var stroke in strokes)
        {
            for (var i = 0; i < stroke.Count; i++)
            {
                var a = stroke[i];
                if (i == 0)
                {
                    Set(ink, a);
                    any = true;
                    continue;
                }

                var b = stroke[i];
                var ax = a[0] * Grid / Box;
                var ay = a[1] * Grid / Box;
                var bx = b[0] * Grid / Box;
                var by = b[1] * Grid / Box;
                var steps = Math.Max(Math.Abs(bx - ax), Math.Abs(by - ay));
                var n = Math.Max(1, (int)Math.Ceiling(steps));
                for (var k = 1; k <= n; k++)
                {
                    var t = k / (double)n;
                    Set(ink, new[] { (ax + (bx - ax) * t) * Box / Grid,
                                     (ay + (by - ay) * t) * Box / Grid });
                    any = true;
                }
            }
        }
        return any ? ink : null;
    }

    private static void Set(ulong[] ink, double[] p)
    {
        var x = (int)Math.Clamp(Math.Round(p[0] * Grid / Box), 0, Grid - 1);
        var y = (int)Math.Clamp(Math.Round(p[1] * Grid / Box), 0, Grid - 1);
        ink[y] |= 1UL << x;
    }

    /// <summary>
    /// 双向覆盖率：A 的墨点有多少能在 B 的 3×3 邻域里找到，反过来也算一次，
    /// 取较小值。比单纯的像素 IoU 更能容忍手抖和笔宽差异。
    /// </summary>
    private static double Score(ulong[] a, ulong[] b)
    {
        var covAB = Coverage(a, b);
        if (covAB <= 0) return 0;
        var covBA = Coverage(b, a);
        return Math.Min(covAB, covBA);
    }

    private static double Coverage(ulong[] from, ulong[] to)
    {
        var total = 0;
        var hit = 0;
        for (var y = 0; y < Grid; y++)
        {
            var row = from[y];
            if (row == 0) continue;
            total += BitOperations.PopCount(row);

            ulong allowed = 0;
            if (y > 0) allowed |= Dilate(to[y - 1]);
            allowed |= Dilate(to[y]);
            if (y + 1 < Grid) allowed |= Dilate(to[y + 1]);
            hit += BitOperations.PopCount(row & allowed);
        }
        return total == 0 ? 0 : hit / (double)total;
    }

    private static ulong Dilate(ulong row) => row | (row << 1) | (row >> 1);

    // ==================== 自检 ====================

    /// <summary>
    /// 自检（--glyph-learn-probe）：造几组笔画，验证「教一次 → 下次直接认」、
    /// 不同字不误命中、歧义不猜、重启后还在。只碰 FOCUSNOTE_LIBRARY 临时库。
    /// </summary>
    public static void SelfTest()
    {
        try
        {
            Clear();
            var cross = Build([
                [(30, 68), (55, 68), (80, 68), (105, 68)],
                [(68, 30), (68, 55), (68, 80), (68, 110)],
            ]);
            var line = Build([[(30, 80), (55, 80), (80, 80), (105, 80)]]);
            var circle = Build([
                [(80, 30), (105, 55), (105, 80), (80, 105), (55, 80), (55, 55), (80, 30)],
            ]);

            var before = CharRecognizer.RecognizeChar(cross).FirstOrDefault() ?? "<none>";
            var learned = Remember(cross, "田");
            var after = TryMatch(cross) ?? "<none>";
            var systemFirst = CharRecognizer.RecognizeChar(cross).FirstOrDefault() ?? "<none>";
            var lineAfter = TryMatch(line) ?? "<none>";
            var circleAfter = TryMatch(circle) ?? "<none>";

            // 重开一次：样本必须从 personal-glyphs.json 读回来
            Load(force: true);
            var reloaded = TryMatch(cross) ?? "<none>";
            var n = Count;

            // 同一个形状又被标成另一个字 → 两个候选都像，歧义防护必须挡住（不硬猜）
            Remember(cross, "由");
            var ambiguous = TryMatch(cross) ?? "<none>";

            Clear();
            var cleared = TryMatch(cross) ?? "<none>";

            var ok = learned && after == "田" && systemFirst == "田"
                     && lineAfter == "<none>" && circleAfter == "<none>"
                     && reloaded == "田" && n == 1
                     && ambiguous == "<none>" && cleared == "<none>";

            InkProbe.Log($"GLYPH-SELF before={before} learned={learned} after={after} "
                         + $"systemFirst={systemFirst} line={lineAfter} circle={circleAfter} "
                         + $"reloaded={reloaded} n={n} ambiguous={ambiguous} cleared={cleared}");
            InkProbe.Log($"GLYPH-SELF {(ok ? "PASS" : "FAIL")}");
        }
        catch (Exception ex)
        {
            InkProbe.Log("GLYPH-SELF fail " + ex);
        }
    }

    private static List<InkStroke> Build((int X, int Y)[][] spec)
    {
        var strokes = new List<InkStroke>();
        foreach (var one in spec)
        {
            var pts = new List<InkPoint>();
            foreach (var p in one)
                pts.Add(new InkPoint(new Windows.Foundation.Point(p.X, p.Y), 0.5f));
            var b = new InkStrokeBuilder();
            b.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = Windows.UI.Color.FromArgb(255, 0, 0, 0),
                Size = new Windows.Foundation.Size(3, 3),
                PenTip = PenTipShape.Circle,
            });
            strokes.Add(b.CreateStrokeFromInkPoints(pts, Matrix3x2.Identity));
        }
        return strokes;
    }
}
