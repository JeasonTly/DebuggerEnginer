namespace TestEngineer.Core.Models;

/// <summary>整机测试类型。阶段 1 只有仅采样，其它类型后续再加。</summary>
public enum DeviceTestType
{
    SampleOnly = 0,
}

public enum DeviceTestStatus
{
    Unknown = 0,
    Starting,
    Running,
    Finishing,
    Completed,
    Stopped,
    GuardStopped,
    Failed,
}

/// <summary>重连后对一次测试的判断。展示文案由 <see cref="DeviceTestInference"/> 生成。</summary>
public enum DeviceTestInferenceKind
{
    Unknown = 0,
    Starting,
    RunningConnected,
    RunningDisconnected,
    Finishing,
    SuspectedStuck,
    WatchdogFailed,
    RunnerDead,
    Rebooted,
    Completed,
    Stopped,
    GuardStopped,
}

/// <summary>仅采样时勾选的项目。没勾选的不采集、不进图表。</summary>
public sealed record SampleMetrics(bool Cpu = true, bool Memory = true, bool Temperature = true)
{
    public bool Any => Cpu || Memory || Temperature;
}

/// <summary>内存压力。占用当前可用内存的一定比例，并且不低于 <see cref="FloorMb"/>。</summary>
public sealed record MemoryStress(bool Enabled = false, int TargetPercent = 50)
{
    public const int FloorMb = 768;
    public const int OomScoreAdj = 850;
    public const int MinPercent = 10;
    public const int MaxPercent = 95;
}

/// <summary>CPU 压力。线程数 0 表示按手机核数。负载比例是每 100 毫秒里运算所占的时间。</summary>
public sealed record CpuStress(bool Enabled = false, int DutyPercent = 100)
{
    public const int MinDuty = 10;
    public const int MaxDuty = 100;
}

/// <summary>整机测试附带的手机端模块。PlanJson 是该模块自己的参数。</summary>
public sealed record AgentWorkload(string Module, string PlanJson)
{
    public const int ProtocolVersion = 1;

    public const int ExpectedVersionCode = 3;

    public static readonly string[] KnownModules =
    [
        "idle", "gpu", "video", "audio", "record", "camcorder",
        "memory", "sensor", "gnss", "wifi", "bt", "camera",
    ];

    public static bool IsKnown(string? module) =>
        !string.IsNullOrWhiteSpace(module)
        && KnownModules.Contains(module, StringComparer.Ordinal);

    /// <summary>会占用相机、麦克风或大量内存的模块，开始前要确认。</summary>
    public static bool NeedsConfirm(string module) =>
        module is "gpu" or "record" or "camcorder" or "memory" or "camera";

    /// <summary>会独占手机前台页面的模块。同一轮只能有一个。</summary>
    public static bool NeedsScreen(string module, string? planJson)
    {
        var json = planJson ?? string.Empty;
        return module switch
        {
            "video" => true,
            "gpu" => !json.Contains("\"offscreen\":true", StringComparison.Ordinal),
            "record" => json.Contains("loopback", StringComparison.Ordinal),
            "sensor" => json.Contains("\"mode\":\"guided\"", StringComparison.Ordinal)
                || !json.Contains("\"mode\"", StringComparison.Ordinal),
            "gnss" => json.Contains("prepare", StringComparison.Ordinal),
            "camera" => json.Contains("place", StringComparison.Ordinal),
            _ => false,
        };
    }

    public string NormalizedJson => string.IsNullOrWhiteSpace(PlanJson) ? "{}" : PlanJson.Trim();
}

/// <summary>安全保护。温度和电量在运行器里检查；存储下限只留给存储类测试。</summary>
public sealed record GuardOptions(
    bool Enabled = true,
    double MaxBatteryTempC = 50,
    int MaxThermalStatus = 4,
    int MinBatteryPercent = 5);

/// <summary>部署前从手机读回的原设置。值为 <c>null</c> 表示原来没有这项。</summary>
public sealed record DeviceTestRestoreSettings(
    string? ScreenOffTimeout,
    string? BrightnessMode,
    string? Brightness,
    string? StayOnWhilePluggedIn,
    string? MediaVolume,
    bool TouchVolume);

public sealed record DeviceTestDeviceInfo(
    string Serial,
    string? Model,
    string? AndroidVersion,
    string? Fingerprint);

