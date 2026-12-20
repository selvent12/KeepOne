using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Dubluri.Core.Localization;
using Xunit;

namespace Dubluri.Tests;

/// <summary>Chei identice EN/RO, diacritice corecte, zero texte hardcodate in XAML.</summary>
public sealed class LocalizationTests : IDisposable
{
    private readonly string _previous = Loc.Language;

    public void Dispose() => Loc.SetLanguage(_previous);

    private static IReadOnlyDictionary<string, string> En => Loc.AllStrings(Loc.English);
    private static IReadOnlyDictionary<string, string> Ro => Loc.AllStrings(Loc.Romanian);

    [Fact]
    public void English_and_Romanian_have_exactly_the_same_keys()
    {
        var onlyEn = En.Keys.Except(Ro.Keys).ToList();
        var onlyRo = Ro.Keys.Except(En.Keys).ToList();
        Assert.True(onlyEn.Count == 0, "Missing in Strings.ro.resx: " + string.Join(", ", onlyEn));
        Assert.True(onlyRo.Count == 0, "Missing in Strings.resx: " + string.Join(", ", onlyRo));
        Assert.True(En.Count > 50);
    }

    [Fact]
    public void No_value_is_empty_and_placeholders_match()
    {
        foreach (var (key, en) in En)
        {
            string ro = Ro[key];
            Assert.False(string.IsNullOrWhiteSpace(en), key);
            Assert.False(string.IsNullOrWhiteSpace(ro), key);
            Assert.Equal(Placeholders(en), Placeholders(ro));
        }
    }

    [Fact]
    public void Romanian_uses_comma_below_not_cedilla()
    {
        foreach (var (key, ro) in Ro)
            Assert.False(ro.IndexOfAny(new[] { 'ş', 'ţ', 'Ş', 'Ţ' }) >= 0, key + ": " + ro);
        Assert.Contains(Ro.Values, v => v.Contains('ș') || v.Contains('ț'));
    }

    [Fact]
    public void Romanian_is_actually_translated()
    {
        int same = En.Count(kv => kv.Value == Ro[kv.Key]);
        Assert.True(same < En.Count / 4, $"{same} of {En.Count} texts are identical in both languages");
    }

    [Fact]
    public void Default_language_follows_the_OS_with_English_fallback()
    {
        Assert.Equal(Loc.Romanian, Loc.DefaultFor(CultureInfo.GetCultureInfo("ro-RO")));
        Assert.Equal(Loc.Romanian, Loc.DefaultFor(CultureInfo.GetCultureInfo("ro-MD")));
        Assert.Equal(Loc.English, Loc.DefaultFor(CultureInfo.GetCultureInfo("en-GB")));
        Assert.Equal(Loc.English, Loc.DefaultFor(CultureInfo.GetCultureInfo("de-DE")));
    }

    [Fact]
    public void Switching_language_changes_text_and_number_formatting_and_raises_the_event()
    {
        int events = 0;
        EventHandler handler = (_, _) => events++;
        Loc.CultureChanged += handler;
        try
        {
            Loc.SetLanguage("en");
            events = 0;
            Assert.Equal("Start scan", Loc.Get("Action_StartScan"));
            Assert.Equal("1,234.5", (1234.5).ToString("N1", Loc.Culture));

            Loc.SetLanguage("ro");
            Assert.Equal(1, events);
            Assert.Equal("Pornește scanarea", Loc.Get("Action_StartScan"));
            Assert.Equal("1.234,5", (1234.5).ToString("N1", Loc.Culture));
            Assert.Equal("Cale invalidă: x", Loc.Format("Status_InvalidPath", "x"));

            Loc.SetLanguage("ro");
            Assert.Equal(1, events);
            Loc.SetLanguage("fr");
            Assert.Equal("en", Loc.Language);
        }
        finally { Loc.CultureChanged -= handler; }
    }

    [Fact]
    public void Missing_key_is_visible_instead_of_crashing() => Assert.Equal("[Nope_Missing]", Loc.Get("Nope_Missing"));

    private static string AppFolder([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "Dubluri.App"));

    private static IEnumerable<string> AxamlFiles() =>
        Directory.EnumerateFiles(AppFolder(), "*.axaml", SearchOption.AllDirectories)
                 .Where(f => !f.Contains(@"\bin\") && !f.Contains(@"\obj\"));

    private static readonly string[] TextAttributes =
        { "Text", "Content", "Title", "Header", "Watermark", "PlaceholderText", "ToolTip.Tip", "Tag" };

    [Fact]
    public void Xaml_has_no_hard_coded_ui_text()
    {
        var offenders = new List<string>();
        foreach (string file in AxamlFiles())
            foreach (var element in XDocument.Load(file).Descendants())
            {
                foreach (var attribute in element.Attributes())
                {
                    if (!TextAttributes.Contains(attribute.Name.LocalName)) continue;
                    string value = attribute.Value.Trim();
                    if (value.Length > 0 && !value.StartsWith('{'))
                        offenders.Add($"{Path.GetFileName(file)}: <{element.Name.LocalName} {attribute.Name.LocalName}=\"{value}\">");
                }
                if (!element.HasElements)
                {
                    string inner = element.Value.Trim();
                    if (inner.Length > 0 && !inner.StartsWith('{'))
                        offenders.Add($"{Path.GetFileName(file)}: <{element.Name.LocalName}>{inner}</{element.Name.LocalName}>");
                }
            }
        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));
        Assert.NotEmpty(AxamlFiles());
    }

    [Fact]
    public void Every_key_used_in_xaml_exists()
    {
        var used = AxamlFiles()
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\{l:Tr\s+(?:Key=)?([A-Za-z0-9_]+)\s*\}").Select(m => m.Groups[1].Value))
            .Distinct().ToList();
        Assert.NotEmpty(used);
        var missing = used.Where(k => !En.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, "Unknown keys: " + string.Join(", ", missing));
    }

    private static List<string> Placeholders(string s) =>
        Regex.Matches(s, @"\{\d+(:[^}]*)?\}").Select(m => m.Value).Order().ToList();
}
