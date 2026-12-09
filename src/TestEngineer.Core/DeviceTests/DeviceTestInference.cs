using TestEngineer.Core.Localization;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.DeviceTests;

/// <summary>
/// 按计划 3.4 把手机上的状态收成一种显示。
/// 心跳是否过期：已连接时用手机 uptime 相减；未连接时用 heartbeatEpoch 和当前 UTC 纪元秒相减。
/// 纪元秒与时区无关，不用电脑本地时间去换算手机本地时间。
/// </summary>
public static class DeviceTestInferenceEngine
{
    public static DeviceTestInference Infer(DeviceTestInferenceInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var interval = Math.Max(1, input.IntervalSeconds);

        if (input.Status is DeviceTestStatus.Completed or DeviceTestStatus.Stopped or DeviceTestStatus.GuardStopped)
        {
            return Terminal(input);
        }

        if (input.Status == DeviceTestStatus.Failed)
        {
            var detail = input.ExitReason switch
            {
                not null when input.ExitReason.Contains("不一致", StringComparison.Ordinal) =>
                    Loc.T("运行器异常退出。设置读回与开始时不一致，不能视为已经恢复。"),
                not null when input.ExitReason.Contains("一致", StringComparison.Ordinal) =>
                    Loc.T("运行器异常退出。设置读回与开始时的原值一致。"),
                _ => Loc.T("运行器异常退出。看门狗已收尾；设置是否回到原值要看读回。"),
            };
            return new DeviceTestInference(
                DeviceTestInferenceKind.WatchdogFailed,
                Loc.T("异常退出"),
                detail,
                PullAll: true,
                RestoreSettings: false,
                Notify: true);
        }

        if (input.BootIdMatches == false)
        {
            return Rebooted(input);
        }

        if (!input.DeviceConnected && IsInProgress(input.Status))
        {
            var title = input.HeartbeatEpochSeconds is null || input.NowEpochSeconds is null
                ? Loc.T("运行中（未连接，最后心跳时间未知）")
                : Loc.F($"运行中（未连接，最后心跳 {FormatHeartbeatAge(input)} 前）");
            return new DeviceTestInference(
                DeviceTestInferenceKind.RunningDisconnected,
                title,
                Loc.T("手机不在线。测试如果还在跑，重新连上后会把断线期间的采样拉回来。"),
                PullAll: false,
                RestoreSettings: false,
                Notify: false);
        }

        if (IsInProgress(input.Status) && input.ProcessAlive == false && !input.HasResult && !HasFreshHeartbeat(input, interval))
        {
            return new DeviceTestInference(
                DeviceTestInferenceKind.RunnerDead,
                Loc.T("异常退出"),
                Loc.T("运行器已经不在，也没有结果文件，看门狗没有完成收尾。电脑端会补做设置恢复。"),
                PullAll: true,
                RestoreSettings: true,
                Notify: true);
        }

        if (input.Status == DeviceTestStatus.Running && input.ProcessAlive == true && IsStale(input, interval))
        {
            return new DeviceTestInference(
                DeviceTestInferenceKind.SuspectedStuck,
                Loc.T("疑似卡死"),
                Loc.T("心跳已经停了超过 3 个采样周期，但运行器进程还在。请看一下手机。"),
                PullAll: false,
                RestoreSettings: false,
                Notify: true);
        }

        if (input.Status == DeviceTestStatus.Finishing)
        {
            return new DeviceTestInference(
                DeviceTestInferenceKind.Finishing,
                Loc.T("正在收尾"),
                Loc.T("运行器正在停负载并恢复设置。"),
                false,
                false,
                false);
        }

        if (input.Status == DeviceTestStatus.Starting)
        {
            return new DeviceTestInference(
                DeviceTestInferenceKind.Starting,
                Loc.T("正在启动"),
                Loc.T("等待运行器把状态写成运行中。"),
                false,
                false,
                false);
        }

        if (input.Status == DeviceTestStatus.Running)
        {
            var detail = input.ScreenTimeoutApplied switch
            {
                true => Loc.T("已在手机上独立运行，可以拔线。"),
                false => Loc.T("已在手机上独立运行。屏幕超时没有改掉，拔线后可能按原来的超时灭屏。"),
                _ => Loc.T("已在手机上独立运行。"),
            };
            return new DeviceTestInference(
                DeviceTestInferenceKind.RunningConnected,
                Loc.T("运行中（已连接）"),
                detail,
                false,
                false,
                false);
        }

        return new DeviceTestInference(
            DeviceTestInferenceKind.Unknown,
            Loc.T("状态未知"),
            input.ExitReason ?? string.Empty,
            false,
            false,
            false);
    }

