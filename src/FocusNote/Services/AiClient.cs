using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace FocusNote.Services;

/// <summary>一次请求的结果。<see cref="Ok"/> 为 false 时 <see cref="Error"/> 是能直接给人看的中文说明。</summary>
/// <param name="FinishReason">
/// 服务端给的收尾原因（stop / length / content_filter …）。
/// <c>length</c> 代表撞上了 max_tokens 的墙，正文是被砍断的 —— 0.9.101 起靠它触发「续读」。
/// </param>
internal sealed record AiAnswer(bool Ok, string Text, string? Error, string FinishReason = "")
{
    public static AiAnswer Fail(string error) => new(false, "", error);

    /// <summary>输出被 max_tokens 截断。</summary>
    public bool Truncated => string.Equals(FinishReason, "length", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 调 DeepSeek 解题（0.9.20）。
///
/// <para>
/// 走标准 OpenAI 兼容协议：<c>POST {BaseUrl}/chat/completions</c>，
/// 图片以 <c>data:image/png;base64,...</c> 内联进 <c>image_url</c>。
/// 这样不用先上传文件、不用第三方存储，一张图一次请求就完。
/// </para>
///
/// <para>
/// 为什么一定要用**视觉模型直接看图**，而不是先 OCR 再解题：
/// 手写批注、分式、根号、上下标、电路图，纯文本 OCR 全军覆没；
/// 视觉模型看到的是版面本身，反而更准。所以链路里没有"转文字"这一步，
/// 除非用户手动开了两段式（那是为了用推理更强的模型，不是为了识别）。
/// </para>
///
/// <para>
/// 超时给 90 秒：flash 正常 3~8 秒返回，两段式多一倍；再久基本是网络断了。
/// </para>
/// </summary>
internal static class AiClient
{
    // 图片请求 + 两段式单次最长可能二三十秒；给 120 秒余量，超时另有自动重试
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    /// <summary>
    /// 解题提示词。
    ///
    /// 三条约束都是踩过的坑换来的：
    /// ① 先复述题目 —— 模型认错字时用户一眼能看出来，比事后发现算错强；
    /// ② 限定只解一道 —— 圈选难免带进相邻题的半行字，不说明它会一起解；
    /// ③ 公式用 LaTeX —— 0.9.21 起答案由 KaTeX 渲染，源码不再直接给人看。
    ///    （0.9.20 曾要求写成纯文本符号，那是没有渲染能力时的临时状态，已作废。）
    /// </summary>
    private const string SolvePrompt = """
        图片是学生从试卷上圈出来的一道题。请解答它。

        要求：
        1. 第一行先写「我看到的题目是：」，用一句话复述题目内容。如果图片看不清、内容残缺，就直接说明看不清，不要猜着解。
        2. 只解答最主要的那一道题。图片里如果有相邻题目的碎片，忽略掉。
        3. 先给最终答案，再给关键步骤，条理清楚，不要写客套话。
        4. 数学式子一律用 LaTeX：行内的用 $...$ 包起来，独立成行的用 $$...$$ 包起来。
           分式用 \frac{分子}{分母}，根号用 \sqrt{}，上标用 ^{}，下标用 _{}，
           单位文字放在 \text{} 里（例：$R = 20\ \Omega$）。
           不要用 Unicode 字符拼数学（不要写 x²、√3、1/2 这种），一律写成 LaTeX。
        5. 可以用简单的 Markdown：「## 小标题」、「- 列表」、「**加粗**」。
           不要用表格、图片、代码块。
        6. 全文控制在 400 字以内，步骤要精简。
        """;

    /// <summary>两段式的第一段：只抄题，不解答。</summary>
    private const string TranscribePrompt = """
        把图片里的题目完整抄成文字，不要解答。

        要求：
        1. 只抄题目本身，忽略相邻题目和页眉页脚的碎片。
        2. 数学式子用 LaTeX 表示：行内 $...$，分式 \frac{}{}，根号 \sqrt{}，上下标 ^{} _{}。
        3. 看不清的字用 □ 代替，不要猜。
        4. 直接输出抄下来的内容，不要加任何前言或解释。
        """;

    /// <summary>两段式的第二段：纯文字输入，交给推理模型。</summary>
    private static string SolveFromTextPrompt(string question) => $"""
        下面是一道题的文字版，请解答。

        要求：
        1. 先给最终答案，再给关键步骤，条理清楚。
        2. 数学式子一律用 LaTeX：行内 $...$，独立成行 $$...$$。
           不要用 Unicode 字符拼数学。
        3. 可以用简单的 Markdown：「## 小标题」、「- 列表」、「**加粗**」，不要用表格。
        4. 全文控制在 500 字以内。

        题目：
        {question}
        """;

    /// <summary>设置页的「测试连接」：发一句最短的话，只验证 Key 和网络是否通。</summary>
    public static Task<AiAnswer> TestAsync(AiSettings settings, string apiKey, CancellationToken ct)
        => ChatAsync(settings.Model, apiKey, settings.BaseUrl,
            [new { type = "text", text = "连通性测试，请只回复两个字：你好" }], 64, ct,
            thinking: false);

    /// <summary>
    /// 把选区的 PNG 发给模型解题。
    /// 开了两段式就先抄题（flash）再解题（pro），否则一次请求出结果。
    /// </summary>
    public static async Task<AiAnswer> SolveAsync(
        byte[] png, AiSettings settings, string apiKey, CancellationToken ct)
    {
        if (png.Length == 0) return AiAnswer.Fail("没有取到题目图片。");

        var dataUrl = "data:image/png;base64," + Convert.ToBase64String(png);
        object imagePart = new { type = "image_url", image_url = new { url = dataUrl } };

        if (!settings.TwoStage)
        {
            return await ChatAsync(settings.Model, apiKey, settings.BaseUrl,
                [new { type = "text", text = SolvePrompt }, imagePart], 4096, ct,
                thinking: false, salvageReasoning: true);
        }

        // 第一段：识题。这一步不追求推理，只要抄得准，所以用便宜的视觉档
        var ocr = await ChatAsync(settings.Model, apiKey, settings.BaseUrl,
            [new { type = "text", text = TranscribePrompt }, imagePart], 2500, ct,
            thinking: false, salvageReasoning: true);

        if (!ocr.Ok) return ocr;

        // 第二段：解题。纯文字，不带图 —— pro 档没有视觉能力，也不需要
        var solved = await ChatAsync(settings.ProModel, apiKey, settings.BaseUrl,
            [new { type = "text", text = SolveFromTextPrompt(ocr.Text) }], 4096, ct,
            thinking: false, salvageReasoning: true);

        if (!solved.Ok) return solved;

        // 把识别到的题目一起回显：模型抄错时用户能立刻发现，是这道功能最便宜的防错设计
        return solved with { Text = $"【识别到的题目】\n{ocr.Text}\n\n【解答】\n{solved.Text}" };
    }

    // ==================== 试卷分析（0.9.98） ====================

    /// <summary>
    /// 第一段（视觉）：把一页试卷抄成结构化 JSON。
    ///
    /// <para>刻意要求「一题一条 + 题号 + 分值」：后面判分要按题号对齐，
    /// 模型自由发挥成一段话就没法按题统计了。看不清宁可标 unclear，也不许猜——
    /// 老师拿到一份编出来的分数比没有分析结果还糟。</para>
    /// </summary>
    private const string ExamTranscribePrompt = """
        这是试卷的一页照片（可能是学生已经作答的卷子，也可能是扫描全能王处理过的扫描件）。
        请把这一页上的题目抄成 JSON，不要解答。

        输出严格 JSON，不要 Markdown 围栏，不要任何前言后语，格式：
        {
          "subject": "科目名，如 物理 / 数学 / 英语；看不出来写空字符串",
          "questions": [
            {
              "no": "题号，如 1、二-3、12(2)",
              "page": 页码整数,
              "type": "题型：选择题/填空题/实验题/计算题/简答题/其他",
              "stem": "题目原文，看不清的字用 □ 代替",
              "studentAnswer": "学生在这一题写的答案；空白就写空字符串",
              "fullScore": 题旁标注的分值数字；没有就写 0,
              "confidence": 0~1 的识别把握,
              "verdict": "unclear"
            }
          ]
        }

        要求：
        1. 只抄这一页上完整出现的题；跨页的题在它开始的那一页抄一次即可。
        2. 题号必须带原题的编号。同一题里的小问用 (1)(2) 分开写，不要合并。
        3. 数学式子、物理公式一律用 LaTeX：行内 $...$，分式 \frac{}{}，根号 \sqrt{}，
           上标 ^{}，下标 _{}，单位写 \text{}。不要用 Unicode 拼公式（不要写 x²、√3）。
        4. **studentAnswer 只抄学生亲手写的字**（手写笔迹、涂黑、打勾），而且只抄本题答题区内：
           - 答题区是空的（填空横线、括号里、解答区都没写字）→ studentAnswer 写空字符串 "";
           - 选择题只抄括号里 / 答题卡上学生填的字母或涂黑项，**题目正文里印着的 A. B. C. D. 选项不许抄**；
           - 题干里的数字、单位、符号、公式、印刷体的「答：」「答案：」都不算学生作答；
           - 卷面上印好的标准答案（比如另一栏的答案、印刷的解题过程）也不算学生作答；
           - **不要按题目自己推断学生应该写什么**，认不出来就留空。
           认不清就留空并把 confidence 调低，别把相邻题的答案挂过来，也别为了「填满」编一个。
        5. 看不清的题不要跳过、不要猜内容，照样出一条，verdict 写 "unclear"。
        6. 只抄，不要写解析、不要写「本题考查」这类话；题干里的废话一律省掉，
           但题号、已知量、问什么一个都不能少。
        7. 如果这一页确实没有任何题目，输出 {"questions": []}。
        8. 整页学生都没作答时，每道题的 studentAnswer 都是空字符串 —— 这是完全正常的输出，
           不要因为「空着不好看」就补内容。
        """;

    /// <summary>
    /// 第二段（文本）：按科目判分、给解析。
    ///
    /// <para>0.9.101 起**只回判定字段**：题干、作答、分值都已经在第一段抄好了，
    /// 让模型回抄一遍既浪费一半输出预算，又给了它改坏原文的机会。
    /// 总评和薄弱知识点也不在这里出 —— 那是 <see cref="SummarizeAsync"/> 的活。</para>
    /// </summary>
    private const string ExamJudgePrompt = """
        __ROLE__下面是一份试卷逐题抄录的题目 JSON（题干和学生的作答都已经在里
        面了）。请逐题判定学生的作答对不对，给出得分与解析。

        题目 JSON：
        __PAGES__

        输出严格 JSON，不要 Markdown 围栏，不要任何前言后语，格式：
        {
          "questions": [
            {
              "no": "照抄输入里的题号，一个字也不要改",
              "verdict": "right / wrong / partial / blank / unclear 五选一",
              "score": 这一题实际得分的数字,
              "correctAnswer": "正确答案；没有标准答案时根据题目算出来",
              "knowledge": ["本题涉及的知识点，最多 2 个"],
              "errorType": "答错的题才填：概念不清/公式记错/计算失误/审题偏差/不会做",
              "analysis": "【分析】这道题考什么、解题切入点和关键条件，2~4 句",
              "solution": "【解答】完整的解题过程，见下面要求 9",
              "comment": "【点评】针对这个学生实际写的答案的具体点评，见下面要求 10",
              "confidence": 0~1 的把握
            }
          ]
        }

        要求：
        1. questions 必须和输入里的题一一对应，题号不许增删改，不许合并小问。
        2. **不要回抄题干、学生作答和分值**，只输出上面这几个判定字段。
        3. 学生答案和参考答案都看不清时 verdict 写 "unclear"，score 写 0，不要猜着判。
        4. 部分正确写 "partial"，按得分点给分；完全正确给满分，错误给 0。
        5. 公式一律 LaTeX：行内 $...$，分式 \frac{}{}，根号 \sqrt{}，单位 \text{}。
        6. 输入的 fullScore 为 0（卷面没标分）时不要自己编满分，score 也写 0。
        7. **studentAnswer 是空字符串 → 学生这道题没作答：verdict 必须写 "blank"，
           score 写 0，errorType 写「未作答」。绝对不许判 right / partial，
           也不许把你算出来的答案当成学生写的。blank 题同样要给 analysis / solution，
           comment 点明「本题未作答」并给出补做建议。**
        8. studentAnswer 里只有题目原文、选项字母、单位、符号这类明显不是学生手写的内容，
           同样按没作答处理（写 "blank"、0 分），别顺着它判对。
        9. **solution 要像教辅书的标准答案一样写详细，不许只给一个结论**：
           - 选择题：逐个选项说明对/错以及为什么（A…故A错；B…，故B对），最后写「故选：X」。
           - 填空/实验题：每一空单独说明依据，最后写「故答案为：…」。
           - 计算/综合题：先写用到的公式和定理，再代入题目给的数据，一步步算出结果并写单位；
             有多个小问就分 (1)(2)(3)，每一步都要有依据，最后写「答：…」。
           - 作图题：说明作图依据和画法（角度、光线方向、特殊光线等）。
           字数按题目难度来，简单题 80 字以上，综合题 200~400 字，宁可详细也别压缩成一句话。
        10. **comment 必须盯着这个学生写的 studentAnswer 说，不许写空泛套话**：
            - 判对：指出他哪一步/哪个判断做对了，值得保持的地方，再点一句这类题的关键。
            - 判错/半对：指出他写的答案错在哪里（是概念混了、公式用错、还是算错、漏条件），
              对应正确思路应该怎么走，下次遇到同类题怎么避免。
            - 未作答：说明这空着的分怎么拿，给出从哪入手的提示。
            每道题的 comment 都要让这个学生一看就知道说的是**他自己写的那个答案**，
            60~150 字；不同题目的点评不许雷同。
        11. analysis / solution / comment 三道题都必填（哪怕 verdict 是 right 或 blank），
            不许写空字符串，不许写「略」「同上」「本题考查知识点」这类敷衍内容。
        """;

    /// <summary>
    /// 两段式的编排：逐页视觉抄题 → 汇总交给文本模型判分。
    /// 关掉两段式时用视觉模型一次成型，省一次请求。
    ///
    /// <para>0.9.100 起不再要求用户先选科目（分析板块只要一个名字），
    /// <paramref name="subject"/> 为空就让模型自己从题目判断，并在结果里回填 —— 
    /// 所以参数是字符串而不是整份试卷对象。</para>
    /// </summary>
    public static async Task<AiAnswer> AnalyzeAsync(
        List<byte[]> pages, string subject, AiSettings settings, string apiKey, CancellationToken ct,
        Action<int, int, string?>? progress = null)
    {
        if (pages.Count == 0) return AiAnswer.Fail("没有取到试卷页面图片。");

        var pageJson = new List<string>();
        var pageSubject = "";
        var partial = false;
        var readQuestions = 0;
        var lostPages = new List<int>();     // 整页没读出来的页码
        var starvedAny = false;              // 出现过「思考把额度吃光」
        var starvedHint = "";                // 给用户看的那句解释（取最后一次）

        for (var i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var where = pages.Count > 1 ? $"第 {i + 1}/{pages.Count} 页" : "";

            var read = await ReadPageAsync(pages[i], where, "", 0, settings, apiKey, ct,
                msg => progress?.Invoke(i + 1, pages.Count, msg));

            if (pageSubject.Length == 0) pageSubject = read.Subject;

            if (read.Starved)
            {
                starvedAny = true;
                starvedHint = read.StarvedHint;
            }

            if (read.Questions.Count == 0)
            {
                // 这一页整页没读出来：记下页码继续下一页。0.9.101 这里是 return，
                // 于是第 1 页读好的题跟着第 2 页一起报废 —— 用户看到的就是「一题都没分析出来」。
                lostPages.Add(i + 1);
                continue;
            }

            if (read.Partial) partial = true;

            readQuestions += read.Questions.Count;
            pageJson.Add(WrapQuestions(read.Questions, ""));
        }

        var pageNote = lostPages.Count == 0
            ? ""
            : $"第 {string.Join("、", lostPages)} 页没能读出来（模型把输出额度用在了思考上），"
              + $"这份报告只含其余 {readQuestions} 题。可以只把那几页单独导入再分析一次。";

        if (readQuestions == 0)
        {
            // 一句「没能分析出来」对用户没有任何用。这两种失败的原因和下一步完全不同，
            // 必须分开说：额度被思考吃光（已经自动切过页还是不行）→ 换模型/换清晰件；
            // 一题都认不出 → 重拍。
            if (starvedAny)
                return AiAnswer.Fail(
                    "这页题太密：模型把输出额度全用在内部思考上了，把页面切成上下两半还是没写出来。\n"
                    + "试试：① 在设置里把模型换成不思考的那个（快的那档）；② 用扫描件而不是照片，"
                    + "一页少放几道题；③ 把这一页单独导入再分析一次。");

            return AiAnswer.Fail(starvedHint.Length > 0
                ? starvedHint
                : "没能从卷面上读到题目。照片可能太糊、太暗，或者这一页是空白页。\n"
                  + "重拍时让纸面平、四角都在画面里，光线均匀一些。");
        }

        // 0.9.102：分析固定走两段式，不再看「两段式」那个开关。
        //
        // 一次成型要求模型「边抄边判」——11 道计算题它得先在脑子里把每道都算一遍，
        // 再开始写 JSON。实测第 2 页就是这样把 8000 输出额度全烧在 reasoning 上
        // （reasoning=13243 字、content=0），一个字正文都没写出来。抄题那段不需要解题，
        // 思考量小一个数量级，所以拆开：先只抄，再分批判。
        // 开关从此只决定**判分用哪个模型**（ProModel / Model），不影响流程。
        return await JudgeInBatchesAsync(
            pageJson, pageSubject, subject, settings, apiKey, ct, progress, partial, readQuestions, pageNote);
    }

    /// <summary>一页（或半页、四分之一页）读出来的结果。</summary>
    /// <param name="Starved">出现过「输出额度被思考吃光、正文一个字没写」。</param>
    private sealed record PageRead(
        List<string> Questions, string Subject, bool Partial, bool Starved, string StarvedHint)
    {
        public static PageRead Empty => new([], "", false, false, "");
    }

    /// <summary>
    /// 读一张图（整页或页的一部分）里的题。
    ///
    /// <para>三层保险，都是踩过坑才有的：</para>
    /// <list type="number">
    /// <item>撞 <c>finish_reason=length</c> 时先从半截 JSON 里救回已写完的题（<see cref="SalvageQuestions"/>），
    /// 再带着「已抄到第 N 题」续读。</item>
    /// <item>续读也补不完，就把这一页**上下对半切开**分别读（递归两层，最多切四份，两半并行发）。
    /// 这是 0.9.102 的兜底：deepseek-flash 这类「先想后写」的模型，一页十几道题时会把 8K 输出
    /// 全烧在内部推理上（实测 reasoning=13243 字、out=8000、content=0），一个字正文都没写出来。</item>
    /// </list>
    ///
    /// <para><b>真正的解法是请求里带 <c>"thinking": {"type": "disabled"}</c></b>：抄题这件事
    /// 不需要推理，实测关掉之后 reasoning 直接为 0、一页 20 秒内抄完。切页只是它失灵时的保险
    /// （换到不支持这个参数的网关时才会走到）。</para>
    /// </summary>
    private static async Task<PageRead> ReadPageAsync(
        byte[] image, string where, string regionNote, int depth,
        AiSettings settings, string apiKey, CancellationToken ct, Action<string?>? progress)
    {
        var tag = where + regionNote;
        var dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(image);
        object imagePart = new { type = "image_url", image_url = new { url = dataUrl } };

        var kept = new List<string>();   // 已经拿到的题对象（JSON 原文）
        var nos = new List<string>();    // 已抄到的题号，续读时当锚点
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var subject = "";
        var partial = false;
        var starved = false;
        var hint = "";

        var basePrompt = ExamTranscribePrompt;
        if (regionNote.Length > 0)
            basePrompt += $"\n\n注意：这张图只是同一页的{regionNote}，不是完整一页。"
                          + "只抄图上能看到的题，编号照图上写的抄。";

        for (var round = 0; round < ExamPageRounds; round++)
        {
            // 一页要二三十秒，必须让外面知道读到第几页了，否则用户以为卡死
            progress?.Invoke(round == 0 ? null : $"{tag}续读（已读到第 {nos[^1]} 题）");

            var prompt = round == 0 ? basePrompt : basePrompt + ContinuationNote(nos);

            var r = await ChatAsync(settings.Model, apiKey, settings.BaseUrl,
                [new { type = "text", text = prompt }, imagePart], ExamMaxTokens, ct,
                thinking: false);   // 抄题不需要思考，见 ReadPageAsync 的注释

            if (!r.Ok)
            {
                if (r.FinishReason == "length")
                {
                    starved = true;
                    hint = r.Error ?? "";
                }
                else if (kept.Count == 0)
                {
                    hint = r.Error ?? "";
                }

                InkProbe.Log($"AI-ANALYZE {tag} round={round} fail starved={starved} err={r.Error}");
                break;
            }

            if (subject.Length == 0) subject = TopString(r.Text, "subject");

            var got = SalvageQuestions(r.Text);
            var added = 0;
            foreach (var q in got)
            {
                var no = QuestionNo(q);
                if (no.Length > 0 && !seen.Add(no)) continue;   // 续读常把前面的题又抄一遍
                kept.Add(q);
                if (no.Length > 0) nos.Add(no);
                added++;
            }

            InkProbe.Log($"AI-ANALYZE {tag} round={round} bytes={image.Length} "
                         + $"chars={r.Text.Length} finish={r.FinishReason} "
                         + $"got={got.Count} added={added} kept={kept.Count} depth={depth}");

            if (!r.Truncated) break;                            // 正常收尾
            if (added == 0) { partial = true; break; }           // 截断且毫无新增，再要也是白花钱
            if (round == ExamPageRounds - 1) partial = true;     // 轮数用完了，剩下的只能放弃
        }

        // 一个字都没写出来（思考把额度吃光）→ 切开重读，而不是拿用户的钱硬试
        if (kept.Count == 0 && starved && depth < MaxSplitDepth)
        {
            InkProbe.Log($"AI-SPLIT {tag} depth={depth} → 上下对半切");

            var (top, bottom) = SplitVertically(image);
            var halves = await Task.WhenAll(
                ReadPageAsync(top, where, "上半部分", depth + 1, settings, apiKey, ct, progress),
                ReadPageAsync(bottom, where, "下半部分", depth + 1, settings, apiKey, ct, progress));

            var merged = new List<string>();
            var mergedSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var half in halves)
            {
                if (subject.Length == 0) subject = half.Subject;
                partial |= half.Partial;

                foreach (var q in half.Questions)
                {
                    var no = QuestionNo(q);
                    if (no.Length == 0) { merged.Add(q); continue; }
                    if (mergedSeen.Add(no)) { merged.Add(q); continue; }

                    // 同题号出现两次：切缝上的题可能两边各抄了一半，留更完整的那条
                    // （JSON 更长 ≈ 题干 / 作答抄得更全）
                    var at = merged.FindIndex(x => QuestionNo(x) == no);
                    if (at >= 0 && q.Length > merged[at].Length) merged[at] = q;
                }
            }

            if (merged.Count > 0)
            {
                InkProbe.Log($"AI-SPLIT {tag} merged={merged.Count} "
                             + $"top={halves[0].Questions.Count} bottom={halves[1].Questions.Count}");
                return new PageRead(merged, subject, partial, false, hint);
            }

            starved = halves[0].Starved || halves[1].Starved;
        }

        return new PageRead(kept, subject, partial, starved, hint);
    }

    /// <summary>
    /// 把一张页图上下对半切开，中间留 6% 重叠 —— 正好跨在切缝上的那道题，
    /// 至少有一半能看全，不会被从中间斩断。
    /// </summary>
    private static (byte[] Top, byte[] Bottom) SplitVertically(byte[] jpeg)
    {
        try
        {
            using var src = SKBitmap.Decode(jpeg);
            if (src is null || src.Height < 200) return (jpeg, jpeg);

            var w = src.Width;
            var h = src.Height;
            var overlap = Math.Max(8, (int)(h * 0.06));
            var cut = h / 2;
            var topH = Math.Min(h, cut + overlap);
            var botY = Math.Max(0, cut - overlap);
            var botH = h - botY;

            return (Crop(src, 0, topH), Crop(src, botY, botH));

            static byte[] Crop(SKBitmap s, int y, int height)
            {
                using var dst = new SKBitmap(new SKImageInfo(
                    s.Width, height, s.ColorType, SKAlphaType.Premul));
                using (var canvas = new SKCanvas(dst))
                    canvas.DrawBitmap(s, new SKRect(0, y, s.Width, y + height),
                                         new SKRect(0, 0, s.Width, height));

                using var img = SKImage.FromBitmap(dst);
                using var data = img.Encode(SKEncodedImageFormat.Jpeg, 78);
                return data.ToArray();
            }
        }
        catch (Exception ex)
        {
            // 切不开就当没切：原图再试一次总比直接失败好
            InkProbe.Log($"AI-SPLIT fail {ex.GetType().Name} {ex.Message}");
            return (jpeg, jpeg);
        }
    }

    /// <summary>
    /// 两段式的第二段：把抄好的题**分批**判分。
    ///
    /// <para>0.9.101 之前是把整卷塞进一次请求，30 道题的判定 + 解析轻松超过 8000 token，
    /// 结果就是「模型没写完就停了」。切成每批 <see cref="ExamJudgeBatch"/> 题之后，
    /// 单批输出只占预算的三成，再大的卷子也能走完；某一批失败也只丢那几题。</para>
    ///
    /// <para>判分只回判定类字段，题干/作答/分值一律沿用第一次抄的 —— 让模型重抄一遍
    /// 等于把输出预算又烧掉一半，还给了它改坏原文的机会。</para>
    /// </summary>
    private static async Task<AiAnswer> JudgeInBatchesAsync(
        List<string> pageJson, string pageSubject, string subject, AiSettings settings,
        string apiKey, CancellationToken ct, Action<int, int, string?>? progress,
        bool partial, int readQuestions, string pageNote = "")
    {
        var originals = new List<string>();
        foreach (var page in pageJson) originals.AddRange(SalvageQuestions(page));

        var order = new List<string>();
        var byNo = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var q in originals)
        {
            var no = QuestionNo(q);
            if (no.Length == 0) no = "#" + order.Count;
            if (byNo.ContainsKey(no)) continue;
            byNo[no] = q;
            order.Add(no);
        }

        if (order.Count == 0)
            return AiAnswer.Fail("读到了页面，但没能把题目拆成一道道题。换更清晰的扫描件再试。");

        var role = string.IsNullOrWhiteSpace(subject)
            ? "你是资深的一线教师，先根据题目判断这是什么学科。\n"
            : $"你是资深的{subject}老师。\n";

        // 开关只决定判分用哪个模型：想更准就开两段式（ProModel），
        // 不想多花钱就用抄题那档（Model）。流程两档一样。
        var judgeModel = settings.TwoStage && !string.IsNullOrWhiteSpace(settings.ProModel)
            ? settings.ProModel
            : settings.Model;

        var failed = 0;

        for (var start = 0; start < order.Count; start += ExamJudgeBatch)
        {
            ct.ThrowIfCancellationRequested();

            var batch = order.Skip(start).Take(ExamJudgeBatch).ToList();
            progress?.Invoke(Math.Min(start + batch.Count, order.Count), order.Count,
                $"判分 {start + 1}~{start + batch.Count} 题（共 {order.Count} 题）");

            var (judgedOk, batchSubject) = await JudgeBatchAsync(
                batch, byNo, role, judgeModel, settings, apiKey, ct, 0);

            if (!judgedOk) failed++;

            // 科目只有判分这一步认得出来（抄题那段不输出 subject），
            // 拿第一批的就行 —— 卷子上写不写科目都不会变。
            if (pageSubject.Length == 0 && batchSubject.Length > 0) pageSubject = batchSubject;

            InkProbe.Log($"AI-ANALYZE judge {start + 1}~{start + batch.Count} done");
        }

        var final = order.Select(n => byNo[n]).ToList();

        // 总评和薄弱知识点单独要一次：输入只是每题的判定摘要，输出两百字以内，
        // 比让每批各自总结再拼要一致得多（也不会因为某一批失败就整份没有总评）。
        var (summary, weak) = await SummarizeAsync(final, subject, settings, apiKey, ct,
                                                   judgeModel, thinking: false);

        if (failed > 0) partial = true;

        return new AiAnswer(
            true,
            WrapQuestions(final, pageSubject, partial, readQuestions, summary, weak, pageNote),
            null);
    }

