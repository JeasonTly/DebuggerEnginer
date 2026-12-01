using System.Globalization;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Drivers;

/// <summary>
/// 解析环境探测输出、系统启动摘要、init.svc 重启状态、devices_deferred、pstore 以及 /dev/kmsg 行记录。
/// </summary>
public static partial class KernelBootParser
{
    [GeneratedRegex(@"^(?<maj>\d+)\.(?<min>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex KernelVersionRegex();

    [GeneratedRegex(@"\[\s*(?<sec>\d+\.\d+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex DmesgTimestampRegex();

    [GeneratedRegex(@"(?:probe[^\n]*failed|EPROBE_DEFER|error\s*-\d+|Kernel panic|Call trace:|Timed out|i2c[^\n]*(?:err|nak|timeout)|spi[^\n]*(?:err|fail))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProbeErrorRegex();

    [GeneratedRegex(@"^\[init\.svc\.(?<name>[^\]]+)\]:\s*\[(?<state>[^\]]*)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex InitSvcPropRegex();

    /// <summary>解析 /dev/kmsg 单条记录头：priority,sequence,timestamp_usec,flags;message</summary>
    [GeneratedRegex(@"^(?<prio>\d+),(?<seq>\d+),(?<usec>\d+),[^;]*;(?<msg>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex DevKmsgLineRegex();

    public static DriverEnvironmentInfo ParseEnvironment(string serial, string? rawOutput, DateTimeOffset capturedAt)
    {
        var kv = new Dictionary<string, string>(StringComparer.Ordinal);
        var tools = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in SplitLines(rawOutput))
        {
            var idx = rawLine.IndexOf('=', StringComparison.Ordinal);
            if (idx <= 0) continue;
            var key = rawLine[..idx].Trim();
            var val = rawLine[(idx + 1)..].Trim();
            if (key.StartsWith("BIN_", StringComparison.Ordinal))
            {
                var bin = key["BIN_".Length..];
                if (!string.IsNullOrWhiteSpace(val))
                {
                    tools[bin] = val;
                }
            }
            else
            {
                kv[key] = val;
            }
        }

        var uname = kv.GetValueOrDefault("UNAME", string.Empty);
        var maj = 0;
        var min = 0;
        if (KernelVersionRegex().Match(uname) is { Success: true } m)
        {
            _ = int.TryParse(m.Groups["maj"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out maj);
            _ = int.TryParse(m.Groups["min"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out min);
        }

        _ = int.TryParse(kv.GetValueOrDefault("SDK", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sdk);
        _ = int.TryParse(kv.GetValueOrDefault("UID", "2000"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid);
        var dbg = kv.GetValueOrDefault("DBG", "0") == "1";
        var bootId = kv.GetValueOrDefault("BOOTID", string.Empty);
        if (bootId.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || bootId.Contains("No such file", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(bootId))
        {
            bootId = null;
        }

        var debugfs = kv.GetValueOrDefault("DEBUGFS", string.Empty);
        if (string.IsNullOrWhiteSpace(debugfs) || debugfs == "none")
        {
            debugfs = null;
        }

        var dmesgFollow = kv.GetValueOrDefault("DMESG_W", "0") == "1";
        var devKmsg = kv.GetValueOrDefault("DEV_KMSG", "0") == "1";

        return new DriverEnvironmentInfo(
            Serial: serial,
            KernelRelease: uname,
            KernelMajor: maj,
            KernelMinor: min,
            AndroidSdk: sdk,
            BuildFingerprint: kv.GetValueOrDefault("FINGERPRINT", string.Empty),
            BuildType: kv.GetValueOrDefault("TYPE", "unknown"),
            IsDebuggable: dbg,
            Hardware: kv.GetValueOrDefault("HW", string.Empty),
            BoardPlatform: kv.GetValueOrDefault("PLAT", string.Empty),
            SocSummary: kv.GetValueOrDefault("SOC", string.Empty).Trim('/'),
            Uid: uid,
            SeLinuxMode: NormalizeSeLinux(kv.GetValueOrDefault("SELINUX", "unknown")),
            BootId: bootId,
            DebugfsRoot: debugfs,
            SupportsDmesgFollow: dmesgFollow,
            CanReadDevKmsg: devKmsg,
            ToolPaths: tools,
            CapturedAt: capturedAt);
    }

    public static KernelBootSummary ParseBootSummary(
        DriverCaptureMeta meta,
        string? rawOutput,
        DriverEnvironmentInfo? env = null,
        IReadOnlyDictionary<string, int>? previousRestartCounts = null)
    {
        var sections = SplitMarkedSections(rawOutput);
        var propsText = sections.GetValueOrDefault("BOOT_PROPS", string.Empty);
        var deferredText = sections.GetValueOrDefault("DEFERRED", string.Empty);
        var svcText = sections.GetValueOrDefault("INIT_SVC", string.Empty);
        var pstoreText = sections.GetValueOrDefault("PSTORE", string.Empty);
        var dmesgText = sections.GetValueOrDefault("DMESG_TAIL", string.Empty);

        double? uptimeSeconds = null;
        var bootCompleted = "—";
        var devBootComplete = "—";
        var bootReason = "—";

        foreach (var line in SplitLines(propsText))
        {
            var idx = line.IndexOf('=', StringComparison.Ordinal);
            if (idx <= 0) continue;
            var k = line[..idx].Trim();
            var v = line[(idx + 1)..].Trim();
            switch (k)
            {
                case "UPTIME":
                    var tok = v.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var up))
                    {
                        uptimeSeconds = up;
                    }

                    break;
                case "BOOT_COMPLETED":
                    bootCompleted = string.IsNullOrWhiteSpace(v) ? "0" : v;
                    break;
                case "DEV_BOOTCOMPLETE":
                    devBootComplete = string.IsNullOrWhiteSpace(v) ? "0" : v;
                    break;
                case "BOOT_REASON":
                    bootReason = string.IsNullOrWhiteSpace(v) ? "—" : v;
                    break;
            }
        }

        var (deferredStatus, deferredList) = ParseDeferredSection(deferredText);
        var abnormalServices = ParseInitServices(svcText, previousRestartCounts);
        var (pstoreStatus, pstoreFiles) = ParsePstoreSection(pstoreText);
        var (dmesgStatus, timeRange, probeErrors) = ParseDmesgHighlights(dmesgText);

        var mode = env switch
        {
            { SupportsDmesgFollow: true } => KernelLogFollowMode.DmesgFollow,
            { CanReadDevKmsg: true } => KernelLogFollowMode.DevKmsg,
            _ => dmesgStatus == DriverFieldStatus.Available ? KernelLogFollowMode.DmesgFollow : KernelLogFollowMode.SnapshotOnly,
        };

        return new KernelBootSummary(
            Meta: meta,
            UptimeSeconds: uptimeSeconds,
            BootCompleted: bootCompleted,
            DevBootComplete: devBootComplete,
            BootReason: bootReason,
            DeferredStatus: deferredStatus,
            DeferredDevices: deferredList,
            AbnormalServices: abnormalServices,
            PstoreStatus: pstoreStatus,
            PstoreEntries: pstoreFiles,
            DmesgStatus: dmesgStatus,
            DmesgTimeRange: timeRange,
            ProbeErrorLines: probeErrors,
            RecommendedFollowMode: mode,
            RawOutput: rawOutput ?? string.Empty);
    }

    /// <summary>
    /// 将 /dev/kmsg 原始行转换为可读的 dmesg 风格时间戳行；若为续行（以空格开头附属元数据）返回 null 忽略。
    /// </summary>
    public static (string? FormattedLine, ulong? SequenceNumber) FormatDevKmsgLine(string rawLine)
    {
        if (string.IsNullOrEmpty(rawLine) || rawLine[0] == ' ')
        {
            return (null, null);
        }

        var m = DevKmsgLineRegex().Match(rawLine);
        if (!m.Success)
        {
            return (rawLine, null);
        }

        _ = ulong.TryParse(m.Groups["seq"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq);
        _ = ulong.TryParse(m.Groups["usec"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var usec);
        _ = int.TryParse(m.Groups["prio"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prio);

        var level = (prio & 0x7) switch
        {
            0 => "EMERG",
            1 => "ALERT",
            2 => "CRIT",
            3 => "ERR",
            4 => "WARN",
            5 => "NOTICE",
            6 => "INFO",
            _ => "DBG",
        };
        var seconds = usec / 1_000_000.0;
        var msg = DecodeKmsgEscapes(m.Groups["msg"].Value);
        return (string.Create(CultureInfo.InvariantCulture, $"[{seconds,12:0.000000}] <{level}> {msg}"), seq);
    }

    internal static Dictionary<string, string> SplitMarkedSections(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return map;

        string? currentKey = null;
        var buf = new List<string>();

        foreach (var line in SplitLines(raw))
        {
            if (line.StartsWith("<<<TE:", StringComparison.Ordinal) && line.EndsWith(">>>", StringComparison.Ordinal))
            {
                if (currentKey is not null)
                {
                    map[currentKey] = string.Join('\n', buf);
                }

                currentKey = line["<<<TE:".Length..^3].Trim();
                buf.Clear();
                continue;
            }

            if (currentKey is not null)
            {
                buf.Add(line);
            }
        }

        if (currentKey is not null)
        {
            map[currentKey] = string.Join('\n', buf);
        }

        return map;
    }

    internal static IEnumerable<string> SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    internal static DriverFieldStatus ClassifyShellReadStatus(string text)
    {
        var trimmed = text.Trim();
        if (trimmed == "__DENIED__"
            || trimmed.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("inaccessible", StringComparison.OrdinalIgnoreCase))
        {
            return DriverFieldStatus.PermissionDenied;
        }

        if (trimmed.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase)
            || trimmed == "__NOT_FOUND__")
        {
            return DriverFieldStatus.NotProvided;
        }

        return trimmed.Length == 0 || trimmed == "__EMPTY__"
            ? DriverFieldStatus.Empty
            : DriverFieldStatus.Available;
    }

    private static (DriverFieldStatus Status, IReadOnlyList<string> Items) ParseDeferredSection(string text)
    {
        var status = ClassifyShellReadStatus(text);
        if (status != DriverFieldStatus.Available)
        {
            return (status, []);
        }

        var items = SplitLines(text)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("__", StringComparison.Ordinal))
            .ToList();
        return items.Count == 0 ? (DriverFieldStatus.Empty, []) : (DriverFieldStatus.Available, items);
    }

    private static IReadOnlyList<InitServiceEntry> ParseInitServices(
        string text,
        IReadOnlyDictionary<string, int>? previousRestartCounts)
    {
        var result = new List<InitServiceEntry>();
        foreach (var line in SplitLines(text))
        {
            var m = InitSvcPropRegex().Match(line.Trim());
            if (!m.Success) continue;
            var name = m.Groups["name"].Value;
            var state = m.Groups["state"].Value;
            if (state.Equals("restarting", StringComparison.OrdinalIgnoreCase))
            {
                var prev = previousRestartCounts is not null && previousRestartCounts.TryGetValue(name, out var c) ? c : 0;
                result.Add(new InitServiceEntry(name, state, prev + 1));
            }
        }

        return result.OrderByDescending(x => x.RestartObservedCount).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
    }

    private static (DriverFieldStatus Status, IReadOnlyList<string> Entries) ParsePstoreSection(string text)
    {
        var status = ClassifyShellReadStatus(text);
        if (status != DriverFieldStatus.Available)
        {
            return (status, []);
        }

        var items = SplitLines(text)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("total ", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return items.Count == 0 ? (DriverFieldStatus.Empty, []) : (DriverFieldStatus.Available, items);
    }

    private static (DriverFieldStatus Status, string TimeRange, IReadOnlyList<string> Errors) ParseDmesgHighlights(string text)
    {
        var status = ClassifyShellReadStatus(text);
        if (status != DriverFieldStatus.Available)
        {
            var hint = status == DriverFieldStatus.PermissionDenied ? "无权限读取 dmesg（需 root）" : "无内核缓冲数据";
            return (status, hint, []);
        }

        string? firstTs = null;
        string? lastTs = null;
        var errors = new List<string>();

        foreach (var line in SplitLines(text))
        {
            if (DmesgTimestampRegex().Match(line) is { Success: true } tm)
            {
                var sec = tm.Groups["sec"].Value;
                firstTs ??= sec;
                lastTs = sec;
            }

            if (errors.Count < 200 && ProbeErrorRegex().IsMatch(line))
            {
                errors.Add(line.Trim());
            }
        }

        var range = firstTs is not null && lastTs is not null
            ? $"[{firstTs}s .. {lastTs}s]"
            : "已读取（无标准时间戳）";
        return (DriverFieldStatus.Available, range, errors);
    }

    private static string NormalizeSeLinux(string raw)
    {
        if (raw.Contains("Enforcing", StringComparison.OrdinalIgnoreCase)) return "Enforcing";
        if (raw.Contains("Permissive", StringComparison.OrdinalIgnoreCase)) return "Permissive";
        if (raw.Contains("Disabled", StringComparison.OrdinalIgnoreCase)) return "Disabled";
        return string.IsNullOrWhiteSpace(raw) ? "unknown" : raw.Trim();
    }

    private static string DecodeKmsgEscapes(string msg) =>
        msg.Replace("\\x0a", " ", StringComparison.OrdinalIgnoreCase)
           .Replace("\\x09", "\t", StringComparison.OrdinalIgnoreCase);
}
