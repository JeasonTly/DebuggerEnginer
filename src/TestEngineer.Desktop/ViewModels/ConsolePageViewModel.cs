using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.ViewModels;

public sealed partial class ConsolePageViewModel : LocalizedObservableObject
{
    private static readonly HashSet<string> FillOnlyChipIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "logcat-error",
        "avbctl",
    };

    private readonly IDeviceContext _devices;
    private readonly IConsoleService _console;
    private readonly IConsoleHistory _historyStore;
    private readonly DeviceIdentityService _identities;
    private readonly List<string> _history;
    private int _historyIndex = -1;
    private CancellationTokenSource? _runCts;

    /// <summary>客户端输出过滤（logcat 关键字，| 分隔）；null/空表示不过滤。</summary>
    private string[]? _outputFilterTerms;

    private readonly object _streamGate = new();
    private StringBuilder? _streamBuf;
    private int _streamedChunks;
    private int _flushScheduled;
    private string? _pendingPrefix;
    private int _droppedLines;
    private DateTime _runStartedUtc;

    /// <summary>
    /// 输出区最多保留的字符数。流式 logcat 每秒可达上万行，全部堆进 TextBox 会让每次刷新都重排整段文本，最终卡死界面。
    /// 超过上限时一次裁掉较早的部分，回到 <see cref="OutputTrimToChars"/>，避免每行都裁。
    /// </summary>
    internal const int MaxOutputChars = 300_000;

    internal const int OutputTrimToChars = 200_000;

    /// <summary>流式输出刷到界面的最短间隔。</summary>
    private static readonly TimeSpan OutputFlushInterval = TimeSpan.FromMilliseconds(150);

    public ConsolePageViewModel(
        IDeviceContext devices,
        IConsoleService console,
        IConsoleHistory historyStore,
        IDebugCommandService debug,
        DeviceIdentityService identities)
    {
        _identities = identities;
        _devices = devices;
        _console = console;
        _historyStore = historyStore;
        _history = [.. historyStore.Items];
        foreach (var chip in debug.ConsoleChips)
        {
            Chips.Add(chip with { Title = Loc.T(chip.Title) });
        }

        foreach (var line in _history)
        {
            HistoryItems.Add(line);
        }

        Output = "TestEngineer Console · ready";
        _devices.CurrentChanged += (_, _) => RefreshInputState();
        RefreshInputState();
    }

    public ObservableCollection<ConsoleChipDefinition> Chips { get; } = [];

    protected override void OnLanguageChanged()
    {
        for (var i = 0; i < Chips.Count; i++)
            Chips[i] = Chips[i] with { Title = Loc.Refresh(Chips[i].Title) };
        base.OnLanguageChanged();
    }
    public ObservableCollection<string> HistoryItems { get; } = [];

    public event EventHandler? OutputAppended;

    [ObservableProperty] private string _input = "";

    /// <summary>输入提示符前的设备标识，确认命令发往哪台设备。</summary>
    [ObservableProperty] private DeviceIdentity? _currentIdentity;
    [ObservableProperty] private string _output = "";
    [ObservableProperty] private string _status = Loc.T("自由 adb · 常用权限/日志快捷填入 · ↑↓ 历史");
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isHistoryVisible;
    [ObservableProperty] private bool _isInputEnabled = true;
    [ObservableProperty] private string? _inputToolTip;
    [ObservableProperty] private string _runButtonLabel = Loc.T("运行");

    public bool IsHistoryEmpty => HistoryItems.Count == 0;

    partial void OnIsRunningChanged(bool value) => RunButtonLabel = value ? Loc.T("中止") : Loc.T("运行");

    // 运行和中止共用一个按钮：必须允许并发执行。默认的异步命令在 RunAsync 期间 CanExecute=false，
    // 点「运行」启动的命令会让同一个按钮（此时显示「中止」）变灰，无法停止。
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

            try
            {
                _runCts?.Cancel();
            }
            catch
            {
                // ignore
            }

            Status = Loc.T("正在中止…");
            return;
        }

        await RunAsync();
    }

    private async Task RunAsync()
    {
        var command = (Input ?? string.Empty).Trim();
        if (command.Length == 0 || IsRunning)
        {
            if (command.Length == 0)
            {
                Status = Loc.T("请输入 adb 命令后再运行");
            }

            return;
        }

        Input = command;
        Remember(command);
        _runCts = new CancellationTokenSource();
        _runStartedUtc = DateTime.UtcNow;
        IsRunning = true;
        Status = Loc.T("执行中…（可点「中止」）");

        // 保留既有输出；命令之间空一行，并回显 `$ 命令`，便于对应输入/输出
        var prefix = string.IsNullOrWhiteSpace(Output)
            ? ""
            : (Output.EndsWith('\n') ? Output : Output + "\n");
        if (prefix.Length > 0 && !prefix.EndsWith("\n\n", StringComparison.Ordinal))
        {
            prefix += "\n";
        }

        // 之前命令的输出只保留一部分，给本次输出留出空间。
        _pendingPrefix = TrimHead(prefix, OutputTrimToChars / 2, out _);
        lock (_streamGate)
        {
            _streamBuf = new StringBuilder();
            _streamBuf.AppendLine("$ " + command);
            _streamedChunks = 0;
            _droppedLines = 0;
        }

        Interlocked.Exchange(ref _flushScheduled, 0);
        FlushOutputToUi(force: true);

        void OnLine(string line)
        {
            if (_outputFilterTerms is { Length: > 0 } terms
                && !terms.Any(t => line.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            lock (_streamGate)
            {
                if (_streamBuf is { } buf)
                {
                    buf.AppendLine(line);
                    if ((_pendingPrefix?.Length ?? 0) + buf.Length > MaxOutputChars)
                    {
                        TrimStreamBuffer(buf);
                    }
                }

                _streamedChunks++;
            }

            ScheduleOutputFlush();
        }

        try
        {
            var serial = _devices.Current?.Serial;
            var result = await _console.ExecuteAsync(command, serial, OnLine, _runCts.Token)
                .ConfigureAwait(true);

            FlushOutputToUi(force: true);

            if (result.Cancelled || _runCts.IsCancellationRequested)
            {
                AppendSystemLine(Loc.T("← 已中止"));
                Status = Loc.T("已中止");
                return;
            }

            if (result.TimedOut)
            {
                AppendSystemLine(Loc.T("← 超时 — ") + result.FailureMessage);
                Status = Loc.T("超时：") + result.FailureMessage;
                return;
            }

            var streamed = 0;
            lock (_streamGate)
            {
                streamed = _streamedChunks;
            }

            if (streamed == 0 && !string.IsNullOrWhiteSpace(result.CombinedOutput))
            {
                foreach (var line in result.CombinedOutput.Replace("\r\n", "\n", StringComparison.Ordinal)
                             .Split('\n'))
                {
                    OnLine(line.TrimEnd('\r'));
                }

                FlushOutputToUi(force: true);
                streamed = _streamedChunks;
            }

            if (streamed == 0)
            {
                AppendSystemLine(Loc.T("← (无输出)"));
            }

            AppendSystemLine(result.Succeeded
                ? $"← exit {result.ExitCode} · {result.Duration.TotalSeconds:0.0}s"
                : Loc.F($"← 失败 · {result.FailureMessage}"));

            Status = result.Succeeded
                ? Loc.F($"完成（{result.Duration.TotalSeconds:0.0}s）")
                : (Loc.T("失败：") + result.FailureMessage);
        }
        catch (OperationCanceledException)
        {
            FlushOutputToUi(force: true);
            AppendSystemLine(Loc.T("← 已中止"));
            Status = Loc.T("已中止");
        }
        catch (Exception ex)
        {
            FlushOutputToUi(force: true);
            AppendSystemLine(Loc.T("← 异常 — ") + ex.Message);
            Status = Loc.T("异常：") + ex.Message;
        }
        finally
        {
            _outputFilterTerms = null;
            IsRunning = false;
            FlushOutputToUi(force: true);
            lock (_streamGate)
            {
                _streamBuf = null;
            }
        }
    }

    private void ScheduleOutputFlush()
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

        // 节流：最多每 150ms 刷一次；BeginInvoke 不堵后台读管道，中止点击才能进 UI 队列。
        _ = Task.Delay(OutputFlushInterval).ContinueWith(
            _ => dispatcher.BeginInvoke(
                () =>
                {
                    Interlocked.Exchange(ref _flushScheduled, 0);
                    FlushOutputToUi(force: false);
                },
                DispatcherPriority.Background),
            TaskScheduler.Default);
    }

    /// <summary>裁掉流缓冲开头的若干整行（在 _streamGate 内调用）。首行「$ 命令」保留。</summary>
    private void TrimStreamBuffer(StringBuilder buf)
    {
        // 先丢掉之前命令的输出，再裁本次输出。
        if (!string.IsNullOrEmpty(_pendingPrefix))
        {
            _pendingPrefix = string.Empty;
            if (buf.Length <= OutputTrimToChars)
            {
                return;
            }
        }

        var text = buf.ToString();
        var headerEnd = text.IndexOf('\n') + 1;
        var cut = text.Length - OutputTrimToChars;
        if (headerEnd <= 0 || cut <= headerEnd)
        {
            return;
        }

        var lineEnd = text.IndexOf('\n', cut);
        if (lineEnd < 0)
        {
            return;
        }

        var removed = text.AsSpan(headerEnd, lineEnd + 1 - headerEnd);
        _droppedLines += removed.Count('\n');
        buf.Remove(headerEnd, lineEnd + 1 - headerEnd);
    }

    /// <summary>只保留末尾约 maxChars 个字符（从整行开始）。</summary>
    private static string TrimHead(string text, int maxChars, out int droppedLines)
    {
        droppedLines = 0;
        if (text.Length <= maxChars)
        {
            return text;
        }

        var lineEnd = text.IndexOf('\n', text.Length - maxChars);
        if (lineEnd < 0)
        {
            return string.Empty;
        }

        droppedLines = text.AsSpan(0, lineEnd + 1).Count('\n');
        return text[(lineEnd + 1)..];
    }

    private void FlushOutputToUi(bool force)
    {
        string text;
        lock (_streamGate)
        {
            if (_streamBuf is null)
            {
                return;
            }

            if (!force && _streamBuf.Length == 0)
            {
                return;
            }

            if (_droppedLines > 0)
            {
                var notice = Loc.F($"… 已省略较早的 {_droppedLines} 行输出（输出区仅保留最近的内容）…");
                var buf = _streamBuf.ToString();
                var headerEnd = buf.IndexOf('\n') + 1;
                text = (_pendingPrefix ?? "") + buf[..headerEnd] + notice + "\n" + buf[headerEnd..];
            }
            else
            {
                text = (_pendingPrefix ?? "") + _streamBuf;
            }
        }

        if (string.Equals(Output, text, StringComparison.Ordinal))
        {
            return;
        }

        Output = text;
        OutputAppended?.Invoke(this, EventArgs.Empty);
    }

    private void AppendSystemLine(string line)
    {
        lock (_streamGate)
        {
            _streamBuf ??= new StringBuilder();
            _streamBuf.AppendLine(line);
        }

        FlushOutputToUi(force: true);
    }

    [RelayCommand]
    private void ClearOutput() => Output = "";

    [RelayCommand]
    private void ClearHistory()
    {
        if (ModalSession.Alert(Loc.T("确认清除命令历史？"), Loc.T("清除历史"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _history.Clear();
        _historyStore.Clear();
        HistoryItems.Clear();
        _historyIndex = -1;
        OnPropertyChanged(nameof(IsHistoryEmpty));
        Status = Loc.T("命令历史已清空");
        Notifier.Current?.Success(Loc.T("命令历史已清空"));
    }

    [RelayCommand]
    private void ToggleHistory() => IsHistoryVisible = !IsHistoryVisible;

    [RelayCommand]
    private void FillHistory(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        Input = line;
    }

    [RelayCommand]
    private void RemoveHistory(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (!_historyStore.Remove(line))
        {
            return;
        }

        SyncHistoryUi();
        Status = Loc.T("已从历史移除");
    }

    [RelayCommand]
    private void UseChip(ConsoleChipDefinition? chip)
    {
        if (chip is null) return;
        if (chip.RequiresUserdebug || chip.RequiresRoot)
        {
            Status = chip.RequiresUserdebug
                ? Loc.T("该指令通常需要 userdebug/eng")
                : Loc.T("该指令通常需要 root");
        }

        if (string.Equals(chip.Kind, "logcat-filter", StringComparison.OrdinalIgnoreCase))
        {
            OpenLogcatFilter();
            return;
        }

        if (string.IsNullOrWhiteSpace(chip.Line)) return;

        var fillOnly = FillOnlyChipIds.Contains(chip.Id)
                       || string.Equals(chip.Title, Loc.T("logcat 仅 Error"), StringComparison.Ordinal)
                       || string.Equals(chip.Title, Loc.T("禁用验证 (AVB)"), StringComparison.Ordinal)
                       || string.Equals(chip.Title, Loc.T("禁用验证 AVB"), StringComparison.Ordinal);

        if (chip.IsDangerous && !fillOnly)
        {
            if (!DangerConfirm.Ask(new DangerRequest(
                    chip.Title,
                    Body: Loc.T("这是高危指令，执行后可能中断连接或改变设备状态。"),
                    Command: chip.Line)))
            {
                return;
            }
        }

        Input = chip.Line;
        if (!fillOnly)
        {
            _ = RunOrCancelAsync();
        }
    }

    private void OpenLogcatFilter()
    {
        var dialog = new Window
        {
            Title = Loc.T("logcat 关键字过滤"),
            Width = 480,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current?.MainWindow,
            ResizeMode = ResizeMode.NoResize,
            Background = (System.Windows.Media.Brush)Application.Current!.FindResource("Brush.Surface"),
        };

        var kw = new System.Windows.Controls.TextBox
        {
            Text = "AndroidRuntime|FATAL|ANR",
            Height = 32,
            Margin = new Thickness(0, 4, 0, 8),
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0),
        };
        var level = new System.Windows.Controls.ComboBox
        {
            Height = 32,
            Margin = new Thickness(0, 4, 0, 0),
            ItemsSource = new[] { "*:V", "*:D", "*:I", "*:W", "*:E" },
            SelectedIndex = 2,
        };

        var ok = false;
        var root = new System.Windows.Controls.DockPanel { Margin = new Thickness(16) };
        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        System.Windows.Controls.DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Bottom);
        var cancelBtn = new System.Windows.Controls.Button { Content = Loc.T("取消"), Margin = new Thickness(0, 0, 8, 0), MinWidth = 72 };
        cancelBtn.Click += (_, _) => dialog.Close();
        var runBtn = new System.Windows.Controls.Button
        {
            Content = Loc.T("填入并运行"),
            MinWidth = 96,
            Style = (Style)Application.Current.FindResource("Button.Primary"),
        };
        runBtn.Click += (_, _) => { ok = true; dialog.Close(); };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(runBtn);

        var body = new System.Windows.Controls.StackPanel();
        body.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = Loc.T("关键字（多关键字用 | 分隔，客户端过滤）"),
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Brush.TextSecondary"),
        });
        body.Children.Add(kw);
        body.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = Loc.T("级别"),
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Brush.TextSecondary"),
        });
        body.Children.Add(level);
        root.Children.Add(buttons);
        root.Children.Add(body);
        dialog.Content = root;
        dialog.ShowDialog();
        if (!ok) return;

        var keyword = kw.Text.Trim();
        var lv = level.SelectedItem?.ToString() ?? "*:I";
        _outputFilterTerms = string.IsNullOrEmpty(keyword)
            ? null
            : keyword.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // 不用管道；关键字在输出回调里按 | 或匹配。-d 抓缓冲，可中止。
        Input = $"logcat -d -v threadtime {lv}";
        Status = _outputFilterTerms is null
            ? Loc.T("已填入 logcat -d")
            : Loc.F($"logcat -d；输出仅保留含「{keyword}」的行");
        _ = RunOrCancelAsync();
    }

    public void OnPreviewKeyDown(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if ((key is Key.Enter or Key.Return) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            // 只走这一条路径，避免与 IsDefault 按钮连点把刚启动的任务立刻中止
            e.Handled = true;
            if (!IsRunning)
            {
                _ = RunAsync();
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
                Input = "";
            }
            else
            {
                Input = _history[_historyIndex];
            }
        }
    }

    private void Remember(string line)
    {
        // ConsoleService 也会 Add；HistoryStore 会合并相邻重复
        _historyStore.Add(line);
        SyncHistoryUi();
    }

    private void SyncHistoryUi()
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

    private void RefreshInputState()
    {
        var current = _devices.Current;
        var online = current?.IsOnline == true;
        CurrentIdentity = current is null ? null : _identities.Get(current);
        IsInputEnabled = online;
        InputToolTip = online ? null : Loc.T("设备已断开");
    }
}
