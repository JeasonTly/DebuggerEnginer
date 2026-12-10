using TestEngineer.Core.Abstractions;
using TestEngineer.Desktop.Views;

namespace TestEngineer.Desktop.Services;

/// <summary>
/// 一次危险操作确认。<paramref name="Action"/> 是动作动词（如「卸载」），同时作为主按钮文字；
/// <paramref name="Serial"/> 为空时取当前设备。
/// </summary>
public sealed class DangerOption
{
    public DangerOption(string label) => Label = label;

    public string Label { get; }

    public bool IsChecked { get; set; }
}

public sealed record DangerRequest(
    string Action,
    string? Body = null,
    string? Command = null,
    IReadOnlyList<string>? Items = null,
    string? Serial = null,
    string? ConfirmLabel = null,
    DangerOption? Option = null);

/// <summary>危险操作（卸载、删除、重启、刷写、写寄存器…）的统一确认入口。</summary>
internal static class DangerConfirm
{
    private static IDeviceContext? _devices;
    private static DeviceIdentityService? _identities;

    public static void Initialize(IDeviceContext devices, DeviceIdentityService identities)
    {
        _devices = devices;
        _identities = identities;
    }

    /// <summary>弹出确认窗；用户点了主按钮且目标设备未变时返回 true。</summary>
    public static bool Ask(DangerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var serial = string.IsNullOrWhiteSpace(request.Serial) ? _devices?.Current?.Serial : request.Serial;
        DeviceIdentity? identity = null;
        if (!string.IsNullOrWhiteSpace(serial) && _identities is not null)
        {
            var device = _devices?.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
            identity = device is null ? _identities.Get(serial) : _identities.Get(device);
        }

        var window = new ConfirmDangerWindow(request, identity, () => _devices?.Current?.Serial);
        return ModalSession.Show(window) == true;
    }
}