    /// <summary>
    /// 判一批题，把结果回填进 <paramref name="byNo"/>。
    ///
    /// <para>判计算题本身就要算，六道一起算很容易又撞上「思考把 8000 额度吃光」
    /// （和抄题那边同一个毛病）。撞上就把这批对半拆开重判，递归两层 —— 单题判分
    /// 几乎不可能超额度。返回「这批有没有判出东西」。</para>
    /// </summary>
    private static async Task<(bool Ok, string Subject)> JudgeBatchAsync(
        List<string> batch, Dictionary<string, string> byNo, string role, string model,
        AiSettings settings, string apiKey, CancellationToken ct, int depth)
    {
        if (batch.Count == 0) return (true, "");

        var judgePrompt = ExamJudgePrompt
            .Replace("__ROLE__", role)
            .Replace("__PAGES__", WrapQuestions([.. batch.Select(n => byNo[n])], ""));

        // 0.9.108：每题要写「分析+解答+点评」三段，输出量是旧版一句话解析的十几倍。
        // 关掉思考（不然额度全烧在 reasoning 上），每批压到 3 题，8000 就够写三段；
        // 真被截断就沿用原来的递归拆半，单题 8000 绝对够。
        // 额度不往上调：有些网关 max_tokens 上限就是 8192，要 12000 会直接报错。
        var judged = await ChatAsync(model, apiKey, settings.BaseUrl,
            [new { type = "text", text = judgePrompt }], ExamMaxTokens, ct, thinking: false);

        if (judged.Ok)
        {
            var hit = 0;
            foreach (var q in SalvageQuestions(judged.Text))
            {
                var no = QuestionNo(q);
                if (no.Length > 0 && byNo.ContainsKey(no)) { byNo[no] = Overlay(byNo[no], q); hit++; }
            }

            InkProbe.Log($"AI-ANALYZE judge n={batch.Count} chars={judged.Text.Length} "
                         + $"finish={judged.FinishReason} hit={hit} depth={depth}");
            return (hit > 0, TopString(judged.Text, "subject"));
        }

        var starved = judged.FinishReason == "length";
        InkProbe.Log($"AI-ANALYZE judge n={batch.Count} fail starved={starved} depth={depth} "
                     + $"err={judged.Error}");

        if (starved && batch.Count > 1 && depth < MaxSplitDepth)
        {
            InkProbe.Log($"AI-SPLIT judge n={batch.Count} → 拆成两批");
            var mid = batch.Count / 2;
            var first = await JudgeBatchAsync([.. batch.Take(mid)], byNo, role, model,
                                              settings, apiKey, ct, depth + 1);
            var second = await JudgeBatchAsync([.. batch.Skip(mid)], byNo, role, model,
                                               settings, apiKey, ct, depth + 1);
            return (first.Ok || second.Ok,
                    first.Subject.Length > 0 ? first.Subject : second.Subject);
        }

        return (false, "");
    }

