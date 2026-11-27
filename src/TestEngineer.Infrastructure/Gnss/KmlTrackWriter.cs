using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Gnss;

namespace TestEngineer.Infrastructure.Gnss;

public sealed class KmlTrackWriter : IKmlTrackWriter
{
    private static readonly Dictionary<int, string> QualityLabels = new()
    {
        [0] = "无效",
        [1] = "GPS",
        [2] = "DGPS",
        [3] = "PPS",
        [4] = "RTK固定",
        [5] = "RTK浮动",
        [6] = "推算",
        [7] = "手动",
        [8] = "模拟",
    };

    private static readonly string[] OverviewBuckets =
        ["固定解", "浮点解", "差分", "单点", "未定位", "其他"];

    public async Task<IReadOnlyList<string>> WriteAsync(
        IEnumerable<KmlTrackRequest> tracks,
        KmlWriteOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(options);

        if (options.OutputDirectory is { } outDir)
        {
            Directory.CreateDirectory(outDir);
        }

        var written = new List<string>();
        foreach (var track in tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = await WriteOneAsync(track, options, cancellationToken).ConfigureAwait(false);
            if (path is not null)
            {
                written.Add(path);
            }
        }

        return written;
    }

    private static async Task<string?> WriteOneAsync(
        KmlTrackRequest track,
        KmlWriteOptions options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(track.SourcePath) || !File.Exists(track.SourcePath))
        {
            return null;
        }

        var points = await Task.Run(
                () => NmeaTrackReader.ReadTrackPoints(track.SourcePath),
                cancellationToken)
            .ConfigureAwait(false);

        if (points.Count == 0)
        {
            return null;
        }

        var displayName = string.IsNullOrWhiteSpace(track.DisplayName)
            ? Path.GetFileNameWithoutExtension(track.SourcePath)
            : track.DisplayName;
        var sourceLabel = Path.GetFileName(track.SourcePath);
        var altMode = options.AbsoluteAltitude ? "absolute" : "clampToGround";
        var color = string.IsNullOrWhiteSpace(track.KmlColorAabbggrr)
            ? KmlColorPalette.DefaultTrackColor
            : track.KmlColorAabbggrr.Trim().ToLowerInvariant();

