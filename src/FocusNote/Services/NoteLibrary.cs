using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace FocusNote.Services;

public enum NoteKind
{
    /// <summary>空白/A4 笔记，只有墨迹，没有底图。</summary>
    Note = 0,

    /// <summary>PDF 批注。PDF 本体在导入时复制进库，源文件删掉也不影响。</summary>
    Pdf = 1
}

/// <summary>
/// 纸张样式字符串的命名常量。这些字符串会落盘到 index.json / fnote，
/// 所以保持字符串形态（改成 enum 会破坏老数据反序列化）；但代码里一律引用这些常量，
/// 拼错会在编译期就暴露，而不是运行时静默当成网格。
/// </summary>
public static class PaperKind
{
    public const string Blank = "blank";
    public const string Lined = "lined";
    public const string Grid = "grid";

    /// <summary>三种合法纸型。任何不认识的字符串都当网格处理（老数据兜底）。</summary>
    public static bool IsValid(string? kind) => kind is Blank or Lined or Grid;

    public static string Clean(string? kind) => IsValid(kind) ? kind! : Grid;
}

/// <summary>
/// 纸张**底色**：米黄 / 纯白，默认米黄。
///
/// 0.9.73 曾按用户要求下线过米黄（只留纯白）。这次照着文石 StarNote 的纸面又加回来，
/// 并把**默认色改成米黄**：米黄 <c>#FCF7E4</c> 是从用户真机截图上逐像素量的（纸底纯色块），
/// 比当年那版 <c>#FBF4E2</c> 更暖一点；格线也跟着从冷灰蓝换成暖灰，且不再画左侧那条淡红批改线
/// —— StarNote 的纸面上没有那道红线。
///
/// · 落盘仍是字符串（cream / white），老存档里的 "white" 照常能读；
/// · <see cref="Clean"/> 把空值 / 坏值折回米黄，所以新建笔记默认就是米黄；
/// · 老库里全是 white，<see cref="NoteLibrary.MigratePaperTint"/> 会一次性转成米黄，
///   否则用户升级后打开还是满屏白纸。
/// </summary>
public static class PaperTint
{
    /// <summary>米黄 #FCF7E4（默认）。</summary>
    public const string Cream = "cream";

    /// <summary>纯白 #FFFFFF。</summary>
    public const string White = "white";

    /// <summary>新建笔记默认用的底色。</summary>
    public const string Default = Cream;

    public static bool IsValid(string? tint) => tint is Cream or White;

    /// <summary>white 保持 white，其余（含空值 / 手改坏的存档）一律折回米黄。</summary>
    public static string Clean(string? tint) => tint == White ? White : Cream;

    public static bool IsWhite(string? tint) => tint != Cream;

    /// <summary>
    /// 导出用的纸底 RGB：**恒为纯白**。打印 / 投影按白纸出，米黄只在屏幕上显示，
    /// 否则导出的讲义整页发黄、打印还费墨。
    /// </summary>
    public static (byte R, byte G, byte B) Rgb(string? tint) => ((byte)0xFF, (byte)0xFF, (byte)0xFF);

    /// <summary>屏幕上的纸底：米黄 #FCF7E4 / 纯白 #FFFFFF（深色主题另算）。</summary>
    public static (byte R, byte G, byte B) LightScreenRgb(string? tint) =>
        tint == White
            ? ((byte)0xFF, (byte)0xFF, (byte)0xFF)
            : ((byte)0xFC, (byte)0xF7, (byte)0xE4);

    /// <summary>
    /// 深色主题下屏幕上的纸底和格线色。深色只影响屏幕显示：
    /// <see cref="Rgb"/> 永远是白纸，PDF 导出不受影响。
    /// 纸底调成 StarNote 的 #242426（比原来的 #202125 略亮、更中性）。
    /// </summary>
    public static (byte R, byte G, byte B) DarkScreenRgb() => ((byte)0x24, (byte)0x24, (byte)0x26);
    public static (byte R, byte G, byte B) DarkLineRgb() => ((byte)0x3E, (byte)0x3E, (byte)0x42);

    /// <summary>按某个主题取屏幕上的纸底色。深色主题返回深灰，浅色按笔记本底色取米黄 / 纯白。</summary>
    public static (byte R, byte G, byte B) ScreenRgb(string? tint, bool dark) =>
        dark ? DarkScreenRgb() : LightScreenRgb(tint);

    // ---- 线型与线色（照 StarNote 的纸面）--------------------------------
    // 0.9.129：线色从 #C9C3B2 加深到 #928E82 —— 用户拿 StarNote 的截图并排比过，
    // 人家的线在米黄纸上又细又实（截图里线心只有 1~2 物理像素、颜色接近 #8C8981），
    // 我们原来是 2 物理像素的浅灰，看着"又粗又糊"。
    // 现在：线宽 0.5 DIP（2 倍屏上正好 1 物理像素，锐利不发虚）+ 深一档的颜色。
    // 白纸用中性灰 #BDBDB9。两者都不再带蓝调，也不再画左侧那条淡红批改线。
    // 屏幕底图、PDF 导出、新建笔记预览小样三处都从这里取，改一处即可。

    /// <summary>线的粗细（DIP）。0.5 DIP 在 2 倍屏上就是 1 个物理像素，是能画出来的最细实线。</summary>
    public const double LineWeightDip = 0.5;

    /// <summary>横线纸行距（DIP）。</summary>
    public const double RuledStep = 32;

    /// <summary>方格纸格距（DIP）。</summary>
    public const double GridStep = 28;

    /// <summary>横线色。</summary>
    public static (byte R, byte G, byte B) ScreenRuledRgb(bool dark, string? tint = null) =>
        dark ? DarkLineRgb() : LineOnPaper(tint);

    /// <summary>网格色。</summary>
    public static (byte R, byte G, byte B) ScreenGridRgb(bool dark, string? tint = null) =>
        dark ? DarkLineRgb() : LineOnPaper(tint);

    /// <summary>
    /// 纸面外圈那条线与内部格线同色。
    /// 0.9.128 曾把外框画得比内部深一档（#B5AF9D），结果和最后一条格线挤在一起、
    /// 右边看着像"双线"；StarNote 的纸面其实整张均匀，靠四周留白体现边界。
    /// </summary>
    public static (byte R, byte G, byte B) ScreenFrameRgb(bool dark, string? tint = null) =>
        ScreenGridRgb(dark, tint);

    /// <summary>
    /// 纸面四周的留白（DIP）：格线不顶到纸边，外面留一圈纸色。
    /// 照 StarNote 的纸样，A4 宽 595 DIP 时这一圈约 20 DIP（不到纸宽 4%）。
    /// </summary>
    public const double PageInset = 20;

    /// <summary>浅色主题下、按纸色取线色：米黄 → 暖灰 #928E82，白纸 → 中性灰 #BDBDB9。</summary>
    private static (byte R, byte G, byte B) LineOnPaper(string? tint) =>
        tint == White
            ? ((byte)0xBD, (byte)0xBD, (byte)0xB9)
            : ((byte)0x92, (byte)0x8E, (byte)0x82);
}

