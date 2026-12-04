using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FocusNote.Services;

/// <summary>
/// 自动备份：挂在已有的「自动保存」链路之后。
///
/// <para>
/// 数据流：用户书写 → <c>SaveActiveAsync</c> 落盘（既有）→ 置脏标记 → 低频定时器到点 →
/// 把整库打成一个包写进「备份目录\自动备份\」→ 百度网盘客户端自动上云。
/// </para>
///
/// <para>
/// 设计要点（全部复用项目既有约定，不另起范式）：
/// - 脏标记：<c>SaveActiveAsync</c> 成功后 MainWindow 调 <see cref="MarkDirty"/>；不重新发明保存逻辑。
/// - 单飞：<c>_busy</c> / <c>_pending</c> 与位图上传同款，打包中来的请求只记 pending，绝不并发打包。
/// - 原子：直接复用 <see cref="BackupService.Create"/> 的 <c>.part</c> + 改名机制，半个包不会进目录。
/// - 滚动保留：只删「自动备份」子目录里的包，默认保留 10 份；手动包在父目录，永不自动删。
/// - 失败退避：连续失败间隔翻倍直到 1 小时上限，不无限重试。
/// - 状态：<see cref="StatusText"/> 供面板如实显示，**绝不弹窗**。
/// - 退出兜底：MainWindow 关窗时调 <see cref="FlushNowAsync"/>，最多等 60 秒，超时就放弃（本地库完好）。
/// </para>
/// </summary>
public sealed class AutoBackupService
{
    public static readonly AutoBackupService Instance = new();

    private readonly object _gate = new();
    private bool _dirty;
    private bool _busy;
    private bool _pending;
    private DateTime _lastSuccess = DateTime.MinValue;
    private DateTime _nextAllowedAt = DateTime.MinValue;
    private string? _lastError;
    private int _consecutiveFails;
    private Task? _current;

    /// <summary>打包前由 MainWindow 注入：把所有打开的会话先落盘，保证包里是最新内容。</summary>
    public Func<Task>? FlushAll { get; set; }

    /// <summary>状态变化（打包成功 / 失败 / 跳过）时通知面板刷新那一行字。</summary>
    public event Action? StateChanged;

    private const string SkipToken = "__sync_disk_missing__";

    // ==================== 对外查询 ====================

    public bool Enabled => AppSettings.AutoBackup;

    public DateTime LastSuccessAt => _lastSuccess;

    public string StatusText
    {
        get
        {
            if (!AppSettings.AutoBackup)
                return "自动备份已关闭";

            if (_lastError == SkipToken)
                return "已暂停：同步盘不在（上次成功 " + Format(_lastSuccess) + "）";

            if (_consecutiveFails > 0)
                return "最近一次失败：" + (_lastError ?? "未知错误") + "（会按间隔自动重试）";

            if (_lastSuccess == DateTime.MinValue)
                return $"还没备份过，写完约 {AppSettings.AutoBackupMinutes} 分钟后自动打包第一份";

            return "上次自动备份：" + Format(_lastSuccess);
        }
    }

    /// <summary>关窗兜底用：有改动、且距上次成功已超过阈值（默认 5 分钟）。</summary>
    public bool NeedExitFlush(TimeSpan sinceLast)
    {
        lock (_gate)
        {
            if (!_dirty || _busy) return false;
            return (DateTime.Now - _lastSuccess) >= sinceLast;
        }
    }

    // ==================== 触发 ====================

    /// <summary>SaveActiveAsync 成功后调用。只记一个 bool，开销极低。</summary>
    public void MarkDirty()
    {
        lock (_gate) _dirty = true;
    }

    /// <summary>被低频（1 分钟）DispatcherTimer 调用。返回是否真的起了一轮打包。</summary>
    public bool Tick()
    {
        if (!AppSettings.AutoBackup) return false;

        lock (_gate)
        {
            if (_busy)
            {
                if (_dirty) _pending = true;
                return false;
            }
            if (!_dirty) return false;
            if (DateTime.Now < _nextAllowedAt) return false;

            _busy = true;
            _dirty = false;
        }

        _current = RunAsync(flush: true);
        return true;
    }

    /// <summary>关窗兜底：强制立刻打一份（不论间隔）。不依赖 UI 线程，最多打包当前磁盘态。</summary>
    public Task FlushNowAsync()
    {
        if (!AppSettings.AutoBackup) return Task.CompletedTask;

        lock (_gate)
        {
            if (_busy)
            {
                // 正在跑一轮（通常是定时触发的），把脏标记补上、退避清零，让它顺手多打一份
                _dirty = true;
                _nextAllowedAt = DateTime.MinValue;
                return _current ?? Task.CompletedTask;
            }

            _busy = true;
            _dirty = false;
            _nextAllowedAt = DateTime.MinValue;
            _current = RunAsync(flush: false);
        }

        return _current;
    }

    // ==================== 执行 ====================

    private async Task RunAsync(bool flush)
    {
        try
        {
            var dir = AutoBackupDir();
            if (dir is null)
            {
                ReportSkip();
                return;
            }

            // 打包前先把所有打开的会话落盘（正常路径才做；退出兜底不碰 UI 线程）
            if (flush && FlushAll is not null)
            {
                try { await FlushAll(); }
                catch (Exception ex) { InkProbe.Log("AUTOBACKUP flush-fail " + ex.Message); }
            }

            var info = await Task.Run(() => BackupService.Create(dir, AppSettings.BackupWithPdf))
                .ConfigureAwait(false);

            RollKeep(dir, AppSettings.AutoKeepCount);

            lock (_gate)
            {
                _lastSuccess = DateTime.Now;
                _lastError = null;
                _consecutiveFails = 0;
                _nextAllowedAt = DateTime.Now + TimeSpan.FromMinutes(AppSettings.AutoBackupMinutes);
            }

            InkProbe.Log("AUTOBACKUP ok " + info.FileName);
        }
        catch (Exception ex)
        {
            HandleFailure(ex);
        }
        finally
        {
            bool again;
            lock (_gate)
            {
                _busy = false;
                again = _pending;
                _pending = false;
            }

            if (again) await RunAsync(flush: true).ConfigureAwait(false);
        }

        StateChanged?.Invoke();
    }

