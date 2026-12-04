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
    private string _title = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIndeterminate))]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private double? _progress;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    private RunningTaskStatus _status = RunningTaskStatus.Running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private string? _resultPath;

    internal TaskItem(TaskCenter owner, string title, DeviceIdentity? device, CancellationTokenSource? cts, bool notifyOnSuccess)
    {
        _owner = owner;
        Title = title;
        _cts = cts;
        Device = device;
        NotifyOnSuccess = notifyOnSuccess;
        StartedAt = DateTimeOffset.Now;
    }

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
    public TaskItem Start(string title, string? serial, CancellationTokenSource? cts = null, bool notifyOnSuccess = true)
    {
        DeviceIdentity? identity = null;
        if (!string.IsNullOrWhiteSpace(serial))
        {
            var device = _devices.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
            identity = device is null ? _identities.Get(serial) : _identities.Get(device);
        }

        var item = new TaskItem(this, title, identity, cts, notifyOnSuccess);
        OnUi(() => Active.Add(item));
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

                _notifier.Warn(Loc.F($"{item.Title} 失败"), Loc.T("查看"), () => IsOpen = true);
                break;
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
