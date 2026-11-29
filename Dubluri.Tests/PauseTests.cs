using Dubluri.Core.Scanning;
using Dubluri.Platform.Windows;
using Xunit;

namespace Dubluri.Tests;

/// <summary>Butonul Pauza din comparatie: scanarea sta pe loc, continua corect, iar anularea merge si in pauza.</summary>
public sealed class PauseTests : IDisposable
{
    private readonly TempDir _t = new();
    private readonly WindowsPathResolver _resolver = new();
    private readonly NtfsFileIdentityService _identity = new();

    public void Dispose() => _t.Dispose();

    private List<DuplicateGroup> ScanAndFind(PauseGate pause, CancellationToken ct)
    {
        var issues = new List<ScanIssue>();
        var files = new FileScanner(_resolver).Scan(new ScanOptions
        {
            Roots = new[] { _t.Root },
            Filter = new FileFilter(true, Array.Empty<string>()),
            ExcludedFolders = Array.Empty<string>(),
            ExcludedFolderNames = Array.Empty<string>(),
        }, issues, null, ct, pause);
        return new DuplicateFinder(_identity, new HashCache(), 2).Find(files, _ => false, issues, null, ct, pause);
    }

    private void MakeDuplicates()
    {
        for (int i = 0; i < 5; i++)
        {
            _t.File($@"A\f{i}.jpg", "continut " + i);
            _t.File($@"B\copie {i}.jpg", "continut " + i);
        }
    }

    [Fact]
    public async Task Pauza_opreste_scanarea_si_continua_cu_rezultat_corect()
    {
        MakeDuplicates();
        using var pause = new PauseGate();
        pause.Pause();

        var task = Task.Run(() => ScanAndFind(pause, default));
        await Task.Delay(600);
        Assert.False(task.IsCompleted); // in pauza nu avanseaza

        pause.Resume();
        var groups = await task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(5, groups.Count);
        Assert.All(groups, g => Assert.Equal(2, g.Files.Count));
    }

    [Fact]
    public async Task Anularea_functioneaza_si_in_pauza()
    {
        MakeDuplicates();
        using var pause = new PauseGate();
        using var cts = new CancellationTokenSource();
        pause.Pause();

        var task = Task.Run(() => ScanAndFind(pause, cts.Token));
        await Task.Delay(300);
        cts.Cancel(); // fara Resume

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Fara_pauza_scanarea_merge_normal()
    {
        MakeDuplicates();
        using var pause = new PauseGate();
        Assert.False(pause.IsPaused);
        Assert.Equal(5, ScanAndFind(pause, default).Count);
    }
}
