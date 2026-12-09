using TestEngineer.Adb.Parsing;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Tests;

public sealed class PerformanceAnalysisTests
{
    private static TopFrame Frame(params TopProcessSample[] processes) => new(800, 50, 30, 700, processes);

    [Fact]
    public void AggregateCpu_AveragesAcrossFramesAndDropsTopItself()
    {
        var frames = new[]
        {
            Frame(new(10, "u0_a1", 40, 1000, "com.busy"), new(20, "shell", 9, 10, "top"), new(30, "system", 2, 10, "system_server")),
            Frame(new(10, "u0_a1", 20, 1000, "com.busy"), new(30, "system", 6, 10, "system_server")),
        };

        var ranked = PerformanceAnalyzer.AggregateCpu(frames, 5);

        Assert.Equal([10, 30], ranked.Select(r => r.Pid));
        Assert.Equal(30, ranked[0].Average);
        Assert.Equal(40, ranked[0].Peak);
        Assert.Equal(2, ranked[0].Hits);
        Assert.Equal(4, ranked[1].Average);
    }

    [Fact]
    public void DescribeCpu_KernelHeavyBackgroundProcess()
    {
        var agg = new CpuAggregate(10, "com.bg", "u0_a1", 12, 30, 2);
        var info = new CpuInfoProcess(10, "com.bg", 8, 2, 6, 0, 150);

        var hot = PerformanceAnalyzer.DescribeCpu(agg, info, new ProcessStatusInfo(10, 260, null), "Cached", 3);

        Assert.Equal("内核态", hot.MainCategory);
        Assert.Contains("内核态占 75%", hot.Conclusion);
        Assert.Contains("主缺页 150", hot.Conclusion);
        Assert.Contains("线程 260", hot.Conclusion);
        Assert.Contains("后台", hot.Conclusion);
        Assert.Contains("峰值 30.0%", hot.Conclusion);
    }

    [Fact]
    public void DescribeCpu_UserHeavyAndKernelThread()
    {
        var user = PerformanceAnalyzer.DescribeCpu(
            new CpuAggregate(1, "com.game", "u0_a2", 50, 55, 3), new CpuInfoProcess(1, "com.game", 40, 36, 4, 0, 0), null, "Foreground", 3);
        Assert.Equal("用户态", user.MainCategory);
        Assert.Contains("持续占用", user.Conclusion);

        var kthread = PerformanceAnalyzer.DescribeCpu(new CpuAggregate(2, "[kswapd0]", "root", 8, 8, 1), null, null, null, 1);
        Assert.Equal("内核线程", kthread.MainCategory);
        Assert.Contains("内存紧张", kthread.Conclusion);

        var unknown = PerformanceAnalyzer.DescribeCpu(new CpuAggregate(3, "com.x", "u0_a3", 5, 5, 1), null, null, null, 1);
        Assert.Equal("CPU", unknown.MainCategory);
    }

    [Fact]
    public void DescribeMemory_NativeHeapDominant_SuspectsNativeLeak()
    {
        var b = new AppMemoryBreakdown(5, "com.leak", 20_000, 300_000, 10_000, 1_000, 20_000, 5_000, 44_000, 400_000, 150_000, 8, 12_000, 80 * 1024);

        var hot = PerformanceAnalyzer.DescribeMemory(new MemInfoProcess(5, "com.leak", 400_000, true), b, null, "Previous");

        Assert.Equal("Native Heap", hot.MainCategory);
        Assert.Equal(0.75, hot.MainShare);
        Assert.Contains("Native Heap 占 75%", hot.Conclusion);
        Assert.Contains("原生内存泄漏", hot.Conclusion);
        Assert.Contains("Bitmap", hot.Conclusion);
        Assert.Contains("Activity 8", hot.Conclusion);
        Assert.Contains("View 对象 12000", hot.Conclusion);
        Assert.Contains("ZRAM", hot.Conclusion);
        Assert.Contains("后台", hot.Conclusion);
    }

    [Fact]
    public void DescribeMemory_RealDevice_SystemDominantPointsToControllablePart()
    {
        var b = MemInfoDumpParser.ParseApp(Fixture.Read("V2531A-perf-meminfo-app.txt"));

        var hot = PerformanceAnalyzer.DescribeMemory(new MemInfoProcess(14079, "com.tencent.mm", 601419, true), b, null, "Foreground");

        Assert.Equal("System", hot.MainCategory);
        Assert.Equal(594641, hot.PssKb);
        Assert.Contains("应用可控部分以 Native Heap 为主", hot.Conclusion);
    }

