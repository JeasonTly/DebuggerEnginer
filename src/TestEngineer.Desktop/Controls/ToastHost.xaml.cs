using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.Controls;

/// <summary>提示条容器。DataContext 为 <see cref="Notifier"/>。</summary>
public partial class ToastHost : UserControl
{
    public ToastHost()
    {
        InitializeComponent();
    }

    private void OnCardMouseEnter(object sender, MouseEventArgs e) => Hold(sender, true);

    private void OnCardMouseLeave(object sender, MouseEventArgs e) => Hold(sender, false);

    private void Hold(object sender, bool hold)
    {
        if (DataContext is Notifier notifier && sender is FrameworkElement { DataContext: ToastItem item })
        {
            notifier.Hold(item, hold);
        }
    }

    private void OnCloseButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button button)
        {
            var label = Loc.T("关闭");
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
        }
    }
}
