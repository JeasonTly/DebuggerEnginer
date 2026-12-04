using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TestEngineer.Desktop.ViewModels;

namespace TestEngineer.Desktop.Views;

public partial class DeveloperPage : UserControl
{
    private const double HubTileWidth = 280;
    private const double HubTileHeight = 136;
    private const double HubTileGap = 12;

    public DeveloperPage()
    {
        InitializeComponent();
    }

    private void OnHubGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Panel host || host.ActualWidth <= 1)
        {
            return;
        }

        var available = host.ActualWidth;
        var width = available < HubTileWidth + HubTileGap
            ? Math.Max(180, available - HubTileGap)
            : HubTileWidth;

        foreach (var child in host.Children)
        {
            if (child is not Button button)
            {
                continue;
            }

            if (double.IsNaN(button.Width) || Math.Abs(button.Width - width) > 0.5)
            {
                button.Width = width;
            }

            if (double.IsNaN(button.Height) || Math.Abs(button.Height - HubTileHeight) > 0.5)
            {
                button.Height = HubTileHeight;
            }
        }
    }

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnPresetDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not DeveloperPageViewModel vm)
        {
            return;
        }

        var apk = FirstApk(ReadFiles(e));
        if (apk is null)
        {
            vm.PresetStatus = Loc.T("请拖入 APK 文件");
            e.Handled = true;
            return;
        }

        vm.ApplyPresetApkPath(apk);
        e.Handled = true;
    }

    private async void OnAnalyzeDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not DeveloperPageViewModel vm)
        {
            return;
        }

        var apk = FirstApk(ReadFiles(e));
        if (apk is null)
        {
            vm.AnalyzeStatus = Loc.T("请拖入 APK 文件");
            e.Handled = true;
            return;
        }

        await vm.ApplyAnalyzeApkAsync(apk);
        e.Handled = true;
    }

    private void OnSignDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not DeveloperPageViewModel vm)
        {
            return;
        }

        var files = ReadFiles(e);
        if (files.Length == 0)
        {
            e.Handled = true;
            return;
        }

        var box = FindTextBox(e.OriginalSource as DependencyObject);
        if (box == SignApkBox)
        {
            var apk = FirstApk(files);
            if (apk is null)
            {
                vm.SignStatus = Loc.T("请把 APK 拖到这里");
            }
            else
            {
                vm.ApplySignApkPath(apk);
            }
        }
        else if (box == SignKeystoreBox)
        {
            var keystore = FirstKeystore(files) ?? FirstNonApk(files);
            if (keystore is null)
            {
                vm.SignStatus = Loc.T("请把签名文件拖到这里");
            }
            else
            {
                vm.ApplySignKeystorePath(keystore);
            }
        }
        else
        {
            var apk = FirstApk(files);
            var keystore = FirstKeystore(files);
            if (apk is not null)
            {
                vm.ApplySignApkPath(apk);
            }

            if (keystore is not null)
            {
                vm.ApplySignKeystorePath(keystore);
            }

            if (apk is null && keystore is null)
            {
                vm.SignStatus = Loc.T("请拖入 APK 或签名文件");
            }
        }

        e.Handled = true;
    }

    private static string[] ReadFiles(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return [];
        }

        return e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];
    }

    private static string? FirstApk(string[] files) =>
        files.FirstOrDefault(path => path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && File.Exists(path));

    private static string? FirstKeystore(string[] files) =>
        files.FirstOrDefault(path => IsKeystore(path) && File.Exists(path));

    private static string? FirstNonApk(string[] files) =>
        files.FirstOrDefault(path => File.Exists(path) && !path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase));

    private static bool IsKeystore(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".jks", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".keystore", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".p12", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".pfx", StringComparison.OrdinalIgnoreCase);
    }

    private static TextBox? FindTextBox(DependencyObject? origin)
    {
        while (origin is not null)
        {
            if (origin is TextBox box)
            {
                return box;
            }

            origin = VisualTreeHelper.GetParent(origin);
        }

        return null;
    }
}
