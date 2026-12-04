using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;

namespace TestEngineer.Core.Localization;

public static class Loc
{
    private static readonly IReadOnlyDictionary<string, string> English = LoadEnglish();
    private static readonly ConditionalWeakTable<string, TextSource> Sources = new();


    public static string Language { get; private set; } = "zh-CN";
    public static IReadOnlyDictionary<string, string> Catalog => English;

    public static string NormalizeLanguage(string? language) => language?.ToLowerInvariant() switch
    {
        "zh" or "zh-cn" => "zh-CN",
        "en" or "en-us" => "en-US",
        _ => "system",
    };

    public static string ResolveLanguage(string? language, CultureInfo? systemCulture = null)
    {
        var preference = NormalizeLanguage(language);
        if (preference != "system") return preference;
        return (systemCulture ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en-US";
    }

    public static void Initialize(string? language)
    {
        var resolved = ResolveLanguage(language);
        if (Language == resolved) return;
        Language = resolved;
    }

    public static string Translate(string source, string? language) =>
        ResolveLanguage(language) == "en-US" && English.TryGetValue(source.Replace("\r\n", "\n"), out var value) ? value : source;

    public static string T(string source) => Render(new TextSource(source, null));

    public static string F(FormattableString value) => Render(new TextSource(value.Format, value.GetArguments()));

    // Track only strings produced here; identical device output and user input must stay untouched.
    public static string Refresh(string value) => Sources.TryGetValue(value, out var source) ? Render(source) : value;

    private static string Render(TextSource source)
    {
        var text = Translate(source.Format, Language);
        if (source.Arguments is not null)
            text = string.Format(CultureInfo.CurrentCulture, text,
                source.Arguments.Select(arg => arg is string s ? Refresh(s) : arg).ToArray());
        var result = new string(text.AsSpan());
        if (result.Length > 0) Sources.Add(result, source);
        return result;
    }

    private sealed record TextSource(string Format, object?[]? Arguments);

    public static string Format(FormattableString value, string? language) =>
        string.Format(CultureInfo.CurrentCulture, Translate(value.Format, language), value.GetArguments());

    public static string ResourceKey(string source) =>
        "Loc." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..16];

    private static IReadOnlyDictionary<string, string> LoadEnglish()
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream("TestEngineer.Core.Localization.en.json")
            ?? throw new InvalidOperationException("The English UI resource catalog is missing.");
        var catalog = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException("The English UI resource catalog is invalid.");
        return catalog.ToDictionary(pair => pair.Key.Replace("\r\n", "\n"), pair => pair.Value);
    }
}
