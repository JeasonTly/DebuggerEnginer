using System.Globalization;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Drivers;

/// <summary>
/// 多来源只读 GPIO 与 Pinctrl 解析合并器（支持 Linux 4.4–6.x）：
/// - Toybox / libgpiod <c>gpioinfo</c>（chardev line-info）
/// - 标准 gpiolib <c>debugfs/gpio</c>
/// - 高通 MSM/TLMM 4.4 与新版 <c>gpio</c> / <c>pinmux-pins</c>（严格区分方向后的 mux 功能号与真实高低电平）
/// - 联发科 MTK <c>mt_gpio</c> / <c>soc.gpio</c>（按表头识别 MODE/DIR/DOUT/DIN/PULL）
/// - 展锐 SPRD/UNISOC <c>pinmux-pins</c> / <c>pinconf-pins</c>
/// - 旧版 <c>/sys/class/gpio</c> 控制器范围与已导出线（绝不主动触发 export）
/// </summary>
public static partial class GpioOutputParser
{
    // gpiochip0 - 180 lines:  (gpioinfo)
    [GeneratedRegex(@"^(?<chip>gpiochip\d+)\s*-\s*(?<count>\d+)\s*lines", RegexOptions.CultureInvariant)]
    private static partial Regex GpioInfoHeaderRegex();