/// <summary>
/// 一本笔记（一个文档）。这个对象本身就存在 index.json 里，
/// 所以只能放可序列化的数据；封面画笔是派生出来的，标 JsonIgnore。
/// </summary>
public sealed class NoteEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "未命名笔记";
    public NoteKind Kind { get; set; } = NoteKind.Note;

    /// <summary>PDF 在库内的相对路径，如 <c>pdfs/ab12cd34.pdf</c>。笔记为 null。</summary>
    public string? PdfFile { get; set; }

    /// <summary>
    /// PDF 首页缩略图（相对库根，如 <c>thumbs/ab12cd34.png</c>）。
    /// 为空或文件不在了就说明还没生成 / 被清理掉了，卡片会回落到图案封面。
    /// 它是派生数据，随时能由 PDF 重新渲染出来，所以不参与备份。
    /// </summary>
    public string? ThumbFile { get; set; }

    /// <summary>
    /// 用户手选的封面 Id：<b>-1 = 没选过，按 Id 自动分配纯色块</b>；
    /// 0..6 = 7 个鲜艳纯色块；100..123 = 老四组照片；200..223 = 新增照片（A~D 补图 + E/F 两组）。见 CoverPhotos。
    /// 老数据没有这个字段，反序列化后保留初值 -1，所以升级后封面不会突然全变。
    /// 100 起的三位数是后来加的，特意和老值拉开空档，避免旧存档里的意外值被误认成照片。
    /// </summary>
    public int CoverId { get; set; } = -1;

    /// <summary>
    /// 这条记录是一份试卷（原件在 <c>exampdfs/</c>），分类信息在
    /// <see cref="ExamStore"/> 里，首页的笔记列表要把它们滤掉。
    /// 老数据没有这个字段，默认 false，不受影响。
    /// </summary>
    public bool IsExam { get; set; }

    /// <summary>所属文件夹。空串 = 未分类。</summary>
    public string Folder { get; set; } = "";

    public List<string> Tags { get; set; } = [];

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    /// <summary>页数。笔记先固定 1 页，PDF 由文件决定。</summary>
    public int PageCount { get; set; } = 1;

    /// <summary>
    /// 上次退出时停在第几页（0 起）。重新打开时直接回到这一页，
    /// 不用从第一页重新翻。PDF 动辄上百页，这个很关键。
    /// </summary>
    public int LastPage { get; set; }

    /// <summary>纸张样式（只对空白笔记有效）：blank 空白 / lined 横线 / grid 网格。</summary>
    public string Paper { get; set; } = PaperKind.Grid;

    /// <summary>
    /// 每页各自的纸张样式，下标就是页号。老数据没有这一项（null）就整本沿用 <see cref="Paper"/>；
    /// 条目比页数少的部分也按 <see cref="Paper"/> 补。
    /// 页序可以变（插页 / 删页），所以这份表只做落盘，界面上的真值在 PageView.Paper。
    /// </summary>
    public List<string>? PagePapers { get; set; }

    /// <summary>
    /// 纸张底色（0.9.50）：cream 米黄（默认）/ white 纯白。**整本一个颜色**，
    /// 不像纸型那样逐页存——用户说的是「这本笔记的底色」，逐页反而不方便。
    /// 只对空白笔记有效（PDF 笔记的底是 PDF 自己渲染的图）。
    /// 老数据没有这一项，反序列化后保留下面的初值，观感和以前完全一致。
    /// </summary>
    public string Tint { get; set; } = PaperTint.Default;

    public bool Trashed { get; set; }

    // ---- 以下都是给界面用的派生属性，不落盘 ----

    [JsonIgnore]
    public bool IsPdf => Kind == NoteKind.Pdf;

    /// <summary>封面渐变。按 Id 哈希取一组固定配色，同一本笔记每次进来颜色都一样。</summary>
    [JsonIgnore]
    public Brush CoverBrush => CoverPalette.For(Id);

    /// <summary>实际要画的封面下标：手选优先，没选过就按 Id 稳定分配。</summary>
    [JsonIgnore]
    public int CoverIndex => CoverId >= 0 ? CoverId : CoverArt.IndexFor(Id);

    /// <summary>PDF 首页缩略图在磁盘上的绝对路径（没生成过则为 null）。</summary>
    [JsonIgnore]
    public string? ThumbPath =>
        string.IsNullOrEmpty(ThumbFile)
            ? null
            : Path.Combine(NoteLibrary.Current.RootDir, ThumbFile.Replace('/', '\\'));

    [JsonIgnore]
    public Visibility PdfBadgeVisibility => IsPdf ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>卡片左上角角标文字：PDF 文件写 PDF，手写笔记写「笔记」。</summary>
    [JsonIgnore]
    public string KindText => IsPdf ? "PDF" : "笔记";

    /// <summary>卡片右下角的日期，参考截图是 yyyy/MM/dd。</summary>
    [JsonIgnore]
    public string UpdatedText => UpdatedAt.ToString("yyyy/MM/dd");
}

/// <summary>
/// 封面配色。参考图里的卡片是风光渐变图，我们没有图片素材，
/// 就用一组低饱和的暖/冷渐变，按 Id 稳定分配——同一本笔记永远是同一个封面色。
/// 注意 Brush 是 DependencyObject，必须在使用它的线程（UI 线程）上创建，这里做了缓存。
/// </summary>
internal static class CoverPalette
{
    private static readonly (string From, string To)[] Pairs =
    [
        ("#7C6CF5", "#B9A6FF"),   // 紫
        ("#FF8A5B", "#FFC46B"),   // 日落橙
        ("#3FBFA0", "#8BE0C4"),   // 青绿
        ("#4A7CF7", "#8FB4FF"),   // 蓝
        ("#F2679B", "#FFA9C4"),   // 玫红
        ("#E8A33D", "#F6D08A"),   // 琥珀
        ("#5C6BC0", "#9FA8DA"),   // 靛
        ("#26A69A", "#80CBC4")    // 松石
    ];

    private static readonly Dictionary<string, Brush> Cache = new();

    public static Brush For(string id)
    {
        if (Cache.TryGetValue(id, out var cached)) return cached;

        var hash = 0;
        foreach (var ch in id) hash = (hash * 31 + ch) & 0x7FFFFFFF;

        var (from, to) = Pairs[hash % Pairs.Length];

        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.1, 0),
            EndPoint = new Point(0.9, 1)
        };
        brush.GradientStops.Add(new GradientStop { Offset = 0, Color = Parse(from) });
        brush.GradientStops.Add(new GradientStop { Offset = 1, Color = Parse(to) });

        Cache[id] = brush;
        return brush;
    }

    private static Color Parse(string hex)
    {
        hex = hex.TrimStart('#');
        return Color.FromArgb(255,
            Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex.Substring(2, 2), 16),
            Convert.ToByte(hex.Substring(4, 2), 16));
    }
}

