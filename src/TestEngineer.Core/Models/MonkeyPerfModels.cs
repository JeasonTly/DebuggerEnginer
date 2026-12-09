namespace TestEngineer.Core.Models;

/// <summary>Monkey 压测期间的性能监控参数。</summary>
/// <param name="Package">限定的包名；null 表示全系统 Monkey，此时不采应用内存与卡顿。</param>
/// <param name="SampleIntervalSeconds">整机指标（CPU、内存、温度、电量、频率）的采样间隔。</param>
/// <param name="AppSampleEvery">每隔多少次整机采样采一次应用内存与 gfxinfo（dumpsys meminfo 较重，不宜太密）。</param>
public sealed record MonkeyMonitorOptions(string? Package, int SampleIntervalSeconds = 5, int AppSampleEvery = 6);

/// <summary>/proc/stat 首行的累计 jiffies：总量与空闲（idle + iowait）。</summary>
public sealed record CpuTimes(long Total, long Idle);

/// <summary>一个 cpufreq policy（一簇核心）的频率，单位 kHz。</summary>
/// <param name="MaxKhz">当前允许的上限（scaling_max_freq），温控限频时会被压低。</param>
/// <param name="HardwareMaxKhz">硬件最高频率（cpuinfo_max_freq）。</param>
public sealed record CpuPolicyFreq(string Policy, long CurKhz, long MaxKhz, long HardwareMaxKhz)
{
    /// <summary>频率上限占硬件最高的比例；1 = 未被压低。</summary>
    public double CapRatio => HardwareMaxKhz > 0 ? Math.Clamp((double)MaxKhz / HardwareMaxKhz, 0, 1) : 1;
}

/// <summary>/proc/pressure 的 some avg10（最近 10 秒内有任务因资源不足而等待的时间占比，%）。</summary>
public sealed record PsiReading(double? Cpu, double? Memory, double? Io);

/// <summary>一次整机采样的原始读数（一条 adb shell 读出）。读不到的项为 null。</summary>
public sealed record DeviceMetricSnapshot(
    long? DeviceEpochSeconds,
    CpuTimes? Cpu,
    long? MemTotalKb,
    long? MemAvailableKb,
    int? BatteryLevel,
    double? BatteryTempC,
    bool? Plugged,
    int? ThermalStatus,
    double? SkinTempC,
    double? CpuTempC,
    double? GpuTempC,
    IReadOnlyList<CpuPolicyFreq> Freqs,
    PsiReading? Psi,
    long? SwapFreeKb = null,
    int? VoltageMv = null,
    int? BatteryCurrentUa = null);

/// <summary>整机采样点：原始读数 + 与上一次采样算出的 CPU 使用率。</summary>
public sealed record DeviceMetricSample(TimeSpan Elapsed, DeviceMetricSnapshot Snapshot, double? CpuPercent);

/// <summary>应用内存采样点（dumpsys meminfo &lt;包名&gt;）。</summary>
public sealed record AppMetricSample(
    TimeSpan Elapsed,
    int? Pid,
    long TotalPssKb,
    long JavaHeapKb,
    long NativeHeapKb,
    long GraphicsKb,
    int? Activities,
    int? Views);

/// <summary>dumpsys gfxinfo 的帧统计。进程重启后计数归零，因此按段累加，百分位从合并后的直方图计算。</summary>
public sealed record GfxStats(
    int? Pid,
    long TotalFrames,
    long JankyFrames,
    IReadOnlyDictionary<int, long> Histogram,
    long MissedVsync,
    long HighInputLatency,
    long SlowUiThread,
    long SlowBitmapUploads,
    long SlowDrawCommands,
    long FrameDeadlineMissed)
{
    public double JankRatio => TotalFrames > 0 ? (double)JankyFrames / TotalFrames : 0;

    /// <summary>从直方图取百分位（毫秒）；没有直方图时为 null。</summary>
    public int? Percentile(double p)
    {
        var total = Histogram.Values.Sum();
        if (total <= 0)
        {
            return null;
        }

        // 与 Android FrameInfo 的算法一致：第一个累计帧数超过 total × p 的桶。
        var target = Math.Floor(total * p);
        long seen = 0;
        foreach (var (ms, count) in Histogram.OrderBy(kv => kv.Key))
        {
            seen += count;
            if (seen > target)
            {
                return ms;
            }
        }

        return Histogram.Keys.Max();
    }

    public static GfxStats Merge(GfxStats a, GfxStats b)
    {
        var histogram = new Dictionary<int, long>(a.Histogram);
        foreach (var (ms, count) in b.Histogram)
        {
            histogram[ms] = histogram.GetValueOrDefault(ms) + count;
        }

        return new GfxStats(
            b.Pid ?? a.Pid,
            a.TotalFrames + b.TotalFrames,
            a.JankyFrames + b.JankyFrames,
            histogram,
            a.MissedVsync + b.MissedVsync,
            a.HighInputLatency + b.HighInputLatency,
            a.SlowUiThread + b.SlowUiThread,
            a.SlowBitmapUploads + b.SlowBitmapUploads,
            a.SlowDrawCommands + b.SlowDrawCommands,
            a.FrameDeadlineMissed + b.FrameDeadlineMissed);
    }
}

/// <summary>dumpsys dropbox 的一条记录。</summary>
/// <param name="Process">从记录正文提取的进程名（Process: / Cmdline: / &gt;&gt;&gt; xxx &lt;&lt;&lt;），未提取时为 null。</param>
public sealed record DropBoxEntry(DateTime Time, string Tag, string? Process = null);

/// <summary>压测前后同名进程的 PSS 变化。</summary>
public sealed record ProcessMemoryGrowth(string Name, long StartKb, long EndKb)
{
    public long DeltaKb => EndKb - StartKb;
}

public enum MonkeyFindingLevel
{
    Ok,
    Notice,
    Problem,
}

/// <summary>一条结论。<see cref="Area"/> 与 <see cref="Text"/> 由 Loc.T / Loc.F 生成，切换语言后用 Loc.Refresh 重新翻译。</summary>
public sealed record MonkeyFinding(MonkeyFindingLevel Level, string Area, string Text);

/// <summary>一次 Monkey 压测的性能与稳定性报告。</summary>
public sealed record MonkeyPerfReport(
    string Serial,
    string? Package,
    DateTimeOffset StartedAt,
    TimeSpan Duration,
    int SampleIntervalSeconds,
    IReadOnlyList<DeviceMetricSample> Device,
    IReadOnlyList<AppMetricSample> App,
    GfxStats? Gfx,
    IReadOnlyList<DropBoxEntry> DropBox,
    IReadOnlyList<ProcessMemoryGrowth> MemoryGrowth,
    int MonkeyCrashes,
    int MonkeyAnrs,
    int AppRestarts,
    bool Cancelled,
    IReadOnlyList<MonkeyFinding> Findings,
    IReadOnlyList<string> Warnings);
