namespace TestEngineer.Adb.DeviceTests;

/// <summary>手机上的整机测试目录。jar 与应用页的 <see cref="DeviceHelperClient.RemoteJarPath"/> 分开，避免加压时被覆盖。</summary>
public static class DeviceTestPaths
{
    public const string RemoteRoot = "/data/local/tmp/te";

    /// <summary>整机测试专用副本，和应用列表用的 jar 分开，避免互相覆盖。</summary>
    public const string RemoteHelperJar = RemoteRoot + "/te-device-helper.jar";

    public const string Mem = RemoteRoot + "/lib/mem.sh";

    public const string Cpu = RemoteRoot + "/lib/cpu.sh";

    public const string Agent = RemoteRoot + "/lib/agent.sh";

    public const string AgentPackage = "com.testengineer.agent";

    public const string AgentRunsRoot = "/sdcard/Android/media/com.testengineer.agent/runs";

    public const string Runner = RemoteRoot + "/runner.sh";
    public const string Watchdog = RemoteRoot + "/watchdog.sh";
    public const string Common = RemoteRoot + "/lib/common.sh";
    public const string ActiveLock = RemoteRoot + "/runs/active";

    public static string Run(string runId) => RemoteRoot + "/runs/" + runId;

    public static string File(string runId, string name) => Run(runId) + "/" + name;

    public static string AgentFile(string runId, string name) => AgentRunsRoot + "/" + runId + "/" + name;
}

public static class DeviceTestLayout
{
    public const string FolderName = "device-tests";

    public static string Root(string dataDirectory) => Path.Combine(dataDirectory, FolderName);

    public static string Run(string dataDirectory, string serial, string runId)
    {
        if (!TestEngineer.Core.DeviceTests.DeviceTestKinds.IsValidRunId(runId))
        {
            throw new ArgumentException(Loc.T("测试编号无效。"), nameof(runId));
        }

        return Path.Combine(Root(dataDirectory), SanitizeSerial(serial), runId);
    }

    public static string SanitizeSerial(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return "device";
        }

        var chars = serial.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
        var text = new string(chars).Trim('_');
        return text.Length == 0 ? "device" : text;
    }
}