/// <summary>
/// 笔记库：一个 index.json 索引 + 两个目录。
///
/// <code>
/// %LOCALAPPDATA%\FocusNote\library\
///   index.json          所有笔记的元数据
///   notes\&lt;id&gt;.fnote    每页墨迹（ISF）
///   pdfs\&lt;id&gt;.pdf       导入时复制进来的 PDF 副本
/// </code>
///
/// 为什么要复制 PDF：用户要求「导入后源文件删掉也能继续批注」。
/// PdfDocument 本来就是一次性读进内存的，复制一份进库之后，
/// 原文件在不在、被不被占用，都跟我们无关了。
/// </summary>
public sealed class NoteLibrary
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static NoteLibrary Current { get; } = new();

    public string RootDir { get; }
    public string NotesDir { get; }
    public string PdfDir { get; }

    /// <summary>插入笔记的图片原文件，按笔记 Id 分目录存放（见 ImageLibrary）。</summary>
    public string ImagesDir { get; }

    /// <summary>PDF 首页缩略图（首页卡片封面）。派生数据，删了能重新渲染，不进备份。</summary>
    public string ThumbsDir { get; }

    /// <summary>
    /// 试卷原件。**故意和 <see cref="PdfDir"/> 分开**：整库备份默认不带 PDF
    /// （教材动辄几百兆），但试卷原件是核心资产必须带，目录分开才能各管各的。
    /// </summary>
    public string ExamPdfDir { get; }

    private string IndexPath => Path.Combine(RootDir, "index.json");
    private string FoldersPath => Path.Combine(RootDir, "folders.json");

    /// <summary>全部笔记，含回收站。界面层自己过滤。</summary>
    public ObservableCollection<NoteEntry> Notes { get; } = [];

    /// <summary>
    /// 文件夹清单，存的是完整路径（如 <c>教学/物理</c>）。
    /// 单独放一个文件而不是塞进 index.json：index.json 一直是「NoteEntry 数组」，
    /// 改结构会让老数据读不出来，而文件夹列表本来就可以为空。
    /// </summary>
    public ObservableCollection<string> Folders { get; } = [];

    private NoteLibrary()
    {
        // 库根目录允许被环境变量顶掉，专供自检/截图用：
        // 那几个工具会往库里造几十份假试卷，靠 finally 清理一旦被强杀就漏在真库里
        // （踩过一次：截图跑完，用户看到自己的「试卷库」多出十几份九年级化学）。
        // 让它们跑在临时库上，user 库一个字节都不碰，比任何清理代码都可靠。
        var overrideRoot = Environment.GetEnvironmentVariable("FOCUSNOTE_LIBRARY");

        RootDir = string.IsNullOrWhiteSpace(overrideRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                           "FocusNote", "library")
            : overrideRoot;

        NotesDir = Path.Combine(RootDir, "notes");
        PdfDir = Path.Combine(RootDir, "pdfs");
        ImagesDir = Path.Combine(RootDir, "images");
        ExamPdfDir = Path.Combine(RootDir, "exampdfs");
        ThumbsDir = Path.Combine(RootDir, "thumbs");

        Directory.CreateDirectory(NotesDir);
        Directory.CreateDirectory(PdfDir);
        Directory.CreateDirectory(ImagesDir);
        Directory.CreateDirectory(ExamPdfDir);
        Directory.CreateDirectory(ThumbsDir);
    }

    public string PdfPathOf(NoteEntry entry) =>
        entry.PdfFile is null ? "" : Path.Combine(RootDir, entry.PdfFile.Replace('/', '\\'));

    // ==================== 读写索引 ====================

    /// <param name="seedIfEmpty">
    /// 库是空的时候要不要塞几本示例笔记。只有首次启动该塞；
    /// **还原备份时必须传 false**——用户备份的是空库，还原后凭空冒出示例笔记就说不清了。
    /// </param>
    public void Load(bool seedIfEmpty = true)
    {
        Notes.Clear();
        Folders.Clear();

        if (File.Exists(IndexPath))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<NoteEntry>>(
                    File.ReadAllText(IndexPath), Json);
                if (list is not null)
                    foreach (var entry in list) Notes.Add(entry);
            }
            catch
            {
                // 索引坏了不该让软件打不开，当作空库继续（文件还在磁盘上，可手工恢复）
            }
        }

        LoadFolders();

        // 纸底默认改成米黄（0.9.128）：老库全是 white，一次性转过来，否则升级后还是满屏白纸。
        MigratePaperTint();

        if (Notes.Count == 0 && seedIfEmpty) Seed();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Notes.ToList(), Json);
            var temp = IndexPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, IndexPath, overwrite: true);
        }
        catch
        {
            // 落盘失败不影响本次使用
        }
    }

    /// <summary>首次运行给一本空笔记，免得首页一片空白让人不知道从哪开始。</summary>
    private void Seed()
    {
        Notes.Add(new NoteEntry
        {
            Id = NewId(),
            Title = "我的第一本笔记",
            Kind = NoteKind.Note,
            PageCount = 1,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        });
        Save();
    }

    // ==================== 增删改 ====================

    /// <param name="coverId">
    /// 用户在「新建笔记」里手选的封面下标；-1 表示不指定（按 Id 自动分配）。
    /// </param>
    /// <param name="forcedId">
    /// 预生成的 Id。新建对话框要在创建**之前**就把默认封面画出来（默认封面由 Id 决定），
    /// 所以得先拿到 Id 再创建，否则用户盯着 A 封面点创建，回来变成 B 封面。
    /// </param>
    /// <param name="tint">
    /// 纸张底色（cream 米黄 / white 纯白），默认米黄。所有新建入口都不再显式传值，
    /// 统一吃 <see cref="PaperTint.Default"/>，改默认色只改那一处。
    /// </param>
    public NoteEntry CreateNote(string folder = "", string? title = null, string paper = PaperKind.Grid,
                                int coverId = -1, string? forcedId = null,
                                string tint = PaperTint.Default)
    {
        folder = NormalizeFolder(folder);
        if (folder.Length > 0) EnsureFolderPath(folder);

        var entry = new NoteEntry
        {
            Id = string.IsNullOrWhiteSpace(forcedId) ? NewId() : forcedId,
            Title = string.IsNullOrWhiteSpace(title) ? NextUntitled("未命名笔记") : title,
            Kind = NoteKind.Note,
            Paper = paper,
            Tint = PaperTint.Clean(tint),
            Folder = folder,
            CoverId = coverId,
            PageCount = 1,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        };

        Notes.Insert(0, entry);
        Save();
        SaveFolders();
        return entry;
    }

    /// <summary>
    /// 把 PDF 第一页渲染成卡片封面小图（thumbnails 是派生数据，失败就当没有）。
    ///
    /// 为什么要落到文件而不是每次现渲染：首页一屏十几张 PDF 卡片，每张都开一次
    /// PDFium 解一遍文档，滚动和切换标签会明显发顿；渲染一次存成 png，
    /// 之后只是解码一张几十 KB 的图。
    ///
    /// <paramref name="pixelWidth"/> 用 420：卡片封面显示宽 168 DIP，200% 缩放下
    /// 需要 336 物理像素，留一点余量到 420，字迹还能看出个大概，文件又不至于太大。
    /// </summary>
    public async Task<string?> EnsurePdfThumbAsync(NoteEntry entry, int pixelWidth = 420)
    {
        if (entry.Kind != NoteKind.Pdf || entry.PdfFile is null) return null;

        var target = Path.Combine(ThumbsDir, entry.Id + ".png");

        // 已经生成过、文件也还在 → 直接认
        if (File.Exists(target))
        {
            if (entry.ThumbFile != $"thumbs/{entry.Id}.png")
            {
                entry.ThumbFile = $"thumbs/{entry.Id}.png";
                Save();
            }
            return target;
        }

        var source = PdfPathOf(entry);
        if (!File.Exists(source)) return null;

        try
        {
            await Task.Run(() =>
            {
                // 一次只渲一张：PDFium 在同一进程里并发打开同一个文件没有官方保证，
                // 串行最省心——反正都是后台补图，慢一点用户看不见。
                lock (ThumbGate)
                {
                    using var doc = PdfDocument.Open(source);
                    if (doc.PageCount == 0) return;
                    doc.RenderPageToPng(0, Math.Max(120, pixelWidth), null, target);
                }
            });

            if (!File.Exists(target)) return null;

            entry.ThumbFile = $"thumbs/{entry.Id}.png";
            Save();
            return target;
        }
        catch
        {
            // 加密 PDF、损坏文件、PDFium 崩了……都不该影响首页能不能用，
            // 卡片退回图案封面即可。删掉半截图，免得下次当成"已生成"。
            TryDelete(target);
            return null;
        }
    }

    /// <summary>缩略图渲染串行锁（跨实例共享）。</summary>
    private static readonly object ThumbGate = new();

    /// <summary>
    /// 把外部 PDF 复制进库并建条目。返回的是库内副本，和源文件再无关系。
    /// 文件复制放到后台线程（几十上百兆的扫描件能卡好几百毫秒），
    /// 索引的增改仍回到调用线程做，避免跨线程改集合。
    /// </summary>
    public async Task<NoteEntry> ImportPdfAsync(string sourcePath, string folder = "")
    {
        var id = NewId();
        var relative = $"pdfs/{id}.pdf";
        var target = Path.Combine(RootDir, "pdfs", id + ".pdf");

        await Task.Run(() => File.Copy(sourcePath, target, overwrite: true));

        folder = NormalizeFolder(folder);
        if (folder.Length > 0) EnsureFolderPath(folder);

        var entry = new NoteEntry
        {
            Id = id,
            Title = NextUntitled(Path.GetFileNameWithoutExtension(sourcePath)),
            Kind = NoteKind.Pdf,
            PdfFile = relative,
            Folder = folder,
            PageCount = 0,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        };

        Notes.Insert(0, entry);
        Save();
        SaveFolders();
        return entry;
    }

    /// <summary>
    /// 登记一份试卷。PDF 本体已经落在 <c>exampdfs/</c> 里了
    /// （导入时直接拷进去，或者由照片合成），这里只补索引。
    ///
    /// <para>
    /// 它是一条正常的 <see cref="NoteKind.Pdf"/> 笔记，只是 <see cref="NoteEntry.IsExam"/>
    /// 为真——这样编辑器、缩略图、批注、导出、备份全都不用改就能用。
    /// </para>
    /// </summary>
    public NoteEntry CreateExamNote(string id, string pdfRelative, string title, int pageCount)
    {
        var entry = new NoteEntry
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(title) ? "未命名试卷" : title.Trim(),
            Kind = NoteKind.Pdf,
            IsExam = true,
            PdfFile = pdfRelative,
            Folder = "",
            PageCount = Math.Max(1, pageCount),
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        };

        Notes.Insert(0, entry);
        Save();
        return entry;
    }

    /// <summary>
    /// 预分配一个笔记 Id。导入试卷时 PDF 文件名就叫 <c>&lt;id&gt;.pdf</c>，
    /// 必须先拿到 Id 才能落盘，所以这个得从外面能调到。
    /// </summary>
    public static string NextId() => NewId();

    public void Rename(NoteEntry entry, string title)
    {
        entry.Title = string.IsNullOrWhiteSpace(title) ? "未命名笔记" : title.Trim();
        entry.UpdatedAt = DateTime.Now;
        Save();
    }

    public void Touch(NoteEntry entry)
    {
        entry.UpdatedAt = DateTime.Now;
    }

    public void MoveToTrash(NoteEntry entry)
    {
        entry.Trashed = true;
        Save();
    }

    public void Restore(NoteEntry entry)
    {
        entry.Trashed = false;
        Save();
    }

    /// <summary>彻底删除：索引、墨迹、PDF 副本、插入的图片一起清掉。</summary>
    public void DeleteForever(NoteEntry entry)
    {
        Notes.Remove(entry);

        TryDelete(Path.Combine(NotesDir, entry.Id + ".fnote"));
        TryDelete(Path.Combine(ThumbsDir, entry.Id + ".png"));
        if (entry.PdfFile is not null) TryDelete(PdfPathOf(entry));
        ImageLibrary.DeleteNote(entry.Id);

        Save();
    }

    /// <summary>
    /// 一键清空回收站（0.9.16）：把回收站里的笔记逐个彻底删除，返回删掉的本数。
    /// </summary>
    public int EmptyTrash() =>
        DeleteForeverMany(Notes.Where(n => n.Trashed).ToList());

    /// <summary>
    /// 批量彻底删除（0.9.16）：和逐个 <see cref="DeleteForever"/> 效果一样，
    /// 但只落一次盘 —— 清空回收站几十本时不用写几十次索引。
    /// </summary>
    public int DeleteForeverMany(IReadOnlyList<NoteEntry> entries)
    {
        // 先取快照再删：Notes 在循环里会被改，直接遍历原集合会抛「集合已修改」
        foreach (var entry in entries.ToList())
        {
            Notes.Remove(entry);

            TryDelete(Path.Combine(NotesDir, entry.Id + ".fnote"));
            TryDelete(Path.Combine(ThumbsDir, entry.Id + ".png"));
            if (entry.PdfFile is not null) TryDelete(PdfPathOf(entry));
            ImageLibrary.DeleteNote(entry.Id);
        }

        if (entries.Count > 0) Save();
        return entries.Count;
    }

    /// <summary>批量移到回收站（0.9.16）：一次落盘。</summary>
    public void MoveManyToTrash(IReadOnlyList<NoteEntry> entries)
    {
        foreach (var entry in entries) entry.Trashed = true;
        if (entries.Count > 0) Save();
    }

    /// <summary>
    /// 一次性把老库里的白纸笔记转成米黄（0.9.128 默认色改回米黄）。
    ///
    /// 为什么不是改 <see cref="PaperTint.Clean"/> 折回米黄就好：那样用户以后真选了白纸的笔记，
    /// 重启一次又变米黄，选择形同虚设。所以只在升级后跑一次，把落盘的 Tint 改掉，
    /// 之后用户怎么选就怎么存。
    ///
    /// 用哨兵文件而不是设置项，理由同缩略图那套：不给 settings.json 加字段、也不用处理缺省值。
    /// </summary>
    public void MigratePaperTint()
    {
        try
        {
            var stamp = Path.Combine(RootDir, ".paper-cream-v9130");
            if (File.Exists(stamp)) return;

            var changed = 0;
            foreach (var entry in Notes)
            {
                if (entry.IsPdf) continue;               // PDF 笔记的底是 PDF 自己渲染的，纸色不参与
                if (entry.Tint == PaperTint.Cream) continue;

                entry.Tint = PaperTint.Cream;
                changed++;
            }

            if (changed > 0) Save();
            File.WriteAllText(stamp, DateTime.Now.ToString("o"));
            InkProbe.Log($"PAPER migrate 白纸转米黄 {changed} 本");
        }
        catch (Exception ex)
        {
            InkProbe.Log("PAPER migrate failed " + ex.Message);
        }
    }

    /// <summary>
    /// 0.9.73 一次性升级：纸只留纯白（米黄下线）以后，首页卡片上那些老缩略图还是按米黄画的快照，
    /// 留着会让首页继续一片米黄、看起来像没生效。这里把旧缩略图整体作废（只是缓存，
    /// 内容在 fnote 里一个字节都不动），卡片下次出现时按新纸色重画。
    ///
    /// **PDF 笔记的缩略图一律不动**：它的底是 PDF 自己的页面图，跟纸色无关，
    /// 而且原件要是哪天丢了，这张缩略图就是唯一还能看见它长什么样的东西 —— 不能当成可丢的缓存。
    ///
    /// 用哨兵文件而不是设置项：不需要给 settings.json 加字段、也不需要处理老文件的缺省值，
    /// 跑过一次就再也不会删用户后来重画的缩略图。重画几十本要几秒，所以只能跑一次。
    /// </summary>
    public void InvalidateThumbsForWhitePaper()
    {
        try
        {
            // 0.9.128：纸底又变了（白 → 米黄 #FCF7E4），哨兵换名让作废再跑一遍，
            // 否则首页卡片还停在白纸快照上。
            var stamp = Path.Combine(ThumbsDir, ".paper-cream-v9130");
            if (File.Exists(stamp)) return;

            var removed = 0;
            foreach (var entry in Notes)
            {
                if (entry.IsPdf) continue;
                var thumb = Path.Combine(ThumbsDir, entry.Id + ".png");
                if (!File.Exists(thumb)) continue;

                TryDelete(thumb);
                removed++;
            }

            File.WriteAllText(stamp, DateTime.Now.ToString("o"));
            InkProbe.Log($"THUMB cleanup 米黄缩略图作废 {removed} 张（PDF 跳过）");
        }
        catch (Exception ex)
        {
            InkProbe.Log("THUMB cleanup failed " + ex.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 文件被占用时删不掉，接受——索引里已经没有它了
        }
    }

    /// <summary>
    /// 复制一本笔记：新建一条记录，连带 PDF 副本和墨迹文件一起拷贝。
    /// 复制出来的是一份完全独立的副本，改它不会影响原件。
    /// </summary>
    public NoteEntry Duplicate(NoteEntry source)
    {
        var id = NewId();

        var copy = new NoteEntry
        {
            Id = id,
            Title = NextUntitled(source.Title + " 副本"),
            Kind = source.Kind,
            IsExam = source.IsExam,
            Folder = source.Folder,
            Tags = [.. source.Tags],
            PageCount = source.PageCount,
            LastPage = source.LastPage,
            Paper = source.Paper,
            CoverId = source.CoverId,
            PagePapers = source.PagePapers is null ? null : [.. source.PagePapers],
            Tint = source.Tint,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        };

        // PDF 副本：换了文件名，条目里也要跟着改
        if (source.PdfFile is not null)
        {
            try
            {
                var from = PdfPathOf(source);
                var to = Path.Combine(RootDir, "pdfs", id + ".pdf");
                if (File.Exists(from))
                {
                    File.Copy(from, to, overwrite: true);
                    copy.PdfFile = $"pdfs/{id}.pdf";

                    // 封面沿用原件的首页缩略图：不复制的话副本会先露出一张图案封面，
                    // 等首页补图跑完才跳变，很跳眼
                    var thumbFrom = Path.Combine(ThumbsDir, source.Id + ".png");
                    var thumbTo = Path.Combine(ThumbsDir, id + ".png");
                    if (File.Exists(thumbFrom))
                    {
                        File.Copy(thumbFrom, thumbTo, overwrite: true);
                        copy.ThumbFile = $"thumbs/{id}.png";
                    }
                }
            }
            catch
            {
                // 复制 PDF 失败就退化成「没有底图的批注」，不该让整个复制失败
            }
        }

        try
        {
            var from = Path.Combine(NotesDir, source.Id + ".fnote");
            var to = Path.Combine(NotesDir, id + ".fnote");
            if (File.Exists(from)) File.Copy(from, to, overwrite: true);
        }
        catch
        {
            // 墨迹复制失败时保留空白副本，用户还能继续用
        }

        // 图片按笔记 Id 分目录，fnote 里只存文件名：整目录照搬，副本里的图就都能打开
        try
        {
            var fromDir = ImageLibrary.DirFor(source.Id);
            var toDir = ImageLibrary.DirFor(id);
            if (Directory.Exists(fromDir))
            {
                Directory.CreateDirectory(toDir);
                foreach (var file in Directory.GetFiles(fromDir))
                    File.Copy(file, Path.Combine(toDir, Path.GetFileName(file)), overwrite: true);
            }
        }
        catch
        {
            // 图片没复制过去只是副本缺图，不影响笔迹
        }

        Notes.Insert(0, copy);
        Save();
        return copy;
    }

    // ==================== 文件夹 ====================

    /// <summary>把用户输入或历史数据里的路径统一成 <c>a/b/c</c> 形式（无反斜杠、无首尾斜杠）。</summary>
    public static string NormalizeFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";

        var parts = path.Replace('\\', '/')
                        .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('/', parts);
    }

    public static string ParentOf(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? "" : path[..i];
    }

    public static string NameOf(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? path : path[(i + 1)..];
    }

    /// <summary>层级深度，0 是顶层。左栏按它算缩进。</summary>
    public static int DepthOf(string path)
    {
        var depth = 0;
        foreach (var ch in path) if (ch == '/') depth++;
        return depth;
    }

    public bool FolderExists(string path) => Folders.Contains(path);

    /// <summary>逐级补齐父目录。新建 <c>教学/物理</c> 时顺手把 <c>教学</c> 也登记上。</summary>
    private void EnsureFolderPath(string path)
    {
        if (path.Length == 0) return;

        var acc = "";
        foreach (var part in path.Split('/'))
        {
            acc = acc.Length == 0 ? part : acc + "/" + part;
            if (!Folders.Contains(acc)) Folders.Add(acc);
        }
    }

    /// <summary>在 <paramref name="parent"/> 下新建文件夹，返回完整路径。同名已存在时直接返回它。</summary>
    public string CreateFolder(string parent, string name)
    {
        parent = NormalizeFolder(parent);
        name = (name ?? "").Trim().Trim('/', '\\');
        if (name.Length == 0) return parent;

        var path = NormalizeFolder(parent.Length == 0 ? name : parent + "/" + name);
        if (Folders.Contains(path)) return path;

        EnsureFolderPath(path);
        SaveFolders();
        return path;
    }

    /// <summary>
    /// 重命名文件夹：自己和所有子孙文件夹一起改名，笔记的 Folder 也跟着改。
    /// 改到已存在的同名文件夹上时等于合并。
    /// </summary>
    public void RenameFolder(string path, string newName)
    {
        path = NormalizeFolder(path);
        newName = (newName ?? "").Trim().Trim('/', '\\');
        if (path.Length == 0 || newName.Length == 0) return;

        var parent = ParentOf(path);
        var target = NormalizeFolder(parent.Length == 0 ? newName : parent + "/" + newName);
        if (target == path) return;

        var prefix = path + "/";

        // 长的先改：短路径先改的话，后面按前缀匹配就会串味
        var descendants = Folders
            .Where(f => f.StartsWith(prefix, StringComparison.Ordinal))
            .OrderByDescending(f => f.Length)
            .ToList();

        foreach (var folder in descendants)
        {
            Folders.Remove(folder);
            var moved = target + folder[path.Length..];
            if (!Folders.Contains(moved)) Folders.Add(moved);
        }

        Folders.Remove(path);
        EnsureFolderPath(target);

        foreach (var note in Notes)
        {
            if (note.Folder == path) note.Folder = target;
            else if (note.Folder.StartsWith(prefix, StringComparison.Ordinal))
                note.Folder = target + note.Folder[path.Length..];
        }

        SaveFolders();
        Save();
    }

    /// <summary>
    /// 删除文件夹（含所有子文件夹）。里面的笔记不会被删掉，统一提到父级，
    /// 避免用户只是想删个空壳却把笔记一起丢了。
    /// </summary>
    public void DeleteFolder(string path)
    {
        path = NormalizeFolder(path);
        if (path.Length == 0) return;

        var parent = ParentOf(path);
        var prefix = path + "/";

        var doomed = Folders
            .Where(f => f == path || f.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();
        foreach (var folder in doomed) Folders.Remove(folder);

        foreach (var note in Notes)
        {
            if (note.Folder == path || note.Folder.StartsWith(prefix, StringComparison.Ordinal))
                note.Folder = parent;
        }

        SaveFolders();
        Save();
    }

    /// <summary>把一本笔记移到某个文件夹（空串 = 未分类）。</summary>
    public void MoveToFolder(NoteEntry entry, string folder)
    {
        folder = NormalizeFolder(folder);
        if (folder.Length > 0) EnsureFolderPath(folder);

        entry.Folder = folder;
        entry.UpdatedAt = DateTime.Now;
        SaveFolders();
        Save();
    }

    /// <summary>批量移到同一个文件夹（0.9.16）：一次落盘。</summary>
    public void MoveManyToFolder(IReadOnlyList<NoteEntry> entries, string folder)
    {
        if (entries.Count == 0) return;

        folder = NormalizeFolder(folder);
        if (folder.Length > 0) EnsureFolderPath(folder);

        var now = DateTime.Now;
        foreach (var entry in entries)
        {
            entry.Folder = folder;
            entry.UpdatedAt = now;
        }

        SaveFolders();
        Save();
    }

    private void LoadFolders()
    {
        Folders.Clear();

        if (File.Exists(FoldersPath))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<string>>(
                    File.ReadAllText(FoldersPath), Json);
                if (list is not null)
                    foreach (var raw in list)
                    {
                        var path = NormalizeFolder(raw);
                        if (path.Length > 0) EnsureFolderPath(path);
                    }
            }
            catch
            {
                // 文件夹表坏了就退回到「从笔记里推断」，不能让左栏空掉
            }
        }

        // 无论哪种情况，都以笔记里实际用到的文件夹为准补一遍：
        // 老版本没有 folders.json，靠这一步把历史文件夹捞回来。
        foreach (var note in Notes)
            if (!note.Trashed) EnsureFolderPath(note.Folder);
    }

    public void SaveFolders()
    {
        try
        {
            var json = JsonSerializer.Serialize(Folders.ToList(), Json);
            var temp = FoldersPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FoldersPath, overwrite: true);
        }
        catch
        {
            // 落盘失败不影响本次使用
        }
    }

    private string NextUntitled(string baseName)
    {
        var candidate = baseName;
        var n = 2;
        while (Notes.Any(x => x.Title == candidate)) candidate = $"{baseName} {n++}";
        return candidate;
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];
}

