namespace FocusNote.Services;

/// <summary>
/// 备份库：把「写完自动打包」改成「安静 2 分钟追加改动的快照」。
///
/// <para>
/// 取代 1.9 之前的老 <c>AutoBackupService</c>，沿用它的全部可靠性约定：
/// 单飞 + pending、失败指数退避（封顶 1 小时）、同步盘不在就暂停、恢复后补一份、
/// 退出兜底最多等 60 秒、状态只写日志不弹窗。变化只在「触发」：不再是 15 分钟重打整包，
/// 而是安静 2 分钟后把**变了的那几个文件**写进内容寻址对象库（PDF 只传一次）。
/// </para>
///
/// <para>
/// 保留策略：手动快照永久；自动快照 = 最近 30 份 + 更早的每天最后一份再留 30 天。
/// 每次快照后顺手 GC 未被引用的对象（1 小时保护期）。
/// </para>
/// </summary>
public sealed class BackupRepoService
{
    public static readonly BackupRepoService Instance = new();

    /// <summary>写完安静多久之后追加一份。</summary>
    public const int QuietMinutes = 2;

    /// <summary>一直写个不停时的兜底：最多拖这么久也拍一份。</summary>
    public const int MaxWaitMinutes = 30;

    public const int KeepAutoLatest = 30;
    public const int KeepDailyDays = 30;

    private const string SkipToken = "__sync_disk_missing__";

    private readonly object _gate = new();
    private bool _dirty;
    private DateTime _lastDirtyUtc = DateTime.MinValue;
    private DateTime _dirtySinceUtc = DateTime.MinValue;
    private bool _busy;
    private bool _pending;
    private DateTime _lastSuccess = DateTime.MinValue;
    private DateTime _nextAllowedAt = DateTime.MinValue;
    private string? _lastError;
    private int _consecutiveFails;
    private Task? _current;

    /// <summary>拍快照前由 MainWindow 注入：把所有打开的会话先落盘，保证快照里是最新内容。</summary>
    public Func<Task>? FlushAll { get; set; }

    /// <summary>状态变化（成功 / 失败 / 跳过）时通知面板刷新。</summary>
    public event Action? StateChanged;

    // ==================== 对外查询 ====================

    public bool Enabled => AppSettings.AutoBackup;

    public DateTime LastSuccessAt
    {
        get { lock (_gate) return _lastSuccess; }
    }

    public string? LastError
    {
        get { lock (_gate) return _lastError; }
    }

    /// <summary>因为备份位置不在（同步盘没开 / 盘拔了）而暂停。</summary>
    public bool IsPaused
    {
        get { lock (_gate) return _lastError == SkipToken; }
    }

    public bool IsBusy
    {
        get { lock (_gate) return _busy; }
    }

    public bool HasPendingChanges
    {
        get { lock (_gate) return _dirty; }
    }

    public string StatusText
    {
        get
        {
            if (!AppSettings.AutoBackup)
                return "自动备份已关闭";

            if (_lastError == SkipToken)
                return "已暂停：找不到备份位置（上次成功 " + Format(_lastSuccess) + "）";

            if (_consecutiveFails > 0)
                return "最近一次失败：" + (_lastError ?? "未知错误") + "（会按间隔自动重试）";

            if (_lastSuccess == DateTime.MinValue)
                return $"还没备份过，写完安静约 {QuietMinutes} 分钟后自动备份第一份";

            return "上次备份：" + Format(_lastSuccess);
        }
    }

    private static string Format(DateTime t) =>
        t == DateTime.MinValue ? "从未" : t.ToString("yyyy-MM-dd HH:mm");

    // ==================== 触发 ====================