/// <summary>
/// 一次整机测试的参数。阶段 1 的 <see cref="MediaPath"/> 只用于 plan.env 转义，运行器不拿它播放。
/// </summary>
public sealed record DeviceTestPlan(
    string RunId,
    DeviceTestType Type,
    long DurationMs,
    int IntervalSeconds,
    GuardOptions Guard,
    bool FixBrightness,
    int? Brightness,
    int? EndBatteryPercent,
    string? MediaPath,
    string? BootId,
    string? StartedLocal,
    DeviceTestDeviceInfo? Device,
    DeviceTestRestoreSettings? Restore,
    SampleMetrics? Metrics = null,
    MemoryStress? Stress = null,
    CpuStress? Cpu = null,
    AgentWorkload? Agent = null,
    IReadOnlyList<AgentWorkload>? Agents = null)
{
    /// <summary>这一轮要同时跑的手机端模块。有列表时以列表为准。</summary>
    public IReadOnlyList<AgentWorkload> PhoneModules =>
        Agents is { Count: > 0 } list ? list : Agent is null ? [] : [Agent];

    public bool SamplesCpu => Metrics?.Cpu ?? true;

    public bool SamplesMemory => Metrics?.Memory ?? true;

    public bool SamplesTemperature => Metrics?.Temperature ?? true;

    public bool StressesMemory => Stress?.Enabled == true;

    public int StressMemoryPercent => Math.Clamp(Stress?.TargetPercent ?? 50, MemoryStress.MinPercent, MemoryStress.MaxPercent);

    public bool StressesCpu => Cpu?.Enabled == true;

    public int StressCpuDuty => Math.Clamp(Cpu?.DutyPercent ?? 100, CpuStress.MinDuty, CpuStress.MaxDuty);

    public const long MinDurationMs = 60_000;
    public const long MaxDurationMs = 72L * 60 * 60 * 1000;
    public const int DefaultIntervalSeconds = 5;

    public static DeviceTestPlan SampleOnly(
        long durationMs,
        int intervalSeconds = DefaultIntervalSeconds,
        GuardOptions? guard = null,
        bool fixBrightness = false,
        int? brightness = null,
        int? endBatteryPercent = null,
        string? mediaPath = null,
        SampleMetrics? metrics = null,
        MemoryStress? stress = null,
        CpuStress? cpu = null,
        AgentWorkload? agent = null,
        IReadOnlyList<AgentWorkload>? agents = null) => new(
        string.Empty,
        DeviceTestType.SampleOnly,
        durationMs,
        intervalSeconds,
        guard ?? new GuardOptions(),
        fixBrightness,
        brightness,
        endBatteryPercent,
        mediaPath,
        null,
        null,
        null,
        null,
        metrics,
            stress,
            cpu,
            agent,
            agents);
}

/// <summary>手机 <c>state.json</c>。</summary>
public sealed record DeviceTestState(
    string RunId,
    string Type,
    string RunnerVersion,
    DeviceTestStatus Status,
    long StartUptimeMs,
    long ElapsedMs,
    long DurationMs,
    string? BootId,
    long HeartbeatUptimeMs,
    long HeartbeatEpoch,
    int SampleRows,
    int LoadRows,
    int EventRows,
    string? LastEvent,
    string? GuardReason,
    string? ExitReason);

/// <summary>手机 <c>result.json</c>。看门狗只改 state，不写这个文件。</summary>
public sealed record DeviceTestResult(
    string RunId,
    DeviceTestStatus Status,
    string? ExitReason,
    string? GuardReason,
    string? StartedLocal,
    string? EndedLocal,
    long ElapsedMs,
    string? BootId);

/// <summary><c>events.log</c> 一行：开机毫秒、类型、详情。</summary>
public sealed record DeviceTestEvent(long UptimeMs, string Type, string Detail);

public sealed record DeviceTestMetric(string Label, string Value);

public sealed record DeviceTestPoint(double XSeconds, double Y);

public sealed record DeviceTestChartSeries(int Series, string Label, IReadOnlyList<DeviceTestPoint> Points);

/// <summary>一张图一个 Y 轴，系列顺序固定。X 是相对开始的秒。</summary>
public sealed record DeviceTestChart(
    string Key,
    string Title,
    string Unit,
    string ValueFormat,
    double YMin,
    double YMax,
    IReadOnlyList<DeviceTestChartSeries> Series);

/// <summary>阶段 1 的报告只描述实测，不带通过或失败结论。</summary>
public sealed record DeviceTestReport(
    string Serial,
    DeviceTestType Type,
    string? Model,
    string? AndroidVersion,
    string? Fingerprint,
    string? StartedLocal,
    string? EndedLocal,
    TimeSpan Elapsed,
    TimeSpan Duration,
    int IntervalSeconds,
    string PowerNote,
    IReadOnlyList<DeviceTestMetric> Metrics,
    IReadOnlyList<DeviceTestEvent> Events,
    IReadOnlyList<DeviceTestChart> Charts,
    string? GuardReason,
    string? ExitReason,
    string Note,
    string? KeepAwakeNote = null);

public sealed record DeviceTestDeployResult(
    bool Succeeded,
    string? Error,
    DeviceTestPlan? Plan,
    string? PlanJson,
    string? PlanEnv,
    DeviceTestState? State,
    string? Warning = null,
    bool ScreenTimeoutApplied = false);

public sealed record DeviceTestStopResult(bool Stopped, bool Forced, string? Error, string? Warning = null);

public sealed class DeviceTestSyncState
{
    public Dictionary<string, long> Offsets { get; } = new(StringComparer.Ordinal);

    public long Get(string name) => Offsets.TryGetValue(name, out var value) ? value : 0;

    public void Set(string name, long value) => Offsets[name] = value;
}

public sealed record DeviceTestFileChunk(
    string Name,
    byte[] Data,
    long NewOffset,
    bool Replace);

public sealed record DeviceTestPullBatch(IReadOnlyList<DeviceTestFileChunk> Files);

/// <summary>判断一次测试时用到的事实。时间比较里的 epoch 是绝对秒，不是电脑时区换算。</summary>
public sealed record DeviceTestInferenceInput(
    bool DeviceConnected,
    DeviceTestStatus Status,
    long? HeartbeatUptimeMs,
    long? HeartbeatEpochSeconds,
    long? DeviceUptimeMs,
    long? NowEpochSeconds,
    int IntervalSeconds,
    bool? ProcessAlive,
    bool HasResult,
    bool? BootIdMatches,
    long ElapsedMs,
    string? BootReason,
    string? GuardReason,
    string? ExitReason,
    bool? ScreenTimeoutApplied = null);

public sealed record DeviceTestInference(
    DeviceTestInferenceKind Kind,
    string Title,
    string Detail,
    bool PullAll,
    bool RestoreSettings,
    bool Notify);