    private void ReportSkip()
    {
        lock (_gate)
        {
            _lastError = SkipToken;
            // 保留 _dirty=true：盘回来后下一个到点 tick 会再试；同时按间隔退避，别空转
            _nextAllowedAt = DateTime.Now + TimeSpan.FromMinutes(Math.Min(60.0, AppSettings.AutoBackupMinutes));
        }
        InkProbe.Log("AUTOBACKUP skip: sync disk not present");
    }

    private void HandleFailure(Exception ex)
    {
        var msg = ex.Message;
        // 盘符被拔 / 目录成了一个不可写的残留：归到「同步盘不在」，状态行如实显示、不弹窗
        if (ex is IOException or UnauthorizedAccessException)
            _lastError = SkipToken;
        else
            _lastError = msg.Length > 120 ? msg[..120] : msg;

        int fails;
        lock (_gate)
        {
            _consecutiveFails++;
            fails = _consecutiveFails;
            // 退避：间隔翻倍，封顶 1 小时；保留 _dirty=true 以便退避结束后再试
            var backoff = Math.Min(60.0, AppSettings.AutoBackupMinutes * Math.Pow(2, fails - 1));
            _nextAllowedAt = DateTime.Now + TimeSpan.FromMinutes(backoff);
            _dirty = true;
        }
        InkProbe.Log($"AUTOBACKUP fail (try {fails}) {_lastError}");
    }

    // ==================== 目录与保留 ====================

    /// <summary>自动备份专用子目录：备份目录\自动备份。盘不在 / 客户端没开 → 返回 null（跳过）。</summary>
    private string? AutoBackupDir()
    {
        var baseDir = AppSettings.EffectiveBackupDir;
        if (string.IsNullOrWhiteSpace(baseDir)) return null;

        // 用户指向的是网盘同步空间，但当前检测不到任何同步盘（客户端没开 / 盘被卸） → 暂停
        if (LooksLikeSyncDir(baseDir) && BackupService.DetectNetdiskSyncDir() is null)
            return null;

        var auto = Path.Combine(baseDir, "自动备份");
        if (!DriveReady(auto)) return null;
        return auto;
    }

    private static bool LooksLikeSyncDir(string path)
    {
        var lowered = path.Replace('/', '\\').ToLowerInvariant();
        return lowered.Contains("baidusyncdisk")
            || lowered.Contains("baidunetdiskworkspace")
            || lowered.Contains("同步空间")
            || lowered.Contains("syncspace");
    }

    private static bool DriveReady(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return true;
            return new DriveInfo(root).IsReady;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>只滚「自动备份」子目录，保留最近 keep 份（按文件名时间戳降序）。手动包在父目录，不动。</summary>
    private static void RollKeep(string dir, int keep)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var files = Directory.GetFiles(dir, "focusnote-backup-*.zip")
                .OrderByDescending(f => Path.GetFileName(f))
                .ToList();

            for (var i = Math.Max(0, keep); i < files.Count; i++)
            {
                try
                {
                    File.Delete(files[i]);
                    InkProbe.Log("AUTOBACKUP roll-delete " + Path.GetFileName(files[i]));
                }
                catch { }
            }
        }
        catch { }
    }

    private static string Format(DateTime t)
    {
        return t == DateTime.MinValue ? "从未" : t.ToString("yyyy-MM-dd HH:mm");
    }

    // ==================== 自检 ====================

    /// <summary>
    /// 自检（--autobackup-probe）：临时目录里造包 → 滚动保留 → 盘不在跳过，全程不碰用户数据。
    /// 返回逐条日志，由 MainWindow 写进 ink.log。
    /// </summary>
    public static async Task<List<string>> SelfTestAsync(string tempRoot)
    {
        var log = new List<string>();
        var dir = Path.Combine(tempRoot, "autobackup");
        try
        {
            // 1) 打一份
            var info = await Task.Run(() => BackupService.Create(dir, false)).ConfigureAwait(false);
            log.Add("AUTOBACKUP-PROBE create=" + info.FileName);

            // 2) 连打 11 份后只保留 3 份
            for (var i = 0; i < 11; i++)
                await Task.Run(() => BackupService.Create(dir, false)).ConfigureAwait(false);
            RollKeep(dir, 3);
            var files = Directory.GetFiles(dir, "focusnote-backup-*.zip");
            log.Add("AUTOBACKUP-PROBE keep3 count=" + files.Length + " expect=3");

            // 3) 盘不在（不存在的盘符）→ 目录判定返回 false，不崩
            log.Add("AUTOBACKUP-PROBE driveReadyZ=" + DriveReady("Z:\\__nonexistent__\\x"));

            // 4) 自动备份子目录与手动目录互不干扰
            var manualDir = Path.Combine(tempRoot, "manual");
            await Task.Run(() => BackupService.Create(manualDir, false)).ConfigureAwait(false);
            RollKeep(dir, 3);
            log.Add("AUTOBACKUP-PROBE manual-untouched=" + (Directory.GetFiles(manualDir, "*.zip").Length == 1));
        }
        catch (Exception ex)
        {
            log.Add("AUTOBACKUP-PROBE exception " + ex);
        }
        return log;
    }
}
