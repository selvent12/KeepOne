using Dubluri.Core.Localization;
using Dubluri.Core.Platform;
using Dubluri.Core.Scanning;

namespace Dubluri.Core.Selection;

public enum KeepRule { PriorityLocation, Oldest, Newest, ShortestPath }

/// <summary>Rezultatul unei selectii pe folder.</summary>
public sealed record FolderSelectionResult(int Changed, int GroupsBlockedLastCopy, int ProtectedSkipped, int GroupsKeptOne = 0);

/// <summary>Aplica regulile de selectie. Regula de baza: in fiecare grup ramane cel putin o copie neselectata.</summary>
public sealed class SelectionManager
{
    public static string LastCopyMessage => Loc.Get("Selection_LastCopy");
    public static string ProtectedMessage => Loc.Get("Selection_Protected");

    private readonly IReadOnlyList<DuplicateGroup> _groups;
    private readonly IPathResolver _resolver;

    public SelectionManager(IReadOnlyList<DuplicateGroup> groups, IPathResolver resolver)
    {
        _groups = groups;
        _resolver = resolver;
    }

    /// <summary>Selectie individuala. false = refuzata, cu motivul in reason.</summary>
    public bool TrySetSelected(DuplicateFile file, bool selected, out string? reason)
    {
        reason = null;
        if (!selected)
        {
            file.IsSelected = false;
            return true;
        }
        if (file.IsProtected)
        {
            reason = ProtectedMessage;
            return false;
        }
        if (file.Group.Files.All(f => f == file || f.IsSelected))
        {
            reason = LastCopyMessage;
            return false;
        }
        file.IsSelected = true;
        return true;
    }

    /// <summary>
    /// Selecteaza dublurile din folder (si subfoldere). Un grup in care selectia ar cuprinde toate
    /// copiile ramane neschimbat si e numarat in GroupsBlockedLastCopy. Cu keepOneRule, daca toate
    /// copiile grupului sunt in folder, se pastreaza una dupa regula si restul se selecteaza.
    /// </summary>
    public FolderSelectionResult SelectFolder(string folder, KeepRule? keepOneRule = null, IReadOnlyList<string>? priorityLocations = null)
    {
        var folderForms = ResolveFolderForms(folder);
        IReadOnlyList<List<string>> priorityForms = priorityLocations == null ? Array.Empty<List<string>>() : BuildPriorityForms(priorityLocations);
        int changed = 0, blocked = 0, protectedSkipped = 0, keptOne = 0;
        foreach (var group in _groups)
        {
            var inFolder = group.Files.Where(f => MatchesFolder(f.Path, folderForms)).ToList();
            if (inFolder.Count == 0) continue;

            protectedSkipped += inFolder.Count(f => f.IsProtected);
            var toSelect = inFolder.Where(f => !f.IsProtected && !f.IsSelected).ToList();
            if (toSelect.Count == 0) continue;

            if (group.Files.All(f => f.IsSelected || toSelect.Contains(f)))
            {
                // o copie din afara folderului, deja bifata, ramane decizia utilizatorului: grupul e blocat
                if (keepOneRule is not KeepRule rule || inFolder.Count != group.Files.Count)
                {
                    blocked++;
                    continue;
                }
                var keeper = ChooseKeeper(group, rule, priorityForms);
                keeper.IsSelected = false;
                toSelect.Remove(keeper);
                keptOne++;
            }
            foreach (var file in toSelect) file.IsSelected = true;
            changed += toSelect.Count;
        }
        return new FolderSelectionResult(changed, blocked, protectedSkipped, keptOne);
    }

    public int DeselectFolder(string folder)
    {
        var folderForms = ResolveFolderForms(folder);
        int changed = 0;
        foreach (var file in _groups.SelectMany(g => g.Files).Where(f => f.IsSelected && MatchesFolder(f.Path, folderForms)))
        {
            file.IsSelected = false;
            changed++;
        }
        return changed;
    }

    public void ClearAll()
    {
        foreach (var file in _groups.SelectMany(g => g.Files)) file.IsSelected = false;
    }

    /// <summary>
    /// Auto-selectie: in fiecare grup se pastreaza o copie dupa regula, restul se selecteaza.
    /// Daca grupul are copii protejate, acestea sunt cele pastrate.
    /// </summary>
    public void ApplyRule(KeepRule rule, IReadOnlyList<string> priorityLocations)
    {
        var priorityForms = BuildPriorityForms(priorityLocations);
        foreach (var group in _groups)
        {
            var keeper = group.HasProtectedCopy ? null : ChooseKeeper(group, rule, priorityForms);
            foreach (var file in group.Files)
                file.IsSelected = !file.IsProtected && file != keeper;
        }
    }

    private DuplicateFile ChooseKeeper(DuplicateGroup group, KeepRule rule, IReadOnlyList<List<string>> priorityForms)
    {
        IEnumerable<DuplicateFile> ordered = rule switch
        {
            KeepRule.Oldest => group.Files.OrderBy(f => f.LastWriteUtc).ThenBy(f => f.Path.Length).ThenBy(f => f.Path, _resolver.Comparer),
            KeepRule.Newest => group.Files.OrderByDescending(f => f.LastWriteUtc).ThenBy(f => f.Path.Length).ThenBy(f => f.Path, _resolver.Comparer),
            KeepRule.ShortestPath => group.Files.OrderBy(f => f.Path.Length).ThenBy(f => f.Path, _resolver.Comparer),
            _ => group.Files.OrderBy(f => PriorityIndex(f, priorityForms)).ThenBy(f => f.Path.Length).ThenBy(f => f.Path, _resolver.Comparer),
        };
        return ordered.First();
    }

    private int PriorityIndex(DuplicateFile file, IReadOnlyList<List<string>> priorityForms)
    {
        for (int i = 0; i < priorityForms.Count; i++)
            if (MatchesFolder(file.Path, priorityForms[i])) return i;
        return int.MaxValue;
    }

    private List<List<string>> BuildPriorityForms(IReadOnlyList<string> priorityLocations)
    {
        var result = new List<List<string>>(priorityLocations.Count);
        foreach (string location in priorityLocations)
        {
            try { result.Add(ResolveFolderForms(location)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                result.Add(new List<string>());
            }
        }
        return result;
    }

    private List<string> ResolveFolderForms(string folder)
    {
        var forms = new List<string> { _resolver.Normalize(folder) };
        try
        {
            string? real = _resolver.ResolveReal(folder);
            if (real != null && !forms.Contains(real, _resolver.Comparer)) forms.Add(real);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // ramane forma lexicala normalizata
        }
        return forms;
    }

    private bool MatchesFolder(string filePath, IReadOnlyList<string> folderForms)
    {
        foreach (string form in folderForms)
            if (_resolver.IsSameOrChild(filePath, form)) return true;
        return false;
    }
}
