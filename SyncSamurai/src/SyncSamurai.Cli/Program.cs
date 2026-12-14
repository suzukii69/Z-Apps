using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Cli;

public static partial class Program
{
    private const int ExitOk = 0, ExitError = 1, ExitSafety = 2, ExitConflicts = 3, ExitUsage = 64;

    public static int Main(string[] argv)
    {
        var args = new Args(argv);
        var paths = args.Option("--data-dir") is { } dd ? new AppPaths(dd) : AppPaths.Default();
        var jobs = new JobStore(paths);
        var engine = new SyncEngine(paths);

        try
        {
            string? cmd = args.Next();
            switch (cmd)
            {
                case "job":
                    return JobCommand(args, jobs);
                case "analyze":
                    return Analyze(args, jobs, engine, runSync: false);
                case "sync":
                    return Analyze(args, jobs, engine, runSync: true);
                case "vault-restore":
                    return VaultRestore(args);
                case "mail":
                    return MailCommand(args, paths);
                case "serve":
                    return DeviceCommands.Serve(args, paths);
                case "devices":
                    return DeviceCommands.Devices(args, paths);
                case "version":
                case "--version":
                    Console.WriteLine($"SyncSamurai Pro ssync v{SyncSamurai.Protocol.AppVersion.Text}");
                    return ExitOk;
                case null:
                case "help":
                case "--help":
                case "-h":
                    PrintHelp();
                    return cmd is null ? ExitUsage : ExitOk;
                default:
                    Console.Error.WriteLine($"Unknown command '{cmd}'. Run 'ssync help'.");
                    return ExitUsage;
            }
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitUsage;
        }
        catch (SideUnavailableException ex)
        {
            Console.Error.WriteLine($"Not connected: {ex.Message}. Nothing was changed.");
            return ExitError;
        }
        catch (SafetyLimitException ex)
        {
            Console.Error.WriteLine($"SAFETY STOP: {ex.Message}");
            Console.Error.WriteLine(ex.Message.StartsWith("Storage limit", StringComparison.Ordinal) ? "Nothing was changed."
                : "Nothing was changed. Check the folders, then re-run with --force if this is really intended.");
            return ExitSafety;
        }
        catch (JobBusyException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitError;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
                                       or Core.Vault.VaultException or System.Security.Cryptography.CryptographicException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return ExitError;
        }
    }

    // ---------------- analyze / sync ----------------

    private static int Analyze(Args args, JobStore jobs, SyncEngine engine, bool runSync)
    {
        var job = Require(jobs, args.Next());
        bool force = args.Flag("--force");
        bool dryRun = args.Flag("--dry-run");
        bool showAll = args.Flag("--list") || !runSync || dryRun;
        bool quiet = args.Flag("--quiet");
        if (args.Option("--vault-password") is { } vp) engine.VaultPassword = vp;
        args.EnsureAllUsed();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Console.Error.WriteLine("\nStopping after the current file(s)...");
        };

        Console.WriteLine($"Job: {job}");
        bool real = runSync && !dryRun;
        var started = DateTime.Now;
        using var log = engine.CreateRunLog(job, quiet ? null : line => Console.WriteLine("  " + line));
        if (real && !Core.Automation.RunHooks.RunBefore(job, log))
        {
            Console.Error.WriteLine("The before-run program failed, so the job did not run.");
            return ExitError;
        }

        if (job.IsMultiTarget && real)
        {
            var report = Core.Automation.AutoRunner.Run(engine, job, "command line", cts.Token, line => Console.WriteLine("  " + line));
            Console.WriteLine(report.Summary);
            return report.HasProblem ? ExitSafety : ExitOk;
        }
        if (job.IsMultiTarget) return AnalyzeTargets(engine, job, showAll, cts.Token);

        Console.WriteLine("Analyzing...");
        var analysis = engine.Analyze(job, cts.Token);
        PrintAnalysis(analysis, showAll);

        if (!runSync || dryRun)
        {
            if (dryRun) Console.WriteLine("Dry run: nothing was changed.");
            return analysis.Plan.SafetyBlock is null ? ExitOk : ExitSafety;
        }

