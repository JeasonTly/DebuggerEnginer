using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.ViewModels;

/// <summary>
/// 「驱动分析」主协调器 ViewModel（分部类前半部分：环境探测、权限控制、页签导航、跨机清理与关窗收尾门控）。
/// 6 大子模块的采集与交互逻辑位于 DriverPageViewModel.Subsystems.cs。
/// </summary>
public sealed partial class DriverPageViewModel : LocalizedObservableObject
{
    private readonly IDeviceContext _devices;
    private readonly IDriverAnalysisService _driver;
    private string? _probedSerial;

    public DriverPageViewModel(
        IDeviceContext devices,
        IDriverAnalysisService driver,
        DriverShellDrawerViewModel shellDrawer)
    {
        _devices = devices;
        _driver = driver;
        ShellDrawer = shellDrawer;

        InitializeSubsystems();
        _devices.CurrentChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(OnCurrentDeviceChanged);
        RefreshOnlineFlags();
    }

    public DriverShellDrawerViewModel ShellDrawer { get; }

    [ObservableProperty] private string _activeTab = "kernel";
    [ObservableProperty] private DriverEnvironmentInfo? _currentEnv;
    [ObservableProperty] private string _statusBanner = Loc.T("连接设备后可读取内核日志、GPIO、I²C/SPI、TP、Sensor 与 TinyALSA 状态。");
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasOnlineDevice;

    public bool IsKernelTab => ActiveTab == "kernel";
    public bool IsGpioTab => ActiveTab == "gpio";
    public bool IsBusTab => ActiveTab == "bus";
    public bool IsInputTab => ActiveTab == "input";
    public bool IsSensorTab => ActiveTab == "sensor";
    public bool IsAudioTab => ActiveTab == "audio";

    public string EnvKernelBadge => CurrentEnv?.KernelBadge ?? Loc.T("未探测内核");
    public string EnvIdentityBadge => CurrentEnv?.IdentityBadge ?? Loc.T("未知权限");
    public string EnvSeLinuxBadge => CurrentEnv is null ? "SELinux: —" : $"SELinux: {CurrentEnv.SeLinuxMode}";
    public string EnvSocBadge => string.IsNullOrWhiteSpace(CurrentEnv?.SocSummary) ? (CurrentEnv?.BoardPlatform is { Length: > 0 } p ? p : "SoC: —") : CurrentEnv!.SocSummary;
    public string EnvBootBadge => string.IsNullOrWhiteSpace(CurrentEnv?.BootId)
        ? "boot_id: —"
        : $"boot: {CurrentEnv!.BootId![..Math.Min(8, CurrentEnv.BootId.Length)]}";

    public bool CanClickAdbRoot => HasOnlineDevice && CurrentEnv is not { IsRoot: true };

    public string SeLinuxToggleLabel =>
        CurrentEnv?.SeLinuxMode.Equals("Permissive", StringComparison.OrdinalIgnoreCase) == true
            ? Loc.T("切回 Enforcing")
            : Loc.T("切为 Permissive");

