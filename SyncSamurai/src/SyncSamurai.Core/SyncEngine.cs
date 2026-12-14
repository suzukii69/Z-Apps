using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.State;
using SyncSamurai.Protocol;

namespace SyncSamurai.Core;

/// <summary>Where SyncSamurai keeps its own files (jobs, state databases, logs).</summary>
public sealed class AppPaths
{
    public AppPaths(string dataDir)
    {
        DataDir = Path.GetFullPath(dataDir);
    }

    public static AppPaths Default() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncSamurai"));

    public string DataDir { get; }
    public string JobsDir => Path.Combine(DataDir, "jobs");
    public string StateDir => Path.Combine(DataDir, "state");
    public string LogsDir => Path.Combine(DataDir, "logs");

    public string StateDb(JobDefinition job) => Path.Combine(StateDir, (job.StateKey ?? job.Id) + ".db");
}

/// <summary>How hard Analyze looks at files that have the same size: as the job says, or read every one of them.</summary>
public enum ContentCheck { AsJobSays, Checksums, Bytes }

public sealed class AnalysisResult
{
    /// <summary>Files that could not be read for a content check (they were judged by size and time).</summary>
    public IReadOnlyList<string> NotCompared { get; init; } = Array.Empty<string>();

    public required JobDefinition Job { get; init; }
    public required ScanResult Left { get; init; }
    public required ScanResult Right { get; init; }
    public required SyncPlan Plan { get; init; }

    /// <summary>True if the job's folders changed, so old state was discarded (treated like a first run).</summary>
    public bool StateWasReset { get; init; }

    public TimeSpan Elapsed { get; init; }
}

public sealed class SyncEngine
{
    private readonly AppPaths _paths;

    public SyncEngine(AppPaths paths)
    {
        _paths = paths;
    }

    public AppPaths Paths => _paths;

    /// <summary>Scans both sides (in parallel) and builds the plan. Changes nothing on disk.</summary>
    public AnalysisResult Analyze(JobDefinition job, CancellationToken ct = default, ContentCheck check = ContentCheck.AsJobSays)
    {
        try
        {
            var analysis = AnalyzeCore(job, ct, check);
            RunRecords.Analyzed(_paths, analysis);
            return analysis;
        }
        catch (SideUnavailableException ex)
        {
            RunRecords.Note(_paths, job, JobPhase.NotConnected, ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RunRecords.Note(_paths, job, JobPhase.Failed, ex.Message);
            throw;
        }
    }

    private AnalysisResult AnalyzeCore(JobDefinition job, CancellationToken ct, ContentCheck check)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string leftRoot = RootOf(Side.Left, job.LeftPath);
        string rightRoot = RootOf(Side.Right, job.RightPath);
        if (IsSameOrNested(leftRoot, rightRoot))
            throw new InvalidOperationException("Left and Right must be different folders, and neither may be inside the other.");

        if (job.CreateMissingFolders)
        {
            CreateIfParentExists(leftRoot);
            CreateIfParentExists(rightRoot);
        }

        var filter = new PathFilter(job.Filters);
        var vaultSide = Executor.VaultSideOf(job);
        ScanOptions Options(Side s) => new(job.Links, vaultSide == s, job.Filters.ExcludeEmptyFolders);
        var leftTask = Task.Run(() => Scanner.Scan(Side.Left, leftRoot, filter, ct, Options(Side.Left)), ct);
        var rightTask = Task.Run(() => Scanner.Scan(Side.Right, rightRoot, filter, ct, Options(Side.Right)), ct);
        try
        {
            Task.WaitAll(new Task[] { leftTask, rightTask }, ct);
        }
        catch (AggregateException ae) when (ae.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerException).Throw();
        }

        bool reset;
        Dictionary<string, StateRecord> state;
        using (var store = new StateStore(_paths.StateDb(job)))
        {
            // A portable folder is known by its drive's name, so a new drive letter keeps the history.
            reset = store.EnsureRoots(Known(job.LeftPath, leftRoot), Known(job.RightPath, rightRoot), leftRoot, rightRoot);
            state = store.LoadAll();
        }

        job.Layout?.Apply(job.TargetIndex, leftTask.Result, rightTask.Result, state);

