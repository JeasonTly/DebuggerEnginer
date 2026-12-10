using TestEngineer.Adb.DeviceTests;
using TestEngineer.Adb.DeviceTests.Agent;
using TestEngineer.Core.Localization;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Tests.DeviceTests;

public sealed class AgentSignalReportTests
{
    [Fact]
    public void SignalModulesKeepPreciseNumbersAndRows()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Initialize("zh-CN");
            var sections = AgentSignalReport.Build(ResultJson, Files);
            var wifi = Assert.Single(sections, section => section.Title == "Wi-Fi");
            Assert.Contains(wifi.Metrics, metric => metric.Label == "信号平均" && metric.Value == "-48.5 dBm");
            Assert.Contains(wifi.Metrics, metric => metric.Label == "信号最弱" && metric.Value == "-62 dBm");
            Assert.Contains(wifi.Metrics, metric => metric.Label == "延迟中位数" && metric.Value == "18.5 ms");
            Assert.Contains(wifi.Metrics, metric => metric.Label == "热点数中位数" && metric.Value == "36");
            Assert.Contains(wifi.Metrics, metric => metric.Label == "2.4 GHz 中位数" && metric.Value == "24");
            Assert.Contains(wifi.Metrics, metric => metric.Label == "5 GHz 中位数" && metric.Value == "12");
            Assert.DoesNotContain(wifi.Metrics, metric => metric.Label == "恢复耗时");
            var scan = Assert.Single(wifi.Tables, table => table.Title == "扫描记录");
            Assert.Equal("经过毫秒", scan.Columns[0]);
            Assert.Equal("36", scan.Rows[0][2]);

            var gnss = Assert.Single(sections, section => section.Title == "定位");
            Assert.Contains(gnss.Metrics, metric => metric.Label == "定位率" && metric.Value == "0 (0.0%)");
            Assert.Contains(gnss.Metrics, metric => metric.Label == "采样秒数" && metric.Value == "17 s");
            Assert.Contains(gnss.Metrics, metric => metric.Label == "原始测量" && metric.Value == "支持");
            Assert.Contains(gnss.Metrics, metric => metric.Label == "最后定位纬度" && metric.Value == "31.230416");
            Assert.Contains(gnss.Metrics, metric => metric.Label == "最后定位经度" && metric.Value == "121.473701");
            Assert.Contains(gnss.Metrics, metric => metric.Label == "最后定位精度" && metric.Value == "4.2 m");
            Assert.Contains(gnss.Metrics, metric => metric.Label == "北斗使用次数" && metric.Value == "1");
            Assert.Contains(gnss.Tables, table => table.Title == "定位状态");

            var bt = Assert.Single(sections, section => section.Title == "蓝牙");
            Assert.Contains(bt.Metrics, metric => metric.Label == "设备数中位数" && metric.Value == "13.5");
            Assert.Contains(bt.Metrics, metric => metric.Label == "目标信号最弱" && metric.Value == "-70 dBm");
            Assert.Contains(bt.Tables, table => table.Title == "蓝牙扫描记录" && table.Rows.Count == 1);

