using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TestEngineer.Adb.DeviceTests;
using TestEngineer.Adb.DeviceTests.Analyzers;
using TestEngineer.Adb.DeviceTests.Parsing;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Models;

namespace TestEngineer.Desktop.Services;

public sealed partial class DeviceTestRunItem : ObservableObject
{
    public DeviceTestRunItem(string serial, string runId)
    {
        Serial = serial;
        RunId = runId;
    }

    public string Serial { get; }
    public string RunId { get; }
    public string Key => Serial + "/" + RunId;

    [ObservableProperty] private string _typeText = string.Empty;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _detailText = string.Empty;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _elapsedText = string.Empty;
    [ObservableProperty] private string _remainingText = string.Empty;
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private string _stopHint = string.Empty;
    [ObservableProperty] private string _summary = string.Empty;
    [ObservableProperty] private string? _reportPath;
    [ObservableProperty] private bool? _screenTimeoutApplied;
    [ObservableProperty] private IReadOnlyList<DeviceMetricSample> _samples = [];
    [ObservableProperty] private IReadOnlyList<string> _events = [];
    [ObservableProperty] private IReadOnlyList<DeviceTestReportSection> _phoneSections = [];
    [ObservableProperty] private string _phoneMissing = string.Empty;

    public bool HasPhone => PhoneSections.Count > 0;

    public bool HasPhoneMissing => PhoneMissing.Length > 0;

    /// <summary>详情页里可折叠的各节。数据每次同步都会换新，展开状态按标题保留。</summary>
    [ObservableProperty] private IReadOnlyList<DeviceTestSectionView> _phoneViews = [];

    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);

    partial void OnPhoneSectionsChanged(IReadOnlyList<DeviceTestReportSection> value)
    {
        OnPropertyChanged(nameof(HasPhone));
        PhoneViews = value.Select(section => new DeviceTestSectionView(section, _expanded.Contains(section.Title), (title, open) =>
        {
            if (open)
            {
                _expanded.Add(title);
            }
            else
            {
                _expanded.Remove(title);
            }
        })).ToList();
    }

    partial void OnPhoneMissingChanged(string value) => OnPropertyChanged(nameof(HasPhoneMissing));

    /// <summary>上次同步时的已运行时长、总时长和同步时刻。两次同步之间按本机时钟往前推，进度每秒走而不是 5 秒一跳。</summary>
    private long _anchorElapsedMs;
    private long _anchorDurationMs;
    private long _anchorTimestamp;
    private bool _ticking;
    private long _shownElapsedMs;

    /// <summary>运行目录里数据文件的长度和修改时间。没变时不重新解析采样、事件和手机端结果。</summary>
    internal string? DetailSignature { get; set; }

    internal void SetClock(long elapsedMs, long durationMs, bool running)
    {
        // 运行中只往前走：新同步到的时长比已显示的小（手机心跳有延迟）时保持当前显示。
        if (running && _ticking && elapsedMs < _shownElapsedMs)
        {
            elapsedMs = _shownElapsedMs;
        }

        _anchorElapsedMs = elapsedMs;
        _anchorDurationMs = durationMs;
        _anchorTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _ticking = running;
        ShowClock(elapsedMs, running ? null : 1);
    }

    internal void Tick()
    {
        if (!_ticking)
        {
            return;
        }

        var since = (long)System.Diagnostics.Stopwatch.GetElapsedTime(_anchorTimestamp).TotalMilliseconds;
        ShowClock(_anchorElapsedMs + since, null);
    }

    private void ShowClock(long elapsedMs, double? forceRatio)
    {
        var duration = _anchorDurationMs;
        var elapsed = duration > 0 ? Math.Clamp(elapsedMs, 0, duration) : Math.Max(0, elapsedMs);
        _shownElapsedMs = elapsed;
        var ratio = forceRatio ?? (duration <= 0 ? 0 : elapsed / (double)duration);
        Progress = ratio * 100;
        ElapsedText = SampleOnlyAnalyzer.FormatClock(TimeSpan.FromMilliseconds(elapsed));
        RemainingText = SampleOnlyAnalyzer.FormatClock(TimeSpan.FromMilliseconds(Math.Max(0, duration - elapsed)));
    }
}

/// <summary>详情页里的一节手机端结果，默认折叠。</summary>
public sealed partial class DeviceTestSectionView : ObservableObject
{
    private readonly Action<string, bool> _remember;

