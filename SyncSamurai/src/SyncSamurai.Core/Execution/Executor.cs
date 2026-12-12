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

namespace SyncSamurai.Core.Execution;

public sealed record SyncProgress(int Done, int Total, long BytesDone, long BytesTotal, string? Current);

public enum ActionOutcome { Done, Skipped, Failed }

/// <summary>Optional hooks for an interactive UI.</summary>
public sealed class ExecutionHooks
{
    /// <summary>While reset (not set), the run waits before starting each next action. Set = running.</summary>
    public ManualResetEventSlim? PauseGate { get; init; }

    /// <summary>Called (from worker threads) after each action finishes; message explains skips/errors.</summary>
    public Action<SyncAction, ActionOutcome, string?>? ActionCompleted { get; init; }
}

public sealed class SyncResult
{
    public int Copied;
    public int Moved;
    public int Deleted;
    public int DirsCreated;
    public int DirsDeleted;
    public int Skipped;
    public int Errors;
    public long BytesCopied;
    /// <summary>Files copied even though another program had them open (shared read or shadow copy).</summary>
    public int LockedCopied;
    /// <summary>Move mode: source files removed after a verified copy.</summary>
    public int SourcesRemoved;
    public bool Cancelled { get; set; }
    /// <summary>The job's maximum run time was reached.</summary>
    public bool TimedOut { get; set; }
    /// <summary>Set when a side disappeared mid-sync and didn't come back in time.</summary>
    public string? ConnectionLost { get; set; }
    public TimeSpan Elapsed { get; set; }
    public ConcurrentQueue<string> ErrorMessages { get; } = new();
    public ConcurrentQueue<string> SkipMessages { get; } = new();

    public int Changes => Copied + Moved + Deleted + DirsCreated + DirsDeleted;
    public bool HasProblems => Errors > 0 || ConnectionLost is not null;
}

/// <summary>A side went away mid-sync (NAS offline, USB drive unplugged) and did not return within the job's reconnect time.</summary>
public sealed class ConnectionLostException(string message) : Exception(message);

/// <summary>
/// Carries out a <see cref="SyncPlan"/>. Order: create folders, moves, copies (parallel), deletes, folder removals.
/// Every action first re-checks that the files still look the way Analyze saw them; if not, the action is skipped
/// and picked up again on the next run. State is saved in batches as work completes, so an interrupted
/// sync resumes where it stopped.
/// </summary>
public sealed class Executor
{
    public const string RecycleFolder = "Recycle";
    public const string HistoryFolder = "History";
    private const string StampFormat = "yyyy-MM-dd_HHmmss";

    private readonly JobDefinition _job;
    private readonly string _leftRoot;
    private readonly string _rightRoot;
    private readonly JobLogger _log;
    private readonly StateStore _state;
    private readonly long _tol;
    private readonly string _stamp = DateTime.Now.ToString(StampFormat, CultureInfo.InvariantCulture);
    private readonly Side? _vaultSide;
    private readonly byte[]? _vaultKey;
    private readonly Throttle? _throttle;
    private readonly ShadowCopies _shadows;

    private readonly ConcurrentQueue<StateRecord> _pendingUpserts = new();
    private readonly ConcurrentQueue<string> _pendingDeletes = new();
    private readonly object _flushLock = new();
    private readonly object _outageLock = new();
    private string? _connectionLost;
    private int _aclWarned;

    private int _done;
    private int _total;
    private long _bytesDone;
    private long _bytesTotal;

    public Executor(JobDefinition job, string leftRoot, string rightRoot, StateStore state, JobLogger log, byte[]? vaultKey = null)
    {
        _job = job;
        _leftRoot = leftRoot;
        _rightRoot = rightRoot;
        _state = state;
        _log = log;
        _tol = TimeSpan.FromSeconds(Math.Max(0, job.TimeToleranceSeconds)).Ticks;
        _vaultSide = VaultSideOf(job);
        _vaultKey = vaultKey;
        _throttle = job.SpeedLimitKBps > 0 ? new Throttle(job.SpeedLimitKBps * 1024L) : null;
        _shadows = new ShadowCopies(log.Info);
    }

