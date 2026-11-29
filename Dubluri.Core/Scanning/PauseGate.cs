namespace Dubluri.Core.Scanning;

/// <summary>
/// Pauza pentru scanare: firele de lucru se opresc la urmatorul punct de verificare (folder, fisier,
/// bloc citit) si asteapta fara sa consume procesor. Anularea functioneaza si in pauza.
/// </summary>
public sealed class PauseGate : IDisposable
{
    private readonly ManualResetEventSlim _open = new(initialState: true);

    public bool IsPaused => !_open.IsSet;

    public void Pause() => _open.Reset();

    public void Resume() => _open.Set();

    /// <summary>Asteapta cat timp e pauza; arunca OperationCanceledException daca se anuleaza intre timp.</summary>
    public void WaitIfPaused(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_open.IsSet) _open.Wait(ct);
    }

    public void Dispose() => _open.Dispose();
}
