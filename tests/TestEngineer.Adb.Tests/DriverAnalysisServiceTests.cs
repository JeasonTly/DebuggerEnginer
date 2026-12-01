using System.Buffers.Binary;
using System.Text;
using TestEngineer.Core.Models;
using Xunit;

namespace TestEngineer.Adb.Tests;

public sealed class DriverAnalysisServiceTests
{
    [Fact]
    public async Task CaptureBusDevices_ReportsShellErrorWithoutRunningOptionalNodeScan()
    {
        const string error = "sh: syntax error: unexpected '('";
        var runner = new FakeAdbRunner().When(
            args => args.Count >= 2 && args[1].Contains("<<<TE:BUS_ITEMS>>>", StringComparison.Ordinal),
            _ => AdbCommandResult.Failure(error, exitCode: 1));
        var svc = new DriverAnalysisService(runner);

        var snapshot = await svc.CaptureBusDevicesAsync("S30");

        Assert.Equal(DriverFieldStatus.TransportFailed, snapshot.Status);
        Assert.Contains(error, snapshot.StatusMessage, StringComparison.Ordinal);
        Assert.Contains(error, snapshot.RawOutput, StringComparison.Ordinal);
        Assert.Empty(snapshot.Devices);
        Assert.DoesNotContain(runner.Calls, call => call.Args.Any(
            arg => arg.Contains("<<<TE:CLASS_NODES>>>", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ProbeEnvironment_DetectsKernelToolsDebugfsAndRoot()
    {
        var runner = new FakeAdbRunner()
            .WhenShellContains("DEBUGFS=", """
                UNAME=6.6.127-android15
                SDK=35
                TYPE=userdebug
                DBG=1
                SOC=QTI/SM4450
                UID=0
                SELINUX=Permissive
                BOOTID=boot-abc-123
                DEBUGFS=/sys/kernel/debug
                DMESG_W=0
                DEV_KMSG=1
                BIN_tinymix=/system/bin/tinymix
                BIN_gpioinfo=/system/bin/gpioinfo
                """);

        var svc = new DriverAnalysisService(runner);
        var env = await svc.ProbeEnvironmentAsync("SER001");

        Assert.True(env.IsRoot);
        Assert.Equal(6, env.KernelMajor);
        Assert.Equal(6, env.KernelMinor);
        Assert.Equal("boot-abc-123", env.BootId);
        Assert.Equal("Permissive", env.SeLinuxMode);
        Assert.Equal("/sys/kernel/debug", env.DebugfsRoot);
        Assert.True(env.CanReadDevKmsg);
        Assert.True(env.HasTool("tinymix"));
        Assert.True(env.HasTool("gpioinfo"));
    }

    [Fact]
    public async Task StreamKernelLog_UsesDevKmsgWithoutProcKmsg_AndEmitsRingBufferSkipNotice()
    {
        var runner = new FakeAdbRunner()
            .WhenShellContains("exec cat /dev/kmsg", """
                6,100,1000000,-;init: starting service 'vendor.audio-hal'
                 SUBSYSTEM=init
                4,105,2500000,-;i2c_geni 994000.i2c: Bus arbitration lost
                """);

        var svc = new DriverAnalysisService(runner);
        var lines = new List<string>();

        var res = await svc.StreamKernelLogAsync("SER001", KernelLogFollowMode.DevKmsg, lines.Add);

        Assert.True(res.Succeeded);
        // 严禁接触破坏性单读者接口 /proc/kmsg
        Assert.DoesNotContain(runner.Calls, c => string.Join(' ', c.Args).Contains("/proc/kmsg", StringComparison.Ordinal));
        Assert.Equal(3, lines.Count);
        Assert.Contains("跳过 4 条记录", lines[1], StringComparison.Ordinal);
        Assert.Contains("Bus arbitration lost", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyAndRestoreAudioRouteSteps_SavesOriginalValuesAndRestoresInReverseOrder()
    {
        var setCalls = new List<string>();
        var runner = new FakeAdbRunner()
            .When(
                args => args.Count >= 2 && args[0] == "shell" && args[1].Contains("PRI_MI2S_RX Audio Mixer MultiMedia1", StringComparison.Ordinal),
                args =>
                {
                    var cmd = args[1];
                    if (cmd.Contains("'\\''1'\\''", StringComparison.Ordinal) || cmd.Contains("'\\''0'\\''", StringComparison.Ordinal))
                    {
                        setCalls.Add(cmd);
                        return new AdbCommandResult(0, string.Empty, string.Empty);
                    }

                    return new AdbCommandResult(0, "PRI_MI2S_RX Audio Mixer MultiMedia1: >0 1", string.Empty);
                })
            .When(
                args => args.Count >= 2 && args[0] == "shell" && args[1].Contains("RX1 Digital Volume", StringComparison.Ordinal),
                args =>
                {
                    var cmd = args[1];
                    if (cmd.Contains("'\\''84'\\''", StringComparison.Ordinal) || cmd.Contains("'\\''60'\\''", StringComparison.Ordinal))
                    {
                        setCalls.Add(cmd);
                        return new AdbCommandResult(0, string.Empty, string.Empty);
                    }

                    return new AdbCommandResult(0, "RX1 Digital Volume: 60 60 (range 0->100)", string.Empty);
                });

        var svc = new DriverAnalysisService(runner);
        var rawLines = new[]
        {
            "tinymix \"PRI_MI2S_RX Audio Mixer MultiMedia1\" 1",
            "tinymix \"RX1 Digital Volume\" \"84 84\"",
        };

        var apply = await svc.ApplyAudioRouteStepsAsync("SER001", 0, rawLines, TinyMixSyntax.LegacyPositional);
        Assert.True(apply.Succeeded);
        Assert.Equal(2, apply.Steps.Count);

        setCalls.Clear();
        var restore = await svc.RestoreAudioRouteStepsAsync("SER001", apply.Steps, TinyMixSyntax.LegacyPositional);
        Assert.True(restore.Succeeded);
        Assert.Equal(2, setCalls.Count);
        // 逆序恢复：先恢复音量 60 60，再恢复开关 0
        Assert.Contains("RX1 Digital Volume", setCalls[0], StringComparison.Ordinal);
        Assert.Contains("'\\''60'\\'' '\\''60'\\''", setCalls[0], StringComparison.Ordinal);
        Assert.Contains("PRI_MI2S_RX Audio Mixer MultiMedia1", setCalls[1], StringComparison.Ordinal);
        Assert.Contains("'\\''0'\\''", setCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaptureAudioSession_UsesIsolatedPidWithoutPkill_AndCreatesRepairedCopyOnBrokenWavHeader()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "te-driver-svc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var localWav = Path.Combine(tempDir, "captured.wav");
            var runner = new FakeAdbRunner()
                .WhenShellContains("mkdir -p", string.Empty)
                .WhenShellContains("exec tinycap", "TE_SESSION_PID=4321|987654\nCapturing sample: 2 ch, 48000 hz, 16 bit\n")
                .WhenShellContains("kill -INT", string.Empty)
                .WhenShellContains("READY=1", "READY=1\n")
                .When(
                    args => args.Count == 3 && args[0] == "pull",
                    args =>
                    {
                        WriteTruncatedHeaderWav(args[2]);
                        return new AdbCommandResult(0, "1 file pulled", string.Empty);
                    })
                .WhenShellContains("rm -rf", string.Empty);

            var svc = new DriverAnalysisService(runner);
            var start = await svc.StartCaptureAudioAsync("SER001", "boot-777", cardId: 0, deviceId: 10, sampleRate: 48000, channels: 2, bitsPerSample: 16);
            Assert.True(start.Succeeded);
            Assert.NotNull(start.Session);
            Assert.Equal(4321, start.Session!.RemotePid);
            Assert.Equal("987654", start.Session.ProcStartIdentity);

            var fin = await svc.StopAndPullCaptureAudioAsync(start.Session, start.RunningTask, localWav);
            Assert.True(fin.Succeeded);
            Assert.True(File.Exists(localWav));
            Assert.NotNull(fin.RepairedCopyPath);
            Assert.True(File.Exists(fin.RepairedCopyPath!));

            // 严禁使用 pkill / killall 群杀进程
            Assert.DoesNotContain(runner.Calls, c => string.Join(' ', c.Args).Contains("pkill", StringComparison.Ordinal));
            Assert.DoesNotContain(runner.Calls, c => string.Join(' ', c.Args).Contains("killall", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteDeviceShellStream_BlocksBareInteractiveSu_AllowsPipeline()
    {
        var runner = new FakeAdbRunner()
            .WhenShellContains("dmesg | tail", "line-a\nline-b\n");

        var svc = new DriverAnalysisService(runner);
        var blockedOut = new List<string>();
        var blocked = await svc.ExecuteDeviceShellStreamAsync("SER001", "su", blockedOut.Add);
        Assert.False(blocked.Succeeded);
        Assert.Single(blockedOut);

        var okOut = new List<string>();
        var ok = await svc.ExecuteDeviceShellStreamAsync("SER001", "dmesg | tail -n 2", okOut.Add);
        Assert.True(ok.Succeeded);
        Assert.Equal(["line-a", "line-b"], okOut);
    }

    private static void WriteTruncatedHeaderWav(string path)
    {
        using var fs = File.Create(path);
        Span<byte> header = stackalloc byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(header[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], 0);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(header[8..12]);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], 48000);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], 192000);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16);
        Encoding.ASCII.GetBytes("data").CopyTo(header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], 0);
        fs.Write(header);
        fs.Write(new byte[401]);
    }
}