    partial void OnActiveTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsKernelTab));
        OnPropertyChanged(nameof(IsGpioTab));
        OnPropertyChanged(nameof(IsBusTab));
        OnPropertyChanged(nameof(IsInputTab));
        OnPropertyChanged(nameof(IsSensorTab));
        OnPropertyChanged(nameof(IsAudioTab));
        _ = EnsureActiveTabLoadedAsync();
    }

    partial void OnCurrentEnvChanged(DriverEnvironmentInfo? value)
    {
        ShellDrawer.IsRootPrompt = value?.IsRoot == true;
        OnPropertyChanged(nameof(EnvKernelBadge));
        OnPropertyChanged(nameof(EnvIdentityBadge));
        OnPropertyChanged(nameof(EnvSeLinuxBadge));
        OnPropertyChanged(nameof(EnvSocBadge));
        OnPropertyChanged(nameof(EnvBootBadge));
        OnPropertyChanged(nameof(CanClickAdbRoot));
        OnPropertyChanged(nameof(SeLinuxToggleLabel));
    }

    partial void OnHasOnlineDeviceChanged(bool value) => OnPropertyChanged(nameof(CanClickAdbRoot));

    /// <summary>用户切入「驱动分析」页时调用：若当前在线设备尚未探测，自动执行首次只读环境探测与首屏加载。</summary>
    public async Task OnPageActivatedAsync()
    {
        RefreshOnlineFlags();
        var serial = GetOnlineSerial();
        if (serial is null)
        {
            return;
        }

        if (!string.Equals(_probedSerial, serial, StringComparison.Ordinal) || CurrentEnv is null)
        {
            await ProbeEnvironmentCommandAsync();
        }

        await EnsureActiveTabLoadedAsync();
    }

    [RelayCommand]
    private void SelectTab(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab)) return;
        ActiveTab = tab;
    }

    [RelayCommand]
    private async Task ProbeEnvironmentCommandAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null)
        {
            StatusBanner = Loc.T("当前无在线设备。");
            return;
        }

        IsBusy = true;
        StatusBanner = Loc.T("正在探测设备内核、权限与随板工具…");
        try
        {
            var env = await _driver.ProbeEnvironmentAsync(serial).ConfigureAwait(true);
            _probedSerial = serial;
            CurrentEnv = env;
            ApplyRecommendedKernelMode(env);
            StatusBanner = Loc.F($"环境就绪：{env.KernelRelease} · {env.IdentityBadge} · SELinux={env.SeLinuxMode} · 工具 {env.ToolPaths.Count} 项");
        }
        catch (Exception ex)
        {
            StatusBanner = Loc.T("环境探测失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RequestAdbRootAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        StatusBanner = Loc.T("正在请求 adb root 并等待设备重连…");
        ShellDrawer.EchoGuiCommand($"adb -s {serial} root && adb -s {serial} wait-for-device");
        try
        {
            var (ok, msg, updated) = await _driver.RequestAdbRootAsync(serial).ConfigureAwait(true);
            if (updated is not null)
            {
                CurrentEnv = updated;
            }

            StatusBanner = msg;
            if (!ok)
            {
                MessageBox.Show(msg, "adb root", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            StatusBanner = Loc.T("请求 adb root 异常：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleSeLinuxAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        var targetEnforcing = CurrentEnv?.SeLinuxMode.Equals("Permissive", StringComparison.OrdinalIgnoreCase) == true;
        IsBusy = true;
        ShellDrawer.EchoGuiCommand($"setenforce {(targetEnforcing ? "1" : "0")}");
        try
        {
            var (ok, mode, msg) = await _driver.SetSeLinuxEnforcingAsync(serial, targetEnforcing).ConfigureAwait(true);
            if (CurrentEnv is not null && !string.IsNullOrWhiteSpace(mode))
            {
                CurrentEnv = CurrentEnv with { SeLinuxMode = mode };
            }

            StatusBanner = msg;
            if (!ok)
            {
                MessageBox.Show(msg, Loc.T("SELinux 切换"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            StatusBanner = Loc.T("切换 SELinux 失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task RefreshActiveTabAsync() => ActiveTab switch
    {
        "kernel" => RefreshKernelSummaryAsync(),
        "gpio" => CaptureGpioAsync(),
        "bus" => CaptureBusAsync(),
        "input" => CaptureInputAsync(),
        "sensor" => CaptureSensorAsync(),
        "audio" => RefreshAudioAsync(),
        _ => Task.CompletedTask,
    };

    [RelayCommand]
    private async Task ExportSampleZipAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null)
        {
            MessageBox.Show(Loc.T("请先连接并选择一台在线设备。"), Loc.T("导出驱动样本"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var defaultDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "TestEngineer",
            "Exports");
        Directory.CreateDirectory(defaultDir);

        var safeSerial = string.Concat(serial.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dlg = new SaveFileDialog
        {
            Title = Loc.T("导出驱动诊断原始样本包"),
            InitialDirectory = defaultDir,
            FileName = $"driver-sample-{safeSerial}-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            Filter = Loc.T("ZIP 压缩包 (*.zip)|*.zip"),
            DefaultExt = ".zip",
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        IsBusy = true;
        StatusBanner = Loc.T("正在采集全量只读驱动样本并打包…");
        try
        {
            var (ok, msg) = await _driver.ExportRawDriverSampleZipAsync(serial, dlg.FileName).ConfigureAwait(true);
            StatusBanner = msg;
            if (ok)
            {
                SavedFileNotice.Show(Loc.T("驱动样本包"), dlg.FileName);
            }
            else
            {
                MessageBox.Show(msg, Loc.T("导出驱动样本失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 供 MainWindow.OnClosing 调用：
    /// 1. 若有正在进行的 tinycap 录音，先询问用户保存后退出 / 放弃退出 / 取消关窗；
    /// 2. 取消所有活跃长流（dmesg/kmsg、getevent、驱动终端命令、tinyplay），并在硬超时内清理远端音频会话。
    /// 返回 false 表示用户选择了「取消关闭窗口」。
    /// </summary>
    public async Task<bool> ConfirmAndShutdownForWindowCloseAsync(Window owner)
    {
        if (IsAudioCapturing && _activeAudioCaptureSession is not null)
        {
            var choice = MessageBox.Show(
                owner,
                Loc.T("当前正在进行 TinyALSA 设备端录音。\n\n• 点击「是」：停止录音并保存到默认导出目录后退出\n• 点击「否」：放弃本次录音并清理远端临时文件后退出\n• 点击「取消」：返回窗口继续录音"),
                Loc.T("驱动分析 — 录音进行中"),
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (choice == MessageBoxResult.Cancel)
            {
                return false;
            }

            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (choice == MessageBoxResult.Yes)
                {
                    var exportDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "TestEngineer",
                        "Exports");
                    Directory.CreateDirectory(exportDir);
                    var autoSave = Path.Combine(exportDir, $"tinycap-autosave-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
                    _ = await _driver.StopAndPullCaptureAudioAsync(_activeAudioCaptureSession, _activeAudioCaptureTask, autoSave, closeCts.Token)
                        .ConfigureAwait(true);
                }
                else
                {
                    await AbandonActiveAudioCaptureAsync(closeCts.Token).ConfigureAwait(true);
                }
            }
            catch
            {
                // 关窗阶段硬超时容错，继续后续流回收
            }
            finally
            {
                _activeAudioCaptureSession = null;
                _activeAudioCaptureTask = null;
                IsAudioCapturing = false;
            }
        }

        CancelAllStreamsAndTerminal();
        return true;
    }

    private void OnCurrentDeviceChanged()
    {
        CancelAllStreamsAndTerminal();
        if (_activeAudioCaptureSession is not null)
        {
            var orphan = _activeAudioCaptureSession;
            _activeAudioCaptureSession = null;
            _activeAudioCaptureTask = null;
            IsAudioCapturing = false;
            _ = Task.Run(() => AbandonOrphanCaptureSessionAsync(orphan));
        }

        ResetCachedSubsystemsOnDeviceSwitch();
        RefreshOnlineFlags();

        var serial = GetOnlineSerial();
        if (serial is null)
        {
            CurrentEnv = null;
            _probedSerial = null;
            StatusBanner = Loc.T("设备已断开或未选择设备。");
            return;
        }

        _ = ProbeEnvironmentCommandAsync();
    }

    private void CancelAllStreamsAndTerminal()
    {
        StopKernelStreamInternal();
        StopInputStreamInternal();
        StopAudioPlayInternal();
        ShellDrawer.CancelRunningCommand();
    }

    private void RefreshOnlineFlags() => HasOnlineDevice = _devices.Current?.IsOnline == true;

    private string? GetOnlineSerial() =>
        _devices.Current is { IsOnline: true } dev ? dev.Serial : null;
}
