namespace SyncSamurai.Agent;

/// <summary>
/// The starts that depend on what just happened rather than on the time since the last backup: a time of day passing,
/// the agent starting, the folder and the PC coming back. A start that is due stays due until the job has run, so one
/// that found the PC away happens when it returns. Not thread safe: the daemon's loop is the only user.
/// </summary>
public sealed class Triggers(DateTime startedUtc)
{
    private sealed class Clock
    {
        public bool Pending;
        public bool StartDone;
        public bool? Connected;
        public DateTime Looked;
    }

    private readonly Dictionary<string, Clock> _clocks = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="pcReachable">What the last check-in found; null before the first one.</param>
    /// <param name="available">Whether a job's folder is there.</param>
    public List<string> Due(AgentConfig cfg, DateTime nowUtc, bool? pcReachable, Func<ResourceConfig, bool> available)
    {
        var due = new List<string>();
        var here = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in cfg.Resources)
        {
            here.Add(r.Name);
            if (!_clocks.TryGetValue(r.Name, out var clock)) _clocks[r.Name] = clock = new Clock { Looked = nowUtc };
            var a = r.Auto ?? new();
            bool connected = pcReachable != false && available(r);
            bool returned = clock.Connected == false && connected;
            // Before the first check-in it isn't known whether the PC is there: not counted as away.
            clock.Connected = pcReachable is null && connected ? null : connected;
            var looked = clock.Looked;
            clock.Looked = nowUtc;
            bool startNow = a.OnStart && !clock.StartDone && nowUtc >= startedUtc.AddSeconds(Math.Max(0, a.StartDelaySeconds));
            clock.StartDone |= startNow;
            // While paused or switched off, a start that comes round is dropped, not saved up.
            if (cfg.AutomationPaused || a.Off || !r.Enabled || (r.PcJobId.Length > 0 && !cfg.AllowPcJobs)) { clock.Pending = false; continue; }
            clock.Pending |= startNow || (returned && a.OnConnect) || a.TimePassed(looked.ToLocalTime(), nowUtc.ToLocalTime());
            if (clock.Pending && connected) due.Add(r.Name);
        }
        foreach (var gone in _clocks.Keys.Where(k => !here.Contains(k)).ToList()) _clocks.Remove(gone);
        return due;
    }

    /// <summary>These jobs have run: nothing is owed to them any more.</summary>
    public void Ran(IEnumerable<string> jobs)
    {
        foreach (var name in jobs)
            if (_clocks.TryGetValue(name, out var c)) c.Pending = false;
    }
}
