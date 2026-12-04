using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using TestEngineer.Core.Gnss;

namespace TestEngineer.Desktop.ViewModels;

public sealed partial class NmeaFileRowItem : LocalizedObservableObject
{
    public NmeaFileRowItem(NmeaFileStats stats)
    {
        Stats = stats;
        RelativePath = stats.RelativePath;
        FullPath = stats.Path;
        Verdict = stats.Verdict;
        GgaCount = stats.Counts.TotalGga;
        AnomalyCount = stats.Counts.AnomalyLines;
        FixedPercent = Percent(stats.Counts.Fixed, stats.Counts.TotalGga);
        FloatPercent = Percent(stats.Counts.Float, stats.Counts.TotalGga);
        DgpsPercent = Percent(stats.Counts.Dgps, stats.Counts.TotalGga);
        SinglePercent = Percent(stats.Counts.Single, stats.Counts.TotalGga);
        InvalidPercent = Percent(stats.Counts.Invalid, stats.Counts.TotalGga);
        OtherPercent = Percent(stats.Counts.Other, stats.Counts.TotalGga);

        // 段宽不足时不画数字，避免挤成一团；完整占比见 ToolTip。
        ShowFixedLabel = Share(stats.Counts.Fixed, stats.Counts.TotalGga) >= 0.08;
        ShowFloatLabel = Share(stats.Counts.Float, stats.Counts.TotalGga) >= 0.08;
        ShowDgpsLabel = Share(stats.Counts.Dgps, stats.Counts.TotalGga) >= 0.08;
        ShowSingleLabel = Share(stats.Counts.Single, stats.Counts.TotalGga) >= 0.08;
        ShowInvalidLabel = Share(stats.Counts.Invalid, stats.Counts.TotalGga) >= 0.08;
        ShowOtherLabel = Share(stats.Counts.Other, stats.Counts.TotalGga) >= 0.08;

        FixedStar = Star(stats.Counts.Fixed, stats.Counts.TotalGga);
        FloatStar = Star(stats.Counts.Float, stats.Counts.TotalGga);
        DgpsStar = Star(stats.Counts.Dgps, stats.Counts.TotalGga);
        SingleStar = Star(stats.Counts.Single, stats.Counts.TotalGga);
        InvalidStar = Star(stats.Counts.Invalid, stats.Counts.TotalGga);
        OtherStar = Star(stats.Counts.Other, stats.Counts.TotalGga);

        DistributionDetails = BuildDistributionDetails(stats.Counts);
        AnomalySamples = stats.AnomalySamples;
        IsValid = stats.IsIncludedInAggregate;
        HasAnomalies = stats.Verdict == NmeaFileVerdict.ValidWithAnomalies || stats.Counts.AnomalyLines > 0;
        IsSkipped = !stats.IsIncludedInAggregate;
        HasDgps = stats.Counts.Dgps > 0;
    }

    public NmeaFileStats Stats { get; }

    public string RelativePath { get; }

    public string FullPath { get; }

    public NmeaFileVerdict Verdict { get; }

    public string StatusText => FormatVerdict(Stats);

    public int GgaCount { get; }

    public int AnomalyCount { get; }

    public string FixedPercent { get; }

    public string FloatPercent { get; }

    public string DgpsPercent { get; }

    public string SinglePercent { get; }

    public string InvalidPercent { get; }

    public string OtherPercent { get; }

    public bool ShowFixedLabel { get; }

    public bool ShowFloatLabel { get; }

    public bool ShowDgpsLabel { get; }

    public bool ShowSingleLabel { get; }

    public bool ShowInvalidLabel { get; }

    public bool ShowOtherLabel { get; }

    public GridLength FixedStar { get; }

    public GridLength FloatStar { get; }

    public GridLength DgpsStar { get; }

    public GridLength SingleStar { get; }

    public GridLength InvalidStar { get; }

    public GridLength OtherStar { get; }

    public string DistributionToolTip => string.Join(Environment.NewLine,
        DistributionDetails.Select(d => $"{d.Label}  {d.Count}  ({d.PercentText})"));

    public IReadOnlyList<NmeaDistributionDetail> DistributionDetails { get; }

    public string TimeRangeText => FormatTimeRange(Stats.FirstUtcTime, Stats.LastUtcTime);

