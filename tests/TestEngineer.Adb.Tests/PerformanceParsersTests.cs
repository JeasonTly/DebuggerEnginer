using TestEngineer.Adb.Parsing;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Tests;

public sealed class PerformanceParsersTests
{
    [Fact]
    public void Top_Toybox_RealDevice_ParsesFramesAndSortColumnMarkers()
    {
        var frames = TopOutputParser.ParseFrames(Fixture.Read("V2531A-perf-top.txt"));

        Assert.Equal(2, frames.Count);
        var first = frames[0];
        Assert.Equal(800, first.TotalCapacityPercent);
        Assert.NotNull(first.IdlePercent);
        Assert.Equal(25, first.Processes.Count);

        var last = frames[^1];
        var server = Assert.Single(last.Processes, p => p.Name == "system_server");
        Assert.Equal(2280, server.Pid);
        Assert.Equal("system", server.User);
        Assert.Equal(48.0, server.CpuPercent);
        Assert.Equal(358L * 1024, server.ResKb);
        Assert.Contains(first.Processes, p => p.IsKernelThread && p.ResKb == 0);
    }

    [Fact]
    public void Top_HeaderWithBracketGluedToName_StillFindsNameColumn()
    {
        const string output = """
            800%cpu  29%user   0%nice  32%sys 725%idle   0%iow  14%irq   0%sirq   0%host
              PID USER         %CPU  RES[NAME]
             1249 root          1.5  46M zygote64
             3787 webview_zygote 0.0 24M webview_zygote
            """;

        var frame = Assert.Single(TopOutputParser.ParseFrames(output));
        Assert.Equal(2, frame.Processes.Count);
        Assert.Equal(new TopProcessSample(1249, "root", 1.5, 46L * 1024, "zygote64"), frame.Processes[0]);
        Assert.Equal("webview_zygote", frame.Processes[1].User);
    }

    [Fact]
    public void Top_LegacyToolbox_AlignsColumnsWhenPcyIsMissing()
    {
        const string output = """
            User 12%, System 5%, IOW 0%, IRQ 0%
            User 120 + Nice 0 + Sys 50 + Idle 800 + IOW 0 + IRQ 0 + SIRQ 0 = 970

              PID PR CPU% S  #THR     VSS     RSS PCY UID      Name
             1234  2  35% S    40 1500000K 180000K  fg u0_a12   com.example.app
                3  0   4% S     1      0K      0K     root     ksoftirqd/0
            """;

        var frame = Assert.Single(TopOutputParser.ParseFrames(output));
        Assert.Null(frame.TotalCapacityPercent);
        Assert.Equal(new TopProcessSample(1234, "u0_a12", 35, 180000, "com.example.app"), frame.Processes[0]);
        Assert.Equal(new TopProcessSample(3, "root", 4, 0, "ksoftirqd/0"), frame.Processes[1]);
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("5.6M", 5734L)]
    [InlineData("1.5G", 1572864L)]
    [InlineData("12345K", 12345L)]
    [InlineData("812", 812L)]
    [InlineData("-", null)]
    public void Top_SizeSuffixes(string text, long? expected) =>
        Assert.Equal(expected, TopOutputParser.ParseSizeKb(text));

    [Fact]
    public void CpuInfo_RealDevice_KeepsProcessLinesAndSkipsThreads()
    {
        var dump = CpuInfoDumpParser.Parse(Fixture.Read("V2531A-perf-cpuinfo.txt"));

        Assert.Equal("3.16 / 6.32 / 5.98", dump.Load);
        Assert.Equal(15, dump.TotalPercent);
        Assert.Equal(5.1, dump.TotalUserPercent);
        Assert.Equal(8, dump.TotalKernelPercent);
        Assert.Equal(0, dump.TotalIoWaitPercent);

        var server = Assert.Single(dump.Processes, p => p.Pid == 2280);
        Assert.Equal("system_server", server.Name);
        Assert.Equal(21, server.TotalPercent);
        Assert.Equal(11, server.UserPercent);
        Assert.Equal(9.4, server.KernelPercent);
        Assert.Equal(5616, server.MinorFaults);
        Assert.Equal(3, server.MajorFaults);

        // 线程行（binder:2280_16 等）不能被当成进程。
        Assert.DoesNotContain(dump.Processes, p => p.Name.StartsWith("binder:", StringComparison.Ordinal));
        Assert.Contains(dump.Processes, p => p.Name == "crtc_commit:88");
        var aiengine = Assert.Single(dump.Processes, p => p.Pid == 3997);
        Assert.Equal(240, aiengine.MajorFaults);
    }

    [Fact]
    public void CpuInfo_SignedNewAndExitedProcesses()
    {
        const string output = """
            Load: 1.0 / 1.0 / 1.0
            CPU usage from 1000ms to 0ms ago:
              20% 1000/system_server: 12% user + 8% kernel
                5% 1001/binder:1000_1: 3% user + 2% kernel
             +12% 4321/com.new.app: 10% user + 2% kernel / faults: 7 minor
               +1% 4322/RenderThread: 1% user + 0% kernel
             -3% 999/com.gone: 1% user + 2% kernel
            40% TOTAL: 30% user + 9% kernel + 1% iowait
            """;

        var dump = CpuInfoDumpParser.Parse(output);
        // 真机格式：带符号的进程行只缩进 1 格，不能被当成更浅的层级而把普通进程挤掉。
        Assert.Equal([1000, 4321, 999], dump.Processes.Select(p => p.Pid));
        Assert.Equal(new CpuInfoProcess(4321, "com.new.app", 12, 10, 2, 7, 0), dump.Processes[1]);
        Assert.Equal(1, dump.TotalIoWaitPercent);
    }

