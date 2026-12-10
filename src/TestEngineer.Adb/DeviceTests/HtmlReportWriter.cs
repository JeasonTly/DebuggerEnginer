using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TestEngineer.Adb.DeviceTests.Analyzers;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests;

/// <summary>单文件 HTML。颜色取自 DESIGN.md，图表是内联 SVG，不引用外部资源。</summary>
public static class HtmlReportWriter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] SeriesColors =
    [
        "#257DE0", "#F47230", "#00B894", "#F2A600", "#EE7FAC", "#008A17", "#6A4CE2",
    ];

    public static string Write(DeviceTestReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <title>
            """);
        sb.Append(H(Loc.T("整机测试报告")));
        sb.Append("""
            </title>
            <style>
            :root {
              --accent: #2F6FED;
              --text: #1A2433;
              --muted: #5B6B7F;
              --border: #C9D3E0;
              --surface: #F7F9FC;
              --bg: #EEF1F6;
              --success: #1F7A4C;
              --warning: #A15C12;
              --danger: #C23B4A;
            }
            body { margin: 0; background: var(--bg); color: var(--text); font: 14px/1.5 "Segoe UI", "Microsoft YaHei UI", sans-serif; }
            .wide { overflow-x: auto; }
            .wide td, .wide th { white-space: nowrap; }
            main { max-width: 960px; margin: 0 auto; padding: 24px 16px 48px; }
            h1 { font-size: 22px; margin: 0 0 8px; }
            h2 { font-size: 16px; margin: 28px 0 8px; }
            p, li { color: var(--text); }
            .note { color: var(--muted); }
            .warn { color: var(--warning); }
            table { width: 100%; border-collapse: collapse; background: var(--surface); }
            th, td { border-bottom: 1px solid var(--border); text-align: left; padding: 6px 8px; vertical-align: top; }
            th { color: var(--muted); font-weight: 600; }
            .chart { background: var(--surface); border: 1px solid var(--border); border-radius: 8px; padding: 8px 8px 4px; margin: 0 0 12px; }
            details { margin: 16px 0 0; }
            details > summary { cursor: pointer; font-size: 16px; font-weight: 600; margin: 0 0 8px; }
            details details > summary { font-size: 15px; }
            .tip { min-height: 1.2em; color: var(--muted); font-size: 12px; }
            svg { width: 100%; height: 180px; display: block; }
            </style>
            </head>
            <body>
            <main>
            <h1>
            """);
        sb.Append(H(Loc.T("整机测试报告")));
        sb.Append("</h1><p class=\"note\">");
        sb.Append(H(report.Note));
        sb.Append("</p><p class=\"note\">");
        sb.Append(H(Loc.T("结束后请在手机上划掉通知，系统没有取消命令。")));
        sb.Append("</p>");
        if (!string.IsNullOrWhiteSpace(report.KeepAwakeNote))
        {
            sb.Append("<p class=\"warn\">");
            sb.Append(H(report.KeepAwakeNote));
            sb.Append("</p>");
        }

        sb.Append("<h2>");
        sb.Append(H(Loc.T("测试信息")));
        sb.Append("</h2><table>");
        Row(sb, "类型", Loc.T(Core.DeviceTests.DeviceTestKinds.TypeLabel(report.Type)));
        Row(sb, "设备", report.Serial);
        Row(sb, "型号", report.Model);
        Row(sb, "系统版本", report.AndroidVersion);
        Row(sb, "指纹", report.Fingerprint);
        Row(sb, "开始时间", report.StartedLocal);
        Row(sb, "结束时间", report.EndedLocal);
        Row(sb, "实际时长", SampleOnlyAnalyzer.FormatClock(report.Elapsed));
        Row(sb, "设定时长", SampleOnlyAnalyzer.FormatClock(report.Duration));
        Row(sb, "采样间隔", report.IntervalSeconds.ToString(Inv) + " s");
        Row(sb, "插电", report.PowerNote);
        Row(sb, "结束原因", report.ExitReason);
        Row(sb, "保护原因", report.GuardReason);
        sb.Append("</table>");
        // 事件放在最前面并默认展开；其余各节可以折叠。
        sb.Append("<details open><summary>");
        sb.Append(H(Loc.T("事件时间线")));
        sb.Append("</summary>");
        if (report.Events.Count == 0)
        {
            sb.Append("<p class=\"note\">");
            sb.Append(H(Loc.T("没有事件。")));
            sb.Append("</p>");
        }
        else
        {
            var hasClock = report.ClockOriginLocal is not null;
            sb.Append("<div class=\"wide\"><table><tr><th>");
            sb.Append(H(Loc.T(hasClock ? "时间" : "开机毫秒")));
            sb.Append("</th><th>");
            sb.Append(H(Loc.T("类型")));
            sb.Append("</th><th>");
            sb.Append(H(Loc.T("详情")));
            sb.Append("</th></tr>");
            foreach (var ev in report.Events)
            {
                sb.Append("<tr><td>").Append(H(report.LocalTime(ev.UptimeMs) ?? ev.UptimeMs.ToString(Inv))).Append("</td><td>")
                    .Append(H(ev.Type)).Append("</td><td>").Append(H(ev.Detail)).Append("</td></tr>");
            }

            sb.Append("</table></div>");
        }

        sb.Append("</details>");
        sb.Append("<details><summary>");
        sb.Append(H(Loc.T("通用采样")));
        sb.Append("</summary><table>");
        foreach (var metric in report.Metrics)
        {
            Row(sb, Loc.T(metric.Label), metric.Value);
        }

        sb.Append("</table></details>");
        AppendPhone(sb, report);
        sb.Append("<h2>");
        sb.Append(H(Loc.T("趋势")));
        sb.Append("</h2>");
        if (report.Charts.Count == 0)
        {
            sb.Append("<p class=\"note\">");
            sb.Append(H(Loc.T("没有采样数据。")));
            sb.Append("</p>");
        }

        var xMax = report.Charts.SelectMany(c => c.Series).SelectMany(s => s.Points).Select(p => p.XSeconds).DefaultIfEmpty(1).Max();
        if (xMax < 1)
        {
            xMax = 1;
        }

        foreach (var chart in report.Charts)
        {
            sb.Append("<section class=\"chart\"><h3>");
            sb.Append(H(Loc.T(chart.Title)));
            if (!string.IsNullOrWhiteSpace(chart.Unit))
            {
                sb.Append(" (").Append(H(chart.Unit)).Append(')');
            }

            sb.Append("</h3><div class=\"tip\"></div>");
            AppendSvg(sb, chart, xMax);
            sb.Append("</section>");
        }

        sb.Append("<h2>");
        sb.Append(H(Loc.T("原始数据")));
        sb.Append("</h2><p class=\"note\">");
        sb.Append(H(Loc.T("采样在同目录的 samples.csv，事件在 events.log。上面的图和采样使用同一条时间轴。")));
        sb.Append("</p></main><script>");
        sb.Append(HoverScript);
        sb.Append("</script></body></html>");
        return sb.ToString();
    }

    private static void AppendPhone(StringBuilder sb, DeviceTestReport report)
    {
        if (report.PhoneSections is not { Count: > 0 })
        {
            return;
        }

        sb.Append("<!-- te-report-phone -->");
        sb.Append("<h2>");
        sb.Append(H(Loc.T("手机端结果")));
        sb.Append("</h2>");
        foreach (var section in report.PhoneSections)
        {
            sb.Append("<details><summary>");
            sb.Append(H(Loc.T(section.Title)));
            sb.Append("</summary>");
            if (section.Metrics.Count > 0)
            {
                sb.Append("<table>");
                foreach (var metric in section.Metrics)
                {
                    Row(sb, metric.Label, metric.Value);
                }

                sb.Append("</table>");
            }

            foreach (var table in section.Tables)
            {
                sb.Append("<h3>");
                sb.Append(H(Loc.T(table.Title)));
                sb.Append("</h3>");
                if (!string.IsNullOrWhiteSpace(table.Note))
                {
                    sb.Append("<p class=\"note\">");
                    sb.Append(H(table.Note));
                    sb.Append("</p>");
                }

                sb.Append("<div class=\"wide\"><table><tr>");
                foreach (var column in table.Columns)
                {
                    sb.Append("<th>").Append(H(Loc.T(column))).Append("</th>");
                }

                sb.Append("</tr>");
                foreach (var row in table.Rows)
                {
                    sb.Append("<tr>");
                    foreach (var cell in row)
                    {
                        sb.Append("<td>").Append(H(cell)).Append("</td>");
                    }

                    sb.Append("</tr>");
                }

                sb.Append("</table></div>");
            }

            sb.Append("</details>");
        }
    }

    private static void AppendSvg(StringBuilder sb, DeviceTestChart chart, double xMax)
    {
        const double width = 640;
        const double height = 180;
        const double left = 48;
        const double top = 12;
        const double right = 12;
        const double bottom = 22;
        var plotW = width - left - right;
        var plotH = height - top - bottom;
        var values = chart.Series.SelectMany(s => s.Points).Select(p => p.Y).ToList();
        var yMin = double.IsNaN(chart.YMin) ? values.Min() : chart.YMin;
        var yMax = double.IsNaN(chart.YMax) ? values.Max() : Math.Max(chart.YMax, values.Max());
        if (yMax - yMin < 1e-9)
        {
            yMax = yMin + 1;
        }

        sb.Append("<svg viewBox=\"0 0 ").Append(width.ToString(Inv)).Append(' ').Append(height.ToString(Inv))
            .Append("\" data-chart=\"1\" data-xmax=\"").Append(xMax.ToString("F3", Inv))
            .Append("\" role=\"img\"><rect data-plot=\"1\" data-left=\"").Append(left.ToString(Inv))
            .Append("\" data-width=\"").Append(plotW.ToString(Inv))
            .Append("\" x=\"0\" y=\"0\" width=\"").Append(width.ToString(Inv)).Append("\" height=\"")
            .Append(height.ToString(Inv)).Append("\" fill=\"#F7F9FC\"></rect>");
        for (var i = 0; i <= 3; i++)
        {
            var y = top + plotH * i / 3.0;
            var value = yMax - (yMax - yMin) * i / 3.0;
            sb.Append("<line x1=\"").Append(left.ToString("F1", Inv)).Append("\" y1=\"").Append(y.ToString("F1", Inv))
                .Append("\" x2=\"").Append((left + plotW).ToString("F1", Inv)).Append("\" y2=\"").Append(y.ToString("F1", Inv))
                .Append("\" stroke=\"#C9D3E0\"></line><text x=\"4\" y=\"").Append((y + 4).ToString("F1", Inv))
                .Append("\" fill=\"#5B6B7F\" font-size=\"10\">").Append(H(value.ToString("F0", Inv))).Append("</text>");
        }

        foreach (var series in chart.Series)
        {
            var color = SeriesColors[(series.Series - 1) % SeriesColors.Length];
            var points = Downsample(series.Points, 400);
            var encoded = JsonSerializer.Serialize(points.Select(p => new[] { Math.Round(p.XSeconds, 3), Math.Round(p.Y, 3) }));
            sb.Append("<polyline fill=\"none\" stroke=\"").Append(color).Append("\" stroke-width=\"2\" data-label=\"")
                .Append(H(Loc.T(series.Label))).Append("\" data-points=\"").Append(H(encoded)).Append("\" points=\"");
            sb.Append(string.Join(' ', points.Select(p =>
                X(p.XSeconds).ToString("F1", Inv) + "," + Y(p.Y).ToString("F1", Inv))));
            sb.Append("\"><title>").Append(H(Loc.T(series.Label))).Append("</title></polyline>");
        }

        sb.Append("</svg>");

        double X(double x) => left + x / xMax * plotW;
        double Y(double y) => top + (yMax - y) / (yMax - yMin) * plotH;
    }

    private static IReadOnlyList<DeviceTestPoint> Downsample(IReadOnlyList<DeviceTestPoint> points, int max)
    {
        if (points.Count <= max)
        {
            return points;
        }

        var list = new List<DeviceTestPoint>(max);
        var step = (points.Count - 1) / (double)(max - 1);
        for (var i = 0; i < max; i++)
        {
            list.Add(points[(int)Math.Round(i * step)]);
        }

        return list;
    }

    private static void Row(StringBuilder sb, string label, string? value)
    {
        sb.Append("<tr><th>").Append(H(Loc.T(label))).Append("</th><td>")
            .Append(H(string.IsNullOrWhiteSpace(value) ? "—" : value)).Append("</td></tr>");
    }

    private static string H(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    private const string HoverScript = """
        (function () {
          function nearest(points, x) {
            var best = points[0], dist = Infinity, i, d;
            for (i = 0; i < points.length; i++) {
              d = Math.abs(points[i][0] - x);
              if (d < dist) { dist = d; best = points[i]; }
            }
            return best;
          }
          var charts = document.querySelectorAll("[data-chart]");
          Array.prototype.forEach.call(charts, function (svg) {
            svg.addEventListener("mousemove", function (ev) {
              var box = svg.getBoundingClientRect();
              var plot = svg.querySelector("[data-plot]");
              var tip = svg.parentNode.querySelector(".tip");
              if (!plot || !tip) return;
              var left = parseFloat(plot.getAttribute("data-left"));
              var width = parseFloat(plot.getAttribute("data-width"));
              var xMax = parseFloat(svg.getAttribute("data-xmax"));
              var x = (ev.clientX - box.left) * (640 / box.width) - left;
              x = x / width * xMax;
              var lines = [];
              var series = svg.querySelectorAll("[data-points]");
              Array.prototype.forEach.call(series, function (node) {
                var pts = JSON.parse(node.getAttribute("data-points"));
                if (!pts.length) return;
                var p = nearest(pts, x);
                lines.push(node.getAttribute("data-label") + " " + p[1]);
              });
              tip.textContent = lines.join("  ");
            });
          });
        })();
        """;
}
