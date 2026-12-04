using System.Globalization;
using System.Text;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Errors;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Views;

namespace TestEngineer.Desktop.Services;

/// <summary>失败且需要用户知道原因时的错误窗：结论 + 建议 + 可展开的原始输出。</summary>
internal static class ErrorDialog
{
    private static IDeviceContext? _devices;
    private static DeviceIdentityService? _identities;

    public static void Initialize(IDeviceContext devices, DeviceIdentityService identities)
    {
        _devices = devices;
        _identities = identities;
    }

    /// <summary>展示一次 adb 命令失败。<paramref name="title"/> 写失败的动作，如「安装失败」。</summary>
    public static void Show(string title, AdbCommandResult result, string? command = null, string? serial = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var explanation = AdbErrorExplainer.Explain(result);
        if (explanation.Kind == AdbErrorKind.None)
        {
            explanation = explanation with { Kind = AdbErrorKind.Unknown, Summary = Loc.T("命令执行失败") };
        }

        var raw = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(command))
        {
            raw.AppendLine("$ " + command);
        }

        raw.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"exit={result.ExitCode}  duration={result.Duration.TotalSeconds:0.0}s{(result.TimedOut ? "  timeout" : string.Empty)}{(result.Cancelled ? "  cancelled" : string.Empty)}"));
        raw.Append(result.CombinedOutput.TrimEnd());
        Open(title, explanation, raw.ToString(), serial);
    }

    /// <summary>展示一段失败文本（异常消息、流命令的错误尾部等）。</summary>
    public static void Show(string title, string message, string? command = null, string? serial = null)
    {
        var explanation = AdbErrorExplainer.Explain(message);
        if (explanation.Kind is AdbErrorKind.None or AdbErrorKind.Unknown)
        {
            // 匹配不到已知类别时，失败文本本身就是最好的结论。
            explanation = new AdbErrorExplanation(AdbErrorKind.Unknown, message.Trim(), string.Empty, false);
        }

        var raw = string.IsNullOrWhiteSpace(command) ? message : "$ " + command + Environment.NewLine + message;
        Open(title, explanation, raw.TrimEnd(), serial);
    }

    private static void Open(string title, AdbErrorExplanation explanation, string raw, string? serial)
    {
        serial = string.IsNullOrWhiteSpace(serial) ? _devices?.Current?.Serial : serial;
        DeviceIdentity? identity = null;
        if (!string.IsNullOrWhiteSpace(serial) && _identities is not null)
        {
            var device = _devices?.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
            identity = device is null ? _identities.Get(serial) : _identities.Get(device);
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ShowWindow(title, explanation, raw, identity));
            return;
        }

        ShowWindow(title, explanation, raw, identity);
    }

    private static void ShowWindow(string title, AdbErrorExplanation explanation, string raw, DeviceIdentity? identity)
    {
        // 主窗口还没显示时不能做 Owner，退回系统消息框。
        if (System.Windows.Application.Current?.MainWindow is not { IsLoaded: true })
        {
            ModalSession.Alert(
                explanation.Summary + Environment.NewLine + explanation.Hint + Environment.NewLine + Environment.NewLine + raw,
                title,
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        ModalSession.Show(new ErrorDetailWindow(title, explanation, raw, identity));
    }
}