    /// <summary>
    /// 归纳总评 + 薄弱知识点。输入压缩成「题号 判定 知识点 错因」一行一题，
    /// 30 题也就七八百字，输出被限定在两百字左右，几乎不可能撞上限。
    /// 失败不致命：报告照出，只是没有总评那一段。
    /// </summary>
    private static async Task<(string Summary, List<string> Weak)> SummarizeAsync(
        List<string> questions, string subject, AiSettings settings, string apiKey,
        CancellationToken ct, string model, bool thinking)
    {
        var digest = new StringBuilder();
        foreach (var text in questions)
        {
            try
            {
                var o = System.Text.Json.Nodes.JsonNode.Parse(text) as System.Text.Json.Nodes.JsonObject;
                if (o is null) continue;

                var no = Query(o, "no", "题号");
                var verdict = Query(o, "verdict", "判定");
                var knowledge = o.TryGetPropertyValue("knowledge", out var kn) && kn is System.Text.Json.Nodes.JsonArray arr
                    ? string.Join("/", arr.Select(x => x?.ToString() ?? "").Where(s => s.Length > 0))
                    : "";
                var errorType = Query(o, "errorType", "错因");
                digest.AppendLine($"{no} {verdict} {knowledge} {errorType}".Trim());
            }
            catch { }
        }

        if (digest.Length == 0) return ("", []);

        // $$""" 是为了让 JSON 里的 { } 原样当字面量，只有 {{ }} 才当插值
        var prompt = $$"""
            下面是一份{{subject}}试卷的逐题判定摘要（题号 判定 知识点 错因）。
            请写一段总评，并归纳薄弱知识点。输出严格 JSON，不要围栏：
            {"summary":"两到三句话，指出主要问题和值得肯定的地方","weakPoints":["具体知识点，最多 5 条"]}

            摘要：
            {{digest}}
            """;

        var r = await ChatAsync(model, apiKey, settings.BaseUrl,
            [new { type = "text", text = prompt }], 900, ct, thinking: thinking);

        if (!r.Ok) return ("", []);

        try
        {
            var body = ExtractJson(r.Text);
            if (body is null) return ("", []);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String
                ? (s.GetString() ?? "").Trim()
                : "";

            var weak = new List<string>();
            if (root.TryGetProperty("weakPoints", out var w) && w.ValueKind == JsonValueKind.Array)
                foreach (var item in w.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var t = (item.GetString() ?? "").Trim();
                        if (t.Length > 0 && weak.Count < 5) weak.Add(t);
                    }

            return (summary, weak);
        }
        catch
        {
            return ("", []);
        }
    }

