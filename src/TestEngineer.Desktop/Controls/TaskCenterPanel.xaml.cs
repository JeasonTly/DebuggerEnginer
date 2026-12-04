using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TestEngineer.Desktop.Controls;

/// <summary>任务中心面板。DataContext 为 <see cref="Services.TaskCenter"/>。</summary>
public partial class TaskCenterPanel : UserControl
{
    public TaskCenterPanel()
    {
        InitializeComponent();
        HeaderText.Text = Loc.T("任务");
        ClearButton.Content = Loc.T("清除记录");
        ActiveLabel.Text = Loc.T("进行中");
        RecentLabel.Text = Loc.T("最近");
        EmptyText.Text = Loc.T("暂无任务");
    }

    private void OnRowButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        var label = (button.Tag as string) switch
        {
            "cancel" => Loc.T("取消任务"),
            "open" => Loc.T("打开所在位置"),
            "copy" => Loc.T("复制错误信息"),
            _ => null,
        };
        if (label is not null)
        {
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
        }
    }
}
