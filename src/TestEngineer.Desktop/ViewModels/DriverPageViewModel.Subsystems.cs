using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TestEngineer.Core.Drivers;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.ViewModels;

public sealed partial class DriverPageViewModel
{
    private const int MaxStreamLogLines = 2000;

    // 环形流缓冲与节流刷新
    private readonly object _kernelStreamGate = new();
    private readonly Queue<string> _kernelAllLines = new();
    private int _kernelFlushPending;
    private CancellationTokenSource? _kernelStreamCts;
    private Dictionary<string, int> _serviceRestartCounts = new(StringComparer.Ordinal);

    private readonly object _inputStreamGate = new();
    private readonly Queue<string> _inputRecentLines = new();
    private int _inputFlushPending;
    private CancellationTokenSource? _inputStreamCts;

    private CancellationTokenSource? _audioPlayCts;
    private RemoteAudioSession? _activeAudioCaptureSession;
    private Task<AdbStreamResult>? _activeAudioCaptureTask;

    // 原始缓存集合（用于客户端秒级过滤）
    private List<GpioLineEntry> _allGpioLines = [];
    private GpioSnapshot? _lastGpioSnapshot;
    private List<BusDeviceEntry> _allBusDevices = [];
    private List<SensorInfoEntry> _allSensors = [];
    private List<TinyMixControl> _allMixerControls = [];
    private Dictionary<int, string>? _mixerBaseline;
    private IReadOnlyList<AudioRouteStep> _lastAppliedRouteSteps = [];

    // ================= 1. 内核与启动状态 =================
    [ObservableProperty] private KernelBootSummary? _bootSummary;
    [ObservableProperty] private KernelLogFollowMode _selectedKernelMode = KernelLogFollowMode.DmesgFollow;
    [ObservableProperty] private bool _isKernelStreaming;
    [ObservableProperty] private string _kernelFilterText = string.Empty;
    [ObservableProperty] private string _kernelLogText = Loc.T("点击「刷新启动摘要」查看延迟探测与异常服务，或点击「实时跟随」监听内核日志。");
    [ObservableProperty] private bool _autoRootAfterReboot = true;

    public IReadOnlyList<KernelFollowModeOption> KernelFollowModeOptions { get; } =
    [
        new(KernelLogFollowMode.DmesgFollow, Loc.T("dmesg -w 实时跟随")),
        new(KernelLogFollowMode.DevKmsg, Loc.T("/dev/kmsg 实时跟随")),
        new(KernelLogFollowMode.SnapshotOnly, Loc.T("单次 dmesg 快照")),
    ];

    public ObservableCollection<string> DeferredDeviceItems { get; } = [];
    public ObservableCollection<InitServiceEntry> AbnormalServiceItems { get; } = [];
    public ObservableCollection<string> ProbeErrorItems { get; } = [];

    public string KernelStreamButtonLabel => IsKernelStreaming ? Loc.T("停止跟随") : Loc.T("实时跟随");

