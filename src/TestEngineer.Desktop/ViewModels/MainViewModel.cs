using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestEngineer.Adb.Parsing;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Services;
using TestEngineer.Mirror;

namespace TestEngineer.Desktop.ViewModels;

public enum AppPage
{
    Device,
    Apps,
    Files,
    Debug,
    Console,
    Cast,
    Developer,
    Driver,
    Nmea,
    About,
    DeviceTest,
}

public sealed partial class DeviceListItem : LocalizedObservableObject
{
    public DeviceListItem(AndroidDevice device, bool isCurrent, string? androidVersion = null, string? buildType = null, DeviceIdentity? identity = null)
    {
        Device = device;
        IsCurrent = isCurrent;
        Identity = identity;
        AndroidVersion = string.IsNullOrWhiteSpace(androidVersion) ? "?" : androidVersion;
        BuildType = string.IsNullOrWhiteSpace(buildType) ? "—" : buildType;
        ModelName = !string.IsNullOrWhiteSpace(device.Model)
            ? device.Model.Replace('_', '-')
            : (device.Product ?? device.Serial);
    }

    internal static string ResolveChannel(AndroidDevice device)
    {
        if (!string.IsNullOrWhiteSpace(device.Usb))
        {
            return "USB";
        }

        if (device.Serial.Contains(':', StringComparison.Ordinal))
        {
            return Loc.T("网络");
        }

        return "USB";
    }

    internal static string FormatStatusLabel(DeviceState state) => state switch
    {
        DeviceState.Device => Loc.T("在线"),
        DeviceState.Unauthorized or DeviceState.Authorizing => Loc.T("待授权"),
        DeviceState.Offline => Loc.T("离线"),
        DeviceState.Connecting => Loc.T("连接中"),
        DeviceState.NoPermissions => Loc.T("无权限"),
        _ => Loc.T("不可用"),
    };

    /// <summary>选择未就绪设备时的提示（未认证单独说明）。</summary>
    internal static (string Title, string Message) FormatUnavailablePrompt(string displayName, DeviceState state) =>
        state is DeviceState.Unauthorized or DeviceState.Authorizing
            ? (Loc.T("等待设备授权"),
                Loc.F($"「{displayName}」已开启 USB 调试，但尚未授权本电脑。\n请在手机上点击「允许 USB 调试」后再试。"))
            : (Loc.T("设备不可用"),
                Loc.F($"「{displayName}」当前不可用（{FormatStatusLabel(state)}）。"));

    public AndroidDevice Device { get; }
    public DeviceIdentity? Identity { get; }
    public bool IsCurrent { get; }
    public string ModelName { get; }
    public string AndroidVersion { get; }
    public string BuildType { get; }
    public string Channel => ResolveChannel(Device);
    public string StatusLabel => FormatStatusLabel(Device.State);
    public string ChipPrimary => $"{ModelName} · Android {AndroidVersion} · {Channel}";
    public string Serial => Device.Serial;
    public bool IsOnline => Device.IsOnline;
    public DeviceState State => Device.State;
}

public sealed partial class MainViewModel : LocalizedObservableObject
{
    private readonly IDeviceContext _devices;
    private readonly IAppSettings _settings;
    private readonly IMirrorSession _mirror;
    private readonly IScreenRecorder _recorder;
    private readonly IAdbProcessRunner _adb;
    private readonly IDebugCommandService _debug;
    private readonly DeviceIdentityService _identities;
    private readonly Notifier _notifier;
    private readonly TaskCenter _tasks;
    private readonly EvidenceService _evidence;
    private TaskItem? _recordTask;
    private DispatcherTimer? _recordClock;
    private readonly DevicePageViewModel _devicePage;
    private readonly AppsPageViewModel _appsPage;
    private readonly FilesPageViewModel _filesPage;
    private readonly DebugPageViewModel _debugPage;
    private readonly ConsolePageViewModel _consolePage;
    private readonly CastPageViewModel _castPage;
    private readonly DeveloperPageViewModel _developerPage;
    private readonly DriverPageViewModel _driverPage;
    private readonly NmeaPageViewModel _nmeaPage;
    private readonly AboutPageViewModel _aboutPage;
    private readonly DeviceTestPageViewModel _deviceTestPage;
    private bool _suppressSelect;
    private bool _preferMirrorRunning = true;
    private string? _activeMirrorSerial;
    private int _mirrorEpoch;
    private int _enrichEpoch;
    private int _mirrorPanelW;
    private int _mirrorPanelH;
    private int _reconnectAttempts;
    private CancellationTokenSource? _reconnectCts;
    private CancellationTokenSource? _orientWatchCts;
    private double _lastMirrorAspect;
    private double _userMirrorWidth = 320;
    private bool _adaptingMirrorWidth;
    private bool _restartingForOrient;
    private bool _aspectTrustedFromVideo;
    private CancellationTokenSource? _orientRestartDebounceCts;

    public event EventHandler? MirrorAttachRequested;
    public event EventHandler<double>? MirrorAspectChanged;
    /// <summary>横竖屏切换导致栏宽变化后，通知窗口在布局完成时强制同步 HWND。</summary>
    public event EventHandler? MirrorLayoutChanged;

