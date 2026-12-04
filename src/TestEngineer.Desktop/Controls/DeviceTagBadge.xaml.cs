using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.Controls;

/// <summary>设备标识徽标。<see cref="Identity"/> 为空时整体折叠。</summary>
public partial class DeviceTagBadge : UserControl
{
    public static readonly DependencyProperty IdentityProperty =
        DependencyProperty.Register(nameof(Identity), typeof(DeviceIdentity), typeof(DeviceTagBadge),
            new PropertyMetadata(null, (d, _) => ((DeviceTagBadge)d).Sync()));

    public static readonly DependencyProperty LabelModeProperty =
        DependencyProperty.Register(nameof(LabelMode), typeof(DeviceTagLabelMode), typeof(DeviceTagBadge),
            new PropertyMetadata(DeviceTagLabelMode.Full, (d, _) => ((DeviceTagBadge)d).Sync()));

    public DeviceTagBadge()
    {
        InitializeComponent();
        Sync();
    }

    public DeviceIdentity? Identity
    {
        get => (DeviceIdentity?)GetValue(IdentityProperty);
        set => SetValue(IdentityProperty, value);
    }

    public DeviceTagLabelMode LabelMode
    {
        get => (DeviceTagLabelMode)GetValue(LabelModeProperty);
        set => SetValue(LabelModeProperty, value);
    }

    private void Sync()
    {
        var identity = Identity;
        Visibility = identity is null ? Visibility.Collapsed : Visibility.Visible;
        if (identity is null)
        {
            LabelText.Text = string.Empty;
            return;
        }

        LabelText.Text = LabelMode switch
        {
            DeviceTagLabelMode.Full => identity.FullLabel,
            DeviceTagLabelMode.Short => identity.ShortLabel,
            _ => string.Empty,
        };
        LabelText.Visibility = LabelMode == DeviceTagLabelMode.None ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, identity.FullLabel);
    }
}

public enum DeviceTagLabelMode
{
    Full,
    Short,
    None,
}
