using TestEngineer.Core.Abstractions;

namespace TestEngineer.Adb;

/// <summary>交互式挂起命令预检结果。</summary>
public sealed record InteractiveCheckResult(bool IsBlocked, string? Reason = null);

/// <summary>
/// 设备端 POSIX <c>/system/bin/sh</c> 命令封装与安全转义辅助。
/// 驱动终端默认处于 Device Shell 直通模式，允许管道 <c>|</c>、重定向 <c>&gt;</c> 与分号复合语句，
/// 但拦截纯交互式 shell/编辑器以免无 stdin 挂死。
/// </summary>
public static class DeviceShellHelper
{
    private static readonly HashSet<string> PureInteractiveCommands = new(StringComparer.Ordinal)
    {
        "sh", "/system/bin/sh", "mksh", "bash", "ash", "su",
        "vi", "vim", "nano", "less", "more",
    };

    /// <summary>
    /// 构造传给 <c>adb -s &lt;serial&gt; shell ...</c> 的参数列表。
    /// 使用 <c>sh -c '...'</c> 包裹整行脚本，保证多语句、管道和重定向在同一子 shell 中执行。
    /// </summary>
    public static IReadOnlyList<string> BuildShellArguments(string rawScript, bool forceCLocale = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawScript);
        var script = rawScript.Replace("\r\n", "\n", StringComparison.Ordinal);
        var body = forceCLocale ? "export LC_ALL=C\n" + script : script;
        return ["shell", "sh -c " + ShellQuote.Quote(body)];
    }

    /// <summary>检查用户输入是否为无参数纯交互命令（如裸 <c>su</c>、<c>sh</c>、<c>vi</c> 或不带 <c>-n</c> 的 <c>top</c>）。</summary>
    public static InteractiveCheckResult CheckInteractive(string? rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return new InteractiveCheckResult(true, Loc.T("请输入设备端 shell 命令。"));
        }

        var trimmed = rawLine.Trim();
        // 提取首个命令词（跳开前导环境变量如 FOO=1）
        var parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var index = 0;
        while (index < parts.Length && parts[index].Contains('=', StringComparison.Ordinal) && !parts[index].StartsWith('-'))
        {
            index++;
        }

        if (index >= parts.Length)
        {
            return new InteractiveCheckResult(false);
        }

        var head = parts[index];
        // 若是 su -c "..."，属于非交互单次提权命令，允许执行
        if (head == "su")
        {
            if (parts.Skip(index + 1).Any(p => p is "-c" or "--command"))
            {
                return new InteractiveCheckResult(false);
            }

            return new InteractiveCheckResult(
                true,
                Loc.T("不支持交互式 su 会话。请使用顶部「adb root」，或改写为单次命令：su 0 sh -c '...' / su -c '...'。"));
        }

        if (PureInteractiveCommands.Contains(head) && index == parts.Length - 1)
        {
            return new InteractiveCheckResult(
                true,
                Loc.F($"不支持纯交互式命令「{head}」（标准输入已关闭）。请直接输入具体命令。"));
        }

        if (head is "vi" or "vim" or "nano")
        {
            return new InteractiveCheckResult(
                true,
                Loc.F($"终端不支持全屏交互编辑器「{head}」。请使用 cat / sed / echo 重定向。"));
        }

        return new InteractiveCheckResult(false);
    }
}
