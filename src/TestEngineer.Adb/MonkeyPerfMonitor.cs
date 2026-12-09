using System.Diagnostics;
using System.Globalization;
using TestEngineer.Adb.Parsing;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb;

/// <summary>
/// Monkey 压测期间的性能监控：开始时记下设备时间与各进程内存、重置 gfxinfo；
/// 之后每隔几秒采一次整机指标，每隔若干次采一次应用内存与帧统计；结束时读 dropbox 新增记录并汇总。
/// 单次采样失败只记一条说明，不影响 Monkey 本身。
/// </summary>
public sealed class MonkeyPerfMonitor(IAdbProcessRunner runner) : IMonkeyPerfMonitor
{
    public async Task<IMonkeyPerfSession> StartAsync(string serial, MonkeyMonitorOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentNullException.ThrowIfNull(options);
        var session = new Session(runner, serial, options);
        await session.CaptureBaselineAsync(cancellationToken).ConfigureAwait(false);
        session.StartSampling();
        return session;
    }

    private sealed class Session(IAdbProcessRunner runner, string serial, MonkeyMonitorOptions options) : IMonkeyPerfSession
    {
        private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(60);

        private readonly List<DeviceMetricSample> _device = [];
        private readonly List<AppMetricSample> _app = [];
        private readonly List<string> _warnings = [];
        private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _cts = new();
        private readonly Stopwatch _clock = new();
        private readonly int _interval = Math.Clamp(options.SampleIntervalSeconds, 1, 60);
        private readonly int _appEvery = Math.Max(1, options.AppSampleEvery);
        private DateTimeOffset _startedAt = DateTimeOffset.Now;
        private string? _deviceStartTime;
        private MemInfoSummary? _memStart;
        private GfxStats? _gfxDone;
        private GfxStats? _gfxCurrent;
        private CpuTimes? _lastCpu;
        private Task? _loop;
        private bool _finished;

        public event Action<DeviceMetricSample>? DeviceSampled;

        public event Action<AppMetricSample>? AppSampled;

        public async Task CaptureBaselineAsync(CancellationToken ct)
        {
            _startedAt = DateTimeOffset.Now;
            var date = await runner.ShellAsync(serial, "date '+%Y-%m-%d %H:%M:%S'", ShortTimeout, ct).ConfigureAwait(false);
            var text = date.StandardOutput.Trim();
            if (DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                _deviceStartTime = text;
            }
            else
            {
                Warn(Loc.T("读不到设备时间，无法筛选 dropbox 新增记录"));
            }

            var mem = await runner.ShellAsync(serial, "dumpsys meminfo", LongTimeout, ct).ConfigureAwait(false);
            if (mem.Succeeded)
            {
                _memStart = MemInfoDumpParser.ParseSummary(mem.StandardOutput);
            }

            if (options.Package is { } package)
            {
                // 清空之前的帧统计，只算压测期间的。
                await runner.ShellAsync(serial, "dumpsys gfxinfo " + ShellQuote.Quote(package) + " reset", ShortTimeout, ct).ConfigureAwait(false);
            }

            _clock.Start();
        }

        public void StartSampling() => _loop = Task.Run(() => LoopAsync(_cts.Token));

