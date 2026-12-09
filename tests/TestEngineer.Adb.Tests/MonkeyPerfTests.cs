using TestEngineer.Core.Localization;
using TestEngineer.Adb.Parsing;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Tests;

public sealed class MonkeyPerfTests
{
    [Fact]
    public void Snapshot_RealDevice_ParsesAllSections()
    {
        var s = DeviceSnapshotParser.Parse(Fixture.Read("V2531A-monkey-snapshot.txt"));

        Assert.Equal(1796803739, s.DeviceEpochSeconds);
        Assert.NotNull(s.Cpu);
        Assert.Equal(66470515 + 45575, s.Cpu!.Idle);
        Assert.Equal(5643188, s.MemTotalKb);
        Assert.Equal(2345972, s.MemAvailableKb);
        Assert.Equal(80, s.BatteryLevel);
        Assert.Equal(34.0, s.BatteryTempC);
        Assert.True(s.Plugged);
        Assert.Equal(0, s.ThermalStatus);
        // HAL 当前值优先于缓存值。
        Assert.Equal(38.168, s.SkinTempC);
        Assert.Equal(46.9, s.CpuTempC);
        Assert.Equal(41.3, s.GpuTempC);
        Assert.Equal(2, s.Freqs.Count);
        Assert.Equal(new CpuPolicyFreq("policy6", 2054400, 2208000, 2208000), s.Freqs[1]);
        Assert.Equal(1.0, s.Freqs[1].CapRatio);
        // 本机 /proc/pressure 无权限：三行只有名称。
        Assert.Null(s.Psi);
    }

    [Fact]
    public void Snapshot_OldDeviceWithoutThermalAndWithPsi_FallsBackToBatteryTemperature()
    {
        const string output = """
            @@T
            1700000000
            @@STAT
            cpu  100 0 100 700 100 0 0 0 0 0
            @@MEM
            MemTotal:        3000000 kB
            MemAvailable:     150000 kB
            @@BAT
              AC powered: false
              USB powered: false
              status: 3
              level: 41
              scale: 100
              temperature: 365
            @@THERM
            @@FREQ
            policy0 1000000 1200000 2000000
            @@PSI
            cpu some avg10=3.10 avg60=1.00 avg300=0.50 total=100
            memory some avg10=12.50 avg60=2.00 avg300=1.00 total=100
            io
            """;

        var s = DeviceSnapshotParser.Parse(output);

        Assert.Equal(new CpuTimes(1000, 800), s.Cpu);
        Assert.Equal(36.5, s.BatteryTempC);
        Assert.False(s.Plugged);
        Assert.Null(s.ThermalStatus);
        Assert.Null(s.SkinTempC);
        Assert.Equal(0.6, s.Freqs[0].CapRatio, 3);
        Assert.Equal(new PsiReading(3.1, 12.5, null), s.Psi);
    }

    [Fact]
    public void CpuPercent_FromTwoStatReadings()
    {
        Assert.Equal(25, MonkeyPerfAnalyzer.CpuPercent(new CpuTimes(1000, 800), new CpuTimes(1400, 1100)));
        Assert.Null(MonkeyPerfAnalyzer.CpuPercent(null, new CpuTimes(1, 1)));
        Assert.Null(MonkeyPerfAnalyzer.CpuPercent(new CpuTimes(5, 1), new CpuTimes(5, 1)));
    }

    [Fact]
    public void GfxInfo_RealDevice_ParsesCountersAndHistogram()
    {
        var g = GfxInfoParser.Parse(Fixture.Read("V2531A-monkey-gfxinfo.txt"));

        Assert.NotNull(g);
        Assert.Equal(4987, g!.Pid);
        Assert.Equal(100, g.TotalFrames);
        Assert.Equal(7, g.JankyFrames);
        Assert.Equal(6, g.SlowUiThread);
        Assert.Equal(10, g.HighInputLatency);
        Assert.Equal(6, g.SlowDrawCommands);
        Assert.Equal(100, g.Histogram.Values.Sum());
        // 与 dumpsys 自己算出的百分位一致。
        Assert.Equal(8, g.Percentile(0.50));
        Assert.Equal(14, g.Percentile(0.90));
        Assert.Equal(38, g.Percentile(0.95));
        Assert.Equal(200, g.Percentile(0.99));
    }

