using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusNote.Services;

/// <summary>一道题的分析结果。字段和 AI 返回的 JSON 一一对应，见 AiClient.ExamAnalyzePrompt。</summary>
internal sealed class ExamQuestionAnalysis
{
    public string No { get; set; } = "";
    public int Page { get; set; } = 1;
    public string Type { get; set; } = "";
    public string Stem { get; set; } = "";
    public string StudentAnswer { get; set; } = "";
    public string CorrectAnswer { get; set; } = "";

    /// <summary>right / wrong / partial / blank / unclear。unclear 代表看不清，绝不猜。</summary>
    public string Verdict { get; set; } = "unclear";

    public double Score { get; set; }
    public double FullScore { get; set; }
    public List<string> Knowledge { get; set; } = [];
    public string ErrorType { get; set; } = "";

    /// <summary>
    /// 0.9.108：按用户给的《试卷分析模板》改成三段式（和模板里的【分析】【解答】【点评】一一对应）。
    /// Analysis＝考点和解题思路；Solution＝完整推导过程（选择题逐选项、计算题列式代数据）；
    /// Comment＝**针对这个学生实际写的答案**的具体点评（哪里对哪里错、怎么改）。
    /// Explanation 是旧版的一段式解析，保留兼容老报告，不新写。
    /// </summary>
    public string Analysis { get; set; } = "";
    public string Solution { get; set; } = "";
    public string Comment { get; set; } = "";
    public string Explanation { get; set; } = "";

    /// <summary>0~1。低于 0.6 的题界面上标「供参考」。</summary>
    public double Confidence { get; set; }

    [JsonIgnore]
    public string VerdictText => Verdict switch
    {
        "right" => "正确",
        "wrong" => "错误",
        "partial" => "部分正确",
        "blank" => "未作答",
        _ => "看不清"
    };
}

/// <summary>
/// 一份试卷的分析报告。**整份存一个 JSON 文件**（library/exam-analysis/&lt;paperId&gt;.json），
/// 不塞进 exams.json：报告正文可能几 KB~几十 KB，塞进索引会让每次开试卷库都去反序列化一堆用不上的字段。
/// exams.json 只靠文件存在与否显示「已分析」角标。
/// </summary>
internal sealed class ExamAnalysisReport
{
    public string Id { get; set; } = "";
    public string PaperId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subject { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    /// <summary>实际用的模型名，出问题时能看出是哪一档给的结论。</summary>
    public string Model { get; set; } = "";
    public int Pages { get; set; }
    public double TotalScore { get; set; }
    public double ObtainedScore { get; set; }

    /// <summary>总评（Markdown，可含 LaTeX）。</summary>
    public string Summary { get; set; } = "";
    public List<string> WeakPoints { get; set; } = [];
    public List<ExamQuestionAnalysis> Questions { get; set; } = [];

    /// <summary>用户手动改过的逐题文本：题号 → 覆写的 Markdown 片段。保留 AI 原值，不覆盖。</summary>
    public Dictionary<string, string> Edits { get; set; } = new();

    /// <summary>
    /// 0.9.101：这次没把整卷读完（输出被截断，或者某几批判分失败）。
    /// 题量大时这是常态，界面上必须明说，不然老师会以为卷面就这么多题。
    /// </summary>
    public bool Partial { get; set; }

    /// <summary>配合 <see cref="Partial"/> 的一句人话，直接显示在报告顶部。</summary>
    public string Note { get; set; } = "";

    [JsonIgnore]
    public string ScoreText => TotalScore > 0
        ? $"{ObtainedScore:G} / {TotalScore:G}"
        : "未给出满分";

    [JsonIgnore]
    public int WrongCount => Questions.Count(q => q.Verdict is "wrong" or "unclear" or "blank");
}

/// <summary>
/// 分析报告的本地读写 + AI JSON 解析 + Markdown 渲染。
///
/// <para>三个纯函数（ParseAiJson / ToMarkdown / SelfTest）不联网，自检直接验；
/// 真正的网络请求在 <see cref="AiClient.AnalyzeAsync"/>，两者刻意分开。</para>
/// </summary>
internal static class ExamAnalysisStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string Dir => Path.Combine(NoteLibrary.Current.RootDir, "exam-analysis");
    private static string FileOf(string paperId) => Path.Combine(Dir, paperId + ".json");

    public static bool Exists(string paperId) =>
        !string.IsNullOrWhiteSpace(paperId) && File.Exists(FileOf(paperId));

