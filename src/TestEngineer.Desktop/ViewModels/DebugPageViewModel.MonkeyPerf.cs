using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestEngineer.Adb;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Controls;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.ViewModels;

/// <summary>Monkey 监控的一张小图：一个指标、一个 Y 轴；两条线以上带图例。</summary>
public sealed partial class MonkeyChartViewModel(string key, string title, string unit, string valueFormat, double yMin, double yMax)
    : LocalizedObservableObject
{
    public string Key { get; } = key;
    public string Title => Loc.T(title);
    public string Unit { get; } = unit;
    public string ValueFormat { get; } = valueFormat;
    public double YMin { get; } = yMin;
    public double YMax { get; } = yMax;

    /// <summary>所有图共用的时间轴终点（秒）。</summary>
    [ObservableProperty] private double _xMax = double.NaN;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Legend))]
    [NotifyPropertyChangedFor(nameof(HasLegend))]
    [NotifyPropertyChangedFor(nameof(Latest))]
    private IReadOnlyList<TrendSeries> _series = [];

    public IReadOnlyList<PerfLegendItem> Legend => Series.Select(s => new PerfLegendItem(s.Series, s.Label)).ToList();

    public bool HasLegend => Series.Count > 1;

    /// <summary>标题右侧的最新值（单条线时）。</summary>
    public string Latest => Series.Count == 1 && Series[0].Points.Count > 0
        ? Series[0].Points[^1].Y.ToString(ValueFormat, System.Globalization.CultureInfo.InvariantCulture) + " " + Unit
        : string.Empty;
}

/// <summary>一条结论。等级用图标 + 文字表示，不只靠颜色。</summary>
public sealed class MonkeyFindingRowViewModel(MonkeyFinding finding) : LocalizedObservableObject
{
    public MonkeyFindingLevel Level { get; } = finding.Level;
    public string LevelLabel => MonkeyPerfAnalyzer.LevelLabel(finding.Level);
    public string Icon => finding.Level switch
    {
        MonkeyFindingLevel.Problem => "✕",
        MonkeyFindingLevel.Notice => "!",
        _ => "✓",
    };
    public string Area => Loc.Refresh(finding.Area);
    public string Text => Loc.Refresh(finding.Text);
}

public sealed partial class DebugPageViewModel
{
    private const string MonkeyCategoryKey = "Monkey";

    private readonly IMonkeyPerfMonitor _monkeyMonitor;
    private readonly List<DeviceMetricSample> _liveDevice = [];
    private readonly List<AppMetricSample> _liveApp = [];
    private string? _livePackage;
    private string _monkeyLog = string.Empty;
    private string _monkeyLogTitle = "Monkey";

    public bool IsMonkeyCategory => NormalizeCat(SelectedCategory) == NormalizeCat(MonkeyCategoryKey);

    public ObservableCollection<MonkeyChartViewModel> MonkeyCharts { get; } = [];

