using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Drivers;

/// <summary>
/// 解析 I²C 与 SPI sysfs 只读拓扑，区分控制器/MUX/从设备、独立属性权限状态与反向父链节点归属。
/// </summary>
public static partial class BusDeviceParser
{
    // i2c client ID: 0-0028, 2-0038, 10-001a (也有 0-1050 10-bit 地址)
    [GeneratedRegex(@"^(?<bus>\d+)-(?<addr>[0-9a-fA-F]{4})$", RegexOptions.CultureInvariant)]
    private static partial Regex I2cClientIdRegex();

    // i2c adapter ID: i2c-0, i2c-10
    [GeneratedRegex(@"^i2c-(?<bus>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex I2cAdapterIdRegex();

    // spi client ID: spi0.0, spi1.2
    [GeneratedRegex(@"^spi(?<bus>\d+)\.(?<cs>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SpiClientIdRegex();

    // spi master ID: spi0, spi1
    [GeneratedRegex(@"^spi(?<bus>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SpiMasterIdRegex();

    public static BusDeviceSnapshot Parse(DriverCaptureMeta meta, string? rawOutput)
    {
        var sections = KernelBootParser.SplitMarkedSections(rawOutput);
        var busRaw = sections.GetValueOrDefault("BUS_ITEMS", string.Empty);
        var classRaw = sections.GetValueOrDefault("CLASS_NODES", string.Empty);
        var devNodesRaw = sections.GetValueOrDefault("DEV_NODES", string.Empty);

        var devNodes = ParseActualDevNodes(devNodesRaw);
        var classNodes = ParseClassNodes(classRaw, devNodes);

        var busStatus = KernelBootParser.ClassifyShellReadStatus(busRaw);
        var rawItems = new List<RawBusItem>();
        foreach (var line in KernelBootParser.SplitLines(busRaw))
        {
            // ITEM\t<bus>\t<id>\t<realpath>\t<drv_state>\t<drv_name>\t<name_raw>\t<modalias_raw>\t<compat_raw>
            var parts = line.Split('\t');
            if (parts.Length < 9 || parts[0] != "ITEM") continue;

            var busKind = parts[1].Equals("spi", StringComparison.OrdinalIgnoreCase)
                ? DriverBusKind.Spi
                : DriverBusKind.I2c;
            var id = parts[2].Trim();
            if (string.IsNullOrEmpty(id)) continue;

            rawItems.Add(new RawBusItem(
                Bus: busKind,
                Id: id,
                RealPath: NormalizeSysfsPath(parts[3].Trim()),
                DriverState: parts[4].Trim(),
                DriverName: parts[5].Trim(),
                NameField: parts[6],
                ModaliasField: parts[7],
                CompatField: parts[8]));
        }

        if (rawItems.Count == 0)
        {
            var (status, message) = busStatus switch
            {
                DriverFieldStatus.PermissionDenied => (busStatus, "无权限枚举总线。请确认当前 shell 权限后重新扫描。"),
                DriverFieldStatus.Available => (DriverFieldStatus.UnrecognizedFormat, "无法识别总线扫描结果。请查看原始诊断输出。"),
                _ => (busStatus, "未发现已注册的 I²C / SPI sysfs 设备。"),
            };
            return new BusDeviceSnapshot(meta, status, message, [], rawOutput ?? string.Empty);
        }

        // 将所有总线设备的真实 sysfs 路径按长度降序排列，以便子节点匹配最近的具体祖先（处理 MUX / MFD 多层设备）
        var candidatesByDepth = rawItems
            .Where(x => !string.IsNullOrEmpty(x.RealPath))
            .OrderByDescending(x => x.RealPath.Length)
            .ToList();

        var attributedByBusKey = new Dictionary<string, List<AssociatedNodeEntry>>(StringComparer.Ordinal);
        var seenNodePerDevice = new HashSet<string>(StringComparer.Ordinal);

        foreach (var cnode in classNodes)
        {
            if (string.IsNullOrEmpty(cnode.RealSysfsPath)) continue;

            // 查找路径前缀匹配的最深总线设备（必须匹配完整路径段边界 '/'）
            var matched = candidatesByDepth.Where(b => IsAncestorOrSamePath(b.RealPath, cnode.RealSysfsPath)).ToList();
            if (matched.Count == 0) continue;

            // 优先归属到具体的 Client 外设；若路径只落在 Adapter 上但中间存在未展开段，标记归属待核
            var best = matched[0];
            var confirmed = best.RealPath.Length > 0
                            && (best.Id.Contains('-', StringComparison.Ordinal) && !best.Id.StartsWith("i2c-", StringComparison.Ordinal)
                                || SpiClientIdRegex().IsMatch(best.Id));

            var mapKey = $"{best.Bus}:{best.Id}";
            var dedupKey = $"{mapKey}|{cnode.RealSysfsPath}";
            if (!seenNodePerDevice.Add(dedupKey)) continue;

            if (!attributedByBusKey.TryGetValue(mapKey, out var list))
            {
                list = [];
                attributedByBusKey[mapKey] = list;
            }

            list.Add(new AssociatedNodeEntry(
                DisplayPath: cnode.DevPath ?? $"{cnode.Subsystem}:{cnode.NodeName}",
                Subsystem: cnode.Subsystem,
                DevNodePath: cnode.DevPath,
                SysfsPath: cnode.RealSysfsPath,
                AttributionConfirmed: confirmed));
        }

        var entries = new List<BusDeviceEntry>(rawItems.Count);
        foreach (var item in rawItems)
        {
            var (role, busNum, addrOrCs) = ClassifyRoleAndAddress(item.Bus, item.Id, item.RealPath);
            var (nameVal, nameSt) = ParseSingleAttribute(item.NameField);
            var (modVal, modSt) = ParseSingleAttribute(item.ModaliasField);
            var (compatList, compatSt) = ParseCompatAttribute(item.CompatField);

            var bindingState = item.DriverState switch
            {
                "BOUND" when !string.IsNullOrEmpty(item.DriverName) => DriverBindingState.Bound,
                "DENIED" => DriverBindingState.UnknownAccessDenied,
                _ => DriverBindingState.Unbound,
            };

            var mapKey = $"{item.Bus}:{item.Id}";
            var nodes = attributedByBusKey.GetValueOrDefault(mapKey) ?? [];
            if (item.Bus == DriverBusKind.Spi && SpiClientIdRegex().IsMatch(item.Id))
            {
                var devPath = "/dev/" + item.Id.Replace("spi", "spidev", StringComparison.Ordinal);
                if (devNodes.Contains(devPath) && !nodes.Any(n => n.DevNodePath == devPath))
                {
                    nodes.Add(new AssociatedNodeEntry(devPath, "spidev", devPath, string.Empty, AttributionConfirmed: false));
                }
            }

            entries.Add(new BusDeviceEntry(
                Bus: item.Bus,
                Role: role,
                DeviceId: item.Id,
                BusNumber: busNum,
                AddressOrChipSelect: addrOrCs,
                SysfsRealPath: item.RealPath,
                Name: nameVal,
                NameStatus: nameSt,
                Modalias: modVal,
                ModaliasStatus: modSt,
                Compatibles: compatList,
                CompatibleStatus: compatSt,
                DriverName: item.DriverName,
                BindingState: bindingState,
                Nodes: nodes.OrderBy(n => n.DisplayPath, StringComparer.Ordinal).ToList()));
        }

        var sorted = entries
            .OrderBy(e => e.Bus)
            .ThenBy(e => e.Role == DriverBusRole.Client ? 0 : 1)
            .ThenBy(e => int.TryParse(e.BusNumber, out var n) ? n : 999)
            .ThenBy(e => e.DeviceId, StringComparer.Ordinal)
            .ToList();

        var clientCount = sorted.Count(x => x.Role == DriverBusRole.Client);
        var unboundCount = sorted.Count(x => x.Role == DriverBusRole.Client && x.BindingState == DriverBindingState.Unbound);
        var summary = $"共枚举 {sorted.Count} 项（外设 {clientCount} 个，其中未绑定驱动 {unboundCount} 个）";
        if (busStatus == DriverFieldStatus.PermissionDenied)
        {
            summary += "。部分总线权限受限。";
        }

        return new BusDeviceSnapshot(meta, DriverFieldStatus.Available, summary, sorted, rawOutput ?? string.Empty);
    }

    internal static string NormalizeSysfsPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            if (p == ".") continue;
            if (p == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(p);
        }

        return "/" + string.Join('/', stack);
    }

    private static bool IsAncestorOrSamePath(string ancestor, string target)
    {
        if (string.Equals(ancestor, target, StringComparison.Ordinal)) return true;
        return target.StartsWith(ancestor + "/", StringComparison.Ordinal);
    }

    private static (DriverBusRole Role, string? BusNum, string? AddrOrCs) ClassifyRoleAndAddress(
        DriverBusKind bus,
        string id,
        string realPath)
    {
        if (bus == DriverBusKind.I2c)
        {
            if (I2cClientIdRegex().Match(id) is { Success: true } cm)
            {
                return (DriverBusRole.Client, cm.Groups["bus"].Value, "0x" + cm.Groups["addr"].Value.ToLowerInvariant());
            }

            if (I2cAdapterIdRegex().Match(id) is { Success: true } am)
            {
                var isMux = realPath.Contains("i2c-mux", StringComparison.OrdinalIgnoreCase)
                            || CountI2cSegments(realPath) >= 2;
                return (isMux ? DriverBusRole.MuxChannel : DriverBusRole.Adapter, am.Groups["bus"].Value, null);
            }

            return (DriverBusRole.Client, null, null);
        }

        if (SpiClientIdRegex().Match(id) is { Success: true } sm)
        {
            return (DriverBusRole.Client, sm.Groups["bus"].Value, "CS" + sm.Groups["cs"].Value);
        }

        if (SpiMasterIdRegex().Match(id) is { Success: true } mm)
        {
            return (DriverBusRole.Adapter, mm.Groups["bus"].Value, null);
        }

        return (DriverBusRole.Client, null, null);
    }

    private static int CountI2cSegments(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Count(seg => I2cAdapterIdRegex().IsMatch(seg));

    private static (string Value, DriverFieldStatus Status) ParseSingleAttribute(string encoded)
    {
        var trimmed = encoded.Trim();
        if (trimmed == "__DENIED__" || trimmed.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, DriverFieldStatus.PermissionDenied);
        }

        if (trimmed == "__MISSING__" || trimmed.Contains("No such file", StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, DriverFieldStatus.NotProvided);
        }

        if (trimmed.Length == 0 || trimmed == "__EMPTY__")
        {
            return (string.Empty, DriverFieldStatus.Empty);
        }

        return (trimmed, DriverFieldStatus.Available);
    }

    private static (IReadOnlyList<string> Values, DriverFieldStatus Status) ParseCompatAttribute(string encoded)
    {
        var (val, st) = ParseSingleAttribute(encoded);
        if (st != DriverFieldStatus.Available) return ([], st);
        var list = val.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return list.Count == 0 ? ([], DriverFieldStatus.Empty) : (list, DriverFieldStatus.Available);
    }

    private static HashSet<string> ParseActualDevNodes(string raw)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in KernelBootParser.SplitLines(raw))
        {
            var p = line.Trim();
            if (p.StartsWith("/dev/", StringComparison.Ordinal))
            {
                set.Add(p);
            }
        }

        return set;
    }

    private static List<RawClassNode> ParseClassNodes(string raw, HashSet<string> actualDevNodes)
    {
        var list = new List<RawClassNode>();
        foreach (var line in KernelBootParser.SplitLines(raw))
        {
            // NODE\t<subsys>\t<name>\t<realpath>\t<devname_from_uevent>
            var parts = line.Split('\t');
            if (parts.Length < 5 || parts[0] != "NODE") continue;
            var subsys = parts[1].Trim();
            var name = parts[2].Trim();
            var real = NormalizeSysfsPath(parts[3].Trim());
            var ueventDev = parts[4].Trim();

            string? resolvedDev = null;
            if (!string.IsNullOrEmpty(ueventDev))
            {
                var candidate = "/dev/" + ueventDev.TrimStart('/');
                resolvedDev = actualDevNodes.Count == 0 || actualDevNodes.Contains(candidate) ? candidate : candidate;
            }
            else if (subsys == "input" && name.StartsWith("event", StringComparison.Ordinal))
            {
                resolvedDev = "/dev/input/" + name;
            }
            else if (subsys == "sound")
            {
                resolvedDev = "/dev/snd/" + name;
            }
            else if (actualDevNodes.Contains("/dev/" + name))
            {
                resolvedDev = "/dev/" + name;
            }

            list.Add(new RawClassNode(subsys, name, real, resolvedDev));
        }

        return list;
    }

    private sealed record RawBusItem(
        DriverBusKind Bus,
        string Id,
        string RealPath,
        string DriverState,
        string DriverName,
        string NameField,
        string ModaliasField,
        string CompatField);

    private sealed record RawClassNode(
        string Subsystem,
        string NodeName,
        string RealSysfsPath,
        string? DevPath);
}
