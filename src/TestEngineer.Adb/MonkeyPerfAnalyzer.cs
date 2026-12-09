using System.Globalization;
using System.Text;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb;

/// <summary>Monkey 压测性能数据的汇总与结论：内存趋势、卡顿、温度与限频、电量、系统内存、稳定性。</summary>
public static class MonkeyPerfAnalyzer
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>两次 /proc/stat 之间的整机 CPU 使用率（%）。</summary>
    public static double? CpuPercent(CpuTimes? previous, CpuTimes? current)
    {
        if (previous is null || current is null)
        {
            return null;
        }

        var total = current.Total - previous.Total;
        var idle = current.Idle - previous.Idle;
        return total <= 0 ? null : Math.Clamp((total - idle) * 100.0 / total, 0, 100);
    }

    /// <summary>最小二乘线性拟合：斜率（y 单位 / x 单位）与决定系数 R²。</summary>
    public static (double Slope, double R2) Trend(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 2)
        {
            return (0, 0);
        }

        var mx = points.Average(p => p.X);
        var my = points.Average(p => p.Y);
        double sxy = 0, sxx = 0, syy = 0;
        foreach (var (x, y) in points)
        {
            sxy += (x - mx) * (y - my);
            sxx += (x - mx) * (x - mx);
            syy += (y - my) * (y - my);
        }

        if (sxx <= 0)
        {
            return (0, 0);
        }

        var slope = sxy / sxx;
        var r2 = syy <= 0 ? 0 : sxy * sxy / (sxx * syy);
        return (slope, r2);
    }

    /// <summary>进程 pid 变化次数（只统计在运行的采样点）。</summary>
    public static int CountRestarts(IReadOnlyList<AppMetricSample> samples)
    {
        var restarts = 0;
        int? last = null;
        foreach (var s in samples)
        {
            if (s.Pid is not { } pid)
            {
                continue;
            }

            if (last is { } l && l != pid)
            {
                restarts++;
            }

            last = pid;
        }

        return restarts;
    }

    /// <summary>pid 不变的最长一段运行中采样；内存趋势只在这一段里算，避免重启造成的断崖。</summary>
    public static IReadOnlyList<AppMetricSample> LongestSegment(IReadOnlyList<AppMetricSample> samples)
    {
        var best = new List<AppMetricSample>();
        var current = new List<AppMetricSample>();
        foreach (var s in samples.Where(s => s.Pid is not null && s.TotalPssKb > 0))
        {
            if (current.Count > 0 && current[^1].Pid != s.Pid)
            {
                if (current.Count > best.Count) best = current;
                current = [];
            }

            current.Add(s);
        }

        return current.Count > best.Count ? current : best;
    }

    /// <summary>压测前后同名进程 PSS 增长最多的几个（增长为正才列出）。</summary>
    public static IReadOnlyList<ProcessMemoryGrowth> MemoryGrowth(MemInfoSummary? start, MemInfoSummary? end, int top = 5)
    {
        if (start is null || end is null || start.IsRss != end.IsRss)
        {
            return [];
        }

        var before = start.Processes.GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.Sum(p => p.PssKb), StringComparer.Ordinal);
        return end.Processes
            .GroupBy(p => p.Name)
            .Select(g => new ProcessMemoryGrowth(g.Key, before.GetValueOrDefault(g.Key), g.Sum(p => p.PssKb)))
            .Where(g => g.StartKb > 0 && g.DeltaKb > 0)
            .OrderByDescending(g => g.DeltaKb)
            .Take(top)
            .ToList();
    }

    public static IReadOnlyList<MonkeyFinding> Analyze(
        string? package,
        TimeSpan duration,
        IReadOnlyList<DeviceMetricSample> device,
        IReadOnlyList<AppMetricSample> app,
        GfxStats? gfx,
        IReadOnlyList<DropBoxEntry> dropBox,
        IReadOnlyList<ProcessMemoryGrowth> growth,
        int monkeyCrashes,
        int monkeyAnrs)
    {
        var findings = new List<MonkeyFinding>();
        findings.Add(Stability(package, app, dropBox, monkeyCrashes, monkeyAnrs));
        if (package is not null)
        {
            findings.AddRange(AppMemory(app));
            findings.Add(Jank(gfx));
        }

        findings.AddRange(Thermal(device));
        if (Cpu(device) is { } cpu) findings.Add(cpu);
        findings.AddRange(SystemMemory(device, growth));
        if (Battery(device, duration) is { } battery) findings.Add(battery);
        return findings;
    }

    private static MonkeyFinding Stability(string? package, IReadOnlyList<AppMetricSample> app, IReadOnlyList<DropBoxEntry> dropBox, int crashes, int anrs)
    {
        var area = Loc.T("稳定性");
        var parts = new List<string>();
        if (crashes > 0 || anrs > 0)
        {
            parts.Add(Loc.F($"Monkey 记录崩溃 {crashes} 次、ANR {anrs} 次"));
        }

        foreach (var group in dropBox.GroupBy(e => e.Tag).OrderByDescending(g => g.Count()))
        {
            var processes = group.Select(e => e.Process).Where(p => !string.IsNullOrEmpty(p)).Distinct().Take(3).ToList();
            var label = TagLabel(group.Key);
            var count = group.Count();
            var names = string.Join("、", processes);
            parts.Add(processes.Count == 0 ? Loc.F($"{label} ×{count}") : Loc.F($"{label} ×{count}（{names}）"));
        }

        var restarts = package is null ? 0 : CountRestarts(app);
        if (restarts > 0)
        {
            parts.Add(Loc.F($"应用进程重启 {restarts} 次（pid 变化，可能崩溃或被系统杀掉）"));
        }

        return parts.Count == 0
            ? new MonkeyFinding(MonkeyFindingLevel.Ok, area, Loc.T("未发现崩溃、ANR、Native 崩溃或系统重启"))
            : new MonkeyFinding(MonkeyFindingLevel.Problem, area, Join("；", parts));
    }

    /// <summary>dropbox 标签的中文说明。</summary>
    public static string TagLabel(string tag) => tag switch
    {
        "data_app_crash" => Loc.T("应用崩溃"),
        "system_app_crash" => Loc.T("系统应用崩溃"),
        "system_server_crash" => Loc.T("system_server 崩溃"),
        "data_app_anr" => Loc.T("应用 ANR"),
        "system_app_anr" => Loc.T("系统应用 ANR"),
        "system_server_anr" => Loc.T("system_server ANR"),
        "data_app_native_crash" or "system_app_native_crash" or "system_server_native_crash" => Loc.T("Native 崩溃"),
        "SYSTEM_TOMBSTONE" => Loc.T("Native 崩溃（tombstone）"),
        "system_server_watchdog" => Loc.T("系统看门狗"),
        "SYSTEM_RESTART" => Loc.T("系统重启"),
        "system_server_lowmem" => Loc.T("系统低内存"),
        _ => tag,
    };

    private static IEnumerable<MonkeyFinding> AppMemory(IReadOnlyList<AppMetricSample> samples)
    {
        var area = Loc.T("应用内存");
        var segment = LongestSegment(samples);
        if (segment.Count < 3 || segment[^1].Elapsed - segment[0].Elapsed < TimeSpan.FromSeconds(60))
        {
            yield return new MonkeyFinding(MonkeyFindingLevel.Notice, area, segment.Count == 0
                ? Loc.T("没有采到应用内存（应用未运行或 dumpsys meminfo 不可用）")
                : Loc.T("采样时间太短，无法判断内存趋势（至少需要 1 分钟、3 个点）"));
            yield break;
        }

        var edge = Math.Max(1, segment.Count / 5);
        double Avg(IEnumerable<AppMetricSample> s, Func<AppMetricSample, long> f) => s.Average(x => (double)f(x));
        var head = segment.Take(edge).ToList();
        var tail = segment.Skip(segment.Count - edge).ToList();
        var first = Avg(head, s => s.TotalPssKb);
        var last = Avg(tail, s => s.TotalPssKb);
        var peak = segment.Max(s => s.TotalPssKb);
        var growth = last - first;
        var (slope, r2) = Trend(segment.Select(s => (s.Elapsed.TotalMinutes, s.TotalPssKb / 1024.0)).ToList());
        var range = Loc.F($"PSS {FormatKb((long)first)} → {FormatKb((long)last)}（峰值 {FormatKb(peak)}）");
        if (growth >= 50 * 1024 && growth >= first * 0.2 && r2 >= 0.5)
        {
            var source = GrowthSource(head, tail);
            yield return new MonkeyFinding(MonkeyFindingLevel.Problem, area,
                Loc.F($"{range}，持续上涨约 {slope:F1} MB/分钟，疑似内存泄漏；增长主要来自 {source}"));
        }
        else if (growth >= 30 * 1024 && r2 >= 0.3)
        {
            yield return new MonkeyFinding(MonkeyFindingLevel.Notice, area,
                Loc.F($"{range}，有上涨趋势（约 {slope:F1} MB/分钟），建议延长压测确认是否泄漏"));
        }
        else
        {
            yield return new MonkeyFinding(MonkeyFindingLevel.Ok, area, Loc.F($"{range}，未见持续增长"));
        }

        var activities = segment.Where(s => s.Activities is not null).ToList();
        if (activities.Count >= 2)
        {
            var a0 = activities.Take(edge).Min(s => s.Activities!.Value);
            var a1 = activities.Skip(activities.Count - edge).Min(s => s.Activities!.Value);
            if (a1 >= 5 && a1 >= a0 + 3)
            {
                yield return new MonkeyFinding(MonkeyFindingLevel.Problem, area,
                    Loc.F($"Activity 数从 {a0} 增长到 {a1} 且不回落，退出的页面可能没有释放（疑似 Activity 泄漏）"));
            }
        }

        var views = segment.Where(s => s.Views is not null).ToList();
        if (views.Count >= 2)
        {
            var v0 = views.Take(edge).Min(s => s.Views!.Value);
            var v1 = views.Skip(views.Count - edge).Min(s => s.Views!.Value);
            if (v1 >= 10000 && v1 >= v0 * 2)
            {
                yield return new MonkeyFinding(MonkeyFindingLevel.Notice, area,
                    Loc.F($"View 数从 {v0} 增长到 {v1}，界面对象堆积"));
            }
        }
    }

    private static string GrowthSource(IReadOnlyList<AppMetricSample> head, IReadOnlyList<AppMetricSample> tail)
    {
        double D(Func<AppMetricSample, long> f) => tail.Average(x => (double)f(x)) - head.Average(x => (double)f(x));
        var parts = new (string Name, double Delta)[]
        {
            ("Java Heap", D(s => s.JavaHeapKb)),
            ("Native Heap", D(s => s.NativeHeapKb)),
            ("Graphics", D(s => s.GraphicsKb)),
        };
        var top = parts.OrderByDescending(p => p.Delta).First();
        return top.Delta > 0
            ? Loc.F($"{top.Name}（+{FormatKb((long)top.Delta)}）")
            : Loc.T("其它类别（Code / Private Other 等）");
    }

    private static MonkeyFinding Jank(GfxStats? gfx)
    {
        var area = Loc.T("流畅度");
        if (gfx is null || gfx.TotalFrames == 0)
        {
            return new MonkeyFinding(MonkeyFindingLevel.Notice, area, Loc.T("没有读到渲染帧统计（应用未运行或未渲染）"));
        }

        var p90 = gfx.Percentile(0.90);
        var p95 = gfx.Percentile(0.95);
        var p99 = gfx.Percentile(0.99);
        var text = Loc.F($"卡顿帧 {gfx.JankRatio * 100:F1}%（{gfx.JankyFrames}/{gfx.TotalFrames} 帧），P90 {p90} ms，P95 {p95} ms，P99 {p99} ms");
        // Monkey 注入事件很密，“输入延迟高”的计数会远超帧数，只在没有其它原因时才列出。
        var causes = new (string Name, long Count)[]
        {
            (Loc.T("UI 线程慢"), gfx.SlowUiThread),
            (Loc.T("绘制命令慢"), gfx.SlowDrawCommands),
            (Loc.T("位图上传慢"), gfx.SlowBitmapUploads),
        }.Where(c => c.Count > 0).OrderByDescending(c => c.Count).Take(2).ToList();
        if (causes.Count == 0 && gfx.HighInputLatency > 0)
        {
            causes.Add((Loc.T("输入延迟高"), gfx.HighInputLatency));
        }
        if (causes.Count > 0 && gfx.JankRatio >= 0.05)
        {
            var list = Join("、", causes.Select(c => Loc.F($"{c.Name} {c.Count}")));
            text = Loc.F($"{text}；主要原因：{list}");
        }

        if (gfx.TotalFrames < 100)
        {
            return new MonkeyFinding(MonkeyFindingLevel.Notice, area, Loc.F($"{text}；帧数太少，结果仅供参考"));
        }

        var level = gfx.JankRatio >= 0.10 ? MonkeyFindingLevel.Problem
            : gfx.JankRatio >= 0.05 ? MonkeyFindingLevel.Notice
            : MonkeyFindingLevel.Ok;
        return new MonkeyFinding(level, area, text);
    }

    /// <summary>Android 热状态等级的说明（PowerManager.THERMAL_STATUS_*）。</summary>
    public static string ThermalStatusLabel(int status) => status switch
    {
        0 => Loc.T("正常"),
        1 => Loc.T("轻微"),
        2 => Loc.T("中等"),
        3 => Loc.T("严重"),
        4 => Loc.T("危急"),
        5 => Loc.T("紧急"),
        6 => Loc.T("关机"),
        _ => status.ToString(Inv),
    };

    private static IEnumerable<MonkeyFinding> Thermal(IReadOnlyList<DeviceMetricSample> device)
    {
        var area = Loc.T("温度");
        var battery = device.Where(s => s.Snapshot.BatteryTempC is not null).Select(s => s.Snapshot.BatteryTempC!.Value).ToList();
        if (battery.Count > 0)
        {
            var parts = new List<string> { Loc.F($"电池 {battery[0]:F1} → {battery[^1]:F1} °C（最高 {battery.Max():F1}）") };
            var skin = device.Select(s => s.Snapshot.SkinTempC).Where(v => v is not null).Max();
            if (skin is { } sk) parts.Add(Loc.F($"机身最高 {sk:F1} °C"));
            var cpu = device.Select(s => s.Snapshot.CpuTempC).Where(v => v is not null).Max();
            if (cpu is { } c) parts.Add(Loc.F($"CPU 最高 {c:F1} °C"));
            var status = device.Select(s => s.Snapshot.ThermalStatus).Where(v => v is not null).Max();
            if (status is { } st) parts.Add(Loc.F($"热状态最高 {st} 级（{ThermalStatusLabel(st)}）"));
            var rise = battery[^1] - battery[0];
            var hottest = Math.Max(battery.Max(), skin ?? 0);
            var level = status >= 3 || hottest >= 45 ? MonkeyFindingLevel.Problem
                : status >= 1 || hottest >= 40 || rise >= 8 ? MonkeyFindingLevel.Notice
                : MonkeyFindingLevel.Ok;
            yield return new MonkeyFinding(level, area, Join("，", parts));
        }

        // 频率上限被压低：每个 policy 取最低的上限比例。
        var caps = device.SelectMany(s => s.Snapshot.Freqs)
            .GroupBy(f => f.Policy)
            .Select(g => g.MinBy(f => f.CapRatio)!)
            .Where(f => f.CapRatio < 0.95)
            .OrderBy(f => f.CapRatio)
            .ToList();
        if (caps.Count > 0)
        {
            var text = Join("；", caps.Select(f =>
                Loc.F($"{f.Policy} 频率上限最低 {FormatGhz(f.MaxKhz)}（硬件最高 {FormatGhz(f.HardwareMaxKhz)} 的 {f.CapRatio * 100:F0}%）")));
            yield return new MonkeyFinding(caps[0].CapRatio < 0.7 ? MonkeyFindingLevel.Problem : MonkeyFindingLevel.Notice,
                Loc.T("CPU 限频"), Loc.F($"{text}，CPU 被限频（多为温控）"));
        }
        else if (device.Any(s => s.Snapshot.Freqs.Count > 0))
        {
            yield return new MonkeyFinding(MonkeyFindingLevel.Ok, Loc.T("CPU 限频"), Loc.T("各簇 CPU 频率上限未被压低"));
        }
    }

    private static MonkeyFinding? Cpu(IReadOnlyList<DeviceMetricSample> device)
    {
        var values = device.Where(s => s.CpuPercent is not null).Select(s => s.CpuPercent!.Value).ToList();
        if (values.Count == 0)
        {
            return null;
        }

        var avg = values.Average();
        var peak = values.Max();
        return new MonkeyFinding(avg >= 80 ? MonkeyFindingLevel.Notice : MonkeyFindingLevel.Ok, Loc.T("CPU"),
            Loc.F($"整机 CPU 平均 {avg:F0}%，峰值 {peak:F0}%"));
    }

    private static IEnumerable<MonkeyFinding> SystemMemory(IReadOnlyList<DeviceMetricSample> device, IReadOnlyList<ProcessMemoryGrowth> growth)
    {
        var area = Loc.T("系统内存");
        var samples = device.Where(s => s.Snapshot.MemAvailableKb is not null).ToList();
        if (samples.Count > 0)
        {
            var total = samples[^1].Snapshot.MemTotalKb ?? 0;
            var min = samples.Min(s => s.Snapshot.MemAvailableKb!.Value);
            var ratio = total > 0 ? (double)min / total : 1;
            var text = Loc.F($"可用内存 {FormatKb(samples[0].Snapshot.MemAvailableKb!.Value)} → {FormatKb(samples[^1].Snapshot.MemAvailableKb!.Value)}（最低 {FormatKb(min)}，占总内存 {ratio * 100:F0}%）");
            var level = ratio < 0.05 ? MonkeyFindingLevel.Problem : ratio < 0.10 ? MonkeyFindingLevel.Notice : MonkeyFindingLevel.Ok;
            var psi = device.Select(s => s.Snapshot.Psi?.Memory).Where(v => v is not null).Max();
            if (psi is { } p)
            {
                text = Loc.F($"{text}；内存压力（PSI some avg10）最高 {p:F1}%");
                if (p >= 30) level = MonkeyFindingLevel.Problem;
                else if (p >= 10 && level == MonkeyFindingLevel.Ok) level = MonkeyFindingLevel.Notice;
            }

            yield return new MonkeyFinding(level, area, text);
        }

        if (growth.Count > 0)
        {
            var list = string.Join("、", growth.Take(3).Select(g => $"{g.Name} +{FormatKb(g.DeltaKb)}"));
            var text = Loc.F($"压测前后内存增长最多的进程：{list}");
            yield return new MonkeyFinding(growth[0].DeltaKb >= 100 * 1024 ? MonkeyFindingLevel.Notice : MonkeyFindingLevel.Ok, area, text);
        }
    }

    private static MonkeyFinding? Battery(IReadOnlyList<DeviceMetricSample> device, TimeSpan duration)
    {
        var samples = device.Where(s => s.Snapshot.BatteryLevel is not null).ToList();
        if (samples.Count == 0)
        {
            return null;
        }

        var area = Loc.T("电量");
        var first = samples[0].Snapshot.BatteryLevel!.Value;
        var last = samples[^1].Snapshot.BatteryLevel!.Value;
        var text = Loc.F($"电量 {first}% → {last}%");
        if (device.Any(s => s.Snapshot.Plugged == true))
        {
            return new MonkeyFinding(MonkeyFindingLevel.Notice, area,
                Loc.F($"{text}；设备接着电源（USB 供电或充电），掉电速度和温度结论仅供参考，建议用无线 adb 测功耗"));
        }

        var span = samples[^1].Elapsed - samples[0].Elapsed;
        if (span < TimeSpan.FromMinutes(10))
        {
            return new MonkeyFinding(MonkeyFindingLevel.Ok, area, Loc.F($"{text}；时长不足 10 分钟，不计算掉电速度"));
        }

        var rate = (first - last) / span.TotalHours;
        return new MonkeyFinding(rate >= 20 ? MonkeyFindingLevel.Notice : MonkeyFindingLevel.Ok, area,
            Loc.F($"{text}，约 {rate:F1}%/小时"));
    }

    /// <summary>逐段拼接成可随语言切换刷新的文本（每次拼接都经 Loc.F 记录来源）。</summary>
    private static string Join(string separator, IEnumerable<string> parts) =>
        parts.Aggregate((a, b) => separator switch
        {
            "；" => Loc.F($"{a}；{b}"),
            "，" => Loc.F($"{a}，{b}"),
            _ => Loc.F($"{a}、{b}"),
        });

    public static string FormatKb(long kb) => PerformanceAnalyzer.FormatKb(kb);

    public static string FormatGhz(long khz) => (khz / 1_000_000d).ToString("F2", Inv) + " GHz";

    public static string FormatElapsed(TimeSpan t) => t.TotalHours >= 1
        ? ((int)t.TotalHours).ToString(Inv) + t.ToString(@"\:mm\:ss", Inv)
        : t.ToString(@"mm\:ss", Inv);

    public static string LevelLabel(MonkeyFindingLevel level) => level switch
    {
        MonkeyFindingLevel.Problem => Loc.T("异常"),
        MonkeyFindingLevel.Notice => Loc.T("注意"),
        _ => Loc.T("正常"),
    };

    /// <summary>一行摘要：设备、目标、时长、采样数。</summary>
    public static string SummaryLine(MonkeyPerfReport r)
    {
        var target = r.Package ?? Loc.T("全系统");
        var line = Loc.F($"{r.Serial} · {target} · {r.StartedAt:MM-dd HH:mm} 开始 · 时长 {FormatElapsed(r.Duration)} · 整机采样 {r.Device.Count} 次（每 {r.SampleIntervalSeconds} 秒）");
        if (r.Package is not null)
        {
            var appSamples = r.App.Count(a => a.Pid is not null);
            line = Loc.F($"{line} · 应用采样 {appSamples} 次");
        }

        return r.Cancelled ? Loc.F($"{line} · 已取消（数据不完整）") : line;
    }

    /// <summary>复制 / 导出用的纯文本报告。</summary>
    public static string FormatReport(MonkeyPerfReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Loc.T("Monkey 性能与稳定性报告"));
        sb.AppendLine(SummaryLine(r));
        sb.AppendLine();
        sb.AppendLine(Loc.T("【结论】"));
        foreach (var f in r.Findings)
        {
            sb.AppendLine($"[{LevelLabel(f.Level)}] {Loc.Refresh(f.Area)}：{Loc.Refresh(f.Text)}");
        }

        if (r.Gfx is { } g)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("【帧统计】"));
            sb.AppendLine(Loc.F($"总帧数 {g.TotalFrames} · 卡顿帧 {g.JankyFrames} · Missed Vsync {g.MissedVsync} · 输入延迟高 {g.HighInputLatency} · UI 线程慢 {g.SlowUiThread} · 绘制命令慢 {g.SlowDrawCommands} · 位图上传慢 {g.SlowBitmapUploads} · Frame deadline missed {g.FrameDeadlineMissed}"));
        }

        if (r.DropBox.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("【dropbox 新增记录】"));
            foreach (var e in r.DropBox)
            {
                sb.AppendLine(string.IsNullOrEmpty(e.Process)
                    ? $"{e.Time:yyyy-MM-dd HH:mm:ss}  {e.Tag}"
                    : $"{e.Time:yyyy-MM-dd HH:mm:ss}  {e.Tag}  {e.Process}");
            }
        }

        if (r.MemoryGrowth.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("【压测前后内存增长最多的进程】"));
            foreach (var m in r.MemoryGrowth)
            {
                sb.AppendLine($"{m.Name}  {FormatKb(m.StartKb)} → {FormatKb(m.EndKb)}  (+{FormatKb(m.DeltaKb)})");
            }
        }

        if (r.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("【说明】"));
            foreach (var w in r.Warnings)
            {
                sb.AppendLine("- " + Loc.Refresh(w));
            }
        }

        sb.AppendLine();
        sb.AppendLine(Loc.T("【采样数据】"));
        sb.Append(FormatCsv(r));
        return sb.ToString();
    }

    /// <summary>采样明细 CSV：整机采样一行一条，应用内存按时间对齐到最近的整机采样行。</summary>
    public static string FormatCsv(MonkeyPerfReport r)
    {
        var policies = r.Device.SelectMany(s => s.Snapshot.Freqs.Select(f => f.Policy)).Distinct().Order(StringComparer.Ordinal).ToList();
        var sb = new StringBuilder();
        var header = new List<string>
        {
            "elapsed_s", "cpu_pct", "mem_available_mb", "battery_pct", "battery_c", "skin_c", "cpu_c", "gpu_c", "thermal_status", "plugged",
        };
        header.AddRange(policies.Select(p => p + "_cap_pct"));
        header.AddRange(policies.Select(p => p + "_cur_mhz"));
        header.AddRange(["psi_cpu", "psi_mem", "psi_io"]);
        if (r.Package is not null)
        {
            header.AddRange(["app_pid", "app_pss_mb", "java_heap_mb", "native_heap_mb", "graphics_mb", "activities", "views"]);
        }

        sb.AppendLine(string.Join(",", header));
        var appIndex = 0;
        foreach (var s in r.Device)
        {
            var d = s.Snapshot;
            var row = new List<string>
            {
                s.Elapsed.TotalSeconds.ToString("F0", Inv),
                N(s.CpuPercent, "F1"),
                N(d.MemAvailableKb / 1024.0, "F0"),
                d.BatteryLevel?.ToString(Inv) ?? "",
                N(d.BatteryTempC, "F1"),
                N(d.SkinTempC, "F1"),
                N(d.CpuTempC, "F1"),
                N(d.GpuTempC, "F1"),
                d.ThermalStatus?.ToString(Inv) ?? "",
                d.Plugged is null ? "" : d.Plugged.Value ? "1" : "0",
            };
            row.AddRange(policies.Select(p => N(d.Freqs.FirstOrDefault(f => f.Policy == p)?.CapRatio * 100, "F0")));
            row.AddRange(policies.Select(p => N(d.Freqs.FirstOrDefault(f => f.Policy == p)?.CurKhz / 1000.0, "F0")));
            row.AddRange([N(d.Psi?.Cpu, "F2"), N(d.Psi?.Memory, "F2"), N(d.Psi?.Io, "F2")]);
            if (r.Package is not null)
            {
                // 应用采样与整机采样同一轮触发，取不晚于本行时间的最近一条。
                AppMetricSample? a = null;
                while (appIndex < r.App.Count && r.App[appIndex].Elapsed <= s.Elapsed + TimeSpan.FromSeconds(r.SampleIntervalSeconds / 2.0))
                {
                    a = r.App[appIndex++];
                }

                row.AddRange(a is null
                    ? ["", "", "", "", "", "", ""]
                    :
                    [
                        a.Pid?.ToString(Inv) ?? "",
                        N(a.TotalPssKb / 1024.0, "F1"),
                        N(a.JavaHeapKb / 1024.0, "F1"),
                        N(a.NativeHeapKb / 1024.0, "F1"),
                        N(a.GraphicsKb / 1024.0, "F1"),
                        a.Activities?.ToString(Inv) ?? "",
                        a.Views?.ToString(Inv) ?? "",
                    ]);
            }

            sb.AppendLine(string.Join(",", row));
        }

        return sb.ToString();
    }

    private static string N(double? value, string format) => value is { } v && !double.IsNaN(v) ? v.ToString(format, Inv) : "";
}