    /// <summary>落盘成功后调用。只记一个 bool + 时间戳。</summary>
    public void MarkDirty()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            _dirty = true;
            _lastDirtyUtc = now;
            if (_dirtySinceUtc == DateTime.MinValue) _dirtySinceUtc = now;
        }
    }

    /// <summary>低频（1 分钟）DispatcherTimer 调用。返回是否真的起了一轮快照。</summary>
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

            var now = DateTime.UtcNow;
            if (now < _nextAllowedAt) return false;

            var due = _lastDirtyUtc.AddMinutes(QuietMinutes);
            var cap = _dirtySinceUtc.AddMinutes(MaxWaitMinutes);
            if (cap < due) due = cap;
            if (now < due) return false;

            _busy = true;
        }

        _current = RunAsync(flush: true, trigger: "auto");
        return true;
    }

    /// <summary>退出兜底用：还有没进快照的改动就返回 true。</summary>
    public bool NeedExitFlush(TimeSpan sinceLast)
    {
        lock (_gate)
        {
            if (!_dirty || _busy) return false;
            return (DateTime.Now - _lastSuccess) >= sinceLast;
        }
    }

    /// <summary>关窗兜底：强制立刻追加一份（不论安静时间）。不依赖 UI 线程，最多等于当前磁盘态。</summary>
    public Task FlushNowAsync()
    {
        if (!AppSettings.AutoBackup) return Task.CompletedTask;

        lock (_gate)
        {
            if (_busy)
            {
                _dirty = true;
                _nextAllowedAt = DateTime.MinValue;
                return _current ?? Task.CompletedTask;
            }

            _busy = true;
            _nextAllowedAt = DateTime.MinValue;
            _current = RunAsync(flush: false, trigger: "exit");
        }

        return _current;
    }

    /// <summary>
    /// 手动「立即备份」：不管开关与安静时间，立刻生成一份手动快照（永久保留）。
    /// 正在自动备份时抛异常由界面提示。失败会抛给调用方，让面板把原因说清楚。
    /// </summary>
    public async Task<SnapshotManifest> BackupNowAsync(IProgress<string>? progress = null)
    {
        var dir = RepoDir();
        if (dir is null)
            throw new InvalidOperationException("找不到备份位置：请先确认备份目录所在的盘 / 同步空间在线。");
        if (string.IsNullOrWhiteSpace(AppSettings.BackupDir))
            throw new InvalidOperationException("还没选备份位置，请先在「备份设置」里选一个目录。");

        lock (_gate)
        {
            if (_busy) throw new InvalidOperationException("正在备份，请稍候再试。");
            _busy = true;
        }

        try
        {
            if (FlushAll is not null)
            {
                try { await FlushAll(); }
                catch (Exception ex) { InkProbe.Log("REPO flush-fail " + ex.Message); }
            }

            DateTime dirtySince, lastDirty;
            lock (_gate)
            {
                dirtySince = _dirtySinceUtc;
                lastDirty = _lastDirtyUtc;
            }

            var libRoot = NoteLibrary.Current.RootDir;
            var withPdf = AppSettings.BackupWithPdf;

            var manifest = await Task.Run(() =>
            {
                Directory.CreateDirectory(dir);
                var store = BackupStore.Open(dir, createIfMissing: true)
                            ?? throw new IOException("备份位置不可写：" + dir);
                var m = store.CreateSnapshot(libRoot, BackupScope.Repo(withPdf), "manual", progress);
                ApplyRetention(store);
                return m;
            }).ConfigureAwait(true);

            lock (_gate)
            {
                _lastSuccess = DateTime.Now;
                _lastError = null;
                _consecutiveFails = 0;
                _nextAllowedAt = DateTime.MinValue;
                if (_dirtySinceUtc == dirtySince && _lastDirtyUtc == lastDirty)
                {
                    _dirty = false;
                    _dirtySinceUtc = DateTime.MinValue;
                }
            }

            InkProbe.Log($"REPO manual {manifest.Id} entries={manifest.Entries.Count}");
            StateChanged?.Invoke();
            return manifest;
        }
        catch (Exception ex)
        {
            HandleFailure(ex);
            StateChanged?.Invoke();
            throw;
        }
        finally
        {
            lock (_gate) _busy = false;
        }
    }

    /// <summary>
    /// 启动时从备份库 / 旧包恢复「上次备份时间」，免得重启后每次都显示「还没备份过」。
    /// </summary>
    public void LoadStateFromDisk()
    {
        var latest = DateTime.MinValue;
        try
        {
            var dir = AppSettings.EffectiveBackupDir;
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var store = BackupStore.Open(dir, createIfMissing: false);
                var snaps = store?.List();
                if (snaps is { Count: > 0 })
                    latest = snaps[0].CreatedAt.LocalDateTime;

                var legacyDir = BackupService.LegacyLocalDir;
                foreach (var info in LegacyZip.List(dir, legacyDir))
                {
                    if (info.Broken) continue;
                    if (info.CreatedAt > latest) latest = info.CreatedAt;
                }
            }
        }
        catch (Exception ex)
        {
            InkProbe.Log("REPO restore-state fail " + ex.Message);
        }

        lock (_gate)
        {
            _lastSuccess = latest;
            _nextAllowedAt = DateTime.MinValue;
        }

        InkProbe.Log(latest == DateTime.MinValue
            ? "REPO restore none"
            : "REPO restore last=" + Format(latest));
        StateChanged?.Invoke();
    }

    /// <summary>旧版手动备份（zip）完成后同步状态，兼容旧调用点。</summary>
    public void NotifyManualBackup(DateTime createdAt)
    {
        lock (_gate)
        {
            if (createdAt > _lastSuccess) _lastSuccess = createdAt;
            _lastError = null;
            _consecutiveFails = 0;
            _nextAllowedAt = DateTime.MinValue;
        }
        StateChanged?.Invoke();
    }

    // ==================== 执行 ====================

    private async Task RunAsync(bool flush, string trigger)
    {
        try
        {
            var dir = RepoDir();
            if (dir is null)
            {
                ReportSkip();
                return;
            }

            if (flush && FlushAll is not null)
            {
                try { await FlushAll(); }
                catch (Exception ex) { InkProbe.Log("REPO flush-fail " + ex.Message); }
            }

            DateTime dirtySince, lastDirty;
            lock (_gate)
            {
                dirtySince = _dirtySinceUtc;
                lastDirty = _lastDirtyUtc;
            }

            var libRoot = NoteLibrary.Current.RootDir;
            var withPdf = AppSettings.BackupWithPdf;

            var manifest = await Task.Run(() =>
            {
                Directory.CreateDirectory(dir);
                var store = BackupStore.Open(dir, createIfMissing: true)
                            ?? throw new IOException("备份位置不可写：" + dir);
                var m = store.CreateSnapshot(libRoot, BackupScope.Repo(withPdf), trigger);
                ApplyRetention(store);
                return m;
            }).ConfigureAwait(false);

            lock (_gate)
            {
                _lastSuccess = DateTime.Now;
                _lastError = null;
                _consecutiveFails = 0;
                _nextAllowedAt = DateTime.MinValue;
                if (_dirtySinceUtc == dirtySince && _lastDirtyUtc == lastDirty)
                {
                    _dirty = false;
                    _dirtySinceUtc = DateTime.MinValue;
                }
            }

            InkProbe.Log($"REPO ok {manifest.Id} trigger={trigger} entries={manifest.Entries.Count}");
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

            if (again) await RunAsync(flush: true, trigger: "auto").ConfigureAwait(false);
        }

        StateChanged?.Invoke();
    }

    private void ReportSkip()
    {
        lock (_gate)
        {
            _lastError = SkipToken;
            // 保留 _dirty=true：盘回来后下一分钟到点会再试；按 1 小时退避，别空转
            _nextAllowedAt = DateTime.Now + TimeSpan.FromMinutes(60);
        }
        InkProbe.Log("REPO skip: backup location not present");
    }

    private void HandleFailure(Exception ex)
    {
        var msg = ex.Message;
        if (ex is IOException or UnauthorizedAccessException)
            _lastError = SkipToken;
        else
            _lastError = msg.Length > 120 ? msg[..120] : msg;

        int fails;
        lock (_gate)
        {
            _consecutiveFails++;
            fails = _consecutiveFails;
            var backoff = Math.Min(60.0, Math.Pow(2, fails - 1));
            _nextAllowedAt = DateTime.Now + TimeSpan.FromMinutes(backoff);
            _dirty = true;
        }
        InkProbe.Log($"REPO fail (try {fails}) {_lastError}");
    }

    // ==================== 保留 ====================

    /// <summary>
    /// 备份库保留策略：手动 / 导入快照永久；自动快照最近 30 份，更早的每天最后一份再留 30 天。
    /// 可后台线程调用。返回留下的快照数。
    /// </summary>
    public static int ApplyRetention(BackupStore store, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.Now;
        var all = store.List();
        var keep = new HashSet<string>();
        var daySeen = new HashSet<string>();
        var autoSeen = 0;

        foreach (var m in all)
        {
            if (m.IsManual)
            {
                keep.Add(m.Id);
                continue;
            }

            autoSeen++;
            if (autoSeen <= KeepAutoLatest)
            {
                keep.Add(m.Id);
                daySeen.Add($"{m.CreatedAt:yyyyMMdd}");
                continue;
            }

            var age = now - m.CreatedAt;
            if (age <= TimeSpan.FromDays(KeepDailyDays) && daySeen.Add($"{m.CreatedAt:yyyyMMdd}"))
                keep.Add(m.Id);
        }

        store.PruneSnapshots(m => keep.Contains(m.Id));
        store.CollectGarbage(DateTime.UtcNow.AddMinutes(-60));
        return store.List().Count;
    }

    // ==================== 位置判定 ====================

    /// <summary>真正可写的备份库目录；位置不在 / 空 / 不可用时返回 null（跳过本轮）。</summary>
    private static string? RepoDir()
    {
        var baseDir = AppSettings.EffectiveBackupDir;
        if (string.IsNullOrWhiteSpace(baseDir)) return null;

        // 用户指向网盘同步空间但当前检测不到任何同步盘（客户端没开 / 盘被卸）→ 暂停
        if (LooksLikeSyncDir(baseDir) && BackupService.DetectNetdiskSyncDir() is null)
            return null;

        if (!DriveReady(baseDir)) return null;
        return baseDir;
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
}