    [Fact]
    public void DescribeMemory_WithoutBreakdown()
    {
        var hot = PerformanceAnalyzer.DescribeMemory(new MemInfoProcess(1, "init", 8000, false), null, null, "Native");
        Assert.Equal("PSS", hot.MainCategory);
        Assert.Equal(8000, hot.PssKb);
    }

    [Fact]
    public async Task Service_RunsAllStepsAndBuildsReport()
    {
        var runner = new FakeAdbRunner()
            .WhenShellContains("top -b", Fixture.Read("V2531A-perf-top.txt"))
            .WhenShellContains("dumpsys cpuinfo", Fixture.Read("V2531A-perf-cpuinfo.txt"))
            .WhenShellContains("dumpsys meminfo 14079", Fixture.Read("V2531A-perf-meminfo-app.txt"))
            .WhenShellContains("dumpsys meminfo 1638", Fixture.Read("V2531A-perf-meminfo-native.txt"))
            .WhenShellContains("dumpsys meminfo ", "No process found")
            .WhenShellContains("dumpsys meminfo", Fixture.Read("V2531A-perf-meminfo.txt"))
            .WhenShellContains("/proc/$p/status", "== 2280\nThreads:\t521\n== 14079\nThreads:\t292\n");
        var service = new PerformanceAnalysisService(runner);
        var progress = new List<RunningTaskState>();

        var report = await service.AnalyzeAsync("SER", new PerformanceAnalysisOptions(Samples: 1, TopCount: 8), new SyncProgress(progress.Add));

        Assert.Equal(1, report.Samples);
        Assert.Equal(800, report.CpuCapacityPercent);
        Assert.Equal(8, report.Cpu.Count);
        Assert.Equal("system_server", report.Cpu[0].Name);
        Assert.Equal(521, report.Cpu[0].Threads);
        Assert.Equal(11, report.Cpu[0].UserPercent);
        Assert.DoesNotContain(report.Cpu, c => c.Name == "top");
        Assert.Equal(8, report.Memory.Count);
        Assert.Equal("com.tencent.mm", report.Memory[0].Name);
        Assert.Equal("System", report.Memory[0].MainCategory);
        Assert.Contains(report.Memory, m => m.Name == "surfaceflinger" && m.MainCategory == "Graphics" && m.OomGroup == "Native");
        Assert.Equal(5643188, report.TotalRamKb);
        Assert.NotEmpty(progress);

        var text = PerformanceAnalyzer.FormatReport(report);
        Assert.Contains("CPU Top 8", text);
        Assert.Contains("com.tencent.mm (pid 14079)", text);
        Assert.Contains("Graphics", text);
    }

    [Fact]
    public async Task Service_FallsBackToLegacyTopAndWarnsOnFailures()
    {
        const string legacy = """
            User 12%, System 5%, IOW 0%, IRQ 0%
              PID PR CPU% S  #THR     VSS     RSS PCY UID      Name
             1234  2  35% S    40 1500000K 180000K  fg u0_a12   com.example.app

            User 10%, System 5%, IOW 0%, IRQ 0%
              PID PR CPU% S  #THR     VSS     RSS PCY UID      Name
             1234  2  25% S    40 1500000K 180000K  fg u0_a12   com.example.app
            """;
        var runner = new FakeAdbRunner()
            .WhenShellContains("top -b", "top: Unknown option b", exitCode: 1)
            .WhenShellContains("top -n", legacy);
        var service = new PerformanceAnalysisService(runner);

        var report = await service.AnalyzeAsync("SER", new PerformanceAnalysisOptions(Samples: 1));

        var only = Assert.Single(report.Cpu);
        Assert.Equal(25, only.AverageCpuPercent);
        Assert.Empty(report.Memory);
        Assert.Contains(report.Warnings, w => w.Contains("dumpsys meminfo", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_NothingAvailable_Throws()
    {
        var service = new PerformanceAnalysisService(new FakeAdbRunner());
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.AnalyzeAsync("SER", new PerformanceAnalysisOptions()));
    }

    private sealed class SyncProgress(Action<RunningTaskState> action) : IProgress<RunningTaskState>
    {
        public void Report(RunningTaskState value) => action(value);
    }
}
