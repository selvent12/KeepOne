using System.Buffers;
using Dubluri.Core.Localization;
using Dubluri.Core.Platform;
using Dubluri.Core.Protection;
using Dubluri.Core.Scanning;

namespace Dubluri.Core.Deletion;

public enum DeleteMode { RecycleBin, Quarantine, Permanent }

public enum OperationResult { Done, Simulated, Refused, Failed }

public sealed record DeletionRequest(IReadOnlyList<DuplicateGroup> Groups, DeleteMode Mode, string? QuarantineFolder, bool DryRun);

public sealed record FileOperation(DuplicateFile File, OperationResult Result, string Message);

public sealed record DeletionProgress(int Done, int Total, string CurrentPath);

public sealed class DeletionReport
{
    public List<FileOperation> Operations { get; } = new();
    public bool WasCancelled { get; internal set; }
    public int Count(OperationResult result) => Operations.Count(o => o.Result == result);
    public long FreedBytes => Operations.Where(o => o.Result == OperationResult.Done).Sum(o => o.File.Size);
}

/// <summary>
/// Singurul punct prin care se sterge ceva. Nu se bazeaza pe verificarile din interfata:
/// imediat inainte de fiecare fisier reverifica protectia, regula ultimei copii si continutul.
/// </summary>
public sealed class DeletionService
{
    // bucati mari: pe HDD, alternarea intre doua fisiere muta capul discului la fiecare bucata
    private const int CompareChunk = 32 * 1024 * 1024;

    private readonly ProtectionGuard _guard;
    private readonly ITrashService _trash;
    private readonly IFileIdentityService _identity;
    private readonly IPathResolver _resolver;
    private readonly OperationLog _log;

    public DeletionService(ProtectionGuard guard, ITrashService trash, IFileIdentityService identity, IPathResolver resolver, OperationLog log)
    {
        _guard = guard;
        _trash = trash;
        _identity = identity;
        _resolver = resolver;
        _log = log;
    }

