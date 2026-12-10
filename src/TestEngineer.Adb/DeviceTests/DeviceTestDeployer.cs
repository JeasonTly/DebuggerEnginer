using System.Security.Cryptography;
using TestEngineer.Adb.DeviceTests.Agent;
using TestEngineer.Adb.Parsing;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests;

public sealed class DeviceTestDeployer : IDeviceTestDeployer
{
    public const string ScreenTimeoutTarget = "2147483647";
    public static readonly TimeSpan SelfCheckTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan SelfCheckPoll = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan StopPoll = TimeSpan.FromSeconds(1);

    private readonly IAdbProcessRunner _runner;
    private readonly DeviceTestTiming _timing;
    private readonly Func<string?> _locateJar;
    private readonly Func<string?> _locateApk;

    public DeviceTestDeployer(
        IAdbProcessRunner runner,
        DeviceTestTiming? timing = null,
        Func<string?>? locateJar = null,
        Func<string?>? locateApk = null)
    {
        _runner = runner;
        _timing = timing ?? DeviceTestTiming.System;
        _locateJar = locateJar ?? (() => DeviceHelperLocator.FindJar());
        _locateApk = locateApk ?? (() => DeviceAgentClient.FindApk());
    }

    public async Task<DeviceTestDeployResult> DeployAsync(
        string serial,
        DeviceTestPlan plan,
        IProgress<RunningTaskState>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Type != DeviceTestType.SampleOnly)
        {
            return Fail(Loc.T("这一版只能跑仅采样。"));
        }

        if (plan.PhoneModules.Any(item => !AgentWorkload.IsKnown(item.Module)))
        {
            return Fail(Loc.T("未知的手机端模块。"));
        }

        if (plan.PhoneModules.Any(item => !item.NormalizedJson.StartsWith('{')))
        {
            return Fail(Loc.T("手机端模块参数不是 JSON 对象。"));
        }

        if (plan.PhoneModules.Count(item => AgentWorkload.NeedsScreen(item.Module, item.NormalizedJson)) > 1)
        {
            return Fail(Loc.T("需要界面的手机端模块一次只能选一个。"));
        }

        if (plan.DurationMs < DeviceTestPlan.MinDurationMs || plan.DurationMs > DeviceTestPlan.MaxDurationMs)
        {
            return Fail(Loc.T("时长要在 1 分钟到 72 小时之间。"));
        }

        string? stressJar = null;
        if (plan.StressesMemory || plan.StressesCpu)
        {
            stressJar = _locateJar();
            if (string.IsNullOrWhiteSpace(stressJar) || !File.Exists(stressJar))
            {
                return Fail(Loc.T("找不到加压程序。"));
            }
        }

        var interval = Math.Clamp(plan.IntervalSeconds, 1, 60);
        Report(progress, 0.1, Loc.T("准备手机目录"));
        var mkdir = await ShellAsync(serial, "# te-mkdir\nmkdir -p /data/local/tmp/te/lib /data/local/tmp/te/runs\n", TimeSpan.FromSeconds(20), cancellationToken)
            .ConfigureAwait(false);
        if (!mkdir.Succeeded)
        {
            return Fail(mkdir.FailureMessage);
        }

