using System.Globalization;
using TestEngineer.Adb.Parsing;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb;

/// <summary>
/// 手机性能分析：一次 top 连续采样得到各进程 CPU%，dumpsys cpuinfo 补用户态 / 内核态拆分，
/// dumpsys meminfo 总览排出 PSS 前几名，再逐个 <c>dumpsys meminfo &lt;pid&gt;</c> 拆分类别。
/// 单项命令失败只记一条提示，不影响其余结果。
/// </summary>
public sealed class PerformanceAnalysisService : IPerformanceAnalysisService
{
    private const int TopRows = 40;
    private readonly IAdbProcessRunner _runner;

    public PerformanceAnalysisService(IAdbProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    public async Task<PerformanceReport> AnalyzeAsync(
        string serial,
        PerformanceAnalysisOptions options,
        IProgress<RunningTaskState>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(options);
        var samples = Math.Clamp(options.Samples, 1, 60);
        var interval = Math.Clamp(options.IntervalSeconds, 1, 10);
        var topCount = Math.Clamp(options.TopCount, 1, 50);
        var warnings = new List<string>();
        var state = RunningTaskState.Begin(Loc.T("性能分析"), Loc.T("采样 CPU…"));
        void Report(double fraction, string message)
        {
            state = state.Update(Math.Clamp(fraction, 0, 1), message);
            progress?.Report(state);
        }

        Report(0, Loc.F($"采样 CPU 0/{samples}"));

        // 1) CPU：top 连续 samples+1 帧，第一帧统计窗口不完整，丢弃。
        var frames = await SampleTopAsync(serial, samples, interval, Report, warnings, cancellationToken).ConfigureAwait(false);
        var aggregates = PerformanceAnalyzer.AggregateCpu(frames, topCount);

        Report(0.5, Loc.T("读取 dumpsys cpuinfo…"));
        var cpuinfoText = await ShellAsync(serial, "dumpsys cpuinfo", TimeSpan.FromSeconds(30), warnings, cancellationToken).ConfigureAwait(false);
        var cpuinfo = cpuinfoText is null ? null : CpuInfoDumpParser.Parse(cpuinfoText);
        if (cpuinfo is { Processes.Count: 0 })
        {
            warnings.Add(Loc.T("dumpsys cpuinfo 无进程数据，无法区分用户态 / 内核态"));
        }

        // 2) 内存总览。
        Report(0.55, Loc.T("读取 dumpsys meminfo…"));
        var memText = await ShellAsync(serial, "dumpsys meminfo", TimeSpan.FromSeconds(90), warnings, cancellationToken).ConfigureAwait(false);
        var summary = MemInfoDumpParser.ParseSummary(memText);
        if (memText is not null && summary.Processes.Count == 0)
        {
            warnings.Add(Loc.T("dumpsys meminfo 未解析到进程列表"));
        }
        else if (summary.IsRss)
        {
            warnings.Add(Loc.T("设备只提供 RSS 排名，内存排行按 RSS 排序"));
        }

        var memTop = summary.Processes.OrderByDescending(p => p.PssKb).Take(topCount).ToList();

        // 3) 逐个拆分内存类别。
        var breakdowns = new Dictionary<int, AppMemoryBreakdown?>();
        for (var i = 0; i < memTop.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var p = memTop[i];
            Report(0.6 + 0.35 * i / Math.Max(1, memTop.Count), Loc.F($"拆分内存 {i + 1}/{memTop.Count} · {p.Name}"));
            var text = await ShellAsync(serial, "dumpsys meminfo " + p.Pid.ToString(CultureInfo.InvariantCulture),
                TimeSpan.FromSeconds(30), null, cancellationToken).ConfigureAwait(false);
            breakdowns[p.Pid] = MemInfoDumpParser.ParseApp(text);
        }

        // 4) 线程数 / swap。
        Report(0.96, Loc.T("读取线程数…"));
        var pids = aggregates.Select(a => a.Pid).Concat(memTop.Select(m => m.Pid)).Distinct().ToList();
        IReadOnlyDictionary<int, ProcessStatusInfo> status = new Dictionary<int, ProcessStatusInfo>();
        if (pids.Count > 0)
        {
            var list = string.Join(' ', pids.Select(p => p.ToString(CultureInfo.InvariantCulture)));
            var text = await ShellAsync(serial,
                $"for p in {list}; do echo \"== $p\"; grep -E '^(Threads|VmSwap):' /proc/$p/status 2>/dev/null; done",
                TimeSpan.FromSeconds(20), null, cancellationToken).ConfigureAwait(false);
            status = MemInfoDumpParser.ParseStatusBlocks(text);
        }

        string? Oom(int pid) => summary.OomGroups.TryGetValue(pid, out var g) ? g : null;
        ProcessStatusInfo? Status(int pid) => status.TryGetValue(pid, out var s) ? s : null;

        var cpu = aggregates
            .Select(a => PerformanceAnalyzer.DescribeCpu(a, PerformanceAnalyzer.MatchCpuInfo(cpuinfo, a.Pid, a.Name), Status(a.Pid), Oom(a.Pid), frames.Count))
            .ToList();
        var memory = memTop
            .Select(p => PerformanceAnalyzer.DescribeMemory(p, breakdowns.GetValueOrDefault(p.Pid), Status(p.Pid), Oom(p.Pid)))
            .OrderByDescending(m => m.PssKb)
            .ToList();

        if (cpu.Count == 0 && memory.Count == 0)
        {
            throw new DeviceCommandException(warnings.Count > 0 ? string.Join(Environment.NewLine, warnings) : Loc.T("未取到任何性能数据"));
        }

        var capacity = frames.Select(f => f.TotalCapacityPercent).LastOrDefault(v => v is not null);
        var idle = frames.Where(f => f.IdlePercent is not null).Select(f => f.IdlePercent!.Value).DefaultIfEmpty(double.NaN).Average();
        double? busy = capacity is { } c && !double.IsNaN(idle) ? Math.Max(0, c - idle) : null;

        return new PerformanceReport(
            serial,
            DateTimeOffset.Now,
            frames.Count,
            interval,
            capacity,
            busy,
            cpuinfo?.Load,
            summary.TotalRamKb,
            summary.FreeRamKb,
            cpu,
            memory,
            warnings);
    }

    private async Task<IReadOnlyList<TopFrame>> SampleTopAsync(
        string serial, int samples, int interval, Action<double, string> report, List<string> warnings, CancellationToken cancellationToken)
    {
        var frames = samples + 1;
        var timeout = TimeSpan.FromSeconds(frames * interval + 30);
        var seen = 0;
        void OnLine(string line)
        {
            // 每帧的汇总行（toybox “800%cpu …”，旧版 “User 5%, System 3% …”）标志一帧开始。
            if (line.Contains("%cpu", StringComparison.Ordinal) || line.StartsWith("User ", StringComparison.Ordinal))
            {
                var done = Math.Max(0, Interlocked.Increment(ref seen) - 1);
                report(0.5 * done / samples, Loc.F($"采样 CPU {Math.Min(done, samples)}/{samples}"));
            }
        }

        var toybox = $"top -b -n {frames} -d {interval} -s 3 -m {TopRows} -o PID,USER,%CPU,RES,NAME";
        var parsed = await RunTopAsync(serial, toybox, timeout, OnLine, cancellationToken).ConfigureAwait(false);
        if (parsed.Count == 0)
        {
            // 旧版 Android（toolbox top）不支持 -b / -o。
            seen = 0;
            parsed = await RunTopAsync(serial, $"top -n {frames} -d {interval} -m {TopRows} -s cpu", timeout, OnLine, cancellationToken).ConfigureAwait(false);
        }

        if (parsed.Count == 0)
        {
            warnings.Add(Loc.T("top 输出无法解析，CPU 排行为空"));
            return [];
        }

        return parsed.Count > 1 ? parsed.Skip(1).ToList() : parsed;
    }

    private async Task<IReadOnlyList<TopFrame>> RunTopAsync(
        string serial, string command, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken)
    {
        var result = await _runner.RunAsync(["shell", command], serial, timeout, onLine, cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return TopOutputParser.ParseFrames(result.StandardOutput);
    }

    private async Task<string?> ShellAsync(string serial, string command, TimeSpan timeout, List<string>? warnings, CancellationToken cancellationToken)
    {
        var result = await _runner.ShellAsync(serial, command, timeout, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return result.StandardOutput;
        }

        warnings?.Add(Loc.F($"{command} 失败：{FirstLine(result)}"));
        return string.IsNullOrWhiteSpace(result.StandardOutput) ? null : result.StandardOutput;
    }

    private static string FirstLine(AdbCommandResult result)
    {
        if (result.TimedOut) return Loc.T("超时");
        var text = (string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError).Trim();
        var line = text.Split('\n').FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(line) ? Loc.F($"退出码 {result.ExitCode}") : line;
    }
}
