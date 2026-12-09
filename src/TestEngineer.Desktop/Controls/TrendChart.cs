using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace TestEngineer.Desktop.Controls;

/// <summary>折线图的一条线。<see cref="Series"/> 对应主题里的 Brush.Series.N；X 为秒，Y 为数值。</summary>
public sealed record TrendSeries(int Series, string Label, IReadOnlyList<Point> Points);

/// <summary>
/// 轻量折线图：单一 Y 轴、浅色网格、2px 线条；悬停时显示竖线、各线的取值点和数值提示。
/// 数据整体替换 <see cref="Series"/> 即重绘（采样时每次给新列表）。
/// </summary>
public sealed class TrendChart : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series), typeof(IReadOnlyList<TrendSeries>), typeof(TrendChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(TrendChart),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueFormatProperty = DependencyProperty.Register(
        nameof(ValueFormat), typeof(string), typeof(TrendChart),
        new FrameworkPropertyMetadata("F1", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YMinProperty = DependencyProperty.Register(
        nameof(YMin), typeof(double), typeof(TrendChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YMaxProperty = DependencyProperty.Register(
        nameof(YMax), typeof(double), typeof(TrendChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty XMaxProperty = DependencyProperty.Register(
        nameof(XMax), typeof(double), typeof(TrendChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double FontSizeAxis = 10;
    private const double FontSizeTip = 11;
    private Point? _hover;

    public TrendChart()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public IReadOnlyList<TrendSeries>? Series
    {
        get => (IReadOnlyList<TrendSeries>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    public string ValueFormat
    {
        get => (string)GetValue(ValueFormatProperty);
        set => SetValue(ValueFormatProperty, value);
    }

    /// <summary>固定下限；NaN 表示按数据自动。</summary>
    public double YMin
    {
        get => (double)GetValue(YMinProperty);
        set => SetValue(YMinProperty, value);
    }

    /// <summary>固定上限；NaN 表示按数据自动。</summary>
    public double YMax
    {
        get => (double)GetValue(YMaxProperty);
        set => SetValue(YMaxProperty, value);
    }

    /// <summary>时间轴终点（秒）；多张图共用同一值时便于对照。NaN 表示按本图数据。</summary>
    public double XMax
    {
        get => (double)GetValue(XMaxProperty);
        set => SetValue(XMaxProperty, value);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hover = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        // 透明底：整个区域都能接收鼠标，悬停目标比线条本身大得多。
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        var series = (Series ?? []).Where(s => s.Points.Count > 0).ToList();
        if (series.Count == 0 || width < 60 || height < 40)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var textBrush = Find("Brush.Text", Brushes.Black);
        var mutedBrush = Find("Brush.TextSecondary", Brushes.Gray);
        var gridBrush = Find("Brush.Border", Brushes.LightGray);
        var surface = Find("Brush.Surface", Brushes.White);

        var (yLow, yHigh, step) = YRange(series);
        var ticks = new List<double>();
        for (var v = yLow; v <= yHigh + step / 2; v += step)
        {
            ticks.Add(v);
        }

        var labels = ticks.Select(t => Text(FormatTick(t, step), FontSizeAxis, mutedBrush, typeface, dpi)).ToList();
        var left = labels.Max(l => l.Width) + 6;
        const double top = 6, right = 8, bottom = 16;
        var plot = new Rect(left, top, Math.Max(10, width - left - right), Math.Max(10, height - top - bottom));
        var xMax = Math.Max(10, Math.Max(double.IsNaN(XMax) ? 0 : XMax, series.Max(s => s.Points[^1].X)));
        double X(double x) => plot.Left + x / xMax * plot.Width;
        double Y(double y) => plot.Bottom - (y - yLow) / (yHigh - yLow) * plot.Height;

        // 网格与 Y 轴刻度：浅色，不抢数据。
        var gridPen = new Pen(gridBrush, 1) { DashStyle = DashStyles.Solid };
        gridPen.Freeze();
        for (var i = 0; i < ticks.Count; i++)
        {
            var y = Math.Round(Y(ticks[i])) + 0.5;
            dc.PushOpacity(i == 0 ? 1 : 0.6);
            dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            dc.Pop();
            dc.DrawText(labels[i], new Point(left - 6 - labels[i].Width, y - labels[i].Height / 2));
        }

        // X 轴：起点、中点、终点的时间。
        foreach (var (x, align) in new[] { (0d, 0d), (xMax / 2, 0.5), (xMax, 1d) })
        {
            var label = Text(FormatTime(x), FontSizeAxis, mutedBrush, typeface, dpi);
            dc.DrawText(label, new Point(X(x) - label.Width * align, plot.Bottom + 2));
        }

        // 折线：2px、圆角连接；只有一个点时画一个小圆点。
        dc.PushClip(new RectangleGeometry(new Rect(plot.Left - 4, plot.Top - 4, plot.Width + 8, plot.Height + 8)));
        foreach (var s in series)
        {
            var brush = SeriesBrush(s.Series);
            if (s.Points.Count == 1)
            {
                dc.DrawEllipse(brush, null, new Point(X(s.Points[0].X), Y(s.Points[0].Y)), 3, 3);
                continue;
            }

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(X(s.Points[0].X), Y(s.Points[0].Y)), false, false);
                ctx.PolyLineTo(s.Points.Skip(1).Select(p => new Point(X(p.X), Y(p.Y))).ToList(), true, true);
            }

            geometry.Freeze();
            var pen = new Pen(brush, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            dc.DrawGeometry(null, pen, geometry);
        }

        dc.Pop();

        if (_hover is not { } hover || !plot.Contains(new Point(Math.Clamp(hover.X, plot.Left, plot.Right), hover.Y)))
        {
            return;
        }

        // 悬停：取鼠标处最近的采样时间，画竖线、各线的点（带底色描边）和数值提示框。
        var at = Math.Clamp((hover.X - plot.Left) / plot.Width * xMax, 0, xMax);
        var nearest = series.Select(s => Nearest(s.Points, at)).ToList();
        var time = nearest.OrderBy(p => Math.Abs(p.X - at)).First().X;
        var lineX = Math.Round(X(time)) + 0.5;
        var crossPen = new Pen(mutedBrush, 1);
        crossPen.Freeze();
        dc.PushOpacity(0.6);
        dc.DrawLine(crossPen, new Point(lineX, plot.Top), new Point(lineX, plot.Bottom));
        dc.Pop();
        var ring = new Pen(surface, 2);
        ring.Freeze();
        for (var i = 0; i < series.Count; i++)
        {
            dc.DrawEllipse(SeriesBrush(series[i].Series), ring, new Point(X(nearest[i].X), Y(nearest[i].Y)), 4, 4);
        }

        var rows = new List<(Brush? Swatch, FormattedText Text)>
        {
            (null, Text(FormatTime(time), FontSizeTip, mutedBrush, typeface, dpi)),
        };
        for (var i = 0; i < series.Count; i++)
        {
            var value = nearest[i].Y.ToString(ValueFormat, CultureInfo.InvariantCulture);
            var label = series.Count > 1 ? Loc.T(series[i].Label) + "  " : string.Empty;
            rows.Add((SeriesBrush(series[i].Series), Text(label + value + " " + Unit, FontSizeTip, textBrush, typeface, dpi)));
        }

        const double pad = 6, swatch = 8, rowGap = 2;
        var boxWidth = rows.Max(r => r.Text.Width + (r.Swatch is null ? 0 : swatch + 5)) + pad * 2;
        var boxHeight = rows.Sum(r => r.Text.Height + rowGap) - rowGap + pad * 2;
        var boxX = lineX + 10 + boxWidth > width ? lineX - 10 - boxWidth : lineX + 10;
        var boxY = Math.Clamp(hover.Y - boxHeight / 2, 0, Math.Max(0, height - boxHeight));
        var border = new Pen(gridBrush, 1);
        border.Freeze();
        dc.DrawRoundedRectangle(surface, border, new Rect(boxX, boxY, boxWidth, boxHeight), 4, 4);
        var cursor = boxY + pad;
        foreach (var (swatchBrush, text) in rows)
        {
            var textX = boxX + pad;
            if (swatchBrush is not null)
            {
                dc.DrawRoundedRectangle(swatchBrush, null, new Rect(textX, cursor + (text.Height - swatch) / 2, swatch, swatch), 2, 2);
                textX += swatch + 5;
            }

            dc.DrawText(text, new Point(textX, cursor));
            cursor += text.Height + rowGap;
        }
    }

    private (double Low, double High, double Step) YRange(IReadOnlyList<TrendSeries> series)
    {
        var values = series.SelectMany(s => s.Points.Select(p => p.Y)).Where(v => !double.IsNaN(v)).ToList();
        var min = double.IsNaN(YMin) ? values.Min() : YMin;
        var max = double.IsNaN(YMax) ? values.Max() : YMax;
        if (!double.IsNaN(YMax))
        {
            max = Math.Max(max, values.Max());
        }

        if (max - min < 1e-9)
        {
            var pad = Math.Max(1, Math.Abs(max) * 0.1);
            min = double.IsNaN(YMin) ? min - pad : min;
            max += pad;
        }

        var step = NiceStep((max - min) / 3);
        var low = double.IsNaN(YMin) ? Math.Floor(min / step) * step : YMin;
        var high = Math.Ceiling(max / step) * step;
        if (high <= low)
        {
            high = low + step;
        }

        return (low, high, step);
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 0 || double.IsNaN(raw))
        {
            return 1;
        }

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var fraction = raw / magnitude;
        var nice = fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 2.5 ? 2.5 : fraction <= 5 ? 5 : 10;
        return nice * magnitude;
    }

    private static Point Nearest(IReadOnlyList<Point> points, double x)
    {
        var lo = 0;
        var hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].X < x) lo = mid + 1;
            else hi = mid;
        }

        return lo > 0 && Math.Abs(points[lo - 1].X - x) <= Math.Abs(points[lo].X - x) ? points[lo - 1] : points[lo];
    }

    private static string FormatTick(double value, double step) =>
        value.ToString(step >= 1 ? "F0" : step >= 0.1 ? "F1" : "F2", CultureInfo.InvariantCulture);

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? ((int)t.TotalHours).ToString(CultureInfo.InvariantCulture) + t.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
            : t.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    private static FormattedText Text(string text, double size, Brush brush, Typeface typeface, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush, dpi);

    private Brush SeriesBrush(int series) => Find($"Brush.Series.{series}", Brushes.SteelBlue);

    private Brush Find(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;
}
