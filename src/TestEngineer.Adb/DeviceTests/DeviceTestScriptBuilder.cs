using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests;

public static class DeviceTestScriptBuilder
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string BuildPlanEnv(DeviceTestPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var guard = plan.Guard ?? new GuardOptions();
        var sb = new StringBuilder();
        String(sb, "TE_RUN_ID", plan.RunId);
        String(sb, "TE_TYPE", plan.Type.ToWire());
        Number(sb, "TE_DURATION_MS", plan.DurationMs);
        Number(sb, "TE_INTERVAL", plan.IntervalSeconds);
        String(sb, "TE_RUNNER_VERSION", DeviceTestScripts.Version);
        Number(sb, "TE_GUARD", guard.Enabled ? 1 : 0);
        Number(sb, "TE_GUARD_TEMP_DECI", (long)Math.Round(guard.MaxBatteryTempC * 10, MidpointRounding.AwayFromZero));
        Number(sb, "TE_GUARD_THERMAL", guard.MaxThermalStatus);
        Number(sb, "TE_GUARD_BATTERY", guard.MinBatteryPercent);
        Number(sb, "TE_FIX_BRIGHTNESS", plan.FixBrightness ? 1 : 0);
        Number(sb, "TE_BRIGHTNESS", plan.Brightness ?? 0);
        String(sb, "TE_END_BATTERY", plan.EndBatteryPercent?.ToString(Inv) ?? string.Empty);
        Number(sb, "TE_TOUCH_VOLUME", 0);
        Number(sb, "TE_SCREEN_TIMEOUT", 2147483647);
        String(sb, "TE_MEDIA_PATH", plan.MediaPath ?? string.Empty);
        String(sb, "TE_BOOT_ID", plan.BootId ?? string.Empty);
        Number(sb, "TE_SAMPLE_CPU", plan.SamplesCpu ? 1 : 0);
        Number(sb, "TE_SAMPLE_MEM", plan.SamplesMemory ? 1 : 0);
        Number(sb, "TE_SAMPLE_TEMP", plan.SamplesTemperature ? 1 : 0);
        Number(sb, "TE_STRESS_MEM", plan.StressesMemory ? 1 : 0);
        Number(sb, "TE_STRESS_MEM_PERCENT", plan.StressMemoryPercent);
        Number(sb, "TE_STRESS_MEM_FLOOR_MB", MemoryStress.FloorMb);
        Number(sb, "TE_STRESS_MEM_ADJ", MemoryStress.OomScoreAdj);
        Number(sb, "TE_STRESS_CPU", plan.StressesCpu ? 1 : 0);
        Number(sb, "TE_STRESS_CPU_DUTY", plan.StressCpuDuty);
        Number(sb, "TE_STRESS_CPU_THREADS", 0);
        var agents = plan.PhoneModules.Where(item => AgentWorkload.IsKnown(item.Module)).ToList();
        String(sb, "TE_AGENT_MODULE", agents.Count == 0 ? string.Empty : string.Join(",", agents.Select(item => item.Module)));
        String(sb, "TE_AGENT_PLAN_B64", agents.Count == 0
            ? string.Empty
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(agents[0].NormalizedJson)));
        String(sb, "TE_AGENT_MODULES_B64", agents.Count == 0
            ? string.Empty
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildAgentBatch(agents))));
        String(sb, "TE_AGENT_LANG", agents.Count == 0 ? string.Empty : "zh");
        return sb.ToString();
    }

    private static string BuildAgentBatch(IReadOnlyList<AgentWorkload> agents)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var agent in agents)
            {
                writer.WriteStartObject();
                writer.WriteString("module", agent.Module);
                writer.WritePropertyName("plan");
                using var plan = JsonDocument.Parse(agent.NormalizedJson);
                plan.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string BuildPlanJson(DeviceTestPlan plan) =>
        JsonSerializer.Serialize(DeviceTestPlanDocument.From(plan), Json);

    public static DeviceTestPlan? ParsePlan(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<DeviceTestPlanDocument>(json, Json)?.ToPlan();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string BuildRestoreShell(DeviceTestRestoreSettings settings, bool restoreBrightness)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var sb = new StringBuilder();
        sb.AppendLine("# te-restore");
        AppendSetting(sb, "system", "screen_off_timeout", settings.ScreenOffTimeout);
        if (restoreBrightness)
        {
            AppendSetting(sb, "system", "screen_brightness_mode", settings.BrightnessMode);
            AppendSetting(sb, "system", "screen_brightness", settings.Brightness);
        }

        if (settings.TouchVolume && !string.IsNullOrWhiteSpace(settings.MediaVolume))
        {
            sb.Append("cmd media_session volume --stream 3 --set ")
                .Append(ShellQuote.Quote(settings.MediaVolume))
                .Append('\n');
        }

        // 运行器只会把关着的 Wi-Fi / 蓝牙打开，所以这里只负责关回去，从不替用户打开。
        if (RadioWasOff(settings.WifiOn))
        {
            sb.AppendLine("svc wifi disable");
        }

        if (RadioWasOff(settings.BluetoothOn))
        {
            sb.AppendLine("svc bluetooth disable");
        }

        if (RadioWasOff(settings.WifiOn) || RadioWasOff(settings.BluetoothOn))
        {
            sb.AppendLine("sleep 3");
        }

        sb.AppendLine("echo timeout=$(settings get system screen_off_timeout | tr -d '\\r')");
        if (RadioWasOff(settings.WifiOn))
        {
            sb.AppendLine("echo wifi=$(settings get global wifi_on | tr -d '\\r')");
        }

        if (RadioWasOff(settings.BluetoothOn))
        {
            sb.AppendLine("echo bt=$(settings get global bluetooth_on | tr -d '\\r')");
        }
        if (restoreBrightness)
        {
            sb.AppendLine("echo mode=$(settings get system screen_brightness_mode | tr -d '\\r')");
            sb.AppendLine("echo bright=$(settings get system screen_brightness | tr -d '\\r')");
        }

        return sb.ToString();
    }

    /// <summary>读回和原值不一致时返回警告；一致时返回 null。不把没写过的插电常亮算进去。</summary>
    public static string? DescribeRestoreMismatch(DeviceTestRestoreSettings settings, bool restoreBrightness, string? output)
    {
        var probe = Parsing.DeviceTestTextParsers.ParseProbe(output);
        var mismatches = new List<string>();
        Compare(mismatches, "屏幕超时", settings.ScreenOffTimeout, probe.GetValueOrDefault("timeout"));
        if (restoreBrightness)
        {
            Compare(mismatches, "亮度模式", settings.BrightnessMode, probe.GetValueOrDefault("mode"));
            Compare(mismatches, "亮度", settings.Brightness, probe.GetValueOrDefault("bright"));
        }

        if (RadioWasOff(settings.WifiOn) && !RadioWasOff(probe.GetValueOrDefault("wifi") ?? "0"))
        {
            mismatches.Add(Loc.F($"Wi-Fi 原为关闭，读回 {probe.GetValueOrDefault("wifi")}"));
        }

        if (RadioWasOff(settings.BluetoothOn) && !RadioWasOff(probe.GetValueOrDefault("bt") ?? "0"))
        {
            mismatches.Add(Loc.F($"蓝牙原为关闭，读回 {probe.GetValueOrDefault("bt")}"));
        }

        return mismatches.Count == 0
            ? null
            : Loc.F($"设置读回与原值不一致：{string.Join("，", mismatches)}");
    }

    /// <summary>wifi_on / bluetooth_on 为 1 或 2 时是开；null 表示没记录，不处理。</summary>
    private static bool RadioWasOff(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() is not ("1" or "2" or "null");

    private static void Compare(List<string> mismatches, string label, string? expected, string? actual)
    {
        var want = string.IsNullOrWhiteSpace(expected) || expected == "null" ? "null" : expected.Trim();
        var got = string.IsNullOrWhiteSpace(actual) || actual == "null" ? "null" : actual.Trim();
        if (!string.Equals(want, got, StringComparison.Ordinal))
        {
            mismatches.Add(Loc.F($"{label} 原值 {want}，读回 {got}"));
        }
    }

    private static void AppendSetting(StringBuilder sb, string ns, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "null")
        {
            sb.Append("settings delete ").Append(ns).Append(' ').Append(key).Append('\n');
            return;
        }

        sb.Append("settings put ").Append(ns).Append(' ').Append(key).Append(' ')
            .Append(ShellQuote.Quote(value)).Append('\n');
    }

    private static void String(StringBuilder sb, string key, string value) =>
        sb.Append(key).Append('=').Append(ShellQuote.Quote(value)).Append('\n');

    private static void Number(StringBuilder sb, string key, long value) =>
        sb.Append(key).Append('=').Append(value.ToString(Inv)).Append('\n');
}