    [Fact]
    public void GfxInfo_NotRunning_ReturnsNull()
    {
        Assert.Null(GfxInfoParser.Parse("No process found for: com.nonexist.pkg"));
    }

    [Fact]
    public void Gfx_Merge_AddsCountersAndHistograms()
    {
        var a = new GfxStats(1, 100, 10, new Dictionary<int, long> { [8] = 90, [50] = 10 }, 1, 2, 3, 0, 4, 5);
        var b = new GfxStats(2, 50, 5, new Dictionary<int, long> { [8] = 45, [100] = 5 }, 1, 1, 1, 1, 1, 1);

        var m = GfxStats.Merge(a, b);

        Assert.Equal(2, m.Pid);
        Assert.Equal(150, m.TotalFrames);
        Assert.Equal(15, m.JankyFrames);
        Assert.Equal(0.1, m.JankRatio, 3);
        Assert.Equal(135, m.Histogram[8]);
        Assert.Equal(4, m.SlowUiThread);
        Assert.Equal(100, m.Percentile(0.99));
    }

    [Fact]
    public void AppSample_RealDevice_MemInfoPartParses()
    {
        var text = Fixture.Read("V2531A-monkey-appsample.txt");
        var split = text.IndexOf("@@GFX", StringComparison.Ordinal);

        var mem = MemInfoDumpParser.ParseApp(text[..split]);
        var gfx = GfxInfoParser.Parse(text[(split + 5)..]);

        Assert.NotNull(mem);
        Assert.Equal(4987, mem!.Pid);
        Assert.Equal(132435, mem.TotalPssKb);
        Assert.Equal(1, mem.Activities);
        Assert.Equal(112, gfx!.TotalFrames);
        Assert.Null(MemInfoDumpParser.ParseApp("@@MEMINFO\nNo process found for: com.nonexist.pkg\n"));
    }

    [Fact]
    public void DropBox_ParsesListAndDetails()
    {
        const string list = """
            Drop box contents: 3 entries
            Max entries: 1000

            2026-12-09 15:44:17 SYSTEM_TOMBSTONE_PROTO_WITH_HEADERS (compressed data, 39576 bytes)
            2026-12-09 15:44:18 SYSTEM_TOMBSTONE (compressed text, 104981 bytes)
            2026-12-09 16:10:02 data_app_crash (text, 3021 bytes)
            """;
        const string details = """
            2026-12-09 15:44:18 SYSTEM_TOMBSTONE (compressed text, 104981 bytes)
            Cmdline: app_process / com.genymobile.scrcpy.Server 3.3.3
            pid: 1234, tid: 1234, name: main  >>> app_process <<<
            2026-12-09 16:10:02 data_app_crash (text, 3021 bytes)
            Process: com.example.demo
            """;

        var entries = DropBoxParser.ParseList(list);
        var parsed = DropBoxParser.ParseDetails(details);

        Assert.Equal(3, entries.Count);
        Assert.Equal(new DropBoxEntry(new DateTime(2026, 12, 9, 16, 10, 2), "data_app_crash"), entries[2]);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("app_process / com.genymobile.scrcpy.Server 3.3.3", parsed[0].Process);
        Assert.Equal("com.example.demo", parsed[1].Process);
        Assert.Contains("SYSTEM_TOMBSTONE", DropBoxParser.StabilityTags);
        Assert.DoesNotContain("SYSTEM_TOMBSTONE_PROTO_WITH_HEADERS", DropBoxParser.StabilityTags);
    }

    [Fact]
    public void Trend_PerfectLineHasSlopeAndFullFit()
    {
        var (slope, r2) = MonkeyPerfAnalyzer.Trend([(0, 10), (1, 12), (2, 14), (3, 16)]);

        Assert.Equal(2, slope, 6);
        Assert.Equal(1, r2, 6);
    }

