using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FocusNote.Services;

/// <summary>
/// 点名名单（0.5.0）：存在库目录的 <c>roster.json</c> 里，和 <c>settings.json</c>、
/// 笔记数据放在一起 —— 老师的班级名单是资产，跟备份与还原一起走，不能丢在 %TEMP%。
///
/// 结构是「多班级 + 记住上次用的班」：一个老师带几个班是常态，来回切不该反复导入。
/// 名单只服务于点名，**不进笔记文档、不碰 fnote**，所以坏了也只是点名用不了。
/// </summary>
public static class RosterStore
{
    /// <summary>一个班：Id 用于切换与改名，Name 显示在浮层标题栏。</summary>
    public sealed class ClassRoster
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<string> Students { get; set; } = [];
    }

    private static string FilePath => Path.Combine(NoteLibrary.Current.RootDir, "roster.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        // 名单全是中文，默认编码器会写成 \uXXXX —— 出问题时连文件都没法看
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static List<ClassRoster> Classes { get; private set; } = [];

    public static string ActiveClassId { get; private set; } = "";

    /// <summary>当前班。没建过班时返回 null，调用方要给「还没有名单」的提示。</summary>
    public static ClassRoster? Active =>
        Classes.FirstOrDefault(c => c.Id == ActiveClassId) ?? Classes.FirstOrDefault();

    /// <summary>落盘的形状。字段名就是 json 键名，别随便改。</summary>
    private sealed class Data
    {
        public string ActiveClassId { get; set; } = "";
        public List<ClassRoster> Classes { get; set; } = [];
    }

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;

            var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath), JsonOpts);
            if (data?.Classes is null) return;

            Classes = [.. data.Classes
                .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                .Select(c => new ClassRoster
                {
                    Id = string.IsNullOrWhiteSpace(c.Id) ? NewId() : c.Id,
                    Name = c.Name.Trim(),
                    Students = [.. (c.Students ?? []).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0)]
                })];

            ActiveClassId = Classes.Any(c => c.Id == data.ActiveClassId)
                ? data.ActiveClassId
                : Classes.FirstOrDefault()?.Id ?? "";
        }
        catch
        {
            // 名单文件坏了就当没有名单，别影响启动（同 settings.json 的处理）
        }
    }

    public static ClassRoster AddClass(string name, IEnumerable<string> students)
    {
        var cls = new ClassRoster
        {
            Id = NewId(),
            Name = string.IsNullOrWhiteSpace(name) ? $"班级 {Classes.Count + 1}" : name.Trim(),
            Students = [.. students]
        };
        Classes.Add(cls);
        ActiveClassId = cls.Id;
        Save();
        return cls;
    }

    public static void RemoveClass(string id)
    {
        Classes.RemoveAll(c => c.Id == id);
        if (ActiveClassId == id) ActiveClassId = Classes.FirstOrDefault()?.Id ?? "";
        Save();
    }

    public static void RenameClass(string id, string name)
    {
        var cls = Classes.FirstOrDefault(c => c.Id == id);
        if (cls is null || string.IsNullOrWhiteSpace(name)) return;
        cls.Name = name.Trim();
        Save();
    }

    public static void SetStudents(string id, IEnumerable<string> students)
    {
        var cls = Classes.FirstOrDefault(c => c.Id == id);
        if (cls is null) return;
        cls.Students = [.. students];
        Save();
    }

    public static void SetActive(string id)
    {
        if (!Classes.Any(c => c.Id == id)) return;
        ActiveClassId = id;
        Save();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(NoteLibrary.Current.RootDir);
            var json = JsonSerializer.Serialize(new Data
            {
                ActiveClassId = ActiveClassId,
                Classes = Classes
            }, JsonOpts);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // 写不进去就只在本次会话生效
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..10];

    // 行首序号：`1.` `2、` `3)` `4．` `5:`，中间允许夹空格。
    // 从 Excel 复制一列名单基本都是「序号 + 名字」，不剥掉的话转盘上全是 "1.张三"。
    private static readonly Regex LeadingIndex = new(@"^\s*\d{1,3}\s*[.、．)）:：,，]?\s*", RegexOptions.Compiled);

    // 名字两侧可能粘着的东西：引号、括号、书名号、零宽字符
    private static readonly Regex TrimWrapping = new(@"^[\s""'“”‘’()（）【】\[\]·•*]+|[\s""'“”‘’()（）【】\[\]·•*]+$", RegexOptions.Compiled);

    /// <summary>
    /// 把一段粘贴文本切成姓名列表（导入的唯一入口，对话框和自检都走这里）。
    ///
    /// 规则：
    ///  · 先按换行 / 逗号 / 顿号 / 分号 / Tab 切（这些都是「一定是分隔符」的）；
    ///  · 切完只有一段、且里面有空格时，再按空格切 —— 「张三 李四 王五」是常见粘贴形态，
    ///    但中文姓名本身极少带空格，所以只在没有别的分隔符时才这么激进，避免把
    ///    「张 三」这种手误拆成两个人；
    ///  · 剥掉行首序号、两侧引号括号、零宽字符；
    ///  · 去空、去重（同班同名极罕见，重复行更常见 —— 宁可少一个人也不要转盘上出现两次）。
    /// </summary>
    public static List<string> ParseNames(string? raw)
    {
        var outp = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return outp;

        var chunks = raw.Split(
            ['\r', '\n', ',', '，', '、', ';', '；', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // 只有一整段却含空格：多半是「空格分隔的一行名单」
        if (chunks.Length == 1 && chunks[0].Contains(' '))
        {
            chunks = chunks[0].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in chunks)
        {
            var name = TrimWrapping.Replace(LeadingIndex.Replace(chunk, ""), "").Trim();
            if (name.Length == 0) continue;

            // 明显不是姓名（比如贴进来一整段说明文字）的行：留个上限，别把两页文档塞进转盘
            if (name.Length > 16) continue;

            if (seen.Add(name)) outp.Add(name);
        }

        return outp;
    }
}
