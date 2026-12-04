using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TestEngineer.Desktop.Services;

public enum ToastKind
{
    Success,
    Info,
    Warning,
}

/// <summary>一条提示条。由 <see cref="Notifier"/> 创建并负责自动消失。</summary>
public sealed class ToastItem : ObservableObject
{
    internal ToastItem(ToastKind kind, string message, string? actionLabel, Action? action, TimeSpan lifetime)
    {
        Kind = kind;
        Message = message;
        ActionLabel = actionLabel;
        Action = action;
        Lifetime = lifetime;
    }

    public ToastKind Kind { get; }

    public string Message { get; }

    public string? ActionLabel { get; }

    public bool HasAction => Action is not null && !string.IsNullOrWhiteSpace(ActionLabel);

    internal Action? Action { get; }

    internal TimeSpan Lifetime { get; }

    internal DispatcherTimer? Timer { get; set; }
}

/// <summary>不打断操作的反馈：成功、信息、可继续的警告。需要用户决定的失败用错误窗。</summary>
public interface INotifier
{
    void Success(string message, string? actionLabel = null, Action? action = null);

    void Info(string message, string? actionLabel = null, Action? action = null);

    void Warn(string message, string? actionLabel = null, Action? action = null);
}

/// <summary>工作区右下角的提示条队列：最多 3 条，成功/信息 4 秒、警告 8 秒后消失，鼠标悬停时暂停。</summary>
public sealed partial class Notifier : ObservableObject, INotifier
{
    private const int MaxVisible = 3;
    private static readonly TimeSpan ShortLifetime = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LongLifetime = TimeSpan.FromSeconds(8);

    public Notifier()
    {
        Current = this;
    }

    /// <summary>供静态辅助类（如 <see cref="SavedFileNotice"/>）使用；应用启动后由 DI 创建。</summary>
    public static INotifier? Current { get; private set; }

    /// <summary>从旧到新；视图自下而上堆叠，最新的一条在最下方。</summary>
    public ObservableCollection<ToastItem> Items { get; } = [];

    public void Success(string message, string? actionLabel = null, Action? action = null) =>
        Show(ToastKind.Success, message, actionLabel, action, ShortLifetime);

    public void Info(string message, string? actionLabel = null, Action? action = null) =>
        Show(ToastKind.Info, message, actionLabel, action, ShortLifetime);

    public void Warn(string message, string? actionLabel = null, Action? action = null) =>
        Show(ToastKind.Warning, message, actionLabel, action, LongLifetime);

    /// <summary>鼠标进入提示条时暂停计时，离开后重新计时。</summary>
    public void Hold(ToastItem item, bool hold)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Timer is null)
        {
            return;
        }

        if (hold)
        {
            item.Timer.Stop();
        }
        else
        {
            item.Timer.Stop();
            item.Timer.Start();
        }
    }

    [RelayCommand]
    private void Dismiss(ToastItem? item)
    {
        if (item is null)
        {
            return;
        }

        item.Timer?.Stop();
        item.Timer = null;
        Items.Remove(item);
    }

    [RelayCommand]
    private void Invoke(ToastItem? item)
    {
        if (item is null)
        {
            return;
        }

        Dismiss(item);
        item.Action?.Invoke();
    }

    private void Show(ToastKind kind, string message, string? actionLabel, Action? action, TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => Show(kind, message, actionLabel, action, lifetime));
            return;
        }

        var item = new ToastItem(kind, message.Trim(), actionLabel, action, lifetime);
        while (Items.Count >= MaxVisible)
        {
            Dismiss(Items[0]);
        }

        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = lifetime };
        timer.Tick += (_, _) => Dismiss(item);
        item.Timer = timer;
        Items.Add(item);
        timer.Start();
    }
}
