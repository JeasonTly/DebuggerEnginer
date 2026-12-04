using CommunityToolkit.Mvvm.ComponentModel;
using TestEngineer.Core.Models;

namespace TestEngineer.Desktop.ViewModels;

/// <summary>输入设备列表行：在只读 <see cref="InputDeviceEntry"/> 上叠加「是否纳入监听」勾选状态。</summary>
public sealed partial class InputDeviceListenItem : LocalizedObservableObject
{
    public InputDeviceListenItem(InputDeviceEntry device, bool isSelected = false)
    {
        Device = device;
        _isSelected = isSelected;
    }

    public InputDeviceEntry Device { get; }

    [ObservableProperty] private bool _isSelected;

    public string KindLabel => Device.KindLabel;
    public string EventPath => Device.EventPath;
    public string Name => Device.Name;
    public string AxisSummary => Device.AxisSummary;
    public string ClassificationReason => Device.ClassificationReason;
    public InputDeviceKind Kind => Device.Kind;
}
