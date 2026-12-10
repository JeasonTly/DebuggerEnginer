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

    public const int ExpectedVersionCode = 6;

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

    /// <summary>
    /// 同一轮里一起跑时怎么共用相机和麦克风：
    /// <list type="bullet">
    /// <item>拍照（压力抓拍）+ 录像：不再各开一次相机，拍照并进录像的同一个相机会话，按拍照间隔抓拍（多挂一个 JPEG Surface）。
    /// 带摆位或连拍阶段的拍照要独占预览界面，不能和录像同一轮。</item>
    /// <item>录音 + 带声音的录像：只开一个共享采集，PCM 拷给录音分析和录像音轨，两边采样率、声道统一成录音的设置。</item>
    /// </list>
    /// 返回调整后的列表；不能一起跑时返回 null，并给出原因。<paramref name="notes"/> 是做过的调整，给界面提示。
    /// </summary>
    public static IReadOnlyList<AgentWorkload>? ResolveConflicts(IReadOnlyList<AgentWorkload> agents, out string? error, out IReadOnlyList<string> notes)
    {
        error = null;
        var changed = new List<string>();
        notes = changed;
        var list = agents.ToList();
        var camera = list.FirstOrDefault(agent => agent.Module == "camera");
        var camcorderIndex = list.FindIndex(agent => agent.Module == "camcorder");
        if (camera is not null && camcorderIndex >= 0)
        {
            var cam = Parse(camera.NormalizedJson);
            var phases = cam["phases"] as System.Text.Json.Nodes.JsonArray;
            var guided = phases is null || phases.Any(p => p?.GetValue<string>() is "place" or "burst");
            if (guided)
            {
                error = "带摆位或连拍的拍照要独占相机预览，不能和录像放在同一轮。";
                return null;
            }

            var interval = Number(cam, "stress_interval_s") ?? 60;
            var video = Parse(list[camcorderIndex].NormalizedJson);
            video["snapshot_interval_s"] = Math.Max(3, interval);
            // 拍照模块要求保留全部原图时，并进录像后的抓拍也全部保留。
            if (cam["stress_keep_all"]?.GetValue<bool>() == true)
            {
                video["snapshot_keep_all"] = true;
            }
            list[camcorderIndex] = list[camcorderIndex] with { PlanJson = video.ToJsonString() };
            list.Remove(camera);
            camcorderIndex = list.FindIndex(agent => agent.Module == "camcorder");
            changed.Add("拍照和录像共用一个相机会话：录像时按拍照间隔抓拍，不切换、不重开摄像头。");
        }

        var recordIndex = list.FindIndex(agent => agent.Module == "record");
        if (recordIndex >= 0 && camcorderIndex >= 0 && RecordsAudio(list[camcorderIndex].NormalizedJson))
        {
            var rec = Parse(list[recordIndex].NormalizedJson);
            if (rec["mode"]?.GetValue<string>() is "loopback")
            {
                error = "录音回环要独占扬声器和麦克风，不能和带声音的录像放在同一轮。";
                return null;
            }

            var rate = Number(rec, "rate") ?? 48000;
            var channels = Number(rec, "channels") ?? 1;
            rec["shared"] = true;
            rec["rate"] = rate;
            rec["channels"] = channels;
            var video = Parse(list[camcorderIndex].NormalizedJson);
            video["audio_shared"] = true;
            video["audio_rate"] = rate;
            video["audio_channels"] = channels;
            list[recordIndex] = list[recordIndex] with { PlanJson = rec.ToJsonString() };
            list[camcorderIndex] = list[camcorderIndex] with { PlanJson = video.ToJsonString() };
            changed.Add("录音和录像共用一个麦克风采集，录像音轨的采样率和录音一致。");
        }

        return list;
    }

    private static System.Text.Json.Nodes.JsonObject Parse(string json)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static int? Number(System.Text.Json.Nodes.JsonObject node, string key)
    {
        try
        {
            return node[key]?.GetValue<int>();
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static bool RecordsAudio(string json)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
            return node?["audio"]?.GetValue<bool>() == true;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }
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
    bool TouchVolume,
    string? WifiOn = null,
    string? BluetoothOn = null);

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

/// <summary>报告里的一张明细表。列名用界面原文，导出时再翻译。</summary>
public sealed record DeviceTestTable(
    string Title,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    string? Note)
{
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);

    public string HeaderText => string.Join("    ", Columns);

    public IReadOnlyList<string> Lines => Rows.Select(row => string.Join("  ·  ", row)).ToArray();
}

/// <summary>手机端一个模块的结果。指标给页面和摘要，表给导出的报告。</summary>
public sealed record DeviceTestReportSection(
    string Title,
    IReadOnlyList<DeviceTestMetric> Metrics,
    IReadOnlyList<DeviceTestTable> Tables);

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
    string? KeepAwakeNote = null,
    IReadOnlyList<DeviceTestReportSection>? PhoneSections = null,
    DateTime? ClockOriginLocal = null,
    long ClockOriginUptimeMs = 0)
{
    /// <summary>开机毫秒换成本地时间；没有时间基准时返回 null。</summary>
    public string? LocalTime(long uptimeMs) =>
        ClockOriginLocal is { } origin
            ? origin.AddMilliseconds(uptimeMs - ClockOriginUptimeMs).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
            : null;
}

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
