using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FocusNote.Services;

/// <summary>
/// 一次快照要带哪些库内文件。
///
/// <list type="bullet">
/// <item>笔记 + 图片 + 全部小 JSON：时间线与备份库都带，是必选底。</item>
/// <item>试卷原件：备份库总是带，时间线不带（体积大、且改笔记动不到它）。</item>
/// <item>PDF 原件：只有备份库可选（默认开），时间线永远不带 —— 1.3 GB 进去就没法常开了。</item>
/// </list>
/// </summary>
public sealed class BackupScope
{
    public bool IncludeExamPdfs { get; init; } = true;
    public bool IncludePdfs { get; init; } = true;

    /// <summary>本机时间线：只要「会随书写变化的东西」，PDF / 试卷原件都不带。</summary>
    public static BackupScope Timeline => new() { IncludeExamPdfs = false, IncludePdfs = false };

    /// <summary>备份库：带试卷原件，PDF 按用户勾选。</summary>
    public static BackupScope Repo(bool withPdf) => new() { IncludeExamPdfs = true, IncludePdfs = withPdf };

    public string ToToken()
    {
        var parts = new List<string> { "notes", "images", "json", "analysispdfs" };
        if (IncludeExamPdfs) parts.Add("exampdfs");
        if (IncludePdfs) parts.Add("pdfs");
        return string.Join(",", parts);
    }
}

/// <summary>清单里的一条：一个文件在快照那一时刻的样子。路径相对库根，统一用 <c>/</c>。</summary>
public sealed class SnapshotEntry
{
    /// <summary>库内相对路径，例如 <c>notes/4d2a73e51dda.fnote</c>。</summary>
    [JsonPropertyName("p")] public string Path { get; set; } = "";

    /// <summary>未压缩内容的 SHA-256（小写十六进制）。对象文件名就是它。</summary>
    [JsonPropertyName("h")] public string Hash { get; set; } = "";

    /// <summary>原始字节数（还原后的长度）。</summary>
    [JsonPropertyName("s")] public long Size { get; set; }

    /// <summary>存储方式：<c>deflate</c>（.fnote / .json）或 <c>raw</c>（PDF / 图片原样）。</summary>
    [JsonPropertyName("c")] public string Compression { get; set; } = "raw";

    /// <summary>源文件最后修改时间（UTC ticks）——增量备份靠它跳过没变的文件。</summary>
    [JsonPropertyName("t")] public long MtimeTicks { get; set; }
}

/// <summary>
/// 一份快照清单 = 某个时刻整库（在快照范围内）的完整状态。
/// 文件本身按内容存进 <c>objects/</c>，清单里只记「路径 → 哈希」。
/// </summary>
public sealed class SnapshotManifest
{
    [JsonPropertyName("format")] public int Format { get; set; } = BackupStore.Format;

    /// <summary>快照 id，例如 <c>20261221-201005-a1b2</c>；也是清单文件名。</summary>
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; set; }

    /// <summary>生成这份快照的设备短 id（4 位十六进制），多台机器共用同步盘时清单名不撞。</summary>
    [JsonPropertyName("device")] public string Device { get; set; } = "";

    /// <summary>触发来源：auto / manual / close / exit / trash / before-restore / import / legacy。</summary>
    [JsonPropertyName("trigger")] public string Trigger { get; set; } = "auto";

    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = "";

    /// <summary>创建时在同一仓库里看到的上一份快照 id（没有则为空）。</summary>
    [JsonPropertyName("parent")] public string Parent { get; set; } = "";

    /// <summary>快照范围令牌（notes,images,json,…）。</summary>
    [JsonPropertyName("scope")] public string Scope { get; set; } = "";

    /// <summary>生成引擎：<c>v2</c> = 新快照引擎；<c>legacy-import</c> = 从旧 zip 导入。</summary>
    [JsonPropertyName("engine")] public string Engine { get; set; } = "v2";

    [JsonPropertyName("entries")] public List<SnapshotEntry> Entries { get; set; } = [];

    [JsonIgnore] public bool IsManual => Trigger is "manual" or "import";

    [JsonIgnore] public bool IsAuto => !IsManual;
}

/// <summary>一份快照相对「现在这个库」的差异。还原面板的明细就用它。</summary>
public sealed class SnapshotChange
{
    public string SnapshotId { get; set; } = "";
    public List<NoteChange> Notes { get; set; } = [];
    public int NotesModified => Notes.Count(n => n.Kind == NoteChangeKind.Modified);
    public int NotesDeleted => Notes.Count(n => n.Kind == NoteChangeKind.Deleted);
    public int NotesAdded => Notes.Count(n => n.Kind == NoteChangeKind.Added);
    public int ImagesChanged { get; set; }
    public int OtherFilesChanged { get; set; }
    public bool HasChanges => NotesModified + NotesDeleted + NotesAdded + ImagesChanged + OtherFilesChanged > 0;
}

public enum NoteChangeKind
{
    /// <summary>现在有、快照里也有，内容或元数据不一样 → 还原会把这本改回当时。</summary>
    Modified,

    /// <summary>快照里有、现在库里没有（被删除）→ 勾选后是「找回」。</summary>
    Deleted,

    /// <summary>现在有、快照里没有 → 还原整库会移除它；单本还原不能选。</summary>
    Added
}

public sealed class NoteChange
{
    public string NoteId { get; set; } = "";
    public string Title { get; set; } = "";
    public NoteChangeKind Kind { get; set; }
    public string Folder { get; set; } = "";
    public int SnapshotPages { get; set; }
    public int CurrentPages { get; set; }

    /// <summary>能不能拿这份快照还原这一本（只有快照里存在的才行）。</summary>
    public bool CanRestore => Kind is NoteChangeKind.Modified or NoteChangeKind.Deleted;
}

public sealed class RestoreSelection
{
    public bool WholeLibrary { get; init; }

    /// <summary>只还原这些笔记（<see cref="WholeLibrary"/> 为 false 时生效）。</summary>
    public IReadOnlyCollection<string> NoteIds { get; init; } = [];
}