    public DeviceTestSectionView(DeviceTestReportSection section, bool expanded, Action<string, bool> remember)
    {
        Section = section;
        _isExpanded = expanded;
        _remember = remember;
    }

    public DeviceTestReportSection Section { get; }

    public string Title => Loc.T(Section.Title);

    public IReadOnlyList<DeviceTestMetric> Metrics => Section.Metrics;

    public IReadOnlyList<DeviceTestTable> Tables => Section.Tables;

    [ObservableProperty] private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value) => _remember(Section.Title, value);
}

/// <summary>监听现有设备连接事件，同步整机测试并维护列表。不另起 track-devices。</summary>
public sealed class DeviceTestCenter
{
    private readonly IDeviceContext _devices;
    private readonly IDeviceTestDeployer _deployer;
    private readonly IDeviceTestSync _sync;
    private readonly IDeviceTestStore _store;
    private readonly IAdbProcessRunner _adb;
    private readonly IReadOnlyDictionary<DeviceTestType, IDeviceTestAnalyzer> _analyzers;
    private readonly Notifier _notifier;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _clock;
    private int _ticking;

    public DeviceTestCenter(
        IDeviceContext devices,
        IDeviceTestDeployer deployer,
        IDeviceTestSync sync,
        IDeviceTestStore store,
        IAdbProcessRunner adb,
        IEnumerable<IDeviceTestAnalyzer> analyzers,
        Notifier notifier)
    {
        _devices = devices;
        _deployer = deployer;
        _sync = sync;
        _store = store;
        _adb = adb;
        _analyzers = analyzers.ToDictionary(a => a.Type);
        _notifier = notifier;
        foreach (var stored in _store.LoadAll())
        {
            Runs.Add(CreateItem(stored));
        }

        _devices.DevicesChanged += (_, _) => _ = RefreshOnlineAsync();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += (_, _) => _ = RefreshOnlineAsync();
        _timer.Start();
        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _clock.Tick += (_, _) =>
        {
            foreach (var item in Runs)
            {
                item.Tick();
            }
        };
        _clock.Start();
    }

    public ObservableCollection<DeviceTestRunItem> Runs { get; } = [];

    public async Task<DeviceTestDeployResult> StartAsync(
        string serial,
        DeviceTestPlan plan,
        IProgress<RunningTaskState>? progress,
        CancellationToken cancellationToken)
    {
        var result = await _deployer.DeployAsync(serial, plan, progress, cancellationToken).ConfigureAwait(true);
        if (!result.Succeeded || result.Plan is null || string.IsNullOrWhiteSpace(result.PlanJson))
        {
            return result;
        }

        _store.SavePlan(serial, result.Plan, result.PlanJson);
        if (!string.IsNullOrWhiteSpace(result.PlanEnv))
        {
            _store.SaveText(serial, result.Plan.RunId, "plan.env", result.PlanEnv);
        }

        _store.SaveMeta(serial, result.Plan.RunId, new StoredDeviceTestMeta(false, null, null, result.ScreenTimeoutApplied));
        if (result.State is not null)
        {
            _store.SaveText(serial, result.Plan.RunId, "state.json", JsonSerializer.Serialize(result.State));
        }

        Upsert(serial, result.Plan.RunId);
        return result;
    }

    public async Task<DeviceTestStopResult> StopAsync(string serial, string runId, CancellationToken cancellationToken)
    {
        var plan = DeviceTestScriptBuilder.ParsePlan(_store.ReadText(serial, runId, "plan.json"));
        var result = await _deployer.StopAsync(serial, runId, plan?.Restore, plan?.FixBrightness == true, cancellationToken)
            .ConfigureAwait(true);
        await RefreshSerialAsync(serial, cancellationToken).ConfigureAwait(true);
        return result;
    }

