using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Cli;

/// <summary>Making and changing jobs, imports, vault restore and e-mail settings.</summary>
public static partial class Program
{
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
                foreach (var file in jobs.Unreadable) Console.Error.WriteLine($"Damaged job file, not loaded: {file}");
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
        ApplyBasicOptions(job, a);
        ApplyAutomationOptions(job, a);
        ApplyRunOptions(job, a);
        ApplyFinishOptions(job, a);
    }

    private static void ApplyBasicOptions(JobDefinition job, Args a)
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
    }

    private static void ApplyAutomationOptions(JobDefinition job, Args a)
    {
        // Automation (used by the desktop app's background runner)
        var auto = job.Automation;
        SetBool(a, "--auto", "--no-auto", v => auto.Enabled = v);
        if (a.Option("--every") is { } ev)
        {
            // "90" (minutes), "30s", "15m" or "2h"
            char last = ev.Length > 0 ? char.ToLowerInvariant(ev[^1]) : ' ';
            auto.EveryUnit = last == 's' ? IntervalUnit.Seconds : last == 'h' ? IntervalUnit.Hours : IntervalUnit.Minutes;
            auto.Every = ParseInt(last is 's' or 'm' or 'h' ? ev[..^1] : ev, "--every", 0, AutomationOptions.MaxEvery(auto.EveryUnit));
        }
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
    }

    private static void ApplyRunOptions(JobDefinition job, Args a)
    {
        // Connection, space and safety
        if (a.Option("--reconnect") is { } rc) job.ReconnectSeconds = ParseInt(rc, "--reconnect", 0, 86400);
        SetBool(a, "--space-check", "--no-space-check", v => job.CheckFreeSpace = v);
        if (a.Option("--max-fill") is { } fill) job.MaxFillPercent = StorageLimit.Percent(double.Parse(fill, System.Globalization.CultureInfo.InvariantCulture));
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
    }

    private static void ApplyFinishOptions(JobDefinition job, Args a)
    {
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
                Core.Vault.VaultFile.RestoreTo(file, dest, key);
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
}
