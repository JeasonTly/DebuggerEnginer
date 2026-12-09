using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.DeviceTests;

public static partial class DeviceTestKinds
{
    public const string SampleWire = "sample";

    public static string ToWire(this DeviceTestType type) => type switch
    {
        DeviceTestType.SampleOnly => SampleWire,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    public static bool TryParseType(string? wire, out DeviceTestType type)
    {
        if (string.Equals(wire, SampleWire, StringComparison.Ordinal))
        {
            type = DeviceTestType.SampleOnly;
            return true;
        }

        type = default;
        return false;
    }

    public static string TypeLabel(DeviceTestType type) => type switch
    {
        DeviceTestType.SampleOnly => "仅采样",
        _ => type.ToString(),
    };

    public static DeviceTestStatus ParseStatus(string? wire) => wire switch
    {
        "starting" => DeviceTestStatus.Starting,
        "running" => DeviceTestStatus.Running,
        "finishing" => DeviceTestStatus.Finishing,
        "completed" => DeviceTestStatus.Completed,
        "stopped" => DeviceTestStatus.Stopped,
        "guard_stopped" => DeviceTestStatus.GuardStopped,
        "failed" => DeviceTestStatus.Failed,
        _ => DeviceTestStatus.Unknown,
    };

    public static string ToWire(this DeviceTestStatus status) => status switch
    {
        DeviceTestStatus.Starting => "starting",
        DeviceTestStatus.Running => "running",
        DeviceTestStatus.Finishing => "finishing",
        DeviceTestStatus.Completed => "completed",
        DeviceTestStatus.Stopped => "stopped",
        DeviceTestStatus.GuardStopped => "guard_stopped",
        DeviceTestStatus.Failed => "failed",
        _ => "unknown",
    };

    public static bool IsTerminal(DeviceTestStatus status) => status is
        DeviceTestStatus.Completed or
        DeviceTestStatus.Stopped or
        DeviceTestStatus.GuardStopped or
        DeviceTestStatus.Failed;

    /// <summary>有结果文件时以结果为准，避免 state 还停在 running。</summary>
    public static DeviceTestStatus ResolveStatus(DeviceTestStatus state, DeviceTestStatus? result) =>
        result is DeviceTestStatus.Completed or DeviceTestStatus.Stopped or DeviceTestStatus.GuardStopped or DeviceTestStatus.Failed
            ? result.Value
            : state;

    public static bool IsValidRunId(string? runId) =>
        !string.IsNullOrEmpty(runId) && RunIdRegex().IsMatch(runId);

    [GeneratedRegex(@"^\d{8}-\d{6}-[0-9a-fA-F]{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex RunIdRegex();
}
