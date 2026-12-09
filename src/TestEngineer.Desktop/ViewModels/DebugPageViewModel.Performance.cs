using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestEngineer.Adb;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.ViewModels;

/// <summary>堆叠条的一段。<see cref="Series"/> 对应主题里的 Brush.Series.N（0 = 中性色，表示未拆分）。</summary>
public sealed record PerfBarSegment(int Series, double Fraction, string Tip);

/// <summary>图例项。</summary>
public sealed class PerfLegendItem(int series, string label) : LocalizedObservableObject
{
    public int Series { get; } = series;
    public string Label => Loc.T(label);
}

/// <summary>CPU 排行的一行。文字按当前语言即时生成，切换语言后自动刷新。</summary>
public sealed class PerfCpuRowViewModel(int rank, CpuHotspot hotspot, double maxCpu) : LocalizedObservableObject
{
    public int Rank { get; } = rank;
    public string Name => hotspot.Name;
    public string Identity => string.IsNullOrEmpty(hotspot.User) ? $"pid {hotspot.Pid}" : $"pid {hotspot.Pid} · {hotspot.User}";
    public string Metrics => PerformanceAnalyzer.CpuMetrics(hotspot);
    public string MainCategory => Loc.Refresh(hotspot.MainCategory);
    public string Conclusion => hotspot.Conclusion;

    /// <summary>条长 = 平均 CPU 相对第一名；按 dumpsys cpuinfo 的用户态 / 内核态比例分成两段。</summary>
    public IReadOnlyList<PerfBarSegment> Segments
    {
        get
        {
            var total = maxCpu <= 0 ? 0 : Math.Clamp(hotspot.AverageCpuPercent / maxCpu, 0, 1);
            var avg = hotspot.AverageCpuPercent;
            if (hotspot.UserPercent is { } u && hotspot.KernelPercent is { } k && u + k > 0)
            {
                var userShare = u / (u + k);
                return
                [
                    new(1, total * userShare, Loc.F($"用户态 {avg * userShare:F1}%（{userShare:P0}）")),
                    new(2, total * (1 - userShare), Loc.F($"内核态 {avg * (1 - userShare):F1}%（{1 - userShare:P0}）")),
                ];
            }

            return [new(0, total, Loc.F($"平均 {avg:F1}%（未拆分用户态 / 内核态）"))];
        }
    }
}

/// <summary>内存排行的一行。</summary>
public sealed class PerfMemoryRowViewModel(int rank, MemoryHotspot hotspot, long maxPss) : LocalizedObservableObject
{
    public int Rank { get; } = rank;
    public string Name => hotspot.Name;
    public string Identity => $"pid {hotspot.Pid}";
    public string Metrics => PerformanceAnalyzer.MemoryMetrics(hotspot);
    public string Breakdown => hotspot.Breakdown is { } b ? PerformanceAnalyzer.FormatBreakdown(b) : string.Empty;
    public bool HasBreakdown => hotspot.Breakdown is not null;
    public string MainCategory => hotspot.MainShare > 0
        ? $"{hotspot.MainCategory} {hotspot.MainShare:P0}"
        : hotspot.MainCategory;
    public string Conclusion => hotspot.Conclusion;

    /// <summary>条长 = PSS 相对第一名；按固定顺序分成 7 个内存类别，颜色与图例一致。</summary>
    public IReadOnlyList<PerfBarSegment> Segments
    {
        get
        {
            if (maxPss <= 0)
            {
                return [];
            }

            if (hotspot.Breakdown is not { } b)
            {
                return [new(0, Math.Clamp((double)hotspot.PssKb / maxPss, 0, 1), "PSS " + PerformanceAnalyzer.FormatKb(hotspot.PssKb))];
            }

            var pss = Math.Max(1, hotspot.PssKb);
            return PerformanceAnalyzer.Categories(b)
                .Select((c, i) => new PerfBarSegment(
                    i + 1,
                    Math.Clamp((double)c.Kb / maxPss, 0, 1),
                    $"{c.Name} {PerformanceAnalyzer.FormatKb(c.Kb)} ({(double)c.Kb / pss:P0})"))
                .Where(s => s.Fraction > 0)
                .ToList();
        }
    }
}

public sealed partial class DebugPageViewModel
{
    /// <summary>「性能分析」不是指令目录里的分类，选中时右侧显示分析面板。</summary>
    public const string PerformanceCategoryKey = "性能分析";

