using System.ComponentModel;
using System.Globalization;

namespace LiveAI.Core.Localization;

/// <summary>
/// English source strings are the keys; other languages map them to translations.
/// Bind to the indexer ("[Send]") so the UI follows language changes live.
/// </summary>
public sealed class Localizer : INotifyPropertyChanged
{
    public static Localizer Instance { get; } = new();

    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Catalogs = new()
    {
        ["zh"] = ChineseCatalog.Strings,
    };

    private IReadOnlyDictionary<string, string>? _catalog;

    public string Language { get; private set; } = "en";
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? LanguageChanged;

    public string this[string key] => Translate(key);

    public static string T(string key) => Instance.Translate(key);
    public static string T(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Instance.Translate(key), args);

    public string Translate(string key) =>
        _catalog is not null && _catalog.TryGetValue(key, out var value) ? value : key;

    /// <summary>
    /// Translate text that was shown in another language, such as a status line, after the
    /// language changed. Text with no catalog entry (e.g. with a value filled in) is kept.
    /// </summary>
    public static string Retranslate(string text)
    {
        if (text.Length == 0) return text;
        foreach (var catalog in Catalogs.Values)
            foreach (var (key, value) in catalog)
                if (value == text) return T(key);
        return T(text);
    }

    /// <summary>"" follows the operating system's display language.</summary>
    public static string Resolve(string preference)
    {
        if (preference is "en" or "zh") return preference;
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh" : "en";
    }

    public void SetLanguage(string preference)
    {
        var language = Resolve(preference);
        if (language == Language && (_catalog is not null || language == "en")) return;
        Language = language;
        _catalog = Catalogs.GetValueOrDefault(language);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        LanguageChanged?.Invoke();
    }
}