        private async Task LoopAsync(CancellationToken ct)
        {
            var round = 0;
            while (!ct.IsCancellationRequested)
            {
                var began = _clock.Elapsed;
                try
                {
                    await SampleDeviceAsync(ct).ConfigureAwait(false);
                    if (options.Package is not null && round % _appEvery == 0)
                    {
                        await SampleAppAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Warn(Loc.T("部分采样失败：") + ex.Message);
                }

                round++;
                var wait = TimeSpan.FromSeconds(_interval) - (_clock.Elapsed - began);
                if (wait > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }

        private async Task SampleDeviceAsync(CancellationToken ct)
        {
            var result = await runner.ShellAsync(serial, DeviceSnapshotParser.Script, ShortTimeout, ct).ConfigureAwait(false);
            if (!result.Succeeded && string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                Warn(Loc.T("整机采样失败：") + result.FailureMessage);
                return;
            }

            var snapshot = DeviceSnapshotParser.Parse(result.StandardOutput);
            var sample = new DeviceMetricSample(_clock.Elapsed, snapshot, MonkeyPerfAnalyzer.CpuPercent(_lastCpu, snapshot.Cpu));
            _lastCpu = snapshot.Cpu ?? _lastCpu;
            if (snapshot.Psi is null)
            {
                Warn(Loc.T("PSI（/proc/pressure）不可读：内核不支持或权限不足，不评估系统压力"));
            }

            if (snapshot.Freqs.Count == 0)
            {
                Warn(Loc.T("CPU 频率节点不可读，不评估限频"));
            }

            lock (_device)
            {
                _device.Add(sample);
            }

            DeviceSampled?.Invoke(sample);
        }

        private async Task SampleAppAsync(CancellationToken ct)
        {
            var package = ShellQuote.Quote(options.Package!);
            // gfxinfo 只要前面的统计段；直方图在前 30 行内。
            var result = await runner.ShellAsync(
                serial,
                $"echo @@MEMINFO; dumpsys meminfo {package}; echo @@GFX; dumpsys gfxinfo {package} | head -40",
                LongTimeout,
                ct).ConfigureAwait(false);
            var output = result.StandardOutput;
            var split = output.IndexOf("@@GFX", StringComparison.Ordinal);
            var memText = split >= 0 ? output[..split] : output;
            var gfxText = split >= 0 ? output[(split + 5)..] : string.Empty;

            var mem = MemInfoDumpParser.ParseApp(memText);
            var gfx = GfxInfoParser.Parse(gfxText);
            var pid = mem?.Pid ?? gfx?.Pid;
            var sample = mem is null
                ? new AppMetricSample(_clock.Elapsed, null, 0, 0, 0, 0, null, null)
                : new AppMetricSample(_clock.Elapsed, pid, mem.TotalPssKb, mem.JavaHeapKb, mem.NativeHeapKb, mem.GraphicsKb, mem.Activities, mem.Views);
            if (gfx is not null)
            {
                AccumulateGfx(gfx);
            }

            lock (_app)
            {
                _app.Add(sample);
            }

            AppSampled?.Invoke(sample);
        }

        /// <summary>进程重启（pid 变化或帧数变少）时，把上一段的统计并入已完成部分。</summary>
        private void AccumulateGfx(GfxStats gfx)
        {
            if (_gfxCurrent is { } current && (current.Pid != gfx.Pid || gfx.TotalFrames < current.TotalFrames))
            {
                _gfxDone = _gfxDone is null ? current : GfxStats.Merge(_gfxDone, current);
            }

            _gfxCurrent = gfx;
        }

        public async Task<MonkeyPerfReport> FinishAsync(MonkeyRunResult? run, bool cancelled, IProgress<RunningTaskState>? progress = null, CancellationToken cancellationToken = default)
        {
            if (_finished)
            {
                throw new InvalidOperationException("The monitor session has already finished.");
            }

            _finished = true;
            var duration = _clock.Elapsed;
            await StopLoopAsync().ConfigureAwait(false);
            var state = RunningTaskState.Begin(Loc.T("整理性能数据"));

            if (options.Package is not null)
            {
                progress?.Report(state.Update(null, Loc.T("读取应用内存与帧统计…")));
                await TryAsync(() => SampleAppAsync(cancellationToken)).ConfigureAwait(false);
            }

            progress?.Report(state.Update(null, Loc.T("读取各进程内存…")));
            MemInfoSummary? memEnd = null;
            await TryAsync(async () =>
            {
                var mem = await runner.ShellAsync(serial, "dumpsys meminfo", LongTimeout, cancellationToken).ConfigureAwait(false);
                if (mem.Succeeded)
                {
                    memEnd = MemInfoDumpParser.ParseSummary(mem.StandardOutput);
                }
            }).ConfigureAwait(false);

            progress?.Report(state.Update(null, Loc.T("读取 dropbox 崩溃记录…")));
            var dropBox = await ReadDropBoxAsync(cancellationToken).ConfigureAwait(false);

            var gfx = _gfxDone is null ? _gfxCurrent : _gfxCurrent is null ? _gfxDone : GfxStats.Merge(_gfxDone, _gfxCurrent);
            var growth = MonkeyPerfAnalyzer.MemoryGrowth(_memStart, memEnd);
            var crashes = run?.CrashCount ?? 0;
            var anrs = run?.AnrCount ?? 0;
            List<DeviceMetricSample> device;
            List<AppMetricSample> app;
            lock (_device) device = [.. _device];
            lock (_app) app = [.. _app];
            var findings = MonkeyPerfAnalyzer.Analyze(options.Package, duration, device, app, gfx, dropBox, growth, crashes, anrs);
            List<string> warnings;
            lock (_warnings) warnings = [.. _warnings];
            if (device.Count == 0)
            {
                warnings.Insert(0, Loc.T("没有采到整机数据"));
            }

            if (run is { StoppedByDuration: false } && !cancelled)
            {
                var ran = MonkeyPerfAnalyzer.FormatElapsed(run.Elapsed);
                warnings.Insert(0, Loc.F($"Monkey 运行 {ran} 后自行结束，未到设定时长，原因见 Monkey 日志"));
            }

            return new MonkeyPerfReport(
                serial,
                options.Package,
                _startedAt,
                duration,
                _interval,
                device,
                app,
                gfx,
                dropBox,
                growth,
                crashes,
                anrs,
                options.Package is null ? 0 : MonkeyPerfAnalyzer.CountRestarts(app),
                cancelled,
                findings,
                warnings);
        }

        private async Task<IReadOnlyList<DropBoxEntry>> ReadDropBoxAsync(CancellationToken ct)
        {
            if (_deviceStartTime is null)
            {
                return [];
            }

            try
            {
                var list = await runner.ShellAsync(serial, "dumpsys dropbox", LongTimeout, ct).ConfigureAwait(false);
                var start = DateTime.ParseExact(_deviceStartTime, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                var entries = DropBoxParser.ParseList(list.StandardOutput)
                    .Where(e => e.Time >= start && DropBoxParser.StabilityTags.Contains(e.Tag))
                    .ToList();
                if (entries.Count == 0)
                {
                    return entries;
                }

                // 有新增崩溃类记录时，再读正文提取进程名。
                var detailed = new List<DropBoxEntry>();
                foreach (var tag in entries.Select(e => e.Tag).Distinct().Where(DropBoxParser.DetailTags.Contains))
                {
                    var detail = await runner.ShellAsync(serial, DropBoxParser.DetailCommand(tag), LongTimeout, ct).ConfigureAwait(false);
                    detailed.AddRange(DropBoxParser.ParseDetails(detail.StandardOutput).Where(e => e.Time >= start && e.Tag == tag));
                }

                return entries
                    .Select(e => detailed.FirstOrDefault(d => d.Tag == e.Tag && d.Time == e.Time && d.Process is not null) ?? e)
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn(Loc.T("读取 dropbox 失败：") + ex.Message);
                return [];
            }
        }

        private async Task TryAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn(Loc.T("部分采样失败：") + ex.Message);
            }
        }

        private void Warn(string message)
        {
            lock (_warnings)
            {
                // 同一类问题只记一次（按去掉细节前的前缀判断）。
                var key = message.Split('：', ':')[0];
                if (_warned.Add(key))
                {
                    _warnings.Add(message);
                }
            }
        }

        private async Task StopLoopAsync()
        {
            if (!_cts.IsCancellationRequested)
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }

            if (_loop is not null)
            {
                try
                {
                    await _loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopLoopAsync().ConfigureAwait(false);
            _cts.Dispose();
        }
    }
}
