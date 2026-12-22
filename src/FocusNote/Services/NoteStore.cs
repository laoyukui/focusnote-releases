using System.Text;

namespace FocusNote.Services;

/// <summary>
/// 墨迹的落盘格式：<c>notes\&lt;笔记Id&gt;.fnote</c>。
///
/// 早先按 PDF 路径的哈希存 sidecar，那套逻辑有个致命问题：
/// PDF 换个位置、改个名字，批注就找不回来了。
/// 现在笔记在库里有了稳定的 Id，文件名就跟着 Id 走，跟源文件彻底解绑。
///
/// 文件内容：魔数 FNOTE1 + 版本 + 页数 + 每页 ISF 长度与字节。
/// ISF 由 InkStrokeContainer.SaveAsync 产生，自带笔刷属性，重新加载后无需还原工具状态。
///
/// 版本 2 起每页多一段文字对象（手写美化后的字体文字）。读的时候按版本分支，
/// 旧文件（只有 ISF）照常能打开，只是页面上的文字对象为空。
///
/// 版本 3 起每页再多一段图片对象（几何 + 图片文件名）。图片本身的字节在
/// <c>images\&lt;笔记Id&gt;\</c> 下单独存，这里只有几十字节的元数据——
/// 自动保存每次都会重写整份 fnote，把照片塞进来等于每几秒写几 MB。
///
/// 版本 5 起每页再多一段胶带对象（0.9.29）。同样是几十字节的几何 JSON：
/// 胶带只是盖在墨迹上的一块贴纸，掀开之后底下的笔迹原样还在。
///
/// 版本 7 起每页再多一段「页面留白」（1.1.0）：四条边的 DIP + 留白区的纸型。
/// 老文件（v6 及以前）读进来就是四边为 0，页面和以前一模一样。
/// </summary>
public static class NoteStore
{
    private const uint Magic = 0x464E5431; // "FNT1"
    private const int Version = 7;
    private const int Version6 = 6;
    private const int Version5 = 5;
    private const int Version4 = 4;
    private const int Version3 = 3;
    private const int Version2 = 2;
    private const int Version1 = 1;

    /// <summary>读出来的一整本：每页笔迹 + 每页文字对象 + 每页图片（下标一一对应）。</summary>
    public sealed class NoteFile
    {
        public List<byte[]?> Pages { get; } = [];
        public List<List<TextObject>> Texts { get; } = [];
        public List<List<ImageObject>> Images { get; } = [];

        /// <summary>每页的图层（v4）。v1~v3 读进来是每页单图层「图层 1」。</summary>
        public List<List<StoredLayer>> Layers { get; } = [];

        /// <summary>每页的胶带（v5）。v1~v4 读进来是空表。</summary>
        public List<List<TapeObject>> Tapes { get; } = [];

        /// <summary>每页插入的空白带（v6）。v1~v5 读进来是空表。</summary>
        public List<List<PageBand>> Bands { get; } = [];

        /// <summary>每页的四边留白（v7）。v1~v6 读进来是全 0。</summary>
        public List<PageMargin> Margins { get; } = [];

        /// <summary>每页留白区的纸型（v7）。v1~v6 读进来是空白。</summary>
        public List<string> MarginPapers { get; } = [];

        public int Count => Pages.Count;
    }

