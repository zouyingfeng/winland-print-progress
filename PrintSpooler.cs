using System.Runtime.InteropServices;
using System.Text;

namespace PrintProgress;

/// <summary>打印任务在队列里的状态（由 Spooler 的 JOB_STATUS_* 位推导）。</summary>
public enum PrintJobState
{
    Queued,
    Spooling,
    Printing,
    Paused,
    Blocked,
    Error,
    Cancelling,
}

/// <summary>JOB_INFO_1.Status 里各个状态位（winspool.h）。</summary>
public static class PrintJobStates
{
    public const uint Paused = 0x00000001;
    public const uint Error = 0x00000002;
    public const uint Deleting = 0x00000004;
    public const uint Spooling = 0x00000008;
    public const uint Printing = 0x00000010;
    public const uint Offline = 0x00000020;
    public const uint PaperOut = 0x00000040;
    public const uint Printed = 0x00000080;
    public const uint Deleted = 0x00000100;
    public const uint BlockedDevQ = 0x00000200;
    public const uint UserIntervention = 0x00000400;
    public const uint Restart = 0x00000800;
    public const uint Complete = 0x00001000;
    public const uint Retained = 0x00002000;
    public const uint RenderingLocally = 0x00004000;

    /// <summary>
    /// 状态位 → 对外状态。优先级：取消中 &gt; 出错 &gt; 暂停 &gt; 打印机未就绪 &gt; 正在打印 &gt; 后台处理 &gt; 排队。
    /// 都没有时按排队处理（刚提交、Spooler 还没来得及置位）。
    /// </summary>
    public static PrintJobState Classify(uint status)
    {
        if ((status & (Deleting | Deleted)) != 0) return PrintJobState.Cancelling;
        if ((status & Error) != 0) return PrintJobState.Error;
        if ((status & Paused) != 0) return PrintJobState.Paused;
        if ((status & (Offline | PaperOut | UserIntervention | BlockedDevQ)) != 0) return PrintJobState.Blocked;
        if ((status & Printing) != 0) return PrintJobState.Printing;
        if ((status & Spooling) != 0) return PrintJobState.Spooling;
        return PrintJobState.Queued;
    }

    /// <summary>
    /// 「保留打印的文档」或驱动延迟清理时，已打完的任务会留在队列里并带 Printed/Complete 位。
    /// 这种任务不是「进行中」，不应当作正在打印展示。
    /// </summary>
    public static bool IsRetainedFinished(uint status)
        => (status & (Printed | Complete)) != 0
           && (status & (Printing | Spooling | Deleting)) == 0;

    public static string Describe(PrintJobState state) => state switch
    {
        PrintJobState.Printing => "正在打印",
        PrintJobState.Spooling => "正在后台处理",
        PrintJobState.Paused => "已暂停",
        PrintJobState.Blocked => "打印机未就绪",
        PrintJobState.Error => "打印出错",
        PrintJobState.Cancelling => "正在取消",
        _ => "排队中",
    };

    /// <summary>小岛右侧的短标签：页数未知时用它代替百分比。</summary>
    public static string ShortLabel(PrintJobState state) => state switch
    {
        PrintJobState.Printing => "打印中",
        PrintJobState.Spooling => "准备中",
        PrintJobState.Paused => "已暂停",
        PrintJobState.Blocked => "未就绪",
        PrintJobState.Error => "出错",
        PrintJobState.Cancelling => "取消中",
        _ => "排队中",
    };
}

/// <summary>一次队列快照里的单个打印任务（只读值对象，可跨线程传递）。</summary>
public sealed record PrintJobInfo(
    string PrinterName,
    uint JobId,
    string Document,
    uint TotalPages,
    uint PagesPrinted,
    uint Status,
    string StatusText,
    uint Position)
{
    public PrintJobState State => PrintJobStates.Classify(Status);

    /// <summary>0..1 的进度；TotalPages 为 0（驱动还没统计出页数）时返回 null。</summary>
    public double? Fraction => TotalPages > 0
        ? Math.Clamp((double)PagesPrinted / TotalPages, 0, 1)
        : null;
}

/// <summary>任务在界面上的文字 / 进度呈现规则（纯函数，方便测试）。</summary>
public static class PrintJobDisplay
{
    /// <summary>
    /// 任务在动（正在打印 / 后台处理中）但还数不出百分比时，进度条用"不确定进度"的滑动动画；
    /// 排队 / 暂停 / 出错等不动的情况、以及已经有页数的情况，都用确定进度条。
    /// </summary>
    public static bool IsIndeterminate(PrintJobInfo job)
        => (job.State is PrintJobState.Printing or PrintJobState.Spooling)
           && (job.TotalPages == 0 || job.PagesPrinted == 0);

    /// <summary>小岛右侧文字：能算出百分比就显示百分比，否则显示三字状态标签（打印中 / 准备中 / 排队中…）。</summary>
    public static string PercentText(PrintJobInfo job)
    {
        if (job.TotalPages == 0 || (job.PagesPrinted == 0 && IsIndeterminate(job)))
            return PrintJobStates.ShortLabel(job.State);
        return $"{Math.Clamp((double)job.PagesPrinted / job.TotalPages * 100, 0, 100):0}%";
    }