public sealed class DeviceTestPlanDocument
{
    public string RunId { get; set; } = string.Empty;

    public string Type { get; set; } = DeviceTestKinds.SampleWire;

    public long DurationMs { get; set; }

    public int IntervalSeconds { get; set; } = DeviceTestPlan.DefaultIntervalSeconds;

    public GuardDocument Guard { get; set; } = new();

    public bool FixBrightness { get; set; }

    public int? Brightness { get; set; }

    public int? EndBatteryPercent { get; set; }

    public string? MediaPath { get; set; }

    public SampleMetricsDocument? Metrics { get; set; }

    public MemoryStressDocument? Stress { get; set; }

    public CpuStressDocument? Cpu { get; set; }

    public AgentDocument? Agent { get; set; }

    public List<AgentDocument>? Agents { get; set; }

    public string? BootId { get; set; }

    public string? StartedLocal { get; set; }

    public DeviceDocument? Device { get; set; }

    public RestoreDocument? Restore { get; set; }

    public static DeviceTestPlanDocument From(DeviceTestPlan plan)
    {
        var guard = plan.Guard ?? new GuardOptions();
        return new DeviceTestPlanDocument
        {
            RunId = plan.RunId,
            Type = plan.Type.ToWire(),
            DurationMs = plan.DurationMs,
            IntervalSeconds = plan.IntervalSeconds,
            Guard = new GuardDocument
            {
                Enabled = guard.Enabled,
                MaxBatteryTempC = guard.MaxBatteryTempC,
                MaxThermalStatus = guard.MaxThermalStatus,
                MinBatteryPercent = guard.MinBatteryPercent,
            },
            FixBrightness = plan.FixBrightness,
            Brightness = plan.Brightness,
            EndBatteryPercent = plan.EndBatteryPercent,
            MediaPath = plan.MediaPath,
            BootId = plan.BootId,
            StartedLocal = plan.StartedLocal,
            Device = plan.Device is null
                ? null
                : new DeviceDocument
                {
                    Serial = plan.Device.Serial,
                    Model = plan.Device.Model,
                    AndroidVersion = plan.Device.AndroidVersion,
                    Fingerprint = plan.Device.Fingerprint,
                },
            Restore = plan.Restore is null
                ? null
                : new RestoreDocument
                {
                    ScreenOffTimeout = plan.Restore.ScreenOffTimeout,
                    BrightnessMode = plan.Restore.BrightnessMode,
                    Brightness = plan.Restore.Brightness,
                    StayOnWhilePluggedIn = plan.Restore.StayOnWhilePluggedIn,
                    MediaVolume = plan.Restore.MediaVolume,
                    TouchVolume = plan.Restore.TouchVolume,
                    WifiOn = plan.Restore.WifiOn,
                    BluetoothOn = plan.Restore.BluetoothOn,
                },
            Metrics = new SampleMetricsDocument
            {
                Cpu = plan.SamplesCpu,
                Memory = plan.SamplesMemory,
                Temperature = plan.SamplesTemperature,
            },
            Stress = new MemoryStressDocument
            {
                Enabled = plan.StressesMemory,
                TargetPercent = plan.StressMemoryPercent,
            },
            Cpu = new CpuStressDocument
            {
                Enabled = plan.StressesCpu,
                DutyPercent = plan.StressCpuDuty,
            },
            Agent = plan.PhoneModules.Count == 0
                ? null
                : new AgentDocument
                {
                    Module = plan.PhoneModules[0].Module,
                    PlanJson = plan.PhoneModules[0].NormalizedJson,
                },
            Agents = plan.PhoneModules.Count == 0
                ? null
                : plan.PhoneModules.Select(item => new AgentDocument
                {
                    Module = item.Module,
                    PlanJson = item.NormalizedJson,
                }).ToList(),
        };
    }

