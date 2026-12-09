using System.Globalization;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Parsing;

/// <summary>
/// 整机采样：一条 adb shell 读出 CPU 时间、内存、电池、温度、频率与 PSI，各段以 <c>@@名称</c> 行分隔。
/// 读不到的段（权限不足、老版本没有）留空，不影响其它段。
/// </summary>
public static partial class DeviceSnapshotParser
{
    /// <summary>设备端执行的脚本。sed 只保留 thermalservice 的热状态和温度两段，避免整份输出过 adb。</summary>
    public const string Script =
        "echo @@T; date +%s; " +
        "echo @@STAT; head -1 /proc/stat; " +
        "echo @@MEM; grep -E '^(MemTotal|MemAvailable):' /proc/meminfo; " +
        "echo @@BAT; dumpsys battery | grep -E '^ +(level|scale|temperature|status|AC powered|USB powered|Wireless powered|Dock powered):'; " +
        "echo @@THERM; dumpsys thermalservice 2>/dev/null | sed -n '/^Thermal Status/p;/^Cached temperatures/,/^Current cooling devices/p'; " +
        "echo @@FREQ; for p in /sys/devices/system/cpu/cpufreq/policy*; do echo ${p##*/} $(cat $p/scaling_cur_freq $p/scaling_max_freq $p/cpuinfo_max_freq 2>/dev/null); done; " +
        "echo @@PSI; for f in cpu memory io; do echo $f $(head -1 /proc/pressure/$f 2>/dev/null); done";

    [GeneratedRegex(@"^\s*Temperature\{mValue=(?<v>-?[\d.]+), mType=(?<t>-?\d+), mName=(?<n>[^,}]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TemperatureRegex();

    [GeneratedRegex(@"avg10=(?<v>[\d.]+)", RegexOptions.CultureInvariant)]
    private static partial Regex Avg10Regex();

    // Android Temperature 类型：0 CPU、1 GPU、2 电池、3 机身（skin）。
    private const int TypeCpu = 0;
    private const int TypeGpu = 1;
    private const int TypeBattery = 2;
    private const int TypeSkin = 3;

    public static DeviceMetricSnapshot Parse(string? output)
    {
        var sections = SplitSections(output);
        var epoch = sections.TryGetValue("T", out var t) && long.TryParse(t.FirstOrDefault()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var e) ? e : (long?)null;
        var cpu = ParseCpuTimes(sections.GetValueOrDefault("STAT"));
        var (memTotal, memAvailable) = ParseMem(sections.GetValueOrDefault("MEM"));
        var battery = ParseBattery(sections.GetValueOrDefault("BAT"));
        var thermal = ParseThermal(sections.GetValueOrDefault("THERM"));
        var freqs = ParseFreqs(sections.GetValueOrDefault("FREQ"));
        var psi = ParsePsi(sections.GetValueOrDefault("PSI"));
        return new DeviceMetricSnapshot(
            epoch,
            cpu,
            memTotal,
            memAvailable,
            battery.Level,
            // 电池服务里没有温度时，用温控服务的电池温度。
            battery.TempC ?? thermal.Battery,
            battery.Plugged,
            thermal.Status,
            thermal.Skin,
            thermal.Cpu,
            thermal.Gpu,
            freqs,
            psi);
    }

    private static Dictionary<string, List<string>> SplitSections(string? output)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                current = [];
                sections[line[2..].Trim()] = current;
                continue;
            }

            current?.Add(line);
        }

