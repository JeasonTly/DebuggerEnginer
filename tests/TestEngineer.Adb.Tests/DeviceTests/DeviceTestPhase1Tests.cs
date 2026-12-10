using System.Diagnostics;
using System.Text;
using TestEngineer.Adb.DeviceTests;
using TestEngineer.Adb.DeviceTests.Analyzers;
using TestEngineer.Adb.DeviceTests.Parsing;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Localization;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Tests.DeviceTests;

public sealed class DeviceTestScriptTests
{
    [Fact]
    public void EmbeddedScripts_HaveNoCarriageReturn()
    {
        foreach (var name in DeviceTestScripts.ResourceNames)
        {
            var bytes = DeviceTestScripts.RawBytes(name);
            Assert.DoesNotContain((byte)'\r', bytes);
        }
    }

    [Fact]
    public void Scripts_DoNotTouchStayOn_AndRejectSettingsOnce()
    {
        var common = DeviceTestScripts.Common();
        var runner = DeviceTestScripts.Runner();
        var watchdog = DeviceTestScripts.Watchdog();
        Assert.DoesNotContain("svc power", common, StringComparison.Ordinal);
        Assert.DoesNotContain("settings put global stay_on_while_plugged_in", common, StringComparison.Ordinal);
        Assert.Contains("settings_rejected", common, StringComparison.Ordinal);
        Assert.Contains("TE_REJECT_TIMEOUT", common, StringComparison.Ordinal);
        Assert.DoesNotContain("te_notify_progress", runner, StringComparison.Ordinal);
        Assert.Contains("settings_rejected", common, StringComparison.Ordinal);
        Assert.Contains("读回与原值一致", watchdog, StringComparison.Ordinal);
        Assert.Contains("读回与原值不一致", watchdog, StringComparison.Ordinal);
        Assert.Contains(DeviceTestScripts.SampleHeader, common, StringComparison.Ordinal);
        Assert.Contains(DeviceTestScripts.RunnerHeader, runner, StringComparison.Ordinal);
    }

