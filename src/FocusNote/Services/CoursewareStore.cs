using System.Text.Json;

namespace FocusNote.Services;

/// <summary>
/// HTML 课件板块（0.9.126）里的一条课件记录。
///
/// <para>课件是用户自己用 AI 生成 / 下载的 .html 文件，**不复制进笔记库**——
/// 它们常常是一整个文件夹（html + js + 图片 + 音频），复制一份既占地方，
/// 改了源文件这边也拿不到新版。这里只存绝对路径，播的时候直接把该文件所在的
/// 文件夹映射成虚拟网站，同目录里的相对资源天然能用。</para>
/// </summary>
internal sealed class CoursewareItem
{
    public string Id { get; set; } = "";

    /// <summary>列表里显示的名字。默认取文件名（去掉 .html），用户可以不管它。</summary>
    public string Title { get; set; } = "";

    /// <summary>html 文件的绝对路径。</summary>
    public string Path { get; set; } = "";

    public DateTime AddedAt { get; set; } = DateTime.Now;

    /// <summary>最近一次播放时间。列表按它倒序，最常用的课件自然浮到最上面。</summary>
    public DateTime? LastPlayedAt { get; set; }
}

/// <summary>
/// <c>library/courseware/index.json</c> 的读写。
///
/// <para>和 <see cref="AnalysisPaperStore"/> 一样：整个列表一次读进内存、改动整体重写。
/// 几十条记录也就几 KB，比维护增量索引省事，也不会出现「列表里有、文件没了」的半截状态
/// ——文件被删/被移走的记录在卡片上会标成「文件不在了」，由用户决定移除还是重新添加。</para>
/// </summary>
internal static class CoursewareStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static List<CoursewareItem>? _items;

    private static string Dir => Path.Combine(NoteLibrary.Current.RootDir, "courseware");
    private static string IndexPath => Path.Combine(Dir, "index.json");

    /// <summary>还原备份/设置变化后丢掉内存缓存，下次访问重新读 index.json。</summary>
    public static void Invalidate() => _items = null;

    /// <summary>全部课件，最近播放的在前；没播过的按添加时间倒序。</summary>
    public static IReadOnlyList<CoursewareItem> All
    {
        get
        {
            EnsureLoaded();
            return _items!;
        }
    }

    public static CoursewareItem? Find(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return All.FirstOrDefault(i => i.Id == id);
    }

    public static bool Exists(CoursewareItem item) =>
        !string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path);

    /// <summary>
    /// 添加一个 html 文件。同一个路径已经存在时只更新标题并返回老记录，
    /// 不会在列表里出现两张一模一样的卡片。
    /// </summary>
    public static CoursewareItem Add(string path, string? title = null)
    {
        EnsureLoaded();

        var full = SafeFullPath(path);
        var exist = _items!.FirstOrDefault(i =>
            string.Equals(SafeFullPath(i.Path), full, StringComparison.OrdinalIgnoreCase));

        if (exist is not null)
        {
            if (!string.IsNullOrWhiteSpace(title)) exist.Title = title.Trim();
            Touch(exist);
            return exist;
        }

        var item = new CoursewareItem
        {
            Id = "cw" + Guid.NewGuid().ToString("N")[..10],
            Title = string.IsNullOrWhiteSpace(title) ? TitleFromPath(full) : title.Trim(),
            Path = full,
            AddedAt = DateTime.Now
        };

        _items.Add(item);
        SortAndSave();
        return item;
    }

    public static void Remove(string id)
    {
        EnsureLoaded();
        if (_items!.RemoveAll(i => i.Id == id) > 0) SortAndSave();
    }

    /// <summary>播放一次：记时间，顺便让列表顺序跟着变（下次打开就在最前面）。</summary>
    public static void Touch(CoursewareItem item)
    {
        EnsureLoaded();
        item.LastPlayedAt = DateTime.Now;
        SortAndSave();
    }

    /// <summary>文件名去掉扩展名，作为默认标题。</summary>
    public static string TitleFromPath(string path)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(path);
            return string.IsNullOrWhiteSpace(name) ? "未命名课件" : name;
        }
        catch
        {
            return "未命名课件";
        }
    }

    public static string? FolderOf(CoursewareItem item)
    {
        try
        {
            return Path.GetDirectoryName(item.Path);
        }
        catch
        {
            return null;
        }
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path ?? ""; }
    }

    private static void SortAndSave()
    {
        _items!.Sort((a, b) =>
        {
            var ta = a.LastPlayedAt ?? a.AddedAt;
            var tb = b.LastPlayedAt ?? b.AddedAt;
            return tb.CompareTo(ta);
        });
        Save();
    }

    private static void EnsureLoaded()
    {
        if (_items is not null) return;

        try
        {
            if (File.Exists(IndexPath))
            {
                var list = JsonSerializer.Deserialize<List<CoursewareItem>>(File.ReadAllText(IndexPath));
                if (list is not null)
                {
                    _items = list
                        .Where(i => !string.IsNullOrWhiteSpace(i.Path))
                        .Select(i =>
                        {
                            if (string.IsNullOrWhiteSpace(i.Id)) i.Id = "cw" + Guid.NewGuid().ToString("N")[..10];
                            if (string.IsNullOrWhiteSpace(i.Title)) i.Title = TitleFromPath(i.Path);
                            return i;
                        })
                        .ToList();
                }
            }
        }
        catch
        {
            // 索引坏了就当空列表，别让首页打不开
        }

        _items ??= [];
        _items.Sort((a, b) =>
        {
            var ta = a.LastPlayedAt ?? a.AddedAt;
            var tb = b.LastPlayedAt ?? b.AddedAt;
            return tb.CompareTo(ta);
        });
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(_items ?? [], Json);
            var temp = IndexPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, IndexPath, overwrite: true);
        }
        catch
        {
            // 落盘失败只影响下次启动的顺序，不该打断播放
        }
    }
}
