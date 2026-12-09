using System.Globalization;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Parsing;

/// <summary>
/// 解析 top 输出（toybox：<c>top -b -n N -o PID,USER,%CPU,RES,NAME</c>；旧版 Android：<c>top -n N</c>）。
/// 按表头定位列，兼容排序列的方括号标记（如 <c>[%CPU]</c>、<c>RES[NAME]</c>）。
/// </summary>
public static partial class TopOutputParser
{
    [GeneratedRegex(@"(?<v>\d+(?:\.\d+)?)%(?<k>cpu|user|sys|idle)\b", RegexOptions.CultureInvariant)]
    private static partial Regex SummaryRegex();

    /// <summary>按帧解析；每遇到一行表头开始一帧，空帧被丢弃。</summary>
    public static IReadOnlyList<TopFrame> ParseFrames(string? output)
    {
        var frames = new List<TopFrame>();
        double? capacity = null, user = null, sys = null, idle = null;
        Columns? columns = null;
        List<TopProcessSample>? current = null;

        void Flush()
        {
            if (current is { Count: > 0 })
            {
                frames.Add(new TopFrame(capacity, user, sys, idle, current));
            }

            current = null;
        }

        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.Contains("%cpu", StringComparison.Ordinal))
            {
                Flush();
                capacity = user = sys = idle = null;
                foreach (Match m in SummaryRegex().Matches(trimmed))
                {
                    var value = double.Parse(m.Groups["v"].Value, CultureInfo.InvariantCulture);
                    switch (m.Groups["k"].Value)
                    {
                        case "cpu": capacity = value; break;
                        case "user": user = value; break;
                        case "sys": sys = value; break;
                        case "idle": idle = value; break;
                    }
                }

                continue;
            }

            if (Columns.TryParse(trimmed) is { } header)
            {
                Flush();
                columns = header;
                current = [];
                continue;
            }

            if (columns is null || current is null)
            {
                continue;
            }

