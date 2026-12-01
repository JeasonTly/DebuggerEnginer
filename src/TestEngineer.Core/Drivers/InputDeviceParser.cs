using System.Globalization;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Drivers;

/// <summary>
/// 解析 <c>getevent -lp</c>、<c>/proc/bus/input/devices</c> 与 <c>/sys/class/input</c> 补充信息，
/// 精准区分主触摸屏（含 INPUT_PROP_DIRECT）、触摸板（INPUT_PROP_POINTER）、触控候选（如上报 MT 轴但无 DIRECT 的屏下指纹）与按键开关。
/// </summary>
public static partial class InputDeviceParser
{
    // add device 5: /dev/input/event5
    [GeneratedRegex(@"^add\s+device\s+\d+:\s*(?<path>/dev/input/event(?<num>\d+))", RegexOptions.CultureInvariant)]
    private static partial Regex AddDeviceRegex();

    [GeneratedRegex(@"^\s*name:\s*""(?<name>.*)""\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex GetEventNameRegex();

    // ABS_MT_POSITION_X : value 0, min 0, max 719, fuzz 0, flat 0, resolution 0
    [GeneratedRegex(@"(?<axis>ABS_MT_POSITION_X|ABS_MT_POSITION_Y|ABS_X|ABS_Y|0035|0036|0000|0001)\s*:\s*value\s+-?\d+,\s*min\s+(?<min>-?\d+),\s*max\s+(?<max>-?\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex AxisRangeRegex();

    [GeneratedRegex(@"event(?<num>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex EventTokenRegex();

    public static InputSnapshot Parse(DriverCaptureMeta meta, string? rawOutput)
    {
        var sections = KernelBootParser.SplitMarkedSections(rawOutput);
        var getEventRaw = sections.GetValueOrDefault("GETEVENT_LP", string.Empty);
        var procInputRaw = sections.GetValueOrDefault("PROC_INPUT", string.Empty);
        var sysClassRaw = sections.GetValueOrDefault("SYS_INPUT", string.Empty);
        var dumpsysTouchRaw = sections.GetValueOrDefault("DUMPSYS_TOUCH", string.Empty);

        var procByEvent = ParseProcBusInput(procInputRaw);
        ParseSysClassInput(sysClassRaw, procByEvent);
        var dumpsysTouchscreenNames = ExtractDumpsysTouchscreenNames(dumpsysTouchRaw);

        var builders = new Dictionary<string, MutableInput>(StringComparer.Ordinal);
        ParseGetEventLp(getEventRaw, builders);

        // 合并 /proc/bus/input/devices 或 /sys/class/input 中有但 getevent 未打开的节点（如权限拒绝）
        foreach (var (evPath, pmeta) in procByEvent)
        {
            if (!builders.TryGetValue(evPath, out var item))
            {
                var num = ExtractEventNumber(evPath);
                item = new MutableInput(evPath, num)
                {
                    Name = pmeta.Name,
                    Phys = pmeta.Phys,
                    SysfsPath = pmeta.Sysfs,
                    Handlers = pmeta.Handlers,
                    AccessError = string.IsNullOrWhiteSpace(getEventRaw) ? "getevent 未返回此节点" : "节点可能无打开权限",
                };
                builders[evPath] = item;
            }
            else
            {
                if (string.IsNullOrEmpty(item.Name)) item.Name = pmeta.Name;
                if (string.IsNullOrEmpty(item.Phys)) item.Phys = pmeta.Phys;
                if (string.IsNullOrEmpty(item.SysfsPath)) item.SysfsPath = pmeta.Sysfs;
                if (string.IsNullOrEmpty(item.Handlers)) item.Handlers = pmeta.Handlers;
            }
        }

        // 记录 getevent stderr 中针对特定 /dev/input/eventX 的打开失败原因
        foreach (var line in KernelBootParser.SplitLines(getEventRaw))
        {
            if (line.Contains("could not open", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            {
                if (EventTokenRegex().Match(line) is { Success: true } em)
                {
                    var p = "/dev/input/event" + em.Groups["num"].Value;
                    if (builders.TryGetValue(p, out var b))
                    {
                        b.AccessError = line.Trim();
                    }
                }
            }
        }

        var devices = builders.Values
            .Select(b => b.Build(dumpsysTouchscreenNames))
            .OrderBy(d => KindPriority(d.Kind))
            .ThenBy(d => d.EventNumber)
            .ToList();

        if (devices.Count == 0)
        {
            var st = KernelBootParser.ClassifyShellReadStatus(getEventRaw + "\n" + procInputRaw);
            var msg = st == DriverFieldStatus.PermissionDenied
                ? "当前权限无法读取 /dev/input 与 /proc/bus/input/devices"
                : "未枚举到 Input 设备";
            return new InputSnapshot(meta, st, msg, [], getEventRaw, procInputRaw);
        }

        var tpCount = devices.Count(d => d.Kind == InputDeviceKind.Touchscreen);
        var candCount = devices.Count(d => d.Kind == InputDeviceKind.TouchCandidate);
        var summary = $"共 {devices.Count} 个 Input 节点（主触摸屏 {tpCount} 个，触控候选 {candCount} 个）";
        return new InputSnapshot(meta, DriverFieldStatus.Available, summary, devices, getEventRaw, procInputRaw);
    }

    /// <summary>过滤实时 getevent 行：开启仅看触控/按键核心事件时，跳过高频 SYN_REPORT 与杂项 MSC，但完整原始流仍保存在缓冲中。</summary>
    public static bool PassesCoreTouchKeyFilter(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        return line.Contains("ABS_MT_POSITION", StringComparison.Ordinal)
               || line.Contains("ABS_MT_TRACKING_ID", StringComparison.Ordinal)
               || line.Contains("ABS_MT_SLOT", StringComparison.Ordinal)
               || line.Contains("ABS_X", StringComparison.Ordinal)
               || line.Contains("ABS_Y", StringComparison.Ordinal)
               || line.Contains("BTN_TOUCH", StringComparison.Ordinal)
               || line.Contains("EV_KEY", StringComparison.Ordinal)
               || line.Contains("EV_SW", StringComparison.Ordinal)
               || line.Contains("0035", StringComparison.Ordinal)
               || line.Contains("0036", StringComparison.Ordinal);
    }

    private static void ParseGetEventLp(string text, Dictionary<string, MutableInput> builders)
    {
        MutableInput? current = null;
        var inProps = false;

        foreach (var line in KernelBootParser.SplitLines(text))
        {
            if (AddDeviceRegex().Match(line) is { Success: true } am)
            {
                var path = am.Groups["path"].Value;
                var num = int.Parse(am.Groups["num"].Value, CultureInfo.InvariantCulture);
                current = new MutableInput(path, num);
                builders[path] = current;
                inProps = false;
                continue;
            }

            if (current is null) continue;

            if (GetEventNameRegex().Match(line) is { Success: true } nm)
            {
                current.Name = nm.Groups["name"].Value;
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed.StartsWith("input props:", StringComparison.OrdinalIgnoreCase))
            {
                inProps = true;
                continue;
            }

            if (trimmed.StartsWith("events:", StringComparison.OrdinalIgnoreCase))
            {
                inProps = false;
                continue;
            }

            if (inProps)
            {
                if (trimmed != "<none>" && trimmed.Length > 0 && !trimmed.StartsWith("could not", StringComparison.OrdinalIgnoreCase))
                {
                    current.Props.Add(trimmed);
                }

                continue;
            }

            if (trimmed.StartsWith("KEY ", StringComparison.Ordinal) || current.LastSection == "KEY")
            {
                if (trimmed.StartsWith("KEY ", StringComparison.Ordinal)) current.LastSection = "KEY";
                else if (trimmed.StartsWith("ABS ", StringComparison.Ordinal) || trimmed.StartsWith("SW ", StringComparison.Ordinal) || trimmed.StartsWith("REL ", StringComparison.Ordinal))
                {
                    current.LastSection = trimmed[..3].Trim();
                }

                if (current.LastSection == "KEY")
                {
                    current.HasKey = true;
                    if (trimmed.Contains("BTN_TOUCH", StringComparison.Ordinal)) current.HasBtnTouch = true;
                    if (trimmed.Contains("BTN_TOOL_FINGER", StringComparison.Ordinal)) current.HasToolFinger = true;
                }
            }

            if (trimmed.StartsWith("SW ", StringComparison.Ordinal))
            {
                current.LastSection = "SW";
                current.HasSw = true;
            }

            if (trimmed.StartsWith("ABS ", StringComparison.Ordinal) || current.LastSection == "ABS")
            {
                if (trimmed.StartsWith("ABS ", StringComparison.Ordinal)) current.LastSection = "ABS";
                if (trimmed.Contains("ABS_MT_SLOT", StringComparison.Ordinal) || trimmed.Contains("002f", StringComparison.OrdinalIgnoreCase))
                {
                    current.HasMtSlot = true;
                }

                if (AxisRangeRegex().Match(trimmed) is { Success: true } rm)
                {
                    var axis = rm.Groups["axis"].Value;
                    var range = $"{rm.Groups["min"].Value}..{rm.Groups["max"].Value}";
                    if (axis is "ABS_MT_POSITION_X" or "0035")
                    {
                        current.HasMtPosX = true;
                        current.AxisXRange = range;
                    }
                    else if (axis is "ABS_MT_POSITION_Y" or "0036")
                    {
                        current.HasMtPosY = true;
                        current.AxisYRange = range;
                    }
                    else if (axis is "ABS_X" or "0000")
                    {
                        current.HasSingleAbsX = true;
                        current.AxisXRange ??= range;
                    }
                    else if (axis is "ABS_Y" or "0001")
                    {
                        current.HasSingleAbsY = true;
                        current.AxisYRange ??= range;
                    }
                }
            }
        }
    }

    private static Dictionary<string, ProcInputMeta> ParseProcBusInput(string text)
    {
        var map = new Dictionary<string, ProcInputMeta>(StringComparer.Ordinal);
        if (KernelBootParser.ClassifyShellReadStatus(text) != DriverFieldStatus.Available)
        {
            return map;
        }

        string name = string.Empty, phys = string.Empty, sysfs = string.Empty, handlers = string.Empty;
        void CommitBlock()
        {
            if (EventTokenRegex().Match(handlers) is { Success: true } m)
            {
                var ev = "/dev/input/event" + m.Groups["num"].Value;
                map[ev] = new ProcInputMeta(name, phys, sysfs, handlers);
            }

            name = phys = sysfs = handlers = string.Empty;
        }

        foreach (var line in KernelBootParser.SplitLines(text))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                CommitBlock();
                continue;
            }

            if (line.StartsWith("N: Name=", StringComparison.Ordinal))
            {
                name = line["N: Name=".Length..].Trim().Trim('"');
            }
            else if (line.StartsWith("P: Phys=", StringComparison.Ordinal))
            {
                phys = line["P: Phys=".Length..].Trim();
            }
            else if (line.StartsWith("S: Sysfs=", StringComparison.Ordinal))
            {
                sysfs = line["S: Sysfs=".Length..].Trim();
            }
            else if (line.StartsWith("H: Handlers=", StringComparison.Ordinal))
            {
                handlers = line["H: Handlers=".Length..].Trim();
            }
        }

        CommitBlock();
        return map;
    }

    private static void ParseSysClassInput(string text, Dictionary<string, ProcInputMeta> map)
    {
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            // SYSIN\t<eventN>\t<name>\t<phys>\t<realpath>
            var parts = line.Split('\t');
            if (parts.Length < 5 || parts[0] != "SYSIN") continue;
            var evPath = "/dev/input/" + parts[1].Trim();
            if (!map.TryGetValue(evPath, out var existing))
            {
                map[evPath] = new ProcInputMeta(parts[2].Trim(), parts[3].Trim(), parts[4].Trim(), parts[1].Trim());
            }
            else
            {
                map[evPath] = new ProcInputMeta(
                    string.IsNullOrEmpty(existing.Name) ? parts[2].Trim() : existing.Name,
                    string.IsNullOrEmpty(existing.Phys) ? parts[3].Trim() : existing.Phys,
                    string.IsNullOrEmpty(existing.Sysfs) ? parts[4].Trim() : existing.Sysfs,
                    existing.Handlers);
            }
        }
    }

    private static HashSet<string> ExtractDumpsysTouchscreenNames(string text)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return names;

        string? currentName = null;
        foreach (var line in KernelBootParser.SplitLines(text))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Device ", StringComparison.Ordinal) && trimmed.Contains(':', StringComparison.Ordinal))
            {
                currentName = trimmed[(trimmed.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
            }
            else if (currentName is not null
                     && trimmed.StartsWith("Classes:", StringComparison.OrdinalIgnoreCase)
                     && trimmed.Contains("TOUCH_MT", StringComparison.OrdinalIgnoreCase)
                     && !trimmed.Contains("EXTERNAL", StringComparison.OrdinalIgnoreCase))
            {
                names.Add(currentName);
            }
        }

        return names;
    }

    private static int ExtractEventNumber(string eventPath) =>
        EventTokenRegex().Match(eventPath) is { Success: true } m
        && int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : 999;

    private static int KindPriority(InputDeviceKind kind) => kind switch
    {
        InputDeviceKind.Touchscreen => 0,
        InputDeviceKind.Touchpad => 1,
        InputDeviceKind.TouchCandidate => 2,
        InputDeviceKind.KeySwitch => 3,
        _ => 4,
    };

    private sealed record ProcInputMeta(string Name, string Phys, string Sysfs, string Handlers);

    private sealed class MutableInput(string eventPath, int eventNumber)
    {
        public string EventPath { get; } = eventPath;
        public int EventNumber { get; } = eventNumber;
        public string Name { get; set; } = string.Empty;
        public string Phys { get; set; } = string.Empty;
        public string SysfsPath { get; set; } = string.Empty;
        public string Handlers { get; set; } = string.Empty;
        public List<string> Props { get; } = [];
        public bool HasMtPosX { get; set; }
        public bool HasMtPosY { get; set; }
        public bool HasSingleAbsX { get; set; }
        public bool HasSingleAbsY { get; set; }
        public bool HasMtSlot { get; set; }
        public bool HasBtnTouch { get; set; }
        public bool HasToolFinger { get; set; }
        public bool HasKey { get; set; }
        public bool HasSw { get; set; }
        public string? AxisXRange { get; set; }
        public string? AxisYRange { get; set; }
        public string? AccessError { get; set; }
        public string LastSection { get; set; } = string.Empty;

        public InputDeviceEntry Build(HashSet<string> dumpsysTouchNames)
        {
            var hasDirect = Props.Any(p => p.Contains("INPUT_PROP_DIRECT", StringComparison.OrdinalIgnoreCase));
            var hasPointer = Props.Any(p => p.Contains("INPUT_PROP_POINTER", StringComparison.OrdinalIgnoreCase));
            var has2D = (HasMtPosX && HasMtPosY) || (HasSingleAbsX && HasSingleAbsY);
            var matchedDumpsys = !string.IsNullOrEmpty(Name) && dumpsysTouchNames.Contains(Name);

            InputDeviceKind kind;
            string reason;

            if (has2D && (hasDirect || matchedDumpsys))
            {
                kind = InputDeviceKind.Touchscreen;
                reason = hasDirect ? "MT/ABS 2D 轴 + INPUT_PROP_DIRECT" : "MT/ABS 2D 轴 + dumpsys TOUCH_MT";
            }
            else if (has2D && hasPointer && (HasToolFinger || HasBtnTouch))
            {
                kind = InputDeviceKind.Touchpad;
                reason = "2D 轴 + INPUT_PROP_POINTER";
            }
            else if (has2D)
            {
                // 例如 vivo_fp / vivo_ts_fp：具备 ABS_MT_POSITION_X/Y，但无 INPUT_PROP_DIRECT，标为触控候选以免误判为主屏
                kind = InputDeviceKind.TouchCandidate;
                reason = HasBtnTouch ? "2D 轴 + BTN_TOUCH（无 DIRECT 属性，触控候选）" : "仅上报 2D 坐标轴（无 DIRECT/BTN_TOUCH，如屏下指纹或虚拟触控）";
            }
            else if (HasKey || HasSw)
            {
                kind = InputDeviceKind.KeySwitch;
                reason = HasKey && HasSw ? "KEY + SW" : (HasSw ? "SW 开关/插孔" : "KEY 按键");
            }
            else
            {
                kind = InputDeviceKind.Other;
                reason = string.IsNullOrEmpty(AccessError) ? "其他事件源" : "受限节点";
            }

            return new InputDeviceEntry(
                EventPath: EventPath,
                EventNumber: EventNumber,
                Name: string.IsNullOrEmpty(Name) ? "（未命名）" : Name,
                Phys: string.IsNullOrEmpty(Phys) ? "—" : Phys,
                SysfsPath: string.IsNullOrEmpty(SysfsPath) ? "—" : SysfsPath,
                Handlers: string.IsNullOrEmpty(Handlers) ? $"event{EventNumber}" : Handlers,
                Kind: kind,
                ClassificationReason: reason,
                InputProps: [.. Props],
                HasMtSlot: HasMtSlot,
                HasBtnTouch: HasBtnTouch,
                AxisXRange: AxisXRange,
                AxisYRange: AxisYRange,
                AccessError: AccessError);
        }
    }
}