    /// <summary>一页最多请求几次：首轮 + 续读三次。</summary>
    private const int ExamPageRounds = 4;

    /// <summary>
    /// 两段式判分一批几题。0.9.108 起每题要出「分析+解答+点评」三段详解，
    /// 一题就可能四五百字，一批压到 3 题（原来 6 题）才不会写到一半被截断。
    /// </summary>
    private const int ExamJudgeBatch = 3;

    /// <summary>
    /// 分析用的输出预算。原来给 3200，正好踩过坑：思考型模型先把预算烧在思考上，
    /// 等轮到写 JSON 时额度没了，<c>content</c> 直接是空串 —— 界面上就是「模型返回为空」。
    /// 一份 20 题的卷子正文也就 4~6K token，给到 8000 才留得住余量。
    /// </summary>
    private const int ExamMaxTokens = 8000;

    /// <summary>
    /// 一页读不出来时最多切几刀（2 → 最多四份：整页 / 上下半 / 四分之一）。
    ///
    /// <para>切分的理由不是「图太大」，而是「<b>思考</b>太大」：实测 deepseek-flash 读一页十几道题的
    /// 卷子时，<c>reasoning=14240 字、out=8000、content=0</c> —— 8000 的输出额度被内部推理耗光，
    /// 正文一个字没写。半页的思考量差不多只有一半，就装得下了。</para>
    /// </summary>
    private const int MaxSplitDepth = 2;

