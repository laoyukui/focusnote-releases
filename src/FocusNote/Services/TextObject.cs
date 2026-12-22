using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusNote.Services;

/// <summary>
/// 美化后的文字对象：一段被识别出来、用字体重新渲染的手写笔迹。
///
/// 它替代原来的笔画存在页面上——原来的笔迹在美化时就从墨迹层删掉了，
/// 所以同一块内容不会既是笔迹又是文字（否则会出现重影，也没法撤销得干净）。
/// 坐标是页内 DIP，跟墨迹同一套坐标系，缩放走页面的 PageZoom，不需要换算。
/// </summary>
public sealed class TextObject
{
    [JsonPropertyName("t")] public string Text { get; set; } = "";

    /// <summary>文本框左上角（页内 DIP）。</summary>
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }

    [JsonPropertyName("w")] public double Width { get; set; }
    [JsonPropertyName("h")] public double Height { get; set; }

    [JsonPropertyName("fs")] public double FontSize { get; set; }

    /// <summary>字体族名，取自 <see cref="BeautifyFonts"/>（XAML 里直接当 FontFamily 用）。</summary>
    [JsonPropertyName("f")] public string Font { get; set; } = "STKaiti";

    /// <summary>ARGB，跟着原笔迹的颜色走，红笔写的变红字。</summary>
    [JsonPropertyName("c")] public uint Argb { get; set; } = 0xFF1E1B17;

    /// <summary>
    /// 这一行被替换掉的**原笔迹**（ISF）。
    ///
    /// 美化会把原笔迹从墨迹层删掉，不在这里备份的话，「还原为手写」就只剩
    /// Ctrl+Z 一条路——一旦存盘、撤销栈清空，原笔迹就彻底没了。
    /// 老存档（只存了文字的）没有这个字段，还原时按「没有原笔迹」跳过。
    /// </summary>
    [JsonPropertyName("s")] public byte[]? Strokes { get; set; }

    [JsonIgnore]
    public Windows.UI.Color Color => Windows.UI.Color.FromArgb(
        (byte)(Argb >> 24), (byte)(Argb >> 16), (byte)(Argb >> 8), (byte)Argb);

    /// <summary>
    /// 渲染后的真实宽高（DIP），由 <c>RenderTexts</c> 量完回填。
    /// 存档里的 Width/Height 是识别时按字号估的，字体不同会差一截；
    /// 命中测试、套索选中、缩放锚点都需要真实尺寸，用这个而不是 Width。
    /// </summary>
    [JsonIgnore] public double RenderWidth { get; set; }
    [JsonIgnore] public double RenderHeight { get; set; }

    /// <summary>
    /// 新版排版快照：最初允许占用的横向空间，以及未因换字体而缩放前的字号。
    /// 字体切换时从这两个值重新量真实字宽，而不是在当前已经缩小的字号上越缩越小。
    /// 老存档没有这两个字段时为 0，渲染时用当时的 Width/FontSize 回填。
    /// </summary>
    [JsonPropertyName("fw")] public double FitWidth { get; set; }
    [JsonPropertyName("ffs")] public double FitFontSize { get; set; }

    /// <summary>
    /// RenderTexts 用真实字体逐字量出的增量宽度（DIP，含 kerning 的累计差）。
    /// 不落盘：它依赖本机字体；命中测试优先用它，而不是半角/全角估算。
    /// </summary>
    [JsonIgnore] public double[]? RenderAdvances { get; set; }

    /// <summary>参与几何判定的宽度：优先用渲染出来的，没有就退回存档值。</summary>
    [JsonIgnore] public double BoxWidth =>
        RenderWidth > 0 ? RenderWidth : Math.Max(Width, FontSize);

    [JsonIgnore] public double BoxHeight =>
        RenderHeight > 0 ? RenderHeight : Math.Max(Height, FontSize);

    /// <summary>
    /// 一个字符占的横向宽度（DIP）。中日韩字符按 1 em，半角按 0.5 em。
    /// 只是估算——真实宽度要问字体，但够用来判断「点到第几个字」。
    /// </summary>
    public static double CharWidth(char ch, double fontSize) =>
        ch < 0x2E80 ? fontSize * 0.5 : fontSize;

    /// <summary>
    /// 逐字的横向区间（页内 DIP），从左到右。
    /// 用存下来的总宽校准比例：字体实际宽度和 1 em 估算有偏差时，
    /// 不校准的话越往后偏得越多，最后几个字永远点不中。
    /// </summary>
    public List<(double L, double R)> CharSpans()
    {
        var spans = new List<(double, double)>(Text.Length);
        var em = FontSize > 0 ? FontSize : 16;

        // 新版：以 RenderTexts 实测的逐字增量定位。旧估算在比例字体的 Latin/数字上
        // 可以偏几十个百分点，会让“擦一个字/改一个字”命中邻字；有真实度量时不再使用它。
        if (RenderAdvances is { Length: > 0 } advances && advances.Length == Text.Length)
        {
            var measuredTotal = advances.Sum();
            if (measuredTotal > 1e-9)
            {
                var scaleMeasured = RenderWidth > 0 ? RenderWidth / measuredTotal : 1.0;
                var gx = X;
                for (var i = 0; i < advances.Length; i++)
                {
                    var w = Math.Max(0, advances[i]) * scaleMeasured;
                    spans.Add((gx, gx + w));
                    gx += w;
                }
                return spans;
            }
        }

        var total = 0.0;
        foreach (var ch in Text) total += CharWidth(ch, em);
        if (total <= 0) return spans;

        var scale = Width > 0 ? Width / total : 1.0;
        var x = X;

        foreach (var ch in Text)
        {
            var w = CharWidth(ch, em) * scale;
            spans.Add((x, x + w));
            x += w;
        }

        return spans;
    }

    /// <summary>
    /// 橡皮落在横坐标 <paramref name="x"/> 时压到的是第几个字。
    /// 只认「中心线所在的那一个字」：橡皮直径 24 DIP、汉字才 20 来 DIP 宽，
    /// 按「与圆相交」判会一次点掉两个，用户说的是「一个字一个字擦」，不是「一擦一大片」。
    /// </summary>
    public int HitChar(double x)
    {
        var spans = CharSpans();
        if (spans.Count == 0) return -1;

        for (var i = 0; i < spans.Count; i++)
            if (x >= spans[i].L && x < spans[i].R) return i;

        // 落在行首之前 / 行尾之后：夹到最近的端字
        return x < spans[0].L ? 0 : spans.Count - 1;
    }

    /// <summary>
    /// 去掉 <paramref name="remove"/> 里的字符，返回剩下的**若干段**（原对象不动）。
    /// 全都删完就返回空列表。
    ///
    /// 拆成段而不是挤成一段：擦掉中间一个字以后，左边和右边应该留在原位，
    /// 不能让右半个往左跳一格。
    ///
    /// 段对象**不带原笔迹备份**（<see cref="Strokes"/> = null）：一行被手动删过字之后，
    /// 那份备份对应的是「擦之前整行」的手写，还原回去等于把删掉的字又变回来了。
    /// </summary>
    public List<TextObject> Without(IReadOnlyCollection<int> remove)
    {
        var result = new List<TextObject>(2);

        if (remove.Count == 0)
        {
            result.Add(Clone());
            return result;
        }

        var spans = CharSpans();
        var skip = new HashSet<int>(remove);

        var start = -1;
        for (var i = 0; i <= Text.Length; i++)
        {
            var keep = i < Text.Length && !skip.Contains(i);

            if (keep)
            {
                if (start < 0) start = i;
                continue;
            }

            if (start < 0) continue;

            // [start, i) 这一段保留
            var piece = Text[start..i];

            // 去掉首尾空格，位置跟着裁：只裁文本不挪 X，那半格的空白会留在原地
            var lead = 0;
            while (lead < piece.Length && char.IsWhiteSpace(piece[lead])) lead++;

            var trail = piece.Length;
            while (trail > lead && char.IsWhiteSpace(piece[trail - 1])) trail--;

            var trimmed = piece[lead..trail];
            if (trimmed.Length > 0)
            {
                var l = start + lead < spans.Count ? spans[start + lead].L : X;
                var r = start + trail - 1 < spans.Count && start + trail - 1 >= 0
                    ? spans[start + trail - 1].R
                    : l + trimmed.Length * FontSize;

                result.Add(new TextObject
                {
                    Text = trimmed,
                    X = l,
                    Y = Y,
                    Width = Math.Max(1, r - l),
                    Height = Height,
                    FontSize = FontSize,
                    Font = Font,
                    Argb = Argb,
                    FitWidth = Math.Max(1, r - l),
                    FitFontSize = FontSize
                });
            }

            start = -1;
        }

        return result;
    }

    public TextObject Clone() => new()
    {
        Text = Text, X = X, Y = Y, Width = Width, Height = Height,
        FontSize = FontSize, Font = Font, Argb = Argb, Strokes = Strokes,
        // 量出来的尺寸也要带上：缩放/搬动时拿快照重算，丢了它就退回存档里的估算值，
        // 字会被越缩越扁
        RenderWidth = RenderWidth, RenderHeight = RenderHeight,
        FitWidth = FitWidth, FitFontSize = FitFontSize,
        RenderAdvances = RenderAdvances
    };
}

