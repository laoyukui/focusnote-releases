using System.IO.Compression;
using System.Text.Json;

namespace FocusNote.Services;

/// <summary>
/// 旧版整包（<c>focusnote-backup-*.zip</c>）的兼容层：
/// 列出照旧、整库还原照旧（走 <see cref="BackupService"/>），
/// 另外能把一个旧包「导入到新备份库」变成一份新快照，之后享受去重 / 单本还原 / 校验。
/// </summary>
public static class LegacyZip
{
    /// <summary>旧包可能出现的位置：当前位置、当前位置\自动备份、本机旧目录、本机旧目录\自动备份。</summary>
    public static List<string> CandidateDirs(string currentDir, string legacyLocalDir)
    {
        var dirs = new List<string>();
        void Add(string? d)
        {
            if (string.IsNullOrWhiteSpace(d)) return;
            if (dirs.Any(x => BackupService.SameDir(x, d))) return;
            dirs.Add(d);
        }

        if (!string.IsNullOrWhiteSpace(currentDir))
        {
            Add(currentDir);
            Add(Path.Combine(currentDir, "自动备份"));
        }
        if (!string.IsNullOrWhiteSpace(legacyLocalDir))
        {
            Add(legacyLocalDir);
            Add(Path.Combine(legacyLocalDir, "自动备份"));
        }
        return dirs;
    }

    /// <summary>列出全部旧版整包，新的在前。</summary>
    public static List<BackupInfo> List(string currentDir, string legacyLocalDir) =>
        BackupService.List(CandidateDirs(currentDir, legacyLocalDir));

    /// <summary>
    /// 把一个旧 zip 导入成备份库的一份新快照。
    /// <para>
    /// 包里 <c>settings.json</c>（本机偏好，还原本来就不覆盖）与 <c>manifest.json</c> 跳过；
    /// 其余文件按原相对路径变成对象 + 清单条目。导入后的快照是「手动」性质，永久保留。
    /// </para>
    /// </summary>
    public static SnapshotManifest Import(BackupStore store, string zipPath)
    {
        if (!File.Exists(zipPath)) throw new FileNotFoundException("找不到这个备份包", zipPath);

        var tmpDir = Path.Combine(store.TmpDir, "import-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);

        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entries = new List<SnapshotEntry>();
            var hasExam = false;
            var hasPdf = false;

            foreach (var ze in zip.Entries)
            {
                var name = ze.FullName.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(name) || name.EndsWith("/", StringComparison.Ordinal)) continue;
                if (name is "manifest.json" or "settings.json") continue;
                if (name.Contains("..", StringComparison.Ordinal)) continue;

                // 目录穿越防御：只认库内相对路径
                if (Path.IsPathRooted(name)) continue;

                var tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
                try
                {
                    using (var input = ze.Open())
                    using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        input.CopyTo(output, 1 << 20);
                    }

                    var size = new FileInfo(tmp).Length;
                    var mtime = ze.LastWriteTime.UtcDateTime.Ticks;
                    entries.Add(store.AddExternalFile(name, tmp, size, mtime));
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }

                if (name.StartsWith("exampdfs/", StringComparison.OrdinalIgnoreCase)) hasExam = true;
                if (name.StartsWith("pdfs/", StringComparison.OrdinalIgnoreCase)) hasPdf = true;
            }

            entries.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));

            var scopeParts = new List<string> { "notes", "images", "json", "analysispdfs" };
            if (hasExam) scopeParts.Add("exampdfs");
            if (hasPdf) scopeParts.Add("pdfs");

            var prev = store.Latest();
            var manifest = new SnapshotManifest
            {
                Format = BackupStore.Format,
                CreatedAt = DateTimeOffset.Now,
                Device = BackupStore.DeviceId,
                Trigger = "import",
                AppVersion = typeof(LegacyZip).Assembly.GetName().Version?.ToString() ?? "",
                Parent = prev?.Id ?? "",
                Scope = string.Join(",", scopeParts),
                Engine = "legacy-import",
                Entries = entries
            };

            store.WriteImportedManifest(manifest);
            return manifest;
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    /// <summary>读旧包 manifest 里的创建时间（只给界面显示用，读不到返回 null）。</summary>
    public static DateTimeOffset? ReadCreatedAt(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var e = zip.GetEntry("manifest.json");
            if (e is null) return null;
            using var r = new StreamReader(e.Open());
            using var doc = JsonDocument.Parse(r.ReadToEnd());
            if (doc.RootElement.TryGetProperty("CreatedAt", out var v) && v.TryGetDateTimeOffset(out var dt))
                return dt;
        }
        catch { }
        return null;
    }
}
