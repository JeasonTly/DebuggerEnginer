using System.Buffers.Binary;
using System.Text;
using TestEngineer.Core.Drivers;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Tests;

public sealed class DriverParsersTests
{
    private static DriverCaptureMeta Meta(string serial = "192.168.1.6:5555", string? bootId = "boot-1") =>
        new(serial, bootId, DateTimeOffset.Parse("2026-12-01T09:30:00+08:00"), "test", 0, string.Empty);

    [Fact]
    public void Gpio_CharDevOnly_ReportsControllersAndPermissionHint()
    {
        const string raw = """
            <<<TE:SYSFS_CHIPS>>>
            <<<TE:CHARDEV>>>
            CHAR	gpiochip0	/dev/gpiochip0
            CHAR	gpiochip1	/dev/gpiochip1
            <<<TE:GPIOINFO>>>
            gpioinfo: /dev/gpiochip0: Permission denied
            <<<TE:DEBUGFS_GPIO>>>
            __DENIED__
            """;

        var snap = GpioOutputParser.Parse(Meta(), raw);
        Assert.Equal(DriverFieldStatus.PermissionDenied, snap.Status);
        Assert.Equal(2, snap.Controllers.Count);
        Assert.Contains("gpiochip", snap.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("adb root", snap.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(snap.Lines);
    }

    [Fact]
    public void Gpio_MissingDebugfsMount_SurfacesRemountHint()
    {
        const string raw = """
            <<<TE:DEBUGFS_MOUNT>>>
            STATUS=missing
            ROOT=/sys/kernel/debug
            HINT=重启后需先挂载 debugfs：mount -t debugfs none /sys/kernel/debug（通常需要 adb root）
            <<<TE:DEBUGFS_GPIO>>>
            __NOT_FOUND__
            """;

        var snap = GpioOutputParser.Parse(Meta(), raw);
        Assert.Equal(DriverFieldStatus.NotProvided, snap.Status);
        Assert.Contains("mount -t debugfs none /sys/kernel/debug", snap.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(snap.Lines);
    }

    [Fact]
    public void Gpio_StandardDebugfs_ParsesBankNameConsumerAndGlobalGpio()
    {
        const string raw = """
            <<<TE:DEBUGFS_MOUNT>>>
            STATUS=already
            ROOT=/sys/kernel/debug
            <<<TE:DEBUGFS_GPIO>>>
            gpiochip0: GPIOs 512-648, parent: platform/f000000.pinctrl, f000000.pinctrl:
             gpio-589 (GPIOA_13             |avout_mute          ) out hi
             gpio-638 (GPIOD_10             |hp-det              ) in  lo IRQ
            """;

        var snap = GpioOutputParser.Parse(Meta(), raw);
        Assert.Equal(DriverFieldStatus.Available, snap.Status);

        var mute = Assert.Single(snap.Lines, l => l.GlobalGpio == 589);
        Assert.Equal(77, mute.Offset); // 589 - 512
        Assert.Equal("GPIOA_13", mute.LineName);
        Assert.Equal("avout_mute", mute.Consumer);
        Assert.Equal("out", mute.Direction);
        Assert.Equal("hi", mute.EffectiveLevel);

        var hp = Assert.Single(snap.Lines, l => l.GlobalGpio == 638);
        Assert.Equal("GPIOD_10", hp.LineName);
        Assert.Equal("hp-det", hp.Consumer);
        Assert.Equal("in", hp.Direction);
        Assert.Equal("lo", hp.EffectiveLevel);
        Assert.Contains("debugfs=/sys/kernel/debug", snap.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Gpio_QcomSpacedColon_ParsesOffsetAndLevels()
    {
        // EX201 / 部分高通 BSP：gpio 编号与冒号之间有空格
        const string raw = """
            <<<TE:DEBUGFS_MOUNT>>>
            STATUS=already
            ROOT=/sys/kernel/debug
            <<<TE:DEBUGFS_GPIO>>>
            gpiochip0: GPIOs 512-648, parent: platform/f000000.pinctrl, f000000.pinctrl:
             gpio0   : out low  func0 2mA pull down
             gpio77  : out low  func0 2mA pull down
             gpio4   : in  high func1 2mA pull up
            """;

        var snap = GpioOutputParser.Parse(Meta(), raw);
        Assert.Equal(DriverFieldStatus.Available, snap.Status);
        Assert.Equal(3, snap.Lines.Count);

        var g0 = Assert.Single(snap.Lines, l => l.Offset == 0);
        Assert.Equal(512, g0.GlobalGpio);
        Assert.Equal("out", g0.Direction);
        Assert.Equal("lo", g0.EffectiveLevel);

        var g77 = Assert.Single(snap.Lines, l => l.Offset == 77);
        Assert.Equal(589, g77.GlobalGpio); // 512 + 77
        Assert.Equal("out", g77.Direction);

        var g4 = Assert.Single(snap.Lines, l => l.Offset == 4);
        Assert.Equal("in", g4.Direction);
        Assert.Equal("hi", g4.EffectiveLevel);
    }

    [Fact]
    public void Gpio_Qcom44MuxNumberIsNotParsedAsLevel_AndNewQcomLevelIsParsed()
    {
        const string raw = """
            <<<TE:SYSFS_CHIPS>>>
            CHIP	gpiochip0	/sys/class/gpio/gpiochip0	0	180	1000000.pinctrl
            <<<TE:DEBUGFS_GPIO>>>
            GPIOs 0-179, platform/1000000.pinctrl, 1000000.pinctrl:
             gpio42: in   2 2mA no pull
             gpio43: out  high func0 4mA pull up
            """;

        var snap = GpioOutputParser.Parse(Meta(), raw);

        Assert.Equal(DriverFieldStatus.Available, snap.Status);
        var g42 = Assert.Single(snap.Lines, l => l.Offset == 42);
        Assert.Equal("in", g42.Direction);
        Assert.Equal("func2", g42.MuxFunction);
        Assert.Equal("未提供", g42.DinLevel);
        Assert.Equal("未提供", g42.EffectiveLevel);
        Assert.Equal("no-pull", g42.PullBias);

        var g43 = Assert.Single(snap.Lines, l => l.Offset == 43);
        Assert.Equal("out", g43.Direction);
        Assert.Equal("hi", g43.DoutLevel);
        Assert.Equal("hi", g43.EffectiveLevel);
        Assert.Equal("pull-up", g43.PullBias);
    }

    [Fact]
    public void Gpio_MergesGpioInfoWithPinconf_RecordsConflicts_AndComputesSameBootDelta()
    {
        const string raw1 = """
            <<<TE:GPIOINFO>>>
            gpiochip0 - 64 lines:
            	line  10: "tp_rst" "goodix_ts" output active-low [used]
            <<<TE:PINCONF>>>
            pin 10 (GPIO_10): output-low, pull up
            """;
        const string raw2 = """
            <<<TE:GPIOINFO>>>
            gpiochip0 - 64 lines:
            	line  10: "tp_rst" "goodix_ts" output active-low [used]
            <<<TE:PINCONF>>>
            pin 10 (GPIO_10): output-high, pull up
            """;

        var snap1 = GpioOutputParser.Parse(Meta("S1", "B1"), raw1);
        var line1 = Assert.Single(snap1.Lines);
        Assert.Equal("tp_rst", line1.LineName);
        Assert.Equal("goodix_ts", line1.Consumer);
        Assert.True(line1.ActiveLow);
        Assert.Equal("lo", line1.EffectiveLevel);
        Assert.Contains("gpioinfo", line1.Sources);
        Assert.Contains("pinconf", line1.Sources);

        var snap2 = GpioOutputParser.Parse(Meta("S1", "B1"), raw2, previousForSameBoot: snap1);
        var line2 = Assert.Single(snap2.Lines);
        Assert.True(line2.HasDelta);
        Assert.Contains("lo→hi", line2.DeltaNote, StringComparison.Ordinal);

        // 不同 boot_id 不得跨重启伪造跳变
        var snapRebooted = GpioOutputParser.Parse(Meta("S1", "B2"), raw1, previousForSameBoot: snap2);
        Assert.False(Assert.Single(snapRebooted.Lines).HasDelta);
    }

    [Fact]
    public void Gpio_MtkHeaderAndCompactRows_SeparateDinAndDout()
    {
        const string raw = """
            <<<TE:MTK_GPIO>>>
            PIN: [MODE] [DIR] [DOUT] [DIN] [PULL_EN] [PULL_SEL] [IES]
             12: 0 0 1 0 1 1 1
             15: 01100010
            """;

        var snap = GpioOutputParser.Parse(Meta(), raw);

        var p12 = Assert.Single(snap.Lines, x => x.Offset == 12);
        Assert.Equal("in", p12.Direction);
        Assert.Equal("lo", p12.DinLevel);
        Assert.Equal("hi", p12.DoutLevel);
        Assert.Equal("lo", p12.EffectiveLevel); // 输入引脚优先显示 DIN

        var p15 = Assert.Single(snap.Lines, x => x.Offset == 15);
        Assert.Equal("out", p15.Direction);
        Assert.Equal("hi", p15.DoutLevel);
        Assert.Equal("lo", p15.DinLevel);
        Assert.Equal("hi", p15.EffectiveLevel);
    }

    [Fact]
    public void Bus_HandlesRealUserDevicePermissionDeniedAttributes_MuxAndParentAttribution()
    {
        const string raw = """
            <<<TE:BUS_ITEMS>>>
            ITEM	i2c	i2c-0	/sys/devices/platform/soc/990000.i2c/i2c-0	UNBOUND		QUP I2C Adapter	__MISSING__	__MISSING__
            ITEM	i2c	i2c-5	/sys/devices/platform/soc/990000.i2c/i2c-0/i2c-mux/i2c-5	UNBOUND		pca954x-0	__MISSING__	__MISSING__
            ITEM	i2c	0-0028	/sys/devices/platform/soc/990000.i2c/i2c-0/0-0028	BOUND	et5904	__DENIED__	__DENIED__	__DENIED__
            ITEM	i2c	5-0038	/sys/devices/platform/soc/990000.i2c/i2c-0/i2c-mux/i2c-5/5-0038	BOUND	focaltech_ts	ft8719	i2c:ft8719	focaltech,fts
            ITEM	spi	spi0.0	/sys/devices/platform/soc/980000.spi/spi_master/spi0/spi0.0	UNBOUND		__MISSING__	spi:irled	qcom,irled
            <<<TE:CLASS_NODES>>>
            NODE	input	event5	/sys/devices/platform/soc/990000.i2c/i2c-0/i2c-mux/i2c-5/5-0038/input/input5/event5	input/event5
            NODE	regulator	regulator.22	/sys/devices/platform/soc/990000.i2c/i2c-0/0-0028/regulator/regulator.22	
            <<<TE:DEV_NODES>>>
            /dev/input/event5
            """;

        var snap = BusDeviceParser.Parse(Meta(), raw);

        Assert.Equal(DriverFieldStatus.Available, snap.Status);
        var mux = Assert.Single(snap.Devices, d => d.DeviceId == "i2c-5");
        Assert.Equal(DriverBusRole.MuxChannel, mux.Role);

        var pmic = Assert.Single(snap.Devices, d => d.DeviceId == "0-0028");
        Assert.Equal(DriverBindingState.Bound, pmic.BindingState);
        Assert.Equal("et5904", pmic.DriverName);
        Assert.Equal(DriverFieldStatus.PermissionDenied, pmic.NameStatus);
        Assert.Contains("regulator:regulator.22", pmic.NodesSummary, StringComparison.Ordinal);

        var tp = Assert.Single(snap.Devices, d => d.DeviceId == "5-0038");
        Assert.Equal("/dev/input/event5", Assert.Single(tp.Nodes).DisplayPath);
        Assert.True(tp.Nodes[0].AttributionConfirmed);

        var spi = Assert.Single(snap.Devices, d => d.DeviceId == "spi0.0");
        Assert.Equal(DriverBindingState.Unbound, spi.BindingState);
    }

    [Fact]
    public void Bus_PreservesSpiCompatibleCommasAndFlagsVirtualSpiNodeAsUnconfirmed()
    {
        const string raw = "<<<TE:BUS_ITEMS>>>\n"
            + "/sys/bus/i2c/devices: Permission denied\n"
            + "ITEM\tspi\tspi2.0\t/sys/devices/platform/spi2/spi2.0\tBOUND\tssx1207\t__MISSING__\tspi:ssx1207\tsecic,ssx1207|vendor,alternate|\n"
            + "<<<TE:DEV_NODES>>>\n/dev/spidev2.0";

        var snapshot = BusDeviceParser.Parse(Meta(), raw);

        Assert.Equal(DriverFieldStatus.Available, snapshot.Status);
        Assert.Contains("部分总线权限受限", snapshot.StatusMessage, StringComparison.Ordinal);
        var device = Assert.Single(snapshot.Devices);
        Assert.Equal(new[] { "secic,ssx1207", "vendor,alternate" }, device.Compatibles);
        var node = Assert.Single(device.Nodes);
        Assert.Equal("/dev/spidev2.0", node.DevNodePath);
        Assert.False(node.AttributionConfirmed);
    }

    [Fact]
    public void KernelBoot_ParsesDevKmsg_SingleVsRepeatedRestarting_AndDeferred()
    {
        var (formatted, seq) = KernelBootParser.FormatDevKmsgLine("3,412,5820000,-;i2c_geni 990000.i2c: i2c error -107");
        Assert.Equal(412UL, seq);
        Assert.Contains("<ERR>", formatted, StringComparison.Ordinal);
        Assert.Contains("5.820000", formatted, StringComparison.Ordinal);
        Assert.Null(KernelBootParser.FormatDevKmsgLine(" SUBSYSTEM=platform").FormattedLine);

        const string bootRaw = """
            <<<TE:BOOT_PROPS>>>
            UPTIME=124.50 400.10
            BOOT_COMPLETED=1
            DEV_BOOTCOMPLETE=1
            BOOT_REASON=reboot,adb
            <<<TE:DEFERRED>>>
            990000.i2c:panel@0
            <<<TE:INIT_SVC>>>
            [init.svc.vendor.audio-hal]: [restarting]
            [init.svc.logd]: [running]
            <<<TE:PSTORE>>>
            console-ramoops-0
            <<<TE:DMESG_TAIL>>>
            [    1.204110] panel: probe of 990000.i2c:panel@0 failed with error -517
            [   12.000000] init: starting service
            """;

        var first = KernelBootParser.ParseBootSummary(Meta(), bootRaw);
        var svc1 = Assert.Single(first.AbnormalServices);
        Assert.False(svc1.IsRepeatedlyRestarting);
        Assert.Single(first.DeferredDevices);
        Assert.Single(first.PstoreEntries);
        Assert.Single(first.ProbeErrorLines);

        var prev = first.AbnormalServices.ToDictionary(s => s.Name, s => s.RestartObservedCount);
        var second = KernelBootParser.ParseBootSummary(Meta(), bootRaw, previousRestartCounts: prev);
        Assert.True(Assert.Single(second.AbnormalServices).IsRepeatedlyRestarting);
    }

    [Fact]
    public void Input_DistinguishesDirectTouchscreenFromFingerprintTouchCandidate()
    {
        // 基于真机 V2531A 采集样本：vivo_ts 有 INPUT_PROP_DIRECT，vivo_fp 有 MT 轴但无 DIRECT
        const string raw = """
            <<<TE:GETEVENT_LP>>>
            add device 1: /dev/input/event6
              name:     "vivo_fp"
              events:
                KEY (0001): 00fe
                ABS (0003): ABS_MT_POSITION_X     : value 0, min 0, max 1000, fuzz 0, flat 0, resolution 0
                            ABS_MT_POSITION_Y     : value 0, min 0, max 1000, fuzz 0, flat 0, resolution 0
              input props:
                <none>
            add device 2: /dev/input/event5
              name:     "vivo_ts"
              events:
                KEY (0001): BTN_TOOL_FINGER       BTN_TOUCH
                ABS (0003): ABS_MT_SLOT           : value 0, min 0, max 9, fuzz 0, flat 0, resolution 0
                            ABS_MT_POSITION_X     : value 0, min 0, max 719, fuzz 0, flat 0, resolution 0
                            ABS_MT_POSITION_Y     : value 0, min 0, max 1569, fuzz 0, flat 0, resolution 0
              input props:
                INPUT_PROP_DIRECT
            add device 3: /dev/input/event0
              name:     "gpio-keys"
              events:
                KEY (0001): KEY_VOLUMEUP
              input props:
                <none>
            """;

        var snap = InputDeviceParser.Parse(Meta(), raw);

        Assert.Equal(3, snap.Devices.Count);
        Assert.Equal(InputDeviceKind.Touchscreen, snap.Devices[0].Kind);
        Assert.Equal("vivo_ts", snap.Devices[0].Name);
        Assert.Equal("0..719", snap.Devices[0].AxisXRange);

        var fp = Assert.Single(snap.Devices, d => d.Name == "vivo_fp");
        Assert.Equal(InputDeviceKind.TouchCandidate, fp.Kind);

        var key = Assert.Single(snap.Devices, d => d.Name == "gpio-keys");
        Assert.Equal(InputDeviceKind.KeySwitch, key.Kind);
    }

    [Fact]
    public void Sensor_ParsesRealV2531ADump_IncludingEmptyStringTypeMaskedAndConnections()
    {
        const string raw = """
            Captured at: 09:25:57.577
            Sensor Device:
            Total 30 h/w sensors, 30 running 0 disabled clients:
            0x000000bf) active-count = 5; sampling_period(ms) = {200.0, 1.0}, selected = 1.00 ms; batching_period(ms) = {0.0}, selected = 0.00 ms
            Sensor List:
            0x0000000b) sc7a20 Accelerometer Non-wakeup | SLCompany       | ver: 2 | type: android.sensor.accelerometer(1) | perm: n/a | flags: 0x00000000
            	continuous | minRate=1.00Hz | maxRate=400.00Hz | FIFO (max,reserved) = (10000, 1000) events | non-wakeUp |
            0x000000bf) pedometer  Non-wakeup     | vivo            | ver: 1 | type: android.sensor.step_counter(19) | perm: android.permission.ACTIVITY_RECOGNITION | flags: 0x00000002
            	on-change | maxDelay=0us | minDelay=0us | FIFO (max,reserved) = (10000, 300) events | non-wakeUp |
            0x5f4c5053) Light Policy Sensor       | vivo            | ver: 1 | type:                     (66622) | perm: n/a | flags: 0x00000000
            	continuous | maxDelay=0us | maxRate=100000.00Hz | no batching | non-wakeUp |
            Recent Sensor events:
            sc7a20 Accelerometer Non-wakeup: last 2 events
            	 1 (ts=10.5, wall=09:05:06.164) 0.12, 0.05, 9.81, 0.00, 0.00, 0.00,
            pedometer  Non-wakeup: last 1 events
            	 [value masked]
            Active sensors:
            pedometer  Non-wakeup (handle=0x000000bf, connections=5)
            Sensor Privacy: disabled
            Connection Number: 0
            	Operating Mode: NORMAL
            	 com.vivo.common.StepListener | WakeLockRefCount 0 | uid 1000 | cache size 0 | max cache size 0 | has sensor access: true
            	 pedometer  Non-wakeup 0x000000bf | first flush pending: false | pending flush events 0
            Previous Registrations:
            08:58:15 + 0x0000000b pid= 2165 uid= 1000 samplingPeriod=   40000us batchingPeriod=       0us result=OK (sensor, package): (sc7a20 Accelerometer Non-wakeup, com.android.server.AnyMotionDetector)
            """;

        var report = SensorServiceParser.Parse(Meta(), raw);

        Assert.Equal(DriverFieldStatus.Available, report.Status);
        Assert.Equal(3, report.Sensors.Count);

        var acc = Assert.Single(report.Sensors, s => s.Handle == "0x0000000b");
        Assert.False(acc.IsActive);
        Assert.Contains("9.81", acc.LatestSampleSummary, StringComparison.Ordinal);

        var ped = Assert.Single(report.Sensors, s => s.Handle == "0x000000bf");
        Assert.True(ped.IsActive);
        Assert.Equal(5, ped.ActiveConnectionsCount);
        Assert.Equal("1.00 ms", ped.SelectedSamplingMs);
        Assert.Equal("[value masked]", ped.SampleStatus);

        var lps = Assert.Single(report.Sensors, s => s.Handle == "0x5f4c5053");
        Assert.Equal("vendor_type_66622", lps.StringType);

        Assert.Single(report.ActiveConnections);
        Assert.Single(report.Registrations);
        Assert.True(report.Registrations[0].IsRegister);
    }

    [Fact]
    public void Audio_RebuildsFromDevSndWhenProcAsoundDenied_DetectsBothSyntaxes_AndValidatesRouteSteps()
    {
        const string raw = """
            <<<TE:ASOUND_CARDS>>>
            cat: /proc/asound/cards: Permission denied
            <<<TE:ASOUND_PCM>>>
            cat: /proc/asound/pcm: Permission denied
            <<<TE:DEV_SND>>>
            crw-rw---- 1 system audio 116,  31 2026-11-24 23:10 controlC0
            crw-rw---- 1 system audio 116,   2 2026-11-24 23:10 pcmC0D0p
            crw-rw---- 1 system audio 116,  12 2026-11-24 23:10 pcmC0D10c
            <<<TE:TINYMIX_HELP>>>
            tinymix [options] [control name/#] [value to set]
                --device|-D <card#>
                --tabs-only|-t
            """;

        var snap = TinyAlsaParser.ParseAudioSnapshot(Meta(), raw, "/system/bin/tinymix");

        Assert.Equal(DriverFieldStatus.Available, snap.CardsStatus);
        Assert.Equal(TinyMixSyntax.LegacyPositional, snap.DetectedSyntax);
        Assert.Single(snap.Cards);
        Assert.Equal(2, snap.Endpoints.Count);
        Assert.True(snap.Endpoints.Single(e => e.DeviceId == 0).SupportsPlayback);
        Assert.True(snap.Endpoints.Single(e => e.DeviceId == 10).SupportsCapture);

        Assert.Equal(TinyMixSyntax.Subcommand,
            TinyAlsaParser.DetectSyntaxFromHelp("Usage: tinymix [-D card] {controls|contents|get|set}"));

        var (ok, _, steps) = TinyAlsaParser.ParseRouteSteps(0,
        [
            "# 打通扬声器",
            "tinymix -D 0 \"PRI_MI2S_RX Audio Mixer MultiMedia1\" 1",
            "15 \"Speaker Function\"",
        ]);
        Assert.True(ok);
        Assert.Equal(2, steps.Count);
        Assert.Equal("PRI_MI2S_RX Audio Mixer MultiMedia1", steps[0].TargetControl);
        Assert.Equal("Speaker Function", steps[1].TargetValue);

        var (bad, err, _) = TinyAlsaParser.ParseRouteSteps(0, ["tinymix 12 1; rm -rf /sdcard/x"]);
        Assert.False(bad);
        Assert.NotNull(err);
    }

    [Fact]
    public void Wav_RepairsZeroSizedTinycapHeaderWithJunkChunkAndTruncatedFrameInCopy_PreservingOriginal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "te-wav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. 生成标准测试音并验证其本身完好无需修复
            var tone = WavToneGenerator.GenerateSineWavePcm16(durationSeconds: 1, sampleRate: 16000, channels: 2);
            using (var ms = new MemoryStream(tone))
            {
                var okInfo = WavToneGenerator.InspectStream(ms);
                Assert.True(okInfo.IsValidRiffWave);
                Assert.False(okInfo.NeedsHeaderRepair);
                Assert.Equal(64000, okInfo.DeclaredDataBytes);
            }

            // 2. 构造含 JUNK 块 + data 长度=0 + 末尾多 1 字节半帧截断的模拟未收尾 tinycap 文件
            var rawPath = Path.Combine(dir, "cap.wav");
            using (var fs = File.Create(rawPath))
            {
                Span<byte> b4 = stackalloc byte[4];
                Span<byte> b2 = stackalloc byte[2];

                fs.Write("RIFF"u8);
                BinaryPrimitives.WriteUInt32LittleEndian(b4, 0); // 未回填 RIFF size
                fs.Write(b4);
                fs.Write("WAVE"u8);

                // JUNK chunk (4 bytes payload)
                fs.Write("JUNK"u8);
                BinaryPrimitives.WriteUInt32LittleEndian(b4, 4);
                fs.Write(b4);
                fs.Write([0, 0, 0, 0]);

                // fmt chunk (PCM, 2ch, 48000Hz, 16bit => blockAlign = 4)
                fs.Write("fmt "u8);
                BinaryPrimitives.WriteUInt32LittleEndian(b4, 16);
                fs.Write(b4);
                BinaryPrimitives.WriteUInt16LittleEndian(b2, 1); fs.Write(b2);
                BinaryPrimitives.WriteUInt16LittleEndian(b2, 2); fs.Write(b2);
                BinaryPrimitives.WriteUInt32LittleEndian(b4, 48000); fs.Write(b4);
                BinaryPrimitives.WriteUInt32LittleEndian(b4, 192000); fs.Write(b4);
                BinaryPrimitives.WriteUInt16LittleEndian(b2, 4); fs.Write(b2);
                BinaryPrimitives.WriteUInt16LittleEndian(b2, 16); fs.Write(b2);

                // data chunk (size = 0, followed by 400 bytes valid frames + 1 orphan byte)
                fs.Write("data"u8);
                BinaryPrimitives.WriteUInt32LittleEndian(b4, 0);
                fs.Write(b4);
                fs.Write(new byte[401]);
            }

            var originalBytes = File.ReadAllBytes(rawPath);
            var (inspection, repairedPath) = WavToneGenerator.InspectAndCreateRepairedCopyIfNeeded(rawPath);

            Assert.True(inspection.IsValidRiffWave);
            Assert.True(inspection.NeedsHeaderRepair);
            Assert.True(inspection.HasTruncatedFrame);
            Assert.True(inspection.CanDeterministicallyRepair);
            Assert.NotNull(repairedPath);
            Assert.True(File.Exists(repairedPath));

            // 原件一字未改
            Assert.Equal(originalBytes, File.ReadAllBytes(rawPath));

            // 副本已按完整帧边界 (400 bytes) 修复，再次检验应 100% 正常无需再修
            var verifyRepaired = WavToneGenerator.InspectFile(repairedPath!);
            Assert.True(verifyRepaired.IsValidRiffWave);
            Assert.False(verifyRepaired.NeedsHeaderRepair);
            Assert.False(verifyRepaired.HasTruncatedFrame);
            Assert.Equal(400, verifyRepaired.DeclaredDataBytes);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