/// <summary>页面文字对象的落盘 / 读回。整页一个 JSON 数组，没有文字时写空数组。</summary>
public static class TextStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        // 笔迹存档是用户数据，出问题要能看懂；但体积优先，不要缩进
        WriteIndented = false
    };

    public static byte[] Serialize(IReadOnlyList<TextObject>? texts)
    {
        if (texts is null || texts.Count == 0) return [];
        return JsonSerializer.SerializeToUtf8Bytes(texts, Options);
    }

    public static List<TextObject> Deserialize(byte[]? data)
    {
        if (data is null || data.Length == 0) return [];

        try
        {
            return JsonSerializer.Deserialize<List<TextObject>>(data, Options) ?? [];
        }
        catch
        {
            // 文字块损坏不该让整页笔迹打不开
            return [];
        }
    }
}

/// <summary>
/// 美化可选字体。只认 Windows 自带 / Office 常见的中文字体，按字体文件名探测存在性，
/// 不存在的直接从菜单里去掉——列出来选了却没反应比少列几个更糟。
/// </summary>
public static class BeautifyFonts
{
    /// <summary>
    /// Uri 非空 = 随应用内置（走 ms-appx，不需要系统安装）；BundleFile 是它在 Assets\Fonts 下的文件名。
    /// 系统字体两项都为空，按 File 在 Windows\Fonts 下探测。
    /// </summary>
    public sealed record Candidate(string Family, string File, string Label,
                                   string? Uri = null, string? BundleFile = null);

