using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Dubluri.Core.Localization;
using Dubluri.Core.Scanning;

namespace Dubluri.App.ViewModels;

public abstract class RowBase : ObservableObject { }

/// <summary>Antetul unui grup de duplicate in lista de rezultate.</summary>
public sealed class GroupRow : RowBase
{
    public GroupRow(DuplicateGroup group, int number)
    {
        Group = group;
        Number = number;
    }

    public DuplicateGroup Group { get; }
    public int Number { get; }
    public string Title => Loc.Format("Group_Title", Number, Group.Files.Count, Format.Size(Group.FileSize), Format.Size(Group.RecoverableBytes));
    public bool HasProtected => Group.HasProtectedCopy;

    public void Refresh() => OnPropertyChanged(nameof(Title));
}

/// <summary>Un fisier din rezultate. Selectia trece prin SelectionManager, care poate refuza.</summary>
public sealed class FileRow : RowBase, IDisposable
{
    private readonly DuplicateFile _file;
    private readonly MainViewModel _owner;

    public FileRow(DuplicateFile file, MainViewModel owner)
    {
        _file = file;
        _owner = owner;
        file.PropertyChanged += OnFileChanged;
    }

    public DuplicateFile File => _file;
    public string Path => _file.Path;
    public string SizeText => Format.Size(_file.Size);
    public string DateText => _file.LastWriteUtc.ToLocalTime().ToString("g", Loc.Culture);
    public string Location => _file.Location;
    public bool IsProtected => _file.IsProtected;
    public bool CanSelect => !_file.IsProtected;

    public bool IsSelected
    {
        get => _file.IsSelected;
        set
        {
            if (value != _file.IsSelected) _owner.RequestSelection(this, value);
        }
    }

    public void RefreshSelection() => OnPropertyChanged(nameof(IsSelected));

    public void RefreshFormatting()
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(DateText));
    }

    public void Dispose() => _file.PropertyChanged -= OnFileChanged;

    private void OnFileChanged(object? sender, PropertyChangedEventArgs e) => RefreshSelection();
}

public static class Format
{
    public static string Size(long bytes)
    {
        string[] units = { Loc.Get("Unit_Bytes"), "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} {units[0]}" : value.ToString("0.##", Loc.Culture) + " " + units[unit];
    }
}
