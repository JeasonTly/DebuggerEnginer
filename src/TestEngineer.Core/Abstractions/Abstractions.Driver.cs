using TestEngineer.Core.Models;

namespace TestEngineer.Core.Abstractions;

/// <summary>
/// 驱动分析服务契约：封装设备环境探测、只读硬件拓扑/状态采集、长流式日志/输入监听与 TinyALSA 会话级操作。
/// </summary>
public interface IDriverAnalysisService
{
    /// <summary>探测目标设备的内核版本、构建类型、UID、SELinux、boot_id 及随板诊断工具路径。</summary>
    Task<DriverEnvironmentInfo> ProbeEnvironmentAsync(
        string serial,
        CancellationToken cancellationToken = default);

    /// <summary>显式请求 adb root 并等待同一 serial 重连后重查权限。</summary>
    Task<(bool Succeeded, string Message, DriverEnvironmentInfo? UpdatedEnv)> RequestAdbRootAsync(
        string serial,
        CancellationToken cancellationToken = default);

    /// <summary>设置 SELinux Enforcing(true) / Permissive(false) 并回读结果。</summary>
    Task<(bool Succeeded, string CurrentMode, string Message)> SetSeLinuxEnforcingAsync(
        string serial,
        bool enforcing,
        CancellationToken cancellationToken = default);

    // 1. 内核与启动状态
    Task<KernelBootSummary> CaptureKernelBootSummaryAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        IReadOnlyDictionary<string, int>? previousRestartCounts = null,
        CancellationToken cancellationToken = default);

    Task<AdbStreamResult> StreamKernelLogAsync(
        string serial,
        KernelLogFollowMode preferredMode,
        Action<string> onLine,
        CancellationToken cancellationToken = default);

    /// <summary>显式重启设备，等待同一 serial 上线并核验 boot_id 变化。</summary>
    Task<(bool Succeeded, string Message, DriverEnvironmentInfo? NewEnv)> RebootAndWaitForOnlineAsync(
        string serial,
        string? previousBootId,
        bool tryAutoRoot,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default);

    // 2. GPIO
    Task<GpioSnapshot> CaptureGpioSnapshotAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        GpioSnapshot? previousSnapshotForDiff = null,
        CancellationToken cancellationToken = default);

    // 3. I2C / SPI
    Task<BusDeviceSnapshot> CaptureBusDevicesAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        CancellationToken cancellationToken = default);

    Task<string> InspectSysfsDirectoryAsync(
        string serial,
        string sysfsPath,
        CancellationToken cancellationToken = default);

    // 4. TP / Input
    Task<InputSnapshot> CaptureInputDevicesAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<AdbStreamResult> StreamInputEventsAsync(
        string serial,
        string? eventDevicePath,
        Action<string> onLine,
        CancellationToken cancellationToken = default);

    Task<string> CaptureDumpsysInputAsync(
        string serial,
        CancellationToken cancellationToken = default);

    // 5. Sensor
    Task<SensorServiceReport> CaptureSensorServiceAsync(
        string serial,
        CancellationToken cancellationToken = default);

    // 6. Audio / TinyALSA
    Task<AudioSnapshot> CaptureAudioSnapshotAsync(
        string serial,
        DriverEnvironmentInfo? env = null,
        CancellationToken cancellationToken = default);

    Task<(DriverFieldStatus Status, string Message, IReadOnlyList<TinyMixControl> Controls, string RawOutput)> CaptureTinyMixControlsAsync(
        string serial,
        int cardId,
        TinyMixSyntax syntax,
        IReadOnlyDictionary<int, string>? baselineByCtlId = null,
        CancellationToken cancellationToken = default);

    Task<TinyMixControl?> CaptureTinyMixControlDetailAsync(
        string serial,
        int cardId,
        TinyMixControl summary,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string ReadbackValue, string Message)> WriteTinyMixControlAsync(
        string serial,
        int cardId,
        int ctlId,
        string newValue,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default);

    Task<AudioRouteBatchResult> ApplyAudioRouteStepsAsync(
        string serial,
        int defaultCardId,
        IReadOnlyList<string> rawLines,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default);

    Task<AudioRouteBatchResult> RestoreAudioRouteStepsAsync(
        string serial,
        IReadOnlyList<AudioRouteStep> appliedSteps,
        TinyMixSyntax syntax,
        CancellationToken cancellationToken = default);

    Task<string> QueryPcmInfoAsync(
        string serial,
        int cardId,
        int deviceId,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string Message, AdbStreamResult? StreamResult)> PlayAudioAsync(
        string serial,
        int cardId,
        int deviceId,
        string localWavPath,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string Message, RemoteAudioSession? Session, Task<AdbStreamResult>? RunningTask)> StartCaptureAudioAsync(
        string serial,
        string? bootId,
        int cardId,
        int deviceId,
        uint sampleRate,
        ushort channels,
        ushort bitsPerSample,
        uint? durationSeconds = null,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default);

    Task<AudioCaptureFinalizeResult> StopAndPullCaptureAudioAsync(
        RemoteAudioSession session,
        Task<AdbStreamResult>? runningTask,
        string destinationWavPath,
        CancellationToken cancellationToken = default);

    /// <summary>在设备端执行单条 Device Shell 命令（流式输出，支持管道与重定向）。</summary>
    Task<AdbStreamResult> ExecuteDeviceShellStreamAsync(
        string serial,
        string rawShellCommand,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default);

    /// <summary>导出当前设备各驱动子系统的原始只读样本压缩包（已对序列号做可选脱敏）。</summary>
    Task<(bool Succeeded, string Message)> ExportRawDriverSampleZipAsync(
        string serial,
        string destinationZipPath,
        CancellationToken cancellationToken = default);
}