    /// <summary>展开态的页数行：未知 → 页数统计中；一页没数 → 共 N 页；数了 → 已打印 x / y 页。</summary>
    public static string PagesText(PrintJobInfo job)
    {
        if (job.TotalPages == 0) return "页数统计中";
        return job.PagesPrinted == 0
            ? $"共 {job.TotalPages} 页"
            : $"已打印 {Math.Min(job.PagesPrinted, job.TotalPages)} / {job.TotalPages} 页";
    }
}

/// <summary>某一时刻所有打印队列的只读快照。</summary>
public sealed record PrintSnapshot(IReadOnlyList<PrintJobInfo> Jobs, int PrinterCount, bool Available)
{
    /// <summary>打印后台服务（Spooler）读不到时的快照。</summary>
    public static PrintSnapshot Unavailable { get; } = new(Array.Empty<PrintJobInfo>(), 0, false);

    /// <summary>
    /// 从队列里挑一个「最该展示」的任务：
    /// 占着打印机的（打印中 / 暂停 / 出错 / 未就绪 / 取消中）优先，其次是后台处理中，最后才是排队；
    /// 同一档里按队列位置升序，再按任务号。
    /// </summary>
    public static PrintJobInfo? SelectPrimary(IReadOnlyList<PrintJobInfo> jobs)
    {
        PrintJobInfo? best = null;
        foreach (var job in jobs)
        {
            if (best is null || Compare(job, best) < 0) best = job;
        }
        return best;
    }

    private static int Compare(PrintJobInfo a, PrintJobInfo b)
    {
        var byRank = Rank(a.State).CompareTo(Rank(b.State));
        if (byRank != 0) return byRank;

        var byPosition = NormalizedPosition(a).CompareTo(NormalizedPosition(b));
        if (byPosition != 0) return byPosition;

        return a.JobId.CompareTo(b.JobId);
    }

    // Position 为 0 表示任务正在被处理（不在排队位置里），排在所有排队任务之后按任务号兜底
    private static uint NormalizedPosition(PrintJobInfo job) => job.Position == 0 ? uint.MaxValue : job.Position;

    private static int Rank(PrintJobState state) => state switch
    {
        PrintJobState.Queued => 2,
        PrintJobState.Spooling => 1,
        _ => 0,
    };
}

/// <summary>
/// 通过 winspool.drv 读本机打印队列（本机 + 已连接的网络打印机）。
/// 每次 Query 独立完成一次快照；只有轮询线程顺序调用它，不是线程安全的。
/// </summary>
public sealed class PrintSpoolerMonitor
{
    private const uint MaxJobsPerQueue = 256;
    private const int MaxTextLength = 120;

    /// <summary>某个队列连续读失败超过这个次数后，就不再沿用旧数据（避免界面一直挂着早就结束的"幽灵任务"）。</summary>
    private const int MaxStaleReads = 3;

    // 上一次读取成功的每个队列的任务：某个队列偶发读取失败时沿用，
    // 避免任务从快照里「消失」而被误判成打印完成。
    private readonly Dictionary<string, List<PrintJobInfo>> _lastGood = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _consecutiveFailures = new(StringComparer.OrdinalIgnoreCase);

    public PrintSnapshot Query()
    {
        var printers = EnumeratePrinters(out var available);
        if (!available) return PrintSnapshot.Unavailable;
        return Query(printers, TryCollectJobs);
    }

    /// <summary>
    /// 按给定的打印机列表和读取器收集一次快照（读取器返回 false 表示这个队列这次没读成功）。
    /// 单独拆出来是为了让测试可以用假读取器验证缓存 / 过期策略。
    /// </summary>
    internal PrintSnapshot Query(IReadOnlyList<string> printers, Func<string, List<PrintJobInfo>, bool> collect)
    {
        var all = new List<PrintJobInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var printer in printers)
        {
            seen.Add(printer);
            var jobs = new List<PrintJobInfo>();
            if (collect(printer, jobs))
            {
                _consecutiveFailures.Remove(printer);
                if (jobs.Count == 0) _lastGood.Remove(printer);
                else _lastGood[printer] = jobs;
            }
            else
            {
                var failures = _consecutiveFailures.TryGetValue(printer, out var count) ? count + 1 : 1;
                _consecutiveFailures[printer] = failures;

                if (failures <= MaxStaleReads && _lastGood.TryGetValue(printer, out var cached))
                    jobs = cached;
                else
                    _lastGood.Remove(printer);
            }
            all.AddRange(jobs);
        }

        // 已经从系统里删掉的打印机不再保留旧数据
        foreach (var name in _lastGood.Keys.Where(k => !seen.Contains(k)).ToList())
            _lastGood.Remove(name);
        foreach (var name in _consecutiveFailures.Keys.Where(k => !seen.Contains(k)).ToList())
            _consecutiveFailures.Remove(name);

