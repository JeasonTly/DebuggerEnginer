using System.Globalization;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests.Agent;

/// <summary>
/// 把开机后的毫秒换成本地时间。优先用结果里的开始时间对齐开机毫秒；
/// 没有开始时间时，用状态里的心跳秒和心跳开机毫秒，按电脑时区显示。
/// </summary>
public sealed class ReportTime
{
    private ReportTime(DateTime originLocal, long originUptimeMs)
    {
        OriginLocal = originLocal;
        OriginUptimeMs = originUptimeMs;
    }

    public DateTime OriginLocal { get; }

    public long OriginUptimeMs { get; }

    /// <summary>
    /// 先用手机端测试应用在 agent-events.log 的 clock 事件里写下的手机墙钟（epoch_ms），
    /// 没有时再用运行器的开始时间或心跳。两种时间都是开机后的毫秒（含休眠），可以互换。
    /// </summary>
    public static ReportTime? TryCreate(DeviceTestState? state, DeviceTestResult? result, string? agentEvents) =>
        FromAgentEvents(agentEvents) ?? TryCreate(state, result);

    /// <summary>从 <c>elapsedMs\tclock\telapsed=… uptime=… epoch_ms=…</c> 这一行取对齐点。</summary>
    public static ReportTime? FromAgentEvents(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.TrimEnd('\r').Split('\t');
            if (parts.Length < 3 || !string.Equals(parts[1], "clock", StringComparison.Ordinal))
            {
                continue;
            }

            long? elapsed = null;
            long? epoch = null;
            foreach (var token in parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.StartsWith("elapsed=", StringComparison.Ordinal)
                    && long.TryParse(token.AsSpan(8), NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
                {
                    elapsed = e;
                }
                else if (token.StartsWith("epoch_ms=", StringComparison.Ordinal)
                    && long.TryParse(token.AsSpan(9), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                {
                    epoch = ms;
                }
            }

            if (elapsed is null && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var first))
            {
                elapsed = first;
            }

            // 手机时间没设置好（1970 年附近）时不用。
            if (elapsed is > 0 && epoch is > 946_684_800_000L)
            {
                var local = DateTimeOffset.FromUnixTimeMilliseconds(epoch.Value).LocalDateTime;
                return new ReportTime(local, elapsed.Value);
            }
        }

        return null;
    }

    public static ReportTime? TryCreate(DeviceTestState? state, DeviceTestResult? result)
    {
        if (state is { StartUptimeMs: > 0 } && TryParse(result?.StartedLocal, out var started))
        {
            return new ReportTime(started, state.StartUptimeMs);
        }

        if (state is { HeartbeatEpoch: > 0, HeartbeatUptimeMs: > 0 })
        {
            var local = DateTimeOffset.FromUnixTimeSeconds(state.HeartbeatEpoch).LocalDateTime;
            return new ReportTime(local, state.HeartbeatUptimeMs);
        }

        return null;
    }

    /// <summary>只显示时分秒；跨天时带日期。</summary>
    public string FormatShort(long elapsedMs)
    {
        var at = OriginLocal.AddMilliseconds(elapsedMs - OriginUptimeMs);
        return at.Date == OriginLocal.Date
            ? at.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : at.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    public string Format(long elapsedMs)
    {
        var at = OriginLocal.AddMilliseconds(elapsedMs - OriginUptimeMs);
        return at.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    private static bool TryParse(string? text, out DateTime value) =>
        DateTime.TryParseExact(
            text?.Trim(),
            ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd'T'HH:mm:ssK"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out value);
}