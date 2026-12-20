using System.Collections.Concurrent;

namespace Dubluri.Core.Scanning;

/// <summary>Cache de hash-uri, cu cheia cale + marime + data modificarii.</summary>
public sealed class HashCache
{
    private const int FormatVersion = 1;

    private sealed record CachedEntry(long Size, long Ticks, string? Partial, string? Full);

    private readonly ConcurrentDictionary<string, CachedEntry> _entries;
    private readonly string? _file;
    private readonly object _loadLock = new();
    private volatile bool _loaded;

    public HashCache(string? file = null, StringComparer? pathComparer = null, bool lazyLoad = false)
    {
        _file = file;
        _entries = new ConcurrentDictionary<string, CachedEntry>(pathComparer ?? StringComparer.Ordinal);
        if (!lazyLoad) EnsureLoaded();
    }

    public int Count
    {
        get
        {
            EnsureLoaded();
            return _entries.Count;
        }
    }

    public string? GetPartial(ScannedFile f)
    {
        EnsureLoaded();
        return _entries.TryGetValue(f.Path, out var e) && e.Size == f.Size && e.Ticks == f.LastWriteUtc.Ticks ? e.Partial : null;
    }

    public string? GetFull(ScannedFile f)
    {
        EnsureLoaded();
        return _entries.TryGetValue(f.Path, out var e) && e.Size == f.Size && e.Ticks == f.LastWriteUtc.Ticks ? e.Full : null;
    }

    public void SetPartial(ScannedFile f, string hash)
    {
        EnsureLoaded();
        long ticks = f.LastWriteUtc.Ticks;
        _entries.AddOrUpdate(
            f.Path,
            _ => new CachedEntry(f.Size, ticks, hash, null),
            (_, existing) => existing.Size == f.Size && existing.Ticks == ticks
                ? existing with { Partial = hash }
                : new CachedEntry(f.Size, ticks, hash, null));
    }

    public void SetFull(ScannedFile f, string hash)
    {
        EnsureLoaded();
        long ticks = f.LastWriteUtc.Ticks;
        _entries.AddOrUpdate(
            f.Path,
            _ => new CachedEntry(f.Size, ticks, null, hash),
            (_, existing) => existing.Size == f.Size && existing.Ticks == ticks
                ? existing with { Full = hash }
                : new CachedEntry(f.Size, ticks, null, hash));
    }

    public void Remove(string path)
    {
        EnsureLoaded();
        _entries.TryRemove(path, out _);
    }

    public void Clear()
    {
        lock (_loadLock)
        {
            _loaded = true;
            _entries.Clear();
            if (_file != null && File.Exists(_file)) File.Delete(_file);
        }
    }

    public void Save()
    {
        if (_file == null) return;
        EnsureLoaded();
        var snapshot = _entries.ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        string tmp = _file + ".tmp";
        using (var writer = new BinaryWriter(File.Create(tmp)))
        {
            writer.Write(FormatVersion);
            writer.Write(snapshot.Length);
            foreach (var (path, entry) in snapshot)
            {
                writer.Write(path);
                writer.Write(entry.Size);
                writer.Write(entry.Ticks);
                writer.Write(entry.Partial ?? "");
                writer.Write(entry.Full ?? "");
            }
        }
        File.Move(tmp, _file, overwrite: true);
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_loadLock)
        {
            if (_loaded) return;
            Load();
            _loaded = true;
        }
    }

    private void Load()
    {
        if (_file == null || !File.Exists(_file)) return;
        try
        {
            using var reader = new BinaryReader(File.OpenRead(_file));
            if (reader.ReadInt32() != FormatVersion) return;
            int count = reader.ReadInt32();
            if (count < 0) return;
            for (int i = 0; i < count; i++)
            {
                string path = reader.ReadString();
                long size = reader.ReadInt64();
                long ticks = reader.ReadInt64();
                string partial = reader.ReadString(), full = reader.ReadString();
                _entries[path] = new CachedEntry(size, ticks, partial.Length > 0 ? partial : null, full.Length > 0 ? full : null);
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or UnauthorizedAccessException or FormatException or OutOfMemoryException)
        {
            _entries.Clear(); // cache stricat: se reconstruieste la scanare
        }
    }
}