    public MainViewModel(
        IDeviceContext devices,
        IAppSettings settings,
        IMirrorSession mirror,
        IScreenRecorder recorder,
        IAdbProcessRunner adb,
        IDebugCommandService debug,
        DeviceIdentityService identities,
        Notifier notifier,
        TaskCenter tasks,
        EvidenceService evidence,
        DevicePageViewModel devicePage,
        AppsPageViewModel appsPage,
        FilesPageViewModel filesPage,
        DebugPageViewModel debugPage,
        ConsolePageViewModel consolePage,
        CastPageViewModel castPage,
        DeveloperPageViewModel developerPage,
        DriverPageViewModel driverPage,
        NmeaPageViewModel nmeaPage,
        AboutPageViewModel aboutPage,
        DeviceTestPageViewModel deviceTestPage)
    {
        _devices = devices;
        _settings = settings;
        _mirror = mirror;
        _recorder = recorder;
        _adb = adb;
        _debug = debug;
        _identities = identities;
        _notifier = notifier;
        _tasks = tasks;
        _evidence = evidence;
        _devicePage = devicePage;
        _appsPage = appsPage;
        _filesPage = filesPage;
        _debugPage = debugPage;
        _consolePage = consolePage;
        _castPage = castPage;
        _developerPage = developerPage;
        _driverPage = driverPage;
        _nmeaPage = nmeaPage;
        _aboutPage = aboutPage;
        _deviceTestPage = deviceTestPage;

        Palette = new CommandPalette(BuildPaletteCommands);
        NavCollapsed = settings.Current.NavCollapsed;
        var savedMirrorWidth = settings.Current.MirrorWidth;
        _userMirrorWidth = savedMirrorWidth >= MirrorPaneMin && savedMirrorWidth <= MirrorPaneMax
            ? savedMirrorWidth
            : 320;
        MirrorWidth = _userMirrorWidth;

        _devices.DevicesChanged += (_, _) => Application.Current.Dispatcher.Invoke(ReloadDevices);
        _devices.CurrentChanged += (_, _) => Application.Current.Dispatcher.Invoke(OnCurrentChanged);
        _mirror.StateChanged += (_, _) => Application.Current.Dispatcher.Invoke(OnMirrorStateChanged);
        _mirror.VideoSizeChanged += (_, size) => Application.Current.Dispatcher.Invoke(() => OnMirrorVideoSize(size));
        _recorder.Interrupted += (_, result) => Application.Current.Dispatcher.BeginInvoke(() => OnRecordingInterrupted(result));

        ReloadDevices();
        // AppPage.Device==0 时赋值不触发 OnCurrentPageChanged，须显式挂上首屏，避免启动空白
        CurrentPage = AppPage.Device;
        CurrentPageViewModel = _devicePage;
        _ = _devicePage.RefreshAsync();
    }

    public ObservableCollection<AndroidDevice> Devices { get; } = [];
    public ObservableCollection<DeviceListItem> DeviceMenuItems { get; } = [];

    public const double MirrorPaneMin = 240;

    public const double MirrorPaneMax = 720;

    /// <summary>用户偏好的投屏栏宽（竖屏/默认）；横屏临时加宽不改此值。</summary>
    public double PreferredMirrorWidth => _userMirrorWidth;

    public DriverPageViewModel DriverPage => _driverPage;

    /// <summary>工作区右下角的提示条。</summary>
    public Notifier Notifier => _notifier;

    /// <summary>Ctrl+K 命令面板。</summary>
    public CommandPalette Palette { get; }

    [RelayCommand]
    private void TogglePalette() => Palette.Toggle();

    private IEnumerable<PaletteCommand> BuildPaletteCommands()
    {
        var pages = Loc.T("页面");
        var actions = Loc.T("操作");
        var devices = Loc.T("设备");

        PaletteCommand Page(string title, string page, string key) =>
            new(title, pages, key, () => NavigateCommand.Execute(page));

        yield return Page(Loc.T("设备信息"), "Device", "Ctrl+1");
        yield return Page(Loc.T("应用"), "Apps", "Ctrl+2");
        yield return Page(Loc.T("文件"), "Files", "Ctrl+3");
        yield return Page(Loc.T("调试指令"), "Debug", "Ctrl+4");
        yield return Page(Loc.T("整机测试"), "DeviceTest", "Ctrl+0");
        yield return Page(Loc.T("控制台"), "Console", "Ctrl+5");
        yield return Page(Loc.T("远程投屏"), "Cast", "Ctrl+6");
        yield return Page(Loc.T("ROM定制"), "Developer", "Ctrl+7");
        yield return Page(Loc.T("驱动分析"), "Driver", "Ctrl+8");
        yield return Page(Loc.T("定位日志"), "Nmea", "Ctrl+9");
        yield return Page(Loc.T("关于"), "About", string.Empty);

        yield return new PaletteCommand(Loc.T("启动投屏"), actions, null, () => StartMirrorCommand.Execute(null));
        yield return new PaletteCommand(Loc.T("停止投屏"), actions, null, () => StopMirrorCommand.Execute(null));
        yield return new PaletteCommand(Loc.T("投屏全屏"), actions, "F11", () => ToggleMirrorFullscreenCommand.Execute(null));
        yield return new PaletteCommand(Loc.T("截屏"), actions, "Ctrl+Shift+S", () => ScreenshotCommand.Execute(null));
        yield return new PaletteCommand(Loc.T("一键证据"), actions, "Ctrl+Shift+E", () => CaptureEvidenceCommand.Execute(null));
        yield return new PaletteCommand(Loc.T("刷新设备"), actions, null, () => RefreshDevicesCommand.Execute(null));
        yield return new PaletteCommand(Loc.T("折叠或展开导航"), actions, "Ctrl+B", () => ToggleNavCommand.Execute(null));
        yield return new PaletteCommand(Loc.T("任务中心"), actions, null, () => _tasks.IsOpen = true);

        foreach (var item in DeviceMenuItems.Where(x => !x.IsCurrent))
        {
            var target = item;
            var label = target.Identity?.FullLabel ?? target.ModelName;
            yield return new PaletteCommand(Loc.F($"切换到 {label}"), devices, null, () => SelectDeviceFromMenuCommand.Execute(target));
        }
    }

    /// <summary>状态栏右侧的任务中心。</summary>
    public TaskCenter Tasks => _tasks;

    /// <summary>一键证据（投屏工具栏按钮、Ctrl+Shift+E）。</summary>
    public EvidenceService Evidence => _evidence;

    public string EvidenceLabel => Loc.T("一键证据");

    public string EvidenceToolTip => Loc.T("一键证据（Ctrl+Shift+E）：截屏、logcat、栈顶 Activity、设备信息");

    public string EvidenceOptionsLabel => Loc.T("取证设置");

