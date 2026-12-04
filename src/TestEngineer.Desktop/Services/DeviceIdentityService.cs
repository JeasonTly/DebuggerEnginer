using System.IO;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;

namespace TestEngineer.Desktop.Services;

/// <summary>设备在界面上的固定标识：色标序号 + 编号字母 + 型号 + 序列号末 4 位。</summary>
public sealed record DeviceIdentity(string Serial, int Index, string Model)
{
    public const int PaletteSize = 6;

    /// <summary>与色标一一对应的编号字母（A–F），保证色弱用户也能区分。</summary>
    public string Letter => ((char)('A' + Index)).ToString();

    public string SerialTail => Serial.Length <= 4 ? Serial : Serial[^4..];

    /// <summary>如 <c>A·Pixel-7</c>，用于提示符、芯片等窄位置。</summary>
    public string ShortLabel => $"{Letter}·{Model}";

    /// <summary>如 <c>A·Pixel-7 (…1A2B)</c>，用于确认窗、任务中心。</summary>
    public string FullLabel => $"{Letter}·{Model} (…{SerialTail})";
}

/// <summary>按序列号分配并持久化设备色标；同一台设备每次连接颜色不变。</summary>
public sealed class DeviceIdentityService
{
    private readonly IAppSettings _settings;
    private readonly Lock _gate = new();

    public DeviceIdentityService(IAppSettings settings)
    {
        _settings = settings;
    }

    public DeviceIdentity Get(AndroidDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return Get(device.Serial, ModelOf(device));
    }

    public DeviceIdentity Get(string serial, string? model = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        int index;
        var changed = false;
        lock (_gate)
        {
            var tags = _settings.Current.DeviceTags ??= new Dictionary<string, int>(StringComparer.Ordinal);
            if (!tags.TryGetValue(serial, out index) || index is < 0 or >= DeviceIdentity.PaletteSize)
            {
                index = LeastUsedIndex(tags.Values);
                tags[serial] = index;
                changed = true;
            }
        }

        if (changed)
        {
            TrySave();
        }

        return new DeviceIdentity(serial, index, string.IsNullOrWhiteSpace(model) ? serial : model);
    }

    public static string ModelOf(AndroidDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!string.IsNullOrWhiteSpace(device.Model))
        {
            return device.Model.Replace('_', '-');
        }

        return string.IsNullOrWhiteSpace(device.Product) ? device.Serial : device.Product;
    }

    private static int LeastUsedIndex(IEnumerable<int> used)
    {
        var counts = new int[DeviceIdentity.PaletteSize];
        foreach (var value in used)
        {
            if (value is >= 0 and < DeviceIdentity.PaletteSize)
            {
                counts[value]++;
            }
        }

        var best = 0;
        for (var i = 1; i < counts.Length; i++)
        {
            if (counts[i] < counts[best])
            {
                best = i;
            }
        }

        return best;
    }

    private void TrySave()
    {
        try
        {
            _settings.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.SecurityException or NotSupportedException)
        {
            // 色标只是界面便利，写设置失败不影响使用；下次分配时再尝试保存。
        }
    }
}
