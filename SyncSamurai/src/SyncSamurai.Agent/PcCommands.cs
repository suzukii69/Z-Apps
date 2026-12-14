using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>Starts and stops asked for on the PC, taken only while this computer lets the PC ask.</summary>
public static class PcCommands
{
    private static readonly object Gate = new();
    private static readonly List<string> Taken = new();

    /// <summary>Told to the PC at check-in, so it stops sending them.</summary>
    public static List<string> Done { get { lock (Gate) return Taken.ToList(); } }

    public static void Take(IReadOnlyList<DeviceCommand>? commands)
    {
        if (commands is null || commands.Count == 0) return;
        var cfg = AgentConfig.Load();
        foreach (var c in commands.Take(50))
        {
            if (c is not { Id.Length: > 0 and <= 64 }) continue;
            lock (Gate)
            {
                if (Taken.Contains(c.Id)) continue;
                Taken.Add(c.Id);
                if (Taken.Count > 200) Taken.RemoveAt(0);
            }
            string job = c.Job ?? "";
            if (!cfg.AllowPcRequests || (job.Length > 0 && !cfg.Resources.Any(r => r.Name.Equals(job, StringComparison.OrdinalIgnoreCase)))) continue;
            if (c.Action == DeviceCommand.Start) Daemon.Ask(job);
            else if (c.Action == DeviceCommand.Stop) Stop(job);
        }
    }

    private static void Stop(string job)
    {
        Daemon.Unask(job);
        if (!BackupRunner.IsRunning) return;
        AgentLog.Write(job.Length == 0 ? "The PC asked to stop the backup." : $"The PC asked to stop '{job}'.");
        if (job.Length == 0) RunMonitor.Stop();
        else RunMonitor.StopJob(job);
    }
}
