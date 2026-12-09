using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;

namespace TestEngineer.Desktop.Services;

/// <summary>任务中心里的一条任务。实现 <see cref="IProgress{T}"/>，可直接传给现有服务的进度参数。</summary>
public sealed partial class TaskItem : ObservableObject, IProgress<RunningTaskState>
{
    private readonly TaskCenter _owner;
    private readonly CancellationTokenSource? _cts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(HeaderText))]
    private string _title = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIndeterminate))]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private double? _progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderText))]
    private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(IsSucceeded))]
    [NotifyPropertyChangedFor(nameof(HeaderText))]
    private RunningTaskStatus _status = RunningTaskStatus.Running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private string? _resultPath;

    internal TaskItem(TaskCenter owner, string title, DeviceIdentity? device, CancellationTokenSource? cts, bool notifyOnSuccess, bool showInHeader)
    {
        _owner = owner;
        Title = title;
        _cts = cts;
        Device = device;
        NotifyOnSuccess = notifyOnSuccess;
        ShowInHeader = showInHeader;
        StartedAt = DateTimeOffset.Now;
    }

    /// <summary>在顶部栏显示进度（文件传输等不想弹窗的任务）。</summary>
    internal bool ShowInHeader { get; }

    public bool IsSucceeded => Status == RunningTaskStatus.Succeeded;

    /// <summary>顶部栏一行文字：进行中显示当前步骤，结束后显示结果。</summary>
    public string HeaderText => string.IsNullOrWhiteSpace(Message)
        ? Title
        : IsActive ? Title + " · " + Message : Message;

    public DeviceIdentity? Device { get; }

    public bool HasDevice => Device is not null;

    public DateTimeOffset StartedAt { get; }

    internal bool NotifyOnSuccess { get; }

    public bool IsActive => Status is RunningTaskStatus.Pending or RunningTaskStatus.Running;

    public bool IsFailed => Status == RunningTaskStatus.Failed;

    public bool IsIndeterminate => IsActive && Progress is null;

    public double ProgressPercent => Math.Clamp((Progress ?? 0) * 100, 0, 100);

    public bool CanCancel => IsActive && _cts is not null && !_cts.IsCancellationRequested;

    public bool HasResult => !string.IsNullOrWhiteSpace(ResultPath);

    public string StatusText => Status switch
    {
        RunningTaskStatus.Pending => Loc.T("等待中"),
        RunningTaskStatus.Running when Progress is { } p => Loc.F($"进行中 {p:P0}"),
        RunningTaskStatus.Running => Loc.T("进行中"),
        RunningTaskStatus.Succeeded => Loc.T("已完成"),
        RunningTaskStatus.Failed => Loc.T("失败"),
        RunningTaskStatus.Cancelled => Loc.T("已取消"),
        _ => string.Empty,
    };

    /// <summary>接收现有服务的进度快照；终态快照会结束任务。可在任意线程调用。</summary>
    public void Report(RunningTaskState value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _owner.OnUi(() =>
        {
            if (!IsActive)
            {
                return;
            }

            Progress = value.Progress is { } p ? Math.Clamp(p, 0, 1) : null;
            if (!string.IsNullOrWhiteSpace(value.Message))
            {
                Message = value.Message;
            }

            if (!value.IsActive)
            {
                _owner.Complete(this, value.Status, value.Message, null);
            }
        });
    }

    public void Complete(RunningTaskStatus status, string? message = null, string? resultPath = null) =>
        _owner.OnUi(() => _owner.Complete(this, status, message, resultPath));

    /// <summary>按取消令牌推断结局：已请求取消记为已取消，否则记为 <paramref name="otherwise"/>。</summary>
    public void CompleteFromToken(RunningTaskStatus otherwise = RunningTaskStatus.Succeeded, string? message = null) =>
        Complete(_cts?.IsCancellationRequested == true ? RunningTaskStatus.Cancelled : otherwise, message);

    internal void RequestCancel()
    {
        if (!CanCancel)
        {
            return;
        }

        try
        {
            _cts!.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        OnPropertyChanged(nameof(CanCancel));
    }
}

