using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.State;
using SyncSamurai.Core.Vault;

using SyncSamurai.Protocol;

namespace SyncSamurai.Core.Execution;

/// <summary>Copying files and links, their permissions, and snapshots of the sources.</summary>
public sealed partial class Executor
{
    // ---------- copying ----------

    private string? CopyFile(SyncAction a, string targetFull, SyncResult result, CancellationToken ct)
    {
        Side srcSide = a.Target.Other();
        string srcFull = Path.Combine(Root(srcSide), a.RelPath);

        var srcNow = StatSide(srcSide, a.RelPath);
        if (srcNow is null || srcNow.IsDir || !Matches(srcNow, a.Source))
            return "source changed since Analyze";
        var dstNow = StatSide(a.Target, a.RelPath);
        if (!Matches(dstNow, a.Expected))
            return "destination changed since Analyze";

        // Files can grow and drives fill up while a run is going, so the limit is held file by file too.
        if (FreeSpace.Volume(Root(a.Target)) is { } v && !StorageLimit.Allows(v.Total, v.Free, srcNow.Size, _job.MaxFillPercent))
            throw new IOException(StorageLimit.Refusal($"the {a.Target} drive", v.Total, v.Free, srcNow.Size, _job.MaxFillPercent));

        CreateParents(a.Target, targetFull);
        bool vault = _vaultSide == a.Target;

        string tmp = SafeFiles.TempFor(targetFull, PathFilter.TempSuffix);
        string? how;
        try
        {
            string readFrom = srcFull;
            if (_job.SnapshotBeforeSync && _shadows.MapPath(srcFull, out _) is { } snapPath) readFrom = snapPath;

            how = CopyContent(readFrom, srcFull, tmp, srcNow, vault, ct, out string? lockedWhy,
                _hooks?.FileProgress is { } report ? done => report(a, done) : null);
            if (lockedWhy is not null) return lockedWhy;

            var srcInfo = new FileInfo(srcFull);
            File.SetAttributes(tmp, FileAttributes.Normal);
            File.SetLastWriteTimeUtc(tmp, new DateTime(srcNow.MtimeTicksUtc, DateTimeKind.Utc));
            if (_job.CopyCreationTime) File.SetCreationTimeUtc(tmp, srcInfo.CreationTimeUtc);

            // A file that was copied while in use can't be re-read reliably, so it isn't verified (and isn't moved).
            if ((_job.VerifyAfterCopy || _job.MoveMode) && how is null)
            {
                bool same = vault ? VaultMatches(srcFull, tmp, ct) : Hashing.SameContent(srcFull, tmp, ct);
                if (!same) throw new IOException("verification failed: copy does not match the source");
            }

            bool mayHaveMovedOn = how is not null || readFrom != srcFull;
            if (MakeWay(a, targetFull, mayHaveMovedOn ? null : srcNow, ref dstNow) is { } changed) return changed;

            File.Move(tmp, targetFull, overwrite: true);
            if (!vault) File.SetAttributes(targetFull, srcInfo.Attributes & KeptAttributes);
            if (_job.CopyPermissions && !vault && OperatingSystem.IsWindows()) CopyPermissions(srcFull, targetFull, isDir: false);
        }
        finally
        {
            if (File.Exists(tmp)) TryDelete(tmp);
        }

        Interlocked.Increment(ref result.Copied);
        Interlocked.Add(ref result.BytesCopied, a.Bytes);
        if (how is not null) Interlocked.Increment(ref result.LockedCopied);
        string verb = dstNow is null ? "Copy New" : "Copy Over";
        _log.Info($"{verb} '{srcFull}' -> '{targetFull}'{(how is null ? "" : $" ({how})")}");

        FinishSource(a, srcFull, srcNow, how is not null, result);
        return null;
    }

    /// <summary>
    /// The last step before the new copy takes its place: looks at both sides again, then puts the old file aside
    /// (conflict copy or history). Returns why nothing was done, if a side changed while the bytes were being copied.
    /// <paramref name="source"/> is null when the source may have moved on: it is copied again next time.
    /// </summary>
    private string? MakeWay(SyncAction a, string targetFull, FileEntry? source, ref FileEntry? dstNow)
    {
        if (source is not null && !Unchanged(StatSide(a.Target.Other(), a.RelPath), source))
            return "source changed while it was being copied";
        if (!Matches(StatSide(a.Target, a.RelPath), dstNow is null ? null : a.Expected))
            return "destination changed while it was being copied";
        if (dstNow is null) return null;

        ClearReadOnly(targetFull);
        if (a.RenameLoserFirst && _vaultSide != a.Target)
        {
            string loser = ConflictName(targetFull, a.Target);
            File.Move(targetFull, loser);
            _log.Info($"Conflict: kept {a.Target} copy as '{Path.GetFileName(loser)}'");
            dstNow = null;
        }
        else if (_job.UseHistory) MoveToDataFolder(a.Target, HistoryFolder, Phys(a.Target, a.RelPath, false));
        return null;
    }