    public IReadOnlyList<NmeaAnomalySample> AnomalySamples { get; }

    public bool IsValid { get; }

    public bool HasAnomalies { get; }

    public bool IsSkipped { get; }

    public bool HasDgps { get; }

    public string DisplayName => string.IsNullOrWhiteSpace(RelativePath)
        ? Path.GetFileName(FullPath)
        : RelativePath;

    /// <summary>仅文件名，导出报告用（不含相对目录）。</summary>
    public string FileName => string.IsNullOrWhiteSpace(FullPath)
        ? Path.GetFileName(RelativePath)
        : Path.GetFileName(FullPath);

    private static string Percent(int count, int total) =>
        total <= 0 ? "—" : $"{100.0 * count / total:0.0}%";

    private static double Share(int count, int total) =>
        total <= 0 ? 0 : (double)count / total;

    private static GridLength Star(int count, int total)
    {
        if (total <= 0 || count <= 0)
        {
            return new GridLength(0);
        }

        return new GridLength(count, GridUnitType.Star);
    }

    public static IReadOnlyList<NmeaDistributionDetail> BuildDistributionDetails(NmeaQualityCounts counts)
    {
        if (counts.TotalGga <= 0)
        {
            return [new NmeaDistributionDetail(Loc.T("无 GGA"), 0, "—", "#9AA8BA")];
        }

        return
        [
            new(Loc.T("固定"), counts.Fixed, Percent(counts.Fixed, counts.TotalGga), "#1F7A4C"),
            new(Loc.T("浮点"), counts.Float, Percent(counts.Float, counts.TotalGga), "#2F6FED"),
            new(Loc.T("差分"), counts.Dgps, Percent(counts.Dgps, counts.TotalGga), "#A15C12"),
            new(Loc.T("单点"), counts.Single, Percent(counts.Single, counts.TotalGga), "#C4873A"),
            new(Loc.T("未定位"), counts.Invalid, Percent(counts.Invalid, counts.TotalGga), "#C23B4A"),
            new(Loc.T("其他"), counts.Other, Percent(counts.Other, counts.TotalGga), "#9AA8BA"),
        ];
    }

    private static string FormatVerdict(NmeaFileStats stats) => stats.Verdict switch
    {
        NmeaFileVerdict.Valid => Loc.T("有效"),
        NmeaFileVerdict.ValidWithAnomalies => Loc.F($"有效·含异常({stats.Counts.AnomalyLines})"),
        NmeaFileVerdict.NoGga => Loc.T("跳过·无 GGA"),
        NmeaFileVerdict.NotNmea => Loc.T("跳过·非 NMEA"),
        NmeaFileVerdict.ReadFailed => Loc.T("读取失败"),
        _ => stats.Verdict.ToString(),
    };

    private static string FormatTimeRange(TimeOnly? first, TimeOnly? last)
    {
        if (first is null && last is null)
        {
            return "—";
        }

        var a = first?.ToString("HH:mm:ss") ?? "—";
        var b = last?.ToString("HH:mm:ss") ?? "—";
        return $"{a} – {b} UTC";
    }
}

public sealed class NmeaDistributionDetail : LocalizedObservableObject
{
    public NmeaDistributionDetail(string label, int count, string percentText, string colorHex)
    {
        _label = label;
        Count = count;
        PercentText = percentText;
        var color = (Color)ColorConverter.ConvertFromString(colorHex)!;
        Swatch = new SolidColorBrush(color);
        Swatch.Freeze();
    }

    private readonly string _label;
    public string Label => Loc.Refresh(_label);

    public int Count { get; }

    public string PercentText { get; }

    public Brush Swatch { get; }
}

/// <summary>汇总区横向条分段。</summary>
public sealed class NmeaShareSegment : LocalizedObservableObject
{
    private string _label = "";
    public required string Label { get => Loc.Refresh(_label); init => _label = value; }

    public required string PercentText { get; init; }

    public required GridLength Star { get; init; }

    public required Brush Fill { get; init; }

    public bool HasWidth => Star.GridUnitType == GridUnitType.Star && Star.Value > 0;
}

public enum NmeaFileFilterKind
{
    All,
    Valid,
    Skipped,
    Anomalies,
}

public enum NmeaResultViewMode
{
    Table,
    Chart,
}