    /// <summary>
    /// 视觉模型一次成型时用的提示词：抄题 + 判分一起做。
    ///
    /// <para>0.9.102 起**分析流程不再用它**：一页十几道题时模型要先算完所有题才肯动笔，
    /// 8K 输出额度会被思考吃光（实测 reasoning=13243 字、content=0）。留着是为了万一
    /// 要回退到单段式时不用重写。</para>
    /// </summary>
    private const string ExamOneShotPrompt = """
        这是试卷的一页照片（可能是学生已经作答的卷子，也可能是扫描全能王处理过的扫描件）。
        请逐题识别并判定学生作答，输出严格 JSON，不要 Markdown 围栏，不要任何前言后语。

        格式：
        {
          "subject": "科目名，如 物理 / 数学 / 英语；看不出来写空字符串",
          "questions": [
            {
              "no": "题号，如 1、二-3、12(2)",
              "page": 页码整数,
              "type": "选择题/填空题/实验题/计算题/简答题/其他",
              "stem": "题干原文，看不清的字用 □ 代替；选择题把选项压成一行 A.… B.…",
              "studentAnswer": "学生写的答案，空白就写空字符串",
              "correctAnswer": "正确答案",
              "verdict": "right / wrong / partial / blank / unclear 五选一",
              "score": 实际得分数字,
              "fullScore": 题旁标注的分值数字；没有就写 0,
              "knowledge": ["本题涉及的知识点，最多 2 个"],
              "errorType": "只有答错的题才填：概念不清/公式记错/计算失误/审题偏差/不会做",
              "explanation": "只有答错或半对的题写一句解析（40 字以内）；答对的写空字符串",
              "confidence": 0~1 的把握
            }
          ]
        }

        要求：
        1. 题号必须带原题编号，同一题的小问用 (1)(2) 分开写，不要合并。
        2. 学生答案只能抄**本题答题区内学生亲手写的字**（本题题干之后、下一题题号之前）。
           答题区空白就写空字符串 ""，题目里印的选项/数字/单位/标准答案都不算作答；
           如果某段手写离上一题和下一题都很近，宁可留在空里、把 confidence 调低，
           也不要挂到不确定的题上——串题比漏抄更难发现。
        3. 看不清不要猜，照样出一条，verdict 写 "unclear"、score 写 0、confidence 调低。
        4. 数学式子、物理公式一律 LaTeX：行内 $...$，分式 \frac{}{}，根号 \sqrt{}，
           上标 ^{}，下标 _{}，单位写 \text{}。不要用 Unicode 拼公式。
        5. 卷面没标分值的题 fullScore 写 0，别自己编；score 也写 0。
        6. **studentAnswer 为空 → verdict 写 "blank"、score 写 0，不许判 right / partial，
           也不许把自己算出的答案当成学生写的。**
        7. 输出要省地方：答对的题 explanation 一律空字符串，knowledge 最多 2 个，
           不要复述题目要求、不要写「本题考查……」这类套话。一页题多的时候宁可解析短，
           也**不要把 JSON 写到一半停下**。
        8. 如果这页没有题目，输出 {"questions": []}。
        """;

