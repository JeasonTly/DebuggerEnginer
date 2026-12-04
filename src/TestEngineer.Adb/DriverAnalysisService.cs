using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Drivers;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb;

/// <summary>
/// 驱动分析服务实现：
/// 1. 只读优先（绝不读取破坏性单读者接口 /proc/kmsg，绝不主动写 /sys/class/gpio/export，绝不盲发 I2C/SPI 总线探测事务）；
/// 2. 兼容 Linux 4.4–6.x 与多 SoC debugfs/pinctrl/sysfs 格式；
/// 3. TinyALSA 播放/录音严格按会话级临时目录 + PID + /proc/&lt;pid&gt;/stat starttime 隔离，禁止按进程名群杀。
/// </summary>
public sealed class DriverAnalysisService : IDriverAnalysisService
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] ToolProbeNames =
    [
        "dmesg", "getevent", "sendevent", "dumpsys",
        "gpioinfo", "gpiodetect", "gpioget",
        "i2cdetect", "i2cdump", "i2cget", "i2cset",
        "tinymix", "tinyplay", "tinycap", "tinypcminfo",
    ];

    private readonly IAdbProcessRunner _runner;

    public DriverAnalysisService(IAdbProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    public async Task<DriverEnvironmentInfo> ProbeEnvironmentAsync(string serial, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var toolList = string.Join(' ', ToolProbeNames);
        var script = $$"""
            echo "UNAME=$(uname -r 2>/dev/null)"
            echo "SDK=$(getprop ro.build.version.sdk 2>/dev/null)"
            echo "FINGERPRINT=$(getprop ro.build.fingerprint 2>/dev/null)"
            echo "TYPE=$(getprop ro.build.type 2>/dev/null)"
            echo "DBG=$(getprop ro.debuggable 2>/dev/null)"
            echo "HW=$(getprop ro.hardware 2>/dev/null)"
            echo "PLAT=$(getprop ro.board.platform 2>/dev/null)"
            echo "SOC=$(getprop ro.soc.manufacturer 2>/dev/null)/$(getprop ro.soc.model 2>/dev/null)"
            echo "UID=$(id -u 2>/dev/null)"
            echo "SELINUX=$(getenforce 2>/dev/null)"
            echo "BOOTID=$(cat /proc/sys/kernel/random/boot_id 2>/dev/null)"
            DBG_ROOT=""
            if [ -r /proc/mounts ]; then
              DBG_ROOT=$(awk '$3=="debugfs"{print $2; exit}' /proc/mounts 2>/dev/null)
            fi
            # 重启后 debugfs 常未挂载：目录在也不含 gpio；只读诊断允许 best-effort mount。
            if [ -z "$DBG_ROOT" ]; then
              for cand in /sys/kernel/debug /d; do
                mkdir -p "$cand" 2>/dev/null
                if mount -t debugfs none "$cand" >/dev/null 2>&1; then
                  DBG_ROOT="$cand"
                  break
                fi
              done
            fi
            [ -z "$DBG_ROOT" ] && [ -d /sys/kernel/debug ] && DBG_ROOT="/sys/kernel/debug"
            [ -z "$DBG_ROOT" ] && [ -d /d ] && DBG_ROOT="/d"
            echo "DEBUGFS=${DBG_ROOT:-none}"
            if dmesg --help 2>&1 | grep -q -- '-w' && dmesg >/dev/null 2>&1; then
              echo "DMESG_W=1"
            else
              echo "DMESG_W=0"
            fi
            if [ -r /dev/kmsg ]; then echo "DEV_KMSG=1"; else echo "DEV_KMSG=0"; fi
            for b in {{toolList}}; do
              p=$(command -v "$b" 2>/dev/null)
              [ -n "$p" ] && echo "BIN_$b=$p"
            done
            """;

        var res = await RunPosixShellAsync(serial, script, ProbeTimeout, cancellationToken).ConfigureAwait(false);
        return KernelBootParser.ParseEnvironment(serial, res.StandardOutput, DateTimeOffset.Now);
    }

    public async Task<(bool Succeeded, string Message, DriverEnvironmentInfo? UpdatedEnv)> RequestAdbRootAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var rootRes = await _runner.RunAsync(["root"], serial, TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
        var rootMsg = FirstNonEmpty(rootRes.StandardOutput, rootRes.StandardError);

        if (rootMsg.Contains("cannot run as root in production builds", StringComparison.OrdinalIgnoreCase))
        {
            var current = await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
            return (false, Loc.T("当前为量产 user 固件，adbd 拒绝切换为 root。"), current);
        }

        _ = await _runner.RunAsync(["wait-for-device"], serial, TimeSpan.FromSeconds(15), cancellationToken: cancellationToken).ConfigureAwait(false);
        await Task.Delay(250, cancellationToken).ConfigureAwait(false);

        var updated = await ProbeEnvironmentAsync(serial, cancellationToken).ConfigureAwait(false);
        return updated.IsRoot
            ? (true, Loc.T("已切换为 root (uid=0)。"), updated)
            : (false, string.IsNullOrWhiteSpace(rootMsg) ? Loc.T("执行 adb root 后仍非 uid=0。") : rootMsg.Trim(), updated);
    }

    public async Task<(bool Succeeded, string CurrentMode, string Message)> SetSeLinuxEnforcingAsync(
        string serial,
        bool enforcing,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var target = enforcing ? "1" : "0";
        var res = await RunPosixShellAsync(
            serial,
            $"setenforce {target} 2>&1; echo \"MODE=$(getenforce 2>/dev/null)\"",
            ControlTimeout,
            cancellationToken).ConfigureAwait(false);

        var mode = "unknown";
        foreach (var raw in res.StandardOutput.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("MODE=", StringComparison.Ordinal))
            {
                mode = line["MODE=".Length..].Trim();
            }
        }

        var expected = enforcing ? "Enforcing" : "Permissive";
        var ok = mode.Equals(expected, StringComparison.OrdinalIgnoreCase);
        var msg = ok
            ? Loc.F($"SELinux 已切换为 {mode}。")
            : Loc.F($"SELinux 切换未生效（当前：{mode}）：{FirstNonEmpty(res.StandardError, res.StandardOutput, res.FailureMessage).Trim()}");
        return (ok, mode, msg);
    }

    public async Task<KernelBootSummary> CaptureKernelBootSummaryAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        IReadOnlyDictionary<string, int>? previousRestartCounts = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var activeEnv = env ?? await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
        var dbgRoot = activeEnv?.DebugfsRoot ?? "/sys/kernel/debug";
        var script = $$"""
            echo "<<<TE:BOOT_PROPS>>>"
            echo "UPTIME=$(cat /proc/uptime 2>/dev/null)"
            echo "BOOT_COMPLETED=$(getprop sys.boot_completed 2>/dev/null)"
            echo "DEV_BOOTCOMPLETE=$(getprop dev.bootcomplete 2>/dev/null)"
            echo "BOOT_REASON=$(getprop sys.boot.reason 2>/dev/null)"
            echo "<<<TE:DEFERRED>>>"
            cat {{QuoteSingle(dbgRoot + "/devices_deferred")}} 2>&1
            echo "<<<TE:INIT_SVC>>>"
            getprop 2>/dev/null | grep '^\[init\.svc\.'
            echo "<<<TE:PSTORE>>>"
            if [ -d /sys/fs/pstore ]; then
              ls -1 /sys/fs/pstore 2>&1
            elif [ -d /dev/pstore ]; then
              ls -1 /dev/pstore 2>&1
            fi
            echo "<<<TE:DMESG_TAIL>>>"
            dmesg 2>&1 | tail -n 400
            """;

        var res = await RunPosixShellAsync(serial, script, CaptureTimeout, cancellationToken).ConfigureAwait(false);
        var meta = BuildMeta(serial, activeEnv?.BootId, "boot-summary", res);
        return KernelBootParser.ParseBootSummary(meta, res.StandardOutput, activeEnv, previousRestartCounts);
    }

    public async Task<AdbStreamResult> StreamKernelLogAsync(
        string serial,
        KernelLogFollowMode preferredMode,
        Action<string> onLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(onLine);

        // 严禁读取破坏性单读者接口 /proc/kmsg；仅允许 dmesg -w、/dev/kmsg 或单次 dmesg 快照。
        if (preferredMode == KernelLogFollowMode.DmesgFollow)
        {
            var sw = Stopwatch.StartNew();
            var dmesgRes = await _runner.RunStreamAsync(
                DeviceShellHelper.BuildShellArguments("exec dmesg -w"),
                serial,
                onStdout: onLine,
                options: new AdbStreamOptions(MaxLineLength: 8192),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested || dmesgRes.Cancelled || sw.Elapsed > TimeSpan.FromSeconds(2))
            {
                return dmesgRes;
            }

            onLine(Loc.F($"[驱动诊断提示] dmesg -w 提前退出（退出码 {dmesgRes.ExitCode}），尝试回退至 /dev/kmsg 独立读取器…"));
        }

        if (preferredMode is KernelLogFollowMode.DevKmsg or KernelLogFollowMode.DmesgFollow)
        {
            ulong? lastSeq = null;
            var sw = Stopwatch.StartNew();
            var kmsgRes = await _runner.RunStreamAsync(
                DeviceShellHelper.BuildShellArguments("exec cat /dev/kmsg"),
                serial,
                onStdout: raw =>
                {
                    var (formatted, seq) = KernelBootParser.FormatDevKmsgLine(raw);
                    if (formatted is null)
                    {
                        return; // 跳过 SUBSYSTEM=/DEVICE= 续行附加元数据
                    }

                    if (seq.HasValue && lastSeq.HasValue && seq.Value > lastSeq.Value + 1)
                    {
                        var skipped = seq.Value - lastSeq.Value - 1;
                        onLine(Loc.F($"[kmsg 缓冲提示] 内核环形缓冲覆盖，跳过 {skipped} 条记录（seq {lastSeq.Value} -> {seq.Value}）"));
                    }

                    if (seq.HasValue)
                    {
                        lastSeq = seq.Value;
                    }

                    onLine(formatted);
                },
                options: new AdbStreamOptions(MaxLineLength: 8192),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested || kmsgRes.Cancelled || sw.Elapsed > TimeSpan.FromSeconds(2) || kmsgRes.LinesEmitted > 0)
            {
                return kmsgRes;
            }
        }

        // SnapshotOnly 或流接口无权限时回退单次快照
        return await _runner.RunStreamAsync(
            DeviceShellHelper.BuildShellArguments("dmesg 2>&1"),
            serial,
            onStdout: onLine,
            options: new AdbStreamOptions(MaxLineLength: 8192),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<(bool Succeeded, string Message, DriverEnvironmentInfo? NewEnv)> RebootAndWaitForOnlineAsync(
        string serial,
        string? previousBootId,
        bool tryAutoRoot,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        onProgress?.Invoke(Loc.F($"正在向 {serial} 发送重启指令（原 boot_id={previousBootId ?? Loc.T("未知")}）…"));
        var rebootRes = await _runner.RunAsync(["reboot"], serial, TimeSpan.FromSeconds(15), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!rebootRes.Succeeded)
        {
            return (false, Loc.F($"下发 adb reboot 失败：{rebootRes.FailureMessage}"), null);
        }

        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        onProgress?.Invoke(Loc.T("等待目标设备重新枚举并上线（wait-for-device）…"));

        var waitRes = await _runner.RunAsync(["wait-for-device"], serial, TimeSpan.FromSeconds(90), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!waitRes.Succeeded)
        {
            return (false, Loc.F($"等待设备重连超时或失败：{waitRes.FailureMessage}"), null);
        }

        DriverEnvironmentInfo? newEnv = null;
        for (var i = 0; i < 12; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            newEnv = await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
            if (newEnv?.BootId is not null && !string.Equals(newEnv.BootId, previousBootId, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            await Task.Delay(800, cancellationToken).ConfigureAwait(false);
        }

        if (tryAutoRoot && newEnv is { CanRequestAdbRoot: true, IsRoot: false })
        {
            onProgress?.Invoke(Loc.T("检测到调试固件，正在自动执行 adb root…"));
            var rootAttempt = await RequestAdbRootAsync(serial, cancellationToken).ConfigureAwait(false);
            if (rootAttempt.UpdatedEnv is not null)
            {
                newEnv = rootAttempt.UpdatedEnv;
            }
        }

        if (!string.IsNullOrWhiteSpace(previousBootId)
            && !string.IsNullOrWhiteSpace(newEnv?.BootId)
            && string.Equals(previousBootId, newEnv.BootId, StringComparison.OrdinalIgnoreCase))
        {
            return (false, Loc.F($"设备已在线但 boot_id 未变化（{newEnv.BootId}），可能未发生真实冷启动。"), newEnv);
        }

        return (true, Loc.F($"设备已完成重启并上线（新 boot_id={newEnv?.BootId ?? Loc.T("未提供")}）。"), newEnv);
    }

    public async Task<GpioSnapshot> CaptureGpioSnapshotAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        GpioSnapshot? previousSnapshotForDiff = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var activeEnv = env ?? await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
        var rawRes = await CaptureRawGpioAsync(serial, activeEnv?.DebugfsRoot, cancellationToken).ConfigureAwait(false);
        var meta = BuildMeta(serial, activeEnv?.BootId, "gpio-readonly-probe", rawRes);
        return GpioOutputParser.Parse(meta, rawRes.StandardOutput, previousSnapshotForDiff);
    }

    public async Task<BusDeviceSnapshot> CaptureBusDevicesAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var activeEnv = env ?? await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
        var rawRes = await CaptureRawBusAsync(serial, cancellationToken).ConfigureAwait(false);
        var meta = BuildMeta(serial, activeEnv?.BootId, "sysfs-i2c-spi-probe", rawRes);
        if (!rawRes.Succeeded)
        {
            return new BusDeviceSnapshot(
                meta, DriverFieldStatus.TransportFailed,
                Loc.F($"总线扫描失败：{rawRes.FailureMessage} 请重试「扫描总线」。"),
                [], rawRes.CombinedOutput);
        }

        return BusDeviceParser.Parse(meta, rawRes.StandardOutput);
    }

    public async Task<string> InspectSysfsDirectoryAsync(
        string serial,
        string sysfsPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(sysfsPath);

        if (!sysfsPath.StartsWith("/sys/", StringComparison.Ordinal))
        {
            return Loc.T("仅允许只读查看 /sys/ 下的节点目录。");
        }

        var quoted = QuoteSingle(sysfsPath);
        var script = $$"""
            TARGET={{quoted}}
            if [ ! -d "$TARGET" ]; then
              echo "目录不存在或无权访问: $TARGET"
              exit 1
            fi
            echo "=== $TARGET ==="
            count=0
            for f in "$TARGET"/*; do
              [ -e "$f" ] || [ -L "$f" ] || continue
              name=$(basename "$f")
              case "$name" in
                bind|unbind|new_device|delete_device|export|unexport|driver_override|remove|rescan|reset)
                  echo "[跳过只写控制节点] $name"
                  continue
                  ;;
              esac
              count=$((count + 1))
              [ "$count" -gt 40 ] && { echo "... (已截断其余属性)"; break; }
              if [ -L "$f" ]; then
                echo "[软链] $name -> $(readlink "$f" 2>/dev/null)"
              elif [ -f "$f" ]; then
                if [ -r "$f" ]; then
                  val=$(head -c 512 "$f" 2>/dev/null | tr '\n\r' '  ')
                  echo "[属性] $name = $val"
                else
                  echo "[受限] $name = <Permission denied>"
                fi
              fi
            done
            """;

        var res = await RunPosixShellAsync(serial, script, ControlTimeout, cancellationToken).ConfigureAwait(false);
        return FirstNonEmpty(res.StandardOutput, res.StandardError, res.FailureMessage).Trim();
    }

    public async Task<InputSnapshot> CaptureInputDevicesAsync(string serial, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var env = await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
        var rawRes = await CaptureRawInputAsync(serial, cancellationToken).ConfigureAwait(false);
        var meta = BuildMeta(serial, env?.BootId, "input-probe", rawRes);
        return InputDeviceParser.Parse(meta, rawRes.StandardOutput);
    }

    public Task<AdbStreamResult> StreamInputEventsAsync(
        string serial,
        string? eventDevicePath,
        Action<string> onLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(onLine);

        var cmd = string.IsNullOrWhiteSpace(eventDevicePath)
            ? "exec getevent -lt 2>&1"
            : $"exec getevent -lt {QuoteSingle(eventDevicePath)} 2>&1";

        return _runner.RunStreamAsync(
            DeviceShellHelper.BuildShellArguments(cmd),
            serial,
            onStdout: onLine,
            options: new AdbStreamOptions(MaxLineLength: 4096),
            cancellationToken: cancellationToken);
    }

    public async Task<string> CaptureDumpsysInputAsync(string serial, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        var res = await RunPosixShellAsync(serial, "dumpsys input 2>&1 | head -n 300", CaptureTimeout, cancellationToken).ConfigureAwait(false);
        return FirstNonEmpty(res.StandardOutput, res.StandardError, res.FailureMessage);
    }

    public async Task<SensorServiceReport> CaptureSensorServiceAsync(string serial, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        var env = await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
        var res = await RunPosixShellAsync(serial, "dumpsys sensorservice 2>&1", CaptureTimeout, cancellationToken).ConfigureAwait(false);
        var meta = BuildMeta(serial, env?.BootId, "dumpsys sensorservice", res);
        return SensorServiceParser.Parse(meta, res.StandardOutput);
    }

    public async Task<AudioSnapshot> CaptureAudioSnapshotAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var activeEnv = env ?? await SafeProbeAsync(serial, cancellationToken).ConfigureAwait(false);
        const string script = """
            echo "<<<TE:ASOUND_CARDS>>>"
            cat /proc/asound/cards 2>&1
            echo "<<<TE:ASOUND_PCM>>>"
            cat /proc/asound/pcm 2>&1
            echo "<<<TE:DEV_SND>>>"
            ls -l /dev/snd 2>&1
            echo "<<<TE:TINYMIX_HELP>>>"
            if command -v tinymix >/dev/null 2>&1; then
              tinymix --help 2>&1 || true
            fi
            """;

        var res = await RunPosixShellAsync(serial, script, CaptureTimeout, cancellationToken).ConfigureAwait(false);
        var meta = BuildMeta(serial, activeEnv?.BootId, "audio-topology", res);
        var tinyMixPath = activeEnv?.ToolPaths.GetValueOrDefault("tinymix");
        var snapshot = TinyAlsaParser.ParseAudioSnapshot(meta, res.StandardOutput, tinyMixPath);
        return res.Succeeded ? snapshot : snapshot with
        {
            CardsStatus = DriverFieldStatus.TransportFailed,
            Meta = meta with { StandardError = res.FailureMessage },
            RawOutput = res.CombinedOutput,
        };
    }

    public async Task<(DriverFieldStatus Status, string Message, IReadOnlyList<TinyMixControl> Controls, string RawOutput)> CaptureTinyMixControlsAsync(
        string serial,
        int cardId,
        TinyMixSyntax syntax,
        IReadOnlyDictionary<int, string>? baselineByCtlId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var cardStr = cardId.ToString(CultureInfo.InvariantCulture);
        var cmd = syntax == TinyMixSyntax.Subcommand
            ? $"tinymix -D {cardStr} contents 2>&1 || tinymix -D {cardStr} controls 2>&1"
            : $"tinymix -D {cardStr} -t 2>&1 || tinymix -D {cardStr} 2>&1";

        var res = await RunPosixShellAsync(serial, cmd, CaptureTimeout, cancellationToken).ConfigureAwait(false);
        var raw = FirstNonEmpty(res.StandardOutput, res.StandardError);
        var (status, controls) = TinyAlsaParser.ParseTinyMixControls(cardId, raw, baselineByCtlId);
        var msg = status switch
        {
            DriverFieldStatus.Available => Loc.F($"已加载声卡 {cardId} 的 {controls.Count} 个 Mixer 控件。"),
            DriverFieldStatus.PermissionDenied => Loc.F($"无权限打开 /dev/snd/controlC{cardId}（常见于 user 固件 shell 组未加入 audio）。"),
            _ => string.IsNullOrWhiteSpace(raw) ? Loc.T("tinymix 未返回控件列表。") : raw.Trim(),
        };

        return (status, msg, controls, raw);
    }

    public async Task<TinyMixControl?> CaptureTinyMixControlDetailAsync(
        string serial,
        int cardId,
        TinyMixControl summary,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(summary);

        var detail = await ReadSingleTinyMixControlTextAsync(
            serial,
            cardId,
            summary.CtlId.ToString(CultureInfo.InvariantCulture),
            syntax,
            cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(detail) ? summary : TinyAlsaParser.EnrichControlDetail(summary, detail);
    }

    public async Task<(bool Succeeded, string ReadbackValue, string Message)> WriteTinyMixControlAsync(
        string serial,
        int cardId,
        int ctlId,
        string newValue,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(newValue);

        var selector = ctlId.ToString(CultureInfo.InvariantCulture);
        return await WriteTinyMixBySelectorAsync(serial, cardId, selector, newValue, syntax, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AudioRouteBatchResult> ApplyAudioRouteStepsAsync(
        string serial,
        int defaultCardId,
        IReadOnlyList<string> rawLines,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(rawLines);

        var (isValid, validationError, steps) = TinyAlsaParser.ParseRouteSteps(defaultCardId, rawLines);
        if (!isValid)
        {
            return new AudioRouteBatchResult(false, [], validationError ?? Loc.T("通路步骤语法校验失败。"));
        }

        if (steps.Count == 0)
        {
            return new AudioRouteBatchResult(false, [], Loc.T("未包含任何可执行的 tinymix 步骤。"));
        }

        var results = new List<AudioRouteStep>(steps.Count);
        foreach (var step in steps)
        {
            var beforeRaw = await ReadSingleTinyMixControlTextAsync(serial, step.CardId, step.TargetControl, syntax, cancellationToken).ConfigureAwait(false);
            var originalVal = beforeRaw is null ? null : ExtractWritableValueFromReadback(beforeRaw);

            var (ok, readback, msg) = await WriteTinyMixBySelectorAsync(
                serial,
                step.CardId,
                step.TargetControl,
                step.TargetValue,
                syntax,
                cancellationToken).ConfigureAwait(false);

            var recorded = step with
            {
                OriginalValue = originalVal,
                ReadbackValue = readback,
                Executed = true,
                Succeeded = ok,
                ErrorMessage = ok ? null : msg,
            };
            results.Add(recorded);

            if (!ok)
            {
                return new AudioRouteBatchResult(
                    false,
                    results,
                    Loc.F($"步骤 [{step.TargetControl} = {step.TargetValue}] 失败：{msg}（已记录已执行步骤的原值，可点击一键恢复）"));
            }
        }

        return new AudioRouteBatchResult(true, results, Loc.F($"已成功应用 {results.Count} 步通路配置并保存原值。"));
    }

    public async Task<AudioRouteBatchResult> RestoreAudioRouteStepsAsync(
        string serial,
        IReadOnlyList<AudioRouteStep> appliedSteps,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(appliedSteps);

        var restored = new List<AudioRouteStep>(appliedSteps.Count);
        var errors = new List<string>();

        // 逆序恢复原值（先关末端通路/功放，再还原前端 Mixer）
        for (var i = appliedSteps.Count - 1; i >= 0; i--)
        {
            var step = appliedSteps[i];
            if (!step.Executed || !step.Succeeded)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(step.OriginalValue))
            {
                errors.Add(Loc.F($"{step.TargetControl}: 无已保存原值"));
                restored.Add(step with { Succeeded = false, ErrorMessage = Loc.T("无已保存原值") });
                continue;
            }

            var (ok, readback, msg) = await WriteTinyMixBySelectorAsync(
                serial,
                step.CardId,
                step.TargetControl,
                step.OriginalValue,
                syntax,
                cancellationToken).ConfigureAwait(false);

            restored.Add(step with
            {
                TargetValue = step.OriginalValue,
                ReadbackValue = readback,
                Succeeded = ok,
                ErrorMessage = ok ? null : msg,
            });

            if (!ok)
            {
                errors.Add($"{step.TargetControl}: {msg}");
            }
        }

        return errors.Count == 0
            ? new AudioRouteBatchResult(true, restored, Loc.F($"已按逆序恢复 {restored.Count} 项控件原值。"))
            : new AudioRouteBatchResult(false, restored, Loc.T("部分控件恢复失败：") + string.Join("；", errors));
    }

    public async Task<string> QueryPcmInfoAsync(string serial, int cardId, int deviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        var cmd = $"tinypcminfo -D {cardId.ToString(CultureInfo.InvariantCulture)} -d {deviceId.ToString(CultureInfo.InvariantCulture)} 2>&1";
        var res = await RunPosixShellAsync(serial, cmd, ControlTimeout, cancellationToken).ConfigureAwait(false);
        return FirstNonEmpty(res.StandardOutput, res.StandardError, res.FailureMessage).Trim();
    }

    public async Task<(bool Succeeded, string Message, AdbStreamResult? StreamResult)> PlayAudioAsync(
        string serial,
        int cardId,
        int deviceId,
        string localWavPath,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(localWavPath);

        if (!File.Exists(localWavPath))
        {
            return (false, Loc.F($"本地音频文件不存在：{localWavPath}"), null);
        }

        var sessionId = Guid.NewGuid().ToString("N")[..12];
        var remoteDir = $"/data/local/tmp/te_play_{sessionId}";
        var remoteWav = $"{remoteDir}/play.wav";
        int? remotePid = null;
        string? remoteStart = null;

        try
        {
            var mkRes = await RunPosixShellAsync(serial, $"mkdir -p {QuoteSingle(remoteDir)}", ControlTimeout, cancellationToken).ConfigureAwait(false);
            if (!mkRes.Succeeded)
            {
                return (false, Loc.F($"创建设备临时目录失败：{mkRes.FailureMessage}"), null);
            }

            var pushRes = await PushFileAsciiSafeAsync(serial, localWavPath, remoteWav, cancellationToken).ConfigureAwait(false);
            if (!pushRes.Succeeded)
            {
                return (false, Loc.F($"推送测试音频失败：{pushRes.FailureMessage}"), null);
            }

            var playScript = $$"""
                START_T=$(awk '{print $22}' "/proc/$$/stat" 2>/dev/null)
                echo "TE_SESSION_PID=$$|$START_T"
                exec tinyplay {{QuoteSingle(remoteWav)}} -D {{cardId.ToString(CultureInfo.InvariantCulture)}} -d {{deviceId.ToString(CultureInfo.InvariantCulture)}} 2>&1
                """;

            try
            {
                var streamRes = await _runner.RunStreamAsync(
                    DeviceShellHelper.BuildShellArguments(playScript),
                    serial,
                    onStdout: line =>
                    {
                        if (line.StartsWith("TE_SESSION_PID=", StringComparison.Ordinal))
                        {
                            var metaParts = line["TE_SESSION_PID=".Length..].Split('|', 2);
                            if (int.TryParse(metaParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                            {
                                remotePid = pid;
                                remoteStart = metaParts.Length > 1 ? metaParts[1].Trim() : string.Empty;
                            }

                            return;
                        }

                        onOutput?.Invoke(line);
                    },
                    options: new AdbStreamOptions(MaxLineLength: 2048),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return streamRes.Succeeded
                    ? (true, Loc.T("测试音频播放完成。"), streamRes)
                    : (false, Loc.F($"tinyplay 退出：{streamRes.FailureMessage}"), streamRes);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (remotePid.HasValue)
                {
                    await TerminateIsolatedSessionPidAsync(serial, remotePid.Value, remoteStart, remoteWav).ConfigureAwait(false);
                }

                return (false, Loc.T("已停止测试音频播放。"), new AdbStreamResult(-1, string.Empty, 0, 0, Cancelled: true));
            }
        }
        finally
        {
            _ = await RunPosixShellAsync(serial, $"rm -rf {QuoteSingle(remoteDir)}", TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<(bool Succeeded, string Message, RemoteAudioSession? Session, Task<AdbStreamResult>? RunningTask)> StartCaptureAudioAsync(
        string serial,
        string? bootId,
        int cardId,
        int deviceId,
        uint sampleRate,
        ushort channels,
        ushort bitsPerSample,
        uint? durationSeconds = null,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var sessionId = Guid.NewGuid().ToString("N")[..12];
        var remoteDir = $"/data/local/tmp/te_cap_{sessionId}";
        var remoteWav = $"{remoteDir}/capture.wav";

        var mkRes = await RunPosixShellAsync(serial, $"mkdir -p {QuoteSingle(remoteDir)}", ControlTimeout, cancellationToken).ConfigureAwait(false);
        if (!mkRes.Succeeded)
        {
            return (false, Loc.F($"创建远端录音会话目录失败：{mkRes.FailureMessage}"), null, null);
        }

        var timeOpt = durationSeconds is > 0 ? $" -T {durationSeconds.Value.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
        var capScript = $$"""
            START_T=$(awk '{print $22}' "/proc/$$/stat" 2>/dev/null)
            echo "TE_SESSION_PID=$$|$START_T"
            exec tinycap {{QuoteSingle(remoteWav)}} -D {{cardId.ToString(CultureInfo.InvariantCulture)}} -d {{deviceId.ToString(CultureInfo.InvariantCulture)}} -c {{channels.ToString(CultureInfo.InvariantCulture)}} -r {{sampleRate.ToString(CultureInfo.InvariantCulture)}} -b {{bitsPerSample.ToString(CultureInfo.InvariantCulture)}}{{timeOpt}} 2>&1
            """;

        var pidTcs = new TaskCompletionSource<(int Pid, string StartIdentity)>(TaskCreationOptions.RunContinuationsAsynchronously);

        var runningTask = _runner.RunStreamAsync(
            DeviceShellHelper.BuildShellArguments(capScript),
            serial,
            onStdout: line =>
            {
                if (line.StartsWith("TE_SESSION_PID=", StringComparison.Ordinal))
                {
                    var parts = line["TE_SESSION_PID=".Length..].Split('|', 2);
                    if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid))
                    {
                        pidTcs.TrySetResult((parsedPid, parts.Length > 1 ? parts[1].Trim() : string.Empty));
                    }

                    return;
                }

                onOutput?.Invoke(line);
            },
            options: new AdbStreamOptions(MaxLineLength: 2048),
            cancellationToken: CancellationToken.None);

        // 等待远端子 shell 输出真实 PID 或流提前失败退出
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCts.CancelAfter(TimeSpan.FromSeconds(8));

        var completed = await Task.WhenAny(pidTcs.Task, runningTask, Task.Delay(Timeout.Infinite, waitCts.Token)).ConfigureAwait(false);
        if (completed == pidTcs.Task)
        {
            var (pid, startId) = await pidTcs.Task.ConfigureAwait(false);
            var session = new RemoteAudioSession(
                SessionId: sessionId,
                Serial: serial,
                BootId: bootId,
                IsCapture: true,
                RemoteDirectory: remoteDir,
                RemoteWavPath: remoteWav,
                RemotePid: pid,
                ProcStartIdentity: startId,
                StartedAt: DateTimeOffset.Now);
            return (true, Loc.F($"录音已启动（PID={pid}，声卡 {cardId} 设备 {deviceId}）。"), session, runningTask);
        }

        if (completed == runningTask)
        {
            var early = await runningTask.ConfigureAwait(false);
            _ = await RunPosixShellAsync(serial, $"rm -rf {QuoteSingle(remoteDir)}", TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            return (false, Loc.F($"tinycap 启动即退出：{early.FailureMessage}"), null, null);
        }

        _ = await RunPosixShellAsync(serial, $"rm -rf {QuoteSingle(remoteDir)}", TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        return (false, Loc.T("等待 tinycap 会话 PID 超时。"), null, null);
    }

    public async Task<AudioCaptureFinalizeResult> StopAndPullCaptureAudioAsync(
        RemoteAudioSession session,
        Task<AdbStreamResult>? runningTask,
        string destinationWavPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationWavPath);

        try
        {
            // 1. 连回原 serial，核验 boot_id + PID + starttime + cmdline 后发送 SIGINT 使其优雅回填 WAV 头退出（严禁 pkill 群杀）
            await TerminateIsolatedSessionPidAsync(
                session.Serial,
                session.RemotePid,
                session.ProcStartIdentity,
                session.RemoteWavPath,
                session.BootId).ConfigureAwait(false);

            if (runningTask is not null)
            {
                _ = await Task.WhenAny(runningTask, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)).ConfigureAwait(false);
            }

            var checkRes = await RunPosixShellAsync(
                session.Serial,
                $"if [ -s {QuoteSingle(session.RemoteWavPath)} ]; then echo READY=1; else echo READY=0; fi",
                ControlTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!checkRes.StandardOutput.Contains("READY=1", StringComparison.Ordinal))
            {
                return new AudioCaptureFinalizeResult(
                    false,
                    destinationWavPath,
                    null,
                    null,
                    Loc.T("远端未生成有效非空 WAV 录音文件（请检查通路 Mixer 是否已打通）。"));
            }

            var parent = Path.GetDirectoryName(destinationWavPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var pullRes = await PullFileAsciiSafeAsync(session.Serial, session.RemoteWavPath, destinationWavPath, cancellationToken).ConfigureAwait(false);
            if (!pullRes.Succeeded || !File.Exists(destinationWavPath))
            {
                return new AudioCaptureFinalizeResult(
                    false,
                    destinationWavPath,
                    null,
                    null,
                    Loc.F($"拉取录音文件失败：{pullRes.FailureMessage}"));
            }

            var (inspection, repairedCopyPath) = WavToneGenerator.InspectAndCreateRepairedCopyIfNeeded(destinationWavPath);
            var summary = repairedCopyPath is not null
                ? Loc.F($"录音已拉取；检测到头部/尾帧未收尾，已保留原件并生成修复副本：{Path.GetFileName(repairedCopyPath)}")
                : Loc.F($"录音已完整拉取并校验通过：{destinationWavPath}");

            return new AudioCaptureFinalizeResult(
                true,
                destinationWavPath,
                repairedCopyPath,
                inspection,
                summary);
        }
        finally
        {
            _ = await RunPosixShellAsync(
                session.Serial,
                $"rm -rf {QuoteSingle(session.RemoteDirectory)}",
                TimeSpan.FromSeconds(8),
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    public Task<AdbStreamResult> ExecuteDeviceShellStreamAsync(
        string serial,
        string rawShellCommand,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawShellCommand);

        var check = DeviceShellHelper.CheckInteractive(rawShellCommand);
        if (check.IsBlocked)
        {
            var msg = check.Reason ?? Loc.T("不支持纯交互式命令。");
            onOutput?.Invoke(msg);
            return Task.FromResult(AdbStreamResult.Failure(msg, exitCode: 126));
        }

        return _runner.RunStreamAsync(
            DeviceShellHelper.BuildShellArguments(rawShellCommand + " 2>&1"),
            serial,
            onStdout: onOutput,
            options: new AdbStreamOptions(MaxLineLength: 8192),
            cancellationToken: cancellationToken);
    }

    public async Task<(bool Succeeded, string Message)> ExportRawDriverSampleZipAsync(
        string serial,
        string destinationZipPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationZipPath);

        try
        {
            var parent = Path.GetDirectoryName(destinationZipPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var env = await ProbeEnvironmentAsync(serial, cancellationToken).ConfigureAwait(false);
            var boot = await CaptureKernelBootSummaryAsync(serial, env, null, cancellationToken).ConfigureAwait(false);
            var gpioRaw = await CaptureRawGpioAsync(serial, env.DebugfsRoot, cancellationToken).ConfigureAwait(false);
            var busRaw = await CaptureRawBusAsync(serial, cancellationToken).ConfigureAwait(false);
            var inputRaw = await CaptureRawInputAsync(serial, cancellationToken).ConfigureAwait(false);
            var sensorRaw = await RunPosixShellAsync(serial, "dumpsys sensorservice 2>&1", CaptureTimeout, cancellationToken).ConfigureAwait(false);
            var audioSnap = await CaptureAudioSnapshotAsync(serial, env, cancellationToken).ConfigureAwait(false);

            if (File.Exists(destinationZipPath))
            {
                File.Delete(destinationZipPath);
            }

            using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);
            WriteZipEntry(archive, "manifest.json", JsonSerializer.Serialize(new
            {
                ExportedAt = DateTimeOffset.Now,
                Environment = env with { Serial = RedactSerial(env.Serial) },
                AudioSyntax = audioSnap.DetectedSyntax.ToString(),
            }, new JsonSerializerOptions { WriteIndented = true }));

            WriteZipEntry(archive, "01-kernel-boot.txt", boot.RawOutput);
            WriteZipEntry(archive, "02-gpio-raw.txt", gpioRaw.StandardOutput);
            WriteZipEntry(archive, "03-bus-i2c-spi-raw.txt", busRaw.StandardOutput);
            WriteZipEntry(archive, "04-input-raw.txt", inputRaw.StandardOutput);
            WriteZipEntry(archive, "05-sensorservice.txt", sensorRaw.StandardOutput);
            WriteZipEntry(archive, "06-audio-topology.txt", audioSnap.RawOutput);

            return (true, Loc.F($"已导出驱动诊断原始样本包：{destinationZipPath}"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, Loc.F($"导出驱动诊断样本失败：{ex.Message}"));
        }
    }

    private async Task<AdbCommandResult> CaptureRawGpioAsync(string serial, string? debugfsRoot, CancellationToken ct)
    {
        var preferredDbg = string.IsNullOrWhiteSpace(debugfsRoot) ? "/sys/kernel/debug" : debugfsRoot;
        var script = $$"""
            preferred={{QuoteSingle(preferredDbg)}}
            echo "<<<TE:DEBUGFS_MOUNT>>>"
            DBG=""
            # 1) 已挂载的 debugfs（含 /sys/kernel/debug 与厂商别名 /d）
            if [ -r /proc/mounts ]; then
              DBG=$(awk '$3=="debugfs"{print $2; exit}' /proc/mounts 2>/dev/null)
            fi
            if [ -n "$DBG" ]; then
              echo "STATUS=already"
              echo "ROOT=$DBG"
            else
              # 2) 重启后常见：目录在但未挂载，导致 gpio/pinctrl 全部不存在
              for cand in "$preferred" /sys/kernel/debug /d; do
                [ -n "$cand" ] || continue
                mkdir -p "$cand" 2>/dev/null
                err=$(mount -t debugfs none "$cand" 2>&1)
                if awk -v m="$cand" '$2==m && $3=="debugfs"{found=1} END{exit !found}' /proc/mounts 2>/dev/null \
                   || [ -e "$cand/gpio" ] || [ -d "$cand/pinctrl" ]; then
                  DBG="$cand"
                  echo "STATUS=mounted"
                  echo "ROOT=$DBG"
                  break
                fi
                [ -n "$err" ] && echo "TRY_FAIL=$cand:$err"
              done
              if [ -z "$DBG" ]; then
                DBG="$preferred"
                echo "STATUS=missing"
                echo "ROOT=$DBG"
                echo "HINT=重启后需先挂载 debugfs：mount -t debugfs none /sys/kernel/debug（通常需要 adb root）"
              fi
            fi
            echo "<<<TE:SYSFS_CHIPS>>>"
            for c in /sys/class/gpio/gpiochip*; do
              [ -e "$c" ] || continue
              cname=$(basename "$c")
              base=$(cat "$c/base" 2>/dev/null)
              ngpio=$(cat "$c/ngpio" 2>/dev/null)
              label=$(cat "$c/label" 2>/dev/null)
              printf 'CHIP\t%s\t%s\t%s\t%s\t%s\n' "$cname" "$c" "$base" "$ngpio" "$label"
            done
            echo "<<<TE:CHARDEV>>>"
            for c in /dev/gpiochip*; do
              [ -e "$c" ] || continue
              printf 'CHAR\t%s\t%s\n' "$(basename "$c")" "$c"
            done
            echo "<<<TE:GPIOINFO>>>"
            if command -v gpioinfo >/dev/null 2>&1; then
              gpioinfo 2>&1
            else
              echo "__NOT_FOUND__"
            fi
            echo "<<<TE:DEBUGFS_GPIO>>>"
            if [ -e "$DBG/gpio" ]; then
              cat "$DBG/gpio" 2>&1
            elif [ -d "$DBG" ]; then
              if [ ! -r "$DBG" ]; then
                echo "__DENIED__"
              else
                echo "__NOT_FOUND__"
              fi
            else
              echo "__NOT_FOUND__"
            fi
            echo "<<<TE:PINMUX>>>"
            if [ -d "$DBG/pinctrl" ]; then
              for f in "$DBG"/pinctrl/*/pinmux-pins; do
                [ -r "$f" ] && head -n 800 "$f" 2>/dev/null
              done
            fi
            echo "<<<TE:PINCONF>>>"
            if [ -d "$DBG/pinctrl" ]; then
              for f in "$DBG"/pinctrl/*/pinconf-pins; do
                [ -r "$f" ] && head -n 800 "$f" 2>/dev/null
              done
            fi
            echo "<<<TE:MTK_GPIO>>>"
            for mf in /proc/mtk_gpio/soc.gpio /sys/devices/platform/*pinctrl*/mt_gpio; do
              if [ -e "$mf" ]; then
                head -n 800 "$mf" 2>&1
                break
              fi
            done
            echo "<<<TE:SYSFS_EXPORTED>>>"
            for g in /sys/class/gpio/gpio[0-9]*; do
              [ -d "$g" ] || continue
              num=$(basename "$g" | sed 's/^gpio//')
              dir=$(cat "$g/direction" 2>/dev/null)
              val=$(cat "$g/value" 2>/dev/null)
              al=$(cat "$g/active_low" 2>/dev/null)
              printf 'LINE\t%s\t%s\t%s\t%s\n' "$num" "$dir" "$val" "$al"
            done
            """;

        return await RunPosixShellAsync(serial, script, CaptureTimeout, ct).ConfigureAwait(false);
    }

    private async Task<AdbCommandResult> CaptureRawBusAsync(string serial, CancellationToken ct)
    {
        // 分两段采集：总线枚举必须先成功返回；class 反向关联在部分机型上很慢（EX201 ~70s+），
        // 若并进同一脚本易触达超时且因缓冲导致整段 ITEM 丢失。
        const string busItemsScript = """
            read_attr() {
              f="$1"
              if [ ! -e "$f" ]; then echo "__MISSING__"; return; fi
              if [ ! -r "$f" ]; then echo "__DENIED__"; return; fi
              tr '\000\015\012\011' "$2" < "$f" 2>/dev/null | head -c 240
              echo ""
            }
            real_dir() {
              readlink -f "$1" 2>/dev/null || (cd -P "$1" 2>/dev/null && pwd)
            }
            echo "<<<TE:BUS_ITEMS>>>"
            for bus in i2c spi; do
              busdir="/sys/bus/$bus/devices"
              if [ -d "$busdir" ] && { [ ! -r "$busdir" ] || [ ! -x "$busdir" ]; }; then
                printf '%s\n' "$busdir: Permission denied"
                continue
              fi
              for d in "$busdir"/*; do
                [ -e "$d" ] || continue
                id=$(basename "$d")
                rp=$(real_dir "$d")
                [ -z "$rp" ] && rp="$d"
                drv_state="UNBOUND"
                drv_name=""
                if [ -L "$d/driver" ]; then
                  rl=$(readlink "$d/driver" 2>/dev/null)
                  if [ -n "$rl" ]; then
                    drv_state="BOUND"
                    drv_name=$(basename "$rl")
                  else
                    drv_state="DENIED"
                  fi
                elif [ -e "$d/driver" ]; then
                  drv_state="DENIED"
                fi
                nm=$(read_attr "$d/name" '    ')
                ma=$(read_attr "$d/modalias" '    ')
                cp=$(read_attr "$d/of_node/compatible" '|   ')
                printf 'ITEM\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$bus" "$id" "$rp" "$drv_state" "$drv_name" "$nm" "$ma" "$cp"
              done
            done
            echo "<<<TE:DEV_NODES>>>"
            for p in /dev/input/event* /dev/iio:device* /dev/spidev* /dev/i2c-* /dev/video*; do
              if [ -e "$p" ]; then printf '%s\n' "$p"; fi
            done
            """;

        const string classNodesScript = """
            real_dir() {
              readlink -f "$1" 2>/dev/null || (cd -P "$1" 2>/dev/null && pwd)
            }
            echo "<<<TE:CLASS_NODES>>>"
            cnt=0
            for cls in input iio misc leds power_supply regulator drm sound spidev video4linux; do
              [ -d "/sys/class/$cls" ] || continue
              for c in /sys/class/$cls/*; do
                [ -e "$c" ] || continue
                cnt=$((cnt + 1))
                [ "$cnt" -gt 120 ] && break 2
                cname=$(basename "$c")
                crp=$(real_dir "$c")
                [ -z "$crp" ] && continue
                devn=""
                if [ -r "$c/uevent" ]; then
                  devn=$(grep '^DEVNAME=' "$c/uevent" 2>/dev/null | head -n 1 | cut -d= -f2)
                fi
                printf 'NODE\t%s\t%s\t%s\t%s\n' "$cls" "$cname" "$crp" "$devn"
              done
            done
            """;

        var primary = await RunPosixShellAsync(serial, busItemsScript, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        if (!primary.Succeeded)
        {
            return primary;
        }

        var combined = primary.StandardOutput ?? string.Empty;
        if (!combined.Contains("<<<TE:CLASS_NODES>>>", StringComparison.Ordinal))
        {
            combined += "\n<<<TE:CLASS_NODES>>>\n";
        }

        try
        {
            using var classCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            classCts.CancelAfter(TimeSpan.FromSeconds(35));
            var classRes = await RunPosixShellAsync(serial, classNodesScript, TimeSpan.FromSeconds(35), classCts.Token)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(classRes.StandardOutput)
                && classRes.StandardOutput.Contains("<<<TE:CLASS_NODES>>>", StringComparison.Ordinal))
            {
                // 用第二段的 CLASS_NODES 覆盖占位段
                var marker = "<<<TE:CLASS_NODES>>>";
                var idx = combined.LastIndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    combined = combined[..idx].TrimEnd() + "\n" + classRes.StandardOutput.TrimStart();
                }
                else
                {
                    combined += "\n" + classRes.StandardOutput;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // class 反向关联超时不影响主列表
        }

        return new AdbCommandResult(
            primary.ExitCode,
            combined,
            primary.StandardError,
            primary.TimedOut,
            primary.Cancelled,
            primary.Duration);
    }

    private Task<AdbCommandResult> CaptureRawInputAsync(string serial, CancellationToken ct)
    {
        const string script = """
            echo "<<<TE:GETEVENT_LP>>>"
            getevent -lp 2>&1
            echo "<<<TE:PROC_INPUT>>>"
            cat /proc/bus/input/devices 2>/dev/null
            echo "<<<TE:SYS_INPUT>>>"
            for e in /sys/class/input/event*; do
              [ -e "$e" ] || continue
              en=$(basename "$e")
              nm=$(cat "$e/device/name" 2>/dev/null | head -n 1 | tr -d '\r')
              ph=$(cat "$e/device/phys" 2>/dev/null | head -n 1 | tr -d '\r')
              rp=$(cd -P "$e/device" 2>/dev/null && pwd)
              printf 'SYSIN\t%s\t%s\t%s\t%s\n' "$en" "$nm" "$ph" "$rp"
            done
            echo "<<<TE:DUMPSYS_TOUCH>>>"
            dumpsys input 2>/dev/null | head -n 200
            """;

        return RunPosixShellAsync(serial, script, CaptureTimeout, ct);
    }

    private async Task<(bool Succeeded, string ReadbackValue, string Message)> WriteTinyMixBySelectorAsync(
        string serial,
        int cardId,
        string selector,
        string targetValue,
        TinyMixSyntax syntax,
        CancellationToken ct)
    {
        var cardStr = cardId.ToString(CultureInfo.InvariantCulture);
        var valueTokens = TokenizeRouteValue(targetValue);
        var quotedValues = string.Join(' ', valueTokens.Select(QuoteSingle));

        var setCmd = syntax == TinyMixSyntax.Subcommand
            ? $"tinymix -D {cardStr} set {QuoteSingle(selector)} {quotedValues} 2>&1"
            : $"tinymix -D {cardStr} {QuoteSingle(selector)} {quotedValues} 2>&1";

        var setRes = await RunPosixShellAsync(serial, setCmd, ControlTimeout, ct).ConfigureAwait(false);
        var afterText = await ReadSingleTinyMixControlTextAsync(serial, cardId, selector, syntax, ct).ConfigureAwait(false) ?? string.Empty;
        var readbackClean = string.IsNullOrWhiteSpace(afterText) ? string.Empty : ExtractWritableValueFromReadback(afterText);

        if (!setRes.Succeeded)
        {
            return (false, readbackClean, FirstNonEmpty(setRes.StandardOutput, setRes.StandardError, setRes.FailureMessage).Trim());
        }

        return (true, readbackClean, Loc.F($"已写入并回读：{readbackClean}"));
    }

    private async Task<string?> ReadSingleTinyMixControlTextAsync(
        string serial,
        int cardId,
        string selector,
        TinyMixSyntax syntax,
        CancellationToken ct)
    {
        var cardStr = cardId.ToString(CultureInfo.InvariantCulture);
        var getCmd = syntax == TinyMixSyntax.Subcommand
            ? $"tinymix -D {cardStr} get {QuoteSingle(selector)} 2>&1"
            : $"tinymix -D {cardStr} {QuoteSingle(selector)} 2>&1";

        var res = await RunPosixShellAsync(serial, getCmd, ControlTimeout, ct).ConfigureAwait(false);
        return res.Succeeded ? res.StandardOutput.Trim() : null;
    }

    private async Task TerminateIsolatedSessionPidAsync(
        string serial,
        int pid,
        string? expectedStartIdentity,
        string expectedCmdSubstring,
        string? expectedBootId = null)
    {
        var bootGuard = string.IsNullOrWhiteSpace(expectedBootId)
            ? string.Empty
            : $"CUR_BOOT=$(cat /proc/sys/kernel/random/random_unavailable 2>/dev/null); CUR_BOOT=$(cat /proc/sys/kernel/random/boot_id 2>/dev/null); if [ -n \"$CUR_BOOT\" ] && [ \"$CUR_BOOT\" != {QuoteSingle(expectedBootId)} ]; then exit 0; fi";

        var startGuard = string.IsNullOrWhiteSpace(expectedStartIdentity)
            ? "1"
            : $"[ \"$CUR_START\" = {QuoteSingle(expectedStartIdentity)} ]";

        var script = $$"""
            {{bootGuard}}
            PID={{pid.ToString(CultureInfo.InvariantCulture)}}
            if [ -d "/proc/$PID" ]; then
              CUR_START=$(awk '{print $22}' "/proc/$PID/stat" 2>/dev/null)
              CMDLINE=$(tr '\0' ' ' < "/proc/$PID/cmdline" 2>/dev/null)
              if {{startGuard}} && echo "$CMDLINE" | grep -Fq -- {{QuoteSingle(expectedCmdSubstring)}}; then
                kill -INT "$PID" 2>/dev/null || true
                for i in 1 2 3 4 5 6 7 8; do
                  [ ! -d "/proc/$PID" ] && break
                  sleep 0.15 2>/dev/null || sleep 1
                done
                if [ -d "/proc/$PID" ]; then
                  kill -TERM "$PID" 2>/dev/null || true
                fi
              fi
            fi
            """;

        _ = await RunPosixShellAsync(serial, script, TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<DriverEnvironmentInfo?> SafeProbeAsync(string serial, CancellationToken ct)
    {
        try
        {
            return await ProbeEnvironmentAsync(serial, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private Task<AdbCommandResult> RunPosixShellAsync(string serial, string script, TimeSpan timeout, CancellationToken ct) =>
        _runner.RunAsync(DeviceShellHelper.BuildShellArguments(script), serial, timeout, cancellationToken: ct);

    private static DriverCaptureMeta BuildMeta(string serial, string? bootId, string source, AdbCommandResult res) =>
        new(serial, bootId, DateTimeOffset.Now, source, res.ExitCode, res.StandardError);

    private static List<string> TokenizeRouteValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2
            && ((trimmed[0] == '\'' && trimmed[^1] == '\'') || (trimmed[0] == '"' && trimmed[^1] == '"')))
        {
            return [trimmed[1..^1]];
        }

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1 && parts.All(p => long.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
        {
            return [.. parts];
        }

        return [trimmed];
    }

    private static string ExtractWritableValueFromReadback(string readback)
    {
        var text = readback.Trim();
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0 && colon + 1 < text.Length)
        {
            text = text[(colon + 1)..].Trim();
        }

        if (text.Contains('>', StringComparison.Ordinal))
        {
            foreach (var token in text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.StartsWith('>') && token.Length > 1 && !token.Contains("->", StringComparison.Ordinal))
                {
                    return token[1..];
                }
            }
        }

        var rangeIdx = text.IndexOf("(range ", StringComparison.OrdinalIgnoreCase);
        if (rangeIdx > 0)
        {
            text = text[..rangeIdx].Trim();
        }

        return text;
    }

    private async Task<AdbCommandResult> PushFileAsciiSafeAsync(string serial, string localPath, string remotePath, CancellationToken ct)
    {
        string? stagedLocal = null;
        try
        {
            var source = localPath;
            if (ContainsNonAscii(localPath))
            {
                stagedLocal = Path.Combine(AsciiSafeTempDirectory(), $"push_{Guid.NewGuid():N}.bin");
                File.Copy(localPath, stagedLocal, overwrite: true);
                source = stagedLocal;
            }

            return await _runner.RunAsync(["push", source, remotePath], serial, TimeSpan.FromMinutes(1), cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            if (stagedLocal is not null)
            {
                TryDeleteLocalFile(stagedLocal);
            }
        }
    }

    private async Task<AdbCommandResult> PullFileAsciiSafeAsync(string serial, string remotePath, string localPath, CancellationToken ct)
    {
        if (!ContainsNonAscii(localPath))
        {
            return await _runner.RunAsync(["pull", remotePath, localPath], serial, TimeSpan.FromMinutes(1), cancellationToken: ct).ConfigureAwait(false);
        }

        var stageFile = Path.Combine(AsciiSafeTempDirectory(), $"pull_{Guid.NewGuid():N}.bin");
        try
        {
            var res = await _runner.RunAsync(["pull", remotePath, stageFile], serial, TimeSpan.FromMinutes(1), cancellationToken: ct).ConfigureAwait(false);
            if (res.Succeeded && File.Exists(stageFile))
            {
                File.Move(stageFile, localPath, overwrite: true);
            }

            return res;
        }
        finally
        {
            TryDeleteLocalFile(stageFile);
        }
    }

    private static string AsciiSafeTempDirectory()
    {
        var temp = Path.Combine(Path.GetTempPath(), "TestEngineer", "driver-audio");
        if (!ContainsNonAscii(temp))
        {
            Directory.CreateDirectory(temp);
            return temp;
        }

        var sysDrive = Environment.GetEnvironmentVariable("SystemDrive");
        var root = !string.IsNullOrWhiteSpace(sysDrive) && !ContainsNonAscii(sysDrive) ? sysDrive + "\\" : "C:\\";
        var fallback = Path.Combine(root, "ProgramData", "TestEngineer", "driver-audio");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static bool ContainsNonAscii(string path) => path.Any(c => c > 127);

    private static void TryDeleteLocalFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时清理失败不影响业务结果
        }
    }

    private static void WriteZipEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content ?? string.Empty);
    }

    private static string RedactSerial(string serial) =>
        serial.Length <= 4 ? "***" : string.Concat(serial.AsSpan(0, 2), "***", serial.AsSpan(serial.Length - 2));

    private static string QuoteSingle(string value) => "'" + (value ?? string.Empty).Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
}