        int conflicts = analysis.Plan.Conflicts.Count;
        string conflictNote = $"{conflicts} conflict{(conflicts == 1 ? "" : "s")} left alone: changed on both sides. " +
                              "Decide in the app, or set --conflicts newer|left|right on the job.";
        if (!analysis.Plan.HasWork)
        {
            string msg = conflicts == 0 ? "Everything is in sync." : "Nothing to copy. " + conflictNote;
            Console.WriteLine(msg);
            After(engine, job, msg, conflicts > 0, null, conflicts, log, started);
            return conflicts == 0 ? ExitOk : ExitConflicts;
        }

        log.Info($"Sync started: {job}");
        var progress = new ConsoleProgress(quiet);
        var result = engine.Sync(analysis, force, log, progress, cts.Token);
        progress.Done();
        log.Info($"Sync finished: {Summary(result)}");

        Console.WriteLine();
        string head = result.ConnectionLost is not null ? "CONNECTION LOST: "
            : result.TimedOut ? "TIME LIMIT REACHED: "
            : result.Cancelled ? "STOPPED: " : "Done: ";
        Console.WriteLine(head + Summary(result));
        if (result.ConnectionLost is not null) Console.WriteLine("  " + result.ConnectionLost);
        foreach (var e in result.ErrorMessages.Take(20)) Console.WriteLine("  ERROR " + e);
        foreach (var s in result.SkipMessages.Take(20)) Console.WriteLine("  skipped " + s);
        Console.WriteLine($"Log: {log.FilePath}");
        if (conflicts > 0) Console.WriteLine(conflictNote);
        After(engine, job, head + Summary(result), result.HasProblems || result.Cancelled || conflicts > 0, result, conflicts, log, started);
        return result.HasProblems || (result.Cancelled && !result.TimedOut) ? ExitError : conflicts > 0 ? ExitConflicts : ExitOk;
    }

    /// <summary>Analyze or dry run of a multi-target job: every target, and whether together they can take the source.</summary>
    private static int AnalyzeTargets(SyncEngine engine, JobDefinition job, bool showAll, CancellationToken ct)
    {
        Console.WriteLine("Analyzing...");
        var parts = MultiTarget.Parts(job, engine.Paths, ct);
        int code = ExitOk;
        for (int i = 0; i < parts.Count; i++)
        {
            Console.WriteLine($"Target {i + 1} of {parts.Count}: {parts[i].RightPath}");
            try
            {
                var analysis = engine.Analyze(parts[i], ct);
                PrintAnalysis(analysis, showAll);
                if (analysis.Plan.SafetyBlock is not null) code = ExitSafety;
            }
            catch (Core.Scanning.SideUnavailableException ex)
            {
                Console.WriteLine("  " + ex.Message);
                code = ExitSafety;
            }
        }
        if (parts[0].Layout?.Shortfall(job.MaxFillPercent) is { } shortfall)
        {
            Console.WriteLine(shortfall);
            code = ExitSafety;
        }
        Console.WriteLine("Nothing was changed.");
        return code;
    }

    private static void After(SyncEngine engine, JobDefinition job, string text, bool problem, SyncResult? r, int conflicts,
        Core.Logging.JobLogger log, DateTime started)
    {
        if (!job.Hooks.HasAny) return;
        Core.Automation.RunHooks.RunAfter(engine.Paths, new Core.Automation.RunSummary(job, text, problem, r?.Changes ?? 0,
            r?.Copied ?? 0, r?.Deleted ?? 0, r?.Errors ?? 0, conflicts, log.FilePath, started, DateTime.Now), log);
    }

    private static void PrintAnalysis(AnalysisResult a, bool listActions)
    {
        var p = a.Plan;
        Console.WriteLine($"  Left : {a.Left.Entries.Count:N0} items, {Bytes(a.Left.TotalBytes)}");
        Console.WriteLine($"  Right: {a.Right.Entries.Count:N0} items, {Bytes(a.Right.TotalBytes)}");
        if (a.StateWasReset) Console.WriteLine("  Note: job folders changed since last run; treating this as a first sync (no deletions).");
        foreach (var e in a.Left.Errors.Concat(a.Right.Errors).Take(10)) Console.WriteLine("  WARN " + e);
        if (p.SkippedUnreadable > 0) Console.WriteLine($"  {p.SkippedUnreadable:N0} items under unreadable folders were left alone.");

        Console.WriteLine($"  Analyzed in {a.Elapsed.TotalSeconds:N1}s: " +
                          $"copy L->R {p.CopyCount(Side.Right):N0}, copy R->L {p.CopyCount(Side.Left):N0}, " +
                          $"move {p.MoveCount:N0}, delete {p.DeleteCount:N0}, " +
                          $"new folders {p.Actions.Count(x => x.Kind == ActionKind.CreateDir):N0}, " +
                          $"conflicts {p.Conflicts.Count:N0}  ({Bytes(p.BytesToCopy)} to copy)");

        if (listActions)
        {
            foreach (var act in p.Actions.OrderBy(x => x.RelPath, StringComparer.OrdinalIgnoreCase))
                Console.WriteLine($"    {Symbol(act)} {act.RelPath}{(act.FromRelPath is null ? "" : $"  (from {act.FromRelPath})")}   [{act.Reason}]");
        }
        foreach (var c in p.Conflicts)
            Console.WriteLine($"    !! CONFLICT {c.RelPath}   [{c.Reason}]");
        if (p.SafetyBlock is not null) Console.WriteLine($"  SAFETY STOP: {p.SafetyBlock}");
    }

    private static string Symbol(SyncAction a) => (a.Kind, a.Target) switch
    {
        (ActionKind.Copy, Side.Right) => "-->",
        (ActionKind.Copy, Side.Left) => "<--",
        (ActionKind.CreateDir, Side.Right) => "+->",
        (ActionKind.CreateDir, Side.Left) => "<-+",
        (ActionKind.Move, Side.Right) => "~~>",
        (ActionKind.Move, Side.Left) => "<~~",
        (ActionKind.Delete or ActionKind.DeleteDir, Side.Right) => " xR",
        (ActionKind.Delete or ActionKind.DeleteDir, Side.Left) => "Lx ",
        _ => "?",
    };

    private static string Summary(SyncResult r) =>
        $"{r.Copied:N0} copied ({Bytes(r.BytesCopied)}), {r.Moved:N0} moved, {r.Deleted:N0} deleted, " +
        $"{r.DirsCreated:N0} folders created, {r.DirsDeleted:N0} folders removed, " +
        $"{r.Skipped:N0} skipped, {r.Errors:N0} errors in {r.Elapsed.TotalSeconds:N1}s" +
        (r.LockedCopied > 0 ? $", {r.LockedCopied:N0} copied while in use" : "") +
        (r.SourcesRemoved > 0 ? $", {r.SourcesRemoved:N0} removed from the source (move mode)" : "");

    // ---------------- helpers ----------------

    private static JobDefinition Require(JobStore jobs, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new UsageException("A job name is required.");
        return jobs.Find(name) ?? throw new UsageException($"No job named '{name}'. See 'ssync job list'.");
    }

    private static void SetBool(Args a, string on, string off, Action<bool> set)
    {
        if (a.Flag(on)) set(true);
        if (a.Flag(off)) set(false);
    }

    private static int ParseInt(string s, string opt, int min, int max) =>
        int.TryParse(s, out int v) && v >= min && v <= max ? v : throw new UsageException($"{opt} must be a number from {min} to {max}.");

    private static string DirArrow(SyncDirection d) => d switch
    {
        SyncDirection.TwoWay => "<->",
        SyncDirection.LeftToRight => "-->",
        _ => "<--",
    };

    internal static string Bytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} B" : $"{v:N2} {u[i]}";
    }

    private static void PrintHelp() => Console.WriteLine("""
        SyncSamurai - command line (ssync)

        Jobs:
          ssync job add <name> --left <folder> --right <folder> [options]
          ssync job edit <name> [options]
          ssync job list | show <name> | remove <name>
          ssync job import-goodsync <file.tix> [--dry-run] [--only <name>]... [--enable-auto]
                [--no-global-filters] [--existing keep-both|skip|replace]
                                            Import jobs saved with GoodSync's Tools > Export All Jobs.
                                            Automatic runs are copied but left off unless --enable-auto.

        Run:
          ssync analyze <name>              Show what would change (changes nothing)
          ssync sync <name> [--dry-run] [--list] [--force] [--quiet] [--vault-password <pw>]
                                            --force overrides a SAFETY STOP (not the storage limit)
          ssync vault-restore <vault folder> <restore to> [--password <pw>]
                                            Unpack a compressed/encrypted backup
          ssync mail set --host <h> [--port 587] [--ssl|--no-ssl] [--user <u>] [--password <p>] --from <addr>
          ssync mail show                   E-mail settings for --after <address>
        Device backups (phones, other PCs, Macs, Linux; see 'SyncSamurai Device Backup Agents'):
          ssync serve [--port N]            run the backup receiver here until Ctrl+C
          ssync devices list                paired devices and their last backup
          ssync devices pair                show a 6-digit pairing code (10 minutes, one device)
          ssync devices remove <name>       unpair a device (its backup stays on disk)
          ssync devices config [--on|--off] [--folder <F>] [--port N] [--keep-days N]

        Job options:
          --direction two-way|backup|backup-rtl   (default two-way; backup = Left -> Right)
          --conflicts skip|newer|left|right       (default skip)
          --exclude <pattern> (repeatable)  --include <pattern> (repeatable)  --clear-filters
              Patterns: *.iso   **/node_modules/   Photos/2024/**   (trailing / = folders only)
          --deletes / --no-deletes                propagate deletions (default on)
          --detect-moves / --no-detect-moves      rename instead of re-copy (default on)
          --checksums / --no-checksums            compare content when only times differ
          --verify / --no-verify                  hash-check every copied file
          --recycle / --no-recycle                keep deleted files in _ssync\Recycle (default on)
          --history / --no-history                keep overwritten files in _ssync\History (default on)
          --keep-days <n>                         days to keep Recycle/History (default 30)
          --threads <n>                           parallel copies (default 2)
          --max-fill <percent>                    never fill a target drive beyond this (default 85, at most 99.5)
          --change-limit <n>                      stop if more than n changes (default off)
          --max-delete-percent <n>                stop if more than n% of files would be deleted (default 50)
          --time-tolerance <seconds>              default 2 (FAT/exFAT/NAS rounding)
          --max-change-percent <n>                stop if more than n% of files would change (default off)
          --exclude-empty-folders / --include-empty-folders
          --links skip|copy|follow                symbolic links and junctions (default skip)
          --permissions / --no-permissions        copy NTFS permissions (default off)

        Connection, space and locked files:
          --reconnect <seconds>                   wait this long for a dropped NAS/USB drive mid-sync (default 120)
          --space-check / --no-space-check        stop early if a side lacks free space (default on)
          --create-folders / --no-create-folders  create a missing job folder if its parent exists (default off)
          --locked / --no-locked                  copy files other programs have open (default on)
          --wait-locks <minutes>                  first wait this long for a locked file (default 0)
          --snapshot / --no-snapshot              read local sources from a shadow-copy snapshot (needs admin/service)

        Backups (--direction backup) only:
          --ignore-backup-changes / --restore-backup-changes   leave edits made in the backup alone
          --move-mode / --no-move-mode            delete each source file after a verified copy
          --compress / --encrypt                  store the backup as .ssv files (Brotli / AES-256-GCM)
          --vault-password <pw>                   saved protected for this Windows user

        Speed and time:
          --speed-limit <KB/s>  --max-minutes <n>  (0 = no limit)

        Programs, e-mail and notifications:
          --before "<command>"                    run before the job; --before-may-fail to run the job anyway
          --after "<command or e-mail address>"   prefixes: errors:  nowait:  noattach:
              Placeholders: {Job} {Result} {Changes} {Copied} {Deleted} {Errors} {Conflicts} {Log}
                            {Left} {Right} {Started} {Finished} {Minutes}  (also as SS_JOB, SS_RESULT, ... env vars)
          --notify default|always|problems|never  tray notifications for this job
          --shutdown-when-done                    shut the PC down after an automatic run (60 s to cancel)

        Automation (run by the SyncSamurai desktop app in the background):
          --auto / --no-auto                      turn automatic runs on/off for this job
          --every <time>                          run every 30s, 15m or 2h; a plain number is minutes (0 = off)
          --daily 02:00,14:30   --days mon,wed,fri
          --on-change [--change-delay <sec>]      run after files change and things go quiet (default 30s)
          --on-connect                            run when both folders become reachable (USB/NAS)
          --at-start [--start-delay <sec>]        run when the app starts
          --at-logoff                             run when you sign out or shut down (sign-out waits)
          --wait-before-sync <sec>                pause between Analyze and Sync, then check again

        Global:
          --data-dir <folder>                     where jobs/state/logs live (default %LOCALAPPDATA%\SyncSamurai)

        Exit codes: 0 ok, 1 error, 2 safety stop, 3 conflicts left for you to decide, 64 usage
        """);
}

internal sealed class UsageException : Exception
{
    public UsageException(string message) : base(message) { }
}
