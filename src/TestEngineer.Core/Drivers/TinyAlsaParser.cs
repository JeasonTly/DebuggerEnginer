using System.Globalization;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Drivers;

/// <summary>
/// 解析 ALSA 声卡与 PCM 拓扑（支持 /proc/asound 权限受限时从 /dev/snd 重建端点），
/// 识别 tinymix 两种 CLI 语法，解析控件列表/枚举详情、快照对比与结构化通路步骤。
/// </summary>
public static partial class TinyAlsaParser
{
    // /proc/asound/cards:  0 [ravelinqrdsndca]: ravelin-qrd-snd - ravelin-qrd-snd-card
    [GeneratedRegex(@"^\s*(?<id>\d+)\s*\[(?<short>[^\]]+)\]:\s*(?<rest>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex AsoundCardRegex();

    // /proc/asound/pcm: 00-00: MultiMedia1 (*) :  : playback 1 : capture 1
    [GeneratedRegex(@"^\s*(?<card>\d+)-(?<dev>\d+):\s*(?<name>[^:]+):(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex AsoundPcmRegex();

    // /dev/snd listing: crw-rw---- 1 system audio 116, 2 2026-11-24 23:10 pcmC0D0p  or  controlC0
    [GeneratedRegex(@"(?<perm>[cbdrwxst\-]{10})\s+\d+\s+(?<owner>\S+)\s+(?<group>\S+).*?\b(?<node>controlC(?<ccard>\d+)|pcmC(?<pcard>\d+)D(?<pdev>\d+)(?<pdir>[pc]))\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DevSndNodeRegex();

    // tinymix 空白对齐行: 12   ENUM   1   PRI_MI2S_RX Audio Mixer MultiMedia1   Off
    [GeneratedRegex(@"^\s*(?<id>\d+)\s+(?<type>BOOL|INT|ENUM|BYTE|IEC958)\s+(?<num>\d+)\s+(?<rest>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TinyMixControlRowRegex();

    // 结构化通路步骤: tinymix [-D 0] <id|"control name"> <value...>
    [GeneratedRegex(@"^(?:tinymix\s+)?(?:-D\s*(?<card>\d+)\s+)?(?<rest>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex RouteStepCommandRegex();

    public static TinyMixSyntax DetectSyntaxFromHelp(string? helpOutput)
    {
        if (string.IsNullOrWhiteSpace(helpOutput))
        {
            return TinyMixSyntax.Unknown;
        }

        // 新版 upstream tinyalsa 2.x 帮助包含 controls / contents / get / set 子命令说明
        if (helpOutput.Contains("controls", StringComparison.OrdinalIgnoreCase)
            && helpOutput.Contains("contents", StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(helpOutput, @"\bset\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            && Regex.IsMatch(helpOutput, @"\bget\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return TinyMixSyntax.Subcommand;
        }

        // 传统 Android AOSP tinymix: tinymix [options] [control name/#] [value to set]
        if (helpOutput.Contains("[control", StringComparison.OrdinalIgnoreCase)
            || helpOutput.Contains("--tabs-only", StringComparison.OrdinalIgnoreCase)
            || helpOutput.Contains("-D", StringComparison.Ordinal))
        {
            return TinyMixSyntax.LegacyPositional;
        }

        return TinyMixSyntax.Unknown;
    }

    public static AudioSnapshot ParseAudioSnapshot(
        DriverCaptureMeta meta,
        string? rawOutput,
        string? tinyMixPath)
    {
        var sections = KernelBootParser.SplitMarkedSections(rawOutput);
        var cardsRaw = sections.GetValueOrDefault("ASOUND_CARDS", string.Empty);
        var pcmRaw = sections.GetValueOrDefault("ASOUND_PCM", string.Empty);
        var devSndRaw = sections.GetValueOrDefault("DEV_SND", string.Empty);
        var helpRaw = sections.GetValueOrDefault("TINYMIX_HELP", string.Empty);

        var cardsStatus = KernelBootParser.ClassifyShellReadStatus(cardsRaw);
        var cards = new Dictionary<int, SoundCardEntry>();
        var endpoints = new Dictionary<(int Card, int Dev), MutablePcm>();

        if (cardsStatus == DriverFieldStatus.Available)
        {
            foreach (var line in KernelBootParser.SplitLines(cardsRaw))
            {
                if (AsoundCardRegex().Match(line) is { Success: true } cm)
                {
                    var id = int.Parse(cm.Groups["id"].Value, CultureInfo.InvariantCulture);
                    var sname = cm.Groups["short"].Value.Trim();
                    var lpart = cm.Groups["rest"].Value.Trim();
                    cards[id] = new SoundCardEntry(id, sname, lpart, "/proc/asound/cards");
                }
            }
        }

        if (KernelBootParser.ClassifyShellReadStatus(pcmRaw) == DriverFieldStatus.Available)
        {
            foreach (var line in KernelBootParser.SplitLines(pcmRaw))
            {
                if (AsoundPcmRegex().Match(line) is { Success: true } pm)
                {
                    var c = int.Parse(pm.Groups["card"].Value, CultureInfo.InvariantCulture);
                    var d = int.Parse(pm.Groups["dev"].Value, CultureInfo.InvariantCulture);
                    var name = pm.Groups["name"].Value.Trim();
                    var rest = pm.Groups["rest"].Value;
                    var ep = GetOrAddEndpoint(endpoints, c, d);
                    ep.Name = name;
                    if (rest.Contains("playback", StringComparison.OrdinalIgnoreCase)) ep.Playback = true;
                    if (rest.Contains("capture", StringComparison.OrdinalIgnoreCase)) ep.Capture = true;
                }
            }
        }

        // 从 /dev/snd 补充设备节点路径与权限，并在 /proc/asound 被拒时自动重建声卡与 PCM 列表！
        foreach (var line in KernelBootParser.SplitLines(devSndRaw))
        {
            if (DevSndNodeRegex().Match(line.Trim()) is not { Success: true } dm) continue;
            var perm = $"{dm.Groups["perm"].Value} {dm.Groups["owner"].Value}:{dm.Groups["group"].Value}";
            var node = dm.Groups["node"].Value;

            if (dm.Groups["ccard"].Success)
            {
                var cid = int.Parse(dm.Groups["ccard"].Value, CultureInfo.InvariantCulture);
                if (!cards.ContainsKey(cid))
                {
                    cards[cid] = new SoundCardEntry(cid, $"card{cid}", $"由 /dev/snd/controlC{cid} 推断（/proc/asound 受限）", "/dev/snd");
                }
            }
            else if (dm.Groups["pcard"].Success)
            {
                var cid = int.Parse(dm.Groups["pcard"].Value, CultureInfo.InvariantCulture);
                var did = int.Parse(dm.Groups["pdev"].Value, CultureInfo.InvariantCulture);
                var isPlay = dm.Groups["pdir"].Value == "p";
                if (!cards.ContainsKey(cid))
                {
                    cards[cid] = new SoundCardEntry(cid, $"card{cid}", $"由 /dev/snd 推断", "/dev/snd");
                }

                var ep = GetOrAddEndpoint(endpoints, cid, did);
                if (string.IsNullOrEmpty(ep.Name)) ep.Name = $"pcmC{cid}D{did}";
                ep.Permissions = perm;
                if (isPlay)
                {
                    ep.Playback = true;
                    ep.PlaybackNode = "/dev/snd/" + node;
                }
                else
                {
                    ep.Capture = true;
                    ep.CaptureNode = "/dev/snd/" + node;
                }
            }
        }

        var syntax = string.IsNullOrWhiteSpace(tinyMixPath) ? TinyMixSyntax.Unknown : DetectSyntaxFromHelp(helpRaw);
        var builtCards = cards.Values.OrderBy(c => c.CardId).ToList();
        var builtEndpoints = endpoints.Values
            .OrderBy(e => e.Card)
            .ThenBy(e => e.Dev)
            .Select(e => e.Build())
            .ToList();

        var effectiveStatus = builtCards.Count > 0 ? DriverFieldStatus.Available : cardsStatus;

        return new AudioSnapshot(
            Meta: meta,
            CardsStatus: effectiveStatus,
            DetectedSyntax: syntax,
            TinyMixPath: tinyMixPath,
            Cards: builtCards,
            Endpoints: builtEndpoints,
            DevSndListing: devSndRaw.Trim(),
            RawOutput: rawOutput ?? string.Empty);
    }

    public static (DriverFieldStatus Status, IReadOnlyList<TinyMixControl> Controls) ParseTinyMixControls(
        int cardId,
        string? rawOutput,
        IReadOnlyDictionary<int, string>? baselineByCtlId = null)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return (DriverFieldStatus.Empty, []);
        }

        if (rawOutput.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || rawOutput.Contains("Failed to open mixer", StringComparison.OrdinalIgnoreCase))
        {
            return (DriverFieldStatus.PermissionDenied, []);
        }

        var list = new List<TinyMixControl>();
        foreach (var line in KernelBootParser.SplitLines(rawOutput))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("Mixer name:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Number of controls:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("ctl\t", StringComparison.OrdinalIgnoreCase)
                || line.TrimStart().StartsWith("ctl ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 优先识别 --tabs-only 制表符分隔格式: id \t type \t num \t name \t value...
            var tabCols = line.Split('\t');
            if (tabCols.Length >= 4
                && int.TryParse(tabCols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tid)
                && int.TryParse(tabCols[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tnum))
            {
                var ttype = tabCols[1].Trim();
                var tname = tabCols[3].Trim();
                var tval = tabCols.Length >= 5 ? string.Join(" ", tabCols.Skip(4)).Trim() : string.Empty;
                var (cleanVal, inlineRange) = SplitValueAndRange(tval);
                string? baseVal = null;
                baselineByCtlId?.TryGetValue(tid, out baseVal);

                list.Add(new TinyMixControl(cardId, tid, ttype, tnum, tname, cleanVal, [], inlineRange, baseVal));
                continue;
            }

            // 兼容无 -t 空白列格式（通过连续两个及以上空格切分 Name 与 Value）
            if (TinyMixControlRowRegex().Match(line) is { Success: true } m)
            {
                var id = int.Parse(m.Groups["id"].Value, CultureInfo.InvariantCulture);
                var type = m.Groups["type"].Value;
                var num = int.Parse(m.Groups["num"].Value, CultureInfo.InvariantCulture);
                var rest = m.Groups["rest"].Value;

                string name;
                string val;
                var sepMatch = Regex.Match(rest, @"^(?<n>.+?)\s{2,}(?<v>.+)$", RegexOptions.CultureInvariant);
                if (sepMatch.Success)
                {
                    name = sepMatch.Groups["n"].Value.Trim();
                    val = sepMatch.Groups["v"].Value.Trim();
                }
                else
                {
                    name = rest.Trim();
                    val = string.Empty;
                }

                var (cleanVal, inlineRange) = SplitValueAndRange(val);
                string? baseVal = null;
                baselineByCtlId?.TryGetValue(id, out baseVal);

                list.Add(new TinyMixControl(cardId, id, type, num, name, cleanVal, [], inlineRange, baseVal));
            }
        }

        return list.Count > 0
            ? (DriverFieldStatus.Available, list)
            : (DriverFieldStatus.UnrecognizedFormat, []);
    }

    /// <summary>
    /// 解析单个控件详情输出（如 <c>tinymix -D 0 12</c> 或 <c>tinymix -D 0 get 12</c>）：
    /// 提取当前值、ENUM 全部候选项（带 <c>&gt;</c> 标记当前项）以及 INT 范围（<c>(range 0->84)</c>）。
    /// </summary>
    public static TinyMixControl EnrichControlDetail(TinyMixControl summary, string? detailOutput)
    {
        if (string.IsNullOrWhiteSpace(detailOutput)) return summary;

        var enums = new List<string>();
        string? currentVal = null;
        string? rangeHint = summary.RangeHint;

        // 示例: Speaker Switch: >Off On   或   RX1 Mix Digital Volume: 84 (range 0->124)
        foreach (var rawLine in KernelBootParser.SplitLines(detailOutput))
        {
            var colon = rawLine.IndexOf(':', StringComparison.Ordinal);
            var body = colon >= 0 ? rawLine[(colon + 1)..].Trim() : rawLine.Trim();
            if (body.Length == 0) continue;

            var rangeMatch = Regex.Match(body, @"\(range\s+[^)]+\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (rangeMatch.Success)
            {
                rangeHint = rangeMatch.Value;
                var before = body[..rangeMatch.Index].Trim();
                if (!string.IsNullOrEmpty(before)) currentVal = before;
            }

            if (summary.ControlType.Equals("ENUM", StringComparison.OrdinalIgnoreCase))
            {
                // 制表符分隔（若加了 -t）或按词/枚举标记 '>' 解析
                var tabTokens = body.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var rawTokens = tabTokens.Length > 1
                    ? tabTokens
                    : body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                if (rawTokens.Length == 1 && body.Contains('>', StringComparison.Ordinal))
                {
                    rawTokens = body.Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (rawTokens.Length == 1)
                    {
                        rawTokens = body.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    }
                }

                foreach (var tok in rawTokens)
                {
                    if (tok.StartsWith('>') && tok.Length > 1)
                    {
                        var clean = tok[1..].Trim();
                        enums.Add(clean);
                        currentVal = clean;
                    }
                    else
                    {
                        enums.Add(tok.Trim());
                    }
                }
            }
            else if (summary.ControlType.Equals("BOOL", StringComparison.OrdinalIgnoreCase))
            {
                enums.AddRange(["Off", "On"]);
                if (body is "0" or "Off") currentVal = "Off";
                else if (body is "1" or "On") currentVal = "On";
                else currentVal = body;
            }
            else if (currentVal is null)
            {
                currentVal = body;
            }
        }

        return summary with
        {
            CurrentValue = currentVal ?? summary.CurrentValue,
            EnumOptions = enums.Distinct(StringComparer.Ordinal).ToList(),
            RangeHint = rangeHint,
        };
    }

    /// <summary>
    /// 按声卡身份 + (Name, ControlType, NumValues) 对比两份快照，避免跨重启后因同值重排或控件微调误配，同名歧义仅标注不自动改写。
    /// </summary>
    public static IReadOnlyList<TinyMixControl> CompareSnapshots(
        IReadOnlyList<TinyMixControl> baseline,
        IReadOnlyList<TinyMixControl> current)
    {
        var baseGroups = baseline
            .GroupBy(c => (c.CardId, c.Name, c.ControlType, c.NumValues))
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = new List<TinyMixControl>(current.Count);
        foreach (var item in current)
        {
            var key = (item.CardId, item.Name, item.ControlType, item.NumValues);
            if (!baseGroups.TryGetValue(key, out var matches))
            {
                result.Add(item with { BaselineValue = "（新增控件）" });
                continue;
            }

            if (matches.Count == 1)
            {
                result.Add(item with { BaselineValue = matches[0].CurrentValue });
            }
            else
            {
                // 同名控件多实例：优先按相同 CtlId 对齐，否则标注同名多实例基准
                var exactId = matches.FirstOrDefault(m => m.CtlId == item.CtlId) ?? matches[0];
                result.Add(item with { BaselineValue = exactId.CurrentValue });
            }
        }

        return result;
    }

    /// <summary>
    /// 解析并校验前置音频通路步骤（仅允许结构化 tinymix 赋值语句，拒绝含管道/分号/重定向的自由 shell 命令）。
    /// </summary>
    public static (bool IsValid, string? ValidationError, IReadOnlyList<AudioRouteStep> Steps) ParseRouteSteps(
        int defaultCardId,
        IEnumerable<string> rawLines)
    {
        var steps = new List<AudioRouteStep>();
        var lineNo = 0;

        foreach (var raw in rawLines)
        {
            lineNo++;
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.IndexOfAny([';', '|', '&', '>', '<', '`', '$']) >= 0)
            {
                return (false, $"第 {lineNo} 行包含复合 shell 元字符（{trimmed}）。Audio 通路事务仅支持单条 tinymix 控件赋值以保证原值回滚；复杂脚本请在下方驱动终端执行。", []);
            }

            var tokens = TokenizeRespectingQuotes(trimmed);
            if (tokens.Count == 0) continue;

            var idx = 0;
            if (tokens[idx].Equals("tinymix", StringComparison.OrdinalIgnoreCase))
            {
                idx++;
            }

            var card = defaultCardId;
            if (idx + 1 < tokens.Count && tokens[idx] is "-D" or "--device")
            {
                if (!int.TryParse(tokens[idx + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out card))
                {
                    return (false, $"第 {lineNo} 行声卡编号无效：{tokens[idx + 1]}", []);
                }

                idx += 2;
            }

            if (idx < tokens.Count && tokens[idx].Equals("set", StringComparison.OrdinalIgnoreCase))
            {
                idx++;
            }

            if (tokens.Count - idx < 2)
            {
                return (false, $"第 {lineNo} 行缺少目标控件或目标值（格式示例：tinymix -D 0 12 On 或 \"Speaker Switch\" 1）。", []);
            }

            var targetCtl = tokens[idx];
            var targetVal = string.Join(" ", tokens.Skip(idx + 1));
            steps.Add(new AudioRouteStep(card, targetCtl, targetVal));
        }

        return (true, null, steps);
    }

    internal static List<string> TokenizeRespectingQuotes(string line)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        char? quote = null;

        foreach (var ch in line)
        {
            if (quote is not null)
            {
                if (ch == quote) quote = null;
                else cur.Append(ch);
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0)
                {
                    list.Add(cur.ToString());
                    cur.Clear();
                }

                continue;
            }

            cur.Append(ch);
        }

        if (cur.Length > 0) list.Add(cur.ToString());
        return list;
    }

    private static (string CleanVal, string? RangeHint) SplitValueAndRange(string rawVal)
    {
        var idx = rawVal.IndexOf("(range ", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return (rawVal, null);
        return (rawVal[..idx].Trim(), rawVal[idx..].Trim());
    }

    private static MutablePcm GetOrAddEndpoint(Dictionary<(int Card, int Dev), MutablePcm> map, int card, int dev)
    {
        if (!map.TryGetValue((card, dev), out var ep))
        {
            ep = new MutablePcm { Card = card, Dev = dev };
            map[(card, dev)] = ep;
        }

        return ep;
    }

    private sealed class MutablePcm
    {
        public int Card { get; init; }
        public int Dev { get; init; }
        public string Name { get; set; } = string.Empty;
        public bool Playback { get; set; }
        public bool Capture { get; set; }
        public string? PlaybackNode { get; set; }
        public string? CaptureNode { get; set; }
        public string Permissions { get; set; } = string.Empty;

        public PcmEndpointEntry Build() => new(
            CardId: Card,
            DeviceId: Dev,
            Name: string.IsNullOrEmpty(Name) ? $"PCM {Card}:{Dev}" : Name,
            SupportsPlayback: Playback,
            SupportsCapture: Capture,
            PlaybackNode: PlaybackNode ?? (Playback ? $"/dev/snd/pcmC{Card}D{Dev}p" : null),
            CaptureNode: CaptureNode ?? (Capture ? $"/dev/snd/pcmC{Card}D{Dev}c" : null),
            PermissionsNote: string.IsNullOrEmpty(Permissions) ? "—" : Permissions);
    }
}