    /// <summary>录屏时窗口标题带前缀，任务栏上也能看到。</summary>
    public string WindowTitle => IsRecording ? Loc.T("录屏中 · TestEngineer") : "TestEngineer";

    [RelayCommand]
    private async Task CaptureEvidenceAsync() => await _evidence.CaptureAsync().ConfigureAwait(true);

    [ObservableProperty] private AndroidDevice? _selectedDevice;
    [ObservableProperty] private AppPage _currentPage;
    [ObservableProperty] private bool _navCollapsed;
    [ObservableProperty] private double _mirrorWidth = 320;
    [ObservableProperty] private string _statusText = Loc.T("就绪");
    [ObservableProperty] private string _mirrorStatus = Loc.T("投屏未启动");
    [ObservableProperty] private object? _currentPageViewModel;
    [ObservableProperty] private bool _isDeviceMenuOpen;
    [ObservableProperty] private string _chipPrimaryText = Loc.T("未连接设备");
    [ObservableProperty] private string _chipBuildTag = "—";
    [ObservableProperty] private string _chipStatusText = Loc.T("离线");
    [ObservableProperty] private bool _chipIsOnline;
    [ObservableProperty] private bool _isMirrorFullscreen;
    [ObservableProperty] private string _mirrorFullscreenLabel = Loc.T("全屏");
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private DeviceIdentity? _currentIdentity;

    /// <summary>如「录制中 00:42」；启动中为「正在启动录屏…」；未录屏时为空。</summary>
    [ObservableProperty] private string _recordingBadgeText = string.Empty;

    /// <summary>正在拉起录屏进程、还没确认开始写文件。</summary>
    [ObservableProperty] private bool _isRecordStarting;

    /// <summary>正在结束录屏、等文件写完。</summary>
    [ObservableProperty] private bool _isRecordStopping;

    /// <summary>投屏重连提示，如「正在重新连接…（第 2 次）」；不在重连时为空。</summary>
    [ObservableProperty] private string _mirrorReconnectText = string.Empty;
    [ObservableProperty] private string _recordActionLabel = Loc.T("录屏开始");

    /// <summary>录屏状态条：启动中、录制中、保存中都显示。</summary>
    public bool IsRecordBadgeVisible => IsRecording || IsRecordStarting || IsRecordStopping;

    partial void OnIsRecordStartingChanged(bool value) => RefreshRecordState();

    partial void OnIsRecordStoppingChanged(bool value) => RefreshRecordState();

    partial void OnIsRecordingChanged(bool value)
    {
        OnPropertyChanged(nameof(WindowTitle));
        if (value)
        {
            if (_recordClock is null)
            {
                _recordClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _recordClock.Tick += (_, _) => UpdateRecordingBadge();
            }

            _recordClock.Start();
        }
        else
        {
            _recordClock?.Stop();
        }

        RefreshRecordState();
        if (!value && _recordTask is { } orphan)
        {
            // 录屏不是经由「录屏结束」收尾的（设备断开、退出等）。
            _recordTask = null;
            orphan.Complete(RunningTaskStatus.Failed, Loc.T("录屏被中断"));
        }
    }

    private void RefreshRecordState()
    {
        RecordActionLabel = IsRecordStopping
            ? Loc.T("正在保存录屏…")
            : IsRecordStarting
                ? Loc.T("正在启动录屏…")
                : IsRecording ? Loc.T("录屏结束") : Loc.T("录屏开始");
        OnPropertyChanged(nameof(IsRecordBadgeVisible));
        UpdateRecordingBadge();
    }

