using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusNote.Services;

/// <summary>
/// 一个备份包的摘要。列表里只显示这些，**不打开整包**——
/// 包里可能有几百兆 PDF，为了显示一行字去解压不值得。
/// </summary>
public sealed class BackupInfo
{
    public string FilePath { get; init; } = "";
    public DateTime CreatedAt { get; init; }
    public long Bytes { get; init; }
    public int NoteCount { get; init; }
    public int PdfCount { get; init; }
    public bool IncludePdf { get; init; }
    public int Format { get; init; }

    /// <summary>包坏了也照样列出来（灰着显示），让用户知道它存在、能手动处理。</summary>
    public bool Broken { get; init; }

    public string FileName => Path.GetFileName(FilePath);

    /// <summary>这个包在哪个目录里。列表可能同时混着新位置和旧目录的包，要能分辨。</summary>
    public string SourceDir => Path.GetDirectoryName(FilePath) ?? "";

    public string TimeText => Broken ? FileName : CreatedAt.ToString("yyyy年M月d日 HH:mm");

    public string SizeText => Bytes >= 1 << 20
        ? $"{Bytes / 1048576.0:0.#} MB"
        : $"{Math.Max(1, Bytes / 1024)} KB";

    public string DetailText => Broken
        ? "这个文件读不出来，可能不是焦点笔记的备份"
        : $"{NoteCount} 本笔记" + (IncludePdf ? $" · 含 {PdfCount} 个 PDF 原件" : " · 仅笔记数据");
}

/// <summary>还原结果。缺 PDF 是常态（选了「仅笔记数据」时），要如实告诉用户。</summary>
public sealed class RestoreResult
{
    public int NoteCount { get; set; }
    public int RestoredPdf { get; set; }

    /// <summary>还原回来的图片文件数（笔记里插入的图）。</summary>
    public int RestoredImage { get; set; }

    /// <summary>还原回来的试卷原件数。</summary>
    public int RestoredExamPdf { get; set; }

    /// <summary>备份里有引用、但这台机器上没有的 PDF（换电脑时常见）。</summary>
    public List<string> MissingPdf { get; } = [];

    /// <summary>还原前自动留的安全副本目录，出问题可以手工拿回来。</summary>
    public string SafetyDir { get; set; } = "";
}

/// <summary>
/// 备份与还原。
///
/// <para>
/// **为什么是「用户自己选一个目录」而不是直连网盘 API**：百度网盘开放平台的
/// AppKey 是「应用身份」，得由软件作者实名申请并审核，用户光登录账号拿不到；
/// 而百度网盘客户端的「同步空间」本身就是一个普通本地目录，写进去客户端会自动上云。
/// 所以这里做的是「把整库打成一个包写进指定目录」，用户把目录指到
/// <c>BaiduNetdiskWorkspace\焦点笔记备份</c> 就走网盘，指到 U 盘就本地备份，两不耽误。
/// </para>
///
/// <para>
/// 包内结构（和库目录一一对应，还原就是「按原样铺回去」）：
/// <code>
/// manifest.json      清单：时间、笔记数、含不含 PDF
/// index.json         笔记元数据（标题、文件夹、标签、页数…）
/// folders.json       文件夹树（含空文件夹）
/// settings.json      笔的粗细、美化开关这些偏好
/// notes/&lt;id&gt;.fnote       每页笔迹
/// images/&lt;id&gt;/*.png     笔记里插入的图片（按笔记 Id 分目录）
/// pdfs/&lt;id&gt;.pdf         导入的 PDF 副本（可选）
/// </code>
/// </para>
/// </summary>
public static class BackupService
{
    public const int Format = 1;

    private const string ManifestName = "manifest.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 默认备份目录。优先用百度网盘客户端的同步空间（开着就自动上云），
    /// 没开就退回「文档\焦点笔记备份」——不硬塞一个不存在的路径给用户。
    /// </summary>
    public static string DefaultDir =>
        DetectNetdiskSyncDir() is { } sync
            ? Path.Combine(sync, "焦点笔记备份")
            : Path.Combine(LegacyLocalDir);

