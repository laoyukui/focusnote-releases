using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FocusNote.Services;

/// <summary>
/// 一个学期（如「2026-2027 第一学期」）。
///
/// <para>
/// 学期和考试都做成**实体**而不是挂在试卷上的字符串：老师改一次名字
/// （「期中考试」→「2026 秋期中」）应该是改一条记录，而不是遍历几十份试卷
/// 去改，还生怕漏掉一份。
/// </para>
/// </summary>
public sealed class ExamTerm
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }

    [JsonIgnore]
    public string RangeText => Start == default ? "" : $"{Start:yyyy.M.d} – {End:M.d}";

    /// <summary>让 UIA / 读屏软件念成学期名，而不是类名。</summary>
    public override string ToString() => Name;
}

/// <summary>一次考试（如「期中考试」）。挂在学期下面。</summary>
public sealed class ExamRound
{
    public string Id { get; set; } = "";
    public string TermId { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime Date { get; set; }

    [JsonIgnore]
    public string DateText => Date == default ? "未填日期" : Date.ToString("yyyy.M.d");

    public override string ToString() => Name;
}

/// <summary>
/// 一份试卷的分类信息。**试卷内容本身不在这里**——它是一条
/// <see cref="NoteKind.Pdf"/> 的 <see cref="NoteEntry"/>（<c>IsExam = true</c>），
/// 这里只存「它属于哪个学期哪场考试的哪个科目」。
///
/// <para>
/// 为什么拆成两层：渲染、翻页、批注、导出、备份这些能力已经全部长在 PDF 笔记上了，
/// 试卷借用一下就是现成的；而分类字段会一直长（以后可能加班级、考场、满分），
/// 塞进 index.json 会把它撑爆，也会让老数据读不出来。
/// </para>
/// </summary>
public sealed class ExamPaper
{
    public string Id { get; set; } = "";
    public string NoteId { get; set; } = "";
    public string TermId { get; set; } = "";
    public string RoundId { get; set; } = "";
    public string Subject { get; set; } = ExamSubjects.Other;
    public string Title { get; set; } = "";
    public DateTime Date { get; set; } = DateTime.Today;

    /// <summary>年级（七上…九下），空串表示没填。见 <see cref="ExamGrades"/>。</summary>
    public string Grade { get; set; } = "";

    /// <summary>校区（扶风 / 武功 / 自定义），空串表示没填。见 <see cref="ExamCampuses"/>。</summary>
    public string Campus { get; set; } = "";

    /// <summary>来源：pdf 直接导入 / photo 由照片合成。</summary>
    public string Source { get; set; } = "pdf";

    public int Pages { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>卡片上有没有批注角标。运行期算，不落盘（笔迹可能随后被清掉）。</summary>
    [JsonIgnore]
    public bool Inked { get; set; }

    [JsonIgnore]
    public Brush SubjectBrush => ExamSubjects.BrushOf(Subject);

    [JsonIgnore]
    public string DateText => Date == DateTime.MinValue ? "" : Date.ToString("MM/dd");

    /// <summary>年级简称（八年级上 → 八上）。卡片一行只有 132 DIP，全称塞不下。</summary>
    [JsonIgnore]
    public string GradeText => ExamGrades.Short(Grade);

    [JsonIgnore]
    public string PagesText => $"{Pages} 页";

    [JsonIgnore]
    public string SourceText => Source == "photo" ? "照片合成" : "PDF";

    public override string ToString() => Title;
}

/// <summary>
/// 科目词表与色标。用固定词表而不是自由输入：色标、筛选 chip、分组都靠它，
/// 自由输入会出现「物理」「物理学」「physics」三份互不相认的数据。
/// </summary>
public static class ExamSubjects
{
    public const string Other = "其他";

    public static readonly string[] All =
        ["语文", "数学", "英语", "物理", "化学", "生物", "政治", "历史", "地理", Other];

    private static readonly Dictionary<string, string> Colors = new()
    {
        ["语文"] = "#F2679B",
        ["数学"] = "#4A7CF7",
        ["英语"] = "#3FBFA0",
        // 物理用近乎无彩度的深色：它是用户的主科，原本借的就是旧主色石墨蓝 #48535F。
        // 0.7.0 主色换成 Sage 后跟着偏一点绿，和界面对齐；但刻意压住彩度，
        // 免得和英语 #3FBFA0、生物 #26A69A 两个青绿标签撞在一起分不清。
        ["物理"] = "#46524B",
        ["化学"] = "#E8A33D",
        ["生物"] = "#26A69A",
        ["政治"] = "#D85A30",
        ["历史"] = "#A0785A",
        ["地理"] = "#5C6BC0",
        [Other] = "#9C9CA9"
    };

