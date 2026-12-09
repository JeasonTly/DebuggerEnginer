using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestEngineer.Core.Abstractions;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.ViewModels;

public sealed record DriverShellChip(string Title, string CommandText, bool DeviceShellMode = true);

/// <summary>
/// 驱动分析页底部的嵌入式终端抽屉 ViewModel：
/// - 默认处于 Device Shell 直通模式（支持管道 |、重定向 > 与分号复合命令，拦截纯交互式挂死命令）；
/// - 支持一键切换至 $ ADB 宿主命令模式；
/// - 独立持久化历史文件 driver-shell-history.txt，互不污染控制台历史。
/// </summary>
public sealed partial class DriverShellDrawerViewModel : LocalizedObservableObject
{
    private const int MaxOutputChars = 160_000;

    private readonly IDeviceContext _devices;
    private readonly IDriverAnalysisService _driverService;
    private readonly IConsoleService _adbConsole;
    private readonly IConsoleHistory _historyStore;
    private readonly DeviceIdentityService _identities;
    private readonly List<string> _history = [];
    private readonly object _gate = new();
    private readonly StringBuilder _buffer = new(Loc.T("驱动终端就绪 · 默认 # Shell 直通设备端 /system/bin/sh（支持 | grep 等管道）\n"));

    private int _historyIndex = -1;
    private int _flushScheduled;
    private CancellationTokenSource? _runCts;
    private DateTime _runStartedUtc;

