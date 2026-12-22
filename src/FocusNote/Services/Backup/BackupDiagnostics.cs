using System.Security.Cryptography;
using System.Text;

namespace FocusNote.Services;

/// <summary>
/// 备份新引擎的自检探针（全部在临时目录里跑，不碰用户真实库 / 真实备份）：
/// <c>--timeline-probe</c>、<c>--repo-probe</c>、<c>--restore-probe2</c>。
/// 每行日志带 PASS/FAIL，方便直接 grep。
/// </summary>
public static class BackupDiagnostics
{
    // ==================== 造一个假库 ====================

    internal static void CreateFakeLibrary(string libRoot, bool withPdf = true)
    {
        Directory.CreateDirectory(Path.Combine(libRoot, "notes"));
        Directory.CreateDirectory(Path.Combine(libRoot, "images", "note1"));
        Directory.CreateDirectory(Path.Combine(libRoot, "pdfs"));
        Directory.CreateDirectory(Path.Combine(libRoot, "exampdfs"));
        Directory.CreateDirectory(Path.Combine(libRoot, "thumbs"));
        Directory.CreateDirectory(Path.Combine(libRoot, "exam-analysis"));
        Directory.CreateDirectory(Path.Combine(libRoot, "analysis", "pdfs"));
        Directory.CreateDirectory(Path.Combine(libRoot, "courseware"));

        var stamp = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(libRoot, "notes", "note1.fnote"), NoteBody("note1-v1"));
        File.WriteAllText(Path.Combine(libRoot, "notes", "note2.fnote"), NoteBody("note2-v1"));
        File.WriteAllText(Path.Combine(libRoot, "notes", "pdfnote.fnote"), NoteBody("pdfnote-v1"));
        File.WriteAllBytes(Path.Combine(libRoot, "images", "note1", "pic1.png"), [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(libRoot, "exampdfs", "exam1.pdf"), Encoding.UTF8.GetBytes("%PDF-1.4 exam fake"));
        File.WriteAllBytes(Path.Combine(libRoot, "analysis", "pdfs", "p1.pdf"), Encoding.UTF8.GetBytes("%PDF-1.4 analysis fake"));
        if (withPdf) File.WriteAllBytes(Path.Combine(libRoot, "pdfs", "pdf1.pdf"), Encoding.UTF8.GetBytes("%PDF-1.4 pdf fake"));
        File.WriteAllText(Path.Combine(libRoot, "exam-analysis", "r1.json"), "{\"ok\":true}");
        File.WriteAllText(Path.Combine(libRoot, "courseware", "index.json"), "[]");

        File.WriteAllText(Path.Combine(libRoot, "index.json"),
            """
            [
              {"Id":"note1","Title":"物理笔记一","Kind":0,"PdfFile":null,"ThumbFile":"thumbs/note1.png","CoverId":-1,"IsExam":false,"Folder":"","Tags":["力学"],"CreatedAt":"2026-12-20T10:00:00+08:00","UpdatedAt":"2026-12-20T10:00:00+08:00","PageCount":2,"LastPage":0,"Paper":"grid","Trashed":false},
              {"Id":"note2","Title":"物理笔记二","Kind":0,"PdfFile":null,"ThumbFile":null,"CoverId":-1,"IsExam":false,"Folder":"","Tags":[],"CreatedAt":"2026-12-20T10:00:00+08:00","UpdatedAt":"2026-12-20T10:00:00+08:00","PageCount":1,"LastPage":0,"Paper":"grid","Trashed":false},
              {"Id":"pdfnote","Title":"欧姆定律","Kind":1,"PdfFile":"pdfs/pdf1.pdf","ThumbFile":null,"CoverId":-1,"IsExam":false,"Folder":"","Tags":[],"CreatedAt":"2026-12-20T10:00:00+08:00","UpdatedAt":"2026-12-20T10:00:00+08:00","PageCount":3,"LastPage":0,"Paper":"grid","Trashed":false}
            ]
            """);
        File.WriteAllText(Path.Combine(libRoot, "folders.json"), "[\"物理\"]");
        File.WriteAllText(Path.Combine(libRoot, "folder-colors.json"), "{}");
        File.WriteAllText(Path.Combine(libRoot, "exams.json"), "{}");
        File.WriteAllText(Path.Combine(libRoot, "roster.json"), "{}");
        File.WriteAllText(Path.Combine(libRoot, "personal-glyphs.json"), "{}");
        File.WriteAllText(Path.Combine(libRoot, "analysis", "papers.json"), "[]");
        File.WriteAllText(Path.Combine(libRoot, ".folder-order-v1250"), "1");

        // 不该进快照的东西
        File.WriteAllText(Path.Combine(libRoot, "settings.json"), "{\"Theme\":\"System\"}");
        File.WriteAllBytes(Path.Combine(libRoot, "ai-key.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(libRoot, "thumbs", "note1.png"), [9, 9, 9]);

        foreach (var f in Directory.GetFiles(libRoot, "*", SearchOption.AllDirectories))
            try { File.SetLastWriteTimeUtc(f, stamp); } catch { }
    }

    private static string NoteBody(string tag)
    {
        var sb = new StringBuilder();
        sb.Append(tag).Append('\n');
        for (var i = 0; i < 200; i++) sb.Append("stroke layer ").Append(i).Append(" ink points 1.0 2.0 3.0\n");
        return sb.ToString();
    }

    private static string Sha256OfFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string MakeTempRoot(string tag)
    {
        var root = Path.Combine(Path.GetTempPath(), $"focusnote-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    // ==================== --timeline-probe ====================

    public static async Task<List<string>> TimelineProbeAsync()
    {
        var log = new List<string>();
        var root = MakeTempRoot("timeline-probe");
        var pass = true;

        void Check(string name, bool ok, string detail = "")
        {
            if (!ok) pass = false;
            log.Add($"TIMELINE-PROBE {name} {(ok ? "PASS" : "FAIL")}{(detail.Length > 0 ? " " + detail : "")}");
        }

        try
        {
            var lib = Path.Combine(root, "lib");
            var timeline = Path.Combine(root, "timeline");
            CreateFakeLibrary(lib);

            await Task.Run(() =>
            {
                var store = BackupStore.Open(timeline, createIfMissing: true)!;
                Check("open", store is not null && File.Exists(store.RepoFile));

                // 1) 第一份快照：范围必须只含笔记 + 图片 + 小 JSON
                var s1 = store.CreateSnapshot(lib, BackupScope.Timeline, "auto");
                var paths = s1.Entries.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Check("scope-has-notes", paths.Contains("notes/note1.fnote") && paths.Contains("images/note1/pic1.png"));
                Check("scope-has-json", paths.Contains("index.json") && paths.Contains("folders.json") && paths.Contains("exam-analysis/r1.json"));
                Check("scope-no-settings", !paths.Contains("settings.json") && !paths.Contains("ai-key.bin"));
                Check("scope-no-thumbs", !paths.Any(p => p.StartsWith("thumbs/")));
                Check("scope-no-pdfs", !paths.Any(p => p.StartsWith("pdfs/") || p.StartsWith("exampdfs/")));
                log.Add($"TIMELINE-PROBE objects-after-s1={store.DiskUsageBytes()} entries={s1.Entries.Count}");

                // 2) 改一本 → 第二份快照：父指针指向第一份，只新增一个对象左右
                var note1 = Path.Combine(lib, "notes", "note1.fnote");
                var v1 = File.ReadAllBytes(note1);
                var bytesBefore = store.DiskUsageBytes();
                var v2 = Encoding.UTF8.GetBytes(NoteBody("note1-v2"));
                File.WriteAllBytes(note1, v2);
                File.SetLastWriteTimeUtc(note1, DateTime.UtcNow.AddSeconds(5));

                var s2 = store.CreateSnapshot(lib, BackupScope.Timeline, "auto");
                var bytesAfter = store.DiskUsageBytes();
                Check("parent-link", s2.Parent == s1.Id);
                Check("incremental-cost", bytesAfter - bytesBefore < v2.Length, $"delta={bytesAfter - bytesBefore} raw={v2.Length}");
                Check("list-count", store.List().Count == 2);

                // 3) 单本还原：把 note1 还原到第一份
                var rep = store.Restore(lib, s1.Id, new RestoreSelection { NoteIds = ["note1"] });
                Check("single-restore-bytes", File.ReadAllBytes(note1).SequenceEqual(v1));
                Check("single-restore-count", rep.NotesRestored == 1 && rep.ImagesRestored == 1);
                Check("single-restore-untouched", File.ReadAllText(Path.Combine(lib, "notes", "note2.fnote")) == NoteBody("note2-v1"));

                // 再把 note1 还原到第二份（改回来的能力）
                store.Restore(lib, s2.Id, new RestoreSelection { NoteIds = ["note1"] });
                Check("single-restore-forward", File.ReadAllBytes(note1).SequenceEqual(v2));

                // 4) 校验
                var vr = store.Verify(s1.Id);
                Check("verify-ok", vr.Ok && vr.Entries > 0, vr.Summary);

                // 5) 删旧清单 + GC：只删没被引用的对象，留下的仍能校验通过
                var usageBeforePrune = store.DiskUsageBytes();
                store.PruneSnapshots(m => m.Id == s1.Id);
                var gc = store.CollectGarbage(DateTime.UtcNow.AddHours(2));
                Check("prune-gc", store.List().Count == 1 && gc.Count >= 1 && store.DiskUsageBytes() < usageBeforePrune,
                    $"gc={gc.Count} freed={gc.Bytes}");
                Check("verify-after-gc", store.Verify(s1.Id).Ok);
            });

            log.Add("TIMELINE-PROBE result=" + (pass ? "PASS" : "FAIL"));
        }
        catch (Exception ex)
        {
            log.Add("TIMELINE-PROBE exception " + ex);
            log.Add("TIMELINE-PROBE result=FAIL");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }

        return log;
    }

    // ==================== --repo-probe ====================

    public static async Task<List<string>> RepoProbeAsync()
    {
        var log = new List<string>();
        var root = MakeTempRoot("repo-probe");
        var pass = true;

        void Check(string name, bool ok, string detail = "")
        {
            if (!ok) pass = false;
            log.Add($"REPO-PROBE {name} {(ok ? "PASS" : "FAIL")}{(detail.Length > 0 ? " " + detail : "")}");
        }

        try
        {
            var lib = Path.Combine(root, "lib");
            var repo = Path.Combine(root, "repo");
            CreateFakeLibrary(lib);

            await Task.Run(() =>
            {
                var store = BackupStore.Open(repo, createIfMissing: true)!;

                // 1) 含 PDF 的快照：PDF / 试卷原件都进对象库
                var s1 = store.CreateSnapshot(lib, BackupScope.Repo(true), "auto");
                var p1 = s1.Entries.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Check("scope-pdfs", p1.Contains("pdfs/pdf1.pdf") && p1.Contains("exampdfs/exam1.pdf"));
                Check("scope-no-settings", !p1.Contains("settings.json") && !p1.Any(p => p.StartsWith("thumbs/")));

                var pdfEntry1 = s1.Entries.First(e => e.Path == "pdfs/pdf1.pdf");
                Check("pdf-raw", pdfEntry1.Compression == "raw");

                // 2) 改一本笔记 → 增量：PDF 不重写、只多一个对象（加 / 改 index 不会变）
                var objects1 = Directory.GetFiles(store.ObjectsDir, "*", SearchOption.AllDirectories).Length;
                var note1 = Path.Combine(lib, "notes", "note1.fnote");
                File.WriteAllBytes(note1, Encoding.UTF8.GetBytes(NoteBody("note1-v2")));
                File.SetLastWriteTimeUtc(note1, DateTime.UtcNow.AddSeconds(5));

                var s2 = store.CreateSnapshot(lib, BackupScope.Repo(true), "auto");
                var objects2 = Directory.GetFiles(store.ObjectsDir, "*", SearchOption.AllDirectories).Length;
                var pdfEntry2 = s2.Entries.First(e => e.Path == "pdfs/pdf1.pdf");
                Check("incremental-objects", objects2 - objects1 == 1, $"new={objects2 - objects1}");
                Check("pdf-reused", pdfEntry2.Hash == pdfEntry1.Hash && pdfEntry2.MtimeTicks == pdfEntry1.MtimeTicks);
                Check("parent", s2.Parent == s1.Id);

                // 3) 保留策略：33 份自动 + 1 份手动 → 自动只留最近 30，手动永久
                for (var i = 0; i < 33; i++)
                    store.CreateSnapshot(lib, BackupScope.Repo(true), "auto");
                var manual = store.CreateSnapshot(lib, BackupScope.Repo(true), "manual");
                var left = BackupRepoService.ApplyRetention(store);
                var manifests = store.List();
                var autoCount = manifests.Count(m => !m.IsManual);
                var manualOk = manifests.Any(m => m.Id == manual.Id);
                Check("retention-manual-kept", manualOk);
                Check("retention-auto-30", autoCount == 30, $"auto={autoCount} total={manifests.Count}");

                // 4) 坏对象检出 + 删掉坏对象后可以重新写回
                var latest = store.List()[0];
                var e = latest.Entries.First(x => x.Path == "notes/note1.fnote");
                var obj = store.ObjectPath(e.Hash);
                File.WriteAllBytes(obj, [0, 0, 0, 0]);
                var bad = store.Verify(latest.Id);
                Check("corrupt-detected", !bad.Ok && bad.Corrupt.Contains("notes/note1.fnote"),
                    $"corrupt={bad.Corrupt.Count} missing={bad.Missing.Count}");
                File.Delete(obj);
                var healthy = store.CreateSnapshot(lib, BackupScope.Repo(true), "manual");
                Check("heal-resnapshot", store.Verify(healthy.Id).Ok && File.Exists(obj));
            });

            log.Add("REPO-PROBE result=" + (pass ? "PASS" : "FAIL"));
        }
        catch (Exception ex)
        {
            log.Add("REPO-PROBE exception " + ex);
            log.Add("REPO-PROBE result=FAIL");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }

        return log;
    }

    // ==================== --restore-probe2 ====================

    /// <summary>硬门禁：造库 → 备份 → 改删 → 清空库 → 整库还原 → 逐文件哈希一致。</summary>
    public static async Task<List<string>> RestoreProbe2Async()
    {
        var log = new List<string>();
        var root = MakeTempRoot("restore-probe2");
        var pass = true;

        void Check(string name, bool ok, string detail = "")
        {
            if (!ok) pass = false;
            log.Add($"RESTORE2-PROBE {name} {(ok ? "PASS" : "FAIL")}{(detail.Length > 0 ? " " + detail : "")}");
        }

        try
        {
            var lib = Path.Combine(root, "lib");
            var repo = Path.Combine(root, "repo");
            CreateFakeLibrary(lib);

            await Task.Run(() =>
            {
                var store = BackupStore.Open(repo, createIfMissing: true)!;
                var snap = store.CreateSnapshot(lib, BackupScope.Repo(true), "manual");
                var expected = snap.Entries.ToDictionary(e => e.Path, e => e.Hash, StringComparer.OrdinalIgnoreCase);

                // 改、删、增：模拟用户用了一阵子之后库已经面目全非
                var note1 = Path.Combine(lib, "notes", "note1.fnote");
                File.WriteAllText(note1, NoteBody("note1-changed"));
                File.SetLastWriteTimeUtc(note1, DateTime.UtcNow.AddSeconds(9));
                File.Delete(Path.Combine(lib, "notes", "note2.fnote"));
                File.WriteAllText(Path.Combine(lib, "notes", "note9.fnote"), NoteBody("note9-new"));
                File.WriteAllText(Path.Combine(lib, "notes", "note5.fnote"), NoteBody("note5-new"));
                Directory.CreateDirectory(Path.Combine(lib, "images", "note9"));
                File.WriteAllBytes(Path.Combine(lib, "images", "note9", "extra.png"), [1, 1, 1]);

                // 清空整个库（换机 / 重装后的空库）
                foreach (var d in Directory.GetDirectories(lib)) Directory.Delete(d, true);
                foreach (var f in Directory.GetFiles(lib)) File.Delete(f);

                var report = store.Restore(lib, snap.Id, new RestoreSelection { WholeLibrary = true });
                log.Add($"RESTORE2-PROBE restore notes={report.NotesRestored} images={report.ImagesRestored} files={report.FilesWritten}");

                var missing = 0;
                var mismatch = 0;
                foreach (var (rel, hash) in expected)
                {
                    var path = Path.Combine(lib, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(path)) { missing++; continue; }
                    if (!string.Equals(Sha256OfFile(path), hash, StringComparison.OrdinalIgnoreCase)) mismatch++;
                }
                Check("restore-all-exist", missing == 0, $"missing={missing}/{expected.Count}");
                Check("restore-all-hash", mismatch == 0, $"mismatch={mismatch}/{expected.Count}");

                // 快照里没有的笔记不能残留
                var noteFiles = Directory.GetFiles(Path.Combine(lib, "notes"), "*.fnote")
                    .Select(Path.GetFileName).OrderBy(x => x).ToList();
                Check("no-extra-notes", noteFiles.SequenceEqual(["note1.fnote", "note2.fnote", "pdfnote.fnote"]),
                    string.Join(",", noteFiles));

                // 不该被还原 / 不该存在的东西
                Check("settings-not-restored", !File.Exists(Path.Combine(lib, "settings.json")));
                Check("thumbs-not-restored", !File.Exists(Path.Combine(lib, "thumbs", "note1.png")));

                // 单本还原：改坏 note1，只还原它；note2 不动
                File.WriteAllText(note1, NoteBody("note1-broken"));
                var r2 = store.Restore(lib, snap.Id, new RestoreSelection { NoteIds = ["note1"] });
                Check("single-hash", string.Equals(Sha256OfFile(note1), expected["notes/note1.fnote"], StringComparison.OrdinalIgnoreCase)
                                     && r2.NotesRestored == 1);
                Check("single-others-untouched",
                    string.Equals(Sha256OfFile(Path.Combine(lib, "notes", "note2.fnote")), expected["notes/note2.fnote"], StringComparison.OrdinalIgnoreCase));

                var vr = store.Verify(snap.Id);
                Check("verify-after-restore", vr.Ok, vr.Summary);
            });

            log.Add("RESTORE2-PROBE result=" + (pass ? "PASS" : "FAIL"));
        }
        catch (Exception ex)
        {
            log.Add("RESTORE2-PROBE exception " + ex);
            log.Add("RESTORE2-PROBE result=FAIL");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }

        return log;
    }
}