    partial void OnIsMirrorFullscreenChanged(bool value)
    {
        MirrorFullscreenLabel = value ? Loc.T("退出全屏") : Loc.T("全屏");
        MirrorLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleMirrorFullscreen() => IsMirrorFullscreen = !IsMirrorFullscreen;

    partial void OnSelectedDeviceChanged(AndroidDevice? value)
    {
        if (_suppressSelect || value is null) return;
        if (!value.IsOnline)
        {
            var (title, message) = DeviceListItem.FormatUnavailablePrompt(value.DisplayName, value.State);
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
            _suppressSelect = true;
            SelectedDevice = _devices.Current;
            _suppressSelect = false;
            return;
        }

        if (_devices.Current?.Serial != value.Serial)
        {
            if (IsRecording)
            {
                if (!ConfirmSwitchWhileRecording())
                {
                    _suppressSelect = true;
                    SelectedDevice = _devices.Current;
                    _suppressSelect = false;
                    return;
                }

                _ = SwitchAfterRecordingAsync(value.Serial);
                return;
            }

            _devices.Select(value.Serial);
        }
    }

    private void UpdateRecordingBadge()
    {
        if (IsRecordStopping)
        {
            RecordingBadgeText = Loc.T("正在保存录屏…");
            return;
        }

        if (IsRecordStarting)
        {
            RecordingBadgeText = Loc.T("正在启动录屏…");
            return;
        }

        if (!IsRecording)
        {
            RecordingBadgeText = string.Empty;
            return;
        }

        var started = _recorder.StartedUtc ?? DateTime.UtcNow;
        var clock = FormatDuration(DateTime.UtcNow - started);
        RecordingBadgeText = Loc.F($"录制中 {clock}");
    }

    private static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return elapsed.TotalHours >= 1
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}");
    }

    private static bool ConfirmSwitchWhileRecording() =>
        ModalSession.Alert(
            Loc.T("正在录屏。切换设备会结束录屏并保存文件，继续吗？"),
            Loc.T("切换设备"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private async Task SwitchAfterRecordingAsync(string serial)
    {
        await FinishRecordingAsync().ConfigureAwait(true);
        _devices.Select(serial);
    }

    partial void OnCurrentPageChanged(AppPage value)
    {
        CurrentPageViewModel = value switch
        {
            AppPage.Device => _devicePage,
            AppPage.Apps => _appsPage,
            AppPage.Files => _filesPage,
            AppPage.Debug => _debugPage,
            AppPage.DeviceTest => _deviceTestPage,
            AppPage.Console => _consolePage,
            AppPage.Cast => _castPage,
            AppPage.Developer => _developerPage,
            AppPage.Driver => _driverPage,
            AppPage.Nmea => _nmeaPage,
            AppPage.About => _aboutPage,
            _ => _devicePage,
        };

        if (value == AppPage.Device)
        {
            _ = _devicePage.RefreshAsync();
        }
        else if (value == AppPage.Driver)
        {
            _ = _driverPage.OnPageActivatedAsync();
        }
    }

    private bool _navTransient;
    private bool _navAutoCollapsed;

    partial void OnNavCollapsedChanged(bool value)
    {
        // 窄窗口自动折叠只是临时状态，不写回用户偏好
        if (!_navTransient)
        {
            _settings.Current.NavCollapsed = value;
        }
    }

    /// <summary>窗口过窄时临时折叠导航，变宽后按用户偏好恢复。</summary>
    public void ApplyNarrowLayout(bool narrow)
    {
        _navTransient = true;
        try
        {
            if (narrow && !NavCollapsed)
            {
                NavCollapsed = true;
                _navAutoCollapsed = true;
            }
            else if (!narrow && _navAutoCollapsed)
            {
                NavCollapsed = _settings.Current.NavCollapsed;
                _navAutoCollapsed = false;
            }
        }
        finally
        {
            _navTransient = false;
        }
    }

    partial void OnMirrorWidthChanged(double value)
    {
        var clamped = Math.Clamp(value, MirrorPaneMin, MirrorPaneMax);
        if (Math.Abs(clamped - value) > 0.5)
        {
            MirrorWidth = clamped;
            return;
        }

        // 横竖屏自动加宽不写回用户偏好；仅用户拖拽分隔条时持久化
        if (!_adaptingMirrorWidth)
        {
            _userMirrorWidth = clamped;
            _settings.Current.MirrorWidth = (int)clamped;
        }
    }

    [RelayCommand]
    private void Navigate(string page)
    {
        if (Enum.TryParse<AppPage>(page, ignoreCase: true, out var p))
        {
            CurrentPage = p;
        }
    }

    [RelayCommand]
    private void ToggleNav()
    {
        // 用户主动切换即视为新的偏好
        _navAutoCollapsed = false;
        NavCollapsed = !NavCollapsed;
    }

    [RelayCommand]
    private void ToggleDeviceMenu() => IsDeviceMenuOpen = !IsDeviceMenuOpen;

    [RelayCommand]
    private void CloseDeviceMenu() => IsDeviceMenuOpen = false;

    [RelayCommand]
    private void SelectDeviceFromMenu(DeviceListItem? item)
    {
        if (item is null) return;
        if (!item.IsOnline)
        {
            var (title, message) = DeviceListItem.FormatUnavailablePrompt(item.ModelName, item.State);
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IsDeviceMenuOpen = false;
        if (IsRecording && !string.Equals(_devices.Current?.Serial, item.Serial, StringComparison.Ordinal))
        {
            if (ConfirmSwitchWhileRecording())
            {
                _ = SwitchAfterRecordingAsync(item.Serial);
            }

            return;
        }

        _devices.Select(item.Serial);
    }

    [RelayCommand]
    private async Task StartMirrorAsync()
    {
        _preferMirrorRunning = true;
        await StartMirrorCoreAsync();
    }

    [RelayCommand]
    private async Task StartMirrorRecordAsync()
    {
        if (IsRecordStarting || IsRecordStopping)
        {
            return;
        }

        if (IsRecording)
        {
            await FinishRecordingAsync();
            return;
        }

        var device = _devices.Current;
        if (device is null || !device.IsOnline)
        {
            _notifier.Warn(Loc.T("需要一台在线设备才能录屏。"));
            return;
        }

        var serial = device.Serial;
        string path;
        try
        {
            path = _castPage.CreateRecordPath(serial);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ErrorDialog.Show(Loc.T("录屏启动失败"), ex.Message, serial: serial);
            return;
        }

        IsRecordStarting = true;
        try
        {
            await _recorder.StartAsync(serial, path, _castPage.ToRecordOptions());
            _recordTask = _tasks.Start(Loc.T("录屏"), serial, notifyOnSuccess: false);
            IsRecording = true;
            _notifier.Info(Loc.T("录屏已开始，再点一次录屏按钮结束。"));
        }
        catch (Exception ex)
        {
            TryDeleteEmptyFile(path);
            ErrorDialog.Show(Loc.T("录屏启动失败"), ex.Message, serial: serial);
        }
        finally
        {
            IsRecordStarting = false;
        }
    }

    private void OnRecordingInterrupted(ScreenRecordResult result)
    {
        var task = _recordTask;
        _recordTask = null;
        IsRecording = false;
        var detail = result.Error ?? Loc.T("录屏进程意外退出（设备可能已断开）。");
        task?.Complete(result.Saved ? RunningTaskStatus.Succeeded : RunningTaskStatus.Failed, result.Saved ? Loc.T("录屏被中断，已保存已录制的部分") : detail, result.Saved ? result.Path : null);
        if (result.Saved)
        {
            _notifier.Warn(Loc.F($"录屏被中断，已保存 {FormatDuration(result.Duration)}：{System.IO.Path.GetFileName(result.Path)}"), Loc.T("打开所在位置"), () => ShellReveal.Reveal(result.Path));
        }
        else
        {
            TryDeleteEmptyFile(result.Path);
            ErrorDialog.Show(Loc.T("录屏失败"), detail + Environment.NewLine + result.Path);
        }
    }

    private static void TryDeleteEmptyFile(string path)
    {
        try
        {
            if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length == 0)
            {
                System.IO.File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // 留着空文件不影响使用。
        }
    }

    private async Task StartMirrorCoreAsync()
    {
        if (_devices.Current is null || !_devices.Current.IsOnline)
        {
            MirrorStatus = Loc.T("无在线设备");
            return;
        }

        var epoch = ++_mirrorEpoch;
        var serial = _devices.Current.Serial;
        _activeMirrorSerial = serial;
        StopOrientationWatch();
        try
        {
            MirrorStatus = Loc.T("正在启动 scrcpy…");

            // dumpsys 在旋转瞬间常滞后；若已有 Texture 确认的比例，禁止被旧 dumpsys 覆盖
            var probed = await QueryAspectRatioAsync(serial).ConfigureAwait(true);
            if (epoch != _mirrorEpoch) return;
            var aspect = ResolveStartAspect(probed);
            if (aspect > 0.05)
            {
                ApplyDeviceAspect(aspect, fromVideo: _aspectTrustedFromVideo);
            }

            // 初始窗口按视频比 letterbox，与嵌入后子窗口尺寸一致，避免 SDL 起步就拉伸
            var (embedW, embedH) = ComputeEmbedSize(aspect > 0.05 ? aspect : _lastMirrorAspect);
            var options = _castPage.ToOptions(null, embedW, embedH);
            await _mirror.StartAsync(_devices.Current, options).ConfigureAwait(true);
            if (epoch != _mirrorEpoch) return;

            _reconnectAttempts = 0;

            MirrorStatus = _mirror.WindowHandle == IntPtr.Zero
                ? Loc.T("已启动（等待窗口嵌入）")
                : Loc.T("投屏运行中");
            MirrorAttachRequested?.Invoke(this, EventArgs.Empty);
            UpdateStatus();
            StartOrientationWatch(serial, epoch);
        }
        catch (Exception ex)
        {
            if (epoch != _mirrorEpoch) return;
            MirrorStatus = Loc.T("启动失败：") + ex.Message;

            _activeMirrorSerial = null;
            StopOrientationWatch();
            MirrorAttachRequested?.Invoke(this, EventArgs.Empty);
            ScheduleReconnect();
        }
    }

    /// <summary>
    /// 启动/重建时选用的比例：Texture 已确认则优先，避免第二轮竖屏被滞后 dumpsys 写回横屏比。
    /// </summary>
    private double ResolveStartAspect(double probed)
    {
        if (_aspectTrustedFromVideo && _lastMirrorAspect > 0.05)
        {
            if (probed > 0.05 && (probed >= 1.0) == (_lastMirrorAspect >= 1.0))
            {
                // 同向时可用 dumpsys 精修数值
                return probed;
            }

            return _lastMirrorAspect;
        }

        if (probed > 0.05)
        {
            return probed;
        }

        return _lastMirrorAspect;
    }

    private void OnMirrorVideoSize(MirrorVideoSize size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;

        var aspect = size.AspectRatio;
        var prev = _lastMirrorAspect;
        _aspectTrustedFromVideo = true;
        // 横↔竖翻转时 SDL 嵌入窗口易错乱，重建会话最稳
        var flipped = prev > 0.05 && (prev >= 1.0) != (aspect >= 1.0);
        ApplyDeviceAspect(aspect, fromVideo: true);
        if (flipped)
        {
            ScheduleOrientRestart();
        }
    }

    /// <summary>合并快速连续的横竖切换，去掉固定冷却（否则第二轮常被跳过）。</summary>
    private void ScheduleOrientRestart()
    {
        if (!_preferMirrorRunning) return;
        _orientRestartDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _orientRestartDebounceCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (token.IsCancellationRequested || !_preferMirrorRunning) return;
                await RestartMirrorForOrientationAsync();
            });
        }, token);
    }

    private async Task RestartMirrorForOrientationAsync()
    {
        if (_restartingForOrient || !_preferMirrorRunning) return;
        if (_devices.Current is null || !_devices.Current.IsOnline) return;

        _restartingForOrient = true;
        try
        {
            MirrorStatus = Loc.T("方向已切换，正在重建投屏…");
            await StartMirrorCoreAsync();
        }
        finally
        {
            _restartingForOrient = false;
        }
    }

    /// <summary>
    /// 按设备画面比例调整右侧栏宽度，并通知 HWND letterbox。
    /// 横屏加宽栏位；竖屏恢复用户宽度。
    /// </summary>
    private void ApplyDeviceAspect(double aspect, bool fromVideo)
    {
        if (aspect <= 0.05)
        {
            return;
        }

        var changed = Math.Abs(aspect - _lastMirrorAspect) >= 0.03;
        _lastMirrorAspect = aspect;
        MirrorAspectChanged?.Invoke(this, aspect);

        var before = MirrorWidth;
        AdaptMirrorColumnWidth(aspect);
        if (changed || Math.Abs(MirrorWidth - before) > 0.5)
        {
            MirrorStatus = aspect >= 1.0
                ? (fromVideo ? Loc.T("投屏运行中（横屏）") : Loc.T("投屏运行中（横屏自适应）"))
                : (fromVideo ? Loc.T("投屏运行中（竖屏）") : Loc.T("投屏运行中（竖屏自适应）"));
            MirrorLayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void AdaptMirrorColumnWidth(double aspect)
    {
        _adaptingMirrorWidth = true;
        try
        {
            if (aspect >= 1.0)
            {
                // 横屏至少加到能放下画面；已经更宽时保持用户当前宽度
                MirrorWidth = Math.Clamp(Math.Max(480, _userMirrorWidth), 360, MirrorPaneMax);
            }
            else
            {
                MirrorWidth = Math.Clamp(_userMirrorWidth, MirrorPaneMin, MirrorPaneMax);
            }
        }
        finally
        {
            _adaptingMirrorWidth = false;
        }
    }

    private void StartOrientationWatch(string serial, int epoch)
    {
        StopOrientationWatch();
        var cts = new CancellationTokenSource();
        _orientWatchCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1500, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (epoch != _mirrorEpoch || !_preferMirrorRunning)
                {
                    return;
                }

                double aspect;
                var fromVideo = false;
                if (_mirror.VideoSize is { Width: > 0, Height: > 0 } vs)
                {
                    aspect = vs.AspectRatio;
                    fromVideo = true;
                }
                else
                {
                    // 已有 Texture 真源时，不再用可能滞后的 dumpsys 改比例
                    if (_aspectTrustedFromVideo)
                    {
                        continue;
                    }

                    try
                    {
                        aspect = await QueryAspectRatioAsync(serial).ConfigureAwait(false);
                    }
                    catch
                    {
                        continue;
                    }
                }

                if (aspect <= 0.05 || Math.Abs(aspect - _lastMirrorAspect) < 0.03)
                {
                    continue;
                }

                var prev = _lastMirrorAspect;
                var flipped = prev > 0.05 && (prev >= 1.0) != (aspect >= 1.0);
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (epoch != _mirrorEpoch || !_preferMirrorRunning)
                    {
                        return;
                    }

                    if (fromVideo)
                    {
                        _aspectTrustedFromVideo = true;
                    }

                    ApplyDeviceAspect(aspect, fromVideo: fromVideo);
                    if (flipped)
                    {
                        ScheduleOrientRestart();
                    }
                });
            }
        }, token);
    }

    private void StopOrientationWatch()
    {
        _orientWatchCts?.Cancel();
        _orientWatchCts = null;
        _orientRestartDebounceCts?.Cancel();
    }

    /// <summary>由 MainWindow 汇报右侧投屏舞台客户区尺寸（物理像素）。</summary>
    public void ReportMirrorPanelSize(double width, double height)
    {
        _mirrorPanelW = Math.Max(0, (int)Math.Round(width));
        _mirrorPanelH = Math.Max(0, (int)Math.Round(height));
    }

    private (int W, int H) ComputeEmbedSize(double aspect)
    {
        var hostW = _mirrorPanelW > 0 ? _mirrorPanelW : Math.Max(200, (int)Math.Round(MirrorWidth - 16));
        var hostH = _mirrorPanelH > 0 ? _mirrorPanelH : 560;
        var fit = MirrorFrame.Fit(hostW, hostH, aspect);
        return (fit.Width, fit.Height);
    }

    private void OnMirrorStateChanged()
    {
        UpdateStatus();
        MirrorAttachRequested?.Invoke(this, EventArgs.Empty);
        if (_mirror.State == MirrorSessionState.Failed && _preferMirrorRunning)
        {
            MirrorStatus = Loc.T("投屏中断，正在重连…");
            ScheduleReconnect();
        }
        else if (_mirror.State == MirrorSessionState.Running)
        {
            _reconnectAttempts = 0;
            MirrorReconnectText = string.Empty;
        }
    }

    private void ScheduleReconnect()
    {
        if (!_preferMirrorRunning) return;
        if (_reconnectAttempts >= 5)
        {
            MirrorReconnectText = string.Empty;
            MirrorStatus = Loc.T("投屏已断开，点「启动投屏」重试");
            return;
        }

        if (_mirror.State is MirrorSessionState.Starting) return;
        _reconnectCts?.Cancel();
        _reconnectCts = new CancellationTokenSource();
        var token = _reconnectCts.Token;
        var delayMs = Math.Min(8000, 800 * (1 << _reconnectAttempts));
        _reconnectAttempts++;
        MirrorReconnectText = _reconnectAttempts >= 2
            ? Loc.F($"正在重新连接…（第 {_reconnectAttempts} 次）")
            : Loc.T("正在重新连接…");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                await Application.Current.Dispatcher.InvokeAsync(async () =>
                {
                    if (!_preferMirrorRunning || token.IsCancellationRequested) return;
                    if (_mirror.State is MirrorSessionState.Starting or MirrorSessionState.Running) return;
                    await EnsureMirrorForCurrentAsync();
                });
            }
            catch (OperationCanceledException)
            {
                // ignore
            }
        }, token);
    }

    /// <summary>用户没有手动停止时，投屏应保持运行。</summary>
    public bool MirrorShouldRun => _preferMirrorRunning;

    /// <summary>先关掉当前会话，但不改变「应保持运行」。加载框显示期间用。</summary>
    public async Task PauseMirrorForReloadAsync()
    {
        if (!_preferMirrorRunning) return;

        _reconnectCts?.Cancel();
        StopOrientationWatch();
        _reconnectAttempts = 0;
        if (_mirror.State is MirrorSessionState.Running or MirrorSessionState.Starting)
        {
            _mirrorEpoch++;
            await _mirror.StopAsync();
        }

        if (_preferMirrorRunning)
        {
            MirrorStatus = Loc.T("正在加载投屏…");
            MirrorAttachRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>按现在的舞台尺寸再启动。调用前应已经停掉旧会话。</summary>
    public async Task RestartMirrorAsync()
    {
        if (!_preferMirrorRunning) return;
        if (_devices.Current is null || !_devices.Current.IsOnline) return;
        await StartMirrorCoreAsync();
    }

    [RelayCommand]
    private async Task StopMirrorAsync()
    {
        _preferMirrorRunning = false;
        MirrorReconnectText = string.Empty;
        _reconnectCts?.Cancel();
        StopOrientationWatch();
        _reconnectAttempts = 0;
        _mirrorEpoch++;
        _activeMirrorSerial = null;
        await _mirror.StopAsync();

        MirrorStatus = Loc.T("投屏已停止");
        MirrorAttachRequested?.Invoke(this, EventArgs.Empty);
        UpdateStatus();
    }

    /// <summary>结束录屏并等文件写完；投屏不受影响。</summary>
    private async Task FinishRecordingAsync()
    {
        if (!IsRecording || IsRecordStopping)
        {
            return;
        }

        var task = _recordTask;
        _recordTask = null;
        IsRecordStopping = true;
        ScreenRecordResult? result;
        try
        {
            result = await _recorder.StopAsync();
        }
        finally
        {
            IsRecordStopping = false;
            IsRecording = false;
        }

        if (result is null)
        {
            task?.Complete(RunningTaskStatus.Cancelled);
            return;
        }

        var duration = FormatDuration(result.Duration);
        task?.Complete(
            result.Saved ? RunningTaskStatus.Succeeded : RunningTaskStatus.Failed,
            result.Saved ? Loc.F($"时长 {duration}") : result.Error,
            result.Saved ? result.Path : null);
        if (result.Saved)
        {
            _notifier.Success(
                Loc.F($"录屏已结束（{duration}）：{System.IO.Path.GetFileName(result.Path)}"),
                Loc.T("打开所在位置"),
                () => ShellReveal.Reveal(result.Path));
        }
        else
        {
            SavedFileNotice.Show(Loc.T("录屏"), result.Path, failed: true, detail: result.Error);
        }
    }

    /// <summary>关窗口前调用：把正在进行的录屏收尾，保证 mp4 可播放。不弹窗。</summary>
    public async Task StopRecordingForExitAsync()
    {
        if (_recorder.State == ScreenRecorderState.Idle)
        {
            return;
        }

        var task = _recordTask;
        _recordTask = null;
        var result = await _recorder.StopAsync().ConfigureAwait(true);
        IsRecording = false;
        task?.Complete(result?.Saved == true ? RunningTaskStatus.Succeeded : RunningTaskStatus.Failed, null, result?.Saved == true ? result.Path : null);
    }

    [RelayCommand]
    private async Task SendKeyAsync(string? keycode)
    {
        var serial = _devices.Current?.Serial;
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(keycode)) return;
        await _adb.RunAsync(["shell", "input", "keyevent", keycode], serial, TimeSpan.FromSeconds(10));
    }

    public string CopyDeviceTextLabel => Loc.T("复制设备文字");
    public string CopyDeviceTextToolTip => Loc.T("先在设备中选中文字，再复制到 Windows 剪贴板");

    private bool CanCopyDeviceText() => _devices.Current?.IsOnline == true && _mirror.State == MirrorSessionState.Running;

    [RelayCommand(CanExecute = nameof(CanCopyDeviceText))]
    private async Task CopyDeviceTextAsync()
    {
        if (!CanCopyDeviceText()) return;
        var serial = _devices.Current!.Serial;
        try
        {
            var result = await _adb.RunAsync(["shell", "input", "keyevent", "KEYCODE_COPY"], serial, TimeSpan.FromSeconds(10));
            MirrorStatus = result.Succeeded
                ? Loc.T("已请求设备复制；请在 Windows 中粘贴。未更新时请先在设备中选中文字。")
                : Loc.T("复制请求失败，请检查设备连接后重试：") + result.FailureMessage;
        }
        catch (Exception ex)
        {
            MirrorStatus = Loc.T("复制请求失败，请检查设备连接后重试：") + ex.Message;
        }
    }

    [RelayCommand]
    private async Task ScreenshotAsync()
    {
        var serial = _devices.Current?.Serial;
        if (string.IsNullOrWhiteSpace(serial)) return;
        var dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "TestEngineer", "Exports");
        System.IO.Directory.CreateDirectory(dir);
        var path = System.IO.Path.Combine(dir, $"screenshot-{serial}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        var result = await _debug.CaptureScreenshotAsync(serial, path);
        if (result.Succeeded)
        {
            MirrorStatus = Loc.T("投屏运行中");
            SavedFileNotice.Show(Loc.T("截屏"), path);
        }
        else
        {
            MirrorStatus = Loc.T("截屏失败：") + result.FailureMessage;
            SavedFileNotice.Show(Loc.T("截屏"), path, failed: true, detail: result.FailureMessage);
        }
    }

    [RelayCommand]
    private async Task RefreshDevicesAsync()
    {
        await _devices.RefreshAsync();
        IsDeviceMenuOpen = true;
    }

    /// <summary>窗口即将关闭：取消重连，避免 scrcpy 退出瞬间又被拉起来。</summary>
    public void StopMirrorForExit()
    {
        _preferMirrorRunning = false;
        _reconnectCts?.Cancel();
        StopOrientationWatch();
        _orientRestartDebounceCts?.Cancel();
        _mirrorEpoch++;
    }

    /// <summary>窗口 Loaded 后调用：有在线设备则默认开投屏。</summary>
    public Task InitializeMirrorAsync() => EnsureMirrorForCurrentAsync();

    private async Task EnsureMirrorForCurrentAsync()
    {
        var cur = _devices.Current;
        if (!_preferMirrorRunning)
        {
            return;
        }

        if (cur is null || !cur.IsOnline)
        {
            if (_mirror.State is MirrorSessionState.Running or MirrorSessionState.Starting)
            {
                _mirrorEpoch++;
                _activeMirrorSerial = null;
                StopOrientationWatch();
                await _mirror.StopAsync();
                MirrorStatus = Loc.T("无在线设备");
                MirrorAttachRequested?.Invoke(this, EventArgs.Empty);
                UpdateStatus();
            }

            return;
        }

        if (string.Equals(_activeMirrorSerial, cur.Serial, StringComparison.Ordinal)
            && _mirror.State is MirrorSessionState.Running or MirrorSessionState.Starting)
        {
            return;
        }

        await StartMirrorCoreAsync();
    }

    private async Task<double> QueryAspectRatioAsync(string serial)
    {
        try
        {
            var sizeTask = _adb.RunAsync(["shell", "wm", "size"], serial, TimeSpan.FromSeconds(5));
            var rotTask = _adb.RunAsync(["shell", "dumpsys", "display"], serial, TimeSpan.FromSeconds(5));
            await Task.WhenAll(sizeTask, rotTask).ConfigureAwait(false);

            var sizeResult = await sizeTask.ConfigureAwait(false);
            var rotResult = await rotTask.ConfigureAwait(false);
            var size = WmParser.ParseSize(sizeResult.StandardOutput);
            if (size is not { Width: > 0, Height: > 0 })
            {
                return 0;
            }

            var rotation = WmParser.ParseRotation(rotResult.StandardOutput);
            if (rotation is null)
            {
                // 部分机型 rotation 只在 window dumpsys 里
                var win = await _adb.RunAsync(["shell", "dumpsys", "window", "displays"], serial, TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                rotation = WmParser.ParseRotation(win.StandardOutput);
            }

            var oriented = WmParser.ApplyRotation(size.Value, rotation) ?? size.Value;
            return (double)oriented.Width / oriented.Height;
        }
        catch
        {
            // ignore
        }

        return 0;
    }

    private void ReloadDevices()
    {
        Devices.Clear();
        foreach (var d in _devices.Devices)
        {
            Devices.Add(d);
        }

        _suppressSelect = true;
        SelectedDevice = _devices.Current;
        _suppressSelect = false;
        RebuildDeviceMenu();
        UpdateChip();
        UpdateStatus();
        _ = EnrichDeviceMenuAsync();
    }

    private void OnCurrentChanged()
    {
        var previous = CurrentIdentity;
        _suppressSelect = true;
        SelectedDevice = _devices.Current;
        _suppressSelect = false;
        RebuildDeviceMenu();
        UpdateChip();
        NotifyTasksLeftBehind(previous);
        UpdateStatus();
        // 换机后清空方向缓存，避免沿用上一台的 Texture 比例
        _aspectTrustedFromVideo = false;
        _lastMirrorAspect = 0;
        _orientRestartDebounceCts?.Cancel();
        if (CurrentPage == AppPage.Device)
        {
            _ = _devicePage.RefreshAsync();
        }

        // 切换设备时自动跟到新机（用户手动停止后不自动再起）
        _ = EnsureMirrorForCurrentAsync();
    }

    private void RebuildDeviceMenu(IReadOnlyDictionary<string, (string Android, string Build)>? enrich = null)
    {
        DeviceMenuItems.Clear();
        var currentSerial = _devices.Current?.Serial;
        foreach (var d in _devices.Devices)
        {
            string? android = null;
            string? build = null;
            if (enrich is not null && enrich.TryGetValue(d.Serial, out var meta))
            {
                android = meta.Android;
                build = meta.Build;
            }

            DeviceMenuItems.Add(new DeviceListItem(
                d,
                string.Equals(d.Serial, currentSerial, StringComparison.Ordinal),
                android,
                build,
                _identities.Get(d)));
        }
    }

    private async Task EnrichDeviceMenuAsync()
    {
        var epoch = ++_enrichEpoch;
        var list = _devices.Devices.ToList();
        var map = new Dictionary<string, (string Android, string Build)>(StringComparer.Ordinal);
        foreach (var d in list)
        {
            if (epoch != _enrichEpoch) return;
            if (!d.IsOnline) continue;
            try
            {
                var r = await _adb.RunAsync(
                    ["shell", "getprop", "ro.build.version.release"],
                    d.Serial,
                    TimeSpan.FromSeconds(4));
                var android = (r.StandardOutput ?? "").Trim();
                var r2 = await _adb.RunAsync(
                    ["shell", "getprop", "ro.build.type"],
                    d.Serial,
                    TimeSpan.FromSeconds(4));
                var build = (r2.StandardOutput ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(android) || !string.IsNullOrWhiteSpace(build))
                {
                    map[d.Serial] = (android, build);
                }
            }
            catch
            {
                // ignore per-device
            }
        }

        if (epoch != _enrichEpoch) return;
        Application.Current?.Dispatcher.Invoke(() =>
        {
            RebuildDeviceMenu(map);
            UpdateChip(map);
        });
    }

    /// <summary>切换设备时，提醒旧设备上仍在运行的任务（不阻断切换）。</summary>
    private void NotifyTasksLeftBehind(DeviceIdentity? previous)
    {
        if (previous is null || string.Equals(previous.Serial, CurrentIdentity?.Serial, StringComparison.Ordinal))
        {
            return;
        }

        var left = _tasks.ActiveFor(previous.Serial).Count;
        if (left > 0)
        {
            _notifier.Info(Loc.F($"{left} 个任务仍在 {previous.FullLabel} 上运行"), Loc.T("查看"), () => _tasks.IsOpen = true);
        }
    }

    private void UpdateChip(IReadOnlyDictionary<string, (string Android, string Build)>? enrich = null)
    {
        var cur = _devices.Current;
        CurrentIdentity = cur is null ? null : _identities.Get(cur);
        if (cur is null)
        {
            ChipPrimaryText = Loc.T("未连接设备");
            ChipBuildTag = "—";
            ChipStatusText = Loc.T("离线");
            ChipIsOnline = false;
            return;
        }

        var model = !string.IsNullOrWhiteSpace(cur.Model)
            ? cur.Model.Replace('_', '-')
            : (cur.Product ?? cur.Serial);
        var channel = DeviceListItem.ResolveChannel(cur);
        var android = "?";
        var build = "—";
        if (enrich is not null && enrich.TryGetValue(cur.Serial, out var meta))
        {
            if (!string.IsNullOrWhiteSpace(meta.Android)) android = meta.Android;
            if (!string.IsNullOrWhiteSpace(meta.Build)) build = meta.Build;
        }
        else
        {
            var existing = DeviceMenuItems.FirstOrDefault(x => x.Serial == cur.Serial);
            if (existing is not null)
            {
                android = existing.AndroidVersion;
                build = existing.BuildType;
            }
        }

        ChipPrimaryText = $"{model} · Android {android} · {channel}";
        ChipBuildTag = build;
        ChipIsOnline = cur.IsOnline;
        ChipStatusText = DeviceListItem.FormatStatusLabel(cur.State);
    }

    private void UpdateStatus()
    {
        CopyDeviceTextCommand.NotifyCanExecuteChanged();
        var online = Devices.Count(d => d.IsOnline);
        var cur = _devices.Current?.DisplayName ?? Loc.T("未选择设备");
        StatusText = Loc.F($"在线 {online}/{Devices.Count} · 当前 {cur} · 投屏 {_mirror.State}");
        if (_mirror.State == MirrorSessionState.Running && string.IsNullOrWhiteSpace(MirrorStatus))
        {
            MirrorStatus = Loc.T("投屏运行中");
        }
    }

}
