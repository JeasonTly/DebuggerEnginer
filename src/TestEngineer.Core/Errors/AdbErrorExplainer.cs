using TestEngineer.Core.Localization;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Errors;

public enum AdbErrorKind
{
    None,
    Unknown,
    Timeout,
    Cancelled,
    NoDevice,
    Unauthorized,
    Offline,
    PermissionDenied,
    ReadOnlyFileSystem,
    InstallIncompatibleSignature,
    InstallInsufficientStorage,
    InstallVersionDowngrade,
    InstallInvalidApk,
    AdbNotFound,
}

/// <summary>adb 错误的人话解释：类别、摘要、处理建议，以及是否默认展开原始输出。</summary>
public sealed record AdbErrorExplanation(AdbErrorKind Kind, string Summary, string Hint, bool ShowRawByDefault);

/// <summary>把 adb 命令的原始失败输出翻译成用户能看懂的摘要与建议。</summary>
public static class AdbErrorExplainer
{
    private static readonly Rule[] Rules =
    [
        new(AdbErrorKind.InstallIncompatibleSignature,
            ["INSTALL_FAILED_UPDATE_INCOMPATIBLE", "INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES"],
            "签名与已安装版本不一致",
            "可以先卸载旧版本再安装（会清除该应用数据）。"),
        new(AdbErrorKind.InstallInsufficientStorage,
            ["INSTALL_FAILED_INSUFFICIENT_STORAGE"],
            "设备存储空间不足",
            "清理设备存储后重试。"),
        new(AdbErrorKind.InstallVersionDowngrade,
            ["INSTALL_FAILED_VERSION_DOWNGRADE"],
            "不能安装更低的版本",
            "先卸载当前版本，或使用 adb install -d 允许降级（仅可调试构建）。"),
        new(AdbErrorKind.InstallInvalidApk,
            ["INSTALL_PARSE_FAILED", "INSTALL_FAILED_INVALID_APK"],
            "APK 文件无效或已损坏",
            "确认 APK 完整、与设备 CPU 架构匹配后重试。"),
        new(AdbErrorKind.NoDevice,
            ["no devices/emulators found", "device not found"],
            "找不到设备",
            "设备可能已断开。检查 USB 连接后刷新设备列表。",
            ["device '", "' not found"]),
        new(AdbErrorKind.Unauthorized,
            ["unauthorized"],
            "设备未授权 USB 调试",
            "在手机上允许本机的 USB 调试授权后重试。"),
        new(AdbErrorKind.Offline,
            ["device offline", "error: closed"],
            "设备已离线",
            "重新插拔 USB 或重启 adb 服务后重试。"),
        new(AdbErrorKind.ReadOnlyFileSystem,
            ["read-only file system"],
            "目标分区是只读的",
            "需要 root 并 remount 后才能写入。"),
        new(AdbErrorKind.PermissionDenied,
            ["permission denied", "operation not permitted"],
            "没有权限",
            "该操作可能需要 root 权限。"),
        new(AdbErrorKind.AdbNotFound,
            ["adb: not found", "'adb' is not recognized", "cannot find adb"],
            "找不到 adb",
            "在设置里指定 adb 路径，或使用随包版本。"),
    ];

    public static AdbErrorExplanation Explain(AdbCommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return Explain(result.CombinedOutput, result.ExitCode, result.TimedOut, result.Cancelled);
    }

    public static AdbErrorExplanation Explain(string? output, int exitCode = -1, bool timedOut = false, bool cancelled = false)
    {
        if (timedOut)
        {
            return new AdbErrorExplanation(
                AdbErrorKind.Timeout,
                Loc.T("命令执行超时"),
                Loc.T("设备可能无响应或命令耗时过长。可以重试，或检查设备是否卡住。"),
                false);
        }

        if (cancelled)
        {
            return new AdbErrorExplanation(
                AdbErrorKind.Cancelled,
                Loc.T("命令已取消"),
                Loc.T("操作被手动取消，没有继续执行。"),
                false);
        }

        var text = output ?? string.Empty;
        foreach (var rule in Rules)
        {
            if (rule.IsMatch(text))
            {
                return new AdbErrorExplanation(rule.Kind, Loc.T(rule.Summary), Loc.T(rule.Hint), false);
            }
        }

        if (exitCode == 0)
        {
            return new AdbErrorExplanation(AdbErrorKind.None, string.Empty, string.Empty, false);
        }

        return new AdbErrorExplanation(
            AdbErrorKind.Unknown,
            Loc.T("命令执行失败"),
            Loc.F($"退出码 {exitCode}。请查看原始输出。"),
            true);
    }

    private sealed record Rule(
        AdbErrorKind Kind,
        string[] AnyOf,
        string Summary,
        string Hint,
        string[]? AllOf = null)
    {
        public bool IsMatch(string text)
        {
            foreach (var pattern in AnyOf)
            {
                if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (AllOf is { Length: > 0 })
            {
                foreach (var pattern in AllOf)
                {
                    if (!text.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                return true;
            }

            return false;
        }
    }
}
