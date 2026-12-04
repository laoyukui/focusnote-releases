using System;
using System.IO;

namespace FocusNote.Services;

/// <summary>
/// 商店版（MSIX 打包）数据迁移向导的底层逻辑。
///
/// 背景：MSIX 会把 Environment.GetFolderPath(LocalApplicationData) 重定向到包容器内
/// （%LOCALAPPDATA%\Packages\&lt;包名&gt;\LocalCache\Local），与裸 exe / Inno Setup 安装包
/// 用的 %LOCALAPPDATA%\FocusNote\library 物理隔离。不处理的话，老用户装了商店版会看到一个空库。
///
/// 策略（用户已拍板：隔离 + 首启迁移向导）：
/// - 老库位置硬编码，不经过 GetFolderPath（那样在 MSIX 下会拿到容器路径，永远找不到老库）。
/// - 仅当「当前库 ≠ 老目录」且「老库有数据」且「尚未导入过」时，首启弹窗询问导入。
/// - 导入 = 把老库的笔记/试卷/图片 + 索引整目录复制进当前（容器）库，然后标记已导入，避免每次启动都问。
/// </summary>
internal static class LibraryMigration
{
    /// <summary>裸 exe / Inno Setup 版的固定库位置（不经 MSIX 虚拟化）。</summary>
    private static string LegacyDir()
    {
        var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(la, "FocusNote", "library");
    }

    private static bool SameDir(string a, string b)
    {
        return string.Equals(
            a.TrimEnd('\\', '/'),
            b.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>当前是否处于 MSIX 容器（即库被虚拟化到容器里，而非直接指向老目录）。</summary>
    public static bool IsVirtualized => !SameDir(NoteLibrary.Current.RootDir, LegacyDir());

    /// <summary>老库目录下是否真的有数据（索引或任何笔记）。</summary>
    private static bool LegacyHasData(string legacy)
    {
        if (!Directory.Exists(legacy)) return false;
        if (File.Exists(Path.Combine(legacy, "index.json"))) return true;
        var notes = Path.Combine(legacy, "notes");
        return Directory.Exists(notes) && Directory.GetFileSystemEntries(notes).Length > 0;
    }

    /// <summary>当前（容器）库是否还是空的（没索引也没任何笔记）。空才值得提示导入。</summary>
    private static bool CurrentEmpty(string current)
    {
        if (File.Exists(Path.Combine(current, "index.json"))) return false;
        var notes = Path.Combine(current, "notes");
        return !Directory.Exists(notes) || Directory.GetFileSystemEntries(notes).Length == 0;
    }

    /// <summary>是否应该在首启弹窗询问导入。已导入过 / 没老数据 / 当前就直接指向老目录 → false。</summary>
    public static bool NeedsPrompt()
    {
        try
        {
            if (AppSettings.LegacyImportDone) return false;
            if (!IsVirtualized) return false;            // 当前直接指向老目录（裸 exe），无需迁移
            if (!CurrentEmpty(NoteLibrary.Current.RootDir)) return false; // 当前库已有数据（已在商店版用过），不再导入
            return LegacyHasData(LegacyDir());
        }
        catch (Exception ex)
        {
            InkProbe.Log("MIGRATE needs-prompt check failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 把老库内容复制进当前（容器）库。返回复制的笔记/试卷数量与总字节数，便于弹窗汇报。
    /// 已存在的同名文件会被覆盖（容器是空的，正常情况下不会冲突）。
    /// </summary>
    public static (int notes, int pdfs, long bytes) Import()
    {
        var legacy = LegacyDir();
        var current = NoteLibrary.Current.RootDir;
        long totalBytes = 0;
        int noteCount = 0;
        int pdfCount = 0;

        CopyIfExists(Path.Combine(legacy, "index.json"), Path.Combine(current, "index.json"), ref totalBytes);
        CopyIfExists(Path.Combine(legacy, "folders.json"), Path.Combine(current, "folders.json"), ref totalBytes);
        noteCount = CopyDirIfExists(Path.Combine(legacy, "notes"), Path.Combine(current, "notes"), ref totalBytes);
        pdfCount += CopyDirIfExists(Path.Combine(legacy, "pdfs"), Path.Combine(current, "pdfs"), ref totalBytes);
        pdfCount += CopyDirIfExists(Path.Combine(legacy, "exampdfs"), Path.Combine(current, "exampdfs"), ref totalBytes);
        CopyDirIfExists(Path.Combine(legacy, "images"), Path.Combine(current, "images"), ref totalBytes);

        AppSettings.SetLegacyImportDone(true);
        InkProbe.Log($"MIGRATE done notes={noteCount} pdfs={pdfCount} bytes={totalBytes}");
        return (noteCount, pdfCount, totalBytes);
    }

    private static void CopyIfExists(string src, string dst, ref long bytes)
    {
        if (!File.Exists(src)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(src, dst, overwrite: true);
        bytes += new FileInfo(dst).Length;
    }

    private static int CopyDirIfExists(string src, string dst, ref long bytes)
    {
        if (!Directory.Exists(src)) return 0;
        Directory.CreateDirectory(dst);
        int count = 0;
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
            bytes += new FileInfo(target).Length;
            count++;
        }
        return count;
    }
}