    public async Task PullAsync(string serial, string runId, CancellationToken cancellationToken)
    {
        await PullRunAsync(serial, runId, drain: true, cancellationToken).ConfigureAwait(true);
        var item = Upsert(serial, runId);
        WriteReport(item);
        await RefreshSerialAsync(serial, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>这一轮有没有选拍照或录像，有的话导出时一起拉照片和录像。</summary>
    public bool HasMedia(string serial, string runId)
    {
        var plan = DeviceTestScriptBuilder.ParsePlan(_store.ReadText(serial, runId, "plan.json"));
        return plan?.PhoneModules.Any(m => m.Module is "camera" or "camcorder") == true
            || _store.ReadText(serial, runId, "camcorder-segments.csv") is { Length: > 0 }
            || _store.ReadText(serial, runId, "camera-stress.csv") is { Length: > 0 };
    }

    public bool IsOnline(string serial) => _devices.Devices.Any(d => d.IsOnline && d.Serial == serial);

    public Task<DeviceTestMediaResult> PullMediaAsync(string serial, string runId, string destination, CancellationToken cancellationToken) =>
        DeviceTestMedia.PullAsync(_adb, serial, runId, destination, cancellationToken);

    public async Task<string?> DeleteRemoteAsync(string serial, string runId, CancellationToken cancellationToken)
    {
        if (!DeviceTestKinds.IsValidRunId(runId))
        {
            return Loc.T("测试编号无效。");
        }

        var result = await _adb.ShellAsync(
            serial,
            "rm -rf " + ShellQuote.Quote(DeviceTestPaths.Run(runId)),
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(true);
        return result.Succeeded ? null : result.FailureMessage;
    }

    public string? DeleteLocal(string serial, string runId)
    {
        try
        {
            _store.DeleteRun(serial, runId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return ex.Message;
        }

        OnUi(() =>
        {
            var item = Runs.FirstOrDefault(r => r.Serial == serial && r.RunId == runId);
            if (item is not null)
            {
                Runs.Remove(item);
            }
        });
        return null;
    }

    private async Task RefreshOnlineAsync()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            var online = _devices.Devices.Where(d => d.IsOnline).Select(d => d.Serial).ToHashSet(StringComparer.Ordinal);
            foreach (var serial in online)
            {
                await RefreshSerialAsync(serial, CancellationToken.None).ConfigureAwait(true);
            }

            OnUi(() =>
            {
                foreach (var item in Runs.Where(r => !online.Contains(r.Serial)))
                {
                    ApplyLocal(item, connected: false, alive: null, bootMatches: null, bootReason: null, uptime: null);
                }
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private async Task RefreshSerialAsync(string serial, CancellationToken cancellationToken)
    {
        var text = await _sync.ReadSnapshotAsync(serial, cancellationToken).ConfigureAwait(false);
        var snapshot = DeviceTestTextParsers.ParseSnapshot(text);
        foreach (var remote in snapshot.Runs)
        {
            if (!DeviceTestKinds.IsValidRunId(remote.RunId))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(remote.PlanJson))
            {
                var plan = DeviceTestScriptBuilder.ParsePlan(remote.PlanJson);
                if (plan is not null)
                {
                    _store.SavePlan(serial, plan, remote.PlanJson);
                }
            }

            if (!string.IsNullOrWhiteSpace(remote.StateJson))
            {
                _store.SaveText(serial, remote.RunId, "state.json", remote.StateJson);
            }

            var state = DeviceTestTextParsers.ParseState(remote.StateJson);
            var planNow = DeviceTestScriptBuilder.ParsePlan(_store.ReadText(serial, remote.RunId, "plan.json"));
            var status = DeviceTestKinds.ResolveStatus(state?.Status ?? DeviceTestStatus.Unknown, null);
            var finished = remote.HasResult || DeviceTestKinds.IsTerminal(status);
            var settled = finished
                && _store.LoadMeta(serial, remote.RunId).NotifiedKind is not null
                && File.Exists(Path.Combine(_store.RunDirectory(serial, remote.RunId), "report.html"))
                && (!remote.HasResult || File.Exists(Path.Combine(_store.RunDirectory(serial, remote.RunId), "result.json")));
            if (!settled && (finished || remote.Alive || status is DeviceTestStatus.Running or DeviceTestStatus.Starting or DeviceTestStatus.Finishing))
            {
                try
                {
                    await PullRunAsync(serial, remote.RunId, drain: finished, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
                {
                }
            }

            var bootMatches = planNow?.BootId is null || snapshot.BootId is null
                ? (bool?)null
                : string.Equals(planNow.BootId, snapshot.BootId, StringComparison.OrdinalIgnoreCase);
            string? bootReason = null;
            if (bootMatches == false)
            {
                bootReason = await _sync.ReadBootReasonAsync(serial, cancellationToken).ConfigureAwait(false);
            }

            var item = Upsert(serial, remote.RunId);
            OnUi(() => ApplyLocal(item, true, remote.Alive, bootMatches, bootReason, snapshot.UptimeMs));
            await MaybeFinishAsync(item, remote.Alive, bootMatches, bootReason, snapshot.UptimeMs, cancellationToken).ConfigureAwait(false);
        }

        OnUi(() =>
        {
            foreach (var item in Runs.Where(r => r.Serial == serial && snapshot.Runs.All(remote => remote.RunId != r.RunId)))
            {
                ApplyLocal(item, true, null, null, null, snapshot.UptimeMs);
            }
        });
    }

    /// <summary>
    /// 本地文件长度和记录的偏移对不上时，说明上次写入后没有记下偏移，文件里是重复拼接。
    /// 偏移归零，调用方用整文件覆盖。
    /// </summary>
    private HashSet<string> ResetMismatchedOffsets(string serial, string runId, DeviceTestSyncState state)
    {
        var replace = new HashSet<string>(StringComparer.Ordinal);
        var dir = _store.RunDirectory(serial, runId);
        foreach (var name in DeviceTestSync.IncrementalFiles)
        {
            var path = Path.Combine(dir, name);
            var length = File.Exists(path) ? new FileInfo(path).Length : 0L;
            if (length == state.Get(name))
            {
                continue;
            }

            state.Set(name, 0);
            if (length > 0)
            {
                replace.Add(name);
            }
        }

        return replace;
    }

    private async Task PullRunAsync(string serial, string runId, bool drain, CancellationToken cancellationToken)
    {
        var state = _store.LoadSync(serial, runId);
        var before = DeviceTestSync.IncrementalFiles.ToDictionary(name => name, state.Get, StringComparer.Ordinal);
        var replace = ResetMismatchedOffsets(serial, runId, state);
        var batch = await _sync.PullFilesAsync(serial, runId, state, drain, cancellationToken).ConfigureAwait(false);
        foreach (var file in batch.Files)
        {
            try
            {
                _store.SaveBytes(serial, runId, file.Name, file.Data, file.Replace || replace.Contains(file.Name));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {
                state.Set(file.Name, before.TryGetValue(file.Name, out var offset) ? offset : 0);
            }
        }

        _store.SaveSync(serial, runId, state);
        if (drain)
        {
            await SaveRemoteTextAsync(serial, runId, "result.json", cancellationToken).ConfigureAwait(false);
            await SaveRemoteTextAsync(serial, runId, "dropbox.txt", cancellationToken).ConfigureAwait(false);
            await SaveRemoteTextAsync(serial, runId, "state.json", cancellationToken).ConfigureAwait(false);
            await SaveRemoteTextAsync(serial, runId, "agent-state.json", cancellationToken).ConfigureAwait(false);
            await SaveRemoteTextAsync(serial, runId, "agent-result.json", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SaveRemoteTextAsync(string serial, string runId, string name, CancellationToken cancellationToken)
    {
        var text = await _sync.ReadTextAsync(serial, DeviceTestPaths.File(runId, name), cancellationToken).ConfigureAwait(false);
        if (text is not null)
        {
            _store.SaveText(serial, runId, name, text);
        }
    }

    private async Task MaybeFinishAsync(
        DeviceTestRunItem item,
        bool? alive,
        bool? bootMatches,
        string? bootReason,
        long? uptime,
        CancellationToken cancellationToken)
    {
        var plan = DeviceTestScriptBuilder.ParsePlan(_store.ReadText(item.Serial, item.RunId, "plan.json"));
        var state = DeviceTestTextParsers.ParseState(_store.ReadText(item.Serial, item.RunId, "state.json"));
        var result = DeviceTestTextParsers.ParseResult(_store.ReadText(item.Serial, item.RunId, "result.json"));
        var meta = _store.LoadMeta(item.Serial, item.RunId);
        var inference = Infer(item, plan, state, result, meta, connected: true, alive, bootMatches, bootReason ?? meta.BootReason, uptime);
        if (inference.RestoreSettings && !meta.RestoreCompleted && plan?.Restore is not null)
        {
            var warning = await _deployer.RestoreAsync(item.Serial, plan.Restore, plan.FixBrightness, cancellationToken).ConfigureAwait(false);
            meta = meta with { RestoreCompleted = true };
            _store.SaveMeta(item.Serial, item.RunId, meta);
            if (!string.IsNullOrWhiteSpace(warning))
            {
                OnUi(() => _notifier.Warn(warning));
            }
        }

        // 结束后已经整理过一次（拉全、出报告、提示过）就不再每 5 秒重复拉取和重写报告。要重新拉取用「拉取」按钮。
        if (inference.PullAll && IsFinalized(item.Serial, item.RunId, meta, inference))
        {
            return;
        }

        if (inference.PullAll)
        {
            try
            {
                await PullRunAsync(item.Serial, item.RunId, drain: true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
            {
            }
        }

        var hasSamples = _store.ReadText(item.Serial, item.RunId, "samples.csv") is { Length: > 0 };
        if (inference.PullAll || (hasSamples && string.IsNullOrWhiteSpace(item.ReportPath)))
        {
            try
            {
                WriteReport(item);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
            {
            }
        }
        if (inference.PullAll && inference.Notify && !string.Equals(meta.NotifiedKind, inference.Kind.ToString(), StringComparison.Ordinal))
        {
            meta = meta with { NotifiedKind = inference.Kind.ToString() };
            _store.SaveMeta(item.Serial, item.RunId, meta);
            var message = inference.Title;
            OnUi(() =>
            {
                if (inference.Kind is DeviceTestInferenceKind.Completed)
                {
                    _notifier.Success(message);
                }
                else
                {
                    _notifier.Warn(message);
                }
            });
        }
    }

    private bool IsFinalized(string serial, string runId, StoredDeviceTestMeta meta, DeviceTestInference inference) =>
        string.Equals(meta.NotifiedKind, inference.Kind.ToString(), StringComparison.Ordinal)
        && File.Exists(Path.Combine(_store.RunDirectory(serial, runId), "report.html"));

    private void WriteReport(DeviceTestRunItem item)
    {
        var plan = DeviceTestScriptBuilder.ParsePlan(_store.ReadText(item.Serial, item.RunId, "plan.json"));
        if (plan is null || !_analyzers.TryGetValue(plan.Type, out var analyzer))
        {
            return;
        }

        var state = DeviceTestTextParsers.ParseState(_store.ReadText(item.Serial, item.RunId, "state.json"));
        var result = DeviceTestTextParsers.ParseResult(_store.ReadText(item.Serial, item.RunId, "result.json"));
        var rows = SampleCsvParser.ParseRows(_store.ReadText(item.Serial, item.RunId, "samples.csv"));
        var samples = SampleCsvParser.ToSamples(rows, state?.StartUptimeMs);
        var events = DeviceTestTextParsers.ParseEvents(_store.ReadText(item.Serial, item.RunId, "events.log"));
        var meta = _store.LoadMeta(item.Serial, item.RunId);
        var report = analyzer.Analyze(new DeviceTestAnalysisInput(item.Serial, plan, state, result, samples, events, meta.BootReason, meta.ScreenTimeoutApplied));
        var phone = LoadPhone(item.Serial, item.RunId);
        var agentText = _store.ReadText(item.Serial, item.RunId, "agent-events.log");
        var clock = TestEngineer.Adb.DeviceTests.Agent.ReportTime.TryCreate(state, result, agentText);
        var phoneTag = "[" + Loc.T("手机端") + "] ";
        var allEvents = report.Events
            .Concat(DeviceTestTextParsers.ParseEvents(agentText).Select(e => e with { Type = phoneTag + e.Type }))
            .OrderBy(e => e.UptimeMs)
            .ToList();
        report = report with
        {
            PhoneSections = phone,
            Events = allEvents,
            ClockOriginLocal = clock?.OriginLocal,
            ClockOriginUptimeMs = clock?.OriginUptimeMs ?? 0,
        };

        var html = HtmlReportWriter.Write(report);
        _store.SaveText(item.Serial, item.RunId, "report.html", html);
        var path = Path.Combine(_store.RunDirectory(item.Serial, item.RunId), "report.html");
        OnUi(() =>
        {
            item.ReportPath = path;
            item.Summary = SampleOnlyAnalyzer.FormatSummary(report);
            item.Samples = samples;
            item.Events = EventLines(item.Serial, item.RunId, events, state, result);
            item.PhoneSections = phone;
            item.PhoneMissing = phone.Count == 0 && plan?.PhoneModules.Count > 0
                ? Loc.T("没有读到手机端结果。")
                : string.Empty;
        });
    }

    /// <summary>运行目录里除报告和同步记录以外各文件的长度与修改时间。</summary>
    private string DetailSignature(string serial, string runId)
    {
        var dir = _store.RunDirectory(serial, runId);
        if (!Directory.Exists(dir))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder();
        foreach (var info in new DirectoryInfo(dir).EnumerateFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            if (info.Name is "report.html" or "sync.json" or "meta.json")
            {
                continue;
            }

            sb.Append(info.Name).Append(':').Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks).Append(';');
        }

        return sb.ToString();
    }

    /// <summary>运行器事件和手机端测试应用事件合在一起，最新的在前，时间换成本地时分秒。</summary>
    private IReadOnlyList<string> EventLines(
        string serial,
        string runId,
        IReadOnlyList<DeviceTestEvent> events,
        DeviceTestState? state,
        DeviceTestResult? result)
    {
        var agentText = _store.ReadText(serial, runId, "agent-events.log");
        var clock = TestEngineer.Adb.DeviceTests.Agent.ReportTime.TryCreate(state, result, agentText);
        var phone = Loc.T("手机端");
        var merged = events.Select(e => (e.UptimeMs, Text: e.Type + "  " + e.Detail))
            .Concat(DeviceTestTextParsers.ParseEvents(agentText).Select(e => (e.UptimeMs, Text: "[" + phone + "] " + e.Type + "  " + e.Detail)))
            .OrderByDescending(e => e.UptimeMs)
            .Take(200);
        return merged
            .Select(e => (clock is null ? e.UptimeMs.ToString(System.Globalization.CultureInfo.InvariantCulture) : clock.FormatShort(e.UptimeMs)) + "  " + e.Text)
            .ToList();
    }

    private IReadOnlyList<DeviceTestReportSection> LoadPhone(string serial, string runId)
    {
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in TestEngineer.Adb.DeviceTests.Agent.AgentSignalReport.DataFiles)
        {
            files[name] = _store.ReadText(serial, runId, name);
        }

        files["agent-events.log"] = _store.ReadText(serial, runId, "agent-events.log");
        var state = DeviceTestTextParsers.ParseState(_store.ReadText(serial, runId, "state.json"));
        var result = DeviceTestTextParsers.ParseResult(_store.ReadText(serial, runId, "result.json"));
        return TestEngineer.Adb.DeviceTests.Agent.AgentSignalReport.Build(
            _store.ReadText(serial, runId, "agent-result.json"),
            files,
            TestEngineer.Adb.DeviceTests.Agent.ReportTime.TryCreate(state, result, files["agent-events.log"]),
            DeviceTestPaths.AgentRunsRoot + "/" + runId);
    }

    private DeviceTestRunItem Upsert(string serial, string runId)
    {
        DeviceTestRunItem? item = null;
        OnUi(() =>
        {
            item = Runs.FirstOrDefault(r => r.Serial == serial && r.RunId == runId);
            if (item is null)
            {
                item = new DeviceTestRunItem(serial, runId);
                Runs.Insert(0, item);
            }
        });
        return item!;
    }

    private DeviceTestRunItem CreateItem(StoredDeviceTest stored)
    {
        var item = new DeviceTestRunItem(stored.Serial, stored.RunId);
        var meta = _store.LoadMeta(stored.Serial, stored.RunId);
        item.ScreenTimeoutApplied = meta.ScreenTimeoutApplied;
        ApplyLocal(item, connected: false, alive: null, bootMatches: null, bootReason: meta.BootReason, uptime: null);
        var report = Path.Combine(stored.Directory, "report.html");
        if (File.Exists(report))
        {
            item.ReportPath = report;
        }

        return item;
    }

    private void ApplyLocal(
        DeviceTestRunItem item,
        bool connected,
        bool? alive,
        bool? bootMatches,
        string? bootReason,
        long? uptime)
    {
        var plan = DeviceTestScriptBuilder.ParsePlan(_store.ReadText(item.Serial, item.RunId, "plan.json"));
        var state = DeviceTestTextParsers.ParseState(_store.ReadText(item.Serial, item.RunId, "state.json"));
        var result = DeviceTestTextParsers.ParseResult(_store.ReadText(item.Serial, item.RunId, "result.json"));
        var meta = _store.LoadMeta(item.Serial, item.RunId);
        if (bootReason is not null && !string.Equals(meta.BootReason, bootReason, StringComparison.Ordinal))
        {
            meta = meta with { BootReason = bootReason };
            _store.SaveMeta(item.Serial, item.RunId, meta);
        }

        var inference = Infer(item, plan, state, result, meta, connected, alive, bootMatches, bootReason ?? meta.BootReason, uptime);
        var duration = state?.DurationMs ?? plan?.DurationMs ?? 0;
        var elapsed = result?.ElapsedMs ?? state?.ElapsedMs ?? 0;
        var terminal = DeviceTestKinds.IsTerminal(DeviceTestKinds.ResolveStatus(state?.Status ?? DeviceTestStatus.Unknown, result?.Status));
        var running = connected && !terminal && alive != false
            && state?.Status is DeviceTestStatus.Running or DeviceTestStatus.Starting;
        if (running && uptime is long now && state is { StartUptimeMs: > 0 } && now >= state.StartUptimeMs)
        {
            // 手机当前开机时长减开始时刻，比 state.json 里最多晚一个采样间隔的 elapsedMs 更准。
            elapsed = Math.Max(elapsed, now - state.StartUptimeMs);
        }

        item.TypeText = Loc.T(DeviceTestKinds.TypeLabel(plan?.Type ?? DeviceTestType.SampleOnly));
        item.StatusText = inference.Title;
        item.DetailText = inference.Detail;
        item.SetClock(elapsed, duration, running);
        item.CanStop = connected && !terminal;
        item.StopHint = connected ? string.Empty : Loc.T("设备未连接，无法停止手机上的测试。");
        item.ScreenTimeoutApplied = meta.ScreenTimeoutApplied;
        var signature = DetailSignature(item.Serial, item.RunId) + "|" + terminal;
        if (string.Equals(signature, item.DetailSignature, StringComparison.Ordinal))
        {
            // 数据文件没变：不重新解析，详情里的表格也不会被整体重建。
            return;
        }

        item.DetailSignature = signature;
        var rows = SampleCsvParser.ParseRows(_store.ReadText(item.Serial, item.RunId, "samples.csv"));
        var samples = SampleCsvParser.ToSamples(rows, state?.StartUptimeMs);
        var events = DeviceTestTextParsers.ParseEvents(_store.ReadText(item.Serial, item.RunId, "events.log"));
        item.Samples = samples;
        item.Events = EventLines(item.Serial, item.RunId, events, state, result);
        var phone = LoadPhone(item.Serial, item.RunId);
        item.PhoneSections = phone;
        item.PhoneMissing = terminal && plan?.PhoneModules.Count > 0 && phone.Count == 0
            ? Loc.T("没有读到手机端结果。")
            : string.Empty;
        var reportText = _store.ReadText(item.Serial, item.RunId, "report.html");
        if (terminal && phone.Count > 0 && (reportText is null || !reportText.Contains("<!-- te-report-phone -->", StringComparison.Ordinal)))
        {
            WriteReport(item);
        }
        var report = Path.Combine(_store.RunDirectory(item.Serial, item.RunId), "report.html");
        if (File.Exists(report))
        {
            item.ReportPath = report;
        }
    }

    private static DeviceTestInference Infer(
        DeviceTestRunItem item,
        DeviceTestPlan? plan,
        DeviceTestState? state,
        DeviceTestResult? result,
        StoredDeviceTestMeta meta,
        bool connected,
        bool? alive,
        bool? bootMatches,
        string? bootReason,
        long? uptime)
    {
        var status = DeviceTestKinds.ResolveStatus(state?.Status ?? DeviceTestStatus.Unknown, result?.Status);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return DeviceTestInferenceEngine.Infer(new DeviceTestInferenceInput(
            connected,
            status,
            state?.HeartbeatUptimeMs,
            state?.HeartbeatEpoch,
            uptime,
            now,
            Math.Max(1, plan?.IntervalSeconds ?? DeviceTestPlan.DefaultIntervalSeconds),
            alive,
            result is not null,
            bootMatches,
            result?.ElapsedMs ?? state?.ElapsedMs ?? 0,
            bootReason,
            result?.GuardReason ?? state?.GuardReason,
            result?.ExitReason ?? state?.ExitReason,
            meta.ScreenTimeoutApplied ?? item.ScreenTimeoutApplied));
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }
}
