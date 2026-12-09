using System.Globalization;
using System.Text;
using System.Text.Json;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests.Parsing;

public sealed record DeviceTestRemoteRun(
    string RunId,
    string? StateJson,
    string? PlanJson,
    bool Alive,
    bool HasResult);

public sealed record DeviceTestRemoteSnapshot(
    string? BootId,
    long? UptimeMs,
    IReadOnlyList<DeviceTestRemoteRun> Runs);

public static class DeviceTestTextParsers
{
    public static DeviceTestState? ParseState(string? json) => ParseStatusFile(json, static (runId, type, version, status, start, elapsed, duration, boot, heartUp, heartEpoch, samples, loads, events, last, guard, exit) =>
        new DeviceTestState(runId, type, version, status, start, elapsed, duration, boot, heartUp, heartEpoch, samples, loads, events, last, guard, exit));

    public static DeviceTestResult? ParseResult(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new DeviceTestResult(
                String(root, "runId"),
                DeviceTestKinds.ParseStatus(OptionalString(root, "status")),
                OptionalString(root, "exitReason"),
                OptionalString(root, "guardReason"),
                OptionalString(root, "startedLocal"),
                OptionalString(root, "endedLocal"),
                Long(root, "elapsedMs"),
                OptionalString(root, "bootId"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static IReadOnlyList<DeviceTestEvent> ParseEvents(string? text)
    {
        var list = new List<DeviceTestEvent>();
        if (string.IsNullOrEmpty(text))
        {
            return list;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0)
            {
                continue;
            }

            var parts = raw.Split('\t');
            if (parts.Length < 2 || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uptime))
            {
                continue;
            }

            var detail = parts.Length >= 3 ? string.Join('\t', parts.Skip(2)) : string.Empty;
            list.Add(new DeviceTestEvent(uptime, parts[1], detail));
        }

        return list;
    }

    public static IReadOnlyDictionary<string, string> ParseProbe(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
        {
            return map;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var index = line.IndexOf('=', StringComparison.Ordinal);
            if (index <= 0)
            {
                continue;
            }

            map[line[..index]] = line[(index + 1)..].Trim();
        }

        return map;
    }

    public static DeviceTestRemoteSnapshot ParseSnapshot(string? text)
    {
        string? boot = null;
        long? uptime = null;
        var runs = new List<DeviceTestRemoteRun>();
        if (string.IsNullOrEmpty(text))
        {
            return new DeviceTestRemoteSnapshot(null, null, runs);
        }

        string? runId = null;
        var state = new StringBuilder();
        var plan = new StringBuilder();
        var alive = false;
        var hasResult = false;
        var section = string.Empty;

        void Finish()
        {
            if (runId is null)
            {
                return;
            }

            runs.Add(new DeviceTestRemoteRun(runId, EmptyToNull(state.ToString()), EmptyToNull(plan.ToString()), alive, hasResult));
            runId = null;
            state.Clear();
            plan.Clear();
            alive = false;
            hasResult = false;
            section = string.Empty;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                if (line.StartsWith("@@RUN ", StringComparison.Ordinal))
                {
                    Finish();
                    runId = line["@@RUN ".Length..].Trim();
                    section = string.Empty;
                }
                else if (line.StartsWith("@@END", StringComparison.Ordinal))
                {
                    Finish();
                }
                else
                {
                    section = line[2..].Trim();
                }

                continue;
            }

            switch (section)
            {
                case "META":
                    var index = line.IndexOf(' ', StringComparison.Ordinal);
                    if (index > 0)
                    {
                        var key = line[..index];
                        var value = line[(index + 1)..].Trim();
                        if (key == "boot")
                        {
                            boot = value;
                        }
                        else if (key == "uptime" && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                        {
                            uptime = ms;
                        }
                    }

                    break;
                case "STATE":
                    AppendLine(state, line);
                    break;
                case "PLAN":
                    AppendLine(plan, line);
                    break;
                case "ALIVE" when line == "yes":
                    alive = true;
                    break;
                case "RESULT" when line == "yes":
                    hasResult = true;
                    break;
            }
        }

        Finish();
        return new DeviceTestRemoteSnapshot(boot, uptime, runs);
    }

    private static DeviceTestState? ParseStatusFile(string? json, Func<string, string, string, DeviceTestStatus, long, long, long, string?, long, long, int, int, int, string?, string?, string?, DeviceTestState> build)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return build(
                String(root, "runId"),
                String(root, "type"),
                String(root, "runnerVersion"),
                DeviceTestKinds.ParseStatus(OptionalString(root, "status")),
                Long(root, "startUptimeMs"),
                Long(root, "elapsedMs"),
                Long(root, "durationMs"),
                OptionalString(root, "bootId"),
                Long(root, "heartbeatUptimeMs"),
                Long(root, "heartbeatEpoch"),
                Int(root, "sampleRows"),
                Int(root, "loadRows"),
                Int(root, "eventRows"),
                OptionalString(root, "lastEvent"),
                OptionalString(root, "guardReason"),
                OptionalString(root, "exitReason"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string String(JsonElement root, string name) => OptionalString(root, name) ?? string.Empty;

    private static string? OptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static long Long(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
    }

    private static int Int(JsonElement root, string name) => (int)Long(root, name);

    private static string? EmptyToNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static void AppendLine(StringBuilder builder, string line)
    {
        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        builder.Append(line);
    }
}
