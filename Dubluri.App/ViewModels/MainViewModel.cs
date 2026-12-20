using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dubluri.Core.Deletion;
using Dubluri.Core.Localization;
using Dubluri.Core.Protection;
using Dubluri.Core.Scanning;
using Dubluri.Core.Selection;
using Dubluri.Core.Settings;

namespace Dubluri.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly HashSet<string> Previewable = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp" };
    private const long MaxPreviewBytes = 100L * 1024 * 1024;

    private readonly PlatformServices _platform;
    private readonly SettingsStore _store;
    private readonly HashCache _cache;
    private readonly DispatcherTimer _progressTimer;
    private readonly DispatcherTimer _filterTimer;

    private AppSettings _settings;
    private List<DuplicateGroup> _groups = new();
    private readonly Dictionary<DuplicateFile, FileRow> _fileRows = new();
    private readonly Dictionary<DuplicateGroup, GroupRow> _groupRows = new();
    private SelectionManager? _selection;
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _workDone;
    private volatile ScanProgress? _latestScan;
    private volatile DeletionProgress? _latestDelete;
    private int _previewVersion;
    private Func<string>? _progressFormatter;
    private Func<string>? _statusFormatter;
    private Func<string>? _summaryFormatter;
    private DeletionReport? _lastReport;
    private string? _previewNoteKey;

    public MainViewModel(PlatformServices platform, SettingsStore store)
    {
        _platform = platform;
        _store = store;
        _settings = store.Load();
        if (!string.IsNullOrWhiteSpace(_settings.Language))
            Loc.SetLanguage(_settings.Language);
        _cache = new HashCache(store.CacheFile, platform.Paths.Comparer, lazyLoad: true);

        ProtectedFolders = new ObservableCollection<string>(_settings.ProtectedFolders);
        SearchLocations = new ObservableCollection<string>(_settings.SearchLocations);
        ExcludedSubfolders = new ObservableCollection<string>(_settings.ExcludedSubfolders);

        _excludeSystemFolders = _settings.ExcludeSystemFolders;
        _includeProtectedInScan = _settings.IncludeProtectedInScan;
        _hideProtectedInResults = _settings.HideProtectedInResults;
        _keepOneOnFolderSelect = _settings.KeepOneOnFolderSelect;
        _presetImages = _settings.EnabledPresets.Contains("Imagini");
        _presetVideo = _settings.EnabledPresets.Contains("Video");
        _presetAudio = _settings.EnabledPresets.Contains("Audio");
        _presetDocuments = _settings.EnabledPresets.Contains("Documente");
        _allFiles = _settings.AllFiles;
        _customExtensions = _settings.CustomExtensions;
        _minSizeKb = _settings.MinSizeBytes <= 1 ? 0 : _settings.MinSizeBytes / 1024m;
        _maxParallelism = _settings.MaxParallelism;
        _deleteModeIndex = (int)_settings.DeleteMode;
        _quarantineFolder = _settings.QuarantineFolder;
        _settingsError = store.LoadError;
        _progressFormatter = () => Loc.Get("Progress_Ready");
        _progressText = _progressFormatter();
        _summaryFormatter = () => Loc.Get("Summary_NoScan");
        _summaryText = _summaryFormatter();

        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _progressTimer.Tick += (_, _) => ShowProgress();

        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _filterTimer.Tick += (_, _) =>
        {
            _filterTimer.Stop();
            RebuildRows();
        };

        Loc.CultureChanged += OnCultureChanged;
        RefreshProtectionStatus();
    }

    public void Dispose() => Loc.CultureChanged -= OnCultureChanged;

    public IUserDialogs Dialogs { get; set; } = null!;

    public ObservableCollection<string> ProtectedFolders { get; }
    public ObservableCollection<string> SearchLocations { get; }
    public ObservableCollection<string> ExcludedSubfolders { get; }
    public ObservableCollection<ScanIssue> Issues { get; } = new();
    public ObservableCollection<string> OperationLines { get; } = new();

    // ------------------------------------------------------------------ limba

    public bool IsEnglish
    {
        get => Loc.Language == "en";
        set
        {
            if (!value) return;
            Loc.SetLanguage("en");
            SaveSettings();
        }
    }

    public bool IsRomanian
    {
        get => Loc.Language == "ro";
        set
        {
            if (!value) return;
            Loc.SetLanguage("ro");
            SaveSettings();
        }
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsEnglish));
        OnPropertyChanged(nameof(IsRomanian));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(PauseButtonText));
        SettingsError = _store.LoadError;
        RefreshProtectionStatus();
        if (_groups.Count > 0)
        {
            foreach (var g in _groupRows.Values) g.Refresh();
            foreach (var f in _fileRows.Values) f.RefreshFormatting();
            UpdateSummary();
        }
        else if (_summaryFormatter != null)
        {
            SummaryText = _summaryFormatter();
        }
        if (IsBusy) ShowProgress();
        else if (_progressFormatter != null) ProgressText = _progressFormatter();
        if (_statusFormatter != null) StatusMessage = _statusFormatter();
        if (_previewNoteKey != null) PreviewNote = Loc.Get(_previewNoteKey);
        if (Issues.Count > 0 || IssuesSummary.Length > 0) ShowIssuesSummary();
        OnPropertyChanged(nameof(IssuesHeader));
        if (_lastReport != null) FillOperationLines(_lastReport);
    }

    // ------------------------------------------------------------------ proprietati

    [ObservableProperty] private string? _selectedProtected;
    [ObservableProperty] private string? _selectedLocation;
    [ObservableProperty] private string? _selectedExcluded;

    [ObservableProperty] private bool _excludeSystemFolders;
    [ObservableProperty] private bool _includeProtectedInScan;
    [ObservableProperty] private bool _presetImages;
    [ObservableProperty] private bool _presetVideo;
    [ObservableProperty] private bool _presetAudio;
    [ObservableProperty] private bool _presetDocuments;
    [ObservableProperty] private bool _allFiles;
    [ObservableProperty] private string _customExtensions = "";
    [ObservableProperty] private decimal? _minSizeKb;
    [ObservableProperty] private decimal? _maxParallelism;

    [ObservableProperty] private string? _missingProtectedText;
    [ObservableProperty] private string? _settingsError;
    [ObservableProperty] private bool _isBusy;

    /// <summary>Scanare in curs (butonul Pauza apare doar atunci, nu si la stergere).</summary>
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _isPaused;
    private PauseGate? _pause;

    public string PauseButtonText => Loc.Get(IsPaused ? "Action_Resume" : "Action_Pause");
    partial void OnIsPausedChanged(bool value) => OnPropertyChanged(nameof(PauseButtonText));
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _progressText;
    [ObservableProperty] private string _currentFile = "";
    [ObservableProperty] private int _activeTab;

    [ObservableProperty] private ObservableCollection<RowBase> _rows = new();
    [ObservableProperty] private RowBase? _selectedRow;
    [ObservableProperty] private string _summaryText;
    [ObservableProperty] private string _selectionText = "";
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private bool _hideProtectedInResults;
    [ObservableProperty] private bool _keepOneOnFolderSelect;
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] private int _ruleIndex;
    [ObservableProperty] private string _folderForSelection = "";
    [ObservableProperty] private Bitmap? _preview;
    [ObservableProperty] private string _previewNote = "";

    [ObservableProperty] private int _deleteModeIndex;
    [ObservableProperty] private string _quarantineFolder = "";
    [ObservableProperty] private bool _dryRun;
    [ObservableProperty] private bool _showElevate;
    [ObservableProperty] private string _issuesSummary = "";

    partial void OnIssuesSummaryChanged(string value) => OnPropertyChanged(nameof(IssuesHeader));

    public string IssuesHeader => Loc.Format("Issues_Header", IssuesSummary);
    public bool IsQuarantine => DeleteModeIndex == (int)DeleteMode.Quarantine;
    public bool HasResults => _groups.Count > 0;
    public string? SelectedPath => (SelectedRow as FileRow)?.Path;
    public bool HasSelectedFile => SelectedRow is FileRow;
    public string WindowTitle => Loc.Get(_platform.Elevation.IsElevated ? "App_TitleAdmin" : "App_Title");

    partial void OnDeleteModeIndexChanged(int value) => OnPropertyChanged(nameof(IsQuarantine));
    partial void OnFilterTextChanged(string value)
    {
        _filterTimer.Stop();
        _filterTimer.Start();
    }
    partial void OnSortIndexChanged(int value)
    {
        _filterTimer.Stop();
        RebuildRows();
    }
    partial void OnHideProtectedInResultsChanged(bool value)
    {
        _filterTimer.Stop();
        RebuildRows();
    }

    partial void OnSelectedRowChanged(RowBase? value)
    {
        OnPropertyChanged(nameof(SelectedPath));
        OnPropertyChanged(nameof(HasSelectedFile));
        _ = LoadPreviewAsync(value as FileRow);
    }

    private void SetProgress(Func<string> formatter)
    {
        _progressFormatter = formatter;
        ProgressText = formatter();
    }

    private void SetStatus(Func<string>? formatter)
    {
        _statusFormatter = formatter;
        StatusMessage = formatter == null ? "" : formatter();
    }

    private void SetSummary(Func<string> formatter)
    {
        _summaryFormatter = formatter;
        SummaryText = formatter();
    }

    // ------------------------------------------------------------------ setari

    public void SaveSettings()
    {
        var presets = new List<string>();
        if (PresetImages) presets.Add("Imagini");
        if (PresetVideo) presets.Add("Video");
        if (PresetAudio) presets.Add("Audio");
        if (PresetDocuments) presets.Add("Documente");

        decimal kb = Math.Clamp(MinSizeKb ?? 0, 0, 1_000_000_000m);
        _settings = new AppSettings
        {
            ProtectedFolders = ProtectedFolders.ToList(),
            SearchLocations = SearchLocations.ToList(),
            ExcludedSubfolders = ExcludedSubfolders.ToList(),
            ExcludeSystemFolders = ExcludeSystemFolders,
            IncludeProtectedInScan = IncludeProtectedInScan,
            HideProtectedInResults = HideProtectedInResults,
            KeepOneOnFolderSelect = KeepOneOnFolderSelect,
            EnabledPresets = presets,
            AllFiles = AllFiles,
            CustomExtensions = CustomExtensions ?? "",
            MinSizeBytes = kb <= 0 ? 1 : (long)(kb * 1024),
            MaxParallelism = (int)Math.Clamp(MaxParallelism ?? 2, 1, 16),
            DeleteMode = (DeleteMode)DeleteModeIndex,
            QuarantineFolder = QuarantineFolder ?? "",
            Language = Loc.Language,
        };
        // setari stricate la pornire: nu suprascriem fisierul pana nu confirma utilizatorul
        if (_store.LoadError != null) return;
        try { _store.Save(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string msg = ex.Message;
            SetStatus(() => Loc.Format("Status_CannotSaveSettings", msg));
        }
    }

    private ProtectionGuard NewGuard() => new(_platform.Paths, _platform.Identity, ProtectedFolders);

    private void RefreshProtectionStatus()
    {
        var missing = NewGuard().MissingFolders;
        MissingProtectedText = missing.Count == 0 ? null
            : Loc.Format("Banner_MissingProtected", string.Join(", ", missing));
    }

    [RelayCommand]
    private void RecheckProtected() => RefreshProtectionStatus();

    [RelayCommand]
    private void AcknowledgeSettingsError()
    {
        _store.AcknowledgeLoadError();
        SettingsError = null;
        SaveSettings();
    }

    /// <summary>Marcajele de protectie din rezultate nu mai sunt valabile dupa schimbarea listei.</summary>
    private void ProtectedListChanged()
    {
        SaveSettings();
        RefreshProtectionStatus();
        if (_groups.Count > 0)
        {
            SetGroups(new List<DuplicateGroup>());
            SetSummary(() => Loc.Get("Status_ProtectedChanged"));
        }
    }

    [RelayCommand]
    private async Task AddProtected()
    {
        string? folder = await Dialogs.PickFolderAsync(Loc.Get("Dialog_PickProtected"));
        if (folder == null || ProtectedFolders.Contains(folder, _platform.Paths.Comparer)) return;
        ProtectedFolders.Add(folder);
        ProtectedListChanged();
    }

    [RelayCommand]
    private async Task RemoveProtected()
    {
        if (SelectedProtected is not { } folder) return;
        if (!await Dialogs.ConfirmAsync(
                Loc.Get("Dialog_RemoveProtectedTitle"),
                Loc.Format("Dialog_RemoveProtectedMessage", folder),
                Loc.Get("Dialog_RemoveProtectedYes"),
                Loc.Get("Dialog_Cancel"),
                danger: true)) return;
        ProtectedFolders.Remove(folder);
        ProtectedListChanged();
    }

    [RelayCommand]
    private async Task AddLocation()
    {
        string? folder = await Dialogs.PickFolderAsync(Loc.Get("Dialog_PickLocation"));
        if (folder == null || SearchLocations.Contains(folder, _platform.Paths.Comparer)) return;
        SearchLocations.Add(folder);
        SaveSettings();
    }

    [RelayCommand]
    private void RemoveLocation()
    {
        if (SelectedLocation is { } folder) SearchLocations.Remove(folder);
        SaveSettings();
    }

    [RelayCommand]
    private void MoveLocationUp() => MoveLocation(-1);

    [RelayCommand]
    private void MoveLocationDown() => MoveLocation(1);

    private void MoveLocation(int delta)
    {
        if (SelectedLocation is not { } folder) return;
        int index = SearchLocations.IndexOf(folder), target = index + delta;
        if (index < 0 || target < 0 || target >= SearchLocations.Count) return;
        SearchLocations.Move(index, target);
        SelectedLocation = folder;
        SaveSettings();
    }

    [RelayCommand]
    private async Task AddExcluded()
    {
        string? folder = await Dialogs.PickFolderAsync(Loc.Get("Dialog_PickExcluded"));
        if (folder == null || ExcludedSubfolders.Contains(folder, _platform.Paths.Comparer)) return;
        ExcludedSubfolders.Add(folder);
        SaveSettings();
    }

    [RelayCommand]
    private void RemoveExcluded()
    {
        if (SelectedExcluded is { } folder) ExcludedSubfolders.Remove(folder);
        SaveSettings();
    }

    [RelayCommand]
    private void ClearCache()
    {
        _cache.Clear();
        SetStatus(() => Loc.Get("Status_CacheCleared"));
        SetProgress(() => Loc.Get("Status_CacheCleared"));
    }

    // ------------------------------------------------------------------ scanare

    [RelayCommand]
    private async Task StartScan()
    {
        if (IsBusy) return;
        SaveSettings();
        if (SearchLocations.Count == 0 && !(IncludeProtectedInScan && ProtectedFolders.Count > 0))
        {
            await Dialogs.ShowAsync(Loc.Get("Dialog_MissingLocationsTitle"), Loc.Get("Dialog_MissingLocationsMessage"));
            return;
        }
        if (!AllFiles && !PresetImages && !PresetVideo && !PresetAudio && !PresetDocuments && !FileFilter.ParseCustom(CustomExtensions).Any())
        {
            await Dialogs.ShowAsync(Loc.Get("Dialog_MissingFilterTitle"), Loc.Get("Dialog_MissingFilterMessage"));
            return;
        }

        RefreshProtectionStatus();
        Issues.Clear();
        ShowElevate = false;
        IssuesSummary = "";
        SetGroups(new List<DuplicateGroup>());
        BeginWork(() => Loc.Get("Progress_Searching"));

        var settings = _settings;
        var guard = NewGuard();
        var service = new ScanService(_platform.Paths, _platform.Identity, _platform.SystemFolders);
        var token = _cts!.Token;
        var progress = new LatestProgress<ScanProgress>(p => _latestScan = p);
        var pause = _pause = new PauseGate();
        IsPaused = false;
        IsScanning = true;
        try
        {
            var result = await Task.Run(() => service.Run(settings, guard, _cache, progress, token, pause));
            await Task.Run(_cache.Save);
            SetGroups(result.Groups);
            foreach (var issue in result.Issues) Issues.Add(issue);
            ShowIssuesSummary();
            long filesScanned = result.FilesScanned;
            int groupCount = _groups.Count;
            long recoverable = _groups.Sum(g => g.RecoverableBytes);
            SetProgress(() => Loc.Format("Progress_ScanDone", filesScanned, groupCount, Format.Size(recoverable)));
            ActiveTab = 1;
        }
        catch (OperationCanceledException)
        {
            try { await Task.Run(_cache.Save); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* ignoram eroarea la anulare */ }
            SetProgress(() => Loc.Get("Progress_ScanCancelled"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string msg = ex.Message;
            SetProgress(() => Loc.Format("Progress_ScanStopped", msg));
        }
        finally
        {
            IsScanning = false;
            IsPaused = false;
            _pause = null;
            pause.Dispose();
            EndWork();
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel(); // merge si in pauza: asteptarea se intrerupe

    /// <summary>Pauza / Continua pentru comparatie. In pauza nu se citeste nimic de pe disc.</summary>
    [RelayCommand]
    private void TogglePause()
    {
        if (_pause == null) return;
        if (_pause.IsPaused) _pause.Resume(); else _pause.Pause();
        IsPaused = _pause.IsPaused;
        ShowProgress();
    }

    public Task WaitWorkFinishedAsync() => _workDone?.Task ?? Task.CompletedTask;

    public void CleanupOnClose()
    {
        _progressTimer.Stop();
        _filterTimer.Stop();
        SaveSettings();
        var old = Preview;
        Preview = null;
        if (old != null) Dispatcher.UIThread.Post(old.Dispose, DispatcherPriority.Background);
        foreach (var row in _fileRows.Values) row.Dispose();
        _fileRows.Clear();
    }

    private void BeginWork(Func<string> text)
    {
        _cts = new CancellationTokenSource();
        _workDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _latestScan = null;
        _latestDelete = null;
        IsBusy = true;
        IsIndeterminate = true;
        ProgressValue = 0;
        SetProgress(text);
        CurrentFile = "";
        _progressTimer.Start();
    }

    private void EndWork()
    {
        _progressTimer.Stop();
        IsBusy = false;
        IsIndeterminate = false;
        CurrentFile = "";
        _cts?.Dispose();
        _cts = null;
        _workDone?.TrySetResult();
    }

    private void ShowProgress()
    {
        if (_latestDelete is { } d)
        {
            IsIndeterminate = false;
            ProgressValue = d.Total == 0 ? 0 : 100.0 * d.Done / d.Total;
            ProgressText = Loc.Format("Progress_ProcessingStep", d.Done, d.Total);
            CurrentFile = d.CurrentPath;
            return;
        }
        if (_latestScan is not { } s) return;
        CurrentFile = s.CurrentPath ?? "";
        string paused = IsPaused ? Loc.Get("Progress_PausedSuffix") : "";
        switch (s.Stage)
        {
            case ScanStage.Enumerating:
                IsIndeterminate = true;
                ProgressText = Loc.Format("Progress_Enumerating", s.Done, paused);
                break;
            case ScanStage.PartialHash:
                IsIndeterminate = false;
                ProgressValue = s.Total == 0 ? 0 : 100.0 * s.Done / s.Total;
                ProgressText = Loc.Format("Progress_PartialHash", s.Done, s.Total, paused);
                break;
            case ScanStage.FullHash:
                IsIndeterminate = false;
                ProgressValue = s.Total == 0 ? 0 : 100.0 * s.Done / s.Total;
                ProgressText = Loc.Format("Progress_FullHash", s.Done, s.Total, paused);
                break;
            default:
                IsIndeterminate = true;
                ProgressText = Loc.Get("Progress_Finalizing");
                break;
        }
    }

    private void ShowIssuesSummary()
    {
        int denied = Issues.Count(i => i.IsAccessDenied);
        IssuesSummary = Issues.Count == 0
            ? Loc.Get("Issues_None")
            : Loc.Format("Issues_Summary", Issues.Count, denied);
        ShowElevate = denied > 0 && !_platform.Elevation.IsElevated;
    }

    [RelayCommand]
    private async Task RestartElevated()
    {
        if (!await Dialogs.ConfirmAsync(
                Loc.Get("Dialog_ElevateTitle"),
                Loc.Get("Dialog_ElevateMessage"),
                Loc.Get("Dialog_ElevateYes"),
                Loc.Get("Dialog_Cancel"),
                danger: false))
            return;
        SaveSettings();
        if (_platform.Elevation.RestartElevated(_store.Directory))
            (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    // ------------------------------------------------------------------ rezultate

    private void SetGroups(List<DuplicateGroup> groups)
    {
        _filterTimer.Stop();
        foreach (var row in _fileRows.Values) row.Dispose();
        _groups = groups;
        _fileRows.Clear();
        _groupRows.Clear();
        for (int i = 0; i < groups.Count; i++)
        {
            _groupRows[groups[i]] = new GroupRow(groups[i], i + 1);
            foreach (var file in groups[i].Files) _fileRows[file] = new FileRow(file, this);
        }
        _selection = new SelectionManager(_groups, _platform.Paths);
        OnPropertyChanged(nameof(HasResults));
        RebuildRows();
        UpdateSummary();
    }

    private void RebuildRows()
    {
        IEnumerable<DuplicateGroup> query = _groups;
        string text = (FilterText ?? "").Trim();
        if (text.Length > 0)
            query = query.Where(g => VisibleFiles(g).Any(f => f.Path.Contains(text, StringComparison.OrdinalIgnoreCase)));

        query = SortIndex switch
        {
            1 => query.OrderByDescending(g => g.Files.Count).ThenByDescending(g => g.RecoverableBytes),
            2 => query.OrderBy(g => System.IO.Path.GetDirectoryName(g.Files[0].Path), _platform.Paths.Comparer),
            _ => query.OrderByDescending(g => g.RecoverableBytes),
        };

        var rows = new List<RowBase>();
        foreach (var group in query)
        {
            // grup doar cu copii protejate: nu are nimic de eliminat, deci dispare cand ele sunt ascunse
            var visible = VisibleFiles(group).ToList();
            if (visible.Count == 0) continue;
            rows.Add(_groupRows[group]);
            rows.AddRange(visible.Select(f => _fileRows[f]));
        }
        Rows = new ObservableCollection<RowBase>(rows);
    }

    private IEnumerable<DuplicateFile> VisibleFiles(DuplicateGroup group) =>
        HideProtectedInResults ? group.Files.Where(f => !f.IsProtected) : group.Files;

    private void UpdateSummary()
    {
        if (_groups.Count == 0)
        {
            SetSummary(() => Loc.Get("Summary_NoResults"));
            SelectionText = "";
            return;
        }
        SetSummary(() => Loc.Format("Summary_Groups", _groups.Count, Format.Size(_groups.Sum(g => g.RecoverableBytes))));
        var selected = _groups.SelectMany(g => g.Files).Where(f => f.IsSelected).ToList();
        SelectionText = Loc.Format("Summary_Selected", selected.Count, Format.Size(selected.Sum(f => f.Size)));
    }

    public void RequestSelection(FileRow row, bool selected)
    {
        if (_selection == null) return;
        if (_selection.TrySetSelected(row.File, selected, out string? reason))
        {
            SetStatus(null);
            UpdateSummary();
            return;
        }
        SetStatus(reason == null ? null : () => reason);
        // bifa a fost deja schimbata de control: o readucem dupa terminarea evenimentului
        Dispatcher.UIThread.Post(row.RefreshSelection);
    }

    [RelayCommand]
    private void ApplyRule()
    {
        if (_selection == null) return;
        var rule = (KeepRule)RuleIndex;
        _selection.ApplyRule(rule, SearchLocations.ToList());
        SetStatus(() => Loc.Get("Status_RuleApplied"));
        UpdateSummary();
    }

    [RelayCommand]
    private void ClearSelection()
    {
        _selection?.ClearAll();
        SetStatus(null);
        UpdateSummary();
    }

    [RelayCommand]
    private async Task PickSelectionFolder()
    {
        string? folder = await Dialogs.PickFolderAsync(Loc.Get("Dialog_PickSelectionFolder"));
        if (folder != null) FolderForSelection = folder;
    }

    [RelayCommand]
    private void UseFolderOfSelectedFile()
    {
        if (SelectedPath is { } path) FolderForSelection = System.IO.Path.GetDirectoryName(path) ?? "";
    }

    [RelayCommand]
    private void SelectFolder()
    {
        if (_selection == null || string.IsNullOrWhiteSpace(FolderForSelection)) return;
        string folder = FolderForSelection.Trim().Trim('"');
        FolderSelectionResult result;
        try
        {
            result = _selection.SelectFolder(folder, KeepOneOnFolderSelect ? (KeepRule)RuleIndex : null, SearchLocations.ToList());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            string msg = ex.Message;
            SetStatus(() => Loc.Format("Status_InvalidPath", msg));
            return;
        }
        var captured = result;
        SetStatus(() =>
        {
            string message = Loc.Format("Status_SelectFolderCount", captured.Changed);
            if (captured.GroupsKeptOne > 0)
                message += " " + Loc.Format("Status_SelectFolderKeptOne", captured.GroupsKeptOne);
            if (captured.GroupsBlockedLastCopy > 0)
                message += " " + Loc.Format("Status_SelectFolderBlocked", captured.GroupsBlockedLastCopy);
            if (captured.ProtectedSkipped > 0)
                message += " " + Loc.Format("Status_SelectFolderProtected", captured.ProtectedSkipped);
            return message;
        });
        UpdateSummary();
    }

    [RelayCommand]
    private void DeselectFolder()
    {
        if (_selection == null || string.IsNullOrWhiteSpace(FolderForSelection)) return;
        string folder = FolderForSelection.Trim().Trim('"');
        int changed;
        try
        {
            changed = _selection.DeselectFolder(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            string msg = ex.Message;
            SetStatus(() => Loc.Format("Status_InvalidPath", msg));
            return;
        }
        SetStatus(() => Loc.Format("Status_DeselectFolderCount", changed));
        UpdateSummary();
    }

    [RelayCommand]
    private void RevealSelected()
    {
        if (SelectedPath is not { } path) return;
        try { _platform.Shell.RevealInFileManager(path); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            string msg = ex.Message;
            SetStatus(() => Loc.Format("Status_CannotReveal", msg));
        }
    }

    private static readonly HashSet<string> Playable = new(
        FilePresets.All["Video"].Select(e => "." + e), StringComparer.OrdinalIgnoreCase);

    public static bool IsVideo(string path) => Playable.Contains(System.IO.Path.GetExtension(path));

    /// <summary>Dublu-clic pe un fisier video din rezultate: il porneste cu playerul implicit. Doar citire, nu modifica nimic.</summary>
    [RelayCommand]
    private void OpenFile(FileRow? row)
    {
        if (row == null || !IsVideo(row.Path)) return;
        if (!File.Exists(row.Path))
        {
            string missingPath = row.Path;
            SetStatus(() => Loc.Format("Status_FileMissing", missingPath));
            return;
        }
        try { _platform.Shell.OpenWithDefaultApp(row.Path); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            string msg = ex.Message;
            SetStatus(() => Loc.Format("Status_CannotOpenFile", msg));
        }
    }

    private async Task LoadPreviewAsync(FileRow? row)
    {
        int version = ++_previewVersion;
        var old = Preview;
        Preview = null;
        if (old != null) Dispatcher.UIThread.Post(old.Dispose, DispatcherPriority.Background);
        _previewNoteKey = null;
        PreviewNote = "";
        if (row == null) return;

        if (!Previewable.Contains(System.IO.Path.GetExtension(row.Path)))
        {
            _previewNoteKey = IsVideo(row.Path) ? "Preview_VideoHint" : "Preview_Unsupported";
            PreviewNote = Loc.Get(_previewNoteKey);
            return;
        }
        if (row.File.Size > MaxPreviewBytes)
        {
            _previewNoteKey = "Preview_TooLarge";
            PreviewNote = Loc.Get(_previewNoteKey);
            return;
        }
        try
        {
            string path = row.Path;
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, 420);
            });
            if (version == _previewVersion) Preview = bitmap;
            else bitmap.Dispose();
        }
        catch (Exception)
        {
            if (version == _previewVersion)
            {
                _previewNoteKey = "Preview_Error";
                PreviewNote = Loc.Get(_previewNoteKey);
            }
        }
    }

    [RelayCommand]
    private async Task ExportReport()
    {
        if (_groups.Count == 0) return;
        string? file = await Dialogs.PickSaveFileAsync(Loc.Get("Export_Title"), Loc.Get("Export_DefaultFileName"));
        if (file == null) return;
        try
        {
            var groups = _groups;
            await Task.Run(() => ReportExporter.Write(groups, file));
            SetStatus(() => Loc.Format("Status_ReportSaved", file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowAsync(Loc.Get("Export_FailedTitle"), ex.Message);
        }
    }

    // ------------------------------------------------------------------ stergere

    [RelayCommand]
    private async Task ExecuteDeletion()
    {
        if (IsBusy) return;
        SaveSettings();

        var selected = _groups.SelectMany(g => g.Files).Where(f => f.IsSelected).ToList();
        if (selected.Count == 0)
        {
            await Dialogs.ShowAsync(Loc.Get("Dialog_NothingSelectedTitle"), Loc.Get("Dialog_NothingSelectedMessage"));
            return;
        }
        if (SettingsError != null)
        {
            await Dialogs.ShowAsync(Loc.Get("Dialog_DeletionBlockedTitle"), Loc.Get("Dialog_DeletionBlockedSettings"));
            return;
        }
        RefreshProtectionStatus();
        if (MissingProtectedText != null)
        {
            await Dialogs.ShowAsync(Loc.Get("Dialog_DeletionBlockedTitle"), MissingProtectedText);
            return;
        }

        var mode = (DeleteMode)DeleteModeIndex;
        if (mode == DeleteMode.Quarantine && string.IsNullOrWhiteSpace(QuarantineFolder))
        {
            await Dialogs.ShowAsync(Loc.Get("Dialog_MissingQuarantineTitle"), Loc.Get("Dialog_MissingQuarantineMessage"));
            return;
        }

        if (!DryRun)
        {
            string where = mode switch
            {
                DeleteMode.RecycleBin => Loc.Get("Dialog_WhereRecycleBin"),
                DeleteMode.Quarantine => Loc.Format("Dialog_WhereQuarantine", QuarantineFolder),
                _ => Loc.Get("Dialog_WherePermanent"),
            };
            if (!await Dialogs.ConfirmAsync(
                    Loc.Get("Dialog_ConfirmTitle"),
                    Loc.Format("Dialog_ConfirmMessage", selected.Count, Format.Size(selected.Sum(f => f.Size)), where),
                    Loc.Get("Dialog_ConfirmYes"),
                    Loc.Get("Dialog_Cancel"),
                    danger: mode == DeleteMode.Permanent))
                return;
            if (mode == DeleteMode.Permanent
                && !await Dialogs.ConfirmAsync(
                    Loc.Get("Dialog_PermanentWarnTitle"),
                    Loc.Get("Dialog_PermanentWarnMessage"),
                    Loc.Get("Dialog_PermanentWarnYes"),
                    Loc.Get("Dialog_Cancel"),
                    danger: true))
                return;
        }

        string logFile = System.IO.Path.Combine(_store.LogDirectory, $"operatii-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        var request = new DeletionRequest(_groups, mode, QuarantineFolder, DryRun);
        var guard = NewGuard();

        BeginWork(() => Loc.Get(request.DryRun ? "Progress_Simulating" : "Progress_Processing"));
        var token = _cts!.Token;
        var progress = new LatestProgress<DeletionProgress>(p => _latestDelete = p);
        try
        {
            var report = await Task.Run(() =>
            {
                using var log = new OperationLog(logFile);
                return new DeletionService(guard, _platform.Trash, _platform.Identity, _platform.Paths, log).Execute(request, progress, token);
            });
            ApplyReport(report, logFile);
            if (report.Count(OperationResult.Done) > 0)
            {
                try { await Task.Run(_cache.Save); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nu blocam raportul */ }
            }
            if (report.WasCancelled)
            {
                SetProgress(() => Loc.Format("Progress_DeleteCancelledResult",
                    report.Count(OperationResult.Done), Format.Size(report.FreedBytes),
                    report.Count(OperationResult.Refused), report.Count(OperationResult.Failed)));
                await RescanHintAsync();
            }
        }
        catch (OperationCanceledException)
        {
            SetProgress(() => Loc.Format("Progress_DeleteCancelledLog", logFile));
            await RescanHintAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string msg = ex.Message;
            SetProgress(() => Loc.Format("Progress_DeleteStopped", msg));
        }
        finally
        {
            EndWork();
        }
    }

    private Task RescanHintAsync() => Dialogs.ShowAsync(Loc.Get("Dialog_CancelledTitle"), Loc.Get("Dialog_CancelledMessage"));

    private void ApplyReport(DeletionReport report, string logFile)
    {
        _lastReport = report;
        FillOperationLines(report);

        int done = report.Count(OperationResult.Done), simulated = report.Count(OperationResult.Simulated),
            refused = report.Count(OperationResult.Refused), failed = report.Count(OperationResult.Failed);

        if (done > 0)
        {
            foreach (var op in report.Operations.Where(o => o.Result == OperationResult.Done))
            {
                _cache.Remove(op.File.Path);
                op.File.Group.Files.Remove(op.File);
            }
            var remaining = _groups.Where(g => g.Files.Count > 1).ToList();
            SetGroups(remaining);
        }

        bool dryRun = DryRun;
        long freedBytes = report.FreedBytes;
        SetProgress(() => dryRun
            ? Loc.Format("Progress_DryRunResult", simulated, refused)
            : Loc.Format("Progress_DeleteResult", done, Format.Size(freedBytes), refused, failed));
        SetStatus(() => Loc.Format("Status_LogPath", logFile));
        UpdateSummary();
        if (refused + failed > 0 || dryRun) ActiveTab = 2;
    }

    private void FillOperationLines(DeletionReport report)
    {
        OperationLines.Clear();
        foreach (var op in report.Operations)
            OperationLines.Add($"{Label(op.Result)}  {op.File.Path}  –  {op.Message}");
    }

    private static string Label(OperationResult r) => r switch
    {
        OperationResult.Done => Loc.Get("OpLabel_Done"),
        OperationResult.Simulated => Loc.Get("OpLabel_Simulated"),
        OperationResult.Refused => Loc.Get("OpLabel_Refused"),
        _ => Loc.Get("OpLabel_Failed"),
    };

    [RelayCommand]
    private async Task PickQuarantine()
    {
        string? folder = await Dialogs.PickFolderAsync(Loc.Get("Dialog_PickQuarantine"));
        if (folder != null) QuarantineFolder = folder;
    }

    /// <summary>Retine doar ultima valoare; interfata o afiseaza periodic, ca sa nu fie inundata.</summary>
    private sealed class LatestProgress<T> : IProgress<T>
    {
        private readonly Action<T> _store;
        public LatestProgress(Action<T> store) => _store = store;
        public void Report(T value) => _store(value);
    }
}
