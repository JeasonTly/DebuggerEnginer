using System.Reflection;
using System.Text;

namespace TestEngineer.Adb.DeviceTests;

public static class DeviceTestScripts
{
    public const string Version = "9";
    public const string RunnerHeader = "# te-runner " + Version;

    public const string SampleHeader =
        "uptime,epoch,cpuTotal,cpuIdle,memTotalKb,memAvailableKb,swapFreeKb,batteryLevel,batteryTempDeci,plugged,voltageMv,currentUa,thermalStatus,skinC,cpuC,gpuC,freqs";

    private const string Prefix = "TestEngineer.Adb.DeviceTests.Scripts.";

    public static string Runner() => Read("runner.sh");

    public static string Watchdog() => Read("watchdog.sh");

    public static string Common() => Read("lib.common.sh");

    public static string Mem() => Read("lib.mem.sh");

    public static string Cpu() => Read("lib.cpu.sh");

    public static string Agent() => Read("lib.agent.sh");

    public static byte[] RawBytes(string resourceName)
    {
        using var stream = Open(resourceName);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public static IReadOnlyList<string> ResourceNames { get; } =
    [
        Prefix + "runner.sh",
        Prefix + "watchdog.sh",
        Prefix + "lib.common.sh",
        Prefix + "lib.mem.sh",
        Prefix + "lib.cpu.sh",
        Prefix + "lib.agent.sh",
    ];

    private static string Read(string fileName)
    {
        using var reader = new StreamReader(Open(Prefix + fileName), Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r", string.Empty);
    }

    private static Stream Open(string resourceName)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            var names = string.Join(", ", Assembly.GetExecutingAssembly().GetManifestResourceNames());
            throw new InvalidOperationException(Loc.F($"找不到内嵌脚本 {resourceName}。已有资源：{names}"));
        }

        return stream;
    }
}
