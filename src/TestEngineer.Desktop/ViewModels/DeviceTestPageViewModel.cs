using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TestEngineer.Adb.DeviceTests.Analyzers;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Desktop.Controls;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.ViewModels;

public sealed partial class DeviceTestChartRow : ObservableObject
{
    public DeviceTestChartRow(string key, string title, string unit, string format, double yMin, double yMax)
    {
        Key = key;
        TitleSource = title;
        Unit = unit;
        ValueFormat = format;
        YMin = yMin;
        YMax = yMax;
    }

    public string Key { get; }
    public string TitleSource { get; }
    public string Title => Loc.T(TitleSource);
    public string Unit { get; }
    public string ValueFormat { get; }
    public double YMin { get; }
    public double YMax { get; }
    public string Legend => string.Join(" · ", Series.Select(s => Loc.T(s.Label)));
    public bool HasLegend => Series.Count > 1;

    [ObservableProperty] private double _xMax = double.NaN;
    [ObservableProperty] private IReadOnlyList<TrendSeries> _series = [];

    partial void OnSeriesChanged(IReadOnlyList<TrendSeries> value) => OnPropertyChanged(nameof(Legend));
}

public sealed record DurationChoice(string Label, int? Minutes);

public sealed partial class AgentChoice : ObservableObject
{
    public AgentChoice(string labelSource, string? module, string planJson)
    {
        LabelSource = labelSource;
        Module = module;
        PlanJson = planJson;
        NeedsScreen = module is not null && AgentWorkload.NeedsScreen(module, planJson);
    }

    public string LabelSource { get; }

    public string? Module { get; }

    public string PlanJson { get; }

    public bool NeedsScreen { get; }

    public string Label => Loc.T(LabelSource);

    [ObservableProperty] private bool _isChecked;

    public void RefreshLabel() => OnPropertyChanged(nameof(Label));
}

public sealed partial class DeviceTestPageViewModel : LocalizedObservableObject
{
    private readonly IDeviceContext _devices;
    private readonly DeviceTestCenter _center;
    private readonly Notifier _notifier;
    private readonly TaskCenter _tasks;

