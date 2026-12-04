using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using TestEngineer.Core.Localization;
using TestEngineer.Core.Settings;

namespace TestEngineer.Core.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void ExistingUiTextRefreshesInBothDirectionsWithoutTranslatingUserContent()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Initialize("zh-CN");
            var label = Loc.T("设备信息");
            var deviceOutput = new string("设备信息".ToCharArray());
            var path = @"/sdcard/设备信息.txt";
            var message = Loc.F($"已刷新（{3} 项警告）");
            Loc.Initialize("en-US");
            Assert.Equal("Device info", Loc.Refresh(label));
            Assert.Same(deviceOutput, Loc.Refresh(deviceOutput));
            Assert.Same(path, Loc.Refresh(path));
            var english = Loc.Refresh(message);
            Assert.Equal(Loc.Format($"已刷新（{3} 项警告）", "en-US"), english);
            Loc.Initialize("zh-CN");
            Assert.Equal(message, Loc.Refresh(english));
        }
        finally { Loc.Initialize(previous); }
    }

    [Fact]
    public void RefreshKeepsRawArgumentsAndUpdatesNestedUiLabels()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Initialize("zh-CN");
            var rawName = "设备信息";
            var message = Loc.F($"在线 {1}/{2} · 当前 {rawName} · 投屏 {Loc.T("投屏未启动")}");
            Loc.Initialize("en-US");
            Assert.Equal("Online 1/2 · Current 设备信息 · Mirror " + Loc.T("投屏未启动"), Loc.Refresh(message));
        }
        finally { Loc.Initialize(previous); }
    }

    [Theory]
    [InlineData("en", "en-US")]
    [InlineData("EN-us", "en-US")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("system", "system")]
    [InlineData(null, "system")]
    [InlineData("invalid", "system")]
    public void LanguageCodesHaveSafeFallback(string? input, string expected) =>
        Assert.Equal(expected, Loc.NormalizeLanguage(input));

    [Fact]
    public void SettingsDefaultToSystemAndExplicitLanguageRoundTrips()
    {
        Assert.Equal("system", JsonSerializer.Deserialize<AppSettings>("{}")!.Language);
        var settings = new AppSettings { Language = "en-US" };
        Assert.Equal("en-US", JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!.Language);
    }

    [Theory]
    [InlineData("system", "zh-CN", "zh-CN")]
    [InlineData("system", "zh-TW", "zh-CN")]
    [InlineData("system", "en-GB", "en-US")]
    [InlineData("system", "de-DE", "en-US")]
    [InlineData(null, "en-US", "en-US")]
    [InlineData("invalid", "zh-CN", "zh-CN")]
    [InlineData("zh-CN", "en-US", "zh-CN")]
    [InlineData("en-US", "zh-CN", "en-US")]
    public void SystemLanguageUsesDisplayCultureAndManualSelectionTakesPriority(string? preference, string culture, string expected) =>
        Assert.Equal(expected, Loc.ResolveLanguage(preference, CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void TranslatesUiButPreservesUnknownDeviceOutput()
    {
        Assert.Equal("Device info", Loc.Translate("设备信息", "en-US"));
        Assert.Equal("设备信息", Loc.Translate("设备信息", "zh-CN"));
        Assert.Equal("shell input /sdcard/中文.txt", Loc.Translate("shell input /sdcard/中文.txt", "en-US"));
    }

    [Fact]
    public void MultilineResourcesWorkWithWindowsAndUnixLineEndings()
    {
        const string source = "右侧常驻投屏区\n点击「启动投屏」嵌入 scrcpy";
        Assert.Equal(Loc.Translate(source, "en-US"), Loc.Translate(source.Replace("\n", "\r\n"), "en-US"));
    }

    [Fact]
    public void EveryLocalizedXamlReferenceExistsInTheCatalog()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TestEngineer.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var keys = Loc.Catalog.Keys.Select(Loc.ResourceKey).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(directory!.FullName, "src", "TestEngineer.Desktop"), "*.xaml", SearchOption.AllDirectories))
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(file), @"\{(?:StaticResource|DynamicResource) (Loc\.[^}]+)\}"))
                Assert.True(keys.Contains(match.Groups[1].Value), file + ": " + match.Value);
        }
    }

    [Fact]
    public void FormattingPreservesArgumentsAndFormatSpecifiers()
    {
        Assert.Equal("Online 1/2 · Current Phone · Mirror Running",
            Loc.Format($"在线 {1}/{2} · 当前 {"Phone"} · 投屏 {"Running"}", "en-US"));
        Assert.Equal("Run Monkey on My phone (com.example.app) for 3 minutes?",
            Loc.Format($"对 {"My phone"}（{"com.example.app"}）跑 Monkey {3} 分钟？", "en-US"));
    }

    [Fact]
    public void EnglishCatalogHasNoMissingTextOrDamagedPlaceholders()
    {
        Assert.True(Loc.Catalog.Count > 1000);
        var placeholders = new Regex(@"\{\d+(?:,[^}:]+)?(?::[^}]+)?\}");
        foreach (var (source, translated) in Loc.Catalog)
        {
            Assert.False(Regex.IsMatch(translated, @"[\u4e00-\u9fff]"), source);
            Assert.Equal(placeholders.Matches(source).Select(m => m.Value).Order(),
                placeholders.Matches(translated).Select(m => m.Value).Order());
            if (placeholders.IsMatch(source))
            {
                Assert.True(TryParseFormat(source, out var original), "Invalid source format: " + source);
                Assert.True(TryParseFormat(translated, out var english), "Invalid English format: " + source);
                Assert.Equal(original!.MinimumArgumentCount, english!.MinimumArgumentCount);
            }
        }
    }

    private static bool TryParseFormat(string value, out CompositeFormat? format)
    {
        try { format = CompositeFormat.Parse(value); return true; }
        catch (FormatException) { format = null; return false; }
    }
}