/// <summary>
/// 应用级设置（目前只有激光笔消失时间）。存在库目录的 settings.json 里，
/// 跟笔记数据放在一起，卸载重装也不丢。
/// </summary>
public static class AppSettings
{
    private static string FilePath => Path.Combine(NoteLibrary.Current.RootDir, "settings.json");

    /// <summary>激光笔迹多少秒后消失。0 = 不自动消失。</summary>
    public static int LaserSeconds { get; private set; } = 3;

    /// <summary>三档粗细（细 / 中 / 粗）各自的实际值，单位 DIP，1 ~ 24。</summary>
    public static double[] InkWidths { get; private set; } = [2, 4, 8];

    /// <summary>上次用的是第几档（0 细 / 1 中 / 2 粗）。</summary>
    public static int WidthStep { get; private set; } = 1;

    /// <summary>工具栏三个色位的颜色。0.9.24 起可以由调色盘自由改，改完要记住。</summary>
    public static string[] ColorDots { get; private set; } = ["#1E1B17", "#C0392B", "#2F5876"];

    /// <summary>每支笔自己的颜色，键是工具名。0.9.24 起跟着色位一起落盘。</summary>
    public static Dictionary<string, string> ToolColors { get; private set; } = new()
    {
        ["Pen"] = "#1E1B17",
        ["Calligraphy"] = "#1E1B17",
        ["Ballpoint"] = "#1E1B17",
        ["Highlighter"] = "#E8A33D",
        ["Laser"] = "#E8394B"
    };