    private static readonly Dictionary<string, Brush> Cache = [];

    /// <summary>不认识的科目名一律归到「其他」，避免空色标。</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Other;
        var trimmed = name.Trim();
        return All.Contains(trimmed) ? trimmed : Other;
    }

    public static string ColorOf(string? name)
    {
        var key = Normalize(name);
        return Colors.TryGetValue(key, out var hex) ? hex : Colors[Other];
    }

    /// <summary>Brush 是 DependencyObject，必须在 UI 线程建；按科目缓存，只有 10 个。</summary>
    public static Brush BrushOf(string? name)
    {
        var key = Normalize(name);
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var hex = ColorOf(key).TrimStart('#');
        var brush = new SolidColorBrush(Color.FromArgb(
            255,
            Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex.Substring(2, 2), 16),
            Convert.ToByte(hex.Substring(4, 2), 16)));

        Cache[key] = brush;
        return brush;
    }

    /// <summary>
    /// 从文件名猜科目。老师的命名习惯就那么几种：「九年级物理期中.pdf」
    /// 「2026-11 期中-数学.pdf」，含科目名就够用了。
    /// </summary>
    public static string Guess(string fileName)
    {
        foreach (var subject in All)
            if (fileName.Contains(subject, StringComparison.OrdinalIgnoreCase))
                return subject;

        return Other;
    }
}

/// <summary>
/// 年级词表：七年级上 → 九年级下，六档。
///
/// <para>
/// 和科目一样用固定词表而不是自由输入：以后按年级筛选、按年级导出时，
/// 「八年级上」「8上」「初二上」三种写法会变成三份互不相认的数据。
/// </para>
/// </summary>
public static class ExamGrades
{
    public static readonly string[] All =
        ["七年级上", "七年级下", "八年级上", "八年级下", "九年级上", "九年级下"];

    /// <summary>不在词表里的一律当没填，避免拼错的值悄悄混进来。</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var trimmed = name.Trim();
        return All.Contains(trimmed) ? trimmed : "";
    }

    /// <summary>八年级上 → 八上。卡片一行只有 132 DIP 宽，全称塞不下。</summary>
    public static string Short(string? name)
    {
        var full = Normalize(name);
        return full.Length == 0 ? "" : $"{full[0]}{full[^1]}";
    }

    private static readonly System.Text.RegularExpressions.Regex Pattern = new(
        @"([七八九]|[7-9]|初[一二三])\s*年级?\s*[·\-_ ]?\s*([上下])",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 从文件名猜年级（「八上物理.pdf」「9年级下期中.pdf」「初二上学期.pdf」）。
    ///
    /// <para>
    /// 只认带上下学期的明确写法，猜不到就返回空。宁可不填，也不要给一份
    /// 九年级的卷子填成七年级——「九年级物理」这种没写上下册的名字猜不出，
    /// 那就让用户在下拉里选，别自作聪明。
    /// </para>
    /// </summary>
    public static string Guess(string fileName)
    {
        var m = Pattern.Match(fileName);
        if (!m.Success) return "";

        var head = m.Groups[1].Value switch
        {
            "7" or "初一" => "七",
            "8" or "初二" => "八",
            "9" or "初三" => "九",
            var s => s
        };

        return Normalize($"{head}年级{m.Groups[2].Value}");
    }
}

/// <summary>
/// 校区。和年级不同，这里**允许自定义**——机构会开新校区，写死两个迟早不够用，
/// 所以 <see cref="Presets"/> 只是下拉的建议值，真正存的是用户填的字符串。
/// </summary>
public static class ExamCampuses
{
    public static readonly string[] Presets = ["扶风", "武功"];

    /// <summary>下拉里代表「自己输入」的那一项，只用于界面，不会存进数据。</summary>
    public const string Custom = "自定义…";

    public static string Normalize(string? name) => (name ?? "").Trim();

