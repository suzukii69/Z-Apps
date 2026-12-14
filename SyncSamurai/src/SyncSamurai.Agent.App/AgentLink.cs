using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using SyncSamurai.Protocol;

namespace SyncSamurai.AgentApp;

public sealed class Resource
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public List<string> ExtraTargets { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public List<string> Exclude { get; set; } = new();
    public bool MirrorDeletes { get; set; } = true;
    public string PcJobId { get; set; } = "";
    /// <summary>This computer's drives are never filled beyond this by the job (ssagent holds the rule).</summary>
    public double MaxFillPercent { get; set; } = 85;
    public string Type { get; set; } = "";
    public string PcRevision { get; set; } = "";
    // The job's own settings (see ssagent); empty or null means as set for all jobs.
    public string ScheduleUnit { get; set; } = "";
    public int ScheduleEvery { get; set; }
    public int? SpeedLimitKBps { get; set; }
    public bool? WatchChanges { get; set; }
    public string AfterBackup { get; set; } = "";
    /// <summary>What else starts the job by itself.</summary>
    public JobAuto Auto { get; set; } = new();

    public Resource Copy() => (Resource)MemberwiseClone();

    /// <summary>Takes what the job's options window changes; the rest may have changed meanwhile.</summary>
    public void TakeSettings(Resource from)
    {
        (Enabled, MirrorDeletes, Exclude, ScheduleUnit, ScheduleEvery) = (from.Enabled, from.MirrorDeletes, from.Exclude, from.ScheduleUnit, from.ScheduleEvery);
        (SpeedLimitKBps, WatchChanges, AfterBackup, Auto) = (from.SpeedLimitKBps, from.WatchChanges, from.AfterBackup, from.Auto);
    }
}

public sealed record Suggestion(string Name, string Path, string Kind);

public sealed record AgentState(bool Paired, string Server, string ServerName, string Fingerprint, string DeviceName, List<Resource> Resources,
    string ScheduleUnit, int ScheduleEvery, int SpeedLimitKBps, string NextRun, string? LastRun, string LastResult, bool Running,
    List<Suggestion> Suggestions, List<string> Log, string Platform, string Version, string Autostart, bool AllUsersStart, bool ShowStartTip,
    string AfterBackup, bool SkipPowerIfSignedIn, string PowerPending, bool WatchChanges, bool AllowPcRequests, bool AllowPcJobs,
    List<string> Changed, string RestoreStatus, string Documents, int PowerSeconds, string Notify, int KeepLogsDays, long LastNotice,
    bool AutomationPaused = false, int SignOutJobs = 0);

public sealed record RunItem(int Id, string Job, string Path, long Size, long MtimeMs, string Action, string State, int Percent, string Message, long Seq);

public sealed record RunView(string RunId, string State, bool Paused, long ElapsedMs, string Current, string Message,
    List<JobProgress> Jobs, List<RunItem> Items, long Seq);

public sealed record Notice(long Id, string Kind, string Title, string Text);

/// <summary>Talks to the background program (ssagent) on this computer, starting it when it isn't running.</summary>
public sealed class AgentLink
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(30) };

    /// <summary>Where the agent keeps its settings (the same folder ssagent uses; older names are kept so upgrades keep pairing).</summary>
    public static string Folder
    {
        get
        {
            if (Environment.GetEnvironmentVariable("SSAGENT_HOME") is { Length: > 0 } custom) return custom;
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncSamurai Agent");
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "SyncSamurai Agent");
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".config");
            return Path.Combine(xdg, "syncsamurai-agent");
        }
    }

    public static string AgentProgram => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ssagent.exe" : "ssagent");

    private static int Port
    {
        get
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "agent.json")));
                return doc.RootElement.TryGetProperty("UiPort", out var p) ? p.GetInt32() : 47322;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return 47322; }
        }
    }

    public static void StartAgent()
    {
        if (!File.Exists(AgentProgram)) return;
        using var p = Process.Start(new ProcessStartInfo(AgentProgram, "start") { UseShellExecute = false, CreateNoWindow = true });
    }

    /// <summary>Runs ssagent with these words in this desktop session and returns what went wrong, or null.</summary>
    public static async Task<string?> RunAsync(params string[] words)
    {
        if (!File.Exists(AgentProgram)) return "ssagent is missing from " + AppContext.BaseDirectory;
        var start = new ProcessStartInfo(AgentProgram) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var w in words) start.ArgumentList.Add(w);
        using var p = Process.Start(start)!;
        string error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode == 0 ? null : error.Replace("Error: ", "").Trim();
    }

    /// <summary>Runs ssagent with these words and waits (for "stop").</summary>
    public static void Command(string arguments)
    {
        if (!File.Exists(AgentProgram)) return;
        using var p = Process.Start(new ProcessStartInfo(AgentProgram, arguments) { UseShellExecute = false, CreateNoWindow = true });
        p?.WaitForExit(15000);
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var r = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}");
        try { r.Headers.Add("X-SS-Token", File.ReadAllText(Path.Combine(Folder, "ui-token")).Trim()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return r;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request)
    {
        using var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            string message = response.ReasonPhrase ?? "it did not work";
            try { message = (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))?.Error ?? message; }
            catch (JsonException) { }
            throw new InvalidOperationException(message);
        }
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    public Task<T> GetAsync<T>(string path) => SendAsync<T>(Request(HttpMethod.Get, path));

    public Task<T> PostAsync<T>(string path, object body)
    {
        var r = Request(HttpMethod.Post, path);
        r.Content = JsonContent.Create(body, body.GetType(), options: Json);
        return SendAsync<T>(r);
    }

    public Task PostAsync(string path, object? body = null) => PostAsync<JsonElement>(path, body ?? new { });
}

public static class Text
{
    public static string Bytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b:N0} B" : $"{v:N2} {u[i]}";
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";

    public static string Date(long unixMs) => unixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("g") : "";
}