    /// <summary>
    /// 把多页返回的 questions 数组拼成一个。纯函数，自检可直接验。
    /// 各页的 JSON 可能带 ```json 围栏或前后废话，这里统一抠掉；题号重复的只留第一条。
    /// </summary>
    internal static string MergeQuestions(List<string> pageJsonTexts)
    {
        var all = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var subject = "";

        foreach (var text in pageJsonTexts)
        {
            if (subject.Length == 0) subject = TopString(text, "subject");

            foreach (var q in SalvageQuestions(text))
            {
                var no = QuestionNo(q);
                if (no.Length > 0 && !seen.Add(no)) continue;
                all.Add(q);
            }
        }

        return WrapQuestions(all, subject);
    }

    /// <summary>
    /// 从（可能被截断的）模型返回里，把 questions 数组里**已经写完整**的对象一个个抠出来。
    ///
    /// <para>这是 0.9.101 的核心补丁。<c>finish_reason=length</c> 时最后一条题一定缺右括号，
    /// 用「第一个 { 到最后一个 }」去切会切出一段非法 JSON，整页白费；按花括号配对扫一遍，
    /// 前面写好的十道题一道不丢，只丢掉被砍断的那一道。</para>
    ///
    /// <para>字符串里的花括号（题干里有「{ }」很正常）靠 inStr/esc 状态跳过，不会被误配对。</para>
    /// </summary>
    internal static List<string> SalvageQuestions(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var key = text.IndexOf("\"questions\"", StringComparison.Ordinal);
        if (key < 0) key = text.IndexOf("questions", StringComparison.Ordinal);
        if (key < 0) return result;

        var open = text.IndexOf('[', key);
        if (open < 0) return result;

        var depth = 0;
        var objStart = -1;
        var inStr = false;
        var esc = false;

        for (var i = open + 1; i < text.Length; i++)
        {
            var c = text[i];

            if (inStr)
            {
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == '"') inStr = false;
                continue;
            }

            if (c == '"') { inStr = true; continue; }

            if (c == '{')
            {
                if (depth == 0) objStart = i;
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0 && objStart >= 0)
                {
                    result.Add(text[objStart..(i + 1)]);
                    objStart = -1;
                }
                if (depth < 0) break;
            }
            else if (c == ']' && depth == 0)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>从一段题对象 JSON 里读题号，读不到返回空串（调用方当作「没题号」处理）。</summary>
    internal static string QuestionNo(string objJson)
    {
        try
        {
            return objJson.Contains("\"no\"") || objJson.Contains("\"题号\"")
                ? Query(System.Text.Json.Nodes.JsonNode.Parse(objJson) as System.Text.Json.Nodes.JsonObject,
                        "no", "题号", "number")
                : "";
        }
        catch { return ""; }
    }

    private static string Query(System.Text.Json.Nodes.JsonObject? obj, params string[] names)
    {
        if (obj is null) return "";
        foreach (var n in names)
        {
            if (!obj.TryGetPropertyValue(n, out var v) || v is null) continue;
            var s = v.ToString().Trim();
            if (s.Length > 0 && s != "null") return s;
        }
        return "";
    }

