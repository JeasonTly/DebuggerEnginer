using TestEngineer.Core.Models;

namespace TestEngineer.Core.Abstractions;

/// <summary>
/// 执行 adb 命令的统一入口。参数始终以列表传递（ArgumentList），禁止拼接命令行字符串。
/// </summary>
public interface IAdbProcessRunner
{
    /// <param name="arguments">adb 子命令及参数（不含 adb 可执行文件本身与 -s 选项）。</param>
    /// <param name="serial">目标设备序列号；为 null 时不附加 -s。</param>
    /// <param name="timeout">超时；null 使用实现默认值，<see cref="Timeout.InfiniteTimeSpan"/> 表示不超时。</param>
    /// <param name="onStdout">stdout 流式回调（按行；不完整的末行在短暂空闲后也会送出）。</param>
    /// <param name="onStderr">stderr 流式回调。</param>
    Task<AdbCommandResult> RunAsync(
        IReadOnlyList<string> arguments,
        string? serial = null,
        TimeSpan? timeout = null,
        Action<string>? onStdout = null,
        Action<string>? onStderr = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 启动持续流式 adb 子进程（如 dmesg -w、getevent -lt、logcat）：
    /// 不套用默认 30 秒超时，不在内存中累积完整 stdout，限制单行最大长度并仅保留有限 stderr 尾部。
    /// </summary>
    Task<AdbStreamResult> RunStreamAsync(
        IReadOnlyList<string> arguments,
        string? serial = null,
        Action<string>? onStdout = null,
        Action<string>? onStderr = null,
        AdbStreamOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>定位外部工具（adb、scrcpy、apksigner）。</summary>
public interface IToolLocator
{
    /// <summary>找到 adb.exe 的完整路径；未找到返回 null。</summary>
    string? FindAdb();

    /// <summary>找到 scrcpy.exe 的完整路径；未找到返回 null。</summary>
    string? FindScrcpy();

    /// <summary>找到 apksigner.bat 的完整路径；未找到返回 null。</summary>
    string? FindApksigner();
}

/// <summary>设备列表变化通知参数。</summary>
public sealed class DevicesChangedEventArgs(IReadOnlyList<AndroidDevice> devices) : EventArgs
{
    public IReadOnlyList<AndroidDevice> Devices { get; } = devices;
}

/// <summary>设备枚举与热插拔跟踪。事件可能在后台线程触发。</summary>
public interface IDeviceTracker : IAsyncDisposable
{
    IReadOnlyList<AndroidDevice> Devices { get; }

    /// <summary>当前使用的跟踪方式描述（track-devices / polling）。</summary>
    string Mode { get; }

    /// <summary>最近一次错误（如未找到 adb）；正常为 null。</summary>
    string? LastError { get; }

    event EventHandler<DevicesChangedEventArgs>? DevicesChanged;

    /// <summary>启动后台跟踪；完成首次枚举后返回。重复调用无副作用。</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();

    /// <summary>立即重新枚举一次。</summary>
    Task<IReadOnlyList<AndroidDevice>> RefreshAsync(CancellationToken cancellationToken = default);
}

/// <summary>当前设备上下文：所有页面通过它获取目标设备。事件可能在后台线程触发。</summary>
public interface IDeviceContext
{
    AndroidDevice? Current { get; }

    IReadOnlyList<AndroidDevice> Devices { get; }

    /// <summary>当前设备变化（切换、断开、状态变化）。</summary>
    event EventHandler? CurrentChanged;

    event EventHandler? DevicesChanged;

    /// <summary>切换当前设备；serial 为 null 清除选择。返回是否成功（设备必须存在）。</summary>
    bool Select(string? serial);

    Task StartAsync(CancellationToken cancellationToken = default);

    Task RefreshAsync(CancellationToken cancellationToken = default);
}

/// <summary>手机性能分析：采样 CPU（top + dumpsys cpuinfo）与内存（dumpsys meminfo），找出占用高的进程并说明主要原因。</summary>
public interface IPerformanceAnalysisService
{
    Task<PerformanceReport> AnalyzeAsync(
        string serial,
        PerformanceAnalysisOptions options,
        IProgress<RunningTaskState>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Monkey 压测期间的性能与稳定性监控：开始时采基线并定时采样，结束时汇总成报告。</summary>
public interface IMonkeyPerfMonitor
{
    /// <summary>采集基线（设备时间、各进程内存、重置 gfxinfo）并启动后台采样。</summary>
    Task<IMonkeyPerfSession> StartAsync(string serial, MonkeyMonitorOptions options, CancellationToken cancellationToken = default);
}

/// <summary>一次监控。采样事件在后台线程触发。</summary>
public interface IMonkeyPerfSession : IAsyncDisposable
{
    event Action<DeviceMetricSample>? DeviceSampled;

    event Action<AppMetricSample>? AppSampled;

    /// <summary>停止采样，读取结束数据（dropbox、各进程内存、gfxinfo）并生成报告。</summary>
    Task<MonkeyPerfReport> FinishAsync(
        MonkeyRunResult? run,
        bool cancelled,
        IProgress<RunningTaskState>? progress = null,
        CancellationToken cancellationToken = default);
}