        bool checkAll = check != ContentCheck.AsJobSays;
        if (checkAll && vaultSide is not null)
            throw new InvalidOperationException("The backup of this job is encrypted or compressed, so its files cannot be compared by content.");
        var notCompared = new List<string>();
        var planner = new Planner(job, (a, _) =>
        {
            string x = Path.Combine(leftRoot, a.RelPath), y = Path.Combine(rightRoot, a.RelPath);
            if (!checkAll) return Hashing.SameContent(x, y, ct);
            try { return check == ContentCheck.Bytes ? Hashing.SameBytes(x, y, ct) : Hashing.SameContent(x, y, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notCompared.Add(a.RelPath);
                return true;
            }
        }, checkAll);
        var plan = planner.Build(leftTask.Result, rightTask.Result, state);
        job.Layout?.Relabel(plan);
        if (job.CheckFreeSpace && plan.SafetyBlock is null) plan.SafetyBlock = CheckSpace(plan, leftRoot, rightRoot);
        ApplyStorageLimit(job, plan, leftRoot, rightRoot);

        return new AnalysisResult
        {
            Job = job,
            Left = leftTask.Result,
            Right = rightTask.Result,
            Plan = plan,
            StateWasReset = reset,
            NotCompared = notCompared,
            Elapsed = sw.Elapsed,
        };
    }

    private static string RootOf(Side side, string path) => VolumePath.TryResolve(path) is { } real
        ? Path.GetFullPath(real)
        : throw new SideUnavailableException(side, path, "its drive is not connected");

    private static string Known(string path, string root) => VolumePath.IsLabelPath(path, out _) ? path : root;

    /// <summary>Carries out an analysis. Refuses if a safety limit tripped, unless <paramref name="force"/>.</summary>
    public SyncResult Sync(AnalysisResult analysis, bool force, JobLogger log,
        IProgress<SyncProgress>? progress = null, CancellationToken ct = default, ExecutionHooks? hooks = null)
    {
        // Asked again here: the plan may have been edited, or the drive filled up, since Analyze.
        ApplyStorageLimit(analysis.Job, analysis.Plan, analysis.Left.Root, analysis.Right.Root);
        if (analysis.Plan.SafetyBlock is not null && (!force || analysis.Plan.StorageBlocked))
            throw new SafetyLimitException(analysis.Plan.SafetyBlock);

        var job = analysis.Job;
        using var jobLock = JobLock.TryAcquire(_paths, job) ?? throw new JobBusyException(job.Name);
        using var folders = FolderGuard.Claim(_paths, job); // nobody else in these folders while we change them
        byte[]? vaultKey = UnlockVault(job, analysis);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (job.MaxRunMinutes > 0) limit.CancelAfter(TimeSpan.FromMinutes(job.MaxRunMinutes));

        using var store = new StateStore(_paths.StateDb(job));
        var exec = new Executor(job, analysis.Left.Root, analysis.Right.Root, store, log, vaultKey);
        // Note how each file went, for the job's saved results, and still tell the caller.
        var outcomes = new System.Collections.Concurrent.ConcurrentDictionary<SyncAction, (ActionOutcome, string?)>();
        var watched = new ExecutionHooks
        {
            PauseGate = hooks?.PauseGate,
            FileProgress = hooks?.FileProgress,
            ActionCompleted = (a, o, m) => { outcomes[a] = (o, m); hooks?.ActionCompleted?.Invoke(a, o, m); },
        };
        SyncResult result;
        try { result = exec.Execute(analysis.Plan, progress, limit.Token, watched); }
        catch (Exception ex)
        {
            RunRecords.Note(_paths, job, ex is OperationCanceledException ? JobPhase.Stopped : JobPhase.Failed, ex.Message);
            throw;
        }
        if (result.Cancelled && !ct.IsCancellationRequested)
        {
            result.TimedOut = true;
            log.Info($"Stopped after the job's time limit of {job.MaxRunMinutes} min. The rest will be picked up next run.");
        }
        RunRecords.Synced(_paths, analysis, result, outcomes!);
        if (analysis.Plan.Actions.Count > 0)
            foreach (var root in new[] { analysis.Left.Root, analysis.Right.Root })
                log.AlsoSaveTo(Path.Combine(root, PathFilter.DataFolderName, JobCleanup.LogsFolder), KeepLogsDays);
        return result;
    }

