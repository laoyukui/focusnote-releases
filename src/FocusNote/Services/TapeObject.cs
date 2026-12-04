using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusNote.Services;

/// <summary>
/// 纸面上的一段胶带（0.9.29）。
///
/// <para>用途和别的笔记软件一样：临时把墨迹盖住 —— 遮答案、遮批注、讲完再掀开。
/// 它不是一个「可写的对象」，也不是墨迹：只是一块盖在墨迹上面的半透明贴纸，
/// 所以粘贴和掀开都不会改动底下的笔迹，掀开之后原字原样还在。</para>
///
/// <para>几何用「左上角 + 宽高」（不旋转）：胶带本来就是横平竖直的一段，
/// 不需要图片那套中心点 + 旋转角。坐标和墨迹一样是页内 DIP，缩放跟随页面。</para>
/// </summary>
public sealed class TapeObject
{
    /// <summary>左上角（页内 DIP）。</summary>
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }

    /// <summary>宽高（页内 DIP）。</summary>
    [JsonPropertyName("w")] public double W { get; set; }
    [JsonPropertyName("h")] public double H { get; set; }

    /// <summary>
    /// true = 已经掀开（底下墨迹重新露出来）。
    /// 落盘也要存：写一半掀开答案、关掉软件再打开，应该还是掀开的样子。
    /// </summary>
    [JsonPropertyName("r")] public bool Revealed { get; set; }

    /// <summary>点是否落在这段胶带上。<paramref name="pad"/> 是额外容差（页内 DIP）。</summary>
    public bool HitTest(double px, double py, double pad = 0) =>
        px >= X - pad && px <= X + W + pad && py >= Y - pad && py <= Y + H + pad;

    public TapeObject Clone() => new() { X = X, Y = Y, W = W, H = H, Revealed = Revealed };

    /// <summary>把状态抄过去（撤销/重做就地改同一个对象，元素不用重建）。</summary>
    public void CopyFrom(TapeObject o)
    {
        X = o.X;
        Y = o.Y;
        W = o.W;
        H = o.H;
        Revealed = o.Revealed;
    }
}

/// <summary>整页胶带的落盘 / 读回。整页一个 JSON 数组，没胶带时写空数组。</summary>
public static class TapeStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false
    };

    public static byte[] Serialize(IReadOnlyList<TapeObject>? tapes)
    {
        if (tapes is null || tapes.Count == 0) return [];
        return JsonSerializer.SerializeToUtf8Bytes(tapes, Options);
    }

    public static List<TapeObject> Deserialize(byte[]? data)
    {
        if (data is null || data.Length == 0) return [];

        try
        {
            return JsonSerializer.Deserialize<List<TapeObject>>(data, Options) ?? [];
        }
        catch
        {
            // 胶带块坏了不该让整页笔迹打不开
            return [];
        }
    }
}