public sealed class RestoreReport
{
    public int NotesRestored { get; set; }
    public int NotesRemoved { get; set; }
    public int ImagesRestored { get; set; }
    public int FilesWritten { get; set; }
    public List<string> MissingPdf { get; } = [];
    public List<string> Notes { get; } = [];
}

public sealed class VerifyReport
{
    public string SnapshotId { get; set; } = "";
    public int Entries { get; set; }
    public int Objects { get; set; }
    public long Bytes { get; set; }
    public List<string> Missing { get; } = [];
    public List<string> Corrupt { get; } = [];
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.Now;
    public bool Ok => Missing.Count == 0 && Corrupt.Count == 0;

    public string Summary => Ok
        ? $"校验通过：{Entries} 个文件 · {Objects} 个对象 · {FormatBytes(Bytes)}"
        : $"校验未通过：缺 {Missing.Count} 个对象、坏 {Corrupt.Count} 个对象";

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / 1073741824.0:0.##} GB";
        if (bytes >= 1L << 20) return $"{bytes / 1048576.0:0.#} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes} B";
    }
}

/// <summary>
/// 快照引擎：一个仓库 = 内容寻址对象库 + 若干份清单。
///
/// <pre>
/// &lt;仓库&gt;/
/// ├─ repo.json                              仓库标识
/// ├─ objects/ab/cd/&lt;sha256&gt;                 文件内容，按哈希去重
/// ├─ snapshots/20261221-201005-a1b2.json    一份清单 = 某一时刻的整库
/// └─ tmp/                                   写对象 / 清单的临时区（同盘 rename，原子）
/// </pre>
///
/// <para>
/// 时间线与备份库共用这一套引擎，差别只在仓库位置、范围和保留策略（由调用方决定）。
/// 引擎只动文件，不关会话、不刷界面 —— 那些是主窗口的事，与老的 <c>BackupService</c> 分工一致。
/// </para>
/// </summary>
public sealed class BackupStore
{
    public const int Format = 1;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions IndexWriteOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>库根下跟笔记结构有关的小文件（相对路径）。时间线 / 备份库都带。</summary>
    private static readonly string[] RootJsonFiles =
    [
        "index.json", "folders.json", "folder-colors.json", "exams.json",
        "roster.json", "personal-glyphs.json", ".folder-order-v1250",
        "courseware/index.json", "analysis/papers.json"
    ];

    private static string? _deviceId;

    /// <summary>这台机器的 4 位设备短 id：机器名 + 用户名哈希，稳定且不含隐私。</summary>
    public static string DeviceId
    {
        get
        {
            if (_deviceId is not null) return _deviceId;
            var raw = Environment.MachineName + "|" + Environment.UserName;
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            _deviceId = Convert.ToHexString(bytes, 0, 2).ToLowerInvariant();
            return _deviceId;
        }
    }

    public string Root { get; }
    public string ObjectsDir => Path.Combine(Root, "objects");
    public string SnapshotsDir => Path.Combine(Root, "snapshots");
    public string TmpDir => Path.Combine(Root, "tmp");
    public string RepoFile => Path.Combine(Root, "repo.json");

    private BackupStore(string root) => Root = root;

    // ==================== 打开 / 创建 ====================

    /// <summary>
    /// 打开一个仓库。<paramref name="createIfMissing"/> 为 false 时目录或 repo.json 不在就返回 null
    /// （列表 / 只读判断用，不会凭空建目录）。
    /// </summary>
    public static BackupStore? Open(string root, bool createIfMissing)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;

        var full = Path.GetFullPath(root);
        var repo = Path.Combine(full, "repo.json");

        if (!File.Exists(repo))
        {
            if (!createIfMissing) return null;
            try
            {
                Directory.CreateDirectory(Path.Combine(full, "objects"));
                Directory.CreateDirectory(Path.Combine(full, "snapshots"));
                Directory.CreateDirectory(Path.Combine(full, "tmp"));
                var meta = new JsonObject
                {
                    ["format"] = Format,
                    ["id"] = Guid.NewGuid().ToString("N")[..12],
                    ["createdAt"] = DateTimeOffset.Now.ToString("O"),
                    ["appVersion"] = AppVersion()
                };
                WriteAllTextAtomic(repo, meta.ToJsonString(JsonOpts));
            }
            catch
            {
                return null;
            }
        }

