using System.IO;
using System.Text.Json;
using TestEngineer.Adb.DeviceTests;
using TestEngineer.Adb.DeviceTests.Parsing;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Models;
using TestEngineer.Infrastructure.Paths;

namespace TestEngineer.Desktop.Services;

public sealed class DeviceTestStore : IDeviceTestStore
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "plan.json", "plan.env", "state.json", "samples.csv", "events.log", "load.csv", "cpu-load.csv",
        "agent-result.json", "agent-events.log", "agent-load.csv", "agent-state.json",
        "wifi-scan.csv", "wifi-aps.csv", "wifi-latency.csv", "wifi-throughput.csv",
        "gnss-status.csv", "gnss-ttff.csv", "bt-scan.csv", "bt-devices.csv",
        "camera-stress.csv", "camcorder-segments.csv",
        "result.json", "dropbox.txt", "report.html", "sync.json", "meta.json", "restore.env",
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public DeviceTestStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Root = DeviceTestLayout.Root(paths.DataDirectory);
    }

    public string Root { get; }

    public string RunDirectory(string serial, string runId) => DeviceTestLayout.Run(Root, serial, runId);

    public IReadOnlyList<StoredDeviceTest> LoadAll()
    {
        var list = new List<StoredDeviceTest>();
        if (!Directory.Exists(Root))
        {
            return list;
        }

        foreach (var serialDir in Directory.EnumerateDirectories(Root))
        {
            foreach (var runDir in Directory.EnumerateDirectories(serialDir))
            {
                var runId = Path.GetFileName(runDir);
                if (!DeviceTestKinds.IsValidRunId(runId))
                {
                    continue;
                }

                var plan = DeviceTestScriptBuilder.ParsePlan(ReadRaw(runDir, "plan.json"));
                var serial = plan?.Device?.Serial;
                if (string.IsNullOrWhiteSpace(serial))
                {
                    serial = Path.GetFileName(serialDir);
                }

                list.Add(new StoredDeviceTest(
                    serial,
                    runId,
                    runDir,
                    plan,
                    DeviceTestTextParsers.ParseState(ReadRaw(runDir, "state.json")),
                    DeviceTestTextParsers.ParseResult(ReadRaw(runDir, "result.json"))));
            }
        }

        return list;
    }

    public void SavePlan(string serial, DeviceTestPlan plan, string planJson) =>
        SaveText(serial, plan.RunId, "plan.json", planJson);

    public void SaveText(string serial, string runId, string fileName, string text)
    {
        var path = EnsureFile(serial, runId, fileName);
        File.WriteAllText(path, text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
    }

    public void SaveBytes(string serial, string runId, string fileName, byte[] data, bool replace)
    {
        var path = EnsureFile(serial, runId, fileName);
        if (replace || !File.Exists(path))
        {
            File.WriteAllBytes(path, data);
            return;
        }

        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(data);
    }

    public DeviceTestSyncState LoadSync(string serial, string runId)
    {
        var state = new DeviceTestSyncState();
        var path = Path.Combine(RunDirectory(serial, runId), "sync.json");
        if (!File.Exists(path))
        {
            return state;
        }

        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(path), Json);
            if (map is null)
            {
                return state;
            }

            foreach (var pair in map)
            {
                state.Set(pair.Key, pair.Value);
            }
        }
        catch (JsonException)
        {
        }

        return state;
    }

    public void SaveSync(string serial, string runId, DeviceTestSyncState state) =>
        SaveText(serial, runId, "sync.json", JsonSerializer.Serialize(state.Offsets, Json));

    public StoredDeviceTestMeta LoadMeta(string serial, string runId)
    {
        var path = Path.Combine(RunDirectory(serial, runId), "meta.json");
        if (!File.Exists(path))
        {
            return new StoredDeviceTestMeta(false, null, null);
        }

        try
        {
            return JsonSerializer.Deserialize<StoredDeviceTestMeta>(File.ReadAllText(path), Json)
                ?? new StoredDeviceTestMeta(false, null, null);
        }
        catch (JsonException)
        {
            return new StoredDeviceTestMeta(false, null, null);
        }
    }

    public void SaveMeta(string serial, string runId, StoredDeviceTestMeta meta) =>
        SaveText(serial, runId, "meta.json", JsonSerializer.Serialize(meta, Json));

    public string? ReadText(string serial, string runId, string fileName)
    {
        if (!IsAllowed(fileName))
        {
            return null;
        }

        var path = Path.Combine(RunDirectory(serial, runId), fileName);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void DeleteRun(string serial, string runId)
    {
        var dir = Path.GetFullPath(RunDirectory(serial, runId));
        var root = Path.GetFullPath(Root);
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Loc.T("不允许删除这个目录。"));
        }

        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private string EnsureFile(string serial, string runId, string fileName)
    {
        if (!IsAllowed(fileName))
        {
            throw new ArgumentException(Loc.T("不允许写入这个文件。"), nameof(fileName));
        }

        var dir = RunDirectory(serial, runId);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    private static bool IsAllowed(string fileName) =>
        Allowed.Contains(fileName) || DeviceTestSync.IsAgentLoadFile(fileName);

    private static string? ReadRaw(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