        var kmlBytes = BuildKml(
            points,
            displayName,
            sourceLabel,
            color,
            altMode,
            options.IncludePointPlacemarks,
            options.ColorByFixQuality,
            options.QualityColors ?? KmlQualityColors.Default);
        var outputPath = ResolveOutputPath(track.SourcePath, options);
        await SaveAsync(kmlBytes, outputPath, options.Kmz, cancellationToken).ConfigureAwait(false);
        return outputPath;
    }

    private static string ResolveOutputPath(string sourcePath, KmlWriteOptions options)
    {
        var ext = options.Kmz ? ".kmz" : ".kml";
        var baseName = Path.GetFileNameWithoutExtension(sourcePath);
        if (options.OutputDirectory is { } dir)
        {
            return Path.Combine(dir, baseName + ext);
        }

        var directory = Path.GetDirectoryName(sourcePath);
        if (string.IsNullOrEmpty(directory))
        {
            return baseName + ext;
        }

        return Path.Combine(directory, baseName + ext);
    }

    private static async Task SaveAsync(
        byte[] kmlBytes,
        string outputPath,
        bool kmz,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (kmz)
        {
            var kmlEntryName = Path.GetFileNameWithoutExtension(outputPath) + ".kml";
            await using var fs = new FileStream(
                outputPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true);
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry(kmlEntryName, CompressionLevel.Optimal);
                await using var entryStream = entry.Open();
                await entryStream.WriteAsync(kmlBytes, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await File.WriteAllBytesAsync(outputPath, kmlBytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private static byte[] BuildKml(
        IReadOnlyList<GgaFix> points,
        string name,
        string sourceFile,
        string trackColor,
        string altMode,
        bool includePoints,
        bool colorByQuality,
        KmlQualityColors qualityColors)
    {
        var bucketColors = ResolveBucketColors(qualityColors);
        var bucketHtmlColors = ResolveBucketHtmlColors(bucketColors);
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            IndentChars = "  ",
            OmitXmlDeclaration = false,
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
        };

        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("kml", "http://www.opengis.net/kml/2.2");
            writer.WriteStartElement("Document");

            writer.WriteElementString("name", name);
            writer.WriteElementString("description", $"Source: {sourceFile}");

            var overview = BuildTrackOverview(name, sourceFile, points, bucketHtmlColors);
            WriteLineStyleWithBalloon(writer, "trackStyle", trackColor, lineWidth: "4");
            WritePointStyle(writer, "startStyle", trackColor, iconScale: "1.2", labelScale: "1.0", labelColor: true);
            WritePointStyle(writer, "endStyle", trackColor, iconScale: "1.2", labelScale: "1.0", labelColor: true);
            WritePointStyle(writer, "pointStyle", trackColor, iconScale: "0.5", labelScale: "0", labelColor: false);

            if (colorByQuality)
            {
                foreach (var (bucket, color) in bucketColors)
                {
                    WriteLineStyleWithBalloon(writer, QualityLineStyleId(bucket), color, lineWidth: "5");
                    WritePointStyle(writer, QualityPointStyleId(bucket), color, iconScale: "0.55", labelScale: "0", labelColor: false);
                }
            }

            var first = points[0];
            var last = points[^1];
            var trackFileLabel = sourceFile;

            WritePlacemarkPoint(
                writer,
                $"起点 [{trackFileLabel}]",
                "#startStyle",
                DescribePoint(trackFileLabel, first),
                first);

            if (points.Count > 1)
            {
                WritePlacemarkPoint(
                    writer,
                    $"终点 [{trackFileLabel}]",
                    "#endStyle",
                    DescribePoint(trackFileLabel, last),
                    last);
            }

            // 全轨迹（用户选色）：有质量分色轨迹时默认不勾选，避免与质量色叠在一起。
            var showFullTrackByDefault = !colorByQuality || points.Count <= 1;
            writer.WriteStartElement("Folder");
            writer.WriteElementString("name", "全轨迹");
            writer.WriteElementString("visibility", showFullTrackByDefault ? "1" : "0");
            WriteLineStringPlacemark(
                writer,
                overview.HoverName,
                "#trackStyle",
                overview.HtmlDescription,
                altMode,
                points,
                visible: true,
                descriptionIsHtml: true);
            writer.WriteEndElement();

            if (colorByQuality && points.Count > 1)
            {
                WriteQualityTrackSegments(writer, points, altMode, overview);
            }

            if (includePoints)
            {
                if (colorByQuality)
                {
                    WriteQualityPointFolders(writer, points, bucketColors);
                }
                else
                {
                    WriteSinglePointFolder(writer, points);
                }
            }

            writer.WriteEndElement(); // Document
            writer.WriteEndElement(); // kml
            writer.WriteEndDocument();
        }

        return ms.ToArray();
    }

    private static void WriteQualityTrackSegments(
        XmlWriter writer,
        IReadOnlyList<GgaFix> points,
        string altMode,
        TrackOverview overview)
    {
        writer.WriteStartElement("Folder");
        writer.WriteElementString("name", "定位质量轨迹");
        writer.WriteElementString("visibility", "1");
        writer.WriteElementString(
            "description",
            "按定位质量分色显示整条轨迹。悬停/点击任意路段弹出整轨名称与固定/浮点/差分/单点占比（含颜色）。");

        var runStart = 0;
        var runBucket = QualityBucket(points[0].QualityCode);
        for (var i = 1; i < points.Count; i++)
        {
            var bucket = QualityBucket(points[i].QualityCode);
            if (bucket == runBucket)
            {
                continue;
            }

            WriteQualityRun(writer, points, runStart, i - 1, runBucket, altMode, overview);
            runStart = i - 1; // 共用连接点，避免折线断口
            runBucket = bucket;
        }

        WriteQualityRun(writer, points, runStart, points.Count - 1, runBucket, altMode, overview);
        writer.WriteEndElement(); // Folder
    }

    private static void WriteQualityRun(
        XmlWriter writer,
        IReadOnlyList<GgaFix> points,
        int start,
        int end,
        string bucket,
        string altMode,
        TrackOverview overview)
    {
        if (end <= start)
        {
            return;
        }

        var slice = new List<GgaFix>(end - start + 1);
        for (var i = start; i <= end; i++)
        {
            slice.Add(points[i]);
        }

        // 名称与气泡一律用整轨概览，避免双击只看到「某质量段」局部信息。
        WriteLineStringPlacemark(
            writer,
            overview.HoverName,
            "#" + QualityLineStyleId(bucket),
            overview.HtmlDescription,
            altMode,
            slice,
            visible: true,
            descriptionIsHtml: true);
    }

    private static void WriteQualityPointFolders(
        XmlWriter writer,
        IReadOnlyList<GgaFix> points,
        IReadOnlyDictionary<string, string> bucketColors)
    {
        writer.WriteStartElement("Folder");
        writer.WriteElementString("name", "按质量分点");
        writer.WriteElementString("visibility", "0");
        writer.WriteElementString(
            "description",
            $"全部 {points.Count} 个 GGA 点，按定位质量分子文件夹。多文件叠图时默认隐藏，避免与其它文件质量色互相干扰。");

        var groups = new Dictionary<string, List<(int Index, GgaFix Fix)>>(StringComparer.Ordinal);
        foreach (var key in bucketColors.Keys)
        {
            groups[key] = [];
        }

        for (var i = 0; i < points.Count; i++)
        {
            var bucket = QualityBucket(points[i].QualityCode);
            groups[bucket].Add((i + 1, points[i]));
        }

        foreach (var (bucket, list) in groups)
        {
            if (list.Count == 0)
            {
                continue;
            }

            writer.WriteStartElement("Folder");
            writer.WriteElementString("name", $"{bucket} ({list.Count})");
            writer.WriteElementString("description", $"{bucket}：{list.Count} 点");
            foreach (var (index, p) in list)
            {
                WriteDetailPointPlacemark(
                    writer,
                    p,
                    index,
                    points.Count,
                    "#" + QualityPointStyleId(bucket));
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    private static void WriteSinglePointFolder(XmlWriter writer, IReadOnlyList<GgaFix> points)
    {
        writer.WriteStartElement("Folder");
        writer.WriteElementString("name", "GGA Points");
        writer.WriteElementString("description", $"All {points.Count} GGA fix points with details");
        for (var i = 0; i < points.Count; i++)
        {
            WriteDetailPointPlacemark(writer, points[i], i + 1, points.Count, "#pointStyle");
        }

        writer.WriteEndElement();
    }

    private static void WriteDetailPointPlacemark(
        XmlWriter writer,
        GgaFix p,
        int index,
        int total,
        string styleUrl)
    {
        var time = NmeaTrackReader.FormatTimeGmtPlus8(p.Time);
        writer.WriteStartElement("Placemark");
        writer.WriteElementString("name", $"#{index}  {time}");
        writer.WriteElementString("styleUrl", styleUrl);
        writer.WriteElementString(
            "description",
            $"序号: {index}/{total}\n" +
            $"时间: {time}\n" +
            $"纬度: {p.Latitude!.Value.ToString("0.0000000", CultureInfo.InvariantCulture)}\n" +
            $"经度: {p.Longitude!.Value.ToString("0.0000000", CultureInfo.InvariantCulture)}\n" +
            $"海拔: {p.Altitude.ToString("0.0", CultureInfo.InvariantCulture)} m\n" +
            $"卫星数: {p.NumSatellites}\n" +
            $"HDOP: {p.Hdop.ToString("0.0", CultureInfo.InvariantCulture)}\n" +
            $"定位类型: {QualityLabel(p.QualityCode)}");
        writer.WriteStartElement("Point");
        writer.WriteElementString("coordinates", FormatCoordinate(p));
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteLineStringPlacemark(
        XmlWriter writer,
        string name,
        string styleUrl,
        string description,
        string altMode,
        IReadOnlyList<GgaFix> points,
        bool visible = true,
        bool descriptionIsHtml = false)
    {
        writer.WriteStartElement("Placemark");
        writer.WriteElementString("name", name);
        if (!visible)
        {
            writer.WriteElementString("visibility", "0");
        }

        writer.WriteElementString("styleUrl", styleUrl);
        writer.WriteStartElement("description");
        if (descriptionIsHtml)
        {
            writer.WriteCData(description);
        }
        else
        {
            writer.WriteString(description);
        }

        writer.WriteEndElement();
        writer.WriteStartElement("LineString");
        writer.WriteElementString("tessellate", "1");
        writer.WriteElementString("altitudeMode", altMode);
        writer.WriteStartElement("coordinates");
        var sb = new StringBuilder();
        foreach (var p in points)
        {
            sb.Append(FormatCoordinate(p)).Append('\n');
        }

        writer.WriteString(sb.ToString().TrimEnd('\n'));
        writer.WriteEndElement(); // coordinates
        writer.WriteEndElement(); // LineString
        writer.WriteEndElement(); // Placemark
    }

    private static TrackOverview BuildTrackOverview(
        string trackName,
        string sourceFile,
        IReadOnlyList<GgaFix> points,
        IReadOnlyDictionary<string, string> bucketHtmlColors)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var bucket in OverviewBuckets)
        {
            counts[bucket] = 0;
        }

        foreach (var p in points)
        {
            var bucket = QualityBucket(p.QualityCode);
            counts[bucket] = counts.GetValueOrDefault(bucket) + 1;
        }

        var total = points.Count;
        var hoverParts = new List<string>(4);
        foreach (var bucket in OverviewBuckets.Take(4))
        {
            var n = counts.GetValueOrDefault(bucket);
            if (n <= 0)
            {
                continue;
            }

            hoverParts.Add($"{ShortQualityLabel(bucket)}{PercentText(n, total)}");
        }

        var displayTitle = string.IsNullOrWhiteSpace(sourceFile)
            ? Path.GetFileName(trackName.Replace('\\', '/'))
            : sourceFile;
        if (string.IsNullOrWhiteSpace(displayTitle))
        {
            displayTitle = trackName;
        }

        var hoverSuffix = hoverParts.Count > 0 ? string.Join(" · ", hoverParts) : $"GGA {total}";
        var hoverName = $"{displayTitle}  |  {hoverSuffix}";

        // Google Earth 气球常忽略多列表宽：每行合成「色块+短名+占比+点数」单格 nowrap，占比紧跟短名，避免被挤掉。
        var sb = new StringBuilder();
        sb.Append("<div style='font-family:Segoe UI,Microsoft YaHei,sans-serif;font-size:12px;line-height:1.35'>");
        sb.Append("<div style='font-size:13px;font-weight:700;margin:0 0 2px 0;word-break:break-all'>")
            .Append(HtmlEncode(TruncateBalloonText(displayTitle, 56)))
            .Append("</div>");
        sb.Append("<div style='color:#9AA8BA;margin:0 0 6px 0'>GGA ")
            .Append(total.ToString(CultureInfo.InvariantCulture))
            .Append("</div>");

        sb.Append("<table cellspacing='0' cellpadding='1' border='0'>");
        foreach (var bucket in OverviewBuckets)
        {
            var n = counts.GetValueOrDefault(bucket);
            if (n <= 0 && bucket is "未定位" or "其他")
            {
                continue;
            }

            var htmlColor = bucketHtmlColors.GetValueOrDefault(bucket, "#9AA8BA");
            var shortLabel = ShortQualityLabel(bucket);
            // 占比放在点数前：气球偏窄时仍优先看见百分比。
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{shortLabel}  {PercentText(n, total)}  {n}");

            sb.Append("<tr><td nowrap='nowrap' style='white-space:nowrap;padding:1px 0'>");
            sb.Append("<font color='").Append(htmlColor).Append("'>■</font>&nbsp;");
            sb.Append(HtmlEncode(line));
            sb.Append("</td></tr>");
        }

        sb.Append("</table></div>");

        return new TrackOverview(hoverName, sb.ToString());
    }

    private static string ShortQualityLabel(string bucket) => bucket switch
    {
        "固定解" => "固定",
        "浮点解" => "浮点",
        "差分" => "差分",
        "单点" => "单点",
        "未定位" => "未定",
        "其他" => "其他",
        _ => bucket,
    };

    private static string TruncateBalloonText(string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
        {
            return value;
        }

        return value[..(maxChars - 1)] + "…";
    }

    private static string PercentText(int count, int total) =>
        total <= 0 ? "—" : (100.0 * count / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string HtmlEncode(string value) =>
        value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private readonly record struct TrackOverview(string HoverName, string HtmlDescription);

    private static IReadOnlyDictionary<string, string> ResolveBucketColors(KmlQualityColors colors) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["固定解"] = NormalizeKmlColor(colors.Fixed, KmlQualityColors.DefaultFixed),
            ["浮点解"] = NormalizeKmlColor(colors.Float, KmlQualityColors.DefaultFloat),
            ["差分"] = NormalizeKmlColor(colors.Dgps, KmlQualityColors.DefaultDgps),
            ["单点"] = NormalizeKmlColor(colors.Single, KmlQualityColors.DefaultSingle),
            ["未定位"] = NormalizeKmlColor(colors.Invalid, KmlQualityColors.DefaultInvalid),
            ["其他"] = NormalizeKmlColor(colors.Other, KmlQualityColors.DefaultOther),
        };

    private static IReadOnlyDictionary<string, string> ResolveBucketHtmlColors(
        IReadOnlyDictionary<string, string> bucketColors)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (bucket, kml) in bucketColors)
        {
            map[bucket] = KmlToHtmlHex(kml);
        }

        return map;
    }

    private static string NormalizeKmlColor(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var hex = value.Trim().TrimStart('#').ToLowerInvariant();
        return hex.Length == 8 ? hex : fallback;
    }

    /// <summary>KML AABBGGRR → HTML #RRGGBB。</summary>
    private static string KmlToHtmlHex(string aabbggrr)
    {
        var hex = aabbggrr.Trim().TrimStart('#').ToLowerInvariant();
        if (hex.Length != 8)
        {
            return "#9AA8BA";
        }

        var b = hex[2..4];
        var g = hex[4..6];
        var r = hex[6..8];
        return "#" + r + g + b;
    }

    private static string QualityBucket(int qualityCode) => qualityCode switch
    {
        4 => "固定解",
        5 => "浮点解",
        2 => "差分",
        1 => "单点",
        0 => "未定位",
        _ => "其他",
    };

    private static string QualityLineStyleId(string bucket) => "ql_" + SanitizeId(bucket);

    private static string QualityPointStyleId(string bucket) => "qp_" + SanitizeId(bucket);

    private static string SanitizeId(string bucket) =>
        bucket switch
        {
            "固定解" => "fixed",
            "浮点解" => "float",
            "差分" => "dgps",
            "单点" => "single",
            "未定位" => "invalid",
            _ => "other",
        };

    private static void WriteLineStyleWithBalloon(XmlWriter writer, string id, string color, string lineWidth)
    {
        writer.WriteStartElement("Style");
        writer.WriteAttributeString("id", id);
        writer.WriteStartElement("LineStyle");
        writer.WriteElementString("color", color);
        writer.WriteElementString("width", lineWidth);
        writer.WriteEndElement();
        writer.WriteStartElement("BalloonStyle");
        writer.WriteStartElement("text");
        writer.WriteCData("$[description]");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WritePointStyle(
        XmlWriter writer,
        string id,
        string color,
        string iconScale,
        string labelScale,
        bool labelColor)
    {
        writer.WriteStartElement("Style");
        writer.WriteAttributeString("id", id);
        writer.WriteStartElement("IconStyle");
        writer.WriteElementString("color", color);
        writer.WriteElementString("scale", iconScale);
        writer.WriteEndElement();
        writer.WriteStartElement("LabelStyle");
        if (labelColor)
        {
            writer.WriteElementString("color", color);
        }

        writer.WriteElementString("scale", labelScale);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WritePlacemarkPoint(
        XmlWriter writer,
        string name,
        string styleUrl,
        string description,
        GgaFix point)
    {
        writer.WriteStartElement("Placemark");
        writer.WriteElementString("name", name);
        writer.WriteElementString("styleUrl", styleUrl);
        writer.WriteElementString("description", description);
        writer.WriteStartElement("Point");
        writer.WriteElementString("coordinates", FormatCoordinate(point));
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static string DescribePoint(string trackFileLabel, GgaFix p)
    {
        var time = NmeaTrackReader.FormatTimeGmtPlus8(p.Time);
        return
            $"File: {trackFileLabel}\n" +
            $"时间: {time}\n" +
            $"纬度: {p.Latitude!.Value.ToString("0.0000000", CultureInfo.InvariantCulture)}\n" +
            $"经度: {p.Longitude!.Value.ToString("0.0000000", CultureInfo.InvariantCulture)}\n" +
            $"海拔: {p.Altitude.ToString("0.0", CultureInfo.InvariantCulture)} m\n" +
            $"卫星数: {p.NumSatellites}  HDOP: {p.Hdop.ToString("0.0", CultureInfo.InvariantCulture)}\n" +
            $"定位类型: {QualityLabel(p.QualityCode)}";
    }

    private static string FormatCoordinate(GgaFix p) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{p.Longitude!.Value:0.0000000},{p.Latitude!.Value:0.0000000},{p.Altitude:0.0}");

    private static string QualityLabel(int code) =>
        QualityLabels.TryGetValue(code, out var label) ? label : code.ToString(CultureInfo.InvariantCulture);
}