    // 0.9.93：字体精简到 5 个（用户明确指定，别再往回加宋/黑/隶/仿宋那一堆）。
    // 顺序就是菜单顺序，第一项同时是默认字体——华文楷体在 Office 环境里几乎都有，
    // 真没有时下一项（内置站酷）会自然顶上。
    private static readonly Candidate[] Candidates =
    [
        new("STKaiti",         "STKAITI.TTF",  "华文楷体"),
        new("STXingkai",       "STXINGKA.TTF", "华文行楷"),
        // 0.9.63：内置字体，SIL OFL 开源授权，可随买断软件分发。
        // 与竞品触点笔记同款；本机没装也能用，存档换机器不丢字体。
        new("ZCOOL KuaiLe",    "", "站酷快乐体",
            "ms-appx:///Assets/Fonts/ZCOOLKuaiLe-Regular.ttf#ZCOOL KuaiLe", "ZCOOLKuaiLe-Regular.ttf"),
        new("Ma Shan Zheng",   "", "马善政楷书",
            "ms-appx:///Assets/Fonts/MaShanZheng-Regular.ttf#Ma Shan Zheng", "MaShanZheng-Regular.ttf"),
        new("LXGW WenKai Lite","", "霞鹜文楷",
            "ms-appx:///Assets/Fonts/LXGWWenKaiLite-Regular.ttf#LXGW WenKai Lite", "LXGWWenKaiLite-Regular.ttf")
    ];