/// <summary>状态栏右侧的任务中心：汇总所有长任务（传输、Monkey、bugreport、录屏…），结束时发提示条。</summary>
public sealed partial class TaskCenter : ObservableObject
{
    private const int MaxRecent = 20;
    private readonly IDeviceContext _devices;
    private readonly DeviceIdentityService _identities;
    private readonly INotifier _notifier;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyPropertyChangedFor(nameof(HasUnseenFailures))]
    [NotifyPropertyChangedFor(nameof(FailureBadgeText))]
    private int _unseenFailures;

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>顶部栏显示的传输任务：进行中的最新一条；结束后保留几秒显示结果再隐藏。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHeaderTask))]
    private TaskItem? _headerTask;

    private System.Windows.Threading.DispatcherTimer? _headerLinger;
    private static readonly TimeSpan HeaderLingerTime = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HeaderFailureLingerTime = TimeSpan.FromSeconds(10);

    public bool HasHeaderTask => HeaderTask is not null;

    public TaskCenter(IDeviceContext devices, DeviceIdentityService identities, INotifier notifier)
    {
        _devices = devices;
        _identities = identities;
        _notifier = notifier;
        Active.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasActive));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(SummaryText));
        };
        Recent.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRecent));
            OnPropertyChanged(nameof(IsEmpty));
        };
    }

    public ObservableCollection<TaskItem> Active { get; } = [];

    /// <summary>最近结束的任务，新的在前，最多 20 条。</summary>
    public ObservableCollection<TaskItem> Recent { get; } = [];

    public bool HasActive => Active.Count > 0;

    public bool HasRecent => Recent.Count > 0;

    public bool IsEmpty => Active.Count == 0 && Recent.Count == 0;

    public bool HasUnseenFailures => UnseenFailures > 0;

    /// <summary>状态栏上未查看的失败数，如「1 失败」；文字和颜色同时表达。</summary>
    public string FailureBadgeText => Loc.F($"{UnseenFailures} 失败");

    public string SummaryText => Active.Count > 0
        ? Loc.F($"{Active.Count} 个任务")
        : Loc.T("无任务");

    /// <summary>登记一个新任务。<paramref name="serial"/> 为空表示与设备无关（如本机文件处理）。</summary>
    public TaskItem Start(string title, string? serial, CancellationTokenSource? cts = null, bool notifyOnSuccess = true, bool showInHeader = false)
    {
        DeviceIdentity? identity = null;
        if (!string.IsNullOrWhiteSpace(serial))
        {
            var device = _devices.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
            identity = device is null ? _identities.Get(serial) : _identities.Get(device);
        }

        var item = new TaskItem(this, title, identity, cts, notifyOnSuccess, showInHeader);
        OnUi(() =>
        {
            Active.Add(item);
            if (showInHeader)
            {
                _headerLinger?.Stop();
                HeaderTask = item;
            }
        });
        return item;
    }

    /// <summary>仍在指定设备上运行的任务。</summary>
    public IReadOnlyList<TaskItem> ActiveFor(string serial) =>
        Active.Where(t => t.Device is not null && string.Equals(t.Device.Serial, serial, StringComparison.Ordinal)).ToList();

    internal void Complete(TaskItem item, RunningTaskStatus status, string? message, string? resultPath)
    {
        if (!item.IsActive)
        {
            return;
        }

        if (status is RunningTaskStatus.Pending or RunningTaskStatus.Running)
        {
            status = RunningTaskStatus.Succeeded;
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            item.Message = message;
        }

        if (!string.IsNullOrWhiteSpace(resultPath))
        {
            item.ResultPath = resultPath;
        }

        if (status == RunningTaskStatus.Succeeded)
        {
            item.Progress = 1;
        }

        item.Status = status;
        Active.Remove(item);
        UpdateHeaderAfterComplete(item);
        Recent.Insert(0, item);
        while (Recent.Count > MaxRecent)
        {
            Recent.RemoveAt(Recent.Count - 1);
        }

        switch (status)
        {
            case RunningTaskStatus.Succeeded when item.NotifyOnSuccess:
                if (item.HasResult)
                {
                    var path = item.ResultPath;
                    _notifier.Success(Loc.F($"{item.Title} 已完成"), Loc.T("打开文件夹"), () => ShellReveal.Reveal(path));
                }
                else
                {
                    _notifier.Success(Loc.F($"{item.Title} 已完成"));
                }

                break;
            case RunningTaskStatus.Failed:
                if (!IsOpen)
                {
                    UnseenFailures++;
                }

                // 顶部栏任务的失败直接显示在顶部栏，不再额外弹提示条。
                if (!item.ShowInHeader)
                {
                    _notifier.Warn(Loc.F($"{item.Title} 失败"), Loc.T("查看"), () => IsOpen = true);
                }

                break;
        }
    }

    private void UpdateHeaderAfterComplete(TaskItem item)
    {
        if (!item.ShowInHeader)
        {
            return;
        }

        // 还有别的传输在跑就切到它；否则把结果停留几秒，不弹窗、不用点关闭。
        var next = Active.LastOrDefault(t => t.ShowInHeader);
        if (next is not null)
        {
            HeaderTask = next;
            return;
        }

        if (!ReferenceEquals(HeaderTask, item))
        {
            return;
        }

        _headerLinger ??= new System.Windows.Threading.DispatcherTimer();
        _headerLinger.Stop();
        // 失败多停一会儿，方便看清原因；之后仍可在任务中心查看。
        _headerLinger.Interval = item.IsFailed ? HeaderFailureLingerTime : HeaderLingerTime;
        _headerLinger.Tick -= OnHeaderLingerTick;
        _headerLinger.Tick += OnHeaderLingerTick;
        _headerLinger.Start();
    }

    private void OnHeaderLingerTick(object? sender, EventArgs e)
    {
        _headerLinger?.Stop();
        if (HeaderTask is { IsActive: false })
        {
            HeaderTask = null;
        }
    }

    internal void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (value)
        {
            UnseenFailures = 0;
        }
    }

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen;

    [RelayCommand]
    private void Cancel(TaskItem? item) => item?.RequestCancel();

    [RelayCommand]
    private void OpenResult(TaskItem? item) => ShellReveal.Reveal(item?.ResultPath);

    [RelayCommand]
    private void CopyDetail(TaskItem? item)
    {
        if (item is null)
        {
            return;
        }

        var device = item.Device is null ? string.Empty : item.Device.FullLabel + Environment.NewLine;
        ShellReveal.Copy(device + item.Title + Environment.NewLine + item.StatusText
                         + (string.IsNullOrWhiteSpace(item.Message) ? string.Empty : Environment.NewLine + item.Message));
    }

    [RelayCommand]
    private void ClearRecent() => Recent.Clear();
}
