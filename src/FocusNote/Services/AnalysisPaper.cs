using System.Text;
using System.Text.Json;

namespace FocusNote.Services;

/// <summary>
/// 试卷分析板块自己的一份卷子（0.9.100）。
///
/// <para>刻意不复用 <see cref="ExamPaper"/>：试卷库那套带着学期 / 轮次 / 年级 / 校区，
/// 是「按教学进度归档」的思路；分析台只关心「这份卷子叫什么、PDF 在哪」。
/// 两边各存各的（库在 exams.json + exampdfs，这边在 analysis/papers.json + analysis/pdfs），
/// 互不牵连 —— 删试卷库的卷子不会带走分析报告，反之亦然。</para>
/// </summary>
internal sealed class AnalysisPaper
{
    public string Id { get; set; } = "";

    /// <summary>用户在导入时输入的名字，也是报告标题和导出文件名的来源。</summary>
    public string Title { get; set; } = "";

    /// <summary>相对笔记库根目录的 PDF 路径，如 <c>analysis/pdfs/ap1a2b3c.pdf</c>。</summary>
    public string PdfRelPath { get; set; } = "";

    public int Pages { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>photo = 由照片合成，pdf = 直接拖进来的 PDF。</summary>
    public string Source { get; set; } = "pdf";

    /// <summary>科目。导入时不再问，由 AI 从题目里判断后回填；也可以一直为空。</summary>
    public string Subject { get; set; } = "";
}

/// <summary>
/// <c>library/analysis/papers.json</c> 的读写。整个列表一次读进内存（几十份也就几 KB），
/// 改动后整体重写 —— 比增量维护索引简单，也不会出现「列表里有、文件没了」的半截状态。
/// </summary>
internal static class AnalysisPaperStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static List<AnalysisPaper>? _papers;

    private static string Dir => Path.Combine(NoteLibrary.Current.RootDir, "analysis");
    private static string PdfDir => Path.Combine(Dir, "pdfs");
    private static string IndexPath => Path.Combine(Dir, "papers.json");

    /// <summary>全部卷子，按导入时间倒序（新的在前）。</summary>
    public static IReadOnlyList<AnalysisPaper> All
    {
        get
        {
            EnsureLoaded();
            return _papers!;
        }
    }

    public static AnalysisPaper? Find(string id) =>
        All.FirstOrDefault(p => p.Id == id);

    public static bool PdfExists(AnalysisPaper paper) => File.Exists(AbsPath(paper));

    /// <summary>给新卷子留一个 PDF 落点（相对路径直接存进 JSON，跟着库目录搬也不怕）。</summary>
    public static string NewPdfRelPath() =>
        "analysis/pdfs/ap" + Guid.NewGuid().ToString("N")[..10] + ".pdf";

    public static string AbsPath(AnalysisPaper paper)
    {
        var rel = (paper.PdfRelPath ?? "").Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(NoteLibrary.Current.RootDir, rel);
    }

    public static string AbsPdfPath(string pdfRelPath)
    {
        var rel = (pdfRelPath ?? "").Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(NoteLibrary.Current.RootDir, rel);
    }

    public static void Add(AnalysisPaper paper)
    {
        EnsureLoaded();
        _papers!.RemoveAll(p => p.Id == paper.Id);
        _papers.Add(paper);
        SortAndSave();
    }

    /// <summary>改名、回填科目、页数变了都走这里。</summary>
    public static void Update(AnalysisPaper paper)
    {
        EnsureLoaded();
        var idx = _papers!.FindIndex(p => p.Id == paper.Id);
        if (idx < 0) _papers.Add(paper);
        SortAndSave();
    }

    /// <summary>
    /// 每次写盘前统一按导入时间倒序排。不能只靠 Insert(0)：
    /// 连续导入两份时后加的那份会排到最前面，而它的 CreatedAt 可能更早
    /// （搬过来的卷子带的是原日期），卡片顺序就会跟日期对不上。
    /// </summary>
    private static void SortAndSave()
    {
        _papers!.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        Save();
    }

    /// <summary>连 PDF 一起删。报告由调用方顺手清（见 MainWindow 的删除动作）。</summary>
    public static void Remove(string id)
    {
        EnsureLoaded();
        var paper = _papers!.FirstOrDefault(p => p.Id == id);
        if (paper is null) return;

        _papers.Remove(paper);
        Save();

        try { File.Delete(AbsPath(paper)); }
        catch { /* 文件被占用就留着，下次库里也不会引用它 */ }
    }

    public static int Count
    {
        get { EnsureLoaded(); return _papers!.Count; }
    }

    private static void EnsureLoaded()
    {
        if (_papers is not null) return;

        _papers = [];

        try
        {
            if (!File.Exists(IndexPath)) return;

            var list = JsonSerializer.Deserialize<List<AnalysisPaper>>(
                File.ReadAllText(IndexPath), Json);
            if (list is null) return;

            // 坏条目直接丢：少了标题还能补，留着会让整个板块点一下就抛
            _papers = list.Where(p => !string.IsNullOrWhiteSpace(p.Id)).ToList();
            _papers.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        }
        catch
        {
            // 索引坏了就当没有，别让首页打不开
            _papers = [];
        }
    }

    private static void Save()
    {
        Directory.CreateDirectory(Dir);
        Directory.CreateDirectory(PdfDir);

        var temp = IndexPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_papers, Json), Encoding.UTF8);
        File.Move(temp, IndexPath, overwrite: true);
    }

    /// <summary>备份还原后要让缓存失效，否则还原的卷子看不见。</summary>
    public static void Invalidate() => _papers = null;

    /// <summary>纯本地自检：增删改查 + 文件落点，不联网。</summary>
    internal static string SelfTest()
    {
        var id = "ap" + Guid.NewGuid().ToString("N")[..8];
        var rel = "analysis/pdfs/" + id + ".pdf";
        var abs = AbsPdfPath(rel);
        var lines = new List<string>();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
            File.WriteAllBytes(abs, [1, 2, 3]);

            Add(new AnalysisPaper
            {
                Id = id, Title = "自检卷", PdfRelPath = rel, Pages = 3,
                Source = "photo", Subject = "物理"
            });

            var back = Find(id);
            var ok = back is not null && back.Title == "自检卷" && back.Pages == 3
                     && PdfExists(back);
            lines.Add($"crud add={(back is not null ? "ok" : "FAIL")} "
                      + $"pdf={(back is not null && PdfExists(back))} {(ok ? "ok" : "FAIL")}");

            back!.Title = "改了名";
            back.Subject = "数学";
            Update(back);
            var renamed = Find(id);
            lines.Add($"update title={renamed?.Title} subject={renamed?.Subject} "
                      + $"{(renamed?.Title == "改了名" && renamed.Subject == "数学" ? "ok" : "FAIL")}");

            Remove(id);
            lines.Add($"remove gone={Find(id) is null} pdf={!File.Exists(abs)} "
                      + $"{(Find(id) is null && !File.Exists(abs) ? "ok" : "FAIL")}");

            lines.Add($"count={Count}");
        }
        catch (Exception ex)
        {
            lines.Add("FAIL " + ex.GetType().Name + " " + ex.Message);
        }

        return "ANALYSIS-PAPER " + string.Join(" | ", lines);
    }
}