    /// <summary>
    /// 一个图层的落盘形态。Id 全局唯一（Guid），撤销/调序/删除后仍能对齐。
    /// v1~v3 的「每页单个 ISF」读进来等价于单图层。
    /// Ink 可写：落盘时要把容器里最新的墨迹写回来。
    /// </summary>
    public sealed class StoredLayer
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Visible { get; set; } = true;
        public byte[]? Ink { get; set; }
    }

    public static string PathFor(string noteId) =>
        Path.Combine(NoteLibrary.Current.NotesDir, noteId + ".fnote");

    /// <summary>
    /// 老版本的批注落在 annotations\{PDF 路径哈希}.fnote。
    /// 导入 PDF 时用它做一次性迁移，免得用户升级之后以前的批注凭空消失。
    /// </summary>
    public static string LegacyPathFor(string pdfPath)
    {
        var key = pdfPath.Trim().ToLowerInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var name = Convert.ToHexString(hash)[..24];

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FocusNote", "annotations", name + ".fnote");
    }

    public static void Save(string noteId, IReadOnlyList<byte[]?> pages,
                            IReadOnlyList<List<TextObject>>? texts = null,
                            IReadOnlyList<List<ImageObject>>? images = null,
                            IReadOnlyList<List<StoredLayer>>? layers = null,
                            IReadOnlyList<List<TapeObject>>? tapes = null,
                            IReadOnlyList<List<PageBand>>? bands = null,
                            IReadOnlyList<PageMargin>? margins = null,
                            IReadOnlyList<string>? marginPapers = null)
    {
        var target = PathFor(noteId);
        var temp = target + ".tmp";

        using (var stream = File.Create(temp))
        using (var writer = new BinaryWriter(stream, Encoding.UTF8))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(pages.Count);

            for (var i = 0; i < pages.Count; i++)
            {
                // ---- 图层（v4）。v1~v3 时 layers 为 null，这里退化成单图层 ----
                var pageLayers = layers is not null && i < layers.Count
                    ? layers[i]
                    : SingleLayerFrom(pages[i]);

                writer.Write(pageLayers.Count);
                foreach (var layer in pageLayers)
                {
                    writer.Write(layer.Id);
                    writer.Write(layer.Name);
                    writer.Write(layer.Visible);

                    var ink = layer.Ink ?? [];
                    writer.Write(ink.Length);
                    if (ink.Length > 0) writer.Write(ink);
                }

                var text = texts is not null && i < texts.Count ? TextStore.Serialize(texts[i]) : [];
                writer.Write(text.Length);
                if (text.Length > 0) writer.Write(text);

                var image = images is not null && i < images.Count ? ImageStore.Serialize(images[i]) : [];
                writer.Write(image.Length);
                if (image.Length > 0) writer.Write(image);

                // 胶带（v5）：和图片一样是几十字节的几何 JSON
                var tape = tapes is not null && i < tapes.Count ? TapeStore.Serialize(tapes[i]) : [];
                writer.Write(tape.Length);
                if (tape.Length > 0) writer.Write(tape);

                // 空白书写区（v6）：几条 (At, H)，纯数值，直接二进制写
                var pageBands = bands is not null && i < bands.Count ? bands[i] : [];
                writer.Write(pageBands.Count);
                foreach (var band in pageBands)
                {
                    writer.Write(band.At);
                    writer.Write(band.H);
                }

                // 页面留白（v7）：四条边的 DIP + 留白区纸型
                var margin = margins is not null && i < margins.Count ? margins[i] : PageMargin.None;
                writer.Write(margin.L);
                writer.Write(margin.T);
                writer.Write(margin.R);
                writer.Write(margin.B);
                writer.Write(marginPapers is not null && i < marginPapers.Count
                    ? marginPapers[i]
                    : PaperKind.Blank);
            }
        }

        // 先写临时文件再替换，避免写到一半崩溃留下坏档
        File.Move(temp, target, overwrite: true);
    }

    /// <summary>没有图层数据时的兜底：把单页 ISF 包成一层「图层 1」。</summary>
    private static List<StoredLayer> SingleLayerFrom(byte[]? isf) =>
    [
        new StoredLayer
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "图层 1",
            Visible = true,
            Ink = isf is { Length: > 0 } ? isf : null
        }
    ];

    /// <summary>
    /// 读回每页的 ISF 与文字对象。这里**不校验页数**：空白笔记会随着书写不断追加页，
    /// 存档里的页数比当前页数少是正常状态，早先那版「页数对不上就丢弃」会直接把笔迹弄丢。
    /// 文件里的页数比当前多时，多出来的部分由调用方忽略。
    /// </summary>
    public static NoteFile? Load(string noteId)
    {
        try
        {
            var path = PathFor(noteId);
            if (!File.Exists(path)) return null;

            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);

            if (reader.ReadUInt32() != Magic) return null;

            var version = reader.ReadInt32();
            if (version is not (Version or Version6 or Version5 or Version4 or Version3 or Version2 or Version1))
                return null;

            var count = reader.ReadInt32();

            // 明显不合理的页数说明文件已经坏了，当作没有墨迹，别去分配几个 G
            if (count < 0 || count > 5000) return null;

            var file = new NoteFile();

            for (var i = 0; i < count; i++)
            {
                // ---- 图层（v4）或单页 ISF（v1~v3）----
                if (version >= Version4)
                {
                    var layerCount = reader.ReadInt32();
                    if (layerCount < 0 || layerCount > 256) return null;

                    var layers = new List<StoredLayer>(layerCount);
                    for (var k = 0; k < layerCount; k++)
                    {
                        var id = reader.ReadString();
                        var name = reader.ReadString();
                        var visible = reader.ReadBoolean();

                        var inkLen = reader.ReadInt32();
                        if (inkLen < 0 || inkLen > stream.Length) return null;
                        var ink = inkLen > 0 ? reader.ReadBytes(inkLen) : null;

                        layers.Add(new StoredLayer
                        {
                            Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id,
                            Name = string.IsNullOrEmpty(name) ? $"图层 {k + 1}" : name,
                            Visible = visible,
                            Ink = ink
                        });
                    }

                    file.Layers.Add(layers);
                    file.Pages.Add(layers.Count > 0 ? layers[0].Ink : null);
                }
                else
                {
                    var length = reader.ReadInt32();
                    if (length < 0 || length > stream.Length) return null;
                    var isf = length > 0 ? reader.ReadBytes(length) : null;
                    file.Pages.Add(isf);
                    file.Layers.Add(
                    [
                        new StoredLayer
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            Name = "图层 1",
                            Visible = true,
                            Ink = isf is { Length: > 0 } ? isf : null
                        }
                    ]);
                }

                if (version < 2)
                {
                    file.Texts.Add([]);
                    file.Images.Add([]);
                    file.Tapes.Add([]);
                    file.Bands.Add([]);
                    file.Margins.Add(PageMargin.None);
                    file.MarginPapers.Add(PaperKind.Blank);
                    continue;
                }

                var textLength = reader.ReadInt32();
                if (textLength < 0 || textLength > stream.Length) return null;

                file.Texts.Add(textLength > 0
                    ? TextStore.Deserialize(reader.ReadBytes(textLength))
                    : []);

                if (version < 3)
                {
                    file.Images.Add([]);
                    file.Tapes.Add([]);
                    file.Bands.Add([]);
                    file.Margins.Add(PageMargin.None);
                    file.MarginPapers.Add(PaperKind.Blank);
                    continue;
                }

                var imageLength = reader.ReadInt32();
                if (imageLength < 0 || imageLength > stream.Length) return null;

                file.Images.Add(imageLength > 0
                    ? ImageStore.Deserialize(reader.ReadBytes(imageLength))
                    : []);

                if (version < 5)
                {
                    file.Tapes.Add([]);
                    file.Bands.Add([]);
                    file.Margins.Add(PageMargin.None);
                    file.MarginPapers.Add(PaperKind.Blank);
                    continue;
                }

                var tapeLength = reader.ReadInt32();
                if (tapeLength < 0 || tapeLength > stream.Length) return null;

                file.Tapes.Add(tapeLength > 0
                    ? TapeStore.Deserialize(reader.ReadBytes(tapeLength))
                    : []);

                if (version < Version6)
                {
                    file.Bands.Add([]);
                    file.Margins.Add(PageMargin.None);
                    file.MarginPapers.Add(PaperKind.Blank);
                    continue;
                }

                var bandCount = reader.ReadInt32();
                if (bandCount < 0 || bandCount > 64) return null;

                var bands = new List<PageBand>(bandCount);
                for (var k = 0; k < bandCount; k++)
                    bands.Add(new PageBand { At = reader.ReadDouble(), H = reader.ReadDouble() });

                file.Bands.Add(bands);

                // ---- 页面留白（v7）----
                if (version < Version)
                {
                    file.Margins.Add(PageMargin.None);
                    file.MarginPapers.Add(PaperKind.Blank);
                    continue;
                }

                file.Margins.Add(new PageMargin
                {
                    L = reader.ReadDouble(),
                    T = reader.ReadDouble(),
                    R = reader.ReadDouble(),
                    B = reader.ReadDouble()
                }.Clamped());

                var marginPaper = reader.ReadString();
                file.MarginPapers.Add(PaperKind.CleanMargin(marginPaper));
            }

            return file;
        }
        catch
        {
            // 损坏的墨迹文件不应阻断笔记打开
            return null;
        }
    }
}
