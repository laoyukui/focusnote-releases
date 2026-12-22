using System.Text;
using System.Threading.Channels;
using Windows.UI.Input.Inking;

namespace FocusNote.Services;

/// <summary>
/// 笔迹采集诊断。
///
/// 手写笔断触有两种完全不同的成因，外观却一模一样：
///   A. 笔真的被抬起又落下 —— 日志里是一串 stroke started / ended 交替；
///   B. 当前笔划被系统取消 —— 日志里出现 stroke CANCELED（掌压、输入抢占、设备切换）。
/// 不区分这两者，改代码就只能靠猜。
///
/// 日志在落笔 / 抬笔 / 取消时写。写文件已挪到后台单写者，不再占着墨迹线程或 UI 线程；
/// 需要逐条同步落盘（例如排查原生崩溃）时可用环境变量 FOCUSNOTE_SYNC_LOG=1 切回同步。
/// </summary>
internal static class InkProbe
{
    private static readonly string LogPath = BuildPath();

    private static string BuildPath()
    {
        // 自检专用：把探针日志写到独立文件，免得覆盖用户正在写的 ink.log。
        // 正常启动没这个变量，路径和以前完全一样。
        var probe = Environment.GetEnvironmentVariable("FOCUSNOTE_PROBE_LOG");
        if (!string.IsNullOrWhiteSpace(probe))
        {
            try
            {
                var probeDir = Path.GetDirectoryName(Path.GetFullPath(probe));
                if (!string.IsNullOrEmpty(probeDir)) Directory.CreateDirectory(probeDir);
                return Path.GetFullPath(probe);
            }
            catch
            {
                // 变量给错了就按老路径走，绝不让日志配置把程序带崩
            }
        }

        // 和批注 sidecar 放在一起，用户找得到、也方便直接发出来
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FocusNote");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "ink.log");
    }

    private static readonly object Gate = new();

    private static readonly Channel<string> Pending = Channel.CreateBounded<string>(
        new BoundedChannelOptions(8192)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

    private static readonly bool SyncLog =
        Environment.GetEnvironmentVariable("FOCUSNOTE_SYNC_LOG") == "1";

    private static int _writerStarted;
    private static int _sessionStarted;
    private static int _processExitHooked;

    /// <summary>本次会话的落笔编号，用来在日志里串起一笔的完整生命周期。</summary>
    private static int _strokeNo;

    public static string FilePath => LogPath;

    public static void BeginSession()
    {
        _strokeNo = 0;
        HookProcessExit();
        try
        {
            // 0.9.80：崩溃是原生 fail-fast，进程直接消失，下次启动会把现场日志覆盖掉——
            // 用户重开一次就再也查不到「崩在哪」。这里先把上一份轮转成 ink.prev.log 再开新档，
            // 崩溃后重开仍然留有完整现场。
            try
            {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 0)
                {
                    var prev = Path.Combine(
                        Path.GetDirectoryName(LogPath) ?? ".",
                        Path.GetFileNameWithoutExtension(LogPath) + ".prev.log");
                    File.Copy(LogPath, prev, overwrite: true);
                }
            }
            catch
            {
                // 轮转失败不影响主日志
            }

            File.WriteAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} === session start ===\n");
            Volatile.Write(ref _sessionStarted, 1);
        }
        catch
        {
            // 日志失败绝不能影响书写
        }
    }

    public static void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}\n";

        // 会话开始前、同步调试模式，以及致命错误走直写：崩溃后仍要留下最后现场。
        // 逐笔诊断走后台队列，不阻塞墨迹线程。
        if (SyncLog || Volatile.Read(ref _sessionStarted) == 0
            || message.StartsWith("FATAL", StringComparison.Ordinal)
            || message.StartsWith("UNHANDLED", StringComparison.Ordinal))
        {
            WriteText(line);
            return;
        }

        if (Pending.Writer.TryWrite(line))
        {
            EnsureWriter();
            return;
        }

        WriteText(line);
    }

    /// <summary>把队列里已经攒下的日志同步写出去；进程退出时调用。</summary>
    public static void Flush()
    {
        while (Pending.Reader.TryRead(out var line)) WriteText(line);
    }

    private static void HookProcessExit()
    {
        if (Interlocked.Exchange(ref _processExitHooked, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    private static void EnsureWriter()
    {
        if (Interlocked.Exchange(ref _writerStarted, 1) != 0) return;

        _ = Task.Run(async () =>
        {
            var reader = Pending.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var batch = new StringBuilder();
                while (reader.TryRead(out var line)) batch.Append(line);
                if (batch.Length > 0) WriteText(batch.ToString());
            }
        });
    }

    private static void WriteText(string text)
    {
        try
        {
            lock (Gate) File.AppendAllText(LogPath, text);
        }
        catch
        {
            // 日志失败绝不能影响书写
        }
    }

    public static void StrokeStarted(string deviceType)
    {
        _strokeNo++;
        Log($"#{_strokeNo} started  device={deviceType}");
    }

    public static void StrokeEnded(Windows.Foundation.Point at)
    {
        Log($"#{_strokeNo} ended    at=({at.X:F0},{at.Y:F0})");
    }

    public static void StrokeCanceled(Windows.Foundation.Point at)
    {
        Log($"#{_strokeNo} *** CANCELED *** at=({at.X:F0},{at.Y:F0})");
    }

    /// <summary>
    /// 一批笔迹被提交（抬笔后）。这里能看出系统是把一笔交上来，还是切成了好几段。
    /// </summary>
    public static void StrokesCollected(IReadOnlyList<InkStroke> strokes)
    {
        if (strokes.Count == 0) return;

        var sb = new StringBuilder($"#{_strokeNo} collected count={strokes.Count}");

        foreach (var stroke in strokes)
        {
            var points = stroke.GetInkPoints();
            if (points.Count == 0)
            {
                sb.Append(" [empty]");
                continue;
            }

            var start = points[0].Position;
            var end = points[^1].Position;

            // 压感范围：如果 min 恒为 0，说明压力数据没拿到，会影响粗细和断笔判断
            var minPressure = points.Min(p => p.Pressure);
            var maxPressure = points.Max(p => p.Pressure);

            sb.Append($" | pts={points.Count} ({start.X:F0},{start.Y:F0})->({end.X:F0},{end.Y:F0})"
                      + $" p={minPressure:F2}~{maxPressure:F2}");
        }

        Log(sb.ToString());
    }
}