    private readonly IPerformanceAnalysisService _performance;
    private CancellationTokenSource? _perfCts;

    public bool IsPerformanceCategory => SelectedCategory == PerformanceCategoryKey;

    public IReadOnlyList<int> PerfSampleOptions { get; } = [1, 3, 5, 10, 30];
    public IReadOnlyList<int> PerfIntervalOptions { get; } = [1, 2, 5];
    public IReadOnlyList<int> PerfTopOptions { get; } = [5, 10, 20];

    public ObservableCollection<PerfCpuRowViewModel> PerfCpuRows { get; } = [];
    public ObservableCollection<PerfMemoryRowViewModel> PerfMemoryRows { get; } = [];

    /// <summary>两个排行可分别折叠；状态放在单例 ViewModel 里，切换页面后保持。</summary>
    [ObservableProperty] private bool _isPerfCpuExpanded = true;

    [ObservableProperty] private bool _isPerfMemoryExpanded = true;

    public IReadOnlyList<PerfLegendItem> PerfCpuLegend { get; } =
    [
        new(1, "用户态"),
        new(2, "内核态"),
        new(0, "未拆分"),
    ];

    // 顺序与 PerformanceAnalyzer.Categories 一致，颜色按固定顺序分配。
    public IReadOnlyList<PerfLegendItem> PerfMemoryLegend { get; } =
    [
        new(1, "Java Heap"),
        new(2, "Native Heap"),
        new(3, "Graphics"),
        new(4, "Code"),
        new(5, "Stack"),
        new(6, "Private Other"),
        new(7, "System"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PerfDurationHint))]
    private int _perfSamples = 3;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PerfDurationHint))]
    private int _perfInterval = 1;

    [ObservableProperty] private int _perfTopCount = 10;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartPerformanceAnalysisNow))]
    [NotifyCanExecuteChangedFor(nameof(StartPerformanceAnalysisCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelPerformanceAnalysisCommand))]
    private bool _isPerfRunning;

    /// <summary>参数下拉框在分析中禁用。</summary>
    public bool CanStartPerformanceAnalysisNow => !IsPerfRunning;

    [ObservableProperty] private double _perfProgress;

    [ObservableProperty] private string _perfStatus = Loc.T("采样 CPU（top + dumpsys cpuinfo）与内存（dumpsys meminfo），找出占用高的应用并说明主要原因");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPerfReport))]
    [NotifyPropertyChangedFor(nameof(PerfSummary))]
    [NotifyCanExecuteChangedFor(nameof(CopyPerformanceReportCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportPerformanceReportCommand))]
    private PerformanceReport? _perfReport;

    public bool HasPerfReport => PerfReport is not null;

    public string PerfDurationHint => Loc.F($"CPU 采样约 {PerfSamples * PerfInterval} 秒，另需读取内存详情");

    public string PerfSummary
    {
        get
        {
            if (PerfReport is not { } r)
            {
                return string.Empty;
            }

            var head = Loc.F($"{r.Serial} · {r.CapturedAt:HH:mm:ss} · CPU 采样 {r.Samples} 次 × {r.IntervalSeconds} 秒");
            var summary = PerformanceAnalyzer.SummaryLine(r);
            var text = string.IsNullOrEmpty(summary) ? head : head + Environment.NewLine + summary;
            return r.Warnings.Count == 0 ? text : text + Environment.NewLine + string.Join(Environment.NewLine, r.Warnings.Select(Loc.Refresh));
        }
    }

    private void AddPerformanceCategory()
    {
        // 放在「诊断查询」之后，没有时放最前。
        var index = Categories.ToList().FindIndex(c => NormalizeCat(c.Key) == NormalizeCat("诊断查询"));
        Categories.Insert(index + 1, new DebugCategoryItem(PerformanceCategoryKey, PerformanceCategoryKey));
    }

    private bool CanStartPerformanceAnalysis() => !IsPerfRunning;

    [RelayCommand(CanExecute = nameof(CanStartPerformanceAnalysis))]
    private async Task StartPerformanceAnalysisAsync()
    {
        var serial = _devices.Current?.Serial;
        if (string.IsNullOrWhiteSpace(serial) || _devices.Current?.IsOnline != true)
        {
            PerfStatus = Loc.T("设备已断开");
            Notifier.Current?.Warn(Loc.T("设备已断开，无法分析性能。"));
            return;
        }

        var options = new PerformanceAnalysisOptions(PerfSamples, PerfInterval, PerfTopCount);
        using var cts = new CancellationTokenSource();
        _perfCts = cts;
        IsPerfRunning = true;
        PerfProgress = 0;
        PerfStatus = Loc.T("分析中…");
        // 进度显示在顶部栏，结束后几秒自动消失，不弹窗。
        var task = _tasks.Start(Loc.T("性能分析"), serial, cts, notifyOnSuccess: false, showInHeader: true);
        var progress = new Progress<RunningTaskState>(state =>
        {
            task.Report(state);
            if (!IsPerfRunning)
            {
                return;
            }

            PerfProgress = Math.Clamp((state.Progress ?? 0) * 100, 0, 100);
            if (!string.IsNullOrWhiteSpace(state.Message))
            {
                PerfStatus = state.Message;
            }
        });

        try
        {
            var report = await Task.Run(() => _performance.AnalyzeAsync(serial, options, progress, cts.Token), cts.Token);
            ApplyPerformanceReport(report);
            var done = Loc.F($"性能分析完成 · CPU Top {report.Cpu.Count} · 内存 Top {report.Memory.Count}");
            PerfStatus = done;
            task.Complete(RunningTaskStatus.Succeeded, done);
        }
        catch (OperationCanceledException)
        {
            PerfStatus = Loc.T("已取消");
            task.Complete(RunningTaskStatus.Cancelled, Loc.T("已取消"));
        }
        catch (Exception ex)
        {
            PerfStatus = Loc.T("分析失败：") + ex.Message;
            task.Complete(RunningTaskStatus.Failed, Loc.T("分析失败：") + ex.Message);
        }
        finally
        {
            _perfCts = null;
            IsPerfRunning = false;
            PerfProgress = 0;
        }
    }

    private bool CanCancelPerformanceAnalysis() => IsPerfRunning;

    [RelayCommand(CanExecute = nameof(CanCancelPerformanceAnalysis))]
    private void CancelPerformanceAnalysis()
    {
        try
        {
            _perfCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [RelayCommand(CanExecute = nameof(HasPerfReport))]
    private void CopyPerformanceReport()
    {
        if (PerfReport is null)
        {
            return;
        }

        ShellReveal.Copy(PerformanceAnalyzer.FormatReport(PerfReport));
        Notifier.Current?.Success(Loc.T("分析结果已复制"));
    }

    [RelayCommand(CanExecute = nameof(HasPerfReport))]
    private void ExportPerformanceReport()
    {
        if (PerfReport is not { } report)
        {
            return;
        }

        var model = string.IsNullOrWhiteSpace(_devices.Current?.Model)
            ? "device"
            : DebugCommandService.SanitizeFileToken(_devices.Current!.Model);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("导出性能分析结果"),
            Filter = Loc.T("文本文件") + "|*.txt",
            InitialDirectory = DefaultExportDirectory(),
            FileName = $"{model}_perf_{report.CapturedAt:yyyyMMdd_HHmmss}.txt",
        };
        if (ModalSession.Show(dlg) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dlg.FileName, PerformanceAnalyzer.FormatReport(report), new UTF8Encoding(true));
            var path = dlg.FileName;
            Notifier.Current?.Success(Loc.T("已导出：") + Path.GetFileName(path), Loc.T("打开文件夹"), () => ShellReveal.Reveal(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notifier.Current?.Warn(Loc.T("导出失败：") + ex.Message);
        }
    }

    private void ApplyPerformanceReport(PerformanceReport report)
    {
        PerfCpuRows.Clear();
        var maxCpu = report.Cpu.Count > 0 ? report.Cpu.Max(c => c.AverageCpuPercent) : 0;
        for (var i = 0; i < report.Cpu.Count; i++)
        {
            PerfCpuRows.Add(new PerfCpuRowViewModel(i + 1, report.Cpu[i], maxCpu));
        }

        PerfMemoryRows.Clear();
        var maxPss = report.Memory.Count > 0 ? report.Memory.Max(m => m.PssKb) : 0;
        for (var i = 0; i < report.Memory.Count; i++)
        {
            PerfMemoryRows.Add(new PerfMemoryRowViewModel(i + 1, report.Memory[i], maxPss));
        }

        PerfReport = report;
    }
}
