using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.State;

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

    public string StateDb(JobDefinition job) => Path.Combine(StateDir, job.Id + ".db");
}

public sealed class AnalysisResult
{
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
    public AnalysisResult Analyze(JobDefinition job, CancellationToken ct = default)
    {
        try
        {
            var analysis = AnalyzeCore(job, ct);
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

    private AnalysisResult AnalyzeCore(JobDefinition job, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string leftRoot = Path.GetFullPath(VolumePath.Resolve(job.LeftPath));
        string rightRoot = Path.GetFullPath(VolumePath.Resolve(job.RightPath));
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
        IReadOnlyDictionary<string, StateRecord> state;
        using (var store = new StateStore(_paths.StateDb(job)))
        {
            reset = store.EnsureRoots(leftRoot, rightRoot);
            state = store.LoadAll();
        }

        var planner = new Planner(job, (a, _) =>
            Hashing.SameContent(Path.Combine(leftRoot, a.RelPath), Path.Combine(rightRoot, a.RelPath), ct));
        var plan = planner.Build(leftTask.Result, rightTask.Result, state);
        if (job.CheckFreeSpace && plan.SafetyBlock is null) plan.SafetyBlock = CheckSpace(plan, leftRoot, rightRoot);

        return new AnalysisResult
        {
            Job = job,
            Left = leftTask.Result,
            Right = rightTask.Result,
            Plan = plan,
            StateWasReset = reset,
            Elapsed = sw.Elapsed,
        };
    }

    /// <summary>Carries out an analysis. Refuses if a safety limit tripped, unless <paramref name="force"/>.</summary>
    public SyncResult Sync(AnalysisResult analysis, bool force, JobLogger log,
        IProgress<SyncProgress>? progress = null, CancellationToken ct = default, ExecutionHooks? hooks = null)
    {
        if (analysis.Plan.SafetyBlock is not null && !force)
            throw new SafetyLimitException(analysis.Plan.SafetyBlock);

        var job = analysis.Job;
        using var jobLock = JobLock.TryAcquire(_paths, job) ?? throw new JobBusyException(job.Name);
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