    /// <summary>Password for encrypted vaults, overriding the one saved with the job (command line --vault-password).</summary>
    public string? VaultPassword { get; set; }

    private byte[]? UnlockVault(JobDefinition job, AnalysisResult analysis)
    {
        if (!job.Vault.Encrypt || Executor.VaultSideOf(job) is not { } side) return null;
        string? password = VaultPassword;
        if (password is null && job.Vault.ProtectedPassword is { } p) password = Secrets.Unprotect(p);
        if (string.IsNullOrEmpty(password)) throw new Vault.VaultException("this job encrypts its backup, but no vault password is set");
        string root = side == Side.Left ? analysis.Left.Root : analysis.Right.Root;
        return Vault.VaultFile.UnlockOrCreate(Path.Combine(root, PathFilter.DataFolderName), password);
    }

    /// <summary>Creates a missing job folder only when the folder it lives in exists (never on an unplugged drive).</summary>
    private static void CreateIfParentExists(string root)
    {
        if (Directory.Exists(root)) return;
        string? parent = Path.GetDirectoryName(root.TrimEnd('\\', '/'));
        if (parent is not null && Directory.Exists(parent)) Directory.CreateDirectory(root);
    }

    /// <summary>Space margin kept free on every target, on top of the copies themselves.</summary>
    private const long SpaceReserve = 64L * 1024 * 1024;

    private static string? CheckSpace(SyncPlan plan, string leftRoot, string rightRoot)
    {
        foreach (var (side, root) in new[] { (Side.Left, leftRoot), (Side.Right, rightRoot) })
        {
            long bytes = plan.BytesToCopyTo(side);
            if (bytes == 0) continue;
            // Replaced files go to History on the same drive, so nothing is freed; each copy also needs room for its temp file.
            long largest = plan.Actions.Where(a => a.Target == side).Select(a => a.Bytes).DefaultIfEmpty(0).Max();
            long need = bytes + largest + SpaceReserve;
            if (FreeSpace.Available(root) is { } free && free < need)
                return $"Not enough free space on the {side} side ({root}): the copies need {Sizes.Bytes(bytes)}, " +
                       $"but only {Sizes.Bytes(free)} is free.";
        }
        return null;
    }

    /// <summary>Stops a plan that would leave a drive fuller than the job allows, even where "sync anyway" is used.</summary>
    public static void ApplyStorageLimit(JobDefinition job, SyncPlan plan, string leftRoot, string rightRoot)
    {
        plan.StorageBlock = null;
        foreach (var (side, root) in new[] { (Side.Left, leftRoot), (Side.Right, rightRoot) })
        {
            long bytes = plan.BytesToCopyTo(side);
            if (bytes <= 0 || FreeSpace.Volume(root) is not { } v) continue;
            if (StorageLimit.Allows(v.Total, v.Free, bytes, job.MaxFillPercent)) continue;
            plan.StorageBlock = StorageLimit.Refusal($"the {side} side ({root})", v.Total, v.Free, bytes, job.MaxFillPercent);
            return;
        }
    }

    /// <summary>How long run logs are kept.</summary>
    public int KeepLogsDays { get; set; } = 60;

    public JobLogger CreateRunLog(JobDefinition job, Action<string>? echo = null, string? echoPrefix = null)
    {
        string dir = Path.Combine(_paths.LogsDir, JobStore.SafeFileName(job.Name));
        CleanupLogs(dir);
        string file = Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd_HHmmss_fff}.log");
        return new JobLogger(file, echo, echoPrefix);
    }

    private void CleanupLogs(string dir)
    {
        if (KeepLogsDays <= 0 || !Directory.Exists(dir)) return;
        var cutoff = DateTime.Now.AddDays(-KeepLogsDays);
        foreach (var f in Directory.EnumerateFiles(dir, "*.log"))
        {
            try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); } catch { /* best effort */ }
        }
    }

    private static bool IsSameOrNested(string a, string b)
    {
        string na = a.TrimEnd('\\') + "\\";
        string nb = b.TrimEnd('\\') + "\\";
        return na.StartsWith(nb, StringComparison.OrdinalIgnoreCase) || nb.StartsWith(na, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class SafetyLimitException : Exception
{
    public SafetyLimitException(string message) : base(message) { }
}