    /// <summary>纯本机目录（不走网盘）。有同步空间时它只是「旧备份的老家」。</summary>
    public static string LegacyLocalDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "焦点笔记备份");

    /// <summary>
    /// 同步空间根目录的候选名字。客户端版本不同叫法不一样，用户还能自己改名。
    /// <para>
    /// <c>BaiduSyncdisk</c> 也在里面：用户把「落地位置」直接选成 <c>E:\</c> 时，
    /// 同步盘根就落在 <c>E:\BaiduSyncdisk</c>（本机现状），不再有父目录可下钻。
    /// </para>
    /// </summary>
    private static readonly string[] SyncDirNames =
    [
        "BaiduSyncdisk",
        "BaiduNetdiskWorkspace",
        "百度网盘同步空间",
        "同步空间",
        "BaiduNetdiskSyncSpace"
    ];

    /// <summary>
    /// 这台机器上百度网盘的同步空间在哪。没开同步空间返回 null。
    ///
    /// <para>
    /// 只查主目录是不够的：客户端允许把同步空间放到任意盘（<c>E:\同步空间</c>、<c>E:\BaiduSyncdisk</c>），
    /// 那样按 <c>%USERPROFILE%\BaiduNetdiskWorkspace</c> 去找必然扑空，
    /// 备份就会静默退回本地文档目录 —— 用户以为在备份到网盘，其实一个字节都没上去。
    /// 所以这里再扫各本地盘的根目录（一层 + 名字相关的两层）。
    /// </para>
    ///
    /// <para>
    /// **为什么是打分而不是「先扫到就用」**：客户端换过一次同步位置之后，旧目录常常只剩一个
    /// 空壳 <c>BaiduSyncdisk</c>（里面只有 <c>.cache</c>，没有 <c>desktop.ini</c>、没有任何文件）。
    /// 谁先进枚举顺序谁就赢，会把备份写进这个永远不上传的空壳里。所以把所有候选都收集起来，
    /// 按「像不像正在用的那个」打分取最高：名字是客户端默认的、有 <c>.cache</c>、今天还在同步、
    /// 挂着 <c>desktop.ini</c>、里面有真实资料 —— 每条都加分；从父目录下钻得来的扣分。
    /// </para>
    /// </summary>
    public static string? DetectNetdiskSyncDir() =>
        ScoreSyncRoots().OrderByDescending(x => x.Score).Select(x => x.Dir).FirstOrDefault();

    /// <summary>
    /// 自检用：把所有候选和它们的分数列成一行。探测「选错了目录」时，
    /// 看分数就能知道是名字没认出来、还是空壳被当成真盘了。
    /// </summary>
    public static string DescribeCandidates() =>
        string.Join(" | ", ScoreSyncRoots()
            .OrderByDescending(x => x.Score)
            .Select(x => $"{x.Dir}={x.Score}"));

    private static List<(string Dir, int Score)> ScoreSyncRoots()
    {
        var list = new List<(string Dir, int Score)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (raw, fromParent) in SyncCandidates())
        {
            var root = ResolveSyncRoot(raw);

            // 下钻过也算「从父目录找到的」：命中的是用户上回选的位置，不是同步盘根本身
            var drilled = fromParent || !SameDir(raw, root);

            if (!seen.Add(root)) continue;
            list.Add((root, SyncRootScore(root, drilled)));
        }

        return list;
    }

    /// <summary>所有可能是同步空间（或其父目录）的目录，带上「是不是下钻一层才找到的」。</summary>
    private static IEnumerable<(string Dir, bool FromParent)> SyncCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        foreach (var name in SyncDirNames)
        {
            var dir = Path.Combine(home, name);
            if (Directory.Exists(dir)) yield return (dir, false);
        }

        var roots = LocalDriveRoots();

        // 各盘根第一层：D:\同步空间 / E:\BaiduSyncdisk / E:\百度网盘同步空间 都是这一层
        foreach (var root in roots)
        foreach (var dir in SafeDirs(root))
            if (LooksLikeSyncDir(dir)) yield return (dir, false);

        // 再往里一层（D:\Baidu\同步空间）。只进名字带「百度 / 网盘 / 同步 / sync」的目录，
        // 否则光是 C:\Windows 这一层就有几百个子目录，扫起来白花时间。
        foreach (var root in roots)
        foreach (var top in SafeDirs(root))
        {
            var name = Path.GetFileName(top);
            var related = name.Contains("Baidu", StringComparison.OrdinalIgnoreCase)
                       || name.Contains("网盘", StringComparison.Ordinal)
                       || name.Contains("同步", StringComparison.Ordinal)
                       || name.Contains("sync", StringComparison.OrdinalIgnoreCase);
            if (!related) continue;

            foreach (var dir in SafeDirs(top))
                if (LooksLikeSyncDir(dir)) yield return (dir, true);
        }
    }

    /// <summary>
    /// 给一个同步盘根候选打分，越大越像「客户端正在用的那个」。
    /// 权重都调过：一个「名字默认 + 今天还在同步 + 有 desktop.ini + 有真实资料」的新根
    /// （60+30+60+15+30=195）稳定压过「搬走后留下的空壳」（60+30+60-20=130）。
    /// </summary>
    private static int SyncRootScore(string dir, bool fromParent)
    {
        var score = 0;

        var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        score += string.Equals(name, "BaiduSyncdisk", StringComparison.OrdinalIgnoreCase) ? 60 : 30;

        // .cache 是客户端自己建的，普通用户不会造
        var cache = Path.Combine(dir, ".cache");
        if (Directory.Exists(cache))
        {
            score += 30;
            if (HasFreshSyncCache(cache)) score += 60;
        }

        // desktop.ini 是客户端给同步盘根挂图标/属性的，空壳里没有
        if (File.Exists(Path.Combine(dir, "desktop.ini"))) score += 15;

        // 除 .cache / desktop.ini 之外还有东西 → 是真在用的盘，不是搬家留下的空壳
        if (HasPayload(dir)) score += 30;

        // 从父目录下钻才找到的：那是用户上回选的位置，通常正是被替换掉的那个
        if (fromParent) score -= 20;

        return score;
    }

    /// <summary><c>.cache</c> 里有没有今天（或这两天）的日期目录 —— 客户端今天还跑过。</summary>
    private static bool HasFreshSyncCache(string cache)
    {
        try
        {
            foreach (var child in Directory.GetDirectories(cache))
            {
                var name = Path.GetFileName(child);
                if (name.Length != 8 || !int.TryParse(name, out _)) continue;
                if (!DateTime.TryParseExact(name, "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var day)) continue;

                if ((DateTime.Today - day.Date).TotalDays <= 2) return true;
            }
        }
        catch { }

        return false;
    }

    /// <summary>同步盘根里除客户端自己的 <c>.cache</c> / <c>desktop.ini</c> 之外，还有没有用户的东西。</summary>
    private static bool HasPayload(string dir)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var name = Path.GetFileName(entry);
                if (string.Equals(name, ".cache", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                return true;
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// <paramref name="dir"/> 是不是落在「搬家后留下的同步盘空壳」里：往上找一层
    /// <c>BaiduSyncdisk</c>，它既没有 <c>desktop.ini</c> 也没有真实内容，只剩 <c>.cache</c>。
    /// 往这种目录备份永远不会上传。
    /// </summary>
    private static bool IsDeadSyncShell(string dir)
    {
        try
        {
            for (var cur = new DirectoryInfo(dir.TrimEnd(Path.DirectorySeparatorChar)); cur is not null; cur = cur.Parent)
            {
                if (!string.Equals(cur.Name, "BaiduSyncdisk", StringComparison.OrdinalIgnoreCase)) continue;

                return !File.Exists(Path.Combine(cur.FullName, "desktop.ini"))
                       && !HasPayload(cur.FullName);
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// 把用户选的备份目录收敛成「真会上云的那一层」。
    ///
    /// <para>
    /// 两种要纠正的选法：
    /// ① 直接选中同步盘根（<c>E:\BaiduSyncdisk</c>）—— 备份包会散在根上，
    ///    和真正要同步的资料混在一起，所以收进 <c>焦点笔记备份</c> 子目录；
    /// ② 选中的是搬家留下的空壳路径 —— 写进去永远不上传，跟随到当前真实的同步盘。
    /// </para>
    /// <para>没有同步空间时原样返回：用户指到 U 盘就还是 U 盘。</para>
    /// </summary>
    public static string NormalizeBackupDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return dir;

        var sync = DetectNetdiskSyncDir();
        if (sync is null) return dir;

        if (SameDir(dir, sync) || IsDeadSyncShell(dir))
            return Path.Combine(sync, "焦点笔记备份");

        return dir;
    }

    /// <summary>
    /// 把「同步空间的位置」收敛成「真正会上云的那一层」。
    ///
    /// <para>
    /// 百度网盘在用户选的位置下会建一个 <c>BaiduSyncdisk</c> 子目录，那才是同步盘根：
    /// 客户端在它里面建 <c>.cache\yyyyMMdd</c>、挂 workspace 图标。父目录（比如本机
    /// <c>E:\同步空间</c>）只是用户当初选的落地位置，同级的其它文件夹是本地资料，
    /// **写进父目录不会上传**。所以认到 BaiduSyncdisk 就往下钻一层。
    /// </para>
    /// </summary>
    private static string ResolveSyncRoot(string dir)
    {
        foreach (var child in SafeDirs(dir))
            if (string.Equals(Path.GetFileName(child), "BaiduSyncdisk", StringComparison.OrdinalIgnoreCase))
                return child;

        return dir;
    }

    /// <summary>本机硬盘的根目录。跳过光驱和网络盘：它们没就绪时枚举会卡住好几秒。</summary>
    private static List<string> LocalDriveRoots()
    {
        var list = new List<string>();

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch { return list; }

        foreach (var drive in drives)
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                if (!drive.IsReady) continue;
                list.Add(drive.RootDirectory.FullName);
            }
            catch { }
        }

        return list;
    }

    /// <summary>列子目录，读不了就当成空（UAC 挡住的目录会抛异常）。</summary>
    private static string[] SafeDirs(string dir)
    {
        try { return Directory.GetDirectories(dir); }
        catch { return []; }
    }

    private static bool LooksLikeSyncDir(string dir)
    {
        var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        foreach (var candidate in SyncDirNames)
            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase)) return true;

        foreach (var child in SafeDirs(dir))
            if (string.Equals(Path.GetFileName(child), "BaiduSyncdisk", StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    // ==================== 备份 ====================

    /// <summary>
    /// 把整库打成一个 zip 写进 <paramref name="targetDir"/>。
    /// <paramref name="progress"/> 回的是「第几本/共几本」，界面拿去做进度条。
    /// </summary>
    public static BackupInfo Create(
        string targetDir, bool includePdf, IProgress<(int Done, int Total, string What)>? progress = null)
    {
        var lib = NoteLibrary.Current;
        var root = lib.RootDir;

        if (IsSameOrInside(targetDir, root))
            throw new InvalidOperationException("备份目录不能放在笔记库里面，否则会把备份自己打包进去。");

        Directory.CreateDirectory(targetDir);

        var entries = lib.Notes.ToList();
        var pdfFiles = includePdf
            ? Directory.GetFiles(lib.PdfDir, "*.pdf").ToList()
            : [];

        var total = Math.Max(1, entries.Count + (includePdf ? 1 : 0));
        var stamp = DateTime.Now;
        var target = Path.Combine(targetDir, $"focusnote-backup-{stamp:yyyyMMdd-HHmmss}.zip");

        // 同一秒点两次会撞名：退一格，别覆盖上一份
        var n = 2;
        while (File.Exists(target))
            target = Path.Combine(targetDir, $"focusnote-backup-{stamp:yyyyMMdd-HHmmss}-{n++}.zip");

        var manifest = new Manifest
        {
            Format = Format,
            CreatedAt = stamp,
            AppVersion = typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "",
            NoteCount = entries.Count,
            PdfCount = pdfFiles.Count,
            IncludePdf = includePdf,
            Notes = entries.Select(e => new ManifestNote
            {
                Id = e.Id,
                Title = e.Title,
                Kind = (int)e.Kind,
                Folder = e.Folder,
                Pages = e.PageCount,
                PdfFile = e.PdfFile,
                UpdatedAt = e.UpdatedAt
            }).ToList()
        };

        // 先写临时文件再改名：网盘客户端会盯着目录，半个包被同步上去比没有更糟
        var temp = target + ".part";

        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                // personal-glyphs.json 是用户一笔一笔教出来的字形记忆，属于资产，跟着备份走
                foreach (var name in new[] { "index.json", "folders.json", "folder-colors.json", "settings.json", "personal-glyphs.json" })
                {
                    var path = Path.Combine(root, name);
                    if (File.Exists(path)) zip.CreateEntryFromFile(path, name, CompressionLevel.Optimal);
                }

                // 1.2.5：文件夹排序迁移哨兵也跟着走 —— 否则从 1.2.5 备份还原后，
                // folders.json 里明明是用户调好的顺序，哨兵却丢了，迁移会重跑把它按名字覆盖。
                var orderStamp = Path.Combine(root, ".folder-order-v1250");
                if (File.Exists(orderStamp))
                    zip.CreateEntryFromFile(orderStamp, ".folder-order-v1250", CompressionLevel.Optimal);

                // 试卷索引：体积只有几 KB，但少了它整库还原之后试卷全都看不见
                // （PDF 还在磁盘上，却没人知道它们属于哪个学期哪场考试）
                var examIndex = Path.Combine(root, "exams.json");
                if (File.Exists(examIndex))
                    zip.CreateEntryFromFile(examIndex, "exams.json", CompressionLevel.Optimal);

                // 班级名单也是用户资产（RosterStore 的注释已经写明应与备份同行）。
                var roster = Path.Combine(root, "roster.json");
                if (File.Exists(roster))
                    zip.CreateEntryFromFile(roster, "roster.json", CompressionLevel.Optimal);

                // 课件索引：课件本体是外部文件、只存绝对路径，但索引丢了仍要重新添加一遍。
                var coursewareIndex = Path.Combine(root, "courseware", "index.json");
                if (File.Exists(coursewareIndex))
                    zip.CreateEntryFromFile(coursewareIndex, "courseware/index.json",
                        CompressionLevel.Optimal);

                // 试卷分析报告：老师改过分之后是资产，丢了要重新花 Key 分析一遍
                var analysisDir = Path.Combine(root, "exam-analysis");
                if (Directory.Exists(analysisDir))
                    foreach (var json in Directory.GetFiles(analysisDir, "*.json"))
                        zip.CreateEntryFromFile(json, "exam-analysis/" + Path.GetFileName(json),
                            CompressionLevel.Optimal);

                // 分析台的卷子清单 + 原件（0.9.100 起它有自己的存储，和试卷库互不相干）。
                // 少了 papers.json 就只剩一堆没主人的报告，点开卡片全是「找不到试卷原件」。
                var analysisPapers = Path.Combine(root, "analysis");
                var analysisIndex = Path.Combine(analysisPapers, "papers.json");
                if (File.Exists(analysisIndex))
                    zip.CreateEntryFromFile(analysisIndex, "analysis/papers.json",
                        CompressionLevel.Optimal);

                var analysisPdfs = Path.Combine(analysisPapers, "pdfs");
                if (Directory.Exists(analysisPdfs))
                    foreach (var pdf in Directory.GetFiles(analysisPdfs, "*.pdf"))
                        zip.CreateEntryFromFile(pdf, "analysis/pdfs/" + Path.GetFileName(pdf),
                            CompressionLevel.NoCompression);

                var done = 0;
                foreach (var entry in entries)
                {
                    var path = Path.Combine(lib.NotesDir, entry.Id + ".fnote");
                    if (File.Exists(path))
                        zip.CreateEntryFromFile(path, "notes/" + entry.Id + ".fnote", CompressionLevel.Optimal);

                    done++;
                    if (done % 5 == 0 || done == entries.Count)
                        progress?.Report((done, total, "正在打包笔记"));
                }

                // 插入的图片：和 PDF 一样是「原件」，不带上就等于还原后满屏空白框
                var imageFiles = Directory.Exists(lib.ImagesDir)
                    ? Directory.GetFiles(lib.ImagesDir, "*", SearchOption.AllDirectories)
                    : [];
                if (imageFiles.Length > 0)
                {
                    progress?.Report((done, total, "正在打包图片"));
                    foreach (var file in imageFiles)
                    {
                        var rel = Path.GetRelativePath(lib.ImagesDir, file);
                        zip.CreateEntryFromFile(file, "images/" + rel.Replace('\\', '/'),
                            CompressionLevel.Optimal);
                    }
                }

                // 试卷原件：**无条件带上**，不跟随 includePdf 开关。
                // 教材 PDF 丢了还能再下一份，试卷原件丢了就是真丢了。
                var examFiles = Directory.Exists(lib.ExamPdfDir)
                    ? Directory.GetFiles(lib.ExamPdfDir, "*.pdf")
                    : [];
                if (examFiles.Length > 0)
                {
                    progress?.Report((done, total, "正在打包试卷原件"));
                    foreach (var pdf in examFiles)
                        zip.CreateEntryFromFile(pdf, "exampdfs/" + Path.GetFileName(pdf),
                            CompressionLevel.NoCompression);
                }

                if (includePdf)
                {
                    progress?.Report((done, total, "正在打包 PDF 原件"));
                    foreach (var pdf in pdfFiles)
                        zip.CreateEntryFromFile(pdf, "pdfs/" + Path.GetFileName(pdf), CompressionLevel.NoCompression);
                }

                // manifest 最后写：写完这份，包才算完整
                var mf = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                using (var w = new StreamWriter(mf.Open()))
                    w.Write(JsonSerializer.Serialize(manifest, Json));
            }

            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }

        return new BackupInfo
        {
            FilePath = target,
            CreatedAt = stamp,
            Bytes = new FileInfo(target).Length,
            NoteCount = manifest.NoteCount,
            PdfCount = manifest.PdfCount,
            IncludePdf = includePdf,
            Format = Format
        };
    }

    // ==================== 列表 ====================

    /// <summary>
    /// 列出目录里的备份包，新的在前。只读 zip 中央目录里的 manifest，不解压内容。
    /// </summary>
    public static List<BackupInfo> List(string dir) => List([dir]);

    /// <summary>
    /// 从多个目录里凑一份备份列表，按时间倒序。
    ///
    /// <para>
    /// 用得上它的场景很具体：用户原本在本地文档目录备份，后来开了网盘同步空间，
    /// 默认位置切到网盘 —— 如果只列新位置，他以前那些包就像凭空消失了。
    /// 所以还原时把旧目录也一起列上。
    /// </para>
    /// </summary>
    public static List<BackupInfo> List(IEnumerable<string> dirs)
    {
        var result = new List<BackupInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (!seen.Add(Path.GetFullPath(dir))) continue;
            if (!Directory.Exists(dir)) continue;

            try
            {
                foreach (var path in Directory.GetFiles(dir, "*.zip"))
                {
                    var info = ReadInfo(path);
                    if (info is not null) result.Add(info);
                }
            }
            catch { }
        }

        return [.. result.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.FileName)];
    }

    /// <summary>
    /// 把 <paramref name="from"/> 里的备份包拷到 <paramref name="to"/>，同名跳过。
    /// 用户开了同步空间后，以前攒在本机的包得搬一份进去才算真上云。
    /// </summary>
    public static int CopyArchives(string from, string to)
    {
        if (!Directory.Exists(from)) return 0;

        Directory.CreateDirectory(to);
        var n = 0;

        foreach (var src in Directory.GetFiles(from, "*.zip"))
        {
            var dst = Path.Combine(to, Path.GetFileName(src));
            if (File.Exists(dst)) continue;

            try
            {
                File.Copy(src, dst, overwrite: false);
                n++;
            }
            catch { }
        }

        return n;
    }

    private static BackupInfo? ReadInfo(string path)
    {
        long bytes = 0;
        try { bytes = new FileInfo(path).Length; } catch { }

        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry(ManifestName);
            if (entry is null) return null;

            using var reader = new StreamReader(entry.Open());
            var manifest = JsonSerializer.Deserialize<Manifest>(reader.ReadToEnd());
            if (manifest is null || manifest.Format > Format) return null;

            return new BackupInfo
            {
                FilePath = path,
                CreatedAt = manifest.CreatedAt,
                Bytes = bytes,
                NoteCount = manifest.NoteCount,
                PdfCount = manifest.PdfCount,
                IncludePdf = manifest.IncludePdf,
                Format = manifest.Format
            };
        }
        catch
        {
            // 网盘同步到一半、或者根本不是我们的包：列出文件名但标成坏包
            return new BackupInfo { FilePath = path, Bytes = bytes, Broken = true, Format = -1 };
        }
    }

    // ==================== 还原 ====================

    /// <summary>
    /// 用备份包覆盖当前库。<paramref name="includePdf"/> 为 false 时**不动**本地 pdfs 目录
    /// （包里没 PDF，删了就真没了）。
    ///
    /// <para>调用前必须把所有打开的笔记关掉并落盘，否则会被正在写的会话盖回去。</para>
    /// </summary>
    public static RestoreResult Restore(
        string zipPath, bool includePdf, IProgress<(int Done, int Total, string What)>? progress = null)
    {
        var lib = NoteLibrary.Current;
        var root = lib.RootDir;

        var staging = Path.Combine(Path.GetTempPath(), "focusnote-restore-" + Guid.NewGuid().ToString("N")[..8]);
        string? safety = null;
        var safetyReady = false;

        try
        {
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(zipPath, staging);

            var manifestPath = Path.Combine(staging, ManifestName);
            if (!File.Exists(manifestPath))
                throw new InvalidOperationException("这个文件不是焦点笔记的备份包（缺少 manifest.json）。");

            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath))
                           ?? throw new InvalidOperationException("备份包的清单读不出来。");

            if (manifest.Format > Format)
                throw new InvalidOperationException("这个备份来自更新版本的焦点笔记，请先升级软件。");

            // ---- 安全副本：还原是不可逆操作，当前库必须先留一份
            // 只带笔记数据（1MB 级）。PDF 原件几百兆，而还原默认也不碰 pdfs 目录；
            // 只有用户明确「连 PDF 一起还原」时才把 pdfs 也留底。
            safety = Path.Combine(
                Path.GetDirectoryName(root.TrimEnd('\\')) ?? root,
                "restore-safety-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));

            var result = new RestoreResult { NoteCount = manifest.NoteCount, SafetyDir = safety };
            CopyDir(root, safety, includePdf);
            safetyReady = true;

            progress?.Report((0, 3, "正在备份当前数据"));

            progress?.Report((1, 3, "正在还原笔记数据"));

            // 试卷分析报告：先清空现有目录再拷，否则还原旧包后新报告会变成孤儿
            var stagingAnalysis = Path.Combine(staging, "exam-analysis");
            var liveAnalysis = Path.Combine(root, "exam-analysis");
            if (Directory.Exists(stagingAnalysis))
            {
                Directory.CreateDirectory(liveAnalysis);
                foreach (var old in Directory.GetFiles(liveAnalysis, "*.json"))
                    try { File.Delete(old); } catch { }
                foreach (var json in Directory.GetFiles(stagingAnalysis, "*.json"))
                    File.Copy(json, Path.Combine(liveAnalysis, Path.GetFileName(json)), overwrite: true);
            }

            // 分析台自己的卷子清单和 PDF（0.9.100）。清单要整体替换，
            // 否则还原后会混进「本地有、备份没有」的卷子，卡片点开是空 PDF。
            var stagingPapers = Path.Combine(staging, "analysis", "papers.json");
            var liveAnalysisRoot = Path.Combine(root, "analysis");
            if (File.Exists(stagingPapers))
            {
                Directory.CreateDirectory(liveAnalysisRoot);
                File.Copy(stagingPapers, Path.Combine(liveAnalysisRoot, "papers.json"), overwrite: true);

                var stagingPdfs = Path.Combine(staging, "analysis", "pdfs");
                var livePdfs = Path.Combine(liveAnalysisRoot, "pdfs");
                Directory.CreateDirectory(livePdfs);

                foreach (var old in Directory.GetFiles(livePdfs, "*.pdf"))
                    try { File.Delete(old); } catch { }

                if (Directory.Exists(stagingPdfs))
                    foreach (var pdf in Directory.GetFiles(stagingPdfs, "*.pdf"))
                        File.Copy(pdf, Path.Combine(livePdfs, Path.GetFileName(pdf)), overwrite: true);

                // 缓存里还是还原前那份清单，不失效的话界面看不到刚还原的卷子
                AnalysisPaperStore.Invalidate();
            }

            // settings.json 故意不还原：那是这台机器的笔粗细/美化开关，
            // 用别的机器的偏好覆盖没有意义，还可能让用户以为笔坏了。

            // ---- 笔记文件
            progress?.Report((2, 3, "正在还原笔记"));
            var stagingNotes = Path.Combine(staging, "notes");
            if (Directory.Exists(stagingNotes))
            {
                // 先清掉旧的 .fnote：备份包里没有的笔记就是「备份时还没建」，
                // 留着会和 index.json 对不上（打开时报找不到页）
                foreach (var old in Directory.GetFiles(lib.NotesDir, "*.fnote"))
                {
                    try { File.Delete(old); } catch { }
                }

                foreach (var file in Directory.GetFiles(stagingNotes, "*.fnote"))
                    File.Copy(file, Path.Combine(lib.NotesDir, Path.GetFileName(file)), overwrite: true);
            }

            // ---- 插入的图片：按笔记 Id 分目录整体还原，旧目录先清干净
            var stagingImages = Path.Combine(staging, "images");
            if (Directory.Exists(stagingImages))
            {
                foreach (var old in Directory.GetDirectories(lib.ImagesDir))
                {
                    try { Directory.Delete(old, recursive: true); } catch { }
                }

                foreach (var file in Directory.GetFiles(stagingImages, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(stagingImages, file);
                    var to = Path.Combine(lib.ImagesDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(file, to, overwrite: true);
                    result.RestoredImage++;
                }
            }

            // ---- 试卷原件：和笔记文件一样整体替换。备份包里没有的就得清掉，
            //      否则 exampdfs 会越还越多，全是索引里不存在的孤儿
            var stagingExamPdf = Path.Combine(staging, "exampdfs");
            if (Directory.Exists(stagingExamPdf))
            {
                foreach (var old in Directory.GetFiles(lib.ExamPdfDir, "*.pdf"))
                {
                    try { File.Delete(old); } catch { }
                }

                foreach (var file in Directory.GetFiles(stagingExamPdf, "*.pdf"))
                {
                    File.Copy(file, Path.Combine(lib.ExamPdfDir, Path.GetFileName(file)), overwrite: true);
                    result.RestoredExamPdf++;
                }
            }

            // ---- PDF 原件
            var stagingPdf = Path.Combine(staging, "pdfs");
            if (includePdf && Directory.Exists(stagingPdf))
            {
                foreach (var file in Directory.GetFiles(stagingPdf, "*.pdf"))
                {
                    File.Copy(file, Path.Combine(lib.PdfDir, Path.GetFileName(file)), overwrite: true);
                    result.RestoredPdf++;
                }
            }

            // ---- 名单与课件索引：老备份里没有这两项时保留本地现状。
            // 先写数据文件，索引/清单最后切换；中途失败由下方 catch 从安全副本回滚。
            var stagingRoster = Path.Combine(staging, "roster.json");
            if (File.Exists(stagingRoster))
                ReplaceFile(stagingRoster, Path.Combine(root, "roster.json"));

            var stagingCourseware = Path.Combine(staging, "courseware", "index.json");
            if (File.Exists(stagingCourseware))
                ReplaceFile(stagingCourseware, Path.Combine(root, "courseware", "index.json"));

            // 索引最后写：哪怕中途断电，也别让 index.json 先指向还没换好的文件。
            ReplaceFile(Path.Combine(staging, "index.json"), Path.Combine(root, "index.json"));

            var stagingFolders = Path.Combine(staging, "folders.json");
            if (File.Exists(stagingFolders))
                ReplaceFile(stagingFolders, Path.Combine(root, "folders.json"));

            var stagingFolderColors = Path.Combine(staging, "folder-colors.json");
            if (File.Exists(stagingFolderColors))
                ReplaceFile(stagingFolderColors, Path.Combine(root, "folder-colors.json"));

            // 1.2.5：排序哨兵和 folders.json 一起还原，保住用户调好的顺序
            var stagingOrderStamp = Path.Combine(staging, ".folder-order-v1250");
            if (File.Exists(stagingOrderStamp))
                ReplaceFile(stagingOrderStamp, Path.Combine(root, ".folder-order-v1250"));

            var stagingExams = Path.Combine(staging, "exams.json");
            if (File.Exists(stagingExams))
                ReplaceFile(stagingExams, Path.Combine(root, "exams.json"));

            // 个人字形记忆跟笔记走（settings.json 是本机偏好，故意不还原）
            var stagingGlyphs = Path.Combine(staging, "personal-glyphs.json");
            if (File.Exists(stagingGlyphs))
            {
                ReplaceFile(stagingGlyphs, Path.Combine(root, "personal-glyphs.json"));
                PersonalGlyphs.Load(force: true);
            }

            // ---- 统计缺哪些 PDF：换电脑 + 只备份笔记数据时必然出现
            foreach (var note in manifest.Notes)
            {
                if (string.IsNullOrEmpty(note.PdfFile)) continue;

                var fileName = Path.GetFileName(note.PdfFile.Replace('/', '\\'));
                if (!File.Exists(Path.Combine(lib.PdfDir, fileName)))
                    result.MissingPdf.Add(note.Title);
            }

            progress?.Report((3, 3, "还原完成"));
            return result;
        }
        catch
        {
            // 还原已经动了磁盘：能回滚就自动回到安全副本，别把用户留在半套数据上。
            if (safetyReady && safety is not null)
            {
                try { CopyDir(safety, root, includePdf); }
                catch { /* 回滚失败至少保留 safety 目录供手工恢复 */ }
            }

            throw;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    // ==================== 试卷按分类导出 ====================

    /// <summary>
    /// 按 <c>学期/考试/科目.pdf</c> 把试卷原件平铺拷到目标目录。
    ///
    /// <para>
    /// 为什么除了整库 zip 还要有这一条：zip 包在手机的网盘 APP 里打不开，
    /// 而老师最常做的事是「在地铁上把下周要讲的卷子翻出来」。
    /// 铺成目录之后，百度网盘 APP 能一层层点进去直接预览。
    /// </para>
    /// </summary>
    public static int ExportExamFolder(string targetDir, IProgress<(int Done, int Total)>? progress = null)
    {
        var lib = NoteLibrary.Current;
        var papers = ExamStore.Papers.ToList();
        if (papers.Count == 0) return 0;

        Directory.CreateDirectory(targetDir);

        var done = 0;

        foreach (var paper in papers)
        {
            var entry = lib.Notes.FirstOrDefault(n => n.Id == paper.NoteId);
            if (entry is null) continue;

            var source = lib.PdfPathOf(entry);
            if (!File.Exists(source)) continue;

            var term = ExamStore.Terms.FirstOrDefault(t => t.Id == paper.TermId);
            var round = ExamStore.Rounds.FirstOrDefault(r => r.Id == paper.RoundId);

            var folder = Path.Combine(targetDir,
                SafeName(term?.Name ?? "未归类学期"),
                SafeName(round?.Name ?? "未归类考试"));

            Directory.CreateDirectory(folder);

            // 文件名带上年级和校区：同一场考试里「七上物理 / 八上物理 / 九上物理」、
            // 两个校区的同名卷子都会撞成「物理(2)」，翻进文件夹也分不清谁是谁
            var tag = string.Join("·", new[] { paper.GradeText, paper.Campus }
                                          .Where(s => !string.IsNullOrEmpty(s)));

            var name = SafeName(paper.Subject) + (tag.Length > 0 ? $"（{SafeName(tag)}）" : "");
            var target = Path.Combine(folder, name + ".pdf");

            // 同一场考试里可能有两份同科目的（AB 卷、重考卷），不能互相覆盖
            var n = 2;
            while (File.Exists(target))
                target = Path.Combine(folder, $"{name}({n++}).pdf");

            File.Copy(source, target, overwrite: false);

            done++;
            progress?.Report((done, papers.Count));
        }

        return done;
    }

    /// <summary>目录名和文件名不能带 Windows 的非法字符（学期名里偶尔会有 / 和 :）。</summary>
    private static string SafeName(string name)
    {
        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        name = name.Replace('/', '_').Replace('\\', '_').Trim().TrimEnd('.');
        return name.Length == 0 ? "未命名" : name;
    }

    // ==================== 小工具 ====================

    private static void ReplaceFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var temp = target + ".restore";
        File.Copy(source, temp, overwrite: true);
        File.Move(temp, target, overwrite: true);
    }

    /// <summary>整目录复制。<paramref name="withPdf"/> 为 false 时跳过 pdfs（几百兆，且还原不动它）。</summary>
    private static void CopyDir(string source, string target, bool withPdf = true)
    {
        Directory.CreateDirectory(target);

        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            if (!withPdf && rel.StartsWith("pdfs", StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.Combine(target, rel));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            if (!withPdf && rel.StartsWith("pdfs", StringComparison.OrdinalIgnoreCase)) continue;

            var to = Path.Combine(target, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: true);
        }
    }

    private static bool IsSameOrInside(string dir, string parent)
    {
        var a = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        var b = Path.GetFullPath(parent).TrimEnd('\\') + "\\";
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>两个目录是不是同一个（忽略大小写和末尾反斜杠）。</summary>
    public static bool SameDir(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;

        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\'),
                Path.GetFullPath(b).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary><paramref name="dir"/> 是不是落在某个百度网盘同步空间里。</summary>
    public static bool IsInNetdiskSync(string dir) =>
        DetectNetdiskSyncDir() is { } sync && IsSameOrInside(dir, sync);

    // ==================== 清单 ====================

    private sealed class Manifest
    {
        public int Format { get; set; } = BackupService.Format;
        public DateTime CreatedAt { get; set; }
        public string AppVersion { get; set; } = "";
        public int NoteCount { get; set; }
        public int PdfCount { get; set; }
        public bool IncludePdf { get; set; }
        public List<ManifestNote> Notes { get; set; } = [];
    }

    private sealed class ManifestNote
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public int Kind { get; set; }
        public string Folder { get; set; } = "";
        public int Pages { get; set; }
        public string? PdfFile { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
