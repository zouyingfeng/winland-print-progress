using WinIsland.Core;

namespace PrintProgress;

/// <summary>
/// 打印机进度插件入口（必须 public sealed + 公共无参构造，且一个包只有这一个 IIslandPlugin 实现）。
///
/// 后台每秒（默认 1 秒，可在设置里改）读一次 Windows 打印队列：
///   - 有任务 → 在岛上显示当前任务（文档名、百分比，展开看打印机 / 页数 / 进度条 / 状态）；
///   - 没有任务 → 自动收起，不占岛；
///   - 任务从队列里消失 → 按最后状态判断是完成、取消还是出错，弹一条临时消息。
/// </summary>
public sealed class PrintProgressPlugin : IslandPluginBase
{
    internal const int DefaultPriority = 80;
    internal const int DefaultPollMs = 1000;
    private const int MinPollMs = 300;
    private const int MaxPollMs = 5000;

    private const string WaitingSummary = "等待首次读取打印队列…";
    private const string DisabledSummary = "已在设置中关闭，不再监视打印队列。";

    private PrintSpoolerMonitor _monitor = new();
    private readonly Dictionary<JobKey, PrintJobInfo> _tracked = new();

    private PrintJobView _view = null!;
    private IslandLiveContent _content = null!;
    private CancellationTokenSource? _polling;
    private Task? _pollTask;
    private bool _stopped;
    private bool _enabled;
    private bool _notify;
    private int _pollMs = DefaultPollMs;
    private bool _isShowing;
    private bool _spoolerDown;
    private bool _reportedFirstSnapshot;
    private int _printerCount;
    private string _statusSummary = WaitingSummary;

    protected override Task OnInitializeAsync()
    {
        // 宿主可能在「禁用 → 启用 / 重新加载」时对同一个实例再次调用这里，状态必须能重来一遍
        _stopped = false;
        _isShowing = false;
        _spoolerDown = false;
        _reportedFirstSnapshot = false;
        _printerCount = 0;
        _tracked.Clear();

        _enabled = Settings.Get("enabled", true);
        _notify = Settings.Get("notify", true);
        _pollMs = Math.Clamp(Settings.Get("poll_ms", DefaultPollMs), MinPollMs, MaxPollMs);
        _statusSummary = _enabled ? WaitingSummary : DisabledSummary;
        // 重新启用时换一份新缓存，不带上一次运行留下的旧任务
        _monitor = new PrintSpoolerMonitor();
        _pollTask = null;

        _view = new PrintJobView(Theme);
        _content = new IslandLiveContent
        {
            Priority = Settings.Get("priority", DefaultPriority),
            OwnerLabel = Manifest.Name,
            OwnerGlyph = Manifest.IconGlyph ?? "\uE749",
            OwnerAccent = Windows.UI.Color.FromArgb(255, 0, 120, 212),
            MorphView = _view,
            CompactSize = new Windows.Foundation.Size(250, 40),
            ExpandedSize = new Windows.Foundation.Size(420, 112),
        };

        Context.Island.AddSettingsPage(new SettingsPageDescriptor(
            Manifest.Id, Manifest.Name, Manifest.IconGlyph ?? "\uE749",
            () => new PrintSettingsPage(Context, this), order: 120));

        Context.Theme.Changed += OnThemeChanged;
        Context.Register(new ActionDisposable(() => Context.Theme.Changed -= OnThemeChanged));
        Context.Register(Context.OnSettingsChanged("enabled", ApplyEnabled));
        Context.Register(Context.OnSettingsChanged("notify", ApplyNotify));
        Context.Register(Context.OnSettingsChanged("poll_ms", ApplyPollInterval));

        if (_enabled) StartPolling();
        Log.Info(_enabled
            ? $"打印进度插件已启动（轮询间隔 {_pollMs}ms，完成提示{(_notify ? "开" : "关")}）"
            : "打印进度插件已启动（当前设置为不在岛上显示，暂不轮询）");
        return Task.CompletedTask;
    }