            if (columns.ParseRow(trimmed) is { } sample)
            {
                current.Add(sample);
            }
        }

        Flush();
        return frames;
    }

    /// <summary>KB 数；支持 K/M/G/T 后缀，无后缀视为 KB。</summary>
    public static long? ParseSizeKb(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var t = text.Trim();
        var factor = 1.0;
        switch (char.ToUpperInvariant(t[^1]))
        {
            case 'K': factor = 1; t = t[..^1]; break;
            case 'M': factor = 1024; t = t[..^1]; break;
            case 'G': factor = 1024 * 1024; t = t[..^1]; break;
            case 'T': factor = 1024d * 1024 * 1024; t = t[..^1]; break;
        }

        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? (long)Math.Round(v * factor)
            : null;
    }

    private sealed class Columns
    {
        private int _pid = -1, _user = -1, _cpu = -1, _res = -1, _name = -1, _pcy = -1, _count;

        public static Columns? TryParse(string line)
        {
            var tokens = line.Replace('[', ' ').Replace(']', ' ')
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (Array.IndexOf(tokens, "PID") < 0)
            {
                return null;
            }

            var c = new Columns { _count = tokens.Length };
            for (var i = 0; i < tokens.Length; i++)
            {
                switch (tokens[i].ToUpperInvariant())
                {
                    case "PID": c._pid = i; break;
                    case "USER" or "UID": c._user = i; break;
                    case "%CPU" or "CPU%" or "CPU": c._cpu = i; break;
                    case "RES" or "RSS": c._res = i; break;
                    case "NAME" or "ARGS" or "CMD" or "COMMAND": c._name = i; break;
                    case "PCY": c._pcy = i; break;
                }
            }

            return c._pid >= 0 && c._cpu >= 0 && c._name >= 0 ? c : null;
        }

        public TopProcessSample? ParseRow(string line)
        {
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
            {
                return null;
            }

            // 旧版 top 的 PCY 列对部分进程为空：PCY 之后的列按从右往左对齐。
            var shift = _pcy >= 0 ? tokens.Length - _count : 0;
            int At(int column) => _pcy >= 0 && column > _pcy ? column + shift : column;

            string? Get(int column)
            {
                if (column < 0)
                {
                    return null;
                }

                var index = At(column);
                return index >= 0 && index < tokens.Length ? tokens[index] : null;
            }

            if (!int.TryParse(Get(_pid), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            {
                return null;
            }

            var cpuText = Get(_cpu)?.TrimEnd('%');
            if (!double.TryParse(cpuText, NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu))
            {
                return null;
            }

            var nameIndex = At(_name);
            if (nameIndex >= tokens.Length || nameIndex < 0)
            {
                return null;
            }

            var name = _name == _count - 1 ? string.Join(' ', tokens[nameIndex..]) : tokens[nameIndex];
            return new TopProcessSample(pid, Get(_user) ?? string.Empty, cpu, ParseSizeKb(Get(_res)), name);
        }
    }
}

/// <summary>解析 <c>dumpsys cpuinfo</c>：进程级用户态 / 内核态拆分与缺页次数（缩进更深的线程行忽略）。</summary>
public static partial class CpuInfoDumpParser
{
    [GeneratedRegex(@"^(?<indent>\s*)[+-]?(?<total>\d+(?:\.\d+)?)% (?<pid>\d+)/(?<name>.+?): (?<user>\d+(?:\.\d+)?)% user \+ (?<kernel>\d+(?:\.\d+)?)% kernel(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessRegex();

    [GeneratedRegex(@"^\s*(?<total>\d+(?:\.\d+)?)% TOTAL: (?<user>\d+(?:\.\d+)?)% user \+ (?<kernel>\d+(?:\.\d+)?)% kernel(?: \+ (?<io>\d+(?:\.\d+)?)% iowait)?", RegexOptions.CultureInvariant)]
    private static partial Regex TotalRegex();

    [GeneratedRegex(@"(?<n>\d+) minor", RegexOptions.CultureInvariant)]
    private static partial Regex MinorRegex();

    [GeneratedRegex(@"(?<n>\d+) major", RegexOptions.CultureInvariant)]
    private static partial Regex MajorRegex();

    public static CpuInfoDump Parse(string? output)
    {
        string? load = null;
        double? total = null, totalUser = null, totalKernel = null, io = null;
        var rows = new List<(int Indent, CpuInfoProcess Process)>();
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Load:", StringComparison.Ordinal))
            {
                load ??= line["Load:".Length..].Trim();
                continue;
            }

            if (total is null && TotalRegex().Match(line) is { Success: true } t)
            {
                total = D(t.Groups["total"].Value);
                totalUser = D(t.Groups["user"].Value);
                totalKernel = D(t.Groups["kernel"].Value);
                io = t.Groups["io"].Success ? D(t.Groups["io"].Value) : null;
                continue;
            }

            var m = ProcessRegex().Match(line);
            if (!m.Success)
            {
                continue;
            }

            var rest = m.Groups["rest"].Value;
            var minor = MinorRegex().Match(rest);
            var major = MajorRegex().Match(rest);
            // 新出现 / 已退出的进程写作 " +0% …"，符号占一格缩进：按数字起始列判断层级。
            rows.Add((m.Groups["total"].Index, new CpuInfoProcess(
                int.Parse(m.Groups["pid"].Value, CultureInfo.InvariantCulture),
                m.Groups["name"].Value,
                D(m.Groups["total"].Value),
                D(m.Groups["user"].Value),
                D(m.Groups["kernel"].Value),
                minor.Success ? long.Parse(minor.Groups["n"].Value, CultureInfo.InvariantCulture) : 0,
                major.Success ? long.Parse(major.Groups["n"].Value, CultureInfo.InvariantCulture) : 0)));
        }

        var processes = new List<CpuInfoProcess>();
        if (rows.Count > 0)
        {
            var indent = rows.Min(r => r.Indent);
            var seen = new HashSet<int>();
            foreach (var (rowIndent, process) in rows)
            {
                if (rowIndent == indent && seen.Add(process.Pid))
                {
                    processes.Add(process);
                }
            }
        }

        return new CpuInfoDump(load, total, totalUser, totalKernel, io, processes);
    }

    private static double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);
}

/// <summary>解析 <c>dumpsys meminfo</c>（总览）与 <c>dumpsys meminfo &lt;pid&gt;</c>（单进程 App Summary）。</summary>
public static partial class MemInfoDumpParser
{
    [GeneratedRegex(@"^\s*(?<kb>[\d,]+)\s*(?:K|kB): (?<name>.+?) \(pid (?<pid>\d+)(?<act>\s*/\s*activities)?\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessLineRegex();

    [GeneratedRegex(@"^\s*[\d,]+\s*(?:K|kB): (?<group>[^()]+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex GroupLineRegex();

    [GeneratedRegex(@"^\s*(?<k>Total RAM|Free RAM|Used RAM):\s*(?<v>[\d,]+)\s*(?:K|kB)", RegexOptions.CultureInvariant)]
    private static partial Regex RamRegex();

    [GeneratedRegex(@"\*\* MEMINFO in pid (?<pid>\d+) \[(?<name>[^\]]+)\] \*\*", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderRegex();

    [GeneratedRegex(@"^\s*(?<k>Java Heap|Native Heap|Code|Stack|Graphics|Private Other|System):\s+(?<v>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex SummaryRowRegex();

    [GeneratedRegex(@"TOTAL(?: PSS)?:\s+(?<v>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex SummaryTotalRegex();

    [GeneratedRegex(@"TOTAL SWAP(?: PSS| \(KB\))?:\s+(?<v>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex SwapRegex();

    [GeneratedRegex(@"^\s*TOTAL\s+(?<v>\d+)\s", RegexOptions.CultureInvariant)]
    private static partial Regex TableTotalRegex();

    [GeneratedRegex(@"\bActivities:\s+(?<v>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ActivitiesRegex();

    [GeneratedRegex(@"\bViews:\s+(?<v>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ViewsRegex();

    [GeneratedRegex(@"Bitmap \(malloced\):\s+\d+\s+(?<v>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex BitmapRegex();

    /// <summary>总览：优先 “Total PSS by process”，没有时（部分新版本只给 RSS）退回 RSS。</summary>
    public static MemInfoSummary ParseSummary(string? output)
    {
        var lines = (output ?? string.Empty).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var isRss = false;
        var processes = ReadProcessSection(lines, "Total PSS by process");
        if (processes.Count == 0)
        {
            processes = ReadProcessSection(lines, "Total RSS by process");
            isRss = processes.Count > 0;
        }

        var groups = ReadOomGroups(lines, isRss ? "Total RSS by OOM adjustment" : "Total PSS by OOM adjustment");
        long? total = null, free = null, used = null;
        foreach (var line in lines)
        {
            var m = RamRegex().Match(line);
            if (!m.Success)
            {
                continue;
            }

            var v = ParseKb(m.Groups["v"].Value);
            switch (m.Groups["k"].Value)
            {
                case "Total RAM": total ??= v; break;
                case "Free RAM": free ??= v; break;
                case "Used RAM": used ??= v; break;
            }
        }

        return new MemInfoSummary(processes, groups, total, free, used, isRss);
    }

    /// <summary>单进程：App Summary 各类别（PSS）。没有可用数据（进程已退出、权限不足）时返回 null。</summary>
    public static AppMemoryBreakdown? ParseApp(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        int? pid = null;
        string? name = null;
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        long? total = null, swap = null, tableTotal = null, bitmap = null;
        int? activities = null, views = null;
        var inSummary = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (pid is null && HeaderRegex().Match(line) is { Success: true } h)
            {
                pid = int.Parse(h.Groups["pid"].Value, CultureInfo.InvariantCulture);
                name = h.Groups["name"].Value;
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed == "App Summary")
            {
                inSummary = true;
                continue;
            }

            if (inSummary)
            {
                if (SummaryRowRegex().Match(line) is { Success: true } row)
                {
                    values.TryAdd(row.Groups["k"].Value, long.Parse(row.Groups["v"].Value, CultureInfo.InvariantCulture));
                    continue;
                }

                if (total is null && SummaryTotalRegex().Match(line) is { Success: true } t)
                {
                    total = long.Parse(t.Groups["v"].Value, CultureInfo.InvariantCulture);
                    if (SwapRegex().Match(line) is { Success: true } s)
                    {
                        swap = long.Parse(s.Groups["v"].Value, CultureInfo.InvariantCulture);
                    }

                    inSummary = false;
                    continue;
                }
            }

            if (tableTotal is null && TableTotalRegex().Match(line) is { Success: true } tt)
            {
                tableTotal = long.Parse(tt.Groups["v"].Value, CultureInfo.InvariantCulture);
            }

            if (activities is null && ActivitiesRegex().Match(line) is { Success: true } a)
            {
                activities = int.Parse(a.Groups["v"].Value, CultureInfo.InvariantCulture);
            }

            if (views is null && ViewsRegex().Match(line) is { Success: true } v)
            {
                views = int.Parse(v.Groups["v"].Value, CultureInfo.InvariantCulture);
            }

            if (bitmap is null && BitmapRegex().Match(line) is { Success: true } b)
            {
                bitmap = long.Parse(b.Groups["v"].Value, CultureInfo.InvariantCulture);
            }
        }

        total ??= tableTotal;
        if (values.Count == 0 && total is null)
        {
            return null;
        }

        long V(string key) => values.TryGetValue(key, out var x) ? x : 0;
        return new AppMemoryBreakdown(
            pid,
            name,
            V("Java Heap"),
            V("Native Heap"),
            V("Code"),
            V("Stack"),
            V("Graphics"),
            V("Private Other"),
            V("System"),
            total ?? values.Values.Sum(),
            swap,
            activities,
            views,
            bitmap);
    }

    /// <summary>解析 <c>/proc/&lt;pid&gt;/status</c> 片段（每段以 <c>== pid</c> 开头）。</summary>
    public static IReadOnlyDictionary<int, ProcessStatusInfo> ParseStatusBlocks(string? output)
    {
        var result = new Dictionary<int, ProcessStatusInfo>();
        int? pid = null;
        int? threads = null;
        long? swap = null;

        void Flush()
        {
            if (pid is { } p && (threads is not null || swap is not null))
            {
                result[p] = new ProcessStatusInfo(p, threads, swap);
            }
        }

        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("== ", StringComparison.Ordinal))
            {
                Flush();
                pid = int.TryParse(line[3..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
                threads = null;
                swap = null;
                continue;
            }

            if (line.StartsWith("Threads:", StringComparison.Ordinal)
                && int.TryParse(line["Threads:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
            {
                threads = t;
            }
            else if (line.StartsWith("VmSwap:", StringComparison.Ordinal))
            {
                var text = line["VmSwap:".Length..].Replace("kB", string.Empty, StringComparison.Ordinal).Trim();
                swap = long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;
            }
        }

        Flush();
        return result;
    }

    private static List<MemInfoProcess> ReadProcessSection(string[] lines, string title)
    {
        var list = new List<MemInfoProcess>();
        var start = Array.FindIndex(lines, l => l.Trim().StartsWith(title, StringComparison.Ordinal));
        if (start < 0)
        {
            return list;
        }

        var seen = new HashSet<int>();
        for (var i = start + 1; i < lines.Length; i++)
        {
            var m = ProcessLineRegex().Match(lines[i]);
            if (!m.Success)
            {
                if (list.Count > 0 || lines[i].Trim().Length > 0)
                {
                    break;
                }

                continue;
            }

            var pid = int.Parse(m.Groups["pid"].Value, CultureInfo.InvariantCulture);
            if (seen.Add(pid))
            {
                list.Add(new MemInfoProcess(pid, m.Groups["name"].Value, ParseKb(m.Groups["kb"].Value), m.Groups["act"].Success));
            }
        }

        return list;
    }

    private static Dictionary<int, string> ReadOomGroups(string[] lines, string title)
    {
        var map = new Dictionary<int, string>();
        // 部分 ROM 会连续打印两次标题，取最后一个标题之后的内容。
        var start = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().StartsWith(title, StringComparison.Ordinal))
            {
                start = i;
            }
            else if (start >= 0 && lines[i].Trim().Length > 0)
            {
                break;
            }
        }

        if (start < 0)
        {
            return map;
        }

        string? group = null;
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0)
            {
                break;
            }

            if (ProcessLineRegex().Match(line) is { Success: true } p)
            {
                if (group is not null)
                {
                    map.TryAdd(int.Parse(p.Groups["pid"].Value, CultureInfo.InvariantCulture), group);
                }

                continue;
            }

            if (GroupLineRegex().Match(line) is { Success: true } g)
            {
                group = g.Groups["group"].Value;
            }
        }

        return map;
    }

    private static long ParseKb(string text) =>
        long.Parse(text.Replace(",", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
}