    public static ExamAnalysisReport? Load(string paperId)
    {
        if (!Exists(paperId)) return null;
        try
        {
            var r = JsonSerializer.Deserialize<ExamAnalysisReport>(
                File.ReadAllText(FileOf(paperId)), Json);
            return r?.PaperId == paperId ? r : null;
        }
        catch
        {
            // 报告坏了不该让试卷库打不开，当没有即可
            return null;
        }
    }

    /// <summary>
    /// 读出所有报告，按 PaperId 索引。分析台整屏重建时用；
    /// 单个文件坏掉就跳过，不能让一份烂 JSON 把整个板块打成空白。
    /// </summary>
    public static Dictionary<string, ExamAnalysisReport> LoadAll()
    {
        var map = new Dictionary<string, ExamAnalysisReport>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (!Directory.Exists(Dir)) return map;

            foreach (var file in Directory.GetFiles(Dir, "*.json"))
            {
                try
                {
                    var r = JsonSerializer.Deserialize<ExamAnalysisReport>(
                        File.ReadAllText(file), Json);
                    if (r is not null && !string.IsNullOrWhiteSpace(r.PaperId))
                        map[r.PaperId] = r;
                }
                catch { /* 单份坏文件跳过 */ }
            }
        }
        catch { /* 目录读不了就当没有 */ }

