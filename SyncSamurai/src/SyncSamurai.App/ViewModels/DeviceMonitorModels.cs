using System.ComponentModel;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.App.ViewModels;

/// <summary>One job of a device's backup, as a row of the Device Monitor.</summary>
public sealed class MonitorJobRow
{
    public required string Name { get; init; }
    public required string Status { get; init; }
    public required string Files { get; init; }
    public required string Size { get; init; }
    public required string ToSend { get; init; }
    public required string Sent { get; init; }
    public required double Percent { get; init; }
    public required string Duration { get; init; }
    public string LastBackup { get; init; } = "";
    public string IconGlyph { get; init; } = "";
    public string IconBrush { get; init; } = "#8B919A";
    /// <summary>The circle of arrows is only ever a running job's picture, so it turns.</summary>
    public bool Spinning => IconGlyph == MonitorDevice.CircleArrows;
    /// <summary>The job picked in the list on the left: its row is marked in the table.</summary>
    public bool Highlight { get; init; }
}

public enum MonitorEntryKind { All, Heading, Device, Job }

/// <summary>One line of the Device Monitor's list on the left: "All Devices", a group heading, a device or one of its jobs.</summary>
public sealed class MonitorEntry : INotifyPropertyChanged
{
    public required string Key { get; init; }
    public required MonitorEntryKind Kind { get; init; }
    public string DeviceId { get; init; } = "";
    public string JobName { get; init; } = "";
    public string Text { get; private set; } = "";
    public string Count { get; private set; } = "";
    public string Tip { get; private set; } = "";
    public string IconGlyph { get; private set; } = "";
    public string IconBrush { get; private set; } = "#8B919A";
    public bool Expanded { get; private set; } = true;
    public bool Busy { get; private set; }
    public bool Spinning => IconGlyph == MonitorDevice.CircleArrows;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Set(string text, string tip, string glyph, string brush, string count = "", bool expanded = true, bool busy = false)
    {
        (Text, Tip, IconGlyph, IconBrush, Count, Expanded, Busy) = (text, tip, glyph, brush, count, expanded, busy);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

/// <summary>One paired device in the Device Monitor: what it is doing now, or how its last backup went.</summary>
public sealed partial class MonitorDevice : INotifyPropertyChanged
{
    /// <summary>A running backup reports every second; after this long without a word the connection is gone.</summary>
    public static readonly TimeSpan LostAfter = TimeSpan.FromSeconds(30);

    private (string RunId, long Bytes, DateTime At) _sample;
    private double _speed;

    public required string Id { get; init; }
    public string Title { get; private set; } = "";
    public string State { get; private set; } = "";
    public bool IsRunning { get; private set; }
    public bool IsProblem { get; private set; }
    public bool HasReport { get; private set; }
    public double Percent { get; private set; }
    public string Totals { get; private set; } = "";
    public string Timing { get; private set; } = "";
    public string CurrentFile { get; private set; } = "";
    public List<MonitorJobRow> Jobs { get; private set; } = new();

    public string Name { get; private set; } = "";
    public string Platform { get; private set; } = "";
    public bool IsMobile { get; private set; }
    public bool IsComputer => !IsMobile;
    public bool CanStart => IsOnline && !IsRunning;
    public bool IsGone => !IsOnline;
    public bool CanStop => IsOnline && IsRunning;
    public bool IsOnline { get; private set; }
    /// <summary>Type, agent version, last seen and last backup, on one line.</summary>
    public string Facts { get; private set; } = "";
    public string IconGlyph { get; private set; } = "";
    public string IconBrush { get; private set; } = "#8B919A";
    public bool Spinning => IconGlyph == CircleArrows;
    public string Tip { get; private set; } = "";
    /// <summary>Set before <see cref="Update"/>: the job picked on the left, whose row is marked.</summary>
    public string HighlightJob { get; set; } = "";
    /// <summary>Set before <see cref="Update"/>: how the jobs are ordered (a <see cref="MonitorSort"/> key).</summary>
    public string Sort { get; set; } = "";

    internal const string CircleArrows = "\uE895";
    private const string Tick = "\uE73E", Alert = "\uE783", Warn = "\uE7BA", Clock = "\uE823", PowerOff = "\uE7E8";
    private const string Green = "#4CB85C", Red = "#E56868", Amber = "#E8B14C", Blue = "#5AA7EA", Grey = "#8B919A";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(DeviceRecord device, DeviceStatus? status, DeviceProgress? progress, DateTime now)
    {
        var report = progress?.Report;
        bool online = DeviceMonitor.IsOnline(status, now) || progress is not null && now - progress.ReceivedUtc < TimeSpan.FromMinutes(1);
        Title = $"{device.Name}  ·  {device.Platform}  ·  {(online ? "online" : "offline")}";
        Name = device.Name;
        Platform = device.Platform;
        IsMobile = ReceiverConfig.IsMobile(device.Platform);
        IsOnline = online;
        var seen = status?.SeenUtc ?? progress?.ReceivedUtc;
        Facts = $"Type: {device.Platform}    Agent: {(string.IsNullOrEmpty(device.AgentVersion) ? "?" : device.AgentVersion)}    " +
                $"Seen: {(seen is { } t ? t.ToLocalTime().ToString("g") : "never")}    " +
                $"Last backup: {(device.LastBackupUtc is { } lb ? lb.ToLocalTime().ToString("g") : "none yet")}    " +
                (device.Watch ? "Watched" : "Not watched") + (status?.Paused == true ? "    Automatic jobs paused there" : "");
        HasReport = report is not null;
        IsRunning = report is { State: BackupProgress.Running } && now - progress!.ReceivedUtc < LostAfter;
        IsProblem = report is not null && (report.State == BackupProgress.Failed || report.State == BackupProgress.Running && !IsRunning
                                           || report.Jobs.Any(j => j.Errors > 0 || j.State == JobProgress.Skipped));
        (IconGlyph, IconBrush) = IsRunning ? (CircleArrows, Blue)
            : IsProblem ? (Alert, Red)
            : !online ? (PowerOff, Grey)
            : device.LastBackupUtc is null ? (Clock, Grey)
            : (Tick, Green);
        if (report is null)
        {
            State = device.LastBackupUtc is { } last ? $"Last backup {last.ToLocalTime():g}: {device.LastResult}" : "No backup yet.";
            Percent = 0;
            Totals = Timing = CurrentFile = "";
            Jobs = new();
        }
        else
        {
            ShowReport(report, progress!, device.JobTimes);
        }
        Tip = $"{device.Name} ({device.Platform}, {(online ? "online" : "offline")})\n{State}";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private void ShowReport(BackupProgress report, DeviceProgress progress, Dictionary<string, DateTime> times)
    {
        // A job that finished before times were noted shows the time of the report that says so.
        DateTime? BackedUp(JobProgress j) => times.TryGetValue(j.Name, out var t) ? t : j.State == JobProgress.Done ? progress.ReceivedUtc : null;
        long toSend = report.Jobs.Sum(j => j.BytesToSend), sent = report.Jobs.Sum(j => j.BytesSent);
        int filesToSend = report.Jobs.Sum(j => j.FilesToSend), filesSent = report.Jobs.Sum(j => j.FilesSent);
        bool allListed = report.Jobs.All(j => j.State is not (JobProgress.Waiting or JobProgress.Scanning));
        Percent = report.State == BackupProgress.Done ? 100 : toSend > 0 ? Math.Min(100, 100.0 * sent / toSend) : 0;
        var started = report.StartedUnixMs > 0 ? Api.FromUnixMs(report.StartedUnixMs).ToLocalTime() : progress.ReceivedUtc.ToLocalTime();

        if (_sample.RunId != report.RunId) { _sample = (report.RunId, sent, progress.ReceivedUtc); _speed = 0; }
        else if (progress.ReceivedUtc - _sample.At >= TimeSpan.FromSeconds(2))
        {
            _speed = Math.Max(0, sent - _sample.Bytes) / (progress.ReceivedUtc - _sample.At).TotalSeconds;
            _sample = (report.RunId, sent, progress.ReceivedUtc);
        }
        double average = report.DurationMs > 0 ? sent / (report.DurationMs / 1000.0) : 0;

        State = IsRunning ? "Backing up now"
            : report.State == BackupProgress.Done ? $"Finished {progress.ReceivedUtc.ToLocalTime():g}: {report.Message}"
            : report.State == BackupProgress.Failed ? $"Failed {progress.ReceivedUtc.ToLocalTime():g}: {report.Message}"
            : $"Lost contact {progress.ReceivedUtc.ToLocalTime():g}: the device stopped reporting before the backup ended.";
        Totals = $"Job size: {report.Jobs.Sum(j => j.Files):N0} files, {Size(report.Jobs.Sum(j => j.Bytes))}{(allListed ? "" : " (still counting)")}" +
                 $"    To send: {filesToSend:N0} files, {Size(toSend)}    Sent: {filesSent:N0} files, {Size(sent)}";
        double speed = _speed > 0 ? _speed : average;
        Timing = $"Started: {started:G}    Duration: {Span(report.DurationMs)}" + (IsRunning
            ? $"    Speed: {Size((long)speed)}/s" + (speed > 0 && toSend > sent ? $"    Time left: {(allListed ? "about" : "at least")} {Span((long)((toSend - sent) / speed * 1000))}" : "")
            : sent > 0 ? $"    Average speed: {Size((long)average)}/s" : "");
        CurrentFile = IsRunning && report.CurrentFile.Length > 0 ? "Now: " + report.CurrentFile : "";
        Jobs = MonitorSort.Order(report.Jobs, Sort, BackedUp).Select(j => JobRow(j, BackedUp(j))).ToList();
    }

    private MonitorJobRow JobRow(JobProgress j, DateTime? backedUp) => new()
    {
        Name = j.Name,
        LastBackup = backedUp is { } at ? at.ToLocalTime().ToString("g") : "—",
        Status = j.State switch
        {
            JobProgress.Waiting => "Waiting", JobProgress.Scanning => "Counting files", JobProgress.Sending => IsRunning ? "Sending" : "Interrupted",
            JobProgress.Done => j.Errors > 0 ? $"Done, {j.Errors} problem(s)" : "Done", JobProgress.Skipped => "Skipped", _ => "Failed",
        },
        Files = j.State == JobProgress.Waiting ? "-" : j.Files.ToString("N0"),
        Size = j.State == JobProgress.Waiting ? "-" : Size(j.Bytes),
        ToSend = j.State == JobProgress.Waiting ? "-" : $"{j.FilesToSend:N0} · {Size(j.BytesToSend)}",
        Sent = j.State == JobProgress.Waiting ? "-" : $"{j.FilesSent:N0} · {Size(j.BytesSent)}",
        Percent = j.State == JobProgress.Done ? 100 : j.BytesToSend > 0 ? Math.Min(100, 100.0 * j.BytesSent / j.BytesToSend) : 0,
        Duration = j.State == JobProgress.Waiting ? "" : Span(j.DurationMs),
        IconGlyph = j.State switch
        {
            JobProgress.Waiting => Clock, JobProgress.Scanning => IsRunning ? CircleArrows : "\uE721",
            JobProgress.Sending => IsRunning ? CircleArrows : Warn,
            JobProgress.Done => j.Errors > 0 ? Warn : Tick, _ => Alert,
        },
        IconBrush = j.State switch
        {
            JobProgress.Waiting => Grey, JobProgress.Scanning or JobProgress.Sending => IsRunning ? Blue : Amber,
            JobProgress.Done => j.Errors > 0 ? Amber : Green, _ => Red,
        },
        Highlight = HighlightJob.Length > 0 && HighlightJob == j.Name,
    };

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = Math.Max(0, bytes);
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{v:0} B" : $"{v:0.0} {units[u]}";
    }

    public static string Span(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, 100L * 365 * 24 * 3_600_000));
        if (t.TotalSeconds < 60) return $"{t.TotalSeconds:0.#} s";
        if (t.TotalMinutes < 60) return $"{t.Minutes} min {t.Seconds} s";
        if (t.TotalHours < 24) return $"{t.Hours} h {t.Minutes} min";
        return $"{(int)t.TotalDays} d {t.Hours} h";
    }
}