    [Fact]
    public void PlanEnv_QuotesSpacesApostrophesAndChinese()
    {
        var plan = DeviceTestPlan.SampleOnly(
            600_000,
            mediaPath: "/sdcard/My File's/a \"b\" 视频.mp4") with
        {
            RunId = "20261209-010203-ab12",
            BootId = "boot-1",
        };
        var env = DeviceTestScriptBuilder.BuildPlanEnv(plan);
        const string expected = """
            TE_RUN_ID='20261209-010203-ab12'
            TE_TYPE='sample'
            TE_DURATION_MS=600000
            TE_INTERVAL=5
            TE_RUNNER_VERSION='9'
            TE_GUARD=1
            TE_GUARD_TEMP_DECI=500
            TE_GUARD_THERMAL=4
            TE_GUARD_BATTERY=5
            TE_FIX_BRIGHTNESS=0
            TE_BRIGHTNESS=0
            TE_END_BATTERY=''
            TE_TOUCH_VOLUME=0
            TE_SCREEN_TIMEOUT=2147483647
            TE_MEDIA_PATH='/sdcard/My File'\''s/a "b" 视频.mp4'
            TE_BOOT_ID='boot-1'
            TE_SAMPLE_CPU=1
            TE_SAMPLE_MEM=1
            TE_SAMPLE_TEMP=1
            TE_STRESS_MEM=0
            TE_STRESS_MEM_PERCENT=50
            TE_STRESS_MEM_FLOOR_MB=768
            TE_STRESS_MEM_ADJ=850
            TE_STRESS_CPU=0
            TE_STRESS_CPU_DUTY=100
            TE_STRESS_CPU_THREADS=0
            TE_AGENT_MODULE=''
            TE_AGENT_PLAN_B64=''
            TE_AGENT_MODULES_B64=''
            TE_AGENT_LANG=''

            """;
        Assert.Equal(expected.Replace("\r\n", "\n", StringComparison.Ordinal), env);
        Assert.DoesNotContain("TE_STAY_ON", env, StringComparison.Ordinal);
        var cpuOnly = DeviceTestScriptBuilder.BuildPlanEnv(DeviceTestPlan.SampleOnly(600_000, metrics: new SampleMetrics(true, false, false)));
        Assert.Contains("TE_SAMPLE_CPU=1\n", cpuOnly, StringComparison.Ordinal);
        Assert.Contains("TE_SAMPLE_MEM=0\n", cpuOnly, StringComparison.Ordinal);
        Assert.Contains("TE_SAMPLE_TEMP=0\n", cpuOnly, StringComparison.Ordinal);
        var stressed = DeviceTestScriptBuilder.BuildPlanEnv(DeviceTestPlan.SampleOnly(600_000, stress: new MemoryStress(true, 40)));
        Assert.Contains("TE_STRESS_MEM=1\n", stressed, StringComparison.Ordinal);
        Assert.Contains("TE_STRESS_MEM_PERCENT=40\n", stressed, StringComparison.Ordinal);
        Assert.Contains("TE_STRESS_CPU=0\n", stressed, StringComparison.Ordinal);
        var cpuStress = DeviceTestScriptBuilder.BuildPlanEnv(DeviceTestPlan.SampleOnly(600_000, cpu: new CpuStress(true, 75)));
        Assert.Contains("TE_STRESS_CPU=1\n", cpuStress, StringComparison.Ordinal);
        Assert.Contains("TE_STRESS_CPU_DUTY=75\n", cpuStress, StringComparison.Ordinal);
        Assert.Contains("TE_STRESS_MEM=0\n", cpuStress, StringComparison.Ordinal);
        Assert.Contains("StressCpu", DeviceTestScripts.Cpu(), StringComparison.Ordinal);
        Assert.Contains("--duty", DeviceTestScripts.Cpu(), StringComparison.Ordinal);
        Assert.Contains("app_process", DeviceTestScripts.Mem(), StringComparison.Ordinal);
        Assert.Contains("--oom-adj", DeviceTestScripts.Mem(), StringComparison.Ordinal);
        var withAgent = DeviceTestScriptBuilder.BuildPlanEnv(DeviceTestPlan.SampleOnly(600_000, agent: new AgentWorkload("idle", "{}")));
        Assert.Contains("TE_AGENT_MODULE='idle'\n", withAgent, StringComparison.Ordinal);
        Assert.Contains("TE_AGENT_PLAN_B64='e30='\n", withAgent, StringComparison.Ordinal);
        Assert.Contains("LaunchActivity", DeviceTestScripts.Agent(), StringComparison.Ordinal);
        Assert.Contains("CommandReceiver", DeviceTestScripts.Agent(), StringComparison.Ordinal);
        Assert.Contains("agent_tick", DeviceTestScripts.Agent(), StringComparison.Ordinal);
        var launch = TestEngineer.Adb.DeviceTests.Agent.DeviceAgentClient.BuildLaunchShell("run-1", "idle", "{\"note\":\"a+b/c\"}", 42, "zh");
        Assert.Contains("--es plan_b64 '", launch, StringComparison.Ordinal);
        Assert.Contains("--el deadline_elapsed_ms 42", launch, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", launch, StringComparison.Ordinal);
        Assert.Contains("USB", TestEngineer.Adb.DeviceTests.Agent.DeviceAgentClient.ExplainInstall("Failure [INSTALL_FAILED_USER_RESTRICTED]"), StringComparison.Ordinal);
        Assert.Null(TestEngineer.Adb.DeviceTests.Agent.DeviceAgentClient.ExplainInstall("Success\n"));
        var metrics = TestEngineer.Adb.DeviceTests.Agent.DeviceAgentClient.ResultMetrics("""
            {"module":"idle","status":"completed","reason":"deadline","lastError":null,"summary":{"ticks":8}}
            """);
        Assert.Contains(metrics, m => m.Value == "idle");
        Assert.Contains(metrics, m => m.Value == "deadline");
        Assert.Contains(metrics, m => m.Value == "8");
    }

    [Fact]
    public void RestoreShell_DoesNotWriteStayOn()
    {
        var shell = DeviceTestScriptBuilder.BuildRestoreShell(
            new DeviceTestRestoreSettings("300000", "1", "74", "15", "8", false),
            restoreBrightness: false);
        Assert.Contains("screen_off_timeout", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("stay_on_while_plugged_in", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("screen_brightness", shell, StringComparison.Ordinal);
        Assert.Null(DeviceTestScriptBuilder.DescribeRestoreMismatch(
            new DeviceTestRestoreSettings("300000", "1", "74", "15", null, false),
            false,
            "timeout=300000\n"));
        Assert.NotNull(DeviceTestScriptBuilder.DescribeRestoreMismatch(
            new DeviceTestRestoreSettings("300000", "1", "74", "15", null, false),
            false,
            "timeout=2147483647\n"));
    }

    [Fact]
    public void RestoreShell_TurnsOffOnlyRadiosThatWereOff()
    {
        var off = new DeviceTestRestoreSettings("300000", "1", "74", "15", null, false, WifiOn: "0", BluetoothOn: "0");
        var shell = DeviceTestScriptBuilder.BuildRestoreShell(off, restoreBrightness: false);
        Assert.Contains("svc wifi disable", shell, StringComparison.Ordinal);
        Assert.Contains("svc bluetooth disable", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("enable", shell.Replace("disable", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Null(DeviceTestScriptBuilder.DescribeRestoreMismatch(off, false, "timeout=300000\nwifi=0\nbt=0\n"));
        Assert.NotNull(DeviceTestScriptBuilder.DescribeRestoreMismatch(off, false, "timeout=300000\nwifi=1\nbt=0\n"));

        var untouched = new DeviceTestRestoreSettings("300000", "1", "74", "15", null, false, WifiOn: "1", BluetoothOn: null);
        var shell2 = DeviceTestScriptBuilder.BuildRestoreShell(untouched, restoreBrightness: false);
        Assert.DoesNotContain("svc ", shell2, StringComparison.Ordinal);
        Assert.Null(DeviceTestScriptBuilder.DescribeRestoreMismatch(untouched, false, "timeout=300000\n"));

        var plan = DeviceTestScriptBuilder.ParsePlan(DeviceTestScriptBuilder.BuildPlanJson(
            new DeviceTestPlan("20261209-160000-ab12", DeviceTestType.SampleOnly, 60_000, 5, new GuardOptions(), false, null, null, null, null, null, null, off)));
        Assert.Equal("0", plan?.Restore?.WifiOn);
        Assert.Equal("0", plan?.Restore?.BluetoothOn);
    }

    [Fact]
    public void Scripts_PassShSyntaxCheck_WhenGitBashPresent()
    {
        var bash = @"C:\Program Files\Git\bin\bash.exe";
        if (!File.Exists(bash))
        {
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "te-sh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Check(bash, dir, "runner.sh", DeviceTestScripts.Runner());
            Check(bash, dir, "watchdog.sh", DeviceTestScripts.Watchdog());
            Check(bash, dir, "common.sh", DeviceTestScripts.Common());
            Check(bash, dir, "mem.sh", DeviceTestScripts.Mem());
            Check(bash, dir, "cpu.sh", DeviceTestScripts.Cpu());
            Check(bash, dir, "agent.sh", DeviceTestScripts.Agent());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SampleAwk_UsesHalTempsAndIgnoresPsi_WhenGitBashPresent()
    {
        var bash = @"C:\Program Files\Git\bin\bash.exe";
        if (!File.Exists(bash))
        {
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "te-awk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var script = Path.Combine(dir, "common.sh");
            var raw = Path.Combine(dir, "raw.txt");
            File.WriteAllText(script, DeviceTestScripts.Common().Replace("\r", string.Empty));
            File.WriteAllText(raw, Fixture.Read("V2531A-devtest-sample-raw.txt"));
            var psi = new ProcessStartInfo(bash, $"-lc \"sh '{script.Replace("\\", "/")}' sample < '{raw.Replace("\\", "/")}'\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(psi);
            Assert.NotNull(process);
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(15000);
            Assert.Equal(0, process.ExitCode);
            Assert.True(SampleCsvParser.TryParseLine(output.Trim(), out var row));
            Assert.Equal(80, row.Snapshot.BatteryLevel);
            Assert.Equal(33.0, row.Snapshot.BatteryTempC);
            Assert.Equal(4214, row.Snapshot.VoltageMv);
            Assert.Null(row.Snapshot.BatteryCurrentUa);
            Assert.Null(row.Snapshot.SwapFreeKb);
            Assert.Null(row.Snapshot.Psi);
            Assert.Equal(46.9, row.Snapshot.CpuTempC);
            Assert.Equal(41.3, row.Snapshot.GpuTempC);
            Assert.Equal(38.168, row.Snapshot.SkinTempC);
            Assert.True(row.Snapshot.Plugged);
            Assert.Equal(2, row.Snapshot.Freqs.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void Check(string bash, string dir, string name, string text)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, text.Replace("\r", string.Empty));
        var psi = new ProcessStartInfo(bash, "-n \"" + path + "\"")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(psi);
        Assert.NotNull(process);
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(15000);
        Assert.True(process.ExitCode == 0, name + " " + error);
    }
}

public sealed class DeviceTestParserTests
{
    [Fact]
    public void SamplesCsv_ParsesSwapVoltageAndEmptyCurrent()
    {
        var rows = SampleCsvParser.ParseRows(Fixture.Read("V2531A-devtest-samples.txt"));
        Assert.Equal(2, rows.Count);
        Assert.Equal(2097148, rows[0].Snapshot.SwapFreeKb);
        Assert.Equal(4214, rows[0].Snapshot.VoltageMv);
        Assert.Null(rows[0].Snapshot.BatteryCurrentUa);
        Assert.Equal(33.0, rows[0].Snapshot.BatteryTempC);
        Assert.Null(rows[0].Snapshot.Psi);
        Assert.Equal(1500, rows[1].Snapshot.BatteryCurrentUa);
        Assert.False(rows[1].Snapshot.Plugged);
        var samples = SampleCsvParser.ToSamples(rows, 1000);
        Assert.Equal(50, samples[1].CpuPercent);
        Assert.Equal(1800000d / 1958400d, samples[1].Snapshot.Freqs[0].CapRatio, 5);
    }

    [Fact]
    public void StateAndEvents_ParseRealShapedFixtures()
    {
        var state = DeviceTestTextParsers.ParseState(Fixture.Read("V2531A-devtest-state.txt"));
        Assert.NotNull(state);
        Assert.Equal(DeviceTestStatus.Running, state!.Status);
        Assert.Equal("sample", state.Type);
        Assert.Equal(330, state.HeartbeatEpoch);
        var events = DeviceTestTextParsers.ParseEvents(Fixture.Read("V2531A-devtest-events.txt"));
        Assert.Equal(2, events.Count);
        Assert.Equal("settings_rejected", events[1].Type);
        Assert.Contains("screen_off_timeout", events[1].Detail, StringComparison.Ordinal);
    }
}

public sealed class DeviceTestPullTests
{
    [Fact]
    public void Slice_HoldsBackIncompleteTail_AndAdvancesByBytes()
    {
        var file = Encoding.UTF8.GetBytes("hello\n温度");
        var slice = DeviceTestPullCodec.Slice(file, 0);
        Assert.Equal(Encoding.UTF8.GetBytes("hello\n"), slice.Payload);
        Assert.Equal(6, slice.NewOffset);
        Assert.NotEqual(slice.NewOffset, "hello\n温度".Length);

        var grown = Encoding.UTF8.GetBytes("hello\n温度\n");
        var next = DeviceTestPullCodec.Slice(grown, slice.NewOffset);
        Assert.Equal(Encoding.UTF8.GetByteCount("温度\n"), next.Payload.Length);
        Assert.Equal(grown.Length, next.NewOffset);
        Assert.NotEqual("温度\n".Length, next.Payload.Length);
    }

    [Fact]
    public void Slice_TruncationResetsAndBadBytesDoNotShiftOffset()
    {
        var bad = new byte[] { (byte)'o', (byte)'k', (byte)'\n', 0xFF, 0xFE };
        var partial = DeviceTestPullCodec.Slice(bad, 0);
        Assert.Equal(Encoding.ASCII.GetBytes("ok\n"), partial.Payload);
        Assert.Equal(3, partial.NewOffset);

        var done = new byte[] { (byte)'o', (byte)'k', (byte)'\n', 0xFF, 0xFE, (byte)'\n' };
        var rest = DeviceTestPullCodec.Slice(done, 3);
        Assert.Equal(new byte[] { 0xFF, 0xFE, (byte)'\n' }, rest.Payload);
        Assert.Equal(6, rest.NewOffset);
        var text = Encoding.UTF8.GetString(rest.Payload);
        Assert.NotEqual(rest.Payload.Length, Encoding.UTF8.GetByteCount(text));

        var shrunk = Encoding.ASCII.GetBytes("ab\n");
        var truncated = DeviceTestPullCodec.Slice(shrunk, 100);
        Assert.True(truncated.Truncated);
        Assert.Equal(Encoding.ASCII.GetBytes("ab\n"), truncated.Payload);
        Assert.Equal(3, truncated.NewOffset);
    }

    [Fact]
    public async Task Sync_AdvancesOffsetFromPhoneByteCount()
    {
        var file = Encoding.UTF8.GetBytes("温度\n坏");
        var adb = new FakeAdbRunner();
        adb.When(
            args => args.Count >= 2 && args[1].Contains("# te-pull", StringComparison.Ordinal),
            args =>
            {
                var offset = long.Parse(args[1].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1], System.Globalization.CultureInfo.InvariantCulture);
                var slice = DeviceTestPullCodec.Slice(file, offset);
                return new AdbCommandResult(0, DeviceTestPullCodec.Format(slice), string.Empty);
            });
        var sync = new DeviceTestSync(adb);
        var state = new DeviceTestSyncState();
        var first = await sync.PullFilesAsync("serial", "20261209-010203-ab12", state, drain: false, CancellationToken.None);
        var samples = first.Files.Single(f => f.Name == "samples.csv");
        Assert.Equal(Encoding.UTF8.GetByteCount("温度\n"), samples.NewOffset);
        Assert.NotEqual("温度\n".Length, samples.NewOffset);
        file = Encoding.UTF8.GetBytes("温度\n坏字节\n");
        var second = await sync.PullFilesAsync("serial", "20261209-010203-ab12", state, drain: false, CancellationToken.None);
        var again = second.Files.Single(f => f.Name == "samples.csv");
        Assert.Equal(file.LongLength, again.NewOffset);
        Assert.Contains(adb.Calls, call => call.Args[1].Contains(" " + samples.NewOffset, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("agent-load-gnss.csv", true)]
    [InlineData("agent-load-camcorder.csv", true)]
    [InlineData("agent-load.csv", false)]
    [InlineData("agent-load-.csv", false)]
    [InlineData("agent-load-Gnss.csv", false)]
    [InlineData("../agent-load-gnss.csv", false)]
    public void AgentLoadFile_AcceptsModuleTablesOnly(string name, bool expected)
    {
        Assert.Equal(expected, DeviceTestSync.IsAgentLoadFile(name));
    }
}

public sealed class DeviceTestInferenceTests
{
    public static IEnumerable<object[]> Cases()
    {
        yield return Row("connected-fresh", Input(running: true, connected: true, ageIntervals: 2, alive: true), DeviceTestInferenceKind.RunningConnected, false, false);
        yield return Row("exact-three-intervals", Input(running: true, connected: true, ageIntervals: 3, alive: true), DeviceTestInferenceKind.RunningConnected, false, false);
        yield return Row("disconnected", Input(running: true, connected: false, epochAgeSeconds: 90), DeviceTestInferenceKind.RunningDisconnected, false, false);
        yield return Row("stuck", Input(running: true, connected: true, ageIntervals: 4, alive: true), DeviceTestInferenceKind.SuspectedStuck, false, false);
        yield return Row("watchdog-mismatch", Input(status: DeviceTestStatus.Failed, exit: "运行器异常退出，设置读回与原值不一致"), DeviceTestInferenceKind.WatchdogFailed, true, false);
        yield return Row("watchdog-match", Input(status: DeviceTestStatus.Failed, exit: "运行器异常退出，设置读回与原值一致"), DeviceTestInferenceKind.WatchdogFailed, true, false);
        yield return Row("runner-dead", Input(running: true, connected: true, ageIntervals: 4, alive: false, hasResult: false), DeviceTestInferenceKind.RunnerDead, true, true);
        yield return Row("pid-miss-fresh-heartbeat", Input(running: true, connected: true, ageIntervals: 1, alive: false, hasResult: false), DeviceTestInferenceKind.RunningConnected, false, false);
        yield return Row("reboot", Input(running: true, connected: true, alive: false, bootMatches: false, elapsedMs: 180_000), DeviceTestInferenceKind.Rebooted, true, true);
        yield return Row("completed", Input(status: DeviceTestStatus.Completed), DeviceTestInferenceKind.Completed, true, false);
        yield return Row("stopped", Input(status: DeviceTestStatus.Stopped), DeviceTestInferenceKind.Stopped, true, false);
        yield return Row("guard", Input(status: DeviceTestStatus.GuardStopped), DeviceTestInferenceKind.GuardStopped, true, false);
        yield return Row("completed-while-offline", Input(status: DeviceTestStatus.Completed, connected: false), DeviceTestInferenceKind.Completed, true, false);
        yield return Row("completed-after-reboot", Input(status: DeviceTestStatus.Completed, bootMatches: false), DeviceTestInferenceKind.Completed, true, false);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Table_CoversReconnectCases(string name, DeviceTestInferenceInput input, DeviceTestInferenceKind kind, bool pullAll, bool restore)
    {
        var result = DeviceTestInferenceEngine.Infer(input);
        Assert.Equal(kind, result.Kind);
        Assert.Equal(pullAll, result.PullAll);
        Assert.Equal(restore, result.RestoreSettings);
        Assert.False(string.IsNullOrWhiteSpace(name));
    }

    [Fact]
    public void RunningDetail_MentionsUnplugOnlyWhenTimeoutReadbackMatches()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Initialize("zh-CN");
            var unknown = DeviceTestInferenceEngine.Infer(Input(running: true, connected: true, ageIntervals: 1, alive: true));
            var applied = DeviceTestInferenceEngine.Infer(Input(running: true, connected: true, ageIntervals: 1, alive: true, timeoutApplied: true));
            var rejected = DeviceTestInferenceEngine.Infer(Input(running: true, connected: true, ageIntervals: 1, alive: true, timeoutApplied: false));
            Assert.DoesNotContain("可以拔线", unknown.Detail, StringComparison.Ordinal);
            Assert.Contains("可以拔线", applied.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("可以拔线", rejected.Detail, StringComparison.Ordinal);
            Assert.Contains("原来的超时", rejected.Detail, StringComparison.Ordinal);
            var failed = DeviceTestInferenceEngine.Infer(Input(status: DeviceTestStatus.Failed, exit: "运行器异常退出，设置读回与原值不一致"));
            Assert.Contains("不能视为已经恢复", failed.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Loc.Initialize(previous);
        }
    }

    private static object[] Row(string name, DeviceTestInferenceInput input, DeviceTestInferenceKind kind, bool pullAll, bool restore) =>
        [name, input, kind, pullAll, restore];

    private static DeviceTestInferenceInput Input(
        bool running = false,
        DeviceTestStatus? status = null,
        bool connected = true,
        double ageIntervals = 0,
        long? epochAgeSeconds = null,
        bool? alive = true,
        bool hasResult = false,
        bool? bootMatches = true,
        long elapsedMs = 10_000,
        string? exit = null,
        bool? timeoutApplied = null)
    {
        var resolved = status ?? (running ? DeviceTestStatus.Running : DeviceTestStatus.Unknown);
        const int interval = 5;
        var ageMs = (long)(ageIntervals * interval * 1000);
        return new DeviceTestInferenceInput(
            connected,
            resolved,
            HeartbeatUptimeMs: 1_000,
            HeartbeatEpochSeconds: epochAgeSeconds is null ? null : 1_000,
            DeviceUptimeMs: connected ? 1_000 + ageMs : null,
            NowEpochSeconds: epochAgeSeconds is null ? null : 1_000 + epochAgeSeconds,
            interval,
            alive,
            hasResult,
            bootMatches,
            elapsedMs,
            null,
            null,
            exit,
            timeoutApplied);
    }
}

public sealed class DeviceTestFlowTests
{
    [Fact]
    public async Task Deploy_ReturnsImmediatelyThenReadsStateAndWarnsWhenTimeoutUnchanged()
    {
        var timing = new ManualTiming();
        var adb = new FakeAdbRunner();
        adb.When(args => Contains(args, "# te-mkdir"), _ => Ok(""));
        adb.When(args => Contains(args, "# te-probe"), _ => Ok(Probe(active: "FREE", runner: "old")));
        adb.When(args => args.Count > 0 && args[0] == "push", _ => Ok(""));
        adb.When(args => Contains(args, "# te-start"), _ => Ok("STARTED\n"));
        adb.When(args => Contains(args, "# te-state"), _ => Ok(RunningState()));
        adb.When(args => Contains(args, "# te-err"), _ => Ok(""));
        adb.When(args => Contains(args, "# te-timeout"), _ => Ok("300000\n"));
        var deployer = new DeviceTestDeployer(adb, timing);
        var result = await deployer.DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000));
        Assert.True(result.Succeeded);
        Assert.False(result.ScreenTimeoutApplied);
        Assert.Contains("原来的超时", result.Warning, StringComparison.Ordinal);
        Assert.DoesNotContain("可以拔线", result.Warning, StringComparison.Ordinal);
        var probe = adb.Calls.Select(c => c.Args.Count > 1 ? c.Args[1] : string.Empty).First(text => text.Contains("# te-probe", StringComparison.Ordinal));
        Assert.Contains("if [", probe, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", probe, StringComparison.Ordinal);
        var start = adb.Calls.Select(c => c.Args.Count > 1 ? c.Args[1] : string.Empty).First(text => text.Contains("# te-start", StringComparison.Ordinal));
        Assert.Contains("setsid sh", start, StringComparison.Ordinal);
        Assert.Contains("echo STARTED", start, StringComparison.Ordinal);
        Assert.DoesNotContain("wait", start, StringComparison.Ordinal);
        var commands = adb.Calls.Select(c => c.Args.Count > 1 ? c.Args[1] : c.Args[0]).ToList();
        Assert.True(commands.FindIndex(c => c.Contains("# te-start", StringComparison.Ordinal))
            < commands.FindIndex(c => c.Contains("# te-state", StringComparison.Ordinal)));
        Assert.DoesNotContain(adb.Calls, c => c.Args.Any(a => a.Contains("te-device-helper.jar", StringComparison.Ordinal)));
        Assert.NotEqual(TestEngineer.Adb.DeviceHelperClient.RemoteJarPath, DeviceTestPaths.RemoteHelperJar);
    }

    [Fact]
    public async Task Deploy_AllowsUnplugWordingOnlyWhenTimeoutReadbackMatches()
    {
        var adb = new FakeAdbRunner();
        adb.When(args => Contains(args, "# te-mkdir"), _ => Ok(""));
        adb.When(args => Contains(args, "# te-probe"), _ => Ok(Probe(active: "FREE", runner: DeviceTestScripts.RunnerHeader)));
        adb.When(args => args.Count > 0 && args[0] == "push", _ => Ok(""));
        adb.When(args => Contains(args, "# te-start"), _ => Ok("STARTED\n"));
        adb.When(args => Contains(args, "# te-state"), _ => Ok(RunningState()));
        adb.When(args => Contains(args, "# te-timeout"), _ => Ok("2147483647\n"));
        var result = await new DeviceTestDeployer(adb, new ManualTiming()).DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000));
        Assert.True(result.Succeeded);
        Assert.True(result.ScreenTimeoutApplied);
        Assert.Null(result.Warning);
        Assert.DoesNotContain(adb.Calls, c => c.Args[0] == "push" && c.Args.Any(a => a.EndsWith("runner.sh", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Deploy_RefusesSecondTestAndSurfacesRunnerError()
    {
        var busy = new FakeAdbRunner();
        busy.When(args => Contains(args, "# te-mkdir"), _ => Ok(""));
        busy.When(args => Contains(args, "# te-probe"), _ => Ok(Probe(active: "ALIVE", runner: DeviceTestScripts.RunnerHeader) + "activeId=20261209-010203-abcd\n"));
        var refused = await new DeviceTestDeployer(busy, new ManualTiming()).DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000));
        Assert.False(refused.Succeeded);
        Assert.DoesNotContain(busy.Calls, c => Contains(c.Args, "# te-start"));

        var failed = new FakeAdbRunner();
        failed.When(args => Contains(args, "# te-mkdir"), _ => Ok(""));
        failed.When(args => Contains(args, "# te-probe"), _ => Ok(Probe(active: "FREE", runner: DeviceTestScripts.RunnerHeader)));
        failed.When(args => args[0] == "push", _ => Ok(""));
        failed.When(args => Contains(args, "# te-start"), _ => Ok("STARTED\n"));
        failed.When(args => Contains(args, "# te-state"), _ => Ok(""));
        failed.When(args => Contains(args, "# te-err"), _ => Ok("找不到 plan.env\n"));
        var result = await new DeviceTestDeployer(failed, new ManualTiming()).DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000));
        Assert.False(result.Succeeded);
        Assert.Contains("plan.env", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_WaitsThenForceKillsWithoutWritingStayOn()
    {
        var graceful = new FakeAdbRunner();
        graceful.When(args => Contains(args, "# te-stop"), _ => Ok(""));
        graceful.When(args => Contains(args, "# te-state"), _ => Ok(State("stopped")));
        var stopped = await new DeviceTestDeployer(graceful, new ManualTiming()).StopAsync(
            "SER", "20261209-010203-ab12", new DeviceTestRestoreSettings("300000", "1", "74", "15", null, false));
        Assert.True(stopped.Stopped);
        Assert.False(stopped.Forced);
        Assert.DoesNotContain(graceful.Calls, c => Contains(c.Args, "# te-kill"));

        var forced = new FakeAdbRunner();
        forced.When(args => Contains(args, "# te-stop"), _ => Ok(""));
        forced.When(args => Contains(args, "# te-state"), _ => Ok(State("running")));
        forced.When(args => Contains(args, "# te-kill"), _ => Ok("KILLED\n"));
        forced.When(args => Contains(args, "# te-unlock"), _ => Ok(""));
        forced.When(args => Contains(args, "# te-restore"), _ => Ok("timeout=300000\n"));
        var result = await new DeviceTestDeployer(forced, new ManualTiming()).StopAsync(
            "SER", "20261209-010203-ab12", new DeviceTestRestoreSettings("300000", "1", "74", "15", null, false));
        Assert.True(result.Stopped);
        Assert.True(result.Forced);
        Assert.Null(result.Warning);
        var restore = forced.Calls.Select(c => c.Args.Count > 1 ? c.Args[1] : "").First(text => text.Contains("# te-restore", StringComparison.Ordinal));
        Assert.DoesNotContain("stay_on_while_plugged_in", restore, StringComparison.Ordinal);
    }

    [Fact]
    public void Report_IsSingleFileSvgWithoutVerdict()
    {
        var previous = Loc.Language;
        Loc.Initialize("zh-CN");
        try
        {
        var rows = SampleCsvParser.ParseRows(Fixture.Read("V2531A-devtest-samples.txt"));
        var samples = SampleCsvParser.ToSamples(rows, 1000);
        var report = new SampleOnlyAnalyzer().Analyze(new TestEngineer.Core.Abstractions.DeviceTestAnalysisInput(
            "SER",
            DeviceTestPlan.SampleOnly(600_000) with { RunId = "20261209-010203-ab12", Device = new DeviceTestDeviceInfo("SER", "V2531A", "16", "fp") },
            null,
            null,
            samples,
            [new DeviceTestEvent(1000, "settings_rejected", "screen_off_timeout")],
            null,
            false));
        var html = HtmlReportWriter.Write(report);
        Assert.Contains("<svg", html, StringComparison.Ordinal);
        Assert.Contains("测试信息", html, StringComparison.Ordinal);
        Assert.Contains("通用采样", html, StringComparison.Ordinal);
        Assert.Contains("事件时间线", html, StringComparison.Ordinal);
        Assert.Contains("不判定通过或不通过", html, StringComparison.Ordinal);
        Assert.Contains("#2F6FED", html, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", html, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", html, StringComparison.Ordinal);
        Assert.Contains("原来的超时", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<link", html, StringComparison.Ordinal);
        }
        finally
        {
            Loc.Initialize(previous);
        }
    }

    [Fact]
    public async Task Deploy_PushesMemoryStressJarAndRefusesWhenMissing()
    {
        var missing = await new DeviceTestDeployer(new FakeAdbRunner(), new ManualTiming(), () => null)
            .DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000, stress: new MemoryStress(true, 50)));
        Assert.False(missing.Succeeded);
        Assert.Contains("找不到加压程序", missing.Error, StringComparison.Ordinal);

        var jar = Path.GetTempFileName();
        try
        {
            var adb = new FakeAdbRunner();
            adb.When(args => Contains(args, "# te-mkdir"), _ => Ok(""));
            adb.When(args => Contains(args, "# te-probe"), _ => Ok(Probe(active: "FREE", runner: "old")));
            adb.When(args => args.Count > 0 && args[0] == "push", _ => Ok(""));
            adb.When(args => Contains(args, "# te-start"), _ => Ok("STARTED\n"));
            adb.When(args => Contains(args, "# te-state"), _ => Ok(RunningState()));
            adb.When(args => Contains(args, "# te-err"), _ => Ok(""));
            adb.When(args => Contains(args, "# te-timeout"), _ => Ok("300000\n"));
            var result = await new DeviceTestDeployer(adb, new ManualTiming(), () => jar)
                .DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000, stress: new MemoryStress(true, 50)));
            Assert.True(result.Succeeded);
            var calls = adb.Calls.ToList();
            var jarIndex = calls.FindIndex(c => c.Args.Count >= 3 && c.Args[0] == "push" && c.Args[2] == DeviceTestPaths.RemoteHelperJar);
            var startIndex = calls.FindIndex(c => Contains(c.Args, "# te-start"));
            Assert.True(jarIndex >= 0 && startIndex > jarIndex);
        }
        finally
        {
            File.Delete(jar);
        }
    }

    [Fact]
    public async Task Deploy_InstallsAgentWhenMissingAndSkipsWhenPresent()
    {
        var unknown = await new DeviceTestDeployer(new FakeAdbRunner(), new ManualTiming())
            .DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000, agent: new AgentWorkload("nope", "{}")));
        Assert.False(unknown.Succeeded);
        Assert.Contains("未知的手机端模块", unknown.Error, StringComparison.Ordinal);

        var apk = Path.Combine(Path.GetTempPath(), "te-agent-" + Guid.NewGuid().ToString("N") + ".apk");
        await File.WriteAllBytesAsync(apk, [1]);
        try
        {
            var adb = new FakeAdbRunner();
            adb.When(args => Contains(args, "# te-mkdir"), _ => Ok(""));
            adb.When(args => Contains(args, "# te-probe"), _ => Ok(Probe(active: "FREE", runner: DeviceTestScripts.RunnerHeader)));
            adb.When(args => Contains(args, "# te-agent-pkg"), _ => Ok("Unable to find package: com.testengineer.agent\n"));
            adb.When(args => args.Count > 0 && args[0] == "install", _ => new AdbCommandResult(0, "Success\n", ""));
            adb.When(args => Contains(args, "# te-agent-grant"), _ => Ok(""));
            adb.When(args => args.Count > 0 && args[0] == "push", _ => Ok(""));
            adb.When(args => Contains(args, "# te-start"), _ => Ok("STARTED\n"));
            adb.When(args => Contains(args, "# te-state"), _ => Ok(RunningState()));
            adb.When(args => Contains(args, "# te-timeout"), _ => Ok("2147483647\n"));
            var result = await new DeviceTestDeployer(adb, new ManualTiming(), locateApk: () => apk)
                .DeployAsync("SER", DeviceTestPlan.SampleOnly(600_000, agent: new AgentWorkload("idle", "{}")));
            Assert.True(result.Succeeded, result.Error);
            Assert.Contains(adb.Calls, c => c.Args.Count >= 4 && c.Args[0] == "install" && c.Args[3] == apk);
            Assert.Contains("TE_AGENT_MODULE='idle'", result.PlanEnv, StringComparison.Ordinal);
            Assert.Contains("TE_AGENT_PLAN_B64='e30='", result.PlanEnv, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(apk);
        }
    }

    [Fact]
    public void LocalLayout_UsesGivenDataDirectory()
    {
        var path = DeviceTestLayout.Run(@"D:\data", "ABC:1", "20261209-010203-ab12");
        Assert.StartsWith(@"D:\data\device-tests", path, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ABC_1", path, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalAppData", path, StringComparison.Ordinal);
    }

    private static bool Contains(IReadOnlyList<string> args, string fragment) =>
        args.Count >= 2 && args[1].Contains(fragment, StringComparison.Ordinal);

    private static AdbCommandResult Ok(string stdout) => new(0, stdout, string.Empty);

    private static string Probe(string active, string runner) =>
        "timeout=300000\nmode=1\nbright=74\nstay=15\nvol=8\nboot=boot-1\nstamp=20261209-010203\nlocal=2026-12-09 01:02:03\nmodel=V2531A\nandroid=16\nfinger=vivo/test\nactive="
        + active + "\nrunner=" + runner + "\n";

    private static string RunningState() => State("running");

    private static string State(string status) =>
        "{\"runId\":\"20261209-010203-ab12\",\"type\":\"sample\",\"runnerVersion\":\"1\",\"status\":\"" + status
        + "\",\"startUptimeMs\":1,\"elapsedMs\":2,\"durationMs\":600000,\"bootId\":\"boot-1\",\"heartbeatUptimeMs\":3,\"heartbeatEpoch\":4,\"sampleRows\":0,\"loadRows\":0,\"eventRows\":0,\"lastEvent\":\"\",\"guardReason\":\"\",\"exitReason\":\"\"}\n";

    private sealed class ManualTiming : DeviceTestTiming
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset UtcNow => Now;

        public override Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            Now += delay;
            return Task.CompletedTask;
        }
    }
}