    /// <summary>0.9.25 钢笔：压力灵敏度 0~100（0 = 粗细恒定，100 = 完全跟着力度走）。</summary>
    public static int PenPressure { get; private set; } = 50;

    /// <summary>0.9.25 钢笔：出墨速度 0~100（越低越容易在快写时出飞白细线）。</summary>
    public static int PenFlow { get; private set; } = 60;

    /// <summary>0.9.25 钢笔：收笔带渐细笔锋。</summary>
    public static bool PenTaper { get; private set; } = true;

    /// <summary>0.9.27 钢笔：笔锋大小 0~100（0 几乎看不出，100 最明显但不会变成细针）。</summary>
    public static int PenTaperStrength { get; private set; } = 65;

    /// <summary>
    /// 0.9.28 钢笔：自绘书写引擎（写字过程中笔锋就跟着笔尖走）。
    /// 默认开；关掉就退回 Windows 自带墨水控件的老手感，是真机出问题时的一键退路。
    /// </summary>
    public static bool LiveInkEnabled { get; private set; } = true;

    /// <summary>0.9.25 书法笔：压力灵敏度 0~100。</summary>
    public static int CalligraphyPressure { get; private set; } = 50;

    /// <summary>0.9.25 书法笔：出墨速度 0~100。</summary>
    public static int CalligraphyFlow { get; private set; } = 60;