        var store = new BackupStore(full);
        try
        {
            Directory.CreateDirectory(store.ObjectsDir);
            Directory.CreateDirectory(store.SnapshotsDir);
            Directory.CreateDirectory(store.TmpDir);
        }
        catch { }
        return store;
    }

    private static string AppVersion()
    {
        try { return typeof(BackupStore).Assembly.GetName().Version?.ToString() ?? ""; }
        catch { return ""; }
    }

    public bool LooksLikeRepo => File.Exists(RepoFile);

    // ==================== 对象仓库 ====================

    /// <summary>对象路径：objects/ab/cd/&lt;sha256&gt;（2 位分桶，避免一个目录塞几千个文件）。</summary>
    public string ObjectPath(string hash)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length < 4) return Path.Combine(ObjectsDir, "xx", "xx", hash ?? "");
        return Path.Combine(ObjectsDir, hash[..2], hash.Substring(2, 2), hash);
    }

    private static bool IsCompressible(string relPath) =>
        relPath.EndsWith(".fnote", StringComparison.OrdinalIgnoreCase)
        || relPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static string ComputeSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>把源文件写进对象库（已存在则跳过）。全部走 tmp → rename，半个对象不会出现在正式目录。</summary>
    private void PutObjectFromFile(string sourcePath, string hash, bool deflate)
    {
        var target = ObjectPath(hash);
        if (File.Exists(target)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = Path.Combine(TmpDir, Guid.NewGuid().ToString("N") + ".part");

        try
        {
            using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 1 << 20, FileOptions.SequentialScan))
            {
                if (deflate)
                {
                    using var ds = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true);
                    input.CopyTo(ds, 1 << 20);
                }
                else
                {
                    input.CopyTo(output, 1 << 20);
                }
            }

            try { File.Move(tmp, target, overwrite: false); }
            catch (IOException) when (File.Exists(target)) { try { File.Delete(tmp); } catch { } }
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>把对象解出来写到目标文件（tmp → rename）。</summary>
    private void ExtractEntryToFile(SnapshotEntry entry, string targetPath)
    {
        var obj = ObjectPath(entry.Hash);
        if (!File.Exists(obj))
            throw new FileNotFoundException($"备份对象缺失（{entry.Path}）", obj);

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tmp = targetPath + ".restore-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            using (var input = new FileStream(obj, FileMode.Open, FileAccess.Read, FileShare.Read,
                       1 << 20, FileOptions.SequentialScan))
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       1 << 20, FileOptions.SequentialScan))
            {
                if (string.Equals(entry.Compression, "deflate", StringComparison.OrdinalIgnoreCase))
                {
                    using var ds = new DeflateStream(input, CompressionMode.Decompress);
                    ds.CopyTo(output, 1 << 20);
                }
                else
                {
                    input.CopyTo(output, 1 << 20);
                }
            }
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private byte[] ReadEntryBytes(SnapshotEntry entry)
    {
        var obj = ObjectPath(entry.Hash);
        if (!File.Exists(obj)) throw new FileNotFoundException($"备份对象缺失（{entry.Path}）", obj);

        using var input = new FileStream(obj, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 20, FileOptions.SequentialScan);
        if (!string.Equals(entry.Compression, "deflate", StringComparison.OrdinalIgnoreCase))
        {
            using var ms = new MemoryStream();
            input.CopyTo(ms);
            return ms.ToArray();
        }

        using var ds = new DeflateStream(input, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        ds.CopyTo(outMs);
        return outMs.ToArray();
    }

    // ==================== 范围枚举 ====================

    /// <summary>按范围列出库内文件（相对路径统一 <c>/</c>）。不存在的目录直接跳过。</summary>
    private static List<(string Rel, string Abs)> EnumerateScope(string libraryRoot, BackupScope scope)
    {
        var list = new List<(string Rel, string Abs)>();
        var root = Path.GetFullPath(libraryRoot);

        void AddDir(string relDir, string pattern, bool recursive)
        {
            var absDir = Path.Combine(root, relDir.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(absDir)) return;
            try
            {
                foreach (var f in Directory.GetFiles(absDir, pattern,
                             recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
                {
                    var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    list.Add((rel, f));
                }
            }
            catch { }
        }

        void AddFile(string rel)
        {
            var abs = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(abs)) list.Add((rel, abs));
        }

        // 笔记 + 图片
        AddDir("notes", "*.fnote", false);
        AddDir("images", "*", true);

        // 小 JSON（结构 / 文件夹 / 名单 / 字形 / 分析报告 / 分析台清单）
        foreach (var rel in RootJsonFiles) AddFile(rel);
        AddDir("exam-analysis", "*.json", false);

        // 分析台的卷子 PDF：跟着小 JSON 一起走（体积通常不大）
        AddDir("analysis/pdfs", "*.pdf", false);

        // 试卷原件：备份库总是带
        if (scope.IncludeExamPdfs) AddDir("exampdfs", "*.pdf", false);

        // PDF 原件：只有勾了才带
        if (scope.IncludePdfs) AddDir("pdfs", "*.pdf", false);

        list.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        return list;
    }

    /// <summary>对比「快照 vs 现在」时只看会随书写变化的东西（笔记、图片、小 JSON），不碰 PDF。</summary>
    private static bool IsComparePath(string rel)
    {
        if (rel.StartsWith("notes/", StringComparison.OrdinalIgnoreCase)
            && rel.EndsWith(".fnote", StringComparison.OrdinalIgnoreCase)
            && rel.IndexOf('/', 6) < 0) return true;
        if (rel.StartsWith("images/", StringComparison.OrdinalIgnoreCase)) return true;
        if (rel.StartsWith("exam-analysis/", StringComparison.OrdinalIgnoreCase)
            && rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        if (rel.StartsWith("analysis/pdfs/", StringComparison.OrdinalIgnoreCase)
            && rel.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var f in RootJsonFiles)
            if (string.Equals(rel, f, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ==================== 快照 ====================

    /// <summary>
    /// 生成一份新快照。增量逻辑：
    /// 与上一份清单比 <c>size + mtime</c> 都没变的文件直接沿用（不读不哈希）；
    /// 变了的才算 SHA-256，对象已存在就跳过写入（去重）。
    /// 清单最后写 —— 清单出现 = 这份快照完整。
    /// </summary>
    public SnapshotManifest CreateSnapshot(
        string libraryRoot, BackupScope scope, string trigger, IProgress<string>? progress = null)
    {
        Directory.CreateDirectory(ObjectsDir);
        Directory.CreateDirectory(SnapshotsDir);
        Directory.CreateDirectory(TmpDir);

        var files = EnumerateScope(libraryRoot, scope);
        var prev = Latest();
        var prevMap = new Dictionary<string, SnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        if (prev is not null)
            foreach (var e in prev.Entries) prevMap[e.Path] = e;

        var now = DateTimeOffset.Now;
        var entries = new List<SnapshotEntry>(files.Count);
        var done = 0;
        var total = Math.Max(1, files.Count);

        foreach (var (rel, abs) in files)
        {
            FileInfo fi;
            try { fi = new FileInfo(abs); if (!fi.Exists) { done++; continue; } }
            catch { done++; continue; }

            var size = fi.Length;
            var mtime = fi.LastWriteTimeUtc.Ticks;

            if (prevMap.TryGetValue(rel, out var old)
                && old.Size == size
                && old.MtimeTicks == mtime
                && File.Exists(ObjectPath(old.Hash)))
            {
                entries.Add(new SnapshotEntry
                {
                    Path = rel, Hash = old.Hash, Size = size,
                    Compression = old.Compression, MtimeTicks = mtime
                });
            }
            else
            {
                string hash;
                try { hash = ComputeSha256(abs); }
                catch { done++; continue; }

                var compress = IsCompressible(rel);
                PutObjectFromFile(abs, hash, compress);
                entries.Add(new SnapshotEntry
                {
                    Path = rel, Hash = hash, Size = size,
                    Compression = compress ? "deflate" : "raw", MtimeTicks = mtime
                });
            }

            done++;
            if (done % 10 == 0 || done == total)
                progress?.Report($"正在备份 {done}/{total}");
        }

        var manifest = new SnapshotManifest
        {
            Format = Format,
            Id = NewSnapshotId(now),
            CreatedAt = now,
            Device = DeviceId,
            Trigger = trigger,
            AppVersion = AppVersion(),
            Parent = prev?.Id ?? "",
            Scope = scope.ToToken(),
            Engine = "v2",
            Entries = entries
        };

        WriteManifest(manifest);
        return manifest;
    }

    private string NewSnapshotId(DateTimeOffset now)
    {
        var baseId = $"{now:yyyyMMdd-HHmmss}-{DeviceId}";
        var id = baseId;
        var n = 2;
        while (File.Exists(Path.Combine(SnapshotsDir, id + ".json")))
            id = $"{baseId}-{n++}";
        return id;
    }

    private void WriteManifest(SnapshotManifest manifest)
    {
        Directory.CreateDirectory(SnapshotsDir);
        Directory.CreateDirectory(TmpDir);
        var target = Path.Combine(SnapshotsDir, manifest.Id + ".json");
        var tmp = Path.Combine(TmpDir, manifest.Id + ".json.tmp");
        WriteAllTextAtomic(tmp, JsonSerializer.Serialize(manifest, JsonOpts));
        File.Move(tmp, target, overwrite: true);
    }

    private static void WriteAllTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    // ==================== 读清单 ====================

    /// <summary>列全部快照，新的在前。只读清单文件，不碰对象。</summary>
    public IReadOnlyList<SnapshotManifest> List()
    {
        var result = new List<SnapshotManifest>();
        if (!Directory.Exists(SnapshotsDir)) return result;

        try
        {
            foreach (var file in Directory.GetFiles(SnapshotsDir, "*.json"))
            {
                try
                {
                    var m = JsonSerializer.Deserialize<SnapshotManifest>(File.ReadAllText(file));
                    if (m is null || m.Format > Format) continue;
                    if (string.IsNullOrEmpty(m.Id)) m.Id = Path.GetFileNameWithoutExtension(file);
                    result.Add(m);
                }
                catch { }
            }
        }
        catch { }

        return result
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id, StringComparer.Ordinal)
            .ToList();
    }

    public SnapshotManifest? Latest() => List().FirstOrDefault();

    public SnapshotManifest? Read(string snapshotId)
    {
        if (string.IsNullOrWhiteSpace(snapshotId)) return null;
        var path = Path.Combine(SnapshotsDir, snapshotId + ".json");
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<SnapshotManifest>(File.ReadAllText(path)); }
        catch { return null; }
    }

    // ==================== 校验 ====================

    /// <summary>逐对象核对：存在、原始大小、解压后 SHA-256。全过才算通过。</summary>
    public VerifyReport Verify(string snapshotId, IProgress<string>? progress = null)
    {
        var manifest = Read(snapshotId)
                       ?? throw new InvalidOperationException("找不到这份快照：" + snapshotId);

        var report = new VerifyReport { SnapshotId = snapshotId, Entries = manifest.Entries.Count };
        var objects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in manifest.Entries)
        {
            objects.Add(e.Hash);
            var obj = ObjectPath(e.Hash);
            report.Bytes += e.Size;

            if (!File.Exists(obj))
            {
                report.Missing.Add(e.Path);
                continue;
            }

            try
            {
                using var input = new FileStream(obj, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 20, FileOptions.SequentialScan);
                Stream src = input;
                DeflateStream? ds = null;
                if (string.Equals(e.Compression, "deflate", StringComparison.OrdinalIgnoreCase))
                {
                    ds = new DeflateStream(input, CompressionMode.Decompress);
                    src = ds;
                }

                try
                {
                    using var sha = SHA256.Create();
                    var hash = Convert.ToHexString(sha.ComputeHash(src)).ToLowerInvariant();
                    if (!string.Equals(hash, e.Hash, StringComparison.OrdinalIgnoreCase))
                        report.Corrupt.Add(e.Path);
                }
                finally { ds?.Dispose(); }
            }
            catch
            {
                report.Corrupt.Add(e.Path);
            }
        }

        report.Objects = objects.Count;
        progress?.Report("校验完成");
        return report;
    }

    // ==================== 对比：快照 vs 现在 ====================

    /// <summary>
    /// 算「这份快照相对现在的库变了什么」。只比笔记 / 图片 / 小 JSON，不碰 PDF。
    /// 用来在还原明细里列「改过 / 已删除 / 新增」的笔记。
    /// </summary>
    public SnapshotChange CompareToCurrent(string libraryRoot, SnapshotManifest snapshot)
    {
        var change = new SnapshotChange { SnapshotId = snapshot.Id };
        var root = Path.GetFullPath(libraryRoot);

        // ---- 当前库（只列可比范围）
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var wholeScope = new BackupScope { IncludeExamPdfs = false, IncludePdfs = false };
        foreach (var (rel, abs) in EnumerateScope(root, wholeScope))
            if (IsComparePath(rel)) current[rel] = abs;

        var snapEntries = snapshot.Entries
            .Where(e => IsComparePath(e.Path))
            .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // ---- 快照 index 里的元数据
        var snapIndex = ReadIndexFromManifest(snapshot);
        var currentIndexPath = Path.Combine(root, "index.json");
        var currentIndex = File.Exists(currentIndexPath)
            ? ReadIndexNotes(File.ReadAllText(currentIndexPath))
            : new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

        // ---- 逐文件判断「一样 / 不一样」
        var differs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        bool FileSame(SnapshotEntry e)
        {
            if (differs.TryGetValue(e.Path, out var cached)) return cached;
            var same = false;
            if (current.TryGetValue(e.Path, out var abs))
            {
                try
                {
                    var fi = new FileInfo(abs);
                    if (fi.Exists && fi.Length == e.Size && fi.LastWriteTimeUtc.Ticks == e.MtimeTicks)
                        same = true;
                    else if (fi.Exists)
                        same = string.Equals(ComputeSha256(abs), e.Hash, StringComparison.OrdinalIgnoreCase);
                }
                catch { }
            }
            differs[e.Path] = same;
            return same;
        }

        // ---- 笔记：按 id 归并
        static string NoteIdOf(string rel) =>
            rel.StartsWith("notes/", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(rel)
                : "";

        var snapNotes = snapEntries.Values.Where(e => IsNoteFile(e.Path))
            .ToDictionary(e => NoteIdOf(e.Path), e => e, StringComparer.OrdinalIgnoreCase);
        var curNotes = current.Keys.Where(IsNoteFile)
            .ToDictionary(NoteIdOf, k => k, StringComparer.OrdinalIgnoreCase);

        string TitleOf(string id, bool preferSnapshot, out string folder, out int pages)
        {
            var meta = (preferSnapshot && snapIndex.TryGetValue(id, out var s)) ? s
                : currentIndex.TryGetValue(id, out var c) ? c
                : snapIndex.TryGetValue(id, out var s2) ? s2 : null;
            folder = meta?["Folder"]?.ToString() ?? "";
            pages = 0;
            if (meta?["PageCount"] is JsonValue pv && pv.TryGetValue<int>(out var p)) pages = p;
            var title = meta?["Title"]?.ToString();
            return string.IsNullOrWhiteSpace(title) ? "（未命名笔记）" : title;
        }

        foreach (var id in snapNotes.Keys.Union(curNotes.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var inSnap = snapNotes.TryGetValue(id, out var se);
            var inCur = curNotes.TryGetValue(id, out var curRel);

            if (inSnap && !inCur)
            {
                var title = TitleOf(id, true, out var folder, out var pages);
                change.Notes.Add(new NoteChange
                {
                    NoteId = id, Title = title, Kind = NoteChangeKind.Deleted,
                    Folder = folder, SnapshotPages = pages
                });
                continue;
            }

            if (!inSnap && inCur)
            {
                var title = TitleOf(id, false, out var folder, out var pages);
                change.Notes.Add(new NoteChange
                {
                    NoteId = id, Title = title, Kind = NoteChangeKind.Added,
                    Folder = folder, CurrentPages = pages
                });
                continue;
            }

            // 两边都有：文件内容或元数据有差异 → 改过
            var sameFile = se is not null && FileSame(se);
            var metaDiff = IndexMetaDiffers(
                snapIndex.TryGetValue(id, out var sm) ? sm : null,
                currentIndex.TryGetValue(id, out var cm) ? cm : null);

            if (!sameFile || metaDiff)
            {
                var title = TitleOf(id, true, out var folder, out var pages);
                int curPages = 0;
                if (currentIndex.TryGetValue(id, out var cm2) && cm2["PageCount"] is JsonValue cv && cv.TryGetValue<int>(out var cp))
                    curPages = cp;
                change.Notes.Add(new NoteChange
                {
                    NoteId = id, Title = title, Kind = NoteChangeKind.Modified,
                    Folder = folder, SnapshotPages = pages, CurrentPages = curPages
                });
            }
        }

        change.Notes = change.Notes
            .OrderBy(n => n.Kind switch
            {
                NoteChangeKind.Modified => 0,
                NoteChangeKind.Deleted => 1,
                _ => 2
            })
            .ThenBy(n => n.Title, StringComparer.CurrentCulture)
            .ToList();

        // ---- 图片差异计数（按路径）
        foreach (var e in snapEntries.Values)
        {
            if (e.Path.StartsWith("images/", StringComparison.OrdinalIgnoreCase) && !FileSame(e))
                change.ImagesChanged++;
        }
        foreach (var rel in current.Keys)
        {
            if (rel.StartsWith("images/", StringComparison.OrdinalIgnoreCase) && !snapEntries.ContainsKey(rel))
                change.ImagesChanged++;
        }

        // ---- 其余小文件（index.json 单独看会影响所有笔记，只在 index 差异且没有笔记差异时提示）
        foreach (var e in snapEntries.Values)
        {
            if (IsNoteFile(e.Path) || e.Path.StartsWith("images/", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(e.Path, "index.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!FileSame(e)) change.OtherFilesChanged++;
        }
        foreach (var rel in current.Keys)
        {
            if (IsNoteFile(rel) || rel.StartsWith("images/", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(rel, "index.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!snapEntries.ContainsKey(rel)) change.OtherFilesChanged++;
        }

        return change;
    }

    private static bool IsNoteFile(string rel) =>
        rel.StartsWith("notes/", StringComparison.OrdinalIgnoreCase)
        && rel.EndsWith(".fnote", StringComparison.OrdinalIgnoreCase)
        && rel.IndexOf('/', 6) < 0;

    private static bool IndexMetaDiffers(JsonObject? a, JsonObject? b)
    {
        if (a is null && b is null) return false;
        if (a is null || b is null) return true;

        foreach (var key in new[] { "Title", "Folder", "PageCount", "Trashed", "PdfFile", "Kind", "CoverId" })
        {
            var av = a[key]?.ToJsonString() ?? "null";
            var bv = b[key]?.ToJsonString() ?? "null";
            if (!string.Equals(av, bv, StringComparison.Ordinal)) return true;
        }

        var at = a["Tags"]?.ToJsonString() ?? "[]";
        var bt = b["Tags"]?.ToJsonString() ?? "[]";
        return !string.Equals(at, bt, StringComparison.Ordinal);
    }

    private Dictionary<string, JsonObject> ReadIndexFromManifest(SnapshotManifest snapshot)
    {
        var e = snapshot.Entries.FirstOrDefault(x =>
            string.Equals(x.Path, "index.json", StringComparison.OrdinalIgnoreCase));
        if (e is null) return [];
        try
        {
            var bytes = ReadEntryBytes(e);
            return ReadIndexNotes(Encoding.UTF8.GetString(bytes));
        }
        catch { return []; }
    }

    private static Dictionary<string, JsonObject> ReadIndexNotes(string json)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (JsonNode.Parse(json) is JsonArray arr)
            {
                foreach (var node in arr)
                {
                    if (node is not JsonObject o) continue;
                    var id = o["Id"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(id)) map[id] = o;
                }
            }
        }
        catch { }
        return map;
    }

    // ==================== 还原 ====================

    /// <summary>
    /// 从快照还原到 <paramref name="libraryRoot"/>。
    ///
    /// <para><b>整库还原</b>：把快照范围内的文件按当时的样子铺回去 ——
    /// 笔记 / 图片 / 试卷原件 / 分析报告按清单精确对齐（清单里没有的清掉）；
    /// PDF 原件只补回清单里有的（不删本机已有的）；快照里没有 PDF 就不动 pdfs。
    /// 索引 <c>index.json</c> 最后写。</para>
    ///
    /// <para><b>单本还原</b>：只恢复这一本的 <c>.fnote</c>、<c>images/&lt;id&gt;/</c>，
    /// 以及它在当时 <c>index.json</c> 里的条目（标题、文件夹、标签、页数、PdfFile…）。</para>
    /// </summary>
    public RestoreReport Restore(
        string libraryRoot, string snapshotId, RestoreSelection selection, IProgress<string>? progress = null)
    {
        var manifest = Read(snapshotId)
                       ?? throw new InvalidOperationException("找不到这份快照：" + snapshotId);
        return selection.WholeLibrary
            ? RestoreWhole(libraryRoot, manifest, progress)
            : RestoreNotes(libraryRoot, manifest, selection.NoteIds, progress);
    }

    private RestoreReport RestoreWhole(string libraryRoot, SnapshotManifest manifest, IProgress<string>? progress)
    {
        var root = Path.GetFullPath(libraryRoot);
        var report = new RestoreReport();
        var strictJson = string.Equals(manifest.Engine, "v2", StringComparison.OrdinalIgnoreCase);

        var byPath = manifest.Entries
            .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // ---- 1. 笔记：清单里没有的 .fnote 清掉（快照时还没建的不能留着跟 index 对不上）
        var notesDir = Path.Combine(root, "notes");
        Directory.CreateDirectory(notesDir);
        var snapNotes = byPath.Values.Where(e => IsNoteFile(e.Path)).ToList();
        var snapNoteNames = new HashSet<string>(snapNotes.Select(e => Path.GetFileName(e.Path)), StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Directory.GetFiles(notesDir, "*.fnote"))
                if (!snapNoteNames.Contains(Path.GetFileName(f)))
                {
                    try { File.Delete(f); report.NotesRemoved++; } catch { }
                }
        }
        catch { }

        progress?.Report("正在还原笔记");
        foreach (var e in snapNotes)
        {
            ExtractEntryToFile(e, Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar)));
            report.NotesRestored++;
            report.FilesWritten++;
        }

        // ---- 2. 图片：整体对齐（旧目录先清干净，再铺快照里的）
        var imagesDir = Path.Combine(root, "images");
        Directory.CreateDirectory(imagesDir);
        var snapImages = byPath.Values.Where(e => e.Path.StartsWith("images/", StringComparison.OrdinalIgnoreCase)).ToList();
        try
        {
            foreach (var d in Directory.GetDirectories(imagesDir))
                try { Directory.Delete(d, recursive: true); } catch { }
            foreach (var f in Directory.GetFiles(imagesDir))
                try { File.Delete(f); } catch { }
        }
        catch { }

        progress?.Report("正在还原图片");
        foreach (var e in snapImages)
        {
            ExtractEntryToFile(e, Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar)));
            report.ImagesRestored++;
            report.FilesWritten++;
        }

        // ---- 3. 试卷原件：快照里有这一类才对齐（时间线 / 早期旧包没有就不动）
        var snapExams = byPath.Values.Where(e => e.Path.StartsWith("exampdfs/", StringComparison.OrdinalIgnoreCase)).ToList();
        if (snapExams.Count > 0 || manifest.Scope.Contains("exampdfs", StringComparison.OrdinalIgnoreCase))
        {
            var examDir = Path.Combine(root, "exampdfs");
            Directory.CreateDirectory(examDir);
            var names = new HashSet<string>(snapExams.Select(e => Path.GetFileName(e.Path)), StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var f in Directory.GetFiles(examDir, "*.pdf"))
                    if (!names.Contains(Path.GetFileName(f)))
                        try { File.Delete(f); } catch { }
            }
            catch { }
            foreach (var e in snapExams)
            {
                ExtractEntryToFile(e, Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar)));
                report.FilesWritten++;
            }
        }

        // ---- 4. PDF 原件：只补回清单里有的，不删本机已有（PDF 是只读资产）
        var snapPdfs = byPath.Values.Where(e => e.Path.StartsWith("pdfs/", StringComparison.OrdinalIgnoreCase)).ToList();
        if (snapPdfs.Count > 0)
        {
            progress?.Report("正在还原 PDF 原件");
            foreach (var e in snapPdfs)
            {
                var target = Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(target) && new FileInfo(target).Length == e.Size) continue;
                ExtractEntryToFile(e, target);
                report.FilesWritten++;
            }
        }

        // ---- 5. 小 JSON（结构 / 名单 / 字形 / 分析报告 / 分析台清单）
        progress?.Report("正在还原索引与设置数据");
        var jsonEntries = byPath.Values.Where(e =>
            !IsNoteFile(e.Path)
            && !e.Path.StartsWith("images/", StringComparison.OrdinalIgnoreCase)
            && !e.Path.StartsWith("pdfs/", StringComparison.OrdinalIgnoreCase)
            && !e.Path.StartsWith("exampdfs/", StringComparison.OrdinalIgnoreCase)).ToList();

        if (strictJson)
        {
            AlignDir(jsonEntries, "exam-analysis/", Path.Combine(root, "exam-analysis"), "*.json");
            AlignDir(jsonEntries, "analysis/pdfs/", Path.Combine(root, "analysis", "pdfs"), "*.pdf");
        }

        // index.json 最后写：中途出错时别让索引先指向还没铺好的文件
        foreach (var e in jsonEntries.Where(e => !string.Equals(e.Path, "index.json", StringComparison.OrdinalIgnoreCase)))
        {
            ExtractEntryToFile(e, Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar)));
            report.FilesWritten++;
        }
        var indexEntry = jsonEntries.FirstOrDefault(e => string.Equals(e.Path, "index.json", StringComparison.OrdinalIgnoreCase));
        if (indexEntry is not null)
        {
            ExtractEntryToFile(indexEntry, Path.Combine(root, "index.json"));
            report.FilesWritten++;
        }

        // ---- 6. 缩略图是派生数据：整库换过之后全部作废，让首页重新生成
        var thumbs = Path.Combine(root, "thumbs");
        if (Directory.Exists(thumbs))
        {
            try { foreach (var f in Directory.GetFiles(thumbs, "*.png")) try { File.Delete(f); } catch { } }
            catch { }
        }

        // ---- 7. 统计缺失的 PDF
        CollectMissingPdf(root, manifest, report);
        progress?.Report("还原完成");
        return report;
    }

    private void AlignDir(List<SnapshotEntry> entries, string prefix, string liveDir, string pattern)
    {
        var inSnap = entries
            .Where(e => e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Directory.CreateDirectory(liveDir);
        var names = new HashSet<string>(inSnap.Select(e => Path.GetFileName(e.Path)), StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var f in Directory.GetFiles(liveDir, pattern))
                if (!names.Contains(Path.GetFileName(f)))
                    try { File.Delete(f); } catch { }
        }
        catch { }
    }

    private RestoreReport RestoreNotes(
        string libraryRoot, SnapshotManifest manifest, IReadOnlyCollection<string> noteIds, IProgress<string>? progress)
    {
        var root = Path.GetFullPath(libraryRoot);
        var report = new RestoreReport();
        if (noteIds.Count == 0) return report;

        var byPath = manifest.Entries
            .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // 快照里的 index.json → 每本的元数据
        var snapIndex = ReadIndexFromManifest(manifest);
        var liveIndexPath = Path.Combine(root, "index.json");
        JsonArray liveArray = [];
        try
        {
            if (File.Exists(liveIndexPath) && JsonNode.Parse(File.ReadAllText(liveIndexPath)) is JsonArray arr)
                liveArray = arr;
        }
        catch { }

        // 当前 index 里每个 Id 的位置
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < liveArray.Count; i++)
        {
            if (liveArray[i] is JsonObject o && o["Id"]?.ToString() is { Length: > 0 } id)
                positions[id] = i;
        }

        var thumbsDir = Path.Combine(root, "thumbs");
        var livePdfDir = Path.Combine(root, "pdfs");

        progress?.Report("正在还原笔记");
        foreach (var id in noteIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var rel = "notes/" + id + ".fnote";
            if (!byPath.TryGetValue(rel, out var fnote))
                continue;   // 快照里没有这本，跳过

            // .fnote
            ExtractEntryToFile(fnote, Path.Combine(root, "notes", id + ".fnote"));
            report.FilesWritten++;
            report.NotesRestored++;
            report.Notes.Add(id);

            // 这本的图片目录：整体对齐到当时（先清再铺）
            var imgPrefix = "images/" + id + "/";
            var imgEntries = manifest.Entries
                .Where(e => e.Path.StartsWith(imgPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var imgDir = Path.Combine(root, "images", id);
            try { if (Directory.Exists(imgDir)) Directory.Delete(imgDir, recursive: true); } catch { }
            foreach (var e in imgEntries)
            {
                ExtractEntryToFile(e, Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar)));
                report.ImagesRestored++;
                report.FilesWritten++;
            }

            // 缩略图作废（派生数据，下次首页会重画）
            try
            {
                var thumb = Path.Combine(thumbsDir, id + ".png");
                if (File.Exists(thumb)) File.Delete(thumb);
            }
            catch { }

            // index.json 里这本的条目
            if (snapIndex.TryGetValue(id, out var snapNote))
            {
                var clone = (JsonObject)snapNote.DeepClone();
                if (clone.ContainsKey("ThumbFile")) clone["ThumbFile"] = null;   // 缩略图已作废，置空重生成

                if (positions.TryGetValue(id, out var pos) && pos >= 0 && pos < liveArray.Count)
                    liveArray[pos] = clone;
                else
                {
                    liveArray.Add(clone);
                    positions[id] = liveArray.Count - 1;
                }

                var pdfFile = clone["PdfFile"]?.ToString();
                if (!string.IsNullOrEmpty(pdfFile))
                {
                    var pdfName = Path.GetFileName(pdfFile.Replace('/', '\\'));
                    if (!File.Exists(Path.Combine(livePdfDir, pdfName)))
                        report.MissingPdf.Add(clone["Title"]?.ToString() ?? id);
                }
            }
        }

        // 写回 index.json（有改动才写）
        try
        {
            var json = liveArray.ToJsonString(IndexWriteOpts);
            WriteAllTextAtomic(liveIndexPath, json);
        }
        catch (Exception ex)
        {
            report.MissingPdf.Add("__index_write_failed__ " + ex.Message);
        }

        progress?.Report("还原完成");
        return report;
    }

    private void CollectMissingPdf(string root, SnapshotManifest manifest, RestoreReport report)
    {
        var index = ReadIndexFromManifest(manifest);
        var pdfDir = Path.Combine(root, "pdfs");
        foreach (var (_, obj) in index)
        {
            var pdfFile = obj["PdfFile"]?.ToString();
            if (string.IsNullOrEmpty(pdfFile)) continue;
            var name = Path.GetFileName(pdfFile.Replace('/', '\\'));
            if (!File.Exists(Path.Combine(pdfDir, name)))
                report.MissingPdf.Add(obj["Title"]?.ToString() ?? "未命名笔记");
        }
    }

    // ==================== 保留与回收 ====================

    /// <summary>按调用方给的策略删清单。<paramref name="keep"/> 为 false 的清单文件直接删掉。返回删了几份。</summary>
    public int PruneSnapshots(Func<SnapshotManifest, bool> keep)
    {
        var removed = 0;
        foreach (var m in List())
        {
            if (keep(m)) continue;
            try
            {
                File.Delete(Path.Combine(SnapshotsDir, m.Id + ".json"));
                removed++;
            }
            catch { }
        }
        return removed;
    }

    /// <summary>
    /// 回收「没有任何清单引用、且超过保护期」的对象。
    /// 保护期防的是另一台机器刚写好对象还没写清单的窗口。
    /// </summary>
    public (int Count, long Bytes) CollectGarbage(DateTime olderThanUtc)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in List())
            foreach (var e in m.Entries)
                referenced.Add(e.Hash);

        var count = 0;
        long bytes = 0;

        if (!Directory.Exists(ObjectsDir)) return (0, 0);

        try
        {
            foreach (var file in Directory.GetFiles(ObjectsDir, "*", SearchOption.AllDirectories))
            {
                var hash = Path.GetFileName(file);
                if (referenced.Contains(hash)) continue;

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.LastWriteTimeUtc >= olderThanUtc) continue;
                    bytes += fi.Length;
                    fi.Delete();
                    count++;
                }
                catch { }
            }

            // 清掉空桶目录
            try
            {
                foreach (var d in Directory.GetDirectories(ObjectsDir, "*", SearchOption.AllDirectories)
                             .OrderByDescending(d => d.Length))
                {
                    try { if (Directory.GetFileSystemEntries(d).Length == 0) Directory.Delete(d); } catch { }
                }
            }
            catch { }
        }
        catch { }

        return (count, bytes);
    }

    /// <summary>对象目录实际占用字节数（含还没 GC 的孤立对象）。</summary>
    public long DiskUsageBytes()
    {
        if (!Directory.Exists(Root)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
                try { total += new FileInfo(file).Length; } catch { }
        }
        catch { }
        return total;
    }

    /// <summary>被现有清单引用的对象合计字节数（去重后）。</summary>
    public long ReferencedBytes()
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in List())
            foreach (var e in m.Entries) hashes.Add(e.Hash);

        long total = 0;
        foreach (var h in hashes)
        {
            try
            {
                var obj = ObjectPath(h);
                if (File.Exists(obj)) total += new FileInfo(obj).Length;
            }
            catch { }
        }
        return total;
    }

    // ==================== 便携导出 ====================

    /// <summary>
    /// 把一份快照打成一个便携 zip（沿用旧版备份包结构：manifest.json + 按库内相对路径铺开的文件），
    /// 给 U 盘、归档、发给别人，也兼容还不会读新备份库的老版本。
    /// 清单里另附每个文件的 SHA-256（<c>Files</c> 字段），老版本反序列化会自动忽略它。
    /// </summary>
    public string ExportPortableZip(string snapshotId, string zipPath, IProgress<string>? progress = null)
    {
        var manifest = Read(snapshotId)
                       ?? throw new InvalidOperationException("找不到这份快照：" + snapshotId);

        var dir = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = zipPath + ".part";

        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var files = new JsonArray();
                var done = 0;
                foreach (var e in manifest.Entries)
                {
                    var ze = zip.CreateEntry(e.Path, IsCompressible(e.Path)
                        ? CompressionLevel.Optimal
                        : CompressionLevel.NoCompression);

                    using (var output = ze.Open())
                    using (var obj = new FileStream(ObjectPath(e.Hash), FileMode.Open, FileAccess.Read,
                               FileShare.Read, 1 << 20, FileOptions.SequentialScan))
                    {
                        if (string.Equals(e.Compression, "deflate", StringComparison.OrdinalIgnoreCase))
                        {
                            using var ds = new DeflateStream(obj, CompressionMode.Decompress);
                            ds.CopyTo(output, 1 << 20);
                        }
                        else
                        {
                            obj.CopyTo(output, 1 << 20);
                        }
                    }

                    files.Add(new JsonObject
                    {
                        ["Path"] = e.Path,
                        ["Sha256"] = e.Hash,
                        ["Size"] = e.Size
                    });

                    done++;
                    if (done % 10 == 0 || done == manifest.Entries.Count)
                        progress?.Report($"正在导出 {done}/{manifest.Entries.Count}");
                }

                // 兼容旧版的 manifest.json（字段名对齐 BackupService.Manifest）
                var index = ReadIndexFromManifest(manifest);
                var notes = new JsonArray();
                foreach (var (_, o) in index)
                {
                    notes.Add(new JsonObject
                    {
                        ["Id"] = o["Id"]?.DeepClone(),
                        ["Title"] = o["Title"]?.DeepClone(),
                        ["Kind"] = o["Kind"]?.DeepClone(),
                        ["Folder"] = o["Folder"]?.DeepClone(),
                        ["Pages"] = o["PageCount"]?.DeepClone(),
                        ["PdfFile"] = o["PdfFile"]?.DeepClone(),
                        ["UpdatedAt"] = o["UpdatedAt"]?.DeepClone()
                    });
                }

                var pdfCount = manifest.Entries.Count(e => e.Path.StartsWith("pdfs/", StringComparison.OrdinalIgnoreCase));
                var mf = new JsonObject
                {
                    ["Format"] = 1,
                    ["CreatedAt"] = manifest.CreatedAt.LocalDateTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    ["AppVersion"] = AppVersion(),
                    ["NoteCount"] = index.Count,
                    ["PdfCount"] = pdfCount,
                    ["IncludePdf"] = pdfCount > 0,
                    ["Notes"] = notes,
                    ["SnapshotId"] = manifest.Id,
                    ["Files"] = files
                };

                var mfEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using var w = new StreamWriter(mfEntry.Open(), new UTF8Encoding(false));
                w.Write(mf.ToJsonString(JsonOpts));
            }

            File.Move(tmp, zipPath, overwrite: true);
            return zipPath;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    // ==================== 给旧包导入用 ====================

    /// <summary>
    /// 把一个外部文件（例如旧 zip 里的条目解出来的临时文件）作为一条记录加进快照草稿：
    /// 算哈希、对象不存在就写入。不改任何现有清单。
    /// </summary>
    internal SnapshotEntry AddExternalFile(string relPath, string tempFile, long size, long mtimeTicks)
    {
        var hash = ComputeSha256(tempFile);
        var compress = IsCompressible(relPath);
        PutObjectFromFile(tempFile, hash, compress);
        return new SnapshotEntry
        {
            Path = relPath, Hash = hash, Size = size,
            Compression = compress ? "deflate" : "raw", MtimeTicks = mtimeTicks
        };
    }

    internal void WriteImportedManifest(SnapshotManifest manifest)
    {
        if (string.IsNullOrEmpty(manifest.Id)) manifest.Id = NewSnapshotId(manifest.CreatedAt);
        WriteManifest(manifest);
    }
}
