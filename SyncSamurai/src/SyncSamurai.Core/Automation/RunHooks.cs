using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Core.Automation;

/// <summary>What a finished run looked like, for after-run programs and e-mails.</summary>
public sealed record RunSummary(
    JobDefinition Job, string Result, bool Problem, int Changes, int Copied, int Deleted, int Errors, int Conflicts,
    string? LogPath, DateTime Started, DateTime Finished);

/// <summary>SMTP settings for after-run e-mails (mail.json in the data folder; the password is DPAPI-protected).</summary>
public sealed class MailSettings
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string User { get; set; } = "";
    public string? ProtectedPassword { get; set; }
    public string From { get; set; } = "";

    public bool IsConfigured => Host.Length > 0 && From.Length > 0;

    public static string FileOf(AppPaths paths) => Path.Combine(paths.DataDir, "mail.json");

    public static MailSettings Load(AppPaths paths)
    {
        try { return JsonSerializer.Deserialize<MailSettings>(File.ReadAllText(FileOf(paths))) ?? new(); }
        catch { return new(); }
    }

    public void Save(AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(FileOf(paths), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}

/// <summary>
/// Runs a job's "before" and "after" programs, or sends its "after" e-mail.
///
/// Placeholders: {Job} {Result} {Changes} {Copied} {Deleted} {Errors} {Conflicts} {Log} {Left} {Right}
/// {Started} {Finished} {Minutes}. The same values are also passed as environment variables
/// (SS_JOB, SS_RESULT, SS_CHANGES, ...), which is the safer way for scripts to read them.
/// Prefixes on the after-run value: "errors:" only when something went wrong, "nowait:" don't wait for the program,
/// "noattach:" don't attach the log to the e-mail. They can be combined: "errors: noattach: me@example.com".
/// </summary>
public static class RunHooks
{
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Allows tests to capture e-mails instead of sending them.</summary>
    public static Action<MailSettings, MailMessage>? SendOverride { get; set; }

    /// <returns>false if the "before" program failed and the job says to stop.</returns>
    public static bool RunBefore(JobDefinition job, JobLogger log)
    {
        string cmd = job.Hooks.BeforeRun.Trim();
        if (cmd.Length == 0) return true;
        var vars = Variables(new RunSummary(job, "starting", false, 0, 0, 0, 0, 0, log.FilePath, DateTime.Now, DateTime.Now));
        log.Info($"Before-run program: {cmd}");
        int? code = RunProgram(Expand(cmd, vars, forCommandLine: true), vars, wait: true, log);
        if (code is 0) return true;
        string what = code is null ? "could not be started or timed out" : $"exited with code {code}";
        if (job.Hooks.StopIfBeforeFails)
        {
            log.Error($"The before-run program {what}, so the job did not run.");
            return false;
        }
        log.Info($"The before-run program {what}; running the job anyway.");
        return true;
    }

    public static void RunAfter(AppPaths paths, RunSummary s, JobLogger log)
    {
        string spec = s.Job.Hooks.AfterRun.Trim();
        if (spec.Length == 0) return;
        var (errorsOnly, noWait, noAttach, body) = ParsePrefixes(spec);
        if (errorsOnly && !s.Problem) return;
        var vars = Variables(s);

        if (LooksLikeEmail(body))
        {
            try
            {
                SendMail(paths, s, body, attachLog: !noAttach);
                log.Info($"After-run e-mail sent to {body}");
            }
            catch (Exception ex) { log.Error($"After-run e-mail to {body} failed: {ex.Message}"); }
            return;
        }

        log.Info($"After-run program: {body}");
        int? code = RunProgram(Expand(body, vars, forCommandLine: true), vars, wait: !noWait, log);
        if (!noWait && code is not 0)
            log.Error($"The after-run program {(code is null ? "could not be started or timed out" : $"exited with code {code}")}.");
    }

    public static (bool ErrorsOnly, bool NoWait, bool NoAttach, string Body) ParsePrefixes(string spec)
    {
        bool errorsOnly = false, noWait = false, noAttach = false;
        string rest = spec.Trim();
        while (true)
        {
            if (Take(ref rest, "errors:")) errorsOnly = true;
            else if (Take(ref rest, "nowait:")) noWait = true;
            else if (Take(ref rest, "noattach:")) noAttach = true;
            else break;
        }
        return (errorsOnly, noWait, noAttach, rest);

        static bool Take(ref string s, string prefix)
        {
            if (!s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            s = s[prefix.Length..].TrimStart();
            return true;
        }
    }

    private static readonly Regex EmailList = new(@"^\s*[^@\s,;""]+@[^@\s,;""]+\.[^@\s,;""]+(\s*[,;]\s*[^@\s,;""]+@[^@\s,;""]+\.[^@\s,;""]+)*\s*$");

    public static bool LooksLikeEmail(string s) => EmailList.IsMatch(s);

    public static Dictionary<string, string> Variables(RunSummary s) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Job"] = s.Job.Name,
        ["Result"] = s.Result,
        ["Changes"] = s.Changes.ToString(CultureInfo.InvariantCulture),
        ["Copied"] = s.Copied.ToString(CultureInfo.InvariantCulture),
        ["Deleted"] = s.Deleted.ToString(CultureInfo.InvariantCulture),
        ["Errors"] = s.Errors.ToString(CultureInfo.InvariantCulture),
        ["Conflicts"] = s.Conflicts.ToString(CultureInfo.InvariantCulture),
        ["Log"] = s.LogPath ?? "",
        ["Left"] = s.Job.LeftPath,
        ["Right"] = s.Job.RightPath,
        ["Started"] = s.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        ["Finished"] = s.Finished.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        ["Minutes"] = (s.Finished - s.Started).TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Fills in {Placeholders}. On a command line, characters the shell would treat as commands, pipes or
    /// redirections are removed from the values: a file name like "a &amp; del *" must never run anything.
    /// </summary>
    public static string Expand(string template, IReadOnlyDictionary<string, string> vars, bool forCommandLine) =>
        Regex.Replace(template, @"\{(\w+)\}", m =>
        {
            if (!vars.TryGetValue(m.Groups[1].Value, out var v)) return m.Value;
            return forCommandLine ? Regex.Replace(v, @"[&|<>^""%!`$;\r\n]", "") : v;
        });

    private static int? RunProgram(string commandLine, IReadOnlyDictionary<string, string> vars, bool wait, JobLogger log)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", $"/d /s /c \"{commandLine}\"")
            : new ProcessStartInfo("/bin/sh", ["-c", commandLine]);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = wait;
        psi.RedirectStandardError = wait;
        foreach (var (k, v) in vars) psi.Environment["SS_" + k.ToUpperInvariant()] = v;

        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            if (!wait) return 0;
            var output = new StringBuilder();
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(Timeout))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                log.Error($"Program still running after {Timeout.TotalMinutes:N0} min; stopped it.");
                return null;
            }
            p.WaitForExit();
            foreach (var line in output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(50))
                log.Info("  > " + line.TrimEnd('\r'));
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            log.Error($"Could not start the program: {ex.Message}");
            return null;
        }
    }

    private static void SendMail(AppPaths paths, RunSummary s, string to, bool attachLog)
    {
        var mail = MailSettings.Load(paths);
        if (!mail.IsConfigured) throw new InvalidOperationException("e-mail isn't set up (Settings > E-mail)");

        using var msg = new MailMessage { From = new MailAddress(mail.From) };
        foreach (var addr in to.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            msg.To.Add(addr);
        msg.Subject = $"SyncSamurai: {s.Job.Name} - {(s.Problem ? "needs attention" : "OK")}";
        msg.Body =
            $"Job: {s.Job.Name}\n{s.Job.LeftPath}  ->  {s.Job.RightPath}\n\n" +
            $"Result: {s.Result}\nChanges: {s.Changes} (copied {s.Copied}, deleted {s.Deleted})\n" +
            $"Errors: {s.Errors}\nConflicts: {s.Conflicts}\n" +
            $"Started: {s.Started:yyyy-MM-dd HH:mm:ss}\nFinished: {s.Finished:yyyy-MM-dd HH:mm:ss}\n";
        if (attachLog && s.LogPath is { } lp && File.Exists(lp))
        {
            // The log may still be open for writing, so attach a copy of what's there.
            var bytes = File.ReadAllBytes(lp);
            msg.Attachments.Add(new Attachment(new MemoryStream(bytes), Path.GetFileName(lp), "text/plain"));
        }

        Send(mail, msg);
    }

    /// <summary>Sends a short test message with the given (possibly not yet saved) settings.</summary>
    public static void SendTest(MailSettings mail, string to)
    {
        if (!mail.IsConfigured) throw new InvalidOperationException("fill in the server and the From address first");
        using var msg = new MailMessage { From = new MailAddress(mail.From), Subject = "SyncSamurai Pro test e-mail",
            Body = "E-mail from SyncSamurai Pro works. Jobs can now send their results to this address." };
        foreach (var addr in to.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) msg.To.Add(addr);
        Send(mail, msg);
    }

    private static void Send(MailSettings mail, MailMessage msg)
    {
        if (SendOverride is { } fake) { fake(mail, msg); return; }

        using var smtp = new SmtpClient(mail.Host, mail.Port) { EnableSsl = mail.UseSsl, Timeout = 60_000 };
        if (mail.User.Length > 0)
            smtp.Credentials = new NetworkCredential(mail.User, mail.ProtectedPassword is { } p ? Secrets.Unprotect(p) : "");
        smtp.Send(msg);
    }
}
