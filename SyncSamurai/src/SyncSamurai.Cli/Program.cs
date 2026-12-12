using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Cli;

public static class Program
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
                    Console.WriteLine($"SyncSamurai ssync v{SyncSamurai.Protocol.AppVersion.Text}");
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
            Console.Error.WriteLine("Nothing was changed. Check the folders, then re-run with --force if this is really intended.");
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

    // ---------------- job management ----------------

    private static int JobCommand(Args args, JobStore jobs)
    {
        string sub = args.Next() ?? throw new UsageException("Usage: ssync job add|edit|list|show|remove ...");
        switch (sub)
        {
            case "import-goodsync":
                return ImportGoodSync(args, jobs);
            case "list":
            {
                var all = jobs.List();
                if (all.Count == 0) { Console.WriteLine("No jobs yet. Create one with 'ssync job add'."); return ExitOk; }
                foreach (var j in all)
                    Console.WriteLine($"{j.Name,-30} {DirArrow(j.Direction)}  {j.LeftPath}  ->  {j.RightPath}   [{j.Automation.Describe()}]");
                return ExitOk;
            }
            case "show":
            {
                var job = Require(jobs, args.Next());
                Console.WriteLine(JsonSerializer.Serialize(job, JobStore.Json));
                return ExitOk;
            }
            case "remove":
            {
                string name = args.Next() ?? throw new UsageException("Usage: ssync job remove <name>");
                Console.WriteLine(jobs.Delete(name) ? $"Removed job '{name}'. (Files were not touched.)" : $"No job named '{name}'.");
                return ExitOk;
            }
            case "add":
            case "edit":
            {
                string name = args.Next() ?? throw new UsageException($"Usage: ssync job {sub} <name> [options]");
                JobDefinition job;
                if (sub == "add")
                {
                    if (jobs.Find(name) is not null) throw new UsageException($"A job named '{name}' already exists (use 'job edit').");
                    job = new JobDefinition { Name = name };
                }
                else job = Require(jobs, name);

                ApplyJobOptions(job, args);
                if (string.IsNullOrWhiteSpace(job.LeftPath) || string.IsNullOrWhiteSpace(job.RightPath))
                    throw new UsageException("Both --left and --right are required.");
                args.EnsureAllUsed();
                jobs.Save(job);
                Console.WriteLine($"{(sub == "add" ? "Created" : "Updated")} job: {job}");
                return ExitOk;
            }
            default:
                throw new UsageException($"Unknown job command '{sub}'.");
        }
    }

    private static void ApplyJobOptions(JobDefinition job, Args a)
    {
        if (a.Option("--left") is { } l) job.LeftPath = Path.GetFullPath(l);
        if (a.Option("--right") is { } r) job.RightPath = Path.GetFullPath(r);
        if (a.Option("--direction") is { } d)
            job.Direction = d.ToLowerInvariant() switch
            {
                "two-way" or "sync" => SyncDirection.TwoWay,
                "backup" or "left-to-right" or "ltr" => SyncDirection.LeftToRight,
                "backup-rtl" or "right-to-left" or "rtl" => SyncDirection.RightToLeft,
                _ => throw new UsageException($"Unknown direction '{d}' (two-way | backup | backup-rtl)."),
            };
        if (a.Option("--conflicts") is { } c)
            job.Conflicts = c.ToLowerInvariant() switch
            {
                "skip" => ConflictPolicy.Skip,
                "newer" => ConflictPolicy.NewerWins,
                "left" => ConflictPolicy.LeftWins,
                "right" => ConflictPolicy.RightWins,
                _ => throw new UsageException($"Unknown conflict policy '{c}' (skip | newer | left | right)."),
            };
        if (a.Option("--threads") is { } t) job.ParallelCopies = ParseInt(t, "--threads", 1, 32);
        if (a.Option("--change-limit") is { } cl) job.ChangeLimit = ParseInt(cl, "--change-limit", 0, int.MaxValue);
        if (a.Option("--max-delete-percent") is { } mp) job.MaxDeletePercent = ParseInt(mp, "--max-delete-percent", 0, 100);
        if (a.Option("--keep-days") is { } kd) job.RecycleKeepDays = job.HistoryKeepDays = ParseInt(kd, "--keep-days", 0, 3650);
        if (a.Option("--time-tolerance") is { } tt) job.TimeToleranceSeconds = ParseInt(tt, "--time-tolerance", 0, 3600);

        foreach (var p in a.Options("--exclude")) job.Filters.Exclude.Add(p);
        foreach (var p in a.Options("--include")) job.Filters.Include.Add(p);
        if (a.Flag("--clear-filters")) { job.Filters.Exclude.Clear(); job.Filters.Include.Clear(); }

        SetBool(a, "--deletes", "--no-deletes", v => job.PropagateDeletes = v);
        SetBool(a, "--detect-moves", "--no-detect-moves", v => job.DetectMoves = v);
        SetBool(a, "--checksums", "--no-checksums", v => job.CompareChecksums = v);
        SetBool(a, "--verify", "--no-verify", v => job.VerifyAfterCopy = v);
        SetBool(a, "--recycle", "--no-recycle", v => job.UseRecycle = v);
        SetBool(a, "--history", "--no-history", v => job.UseHistory = v);
        SetBool(a, "--rename-loser", "--no-rename-loser", v => job.RenameConflictLoser = v);
        SetBool(a, "--exclude-hidden", "--include-hidden", v => job.Filters.ExcludeHidden = v);

        // Automation (used by the desktop app's background runner)
        var auto = job.Automation;
        SetBool(a, "--auto", "--no-auto", v => auto.Enabled = v);
        if (a.Option("--every") is { } ev) auto.EveryMinutes = ParseInt(ev, "--every", 0, 10080);
        if (a.Option("--daily") is { } dl)
        {
            var times = dl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (Core.Automation.JobScheduler.ParseTimes(times).Count() != times.Count)
                throw new UsageException("--daily takes times like 02:00,14:30");
            auto.DailyTimes = times;
        }
        if (a.Option("--days") is { } days)
            auto.Days = days.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(d => Enum.GetValues<DayOfWeek>().FirstOrDefault(x => x.ToString().StartsWith(d, StringComparison.OrdinalIgnoreCase), (DayOfWeek)(-1)))
                .Select(d => (int)d < 0 ? throw new UsageException("--days takes names like mon,wed,fri") : d)
                .Distinct().ToList();
        if (a.Option("--change-delay") is { } cd) auto.FileChangeDelaySeconds = ParseInt(cd, "--change-delay", 1, 86400);
        SetBool(a, "--on-change", "--no-on-change", v => auto.OnFileChange = v);
        SetBool(a, "--on-connect", "--no-on-connect", v => auto.OnDriveConnect = v);
        SetBool(a, "--at-start", "--no-at-start", v => auto.OnAppStart = v);
        if (a.Option("--start-delay") is { } sd) auto.StartDelaySeconds = ParseInt(sd, "--start-delay", 0, 86400);
        SetBool(a, "--at-logoff", "--no-at-logoff", v => auto.OnLogoff = v);
        if (a.Option("--wait-before-sync") is { } wb) auto.WaitBeforeSyncSeconds = ParseInt(wb, "--wait-before-sync", 0, 86400);

        // Connection, space and safety
        if (a.Option("--reconnect") is { } rc) job.ReconnectSeconds = ParseInt(rc, "--reconnect", 0, 86400);
        SetBool(a, "--space-check", "--no-space-check", v => job.CheckFreeSpace = v);
        SetBool(a, "--create-folders", "--no-create-folders", v => job.CreateMissingFolders = v);
        if (a.Option("--max-change-percent") is { } mc) job.MaxChangePercent = ParseInt(mc, "--max-change-percent", 0, 100);

        // Locked files
        SetBool(a, "--locked", "--no-locked", v => job.CopyLockedFiles = v);
        if (a.Option("--wait-locks") is { } wl) job.WaitForLocksMinutes = ParseInt(wl, "--wait-locks", 0, 1440);
        SetBool(a, "--snapshot", "--no-snapshot", v => job.SnapshotBeforeSync = v);

        // Backup extras, fidelity, speed
        SetBool(a, "--ignore-backup-changes", "--restore-backup-changes", v => job.IgnoreDestinationChanges = v);
        SetBool(a, "--move-mode", "--no-move-mode", v => job.MoveMode = v);
        SetBool(a, "--permissions", "--no-permissions", v => job.CopyPermissions = v);
        SetBool(a, "--exclude-empty-folders", "--include-empty-folders", v => job.Filters.ExcludeEmptyFolders = v);
        if (a.Option("--links") is { } lk)
            job.Links = lk.ToLowerInvariant() switch
            {
                "skip" => LinkHandling.Skip,
                "copy" => LinkHandling.CopyLink,
                "follow" => LinkHandling.Follow,
                _ => throw new UsageException("--links takes skip | copy | follow"),
            };
        if (a.Option("--speed-limit") is { } sl) job.SpeedLimitKBps = ParseInt(sl, "--speed-limit", 0, int.MaxValue);
        if (a.Option("--max-minutes") is { } mm) job.MaxRunMinutes = ParseInt(mm, "--max-minutes", 0, 100000);

        // Programs, e-mail, notifications
        if (a.Option("--before") is { } br) job.Hooks.BeforeRun = br;
        if (a.Option("--after") is { } ar) job.Hooks.AfterRun = ar;
        SetBool(a, "--before-must-succeed", "--before-may-fail", v => job.Hooks.StopIfBeforeFails = v);
        if (a.Option("--notify") is { } nt)
            job.Notify = nt.ToLowerInvariant() switch
            {
                "default" => NotifyChoice.AppDefault,
                "always" => NotifyChoice.Always,
                "problems" => NotifyChoice.ProblemsOnly,
                "never" => NotifyChoice.Never,
                _ => throw new UsageException("--notify takes default | always | problems | never"),
            };
        SetBool(a, "--shutdown-when-done", "--no-shutdown-when-done", v => job.ShutdownWhenDone = v);

        // Vault (compressed / encrypted backup side)
        SetBool(a, "--compress", "--no-compress", v => job.Vault.Compress = v);
        SetBool(a, "--encrypt", "--no-encrypt", v => job.Vault.Encrypt = v);
        if (a.Option("--vault-password") is { } vp) job.Vault.ProtectedPassword = Secrets.Protect(vp);

        if (job.Direction == SyncDirection.TwoWay && (job.MoveMode || job.Vault.Enabled || job.IgnoreDestinationChanges))
            throw new UsageException("--move-mode, --compress, --encrypt and --ignore-backup-changes are for backups (--direction backup).");
        if (job.Vault.Encrypt && job.Vault.ProtectedPassword is null)
            throw new UsageException("--encrypt needs --vault-password (it is stored protected for this Windows user).");
    }

    // ---------------- vault restore ----------------

    private static int ImportGoodSync(Args args, JobStore jobs)
    {
        string file = args.Next() ?? throw new UsageException("Usage: ssync job import-goodsync <file.tix> [--dry-run] [--only <name>] [--enable-auto] [--no-global-filters] [--existing keep-both|skip|replace]");
        if (!File.Exists(file)) throw new UsageException($"File not found: {file}");
        bool dry = args.Flag("--dry-run");
        var only = args.Options("--only").ToList();
        var existing = (args.Option("--existing") ?? "keep-both").ToLowerInvariant() switch
        {
            "keep-both" => SyncSamurai.Core.Import.ExistingJobChoice.KeepBoth,
            "skip" => SyncSamurai.Core.Import.ExistingJobChoice.Skip,
            "replace" => SyncSamurai.Core.Import.ExistingJobChoice.Replace,
            var x => throw new UsageException($"--existing must be keep-both, skip or replace (not '{x}')."),
        };
        var opts = new SyncSamurai.Core.Import.GoodSyncImportOptions
        {
            EnableAutomation = args.Flag("--enable-auto"),
            MergeGlobalFilters = !args.Flag("--no-global-filters"),
        };
        args.EnsureAllUsed();

        var result = SyncSamurai.Core.Import.GoodSyncImporter.Load(file, opts);
        var chosen = result.Jobs.Where(j => only.Count == 0 || only.Any(o => o.Equals(j.SourceName, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (string missing in only.Where(o => !result.Jobs.Any(j => j.SourceName.Equals(o, StringComparison.OrdinalIgnoreCase))))
            Console.WriteLine($"Not in the file: {missing}");

        var saved = dry ? chosen.Select(j => (Item: j, SavedAs: j.CanImport ? j.Job!.Name : null)).ToList()
                        : SyncSamurai.Core.Import.GoodSyncImporter.Save(jobs, chosen, existing);
        foreach (var (item, savedAs) in saved)
        {
            if (item.Job is { } j)
            {
                string how = savedAs is null ? "SKIPPED (name already used)" : savedAs == item.SourceName ? "" : $"  saved as \"{savedAs}\"";
                Console.WriteLine($"{(savedAs is null ? "-" : "+")} {item.SourceName}{how}");
                Console.WriteLine($"    {DirArrow(j.Direction)}  {j.LeftPath}  ->  {j.RightPath}");
                if (j.Automation.HasAnyTrigger)
                    Console.WriteLine($"    automatic: {(j.Automation.Enabled ? "" : "(off) ")}{Describe(j.Automation)}");
            }
            else Console.WriteLine($"x {item.SourceName}\n    not imported: {item.SkipReason}");
            foreach (string n in item.Notes) Console.WriteLine($"    note: {n}");
        }
        Console.WriteLine();
        foreach (string n in result.Notes) Console.WriteLine("* " + n);
        int ok = saved.Count(s => s.Item.CanImport && s.SavedAs is not null);
        Console.WriteLine(dry ? $"Dry run: {ok} of {chosen.Count} job(s) can be imported. Nothing was saved."
                              : $"Imported {ok} of {chosen.Count} job(s).");
        return ExitOk;
    }

    private static string Describe(AutomationOptions a)
    {
        bool was = a.Enabled;
        a.Enabled = true;
        try { return a.Describe(); } finally { a.Enabled = was; }
    }

    private static int VaultRestore(Args args)
    {
        string from = args.Next() ?? throw new UsageException("Usage: ssync vault-restore <vault folder> <restore to> [--password <pw>]");
        string to = args.Next() ?? throw new UsageException("Usage: ssync vault-restore <vault folder> <restore to> [--password <pw>]");
        string? password = args.Option("--password");
        args.EnsureAllUsed();
        from = Path.GetFullPath(from);
        to = Path.GetFullPath(to);
        if (!Directory.Exists(from)) throw new UsageException($"No such folder: {from}");

        byte[]? key = null;
        string dataFolder = Path.Combine(from, PathFilter.DataFolderName);
        if (File.Exists(Path.Combine(dataFolder, Core.Vault.VaultFile.KeyFileName)))
        {
            if (password is null) throw new UsageException("This vault is encrypted: add --password <pw>.");
            key = Core.Vault.VaultFile.UnlockOrCreate(dataFolder, password);
        }

        int ok = 0, failed = 0;
        foreach (var file in Directory.EnumerateFiles(from, "*" + Core.Vault.VaultFile.Extension, SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(from, file);
            if (rel.StartsWith(PathFilter.DataFolderName + "\\", StringComparison.OrdinalIgnoreCase)) continue;
            string dest = Path.Combine(to, rel[..^Core.Vault.VaultFile.Extension.Length]);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using (var input = File.OpenRead(file))
                using (var plain = Core.Vault.VaultFile.OpenRead(input, key, out var header))
                using (var output = File.Create(dest))
                {
                    plain.CopyTo(output);
                    output.Flush();
                    if (output.Length != header.OriginalSize) throw new Core.Vault.VaultException("restored size doesn't match");
                    output.Close();
                    File.SetLastWriteTimeUtc(dest, new DateTime(header.OriginalMtimeTicks, DateTimeKind.Utc));
                }
                ok++;
            }
            catch (Exception ex) when (ex is IOException or Core.Vault.VaultException or UnauthorizedAccessException or InvalidDataException)
            {
                failed++;
                Console.Error.WriteLine($"  FAILED {rel}: {ex.Message}");
            }
        }
        Console.WriteLine($"Restored {ok} file(s) to {to}{(failed > 0 ? $", {failed} failed" : "")}.");
        return failed > 0 ? ExitError : ExitOk;
    }

    // ---------------- e-mail settings ----------------

    private static int MailCommand(Args args, AppPaths paths)
    {
        string sub = args.Next() ?? throw new UsageException("Usage: ssync mail set|show ...");
        var mail = Core.Automation.MailSettings.Load(paths);
        switch (sub)
        {
            case "show":
                args.EnsureAllUsed();
                Console.WriteLine($"Host: {mail.Host}:{mail.Port} (SSL {(mail.UseSsl ? "on" : "off")})  User: {mail.User}  From: {mail.From}  " +
                                  $"Password: {(mail.ProtectedPassword is null ? "not set" : "saved")}");
                return ExitOk;
            case "set":
                if (args.Option("--host") is { } h) mail.Host = h;
                if (args.Option("--port") is { } p) mail.Port = ParseInt(p, "--port", 1, 65535);
                SetBool(args, "--ssl", "--no-ssl", v => mail.UseSsl = v);
                if (args.Option("--user") is { } u) mail.User = u;
                if (args.Option("--password") is { } pw) mail.ProtectedPassword = Secrets.Protect(pw);
                if (args.Option("--from") is { } fr) mail.From = fr;
                args.EnsureAllUsed();
                mail.Save(paths);
                Console.WriteLine("E-mail settings saved.");
                return ExitOk;
            default:
                throw new UsageException("Usage: ssync mail set|show ...");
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
                                            --force overrides a SAFETY STOP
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
          --every <minutes>                       run every N minutes (0 = off)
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

/// <summary>Minimal argument reader: positional words in order, plus --name value / --flag anywhere.</summary>
internal sealed class Args
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--data-dir", "--left", "--right", "--direction", "--conflicts", "--threads", "--change-limit",
        "--max-delete-percent", "--keep-days", "--time-tolerance", "--exclude", "--include",
        "--every", "--daily", "--days", "--change-delay",
        "--after", "--before", "--from", "--host", "--links", "--max-change-percent", "--max-minutes", "--notify", "--password", "--port", "--reconnect", "--speed-limit", "--start-delay", "--user", "--vault-password", "--wait-before-sync", "--wait-locks", "--folder", "--only", "--existing",
    };

    private readonly List<string> _positional = new();
    private readonly List<(string Name, string? Value)> _options = new();
    private readonly HashSet<int> _used = new();
    private int _next;

    public Args(string[] argv)
    {
        for (int i = 0; i < argv.Length; i++)
        {
            string a = argv[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (ValueOptions.Contains(a))
                {
                    if (i + 1 >= argv.Length) throw new UsageException($"{a} needs a value.");
                    _options.Add((a, argv[++i]));
                }
                else _options.Add((a, null));
            }
            else _positional.Add(a);
        }
    }

    public string? Next() => _next < _positional.Count ? _positional[_next++] : null;

    public string? Option(string name) => Options(name).LastOrDefault();

    public IEnumerable<string> Options(string name)
    {
        var list = new List<string>();
        for (int i = 0; i < _options.Count; i++)
            if (_options[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase) && _options[i].Value is { } v)
            {
                _used.Add(i);
                list.Add(v);
            }
        return list;
    }

    public bool Flag(string name)
    {
        bool found = false;
        for (int i = 0; i < _options.Count; i++)
            if (_options[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase) && _options[i].Value is null)
            {
                _used.Add(i);
                found = true;
            }
        return found;
    }

    public void EnsureAllUsed()
    {
        Option("--data-dir");
        var unknown = _options.Where((o, i) => !_used.Contains(i)).Select(o => o.Name).ToList();
        if (unknown.Count > 0) throw new UsageException($"Unknown option(s): {string.Join(", ", unknown)}");
        if (_next < _positional.Count) throw new UsageException($"Unexpected argument: {_positional[_next]}");
    }
}

internal sealed class ConsoleProgress : IProgress<SyncProgress>
{
    private readonly bool _enabled;
    private DateTime _last = DateTime.MinValue;

    public ConsoleProgress(bool quiet)
    {
        _enabled = quiet && !Console.IsOutputRedirected;
    }

    public void Report(SyncProgress p)
    {
        if (!_enabled || (DateTime.UtcNow - _last).TotalMilliseconds < 250) return;
        _last = DateTime.UtcNow;
        int pct = p.Total == 0 ? 100 : (int)(p.Done * 100L / p.Total);
        string line = $"\r  {pct,3}%  {p.Done:N0}/{p.Total:N0} items  {Program.Bytes(p.BytesDone)} of {Program.Bytes(p.BytesTotal)}";
        Console.Write(line.PadRight(Math.Max(line.Length, Console.WindowWidth - 1)));
    }

    public void Done()
    {
        if (_enabled) Console.WriteLine();
    }
}