    public string BootUptimeText => BootSummary?.UptimeSeconds is { } sec
        ? TimeSpan.FromSeconds(sec).ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture)
        : "—";

    public string BootReasonText => string.IsNullOrWhiteSpace(BootSummary?.BootReason) ? "—" : BootSummary!.BootReason;
    public string BootCompleteText => BootSummary is null ? "—" : $"sys={BootSummary.BootCompleted} / dev={BootSummary.DevBootComplete}";
    public string PstoreSummaryText => BootSummary is null
        ? "—"
        : (BootSummary.PstoreEntries.Count > 0
            ? string.Join(", ", BootSummary.PstoreEntries)
            : (BootSummary.PstoreStatus == DriverFieldStatus.PermissionDenied ? Loc.T("权限受限") : Loc.T("无残留崩溃记录")));

    // ================= 2. GPIO 状态 =================
    [ObservableProperty] private string _gpioSearchText = string.Empty;
    [ObservableProperty] private bool _gpioOnlyUsed;
    [ObservableProperty] private bool _gpioOnlyIdle;
    [ObservableProperty] private bool _gpioOnlyChanged;
    [ObservableProperty] private bool _gpioOnlyNamed;
    /// <summary>方向筛选：ALL / IN / OUT。</summary>
    [ObservableProperty] private string _gpioDirectionFilter = "ALL";
    [ObservableProperty] private bool _gpioShowRaw;
    [ObservableProperty] private string _gpioRawText = string.Empty;
    [ObservableProperty] private string _gpioStatusText = Loc.T("尚未采集 GPIO 快照（只读合并 gpioinfo / debugfs / pinctrl / sysfs；若 debugfs 未挂载会尝试 mount，绝不写 export）。");
    [ObservableProperty] private string _gpioFilterSummary = string.Empty;
    [ObservableProperty] private GpioLineEntry? _selectedGpioLine;

    public ObservableCollection<GpioControllerInfo> GpioControllers { get; } = [];
    public ObservableCollection<GpioLineEntry> FilteredGpioLines { get; } = [];

    // ================= 3. I2C / SPI 总线 =================
    [ObservableProperty] private string _busKindFilter = "ALL";
    [ObservableProperty] private bool _busOnlyClients = true;
    [ObservableProperty] private bool _busOnlyUnbound;
    [ObservableProperty] private string _busSearchText = string.Empty;
    [ObservableProperty] private string _busStatusText = Loc.T("尚未扫描 /sys/bus/i2c 与 /sys/bus/spi。");
    [ObservableProperty] private BusDeviceEntry? _selectedBusDevice;
    [ObservableProperty] private string _selectedBusDetailText = Loc.T("选择任意总线节点可查看 sysfs 路径、关联派生节点与只读属性。");

    public ObservableCollection<BusDeviceEntry> FilteredBusDevices { get; } = [];

    // ================= 4. TP / Input =================
    [ObservableProperty] private string _inputStatusText = Loc.T("尚未采集输入子系统设备。");
    [ObservableProperty] private InputDeviceListenItem? _selectedInputDevice;
    [ObservableProperty] private bool _isInputStreaming;
    [ObservableProperty] private bool _inputCoreFilterOnly = true;
    [ObservableProperty] private string _inputStreamText = Loc.T("勾选单个/多个输入设备（或点「全选」），再点击「开始监听事件」；监听中可随时点「停止监听」。");

    public ObservableCollection<InputDeviceListenItem> InputDevices { get; } = [];

    public string InputStreamButtonLabel => IsInputStreaming ? Loc.T("停止监听") : Loc.T("开始监听事件");

    // ================= 5. Sensor =================
    [ObservableProperty] private string _sensorSearchText = string.Empty;
    [ObservableProperty] private bool _sensorOnlyActive;
    [ObservableProperty] private string _sensorSubView = "connections";
    [ObservableProperty] private string _sensorStatusText = Loc.T("尚未采集 dumpsys sensorservice。");
    [ObservableProperty] private SensorInfoEntry? _selectedSensor;
    [ObservableProperty] private string _sensorRawText = string.Empty;

    public ObservableCollection<SensorInfoEntry> FilteredSensors { get; } = [];
    public ObservableCollection<SensorClientConnection> SensorConnections { get; } = [];
    public ObservableCollection<SensorEventGroup> SensorEventGroups { get; } = [];
    public ObservableCollection<SensorRegistrationEntry> SensorRegistrations { get; } = [];

    public bool IsSensorConnectionsView => SensorSubView == "connections";
    public bool IsSensorEventsView => SensorSubView == "events";
    public bool IsSensorRegsView => SensorSubView == "regs";
    public bool IsSensorRawView => SensorSubView == "raw";

    // ================= 6. Audio / TinyALSA =================
    [ObservableProperty] private string _audioSubView = "mixer";
    [ObservableProperty] private SoundCardEntry? _selectedSoundCard;
    [ObservableProperty] private TinyMixSyntax _detectedTinyMixSyntax = TinyMixSyntax.Unknown;
    [ObservableProperty] private string _audioStatusText = Loc.T("尚未读取声卡与 PCM 节点。");
    [ObservableProperty] private string _mixerSearchText = string.Empty;
    [ObservableProperty] private bool _mixerOnlyDiff;
    [ObservableProperty] private TinyMixControl? _selectedMixerControl;
    [ObservableProperty] private string _mixerEditValue = string.Empty;
    [ObservableProperty] private string? _selectedMixerEnumOption;

    [ObservableProperty] private string _audioRouteScript =
        Loc.T("# 每行一条结构化 tinymix 赋值（执行前自动备份原值，支持一键逆序恢复）：\n# tinymix \"PRI_MI2S_RX Audio Mixer MultiMedia1\" 1\n# tinymix \"RX1 Digital Volume\" \"84 84\"");
    [ObservableProperty] private string _audioRouteStatus = Loc.T("仅支持结构化 tinymix 控件赋值；复杂自由管道请使用下方驱动终端。");
    [ObservableProperty] private bool _canRestoreAudioRoute;

    [ObservableProperty] private PcmEndpointEntry? _selectedPlaybackEndpoint;
    [ObservableProperty] private PcmEndpointEntry? _selectedCaptureEndpoint;
    [ObservableProperty] private string _customPlayWavPath = string.Empty;
    [ObservableProperty] private bool _isAudioPlaying;
    [ObservableProperty] private bool _isAudioCapturing;
    [ObservableProperty] private uint _captureSampleRate = 48000;
    [ObservableProperty] private ushort _captureChannels = 2;
    [ObservableProperty] private ushort _captureBits = 16;
    [ObservableProperty] private string _pcmDiagnosticText = Loc.T("选择播放或录制 PCM 端点后，可查询硬件参数、播放 1kHz 标准正弦测试音或隔离录音。");

    public ObservableCollection<SoundCardEntry> SoundCards { get; } = [];
    public ObservableCollection<PcmEndpointEntry> PlaybackEndpoints { get; } = [];
    public ObservableCollection<PcmEndpointEntry> CaptureEndpoints { get; } = [];
    public ObservableCollection<TinyMixControl> FilteredMixerControls { get; } = [];
    public ObservableCollection<string> CurrentMixerEnumOptions { get; } = [];
    public ObservableCollection<AudioRouteStep> RouteStepResults { get; } = [];

    public IReadOnlyList<uint> SupportedSampleRates { get; } = [48000, 44100, 16000, 8000];
    public IReadOnlyList<ushort> SupportedChannels { get; } = [2, 1, 4];
    public IReadOnlyList<ushort> SupportedBitDepths { get; } = [16, 24, 32];

    public bool IsAudioMixerView => AudioSubView == "mixer";
    public bool IsAudioRouteView => AudioSubView == "route";
    public bool IsAudioPcmView => AudioSubView == "pcm";

    public string TinyMixSyntaxBadge => DetectedTinyMixSyntax switch
    {
        TinyMixSyntax.LegacyPositional => Loc.T("tinymix: 传统位置语法"),
        TinyMixSyntax.Subcommand => Loc.T("tinymix: get/set 子命令语法"),
        _ => Loc.T("tinymix: 未确认语法"),
    };

    public string AudioPlayButtonLabel => IsAudioPlaying ? Loc.T("停止播放") : Loc.T("播放 1kHz / WAV");
    public string AudioCaptureButtonLabel => IsAudioCapturing ? Loc.T("停止并保存 WAV") : Loc.T("开始设备端录音");

    private static void InitializeSubsystems()
    {
        // 预留给集合或默认项初始化
    }

    partial void OnIsKernelStreamingChanged(bool value) => OnPropertyChanged(nameof(KernelStreamButtonLabel));
    partial void OnKernelFilterTextChanged(string value) => FlushKernelLogToUi();

    partial void OnBootSummaryChanged(KernelBootSummary? value)
    {
        OnPropertyChanged(nameof(BootUptimeText));
        OnPropertyChanged(nameof(BootReasonText));
        OnPropertyChanged(nameof(BootCompleteText));
        OnPropertyChanged(nameof(PstoreSummaryText));
    }

    partial void OnGpioSearchTextChanged(string value) => ApplyGpioFilter();
    partial void OnGpioOnlyUsedChanged(bool value)
    {
        if (value && GpioOnlyIdle)
        {
            GpioOnlyIdle = false;
            return;
        }

        ApplyGpioFilter();
    }

    partial void OnGpioOnlyIdleChanged(bool value)
    {
        if (value && GpioOnlyUsed)
        {
            GpioOnlyUsed = false;
            return;
        }

        ApplyGpioFilter();
    }

    partial void OnGpioOnlyChangedChanged(bool value) => ApplyGpioFilter();
    partial void OnGpioOnlyNamedChanged(bool value) => ApplyGpioFilter();
    partial void OnGpioDirectionFilterChanged(string value) => ApplyGpioFilter();

    partial void OnBusKindFilterChanged(string value) => ApplyBusFilter();
    partial void OnBusOnlyClientsChanged(bool value) => ApplyBusFilter();
    partial void OnBusOnlyUnboundChanged(bool value) => ApplyBusFilter();
    partial void OnBusSearchTextChanged(string value) => ApplyBusFilter();

    partial void OnSelectedBusDeviceChanged(BusDeviceEntry? value)
    {
        if (value is null)
        {
            SelectedBusDetailText = Loc.T("选择任意总线节点可查看 sysfs 路径、关联派生节点与只读属性。");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{value.BusLabel} {value.RoleLabel} · {value.DeviceId}");
        sb.AppendLine(Loc.F($"驱动绑定: {value.BindingLabel}"));
        sb.AppendLine(Loc.F($"名称/兼容串: {value.NameOrCompatible}"));
        sb.AppendLine($"Modalias: {(string.IsNullOrWhiteSpace(value.Modalias) ? value.ModaliasStatus.ToString() : value.Modalias)}");
        sb.AppendLine(Loc.F($"真实路径: {value.SysfsRealPath}"));
        sb.AppendLine(Loc.F($"派生节点: {value.NodesSummary}"));
        SelectedBusDetailText = sb.ToString().TrimEnd();
    }

    partial void OnIsInputStreamingChanged(bool value) => OnPropertyChanged(nameof(InputStreamButtonLabel));

    partial void OnSensorSearchTextChanged(string value) => ApplySensorFilter();
    partial void OnSensorOnlyActiveChanged(bool value) => ApplySensorFilter();
    partial void OnSensorSubViewChanged(string value)
    {
        OnPropertyChanged(nameof(IsSensorConnectionsView));
        OnPropertyChanged(nameof(IsSensorEventsView));
        OnPropertyChanged(nameof(IsSensorRegsView));
        OnPropertyChanged(nameof(IsSensorRawView));
    }

    partial void OnAudioSubViewChanged(string value)
    {
        OnPropertyChanged(nameof(IsAudioMixerView));
        OnPropertyChanged(nameof(IsAudioRouteView));
        OnPropertyChanged(nameof(IsAudioPcmView));
    }

    partial void OnDetectedTinyMixSyntaxChanged(TinyMixSyntax value) => OnPropertyChanged(nameof(TinyMixSyntaxBadge));
    partial void OnIsAudioPlayingChanged(bool value) => OnPropertyChanged(nameof(AudioPlayButtonLabel));
    partial void OnIsAudioCapturingChanged(bool value) => OnPropertyChanged(nameof(AudioCaptureButtonLabel));
    partial void OnMixerSearchTextChanged(string value) => ApplyMixerFilter();
    partial void OnMixerOnlyDiffChanged(bool value) => ApplyMixerFilter();

    partial void OnSelectedSoundCardChanged(SoundCardEntry? value)
    {
        if (value is not null && HasOnlineDevice)
        {
            _ = LoadMixerControlsForCardAsync(value.CardId);
        }
    }

    partial void OnSelectedMixerControlChanged(TinyMixControl? value)
    {
        CurrentMixerEnumOptions.Clear();
        SelectedMixerEnumOption = null;
        if (value is null)
        {
            MixerEditValue = string.Empty;
            return;
        }

        MixerEditValue = value.CurrentValue;
        foreach (var opt in value.EnumOptions)
        {
            CurrentMixerEnumOptions.Add(opt);
        }

        if (value.ControlType.Equals("ENUM", StringComparison.OrdinalIgnoreCase) && value.EnumOptions.Count == 0)
        {
            _ = EnrichSelectedMixerDetailAsync(value);
        }
    }

    partial void OnSelectedMixerEnumOptionChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            MixerEditValue = value;
        }
    }

    private void ApplyRecommendedKernelMode(DriverEnvironmentInfo env)
    {
        SelectedKernelMode = env.SupportsDmesgFollow
            ? KernelLogFollowMode.DmesgFollow
            : env.CanReadDevKmsg
                ? KernelLogFollowMode.DevKmsg
                : KernelLogFollowMode.SnapshotOnly;
    }

    private Task EnsureActiveTabLoadedAsync()
    {
        if (GetOnlineSerial() is null)
        {
            return Task.CompletedTask;
        }

        return ActiveTab switch
        {
            "kernel" when BootSummary is null => RefreshKernelSummaryAsync(),
            "gpio" when _allGpioLines.Count == 0 && string.IsNullOrEmpty(GpioRawText) => CaptureGpioAsync(),
            "bus" when _allBusDevices.Count == 0 => CaptureBusAsync(),
            "input" when InputDevices.Count == 0 => CaptureInputAsync(),
            "sensor" when _allSensors.Count == 0 => CaptureSensorAsync(),
            "audio" when SoundCards.Count == 0 => RefreshAudioAsync(),
            _ => Task.CompletedTask,
        };
    }

    private void ResetCachedSubsystemsOnDeviceSwitch()
    {
        BootSummary = null;
        _serviceRestartCounts.Clear();
        DeferredDeviceItems.Clear();
        AbnormalServiceItems.Clear();
        ProbeErrorItems.Clear();

        _allGpioLines = [];
        _lastGpioSnapshot = null;
        GpioControllers.Clear();
        FilteredGpioLines.Clear();
        GpioRawText = string.Empty;
        GpioFilterSummary = string.Empty;
        GpioSearchText = string.Empty;
        GpioOnlyUsed = false;
        GpioOnlyIdle = false;
        GpioOnlyChanged = false;
        GpioOnlyNamed = false;
        GpioDirectionFilter = "ALL";

        _allBusDevices = [];
        FilteredBusDevices.Clear();
        SelectedBusDevice = null;

        InputDevices.Clear();
        SelectedInputDevice = null;

        _allSensors = [];
        FilteredSensors.Clear();
        SensorConnections.Clear();
        SensorEventGroups.Clear();
        SensorRegistrations.Clear();

        SoundCards.Clear();
        PlaybackEndpoints.Clear();
        CaptureEndpoints.Clear();
        _allMixerControls = [];
        _mixerBaseline = null;
        FilteredMixerControls.Clear();
        _lastAppliedRouteSteps = [];
        RouteStepResults.Clear();
        CanRestoreAudioRoute = false;
    }

    // ==================== 1. 内核命令 ====================

    [RelayCommand]
    private async Task RefreshKernelSummaryAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        try
        {
            var summary = await _driver.CaptureKernelBootSummaryAsync(serial, CurrentEnv, _serviceRestartCounts).ConfigureAwait(true);
            _serviceRestartCounts = summary.AbnormalServices.ToDictionary(s => s.Name, s => s.RestartObservedCount, StringComparer.Ordinal);
            BootSummary = summary;

            DeferredDeviceItems.Clear();
            foreach (var d in summary.DeferredDevices) DeferredDeviceItems.Add(d);

            AbnormalServiceItems.Clear();
            foreach (var s in summary.AbnormalServices) AbnormalServiceItems.Add(s);

            ProbeErrorItems.Clear();
            foreach (var e in summary.ProbeErrorLines) ProbeErrorItems.Add(e);

            StatusBanner = Loc.F($"启动摘要已更新：延迟设备 {summary.DeferredDevices.Count} 项 · 异常服务 {summary.AbnormalServices.Count} 项 · 关键报错 {summary.ProbeErrorLines.Count} 条");
        }
        catch (Exception ex)
        {
            StatusBanner = Loc.T("读取启动摘要失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>独立停止命令：流式 await 期间 Toggle 的 CanExecute 可能为 false，避免按钮变灰不可点。</summary>
    [RelayCommand]
    private void StopKernelStream()
    {
        if (!IsKernelStreaming) return;
        StopKernelStreamInternal();
        StatusBanner = Loc.T("已停止内核日志跟随。");
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleKernelStreamAsync()
    {
        if (IsKernelStreaming)
        {
            StopKernelStream();
            return;
        }

        var serial = GetOnlineSerial();
        if (serial is null) return;

        lock (_kernelStreamGate)
        {
            _kernelAllLines.Clear();
        }

        using var cts = new CancellationTokenSource();
        _kernelStreamCts = cts;
        IsKernelStreaming = true;
        var modeLabel = KernelFollowModeOptions.FirstOrDefault(o => o.Mode == SelectedKernelMode)?.Label
                        ?? SelectedKernelMode.ToString();
        StatusBanner = Loc.F($"正在监听内核日志（模式：{modeLabel}）…");

        try
        {
            var res = await _driver.StreamKernelLogAsync(
                serial,
                SelectedKernelMode,
                AppendKernelLine,
                cts.Token).ConfigureAwait(true);

            FlushKernelLogToUi();
            if (!res.Cancelled && !cts.IsCancellationRequested)
            {
                StatusBanner = res.Succeeded
                    ? Loc.F($"内核快照读取完毕（共 {res.LinesEmitted} 行）。")
                    : Loc.F($"内核日志流结束：{res.FailureMessage}");
            }
        }
        catch (OperationCanceledException)
        {
            StatusBanner = Loc.T("已停止内核日志跟随。");
        }
        catch (Exception ex)
        {
            StatusBanner = Loc.T("内核日志流异常：") + ex.Message;
        }
        finally
        {
            _kernelStreamCts = null;
            IsKernelStreaming = false;
            FlushKernelLogToUi();
        }
    }

    [RelayCommand]
    private void ClearKernelLog()
    {
        lock (_kernelStreamGate)
        {
            _kernelAllLines.Clear();
        }

        KernelLogText = string.Empty;
    }

    [RelayCommand]
    private void ExportKernelLog()
    {
        if (string.IsNullOrWhiteSpace(KernelLogText))
        {
            MessageBox.Show(Loc.T("当前没有可导出的内核日志文本。"), Loc.T("导出日志"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = Loc.T("导出当前内核日志"),
            FileName = $"kernel-log-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            Filter = Loc.T("日志文件 (*.log;*.txt)|*.log;*.txt"),
        };
        if (dlg.ShowDialog() != true) return;

        File.WriteAllText(dlg.FileName, KernelLogText, new UTF8Encoding(false));
        SavedFileNotice.Show(Loc.T("内核日志"), dlg.FileName);
    }

    [RelayCommand]
    private async Task RebootAndCaptureBootAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        if (MessageBox.Show(
                Loc.F($"确认立即重启设备 {serial} 并在重连后校验 boot_id 抓取早启动内核日志？"),
                Loc.T("重启并抓早启动日志"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        StopKernelStreamInternal();
        IsBusy = true;
        ShellDrawer.EchoGuiCommand($"adb -s {serial} reboot && adb -s {serial} wait-for-device");
        try
        {
            var prevBoot = CurrentEnv?.BootId;
            var (ok, msg, newEnv) = await _driver.RebootAndWaitForOnlineAsync(
                serial,
                prevBoot,
                AutoRootAfterReboot,
                p => Application.Current?.Dispatcher.BeginInvoke(() => StatusBanner = p)).ConfigureAwait(true);

            if (newEnv is not null)
            {
                CurrentEnv = newEnv;
                ApplyRecommendedKernelMode(newEnv);
            }

            StatusBanner = msg;
            if (ok)
            {
                await RefreshKernelSummaryAsync();
                _ = ToggleKernelStreamAsync();
            }
        }
        catch (Exception ex)
        {
            StatusBanner = Loc.T("重启抓日志异常：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void StopKernelStreamInternal()
    {
        try { _kernelStreamCts?.Cancel(); }
        catch { /* ignore */ }
    }

    private void AppendKernelLine(string line)
    {
        lock (_kernelStreamGate)
        {
            _kernelAllLines.Enqueue(line);
            while (_kernelAllLines.Count > MaxStreamLogLines)
            {
                _ = _kernelAllLines.Dequeue();
            }
        }

        if (Interlocked.Exchange(ref _kernelFlushPending, 1) == 0)
        {
            _ = Application.Current?.Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(100).ConfigureAwait(true);
                Interlocked.Exchange(ref _kernelFlushPending, 0);
                FlushKernelLogToUi();
            }, DispatcherPriority.Background);
        }
    }

    private void FlushKernelLogToUi()
    {
        string[] snapshot;
        lock (_kernelStreamGate)
        {
            snapshot = [.. _kernelAllLines];
        }

        var kw = (KernelFilterText ?? string.Empty).Trim();
        var filtered = string.IsNullOrEmpty(kw)
            ? snapshot
            : snapshot.Where(l => l.Contains(kw, StringComparison.OrdinalIgnoreCase));
        KernelLogText = string.Join(Environment.NewLine, filtered);
    }

    // ==================== 2. GPIO 命令 ====================

    [RelayCommand]
    private async Task CaptureGpioAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        GpioStatusText = Loc.T("正在只读采集 GPIO / Pinctrl 快照…");
        try
        {
            var snap = await _driver.CaptureGpioSnapshotAsync(serial, CurrentEnv, _lastGpioSnapshot).ConfigureAwait(true);
            _lastGpioSnapshot = snap;
            _allGpioLines = [.. snap.Lines];
            GpioRawText = snap.RawOutput;

            GpioControllers.Clear();
            foreach (var c in snap.Controllers) GpioControllers.Add(c);

            ApplyGpioFilter();
            var deltaCount = snap.Lines.Count(l => l.HasDelta);
            GpioStatusText = Loc.F($"{snap.StatusMessage} · 控制器 {snap.Controllers.Count} 个 · 引脚 {snap.Lines.Count} 条")
                             + (deltaCount > 0 ? Loc.F($" · 本次跳变 {deltaCount} 条") : string.Empty);
            StatusBanner = GpioStatusText;
        }
        catch (Exception ex)
        {
            GpioStatusText = Loc.T("GPIO 采集失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ResetGpioBaseline()
    {
        _lastGpioSnapshot = null;
        GpioOnlyChanged = false;
        GpioStatusText = Loc.T("已清除上一份对比基准，下次采集将作为新基准。");
        ApplyGpioFilter();
    }

    [RelayCommand]
    private void ToggleGpioRawView() => GpioShowRaw = !GpioShowRaw;

    [RelayCommand]
    private void SetGpioDirectionFilter(string? direction)
    {
        if (string.IsNullOrWhiteSpace(direction)) return;
        GpioDirectionFilter = direction.Trim().ToUpperInvariant();
    }

    [RelayCommand]
    private void ClearGpioFilters()
    {
        GpioSearchText = string.Empty;
        GpioOnlyUsed = false;
        GpioOnlyIdle = false;
        GpioOnlyChanged = false;
        GpioOnlyNamed = false;
        GpioDirectionFilter = "ALL";
        ApplyGpioFilter();
    }

    private void ApplyGpioFilter()
    {
        var tokens = (GpioSearchText ?? string.Empty)
            .Split([' ', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var query = _allGpioLines.AsEnumerable();

        if (GpioOnlyUsed)
        {
            query = query.Where(x => x.IsUsed);
        }
        else if (GpioOnlyIdle)
        {
            query = query.Where(x => !x.IsUsed);
        }

        if (GpioOnlyChanged)
        {
            query = query.Where(x => x.HasDelta);
        }

        if (GpioOnlyNamed)
        {
            query = query.Where(x =>
                !string.IsNullOrWhiteSpace(x.LineName)
                && x.LineName != "—"
                && !x.LineName.Equals("unnamed", StringComparison.OrdinalIgnoreCase));
        }

        if (GpioDirectionFilter == "IN")
        {
            query = query.Where(x => x.Direction.Equals("in", StringComparison.OrdinalIgnoreCase));
        }
        else if (GpioDirectionFilter == "OUT")
        {
            query = query.Where(x => x.Direction.Equals("out", StringComparison.OrdinalIgnoreCase));
        }

        if (tokens.Length > 0)
        {
            query = query.Where(x => tokens.All(t => GpioLineMatchesToken(x, t)));
        }

        var list = query.ToList();
        FilteredGpioLines.Clear();
        foreach (var item in list)
        {
            FilteredGpioLines.Add(item);
        }

        if (_allGpioLines.Count == 0)
        {
            GpioFilterSummary = string.Empty;
            return;
        }

        var parts = new List<string> { Loc.F($"显示 {list.Count} / {_allGpioLines.Count}") };
        if (tokens.Length > 0) parts.Add(Loc.F($"关键词「{string.Join(' ', tokens)}」"));
        if (GpioDirectionFilter is "IN" or "OUT") parts.Add(GpioDirectionFilter == "IN" ? Loc.T("仅输入") : Loc.T("仅输出"));
        if (GpioOnlyUsed) parts.Add(Loc.T("已占用"));
        if (GpioOnlyIdle) parts.Add(Loc.T("空闲"));
        if (GpioOnlyNamed) parts.Add(Loc.T("有线名"));
        if (GpioOnlyChanged) parts.Add(Loc.T("有跳变"));
        GpioFilterSummary = string.Join(" · ", parts);
    }

    private static bool GpioLineMatchesToken(GpioLineEntry x, string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return true;

        // 纯数字：同时匹配片内 offset、全局编号
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
        {
            if (x.Offset == num || x.GlobalGpio == num)
            {
                return true;
            }
        }

        // gpio77 / gpio-589 / GPIOA_13 等常见写法
        var normalized = token;
        if (normalized.StartsWith("gpio-", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["gpio-".Length..];
            if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var g)
                && x.GlobalGpio == g)
            {
                return true;
            }
        }
        else if (normalized.StartsWith("gpio", StringComparison.OrdinalIgnoreCase)
                 && int.TryParse(normalized["gpio".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var off)
                 && x.Offset == off)
        {
            return true;
        }

        return x.DisplayId.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.Chip.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.LineName.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.Consumer.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.Direction.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.EffectiveLevel.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.MuxFunction.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.PullBias.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.DriveStrength.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.IrqInfo.Contains(token, StringComparison.OrdinalIgnoreCase)
               || x.SourcesSummary.Contains(token, StringComparison.OrdinalIgnoreCase)
               || (x.DeltaNote?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false)
               || (x.ConflictNote?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false)
               || x.Offset.ToString(CultureInfo.InvariantCulture).Equals(token, StringComparison.OrdinalIgnoreCase)
               || (x.GlobalGpio?.ToString(CultureInfo.InvariantCulture).Equals(token, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    // ==================== 3. I2C / SPI 命令 ====================

    [RelayCommand]
    private async Task CaptureBusAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        BusStatusText = Loc.T("正在扫描 /sys/bus/i2c、/sys/bus/spi 与 /sys/class 反向关联节点…");
        try
        {
            var snap = await _driver.CaptureBusDevicesAsync(serial, CurrentEnv).ConfigureAwait(true);
            if (snap.Status == DriverFieldStatus.TransportFailed)
            {
                BusStatusText = snap.StatusMessage;
                StatusBanner = Loc.T("总线扫描失败");
                return;
            }

            _allBusDevices = [.. snap.Devices];
            ApplyBusFilter();
            BusStatusText = snap.StatusMessage;
            StatusBanner = snap.Status == DriverFieldStatus.Available
                ? Loc.F($"总线扫描完成 · {_allBusDevices.Count} 项")
                : Loc.T("总线扫描未返回设备");
        }
        catch (Exception ex)
        {
            BusStatusText = Loc.T("总线扫描失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SetBusKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return;
        BusKindFilter = kind;
    }

    [RelayCommand]
    private async Task InspectSelectedBusSysfsAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null || SelectedBusDevice is null) return;

        IsBusy = true;
        try
        {
            var detail = await _driver.InspectSysfsDirectoryAsync(serial, SelectedBusDevice.SysfsRealPath).ConfigureAwait(true);
            SelectedBusDetailText = detail;
        }
        catch (Exception ex)
        {
            SelectedBusDetailText = Loc.T("读取 sysfs 节点失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SendBusPathToShell()
    {
        if (SelectedBusDevice is null) return;
        ShellDrawer.FillCommand($"ls -la '{SelectedBusDevice.SysfsRealPath}'");
    }

    private void ApplyBusFilter()
    {
        var kw = (BusSearchText ?? string.Empty).Trim();
        var query = _allBusDevices.AsEnumerable();

        if (BusKindFilter == "I2C")
        {
            query = query.Where(d => d.Bus == DriverBusKind.I2c);
        }
        else if (BusKindFilter == "SPI")
        {
            query = query.Where(d => d.Bus == DriverBusKind.Spi);
        }

        if (BusOnlyClients)
        {
            query = query.Where(d => d.Role == DriverBusRole.Client);
        }

        if (BusOnlyUnbound)
        {
            query = query.Where(d => d.BindingState == DriverBindingState.Unbound);
        }

        if (!string.IsNullOrEmpty(kw))
        {
            query = query.Where(d =>
                d.DeviceId.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || d.DriverName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || d.NameOrCompatible.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || d.NodesSummary.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        FilteredBusDevices.Clear();
        foreach (var item in query)
        {
            FilteredBusDevices.Add(item);
        }

        if (SelectedBusDevice is null && FilteredBusDevices.Count > 0)
        {
            SelectedBusDevice = FilteredBusDevices[0];
        }
    }

    // ==================== 4. TP / Input 命令 ====================

    [RelayCommand]
    private async Task CaptureInputAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        InputStatusText = Loc.T("正在读取 getevent -lp、/proc/bus/input/devices 与 dumpsys input…");
        try
        {
            var previouslySelected = InputDevices
                .Where(d => d.IsSelected)
                .Select(d => d.EventPath)
                .ToHashSet(StringComparer.Ordinal);

            var snap = await _driver.CaptureInputDevicesAsync(serial).ConfigureAwait(true);
            InputDevices.Clear();
            foreach (var d in snap.Devices)
            {
                var select = previouslySelected.Count > 0
                    ? previouslySelected.Contains(d.EventPath)
                    : d.Kind is InputDeviceKind.Touchscreen or InputDeviceKind.TouchCandidate or InputDeviceKind.Touchpad;
                InputDevices.Add(new InputDeviceListenItem(d, select));
            }

            SelectedInputDevice = InputDevices.FirstOrDefault(d => d.Kind == InputDeviceKind.Touchscreen)
                                  ?? InputDevices.FirstOrDefault(d => d.IsSelected)
                                  ?? InputDevices.FirstOrDefault();

            var selectedCount = InputDevices.Count(d => d.IsSelected);
            InputStatusText = Loc.F($"{snap.StatusMessage} · 识别输入设备 {snap.Devices.Count} 个 · 已勾选监听 {selectedCount} 个");
            StatusBanner = InputStatusText;
        }
        catch (Exception ex)
        {
            InputStatusText = Loc.T("读取输入设备失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SelectAllInputDevices()
    {
        foreach (var item in InputDevices)
        {
            item.IsSelected = true;
        }

        InputStatusText = Loc.F($"已全选 {InputDevices.Count} 个输入设备。");
    }

    [RelayCommand]
    private void SelectNoneInputDevices()
    {
        foreach (var item in InputDevices)
        {
            item.IsSelected = false;
        }

        InputStatusText = Loc.T("已取消全部勾选；监听前请至少勾选一个设备，或再点「全选」。");
    }

    [RelayCommand]
    private void SelectTouchInputDevices()
    {
        foreach (var item in InputDevices)
        {
            item.IsSelected = item.Kind is InputDeviceKind.Touchscreen
                or InputDeviceKind.TouchCandidate
                or InputDeviceKind.Touchpad;
        }

        var count = InputDevices.Count(d => d.IsSelected);
        InputStatusText = count > 0
            ? Loc.F($"已勾选 {count} 个触控相关设备。")
            : Loc.T("未找到触控相关设备，可手动勾选或点「全选」。");
    }

    [RelayCommand]
    private void StopInputStream()
    {
        if (!IsInputStreaming) return;
        StopInputStreamInternal();
        InputStatusText = Loc.T("已停止输入事件监听。");
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleInputStreamAsync()
    {
        if (IsInputStreaming)
        {
            StopInputStream();
            return;
        }

        var serial = GetOnlineSerial();
        if (serial is null) return;

        var selected = InputDevices.Where(d => d.IsSelected).ToList();
        if (selected.Count == 0)
        {
            InputStatusText = Loc.T("请先勾选要监听的输入设备（可单选、多选或点「全选」）。");
            return;
        }

        lock (_inputStreamGate)
        {
            _inputRecentLines.Clear();
        }

        // 单设备：直接绑节点；多设备/全选：拉全部 getevent，再按路径过滤（getevent 不支持多路径参数）。
        var listenAll = selected.Count == InputDevices.Count;
        var targetPath = !listenAll && selected.Count == 1 ? selected[0].EventPath : null;
        var pathFilter = listenAll || selected.Count == 1
            ? null
            : selected.Select(d => d.EventPath).ToHashSet(StringComparer.Ordinal);

        using var cts = new CancellationTokenSource();
        _inputStreamCts = cts;
        IsInputStreaming = true;
        InputStatusText = listenAll
            ? Loc.F($"正在监听全部 {selected.Count} 个 /dev/input/event*（触摸屏幕或按键可观察实时事件）…")
            : selected.Count == 1
                ? Loc.F($"正在监听 {selected[0].EventPath}（{selected[0].Name}）…")
                : Loc.F($"正在监听已勾选的 {selected.Count} 个输入设备…");

        try
        {
            var res = await _driver.StreamInputEventsAsync(
                serial,
                targetPath,
                line =>
                {
                    if (pathFilter is not null
                        && !pathFilter.Any(p => line.Contains(p, StringComparison.Ordinal)))
                    {
                        return;
                    }

                    if (InputCoreFilterOnly && !InputDeviceParser.PassesCoreTouchKeyFilter(line))
                    {
                        return;
                    }

                    lock (_inputStreamGate)
                    {
                        _inputRecentLines.Enqueue(line);
                        while (_inputRecentLines.Count > 600)
                        {
                            _ = _inputRecentLines.Dequeue();
                        }
                    }

                    if (Interlocked.Exchange(ref _inputFlushPending, 1) == 0)
                    {
                        _ = Application.Current?.Dispatcher.BeginInvoke(async () =>
                        {
                            await Task.Delay(80).ConfigureAwait(true);
                            Interlocked.Exchange(ref _inputFlushPending, 0);
                            FlushInputStreamToUi();
                        }, DispatcherPriority.Background);
                    }
                },
                cts.Token).ConfigureAwait(true);

            FlushInputStreamToUi();
            if (!res.Cancelled && !cts.IsCancellationRequested && !res.Succeeded)
            {
                InputStatusText = Loc.T("getevent 监听退出：") + res.FailureMessage;
            }
        }
        catch (OperationCanceledException)
        {
            InputStatusText = Loc.T("已停止输入事件监听。");
        }
        catch (Exception ex)
        {
            InputStatusText = Loc.T("监听输入事件异常：") + ex.Message;
        }
        finally
        {
            _inputStreamCts = null;
            IsInputStreaming = false;
            FlushInputStreamToUi();
        }
    }

    [RelayCommand]
    private void ClearInputStream()
    {
        lock (_inputStreamGate)
        {
            _inputRecentLines.Clear();
        }

        InputStreamText = string.Empty;
    }

    [RelayCommand]
    private async Task ShowDumpsysInputAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        try
        {
            InputStreamText = await _driver.CaptureDumpsysInputAsync(serial).ConfigureAwait(true);
            InputStatusText = Loc.T("已加载 dumpsys input 摘要（前 300 行）。");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void StopInputStreamInternal()
    {
        try { _inputStreamCts?.Cancel(); }
        catch { /* ignore */ }
    }

    private void FlushInputStreamToUi()
    {
        string[] lines;
        lock (_inputStreamGate)
        {
            lines = [.. _inputRecentLines];
        }

        InputStreamText = string.Join(Environment.NewLine, lines);
    }

    // ==================== 5. Sensor 命令 ====================

    [RelayCommand]
    private async Task CaptureSensorAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        SensorStatusText = Loc.T("正在解析 dumpsys sensorservice…");
        try
        {
            var report = await _driver.CaptureSensorServiceAsync(serial).ConfigureAwait(true);
            _allSensors = [.. report.Sensors];
            SensorRawText = report.RawOutput;

            SensorConnections.Clear();
            foreach (var c in report.ActiveConnections) SensorConnections.Add(c);

            SensorEventGroups.Clear();
            foreach (var g in report.RecentEvents) SensorEventGroups.Add(g);

            SensorRegistrations.Clear();
            foreach (var r in report.Registrations) SensorRegistrations.Add(r);

            ApplySensorFilter();
            var activeCount = _allSensors.Count(s => s.IsActive);
            SensorStatusText = Loc.F($"硬件传感器 {_allSensors.Count} 个 · 激活 {activeCount} 个 · 客户端连接 {report.ActiveConnections.Count} 个 · SensorPrivacy={report.SensorPrivacy}");
            StatusBanner = SensorStatusText;
        }
        catch (Exception ex)
        {
            SensorStatusText = Loc.T("读取 SensorService 失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SelectSensorSubView(string? view)
    {
        if (string.IsNullOrWhiteSpace(view)) return;
        SensorSubView = view;
    }

    private void ApplySensorFilter()
    {
        var kw = (SensorSearchText ?? string.Empty).Trim();
        var query = _allSensors.AsEnumerable();

        if (SensorOnlyActive)
        {
            query = query.Where(s => s.IsActive);
        }

        if (!string.IsNullOrEmpty(kw))
        {
            query = query.Where(s =>
                s.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || s.Vendor.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || s.StringType.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || s.Handle.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        FilteredSensors.Clear();
        foreach (var s in query)
        {
            FilteredSensors.Add(s);
        }
    }

    // ==================== 6. Audio / TinyALSA 命令 ====================

    [RelayCommand]
    private void SelectAudioSubView(string? sub)
    {
        if (string.IsNullOrWhiteSpace(sub)) return;
        AudioSubView = sub;
    }

    [RelayCommand]
    private async Task RefreshAudioAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        AudioStatusText = Loc.T("正在探测声卡、/dev/snd 节点与 tinymix 语法…");
        try
        {
            var snap = await _driver.CaptureAudioSnapshotAsync(serial, CurrentEnv).ConfigureAwait(true);
            if (snap.CardsStatus == DriverFieldStatus.TransportFailed)
            {
                AudioStatusText = Loc.F($"声卡读取失败：{snap.Meta.StandardError} 请确认设备在线后点「刷新声卡」。");
                StatusBanner = Loc.T("声卡读取失败");
                return;
            }

            DetectedTinyMixSyntax = snap.DetectedSyntax;

            SoundCards.Clear();
            foreach (var c in snap.Cards) SoundCards.Add(c);

            PlaybackEndpoints.Clear();
            CaptureEndpoints.Clear();
            foreach (var ep in snap.Endpoints)
            {
                if (ep.SupportsPlayback) PlaybackEndpoints.Add(ep);
                if (ep.SupportsCapture) CaptureEndpoints.Add(ep);
            }

            SelectedPlaybackEndpoint = PlaybackEndpoints.FirstOrDefault();
            SelectedCaptureEndpoint = CaptureEndpoints.FirstOrDefault();

            if (SoundCards.Count > 0)
            {
                SelectedSoundCard = SoundCards[0];
            }
            else
            {
                AudioStatusText = Loc.T("未发现可用 ALSA 声卡节点。");
            }

            StatusBanner = Loc.F($"声卡 {SoundCards.Count} 张 · 播放端点 {PlaybackEndpoints.Count} 个 · 录制端点 {CaptureEndpoints.Count} 个");
        }
        catch (Exception ex)
        {
            AudioStatusText = Loc.T("探测音频子系统失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadMixerControlsForCardAsync(int cardId)
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        IsBusy = true;
        try
        {
            var (status, msg, controls, _) = await _driver.CaptureTinyMixControlsAsync(
                serial,
                cardId,
                DetectedTinyMixSyntax,
                _mixerBaseline).ConfigureAwait(true);
            _allMixerControls = [.. controls];
            ApplyMixerFilter();
            AudioStatusText = msg;
            if (status == DriverFieldStatus.PermissionDenied)
            {
                StatusBanner = msg;
            }
        }
        catch (Exception ex)
        {
            AudioStatusText = Loc.T("读取 tinymix 控件失败：") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EnrichSelectedMixerDetailAsync(TinyMixControl item)
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        try
        {
            var enriched = await _driver.CaptureTinyMixControlDetailAsync(
                serial,
                item.CardId,
                item,
                DetectedTinyMixSyntax).ConfigureAwait(true);
            if (enriched is not null && SelectedMixerControl?.CtlId == item.CtlId)
            {
                CurrentMixerEnumOptions.Clear();
                foreach (var opt in enriched.EnumOptions)
                {
                    CurrentMixerEnumOptions.Add(opt);
                }
            }
        }
        catch
        {
            // 单控件枚举补充失败不打断用户编辑
        }
    }

    [RelayCommand]
    private void SaveMixerBaseline()
    {
        if (_allMixerControls.Count == 0) return;
        _mixerBaseline = _allMixerControls.ToDictionary(c => c.CtlId, c => c.CurrentValue);
        AudioStatusText = Loc.F($"已保存当前 {_mixerBaseline.Count} 个 Mixer 控件作为对比基准。调节音频场景后点「刷新音频」即可对比差异。");
    }

    [RelayCommand]
    private async Task WriteSelectedMixerControlAsync()
    {
        var serial = GetOnlineSerial();
        var ctl = SelectedMixerControl;
        var val = (MixerEditValue ?? string.Empty).Trim();
        if (serial is null || ctl is null || string.IsNullOrEmpty(val))
        {
            return;
        }

        IsBusy = true;
        ShellDrawer.EchoGuiCommand($"tinymix -D {ctl.CardId} {ctl.CtlId} '{val}'");
        try
        {
            var (ok, readback, msg) = await _driver.WriteTinyMixControlAsync(
                serial,
                ctl.CardId,
                ctl.CtlId,
                val,
                DetectedTinyMixSyntax).ConfigureAwait(true);

            AudioStatusText = msg;
            if (ok)
            {
                var updated = ctl with { CurrentValue = string.IsNullOrWhiteSpace(readback) ? val : readback };
                var idx = _allMixerControls.FindIndex(x => x.CtlId == ctl.CtlId);
                if (idx >= 0) _allMixerControls[idx] = updated;
                ApplyMixerFilter();
                SelectedMixerControl = FilteredMixerControls.FirstOrDefault(x => x.CtlId == ctl.CtlId);
            }
            else
            {
                MessageBox.Show(msg, Loc.T("写入 tinymix 失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyAudioRouteAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null) return;

        var cardId = SelectedSoundCard?.CardId ?? 0;
        var lines = (AudioRouteScript ?? string.Empty).Split('\n');

        IsBusy = true;
        AudioRouteStatus = Loc.T("正在备份原值并按序下发通路配置…");
        try
        {
            var res = await _driver.ApplyAudioRouteStepsAsync(serial, cardId, lines, DetectedTinyMixSyntax).ConfigureAwait(true);
            RouteStepResults.Clear();
            foreach (var s in res.Steps) RouteStepResults.Add(s);

            if (res.Steps.Any(s => s.Executed && s.Succeeded))
            {
                _lastAppliedRouteSteps = res.Steps;
                CanRestoreAudioRoute = true;
            }

            AudioRouteStatus = res.SummaryMessage;
            ShellDrawer.EchoGuiCommand(Loc.F($"应用音频通路步骤 ({res.Steps.Count} 项)"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreAudioRouteAsync()
    {
        var serial = GetOnlineSerial();
        if (serial is null || _lastAppliedRouteSteps.Count == 0) return;

        IsBusy = true;
        AudioRouteStatus = Loc.T("正在按逆序恢复控件原值…");
        try
        {
            var res = await _driver.RestoreAudioRouteStepsAsync(serial, _lastAppliedRouteSteps, DetectedTinyMixSyntax).ConfigureAwait(true);
            RouteStepResults.Clear();
            foreach (var s in res.Steps) RouteStepResults.Add(s);

            if (res.Succeeded)
            {
                _lastAppliedRouteSteps = [];
                CanRestoreAudioRoute = false;
            }

            AudioRouteStatus = res.SummaryMessage;
            ShellDrawer.EchoGuiCommand(Loc.T("逆序恢复音频通路原值"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void BrowsePlayWav()
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("选择测试 WAV 音频文件（留空则自动生成 1kHz 标准正弦波）"),
            Filter = Loc.T("WAV 音频 (*.wav)|*.wav|所有文件 (*.*)|*.*"),
        };
        if (dlg.ShowDialog() == true)
        {
            CustomPlayWavPath = dlg.FileName;
        }
    }

    [RelayCommand]
    private async Task QueryPcmHardwareInfoAsync(PcmEndpointEntry? endpoint)
    {
        var serial = GetOnlineSerial();
        var ep = endpoint ?? SelectedPlaybackEndpoint ?? SelectedCaptureEndpoint;
        if (serial is null || ep is null) return;

        IsBusy = true;
        try
        {
            PcmDiagnosticText = await _driver.QueryPcmInfoAsync(serial, ep.CardId, ep.DeviceId).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task TogglePlayAudioAsync()
    {
        if (IsAudioPlaying)
        {
            StopAudioPlayInternal();
            return;
        }

        var serial = GetOnlineSerial();
        var ep = SelectedPlaybackEndpoint;
        if (serial is null || ep is null)
        {
            MessageBox.Show(Loc.T("请先选择一个可用的播放 PCM 端点。"), Loc.T("音频播放"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string? tempTonePath = null;
        var wavPath = (CustomPlayWavPath ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(wavPath))
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TestEngineer", "tones");
            Directory.CreateDirectory(tempDir);
            tempTonePath = Path.Combine(tempDir, $"sine-1khz-{Guid.NewGuid():N}.wav");
            File.WriteAllBytes(tempTonePath, WavToneGenerator.GenerateSineWavePcm16(durationSeconds: 3, sampleRate: 48000, channels: 2, frequencyHz: 1000));
            wavPath = tempTonePath;
        }

        using var cts = new CancellationTokenSource();
        _audioPlayCts = cts;
        IsAudioPlaying = true;
        PcmDiagnosticText = Loc.F($"正在向 card {ep.CardId} device {ep.DeviceId} 推送并播放测试音频…\n");
        ShellDrawer.EchoGuiCommand($"tinyplay <wav> -D {ep.CardId} -d {ep.DeviceId}");

        try
        {
            var (ok, msg, _) = await _driver.PlayAudioAsync(
                serial,
                ep.CardId,
                ep.DeviceId,
                wavPath,
                line => Application.Current?.Dispatcher.BeginInvoke(() => PcmDiagnosticText += line + Environment.NewLine),
                cts.Token).ConfigureAwait(true);
            AudioStatusText = msg;
            PcmDiagnosticText += msg;
        }
        finally
        {
            _audioPlayCts = null;
            IsAudioPlaying = false;
            if (tempTonePath is not null && File.Exists(tempTonePath))
            {
                try { File.Delete(tempTonePath); }
                catch { /* ignore */ }
            }
        }
    }

    [RelayCommand]
    private async Task ToggleCaptureAudioAsync()
    {
        if (IsAudioCapturing && _activeAudioCaptureSession is not null)
        {
            var exportDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "TestEngineer",
                "Exports");
            Directory.CreateDirectory(exportDir);

            var dlg = new SaveFileDialog
            {
                Title = Loc.T("保存设备端录音 WAV 文件"),
                InitialDirectory = exportDir,
                FileName = $"tinycap-c{_activeAudioCaptureSession.RemoteWavPath.GetHashCode():X4}-{DateTime.Now:yyyyMMdd-HHmmss}.wav",
                Filter = Loc.T("WAV 音频 (*.wav)|*.wav"),
                DefaultExt = ".wav",
            };

            if (dlg.ShowDialog() != true)
            {
                return;
            }

            IsBusy = true;
            AudioStatusText = Loc.T("正在发送隔离 SIGINT 收尾信号并拉取校验 WAV 头…");
            var session = _activeAudioCaptureSession;
            var task = _activeAudioCaptureTask;
            _activeAudioCaptureSession = null;
            _activeAudioCaptureTask = null;
            IsAudioCapturing = false;

            try
            {
                var fin = await _driver.StopAndPullCaptureAudioAsync(session, task, dlg.FileName).ConfigureAwait(true);
                AudioStatusText = fin.SummaryMessage;
                PcmDiagnosticText = fin.Inspection is null
                    ? fin.SummaryMessage
                    : Loc.F($"{fin.SummaryMessage}\nRIFF 诊断: {fin.Inspection.DiagnosticMessage}");

                if (fin.Succeeded)
                {
                    SavedFileNotice.Show(Loc.T("设备录音"), fin.RepairedCopyPath ?? fin.OriginalFilePath);
                }
                else
                {
                    MessageBox.Show(fin.SummaryMessage, Loc.T("录音拉取失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            finally
            {
                IsBusy = false;
            }

            return;
        }

        var serial = GetOnlineSerial();
        var ep = SelectedCaptureEndpoint;
        if (serial is null || ep is null)
        {
            MessageBox.Show(Loc.T("请先选择一个支持录制的 PCM 端点。"), Loc.T("设备端录音"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IsBusy = true;
        ShellDrawer.EchoGuiCommand($"tinycap <isolated_session.wav> -D {ep.CardId} -d {ep.DeviceId} -c {CaptureChannels} -r {CaptureSampleRate} -b {CaptureBits}");
        try
        {
            var (ok, msg, session, runningTask) = await _driver.StartCaptureAudioAsync(
                serial,
                CurrentEnv?.BootId,
                ep.CardId,
                ep.DeviceId,
                CaptureSampleRate,
                CaptureChannels,
                CaptureBits,
                durationSeconds: null,
                line => Application.Current?.Dispatcher.BeginInvoke(() => PcmDiagnosticText += line + Environment.NewLine)).ConfigureAwait(true);

            AudioStatusText = msg;
            PcmDiagnosticText = msg + Environment.NewLine;
            if (ok && session is not null)
            {
                _activeAudioCaptureSession = session;
                _activeAudioCaptureTask = runningTask;
                IsAudioCapturing = true;
            }
            else
            {
                MessageBox.Show(msg, Loc.T("启动录音失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void StopAudioPlayInternal()
    {
        try { _audioPlayCts?.Cancel(); }
        catch { /* ignore */ }
    }

    private async Task AbandonActiveAudioCaptureAsync(CancellationToken ct)
    {
        if (_activeAudioCaptureSession is null) return;
        var tempDiscard = Path.Combine(Path.GetTempPath(), $"te-discard-{Guid.NewGuid():N}.wav");
        try
        {
            _ = await _driver.StopAndPullCaptureAudioAsync(_activeAudioCaptureSession, _activeAudioCaptureTask, tempDiscard, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempDiscard))
            {
                try { File.Delete(tempDiscard); }
                catch { /* ignore */ }
            }
        }
    }

    private async Task AbandonOrphanCaptureSessionAsync(RemoteAudioSession orphan)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tempDiscard = Path.Combine(Path.GetTempPath(), $"te-orphan-{Guid.NewGuid():N}.wav");
        try
        {
            _ = await _driver.StopAndPullCaptureAudioAsync(orphan, null, tempDiscard, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 设备可能已拔出，忽略清理异常
        }
        finally
        {
            if (File.Exists(tempDiscard))
            {
                try { File.Delete(tempDiscard); }
                catch { /* ignore */ }
            }
        }
    }

    private void ApplyMixerFilter()
    {
        var kw = (MixerSearchText ?? string.Empty).Trim();
        var query = _allMixerControls.AsEnumerable();

        if (MixerOnlyDiff)
        {
            query = query.Where(c => c.HasDiff);
        }

        if (!string.IsNullOrEmpty(kw))
        {
            query = query.Where(c =>
                c.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || c.CtlId.ToString(CultureInfo.InvariantCulture).Equals(kw, StringComparison.Ordinal)
                || c.CurrentValue.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        FilteredMixerControls.Clear();
        foreach (var c in query)
        {
            FilteredMixerControls.Add(c);
        }
    }
}
