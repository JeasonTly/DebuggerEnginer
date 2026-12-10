using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TestEngineer.Desktop.Converters;

public sealed class NavWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? 56.0 : Loc.Language == "en-US" ? 192.0 : 168.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>true → Collapsed，false → Visible（投屏全屏时隐藏导航/工作区）。</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Collapsed;
}

public sealed class NavToggleTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Loc.T("展开导航") : Loc.T("折叠导航");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>把 ConverterParameter 里的中文原文翻成当前语言（绑定值仅用于触发刷新）。</summary>
public sealed class LocTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => parameter is string text ? Loc.T(text) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>折叠时隐藏导航文案（true → Collapsed）。</summary>
public sealed class NavLabelVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>当前页类型名等于「参数 + Page」前缀时为 true（Device 不会误中 Developer）。</summary>
public sealed class PageActiveConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not null
           && parameter is string key
           && value.GetType().Name.StartsWith(key + "Page", StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>字符串值等于参数时为 true（分段控件高亮）。</summary>
public sealed class StringEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>[used, total] → 0..100 的进度值；total ≤ 0 时为 0。</summary>
public sealed class UsedRatioConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not long used || values[1] is not long total || total <= 0)
        {
            return 0d;
        }

        return Math.Clamp(used * 100d / total, 0d, 100d);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>[available, total] → 已用百分比 0..100（内存卡）。</summary>
public sealed class AvailableToUsedRatioConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not long available || values[1] is not long total || total <= 0)
        {
            return 0d;
        }

        return Math.Clamp((total - available) * 100d / total, 0d, 100d);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class NullToDashConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is null or "" ? "—" : value is string text ? Loc.Refresh(text) : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>PNG 字节 → BitmapImage；空则返回 unset（占位字可见）。</summary>
public sealed class PngBytesToImageConverter : IValueConverter
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], BitmapImage> Cache = new();

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not byte[] bytes || bytes.Length == 0)
        {
            return null;
        }

        // 列表虚拟化 + 页面每次切入重建，同一图标会被反复解码；按字节数组缓存已解码结果。
        if (Cache.TryGetValue(bytes, out var cached))
        {
            return cached;
        }

        try
        {
            var image = new BitmapImage();
            using var ms = new MemoryStream(bytes);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            Cache.AddOrUpdate(bytes, image);
            return image;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BytesToGiBConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is long l && l > 0)
        {
            return $"{l / (1024d * 1024d * 1024d):0.0} GB";
        }

        return "—";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>
/// 把整机测试的明细表转成 DataGrid 能直接显示的 DataView。列名用 c0、c1…（原列名里有点号等字符，不能当绑定路径），
/// 显示用的列标题放在 Caption，由页面在自动生成列时取用。
/// </summary>
public sealed class DeviceTestTableViewConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not TestEngineer.Core.Models.DeviceTestTable table)
        {
            return null;
        }

        var data = new System.Data.DataTable();
        var count = Math.Max(table.Columns.Count, table.Rows.Count == 0 ? 0 : table.Rows.Max(row => row.Count));
        for (var i = 0; i < count; i++)
        {
            var caption = i < table.Columns.Count ? TestEngineer.Core.Localization.Loc.T(table.Columns[i]) : string.Empty;
            data.Columns.Add(new System.Data.DataColumn("c" + i.ToString(CultureInfo.InvariantCulture), typeof(string)) { Caption = caption });
        }

        foreach (var row in table.Rows)
        {
            var values = new object[count];
            for (var i = 0; i < count; i++)
            {
                values[i] = i < row.Count ? row[i] : string.Empty;
            }

            data.Rows.Add(values);
        }

        return data.DefaultView;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
