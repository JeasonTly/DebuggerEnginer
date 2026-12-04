using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Gnss;
using TestEngineer.Desktop.Gnss;
using TestEngineer.Desktop.Views;

namespace TestEngineer.Desktop.ViewModels;

public sealed partial class NmeaPageViewModel : LocalizedObservableObject
{
    private readonly INmeaLogAnalyzer _analyzer;
    private readonly IKmlTrackWriter _kmlWriter;
    private readonly List<string> _roots = [];
    private readonly List<NmeaFileRowItem> _allRows = [];
    private CancellationTokenSource? _scanCts;

    public NmeaPageViewModel(INmeaLogAnalyzer analyzer, IKmlTrackWriter kmlWriter)
    {
        _analyzer = analyzer;
        _kmlWriter = kmlWriter;
    }

    public string PageTitle => Loc.T("定位日志");

    public string PageSubtitle => Loc.T("拖入或选择含 NMEA 日志的目录");

    public string EmptyHint => Loc.T("将日志目录或文件拖到此处，或点击下方按钮选择");

    public ObservableCollection<NmeaFileRowItem> FilteredRows { get; } = [];

    public ObservableCollection<NmeaShareSegment> SummaryLegend { get; } = [];

    public ObservableCollection<NmeaAnomalySample> SelectedAnomalies { get; } = [];

    [ObservableProperty] private string? _selectedPath;

    [ObservableProperty] private string _status = Loc.T("等待选择目录");

    [ObservableProperty] private bool _includeSubdirectories = true;

    [ObservableProperty] private bool _includeLogAndNmea;

    [ObservableProperty] private bool _isScanning;

    [ObservableProperty] private double _scanProgress;

    [ObservableProperty] private string _scanProgressText = string.Empty;

    [ObservableProperty] private bool _hasResults;

    [ObservableProperty] private string _summaryGgaText = "GGA —";

    [ObservableProperty] private string _summaryFixRateText = Loc.T("定位率 —");

    [ObservableProperty] private string _summaryFilesText = string.Empty;

    [ObservableProperty] private GridLength _summaryFixedStar = new(0);

    [ObservableProperty] private GridLength _summaryFloatStar = new(0);

    [ObservableProperty] private GridLength _summaryDgpsStar = new(0);

    [ObservableProperty] private GridLength _summarySingleStar = new(0);

    [ObservableProperty] private GridLength _summaryInvalidStar = new(0);

    [ObservableProperty] private GridLength _summaryOtherStar = new(0);

    [ObservableProperty] private bool _showDgpsColumn;

    [ObservableProperty] private NmeaFileFilterKind _filterKind = NmeaFileFilterKind.All;

    [ObservableProperty] private string _nameFilter = string.Empty;

    [ObservableProperty] private NmeaResultViewMode _viewMode = NmeaResultViewMode.Table;

    [ObservableProperty] private NmeaFileRowItem? _selectedRow;

    [ObservableProperty] private string _detailTimeText = Loc.T("起止时间 —");

    [ObservableProperty] private bool _exportKmz;

    [ObservableProperty] private bool _exportAbsoluteAltitude;

    [ObservableProperty] private bool _exportIncludePoints = true;

    [ObservableProperty] private bool _exportColorByFixQuality = true;

    public IReadOnlyList<KmlColorEntry> QualityColorPalette { get; } = KmlColorUiPalette.Entries;

    [ObservableProperty] private KmlColorEntry _qualityColorFixed =
        ResolveQualityPaletteEntry(KmlQualityColors.DefaultFixed, "blue");

    [ObservableProperty] private KmlColorEntry _qualityColorFloat =
        ResolveQualityPaletteEntry(KmlQualityColors.DefaultFloat, "green");

    [ObservableProperty] private KmlColorEntry _qualityColorDgps =
        ResolveQualityPaletteEntry(KmlQualityColors.DefaultDgps, "yellow");

    [ObservableProperty] private KmlColorEntry _qualityColorSingle =
        ResolveQualityPaletteEntry(KmlQualityColors.DefaultSingle, "red");

    [ObservableProperty] private string? _exportOutputDirectory;

    [ObservableProperty] private IReadOnlyList<NmeaDistributionDetail> _summaryDistributionDetails = [];

    [ObservableProperty] private bool _isExporting;

    [ObservableProperty] private bool _isDetailExpanded;

    public bool IsTableView => ViewMode == NmeaResultViewMode.Table;

    public bool IsChartView => ViewMode == NmeaResultViewMode.Chart;

    public bool CanCancelScan => IsScanning;

    public bool CanExport => HasResults && !IsScanning && !IsExporting && _allRows.Any(r => r.IsValid);

    public GridLength DetailColumnWidth => IsDetailExpanded
        ? new GridLength(280)
        : new GridLength(0);

    public string DetailToggleLabel => IsDetailExpanded ? Loc.T("收起详情") : Loc.T("选中详情");

    public string DetailToggleGlyph => IsDetailExpanded ? "◂" : "▸";

    partial void OnViewModeChanged(NmeaResultViewMode value)
    {
        OnPropertyChanged(nameof(IsTableView));
        OnPropertyChanged(nameof(IsChartView));
    }