    public DeviceTestPlan ToPlan()
    {
        var type = DeviceTestKinds.TryParseType(Type, out var parsed) ? parsed : DeviceTestType.SampleOnly;
        var guard = Guard ?? new GuardDocument();
        return new DeviceTestPlan(
            RunId,
            type,
            DurationMs,
            IntervalSeconds,
            new GuardOptions(guard.Enabled, guard.MaxBatteryTempC, guard.MaxThermalStatus, guard.MinBatteryPercent),
            FixBrightness,
            Brightness,
            EndBatteryPercent,
            MediaPath,
            BootId,
            StartedLocal,
            Device is null
                ? null
                : new DeviceTestDeviceInfo(Device.Serial ?? string.Empty, Device.Model, Device.AndroidVersion, Device.Fingerprint),
            Restore is null
                ? null
                : new DeviceTestRestoreSettings(
                    Restore.ScreenOffTimeout,
                    Restore.BrightnessMode,
                    Restore.Brightness,
                    Restore.StayOnWhilePluggedIn,
                    Restore.MediaVolume,
                    Restore.TouchVolume,
                    Restore.WifiOn,
                    Restore.BluetoothOn),
            Metrics is null
                ? null
                : new SampleMetrics(Metrics.Cpu, Metrics.Memory, Metrics.Temperature),
            Stress is null
                ? null
                : new MemoryStress(Stress.Enabled, Stress.TargetPercent),
            Cpu is null
                ? null
                : new CpuStress(Cpu.Enabled, Cpu.DutyPercent),
            Agent is null || !AgentWorkload.IsKnown(Agent.Module)
                ? null
                : new AgentWorkload(Agent.Module, string.IsNullOrWhiteSpace(Agent.PlanJson) ? "{}" : Agent.PlanJson),
            ReadAgents(Agents, Agent));
    }

