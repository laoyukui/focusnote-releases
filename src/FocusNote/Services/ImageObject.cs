using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusNote.Services;

/// <summary>
/// 页面上的一张图片。
///
/// 几何用「中心点 + 未旋转尺寸 + 旋转角」表示，而不是左上角 + 宽高：
/// 旋转后左上角会跑到纸外面去，中心点则永远待在图上，拖动、缩放、旋转
/// 三种操作都能围绕同一点算，互不干扰。
///
/// 坐标和墨迹一样是页内 DIP，缩放跟随页面 PageZoom，不需要任何换算。
/// </summary>
public sealed class ImageObject
{
    /// <summary>图片文件名（存在 images/&lt;笔记Id&gt;/ 下）。只存文件名，不存绝对路径——
    /// 库目录换个位置（换电脑、还原备份）时绝对路径必然失效。</summary>
    [JsonPropertyName("f")] public string File { get; set; } = "";

    /// <summary>中心点（页内 DIP）。</summary>
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }

    /// <summary>未旋转时的显示宽高（页内 DIP）。</summary>
    [JsonPropertyName("w")] public double W { get; set; }
    [JsonPropertyName("h")] public double H { get; set; }

    /// <summary>顺时针旋转角度（度，0~360）。</summary>
    [JsonPropertyName("a")] public double Angle { get; set; }

    /// <summary>原图像素宽高。只在会话里用，不落盘（重新打开时按需再量）。</summary>
    [JsonIgnore] public int NaturalW { get; set; }
    [JsonIgnore] public int NaturalH { get; set; }

    /// <summary>所属笔记 Id。运行期由页面填进来，用来定位 images 目录。</summary>
    [JsonIgnore] public string NoteId { get; set; } = "";

    [JsonIgnore] public string FullPath => ImageLibrary.PathOf(NoteId, File);

    /// <summary>四个角在页面坐标系里的位置：0=左上 1=右上 2=右下 3=左下（按未旋转框的固有顺序）。</summary>
    public Windows.Foundation.Point Corner(int i)
    {
        var hw = W / 2;
        var hh = H / 2;

        var (ux, uy) = i switch
        {
            0 => (-hw, -hh),
            1 => (hw, -hh),
            2 => (hw, hh),
            _ => (-hw, hh)
        };

        var (rx, ry) = Rotate(ux, uy, Angle);
        return new Windows.Foundation.Point(X + rx, Y + ry);
    }

    /// <summary>绕原点旋转一个向量（角度制，顺时针为正，和 RotateTransform 同向）。</summary>
    public static (double X, double Y) Rotate(double x, double y, double deg)
    {
        if (deg == 0) return (x, y);

        var r = deg * Math.PI / 180.0;
        var c = Math.Cos(r);
        var s = Math.Sin(r);
        return (x * c - y * s, x * s + y * c);
    }

    /// <summary>页面坐标 → 图片自身的未旋转坐标（原点在图片中心）。</summary>
    public (double U, double V) ToLocal(double px, double py) =>
        Rotate(px - X, py - Y, -Angle);

    /// <summary>点是否落在图内。<paramref name="pad"/> 是额外的容差（页内 DIP）。</summary>
    public bool HitTest(double px, double py, double pad = 0)
    {
        var (u, v) = ToLocal(px, py);
        return Math.Abs(u) <= W / 2 + pad && Math.Abs(v) <= H / 2 + pad;
    }

    public ImageObject Clone() => new()
    {
        File = File, X = X, Y = Y, W = W, H = H, Angle = Angle,
        NaturalW = NaturalW, NaturalH = NaturalH, NoteId = NoteId
    };

    /// <summary>把几何抄过去（撤销/重做就地改同一个对象，元素不用重建）。</summary>
    public void CopyFrom(ImageObject o)
    {
        X = o.X;
        Y = o.Y;
        W = o.W;
        H = o.H;
        Angle = o.Angle;
    }
}

/// <summary>整页图片对象的落盘 / 读回。整页一个 JSON 数组，没图片时写空数组。</summary>
public static class ImageStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false
    };

    public static byte[] Serialize(IReadOnlyList<ImageObject>? images)
    {
        if (images is null || images.Count == 0) return [];
        return JsonSerializer.SerializeToUtf8Bytes(images, Options);
    }

    public static List<ImageObject> Deserialize(byte[]? data)
    {
        if (data is null || data.Length == 0) return [];

        try
        {
            return JsonSerializer.Deserialize<List<ImageObject>>(data, Options) ?? [];
        }
        catch
        {
            // 图片块坏了不该让整页笔迹打不开
            return [];
        }
    }
}

/// <summary>
/// 图片文件仓库：<c>库目录\images\&lt;笔记Id&gt;\&lt;随机名&gt;.扩展名</c>。
///
/// 为什么不塞进 .fnote：自动保存每次都会重写整份笔记文件，
/// 一张 5MB 的照片放进去就是每几秒写 5MB，几页之后磁盘和 UI 都扛不住。
/// 单独存文件后，fnote 里只有几十字节的几何信息。
/// </summary>
public static class ImageLibrary
{
    public static string DirFor(string noteId) =>
        Path.Combine(NoteLibrary.Current.ImagesDir, noteId);

    public static string PathOf(string noteId, string file)
    {
        if (string.IsNullOrEmpty(noteId) || string.IsNullOrEmpty(file)) return "";
        return Path.Combine(DirFor(noteId), file);
    }

    /// <summary>把用户选的文件复制进库，返回落库后的文件名。文件名冲突不可能发生（随机名）。</summary>
    public static string Import(string noteId, string sourcePath)
    {
        var dir = DirFor(noteId);
        Directory.CreateDirectory(dir);

        var ext = Path.GetExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
        if (ext.Length > 8) ext = ext[..8];

        var name = Guid.NewGuid().ToString("N")[..12] + ext.ToLowerInvariant();
        var target = Path.Combine(dir, name);

        // 先复制到临时名再改名：中途失败不会在库里留下半张图
        var temp = target + ".part";
        File.Copy(sourcePath, temp, overwrite: true);
        File.Move(temp, target, overwrite: true);

        return name;
    }

    /// <summary>笔记被彻底删除时清掉它的图片目录。</summary>
    public static void DeleteNote(string noteId)
    {
        try
        {
            var dir = DirFor(noteId);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 删不掉只是留点垃圾，不能因此打断「删除笔记」
        }
    }

    /// <summary>量原图像素尺寸。只读文件头，不解整张图。</summary>
    public static (int W, int H) Measure(string path)
    {
        try
        {
            using var codec = SkiaSharp.SKCodec.Create(path);
            if (codec is not null) return (codec.Info.Width, codec.Info.Height);
        }
        catch
        {
            // 不认识的格式：交给下面的兜底
        }

        return (0, 0);
    }
}
