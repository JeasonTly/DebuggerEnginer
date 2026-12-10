using System.Globalization;
using System.Text.Json;
using TestEngineer.Adb.DeviceTests.Analyzers;
using TestEngineer.Adb.DeviceTests.Parsing;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests.Agent;

/// <summary>把手机端结果和信号明细收成报告章节。数值按原样保留，不判通过或不通过。</summary>
public static class AgentSignalReport
{
    public const int MaxTableRows = 2000;

    public static readonly string[] DataFiles =
    [
        "wifi-scan.csv", "wifi-aps.csv", "wifi-latency.csv", "wifi-throughput.csv",
        "gnss-status.csv", "gnss-ttff.csv", "bt-scan.csv", "bt-devices.csv",
        "camera-stress.csv", "camcorder-segments.csv",
    ];

    /// <summary>开机后毫秒的列，有时间基准时换成本地时间。</summary>
    private static readonly HashSet<string> ElapsedColumns = new(StringComparer.Ordinal) { "elapsed_ms", "start_elapsed_ms" };

    /// <summary>电脑上的文件名和手机端目录里的相对路径不一致时，在这里对照。</summary>
    public static string RemoteDataPath(string name) => name switch
    {
        "camcorder-segments.csv" => "rec/segments.csv",
        _ => name,
    };

    public static bool IsAgentDataFile(string name) => DataFiles.Contains(name);

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly Dictionary<string, string> CsvHeaders = new(StringComparer.Ordinal)
    {
        ["elapsed_ms"] = "经过毫秒",
        ["updated"] = "已更新",
        ["aps"] = "热点数",
        ["aps_24g"] = "2.4 GHz",
        ["aps_5g"] = "5 GHz",
        ["aps_6g"] = "6 GHz",
        ["target_rssi_dbm"] = "目标信号",
        ["target"] = "目标",
        ["ok"] = "成功",
        ["ms"] = "耗时",
        ["error"] = "错误信息",
        ["mode"] = "吞吐模式",
        ["direction"] = "方向",
        ["mbps"] = "吞吐",
        ["bytes"] = "字节",
        ["duration_ms"] = "持续",
        ["devices"] = "设备数",
        ["phase"] = "相位",
        ["has_fix"] = "有定位",
        ["lat"] = "纬度",
        ["lon"] = "经度",
        ["alt_m"] = "海拔",
        ["acc_m"] = "精度",
        ["speed_mps"] = "速度",
        ["sats_visible"] = "可见卫星",
        ["sats_used"] = "使用卫星",
        ["used_gps"] = "GPS",
        ["used_glonass"] = "GLONASS",
        ["used_beidou"] = "北斗",
        ["used_galileo"] = "Galileo",
        ["used_qzss"] = "QZSS",
        ["used_other"] = "其他星座",
        ["top4_cn0"] = "前四颗载噪比",
        ["max_cn0"] = "最高载噪比",
        ["dual_freq"] = "双频",
        ["round"] = "轮次",
        ["kind"] = "类型",
        ["ttff_ms"] = "耗时",
        ["ttff_system_ms"] = "系统耗时",
        ["delete_aiding_ok"] = "清除辅助数据",
        ["start_elapsed_ms"] = "开始毫秒",
    };

    public static IReadOnlyList<DeviceTestReportSection> Build(
        string? resultJson,
        IReadOnlyDictionary<string, string?>? files,
        ReportTime? clock = null,
        string? phoneDir = null)
    {
        files ??= new Dictionary<string, string?>(StringComparer.Ordinal);
        var context = new Ctx(files, clock, phoneDir);
        try
        {
            return BuildCore(resultJson, context);
        }
        catch (JsonException)
        {
            return BuildCore(null, context);
        }
    }

    /// <summary>一次生成用到的输入：拉回的文件、时间基准、手机上这一轮的数据目录。</summary>
    private sealed record Ctx(IReadOnlyDictionary<string, string?> Files, ReportTime? Clock, string? PhoneDir)
    {
        public string PhonePath(string relative) =>
            string.IsNullOrEmpty(PhoneDir) ? relative : PhoneDir.TrimEnd('/') + "/" + relative.TrimStart('/');
    }

    private static IReadOnlyList<DeviceTestReportSection> BuildCore(string? resultJson, Ctx ctx)
    {
        var files = ctx.Files;
        var sections = new List<DeviceTestReportSection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            using var doc = JsonDocument.Parse(resultJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var overview = Overview(root);
                if (overview is not null)
                {
                    sections.Add(overview);
                }

                var owned = new List<JsonDocument>();
                try
                {
                    foreach (var module in Modules(root, owned))
                    {
                        seen.Add(module.Name);
                        sections.Add(ModuleSection(module.Name, module.Summary, ctx));
                    }
                }
                finally
                {
                    foreach (var extra in owned)
                    {
                        extra.Dispose();
                    }
                }
            }
        }

        foreach (var name in new[] { "wifi", "gnss", "bt", "camcorder", "camera" })
        {
            if (seen.Contains(name) || !HasData(name, files))
            {
                continue;
            }

            sections.Add(ModuleSection(name, default, ctx));
        }

