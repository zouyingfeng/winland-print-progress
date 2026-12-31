using System.Runtime.InteropServices;
using PrintProgress;

namespace PrintSpoolerProbe;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Console.WriteLine($"== 结构体内存布局（进程位数 {(Environment.Is64BitProcess ? "x64" : "x86")}） ==");
        var jobSize = Marshal.SizeOf<PrintNative.JobInfo1>();
        var printerSize = Marshal.SizeOf<PrintNative.PrinterInfo4>();
        Console.WriteLine($"JOB_INFO_1 = {jobSize} 字节，PRINTER_INFO_4 = {printerSize} 字节");
        Check("JOB_INFO_1 大小与本机位数一致", Environment.Is64BitProcess ? jobSize == 96 : jobSize == 64, $"实际 {jobSize}");
        Check("PRINTER_INFO_4 大小与本机位数一致", Environment.Is64BitProcess ? printerSize == 24 : printerSize == 12, $"实际 {printerSize}");

        Console.WriteLine();
        Console.WriteLine("== 纯逻辑：状态位 → 任务状态 ==");
        Check("无状态位 → 排队中", PrintJobStates.Classify(0) == PrintJobState.Queued);
        Check("SPOOLING → 后台处理", PrintJobStates.Classify(PrintJobStates.Spooling) == PrintJobState.Spooling);
        Check("PRINTING → 正在打印", PrintJobStates.Classify(PrintJobStates.Printing) == PrintJobState.Printing);
        Check("SPOOLING|PRINTING → 正在打印", PrintJobStates.Classify(PrintJobStates.Spooling | PrintJobStates.Printing) == PrintJobState.Printing);
        Check("PAUSED 压过 PRINTING", PrintJobStates.Classify(PrintJobStates.Paused | PrintJobStates.Printing) == PrintJobState.Paused);
        Check("OFFLINE 压过 PRINTING", PrintJobStates.Classify(PrintJobStates.Offline | PrintJobStates.Printing) == PrintJobState.Blocked);
        Check("PAPEROUT 压过 PRINTING", PrintJobStates.Classify(PrintJobStates.PaperOut | PrintJobStates.Printing) == PrintJobState.Blocked);
        Check("ERROR 压过 PAUSED", PrintJobStates.Classify(PrintJobStates.Error | PrintJobStates.Paused) == PrintJobState.Error);
        Check("DELETING 压过 ERROR", PrintJobStates.Classify(PrintJobStates.Deleting | PrintJobStates.Error) == PrintJobState.Cancelling);
        Check("保留的已打印任务被识别", PrintJobStates.IsRetainedFinished(PrintJobStates.Printed));
        Check("保留的已完成任务被识别", PrintJobStates.IsRetainedFinished(PrintJobStates.Complete));
        Check("正在打印但带 PRINTED 位不算保留完成", !PrintJobStates.IsRetainedFinished(PrintJobStates.Printed | PrintJobStates.Printing));
        Check("后台处理中不算保留完成", !PrintJobStates.IsRetainedFinished(PrintJobStates.Spooling));

        Console.WriteLine();
        Console.WriteLine("== 纯逻辑：挑主任务 ==");
        var spooling = Job("A", 1, 0, PrintJobStates.Spooling);
        var queued1 = Job("A", 2, 1, 0);
        var printing = Job("A", 3, 0, PrintJobStates.Printing);
        var paused = Job("B", 4, 0, PrintJobStates.Paused);
        Check("后台处理优先于排队", PrintSnapshot.SelectPrimary(new[] { queued1, spooling })?.JobId == 1);
        Check("正在打印优先于后台处理", PrintSnapshot.SelectPrimary(new[] { spooling, printing })?.JobId == 3);
        Check("多台打印机都在打印时按任务号取小者", PrintSnapshot.SelectPrimary(new[] { paused, printing })?.JobId == 3);
        Check("排队任务按位置先后", PrintSnapshot.SelectPrimary(new[] { Job("A", 9, 2, 0), Job("A", 8, 1, 0) })?.JobId == 8);
        Check("位置 0 的排队任务排在位置 1 之后", PrintSnapshot.SelectPrimary(new[] { Job("A", 5, 0, 0), Job("A", 6, 1, 0) })?.JobId == 6);
        Check("空队列返回 null", PrintSnapshot.SelectPrimary(Array.Empty<PrintJobInfo>()) is null);

        Console.WriteLine();
        Console.WriteLine("== 纯逻辑：进度分数 ==");
        Check("4/10 页 → 0.4", Math.Abs((Job("A", 1, 0, 0, total: 10, printed: 4).Fraction ?? -1) - 0.4) < 1e-9);
        Check("总页数 0 → null", Job("A", 1, 0, 0, total: 0, printed: 0).Fraction is null);
        Check("已打印超过总页数夹到 1", Job("A", 1, 0, 0, total: 10, printed: 12).Fraction == 1);
        Check("已打印 0 页 → 0", Job("A", 1, 0, 0, total: 10, printed: 0).Fraction == 0);

        Console.WriteLine();
        Console.WriteLine("== 界面呈现规则：百分比文字 / 页数行 / 是否滑动进度条 ==");
        {
            var printingNoPages = Job("P", 1, 0, PrintJobStates.Printing);
            Check("打印中、总页数未知 → 滑动 + 打印中 + 页数统计中",
                PrintJobDisplay.IsIndeterminate(printingNoPages)
                && PrintJobDisplay.PercentText(printingNoPages) == "打印中"
                && PrintJobDisplay.PagesText(printingNoPages) == "页数统计中");

            var spoolingUnknown = Job("P", 1, 0, PrintJobStates.Spooling);
            Check("后台处理、总页数未知 → 滑动 + 准备中",
                PrintJobDisplay.IsIndeterminate(spoolingUnknown) && PrintJobDisplay.PercentText(spoolingUnknown) == "准备中");

            var printingZero = Job("P", 1, 0, PrintJobStates.Printing, total: 10, printed: 0);
            Check("打印中、有总页数还没数到页 → 滑动 + 打印中 + 共 10 页",
                PrintJobDisplay.IsIndeterminate(printingZero)
                && PrintJobDisplay.PercentText(printingZero) == "打印中"
                && PrintJobDisplay.PagesText(printingZero) == "共 10 页");

            var printingMid = Job("P", 1, 0, PrintJobStates.Printing, total: 10, printed: 4);
            Check("打印中、已打印 4/10 → 确定进度 + 40% + 已打印 4 / 10 页",
                !PrintJobDisplay.IsIndeterminate(printingMid)
                && PrintJobDisplay.PercentText(printingMid) == "40%"
                && PrintJobDisplay.PagesText(printingMid) == "已打印 4 / 10 页");

            var spoolingMid = Job("P", 1, 0, PrintJobStates.Spooling, total: 5, printed: 1);
            Check("后台处理、已有页数 → 确定进度 + 20%",
                !PrintJobDisplay.IsIndeterminate(spoolingMid) && PrintJobDisplay.PercentText(spoolingMid) == "20%");

            var queuedKnown = Job("P", 1, 1, 0, total: 10, printed: 0);
            Check("排队中、有总页数 → 不滑动 + 0% + 共 10 页",
                !PrintJobDisplay.IsIndeterminate(queuedKnown)
                && PrintJobDisplay.PercentText(queuedKnown) == "0%"
                && PrintJobDisplay.PagesText(queuedKnown) == "共 10 页");

            var queuedUnknown = Job("P", 1, 1, 0);
            Check("排队中、总页数未知 → 不滑动 + 排队中",
                !PrintJobDisplay.IsIndeterminate(queuedUnknown) && PrintJobDisplay.PercentText(queuedUnknown) == "排队中");

            var pausedZero = Job("P", 1, 0, PrintJobStates.Paused, total: 10, printed: 0);
            Check("已暂停、还没数到页 → 不滑动 + 0%",
                !PrintJobDisplay.IsIndeterminate(pausedZero) && PrintJobDisplay.PercentText(pausedZero) == "0%");

            var pausedUnknown = Job("P", 1, 0, PrintJobStates.Paused);
            Check("已暂停、总页数未知 → 不滑动 + 已暂停",
                !PrintJobDisplay.IsIndeterminate(pausedUnknown) && PrintJobDisplay.PercentText(pausedUnknown) == "已暂停");

            var over = Job("P", 1, 0, PrintJobStates.Printing, total: 5, printed: 9);
            Check("已打印页数超过总页数 → 100% 且不越界",
                !PrintJobDisplay.IsIndeterminate(over)
                && PrintJobDisplay.PercentText(over) == "100%"
                && PrintJobDisplay.PagesText(over) == "已打印 5 / 5 页");
        }

        Console.WriteLine();
        Console.WriteLine("== 状态文案 ==");
        Check("正在打印 / 准备中 / 排队中", PrintJobStates.Describe(PrintJobState.Printing) == "正在打印"
            && PrintJobStates.Describe(PrintJobState.Spooling) == "正在后台处理"
            && PrintJobStates.ShortLabel(PrintJobState.Spooling) == "准备中"
            && PrintJobStates.ShortLabel(PrintJobState.Queued) == "排队中");

        Console.WriteLine();
        Console.WriteLine("== 缓存策略：队列偶发读失败沿用旧数据，连续失败过多就丢弃 ==");
        {
            var monitor = new PrintSpoolerMonitor();
            var job = Job("P1", 7, 0, PrintJobStates.Printing, total: 5, printed: 2);
            var okA = true;
            PrintSnapshot QueryFake(IReadOnlyList<string> printers) => monitor.Query(printers, (name, jobs) =>
            {
                if (name == "P1")
                {
                    if (!okA) return false;
                    jobs.Add(job);
                    return true;
                }
                return true; // P2：永远空队列、读成功
            });

            Check("首次读取成功拿到任务", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 1);
            okA = false;
            Check("第 1 次读失败：沿用上次任务", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 1);
            Check("第 2 次连续失败：仍沿用", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 1);
            Check("第 3 次连续失败：仍沿用", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 1);
            Check("第 4 次连续失败：丢弃旧任务（不挂幽灵任务）", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 0);

            okA = true;
            Check("恢复读取后重新拿到任务", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 1);
            okA = false;
            Check("恢复后重新计数：1 次失败仍沿用", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 1);
            Check("打印机从列表消失：旧任务立即丢弃", QueryFake(new[] { "P2" }).Jobs.Count == 0);
            Check("消失后再出现且读失败：不恢复旧任务", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 0);

            okA = true;
            QueryFake(new[] { "P1", "P2" });
            okA = false;
            Check("恢复读取后失败计数清零：连续失败重新从 1 计", QueryFake(new[] { "P1", "P2" }).Jobs.Count == 1);
        }

        Console.WriteLine();
        Console.WriteLine("== 真实调用 winspool.drv ==");
        try
        {
            var monitor = new PrintSpoolerMonitor();
            for (var round = 1; round <= 2; round++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var snapshot = monitor.Query();
                sw.Stop();
                Console.WriteLine($"第 {round} 次查询：Available={snapshot.Available}，打印机 {snapshot.PrinterCount} 台，队列任务 {snapshot.Jobs.Count} 个，耗时 {sw.ElapsedMilliseconds}ms");
                foreach (var job in snapshot.Jobs)
                {
                    Console.WriteLine($"  - [{job.PrinterName}] #{job.JobId} 《{job.Document}》 {job.PagesPrinted}/{job.TotalPages} 页 状态={PrintJobStates.Describe(job.State)} 位置={job.Position} 原始状态位=0x{job.Status:X}");
                }
            }
            Console.WriteLine("真实调用未抛异常。");
        }
        catch (Exception ex)
        {
            Check("真实调用 winspool.drv 不抛异常", false, ex.GetType().Name + ": " + ex.Message);
        }

        Console.WriteLine();
        Console.WriteLine($"结果：通过 {_passed} 项，失败 {_failed} 项。");
        return _failed == 0 ? 0 : 1;
    }

    private static PrintJobInfo Job(string printer, uint id, uint position, uint status, uint total = 0, uint printed = 0)
        => new(printer, id, "测试文档", total, printed, status, string.Empty, position);

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) _passed++;
        else _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail is null ? string.Empty : $"（{detail}）")}");
    }
}
