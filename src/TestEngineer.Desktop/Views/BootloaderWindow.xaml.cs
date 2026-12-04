using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using Microsoft.Win32;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.Views;

public partial class BootloaderWindow : Window
{
    private readonly string _kind;
    public string PemPath => PemInput.Text.Trim().Trim('"');

    public BootloaderWindow(DebugCommandDefinition command, IReadOnlyList<string> history, string target)
    {
        InitializeComponent();
        Title = Heading.Text = Loc.T(command.Title);
        _kind = command.Kind!;
        PemInput.ItemsSource = history;
        PemInput.Text = history.FirstOrDefault() ?? "";
        PemPanel.Visibility = _kind == "sprd-unlock" ? Visibility.Visible : Visibility.Collapsed;
        PemLabel.Content = Loc.T("机型 PEM 私钥（可从历史记录选择）");
        AutomationProperties.SetName(PemInput, Loc.T("机型 PEM 私钥路径"));
        BrowseButton.Content = Loc.T("浏览…");
        AutomationProperties.SetName(BrowseButton, Loc.T("选择机型 PEM 私钥"));
        CancelButton.Content = Loc.T("取消");
        ContinueButton.Content = _kind.EndsWith("-unlock", StringComparison.Ordinal) ? Loc.T("解锁") : Loc.T("上锁");
        TargetText.Text = Loc.F($"目标设备：{target}");
        WarningText.Text = Loc.T("状态变化会擦除用户数据，请先备份。上锁后会验证系统签名，不匹配的系统可能无法启动。");
        if (_kind == "sprd-unlock") WarningText.Text += Loc.T("PEM 只在本机用于签名，历史记录仅保存文件路径。");
        Instructions.Text = _kind switch
        {
            "sprd-unlock" => Loc.T("自动使用随包展讯工具读取 token、生成证书并解锁。请选择对应机型的 PEM；命令下发后按音量－确认，音量＋取消。"),
            "mtk-unlock" => Loc.T("自动使用 Android SDK fastboot 解锁，无需 PEM。请先开启 OEM 解锁；命令下发后按音量＋确认，并以设备屏幕提示为准。"),
            "qcom-unlock" or "qcom-lock" => Loc.T("使用 Android SDK fastboot，无需 PEM。命令下发后用音量＋/－选择是否确认解锁或上锁，再按电源键确认；确认后设备会自行重启。"),
            _ => Loc.T("自动使用对应平台的 fastboot 上锁。上锁将启用启动验证，确认方式以设备屏幕提示为准。"),
        };
        Loaded += (_, _) => { if (_kind == "sprd-unlock") PemInput.Focus(); else CancelButton.Focus(); };
    }

    private void BrowsePem_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "PEM (*.pem)|*.pem", CheckFileExists = true };
        if (ModalSession.Show(picker) == true) PemInput.Text = picker.FileName;
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        if (_kind == "sprd-unlock")
        {
            try
            {
                using var key = RSA.Create();
                key.ImportFromPem(File.ReadAllText(PemPath));
                key.ExportParameters(true);
                if (key.KeySize != 4096) throw new CryptographicException(Loc.T("需要 RSA 4096 位私钥。"));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or CryptographicException or UnauthorizedAccessException)
            { ErrorText.Text = Loc.T("无法读取机型 RSA PEM 私钥，请重新选择。") + ex.Message; PemInput.Focus(); return; }
        }
        DialogResult = true;
    }
}