    /// <summary>The backup side of a vault job (vaults only exist for one-way jobs).</summary>
    public static Side? VaultSideOf(JobDefinition job) =>
        !job.Vault.Enabled ? null : job.Direction switch
        {
            SyncDirection.LeftToRight => Side.Right,
            SyncDirection.RightToLeft => Side.Left,
            _ => null,
        };

    private ExecutionHooks? _hooks;

    public SyncResult Execute(SyncPlan plan, IProgress<SyncProgress>? progress = null, CancellationToken ct = default,
        ExecutionHooks? hooks = null)
    {
        _hooks = hooks;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new SyncResult();
        _total = plan.Actions.Count;
        _bytesTotal = plan.BytesToCopy;

        CleanupOldData(Side.Left);
        CleanupOldData(Side.Right);

        foreach (var rec in plan.RecordInSync) _pendingUpserts.Enqueue(rec);
        foreach (var path in plan.Forget) _pendingDeletes.Enqueue(path);
        Flush(force: true);

        try
        {
            if (_job.SnapshotBeforeSync) SnapshotSources(plan);

            RunSequential(plan.Actions.Where(a => a.Kind == ActionKind.CreateDir).OrderBy(a => a.RelPath.Length),
                result, progress, ct);
            RunSequential(plan.Actions.Where(a => a.Kind == ActionKind.Move), result, progress, ct);

            var copies = plan.Actions.Where(a => a.Kind == ActionKind.Copy).OrderByDescending(a => a.Bytes).ToList();
            try
            {
                Parallel.ForEach(copies,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _job.ParallelCopies), CancellationToken = ct },
                    a => RunOne(a, result, progress, ct));
            }
            catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is ConnectionLostException or OperationCanceledException))
            {
                var lost = ae.InnerExceptions.OfType<ConnectionLostException>().FirstOrDefault();
                if (lost is not null) throw lost;
                throw new OperationCanceledException();
            }

            RunSequential(plan.Actions.Where(a => a.Kind == ActionKind.Delete), result, progress, ct);
            RunSequential(plan.Actions.Where(a => a.Kind == ActionKind.DeleteDir)
                .OrderByDescending(a => a.RelPath.Count(c => c == '\\')), result, progress, ct);
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            _log.Info("Sync stopped. Finished work is saved; the rest will be picked up next run.");
        }
        catch (ConnectionLostException ex)
        {
            result.ConnectionLost = ex.Message;
            _log.Error(ex.Message + " Finished work is saved; the rest will be picked up next run.");
        }
        finally
        {
            Flush(force: true);
            _shadows.Dispose();
        }

        result.Elapsed = sw.Elapsed;
        return result;
    }

    private void RunSequential(IEnumerable<SyncAction> actions, SyncResult result, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        foreach (var a in actions)
        {
            ct.ThrowIfCancellationRequested();
            RunOne(a, result, progress, ct);
        }
    }

    private void RunOne(SyncAction a, SyncResult result, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        _hooks?.PauseGate?.Wait(ct);
        progress?.Report(new SyncProgress(_done, _total, Interlocked.Read(ref _bytesDone), _bytesTotal, a.RelPath));
        try
        {
            string? skip = WithRetry(() => Perform(a, result, ct), ct);
            if (skip is not null)
            {
                Interlocked.Increment(ref result.Skipped);
                result.SkipMessages.Enqueue($"{a.RelPath}: {skip}");
                _log.Info($"Skip {a.Kind} '{a.RelPath}' on {a.Target}: {skip}");
                _hooks?.ActionCompleted?.Invoke(a, ActionOutcome.Skipped, skip);
            }
            else _hooks?.ActionCompleted?.Invoke(a, ActionOutcome.Done, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (ConnectionLostException) { throw; }
        catch (Exception ex)
        {
            Interlocked.Increment(ref result.Errors);
            string msg = $"{a.Kind} '{a.RelPath}' on {a.Target}: {ex.Message}";
            result.ErrorMessages.Enqueue(msg);
            _log.Error(msg);
            _hooks?.ActionCompleted?.Invoke(a, ActionOutcome.Failed, ex.Message);
        }
        finally
        {
            Interlocked.Increment(ref _done);
            if (a.Kind == ActionKind.Copy) Interlocked.Add(ref _bytesDone, a.Bytes);
            progress?.Report(new SyncProgress(_done, _total, Interlocked.Read(ref _bytesDone), _bytesTotal, null));
            Flush(force: false);
        }
    }

    /// <returns>null on success, or the reason the action was skipped.</returns>
    private string? Perform(SyncAction a, SyncResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string targetRoot = Root(a.Target);
        string targetFull = Path.Combine(targetRoot, Phys(a.Target, a.RelPath, a.Kind is ActionKind.CreateDir or ActionKind.DeleteDir));

        switch (a.Kind)
        {
            case ActionKind.CreateDir:
            {
                CreateParents(a.Target, targetFull);
                Directory.CreateDirectory(targetFull);
                Interlocked.Increment(ref result.DirsCreated);
                _log.Info($"Create Folder on {a.Target}: '{a.RelPath}'");
                if (_job.CopyPermissions && OperatingSystem.IsWindows())
                    CopyPermissions(Path.Combine(Root(a.Target.Other()), a.RelPath), targetFull, isDir: true);
                RecordFromDisk(a.RelPath);
                return null;
            }

            case ActionKind.Copy when a.Source?.LinkTarget is not null:
                return CopyLink(a, targetFull, result);

            case ActionKind.Copy:
                return CopyFile(a, targetFull, result, ct);

            case ActionKind.Move:
            {
                bool isDir = a.Expected?.IsDir == true;
                string fromFull = Path.Combine(targetRoot, Phys(a.Target, a.FromRelPath!, isDir));
                targetFull = Path.Combine(targetRoot, Phys(a.Target, a.RelPath, isDir));
                var fromNow = StatSide(a.Target, a.FromRelPath!);
                if (fromNow is null || !Matches(fromNow, a.Expected)) return "file to move changed since Analyze";
                // A letter-case rename points at the same file, which of course "already exists".
                bool caseOnly = string.Equals(a.FromRelPath, a.RelPath, StringComparison.OrdinalIgnoreCase);
                if (!caseOnly && StatSide(a.Target, a.RelPath) is not null) return "a file already exists at the new path";

                CreateParents(a.Target, targetFull);
                if (fromNow.IsDir) Directory.Move(fromFull, targetFull);
                else File.Move(fromFull, targetFull);
                Interlocked.Increment(ref result.Moved);
                _log.Info($"Move on {a.Target}: '{a.FromRelPath}' -> '{a.RelPath}'");
                _pendingDeletes.Enqueue(a.FromRelPath!);
                RecordFromDisk(a.RelPath);
                return null;
            }

            case ActionKind.Delete:
            {
                var now = StatSide(a.Target, a.RelPath);
                if (now is null) { _pendingDeletes.Enqueue(a.RelPath); return null; }
                if (!Matches(now, a.Expected) && a.Expected?.LinkTarget is null) return "file changed since Analyze";

                string phys = Phys(a.Target, a.RelPath, isDir: false);
                ClearReadOnly(Path.Combine(targetRoot, phys));
                if (_job.UseRecycle) MoveToDataFolder(a.Target, RecycleFolder, phys);
                else DeleteFileOrLink(Path.Combine(targetRoot, phys));
                Interlocked.Increment(ref result.Deleted);
                _log.Info($"Delete on {a.Target}: '{a.RelPath}'{(_job.UseRecycle ? " (moved to Recycle)" : "")}");
                _pendingDeletes.Enqueue(a.RelPath);
                return null;
            }

            case ActionKind.DeleteDir:
            {
                if (!Directory.Exists(targetFull)) { _pendingDeletes.Enqueue(a.RelPath); return null; }
                if (Directory.EnumerateFileSystemEntries(targetFull).Any())
                    return "folder is not empty (it holds new or excluded items)";
                Directory.Delete(targetFull);
                Interlocked.Increment(ref result.DirsDeleted);
                _log.Info($"Delete Folder on {a.Target}: '{a.RelPath}'");
                _pendingDeletes.Enqueue(a.RelPath);
                return null;
            }
        }
        return "unknown action";
    }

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

        CreateParents(a.Target, targetFull);
        bool vault = _vaultSide == a.Target;

        if (dstNow is not null && a.RenameLoserFirst && !vault)
        {
            string loser = ConflictName(targetFull, a.Target);
            ClearReadOnly(targetFull);
            File.Move(targetFull, loser);
            _log.Info($"Conflict: kept {a.Target} copy as '{Path.GetFileName(loser)}'");
            dstNow = null;
        }

        string tmp = targetFull + PathFilter.TempSuffix;
        string? how;
        try
        {
            string readFrom = srcFull;
            if (_job.SnapshotBeforeSync && _shadows.MapPath(srcFull, out _) is { } snapPath) readFrom = snapPath;

            how = CopyContent(readFrom, srcFull, tmp, srcNow, vault, ct, out string? lockedWhy);
            if (lockedWhy is not null) return lockedWhy;

            var srcInfo = new FileInfo(srcFull);
            File.SetAttributes(tmp, FileAttributes.Normal);
            File.SetLastWriteTimeUtc(tmp, srcInfo.LastWriteTimeUtc);
            if (_job.CopyCreationTime) File.SetCreationTimeUtc(tmp, srcInfo.CreationTimeUtc);

            // A file that was copied while in use can't be re-read reliably, so it isn't verified (and isn't moved).
            if ((_job.VerifyAfterCopy || _job.MoveMode) && how is null)
            {
                bool same = vault ? VaultMatches(srcFull, tmp, ct) : Hashing.SameContent(srcFull, tmp, ct);
                if (!same) throw new IOException("verification failed: copy does not match the source");
            }

            if (dstNow is not null)
            {
                ClearReadOnly(targetFull);
                if (_job.UseHistory) MoveToDataFolder(a.Target, HistoryFolder, Phys(a.Target, a.RelPath, false));
            }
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

        if (_job.MoveMode && _job.Direction != SyncDirection.TwoWay && how is not null)
        {
            _log.Info($"Move mode: kept '{srcFull}' because it was in use while copying; it will be moved on a later run");
            RecordFromDisk(a.RelPath);
        }
        else if (_job.MoveMode && _job.Direction != SyncDirection.TwoWay)
        {
            ClearReadOnly(srcFull);
            File.Delete(srcFull);
            Interlocked.Increment(ref result.SourcesRemoved);
            _log.Info($"Move mode: removed '{srcFull}' after a verified copy");
            _pendingDeletes.Enqueue(a.RelPath);
        }
        else RecordFromDisk(a.RelPath);
        return null;
    }

    /// <summary>
    /// Copies the bytes to <paramref name="tmp"/>. Returns null for a normal copy, or a note saying how a locked file was read.
    /// If the file is locked and can't be read any other way, <paramref name="lockedWhy"/> explains it and nothing is copied.
    /// </summary>
    private string? CopyContent(string readFrom, string srcFull, string tmp, FileEntry src, bool vault, CancellationToken ct,
        out string? lockedWhy)
    {
        lockedWhy = null;
        try
        {
            CopyBytes(readFrom, FileShare.Read, tmp, src, vault, ct);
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
                    try { CopyBytes(readFrom, FileShare.Read, tmp, src, vault, ct); return null; }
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
                CopyBytes(readFrom, FileShare.ReadWrite | FileShare.Delete, tmp, src, vault, ct);
                return "copied while another program had it open";
            }
            catch (IOException shared) when (IsLocked(shared)) { }

            // 3. Read it from a shadow copy snapshot of the drive.
            if (_shadows.MapPath(srcFull, out string? whyNot) is { } snapPath)
            {
                CopyBytes(snapPath, FileShare.Read, tmp, src, vault, ct);
                return "read from a shadow copy snapshot";
            }
            lockedWhy = $"the file is locked by another program and {whyNot}";
            return null;
        }
    }

    private void CopyBytes(string from, FileShare share, string tmp, FileEntry src, bool vault, CancellationToken ct)
    {
        if (!vault && _throttle is null && share == FileShare.Read)
        {
            File.Copy(from, tmp, overwrite: true);
            return;
        }

        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, share, 1 << 20, FileOptions.SequentialScan);
        using var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        Stream reader = _throttle is null ? input : new ThrottledReader(input, _throttle, ct);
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

    // ---------- paths ----------

    /// <summary>
    /// Creates the folders above a target path, but only while the job's own folder still exists: if a NAS share
    /// or USB drive vanished mid-sync, this must fail (and trigger the reconnect wait), never quietly rebuild the
    /// job folder somewhere it shouldn't be.
    /// </summary>
    private void CreateParents(Side side, string targetFull)
    {
        string root = Root(side);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"The {side} folder is no longer available: {root}");
        Directory.CreateDirectory(Path.GetDirectoryName(targetFull)!);
    }

    /// <summary>The on-disk relative path: files on the vault side carry the .ssv extension.</summary>
    private string Phys(Side side, string rel, bool isDir) =>
        _vaultSide == side && !isDir ? rel + VaultFile.Extension : rel;

    private FileEntry? StatSide(Side side, string rel)
    {
        if (_vaultSide == side)
        {
            var f = Scanner.Stat(Root(side), rel + VaultFile.Extension);
            if (f is not null) return f with { RelPath = rel };
        }
        return Scanner.Stat(Root(side), rel);
    }

    private const FileAttributes KeptAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    private string Root(Side side) => side == Side.Left ? _leftRoot : _rightRoot;

    private bool Matches(FileEntry? now, FileEntry? expected)
    {
        if (now is null || expected is null) return now is null && expected is null;
        if (now.IsDir != expected.IsDir) return false;
        if (now.IsDir) return true;
        return now.Size == expected.Size && Math.Abs(now.MtimeTicksUtc - expected.MtimeTicksUtc) <= _tol;
    }

    private void RecordFromDisk(string rel)
    {
        var l = StatSide(Side.Left, rel);
        var r = StatSide(Side.Right, rel);
        if (l is null || r is null) return;
        _pendingUpserts.Enqueue(new StateRecord(rel, l.IsDir, l.Size, l.MtimeTicksUtc, r.Size, r.MtimeTicksUtc));
    }

    private void Flush(bool force)
    {
        if (!force && _pendingUpserts.Count + _pendingDeletes.Count < 200) return;
        lock (_flushLock)
        {
            var ups = new List<StateRecord>();
            while (_pendingUpserts.TryDequeue(out var u)) ups.Add(u);
            var dels = new List<string>();
            while (_pendingDeletes.TryDequeue(out var d)) dels.Add(d);
            // Deletes first: a moved file's old path is removed, its new path then inserted.
            var upPaths = new HashSet<string>(ups.Select(u => u.RelPath), StringComparer.OrdinalIgnoreCase);
            _state.Apply(ups, dels.Where(d => !upPaths.Contains(d)).ToList());
        }
    }

    // ---------- _ssync data folder (Recycle / History) ----------

    private void MoveToDataFolder(Side side, string kind, string rel)
    {
        string root = Root(side);
        string dataRoot = Path.Combine(root, PathFilter.DataFolderName);
        if (!Directory.Exists(dataRoot))
        {
            Directory.CreateDirectory(dataRoot);
            File.SetAttributes(dataRoot, FileAttributes.Directory | FileAttributes.Hidden);
        }
        string dest = Path.Combine(dataRoot, kind, _stamp, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string from = Path.Combine(root, rel);
        if (Directory.Exists(from) && new DirectoryInfo(from).LinkTarget is not null) Directory.Move(from, dest);
        else File.Move(from, dest, overwrite: true);
    }

    private void CleanupOldData(Side side)
    {
        foreach (var (kind, keep, on) in new[]
                 {
                     (RecycleFolder, _job.RecycleKeepDays, _job.UseRecycle),
                     (HistoryFolder, _job.HistoryKeepDays, _job.UseHistory),
                 })
        {
            if (!on || keep <= 0) continue;
            string dir = Path.Combine(Root(side), PathFilter.DataFolderName, kind);
            if (!Directory.Exists(dir)) continue;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (!DateTime.TryParseExact(Path.GetFileName(sub), StampFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var when)) continue;
                if (when >= DateTime.Now.AddDays(-keep)) continue;
                try
                {
                    Directory.Delete(sub, recursive: true);
                    _log.Info($"Cleanup: removed {kind} snapshot {Path.GetFileName(sub)} on {side} (older than {keep} days)");
                }
                catch (Exception ex) { _log.Error($"Cleanup of '{sub}' failed: {ex.Message}"); }
            }
        }
    }

    // ---------- connection loss ----------

    /// <summary>
    /// Retries briefly on sharing violations / transient errors. If a whole side has gone away (NAS offline,
    /// USB unplugged), every copy thread pauses while one waits up to the job's reconnect time for it to return.
    /// </summary>
    private string? WithRetry(Func<string?> op, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return op(); }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && !ct.IsCancellationRequested)
            {
                if (ex is IOException io && IsLocked(io) && attempt < 3) { Pause(500 * attempt, ct); continue; }
                if (SideMissing() is { } missing)
                {
                    WaitForReconnect(missing, ct);
                    attempt = 0;
                    continue;
                }
                if (ex is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException || attempt >= 3) throw;
                Pause(500 * attempt, ct);
            }
        }
    }

    private static void Pause(int ms, CancellationToken ct)
    {
        ct.WaitHandle.WaitOne(ms);
        ct.ThrowIfCancellationRequested();
    }

    private Side? SideMissing()
    {
        if (!Directory.Exists(_leftRoot)) return Side.Left;
        if (!Directory.Exists(_rightRoot)) return Side.Right;
        return null;
    }

    private void WaitForReconnect(Side side, CancellationToken ct)
    {
        lock (_outageLock)
        {
            if (_connectionLost is not null) throw new ConnectionLostException(_connectionLost);
            if (SideMissing() is null) return; // another thread already waited it out

            string root = Root(side);
            _log.Error($"Lost connection to the {side} side ({root}). Waiting up to {_job.ReconnectSeconds} s for it to come back...");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < _job.ReconnectSeconds)
            {
                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(3, Math.Max(0.2, _job.ReconnectSeconds / 10.0)))))
                    ct.ThrowIfCancellationRequested();
                if (SideMissing() is null)
                {
                    _log.Info($"Reconnected to the {side} side after {sw.Elapsed.TotalSeconds:N0} s; continuing.");
                    return;
                }
            }
            _connectionLost = $"Lost connection to the {side} side ({root}) and it did not come back within {_job.ReconnectSeconds} s.";
            throw new ConnectionLostException(_connectionLost);
        }
    }

    // ---------- small helpers ----------

    private static string ConflictName(string fullPath, Side side)
    {
        string dir = Path.GetDirectoryName(fullPath)!;
        string name = Path.GetFileNameWithoutExtension(fullPath);
        string ext = Path.GetExtension(fullPath);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
        for (int i = 1; ; i++)
        {
            string suffix = i == 1 ? "" : $" {i}";
            string candidate = Path.Combine(dir, $"{name} (conflict {stamp} {side}{suffix}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static void ClearReadOnly(string path)
    {
        if (!File.Exists(path)) return;
        var attrs = File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    private static void TryDelete(string path)
    {
        try { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>Wraps a source stream so reading honours the job's speed limit.</summary>
    private sealed class ThrottledReader(Stream inner, Throttle throttle, CancellationToken ct) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, Math.Min(count, 256 * 1024));
            if (n > 0) throttle.Take(n, ct);
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
