using System.Globalization;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests.Parsing;

public sealed record ParsedSampleRow(long UptimeMs, DeviceMetricSnapshot Snapshot);

/// <summary>把手机 <c>samples.csv</c> 的一行收成 <see cref="DeviceMetricSnapshot"/>。不读 PSI。</summary>
public static class SampleCsvParser
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static IReadOnlyList<ParsedSampleRow> ParseRows(string? text)
    {
        var rows = new List<ParsedSampleRow>();
        if (string.IsNullOrEmpty(text))
        {
            return rows;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("uptime,", StringComparison.Ordinal))
            {
                continue;
            }

            if (TryParseLine(line, out var row))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    public static IReadOnlyList<DeviceMetricSample> ToSamples(IReadOnlyList<ParsedSampleRow> rows, long? startUptimeMs)
    {
        var list = new List<DeviceMetricSample>(rows.Count);
        if (rows.Count == 0)
        {
            return list;
        }

        var origin = startUptimeMs ?? rows[0].UptimeMs;
        CpuTimes? previous = null;
        foreach (var row in rows)
        {
            var cpu = MonkeyPerfAnalyzer.CpuPercent(previous, row.Snapshot.Cpu);
            previous = row.Snapshot.Cpu;
            var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, row.UptimeMs - origin));
            list.Add(new DeviceMetricSample(elapsed, row.Snapshot, cpu));
        }

        return list;
    }

    public static bool TryParseLine(string line, out ParsedSampleRow row)
    {
        row = null!;
        var parts = line.Split(',');
        if (parts.Length < 17)
        {
            return false;
        }

        if (!long.TryParse(parts[0], NumberStyles.Integer, Inv, out var uptime))
        {
            return false;
        }

        var epoch = ParseLong(parts[1]);
        var total = ParseLong(parts[2]);
        var idle = ParseLong(parts[3]);
        CpuTimes? cpu = total is { } t && idle is { } i ? new CpuTimes(t, i) : null;
        var plugged = ParsePlugged(parts[9]);
        var snapshot = new DeviceMetricSnapshot(
            epoch,
            cpu,
            ParseLong(parts[4]),
            ParseLong(parts[5]),
            ParseInt(parts[7]),
            ParseDeci(parts[8]),
            plugged,
            ParseInt(parts[12]),
            ParseDouble(parts[13]),
            ParseDouble(parts[14]),
            ParseDouble(parts[15]),
            ParseFreqs(parts[16]),
            null,
            ParseLong(parts[6]),
            ParseInt(parts[10]),
            ParseInt(parts[11]));
        row = new ParsedSampleRow(uptime, snapshot);
        return true;
    }

    private static IReadOnlyList<CpuPolicyFreq> ParseFreqs(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var list = new List<CpuPolicyFreq>();
        foreach (var item in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var bits = item.Split(':');
            if (bits.Length != 4
                || !bits[0].StartsWith("policy", StringComparison.Ordinal)
                || !long.TryParse(bits[1], NumberStyles.Integer, Inv, out var cur)
                || !long.TryParse(bits[2], NumberStyles.Integer, Inv, out var max)
                || !long.TryParse(bits[3], NumberStyles.Integer, Inv, out var hw))
            {
                continue;
            }

            list.Add(new CpuPolicyFreq(bits[0], cur, max, hw));
        }

        return list;
    }

    private static bool? ParsePlugged(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (text == "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    private static double? ParseDeci(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, Inv, out var value))
        {
            return null;
        }

        return value / 10.0;
    }

    private static double? ParseDouble(string text) =>
        double.TryParse(text, NumberStyles.Float, Inv, out var value) ? value : null;

    private static int? ParseInt(string text) =>
        int.TryParse(text, NumberStyles.Integer, Inv, out var value) ? value : null;

    private static long? ParseLong(string text) =>
        long.TryParse(text, NumberStyles.Integer, Inv, out var value) ? value : null;
}