    /// <summary>Records the copy, or, in move mode, removes the source once its copy is verified.</summary>
    private void FinishSource(SyncAction a, string srcFull, FileEntry copied, bool wasInUse, SyncResult result)
    {
        if (_job.MoveMode && _job.Direction != SyncDirection.TwoWay && wasInUse)
        {
            _log.Info($"Move mode: kept '{srcFull}' because it was in use while copying; it will be moved on a later run");
            RecordCopy(a, copied);
        }
        else if (_job.MoveMode && _job.Direction != SyncDirection.TwoWay && !Unchanged(StatSide(a.Target.Other(), a.RelPath), copied))
        {
            _log.Info($"Move mode: kept '{srcFull}' because it changed after it was copied; it will be moved on a later run");
            RecordCopy(a, copied);
        }
        else if (_job.MoveMode && _job.Direction != SyncDirection.TwoWay)
        {
            ClearReadOnly(srcFull);
            File.Delete(srcFull);
            Interlocked.Increment(ref result.SourcesRemoved);
            _log.Info($"Move mode: removed '{srcFull}' after a verified copy");
            _pendingDeletes.Enqueue(a.RelPath);
        }
        else RecordCopy(a, copied);
    }

    private static bool Unchanged(FileEntry? now, FileEntry then) =>
        now is not null && now.Size == then.Size && now.MtimeTicksUtc == then.MtimeTicksUtc;

    /// <summary>Records the source as it was when it was copied, so a later change to it is still seen as one.</summary>
    private void RecordCopy(SyncAction a, FileEntry source)
    {
        if (StatSide(a.Target, a.RelPath) is not { } dest) return;
        var (l, r) = a.Target == Side.Right ? (source, dest) : (dest, source);
        _pendingUpserts.Enqueue(new StateRecord(a.RelPath, false, l.Size, l.MtimeTicksUtc, r.Size, r.MtimeTicksUtc));
    }