        return map;
    }

    /// <summary>
    /// 深拷贝一份报告，给「编辑报告」当草稿用：编辑过程中所有改动都落在副本上，
    /// 点「保存」才搬回原对象并写盘 —— 点「取消」时原报告一个字都不会变
    /// （逐题页每切一题就会把当前输入落下来，直接在原对象上改等于「取消也生效」）。
    /// </summary>
    public static ExamAnalysisReport Clone(ExamAnalysisReport report) =>
        JsonSerializer.Deserialize<ExamAnalysisReport>(
            JsonSerializer.Serialize(report, Json), Json) ?? new ExamAnalysisReport();

    public static void Save(ExamAnalysisReport report)
    {
        Directory.CreateDirectory(Dir);

        // 先写临时再换名：网盘同步器看到半个 JSON 会把它同步上去，下次启动就读坏了
        var path = FileOf(report.PaperId);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(report, Json), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    public static void Delete(string paperId)
    {
        try { if (File.Exists(FileOf(paperId))) File.Delete(FileOf(paperId)); }
        catch { /* 删不掉不阻断删试卷 */ }
    }

    /// <summary>
    /// 把 AI 返回的 JSON 解析成报告。容错三件事：```json 围栏、前后废话、字段名缺失。
    /// 任何一处读不出来都给默认值，绝不因为模型多写一句「好的」就整份报告报废。
    ///
    /// <para>0.9.100 起吃的是分析台自己的 <see cref="AnalysisPaper"/>（只有名字，没有科目），
    /// 所以科目优先用模型从题目里判断出来的那个。</para>
    /// </summary>
    public static ExamAnalysisReport ParseAiJson(
        string aiText, AnalysisPaper paper, int pages, string model)
    {
        var report = new ExamAnalysisReport
        {
            Id = "a" + Guid.NewGuid().ToString("N")[..10],
            PaperId = paper.Id,
            Title = paper.Title,
            Subject = paper.Subject,
            Model = model,
            Pages = pages
        };

        var body = ExtractJson(aiText);
        if (body is null) return report;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return report;

            // 导入时不再问科目，让模型自己认
            var guessed = Str(root, "subject", "科目");
            if (guessed.Length > 0) report.Subject = guessed;

            report.TotalScore = Num(root, "totalScore", "满分");
            report.ObtainedScore = Num(root, "obtainedScore", "得分", "score");
            report.Summary = Str(root, "summary", "总评");

            // 0.9.101：分析链路自己塞的「不完整」标记，不是模型给的
            if (root.TryGetProperty("partial", out var pv)
                && pv.ValueKind is JsonValueKind.True or JsonValueKind.String)
                report.Partial = pv.ValueKind != JsonValueKind.String || pv.GetString() != "false";
            report.Note = Str(root, "note", "说明");

            if (root.TryGetProperty("weakPoints", out var weak) && weak.ValueKind == JsonValueKind.Array)
                foreach (var item in weak.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) report.WeakPoints.Add(s.Trim());
                    }

            var arr = root.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array
                ? qs
                : default;

            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in arr.EnumerateArray())
                {
                    if (q.ValueKind != JsonValueKind.Object) continue;

                    var item = new ExamQuestionAnalysis
                    {
                        No = Str(q, "no", "题号", "number"),
                        Page = (int)Num(q, "page", "页码"),
                        Type = Str(q, "type", "题型"),
                        Stem = Str(q, "stem", "题目", "question"),
                        StudentAnswer = Str(q, "studentAnswer", "学生答案", "作答"),
                        CorrectAnswer = Str(q, "correctAnswer", "正确答案", "答案"),
                        Verdict = NormalizeVerdict(Str(q, "verdict", "判定", "result")),
                        Score = Num(q, "score", "得分"),
                        FullScore = Num(q, "fullScore", "满分", "分值"),
                        ErrorType = Str(q, "errorType", "错因"),
                        Analysis = Str(q, "analysis", "分析"),
                        Solution = Str(q, "solution", "解答"),
                        Comment = Str(q, "comment", "点评"),
                        Explanation = Str(q, "explanation", "解析"),
                        Confidence = Math.Clamp(Num(q, "confidence", "置信度"), 0, 1)
                    };

                    if (item.Page < 1) item.Page = 1;
                    if (string.IsNullOrWhiteSpace(item.No)) item.No = "?";
                    // AI 没给置信度时按「待核对」处理，界面上会提示
                    if (!Has(q, "confidence", "置信度")) item.Confidence = 0.5;

                    // 0.9.106：空白作答不许判对。
                    //
                    // 视觉模型偶尔把题目里印着的选项 / 数字 / 标准答案当成学生手写的抄进
                    // studentAnswer，判分模型再顺着它给 right —— 老师看到「明明没做却判对」
                    // 就整份报告都不信了。提示词已经收紧，但提示词管不住所有情况，
                    // 这里再加一道不依赖模型的硬闸：抄录的作答是空的，就一律按未作答处理，
                    // 不采纳模型给的判定和分数。只作用于 AI 结果落库；老师手动在「编辑」
                    // 里改的判定走 Save，不进这里。
                    if (string.IsNullOrWhiteSpace(item.StudentAnswer))
                    {
                        if (item.Verdict != "unclear") item.Verdict = "blank";
                        item.Score = 0;
                        if (item.ErrorType.Length == 0) item.ErrorType = "未作答";
                        // 未作答也要给完整解答和标准答案，方便老师对着讲；点评必须点明「没写」
                        if (string.IsNullOrWhiteSpace(item.Comment))
                            item.Comment = "这一题答题区是空白的，没有作答。对照上面的解答补做一遍，"
                                           + "重点看第一步从哪里入手。";
                        if (string.IsNullOrWhiteSpace(item.Explanation))
                            item.Explanation = "答题区空白，按未作答算 0 分。";
                    }
                    else if (item.Verdict == "blank")
                    {
                        // 判成「未作答」却又有作答内容：分数必清零，别让 0 分题的得分漏进总分
                        item.Score = 0;
                    }

                    var kn = q.TryGetProperty("knowledge", out var k) ? k
                           : q.TryGetProperty("知识点", out var k2) ? k2 : default;
                    if (kn.ValueKind == JsonValueKind.Array)
                        foreach (var kp in kn.EnumerateArray())
                            if (kp.ValueKind == JsonValueKind.String)
                            {
                                var s = kp.GetString();
                                if (!string.IsNullOrWhiteSpace(s)) item.Knowledge.Add(s.Trim());
                            }

                    report.Questions.Add(item);
                }
            }
        }
        catch
        {
            // JSON 结构再乱也保住已解析的部分，让用户至少能看到「这份分析不完整」
        }

        // 总分以逐题相加为准：模型给的 totalScore 经常和逐题对不上（题一多必然算错），
        // 得分卡写 100 分、下面十几道题加起来 92 分，老师一眼就不会再信这份报告。
        // 逐题一分没标（全是 0）时才退回模型给的总分。
        var sumFull = report.Questions.Sum(q => q.FullScore);
        var sumGot = report.Questions.Sum(q => q.Score);
        if (sumFull > 0) report.TotalScore = sumFull;
        if (sumGot > 0) report.ObtainedScore = sumGot;

        return report;
    }

    /// <summary>把报告拼成 Markdown，交给 AiAnswerHtml.Build + KaTeX 渲染。</summary>
    public static string ToMarkdown(ExamAnalysisReport r, bool includeEdits = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 试卷分析 · {r.Title}");
        sb.AppendLine();
        sb.AppendLine($"**得分：{r.ScoreText}** · {r.Questions.Count} 题 · {r.Pages} 页 · {r.Subject}");
        sb.AppendLine();

        if (r.Partial && !string.IsNullOrWhiteSpace(r.Note))
        {
            sb.AppendLine($"> ⚠ {r.Note}");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(r.Summary))
        {
            sb.AppendLine("## 总评");
            sb.AppendLine(r.Summary.Trim());
            sb.AppendLine();
        }

        if (r.WeakPoints.Count > 0)
        {
            sb.AppendLine("## 薄弱知识点");
            foreach (var w in r.WeakPoints) sb.AppendLine($"- {w}");
            sb.AppendLine();
        }

        if (r.Questions.Count == 0)
        {
            sb.AppendLine("> 没能从图片里读出题目。可能是照片太糊或页面空白，请重拍后再试。");
            return sb.ToString();
        }

        sb.AppendLine("## 逐题分析");
        foreach (var q in r.Questions)
        {
            sb.AppendLine($"### 第 {q.No} 题 · 第 {q.Page} 页" +
                          (string.IsNullOrWhiteSpace(q.Type) ? "" : $" · {q.Type}") +
                          $" · {q.VerdictText}" +
                          (q.FullScore > 0 ? $"　{q.Score:G}/{q.FullScore:G} 分" : ""));

            if (q.Confidence < 0.6) sb.AppendLine("> 置信度较低，请对照原卷核对。");
            if (!string.IsNullOrWhiteSpace(q.Stem)) sb.AppendLine($"**题目**：{q.Stem}");
            if (!string.IsNullOrWhiteSpace(q.StudentAnswer)) sb.AppendLine($"**你的作答**：{q.StudentAnswer}");
            if (!string.IsNullOrWhiteSpace(q.CorrectAnswer)) sb.AppendLine($"**参考答案**：{q.CorrectAnswer}");
            if (q.Knowledge.Count > 0) sb.AppendLine($"**知识点**：{string.Join("、", q.Knowledge)}");
            if (!string.IsNullOrWhiteSpace(q.ErrorType)) sb.AppendLine($"**错因**：{q.ErrorType}");
            // 0.9.108：按模板三段式呈现；老报告只有 Explanation，继续保留那一段
            if (!string.IsNullOrWhiteSpace(q.Analysis)) sb.AppendLine($"**分析**：{q.Analysis}");
            if (!string.IsNullOrWhiteSpace(q.Solution)) sb.AppendLine($"**解答**：{q.Solution}");
            if (!string.IsNullOrWhiteSpace(q.Comment)) sb.AppendLine($"**点评**：{q.Comment}");
            if (!string.IsNullOrWhiteSpace(q.Explanation)) sb.AppendLine($"**解析**：{q.Explanation}");

            // 人工改过的题优先显示改后的文本，AI 原值还留在 JSON 里
            if (includeEdits && r.Edits.TryGetValue(q.No, out var edit) && !string.IsNullOrWhiteSpace(edit))
                sb.AppendLine($"**我的备注**：{edit}");

            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine("*AI 分析仅供参考，判分和知识点请老师复核。*");
        return sb.ToString();
    }

    // ==================== 小工具 ====================

    private static string NormalizeVerdict(string s) => s.Trim().ToLowerInvariant() switch
    {
        "正确" or "对" or "right" or "correct" => "right",
        "错误" or "错" or "wrong" => "wrong",
        "部分正确" or "半对" or "partial" => "partial",
        "未作答" or "空白" or "没做" or "blank" or "empty" => "blank",
        _ => "unclear"
    };

    /// <summary>从模型返回里抠出最外层 JSON：容忍 ```json 围栏和「好的，结果如下：」这类前缀。</summary>
    private static string? ExtractJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        return text[start..(end + 1)];
    }

    private static bool Has(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
            if (obj.TryGetProperty(n, out _)) return true;
        return false;
    }

    private static string Str(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (!obj.TryGetProperty(n, out var v)) continue;
            var s = v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
        }
        return "";
    }

    private static double Num(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (!obj.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
            if (v.ValueKind == JsonValueKind.String
                && double.TryParse(v.GetString(), out var ds)) return ds;
        }
        return 0;
    }

    internal static string SelfTest()
    {
        var tempPaper = new AnalysisPaper
        {
            Id = "pa" + Guid.NewGuid().ToString("N")[..8],
            Title = "自检试卷",
            Subject = ""
        };

        // 带围栏 + 中文字段名 + 缺字段：三种最容易让解析崩的形态一起验
        var fake = """
            好的，分析结果如下：
            ```json
            {
              "subject": "物理",
              "totalScore": 100,
              "obtainedScore": 78,
              "summary": "力学掌握较好，电学失分集中。",
              "weakPoints": ["欧姆定律", "电路图"],
              "questions": [
                {"no":"1","page":1,"type":"选择题","题目":"求电阻 $R=20\\ \\Omega$ 的电流",
                 "学生答案":"0.2 A","正确答案":"0.2 A","判定":"right",
                 "得分":10,"满分":10,"知识点":["欧姆定律"],"置信度":0.9},
                {"no":"2","page":2,"verdict":"unclear","题号":"2"}
              ]
            }
            ```
            """;

        var report = ParseAiJson(fake, tempPaper, 2, "test-model");
        var lines = new List<string>();
        // 0.9.101 起总分以逐题相加为准：假数据是 10/10 + 0/0，模型写的 100/78 不再采信
        lines.Add($"parse q={report.Questions.Count} total={report.TotalScore:G} got={report.ObtainedScore:G} "
                  + $"subject={report.Subject} weak={report.WeakPoints.Count} "
                  + $"{(report.Questions.Count == 2 && report.TotalScore == 10 && report.ObtainedScore == 10
                       && report.WeakPoints.Count == 2 && report.Subject == "物理" ? "ok" : "FAIL")}");
        lines.Add($"field no={report.Questions[0].No} verdict={report.Questions[0].Verdict} "
                  + $"score={report.Questions[0].Score:G} conf={report.Questions[0].Confidence:0.0} "
                  + $"{(report.Questions[0].Verdict == "right" && report.Questions[0].Score == 10 && report.Questions[0].Knowledge.Count == 1 ? "ok" : "FAIL")}");
        lines.Add($"fallback no={report.Questions[1].No} verdict={report.Questions[1].Verdict} "
                  + $"conf={report.Questions[1].Confidence:0.0} "
                  + $"{(report.Questions[1].No == "2" && report.Questions[1].Verdict == "unclear" ? "ok" : "FAIL")}");

        var md = ToMarkdown(report);
        lines.Add($"markdown chars={md.Length} latex={md.Contains("0.2 A")} "
                  + $"{(md.Contains("试卷分析") && md.Contains("第 1 题") && md.Contains("薄弱知识点") ? "ok" : "FAIL")}");

        try
        {
            Save(report);
            var back = Load(tempPaper.Id);
            var roundTrip = back is not null && back.Questions.Count == 2
                            && back.Questions[0].Verdict == "right"
                            && back.Edits.Count == 0;
            lines.Add($"store exists={Exists(tempPaper.Id)} read={(back is not null ? "ok" : "null")} "
                      + $"{(roundTrip ? "ok" : "FAIL")}");
            Delete(tempPaper.Id);
            lines.Add($"delete exists={Exists(tempPaper.Id)} {(!Exists(tempPaper.Id) ? "ok" : "FAIL")}");
        }
        catch (Exception ex)
        {
            lines.Add("store FAIL " + ex.Message);
        }

        var bad = ParseAiJson("不是 JSON", tempPaper, 1, "m");
        lines.Add($"badjson q={bad.Questions.Count} {(bad.Questions.Count == 0 ? "ok" : "FAIL")}");

        // 0.9.106：学生没做（抄到的作答是空的）却被判成对 —— 硬闸必须按未作答清零。
        // 第 3 题故意给 unclear：看不清不是未作答，这个状态要留住让老师自己看。
        var blankJson = """
            {"questions":[
              {"no":"1","studentAnswer":"","verdict":"right","score":5,"fullScore":5},
              {"no":"2","studentAnswer":"   ","verdict":"partial","score":3,"fullScore":5},
              {"no":"3","studentAnswer":"","verdict":"unclear","score":0,"fullScore":5}
            ]}
            """;
        var bg = ParseAiJson(blankJson, tempPaper, 1, "m");
        lines.Add($"blankguard v={bg.Questions[0].Verdict}/{bg.Questions[1].Verdict}/{bg.Questions[2].Verdict} "
                  + $"score={bg.Questions[0].Score:G}+{bg.Questions[1].Score:G} got={bg.ObtainedScore:G} "
                  + $"{(bg.Questions[0].Verdict == "blank" && bg.Questions[1].Verdict == "blank"
                       && bg.Questions[2].Verdict == "unclear" && bg.ObtainedScore == 0 ? "ok" : "FAIL")}");

        // 0.9.101：题量大时输出必然被截断。最后一条缺右括号，前面写好的必须一道不丢。
        var cut = """
            {"subject":"物理","questions":[
              {"no":"1","verdict":"right","score":4,"fullScore":4},
              {"no":"2","verdict":"wrong","stem":"含 { 花括号 } 的题干"},
              {"no":"3","verdict":"wrong","stem":"写到一半
            """;
        var salv = AiClient.SalvageQuestions(cut);
        var salvNos = string.Join(",", salv.Select(AiClient.QuestionNo));
        lines.Add($"salvage got={salv.Count} nos={salvNos} "
                  + $"{(salv.Count == 2 && salvNos == "1,2" ? "ok" : "FAIL")}");

        // 续读会把前面的题又抄一遍：题号相同只留第一条，不能出现两道「第 3 题」
        var merged = AiClient.MergeQuestions([
            "{\"subject\":\"物理\",\"questions\":[{\"no\":\"1\"},{\"no\":\"2\"}]}",
            "{\"questions\":[{\"no\":\"2\"},{\"no\":\"3\"}]}"
        ]);
        var mergedReport = ParseAiJson(merged, tempPaper, 1, "m");
        lines.Add($"merge q={mergedReport.Questions.Count} subject={mergedReport.Subject} "
                  + $"{(mergedReport.Questions.Count == 3 && mergedReport.Subject == "物理" ? "ok" : "FAIL")}");

        // 总分必须按逐题加，不信模型给的数
        var sum = ParseAiJson("""
            {"totalScore":999,"obtainedScore":999,"questions":[
              {"no":"1","score":4,"fullScore":4},
              {"no":"2","score":3,"fullScore":6}
            ]}
            """, tempPaper, 1, "m");
        lines.Add($"sum total={sum.TotalScore:G} got={sum.ObtainedScore:G} "
                  + $"{(sum.TotalScore == 10 && sum.ObtainedScore == 7 ? "ok" : "WARN-model-wins")}");

        // 0.9.108：模板三段式要能从 AI JSON 读出来、写进 Markdown；
        // 未作答的题也要有完整解答和「这一题没写」的点评。
        var detailJson = """
            {"questions":[
              {"no":"1","verdict":"right","studentAnswer":"D","analysis":"考人耳听觉范围",
               "solution":"逐个选项分析，故选D","comment":"你选D是对的，抓住了频率范围"},
              {"no":"2","verdict":"blank","studentAnswer":"","analysis":"考物态变化",
               "solution":"水蒸气遇冷凝华成冰花","comment":""}
            ]}
            """;
        var detail = ParseAiJson(detailJson, tempPaper, 1, "m");
        var d0 = detail.Questions[0];
        var d1 = detail.Questions[1];
        var detailMd = ToMarkdown(detail);
        lines.Add($"detail a={d0.Analysis.Length} s={d0.Solution.Length} c={d0.Comment.Length} "
                  + $"md={(detailMd.Contains("**分析**") && detailMd.Contains("**解答**")
                           && detailMd.Contains("**点评**") ? "ok" : "FAIL")} "
                  + $"{(d0.Analysis.Length > 0 && d0.Solution.Length > 0 && d0.Comment.Length > 0
                        && detailMd.Contains("**分析**") && detailMd.Contains("**点评**") ? "ok" : "FAIL")}");
        lines.Add($"blankdetail s={d1.Solution.Length} c={d1.Comment.Length} "
                  + $"{(d1.Solution.Length > 0 && d1.Comment.Length > 0
                        && d1.Comment.Contains("空白") ? "ok" : "FAIL")}");

        // 0.9.108：PDF 里不许露 LaTeX 源码。填空横线要变成下划线，\text{Hz} 要变成 Hz。
        var plain = ExamAnalysisPdf.Plain(@"人耳听觉范围是 $\underline{\quad}$ 到 $\underline{\quad}\text{Hz}$，频率高于上限的叫超声波。");
        lines.Add($"latexplain s={plain} "
                  + $"{((!plain.Contains("$") && !plain.Contains("\\") && plain.Contains("______")
                        && plain.Contains("Hz")) ? "ok" : "FAIL")}");

        return "EXAM-ANALYSIS-STORE " + string.Join(" | ", lines);
    }
}
