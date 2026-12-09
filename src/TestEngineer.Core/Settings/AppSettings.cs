using TestEngineer.Core.Apk;

namespace TestEngineer.Core.Settings;

public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>外部工具路径覆盖。为空表示按 随包 → PATH 自动查找。</summary>
public sealed class ToolPathSettings
{
    public string? Adb { get; set; }

    public string? Scrcpy { get; set; }
}

/// <summary>一键证据：logcat 时长与需要 root 的附加项；目录为空时用「文档\TestEngineer\Evidence」。</summary>
public sealed class EvidenceOptions
{
    public int LogcatMinutes { get; set; } = 2;

    public bool IncludeDmesg { get; set; }

    public bool IncludeAnr { get; set; }

    public string? Directory { get; set; }

    /// <summary>要一并导出的 dumpsys 服务名（如 window、activity、package、audio），每项写成 dumpsys/&lt;服务&gt;.txt。</summary>
    public List<string> DumpsysServices { get; set; } = [];
}

/// <summary>一键证据可选的 dumpsys 项：服务名 + 界面短名（wm/am/pm 等常用叫法）。</summary>
public static class EvidenceDumpsysCatalog
{
    public static IReadOnlyList<(string Service, string Label)> Items { get; } =
    [
        ("window", "wm · window"),
        ("activity", "am · activity"),
        ("package", "pm · package"),
        ("audio", "audio"),
        ("media.audio_flinger", "media.audio_flinger"),
        ("media.audio_policy", "media.audio_policy"),
        ("power", "power"),
        ("battery", "battery"),
        ("display", "display"),
        ("input", "input"),
        ("SurfaceFlinger", "SurfaceFlinger"),
        ("meminfo", "meminfo"),
        ("cpuinfo", "cpuinfo"),
        ("connectivity", "connectivity"),
        ("wifi", "wifi"),
        ("location", "location"),
        ("sensorservice", "sensorservice"),
        ("telephony.registry", "telephony.registry"),
        ("alarm", "alarm"),
        ("jobscheduler", "jobscheduler"),
    ];
}

/// <summary>settings.json 的内存形态，直接用于 JSON 序列化。</summary>
public sealed class AppSettings
{
    /// <summary>当前代码支持的最新设置版本。</summary>
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public AppThemeMode Theme { get; set; } = AppThemeMode.System;

    public string Language { get; set; } = "system";

    public bool NavCollapsed { get; set; }

    /// <summary>投屏最大宽度（像素），0 表示不限制。</summary>
    public int MirrorWidth { get; set; } = 1024;

    public ToolPathSettings ToolPaths { get; set; } = new();

    /// <summary>控制台历史上限条数。</summary>
    public int ConsoleHistoryLimit { get; set; } = 500;

    /// <summary>上次选中的设备序列号，启动时优先恢复。</summary>
    public string? LastDeviceSerial { get; set; }

    /// <summary>重新签名用过的签名文件，最近使用的在前。密码字段是本机保护后的内容。</summary>
    public List<SigningProfile> SigningProfiles { get; set; } = [];

    public List<string> SprdPemHistory { get; set; } = [];

    /// <summary>一键证据的采集选项。</summary>
    public EvidenceOptions Evidence { get; set; } = new();

    /// <summary>设备序列号 → 色标序号（0..5）。同一台设备每次连接颜色不变。</summary>
    public Dictionary<string, int> DeviceTags { get; set; } = new(StringComparer.Ordinal);
}
