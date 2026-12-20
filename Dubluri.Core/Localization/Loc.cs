using System.Globalization;
using System.Resources;

[assembly: NeutralResourcesLanguage("en")]

namespace Dubluri.Core.Localization;

/// <summary>
/// Textele afisate utilizatorului provin din Strings.resx (engleza) si Strings.ro.resx (romana).
/// Limba se poate schimba in timpul rularii; abonatii (ex. interfata Avalonia) se actualizeaza pe <see cref="CultureChanged"/>.
/// </summary>
public static class Loc
{
    private static readonly ResourceManager Resources = new("Dubluri.Core.Localization.Strings", typeof(Loc).Assembly);

    /// <summary>Cultura UI in engleza.</summary>
    public static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    /// <summary>Cultura UI in romana.</summary>
    public static readonly CultureInfo Romanian = CultureInfo.GetCultureInfo("ro-RO");

    /// <summary>Limbile suportate de interfata.</summary>
    public static IReadOnlyList<CultureInfo> Supported { get; } = new[] { English, Romanian };

    private static CultureInfo _culture = DefaultFor(CultureInfo.CurrentUICulture);

    /// <summary>Declansat dupa schimbarea limbii.</summary>
    public static event EventHandler? CultureChanged;

    /// <summary>Cultura curenta (folosita si pentru formatarea datelor, marimilor si numerelor).</summary>
    public static CultureInfo Culture => _culture;

    /// <summary>Codul de doua litere al limbii curente ("en" sau "ro").</summary>
    public static string Language => _culture.TwoLetterISOLanguageName;

    /// <summary>Limba implicita: limba sistemului daca e suportata, altfel engleza.</summary>
    public static CultureInfo DefaultFor(CultureInfo osCulture) =>
        osCulture.TwoLetterISOLanguageName.Equals("ro", StringComparison.OrdinalIgnoreCase) ? Romanian : English;

    /// <summary>Schimba limba ("en", "ro", sau nume de cultura); valorile nesuportate cad pe engleza.</summary>
    public static void SetLanguage(string? language)
    {
        CultureInfo next = language?.Trim().ToLowerInvariant() switch
        {
            "ro" or "ro-ro" => Romanian,
            _ => English,
        };
        if (Equals(next, _culture)) return;
        _culture = next;
        CultureInfo.DefaultThreadCurrentUICulture = next;
        CultureInfo.DefaultThreadCurrentCulture = next;
        CultureInfo.CurrentUICulture = next;
        CultureInfo.CurrentCulture = next;
        CultureChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Textul pentru <paramref name="key"/> in limba curenta; "[key]" daca cheia nu exista.</summary>
    public static string Get(string key) => Get(key, _culture);

    /// <summary>Textul pentru <paramref name="key"/> intr-o cultura specifica.</summary>
    public static string Get(string key, CultureInfo culture) =>
        Resources.GetString(key, culture) ?? "[" + key + "]";

    /// <summary>Text formatat cu cultura curenta pentru numere si date.</summary>
    public static string Format(string key, params object?[] args) =>
        string.Format(_culture, Get(key), args);

    /// <summary>Toate cheile unei limbi (pentru teste: ambele limbi trebuie sa aiba acelasi set de chei).</summary>
    public static IReadOnlyDictionary<string, string> AllStrings(CultureInfo culture)
    {
        var neutral = culture.TwoLetterISOLanguageName == "ro" ? CultureInfo.GetCultureInfo("ro") : CultureInfo.InvariantCulture;
        var set = Resources.GetResourceSet(neutral, createIfNotExists: true, tryParents: false)
                  ?? throw new MissingManifestResourceException("No resources for " + culture.Name);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in set)
            if (entry.Value is string text) result[(string)entry.Key] = text;
        return result;
    }
}