    /// <summary>自动美化开关是否常开（用户上次关掉就记住关掉）。</summary>
    public static bool Beautify { get; private set; }

    /// <summary>美化用的字体族名。空表示用系统默认（楷体）。</summary>
    public static string BeautifyFont { get; private set; } = "";

    /// <summary>
    /// 单字也自动美化。0.9.68 起默认开：用户明确说「候选器首选是对的，错了也没关系」，
    /// 让识别器首选直接定案，不再等 InkAnalyzer 点头（它对孤立单字基本给乱码）。
    /// 关着的时候退回老的保守行为：必须两个识别器认成同一个字。
    /// </summary>
    public static bool BeautifySingle { get; private set; } = true;

    /// <summary>
    /// 0.9.87：个人字形记忆。老设置文件里没有这一项，默认开（新功能不该悄悄不生效）。
    /// </summary>
    public static bool PersonalGlyphsEnabled { get; private set; } = true;

    /// <summary>
    /// ochwpro 轨迹识别优先（0.9.109）：纯托管 ONNX 推理，无 COM 崩溃面。
    /// 默认开；关掉回到纯系统识别器（InkRecognizerContainer）老路径。
    /// </summary>
    public static bool OchwHwrEnabled { get; private set; } = true;

    /// <summary>用户有没有在新版本里显式改过单字开关。没改过就按新默认（开）走，
    /// 老设置文件里遗留的 false 不代表用户主动关过。</summary>
    private static bool BeautifySingleChosen { get; set; }

    /// <summary>
    /// 一笔成型：书法笔 / 圆珠笔写完停住不动，抬笔时变成标准形状。默认开。
    /// 老设置文件里没有这一项时也是开——这是「多给的能力」，不是要用户先去打开的功能。
    /// </summary>
    public static bool SnapShapes { get; private set; } = true;

    /// <summary>备份目录。空表示还没选过，用 <see cref="Services.BackupService.DefaultDir"/>。</summary>
    public static string BackupDir { get; private set; } = "";

    /// <summary>备份时要不要连 PDF 原件一起打包（默认不带：教材 PDF 动辄几百兆）。</summary>
    public static bool BackupWithPdf { get; private set; }

    /// <summary>自动备份开关（默认关：首次使用要用户自己开，不绑架）。</summary>
    public static bool AutoBackup { get; private set; }

    /// <summary>自动备份间隔（分钟），默认 15，范围 5~120。</summary>
    public static int AutoBackupMinutes { get; private set; } = 15;

    /// <summary>自动备份保留份数，默认 10，范围 3~50。只滚「自动备份」子目录，手动包不删。</summary>
    public static int AutoKeepCount { get; private set; } = 10;

    /// <summary>界面主题。"System" / "Light" / "Dark"，其余值一律按跟随系统处理。</summary>
    public static string Theme { get; private set; } = "System";

    /// <summary>首页左栏宽度（像素）。默认 258，范围 200~380。落盘后由设置文件恢复。</summary>
    public static double SidebarWidth { get; private set; } = 258;

    /// <summary>首启迁移向导是否已执行过（避免每次启动都问是否导入旧库）。</summary>
    public static bool LegacyImportDone { get; private set; }

    /// <summary>
    /// 首页用哪种视图："cover" 封面卡片 / "list" 紧凑列表。
    /// 0.7.0 新增，默认封面视图（老用户升级后看到的样子不变）。
    /// </summary>
    public static string HomeView { get; private set; } = "cover";

