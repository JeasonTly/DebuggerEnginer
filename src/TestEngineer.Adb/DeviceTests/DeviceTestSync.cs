using System.Globalization;
using TestEngineer.Adb.DeviceTests.Agent;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests;

public sealed class DeviceTestSync : IDeviceTestSync
{
    /// <summary>增量文件。电脑端按这个名单对齐本地长度和偏移。</summary>
    public static IReadOnlyList<string> IncrementalFiles => AppendFiles;

    /// <summary>
    /// 分模块负载表：<c>agent-load-&lt;模块&gt;.csv</c>。模块名只允许小写字母、数字和连字符。
    /// </summary>
    public static bool IsAgentLoadFile(string name)
    {
        const string Prefix = "agent-load-";
        const string Suffix = ".csv";
        if (string.IsNullOrEmpty(name)
            || name.Length <= Prefix.Length + Suffix.Length
            || !name.StartsWith(Prefix, StringComparison.Ordinal)
            || !name.EndsWith(Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var module = name.AsSpan(Prefix.Length, name.Length - Prefix.Length - Suffix.Length);
        if (module.Length is 0 or > 32)
        {
            return false;
        }

        foreach (var c in module)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly string[] AppendFiles =
    [
        "samples.csv", "events.log", "load.csv", "cpu-load.csv",
        "agent-result.json", "agent-events.log", "agent-load.csv",
        "agent-load-idle.csv", "agent-load-gpu.csv", "agent-load-video.csv", "agent-load-audio.csv",
        "agent-load-record.csv", "agent-load-camcorder.csv", "agent-load-memory.csv", "agent-load-sensor.csv",
        "agent-load-gnss.csv", "agent-load-wifi.csv", "agent-load-bt.csv", "agent-load-camera.csv",
        "wifi-scan.csv", "wifi-aps.csv", "wifi-latency.csv", "wifi-throughput.csv",
        "gnss-status.csv", "gnss-ttff.csv", "bt-scan.csv", "bt-devices.csv",
        "camera-stress.csv", "camcorder-segments.csv",
    ];
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly IAdbProcessRunner _runner;

    public DeviceTestSync(IAdbProcessRunner runner) => _runner = runner;

    public async Task<string> ReadSnapshotAsync(string serial, CancellationToken cancellationToken = default)
    {
        var result = await _runner.ShellAsync(serial, ListScript, TimeSpan.FromSeconds(40), cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput : string.Empty;
    }

    public async Task<DeviceTestPullBatch> PullFilesAsync(
        string serial,
        string runId,
        DeviceTestSyncState state,
        bool drain,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var chunks = new List<DeviceTestFileChunk>();
        if (!DeviceTestKinds.IsValidRunId(runId))
        {
            return new DeviceTestPullBatch(chunks);
        }

        foreach (var name in AppendFiles)
        {
            var chunk = await PullOneAsync(serial, runId, name, state, drain, cancellationToken).ConfigureAwait(false);
            if (chunk is not null)
            {
                chunks.Add(chunk);
            }
        }

        return new DeviceTestPullBatch(chunks);
    }

    public async Task<string?> ReadTextAsync(string serial, string remotePath, CancellationToken cancellationToken = default)
    {
        var result = await _runner.ShellAsync(
            serial,
            "# te-cat\ncat " + ShellQuote.Quote(remotePath) + "\n",
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput : null;
    }

    public async Task<string?> ReadBootReasonAsync(string serial, CancellationToken cancellationToken = default)
    {
        var result = await _runner.ShellAsync(
            serial,
            "# te-boot\ngetprop sys.boot.reason; echo ---; getprop ro.boot.bootreason\n",
            TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return null;
        }

        var parts = result.StandardOutput.Split("---", StringSplitOptions.None)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return parts.Count == 0 ? null : string.Join(" / ", parts);
    }

    private async Task<DeviceTestFileChunk?> PullOneAsync(
        string serial,
        string runId,
        string name,
        DeviceTestSyncState state,
        bool drain,
        CancellationToken cancellationToken)
    {
        var remote = AgentSignalReport.IsAgentDataFile(name)
            ? DeviceTestPaths.AgentFile(runId, AgentSignalReport.RemoteDataPath(name))
            : DeviceTestPaths.File(runId, name);
        var offset = state.Get(name);
        var buffer = new MemoryStream();
        var replace = false;
        var max = drain ? 200 : 1;
        for (var round = 0; round < max; round++)
        {
            var script = "# te-pull\nsh " + ShellQuote.Quote(DeviceTestPaths.Common)
                + " pull " + ShellQuote.Quote(remote) + " " + offset.ToString(Inv) + "\n";
            var result = await _runner.ShellAsync(serial, script, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded || !DeviceTestPullCodec.TryParse(result.StandardOutput, out var parsed) || parsed.IsError)
            {
                break;
            }

            if (parsed.Flag == "missing")
            {
                break;
            }

            if (parsed.Flag == "truncated")
            {
                buffer.SetLength(0);
                replace = true;
                buffer.Write(parsed.Payload);
                offset = parsed.Emitted;
            }
            else if (parsed.Emitted == 0)
            {
                break;
            }
            else
            {
                buffer.Write(parsed.Payload);
                offset += parsed.Emitted;
            }

            if (!drain || parsed.Emitted == 0)
            {
                break;
            }
        }

        if (buffer.Length == 0 && !replace)
        {
            return null;
        }

        state.Set(name, offset);
        return new DeviceTestFileChunk(name, buffer.ToArray(), offset, replace);
    }

    private const string ListScript = """
        # te-list
        echo @@META
        echo boot $(cat /proc/sys/kernel/random/boot_id 2>/dev/null | tr -d '\r')
        echo uptime $(awk '{ printf "%d", $1 * 1000 }' /proc/uptime)
        for d in /data/local/tmp/te/runs/*/; do
          [ -d "$d" ] || continue
          id=$(basename "$d")
          echo @@RUN "$id"
          echo @@STATE
          cat "$d/state.json" 2>/dev/null
          echo @@PLAN
          cat "$d/plan.json" 2>/dev/null
          echo @@ALIVE
          file=$d/runner.pid
          if [ -f "$file" ]; then
            pid=$(awk 'NR==1 { print $1 }' "$file")
            start=$(awk 'NR==1 { print $2 }' "$file")
            if [ -d "/proc/$pid" ]; then
              now=$(sed -n 's/.*) //p' "/proc/$pid/stat" 2>/dev/null | awk 'NR==1 { print $20 }')
              if [ "$now" = "$start" ]; then echo yes; else echo no; fi
            else
              echo no
            fi
          else
            echo no
          fi
          echo @@RESULT
          if [ -f "$d/result.json" ]; then echo yes; else echo no; fi
          echo @@END
        done
        """;
}
