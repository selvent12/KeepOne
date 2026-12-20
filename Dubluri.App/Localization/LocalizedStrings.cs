using System.ComponentModel;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Dubluri.Core.Localization;

namespace Dubluri.App.Localization;

/// <summary>
/// Sursa de binding pentru toate textele din XAML: <c>Text="{l:Tr Cheie}"</c> se leaga la <c>LocalizedStrings.Instance[Cheie]</c>.
/// Cand limba se schimba, notificarea indexatorului actualizeaza live toate textele fara repornire.
/// </summary>
public sealed class LocalizedStrings : INotifyPropertyChanged
{
    public static readonly string[] IndexerNames = { "Item", "Item[]" };

    public static LocalizedStrings Instance { get; } = new();

    private LocalizedStrings() => Loc.CultureChanged += (_, _) =>
    {
        foreach (string name in IndexerNames) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public string this[string key] => Loc.Get(key);
}

/// <summary>Markup extension XAML: <c>{l:Tr Cheie}</c>.</summary>
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }

    public TrExtension(string key) => Key = key;

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding("[" + Key + "]") { Source = LocalizedStrings.Instance, Mode = BindingMode.OneWay };
}
