using System.Windows;
using TestEngineer.Adb;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Services;
using TestEngineer.Desktop.Views;
using TestEngineer.Infrastructure.Paths;

namespace TestEngineer.Desktop.ViewModels;

public sealed partial class DebugPageViewModel
{
    private bool _bootloaderRunning;
    private readonly IAppSettings _bootloaderSettings;

    private async Task RunBootloaderAsync(DebugCommandDefinition cmd)
    {
        if (_bootloaderRunning)
        {
            ModalSession.Alert(Loc.T("已有解锁或上锁任务正在执行，请先等待完成。"), Loc.T(cmd.Title), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _bootloaderRunning = true;
        ActiveRun? run = null;
        System.IO.StreamWriter? log = null;
        string? logPath = null;
        var logGate = new object();
        try
        {
            var device = _devices.Current;
            var reboot = device?.IsOnline == true;
            var serial = reboot ? device!.Serial : "";
            if (BootloaderService.FindFastboot(cmd.Kind!.StartsWith("sprd-", StringComparison.Ordinal)) is null)
            {
                ShowResult(Loc.T(cmd.Title), Loc.T("随包 fastboot 工具缺失，请重新解压完整安装包。"));
                return;
            }
            var target = reboot ? serial : Loc.T("当前唯一连接的 fastboot 设备");
            var history = _bootloaderSettings.Current.SprdPemHistory ?? [];
            var dialog = new BootloaderWindow(cmd, history, target);
            if (ModalSession.Show(dialog) != true) return;
            if (cmd.Kind == "sprd-unlock")
            {
                var pemPath = System.IO.Path.GetFullPath(dialog.PemPath);
                _bootloaderSettings.Current.SprdPemHistory = new[] { pemPath }.Concat(history)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
                _bootloaderSettings.Save();
            }
            run = BeginTask(Loc.T(cmd.Title), indeterminate: true);
            run.HoldDetail = true;
            run.PersistentDetail = true;
            run.Detail = cmd.Kind switch
            {
                "sprd-unlock" => Loc.T("展讯：命令下发后按音量－确认，音量＋取消。"),
                "mtk-unlock" => Loc.T("MTK：命令下发后按音量＋确认。"),
                "qcom-unlock" or "qcom-lock" => Loc.T("高通：音量＋/－选择，电源键确认；确认后设备自行重启。"),
                _ => Loc.T("上锁：按设备屏幕提示操作。"),
            };
            TaskDetail = run.Detail;
            var capture = new Capture { Run = run };
            var logDirectory = AppPaths.Resolve().LogsDirectory;
            System.IO.Directory.CreateDirectory(logDirectory);
            logPath = System.IO.Path.Combine(logDirectory, $"bootloader-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
            log = new System.IO.StreamWriter(logPath, append: false, System.Text.Encoding.UTF8) { AutoFlush = true };
            void Output(string line)
            {
                lock (logGate)
                {
                    log.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {line}");
                    AppendCaptured(capture, line);
                }
            }
            Output(Loc.T(cmd.Title));
            Output(Loc.T("运行日志：") + logPath);
            if (reboot)
            {
                var adbSerial = serial;
                serial = await _debug.ResolveFastbootSerialAsync(adbSerial, run.Cts.Token);
                Output($"ADB serial={adbSerial}; fastboot serial={serial}");
                var result = await _debug.RunAsync(adbSerial, "reboot-bootloader-direct", onOutput: Output, cancellationToken: run.Cts.Token);
                if (!result.Succeeded) { Output(result.FailureMessage); ShowResult(Loc.T(cmd.Title), capture.Buffer.ToString()); return; }
                Output(Loc.T("正在等待设备进入 fastboot…"));
            }
            var outcome = await _debug.RunAsync(serial, cmd.Id,
                new Dictionary<string, string> { ["pem"] = dialog.PemPath,
                    ["wait-for-device"] = reboot ? "true" : "false" }, Output, run.Cts.Token);
            Status = outcome.Succeeded
                ? cmd.Kind is "qcom-unlock" or "qcom-lock"
                    ? Loc.T("高通：命令已完成，请核对设备确认结果；确认后设备会自行重启。")
                    : cmd.Kind.EndsWith("-unlock", StringComparison.Ordinal)
                    ? Loc.T("解锁已完成，已发送重启指令，请等待系统启动。")
                    : Loc.T("上锁已完成，已发送重启指令，请等待系统启动。")
                : Loc.T("失败：") + outcome.FailureMessage;
            Output(Status);
            ShowResult(Loc.T(cmd.Title), capture.Buffer.ToString());
        }
        catch (OperationCanceledException)
        {
            Status = Loc.T("PC 端等待已停止，请检查设备当前状态。");
            log?.WriteLine(Status);
        }
        catch (Exception ex)
        {
            Status = Loc.T("操作失败：") + ex.Message;
            log?.WriteLine(Status);
            ShowResult(Loc.T(cmd.Title), Status + (logPath is null ? "" : Environment.NewLine + Loc.T("运行日志：") + logPath));
        }
        finally
        {
            log?.Dispose();
            if (run is not null) EndTask(run);
            _bootloaderRunning = false;
        }
    }
}
