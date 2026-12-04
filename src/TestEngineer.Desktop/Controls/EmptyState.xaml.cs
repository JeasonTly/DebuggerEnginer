using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using TestEngineer.Core.Localization;

namespace TestEngineer.Desktop.Controls;

/// <summary>空状态的几种常见原因，决定默认文案与图标。</summary>
public enum EmptyStateKind
{
    NoAdb,
    NoDevice,
    Unauthorized,
    Offline,
    NeedsRoot,
}

/// <summary>统一空状态：说明为什么没有内容，以及下一步该做什么。</summary>
public partial class EmptyState : UserControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(EmptyStateKind), typeof(EmptyState),
        new PropertyMetadata(EmptyStateKind.NoDevice, (d, _) => ((EmptyState)d).Apply()));

    public static readonly DependencyProperty ActionCommandProperty = DependencyProperty.Register(
        nameof(ActionCommand), typeof(ICommand), typeof(EmptyState),
        new PropertyMetadata(null, (d, _) => ((EmptyState)d).Apply()));

    public EmptyState()
    {
        InitializeComponent();
        Apply();
    }

    public EmptyStateKind Kind
    {
        get => (EmptyStateKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    /// <summary>可选的下一步按钮（如「刷新设备」）；为空则不显示。</summary>
    public ICommand? ActionCommand
    {
        get => (ICommand?)GetValue(ActionCommandProperty);
        set => SetValue(ActionCommandProperty, value);
    }

    private void Apply()
    {
        if (GlyphHost is null)
        {
            return;
        }

        var (icon, title, hint, action) = Kind switch
        {
            EmptyStateKind.NoAdb => ("Icon.Status.Error", Loc.T("找不到 adb"), Loc.T("请在设置中指定 adb 路径，或把 platform-tools 加入 PATH。"), Loc.T("重新检测")),
            EmptyStateKind.Unauthorized => ("Icon.Status.Warning", Loc.T("设备尚未授权"), Loc.T("请在手机上点「允许 USB 调试」，然后刷新。"), Loc.T("刷新设备")),
            EmptyStateKind.Offline => ("Icon.Status.Warning", Loc.T("设备已离线"), Loc.T("重新插拔数据线，或在设备上重启 USB 调试。"), Loc.T("刷新设备")),
            EmptyStateKind.NeedsRoot => ("Icon.Status.Info", Loc.T("此功能需要 root"), Loc.T("当前设备没有 root 权限，可以先尝试 adb root，或换用 userdebug 版本。"), string.Empty),
            _ => ("Icon.Status.Info", Loc.T("未连接设备"), Loc.T("用数据线连接手机并开启 USB 调试，设备会自动出现。"), Loc.T("刷新设备")),
        };

        GlyphHost.Content = TryFindResource(icon);
        TitleText.Text = title;
        HintText.Text = hint;
        ActionButton.Content = action;
        ActionButton.Command = ActionCommand;
        ActionButton.Visibility = ActionCommand is not null && action.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, title);
    }
}
