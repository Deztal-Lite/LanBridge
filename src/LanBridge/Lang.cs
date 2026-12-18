using System.Globalization;
using System.Text.Json;

namespace LanBridge;

internal static class Lang
{
    internal static readonly string[] Codes = ["", "zh-Hans", "zh-Hant", "en", "ja"];
    private static readonly Dictionary<string, Dictionary<string,string>> Catalog = Load();
    private static string language = Choose("");

    private static Dictionary<string, Dictionary<string,string>> Load()
    {
        using var stream = typeof(Lang).Assembly.GetManifestResourceStream("LanBridge.Languages.json")
            ?? throw new InvalidDataException("Missing language resource");
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string,string>>>(stream)!;
    }

    internal static void Select(string preference) => language = Choose(preference);

    private static string Choose(string preference)
    {
        if (!string.IsNullOrEmpty(preference) && Codes.Contains(preference)) return preference;
        var culture = CultureInfo.CurrentUICulture;
        return culture.TwoLetterISOLanguageName switch
        {
            "zh" when culture.Name is "zh-TW" or "zh-HK" or "zh-MO" || culture.Name.StartsWith("zh-Hant") => "zh-Hant",
            "zh" => "zh-Hans",
            "ja" => "ja",
            _ => "en"
        };
    }

    public static string FontFamily => language switch
    {
        "ja" => "Yu Gothic UI",
        "zh-Hant" => "Microsoft JhengHei UI",
        "en" => "Segoe UI",
        _ => "Microsoft YaHei UI"
    };

    public static string ForLanguage(string code, string key) =>
        Catalog[key].GetValueOrDefault(Choose(code), key);

    // Only translate application-owned strings. Paths and peer names are format arguments.
    public static string T(string key, params object[] args)
    {
        string format = Catalog.TryGetValue(key, out var entry) && entry.TryGetValue(language, out var translated)
            ? translated : key;
        return args.Length == 0 ? format : string.Format(CultureInfo.CurrentCulture, format, args);
    }

    public static string Result(string status) => status.StartsWith("失败：",StringComparison.Ordinal)
        ? T("失败：{0}",T(status[3..])) : T(status);
}
