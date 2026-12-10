using System.Windows;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.Views;

public partial class ConfirmDangerWindow : Window
{
    private const int MaxListedItems = 5;
    private readonly string? _targetSerial;
    private readonly Func<string?> _currentSerial;

    internal ConfirmDangerWindow(DangerRequest request, DeviceIdentity? device, Func<string?> currentSerial)
    {
        ArgumentNullException.ThrowIfNull(request);
        InitializeComponent();
        _targetSerial = device?.Serial;
        _currentSerial = currentSerial;

        var heading = device is null ? request.Action : Loc.F($"在 {device.FullLabel} 上{request.Action}");
        Title = request.Action;
        HeadingText.Text = heading;
        DeviceBadge.Identity = device;
        BodyText.Text = request.Body ?? string.Empty;
        BodyText.Visibility = string.IsNullOrWhiteSpace(request.Body) ? Visibility.Collapsed : Visibility.Visible;
        if (request.Option is { } option)
        {
            OptionCheck.Content = option.Label;
            OptionCheck.IsChecked = option.IsChecked;
            OptionCheck.Visibility = Visibility.Visible;
            OptionCheck.Checked += (_, _) => option.IsChecked = true;
            OptionCheck.Unchecked += (_, _) => option.IsChecked = false;
        }

        var items = request.Items ?? [];
        ItemsList.ItemsSource = items.Take(MaxListedItems).ToList();
        ItemsList.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (items.Count > MaxListedItems)
        {
            MoreText.Text = Loc.F($"另外 {items.Count - MaxListedItems} 项");
            MoreText.Visibility = Visibility.Visible;
        }

        CommandText.Text = request.Command ?? string.Empty;
        CommandBorder.Visibility = string.IsNullOrWhiteSpace(request.Command) ? Visibility.Collapsed : Visibility.Visible;

        CancelButton.Content = Loc.T("取消");
        ConfirmButton.Content = string.IsNullOrWhiteSpace(request.ConfirmLabel) ? request.Action : request.ConfirmLabel;
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        // 打开确认窗后若切换了设备，拦下而不是在新设备上执行。
        if (_targetSerial is not null && !string.Equals(_currentSerial(), _targetSerial, StringComparison.Ordinal))
        {
            DeviceChangedText.Text = Loc.T("当前设备已切换，为避免误操作没有执行。请关闭后重新发起。");
            DeviceChangedText.Visibility = Visibility.Visible;
            ConfirmButton.IsEnabled = false;
            return;
        }

        DialogResult = true;
    }
}