    public ObservableCollection<MonkeyFindingRowViewModel> MonkeyFindings { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMonkeyCharts))]
    private bool _isMonkeyMonitoring;

    [ObservableProperty] private string _monkeyLiveStatus = Loc.T("运行 Monkey 时自动采集：应用内存与卡顿、整机 CPU / 内存 / 温度 / 频率 / 电量，以及崩溃、ANR、Native 崩溃记录");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMonkeyReport))]
    [NotifyPropertyChangedFor(nameof(MonkeySummary))]
    [NotifyPropertyChangedFor(nameof(MonkeyWarnings))]
    [NotifyPropertyChangedFor(nameof(HasMonkeyWarnings))]
    [NotifyCanExecuteChangedFor(nameof(CopyMonkeyReportCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportMonkeyReportCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportMonkeyCsvCommand))]
    private MonkeyPerfReport? _monkeyReport;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowMonkeyLogCommand))]
    private bool _hasMonkeyLog;

    public bool HasMonkeyReport => MonkeyReport is not null;

    public bool HasMonkeyCharts => MonkeyCharts.Count > 0;

    public string MonkeySummary => MonkeyReport is { } r ? MonkeyPerfAnalyzer.SummaryLine(r) : string.Empty;

    public string MonkeyWarnings => MonkeyReport is { } r ? string.Join(Environment.NewLine, r.Warnings.Select(w => "· " + Loc.Refresh(w))) : string.Empty;

    public bool HasMonkeyWarnings => MonkeyReport is { Warnings.Count: > 0 };

    /// <summary>开始监控：采基线可能要几秒。失败时提示并返回 null，Monkey 照常运行。</summary>
    private async Task<IMonkeyPerfSession?> StartMonkeyMonitorAsync(string serial, string? package, ActiveRun run, CancellationToken token)
    {
        ApplyTaskProgress(run, RunningTaskState.Begin(run.Title, Loc.T("采集性能基线…")));
        try
        {
            var session = await Task.Run(() => _monkeyMonitor.StartAsync(serial, new MonkeyMonitorOptions(package), token), token);
            _liveDevice.Clear();
            _liveApp.Clear();
            _livePackage = package;
            MonkeyCharts.Clear();
            MonkeyFindings.Clear();
            MonkeyReport = null;
            IsMonkeyMonitoring = true;
            MonkeyLiveStatus = Loc.T("监控中…");
            var dispatcher = Application.Current?.Dispatcher;
            session.DeviceSampled += sample => dispatcher?.BeginInvoke(() => OnLiveDeviceSample(sample));
            session.AppSampled += sample => dispatcher?.BeginInvoke(() => OnLiveAppSample(sample));
            return session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notifier.Current?.Warn(Loc.T("性能监控未启动，Monkey 照常运行：") + ex.Message);
            return null;
        }
    }

    private async Task FinishMonkeyMonitorAsync(IMonkeyPerfSession session, MonkeyRunResult? result, bool cancelled, ActiveRun run)
    {
        var progress = new Progress<RunningTaskState>(state => ApplyTaskProgress(run, state));
        try
        {
            MonkeyLiveStatus = Loc.T("整理性能数据…");
            var report = await Task.Run(() => session.FinishAsync(result, cancelled, progress));
            ApplyMonkeyReport(report);
            var problems = report.Findings.Count(f => f.Level == MonkeyFindingLevel.Problem);
            var notices = report.Findings.Count(f => f.Level == MonkeyFindingLevel.Notice);
            MonkeyLiveStatus = Loc.F($"监控完成 · 异常 {problems} 项 · 注意 {notices} 项");
        }
        catch (Exception ex)
        {
            MonkeyLiveStatus = Loc.T("性能数据整理失败：") + ex.Message;
        }
        finally
        {
            IsMonkeyMonitoring = false;
            await session.DisposeAsync();
        }
    }

    private void OnLiveDeviceSample(DeviceMetricSample sample)
    {
        if (!IsMonkeyMonitoring)
        {
            return;
        }

        _liveDevice.Add(sample);
        RebuildMonkeyCharts(_liveDevice, _liveApp, _livePackage is not null);
        var s = sample.Snapshot;
        var parts = new List<string> { Loc.F($"监控中 · 已采样 {_liveDevice.Count} 次") };
        if (sample.CpuPercent is { } cpu) parts.Add($"CPU {cpu:F0}%");
        if (s.MemAvailableKb is { } mem) parts.Add(Loc.F($"可用内存 {MonkeyPerfAnalyzer.FormatKb(mem)}"));
        if (s.BatteryTempC is { } temp) parts.Add(Loc.F($"电池 {temp:F1} °C"));
        if (s.ThermalStatus is { } status) parts.Add(Loc.F($"热状态 {status}"));
        if (_liveApp.LastOrDefault(a => a.Pid is not null) is { } app) parts.Add($"PSS {MonkeyPerfAnalyzer.FormatKb(app.TotalPssKb)}");
        MonkeyLiveStatus = string.Join(" · ", parts);
    }

    private void OnLiveAppSample(AppMetricSample sample)
    {
        if (!IsMonkeyMonitoring)
        {
            return;
        }

        _liveApp.Add(sample);
        RebuildMonkeyCharts(_liveDevice, _liveApp, _livePackage is not null);
    }

    private void ApplyMonkeyReport(MonkeyPerfReport report)
    {
        RebuildMonkeyCharts(report.Device, report.App, report.Package is not null);
        MonkeyFindings.Clear();
        // 异常在前，其次注意、正常；同级保持分析顺序。
        foreach (var f in report.Findings.Select((f, i) => (f, i)).OrderByDescending(x => x.f.Level).ThenBy(x => x.i))
        {
            MonkeyFindings.Add(new MonkeyFindingRowViewModel(f.f));
        }

        MonkeyReport = report;
    }

    /// <summary>按采样数据重建各图的线；图表对象保留，只替换数据，悬停状态不丢。</summary>
    private void RebuildMonkeyCharts(IReadOnlyList<DeviceMetricSample> device, IReadOnlyList<AppMetricSample> app, bool appMode)
    {
        var wanted = new List<(MonkeyChartViewModel Template, IReadOnlyList<TrendSeries> Series)>();
        static Point P(TimeSpan t, double y) => new(t.TotalSeconds, y);
        static TrendSeries Line(int series, string label, IEnumerable<Point> points) => new(series, label, points.ToList());

        if (appMode)
        {
            var running = app.Where(a => a.Pid is not null).ToList();
            if (running.Count > 0)
            {
                wanted.Add((new MonkeyChartViewModel("app", "应用内存", "MB", "F1", 0, double.NaN),
                [
                    Line(1, "PSS", running.Select(a => P(a.Elapsed, a.TotalPssKb / 1024.0))),
                    Line(2, "Java Heap", running.Select(a => P(a.Elapsed, a.JavaHeapKb / 1024.0))),
                    Line(3, "Native Heap", running.Select(a => P(a.Elapsed, a.NativeHeapKb / 1024.0))),
                    Line(4, "Graphics", running.Select(a => P(a.Elapsed, a.GraphicsKb / 1024.0))),
                ]));
            }
        }

        void AddSingle(string key, string title, string unit, string format, double yMin, double yMax, Func<DeviceMetricSample, double?> value)
        {
            var points = device.Where(d => value(d) is not null).Select(d => P(d.Elapsed, value(d)!.Value)).ToList();
            if (points.Count > 0)
            {
                wanted.Add((new MonkeyChartViewModel(key, title, unit, format, yMin, yMax), [Line(1, title, points)]));
            }
        }

        AddSingle("cpu", "整机 CPU 使用率", "%", "F0", 0, 100, d => d.CpuPercent);
        AddSingle("mem", "系统可用内存", "MB", "F0", 0, double.NaN, d => d.Snapshot.MemAvailableKb / 1024.0);

        var temps = new List<TrendSeries>();
        void AddTemp(int series, string label, Func<DeviceMetricSnapshot, double?> value)
        {
            var points = device.Where(d => value(d.Snapshot) is not null).Select(d => P(d.Elapsed, value(d.Snapshot)!.Value)).ToList();
            if (points.Count > 0) temps.Add(Line(series, label, points));
        }

        AddTemp(1, "电池", s => s.BatteryTempC);
        AddTemp(2, "机身", s => s.SkinTempC);
        AddTemp(3, "CPU", s => s.CpuTempC);
        if (temps.Count > 0)
        {
            wanted.Add((new MonkeyChartViewModel("temp", "温度", "°C", "F1", double.NaN, double.NaN), temps));
        }

        var policies = device.SelectMany(d => d.Snapshot.Freqs.Select(f => f.Policy)).Distinct().Order(StringComparer.Ordinal).ToList();
        if (policies.Count > 0)
        {
            wanted.Add((new MonkeyChartViewModel("freq", "CPU 频率上限（占硬件最高）", "%", "F0", 0, 100),
                policies.Select((p, i) => Line(Math.Min(i + 1, 7), p, device
                    .Select(d => (d.Elapsed, Freq: d.Snapshot.Freqs.FirstOrDefault(f => f.Policy == p)))
                    .Where(x => x.Freq is not null)
                    .Select(x => P(x.Elapsed, x.Freq!.CapRatio * 100)))).ToList()));
        }

        AddSingle("battery", "电量", "%", "F0", 0, 100, d => d.Snapshot.BatteryLevel);

        if (device.Any(d => d.Snapshot.Psi is not null))
        {
            var psi = new List<TrendSeries>();
            void AddPsi(int series, string label, Func<PsiReading, double?> value)
            {
                var points = device.Where(d => d.Snapshot.Psi is { } r && value(r) is not null)
                    .Select(d => P(d.Elapsed, value(d.Snapshot.Psi!)!.Value)).ToList();
                if (points.Count > 0) psi.Add(Line(series, label, points));
            }

            AddPsi(1, "CPU", r => r.Cpu);
            AddPsi(2, "内存", r => r.Memory);
            AddPsi(3, "IO", r => r.Io);
            wanted.Add((new MonkeyChartViewModel("psi", "系统压力 PSI（some avg10）", "%", "F1", 0, double.NaN), psi));
        }

        var keys = wanted.Select(w => w.Template.Key).ToList();
        if (!keys.SequenceEqual(MonkeyCharts.Select(c => c.Key)))
        {
            MonkeyCharts.Clear();
            foreach (var (template, _) in wanted)
            {
                MonkeyCharts.Add(template);
            }

            OnPropertyChanged(nameof(HasMonkeyCharts));
        }

        var xMax = wanted.SelectMany(w => w.Series).Where(s => s.Points.Count > 0).Select(s => s.Points[^1].X).DefaultIfEmpty(double.NaN).Max();
        for (var i = 0; i < wanted.Count; i++)
        {
            MonkeyCharts[i].XMax = xMax;
            MonkeyCharts[i].Series = wanted[i].Series;
        }
    }

    [RelayCommand(CanExecute = nameof(HasMonkeyLog))]
    private void ShowMonkeyLog() => ShowResult(_monkeyLogTitle, _monkeyLog);

    [RelayCommand(CanExecute = nameof(HasMonkeyReport))]
    private void CopyMonkeyReport()
    {
        if (MonkeyReport is null)
        {
            return;
        }

        ShellReveal.Copy(MonkeyPerfAnalyzer.FormatReport(MonkeyReport));
        Notifier.Current?.Success(Loc.T("监控报告已复制"));
    }

    [RelayCommand(CanExecute = nameof(HasMonkeyReport))]
    private void ExportMonkeyReport() => ExportMonkey(csv: false);

    [RelayCommand(CanExecute = nameof(HasMonkeyReport))]
    private void ExportMonkeyCsv() => ExportMonkey(csv: true);

    private void ExportMonkey(bool csv)
    {
        if (MonkeyReport is not { } report)
        {
            return;
        }

        var model = string.IsNullOrWhiteSpace(_devices.Current?.Model)
            ? "device"
            : DebugCommandService.SanitizeFileToken(_devices.Current!.Model);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = csv ? Loc.T("导出 Monkey 采样数据") : Loc.T("导出 Monkey 监控报告"),
            Filter = csv ? "CSV|*.csv" : Loc.T("文本文件") + "|*.txt",
            InitialDirectory = DefaultExportDirectory(),
            FileName = $"{model}_monkey_{report.StartedAt:yyyyMMdd_HHmmss}.{(csv ? "csv" : "txt")}",
        };
        if (ModalSession.Show(dlg) != true)
        {
            return;
        }

        try
        {
            var text = csv ? MonkeyPerfAnalyzer.FormatCsv(report) : MonkeyPerfAnalyzer.FormatReport(report);
            File.WriteAllText(dlg.FileName, text, new UTF8Encoding(true));
            var path = dlg.FileName;
            Notifier.Current?.Success(Loc.T("已导出：") + Path.GetFileName(path), Loc.T("打开文件夹"), () => ShellReveal.Reveal(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notifier.Current?.Warn(Loc.T("导出失败：") + ex.Message);
        }
    }

    private void KeepMonkeyLog(string title, string log)
    {
        _monkeyLogTitle = title;
        _monkeyLog = log;
        HasMonkeyLog = log.Length > 0;
    }
}