    /// <summary>
    /// 0.9.78：首页文件夹板块里被折叠的文件夹路径。
    /// 存「折叠」而不是「展开」——默认就是全展开，老设置文件里没这一项时行为完全不变，
    /// 也不需要给老用户做迁移。
    /// </summary>
    public static string[] CollapsedFolders { get; private set; } = [];

    /// <summary>
    /// 0.9.79：每支笔各自用第几档粗细（键是工具名，值是 0/1/2）。
    ///
    /// <para>
    /// 这里只记「档位」，不记每档的 DIP 值——2/4/8 那三个数是用户对细/中/粗的
    /// 统一定义（<see cref="InkWidths"/>），改一次所有笔一起生效，这才符合直觉；
    /// 而「钢笔记住用细、荧光笔记住用粗」属于每支笔自己的习惯，必须分开。
    /// </para>
    ///
    /// <para>
    /// 老设置文件里没有这一项时是空字典，切笔沿用 <see cref="WidthStep"/>，
    /// 行为和 0.9.78 完全一致，不需要迁移。
    /// </para>
    /// </summary>
    public static Dictionary<string, int> ToolWidthSteps { get; private set; } = [];

    /// <summary>免费试用条款的首启告知是否已看过（只看一次，避免每天开机都弹）。</summary>
    public static bool TrialNoticeShown { get; private set; }

    /// <summary>落盘的形状。字段名就是 json 里的键名，别随便改。</summary>
    private sealed class Data
    {
        public int LaserSeconds { get; set; } = 3;
        public double[] InkWidths { get; set; } = [2, 4, 8];
        public int WidthStep { get; set; } = 1;
        public string[] ColorDots { get; set; } = ["#1E1B17", "#C0392B", "#2F5876"];
        public Dictionary<string, string> ToolColors { get; set; } = [];
        public Dictionary<string, int> ToolWidthSteps { get; set; } = [];
        public int PenPressure { get; set; } = 50;
        public int PenFlow { get; set; } = 60;
        public bool PenTaper { get; set; } = true;
        public int PenTaperStrength { get; set; } = 65;
        public bool LiveInkEnabled { get; set; } = true;
        public int CalligraphyPressure { get; set; } = 50;
        public int CalligraphyFlow { get; set; } = 60;
        public bool Beautify { get; set; }
        public string BeautifyFont { get; set; } = "";
        public bool BeautifySingle { get; set; }
        public bool BeautifySingleChosen { get; set; }
        public bool PersonalGlyphsEnabled { get; set; } = true;
        public bool OchwHwrEnabled { get; set; } = true;
        public bool SnapShapes { get; set; } = true;
        public string BackupDir { get; set; } = "";
        public bool BackupWithPdf { get; set; }
        public bool AutoBackup { get; set; }
        public int AutoBackupMinutes { get; set; } = 15;
        public int AutoKeepCount { get; set; } = 10;
        public string Theme { get; set; } = "System";
        public double SidebarWidth { get; set; }
        public bool LegacyImportDone { get; set; }
        public string HomeView { get; set; } = "cover";
        public string[] CollapsedFolders { get; set; } = [];
        public bool TrialNoticeShown { get; set; }
    }

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;