    // line   4: "tp_int" "goodix_ts" input active-high [used]
    [GeneratedRegex(@"^\s*line\s+(?<off>\d+):\s*(?<name>""[^""]*""|unnamed)\s+(?<cons>""[^""]*""|unused)\s+(?<dir>input|output)\s+(?<act>active-high|active-low)(?<flags>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex GpioInfoLineRegex();

    // gpiochip0: GPIOs 0-175, parent: platform/..., 1000000.pinctrl:  OR GPIOs 300-475, soc:pinctrl:
    [GeneratedRegex(@"^(?:(?<chip>gpiochip\d+):\s*)?GPIOs\s+(?<start>\d+)-(?<end>\d+)(?:,\s*(?<rest>.*))?:?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DebugfsChipHeaderRegex();

    // 标准 gpiolib:  gpio-42 (tp_rst_n |goodix_ts ) out hi IRQ ACTIVE LOW
    // 或无竖线旧格式: gpio-42 (goodix_ts ) in lo
    [GeneratedRegex(@"^\s*gpio-(?<num>\d+)\s*\((?<inside>[^)]*)\)\s*(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex StandardGpioLineRegex();

    // 高通 pinctrl-msm 旧/新版；部分 BSP（如 EX201）在编号与冒号间有空格：gpio0   : out low ...
    [GeneratedRegex(@"^\s*gpio(?<off>\d+)\s*:\s*(?<tokens>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex QcomMsmLineRegex();

    // pinmux-pins: pin 42 (GPIO_42): 990000.i2c (GPIO UNCLAIMED) function qup02 group gpio42
    [GeneratedRegex(@"^\s*pin\s+(?<pin>\d+)\s*\((?<pname>[^)]+)\):\s*(?<rest>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex PinmuxLineRegex();

    // pinconf-pins: pin 42 (GPIO_42): input bias disabled, output-high ...
    [GeneratedRegex(@"^\s*pin\s+(?<pin>\d+)\s*\((?<pname>[^)]+)\):\s*(?<conf>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex PinconfLineRegex();

    // MTK 空白分隔行:  42: 0 1 1 1 1 1 ...  或  PIN: [MODE] [DIR] [DOUT] [DIN] ...
    [GeneratedRegex(@"^\s*(?:GPIO)?(?<pin>\d+)\s*:\s*(?<cols>[0-9A-Za-z_+\-\s\(\)\[\]]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MtkRowRegex();

    // MTK 经典紧凑单字符行:  042: 0111101... (MODE DIR DOUT DIN PULL_EN PULL_SEL IES SMT)
    [GeneratedRegex(@"^\s*(?<pin>\d{1,4}):\s*(?<mode>\d)(?<dir>[01])(?<dout>[01])(?<din>[01])(?<pullen>[01])(?<pullsel>[01])", RegexOptions.CultureInvariant)]
    private static partial Regex MtkCompactRowRegex();

    public static GpioSnapshot Parse(
        DriverCaptureMeta meta,
        string? rawOutput,
        GpioSnapshot? previousForSameBoot = null)
    {
        var sections = KernelBootParser.SplitMarkedSections(rawOutput);
        var controllers = new Dictionary<string, GpioControllerInfo>(StringComparer.Ordinal);
        var builders = new Dictionary<string, MutableLine>(StringComparer.Ordinal);
        var mountInfo = ParseDebugfsMountSection(sections.GetValueOrDefault("DEBUGFS_MOUNT", string.Empty));

        // 1. 解析 sysfs 控制器元数据（base / ngpio / label）
        ParseSysfsControllers(sections.GetValueOrDefault("SYSFS_CHIPS", string.Empty), controllers);

        // 1b. 无 sysfs class/gpio 时，至少登记 /dev/gpiochip* 控制器存在性
        ParseCharDevControllers(sections.GetValueOrDefault("CHARDEV", string.Empty), controllers);

        // 2. 解析 chardev gpioinfo（若存在且可读）
        var gpioInfoRaw = sections.GetValueOrDefault("GPIOINFO", string.Empty);
        var gpioInfoStatus = KernelBootParser.ClassifyShellReadStatus(gpioInfoRaw);
        if (gpioInfoStatus == DriverFieldStatus.Available)
        {
            ParseGpioInfo(gpioInfoRaw, controllers, builders);
        }

        // 3. 解析 debugfs gpio（标准 gpiolib 或高通 pinctrl-msm）
        var debugGpioRaw = sections.GetValueOrDefault("DEBUGFS_GPIO", string.Empty);
        var debugGpioStatus = KernelBootParser.ClassifyShellReadStatus(debugGpioRaw);
        if (debugGpioStatus == DriverFieldStatus.Available)
        {
            ParseDebugfsGpio(debugGpioRaw, controllers, builders);
        }

        // 4. 解析 pinctrl pinmux-pins 与 pinconf-pins（高通 / 展锐 / 通用 pinctrl 补充）
        var pinmuxRaw = sections.GetValueOrDefault("PINMUX", string.Empty);
        if (KernelBootParser.ClassifyShellReadStatus(pinmuxRaw) == DriverFieldStatus.Available)
        {
            ParsePinmux(pinmuxRaw, controllers, builders);
        }

        var pinconfRaw = sections.GetValueOrDefault("PINCONF", string.Empty);
        if (KernelBootParser.ClassifyShellReadStatus(pinconfRaw) == DriverFieldStatus.Available)
        {
            ParsePinconf(pinconfRaw, controllers, builders);
        }

        // 5. 解析 MTK mt_gpio / soc.gpio
        var mtkRaw = sections.GetValueOrDefault("MTK_GPIO", string.Empty);
        var mtkStatus = KernelBootParser.ClassifyShellReadStatus(mtkRaw);
        if (mtkStatus == DriverFieldStatus.Available)
        {
            ParseMtkGpio(mtkRaw, controllers, builders);
        }

        // 6. 解析已导出的旧版 /sys/class/gpio/gpioN（只读，不主动 export）
        var exportedRaw = sections.GetValueOrDefault("SYSFS_EXPORTED", string.Empty);
        if (KernelBootParser.ClassifyShellReadStatus(exportedRaw) == DriverFieldStatus.Available)
        {
            ParseSysfsExportedLines(exportedRaw, controllers, builders);
        }

        var lines = builders.Values
            .OrderBy(b => b.Chip, StringComparer.Ordinal)
            .ThenBy(b => b.Offset)
            .Select(b => b.Build())
            .ToList();

        // 同设备、同一次启动（boot_id 一致或均未提供但同 serial）时计算相邻快照变化
        if (previousForSameBoot is not null
            && string.Equals(previousForSameBoot.Meta.Serial, meta.Serial, StringComparison.Ordinal)
            && string.Equals(previousForSameBoot.Meta.BootId, meta.BootId, StringComparison.Ordinal)
            && previousForSameBoot.Lines.Count > 0)
        {
            lines = ApplySnapshotDelta(previousForSameBoot.Lines, lines);
        }

        var (overallStatus, message) = DetermineOverallStatus(
            lines.Count,
            controllers.Count,
            gpioInfoStatus,
            debugGpioStatus,
            mtkStatus,
            mountInfo);

        return new GpioSnapshot(
            Meta: meta,
            Status: overallStatus,
            StatusMessage: message,
            Controllers: controllers.Values.OrderBy(c => c.Name, StringComparer.Ordinal).ToList(),
            Lines: lines,
            RawOutput: rawOutput ?? string.Empty);
    }

    public static List<GpioLineEntry> ApplySnapshotDelta(
        IReadOnlyList<GpioLineEntry> previous,
        IReadOnlyList<GpioLineEntry> current)
    {
        var prevByKey = previous.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var updated = new List<GpioLineEntry>(current.Count);
        foreach (var item in current)
        {
            if (!prevByKey.TryGetValue(item.Key, out var old))
            {
                updated.Add(item);
                continue;
            }

            var diffs = new List<string>();
            if (!string.Equals(old.Direction, item.Direction, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add($"方向 {old.Direction}→{item.Direction}");
            }

            if (!string.Equals(old.EffectiveLevel, item.EffectiveLevel, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add($"电平 {old.EffectiveLevel}→{item.EffectiveLevel}");
            }

            updated.Add(diffs.Count > 0 ? item with { DeltaNote = string.Join("；", diffs) } : item);
        }

        return updated;
    }

    private static void ParseSysfsControllers(string text, Dictionary<string, GpioControllerInfo> controllers)
    {
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            // 格式: CHIP\t<name>\t<path>\t<base>\t<ngpio>\t<label>
            var parts = line.Split('\t');
            if (parts.Length < 6 || parts[0] != "CHIP") continue;
            var name = parts[1].Trim();
            if (string.IsNullOrEmpty(name)) continue;
            int? baseNum = int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : null;
            int? count = int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
            controllers[name] = new GpioControllerInfo(name, parts[2].Trim(), parts[5].Trim(), baseNum, count, "sysfs");
        }
    }

    private static void ParseCharDevControllers(string text, Dictionary<string, GpioControllerInfo> controllers)
    {
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            // 格式: CHAR\t<name>\t</dev/path>
            var parts = line.Split('\t');
            if (parts.Length < 2 || parts[0] != "CHAR") continue;
            var name = parts[1].Trim();
            if (string.IsNullOrEmpty(name) || controllers.ContainsKey(name)) continue;
            var path = parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : "/dev/" + name;
            controllers[name] = new GpioControllerInfo(name, path, string.Empty, null, null, "chardev");
        }
    }

    private static DebugfsMountInfo ParseDebugfsMountSection(string text)
    {
        var status = "unknown";
        string? root = null;
        string? hint = null;
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            if (line.StartsWith("STATUS=", StringComparison.Ordinal))
            {
                status = line["STATUS=".Length..].Trim();
            }
            else if (line.StartsWith("ROOT=", StringComparison.Ordinal))
            {
                root = line["ROOT=".Length..].Trim();
            }
            else if (line.StartsWith("HINT=", StringComparison.Ordinal))
            {
                hint = line["HINT=".Length..].Trim();
            }
        }

        return new DebugfsMountInfo(status, root, hint);
    }

    private static void ParseGpioInfo(
        string text,
        Dictionary<string, GpioControllerInfo> controllers,
        Dictionary<string, MutableLine> builders)
    {
        var currentChip = "gpiochip0";
        GpioControllerInfo? chipMeta = null;

        foreach (var line in KernelBootParser.SplitLines(text))
        {
            if (GpioInfoHeaderRegex().Match(line) is { Success: true } hm)
            {
                currentChip = hm.Groups["chip"].Value;
                _ = int.TryParse(hm.Groups["count"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cnt);
                if (!controllers.TryGetValue(currentChip, out chipMeta))
                {
                    chipMeta = new GpioControllerInfo(currentChip, "/dev/" + currentChip, string.Empty, null, cnt, "gpioinfo");
                    controllers[currentChip] = chipMeta;
                }

                continue;
            }

            if (GpioInfoLineRegex().Match(line) is not { Success: true } lm)
            {
                continue;
            }

            var off = int.Parse(lm.Groups["off"].Value, CultureInfo.InvariantCulture);
            var rawName = TrimQuotes(lm.Groups["name"].Value);
            var rawCons = TrimQuotes(lm.Groups["cons"].Value);
            var dir = lm.Groups["dir"].Value == "output" ? "out" : "in";
            var activeLow = lm.Groups["act"].Value == "active-low";
            var flags = lm.Groups["flags"].Value.Trim();

            var global = ComputeGlobalGpio(chipMeta, off);
            var entry = GetOrAdd(builders, currentChip, off, global);
            entry.AddSource("gpioinfo");
            if (rawName != "unnamed" && !string.IsNullOrWhiteSpace(rawName)) entry.PinName = rawName;
            if (rawCons != "unused" && !string.IsNullOrWhiteSpace(rawCons)) entry.Consumer = rawCons;
            entry.SetDirection(dir, "gpioinfo");
            if (activeLow) entry.ActiveLow = true;
            if (flags.Contains("pull-up", StringComparison.OrdinalIgnoreCase)) entry.PullBias = "pull-up";
            else if (flags.Contains("pull-down", StringComparison.OrdinalIgnoreCase)) entry.PullBias = "pull-down";
            else if (flags.Contains("bias-disabled", StringComparison.OrdinalIgnoreCase)) entry.PullBias = "no-pull";
        }
    }

    private static void ParseDebugfsGpio(
        string text,
        Dictionary<string, GpioControllerInfo> controllers,
        Dictionary<string, MutableLine> builders)
    {
        var currentChip = "gpiochip0";
        int? currentBase = null;
        int? currentEnd = null;
        var chipSeq = 0;

        foreach (var line in KernelBootParser.SplitLines(text))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (DebugfsChipHeaderRegex().Match(line.Trim()) is { Success: true } hm)
            {
                var start = int.Parse(hm.Groups["start"].Value, CultureInfo.InvariantCulture);
                var end = int.Parse(hm.Groups["end"].Value, CultureInfo.InvariantCulture);
                var explicitChip = hm.Groups["chip"].Value;
                var rest = hm.Groups["rest"].Value.Trim().TrimEnd(':');

                if (string.IsNullOrEmpty(explicitChip))
                {
                    var matched = controllers.Values.FirstOrDefault(c => c.BaseGpio == start);
                    currentChip = matched?.Name ?? $"gpiochip_b{start}_{chipSeq++}";
                }
                else
                {
                    currentChip = explicitChip;
                }

                currentBase = start;
                currentEnd = end;
                if (!controllers.ContainsKey(currentChip))
                {
                    controllers[currentChip] = new GpioControllerInfo(
                        currentChip,
                        currentChip,
                        rest,
                        start,
                        end - start + 1,
                        "debugfs/gpio");
                }

                continue;
            }

            // 情况 A: 标准 gpiolib 行: gpio-42 (name |consumer ) out hi IRQ
            if (StandardGpioLineRegex().Match(line) is { Success: true } sm)
            {
                var globalNum = int.Parse(sm.Groups["num"].Value, CultureInfo.InvariantCulture);
                var off = currentBase is { } b && currentEnd is { } e && globalNum >= b && globalNum <= e
                    ? globalNum - b
                    : globalNum;
                int? verifiedGlobal = currentBase is { } vb && currentEnd is { } ve && globalNum >= vb && globalNum <= ve
                    ? globalNum
                    : (currentBase is null ? globalNum : null);

                var entry = GetOrAdd(builders, currentChip, off, verifiedGlobal);
                entry.AddSource("debugfs/gpio");

                var inside = sm.Groups["inside"].Value;
                var pipeIdx = inside.IndexOf('|', StringComparison.Ordinal);
                if (pipeIdx >= 0)
                {
                    var lname = inside[..pipeIdx].Trim();
                    var cons = inside[(pipeIdx + 1)..].Trim();
                    if (!string.IsNullOrEmpty(lname)) entry.PinName = lname;
                    if (!string.IsNullOrEmpty(cons)) entry.Consumer = cons;
                }
                else
                {
                    var cons = inside.Trim();
                    if (!string.IsNullOrEmpty(cons)) entry.Consumer = cons;
                }

                var rest = sm.Groups["rest"].Value.Trim();
                ParseStandardGpioTail(entry, rest);
                continue;
            }

            // 情况 B: 高通 pinctrl-msm 行 (Linux 4.4 / 5.x / 6.x):
            // 4.4 典型: " gpio42: in   2 2mA no pull" -> 注意 '2' 是 func mux 号，绝不能解析为电平！
            // 新版典型: " gpio42: out  high func0 2mA pull up" 或 " gpio42: in   low  func1 2mA no pull"
            if (QcomMsmLineRegex().Match(line) is { Success: true } qm)
            {
                var off = int.Parse(qm.Groups["off"].Value, CultureInfo.InvariantCulture);
                var global = currentBase is { } b && currentEnd is { } e && b + off <= e ? b + off : (int?)null;
                var entry = GetOrAdd(builders, currentChip, off, global);
                entry.AddSource("qcom-pinctrl");
                ParseQcomMsmTokens(entry, qm.Groups["tokens"].Value);
            }
        }
    }

    private static void ParseStandardGpioTail(MutableLine entry, string rest)
    {
        if (string.IsNullOrEmpty(rest)) return;
        var tokens = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var tok in tokens)
        {
            if (tok.Equals("in", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetDirection("in", "debugfs/gpio");
            }
            else if (tok.Equals("out", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetDirection("out", "debugfs/gpio");
            }
            else if (tok.Equals("hi", StringComparison.OrdinalIgnoreCase) || tok.Equals("high", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetLevelByDirection("hi", "debugfs/gpio");
            }
            else if (tok.Equals("lo", StringComparison.OrdinalIgnoreCase) || tok.Equals("low", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetLevelByDirection("lo", "debugfs/gpio");
            }
            else if (tok.StartsWith("IRQ", StringComparison.OrdinalIgnoreCase))
            {
                entry.IrqInfo = rest[rest.IndexOf(tok, StringComparison.Ordinal)..].Trim();
                break;
            }
        }

        if (rest.Contains("ACTIVE LOW", StringComparison.OrdinalIgnoreCase))
        {
            entry.ActiveLow = true;
        }
    }

    private static void ParseQcomMsmTokens(MutableLine entry, string rawTokens)
    {
        var tokens = rawTokens.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var idx = 0;
        if (idx < tokens.Length && (tokens[idx].Equals("in", StringComparison.OrdinalIgnoreCase)
                                    || tokens[idx].Equals("out", StringComparison.OrdinalIgnoreCase)))
        {
            entry.SetDirection(tokens[idx].ToLowerInvariant(), "qcom-pinctrl");
            idx++;
        }

        // 紧随方向之后的词：在新版高通 pinctrl-msm 中可能是 high/low/hi/lo；
        // 在 Linux 4.4 pinctrl-msm 中则是十进制整数 mux 功能号（如 0, 1, 2）！
        if (idx < tokens.Length)
        {
            var t = tokens[idx];
            if (t.Equals("high", StringComparison.OrdinalIgnoreCase) || t.Equals("hi", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetLevelByDirection("hi", "qcom-pinctrl");
                idx++;
            }
            else if (t.Equals("low", StringComparison.OrdinalIgnoreCase) || t.Equals("lo", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetLevelByDirection("lo", "qcom-pinctrl");
                idx++;
            }
            else if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var muxNum))
            {
                // Linux 4.4 pinctrl-msm: 该数字是 mux function id，不是电平！电平保持"未提供"。
                entry.MuxFunction = muxNum == 0 ? "func0(gpio)" : $"func{muxNum}";
                idx++;
            }
        }

        for (; idx < tokens.Length; idx++)
        {
            var t = tokens[idx];
            if (t.StartsWith("func", StringComparison.OrdinalIgnoreCase))
            {
                entry.MuxFunction = t;
            }
            else if (t.EndsWith("mA", StringComparison.OrdinalIgnoreCase))
            {
                entry.DriveStrength = t;
            }
            else if (t.Equals("no", StringComparison.OrdinalIgnoreCase)
                     && idx + 1 < tokens.Length
                     && tokens[idx + 1].Equals("pull", StringComparison.OrdinalIgnoreCase))
            {
                entry.PullBias = "no-pull";
                idx++;
            }
            else if (t.Equals("pull", StringComparison.OrdinalIgnoreCase) && idx + 1 < tokens.Length)
            {
                entry.PullBias = "pull-" + tokens[idx + 1].ToLowerInvariant();
                idx++;
            }
            else if (t.Equals("keeper", StringComparison.OrdinalIgnoreCase)
                     || t.Equals("bus-hold", StringComparison.OrdinalIgnoreCase))
            {
                entry.PullBias = t.ToLowerInvariant();
            }
        }
    }

    private static void ParsePinmux(
        string text,
        Dictionary<string, GpioControllerInfo> controllers,
        Dictionary<string, MutableLine> builders)
    {
        var chip = ResolvePrimaryPinctrlChip(controllers);
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            if (PinmuxLineRegex().Match(line) is not { Success: true } m) continue;
            var pname = m.Groups["pname"].Value.Trim();
            if (!TryExtractGpioOffsetFromPinName(pname, m.Groups["pin"].Value, builders, chip, out var off))
            {
                continue;
            }

            var rest = m.Groups["rest"].Value.Trim();
            var entry = GetOrAdd(builders, chip, off, ComputeGlobalGpio(controllers.GetValueOrDefault(chip), off));
            entry.AddSource("pinmux");
            if (string.IsNullOrEmpty(entry.PinName)) entry.PinName = pname;

            var funcIdx = rest.IndexOf("function ", StringComparison.Ordinal);
            if (funcIdx >= 0)
            {
                var afterFunc = rest[(funcIdx + "function ".Length)..];
                var mux = afterFunc.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrEmpty(mux) && string.IsNullOrEmpty(entry.MuxFunction))
                {
                    entry.MuxFunction = mux;
                }
            }

            if (!rest.Contains("UNCLAIMED", StringComparison.OrdinalIgnoreCase))
            {
                var claimer = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrEmpty(claimer) && claimer != "(MUX" && string.IsNullOrEmpty(entry.Consumer))
                {
                    entry.Consumer = claimer;
                }
            }
        }
    }

    private static void ParsePinconf(
        string text,
        Dictionary<string, GpioControllerInfo> controllers,
        Dictionary<string, MutableLine> builders)
    {
        var chip = ResolvePrimaryPinctrlChip(controllers);
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            if (PinconfLineRegex().Match(line) is not { Success: true } m) continue;
            var pname = m.Groups["pname"].Value.Trim();
            if (!TryExtractGpioOffsetFromPinName(pname, m.Groups["pin"].Value, builders, chip, out var off))
            {
                continue;
            }

            var conf = m.Groups["conf"].Value.Trim();
            var entry = GetOrAdd(builders, chip, off, ComputeGlobalGpio(controllers.GetValueOrDefault(chip), off));
            entry.AddSource("pinconf");
            if (string.IsNullOrEmpty(entry.PinName)) entry.PinName = pname;

            if (conf.Contains("pull up", StringComparison.OrdinalIgnoreCase) || conf.Contains("pull-up", StringComparison.OrdinalIgnoreCase))
            {
                entry.PullBias = "pull-up";
            }
            else if (conf.Contains("pull down", StringComparison.OrdinalIgnoreCase) || conf.Contains("pull-down", StringComparison.OrdinalIgnoreCase))
            {
                entry.PullBias = "pull-down";
            }
            else if (conf.Contains("bias disabled", StringComparison.OrdinalIgnoreCase) || conf.Contains("no pull", StringComparison.OrdinalIgnoreCase))
            {
                entry.PullBias = "no-pull";
            }

            if (conf.Contains("output-high", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetDirection("out", "pinconf");
                entry.SetDout("hi", "pinconf");
            }
            else if (conf.Contains("output-low", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetDirection("out", "pinconf");
                entry.SetDout("lo", "pinconf");
            }
            else if (conf.Contains("input enable", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(entry.Direction))
            {
                entry.SetDirection("in", "pinconf");
            }
        }
    }

    private static void ParseMtkGpio(
        string text,
        Dictionary<string, GpioControllerInfo> controllers,
        Dictionary<string, MutableLine> builders)
    {
        const string mtkChip = "mtk_pinctrl";
        int[]? colMap = null; // 索引对应: [MODE, DIR, DOUT, DIN, PULL_EN, PULL_SEL]

        foreach (var rawLine in KernelBootParser.SplitLines(text))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            // 识别表头，例如: PIN: [MODE] [DIR] [DOUT] [DIN] [PULL_EN] [PULL_SEL] [IES]
            if (line.StartsWith("PIN", StringComparison.OrdinalIgnoreCase) && line.Contains("DIR", StringComparison.OrdinalIgnoreCase))
            {
                var headers = line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..]
                    .Replace("[", " ", StringComparison.Ordinal)
                    .Replace("]", " ", StringComparison.Ordinal)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                colMap =
                [
                    FindHeader(headers, "MODE"),
                    FindHeader(headers, "DIR"),
                    FindHeader(headers, "DOUT"),
                    FindHeader(headers, "DIN"),
                    FindHeader(headers, "PULL_EN", "PULLEN"),
                    FindHeader(headers, "PULL_SEL", "PULLSEL", "R1R0"),
                ];
                continue;
            }

            // 经典 MTK 紧凑数字串格式 (如 " 042: 01111010")：仅当已见过标准表头或明确匹配 6+ 位 [0-9] 时解析
            if (colMap is not null && MtkCompactRowRegex().Match(line) is { Success: true } cm && !line.Contains(' ', StringComparison.Ordinal))
            {
                // 无空格情况罕见，多数在冒号后有一个空格
            }

            if (MtkRowRegex().Match(line) is not { Success: true } rm)
            {
                continue;
            }

            var pin = int.Parse(rm.Groups["pin"].Value, CultureInfo.InvariantCulture);
            var colsText = rm.Groups["cols"].Value.Trim();
            var parts = colsText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (!controllers.ContainsKey(mtkChip))
            {
                controllers[mtkChip] = new GpioControllerInfo(mtkChip, mtkChip, "MTK GPIO", 0, null, "mt_gpio");
            }

            if (parts.Length == 1 && parts[0].Length >= 6 && parts[0].All(char.IsDigit))
            {
                // 紧凑单列布局，如 "042: 01101100"
                var digits = parts[0];
                var entry = GetOrAdd(builders, mtkChip, pin, pin);
                entry.AddSource("mt_gpio");
                entry.MuxFunction = digits[0] == '0' ? "MODE0(GPIO)" : $"MODE{digits[0]}";
                entry.SetDirection(digits[1] == '1' ? "out" : "in", "mt_gpio");
                entry.SetDout(digits[2] == '1' ? "hi" : "lo", "mt_gpio");
                entry.SetDin(digits[3] == '1' ? "hi" : "lo", "mt_gpio");
                entry.PullBias = digits[4] == '0' ? "no-pull" : (digits[5] == '1' ? "pull-up" : "pull-down");
                continue;
            }

            if (colMap is not null && parts.Length >= 4)
            {
                var entry = GetOrAdd(builders, mtkChip, pin, pin);
                entry.AddSource("mt_gpio");
                var mode = GetCol(parts, colMap[0]);
                var dir = GetCol(parts, colMap[1]);
                var dout = GetCol(parts, colMap[2]);
                var din = GetCol(parts, colMap[3]);
                var pullEn = GetCol(parts, colMap[4]);
                var pullSel = GetCol(parts, colMap[5]);

                if (!string.IsNullOrEmpty(mode)) entry.MuxFunction = mode == "0" ? "MODE0(GPIO)" : $"MODE{mode}";
                if (dir is "0" or "1") entry.SetDirection(dir == "1" ? "out" : "in", "mt_gpio");
                if (dout is "0" or "1") entry.SetDout(dout == "1" ? "hi" : "lo", "mt_gpio");
                if (din is "0" or "1") entry.SetDin(din == "1" ? "hi" : "lo", "mt_gpio");
                if (pullEn == "0") entry.PullBias = "no-pull";
                else if (pullEn == "1" && pullSel is "0" or "1") entry.PullBias = pullSel == "1" ? "pull-up" : "pull-down";
            }
        }
    }

    private static void ParseSysfsExportedLines(
        string text,
        Dictionary<string, GpioControllerInfo> controllers,
        Dictionary<string, MutableLine> builders)
    {
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            // 格式: LINE\t<num>\t<dir>\t<val>\t<active_low>
            var parts = line.Split('\t');
            if (parts.Length < 5 || parts[0] != "LINE") continue;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gpioNum)) continue;

            var matchedChip = controllers.Values.FirstOrDefault(c =>
                c.BaseGpio is { } b && c.LineCount is { } n && gpioNum >= b && gpioNum < b + n);
            var chipName = matchedChip?.Name ?? "sysfs_exported";
            var offset = matchedChip?.BaseGpio is { } b2 ? gpioNum - b2 : gpioNum;

            var entry = GetOrAdd(builders, chipName, offset, gpioNum);
            entry.AddSource("sysfs/gpio");
            var dir = parts[2].Trim();
            if (dir is "in" or "out") entry.SetDirection(dir, "sysfs/gpio");
            var val = parts[3].Trim();
            if (val is "0" or "1")
            {
                entry.SetLevelByDirection(val == "1" ? "hi" : "lo", "sysfs/gpio");
            }

            if (parts[4].Trim() == "1") entry.ActiveLow = true;
        }
    }

    private static bool TryExtractGpioOffsetFromPinName(
        string pinName,
        string rawPinNum,
        Dictionary<string, MutableLine> existing,
        string chip,
        out int offset)
    {
        // 仅在 pin 名称明确带有 GPIO_<N> / gpio<N> 或者已有该控制器对应 offset 时关联，避免将非 GPIO pad 强行混同为 GPIO offset
        offset = 0;
        var digits = Regex.Match(pinName, @"^(?:GPIO_|gpio)(?<n>\d+)$", RegexOptions.CultureInvariant);
        if (digits.Success && int.TryParse(digits.Groups["n"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset))
        {
            return true;
        }

        if (int.TryParse(rawPinNum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pnum)
            && existing.ContainsKey($"{chip}:{pnum}"))
        {
            offset = pnum;
            return true;
        }

        return false;
    }

    private static string ResolvePrimaryPinctrlChip(Dictionary<string, GpioControllerInfo> controllers) =>
        controllers.Keys.FirstOrDefault() ?? "gpiochip0";

    private static int? ComputeGlobalGpio(GpioControllerInfo? chip, int offset) =>
        chip is { BaseGpio: { } b, LineCount: { } n } && offset >= 0 && offset < n ? b + offset : null;

    private static int FindHeader(string[] headers, params string[] names)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            if (names.Any(n => headers[i].Equals(n, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return -1;
    }

    private static string? GetCol(string[] cols, int idx) =>
        idx >= 0 && idx < cols.Length ? cols[idx] : null;

    private static string TrimQuotes(string s) =>
        s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;

    private static MutableLine GetOrAdd(
        Dictionary<string, MutableLine> map,
        string chip,
        int offset,
        int? globalGpio)
    {
        var key = $"{chip}:{offset}";
        if (!map.TryGetValue(key, out var line))
        {
            line = new MutableLine(key, chip, offset, globalGpio);
            map[key] = line;
        }
        else if (line.GlobalGpio is null && globalGpio is not null)
        {
            line.GlobalGpio = globalGpio;
        }

        return line;
    }

    private static (DriverFieldStatus Status, string Message) DetermineOverallStatus(
        int lineCount,
        int chipCount,
        DriverFieldStatus gpioInfoStatus,
        DriverFieldStatus debugfsStatus,
        DriverFieldStatus mtkStatus,
        DebugfsMountInfo mountInfo)
    {
        var mountNote = mountInfo.Status switch
        {
            "mounted" => string.IsNullOrWhiteSpace(mountInfo.Root)
                ? "；本次已自动挂载 debugfs"
                : $"；本次已自动挂载 debugfs → {mountInfo.Root}",
            "already" => string.IsNullOrWhiteSpace(mountInfo.Root)
                ? string.Empty
                : $"；debugfs={mountInfo.Root}",
            "missing" => "；debugfs 未挂载",
            _ => string.Empty,
        };

        if (lineCount > 0)
        {
            return (DriverFieldStatus.Available,
                $"已合并 {lineCount} 条 GPIO 线（{Math.Max(1, chipCount)} 个控制器）{mountNote}");
        }

        if (mountInfo.Status == "missing")
        {
            var hint = string.IsNullOrWhiteSpace(mountInfo.Hint)
                ? "重启后需先执行：mount -t debugfs none /sys/kernel/debug（通常需要 adb root）"
                : mountInfo.Hint;
            return (DriverFieldStatus.NotProvided,
                $"未读到 /sys/kernel/debug/gpio（debugfs 未挂载）。{hint}");
        }

        if (chipCount > 0
            && (gpioInfoStatus == DriverFieldStatus.PermissionDenied
                || debugfsStatus == DriverFieldStatus.PermissionDenied
                || mtkStatus == DriverFieldStatus.PermissionDenied))
        {
            return (DriverFieldStatus.PermissionDenied,
                $"已发现 {chipCount} 个 gpiochip，但逐线状态需 root（gpioinfo / debugfs 被拒绝）；请在 userdebug/eng 下使用 adb root。{mountNote}");
        }

        if (gpioInfoStatus == DriverFieldStatus.PermissionDenied
            || debugfsStatus == DriverFieldStatus.PermissionDenied
            || mtkStatus == DriverFieldStatus.PermissionDenied)
        {
            return (DriverFieldStatus.PermissionDenied,
                $"读取 GPIO 节点被拒绝（user 非 root 或 SELinux 限制）；请在 userdebug/eng 下使用 adb root。{mountNote}");
        }

        if (chipCount > 0)
        {
            return (DriverFieldStatus.Empty,
                $"已识别 {chipCount} 个 GPIO 控制器，但当前权限或接口未暴露逐线状态（不会自动 export 引脚）。{mountNote}");
        }

        return (DriverFieldStatus.NotProvided,
            $"未发现可读的 GPIO 节点（debugfs 未挂载且无可读 gpiochip 接口）。{mountNote}");
    }

    private readonly record struct DebugfsMountInfo(string Status, string? Root, string? Hint);

    private sealed class MutableLine(string key, string chip, int offset, int? globalGpio)
    {
        private readonly List<string> _sources = [];
        private readonly List<string> _conflicts = [];
        private string? _dirSource;
        private string? _dinSource;
        private string? _doutSource;

        public string Key { get; } = key;
        public string Chip { get; } = chip;
        public int Offset { get; } = offset;
        public int? GlobalGpio { get; set; } = globalGpio;
        public string PinName { get; set; } = string.Empty;
        public string Consumer { get; set; } = string.Empty;
        public string Direction { get; private set; } = string.Empty;
        public bool ActiveLow { get; set; }
        public string DinLevel { get; private set; } = string.Empty;
        public string DoutLevel { get; private set; } = string.Empty;
        public string MuxFunction { get; set; } = string.Empty;
        public string PullBias { get; set; } = string.Empty;
        public string DriveStrength { get; set; } = string.Empty;
        public string IrqInfo { get; set; } = string.Empty;

        public void AddSource(string src)
        {
            if (!_sources.Contains(src, StringComparer.Ordinal))
            {
                _sources.Add(src);
            }
        }

        public void SetDirection(string dir, string src)
        {
            if (string.IsNullOrEmpty(Direction))
            {
                Direction = dir;
                _dirSource = src;
            }
            else if (!Direction.Equals(dir, StringComparison.OrdinalIgnoreCase))
            {
                _conflicts.Add($"方向冲突({ _dirSource }={Direction}, {src}={dir})");
            }
        }

        public void SetDin(string level, string src)
        {
            if (string.IsNullOrEmpty(DinLevel))
            {
                DinLevel = level;
                _dinSource = src;
            }
            else if (!DinLevel.Equals(level, StringComparison.OrdinalIgnoreCase))
            {
                _conflicts.Add($"DIN冲突({ _dinSource }={DinLevel}, {src}={level})");
            }
        }

        public void SetDout(string level, string src)
        {
            if (string.IsNullOrEmpty(DoutLevel))
            {
                DoutLevel = level;
                _doutSource = src;
            }
            else if (!DoutLevel.Equals(level, StringComparison.OrdinalIgnoreCase))
            {
                _conflicts.Add($"DOUT冲突({ _doutSource }={DoutLevel}, {src}={level})");
            }
        }

        public void SetLevelByDirection(string level, string src)
        {
            if (Direction == "out")
            {
                SetDout(level, src);
            }
            else
            {
                SetDin(level, src);
            }
        }

        public GpioLineEntry Build() => new(
            Key: Key,
            Chip: Chip,
            Offset: Offset,
            GlobalGpio: GlobalGpio,
            LineName: string.IsNullOrEmpty(PinName) ? "—" : PinName,
            Consumer: string.IsNullOrEmpty(Consumer) ? "unused" : Consumer,
            Direction: string.IsNullOrEmpty(Direction) ? "未提供" : Direction,
            ActiveLow: ActiveLow,
            DinLevel: string.IsNullOrEmpty(DinLevel) ? "未提供" : DinLevel,
            DoutLevel: string.IsNullOrEmpty(DoutLevel) ? "未提供" : DoutLevel,
            MuxFunction: string.IsNullOrEmpty(MuxFunction) ? "—" : MuxFunction,
            PullBias: string.IsNullOrEmpty(PullBias) ? "—" : PullBias,
            DriveStrength: string.IsNullOrEmpty(DriveStrength) ? "—" : DriveStrength,
            IrqInfo: string.IsNullOrEmpty(IrqInfo) ? "—" : IrqInfo,
            Sources: [.. _sources],
            ConflictNote: _conflicts.Count > 0 ? string.Join("；", _conflicts) : null);
    }
}
