using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace GameTune.App;

public sealed class Localization : INotifyPropertyChanged
{
    private static readonly IReadOnlyDictionary<string, string[]> Messages = ReadMessages();
    private string _language = LanguageOf(CultureInfo.CurrentUICulture);

    public event PropertyChangedEventHandler? PropertyChanged;
    public CultureInfo Culture => CultureInfo.GetCultureInfo(_language);

    public string this[string key]
    {
        get
        {
            if (!Messages.TryGetValue(key, out var values))
                return key;

            return values[_language switch { "ru" => 1, "uk" => 2, _ => 0 }];
        }
    }

    public string Format(string key, params object[] arguments) =>
        string.Format(Culture, this[key], arguments);

    public bool Contains(string key) => Messages.ContainsKey(key);

    public void SetLanguage(string? choice)
    {
        var language = choice is "ru" or "uk" or "en"
            ? choice
            : LanguageOf(CultureInfo.CurrentUICulture);
        if (language == _language)
            return;

        _language = language;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    private static string LanguageOf(CultureInfo culture) => culture.TwoLetterISOLanguageName switch
    {
        "ru" => "ru",
        "uk" => "uk",
        _ => "en",
    };

    private static Dictionary<string, string[]> ReadMessages()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("GameTune.Strings.json")
            ?? throw new InvalidOperationException("Missing translation resource.");
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)
            ?? throw new InvalidOperationException("Empty translation resource.");
    }
}