    [Fact]
    public void AppMemory_SteadyGrowth_FlagsSuspectedLeakFromJavaHeap()
    {
        var app = Enumerable.Range(0, 20)
            .Select(i => App(i * 30, 1000, 200_000 + i * 8_000, java: 50_000 + i * 7_000, activities: 1 + i / 2))
            .ToList();

        var findings = MonkeyPerfAnalyzer.Analyze("com.demo", TimeSpan.FromMinutes(10), [], app, null, [], [], 0, 0);

        var memory = findings.Where(f => f.Area == Loc.T("应用内存")).ToList();
        Assert.Contains(memory, f => f.Level == MonkeyFindingLevel.Problem && f.Text.Contains("Java Heap", StringComparison.Ordinal));
        Assert.Contains(memory, f => f.Level == MonkeyFindingLevel.Problem && f.Text.Contains("Activity", StringComparison.Ordinal));
    }

    [Fact]
    public void AppMemory_FlatAfterRestart_UsesLongestSegmentAndReportsRestart()
    {
        var app = new List<AppMetricSample>
        {
            App(0, 1000, 300_000),
            App(30, 1000, 320_000),
            App(60, 2000, 150_000),
            App(90, 2000, 151_000),
            App(120, 2000, 149_000),
            App(150, 2000, 150_500),
        };

        var findings = MonkeyPerfAnalyzer.Analyze("com.demo", TimeSpan.FromMinutes(3), [], app, null, [], [], 0, 0);

        Assert.Equal(1, MonkeyPerfAnalyzer.CountRestarts(app));
        Assert.Contains(findings, f => f.Area == Loc.T("应用内存") && f.Level == MonkeyFindingLevel.Ok);
        var stability = Assert.Single(findings, f => f.Area == Loc.T("稳定性"));
        Assert.Equal(MonkeyFindingLevel.Problem, stability.Level);
    }

