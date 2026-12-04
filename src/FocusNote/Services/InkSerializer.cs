using Windows.Storage.Streams;
using Windows.UI.Input.Inking;
using InkContainer = Microsoft.UI.Xaml.Controls.InkStrokeContainer;

namespace FocusNote.Services;

/// <summary>
/// 每页墨迹的序列化。WinUI 3 的 InkStrokeContainer 只有 SaveAsync/LoadAsync，
/// 没有 WPF 那种 StrokeCollection 直接 Clone，所以翻页必须走 ISF 往返。
/// 注意：这里的容器类型是 Microsoft.UI.Xaml.Controls.InkStrokeContainer，
/// 里面装的笔画却是 Windows.UI.Input.Inking.InkStroke，两套命名空间混用，别写混。
/// </summary>
public static class InkSerializer
{
    public static async Task<byte[]?> SaveAsync(InkContainer container)
    {
        if (container.GetStrokes().Count == 0) return null;

        using var stream = new InMemoryRandomAccessStream();
        await container.SaveAsync(stream);

        return stream.Size == 0 ? null : await ReadAllAsync(stream);
    }

    /// <summary>
    /// 纯 WinRT 容器（Windows.UI.Input.Inking.InkStrokeContainer）的序列化。
    ///
    /// 用在「美化前给原笔迹留底」：那几笔还没从页面删掉，先塞进一个临时容器
    /// 转成 ISF 存进 TextObject，以后点「还原为手写」才有东西可放回去。
    /// </summary>
    public static async Task<byte[]?> SaveAsync(Windows.UI.Input.Inking.InkStrokeContainer container)
    {
        if (container.GetStrokes().Count == 0) return null;

        using var stream = new InMemoryRandomAccessStream();
        await container.SaveAsync(stream);

        return stream.Size == 0 ? null : await ReadAllAsync(stream);
    }

    /// <summary>ISF 数据里已经含笔刷属性，加载后无需再重新应用当前工具。</summary>
    public static async Task LoadAsync(InkContainer container, byte[]? isf)
    {
        container.Clear();
        if (isf is null || isf.Length == 0) return;

        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(isf);
            await writer.StoreAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        await container.LoadAsync(stream);
    }

    /// <summary>
    /// 把 ISF 读进「纯 WinRT」的容器（Windows.UI.Input.Inking.InkStrokeContainer）。
    ///
    /// 缩略图预览需要在**不建 InkCanvas** 的前提下读一页的笔迹：墨迹层是按需创建的，
    /// 没滚到过的页压根没有容器，但 PageInk 里存着它的 ISF。这种离线容器不需要挂进
    /// XAML 树，解出来读完点就能丢，比给每页造一个 InkCanvas 便宜得多。
    /// </summary>
    public static async Task LoadAsync(Windows.UI.Input.Inking.InkStrokeContainer container, byte[]? isf)
    {
        container.Clear();
        if (isf is null || isf.Length == 0) return;

        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(isf);
            await writer.StoreAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        await container.LoadAsync(stream);
    }

    private static async Task<byte[]> ReadAllAsync(IRandomAccessStream stream)
    {
        var size = (uint)stream.Size;
        var bytes = new byte[size];

        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(size);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
