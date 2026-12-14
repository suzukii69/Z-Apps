using SyncSamurai.Core.Models;

namespace SyncSamurai.Core;

/// <summary>
/// Makes sure only one copy of a job runs at a time across every SyncSamurai process on this PC
/// (desktop app, background service, command line). It's an open, unshared file in the data folder:
/// Windows releases it automatically if the process dies, so a crash never leaves a job stuck.
/// </summary>
public sealed class JobLock : IDisposable
{
    private readonly FileStream _file;

    private JobLock(FileStream file) => _file = file;

    public static JobLock? TryAcquire(AppPaths paths, JobDefinition job)
    {
        string dir = Path.Combine(paths.DataDir, "locks");
        Directory.CreateDirectory(dir);
        try
        {
            var fs = new FileStream(Path.Combine(dir, job.Id + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            return new JobLock(fs);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => _file.Dispose();
}

public class JobBusyException : Exception
{
    public JobBusyException(string jobName)
        : base($"'{jobName}' is already running in another SyncSamurai Pro window, the background service or the command line.") { }

    /// <summary>For other reasons a job has to stay out: the whole message is given.</summary>
    protected JobBusyException(string message, Exception? inner) : base(message, inner) { }
}