    [Fact]
    public void Analyze_HotThrottledPluggedDevice_ReportsThermalThrottleAndBatteryNote()
    {
        var device = new List<DeviceMetricSample>
        {
            Device(0, battery: 33, status: 0, cap: 1.0, level: 80, plugged: true),
            Device(60, battery: 41, status: 2, cap: 0.6, level: 78, plugged: true),
            Device(120, battery: 46, status: 3, cap: 0.65, level: 77, plugged: true),
        };
        var gfx = new GfxStats(1, 1000, 150, new Dictionary<int, long> { [8] = 850, [40] = 100, [200] = 50 }, 0, 10, 90, 0, 20, 140);

        var findings = MonkeyPerfAnalyzer.Analyze("com.demo", TimeSpan.FromMinutes(2), device, [], gfx, [], [], 0, 0);

        Assert.Contains(findings, f => f.Area == Loc.T("温度") && f.Level == MonkeyFindingLevel.Problem);
        Assert.Contains(findings, f => f.Area == Loc.T("CPU 限频") && f.Level == MonkeyFindingLevel.Problem && f.Text.Contains("60%", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Area == Loc.T("电量") && f.Level == MonkeyFindingLevel.Notice);
        var jank = Assert.Single(findings, f => f.Area == Loc.T("流畅度"));
        Assert.Equal(MonkeyFindingLevel.Problem, jank.Level);
        Assert.Contains(Loc.T("UI 线程慢"), jank.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Analyze_CleanRun_IsAllOkAndSystemWideSkipsAppSections()
    {
        var device = Enumerable.Range(0, 5).Select(i => Device(i * 60, battery: 30, status: 0, cap: 1.0, level: 90 - i, plugged: false)).ToList();

        var findings = MonkeyPerfAnalyzer.Analyze(null, TimeSpan.FromMinutes(4), device, [], null, [], [], 0, 0);

        Assert.All(findings, f => Assert.Equal(MonkeyFindingLevel.Ok, f.Level));
        Assert.DoesNotContain(findings, f => f.Area == Loc.T("流畅度") || f.Area == Loc.T("应用内存"));
    }

    [Fact]
    public void MemoryGrowth_ListsLargestIncreases()
    {
        var start = new MemInfoSummary([new(1, "a", 100_000, false), new(2, "b", 50_000, false)], new Dictionary<int, string>(), null, null, null, false);
        var end = new MemInfoSummary([new(1, "a", 90_000, false), new(2, "b", 250_000, false), new(3, "new", 80_000, false)], new Dictionary<int, string>(), null, null, null, false);

        var growth = MonkeyPerfAnalyzer.MemoryGrowth(start, end);

        var only = Assert.Single(growth);
        Assert.Equal("b", only.Name);
        Assert.Equal(200_000, only.DeltaKb);
    }

    [Fact]
    public async Task Session_SamplesAndBuildsReportWithNewDropBoxEntries()
    {
        var runner = new FakeAdbRunner()
            .WhenShellContains("date '+%Y", "2026-12-09 16:00:00\n")
            .WhenShellContains("@@STAT", Fixture.Read("V2531A-monkey-snapshot.txt"))
            .WhenShellContains("@@MEMINFO", Fixture.Read("V2531A-monkey-appsample.txt"))
            .WhenShellContains("gfxinfo 'com.android.settings' reset", string.Empty)
            .WhenShellContains("dumpsys meminfo", Fixture.Read("V2531A-perf-meminfo.txt"))
            .WhenShellContains("--print data_app_crash", "2026-12-09 16:10:02 data_app_crash (text, 3021 bytes)\nProcess: com.android.settings\n")
            .WhenShellContains("dumpsys dropbox", """
                2026-12-09 15:44:18 SYSTEM_TOMBSTONE (compressed text, 104981 bytes)
                2026-12-09 16:10:02 data_app_crash (text, 3021 bytes)
                2026-12-09 16:10:03 storage_trim (text, 20 bytes)
                """);
        var monitor = new MonkeyPerfMonitor(runner);
        var sampled = new TaskCompletionSource();

        await using var session = await monitor.StartAsync("SER", new MonkeyMonitorOptions("com.android.settings", 1, 1));
        session.AppSampled += _ => sampled.TrySetResult();
        await sampled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var report = await session.FinishAsync(new MonkeyRunResult(new AdbCommandResult(0, "", ""), TimeSpan.FromSeconds(5), true, 1, 0), cancelled: false);

        Assert.NotEmpty(report.Device);
        Assert.Contains(report.App, a => a.Pid == 4987 && a.TotalPssKb == 132435);
        Assert.Equal(112, report.Gfx!.TotalFrames);
        var entry = Assert.Single(report.DropBox);
        Assert.Equal("com.android.settings", entry.Process);
        Assert.Equal(1, report.MonkeyCrashes);
        var stability = Assert.Single(report.Findings, f => f.Area == Loc.T("稳定性"));
        Assert.Equal(MonkeyFindingLevel.Problem, stability.Level);
        Assert.Contains("com.android.settings", stability.Text, StringComparison.Ordinal);
        Assert.Contains(report.Warnings, w => w.Contains("PSI", StringComparison.Ordinal));

        var text = MonkeyPerfAnalyzer.FormatReport(report);
        Assert.Contains("elapsed_s,cpu_pct", text, StringComparison.Ordinal);
        Assert.Contains("app_pss_mb", MonkeyPerfAnalyzer.FormatCsv(report), StringComparison.Ordinal);
    }

    private static AppMetricSample App(int seconds, int pid, long pss, long java = 0, int? activities = null) =>
        new(TimeSpan.FromSeconds(seconds), pid, pss, java, 0, 0, activities, null);

    private static DeviceMetricSample Device(int seconds, double battery, int status, double cap, int level, bool plugged) =>
        new(
            TimeSpan.FromSeconds(seconds),
            new DeviceMetricSnapshot(
                null,
                null,
                4_000_000,
                2_000_000,
                level,
                battery,
                plugged,
                status,
                null,
                null,
                null,
                [new CpuPolicyFreq("policy6", 1_000_000, (long)(2_000_000 * cap), 2_000_000)],
                null),
            20);
}