    /// <summary>
    /// Copies the bytes to <paramref name="tmp"/>. Returns null for a normal copy, or a note saying how a locked file was read.
    /// If the file is locked and can't be read any other way, <paramref name="lockedWhy"/> explains it and nothing is copied.
    /// </summary>
    private string? CopyContent(string readFrom, string srcFull, string tmp, FileEntry src, bool vault, CancellationToken ct,
        out string? lockedWhy, Action<long>? onBytes)
    {
        lockedWhy = null;
        try
        {
            CopyBytes(readFrom, FileShare.Read, tmp, src, vault, ct, onBytes);
            return null; // (a whole-job snapshot, if any, is already noted in the log)
        }
        catch (IOException ex) when (IsLocked(ex))
        {
            // 1. Wait a while for the other program to let go.
            if (_job.WaitForLocksMinutes > 0)
            {
                var until = DateTime.UtcNow.AddMinutes(_job.WaitForLocksMinutes);
                _log.Info($"'{srcFull}' is in use; waiting up to {_job.WaitForLocksMinutes} min for it to be released");
                while (DateTime.UtcNow < until)
                {
                    if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) ct.ThrowIfCancellationRequested();
                    try { CopyBytes(readFrom, FileShare.Read, tmp, src, vault, ct, onBytes); return null; }
                    catch (IOException again) when (IsLocked(again)) { }
                }
            }
            if (!_job.CopyLockedFiles)
            {
                lockedWhy = "the file is open in another program (turn on \"copy locked files\" to copy it anyway)";
                return null;
            }

            // 2. Many programs keep files open but allow others to read them.
            try
            {
                CopyBytes(readFrom, FileShare.ReadWrite | FileShare.Delete, tmp, src, vault, ct, onBytes);
                return "copied while another program had it open";
            }
            catch (IOException shared) when (IsLocked(shared)) { }

            // 3. Read it from a shadow copy snapshot of the drive.
            if (_shadows.MapPath(srcFull, out string? whyNot) is { } snapPath)
            {
                CopyBytes(snapPath, FileShare.Read, tmp, src, vault, ct, onBytes);
                return "read from a shadow copy snapshot";
            }
            lockedWhy = $"the file is locked by another program and {whyNot}";
            return null;
        }
    }

    private void CopyBytes(string from, FileShare share, string tmp, FileEntry src, bool vault, CancellationToken ct,
        Action<long>? onBytes)
    {
        onBytes?.Invoke(0);
        if (!vault && _throttle is null && share == FileShare.Read)
        {
            // Small files are done before a percentage could be read.
            if (onBytes is not null && src.Size >= 1 << 20 && OperatingSystem.IsWindows()) ProgressCopy.Copy(from, tmp, onBytes, ct);
            else File.Copy(from, tmp, overwrite: true);
            return;
        }

        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, share, 1 << 20, FileOptions.SequentialScan);
        using var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        Stream reader = _throttle is null ? input : new ThrottledReader(input, _throttle, ct);
        if (onBytes is not null) reader = new CountingReader(reader, onBytes);
        if (vault)
        {
            VaultFile.Write(reader, output, src.Size, src.MtimeTicksUtc, _job.Vault.Compress,
                _job.Vault.Encrypt ? _vaultKey ?? throw new VaultException("the vault is locked: no password was given") : null, ct);
        }
        else
        {
            var buffer = new byte[1 << 20];
            int n;
            while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buffer, 0, n);
            }
        }
    }

    /// <summary>Opens the written vault file and checks it decodes to exactly the source's bytes.</summary>
    private bool VaultMatches(string srcFull, string vaultTmp, CancellationToken ct)
    {
        using var vf = File.OpenRead(vaultTmp);
        using var decoded = VaultFile.OpenRead(vf, _vaultKey, out _);
        byte[] a = Hashing.Sha256(decoded, ct);
        byte[] b = Hashing.Sha256(srcFull, ct);
        return a.AsSpan().SequenceEqual(b);
    }

    private static bool IsLocked(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        return code is 32 or 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
    }

    private string? CopyLink(SyncAction a, string targetFull, SyncResult result)
    {
        Side srcSide = a.Target.Other();
        string srcFull = Path.Combine(Root(srcSide), a.RelPath);
        string? target = LinkTargetOf(srcFull);
        if (target is null) return "link changed since Analyze";
        bool isDir = a.Source!.Attributes.HasFlag(FileAttributes.Directory);

        if (LinkTargetOf(targetFull) is not null || File.Exists(targetFull) || Directory.Exists(targetFull))
        {
            if (a.Expected is null) return "something already exists where the link should go";
            DeleteFileOrLink(targetFull);
        }
        CreateParents(a.Target, targetFull);
        try
        {
            if (isDir) Directory.CreateSymbolicLink(targetFull, target);
            else File.CreateSymbolicLink(targetFull, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"could not create the link ({ex.Message}). Windows needs Developer Mode or administrator rights for links.", ex);
        }
        Interlocked.Increment(ref result.Copied);
        _log.Info($"Link on {a.Target}: '{a.RelPath}' -> '{target}'");

        long srcMtime = LinkMtime(srcFull, isDir), dstMtime = LinkMtime(targetFull, isDir);
        _pendingUpserts.Enqueue(srcSide == Side.Left
            ? new StateRecord(a.RelPath, false, 0, srcMtime, 0, dstMtime)
            : new StateRecord(a.RelPath, false, 0, dstMtime, 0, srcMtime));
        return null;
    }

    private static string? LinkTargetOf(string path)
    {
        try { return new FileInfo(path).LinkTarget ?? new DirectoryInfo(path).LinkTarget; }
        catch (IOException) { return null; }
    }

    private static long LinkMtime(string path, bool isDir) =>
        (isDir ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path)).LastWriteTimeUtc.Ticks;

    private static void DeleteFileOrLink(string path)
    {
        if (Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null) Directory.Delete(path);
        else File.Delete(path);
    }

    [SupportedOSPlatform("windows")]
    private void CopyPermissions(string from, string to, bool isDir)
    {
        try
        {
            // A security object read from one file has no "modified" sections, so SetAccessControl would write nothing:
            // copy its descriptor into a fresh object, which marks the access rules (and inheritance protection) as changed.
            if (isDir)
            {
                byte[] sd = new DirectoryInfo(from).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
                var sec = new DirectorySecurity();
                sec.SetSecurityDescriptorBinaryForm(sd, AccessControlSections.Access);
                new DirectoryInfo(to).SetAccessControl(sec);
            }
            else
            {
                byte[] sd = new FileInfo(from).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
                var sec = new FileSecurity();
                sec.SetSecurityDescriptorBinaryForm(sd, AccessControlSections.Access);
                new FileInfo(to).SetAccessControl(sec);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or PrivilegeNotHeldException)
        {
            if (Interlocked.Exchange(ref _aclWarned, 1) == 0)
                _log.Info($"Permissions could not be copied to '{to}' ({ex.Message}). Files are still copied; " +
                          "NAS shares and non-NTFS drives often can't hold Windows permissions.");
            return;
        }

        try
        {
            var owner = (isDir ? (FileSystemSecurity)new DirectoryInfo(from).GetAccessControl(AccessControlSections.Owner)
                               : new FileInfo(from).GetAccessControl(AccessControlSections.Owner)).GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
            if (owner is null) return;
            if (isDir)
            {
                var s = new DirectorySecurity();
                s.SetOwner(owner);
                new DirectoryInfo(to).SetAccessControl(s);
            }
            else
            {
                var s = new FileSecurity();
                s.SetOwner(owner);
                new FileInfo(to).SetAccessControl(s);
            }
        }
        catch { /* Setting someone else as owner needs admin rights; the permissions themselves were copied. */ }
    }

    private void SnapshotSources(SyncPlan plan)
    {
        if (!plan.Actions.Any(a => a.Kind == ActionKind.Copy)) return;
        foreach (var side in plan.Actions.Where(a => a.Kind == ActionKind.Copy).Select(a => a.Target.Other()).Distinct())
        {
            if (_shadows.MapPath(Root(side), out string? why) is null)
                _log.Info($"No snapshot for the {side} side ({why}); files will be read directly.");
        }
    }
}