    protected override async Task OnShutdownAsync()
    {
        _stopped = true;
        // 先等后台轮询线程退出，再让宿主卸载程序集，避免卸载时还有插件代码在跑
        await StopPollingAsync();
        _tracked.Clear();
        HideIsland();
        Log.Info("打印进度插件已停用");
    }

    public string DisplayName => Manifest.Name;

    public int CurrentPollMs => Math.Clamp(Settings.Get("poll_ms", DefaultPollMs), MinPollMs, MaxPollMs);

    /// <summary>给设置页看的一行状态（UI 线程读写）。</summary>
    public string StatusSummary => _statusSummary;

    /// <summary>状态行变化时触发（UI 线程）。设置页订阅它来刷新显示，页面卸载时退订。</summary>
    public event Action? StatusChanged;

    private void OnThemeChanged()
    {
        Log.Info($"岛体主题已切换为{(Theme.IsLight ? "浅色" : "深色")}，重刷岛视图配色。");
        _view?.RefreshTheme();
    }

    private void ApplyNotify() => _notify = Settings.Get("notify", true);

    private void ApplyPollInterval()
    {
        _pollMs = Math.Clamp(Settings.Get("poll_ms", DefaultPollMs), MinPollMs, MaxPollMs);
    }

    /// <summary>是否在灵动岛上显示 / 是否轮询打印队列。</summary>
    private void ApplyEnabled()
    {
        _enabled = Settings.Get("enabled", true);
        if (_enabled)
        {
            if (_stopped) return;
            _tracked.Clear();
            _spoolerDown = false;
            StartPolling();
            UpdateSummary("正在等待打印任务…");
            Log.Info("已开启打印进度显示。");
        }
        else
        {
            _ = StopPollingAsync();
            _tracked.Clear();
            HideIsland();
            UpdateSummary(DisabledSummary);
            Log.Info("已关闭打印进度显示，停止轮询打印队列。");
        }
    }

    private void StartPolling()
    {
        if (_polling != null || _stopped) return;

        var cancellation = new CancellationTokenSource();
        _polling = cancellation;
        var token = cancellation.Token;
        _pollTask = Task.Run(() => PollLoopAsync(token), token);
    }

    /// <summary>后台轮询循环：读队列 → 编组到 UI 线程应用 → 等下一次。</summary>
    private async Task PollLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            PrintSnapshot snapshot;
            try
            {
                snapshot = _monitor.Query();
            }
            catch (Exception ex)
            {
                Log.Error("读取打印队列时出错（已忽略）", ex);
                snapshot = PrintSnapshot.Unavailable;
            }

            try
            {
                Context.RunOnUI(() =>
                {
                    if (!token.IsCancellationRequested) ApplySnapshot(snapshot);
                });
            }
            catch (Exception)
            {
                // 宿主已停用 / 卸载插件，轮询线程退出
                break;
            }