        return sections;
    }

    private static DeviceTestReportSection? Overview(JsonElement root)
    {
        var list = new List<DeviceTestMetric>();
        AddText(list, root, "module", "手机端模块");
        AddText(list, root, "status", "手机端状态");
        AddText(list, root, "reason", "手机端结束原因");
        if (root.TryGetProperty("durationMs", out var duration) && duration.TryGetInt64(out var ms) && ms >= 0)
        {
            var clock = SampleOnlyAnalyzer.FormatClock(TimeSpan.FromMilliseconds(ms));
            Add(list, "手机端时长", ms.ToString(Inv) + " ms (" + clock + ")");
        }

        if (root.TryGetProperty("lastError", out var error) && error.ValueKind == JsonValueKind.String)
        {
            Add(list, "手机端错误", error.GetString());
        }

        return list.Count == 0 ? null : new DeviceTestReportSection("手机端", list, []);
    }

    private static string ObjectJson(Dictionary<string, JsonElement> fields)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var pair in fields)
            {
                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static List<(string Name, JsonElement Summary)> Modules(JsonElement root, List<JsonDocument> owned)
    {
        var list = new List<(string, JsonElement)>();
        if (root.TryGetProperty("modules", out var modules) && modules.ValueKind == JsonValueKind.Array && modules.GetArrayLength() > 0)
        {
            foreach (var item in modules.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = item.TryGetProperty("module", out var module) ? module.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var summary = item.TryGetProperty("summary", out var body) && body.ValueKind == JsonValueKind.Object
                    ? body
                    : default;
                list.Add((name, summary));
            }

            return list;
        }

        if (!root.TryGetProperty("summary", out var flat) || flat.ValueKind != JsonValueKind.Object)
        {
            return list;
        }

        var grouped = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        var plain = true;
        foreach (var prop in flat.EnumerateObject())
        {
            var dot = prop.Name.IndexOf('.');
            if (dot <= 0 || dot >= prop.Name.Length - 1)
            {
                continue;
            }

            plain = false;
            var name = prop.Name[..dot];
            if (!grouped.TryGetValue(name, out var fields))
            {
                fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                grouped[name] = fields;
            }

            fields[prop.Name[(dot + 1)..]] = prop.Value;
        }

        if (!plain && grouped.Count > 0)
        {
            foreach (var pair in grouped)
            {
                var extra = JsonDocument.Parse(ObjectJson(pair.Value));
                owned.Add(extra);
                list.Add((pair.Key, extra.RootElement));
            }

            return list;
        }

        var single = root.TryGetProperty("module", out var one) ? one.GetString() : null;
        list.Add((string.IsNullOrWhiteSpace(single) ? "agent" : single, flat));
        return list;
    }

    private static DeviceTestReportSection ModuleSection(string name, JsonElement summary, Ctx ctx)
    {
        var files = ctx.Files;
        var clock = ctx.Clock;
        var metrics = new List<DeviceTestMetric>();
        var tables = new List<DeviceTestTable>();
        switch (name)
        {
            case "wifi":
                AddWifi(metrics, summary);
                AddWifiCsv(metrics, tables, ctx);
                break;
            case "gnss":
                AddGnss(metrics, tables, summary, clock);
                AddGnssCsv(metrics, tables, ctx);
                break;
            case "bt":
                AddBt(metrics, summary);
                AddBtCsv(metrics, tables, ctx);
                break;
            case "camcorder":
                AddGeneric(metrics, Without(Without(summary, "videoDir"), "photoDir"));
                AddCamcorder(metrics, tables, summary, ctx);
                break;
            case "camera":
                AddGeneric(metrics, Without(summary, "photoDir"));
                AddCamera(metrics, tables, summary, ctx);
                break;
            default:
                AddGeneric(metrics, summary);
                break;
        }

        if (metrics.Count == 0 && tables.Count == 0)
        {
            Add(metrics, "说明", Loc.T("这一段没有数值。"));
        }

        return new DeviceTestReportSection(Title(name), metrics, tables);
    }

    private static void AddWifi(List<DeviceTestMetric> list, JsonElement summary)
    {
        if (summary.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        AddNumber(list, summary, "scans", "扫描次数", "");
        AddNumber(list, summary, "scanFails", "扫描失败", "");
        AddNumber(list, summary, "rssiMean", "信号平均", "dBm");
        AddNumber(list, summary, "rssiMin", "信号最弱", "dBm");
        AddNumber(list, summary, "latencyCount", "延迟样本", "");
        AddNumber(list, summary, "latencyFails", "延迟失败", "");
        AddNumber(list, summary, "latencyP50Ms", "延迟中位数", "ms");
        AddNumber(list, summary, "latencyP95Ms", "延迟 P95", "ms");
        AddNumber(list, summary, "disconnects", "断连次数", "");
        AddList(list, summary, "recoveriesMs", "恢复耗时", "ms");
        AddNumber(list, summary, "throughputUpMbpsMedian", "上行吞吐中位数", "Mbps");
        AddNumber(list, summary, "throughputDownMbpsMedian", "下行吞吐中位数", "Mbps");
    }

    private static void AddWifiCsv(List<DeviceTestMetric> list, List<DeviceTestTable> tables, Ctx ctx)
    {
        var files = ctx.Files;
        var scans = Rows(files, "wifi-scan.csv");
        if (scans.Count > 0)
        {
            Add(list, "扫描记录行数", scans.Count.ToString(Inv));
            AddMedian(list, scans, "aps", "热点数中位数", "");
            AddMedian(list, scans, "aps_24g", "2.4 GHz 中位数", "");
            AddMedian(list, scans, "aps_5g", "5 GHz 中位数", "");
            AddMedian(list, scans, "aps_6g", "6 GHz 中位数", "");
            AddAverage(list, scans, "target_rssi_dbm", "目标信号平均", "dBm");
            AddMin(list, scans, "target_rssi_dbm", "目标信号最弱", "dBm");
            AddWifiAps(list, tables, ctx);
            AddTable(tables, "扫描记录", ctx, "wifi-scan.csv");
        }

        var latency = Rows(files, "wifi-latency.csv");
        if (latency.Count > 0)
        {
            var ok = latency.Count(row => Cell(row, "ok") is "1" or "true");
            Add(list, "延迟记录行数", latency.Count.ToString(Inv));
            Add(list, "延迟记录成功", ok.ToString(Inv));
            Add(list, "延迟记录失败", (latency.Count - ok).ToString(Inv));
            var times = latency.Where(row => Cell(row, "ok") is "1" or "true").Select(row => Parse(Cell(row, "ms"))).Where(v => v is not null).Select(v => v!.Value).ToList();
            var median = Median(times);
            if (median is not null)
            {
                Add(list, "延迟记录中位数", Format(median.Value, "ms"));
            }

            AddTable(tables, "延迟记录", ctx, "wifi-latency.csv");
        }

        AddTable(tables, "吞吐记录", ctx, "wifi-throughput.csv");
    }

    private static void AddGnss(List<DeviceTestMetric> list, List<DeviceTestTable> tables, JsonElement summary, ReportTime? clock)
    {
        if (summary.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (summary.TryGetProperty("phases", out var phases) && phases.ValueKind == JsonValueKind.Array)
        {
            var names = phases.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText())
                .Where(item => !string.IsNullOrWhiteSpace(item));
            Add(list, "定位阶段", string.Join(", ", names));
        }

        if (summary.TryGetProperty("static", out var stat) && stat.ValueKind == JsonValueKind.Object)
        {
            AddNumber(list, stat, "seconds", "采样秒数", "s");
            AddNumber(list, stat, "fixSeconds", "有定位秒数", "s");
            if (stat.TryGetProperty("fixRate", out var rate) && rate.ValueKind == JsonValueKind.Number)
            {
                var value = rate.GetDouble();
                Add(list, "定位率", value.ToString("0.######", Inv) + " (" + (value * 100).ToString("0.0", Inv) + "%)");
            }

            AddNumber(list, stat, "fixLosses", "定位丢失次数", "");
            AddList(list, stat, "lossDurationsMs", "丢失时长", "ms");
            AddNumber(list, stat, "cep50M", "CEP50", "m");
            AddNumber(list, stat, "cep95M", "CEP95", "m");
            AddNumber(list, stat, "top4Cn0Mean", "前四颗载噪比均值", "dB-Hz");
        }

        AddBool(list, summary, "rawMeasurementsSupported", "原始测量");
        AddNumber(list, summary, "rawMeasurementEvents", "原始测量次数", "");
        AddTtff(list, summary, "ttff_cold", "冷启动");
        AddTtff(list, summary, "ttff_warm", "温启动");
        AddTtff(list, summary, "ttff_hot", "热启动");
        AddRoundTable(tables, summary, clock);
    }

    private static void AddGnssCsv(List<DeviceTestMetric> list, List<DeviceTestTable> tables, Ctx ctx)
    {
        var files = ctx.Files;
        var rows = Rows(files, "gnss-status.csv");
        if (rows.Count > 0)
        {
            var fixes = rows.Where(row => Cell(row, "has_fix") is "1" or "true").ToList();
            Add(list, "状态行数", rows.Count.ToString(Inv));
            Add(list, "有定位行数", fixes.Count.ToString(Inv));
            Add(list, "状态行定位率", fixes.Count.ToString(Inv) + "/" + rows.Count.ToString(Inv)
                + " (" + (100.0 * fixes.Count / rows.Count).ToString("0.0", Inv) + "%)");
            var last = fixes.Count > 0 ? fixes[^1] : null;
            if (last is not null)
            {
                Add(list, "最后定位纬度", Cell(last, "lat"));
                Add(list, "最后定位经度", Cell(last, "lon"));
                Add(list, "最后定位海拔", WithUnit(Cell(last, "alt_m"), "m"));
                Add(list, "最后定位精度", WithUnit(Cell(last, "acc_m"), "m"));
            }

            AddMax(list, rows, "sats_used", "使用卫星最多", "");
            AddMax(list, rows, "sats_visible", "可见卫星最多", "");
            AddAverage(list, rows, "top4_cn0", "载噪比均值", "dB-Hz");
            AddPositive(list, rows, "used_gps", "GPS 使用次数");
            AddPositive(list, rows, "used_glonass", "GLONASS 使用次数");
            AddPositive(list, rows, "used_beidou", "北斗使用次数");
            AddPositive(list, rows, "used_galileo", "Galileo 使用次数");
            AddPositive(list, rows, "used_qzss", "QZSS 使用次数");
            AddTable(tables, "定位状态", ctx, "gnss-status.csv");
        }

        if (!tables.Any(table => table.Title == "首次定位"))
        {
            AddTable(tables, "首次定位", ctx, "gnss-ttff.csv");
        }
    }

    private static void AddBt(List<DeviceTestMetric> list, JsonElement summary)
    {
        if (summary.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        AddText(list, summary, "mode", "扫描模式");
        AddText(list, summary, "target", "目标");
        AddNumber(list, summary, "scans", "扫描次数", "");
        AddNumber(list, summary, "scanFails", "扫描失败", "");
        AddNumber(list, summary, "devicesMedian", "设备数中位数", "");
        AddNumber(list, summary, "disconnects", "断连次数", "");
        AddList(list, summary, "recoveriesMs", "恢复耗时", "ms");
        AddNumber(list, summary, "underruns", "欠载", "");
    }

    private static void AddBtCsv(List<DeviceTestMetric> list, List<DeviceTestTable> tables, Ctx ctx)
    {
        var files = ctx.Files;
        AddBtDevices(list, tables, ctx);
        var rows = Rows(files, "bt-scan.csv");
        if (rows.Count == 0)
        {
            return;
        }

        Add(list, "扫描记录行数", rows.Count.ToString(Inv));
        AddMedian(list, rows, "devices", "扫描记录设备数中位数", "");
        AddAverage(list, rows, "target_rssi_dbm", "目标信号平均", "dBm");
        AddMin(list, rows, "target_rssi_dbm", "目标信号最弱", "dBm");
        AddTable(tables, "蓝牙扫描记录", ctx, "bt-scan.csv");
    }

    private static void AddGeneric(List<DeviceTestMetric> list, JsonElement summary)
    {
        if (summary.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var prop in summary.EnumerateObject())
        {
            if (prop.Name == "keep" && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var keepAll) && keepAll <= 0)
            {
                Add(list, "保留段数", Loc.T("全部"));
                continue;
            }

            if (prop.Name is "snapshotKeepAll" or "keepAll" && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                Add(list, "照片保留", prop.Value.ValueKind == JsonValueKind.True ? Loc.T("每张都保留") : Loc.T("每小时第一张"));
                continue;
            }

            if (Known.TryGetValue(prop.Name, out var known))
            {
                Add(list, known.Label, FormatValue(prop.Value, known.Unit));
                continue;
            }

            Add(list, prop.Name, FormatValue(prop.Value, ""));
        }
    }

    private static readonly Dictionary<string, (string Label, string Unit)> Known = new(StringComparer.Ordinal)
    {
        ["frames"] = ("帧数", ""),
        ["fpsMean"] = ("平均帧率", "fps"),
        ["workTotalG"] = ("计算量", "G"),
        ["underruns"] = ("欠载", ""),
        ["driftMs"] = ("漂移", "ms"),
        ["errors"] = ("错误数", ""),
        ["gaps"] = ("间隙", ""),
        ["clipped"] = ("削波", ""),
        ["baselineDbfs"] = ("底噪", "dBFS"),
        ["rmsMedian"] = ("电平中位数", "dBFS"),
        ["javaMb"] = ("Java 内存", "MB"),
        ["directMb"] = ("直接内存", "MB"),
        ["shots"] = ("拍照次数", ""),
        ["fails"] = ("失败次数", ""),
        ["openMedianMs"] = ("打开中位数", "ms"),
        ["latencyMedianMs"] = ("快门中位数", "ms"),
        ["dropped"] = ("丢帧", ""),
        ["stalls"] = ("停顿", ""),
        ["segments"] = ("片段", ""),
        ["segmentsOk"] = ("可读片段", ""),
        ["segmentsBad"] = ("不可读片段", ""),
        ["framesTotal"] = ("相机帧数", ""),
        ["cameraId"] = ("摄像头", ""),
        ["width"] = ("宽", "px"),
        ["height"] = ("高", "px"),
        ["fps"] = ("设定帧率", "fps"),
        ["codec"] = ("编码", ""),
        ["bitrate"] = ("设定码率", "bps"),
        ["audio"] = ("录声音", ""),
        ["sharedAudio"] = ("和录音共用麦克风", ""),
        ["keep"] = ("保留段数", ""),
        ["recoveriesMs"] = ("恢复耗时", "ms"),
        ["snapshots"] = ("录像中抓拍成功", ""),
        ["snapshotFails"] = ("录像中抓拍失败", ""),
        ["snapshotSize"] = ("抓拍尺寸", ""),
        ["sharedCapture"] = ("和录像共用麦克风", ""),
    };

    private static void AddTtff(List<DeviceTestMetric> list, JsonElement summary, string key, string name)
    {
        if (!summary.TryGetProperty(key, out var body) || body.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        AddNumber(list, body, "ok", name + "成功", "");
        AddNumber(list, body, "failed", name + "失败", "");
        AddNumber(list, body, "medianMs", name + "中位数", "ms");
        AddNumber(list, body, "p90Ms", name + "P90", "ms");
        AddNumber(list, body, "maxMs", name + "最长", "ms");
    }

    private static void AddRoundTable(List<DeviceTestTable> tables, JsonElement summary, ReportTime? clock)
    {
        if (!summary.TryGetProperty("ttffRounds", out var rounds) || rounds.ValueKind != JsonValueKind.Array || rounds.GetArrayLength() == 0)
        {
            return;
        }

        var columns = new[] { "轮次", "类型", "成功", "耗时", "系统耗时", "使用卫星", "精度", "清除辅助数据", clock is null ? "开始毫秒" : "开始时间" };
        var rows = new List<IReadOnlyList<string>>();
        foreach (var round in rounds.EnumerateArray())
        {
            if (round.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            rows.Add(
            [
                TextOf(round, "round"),
                TextOf(round, "kind"),
                TextOf(round, "ok"),
                TextOf(round, "ttffMs"),
                TextOf(round, "ttffSystemMs"),
                TextOf(round, "satsUsed"),
                TextOf(round, "accM"),
                TextOf(round, "deleteAidingOk"),
                FormatElapsed(clock, ParseLong(TextOf(round, "startElapsedMs"))),
            ]);
        }

        if (rows.Count > 0)
        {
            tables.Add(new DeviceTestTable("首次定位", columns, rows, null));
        }
    }

    private static bool HasData(string name, IReadOnlyDictionary<string, string?> files) => name switch
    {
        "wifi" => HasRows(files, "wifi-scan.csv") || HasRows(files, "wifi-latency.csv") || HasRows(files, "wifi-throughput.csv"),
        "gnss" => HasRows(files, "gnss-status.csv") || HasRows(files, "gnss-ttff.csv"),
        "bt" => HasRows(files, "bt-scan.csv") || HasRows(files, "bt-devices.csv"),
        "camcorder" => HasRows(files, "camcorder-segments.csv") || files.TryGetValue("agent-events.log", out var events) && events?.Contains("segment_start", StringComparison.Ordinal) == true,
        "camera" => HasRows(files, "camera-stress.csv"),
        _ => false,
    };

    private static bool HasRows(IReadOnlyDictionary<string, string?> files, string name) => Rows(files, name).Count > 0;

    private static void AddTable(List<DeviceTestTable> tables, string title, Ctx ctx, string name)
    {
        if (!ctx.Files.TryGetValue(name, out var text) || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var parsed = ParseCsv(text);
        if (parsed.Count <= 1)
        {
            return;
        }

        var header = parsed[0];
        var clock = ctx.Clock;
        var timeCols = Enumerable.Range(0, header.Length).Where(i => ElapsedColumns.Contains(header[i])).ToArray();
        var columns = header.Select(column =>
            clock is not null && ElapsedColumns.Contains(column)
                ? (column == "elapsed_ms" ? "时间" : "开始时间")
                : CsvHeaders.TryGetValue(column, out var label) ? label : column).ToArray();
        var body = parsed.Skip(1).Select(row =>
        {
            if (clock is null || timeCols.Length == 0)
            {
                return (IReadOnlyList<string>)row;
            }

            var copy = (string[])row.Clone();
            foreach (var i in timeCols)
            {
                if (i < copy.Length && ParseLong(copy[i]) is long ms)
                {
                    copy[i] = clock.Format(ms);
                }
            }

            return copy;
        }).ToList();
        string? note = clock is null && timeCols.Length > 0 ? Loc.T("没有手机上的开始时间，时间列仍是开机后的毫秒数。") : null;
        if (body.Count > MaxTableRows)
        {
            var shown = MaxTableRows;
            var total = body.Count;
            var limit = Loc.F($"明细只列出前 {shown} 行，统计用了全部 {total} 行。");
            note = note is null ? limit : note + " " + limit;
            body = body.Take(MaxTableRows).ToList();
        }

        tables.Add(new DeviceTestTable(title, columns, body, note));
    }

    private static List<Dictionary<string, string>> Rows(IReadOnlyDictionary<string, string?> files, string name)
    {
        if (!files.TryGetValue(name, out var text))
        {
            return [];
        }

        var parsed = ParseCsv(text);
        if (parsed.Count <= 1)
        {
            return [];
        }

        var header = parsed[0];
        var rows = new List<Dictionary<string, string>>();
        for (var i = 1; i < parsed.Count; i++)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var c = 0; c < header.Length && c < parsed[i].Length; c++)
            {
                map[header[c]] = parsed[i][c];
            }

            rows.Add(map);
        }

        return rows;
    }

    private static List<string[]> ParseCsv(string? text)
    {
        var rows = new List<string[]>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return rows;
        }

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0)
            {
                continue;
            }

            rows.Add(SplitCsv(trimmed));
        }

        return rows;
    }

    private static string[] SplitCsv(string line)
    {
        var cells = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (ch == '"')
                {
                    quoted = false;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                quoted = true;
            }
            else if (ch == ',')
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        cells.Add(current.ToString());
        return cells.ToArray();
    }

    private static void AddMedian(List<DeviceTestMetric> list, List<Dictionary<string, string>> rows, string column, string label, string unit)
    {
        var median = Median(Numbers(rows, column));
        if (median is not null)
        {
            Add(list, label, Format(median.Value, unit));
        }
    }

    private static void AddAverage(List<DeviceTestMetric> list, List<Dictionary<string, string>> rows, string column, string label, string unit)
    {
        var values = Numbers(rows, column);
        if (values.Count > 0)
        {
            Add(list, label, Format(values.Average(), unit));
        }
    }

    private static void AddMin(List<DeviceTestMetric> list, List<Dictionary<string, string>> rows, string column, string label, string unit)
    {
        var values = Numbers(rows, column);
        if (values.Count > 0)
        {
            Add(list, label, Format(values.Min(), unit));
        }
    }

    private static void AddMax(List<DeviceTestMetric> list, List<Dictionary<string, string>> rows, string column, string label, string unit)
    {
        var values = Numbers(rows, column);
        if (values.Count > 0)
        {
            Add(list, label, Format(values.Max(), unit));
        }
    }

    private static void AddPositive(List<DeviceTestMetric> list, List<Dictionary<string, string>> rows, string column, string label)
    {
        var count = rows.Count(row => Parse(Cell(row, column)) is > 0);
        if (count > 0)
        {
            Add(list, label, count.ToString(Inv));
        }
    }

    private static List<double> Numbers(List<Dictionary<string, string>> rows, string column) =>
        rows.Select(row => Parse(Cell(row, column))).Where(value => value is not null).Select(value => value!.Value).ToList();

    private static string Cell(Dictionary<string, string> row, string column) =>
        row.TryGetValue(column, out var value) ? value : string.Empty;

    private static double? Parse(string? text) =>
        double.TryParse(text, NumberStyles.Float, Inv, out var value) ? value : null;

    private static double? Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        var sorted = values.OrderBy(value => value).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static void AddNumber(List<DeviceTestMetric> list, JsonElement obj, string key, string label, string unit)
    {
        if (obj.TryGetProperty(key, out var value))
        {
            Add(list, label, FormatValue(value, unit));
        }
    }

    private static void AddText(List<DeviceTestMetric> list, JsonElement obj, string key, string label)
    {
        if (!obj.TryGetProperty(key, out var value))
        {
            return;
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Null ? null : value.GetRawText();
        Add(list, label, text);
    }

    private static void AddBool(List<DeviceTestMetric> list, JsonElement obj, string key, string label)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return;
        }

        Add(list, label, Loc.T(value.GetBoolean() ? "支持" : "不支持"));
    }

    private static void AddList(List<DeviceTestMetric> list, JsonElement obj, string key, string label, string unit)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
        {
            return;
        }

        var parts = value.EnumerateArray().Select(item => FormatValue(item, "")).Where(item => !string.IsNullOrWhiteSpace(item));
        var text = string.Join(", ", parts);
        if (text.Length > 0 && unit.Length > 0)
        {
            text += " " + unit;
        }

        Add(list, label, text);
    }

    private static string? FormatValue(JsonElement value, string unit) => value.ValueKind switch
    {
        JsonValueKind.Number => Format(value.GetDouble(), unit),
        JsonValueKind.String => WithUnit(value.GetString(), unit),
        JsonValueKind.True => Loc.T("支持"),
        JsonValueKind.False => Loc.T("不支持"),
        JsonValueKind.Array => value.GetArrayLength() == 0
            ? null
            : string.Join(", ", value.EnumerateArray().Take(12).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText())),
        _ => null,
    };

    private static string Format(double value, string unit)
    {
        var text = Math.Abs(value - Math.Round(value)) < 1e-9 && Math.Abs(value) < 1e15
            ? Math.Round(value).ToString("0", Inv)
            : value.ToString("0.######", Inv);
        return unit.Length == 0 ? text : text + " " + unit;
    }

    private static string? WithUnit(string? text, string unit) =>
        string.IsNullOrWhiteSpace(text) ? null : unit.Length == 0 ? text : text + " " + unit;

    private static string TextOf(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ValueKind == JsonValueKind.True ? "1" : value.ValueKind == JsonValueKind.False ? "0" : value.GetRawText();
    }

    private static void Add(List<DeviceTestMetric> list, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            list.Add(new DeviceTestMetric(label, value));
        }
    }

    private static string Title(string module) => module switch
    {
        "idle" => "手机端 · 空闲心跳",
        "gpu" => "GPU",
        "video" => "视频播放",
        "audio" => "手机端 · 播放提示音",
        "record" => "手机端 · 录音",
        "sensor" => "手机端 · 传感器采样",
        "memory" => "手机端 · 内存占用",
        "gnss" => "定位",
        "wifi" => "Wi-Fi",
        "bt" => "蓝牙",
        "camcorder" => "手机端 · 录像",
        "camera" => "手机端 · 拍照",
        _ => module,
    };

    private static void AddCamcorder(List<DeviceTestMetric> list, List<DeviceTestTable> tables, JsonElement summary, Ctx ctx)
    {
        var files = ctx.Files;
        var clock = ctx.Clock;
        var dir = TextOf(summary, "videoDir");
        Add(list, "录像文件目录（手机）", dir.Length > 0 ? dir : ctx.PhonePath("rec"));
        var keep = summary.ValueKind == JsonValueKind.Object ? TextOf(summary, "keep") : string.Empty;
        Add(list, "文件说明", keep switch
        {
            "0" => Loc.T("每段一个 video-序号.mp4，全部保留。"),
            "" => Loc.T("每段一个 video-序号.mp4，只保留最新几段，更早的段录完校验后删除。"),
            _ => Loc.F($"每段一个 video-序号.mp4，只保留最新 {keep} 段，更早的段录完校验后删除。"),
        });
        if (summary.ValueKind == JsonValueKind.Object && summary.TryGetProperty("snapshots", out _))
        {
            var all = summary.TryGetProperty("snapshotKeepAll", out var flag) && flag.ValueKind == JsonValueKind.True;
            Add(list, "抓拍说明", all
                ? Loc.T("录像中抓拍为 photos/snap-序号.jpg，每张都保留。")
                : Loc.T("录像中抓拍为 photos/snap-序号.jpg，每小时只保留第一张成功的原图。"));
        }
        var starts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var ev in DeviceTestTextParsers.ParseEvents(files.TryGetValue("agent-events.log", out var events) ? events : null))
        {
            if (!string.Equals(ev.Type, "segment_start", StringComparison.Ordinal))
            {
                continue;
            }

            var file = ev.Detail.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrEmpty(file))
            {
                starts[file] = ev.UptimeMs;
            }
        }

        var rows = Rows(files, "camcorder-segments.csv");
        var body = new List<IReadOnlyList<string>>();
        var times = new List<long>();
        if (rows.Count > 0)
        {
            foreach (var row in rows)
            {
                var file = Cell(row, "file");
                long? elapsed = starts.TryGetValue(file, out var ms) ? ms : null;
                if (elapsed is long known)
                {
                    times.Add(known);
                }

                body.Add(
                [
                    FormatElapsed(clock, elapsed),
                    file.Length == 0 ? string.Empty : PathIn(dir, ctx, "rec", file),
                    YesNo(Cell(row, "ok")),
                    FormatDuration(Cell(row, "duration_ms")),
                    Cell(row, "frames"),
                    WithUnit(Cell(row, "fps"), "fps") ?? string.Empty,
                    WithUnit(Cell(row, "bitrate_kbps"), "kbps") ?? string.Empty,
                    Cell(row, "size_bytes"),
                    Cell(row, "camera_dropped"),
                    FormatDuration(Cell(row, "audio_ms")),
                    Cell(row, "error"),
                ]);
            }
        }
        else
        {
            foreach (var pair in starts.OrderBy(pair => pair.Value))
            {
                times.Add(pair.Value);
                body.Add([FormatElapsed(clock, pair.Value), PathIn(dir, ctx, "rec", pair.Key), string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty]);
            }
        }

        AddSpan(list, times, clock, "最早一段", "最晚一段");
        AddBuiltTable(tables, "录像片段", ["时间点", "手机文件", "成功", "时长", "帧数", "帧率", "视频码率", "大小", "丢帧", "音轨时长", "错误信息"], body, clock);
    }

    private static void AddCamera(List<DeviceTestMetric> list, List<DeviceTestTable> tables, JsonElement summary, Ctx ctx)
    {
        var files = ctx.Files;
        var clock = ctx.Clock;
        var dir = TextOf(summary, "photoDir");
        var photoDir = dir.Length > 0 ? dir : ctx.PhonePath("photos");
        Add(list, "照片目录（手机）", photoDir);
        var stressAll = summary.ValueKind == JsonValueKind.Object
            && summary.TryGetProperty("stress", out var stressInfo)
            && stressInfo.ValueKind == JsonValueKind.Object
            && stressInfo.TryGetProperty("keepAll", out var keepAllFlag)
            && keepAllFlag.ValueKind == JsonValueKind.True;
        Add(list, "文件说明", stressAll
            ? Loc.T("连拍照片为 序号.jpg（同名 .json 是拍摄参数）；压力拍照为 stress-序号.jpg，每张成功的原图都保留。")
            : Loc.T("连拍照片为 序号.jpg（同名 .json 是拍摄参数）；压力拍照为 stress-序号.jpg，每小时只保留第一张成功的原图。"));
        var rows = Rows(files, "camera-stress.csv");
        var body = new List<IReadOnlyList<string>>();
        var times = new List<long>();
        foreach (var row in rows)
        {
            var elapsed = ParseLong(Cell(row, "elapsed_ms"));
            if (elapsed is long known)
            {
                times.Add(known);
            }

            body.Add(
            [
                FormatElapsed(clock, elapsed),
                Cell(row, "camera"),
                WithUnit(Cell(row, "open_ms"), "ms") ?? string.Empty,
                WithUnit(Cell(row, "latency_ms"), "ms") ?? string.Empty,
                YesNo(Cell(row, "ok")),
                Cell(row, "error"),
                YesNo(Cell(row, "kept")),
                Cell(row, "file").Length == 0 ? string.Empty : PathIn(dir.Length > 0 ? ParentOf(dir) : string.Empty, ctx, string.Empty, Cell(row, "file")),
            ]);
        }

        AddSpan(list, times, clock, "最早一张", "最晚一张");
        AddBuiltTable(tables, "拍照记录", ["时间点", "摄像头", "打开耗时", "快门耗时", "成功", "错误信息", "保留原图", "手机文件"], body, clock);
    }

    private static void AddSpan(List<DeviceTestMetric> list, List<long> times, ReportTime? clock, string earliest, string latest)
    {
        if (times.Count == 0 || clock is null)
        {
            return;
        }

        Add(list, earliest, clock.Format(times.Min()));
        Add(list, latest, clock.Format(times.Max()));
    }

    private static void AddBuiltTable(
        List<DeviceTestTable> tables,
        string title,
        string[] columns,
        List<IReadOnlyList<string>> body,
        ReportTime? clock)
    {
        if (body.Count == 0)
        {
            return;
        }

        string? note = clock is null ? Loc.T("没有手机上的开始时间，时间列仍是开机后的毫秒数。") : null;
        if (body.Count > MaxTableRows)
        {
            var shown = MaxTableRows;
            var total = body.Count;
            var limit = Loc.F($"明细只列出前 {shown} 行，统计用了全部 {total} 行。");
            note = note is null ? limit : note + " " + limit;
            body = body.Take(MaxTableRows).ToList();
        }

        tables.Add(new DeviceTestTable(title, columns, body, note));
    }

    private static string FormatElapsed(ReportTime? clock, long? elapsed)
    {
        if (elapsed is null)
        {
            return string.Empty;
        }

        return clock is null ? elapsed.Value.ToString(Inv) : clock.Format(elapsed.Value);
    }

    private static string FormatDuration(string text)
    {
        if (!long.TryParse(text, NumberStyles.Integer, Inv, out var ms) || ms < 0)
        {
            return text;
        }

        return SampleOnlyAnalyzer.FormatClock(TimeSpan.FromMilliseconds(ms));
    }

    private static long? ParseLong(string text) =>
        long.TryParse(text, NumberStyles.Integer, Inv, out var value) ? value : null;

    private static string YesNo(string text) => text switch
    {
        "1" or "true" => Loc.T("是"),
        "0" or "false" => Loc.T("否"),
        _ => text,
    };

    /// <summary>目录已知时用目录拼文件名，否则用这一轮的手机目录加子目录。</summary>
    private static string PathIn(string dir, Ctx ctx, string sub, string file)
    {
        if (dir.Length > 0)
        {
            return dir.TrimEnd('/') + "/" + file.TrimStart('/');
        }

        return ctx.PhonePath(sub.Length == 0 ? file : sub + "/" + file);
    }

    private static string ParentOf(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? string.Empty : trimmed[..slash];
    }

    /// <summary>去掉单独展示的字段，其余照常列出。</summary>
    private static JsonElement Without(JsonElement summary, string key)
    {
        if (summary.ValueKind != JsonValueKind.Object || !summary.TryGetProperty(key, out _))
        {
            return summary;
        }

        var fields = summary.EnumerateObject().Where(p => p.Name != key).ToDictionary(p => p.Name, p => p.Value.Clone());
        using var doc = JsonDocument.Parse(ObjectJson(fields));
        return doc.RootElement.Clone();
    }

    /// <summary>按 BSSID 汇总扫到的热点：SSID、MAC、频段信道、加密、信号最近/最强/最弱/平均、扫到次数。</summary>
    private static void AddWifiAps(List<DeviceTestMetric> list, List<DeviceTestTable> tables, Ctx ctx)
    {
        var rows = Rows(ctx.Files, "wifi-aps.csv");
        if (rows.Count == 0)
        {
            return;
        }

        var groups = rows.Where(r => Cell(r, "bssid").Length > 0).GroupBy(r => Cell(r, "bssid"), StringComparer.OrdinalIgnoreCase).ToList();
        Add(list, "扫到的热点（不同 MAC）", groups.Count.ToString(Inv));
        Add(list, "扫到的网络名（不同 SSID）", groups.Select(g => Cell(g.Last(), "ssid")).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).Count().ToString(Inv));
        var body = new List<(double Best, IReadOnlyList<string> Row)>();
        foreach (var g in groups)
        {
            var last = g.Last();
            var levels = g.Select(r => Parse(Cell(r, "rssi_dbm"))).Where(v => v is not null).Select(v => v!.Value).ToList();
            var ssid = Cell(last, "ssid");
            var freq = Cell(last, "freq_mhz");
            var best = levels.Count > 0 ? levels.Max() : double.NegativeInfinity;
            body.Add((best,
            [
                ssid.Length == 0 ? Loc.T("（隐藏）") : ssid,
                g.Key,
                Cell(last, "connected") is "1" or "true" ? Loc.T("已连接") : string.Empty,
                Band(freq),
                Cell(last, "channel"),
                Cell(last, "security"),
                WithUnit(Cell(last, "rssi_dbm"), "dBm") ?? string.Empty,
                levels.Count > 0 ? Format(levels.Max(), "dBm") : string.Empty,
                levels.Count > 0 ? Format(levels.Min(), "dBm") : string.Empty,
                levels.Count > 0 ? Format(Math.Round(levels.Average(), 1), "dBm") : string.Empty,
                g.Count().ToString(Inv),
                FormatElapsed(ctx.Clock, ParseLong(Cell(g.First(), "elapsed_ms"))),
                FormatElapsed(ctx.Clock, ParseLong(Cell(last, "elapsed_ms"))),
            ]));
        }

        var sorted = body.OrderByDescending(x => x.Best).Select(x => x.Row).ToList();
        AddBuiltTable(tables, "扫到的热点", ["SSID", "MAC（BSSID）", "连接", "频段", "信道", "加密", "最近信号", "最强", "最弱", "平均", "扫到次数", "首次扫到", "最后扫到"], sorted, ctx.Clock);
    }

    /// <summary>按地址汇总 BLE 扫描到的设备：名称、MAC、信号、配对、可连接、出现轮数。</summary>
    private static void AddBtDevices(List<DeviceTestMetric> list, List<DeviceTestTable> tables, Ctx ctx)
    {
        var rows = Rows(ctx.Files, "bt-devices.csv");
        if (rows.Count == 0)
        {
            return;
        }

        var groups = rows.Where(r => Cell(r, "address").Length > 0).GroupBy(r => Cell(r, "address"), StringComparer.OrdinalIgnoreCase).ToList();
        Add(list, "扫到的蓝牙设备（不同 MAC）", groups.Count.ToString(Inv));
        var body = new List<(double Best, IReadOnlyList<string> Row)>();
        foreach (var g in groups)
        {
            var last = g.Last();
            var levels = g.Select(r => Parse(Cell(r, "rssi_dbm"))).Where(v => v is not null).Select(v => v!.Value).ToList();
            var name = g.Select(r => Cell(r, "name")).LastOrDefault(n => n.Length > 0) ?? string.Empty;
            var best = levels.Count > 0 ? levels.Max() : double.NegativeInfinity;
            body.Add((best,
            [
                name.Length == 0 ? Loc.T("（无名称）") : name,
                g.Key,
                WithUnit(Cell(last, "rssi_dbm"), "dBm") ?? string.Empty,
                levels.Count > 0 ? Format(levels.Max(), "dBm") : string.Empty,
                levels.Count > 0 ? Format(levels.Min(), "dBm") : string.Empty,
                levels.Count > 0 ? Format(Math.Round(levels.Average(), 1), "dBm") : string.Empty,
                YesNo(Cell(last, "bonded")),
                YesNo(Cell(last, "connectable")),
                g.Count().ToString(Inv),
                FormatElapsed(ctx.Clock, ParseLong(Cell(g.First(), "elapsed_ms"))),
                FormatElapsed(ctx.Clock, ParseLong(Cell(last, "elapsed_ms"))),
            ]));
        }

        var sorted = body.OrderByDescending(x => x.Best).Select(x => x.Row).ToList();
        AddBuiltTable(tables, "扫到的蓝牙设备（BLE）", ["名称", "MAC", "最近信号", "最强", "最弱", "平均", "已配对", "可连接", "出现轮数", "首次扫到", "最后扫到"], sorted, ctx.Clock);
    }

    private static string Band(string freq)
    {
        if (!int.TryParse(freq, NumberStyles.Integer, Inv, out var mhz))
        {
            return string.Empty;
        }

        return mhz switch
        {
            >= 2400 and <= 2500 => "2.4 GHz",
            >= 4900 and <= 5900 => "5 GHz",
            > 5925 => "6 GHz",
            _ => mhz.ToString(Inv) + " MHz",
        };
    }
}