    private static List<AgentWorkload>? ReadAgents(List<AgentDocument>? agents, AgentDocument? single)
    {
        var list = new List<AgentWorkload>();
        if (agents is { Count: > 0 })
        {
            foreach (var item in agents)
            {
                if (AgentWorkload.IsKnown(item.Module))
                {
                    list.Add(new AgentWorkload(item.Module, string.IsNullOrWhiteSpace(item.PlanJson) ? "{}" : item.PlanJson));
                }
            }
        }
        else if (single is not null && AgentWorkload.IsKnown(single.Module))
        {
            list.Add(new AgentWorkload(single.Module, string.IsNullOrWhiteSpace(single.PlanJson) ? "{}" : single.PlanJson));
        }

        return list.Count == 0 ? null : list;
    }
}

public sealed class SampleMetricsDocument
{
    public bool Cpu { get; set; } = true;

    public bool Memory { get; set; } = true;

    public bool Temperature { get; set; } = true;
}

public sealed class MemoryStressDocument
{
    public bool Enabled { get; set; }

    public int TargetPercent { get; set; } = 50;
}

public sealed class CpuStressDocument
{
    public bool Enabled { get; set; }

    public int DutyPercent { get; set; } = 100;
}

public sealed class AgentDocument
{
    public string Module { get; set; } = string.Empty;

    public string PlanJson { get; set; } = "{}";
}

public sealed class GuardDocument
{
    public bool Enabled { get; set; } = true;

    public double MaxBatteryTempC { get; set; } = 50;

    public int MaxThermalStatus { get; set; } = 4;

    public int MinBatteryPercent { get; set; } = 5;
}

public sealed class DeviceDocument
{
    public string? Serial { get; set; }

    public string? Model { get; set; }

    public string? AndroidVersion { get; set; }

    public string? Fingerprint { get; set; }
}

public sealed class RestoreDocument
{
    public string? ScreenOffTimeout { get; set; }

    public string? BrightnessMode { get; set; }

    public string? Brightness { get; set; }

    public string? StayOnWhilePluggedIn { get; set; }

    public string? MediaVolume { get; set; }

    public bool TouchVolume { get; set; }

    /// <summary>测试前的 wifi_on。只在选了 Wi-Fi 模块时记录；为 null 表示不管 Wi-Fi。</summary>
    public string? WifiOn { get; set; }

    /// <summary>测试前的 bluetooth_on。只在选了蓝牙模块时记录。</summary>
    public string? BluetoothOn { get; set; }
}
