using System.Globalization;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Drivers;

/// <summary>
/// 容错解析 <c>dumpsys sensorservice</c>：
/// 支持段落重排、单行/多行 Sensor List、设备层采样周期、Recent Sensor events（含 [value masked]）、
/// Active sensors + Connection Number 客户端详情，以及 Previous Registrations 注册/注销历史。
/// </summary>
public static partial class SensorServiceParser
{
    // 0x000000ac) active-count = 1; sampling_period(ms) = {1.0}, selected = 1.00 ms; ...
    [GeneratedRegex(@"^(?<handle>0x[0-9a-fA-F]+)\)\s*active-count\s*=\s*\d+;\s*sampling_period\(ms\)\s*=\s*\{[^}]*\},\s*selected\s*=\s*(?<sel>[0-9.]+)\s*ms", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceActivePeriodRegex();

    // 0x0000000b) sc7a20 Accelerometer Non-wakeup | SLCompany | ver: 2 | type: android.sensor.accelerometer(1) | perm: n/a | flags: 0x00000000
    [GeneratedRegex(@"^(?<handle>0x[0-9a-fA-F]+)\)\s*(?<name>[^|]+)\|\s*(?<vendor>[^|]*)\|\s*ver:\s*[^|]*\|\s*type:\s*(?<stype>[^(]*)\((?<tnum>\d+)\)\s*\|\s*perm:\s*(?<perm>[^|]*)", RegexOptions.CultureInvariant)]
    private static partial Regex SensorListPrimaryRegex();

    // Recent event header: lit_up  Wakeup: last 3 events
    [GeneratedRegex(@"^(?<name>.+?):\s*last\s+(?<cnt>\d+)\s+events\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex RecentEventHeaderRegex();

    // Sample line:  1 (ts=467692.051041749, wall=09:05:06.164) 20.00, 20.00, 20.00, ...
    [GeneratedRegex(@"^\s*(?<idx>\d+)\s*\(ts=(?<ts>[^,)]+)(?:,\s*wall=(?<wall>[^)]+))?\)\s*(?<vals>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex RecentSampleLineRegex();

    // Active sensors: sns_smd  Wakeup (handle=0x000000ac, connections=1)
    [GeneratedRegex(@"^\s*(?<name>.+?)\s*\(handle=(?<handle>0x[0-9a-fA-F]+),\s*connections=(?<conns>\d+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex ActiveSensorRegex();

    // Connection Number: 0
    [GeneratedRegex(@"^\s*Connection\s+Number:\s*(?<num>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionHeaderRegex();

    // Previous Registrations: 08:58:15 + 0x0000000b pid= 2165 uid= 1000 samplingPeriod=   40000us batchingPeriod=       0us result=OK (sensor, package): (sc7a20 Accelerometer Non-wakeup, com.android.server.AnyMotionDetector)
    [GeneratedRegex(@"^\s*(?<time>\d{2}:\d{2}:\d{2}(?:\.\d+)?)\s+(?<op>[+-])\s+(?<handle>0x[0-9a-fA-F]+)\s+pid=\s*(?<pid>\d+)\s+uid=\s*(?<uid>\d+)(?:\s+samplingPeriod=\s*(?<sp>\S+)\s*(?:us)?\s+batchingPeriod=\s*(?<bp>\S+)\s*(?:us)?)?.*?\(sensor,\s*package\):\s*\((?<sname>[^,]+),\s*(?<pkg>[^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex RegistrationLineRegex();

    [GeneratedRegex(@"Total\s+(?<total>\d+)\s+h/w\s+sensors", RegexOptions.CultureInvariant)]
    private static partial Regex TotalHwRegex();

    public static SensorServiceReport Parse(DriverCaptureMeta meta, string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            var st = KernelBootParser.ClassifyShellReadStatus(meta.StandardError);
            return new SensorServiceReport(meta, st == DriverFieldStatus.Available ? DriverFieldStatus.Empty : st,
                "—", 0, "—", "—", "—", [], [], [], [], string.Empty);
        }

        if (rawOutput.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) && !rawOutput.Contains("Sensor", StringComparison.OrdinalIgnoreCase))
        {
            return new SensorServiceReport(meta, DriverFieldStatus.PermissionDenied,
                "—", 0, "—", "—", "—", [], [], [], [], rawOutput);
        }

        var capturedAtHeader = "—";
        var totalHw = 0;
        var mode = "NORMAL";
        var privacy = "—";
        var wakeLock = "—";

        var deviceSelectedPeriod = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var activeByHandle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sensorDrafts = new List<MutableSensor>();
        var recentGroups = new List<MutableEventGroup>();
        var connections = new List<MutableConnection>();
        var registrations = new List<SensorRegistrationEntry>();

        var section = SectionKind.Header;
        MutableSensor? lastSensor = null;
        MutableEventGroup? currentEventGroup = null;
        MutableConnection? currentConn = null;

        foreach (var rawLine in KernelBootParser.SplitLines(rawOutput))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            // 顶层状态与段落切换识别
            if (trimmed.StartsWith("Captured at:", StringComparison.OrdinalIgnoreCase))
            {
                capturedAtHeader = trimmed["Captured at:".Length..].Trim();
                continue;
            }

            if (TotalHwRegex().Match(trimmed) is { Success: true } tm)
            {
                _ = int.TryParse(tm.Groups["total"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out totalHw);
                section = SectionKind.SensorDevice;
                continue;
            }

            if (trimmed.Equals("Sensor List:", StringComparison.OrdinalIgnoreCase))
            {
                section = SectionKind.SensorList;
                lastSensor = null;
                continue;
            }

            if (trimmed.Equals("Fusion States:", StringComparison.OrdinalIgnoreCase))
            {
                section = SectionKind.Fusion;
                lastSensor = null;
                continue;
            }

            if (trimmed.Equals("Recent Sensor events:", StringComparison.OrdinalIgnoreCase))
            {
                section = SectionKind.RecentEvents;
                currentEventGroup = null;
                continue;
            }

            if (trimmed.Equals("Active sensors:", StringComparison.OrdinalIgnoreCase))
            {
                section = SectionKind.ActiveSensors;
                continue;
            }

            if (trimmed.Equals("Previous Registrations:", StringComparison.OrdinalIgnoreCase))
            {
                section = SectionKind.Registrations;
                currentConn = null;
                continue;
            }

            if (trimmed.StartsWith("WakeLock Status:", StringComparison.OrdinalIgnoreCase))
            {
                wakeLock = trimmed["WakeLock Status:".Length..].Trim();
                continue;
            }

            if (trimmed.StartsWith("Mode :", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("Mode:", StringComparison.OrdinalIgnoreCase))
            {
                mode = trimmed[(trimmed.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
                continue;
            }

            if (trimmed.StartsWith("Sensor Privacy:", StringComparison.OrdinalIgnoreCase))
            {
                privacy = trimmed["Sensor Privacy:".Length..].Trim();
                continue;
            }

            if (ConnectionHeaderRegex().Match(trimmed) is { Success: true } chm)
            {
                section = SectionKind.Connections;
                var cnum = int.Parse(chm.Groups["num"].Value, CultureInfo.InvariantCulture);
                currentConn = new MutableConnection(cnum);
                connections.Add(currentConn);
                continue;
            }

            // 按当前所属段落解析具体内容
            switch (section)
            {
                case SectionKind.SensorDevice:
                    if (DeviceActivePeriodRegex().Match(trimmed) is { Success: true } dm)
                    {
                        deviceSelectedPeriod[NormalizeHandle(dm.Groups["handle"].Value)] = dm.Groups["sel"].Value + " ms";
                    }

                    break;

                case SectionKind.SensorList:
                    if (SensorListPrimaryRegex().Match(trimmed) is { Success: true } sm)
                    {
                        var handle = NormalizeHandle(sm.Groups["handle"].Value);
                        _ = int.TryParse(sm.Groups["tnum"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tnum);
                        lastSensor = new MutableSensor
                        {
                            Handle = handle,
                            Name = NormalizeSpaces(sm.Groups["name"].Value.Trim()),
                            RawNameKey = sm.Groups["name"].Value.Trim(),
                            Vendor = sm.Groups["vendor"].Value.Trim(),
                            StringType = string.IsNullOrWhiteSpace(sm.Groups["stype"].Value)
                                ? $"vendor_type_{tnum}"
                                : sm.Groups["stype"].Value.Trim(),
                            TypeNumber = tnum,
                            Permission = sm.Groups["perm"].Value.Trim(),
                            RawBlock = rawLine,
                        };
                        sensorDrafts.Add(lastSensor);
                    }
                    else if (lastSensor is not null && (rawLine.StartsWith('\t') || rawLine.StartsWith("  ", StringComparison.Ordinal)))
                    {
                        lastSensor.RawBlock += "\n" + rawLine;
                        ParseSensorDetailSecondLine(lastSensor, trimmed);
                    }

                    break;

                case SectionKind.RecentEvents:
                    if (!rawLine.StartsWith('\t') && !char.IsDigit(trimmed[0])
                        && RecentEventHeaderRegex().Match(trimmed) is { Success: true } rhm)
                    {
                        _ = int.TryParse(rhm.Groups["cnt"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cnt);
                        currentEventGroup = new MutableEventGroup(rhm.Groups["name"].Value.Trim(), cnt);
                        recentGroups.Add(currentEventGroup);
                    }
                    else if (currentEventGroup is not null)
                    {
                        if (trimmed.Contains("value masked", StringComparison.OrdinalIgnoreCase))
                        {
                            currentEventGroup.IsMasked = true;
                        }

                        if (RecentSampleLineRegex().Match(rawLine) is { Success: true } rsm)
                        {
                            _ = int.TryParse(rsm.Groups["idx"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx);
                            var vals = rsm.Groups["vals"].Value.Trim().TrimEnd(',');
                            if (vals.Contains("masked", StringComparison.OrdinalIgnoreCase))
                            {
                                currentEventGroup.IsMasked = true;
                            }

                            currentEventGroup.Samples.Add(new SensorSamplePoint(
                                Index: idx,
                                KernelTimestamp: rsm.Groups["ts"].Value.Trim(),
                                WallTime: rsm.Groups["wall"].Success ? rsm.Groups["wall"].Value.Trim() : "—",
                                ValuesText: SummarizeValues(vals)));
                        }
                    }

                    break;

                case SectionKind.ActiveSensors:
                    if (ActiveSensorRegex().Match(trimmed) is { Success: true } asm)
                    {
                        var h = NormalizeHandle(asm.Groups["handle"].Value);
                        _ = int.TryParse(asm.Groups["conns"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var conns);
                        activeByHandle[h] = conns;
                    }

                    break;

                case SectionKind.Connections:
                    if (currentConn is not null)
                    {
                        ParseConnectionDetailLine(currentConn, trimmed);
                    }

                    break;

                case SectionKind.Registrations:
                    if (RegistrationLineRegex().Match(rawLine) is { Success: true } rgm && registrations.Count < 300)
                    {
                        _ = int.TryParse(rgm.Groups["pid"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid);
                        _ = int.TryParse(rgm.Groups["uid"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid);
                        var sp = rgm.Groups["sp"].Success ? rgm.Groups["sp"].Value : "—";
                        var bp = rgm.Groups["bp"].Success ? rgm.Groups["bp"].Value : "—";
                        if (sp != "—" && !sp.Equals("N/A", StringComparison.OrdinalIgnoreCase)) sp += " us";
                        if (bp != "—" && !bp.Equals("N/A", StringComparison.OrdinalIgnoreCase)) bp += " us";

                        registrations.Add(new SensorRegistrationEntry(
                            WallTime: rgm.Groups["time"].Value,
                            IsRegister: rgm.Groups["op"].Value == "+",
                            Handle: NormalizeHandle(rgm.Groups["handle"].Value),
                            Pid: pid,
                            Uid: uid,
                            SamplingPeriod: sp,
                            BatchingPeriod: bp,
                            SensorName: NormalizeSpaces(rgm.Groups["sname"].Value.Trim()),
                            PackageOrClient: rgm.Groups["pkg"].Value.Trim()));
                    }

                    break;
            }
        }

        // 将 Recent Sensor events 按传感器名称归一化映射回传感器列表
        var eventsByNormName = recentGroups
            .GroupBy(g => NormalizeSpaces(g.SensorName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var sensors = sensorDrafts.Select(s =>
        {
            var isActive = activeByHandle.TryGetValue(s.Handle, out var connCount) || deviceSelectedPeriod.ContainsKey(s.Handle);
            deviceSelectedPeriod.TryGetValue(s.Handle, out var selMs);

            var latestSummary = "—";
            var sampleStatus = "无近期样本";
            if (eventsByNormName.TryGetValue(s.Name, out var grp))
            {
                if (grp.IsMasked)
                {
                    sampleStatus = "[value masked]";
                    latestSummary = grp.Samples.Count > 0
                        ? $"[{grp.Samples[^1].WallTime}] [value masked]"
                        : "[value masked]";
                }
                else if (grp.Samples.Count > 0)
                {
                    var last = grp.Samples[^1];
                    sampleStatus = $"缓存 {grp.Samples.Count} 条";
                    latestSummary = last.WallTime != "—" ? $"[{last.WallTime}] {last.ValuesText}" : last.ValuesText;
                }
            }

            return new SensorInfoEntry(
                Handle: s.Handle,
                Name: s.Name,
                Vendor: string.IsNullOrEmpty(s.Vendor) ? "—" : s.Vendor,
                StringType: s.StringType,
                TypeNumber: s.TypeNumber,
                WakeUpMode: string.IsNullOrEmpty(s.WakeUp) ? (s.Name.Contains("Wakeup", StringComparison.OrdinalIgnoreCase) ? "wakeUp" : "non-wakeUp") : s.WakeUp,
                ReportingMode: string.IsNullOrEmpty(s.ReportingMode) ? "—" : s.ReportingMode,
                RateSummary: string.IsNullOrEmpty(s.RateSummary) ? "—" : s.RateSummary,
                Permission: string.IsNullOrEmpty(s.Permission) ? "n/a" : s.Permission,
                IsActive: isActive,
                ActiveConnectionsCount: connCount,
                SelectedSamplingMs: selMs,
                LatestSampleSummary: latestSummary,
                SampleStatus: sampleStatus,
                RawBlock: s.RawBlock);
        }).ToList();

        var builtGroups = recentGroups.Select(g => new SensorEventGroup(
            NormalizeSpaces(g.SensorName),
            g.DeclaredCount,
            g.IsMasked,
            g.Samples)).ToList();

        var builtConns = connections.Select(c => new SensorClientConnection(
            c.Number,
            string.IsNullOrEmpty(c.PackageOrClass) ? "（未披露客户端）" : c.PackageOrClass,
            c.Uid,
            c.OperatingMode,
            c.Sensors)).ToList();

        if (totalHw == 0 && sensors.Count > 0)
        {
            totalHw = sensors.Count;
        }

        return new SensorServiceReport(
            Meta: meta,
            Status: sensors.Count > 0 || builtGroups.Count > 0 ? DriverFieldStatus.Available : DriverFieldStatus.UnrecognizedFormat,
            CapturedHeader: capturedAtHeader,
            TotalHwSensors: totalHw,
            Mode: mode,
            SensorPrivacy: privacy,
            WakeLockStatus: wakeLock,
            Sensors: sensors,
            ActiveConnections: builtConns,
            RecentEvents: builtGroups,
            Registrations: registrations,
            RawOutput: rawOutput);
    }

    private static void ParseSensorDetailSecondLine(MutableSensor sensor, string line)
    {
        var parts = line.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return;
        sensor.ReportingMode = parts[0];
        var rates = new List<string>();
        foreach (var p in parts.Skip(1))
        {
            if (p.Equals("wakeUp", StringComparison.OrdinalIgnoreCase) || p.Equals("non-wakeUp", StringComparison.OrdinalIgnoreCase))
            {
                sensor.WakeUp = p;
            }
            else if (p.StartsWith("minRate=", StringComparison.OrdinalIgnoreCase)
                     || p.StartsWith("maxRate=", StringComparison.OrdinalIgnoreCase)
                     || p.StartsWith("maxDelay=", StringComparison.OrdinalIgnoreCase))
            {
                rates.Add(p);
            }
        }

        if (rates.Count > 0)
        {
            sensor.RateSummary = string.Join(" · ", rates);
        }
    }

    private static void ParseConnectionDetailLine(MutableConnection conn, string trimmed)
    {
        if (trimmed.StartsWith("Operating Mode:", StringComparison.OrdinalIgnoreCase))
        {
            conn.OperatingMode = trimmed["Operating Mode:".Length..].Trim();
            return;
        }

        if (trimmed.Contains("WakeLockRefCount", StringComparison.OrdinalIgnoreCase) && trimmed.Contains('|', StringComparison.Ordinal))
        {
            var cols = trimmed.Split('|', StringSplitOptions.TrimEntries);
            conn.PackageOrClass = cols[0];
            foreach (var c in cols)
            {
                if (c.StartsWith("uid ", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(c["uid ".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid))
                {
                    conn.Uid = uid;
                }
            }

            return;
        }

        if (trimmed.Contains("0x", StringComparison.OrdinalIgnoreCase) && trimmed.Contains('|', StringComparison.Ordinal))
        {
            var firstCol = trimmed.Split('|', StringSplitOptions.TrimEntries)[0];
            conn.Sensors.Add(NormalizeSpaces(firstCol));
        }
    }

    private static string SummarizeValues(string vals)
    {
        var items = vals.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length <= 4)
        {
            return string.Join(", ", items);
        }

        // 许多驱动把 16 个 float 槽全部打出（后 13 个全 0.00），折叠尾部连续 0.00 提升可读性
        var lastNonZero = items.Length - 1;
        while (lastNonZero >= 3 && (items[lastNonZero] is "0.00" or "0" or "0.0"))
        {
            lastNonZero--;
        }

        return string.Join(", ", items.Take(lastNonZero + 1));
    }

    private static string NormalizeHandle(string handle)
    {
        if (handle.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(handle[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
        {
            return $"0x{v:x8}";
        }

        return handle.ToLowerInvariant();
    }

    private static string NormalizeSpaces(string s) =>
        Regex.Replace(s, @"\s+", " ", RegexOptions.CultureInvariant);

    private enum SectionKind
    {
        Header,
        SensorDevice,
        SensorList,
        Fusion,
        RecentEvents,
        ActiveSensors,
        Connections,
        Registrations,
    }

    private sealed class MutableSensor
    {
        public string Handle { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string RawNameKey { get; set; } = string.Empty;
        public string Vendor { get; set; } = string.Empty;
        public string StringType { get; set; } = string.Empty;
        public int? TypeNumber { get; set; }
        public string Permission { get; set; } = string.Empty;
        public string WakeUp { get; set; } = string.Empty;
        public string ReportingMode { get; set; } = string.Empty;
        public string RateSummary { get; set; } = string.Empty;
        public string RawBlock { get; set; } = string.Empty;
    }

    private sealed class MutableEventGroup(string sensorName, int declaredCount)
    {
        public string SensorName { get; } = sensorName;
        public int DeclaredCount { get; } = declaredCount;
        public bool IsMasked { get; set; }
        public List<SensorSamplePoint> Samples { get; } = [];
    }

    private sealed class MutableConnection(int number)
    {
        public int Number { get; } = number;
        public string OperatingMode { get; set; } = "NORMAL";
        public string PackageOrClass { get; set; } = string.Empty;
        public int? Uid { get; set; }
        public List<string> Sensors { get; } = [];
    }
}