            var html = HtmlReportWriter.Write(new DeviceTestReport(
                "KKSTBF016882",
                DeviceTestType.SampleOnly,
                "V3",
                "13",
                null,
                null,
                null,
                TimeSpan.FromSeconds(303),
                TimeSpan.FromMinutes(5),
                5,
                "USB",
                [],
                [],
                [],
                null,
                null,
                "note",
                null,
                sections));
            Assert.Contains("手机端结果", html, StringComparison.Ordinal);
            Assert.Contains("31.230416", html, StringComparison.Ordinal);
            Assert.Contains("121.473701", html, StringComparison.Ordinal);
            Assert.Contains("-48.5 dBm", html, StringComparison.Ordinal);
            Assert.Contains("13.5", html, StringComparison.Ordinal);
        }
        finally
        {
            Loc.Initialize(previous);
        }
    }

    [Fact]
    public void RunnerCopiesSignalFiles()
    {
        var script = DeviceTestScripts.Agent();
        Assert.Contains("wifi-scan.csv", script, StringComparison.Ordinal);
        Assert.Contains("wifi-latency.csv", script, StringComparison.Ordinal);
        Assert.Contains("gnss-status.csv", script, StringComparison.Ordinal);
        Assert.Contains("gnss-ttff.csv", script, StringComparison.Ordinal);
        Assert.Contains("bt-scan.csv", script, StringComparison.Ordinal);
        Assert.Contains("camera-stress.csv", script, StringComparison.Ordinal);
        Assert.Contains("camcorder-segments.csv", script, StringComparison.Ordinal);
    }

    [Fact]
    public void CameraAndCamcorderUseClockTime()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Initialize("zh-CN");
            var clock = ReportTime.TryCreate(
                new DeviceTestState("20261209-160000-ab12", "sample", "8", DeviceTestStatus.Completed, 1_700_000_000_000, 60_000, 60_000, null, 1_700_000_000_000, 0, 0, 0, 0, null, null, null),
                new DeviceTestResult("20261209-160000-ab12", DeviceTestStatus.Completed, null, null, "2026-12-09 16:00:00", "2026-12-09 16:01:00", 60_000, null));
            Assert.NotNull(clock);
            var files = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["agent-events.log"] = "1700000000000\tsegment_start\t1 video-00001.mp4\n",
                ["camcorder-segments.csv"] = "index,file,ok,duration_ms,frames,fps,bitrate_kbps,size_bytes,camera_frames,camera_dropped,error\n1,video-00001.mp4,1,60000,1800,30,4000,30000000,1800,0,\n",
                ["camera-stress.csv"] = "elapsed_ms,camera,open_ms,latency_ms,ok,error,kept\n1700000005125,0,268,1355,1,,0\n",
            };
            var sections = AgentSignalReport.Build(null, files, clock);
            var video = Assert.Single(sections, section => section.Title == "手机端 · 录像");
            var segment = Assert.Single(video.Tables, table => table.Title == "录像片段");
            Assert.Equal("时间点", segment.Columns[0]);
            Assert.Equal("2026-12-09 16:00:00.000", segment.Rows[0][0]);
            Assert.DoesNotContain(segment.Columns, column => column.Contains("毫秒", StringComparison.Ordinal));
            Assert.Contains(video.Metrics, metric => metric.Label == "最早一段" && metric.Value == "2026-12-09 16:00:00.000");

            var photo = Assert.Single(sections, section => section.Title == "手机端 · 拍照");
            var shots = Assert.Single(photo.Tables, table => table.Title == "拍照记录");
            Assert.Equal("时间点", shots.Columns[0]);
            Assert.Equal("2026-12-09 16:00:05.125", shots.Rows[0][0]);
            Assert.Equal("268 ms", shots.Rows[0][2]);
            Assert.DoesNotContain(shots.Columns, column => column.Contains("毫秒", StringComparison.Ordinal));
            Assert.Contains(photo.Metrics, metric => metric.Label == "最早一张" && metric.Value == "2026-12-09 16:00:05.125");
        }
        finally
        {
            Loc.Initialize(previous);
        }
    }

    [Fact]
    public void AgentClockConvertsAllTimeColumnsAndListsScannedDevices()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Initialize("zh-CN");
            var epoch = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var events = "1000\tagent_start\tmodule=wifi\n1000\tclock\telapsed=1000 uptime=-1 epoch_ms=" + epoch + "\n";
            var clock = ReportTime.FromAgentEvents(events);
            Assert.NotNull(clock);
            var expected = DateTimeOffset.FromUnixTimeMilliseconds(epoch + 4_000).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(expected, clock!.Format(5_000));

            var files = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["agent-events.log"] = events,
                ["wifi-scan.csv"] = "elapsed_ms,updated,aps,aps_24g,aps_5g,aps_6g,target_rssi_dbm\n5000,1,2,1,1,0,-40\n",
                ["wifi-aps.csv"] = "elapsed_ms,ssid,bssid,rssi_dbm,freq_mhz,channel,security,connected\n"
                    + "5000,Office,aa:bb:cc:00:00:01,-40,5180,36,WPA2,1\n"
                    + "5000,,aa:bb:cc:00:00:02,-80,2412,1,open,0\n"
                    + "35000,Office,aa:bb:cc:00:00:01,-50,5180,36,WPA2,1\n",
                ["bt-devices.csv"] = "elapsed_ms,address,name,rssi_dbm,bonded,connectable,hits\n"
                    + "5000,11:22:33:44:55:66,Buds,-60,1,1,4\n35000,11:22:33:44:55:66,,-70,1,1,2\n",
            };
            var sections = AgentSignalReport.Build(null, files, clock, "/sdcard/Android/media/com.testengineer.agent/runs/r1");

            var wifi = Assert.Single(sections, section => section.Title == "Wi-Fi");
            var scan = Assert.Single(wifi.Tables, table => table.Title == "扫描记录");
            Assert.Equal("时间", scan.Columns[0]);
            Assert.Equal(expected, scan.Rows[0][0]);
            var aps = Assert.Single(wifi.Tables, table => table.Title == "扫到的热点");
            Assert.Equal(2, aps.Rows.Count);
            Assert.Equal("Office", aps.Rows[0][0]);
            Assert.Equal("aa:bb:cc:00:00:01", aps.Rows[0][1]);
            Assert.Equal("5 GHz", aps.Rows[0][3]);
            Assert.Equal("-50 dBm", aps.Rows[0][6]);
            Assert.Equal("-40 dBm", aps.Rows[0][7]);
            Assert.Equal("2", aps.Rows[0][10]);
            Assert.Equal("（隐藏）", aps.Rows[1][0]);

            var bt = Assert.Single(sections, section => section.Title == "蓝牙");
            var devices = Assert.Single(bt.Tables, table => table.Title == "扫到的蓝牙设备（BLE）");
            var buds = Assert.Single(devices.Rows);
            Assert.Equal("Buds", buds[0]);
            Assert.Equal("11:22:33:44:55:66", buds[1]);
            Assert.Equal("-60 dBm", buds[3]);
        }
        finally
        {
            Loc.Initialize(previous);
        }
    }

    [Fact]
    public void CameraAndAudioModulesShareOneCameraAndOneMicrophone()
    {
        var camera = new AgentWorkload("camera", """{"phases":["stress"],"stress_interval_s":15}""");
        var camcorder = new AgentWorkload("camcorder", """{"segment_s":60,"audio":true}""");
        var record = new AgentWorkload("record", """{"mode":"long","rate":44100}""");

        var merged = AgentWorkload.ResolveConflicts([camcorder, camera, record], out var error, out var notes);
        Assert.Null(error);
        Assert.Equal(2, notes.Count);
        Assert.NotNull(merged);
        Assert.DoesNotContain(merged!, agent => agent.Module == "camera");
        var video = Assert.Single(merged, agent => agent.Module == "camcorder");
        Assert.Contains("\"snapshot_interval_s\":15", video.PlanJson, StringComparison.Ordinal);
        Assert.Contains("\"audio_shared\":true", video.PlanJson, StringComparison.Ordinal);
        Assert.Contains("\"audio_rate\":44100", video.PlanJson, StringComparison.Ordinal);
        var audio = Assert.Single(merged, agent => agent.Module == "record");
        Assert.Contains("\"shared\":true", audio.PlanJson, StringComparison.Ordinal);
        Assert.Contains("\"rate\":44100", audio.PlanJson, StringComparison.Ordinal);

        var guided = new AgentWorkload("camera", """{"phases":["place","burst"]}""");
        Assert.Null(AgentWorkload.ResolveConflicts([guided, camcorder], out error, out _));
        Assert.NotNull(error);

        var photoAndAudio = AgentWorkload.ResolveConflicts([camera, record], out error, out notes);
        Assert.Null(error);
        Assert.Empty(notes);
        Assert.Equal(2, photoAndAudio!.Count);
    }

    [Fact]
    public void CameraAndCamcorderShowPhoneFilePaths()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Initialize("zh-CN");
            const string Dir = "/sdcard/Android/media/com.testengineer.agent/runs/r1";
            var files = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["camera-stress.csv"] = "elapsed_ms,camera,open_ms,latency_ms,ok,error,kept,file\n1000,0,268,1355,1,,1,photos/stress-00001.jpg\n2000,0,,,0,open_failed_disconnected,0,\n",
                ["camcorder-segments.csv"] = "index,file,ok,duration_ms,frames,fps,bitrate_kbps,size_bytes,camera_frames,camera_dropped,error\n1,video-00001.mp4,1,60000,1800,30,4000,30000000,1800,0,\n",
            };
            var sections = AgentSignalReport.Build(null, files, null, Dir);
            var photo = Assert.Single(sections, section => section.Title == "手机端 · 拍照");
            Assert.Contains(photo.Metrics, metric => metric.Label == "照片目录（手机）" && metric.Value == Dir + "/photos");
            var shots = Assert.Single(photo.Tables, table => table.Title == "拍照记录");
            Assert.Equal(Dir + "/photos/stress-00001.jpg", shots.Rows[0][7]);
            Assert.Equal(string.Empty, shots.Rows[1][7]);

            var video = Assert.Single(sections, section => section.Title == "手机端 · 录像");
            Assert.Contains(video.Metrics, metric => metric.Label == "录像文件目录（手机）" && metric.Value == Dir + "/rec");
            var segment = Assert.Single(video.Tables, table => table.Title == "录像片段");
            Assert.Equal(Dir + "/rec/video-00001.mp4", segment.Rows[0][1]);
        }
        finally
        {
            Loc.Initialize(previous);
        }
    }

    private static readonly Dictionary<string, string?> Files = new(StringComparer.Ordinal)
    {
        ["wifi-scan.csv"] = "elapsed_ms,updated,aps,aps_24g,aps_5g,aps_6g,target_rssi_dbm\n1000,1,36,24,12,0,\n",
        ["gnss-status.csv"] = "elapsed_ms,phase,has_fix,lat,lon,alt_m,acc_m,speed_mps,sats_visible,sats_used,used_gps,used_glonass,used_beidou,used_galileo,used_qzss,used_other,top4_cn0,max_cn0,dual_freq\n1000,static,1,31.230416,121.473701,12.5,4.2,0,18,12,8,2,2,0,0,0,35.5,42,1\n",
        ["bt-scan.csv"] = "elapsed_ms,duration_ms,devices,target_rssi_dbm\n1000,8000,14,-70\n",
    };

    private const string ResultJson = """
        {
          "module": "wifi,gnss,bt",
          "status": "completed",
          "reason": "deadline",
          "durationMs": 303350,
          "lastError": null,
          "modules": [
            {"module":"wifi","summary":{"disconnects":0,"recoveriesMs":[],"rssiMean":-48.5,"rssiMin":-62,"latencyCount":4,"latencyFails":1,"latencyP50Ms":18.5,"latencyP95Ms":40,"scans":3,"scanFails":0,"throughputUpMbpsMedian":null,"throughputDownMbpsMedian":null}},
            {"module":"gnss","summary":{"phases":["static"],"ttffRounds":[],"static":{"seconds":17,"fixSeconds":0,"fixRate":0,"fixLosses":0,"lossDurationsMs":[],"cep50M":null,"cep95M":null,"top4Cn0Mean":null},"rawMeasurementsSupported":true,"rawMeasurementEvents":0}},
            {"module":"bt","summary":{"mode":"scan","target":"","scans":3,"scanFails":0,"devicesMedian":13.5,"disconnects":0,"recoveriesMs":[],"underruns":null}}
          ]
        }
        """;
}