            try
            {
                await Task.Delay(Volatile.Read(ref _pollMs), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// 取消轮询并等后台循环退出（最多等 1 秒，正常在几十毫秒内结束）。
    /// 宿主卸载程序集前调用，避免还有插件代码在后台线程里跑。
    /// </summary>
    private async Task StopPollingAsync()
    {
        var cancellation = _polling;
        var task = _pollTask;
        _polling = null;
        _pollTask = null;

        if (cancellation != null)
        {
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (task != null)
        {
            await Task.WhenAny(task, Task.Delay(1000)).ConfigureAwait(true);
        }

        cancellation?.Dispose();
    }

    /// <summary>把一次队列快照应用到界面（UI 线程）。</summary>
    private void ApplySnapshot(PrintSnapshot snapshot)
    {
        if (_stopped || !_enabled) return;

        // Spooler 暂时读不到：保留现状，不把"读不到"当成"任务全结束"
        if (!snapshot.Available)
        {
            if (!_spoolerDown)
            {
                _spoolerDown = true;
                Log.Warn("读取打印队列失败：Print Spooler 服务可能未启动或不可用。");
                UpdateSummary("无法访问打印服务（Print Spooler 可能已停止）。");
            }
            return;
        }

        if (_spoolerDown)
        {
            _spoolerDown = false;
            Log.Info("打印后台服务已恢复。");
        }

        _printerCount = snapshot.PrinterCount;
        if (!_reportedFirstSnapshot)
        {
            _reportedFirstSnapshot = true;
            Log.Info($"已连上打印后台：监视 {_printerCount} 台打印机，当前 {snapshot.Jobs.Count} 个打印任务。");
        }

        var present = new HashSet<JobKey>();
        foreach (var job in snapshot.Jobs) present.Add(JobKey.From(job));

        // 上一轮还在、这一轮从队列里消失的任务 = 已结束
        List<PrintJobInfo>? finished = null;
        foreach (var (key, job) in _tracked)
        {
            if (!present.Contains(key)) (finished ??= new List<PrintJobInfo>()).Add(job);
        }

        if (finished != null)
        {
            finished.Sort((a, b) => a.JobId.CompareTo(b.JobId));
            foreach (var job in finished)
            {
                _tracked.Remove(JobKey.From(job));
                HandleFinished(job);
            }
        }

        foreach (var job in snapshot.Jobs)
        {
            var key = JobKey.From(job);
            if (_tracked.TryAdd(key, job))
                Log.Info($"发现打印任务 #{job.JobId}：{job.Document}（{job.PrinterName}，共 {job.TotalPages} 页）");
            else
                _tracked[key] = job; // 刷新最后一次已知状态，任务消失时用来判断完成/取消/出错
        }

        var primary = PrintSnapshot.SelectPrimary(snapshot.Jobs);
        if (primary is null)
        {
            HideIsland();
            UpdateSummary($"当前没有打印任务（已监视 {_printerCount} 台打印机）。");
            return;
        }

        if (!_isShowing)
        {
            _isShowing = true;
            SetContent(_content);
        }

        _view.Apply(primary, snapshot.Jobs.Count);
        UpdateSummary(DescribeSummary(primary, snapshot.Jobs.Count));
    }

    private void HideIsland()
    {
        if (!_isShowing) return;
        _isShowing = false;
        SetContent(null);
        _view.Reset();
    }

    private void HandleFinished(PrintJobInfo job)
    {
        var (title, glyph) = job.State switch
        {
            PrintJobState.Cancelling => ("已取消打印", "\uE711"),
            PrintJobState.Error => ("打印出错", "\uE783"),
            _ => ("打印完成", "\uE73E"),
        };

        Log.Info($"打印任务 #{job.JobId} 已结束（{title}）：{job.Document}（{job.PrinterName}，{job.PagesPrinted}/{job.TotalPages} 页）");
        if (!_notify) return;

        Context.Island.ShowMessage(new IslandMessage
        {
            Title = title,
            Text = Shorten(job.Document, 36),
            Glyph = glyph,
            Duration = TimeSpan.FromSeconds(4),
        });
    }

    private void UpdateSummary(string summary)
    {
        if (string.Equals(summary, _statusSummary, StringComparison.Ordinal)) return;
        _statusSummary = summary;
        try
        {
            StatusChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn($"设置页状态同步失败（已忽略）：{ex.Message}");
        }
    }

    private static string DescribeSummary(PrintJobInfo job, int jobCount)
    {
        var pages = job.TotalPages > 0
            ? $"{Math.Min(job.PagesPrinted, job.TotalPages)}/{job.TotalPages} 页"
            : "页数未知";
        var queue = jobCount > 1 ? $"，另有 {jobCount - 1} 个任务" : string.Empty;
        return $"当前任务：{Shorten(job.Document, 22)}（{Shorten(job.PrinterName, 20)}，{PrintJobStates.Describe(job.State)}，{pages}{queue}）";
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>任务身份：任务号只在同一个打印队列里唯一，所以用「打印机名（忽略大小写）+ 任务号」。</summary>
    private readonly record struct JobKey(string Printer, uint JobId)
    {
        public static JobKey From(PrintJobInfo job) => new(job.PrinterName.ToUpperInvariant(), job.JobId);
    }
}