    [Fact]
    public void MemInfo_RealDevice_PrefersPssAndMapsOomGroups()
    {
        var summary = MemInfoDumpParser.ParseSummary(Fixture.Read("V2531A-perf-meminfo.txt"));

        Assert.False(summary.IsRss);
        var first = summary.Processes[0];
        Assert.Equal(new MemInfoProcess(14079, "com.tencent.mm", 601419, true), first);
        Assert.Equal(1638, summary.Processes.Single(p => p.Name == "surfaceflinger").Pid);
        Assert.Equal(5643188, summary.TotalRamKb);
        Assert.Equal(1188421, summary.FreeRamKb);
        Assert.Equal(5610921, summary.UsedRamKb);
        Assert.Equal("Native", summary.OomGroups[1638]);
        Assert.Equal("Cached", summary.OomGroups[18374]);
    }

    [Fact]
    public void MemInfo_RssOnlyDevice_FallsBack()
    {
        const string output = """
            Total RSS by process:
                200,000K: com.example (pid 10 / activities)
                 50,000K: surfaceflinger (pid 20)

            Total RSS by OOM adjustment:
                 50,000K: Native
                     50,000K: surfaceflinger (pid 20)
                200,000K: Foreground
                    200,000K: com.example (pid 10 / activities)

            Total RAM: 3,000,000K (status normal)
            """;

        var summary = MemInfoDumpParser.ParseSummary(output);
        Assert.True(summary.IsRss);
        Assert.Equal(2, summary.Processes.Count);
        Assert.Equal("Foreground", summary.OomGroups[10]);
        Assert.Equal("Native", summary.OomGroups[20]);
        Assert.Equal(3000000, summary.TotalRamKb);
    }

    [Fact]
    public void MemInfoApp_RealDevice_AppSummaryAndObjects()
    {
        var b = MemInfoDumpParser.ParseApp(Fixture.Read("V2531A-perf-meminfo-app.txt"));

        Assert.NotNull(b);
        Assert.Equal(14079, b.Pid);
        Assert.Equal("com.tencent.mm", b.ProcessName);
        Assert.Equal(84076, b.JavaHeapKb);
        Assert.Equal(87328, b.NativeHeapKb);
        Assert.Equal(78920, b.CodeKb);
        Assert.Equal(4720, b.StackKb);
        Assert.Equal(19584, b.GraphicsKb);
        Assert.Equal(53792, b.PrivateOtherKb);
        Assert.Equal(266221, b.SystemKb);
        Assert.Equal(594641, b.TotalPssKb);
        Assert.Equal(205987, b.TotalSwapPssKb);
        Assert.Equal(1, b.Activities);
        Assert.Equal(4103, b.Views);
        Assert.Equal(23432, b.BitmapMallocedKb);
    }

    [Fact]
    public void MemInfoApp_NativeProcess_GraphicsDominates()
    {
        var b = MemInfoDumpParser.ParseApp(Fixture.Read("V2531A-perf-meminfo-native.txt"));

        Assert.NotNull(b);
        Assert.Null(b.Pid); // 原生进程的输出没有 “** MEMINFO in pid” 头。
        Assert.Equal(75980, b.GraphicsKb);
        Assert.Equal(117944, b.TotalPssKb);
        Assert.Null(b.Activities);
    }

    [Fact]
    public void MemInfoApp_LegacyTotalAndMissingProcess()
    {
        const string legacy = """
            ** MEMINFO in pid 42 [com.old] **
             App Summary
                                   Pss(KB)
                                    ------
                       Java Heap:     5000
                     Native Heap:    20000
                            Code:     1000
                           Stack:      100
                        Graphics:     2000
                   Private Other:      400
                          System:     1500

                           TOTAL:    30000      TOTAL SWAP (KB):      12
            """;

        var b = MemInfoDumpParser.ParseApp(legacy);
        Assert.NotNull(b);
        Assert.Equal(30000, b.TotalPssKb);
        Assert.Equal(12, b.TotalSwapPssKb);
        Assert.Null(MemInfoDumpParser.ParseApp("No process found for: 99999"));
        Assert.Null(MemInfoDumpParser.ParseApp(""));
    }

    [Fact]
    public void ProcStatusBlocks()
    {
        const string output = "== 14079\nVmSwap:\t  226800 kB\nThreads:\t292\n== 1638\nThreads:\t35\n== 777\n";

        var map = MemInfoDumpParser.ParseStatusBlocks(output);
        Assert.Equal(2, map.Count);
        Assert.Equal(new ProcessStatusInfo(14079, 292, 226800), map[14079]);
        Assert.Equal(35, map[1638].Threads);
    }
}