    /// <summary>
    /// 把判分结果盖到原题上。只接受判定类字段 —— 题干、作答、分值必须沿用第一次抄的，
    /// 否则模型在第二段把「0.2 A」改写成「0.2A」这种小事，都会让报告和原卷对不上。
    /// </summary>
    private static string Overlay(string original, string patch)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(original) is not System.Text.Json.Nodes.JsonObject a)
                return original;
            if (System.Text.Json.Nodes.JsonNode.Parse(patch) is not System.Text.Json.Nodes.JsonObject b)
                return original;

            string[] allow = ["verdict", "判定", "score", "得分", "correctAnswer", "正确答案",
                              "knowledge", "知识点", "errorType", "错因", "explanation", "解析",
                              "analysis", "分析", "solution", "解答", "comment", "点评",
                              "confidence", "置信度", "type", "题型"];

            foreach (var key in allow)
            {
                if (!b.TryGetPropertyValue(key, out var v) || v is null) continue;
                a[key] = v.DeepClone();
            }

            return a.ToJsonString();
        }
        catch
        {
            return original;
        }
    }

    /// <summary>拼成 <c>{"questions":[...], ...}</c>，顺手把总分算准。</summary>
    private static string WrapQuestions(
        List<string> objects, string subject,
        bool partial = false, int found = 0,
        string summary = "", List<string>? weak = null,
        string note = "")
    {
        var arr = new System.Text.Json.Nodes.JsonArray();
        double fullSum = 0, scoreSum = 0;

        foreach (var text in objects)
        {
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(text) is not System.Text.Json.Nodes.JsonObject obj)
                    continue;
                arr.Add(obj);
                fullSum += NumOf(obj, "fullScore", "满分", "分值");
                scoreSum += NumOf(obj, "score", "得分");
            }
            catch { /* 单个对象坏了就跳过，别把整份拖垮 */ }
        }

        var root = new System.Text.Json.Nodes.JsonObject { ["questions"] = arr };
        if (!string.IsNullOrWhiteSpace(subject)) root["subject"] = subject;

        // 总分自己加：模型算总分经常和逐题对不上，得分卡必须以逐题为准
        if (fullSum > 0) root["totalScore"] = fullSum;
        if (scoreSum > 0) root["obtainedScore"] = scoreSum;

        if (weak is { Count: > 0 })
        {
            var wa = new System.Text.Json.Nodes.JsonArray();
            foreach (var w in weak) wa.Add(w);
            root["weakPoints"] = wa;
        }

        if (!string.IsNullOrWhiteSpace(summary)) root["summary"] = summary;

        if (partial)
        {
            root["partial"] = true;
            root["note"] = note.Length > 0
                ? note
                : found > 0
                    ? $"本次只读到 {found} 题就停了，卷面可能还有没分析到的题。可以重跑一次，或者把卷子拆成几段分别导入。"
                    : "这次没能在输出额度内写完，结果可能不完整。";
        }

        return root.ToJsonString();
    }

    private static double NumOf(System.Text.Json.Nodes.JsonObject obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (!obj.TryGetPropertyValue(n, out var v) || v is null) continue;
            if (v is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<double>(out var d)) return d;
            if (double.TryParse(v.ToString(), out var ds)) return ds;
        }
        return 0;
    }

    /// <summary>从顶层读一个字符串字段（比如 subject）。用正则而不是 JSON 解析：截断的 JSON 解析不了，正则照样能读。</summary>
    private static string TopString(string text, string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            text, "\"" + name + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    /// <summary>续读时追加的说明：给已抄题号当锚点，让模型只补后面的题。</summary>
    private static string ContinuationNote(List<string> nos)
    {
        var tail = nos.Count > 14 ? string.Join("、", nos.TakeLast(14)) : string.Join("、", nos);
        var last = nos[^1];

        return $"""

            ——
            重要：上一次输出写到第 {last} 题就被长度限制截断了，这一页还没抄完。
            已经抄到过的题号：{tail}
            这次**只输出第 {last} 题之后的题**，上面这些不要重复，
            questions 数组从「第 {last} 题后面的第一题」开始，字段格式和前面完全一样。
            """;
    }

    private static string? ExtractJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start < 0 || end <= start ? null : text[start..(end + 1)];
    }

    private static string Endpoint(string baseUrl)
    {
        var url = (baseUrl ?? "").Trim().TrimEnd('/');
        if (url.Length == 0) url = "https://api.deepseek.com";

        // 用户可能直接粘了完整的 chat/completions 地址，别拼成两个
        return url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? url
            : url + "/chat/completions";
    }

    /// <summary>
    /// 探针：这个模型 / 这个网关到底认不认 <c>"thinking": {"type": "disabled"}</c>。
    ///
    /// <para>试卷分析的死穴是思考把 8K 输出额度吃光（实测 reasoning=13000 字、content=0）。
    /// 如果服务端支持关思考，抄题这一步就不用思考，速度和成功率立刻正常。认不认只能实测：
    /// 不支持时要么 400，要么被静默忽略（reasoning 照旧很长），两种结果这里都看得出来。</para>
    /// </summary>
    public static async Task<string> ThinkingProbeAsync(AiSettings s, string apiKey, CancellationToken ct)
    {
        var plain = await RawSayAsync(s, apiKey, ct, null);
        var off = await RawSayAsync(s, apiKey, ct, new { type = "disabled" });
        var on = await RawSayAsync(s, apiKey, ct, new { type = "enabled" });
        return $"plain[{plain}] off[{off}] on[{on}]";
    }

    private static async Task<string> RawSayAsync(
        AiSettings s, string apiKey, CancellationToken ct, object? thinking)
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["model"] = s.Model,
                ["messages"] = new[] { new { role = "user", content = "用一句话说明欧姆定律。" } },
                ["max_tokens"] = 300,
                ["temperature"] = 0.2,
                ["stream"] = false
            };
            if (thinking is not null) payload["thinking"] = thinking;

            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(s.BaseUrl));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var res = await Http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!res.IsSuccessStatusCode)
            {
                var head = body.Replace('\n', ' ');
                if (head.Length > 160) head = head[..160];
                return $"http={(int)res.StatusCode} {head}";
            }

            using var doc = JsonDocument.Parse(body);
            var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
            var content = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() ?? "" : "";
            var reasoning = msg.TryGetProperty("reasoning_content", out var rc)
                            && rc.ValueKind == JsonValueKind.String ? rc.GetString() ?? "" : "";

            return $"ms={sw.ElapsedMilliseconds} content={content.Length} reasoning={reasoning.Length}";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name} {ex.Message}";
        }
    }

    private static async Task<AiAnswer> ChatAsync(
        string model, string apiKey, string baseUrl,
        object[] parts, int maxTokens, CancellationToken ct,
        bool allowProbe = true, int retry = 0, bool thinking = true,
        int transientRetry = 0, int emptyRetry = 0, bool salvageReasoning = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[] { new { role = "user", content = parts } },
            ["max_tokens"] = maxTokens,
            ["temperature"] = 0.2,
            ["stream"] = false
        };

        // 关思考只在需要关的时候才带这个键：服务端支持 {"type":"disabled"}
        // （实测 reasoning 直接归零、响应快 2 倍以上），但别的模型/网关不认时可能报错。
        // 要「开着」就不写这个键 —— 默认就是开。
        if (!thinking) payload["thinking"] = new { type = "disabled" };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(baseUrl));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var res = await Http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                var code = (int)res.StatusCode;
                InkProbe.Log($"AI-HTTP fail {code} {Truncate(body, 300)}");

                // 有的网关 / 旧模型不认 "thinking" 参数：去掉它再试一次（仍可能退回普通模式）
                if (!thinking && (code is 400 or 422)
                    && body.Contains("thinking", StringComparison.OrdinalIgnoreCase)
                    && transientRetry < 2)
                {
                    InkProbe.Log("AI-RETRY thinking 参数被拒，去掉后重试");
                    try { await Task.Delay(250, ct); } catch { return AiAnswer.Fail("已取消。"); }
                    return await ChatAsync(model, apiKey, baseUrl, parts, maxTokens, ct,
                        allowProbe: allowProbe, retry: retry, thinking: true,
                        transientRetry: transientRetry + 1, emptyRetry: emptyRetry,
                        salvageReasoning: salvageReasoning);
                }

                // 429 / 5xx / 网关临时抽风：退避后自动重试两次，别让一次抖动就算失败
                if (IsTransientStatus(code) && transientRetry < 2)
                {
                    InkProbe.Log($"AI-RETRY http={code} attempt={transientRetry + 1}");
                    try { await Task.Delay(1200 * (transientRetry + 1), ct); }
                    catch { return AiAnswer.Fail("已取消。"); }
                    return await ChatAsync(model, apiKey, baseUrl, parts, maxTokens, ct,
                        allowProbe: allowProbe, retry: retry, thinking: thinking,
                        transientRetry: transientRetry + 1, emptyRetry: emptyRetry,
                        salvageReasoning: salvageReasoning);
                }

                return AiAnswer.Fail(ExplainError(code, body));
            }

            JsonDocument doc;
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException ex)
            {
                InkProbe.Log($"AI-BAD-JSON {Truncate(body, 200)}");
                return AiAnswer.Fail("服务端返回的不是有效 JSON（可能被网关或代理拦截）。\n\n"
                    + $"内容开头：{Truncate(body, 120)}");
            }
            using var _doc = doc;

            // 正常的 OpenAI 兼容结构；字段缺了就走异常分支，别让它静默返回空
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                InkProbe.Log($"AI-NO-CHOICES {Truncate(body, 200)}");
                var apiErr = ReadErrorMessage(body);
                return AiAnswer.Fail("服务端返回里没有可用的回答。"
                    + (apiErr.Length > 0 ? $"\n\n服务端原话：{apiErr}" : ""));
            }
            var choice = choices[0];
            if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                return AiAnswer.Fail("服务端返回格式异常（缺少 message）。");

            var text = ReadMessageText(message);

            var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String
                ? f.GetString()
                : "";

            if (string.IsNullOrWhiteSpace(text))
            {
                // 思考型模型（deepseek-reasoner / v4-pro 这类）把话全说在 reasoning_content 里、
                // 预算一耗尽 content 就是空串。这时候先看思考内容里有没有已经写好的 JSON，
                // 有就直接拿来用；没有也要把 finish_reason 记下来，不然只能看到一句"返回为空"。
                var reasoning = message.TryGetProperty("reasoning_content", out var rc)
                                && rc.ValueKind == JsonValueKind.String ? rc.GetString() : null;

                InkProbe.Log($"AI-EMPTY model={model} finish={finish} "
                            + $"content={text?.Length ?? 0} reasoning={reasoning?.Length ?? 0} "
                            + $"usage={UsageText(doc.RootElement)}");

                if (!string.IsNullOrWhiteSpace(reasoning))
                {
                    var salvaged = ExtractJson(reasoning);
                    if (salvaged is not null && salvaged.Contains("\"questions\""))
                        return new AiAnswer(true, salvaged, null);

                    // 非 JSON 场景（解题 / 抄题）：服务端把正文都写在思考里、但已经正常收尾，
                    // 把思考内容兜底返回，总比直接判失败强
                    if (salvageReasoning && finish != "length")
                        return new AiAnswer(true, reasoning.Trim(), null, finish ?? "");
                }

                // 思考把额度吃光 / 输出被截断：自动加预算重试一次（上限 8000，避免超过网关上限）
                if (finish == "length" && emptyRetry == 0 && maxTokens < 8000)
                {
                    var bigger = Math.Min(8000, Math.Max(maxTokens * 2, 4096));
                    InkProbe.Log($"AI-RETRY empty-length max_tokens {maxTokens}->{bigger}");
                    return await ChatAsync(model, apiKey, baseUrl, parts, bigger, ct,
                        allowProbe: allowProbe, retry: retry, thinking: false,
                        transientRetry: transientRetry, emptyRetry: 1,
                        salvageReasoning: salvageReasoning);
                }

                return new AiAnswer(false, "", finish == "length"
                    ? "模型把输出额度全用在了思考过程上，正文没有返回。可以稍后再试；"
                      + "如果是在分析试卷，把这一页拆成上下两半分别导入会更稳。"
                    : $"模型返回了空内容（finish_reason={finish}）。换个时间再试一次。",
                    finish ?? "");
            }

            return new AiAnswer(true, text.Trim(), null, finish ?? "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return AiAnswer.Fail("已取消。");
        }
        catch (OperationCanceledException)
        {
            if (transientRetry < 1)
            {
                InkProbe.Log("AI-RETRY timeout");
                return await ChatAsync(model, apiKey, baseUrl, parts, maxTokens, ct,
                    allowProbe: allowProbe, retry: retry, thinking: thinking,
                    transientRetry: transientRetry + 1, emptyRetry: emptyRetry,
                    salvageReasoning: salvageReasoning);
            }
            return AiAnswer.Fail("请求超时（120 秒）。网络太慢或服务繁忙，稍后再试。");
        }
        catch (HttpRequestException ex) when (retry == 0 && IsTransientTls(ex))
        {
            // TLS 半路被切断基本是瞬时的（大请求体上传时尤其常见），重试一次通常就过去了；
            // 直接抛给用户的话，看到的只是一句「连不上」。
            InkProbe.Log($"AI-RETRY {ex.GetType().Name} {ex.Message}");
            try { await Task.Delay(900, ct); } catch { return AiAnswer.Fail("已取消。"); }
            return await ChatAsync(model, apiKey, baseUrl, parts, maxTokens, ct,
                allowProbe: allowProbe, retry: retry + 1, thinking: thinking,
                transientRetry: transientRetry, emptyRetry: emptyRetry,
                salvageReasoning: salvageReasoning);
        }
        catch (Exception ex) when (allowProbe && ex is HttpRequestException or IOException)
        {
            // 传图时才会走到这里：一百多 KB 的 base64 正往上灌，服务端却已经拒绝了
            // （Key 不对 / 余额不足 / 被网关拦），连接一断就只剩一句含糊的
            // "The response ended prematurely"，用户会跑去查网络。
            //
            // 所以再发一条最小的纯文字请求问清真相：能答话说明是图片那一步断了，
            // 答不上话就直接把它的真实原因（比如「Key 无效」）端给用户。
            var inner = ex.InnerException;
            InkProbe.Log($"AI-NET send-fail {ex.GetType().Name} {ex.Message}" +
                         (inner is null ? "" : $" | inner={inner.GetType().Name}: {inner.Message}"));

            var probe = await ChatAsync(model, apiKey, baseUrl,
                [new { type = "text", text = "ping" }], 8, ct, allowProbe: false,
                thinking: false);

            if (!probe.Ok) return probe;

            return AiAnswer.Fail("图片没能发出去：连接在中途断了。\n\n"
                + "Key 是有效的（刚用一句话请求验证过），问题多半在网络 —— "
                + "换一个网络（比如手机热点）再试一次。");
        }
        catch (HttpRequestException ex)
        {
            // 内层/状态码一定要记：默认文案只有一句 "An error occurred while sending the request"，
            // 排不出是 DNS、TLS、代理还是一半断开
            var inner = ex.InnerException;
            var chain = inner is null ? "" : $" | inner={inner.GetType().Name}: {inner.Message}";
            if (inner?.InnerException is { } deeper)
                chain += $" | {deeper.GetType().Name}: {deeper.Message}";

            InkProbe.Log($"AI-NET fail {ex.Message}{chain} status={ex.StatusCode}");
            return AiAnswer.Fail($"连不上服务器：{ex.Message}\n\n"
                + "检查一下网络，或者代理设置。");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-CLIENT fail {ex.GetType().Name} {ex.Message}");
            return AiAnswer.Fail($"{ex.GetType().Name}：{ex.Message}");
        }
    }

    /// <summary>TLS 断链 / 连接重置这类「再试一次就好」的错，逐层扒内层异常找关键词。</summary>
    private static bool IsTransientTls(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var m = e.Message;
            if (m.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                || m.Contains("EOF", StringComparison.OrdinalIgnoreCase)
                || m.Contains("premature", StringComparison.OrdinalIgnoreCase)
                || m.Contains("reset", StringComparison.OrdinalIgnoreCase)
                || m.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsTransientStatus(int code) =>
        code is 408 or 409 or 425 or 429 or 500 or 502 or 503 or 504;

    /// <summary>
    /// 取 message.content 的文字。兼容两种常见返回：
    /// ① 普通字符串；② 多模态数组 [{type:"text", text:"..."}]（部分网关/新版模型会这样返回）。
    /// </summary>
    private static string? ReadMessageText(JsonElement message)
    {
        if (message.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String) return content.GetString();
            if (content.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(part.GetString());
                    }
                    else if (part.ValueKind == JsonValueKind.Object
                             && part.TryGetProperty("text", out var t)
                             && t.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(t.GetString());
                    }
                }
                return sb.Length > 0 ? sb.ToString() : null;
            }
        }

        if (message.TryGetProperty("text", out var alt) && alt.ValueKind == JsonValueKind.String)
            return alt.GetString();
        return null;
    }

    private static string UsageText(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return "-";

        var parts = new List<string>();
        foreach (var (key, label) in new[]
                 {
                     ("prompt_tokens", "in"), ("completion_tokens", "out"),
                     ("total_tokens", "all")
                 })
        {
            if (u.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number)
                parts.Add($"{label}={v.GetRawText()}");
        }
        return parts.Count == 0 ? "-" : string.Join(",", parts);
    }

    /// <summary>把 HTTP 状态码翻译成人话 —— 用户看到「401」只会一头雾水。</summary>
    private static string ExplainError(int code, string body)
    {
        var detail = ReadErrorMessage(body);
        var tail = detail.Length > 0 ? $"\n\n服务端原话：{detail}" : "";

        return code switch
        {
            401 or 403 => "Key 无效或已被停用。请到 platform.deepseek.com 重新复制一次 Key。" + tail,
            402 => "账户余额不足，先充值再用。" + tail,
            404 => "接口地址不对，检查设置里的服务地址是否为 https://api.deepseek.com。" + tail,
            429 => "请求太频繁，等十几秒再试。" + tail,
            500 or 502 or 503 or 504 => "服务端暂时故障，过一会儿再试。" + tail,
            _ => $"请求失败（HTTP {code}）。" + tail
        };
    }

    private static string ReadErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object
                    && err.TryGetProperty("message", out var msg))
                    return Truncate(msg.GetString() ?? "", 200);

                if (err.ValueKind == JsonValueKind.String)
                    return Truncate(err.GetString() ?? "", 200);
            }
        }
        catch
        {
            // 不是 json（网关错误页之类），直接给原文
        }

        return Truncate(body, 200);
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
