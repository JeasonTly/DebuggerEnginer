using System.Globalization;
using System.Text;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests.Analyzers;

/// <summary>仅采样的报告。只汇总实测，不判通过或不通过。</summary>
public sealed class SampleOnlyAnalyzer : IDeviceTestAnalyzer
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public DeviceTestType Type => DeviceTestType.SampleOnly;

    public DeviceTestReport Analyze(DeviceTestAnalysisInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var samples = input.Samples;
        var elapsed = input.Result?.ElapsedMs ?? input.State?.ElapsedMs ?? 0;
        if (elapsed <= 0 && samples.Count > 0)
        {
            elapsed = (long)samples[^1].Elapsed.TotalMilliseconds;
        }

        var started = input.Result?.StartedLocal ?? input.Plan.StartedLocal;
        var ended = input.Result?.EndedLocal;
        var metrics = BuildMetrics(samples);
        var note = Loc.T("本报告只记录实测数据，不判定通过或不通过。");
        string? keepAwake = input.ScreenTimeoutApplied switch
        {
            false => Loc.T("屏幕超时没有改掉，拔线后可能按原来的超时灭屏。"),
            true => Loc.T("启动后读回的屏幕超时已是目标值。"),
            _ => null,
        };

        return new DeviceTestReport(
            input.Serial,
            DeviceTestType.SampleOnly,
            input.Plan.Device?.Model,
            input.Plan.Device?.AndroidVersion,
            input.Plan.Device?.Fingerprint,
            started,
            ended,
            TimeSpan.FromMilliseconds(Math.Max(0, elapsed)),
            TimeSpan.FromMilliseconds(Math.Max(0, input.Plan.DurationMs)),
            input.Plan.IntervalSeconds,
            PowerNote(samples),
            metrics,
            input.Events,
            BuildCharts(samples),
            input.Result?.GuardReason ?? input.State?.GuardReason,
            input.Result?.ExitReason ?? input.State?.ExitReason,
            note,
            keepAwake);
    }

    public static IReadOnlyList<DeviceTestChart> BuildCharts(IReadOnlyList<DeviceMetricSample> samples)
    {
        var charts = new List<DeviceTestChart>();
        AddSingle(charts, "cpu", "整机 CPU 使用率", "%", "F0", 0, 100, samples, s => s.CpuPercent);
        var memory = new List<DeviceTestChartSeries>();
        AddSeries(memory, 1, "可用内存", samples, s => s.Snapshot.MemAvailableKb is { } kb ? kb / 1024.0 : null);
        AddSeries(memory, 2, "交换分区剩余", samples, s => s.Snapshot.SwapFreeKb is { } kb ? kb / 1024.0 : null);
        if (memory.Count > 0)
        {
            charts.Add(new DeviceTestChart("mem", "内存", "MB", "F0", 0, double.NaN, memory));
        }

        var temps = new List<DeviceTestChartSeries>();
        AddSeries(temps, 1, "电池", samples, s => s.Snapshot.BatteryTempC);
        AddSeries(temps, 2, "机身", samples, s => s.Snapshot.SkinTempC);
        AddSeries(temps, 3, "CPU", samples, s => s.Snapshot.CpuTempC);
        AddSeries(temps, 4, "GPU", samples, s => s.Snapshot.GpuTempC);
        if (temps.Count > 0)
        {
            charts.Add(new DeviceTestChart("temp", "温度", "°C", "F1", double.NaN, double.NaN, temps));
        }

        var policies = samples.SelectMany(s => s.Snapshot.Freqs.Select(f => f.Policy)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (policies.Count > 0)
        {
            var series = new List<DeviceTestChartSeries>();
            for (var i = 0; i < policies.Count; i++)
            {
                var policy = policies[i];
                AddSeries(series, Math.Min(i + 1, 7), policy, samples, s =>
                {
                    var freq = s.Snapshot.Freqs.FirstOrDefault(f => f.Policy == policy);
                    return freq is null ? null : freq.CapRatio * 100;
                });
            }

            if (series.Count > 0)
            {
                charts.Add(new DeviceTestChart("freq", "CPU 频率上限（占硬件最高）", "%", "F0", 0, 100, series));
            }
        }

        AddSingle(charts, "battery", "电量", "%", "F0", 0, 100, samples, s => s.Snapshot.BatteryLevel);
        AddSingle(charts, "voltage", "电压", "mV", "F0", double.NaN, double.NaN, samples, s => s.Snapshot.VoltageMv);
        AddSingle(charts, "current", "电流", "mA", "F1", double.NaN, double.NaN, samples, s =>
            s.Snapshot.BatteryCurrentUa is int ua ? ua / 1000.0 : null);
        return charts;
    }

    public static string FormatSummary(DeviceTestReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Loc.T(DeviceTestKinds.TypeLabel(report.Type)));
        sb.AppendLine(Loc.F($"设备 {report.Model ?? report.Serial}"));
        sb.AppendLine(Loc.F($"实际时长 {FormatClock(report.Elapsed)} / 设定 {FormatClock(report.Duration)}"));
        sb.AppendLine(report.PowerNote);
        if (!string.IsNullOrWhiteSpace(report.KeepAwakeNote))
        {
            sb.AppendLine(report.KeepAwakeNote);
        }

        foreach (var metric in report.Metrics)
        {
            sb.AppendLine(Loc.T(metric.Label) + " " + metric.Value);
        }

        if (report.PhoneSections is { Count: > 0 })
        {
            foreach (var section in report.PhoneSections)
            {
                sb.AppendLine(Loc.T(section.Title));
                foreach (var metric in section.Metrics)
                {
                    sb.AppendLine(Loc.T(metric.Label) + " " + metric.Value);
                }

                foreach (var table in section.Tables)
                {
                    sb.AppendLine(Loc.T(table.Title) + " " + table.Rows.Count.ToString(Inv));
                }
            }
        }

        sb.AppendLine(report.Note);
        sb.Append(Loc.T("结束后请在手机上划掉通知，系统没有取消命令。"));
        return sb.ToString();
    }

    private static List<DeviceTestMetric> BuildMetrics(IReadOnlyList<DeviceMetricSample> samples)
    {
        var metrics = new List<DeviceTestMetric>
        {
            new("采样次数", samples.Count.ToString(Inv)),
        };
        var cpu = samples.Select(s => s.CpuPercent).Where(v => v is not null).Select(v => v!.Value).ToList();
        if (cpu.Count > 0)
        {
            metrics.Add(new("CPU 平均", cpu.Average().ToString("F1", Inv) + "%"));
            metrics.Add(new("CPU 最高", cpu.Max().ToString("F1", Inv) + "%"));
        }

        var mem = samples.Select(s => s.Snapshot.MemAvailableKb).Where(v => v is not null).Select(v => v!.Value / 1024.0).ToList();
        if (mem.Count > 0)
        {
            metrics.Add(new("可用内存", mem[0].ToString("F0", Inv) + " MB → " + mem.Min().ToString("F0", Inv) + " MB"));
        }

        var temp = samples.Select(s => s.Snapshot.BatteryTempC).Where(v => v is not null).Select(v => v!.Value).ToList();
        if (temp.Count > 0)
        {
            metrics.Add(new("电池温度最高", temp.Max().ToString("F1", Inv) + " °C"));
        }

        var levels = samples.Select(s => s.Snapshot.BatteryLevel).Where(v => v is not null).Select(v => v!.Value).ToList();
        if (levels.Count > 0)
        {
            metrics.Add(new("电量", levels[0].ToString(Inv) + "% → " + levels[^1].ToString(Inv) + "%"));
        }

        var current = samples.Select(s => s.Snapshot.BatteryCurrentUa).Where(v => v is not null).Select(v => v!.Value / 1000.0).ToList();
        if (current.Count > 0)
        {
            metrics.Add(new("电流", current.Average().ToString("F0", Inv) + " mA"));
        }

        var thermal = samples.Select(s => s.Snapshot.ThermalStatus).Where(v => v is not null).Select(v => v!.Value).ToList();
        if (thermal.Count > 0)
        {
            metrics.Add(new("热状态最高", thermal.Max().ToString(Inv)));
        }

        return metrics;
    }

    private static string PowerNote(IReadOnlyList<DeviceMetricSample> samples)
    {
        var plugged = samples.Select(s => s.Snapshot.Plugged).Where(v => v is not null).Select(v => v!.Value).ToList();
        if (plugged.Count == 0)
        {
            return Loc.T("读不到插电状态。");
        }

        if (plugged.All(v => v))
        {
            return Loc.T("采样期间全程插着电。");
        }

        if (plugged.All(v => !v))
        {
            return Loc.T("采样期间全程没有插电。");
        }

        return Loc.T("采样期间出现过未插电，拔线时段按插电状态推断。");
    }

    private static void AddSingle(
        List<DeviceTestChart> charts,
        string key,
        string title,
        string unit,
        string format,
        double yMin,
        double yMax,
        IReadOnlyList<DeviceMetricSample> samples,
        Func<DeviceMetricSample, double?> value)
    {
        var series = new List<DeviceTestChartSeries>();
        AddSeries(series, 1, title, samples, value);
        if (series.Count > 0)
        {
            charts.Add(new DeviceTestChart(key, title, unit, format, yMin, yMax, series));
        }
    }

    private static void AddSeries(
        List<DeviceTestChartSeries> series,
        int index,
        string label,
        IReadOnlyList<DeviceMetricSample> samples,
        Func<DeviceMetricSample, double?> value)
    {
        var points = samples.Where(s => value(s) is not null)
            .Select(s => new DeviceTestPoint(s.Elapsed.TotalSeconds, value(s)!.Value))
            .ToList();
        if (points.Count > 0)
        {
            series.Add(new DeviceTestChartSeries(index, label, points));
        }
    }

    public static string FormatClock(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return elapsed.TotalHours >= 1
            ? string.Create(Inv, $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}")
            : string.Create(Inv, $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}");
    }
}
