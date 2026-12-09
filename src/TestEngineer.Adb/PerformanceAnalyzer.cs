using System.Globalization;
using System.Text;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb;

/// <summary>多帧 top 聚合后的一个进程（平均值按全部帧计算，未出现在某帧视为 0%）。</summary>
public sealed record CpuAggregate(int Pid, string Name, string? User, double Average, double Peak, int Hits);

/// <summary>把解析结果汇总成排行，并给出「主要高在哪」的简短结论。纯函数，便于测试。</summary>
public static class PerformanceAnalyzer
{
    /// <summary>后台类 OOM 分组：处于这些分组仍高占用值得关注。</summary>
    private static readonly HashSet<string> BackgroundGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "A Services", "B Services", "Previous", "Cached", "Backup", "Heavy Weight", "Service", "Services",
    };

    public static bool IsBackground(string? oomGroup) => oomGroup is not null && BackgroundGroups.Contains(oomGroup);

    /// <summary>聚合多帧 top，去掉 top 自身，按平均 CPU 降序取前 <paramref name="top"/> 名。</summary>
    public static IReadOnlyList<CpuAggregate> AggregateCpu(IReadOnlyList<TopFrame> frames, int top)
    {
        if (frames.Count == 0)
        {
            return [];
        }

        var map = new Dictionary<int, (string Name, string? User, double Sum, double Peak, int Hits)>();
        foreach (var frame in frames)
        {
            foreach (var p in frame.Processes)
            {
                if (p.Name == "top" && p.User == "shell")
                {
                    continue;
                }

                map.TryGetValue(p.Pid, out var acc);
                map[p.Pid] = (p.Name, string.IsNullOrEmpty(p.User) ? acc.User : p.User,
                    acc.Sum + p.CpuPercent, Math.Max(acc.Peak, p.CpuPercent), acc.Hits + (p.CpuPercent > 0 ? 1 : 0));
            }
        }

        return map
            .Select(kv => new CpuAggregate(kv.Key, kv.Value.Name, kv.Value.User, kv.Value.Sum / frames.Count, kv.Value.Peak, kv.Value.Hits))
            .Where(a => a.Average > 0)
            .OrderByDescending(a => a.Average)
            .ThenByDescending(a => a.Peak)
            .Take(Math.Max(1, top))
            .ToList();
    }

    /// <summary>按 pid 匹配 cpuinfo，pid 已变化时退回进程名匹配。</summary>
    public static CpuInfoProcess? MatchCpuInfo(CpuInfoDump? dump, int pid, string name)
    {
        if (dump is null)
        {
            return null;
        }

        var bare = name.Trim('[', ']');
        return dump.Processes.FirstOrDefault(p => p.Pid == pid)
               ?? dump.Processes.FirstOrDefault(p => string.Equals(p.Name, bare, StringComparison.Ordinal));
    }

    public static CpuHotspot DescribeCpu(CpuAggregate a, CpuInfoProcess? info, ProcessStatusInfo? status, string? oomGroup, int samples)
    {
        var parts = new List<string>();
        string main;
        double? userShare = null, kernelShare = null;
        if (info is not null && info.UserPercent + info.KernelPercent > 0)
        {
            var sum = info.UserPercent + info.KernelPercent;
            userShare = info.UserPercent / sum;
            kernelShare = info.KernelPercent / sum;
        }

        var bareName = a.Name.Trim('[', ']');
        // toybox top 用方括号标出内核线程；旧版 top 没有标记，按常见名字识别。
        var isKernelThread = a.Name.StartsWith('[') || (a.User == "root" && IsKernelThreadName(bareName));
        if (isKernelThread)
        {
            main = Loc.T("内核线程");
            parts.Add(KernelThreadHint(bareName));
        }
        else if (kernelShare is { } k && userShare is { } u)
        {
            if (k >= 0.6)
            {
                main = Loc.T("内核态");
                parts.Add(Loc.F($"内核态占 {k:P0}，多为系统调用、Binder 通信或 IO"));
            }
            else if (k <= 0.4)
            {
                main = Loc.T("用户态");
                parts.Add(Loc.F($"用户态占 {u:P0}，主要是自身计算（业务逻辑、渲染、解码等）"));
            }
            else
            {
                main = Loc.T("用户态 + 内核态");
                parts.Add(Loc.F($"用户态 {u:P0} / 内核态 {k:P0}，计算与系统调用都较多"));
            }
        }
        else
        {
            main = "CPU";
            parts.Add(Loc.T("未取到用户态 / 内核态拆分"));
        }

        if (samples > 1 && a.Peak >= 10 && a.Peak >= a.Average * 2)
        {
            parts.Add(Loc.F($"峰值 {a.Peak:F1}%，占用波动大，间歇性高负载"));
        }
        else if (samples > 1 && a.Hits >= samples && a.Average >= 20)
        {
            parts.Add(Loc.T("每次采样都在高位，持续占用"));
        }

        if (info?.MajorFaults >= 100)
        {
            parts.Add(Loc.F($"主缺页 {info.MajorFaults} 次，频繁从存储读取（内存紧张或大文件映射）"));
        }

        if (status?.Threads >= 200)
        {
            parts.Add(Loc.F($"线程 {status.Threads} 个，偏多"));
        }

        if (IsBackground(oomGroup) && a.Average >= 5)
        {
            parts.Add(Loc.F($"处于后台（{oomGroup}）仍占用 CPU，疑似后台任务未停止"));
        }

        return new CpuHotspot(
            a.Pid, a.Name, a.User, a.Average, a.Peak, a.Hits,
            info?.UserPercent, info?.KernelPercent, info?.MajorFaults,
            status?.Threads, oomGroup, main, parts);
    }

    public static MemoryHotspot DescribeMemory(MemInfoProcess p, AppMemoryBreakdown? b, ProcessStatusInfo? status, string? oomGroup)
    {
        var parts = new List<string>();
        string main;
        double share = 0;
        var pss = b?.TotalPssKb > 0 ? b.TotalPssKb : p.PssKb;
        if (b is null || pss <= 0)
        {
            main = "PSS";
            parts.Add(Loc.T("仅有 PSS 总量，未能拆分（权限受限或进程已退出）"));
        }
        else
        {
            var categories = Categories(b);
            var top = categories.MaxBy(c => c.Kb);
            main = top.Name;
            share = (double)top.Kb / pss;
            parts.Add(CategoryHint(top.Name, share));
            if (top.Name == "System")
            {
                var app = categories.Where(c => c.Name != "System").MaxBy(c => c.Kb);
                if (app.Kb > 0)
                {
                    parts.Add(Loc.F($"应用可控部分以 {app.Name} 为主（{(double)app.Kb / pss:P0}，{FormatKb(app.Kb)}）"));
                }
            }

            if (b.NativeHeapKb > 0 && b.BitmapMallocedKb is >= 50 * 1024 && top.Name == "Native Heap")
            {
                parts.Add(Loc.F($"其中 Bitmap {FormatKb(b.BitmapMallocedKb.Value)}"));
            }

            if (b.Activities >= 5)
            {
                parts.Add(Loc.F($"存活 Activity {b.Activities} 个，若界面已退出仍存在，疑似 Activity 泄漏"));
            }

            if (b.Views >= 10000)
            {
                parts.Add(Loc.F($"View 对象 {b.Views} 个，界面层级过深或存在泄漏"));
            }

            if (b.TotalSwapPssKb >= 100 * 1024)
            {
                parts.Add(Loc.F($"已换出 {FormatKb(b.TotalSwapPssKb.Value)} 到 ZRAM，内存压力较大"));
            }
        }

        if (status?.Threads >= 200)
        {
            parts.Add(Loc.F($"线程 {status.Threads} 个，偏多"));
        }

        if (IsBackground(oomGroup) && pss >= 200 * 1024)
        {
            parts.Add(Loc.F($"处于后台（{oomGroup}）仍占用 {FormatKb(pss)}"));
        }

        return new MemoryHotspot(p.Pid, p.Name, pss, b, status?.Threads, oomGroup, main, share, parts);
    }

    public static IReadOnlyList<(string Name, long Kb)> Categories(AppMemoryBreakdown b) =>
    [
        ("Java Heap", b.JavaHeapKb),
        ("Native Heap", b.NativeHeapKb),
        ("Graphics", b.GraphicsKb),
        ("Code", b.CodeKb),
        ("Stack", b.StackKb),
        ("Private Other", b.PrivateOtherKb),
        ("System", b.SystemKb),
    ];

    /// <summary>一行类别构成，如 “Java Heap 82.1 MB · Native Heap 85.3 MB …”，按占用降序、省略 0。</summary>
    public static string FormatBreakdown(AppMemoryBreakdown b) =>
        string.Join(" · ", Categories(b).Where(c => c.Kb > 0).OrderByDescending(c => c.Kb).Select(c => c.Name + " " + FormatKb(c.Kb)));

    public static string FormatKb(long kb) => kb >= 1024 * 1024
        ? (kb / 1024d / 1024d).ToString("F2", CultureInfo.InvariantCulture) + " GB"
        : (kb / 1024d).ToString("F1", CultureInfo.InvariantCulture) + " MB";

    /// <summary>导出 / 复制用的纯文本报告。</summary>
    public static string FormatReport(PerformanceReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Loc.T("TestEngineer 性能分析报告"));
        sb.AppendLine(Loc.F($"设备：{r.Serial}    时间：{r.CapturedAt:yyyy-MM-dd HH:mm:ss}"));
        sb.AppendLine(Loc.F($"CPU 采样：{r.Samples} 次 × {r.IntervalSeconds} 秒"));
        sb.AppendLine(SummaryLine(r));
        sb.AppendLine();

        sb.AppendLine(Loc.F($"== CPU Top {r.Cpu.Count}（单核满载 = 100%）=="));
        if (r.Cpu.Count == 0)
        {
            sb.AppendLine(Loc.T("（无数据）"));
        }

        for (var i = 0; i < r.Cpu.Count; i++)
        {
            var c = r.Cpu[i];
            sb.Append(CultureInfo.InvariantCulture, $"{i + 1,2}. {c.Name} (pid {c.Pid}");
            if (!string.IsNullOrEmpty(c.User)) sb.Append(", ").Append(c.User);
            sb.Append(")  ");
            sb.AppendLine(CpuMetrics(c));
            sb.AppendLine("    " + Loc.F($"主要：{Loc.Refresh(c.MainCategory)} — {c.Conclusion}"));
        }

        sb.AppendLine();
        sb.AppendLine(Loc.F($"== 内存 Top {r.Memory.Count}（按 PSS）=="));
        if (r.Memory.Count == 0)
        {
            sb.AppendLine(Loc.T("（无数据）"));
        }

        for (var i = 0; i < r.Memory.Count; i++)
        {
            var m = r.Memory[i];
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{i + 1,2}. {m.Name} (pid {m.Pid})  ") + MemoryMetrics(m));
            if (m.Breakdown is { } b)
            {
                sb.AppendLine("    " + FormatBreakdown(b));
            }

            var head = m.MainShare > 0 ? $"{m.MainCategory} {(m.MainShare * 100).ToString("F0", CultureInfo.InvariantCulture)}%" : m.MainCategory;
            sb.AppendLine("    " + Loc.F($"主要：{head} — {m.Conclusion}"));
        }

        if (r.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("提示："));
            foreach (var w in r.Warnings)
            {
                sb.AppendLine("  - " + w);
            }
        }

        return sb.ToString();
    }

    public static string SummaryLine(PerformanceReport r)
    {
        var parts = new List<string>();
        if (r.CpuCapacityPercent is { } cap)
        {
            parts.Add(r.CpuBusyPercent is { } busy
                ? Loc.F($"CPU 容量 {cap:F0}%（{cap / 100:F0} 核），忙碌 {busy:F0}%")
                : Loc.F($"CPU 容量 {cap:F0}%（{cap / 100:F0} 核）"));
        }

        if (!string.IsNullOrWhiteSpace(r.Load))
        {
            parts.Add("Load " + r.Load);
        }

        if (r.TotalRamKb is { } total)
        {
            parts.Add(r.FreeRamKb is { } free
                ? Loc.F($"内存 {FormatKb(total)}，可用 {FormatKb(free)}")
                : Loc.F($"内存 {FormatKb(total)}"));
        }

        return string.Join("    ", parts);
    }

    public static string CpuMetrics(CpuHotspot c)
    {
        var parts = new List<string> { Loc.F($"平均 {c.AverageCpuPercent:F1}%"), Loc.F($"峰值 {c.PeakCpuPercent:F1}%") };
        if (c.UserPercent is { } u && c.KernelPercent is { } k)
        {
            parts.Add(Loc.F($"用户态 {u:F1}% / 内核态 {k:F1}%"));
        }

        if (c.Threads is { } t)
        {
            parts.Add(Loc.F($"线程 {t}"));
        }

        if (!string.IsNullOrEmpty(c.OomGroup))
        {
            parts.Add(c.OomGroup);
        }

        return string.Join(" · ", parts);
    }

    public static string MemoryMetrics(MemoryHotspot m)
    {
        var parts = new List<string> { "PSS " + FormatKb(m.PssKb) };
        if (m.Threads is { } t)
        {
            parts.Add(Loc.F($"线程 {t}"));
        }

        if (!string.IsNullOrEmpty(m.OomGroup))
        {
            parts.Add(m.OomGroup);
        }

        return string.Join(" · ", parts);
    }

    private static string CategoryHint(string category, double share) => category switch
    {
        "Native Heap" => Loc.F($"Native Heap 占 {share:P0}，原生内存偏高（so 库、图片解码、音视频缓冲），若持续增长疑似原生内存泄漏"),
        "Java Heap" => Loc.F($"Java Heap 占 {share:P0}，Java 对象较多，若持续增长疑似 Java 内存泄漏（可抓 hprof 分析）"),
        "Graphics" => Loc.F($"Graphics 占 {share:P0}，纹理、GL 缓冲或图层较多，检查大图与 Bitmap 缓存"),
        "Code" => Loc.F($"Code 占 {share:P0}，加载的 dex / so / 字体映射较大"),
        "Stack" => Loc.F($"Stack 占 {share:P0}，线程过多或递归过深"),
        "Private Other" => Loc.F($"Private Other 占 {share:P0}，ashmem 或其他私有映射较多"),
        _ => Loc.F($"System 占 {share:P0}，主要是系统共享内存与换出部分，应用可优化空间有限"),
    };

    private static bool IsKernelThreadName(string name) =>
        name.StartsWith("kworker", StringComparison.Ordinal) || name.StartsWith("Yworker", StringComparison.Ordinal)
        || name.StartsWith("irq/", StringComparison.Ordinal) || name.StartsWith("rcu", StringComparison.Ordinal)
        || name.StartsWith("ksoftirqd", StringComparison.Ordinal) || name.StartsWith("kswapd", StringComparison.Ordinal)
        || name.StartsWith("migration/", StringComparison.Ordinal);

    private static string KernelThreadHint(string name)
    {
        if (name.StartsWith("kswapd", StringComparison.Ordinal))
            return Loc.T("内存回收线程繁忙，系统内存紧张");
        if (name.StartsWith("irq/", StringComparison.Ordinal) || name.StartsWith("ksoftirqd", StringComparison.Ordinal))
            return Loc.T("中断处理占用，多由外设或网络流量触发");
        if (name.StartsWith("kworker", StringComparison.Ordinal) || name.StartsWith("Yworker", StringComparison.Ordinal))
            return Loc.T("内核工作队列，通常由驱动、IO 或内存回收触发");
        return Loc.T("内核线程，通常由驱动、IO 或调度触发");
    }
}