    public DeletionReport Execute(DeletionRequest request, IProgress<DeletionProgress>? progress, CancellationToken ct)
    {
        var report = new DeletionReport();
        int total = request.Groups.Sum(g => g.Files.Count(f => f.IsSelected)), done = 0;
        string action = ActionName(request);

        string? quarantineProblem = CheckQuarantine(request);
        if (quarantineProblem == null) _guard.Refresh();
        long lastGuardRefresh = Environment.TickCount64;

        try
        {
            foreach (var group in request.Groups)
            {
                var selected = group.Files.Where(f => f.IsSelected).ToList();
                if (selected.Count == 0) continue;

                var keepers = group.Files.Where(f => !f.IsSelected).OrderByDescending(f => f.IsProtected).ToList();

                foreach (var file in selected)
                {
                    if (ct.IsCancellationRequested)
                    {
                        report.WasCancelled = true;
                        return report;
                    }
                    progress?.Report(new DeletionProgress(++done, total, file.Path));
                    if (ct.IsCancellationRequested)
                    {
                        report.WasCancelled = true;
                        return report;
                    }

                    string? refusal = quarantineProblem ?? CheckAllowed(file, keepers, request, ref lastGuardRefresh, ct);
                    if (refusal != null)
                    {
                        Record(report, file, action, OperationResult.Refused, refusal);
                        continue;
                    }
                    if (request.DryRun)
                    {
                        Record(report, file, action, OperationResult.Simulated, Loc.Get("Delete_SimulatedMessage"));
                        continue;
                    }
                    try
                    {
                        Perform(file, request);
                        Record(report, file, action, OperationResult.Done, "OK");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                                   or System.Runtime.InteropServices.COMException)
                    {
                        Record(report, file, action, OperationResult.Failed, ex.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            report.WasCancelled = true;
        }
        return report;
    }

    private static string ActionName(DeletionRequest r)
    {
        string name = r.Mode switch
        {
            DeleteMode.RecycleBin => Loc.Get("ActionName_RecycleBin"),
            DeleteMode.Quarantine => Loc.Get("ActionName_Quarantine"),
            _ => Loc.Get("ActionName_Permanent"),
        };
        return r.DryRun ? Loc.Format("ActionName_DryRun", name) : name;
    }

    private string? CheckQuarantine(DeletionRequest request)
    {
        if (request.Mode != DeleteMode.Quarantine) return null;
        if (string.IsNullOrWhiteSpace(request.QuarantineFolder)) return Loc.Get("Delete_RefuseNoQuarantine");
        if (File.Exists(request.QuarantineFolder)) return Loc.Get("Delete_RefuseQuarantineIsFile");
        _guard.Refresh();
        return _guard.IsProtected(request.QuarantineFolder) ? Loc.Get("Delete_RefuseQuarantineProtected") : null;
    }

    /// <summary>null = operatia e permisa; altfel motivul refuzului.</summary>
    private string? CheckAllowed(DuplicateFile file, List<DuplicateFile> keepers, DeletionRequest request, ref long lastGuardRefresh, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (lastGuardRefresh == 0 || _guard.HasMissingFolders || now - lastGuardRefresh >= 1000)
        {
            _guard.Refresh();
            lastGuardRefresh = now;
        }
        if (_guard.HasMissingFolders)
            return Loc.Format("Delete_RefuseMissingProtected", string.Join(", ", _guard.MissingFolders));

        if (file.IsProtected || _guard.IsProtected(file.Path))
            return Loc.Get("Delete_RefuseProtectedFile");

        if (request.Mode == DeleteMode.Quarantine && !string.IsNullOrWhiteSpace(request.QuarantineFolder))
        {
            if (_guard.IsProtected(request.QuarantineFolder))
                return Loc.Get("Delete_RefuseQuarantineProtected");
            if (IsInsideQuarantine(file.Path, request.QuarantineFolder))
                return Loc.Get("Delete_RefuseInsideQuarantine");
        }

        if (keepers.Count == 0)
            return Loc.Get("Delete_RefuseLastCopy");

        var info = new FileInfo(file.Path);
        if (!info.Exists) return Loc.Get("Delete_RefuseFileMissing");
        if (info.Length != file.Size || info.LastWriteTimeUtc != file.LastWriteUtc)
            return Loc.Get("Delete_RefuseFileModified");

        if (request.Mode == DeleteMode.RecycleBin && !_trash.CanTrash(file.Path, out string? reason))
            return reason ?? Loc.Get("Delete_RefuseCannotTrash");

        return HasVerifiedCopy(file, keepers, ct) ? null : Loc.Get("Delete_RefuseNoVerifiedCopy");
    }

    private bool IsInsideQuarantine(string filePath, string quarantineFolder)
    {
        if (_resolver.IsSameOrChild(filePath, quarantineFolder)) return true;
        try
        {
            string? realFile = _resolver.ResolveReal(filePath);
            string? realQuarantine = _resolver.ResolveReal(quarantineFolder);
            return realFile != null && realQuarantine != null && _resolver.IsSameOrChild(realFile, realQuarantine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private bool HasVerifiedCopy(DuplicateFile file, List<DuplicateFile> keepers, CancellationToken ct)
    {
        foreach (var keeper in keepers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (IsSamePhysicalFile(file.Path, keeper.Path)) continue;
                if (BytesEqual(file.Path, keeper.Path, ct)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // copia aceasta nu poate fi citita: incercam urmatoarea
            }
        }
        return false;
    }

    /// <summary>Hardlink sau alias (subst, junction) catre acelasi fisier nu conteaza drept copie separata.</summary>
    private bool IsSamePhysicalFile(string a, string b)
    {
        var idA = _identity.TryGetIdentity(a);
        var idB = _identity.TryGetIdentity(b);
        if (idA.HasValue && idB.HasValue) return idA.Value == idB.Value;

        string? realA = _resolver.ResolveReal(a), realB = _resolver.ResolveReal(b);
        return realA == null || realB == null || _resolver.Comparer.Equals(realA, realB);
    }

    public static bool BytesEqual(string a, string b, CancellationToken ct)
    {
        // bufferSize 1 = fara buffer intern: citirile mari merg direct in tampoanele de mai jos
        using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        if (fa.Length != fb.Length) return false;

        int chunk = (int)Math.Clamp(fa.Length, 1, CompareChunk);
        byte[] ba = ArrayPool<byte>.Shared.Rent(chunk);
        byte[] bb = ArrayPool<byte>.Shared.Rent(chunk);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int ra = fa.ReadAtLeast(ba.AsSpan(0, chunk), chunk, throwOnEndOfStream: false);
                int rb = fb.ReadAtLeast(bb.AsSpan(0, chunk), chunk, throwOnEndOfStream: false);
                if (ra != rb || !ba.AsSpan(0, ra).SequenceEqual(bb.AsSpan(0, rb))) return false;
                if (ra < chunk) return true;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(ba);
            ArrayPool<byte>.Shared.Return(bb);
        }
    }

    private void Perform(DuplicateFile file, DeletionRequest request)
    {
        switch (request.Mode)
        {
            case DeleteMode.RecycleBin:
                _trash.MoveToTrash(file.Path);
                break;
            case DeleteMode.Quarantine:
                string target = QuarantineTarget(request.QuarantineFolder!, file.Path);
                if (!_resolver.IsSameOrChild(target, request.QuarantineFolder!))
                    throw new InvalidOperationException(Loc.Get("Delete_ErrTargetOutsideQuarantine"));
                if (_guard.IsProtected(target))
                    throw new InvalidOperationException(Loc.Get("Delete_ErrTargetProtected"));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(file.Path, target, overwrite: false);
                break;
            case DeleteMode.Permanent:
                var attrs = File.GetAttributes(file.Path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file.Path, attrs & ~FileAttributes.ReadOnly);
                File.Delete(file.Path);
                break;
        }
    }

    /// <summary>D:\Poze\a.jpg -> carantina\D\Poze\a.jpg; structura de foldere se pastreaza pentru restaurare.</summary>
    public static string QuarantineTarget(string quarantine, string path)
    {
        string root = Path.GetPathRoot(path) ?? "";
        string rootName = string.Concat(root.Where(c => c != ':' && c != '?')).Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                .Replace(Path.DirectorySeparatorChar, '_').Replace(Path.AltDirectorySeparatorChar, '_');
        string relative = path[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string target = Path.Combine(quarantine, rootName.Length > 0 ? rootName : "radacina", relative);
        if (!File.Exists(target) && !Directory.Exists(target)) return target;

        string dir = Path.GetDirectoryName(target)!, name = Path.GetFileNameWithoutExtension(target), ext = Path.GetExtension(target);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    private void Record(DeletionReport report, DuplicateFile file, string action, OperationResult result, string message)
    {
        report.Operations.Add(new FileOperation(file, result, message));
        string status = result switch
        {
            OperationResult.Done => Loc.Get("LogStatus_Done"),
            OperationResult.Simulated => Loc.Get("LogStatus_Simulated"),
            OperationResult.Refused => Loc.Format("LogStatus_Refused", message),
            _ => Loc.Format("LogStatus_Failed", message),
        };
        _log.Write(file.Path, file.Group.Hash, action, status);
    }
}