    partial void OnIsDetailExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(DetailColumnWidth));
        OnPropertyChanged(nameof(DetailToggleLabel));
        OnPropertyChanged(nameof(DetailToggleGlyph));
    }

    [RelayCommand]
    private void ToggleDetail() => IsDetailExpanded = !IsDetailExpanded;

    partial void OnIsScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCancelScan));
        CancelScanCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        ExportKmlCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanExport));
    }

    partial void OnIsExportingChanged(bool value)
    {
        ExportCsvCommand.NotifyCanExecuteChanged();
        ExportKmlCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanExport));
    }

    partial void OnHasResultsChanged(bool value)
    {
        ExportCsvCommand.NotifyCanExecuteChanged();
        ExportKmlCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanExport));
    }

    partial void OnFilterKindChanged(NmeaFileFilterKind value) => ApplyFilter();

    partial void OnNameFilterChanged(string value) => ApplyFilter();

    partial void OnSelectedRowChanged(NmeaFileRowItem? value) => UpdateDetail(value);

    partial void OnIncludeSubdirectoriesChanged(bool value)
    {
        if (_roots.Count > 0 && !IsScanning)
        {
            _ = ScanAsync();
        }
    }

    partial void OnIncludeLogAndNmeaChanged(bool value)
    {
        if (_roots.Count > 0 && !IsScanning)
        {
            _ = ScanAsync();
        }
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("选择定位日志目录") };
        if (!string.IsNullOrWhiteSpace(SelectedPath) && Directory.Exists(SelectedPath))
        {
            dlg.InitialDirectory = SelectedPath;
        }

        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            return;
        }

        SetRoots([dlg.FolderName]);
        _ = ScanAsync();
    }

    [RelayCommand]
    private void Clear()
    {
        CancelScan();
        _roots.Clear();
        SelectedPath = null;
        ClearResults();
        Status = Loc.T("等待选择目录");
    }

    [RelayCommand(CanExecute = nameof(CanCancelScan))]
    private void CancelScan()
    {
        try
        {
            _scanCts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    [RelayCommand]
    private void SetFilterAll() => FilterKind = NmeaFileFilterKind.All;

    [RelayCommand]
    private void SetFilterValid() => FilterKind = NmeaFileFilterKind.Valid;

    [RelayCommand]
    private void SetFilterSkipped() => FilterKind = NmeaFileFilterKind.Skipped;

    [RelayCommand]
    private void SetFilterAnomalies() => FilterKind = NmeaFileFilterKind.Anomalies;

    [RelayCommand]
    private void ShowTable() => ViewMode = NmeaResultViewMode.Table;

    [RelayCommand]
    private void ShowChart() => ViewMode = NmeaResultViewMode.Chart;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportCsvAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = Loc.T("导出分析报告（选择保存位置）"),
            Filter = Loc.T("HTML 报告 (*.html)|*.html|CSV (*.csv)|*.csv"),
            FileName = $"nmea-report-{DateTime.Now:yyyyMMdd-HHmmss}.html",
            AddExtension = true,
            DefaultExt = ".html",
        };
        if (!string.IsNullOrWhiteSpace(ExportOutputDirectory) && Directory.Exists(ExportOutputDirectory))
        {
            dlg.InitialDirectory = ExportOutputDirectory;
        }

        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
        {
            return;
        }

        ExportOutputDirectory = Path.GetDirectoryName(dlg.FileName);

        try
        {
            IsExporting = true;
            var path = dlg.FileName;
            var isHtml = path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                         || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
                         || dlg.FilterIndex == 1;
            if (isHtml && !path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            {
                path = Path.ChangeExtension(path, ".html");
            }

            var rows = _allRows.ToList();
            var summary = SnapshotSummary();
            await Task.Run(() =>
            {
                if (isHtml)
                {
                    WriteHtmlReport(path, rows, summary);
                }
                else
                {
                    WriteCsv(path, rows);
                }
            });

            Status = isHtml ? Loc.F($"已导出报告：{path}") : Loc.F($"已导出 CSV：{path}");
            TryOpenExportedFile(path);
        }
        catch (Exception ex)
        {
            Status = Loc.F($"导出失败：{ex.Message}");
            MessageBox.Show(ex.Message, Loc.T("导出报告"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsExporting = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportKmlAsync()
    {
        var valid = _allRows.Where(r => r.IsValid).ToList();
        if (valid.Count == 0)
        {
            Status = Loc.T("没有可导出的有效文件");
            return;
        }

        // 单文件也打开对话框（预填默认色）；≥2 必须弹窗。
        var colors = PromptTrackColors(valid);
        if (colors is null)
        {
            Status = Loc.T("已取消导出 KML/KMZ");
            return;
        }

        var folderDlg = new OpenFolderDialog
        {
            Title = Loc.T("选择 KML/KMZ 输出目录（取消则写到各源文件旁）"),
        };
        if (!string.IsNullOrWhiteSpace(ExportOutputDirectory) && Directory.Exists(ExportOutputDirectory))
        {
            folderDlg.InitialDirectory = ExportOutputDirectory;
        }

        string? outputDir = null;
        if (folderDlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(folderDlg.FolderName))
        {
            outputDir = folderDlg.FolderName;
            ExportOutputDirectory = outputDir;
        }

        var tracks = valid.Select(r => new KmlTrackRequest
        {
            SourcePath = r.FullPath,
            DisplayName = r.DisplayName,
            KmlColorAabbggrr = colors.TryGetValue(r.FullPath, out var c)
                ? c
                : KmlColorUiPalette.DefaultKmlColor,
        }).ToList();

        var options = new KmlWriteOptions
        {
            OutputDirectory = outputDir,
            Kmz = ExportKmz,
            AbsoluteAltitude = ExportAbsoluteAltitude,
            IncludePointPlacemarks = ExportIncludePoints,
            ColorByFixQuality = ExportColorByFixQuality,
            QualityColors = new KmlQualityColors
            {
                Fixed = QualityColorFixed.KmlAabbggrr,
                Float = QualityColorFloat.KmlAabbggrr,
                Dgps = QualityColorDgps.KmlAabbggrr,
                Single = QualityColorSingle.KmlAabbggrr,
            },
        };

        try
        {
            IsExporting = true;
            Status = Loc.F($"正在导出 {(ExportKmz ? "KMZ" : "KML")}…");
            var written = await _kmlWriter.WriteAsync(tracks, options);
            var where = options.OutputDirectory ?? Loc.T("各源文件旁");
            Status = Loc.F($"已导出 {(ExportKmz ? "KMZ" : "KML")} {written.Count}/{tracks.Count} → {where}");
        }
        catch (OperationCanceledException)
        {
            Status = Loc.T("导出已取消");
        }
        catch (Exception ex)
        {
            Status = Loc.F($"导出失败：{ex.Message}");
            MessageBox.Show(ex.Message, Loc.T("导出 KML/KMZ"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsExporting = false;
        }
    }

    /// <summary>拖放多路径入口（目录或文件）。</summary>
    public void ApplyDroppedPaths(IEnumerable<string> paths)
    {
        var list = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Where(p => Directory.Exists(p) || File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0)
        {
            return;
        }

        SetRoots(list);
        _ = ScanAsync();
    }

    /// <summary>兼容旧单路径调用。</summary>
    public void ApplyDroppedPath(string path) => ApplyDroppedPaths([path]);

    private void SetRoots(IReadOnlyList<string> roots)
    {
        _roots.Clear();
        _roots.AddRange(roots);
        SelectedPath = roots.Count == 1 ? roots[0] : Loc.F($"{roots.Count} 个路径");
    }

    private async Task ScanAsync()
    {
        if (_roots.Count == 0)
        {
            return;
        }

        CancelScan();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        var options = new NmeaScanOptions
        {
            IncludeSubdirectories = IncludeSubdirectories,
            ExtraExtensions = IncludeLogAndNmea ? [".log", ".nmea"] : [],
        };

        IsScanning = true;
        ScanProgress = 0;
        ScanProgressText = Loc.T("正在扫描…");
        Status = Loc.T("正在分析定位日志…");
        ClearResults(keepStatus: true);

        var progress = new Progress<NmeaScanProgress>(p =>
        {
            if (p.FilesDiscovered > 0)
            {
                ScanProgress = 100.0 * p.FilesProcessed / p.FilesDiscovered;
            }

            ScanProgressText = p.FilesDiscovered > 0
                ? $"{p.FilesProcessed}/{p.FilesDiscovered}"
                : Loc.T("发现文件中…");
            if (!string.IsNullOrWhiteSpace(p.CurrentPath))
            {
                Status = Loc.F($"分析中：{Path.GetFileName(p.CurrentPath)}");
            }
        });

        try
        {
            var result = await _analyzer.ScanAsync(_roots, options, progress, ct);
            ApplyScanResult(result);
            Status = Loc.F($"完成：有效 {result.Aggregate.ValidFileCount}/{result.Aggregate.TotalFiles}，GGA {result.Aggregate.Counts.TotalGga}");
        }
        catch (OperationCanceledException)
        {
            Status = Loc.T("已取消扫描");
            ClearResults(keepStatus: true);
        }
        catch (Exception ex)
        {
            Status = Loc.F($"扫描失败：{ex.Message}");
            MessageBox.Show(ex.Message, Loc.T("定位日志"), MessageBoxButton.OK, MessageBoxImage.Error);
            ClearResults(keepStatus: true);
        }
        finally
        {
            IsScanning = false;
            ScanProgressText = string.Empty;
            CancelScanCommand.NotifyCanExecuteChanged();
        }
    }

    private void ApplyScanResult(NmeaScanResult result)
    {
        _allRows.Clear();
        foreach (var file in result.Files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            _allRows.Add(new NmeaFileRowItem(file));
        }

        ShowDgpsColumn = _allRows.Any(r => r.HasDgps) || result.Aggregate.Counts.Dgps > 0;
        UpdateSummary(result.Aggregate);
        HasResults = _allRows.Count > 0;
        ApplyFilter();
    }

    private void UpdateSummary(NmeaStatsAggregate aggregate)
    {
        SummaryLegend.Clear();
        var total = aggregate.Counts.TotalGga;
        SummaryGgaText = $"GGA {total}";
        var fixRate = total <= 0 ? 0 : 100.0 * (total - aggregate.Counts.Invalid) / total;
        SummaryFixRateText = total <= 0 ? Loc.T("定位率 —") : Loc.F($"定位率 {fixRate:0.0}%");
        SummaryFilesText = Loc.F($"有效文件 {aggregate.ValidFileCount} / 共 {aggregate.TotalFiles}");

        SummaryFixedStar = StarOrZero(aggregate.Counts.Fixed, total);
        SummaryFloatStar = StarOrZero(aggregate.Counts.Float, total);
        SummaryDgpsStar = StarOrZero(aggregate.Counts.Dgps, total);
        SummarySingleStar = StarOrZero(aggregate.Counts.Single, total);
        SummaryInvalidStar = StarOrZero(aggregate.Counts.Invalid, total);
        SummaryOtherStar = StarOrZero(aggregate.Counts.Other, total);
        SummaryDistributionDetails = NmeaFileRowItem.BuildDistributionDetails(aggregate.Counts);

        void Legend(string label, int count, string brushKey)
        {
            var pct = total <= 0 ? 0 : 100.0 * count / total;
            SummaryLegend.Add(new NmeaShareSegment
            {
                Label = label,
                PercentText = $"{label} {pct:0.0}%",
                Star = StarOrZero(count, total),
                Fill = ResolveBrush(brushKey),
            });
        }

        Legend(Loc.T("固定"), aggregate.Counts.Fixed, "Brush.Success");
        Legend(Loc.T("浮点"), aggregate.Counts.Float, "Brush.Accent");
        Legend(Loc.T("差分"), aggregate.Counts.Dgps, "Brush.Warning");
        Legend(Loc.T("单点"), aggregate.Counts.Single, "Brush.Warning");
        Legend(Loc.T("未定位"), aggregate.Counts.Invalid, "Brush.Danger");
        Legend(Loc.T("其他"), aggregate.Counts.Other, "Brush.TextSecondary");
    }

    private static KmlColorEntry ResolveQualityPaletteEntry(string kmlAabbggrr, string fallbackName) =>
        KmlColorUiPalette.FindByKml(kmlAabbggrr)
        ?? KmlColorUiPalette.FindByName(fallbackName)
        ?? KmlColorUiPalette.Entries[0];

    private static GridLength StarOrZero(int count, int total) =>
        total > 0 && count > 0 ? new GridLength(count, GridUnitType.Star) : new GridLength(0);

    private static System.Windows.Media.Brush ResolveBrush(string key)
    {
        if (Application.Current?.TryFindResource(key) is System.Windows.Media.Brush brush)
        {
            return brush;
        }

        return System.Windows.Media.Brushes.Gray;
    }

    private void ApplyFilter()
    {
        FilteredRows.Clear();
        IEnumerable<NmeaFileRowItem> q = _allRows;
        q = FilterKind switch
        {
            NmeaFileFilterKind.Valid => q.Where(r => r.IsValid),
            NmeaFileFilterKind.Skipped => q.Where(r => r.IsSkipped),
            NmeaFileFilterKind.Anomalies => q.Where(r => r.HasAnomalies),
            _ => q,
        };

        if (!string.IsNullOrWhiteSpace(NameFilter))
        {
            var key = NameFilter.Trim();
            q = q.Where(r =>
                r.RelativePath.Contains(key, StringComparison.OrdinalIgnoreCase)
                || r.FullPath.Contains(key, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var row in q)
        {
            FilteredRows.Add(row);
        }

        if (SelectedRow is not null && !FilteredRows.Contains(SelectedRow))
        {
            SelectedRow = FilteredRows.FirstOrDefault();
        }
        else if (SelectedRow is null)
        {
            SelectedRow = FilteredRows.FirstOrDefault();
        }
    }

    private void UpdateDetail(NmeaFileRowItem? row)
    {
        SelectedAnomalies.Clear();
        if (row is null)
        {
            DetailTimeText = Loc.T("起止时间 —");
            return;
        }

        DetailTimeText = Loc.F($"起止时间 {row.TimeRangeText}");
        foreach (var sample in row.AnomalySamples)
        {
            SelectedAnomalies.Add(sample);
        }
    }

    private void ClearResults(bool keepStatus = false)
    {
        _allRows.Clear();
        FilteredRows.Clear();
        SummaryLegend.Clear();
        SelectedAnomalies.Clear();
        SelectedRow = null;
        HasResults = false;
        IsDetailExpanded = false;
        ShowDgpsColumn = false;
        SummaryGgaText = "GGA —";
        SummaryFixRateText = Loc.T("定位率 —");
        SummaryFilesText = string.Empty;
        SummaryFixedStar = new GridLength(0);
        SummaryFloatStar = new GridLength(0);
        SummaryDgpsStar = new GridLength(0);
        SummarySingleStar = new GridLength(0);
        SummaryInvalidStar = new GridLength(0);
        SummaryOtherStar = new GridLength(0);
        SummaryDistributionDetails = [];
        DetailTimeText = Loc.T("起止时间 —");
        if (!keepStatus)
        {
            Status = Loc.T("等待选择目录");
        }
    }

    private static IReadOnlyDictionary<string, string>? PromptTrackColors(IReadOnlyList<NmeaFileRowItem> valid)
    {
        var files = valid.Select(r => (r.FullPath, r.DisplayName));
        var vm = new NmeaColorPickerViewModel(files);
        var window = new NmeaColorPickerWindow(vm)
        {
            Owner = Application.Current.MainWindow,
        };
        return window.ShowDialog() == true ? vm.BuildResult() : null;
    }

    private NmeaExportSummary SnapshotSummary() => new()
    {
        Source = SelectedPath ?? (_roots.Count == 0 ? "—" : string.Join("; ", _roots)),
        GeneratedAt = DateTime.Now,
        GgaText = SummaryGgaText,
        FixRateText = SummaryFixRateText,
        FilesText = SummaryFilesText,
        FixedStar = SummaryFixedStar.Value,
        FloatStar = SummaryFloatStar.Value,
        DgpsStar = SummaryDgpsStar.Value,
        SingleStar = SummarySingleStar.Value,
        InvalidStar = SummaryInvalidStar.Value,
        OtherStar = SummaryOtherStar.Value,
        Legend = SummaryLegend
            .Select(x => (x.Label, x.PercentText))
            .ToList(),
    };

    private static void WriteCsv(string path, IReadOnlyList<NmeaFileRowItem> rows)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        writer.WriteLine(string.Join(",", new[]
        {
            Loc.T("文件名"), Loc.T("状态"), "GGA", Loc.T("固定%"), Loc.T("浮点%"), Loc.T("差分%"), Loc.T("单点%"), Loc.T("未定位%"), Loc.T("其他%"), Loc.T("异常行数"),
        }.Select(CsvEscape)));

        foreach (var row in rows.OrderBy(r => r.FileName, StringComparer.OrdinalIgnoreCase))
        {
            writer.WriteLine(string.Join(",", new[]
            {
                row.FileName,
                row.StatusText,
                row.GgaCount.ToString(CultureInfo.InvariantCulture),
                row.FixedPercent,
                row.FloatPercent,
                row.DgpsPercent,
                row.SinglePercent,
                row.InvalidPercent,
                row.OtherPercent,
                row.AnomalyCount.ToString(CultureInfo.InvariantCulture),
            }.Select(CsvEscape)));
        }
    }

    private static void WriteHtmlReport(
        string path,
        IReadOnlyList<NmeaFileRowItem> rows,
        NmeaExportSummary summary)
    {
        var ordered = rows
            .OrderBy(r => r.IsSkipped)
            .ThenBy(r => r.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder(capacity: 40 * 1024);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine($"<html lang=\"{Loc.Language}\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\" />");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine(Loc.T("<title>NMEA 定位日志分析报告</title>"));
        sb.AppendLine("<style>");
        sb.AppendLine("""
            :root {
              --bg: #EEF1F6; --surface: #FFFFFF; --text: #1A2433; --muted: #5B6B7F;
              --border: #C9D3E0; --fixed: #1F7A4C; --float: #2F6FED; --dgps: #A15C12;
              --single: #C4873A; --invalid: #C23B4A; --other: #9AA8BA;
            }
            * { box-sizing: border-box; }
            body {
              margin: 0; padding: 28px 20px 48px;
              font-family: "Segoe UI", "Microsoft YaHei UI", sans-serif;
              background: var(--bg); color: var(--text); line-height: 1.45;
            }
            body.mode-pie { padding: 16px 20px 36px; }
            .wrap { max-width: 1080px; margin: 0 auto; }
            body.mode-pie .wrap {
              max-width: none; width: 100%; margin: 0; box-sizing: border-box;
            }
            h1 { font-size: 22px; font-weight: 600; margin: 0 0 6px; }
            .head { display: flex; flex-wrap: wrap; align-items: flex-start; justify-content: space-between; gap: 12px; margin-bottom: 14px; }
            .meta { color: var(--muted); font-size: 12px; margin: 0; word-break: break-all; }
            .toggle {
              display: inline-flex; border: 1px solid var(--border); border-radius: 8px;
              overflow: hidden; background: var(--surface); flex-shrink: 0;
            }
            .toggle button {
              border: 0; background: transparent; padding: 7px 14px; font-size: 12px;
              color: var(--muted); cursor: pointer; font-family: inherit;
            }
            .toggle button + button { border-left: 1px solid var(--border); }
            .toggle button.active { background: #1A2433; color: #fff; font-weight: 600; }
            .card {
              background: var(--surface); border: 1px solid var(--border);
              border-radius: 8px; padding: 16px 18px; margin-bottom: 16px;
            }
            .kpis { display: flex; flex-wrap: wrap; gap: 10px 18px; margin-bottom: 12px; }
            .kpi { min-width: 120px; }
            .kpi .v { font-size: 18px; font-weight: 600; }
            .kpi .l { font-size: 12px; color: var(--muted); }
            .legend { display: flex; flex-wrap: wrap; gap: 10px 14px; margin-top: 10px; font-size: 12px; color: var(--muted); }
            .legend.stack { flex-direction: column; gap: 8px; margin-top: 0; }
            .swatch { width: 10px; height: 10px; border-radius: 2px; display: inline-block; margin-right: 6px; vertical-align: middle; }
            .bar {
              display: flex; height: 28px; border-radius: 6px; overflow: hidden;
              border: 1px solid var(--border); background: #F7F9FC; width: 100%;
            }
            .seg {
              display: flex; align-items: center; justify-content: center;
              color: #fff; font-size: 11px; font-weight: 600; min-width: 0;
              white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
            }
            .seg.fixed { background: var(--fixed); }
            .seg.float { background: var(--float); }
            .seg.dgps { background: var(--dgps); }
            .seg.single { background: var(--single); }
            .seg.invalid { background: var(--invalid); }
            .seg.other { background: var(--other); }
            .pie {
              border-radius: 50%; border: 1px solid var(--border);
              flex-shrink: 0; background: #F7F9FC;
            }
            .pie.summary { width: 168px; height: 168px; }
            body.mode-pie .pie.summary { width: min(220px, 28vw); height: min(220px, 28vw); }
            .pie.card { width: 112px; height: 112px; }
            .pie.row { width: 52px; height: 52px; }
            .summary-pie-layout {
              display: none; align-items: center; gap: 36px; flex-wrap: wrap;
            }
            .summary-bar-layout { display: block; }
            .view-bar { display: block; width: 100%; }
            .view-pie { display: none; }
            body.mode-pie .view-bar { display: none; }
            body.mode-pie .view-pie { display: block; }
            body.mode-pie .summary-pie-layout { display: flex; }
            body.mode-pie .summary-bar-layout { display: none; }
            .mini-legend {
              display: flex; flex-direction: column; gap: 4px;
              font-size: 12px; color: var(--muted); line-height: 1.35;
            }
            .mini-legend > span { white-space: nowrap; }
            table { width: 100%; border-collapse: collapse; table-layout: fixed; }
            th, td {
              padding: 10px 8px; border-bottom: 1px solid var(--border);
              font-size: 12px; text-align: left; vertical-align: middle;
            }
            th { color: var(--muted); font-weight: 600; background: #F7F9FC; position: sticky; top: 0; }
            td.name { font-family: Consolas, "Cascadia Mono", monospace; width: 28%; word-break: break-all; }
            td.status { width: 14%; }
            td.num { width: 7%; font-variant-numeric: tabular-nums; }
            td.dist { width: 44%; }
            td.anom { width: 7%; font-variant-numeric: tabular-nums; }
            body.mode-pie td.name { width: 36%; }
            body.mode-pie td.status { width: 16%; }
            body.mode-pie td.num { width: 8%; }
            body.mode-pie td.dist { width: 32%; }
            body.mode-pie td.anom { width: 8%; }
            .dist-cell { display: flex; align-items: center; gap: 12px; min-height: 28px; }
            .dist-cell .mini-legend { display: none; }
            body.mode-pie .dist-cell .mini-legend { display: flex; }
            body.mode-pie .dist-cell { min-height: 56px; }
            .row-bar { height: 22px; }
            .skip { color: var(--muted); }
            .file-cards { display: none; }
            body.mode-pie .table-wrap { display: none; }
            body.mode-pie .file-cards {
              display: grid;
              grid-template-columns: repeat(auto-fill, minmax(340px, 1fr));
              gap: 16px;
              width: 100%;
            }
            .file-card {
              border: 1px solid var(--border); border-radius: 10px; padding: 16px 18px;
              background: var(--surface); display: flex; gap: 16px; align-items: flex-start;
              min-height: 140px;
            }
            .file-card.skip { opacity: .72; }
            .file-card .info { min-width: 0; flex: 1; }
            .file-card .fn {
              font-family: Consolas, "Cascadia Mono", monospace; font-size: 13px;
              word-break: break-all; font-weight: 600; margin-bottom: 6px;
            }
            .file-card .sub { font-size: 12px; color: var(--muted); margin-bottom: 10px; }
            .file-card .mini-legend { margin-top: 2px; }
            @media print {
              body { background: #fff; padding: 0; }
              .card { break-inside: avoid; box-shadow: none; }
              .toggle { display: none; }
            }
            """);
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body class=\"mode-bar\">");
        sb.AppendLine("<div class=\"wrap\">");
        sb.AppendLine("<div class=\"head\">");
        sb.AppendLine("<div>");
        sb.AppendLine(Loc.T("<h1>NMEA 定位日志分析报告</h1>"));
        sb.AppendLine(Loc.F($"<p class=\"meta\">生成时间 {Html(summary.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss"))} · 来源 {Html(summary.Source)}</p>"));
        sb.AppendLine("</div>");
        sb.AppendLine(Loc.T("""
            <div class="toggle" role="group" aria-label="图表类型">
              <button type="button" data-mode="bar" class="active">柱状图</button>
              <button type="button" data-mode="pie">饼状图</button>
            </div>
            """));
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"card\">");
        sb.AppendLine("<div class=\"kpis\">");
        sb.AppendLine(Loc.F($"<div class=\"kpi\"><div class=\"v\">{Html(summary.GgaText)}</div><div class=\"l\">合法 GGA</div></div>"));
        sb.AppendLine(Loc.F($"<div class=\"kpi\"><div class=\"v\">{Html(summary.FixRateText)}</div><div class=\"l\">定位率</div></div>"));
        sb.AppendLine(Loc.F($"<div class=\"kpi\"><div class=\"v\">{Html(summary.FilesText)}</div><div class=\"l\">文件</div></div>"));
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"summary-bar-layout\">");
        AppendHtmlBar(sb, "bar", summary.FixedStar, summary.FloatStar, summary.DgpsStar,
            summary.SingleStar, summary.InvalidStar, summary.OtherStar,
            LabelFromLegend(summary.Legend, Loc.T("固定")),
            LabelFromLegend(summary.Legend, Loc.T("浮点")),
            LabelFromLegend(summary.Legend, Loc.T("差分")),
            LabelFromLegend(summary.Legend, Loc.T("单点")),
            LabelFromLegend(summary.Legend, Loc.T("未定位")),
            LabelFromLegend(summary.Legend, Loc.T("其他")));
        AppendHtmlLegend(sb, summary.Legend, stack: false);
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"summary-pie-layout\">");
        AppendHtmlPie(
            sb,
            "pie summary",
            summary.FixedStar,
            summary.FloatStar,
            summary.DgpsStar,
            summary.SingleStar,
            summary.InvalidStar,
            summary.OtherStar);
        AppendHtmlLegend(sb, summary.Legend, stack: true);
        sb.AppendLine("</div>");
        sb.AppendLine("</div>");

        // 柱状：表格；饼状：卡片网格
        sb.AppendLine("<div class=\"card table-wrap\" style=\"padding:0; overflow:auto;\">");
        sb.AppendLine("<table><thead><tr>");
        sb.AppendLine(Loc.T("<th>文件名</th><th>状态</th><th>GGA</th><th>分布</th><th>异常</th>"));
        sb.AppendLine("</tr></thead><tbody>");
        foreach (var row in ordered)
        {
            var rowClass = row.IsSkipped ? " class=\"skip\"" : string.Empty;
            sb.AppendLine($"<tr{rowClass}>");
            sb.AppendLine($"<td class=\"name\">{Html(row.FileName)}</td>");
            sb.AppendLine($"<td class=\"status\">{Html(row.StatusText)}</td>");
            sb.AppendLine($"<td class=\"num\">{row.GgaCount.ToString(CultureInfo.InvariantCulture)}</td>");
            sb.Append("<td class=\"dist\"><div class=\"dist-cell\">");
            if (row.GgaCount > 0)
            {
                sb.Append("<div class=\"view-bar\" style=\"width:100%\">");
                AppendHtmlBar(
                    sb,
                    "bar row-bar",
                    row.Stats.Counts.Fixed,
                    row.Stats.Counts.Float,
                    row.Stats.Counts.Dgps,
                    row.Stats.Counts.Single,
                    row.Stats.Counts.Invalid,
                    row.Stats.Counts.Other,
                    row.FixedPercent,
                    row.FloatPercent,
                    row.DgpsPercent,
                    row.SinglePercent,
                    row.InvalidPercent,
                    row.OtherPercent);
                sb.Append("</div>");
                AppendHtmlPie(
                    sb,
                    "pie row view-pie",
                    row.Stats.Counts.Fixed,
                    row.Stats.Counts.Float,
                    row.Stats.Counts.Dgps,
                    row.Stats.Counts.Single,
                    row.Stats.Counts.Invalid,
                    row.Stats.Counts.Other);
                AppendHtmlMiniLegend(sb, row);
            }
            else
            {
                sb.Append("<span class=\"skip\">—</span>");
            }

            sb.AppendLine("</div></td>");
            sb.AppendLine($"<td class=\"anom\">{row.AnomalyCount.ToString(CultureInfo.InvariantCulture)}</td>");
            sb.AppendLine("</tr>");
        }

        sb.AppendLine("</tbody></table></div>");

        sb.AppendLine("<div class=\"file-cards\">");
        foreach (var row in ordered)
        {
            var skipClass = row.IsSkipped ? " skip" : string.Empty;
            sb.AppendLine($"<div class=\"file-card{skipClass}\">");
            if (row.GgaCount > 0)
            {
                AppendHtmlPie(
                    sb,
                    "pie card",
                    row.Stats.Counts.Fixed,
                    row.Stats.Counts.Float,
                    row.Stats.Counts.Dgps,
                    row.Stats.Counts.Single,
                    row.Stats.Counts.Invalid,
                    row.Stats.Counts.Other);
            }
            else
            {
                sb.Append("<div class=\"pie card\" style=\"background:#EEF1F6\"></div>");
            }

            sb.AppendLine("<div class=\"info\">");
            sb.AppendLine($"<div class=\"fn\">{Html(row.FileName)}</div>");
            sb.AppendLine(Loc.F($"<div class=\"sub\">{Html(row.StatusText)} · GGA {row.GgaCount} · 异常 {row.AnomalyCount}</div>"));
            if (row.GgaCount > 0)
            {
                AppendHtmlMiniLegend(sb, row);
            }

            sb.AppendLine("</div></div>");
        }

        sb.AppendLine("</div>");

        sb.AppendLine(Loc.T("<div class=\"meta\">绿=固定 · 蓝=浮点 · 棕=差分 · 浅棕=单点 · 红=未定位。可用右上角切换柱状图 / 饼状图。报告由 TestEngineer 生成。</div>"));
        sb.AppendLine("</div>");
        sb.AppendLine("""
            <script>
            (function () {
              var buttons = document.querySelectorAll('.toggle button');
              function setMode(mode) {
                document.body.classList.toggle('mode-bar', mode === 'bar');
                document.body.classList.toggle('mode-pie', mode === 'pie');
                buttons.forEach(function (btn) {
                  btn.classList.toggle('active', btn.getAttribute('data-mode') === mode);
                });
              }
              buttons.forEach(function (btn) {
                btn.addEventListener('click', function () {
                  setMode(btn.getAttribute('data-mode') || 'bar');
                });
              });
            })();
            </script>
            """);
        sb.AppendLine("</body></html>");

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void AppendHtmlLegend(
        StringBuilder sb,
        IReadOnlyList<(string Label, string PercentText)> legend,
        bool stack)
    {
        sb.AppendLine(stack ? "<div class=\"legend stack\">" : "<div class=\"legend\">");
        foreach (var (label, percent) in legend)
        {
            var color = label switch
            {
                "固定" => "var(--fixed)",
                "浮点" => "var(--float)",
                "差分" => "var(--dgps)",
                "单点" => "var(--single)",
                "未定位" => "var(--invalid)",
                _ => "var(--other)",
            };
            sb.AppendLine($"<span><span class=\"swatch\" style=\"background:{color}\"></span>{Html(percent)}</span>");
        }

        sb.AppendLine("</div>");
    }

    private static void AppendHtmlMiniLegend(StringBuilder sb, NmeaFileRowItem row)
    {
        sb.Append("<div class=\"mini-legend\">");
        AppendMiniLegendLine(sb, Loc.T("固定"), row.FixedPercent, row.Stats.Counts.Fixed);
        AppendMiniLegendLine(sb, Loc.T("浮点"), row.FloatPercent, row.Stats.Counts.Float);
        AppendMiniLegendLine(sb, Loc.T("差分"), row.DgpsPercent, row.Stats.Counts.Dgps);
        AppendMiniLegendLine(sb, Loc.T("单点"), row.SinglePercent, row.Stats.Counts.Single);
        AppendMiniLegendLine(sb, Loc.T("未定位"), row.InvalidPercent, row.Stats.Counts.Invalid);
        AppendMiniLegendLine(sb, Loc.T("其他"), row.OtherPercent, row.Stats.Counts.Other);
        sb.Append("</div>");
    }

    private static void AppendMiniLegendLine(StringBuilder sb, string label, string percent, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var color = label switch
        {
            "固定" => "var(--fixed)",
            "浮点" => "var(--float)",
            "差分" => "var(--dgps)",
            "单点" => "var(--single)",
            "未定位" => "var(--invalid)",
            _ => "var(--other)",
        };
        sb.Append(
            $"<span><span class=\"swatch\" style=\"background:{color}\"></span>{Html(label)}&nbsp;&nbsp;{Html(percent)}</span>");
    }

    private static void AppendHtmlPie(
        StringBuilder sb,
        string cssClass,
        double fixedW,
        double floatW,
        double dgpsW,
        double singleW,
        double invalidW,
        double otherW)
    {
        var total = fixedW + floatW + dgpsW + singleW + invalidW + otherW;
        if (total <= 0)
        {
            sb.Append(Loc.F($"<div class=\"{cssClass}\" title=\"无数据\"></div>"));
            return;
        }

        var stops = new List<string>(6);
        var cursor = 0.0;
        void AddStop(string colorVar, double weight)
        {
            if (weight <= 0)
            {
                return;
            }

            var start = cursor;
            cursor += 100.0 * weight / total;
            stops.Add(
                $"{colorVar} {start.ToString("0.###", CultureInfo.InvariantCulture)}% {cursor.ToString("0.###", CultureInfo.InvariantCulture)}%");
        }

        AddStop("var(--fixed)", fixedW);
        AddStop("var(--float)", floatW);
        AddStop("var(--dgps)", dgpsW);
        AddStop("var(--single)", singleW);
        AddStop("var(--invalid)", invalidW);
        AddStop("var(--other)", otherW);

        var gradient = string.Join(", ", stops);
        sb.Append(
            Loc.F($"<div class=\"{cssClass}\" style=\"background:conic-gradient({gradient})\" title=\"分布饼图\"></div>"));
    }

    private static string? LabelFromLegend(IReadOnlyList<(string Label, string PercentText)> legend, string key)
    {
        foreach (var (label, percent) in legend)
        {
            if (label.StartsWith(key, StringComparison.Ordinal))
            {
                // "固定 48.8%" → 取百分比部分画在条上
                var idx = percent.LastIndexOf(' ');
                return idx >= 0 && idx + 1 < percent.Length ? percent[(idx + 1)..] : percent;
            }
        }

        return null;
    }

    private static void AppendHtmlBar(
        StringBuilder sb,
        string cssClass,
        double fixedW,
        double floatW,
        double dgpsW,
        double singleW,
        double invalidW,
        double otherW,
        string? fixedLabel,
        string? floatLabel,
        string? dgpsLabel,
        string? singleLabel,
        string? invalidLabel,
        string? otherLabel)
    {
        var total = fixedW + floatW + dgpsW + singleW + invalidW + otherW;
        sb.Append($"<div class=\"{cssClass}\">");
        AppendSeg(sb, "fixed", fixedW, total, fixedLabel);
        AppendSeg(sb, "float", floatW, total, floatLabel);
        AppendSeg(sb, "dgps", dgpsW, total, dgpsLabel);
        AppendSeg(sb, "single", singleW, total, singleLabel);
        AppendSeg(sb, "invalid", invalidW, total, invalidLabel);
        AppendSeg(sb, "other", otherW, total, otherLabel);
        sb.Append("</div>");
    }

    private static void AppendSeg(StringBuilder sb, string kind, double weight, double total, string? label)
    {
        if (total <= 0 || weight <= 0)
        {
            return;
        }

        var pct = 100.0 * weight / total;
        var text = pct >= 8 && !string.IsNullOrWhiteSpace(label) ? Html(label!) : string.Empty;
        var title = string.IsNullOrWhiteSpace(label) ? $"{pct:0.0}%" : label;
        sb.Append(CultureInfo.InvariantCulture,
            $"<div class=\"seg {kind}\" style=\"flex:{weight.ToString("0.###", CultureInfo.InvariantCulture)} 1 0\" title=\"{Html(title!)}\">{text}</div>");
    }

    private static void TryOpenExportedFile(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch
        {
            // 打开失败不阻断导出成功提示
        }
    }

    private static string Html(string value) =>
        System.Net.WebUtility.HtmlEncode(value);

    private static string CsvEscape(string? value)
    {
        value ??= string.Empty;
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }

    private sealed class NmeaExportSummary
    {
        public string Source { get; init; } = string.Empty;

        public DateTime GeneratedAt { get; init; }

        public string GgaText { get; init; } = string.Empty;

        public string FixRateText { get; init; } = string.Empty;

        public string FilesText { get; init; } = string.Empty;

        public double FixedStar { get; init; }

        public double FloatStar { get; init; }

        public double DgpsStar { get; init; }

        public double SingleStar { get; init; }

        public double InvalidStar { get; init; }

        public double OtherStar { get; init; }

        public IReadOnlyList<(string Label, string PercentText)> Legend { get; init; } = [];
    }
}