    public DeviceTestPageViewModel(IDeviceContext devices, DeviceTestCenter center, Notifier notifier, TaskCenter tasks)
    {
        _devices = devices;
        _center = center;
        _notifier = notifier;
        _tasks = tasks;
        DurationChoices =
        [
            new(Loc.T("10 分钟"), 10),
            new(Loc.T("30 分钟"), 30),
            new(Loc.T("1 小时"), 60),
            new(Loc.T("2 小时"), 120),
            new(Loc.T("4 小时"), 240),
            new(Loc.T("8 小时"), 480),
            new(Loc.T("12 小时"), 720),
            new(Loc.T("24 小时"), 1440),
            new(Loc.T("自定义"), null),
        ];
        SelectedDuration = DurationChoices[0];
        AgentChoices =
        [
            new("手机端 · 空闲心跳", "idle", "{}"),
            new("手机端 · GPU 离屏", "gpu", """{"offscreen":true,"level":"high"}"""),
            new("手机端 · GPU 屏上", "gpu", """{"offscreen":false,"level":"medium"}"""),
            new("手机端 · 播放提示音", "audio", "{}"),
            new("手机端 · 录音", "record", """{"mode":"long","save":false}"""),
            new("手机端 · 传感器采样", "sensor", """{"mode":"long","rate":"game","save_raw":false}"""),
            new("手机端 · 内存占用", "memory", """{"mode":"app","target_mb":256,"step_mb":32,"step_interval_ms":500}"""),
            new("手机端 · 定位", "gnss", """{"phases":["static"]}"""),
            new("手机端 · Wi-Fi", "wifi", """{"scan":true,"scan_interval_s":30,"latency":true,"latency_interval_s":15,"latency_targets":["1.1.1.1:443"],"throughput":"none"}"""),
            new("手机端 · 蓝牙扫描", "bt", """{"mode":"scan","scan_s":8,"scan_interval_s":20}"""),
            new("手机端 · 录像", "camcorder", """{"segment_s":60,"keep":2,"audio":true,"width":1280,"height":720,"fps":30}"""),
            new("手机端 · 相机连拍", "camera", """{"phases":["stress"],"stress_interval_s":15,"stress_switch":true,"stress_reopen":true}"""),
        ];
        foreach (var choice in AgentChoices)
        {
            choice.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AgentChoice.IsChecked))
                {
                    OnAgentChecked(choice);
                }
            };
        }

        Runs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRuns));
    }

    public bool HasRuns => Runs.Count > 0;

    public ObservableCollection<DeviceTestRunItem> Runs => _center.Runs;
    public ObservableCollection<DeviceTestChartRow> Charts { get; } = [];
    public IReadOnlyList<DurationChoice> DurationChoices { get; }

    public IReadOnlyList<AgentChoice> AgentChoices { get; }

    [ObservableProperty] private DurationChoice? _selectedDuration;
    [ObservableProperty] private string _customMinutes = "10";
    [ObservableProperty] private string _guardTemp = "50";
    [ObservableProperty] private string _guardThermal = "4";
    [ObservableProperty] private string _guardBattery = "5";
    [ObservableProperty] private bool _fixBrightness;
    [ObservableProperty] private string _brightness = "128";
    [ObservableProperty] private string _endBattery = string.Empty;
    [ObservableProperty] private string _intervalSeconds = "5";
    [ObservableProperty] private string _cpuDuty = "100";
    [ObservableProperty] private string _stressPercent = "50";
    [ObservableProperty] private bool _sampleCpu = true;
    [ObservableProperty] private bool _sampleMemory = true;
    [ObservableProperty] private bool _sampleTemperature = true;
    [ObservableProperty] private string _formError = string.Empty;
    [ObservableProperty] private DeviceTestRunItem? _selectedRun;

    public bool IsCustomDuration => SelectedDuration?.Minutes is null;

    public string CpuDutyLabel => Loc.T("CPU 负载比例（10 到 100）");

    public string StressPercentLabel => Loc.T("占用当前可用内存的比例（10 到 95）");

    public string SampleItemsLabel => Loc.T("测试项");

    public string SampleItemsHint => Loc.T("勾选 CPU 会按核数起线程做运算，负载 100 表示一直算。勾选内存会占用可用内存，至少留出 768 MB。温度只记录。温度没勾选时，温度保护不生效。");

    public string SampleCpuText => Loc.T("CPU");

    public string SampleMemoryText => Loc.T("内存");

    public string SampleTemperatureText => Loc.T("温度");

    public string AgentLabel => Loc.T("手机端模块");

    public string AgentHint => Loc.T("手机端模块可以多选，和上面的勾选一起跑。需要界面的一次只能选一个。命令授不了的权限会打开系统页面，请在手机上点允许。Wi-Fi 和蓝牙要先在手机上打开。");

    protected override void OnLanguageChanged()
    {
        foreach (var choice in AgentChoices)
        {
            choice.RefreshLabel();
        }

        base.OnLanguageChanged();
    }

    partial void OnSelectedDurationChanged(DurationChoice? value) => OnPropertyChanged(nameof(IsCustomDuration));

    partial void OnSelectedRunChanged(DeviceTestRunItem? value)
    {
        if (_watched is not null)
        {
            _watched.PropertyChanged -= OnRunChanged;
        }

        _watched = value;
        if (_watched is not null)
        {
            _watched.PropertyChanged += OnRunChanged;
        }

        RebuildCharts();
    }

    private DeviceTestRunItem? _watched;

    private void OnRunChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeviceTestRunItem.Samples))
        {
            RebuildCharts();
        }
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        FormError = string.Empty;
        var device = _devices.Current;
        if (device is null || !device.IsOnline)
        {
            _notifier.Warn(Loc.T("需要一台在线设备才能开始整机测试。"));
            return;
        }

        if (!TryBuildPlan(out var plan, out var error))
        {
            FormError = error ?? string.Empty;
            return;
        }

        if (NeedsConfirm(plan!) && !DangerConfirm.Ask(new DangerRequest(
                Loc.T("开始加压"),
                StressWarning(plan!),
                Serial: device.Serial)))
        {
            return;
        }

        var task = _tasks.Start(Loc.T("部署整机测试"), device.Serial, notifyOnSuccess: false, showInHeader: true);
        try
        {
            var result = await _center.StartAsync(device.Serial, plan!, task, CancellationToken.None).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                task.Complete(RunningTaskStatus.Failed, result.Error);
                _notifier.Warn(result.Error ?? Loc.T("部署失败。"));
                return;
            }

            var dismiss = Loc.T("结束后请在手机上划掉通知，系统没有取消命令。");
            if (result.ScreenTimeoutApplied)
            {
                task.Complete(RunningTaskStatus.Succeeded, Loc.T("已在手机上独立运行，可以拔线。"));
                _notifier.Success(Loc.F($"已在手机上独立运行，可以拔线。{dismiss}"));
            }
            else
            {
                var warning = result.Warning ?? Loc.T("屏幕超时没有改掉，拔线后可能按原来的超时灭屏。");
                task.Complete(RunningTaskStatus.Succeeded, warning);
                _notifier.Warn(Loc.F($"{warning}{dismiss}"));
            }

            SelectedRun = Runs.FirstOrDefault(r => r.RunId == result.Plan?.RunId && r.Serial == device.Serial);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            task.Complete(RunningTaskStatus.Failed, ex.Message);
            _notifier.Warn(ex.Message);
        }
    }

    [RelayCommand]
    private void SelectRun(DeviceTestRunItem? item) => SelectedRun = item;

    [RelayCommand]
    private async Task StopAsync(DeviceTestRunItem? item)
    {
        item ??= SelectedRun;
        if (item is null)
        {
            return;
        }

        if (!item.CanStop)
        {
            _notifier.Warn(string.IsNullOrWhiteSpace(item.StopHint) ? Loc.T("现在不能停止这个测试。") : item.StopHint);
            return;
        }

        var result = await _center.StopAsync(item.Serial, item.RunId, CancellationToken.None).ConfigureAwait(true);
        if (!result.Stopped)
        {
            _notifier.Warn(result.Error ?? Loc.T("停止失败。"));
            return;
        }

        if (!string.IsNullOrWhiteSpace(result.Warning))
        {
            _notifier.Warn(result.Warning);
        }
        else if (result.Forced)
        {
            _notifier.Success(Loc.T("已强制结束。设置读回与原值一致。"));
        }
        else
        {
            _notifier.Success(Loc.T("已请求停止。手机端收尾后会再读回设置。"));
        }
    }

    [RelayCommand]
    private async Task PullAsync(DeviceTestRunItem? item)
    {
        item ??= SelectedRun;
        if (item is null)
        {
            return;
        }

        if (_devices.Devices.All(d => d.Serial != item.Serial || !d.IsOnline))
        {
            _notifier.Warn(Loc.T("设备未连接，无法取回。"));
            return;
        }

        await _center.PullAsync(item.Serial, item.RunId, CancellationToken.None).ConfigureAwait(true);
        _notifier.Success(Loc.T("已取回手机上的采样和状态。"));
        if (SelectedRun?.Key == item.Key)
        {
            RebuildCharts();
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(DeviceTestRunItem? item)
    {
        item ??= SelectedRun;
        if (item is null)
        {
            return;
        }

        if (!DangerConfirm.Ask(new DangerRequest(
                Loc.T("删除"),
                Loc.T("删除手机上的这个测试目录。电脑上已经拉回的报告会保留。"),
                "rm -rf " + item.RunId,
                Serial: item.Serial)))
        {
            return;
        }

        if (item.CanStop)
        {
            await _center.StopAsync(item.Serial, item.RunId, CancellationToken.None).ConfigureAwait(true);
        }

        var error = await _center.DeleteRemoteAsync(item.Serial, item.RunId, CancellationToken.None).ConfigureAwait(true);
        if (error is null)
        {
            _notifier.Success(Loc.T("已删除手机上的测试目录。本地报告还在。"));
        }
        else
        {
            _notifier.Warn(error);
        }
    }

    [RelayCommand]
    private void ExportHtml()
    {
        if (SelectedRun?.ReportPath is not { } path || !File.Exists(path))
        {
            _notifier.Warn(Loc.T("还没有报告。测试结束后会生成。"));
            return;
        }

        var dialog = new SaveFileDialog
        {
            FileName = SelectedRun.RunId + ".html",
            Filter = "HTML|*.html",
            Title = Loc.T("导出 HTML"),
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        File.Copy(path, dialog.FileName, overwrite: true);
        _notifier.Success(Loc.T("报告已导出。"), Loc.T("打开所在位置"), () => ShellReveal.Reveal(dialog.FileName));
    }

    [RelayCommand]
    private void CopySummary()
    {
        if (string.IsNullOrWhiteSpace(SelectedRun?.Summary))
        {
            _notifier.Warn(Loc.T("还没有报告。测试结束后会生成。"));
            return;
        }

        ShellReveal.Copy(SelectedRun.Summary);
        _notifier.Success(Loc.T("摘要已复制"));
    }

    [RelayCommand]
    private void OpenReport()
    {
        if (SelectedRun?.ReportPath is not { } path || !File.Exists(path))
        {
            _notifier.Warn(Loc.T("还没有报告。测试结束后会生成。"));
            return;
        }

        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private bool _agentGuard;

    private void OnAgentChecked(AgentChoice choice)
    {
        if (_agentGuard || !choice.IsChecked || string.IsNullOrEmpty(choice.Module))
        {
            return;
        }

        _agentGuard = true;
        foreach (var other in AgentChoices)
        {
            if (!ReferenceEquals(other, choice) && other.IsChecked && other.Module == choice.Module)
            {
                other.IsChecked = false;
            }
        }

        _agentGuard = false;
    }

    private static bool NeedsConfirm(DeviceTestPlan plan) =>
        plan.StressesCpu || plan.StressesMemory || plan.PhoneModules.Any(agent => AgentWorkload.NeedsConfirm(agent.Module));

    private static string StressWarning(DeviceTestPlan plan)
    {
        var parts = new List<string>();
        if (plan.StressesCpu)
        {
            parts.Add(Loc.T("CPU 压力会让手机持续运算并发热。"));
        }

        if (plan.StressesMemory)
        {
            parts.Add(Loc.T("内存压力会占用手机上的可用内存，系统可能关掉后台应用，未保存的内容会丢失。"));
        }

        if (plan.PhoneModules.Any(agent => AgentWorkload.NeedsConfirm(agent.Module)))
        {
            parts.Add(Loc.T("手机端模块会使用相机、麦克风或继续占用内存，手机可能发热。"));
        }

        return string.Join(" ", parts);
    }

    private bool TryBuildPlan(out DeviceTestPlan? plan, out string? error)
    {
        plan = null;
        error = null;
        var minutes = SelectedDuration?.Minutes;
        if (minutes is null)
        {
            if (!int.TryParse(CustomMinutes, out var custom) || custom < 1 || custom > 72 * 60)
            {
                error = Loc.T("自定义时长要在 1 到 4320 分钟之间。");
                return false;
            }

            minutes = custom;
        }

        if (!int.TryParse(IntervalSeconds, out var interval) || interval < 1 || interval > 60)
        {
            error = Loc.T("采样间隔要在 1 到 60 秒之间。");
            return false;
        }

        if (!double.TryParse(GuardTemp, out var temp) || temp < 30 || temp > 80)
        {
            error = Loc.T("电池温度上限要在 30 到 80 之间。");
            return false;
        }

        if (!int.TryParse(GuardThermal, out var thermal) || thermal < 0 || thermal > 6)
        {
            error = Loc.T("热状态上限要在 0 到 6 之间。");
            return false;
        }

        if (!int.TryParse(GuardBattery, out var battery) || battery < 1 || battery > 100)
        {
            error = Loc.T("电量下限要在 1 到 100 之间。");
            return false;
        }

        int? brightness = null;
        if (FixBrightness)
        {
            if (!int.TryParse(Brightness, out var level) || level < 0 || level > 255)
            {
                error = Loc.T("亮度要在 0 到 255 之间。");
                return false;
            }

            brightness = level;
        }

        int? endBattery = null;
        if (!string.IsNullOrWhiteSpace(EndBattery))
        {
            if (!int.TryParse(EndBattery, out var end) || end < 1 || end > 100)
            {
                error = Loc.T("提前结束电量要在 1 到 100 之间。");
                return false;
            }

            endBattery = end;
        }

        if (!SampleCpu && !SampleMemory && !SampleTemperature)
        {
            error = Loc.T("至少勾选 CPU、内存、温度中的一项。");
            return false;
        }

        int cpuDuty = 100;
        if (SampleCpu)
        {
            if (!int.TryParse(CpuDuty, out cpuDuty) || cpuDuty < CpuStress.MinDuty || cpuDuty > CpuStress.MaxDuty)
            {
                error = Loc.T("CPU 负载比例要在 10 到 100 之间。");
                return false;
            }
        }

        int stressPercent = 50;
        if (SampleMemory)
        {
            if (!int.TryParse(StressPercent, out stressPercent) || stressPercent < MemoryStress.MinPercent || stressPercent > MemoryStress.MaxPercent)
            {
                error = Loc.T("占用比例要在 10 到 95 之间。");
                return false;
            }
        }

        var agents = AgentChoices
            .Where(choice => choice.IsChecked && !string.IsNullOrEmpty(choice.Module))
            .Select(choice => new AgentWorkload(choice.Module!, choice.PlanJson))
            .ToList();
        if (agents.Count(agent => AgentWorkload.NeedsScreen(agent.Module, agent.NormalizedJson)) > 1)
        {
            error = Loc.T("需要界面的手机端模块一次只能选一个。");
            return false;
        }

        plan = DeviceTestPlan.SampleOnly(
            minutes.Value * 60_000L,
            interval,
            new GuardOptions(true, temp, thermal, battery),
            FixBrightness,
            brightness,
            endBattery,
            metrics: new SampleMetrics(SampleCpu, SampleMemory, SampleTemperature),
            stress: SampleMemory ? new MemoryStress(true, stressPercent) : null,
            cpu: SampleCpu ? new CpuStress(true, cpuDuty) : null,
            agent: agents.FirstOrDefault(),
            agents: agents.Count == 0 ? null : agents);
        return true;
    }

    private void RebuildCharts()
    {
        var samples = SelectedRun?.Samples ?? [];
        var built = SampleOnlyAnalyzer.BuildCharts(samples);
        var xMax = built.SelectMany(c => c.Series).SelectMany(s => s.Points).Select(p => p.XSeconds).DefaultIfEmpty(double.NaN).Max();
        if (!built.Select(c => c.Key).SequenceEqual(Charts.Select(c => c.Key)))
        {
            Charts.Clear();
            foreach (var chart in built)
            {
                Charts.Add(new DeviceTestChartRow(chart.Key, chart.Title, chart.Unit, chart.ValueFormat, chart.YMin, chart.YMax));
            }
        }

        for (var i = 0; i < built.Count; i++)
        {
            Charts[i].XMax = xMax;
            Charts[i].Series = built[i].Series.Select(s => new TrendSeries(
                s.Series,
                s.Label,
                s.Points.Select(p => new Point(p.XSeconds, p.Y)).ToList())).ToList();
        }
    }
}
