using System.Text;
using System.Text.Json;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests.Agent;

/// <summary>安装、版本检查和启停手机端测试组件。长跑由运行器里的 agent.sh 看护。</summary>
public static class DeviceAgentClient
{
    public const string PackageName = DeviceTestPaths.AgentPackage;

    public static string? FindApk(IEnumerable<string>? startDirectories = null)
    {
        var starts = (startDirectories ?? [AppContext.BaseDirectory, Environment.CurrentDirectory])
            .Select(Path.GetFullPath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in starts)
        {
            var directory = new DirectoryInfo(start);
            for (var depth = 0; directory is not null && depth <= 8; depth++, directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "tools", "device-agent", "te-agent.apk");
                if (seen.Add(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public static string PlanBase64(string? planJson)
    {
        var json = string.IsNullOrWhiteSpace(planJson) ? "{}" : planJson.Trim();
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>启动参数。运行器里的 agent.sh 使用同一组 extra。</summary>
    public static string BuildLaunchShell(string runId, string module, string planJson, long deadlineElapsedMs, string lang)
    {
        return "am start -n " + PackageName + "/.LaunchActivity"
            + " --es run_id " + ShellQuote.Quote(runId)
            + " --es module " + ShellQuote.Quote(module)
            + " --es plan_b64 " + ShellQuote.Quote(PlanBase64(planJson))
            + " --el deadline_elapsed_ms " + deadlineElapsedMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " --es lang " + ShellQuote.Quote(string.IsNullOrWhiteSpace(lang) ? "zh" : lang);
    }

    public static string BuildStopShell(string runId)
    {
        return "am broadcast -n " + PackageName + "/.CommandReceiver -a " + PackageName + ".CMD"
            + " --es run_id " + ShellQuote.Quote(runId)
            + " --es cmd stop";
    }

    /// <summary>安装输出里能认出的失败。成功返回 null。</summary>
    public static string? ExplainInstall(string? output)
    {
        var text = output ?? string.Empty;
        if (text.Contains("Success", StringComparison.Ordinal))
        {
            return null;
        }

        if (text.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.Ordinal))
        {
            return Loc.T("手机上的测试组件比安装包新，没有覆盖。");
        }

        if (text.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.Ordinal)
            || text.Contains("INSTALL_FAILED_ABORTED", StringComparison.Ordinal)
            || text.Contains("INSTALL_CANCELED_BY_USER", StringComparison.Ordinal))
        {
            return Loc.T("手机拒绝了安装。请在手机上允许 USB 安装后再试。");
        }

        return Loc.T("手机端组件没有装上。");
    }

    public static IReadOnlyList<DeviceTestMetric> ResultMetrics(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var list = new List<DeviceTestMetric>();
            Add(list, Loc.T("手机端模块"), Text(root, "module"));
            Add(list, Loc.T("手机端状态"), Text(root, "status"));
            Add(list, Loc.T("手机端结束原因"), Text(root, "reason"));
            var error = Text(root, "lastError");
            if (!string.IsNullOrWhiteSpace(error))
            {
                Add(list, Loc.T("手机端错误"), Trim(error, 120));
            }

            if (root.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in summary.EnumerateObject())
                {
                    if (list.Count >= 16)
                    {
                        break;
                    }

                    var value = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number => prop.Value.GetRawText(),
                        JsonValueKind.True => "1",
                        JsonValueKind.False => "0",
                        _ => null,
                    };
                    Add(list, prop.Name, Trim(value, 80));
                }
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void Add(List<DeviceTestMetric> list, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            list.Add(new DeviceTestMetric(label, value));
        }
    }

    private static string? Text(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
    }

    private static string? Trim(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= max ? value : value[..max];
    }
}
