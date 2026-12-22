namespace FocusNote.Services;

/// <summary>
/// 本机时间线：写在库隔壁（<c>%LOCALAPPDATA%\FocusNote\timeline</c>）的一层「后悔药」。
///
/// <para>
/// 解决的是手滑、误写、误删、美化/擦除改坏 —— 这些事等不到 15 分钟一次的云端备份。
/// 所以它拍得勤（安静 2 分钟追加 + 关笔记 / 关窗 / 危险操作前打点）、拍得便宜（只带笔记 + 图片 + 小 JSON，
/// 不带 PDF；对象内容寻址去重），并且完全静默：没有位置要设、失败也不弹窗，绝不挡住书写。
/// </para>
///
/// <para>
/// 保留策略：24 小时内全留 → 7 天内每小时留最后一份 → 30 天内每天留最后一份；对象占用上限 1 GB，
/// 到顶从最旧的快照开始丢。
/// </para>
/// </summary>
public sealed class TimelineService
{
    public static readonly TimelineService Instance = new();

    /// <summary>写完安静多久之后追加一份。</summary>
    public const int QuietMinutes = 2;

    /// <summary>一直写个不停时的兜底：最多拖这么久也拍一份。</summary>
    public const int MaxWaitMinutes = 30;

    /// <summary>时间线对象占用上限 1 GB。</summary>
    public const long MaxBytes = 1L << 30;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _createGate = new(1, 1);

    private bool _dirty;
    private DateTime _lastDirtyUtc = DateTime.MinValue;
    private DateTime _dirtySinceUtc = DateTime.MinValue;
    private DateTime _lastSnapshotAt = DateTime.MinValue;

    /// <summary>拍快照前由 MainWindow 注入：把打开的会话先落盘（回到 UI 线程）。</summary>
    public Func<Task>? FlushAll { get; set; }

    public event Action? StateChanged;

    /// <summary>时间线仓库目录：库根的隔壁 <c>timeline</c>（探针库一换就天然隔离）。</summary>
    public static string RootDir
    {
        get
        {
            var lib = NoteLibrary.Current.RootDir.TrimEnd('\\', '/');
            var parent = Path.GetDirectoryName(lib);
            return string.IsNullOrEmpty(parent) ? Path.Combine(lib, "timeline") : Path.Combine(parent, "timeline");
        }
    }

    public DateTime LastSnapshotAt
    {
        get { lock (_gate) return _lastSnapshotAt; }
    }

    public bool IsDirty
    {
        get { lock (_gate) return _dirty; }
    }

    /// <summary>落盘成功后调用：只记一个 bool + 时间戳，开销极低。</summary>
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