    /// <summary>从文件名或考试名里认出校区（「第一次月考（武功）」）。</summary>
    public static string Guess(string text)
    {
        foreach (var preset in Presets)
            if (text.Contains(preset, StringComparison.Ordinal))
                return preset;
        return "";
    }
}

/// <summary>
/// 试卷库的索引层。存在库目录的 <c>exams.json</c> 里，和 index.json 平级。
///
/// <code>
/// %LOCALAPPDATA%\FocusNote\library\
///   exams.json              学期 / 考试 / 试卷元数据
///   exampdfs\&lt;noteId&gt;.pdf   试卷原件（照片合成的也在这里）
///   notes\&lt;noteId&gt;.fnote    批注笔迹（和笔记同一个格式）
/// </code>
/// </summary>
public static class ExamStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string FilePath => Path.Combine(NoteLibrary.Current.RootDir, "exams.json");

    public static List<ExamTerm> Terms { get; private set; } = [];
    public static List<ExamRound> Rounds { get; private set; } = [];
    public static List<ExamPaper> Papers { get; private set; } = [];

    private sealed class Data
    {
        public List<ExamTerm> Terms { get; set; } = [];
        public List<ExamRound> Rounds { get; set; } = [];
        public List<ExamPaper> Papers { get; set; } = [];
    }

    // ==================== 读写 ====================

    public static void Load()
    {
        Terms = [];
        Rounds = [];
        Papers = [];

        if (!File.Exists(FilePath)) return;

        try
        {
            var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath), Json);
            if (data is null) return;

            Terms = data.Terms ?? [];
            Rounds = data.Rounds ?? [];
            Papers = data.Papers ?? [];
        }
        catch
        {
            // 索引坏了不该让软件打不开：当作没有试卷，文件还在磁盘上可手工恢复
        }

        // 兜底：笔记已经不存在的试卷记录是孤儿，留着只会让界面出现打不开的卡片
        var alive = NoteLibrary.Current.Notes.Select(n => n.Id).ToHashSet();
        Papers.RemoveAll(p => !alive.Contains(p.NoteId));
    }

    public static void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(new Data
            {
                Terms = Terms,
                Rounds = Rounds,
                Papers = Papers
            }, Json);

            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // 落盘失败不影响本次使用
        }
    }

    // ==================== 学期 ====================

    /// <summary>
    /// 当前应该用哪个学期：按今天的日期落进哪个学期区间就用哪个，
    /// 都不匹配就用最近建的那个，再不行按日期造一个（9 月开学算第一学期）。
    /// </summary>
    public static ExamTerm CurrentTerm()
    {
        var today = DateTime.Today;

        var hit = Terms.FirstOrDefault(t => today >= t.Start && today <= t.End);
        if (hit is not null) return hit;

        if (Terms.Count > 0) return Terms.OrderByDescending(t => t.Start).First();

        return EnsureTerm(DefaultTermName(today), DefaultTermRange(today).Start, DefaultTermRange(today).End);
    }

    public static string DefaultTermName(DateTime day)
    {
        var year = day.Month >= 9 ? day.Year : day.Year - 1;
        var half = day.Month >= 9 || day.Month == 1 ? "第一学期" : "第二学期";
        return $"{year}-{year + 1} {half}";
    }

    private static (DateTime Start, DateTime End) DefaultTermRange(DateTime day)
    {
        // 第一学期：9/1 – 次年 1/31；第二学期：2/1 – 8/31
        return day.Month >= 2 && day.Month <= 8
            ? (new DateTime(day.Year, 2, 1), new DateTime(day.Year, 8, 31))
            : (new DateTime(day.Month >= 9 ? day.Year : day.Year - 1, 9, 1),
               new DateTime(day.Month >= 9 ? day.Year + 1 : day.Year, 1, 31));
    }

    public static ExamTerm EnsureTerm(string name, DateTime? start = null, DateTime? end = null)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) name = DefaultTermName(DateTime.Today);

        var existing = Terms.FirstOrDefault(t => t.Name == name);
        if (existing is not null) return existing;

        var range = DefaultTermRange(DateTime.Today);
        var term = new ExamTerm
        {
            Id = NewId("t"),
            Name = name,
            Start = start ?? range.Start,
            End = end ?? range.End
        };

        Terms.Add(term);
        SortTerms();
        Save();
        return term;
    }

    /// <summary>学期按开始时间倒排：最近的在最上面，和左栏习惯一致。</summary>
    private static void SortTerms() =>
        Terms.Sort((a, b) => b.Start.CompareTo(a.Start));

    public static void RenameTerm(ExamTerm term, string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || name == term.Name) return;
        if (Terms.Any(t => t.Id != term.Id && t.Name == name)) return;

        term.Name = name;
        SortTerms();
        Save();
    }

    /// <summary>
    /// 删学期：下属考试和试卷**不删**，统一挂到「未归类」。
    /// 用户想删的通常只是这个分类壳子，不该顺手把几十份试卷一起丢掉。
    /// </summary>
    public static void DeleteTerm(ExamTerm term)
    {
        foreach (var round in Rounds.Where(r => r.TermId == term.Id)) round.TermId = "";
        foreach (var paper in Papers.Where(p => p.TermId == term.Id)) paper.TermId = "";

        Terms.Remove(term);
        Save();
    }

    // ==================== 考试 ====================

    public static List<ExamRound> RoundsOf(string termId) =>
        [.. Rounds.Where(r => r.TermId == termId).OrderByDescending(r => r.Date)];

    public static ExamRound EnsureRound(string termId, string name, DateTime? date = null)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) name = "未命名考试";

        var existing = Rounds.FirstOrDefault(r => r.TermId == termId && r.Name == name);
        if (existing is not null) return existing;

        var round = new ExamRound
        {
            Id = NewId("e"),
            TermId = termId,
            Name = name,
            Date = date ?? DateTime.Today
        };

        Rounds.Add(round);
        Save();
        return round;
    }

    public static void RenameRound(ExamRound round, string name, DateTime? date = null)
    {
        name = (name ?? "").Trim();
        if (name.Length > 0) round.Name = name;
        if (date is not null) round.Date = date.Value;
        Save();
    }

    /// <summary>删考试：卷子挪到「未归类」，不级联删文件。</summary>
    public static void DeleteRound(ExamRound round)
    {
        foreach (var paper in Papers.Where(p => p.RoundId == round.Id)) paper.RoundId = "";
        Rounds.Remove(round);
        Save();
    }

    // ==================== 试卷 ====================

    public static int CountOf(string roundId) => Papers.Count(p => p.RoundId == roundId);

    public static int CountInTerm(string termId) =>
        Papers.Count(p => p.TermId == termId);

    public static ExamPaper? PaperOf(string id) => Papers.FirstOrDefault(p => p.Id == id);

    public static ExamPaper? PaperByNote(string noteId) =>
        Papers.FirstOrDefault(p => p.NoteId == noteId);

    /// <summary>某场考试里出现了哪些科目，按词表顺序排（语文在最前，不会因为导入顺序乱跳）。</summary>
    public static List<string> SubjectsOf(string roundId)
    {
        var used = Papers.Where(p => p.RoundId == roundId).Select(p => p.Subject).Distinct().ToHashSet();
        var list = ExamSubjects.All.Where(used.Contains).ToList();

        // 词表里没有的（理论上不会有，Normalize 已经兜住了）排在最后
        list.AddRange(used.Where(s => !ExamSubjects.All.Contains(s)));
        return list;
    }

    public static void Add(ExamPaper paper)
    {
        Papers.Add(paper);
        Save();
    }

    public static void Remove(ExamPaper paper)
    {
        Papers.Remove(paper);
        Save();
    }

    /// <summary>
    /// 这份试卷有没有写过东西。不解析 ISF——存档头部固定 12 字节、
    /// 每页再占 12 字节（三个长度字段），超过这个体积就说明真有笔迹/文字/图片。
    /// 比读一遍 ISF 便宜得多，几十份试卷一次刷完也不会卡。
    /// </summary>
    public static bool HasInk(string noteId, int pages)
    {
        try
        {
            var path = Path.Combine(NoteLibrary.Current.NotesDir, noteId + ".fnote");
            if (!File.Exists(path)) return false;

            var size = new FileInfo(path).Length;
            return size > 12 + Math.Max(1, pages) * 12L;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>重建"有没有批注"标记。进板块和保存后各刷一次即可。</summary>
    public static void RefreshInkFlags()
    {
        foreach (var paper in Papers)
            paper.Inked = HasInk(paper.NoteId, paper.Pages);
    }

    private static string NewId(string prefix) => prefix + Guid.NewGuid().ToString("N")[..10];
}
