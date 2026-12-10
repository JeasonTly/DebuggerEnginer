using TestEngineer.Core.Models;

namespace TestEngineer.Core.Abstractions;

public interface IDeviceTestDeployer
{
    Task<DeviceTestDeployResult> DeployAsync(
        string serial,
        DeviceTestPlan plan,
        IProgress<RunningTaskState>? progress = null,
        CancellationToken cancellationToken = default);

    Task<DeviceTestStopResult> StopAsync(
        string serial,
        string runId,
        DeviceTestRestoreSettings? restore,
        bool restoreBrightness = false,
        CancellationToken cancellationToken = default);

    /// <summary>补做设置恢复。返回 null 表示读回与原值一致；否则是给用户看的警告。不写 stay_on。</summary>
    Task<string?> RestoreAsync(
        string serial,
        DeviceTestRestoreSettings restore,
        bool restoreBrightness = false,
        CancellationToken cancellationToken = default);
}

public interface IDeviceTestSync
{
    Task<string> ReadSnapshotAsync(string serial, CancellationToken cancellationToken = default);

    Task<DeviceTestPullBatch> PullFilesAsync(
        string serial,
        string runId,
        DeviceTestSyncState state,
        bool drain,
        CancellationToken cancellationToken = default);

    Task<string?> ReadTextAsync(string serial, string remotePath, CancellationToken cancellationToken = default);

    Task<string?> ReadBootReasonAsync(string serial, CancellationToken cancellationToken = default);
}

public interface IDeviceTestStore
{
    string Root { get; }

    string RunDirectory(string serial, string runId);

    IReadOnlyList<StoredDeviceTest> LoadAll();

    void SavePlan(string serial, DeviceTestPlan plan, string planJson);

    void SaveText(string serial, string runId, string fileName, string text);

    void SaveBytes(string serial, string runId, string fileName, byte[] data, bool replace);

    DeviceTestSyncState LoadSync(string serial, string runId);

    void SaveSync(string serial, string runId, DeviceTestSyncState state);

    StoredDeviceTestMeta LoadMeta(string serial, string runId);

    void SaveMeta(string serial, string runId, StoredDeviceTestMeta meta);

    string? ReadText(string serial, string runId, string fileName);

    void DeleteRun(string serial, string runId);
}

/// <summary>每种测试一个分析器。阶段 1 只有仅采样。</summary>
public interface IDeviceTestAnalyzer
{
    DeviceTestType Type { get; }

    DeviceTestReport Analyze(DeviceTestAnalysisInput input);
}

public sealed record DeviceTestAnalysisInput(
    string Serial,
    DeviceTestPlan Plan,
    DeviceTestState? State,
    DeviceTestResult? Result,
    IReadOnlyList<DeviceMetricSample> Samples,
    IReadOnlyList<DeviceTestEvent> Events,
    string? BootReason,
    bool? ScreenTimeoutApplied = null);

public sealed record StoredDeviceTest(
    string Serial,
    string RunId,
    string Directory,
    DeviceTestPlan? Plan,
    DeviceTestState? State,
    DeviceTestResult? Result);

public sealed record StoredDeviceTestMeta(
    bool RestoreCompleted,
    string? NotifiedKind,
    string? BootReason,
    bool? ScreenTimeoutApplied = null);