        return new PrintSnapshot(all, printers.Count, true);
    }

    private static List<string> EnumeratePrinters(out bool available)
    {
        const uint flags = PrintNative.PrinterEnumLocal | PrintNative.PrinterEnumConnections;
        var printers = new List<string>();
        available = false;
        uint needed = 0;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = needed > 0 ? Marshal.AllocHGlobal((int)needed) : IntPtr.Zero;
            try
            {
                if (PrintNative.EnumPrinters(flags, null, 4, buffer, needed, out needed, out var returned))
                {
                    available = true;
                    var size = Marshal.SizeOf<PrintNative.PrinterInfo4>();
                    for (var i = 0; i < returned; i++)
                    {
                        var info = Marshal.PtrToStructure<PrintNative.PrinterInfo4>(IntPtr.Add(buffer, (int)i * size));
                        var name = Marshal.PtrToStringUni(info.PrinterName);
                        if (!string.IsNullOrWhiteSpace(name) && !printers.Contains(name, StringComparer.OrdinalIgnoreCase))
                            printers.Add(name);
                    }
                    return printers;
                }

                // 第一次传空缓冲区必然拿到 ERROR_INSUFFICIENT_BUFFER + 需要的字节数
                if (Marshal.GetLastWin32Error() != PrintNative.ErrorInsufficientBuffer || needed == 0) break;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
        }

        return printers;
    }

    /// <summary>读一个打印队列的全部任务。返回 false 表示这次读取失败（调用方会沿用上次成功的结果）。</summary>
    private static bool TryCollectJobs(string printer, List<PrintJobInfo> jobs)
    {
        if (!PrintNative.OpenPrinter(printer, out var handle, IntPtr.Zero)) return false;
        try
        {
            uint needed = 0;
            // 队列为空时这次调用会直接成功；有任务时返回 ERROR_INSUFFICIENT_BUFFER 并给出所需字节数
            if (PrintNative.EnumJobs(handle, 0, MaxJobsPerQueue, 1, IntPtr.Zero, 0, out needed, out var initialReturned))
                return true;
            if (Marshal.GetLastWin32Error() != PrintNative.ErrorInsufficientBuffer) return false;
            if (needed == 0) return initialReturned == 0;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                needed = Math.Max(needed, 1);
                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!PrintNative.EnumJobs(handle, 0, MaxJobsPerQueue, 1, buffer, needed, out needed, out var returned))
                    {
                        // 两次调用之间队列变了：按新的 needed 重试
                        if (Marshal.GetLastWin32Error() != PrintNative.ErrorInsufficientBuffer) return false;
                        continue;
                    }

                    var size = Marshal.SizeOf<PrintNative.JobInfo1>();
                    for (var i = 0; i < returned; i++)
                    {
                        var info = Marshal.PtrToStructure<PrintNative.JobInfo1>(IntPtr.Add(buffer, (int)i * size));
                        if (PrintJobStates.IsRetainedFinished(info.Status)) continue;

                        jobs.Add(new PrintJobInfo(
                            printer,
                            info.JobId,
                            CleanText(Marshal.PtrToStringUni(info.Document), "未命名文档"),
                            info.TotalPages,
                            info.PagesPrinted,
                            info.Status,
                            CleanText(Marshal.PtrToStringUni(info.StatusText), string.Empty),
                            info.Position));
                    }
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return false;
        }
        finally
        {
            PrintNative.ClosePrinter(handle);
        }
    }

    /// <summary>去掉控制字符、压掉首尾空白并限长，避免超长/异常文档名撑坏界面或日志。</summary>
    private static string CleanText(string? raw, string fallback)
    {
        if (string.IsNullOrEmpty(raw)) return fallback;

        var builder = new StringBuilder(Math.Min(raw.Length, MaxTextLength + 1));
        foreach (var ch in raw)
        {
            if (builder.Length >= MaxTextLength)
            {
                builder.Append('…');
                break;
            }
            builder.Append(char.IsControl(ch) ? ' ' : ch);
        }

        var text = builder.ToString().Trim();
        return text.Length == 0 ? fallback : text;
    }
}

internal static class PrintNative
{
    public const uint PrinterEnumLocal = 0x00000002;
    public const uint PrinterEnumConnections = 0x00000004;
    public const int ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    public struct PrinterInfo4
    {
        public IntPtr PrinterName;
        public IntPtr ServerName;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SystemTime
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    /// <summary>JOB_INFO_1W 的内存布局（字段顺序必须与 winspool.h 一致）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct JobInfo1
    {
        public uint JobId;
        public IntPtr PrinterName;
        public IntPtr MachineName;
        public IntPtr UserName;
        public IntPtr Document;
        public IntPtr Datatype;
        public IntPtr StatusText;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        public SystemTime Submitted;
    }

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumPrinters(
        uint flags, string? name, uint level, IntPtr buffer, uint bufferSize, out uint needed, out uint returned);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenPrinter(string printerName, out IntPtr handle, IntPtr defaults);

    [DllImport("winspool.drv", EntryPoint = "EnumJobsW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumJobs(
        IntPtr handle, uint firstJob, uint jobCount, uint level, IntPtr jobs, uint bufferSize, out uint needed, out uint returned);

    [DllImport("winspool.drv", EntryPoint = "ClosePrinter", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ClosePrinter(IntPtr handle);
}