    /// <summary>本机装了的候选，按上面的顺序（华文楷体在最前，是默认）。</summary>
    public static IReadOnlyList<Candidate> Installed { get; } = Probe();

    public static string DefaultFamily =>
        Installed.Count > 0 ? Installed[0].Family : "STKaiti";

    /// <summary>字体族名 → 中文显示名；不认识的原样返回。</summary>
    public static string LabelOf(string family)
    {
        foreach (var c in Candidates)
            if (string.Equals(c.Family, family, StringComparison.OrdinalIgnoreCase))
                return c.Label;
        return family;
    }

    /// <summary>存档里的字体可能来自另一台机器，本机没有就退回默认。</summary>
    public static string Resolve(string family)
    {
        foreach (var c in Installed)
            if (string.Equals(c.Family, family, StringComparison.OrdinalIgnoreCase))
                return c.Family;
        return DefaultFamily;
    }

    /// <summary>
    /// XAML TextBlock 真正要用的 FontFamily 字符串。内置的返回 ms-appx URI（后面带 #族名），
    /// 系统的仍返回族名。存档里只存族名，换机器后内置字体照样能显示。
    /// </summary>
    public static string XamlFamily(string family)
    {
        foreach (var c in Installed)
            if (string.Equals(c.Family, family, StringComparison.OrdinalIgnoreCase))
                return c.Uri ?? c.Family;
        return Candidates[0].Family;
    }

    private static IReadOnlyList<Candidate> Probe()
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        var appFonts = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts");
        var list = new List<Candidate>();

        foreach (var c in Candidates)
        {
            try
            {
                if (c.Uri is not null)
                {
                    // 内置字体：文件随包复制到 exe 目录才算可用。
                    // 顺手做一次 GDI 私有注册，让 PDF 导出的 XFont 也能按族名找到它。
                    var path = Path.Combine(appFonts, c.BundleFile!);
                    if (File.Exists(path))
                    {
                        list.Add(c);
                        RegisterPrivateFont(path);
                    }
                }
                else if (File.Exists(Path.Combine(dir, c.File))) list.Add(c);
            }
            catch
            {
                // 探测失败就当没装，不影响其它字体
            }
        }

        // 一个都没探到（极简系统 + 内置字体文件也被删）也得能跑：
        // 兜底优先内置字体（随包走，不依赖系统装没装），实在没有才退回顺序第一项，
        // 至少菜单不是空的，也不会列一个「选了没反应」的系统字体。
        if (list.Count > 0) return list;
        var bundled = Candidates.FirstOrDefault(c => c.Uri is not null);
        return bundled is null ? [Candidates[0]] : [bundled];
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int AddFontResourceEx(string fontPath, uint flags, IntPtr reserved);

    private const uint FR_PRIVATE = 0x10;
    private const uint FR_NOT_ENUM = 0x20;

    private static void RegisterPrivateFont(string path)
    {
        // FR_PRIVATE：只对当前进程生效，不写注册表、不污染用户的系统字体列表。
        // FR_NOT_ENUM：不出现在字体枚举里（XAML 用 ms-appx URI，不需要枚举）。
        // PDFsharp 1.50 走 GDI，私有注册后 new XFont("族名") 就能解析。
        AddFontResourceEx(path, FR_PRIVATE | FR_NOT_ENUM, IntPtr.Zero);
    }
}
