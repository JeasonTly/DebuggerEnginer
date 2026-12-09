namespace TestEngineer.Core.Models;

/// <summary>性能分析参数。</summary>
/// <param name="Samples">CPU 采样次数（每次约 <paramref name="IntervalSeconds"/> 秒）。</param>
/// <param name="IntervalSeconds">每次采样的统计窗口（秒）。</param>
/// <param name="TopCount">CPU / 内存各列出前几名。</param>
public sealed record PerformanceAnalysisOptions(int Samples = 3, int IntervalSeconds = 1, int TopCount = 10);

/// <summary>top 一帧中的一个进程。</summary>
public sealed record TopProcessSample(int Pid, string User, double CpuPercent, long? ResKb, string Name)
{
    /// <summary>内核线程（top 中名字带方括号，如 [kworker/0:1]）。</summary>
    public bool IsKernelThread => Name.StartsWith('[') && Name.EndsWith(']');
}

/// <summary>top 一帧：整机 CPU 概况 + 进程列表。</summary>
public sealed record TopFrame(
    double? TotalCapacityPercent,
    double? UserPercent,
    double? SystemPercent,
    double? IdlePercent,
    IReadOnlyList<TopProcessSample> Processes);

/// <summary>dumpsys cpuinfo 中的一个进程（用户态 / 内核态拆分）。</summary>
public sealed record CpuInfoProcess(int Pid, string Name, double TotalPercent, double UserPercent, double KernelPercent, long MinorFaults, long MajorFaults);

/// <summary>dumpsys cpuinfo 解析结果。</summary>
public sealed record CpuInfoDump(
    string? Load,
    double? TotalPercent,
    double? TotalUserPercent,
    double? TotalKernelPercent,
    double? TotalIoWaitPercent,
    IReadOnlyList<CpuInfoProcess> Processes);

/// <summary>dumpsys meminfo 总览中的一个进程。</summary>
public sealed record MemInfoProcess(int Pid, string Name, long PssKb, bool HasActivities);

/// <summary>dumpsys meminfo 总览。<see cref="OomGroups"/> 为 pid → OOM 分组（Native / Foreground / Cached …）。</summary>
public sealed record MemInfoSummary(
    IReadOnlyList<MemInfoProcess> Processes,
    IReadOnlyDictionary<int, string> OomGroups,
    long? TotalRamKb,
    long? FreeRamKb,
    long? UsedRamKb,
    bool IsRss);

/// <summary>dumpsys meminfo &lt;pid&gt; 的 App Summary 拆分（单位 KB，按 PSS）。</summary>
public sealed record AppMemoryBreakdown(
    int? Pid,
    string? ProcessName,
    long JavaHeapKb,
    long NativeHeapKb,
    long CodeKb,
    long StackKb,
    long GraphicsKb,
    long PrivateOtherKb,
    long SystemKb,
    long TotalPssKb,
    long? TotalSwapPssKb,
    int? Activities,
    int? Views,
    long? BitmapMallocedKb);

/// <summary>/proc/&lt;pid&gt;/status 中的补充信息。</summary>
public sealed record ProcessStatusInfo(int Pid, int? Threads, long? VmSwapKb);

/// <summary>CPU 排行中的一项。</summary>
public sealed record CpuHotspot(
    int Pid,
    string Name,
    string? User,
    double AverageCpuPercent,
    double PeakCpuPercent,
    int SampleHits,
    double? UserPercent,
    double? KernelPercent,
    long? MajorFaults,
    int? Threads,
    string? OomGroup,
    string MainCategory,
    IReadOnlyList<string> Findings)
{
    /// <summary>简短结论（按当前界面语言拼接各条发现）。</summary>
    public string Conclusion => string.Join(Localization.Loc.T("；"), Findings.Select(Localization.Loc.Refresh));
}

/// <summary>内存排行中的一项。</summary>
public sealed record MemoryHotspot(
    int Pid,
    string Name,
    long PssKb,
    AppMemoryBreakdown? Breakdown,
    int? Threads,
    string? OomGroup,
    string MainCategory,
    double MainShare,
    IReadOnlyList<string> Findings)
{
    /// <summary>简短结论（按当前界面语言拼接各条发现）。</summary>
    public string Conclusion => string.Join(Localization.Loc.T("；"), Findings.Select(Localization.Loc.Refresh));
}

/// <summary>一次性能分析的完整结果。</summary>
public sealed record PerformanceReport(
    string Serial,
    DateTimeOffset CapturedAt,
    int Samples,
    int IntervalSeconds,
    double? CpuCapacityPercent,
    double? CpuBusyPercent,
    string? Load,
    long? TotalRamKb,
    long? FreeRamKb,
    IReadOnlyList<CpuHotspot> Cpu,
    IReadOnlyList<MemoryHotspot> Memory,
    IReadOnlyList<string> Warnings);
