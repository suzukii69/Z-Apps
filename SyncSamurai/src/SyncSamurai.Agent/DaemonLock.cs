namespace SyncSamurai.Agent;

/// <summary>
/// Makes sure only one background agent runs per user: it keeps "agent.lock" in the config folder open without sharing
/// (an exclusive lock on Windows, an flock on Linux and macOS). The lock goes away with the process, even after a crash.
/// </summary>
public static class DaemonLock
{
    static string LockFile => Path.Combine(AgentConfig.Folder, "agent.lock");

    public static FileStream? TryTake()
    {
        try
        {
            Directory.CreateDirectory(AgentConfig.Folder);
            var fs = new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            fs.SetLength(0);
            var pid = System.Text.Encoding.ASCII.GetBytes(Environment.ProcessId.ToString());
            fs.Write(pid);
            fs.Flush();
            return fs;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Where the running agent writes its process id, for "stop" and uninstall. The lock file itself can't be read
    /// while it is held.</summary>
    public static string PidFile => Path.Combine(AgentConfig.Folder, "agent.pid");

    /// <summary>True if a background agent is running right now.</summary>
    public static bool IsHeld()
    {
        using var probe = TryTake();
        return probe is null;
    }
}