        return sections;
    }

    /// <summary>首行 <c>cpu user nice system idle iowait irq softirq steal …</c>；总量取前 8 项（guest 已含在 user 里）。</summary>
    public static CpuTimes? ParseCpuTimes(IEnumerable<string>? lines)
    {
        var line = lines?.FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
        if (line is null)
        {
            return null;
        }

        var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ? x : 0)
            .ToList();
        if (values.Count < 4)
        {
            return null;
        }

        var total = values.Take(8).Sum();
        var idle = values[3] + (values.Count > 4 ? values[4] : 0);
        return new CpuTimes(total, idle);
    }

    private static (long? Total, long? Available) ParseMem(IEnumerable<string>? lines)
    {
        long? total = null, available = null;
        foreach (var line in lines ?? [])
        {
            var parts = line.Split(':', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            var value = TopOutputParser.ParseSizeKb(parts[1].Replace("kB", string.Empty, StringComparison.Ordinal).Trim());
            switch (parts[0].Trim())
            {
                case "MemTotal": total = value; break;
                case "MemAvailable": available = value; break;
            }
        }

        return (total, available);
    }

    private static (int? Level, double? TempC, bool? Plugged) ParseBattery(IEnumerable<string>? lines)
    {
        int? level = null, scale = null, status = null;
        double? temp = null;
        bool? plugged = null;
        foreach (var line in lines ?? [])
        {
            var parts = line.Split(':', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            var key = parts[0].Trim();
            var value = parts[1].Trim();
            if (key.EndsWith(" powered", StringComparison.Ordinal))
            {
                if (bool.TryParse(value, out var p))
                {
                    plugged = (plugged ?? false) || p;
                }

                continue;
            }

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            {
                continue;
            }

            switch (key)
            {
                case "level": level ??= n; break;
                case "scale": scale ??= n; break;
                // 单位是 0.1 °C。
                case "temperature": temp ??= n / 10.0; break;
                case "status": status ??= n; break;
            }
        }

        if (level is { } l && scale is > 0 and not 100)
        {
            level = (int)Math.Round(l * 100.0 / scale.Value);
        }

        // status 2 = 充电中、5 = 已充满，都说明接着电源。
        if (status is 2 or 5)
        {
            plugged = true;
        }

        return (level, temp, plugged);
    }

    private static (int? Status, double? Battery, double? Skin, double? Cpu, double? Gpu) ParseThermal(IEnumerable<string>? lines)
    {
        int? status = null;
        var cached = new List<(int Type, double Value)>();
        var hal = new List<(int Type, double Value)>();
        List<(int Type, double Value)>? target = null;
        foreach (var line in lines ?? [])
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Thermal Status:", StringComparison.Ordinal))
            {
                if (int.TryParse(trimmed["Thermal Status:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
                {
                    status = s;
                }

                continue;
            }

            if (trimmed.StartsWith("Cached temperatures", StringComparison.Ordinal))
            {
                target = cached;
                continue;
            }

            if (trimmed.StartsWith("Current temperatures from HAL", StringComparison.Ordinal))
            {
                target = hal;
                continue;
            }

            if (trimmed.StartsWith("Current cooling devices", StringComparison.Ordinal))
            {
                target = null;
                continue;
            }

            if (target is not null && TemperatureRegex().Match(line) is { Success: true } m
                && double.TryParse(m.Groups["v"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                && int.TryParse(m.Groups["t"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var type)
                && !double.IsNaN(v))
            {
                target.Add((type, v));
            }
        }

        // HAL 当前值更新更及时；没有时用缓存值。
        var temps = hal.Count > 0 ? hal : cached;
        double? Max(int type) => temps.Where(x => x.Type == type).Select(x => (double?)x.Value).Max();
        return (status, Max(TypeBattery), Max(TypeSkin), Max(TypeCpu), Max(TypeGpu));
    }

    private static IReadOnlyList<CpuPolicyFreq> ParseFreqs(IEnumerable<string>? lines)
    {
        var list = new List<CpuPolicyFreq>();
        foreach (var line in lines ?? [])
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4 || !parts[0].StartsWith("policy", StringComparison.Ordinal))
            {
                continue;
            }

            if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cur)
                && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var max)
                && long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hw))
            {
                list.Add(new CpuPolicyFreq(parts[0], cur, max, hw));
            }
        }

        return list;
    }

    private static PsiReading? ParsePsi(IEnumerable<string>? lines)
    {
        double? cpu = null, memory = null, io = null;
        foreach (var line in lines ?? [])
        {
            if (Avg10Regex().Match(line) is not { Success: true } m
                || !double.TryParse(m.Groups["v"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                continue;
            }

            if (line.StartsWith("cpu ", StringComparison.Ordinal)) cpu = v;
            else if (line.StartsWith("memory ", StringComparison.Ordinal)) memory = v;
            else if (line.StartsWith("io ", StringComparison.Ordinal)) io = v;
        }

        return cpu is null && memory is null && io is null ? null : new PsiReading(cpu, memory, io);
    }
}

/// <summary>dumpsys gfxinfo &lt;包名&gt; 的帧统计（只取第一个进程）。</summary>
public static partial class GfxInfoParser
{
    [GeneratedRegex(@"\*\* Graphics info for pid (?<pid>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderRegex();

    [GeneratedRegex(@"(?<ms>\d+)ms=(?<n>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex BucketRegex();

    public static GfxStats? Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        int? pid = null;
        long? total = null;
        long janky = 0, missedVsync = 0, highInput = 0, slowUi = 0, slowBitmap = 0, slowDraw = 0, deadline = 0;
        var histogram = new Dictionary<int, long>();
        var started = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (HeaderRegex().Match(line) is { Success: true } h)
            {
                // 只统计第一个进程；遇到第二个进程的段落就停止。
                if (started)
                {
                    break;
                }

                started = true;
                pid = int.Parse(h.Groups["pid"].Value, CultureInfo.InvariantCulture);
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon];
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "Total frames rendered": total = FirstNumber(value); break;
                case "Janky frames": janky = FirstNumber(value); break;
                case "Number Missed Vsync": missedVsync = FirstNumber(value); break;
                case "Number High input latency": highInput = FirstNumber(value); break;
                case "Number Slow UI thread": slowUi = FirstNumber(value); break;
                case "Number Slow bitmap uploads": slowBitmap = FirstNumber(value); break;
                case "Number Slow issue draw commands": slowDraw = FirstNumber(value); break;
                case "Number Frame deadline missed": deadline = FirstNumber(value); break;
                case "HISTOGRAM":
                    foreach (Match b in BucketRegex().Matches(value))
                    {
                        var n = long.Parse(b.Groups["n"].Value, CultureInfo.InvariantCulture);
                        if (n > 0)
                        {
                            histogram[int.Parse(b.Groups["ms"].Value, CultureInfo.InvariantCulture)] = n;
                        }
                    }

                    break;
            }
        }

        return total is null ? null : new GfxStats(pid, total.Value, janky, histogram, missedVsync, highInput, slowUi, slowBitmap, slowDraw, deadline);
    }

    private static long FirstNumber(string text)
    {
        var digits = new string(text.TakeWhile(char.IsDigit).ToArray());
        return long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }
}

/// <summary>dumpsys dropbox：列表与带正文的记录（正文先在设备端用 grep 只留时间行和进程行）。</summary>
public static partial class DropBoxParser
{
    /// <summary>崩溃、ANR、Native 崩溃、看门狗、系统重启、低内存等与稳定性相关的标签。</summary>
    public static readonly IReadOnlySet<string> StabilityTags = new HashSet<string>(StringComparer.Ordinal)
    {
        "data_app_crash", "system_app_crash", "system_server_crash",
        "data_app_anr", "system_app_anr", "system_server_anr",
        "data_app_native_crash", "system_app_native_crash", "system_server_native_crash",
        "SYSTEM_TOMBSTONE", "system_server_watchdog", "SYSTEM_RESTART", "system_server_lowmem",
        "SYSTEM_FSCK", "SYSTEM_LAST_KMSG", "SYSTEM_RECOVERY_LOG",
    };

    /// <summary>值得再读正文提取进程名的标签。</summary>
    public static readonly IReadOnlySet<string> DetailTags = new HashSet<string>(StringComparer.Ordinal)
    {
        "data_app_crash", "system_app_crash", "system_server_crash",
        "data_app_anr", "system_app_anr", "system_server_anr",
        "data_app_native_crash", "system_app_native_crash", "system_server_native_crash",
        "SYSTEM_TOMBSTONE",
    };

    [GeneratedRegex(@"^(?<t>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) (?<tag>\S+) \(", RegexOptions.CultureInvariant)]
    private static partial Regex EntryRegex();

    [GeneratedRegex(@">>> (?<p>.+?) <<<", RegexOptions.CultureInvariant)]
    private static partial Regex TombstoneProcessRegex();

    /// <summary>在设备端过滤正文的命令：只保留记录头、Process: / Cmdline: 和 tombstone 的 “&gt;&gt;&gt; 进程 &lt;&lt;&lt;” 行。</summary>
    public static string DetailCommand(string tag) =>
        $"dumpsys dropbox --print {tag} | grep -E '^([0-9]{{4}}-[0-9]{{2}}-[0-9]{{2}} [0-9:]{{8}} |Process: |Cmdline: |pid: .*>>> )' | tail -n 400";

    public static IReadOnlyList<DropBoxEntry> ParseList(string? output)
    {
        var list = new List<DropBoxEntry>();
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            if (TryParseHeader(raw.TrimEnd('\r'), out var entry))
            {
                list.Add(entry);
            }
        }

        return list;
    }

    /// <summary>解析 <see cref="DetailCommand"/> 的输出：每条记录取第一行进程信息。</summary>
    public static IReadOnlyList<DropBoxEntry> ParseDetails(string? output)
    {
        var list = new List<DropBoxEntry>();
        DropBoxEntry? current = null;
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (TryParseHeader(line, out var entry))
            {
                if (current is not null)
                {
                    list.Add(current);
                }

                current = entry;
                continue;
            }

            if (current is null || current.Process is not null)
            {
                continue;
            }

            string? process = null;
            if (line.StartsWith("Process: ", StringComparison.Ordinal))
            {
                process = line["Process: ".Length..].Trim();
            }
            else if (line.StartsWith("Cmdline: ", StringComparison.Ordinal))
            {
                process = line["Cmdline: ".Length..].Trim();
            }
            else if (TombstoneProcessRegex().Match(line) is { Success: true } m)
            {
                process = m.Groups["p"].Value.Trim();
            }

            if (!string.IsNullOrEmpty(process))
            {
                current = current with { Process = process };
            }
        }

        if (current is not null)
        {
            list.Add(current);
        }

        return list;
    }

    private static bool TryParseHeader(string line, out DropBoxEntry entry)
    {
        entry = null!;
        if (EntryRegex().Match(line) is not { Success: true } m
            || !DateTime.TryParseExact(m.Groups["t"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return false;
        }

        entry = new DropBoxEntry(time, m.Groups["tag"].Value);
        return true;
    }
}