        Report(progress, 0.25, Loc.T("读取手机时间和原设置"));
        var probeResult = await ShellAsync(serial, ProbeScript(), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (!probeResult.Succeeded)
        {
            return Fail(probeResult.FailureMessage);
        }

        var probe = Parsing.DeviceTestTextParsers.ParseProbe(probeResult.StandardOutput);
        if (probe.GetValueOrDefault("active") == "ALIVE")
        {
            var existing = probe.GetValueOrDefault("activeId");
            return Fail(string.IsNullOrWhiteSpace(existing)
                ? Loc.T("这台手机已有正在进行的整机测试。")
                : Loc.F($"这台手机已有正在进行的整机测试（{existing}）。"));
        }

        var stamp = probe.GetValueOrDefault("stamp") ?? string.Empty;
        if (!System.Text.RegularExpressions.Regex.IsMatch(stamp, @"^\d{8}-\d{6}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
        {
            return Fail(Loc.T("读不到手机本地时间，没有启动测试。"));
        }

        string? agentWarning = null;
        if (plan.PhoneModules.Count > 0)
        {
            Report(progress, 0.35, Loc.T("检查手机端组件"));
            var agent = await EnsureAgentAsync(serial, cancellationToken).ConfigureAwait(false);
            if (agent.Error is not null)
            {
                return Fail(agent.Error);
            }

            agentWarning = agent.Warning;
        }

        Report(progress, 0.4, Loc.T("推送运行器"));
        var header = probe.GetValueOrDefault("runner") ?? string.Empty;
        if (!string.Equals(header, DeviceTestScripts.RunnerHeader, StringComparison.Ordinal))
        {
            var scriptError = await PushScriptsAsync(serial, cancellationToken).ConfigureAwait(false);
            if (scriptError is not null)
            {
                return Fail(scriptError);
            }
        }

        var runId = DeviceTestKinds.IsValidRunId(plan.RunId)
            ? plan.RunId
            : stamp + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
        var restore = new DeviceTestRestoreSettings(
            Clean(probe.GetValueOrDefault("timeout")),
            Clean(probe.GetValueOrDefault("mode")),
            Clean(probe.GetValueOrDefault("bright")),
            Clean(probe.GetValueOrDefault("stay")),
            Clean(probe.GetValueOrDefault("vol")),
            TouchVolume: false,
            WifiOn: plan.PhoneModules.Any(m => m.Module == "wifi") ? Clean(probe.GetValueOrDefault("wifi")) : null,
            BluetoothOn: plan.PhoneModules.Any(m => m.Module == "bt") ? Clean(probe.GetValueOrDefault("bt")) : null);
        var ready = plan with
        {
            RunId = runId,
            IntervalSeconds = interval,
            BootId = Clean(probe.GetValueOrDefault("boot")),
            StartedLocal = probe.GetValueOrDefault("local"),
            Device = new DeviceTestDeviceInfo(
                serial,
                Clean(probe.GetValueOrDefault("model")),
                Clean(probe.GetValueOrDefault("android")),
                Clean(probe.GetValueOrDefault("finger"))),
            Restore = restore,
        };
        var planEnv = DeviceTestScriptBuilder.BuildPlanEnv(ready);
        var planJson = DeviceTestScriptBuilder.BuildPlanJson(ready);
        var dir = DeviceTestPaths.Run(runId);
        var made = await ShellAsync(
            serial,
            "# te-mkdir-run\nmkdir -p " + ShellQuote.Quote(dir) + "\n",
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);
        if (!made.Succeeded)
        {
            return Fail(made.FailureMessage);
        }

        Report(progress, 0.6, Loc.T("写入测试参数"));
        var envError = await DeviceTestTransfer.PushTextAsync(_runner, serial, dir + "/plan.env", planEnv, cancellationToken).ConfigureAwait(false);
        if (envError is not null)
        {
            return Fail(envError);
        }

        var jsonError = await DeviceTestTransfer.PushTextAsync(_runner, serial, dir + "/plan.json", planJson, cancellationToken).ConfigureAwait(false);
        if (jsonError is not null)
        {
            return Fail(jsonError);
        }

        if (stressJar is not null)
        {
            Report(progress, 0.7, Loc.T("推送加压程序"));
            var pushed = await _runner.RunAsync(
                ["push", stressJar, DeviceTestPaths.RemoteHelperJar],
                serial,
                TimeSpan.FromMinutes(2),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!pushed.Succeeded)
            {
                return Fail(string.IsNullOrWhiteSpace(pushed.FailureMessage) ? Loc.T("加压程序没有推上去。") : pushed.FailureMessage);
            }
        }

        Report(progress, 0.8, Loc.T("启动运行器"));
        var quotedDir = ShellQuote.Quote(dir);
        var start = await ShellAsync(
            serial,
            "# te-start\nsetsid sh " + ShellQuote.Quote(DeviceTestPaths.Runner) + " " + quotedDir
                + " </dev/null >/dev/null 2>" + quotedDir + "/runner.err &\necho STARTED\n",
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);
        if (!start.Succeeded || !start.StandardOutput.Contains("STARTED", StringComparison.Ordinal))
        {
            return Fail(string.IsNullOrWhiteSpace(start.FailureMessage) ? Loc.T("运行器没有启动。") : start.FailureMessage);
        }

        var state = await WaitForRunningAsync(serial, quotedDir, cancellationToken).ConfigureAwait(false);
        if (state?.Status != DeviceTestStatus.Running)
        {
            var err = await ShellAsync(serial, "# te-err\ncat " + quotedDir + "/runner.err\n", TimeSpan.FromSeconds(15), cancellationToken)
                .ConfigureAwait(false);
            var detail = string.IsNullOrWhiteSpace(err.StandardOutput) ? Loc.T("3 秒内状态没有变成运行中。") : err.StandardOutput.Trim();
            return Fail(detail);
        }

        var timeout = await ShellAsync(
            serial,
            "# te-timeout\nsettings get system screen_off_timeout\n",
            TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        var applied = string.Equals(timeout.StandardOutput.Trim(), ScreenTimeoutTarget, StringComparison.Ordinal);
        var warning = JoinWarning(applied ? null : Loc.T("屏幕超时没有改掉，拔线后可能按原来的超时灭屏。"), agentWarning);
        Report(progress, 1, applied ? Loc.T("已在手机上独立运行") : Loc.T("已启动，屏幕超时未改掉"));
        return new DeviceTestDeployResult(true, null, ready, planJson, planEnv, state, warning, applied);
    }

    private async Task<(string? Error, string? Warning)> EnsureAgentAsync(string serial, CancellationToken cancellationToken)
    {
        var dump = await ShellAsync(
            serial,
            "# te-agent-pkg\ndumpsys package " + DeviceTestPaths.AgentPackage + "\n",
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        if (!dump.Succeeded)
        {
            return (string.IsNullOrWhiteSpace(dump.FailureMessage) ? Loc.T("读不到手机端组件版本。") : dump.FailureMessage, null);
        }

        var detail = PackageDumpParser.Parse(DeviceTestPaths.AgentPackage, dump.StandardOutput);
        string? warning = null;
        if (detail.VersionCode is null || detail.VersionCode < AgentWorkload.ExpectedVersionCode)
        {
            var apk = _locateApk();
            if (string.IsNullOrWhiteSpace(apk) || !File.Exists(apk))
            {
                return (Loc.T("找不到手机端安装包。"), null);
            }

            var installed = await _runner.RunAsync(
                ["install", "-r", "-g", apk],
                serial,
                TimeSpan.FromMinutes(3),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var combined = installed.StandardOutput + "\n" + installed.StandardError;
            if (combined.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.Ordinal))
            {
                warning = Loc.T("手机上的测试组件比安装包新，没有覆盖。");
            }
            else
            {
                var explain = DeviceAgentClient.ExplainInstall(combined);
                if (!installed.Succeeded || explain is not null)
                {
                    return (explain ?? installed.FailureMessage, null);
                }
            }
        }
        else if (detail.VersionCode > AgentWorkload.ExpectedVersionCode)
        {
            warning = Loc.T("手机端组件版本比电脑预期的新，继续使用手机上的版本。");
        }

        var grant = await ShellAsync(serial, GrantScript(), TimeSpan.FromSeconds(40), cancellationToken).ConfigureAwait(false);
        var confirm = DescribePermissionConfirm(grant.StandardOutput);
        if (confirm is not null)
        {
            warning = JoinWarning(warning, confirm);
        }

        return (null, warning);
    }

    private static string? DescribePermissionConfirm(string? output)
    {
        var line = (output ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(item => item.StartsWith("confirm=", StringComparison.Ordinal));
        if (line is null)
        {
            return null;
        }

        var names = line["confirm=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(code => code switch
            {
                "overlay" => Loc.T("悬浮窗"),
                "notification" => Loc.T("通知"),
                "storage" => Loc.T("存储"),
                _ => code,
            })
            .ToList();
        return names.Count == 0
            ? null
            : Loc.F($"这些权限没法用命令授予，请在刚打开的系统页面里允许：{string.Join("、", names)}");
    }

    private static string GrantScript() => """
        # te-agent-grant
        pkg=com.testengineer.agent
        sdk=$(getprop ro.build.version.sdk 2>/dev/null | tr -d '\r')
        grant() { pm grant "$pkg" "$1" >/dev/null 2>&1 || true; }
        grant android.permission.POST_NOTIFICATIONS
        grant android.permission.CAMERA
        grant android.permission.RECORD_AUDIO
        grant android.permission.ACCESS_FINE_LOCATION
        grant android.permission.ACCESS_COARSE_LOCATION
        grant android.permission.ACCESS_BACKGROUND_LOCATION
        grant android.permission.BLUETOOTH_SCAN
        grant android.permission.BLUETOOTH_CONNECT
        grant android.permission.NEARBY_WIFI_DEVICES
        grant android.permission.READ_MEDIA_VIDEO
        grant android.permission.READ_MEDIA_AUDIO
        grant android.permission.READ_MEDIA_IMAGES
        grant android.permission.READ_EXTERNAL_STORAGE
        grant android.permission.WRITE_EXTERNAL_STORAGE
        op() {
          cmd appops set "$pkg" "$1" allow >/dev/null 2>&1 || appops set "$pkg" "$1" allow >/dev/null 2>&1 || true
        }
        op SYSTEM_ALERT_WINDOW
        op POST_NOTIFICATION
        op READ_EXTERNAL_STORAGE
        op WRITE_EXTERNAL_STORAGE
        op MANAGE_EXTERNAL_STORAGE
        op RUN_ANY_IN_BACKGROUND
        op RUN_IN_BACKGROUND
        dumpsys deviceidle whitelist +$pkg >/dev/null 2>&1 || true
        need=
        add() { if [ -z "$need" ]; then need=$1; else need=$need,$1; fi; }
        ov=$(cmd appops get "$pkg" SYSTEM_ALERT_WINDOW 2>/dev/null | tr -d '\r')
        case $ov in *allow*) ;; *) add overlay ;; esac
        if [ -n "$sdk" ] && [ "$sdk" -ge 33 ]; then
          nt=$(dumpsys package "$pkg" 2>/dev/null | tr -d '\r' | grep -F 'android.permission.POST_NOTIFICATIONS: granted=true' || true)
          if [ -z "$nt" ]; then add notification; fi
        fi
        st=$(dumpsys package "$pkg" 2>/dev/null | tr -d '\r' | grep -E 'android.permission.(READ_MEDIA_VIDEO|READ_MEDIA_AUDIO|READ_MEDIA_IMAGES|READ_EXTERNAL_STORAGE): granted=true' || true)
        if [ -z "$st" ]; then add storage; fi
        if [ -n "$need" ]; then
          echo confirm=$need
          case $need in
            overlay)
              am start -a android.settings.action.MANAGE_OVERLAY_PERMISSION -d package:$pkg >/dev/null 2>&1 || true
              ;;
            notification)
              am start -a android.settings.APP_NOTIFICATION_SETTINGS --es android.provider.extra.APP_PACKAGE "$pkg" >/dev/null 2>&1 || true
              ;;
            storage)
              am start -a android.settings.MANAGE_APP_ALL_FILES_ACCESS_PERMISSION -d package:$pkg >/dev/null 2>&1 || am start -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:$pkg >/dev/null 2>&1 || true
              ;;
            *)
              am start -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:$pkg >/dev/null 2>&1 || true
              ;;
          esac
        fi
        """;

    private static string? JoinWarning(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
        {
            return string.IsNullOrWhiteSpace(second) ? null : second;
        }

        return string.IsNullOrWhiteSpace(second) ? first : first + " " + second;
    }

    public async Task<DeviceTestStopResult> StopAsync(
        string serial,
        string runId,
        DeviceTestRestoreSettings? restore,
        bool restoreBrightness = false,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceTestKinds.IsValidRunId(runId))
        {
            return new DeviceTestStopResult(false, false, Loc.T("测试编号无效。"));
        }

        var quotedDir = ShellQuote.Quote(DeviceTestPaths.Run(runId));
        var stop = await ShellAsync(
            serial,
            "# te-stop\nprintf '1\\n' > " + quotedDir + "/stop\n",
            TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            return new DeviceTestStopResult(false, false, stop.FailureMessage);
        }

        var deadline = _timing.UtcNow + StopTimeout;
        while (true)
        {
            var state = await ReadStateAsync(serial, quotedDir, cancellationToken).ConfigureAwait(false);
            if (state is not null && DeviceTestKinds.IsTerminal(state.Status))
            {
                return new DeviceTestStopResult(true, false, null);
            }

            if (_timing.UtcNow >= deadline)
            {
                break;
            }

            await _timing.DelayAsync(StopPoll, cancellationToken).ConfigureAwait(false);
        }

        var killed = await ShellAsync(serial, KillScript(quotedDir), TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        if (!killed.Succeeded)
        {
            return new DeviceTestStopResult(false, true, killed.FailureMessage);
        }

        await ShellAsync(serial, "# te-unlock\nrm -f " + ShellQuote.Quote(DeviceTestPaths.ActiveLock) + "\n", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
        string? warning = null;
        if (restore is not null)
        {
            warning = await RestoreAsync(serial, restore, restoreBrightness, cancellationToken).ConfigureAwait(false);
        }

        return new DeviceTestStopResult(true, true, null, warning);
    }

    public async Task<string?> RestoreAsync(
        string serial,
        DeviceTestRestoreSettings restore,
        bool restoreBrightness = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(restore);
        var script = DeviceTestScriptBuilder.BuildRestoreShell(restore, restoreBrightness);
        var result = await ShellAsync(serial, script, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return string.IsNullOrWhiteSpace(result.FailureMessage)
                ? Loc.T("设置恢复命令没有执行成功。")
                : result.FailureMessage;
        }

        return DeviceTestScriptBuilder.DescribeRestoreMismatch(restore, restoreBrightness, result.StandardOutput);
    }

    private static DeviceTestDeployResult Fail(string? error) =>
        new(false, string.IsNullOrWhiteSpace(error) ? Loc.T("部署失败。") : error, null, null, null, null);

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) || value == "null" ? null : value.Trim();

    private static void Report(IProgress<RunningTaskState>? progress, double value, string message) =>
        progress?.Report(new RunningTaskState("device-test", Loc.T("部署整机测试"), RunningTaskStatus.Running, value, message, DateTimeOffset.Now));

    private Task<AdbCommandResult> ShellAsync(string serial, string command, TimeSpan timeout, CancellationToken cancellationToken) =>
        _runner.ShellAsync(serial, command, timeout, cancellationToken);

    private static string ProbeScript() => """
        # te-probe
        echo timeout=$(settings get system screen_off_timeout 2>/dev/null | tr -d '\r')
        echo mode=$(settings get system screen_brightness_mode 2>/dev/null | tr -d '\r')
        echo bright=$(settings get system screen_brightness 2>/dev/null | tr -d '\r')
        echo stay=$(settings get global stay_on_while_plugged_in 2>/dev/null | tr -d '\r')
        vol=$(cmd media_session volume --stream 3 --get 2>/dev/null | awk '{ for (i = 1; i <= NF; i++) if ($i ~ /^[0-9]+$/ && v == "") v = $i } END { print v }')
        echo vol=$vol
        echo wifi=$(settings get global wifi_on 2>/dev/null | tr -d '\r')
        echo bt=$(settings get global bluetooth_on 2>/dev/null | tr -d '\r')
        echo boot=$(cat /proc/sys/kernel/random/boot_id 2>/dev/null | tr -d '\r')
        echo stamp=$(date '+%Y%m%d-%H%M%S')
        echo local=$(date '+%Y-%m-%d %H:%M:%S')
        echo model=$(getprop ro.product.model 2>/dev/null | tr -d '\r')
        echo android=$(getprop ro.build.version.release 2>/dev/null | tr -d '\r')
        echo finger=$(getprop ro.build.fingerprint 2>/dev/null | tr -d '\r')
        lock=/data/local/tmp/te/runs/active
        if [ -f "$lock" ]; then
          id=$(awk 'NR==1 { print $1 }' "$lock")
          pid=$(awk 'NR==1 { print $2 }' "$lock")
          start=$(awk 'NR==1 { print $3 }' "$lock")
          alive=0
          if [ -n "$pid" ] && [ -d "/proc/$pid" ]; then
            now=$(sed -n 's/.*) //p' "/proc/$pid/stat" 2>/dev/null | awk 'NR==1 { print $20 }')
            if [ "$now" = "$start" ]; then alive=1; fi
          fi
          if [ "$alive" = 1 ]; then echo active=ALIVE; echo activeId=$id; else echo active=STALE; fi
        else
          echo active=FREE
        fi
        echo runner=$(sed -n '2p' /data/local/tmp/te/runner.sh 2>/dev/null | tr -d '\r')
        """;

    private async Task<DeviceTestState?> WaitForRunningAsync(string serial, string quotedDir, CancellationToken cancellationToken)
    {
        var deadline = _timing.UtcNow + SelfCheckTimeout;
        DeviceTestState? state = null;
        while (true)
        {
            state = await ReadStateAsync(serial, quotedDir, cancellationToken).ConfigureAwait(false);
            if (state?.Status == DeviceTestStatus.Running || _timing.UtcNow >= deadline)
            {
                return state;
            }

            await _timing.DelayAsync(SelfCheckPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<DeviceTestState?> ReadStateAsync(string serial, string quotedDir, CancellationToken cancellationToken)
    {
        var result = await ShellAsync(serial, "# te-state\ncat " + quotedDir + "/state.json\n", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
        return result.Succeeded ? Parsing.DeviceTestTextParsers.ParseState(result.StandardOutput) : null;
    }

    private static string KillScript(string quotedDir) =>
        "# te-kill\n" +
        "kill_checked() {\n" +
        "  file=$1\n" +
        "  if [ ! -f \"$file\" ]; then echo \"$file NO_PID\"; return; fi\n" +
        "  pid=$(awk 'NR==1 { print $1 }' \"$file\")\n" +
        "  start=$(awk 'NR==1 { print $2 }' \"$file\")\n" +
        "  if [ ! -d \"/proc/$pid\" ]; then echo \"$file DEAD\"; return; fi\n" +
        "  now=$(sed -n 's/.*) //p' \"/proc/$pid/stat\" | awk 'NR==1 { print $20 }')\n" +
        "  if [ \"$now\" != \"$start\" ]; then echo \"$file REUSED\"; return; fi\n" +
        "  kill -9 \"$pid\" 2>/dev/null || true\n" +
        "  echo \"$file KILLED\"\n" +
        "}\n" +
        "kill_checked " + quotedDir + "/runner.pid\n" +
        "kill_checked " + quotedDir + "/load.pid\n" +
        "kill_checked " + quotedDir + "/cpu.pid\n" +
        "kill_checked " + quotedDir + "/watchdog.pid\n";

    private async Task<string?> PushScriptsAsync(string serial, CancellationToken cancellationToken)
    {
        var runnerError = await DeviceTestTransfer.PushTextAsync(_runner, serial, DeviceTestPaths.Runner, DeviceTestScripts.Runner(), cancellationToken).ConfigureAwait(false);
        if (runnerError is not null)
        {
            return runnerError;
        }

        var watchError = await DeviceTestTransfer.PushTextAsync(_runner, serial, DeviceTestPaths.Watchdog, DeviceTestScripts.Watchdog(), cancellationToken).ConfigureAwait(false);
        if (watchError is not null)
        {
            return watchError;
        }

        var commonError = await DeviceTestTransfer.PushTextAsync(_runner, serial, DeviceTestPaths.Common, DeviceTestScripts.Common(), cancellationToken).ConfigureAwait(false);
        if (commonError is not null)
        {
            return commonError;
        }

        var memError = await DeviceTestTransfer.PushTextAsync(_runner, serial, DeviceTestPaths.Mem, DeviceTestScripts.Mem(), cancellationToken).ConfigureAwait(false);
        if (memError is not null)
        {
            return memError;
        }

        var cpuError = await DeviceTestTransfer.PushTextAsync(_runner, serial, DeviceTestPaths.Cpu, DeviceTestScripts.Cpu(), cancellationToken).ConfigureAwait(false);
        if (cpuError is not null)
        {
            return cpuError;
        }

        return await DeviceTestTransfer.PushTextAsync(_runner, serial, DeviceTestPaths.Agent, DeviceTestScripts.Agent(), cancellationToken).ConfigureAwait(false);
    }
}