    /// <summary>
    /// 心跳还在刷新时，进程检查偶发对不上也不能当成运行器已死。
    /// 真退出后心跳会停，超过 3 个采样周期再收尾。
    /// </summary>
    private static bool HasFreshHeartbeat(DeviceTestInferenceInput input, int intervalSeconds)
    {
        var known = (input.DeviceConnected && input.DeviceUptimeMs is not null && input.HeartbeatUptimeMs is not null)
            || (input.HeartbeatEpochSeconds is not null && input.NowEpochSeconds is not null);
        return known && !IsStale(input, intervalSeconds);
    }

    public static bool IsStale(DeviceTestInferenceInput input, int intervalSeconds)
    {
        var limitMs = (long)intervalSeconds * 3 * 1000;
        if (input.DeviceConnected && input.DeviceUptimeMs is { } now && input.HeartbeatUptimeMs is { } beat)
        {
            return now - beat > limitMs;
        }

        if (input.HeartbeatEpochSeconds is { } epoch && input.NowEpochSeconds is { } wall)
        {
            return (wall - epoch) * 1000 > limitMs;
        }

        return false;
    }

    private static DeviceTestInference Terminal(DeviceTestInferenceInput input)
    {
        var (kind, title) = input.Status switch
        {
            DeviceTestStatus.Stopped => (DeviceTestInferenceKind.Stopped, Loc.T("已停止")),
            DeviceTestStatus.GuardStopped => (DeviceTestInferenceKind.GuardStopped, Loc.T("保护停止")),
            _ => (DeviceTestInferenceKind.Completed, Loc.T("已完成")),
        };
        var detail = input.Status switch
        {
            DeviceTestStatus.GuardStopped when !string.IsNullOrWhiteSpace(input.GuardReason) => input.GuardReason!,
            DeviceTestStatus.Stopped when !string.IsNullOrWhiteSpace(input.ExitReason) => input.ExitReason!,
            DeviceTestStatus.Completed => Loc.T("测试已经结束，设置应已恢复。"),
            _ => input.ExitReason ?? string.Empty,
        };
        return new DeviceTestInference(kind, title, detail, PullAll: true, RestoreSettings: false, Notify: true);
    }

    private static DeviceTestInference Rebooted(DeviceTestInferenceInput input)
    {
        var minute = input.ElapsedMs / 60_000;
        var title = minute <= 0
            ? Loc.T("设备中途重启，不到 1 分钟就中断")
            : Loc.F($"设备中途重启，约第 {minute} 分钟中断");
        var detail = string.IsNullOrWhiteSpace(input.BootReason)
            ? Loc.T("启动前后的 boot_id 不一致。设置会由电脑端补做恢复。")
            : Loc.F($"启动原因：{input.BootReason}。设置会由电脑端补做恢复。");
        return new DeviceTestInference(
            DeviceTestInferenceKind.Rebooted,
            title,
            detail,
            PullAll: true,
            RestoreSettings: true,
            Notify: true);
    }

    private static bool IsInProgress(DeviceTestStatus status) => status is
        DeviceTestStatus.Unknown or
        DeviceTestStatus.Starting or
        DeviceTestStatus.Running or
        DeviceTestStatus.Finishing;

    private static string FormatHeartbeatAge(DeviceTestInferenceInput input)
    {
        if (input.HeartbeatEpochSeconds is not { } epoch || input.NowEpochSeconds is not { } now)
        {
            return Loc.T("时间未知");
        }

        var seconds = Math.Max(0, now - epoch);
        if (seconds < 60)
        {
            return Loc.F($"{seconds} 秒");
        }

        var minutes = seconds / 60;
        if (minutes < 60)
        {
            return Loc.F($"{minutes} 分钟");
        }

        return Loc.F($"{minutes / 60} 小时");
    }
}