    public DriverShellDrawerViewModel(
        IDeviceContext devices,
        IDriverAnalysisService driverService,
        IConsoleService adbConsole,
        IConsoleHistory historyStore,
        DeviceIdentityService identities)
    {
        _identities = identities;
        _devices = devices;
        _driverService = driverService;
        _adbConsole = adbConsole;
        _historyStore = historyStore;

        _history.AddRange(_historyStore.Items);
        foreach (var h in _history)
        {
            HistoryItems.Add(h);
        }

        QuickChips =
        [
            new(Loc.T("dmesg 错误过滤"), "dmesg | grep -iE 'err|fail|defer|timeout|panic' | tail -n 80"),
            new(Loc.T("延迟探测列表"), "cat /sys/kernel/debug/devices_deferred 2>&1"),
            new(Loc.T("I2C 总线枚举"), "ls -l /sys/bus/i2c/devices"),
            new(Loc.T("Input 节点能力"), "getevent -lp"),
            new(Loc.T("ALSA 声卡节点"), "cat /proc/asound/cards 2>&1; ls -l /dev/snd"),
            new(Loc.T("TinyMix 列表"), "tinymix -D 0 -t 2>&1 || tinymix 2>&1"),
        ];

        Output = _buffer.ToString();
        _devices.CurrentChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            CancelRunningCommand();
            RefreshDeviceState();
        });
        RefreshDeviceState();
    }

    public IReadOnlyList<DriverShellChip> QuickChips { get; private set; }

    protected override void OnLanguageChanged()
    {
        QuickChips = QuickChips.Select(chip => chip with { Title = Loc.Refresh(chip.Title) }).ToArray();
        base.OnLanguageChanged();
    }

    public ObservableCollection<string> HistoryItems { get; } = [];

    public event EventHandler? OutputAppended;

    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private bool _isDeviceShellMode = true;
    [ObservableProperty] private bool _isRootPrompt;
    [ObservableProperty] private string _input = string.Empty;
    [ObservableProperty] private string _output = string.Empty;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isHistoryVisible;
    [ObservableProperty] private bool _isInputEnabled = true;
    [ObservableProperty] private string _statusHint = Loc.T("支持设备端管道与重定向");

    public bool IsHistoryEmpty => HistoryItems.Count == 0;

    public string ModeBadge => IsDeviceShellMode
        ? (IsRootPrompt ? "# Shell (root)" : "$ Shell (device)")
        : "$ ADB (host)";

    public string PromptSymbol => IsDeviceShellMode ? (IsRootPrompt ? "#" : "$") : "adb>";

    public string PlaceholderText => IsDeviceShellMode
        ? Loc.T("dmesg | grep -iE 'i2c|gpio|probe'   （设备端 sh 直通，↑↓ 翻阅历史）")
        : Loc.T("shell getprop ro.board.platform   （宿主 adb 子命令模式）");

    public string RunButtonLabel => IsRunning ? Loc.T("中止") : Loc.T("执行");

    public string ExpandToggleLabel => IsExpanded ? Loc.T("收起终端") : Loc.T("展开终端");

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandToggleLabel));

    partial void OnIsDeviceShellModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ModeBadge));
        OnPropertyChanged(nameof(PromptSymbol));
        OnPropertyChanged(nameof(PlaceholderText));
        StatusHint = value ? Loc.T("设备端 POSIX sh 直通（支持管道 | 与重定向 >）") : Loc.T("宿主端 ADB 命令模式");
    }

    partial void OnIsRootPromptChanged(bool value)
    {
        OnPropertyChanged(nameof(ModeBadge));
        OnPropertyChanged(nameof(PromptSymbol));
    }

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(RunButtonLabel));

    /// <summary>供上方驱动页 GUI 操作回显等价底层命令，方便工程师复核与复制。</summary>
    public void EchoGuiCommand(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return;
        AppendLineThreadSafe($"[GUI] {summary}");
    }

    /// <summary>将推荐命令填入输入框并自动展开抽屉。</summary>
    public void FillCommand(string command, bool deviceShell = true)
    {
        IsDeviceShellMode = deviceShell;
        Input = command;
        IsExpanded = true;
    }

    public void CancelRunningCommand()
    {
        try
        {
            _runCts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ToggleShellMode() => IsDeviceShellMode = !IsDeviceShellMode;

    [RelayCommand]
    private void ClearOutput()
    {
        lock (_gate)
        {
            _buffer.Clear();
        }

        FlushToUi(force: true);
    }

    [RelayCommand]
    private void ToggleHistory() => IsHistoryVisible = !IsHistoryVisible;

    [RelayCommand]
    private void RemoveHistory(string? item)
    {
        if (string.IsNullOrWhiteSpace(item)) return;
        if (_historyStore.Remove(item))
        {
            SyncHistory();
        }
    }

    [RelayCommand]
    private void ClearHistory()
    {
        _historyStore.Clear();
        SyncHistory();
        StatusHint = Loc.T("已清空驱动终端历史");
    }

    [RelayCommand]
    private void UseChip(DriverShellChip? chip)
    {
        if (chip is null) return;
        IsExpanded = true;
        IsDeviceShellMode = chip.DeviceShellMode;
        Input = chip.CommandText;
        _ = RunOrCancelAsync();
    }

    // 运行/中止共用一个按钮：默认异步命令执行期间 CanExecute=false，会让「中止」变灰。
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RunOrCancelAsync()
    {
        if (IsRunning)
        {
            // 双击「运行」的第二下不当作中止。
            if (DateTime.UtcNow - _runStartedUtc < TimeSpan.FromMilliseconds(400))
            {
                return;
            }

            CancelRunningCommand();
            StatusHint = Loc.T("正在中止命令…");
            return;
        }

        await ExecuteInputAsync();
    }

    public void HandleInputPreviewKeyDown(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if ((key is Key.Enter or Key.Return) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            if (!IsRunning)
            {
                _ = ExecuteInputAsync();
            }

            return;
        }

        if (e.Key == Key.Up && _history.Count > 0)
        {
            e.Handled = true;
            _historyIndex = _historyIndex < 0 ? _history.Count - 1 : Math.Max(0, _historyIndex - 1);
            Input = _history[_historyIndex];
        }
        else if (e.Key == Key.Down && _history.Count > 0)
        {
            e.Handled = true;
            if (_historyIndex < 0) return;
            _historyIndex++;
            if (_historyIndex >= _history.Count)
            {
                _historyIndex = -1;
                Input = string.Empty;
            }
            else
            {
                Input = _history[_historyIndex];
            }
        }
    }

    private async Task ExecuteInputAsync()
    {
        var cmd = (Input ?? string.Empty).Trim();
        if (cmd.Length == 0 || IsRunning)
        {
            return;
        }

        var serial = _devices.Current?.Serial;
        if (string.IsNullOrWhiteSpace(serial) || _devices.Current?.IsOnline != true)
        {
            AppendLineThreadSafe(Loc.T("← 当前无在线设备，请先连接并选择目标设备。"));
            return;
        }

        IsExpanded = true;
        _historyStore.Add(cmd);
        SyncHistory();

        using var cts = new CancellationTokenSource();
        _runCts = cts;
        _runStartedUtc = DateTime.UtcNow;
        IsRunning = true;
        StatusHint = Loc.T("运行中…（点击「中止」可立即停止流）");

        AppendLineThreadSafe(string.Empty);
        AppendLineThreadSafe($"{PromptSymbol} {cmd}");

        try
        {
            if (IsDeviceShellMode)
            {
                var res = await _driverService.ExecuteDeviceShellStreamAsync(
                    serial,
                    cmd,
                    AppendLineThreadSafe,
                    cts.Token).ConfigureAwait(true);

                if (res.Cancelled || cts.IsCancellationRequested)
                {
                    AppendLineThreadSafe(Loc.T("← 已中止"));
                    StatusHint = Loc.T("命令已中止");
                }
                else
                {
                    if (res.TruncatedLines > 0)
                    {
                        AppendLineThreadSafe(Loc.F($"[提示] 有 {res.TruncatedLines} 行超长输出已被安全截断。"));
                    }

                    AppendLineThreadSafe($"← exit {res.ExitCode} · {res.Duration.TotalSeconds:0.0}s");
                    StatusHint = res.Succeeded
                        ? Loc.F($"完成（{res.Duration.TotalSeconds:0.0}s）")
                        : Loc.F($"退出码 {res.ExitCode}");
                }
            }
            else
            {
                var res = await _adbConsole.ExecuteAsync(
                    cmd,
                    serial,
                    AppendLineThreadSafe,
                    cts.Token).ConfigureAwait(true);

                AppendLineThreadSafe(res.Cancelled
                    ? Loc.T("← 已中止")
                    : $"← exit {res.ExitCode} · {res.Duration.TotalSeconds:0.0}s");
                StatusHint = res.Succeeded ? Loc.T("完成") : res.FailureMessage;
            }
        }
        catch (OperationCanceledException)
        {
            AppendLineThreadSafe(Loc.T("← 已中止"));
            StatusHint = Loc.T("命令已中止");
        }
        catch (Exception ex)
        {
            AppendLineThreadSafe(Loc.T("← 异常：") + ex.Message);
            StatusHint = Loc.T("异常：") + ex.Message;
        }
        finally
        {
            _runCts = null;
            IsRunning = false;
            FlushToUi(force: true);
        }
    }

    private void AppendLineThreadSafe(string line)
    {
        lock (_gate)
        {
            _buffer.AppendLine(line);
            if (_buffer.Length > MaxOutputChars)
            {
                var drop = _buffer.Length - (MaxOutputChars * 3 / 4);
                var nextNl = -1;
                for (var i = drop; i < Math.Min(_buffer.Length, drop + 512); i++)
                {
                    if (_buffer[i] == '\n')
                    {
                        nextNl = i + 1;
                        break;
                    }
                }

                _buffer.Remove(0, nextNl > 0 ? nextNl : drop);
                _buffer.Insert(0, Loc.T("... [早期输出已滚动裁剪] ...\n"));
            }
        }

        ScheduleFlush();
    }

    private void ScheduleFlush()
    {
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 1)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Interlocked.Exchange(ref _flushScheduled, 0);
            return;
        }

        _ = dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _flushScheduled, 0);
            FlushToUi(force: false);
        }, DispatcherPriority.Background);
    }

    private void FlushToUi(bool force)
    {
        string snapshot;
        lock (_gate)
        {
            snapshot = _buffer.ToString();
        }

        if (!force && string.Equals(Output, snapshot, StringComparison.Ordinal))
        {
            return;
        }

        Output = snapshot;
        OutputAppended?.Invoke(this, EventArgs.Empty);
    }

    private void SyncHistory()
    {
        _history.Clear();
        _history.AddRange(_historyStore.Items);
        _historyIndex = -1;
        HistoryItems.Clear();
        foreach (var item in _history)
        {
            HistoryItems.Add(item);
        }

        OnPropertyChanged(nameof(IsHistoryEmpty));
    }

    /// <summary>抽屉当前绑定的设备标识。</summary>
    [ObservableProperty] private DeviceIdentity? _currentIdentity;

    private void RefreshDeviceState()
    {
        var current = _devices.Current;
        CurrentIdentity = current is null ? null : _identities.Get(current);
        var online = current?.IsOnline == true;
        IsInputEnabled = online;
        if (!online)
        {
            StatusHint = Loc.T("等待设备连接…");
        }
    }
}
