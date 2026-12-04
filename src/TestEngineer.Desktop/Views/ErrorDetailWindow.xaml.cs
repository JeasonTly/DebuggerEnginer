using System.Text;
using System.Windows;
using TestEngineer.Core.Errors;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.Views;

public partial class ErrorDetailWindow : Window
{
    private readonly string _copyText;

    internal ErrorDetailWindow(string title, AdbErrorExplanation explanation, string rawDetail, DeviceIdentity? device)
    {
        ArgumentNullException.ThrowIfNull(explanation);
        InitializeComponent();
        Title = title;
        HeadingText.Text = title;
        DeviceBadge.Identity = device;
        SummaryText.Text = explanation.Summary;
        HintText.Text = explanation.Hint;
        HintText.Visibility = string.IsNullOrWhiteSpace(explanation.Hint) ? Visibility.Collapsed : Visibility.Visible;

        RawText.Text = rawDetail;
        RawExpander.Header = Loc.T("原始输出");
        RawExpander.IsExpanded = explanation.ShowRawByDefault;
        RawExpander.Visibility = string.IsNullOrWhiteSpace(rawDetail) ? Visibility.Collapsed : Visibility.Visible;

        CopyButton.Content = Loc.T("复制详情");
        CloseButton.Content = Loc.T("关闭");

        var copy = new StringBuilder();
        copy.AppendLine(title);
        if (device is not null)
        {
            copy.AppendLine(Loc.F($"设备：{device.Model}  序列号：{device.Serial}"));
        }

        copy.AppendLine(explanation.Summary);
        if (!string.IsNullOrWhiteSpace(explanation.Hint))
        {
            copy.AppendLine(explanation.Hint);
        }

        if (!string.IsNullOrWhiteSpace(rawDetail))
        {
            copy.AppendLine();
            copy.Append(rawDetail);
        }

        _copyText = copy.ToString();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e) => ShellReveal.Copy(_copyText);

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