            var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath));
            if (data is null) return;

            LaserSeconds = Math.Clamp(data.LaserSeconds, 0, 120);

            if (data.InkWidths is { Length: 3 })
            {
                InkWidths = [.. data.InkWidths.Select(w => Math.Clamp(w, 1, 24))];
            }

            WidthStep = Math.Clamp(data.WidthStep, 0, 2);

            // 老设置文件里没有这两项（0.9.23 及以前），保持默认配色即可
            if (data.ColorDots is { Length: 3 })
            {
                var clean = data.ColorDots.Select(NormalizeHex).ToArray();
                if (clean.All(h => h is not null))
                    ColorDots = clean.Select(h => h!).ToArray();
            }

            if (data.ToolColors is { Count: > 0 })
            {
                var map = new Dictionary<string, string>();
                foreach (var (name, hex) in data.ToolColors)
                    if (!string.IsNullOrWhiteSpace(name) && NormalizeHex(hex) is { } h)
                        map[name] = h;
                if (map.Count > 0) ToolColors = map;
            }

            if (data.ToolWidthSteps is { Count: > 0 })
            {
                // 键名先不校验（Services 层不认识 ToolKind），只挡越界档位，
                // 读进 MainWindow 时再按枚举名筛一遍。
                var steps = new Dictionary<string, int>();
                foreach (var (name, step) in data.ToolWidthSteps)
                    if (!string.IsNullOrWhiteSpace(name) && step is >= 0 and <= 2)
                        steps[name] = step;
                if (steps.Count > 0) ToolWidthSteps = steps;
            }

            PenPressure = Math.Clamp(data.PenPressure, 0, 100);
            PenFlow = Math.Clamp(data.PenFlow, 0, 100);
            PenTaper = data.PenTaper;
            PenTaperStrength = Math.Clamp(data.PenTaperStrength, 0, 100);
            LiveInkEnabled = data.LiveInkEnabled;
            CalligraphyPressure = Math.Clamp(data.CalligraphyPressure, 0, 100);
            CalligraphyFlow = Math.Clamp(data.CalligraphyFlow, 0, 100);

            Beautify = data.Beautify;
            BeautifyFont = data.BeautifyFont ?? "";
            // 老设置文件里的 false 是旧默认值，不是用户主动关过；0.9.68 起没显式
            // 选过就一律按新默认（开）走，避免升级后单字还是不美化。
            BeautifySingleChosen = data.BeautifySingleChosen;
            BeautifySingle = BeautifySingleChosen ? data.BeautifySingle : true;
            // 老文件反序列化得到的是字段初值 true；显式关过才为 false。
            PersonalGlyphsEnabled = data.PersonalGlyphsEnabled;
            OchwHwrEnabled = data.OchwHwrEnabled;
            SnapShapes = data.SnapShapes;
            BackupDir = data.BackupDir ?? "";
            BackupWithPdf = data.BackupWithPdf;
            AutoBackup = data.AutoBackup;
            AutoBackupMinutes = Math.Clamp(data.AutoBackupMinutes, 5, 120);
            AutoKeepCount = Math.Clamp(data.AutoKeepCount, 3, 50);
            Theme = data.Theme is "Light" or "Dark" ? data.Theme : "System";

            if (data.SidebarWidth is >= 200 and <= 380)
                SidebarWidth = data.SidebarWidth;

            LegacyImportDone = data.LegacyImportDone;
            HomeView = data.HomeView == "list" ? "list" : "cover";

            if (data.CollapsedFolders is { Length: > 0 })
            {
                // 老版本删掉的文件夹可能还留在设置里，这里不清也无害——
                // BuildFolderSection 只按现存文件夹渲染，多余的路径自然匹配不到。
                CollapsedFolders = [.. data.CollapsedFolders
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p!)
                    .Distinct(StringComparer.Ordinal)];
            }

            TrialNoticeShown = data.TrialNoticeShown;
        }
        catch
        {
            // 设置文件坏了就用默认值，别影响启动
        }
    }

    /// <summary>
    /// 0.9.25：记住钢笔 / 书法笔的压感、出墨与笔锋设置。
    /// taperStrength &lt; 0 表示「不改笔锋大小」——自检里的四参数老调用照旧可用。
    /// </summary>
    public static void SetPenTuning(bool isPen, int pressure, int flow, bool taper,
        int taperStrength = -1)
    {
        if (isPen)
        {
            PenPressure = Math.Clamp(pressure, 0, 100);
            PenFlow = Math.Clamp(flow, 0, 100);
            PenTaper = taper;
            if (taperStrength >= 0)
                PenTaperStrength = Math.Clamp(taperStrength, 0, 100);
        }
        else
        {
            CalligraphyPressure = Math.Clamp(pressure, 0, 100);
            CalligraphyFlow = Math.Clamp(flow, 0, 100);
        }

        Save();
    }

    /// <summary>0.9.28：切换自绘书写引擎，立刻重配这一页的笔输入。</summary>
    public static void SetLiveInkEnabled(bool on)
    {
        LiveInkEnabled = on;
        Save();
    }

    /// <summary>记住「试用期条款已告知」，下次启动不再弹。</summary>
    public static void MarkTrialNoticeShown()
    {
        TrialNoticeShown = true;
        Save();
    }

    public static void SetLaserSeconds(int seconds)
    {
        LaserSeconds = Math.Clamp(seconds, 0, 120);
        Save();
    }

    /// <summary>
    /// 保存三档粗细、当前档位，以及（可选）每支笔各自记住的档位。
    /// <paramref name="toolSteps"/> 传 null 表示这次只是调档值/换档，别把分笔记录清空。
    /// </summary>
    public static void SetInkWidths(double[] widths, int step, Dictionary<string, int>? toolSteps = null)
    {
        if (widths.Length == 3)
            InkWidths = [.. widths.Select(w => Math.Clamp(w, 1, 24))];

        WidthStep = Math.Clamp(step, 0, 2);

        if (toolSteps is not null)
            ToolWidthSteps = toolSteps
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value is >= 0 and <= 2)
                .ToDictionary(kv => kv.Key, kv => kv.Value);

        Save();
    }

    /// <summary>颜色统一存成 #RRGGBB；坏数据一律丢掉，绝不让 ParseHex 在启动时抛异常。</summary>
    private static string? NormalizeHex(string? text)
    {
        var hex = (text ?? "").Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
        if (hex.Length != 6) return null;
        foreach (var ch in hex)
            if (!((ch >= '0' && ch <= '9') || (ch >= 'A' && ch <= 'F') || (ch >= 'a' && ch <= 'f')))
                return null;
        return "#" + hex.ToUpperInvariant();
    }

    /// <summary>三个色位 + 每支笔的颜色，一次写盘。</summary>
    public static void SetColors(string[] dots, Dictionary<string, string> pens)
    {
        if (dots.Length == 3)
        {
            var clean = dots.Select(NormalizeHex).ToArray();
            if (clean.All(h => h is not null))
                ColorDots = clean.Select(h => h!).ToArray();
        }

        var map = new Dictionary<string, string>();
        foreach (var (name, hex) in pens)
            if (!string.IsNullOrWhiteSpace(name) && NormalizeHex(hex) is { } h)
                map[name] = h;
        ToolColors = map;

        Save();
    }

    public static void SetSnapShapes(bool on)
    {
        SnapShapes = on;
        Save();
    }

    public static void SetBeautify(bool on, string font)
    {
        Beautify = on;
        BeautifyFont = font ?? "";
        Save();
    }

    public static void SetBeautifySingle(bool on)
    {
        BeautifySingle = on;
        BeautifySingleChosen = true;
        Save();
    }

    public static void SetPersonalGlyphsEnabled(bool on)
    {
        PersonalGlyphsEnabled = on;
        Save();
    }

    public static void SetOchwHwrEnabled(bool on)
    {
        OchwHwrEnabled = on;
        Save();
    }

    public static void SetBackup(string dir, bool withPdf)
    {
        // 存之前就收敛：选中的是同步盘根时收进子目录，选中的是空壳时跟随真实同步盘。
        // 否则设置里存的值和实际用的路径不一致，下次排查得猜。
        BackupDir = Services.BackupService.NormalizeBackupDir(dir ?? "");
        BackupWithPdf = withPdf;
        Save();
    }

    /// <summary>记主题。只认三档，别的一律存成跟随系统。</summary>
    public static void SetTheme(string theme)
    {
        Theme = theme is "Light" or "Dark" ? theme : "System";
        Save();
    }

    /// <summary>记侧栏宽度（自动收敛到 200~380）。</summary>
    public static void SetSidebarWidth(double width)
    {
        SidebarWidth = Math.Clamp(width, 200, 380);
        Save();
    }

    /// <summary>记自动备份开关。</summary>
    public static void SetAutoBackup(bool on)
    {
        AutoBackup = on;
        Save();
    }

    /// <summary>记自动备份间隔（分钟，自动收敛到 5~120）。</summary>
    public static void SetAutoBackupMinutes(int minutes)
    {
        AutoBackupMinutes = Math.Clamp(minutes, 5, 120);
        Save();
    }

    /// <summary>记自动备份保留份数（自动收敛到 3~50）。</summary>
    public static void SetAutoBackupKeep(int count)
    {
        AutoKeepCount = Math.Clamp(count, 3, 50);
        Save();
    }

    /// <summary>记首启迁移向导已执行。</summary>
    public static void SetLegacyImportDone(bool done)
    {
        LegacyImportDone = done;
        Save();
    }

    /// <summary>记首页视图。只认两档，别的一律退回封面卡片。</summary>
    public static void SetHomeView(string view)
    {
        HomeView = view == "list" ? "list" : "cover";
        Save();
    }

    /// <summary>0.9.78：记住文件夹板块的折叠状态（传空集合＝全部展开）。</summary>
    public static void SetCollapsedFolders(IEnumerable<string> paths)
    {
        CollapsedFolders = [.. paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)];
        Save();
    }

    /// <summary>
    /// 实际生效的备份目录：没选过就用默认（百度网盘同步空间优先）。
    /// 选过也过一次 <see cref="Services.BackupService.NormalizeBackupDir"/> ——
    /// 网盘客户端换同步位置后，用户存下来的旧路径会指向一个永远不上传的空壳。
    /// </summary>
    public static string EffectiveBackupDir =>
        string.IsNullOrWhiteSpace(BackupDir)
            ? Services.BackupService.DefaultDir
            : Services.BackupService.NormalizeBackupDir(BackupDir);

    private static void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new Data
            {
                LaserSeconds = LaserSeconds,
                InkWidths = InkWidths,
                WidthStep = WidthStep,
                ColorDots = ColorDots,
                ToolColors = ToolColors,
                ToolWidthSteps = ToolWidthSteps,
                PenPressure = PenPressure,
                PenFlow = PenFlow,
                PenTaper = PenTaper,
                PenTaperStrength = PenTaperStrength,
                LiveInkEnabled = LiveInkEnabled,
                CalligraphyPressure = CalligraphyPressure,
                CalligraphyFlow = CalligraphyFlow,
                Beautify = Beautify,
                BeautifyFont = BeautifyFont,
                BeautifySingle = BeautifySingle,
                BeautifySingleChosen = BeautifySingleChosen,
                PersonalGlyphsEnabled = PersonalGlyphsEnabled,
                SnapShapes = SnapShapes,   // 漏写会把「关掉一笔成型」在重启后悄悄恢复成开
                BackupDir = BackupDir,
                BackupWithPdf = BackupWithPdf,
                AutoBackup = AutoBackup,
                AutoBackupMinutes = AutoBackupMinutes,
                AutoKeepCount = AutoKeepCount,
                Theme = Theme,
                SidebarWidth = SidebarWidth,
                LegacyImportDone = LegacyImportDone,
                HomeView = HomeView,
                CollapsedFolders = CollapsedFolders,
                TrialNoticeShown = TrialNoticeShown
            }));
        }
        catch
        {
            // 写不进去就只在本次会话生效
        }
    }
}