    /// <summary>低频（1 分钟）定时器调用：到点就起一轮后台快照。</summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            var now = DateTime.UtcNow;
            var due = _lastDirtyUtc.AddMinutes(QuietMinutes);
            var cap = _dirtySinceUtc.AddMinutes(MaxWaitMinutes);
            if (cap < due) due = cap;
            if (now < due) return;
        }

        _ = RunAutoAsync();
    }

    private async Task RunAutoAsync()
    {
        try { await CreateSnapshotAsync("auto", flush: true, force: false, onlyIfDirty: true); }
        catch (Exception ex) { InkProbe.Log("TIMELINE auto-fail " + ex.Message); }
    }

    /// <summary>
    /// 立刻拍一份（不走 2 分钟去抖）。关笔记 / 关窗 / 危险操作前 / 还原前打点用。
    /// 返回拍好的清单；失败返回 null（绝不把异常抛给书写链路）。
    /// </summary>
    public Task<SnapshotManifest?> SnapshotNowAsync(string trigger, bool flush = true, bool onlyIfDirty = false) =>
        CreateSnapshotAsync(trigger, flush, force: true, onlyIfDirty: onlyIfDirty);

    private async Task<SnapshotManifest?> CreateSnapshotAsync(string trigger, bool flush, bool force, bool onlyIfDirty)
    {
        if (onlyIfDirty && !IsDirty) return null;

        await _createGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (onlyIfDirty && !IsDirty) return null;

            if (flush && FlushAll is not null)
            {
                try { await FlushAll(); }
                catch (Exception ex) { InkProbe.Log("TIMELINE flush-fail " + ex.Message); }
            }

            var libRoot = NoteLibrary.Current.RootDir;
            var timelineRoot = RootDir;

            // 记下「这份快照包含到的脏标记」：拍的过程中又有新保存（MarkDirty）时不清脏，下一轮再拍
            DateTime dirtySince, lastDirty;
            lock (_gate)
            {
                dirtySince = _dirtySinceUtc;
                lastDirty = _lastDirtyUtc;
            }

            var manifest = await Task.Run(() =>
            {
                try
                {
                    var store = BackupStore.Open(timelineRoot, createIfMissing: true);
                    if (store is null) return null;

                    var m = store.CreateSnapshot(libRoot, BackupScope.Timeline, trigger);
                    ApplyRetention(store);
                    return m;
                }
                catch (Exception ex)
                {
                    InkProbe.Log("TIMELINE fail " + ex.Message);
                    return null;
                }
            }).ConfigureAwait(true);

            if (manifest is not null)
            {
                lock (_gate)
                {
                    // 拍的过程中没有新改动才算干净；有的话保留脏标记让下一轮补拍
                    if (_dirtySinceUtc == dirtySince && _lastDirtyUtc == lastDirty)
                    {
                        _dirty = false;
                        _dirtySinceUtc = DateTime.MinValue;
                    }
                    _lastSnapshotAt = DateTime.Now;
                }
                InkProbe.Log($"TIMELINE snapshot {manifest.Id} trigger={trigger} entries={manifest.Entries.Count}");
                StateChanged?.Invoke();
            }
            return manifest;
        }
        finally
        {
            _createGate.Release();
        }
    }

    /// <summary>
    /// 时间线保留策略 + GC + 1 GB 上限。
    /// 可在后台线程调用。返回留下的快照数。
    /// </summary>
    public static int ApplyRetention(BackupStore store, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.Now;
        var all = store.List();   // 新的在前

        var hours = new HashSet<string>();
        var days = new HashSet<string>();
        var keep = new HashSet<string>();

        foreach (var m in all)
        {
            var age = now - m.CreatedAt;
            if (age <= TimeSpan.FromHours(24)) { keep.Add(m.Id); continue; }
            if (age <= TimeSpan.FromDays(7))
            {
                if (hours.Add($"{m.CreatedAt:yyyyMMdd-HH}")) keep.Add(m.Id);
                continue;
            }
            if (age <= TimeSpan.FromDays(30))
            {
                if (days.Add($"{m.CreatedAt:yyyyMMdd}")) keep.Add(m.Id);
                continue;
            }
        }

        store.PruneSnapshots(m => keep.Contains(m.Id));

        // 保护期 1 小时：防的是刚写完对象还没写清单就被当成孤儿
        store.CollectGarbage(DateTime.UtcNow.AddMinutes(-60));

        // 1 GB 上限：超了从最旧的快照开始丢，直到引用对象合计回到上限内
        while (true)
        {
            var remaining = store.List();
            if (remaining.Count <= 1) break;
            if (store.ReferencedBytes() <= MaxBytes) break;

            var oldest = remaining[^1];
            store.PruneSnapshots(m => m.Id != oldest.Id);
            store.CollectGarbage(DateTime.UtcNow.AddMinutes(-60));
        }

        var left = store.List();
        return left.Count;
    }

    /// <summary>供面板显示：「上次快照 20:38」。</summary>
    public string StatusText
    {
        get
        {
            var last = LastSnapshotAt;
            return last == DateTime.MinValue ? "本机时间线：还没有快照" : $"本机时间线：{last:HH:mm}";
        }
    }
}
